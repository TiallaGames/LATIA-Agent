
using System;
using System.Collections.Generic;

namespace LLATIA.Core.Memory.Curator;

public enum MemoryCurationProposalType
{
    MergeDuplicates,
    MarkDuplicate,
    MarkStale,
    ReduceConfidence,
    IncreaseConfidence,
    PromoteLayer,
    DemoteLayer,
    MarkConflict,
    ResolveConflict,
    UpdateTags,
    ExpireMemory,
    DeleteMemory,
    CreateMemory
}

public enum MemoryCurationDecision { Pending, Approved, Rejected, Applied, Failed }

public enum MemoryCurationRisk { Low, Medium, High }

public sealed class MemoryCurationProposal
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public MemoryCurationProposalType Type { get; init; }

    public List<string> MemoryIds { get; init; } = new();

    public MemoryLayer Layer { get; init; } = MemoryLayer.Semantic;
    public string Reason { get; init; } = "";
    public double Confidence { get; init; } = 0.5;
    public string BeforeSummary { get; init; } = "";
    public string AfterSummary { get; init; } = "";
    public MemoryCurationRisk Risk { get; init; } = MemoryCurationRisk.Low;
    public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;
    public string RunId { get; init; } = "";

    public string Source { get; init; } = "MemoryCurator";
    public string? CorrelationId { get; init; }
    public string? TaskId { get; init; }

    public MemoryCurationDecision Decision { get; set; } = MemoryCurationDecision.Pending;
    public string? Error { get; set; }
    public DateTimeOffset? DecidedUtc { get; set; }

    public string? KeepId { get; init; }
    public double? TargetConfidence { get; init; }
    public MemoryLayer? TargetLayer { get; init; }
    public List<string>? TargetTags { get; init; }
    public string? ConflictGroupId { get; init; }

    public string? TargetKey { get; init; }
    public string? TargetContent { get; init; }
    public SemanticMemoryKind? TargetKind { get; init; }
    public double? TargetImportance { get; init; }
    public MemoryTrust? TargetTrust { get; init; }
    public string? TargetConversationId { get; init; }
    public DateTime? TargetExpiresUtc { get; init; }

    public string Signature()
    {
        var ids = new List<string>(MemoryIds);
        ids.Sort(StringComparer.Ordinal);
        var target = Type == MemoryCurationProposalType.CreateMemory
            ? ":" + (TargetKey ?? "") + ":" + (TargetContent ?? "")
            : "";
        return Type + ":" + string.Join(",", ids) + target;
    }

    public bool IsResolved =>
        Decision is MemoryCurationDecision.Applied or MemoryCurationDecision.Rejected or MemoryCurationDecision.Failed;

    public bool IsDestructive => Type == MemoryCurationProposalType.DeleteMemory;
}

public sealed record MemoryConflict(string Key, MemoryLayer Layer, IReadOnlyList<string> MemoryIds, string Detail);

public sealed record MemoryDuplicateGroup(string Signature, MemoryLayer Layer, string KeepId, IReadOnlyList<string> DuplicateIds);

public sealed record MemoryStalenessAssessment(string MemoryId, MemoryLayer Layer, string Reason, double AgeDays, double Importance);

public sealed record MemoryCurationRequest
{
    public bool DryRun { get; init; } = true;

    public int MaxProposals { get; init; } = 200;
    public int MaxScan { get; init; } = 5000;

    public bool IncludeDestructive { get; init; }

    public string? Source { get; init; }
    public string? CorrelationId { get; init; }
    public string? TaskId { get; init; }

    public static MemoryCurationRequest DryRunDefault { get; } = new();
}

public sealed record MemoryCurationResult(
    string RunId,
    DateTimeOffset StartedUtc,
    int Scanned,
    int ProposalsCreated,
    IReadOnlyDictionary<MemoryCurationProposalType, int> ByType,
    long ElapsedMs,
    string Summary,
    string? Error = null)
{
    public bool Failed => Error is not null;
}

public sealed record MemoryCurationPolicy
{
    public double DuplicateCosineThreshold { get; init; } = 0.96;

    public double StaleAgeDays { get; init; } = 30;

    public double LowConfidenceThreshold { get; init; } = 0.5;

    public double PromoteEpisodicImportance { get; init; } = 1.5;

    public int MaxProposalsPerType { get; init; } = 40;
    public int MaxProposals { get; init; } = 200;

    public static MemoryCurationPolicy Default { get; } = new();
}
