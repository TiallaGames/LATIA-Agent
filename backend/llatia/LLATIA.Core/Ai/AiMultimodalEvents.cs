
using LLATIA.Core.Events;

namespace LLATIA.Core.Ai;

public sealed record MultimodalInputAttachedEvent(string PartsSummary, string Source) : DomainEvent
{
    public override string EventName => "MultimodalInputAttached";
    public override string Summary => $"Multimodal input attached: {PartsSummary} (source {Source})";
}

public sealed record MultimodalRouteRejectedEvent(string Endpoint, string Reason) : DomainEvent
{
    public override string EventName => "MultimodalRouteRejected";
    public override string Summary => $"Multimodal route rejected [{Endpoint}] — {Reason}";
}

public sealed record MultimodalRequestStartedEvent(string Endpoint, string PartsSummary) : DomainEvent
{
    public override string EventName => "MultimodalRequestStarted";
    public override string Summary => $"Multimodal request started [{Endpoint}]: {PartsSummary}";
}

public sealed record MultimodalRequestCompletedEvent(string Endpoint, string FinishReason) : DomainEvent
{
    public override string EventName => "MultimodalRequestCompleted";
    public override string Summary => $"Multimodal request completed [{Endpoint}] ({FinishReason})";
}
