using System.Text.Json.Nodes;

namespace LLATIA.Agent.Events;

public enum SemanticTranscriptEventKind
{
    UserMessageCommitted,
    ResponseStarted,
    AssistantMessageCommitted,
    AssistantToolCallsCommitted,
    ToolIntentCommitted,
    ToolResultCommitted,
    TurnStopped,
    RuntimeNotice,
    TranscriptSnapshotCommitted,
    TranscriptTruncated,
    TranscriptCleared,
    SubagentQueued,
    SubagentStarted,
    SubagentCompleted,
}

public static class SemanticTranscriptEventKinds
{
    public static string ToWireName(this SemanticTranscriptEventKind kind) => kind switch
    {
        SemanticTranscriptEventKind.UserMessageCommitted => "user_message.committed",
        SemanticTranscriptEventKind.ResponseStarted => "response.started",
        SemanticTranscriptEventKind.AssistantMessageCommitted => "assistant_message.committed",
        SemanticTranscriptEventKind.AssistantToolCallsCommitted => "assistant_tool_calls.committed",
        SemanticTranscriptEventKind.ToolIntentCommitted => "tool.intent_committed",
        SemanticTranscriptEventKind.ToolResultCommitted => "tool.result_committed",
        SemanticTranscriptEventKind.TurnStopped => "turn.stopped",
        SemanticTranscriptEventKind.RuntimeNotice => "runtime.notice",
        SemanticTranscriptEventKind.TranscriptSnapshotCommitted => "transcript.snapshot_committed",
        SemanticTranscriptEventKind.TranscriptTruncated => "transcript.truncated",
        SemanticTranscriptEventKind.TranscriptCleared => "transcript.cleared",
        SemanticTranscriptEventKind.SubagentQueued => "subagent.queued",
        SemanticTranscriptEventKind.SubagentStarted => "subagent.started",
        SemanticTranscriptEventKind.SubagentCompleted => "subagent.completed",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    public static bool TryParse(string? value, out SemanticTranscriptEventKind kind)
    {
        kind = value switch
        {
            "user_message.committed" => SemanticTranscriptEventKind.UserMessageCommitted,
            "response.started" => SemanticTranscriptEventKind.ResponseStarted,
            "assistant_message.committed" => SemanticTranscriptEventKind.AssistantMessageCommitted,
            "assistant_tool_calls.committed" => SemanticTranscriptEventKind.AssistantToolCallsCommitted,
            "tool.intent_committed" => SemanticTranscriptEventKind.ToolIntentCommitted,
            "tool.result_committed" => SemanticTranscriptEventKind.ToolResultCommitted,
            "turn.stopped" => SemanticTranscriptEventKind.TurnStopped,
            "runtime.notice" => SemanticTranscriptEventKind.RuntimeNotice,
            "transcript.snapshot_committed" => SemanticTranscriptEventKind.TranscriptSnapshotCommitted,
            "transcript.truncated" => SemanticTranscriptEventKind.TranscriptTruncated,
            "transcript.cleared" => SemanticTranscriptEventKind.TranscriptCleared,
            "subagent.queued" => SemanticTranscriptEventKind.SubagentQueued,
            "subagent.started" => SemanticTranscriptEventKind.SubagentStarted,
            "subagent.completed" => SemanticTranscriptEventKind.SubagentCompleted,
            _ => (SemanticTranscriptEventKind)(-1),
        };
        return Enum.IsDefined(kind);
    }
}

public static class SemanticTranscriptEventKey
{
    public static string CreateTool(SemanticTranscriptEventKind kind, string? turnId, string? callId,
        long? assistantMessageRowId)
    {
        var identity = (turnId ?? "unknown") + ":";
        if (assistantMessageRowId is { } row)
            identity += row.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":";
        return Create(kind, identity + (callId ?? "unknown"));
    }

    public static string Create(SemanticTranscriptEventKind kind, string identity)
    {
        identity = string.IsNullOrWhiteSpace(identity) ? "unknown" : identity.Trim();
        var key = kind.ToWireName() + ":" + identity;
        if (key.Length <= 1_024)
        {
            return key;
        }

        var hash = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(key)))
            .ToLowerInvariant();
        return kind.ToWireName() + ":sha256:" + hash;
    }
}

public sealed record SemanticTranscriptEventDraft
{
    public required string SessionId { get; init; }

    public required string EventKey { get; init; }

    public required SemanticTranscriptEventKind Kind { get; init; }

    public string? TurnId { get; init; }

    public string? BlockId { get; init; }

    public string? ToolCallId { get; init; }

    public long? MessageRowId { get; init; }

    public long? ParentMessageRowId { get; init; }

    public JsonObject? Payload { get; init; }

    public double? Timestamp { get; init; }
}

public sealed record SemanticTranscriptEventRecord(
    long Id,
    string SessionId,
    string EventKey,
    SemanticTranscriptEventKind Kind,
    string? TurnId,
    string? BlockId,
    string? ToolCallId,
    long? MessageRowId,
    long? ParentMessageRowId,
    JsonObject? Payload,
    double Timestamp);

public interface ISemanticTranscriptEventStore
{
    Task<long> AppendTranscriptEventAsync(
        SemanticTranscriptEventDraft transcriptEvent,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SemanticTranscriptEventRecord>> GetTranscriptEventsAsync(
        string sessionId,
        long? afterEventId = null,
        int maximum = 2_000,
        CancellationToken cancellationToken = default);
}
