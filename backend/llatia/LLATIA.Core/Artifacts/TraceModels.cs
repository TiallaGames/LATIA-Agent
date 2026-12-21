
using System;
using System.Collections.Generic;

namespace LLATIA.Core.Artifacts;

public enum TraceEventType
{
    TaskCreated, TaskStarted, TaskPhaseChanged, UserPromptSubmitted, SkillSelected, SubagentStarted,
    ToolPermissionRequested, ToolPermissionDecided, ToolCallStarted, ToolCallCompleted, ConnectorStarted,
    ConnectorToolCalled, BrowserActionCompleted, AutomationRunStarted, ArtifactCreated, MemoryUpdated,
    IpcMessageSent, ModelOperation, Error, Warning, Completed, Cancelled, Info
}

public enum TraceSeverity { Info, Warning, Error, Critical }

public enum TraceSourceType { Task, Permission, Browser, Automation, Subagent, Connector, Skill, System }

public sealed record TraceLink(string Kind, string Id);

public sealed record TraceSpan(string Name, DateTime StartedUtc, DateTime? EndedUtc = null);

public sealed record TraceError(string Message, string? Detail = null);

public sealed record TraceQuery
{
    public string? TaskId { get; init; }
    public string? CorrelationId { get; init; }
    public TraceSourceType? SourceType { get; init; }
    public TraceSeverity? MinSeverity { get; init; }
    public DateTime? Since { get; init; }
    public int Max { get; init; } = 100;
}

public sealed class TraceRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "";
    public string? TaskId { get; set; }
    public string? CorrelationId { get; set; }
    public TraceSourceType SourceType { get; set; } = TraceSourceType.Task;
    public string? SourceId { get; set; }
    public TraceSeverity MaxSeverity { get; set; } = TraceSeverity.Info;
    public int EventCount { get; set; }
    public string? Status { get; set; }
    public DateTime StartedUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}

public sealed class TraceEvent
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string TraceId { get; set; } = "";
    public string? TaskId { get; set; }
    public string? CorrelationId { get; set; }
    public TraceEventType Type { get; set; } = TraceEventType.Info;
    public TraceSeverity Severity { get; set; } = TraceSeverity.Info;
    public string Message { get; set; } = "";
    public string? Detail { get; set; }
    public string? ArtifactId { get; set; }
    public DateTime TimeUtc { get; set; } = DateTime.UtcNow;
}
