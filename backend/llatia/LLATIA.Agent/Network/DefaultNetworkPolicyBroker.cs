using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LLATIA.Agent.Config;
using LLATIA.Agent.SafetyTwin;

namespace LLATIA.Agent.Network;

public sealed class DefaultNetworkPolicyBroker : INetworkPolicyBroker
{
    private readonly IReadOnlyList<NetworkPolicyRule> _rules;
    private readonly INetworkPolicyLedger _ledger;
    private readonly ConcurrentDictionary<string, NetworkEndpointGrant> _endpointGrants =
        new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _grantGate = new(1, 1);
    private readonly string _basePolicyHash;
    private readonly Func<NetworkRequestContext, CancellationToken, ValueTask<NetworkPolicyRule?>>? _configuredProviderRule;

    public DefaultNetworkPolicyBroker(
        NetworkPolicyOptions? options = null,
        INetworkPolicyLedger? ledger = null,
        Func<NetworkRequestContext, CancellationToken, ValueTask<NetworkPolicyRule?>>? configuredProviderRule = null)
    {
        options ??= new NetworkPolicyOptions();
        Mode = options.Mode;
        EnterpriseLocked = options.EnterpriseLocked || options.Mode == NetworkPolicyMode.Managed;
        _rules = options.Rules.ToArray();
        _ledger = ledger ?? new InMemoryNetworkPolicyLedger();
        _configuredProviderRule = configuredProviderRule;
        _basePolicyHash = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(options))))
            .ToLowerInvariant();
        PolicyHash = _basePolicyHash;
    }

    public NetworkPolicyMode Mode { get; }

    public string PolicyHash { get; private set; }

    public bool EnterpriseLocked { get; }

    public NetworkPolicyPreview Preview
    {
        get
        {
            CleanupExpiredGrants();
            var rules = _rules.Select(ToPreview)
                .Concat(GetEndpointGrants().Select(grant => new NetworkPolicyRulePreview(
                    $"temporary-{grant.Id}",
                    grant.Purpose,
                    [grant.Domain],
                    [grant.Port],
                    ["CONNECT"],
                    NetworkDataClassification.Credential,
                    AllowsPrivateAddresses: true,
                    RequiresApproval: false)))
                .ToArray();
            return new NetworkPolicyPreview(Mode, EnterpriseLocked, PolicyHash, rules);
        }
    }

    public async ValueTask<NetworkDecision> AuthorizeAsync(
        NetworkRequestContext request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        if (Mode == NetworkPolicyMode.Offline && request.Purpose != NetworkPurpose.LocalModel)
        {
            return await DenyAsync(request, "offline", "offline_mode", cancellationToken)
                .ConfigureAwait(false);
        }

        if (!TryValidateRequest(request, out var validationError))
        {
            return await DenyAsync(request, "validation", validationError, cancellationToken)
                .ConfigureAwait(false);
        }

        SafetyTwinRuntime.AuthorizeNetwork(request);

        CleanupExpiredGrants();
        var rule = _rules.FirstOrDefault(candidate => Matches(candidate, request))
                   ?? FindTemporaryGrantRule(request);
        if (rule is null && !EnterpriseLocked && _configuredProviderRule is not null)
        {
            var configured = await _configuredProviderRule(request, cancellationToken).ConfigureAwait(false);
            if (configured is not null && Matches(configured, request)) rule = configured;
        }
        if (rule is null)
        {
            return await DenyAsync(request, "default-deny", "no_matching_rule", cancellationToken)
                .ConfigureAwait(false);
        }

        var (destination, resolutionError) = await NetworkDestinationGuard.ResolveAsync(
            request.Uri,
            allowSsh: request.Purpose == NetworkPurpose.RemoteExecution,
            cancellationToken).ConfigureAwait(false);
        if (destination is null)
        {
            return await DenyAsync(
                    request,
                    rule.Id,
                    resolutionError ?? "destination_rejected",
                    cancellationToken)
                .ConfigureAwait(false);
        }

        if (destination.ContainsPrivateAddress && !rule.AllowPrivateAddresses)
        {
            return await DenyAsync(request, rule.Id, "private_destination", cancellationToken)
                .ConfigureAwait(false);
        }

        if (request.RedirectHop > 0
            && !string.IsNullOrWhiteSpace(request.PreviousOriginHost)
            && !string.Equals(
                NormalizeHost(request.PreviousOriginHost),
                NormalizeHost(request.Uri.IdnHost),
                StringComparison.OrdinalIgnoreCase)
            && !rule.AllowCrossDomainRedirect)
        {
            return await DenyAsync(request, rule.Id, "cross_domain_redirect", cancellationToken)
                .ConfigureAwait(false);
        }

        var constraints = new NetworkPolicyConstraints(
            Math.Min(request.RequestedMaximumUploadBytes, rule.MaximumUploadBytes),
            Math.Min(request.RequestedMaximumDownloadBytes, rule.MaximumDownloadBytes),
            rule.MaximumRedirectHops,
            IntersectMimeTypes(request.AcceptedMimeTypes, rule.AllowedMimeTypes),
            rule.AllowCrossDomainRedirect);
        var decisionKind = rule.RequiresApproval
            ? NetworkDecisionKind.RequireApproval
            : NetworkDecisionKind.Allow;
        var unsigned = CreateReceipt(
            request,
            decisionKind,
            rule.Id,
            rule.RequiresApproval ? "approval_required" : "rule_allowed");

        try
        {
            var receipt = await _ledger.AppendAsync(unsigned, cancellationToken).ConfigureAwait(false);
            return new NetworkDecision(
                decisionKind,
                rule.Id,
                unsigned.Reason,
                PolicyHash,
                destination.Addresses,
                constraints,
                receipt);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return new NetworkDecision(
                NetworkDecisionKind.Deny,
                "audit-fail-closed",
                "policy_ledger_unavailable",
                PolicyHash,
                [],
                null,
                null);
        }
    }

    public IReadOnlyList<NetworkPolicyReceipt> GetRecentReceipts(int maximum = 50)
        => _ledger.Recent(Math.Clamp(maximum, 0, 256));

    public async ValueTask<NetworkPolicyReceipt> RecordMutationAsync(
        NetworkPolicyMutation mutation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mutation);
        if (string.IsNullOrWhiteSpace(mutation.Action)
            || string.IsNullOrWhiteSpace(mutation.Target)
            || string.IsNullOrWhiteSpace(mutation.Reason)
            || string.IsNullOrWhiteSpace(mutation.Actor))
        {
            throw new ArgumentException("Policy mutation audit fields are required.", nameof(mutation));
        }
        var target = mutation.Target.Trim().TrimEnd('.').ToLowerInvariant();
        if (target.Length > 253 || target.Any(character => char.IsControl(character) || character is '/' or '\\' or '?' or '#'))
        {
            throw new ArgumentException("Policy mutation target is not a normalized domain.", nameof(mutation));
        }
        var receipt = new NetworkPolicyReceipt(
            Guid.NewGuid().ToString("N"),
            DateTimeOffset.UtcNow,
            NetworkDecisionKind.Allow,
            "policy-mutation",
            Bound(mutation.Reason, 160),
            NetworkPurpose.Unknown,
            Bound(mutation.Actor, 80),
            "settings",
            Bound(mutation.Action, 32).ToUpperInvariant(),
            $"policy://{target}:0",
            0,
            NetworkDataClassification.Public,
            string.IsNullOrWhiteSpace(mutation.NewPolicyHash)
                ? PolicyHash
                : Bound(mutation.NewPolicyHash, 128),
            string.Empty,
            string.Empty)
        {
            MutationOldPolicyHash = Bound(mutation.OldPolicyHash, 128),
            MutationNewPolicyHash = Bound(mutation.NewPolicyHash, 128),
        };
        return await _ledger.AppendAsync(receipt, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<NetworkEndpointGrant> ApproveEndpointAsync(
        NetworkEndpointGrantRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Mode != NetworkPolicyMode.Restricted || EnterpriseLocked)
        {
            throw new UnauthorizedAccessException(
                "Endpoint grants can be approved only in an unlocked personal Restricted policy.");
        }
        if (request.Purpose != NetworkPurpose.RemoteExecution)
        {
            throw new ArgumentException("Temporary endpoint grants are scoped to RemoteExecution.", nameof(request));
        }
        var domain = NormalizeHost(request.Domain);
        if (domain.Length == 0
            || domain.Contains('*')
            || IPAddress.TryParse(domain, out _)
            || Uri.CheckHostName(domain) != UriHostNameType.Dns)
        {
            throw new ArgumentException("An exact public DNS name is required.", nameof(request));
        }
        if (request.Port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(request));
        }
        if (request.Lifetime <= TimeSpan.Zero || request.Lifetime > TimeSpan.FromHours(8))
        {
            throw new ArgumentOutOfRangeException(nameof(request), "Endpoint grants last at most eight hours.");
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Reason);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Actor);

        await _grantGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            CleanupExpiredGrants();
            var oldHash = PolicyHash;
            var now = DateTimeOffset.UtcNow;
            var id = $"netgrant_{Guid.NewGuid():N}";
            var pending = new NetworkEndpointGrant(
                id,
                domain,
                request.Port,
                request.Purpose,
                now,
                now + request.Lifetime,
                Bound(request.Reason, 160),
                Bound(request.Actor, 80),
                string.Empty,
                string.Empty);
            _endpointGrants[id] = pending;
            PolicyHash = ComputeEffectivePolicyHash();
            try
            {
                var receipt = await RecordMutationAsync(
                        new NetworkPolicyMutation(
                            "endpoint-grant",
                            $"{domain}:{request.Port}",
                            pending.Reason,
                            pending.Actor,
                            oldHash,
                            PolicyHash),
                        cancellationToken)
                    .ConfigureAwait(false);
                var approved = pending with { PolicyHash = PolicyHash, ReceiptId = receipt.Id };
                _endpointGrants[id] = approved;
                return approved;
            }
            catch
            {
                _endpointGrants.TryRemove(id, out _);
                PolicyHash = oldHash;
                throw;
            }
        }
        finally
        {
            _grantGate.Release();
        }
    }

    public async ValueTask<bool> RevokeEndpointAsync(
        string grantId,
        string actor,
        string reason,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(grantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        if (EnterpriseLocked)
        {
            throw new UnauthorizedAccessException("Managed network policy grants can be revoked only by an administrator.");
        }
        await _grantGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_endpointGrants.TryRemove(grantId, out var removed))
            {
                return false;
            }
            var oldHash = PolicyHash;
            PolicyHash = ComputeEffectivePolicyHash();
            try
            {
                _ = await RecordMutationAsync(
                        new NetworkPolicyMutation(
                            "endpoint-revoke",
                            $"{removed.Domain}:{removed.Port}",
                            Bound(reason, 160),
                            Bound(actor, 80),
                            oldHash,
                            PolicyHash),
                        cancellationToken)
                    .ConfigureAwait(false);
                return true;
            }
            catch
            {
                _endpointGrants[grantId] = removed;
                PolicyHash = oldHash;
                throw;
            }
        }
        finally
        {
            _grantGate.Release();
        }
    }

    public IReadOnlyList<NetworkEndpointGrant> GetEndpointGrants()
    {
        CleanupExpiredGrants();
        return _endpointGrants.Values
            .Where(grant => grant.ExpiresUtc > DateTimeOffset.UtcNow)
            .OrderBy(grant => grant.ExpiresUtc)
            .ToArray();
    }

    private async ValueTask<NetworkDecision> DenyAsync(
        NetworkRequestContext request,
        string ruleId,
        string reason,
        CancellationToken cancellationToken)
    {
        NetworkPolicyReceipt? receipt = null;
        try
        {
            receipt = await _ledger.AppendAsync(
                    CreateReceipt(request, NetworkDecisionKind.Deny, ruleId, reason),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
        }

        return new NetworkDecision(
            NetworkDecisionKind.Deny,
            ruleId,
            reason,
            PolicyHash,
            [],
            null,
            receipt);
    }

    private NetworkPolicyReceipt CreateReceipt(
        NetworkRequestContext request,
        NetworkDecisionKind decision,
        string ruleId,
        string reason)
    {
        var port = ResolvePort(request.Uri);
        var origin = $"{request.Uri.Scheme.ToLowerInvariant()}://{NormalizeHost(request.Uri.IdnHost)}:{port}";
        return new NetworkPolicyReceipt(
            Guid.NewGuid().ToString("N"),
            DateTimeOffset.UtcNow,
            decision,
            ruleId,
            reason,
            request.Purpose,
            Bound(request.ExecutionProfileId, 80),
            Bound(request.ToolName, 120),
            request.Method.ToUpperInvariant(),
            origin,
            request.RedirectHop,
            request.DataClassification,
            PolicyHash,
            string.Empty,
            string.Empty);
    }

    private static bool TryValidateRequest(NetworkRequestContext request, out string error)
    {
        var isHttp = request.Uri.Scheme == Uri.UriSchemeHttp
                     || request.Uri.Scheme == Uri.UriSchemeHttps;
        var isRemoteSsh = request.Purpose == NetworkPurpose.RemoteExecution
                          && string.Equals(request.Uri.Scheme, "ssh", StringComparison.OrdinalIgnoreCase);
        if (!request.Uri.IsAbsoluteUri
            || (!isHttp && !isRemoteSsh)
            || string.IsNullOrWhiteSpace(request.Uri.Host)
            || !string.IsNullOrEmpty(request.Uri.UserInfo))
        {
            error = "invalid_uri";
            return false;
        }

        if (string.IsNullOrWhiteSpace(request.Method)
            || request.RedirectHop < 0
            || request.RequestedMaximumUploadBytes <= 0
            || request.RequestedMaximumDownloadBytes <= 0)
        {
            error = "invalid_request_context";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private static bool Matches(NetworkPolicyRule rule, NetworkRequestContext request)
    {
        if (rule.Purpose != request.Purpose
            || !MatchesValue(rule.ExecutionProfiles, request.ExecutionProfileId)
            || !MatchesValue(rule.Tools, request.ToolName)
            || !MatchesValue(rule.Methods, request.Method)
            || request.DataClassification > rule.MaximumDataClassification
            || request.RedirectHop > rule.MaximumRedirectHops)
        {
            return false;
        }

        var port = ResolvePort(request.Uri);
        return (rule.Ports.Count == 0 || rule.Ports.Contains(port))
               && rule.Domains.Any(domain => MatchesDomain(domain, request.Uri.IdnHost));
    }

    private static bool MatchesValue(IReadOnlyList<string> values, string actual)
        => values.Count == 0
           || values.Any(value => value == "*"
                                  || string.Equals(value, actual, StringComparison.OrdinalIgnoreCase));

    private static bool MatchesDomain(string pattern, string host)
    {
        var normalizedPattern = NormalizeHost(pattern);
        var normalizedHost = NormalizeHost(host);
        if (normalizedPattern == "*")
        {
            return true;
        }
        if (normalizedPattern.StartsWith("*.", StringComparison.Ordinal))
        {
            var suffix = normalizedPattern[2..];
            return normalizedHost.Equals(suffix, StringComparison.OrdinalIgnoreCase)
                   || normalizedHost.EndsWith('.' + suffix, StringComparison.OrdinalIgnoreCase);
        }
        return normalizedHost.Equals(normalizedPattern, StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<string> IntersectMimeTypes(
        IReadOnlyList<string> requested,
        IReadOnlyList<string> allowed)
    {
        if (requested.Count == 0)
        {
            return allowed.ToArray();
        }
        if (allowed.Count == 0)
        {
            return requested.ToArray();
        }
        return requested
            .Where(item => allowed.Any(allowedItem => MimeMatches(allowedItem, item)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    internal static bool MimeMatches(string pattern, string value)
    {
        var normalizedPattern = pattern.Split(';')[0].Trim();
        var normalizedValue = value.Split(';')[0].Trim();
        return normalizedPattern == "*/*"
               || string.Equals(normalizedPattern, normalizedValue, StringComparison.OrdinalIgnoreCase)
               || (normalizedPattern.Equals("application/json", StringComparison.OrdinalIgnoreCase)
                   && normalizedValue.StartsWith("application/", StringComparison.OrdinalIgnoreCase)
                   && normalizedValue.EndsWith("+json", StringComparison.OrdinalIgnoreCase))
               || (normalizedPattern.EndsWith("/*", StringComparison.Ordinal)
                   && normalizedValue.StartsWith(
                       normalizedPattern[..^1],
                       StringComparison.OrdinalIgnoreCase));
    }

    private static string NormalizeHost(string host) => host.Trim().TrimEnd('.').ToLowerInvariant();

    private static int ResolvePort(Uri uri)
    {
        if (!uri.IsDefaultPort)
        {
            return uri.Port;
        }
        return uri.Scheme switch
        {
            "https" => 443,
            "http" => 80,
            "ssh" => 22,
            _ => uri.Port,
        };
    }

    private NetworkPolicyRule? FindTemporaryGrantRule(NetworkRequestContext request)
    {
        if (request.Purpose != NetworkPurpose.RemoteExecution
            || !string.Equals(request.Method, "CONNECT", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var host = NormalizeHost(request.Uri.IdnHost);
        var port = ResolvePort(request.Uri);
        var grant = _endpointGrants.Values.FirstOrDefault(candidate =>
            candidate.ExpiresUtc > DateTimeOffset.UtcNow
            && candidate.Purpose == request.Purpose
            && candidate.Port == port
            && string.Equals(candidate.Domain, host, StringComparison.OrdinalIgnoreCase));
        return grant is null
            ? null
            : new NetworkPolicyRule
            {
                Id = $"temporary-{grant.Id}",
                Purpose = NetworkPurpose.RemoteExecution,
                Domains = [grant.Domain],
                Ports = [grant.Port],
                Methods = ["CONNECT"],
                ExecutionProfiles = ["desktop-remote"],
                Tools = ["remote.connect"],
                MaximumDataClassification = NetworkDataClassification.Credential,
                AllowPrivateAddresses = true,
                MaximumUploadBytes = 128L * 1024 * 1024,
                MaximumDownloadBytes = 128L * 1024 * 1024,
                AllowedMimeTypes = ["application/octet-stream"],
            };
    }

    private void CleanupExpiredGrants()
    {
        var now = DateTimeOffset.UtcNow;
        var changed = false;
        foreach (var pair in _endpointGrants)
        {
            if (pair.Value.ExpiresUtc <= now
                && _endpointGrants.TryRemove(new KeyValuePair<string, NetworkEndpointGrant>(pair.Key, pair.Value)))
            {
                changed = true;
            }
        }
        if (changed)
        {
            PolicyHash = ComputeEffectivePolicyHash();
        }
    }

    private string ComputeEffectivePolicyHash()
    {
        var grants = _endpointGrants.Values
            .OrderBy(grant => grant.Id, StringComparer.Ordinal)
            .Select(grant => new { grant.Id, grant.Domain, grant.Port, grant.Purpose, grant.ExpiresUtc })
            .ToArray();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                JsonSerializer.Serialize(new { Base = _basePolicyHash, Grants = grants }))))
            .ToLowerInvariant();
    }

    private static NetworkPolicyRulePreview ToPreview(NetworkPolicyRule rule) => new(
        rule.Id,
        rule.Purpose,
        rule.Domains.ToArray(),
        rule.Ports.ToArray(),
        rule.Methods.ToArray(),
        rule.MaximumDataClassification,
        rule.AllowPrivateAddresses,
        rule.RequiresApproval);

    private static string Bound(string value, int maximum)
        => string.IsNullOrWhiteSpace(value)
            ? "unknown"
            : value.Trim()[..Math.Min(value.Trim().Length, maximum)];
}

public static class DesktopNetworkPolicyFactory
{
    private static readonly string[] ProviderDomains =
    [
        "api.openai.com", "chatgpt.com", "api.anthropic.com", "openrouter.ai",
        "inference-api.nousresearch.com", "generativelanguage.googleapis.com",
        "api.z.ai", "api.x.ai", "dashscope.aliyuncs.com", "api.moonshot.ai",
        "api.moonshot.cn", "api.minimax.io", "api.minimaxi.com", "api.deepseek.com",
        "integrate.api.nvidia.com", "router.huggingface.co", "api.xiaomimimo.com",
        "api.arcee.ai", "api.kilo.ai", "api.kimi.com", "ollama.com",
    ];

    private static readonly string[] SearchDomains =
    [
        "api.search.brave.com", "html.duckduckgo.com", "duckduckgo.com",
        "api.tavily.com", "api.x.ai",
    ];

    public static DefaultNetworkPolicyBroker Create(
        AgentConfigSnapshot configuration,
        AgentHome home)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(home);

        var modeText = ReadString(configuration.Resolve("network.mode")).ToLowerInvariant();
        var enterpriseLocked = IsTruthy(configuration.Resolve("network.enterprise_locked"))
                               || IsTruthy(configuration.Resolve("network.managed"));
        var mode = modeText switch
        {
            "offline" => NetworkPolicyMode.Offline,
            "managed" => NetworkPolicyMode.Managed,
            _ when enterpriseLocked => NetworkPolicyMode.Managed,
            _ => NetworkPolicyMode.Restricted,
        };
        var approvedDomains = ReadStrings(configuration.Resolve("network.allowed_domains"))
            .Select(NormalizeConfiguredDomain)
            .Where(item => item.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var approvedPorts = ReadStrings(configuration.Resolve("network.allowed_ports"))
            .Select(item => int.TryParse(item, NumberStyles.Integer, CultureInfo.InvariantCulture, out var port)
                ? port
                : 0)
            .Where(port => port is > 0 and <= 65535)
            .Distinct()
            .ToArray();
        if (approvedPorts.Length == 0)
        {
            approvedPorts = [443];
        }

        var rules = new List<NetworkPolicyRule>
        {
            new()
            {
                Id = "builtin-provider-inference",
                Purpose = NetworkPurpose.ProviderInference,
                Domains = ProviderDomains,
                Methods = ["POST"],
                MaximumDataClassification = NetworkDataClassification.Credential,
                MaximumUploadBytes = 16L * 1024 * 1024,
                MaximumDownloadBytes = 64L * 1024 * 1024,
                AllowedMimeTypes = ["application/json", "text/event-stream", "application/x-ndjson", "text/plain"],
            },
            new()
            {
                Id = "builtin-model-metadata",
                Purpose = NetworkPurpose.ModelMetadata,
                Domains = ["models.dev"],
                Methods = ["GET"],
                MaximumDataClassification = NetworkDataClassification.Public,
                MaximumDownloadBytes = 8L * 1024 * 1024,
                AllowedMimeTypes = ["application/json", "text/json", "text/plain"],
            },
            new()
            {
                Id = "builtin-tialla-provider-inference",
                Purpose = NetworkPurpose.ProviderInference,
                Domains = ["tiallagames.com"],
                Ports = [443],
                Methods = ["POST"],
                ExecutionProfiles = ["desktop-agent"],
                Tools = ["provider"],
                MaximumDataClassification = NetworkDataClassification.Credential,
                MaximumUploadBytes = 16L * 1024 * 1024,
                MaximumDownloadBytes = 32L * 1024 * 1024,
                MaximumRedirectHops = 0,
                AllowedMimeTypes = ["application/json", "text/event-stream", "text/plain"],
            },
            new()
            {
                Id = "builtin-credential-validation",
                Purpose = NetworkPurpose.CredentialValidation,
                Domains = ProviderDomains,
                Methods = ["GET"],
                MaximumDataClassification = NetworkDataClassification.Credential,
                MaximumUploadBytes = 64 * 1024,
                MaximumDownloadBytes = 2L * 1024 * 1024,
                AllowedMimeTypes = ["application/json", "text/json", "text/plain", "text/html"],
            },
            new()
            {
                Id = "builtin-account-authentication",
                Purpose = NetworkPurpose.AccountAuthentication,
                Domains = ProviderDomains.Concat([
                    "auth.openai.com", "portal.nousresearch.com",
                    "platform.claude.com", "console.anthropic.com",
                ]).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                Methods = ["GET", "POST"],
                MaximumDataClassification = NetworkDataClassification.Credential,
                MaximumUploadBytes = 1L * 1024 * 1024,
                MaximumDownloadBytes = 8L * 1024 * 1024,
                AllowedMimeTypes = ["application/json", "text/json", "text/plain", "text/html"],
            },
            new()
            {
                Id = "builtin-discord-connector",
                Purpose = NetworkPurpose.ToolConnector,
                Domains = ["discord.com"],
                Methods = ["GET", "POST", "PUT", "PATCH", "DELETE"],
                MaximumDataClassification = NetworkDataClassification.Credential,
                MaximumUploadBytes = 4L * 1024 * 1024,
                MaximumDownloadBytes = 4L * 1024 * 1024,
                AllowedMimeTypes = ["application/json", "text/json", "text/plain"],
            },
            new()
            {
                Id = "builtin-slack-message-gateway",
                Purpose = NetworkPurpose.ToolConnector,
                Domains = ["slack.com"],
                Methods = ["GET", "POST"],
                MaximumDataClassification = NetworkDataClassification.Credential,
                MaximumUploadBytes = 1L * 1024 * 1024,
                MaximumDownloadBytes = 4L * 1024 * 1024,
                AllowedMimeTypes = ["application/json", "text/json", "text/plain"],
            },
            new()
            {
                Id = "builtin-telegram-message-gateway",
                Purpose = NetworkPurpose.ToolConnector,
                Domains = ["api.telegram.org"],
                Methods = ["GET", "POST"],
                MaximumDataClassification = NetworkDataClassification.Credential,
                MaximumUploadBytes = 1L * 1024 * 1024,
                MaximumDownloadBytes = 4L * 1024 * 1024,
                AllowedMimeTypes = ["application/json", "text/json", "text/plain"],
            },
            new()
            {
                Id = "builtin-github-code-hosting",
                Purpose = NetworkPurpose.CodeHosting,
                Domains = ["api.github.com", "github.com"],
                Methods = ["GET", "POST", "PUT", "PATCH", "DELETE"],
                MaximumDataClassification = NetworkDataClassification.Credential,
                MaximumUploadBytes = 32L * 1024 * 1024,
                MaximumDownloadBytes = 16L * 1024 * 1024,
                AllowedMimeTypes = ["application/json", "application/vnd.github+json", "text/json", "text/plain"],
            },
            new()
            {
                Id = "builtin-extension-source-download", Purpose = NetworkPurpose.CodeHosting,
                Domains = ["codeload.github.com"], Methods = ["GET"],
                MaximumDataClassification = NetworkDataClassification.Public,
                MaximumUploadBytes = 0, MaximumDownloadBytes = 16L * 1024 * 1024,
                AllowedMimeTypes = ["application/zip", "application/x-zip-compressed", "application/octet-stream"],
            },
            new()
            {
                Id = "builtin-web-search",
                Purpose = NetworkPurpose.WebSearch,
                Domains = SearchDomains,
                Methods = ["GET", "POST"],
                MaximumDataClassification = NetworkDataClassification.Confidential,
                MaximumUploadBytes = 1L * 1024 * 1024,
                MaximumDownloadBytes = 8L * 1024 * 1024,
                AllowedMimeTypes = ["application/json", "text/html", "application/xhtml+xml", "text/plain"],
            },
            new()
            {
                Id = "public-web-extract",
                Purpose = NetworkPurpose.WebExtract,
                Domains = ["*"],
                Ports = [80, 443],
                Methods = ["GET", "HEAD"],
                MaximumDataClassification = NetworkDataClassification.Internal,
                AllowCrossDomainRedirect = true,
                MaximumDownloadBytes = 4L * 1024 * 1024,
                AllowedMimeTypes = ["text/html", "application/xhtml+xml", "text/plain", "application/json", "application/xml", "text/xml"],
            },
            new()
            {
                Id = "local-browser-loopback",
                Purpose = NetworkPurpose.Browser,
                Domains = ["localhost", "*.localhost", "127.0.0.1", "::1"],
                Ports = [],
                Methods = ["GET", "HEAD", "CONNECT"],
                MaximumDataClassification = NetworkDataClassification.Internal,
                AllowPrivateAddresses = true,
                MaximumDownloadBytes = 32L * 1024 * 1024,
                AllowedMimeTypes = ["*/*"],
            },
            new()
            {
                Id = "public-browser-read",
                Purpose = NetworkPurpose.Browser,
                Domains = ["*"],
                Ports = [80, 443],
                Methods = ["GET", "HEAD", "CONNECT"],
                MaximumDataClassification = NetworkDataClassification.Internal,
                AllowCrossDomainRedirect = true,
                MaximumDownloadBytes = 32L * 1024 * 1024,
                AllowedMimeTypes = ["*/*"],
            },
            new()
            {
                Id = "public-media-download",
                Purpose = NetworkPurpose.MediaDownload,
                Domains = ["*"],
                Ports = [80, 443],
                Methods = ["GET", "HEAD"],
                MaximumDataClassification = NetworkDataClassification.Internal,
                AllowCrossDomainRedirect = true,
                MaximumDownloadBytes = 40L * 1024 * 1024,
                AllowedMimeTypes = ["image/*", "video/*", "audio/*", "application/octet-stream"],
            },
            new()
            {
                Id = "local-model-loopback",
                Purpose = NetworkPurpose.LocalModel,
                Domains = ["localhost", "*.localhost", "127.0.0.1", "::1"],
                Ports = [],
                Methods = ["GET", "POST"],
                MaximumDataClassification = NetworkDataClassification.Credential,
                AllowPrivateAddresses = true,
                MaximumUploadBytes = 64L * 1024 * 1024,
                MaximumDownloadBytes = 256L * 1024 * 1024,
                AllowedMimeTypes = ["application/json", "text/event-stream", "application/x-ndjson", "text/plain"],
            },
        };

        if (approvedDomains.Length > 0)
        {
            rules.Add(new NetworkPolicyRule
            {
                Id = "user-approved-provider-domain",
                Purpose = NetworkPurpose.ProviderInference,
                Domains = approvedDomains,
                Ports = approvedPorts,
                Methods = ["POST"],
                MaximumDataClassification = NetworkDataClassification.Credential,
                MaximumUploadBytes = 16L * 1024 * 1024,
                MaximumDownloadBytes = 64L * 1024 * 1024,
                AllowedMimeTypes = ["application/json", "text/event-stream", "application/x-ndjson", "text/plain"],
            });
            rules.Add(new NetworkPolicyRule
            {
                Id = "user-approved-mcp-domain",
                Purpose = NetworkPurpose.McpHttp,
                Domains = approvedDomains,
                Ports = approvedPorts,
                Methods = ["GET", "POST", "DELETE"],
                MaximumDataClassification = NetworkDataClassification.Credential,
                MaximumUploadBytes = 8L * 1024 * 1024,
                MaximumDownloadBytes = 32L * 1024 * 1024,
                AllowedMimeTypes = ["application/json", "text/event-stream", "application/x-ndjson", "text/plain"],
            });
            rules.Add(new NetworkPolicyRule
            {
                Id = "user-approved-browser-write",
                Purpose = NetworkPurpose.Browser,
                Domains = approvedDomains,
                Ports = approvedPorts,
                Methods = ["POST", "PUT", "PATCH", "DELETE"],
                MaximumDataClassification = NetworkDataClassification.Confidential,
                MaximumUploadBytes = 8L * 1024 * 1024,
                MaximumDownloadBytes = 32L * 1024 * 1024,
                AllowedMimeTypes = ["*/*"],
            });
            rules.Add(new NetworkPolicyRule
            {
                Id = "user-approved-tool-connector",
                Purpose = NetworkPurpose.ToolConnector,
                Domains = approvedDomains,
                Ports = approvedPorts,
                Methods = ["GET", "POST", "PUT", "PATCH", "DELETE"],
                MaximumDataClassification = NetworkDataClassification.Credential,
                AllowPrivateAddresses = true,
                MaximumUploadBytes = 8L * 1024 * 1024,
                MaximumDownloadBytes = 16L * 1024 * 1024,
                AllowedMimeTypes = ["application/json", "text/json", "text/plain", "text/html"],
            });
            rules.Add(new NetworkPolicyRule
            {
                Id = "user-approved-remote-execution",
                Purpose = NetworkPurpose.RemoteExecution,
                Domains = approvedDomains,
                Ports = approvedPorts,
                Methods = ["CONNECT"],
                MaximumDataClassification = NetworkDataClassification.Credential,
                AllowPrivateAddresses = true,
                MaximumUploadBytes = 128L * 1024 * 1024,
                MaximumDownloadBytes = 128L * 1024 * 1024,
                AllowedMimeTypes = ["application/octet-stream"],
            });
            rules.Add(new NetworkPolicyRule
            {
                Id = "user-approved-account-authentication",
                Purpose = NetworkPurpose.AccountAuthentication,
                Domains = approvedDomains,
                Ports = approvedPorts,
                Methods = ["GET", "POST"],
                MaximumDataClassification = NetworkDataClassification.Credential,
                MaximumUploadBytes = 1L * 1024 * 1024,
                MaximumDownloadBytes = 8L * 1024 * 1024,
                AllowedMimeTypes = ["application/json", "text/json", "text/plain", "text/html"],
            });
        }

        var ledger = new HashChainedNetworkPolicyLedger(
            Path.Combine(home.Directory, "audit", "network-policy.jsonl"));
        return new DefaultNetworkPolicyBroker(
            new NetworkPolicyOptions
            {
                Mode = mode,
                EnterpriseLocked = enterpriseLocked,
                Rules = rules,
            },
            ledger,
            async (request, ct) => ConfiguredProviderRule(await AgentConfigSnapshot.LoadAsync(home,
                arguments: configuration.Arguments, cancellationToken: ct).ConfigureAwait(false), request));
    }

    private static NetworkPolicyRule? ConfiguredProviderRule(AgentConfigSnapshot configuration, NetworkRequestContext request)
    {
        if (request.Purpose is not (NetworkPurpose.ProviderInference or NetworkPurpose.CredentialValidation or NetworkPurpose.McpHttp)
            || request.RedirectHop != 0
            || ReadString(configuration.Resolve("network.mode")).ToLowerInvariant() is "offline" or "managed"
            || IsTruthy(configuration.Resolve("network.enterprise_locked")) || IsTruthy(configuration.Resolve("network.managed"))) return null;
        var mcp=request.Purpose==NetworkPurpose.McpHttp;
        var endpoints = mcp ? new List<string>() : new List<string> { ReadString(configuration.Resolve("model.base_url")) };
        if (configuration.Resolve(mcp?"mcp_servers":"providers") is IReadOnlyDictionary<string, object?> providers)
            foreach (var entry in providers.Values.Take(128))
                if (entry is IReadOnlyDictionary<string, object?> provider && (!provider.TryGetValue("enabled", out var enabled) || IsTruthy(enabled))
                    && provider.TryGetValue(mcp?"url":"base_url", out var address)) endpoints.Add(ReadString(address));
        foreach (var address in endpoints)
        {
            if (!Uri.TryCreate(address, UriKind.Absolute, out var endpoint) || endpoint.Scheme is not ("https" or "http")
                || endpoint.UserInfo.Length > 0 || request.Uri.Scheme != endpoint.Scheme || request.Uri.Port != endpoint.Port
                || !request.Uri.IdnHost.Equals(endpoint.IdnHost, StringComparison.OrdinalIgnoreCase)) continue;
            var prefix = endpoint.AbsolutePath.TrimEnd('/') + "/";
            if (request.Uri.AbsolutePath != endpoint.AbsolutePath && !request.Uri.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal)) continue;
            return new NetworkPolicyRule
            {
                Id = "configured-provider-endpoint", Purpose = request.Purpose, Domains = [endpoint.IdnHost], Ports = [endpoint.Port],
                Methods = mcp ? ["GET","POST","DELETE"] : request.Purpose == NetworkPurpose.ProviderInference ? ["POST"] : ["GET"],
                MaximumDataClassification = NetworkDataClassification.Credential, AllowPrivateAddresses = true,
                MaximumUploadBytes = 16L * 1024 * 1024, MaximumDownloadBytes = 64L * 1024 * 1024,
                AllowedMimeTypes = ["application/json", "text/event-stream", "application/x-ndjson", "text/plain"],
            };
        }
        return null;
    }

    private static string NormalizeConfiguredDomain(string value)
    {
        var trimmed = value.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            && !string.IsNullOrWhiteSpace(uri.Host))
        {
            return uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        }
        var colon = trimmed.LastIndexOf(':');
        if (colon > 0 && int.TryParse(trimmed[(colon + 1)..], out _))
        {
            trimmed = trimmed[..colon];
        }
        return trimmed.Trim('[', ']').TrimEnd('.').ToLowerInvariant();
    }

    private static string ReadString(object? value)
        => Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim() ?? string.Empty;

    private static IReadOnlyList<string> ReadStrings(object? value)
    {
        if (value is string text)
        {
            return text.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
        if (value is System.Collections.IEnumerable enumerable)
        {
            return enumerable.Cast<object?>().Select(ReadString).Where(item => item.Length > 0).ToArray();
        }
        return [];
    }

    private static bool IsTruthy(object? value)
        => value switch
        {
            bool boolean => boolean,
            string text => text.Trim().ToLowerInvariant() is "true" or "1" or "yes" or "on",
            byte number => number != 0,
            short number => number != 0,
            int number => number != 0,
            long number => number != 0,
            _ => false,
        };
}
