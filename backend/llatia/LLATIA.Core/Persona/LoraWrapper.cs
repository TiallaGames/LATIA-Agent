
using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Ai;

namespace LLATIA.Core.Persona;

public sealed record LoraConfig(string AdapterPath, float Scale = 1.0f);

public sealed class LoraWrapper : IDisposable
{
    private const string NoneKey = "<none>";

    private readonly LlamaEngineOptions _baseLocalOptions;
    private readonly ConcurrentDictionary<string, LoraConfig> _byPersona = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _swapLock = new(1, 1);

    private string _appliedKey = NoneKey;
    private bool _disposed;

    public LoraWrapper(LlamaEngineOptions baseLocalOptions)
        => _baseLocalOptions = baseLocalOptions ?? throw new ArgumentNullException(nameof(baseLocalOptions));

    public void Map(string personaId, LoraConfig config)
    {
        if (string.IsNullOrWhiteSpace(personaId)) throw new ArgumentException("personaId is required.", nameof(personaId));
        ArgumentNullException.ThrowIfNull(config);
        _byPersona[personaId] = config;
    }

    public void Map(string personaId, string adapterPath, float scale = 1.0f)
        => Map(personaId, new LoraConfig(adapterPath, scale));

    public bool TryGet(string personaId, out LoraConfig config)
        => _byPersona.TryGetValue(personaId ?? string.Empty, out config!);

    public LlamaEngineOptions BuildOptionsFor(string? personaId)
    {
        if (personaId is not null && _byPersona.TryGetValue(personaId, out var cfg))
            return _baseLocalOptions with { LoraAdapterPath = cfg.AdapterPath, LoraScale = cfg.Scale };
        return _baseLocalOptions with { LoraAdapterPath = null, LoraScale = 1.0f };
    }

    public async Task<bool> ApplyAsync(AiEngineFactory factory, string? personaId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(factory);
        if (_disposed) return false;

        if (factory.Current?.Kind != AiEngineKind.Local) return false;

        var desiredKey = (personaId is not null && _byPersona.TryGetValue(personaId, out var cfg))
            ? cfg.AdapterPath
            : NoneKey;

        if (string.Equals(_appliedKey, desiredKey, StringComparison.Ordinal)) return false;

        await _swapLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed || factory.Current?.Kind != AiEngineKind.Local) return false;
            if (string.Equals(_appliedKey, desiredKey, StringComparison.Ordinal)) return false;

            await factory.UseLocalAsync(BuildOptionsFor(personaId), cancellationToken).ConfigureAwait(false);
            _appliedKey = desiredKey;
            return true;
        }
        finally
        {
            _swapLock.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _swapLock.Dispose();
    }
}
