using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Ai;

namespace LLATIA.Core.Memory;

public sealed class SharedWeightsEmbeddingProvider : IEmbeddingProvider, IDisposable
{
    private readonly SharedModelHost _host;
    private bool _disposed;

    public SharedWeightsEmbeddingProvider(SharedModelHost host)
        => _host = host ?? throw new ArgumentNullException(nameof(host));

    public bool IsAvailable => _host.IsLoaded;

    public string ModelId
    {
        get
        {
            var p = _host.CurrentOptions?.ModelPath;
            return string.IsNullOrEmpty(p) ? "(none)" : "chat:" + Path.GetFileNameWithoutExtension(p);
        }
    }

    public async Task<float[]?> EmbedAsync(string text, CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(text) || !_host.IsLoaded) return null;
        var options = _host.CurrentOptions;
        var clamped = EmbeddingText.Clamp(text, options is null ? 512u : Math.Clamp(options.ContextSize, 512u, 2048u));
        try
        {
            return await _host.EmbedAsync(clamped, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        _disposed = true;
    }
}
