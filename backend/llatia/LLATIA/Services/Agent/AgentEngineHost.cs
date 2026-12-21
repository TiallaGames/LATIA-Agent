using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Config;
using LLATIA.Agent.ComputerUse;
using LLATIA.Agent.Events;
using LLATIA.Agent.Git;
using LLATIA.Agent.Memory;
using LLATIA.Agent.Sandbox;
using LLATIA.Agent.Recovery;
using LLATIA.Agent.Routing;
using LLATIA.Agent.State;
using LLATIA.Agent.Subagents;
using LLATIA.Core.Ai;
using LLATIA.Core.Identity;
using LLATIA.Core.Checkpoints;
using LLATIA.Core.Artifacts;
using LLATIA.Core.Memory;
using LLATIA.Core.Memory.Rerank;
using LLATIA.Core.Permissions;
using LLATIA.Core.Planning;
using LLATIA.Core.Tokens;
using LLATIA.Core.Trust;
using LLATIA.Server;
using LLATIA.Services.Messaging;
using LLATIA.Services.Media;
using LLATIA.Observability;
using LLATIA.Policy;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SharedTrust = LLATIA.Trust;

namespace LLATIA.Services.Agent;

public sealed partial class AgentEngineHost : IHostedService, IAsyncDisposable, IAgentWorkspaceGateway, IAgentSessionApi, IExternalMessageAgent, IMcpRuntimeReloader, LLATIA.Core.Api.ICompanionAgentApi
{
    internal TiallaAccountService? TiallaAccount { get; }
    private readonly AppSettings _settings;
    private readonly ILogger<AgentEngineHost> _logger;
    private readonly string _sessionNamespace;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly ChannelAgentEventBus _eventBus = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly MemoryStore? _coreMemoryStore;
    private readonly IRagService? _coreRag;
    private readonly IEmbeddingProvider? _coreEmbeddings;
    private readonly MemoryIngestionService? _coreMemoryIngestion;
    private readonly IAgentMemoryWriteObserver? _memoryWriteObserver;
    private readonly IQueryPlanner? _coreQueryPlanner;
    private readonly IRerankerProvider? _coreReranker;
    private readonly IMemoryWriteGate? _coreMemoryWriteGate;
    private readonly SharedTrust.IQuarantineStore? _sharedQuarantineStore;
    private readonly SharedModelHost? _sharedModelHost;
    private readonly IAiEngine? _localAiEngine;
    private readonly ITokenCounter? _localTokenCounter;
    private readonly IMediaServiceHost? _mediaServiceHost;
    private readonly IComfyUiClient? _comfyUiClient;
    private readonly IVoiceSynthesisClient? _voiceSynthesisClient;
    private readonly IOpenAiImageGenerationClient? _openAiImageGenerationClient;
    private readonly ISeedanceVideoGenerationClient? _seedanceVideoGenerationClient;
    private readonly IComputerUseRuntime _computerUseRuntime;
    private readonly ICheckpointService? _checkpoints;
    private readonly IAgentWorkspaceProjectStore _workspaceProjectStore;
    private readonly IExecutionBroker _executionBroker;
    private readonly Core.Plugins.IAgentPluginService? _pluginService;
    private readonly IStandardTelemetry? _telemetry;
    private readonly IOperationLedger? _operationLedger;
    private readonly AdaptiveProviderRouter _adaptiveProviderRouter;
    private readonly LocalModelResourceScheduler _localModelResources;
    private readonly ISubagentResourceWindowGate? _subagentResourceWindowGate;
    private readonly IProviderRoutingClassifier _routingClassifier;
    private readonly Core.Ai.Routing.IModelRouter? _modelRouter;
    private readonly IArtifactStore? _artifactStore;
    private readonly IDesktopPolicyService? _desktopPolicy;
    private readonly IToolPermissionService? _toolPermissions;

    private readonly bool _ownsExecutionBroker;
    private readonly WorktreeManager _worktreeManager;
    private readonly bool _ownsWorktreeManager;
    private SessionDb? _sessions;
    private AgentConfigSnapshot? _configuration;
    private bool _lastAllowWebSearch;
    private bool _disposed;

