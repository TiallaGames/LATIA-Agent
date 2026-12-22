using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Core.Ai;

public sealed class SharedModelHost : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private LlamaServerProcess? _server;
    private LlamaEngineOptions? _options;
    private string? _modelPath;
    private bool _disposed;

    internal LlamaServerProcess? Server => _server;
    public string RuntimeName => _server?.RuntimeName ?? "llama.cpp";

    public LlamaEngineOptions? CurrentOptions => _options;

    public bool IsLoaded => _server?.IsReady == true;

    public event Action? WeightsChanged;

    public Task AttachExternalModelAsync(LlamaEngineOptions options, CancellationToken ct = default)
        => EnsureServerAsync(options, ct);

    public async Task EnsureServerAsync(LlamaEngineOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!File.Exists(options.ModelPath))
            throw new FileNotFoundException("GGUF model not found.", options.ModelPath);

        bool changed = false;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_server is { IsReady: true } &&
                string.Equals(_modelPath, options.ModelPath, StringComparison.OrdinalIgnoreCase) &&
                (_options?.ContextSize ?? 0) == options.ContextSize &&
                (_options?.GpuLayerCount ?? 0) == options.GpuLayerCount &&
                (_options?.MoeCpuLayers ?? 0) == options.MoeCpuLayers &&
                (_options?.FlashAttention ?? true) == options.FlashAttention &&
                string.Equals(_options?.KCacheType, options.KCacheType, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(_options?.VCacheType, options.VCacheType, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(_options?.LoraAdapterPath, options.LoraAdapterPath, StringComparison.OrdinalIgnoreCase))
            {
                _options = options;
                return;
            }

            if (_server is not null)
            {
                await _server.DisposeAsync().ConfigureAwait(false);
                _server = null;
            }

            var server = new LlamaServerProcess();
            await server.StartAsync(options, enableEmbeddings: false, ct).ConfigureAwait(false);
            _server = server;
            _options = options;
            _modelPath = options.ModelPath;
            changed = true;
        }
        finally
        {
            _gate.Release();
        }

        if (changed) RaiseChanged();
    }

    public int CountTokens(string? text) => _server?.CountTokens(text) ?? 0;

    public Task<float[]?> EmbedAsync(string text, CancellationToken cancellationToken = default)
        => _server?.EmbedAsync(text, cancellationToken) ?? Task.FromResult<float[]?>(null);

    public async Task UnloadAsync()
    {
        if (_disposed) return;

        bool changed;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            changed = _server is not null;
            if (_server is not null)
                await _server.DisposeAsync().ConfigureAwait(false);
            _server = null;
            _options = null;
            _modelPath = null;
        }
        finally
        {
            _gate.Release();
        }

        if (changed) RaiseChanged();
    }

    private void RaiseChanged()
    {
        try { WeightsChanged?.Invoke(); }
        catch { }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_server is not null)
                await _server.DisposeAsync().ConfigureAwait(false);
            _server = null;
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }

        GC.SuppressFinalize(this);
    }
}
