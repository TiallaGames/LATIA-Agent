
using LLATIA.Core.Events;

namespace LLATIA.Core.Checkpoints;

public sealed record CheckpointCreatedEvent(string CheckpointId, string Kind, string TargetSummary) : DomainEvent
{
    public override string EventName => "CheckpointCreated";
    public override string Summary => $"Checkpoint created [{Kind}]: {TargetSummary}";
}

public sealed record CheckpointCommittedEvent(string CheckpointId, string Kind, string TargetSummary) : DomainEvent
{
    public override string EventName => "CheckpointCommitted";
    public override string Summary => $"Checkpoint committed [{Kind}]: {TargetSummary}";
}

public sealed record RollbackStartedEvent(string CheckpointId, string Kind, string TargetSummary) : DomainEvent
{
    public override string EventName => "RollbackStarted";
    public override string Summary => $"Rollback started [{Kind}]: {TargetSummary}";
}

public sealed record RollbackCompletedEvent(string CheckpointId, string Kind, string TargetSummary, bool RequiresRestart) : DomainEvent
{
    public override string EventName => "RollbackCompleted";
    public override string Summary => $"Rollback completed [{Kind}]: {TargetSummary}" + (RequiresRestart ? " (restart required)" : "");
}

public sealed record RollbackFailedEvent(string CheckpointId, string Kind, string TargetSummary, string Reason) : DomainEvent
{
    public override string EventName => "RollbackFailed";
    public override string Summary => $"Rollback failed [{Kind}]: {TargetSummary} — {Reason}";
}
