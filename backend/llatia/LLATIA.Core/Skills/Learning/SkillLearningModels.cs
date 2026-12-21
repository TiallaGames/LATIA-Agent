
using System;
using System.Collections.Generic;
using LLATIA.Core.Agents;

namespace LLATIA.Core.Skills.Learning;

public enum SkillLearningSource
{
    AgentTask,
    ToolTimeline,
    Trace,
    Artifact,
    ProceduralMemory,
    MemoryCuration,
    ResearchRun,
    UserApprovedWorkflow,
    RepeatedProcedure
}

public enum SkillLearningDecision { Pending, Approved, Rejected, Exported, Installed, Failed }

public enum SkillLearningRisk { Low, Medium, High }

public sealed record SkillLearningCandidate
{
    public SkillLearningSource Source { get; init; }
    public string SignalKey { get; init; } = "";
    public string Title { get; init; } = "";
    public AgentTaskKind? TaskKind { get; init; }
    public int Occurrences { get; init; } = 1;
    public IReadOnlyList<string> ToolSequence { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> SourceRefs { get; init; } = Array.Empty<string>();
    public double Confidence { get; init; } = 0.5;
    public string Rationale { get; init; } = "";
}

public sealed class SkillLearningProposal
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public SkillLearningSource Source { get; init; }

    public string SkillName { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string Description { get; init; } = "";
    public IReadOnlyList<string> Triggers { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> AppliesTo { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> RequiredTools { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> RequiredPermissions { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Steps { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> SafetyRules { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> SourceRefs { get; init; } = Array.Empty<string>();

    public double Confidence { get; init; } = 0.5;
    public SkillLearningRisk Risk { get; init; } = SkillLearningRisk.Low;
    public string Version { get; init; } = "0.1.0";
    public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;
    public string RunId { get; init; } = "";
    public string? CorrelationId { get; init; }
    public string? TaskId { get; init; }

    public string SkillMarkdown { get; set; } = "";

    public bool IsLikelyDuplicate { get; init; }
    public string? DuplicateOf { get; init; }

    public SkillLearningDecision Status { get; set; } = SkillLearningDecision.Pending;
    public string? Error { get; set; }
    public string? InstalledPath { get; set; }
    public string? ExportArtifactId { get; set; }
    public DateTimeOffset? DecidedUtc { get; set; }

    public bool IsPending => Status == SkillLearningDecision.Pending;
    public bool IsApproved => Status == SkillLearningDecision.Approved;
    public bool IsResolved =>
        Status is SkillLearningDecision.Rejected or SkillLearningDecision.Installed or SkillLearningDecision.Failed;

    public string Signature() => Source + ":" + SkillName;
}

public sealed record SkillLearningRequest
{
    public int MaxProposals { get; init; } = 25;
    public int MaxScan { get; init; } = 500;

    public int MinOccurrences { get; init; } = 2;

    public bool IncludeTasks { get; init; } = true;
    public bool IncludeTraces { get; init; } = true;
    public bool IncludeArtifacts { get; init; } = true;
    public bool IncludeProceduralMemory { get; init; } = true;

    public string? Source { get; init; }
    public string? CorrelationId { get; init; }

    public static SkillLearningRequest Default { get; } = new();
}

public sealed record SkillLearningResult(
    string RunId,
    DateTimeOffset StartedUtc,
    int Scanned,
    int CandidatesFound,
    int ProposalsCreated,
    long ElapsedMs,
    string Summary,
    string? Error = null)
{
    public bool Failed => Error is not null;
}

public sealed record SkillLearningPolicy
{
    public int MinToolCalls { get; init; } = 2;

    public int MaxToolCalls { get; init; } = 40;

    public int MaxProposals { get; init; } = 50;
    public double MinTraceConfidence { get; init; } = 0.45;

    public bool InstalledSkillsDisabledByDefault { get; init; } = true;

    public static SkillLearningPolicy Default { get; } = new();
}
