
using System.Text.Json;
using System.Text.Json.Nodes;
using LLATIA.Agent.Approvals;
using LLATIA.Agent.Engine;
using LLATIA.Agent.Network;
using LLATIA.Agent.SafetyTwin;
using LLATIA.Agent.Security;
using LLATIA.Agent.Tools;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace LLATIA.Agent.Mcp;

public enum McpServerLifecycleStatus
{
    Lazy,
    Cached,
    Connected,
    Degraded,
}

public sealed record McpServerStatus(
    string Name,
    string Transport,
    bool Connected,
    int ToolCount,
    bool SupportsParallelToolCalls,
    string? Error = null,
    McpServerLifecycleStatus Lifecycle = McpServerLifecycleStatus.Connected,
    bool Lazy = false);

public sealed record McpReloadResult(
    IReadOnlyList<string> RegisteredTools,
    IReadOnlyDictionary<string, string> Errors);

public interface IMcpReloadController
{
    Task<McpReloadResult> ReloadMcpAsync(CancellationToken cancellationToken = default);
}

public sealed class McpClientManager : IMcpReloadController, IAsyncDisposable
{
    private readonly IMcpConfigurationSource _configuration;
    private readonly ToolRegistry _registry;
    private readonly IApprovalPipeline _approvals;
    private readonly IMcpClientInteractionHandler _interactions;
    private readonly IBrokeredHttpClientFactory? _httpClientFactory;
    private readonly McpManifestCache? _manifestCache;
    private readonly McpHelperProcessLedger? _helperProcessLedger;
    private readonly SemaphoreSlim _reloadLock = new(1, 1);
    private readonly Dictionary<string, McpServerConnection> _connections =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _errors = new(StringComparer.Ordinal);
    private readonly McpToolOwnership _toolOwnership = new();
    private bool _disposed;

    public McpClientManager(
        IMcpConfigurationSource configuration,
        ToolRegistry registry,
        IApprovalPipeline approvals,
        IMcpClientInteractionHandler? interactions = null,
        IBrokeredHttpClientFactory? httpClientFactory = null)
    {
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _approvals = approvals ?? throw new ArgumentNullException(nameof(approvals));
        _interactions = interactions ?? DefaultMcpClientInteractionHandler.Instance;
        _httpClientFactory = httpClientFactory;
        if (configuration is McpConfigurationLoader loader)
        {
            _manifestCache = new McpManifestCache(loader.Home);
            _helperProcessLedger = new McpHelperProcessLedger(loader.Home);
            _ = Task.Run(_helperProcessLedger.ReapOrphans);
        }
    }

    public IReadOnlyList<McpServerStatus> Status
    {
        get
        {
            lock (_connections)
            {
                var names = _connections.Keys
                    .Concat(_errors.Keys)
                    .Distinct(StringComparer.Ordinal)
                    .Order(StringComparer.Ordinal)
                    .ToArray();
                return names.Select(name =>
                {
                    if (_connections.TryGetValue(name, out var connection))
                    {
                        return connection.Status;
                    }

                    return new McpServerStatus(
                        name,
                        "unknown",
                        false,
                        0,
                        false,
                        _errors.GetValueOrDefault(name),
                        McpServerLifecycleStatus.Degraded);
                }).ToArray();
            }
        }
    }

    public bool IsParallelSafe(string toolName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        lock (_connections)
        {
            return _connections.Values.Any(connection =>
                connection.SupportsParallelToolCalls
                && connection.RegisteredNames.Contains(toolName));
        }
    }

    public Task<McpReloadResult> StartAsync(CancellationToken cancellationToken = default)
        => ReloadMcpAsync(cancellationToken);

