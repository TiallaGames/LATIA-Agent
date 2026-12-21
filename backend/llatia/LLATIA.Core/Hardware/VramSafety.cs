using System;

namespace LLATIA.Core.Hardware;

public sealed record VramReading(long TotalBytes, string AdapterName)
{
    public double TotalGb => TotalBytes / (1024.0 * 1024.0 * 1024.0);
}

public interface IVramProbe
{
    VramReading? Detect();
}

public sealed record VramPlan(int SafeLayers, bool Downgraded, bool Blocked, string Message, string LogLine);

public static class VramSafetyPlanner
{
    public const double SafetyBufferGb = 2.0;

    private const double Gib = 1024.0 * 1024.0 * 1024.0;

    public static VramPlan Plan(long ggufBytes, int requestedLayers, int contextSize, double totalVramGb,
        string? adapterName = null, bool flashAttention = false, string? kvCacheType = null)
    {
        var baseGb = Math.Max(0L, ggufBytes) / Gib;
        var kvGb   = Math.Max(0, contextSize) * KvCachePerTokenMb(flashAttention, kvCacheType) / 1024.0;
        var estGb  = baseGb + kvGb;
        var gpu    = string.IsNullOrWhiteSpace(adapterName) ? "GPU" : adapterName;

        if (totalVramGb <= 0)
            return new VramPlan(requestedLayers, false, false, string.Empty,
                $"[VRAM shield] No VRAM detected and no manual budget set -> shield SKIPPED (loading {requestedLayers} layer(s) as requested).");

        var safeCapGb = Math.Max(0, totalVramGb - SafetyBufferGb);
        var head = $"[VRAM shield] {gpu}: {totalVramGb:F1} GB total, {safeCapGb:F1} GB safe budget ({SafetyBufferGb:F1} GB buffer). " +
                   $"Estimate {estGb:F1} GB (model {baseGb:F1} + KV {kvGb:F1}) for {requestedLayers} layer(s).";

        if (estGb <= safeCapGb)
            return new VramPlan(requestedLayers, false, false, string.Empty, head + " -> OK (fits).");

        if (requestedLayers > 0 && kvGb >= safeCapGb)
        {
            var message = safeCapGb <= 0
                ? $"{gpu} has no usable VRAM after the {SafetyBufferGb:F1} GB desktop safety reserve. Choose CPU offload or set a larger verified VRAM budget."
                : $"The {contextSize:N0}-token GPU KV cache needs about {kvGb:F1} GB, exceeding the {safeCapGb:F1} GB safe VRAM budget on {gpu}. Lower context/concurrency, enable KV quantization, or choose CPU offload before starting.";
            return new VramPlan(0, false, true, message, head + " -> BLOCKED before allocation (KV cache alone exceeds budget).");
        }

        var modelBudgetGb = Math.Max(0d, safeCapGb - kvGb);
        var safeLayers = baseGb <= 0d
            ? requestedLayers
            : (int)Math.Floor(requestedLayers * Math.Min(1d, modelBudgetGb / baseGb));
        safeLayers = Math.Clamp(safeLayers, 0, requestedLayers);
        var msg = safeLayers < requestedLayers
            ? $"Large context/model for {gpu}: ~{estGb:F1} GB estimated (model {baseGb:F1} + KV {kvGb:F1}) exceeds the {safeCapGb:F1} GB safe budget — GPU layers reduced to {safeLayers} (the rest runs on CPU/RAM). Raise the VRAM budget or lower Context Length for full GPU speed."
            : string.Empty;
        return new VramPlan(safeLayers, safeLayers < requestedLayers, false, msg,
            head + $" -> DOWNGRADE to {safeLayers} layer(s) to fit {safeCapGb:F1} GB.");
    }

    public const double KvF16MbPerToken = 0.5;

    private static double KvCachePerTokenMb(bool flashAttention, string? kvCacheType)
    {
        var mb = KvF16MbPerToken;
        if (flashAttention)
        {
            var t = (kvCacheType ?? "").Trim().ToLowerInvariant();
            if (t.Contains("q8")) mb *= 0.5;
            else if (t.Contains("q5")) mb *= 0.40;
            else if (t.Contains("q4")) mb *= 0.30;
        }
        return mb;
    }
}
