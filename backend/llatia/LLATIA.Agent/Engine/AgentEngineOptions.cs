
using LLATIA.Agent.Context;
using LLATIA.Agent.Providers;
using LLATIA.Agent.Sandbox;

namespace LLATIA.Agent.Engine;

public sealed record AgentEngineOptions
{
    public static readonly TimeSpan DefaultStaleTimeout = TimeSpan.FromSeconds(90);

    public required string SessionId { get; init; }

    public required string Model { get; init; }

    public string Provider { get; init; } = string.Empty;

    public string Source { get; init; } = "llatia";

    public string? ProfileName { get; init; }
    public Func<AgentInteractionProfile>? InteractionProfile { get; init; }

    public string WorkingDirectory { get; init; } = Environment.CurrentDirectory;

    public string? WorkspaceRoot { get; init; }

    public string ExecutionProfileId { get; init; } =
        ExecutionProfile.WorkspaceWriteProfileId;

    public int MaxIterations { get; init; }

    public int SkillCreationNudgeInterval { get; init; } = 10;

    public int MaxAttempts { get; init; } = 3;

    public int MaxContextRecoveryAttempts { get; init; }

    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(1_800);

    public TimeSpan StaleTimeout { get; init; } = DefaultStaleTimeout;

    public TimeSpan RetryBaseDelay { get; init; } = TimeSpan.FromSeconds(2);

    public TimeSpan RetryMaximumDelay { get; init; } = TimeSpan.FromSeconds(60);

    public Func<int, TimeSpan>? DelayFactory { get; init; }

    public int? MaxOutputTokens { get; init; }

    public int MaxContinuationSegments { get; init; } = 6;

    public double? Temperature { get; init; }

    public ReasoningConfiguration? Reasoning { get; init; }

    public bool FastMode { get; init; }

    public string? ServiceTier { get; init; }

    public IReadOnlyList<string>? EnabledToolsets { get; init; }

    public bool IsCron { get; init; }

    public bool RequireExplicitMutationApproval { get; init; }

    public Func<bool>? IsExecutionAuthorized { get; init; }

    public bool SafetyTwinPolicyAuthorized { get; init; }

    public ContextOptions Context { get; init; } = new();

    internal void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(SessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(Model);
        ArgumentException.ThrowIfNullOrWhiteSpace(Source);
        ArgumentException.ThrowIfNullOrWhiteSpace(WorkingDirectory);
        if (WorkspaceRoot is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(WorkspaceRoot);
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(ExecutionProfileId);
        ArgumentNullException.ThrowIfNull(Context);
        Context.Validate();
        if (MaxIterations < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxIterations));
        }
        if (SkillCreationNudgeInterval is < 0 or > 1000)
            throw new ArgumentOutOfRangeException(nameof(SkillCreationNudgeInterval));

        if (MaxAttempts <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxAttempts));
        }

        if (MaxContextRecoveryAttempts is < 0 or > 10)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxContextRecoveryAttempts));
        }

        if (MaxContinuationSegments is < 0 or > 16)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxContinuationSegments));
        }

        if (RequestTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(RequestTimeout));
        }

        if (StaleTimeout <= TimeSpan.Zero && StaleTimeout != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(StaleTimeout));
        }

        if (RetryBaseDelay < TimeSpan.Zero || RetryMaximumDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(RetryBaseDelay));
        }
    }
}

public enum AgentEngineState
{
    Idle,
    Running,
    Interrupting,
    Disposed,
}

public sealed record AgentTurnResult(
    string SessionId,
    string? Response,
    string? Reasoning,
    string FinishReason,
    int Iterations,
    bool Completed,
    bool Interrupted,
    ModelUsageSummary Usage,
    string? PendingSteer = null,
    ClassifiedAgentError? Error = null);

public sealed record ModelUsageSummary(
    long InputTokens,
    long OutputTokens,
    long TotalTokens,
    long CacheReadTokens = 0,
    long CacheWriteTokens = 0,
    long ReasoningTokens = 0,
    decimal? EstimatedCostUsd = null,
    string CostStatus = "unknown",
    string CostSource = "none",
    string? PricingVersion = null,
    string? BillingMode = null)
{
    public long PromptTokens => InputTokens + CacheReadTokens + CacheWriteTokens;
}
