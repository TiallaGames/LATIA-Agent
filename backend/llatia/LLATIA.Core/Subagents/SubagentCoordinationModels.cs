
using System;
using System.Collections.Generic;
using System.Linq;

namespace LLATIA.Core.Subagents;

public enum SubagentRiskLevel { Low, Medium, High, Critical }

public enum SubagentSourceKind { BuiltIn, Local, Plugin }

[Flags]
public enum SubagentMemoryAccess
{
    None = 0,
    Semantic = 1,
    Episodic = 2,
    Web = 4,
    Artifact = 8,
    Metadata = 16,
    UnityState = 32,
    Diagnostics = 64
}

public sealed record SubagentMemoryPolicy
{
    public SubagentMemoryAccess Access { get; init; } = SubagentMemoryAccess.None;
    public bool AllowLongTermWrite { get; init; } = false;
    public bool WritesAreProposalOnly { get; init; } = true;

    public static SubagentMemoryPolicy Default { get; } = new();
    public static SubagentMemoryPolicy ReadOnly(SubagentMemoryAccess access) =>
        new() { Access = access, AllowLongTermWrite = false, WritesAreProposalOnly = true };

    public string Summary => Access == SubagentMemoryAccess.None
        ? "no memory"
        : $"{Access}" + (AllowLongTermWrite ? (WritesAreProposalOnly ? " · proposal-only writes" : " · direct writes") : " · read-only");
}

public sealed record SubagentConcurrencyPolicy
{
    public int GlobalMaxConcurrent { get; init; } = 2;
    public int PerParentMax { get; init; } = 2;
    public int MaxFanOut { get; init; } = 3;
    public int PerSubagentDefault { get; init; } = 1;

    public static SubagentConcurrencyPolicy Default { get; } = new();

    public SubagentConcurrencyPolicy Normalized() => new()
    {
        GlobalMaxConcurrent = Math.Clamp(GlobalMaxConcurrent, 1, 4),
        PerParentMax = Math.Clamp(PerParentMax, 1, 4),
        MaxFanOut = Math.Clamp(MaxFanOut, 1, 4),
        PerSubagentDefault = Math.Clamp(PerSubagentDefault, 1, 2),
    };

    public string Summary => $"global≤{Math.Clamp(GlobalMaxConcurrent, 1, 4)} · per-parent≤{Math.Clamp(PerParentMax, 1, 4)} · fan-out≤{Math.Clamp(MaxFanOut, 1, 4)}";
}

public sealed record SubagentSupervisorPolicy
{
    public bool Enabled { get; init; } = true;
    public SubagentConcurrencyPolicy Concurrency { get; init; } = SubagentConcurrencyPolicy.Default;
    public int MaxDepth { get; init; } = 1;
    public bool AllowRecursiveDelegation { get; init; } = false;
    public bool AllowPluginContributedSubagents { get; init; } = false;
    public bool AllowLlmAssistedSelection { get; init; } = false;
    public bool RequireApprovalForSideEffects { get; init; } = true;
    public bool AllowPartialResults { get; init; } = true;
    public int DefaultTimeoutSeconds { get; init; } = 90;

    public static SubagentSupervisorPolicy Default { get; } = new();

    public int EffectiveMaxDepth => AllowRecursiveDelegation ? Math.Clamp(MaxDepth, 1, 2) : 1;

    public SubagentSupervisorPolicy Normalized() => this with
    {
        Concurrency = (Concurrency ?? SubagentConcurrencyPolicy.Default).Normalized(),
        MaxDepth = EffectiveMaxDepth,
        DefaultTimeoutSeconds = Math.Clamp(DefaultTimeoutSeconds, 5, 600),
    };

    public string Summary =>
        $"depth≤{EffectiveMaxDepth} · {(Concurrency ?? SubagentConcurrencyPolicy.Default).Summary} · " +
        $"plugins:{(AllowPluginContributedSubagents ? "on" : "off")} · llm-select:{(AllowLlmAssistedSelection ? "on" : "off")} · " +
        $"partial:{(AllowPartialResults ? "on" : "off")}";
}

public sealed record SubagentSelectionRequest
{
    public string TaskKind { get; init; } = "";
    public string Objective { get; init; } = "";
    public string Source { get; init; } = "";
    public IReadOnlyList<string> RequestedTools { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> RequiredCapabilities { get; init; } = Array.Empty<string>();
    public SubagentId? ExplicitSubagentId { get; init; }
    public SubagentRiskLevel MaxRisk { get; init; } = SubagentRiskLevel.High;

    public static SubagentSelectionRequest For(string taskKind, string objective, string? source = null) =>
        new() { TaskKind = taskKind ?? "", Objective = objective ?? "", Source = source ?? "" };
}

public sealed record SubagentSelectionCandidate(SubagentId Id, string Name, double Score, string Reason, bool Eligible, string? IneligibleReason = null);

public sealed record SubagentSelectionResult
{
    public bool Matched { get; init; }
    public SubagentId? SelectedId { get; init; }
    public string? SelectedName { get; init; }
    public string Reason { get; init; } = "";
    public bool LlmAssisted { get; init; }
    public IReadOnlyList<SubagentSelectionCandidate> Candidates { get; init; } = Array.Empty<SubagentSelectionCandidate>();

    public static SubagentSelectionResult NoMatch(string reason, IReadOnlyList<SubagentSelectionCandidate>? candidates = null) =>
        new() { Matched = false, Reason = reason, Candidates = candidates ?? Array.Empty<SubagentSelectionCandidate>() };

    public static SubagentSelectionResult Pick(SubagentId id, string name, string reason, IReadOnlyList<SubagentSelectionCandidate> candidates, bool llmAssisted = false) =>
        new() { Matched = true, SelectedId = id, SelectedName = name, Reason = reason, Candidates = candidates, LlmAssisted = llmAssisted };
}

public sealed record SubagentHandoff
{
    public required SubagentId SubagentId { get; init; }
    public string CorrelationId { get; init; } = "";
    public string? ParentTaskId { get; init; }
    public string Objective { get; init; } = "";
    public IReadOnlyList<string> Constraints { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> AllowedSources { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> AllowedTools { get; init; } = Array.Empty<string>();
    public SubagentMemoryAccess MemoryScope { get; init; } = SubagentMemoryAccess.None;
    public string ContextSummary { get; init; } = "";
    public SubagentBudget Budget { get; init; } = new(4, 1200, 90);
    public string? ExpectedOutputSchema { get; init; }
    public IReadOnlyList<string> StopConditions { get; init; } = Array.Empty<string>();
}

public sealed record SubagentChildRef
{
    public required string SubagentId { get; init; }
    public string Name { get; init; } = "";
    public string? TaskId { get; init; }
    public Guid InvocationId { get; init; }
    public bool Success { get; init; }
    public string StatusText { get; init; } = "";
    public string Summary { get; init; } = "";
    public double? Confidence { get; init; }
    public IReadOnlyList<string> Citations { get; init; } = Array.Empty<string>();
}

public sealed record SubagentAggregateResult
{
    public bool Success { get; init; }
    public bool Partial { get; init; }
    public int Requested { get; init; }
    public int Succeeded { get; init; }
    public int Failed { get; init; }
    public string Summary { get; init; } = "";
    public IReadOnlyList<SubagentChildRef> Children { get; init; } = Array.Empty<SubagentChildRef>();
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
    public string? ParentTaskId { get; init; }

    public static SubagentAggregateResult Empty(string reason, string? parentTaskId = null) =>
        new() { Success = false, Summary = reason, ParentTaskId = parentTaskId };
}
