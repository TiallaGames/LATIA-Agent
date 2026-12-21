
using System;
using System.Collections.Generic;

namespace LLATIA.Core.Agents;

public readonly record struct AgentTaskId(Guid Value)
{
    public static AgentTaskId New() => new(Guid.NewGuid());
    public override string ToString() => Value.ToString("N");
}

public enum AgentTaskKind
{
    Chat,
    AgenticSearch,
    WebSearch,
    MemoryMaintenance,
    ModelOperation,
    UnityCompanion,
    UnityGame,
    LocalApiRequest,
    Automation,
    Diagnostic
}

public enum AgentTaskStatus
{
    Pending,
    Running,
    WaitingForApproval,
    Succeeded,
    Failed,
    Cancelled,
    Interrupted
}

public enum AgentTaskEventType
{
    Created,
    Started,
    PhaseChanged,
    SourceUsed,
    ToolCalled,
    ArtifactCreated,
    Progress,
    Warning,
    Error,
    Completed,
    Cancelled
}

public static class AgentTaskPhase
{
    public const string Queued = "Queued";
    public const string Preparing = "Preparing";
    public const string RetrievingMemory = "Retrieving memory";
    public const string SearchingWeb = "Searching web";
    public const string Generating = "Generating";
    public const string CallingTool = "Calling tool";
    public const string Synthesizing = "Synthesizing";
    public const string Ingesting = "Ingesting memory";
    public const string Launching = "Launching";
    public const string Stopping = "Stopping";
    public const string Finalizing = "Finalizing";
}

public sealed record AgentTaskSource(string Kind, string Reference, string? Detail = null);

public sealed record AgentTaskArtifactRef(string Kind, string Name, string? Location = null, string? ContentType = null);

public enum AgentTaskStepStatus { Pending, Running, Completed, Failed, Skipped, Cancelled }

public sealed record AgentTaskPlanStep(string Title, AgentTaskStepStatus Status = AgentTaskStepStatus.Pending, string? Detail = null);

