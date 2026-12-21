
using LLATIA.Core.Events;

namespace LLATIA.Core.Connectors.Gateway;

public sealed record ConnectorDiscoveredEvent(string ConnectorId, string Type) : DomainEvent
{
    public override string EventName => "ConnectorDiscovered";
    public override string Summary => $"Connector discovered '{ConnectorId}' [{Type}]";
}

public sealed record ConnectorValidatedEvent(string ConnectorId, int Tools, int Resources, int Prompts) : DomainEvent
{
    public override string EventName => "ConnectorValidated";
    public override string Summary => $"Connector validated '{ConnectorId}' ({Tools} tool(s), {Resources} resource(s), {Prompts} prompt(s))";
}

public sealed record ConnectorStartedEvent(string ConnectorId) : DomainEvent
{
    public override string EventName => "ConnectorStarted";
    public override string Summary => $"Connector starting '{ConnectorId}'";
}

public sealed record ConnectorReadyEvent(string ConnectorId, int Tools) : DomainEvent
{
    public override string EventName => "ConnectorReady";
    public override string Summary => $"Connector ready '{ConnectorId}' ({Tools} tool(s))";
}

public sealed record ConnectorDegradedEvent(string ConnectorId, string Reason) : DomainEvent
{
    public override string EventName => "ConnectorDegraded";
    public override string Summary => $"Connector degraded '{ConnectorId}': {Reason}";
}

public sealed record ConnectorStoppedEvent(string ConnectorId) : DomainEvent
{
    public override string EventName => "ConnectorStopped";
    public override string Summary => $"Connector stopped '{ConnectorId}'";
}

public sealed record ConnectorToolExposedEvent(string ConnectorId, int Tools) : DomainEvent
{
    public override string EventName => "ConnectorToolExposed";
    public override string Summary => $"Connector tools exposed '{ConnectorId}' ({Tools})";
}

public sealed record ConnectorToolCallStartedEvent(string ConnectorId, string Tool) : DomainEvent
{
    public override string EventName => "ConnectorToolCallStarted";
    public override string Summary => $"Connector tool call started '{ConnectorId}.{Tool}'";
}

public sealed record ConnectorToolCallCompletedEvent(string ConnectorId, string Tool, bool Success) : DomainEvent
{
    public override string EventName => "ConnectorToolCallCompleted";
    public override string Summary => $"Connector tool call {(Success ? "ok" : "failed")} '{ConnectorId}.{Tool}'";
}

public sealed record ConnectorResourceDiscoveredEvent(string ConnectorId, int Count) : DomainEvent
{
    public override string EventName => "ConnectorResourceDiscovered";
    public override string Summary => $"Connector resources discovered '{ConnectorId}' ({Count})";
}

public sealed record ConnectorPromptDiscoveredEvent(string ConnectorId, int Count) : DomainEvent
{
    public override string EventName => "ConnectorPromptDiscovered";
    public override string Summary => $"Connector prompts discovered '{ConnectorId}' ({Count})";
}

public sealed record ConnectorPolicyChangedEvent(string ConnectorId) : DomainEvent
{
    public override string EventName => "ConnectorPolicyChanged";
    public override string Summary => $"Connector policy changed '{ConnectorId}'";
}
