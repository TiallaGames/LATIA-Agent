using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using LLATIA.Core.Ai;

namespace LLATIA.Services
{
    public sealed record ModelRegistryEntry(
        string FileName, string FullPath, long FileSizeBytes,
        int GpuLayers = 0, int ContextLength = LocalModelDefaults.ContextLength, int Threads = 0, int BatchSize = 512,
        double Temperature = 0.7, double TopP = 0.9, int Seed = -1, bool UseFlashAttention = true,
        int PhysicalBatchSize = 512, int MaxConcurrentPredictions = 1, bool UnifiedKvCache = true,
        double? RopeFrequencyBase = null, double? RopeFrequencyScale = null,
        bool OffloadKvCacheToGpu = true, bool KeepModelInMemory = true, bool TryMmap = true,
        int NumberOfExperts = 0, int MoeCpuLayers = 0,
        string KCacheQuantizationType = "Auto", string VCacheQuantizationType = "Auto",
        int ContextPresetVersion = 0,
        LLATIA.Models.LlamaAdvancedOptions? Advanced = null);

    public sealed class ModelPersistenceService
    {
        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

        private readonly string _filePath;

        public ModelPersistenceService(string? filePath = null)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                var dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "LLATIA");
                Directory.CreateDirectory(dir);
                filePath = Path.Combine(dir, "models.json");
            }
            _filePath = filePath;
        }

        public IReadOnlyList<ModelRegistryEntry> Load()
        {
            try
            {
                if (!File.Exists(_filePath)) return Array.Empty<ModelRegistryEntry>();
                var json = File.ReadAllText(_filePath);
                var entries = JsonSerializer.Deserialize<List<ModelRegistryEntry>>(json, JsonOptions)
                    ?? new List<ModelRegistryEntry>();
                var migrated = false;
                for (var index = 0; index < entries.Count; index++)
                {
                    var entry = entries[index];
                    if (entry.ContextPresetVersion >= LocalModelDefaults.PresetVersion)
                    {
                        continue;
                    }

                    entries[index] = entry with
                    {
                        ContextLength = LocalModelDefaults.UpgradeContextLength(
                            entry.ContextLength,
                            entry.ContextPresetVersion),
                        ContextPresetVersion = LocalModelDefaults.PresetVersion,
                    };
                    migrated = true;
                }

                if (migrated)
                {
                    Save(entries);
                }

                return entries;
            }
            catch
            {
                return Array.Empty<ModelRegistryEntry>();
            }
        }

        public void Save(IEnumerable<ModelRegistryEntry> models)
        {
            try
            {
                var json = JsonSerializer.Serialize(new List<ModelRegistryEntry>(models), JsonOptions);
                File.WriteAllText(_filePath, json);
            }
            catch
            {
            }
        }
    }
}
