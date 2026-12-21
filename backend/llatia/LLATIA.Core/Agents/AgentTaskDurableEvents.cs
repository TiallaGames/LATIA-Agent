
using LLATIA.Core.Events;

namespace LLATIA.Core.Agents;

public sealed record AgentTaskPersistedEvent(string Kind, string Status) : DomainEvent
{
    public override string EventName => "AgentTaskPersisted";
    public override string Summary => $"Task persisted [{Kind}/{Status}]";
}

public sealed record AgentTaskRestoredEvent(int Count, int Interrupted) : DomainEvent
{
    public override string EventName => "AgentTaskRestored";
    public override string Summary => $"Restored {Count} task(s) from durable store ({Interrupted} interrupted)";
}

public sealed record AgentTaskPlanUpdatedEvent(string Kind, int Steps) : DomainEvent
{
    public override string EventName => "AgentTaskPlanUpdated";
    public override string Summary => $"Task plan updated [{Kind}] {Steps} step(s)";
}

public sealed record AgentTaskCheckpointAttachedEvent(string Kind) : DomainEvent
{
    public override string EventName => "AgentTaskCheckpointAttached";
    public override string Summary => $"Checkpoint attached to task [{Kind}]";
}

public sealed record AgentTaskResumeRequestedEvent(string Kind) : DomainEvent
{
    public override string EventName => "AgentTaskResumeRequested";
    public override string Summary => $"Resume requested [{Kind}] — linked continuation created";
}

public sealed record AgentTaskResumeRejectedEvent(string Kind, string Reason) : DomainEvent
{
    public override string EventName => "AgentTaskResumeRejected";
    public override string Summary => $"Resume rejected [{Kind}]: {Reason}";
}

public sealed record AgentTaskPersistenceDegradedEvent(string Reason) : DomainEvent
{
    public override string EventName => "AgentTaskPersistenceDegraded";
    public override string Summary => $"Task persistence degraded (memory-only): {Reason}";
}
