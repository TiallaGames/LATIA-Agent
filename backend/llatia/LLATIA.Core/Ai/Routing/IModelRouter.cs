
using System.Collections.Generic;

namespace LLATIA.Core.Ai.Routing;

public interface IModelEndpointRegistry
{
    IReadOnlyList<ModelEndpointDescriptor> Endpoints { get; }

    ModelEndpointDescriptor? Get(string endpointId);
}

public interface IModelRouter
{
    ModelRoutePolicy Policy { get; }

    void SetPolicy(ModelRoutePolicy policy);

    IModelEndpointRegistry Registry { get; }

    ModelRouteDecision Decide(ModelRouteRequest request);

    ModelRouteDecision Report(ModelRouteRequest request);
}
