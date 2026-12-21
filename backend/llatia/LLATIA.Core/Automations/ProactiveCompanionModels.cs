namespace LLATIA.Core.Automations;

public static class ProactiveCompanionScenes
{
    public const string MorningGreeting = "morning_greeting";
    public const string EveningCheckin = "evening_checkin";
    public const string BackFromAway = "back_from_away";
    public const string WorkBreak = "work_break";

    public static IReadOnlyList<string> All { get; } =
    [
        MorningGreeting,
        EveningCheckin,
        BackFromAway,
        WorkBreak,
    ];
}

public static class ProactiveCompanionLimits
{
    public const int MinimumCandidateScore = 60;
    public const int FollowupMinimumScore = 85;
    public const int MaximumMessageCharacters = 500;
    public const int MaximumDecisionOutputTokens = 600;

    public static readonly TimeSpan NormalConversationQuietPeriod = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan GlobalCooldown = TimeSpan.FromHours(2);
    public static readonly TimeSpan FollowupCooldown = TimeSpan.FromHours(6);
    public static readonly TimeSpan EvaluationBackoff = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan NightActiveIdleLimit = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan AwayThreshold = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan ActiveThreshold = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan WorkBreakThreshold = TimeSpan.FromMinutes(90);
    public static readonly TimeSpan DecisionTimeout = TimeSpan.FromSeconds(45);
    public static readonly TimeSpan DeliveryReconciliationGracePeriod = TimeSpan.FromMinutes(5);
}

public sealed record ProactiveCompanionRuntimeSnapshot
{
    public required DateTimeOffset NowUtc { get; init; }
    public int LocalHour { get; init; }
    public int LocalMinute { get; init; }
    public TimeSpan UserIdleTime { get; init; }
    public DateTimeOffset? LastNormalConversationAtUtc { get; init; }
    public bool Enabled { get; init; }
    public bool ConversationBusy { get; init; }
    public bool GenerationBusy { get; init; }
    public bool ScreenLocked { get; init; }
}

public sealed record ProactiveCompanionState
{
    public long ProactiveEpoch { get; init; }
    public int UnansweredCount { get; init; }
    public DateTimeOffset? LastProactiveAtUtc { get; init; }
    public string? LastProactiveScene { get; init; }
    public DateTimeOffset? LastNormalConversationEndedAtUtc { get; init; }
    public Dictionary<string, DateTimeOffset> LastFiredAtUtc { get; init; } =
        new(StringComparer.Ordinal);
    public Dictionary<string, DateTimeOffset> LastEvaluatedAtUtc { get; init; } =
        new(StringComparer.Ordinal);
    public double? LastObservedIdleSeconds { get; init; }
    public DateTimeOffset? ActiveSessionStartedAtUtc { get; init; }
    public ProactiveCompanionDeliveryReservation? PendingDelivery { get; init; }

    public static ProactiveCompanionState CreateDefault() => new();
}

public sealed record ProactiveCompanionDeliveryReservation(
    string DeliveryId,
    string SceneId,
    long GenerationEpoch,
    DateTimeOffset ReservedAtUtc);

public sealed record ProactiveCompanionCandidate(
    string SceneId,
    int Score,
    TimeSpan SceneCooldown,
    int Priority,
    string Reason);

public enum ProactiveCompanionBlockReason
{
    Allowed,
    Disabled,
    ScreenLocked,
    ConversationBusy,
    GenerationBusy,
    NightInactive,
    NormalQuietPeriod,
    GlobalCooldown,
    SceneCooldown,
    UnansweredLimit,
    FollowupCooldown,
    FollowupSameScene,
    FollowupScoreTooLow,
    StaleEpoch,
    EvaluationBackoff,
    NoCandidate,
    InvalidRuntimeSnapshot,
    StateUnavailable,
    DeliveryUncertain,
}

public readonly record struct ProactiveCompanionPolicyDecision(
    bool Allowed,
    ProactiveCompanionBlockReason Reason)
{
    public static ProactiveCompanionPolicyDecision Allow { get; } =
        new(true, ProactiveCompanionBlockReason.Allowed);

    public static ProactiveCompanionPolicyDecision Block(ProactiveCompanionBlockReason reason) =>
        new(false, reason);
}

public enum ProactiveCompanionProbeStatus
{
    Ready,
    NoCandidate,
    Blocked,
    StateUnavailable,
}

public sealed record ProactiveCompanionProbeResult
{
    public Guid ProbeId { get; init; } = Guid.NewGuid();
    public ProactiveCompanionProbeStatus Status { get; init; }
    public ProactiveCompanionBlockReason Reason { get; init; }
    public ProactiveCompanionCandidate? Candidate { get; init; }
    public ProactiveCompanionRuntimeSnapshot? Snapshot { get; init; }
    public long GenerationEpoch { get; init; }
    public string? DeliveryId { get; init; }
    public string? Detail { get; init; }

    public bool ShouldDispatch => Status == ProactiveCompanionProbeStatus.Ready
        && Candidate is not null
        && Snapshot is not null;
}

public enum ProactiveCompanionContextRole
{
    System,
    User,
    Assistant,
}

public sealed record ProactiveCompanionContextMessage(
    ProactiveCompanionContextRole Role,
    string Content);

public sealed record ProactiveCompanionDecisionContext(
    IReadOnlyList<ProactiveCompanionContextMessage> Messages)
{
    public static ProactiveCompanionDecisionContext Empty { get; } = new([]);
}

public sealed record ProactiveCompanionContextRequest(
    ProactiveCompanionCandidate Candidate,
    ProactiveCompanionRuntimeSnapshot Snapshot,
    ProactiveCompanionState State,
    long GenerationEpoch);

