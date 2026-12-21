
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLATIA.Agent.Events;

namespace LLATIA.Agent.Engine;

public sealed class SessionEventRouter
{
    private readonly IAgentEventBus _eventBus;
    private readonly ISemanticTranscriptEventStore? _transcriptEvents;
    private readonly object _gate = new();
    private string _sessionId;
    private string? _pinnedSessionId;
    private string? _activeTurnId;

    public SessionEventRouter(
        IAgentEventBus eventBus,
        string sessionId,
        ISemanticTranscriptEventStore? transcriptEvents = null)
    {
        _eventBus = eventBus ?? throw new ArgumentNullException(nameof(eventBus));
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        _sessionId = sessionId;
        _transcriptEvents = transcriptEvents;
    }

    public void UpdateSessionId(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        Volatile.Write(ref _sessionId, sessionId);
        lock (_gate)
        {
            _pinnedSessionId = sessionId;
        }
    }

    public async ValueTask PublishAsync(
        AgentEventType type,
        JsonObject? payload = null,
        CancellationToken cancellationToken = default)
    {
        string? turnId;
        if (type == AgentEventType.MessageStart)
        {
            lock (_gate)
            {
                _pinnedSessionId = Volatile.Read(ref _sessionId);
                _activeTurnId = ReadString(payload, "message_id")
                    ?? _activeTurnId
                    ?? Guid.NewGuid().ToString("N");
                turnId = _activeTurnId;
            }
        }
        else
        {
            lock (_gate)
            {
                turnId = _activeTurnId;
            }
        }

        var sessionId = Volatile.Read(ref _sessionId);
        var agentEvent = new AgentEvent(type, sessionId, ToElement(payload));
        if (TryCreateSemanticEvent(sessionId, turnId, type, payload, out var semanticEvent))
        {
            await CommitAsync(semanticEvent, cancellationToken).ConfigureAwait(false);
        }

        await _eventBus.PublishAsync(agentEvent, cancellationToken).ConfigureAwait(false);
        if (type == AgentEventType.MessageComplete)
        {
            lock (_gate)
            {
                if (string.Equals(_activeTurnId, turnId, StringComparison.Ordinal))
                {
                    _activeTurnId = null;
                }
            }
        }
    }