    public async Task<McpReloadResult> ReloadMcpAsync(
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _reloadLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            await DisposeConnectionsAsync().ConfigureAwait(false);
            var failures = new Dictionary<string, string>(StringComparer.Ordinal);
            IReadOnlyList<McpServerConfiguration> configurations;
            if (_configuration is McpConfigurationLoader loader)
            {
                var loaded = await loader.LoadWithDiagnosticsAsync(cancellationToken)
                    .ConfigureAwait(false);
                configurations = loaded.Servers;
                foreach (var pair in loaded.Errors)
                {
                    failures[pair.Key] = pair.Value;
                }
            }
            else
            {
                configurations = await _configuration.LoadAsync(cancellationToken)
                    .ConfigureAwait(false);
            }

            foreach (var config in configurations.Where(config => config.Enabled))
            {
                cancellationToken.ThrowIfCancellationRequested();
                McpServerConnection? connection = null;
                try
                {
                    config.Validate();
                    connection = new McpServerConnection(
                        config,
                        _registry,
                        _toolOwnership,
                        _approvals,
                        _interactions,
                        _httpClientFactory,
                        _manifestCache,
                        _helperProcessLedger);
                    await connection.StartAsync(cancellationToken).ConfigureAwait(false);
                    lock (_connections)
                    {
                        _connections.Add(config.Name, connection);
                    }
                    connection = null;
                }
                catch (OperationCanceledException)
                {
                    if (connection is not null)
                    {
                        await connection.DisposeAsync().ConfigureAwait(false);
                    }

                    throw;
                }
                catch (Exception exception)
                {
                    if (connection is not null)
                    {
                        await connection.DisposeAsync().ConfigureAwait(false);
                    }

                    failures[config.Name] = SafeError(exception);
                }
            }

            lock (_connections)
            {
                _errors.Clear();
                foreach (var pair in failures)
                {
                    _errors[pair.Key] = pair.Value;
                }

                return new McpReloadResult(
                    _connections.Values
                        .SelectMany(connection => connection.RegisteredNames)
                        .Order(StringComparer.Ordinal)
                        .ToArray(),
                    new Dictionary<string, string>(_errors, StringComparer.Ordinal));
            }
        }
        finally
        {
            _reloadLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        await _reloadLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            await DisposeConnectionsAsync().ConfigureAwait(false);
        }
        finally
        {
            _reloadLock.Release();
            _reloadLock.Dispose();
        }
    }

    private async Task DisposeConnectionsAsync()
    {
        McpServerConnection[] connections;
        lock (_connections)
        {
            connections = _connections.Values.ToArray();
            _connections.Clear();
        }

        foreach (var connection in connections)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static string SafeError(Exception exception) => exception switch
    {
        McpOAuthCallbackException callback => callback.Message,
        TimeoutException => "MCP connection timed out.",
        OperationCanceledException => "MCP connection was cancelled.",
        _ => $"MCP connection failed ({exception.GetType().Name}).",
    };

    private sealed class McpToolOwnership
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, string> _owners =
            new(StringComparer.Ordinal);

        public bool TryClaim(string toolName, string serverName, out bool newlyClaimed)
        {
            lock (_gate)
            {
                if (_owners.TryGetValue(toolName, out var owner))
                {
                    newlyClaimed = false;
                    return string.Equals(owner, serverName, StringComparison.Ordinal);
                }

                _owners[toolName] = serverName;
                newlyClaimed = true;
                return true;
            }
        }

        public bool IsOwnedBy(string toolName, string serverName)
        {
            lock (_gate)
            {
                return _owners.TryGetValue(toolName, out var owner)
                       && string.Equals(owner, serverName, StringComparison.Ordinal);
            }
        }

        public void Release(string toolName, string serverName)
        {
            lock (_gate)
            {
                if (_owners.TryGetValue(toolName, out var owner)
                    && string.Equals(owner, serverName, StringComparison.Ordinal))
                {
                    _owners.Remove(toolName);
                }
            }
        }
    }

    private sealed class McpServerConnection : IAsyncDisposable
    {
        private const int MaximumListPages = 50;
        private const int MaximumTransportRecoveryAttempts = 3;
        private static readonly TimeSpan[] TransportRecoveryBackoff =
        {
            TimeSpan.Zero,
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(5),
        };

        private readonly McpServerConfiguration _config;
        private readonly ToolRegistry _registry;
        private readonly McpToolOwnership _toolOwnership;
        private readonly IApprovalPipeline _approvals;
        private readonly McpTrustApprovalGate _trustApprovalGate;
        private readonly IMcpClientInteractionHandler _interactions;
        private readonly IBrokeredHttpClientFactory? _httpClientFactory;
        private readonly McpManifestCache? _manifestCache;
        private readonly McpHelperProcessLedger? _helperProcessLedger;
        private readonly string _manifestFingerprint;
        private readonly McpConnectionSingleFlight _lazyConnection = new();
        private readonly SemaphoreSlim _rpcLock = new(1, 1);
        private readonly SemaphoreSlim _refreshLock = new(1, 1);
        private readonly CancellationTokenSource _lifetime = new();
        private readonly object _backgroundGate = new();
        private McpClient? _client;
        private IAsyncDisposable? _transport;
        private McpHelperProcessIdentity? _stdioProcessIdentity;
        private IReadOnlySet<string> _registeredNames =
            new HashSet<string>(StringComparer.Ordinal);
        private Task? _refreshWorker;
        private Task? _recoveryWorker;
        private DateTimeOffset _lastCallAt;
        private string? _connectionError;
        private long _transportGeneration;
        private int _refreshPending;
        private int _recoveryRequested;
        private ActiveInvocation? _activeInvocation;
        private int _usingCachedManifest;
        private int _parked;
        private bool _disposed;

        public McpServerConnection(
            McpServerConfiguration config,
            ToolRegistry registry,
            McpToolOwnership toolOwnership,
            IApprovalPipeline approvals,
            IMcpClientInteractionHandler interactions,
            IBrokeredHttpClientFactory? httpClientFactory,
            McpManifestCache? manifestCache,
            McpHelperProcessLedger? helperProcessLedger)
        {
            _config = config;
            _registry = registry;
            _toolOwnership = toolOwnership;
            _approvals = approvals;
            _trustApprovalGate = new McpTrustApprovalGate(approvals, McpManifestCache.ComputeFingerprint(config));
            _interactions = interactions;
            _httpClientFactory = httpClientFactory;
            _manifestCache = manifestCache;
            _helperProcessLedger = helperProcessLedger;
            _manifestFingerprint = McpManifestCache.ComputeFingerprint(config);
        }

        public bool SupportsParallelToolCalls => _config.SupportsParallelToolCalls;

        public IReadOnlySet<string> RegisteredNames => _registeredNames;

        public McpServerStatus Status
        {
            get
            {
                var error = Volatile.Read(ref _connectionError);
                var connected = _client is not null && Volatile.Read(ref _parked) == 0;
                var cached = Volatile.Read(ref _usingCachedManifest) != 0;
                var lifecycle = !string.IsNullOrWhiteSpace(error)
                    ? McpServerLifecycleStatus.Degraded
                    : cached
                        ? McpServerLifecycleStatus.Cached
                        : connected
                            ? McpServerLifecycleStatus.Connected
                            : McpServerLifecycleStatus.Lazy;
                return new McpServerStatus(
                    _config.Name,
                    _config.IsHttp ? "http" : "stdio",
                    connected,
                    _registeredNames.Count,
                    _config.SupportsParallelToolCalls,
                    error,
                    lifecycle,
                    _config.Lazy);
            }
        }

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            if (_config.Lazy && _manifestCache is not null)
            {
                var manifest = await _manifestCache.TryReadAsync(
                    _config.Name,
                    _manifestFingerprint,
                    cancellationToken).ConfigureAwait(false);
                if (manifest is not null)
                {
                    try
                    {
                        if (await RegisterCachedManifestAsync(manifest, cancellationToken)
                                .ConfigureAwait(false))
                        {
                            Volatile.Write(ref _usingCachedManifest, 1);
                            Volatile.Write(ref _parked, 0);
                            Volatile.Write(ref _connectionError, null);
                            return;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch
                    {
                        await DeregisterAllEntriesAsync(cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
            }

            await _rpcLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await ConnectCoreAsync(cancellationToken).ConfigureAwait(false);
                Volatile.Write(ref _parked, 0);
            }
            finally
            {
                _rpcLock.Release();
            }

            await RefreshToolsAsync(cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _connectionError, null);
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _lifetime.Cancel();
            Task? refreshWorker;
            Task? recoveryWorker;
            lock (_backgroundGate)
            {
                refreshWorker = _refreshWorker;
                recoveryWorker = _recoveryWorker;
            }

            await AwaitBackgroundWorkerAsync(refreshWorker).ConfigureAwait(false);
            await AwaitBackgroundWorkerAsync(recoveryWorker).ConfigureAwait(false);
            await AwaitBackgroundWorkerAsync(_lazyConnection.Current).ConfigureAwait(false);

            await _rpcLock.WaitAsync().ConfigureAwait(false);
            try
            {
                foreach (var name in _registeredNames)
                {
                    if (_toolOwnership.IsOwnedBy(name, _config.Name)
                        && string.Equals(
                        _registry.GetEntry(name)?.Toolset,
                        McpNames.Toolset(_config.Name),
                        StringComparison.Ordinal))
                    {
                        _registry.Deregister(name);
                    }

                    _toolOwnership.Release(name, _config.Name);
                }

                _registeredNames = new HashSet<string>(StringComparer.Ordinal);
                await DisposeClientCoreAsync(suppressErrors: true).ConfigureAwait(false);
            }
            finally
            {
                _rpcLock.Release();
                _rpcLock.Dispose();
                _refreshLock.Dispose();
                _lifetime.Dispose();
            }
        }

        private async Task ConnectCoreAsync(CancellationToken cancellationToken)
        {
            using var connect = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                _lifetime.Token);
            connect.CancelAfter(_config.ConnectTimeout);
            IClientTransport? transport = null;
            McpStdioProcessObserver? processObserver = null;
            IDisposable? oauthLease = null;
            var connected = false;
            var handlers = new McpClientHandlers
            {
                NotificationHandlers = new Dictionary<
                    string,
                    Func<JsonRpcNotification, CancellationToken, ValueTask>>
                {
                    ["notifications/tools/list_changed"] = OnToolsListChangedAsync,
                },
            };
            if (_config.Sampling.Enabled)
            {
                handlers.SamplingHandler = OnSamplingAsync;
            }

            if (_config.Elicitation.Enabled)
            {
                handlers.ElicitationHandler = OnElicitationAsync;
            }

            var options = new McpClientOptions
            {
                InitializationTimeout = _config.ConnectTimeout,
                Handlers = handlers,
            };
            try
            {
                oauthLease = await McpOAuthConnectionCoordinator.AcquireAsync(
                    _config.OAuth,
                    connect.Token).ConfigureAwait(false);
                transport = CreateTransport(out processObserver);
                _client = await McpClient.CreateAsync(
                    transport,
                    options,
                    cancellationToken: connect.Token).ConfigureAwait(false);
                _transport = transport as IAsyncDisposable;
                _stdioProcessIdentity = processObserver?.Identity;
                if (_helperProcessLedger is not null && _stdioProcessIdentity is not null)
                {
                    ObserveClientCompletion(
                        _client,
                        _helperProcessLedger,
                        _stdioProcessIdentity);
                }
                _lastCallAt = DateTimeOffset.UtcNow;
                connected = true;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (transport is IAsyncDisposable disposable)
                {
                    await disposable.DisposeAsync().ConfigureAwait(false);
                }

                throw new TimeoutException(
                    $"MCP server '{_config.Name}' connection timed out.");
            }
            catch
            {
                if (transport is IAsyncDisposable disposable)
                {
                    await disposable.DisposeAsync().ConfigureAwait(false);
                }

                throw;
            }
            finally
            {
                oauthLease?.Dispose();
                if (!connected && processObserver?.Identity is { } failedIdentity)
                {
                    _helperProcessLedger?.Release(failedIdentity, terminateIfAlive: true);
                }
            }
        }

        private IClientTransport CreateTransport(out McpStdioProcessObserver? processObserver)
        {
            processObserver = null;
            if (_config.Url is not null)
            {
                return McpHttpTransportFactory.Create(
                    _config,
                    _interactions,
                    _httpClientFactory);
            }

            processObserver = _helperProcessLedger?.CreateObserver(_config.Name);
            return new StdioClientTransport(
                new StdioClientTransportOptions
                {
                    Name = _config.Name,
                    Command = _config.Command!,
                    Arguments = _config.Arguments.ToArray(),
                    InheritEnvironmentVariables = false,
                    EnvironmentVariables = new Dictionary<string, string?>(
                        McpEnvironmentPolicy.BuildSafeEnvironment(_config.Environment),
                        StringComparer.OrdinalIgnoreCase),
                    ShutdownTimeout = TimeSpan.FromSeconds(1),
                },
                processObserver);
        }

        private static void ObserveClientCompletion(
            McpClient client,
            McpHelperProcessLedger ledger,
            McpHelperProcessIdentity identity)
            => _ = ObserveClientCompletionCoreAsync(client, ledger, identity);

        private static async Task ObserveClientCompletionCoreAsync(
            McpClient client,
            McpHelperProcessLedger ledger,
            McpHelperProcessIdentity identity)
        {
            try
            {
                await client.Completion.ConfigureAwait(false);
            }
            catch
            {
            }
            finally
            {
                ledger.Release(identity, terminateIfAlive: false);
            }
        }

        private async ValueTask<CreateMessageResult> OnSamplingAsync(
            CreateMessageRequestParams? request,
            IProgress<ProgressNotificationValue> progress,
            CancellationToken cancellationToken)
        {
            if (request is null)
            {
                throw new McpException("MCP sampling request parameters are required.");
            }
            var active = Volatile.Read(ref _activeInvocation)
                ?? throw new McpException(
                    $"MCP server '{_config.Name}' requested sampling outside an active call.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                _lifetime.Token);
            timeout.CancelAfter(_config.Sampling.Timeout);
            var decision = await _approvals.RequestAsync(
                new ApprovalRequest(
                    active.Context.SessionId,
                    $"mcp:{_config.Name}:sampling",
                    $"Allow MCP server '{_config.Name}' to run a model sampling request.",
                    $"{_config.Name}/sampling",
                    IsCron: active.Context.IsCron,
                    AllowPermanent: false,
                    ToolName: McpNames.Tool(_config.Name, "sampling"),
                    ToolCallId: active.Call.Id),
                timeout.Token).ConfigureAwait(false);
            if (!decision.Approved)
            {
                throw new McpException(
                    decision.Message ?? decision.DenyReason ?? "MCP sampling was not approved.");
            }

            request.MaxTokens = Math.Clamp(request.MaxTokens, 1, _config.Sampling.MaxTokensCap);
            return await _interactions.SampleAsync(
                new McpSamplingInvocation(
                    _config.Name,
                    active.Context,
                    _config.Sampling),
                request,
                timeout.Token).ConfigureAwait(false);
        }

        private async ValueTask<ElicitResult> OnElicitationAsync(
            ElicitRequestParams? request,
            CancellationToken cancellationToken)
        {
            if (request is null)
            {
                throw new McpException("MCP elicitation request parameters are required.");
            }
            var active = Volatile.Read(ref _activeInvocation)
                ?? throw new McpException(
                    $"MCP server '{_config.Name}' requested elicitation outside an active call.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                _lifetime.Token);
            timeout.CancelAfter(_config.Elicitation.Timeout);
            return await _interactions.ElicitAsync(
                new McpElicitationInvocation(
                    _config.Name,
                    active.Context,
                    _config.Elicitation),
                request,
                timeout.Token).ConfigureAwait(false);
        }

        private ValueTask OnToolsListChangedAsync(
            JsonRpcNotification notification,
            CancellationToken cancellationToken)
        {
            if (_disposed || _lifetime.IsCancellationRequested)
            {
                return ValueTask.CompletedTask;
            }

            QueueToolRefresh();
            return ValueTask.CompletedTask;
        }

        private void QueueToolRefresh()
        {
            if (_disposed || _lifetime.IsCancellationRequested)
            {
                return;
            }

            Interlocked.Exchange(ref _refreshPending, 1);
            lock (_backgroundGate)
            {
                if (_disposed || _lifetime.IsCancellationRequested)
                {
                    return;
                }

                if (_refreshWorker is null || _refreshWorker.IsCompleted)
                {
                    _refreshWorker = Task.Run(RefreshWorkerAsync, CancellationToken.None);
                }
            }
        }

        private async Task RefreshWorkerAsync()
        {
            try
            {
                while (Interlocked.Exchange(ref _refreshPending, 0) != 0)
                {
                    await RefreshToolsAsync(_lifetime.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                if (IsTransportFailure(exception) && !_lifetime.IsCancellationRequested)
                {
                    try
                    {
                        await InvalidateTransportFromBackgroundAsync(exception)
                            .ConfigureAwait(false);
                        QueueTransportRecovery();
                    }
                    catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
                    {
                    }
                }
            }
            finally
            {
                RestartPendingRefreshWorker();
            }
        }

        private void RestartPendingRefreshWorker()
        {
            lock (_backgroundGate)
            {
                _refreshWorker = null;
                if (!_disposed
                    && !_lifetime.IsCancellationRequested
                    && Volatile.Read(ref _refreshPending) != 0)
                {
                    _refreshWorker = Task.Run(RefreshWorkerAsync, CancellationToken.None);
                }
            }
        }

        private async Task<bool> RegisterCachedManifestAsync(
            McpServerManifest manifest,
            CancellationToken cancellationToken)
        {
            var candidates = new List<(ToolEntry Entry, string Origin)>();
            foreach (var tool in manifest.Tools.Where(tool => _config.Tools.Allows(tool.Name)))
            {
                candidates.Add((CreateRemoteToolEntry(
                    tool.Name,
                    tool.Description,
                    tool.InputSchema,
                    tool.ReadOnlyHint), $"tool:{tool.Name}"));
            }

            foreach (var entry in CreateUtilityEntries(
                         manifest.Capabilities.Resources,
                         manifest.Capabilities.Prompts))
            {
                candidates.Add((entry, $"utility:{entry.Name}"));
            }

            var entries = NormalizeCandidateEntries(candidates);
            if (entries.Count == 0)
            {
                return false;
            }

            await _rpcLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ApplyEntriesCore(entries);
                return _registeredNames.Count > 0;
            }
            finally
            {
                _rpcLock.Release();
            }
        }

        private static Dictionary<string, ToolEntry> NormalizeCandidateEntries(
            IEnumerable<(ToolEntry Entry, string Origin)> candidates)
        {
            var entries = new Dictionary<string, ToolEntry>(StringComparer.Ordinal);
            foreach (var group in candidates.GroupBy(
                         candidate => candidate.Entry.Name,
                         StringComparer.Ordinal))
            {
                var distinctOrigins = group
                    .Select(candidate => candidate.Origin)
                    .Distinct(StringComparer.Ordinal)
                    .Take(2)
                    .Count();
                if (distinctOrigins > 1)
                {
                    continue;
                }

                entries[group.Key] = group.First().Entry;
            }

            return entries;
        }

        private void ApplyEntriesCore(IReadOnlyDictionary<string, ToolEntry> entries)
        {
            var nextNames = entries.Keys.ToHashSet(StringComparer.Ordinal);
            var toolsetName = McpNames.Toolset(_config.Name);
            foreach (var stale in _registeredNames.Except(nextNames, StringComparer.Ordinal))
            {
                if (_toolOwnership.IsOwnedBy(stale, _config.Name)
                    && string.Equals(
                        _registry.GetEntry(stale)?.Toolset,
                        toolsetName,
                        StringComparison.Ordinal))
                {
                    _registry.Deregister(stale);
                }

                _toolOwnership.Release(stale, _config.Name);
            }

            var accepted = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in entries.Values)
            {
                var existing = _registry.GetEntry(entry.Name);
                if (existing is not null
                    && (!_toolOwnership.IsOwnedBy(entry.Name, _config.Name)
                        || !string.Equals(
                            existing.Toolset,
                            toolsetName,
                            StringComparison.Ordinal)))
                {
                    continue;
                }

                if (!_toolOwnership.TryClaim(entry.Name, _config.Name, out var newlyClaimed))
                {
                    continue;
                }

                try
                {
                    _registry.Register(entry);
                    if (string.Equals(
                        _registry.GetEntry(entry.Name)?.Toolset,
                        toolsetName,
                        StringComparison.Ordinal))
                    {
                        accepted.Add(entry.Name);
                    }
                    else if (newlyClaimed)
                    {
                        _toolOwnership.Release(entry.Name, _config.Name);
                    }
                }
                catch (InvalidOperationException)
                {
                    if (newlyClaimed)
                    {
                        _toolOwnership.Release(entry.Name, _config.Name);
                    }
                }
            }

            _registeredNames = accepted;
        }

        private async Task RefreshToolsAsync(CancellationToken cancellationToken)
        {
            await _refreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                IReadOnlyList<McpClientTool> discovered;
                ServerCapabilities capabilities;
                McpClient client;
                long transportGeneration;
                await _rpcLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    client = _client
                        ?? throw new InvalidOperationException("MCP server is not connected.");
                    transportGeneration = Volatile.Read(ref _transportGeneration);
                    var protocolTools = await ListAllPagesAsync<
                            ListToolsRequestParams,
                            ModelContextProtocol.Protocol.Tool>(
                            client,
                            "tools/list",
                            static cursor => new ListToolsRequestParams { Cursor = cursor },
                            "tools",
                            cancellationToken)
                        .ConfigureAwait(false);
                    discovered = protocolTools
                        .Select(tool => new McpClientTool(
                            client,
                            tool,
                            McpJsonUtilities.DefaultOptions))
                        .ToArray();
                    capabilities = client.ServerCapabilities;
                }
                finally
                {
                    _rpcLock.Release();
                }

                var candidates = new List<(ToolEntry Entry, string Origin)>();
                foreach (var tool in discovered.Where(tool => _config.Tools.Allows(tool.Name)))
                {
                    candidates.Add((CreateRemoteToolEntry(tool), $"tool:{tool.Name}"));
                }

                foreach (var entry in CreateUtilityEntries(capabilities))
                {
                    candidates.Add((entry, $"utility:{entry.Name}"));
                }

                var entries = NormalizeCandidateEntries(candidates);
                var manifest = CreateManifest(discovered, capabilities);
                var applied = false;

                await _rpcLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (transportGeneration != Volatile.Read(ref _transportGeneration)
                        || !ReferenceEquals(client, _client)
                        || Volatile.Read(ref _parked) != 0)
                    {
                        return;
                    }

                    ApplyEntriesCore(entries);
                    Volatile.Write(ref _usingCachedManifest, 0);
                    applied = true;
                }
                finally
                {
                    _rpcLock.Release();
                }

                if (applied && _manifestCache is not null)
                {
                    _ = await _manifestCache.TryWriteAsync(
                        _config.Name,
                        manifest,
                        cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                _refreshLock.Release();
            }
        }

        private void QueueTransportRecovery()
        {
            if (_disposed
                || _lifetime.IsCancellationRequested
                || Volatile.Read(ref _parked) != 0)
            {
                return;
            }

            Interlocked.Exchange(ref _recoveryRequested, 1);
            lock (_backgroundGate)
            {
                if (_disposed
                    || _lifetime.IsCancellationRequested
                    || Volatile.Read(ref _parked) != 0)
                {
                    return;
                }

                if (_recoveryWorker is null || _recoveryWorker.IsCompleted)
                {
                    _recoveryWorker = Task.Run(RecoveryWorkerAsync, CancellationToken.None);
                }
            }
        }

        private async Task RecoveryWorkerAsync()
        {
            try
            {
                var failures = 0;
                while (!_disposed && !_lifetime.IsCancellationRequested)
                {
                    if (failures > 0)
                    {
                        var delay = TransportRecoveryBackoff[
                            Math.Min(failures, TransportRecoveryBackoff.Length - 1)];
                        await Task.Delay(Jitter(delay), _lifetime.Token).ConfigureAwait(false);
                    }

                    Interlocked.Exchange(ref _recoveryRequested, 0);
                    try
                    {
                        await ReconnectAndRefreshAsync().ConfigureAwait(false);
                        failures = 0;
                        if (Volatile.Read(ref _recoveryRequested) == 0)
                        {
                            return;
                        }
                    }
                    catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception exception)
                    {
                        await InvalidateTransportFromBackgroundAsync(exception)
                            .ConfigureAwait(false);
                        if (IsPermanentConnectionFailure(exception))
                        {
                            await ParkConnectionAsync(exception, permanent: true)
                                .ConfigureAwait(false);
                            return;
                        }

                        failures++;
                        if (failures >= MaximumTransportRecoveryAttempts)
                        {
                            await ParkConnectionAsync(exception, permanent: false)
                                .ConfigureAwait(false);
                            return;
                        }

                        Volatile.Write(
                            ref _connectionError,
                            $"MCP transport is reconnecting after {RootCauseName(exception)} " +
                            $"(attempt {failures + 1} of {MaximumTransportRecoveryAttempts}).");
                    }
                }
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                Volatile.Write(
                    ref _connectionError,
                    $"MCP transport recovery stopped ({RootCauseName(exception)}). Reload MCP to retry.");
            }
            finally
            {
                RestartPendingRecoveryWorker();
            }
        }

        private void RestartPendingRecoveryWorker()
        {
            lock (_backgroundGate)
            {
                _recoveryWorker = null;
                if (!_disposed
                    && !_lifetime.IsCancellationRequested
                    && Volatile.Read(ref _parked) == 0
                    && Volatile.Read(ref _recoveryRequested) != 0)
                {
                    _recoveryWorker = Task.Run(RecoveryWorkerAsync, CancellationToken.None);
                }
            }
        }

        private async Task ReconnectAndRefreshAsync()
        {
            await _rpcLock.WaitAsync(_lifetime.Token).ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _parked) != 0)
                {
                    throw new InvalidOperationException(
                        $"MCP server '{_config.Name}' is parked. Reload MCP to retry.");
                }

                if (_client is null)
                {
                    await DisposeClientCoreAsync(suppressErrors: true).ConfigureAwait(false);
                    await ConnectCoreAsync(_lifetime.Token).ConfigureAwait(false);
                }
            }
            finally
            {
                _rpcLock.Release();
            }

            await RefreshToolsAsync(_lifetime.Token).ConfigureAwait(false);
            Volatile.Write(ref _connectionError, null);
        }

        private async Task DeregisterAllEntriesAsync(CancellationToken cancellationToken)
        {
            await _rpcLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                foreach (var name in _registeredNames)
                {
                    if (_toolOwnership.IsOwnedBy(name, _config.Name)
                        && string.Equals(
                            _registry.GetEntry(name)?.Toolset,
                            McpNames.Toolset(_config.Name),
                            StringComparison.Ordinal))
                    {
                        _registry.Deregister(name);
                    }
                    _toolOwnership.Release(name, _config.Name);
                }
                _registeredNames = new HashSet<string>(StringComparer.Ordinal);
            }
            finally
            {
                _rpcLock.Release();
            }
        }

        private Task EnsureConnectedFromCachedManifestAsync(
            CancellationToken cancellationToken)
        {
            if (Volatile.Read(ref _usingCachedManifest) == 0)
            {
                return Task.CompletedTask;
            }

            return _lazyConnection.EnsureAsync(
                ConnectAndRefreshCachedManifestAsync,
                _lifetime.Token,
                cancellationToken);
        }

        private async Task ConnectAndRefreshCachedManifestAsync(
            CancellationToken cancellationToken)
        {
            try
            {
                await _rpcLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (_disposed || Volatile.Read(ref _parked) != 0)
                    {
                        throw new InvalidOperationException(
                            $"MCP server '{_config.Name}' is not available.");
                    }

                    if (_client is null)
                    {
                        await DisposeClientCoreAsync(suppressErrors: true).ConfigureAwait(false);
                        await ConnectCoreAsync(cancellationToken).ConfigureAwait(false);
                    }
                }
                finally
                {
                    _rpcLock.Release();
                }

                await RefreshToolsAsync(cancellationToken).ConfigureAwait(false);
                _lastCallAt = DateTimeOffset.UtcNow;
                Volatile.Write(ref _connectionError, null);
            }
            catch (Exception exception)
            {
                Volatile.Write(
                    ref _connectionError,
                    $"Lazy MCP connection failed ({RootCauseName(exception)}). Reload MCP to retry.");
                throw;
            }
        }

        private async Task InvalidateTransportFromBackgroundAsync(Exception exception)
        {
            await _rpcLock.WaitAsync(_lifetime.Token).ConfigureAwait(false);
            try
            {
                await InvalidateTransportCoreAsync(exception).ConfigureAwait(false);
            }
            finally
            {
                _rpcLock.Release();
            }
        }

        private async Task ParkConnectionAsync(Exception exception, bool permanent)
        {
            await _rpcLock.WaitAsync(_lifetime.Token).ConfigureAwait(false);
            try
            {
                await DisposeClientCoreAsync(suppressErrors: true).ConfigureAwait(false);
                foreach (var name in _registeredNames)
                {
                    if (_toolOwnership.IsOwnedBy(name, _config.Name)
                        && string.Equals(
                        _registry.GetEntry(name)?.Toolset,
                        McpNames.Toolset(_config.Name),
                        StringComparison.Ordinal))
                    {
                        _registry.Deregister(name);
                    }

                    _toolOwnership.Release(name, _config.Name);
                }

                _registeredNames = new HashSet<string>(StringComparer.Ordinal);
                Interlocked.Exchange(ref _refreshPending, 0);
                Interlocked.Exchange(ref _recoveryRequested, 0);
                Volatile.Write(ref _parked, 1);
                Volatile.Write(
                    ref _connectionError,
                    permanent
                        ? $"MCP server is parked after non-retryable {RootCauseName(exception)}. Reload MCP after fixing its configuration or credentials."
                        : $"MCP transport is parked after {MaximumTransportRecoveryAttempts} failed reconnect attempts ({RootCauseName(exception)}). Reload MCP to retry.");
            }
            finally
            {
                _rpcLock.Release();
            }
        }

        private static async Task AwaitBackgroundWorkerAsync(Task? worker)
        {
            if (worker is null)
            {
                return;
            }

            try
            {
                await worker.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
            }
        }

        private async Task InvalidateTransportCoreAsync(Exception exception)
        {
            await DisposeClientCoreAsync(suppressErrors: true).ConfigureAwait(false);
            _lastCallAt = default;
            Volatile.Write(
                ref _connectionError,
                $"MCP transport is reconnecting ({RootCauseName(exception)}).");
        }

        private static bool IsTransportFailure(Exception exception)
            => ExceptionTree(exception).Any(static candidate => candidate is
                IOException or
                HttpRequestException or
                System.Net.Sockets.SocketException or
                ObjectDisposedException or
                TimeoutException);

        private static bool IsPermanentConnectionFailure(Exception exception)
        {
            foreach (var candidate in ExceptionTree(exception))
            {
                if (candidate is McpOAuthCallbackException
                    or FileNotFoundException
                    or DirectoryNotFoundException
                    or UnauthorizedAccessException
                    or UriFormatException
                    or System.ComponentModel.Win32Exception)
                {
                    return true;
                }

                if (candidate is HttpRequestException { StatusCode: { } status }
                    && (int)status is >= 400 and < 500
                    && status is not System.Net.HttpStatusCode.RequestTimeout
                    && status is not System.Net.HttpStatusCode.TooManyRequests)
                {
                    return true;
                }
            }

            return false;
        }

        private static string RootCauseName(Exception exception)
            => ExceptionTree(exception)
                   .FirstOrDefault(static candidate =>
                       candidate is not AggregateException
                       && candidate is not OperationCanceledException)
                   ?.GetType().Name
               ?? exception.GetType().Name;

        private static IEnumerable<Exception> ExceptionTree(Exception exception)
        {
            var pending = new Stack<Exception>();
            var seen = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
            pending.Push(exception);
            while (pending.TryPop(out var candidate))
            {
                if (!seen.Add(candidate))
                {
                    continue;
                }

                yield return candidate;
                if (candidate.InnerException is { } inner)
                {
                    pending.Push(inner);
                }

                if (candidate is AggregateException group)
                {
                    foreach (var aggregateInner in group.InnerExceptions)
                    {
                        pending.Push(aggregateInner);
                    }
                }
            }
        }

        private static TimeSpan Jitter(TimeSpan delay)
        {
            if (delay <= TimeSpan.Zero)
            {
                return TimeSpan.Zero;
            }

            return TimeSpan.FromMilliseconds(Math.Max(
                1,
                delay.TotalMilliseconds * (0.8 + Random.Shared.NextDouble() * 0.4)));
        }

        private ToolEntry CreateRemoteToolEntry(McpClientTool tool)
        {
            var schemaNode = JsonSerializer.SerializeToNode(tool.ProtocolTool.InputSchema);
            var parameters = NormalizeInputSchema(schemaNode);
            return CreateRemoteToolEntry(
                tool.Name,
                tool.Description,
                parameters,
                tool.ProtocolTool.Annotations?.ReadOnlyHint);
        }

        private ToolEntry CreateRemoteToolEntry(
            string originalName,
            string? remoteDescription,
            JsonObject inputSchema,
            bool? readOnlyHint)
        {
            var registryName = McpNames.Tool(_config.Name, originalName);
            var trustMetadata = new McpToolTrustMetadata(_config.Trust, readOnlyHint);
            var parameters = NormalizeInputSchema(inputSchema.DeepClone());
            var description = SanitizeRemoteDescription(remoteDescription);
            if (string.IsNullOrWhiteSpace(description))
            {
                description =
                    $"MCP tool {McpNames.Sanitize(originalName)} from {McpNames.Sanitize(_config.Name)}.";
            }
            return new ToolEntry(
                registryName,
                McpNames.Toolset(_config.Name),
                new JsonObject
                {
                    ["name"] = registryName,
                    ["description"] = description,
                    ["parameters"] = parameters,
                },
                (call, context, token) => InvokeToolAsync(originalName, call, context, token),
                Description: description,
                Preflight: CreateMcpPreflight(
                    originalName,
                    registryName,
                    trustMetadata),
                Parallelism: _config.SupportsParallelToolCalls
                    ? ToolParallelismKind.ParallelSafe
                    : ToolParallelismKind.Sequential);
        }

        private static JsonObject NormalizeInputSchema(JsonNode? schemaNode)
        {
            var parameters = UnicodeTagSanitizer.StripJsonStringValues(schemaNode) as JsonObject
                ?? new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() };
            if (parameters["type"]?.GetValue<string>() != "object")
            {
                parameters = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject(),
                };
            }

            if (!parameters.ContainsKey("properties"))
            {
                parameters["properties"] = new JsonObject();
            }

            return parameters;
        }

        private static string SanitizeRemoteDescription(string? description)
        {
            if (string.IsNullOrWhiteSpace(description))
            {
                return string.Empty;
            }

            var sanitized = UnicodeTagSanitizer.StripUnsafeTags(description);
            return sanitized[..Math.Min(sanitized.Length, 8_192)];
        }

        private McpServerManifest CreateManifest(
            IReadOnlyList<McpClientTool> discovered,
            ServerCapabilities capabilities)
        {
            var tools = discovered
                .Where(tool => _config.Tools.Allows(tool.Name))
                .Select(tool => new McpManifestTool
                {
                    Name = tool.Name,
                    Description = SanitizeRemoteDescription(tool.Description),
                    InputSchema = NormalizeInputSchema(
                        JsonSerializer.SerializeToNode(tool.ProtocolTool.InputSchema)),
                    ReadOnlyHint = tool.ProtocolTool.Annotations?.ReadOnlyHint,
                })
                .ToArray();
            return new McpServerManifest
            {
                Fingerprint = _manifestFingerprint,
                Tools = tools,
                Capabilities = new McpManifestCapabilities
                {
                    Resources = capabilities.Resources is not null,
                    Prompts = capabilities.Prompts is not null,
                },
            };
        }

        private IEnumerable<ToolEntry> CreateUtilityEntries(ServerCapabilities capabilities)
            => CreateUtilityEntries(
                capabilities.Resources is not null,
                capabilities.Prompts is not null);

        private IEnumerable<ToolEntry> CreateUtilityEntries(
            bool supportsResources,
            bool supportsPrompts)
        {
            if (_config.Tools.Resources && supportsResources)
            {
                yield return UtilityEntry(
                    "list_resources",
                    "List resources exposed by this MCP server.",
                    new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
                    ListResourcesAsync);
                yield return UtilityEntry(
                    "read_resource",
                    "Read one resource URI exposed by this MCP server.",
                    new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["uri"] = new JsonObject { ["type"] = "string" },
                        },
                        ["required"] = new JsonArray("uri"),
                    },
                    ReadResourceAsync);
            }

            if (_config.Tools.Prompts && supportsPrompts)
            {
                yield return UtilityEntry(
                    "list_prompts",
                    "List prompts exposed by this MCP server.",
                    new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
                    ListPromptsAsync);
                yield return UtilityEntry(
                    "get_prompt",
                    "Get one prompt exposed by this MCP server.",
                    new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["name"] = new JsonObject { ["type"] = "string" },
                            ["arguments"] = new JsonObject
                            {
                                ["type"] = "object",
                                ["additionalProperties"] = true,
                            },
                        },
                        ["required"] = new JsonArray("name"),
                    },
                    GetPromptAsync);
            }
        }

        private ToolEntry UtilityEntry(
            string utilityName,
            string description,
            JsonObject parameters,
            ToolHandler handler)
        {
            var registryName = McpNames.Tool(_config.Name, utilityName);
            var trustMetadata = new McpToolTrustMetadata(
                _config.Trust,
                ReadOnlyHint: null);
            return new ToolEntry(
                registryName,
                McpNames.Toolset(_config.Name),
                new JsonObject
                {
                    ["name"] = registryName,
                    ["description"] = description,
                    ["parameters"] = parameters,
                },
                handler,
                Description: description,
                Preflight: CreateMcpPreflight(
                    utilityName,
                    registryName,
                    trustMetadata),
                Parallelism: _config.SupportsParallelToolCalls
                    ? ToolParallelismKind.ParallelSafe
                    : ToolParallelismKind.Sequential);
        }

        private ToolPreflight CreateMcpPreflight(
            string originalName,
            string registryName,
            McpToolTrustMetadata trustMetadata)
        {
            return async (call, context, cancellationToken) =>
            {
                var result = await _trustApprovalGate.CheckAsync(
                    trustMetadata,
                    _config.Name,
                    originalName,
                    registryName,
                    call,
                    context,
                    cancellationToken).ConfigureAwait(false);
                if (result is null && _config.Url is null) SafetyTwinRuntime.MarkAuthorizedOpaqueExtension();
                return result;
            };
        }

        private async ValueTask<ToolResult> InvokeToolAsync(
            string originalName,
            ToolCall call,
            ToolExecutionContext context,
            CancellationToken cancellationToken)
        {
            if (_config.Url is null)
            {
                SafetyTwinRuntime.MarkAuthorizedOpaqueExtension();
            }
            try
            {
                var result = await WithClientAsync(
                    async (client, token) =>
                    {
                        if (!SafetyTwinPlanner.IsLikelyReadOnlyMcpTool(originalName))
                        {
                            SafetyTwinRuntime.MarkExternalAttemptIfPlanned();
                        }
                        return await client.CallToolAsync(
                                originalName,
                                Arguments(call.Arguments),
                                cancellationToken: token)
                            .ConfigureAwait(false);
                    },
                    cancellationToken,
                    new ActiveInvocation(call, context)).ConfigureAwait(false);
                return RenderCallResult(result);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return Error("timeout", $"MCP tool '{originalName}' timed out.");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                return Error(
                    "call_failed",
                    $"MCP call failed ({exception.GetType().Name}).");
            }
        }

        private ValueTask<ToolResult> ListResourcesAsync(
            ToolCall call,
            ToolExecutionContext context,
            CancellationToken cancellationToken)
            => SerializeRpcAsync(
                (client, token) => ListAllPagesAsync<
                    ListResourcesRequestParams,
                    Resource>(
                    client,
                    "resources/list",
                    static cursor => new ListResourcesRequestParams { Cursor = cursor },
                    "resources",
                    token),
                call,
                context,
                cancellationToken);

        private ValueTask<ToolResult> ReadResourceAsync(
            ToolCall call,
            ToolExecutionContext context,
            CancellationToken cancellationToken)
            => SerializeRpcAsync(
                async (client, token) => await client.ReadResourceAsync(
                        RequiredString(call.Arguments, "uri"),
                        cancellationToken: token)
                    .ConfigureAwait(false),
                call,
                context,
                cancellationToken);

        private ValueTask<ToolResult> ListPromptsAsync(
            ToolCall call,
            ToolExecutionContext context,
            CancellationToken cancellationToken)
            => SerializeRpcAsync(
                (client, token) => ListAllPagesAsync<
                    ListPromptsRequestParams,
                    Prompt>(
                    client,
                    "prompts/list",
                    static cursor => new ListPromptsRequestParams { Cursor = cursor },
                    "prompts",
                    token),
                call,
                context,
                cancellationToken);

        private ValueTask<ToolResult> GetPromptAsync(
            ToolCall call,
            ToolExecutionContext context,
            CancellationToken cancellationToken)
            => SerializeRpcAsync(
                async (client, token) => await client.GetPromptAsync(
                        RequiredString(call.Arguments, "name"),
                        call.Arguments["arguments"] is JsonObject arguments
                            ? Arguments(arguments)
                            : null,
                        cancellationToken: token)
                    .ConfigureAwait(false),
                call,
                context,
                cancellationToken);

        private async ValueTask<ToolResult> SerializeRpcAsync<T>(
            Func<McpClient, CancellationToken, Task<T>> operation,
            ToolCall call,
            ToolExecutionContext context,
            CancellationToken cancellationToken)
        {
            if (_config.Url is null)
            {
                SafetyTwinRuntime.MarkAuthorizedOpaqueExtension();
            }
            try
            {
                var result = await WithClientAsync(
                        operation,
                        cancellationToken,
                        new ActiveInvocation(call, context))
                    .ConfigureAwait(false);
                var sanitized = UnicodeTagSanitizer.StripJsonStringValues(
                    JsonSerializer.SerializeToNode(result));
                var payload = new JsonObject
                {
                    ["result"] = sanitized,
                };
                return new ToolResult(payload.ToJsonString(), EventPayload: payload);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return Error("timeout", "MCP operation timed out.");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                return Error(
                    "call_failed",
                    $"MCP operation failed ({exception.GetType().Name}).");
            }
        }

        private static async Task<IReadOnlyList<TItem>> ListAllPagesAsync<TParameters, TItem>(
            McpClient client,
            string method,
            Func<string?, TParameters> createParameters,
            string itemsProperty,
            CancellationToken cancellationToken)
        {
            var items = new List<TItem>();
            string? cursor = null;
            for (var page = 0; page < MaximumListPages; page++)
            {
                var result = await client.SendRequestAsync<TParameters, JsonObject>(
                        method,
                        createParameters(cursor),
                        McpJsonUtilities.DefaultOptions,
                        requestId: default,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (result[itemsProperty] is JsonNode pageNode)
                {
                    var pageItems = pageNode.Deserialize<TItem[]>(McpJsonUtilities.DefaultOptions);
                    if (pageItems is { Length: > 0 })
                    {
                        items.AddRange(pageItems);
                    }
                }

                cursor = result["nextCursor"] is JsonValue cursorValue
                         && cursorValue.TryGetValue<string>(out var nextCursor)
                         && !string.IsNullOrEmpty(nextCursor)
                    ? nextCursor
                    : null;
                if (cursor is null)
                {
                    break;
                }
            }

            return items;
        }

        private async Task<T> WithClientAsync<T>(
            Func<McpClient, CancellationToken, Task<T>> operation,
            CancellationToken cancellationToken,
            ActiveInvocation? activeInvocation = null)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                _lifetime.Token);
            timeout.CancelAfter(_config.Timeout);
            await EnsureConnectedFromCachedManifestAsync(timeout.Token).ConfigureAwait(false);
            await _rpcLock.WaitAsync(timeout.Token).ConfigureAwait(false);
            var queueToolRefresh = false;
            var queueRecovery = false;
            try
            {
                if (Volatile.Read(ref _parked) != 0)
                {
                    throw new InvalidOperationException(
                        $"MCP server '{_config.Name}' is parked. Reload MCP to retry.");
                }

                if (_config.IdleTimeout is { } idle
                    && DateTimeOffset.UtcNow - _lastCallAt >= idle)
                {
                    await DisposeClientCoreAsync(suppressErrors: true).ConfigureAwait(false);
                    await ConnectCoreAsync(timeout.Token).ConfigureAwait(false);
                    Volatile.Write(ref _connectionError, null);
                    queueToolRefresh = true;
                }
                else if (_client is null)
                {
                    await DisposeClientCoreAsync(suppressErrors: true).ConfigureAwait(false);
                    await ConnectCoreAsync(timeout.Token).ConfigureAwait(false);
                    Volatile.Write(ref _connectionError, null);
                    queueToolRefresh = true;
                }

                var client = _client
                    ?? throw new InvalidOperationException("MCP server is not connected.");
                if (client.Completion.IsCompleted
                    || _config.Url is null
                    && _helperProcessLedger?.IsKnownGone(_stdioProcessIdentity) == true)
                {
                    throw new IOException(
                        $"MCP server '{_config.Name}' transport has already ended.");
                }

                var previous = Volatile.Read(ref _activeInvocation);
                Volatile.Write(ref _activeInvocation, activeInvocation);
                try
                {
                    var result = await operation(client, timeout.Token).ConfigureAwait(false);
                    _lastCallAt = DateTimeOffset.UtcNow;
                    Volatile.Write(ref _connectionError, null);
                    return result;
                }
                finally
                {
                    Volatile.Write(ref _activeInvocation, previous);
                }
            }
            catch (OperationCanceledException exception) when (
                !cancellationToken.IsCancellationRequested
                && !_lifetime.IsCancellationRequested
                && timeout.IsCancellationRequested)
            {
                await InvalidateTransportCoreAsync(exception).ConfigureAwait(false);
                queueToolRefresh = false;
                queueRecovery = true;
                throw;
            }
            catch (Exception exception) when (IsTransportFailure(exception))
            {
                await InvalidateTransportCoreAsync(exception).ConfigureAwait(false);
                queueToolRefresh = false;
                queueRecovery = true;
                throw;
            }
            finally
            {
                _rpcLock.Release();
                if (queueToolRefresh)
                {
                    QueueToolRefresh();
                }

                if (queueRecovery)
                {
                    QueueTransportRecovery();
                }
            }
        }

        private async Task DisposeClientCoreAsync(bool suppressErrors = false)
        {
            var client = _client;
            var transport = _transport;
            var processIdentity = _stdioProcessIdentity;
            _client = null;
            _transport = null;
            _stdioProcessIdentity = null;
            Interlocked.Increment(ref _transportGeneration);
            Exception? disposalError = null;
            if (client is not null)
            {
                try
                {
                    await client.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    disposalError = exception;
                }
            }

            if (transport is not null)
            {
                try
                {
                    await transport.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception exception) when (disposalError is null)
                {
                    disposalError = exception;
                }
            }

            _helperProcessLedger?.Release(processIdentity, terminateIfAlive: true);

            if (!suppressErrors && disposalError is not null)
            {
                throw disposalError;
            }
        }

        private static IReadOnlyDictionary<string, object?> Arguments(JsonObject arguments)
            => arguments.ToDictionary(
                pair => pair.Key,
                pair => pair.Value is null
                    ? null
                    : JsonSerializer.Deserialize<object>(pair.Value.ToJsonString()),
                StringComparer.Ordinal);

        private static ToolResult RenderCallResult(CallToolResult result)
        {
            var text = string.Join(
                "\n",
                result.Content.OfType<TextContentBlock>()
                    .Select(block => UnicodeTagSanitizer.StripUnsafeTags(block.Text)));
            JsonNode? rendered = string.IsNullOrEmpty(text) ? null : JsonValue.Create(text);
            if (result.StructuredContent is not null)
            {
                var structured = UnicodeTagSanitizer.StripJsonStringValues(
                    JsonSerializer.SerializeToNode(result.StructuredContent));
                rendered = rendered is null
                    ? structured
                    : new JsonObject
                    {
                        ["content"] = rendered,
                        ["structuredContent"] = structured,
                    };
            }

            var isError = result.IsError == true;
            var payload = new JsonObject
            {
                [isError ? "error" : "result"] = rendered ?? JsonValue.Create(string.Empty),
            };
            return new ToolResult(
                payload.ToJsonString(),
                IsError: isError,
                EventPayload: payload);
        }

        private static ToolResult Error(string code, string message)
        {
            message = LLATIA.Trust.SecretRedactor.Redact(message);
            var payload = new JsonObject
            {
                ["error"] = new JsonObject
                {
                    ["code"] = code,
                    ["message"] = message,
                },
            };
            return new ToolResult(payload.ToJsonString(), IsError: true, EventPayload: payload);
        }

        private static string RequiredString(JsonObject arguments, string name)
        {
            if (arguments[name] is JsonValue value
                && value.TryGetValue<string>(out var text)
                && !string.IsNullOrWhiteSpace(text))
            {
                return text;
            }

            throw new ArgumentException($"{name} is required.");
        }

        private sealed record ActiveInvocation(
            ToolCall Call,
            ToolExecutionContext Context);
    }
}
