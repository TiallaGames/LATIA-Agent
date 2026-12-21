using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Events;
using LLATIA.Agent.Skills;
using LLATIA.Core.Automations;
using LLATIA.Observability;
using Microsoft.Extensions.Hosting;

namespace LLATIA.Services.Agent;

public sealed class SwitchingAgentWorkspaceGateway : IAgentWorkspaceGateway, IAgentEventBus, IHostedService
{
    private readonly AgentEngineHost _local;
    private readonly RemoteAgentWorkspaceGateway _remote;
    private readonly AgentGatewayConnectionService _connections;
    private readonly IStandardTelemetry _telemetry;
    private readonly HumanConversationTurnTracker _humanTurns;
    private readonly ChannelAgentEventBus _events = new();
    private readonly SemaphoreSlim _switchGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private IAgentWorkspaceGateway _active;
    private IAgentEventSubscription? _sourceSubscription;
    private CancellationTokenSource? _sourceLifetime;
    private Task? _sourcePump;
    private int _disposed;

    public SwitchingAgentWorkspaceGateway(
        AgentEngineHost local,
        RemoteAgentWorkspaceGateway remote,
        AgentGatewayConnectionService connections,
        IStandardTelemetry telemetry,
        HumanConversationTurnTracker humanTurns)
    {
        _local = local;
        _remote = remote;
        _connections = connections;
        _telemetry = telemetry;
        _humanTurns = humanTurns ?? throw new ArgumentNullException(nameof(humanTurns));
        _active = local;
        _local.StateChanged += OnSourceStateChanged;
        _remote.StateChanged += OnSourceStateChanged;
        _connections.ConnectionApplied += ApplyConnectionAsync;
    }

