
using LLATIA.Core.Events;

namespace LLATIA.Core.Memory.Feedback;

public sealed record UserFeedbackCreatedEvent(string TargetType, string Kind) : DomainEvent
{
    public override string EventName => "UserFeedbackCreated";
    public override string Summary => $"Feedback recorded [{Kind}] on {TargetType}";
}

public sealed record UserFeedbackAppliedEvent(string TargetType, string Kind) : DomainEvent
{
    public override string EventName => "UserFeedbackApplied";
    public override string Summary => $"Feedback applied [{Kind}] on {TargetType}";
}

public sealed record UserCorrectionProposedEvent(string TargetType) : DomainEvent
{
    public override string EventName => "UserCorrectionProposed";
    public override string Summary => $"Correction proposed for {TargetType}";
}

public sealed record MemoryFeedbackUpdatedEvent(string Kind) : DomainEvent
{
    public override string EventName => "MemoryFeedbackUpdated";
    public override string Summary => $"Memory feedback updated [{Kind}]";
}

public sealed record RetrievalFeedbackAppliedEvent(int Boosted, int Downranked, int Hidden) : DomainEvent
{
    public override string EventName => "RetrievalFeedbackApplied";
    public override string Summary => $"Retrieval feedback: +{Boosted} boosted, -{Downranked} downranked, {Hidden} hidden";
}
