
using System;
using System.Collections.Generic;
using LLATIA.Core.Events;

namespace LLATIA.Core.Api;


public sealed record LocalApiThreat(string Id, string Threat, string Mitigation);

public static class LocalApiThreatModel
{
    public static IReadOnlyList<LocalApiThreat> Build() => new[]
    {
        new LocalApiThreat("local-apps", "Other local apps sending requests", "bearer auth before any resource acquisition; per-client capability scopes"),
        new LocalApiThreat("port-scan", "Malware/scripts discovering localhost ports", "auth required by default key generation; failed-auth cooldown + quarantine"),
        new LocalApiThreat("browser-origin", "Browser-origin requests", "CORS disabled by default; explicit origins only; never wildcard with auth"),
        new LocalApiThreat("key-leak", "API key leakage", "hashed storage; reveal-only UI flow; rotation + immediate revocation"),
        new LocalApiThreat("brute-force", "Brute-force key attempts", "constant-time compare; cooldown after repeated failures; quarantine"),
        new LocalApiThreat("saturation", "Resource saturation", "existing rate limiter + resource budget; per-client/capability limits; UI chat priority"),
        new LocalApiThreat("agentic-abuse", "Agentic tool abuse", "agentic/tools/research/web/file/browser/connector capabilities DENIED by default for API clients"),
        new LocalApiThreat("memory-leakage", "Memory/context leakage", "API chat is session-isolated; hidden/sensitive memories never served; memory writes opt-in"),
        new LocalApiThreat("cloud-abuse", "Cloud fallback abuse", "cloud fallback DENIED by default for API clients"),
        new LocalApiThreat("exposure", "Public exposure via bind misconfiguration", "loopback-only default; non-loopback requires explicit Developer-Mode enable + warning"),
        new LocalApiThreat("prompt-injection", "Prompt injection through API requests", "API content is untrusted data (trust pipeline); never trusted memory without review"),
        new LocalApiThreat("embedding-extraction", "Unauthorized embeddings extraction", "embeddings capability gate + batch limits"),
        new LocalApiThreat("log-leakage", "Request body/log leakage", "audit stores reason codes + counters only — never bodies, keys, or outputs"),
    };
}


public enum LocalApiCapability
{
    ListModels = 0,
    ChatDirect = 1,
    ChatWithMemory = 2,
    Embeddings = 3,
    Streaming = 4,
    AgenticTools = 5,
    Research = 6,
    WebAccess = 7,
    BrowserAccess = 8,
    FileWorkspaceAccess = 9,
    ConnectorMcpAccess = 10,
    SubagentCoordination = 11,
    CloudFallback = 12,
    MemoryWriteOrDreaming = 13,
    LearningTrigger = 14,
    ArtifactExport = 15,
    CompanionBridge = 16
}

public static class LocalApiCapabilityPolicy
{
    public static IReadOnlySet<LocalApiCapability> Defaults(bool embeddingsEnabled) =>
        embeddingsEnabled
            ? new HashSet<LocalApiCapability> { LocalApiCapability.ListModels, LocalApiCapability.ChatDirect, LocalApiCapability.Streaming, LocalApiCapability.Embeddings }
            : new HashSet<LocalApiCapability> { LocalApiCapability.ListModels, LocalApiCapability.ChatDirect, LocalApiCapability.Streaming };

    public static IReadOnlySet<LocalApiCapability> HighRisk { get; } = new HashSet<LocalApiCapability>
    {
        LocalApiCapability.AgenticTools, LocalApiCapability.Research, LocalApiCapability.WebAccess,
        LocalApiCapability.BrowserAccess, LocalApiCapability.FileWorkspaceAccess,
        LocalApiCapability.ConnectorMcpAccess, LocalApiCapability.SubagentCoordination,
        LocalApiCapability.CloudFallback, LocalApiCapability.MemoryWriteOrDreaming,
        LocalApiCapability.LearningTrigger,
    };
}


public sealed record LocalApiExposurePolicy
{
    public bool NonLoopbackExplicitlyEnabled { get; init; }
    public IReadOnlyList<string> AllowedRemoteCidrs { get; init; } = Array.Empty<string>();

    public static bool IsLoopback(string? host)
        => string.IsNullOrWhiteSpace(host)
           || host is "127.0.0.1" or "::1" or "localhost"
           || host.StartsWith("127.", StringComparison.Ordinal);

    public string EffectiveHost(string? requestedHost)
        => IsLoopback(requestedHost) || NonLoopbackExplicitlyEnabled ? (requestedHost ?? "127.0.0.1") : "127.0.0.1";

    public bool IsExposed(string? effectiveHost) => !IsLoopback(effectiveHost);
}


public sealed record LocalApiCorsPolicy
{
    public bool Enabled { get; init; }
    public IReadOnlyList<string> AllowedOrigins { get; init; } = Array.Empty<string>();

