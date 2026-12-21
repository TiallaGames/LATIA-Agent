
using System.Text.Json.Nodes;

namespace LLATIA.Agent.Memory;

public sealed record MemoryProviderContext(
    string AgentHome,
    string Platform,
    string AgentContext = "primary",
    string AgentIdentity = "",
    string AgentWorkspace = "llatia",
    string ParentSessionId = "",
    string UserId = "",
    MemoryScope RelationshipMemoryScope = MemoryScope.Isolated);

public interface IMemoryProvider : IAsyncDisposable
{
    string Name { get; }

    int PreCompressCheckpointApiVersion => 1;

    bool IsAvailable();

    ValueTask InitializeAsync(
        string sessionId,
        MemoryProviderContext context,
        CancellationToken cancellationToken = default);

    ValueTask<string> GetSystemPromptBlockAsync(CancellationToken cancellationToken = default)
        => ValueTask.FromResult(string.Empty);

    ValueTask<string> PrefetchAsync(
        string query,
        string sessionId = "",
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(string.Empty);

    ValueTask QueuePrefetchAsync(
        string query,
        string sessionId = "",
        CancellationToken cancellationToken = default)
        => ValueTask.CompletedTask;

    ValueTask SyncTurnAsync(
        string userContent,
        string assistantContent,
        string sessionId = "",
        IReadOnlyList<JsonObject>? messages = null,
        CancellationToken cancellationToken = default)
        => ValueTask.CompletedTask;

    IReadOnlyList<JsonObject> GetToolSchemas();

    ValueTask<string> HandleToolCallAsync(
        string toolName,
        JsonObject arguments,
        CancellationToken cancellationToken = default)
        => ValueTask.FromException<string>(
            new NotSupportedException($"Provider {Name} does not handle tool {toolName}."));

    ValueTask OnTurnStartAsync(int turnNumber, CancellationToken cancellationToken = default)
        => ValueTask.CompletedTask;

    ValueTask OnSessionEndAsync(
        IReadOnlyList<JsonObject> messages,
        CancellationToken cancellationToken = default)
        => ValueTask.CompletedTask;

    ValueTask OnSessionSwitchAsync(
        string newSessionId,
        string parentSessionId = "",
        bool reset = false,
        bool rewound = false,
        CancellationToken cancellationToken = default)
        => ValueTask.CompletedTask;

    ValueTask<string> OnPreCompressAsync(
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

        return OnPreCompressAsync(
            request.RequireCheckpoint ? request.EvidenceMessages : request.Messages,
            cancellationToken);
    }

    ValueTask OnMemoryWriteAsync(
        string action,
        string target,
        string content,
        IReadOnlyDictionary<string, object?>? metadata = null,
        CancellationToken cancellationToken = default)
        => ValueTask.CompletedTask;

    ValueTask OnDelegationAsync(
        string task,
        string result,
        string childSessionId = "",
        CancellationToken cancellationToken = default)
        => ValueTask.CompletedTask;

    IReadOnlyList<string> GetBackupPaths() => Array.Empty<string>();
}
