using System.Collections.Generic;

namespace LLATIA.Models
{
    public sealed class LlamaConfigModel
    {
        public string ModelPath { get; set; } = string.Empty;

        public int GpuLayers { get; set; }

        public int ContextLength { get; set; } = LLATIA.Core.Ai.LocalModelDefaults.ContextLength;

        public int Threads { get; set; }

        public int BatchSize { get; set; } = 512;

        public int PhysicalBatchSize { get; set; } = 512;

        public int MaxConcurrentPredictions { get; set; } = 1;

        public bool UnifiedKvCache { get; set; } = true;

        public float? RopeFrequencyBase { get; set; }

        public float? RopeFrequencyScale { get; set; }

        public bool OffloadKvCacheToGpu { get; set; } = true;

        public bool KeepModelInMemory { get; set; } = true;

        public bool TryMmap { get; set; } = true;

        public int NumberOfExperts { get; set; }

        public int MoeCpuLayers { get; set; }

        public float Temperature { get; set; } = 0.7f;

        public float TopP { get; set; } = 0.9f;

        public int Seed { get; set; } = -1;

        public bool UseFlashAttention { get; set; } = true;

        public string KCacheQuantizationType { get; set; } = "Auto";

        public string VCacheQuantizationType { get; set; } = "Auto";

        public LlamaAdvancedOptions Advanced { get; set; } = new();

        public LlamaConfigModel Clone()
        {
            var copy = (LlamaConfigModel)MemberwiseClone();
            copy.Advanced = Advanced?.Clone() ?? new LlamaAdvancedOptions();
            return copy;
        }
    }

    public sealed class GgufMetadataOverrideModel
    {
        public string Key { get; set; } = string.Empty;

        public string Value { get; set; } = string.Empty;

        public string Kind { get; set; } = "str";
    }

    public sealed class TensorPlacementRuleModel
    {
        public string Pattern { get; set; } = string.Empty;

        public string BufferType { get; set; } = "CPU";
    }
}
