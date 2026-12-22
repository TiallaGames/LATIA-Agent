namespace LLATIA.Core.Ai;

public sealed record LlamaEngineOptions
{
    public required string ModelPath { get; init; }

    public uint ContextSize { get; init; } = LocalModelDefaults.ContextLength;

    public int GpuLayerCount { get; init; } = 0;

    public int? Threads { get; init; }

    public int BatchSize { get; init; } = 512;

    public float KvResetThreshold { get; init; } = 0.85f;

    public string? LoraAdapterPath { get; init; }

    public float LoraScale { get; init; } = 1.0f;

    public Func<IEnumerable<ChatMessage>, string>? PromptFormatter { get; init; }

    public IReadOnlyList<string> AntiPrompts { get; init; } = new[] { "User:", "\nUser:", "<|user|>" };

    public int RollingWindowTokensToKeep { get; init; } = 4;


    public bool FlashAttention { get; init; } = true;

    public bool OffloadKvToGpu { get; init; } = true;

    public string? KvCacheType { get; init; }

    public string? KCacheType { get; init; }

    public string? VCacheType { get; init; }

    public uint UBatchSize { get; init; } = 512;

    public uint MaxConcurrentPredictions { get; init; } = 1;

    public bool UnifiedKvCache { get; init; } = true;

    public float? RopeFreqBase { get; init; }

    public float? RopeFreqScale { get; init; }

    public bool UseMemoryMap { get; init; } = true;

    public bool UseMemoryLock { get; init; } = true;

    public int MoeCpuLayers { get; init; } = 0;


    public string? RopeScalingType { get; init; }

    public float? YarnExtrapolationFactor { get; init; }

    public float? YarnAttentionFactor { get; init; }

    public float? YarnBetaFast { get; init; }

    public float? YarnBetaSlow { get; init; }

    public uint? YarnOriginalContext { get; init; }


    public float? DefragThreshold { get; init; }

    public string? AttentionType { get; init; }

    public string? PoolingType { get; init; }

    public bool? OpOffload { get; init; }

    public bool? SwaFull { get; init; }

    public uint RecurrentRollbackSnapshots { get; init; } = 0;

    public uint? OutputsMax { get; init; }

    public bool? NoPerf { get; init; }


    public string? SplitMode { get; init; }

    public int MainGpu { get; init; } = 0;

    public IReadOnlyList<float>? TensorSplits { get; init; }


    public bool CheckTensors { get; init; } = false;

    public bool? UseExtraBufferTypes { get; init; }

    public bool? NoHostBuffer { get; init; }

    public bool? NoAlloc { get; init; }

    public bool? LoadMtpLayers { get; init; }

    public IReadOnlyList<GgufMetadataOverride>? MetadataOverrides { get; init; }

    public IReadOnlyList<string>? Devices { get; init; }

    public IReadOnlyList<TensorPlacementRule>? TensorOverrides { get; init; }
}

public sealed record TensorPlacementRule(string Pattern, string BufferType);

public sealed record GgufMetadataOverride(string Key, string Value, string Kind);