    public bool IsOriginAllowed(string? origin, bool authEnabled)
    {
        if (string.IsNullOrEmpty(origin)) return true;
        if (!Enabled) return false;
        foreach (var allowed in AllowedOrigins)
        {
            if (allowed == "*") { if (!authEnabled) return true; continue; }
            if (string.Equals(allowed, origin, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}


public sealed record LocalApiKeyRecord(string KeyId, string Sha256, string Label, DateTimeOffset CreatedUtc)
{
    public bool Revoked { get; init; }
    public DateTimeOffset? RevokedUtc { get; init; }
    public CompanionPairing? Companion { get; init; }
}

public sealed record LocalApiClient
{
    public required string ClientId { get; init; }
    public string KeyId { get; init; } = "";
    public string RemoteAddress { get; init; } = "";
    public string Label { get; init; } = "";
    public DateTimeOffset FirstSeenUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastSeenUtc { get; init; } = DateTimeOffset.UtcNow;
    public long RequestCount { get; init; }
    public long DeniedCount { get; init; }
    public IReadOnlyList<LocalApiCapability>? AllowedCapabilities { get; init; }
    public IReadOnlyList<string> AllowedModelIds { get; init; } = Array.Empty<string>();
    public bool Approved { get; init; }
    public DateTimeOffset? QuarantinedUntilUtc { get; init; }
}


public sealed record LocalApiSecurityPolicy
{
    public bool AllowlistMode { get; init; }
    public bool EmbeddingsEnabled { get; init; } = true;
    public bool PublicModelList { get; init; }

    public int MaxMessages { get; init; } = 200;
    public int MaxMessageChars { get; init; } = 128_000;
    public int MaxToolSchemas { get; init; } = 64;
    public int MaxEmbeddingBatch { get; init; } = 128;
    public int MaxRequestedTokens { get; init; } = 8192;

    public int AuthFailureCooldownThreshold { get; init; } = 5;
    public TimeSpan AuthFailureCooldown { get; init; } = TimeSpan.FromSeconds(30);
    public int AuthFailureQuarantineThreshold { get; init; } = 15;
    public TimeSpan AbuseQuarantine { get; init; } = TimeSpan.FromMinutes(10);

    public LocalApiExposurePolicy Exposure { get; init; } = new();
    public LocalApiCorsPolicy Cors { get; init; } = new();
}


public enum LocalApiEndpoint { Models = 0, Chat = 1, Embeddings = 2, Sessions = 3, Companion = 4 }

public sealed record LocalApiRequestDescriptor
{
    public LocalApiEndpoint Endpoint { get; init; }
    public string ModelId { get; init; } = "";
    public bool Streaming { get; init; }
    public int MessageCount { get; init; }
    public int LongestMessageChars { get; init; }
    public int ToolSchemaCount { get; init; }
    public int EmbeddingBatchSize { get; init; }
    public int RequestedTokens { get; init; }
    public string? PresentedKey { get; init; }
    public string RemoteAddress { get; init; } = "";
    public string? Origin { get; init; }
    public string? CorrelationId { get; init; }
}

public sealed record LocalApiDecision(
    bool Allowed,
    int StatusCode,
    string ErrorType,
    string ReasonCode,
    string Message)
{
    public string ClientId { get; init; } = "";
    public string KeyId { get; init; } = "";
    public CompanionPairing? Companion { get; init; }
    public IReadOnlySet<LocalApiCapability> GrantedCapabilities { get; init; } = new HashSet<LocalApiCapability>();

    public static LocalApiDecision Allow(string clientId, string keyId, IReadOnlySet<LocalApiCapability> granted)
        => new(true, 200, "", "accepted", "") { ClientId = clientId, KeyId = keyId, GrantedCapabilities = granted };

    public static LocalApiDecision Deny(int status, string errorType, string reasonCode, string message)
        => new(false, status, errorType, reasonCode, message);
}

public sealed record LocalApiAuditEntry(
    DateTimeOffset TimestampUtc,
    LocalApiEndpoint Endpoint,
    string ModelId,
    string ExecutionMode,
    string ClientId,
    string ClientLabel,
    string Decision,
    string ReasonCode,
    string? CorrelationId);

public sealed record LocalApiAuthFailure(string RemoteAddress, int Count, DateTimeOffset LastUtc, bool Quarantined);

public sealed record LocalApiPostureReport(
    bool Enabled,
    string EffectiveHost,
    bool ExposedBeyondLoopback,
    bool AuthConfigured,
    int ActiveKeys,
    int KnownClients,
    int ApprovedClients,
    bool AllowlistMode,
    bool CorsEnabled,
    bool CorsWildcardWithAuth,
    IReadOnlyList<string> HighRiskCapabilitiesEnabled,
    int RecentDenied,
    int RecentAuthFailures,
    bool CloudFallbackEnabledForAnyClient,
    bool MemorySideEffectsEnabledForAnyClient);


public interface ILocalApiSecurityGateway
{
    LocalApiSecurityPolicy Policy { get; }

    LocalApiDecision Evaluate(LocalApiRequestDescriptor request);

    void RecordAccepted(LocalApiDecision decision, LocalApiRequestDescriptor request, string executionMode);

    (string KeyId, string RawKey) GenerateKey(string label);
    (string KeyId, string RawKey) GenerateCompanionKey(
        string label, string? workspace, bool allowEdits, bool useConfiguredTaskModel = false, bool allowTerminal = false);
    bool IsCompanionKeyActive(string keyId, string? clientId = null);
    bool RevokeKey(string keyId);
    (string KeyId, string RawKey) RotateKey(string oldKeyId, string label);
    IReadOnlyList<LocalApiKeyRecord> Keys();
    bool HasActiveKey { get; }
    bool UsesGatewayKeys { get; }

    IReadOnlyList<LocalApiClient> Clients();
    bool SetClientLabel(string clientId, string label);
    bool ApproveClient(string clientId);
    bool DenyClient(string clientId);
    bool SetClientCapabilities(string clientId, IReadOnlyList<LocalApiCapability>? capabilities);
    bool SetClientModels(string clientId, IReadOnlyList<string> modelIds);
    bool QuarantineClient(string clientId, TimeSpan duration);

    IReadOnlyList<LocalApiAuditEntry> Audit(int max = 50);
    IReadOnlyList<LocalApiAuthFailure> AuthFailures(int max = 20);
    LocalApiPostureReport Posture(bool enabled, string effectiveHost);

    event Action? Changed;
}


public sealed record LocalApiRequestAccepted(LocalApiEndpoint Endpoint, string ModelId, string ClientId, string ExecutionMode) : DomainEvent
{
    public override string EventName => "localapi.request.accepted";
    public override string Summary => $"Local API {Endpoint} accepted (model {ModelId}; client {ClientId}; mode {ExecutionMode})";
}

public sealed record LocalApiRequestRejected(LocalApiEndpoint Endpoint, string ReasonCode, string ClientId) : DomainEvent
{
    public override string EventName => "localapi.request.rejected";
    public override string Summary => $"Local API {Endpoint} rejected ({ReasonCode}; client {ClientId})";
}

public sealed record LocalApiAuthFailed(string RemoteAddress, int RecentFailures) : DomainEvent
{
    public override string EventName => "localapi.auth.failed";
    public override string Summary => $"Local API auth failed from {RemoteAddress} ({RecentFailures} recent failure(s))";
}

public sealed record LocalApiClientDiscovered(string ClientId) : DomainEvent
{
    public override string EventName => "localapi.client.discovered";
    public override string Summary => $"Local API client discovered ({ClientId})";
}

public sealed record LocalApiClientApproved(string ClientId) : DomainEvent
{
    public override string EventName => "localapi.client.approved";
    public override string Summary => $"Local API client approved ({ClientId})";
}

public sealed record LocalApiClientDenied(string ClientId) : DomainEvent
{
    public override string EventName => "localapi.client.denied";
    public override string Summary => $"Local API client denied ({ClientId})";
}

public sealed record LocalApiCapabilityDenied(string ClientId, LocalApiCapability Capability) : DomainEvent
{
    public override string EventName => "localapi.capability.denied";
    public override string Summary => $"Local API capability {Capability} denied for client {ClientId}";
}

public sealed record LocalApiRateLimited(string ClientId, LocalApiEndpoint Endpoint) : DomainEvent
{
    public override string EventName => "localapi.rate_limited";
    public override string Summary => $"Local API request rate-limited ({Endpoint}; client {ClientId})";
}

public sealed record LocalApiClientQuarantined(string ClientId, double Minutes) : DomainEvent
{
    public override string EventName => "localapi.client.quarantined";
    public override string Summary => $"Local API client {ClientId} quarantined for {Minutes:0} minute(s)";
}

public sealed record LocalApiKeyRotated(string OldKeyId, string NewKeyId) : DomainEvent
{
    public override string EventName => "localapi.key.rotated";
    public override string Summary => $"Local API key rotated ({OldKeyId} → {NewKeyId})";
}

public sealed record LocalApiKeyRevoked(string KeyId) : DomainEvent
{
    public override string EventName => "localapi.key.revoked";
    public override string Summary => $"Local API key revoked ({KeyId})";
}

public sealed record LocalApiExposureChanged(bool ExposedBeyondLoopback) : DomainEvent
{
    public override string EventName => "localapi.exposure.changed";
    public override string Summary => ExposedBeyondLoopback
        ? "Local API is exposed beyond this computer"
        : "Local API is loopback-only";
}

public sealed record LocalApiCorsPolicyChanged(bool Enabled, int Origins) : DomainEvent
{
    public override string EventName => "localapi.cors.changed";
    public override string Summary => $"Local API CORS policy changed (enabled: {Enabled}; {Origins} origin(s))";
}
