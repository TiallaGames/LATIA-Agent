using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Engine;
using LLATIA.Agent.State;

namespace LLATIA.Services.Agent;

public sealed partial class AgentEngineHost
{
    public async Task RewindTurnsAsync(
        string sessionId,
        int userTurnCount,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (userTurnCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(userTurnCount));
        }

        await EnsureWorkspaceReadyAsync(cancellationToken).ConfigureAwait(false);
        await StopEngineForHistoryMutationAsync(sessionId, cancellationToken).ConfigureAwait(false);

        var messages = await Sessions.GetMessagesAsync(
            sessionId,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        var userMessages = messages
            .Where(message => !message.IsInternal
                && string.Equals(message.Role, "user", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (userMessages.Length < userTurnCount)
        {
            throw new InvalidOperationException("The selected user message is no longer in this session history.");
        }

        var target = userMessages[^userTurnCount];
        if (!await Sessions.TruncateMessagesFromAsync(sessionId, target.Id, cancellationToken)
                .ConfigureAwait(false))
        {
            throw new InvalidOperationException("The selected user message could not be rewound.");
        }

        _approvals?.ClearSession(sessionId);
        _computerUseTool?.ClearSession(sessionId);
        _clarify?.ClearSession(sessionId);
        _todo?.ClearSession(sessionId);
        if (_codeExecution is not null)
        {
            await _codeExecution.ClearSessionAsync(sessionId).ConfigureAwait(false);
        }
    }

    public async Task RewindPromptAsync(
        string sessionId,
        int userOrdinal,
        string prompt,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        if (userOrdinal < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(userOrdinal));
        }

        await EnsureWorkspaceReadyAsync(cancellationToken).ConfigureAwait(false);
        await StopEngineForHistoryMutationAsync(sessionId, cancellationToken).ConfigureAwait(false);

        var messages = await Sessions.GetMessagesAsync(
            sessionId,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        var target = messages
            .Where(message => !message.IsInternal
                && string.Equals(message.Role, "user", StringComparison.OrdinalIgnoreCase))
            .ElementAtOrDefault(userOrdinal)
            ?? throw new InvalidOperationException("The selected user message is no longer in this session history.");

        _ = await GetOrCreateEngineAsync(sessionId, cancellationToken).ConfigureAwait(false);
        await StopEngineForHistoryMutationAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (!await Sessions.TruncateMessagesFromAsync(sessionId, target.Id, cancellationToken)
                .ConfigureAwait(false))
        {
            throw new InvalidOperationException("The selected user message could not be rewound.");
        }

        _approvals?.ClearSession(sessionId);
        _computerUseTool?.ClearSession(sessionId);
        _clarify?.ClearSession(sessionId);
        _todo?.ClearSession(sessionId);
        if (_codeExecution is not null)
        {
            await _codeExecution.ClearSessionAsync(sessionId).ConfigureAwait(false);
        }
        var engine = await GetOrCreateEngineAsync(sessionId, cancellationToken).ConfigureAwait(false);
        _ = await engine.SubmitPromptAsync(prompt.Trim(), cancellationToken).ConfigureAwait(false);
    }

    public async Task<AgentSessionSnapshot?> ForkMessageAsync(
        string parentSessionId,
        string role,
        string content,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(parentSessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(role);
        ArgumentException.ThrowIfNullOrWhiteSpace(content);
        var normalizedRole = role.Trim().ToLowerInvariant();
        if (normalizedRole is not ("user" or "assistant"))
        {
            throw new ArgumentException("Only user or assistant messages can seed a fork.", nameof(role));
        }

        await EnsureWorkspaceReadyAsync(cancellationToken).ConfigureAwait(false);
        var parent = await Sessions.GetSessionAsync(parentSessionId, cancellationToken).ConfigureAwait(false);
        if (parent is null)
        {
            return null;
        }

        var existing = await Sessions.ListSessionsAsync(cancellationToken).ConfigureAwait(false);
        var forkNumber = existing.Count(session =>
            string.Equals(session.ParentSessionId, parentSessionId, StringComparison.Ordinal)) + 1;
        var parentTitle = parent.Title ?? parent.DisplayName ?? "Conversation";
        var modelConfig = ParseModelConfig(parent.ModelConfig);
        modelConfig["_branched_from"] = parentSessionId;
        var childId = Guid.NewGuid().ToString("N");

        await Sessions.CreateSessionAsync(
            new SessionCreate
            {
                Id = childId,
                Source = "llatia-desktop",
                Model = parent.Model,
                ModelConfig = modelConfig.ToJsonString(),
                SystemPrompt = parent.SystemPrompt,
                ParentSessionId = parentSessionId,
                Cwd = parent.Cwd,
                ProfileName = parent.ProfileName ?? Home.ProfileName,
            },
            cancellationToken).ConfigureAwait(false);
        await Sessions.AppendMessageAsync(
            new MessageDraft
            {
                SessionId = childId,
                Role = normalizedRole,
                Content = content,
            },
            cancellationToken).ConfigureAwait(false);

        var child = await Sessions.GetSessionAsync(childId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The forked session could not be read back.");
        child = child with
        {
            Title = $"{parentTitle} · Fork {forkNumber}",
            GitBranch = parent.GitBranch,
            GitRepoRoot = parent.GitRepoRoot,
        };
        await Sessions.UpdateSessionAsync(child, cancellationToken).ConfigureAwait(false);
        return ToSnapshot(child);
    }

    private async Task StopEngineForHistoryMutationAsync(
        string sessionId,
        CancellationToken cancellationToken)
    {
        if (!_engines.TryGetValue(sessionId, out var engine))
        {
            await DisposeSubagentCoordinatorAsync(sessionId).ConfigureAwait(false);
            return;
        }

        InterruptEngine(engine, sessionId, "Conversation rewound by user.");
        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        while (engine.State is AgentEngineState.Running or AgentEngineState.Interrupting)
        {
            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new TimeoutException("The active turn did not stop before the rewind timeout.");
            }

            await Task.Delay(25, cancellationToken).ConfigureAwait(false);
        }

        AgentEngine? removed = null;
        await _engineGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_engines.TryGetValue(sessionId, out var current)
                && ReferenceEquals(current, engine)
                && _engines.TryRemove(sessionId, out var detached))
            {
                removed = detached;
            }
        }
        finally
        {
            _engineGate.Release();
        }

        if (removed is not null)
        {
            await removed.DisposeAsync().ConfigureAwait(false);
        }

        await DisposeSubagentCoordinatorAsync(sessionId).ConfigureAwait(false);
    }
}
