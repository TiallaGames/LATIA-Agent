using System.Net;

namespace LLATIA.Agent.Network;

public enum NetworkPolicyMode
{
    Offline = 0,
    Restricted = 1,
    Managed = 2,
}

public enum NetworkPurpose
{
    Unknown = 0,
    ProviderInference = 1,
    ModelMetadata = 2,
    WebSearch = 3,
    WebExtract = 4,
    Browser = 5,
    McpHttp = 6,
    DependencyDownload = 7,
    ReleaseUpdate = 8,
    LocalModel = 9,
    CredentialValidation = 10,
    ToolConnector = 11,
    MediaDownload = 12,
    AccountAuthentication = 13,
    RemoteExecution = 14,
    CodeHosting = 15,
}

public enum NetworkDataClassification
{
    Public = 0,
    Internal = 1,
    Confidential = 2,
    Credential = 3,
}

public enum NetworkDecisionKind
{
    Deny = 0,
    Allow = 1,
    RequireApproval = 2,
}

public sealed record NetworkRequestContext
{
    public required Uri Uri { get; init; }

    public required string Method { get; init; }

    public NetworkPurpose Purpose { get; init; }

    public string ExecutionProfileId { get; init; } = "desktop-agent";

    public string ToolName { get; init; } = "desktop";

    public string? SessionId { get; init; }

    public string? CallId { get; init; }

    public int RedirectHop { get; init; }

    public string? PreviousOriginHost { get; init; }

    public NetworkDataClassification DataClassification { get; init; }

    public long RequestedMaximumUploadBytes { get; init; } = 8L * 1024 * 1024;

    public long RequestedMaximumDownloadBytes { get; init; } = 16L * 1024 * 1024;

    public IReadOnlyList<string> AcceptedMimeTypes { get; init; } = [];
}

public sealed record NetworkPolicyConstraints(
    long MaximumUploadBytes,
    long MaximumDownloadBytes,
    int MaximumRedirectHops,
    IReadOnlyList<string> AllowedMimeTypes,
    bool AllowCrossDomainRedirect);

public sealed record NetworkPolicyReceipt(
    string Id,
    DateTimeOffset TimestampUtc,
    NetworkDecisionKind Decision,
    string RuleId,
    string Reason,
    NetworkPurpose Purpose,
    string ExecutionProfileId,
    string ToolName,
    string Method,
    string Origin,
    int RedirectHop,
    NetworkDataClassification DataClassification,
    string PolicyHash,
    string PreviousHash,
    string EntryHash)
{
    public string? MutationOldPolicyHash { get; init; }

    public string? MutationNewPolicyHash { get; init; }
}

public sealed record NetworkPolicyRulePreview(
    string Id,
    NetworkPurpose Purpose,
    IReadOnlyList<string> Domains,
    IReadOnlyList<int> Ports,
    IReadOnlyList<string> Methods,
    NetworkDataClassification MaximumDataClassification,
    bool AllowsPrivateAddresses,
    bool RequiresApproval);

public sealed record NetworkPolicyPreview(
    NetworkPolicyMode Mode,
    bool EnterpriseLocked,
    string PolicyHash,
    IReadOnlyList<NetworkPolicyRulePreview> Rules);

public sealed record NetworkEndpointGrantRequest(
    string Domain,
    int Port,
    NetworkPurpose Purpose,
    TimeSpan Lifetime,
    string Reason,
    string Actor);

public sealed record NetworkEndpointGrant(
    string Id,
    string Domain,
    int Port,
    NetworkPurpose Purpose,
    DateTimeOffset CreatedUtc,
    DateTimeOffset ExpiresUtc,
    string Reason,
    string Actor,
    string PolicyHash,
    string ReceiptId);

public sealed record NetworkPolicyMutation(
    string Action,
    string Target,
    string Reason,
    string Actor,
    string OldPolicyHash,
    string NewPolicyHash);

