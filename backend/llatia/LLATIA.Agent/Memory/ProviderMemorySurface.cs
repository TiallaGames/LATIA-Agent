
namespace LLATIA.Agent.Memory;

public enum MemoryShutdownDrainStatus
{
    NotStarted,
    Draining,
    Drained,
    TimedOut,
}

public sealed record MemoryShutdownDrainState(
    MemoryShutdownDrainStatus Status,
    int ProviderCount,
    int ActiveProviders,
    int FailedProviders)
{
    public static MemoryShutdownDrainState NotStarted { get; } = new(
        MemoryShutdownDrainStatus.NotStarted,
        ProviderCount: 0,
        ActiveProviders: 0,
        FailedProviders: 0);
}

public sealed class ProviderMemorySurface : IMemorySurface, IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly IMemorySurface _workingMemory;
    private readonly IReadOnlyList<IMemoryProvider> _providers;
    private readonly MemoryCurator? _curator;
    private readonly IMemoryQueryRewriter? _queryRewriter;
    private readonly ProviderMemorySurfaceOptions _options;
    private readonly Dictionary<IMemoryProvider, ProviderPrefetchAttempt> _providerPrefetches = [];
    private readonly SemaphoreSlim _prepareGate = new(1, 1);
    private readonly CancellationTokenSource _maintenanceStop = new();
    private Task _maintenanceTail = Task.CompletedTask;
    private string _preparedSessionId = string.Empty;
    private string _recallBlock = string.Empty;
    private MemoryShutdownDrainState _shutdownDrainState = MemoryShutdownDrainState.NotStarted;
    private int _turnNumber;
    private bool _disposed;

    public ProviderMemorySurface(
        IMemorySurface workingMemory,
        IReadOnlyList<IMemoryProvider> providers,
        MemoryCurator? curator = null,
        IMemoryQueryRewriter? queryRewriter = null,
        ProviderMemorySurfaceOptions? options = null)
    {
        _workingMemory = workingMemory ?? throw new ArgumentNullException(nameof(workingMemory));
        ArgumentNullException.ThrowIfNull(providers);
        _providers = providers
            .Where(provider => provider is not null)
            .Distinct()
            .ToArray();
        _curator = curator;
        _queryRewriter = queryRewriter;
        _options = options ?? new ProviderMemorySurfaceOptions();
        if (_options.PrefetchTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "The provider prefetch timeout must be positive.");
        }
        if (_options.ShutdownDrainTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "The shutdown drain timeout must be positive.");
        }
        if (_options.CheckpointTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "The memory checkpoint timeout must be positive.");
    }

    public int PreCompressCheckpointApiVersion
    {
        get
        {
            var active = _providers.Where(SafeAvailable).ToArray();
            return active.Length > 0
                   && active.All(provider =>
                       provider.PreCompressCheckpointApiVersion
                       >= MemoryCheckpointContract.CurrentApiVersion)
                ? MemoryCheckpointContract.CurrentApiVersion
                : 1;
        }
    }

    public MemoryShutdownDrainState ShutdownDrainState
    {
        get
        {
            lock (_gate)
            {
                return _shutdownDrainState;
            }
        }
    }

    public async ValueTask PrepareTurnAsync(
        string sessionId,
        string userMessage,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(userMessage);
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _prepareGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                _preparedSessionId = string.Empty;
                _recallBlock = string.Empty;
            }
            await _workingMemory.PrepareTurnAsync(
                sessionId,
                userMessage,
                cancellationToken).ConfigureAwait(false);
            var turn = Interlocked.Increment(ref _turnNumber);
            var recallQuery = await RewriteQueryAsync(MemoryProviderBoundary.Text(userMessage), cancellationToken)
                .ConfigureAwait(false);
            recallQuery = MemoryProviderBoundary.Text(recallQuery);
            var blocks = new List<string>();
            foreach (var provider in _providers)
            {
                if (!SafeAvailable(provider))
                {
                    continue;
                }

                try
                {
                    var block = await InvokeProviderAsync(
                        provider,
                        async token =>
                        {
                            await provider.OnTurnStartAsync(turn, token).ConfigureAwait(false);
                            var guidance = await provider.GetSystemPromptBlockAsync(token).ConfigureAwait(false);
                            var recall = await provider.PrefetchAsync(recallQuery, sessionId, token).ConfigureAwait(false);
                            return string.Join("\n\n", new[] { BoundProviderBlock(guidance), MemoryProviderBoundary.Recall(recall) }
                                .Where(value => value.Length > 0));
                        }, _options.PrefetchTimeout, cancellationToken)
                        .ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(block))
                    {
                        blocks.Add(block.Trim());
                    }
                }
                catch (TimeoutException)
                {
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                }
            }

            lock (_gate)
            {
                _preparedSessionId = sessionId;
                _recallBlock = string.Join("\n\n", blocks);
            }
        }
        finally
        {
            _prepareGate.Release();
        }
    }

    public async ValueTask<MemoryTurnSnapshot> GetContextAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ObjectDisposedException.ThrowIf(_disposed, this);
        var working = await _workingMemory
            .GetContextAsync(sessionId, cancellationToken)
            .ConfigureAwait(false);
        var blocks = new List<string>();
        if (!string.IsNullOrWhiteSpace(working.SystemContext))
        {
            blocks.Add(working.SystemContext.Trim());
        }

        bool prepared;
        lock (_gate)
        {
            prepared = string.Equals(_preparedSessionId, sessionId, StringComparison.Ordinal);
            if (prepared && !string.IsNullOrWhiteSpace(_recallBlock)) blocks.Add(_recallBlock);
        }

        foreach (var provider in prepared ? Array.Empty<IMemoryProvider>() : _providers)
        {
            if (!SafeAvailable(provider))
            {
                continue;
            }

            try
            {
                var block = await InvokeProviderAsync(provider, provider.GetSystemPromptBlockAsync,
                    _options.PrefetchTimeout, cancellationToken)
                    .ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(block))
                {
                    blocks.Add(BoundProviderBlock(block));
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
            }
        }

        return working with { SystemContext = string.Join("\n\n", blocks) };
    }

    public async ValueTask OnTurnCompletedAsync(
        string sessionId,
        string userMessage,
        string? assistantMessage,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(userMessage);
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _workingMemory
            .OnTurnCompletedAsync(sessionId, userMessage, assistantMessage, cancellationToken)
            .ConfigureAwait(false);

        foreach (var provider in _providers)
        {
            if (!SafeAvailable(provider))
            {
                continue;
            }

            try
            {
                await InvokeProviderAsync(provider, async token =>
                {
                    await provider.SyncTurnAsync(MemoryProviderBoundary.Text(userMessage), MemoryProviderBoundary.Text(assistantMessage), sessionId,
                        cancellationToken: token).ConfigureAwait(false);
                    return string.Empty;
                }, _options.PrefetchTimeout, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
            }
        }

        lock (_gate)
        {
            _preparedSessionId = string.Empty;
            _recallBlock = string.Empty;
            if (_curator is not null && _maintenanceTail.IsCompleted)
            {
                var previous = _maintenanceTail;
                _maintenanceTail = Task.Run(
                    () => RunMaintenanceAfterAsync(previous, sessionId),
                    CancellationToken.None);
            }
        }
    }

    public async ValueTask OnSessionReboundAsync(string previousSessionId, string sessionId,
        CancellationToken cancellationToken = default)
    {
        await _workingMemory.OnSessionReboundAsync(previousSessionId, sessionId, cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            if (string.Equals(_preparedSessionId, previousSessionId, StringComparison.Ordinal))
                _preparedSessionId = sessionId;
        }
        foreach (var provider in _providers.Where(SafeAvailable))
        {
            try
            {
                await InvokeProviderAsync(provider, async token =>
                {
                    await provider.OnSessionSwitchAsync(sessionId, previousSessionId, cancellationToken: token)
                        .ConfigureAwait(false);
                    return string.Empty;
                }, _options.PrefetchTimeout, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch { }
        }
    }

    public async ValueTask<string> OnPreCompressAsync(
        string sessionId,
        IReadOnlyList<System.Text.Json.Nodes.JsonObject> messages,
        CancellationToken cancellationToken = default)
        => await OnPreCompressAsync(
                MemoryPreCompressRequest.Create(sessionId, messages),
                cancellationToken)
            .ConfigureAwait(false);

    public async ValueTask<string> OnPreCompressAsync(
        MemoryPreCompressRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SessionId);
        ArgumentNullException.ThrowIfNull(request.Messages);
        ObjectDisposedException.ThrowIf(_disposed, this);
        var blocks = new List<string>();
        var working = await _workingMemory.OnPreCompressAsync(
            request.SessionId,
            request.Messages,
            cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(working)) blocks.Add(working.Trim());

        var activeProviders = _providers.Where(SafeAvailable).ToArray();
        if (request.RequireCheckpoint && activeProviders.Length == 0)
        {
            throw new MemoryCheckpointUnavailableException(
                "Required pre-compression memory checkpoint is unavailable because no durable memory provider is active.");
        }

        foreach (var provider in activeProviders)
        {
            if (request.RequireCheckpoint
                && provider.PreCompressCheckpointApiVersion < request.CheckpointApiVersion)
            {
                throw new MemoryCheckpointUnavailableException(
                    $"Required pre-compression memory checkpoint API v{request.CheckpointApiVersion} is not supported by the active provider.");
            }

            try
            {
                var safeRequest = MemoryProviderBoundary.Checkpoint(request);
                var block = await InvokeProviderAsync(provider, token => provider.OnPreCompressAsync(safeRequest, token),
                    _options.CheckpointTimeout, cancellationToken)
                    .ConfigureAwait(false);
                if (block is null && request.RequireCheckpoint)
                    throw new MemoryCheckpointUnavailableException("Required memory checkpoint is waiting for a previous provider operation.");
                if (!string.IsNullOrWhiteSpace(block)) blocks.Add(BoundProviderBlock(block));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                if (request.RequireCheckpoint)
                {
                    throw new MemoryCheckpointUnavailableException(
                        "Required pre-compression memory checkpoint failed; the original context was preserved.",
                        exception);
                }

            }
        }

        return string.Join("\n\n", blocks);
    }

    public async ValueTask OnSessionEndAsync(
        string sessionId,
        IReadOnlyList<System.Text.Json.Nodes.JsonObject> messages,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(messages);
        await _workingMemory.OnSessionEndAsync(sessionId, messages, cancellationToken)
            .ConfigureAwait(false);
        foreach (var provider in _providers)
        {
            if (!SafeAvailable(provider)) continue;
            try
            {
                await InvokeProviderAsync(provider, async token =>
                {
                    await provider.OnSessionEndAsync(MemoryProviderBoundary.Messages(messages), token).ConfigureAwait(false);
                    return string.Empty;
                }, _options.ShutdownDrainTimeout, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        IReadOnlyList<IMemoryProvider> providers;
        IReadOnlyDictionary<IMemoryProvider, ProviderPrefetchAttempt> prefetches;
        Task maintenance;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            providers = _providers;
            prefetches = new Dictionary<IMemoryProvider, ProviderPrefetchAttempt>(_providerPrefetches);
            maintenance = _maintenanceTail;
            _preparedSessionId = string.Empty;
            _recallBlock = string.Empty;
            _shutdownDrainState = new MemoryShutdownDrainState(
                MemoryShutdownDrainStatus.Draining,
                providers.Count,
                providers.Count,
                FailedProviders: 0);
        }

        _maintenanceStop.Cancel();
        foreach (var attempt in prefetches.Values)
        {
            attempt.Cancel();
        }
        try { await maintenance.WaitAsync(_options.ShutdownDrainTimeout).ConfigureAwait(false); }
        catch {                                                                 }

        var drains = providers
            .Select(provider => Task.Run(
                () => DisposeProviderAfterPrefetchAsync(
                    provider,
                    prefetches.GetValueOrDefault(provider)),
                CancellationToken.None))
            .ToArray();
        try
        {
            var outcomes = await Task.WhenAll(drains)
                .WaitAsync(_options.ShutdownDrainTimeout)
                .ConfigureAwait(false);
            lock (_gate)
            {
                _shutdownDrainState = new MemoryShutdownDrainState(
                    MemoryShutdownDrainStatus.Drained,
                    providers.Count,
                    ActiveProviders: 0,
                    FailedProviders: outcomes.Count(success => !success));
            }
        }
        catch (TimeoutException)
        {
            lock (_gate)
            {
                _shutdownDrainState = new MemoryShutdownDrainState(
                    MemoryShutdownDrainStatus.TimedOut,
                    providers.Count,
                    ActiveProviders: drains.Count(task => !task.IsCompleted),
                    FailedProviders: drains.Count(task =>
                        task.IsCompletedSuccessfully && !task.Result));
            }
        }

        _maintenanceStop.Dispose();
    }

    private async ValueTask<string> RewriteQueryAsync(
        string userMessage,
        CancellationToken cancellationToken)
    {
        if (!_options.QueryRewriteEnabled || _queryRewriter is null)
        {
            return userMessage;
        }

        try
        {
            var rewritten = await _queryRewriter
                .RewriteAsync(userMessage, cancellationToken)
                .ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(rewritten) ? userMessage : rewritten.Trim();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return userMessage;
        }
    }

    private async Task<string?> InvokeProviderAsync(
        IMemoryProvider provider, Func<CancellationToken, ValueTask<string>> action,
        TimeSpan timeout, CancellationToken cancellationToken)
    {
        var attempt = StartProviderCall(provider, action, cancellationToken);
        if (attempt is null) return null;
        try { return await attempt.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false); }
        catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
        {
            attempt.Cancel();
            throw;
        }
    }

    private static string BoundProviderBlock(string? block)
    {
        const int limit = 8_000;
        if (string.IsNullOrWhiteSpace(block)) return string.Empty;
        var clean = LLATIA.Trust.SecretRedactor.Redact(block.Trim());
        return clean.Length <= limit ? clean : clean[..limit] + "\n[Memory provider context abbreviated.]";
    }

    private ProviderPrefetchAttempt? StartProviderCall(
        IMemoryProvider provider,
        Func<CancellationToken, ValueTask<string>> action,
        CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_providerPrefetches.TryGetValue(provider, out var existing))
            {
                if (!existing.Task.IsCompleted)
                {
                    return null;
                }

                _providerPrefetches.Remove(provider);
                existing.Dispose();
            }

            var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var task = Task.Run(
                async () => await action(deadline.Token).ConfigureAwait(false),
                CancellationToken.None);
            var attempt = new ProviderPrefetchAttempt(task, deadline);
            _providerPrefetches[provider] = attempt;
            _ = ObserveProviderPrefetchAsync(provider, attempt);
            return attempt;
        }
    }

    private async Task ObserveProviderPrefetchAsync(
        IMemoryProvider provider,
        ProviderPrefetchAttempt attempt)
    {
        try
        {
            await attempt.Task.ConfigureAwait(false);
        }
        catch
        {
        }
        finally
        {
            lock (_gate)
            {
                if (_providerPrefetches.TryGetValue(provider, out var current)
                    && ReferenceEquals(current, attempt))
                {
                    _providerPrefetches.Remove(provider);
                }
            }

            attempt.Dispose();
        }
    }

    private static async Task<bool> DisposeProviderAfterPrefetchAsync(
        IMemoryProvider provider,
        ProviderPrefetchAttempt? prefetch)
    {
        try
        {
            if (prefetch is not null)
            {
                try { await prefetch.Task.ConfigureAwait(false); }
                catch {                                             }
            }

            await provider.DisposeAsync().ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task RunMaintenanceAfterAsync(Task previous, string sessionId)
    {
        try
        {
            await previous.ConfigureAwait(false);
            await _curator!.RunIfDueAsync(sessionId, _maintenanceStop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_maintenanceStop.IsCancellationRequested)
        {
        }
        catch
        {
        }
    }

    private static bool SafeAvailable(IMemoryProvider provider)
    {
        try
        {
            return provider.IsAvailable();
        }
        catch
        {
            return false;
        }
    }

    private sealed class ProviderPrefetchAttempt(
        Task<string> task,
        CancellationTokenSource cancellation) : IDisposable
    {
        private int _disposed;

        public Task<string> Task { get; } = task;

        public void Cancel()
        {
            try { cancellation.Cancel(); }
            catch (Exception exception) when (exception is ObjectDisposedException or AggregateException) { }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                cancellation.Dispose();
            }
        }
    }
}