    public async ValueTask RouteAsync(
        AgentEvent agentEvent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agentEvent);
        if (!string.IsNullOrWhiteSpace(agentEvent.SessionId))
        {
            await _eventBus.PublishAsync(agentEvent, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (agentEvent.Type.Value.StartsWith("subagent.", StringComparison.Ordinal))
        {
            return;
        }

        if (agentEvent.Type == AgentEventType.MessageStart)
        {
            lock (_gate)
            {
                _pinnedSessionId = Volatile.Read(ref _sessionId);
            }
        }

        var sessionId = Volatile.Read(ref _sessionId);
        string? pinned;
        lock (_gate)
        {
            pinned = _pinnedSessionId;
        }
        await _eventBus.PublishAsync(
                agentEvent with { SessionId = pinned ?? sessionId },
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async ValueTask<long> CommitAsync(
        SemanticTranscriptEventDraft transcriptEvent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transcriptEvent);
        if (_transcriptEvents is null)
        {
            return 0;
        }

        return await _transcriptEvents.AppendTranscriptEventAsync(
                transcriptEvent,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static JsonElement? ToElement(JsonObject? payload)
    {
        if (payload is null)
        {
            return null;
        }

        using var document = JsonDocument.Parse(payload.ToJsonString());
        return document.RootElement.Clone();
    }

    private static bool TryCreateSemanticEvent(
        string sessionId,
        string? turnId,
        AgentEventType type,
        JsonObject? payload,
        out SemanticTranscriptEventDraft transcriptEvent)
    {
        var semanticTurnId = turnId ?? ReadString(payload, "message_id");
        var blockId = ReadString(payload, "segment_id", "draft_call_id");
        var toolCallId = ReadString(payload, "tool_call_id", "tool_id", "call_id");
        var messageRowId = ReadLong(payload, "message_row_id");
        var parentMessageRowId = ReadLong(payload, "assistant_message_row_id");
        SemanticTranscriptEventKind kind;
        string identity;
        if (type == AgentEventType.MessageStart)
        {
            kind = SemanticTranscriptEventKind.ResponseStarted;
            identity = semanticTurnId ?? "unknown";
        }
        else if (type == AgentEventType.MessageComplete)
        {
            kind = ReadBool(payload, "interrupted")
                ? SemanticTranscriptEventKind.TurnStopped
                : SemanticTranscriptEventKind.AssistantMessageCommitted;
            identity = semanticTurnId ?? "unknown";
        }
        else if (type == AgentEventType.ToolStart)
        {
            kind = SemanticTranscriptEventKind.ToolIntentCommitted;
            identity = (semanticTurnId ?? "unknown") + ":" + (toolCallId ?? blockId ?? "unknown");
        }
        else if (type == AgentEventType.ToolComplete)
        {
            kind = SemanticTranscriptEventKind.ToolResultCommitted;
            identity = (semanticTurnId ?? "unknown") + ":" + (toolCallId ?? blockId ?? "unknown");
        }
        else if (type == AgentEventType.BackgroundComplete)
        {
            kind = SemanticTranscriptEventKind.RuntimeNotice;
            identity = ReadString(payload, "delegation_id", "id")
                ?? semanticTurnId
                ?? Guid.NewGuid().ToString("N");
        }
        else
        {
            transcriptEvent = null!;
            return false;
        }

        transcriptEvent = new SemanticTranscriptEventDraft
        {
            SessionId = sessionId,
            EventKey = kind is SemanticTranscriptEventKind.ToolIntentCommitted or SemanticTranscriptEventKind.ToolResultCommitted
                ? SemanticTranscriptEventKey.CreateTool(kind, semanticTurnId, toolCallId ?? blockId, parentMessageRowId)
                : SemanticTranscriptEventKey.Create(kind, identity),
            Kind = kind,
            TurnId = semanticTurnId,
            BlockId = blockId,
            ToolCallId = toolCallId,
            MessageRowId = messageRowId,
            ParentMessageRowId = parentMessageRowId,
            Payload = CreateSemanticPayload(kind, payload),
        };
        return true;
    }

    private static JsonObject? CreateSemanticPayload(
        SemanticTranscriptEventKind kind,
        JsonObject? payload)
    {
        if (payload is null)
        {
            return null;
        }

        var compact = new JsonObject();
        switch (kind)
        {
            case SemanticTranscriptEventKind.ResponseStarted:
                Copy(compact, payload, "role");
                break;

            case SemanticTranscriptEventKind.AssistantMessageCommitted:
            case SemanticTranscriptEventKind.TurnStopped:
                Copy(compact, payload, "finish_reason", "completed", "interrupted");
                AddDigest(compact, "content", ReadNodeText(payload, "content"));
                AddDigest(compact, "reasoning", ReadNodeText(payload, "reasoning"));
                Copy(compact, payload, "usage", "context");
                break;

            case SemanticTranscriptEventKind.ToolIntentCommitted:
                Copy(compact, payload, "name", "tool_call_index");
                AddDigest(compact, "arguments", ReadNodeText(payload, "arguments"));
                break;

            case SemanticTranscriptEventKind.ToolResultCommitted:
                Copy(
                    compact,
                    payload,
                    "name",
                    "is_error",
                    "duration_ms",
                    "outcome_unknown",
                    "retry_allowed",
                    "effect_disposition",
                    "error_type",
                    "status");
                AddDigest(compact, "result", ReadNodeText(payload, "result", "content"));
                break;

            case SemanticTranscriptEventKind.RuntimeNotice:
                Copy(
                    compact,
                    payload,
                    "delegation_id",
                    "owner_session_id",
                    "internal",
                    "source",
                    "status",
                    "task_count");
                AddDigest(compact, "error", ReadNodeText(payload, "error"));
                AddDigest(compact, "results", ReadNodeText(payload, "results"));
                break;

            default:
                return (JsonObject)payload.DeepClone();
        }

        return compact;
    }

    private static void Copy(JsonObject target, JsonObject source, params string[] names)
    {
        foreach (var name in names)
        {
            if (source[name] is { } value)
            {
                target[name] = value.DeepClone();
            }
        }
    }

    private static void AddDigest(JsonObject target, string name, string? value)
    {
        if (value is null)
        {
            return;
        }

        target[name + "_sha256"] = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(value)))
            .ToLowerInvariant();
        target[name + "_characters"] = value.Length;
    }

    private static string? ReadNodeText(JsonObject payload, params string[] names)
    {
        foreach (var name in names)
        {
            if (payload[name] is null)
            {
                continue;
            }

            if (payload[name] is JsonValue value
                && value.TryGetValue<string>(out var text))
            {
                return text;
            }

            return payload[name]!.ToJsonString();
        }

        return null;
    }

    private static string? ReadString(JsonObject? payload, params string[] names)
    {
        if (payload is null)
        {
            return null;
        }
        foreach (var name in names)
        {
            if (payload[name] is JsonValue value
                && value.TryGetValue<string>(out var text)
                && !string.IsNullOrWhiteSpace(text))
            {
                return text;
            }
        }
        return null;
    }

    private static long? ReadLong(JsonObject? payload, string name)
        => payload?[name] is JsonValue value && value.TryGetValue<long>(out var result)
            ? result
            : null;

    private static bool ReadBool(JsonObject? payload, string name)
        => payload?[name] is JsonValue value && value.TryGetValue<bool>(out var result) && result;
}
