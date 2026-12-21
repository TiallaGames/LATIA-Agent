
namespace LLATIA.Agent.Memory;

using System.Text.Json.Nodes;

public sealed record MemoryTurnSnapshot(
    string SystemContext,
    int MemoryCharacters = 0,
    int MemoryLimit = 0,
    int UserCharacters = 0,
    int UserLimit = 0)
{
    public static MemoryTurnSnapshot Empty { get; } = new(string.Empty);
}

public static class MemoryCheckpointContract
{
    public const int CurrentApiVersion = 2;
}

public sealed record MemoryPreCompressRequest(
    string SessionId,
    IReadOnlyList<JsonObject> Messages,
    IReadOnlyList<JsonObject> EvidenceMessages,
    bool RequireCheckpoint = false,
    int CheckpointApiVersion = MemoryCheckpointContract.CurrentApiVersion)
{
    public static MemoryPreCompressRequest Create(
        string sessionId,
        IReadOnlyList<JsonObject> messages,
        bool requireCheckpoint = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(messages);
        return new MemoryPreCompressRequest(
            sessionId,
            messages,
            NormalizeEvidence(messages),
            requireCheckpoint);
    }

    private static IReadOnlyList<JsonObject> NormalizeEvidence(
        IReadOnlyList<JsonObject> messages)
    {
        var evidence = new List<JsonObject>(messages.Count);
        foreach (var message in messages)
        {
            var role = message["role"]?.GetValue<string>()?.Trim().ToLowerInvariant();
            if (role is not ("user" or "assistant")
                || ReadBoolean(message, "is_internal")
                || ReadBoolean(message, "is_compressed_summary"))
            {
                continue;
            }

            var content = message["content"]?.GetValue<string>() ?? string.Empty;
            if (role == "assistant"
                && ReadBoolean(message, "has_tool_calls")
                && string.IsNullOrWhiteSpace(content))
            {
                continue;
            }

            var normalized = new JsonObject
            {
                ["role"] = role,
                ["content"] = content,
            };
            if (message["id"] is { } id)
            {
                normalized["id"] = id.DeepClone();
            }
            if (message["timestamp"] is { } timestamp)
            {
                normalized["timestamp"] = timestamp.DeepClone();
            }
            evidence.Add(normalized);
        }

        return evidence;
    }

    private static bool ReadBoolean(JsonObject message, string propertyName)
    {
        try
        {
            return message[propertyName]?.GetValue<bool>() == true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}

public sealed class MemoryCheckpointUnavailableException(string message, Exception? inner = null)
    : InvalidOperationException(message, inner);

public interface IMemorySurface
{
    int PreCompressCheckpointApiVersion => 1;

    ValueTask PrepareTurnAsync(
        string sessionId,
        string userMessage,
        CancellationToken cancellationToken = default)
        => ValueTask.CompletedTask;

    ValueTask<MemoryTurnSnapshot> GetContextAsync(
        string sessionId,
        CancellationToken cancellationToken = default);

    ValueTask OnTurnCompletedAsync(
        string sessionId,
        string userMessage,
        string? assistantMessage,
        CancellationToken cancellationToken = default);

    ValueTask OnSessionReboundAsync(string previousSessionId, string sessionId,
        CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

    ValueTask<string> OnPreCompressAsync(
        string sessionId,
        IReadOnlyList<JsonObject> messages,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(string.Empty);

    ValueTask<string> OnPreCompressAsync(
        MemoryPreCompressRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.RequireCheckpoint
            && PreCompressCheckpointApiVersion < request.CheckpointApiVersion)
        {
            return ValueTask.FromException<string>(new MemoryCheckpointUnavailableException(
                $"Required pre-compression memory checkpoint API v{request.CheckpointApiVersion} is unavailable."));
        }

        return OnPreCompressAsync(request.SessionId, request.Messages, cancellationToken);
    }

    ValueTask OnSessionEndAsync(
        string sessionId,
        IReadOnlyList<JsonObject> messages,
        CancellationToken cancellationToken = default)
        => ValueTask.CompletedTask;
}

public sealed class NoOpMemorySurface : IMemorySurface
{
    public ValueTask PrepareTurnAsync(
        string sessionId,
        string userMessage,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(userMessage);
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.CompletedTask;
    }

    public ValueTask<MemoryTurnSnapshot> GetContextAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(MemoryTurnSnapshot.Empty);
    }

    public ValueTask OnTurnCompletedAsync(
        string sessionId,
        string userMessage,
        string? assistantMessage,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(userMessage);
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.CompletedTask;
    }
}
