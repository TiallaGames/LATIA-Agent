
using System.Text.Json.Nodes;

namespace LLATIA.Agent.Engine;

public sealed record AgentIdleTurn(
    string Id,
    string OwnerSessionId,
    string Prompt,
    JsonObject EventPayload,
    bool IsInternal = false,
    string? Source = null,
    AgentIdleToolObservation? ToolObservation = null);

public sealed record AgentIdleToolObservation(
    string ToolName,
    string ToolCallId,
    JsonObject Arguments,
    JsonObject Result);

public interface IAgentIdleTurnSource
{
    event Action? WorkAvailable;

    bool HasPending { get; }

    bool TryDequeue(out AgentIdleTurn? turn);

    void Requeue(AgentIdleTurn turn);
}

public interface IAgentChildController
{
    bool InterruptAll(string parentSessionId, string? reason = null);
}