    public AgentEngineHost(AppSettings settings, ILogger<AgentEngineHost> logger)
        : this(settings, logger, AgentHome.Resolve())
    {
    }

    public AgentEngineHost(
        AppSettings settings,
        ILogger<AgentEngineHost> logger,
        MemoryStore coreMemoryStore,
        IRagService coreRag,
        IEmbeddingProvider coreEmbeddings,
        IMemoryWriteGate coreMemoryWriteGate,
        SharedTrust.IQuarantineStore sharedQuarantineStore,
        SharedModelHost sharedModelHost,
        EngineLifecycleManager localAiEngine,
        ITokenAccountingService tokenAccounting,
        IMediaServiceHost mediaServiceHost,
        IComfyUiClient comfyUiClient,
        IVoiceSynthesisClient voiceSynthesisClient,
        IOpenAiImageGenerationClient openAiImageGenerationClient,
        ISeedanceVideoGenerationClient seedanceVideoGenerationClient,
        IComputerUseRuntime computerUseRuntime,
        IQueryPlanner coreQueryPlanner,
        IRerankerProvider coreReranker,
        MemoryIngestionService coreMemoryIngestion,
        ICheckpointService checkpoints,
        IAgentWorkspaceProjectStore workspaceProjectStore,
        IExecutionBroker executionBroker,
        WorktreeManager worktreeManager,
        Core.Plugins.IAgentPluginService pluginService,
        IStandardTelemetry telemetry,
        IOperationLedger operationLedger,
        AdaptiveProviderRouter adaptiveProviderRouter,
        LocalModelResourceScheduler localModelResources,
        Core.Ai.Routing.IModelRouter modelRouter,
        IArtifactStore artifactStore,
        ISubagentResourceWindowGate subagentResourceWindowGate,
        IDesktopPolicyService desktopPolicyService,
        IAgentMemoryWriteObserver memoryWriteObserver,
        IToolPermissionService? toolPermissions = null,
        TiallaAccountService? tiallaAccount = null)
        : this(
            settings,
            logger,
            AgentHome.Resolve(),
            coreMemoryStore,
            coreRag,
            coreEmbeddings,
            coreMemoryWriteGate,
            sharedQuarantineStore,
            sharedModelHost,
            localAiEngine,
            tokenAccounting,
            mediaServiceHost,
            comfyUiClient,
            voiceSynthesisClient,
            openAiImageGenerationClient,
            seedanceVideoGenerationClient,
            computerUseRuntime,
            coreQueryPlanner,
            coreReranker,
            coreMemoryIngestion,
            checkpoints,
            workspaceProjectStore,
            executionBroker,
            worktreeManager,
            pluginService,
            telemetry,
            operationLedger,
            adaptiveProviderRouter,
            localModelResources,
            modelRouter,
            artifactStore,
            subagentResourceWindowGate,
            desktopPolicyService,
            memoryWriteObserver,
            toolPermissions, tiallaAccount)
    {
    }

