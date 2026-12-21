
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLATIA.Agent.Config;
using LLATIA.Agent.Context;
using LLATIA.Agent.ContextCompiler;
using LLATIA.Agent.Events;
using LLATIA.Agent.Memory;
using LLATIA.Agent.Mcp;
using LLATIA.Agent.Multimodal;
using LLATIA.Agent.Providers;
using LLATIA.Agent.Recovery;
using LLATIA.Agent.Routing;
using LLATIA.Agent.Security;
using LLATIA.Agent.Sandbox;
using LLATIA.Agent.SafetyTwin;
using LLATIA.Agent.Skills;
using LLATIA.Agent.State;
using LLATIA.Agent.SystemPrompt;
using LLATIA.Agent.Text;
using LLATIA.Agent.Tools;
using LLATIA.Core.Evals;
using LLATIA.Observability;

namespace LLATIA.Agent.Engine;

public sealed partial class AgentEngine : IAsyncDisposable
{
    private const int MaxParallelToolWorkers = 8;
    private const int MaxDroppedToolCallRecoveryAttempts = 3;
    private const string DroppedToolCallRecoveryPrompt =
        "Your previous turn indicated a tool call but none was included. "
        + "Do not narrate a plan or restate intent — issue the actual tool call now "
        + "to continue the task.";
    private const string IterationBudgetSynthesisPrompt =
        "The tool-call budget for this turn has been reached. Do not call, request, or describe "
        + "any more tools. Give the best complete final answer now using only the user request "
        + "and the completed tool results already in this conversation. Clearly state any remaining "
        + "uncertainty or unfinished work.";
    private const int MaxModelToolResultCharacters = 100_000;

    public const string SteerMarkerOpen =
        "[OUT-OF-BAND USER MESSAGE — a direct message from the user, delivered mid-turn; not tool output]";
    public const string SteerMarkerClose = "[/OUT-OF-BAND USER MESSAGE]";

    private readonly object _gate = new();
    private readonly AgentEngineOptions _options;
    private readonly IProviderRuntime _providerRuntime;
    private readonly SessionDb _sessionDb;
    private readonly IToolDispatcher _tools;
    private readonly ISystemPromptComposer _systemPromptComposer;
    private readonly IMemorySurface _memorySurface;
    private readonly IContextEngine _contextEngine;
    private readonly IUserPromptPreprocessor _promptPreprocessor;
    private readonly IUsageCostEstimator _usageCostEstimator;
    private readonly IProviderRoutingClassifier _routingClassifier;
    private readonly IExecutionBroker _executionBroker;
    private readonly IStandardTelemetry? _telemetry;
    private readonly IOperationLedger? _operationLedger;
    private readonly Func<OperationRecord, string?, CancellationToken, Task>? _operationLink;
    private readonly IToolResultArtifactSink? _toolResultArtifacts;
    private readonly IAsyncDisposable? _ownedCapabilityScope;
    private readonly bool _ownsExecutionBroker;
    private readonly SessionEventRouter _events;
    private readonly AgentTurnFenceRegistry _turnFences;
    private readonly SessionActivityTracker _activity;
    private readonly NativeResponsesCompactionPolicy _nativeResponsesCompactionPolicy;
    private readonly CancellationTokenSource _lifetime = new();
    private IAgentIdleTurnSource? _idleTurnSource;
    private IAgentChildController? _childController;
    private IMcpReloadController? _mcpController;
    private CancellationTokenSource? _activeTurn;
    private AgentTurnLease? _activeTurnLease;
    private TaskCompletionSource? _activeTurnCompletion;
    private AgentEngineState _state;
    private bool _interruptRequested;
    private bool _lightweightChatTurn;
    private string? _interruptMessage;
    private string? _pendingSteer;
    private string? _personality;
    private string? _personalityOverlay;
    private string _sessionId;
    private int _idleDrainScheduled;
    private readonly Dictionary<string, string> _systemPromptMemoryFingerprints =
        new(StringComparer.Ordinal);
    private readonly object _requestMessageCacheGate = new();
    private RequestMessageProjectionCache? _requestMessageCache;
    private string[] _workspaceRoots = [];

    public AgentEngine(
        AgentEngineOptions options,
        IModelProvider provider,
        SessionDb sessionDb,
        IAgentEventBus eventBus,
        IToolDispatcher? tools = null,
        ISystemPromptComposer? systemPromptComposer = null,
        IMemorySurface? memorySurface = null,
        IContextEngine? contextEngine = null,
        IUserPromptPreprocessor? promptPreprocessor = null,
        IUsageCostEstimator? usageCostEstimator = null,
        IExecutionBroker? executionBroker = null,
        IStandardTelemetry? telemetry = null,
        IOperationLedger? operationLedger = null,
        Func<OperationRecord, string?, CancellationToken, Task>? operationLink = null,
        IProviderRoutingClassifier? routingClassifier = null,
        IToolResultArtifactSink? toolResultArtifactSink = null,
        IAsyncDisposable? ownedCapabilityScope = null)
        : this(
            options,
            new FixedProviderRuntime(provider),
            sessionDb,
            eventBus,
            tools,
            systemPromptComposer,
            memorySurface,
            contextEngine,
            promptPreprocessor,
            usageCostEstimator,
            executionBroker,
            telemetry,
            operationLedger,
            operationLink,
            routingClassifier,
            toolResultArtifactSink,
            ownedCapabilityScope)
    {
    }

    public AgentEngine(
        AgentEngineOptions options,
        IProviderRuntime providerRuntime,
        SessionDb sessionDb,
        IAgentEventBus eventBus,
        IToolDispatcher? tools = null,
        ISystemPromptComposer? systemPromptComposer = null,
        IMemorySurface? memorySurface = null,
        IContextEngine? contextEngine = null,
        IUserPromptPreprocessor? promptPreprocessor = null,
        IUsageCostEstimator? usageCostEstimator = null,
        IExecutionBroker? executionBroker = null,
        IStandardTelemetry? telemetry = null,
        IOperationLedger? operationLedger = null,
        Func<OperationRecord, string?, CancellationToken, Task>? operationLink = null,
        IProviderRoutingClassifier? routingClassifier = null,
        IToolResultArtifactSink? toolResultArtifactSink = null,
        IAsyncDisposable? ownedCapabilityScope = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _options.Validate();
        _nativeResponsesCompactionPolicy = new NativeResponsesCompactionPolicy(_options.Context);
        _workspaceRoots =
        [
            NormalizeWorkspaceRoot(_options.WorkspaceRoot ?? _options.WorkingDirectory),
        ];
        _providerRuntime = providerRuntime ?? throw new ArgumentNullException(nameof(providerRuntime));
        _sessionDb = sessionDb ?? throw new ArgumentNullException(nameof(sessionDb));
        var selectedTools = tools ?? EmptyToolDispatcher.Instance;
        _tools = SafetyTwinCoordinator.Shared.Enabled
                 && selectedTools is not ISafetyTwinDispatcher { HasSafetyTwin: true }
            ? new SafetyTwinToolDispatcher(
                selectedTools,
                SafetyTwinCoordinator.Shared)
            : selectedTools;
        var defaultAgentHome = AgentHome.Resolve().Directory;
        _systemPromptComposer = systemPromptComposer
            ?? new SystemPromptComposer(defaultAgentHome);
        _memorySurface = memorySurface ?? new NoOpMemorySurface();
        _promptPreprocessor = promptPreprocessor
            ?? SkillCommandProcessor.CreateDefault(defaultAgentHome);
        _usageCostEstimator = usageCostEstimator ?? UnknownUsageCostEstimator.Instance;
        _routingClassifier = routingClassifier ?? DeterministicProviderRoutingClassifier.Instance;
        _executionBroker = executionBroker ?? new DefaultExecutionBroker(
            telemetry: telemetry,
            operationLedger: operationLedger);
        _operationLedger = operationLedger;
        _operationLink = operationLink;
        _toolResultArtifacts = toolResultArtifactSink;
        _ownedCapabilityScope = ownedCapabilityScope;
        _ownsExecutionBroker = executionBroker is null;
        _telemetry = telemetry;
        _sessionId = options.SessionId;
        _turnFences = AgentTurnFenceRegistry.For(sessionDb);
        _activity = new SessionActivityTracker(sessionDb, options.SessionId);
        _contextEngine = contextEngine ?? new ContextEngine(
            sessionDb,
            options.Context,
            UnavailableAuxiliaryClient.Instance,
            options.Model,
            options.Provider);
        _events = new SessionEventRouter(
            eventBus ?? throw new ArgumentNullException(nameof(eventBus)),
            options.SessionId,
            sessionDb);
    }

    public string SessionId
    {
        get
        {
            lock (_gate)
            {
                return _sessionId;
            }
        }
    }

    public SessionActivitySnapshot Activity => _activity.Snapshot;

    public AgentEngineState State
    {
        get
        {
            lock (_gate)
            {
                return _state;
            }
        }
    }

    private ProviderRuntimeRoute? ActiveRoute => _providerRuntime.CurrentRoute;

    private string ActiveModel
    {
        get
        {
            var route = ActiveRoute;
            return string.IsNullOrWhiteSpace(route?.Model) ? _options.Model : route.Model;
        }
    }

    private string ActiveProvider
    {
        get
        {
            var route = ActiveRoute;
            return string.IsNullOrWhiteSpace(route?.ProviderId)
                ? _options.Provider
                : route.ProviderId;
        }
    }

    private ReasoningConfiguration? ActiveReasoning
    {
        get
        {
            var route = ActiveRoute;
            return route is null ? _options.Reasoning : route.Reasoning;
        }
    }

    public string? Personality
    {
        get
        {
            lock (_gate)
            {
                return _personality;
            }
        }
    }

    public IReadOnlyCollection<string> AvailablePersonalities
        => _systemPromptComposer is IPersonalityCatalog catalog
            ? catalog.PersonalityNames
            : Array.Empty<string>();

    public void RebindProjectWorkspace(
        string workingDirectory,
        IReadOnlyList<string> workspaceRoots)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ArgumentNullException.ThrowIfNull(workspaceRoots);

        var normalizedWorkingDirectory = NormalizeWorkspaceRoot(workingDirectory);
        if (!Directory.Exists(normalizedWorkingDirectory))
        {
            throw new DirectoryNotFoundException(
                $"The project working directory does not exist: {normalizedWorkingDirectory}");
        }

