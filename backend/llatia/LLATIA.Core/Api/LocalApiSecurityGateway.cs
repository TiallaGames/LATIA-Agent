
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LLATIA.Core.Events;

namespace LLATIA.Core.Api;

public sealed class LocalApiSecurityGateway : ILocalApiSecurityGateway
{
    private const int MaxAudit = 200;
    private const string AgenticModelId = "tialla-agentic-search";
    private const string OrchestratedModelId = "tialla-auto";

    private static readonly JsonSerializerOptions Json = new()
    { WriteIndented = true, PropertyNameCaseInsensitive = true, Converters = { new JsonStringEnumConverter() } };

    private readonly object _gate = new();
    private readonly string? _statePath;
    private readonly Func<LocalApiSecurityPolicy> _policy;
    private readonly IDomainEventBus? _bus;
    private readonly Func<DateTimeOffset> _now;

    private readonly List<LocalApiKeyRecord> _keys = new();
    private readonly Dictionary<string, LocalApiClient> _clients = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (int Count, DateTimeOffset LastUtc, DateTimeOffset? QuarantinedUntil)> _authFailures = new(StringComparer.Ordinal);
    private readonly List<LocalApiAuditEntry> _audit = new();
    private bool _gatewayKeysRequired;

    public event Action? Changed;

    public LocalApiSecurityGateway(
        Func<LocalApiSecurityPolicy>? policy = null,
        string? statePath = null,
        IDomainEventBus? bus = null,
        Func<DateTimeOffset>? clock = null)
    {
        _policy = policy ?? (static () => new LocalApiSecurityPolicy());
        _statePath = statePath;
        _bus = bus;
        _now = clock ?? (static () => DateTimeOffset.UtcNow);
        LoadState();
    }

    public LocalApiSecurityPolicy Policy => SafePolicy();

    public bool HasActiveKey { get { lock (_gate) return _keys.Any(k => !k.Revoked && k.Companion is null); } }
    public bool UsesGatewayKeys { get { lock (_gate) return _gatewayKeysRequired || _keys.Any(k => k.Companion is null); } }