public sealed record ProactiveCompanionDecisionRequest(
    ProactiveCompanionCandidate Candidate,
    ProactiveCompanionRuntimeSnapshot Snapshot,
    ProactiveCompanionState State,
    long GenerationEpoch,
    ProactiveCompanionDecisionContext Context)
{
    public int MaximumOutputTokens { get; init; } =
        ProactiveCompanionLimits.MaximumDecisionOutputTokens;
    public TimeSpan Timeout { get; init; } = ProactiveCompanionLimits.DecisionTimeout;
    public bool AllowTools { get; init; }
}

public sealed record ProactiveCompanionCommitRequest(
    ProactiveCompanionCandidate Candidate,
    string Text,
    long GenerationEpoch,
    DateTimeOffset CommittedAtUtc,
    string DeliveryId);

public sealed record ProactiveCompanionCommitResult(
    bool Committed,
    string? Reason = null,
    bool DefinitelyNotCommitted = false,
    string? Receipt = null)
{
    public static ProactiveCompanionCommitResult Success { get; } = new(true);

    public static ProactiveCompanionCommitResult CommittedWithReceipt(string receipt) =>
        new(true, Receipt: receipt);

    public static ProactiveCompanionCommitResult Rejected(string reason) =>
        new(
            false,
            string.IsNullOrWhiteSpace(reason) ? "Proactive message was not committed." : reason,
            DefinitelyNotCommitted: true);

    public static ProactiveCompanionCommitResult Unknown(string reason) =>
        new(
            false,
            string.IsNullOrWhiteSpace(reason) ? "Proactive message outcome is unknown." : reason,
            DefinitelyNotCommitted: false);
}

public interface IProactiveCompanionSnapshotProvider
{
    ValueTask<ProactiveCompanionRuntimeSnapshot> ProbeAsync(
        CancellationToken cancellationToken = default);
}

public interface IProactiveCompanionDecisionContextProvider
{
    ValueTask<ProactiveCompanionDecisionContext> BuildAsync(
        ProactiveCompanionContextRequest request,
        CancellationToken cancellationToken = default);
}

public interface IProactiveCompanionDecisionRuntime
{
    ValueTask<string> DecideAsync(
        ProactiveCompanionDecisionRequest request,
        CancellationToken cancellationToken = default);
}

public interface IProactiveCompanionMessageCommitter
{
    ValueTask<ProactiveCompanionCommitResult> CommitAsync(
        ProactiveCompanionCommitRequest request,
        CancellationToken cancellationToken = default);
}

public enum ProactiveCompanionDeliveryLookupStatus
{
    Committed,
    NotFound,
    Unknown,
}

public sealed record ProactiveCompanionDeliveryLookupResult(
    ProactiveCompanionDeliveryLookupStatus Status,
    DateTimeOffset? CommittedAtUtc = null,
    string? Receipt = null,
    string? Error = null)
{
    public static ProactiveCompanionDeliveryLookupResult Committed(
        DateTimeOffset committedAtUtc,
        string? receipt = null) =>
        new(
            ProactiveCompanionDeliveryLookupStatus.Committed,
            committedAtUtc.ToUniversalTime(),
            receipt);

    public static ProactiveCompanionDeliveryLookupResult NotFound { get; } =
        new(ProactiveCompanionDeliveryLookupStatus.NotFound);

    public static ProactiveCompanionDeliveryLookupResult Unknown(string? error) =>
        new(
            ProactiveCompanionDeliveryLookupStatus.Unknown,
            Error: string.IsNullOrWhiteSpace(error)
                ? "The proactive delivery lookup failed."
                : error);
}

public interface IProactiveCompanionDeliveryReconciler
{
    ValueTask<ProactiveCompanionDeliveryLookupResult> LookupAsync(
        ProactiveCompanionDeliveryReservation reservation,
        CancellationToken cancellationToken = default);
}

public enum ProactiveCompanionDecisionKind
{
    Send,
    Silent,
    Invalid,
}

public sealed record ProactiveCompanionParsedDecision(
    ProactiveCompanionDecisionKind Kind,
    string? Text = null,
    string? Error = null);

public enum ProactiveCompanionRunStatus
{
    Committed,
    Silent,
    InvalidDecision,
    Blocked,
    CommitRejected,
    DeliveryUncertain,
    AlreadyRunning,
    RuntimeFailed,
    StateUnavailable,
}

public sealed record ProactiveCompanionRunResult(
    ProactiveCompanionRunStatus Status,
    ProactiveCompanionBlockReason? BlockReason = null,
    string? Detail = null,
    bool StatePersisted = true);

public interface IProactiveCompanionService
{
    ValueTask<ProactiveCompanionProbeResult> ProbeAsync(
        CancellationToken cancellationToken = default);

    ValueTask<ProactiveCompanionRunResult> DecideAsync(
        ProactiveCompanionProbeResult probe,
        CancellationToken cancellationToken = default);

    ValueTask<ProactiveCompanionStateWriteResult> RecordUserActivityAsync(
        CancellationToken cancellationToken = default);

    ValueTask<ProactiveCompanionStateWriteResult> RecordNormalConversationStartedAsync(
        CancellationToken cancellationToken = default);

    ValueTask<ProactiveCompanionStateWriteResult> RecordNormalConversationEndedAsync(
        DateTimeOffset endedAtUtc,
        CancellationToken cancellationToken = default);

    ValueTask<ProactiveCompanionStateWriteResult> InvalidateAsync(
        CancellationToken cancellationToken = default);

    bool IsDecisionInProgress { get; }
}
