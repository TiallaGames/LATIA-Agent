
using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Core.Ai;

public sealed class AiEngineFactory : IAsyncDisposable
{
    private readonly SemaphoreSlim _swapLock = new(1, 1);
    private readonly HttpClient? _sharedHttp;
    private readonly bool _ownsHttp;

    private LlamaEngineOptions? _localOptions;
    private CloudEngineOptions? _cloudOptions;
    private IAiEngine? _current;
    private readonly SharedModelHost? _sharedHost;

    public AiEngineFactory(
        LlamaEngineOptions? localOptions = null,
        CloudEngineOptions? cloudOptions = null,
        HttpClient? sharedHttp = null,
        SharedModelHost? sharedHost = null)
    {
        _localOptions = localOptions;
        _cloudOptions = cloudOptions;
        _sharedHttp = sharedHttp ?? new HttpClient();
        _ownsHttp = sharedHttp is null;
        _sharedHost = sharedHost;
    }

    public IAiEngine? Current => _current;

    public event Action<IAiEngine>? EngineChanged;
    public event Action? EngineUnloaded;

    public IAiEngine GetRequired() =>
        _current ?? throw new InvalidOperationException("No active AI engine. Call UseLocalAsync/UseCloudAsync first.");

    public async Task<IAiEngine> UseLocalAsync(LlamaEngineOptions? options = null, CancellationToken ct = default)
    {
        if (options is not null) _localOptions = options;
        var opts = _localOptions ?? throw new InvalidOperationException("Local options not configured.");

        if (_sharedHost is not null)
        {
            await _sharedHost.EnsureServerAsync(opts, ct).ConfigureAwait(false);
            return await SwapAsync(() => new LlamaServerEngine(opts, _sharedHost), ct).ConfigureAwait(false);
        }

        return await SwapAsync(() => new LlamaServerEngine(opts), ct).ConfigureAwait(false);
    }

    public Task<IAiEngine> UseCloudAsync(CloudEngineOptions? options = null, CancellationToken ct = default)
    {
        if (options is not null) _cloudOptions = options;
        var opts = _cloudOptions ?? throw new InvalidOperationException("Cloud options not configured.");
        return SwapAsync(() => new CloudAiEngine(opts, _sharedHttp), ct);
    }

    public Task<IAiEngine> SwitchAsync(AiEngineKind kind, CancellationToken ct = default) => kind switch
    {
        AiEngineKind.Local => UseLocalAsync(ct: ct),
        AiEngineKind.Cloud => UseCloudAsync(ct: ct),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public async Task UnloadAsync(CancellationToken ct = default)
    {
        await _swapLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var old = _current;
            _current = null;
            if (old is not null)
            {
                await old.DisposeAsync().ConfigureAwait(false);
                try { EngineUnloaded?.Invoke(); } catch { }
            }
        }
        finally
        {
            _swapLock.Release();
        }
    }

    private async Task<IAiEngine> SwapAsync(Func<IAiEngine> create, CancellationToken ct)
    {
        await _swapLock.WaitAsync(ct).ConfigureAwait(false);
        IAiEngine? next = null;
        try
        {
            next = create();
            await next.InitializeAsync(ct).ConfigureAwait(false);

            var previous = _current;
            _current = next;

            if (previous is not null)
                await previous.DisposeAsync().ConfigureAwait(false);

            EngineChanged?.Invoke(next);
            return next;
        }
        catch
        {
            if (next is not null && !ReferenceEquals(next, _current))
            {
                try { await next.DisposeAsync().ConfigureAwait(false); } catch {              }
            }
            throw;
        }
        finally
        {
            _swapLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _swapLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_current is not null)
            {
                try { await _current.DisposeAsync().ConfigureAwait(false); } catch {              }
                _current = null;
            }
        }
        finally
        {
            _swapLock.Release();
            _swapLock.Dispose();
        }

        if (_ownsHttp) _sharedHttp?.Dispose();
        GC.SuppressFinalize(this);
    }
}