        var normalizedRoots = workspaceRoots
            .Where(root => !string.IsNullOrWhiteSpace(root))
            .Select(NormalizeWorkspaceRoot)
            .Where(Directory.Exists)
            .Distinct(OperatingSystem.IsWindows()
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal)
            .ToArray();
        if (normalizedRoots.Length == 0
            || !normalizedRoots.Any(root => IsWithinWorkspaceRoot(normalizedWorkingDirectory, root)))
        {
            throw new ArgumentException(
                "The project working directory must be contained by an available workspace root.",
                nameof(workspaceRoots));
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_state == AgentEngineState.Disposed, this);
            _workspaceRoots = normalizedRoots;
        }

        _systemPromptComposer.Invalidate(SessionId);
    }

    public void AttachBackgroundWork(
        IAgentIdleTurnSource idleTurnSource,
        IAgentChildController? childController = null)
    {
        ArgumentNullException.ThrowIfNull(idleTurnSource);
        IAgentIdleTurnSource? previous;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_state == AgentEngineState.Disposed, this);
            previous = _idleTurnSource;
            _idleTurnSource = idleTurnSource;
            _childController = childController;
        }

        if (previous is not null)
        {
            previous.WorkAvailable -= OnIdleWorkAvailable;
        }

        idleTurnSource.WorkAvailable += OnIdleWorkAvailable;
        ScheduleIdleWorkDrain();
    }

    public void AttachMcp(IMcpReloadController controller)
    {
        ArgumentNullException.ThrowIfNull(controller);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_state == AgentEngineState.Disposed, this);
            _mcpController = controller;
        }
    }

    public Task<McpReloadResult> ReloadMcpAsync(
        CancellationToken cancellationToken = default)
    {
        IMcpReloadController controller;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_state == AgentEngineState.Disposed, this);
            if (_state != AgentEngineState.Idle)
            {
                throw new InvalidOperationException("MCP reload requires an idle session.");
            }

            controller = _mcpController
                ?? throw new InvalidOperationException("No MCP controller is attached.");
        }

        return controller.ReloadMcpAsync(cancellationToken);
    }

    public async ValueTask<bool> SetPersonalityAsync(
        string? name,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalized = name?.Trim();
        string? selectedName;
        string? overlay;
        if (string.IsNullOrEmpty(normalized)
            || normalized.Equals("none", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("default", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("neutral", StringComparison.OrdinalIgnoreCase))
        {
            selectedName = null;
            overlay = null;
        }
        else if (_systemPromptComposer is IPersonalityCatalog catalog
                 && catalog.TryResolvePersonality(normalized, out var resolved))
        {
            selectedName = normalized.ToLowerInvariant();
            overlay = resolved;
        }
        else
        {
            return false;
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_state == AgentEngineState.Disposed, this);
            _personality = selectedName;
            _personalityOverlay = overlay;
        }

        var sessionId = SessionId;
        _systemPromptComposer.Invalidate(sessionId);
        await _events.PublishAsync(
            AgentEventType.SessionInfo,
            new JsonObject
            {
                ["session_id"] = sessionId,
                ["model"] = ActiveModel,
                ["provider"] = ActiveProvider,
                ["source"] = _options.Source,
                ["personality"] = selectedName,
            },
            cancellationToken).ConfigureAwait(false);
        return true;
    }

    public ContextUsage GetUsage() => _contextEngine.GetUsage();

    public async Task<ContextBreakdown> GetContextBreakdown(
        CancellationToken cancellationToken = default)
    {
        var prompt = await ComposeSystemPromptAsync(cancellationToken).ConfigureAwait(false);
        var messages = await _sessionDb.GetMessagesAsync(
            SessionId,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return _contextEngine.GetContextBreakdown(
            prompt.Parts,
            prompt.Memory,
            _tools.Schemas,
            messages,
            ActiveModel);
    }

    public Task<ContextCompressionResult> Compress(
        string? focusTopic = null,
        CancellationToken cancellationToken = default)
        => CompressAsync(focusTopic, cancellationToken);

    public async Task<ContextCompressionResult> CompressAsync(
        string? focusTopic = null,
        CancellationToken cancellationToken = default)
    {
        CancellationTokenSource turn;
        AgentTurnLease turnLease;
        TaskCompletionSource completion;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_state == AgentEngineState.Disposed, this);
            if (_state != AgentEngineState.Idle)
            {
                throw new InvalidOperationException(
                    "Manual compression requires an idle session; automatic pressure checks run inside turns.");
            }
            (turn, turnLease, completion) = BeginTurnLocked(cancellationToken);
        }

        try
        {
            var prompt = await ComposeSystemPromptAsync(turn.Token, turnLease).ConfigureAwait(false);
            var result = await CompressWithStatusAsync(
                turnLease.SessionId, prompt.Rendered, focusTopic, force: true,
                turn.Token, turnLease).ConfigureAwait(false);
            if (result.Compressed)
                await ApplyCompressionBoundaryAsync(result, turn.Token, turnLease).ConfigureAwait(false);
            return result;
        }
        finally { await FinishTurnAsync(turn, turnLease, completion).ConfigureAwait(false); }
    }

    public Task<AgentTurnResult> SubmitPromptAsync(
        string prompt,
        CancellationToken cancellationToken = default)
        => SubmitPromptAsync(
            prompt,
            Array.Empty<ImageAttachmentReference>(),
            platformMessageId: null,
            cancellationToken);

    public Task<AgentTurnResult> SubmitPromptAsync(
        string prompt,
        string? platformMessageId,
        CancellationToken cancellationToken = default)
        => SubmitPromptAsync(
            prompt,
            Array.Empty<ImageAttachmentReference>(),
            platformMessageId,
            cancellationToken);

    public Task<AgentTurnResult> SubmitPromptAsync(
        string prompt,
        IReadOnlyList<ImageAttachmentReference> imageAttachments,
        CancellationToken cancellationToken = default)
        => SubmitPromptAsync(prompt, imageAttachments, platformMessageId: null, cancellationToken);

    private async Task<AgentTurnResult> SubmitPromptAsync(
        string prompt,
        IReadOnlyList<ImageAttachmentReference> imageAttachments,
        string? platformMessageId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        ArgumentNullException.ThrowIfNull(imageAttachments);
        CancellationTokenSource turn;
        AgentTurnLease turnLease;
        TaskCompletionSource completion;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_state == AgentEngineState.Disposed, this);
            if (_state != AgentEngineState.Idle)
            {
                throw new InvalidOperationException("This session already has an active turn.");
            }

            (turn, turnLease, completion) = BeginTurnLocked(cancellationToken);
        }

        try
        {
            await _activity.TouchAsync(
                    "turn started",
                    SessionActivityProvenance.Unknown,
                    turn.Token)
                .ConfigureAwait(false);
            await PublishActivitySnapshotAsync(turn.Token).ConfigureAwait(false);
            var processedPrompt = await _promptPreprocessor.ProcessAsync(
                prompt,
                turnLease.SessionId,
                turn.Token).ConfigureAwait(false);
            return await RunTurnAsync(
                prompt,
                processedPrompt,
                imageAttachments,
                platformMessageId,
                internalSource: null,
                internalObservation: null,
                turnLease,
                turn.Token).ConfigureAwait(false);
        }
        finally
        {
            await FinishTurnAsync(turn, turnLease, completion).ConfigureAwait(false);
        }
    }

    private (CancellationTokenSource Cancellation, AgentTurnLease Lease, TaskCompletionSource Completion)
        BeginTurnLocked(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var lease = _turnFences.Claim(_sessionId);
        CancellationTokenSource turn;
        try
        {
            turn = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token, lease.SupersededToken);
        }
        catch
        {
            _turnFences.Complete(lease);
            throw;
        }
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _state = AgentEngineState.Running;
        _interruptRequested = false;
        _interruptMessage = null;
        _activeTurn = turn;
        _activeTurnLease = lease;
        _activeTurnCompletion = completion;
        return (turn, lease, completion);
    }

    private async Task FinishTurnAsync(CancellationTokenSource turn, AgentTurnLease lease, TaskCompletionSource completion)
    {
        try
        {
            await _activity.ClearLabelsAsync(_lifetime.Token).ConfigureAwait(false);
            await PublishActivitySnapshotAsync(_lifetime.Token).ConfigureAwait(false);
        }
        catch
        {
        }
        finally
        {
            try { _turnFences.Complete(lease); }
            finally
            {
                lock (_gate)
                {
                    if (_state != AgentEngineState.Disposed) _state = AgentEngineState.Idle;
                    _activeTurn = null;
                    _activeTurnLease = null;
                    _activeTurnCompletion = null;
                    _interruptRequested = false;
                    _interruptMessage = null;
                }
                turn.Dispose();
                completion.TrySetResult();
            }
            ScheduleIdleWorkDrain();
        }
    }

    public bool Interrupt(string? message = null)
    {
        CancellationTokenSource? turn;
        lock (_gate)
        {
            if (_state != AgentEngineState.Running || _activeTurn is null)
            {
                return false;
            }

            _interruptRequested = true;
            _interruptMessage = message;
            _pendingSteer = null;
            _state = AgentEngineState.Interrupting;
            turn = _activeTurn;
        }

        _childController?.InterruptAll(SessionId, message ?? "Parent interrupted.");
        try { turn.Cancel(); }
        catch (ObjectDisposedException) { }
        return true;
    }

    public bool Steer(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        lock (_gate)
        {
            if (_state is not (AgentEngineState.Running or AgentEngineState.Interrupting))
            {
                return false;
            }

            var cleaned = text.Trim();
            _lightweightChatTurn = false;
            _pendingSteer = string.IsNullOrEmpty(_pendingSteer)
                ? cleaned
                : _pendingSteer + "\n" + cleaned;
            return true;
        }
    }

    internal string? CloseSteeringAndDrain()
    {
        lock (_gate)
        {
            var pending = _pendingSteer;
            _pendingSteer = null;
            return string.IsNullOrWhiteSpace(pending) ? null : pending;
        }
    }

    public async ValueTask DisposeAsync()
    {
        CancellationTokenSource? active;
        AgentTurnLease? activeLease;
        Task? activeCompletion;
        IAgentIdleTurnSource? idleTurnSource;
        lock (_gate)
        {
            if (_state == AgentEngineState.Disposed)
            {
                return;
            }

            _state = AgentEngineState.Disposed;
            active = _activeTurn;
            _activeTurn = null;
            activeLease = _activeTurnLease;
            _activeTurnLease = null;
            activeCompletion = _activeTurnCompletion?.Task;
            idleTurnSource = _idleTurnSource;
            _idleTurnSource = null;
        }

        if (idleTurnSource is not null)
        {
            idleTurnSource.WorkAvailable -= OnIdleWorkAvailable;
        }

        if (activeLease is not null)
        {
            _turnFences.Invalidate(activeLease);
        }

        _childController?.InterruptAll(SessionId, "Parent engine disposed.");
        try { active?.Cancel(); }
        catch (ObjectDisposedException) { }
        _lifetime.Cancel();
        if (activeCompletion is not null) await activeCompletion.ConfigureAwait(false);
        try
        {
            var memoryMessages = await GetMemoryLifecycleMessagesAsync(
                SessionId,
                CancellationToken.None).ConfigureAwait(false);
            await _memorySurface.OnSessionEndAsync(
                SessionId,
                memoryMessages,
                CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
        }
        _lifetime.Dispose();
        try
        {
            if (_memorySurface is IAsyncDisposable disposableMemory)
                await disposableMemory.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            try
            {
                if (_ownedCapabilityScope is not null) await _ownedCapabilityScope.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                if (_ownsExecutionBroker) await _executionBroker.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private void OnIdleWorkAvailable() => ScheduleIdleWorkDrain();

    private void ScheduleIdleWorkDrain()
    {
        IAgentIdleTurnSource? source;
        lock (_gate)
        {
            source = _state == AgentEngineState.Idle ? _idleTurnSource : null;
        }

        if (source is null || !source.HasPending
            || Interlocked.CompareExchange(ref _idleDrainScheduled, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(DrainIdleWorkAsync);
    }

    private async Task DrainIdleWorkAsync()
    {
        try
        {
            while (!_lifetime.IsCancellationRequested)
            {
                IAgentIdleTurnSource? source;
                lock (_gate)
                {
                    source = _idleTurnSource;
                    if (_state != AgentEngineState.Idle)
                    {
                        return;
                    }
                }

                if (source is null || !source.TryDequeue(out var item) || item is null)
                {
                    return;
                }

                if (!await TryRunIdleTurnAsync(item).ConfigureAwait(false))
                {
                    source.Requeue(item);
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        finally
        {
            Interlocked.Exchange(ref _idleDrainScheduled, 0);
            ScheduleIdleWorkDrain();
        }
    }

    private async Task<bool> TryRunIdleTurnAsync(AgentIdleTurn item)
    {
        if (!await OwnsIdleTurnAsync(item, _lifetime.Token).ConfigureAwait(false))
        {
            return true;
        }

        CancellationTokenSource turn;
        AgentTurnLease turnLease;
        TaskCompletionSource completion;
        lock (_gate)
        {
            if (_state != AgentEngineState.Idle)
            {
                return false;
            }

            try
            {
                (turn, turnLease, completion) = BeginTurnLocked(_lifetime.Token);
            }
            catch (InvalidOperationException)
            {
                return false;
            }

        }

        try
        {
            await PublishTurnEventAsync(
                turnLease,
                AgentEventType.BackgroundComplete,
                (JsonObject)EventDisplayRedactor.Node(item.EventPayload)!,
                turn.Token).ConfigureAwait(false);
            await RunTurnAsync(
                item.Prompt,
                item.Prompt,
                Array.Empty<ImageAttachmentReference>(),
                platformMessageId: null,
                internalSource: item.IsInternal
                    ? string.IsNullOrWhiteSpace(item.Source) ? "background" : item.Source
                    : null,
                internalObservation: item.ToolObservation,
                turnLease,
                turn.Token).ConfigureAwait(false);
            return true;
        }
        finally
        {
            await FinishTurnAsync(turn, turnLease, completion).ConfigureAwait(false);
        }
    }

    private async Task<bool> OwnsIdleTurnAsync(
        AgentIdleTurn item,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(item.OwnerSessionId))
        {
            return false;
        }

        var ownerSessionId = item.OwnerSessionId.Trim();
        var currentSessionId = SessionId;
        try
        {
            var current = await _sessionDb.GetSessionAsync(currentSessionId, cancellationToken)
                .ConfigureAwait(false);
            if (current is null || current.Archived != 0)
            {
                return false;
            }

            if (string.Equals(ownerSessionId, currentSessionId, StringComparison.Ordinal))
            {
                return true;
            }

            var lineage = await _sessionDb.GetCompressionLineageAsync(
                currentSessionId,
                cancellationToken).ConfigureAwait(false);
            return lineage.Contains(ownerSessionId, StringComparer.Ordinal);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    private async Task<AgentTurnResult> RunTurnAsync(
        string visiblePrompt,
        string apiPrompt,
        IReadOnlyList<ImageAttachmentReference> imageAttachments,
        string? platformMessageId,
        string? internalSource,
        AgentIdleToolObservation? internalObservation,
        AgentTurnLease turnLease,
        CancellationToken cancellationToken)
    {
        var messageId = Guid.NewGuid().ToString("N");
        var replayClockUtcTicks = DateTimeOffset.UtcNow.UtcTicks;
        var replayRandomSeed = BitConverter.ToInt32(RandomNumberGenerator.GetBytes(sizeof(int)));
        var replayStopwatch = Stopwatch.StartNew();
        ReplayCaptureHandle? replayHandle = null;
        long? replayAssistantMessageId = null;
        var replayPromptManifestHash = ReplayPrivacy.Hash("prompt-manifest-unavailable");
        var replayToolCatalogHash = ReplayPrivacy.Hash("tool-catalog-unavailable");
        var replayPolicyHash = ResolveReplayPolicyHash();
        var replayRisk = ReplayRiskBand.Low;
        using var turnSpan = _telemetry?.StartSpan(
            StandardEventKind.Turn,
            "agent.turn",
            turnLease.SessionId,
            new Dictionary<string, object?>
            {
                ["turn.id"] = messageId,
                ["source"] = _options.Source,
                ["provider.name"] = ActiveProvider,
                ["provider.model"] = ActiveModel,
            });
        _telemetry?.RecordEvent(
            StandardEventKind.Session,
            "agent.session",
            "active",
            sessionId: turnLease.SessionId,
            attributes: new Dictionary<string, object?> { ["source"] = _options.Source });
        var responseText = new StringBuilder();
        var reasoningText = new StringBuilder();
        var usage = new MutableUsage();
        var iterations = 0;
        ClassifiedAgentError? terminalError = null;

        async Task<AgentTurnResult> FinalizeProviderResponseAsync(
            ProviderTurn providerResponse,
            string activeSystemPrompt,
            int completedIterations)
        {
            providerResponse = await ContinueIncompleteResponseAsync(
                turnLease,
                providerResponse,
                activeSystemPrompt,
                messageId,
                usage,
                replayHandle,
                cancellationToken).ConfigureAwait(false);

            if (IsInterruptedProviderTurn(providerResponse))
            {
                responseText.Append(providerResponse.Text);
                reasoningText.Append(providerResponse.Reasoning);
                return await CompleteInterruptedTurnAsync().ConfigureAwait(false);
            }

            responseText.Append(providerResponse.Text);
            reasoningText.Append(providerResponse.Reasoning);
            ThrowIfTurnUnavailable(turnLease, cancellationToken);
            replayAssistantMessageId = await _sessionDb.AppendMessageWithTranscriptEventAsync(
                new MessageDraft
                {
                    SessionId = turnLease.SessionId,
                    Role = "assistant",
                    Content = providerResponse.Text,
                    FinishReason = providerResponse.FinishReason,
                    Reasoning = EmptyToNull(providerResponse.Reasoning),
                    ReasoningContent = providerResponse.HasNativeReasoning
                        ? providerResponse.NativeReasoning
                        : null,
                    ReasoningDetails = ThinkMarkupParser.SerializeDetails(
                        providerResponse.NativeReasoning,
                        providerResponse.ThinkSegments),
                    CodexReasoningItems = SerializeProviderStateItems(
                        providerResponse.ProviderStateItems),
                },
                rowId => new SemanticTranscriptEventDraft
                {
                    SessionId = turnLease.SessionId,
                    EventKey = SemanticTranscriptEventKey.Create(
                        SemanticTranscriptEventKind.AssistantMessageCommitted,
                        messageId),
                    Kind = SemanticTranscriptEventKind.AssistantMessageCommitted,
                    TurnId = messageId,
                    MessageRowId = rowId,
                    Payload = new JsonObject
                    {
                        ["finish_reason"] = providerResponse.FinishReason,
                        ["content_hash"] = ReplayPrivacy.Hash(providerResponse.Text),
                        ["has_reasoning"] = !string.IsNullOrEmpty(providerResponse.Reasoning),
                    },
                },
                cancellationToken).ConfigureAwait(false);

            var completed = !IsLengthLimited(providerResponse.FinishReason)
                && !RequiresVisibleAnswerRecovery(providerResponse);
            var result = new AgentTurnResult(
                turnLease.SessionId,
                providerResponse.Text,
                EmptyToNull(providerResponse.Reasoning),
                providerResponse.FinishReason,
                ReportIterationCount(completedIterations),
                Completed: completed,
                Interrupted: false,
                usage.ToSummary(),
                PendingSteer: DrainSteer());
            try
            {
                await PublishCompleteAsync(turnLease, messageId, result, replayAssistantMessageId, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _telemetry?.RecordEvent(StandardEventKind.Turn, "agent.turn.presentation", "failed",
                    sessionId: turnLease.SessionId, attributes: new Dictionary<string, object?>
                    { ["failure_type"] = exception.GetType().Name });
            }
            if (completed && internalSource is null && turnLease.IsCurrent && !cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await _memorySurface.OnTurnCompletedAsync(turnLease.SessionId, visiblePrompt,
                        providerResponse.Text, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    _telemetry?.RecordEvent(StandardEventKind.Turn, "agent.memory.turn_complete", "failed",
                        sessionId: turnLease.SessionId, attributes: new Dictionary<string, object?>
                        { ["failure_type"] = exception.GetType().Name });
                }
            }

            turnSpan?.SetOutcome(completed ? "ok" : "incomplete");
            await CompleteReplayCaptureAsync(
                    replayHandle,
                    replayAssistantMessageId,
                    providerResponse.Text,
                    usage.ToSummary(),
                    replayStopwatch,
                    completed,
                    completed ? "completed" : "incomplete",
                    replayRisk)
                .ConfigureAwait(false);
            return result;
        }

        async Task<AgentTurnResult> CompleteInterruptedTurnAsync()
        {
            turnSpan?.SetOutcome("interrupted");
            var partialResponse = EmptyToNull(responseText.ToString());
            var partialReasoning = EmptyToNull(reasoningText.ToString());
            if (replayAssistantMessageId is null
                && (partialResponse is not null || partialReasoning is not null))
            {
                replayAssistantMessageId = await _sessionDb.AppendMessageWithTranscriptEventAsync(
                    new MessageDraft
                    {
                        SessionId = turnLease.SessionId,
                        Role = "assistant",
                        Content = partialResponse,
                        FinishReason = "interrupted",
                        Reasoning = partialReasoning,
                    },
                    rowId => new SemanticTranscriptEventDraft
                    {
                        SessionId = turnLease.SessionId,
                        EventKey = SemanticTranscriptEventKey.Create(
                            SemanticTranscriptEventKind.TurnStopped,
                            messageId),
                        Kind = SemanticTranscriptEventKind.TurnStopped,
                        TurnId = messageId,
                        MessageRowId = rowId,
                        Payload = new JsonObject
                        {
                            ["finish_reason"] = "interrupted",
                            ["content_hash"] = ReplayPrivacy.Hash(partialResponse ?? string.Empty),
                            ["has_reasoning"] = partialReasoning is not null,
                        },
                    },
                    turnLease.SupersededToken).ConfigureAwait(false);
            }
            var interrupted = new AgentTurnResult(
                turnLease.SessionId,
                partialResponse,
                partialReasoning,
                "interrupted",
                ReportIterationCount(iterations),
                Completed: false,
                Interrupted: true,
                usage.ToSummary());
            try
            {
                await PublishCompleteAsync(
                        turnLease,
                        messageId,
                        interrupted,
                        replayAssistantMessageId,
                        turnLease.SupersededToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!turnLease.IsCurrent)
            {
                await CompleteReplayCaptureAsync(
                        replayHandle,
                        replayAssistantMessageId,
                        responseText.ToString(),
                        usage.ToSummary(),
                        replayStopwatch,
                        success: false,
                        "superseded",
                        replayRisk)
                    .ConfigureAwait(false);
                return CreateSupersededResult(turnLease, iterations, usage);
            }

            await CompleteReplayCaptureAsync(
                    replayHandle,
                    replayAssistantMessageId,
                    responseText.ToString(),
                    usage.ToSummary(),
                    replayStopwatch,
                    success: false,
                    "interrupted",
                    replayRisk)
                .ConfigureAwait(false);
            return interrupted;
        }

        try
        {
            ThrowIfTurnUnavailable(turnLease, cancellationToken);
            _lightweightChatTurn = internalSource is null && imageAttachments.Count == 0
                && _options.InteractionProfile?.Invoke()?.IsLightweightChatTurn(visiblePrompt) == true;
            if (internalSource is null)
            {
                await _memorySurface.PrepareTurnAsync(
                    turnLease.SessionId,
                    visiblePrompt,
                    cancellationToken).ConfigureAwait(false);
                ThrowIfTurnUnavailable(turnLease, cancellationToken);
            }

            if (_tools is IAdaptiveToolSchemaDispatcher adaptiveSchemas)
            {
                adaptiveSchemas.ConfigureSchemaBudget(new ToolSchemaBudgetContext(
                    visiblePrompt,
                    ActiveModel,
                    _contextEngine.ContextLength));
            }

            var promptState = await ComposeSystemPromptAsync(cancellationToken, turnLease)
                .ConfigureAwait(false);
            var systemPrompt = promptState.Rendered;
            replayPromptManifestHash = ResolveReplayPromptManifestHash(
                turnLease.SessionId,
                systemPrompt);
            replayToolCatalogHash = ResolveReplayToolCatalogHash();

            ThrowIfTurnUnavailable(turnLease, cancellationToken);
            await _sessionDb.CreateSessionAsync(
                new SessionCreate
                {
                    Id = turnLease.SessionId,
                    Source = _options.Source,
                    Model = ActiveModel,
                    SystemPrompt = systemPrompt,
                    Cwd = _options.WorkingDirectory,
                    ProfileName = _options.ProfileName,
                },
                cancellationToken).ConfigureAwait(false);
            ThrowIfTurnUnavailable(turnLease, cancellationToken);
            var recoveredToolEffects = await _sessionDb.RecoverUnfinishedToolEffectsAsync(
                turnLease.SessionId,
                cancellationToken).ConfigureAwait(false);
            foreach (var recoveredEffect in recoveredToolEffects)
            {
                await PublishTurnEventAsync(
                        turnLease,
                        AgentEventType.ToolComplete,
                        (JsonObject)recoveredEffect.EventPayload.DeepClone(),
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            ThrowIfTurnUnavailable(turnLease, cancellationToken);
            long replayAnchorMessageId;
            if (internalObservation is null)
            {
                replayAnchorMessageId = await _sessionDb.AppendMessageWithTranscriptEventAsync(
                    new MessageDraft
                    {
                        SessionId = turnLease.SessionId,
                        Role = "user",
                        Content = internalSource is null ? visiblePrompt : null,
                        ApiContent = internalSource is not null
                            ? apiPrompt
                            : string.Equals(visiblePrompt, apiPrompt, StringComparison.Ordinal)
                            ? null
                            : apiPrompt,
                        EffectDisposition = internalSource is null
                            ? null
                            : InternalMessageMetadata.Create(internalSource),
                        CodexMessageItems = imageAttachments.Count == 0
                            ? null
                            : MultimodalMessageCodec.SerializeReferences(imageAttachments),
                        PlatformMessageId = platformMessageId,
                    },
                    rowId => new SemanticTranscriptEventDraft
                    {
                        SessionId = turnLease.SessionId,
                        EventKey = SemanticTranscriptEventKey.Create(
                            SemanticTranscriptEventKind.UserMessageCommitted,
                            messageId),
                        Kind = SemanticTranscriptEventKind.UserMessageCommitted,
                        TurnId = messageId,
                        MessageRowId = rowId,
                        Payload = new JsonObject
                        {
                            ["content_hash"] = ReplayPrivacy.Hash(apiPrompt),
                            ["internal"] = internalSource is not null,
                            ["source"] = internalSource,
                        },
                    },
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var observationSource = string.IsNullOrWhiteSpace(internalSource)
                    ? "background"
                    : internalSource;
                var serializedCall = new JsonArray
                {
                    new JsonObject
                    {
                        ["id"] = internalObservation.ToolCallId,
                        ["type"] = "function",
                        ["function"] = new JsonObject
                        {
                            ["name"] = internalObservation.ToolName,
                            ["arguments"] = internalObservation.Arguments.ToJsonString(),
                        },
                    },
                };
                var resultContent = internalObservation.Result.ToJsonString();
                var observationRows = await _sessionDb.AppendMessagesWithTranscriptEventsAsync(
                    [
                        new MessageDraft
                        {
                            SessionId = turnLease.SessionId,
                            Role = "assistant",
                            ToolCalls = serializedCall.ToJsonString(),
                            EffectDisposition = InternalMessageMetadata.Create(observationSource),
                        },
                        new MessageDraft
                        {
                            SessionId = turnLease.SessionId,
                            Role = "tool",
                            Content = resultContent,
                            ToolCallId = internalObservation.ToolCallId,
                            ToolName = internalObservation.ToolName,
                            EffectDisposition = InternalMessageMetadata.Create(observationSource),
                        },
                    ],
                    rowIds =>
                    [
                        new SemanticTranscriptEventDraft
                        {
                            SessionId = turnLease.SessionId,
                            EventKey = SemanticTranscriptEventKey.Create(
                                SemanticTranscriptEventKind.AssistantToolCallsCommitted,
                                messageId + ":" + internalObservation.ToolCallId),
                            Kind = SemanticTranscriptEventKind.AssistantToolCallsCommitted,
                            TurnId = messageId,
                            ToolCallId = internalObservation.ToolCallId,
                            MessageRowId = rowIds[0],
                            Payload = new JsonObject
                            {
                                ["tool_call_count"] = 1,
                                ["internal"] = true,
                                ["source"] = observationSource,
                            },
                        },
                        new SemanticTranscriptEventDraft
                        {
                            SessionId = turnLease.SessionId,
                            EventKey = SemanticTranscriptEventKey.Create(
                                SemanticTranscriptEventKind.ToolResultCommitted,
                                messageId + ":" + internalObservation.ToolCallId),
                            Kind = SemanticTranscriptEventKind.ToolResultCommitted,
                            TurnId = messageId,
                            ToolCallId = internalObservation.ToolCallId,
                            MessageRowId = rowIds[1],
                            ParentMessageRowId = rowIds[0],
                            Payload = new JsonObject
                            {
                                ["name"] = internalObservation.ToolName,
                                ["is_error"] = false,
                                ["outcome"] = "structured_observation",
                                ["content_hash"] = ReplayPrivacy.Hash(resultContent),
                                ["internal"] = true,
                                ["source"] = observationSource,
                            },
                        },
                    ],
                    cancellationToken).ConfigureAwait(false);
                replayAnchorMessageId = observationRows[^1];
            }
            replayHandle = await _sessionDb.BeginReplayTurnAsync(
                    new ReplayTurnCapture
                    {
                        SessionId = turnLease.SessionId,
                        TurnIdHash = ReplayPrivacy.Hash(messageId),
                        UserMessageId = replayAnchorMessageId,
                        ClockUtcTicks = replayClockUtcTicks,
                        RandomSeed = replayRandomSeed,
                        Provider = ActiveProvider,
                        Model = ActiveModel,
                        ProviderApiMode = ResolveReplayProviderApiMode(),
                        PromptManifestHash = replayPromptManifestHash,
                        ToolCatalogHash = replayToolCatalogHash,
                        PolicyHash = replayPolicyHash,
                        IsUserCorrection = internalObservation is null
                                           && internalSource is null
                                           && ReplayPrivacy.LooksLikeUserCorrection(visiblePrompt),
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            RecordReplayTelemetry(turnLease.SessionId, "capture", "started", replayHandle.TurnOrdinal);
            await PublishTurnEventAsync(
                    turnLease,
                    AgentEventType.ReplayCapture,
                    new JsonObject
                    {
                        ["case_id"] = ReplayPrivacy.Hash(replayHandle.CaseId)[..16],
                        ["turn"] = replayHandle.TurnOrdinal,
                        ["recorded_adapters_only"] = true,
                    },
                    cancellationToken)
                .ConfigureAwait(false);

            await PublishTurnEventAsync(
                turnLease,
                AgentEventType.MessageStart,
                new JsonObject
                {
                    ["message_id"] = messageId,
                    ["role"] = "assistant",
                },
                cancellationToken).ConfigureAwait(false);

            IReadOnlyList<ModelMessage>? droppedToolCallScaffolding = null;
            var droppedToolCallRecoveryAttempts = 0;
            var toolLoopGuard = new ToolLoopGuard();
            for (iterations = 1;
                 _options.MaxIterations == 0 || iterations <= _options.MaxIterations;
                 iterations++)
            {
                ThrowIfTurnUnavailable(turnLease, cancellationToken);
                systemPrompt = await CompressForPressureAsync(
                    turnLease,
                    systemPrompt,
                    cancellationToken).ConfigureAwait(false);
                var requestMessages = await BuildRequestMessagesAsync(
                    systemPrompt,
                    cancellationToken,
                    turnLease).ConfigureAwait(false);
                if (droppedToolCallScaffolding is { Count: > 0 })
                {
                    requestMessages = AppendEphemeralMessages(
                        requestMessages,
                        droppedToolCallScaffolding);
                }
                var providerResponse = await ExecuteProviderWithRetryAsync(
                        turnLease,
                        requestMessages,
                        messageId,
                        cancellationToken,
                        systemPromptChanged: value => systemPrompt = value,
                        contextRecovery: async recoveryToken =>
                        {
                            var recovered = await RecoverContextOverflowAsync(
                                turnLease,
                                systemPrompt,
                                focusTopic: null,
                                recoveryToken).ConfigureAwait(false);
                            if (recovered is null)
                            {
                                return null;
                            }

                            systemPrompt = recovered.SystemPrompt;
                            return recovered.Messages;
                        },
                        replayHandle: replayHandle).ConfigureAwait(false);
                if (IsInterruptedProviderTurn(providerResponse))
                {
                    responseText.Append(providerResponse.Text);
                    reasoningText.Append(providerResponse.Reasoning);
                    return await CompleteInterruptedTurnAsync().ConfigureAwait(false);
                }

                var recoverTrailingIntent = ShouldRecoverTrailingContinueIntent(providerResponse);
                await RecordProviderUsageAsync(
                    turnLease,
                    providerResponse,
                    usage,
                    systemPrompt,
                    captureContextUsageAnchor:
                        droppedToolCallScaffolding is null
                        && !IsDroppedToolCallResponse(providerResponse)
                        && !ContainsLeakedToolCallMarkup(providerResponse)
                        && !recoverTrailingIntent
                        && (providerResponse.ToolCalls.Count > 0
                            || (!IsLengthLimited(providerResponse.FinishReason)
                                && !RequiresVisibleAnswerRecovery(providerResponse))),
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                if (recoverTrailingIntent)
                {
                    var recovery = await RecoverTrailingContinueIntentAsync(
                            turnLease,
                            providerResponse,
                            systemPrompt,
                            messageId,
                            usage,
                            replayHandle,
                            cancellationToken)
                        .ConfigureAwait(false);
                    providerResponse = recovery.Response;
                    systemPrompt = recovery.SystemPrompt;
                }

                if (providerResponse.ToolCalls.Count > 0)
                {
                    droppedToolCallScaffolding = null;
                    droppedToolCallRecoveryAttempts = 0;
                    var assistantToolCallMessageId = await PersistAssistantToolCallAsync(
                        turnLease,
                        providerResponse,
                        messageId,
                        cancellationToken).ConfigureAwait(false);
                    replayRisk = MaxReplayRisk(
                        replayRisk,
                        await ExecuteToolsAsync(
                                turnLease,
                                providerResponse.ToolCalls,
                                iterations,
                                messageId,
                                assistantToolCallMessageId,
                                replayHandle,
                                toolLoopGuard,
                                cancellationToken)
                            .ConfigureAwait(false));
                    responseText.Clear();
                    reasoningText.Clear();
                    continue;
                }

                if (IsDroppedToolCallResponse(providerResponse)
                    || ContainsLeakedToolCallMarkup(providerResponse))
                {
                    if (droppedToolCallRecoveryAttempts
                        >= MaxDroppedToolCallRecoveryAttempts)
                    {
                        var protocolException = new ModelProviderException(
                            ModelProviderErrorKind.ProtocolError,
                            "The provider repeatedly signaled a tool call without supplying one.");
                        var protocolError = AgentErrorClassifier.Classify(protocolException, ActiveModel);
                        await PublishErrorAsync(
                                turnLease,
                                protocolError,
                                droppedToolCallRecoveryAttempts,
                                willRetry: false,
                                cancellationToken)
                            .ConfigureAwait(false);
                        throw new TerminalAgentException(protocolError);
                    }

                    droppedToolCallRecoveryAttempts++;
                    var recoveryPair =
                        BuildDroppedToolCallRecoveryScaffolding(providerResponse);
                    droppedToolCallScaffolding = droppedToolCallScaffolding is null
                        ? recoveryPair
                        : AppendEphemeralMessages(
                            droppedToolCallScaffolding,
                            recoveryPair);
                    await PublishContinuationStatusAsync(
                            turnLease,
                            "recovering_tool_call",
                            "The model signaled a tool call but sent none; requesting the call again "
                            + $"({droppedToolCallRecoveryAttempts}/"
                            + $"{MaxDroppedToolCallRecoveryAttempts}).",
                            completed: false,
                            cancellationToken)
                        .ConfigureAwait(false);
                    responseText.Clear();
                    reasoningText.Clear();
                    continue;
                }

                droppedToolCallScaffolding = null;
                droppedToolCallRecoveryAttempts = 0;
                return await FinalizeProviderResponseAsync(
                        providerResponse,
                        systemPrompt,
                        iterations)
                    .ConfigureAwait(false);
            }

            if (_options.MaxIterations == 0)
            {
                throw new InvalidOperationException("An unbounded agent turn exited unexpectedly.");
            }

            systemPrompt = await CompressForPressureAsync(
                    turnLease,
                    systemPrompt,
                    cancellationToken)
                .ConfigureAwait(false);
            var synthesisMessages = (await BuildRequestMessagesAsync(
                    systemPrompt,
                    cancellationToken,
                    turnLease).ConfigureAwait(false))
                .ToList();
            synthesisMessages.Add(ModelMessage.Text("user", IterationBudgetSynthesisPrompt));
            var synthesisResponse = await ExecuteProviderWithRetryAsync(
                    turnLease,
                    synthesisMessages,
                    messageId,
                    cancellationToken,
                    tools: Array.Empty<JsonObject>(),
                    systemPromptChanged: value => systemPrompt = value,
                    contextRecovery: async recoveryToken =>
                    {
                        var recovered = await RecoverContextOverflowAsync(
                            turnLease,
                            systemPrompt,
                            "synthesize the completed tool results",
                            recoveryToken).ConfigureAwait(false);
                        if (recovered is null)
                        {
                            return null;
                        }

                        systemPrompt = recovered.SystemPrompt;
                        var recoveredMessages = recovered.Messages.ToList();
                        recoveredMessages.Add(ModelMessage.Text("user", IterationBudgetSynthesisPrompt));
                        return recoveredMessages;
                    },
                    replayHandle: replayHandle).ConfigureAwait(false);
            if (IsInterruptedProviderTurn(synthesisResponse))
            {
                responseText.Append(synthesisResponse.Text);
                reasoningText.Append(synthesisResponse.Reasoning);
                return await CompleteInterruptedTurnAsync().ConfigureAwait(false);
            }

            await RecordProviderUsageAsync(
                turnLease,
                synthesisResponse,
                usage,
                systemPrompt,
                captureContextUsageAnchor: false,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (synthesisResponse.ToolCalls.Count > 0)
            {
                synthesisResponse = synthesisResponse with
                {
                    ToolCalls = Array.Empty<AssembledToolCall>(),
                    FinishReason = "length",
                };
            }

            return await FinalizeProviderResponseAsync(
                    synthesisResponse,
                    systemPrompt,
                    _options.MaxIterations)
                .ConfigureAwait(false);
        }
        catch (TerminalAgentException exception)
        {
            terminalError = exception.Error;
            turnSpan?.SetOutcome("error");
        }
        catch (OperationCanceledException) when (!turnLease.IsCurrent)
        {
            turnSpan?.SetOutcome("superseded");
            await CompleteReplayCaptureAsync(
                    replayHandle,
                    replayAssistantMessageId,
                    responseText.ToString(),
                    usage.ToSummary(),
                    replayStopwatch,
                    success: false,
                    "superseded",
                    replayRisk)
                .ConfigureAwait(false);
            return CreateSupersededResult(turnLease, iterations, usage);
        }
        catch (OperationCanceledException) when (
            WasInterrupted() || cancellationToken.IsCancellationRequested)
        {
            return await CompleteInterruptedTurnAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            turnSpan?.Fail(exception);
            await CompleteReplayCaptureAsync(
                    replayHandle,
                    replayAssistantMessageId,
                    responseText.ToString(),
                    usage.ToSummary(),
                    replayStopwatch,
                    success: false,
                    "exception",
                    replayRisk)
                .ConfigureAwait(false);
            throw;
        }

        if (!turnLease.IsCurrent)
        {
            turnSpan?.SetOutcome("superseded");
            await CompleteReplayCaptureAsync(
                    replayHandle,
                    replayAssistantMessageId,
                    responseText.ToString(),
                    usage.ToSummary(),
                    replayStopwatch,
                    success: false,
                    "superseded",
                    replayRisk)
                .ConfigureAwait(false);
            return CreateSupersededResult(turnLease, iterations, usage);
        }

        var failed = new AgentTurnResult(
            turnLease.SessionId,
            null,
            null,
            "error",
            ReportIterationCount(iterations),
            Completed: false,
            Interrupted: false,
            usage.ToSummary(),
            PendingSteer: DrainSteer(),
            Error: terminalError);
        try
        {
            await PublishCompleteAsync(
                    turnLease,
                    messageId,
                    failed,
                    messageRowId: null,
                    turnLease.SupersededToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!turnLease.IsCurrent)
        {
            await CompleteReplayCaptureAsync(
                    replayHandle,
                    replayAssistantMessageId,
                    responseText.ToString(),
                    usage.ToSummary(),
                    replayStopwatch,
                    success: false,
                    "superseded",
                    replayRisk)
                .ConfigureAwait(false);
            return CreateSupersededResult(turnLease, iterations, usage);
        }

        turnSpan?.SetOutcome("error");
        await CompleteReplayCaptureAsync(
                replayHandle,
                replayAssistantMessageId,
                responseText.ToString(),
                usage.ToSummary(),
                replayStopwatch,
                success: false,
                "error",
                replayRisk)
            .ConfigureAwait(false);
        return failed;
    }

    private async Task<PromptState> ComposeSystemPromptAsync(
        CancellationToken cancellationToken,
        AgentTurnLease? turnLease = null,
        MemoryTurnSnapshot? memoryOverride = null)
    {
        turnLease?.ThrowIfNotCurrent();
        var sessionId = turnLease?.SessionId ?? SessionId;
        var memory = memoryOverride ?? await _memorySurface.GetContextAsync(
                sessionId,
                cancellationToken)
            .ConfigureAwait(false);
        turnLease?.ThrowIfNotCurrent();
        string? personality;
        string? personalityOverlay;
        lock (_gate)
        {
            personality = _personality;
            personalityOverlay = _personalityOverlay;
        }

        var sessionMetadata = await _sessionDb.GetSessionPromptMetadataAsync(
                sessionId,
                cancellationToken)
            .ConfigureAwait(false);
        var workingDirectory = ResolveSessionWorkingDirectory(
            sessionMetadata?.WorkingDirectory);
        var conversationStartedAt = ResolveConversationStartedAt(
            sessionMetadata?.ConversationStartedAt);
        turnLease?.ThrowIfNotCurrent();

        var toolSchemas = _lightweightChatTurn ? Array.Empty<JsonObject>() : _tools.Schemas;
        var toolCatalog = _lightweightChatTurn ? null : (_tools as IToolCatalogSnapshotProvider)
            ?.GetCatalogSnapshotMetadata();
        var context = new SystemPromptContext(
            sessionId,
            workingDirectory,
            toolSchemas,
            memory,
            personality,
            personalityOverlay,
            ActiveModel,
            ActiveProvider,
            _options.EnabledToolsets,
            ActiveReasoning?.Enabled,
            toolCatalog?.Fingerprint,
            _providerRuntime.Current.ApiMode,
            PromptThreatScanner.PolicyFingerprint,
            conversationStartedAt,
            _options.Source,
            ActiveRoute?.PromptCaching,
            CompactConversation: _options.InteractionProfile?.Invoke()?.Mode == "chat");
        var parts = _systemPromptComposer.ComposeParts(context);
        if (!PromptReflectsMemory(parts, memory))
        {
            _systemPromptComposer.Invalidate(sessionId);
            parts = _systemPromptComposer.ComposeParts(context);
            if (!PromptReflectsMemory(parts, memory))
            {
                throw new InvalidOperationException(
                    "System prompt did not include the current memory snapshot.");
            }
        }

        lock (_gate)
        {
            _systemPromptMemoryFingerprints[sessionId] = MemoryFingerprint(memory);
        }

        if (_options.InteractionProfile?.Invoke() is { } interaction)
        {
            parts = parts with { Volatile = parts.Volatile + "\n\n" + interaction.Instructions };
        }

        return new PromptState(
            parts.Render(),
            parts,
            memory);
    }

    private static bool PromptReflectsMemory(
        SystemPromptParts prompt,
        MemoryTurnSnapshot memory)
    {
        var current = memory.SystemContext?.Trim() ?? string.Empty;
        return current.Length == 0
            || prompt.Volatile.Contains(current, StringComparison.Ordinal);
    }

    private static string MemoryFingerprint(MemoryTurnSnapshot memory)
        => Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(memory.SystemContext ?? string.Empty)));

    private async Task<string> ResolveSessionWorkingDirectoryAsync(
        string sessionId,
        CancellationToken cancellationToken)
    {
        var recorded = await _sessionDb.GetSessionWorkingDirectoryAsync(
            sessionId,
            cancellationToken).ConfigureAwait(false);
        return ResolveSessionWorkingDirectory(recorded);
    }

    private string ResolveSessionWorkingDirectory(string? recorded)
    {
        if (!string.IsNullOrWhiteSpace(recorded))
        {
            try
            {
                var full = Path.GetFullPath(recorded);
                if (Directory.Exists(full))
                {
                    return full;
                }
            }
            catch (Exception exception) when (
                exception is ArgumentException
                    or IOException
                    or NotSupportedException
                    or UnauthorizedAccessException)
            {
            }
        }

        return Path.GetFullPath(_options.WorkingDirectory);
    }

    private static DateTimeOffset? ResolveConversationStartedAt(double? unixSeconds)
    {
        if (unixSeconds is not { } value || !double.IsFinite(value))
        {
            return null;
        }

        try
        {
            return DateTimeOffset.UnixEpoch.AddSeconds(value);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private async Task<string> CompressForPressureAsync(
        AgentTurnLease turnLease,
        string systemPrompt,
        CancellationToken cancellationToken)
    {
        ThrowIfTurnUnavailable(turnLease, cancellationToken);
        var toolSchemas = _lightweightChatTurn ? Array.Empty<JsonObject>() : _tools.Schemas;
        var toolCatalogFingerprint = _lightweightChatTurn ? null : (_tools as IToolCatalogSnapshotProvider)
            ?.GetCatalogSnapshotMetadata()
            .Fingerprint;
        _contextEngine.UpdateToolCatalogEstimate(toolCatalogFingerprint, toolSchemas);

        var currentPrompt = systemPrompt;
        var previousUsed = int.MaxValue;
        while (true)
        {
            ThrowIfTurnUnavailable(turnLease, cancellationToken);
            var sessionId = turnLease.SessionId;
            var messages = await _sessionDb.GetMessagesAsync(
                sessionId,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            ThrowIfTurnUnavailable(turnLease, cancellationToken);
            int? nativeWireEstimate = null;
            var nativeCompaction = ResolveNativeResponsesCompaction(_providerRuntime.Current);
            if (nativeCompaction is not null
                && !await _contextEngine.IsCompressionFailureCooldownActiveAsync(
                        sessionId,
                        cancellationToken)
                    .ConfigureAwait(false))
            {
                var projectedRequest = await BuildRequestMessagesAsync(
                        currentPrompt,
                        cancellationToken,
                        turnLease)
                    .ConfigureAwait(false);
                if (CodexResponsesProvider.BuildNativeCompactionEstimateSurface(
                        projectedRequest,
                        nativeCompaction.ProviderStateIssuer) is { } estimateSurface)
                {
                    var estimated = (long)ContextTokenEstimator.EstimateText(
                                        estimateSurface.Surface.ToJsonString())
                                    + ContextTokenEstimator.EstimateJson(toolSchemas)
                                    + (long)estimateSurface.ImageCount
                                    * ContextTokenEstimator.ImageTokenCost;
                    nativeWireEstimate = (int)Math.Min(int.MaxValue, estimated);
                }
            }

            var shouldCompress = nativeWireEstimate is { } wireEstimate
                ? _contextEngine.ShouldCompressUsingWireEstimate(
                    messages,
                    currentPrompt,
                    toolSchemas,
                    wireEstimate)
                : _contextEngine.ShouldCompress(messages, currentPrompt, toolSchemas);
            if (!shouldCompress)
            {
                var usage = _contextEngine.GetUsage();
                if (!_contextEngine.CompressionEnabled
                    && usage.ContextMax > 0
                    && usage.ContextUsed > usage.ContextMax)
                {
                    var overflow = new ClassifiedAgentError(
                        AgentFailureReason.ContextOverflow,
                        StatusCode: null,
                        Retryable: false,
                        ShouldRotateCredential: false,
                        ShouldFallback: false,
                        ShouldCompress: false,
                        $"Session context (~{usage.ContextUsed:N0} tokens) exceeds this model's "
                        + $"context window (~{usage.ContextMax:N0}) while automatic compression is "
                        + "disabled. Run Compact or enable compression, then retry.");
                    await PublishErrorAsync(
                            turnLease,
                            overflow,
                            attempt: 0,
                            willRetry: false,
                            cancellationToken)
                        .ConfigureAwait(false);
                    throw new TerminalAgentException(overflow);
                }

                if (nativeWireEstimate is null
                    && _contextEngine.ShouldProactivelyPrune(
                        messages,
                        currentPrompt,
                        toolSchemas))
                {
                    var pruned = await _contextEngine.PruneToolResultsAsync(
                            sessionId,
                            cancellationToken)
                        .ConfigureAwait(false);
                    if (pruned.Pruned)
                    {
                        InvalidateRequestMessageCache();
                        _telemetry?.RecordEvent(
                            StandardEventKind.Compression,
                            "context.tool_prune",
                            "pruned",
                            sessionId: sessionId,
                            attributes: new Dictionary<string, object?>
                            {
                                ["tool_results"] = pruned.PrunedToolResults,
                                ["reclaimed_tokens"] = pruned.ReclaimedTokens,
                            });
                    }
                }

                await ThrowIfContextStillOverflowsAsync(turnLease, cancellationToken).ConfigureAwait(false);
                return currentPrompt;
            }

            var result = await CompressWithStatusAsync(
                sessionId,
                currentPrompt,
                focusTopic: null,
                force: false,
                cancellationToken,
                turnLease).ConfigureAwait(false);
            if (!result.Compressed)
            {
                var usage = _contextEngine.GetUsage();
                if (usage.ContextMax > 0 && usage.ContextUsed > usage.ContextMax)
                {
                    result = await CompressWithStatusAsync(
                        turnLease.SessionId,
                        currentPrompt,
                        focusTopic: null,
                        force: true,
                        cancellationToken,
                        turnLease).ConfigureAwait(false);
                }

                if (!result.Compressed)
                {
                    await ThrowIfContextStillOverflowsAsync(turnLease, cancellationToken).ConfigureAwait(false);
                    return currentPrompt;
                }
            }

            currentPrompt = await ApplyCompressionBoundaryAsync(result, cancellationToken, turnLease)
                .ConfigureAwait(false);
            _contextEngine.AllowFollowupCompression();
            var usedAfter = _contextEngine.GetUsage().ContextUsed;
            if (usedAfter >= previousUsed)
            {
                await ThrowIfContextStillOverflowsAsync(turnLease, cancellationToken).ConfigureAwait(false);
                return currentPrompt;
            }

            previousUsed = usedAfter;
        }
    }

    private async Task ThrowIfContextStillOverflowsAsync(
        AgentTurnLease turnLease,
        CancellationToken cancellationToken)
    {
        var usage = _contextEngine.GetUsage();
        if (usage.ContextMax <= 0 || usage.ContextUsed <= usage.ContextMax) return;
        var overflow = new ClassifiedAgentError(
            AgentFailureReason.ContextOverflow,
            StatusCode: null,
            Retryable: false,
            ShouldRotateCredential: false,
            ShouldFallback: false,
            ShouldCompress: false,
            $"Session context (~{usage.ContextUsed:N0} tokens) exceeds this model's "
            + $"context window (~{usage.ContextMax:N0}).");
        await PublishErrorAsync(
                turnLease,
                overflow,
                attempt: 0,
                willRetry: false,
                cancellationToken)
            .ConfigureAwait(false);
        throw new TerminalAgentException(overflow);
    }

    private async Task<RecoveredContext?> RecoverContextOverflowAsync(
        AgentTurnLease turnLease,
        string systemPrompt,
        string? focusTopic,
        CancellationToken cancellationToken)
    {
        var recoveredPrompt = systemPrompt;
        var compressed = false;
        var previousUsed = int.MaxValue;
        while (true)
        {
            var result = await CompressWithStatusAsync(
                turnLease.SessionId,
                recoveredPrompt,
                focusTopic,
                force: true,
                cancellationToken,
                turnLease).ConfigureAwait(false);
            if (!result.Compressed)
            {
                break;
            }

            compressed = true;
            recoveredPrompt = await ApplyCompressionBoundaryAsync(
                    result,
                    cancellationToken,
                    turnLease)
                .ConfigureAwait(false);
            _contextEngine.AllowFollowupCompression();
            var usage = _contextEngine.GetUsage();
            if (usage.ContextUsed >= previousUsed)
            {
                break;
            }

            previousUsed = usage.ContextUsed;
            if (usage.ContextMax <= 0 || usage.ContextUsed <= usage.ContextMax)
            {
                var messages = await _sessionDb.GetMessagesAsync(
                    turnLease.SessionId,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                var toolSchemas = _lightweightChatTurn ? Array.Empty<JsonObject>() : _tools.Schemas;
                if (!_contextEngine.ShouldCompress(messages, recoveredPrompt, toolSchemas)
                    || usage.ContextUsed <= Math.Max(1, usage.ContextMax * 3 / 4))
                {
                    break;
                }
            }
        }

        if (!compressed)
        {
            return null;
        }

        var recoveredMessages = await BuildRequestMessagesAsync(
            recoveredPrompt,
            cancellationToken,
            turnLease).ConfigureAwait(false);
        return new RecoveredContext(recoveredPrompt, recoveredMessages);
    }

    private async Task<ProviderTurn> ContinueIncompleteResponseAsync(
        AgentTurnLease turnLease,
        ProviderTurn initial,
        string systemPrompt,
        string messageId,
        MutableUsage aggregateUsage,
        ReplayCaptureHandle? replayHandle,
        CancellationToken cancellationToken)
    {
        if (!IsLengthLimited(initial.FinishReason)
            && !RequiresVisibleAnswerRecovery(initial)
            || _options.MaxContinuationSegments == 0)
        {
            return initial;
        }

        var current = initial;
        var combinedText = initial.Text;
        var combinedReasoning = initial.Reasoning;
        var combinedNativeReasoning = initial.NativeReasoning;
        var combinedProviderStateItems = initial.ProviderStateItems.ToList();
        var hasNativeReasoning = initial.HasNativeReasoning;
        var hasCommentary = initial.HasCommentary;
        var combinedThinkSegments = initial.ThinkSegments.ToList();
        var activeSystemPrompt = systemPrompt;
        var completedSegments = 0;
        var consecutiveInvisibleSegments = 0;
        var stoppedForInvisibleResponse = false;

        while ((IsLengthLimited(current.FinishReason)
                || RequiresVisibleAnswerRecovery(current))
               && completedSegments < _options.MaxContinuationSegments)
        {
            ThrowIfTurnUnavailable(turnLease, cancellationToken);
            completedSegments++;
            await PublishContinuationStatusAsync(
                turnLease,
                "continuing",
                $"Continuing the answer ({completedSegments}/{_options.MaxContinuationSegments})...",
                completed: false,
                cancellationToken).ConfigureAwait(false);

            activeSystemPrompt = await CompressForContinuationPressureAsync(
                turnLease,
                activeSystemPrompt,
                current,
                cancellationToken).ConfigureAwait(false);
            var continuationInstruction = AgentResponseContinuation.Build(
                combinedText,
                AgentResponseContinuation.SupportsNoThinkDirective(ActiveModel));
            var continuationMessages = (await BuildRequestMessagesAsync(
                    activeSystemPrompt,
                    cancellationToken,
                    turnLease).ConfigureAwait(false))
                .ToList();
            AppendImmediateProviderState(
                continuationMessages,
                combinedProviderStateItems);
            continuationMessages.Add(ModelMessage.Text(
                "user",
                continuationInstruction));

            var next = await ExecuteProviderWithRetryAsync(
                turnLease,
                continuationMessages,
                messageId,
                cancellationToken,
                tools: Array.Empty<JsonObject>(),
                publishTextDeltas: false,
                systemPromptChanged: value => activeSystemPrompt = value,
                contextRecovery: async recoveryToken =>
                {
                    var recovered = await RecoverContextOverflowAsync(
                        turnLease,
                        activeSystemPrompt,
                        "continue the current answer",
                        recoveryToken).ConfigureAwait(false);
                    if (recovered is null)
                    {
                        return null;
                    }

                    activeSystemPrompt = recovered.SystemPrompt;
                    var recoveredMessages = recovered.Messages.ToList();
                    AppendImmediateProviderState(
                        recoveredMessages,
                        combinedProviderStateItems);
                    recoveredMessages.Add(ModelMessage.Text("user", continuationInstruction));
                    return recoveredMessages;
                },
                replayHandle: replayHandle,
                bypassResponseCache: IsInvisibleProviderResponse(current)).ConfigureAwait(false);
            if (IsInterruptedProviderTurn(next))
            {
                var interruptedText = AgentResponseContinuation.VisibleText(next.Text);
                MergeContinuationProviderStateItems(
                    combinedProviderStateItems,
                    next.ProviderStateItems);
                var interruptedStateItems = combinedProviderStateItems.ToArray();
                var interruptedThinkSegments = combinedThinkSegments
                    .Concat(next.ThinkSegments)
                    .ToArray();
                return next with
                {
                    Text = AgentResponseContinuation.Merge(combinedText, interruptedText),
                    Reasoning = JoinSegments(combinedReasoning, next.Reasoning),
                    NativeReasoning = combinedNativeReasoning + next.NativeReasoning,
                    ProviderStateItems = interruptedStateItems,
                    HasNativeReasoning = hasNativeReasoning || next.HasNativeReasoning,
                    HasCommentary = hasCommentary || next.HasCommentary,
                    ThinkSegments = interruptedThinkSegments,
                };
            }

            await RecordProviderUsageAsync(
                turnLease,
                next,
                aggregateUsage,
                systemPrompt,
                captureContextUsageAnchor: false,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            var rawNextText = next.Text;
            var visibleNextText = AgentResponseContinuation.VisibleText(rawNextText);
            if (visibleNextText.Length == 0
                && (next.ThinkSegments.Count > 0 || next.Reasoning.Length > 0))
            {
                next = next with { FinishReason = "length" };
            }
            next = next with { Text = visibleNextText };

            var beforeLength = combinedText.Length;
            combinedText = AgentResponseContinuation.Merge(combinedText, visibleNextText);
            if (combinedText.Length > beforeLength)
            {
                await PublishTurnEventAsync(
                    turnLease,
                    AgentEventType.MessageDelta,
                    new JsonObject
                    {
                        ["message_id"] = messageId,
                        ["delta"] = combinedText[beforeLength..],
                    },
                    cancellationToken).ConfigureAwait(false);
            }

            combinedReasoning = JoinSegments(combinedReasoning, next.Reasoning);
            combinedNativeReasoning += next.NativeReasoning;
            MergeContinuationProviderStateItems(
                combinedProviderStateItems,
                next.ProviderStateItems);
            hasNativeReasoning |= next.HasNativeReasoning;
            hasCommentary |= next.HasCommentary;
            combinedThinkSegments.AddRange(next.ThinkSegments);
            current = next with
            {
                Text = combinedText,
                Reasoning = combinedReasoning,
                NativeReasoning = combinedNativeReasoning,
                ProviderStateItems = combinedProviderStateItems.ToArray(),
                HasNativeReasoning = hasNativeReasoning,
                HasCommentary = hasCommentary,
                ThinkSegments = combinedThinkSegments.ToArray(),
            };

            consecutiveInvisibleSegments = visibleNextText.Length == 0
                ? consecutiveInvisibleSegments + 1
                : 0;
            if (consecutiveInvisibleSegments >= 2
                && (IsLengthLimited(next.FinishReason)
                    || RequiresVisibleAnswerRecovery(next)))
            {
                var routeBeforeFallback = ActiveRoute;
                var fallbackActivated = await _providerRuntime.TryRotateCredentialAsync(
                        new ClassifiedAgentError(
                            AgentFailureReason.ProtocolError,
                            StatusCode: null,
                            Retryable: true,
                            ShouldRotateCredential: false,
                            ShouldFallback: true,
                            ShouldCompress: false,
                            SafeMessage: "The provider returned no visible response."),
                        cancellationToken)
                    .ConfigureAwait(false);
                ThrowIfTurnUnavailable(turnLease, cancellationToken);
                if (fallbackActivated && !Equals(routeBeforeFallback, ActiveRoute))
                {
                    await PublishContinuationStatusAsync(
                        turnLease,
                        "fallback_after_empty",
                        $"Switched to fallback: {ActiveModel} ({ActiveProvider}).",
                        completed: false,
                        cancellationToken).ConfigureAwait(false);
                    _ = await RebindMessagesToActiveRouteAsync(
                            turnLease,
                            continuationMessages,
                            value => activeSystemPrompt = value,
                            cancellationToken)
                        .ConfigureAwait(false);
                    combinedNativeReasoning = string.Empty;
                    hasNativeReasoning = false;
                    combinedProviderStateItems.Clear();
                    current = current with
                    {
                        NativeReasoning = string.Empty,
                        ProviderStateItems = Array.Empty<JsonObject>(),
                        HasNativeReasoning = false,
                    };
                    consecutiveInvisibleSegments = 0;
                    continue;
                }

                stoppedForInvisibleResponse = true;
                break;
            }
        }

        var finished = !IsLengthLimited(current.FinishReason)
                       && !RequiresVisibleAnswerRecovery(current);
        await PublishContinuationStatusAsync(
            turnLease,
            finished ? "continued" : "continuation_paused",
            finished
                ? "Answer continuation completed."
                : stoppedForInvisibleResponse
                    ? "Answer paused because the provider returned no visible response."
                    : "Answer paused after reaching the continuation limit.",
            completed: true,
            cancellationToken: turnLease.SupersededToken).ConfigureAwait(false);
        return current;
    }

    internal static void AppendImmediateProviderState(
        ICollection<ModelMessage> messages,
        IReadOnlyList<JsonObject> providerStateItems)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(providerStateItems);
        if (providerStateItems.Count == 0)
        {
            return;
        }

        messages.Add(new ModelMessage("assistant", null)
        {
            ProviderStateItems = providerStateItems.ToArray(),
        });
    }

    internal static void MergeContinuationProviderStateItems(
        List<JsonObject> accumulated,
        IReadOnlyList<JsonObject> incoming)
    {
        ArgumentNullException.ThrowIfNull(accumulated);
        ArgumentNullException.ThrowIfNull(incoming);
        if (incoming.Any(IsCompactionProviderStateItem))
        {
            accumulated.Clear();
        }

        accumulated.AddRange(incoming);
    }

    private static bool IsCompactionProviderStateItem(JsonObject item)
        => item["type"] is JsonValue value
           && value.TryGetValue<string>(out var type)
           && string.Equals(type, "compaction", StringComparison.OrdinalIgnoreCase);

    private static bool RequiresVisibleAnswerRecovery(ProviderTurn response)
    {
        if (!string.IsNullOrWhiteSpace(response.Text))
        {
            return false;
        }

        if (response.ToolCalls.Count > 0
            || response.Failure is not null
            || IsInterruptedProviderTurn(response))
        {
            return false;
        }

        return !string.IsNullOrWhiteSpace(response.Reasoning)
               || response.ThinkSegments.Any(segment => !string.IsNullOrWhiteSpace(segment.Text))
               || response.HasCommentary
               || IsOrdinaryCompletionFinishReason(response.FinishReason);
    }

    private static bool IsInvisibleProviderResponse(ProviderTurn response)
        => string.IsNullOrWhiteSpace(response.Text)
           && response.ToolCalls.Count == 0
           && response.Failure is null
           && !IsInterruptedProviderTurn(response);

    private static bool IsOrdinaryCompletionFinishReason(string? finishReason)
    {
        var normalized = finishReason?.Trim().ToLowerInvariant()
            .Replace('-', '_')
            .Replace(' ', '_');
        return normalized is "stop" or "end_turn" or "completed" or "complete" or "success" or "eos";
    }

    private async Task<string> CompressForContinuationPressureAsync(
        AgentTurnLease turnLease,
        string systemPrompt,
        ProviderTurn segment,
        CancellationToken cancellationToken)
    {
        var contextUsage = _contextEngine.GetUsage();
        var outputTokens = segment.Usage.OutputTokens > 0
            ? segment.Usage.OutputTokens
            : ContextTokenEstimator.EstimateText(segment.Text);
        if (contextUsage.ContextUsed + outputTokens < contextUsage.ThresholdTokens)
        {
            return await CompressForPressureAsync(turnLease, systemPrompt, cancellationToken)
                .ConfigureAwait(false);
        }

        var result = await CompressWithStatusAsync(
            turnLease.SessionId,
            systemPrompt,
            focusTopic: "continue the current answer",
            force: true,
            cancellationToken: cancellationToken,
            turnLease: turnLease).ConfigureAwait(false);
        return result.Compressed
            ? await ApplyCompressionBoundaryAsync(result, cancellationToken, turnLease)
                .ConfigureAwait(false)
            : systemPrompt;
    }

    private async Task RecordProviderUsageAsync(
        AgentTurnLease turnLease,
        ProviderTurn response,
        MutableUsage aggregateUsage,
        string systemPrompt,
        bool captureContextUsageAnchor,
        CancellationToken cancellationToken)
    {
        ThrowIfTurnUnavailable(turnLease, cancellationToken);
        var usage = new ModelUsage(
            response.Usage.InputTokens,
            response.Usage.OutputTokens,
            response.Usage.TotalTokens,
            response.Usage.CacheReadTokens,
            response.Usage.CacheWriteTokens,
            response.Usage.ReasoningTokens);
        var route = ActiveRoute;
        var cost = response.ReportedCost;
        if (cost is null && response.HasReportedUsage)
        {
            cost = await _usageCostEstimator.EstimateAsync(
                ActiveProvider,
                ActiveModel,
                route?.BaseUrl,
                route?.ApiMode ?? _providerRuntime.Current.ApiMode,
                usage,
                cancellationToken).ConfigureAwait(false);
        }

        cost ??= UsageCostResult.Unknown with
        {
            BillingMode = "metered",
            BillingProvider = ActiveProvider,
            BillingBaseUrl = route?.BaseUrl,
        };
        aggregateUsage.Add(response.Usage, cost);
        var usageAttributes = new Dictionary<string, object?>
        {
            ["provider.name"] = ActiveProvider,
            ["provider.model"] = ActiveModel,
            ["input.tokens"] = response.Usage.InputTokens,
            ["output.tokens"] = response.Usage.OutputTokens,
            ["reasoning.tokens"] = response.Usage.ReasoningTokens,
            ["cache.read_tokens"] = response.Usage.CacheReadTokens,
            ["cache.write_tokens"] = response.Usage.CacheWriteTokens,
            ["cache.hit"] = response.Usage.CacheReadTokens > 0,
            ["cost.usd"] = cost.AmountUsd,
            ["api.calls"] = response.ApiCalls,
        };
        _telemetry?.RecordEvent(
            StandardEventKind.Provider,
            "provider.response",
            "complete",
            sessionId: turnLease.SessionId,
            attributes: usageAttributes);
        _telemetry?.RecordEvent(
            StandardEventKind.Token,
            "provider.usage",
            "recorded",
            sessionId: turnLease.SessionId,
            attributes: usageAttributes);
        _telemetry?.RecordEvent(
            StandardEventKind.Cache,
            "provider.cache",
            "recorded",
            sessionId: turnLease.SessionId,
            attributes: usageAttributes);
        _telemetry?.RecordMetric(StandardMetricKind.InputTokens, response.Usage.InputTokens, usageAttributes);
        _telemetry?.RecordMetric(StandardMetricKind.OutputTokens, response.Usage.OutputTokens, usageAttributes);
        _telemetry?.RecordMetric(StandardMetricKind.CacheReadTokens, response.Usage.CacheReadTokens, usageAttributes);
        _telemetry?.RecordMetric(StandardMetricKind.CacheWriteTokens, response.Usage.CacheWriteTokens, usageAttributes);
        if (response.Usage.CacheReadTokens > 0)
        {
            _telemetry?.RecordMetric(StandardMetricKind.CacheHit, 1, usageAttributes);
        }
        if (cost.AmountUsd is { } amountUsd)
        {
            _telemetry?.RecordMetric(StandardMetricKind.TaskCostUsd, (double)amountUsd, usageAttributes);
        }
        if (response.ProviderStateItems.Any(IsCompactionProviderStateItem))
        {
            _contextEngine.InvalidateUsageAnchor();
        }

        await _contextEngine.UpdateFromResponseAsync(
            usage,
            turnLease.SessionId,
            cancellationToken).ConfigureAwait(false);
        if (captureContextUsageAnchor
            && CreateContextUsageAnchorSnapshot(turnLease, systemPrompt) is { } snapshot)
        {
            _contextEngine.CaptureUsageAnchor(usage, snapshot);
        }
        ThrowIfTurnUnavailable(turnLease, cancellationToken);
        await _sessionDb.RecordUsageAsync(
            turnLease.SessionId,
            response.Usage.InputTokens,
            response.Usage.OutputTokens,
            response.Usage.CacheReadTokens,
            response.Usage.CacheWriteTokens,
            response.Usage.ReasoningTokens,
            apiCalls: response.ApiCalls,
            estimatedCostUsd: cost.AmountUsd is { } amount ? (double)amount : null,
            costStatus: cost.Status,
            costSource: cost.Source,
            pricingVersion: cost.PricingVersion,
            billingProvider: cost.BillingProvider ?? ActiveProvider,
            billingBaseUrl: cost.BillingBaseUrl ?? route?.BaseUrl,
            billingMode: cost.BillingMode,
            model: ActiveModel,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private ValueTask PublishContinuationStatusAsync(
        AgentTurnLease turnLease,
        string kind,
        string message,
        bool completed,
        CancellationToken cancellationToken)
        => PublishTurnEventAsync(
            turnLease,
            AgentEventType.StatusUpdate,
            new JsonObject
            {
                ["kind"] = kind,
                ["status"] = message,
                ["message"] = message,
                ["completed"] = completed,
            },
            cancellationToken);

    internal static bool IsLengthLimited(string? finishReason)
    {
        var normalized = finishReason?.Trim().ToLowerInvariant()
            .Replace('-', '_')
            .Replace(' ', '_');
        return normalized is "length"
            or "max_tokens"
            or "max_output_tokens"
            or "max_completion_tokens"
            or "context_length"
            or "context_window_full"
            or "model_length"
            or "token_limit";
    }

    private int ReportIterationCount(int iterations)
    {
        var nonNegative = Math.Max(0, iterations);
        return _options.MaxIterations > 0
            ? Math.Min(nonNegative, _options.MaxIterations)
            : nonNegative;
    }

    private static string JoinSegments(string existing, string next)
    {
        if (next.Length == 0)
        {
            return existing;
        }

        return existing.Length == 0 ? next : existing + "\n" + next;
    }

    private async Task<ContextCompressionResult> CompressWithStatusAsync(
        string sessionId,
        string systemPrompt,
        string? focusTopic,
        bool force,
        CancellationToken cancellationToken,
        AgentTurnLease? turnLease = null)
    {
        var started = false;
        CancellationTokenSource? activityCancellation = null;
        Task? activityProgress = null;
        using var compressionSpan = _telemetry?.StartSpan(
            StandardEventKind.Compression,
            "context.compress",
            sessionId,
            new Dictionary<string, object?>
            {
                ["mode"] = force ? "forced" : "pressure",
            });
        try
        {
            turnLease?.ThrowIfNotCurrent();
            var memoryMessages = await GetMemoryLifecycleMessagesAsync(
                sessionId,
                cancellationToken).ConfigureAwait(false);
            turnLease?.ThrowIfNotCurrent();
            var preCompressMemory = await _memorySurface.OnPreCompressAsync(
                MemoryPreCompressRequest.Create(
                    sessionId,
                    memoryMessages,
                    _options.Context.CheckpointRequired),
                cancellationToken).ConfigureAwait(false);
            turnLease?.ThrowIfNotCurrent();

            var result = await _contextEngine.CompressAsync(
                sessionId,
                systemPrompt,
                focusTopic,
                force,
                async token =>
                {
                    started = true;
                    await _activity.TouchAsync(
                            "context compression in progress",
                            SessionActivityProvenance.Compression,
                            token)
                        .ConfigureAwait(false);
                    await PublishActivitySnapshotAsync(token).ConfigureAwait(false);
                    activityCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
                    activityProgress = PulseActivityAsync(
                        "context compression in progress",
                        SessionActivityProvenance.Compression,
                        activityCancellation.Token);
                    await PublishCompactingStatusAsync(token, turnLease).ConfigureAwait(false);
                },
                cancellationToken,
                preCompressMemory).ConfigureAwait(false);
            if (result.TimedOut)
            {
                await _activity.TouchAsync(
                        "context compression timed out; using uncompressed context",
                        SessionActivityProvenance.CompressionTimeout,
                        CancellationToken.None)
                    .ConfigureAwait(false);
                await PublishActivitySnapshotAsync(CancellationToken.None).ConfigureAwait(false);
            }
            else if (result.SummaryEmptyContentFailure)
            {
                await _activity.TouchAsync(
                        "context compression stopped after an empty summary response; original context preserved",
                        SessionActivityProvenance.CompressionCooldown,
                        CancellationToken.None)
                    .ConfigureAwait(false);
                await PublishActivitySnapshotAsync(CancellationToken.None).ConfigureAwait(false);
            }
            else if (result.CooldownActive)
            {
                await _activity.TouchAsync(
                        "context compression cooldown active; using uncompressed context",
                        SessionActivityProvenance.CompressionCooldown,
                        CancellationToken.None)
                    .ConfigureAwait(false);
                await PublishActivitySnapshotAsync(CancellationToken.None).ConfigureAwait(false);
            }
            turnLease?.ThrowIfNotCurrent();
            if (started)
            {
                var summary = result.Messages.LastOrDefault(message => message.IsCompressedSummary)?.Content;
                await PublishCompactionTerminalStatusAsync(
                    result.Compressed ? "compacted" : "compact_skipped",
                    result.Compressed
                        ? "Context compacted."
                        : result.TimedOut
                            ? "Context compaction timed out; continuing with the original messages."
                            : result.SummaryEmptyContentFailure
                                ? "Context compaction stopped because the summary provider returned empty content; the original messages were preserved."
                                : "Context compaction made no changes.",
                    turnLease?.SupersededToken ?? CancellationToken.None,
                    turnLease,
                    summary).ConfigureAwait(false);
            }

            var compressionOutcome = result.Compressed
                ? "compressed"
                : result.SummaryEmptyContentFailure
                    ? "summary_empty_content_failure"
                    : "skipped";
            compressionSpan?.SetOutcome(compressionOutcome);
            _telemetry?.RecordEvent(
                StandardEventKind.Compression,
                "context.compress",
                "result",
                compressionOutcome,
                sessionId,
                new Dictionary<string, object?>
                {
                    ["compressed"] = result.Compressed,
                    ["summary_empty_content_failure"] = result.SummaryEmptyContentFailure,
                });
            return result;
        }
        catch (OperationCanceledException)
        {
            compressionSpan?.SetOutcome("cancelled");
            if (started)
            {
                await TryPublishCompactionTerminalStatusAsync(
                    "compact_cancelled",
                    "Context compaction cancelled.",
                    turnLease).ConfigureAwait(false);
            }

            throw;
        }
        catch (Exception exception)
        {
            compressionSpan?.Fail(exception);
            if (started)
            {
                await TryPublishCompactionTerminalStatusAsync(
                    "compact_failed",
                    "Context compaction failed.",
                    turnLease).ConfigureAwait(false);
            }

            throw;
        }
        finally
        {
            if (activityCancellation is not null)
            {
                activityCancellation.Cancel();
                if (activityProgress is not null)
                {
                    await ObserveActivityPulseAsync(activityProgress).ConfigureAwait(false);
                }

                activityCancellation.Dispose();
            }
        }
    }

    private async Task<IReadOnlyList<JsonObject>> GetMemoryLifecycleMessagesAsync(
        string sessionId,
        CancellationToken cancellationToken)
    {
        const int maxMessages = 200;
        const int maxContentCharacters = 4_000;
        var records = await _sessionDb.GetMessagesAsync(
            sessionId,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return records
            .TakeLast(maxMessages)
            .Select(record => new JsonObject
            {
                ["id"] = record.Id,
                ["role"] = record.Role,
                ["content"] = string.IsNullOrEmpty(record.Content)
                    ? string.Empty
                    : record.Content.Length <= maxContentCharacters
                        ? record.Content
                        : record.Content[..maxContentCharacters],
                ["timestamp"] = record.Timestamp,
                ["has_tool_calls"] = !string.IsNullOrWhiteSpace(record.ToolCalls),
                ["is_compressed_summary"] = ContextMetadata.IsCompressedSummary(
                    record.CodexMessageItems),
                ["is_internal"] = record.IsInternal,
            })
            .ToArray();
    }

    private async Task<string> ApplyCompressionBoundaryAsync(
        ContextCompressionResult result,
        CancellationToken cancellationToken,
        AgentTurnLease? turnLease = null)
    {
        turnLease?.ThrowIfNotCurrent();
        if (!result.Compressed)
        {
            return (await ComposeSystemPromptAsync(cancellationToken, turnLease)
                .ConfigureAwait(false)).Rendered;
        }

        InvalidateRequestMessageCache();
        if (!string.Equals(result.PreviousSessionId, result.SessionId, StringComparison.Ordinal))
        {
            if (turnLease is not null)
            {
                _turnFences.Move(turnLease, result.SessionId);
            }

            lock (_gate)
            {
                _sessionId = result.SessionId;
            }

            _activity.Rebind(result.SessionId);
            _events.UpdateSessionId(result.SessionId);
            await _memorySurface.OnSessionReboundAsync(result.PreviousSessionId, result.SessionId, cancellationToken)
                .ConfigureAwait(false);
        }

        var currentMemory = await _memorySurface.GetContextAsync(
            result.SessionId,
            cancellationToken).ConfigureAwait(false);
        turnLease?.ThrowIfNotCurrent();
        var currentFingerprint = MemoryFingerprint(currentMemory);
        bool memoryUnchanged;
        lock (_gate)
        {
            memoryUnchanged = _systemPromptMemoryFingerprints.TryGetValue(
                                  result.PreviousSessionId,
                                  out var previousFingerprint)
                              && string.Equals(
                                  previousFingerprint,
                                  currentFingerprint,
                                  StringComparison.Ordinal);
        }

        var sameSession = string.Equals(
            result.PreviousSessionId,
            result.SessionId,
            StringComparison.Ordinal);
        if (!sameSession || !memoryUnchanged)
        {
            _systemPromptComposer.Invalidate(result.PreviousSessionId);
            if (!sameSession)
            {
                _systemPromptComposer.Invalidate(result.SessionId);
            }
        }

        lock (_gate)
        {
            if (!sameSession)
            {
                _systemPromptMemoryFingerprints.Remove(result.PreviousSessionId);
            }
        }

        var prompt = await ComposeSystemPromptAsync(
                cancellationToken,
                turnLease,
                currentMemory)
            .ConfigureAwait(false);
        turnLease?.ThrowIfNotCurrent();
        await _sessionDb.UpdateSystemPromptAsync(
            result.SessionId,
            prompt.Rendered,
            cancellationToken).ConfigureAwait(false);
        return prompt.Rendered;
    }

    private ValueTask PublishCompactingStatusAsync(
        CancellationToken cancellationToken,
        AgentTurnLease? turnLease = null)
        => PublishOptionalTurnEventAsync(
            turnLease,
            AgentEventType.StatusUpdate,
            new JsonObject
            {
                ["kind"] = "compacting",
                ["status"] = ContextEngine.CompactionStatus,
                ["message"] = ContextEngine.CompactionStatus,
            },
            cancellationToken);

    private ValueTask PublishCompactionTerminalStatusAsync(
        string kind,
        string message,
        CancellationToken cancellationToken,
        AgentTurnLease? turnLease = null,
        string? summary = null)
    {
        var payload = new JsonObject
        {
            ["kind"] = kind,
            ["status"] = message,
            ["message"] = message,
            ["completed"] = true,
            ["context"] = CreateContextUsagePayload(),
        };
        if (!string.IsNullOrWhiteSpace(summary))
        {
            payload["summary"] = summary;
        }

        return PublishOptionalTurnEventAsync(
            turnLease,
            AgentEventType.StatusUpdate,
            payload,
            cancellationToken);
    }

    private async Task TryPublishCompactionTerminalStatusAsync(
        string kind,
        string message,
        AgentTurnLease? turnLease = null)
    {
        try
        {
            await PublishCompactionTerminalStatusAsync(
                    kind,
                    message,
                    turnLease?.SupersededToken ?? CancellationToken.None,
                    turnLease)
                .ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private async Task<ProviderTurn> ExecuteProviderWithRetryAsync(
        AgentTurnLease turnLease,
        IReadOnlyList<ModelMessage> messages,
        string messageId,
        CancellationToken cancellationToken,
        IReadOnlyList<JsonObject>? tools = null,
        int? maxOutputTokens = null,
        bool publishTextDeltas = true,
        Action<string>? systemPromptChanged = null,
        Func<CancellationToken, Task<IReadOnlyList<ModelMessage>?>>? contextRecovery = null,
        ReplayCaptureHandle? replayHandle = null,
        bool bypassResponseCache = false)
    {
        var activeMessages = messages;
        var recoveryMaxOutputTokens = maxOutputTokens;
        var imageShrinkAttempted = false;
        var imageStripAttempted = false;
        var contextRecoveryAttempts = 0;
        var routingInput = await _routingClassifier.ClassifyAsync(
                activeMessages,
                tools,
                ResolveRouteMaxOutputTokens(maxOutputTokens, _options.MaxOutputTokens)
                    ?? ModelMetadataCatalog.DefaultMaxOutputTokens,
                turnLease.SessionId,
                messageId,
                cancellationToken)
            .ConfigureAwait(false);
        try
        {
            await _providerRuntime.PrepareRouteAsync(routingInput, cancellationToken).ConfigureAwait(false);
        }
        catch (ProviderRoutingException)
        {
            if (_providerRuntime.LastRouteDecision is { } blockedDecision)
            {
                await PublishRouteDecisionAsync(
                        turnLease,
                        blockedDecision,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            throw;
        }
        if (_providerRuntime.LastRouteDecision is { } routeDecision)
        {
            await PublishRouteDecisionAsync(turnLease, routeDecision, cancellationToken)
                .ConfigureAwait(false);
        }
        var attemptLimit = _options.MaxAttempts;
        for (var attempt = 1; attempt <= attemptLimit; attempt++)
        {
            ThrowIfTurnUnavailable(turnLease, cancellationToken);
            var route = ActiveRoute;
            using var attemptSpan = _telemetry?.StartSpan(
                StandardEventKind.Attempt,
                "provider.attempt",
                turnLease.SessionId,
                new Dictionary<string, object?>
                {
                    ["attempt.number"] = attempt,
                    ["provider.name"] = ActiveProvider,
                    ["provider.model"] = ActiveModel,
                });
            var activeMaxOutputTokens = ResolveRouteMaxOutputTokens(
                recoveryMaxOutputTokens,
                route?.MaxOutputTokens ?? _options.MaxOutputTokens);
            _contextEngine.TryApplyRuntimeLimits(
                route is { ContextWindow: > 0 }
                    ? route.ContextWindow.Value
                    : _contextEngine.ContextLength,
                route?.MaxOutputTokens,
                route?.Model ?? ActiveModel,
                route?.ProviderId ?? ActiveProvider);

            var currentProvider = _providerRuntime.Current;
            var nativeResponsesCompaction = ResolveNativeResponsesCompaction(currentProvider);
            if (nativeResponsesCompaction is not null
                && await _contextEngine.IsCompressionFailureCooldownActiveAsync(
                        turnLease.SessionId,
                        cancellationToken)
                    .ConfigureAwait(false))
            {
                nativeResponsesCompaction = null;
            }

            DateTimeOffset? retryAt = null;
            using var attemptCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken);
            attemptCancellation.CancelAfter(_options.RequestTimeout);
            string? replayProviderRequestId = null;
            var replayProviderStopwatch = Stopwatch.StartNew();
            if (replayHandle is not null)
            {
                var inputMessagesHash = ReplayHashMessages(activeMessages);
                var promptManifestHash = ResolveReplayPromptManifestHash(
                    turnLease.SessionId,
                    ReplaySystemPromptText(activeMessages));
                var toolCatalogHash = tools is null
                    ? ResolveReplayToolCatalogHash()
                    : ReplayPrivacy.Hash(tools
                        .Select(value => value.ToJsonString())
                        .Order(StringComparer.Ordinal));
                var policyHash = ResolveReplayPolicyHash();
                var requestManifestHash = ReplayPrivacy.Hash(
                    ActiveProvider,
                    ActiveModel,
                    ResolveReplayProviderApiMode(),
                    inputMessagesHash,
                    promptManifestHash,
                    toolCatalogHash,
                    policyHash,
                    activeMaxOutputTokens?.ToString(
                        System.Globalization.CultureInfo.InvariantCulture));
                replayProviderRequestId = await _sessionDb.BeginReplayProviderRequestAsync(
                        replayHandle,
                        new ReplayProviderRequestCapture
                        {
                            Provider = ActiveProvider,
                            Model = ActiveModel,
                            ProviderApiMode = ResolveReplayProviderApiMode(),
                            RequestManifestHash = requestManifestHash,
                            InputMessagesHash = inputMessagesHash,
                            PromptManifestHash = promptManifestHash,
                            ToolCatalogHash = toolCatalogHash,
                            PolicyHash = policyHash,
                        },
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            try
            {
                var providerAttempt = turnLease.ClaimProviderAttempt();
                OperationRecord? operation = null;
                var providerBoundaryCrossed = false;
                try
                {
                    if (_operationLedger is not null)
                    {
                        operation = await _operationLedger.PrepareAsync(new OperationPrepareRequest
                        {
                            Kind = "provider-request",
                            IdempotencyKey = $"provider:{turnLease.SessionId}:{messageId}:{turnLease.Generation}:{providerAttempt.Attempt}",
                            SessionId = turnLease.SessionId,
                            TurnId = messageId,
                            RetryPolicy = OperationRetryPolicy.Never,
                            SafetyRequirements = OperationSafetyRequirement.NetworkPolicy
                                                 | OperationSafetyRequirement.Permission,
                        }, cancellationToken).ConfigureAwait(false);
                        if (_operationLink is not null)
                        {
                            await _operationLink(operation, turnLease.SessionId, cancellationToken)
                                .ConfigureAwait(false);
                        }
                        if (operation.State != OperationState.Prepared)
                        {
                            throw new InvalidOperationException(
                                "A prior provider request attempt is terminal or unresolved; automatic replay is blocked.");
                        }
                        operation = await _operationLedger.MarkStartedAsync(
                            operation.Id,
                            cancellationToken).ConfigureAwait(false);
                        providerBoundaryCrossed = true;
                    }

                    RecoveryFaultInjector.Hit(RecoveryFaultInjector.ProviderBeforeIo);
                    var response = await ConsumeProviderAsync(
                        providerAttempt,
                        currentProvider,
                        activeMessages,
                        messageId,
                        attemptCancellation.Token,
                        cancellationToken,
                        tools,
                        activeMaxOutputTokens,
                        publishTextDeltas,
                        nativeResponsesCompaction?.Request,
                        bypassResponseCache).ConfigureAwait(false);
                    if (response.Failure is { } usageLimitFailure)
                    {
                        var classified = AgentErrorClassifier.Classify(
                            usageLimitFailure.ToException(),
                            ActiveModel);
                        if (classified.Reason != AgentFailureReason.UsageLimit)
                        {
                            throw usageLimitFailure.ToException();
                        }

                        replayProviderStopwatch.Stop();
                        if (replayProviderRequestId is not null)
                        {
                            try
                            {
                                await _sessionDb.CompleteReplayProviderRequestAsync(
                                        replayProviderRequestId,
                                        new ReplayProviderResponseCapture
                                        {
                                            ResponseHash = ReplayPrivacy.Hash("provider-usage-limit"),
                                            LatencyMilliseconds = replayProviderStopwatch.ElapsedMilliseconds,
                                            Success = false,
                                            StatusCode = "usage_limit",
                                        },
                                        CancellationToken.None)
                                    .ConfigureAwait(false);
                            }
                            catch
                            {
                            }
                        }

                        if (_operationLedger is not null
                            && operation is not null
                            && providerBoundaryCrossed)
                        {
                            try
                            {
                                operation = await _operationLedger.MarkSideEffectCommittedAsync(
                                        operation.Id,
                                        "provider-usage-limit",
                                        cancellationToken: CancellationToken.None)
                                    .ConfigureAwait(false);
                                _ = await _operationLedger.CompleteAsync(
                                        operation.Id,
                                        "provider-usage-limit-finalized",
                                        CancellationToken.None)
                                    .ConfigureAwait(false);
                            }
                            catch
                            {
                            }
                        }

                        attemptSpan?.SetOutcome("usage_limit");
                        retryAt = classified.RetryAt;
                        var routeBeforeRotation = ActiveRoute;
                        var rotated = await _providerRuntime.TryRotateCredentialAsync(
                                classified,
                                cancellationToken)
                            .ConfigureAwait(false);
                        turnLease.ThrowIfNotCurrent();
                        var willRetryUsageLimit = attempt < _options.MaxAttempts
                                                  && (rotated || CanRetryUnrotatedProviderFailure(classified));
                        await PublishErrorAsync(
                                turnLease,
                                classified,
                                attempt,
                                willRetryUsageLimit,
                                cancellationToken)
                            .ConfigureAwait(false);
                        if (!willRetryUsageLimit)
                        {
                            throw new TerminalAgentException(classified);
                        }

                        if (rotated && !Equals(routeBeforeRotation, ActiveRoute))
                        {
                            activeMessages = await RebindMessagesToActiveRouteAsync(
                                    turnLease,
                                    activeMessages,
                                    systemPromptChanged,
                                    cancellationToken)
                                .ConfigureAwait(false);
                        }

                        continue;
                    }
                    if (IsInterruptedProviderTurn(response))
                    {
                        replayProviderStopwatch.Stop();
                        if (replayProviderRequestId is not null)
                        {
                            try
                            {
                                await _sessionDb.CompleteReplayProviderRequestAsync(
                                        replayProviderRequestId,
                                        new ReplayProviderResponseCapture
                                        {
                                            ResponseHash = ReplayPrivacy.Hash(
                                                "provider-request-interrupted"),
                                            LatencyMilliseconds =
                                                replayProviderStopwatch.ElapsedMilliseconds,
                                            Success = false,
                                            StatusCode = "interrupted",
                                        },
                                        CancellationToken.None)
                                    .ConfigureAwait(false);
                            }
                            catch
                            {
                            }
                        }

                        if (_operationLedger is not null
                            && operation is not null
                            && providerBoundaryCrossed)
                        {
                            try
                            {
                                _ = await _operationLedger.MarkUnknownAsync(
                                    operation.Id,
                                    "provider-interrupted-by-user",
                                    CancellationToken.None).ConfigureAwait(false);
                            }
                            catch
                            {
                            }
                        }

                        attemptSpan?.SetOutcome("cancelled");
                        return response;
                    }

                    RecoveryFaultInjector.Hit(RecoveryFaultInjector.ProviderAfterIo);
                    if (_operationLedger is not null && operation is not null)
                    {
                        operation = await _operationLedger.MarkSideEffectCommittedAsync(
                            operation.Id,
                            "provider-response",
                            cancellationToken: CancellationToken.None).ConfigureAwait(false);
                        _ = await _operationLedger.CompleteAsync(
                            operation.Id,
                            "provider-finalized",
                            CancellationToken.None).ConfigureAwait(false);
                    }
                    providerAttempt.ThrowIfNotCurrent();
                    await _providerRuntime.MarkSuccessAsync(cancellationToken).ConfigureAwait(false);
                    providerAttempt.ThrowIfNotCurrent();
                    if (nativeResponsesCompaction is not null
                        && response.ProviderStateItems.Any(IsCompactionProviderStateItem))
                    {
                        await _contextEngine.ClearCompressionFailureAsync(
                                turnLease.SessionId,
                                CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    replayProviderStopwatch.Stop();
                    if (replayProviderRequestId is not null)
                    {
                        await _sessionDb.CompleteReplayProviderRequestAsync(
                                replayProviderRequestId,
                                new ReplayProviderResponseCapture
                                {
                                    ResponseHash = ReplayHashProviderTurn(response),
                                    InputTokens = response.Usage.InputTokens,
                                    OutputTokens = response.Usage.OutputTokens,
                                    CacheReadTokens = response.Usage.CacheReadTokens,
                                    CacheWriteTokens = response.Usage.CacheWriteTokens,
                                    LatencyMilliseconds = replayProviderStopwatch.ElapsedMilliseconds,
                                    Success = true,
                                    StatusCode = response.FinishReason,
                                },
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                    attemptSpan?.SetOutcome("ok");
                    return response;
                }
                catch (Exception exception)
                {
                    replayProviderStopwatch.Stop();
                    var providerRejectedRequest = IsAuthoritativeProviderRejection(exception);
                    if (replayProviderRequestId is not null)
                    {
                        try
                        {
                            await _sessionDb.CompleteReplayProviderRequestAsync(
                                    replayProviderRequestId,
                                    new ReplayProviderResponseCapture
                                    {
                                        ResponseHash = ReplayPrivacy.Hash("provider-request-failed"),
                                        LatencyMilliseconds = replayProviderStopwatch.ElapsedMilliseconds,
                                        Success = false,
                                        StatusCode = "provider_failed",
                                    },
                                    CancellationToken.None)
                                .ConfigureAwait(false);
                        }
                        catch
                        {
                        }
                    }

                    if (_operationLedger is not null && operation is not null)
                    {
                        try
                        {
                            if (operation.State == OperationState.Prepared)
                            {
                                _ = await _operationLedger.FailAsync(
                                    operation.Id,
                                    "provider-before-io",
                                    definitelyNotStarted: true,
                                    CancellationToken.None).ConfigureAwait(false);
                            }
                            else if (providerBoundaryCrossed && providerRejectedRequest)
                            {
                                operation = await _operationLedger.MarkSideEffectCommittedAsync(
                                    operation.Id,
                                    "provider-request-rejected",
                                    cancellationToken: CancellationToken.None).ConfigureAwait(false);
                                operation = await _operationLedger.CompleteAsync(
                                    operation.Id,
                                    "provider-rejection-finalized",
                                    CancellationToken.None).ConfigureAwait(false);
                            }
                            else if (providerBoundaryCrossed)
                            {
                                _ = await _operationLedger.MarkUnknownAsync(
                                    operation.Id,
                                    "provider-outcome-unknown",
                                    CancellationToken.None).ConfigureAwait(false);
                            }
                        }
                        catch
                        {
                        }
                    }
                    var priorOutcomeBlocksReplay = operation?.State is OperationState.Started
                        or OperationState.SideEffectCommitted
                        or OperationState.Completed
                        or OperationState.Unknown
                        || operation is { State: OperationState.Failed, DefinitelyNotStarted: false };
                    if (!providerRejectedRequest
                        && (providerBoundaryCrossed || priorOutcomeBlocksReplay)
                        && !(exception is OperationCanceledException
                             && cancellationToken.IsCancellationRequested))
                    {
                        throw new ProviderOutcomeUnknownException(exception);
                    }
                    throw;
                }
            }
            catch (ProviderOutcomeUnknownException exception)
            {
                attemptSpan?.SetOutcome("unknown");
                var classified = AgentErrorClassifier.Classify(
                    exception.InnerException ?? exception,
                    ActiveModel);
                await PublishErrorAsync(
                        turnLease,
                        classified,
                        attempt,
                        willRetry: false,
                        cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                throw new TerminalAgentException(classified);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                attemptSpan?.SetOutcome("timeout");
                var timeout = AgentErrorClassifier.Classify(new TimeoutException(), ActiveModel);
                var willRetry = attempt < _options.MaxAttempts;
                await PublishErrorAsync(
                        turnLease,
                        timeout,
                        attempt,
                        willRetry,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (!willRetry)
                {
                    throw new TerminalAgentException(timeout);
                }
            }
            catch (OperationCanceledException)
            {
                attemptSpan?.SetOutcome("cancelled");
                throw;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                if (nativeResponsesCompaction is not null
                    && NativeResponsesCompactionPolicy.IsRuntimeCompactionFailure(exception))
                {
                    await _contextEngine.RecordCompressionFailureAsync(
                            turnLease.SessionId,
                            exception.Message,
                            CancellationToken.None)
                        .ConfigureAwait(false);
                }

                if (nativeResponsesCompaction is not null
                    && _nativeResponsesCompactionPolicy.RememberDefinitiveRejection(
                        nativeResponsesCompaction,
                        exception))
                {
                    attemptLimit = Math.Max(attemptLimit, attempt + 1);
                    attemptSpan?.SetOutcome("native_compaction_rejected");
                    await PublishOptionalTurnEventAsync(
                            turnLease,
                            AgentEventType.StatusUpdate,
                            new JsonObject
                            {
                                ["kind"] = "native_compaction_disabled",
                                ["status"] = "Provider-native compaction is unavailable; using local compression.",
                                ["message"] = "Provider-native compaction is unavailable; using local compression.",
                                ["completed"] = true,
                            },
                            cancellationToken)
                        .ConfigureAwait(false);
                    continue;
                }

                attemptSpan?.Fail(exception);
                var classified = AgentErrorClassifier.Classify(exception, ActiveModel);
                retryAt = classified.RetryAt;
                if (exception is ModelProviderException
                    {
                        Limit.Kind: ModelProviderLimitKind.InputContext,
                        Limit.ContextWindow: { } providerContextWindow,
                    })
                {
                    _contextEngine.TryLearnContextLength(providerContextWindow);
                }

                var imageBearing = MultimodalMessageCodec.ContainsImages(activeMessages);
                if (classified.Reason is AgentFailureReason.ImageCorrupt
                    or AgentFailureReason.ImageUnsupported)
                {
                    IReadOnlyList<ModelMessage> textOnlyMessages = activeMessages;
                    var canRetryWithoutImages = !imageStripAttempted
                                                && imageBearing
                                                && MultimodalMessageCodec.TryStripImagesForRetry(
                                                    activeMessages,
                                                    out textOnlyMessages);
                    if (canRetryWithoutImages)
                    {
                        imageStripAttempted = true;
                        attemptLimit = Math.Max(attemptLimit, attempt + 1);
                        activeMessages = textOnlyMessages;
                        if (classified.Reason == AgentFailureReason.ImageUnsupported)
                        {
                            await RetireRejectedImageReplayAsync(
                                    turnLease,
                                    cancellationToken)
                                .ConfigureAwait(false);
                        }
                        await PublishErrorAsync(
                                turnLease,
                                classified,
                                attempt,
                                willRetry: true,
                                cancellationToken)
                            .ConfigureAwait(false);
                        continue;
                    }

                    await PublishErrorAsync(
                            turnLease,
                            classified,
                            attempt,
                            willRetry: false,
                            cancellationToken)
                        .ConfigureAwait(false);
                    throw new TerminalAgentException(classified);
                }

                var canShrink = !imageShrinkAttempted
                                && imageBearing
                                && classified.Reason is AgentFailureReason.ImageTooLarge
                                    or AgentFailureReason.PayloadTooLarge
                                    or AgentFailureReason.ContextOverflow;
                if (canShrink)
                {
                    imageShrinkAttempted = true;
                    var force = classified.Reason is not AgentFailureReason.ImageTooLarge;
                    if (ImagePartShrinker.TryShrink(
                            activeMessages,
                            out var shrunk,
                            ImagePartShrinker.ParseMaxDimension(exception.Message),
                            force))
                    {
                        activeMessages = shrunk;
                        var willRetryShrunk = attempt < _options.MaxAttempts;
                        await PublishErrorAsync(
                            turnLease,
                            classified,
                            attempt,
                            willRetryShrunk,
                            cancellationToken).ConfigureAwait(false);
                        if (willRetryShrunk)
                        {
                            continue;
                        }
                    }
                }

                if (classified.Reason == AgentFailureReason.OutputLimit)
                {
                    var reducedOutputTokens = ResolveReducedMaxOutputTokens(
                        activeMaxOutputTokens,
                        (exception as ModelProviderException)?.Limit);
                    var willRetryOutput = attempt < _options.MaxAttempts
                        && CanContinueContextRecovery(contextRecoveryAttempts)
                        && reducedOutputTokens is not null;
                    await PublishErrorAsync(
                        turnLease,
                        classified,
                        attempt,
                        willRetryOutput,
                        cancellationToken).ConfigureAwait(false);
                    if (!willRetryOutput)
                    {
                        throw new TerminalAgentException(classified);
                    }

                    contextRecoveryAttempts++;
                    recoveryMaxOutputTokens = reducedOutputTokens;
                    continue;
                }

                if (classified.ShouldCompress)
                {
                    IReadOnlyList<ModelMessage>? recoveredMessages = null;
                    var canAttemptRecovery = contextRecovery is not null
                        && CanContinueContextRecovery(contextRecoveryAttempts);
                    if (canAttemptRecovery)
                    {
                        try
                        {
                            recoveredMessages = await contextRecovery!(cancellationToken)
                                .ConfigureAwait(false);
                            turnLease.ThrowIfNotCurrent();
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch
                        {
                            recoveredMessages = null;
                        }
                    }

                    var willRetryCompressed = recoveredMessages is not null;
                    await PublishErrorAsync(
                        turnLease,
                        classified,
                        attempt,
                        willRetryCompressed,
                        cancellationToken).ConfigureAwait(false);
                    if (!willRetryCompressed)
                    {
                        throw new TerminalAgentException(classified);
                    }

                    contextRecoveryAttempts++;
                    activeMessages = recoveredMessages!;
                    attemptLimit = Math.Max(attemptLimit, attempt + 1);
                    continue;
                }

                var routeBeforeRotation = ActiveRoute;
                var rotated = await _providerRuntime.TryRotateCredentialAsync(
                    classified,
                    cancellationToken).ConfigureAwait(false);
                turnLease.ThrowIfNotCurrent();
                var willRetry = attempt < _options.MaxAttempts
                    && (rotated || CanRetryUnrotatedProviderFailure(classified))
                    && !classified.ShouldCompress;
                await PublishErrorAsync(
                        turnLease,
                        classified,
                        attempt,
                        willRetry,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (!willRetry)
                {
                    throw new TerminalAgentException(classified);
                }

                if (rotated)
                {
                    if (!Equals(routeBeforeRotation, ActiveRoute))
                    {
                        activeMessages = await RebindMessagesToActiveRouteAsync(
                            turnLease,
                            activeMessages,
                            systemPromptChanged,
                            cancellationToken).ConfigureAwait(false);
                    }

                    continue;
                }
            }

            var delay = ResolveRetryDelay(attempt, retryAt);
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                turnLease.ThrowIfNotCurrent();
            }
        }

        throw new InvalidOperationException("Retry loop ended without a result.");
    }

    private NativeResponsesCompactionAttempt? ResolveNativeResponsesCompaction(
        IModelProvider provider)
        => _nativeResponsesCompactionPolicy.Resolve(
            provider,
            ActiveModel,
            _contextEngine.ThresholdTokens);

    private static int? ResolveReducedMaxOutputTokens(
        int? current,
        ModelProviderLimit? limit)
    {
        var providerCap = limit?.AvailableOutputTokens ?? limit?.MaximumOutputTokens;
        int candidate;
        if (providerCap is > 0)
        {
            candidate = providerCap.Value;
        }
        else if (current is > 1)
        {
            candidate = Math.Max(1, current.Value / 2);
        }
        else
        {
            return null;
        }

        var margin = Math.Clamp(candidate / 100, 1, 64);
        var reduced = Math.Max(1, candidate - margin);
        if (current is { } currentValue && reduced >= currentValue)
        {
            reduced = Math.Max(1, currentValue / 2);
        }

        return current is null || reduced < current.Value ? reduced : null;
    }

    private static int? ResolveRouteMaxOutputTokens(int? overrideMaximum, int? routeMaximum)
    {
        if (routeMaximum is not > 0)
        {
            return overrideMaximum;
        }

        return overrideMaximum is > 0
            ? Math.Min(overrideMaximum.Value, routeMaximum.Value)
            : routeMaximum;
    }

    private async Task<IReadOnlyList<ModelMessage>> RebindMessagesToActiveRouteAsync(
        AgentTurnLease turnLease,
        IReadOnlyList<ModelMessage> messages,
        Action<string>? systemPromptChanged,
        CancellationToken cancellationToken)
    {
        ThrowIfTurnUnavailable(turnLease, cancellationToken);
        _systemPromptComposer.Invalidate(turnLease.SessionId);
        var prompt = await ComposeSystemPromptAsync(cancellationToken, turnLease)
            .ConfigureAwait(false);
        ThrowIfTurnUnavailable(turnLease, cancellationToken);
        await _sessionDb.UpdateSystemPromptAsync(
            turnLease.SessionId,
            prompt.Rendered,
            cancellationToken).ConfigureAwait(false);
        systemPromptChanged?.Invoke(prompt.Rendered);
        await PublishTurnEventAsync(
            turnLease,
            AgentEventType.SessionInfo,
            new JsonObject
            {
                ["session_id"] = turnLease.SessionId,
                ["model"] = ActiveModel,
                ["provider"] = ActiveProvider,
                ["source"] = _options.Source,
                ["reasoning_effort"] = ActiveReasoning switch
                {
                    { Enabled: false } => "none",
                    { EffortWireValue: { } effort } => effort,
                    _ => "auto",
                },
                ["running"] = true,
            },
            cancellationToken).ConfigureAwait(false);

        var rebound = messages.ToList();
        var systemIndex = rebound.FindIndex(message =>
            string.Equals(message.Role, "system", StringComparison.OrdinalIgnoreCase));
        if (systemIndex >= 0)
        {
            rebound[systemIndex] = CreateSystemMessage(
                prompt.Rendered,
                prompt.Parts.Manifest);
        }
        else
        {
            rebound.Insert(0, CreateSystemMessage(
                prompt.Rendered,
                prompt.Parts.Manifest));
        }

        return rebound;
    }

    private async Task<ProviderTurn> ConsumeProviderAsync(
        AgentProviderAttempt providerAttempt,
        IModelProvider provider,
        IReadOnlyList<ModelMessage> messages,
        string messageId,
        CancellationToken attemptCancellation,
        CancellationToken turnCancellation,
        IReadOnlyList<JsonObject>? tools,
        int? maxOutputTokens,
        bool publishTextDeltas,
        NativeResponsesCompactionRequest? nativeResponsesCompaction,
        bool bypassResponseCache)
    {
        providerAttempt.ThrowIfNotCurrent();
        var baseRequestTools = _lightweightChatTurn ? Array.Empty<JsonObject>() : tools ?? _tools.Schemas;
        var requestTools = ProviderToolSchemaProjector.Project(
            baseRequestTools,
            ActiveProvider,
            ActiveModel,
            out var schemasProjected);
        var toolCatalogFingerprint = !_lightweightChatTurn && tools is null && !schemasProjected
            ? (_tools as IToolCatalogSnapshotProvider)
                ?.GetCatalogSnapshotMetadata().Fingerprint
            : PromptComponentFingerprint.Compute(
                requestTools.Select(schema => schema.ToJsonString()));
        var request = new ModelChatRequest
        {
            Model = ActiveModel,
            Messages = messages,
            Tools = requestTools,
            ToolCatalogFingerprint = toolCatalogFingerprint,
            MaxOutputTokens = _lightweightChatTurn ? Math.Min(maxOutputTokens ?? _options.MaxOutputTokens ?? 256, 256) : maxOutputTokens ?? _options.MaxOutputTokens,
            Temperature = _options.Temperature,
            Reasoning = ActiveReasoning ?? (_lightweightChatTurn ? ReasoningConfiguration.Disabled : null),
            FastMode = _options.FastMode,
            ServiceTier = _options.ServiceTier,
            BypassResponseCache = bypassResponseCache,
            NativeResponsesCompaction = nativeResponsesCompaction,
        };
        var assembler = new ProviderStreamBlockAssembler(publishTextDeltas);

        using var streamCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            attemptCancellation);
        await using var enumerator = provider
            .StreamChatAsync(request, streamCancellation.Token)
            .GetAsyncEnumerator(streamCancellation.Token);
        var transportStaleTimeout = provider is IModelProviderStreamPolicy streamPolicy
            ? streamPolicy.StaleTimeout
            : _options.StaleTimeout;
        var staleTimeout = ReasoningStreamTimeoutPolicy.ApplyDefaultFloor(
            ActiveModel,
            transportStaleTimeout);
        try
        {
            while (await MoveNextWithStaleTimeoutAsync(
                       enumerator,
                       staleTimeout,
                       streamCancellation)
                .ConfigureAwait(false))
            {
                providerAttempt.ThrowIfNotCurrent();
                await _activity.TouchAsync(
                        "provider stream activity",
                        SessionActivityProvenance.Unknown,
                        turnCancellation)
                    .ConfigureAwait(false);
                var updates = assembler.Apply(enumerator.Current);
                if (assembler.Failure is { } failure)
                {
                    return CreateProviderFailureTurn(failure);
                }

                await PublishProviderBlockUpdatesAsync(
                        providerAttempt,
                        messageId,
                        updates,
                        turnCancellation)
                    .ConfigureAwait(false);
            }
        }
        catch (AgentStaleStreamException)
        {
            streamCancellation.Cancel();
            throw;
        }
        catch (OperationCanceledException) when (
            turnCancellation.IsCancellationRequested || WasInterrupted())
        {
            streamCancellation.Cancel();
            var interrupted = assembler.Complete(interrupted: true);
            await PublishProviderBlockUpdatesAsync(
                    providerAttempt,
                    messageId,
                    interrupted.Updates,
                    providerAttempt.Turn.SupersededToken)
                .ConfigureAwait(false);
            return ToProviderTurn(interrupted);
        }

        var providerInterrupted = IsInterruptedFinishReason(assembler.FinishReason);
        if (providerInterrupted
            && (!turnCancellation.IsCancellationRequested || !WasInterrupted()))
        {
            attemptCancellation.ThrowIfCancellationRequested();
            turnCancellation.ThrowIfCancellationRequested();
            throw new ModelProviderException(
                ModelProviderErrorKind.ProtocolError,
                "The provider emitted an unexpected interrupted finish event.");
        }

        if (!assembler.SawFinish)
        {
            throw new ModelProviderException(
                ModelProviderErrorKind.StreamInterrupted,
                "The provider stream ended before a finish event.");
        }

        var completion = assembler.Complete(providerInterrupted);
        await PublishProviderBlockUpdatesAsync(
                providerAttempt,
                messageId,
                completion.Updates,
                providerInterrupted
                    ? providerAttempt.Turn.SupersededToken
                    : turnCancellation)
            .ConfigureAwait(false);
        return ToProviderTurn(completion);
    }

    private async Task PublishProviderBlockUpdatesAsync(
        AgentProviderAttempt providerAttempt,
        string messageId,
        IReadOnlyList<ProviderBlockUpdate> updates,
        CancellationToken cancellationToken)
    {
        foreach (var update in updates)
        {
            JsonObject payload;
            AgentEventType type;
            switch (update.Kind)
            {
                case ProviderBlockUpdateKind.VisibleText:
                    type = AgentEventType.MessageDelta;
                    payload = BuildStreamingTextPayload(
                        messageId,
                        new ResponsePreviewUpdate(
                            update.Text ?? string.Empty,
                            update.Delta ?? string.Empty,
                            update.Replace));
                    break;

                case ProviderBlockUpdateKind.Reasoning:
                    type = AgentEventType.ThinkingDelta;
                    payload = new JsonObject
                    {
                        ["message_id"] = messageId,
                        ["segment_id"] = update.SegmentId,
                        ["segment_index"] = update.Index,
                        ["segment_count"] = update.Count,
                        ["source"] = update.Source,
                        ["delta"] = update.Delta,
                        ["replace"] = update.Replace,
                        ["is_complete"] = update.IsComplete,
                    };
                    if (update.Replace)
                    {
                        payload["text"] = update.Text;
                    }
                    break;

                case ProviderBlockUpdateKind.Commentary:
                    type = AgentEventType.MessageCommentaryDelta;
                    payload = new JsonObject
                    {
                        ["message_id"] = messageId,
                        ["segment_id"] = update.SegmentId,
                        ["segment_index"] = update.Index,
                        ["delta"] = update.Delta,
                    };
                    break;

                case ProviderBlockUpdateKind.CommentaryComplete:
                    type = AgentEventType.MessageCommentaryComplete;
                    payload = new JsonObject
                    {
                        ["message_id"] = messageId,
                        ["segment_id"] = update.SegmentId,
                        ["segment_index"] = update.Index,
                    };
                    break;

                case ProviderBlockUpdateKind.ToolDraft:
                    type = AgentEventType.ToolGenerating;
                    var preview = update.ToolDraft!;
                    payload = new JsonObject
                    {
                        ["message_id"] = messageId,
                        ["draft_call_id"] = update.DraftId,
                        ["tool_call_index"] = update.Index,
                        ["name"] = EventDisplayRedactor.Text(update.ToolName),
                        ["preview_kind"] = preview.Kind,
                        ["message"] = EventDisplayRedactor.Text(preview.Status),
                        ["argument_characters"] = update.ArgumentCharacters,
                        ["preview_truncated"] = preview.Truncated,
                        ["replace"] = true,
                    };
                    if (!string.IsNullOrWhiteSpace(update.ToolCallId))
                    {
                        payload["tool_call_id"] = EventDisplayRedactor.Text(update.ToolCallId);
                    }
                    if (!string.IsNullOrEmpty(preview.Text))
                    {
                        payload["arguments_preview"] = EventDisplayRedactor.Text(preview.Text);
                    }
                    if (!string.IsNullOrWhiteSpace(preview.TargetPath))
                    {
                        payload["path"] = EventDisplayRedactor.Text(preview.TargetPath);
                    }
                    break;

                default:
                    throw new ArgumentOutOfRangeException(nameof(update.Kind), update.Kind, null);
            }

            await PublishProviderAttemptEventAsync(
                    providerAttempt,
                    type,
                    payload,
                    cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static ProviderTurn ToProviderTurn(ProviderStreamCompletion completion)
    {
        var calls = completion.ToolCalls.Select(call => new AssembledToolCall(
            call.Index,
            call.Id,
            call.Name,
            call.RawArguments,
            call.DraftId));
        return new ProviderTurn(
            completion.Text,
            completion.Reasoning,
            completion.NativeReasoning,
            completion.FinishReason,
            completion.Usage,
            UniquifyToolCallIds(calls),
            completion.ThinkSegments,
            completion.ProviderStateItems,
            completion.HasNativeReasoning,
            completion.HasCommentary,
            completion.ReportedCost,
            completion.ApiCalls,
            completion.HasReportedUsage,
            completion.Failure);
    }

    private static JsonObject BuildStreamingTextPayload(
        string messageId,
        ResponsePreviewUpdate preview)
    {
        var payload = new JsonObject
        {
            ["message_id"] = messageId,
            ["delta"] = preview.Delta,
            ["replace"] = preview.ReplacesPrevious,
        };
        if (preview.ReplacesPrevious)
        {
            payload["text"] = preview.Text;
        }

        return payload;
    }

    private ValueTask PublishRouteDecisionAsync(
        AgentTurnLease turnLease,
        AdaptiveRouteDecision decision,
        CancellationToken cancellationToken)
    {
        var cost = decision.EstimatedCostUsd is { } amount
            ? $"${amount.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)}"
            : "cost unknown";
        var message = decision.IsSatisfied
            ? $"Route: {decision.ProviderId}/{decision.Model} · {decision.DataBoundary} · {cost} · "
              + $"~{decision.EstimatedLatencyMilliseconds} ms — {decision.Reason}"
            : $"Route blocked — {decision.Reason}";
        return PublishOptionalTurnEventAsync(
            turnLease,
            AgentEventType.StatusUpdate,
            new JsonObject
            {
                ["kind"] = "model_route",
                ["status"] = message,
                ["message"] = message,
                ["completed"] = true,
                ["blocked"] = !decision.IsSatisfied,
                ["decision_id"] = decision.DecisionId,
                ["provider"] = decision.ProviderId,
                ["model"] = decision.Model,
                ["data_boundary"] = decision.DataBoundary,
                ["reason"] = decision.Reason,
                ["estimated_cost"] = decision.EstimatedCostUsd?.ToString(
                    "0.####",
                    System.Globalization.CultureInfo.InvariantCulture),
                ["estimated_latency_ms"] = decision.EstimatedLatencyMilliseconds,
                ["fallback"] = decision.CloudFallbackUsed,
                ["user_override"] = decision.UserOverrideApplied,
            },
            cancellationToken);
    }

    private async ValueTask<bool> MoveNextWithStaleTimeoutAsync(
        IAsyncEnumerator<ModelStreamEvent> enumerator,
        TimeSpan staleTimeout,
        CancellationTokenSource streamCancellation)
    {
        var moveNext = enumerator.MoveNextAsync().AsTask();
        if (staleTimeout == Timeout.InfiniteTimeSpan)
        {
            return await moveNext.ConfigureAwait(false);
        }

        if (staleTimeout <= TimeSpan.Zero)
        {
            throw new InvalidOperationException("The provider stale timeout must be positive or infinite.");
        }

        try
        {
            return await moveNext.WaitAsync(staleTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            await CancelAndDrainProviderMoveNextAsync(moveNext, streamCancellation)
                .ConfigureAwait(false);
            throw new AgentStaleStreamException();
        }
    }

    private static async Task CancelAndDrainProviderMoveNextAsync(
        Task<bool> moveNext,
        CancellationTokenSource streamCancellation)
    {
        try
        {
            streamCancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            await moveNext.WaitAsync(AbandonedReadDrainTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            ObserveAbandonedProviderMoveNext(moveNext);
        }
        catch
        {
        }
    }

    private static readonly TimeSpan AbandonedReadDrainTimeout = TimeSpan.FromSeconds(5);

    private static void ObserveAbandonedProviderMoveNext(Task<bool> moveNext)
    {
        _ = moveNext.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task<IReadOnlyList<ModelMessage>> BuildRequestMessagesAsync(
        string systemPrompt,
        CancellationToken cancellationToken,
        AgentTurnLease? turnLease = null)
    {
        turnLease?.ThrowIfNotCurrent();
        var sessionId = turnLease?.SessionId ?? SessionId;
        var promptManifest = (_systemPromptComposer as ISystemPromptManifestProvider)
            ?.GetPromptManifest(sessionId);
        IReadOnlyList<ModelMessage> conversation;
        if (turnLease is null)
        {
            var records = await _sessionDb.GetMessagesAsync(
                sessionId,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            conversation = NormalizeConversationRoles(
                NormalizeToolCallPairs(
                    await ProjectMessageRecordsAsync(records, cancellationToken, turnLease)
                        .ConfigureAwait(false)));
        }
        else
        {
            RequestMessageProjectionCache? cache;
            lock (_requestMessageCacheGate)
            {
                cache = _requestMessageCache is
                {
                    SessionId: var cachedSession,
                    TurnGeneration: var cachedGeneration,
                } candidate
                        && string.Equals(cachedSession, sessionId, StringComparison.Ordinal)
                        && cachedGeneration == turnLease.Generation
                    ? candidate
                    : null;
            }

            if (cache is null)
            {
                var records = await _sessionDb.GetMessagesAsync(
                    sessionId,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                var projected = await ProjectMessageRecordsAsync(
                        records,
                        cancellationToken,
                        turnLease)
                    .ConfigureAwait(false);
                conversation = NormalizeConversationRoles(NormalizeToolCallPairs(projected));
                StoreRequestMessageCache(
                    sessionId,
                    turnLease.Generation,
                    records.LastOrDefault()?.Id ?? 0,
                    records.Count,
                    records.LastOrDefault()?.Role,
                    conversation);
            }
            else
            {
                var appendedRecords = await _sessionDb.GetMessagesAfterAsync(
                        sessionId,
                        cache.LastMessageId,
                        cancellationToken)
                    .ConfigureAwait(false);
                turnLease.ThrowIfNotCurrent();
                if (appendedRecords.Count == 0)
                {
                    conversation = cache.Messages;
                }
                else
                {
                    var appended = await ProjectMessageRecordsAsync(
                            appendedRecords,
                            cancellationToken,
                            turnLease)
                        .ConfigureAwait(false);
                    if (!CanAppendProjection(cache.Messages, appended))
                    {
                        var records = await _sessionDb.GetMessagesAsync(
                            sessionId,
                            cancellationToken: cancellationToken).ConfigureAwait(false);
                        var projected = await ProjectMessageRecordsAsync(
                                records,
                                cancellationToken,
                                turnLease)
                            .ConfigureAwait(false);
                        conversation = NormalizeConversationRoles(
                            NormalizeToolCallPairs(projected));
                        StoreRequestMessageCache(
                            sessionId,
                            turnLease.Generation,
                            records.LastOrDefault()?.Id ?? 0,
                            records.Count,
                            records.LastOrDefault()?.Role,
                            conversation);
                    }
                    else
                    {
                        var normalizedAppend = NormalizeConversationRoles(
                            NormalizeToolCallPairs(appended));
                        var combined = new List<ModelMessage>(
                            cache.Messages.Count + normalizedAppend.Count);
                        combined.AddRange(cache.Messages);
                        combined.AddRange(normalizedAppend);
                        conversation = combined.ToArray();
                        StoreRequestMessageCache(
                            sessionId,
                            turnLease.Generation,
                            appendedRecords[^1].Id,
                            cache.SourceMessageCount + appendedRecords.Count,
                            appendedRecords[^1].Role,
                            conversation);
                    }
                }
            }
        }

        turnLease?.ThrowIfNotCurrent();
        var messages = new List<ModelMessage>(conversation.Count + 1)
        {
            CreateSystemMessage(systemPrompt, promptManifest),
        };
        messages.AddRange(conversation);
        return messages;
    }

    private async Task<IReadOnlyList<ModelMessage>> ProjectMessageRecordsAsync(
        IReadOnlyList<MessageRecord> records,
        CancellationToken cancellationToken,
        AgentTurnLease? turnLease)
    {
        var messages = new List<ModelMessage>(records.Count);
        foreach (var record in records)
        {
            var attachments = MultimodalMessageCodec.ReadReplayReferences(record.CodexMessageItems);
            var replayContent = record.ApiContent ?? record.Content;
            var recordContent = record.Role == "tool" && replayContent is { } toolContent
                ? ToolResultContentLimiter.Limit(toolContent, MaxModelToolResultCharacters)
                : replayContent;
            var content = attachments.Count == 0
                ? recordContent is null ? null : JsonValue.Create(recordContent)
                : await MultimodalMessageCodec.BuildContentAsync(
                    recordContent,
                    attachments,
                    cancellationToken).ConfigureAwait(false);
            turnLease?.ThrowIfNotCurrent();
            messages.Add(new ModelMessage(record.Role, content)
            {
                ToolCallId = record.ToolCallId,
                Name = record.ToolName,
                ToolCalls = ParsePersistedToolCalls(record.ToolCalls),
                ReasoningContent = record.ReasoningContent,
                ProviderStateItems = ParsePersistedProviderStateItems(
                    record.CodexReasoningItems),
                IsCompressedSummary = ContextMetadata.IsCompressedSummary(
                    record.CodexMessageItems),
            });
        }

        return messages;
    }

    private static bool CanAppendProjection(
        IReadOnlyList<ModelMessage> cached,
        IReadOnlyList<ModelMessage> appended)
    {
        if (appended.Count == 0)
        {
            return true;
        }

        if (appended[0].Role == "tool"
            || appended.Any(message => message.IsCompressedSummary))
        {
            return false;
        }

        if (cached.Count == 0)
        {
            return true;
        }

        if (string.Equals(cached[^1].Role, appended[0].Role, StringComparison.Ordinal))
        {
            return false;
        }

        return cached[^1].Role != "assistant"
               || cached[^1].ToolCalls.Count == 0;
    }

    private void StoreRequestMessageCache(
        string sessionId,
        long turnGeneration,
        long lastMessageId,
        int sourceMessageCount,
        string? lastMessageRole,
        IReadOnlyList<ModelMessage> messages)
    {
        lock (_requestMessageCacheGate)
        {
            _requestMessageCache = new RequestMessageProjectionCache(
                sessionId,
                turnGeneration,
                lastMessageId,
                sourceMessageCount,
                lastMessageRole,
                messages.ToArray());
        }
    }

    private void InvalidateRequestMessageCache()
    {
        lock (_requestMessageCacheGate)
        {
            _requestMessageCache = null;
        }
    }

    private ContextUsageAnchorSnapshot? CreateContextUsageAnchorSnapshot(
        AgentTurnLease turnLease,
        string systemPrompt)
    {
        ArgumentNullException.ThrowIfNull(turnLease);
        ArgumentNullException.ThrowIfNull(systemPrompt);
        RequestMessageProjectionCache? cache;
        lock (_requestMessageCacheGate)
        {
            cache = _requestMessageCache is
            {
                SessionId: var cachedSession,
                TurnGeneration: var cachedGeneration,
            } candidate
                    && string.Equals(
                        cachedSession,
                        turnLease.SessionId,
                        StringComparison.Ordinal)
                    && cachedGeneration == turnLease.Generation
                ? candidate
                : null;
        }

        if (cache is null)
        {
            return null;
        }

        var toolCatalogFingerprint = (_tools as IToolCatalogSnapshotProvider)
            ?.GetCatalogSnapshotMetadata()
            .Fingerprint;
        if (string.IsNullOrWhiteSpace(toolCatalogFingerprint))
        {
            toolCatalogFingerprint = PromptComponentFingerprint.Compute(
                _tools.Schemas.Select(schema => schema.ToJsonString()));
        }

        return new ContextUsageAnchorSnapshot(
            turnLease.SessionId,
            cache.SourceMessageCount,
            cache.LastMessageId,
            cache.LastMessageRole,
            PromptComponentFingerprint.Compute([systemPrompt]),
            toolCatalogFingerprint,
            ActiveProvider,
            ActiveModel);
    }

    private static ModelMessage CreateSystemMessage(
        string systemPrompt,
        PromptManifest? manifest = null)
    {
        var message = ModelMessage.Text("system", systemPrompt);
        if (!systemPrompt.StartsWith(SystemPromptParts.StableBegin, StringComparison.Ordinal))
        {
            return message;
        }

        var stableEnd = systemPrompt.IndexOf(
            SystemPromptParts.StableEnd,
            SystemPromptParts.StableBegin.Length,
            StringComparison.Ordinal);
        if (stableEnd < 0)
        {
            return message;
        }

        return message with
        {
            CacheablePrefixLength = stableEnd + SystemPromptParts.StableEnd.Length,
            PromptManifest = manifest is not null
                             && string.Equals(
                                 manifest.RenderedPromptHash,
                                 PromptComponentFingerprint.Compute([systemPrompt]),
                                 StringComparison.Ordinal)
                ? manifest
                : null,
        };
    }

    internal static IReadOnlyList<ModelMessage> NormalizeToolCallPairs(
        IReadOnlyList<ModelMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var normalized = new List<ModelMessage>(messages.Count);
        for (var index = 0; index < messages.Count; index++)
        {
            var message = messages[index];
            if (message.Role == "tool")
            {
                continue;
            }

            if (message.Role != "assistant" || message.ToolCalls.Count == 0)
            {
                normalized.Add(message);
                continue;
            }

            var toolStart = index + 1;
            var toolEnd = toolStart;
            while (toolEnd < messages.Count && messages[toolEnd].Role == "tool")
            {
                toolEnd++;
            }

            var normalizedCalls = message.ToolCalls
                .Select(call => call with { Id = call.Id?.Trim() ?? string.Empty })
                .ToArray();
            var expectedIds = new HashSet<string>(StringComparer.Ordinal);
            var validCallIds = true;
            foreach (var call in normalizedCalls)
            {
                if (string.IsNullOrWhiteSpace(call.Id) || !expectedIds.Add(call.Id))
                {
                    validCallIds = false;
                }
            }

            var outputsById = new Dictionary<string, ModelMessage>(StringComparer.Ordinal);
            for (var toolIndex = toolStart; toolIndex < toolEnd; toolIndex++)
            {
                var output = messages[toolIndex];
                var outputId = output.ToolCallId?.Trim();
                if (!string.IsNullOrWhiteSpace(outputId)
                    && expectedIds.Contains(outputId)
                    && !outputsById.ContainsKey(outputId))
                {
                    outputsById.Add(
                        outputId,
                        string.Equals(outputId, output.ToolCallId, StringComparison.Ordinal)
                            ? output
                            : output with { ToolCallId = outputId });
                }
            }

            if (validCallIds && outputsById.Count > 0)
            {
                var answeredCalls = normalizedCalls
                    .Where(call => outputsById.ContainsKey(call.Id))
                    .ToArray();
                var callsUnchanged = answeredCalls.Length == message.ToolCalls.Count
                                     && answeredCalls.SequenceEqual(message.ToolCalls);
                normalized.Add(callsUnchanged
                    ? message
                    : message with { ToolCalls = answeredCalls });
                foreach (var call in answeredCalls)
                {
                    normalized.Add(outputsById[call.Id]);
                }
            }
            else if (HasVisibleContent(message.Content)
                     || message.ReasoningContent is not null
                     || message.ProviderStateItems.Count > 0)
            {
                normalized.Add(message with { ToolCalls = Array.Empty<ModelToolCall>() });
            }

            index = toolEnd - 1;
        }

        return normalized;
    }

    private async Task RetireRejectedImageReplayAsync(
        AgentTurnLease turnLease,
        CancellationToken cancellationToken)
    {
        RequestMessageProjectionCache? cache;
        lock (_requestMessageCacheGate)
        {
            cache = _requestMessageCache is
            {
                SessionId: var cachedSession,
                TurnGeneration: var cachedGeneration,
            } candidate
                    && string.Equals(
                        cachedSession,
                        turnLease.SessionId,
                        StringComparison.Ordinal)
                    && cachedGeneration == turnLease.Generation
                ? candidate
                : null;
        }

        if (cache is null || cache.LastMessageId <= 0)
        {
            return;
        }

        turnLease.ThrowIfNotCurrent();
        try
        {
            var retired = await _sessionDb.RetireImageReplayAsync(
                    turnLease.SessionId,
                    cache.LastMessageId,
                    cancellationToken)
                .ConfigureAwait(false);
            if (retired <= 0)
            {
                return;
            }

            InvalidateRequestMessageCache();
            _contextEngine.InvalidateUsageAnchor();
            _telemetry?.RecordEvent(
                StandardEventKind.Provider,
                "provider.image_replay",
                "retired",
                sessionId: turnLease.SessionId,
                attributes: new Dictionary<string, object?>
                {
                    ["messages"] = retired,
                });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            turnLease.ThrowIfNotCurrent();
            _telemetry?.RecordEvent(
                StandardEventKind.Provider,
                "provider.image_replay",
                "retire_failed",
                sessionId: turnLease.SessionId,
                attributes: new Dictionary<string, object?>
                {
                    ["failure_type"] = exception.GetType().Name,
                });
        }

        turnLease.ThrowIfNotCurrent();
    }

    internal static IReadOnlyList<ModelMessage> NormalizeConversationRoles(
        IReadOnlyList<ModelMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var normalized = new List<ModelMessage>(messages.Count);
        foreach (var message in messages)
        {
            if (normalized.Count > 0
                && IsCompactionAnchorRun(normalized)
                && CanMergePlainUserMessages(normalized[^1], message)
                && TryReadMessageText(normalized[^1].Content, out var previousText)
                && TryReadMessageText(message.Content, out var currentText))
            {
                normalized[^1] = normalized[^1] with
                {
                    Content = JsonValue.Create(previousText + "\n\n" + currentText),
                };
                continue;
            }

            normalized.Add(message);
        }

        return normalized;
    }

    private static bool IsCompactionAnchorRun(IReadOnlyList<ModelMessage> normalized)
    {
        if (normalized[^1].IsCompressedSummary)
        {
            return true;
        }

        return normalized.Count >= 2 && normalized[^2].IsCompressedSummary;
    }

    private static bool CanMergePlainUserMessages(ModelMessage left, ModelMessage right)
        => left.Role == "user"
           && right.Role == "user"
           && left.ToolCalls.Count == 0
           && right.ToolCalls.Count == 0
           && string.IsNullOrWhiteSpace(left.ToolCallId)
           && string.IsNullOrWhiteSpace(right.ToolCallId)
           && left.ReasoningContent is null
           && right.ReasoningContent is null
           && left.ProviderStateItems.Count == 0
           && right.ProviderStateItems.Count == 0
           && string.Equals(left.Name, right.Name, StringComparison.Ordinal);

    private static bool TryReadMessageText(JsonNode? content, out string text)
    {
        if (content is JsonValue value && value.TryGetValue<string>(out var result))
        {
            text = result;
            return true;
        }

        text = string.Empty;
        return false;
    }

    private static bool HasVisibleContent(JsonNode? content)
    {
        if (content is null)
        {
            return false;
        }

        return content is not JsonValue value
               || !value.TryGetValue<string>(out var text)
               || !string.IsNullOrWhiteSpace(text);
    }

    private async Task<long> PersistAssistantToolCallAsync(
        AgentTurnLease turnLease,
        ProviderTurn providerResponse,
        string turnId,
        CancellationToken cancellationToken)
    {
        var serialized = new JsonArray();
        foreach (var call in providerResponse.ToolCalls)
        {
            serialized.Add(new JsonObject
            {
                ["id"] = call.Id,
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = call.Name,
                    ["arguments"] = call.RawArguments,
                },
            });
        }

        ThrowIfTurnUnavailable(turnLease, cancellationToken);
        var messageRowId = await _sessionDb.AppendMessageWithTranscriptEventAsync(
            new MessageDraft
            {
                SessionId = turnLease.SessionId,
                Role = "assistant",
                Content = EmptyToNull(providerResponse.Text),
                ToolCalls = serialized.ToJsonString(),
                FinishReason = providerResponse.FinishReason,
                Reasoning = EmptyToNull(providerResponse.Reasoning),
                ReasoningContent = providerResponse.HasNativeReasoning
                    ? providerResponse.NativeReasoning
                    : null,
                ReasoningDetails = ThinkMarkupParser.SerializeDetails(
                    providerResponse.NativeReasoning,
                    providerResponse.ThinkSegments),
                CodexReasoningItems = SerializeProviderStateItems(
                    providerResponse.ProviderStateItems),
            },
            rowId => new SemanticTranscriptEventDraft
            {
                SessionId = turnLease.SessionId,
                EventKey = SemanticTranscriptEventKey.Create(
                    SemanticTranscriptEventKind.AssistantToolCallsCommitted,
                    turnId + ":" + rowId.ToString(
                        System.Globalization.CultureInfo.InvariantCulture)),
                Kind = SemanticTranscriptEventKind.AssistantToolCallsCommitted,
                TurnId = turnId,
                MessageRowId = rowId,
                Payload = new JsonObject
                {
                    ["tool_call_count"] = providerResponse.ToolCalls.Count,
                    ["tool_call_ids"] = new JsonArray(
                        providerResponse.ToolCalls
                            .Select(call => (JsonNode?)call.Id)
                            .ToArray()),
                },
            },
            cancellationToken).ConfigureAwait(false);
        return messageRowId;
    }

    private async Task<ReplayRiskBand> ExecuteToolsAsync(
        AgentTurnLease turnLease,
        IReadOnlyList<AssembledToolCall> calls,
        int iteration,
        string turnId,
        long assistantMessageRowId,
        ReplayCaptureHandle? replayHandle,
        ToolLoopGuard toolLoopGuard,
        CancellationToken cancellationToken)
    {
        var initialWorkingDirectory = await ResolveSessionWorkingDirectoryAsync(
            turnLease.SessionId,
            cancellationToken).ConfigureAwait(false);
        var toolSchemas = _tools.Schemas;
        var invocations = calls
            .Select(call => CreateToolInvocation(
                turnLease,
                call,
                iteration,
                turnId,
                assistantMessageRowId,
                initialWorkingDirectory,
                toolSchemas))
            .ToArray();
        var segments = PlanToolExecutionSegments(invocations);
        var replayRisk = ReplayRiskBand.Low;
        foreach (var segment in segments)
        {
            ThrowIfTurnUnavailable(turnLease, cancellationToken);
            if (!segment.Parallel)
            {
                foreach (var invocation in segment.Calls)
                {
                    var currentInvocation = await RefreshWorkingDirectoryAsync(
                        turnLease,
                        invocation,
                        cancellationToken).ConfigureAwait(false);
                    ToolResult? preflightResult;
                    try
                    {
                        preflightResult = toolLoopGuard.BeforeCall(currentInvocation)
                            ?? await PrepareToolInvocationAsync(
                                turnLease,
                                currentInvocation,
                                cancellationToken).ConfigureAwait(false);
                        await PublishToolStartAsync(turnLease, currentInvocation, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch
                    {
                        await ReleaseToolInvocationAsync(currentInvocation).ConfigureAwait(false);
                        throw;
                    }
                    var outcome = await ExecuteToolInvocationAsync(
                        turnLease,
                        currentInvocation,
                        preflightResult,
                        limiter: null,
                        cancellationToken).ConfigureAwait(false);
                    var result = await FinalizeToolInvocationAsync(
                            turnLease,
                            outcome,
                            toolLoopGuard,
                            cancellationToken)
                        .ConfigureAwait(false);
                    result = ApplyPendingSteer(result);
                    replayRisk = MaxReplayRisk(
                        replayRisk,
                        await PersistAndProjectToolResultAsync(
                                turnLease,
                                result,
                                replayHandle,
                                cancellationToken)
                            .ConfigureAwait(false));
                }

                continue;
            }

            using var limiter = new SemaphoreSlim(
                Math.Min(MaxParallelToolWorkers, segment.Calls.Count));
            using var segmentCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var segmentToken = segmentCancellation.Token;
            var pending = new List<Task<ToolExecutionOutcome>>(segment.Calls.Count);
            var segmentWorkingDirectory = await ResolveSessionWorkingDirectoryAsync(
                turnLease.SessionId,
                cancellationToken).ConfigureAwait(false);
            try
            {
                foreach (var invocation in segment.Calls)
                {
                    var currentInvocation = WithWorkingDirectory(invocation, segmentWorkingDirectory);
                    await limiter.WaitAsync(segmentToken).ConfigureAwait(false);
                    try
                    {
                        var preflightResult = toolLoopGuard.BeforeCall(currentInvocation)
                            ?? await PrepareToolInvocationAsync(turnLease, currentInvocation, segmentToken).ConfigureAwait(false);
                        await PublishToolStartAsync(turnLease, currentInvocation, segmentToken).ConfigureAwait(false);
                        pending.Add(ExecuteToolInvocationAsync(
                            turnLease, currentInvocation, preflightResult, limiter, segmentToken,
                            limiterAlreadyEntered: true));
                    }
                    catch
                    {
                        await ReleaseToolInvocationAsync(currentInvocation).ConfigureAwait(false);
                        limiter.Release();
                        throw;
                    }
                }
            }
            catch
            {
                try { await segmentCancellation.CancelAsync().ConfigureAwait(false); }
                catch (AggregateException) { }
                try { await Task.WhenAll(pending).ConfigureAwait(false); }
                catch { }
                throw;
            }

            var outcomes = await Task.WhenAll(pending).ConfigureAwait(false);
            var results = new List<PersistedToolResult>(outcomes.Length);
            foreach (var outcome in outcomes)
            {
                results.Add(await FinalizeToolInvocationAsync(
                    turnLease,
                    outcome,
                    toolLoopGuard,
                    cancellationToken).ConfigureAwait(false));
            }

            var steer = DrainSteer();
            if (steer is not null && results.Count > 0)
            {
                var last = results[^1];
                results[^1] = last with
                {
                    Result = last.Result with
                    {
                        Content = last.Result.Content + FormatSteerMarker(steer),
                    },
                };
            }
            else if (steer is not null)
            {
                RestoreSteer(steer);
            }

            foreach (var result in results)
            {
                replayRisk = MaxReplayRisk(
                    replayRisk,
                    await PersistAndProjectToolResultAsync(
                            turnLease,
                            result,
                            replayHandle,
                            cancellationToken)
                        .ConfigureAwait(false));
            }
        }

        return replayRisk;
    }

    private PersistedToolResult ApplyPendingSteer(PersistedToolResult item)
    {
        var steer = DrainSteer();
        return steer is null
            ? item
            : item with
            {
                Result = item.Result with
                {
                    Content = item.Result.Content + FormatSteerMarker(steer),
                },
            };
    }

    private async Task<ReplayRiskBand> PersistAndProjectToolResultAsync(
        AgentTurnLease turnLease,
        PersistedToolResult item,
        ReplayCaptureHandle? replayHandle,
        CancellationToken cancellationToken)
    {
        ThrowIfTurnUnavailable(turnLease, cancellationToken);
        var toolMessageId = await _sessionDb.AppendMessageWithTranscriptEventAsync(
            new MessageDraft
            {
                SessionId = turnLease.SessionId,
                Role = "tool",
                Content = item.Result.Content,
                ToolCallId = item.Call.Id,
                ToolName = item.Call.Name,
                EffectDisposition = item.Result.IsError ? "error" : "success",
            },
            rowId => new SemanticTranscriptEventDraft
            {
                SessionId = turnLease.SessionId,
                EventKey = SemanticTranscriptEventKey.CreateTool(
                    SemanticTranscriptEventKind.ToolResultCommitted,
                    item.InvocationTurnId, item.Call.Id, item.AssistantMessageRowId),
                Kind = SemanticTranscriptEventKind.ToolResultCommitted,
                TurnId = item.InvocationTurnId,
                ToolCallId = item.Call.Id,
                MessageRowId = rowId,
                ParentMessageRowId = item.AssistantMessageRowId,
                Payload = new JsonObject
                {
                    ["message_id"] = item.InvocationTurnId,
                    ["message_row_id"] = rowId,
                    ["assistant_message_row_id"] = item.AssistantMessageRowId,
                    ["tool_call_id"] = item.Call.Id,
                    ["name"] = item.Call.Name,
                    ["is_error"] = item.Result.IsError,
                    ["content_hash"] = ReplayPrivacy.Hash(item.Result.Content),
                    ["outcome"] = item.Result.IsError ? "error" : "success",
                },
            },
            cancellationToken).ConfigureAwait(false);
        var itemRisk = ResolveReplayRisk(item.Result);
        if (replayHandle is not null)
        {
            var outputHash = ReplayPrivacy.Hash(item.Result.Content);
            var fixtureHash = item.Result.TrustEnvelope?.Lineage.ContentHash;
            if (string.IsNullOrWhiteSpace(fixtureHash)
                || fixtureHash.Length is < 32 or > 128
                || fixtureHash.Any(character => !Uri.IsHexDigit(character)))
            {
                fixtureHash = outputHash;
            }

            await _sessionDb.RecordReplayToolAsync(
                    replayHandle,
                    new ReplayToolCapture
                    {
                        ToolName = item.Call.Name,
                        InputHash = ReplayPrivacy.Hash(item.Call.RawArguments),
                        OutputHash = outputHash,
                        PolicyDecision = item.PolicyDecision,
                        PolicyHash = ResolveReplayPolicyHash(),
                        ExternalFixtureHash = fixtureHash,
                        ToolMessageId = toolMessageId,
                        LatencyMilliseconds = item.DurationMilliseconds,
                        Risk = itemRisk,
                        Success = !item.Result.IsError,
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }

        await ProjectToolResultAsync(
                turnLease,
                item,
                toolMessageId,
                cancellationToken)
            .ConfigureAwait(false);
        return itemRisk;
    }

    private ToolInvocation CreateToolInvocation(
        AgentTurnLease turnLease,
        AssembledToolCall assembled,
        int iteration,
        string turnId,
        long assistantMessageRowId,
        string workingDirectory,
        IReadOnlyList<JsonObject> toolSchemas)
    {
        var argumentsValid = TryParseArguments(assembled.RawArguments, out var arguments);
        if (argumentsValid
            && arguments is not null
            && !string.IsNullOrWhiteSpace(assembled.Name))
        {
            arguments = ToolSchemaWireSanitizer.RestoreArguments(
                assembled.Name,
                arguments,
                toolSchemas);
        }

        var executionProfile = _executionBroker.ResolveProfile(_options.ExecutionProfileId);
        var workspaceRoot = ResolveInvocationWorkspaceRoot(arguments, workingDirectory);
        var executionContext = new ToolExecutionContext(
            turnLease.SessionId,
            workingDirectory,
            iteration,
            _options.IsCron,
            executionProfile.Id,
            executionProfile.Capabilities,
            workspaceRoot,
            _options.SafetyTwinPolicyAuthorized,
            _options.RequireExplicitMutationApproval,
            turnId);
        var toolCall = !string.IsNullOrWhiteSpace(assembled.Name) && argumentsValid
            ? new ToolCall(
                assembled.Id,
                assembled.Name,
                arguments!,
                assembled.RawArguments)
            : null;
        return new ToolInvocation(
            assembled,
            argumentsValid,
            arguments,
            toolCall,
            executionContext,
            turnId,
            assistantMessageRowId);
    }

    private async Task<ToolInvocation> RefreshWorkingDirectoryAsync(
        AgentTurnLease turnLease,
        ToolInvocation invocation,
        CancellationToken cancellationToken)
    {
        var workingDirectory = await ResolveSessionWorkingDirectoryAsync(
            turnLease.SessionId,
            cancellationToken).ConfigureAwait(false);
        return WithWorkingDirectory(invocation, workingDirectory);
    }

    private ToolInvocation WithWorkingDirectory(
        ToolInvocation invocation,
        string workingDirectory)
        => invocation with
        {
            Context = invocation.Context with
            {
                WorkingDirectory = workingDirectory,
                WorkspaceRoot = ResolveInvocationWorkspaceRoot(
                    invocation.Arguments,
                    workingDirectory),
            },
        };

    private string ResolveInvocationWorkspaceRoot(
        JsonObject? arguments,
        string workingDirectory)
    {
        string[] roots;
        lock (_gate)
        {
            roots = _workspaceRoots;
        }

        if (roots.Length == 0)
        {
            return NormalizeWorkspaceRoot(_options.WorkspaceRoot ?? _options.WorkingDirectory);
        }

        var argumentRoot = ResolveArgumentWorkspaceRoot(arguments, workingDirectory, roots);
        if (argumentRoot is not null)
        {
            return argumentRoot;
        }

        var normalizedWorkingDirectory = TryNormalizeWorkspacePath(workingDirectory);
        return normalizedWorkingDirectory is null
            ? roots[0]
            : roots
                .Where(root => IsWithinWorkspaceRoot(normalizedWorkingDirectory, root))
                .OrderByDescending(root => root.Length)
                .FirstOrDefault()
              ?? roots[0];
    }

    private static string? ResolveArgumentWorkspaceRoot(
        JsonObject? arguments,
        string workingDirectory,
        IReadOnlyList<string> roots)
    {
        if (arguments is null || arguments.Count == 0)
        {
            return null;
        }

        string? selected = null;
        foreach (var pair in arguments)
        {
            if (!IsWorkspacePathArgument(pair.Key)
                || pair.Value is not JsonValue value
                || !value.TryGetValue<string>(out var rawPath)
                || string.IsNullOrWhiteSpace(rawPath))
            {
                continue;
            }

            var path = TryNormalizeWorkspacePathArgument(
                pair.Key,
                rawPath,
                workingDirectory);
            if (path is null)
            {
                continue;
            }

            var containingRoot = roots
                .Where(root => IsWithinWorkspaceRoot(path, root))
                .OrderByDescending(root => root.Length)
                .FirstOrDefault();
            if (containingRoot is null)
            {
                continue;
            }

            if (selected is not null && !WorkspacePathsEqual(selected, containingRoot))
            {
                return null;
            }

            selected = containingRoot;
        }

        return selected;
    }

    private static bool IsWorkspacePathArgument(string name)
        => name.Equals("path", StringComparison.OrdinalIgnoreCase)
           || name.Equals("file_path", StringComparison.OrdinalIgnoreCase)
           || name.Equals("source_path", StringComparison.OrdinalIgnoreCase)
           || name.Equals("destination_path", StringComparison.OrdinalIgnoreCase)
           || name.Equals("target_path", StringComparison.OrdinalIgnoreCase)
           || name.Equals("directory", StringComparison.OrdinalIgnoreCase)
           || name.Equals("working_directory", StringComparison.OrdinalIgnoreCase)
           || name.Equals("cwd", StringComparison.OrdinalIgnoreCase)
           || name.Equals("folder", StringComparison.OrdinalIgnoreCase)
           || name.Equals("url", StringComparison.OrdinalIgnoreCase);

    private static string? TryNormalizeWorkspacePathArgument(
        string name,
        string value,
        string workingDirectory)
    {
        if (name.Equals("url", StringComparison.OrdinalIgnoreCase))
        {
            return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.IsFile
                ? TryNormalizeWorkspacePath(uri.LocalPath, workingDirectory)
                : null;
        }

        return TryNormalizeWorkspacePath(value, workingDirectory);
    }

    private static string NormalizeWorkspaceRoot(string path)
        => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static string? TryNormalizeWorkspacePath(
        string path,
        string? workingDirectory = null)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(string.IsNullOrWhiteSpace(workingDirectory)
                ? Path.GetFullPath(path)
                : Path.GetFullPath(path, workingDirectory));
        }
        catch (Exception exception) when (
            exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static bool IsWithinWorkspaceRoot(string candidate, string root)
    {
        if (WorkspacePathsEqual(candidate, root))
        {
            return true;
        }

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return candidate.Length > root.Length
               && candidate.StartsWith(root, comparison)
               && candidate[root.Length] is '/' or '\\';
    }

    private static bool WorkspacePathsEqual(string first, string second)
        => string.Equals(
            first,
            second,
            OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal);

    private IReadOnlyList<ToolExecutionSegment> PlanToolExecutionSegments(
        IReadOnlyList<ToolInvocation> invocations)
    {
        if (invocations.Count == 0)
        {
            return Array.Empty<ToolExecutionSegment>();
        }

        if (_tools is not IToolParallelismDispatcher parallelism || invocations.Count == 1)
        {
            return [new ToolExecutionSegment(false, invocations)];
        }

        var rawSegments = new List<(bool Parallel, List<ToolInvocation> Calls)>();
        var currentParallel = new List<ToolInvocation>();
        var reservedPaths = new List<string>();

        void CloseParallel()
        {
            if (currentParallel.Count == 0)
            {
                return;
            }

            rawSegments.Add((true, currentParallel));
            currentParallel = [];
            reservedPaths = [];
        }

        void AddSequential(ToolInvocation invocation)
        {
            CloseParallel();
            if (rawSegments.Count > 0 && !rawSegments[^1].Parallel)
            {
                rawSegments[^1].Calls.Add(invocation);
                return;
            }

            rawSegments.Add((false, [invocation]));
        }

        foreach (var invocation in invocations)
        {
            if (invocation.ToolCall is null)
            {
                AddSequential(invocation);
                continue;
            }

            ToolParallelismDecision decision;
            try
            {
                decision = parallelism.GetParallelism(
                        invocation.ToolCall,
                        invocation.Context)
                    ?? ToolParallelismDecision.Sequential;
            }
            catch
            {
                decision = ToolParallelismDecision.Sequential;
            }

            if (decision.Kind == ToolParallelismKind.PathScoped)
            {
                var path = ResolveParallelScope(decision.Scope, invocation.Context.WorkingDirectory);
                if (path is null)
                {
                    AddSequential(invocation);
                    continue;
                }

                if (reservedPaths.Any(existing => ParallelPathsOverlap(path, existing)))
                {
                    CloseParallel();
                }

                reservedPaths.Add(path);
                currentParallel.Add(invocation);
                continue;
            }

            if (decision.Kind == ToolParallelismKind.ParallelSafe)
            {
                currentParallel.Add(invocation);
                continue;
            }

            AddSequential(invocation);
        }

        CloseParallel();

        var normalized = new List<ToolExecutionSegment>(rawSegments.Count);
        foreach (var (parallel, segmentCalls) in rawSegments)
        {
            var executeInParallel = parallel && segmentCalls.Count > 1;
            if (!executeInParallel
                && normalized.Count > 0
                && !normalized[^1].Parallel)
            {
                normalized[^1] = new ToolExecutionSegment(
                    false,
                    normalized[^1].Calls.Concat(segmentCalls).ToArray());
                continue;
            }

            normalized.Add(new ToolExecutionSegment(executeInParallel, segmentCalls));
        }

        return normalized;
    }

    private static string? ResolveParallelScope(string? rawScope, string workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(rawScope))
        {
            return null;
        }

        try
        {
            var scope = rawScope.Trim();
            if (scope == "~"
                || scope.StartsWith("~/", StringComparison.Ordinal)
                || scope.StartsWith("~\\", StringComparison.Ordinal))
            {
                var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (string.IsNullOrWhiteSpace(userProfile))
                {
                    return null;
                }

                scope = scope.Length == 1
                    ? userProfile
                    : Path.Combine(userProfile, scope[2..]);
            }
            else if (scope.StartsWith('~'))
            {
                return null;
            }

            var resolved = Path.IsPathFullyQualified(scope)
                ? Path.GetFullPath(scope)
                : Path.GetFullPath(scope, Path.GetFullPath(workingDirectory));
            return resolved.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        }
        catch (Exception exception) when (
            exception is ArgumentException
                or NotSupportedException
                or IOException)
        {
            return null;
        }
    }

    private static bool ParallelPathsOverlap(string left, string right)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (string.Equals(left, right, comparison))
        {
            return true;
        }

        return IsPathWithin(left, right, comparison)
               || IsPathWithin(right, left, comparison);
    }

    private static bool IsPathWithin(
        string candidate,
        string parent,
        StringComparison comparison)
    {
        var prefix = Path.EndsInDirectorySeparator(parent)
            ? parent
            : parent + Path.DirectorySeparatorChar;
        return candidate.StartsWith(prefix, comparison);
    }

    private async Task<ToolResult?> PrepareToolInvocationAsync(
        AgentTurnLease turnLease,
        ToolInvocation invocation,
        CancellationToken cancellationToken)
    {
        if (invocation.ToolCall is { } call && _options.InteractionProfile?.Invoke() is { } profile && !profile.AllowsTool(call.Name))
            return new ToolResult("This tool is unavailable while plan or read-only mode is active. Change the conversation mode before executing mutations.", IsError: true);

        if (invocation.ToolCall is null || _tools is not IToolPreflightDispatcher preflight)
        {
            return null;
        }

        try
        {
            ThrowIfTurnUnavailable(turnLease, cancellationToken);
            var result = await preflight.PrepareAsync(
                invocation.ToolCall,
                invocation.Context,
                cancellationToken).ConfigureAwait(false);
            ThrowIfTurnUnavailable(turnLease, cancellationToken);
            return result;
        }
        catch (OperationCanceledException)
        {
            await ReleaseToolInvocationAsync(invocation).ConfigureAwait(false);
            throw;
        }
        catch
        {
            await ReleaseToolInvocationAsync(invocation).ConfigureAwait(false);
            return new ToolResult("Tool preflight failed.", IsError: true);
        }
    }

    private async ValueTask PublishToolStartAsync(
        AgentTurnLease turnLease,
        ToolInvocation invocation,
        CancellationToken cancellationToken)
    {
        await _activity.TouchAsync(
                $"executing tool: {invocation.Call.Name}",
                SessionActivityProvenance.Unknown,
                cancellationToken)
            .ConfigureAwait(false);
        await PublishTurnEventAsync(
            turnLease,
            AgentEventType.ToolStart,
            new JsonObject
            {
                ["message_id"] = invocation.TurnId,
                ["assistant_message_row_id"] = invocation.AssistantMessageRowId,
                ["tool_call_id"] = invocation.Call.Id,
                ["draft_call_id"] = invocation.Call.DraftId,
                ["tool_call_index"] = invocation.Call.Index,
                ["name"] = EventDisplayRedactor.Text(invocation.Call.Name),
                ["arguments"] = ToolArgumentDisplayRedactor.Redact(
                    invocation.Call.Name,
                    invocation.ArgumentsValid ? invocation.Arguments : null,
                    invocation.Call.RawArguments),
            },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<ToolExecutionOutcome> ExecuteToolInvocationAsync(
        AgentTurnLease turnLease,
        ToolInvocation invocation,
        ToolResult? preflightResult,
        SemaphoreSlim? limiter,
        CancellationToken cancellationToken,
        bool limiterAlreadyEntered = false)
    {
        var entered = limiterAlreadyEntered;
        using var toolSpan = _telemetry?.StartSpan(
            StandardEventKind.Tool,
            "tool.execute",
            turnLease.SessionId,
            new Dictionary<string, object?>
            {
                ["tool.id"] = invocation.Call.Id,
                ["tool.name"] = invocation.Call.Name,
                ["attempt.number"] = invocation.Context.Iteration,
            });
        var stopwatch = Stopwatch.StartNew();
        using var progressCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken);
        var activityProgress = PulseActivityAsync(
            $"executing tool: {invocation.Call.Name}",
            SessionActivityProvenance.Unknown,
            progressCancellation.Token);
        ToolResult result;
        try
        {
            ThrowIfTurnUnavailable(turnLease, cancellationToken);
            if (limiterAlreadyEntered && limiter is null)
            {
                throw new ArgumentException(
                    "An entered parallel limiter must be supplied.",
                    nameof(limiter));
            }

            if (!entered && preflightResult is null && limiter is not null)
            {
                await limiter.WaitAsync(cancellationToken).ConfigureAwait(false);
                entered = true;
            }

            if (string.IsNullOrWhiteSpace(invocation.Call.Name))
            {
                result = new ToolResult("Tool call did not include a name.", IsError: true);
            }
            else if (!invocation.ArgumentsValid)
            {
                result = new ToolResult("Tool arguments were not valid JSON.", IsError: true);
            }
            else if (preflightResult is not null)
            {
                result = preflightResult;
            }
            else if (_options.InteractionProfile?.Invoke() is { } profile && !profile.AllowsTool(invocation.Call.Name))
            {
                result = new ToolResult("This tool is blocked by the current conversation's plan/read-only mode.", IsError: true);
            }
            else
            {
                try
                {
                    result = await _tools.ExecuteAsync(
                        invocation.ToolCall!,
                        invocation.Context,
                        cancellationToken).ConfigureAwait(false);
                    ThrowIfTurnUnavailable(turnLease, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    result = new ToolResult("Tool execution failed.", IsError: true);
                }
            }
        }
        catch (Exception exception)
        {
            toolSpan?.Fail(exception);
            throw;
        }
        finally
        {
            progressCancellation.Cancel();
            await ObserveActivityPulseAsync(activityProgress).ConfigureAwait(false);
            stopwatch.Stop();
            await ReleaseToolInvocationAsync(invocation).ConfigureAwait(false);
            if (entered)
            {
                limiter!.Release();
            }
        }

        toolSpan?.SetOutcome(result.IsError ? "error" : "ok");
        var policyDecision = preflightResult is null
            ? "allow"
            : preflightResult.IsError
                ? "deny_or_block"
                : "recorded_preflight";
        return new ToolExecutionOutcome(
            invocation,
            result,
            stopwatch.ElapsedMilliseconds,
            policyDecision);
    }

    private async ValueTask ReleaseToolInvocationAsync(ToolInvocation invocation)
    {
        if (invocation.ToolCall is null || _tools is not IToolPreflightDispatcher preflight)
        {
            return;
        }

        try
        {
            await preflight.ReleaseAsync(invocation.ToolCall, invocation.Context)
                .ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private async Task<PersistedToolResult> FinalizeToolInvocationAsync(
        AgentTurnLease turnLease,
        ToolExecutionOutcome outcome,
        ToolLoopGuard toolLoopGuard,
        CancellationToken cancellationToken)
    {
        var invocation = outcome.Invocation;
        var result = ToolOutputTrustPipeline.Apply(invocation.Call.Name, outcome.Result);
        result = ApplyToolLoopObservation(
            result,
            toolLoopGuard.Observe(
                invocation,
                result.ArtifactContent ?? result.Content,
                result.IsError));
        result = ApplySkillCreationReminder(result, invocation, toolLoopGuard);
        var toolBudget = Math.Clamp(_contextEngine.ThresholdTokens / 2, 1_000, 100_000);
        result = ToolResultContentLimiter.Apply(result, toolBudget);
        result = await RetainCompleteToolResultAsync(
                turnLease.SessionId,
                invocation.Call,
                result,
                cancellationToken)
            .ConfigureAwait(false);
        toolLoopGuard.RecordArtifact(invocation.Call.Id, result.EventPayload);
        return new PersistedToolResult(
            invocation.Call,
            result,
            outcome.DurationMilliseconds,
            outcome.PolicyDecision,
            invocation.TurnId,
            invocation.AssistantMessageRowId);
    }

    private async Task ProjectToolResultAsync(
        AgentTurnLease turnLease,
        PersistedToolResult item,
        long toolMessageRowId,
        CancellationToken cancellationToken)
    {
        var payload = new JsonObject
        {
            ["message_id"] = item.InvocationTurnId,
            ["message_row_id"] = toolMessageRowId,
            ["assistant_message_row_id"] = item.AssistantMessageRowId,
            ["tool_call_id"] = item.Call.Id,
            ["name"] = EventDisplayRedactor.Text(item.Call.Name),
            ["result"] = EventDisplayRedactor.Text(item.Result.Content),
            ["is_error"] = item.Result.IsError,
            ["duration_ms"] = item.DurationMilliseconds,
        };
        if (item.Result.EventPayload is not null)
        {
            foreach (var pair in item.Result.EventPayload)
            {
                if (!payload.ContainsKey(pair.Key))
                {
                    payload[pair.Key] = EventDisplayRedactor.Node(pair.Value);
                }
            }
        }
        if (item.Result.TrustEnvelope is { } trustEnvelope)
        {
            payload["trust"] = new JsonObject
            {
                ["source_kind"] = trustEnvelope.Lineage.SourceKind,
                ["source_id"] = trustEnvelope.Lineage.SourceId,
                ["content_hash"] = trustEnvelope.Lineage.ContentHash,
                ["trust_level"] = trustEnvelope.Lineage.Trust.ToString(),
                ["data_classification"] = trustEnvelope.DataClassification,
                ["taint"] = new JsonArray(
                    trustEnvelope.TaintLabels.Select(label => (JsonNode?)label).ToArray()),
                ["scanner_findings"] = new JsonArray(
                    trustEnvelope.ScannerFindings.Select(finding => (JsonNode?)finding).ToArray()),
            };
        }

        await PublishTurnEventAsync(
            turnLease,
            AgentEventType.ToolComplete,
            payload,
            cancellationToken).ConfigureAwait(false);
        if (string.Equals(item.Call.Name, "todo", StringComparison.Ordinal)
            && payload["todos"] is JsonArray
            && payload["revision"] is not null)
        {
            await PublishTurnEventAsync(
                turnLease,
                AgentEventType.TodoUpdated,
                new JsonObject
                {
                    ["todos"] = payload["todos"]!.DeepClone(),
                    ["revision"] = payload["revision"]!.DeepClone(),
                },
                cancellationToken).ConfigureAwait(false);
        }
        await _activity.TouchAsync(
                $"tool completed: {item.Call.Name}",
                SessionActivityProvenance.Unknown,
                cancellationToken)
            .ConfigureAwait(false);
        if (item.Result.OutputRisk is { Risk: not "low" } outputRisk)
        {
            await PublishTurnEventAsync(
                turnLease,
                AgentEventType.ToolOutputRisk,
                new JsonObject
                {
                    ["tool_id"] = item.Call.Id,
                    ["name"] = item.Call.Name,
                    ["risk"] = outputRisk.Risk,
                    ["findings"] = new JsonArray(
                        outputRisk.Findings.Select(finding => (JsonNode?)finding).ToArray()),
                    ["redacted"] = outputRisk.Redacted,
                },
                cancellationToken).ConfigureAwait(false);
        }

    }

    private async Task PulseActivityAsync(
        string description,
        SessionActivityProvenance provenance,
        CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            await _activity.TouchAsync(description, provenance, cancellationToken)
                .ConfigureAwait(false);
            await PublishActivitySnapshotAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask PublishActivitySnapshotAsync(CancellationToken cancellationToken)
    {
        try
        {
            var snapshot = _activity.Snapshot;
            await _events.PublishAsync(
                    AgentEventType.SessionActivity,
                    new JsonObject
                    {
                        ["last_activity_at"] = snapshot.LastActivityAt?.ToUnixTimeMilliseconds() / 1000d,
                        ["description"] = snapshot.Description,
                        ["provenance"] = snapshot.Provenance.ToWireValue(),
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private static async Task ObserveActivityPulseAsync(Task pulse)
    {
        try
        {
            await pulse.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    private async Task<ToolResult> RetainCompleteToolResultAsync(
        string sessionId,
        AssembledToolCall call,
        ToolResult result,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(result.ArtifactContent))
        {
            return result;
        }

        var fullContent = result.ArtifactContent;
        var cleared = result with { ArtifactContent = null };
        if (_toolResultArtifacts is null)
        {
            return cleared;
        }

        try
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fullContent)));
            var receipt = await _toolResultArtifacts.StoreAsync(
                    new ToolResultArtifactRequest(
                        sessionId,
                        call.Id,
                        call.Name,
                        fullContent,
                        hash),
                    cancellationToken)
                .ConfigureAwait(false);
            if (receipt is null)
            {
                return cleared;
            }

            var eventPayload = cleared.EventPayload is null
                ? new JsonObject()
                : (JsonObject)cleared.EventPayload.DeepClone();
            eventPayload["result_artifact_id"] = EventDisplayRedactor.Text(receipt.ArtifactId);
            eventPayload["result_artifact_sha256"] = receipt.Sha256;
            eventPayload["result_artifact_characters"] = receipt.OriginalCharacters;
            eventPayload["result_artifact_parts"] = receipt.PartCount;
            var receiptText =
                "\n\n[Runtime receipt: the complete sanitized tool result is retained as "
                + $"artifact {receipt.ArtifactId}; sha256={receipt.Sha256}; "
                + $"characters={receipt.OriginalCharacters}; parts={receipt.PartCount}.]";
            return cleared with
            {
                Content = cleared.Content.TrimEnd() + receiptText,
                EventPayload = eventPayload,
            };
        }
        catch
        {
            return cleared;
        }
    }

    private async Task PublishErrorAsync(
        AgentTurnLease turnLease,
        ClassifiedAgentError error,
        int attempt,
        bool willRetry,
        CancellationToken cancellationToken)
    {
        if (willRetry)
        {
            var retryAttributes = new Dictionary<string, object?>
            {
                ["retry.number"] = attempt,
                ["provider.name"] = ActiveProvider,
                ["reason"] = error.Reason,
            };
            _telemetry?.RecordMetric(StandardMetricKind.RetryCount, 1, retryAttributes);
            _telemetry?.RecordEvent(
                StandardEventKind.Attempt,
                "provider.retry",
                "scheduled",
                sessionId: turnLease.SessionId,
                attributes: retryAttributes);
        }
        await PublishTurnEventAsync(
            turnLease,
            AgentEventType.Error,
            new JsonObject
            {
                ["kind"] = error.Reason.ToString().ToLowerInvariant(),
                ["message"] = error.SafeMessage,
                ["status_code"] = error.StatusCode,
                ["retryable"] = error.Retryable,
                ["will_retry"] = willRetry,
                ["attempt"] = attempt,
            },
            cancellationToken).ConfigureAwait(false);
    }

    private Task PublishCompleteAsync(
        AgentTurnLease turnLease,
        string messageId,
        AgentTurnResult result,
        long? messageRowId,
        CancellationToken cancellationToken)
    {
        return PublishTurnEventAsync(
            turnLease,
            AgentEventType.MessageComplete,
            new JsonObject
            {
                ["message_id"] = messageId,
                ["message_row_id"] = messageRowId,
                ["content"] = result.Response,
                ["reasoning"] = result.Reasoning,
                ["finish_reason"] = result.FinishReason,
                ["completed"] = result.Completed,
                ["interrupted"] = result.Interrupted,
                ["usage"] = new JsonObject
                {
                    ["input_tokens"] = result.Usage.InputTokens,
                    ["output_tokens"] = result.Usage.OutputTokens,
                    ["total_tokens"] = result.Usage.TotalTokens,
                    ["cache_read_tokens"] = result.Usage.CacheReadTokens,
                    ["cache_write_tokens"] = result.Usage.CacheWriteTokens,
                    ["reasoning_tokens"] = result.Usage.ReasoningTokens,
                    ["estimated_cost_usd"] = result.Usage.EstimatedCostUsd is { } amount
                        ? JsonValue.Create(amount)
                        : null,
                    ["cost_status"] = result.Usage.CostStatus,
                    ["cost_source"] = result.Usage.CostSource,
                    ["pricing_version"] = result.Usage.PricingVersion,
                    ["billing_mode"] = result.Usage.BillingMode,
                },
                ["context"] = CreateContextUsagePayload(),
            },
            cancellationToken).AsTask();
    }

    private async ValueTask PublishOptionalTurnEventAsync(
        AgentTurnLease? turnLease,
        AgentEventType type,
        JsonObject payload,
        CancellationToken cancellationToken)
    {
        if (turnLease is null)
        {
            await _events.PublishAsync(type, payload, cancellationToken).ConfigureAwait(false);
            return;
        }

        await PublishTurnEventAsync(turnLease, type, payload, cancellationToken)
            .ConfigureAwait(false);
    }

    private async ValueTask PublishTurnEventAsync(
        AgentTurnLease turnLease,
        AgentEventType type,
        JsonObject payload,
        CancellationToken cancellationToken)
    {
        ThrowIfTurnUnavailable(turnLease, cancellationToken);
        await _events.PublishAsync(type, payload, cancellationToken).ConfigureAwait(false);
        turnLease.ThrowIfNotCurrent();
    }

    private async ValueTask PublishProviderAttemptEventAsync(
        AgentProviderAttempt providerAttempt,
        AgentEventType type,
        JsonObject payload,
        CancellationToken cancellationToken)
    {
        providerAttempt.ThrowIfNotCurrent();
        await _events.PublishAsync(type, payload, cancellationToken).ConfigureAwait(false);
        providerAttempt.ThrowIfNotCurrent();
    }

    private void ThrowIfTurnUnavailable(
        AgentTurnLease turnLease,
        CancellationToken cancellationToken)
    {
        turnLease.ThrowIfNotCurrent();
        cancellationToken.ThrowIfCancellationRequested();
        if (_options.IsExecutionAuthorized?.Invoke() == false)
            throw new OperationCanceledException("The Agent turn authorization was revoked.", cancellationToken);
    }

    private static AgentTurnResult CreateSupersededResult(
        AgentTurnLease turnLease,
        int iterations,
        MutableUsage usage)
        => new(
            turnLease.SessionId,
            Response: null,
            Reasoning: null,
            FinishReason: "superseded",
            Iterations: Math.Max(0, iterations),
            Completed: false,
            Interrupted: true,
            usage.ToSummary());

    private JsonObject CreateContextUsagePayload()
    {
        var usage = _contextEngine.GetUsage();
        return new JsonObject
        {
            ["used_tokens"] = usage.ContextUsed,
            ["context_length"] = usage.ContextMax,
            ["threshold_tokens"] = usage.ThresholdTokens,
            ["context_percent"] = usage.ContextPercent,
            ["compression_count"] = usage.CompressionCount,
            ["is_measured"] = usage.IsMeasured,
        };
    }

    private string ResolveReplayPromptManifestHash(string sessionId, string systemPrompt)
    {
        if (_systemPromptComposer is ISystemPromptManifestProvider manifests
            && manifests.GetPromptManifest(sessionId) is { } manifest
            && !string.IsNullOrWhiteSpace(manifest.ManifestHash))
        {
            return manifest.ManifestHash;
        }

        return ReplayPrivacy.Hash(systemPrompt);
    }

    private string ResolveReplayToolCatalogHash()
    {
        if (_tools is IToolCatalogSnapshotProvider snapshots
            && snapshots.GetCatalogSnapshotMetadata() is { } snapshot
            && !string.IsNullOrWhiteSpace(snapshot.Fingerprint))
        {
            return snapshot.Fingerprint;
        }

        return ReplayPrivacy.Hash(_tools.Schemas
            .Select(schema => schema.ToJsonString())
            .Order(StringComparer.Ordinal));
    }

    private static string ReplaySystemPromptText(IReadOnlyList<ModelMessage> messages)
        => messages.FirstOrDefault(message =>
                string.Equals(message.Role, "system", StringComparison.OrdinalIgnoreCase))
            ?.Content?.ToJsonString()
           ?? string.Empty;

    private string ResolveReplayPolicyHash()
        => ReplayPrivacy.Hash(
            PromptThreatScanner.PolicyFingerprint,
            _options.ExecutionProfileId,
            _options.SafetyTwinPolicyAuthorized.ToString(
                System.Globalization.CultureInfo.InvariantCulture),
            "record-replay-policy-v1");

    private string ResolveReplayProviderApiMode()
        => (ActiveRoute?.ApiMode ?? ModelProviderApiMode.ChatCompletions).ToWireName();

    private static string ReplayHashMessages(IReadOnlyList<ModelMessage> messages)
        => ReplayPrivacy.Hash(messages.SelectMany(message => new[]
        {
            ReplayPrivacy.BoundedCode(message.Role),
            ReplayPrivacy.Hash(message.Content?.ToJsonString()),
            ReplayPrivacy.Hash(message.ToolCallId, message.Name),
            ReplayPrivacy.Hash(message.ToolCalls.Select(call =>
                ReplayPrivacy.Hash(call.Id, call.Name, call.Arguments?.ToJsonString()))),
            ReplayPrivacy.Hash(message.ProviderStateItems.Select(item => item.ToJsonString())),
        }));

    private static string ReplayHashProviderTurn(ProviderTurn turn)
        => ReplayPrivacy.Hash(
        [
            turn.Text,
            turn.Reasoning,
            turn.NativeReasoning,
            turn.FinishReason,
            .. turn.ToolCalls.Select(call => ReplayPrivacy.Hash(
                call.Id,
                call.Name,
                call.RawArguments)),
            .. turn.ProviderStateItems.Select(item => ReplayPrivacy.Hash(item.ToJsonString())),
        ]);

    private async Task CompleteReplayCaptureAsync(
        ReplayCaptureHandle? handle,
        long? assistantMessageId,
        string? output,
        ModelUsageSummary usage,
        Stopwatch stopwatch,
        bool success,
        string statusCode,
        ReplayRiskBand risk)
    {
        stopwatch.Stop();
        if (handle is null)
        {
            return;
        }

        try
        {
            await _sessionDb.CompleteReplayTurnAsync(
                    handle,
                    new ReplayTurnCompletion
                    {
                        AssistantMessageId = assistantMessageId,
                        OutputHash = ReplayPrivacy.Hash(output),
                        InputTokens = usage.InputTokens,
                        OutputTokens = usage.OutputTokens,
                        CacheReadTokens = usage.CacheReadTokens,
                        CacheWriteTokens = usage.CacheWriteTokens,
                        LatencyMilliseconds = stopwatch.ElapsedMilliseconds,
                        Success = success,
                        StatusCode = statusCode,
                        Risk = risk,
                    },
                    CancellationToken.None)
                .ConfigureAwait(false);
            RecordReplayTelemetry(
                SessionId,
                "capture",
                success ? "completed" : "failed",
                handle.TurnOrdinal);
            await _events.PublishAsync(
                    AgentEventType.ReplayComplete,
                    new JsonObject
                    {
                        ["case_id"] = ReplayPrivacy.Hash(handle.CaseId)[..16],
                        ["turn"] = handle.TurnOrdinal,
                        ["status"] = ReplayPrivacy.BoundedCode(statusCode),
                        ["success"] = success,
                        ["side_effects_blocked_in_replay"] = true,
                    },
                    CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch
        {
            RecordReplayTelemetry(SessionId, "capture", "unavailable", handle.TurnOrdinal);
        }
    }

    private void RecordReplayTelemetry(
        string sessionId,
        string phase,
        string outcome,
        int turnOrdinal)
        => _telemetry?.RecordEvent(
            StandardEventKind.Runtime,
            "agent.record_replay",
            ReplayPrivacy.BoundedCode(phase),
            ReplayPrivacy.BoundedCode(outcome),
            sessionId,
            new Dictionary<string, object?>
            {
                ["count"] = turnOrdinal,
                ["source"] = "session_db",
            });

    private static ReplayRiskBand ResolveReplayRisk(ToolResult result)
    {
        var risk = result.OutputRisk?.Risk?.Trim().ToLowerInvariant();
        if (risk is "critical")
        {
            return ReplayRiskBand.Critical;
        }

        if (risk is "high")
        {
            return ReplayRiskBand.High;
        }

        if (risk is "medium" || result.TrustEnvelope?.TaintLabels.Count > 0)
        {
            return ReplayRiskBand.Medium;
        }

        return ReplayRiskBand.Low;
    }

    private static ReplayRiskBand MaxReplayRisk(ReplayRiskBand left, ReplayRiskBand right)
        => (ReplayRiskBand)Math.Max((int)left, (int)right);

    private TimeSpan ResolveRetryDelay(int attempt, DateTimeOffset? retryAt)
    {
        if (_options.DelayFactory is not null)
        {
            return _options.DelayFactory(attempt);
        }

        if (ProviderRetryHintReader.GetRemainingDelay(retryAt) is { } providerDelay)
        {
            return providerDelay;
        }

        var exponent = Math.Min(Math.Max(0, attempt - 1), 62);
        var delayTicks = _options.RetryBaseDelay.Ticks * Math.Pow(2, exponent);
        var cappedTicks = Math.Min(delayTicks, _options.RetryMaximumDelay.Ticks);
        var jitterTicks = Random.Shared.NextDouble() * 0.5 * cappedTicks;
        return TimeSpan.FromTicks((long)Math.Min(cappedTicks + jitterTicks, long.MaxValue));
    }

    private bool CanRetryUnrotatedProviderFailure(ClassifiedAgentError error)
    {
        if (!error.Retryable)
        {
            return false;
        }

        if (_options.DelayFactory is null
            && error.RetryAt is { } retryAt
            && retryAt - DateTimeOffset.UtcNow > ProviderRetryHintReader.MaximumDelay)
        {
            return false;
        }

        return true;
    }

    private bool WasInterrupted()
    {
        lock (_gate)
        {
            return _interruptRequested;
        }
    }

    private string? DrainSteer()
    {
        lock (_gate)
        {
            var steer = _pendingSteer;
            _pendingSteer = null;
            return steer;
        }
    }

    private void RestoreSteer(string steer)
    {
        lock (_gate)
        {
            _pendingSteer = string.IsNullOrEmpty(_pendingSteer)
                ? steer
                : _pendingSteer + "\n" + steer;
        }
    }

    private static string FormatSteerMarker(string steer)
        => $"\n\n{SteerMarkerOpen}\n{steer}\n{SteerMarkerClose}";

    private static bool TryParseArguments(string raw, out JsonObject? arguments)
    {
        try
        {
            arguments = JsonNode.Parse(string.IsNullOrWhiteSpace(raw) ? "{}" : raw) as JsonObject;
            return arguments is not null;
        }
        catch (JsonException)
        {
            arguments = null;
            return false;
        }
    }

    private static IReadOnlyList<ModelToolCall> ParsePersistedToolCalls(string? serialized)
    {
        if (string.IsNullOrWhiteSpace(serialized))
        {
            return Array.Empty<ModelToolCall>();
        }

        try
        {
            var array = JsonNode.Parse(serialized) as JsonArray;
            if (array is null)
            {
                return Array.Empty<ModelToolCall>();
            }

            var calls = new List<ModelToolCall>();
            foreach (var item in array.OfType<JsonObject>())
            {
                var function = item["function"] as JsonObject;
                var id = item["id"]?.GetValue<string>();
                var name = function?["name"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                var raw = function?["arguments"]?.GetValue<string>() ?? "{}";
                JsonNode? arguments;
                try
                {
                    arguments = JsonNode.Parse(raw);
                }
                catch (JsonException)
                {
                    arguments = JsonValue.Create(raw);
                }

                calls.Add(new ModelToolCall(id, name, arguments));
            }

            return calls;
        }
        catch (JsonException)
        {
            return Array.Empty<ModelToolCall>();
        }
    }

    private static IReadOnlyList<JsonObject> ParsePersistedProviderStateItems(string? serialized)
    {
        if (string.IsNullOrWhiteSpace(serialized))
        {
            return Array.Empty<JsonObject>();
        }

        try
        {
            return JsonNode.Parse(serialized) is JsonArray items
                ? items.OfType<JsonObject>()
                    .Select(item => (JsonObject)item.DeepClone())
                    .ToArray()
                : Array.Empty<JsonObject>();
        }
        catch (JsonException)
        {
            return Array.Empty<JsonObject>();
        }
    }

    private static string? SerializeProviderStateItems(IReadOnlyList<JsonObject> items)
    {
        if (items.Count == 0)
        {
            return null;
        }

        return new JsonArray(items
            .Select(item => (JsonNode?)item.DeepClone())
            .ToArray()).ToJsonString();
    }

    private static string? EmptyToNull(string? value)
        => string.IsNullOrEmpty(value) ? null : value;

    private bool CanContinueContextRecovery(int contextRecoveryAttempts)
        => _options.MaxContextRecoveryAttempts <= 0
           || contextRecoveryAttempts < _options.MaxContextRecoveryAttempts;

    private static bool IsDroppedToolCallResponse(ProviderTurn turn)
    {
        var normalized = turn.FinishReason.Trim().ToLowerInvariant()
            .Replace('-', '_')
            .Replace(' ', '_');
        return normalized is "tool_calls" or "tool_call"
               && turn.ToolCalls.Count == 0;
    }

    private static bool ContainsLeakedToolCallMarkup(ProviderTurn turn)
    {
        if (turn.ToolCalls.Count > 0)
        {
            return false;
        }

        var text = turn.Text ?? string.Empty;
        return text.Contains("<tool_call>", StringComparison.OrdinalIgnoreCase)
               || text.Contains("<function=", StringComparison.OrdinalIgnoreCase)
               || text.Contains("<function ", StringComparison.OrdinalIgnoreCase)
               || text.Contains("[tool_call ", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsInterruptedProviderTurn(ProviderTurn turn)
        => IsInterruptedFinishReason(turn.FinishReason);

    private static bool IsInterruptedFinishReason(string? finishReason)
        => string.Equals(
            finishReason?.Trim(),
            "interrupted",
            StringComparison.OrdinalIgnoreCase);

    private static ProviderTurn CreateProviderFailureTurn(ProviderFailureEvent failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        return new ProviderTurn(
            string.Empty,
            string.Empty,
            string.Empty,
            "provider_rejected",
            new ModelUsageSummary(0, 0, 0),
            Array.Empty<AssembledToolCall>(),
            Array.Empty<ThinkMarkupSegment>(),
            Array.Empty<JsonObject>(),
            HasNativeReasoning: false,
            HasCommentary: false,
            Failure: failure);
    }

    private static IReadOnlyList<ModelMessage> BuildDroppedToolCallRecoveryScaffolding(
        ProviderTurn turn)
    {
        var assistant = new ModelMessage(
            "assistant",
            string.IsNullOrEmpty(turn.Text) ? null : JsonValue.Create(turn.Text))
        {
            ReasoningContent = turn.HasNativeReasoning ? turn.NativeReasoning : null,
            ProviderStateItems = turn.ProviderStateItems
                .Select(item => (JsonObject)item.DeepClone())
                .ToArray(),
        };
        return
        [
            assistant,
            ModelMessage.Text("user", DroppedToolCallRecoveryPrompt),
        ];
    }

    private static IReadOnlyList<ModelMessage> AppendEphemeralMessages(
        IReadOnlyList<ModelMessage> durable,
        IReadOnlyList<ModelMessage> ephemeral)
    {
        var combined = new List<ModelMessage>(durable.Count + ephemeral.Count);
        combined.AddRange(durable);
        combined.AddRange(ephemeral);
        return combined;
    }

    private static IReadOnlyList<AssembledToolCall> UniquifyToolCallIds(
        IEnumerable<AssembledToolCall> calls)
    {
        ArgumentNullException.ThrowIfNull(calls);
        var result = calls.ToArray();
        var seenPairingIds = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < result.Length; index++)
        {
            var call = result[index];
            var separator = call.Id.IndexOf('|');
            var pairingId = separator >= 0 ? call.Id[..separator] : call.Id;
            if (string.IsNullOrWhiteSpace(pairingId) || seenPairingIds.Add(pairingId))
            {
                continue;
            }

            var duplicate = 2;
            string replacement;
            do
            {
                replacement = $"{pairingId}_d{duplicate++}";
            } while (!seenPairingIds.Add(replacement));

            var providerItemId = separator >= 0 ? call.Id[separator..] : string.Empty;
            result[index] = call with { Id = replacement + providerItemId };
        }

        return result;
    }

    private sealed record ProviderTurn(
        string Text,
        string Reasoning,
        string NativeReasoning,
        string FinishReason,
        ModelUsageSummary Usage,
        IReadOnlyList<AssembledToolCall> ToolCalls,
        IReadOnlyList<ThinkMarkupSegment> ThinkSegments,
        IReadOnlyList<JsonObject> ProviderStateItems,
        bool HasNativeReasoning,
        bool HasCommentary,
        UsageCostResult? ReportedCost = null,
        long ApiCalls = 1,
        bool HasReportedUsage = false,
        ProviderFailureEvent? Failure = null);

    private sealed record PromptState(
        string Rendered,
        SystemPromptParts Parts,
        MemoryTurnSnapshot Memory);

    private sealed record RecoveredContext(
        string SystemPrompt,
        IReadOnlyList<ModelMessage> Messages);

    private sealed record RequestMessageProjectionCache(
        string SessionId,
        long TurnGeneration,
        long LastMessageId,
        int SourceMessageCount,
        string? LastMessageRole,
        IReadOnlyList<ModelMessage> Messages);

    private sealed record AssembledToolCall(
        int Index,
        string Id,
        string Name,
        string RawArguments,
        string DraftId);

    private sealed record ToolInvocation(
        AssembledToolCall Call,
        bool ArgumentsValid,
        JsonObject? Arguments,
        ToolCall? ToolCall,
        ToolExecutionContext Context,
        string TurnId,
        long AssistantMessageRowId);

    private sealed record ToolExecutionSegment(
        bool Parallel,
        IReadOnlyList<ToolInvocation> Calls);

    private sealed record ToolExecutionOutcome(
        ToolInvocation Invocation,
        ToolResult Result,
        long DurationMilliseconds,
        string PolicyDecision);

    private sealed record PersistedToolResult(
        AssembledToolCall Call,
        ToolResult Result,
        long DurationMilliseconds,
        string PolicyDecision,
        string InvocationTurnId,
        long AssistantMessageRowId);

    private sealed class MutableUsage
    {
        public long InputTokens { get; private set; }

        public long OutputTokens { get; private set; }

        public long TotalTokens { get; private set; }

        public long CacheReadTokens { get; private set; }

        public long CacheWriteTokens { get; private set; }

        public long ReasoningTokens { get; private set; }

        public decimal? EstimatedCostUsd { get; private set; }

        public string CostStatus { get; private set; } = "unknown";

        public string CostSource { get; private set; } = "none";

        public string? PricingVersion { get; private set; }

        public string? BillingMode { get; private set; }

        public UsageCostResult? ReportedCost { get; private set; }

        public long ProviderApiCalls { get; private set; } = 1;

        public bool HasReportedUsage { get; private set; }

        private bool _hasUsageCost;

        private bool _allUsageCostsKnown = true;

        public void Set(ModelUsage usage)
        {
            HasReportedUsage = true;
            InputTokens = usage.InputTokens ?? 0;
            OutputTokens = usage.OutputTokens ?? 0;
            CacheReadTokens = usage.CacheReadTokens ?? 0;
            CacheWriteTokens = usage.CacheWriteTokens ?? 0;
            ReasoningTokens = usage.ReasoningTokens ?? 0;
            TotalTokens = usage.TotalTokens
                ?? InputTokens + CacheReadTokens + CacheWriteTokens + OutputTokens;
            ReportedCost = usage.Cost;
            ProviderApiCalls = Math.Max(1, usage.ApiCalls);
        }

        public void Add(ModelUsageSummary usage, UsageCostResult cost)
        {
            InputTokens += usage.InputTokens;
            OutputTokens += usage.OutputTokens;
            TotalTokens += usage.TotalTokens;
            CacheReadTokens += usage.CacheReadTokens;
            CacheWriteTokens += usage.CacheWriteTokens;
            ReasoningTokens += usage.ReasoningTokens;
            var firstCost = !_hasUsageCost;
            _hasUsageCost = true;
            if (cost.AmountUsd is { } amount)
            {
                EstimatedCostUsd = (EstimatedCostUsd ?? 0m) + amount;
            }
            else
            {
                _allUsageCostsKnown = false;
            }

            CostStatus = !_allUsageCostsKnown
                ? "unknown"
                : firstCost ? cost.Status : MergeLabel(CostStatus, cost.Status);
            CostSource = firstCost
                ? cost.Source
                : MergeLabel(CostSource, cost.Source);
            PricingVersion = firstCost
                ? cost.PricingVersion
                : MergeNullableLabel(PricingVersion, cost.PricingVersion);
            BillingMode = firstCost
                ? cost.BillingMode
                : MergeNullableLabel(BillingMode, cost.BillingMode);
        }

        public ModelUsageSummary ToSummary()
            => new(
                InputTokens,
                OutputTokens,
                TotalTokens,
                CacheReadTokens,
                CacheWriteTokens,
                ReasoningTokens,
                _hasUsageCost && _allUsageCostsKnown ? EstimatedCostUsd : null,
                CostStatus,
                CostSource,
                PricingVersion,
                BillingMode);

        private static string MergeLabel(string current, string next)
            => string.Equals(current, next, StringComparison.Ordinal) ? current : "mixed";

        private static string? MergeNullableLabel(string? current, string? next)
            => string.Equals(current, next, StringComparison.Ordinal) ? current : "mixed";
    }

    private sealed class TerminalAgentException : Exception
    {
        public TerminalAgentException(ClassifiedAgentError error)
            : base(error.SafeMessage)
        {
            Error = error;
        }

        public ClassifiedAgentError Error { get; }
    }

    private static bool IsAuthoritativeProviderRejection(Exception exception)
        => exception is ModelProviderException
        {
            IsDefinitiveRejection: true,
        } or ModelProviderException
        {
            Limit: not null,
        };

    private sealed class ProviderOutcomeUnknownException(Exception innerException)
        : Exception("The provider request may have been accepted; automatic replay is blocked.", innerException)
    {
    }
}
