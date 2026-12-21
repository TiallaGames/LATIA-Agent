
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Core.Ai;

public enum EngineUnloadReason
{
    Idle = 0,
    Manual = 1,
    Disposed = 2
}

public sealed class EngineLifecycleManager : IAiEngine
{
    private readonly Func<CancellationToken, Task<IAiEngine>> _engineFactory;
    private readonly TimeSpan _idleTimeout;
    private readonly TimeSpan _pollInterval;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private IAiEngine? _inner;
    private int _inFlight;
    private long _lastActivityTicks = DateTime.UtcNow.Ticks;

    private readonly CancellationTokenSource _cts = new();
    private readonly Task? _idleLoop;
    private volatile bool _disposed;

    private AiEngineKind _kind = AiEngineKind.Local;
    private string _modelId = "(unloaded)";

    public event Action? ModelLoaded;

    public event Action<EngineUnloadReason>? ModelUnloaded;

    public bool IsLoaded => _inner is not null;

    public EngineLifecycleManager(
        Func<CancellationToken, Task<IAiEngine>> engineFactory,
        TimeSpan idleTimeout,
        TimeSpan? pollInterval = null)
    {
        _engineFactory = engineFactory ?? throw new ArgumentNullException(nameof(engineFactory));
        _idleTimeout = idleTimeout;
        _pollInterval = pollInterval ?? TimeSpan.FromSeconds(15);

        if (_idleTimeout > TimeSpan.Zero)
            _idleLoop = Task.Run(IdleLoopAsync);
    }


    public AiEngineKind Kind => _kind;
    public string ModelId => _inner?.ModelId ?? _modelId;
    public bool IsReady => !_disposed;
    public AiFinishReason LastFinishReason => _inner?.LastFinishReason ?? AiFinishReason.Unknown;

    public void Touch() => Interlocked.Exchange(ref _lastActivityTicks, DateTime.UtcNow.Ticks);

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
        => await EnsureLoadedAsync(reserve: false, cancellationToken).ConfigureAwait(false);

    public async IAsyncEnumerable<string> InferStreamAsync(
        AiChatRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var engine = await EnsureLoadedAsync(reserve: true, cancellationToken).ConfigureAwait(false);
        Touch();
        try
        {
            await foreach (var token in engine.InferStreamAsync(request, cancellationToken).ConfigureAwait(false))
                yield return token;
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
            Touch();
        }
    }


    private async Task<IAiEngine> EnsureLoadedAsync(bool reserve, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_inner is null)
            {
                var engine = await _engineFactory(ct).ConfigureAwait(false)
                             ?? throw new InvalidOperationException("Engine factory returned null.");
                _kind = engine.Kind;
                _modelId = engine.ModelId;
                _inner = engine;
                SafeRaise(ModelLoaded);
            }

            if (reserve) Interlocked.Increment(ref _inFlight);
            Touch();
            return _inner;
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task UnloadAsync(EngineUnloadReason reason = EngineUnloadReason.Manual)
        => UnloadCoreAsync(reason, force: reason == EngineUnloadReason.Disposed);

    private async Task UnloadCoreAsync(EngineUnloadReason reason, bool force)
    {
        IAiEngine? toDispose;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_inner is null) return;
            if (!force && Volatile.Read(ref _inFlight) > 0) return;
            toDispose = _inner;
            _modelId = _inner.ModelId;
            _inner = null;
        }
        finally
        {
            _gate.Release();
        }

        await toDispose.DisposeAsync().ConfigureAwait(false);
        SafeRaise(ModelUnloaded, reason);
    }

    private async Task IdleLoopAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(_pollInterval);
            while (await timer.WaitForNextTickAsync(_cts.Token).ConfigureAwait(false))
            {
                if (_inner is null) continue;
                if (Volatile.Read(ref _inFlight) > 0) continue;
                var idle = DateTime.UtcNow - new DateTime(Interlocked.Read(ref _lastActivityTicks), DateTimeKind.Utc);
                if (idle >= _idleTimeout)
                    await UnloadCoreAsync(EngineUnloadReason.Idle, force: false).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) {                     }
        catch {                                              }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        _cts.Cancel();
        if (_idleLoop is not null)
        {
            try { await _idleLoop.ConfigureAwait(false); } catch {                }
        }

        await UnloadCoreAsync(EngineUnloadReason.Disposed, force: true).ConfigureAwait(false);

        _cts.Dispose();
        _gate.Dispose();
        GC.SuppressFinalize(this);
    }

    private static void SafeRaise(Action? handler)
    {
        try { handler?.Invoke(); } catch {                                                          }
    }

    private static void SafeRaise<T>(Action<T>? handler, T arg)
    {
        try { handler?.Invoke(arg); } catch {               }
    }
}
