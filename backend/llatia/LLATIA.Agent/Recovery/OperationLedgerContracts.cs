namespace LLATIA.Agent.Recovery;

public enum OperationState
{
    Prepared,
    Started,
    SideEffectCommitted,
    Completed,
    Failed,
    Unknown,
}

public enum OperationRetryPolicy
{
    Never,
    PreparedOnly,
    ReconcileThenRetry,
}

[Flags]
public enum OperationSafetyRequirement
{
    None = 0,
    Approval = 1 << 0,
    NetworkPolicy = 1 << 1,
    Sandbox = 1 << 2,
    Permission = 1 << 3,
    IdempotentTarget = 1 << 4,
    RemoteReconciliation = 1 << 5,
}

public sealed record OperationPrepareRequest
{
    public required string Kind { get; init; }

    public required string IdempotencyKey { get; init; }

    public string? SessionId { get; init; }

    public string? TurnId { get; init; }

    public string? LegacyReceiptId { get; init; }

    public OperationRetryPolicy RetryPolicy { get; init; } = OperationRetryPolicy.ReconcileThenRetry;

    public OperationSafetyRequirement SafetyRequirements { get; init; }
}

public sealed record OperationRecord(
    string Id,
    string Kind,
    string IdempotencyKeyHash,
    OperationState State,
    int Attempt,
    OperationRetryPolicy RetryPolicy,
    OperationSafetyRequirement SafetyRequirements,
    string? SessionIdHash,
    string? TurnIdHash,
    string? LegacyReceiptHash,
    string? ReceiptCode,
    string? ReceiptHash,
    string? ErrorCode,
    bool DefinitelyNotStarted,
    DateTimeOffset PreparedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? SideEffectCommittedAt,
    DateTimeOffset? CompletedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? ResolvedAt);

public sealed record OperationLedgerHealth(
    bool IsHealthy,
    string Code,
    int SchemaVersion,
    DateTimeOffset CheckedAt);

public sealed record OperationRecoveryMetrics(
    DateTimeOffset StartedAt,
    double DurationMilliseconds,
    int Inspected,
    int Prepared,
    int Finalized,
    int Unknown,
    bool SideEffectsBlocked,
    string StatusCode);

public sealed record OperationCrashContext(
    string? LastOperationId,
    string? LastTurnHash,
    int? LastAttempt,
    OperationState? LastState,
    DateTimeOffset? UpdatedAt);

public interface IOperationLedger
{
    event Action? Changed;

    bool IsHealthy { get; }

    OperationLedgerHealth Health { get; }

    Task<OperationLedgerHealth> InitializeAsync(CancellationToken cancellationToken = default);

    Task<OperationRecord> PrepareAsync(
        OperationPrepareRequest request,
        CancellationToken cancellationToken = default);

    Task<OperationRecord> MarkStartedAsync(
        string operationId,
        CancellationToken cancellationToken = default);

    Task<OperationRecord> MarkSideEffectCommittedAsync(
        string operationId,
        string receiptCode,
        string? receiptIdentifier = null,
        CancellationToken cancellationToken = default);

    Task<OperationRecord> CompleteAsync(
        string operationId,
        string receiptCode = "completed",
        CancellationToken cancellationToken = default);

    Task<OperationRecord> FailAsync(
        string operationId,
        string errorCode,
        bool definitelyNotStarted,
        CancellationToken cancellationToken = default);

    Task<OperationRecord> MarkUnknownAsync(
        string operationId,
        string errorCode,
        CancellationToken cancellationToken = default);

    Task<OperationRecord> MarkResolvedAsync(
        string operationId,
        string resolutionCode,
        CancellationToken cancellationToken = default);

    Task<OperationRecord> PrepareRetryAsync(
        string operationId,
        CancellationToken cancellationToken = default);

    Task<OperationRecord?> FindByIdempotencyKeyAsync(
        string idempotencyKey,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<OperationRecord>> ListUnresolvedAsync(
        int maximum = 200,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<OperationRecord>> ListRecentAsync(
        int maximum = 200,
        CancellationToken cancellationToken = default);

    Task<OperationCrashContext> GetLastRuntimeAsync(
        CancellationToken cancellationToken = default);
}

public sealed class OperationLedgerUnavailableException(string code, Exception? innerException = null)
    : InvalidOperationException(
        $"The global operation ledger is unavailable ({OperationLedger.NormalizeCode(code, 64)}); external side effects are blocked.",
        innerException)
{
    public string Code { get; } = OperationLedger.NormalizeCode(code, 64);
}
