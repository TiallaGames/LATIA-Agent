using System;
using System.Text.RegularExpressions;

namespace LLATIA.Core.Hardware
{
    public enum AutoPerfBackend { Cpu, Gpu }

    public sealed record AutoPerfInputs(
        long ModelBytes,
        string? ModelFileName,
        int ContextSize,
        bool FlashAttention,
        string? KvCacheType,
        double TotalVramGb,
        string? AdapterName);

    public sealed record AutoPerfPlan(AutoPerfBackend Backend, int GpuLayers, int MoeCpuLayers, string Summary);

    public static class AutoPerformancePlanner
    {
        public const int FillMaxGpuLayers = 100;
        public const int AllExpertsOnCpu = 99;

        public const double MoeGpuMinFit = 0.70;
        public const double DenseGpuMinFit = 0.85;

        public static AutoPerfPlan Plan(AutoPerfInputs i)
        {
            ArgumentNullException.ThrowIfNull(i);

            if (i.TotalVramGb <= 0.05)
                return new(AutoPerfBackend.Cpu, 0, 0, "Run on CPU — no GPU VRAM detected on this machine.");

            var safeVram = Math.Max(0d, i.TotalVramGb - VramSafetyPlanner.SafetyBufferGb);

            var plan = VramSafetyPlanner.Plan(
                Math.Max(0L, i.ModelBytes), FillMaxGpuLayers, Math.Max(256, i.ContextSize),
                i.TotalVramGb, i.AdapterName, i.FlashAttention, i.KvCacheType);

            if (!plan.Downgraded)
                return new(AutoPerfBackend.Gpu, FillMaxGpuLayers, 0,
                    $"Use GPU (full offload) — the model fits your ~{safeVram:0.0} GB safe VRAM budget.");

            var fit = plan.SafeLayers / (double)FillMaxGpuLayers;
            var pct = (int)Math.Round(Math.Clamp(fit, 0d, 1d) * 100);

            if (LooksLikeMoE(i.ModelFileName))
            {
                if (fit >= MoeGpuMinFit)
                    return new(AutoPerfBackend.Gpu, FillMaxGpuLayers, AllExpertsOnCpu,
                        $"Use GPU + MoE expert offload — keep attention/KV on the GPU and route the sparse experts to RAM (~{pct}% fits VRAM).");
                return new(AutoPerfBackend.Cpu, 0, 0,
                    $"Run on CPU — only ~{pct}% of this Mixture-of-Experts model fits VRAM. The experts run on CPU either way, so full CPU avoids the slower shared-memory spill and CPU↔GPU transfers.");
            }

            if (fit >= DenseGpuMinFit)
                return new(AutoPerfBackend.Gpu, Math.Clamp(plan.SafeLayers, 1, FillMaxGpuLayers), 0,
                    $"Use GPU (partial offload, {plan.SafeLayers} layers) — most of the model (~{pct}%) fits VRAM.");

            return new(AutoPerfBackend.Cpu, 0, 0,
                $"Run on CPU — only ~{pct}% of the model fits VRAM; partial GPU offload spills into shared memory and runs slower than full CPU.");
        }

        public static bool LooksLikeMoE(string? fileName) =>
            !string.IsNullOrWhiteSpace(fileName)
            && Regex.IsMatch(fileName, @"(?i)(\bmoe\b|mixtral|[-_ ]a\d{1,3}b\b|\b\d+x\d+b\b)");
    }
}