    public LocalApiDecision Evaluate(LocalApiRequestDescriptor request)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(request);
            var policy = SafePolicy();
            var remote = string.IsNullOrEmpty(request.RemoteAddress) ? "unknown" : request.RemoteAddress;
            var companion = request.Endpoint == LocalApiEndpoint.Companion;
            if (companion && (!string.IsNullOrEmpty(request.Origin)
                || !System.Net.IPAddress.TryParse(remote, out var address)
                || !System.Net.IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address)))
            {
                return Audit(request, LocalApiDecision.Deny(403, "permission_denied",
                    "companion-local-only", "Companion pairing requires a native loopback client."));
            }

            if (!policy.Cors.IsOriginAllowed(request.Origin, authEnabled: true))
                return Audit(request, LocalApiDecision.Deny(403, "permission_denied", "cors-origin-denied",
                    "Browser-origin requests are not allowed by the local API CORS policy."));

            if (request.Endpoint == LocalApiEndpoint.Models && policy.PublicModelList && string.IsNullOrEmpty(request.PresentedKey))
                return Audit(request, LocalApiDecision.Allow("anonymous", "",
                    new HashSet<LocalApiCapability> { LocalApiCapability.ListModels }), accepted: true, mode: "models");

            lock (_gate)
            {
                if (_authFailures.TryGetValue(remote, out var f))
                {
                    if (f.QuarantinedUntil is { } q && q > _now())
                        return Audit(request, LocalApiDecision.Deny(429, "rate_limit_exceeded", "auth-quarantine",
                            "Too many failed authentication attempts. Try again later."));
                    if (f.Count >= policy.AuthFailureCooldownThreshold && _now() - f.LastUtc < policy.AuthFailureCooldown)
                        return Audit(request, LocalApiDecision.Deny(429, "rate_limit_exceeded", "auth-cooldown",
                            "Too many failed authentication attempts. Slow down."));
                }
            }

            var key = VerifyKey(request.PresentedKey);
            if (key is not null && (key.Companion is not null) != companion)
            {
                return Audit(request, LocalApiDecision.Deny(403, "permission_denied",
                    "key-purpose-mismatch", "This key belongs to a different API."));
            }
            var keyId = key?.KeyId;
            if (keyId is null)
            {
                if (companion || UsesGatewayKeys)
                {
                    var failures = RecordAuthFailure(remote, policy);
                    Publish(new LocalApiAuthFailed(remote, failures));
                    return Audit(request, LocalApiDecision.Deny(401, "invalid_request_error", "auth-failed",
                        "Invalid or missing Local API key."));
                }
                keyId = "";
            }
            ClearAuthFailures(remote);

            var client = ResolveClient(keyId, remote, companion);
            if (client.QuarantinedUntilUtc is { } until && until > _now())
                return Audit(request, LocalApiDecision.Deny(429, "rate_limit_exceeded", "client-quarantined",
                    "This client is temporarily quarantined."), client);
            if ((policy.AllowlistMode || companion) && !client.Approved)
                return Audit(request, LocalApiDecision.Deny(403, "permission_denied", "client-not-approved",
                    "Unknown clients require approval on this machine."), client);

            if (request.Endpoint != LocalApiEndpoint.Models
                && client.AllowedModelIds.Count > 0 && !string.IsNullOrEmpty(request.ModelId)
                && !client.AllowedModelIds.Contains(request.ModelId, StringComparer.OrdinalIgnoreCase))
                return Audit(request, LocalApiDecision.Deny(403, "permission_denied", "model-not-allowed",
                    "This client is not allowed to use the requested model."), client);

            IReadOnlySet<LocalApiCapability> granted = companion && client.AllowedCapabilities is null
                ? new HashSet<LocalApiCapability> { LocalApiCapability.CompanionBridge }
                : GrantedFor(client, policy);
            foreach (var required in RequiredCapabilities(request))
            {
                if (granted.Contains(required)) continue;
                Publish(new LocalApiCapabilityDenied(client.ClientId, required));
                Bump(client, denied: true);
                return Audit(request, LocalApiDecision.Deny(403, "permission_denied",
                    "capability-denied:" + required.ToString().ToLowerInvariant(),
                    $"This client is not allowed to use the '{required}' capability."), client);
            }

            var limit = ValidateLimits(request, policy);
            if (limit is not null)
            {
                Bump(client, denied: true);
                return Audit(request, limit, client);
            }

            Bump(client, denied: false);
            return LocalApiDecision.Allow(client.ClientId, keyId, granted) with { Companion = key?.Companion };
        }
        catch
        {
            return LocalApiDecision.Deny(503, "service_unavailable", "gateway-fault",
                "The local API security gateway is unavailable.");
        }
    }

    public void RecordAccepted(LocalApiDecision decision, LocalApiRequestDescriptor request, string executionMode)
    {
        try
        {
            AppendAudit(new LocalApiAuditEntry(_now(), request.Endpoint, request.ModelId, executionMode,
                decision.ClientId, LabelOf(decision.ClientId), "accepted", "accepted", request.CorrelationId));
            Publish(new LocalApiRequestAccepted(request.Endpoint, request.ModelId, decision.ClientId, executionMode));
        }
        catch { }
    }

    private static IEnumerable<LocalApiCapability> RequiredCapabilities(LocalApiRequestDescriptor request)
    {
        switch (request.Endpoint)
        {
            case LocalApiEndpoint.Companion:
                yield return LocalApiCapability.CompanionBridge;
                yield break;
            case LocalApiEndpoint.Models:
                yield return LocalApiCapability.ListModels;
                yield break;
            case LocalApiEndpoint.Embeddings:
                yield return LocalApiCapability.Embeddings;
                yield break;
            default:
                yield return LocalApiCapability.ChatDirect;
                if (request.Streaming) yield return LocalApiCapability.Streaming;
                if (string.Equals(request.ModelId, AgenticModelId, StringComparison.OrdinalIgnoreCase))
                    yield return LocalApiCapability.AgenticTools;
                yield break;
        }
    }

    private LocalApiDecision? ValidateLimits(LocalApiRequestDescriptor request, LocalApiSecurityPolicy policy)
    {
        if (request.Endpoint == LocalApiEndpoint.Chat)
        {
            if (request.MessageCount > policy.MaxMessages)
                return LocalApiDecision.Deny(400, "invalid_request_error", "too-many-messages",
                    $"Too many messages (limit {policy.MaxMessages}).");
            if (request.LongestMessageChars > policy.MaxMessageChars)
                return LocalApiDecision.Deny(400, "invalid_request_error", "message-too-long",
                    $"A message exceeds the limit of {policy.MaxMessageChars} characters.");
            if (request.ToolSchemaCount > policy.MaxToolSchemas)
                return LocalApiDecision.Deny(400, "invalid_request_error", "too-many-tools",
                    $"Too many tool schemas (limit {policy.MaxToolSchemas}).");
            if (request.RequestedTokens > policy.MaxRequestedTokens)
                return LocalApiDecision.Deny(400, "invalid_request_error", "max-tokens-too-large",
                    $"Requested tokens exceed the limit of {policy.MaxRequestedTokens}.");
        }
        if (request.Endpoint == LocalApiEndpoint.Embeddings && request.EmbeddingBatchSize > policy.MaxEmbeddingBatch)
            return LocalApiDecision.Deny(400, "invalid_request_error", "embedding-batch-too-large",
                $"Embedding batch exceeds the limit of {policy.MaxEmbeddingBatch}.");
        return null;
    }


    public (string KeyId, string RawKey) GenerateKey(string label)
        => CreateKey(label, null);

    public (string KeyId, string RawKey) GenerateCompanionKey(
        string label, string? workspace, bool allowEdits, bool useConfiguredTaskModel = false, bool allowTerminal = false)
    {
        var root = string.IsNullOrWhiteSpace(workspace) ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        if (root is not null && (!Path.IsPathFullyQualified(workspace!) || !Directory.Exists(root)
            || root.Equals(Path.GetPathRoot(root), StringComparison.OrdinalIgnoreCase)
            || File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint)))
        {
            throw new ArgumentException("Choose an existing project folder.", nameof(workspace));
        }
        if (allowEdits && root is null)
            throw new ArgumentException("An approved project folder is required for editing.", nameof(workspace));
        if (useConfiguredTaskModel && root is null)
            throw new ArgumentException("An approved project folder is required for tasks.", nameof(workspace));
        if (allowTerminal && !allowEdits)
            throw new ArgumentException("Terminal tasks require workspace edit permission.", nameof(allowTerminal));

        return CreateKey(label,
            new CompanionPairing(Guid.NewGuid().ToString("N"), root, allowEdits, useConfiguredTaskModel, allowTerminal));
    }

    public string RegisterEmbeddedCompanionKey(
        string rawKey, string? workspace, bool allowEdits, bool useConfiguredTaskModel = false, bool allowTerminal = false)
    {
        if (string.IsNullOrWhiteSpace(rawKey) || rawKey.Length < 32)
            throw new ArgumentException("The embedded launch secret is too short.", nameof(rawKey));
        var probe = GenerateCompanionPairingShape(workspace, allowEdits, useConfiguredTaskModel, allowTerminal);
        var record = new LocalApiKeyRecord("companion-embedded", Hash(rawKey), "Embedded companion", _now())
        {
            Companion = probe with { ScopeId = EmbeddedScopeId },
        };
        lock (_gate)
        {
            for (var i = 0; i < _keys.Count; i++)
                if (!_keys[i].Revoked && _keys[i].Companion is not null && _keys[i].KeyId.StartsWith("companion-embedded", StringComparison.Ordinal))
                    _keys[i] = _keys[i] with { Revoked = true, RevokedUtc = _now() };
            _keys.RemoveAll(k => k.KeyId == record.KeyId);
            _keys.Add(record);
            _clients.Remove(Hash(record.KeyId + "|127.0.0.1")[..16]);
        }
        RaiseChanged();
        return record.KeyId;
    }

    public const string EmbeddedScopeId = "6c617469612d656d6265646465643030";

    private static CompanionPairing GenerateCompanionPairingShape(string? workspace, bool allowEdits, bool useConfiguredTaskModel, bool allowTerminal)
    {
        var root = string.IsNullOrWhiteSpace(workspace) ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        if (root is not null && (!Path.IsPathFullyQualified(workspace!) || !Directory.Exists(root)
            || root.Equals(Path.GetPathRoot(root), StringComparison.OrdinalIgnoreCase)
            || File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint)))
            throw new ArgumentException("Choose an existing project folder.", nameof(workspace));
        if (allowEdits && root is null) throw new ArgumentException("An approved project folder is required for editing.", nameof(workspace));
        if (useConfiguredTaskModel && root is null) throw new ArgumentException("An approved project folder is required for tasks.", nameof(workspace));
        if (allowTerminal && !allowEdits) throw new ArgumentException("Terminal tasks require workspace edit permission.", nameof(allowTerminal));
        return new CompanionPairing("", root, allowEdits, useConfiguredTaskModel, allowTerminal);
    }

    public bool IsCompanionKeyActive(string keyId, string? clientId = null)
    {
        lock (_gate)
        {
            if (!_keys.Any(k => k.KeyId == keyId && !k.Revoked && k.Companion is not null)) return false;
            if (clientId is null) return true;
            return _clients.TryGetValue(clientId, out var client) && client.KeyId == keyId && client.Approved
                && (client.QuarantinedUntilUtc is null || client.QuarantinedUntilUtc <= _now())
                && (client.AllowedCapabilities is null || client.AllowedCapabilities.Contains(LocalApiCapability.CompanionBridge));
        }
    }

    private (string KeyId, string RawKey) CreateKey(
        string label, CompanionPairing? pairing, string? oldKeyId = null)
    {
        var raw = (pairing is null ? "tk-" : "tc-")
            + Convert.ToHexString(RandomNumberGenerator.GetBytes(pairing is null ? 24 : 32)).ToLowerInvariant();
        var keyId = pairing is null ? "key-" + Guid.NewGuid().ToString("N")[..8] : "companion-" + Guid.NewGuid().ToString("N");
        var record = new LocalApiKeyRecord(keyId, Hash(raw), Clip(label, 60), _now())
        {
            Companion = pairing,
        };
        lock (_gate)
        {
            var index = oldKeyId is null ? -1 : _keys.FindIndex(k => k.KeyId == oldKeyId && !k.Revoked);
            if (oldKeyId is not null && index < 0)
                throw new InvalidOperationException("API key is no longer active.");
            var previous = index < 0 ? null : _keys[index];
            if (previous is not null)
                _keys[index] = previous with { Revoked = true, RevokedUtc = _now() };
            _keys.Add(record);
            if (!SaveState())
            {
                _keys.Remove(record);
                if (previous is not null) _keys[index] = previous;
                throw new IOException("Unable to save the Local API key.");
            }
        }
        if (oldKeyId is not null) Publish(new LocalApiKeyRotated(oldKeyId, record.KeyId));
        RaiseChanged();
        return (record.KeyId, raw);
    }

    public bool RevokeKey(string keyId)
    {
        lock (_gate)
        {
            var index = _keys.FindIndex(k => k.KeyId == keyId && !k.Revoked);
            if (index < 0) return false;
            var previous = _keys[index];
            _keys[index] = previous with { Revoked = true, RevokedUtc = _now() };
            if (!SaveState())
            {
                _keys[index] = previous;
                return false;
            }
        }
        Publish(new LocalApiKeyRevoked(keyId));
        RaiseChanged();
        return true;
    }

    public (string KeyId, string RawKey) RotateKey(string oldKeyId, string label)
    {
        CompanionPairing? pairing;
        lock (_gate)
        {
            var previous = _keys.FirstOrDefault(k => k.KeyId == oldKeyId && !k.Revoked)
                ?? throw new InvalidOperationException("API key is no longer active.");
            pairing = previous.Companion;
        }
        return CreateKey(label, pairing, oldKeyId);
    }

    public IReadOnlyList<LocalApiKeyRecord> Keys()
    {
        lock (_gate) return _keys.ToList();
    }

    private LocalApiKeyRecord? VerifyKey(string? presented)
    {
        if (string.IsNullOrEmpty(presented)) return null;
        var presentedHash = Encoding.UTF8.GetBytes(Hash(presented));
        lock (_gate)
        {
            foreach (var key in _keys)
            {
                if (key.Revoked) continue;
                if (CryptographicOperations.FixedTimeEquals(presentedHash, Encoding.UTF8.GetBytes(key.Sha256)))
                    return key;
            }
        }
        return null;
    }


    private LocalApiClient ResolveClient(string keyId, string remote, bool companion = false)
    {
        var clientId = Hash(keyId + "|" + remote)[..16];
        lock (_gate)
        {
            if (_clients.TryGetValue(clientId, out var existing))
            {
                var updated = existing with { LastSeenUtc = _now() };
                _clients[clientId] = updated;
                return updated;
            }
            var client = new LocalApiClient
            {
                ClientId = clientId,
                KeyId = keyId,
                RemoteAddress = Clip(remote, 60),
                FirstSeenUtc = _now(),
                LastSeenUtc = _now(),
                Approved = companion,
            };
            _clients[clientId] = client;
            Publish(new LocalApiClientDiscovered(clientId));
            SaveState();
            return client;
        }
    }

    private IReadOnlySet<LocalApiCapability> GrantedFor(LocalApiClient client, LocalApiSecurityPolicy policy)
        => client.AllowedCapabilities is null
            ? LocalApiCapabilityPolicy.Defaults(policy.EmbeddingsEnabled)
            : new HashSet<LocalApiCapability>(client.AllowedCapabilities);

    public IReadOnlyList<LocalApiClient> Clients()
    {
        lock (_gate) return _clients.Values.OrderByDescending(c => c.LastSeenUtc).ToList();
    }

    public bool SetClientLabel(string clientId, string label) => Mutate(clientId, c => c with { Label = Clip(label, 60) });

    public bool ApproveClient(string clientId)
    {
        var ok = Mutate(clientId, c => c with { Approved = true });
        if (ok) Publish(new LocalApiClientApproved(clientId));
        return ok;
    }

    public bool DenyClient(string clientId)
    {
        var ok = Mutate(clientId, c => c with { Approved = false });
        if (ok) Publish(new LocalApiClientDenied(clientId));
        return ok;
    }

    public bool SetClientCapabilities(string clientId, IReadOnlyList<LocalApiCapability>? capabilities)
        => Mutate(clientId, c => c with { AllowedCapabilities = capabilities });

    public bool SetClientModels(string clientId, IReadOnlyList<string> modelIds)
        => Mutate(clientId, c => c with { AllowedModelIds = modelIds ?? Array.Empty<string>() });

    public bool QuarantineClient(string clientId, TimeSpan duration)
    {
        var ok = Mutate(clientId, c => c with { QuarantinedUntilUtc = _now() + duration });
        if (ok) Publish(new LocalApiClientQuarantined(clientId, duration.TotalMinutes));
        return ok;
    }

    private bool Mutate(string clientId, Func<LocalApiClient, LocalApiClient> change)
    {
        lock (_gate)
        {
            if (!_clients.TryGetValue(clientId, out var client)) return false;
            _clients[clientId] = change(client);
        }
        SaveState();
        RaiseChanged();
        return true;
    }

    private void Bump(LocalApiClient client, bool denied)
    {
        lock (_gate)
        {
            if (!_clients.TryGetValue(client.ClientId, out var current)) return;
            _clients[client.ClientId] = current with
            {
                RequestCount = current.RequestCount + 1,
                DeniedCount = current.DeniedCount + (denied ? 1 : 0),
                LastSeenUtc = _now(),
            };
        }
    }

    private string LabelOf(string clientId)
    {
        lock (_gate) return _clients.TryGetValue(clientId, out var c) ? c.Label : "";
    }


    private int RecordAuthFailure(string remote, LocalApiSecurityPolicy policy)
    {
        lock (_gate)
        {
            var entry = _authFailures.TryGetValue(remote, out var f) ? f : (0, _now(), (DateTimeOffset?)null);
            var count = entry.Item1 + 1;
            DateTimeOffset? quarantine = entry.Item3;
            if (count >= policy.AuthFailureQuarantineThreshold)
                quarantine = _now() + policy.AbuseQuarantine;
            _authFailures[remote] = (count, _now(), quarantine);
            return count;
        }
    }

    private void ClearAuthFailures(string remote)
    {
        lock (_gate) _authFailures.Remove(remote);
    }

    public IReadOnlyList<LocalApiAuthFailure> AuthFailures(int max = 20)
    {
        lock (_gate)
            return _authFailures.OrderByDescending(p => p.Value.LastUtc).Take(Math.Clamp(max, 1, 100))
                .Select(p => new LocalApiAuthFailure(p.Key, p.Value.Count, p.Value.LastUtc,
                    p.Value.QuarantinedUntil is { } q && q > _now()))
                .ToList();
    }

    private LocalApiDecision Audit(LocalApiRequestDescriptor request, LocalApiDecision decision,
        LocalApiClient? client = null, bool accepted = false, string mode = "")
    {
        var withClient = client is null ? decision : decision with { ClientId = client.ClientId };
        AppendAudit(new LocalApiAuditEntry(_now(), request.Endpoint, request.ModelId,
            accepted ? mode : "", withClient.ClientId, client?.Label ?? "",
            accepted ? "accepted" : "rejected", withClient.ReasonCode, request.CorrelationId));
        if (!accepted) Publish(new LocalApiRequestRejected(request.Endpoint, withClient.ReasonCode, withClient.ClientId));
        return withClient;
    }

    private void AppendAudit(LocalApiAuditEntry entry)
    {
        lock (_gate)
        {
            _audit.Add(entry);
            while (_audit.Count > MaxAudit) _audit.RemoveAt(0);
        }
    }

    public IReadOnlyList<LocalApiAuditEntry> Audit(int max = 50)
    {
        lock (_gate) return _audit.TakeLast(Math.Clamp(max, 1, MaxAudit)).ToList();
    }

    public LocalApiPostureReport Posture(bool enabled, string effectiveHost)
    {
        var policy = SafePolicy();
        lock (_gate)
        {
            var highRisk = new List<string>();
            var cloudAny = false;
            var memoryAny = false;
            foreach (var client in _clients.Values)
            {
                foreach (var cap in client.AllowedCapabilities ?? Array.Empty<LocalApiCapability>())
                {
                    if (LocalApiCapabilityPolicy.HighRisk.Contains(cap) && !highRisk.Contains(cap.ToString())) highRisk.Add(cap.ToString());
                    if (cap == LocalApiCapability.CloudFallback) cloudAny = true;
                    if (cap is LocalApiCapability.MemoryWriteOrDreaming or LocalApiCapability.LearningTrigger) memoryAny = true;
                }
            }
            var recentDenied = _audit.Count(a => a.Decision == "rejected");
            return new LocalApiPostureReport(enabled, effectiveHost,
                policy.Exposure.IsExposed(effectiveHost),
                HasActiveKey,
                _keys.Count(k => !k.Revoked),
                _clients.Count,
                _clients.Values.Count(c => c.Approved),
                policy.AllowlistMode,
                policy.Cors.Enabled,
                policy.Cors.Enabled && policy.Cors.AllowedOrigins.Contains("*"),
                highRisk,
                recentDenied,
                _authFailures.Sum(p => p.Value.Count),
                cloudAny, memoryAny);
        }
    }


    private LocalApiSecurityPolicy SafePolicy()
    {
        try { return _policy() ?? new LocalApiSecurityPolicy(); } catch { return new LocalApiSecurityPolicy(); }
    }

    private static string Hash(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static string Clip(string s, int max) => string.IsNullOrEmpty(s) ? "" : s.Length <= max ? s : s[..max];

    private sealed class GatewayState
    {
        [JsonRequired]
        public List<LocalApiKeyRecord> Keys { get; set; } = new();
        public List<LocalApiClient> Clients { get; set; } = new();
        public bool GatewayKeysRequired { get; set; }
    }

    private void LoadState()
    {
        if (string.IsNullOrEmpty(_statePath)) return;
        try
        {
            var state = JsonSerializer.Deserialize<GatewayState>(File.ReadAllText(_statePath), Json);
            if (state?.Keys is null || state.Clients is null)
                throw new JsonException("The local API key store is incomplete.");
            lock (_gate)
            {
                _gatewayKeysRequired = state.GatewayKeysRequired;
                _keys.Clear();
                _keys.AddRange(state.Keys.Where(key => key.KeyId != "companion-embedded"));
                _clients.Clear();
                foreach (var client in state.Clients.Where(client => client.KeyId != "companion-embedded")) _clients[client.ClientId] = client;
            }
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch { _gatewayKeysRequired = true; }
    }

    private bool SaveState()
    {
        if (string.IsNullOrEmpty(_statePath)) return true;
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(_statePath));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            lock (_gate)
            {
                var state = new GatewayState
                {
                    Keys = _keys.Where(key => key.KeyId != "companion-embedded").ToList(),
                    Clients = _clients.Values.Where(client => client.KeyId != "companion-embedded").ToList(),
                    GatewayKeysRequired = UsesGatewayKeys,
                };
                var temporaryPath = _statePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        JsonSerializer.Serialize(stream, state, Json);
                        stream.Flush(flushToDisk: true);
                    }
                    File.Move(temporaryPath, _statePath, overwrite: true);
                }
                finally { try { File.Delete(temporaryPath); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
            }
            return true;
        }
        catch { return false; }
    }

    private void Publish(DomainEvent evt)
    {
        try { _bus?.Publish(evt with { Source = "LocalApi" }); } catch { }
    }

    private void RaiseChanged()
    {
        try { Changed?.Invoke(); } catch { }
    }
}
