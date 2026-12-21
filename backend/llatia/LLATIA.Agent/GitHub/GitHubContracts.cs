using LLATIA.Agent.Review;

namespace LLATIA.Agent.GitHub;

public enum GitHubAuthenticationMode
{
    OAuth,
    GitHubApp,
}

public enum GitHubExternalWriteCategory
{
    ConnectOAuth,
    CreateBranch,
    PushBranch,
    CreatePullRequest,
    ReplyReviewComment,
    MergePullRequest,
}

public enum GitHubExternalWriteStatus
{
    Pending,
    Succeeded,
    Failed,
    Unknown,
}

public enum GitHubReceiptLedgerState
{
    Healthy,
    ReconciliationRequired,
    CapacityReached,
}

public sealed record GitHubReceiptLedgerHealth(
    GitHubReceiptLedgerState State,
    string Message,
    string LedgerPath,
    int ReceiptCount)
{
    public bool IsHealthy => State == GitHubReceiptLedgerState.Healthy;

    public bool CanStartNewWrite => IsHealthy;
}

public interface IGitHubExternalWriteApprovalGate
{
    ValueTask<bool> AuthorizeAsync(
        GitHubExternalWriteCategory category,
        string sessionId,
        string description,
        string redactedResource,
        CancellationToken cancellationToken = default);
}

public sealed record GitHubIntegrationSettings
{
    public int Version { get; init; } = 1;

    public bool Enabled { get; init; }

    public GitHubAuthenticationMode AuthenticationMode { get; init; } = GitHubAuthenticationMode.OAuth;

    public string Owner { get; init; } = string.Empty;

    public string Repository { get; init; } = string.Empty;

    public string OAuthClientId { get; init; } = string.Empty;

    public long? AppId { get; init; }

    public long? InstallationId { get; init; }

    public string SecretReference { get; init; } = string.Empty;

    public DateTimeOffset UpdatedUtc { get; init; }

    public bool IsConfigured => Enabled
                                && Owner.Length > 0
                                && Repository.Length > 0
                                && (AuthenticationMode == GitHubAuthenticationMode.OAuth
                                    || AppId > 0 && InstallationId > 0);
}

public sealed record GitHubIssue(
    long Number,
    string Title,
    string State,
    string Body,
    string HtmlUrl,
    string Author,
    DateTimeOffset UpdatedUtc);

public sealed record GitHubPullRequest(
    long Number,
    string Title,
    string State,
    string Body,
    string HtmlUrl,
    string HeadBranch,
    string BaseBranch,
    bool Draft,
    bool Mergeable,
    DateTimeOffset UpdatedUtc);

public sealed record GitHubReviewComment(
    long Id,
    long PullRequestNumber,
    string Path,
    int? Line,
    string Body,
    string Author,
    string HtmlUrl,
    DateTimeOffset CreatedUtc)
{
    public string LocationText => Line is { } line ? $"{Path}:{line}" : Path;
}

public sealed record GitHubDeviceFlow(
    string DeviceCode,
    string UserCode,
    Uri VerificationUri,
    int IntervalSeconds,
    DateTimeOffset ExpiresUtc);

public sealed record GitHubExternalWriteReceipt
{
    public required string Id { get; init; }

    public required string IdempotencyKey { get; init; }

    public required GitHubExternalWriteCategory Category { get; init; }

    public required string Owner { get; init; }

    public required string Repository { get; init; }

    public required string Target { get; init; }

    public GitHubExternalWriteStatus Status { get; init; }

    public int Attempts { get; init; }

    public DateTimeOffset CreatedUtc { get; init; }

    public DateTimeOffset UpdatedUtc { get; init; }

    public string? RemoteResourceId { get; init; }

    public string? RemoteUrl { get; init; }

    public string? ErrorCode { get; init; }
}

public sealed record GitHubWriteResult(
    bool Succeeded,
    bool Replayed,
    string Message,
    GitHubExternalWriteReceipt Receipt);

public sealed record GitHubCreateBranchRequest(
    string SessionId,
    ReviewCheckpointContext ReviewContext,
    string Branch,
    string CommitSha);

public sealed record GitHubCreatePullRequestRequest(
    string SessionId,
    ReviewCheckpointContext ReviewContext,
    string HeadBranch,
    string BaseBranch,
    string Title,
    string Body,
    bool Draft);

public sealed record GitHubReplyReviewRequest(
    string SessionId,
    ReviewCheckpointContext ReviewContext,
    long PullRequestNumber,
    long CommentId,
    string Body);

public sealed record GitHubPushBranchRequest(
    string SessionId,
    ReviewCheckpointContext ReviewContext,
    string Branch);

public sealed record GitHubMergePullRequestRequest(
    string SessionId,
    ReviewCheckpointContext ReviewContext,
    long PullRequestNumber,
    string ExpectedHeadSha,
    string MergeMethod = "squash");
