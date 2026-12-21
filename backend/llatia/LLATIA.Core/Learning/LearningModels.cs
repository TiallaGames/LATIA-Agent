
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LiteDB;

namespace LLATIA.Core.Learning;


public enum LearningSignalSource
{
    ChatCompleted = 0,
    AgentTaskCompleted = 1,
    ResearchCompleted = 2,
    UserFeedback = 3,
    MemoryCurationApplied = 4,
    SkillLearningApproved = 5,
    EvalRun = 6,
    PersonaProfileCorrection = 7,
    AutomationCompleted = 8,
    Manual = 9
}

public enum LearningProposalType
{
    NoLearning = 0,
    MemoryCandidate = 1,
    Preference = 2,
    ProceduralSkill = 3,
    PersonaAdjustment = 4,
    ToolWorkflow = 5,
    EvalCase = 6,
    SafetyRule = 7,
    ResearchFinding = 8
}

public enum LearningProposalStatus
{
    Pending = 0,
    Approved = 1,
    Rejected = 2,
    Applied = 3,
    Failed = 4,
    Superseded = 5,
    Expired = 6
}

public enum LearningRiskLevel { Low = 0, Medium = 1, High = 2, Critical = 3 }


public sealed record LearningSignal
{
    public LearningSignalSource Source { get; init; } = LearningSignalSource.Manual;

    public string Key { get; init; } = "";

    public string Summary { get; init; } = "";

    public bool UserAuthored { get; init; }

    public bool FromUntrustedContent { get; init; }

    public int Occurrences { get; init; } = 1;

    public bool Succeeded { get; init; } = true;

    public IReadOnlyList<string> SourceRefs { get; init; } = Array.Empty<string>();
    public string? ConversationId { get; init; }
    public string? TaskId { get; init; }
    public string? CorrelationId { get; init; }
    public IReadOnlyList<string> ArtifactIds { get; init; } = Array.Empty<string>();

    public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record LearningRunRequest
{
    public LearningSignalSource Source { get; init; } = LearningSignalSource.Manual;
    public IReadOnlyList<LearningSignal> Signals { get; init; } = Array.Empty<LearningSignal>();
    public string? CorrelationId { get; init; }
    public string? TaskId { get; init; }

    public bool DryRun { get; init; }
}

public sealed record LearningRunResult
{
    public string RunId { get; init; } = "";
    public LearningSignalSource Source { get; init; }
    public int SignalsCollected { get; init; }
    public int SignalsRejected { get; init; }
    public int NoLearningCount { get; init; }
    public int ProposalsCreated { get; init; }
    public int AutoApplied { get; init; }
    public IReadOnlyList<string> ProposalIds { get; init; } = Array.Empty<string>();
    public string? SummaryArtifactId { get; init; }
    public string? Error { get; init; }
    public double ElapsedMs { get; init; }
    public DateTimeOffset StartedUtc { get; init; } = DateTimeOffset.UtcNow;

    public bool Failed => Error is not null;
}


public sealed class LearningProposal
{
    [BsonId] public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public LearningProposalType Type { get; set; } = LearningProposalType.NoLearning;
    public LearningSignalSource Source { get; set; } = LearningSignalSource.Manual;
    public LearningRiskLevel Risk { get; set; } = LearningRiskLevel.Low;

    public string Summary { get; set; } = "";

    public string Detail { get; set; } = "";

    public string ExpectedBenefit { get; set; } = "";

    public double Confidence { get; set; } = 0.5;

    public bool ContainsPii { get; set; }
    public bool Sensitive { get; set; }
    public bool FromUntrustedContent { get; set; }
    public bool RequiresReview { get; set; }
    public string? PolicyDecision { get; set; }

    public List<string> SourceRefs { get; set; } = new();
    public string? ConversationId { get; set; }
    public string? TaskId { get; set; }
    public string? CorrelationId { get; set; }
    public List<string> ArtifactIds { get; set; } = new();
    public string RunId { get; set; } = "";

    public LearningProposalStatus Status { get; set; } = LearningProposalStatus.Pending;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? DecidedUtc { get; set; }
    public DateTime? ReviewDeadlineUtc { get; set; }

    public string? AppliedRefId { get; set; }
    public string? AppliedRefKind { get; set; }
    public string? CheckpointId { get; set; }
    public string? DecisionNote { get; set; }
    public string? Error { get; set; }

    [BsonIgnore] public bool IsPending => Status == LearningProposalStatus.Pending;
    [BsonIgnore]
    public bool IsResolved => Status is LearningProposalStatus.Rejected or LearningProposalStatus.Applied
        or LearningProposalStatus.Failed or LearningProposalStatus.Superseded or LearningProposalStatus.Expired;

