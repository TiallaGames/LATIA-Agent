using System.Collections.Generic;

namespace LLATIA.Models
{
    public sealed class LlamaAdvancedOptions
    {

        public string? RopeScalingType { get; set; }

        public float? YarnExtrapolationFactor { get; set; }

        public float? YarnAttentionFactor { get; set; }

        public float? YarnBetaFast { get; set; }

        public float? YarnBetaSlow { get; set; }

        public int? YarnOriginalContext { get; set; }


        public float? DefragThreshold { get; set; }

        public string? AttentionType { get; set; }

        public string? PoolingType { get; set; }

        public bool? OpOffload { get; set; }

        public bool? SwaFull { get; set; }

        public int RecurrentRollbackSnapshots { get; set; }

        public int? OutputsMax { get; set; }

        public bool? NoPerf { get; set; }


        public string? SplitMode { get; set; }

        public int MainGpu { get; set; }

        public string? TensorSplits { get; set; }


        public bool CheckTensors { get; set; }

        public bool? UseExtraBufferTypes { get; set; }

        public bool? NoHostBuffer { get; set; }

        public bool? NoAlloc { get; set; }

        public bool? LoadMtpLayers { get; set; }

        public List<GgufMetadataOverrideModel> MetadataOverrides { get; set; } = new();

        public string? Devices { get; set; }

        public List<TensorPlacementRuleModel> TensorOverrides { get; set; } = new();

        public LlamaAdvancedOptions Clone()
        {
            var copy = new LlamaAdvancedOptions
            {
                RopeScalingType = RopeScalingType,
                YarnExtrapolationFactor = YarnExtrapolationFactor,
                YarnAttentionFactor = YarnAttentionFactor,
                YarnBetaFast = YarnBetaFast,
                YarnBetaSlow = YarnBetaSlow,
                YarnOriginalContext = YarnOriginalContext,
                DefragThreshold = DefragThreshold,
                AttentionType = AttentionType,
                PoolingType = PoolingType,
                OpOffload = OpOffload,
                SwaFull = SwaFull,
                RecurrentRollbackSnapshots = RecurrentRollbackSnapshots,
                OutputsMax = OutputsMax,
                NoPerf = NoPerf,
                SplitMode = SplitMode,
                MainGpu = MainGpu,
                TensorSplits = TensorSplits,
                CheckTensors = CheckTensors,
                UseExtraBufferTypes = UseExtraBufferTypes,
                NoHostBuffer = NoHostBuffer,
                NoAlloc = NoAlloc,
                LoadMtpLayers = LoadMtpLayers,
                Devices = Devices,
            };
            foreach (var o in MetadataOverrides)
                copy.MetadataOverrides.Add(new GgufMetadataOverrideModel { Key = o.Key, Value = o.Value, Kind = o.Kind });
            foreach (var t in TensorOverrides)
                copy.TensorOverrides.Add(new TensorPlacementRuleModel { Pattern = t.Pattern, BufferType = t.BufferType });
            return copy;
        }
    }
}
