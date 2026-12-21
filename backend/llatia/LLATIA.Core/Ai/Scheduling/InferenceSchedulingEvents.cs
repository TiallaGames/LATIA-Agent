
using LLATIA.Core.Events;

namespace LLATIA.Core.Ai.Scheduling;

public sealed record InferenceQueuedEvent(string Id, string Kind, string Lane, int QueuePosition) : DomainEvent
{
    public override string EventName => "InferenceQueued";
    public override string Summary => $"Inference queued [{Id}] {Kind}/{Lane} at position {QueuePosition}";
}

public sealed record InferenceWorkStartedEvent(string Id, string Kind, string Lane, long WaitMs) : DomainEvent
{
    public override string EventName => "InferenceStarted";
    public override string Summary => $"Inference started [{Id}] {Kind}/{Lane} after {WaitMs} ms in queue";
}

public sealed record InferenceWorkCompletedEvent(string Id, string Kind, long DurationMs) : DomainEvent
{
    public override string EventName => "InferenceCompleted";
    public override string Summary => $"Inference completed [{Id}] {Kind} in {DurationMs} ms";
}

public sealed record InferenceCancelledEvent(string Id, string Kind, string Reason) : DomainEvent
{
    public override string EventName => "InferenceCancelled";
    public override string Summary => $"Inference cancelled [{Id}] {Kind} — {Reason}";
}

public sealed record InferenceFailedEvent(string Id, string Kind, string Error) : DomainEvent
{
    public override string EventName => "InferenceFailed";
    public override string Summary => $"Inference failed [{Id}] {Kind} — {Error}";
}

public sealed record InferenceQueueRejectedEvent(string Id, string Kind, string Reason) : DomainEvent
{
    public override string EventName => "InferenceQueueRejected";
    public override string Summary => $"Inference rejected [{Id}] {Kind} — {Reason}";
}

public sealed record InferenceSchedulerDegradedEvent(string Reason) : DomainEvent
{
    public override string EventName => "InferenceSchedulerDegraded";
    public override string Summary => $"Inference scheduler degraded (pass-through) — {Reason}";
}