public sealed record AgentTaskCheckpointRef(string CheckpointId, string Kind, string Title)
{
    public DateTimeOffset TimeUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record AgentTaskResumeDescriptor(bool CanResume, string Reason, bool RequiresPermission = false, string? Hint = null);

public static class AgentTaskResumePolicy
{
    public static AgentTaskResumeDescriptor For(AgentTaskKind kind) => kind switch
    {
        AgentTaskKind.AgenticSearch    => new(true, "Re-run the research / agentic query as a new linked task.", RequiresPermission: true,  Hint: "agentic"),
        AgentTaskKind.WebSearch        => new(true, "Re-run the web search as a new linked task.",               RequiresPermission: true,  Hint: "web"),
        AgentTaskKind.MemoryMaintenance=> new(true, "Re-run the memory maintenance scan (proposal-only) as a new linked task.", RequiresPermission: false, Hint: "memory"),
        AgentTaskKind.Automation       => new(true, "Re-run the automation as a new linked task (scheduler-owned).", RequiresPermission: true, Hint: "automation"),
        AgentTaskKind.Chat             => new(false, "Chat turns are not resumable — send a new message instead."),
        AgentTaskKind.LocalApiRequest  => new(false, "Local API requests complete per call and cannot be resumed."),
        AgentTaskKind.ModelOperation   => new(false, "Model operations are not resumable; trigger the operation again."),
        AgentTaskKind.UnityCompanion or AgentTaskKind.UnityGame => new(false, "Unity launches are managed live and are not resumable."),
        AgentTaskKind.Diagnostic       => new(false, "Diagnostic runs are not resumable; run the diagnostic again."),
        _                              => new(false, "This task type does not support resume.")
    };
}

public sealed record AgentTaskError(string Message, string? Detail = null)
{
    public DateTimeOffset TimeUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record AgentTaskEvent(AgentTaskEventType Type, string Message, double? Percent = null)
{
    public DateTimeOffset TimeUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record AgentTaskSnapshot
{
    public required AgentTaskId Id { get; init; }
    public required AgentTaskKind Kind { get; init; }
    public required string Title { get; init; }
    public required string Origin { get; init; }
    public required string CorrelationId { get; init; }
    public required AgentTaskStatus Status { get; init; }
    public string? Phase { get; init; }
    public double? ProgressPercent { get; init; }
    public string? Summary { get; init; }
    public AgentTaskError? Error { get; init; }
    public bool IsCancellable { get; init; }
    public DateTimeOffset CreatedAtUtc { get; init; }
    public DateTimeOffset UpdatedAtUtc { get; init; }
    public IReadOnlyList<AgentTaskEvent> Events { get; init; } = Array.Empty<AgentTaskEvent>();
    public IReadOnlyList<AgentTaskSource> Sources { get; init; } = Array.Empty<AgentTaskSource>();
    public IReadOnlyList<AgentTaskArtifactRef> Artifacts { get; init; } = Array.Empty<AgentTaskArtifactRef>();

    public AgentTaskId? ParentTaskId { get; init; }
    public string? SubagentId { get; init; }
    public string? AutomationId { get; init; }
    public string? RunId { get; init; }
    public string? PlanSummary { get; init; }
    public IReadOnlyList<AgentTaskPlanStep> PlanSteps { get; init; } = Array.Empty<AgentTaskPlanStep>();
    public IReadOnlyList<AgentTaskCheckpointRef> Checkpoints { get; init; } = Array.Empty<AgentTaskCheckpointRef>();

    public AgentTaskResumeDescriptor Resume { get; init; } = new(false, "This task type does not support resume.");

    public int SchemaVersion { get; init; } = 2;

    public bool IsHistorical { get; init; }

    public bool IsTerminal => Status is AgentTaskStatus.Succeeded or AgentTaskStatus.Failed or AgentTaskStatus.Cancelled or AgentTaskStatus.Interrupted;
}

internal sealed class AgentTask
{
    public AgentTaskId Id { get; init; }
    public AgentTaskKind Kind { get; init; }
    public string Title { get; set; } = string.Empty;
    public string Origin { get; init; } = string.Empty;
    public string CorrelationId { get; init; } = string.Empty;
    public AgentTaskStatus Status { get; set; } = AgentTaskStatus.Pending;
    public string? Phase { get; set; }
    public double? ProgressPercent { get; set; }
    public string? Summary { get; set; }
    public AgentTaskError? Error { get; set; }
    public bool IsCancellable { get; set; }
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public readonly List<AgentTaskEvent> Events = new();
    public readonly List<AgentTaskSource> Sources = new();
    public readonly List<AgentTaskArtifactRef> Artifacts = new();

    public AgentTaskId? ParentTaskId { get; set; }
    public string? SubagentId { get; set; }
    public string? AutomationId { get; set; }
    public string? RunId { get; set; }
    public string? PlanSummary { get; set; }
    public readonly List<AgentTaskPlanStep> PlanSteps = new();
    public readonly List<AgentTaskCheckpointRef> Checkpoints = new();
    public int SchemaVersion { get; init; } = 2;

    public bool IsTerminal => Status is AgentTaskStatus.Succeeded or AgentTaskStatus.Failed or AgentTaskStatus.Cancelled or AgentTaskStatus.Interrupted;

    public AgentTaskSnapshot ToSnapshot() => new()
    {
        Id = Id,
        Kind = Kind,
        Title = Title,
        Origin = Origin,
        CorrelationId = CorrelationId,
        Status = Status,
        Phase = Phase,
        ProgressPercent = ProgressPercent,
        Summary = Summary,
        Error = Error,
        IsCancellable = IsCancellable,
        CreatedAtUtc = CreatedAtUtc,
        UpdatedAtUtc = UpdatedAtUtc,
        Events = Events.ToArray(),
        Sources = Sources.ToArray(),
        Artifacts = Artifacts.ToArray(),
        ParentTaskId = ParentTaskId,
        SubagentId = SubagentId,
        AutomationId = AutomationId,
        RunId = RunId,
        PlanSummary = PlanSummary,
        PlanSteps = PlanSteps.ToArray(),
        Checkpoints = Checkpoints.ToArray(),
        Resume = AgentTaskResumePolicy.For(Kind),
        SchemaVersion = SchemaVersion
    };
}

public static class CorrelationId
{
    public static string New() => "cor-" + Guid.NewGuid().ToString("N")[..12];
}