    public string Signature() => Type + ":" + Source + ":" + (Summary ?? "").Trim().ToLowerInvariant();
}


public sealed record LearningPolicy
{
    public bool EnableAutomaticLearning { get; init; } = true;

    public bool AskBeforeLearning { get; init; }

    public bool AutoApplyLowRiskMemory { get; init; } = true;

    public double MinConfidenceToAutoApply { get; init; } = 0.7;

    public int MaxSignalsPerRun { get; init; } = 16;
    public int MaxProposalsPerRun { get; init; } = 8;
    public int MaxSummaryChars { get; init; } = 300;
    public int MaxDetailChars { get; init; } = 1200;
    public int MaxStoredProposals { get; init; } = 500;
    public int MaxJournalEntries { get; init; } = 2000;
    public int MaxEffectivenessRecords { get; init; } = 4000;

    public int ReviewDeadlineDays { get; init; } = 30;

    public int LowValueAfterDays { get; init; } = 60;

    public TimeSpan TriggerDebounce { get; init; } = TimeSpan.FromSeconds(30);

    public static LearningPolicy Default { get; } = new();
}


public sealed record LearningReviewDecision(
    string ProposalId,
    bool Approved,
    LearningProposalStatus ResultingStatus)
{
    public string? Reason { get; init; }
    public string? AppliedRefId { get; init; }
    public string? AppliedRefKind { get; init; }
    public string? Error { get; init; }
    public DateTimeOffset DecidedUtc { get; init; } = DateTimeOffset.UtcNow;
    public bool Failed => Error is not null;
}

public sealed class EvolutionJournalEntry
{
    [BsonId] public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;

    public string Action { get; set; } = "";

    public LearningProposalType Type { get; set; } = LearningProposalType.NoLearning;
    public LearningSignalSource Source { get; set; } = LearningSignalSource.Manual;

    public string Summary { get; set; } = "";

    public string Actor { get; set; } = "system";

    public string? ProposalId { get; set; }
    public string? RunId { get; set; }
    public List<string> SourceRefs { get; set; } = new();
    public string? CorrelationId { get; set; }
    public string? AppliedRefId { get; set; }
}

public sealed class LearningEffectivenessRecord
{
    [BsonId] public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string LearningItemId { get; set; } = "";

    public string? AppliedRefId { get; set; }

    public DateTime UsedAtUtc { get; set; } = DateTime.UtcNow;

    public string? UsedByTaskId { get; set; }
    public string? UsedByCorrelationId { get; set; }

    public string UsedAs { get; set; } = "memory";

    public string Outcome { get; set; } = "neutral";

    public double ScoreDelta { get; set; }
}

public sealed record LearningEffectivenessSummary(
    string LearningItemId,
    int UsageCount,
    int PositiveCount,
    int NegativeCount,
    double Score,
    DateTimeOffset? LastUsedUtc)
{
    public bool EverUsed => UsageCount > 0;
    public string Trend => Score > 0.05 ? "improving" : Score < -0.05 ? "declining" : "flat";
}

public sealed record LearningStats(
    long Runs, long SignalsCollected, long SignalsRejected, long ProposalsCreated,
    long AutoApplied, long Approved, long Rejected, long Expired, int PendingNow);


public interface IAgentLearningService
{
    LearningPolicy Policy { get; }

    Task<LearningRunResult> AnalyzeAsync(LearningRunRequest request, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<LearningProposal>> GetPendingProposalsAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<LearningProposal>> GetProposalsAsync(
        int max = 100, LearningProposalStatus? status = null, CancellationToken cancellationToken = default);

    Task<LearningReviewDecision> ApproveAsync(string proposalId, CancellationToken cancellationToken = default);

    Task<LearningReviewDecision> RejectAsync(string proposalId, string? reason, CancellationToken cancellationToken = default);

    Task RecordUsageAsync(string learningItemId, string usedAs, string outcome, double scoreDelta,
        string? taskId = null, string? correlationId = null, CancellationToken cancellationToken = default);

    Task RecordAppliedRefUsageAsync(string appliedRefId, string usedAs, string outcome, double scoreDelta,
        string? taskId = null, string? correlationId = null, CancellationToken cancellationToken = default);

    Task<LearningEffectivenessSummary> GetEffectivenessAsync(string learningItemId, CancellationToken cancellationToken = default);

    Task<int> RunDecayAsync(CancellationToken cancellationToken = default);

    IReadOnlyList<EvolutionJournalEntry> Journal(int max = 100);

    IReadOnlyList<LearningRunResult> RecentRuns(int max = 20);

    LearningStats GetStats();

    event Action? Changed;
}
