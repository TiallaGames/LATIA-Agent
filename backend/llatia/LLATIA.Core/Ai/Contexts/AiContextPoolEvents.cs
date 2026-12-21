
using LLATIA.Core.Events;

namespace LLATIA.Core.Ai.Contexts;

public sealed record AiContextBorrowRequestedEvent(string Key, bool PoolHit) : DomainEvent
{
    public override string EventName => "AiContextBorrowRequested";
    public override string Summary => $"Context borrow requested [{Key}] ({(PoolHit ? "idle available" : "fresh create")})";
}

public sealed record AiContextLeaseCreatedEvent(string LeaseId, string Key, bool Reused, long WaitMs) : DomainEvent
{
    public override string EventName => "AiContextLeaseCreated";
    public override string Summary => $"Context lease {LeaseId} [{Key}] {(Reused ? "reused" : "created")} after {WaitMs} ms";
}

public sealed record AiContextLeaseReturnedEvent(string LeaseId, string Key, bool Pooled) : DomainEvent
{
    public override string EventName => "AiContextLeaseReturned";
    public override string Summary => $"Context lease {LeaseId} [{Key}] returned ({(Pooled ? "pooled for reuse" : "disposed")})";
}

public sealed record AiContextResetFailedEvent(string LeaseId, string Key, string Detail) : DomainEvent
{
    public override string EventName => "AiContextResetFailed";
    public override string Summary => $"Context reset failed {LeaseId} [{Key}] — {Detail} (context disposed, not pooled)";
}

public sealed record AiContextEvictedEvent(string Key, string Reason) : DomainEvent
{
    public override string EventName => "AiContextEvicted";
    public override string Summary => $"Context evicted [{Key}] — {Reason}";
}

public sealed record AiContextPoolInvalidatedEvent(string Reason, int Disposed) : DomainEvent
{
    public override string EventName => "AiContextPoolInvalidated";
    public override string Summary => $"Context pool invalidated — {Reason} ({Disposed} idle context(s) disposed)";
}
