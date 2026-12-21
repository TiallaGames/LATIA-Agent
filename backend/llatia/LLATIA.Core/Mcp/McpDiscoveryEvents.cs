
using LLATIA.Core.Events;

namespace LLATIA.Core.Mcp;

public sealed record McpDiscoveryStartedEvent(string ConnectorId) : DomainEvent
{
    public override string EventName => "McpDiscoveryStarted";
    public override string Summary => $"MCP discovery started: {ConnectorId}";
}

public sealed record McpDiscoveryCompletedEvent(string ConnectorId, int Tools, int Resources, int Prompts) : DomainEvent
{
    public override string EventName => "McpDiscoveryCompleted";
    public override string Summary => $"MCP discovery complete ({ConnectorId}): {Tools} tool(s), {Resources} resource(s), {Prompts} prompt(s)";
}

public sealed record McpDiscoveryFailedEvent(string ConnectorId, string Reason) : DomainEvent
{
    public override string EventName => "McpDiscoveryFailed";
    public override string Summary => $"MCP discovery failed ({ConnectorId}): {Reason}";
}

public sealed record McpToolExposedEvent(string NamespacedName, string Risk) : DomainEvent
{
    public override string EventName => "McpToolExposed";
    public override string Summary => $"MCP tool exposed: {NamespacedName} [{Risk}]";
}

public sealed record McpToolCallStartedEvent(string NamespacedName) : DomainEvent
{
    public override string EventName => "McpToolCallStarted";
    public override string Summary => $"MCP tool call: {NamespacedName}";
}

public sealed record McpToolCallCompletedEvent(string NamespacedName, bool Success) : DomainEvent
{
    public override string EventName => "McpToolCallCompleted";
    public override string Summary => $"MCP tool {(Success ? "ok" : "failed")}: {NamespacedName}";
}

public sealed record McpToolCallFailedEvent(string NamespacedName, string Reason) : DomainEvent
{
    public override string EventName => "McpToolCallFailed";
    public override string Summary => $"MCP tool failed: {NamespacedName} — {Reason}";
}
