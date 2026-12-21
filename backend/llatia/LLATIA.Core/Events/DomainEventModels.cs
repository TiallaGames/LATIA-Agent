
using System;

namespace LLATIA.Core.Events;

public enum DomainEventSeverity { Info, Warning, Error, Critical }

public readonly record struct DomainEventId(Guid Value)
{
    public static DomainEventId New() => new(Guid.NewGuid());
    public override string ToString() => Value.ToString("N");
}

public interface IDomainEvent
{
    string EventName { get; }

    string Source { get; }

    DomainEventSeverity Severity { get; }

    string? CorrelationId { get; }

    string? TaskId { get; }

    string Summary { get; }
}

public abstract record DomainEvent : IDomainEvent
{
    protected DomainEvent() { }

    protected DomainEvent(string taskId) => TaskId = taskId;

    public abstract string EventName { get; }
    public string Source { get; init; } = "Host";
    public DomainEventSeverity Severity { get; init; } = DomainEventSeverity.Info;
    public string? CorrelationId { get; init; }
    public string? TaskId { get; init; }
    public abstract string Summary { get; }
}

public sealed record DomainEventEnvelope
{
    public DomainEventId Id { get; init; } = DomainEventId.New();
    public DateTimeOffset TimestampUtc { get; init; } = DateTimeOffset.UtcNow;
    public required string EventName { get; init; }
    public required string Source { get; init; }
    public DomainEventSeverity Severity { get; init; } = DomainEventSeverity.Info;
    public string? CorrelationId { get; init; }
    public string? TaskId { get; init; }
    public string Summary { get; init; } = "";

    public required IDomainEvent Event { get; init; }
}


public sealed record ModelLoadedEvent(string ModelId) : DomainEvent
{
    public override string EventName => "ModelLoaded";
    public override string Summary => $"Model loaded: {ModelId}";
}

public sealed record ModelUnloadedEvent(string ModelId, string Reason) : DomainEvent
{
    public override string EventName => "ModelUnloaded";
    public override string Summary => $"Model unloaded ({Reason}): {ModelId}";
}

public sealed record InferenceStartedEvent(string EngineKind, string ModelId) : DomainEvent
{
    public override string EventName => "InferenceStarted";
    public override string Summary => $"Inference started on {ModelId} ({EngineKind})";
}

public sealed record InferenceCompletedEvent(string EngineKind, string ModelId, string FinishReason, int TokenCount) : DomainEvent
{
    public override string EventName => "InferenceCompleted";
    public override string Summary => $"Inference completed on {ModelId}: {FinishReason}, {TokenCount} tok";
}

public sealed record MemoryUpdatedEvent(string ConversationId, int MemoriesSaved) : DomainEvent
{
    public override string EventName => "MemoryUpdated";
    public override string Summary => $"Memory updated: {MemoriesSaved} saved (conversation {ConversationId})";
}

public sealed record RagRetrievalCompletedEvent(int HitCount, int CandidateCount, double TopScore, long ElapsedMs) : DomainEvent
{
    public override string EventName => "RagRetrievalCompleted";
    public override string Summary => $"RAG retrieved {HitCount} hit(s) of {CandidateCount} candidate(s), top={TopScore:0.00}, {ElapsedMs}ms";
}

public sealed record AgentTaskStartedEvent(string Kind, string Title) : DomainEvent
{
    public override string EventName => "AgentTaskStarted";
    public override string Summary => $"Task started [{Kind}]: {Title}";
}

public sealed record AgentTaskCompletedEvent(string Kind, string Status, string? Outcome = null) : DomainEvent
{
    public override string EventName => "AgentTaskCompleted";
    public override string Summary => $"Task {Status} [{Kind}]" + (string.IsNullOrEmpty(Outcome) ? "" : $": {Outcome}");
}

public sealed record ToolPermissionDecidedEvent(string Category, string Decision, string ResourceSummary) : DomainEvent
{
    public override string EventName => "ToolPermissionDecided";
    public override string Summary => $"{Category} {Decision}: {ResourceSummary}";
}

public sealed record AutomationRunStartedEvent(string AutomationName) : DomainEvent
{
    public override string EventName => "AutomationRunStarted";
    public override string Summary => $"Automation started: {AutomationName}";
}

public sealed record AutomationRunCompletedEvent(string AutomationName, string Status, string? Outcome = null) : DomainEvent
{
    public override string EventName => "AutomationRunCompleted";
    public override string Summary => $"Automation {Status}: {AutomationName}" + (string.IsNullOrEmpty(Outcome) ? "" : $" — {Outcome}");
}

public sealed record BrowserActionCompletedEvent(string Action, string? Url) : DomainEvent
{
    public override string EventName => "BrowserActionCompleted";
    public override string Summary => $"Browser {Action}" + (string.IsNullOrEmpty(Url) ? "" : $": {Url}");
}

public sealed record ArtifactCreatedEvent(string ArtifactId, string Kind, string Title) : DomainEvent
{
    public override string EventName => "ArtifactCreated";
    public override string Summary => $"Artifact created [{Kind}]: {Title}";
}