public sealed record NetworkDecision(
    NetworkDecisionKind Kind,
    string RuleId,
    string Reason,
    string PolicyHash,
    IReadOnlyList<IPAddress> ResolvedAddresses,
    NetworkPolicyConstraints? Constraints,
    NetworkPolicyReceipt? Receipt)
{
    public bool Allowed => Kind == NetworkDecisionKind.Allow;
}

public interface INetworkPolicyBroker
{
    NetworkPolicyMode Mode { get; }

    string PolicyHash { get; }

    bool EnterpriseLocked { get; }

    NetworkPolicyPreview Preview { get; }

    ValueTask<NetworkDecision> AuthorizeAsync(
        NetworkRequestContext request,
        CancellationToken cancellationToken = default);

    IReadOnlyList<NetworkPolicyReceipt> GetRecentReceipts(int maximum = 50);

    ValueTask<NetworkPolicyReceipt> RecordMutationAsync(
        NetworkPolicyMutation mutation,
        CancellationToken cancellationToken = default);

    ValueTask<NetworkEndpointGrant> ApproveEndpointAsync(
        NetworkEndpointGrantRequest request,
        CancellationToken cancellationToken = default);

    ValueTask<bool> RevokeEndpointAsync(
        string grantId,
        string actor,
        string reason,
        CancellationToken cancellationToken = default);

    IReadOnlyList<NetworkEndpointGrant> GetEndpointGrants();
}

public sealed class NetworkPolicyException : HttpRequestException
{
    public NetworkPolicyException(NetworkDecision decision)
        : base($"Network request denied ({decision.Reason}; receipt={decision.Receipt?.Id ?? "unavailable"}).")
    {
        Decision = decision;
    }

    public NetworkDecision Decision { get; }
}

public sealed record NetworkPolicyRule
{
    public required string Id { get; init; }

    public required NetworkPurpose Purpose { get; init; }

    public IReadOnlyList<string> Domains { get; init; } = [];

    public IReadOnlyList<int> Ports { get; init; } = [443];

    public IReadOnlyList<string> Methods { get; init; } = ["GET"];

    public IReadOnlyList<string> ExecutionProfiles { get; init; } = ["*"];

    public IReadOnlyList<string> Tools { get; init; } = ["*"];

    public NetworkDataClassification MaximumDataClassification { get; init; }

    public bool AllowPrivateAddresses { get; init; }

    public bool AllowCrossDomainRedirect { get; init; }

    public bool RequiresApproval { get; init; }

    public int MaximumRedirectHops { get; init; } = 5;

    public long MaximumUploadBytes { get; init; } = 8L * 1024 * 1024;

    public long MaximumDownloadBytes { get; init; } = 16L * 1024 * 1024;

    public IReadOnlyList<string> AllowedMimeTypes { get; init; } = [];
}

public sealed record NetworkPolicyOptions
{
    public NetworkPolicyMode Mode { get; init; } = NetworkPolicyMode.Restricted;

    public bool EnterpriseLocked { get; init; }

    public IReadOnlyList<NetworkPolicyRule> Rules { get; init; } = [];
}

public sealed record NetworkClientDescriptor
{
    public required NetworkPurpose Purpose { get; init; }

    public required string ToolName { get; init; }

    public string ExecutionProfileId { get; init; } = "desktop-agent";

    public NetworkDataClassification DataClassification { get; init; }

    public int MaximumRedirectHops { get; init; } = 5;

    public long MaximumUploadBytes { get; init; } = 8L * 1024 * 1024;

    public long MaximumDownloadBytes { get; init; } = 16L * 1024 * 1024;

    public IReadOnlyList<string> AcceptedMimeTypes { get; init; } = [];
}

public interface IBrokeredHttpClientFactory : IDisposable
{
    HttpClient CreateClient(NetworkClientDescriptor descriptor);

    HttpClient CreateClient(
        NetworkClientDescriptor descriptor,
        Action<SocketsHttpHandler>? configureTransport);
}
