
using LLATIA.Core.Events;

namespace LLATIA.Core.Memory;

public sealed record MemoryCreatedEvent(string Layer, string Kind, string? Scope) : DomainEvent
{
    public override string EventName => "MemoryCreated";
    public override string Summary => $"Memory created [{Layer}/{Kind}]" + (string.IsNullOrEmpty(Scope) ? " (global)" : "");
}

public sealed record MemoryUpdatedEvent(string Layer, string Kind, string? Scope) : DomainEvent
{
    public override string EventName => "MemoryUpdated";
    public override string Summary => $"Memory updated [{Layer}/{Kind}]" + (string.IsNullOrEmpty(Scope) ? " (global)" : "");
}

public sealed record MemoryExpiredEvent(int Count) : DomainEvent
{
    public override string EventName => "MemoryExpired";
    public override string Summary => $"Memory cleanup: {Count} expired item(s)";
}

public sealed record MemoryPromotedEvent(string FromLayer, string ToLayer) : DomainEvent
{
    public override string EventName => "MemoryPromoted";
    public override string Summary => $"Memory promoted {FromLayer} → {ToLayer}";
}

public sealed record MemoryRetrievedEvent(int Count, string Layers) : DomainEvent
{
    public override string EventName => "MemoryRetrieved";
    public override string Summary => $"Memory retrieved: {Count} hit(s) [{Layers}]";
}

public sealed record MemoryPoisoningGuardedEvent(string Action, string Reasons, string Layer, string Kind) : DomainEvent
{
    public override string EventName => "MemoryPoisoningGuarded";
    public override string Summary => $"Memory poisoning guard: {Action} [{Layer}/{Kind}]";
}