    public AgentEngineHost(
        AppSettings settings,
        ILogger<AgentEngineHost> logger,
        AgentHome home,
        MemoryStore? coreMemoryStore = null,
        IRagService? coreRag = null,
        IEmbeddingProvider? coreEmbeddings = null,
        IMemoryWriteGate? coreMemoryWriteGate = null,
        SharedTrust.IQuarantineStore? sharedQuarantineStore = null,
        SharedModelHost? sharedModelHost = null,
        IAiEngine? localAiEngine = null,
        ITokenCounter? localTokenCounter = null,
        IMediaServiceHost? mediaServiceHost = null,
        IComfyUiClient? comfyUiClient = null,
        IVoiceSynthesisClient? voiceSynthesisClient = null,
        IOpenAiImageGenerationClient? openAiImageGenerationClient = null,
        ISeedanceVideoGenerationClient? seedanceVideoGenerationClient = null,
        IComputerUseRuntime? computerUseRuntime = null,
        IQueryPlanner? coreQueryPlanner = null,
        IRerankerProvider? coreReranker = null,
        MemoryIngestionService? coreMemoryIngestion = null,
        ICheckpointService? checkpoints = null,
        IAgentWorkspaceProjectStore? workspaceProjectStore = null,
        IExecutionBroker? executionBroker = null,
        WorktreeManager? worktreeManager = null,
        Core.Plugins.IAgentPluginService? pluginService = null,
        IStandardTelemetry? telemetry = null,
        IOperationLedger? operationLedger = null,
        AdaptiveProviderRouter? adaptiveProviderRouter = null,
        LocalModelResourceScheduler? localModelResources = null,
        Core.Ai.Routing.IModelRouter? modelRouter = null,
        IArtifactStore? artifactStore = null,
        ISubagentResourceWindowGate? subagentResourceWindowGate = null,
        IDesktopPolicyService? desktopPolicyService = null,
        IAgentMemoryWriteObserver? memoryWriteObserver = null,
        IToolPermissionService? toolPermissions = null,
        TiallaAccountService? tiallaAccount = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        TiallaAccount = tiallaAccount;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        Home = home ?? throw new ArgumentNullException(nameof(home));
        _sessionNamespace = "local:" + Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(Path.GetFullPath(Home.Directory))));
        _coreMemoryStore = coreMemoryStore;
        _coreRag = coreRag;
        _coreEmbeddings = coreEmbeddings;
        _coreMemoryIngestion = coreMemoryIngestion;
        _memoryWriteObserver = memoryWriteObserver;
        _coreQueryPlanner = coreQueryPlanner;
        _coreReranker = coreReranker;
        _coreMemoryWriteGate = coreMemoryWriteGate;
        _sharedQuarantineStore = sharedQuarantineStore;
        _sharedModelHost = sharedModelHost;
        _localAiEngine = localAiEngine;
        _localTokenCounter = localTokenCounter;
        _mediaServiceHost = mediaServiceHost;
        _comfyUiClient = comfyUiClient;
        _voiceSynthesisClient = voiceSynthesisClient;
        _openAiImageGenerationClient = openAiImageGenerationClient;
        _seedanceVideoGenerationClient = seedanceVideoGenerationClient;
        _computerUseRuntime = computerUseRuntime ?? new ComputerUseRuntime(
            new UnavailableComputerUseBackend("This Agent host has no native desktop backend."));
        _checkpoints = checkpoints;
        _workspaceProjectStore = workspaceProjectStore ?? new JsonAgentWorkspaceProjectStore();
        _pluginService = pluginService;
        _telemetry = telemetry;
        _operationLedger = operationLedger;
        _adaptiveProviderRouter = adaptiveProviderRouter ?? new AdaptiveProviderRouter();
        _localModelResources = localModelResources ?? new LocalModelResourceScheduler();
        _subagentResourceWindowGate = subagentResourceWindowGate;
        _routingClassifier = new LocalModelProviderRoutingClassifier(
            _localAiEngine,
            () => _sharedModelHost?.IsLoaded == true);
        _modelRouter = modelRouter;
        _artifactStore = artifactStore;
        _desktopPolicy = desktopPolicyService;
        _toolPermissions = toolPermissions;
        _executionBroker = executionBroker ?? new DefaultExecutionBroker(
            telemetry: telemetry,
            operationLedger: operationLedger);
        _ownsExecutionBroker = executionBroker is null;
        _worktreeManager = worktreeManager ?? new WorktreeManager(
            Path.Combine(Home.Directory, "worktrees"),
            _executionBroker);
        _ownsWorktreeManager = worktreeManager is null;
        ConfigurationStore = new AgentConfigStore(Home);
        State = AgentHostState.Created;
        _lastAllowWebSearch = _settings.AllowWebSearch;
        _settings.Changed += OnSettingsChanged;
    }

    public AgentHome Home { get; }

    public string SessionNamespace => _sessionNamespace;

    public AgentConfigStore ConfigurationStore { get; }

    public IAgentEventBus EventBus => _eventBus;

    public IExecutionBroker ExecutionBroker => _executionBroker;

    public AgentHostState State { get; private set; }

    public string? LastErrorType { get; private set; }

    public bool IsReady => State == AgentHostState.Running;

    public event Action<AgentHostState>? StateChanged;

    internal SessionDb Sessions => _sessions
        ?? throw new InvalidOperationException("The agent host has not opened its session database.");

    internal AgentConfigSnapshot Configuration => _configuration
        ?? throw new InvalidOperationException("The agent host has not loaded its configuration.");

    public Task WaitUntilReadyAsync(CancellationToken cancellationToken = default)
        => _ready.Task.WaitAsync(cancellationToken);

    public Task<DatabaseIntegrityResult> CheckSessionIntegrityAsync(
        CancellationToken cancellationToken = default)
        => _sessions is { } sessions
            ? sessions.CheckIntegrityAsync(cancellationToken)
            : Task.FromResult(new DatabaseIntegrityResult(
                "unavailable",
                0,
                DateTimeOffset.UtcNow,
                "HostNotReady"));

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (State is AgentHostState.Running or AgentHostState.Disabled)
            {
                return;
            }

            SetState(AgentHostState.Starting);
            try
            {
                Home.EnsureDirectoryStructure();
                _configuration = await AgentConfigSnapshot.LoadAsync(
                    Home,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                _sessions = await SessionDb.OpenAsync(
                    Path.Combine(Home.Directory, "state.db"),
                    cancellationToken: cancellationToken,
                    telemetry: _telemetry).ConfigureAwait(false);
                _ = await _worktreeManager.DiscoverOrphansAsync(
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                InitializeWorkspaceStack();
                SetState(AgentHostState.Running);
                _ready.TrySetResult();
                _logger.LogInformation("Agent engine host started for profile {Profile}.", Home.ProfileName);
            }
            catch (Exception exception)
            {
                LastErrorType = exception.GetType().Name;
                SetState(AgentHostState.Faulted);
                _ready.TrySetException(new InvalidOperationException(
                    $"Agent engine host startup failed ({LastErrorType})."));
                _logger.LogError("Agent engine host startup failed ({ErrorType}).", LastErrorType);
                throw;
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _lifecycleGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (State is AgentHostState.Stopped or AgentHostState.Created)
            {
                SetState(AgentHostState.Stopped);
                return;
            }

            SetState(AgentHostState.Stopping);
            await StopCompanionBridgeAsync().ConfigureAwait(false);
            await DisposeWorkspaceStackAsync().ConfigureAwait(false);
            var sessions = Interlocked.Exchange(ref _sessions, null);
            _configuration = null;
            if (sessions is not null)
            {
                await sessions.DisposeAsync().ConfigureAwait(false);
            }

            SetState(AgentHostState.Stopped);
            _logger.LogInformation("Agent engine host stopped.");
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _settings.Changed -= OnSettingsChanged;
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        await _eventBus.DisposeAsync().ConfigureAwait(false);
        if (_ownsWorktreeManager)
        {
            await _worktreeManager.DisposeAsync().ConfigureAwait(false);
        }
        if (_ownsExecutionBroker)
        {
            await _executionBroker.DisposeAsync().ConfigureAwait(false);
        }
        DisposeExternalMessageBridge();
        _sessionApiMutationGate.Dispose();
        _companionGate.Dispose();
        _engineGate.Dispose();
        _lifecycleGate.Dispose();
    }

    private void SetState(AgentHostState state)
    {
        if (State == state)
        {
            return;
        }

        State = state;
        try
        {
            StateChanged?.Invoke(state);
        }
        catch
        {
        }
    }

    private void OnSettingsChanged()
    {
        var allowWebSearch = _settings.AllowWebSearch;
        if (allowWebSearch == _lastAllowWebSearch)
        {
            return;
        }

        _lastAllowWebSearch = allowWebSearch;
        _tools?.InvalidateAvailabilityCache();
    }
}

public enum AgentHostState
{
    Created,
    Disabled,
    Starting,
    Running,
    Stopping,
    Stopped,
    Faulted,
}
