using System.Text.Json;
using LLATIA.Core.Persona;

namespace LLATIA.Agent.Events;

public enum AgentCharacterPresentationOperation
{
    Present,
    End,
}

public sealed record AgentCharacterPresentationTransition(
    string SessionId,
    string CorrelationId,
    AgentCharacterPresentationOperation Operation,
    CharacterPresentationCue? Cue = null,
    int Priority = CharacterPresentationPriorities.Idle,
    TimeSpan? Duration = null,
    bool ResetSession = false,
    bool EndWaiting = false,
    bool OpensTurn = false,
    bool ClosesTurn = false);

public static class AgentCharacterPresentationMapper
{
    public static readonly TimeSpan SuccessDuration = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan ConcernedDuration = TimeSpan.FromSeconds(4);

    public static AgentCharacterPresentationTransition? Map(
        AgentEvent agentEvent,
        string? activeTurnCorrelationId = null)
    {
        ArgumentNullException.ThrowIfNull(agentEvent);
        var sessionId = agentEvent.SessionId?.Trim();
        if (string.IsNullOrEmpty(sessionId))
        {
            return null;
        }

        var type = agentEvent.Type.Value;
        if (type == AgentEventType.MessageStart.Value)
        {
            var correlation = TurnCorrelation(agentEvent.Payload, activeTurnCorrelationId);
            return Present(
                sessionId,
                correlation,
                CharacterPresentationCue.Thinking,
                resetSession: true,
                opensTurn: true);
        }

        if (type is "thinking.delta" or "reasoning.delta" or "reasoning.available")
        {
            return Present(
                sessionId,
                TurnCorrelation(agentEvent.Payload, activeTurnCorrelationId),
                CharacterPresentationCue.Thinking);
        }

        if (type == AgentEventType.MessageDelta.Value)
        {
            return Present(
                sessionId,
                TurnCorrelation(agentEvent.Payload, activeTurnCorrelationId),
                CharacterPresentationCue.Responding,
                endWaiting: true);
        }

        if (type == AgentEventType.MessageComplete.Value)
        {
            return Present(
                sessionId,
                TurnCorrelation(agentEvent.Payload, activeTurnCorrelationId),
                CharacterPresentationCue.Success,
                AgentCharacterPresentationMapper.SuccessDuration,
                resetSession: true,
                closesTurn: true);
        }

        if (type == AgentEventType.Error.Value)
        {
            return Present(
                sessionId,
                TurnCorrelation(agentEvent.Payload, activeTurnCorrelationId),
                CharacterPresentationCue.Concerned,
                AgentCharacterPresentationMapper.ConcernedDuration,
                resetSession: true,
                closesTurn: true);
        }

        if (type == AgentEventType.ToolComplete.Value)
        {
            return End(sessionId, ToolCorrelation(agentEvent.Payload));
        }

        if (type is "tool.start" or "tool.progress" or "tool.generating")
        {
            return Present(
                sessionId,
                ToolCorrelation(agentEvent.Payload),
                CharacterPresentationCue.Working,
                endWaiting: true);
        }

        if (type == AgentEventType.SubagentComplete.Value)
        {
            return End(sessionId, SubagentCorrelation(agentEvent.Payload));
        }

        if (type.StartsWith("subagent.", StringComparison.Ordinal))
        {
            return Present(
                sessionId,
                SubagentCorrelation(agentEvent.Payload),
                CharacterPresentationCue.Working,
                endWaiting: true);
        }

        if (type is "approval.request" or "clarify.request" or "secret.request"
            or "sudo.request" or "terminal.read.request")
        {
            return Present(
                sessionId,
                WaitingCorrelation(agentEvent.Payload, activeTurnCorrelationId),
                CharacterPresentationCue.Waiting);
        }

        if (type is "approval.expire" or "secret.expire" or "sudo.expire")
        {
            return End(
                sessionId,
                WaitingCorrelation(agentEvent.Payload, activeTurnCorrelationId));
        }

        return null;
    }

    private static AgentCharacterPresentationTransition Present(
        string sessionId,
        string correlationId,
        CharacterPresentationCue cue,
        TimeSpan? duration = null,
        bool resetSession = false,
        bool endWaiting = false,
        bool opensTurn = false,
        bool closesTurn = false) => new(
        sessionId,
        correlationId,
        AgentCharacterPresentationOperation.Present,
        cue,
        CharacterPresentationPriorities.For(cue),
        duration,
        resetSession,
        endWaiting,
        opensTurn,
        closesTurn);

    private static AgentCharacterPresentationTransition End(
        string sessionId,
        string correlationId) => new(
        sessionId,
        correlationId,
        AgentCharacterPresentationOperation.End);

    private static string TurnCorrelation(JsonElement? payload, string? activeTurnCorrelationId)
    {
        var raw = Read(payload, "message_id", "turn_id", "response_id", "id")
                  ?? StripPrefix(activeTurnCorrelationId, "turn:")
                  ?? "active";
        return "turn:" + raw;
    }

    private static string ToolCorrelation(JsonElement? payload)
        => "tool:" + (Read(payload, "tool_call_id", "call_id", "tool_id", "draft_call_id", "id")
                       ?? "active");

    private static string SubagentCorrelation(JsonElement? payload)
        => "subagent:" + (Read(payload, "child_session_id", "subagent_id", "delegation_id", "id")
                           ?? "active");

    private static string WaitingCorrelation(JsonElement? payload, string? activeTurnCorrelationId)
        => "waiting:" + (Read(payload, "request_id", "interaction_id", "id", "tool_call_id")
                          ?? StripPrefix(activeTurnCorrelationId, "turn:")
                          ?? "active");

    private static string? StripPrefix(string? value, string prefix)
        => value?.StartsWith(prefix, StringComparison.Ordinal) == true
            ? value[prefix.Length..]
            : value;

    private static string? Read(JsonElement? payload, params string[] names)
    {
        if (payload is not { ValueKind: JsonValueKind.Object } root)
        {
            return null;
        }

        foreach (var name in names)
        {
            if (!root.TryGetProperty(name, out var value))
            {
                continue;
            }

            var text = value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number => value.GetRawText(),
                _ => null,
            };
            if (!string.IsNullOrWhiteSpace(text))
            {
                return text.Trim();
            }
        }

        return null;
    }
}
