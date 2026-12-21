
using LLATIA.Core.Events;

namespace LLATIA.Core.Ai.Routing;

public sealed record ModelRouteDecidedEvent(string Kind, string EndpointId, string Availability, string Reason, bool FallbackUsed) : DomainEvent
{
    public override string EventName => "ModelRouteDecided";
    public override string Summary =>
        $"Route {Kind} -> {(string.IsNullOrEmpty(EndpointId) ? "(unavailable)" : EndpointId)} [{Availability}]{(FallbackUsed ? " (fallback)" : "")} — {Reason}";
}
