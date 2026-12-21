
using LLATIA.Core.Events;

namespace LLATIA.Core.Subagents;

public sealed record SubagentSelectedEvent(string SubagentId, string Reason) : DomainEvent
{
    public override string EventName => "SubagentSelected";
    public override string Summary => $"Subagent selected '{SubagentId}' — {Reason}";
}

public sealed record SubagentHandoffCreatedEvent(string SubagentId, string? ParentTaskId) : DomainEvent
{
    public override string EventName => "SubagentHandoffCreated";
    public override string Summary => $"Handoff created for '{SubagentId}'" + (string.IsNullOrEmpty(ParentTaskId) ? "" : $" (parent {ParentTaskId})");
}

public sealed record SubagentStartedEvent(string SubagentId) : DomainEvent
{
    public override string EventName => "SubagentStarted";
    public override string Summary => $"Subagent started '{SubagentId}'";
}

public sealed record SubagentCompletedEvent(string SubagentId) : DomainEvent
{
    public override string EventName => "SubagentCompleted";
    public override string Summary => $"Subagent completed '{SubagentId}'";
}

public sealed record SubagentFailedEvent(string SubagentId, string Reason) : DomainEvent
{
    public override string EventName => "SubagentFailed";
    public override string Summary => $"Subagent failed '{SubagentId}' — {Reason}";
}

public sealed record SubagentCancelledEvent(string SubagentId) : DomainEvent
{
    public override string EventName => "SubagentCancelled";
    public override string Summary => $"Subagent cancelled '{SubagentId}'";
}

public sealed record SubagentTimedOutEvent(string SubagentId) : DomainEvent
{
    public override string EventName => "SubagentTimedOut";
    public override string Summary => $"Subagent timed out '{SubagentId}'";
}

public sealed record SubagentResultAggregatedEvent(int Requested, int Succeeded, int Failed) : DomainEvent
{
    public override string EventName => "SubagentResultAggregated";
    public override string Summary => $"Subagent results aggregated ({Succeeded}/{Requested} succeeded, {Failed} failed)";
}