    public string SessionNamespace => Current.SessionNamespace;
    public AgentHostState State => _active.State;
    public string? LastErrorType => _active.LastErrorType;
    public AgentHistoryPagingMode HistoryPagingMode => _active.HistoryPagingMode;
    public bool SupportsSessionProjectMove => Current.SupportsSessionProjectMove;
    public bool SupportsProjectManagement => Current.SupportsProjectManagement;
    public bool IsRemoteWorkspace => Current.IsRemoteWorkspace;
    public event Action<AgentHostState>? StateChanged;
    public IAgentEventSubscription Subscribe() => _events.Subscribe();

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var profile = await _connections.GetProfileAsync(cancellationToken).ConfigureAwait(false);
        await SwitchAsync(profile, cancellationToken).ConfigureAwait(false);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _lifetime.Cancel();
        await StopSourcePumpAsync().ConfigureAwait(false);
        await _remote.DisconnectAsync().ConfigureAwait(false);
    }

    private Task ApplyConnectionAsync(AgentGatewayConnectionProfile profile)
        => SwitchAsync(profile, _lifetime.Token);

    private async Task SwitchAsync(AgentGatewayConnectionProfile profile, CancellationToken cancellationToken)
    {
        await _switchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await StopSourcePumpAsync().ConfigureAwait(false);
            if (profile.Mode == "local")
            {
                if (ReferenceEquals(_active, _remote)) _remote.RotateSessionNamespace();
                await _remote.DisconnectAsync().ConfigureAwait(false);
                _active = _local;
            }
            else
            {
                _remote.RotateSessionNamespace();
                await _remote.DisconnectAsync().ConfigureAwait(false);
                _active = _remote;
                await _remote.ConnectAsync(cancellationToken).ConfigureAwait(false);
            }
            StartSourcePump(_active);
            StateChanged?.Invoke(_active.State);
        }
        finally
        {
            _switchGate.Release();
        }
    }

    private void StartSourcePump(IAgentWorkspaceGateway source)
    {
        _sourceLifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _sourceSubscription = source.Subscribe();
        _sourcePump = PumpAsync(source, _sourceSubscription, _sourceLifetime.Token);
    }

    private async Task StopSourcePumpAsync()
    {
        _sourceLifetime?.Cancel();
        if (_sourceSubscription is not null) await _sourceSubscription.DisposeAsync().ConfigureAwait(false);
        if (_sourcePump is not null)
            try { await _sourcePump.ConfigureAwait(false); } catch (OperationCanceledException) { }
        _sourceLifetime?.Dispose();
        _sourceLifetime = null;
        _sourceSubscription = null;
        _sourcePump = null;
    }

    private async Task PumpAsync(
        IAgentWorkspaceGateway gateway,
        IAgentEventSubscription source,
        CancellationToken cancellationToken)
    {
        var sessionNamespace = gateway.SessionNamespace;
        try
        {
            await foreach (var item in source.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                await _events.PublishAsync(
                        item with { SessionNamespace = sessionNamespace },
                        cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    private void OnSourceStateChanged(AgentHostState state)
    {
        if (ReferenceEquals(_active, _local) && _local.State == state
            || ReferenceEquals(_active, _remote) && _remote.State == state)
            StateChanged?.Invoke(state);
    }

    private IAgentWorkspaceGateway Current => _active;
    public Task<IReadOnlyList<AgentSessionSnapshot>> ListSessionsAsync(CancellationToken cancellationToken = default) => Current.ListSessionsAsync(cancellationToken);
    public Task<IReadOnlyList<AgentSessionSnapshot>> SearchSessionsAsync(string query, CancellationToken cancellationToken = default) => Current.SearchSessionsAsync(query, cancellationToken);
    public Task<AgentProjectOverviewResult> GetProjectOverviewAsync(CancellationToken cancellationToken = default) => Current.GetProjectOverviewAsync(cancellationToken);
    public Task<AgentProjectOverviewSnapshot> CreateProjectAsync(AgentProjectEdit edit, bool activate, CancellationToken cancellationToken = default) => Current.CreateProjectAsync(edit, activate, cancellationToken);
    public Task<AgentProjectOverviewSnapshot> UpdateProjectAsync(string projectId, AgentProjectEdit edit, CancellationToken cancellationToken = default) => Current.UpdateProjectAsync(projectId, edit, cancellationToken);
    public Task DeleteProjectAsync(string projectId, CancellationToken cancellationToken = default) => Current.DeleteProjectAsync(projectId, cancellationToken);
    public Task SetActiveProjectAsync(string? projectId, CancellationToken cancellationToken = default) => Current.SetActiveProjectAsync(projectId, cancellationToken);
    public Task<AgentSessionSnapshot> CreateSessionAsync(string? title = null, string? personality = null, CancellationToken cancellationToken = default, string? workingDirectory = null) => Current.CreateSessionAsync(title, personality, cancellationToken, workingDirectory);
    public Task<AgentSessionSnapshot> CreateCodingSessionAsync(AgentCodingSessionOptions options, string? title = null, string? personality = null, CancellationToken cancellationToken = default, string? workingDirectory = null) => Current.CreateCodingSessionAsync(options, title, personality, cancellationToken, workingDirectory);
    public Task<bool> RenameSessionAsync(string sessionId, string title, CancellationToken cancellationToken = default) => Current.RenameSessionAsync(sessionId, title, cancellationToken);
    public Task<AgentSessionMoveResult> SetSessionProjectAsync(string sessionId, string? projectId, CancellationToken cancellationToken = default) => Current.SetSessionProjectAsync(sessionId, projectId, cancellationToken);
    public Task UpdateSessionSidebarStatesAsync(IReadOnlyCollection<AgentSessionSidebarStateUpdate> updates, CancellationToken cancellationToken = default) => Current.UpdateSessionSidebarStatesAsync(updates, cancellationToken);
    public Task SaveSessionSidebarOrderAsync(AgentSessionSidebarOrderKind kind, IReadOnlyList<string> orderedSessionIds, CancellationToken cancellationToken = default) => Current.SaveSessionSidebarOrderAsync(kind, orderedSessionIds, cancellationToken);
    public Task<bool> DeleteSessionAsync(string sessionId, CancellationToken cancellationToken = default) => Current.DeleteSessionAsync(sessionId, cancellationToken);
    public Task<AgentSessionDeleteResult> SoftDeleteSessionsAsync(IReadOnlyCollection<string> sessionIds, TimeSpan? undoWindow = null, CancellationToken cancellationToken = default) => Current.SoftDeleteSessionsAsync(sessionIds, undoWindow, cancellationToken);
    public Task<AgentSessionDeleteUndoResult> UndoSessionDeleteAsync(string undoToken, CancellationToken cancellationToken = default) => Current.UndoSessionDeleteAsync(undoToken, cancellationToken);
    public Task<IReadOnlyList<AgentHistoryEntry>> GetHistoryAsync(string sessionId, CancellationToken cancellationToken = default) => Current.GetHistoryAsync(sessionId, cancellationToken);
    public Task<AgentHistoryPage> GetHistoryPageAsync(string sessionId, string? cursor = null, int limit = 200, CancellationToken cancellationToken = default) => Current.GetHistoryPageAsync(sessionId, cursor, limit, cancellationToken);
    public async Task SubmitPromptAsync(
        string sessionId,
        string prompt,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        var humanSubmit = _humanTurns.MarkHumanSubmit(sessionId);
        var remote = ReferenceEquals(Current, _remote);
        using var span = _telemetry.StartSpan(
            StandardEventKind.Ui,
            "ui.submit_prompt",
            sessionId,
            new Dictionary<string, object?>
            {
                ["mode"] = remote ? "remote" : "local",
                ["remote"] = remote,
                ["transport"] = remote ? "websocket" : "in_process",
            });
        try
        {
            await Current.SubmitPromptAsync(sessionId, prompt, cancellationToken)
                .ConfigureAwait(false);
            span.SetOutcome("ok");
        }
        catch (Exception exception)
        {
            _humanTurns.Cancel(humanSubmit);
            span.Fail(exception);
            throw;
        }
    }
    public Task<AgentSideQuestionResult> AskSideQuestionAsync(
        string sessionId,
        string question,
        CancellationToken cancellationToken = default)
        => Current.AskSideQuestionAsync(sessionId, question, cancellationToken);
    public Task<AgentImageAttachment> AttachImageAsync(string sessionId, string path, CancellationToken cancellationToken = default) => Current.AttachImageAsync(sessionId, path, cancellationToken);
    public Task<AgentFileAttachment> AttachFileAsync(string sessionId, string path, CancellationToken cancellationToken = default) => Current.AttachFileAsync(sessionId, path, cancellationToken);
    public Task<AgentImageAttachment> AttachImageBytesAsync(string sessionId, ReadOnlyMemory<byte> bytes, string? fileName = null, CancellationToken cancellationToken = default) => Current.AttachImageBytesAsync(sessionId, bytes, fileName, cancellationToken);
    public Task<bool> DetachImageAsync(string sessionId, string attachmentIdOrPath, CancellationToken cancellationToken = default) => Current.DetachImageAsync(sessionId, attachmentIdOrPath, cancellationToken);
    public async Task RewindPromptAsync(
        string sessionId,
        int userOrdinal,
        string prompt,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        var humanSubmit = _humanTurns.MarkHumanSubmit(sessionId);
        try
        {
            await Current.RewindPromptAsync(sessionId, userOrdinal, prompt, cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            _humanTurns.Cancel(humanSubmit);
            throw;
        }
    }
    public Task RewindTurnsAsync(string sessionId, int userTurnCount, CancellationToken cancellationToken = default) => Current.RewindTurnsAsync(sessionId, userTurnCount, cancellationToken);
    public Task<AgentSessionSnapshot?> ForkMessageAsync(string parentSessionId, string role, string content, CancellationToken cancellationToken = default) => Current.ForkMessageAsync(parentSessionId, role, content, cancellationToken);
    public bool Interrupt(string sessionId, string? message = null) => Current.Interrupt(sessionId, message);
    public Task<bool> RespondAsync(AgentInteractionKind kind, string requestId, string response, CancellationToken cancellationToken = default) => Current.RespondAsync(kind, requestId, response, cancellationToken);
    public Task<bool> RespondAsync(AgentInteractionKind kind, string sessionId, string? requestId, string response, CancellationToken cancellationToken = default) => Current.RespondAsync(kind, sessionId, requestId, response, cancellationToken);
    public Task<bool> RespondClarifyQuestionAsync(string sessionId, string requestId, string questionId, string response, CancellationToken cancellationToken = default) => Current.RespondClarifyQuestionAsync(sessionId, requestId, questionId, response, cancellationToken);
    public Task<bool> SetApprovalModeAsync(string mode, CancellationToken cancellationToken = default) => Current.SetApprovalModeAsync(mode, cancellationToken);
    public Task<bool> SetPersonalityAsync(string sessionId, string? personality, CancellationToken cancellationToken = default) => Current.SetPersonalityAsync(sessionId, personality, cancellationToken);
    public Task<AgentSessionSnapshot?> SetSessionModelAsync(string sessionId, string model, string provider, string reasoningEffort = "auto", CancellationToken cancellationToken = default) => Current.SetSessionModelAsync(sessionId, model, provider, reasoningEffort, cancellationToken);
    public Task<AgentSessionSnapshot?> SetSessionModelOptionsAsync(string sessionId, string model, string provider, string reasoningEffort, bool fastMode, CancellationToken cancellationToken = default) => Current.SetSessionModelOptionsAsync(sessionId, model, provider, reasoningEffort, fastMode, cancellationToken);
    public Task<CommandsCatalogResult> GetCommandsCatalogAsync(CancellationToken cancellationToken = default) => Current.GetCommandsCatalogAsync(cancellationToken);
    public Task<SlashCompletionResult> CompleteSlashAsync(string text, int limit = 30, CancellationToken cancellationToken = default) => Current.CompleteSlashAsync(text, limit, cancellationToken);
    public Task<SlashCompletionResult> CompleteSlashForSessionAsync(string sessionId, string text, int limit = 30, CancellationToken cancellationToken = default) => Current.CompleteSlashForSessionAsync(sessionId, text, limit, cancellationToken);
    public Task<SlashCompletionResult> CompleteContextReferencesAsync(string sessionId, string word, int limit = 30, CancellationToken cancellationToken = default) => Current.CompleteContextReferencesAsync(sessionId, word, limit, cancellationToken);
    public ValueTask PublishAsync(AgentEvent agentEvent, CancellationToken cancellationToken = default)
        => _events.PublishAsync(
            string.IsNullOrWhiteSpace(agentEvent.SessionNamespace)
                ? agentEvent with { SessionNamespace = SessionNamespace }
                : agentEvent,
            cancellationToken);

    public async ValueTask DisposeAsync()
    {
        // Multiple DI aliases resolve to this singleton and may dispose it again.
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _connections.ConnectionApplied -= ApplyConnectionAsync;
        _local.StateChanged -= OnSourceStateChanged;
        _remote.StateChanged -= OnSourceStateChanged;
        _lifetime.Cancel();
        await StopSourcePumpAsync().ConfigureAwait(false);
        await _events.DisposeAsync().ConfigureAwait(false);
        _lifetime.Dispose();
        _switchGate.Dispose();
    }
}
