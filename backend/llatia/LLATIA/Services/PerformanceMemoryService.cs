using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using LLATIA.Core.Ai.Loading;

namespace LLATIA.Services
{
    public sealed record PerfRecord(
        string Model, string Backend, int GpuLayers, int MoeCpuLayers, int Context,
        double TokensPerSec, int Samples, DateTimeOffset UpdatedUtc);

    public sealed record PerfSuggestion(string Model, string Message, PerfRecord Best);

    public sealed class PerformanceMemoryService
    {
        private const int MinSamplesToTrust = 3;
        private const int MinSamplesCurrent = 2;
        private const double FasterRatio = 1.15;
        private const int MinTokensPerSample = 12;
        private const double Ema = 0.4;

        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
        private readonly object _gate = new();
        private readonly string _filePath;
        private readonly Dictionary<string, PerfRecord> _map = new(StringComparer.OrdinalIgnoreCase);
        private string? _lastSuggestedKey;

        public event Action<PerfSuggestion>? SuggestionRaised;

        public int MinTokensForSample => MinTokensPerSample;

        public PerformanceMemoryService(string? filePath = null)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LLATIA");
                try { Directory.CreateDirectory(dir); } catch { }
                filePath = Path.Combine(dir, "perf-profiles.json");
            }
            _filePath = filePath;
            Load();
        }

        public static string BackendLabel(NativeBackendKind b) => b == NativeBackendKind.Cuda ? "gpu" : "cpu";

        private static string Key(string model, string backend, int gpu, int moe, int ctx)
            => $"{model}|{backend}|L{gpu}|M{moe}|C{ctx}";

        public void Record(string? model, NativeBackendKind backend, int gpuLayers, int moeCpuLayers, int context, double tokensPerSec)
        {
            if (string.IsNullOrWhiteSpace(model) || tokensPerSec <= 0 || double.IsNaN(tokensPerSec)) return;

            var label = BackendLabel(backend);
            var key = Key(model!, label, gpuLayers, moeCpuLayers, context);

            PerfRecord current;
            PerfRecord? best;
            List<PerfRecord> snapshot;
            lock (_gate)
            {
                current = _map.TryGetValue(key, out var prev)
                    ? prev with { TokensPerSec = prev.TokensPerSec * (1 - Ema) + tokensPerSec * Ema, Samples = prev.Samples + 1, UpdatedUtc = DateTimeOffset.UtcNow }
                    : new PerfRecord(model!, label, gpuLayers, moeCpuLayers, context, tokensPerSec, 1, DateTimeOffset.UtcNow);
                _map[key] = current;
                best = BestNoLock(model!);
                snapshot = _map.Values.ToList();
            }

            Save(snapshot);

            if (best is not null
                && current.Samples >= MinSamplesCurrent
                && !SameConfig(best, current)
                && best.TokensPerSec >= current.TokensPerSec * FasterRatio)
            {
                var bestKey = Key(best.Model, best.Backend, best.GpuLayers, best.MoeCpuLayers, best.Context);
                if (!string.Equals(bestKey, _lastSuggestedKey, StringComparison.OrdinalIgnoreCase))
                {
                    _lastSuggestedKey = bestKey;
                    var msg = $"{model} ran faster as {Describe(best)} — ~{best.TokensPerSec:0} tok/s vs ~{current.TokensPerSec:0} now. Model Manager → ✨ Auto-optimize will switch to it.";
                    try { SuggestionRaised?.Invoke(new PerfSuggestion(model!, msg, best)); } catch { }
                }
            }
        }

        public PerfRecord? BestConfig(string? model)
        {
            if (string.IsNullOrWhiteSpace(model)) return null;
            lock (_gate) return BestNoLock(model!);
        }

        public static string Describe(PerfRecord r) =>
            r.Backend == "cpu" ? "CPU-only"
            : r.MoeCpuLayers > 0 ? "GPU + MoE expert offload"
            : "full GPU";

        private PerfRecord? BestNoLock(string model) =>
            _map.Values
                .Where(r => string.Equals(r.Model, model, StringComparison.OrdinalIgnoreCase) && r.Samples >= MinSamplesToTrust)
                .OrderByDescending(r => r.TokensPerSec)
                .FirstOrDefault();

        private static bool SameConfig(PerfRecord a, PerfRecord b) =>
            a.Backend == b.Backend && a.GpuLayers == b.GpuLayers && a.MoeCpuLayers == b.MoeCpuLayers && a.Context == b.Context;

        private void Load()
        {
            try
            {
                if (!File.Exists(_filePath)) return;
                var list = JsonSerializer.Deserialize<List<PerfRecord>>(File.ReadAllText(_filePath), JsonOptions);
                if (list is null) return;
                lock (_gate)
                    foreach (var r in list)
                        if (!string.IsNullOrWhiteSpace(r.Model))
                            _map[Key(r.Model, r.Backend, r.GpuLayers, r.MoeCpuLayers, r.Context)] = r;
            }
            catch {                                                                    }
        }

        private void Save(List<PerfRecord> snapshot)
        {
            try { File.WriteAllText(_filePath, JsonSerializer.Serialize(snapshot, JsonOptions)); }
            catch {                                                        }
        }
    }
}
