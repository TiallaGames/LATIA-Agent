using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Ai;

namespace LLATIA.Core.Memory;

public sealed class DedicatedGgufEmbeddingProvider :
    IEmbeddingProvider,
    IPersistentEmbeddingSpaceProvider,
    IAsyncDisposable
{
    private readonly Func<string?> _modelPathProvider;
    private readonly IEmbeddingProvider? _fallback;
    private readonly uint _contextSize;
    private readonly int _gpuLayers;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private LlamaServerProcess? _server;
    private string? _loadedPath;
    private string? _failedPath;
    private bool _disposed;

    public DedicatedGgufEmbeddingProvider(
        Func<string?> modelPathProvider,
        IEmbeddingProvider? fallback = null,
        uint contextSize = 512,
        int gpuLayers = 0)
    {
        _modelPathProvider = modelPathProvider ?? throw new ArgumentNullException(nameof(modelPathProvider));
        _fallback = fallback;
        _contextSize = Math.Clamp(contextSize, 256u, 8192u);
        _gpuLayers = gpuLayers;
    }

    public bool IsAvailable
    {
        get
        {
            var p = SafePath();
            return (!string.IsNullOrWhiteSpace(p) && File.Exists(p)) || (_fallback?.IsAvailable ?? false);
        }
    }

    public bool CanProvidePersistentSpace
    {
        get
        {
            var path = SafePath();
            return !string.IsNullOrWhiteSpace(path) && File.Exists(path);
        }
    }

    public bool IsPersistentSpaceActive =>
        _server is { IsReady: true } && !string.IsNullOrEmpty(_loadedPath);

    public string ModelId
    {
        get
        {
            if (_server is { IsReady: true } && !string.IsNullOrEmpty(_loadedPath))
                return "gguf:" + Path.GetFileNameWithoutExtension(_loadedPath);
            return _fallback?.ModelId ?? "(none)";
        }
    }

    public async Task<float[]?> EmbedAsync(string text, CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(text)) return null;

        var path = SafePath();
        float[]? result = null;

        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (await EnsureLoadedAsync(path!, cancellationToken).ConfigureAwait(false))
                {
                    var clamped = EmbeddingText.Clamp(text, _contextSize);
                    result = await _server!.EmbedAsync(clamped, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { await DisposeModelAsync().ConfigureAwait(false); _failedPath = path; }
            finally { _gate.Release(); }
        }

        if (result is not null) return result;

        return _fallback is not null
            ? await _fallback.EmbedAsync(text, cancellationToken).ConfigureAwait(false)
            : null;
    }

    private string? SafePath()
    {
        try { return _modelPathProvider(); }
        catch { return null; }
    }

    private async Task<bool> EnsureLoadedAsync(string path, CancellationToken ct)
    {
        if (_server is { IsReady: true } && string.Equals(_loadedPath, path, StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.Equals(_failedPath, path, StringComparison.OrdinalIgnoreCase))
            return false;

        await DisposeModelAsync().ConfigureAwait(false);

        try
        {
            var server = new LlamaServerProcess();
            await server.StartAsync(new LlamaEngineOptions
            {
                ModelPath = path,
                ContextSize = _contextSize,
                GpuLayerCount = _gpuLayers,
                BatchSize = 512,
                UBatchSize = 512,
                FlashAttention = true,
                UseMemoryMap = true
            }, enableEmbeddings: true, ct).ConfigureAwait(false);
            _server = server;
            _loadedPath = path;
            _failedPath = null;
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            await DisposeModelAsync().ConfigureAwait(false);
            _failedPath = path;
            return false;
        }
    }

    private async Task DisposeModelAsync()
    {
        if (_server is not null)
            await _server.DisposeAsync().ConfigureAwait(false);
        _server = null;
        _loadedPath = null;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        await _gate.WaitAsync().ConfigureAwait(false);
        try { await DisposeModelAsync().ConfigureAwait(false); }
        finally { _gate.Release(); _gate.Dispose(); }

        switch (_fallback)
        {
            case IAsyncDisposable iad: await iad.DisposeAsync().ConfigureAwait(false); break;
            case IDisposable id: id.Dispose(); break;
        }

        GC.SuppressFinalize(this);
    }
}
