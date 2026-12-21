
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Core.Ai.Contexts;

public readonly record struct AiContextLeaseId(string Value)
{
    public static AiContextLeaseId New() => new("ctx_" + Guid.NewGuid().ToString("N")[..12]);
    public bool IsEmpty => string.IsNullOrEmpty(Value);
    public override string ToString() => Value;
}

public sealed record AiContextPoolKey
{
    public string ModelId { get; init; } = "";
    public string ModelPathFingerprint { get; init; } = "";
    public uint ContextSize { get; init; }
    public int BatchSize { get; init; }
    public uint UBatchSize { get; init; }
    public int GpuLayerCount { get; init; }
    public bool FlashAttention { get; init; }
    public bool OffloadKvToGpu { get; init; }
    public string KvCacheType { get; init; } = "";
    public string LoraFingerprint { get; init; } = "";
    public string TemplateTag { get; init; } = "";
    public string Mode { get; init; } = "generation";

    public static AiContextPoolKey From(string? modelPath, uint contextSize, int batchSize, uint uBatchSize,
        int gpuLayerCount, bool flashAttention, bool offloadKv, string? kvCacheType,
        string? loraAdapterPath, float loraScale, string? templateTag = null, string mode = "generation") => new()
    {
        ModelId = SafeName(modelPath),
        ModelPathFingerprint = Fingerprint(modelPath),
        ContextSize = contextSize,
        BatchSize = batchSize,
        UBatchSize = uBatchSize,
        GpuLayerCount = gpuLayerCount,
        FlashAttention = flashAttention,
        OffloadKvToGpu = offloadKv,
        KvCacheType = kvCacheType ?? "",
        LoraFingerprint = string.IsNullOrWhiteSpace(loraAdapterPath) ? "" : $"{SafeName(loraAdapterPath)}@{loraScale:0.###}",
        TemplateTag = templateTag ?? "",
        Mode = mode,
    };

    public string Display =>
        $"{ModelId} · ctx {ContextSize} · batch {BatchSize}/{UBatchSize} · gpu {GpuLayerCount}" +
        (LoraFingerprint.Length > 0 ? $" · lora {LoraFingerprint}" : "") +
        (Mode != "generation" ? $" · {Mode}" : "");

    private static string SafeName(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "(none)";
        try { return Path.GetFileNameWithoutExtension(path); } catch { return "(invalid)"; }
    }

    private static string Fingerprint(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        unchecked
        {
            var h = 17L;
            foreach (var c in path!) h = h * 31 + char.ToLowerInvariant(c);
            return h.ToString("x");
        }
    }
}

public enum AiContextHealth { Healthy, Faulted, Stale, Disposed }

public sealed record AiContextResetResult(bool Ok, string Detail = "")
{
    public static AiContextResetResult Success { get; } = new(true);
    public static AiContextResetResult Failed(string detail) => new(false, detail);
}

public sealed record AiContextPoolPolicy
{
    public bool Enabled { get; init; } = true;
    public int MaxIdlePerKey { get; init; } = 2;
    public int MaxActivePerKey { get; init; } = 4;
    public int MaxTotalActive { get; init; } = 4;
    public int MaxTotalIdle { get; init; } = 2;
    public int IdleDisposeSeconds { get; init; } = 120;
    public int MaxContextAgeSeconds { get; init; } = 1800;
    public int BorrowWaitTimeoutSeconds { get; init; } = 20;

    public static AiContextPoolPolicy Default { get; } = new();

    public AiContextPoolPolicy Normalized() => this with
    {
        MaxIdlePerKey = Math.Clamp(MaxIdlePerKey, 0, 4),
        MaxActivePerKey = Math.Clamp(MaxActivePerKey, 1, 8),
        MaxTotalActive = Math.Clamp(MaxTotalActive, 1, 8),
        MaxTotalIdle = Math.Clamp(MaxTotalIdle, 0, 8),
        IdleDisposeSeconds = Math.Clamp(IdleDisposeSeconds, 10, 3600),
        MaxContextAgeSeconds = Math.Clamp(MaxContextAgeSeconds, 60, 24 * 3600),
        BorrowWaitTimeoutSeconds = Math.Clamp(BorrowWaitTimeoutSeconds, 1, 300),
    };

    public string Summary =>
        $"{(Enabled ? "enabled" : "disabled (fresh contexts)")} · active ≤{MaxTotalActive} (≤{MaxActivePerKey}/key) · " +
        $"idle ≤{MaxTotalIdle} (≤{MaxIdlePerKey}/key) · idle dispose {IdleDisposeSeconds}s · max age {MaxContextAgeSeconds}s";
}

public sealed record AiContextPoolOptions
{
    public AiContextPoolPolicy Policy { get; init; } = AiContextPoolPolicy.Default;
}

public sealed class AiContextLease : IAsyncDisposable
{
    private readonly Func<AiContextLease, bool, ValueTask> _return;
    private int _disposed;

    public AiContextLease(AiContextLeaseId id, AiContextPoolKey key, IAiEngine engine, bool reused,
        Func<AiContextLease, bool, ValueTask> @return)
    {
        Id = id;
        Key = key;
        Engine = engine;
        Reused = reused;
        _return = @return;
    }

    public AiContextLeaseId Id { get; }
    public AiContextPoolKey Key { get; }
    public IAiEngine Engine { get; }
    public bool Reused { get; }
    public bool Healthy { get; private set; } = true;

    public void MarkFaulted() => Healthy = false;

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return ValueTask.CompletedTask;
        return _return(this, Healthy);
    }
}

public sealed record AiContextPoolStats
{
    public int ActiveTotal { get; init; }
    public int IdleTotal { get; init; }
    public long CreatedCount { get; init; }
    public long ReusedCount { get; init; }
    public long EvictedCount { get; init; }
    public long ResetFailureCount { get; init; }
    public long InvalidationCount { get; init; }
    public double AverageBorrowWaitMs { get; init; }
    public IReadOnlyList<string> PerKey { get; init; } = Array.Empty<string>();

    public double ReuseRate => CreatedCount + ReusedCount == 0 ? 0 : (double)ReusedCount / (CreatedCount + ReusedCount);

    public string Summary =>
        $"active {ActiveTotal} · idle {IdleTotal} · created {CreatedCount} · reused {ReusedCount} ({ReuseRate:P0}) · " +
        $"evicted {EvictedCount} · reset failures {ResetFailureCount} · invalidations {InvalidationCount} · avg wait {AverageBorrowWaitMs:0} ms";
}
