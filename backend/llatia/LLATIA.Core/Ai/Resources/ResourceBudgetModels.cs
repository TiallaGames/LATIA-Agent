using System;
using System.Collections.Generic;
using LLATIA.Core.Events;

namespace LLATIA.Core.Ai.Resources
{

    public enum InferenceResourceClass
    {
        LocalGeneration, LocalEmbedding, LocalAgenticContext, LocalApiContext,
        LocalResearchContext, CloudRequest, BackgroundCpuTask,
    }

    public enum ResourceEstimateConfidence { Exact = 0, Estimated = 1, Heuristic = 2, Unknown = 3 }

    public enum InferenceAdmissionKind
    {
        Allowed = 0, AllowedWithWarning = 1, Queue = 2, Reject = 3,
        RequireModelReload = 4, RequireLowerContext = 5,
        PreferCloudFallback = 6, PreferCpuFallback = 7, Unavailable = 8,
    }

    public sealed record KvCacheEstimate(long Bytes, int ContextTokens, ResourceEstimateConfidence Confidence);

    public sealed record InferenceResourceRequest(InferenceResourceClass Class)
    {
        public int? ContextTokens { get; init; }
        public long? ModelFileBytes { get; init; }
        public int? GpuLayerCount { get; init; }
        public bool IsInteractive { get; init; } = true;
        public bool LocalOnly { get; init; } = true;
        public string Label { get; init; } = "";
    }

    public sealed record InferenceResourceEstimate(
        long EstimatedVramBytes,
        long EstimatedRamBytes,
        KvCacheEstimate Kv,
        int ActiveContextsOfClass,
        ResourceEstimateConfidence Confidence)
    {
        public int? GpuLayerCount { get; init; }
        public int? BatchSize { get; init; }
        public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
        public string Reason { get; init; } = "";
    }

    public sealed record InferenceAdmissionDecision(
        InferenceAdmissionKind Kind,
        InferenceResourceEstimate Estimate,
        string Reason)
    {
        public bool AdvisoryOnly { get; init; }
    }

    public sealed record GpuBudgetSnapshot(
        double TotalVramGb, double SafetyMarginGb, double EstimatedTrackedGb, bool VramKnown, string AdapterName);

    public sealed record CpuBudgetSnapshot(
        double TotalRamGb, double AvailableRamGb, double ProcessWorkingSetGb);

    public sealed record InferenceResourceBudget(
        GpuBudgetSnapshot Gpu,
        CpuBudgetSnapshot Cpu,
        IReadOnlyDictionary<InferenceResourceClass, int> ActiveByClass,
        IReadOnlyList<string> RecentDecisions,
        bool Enforced);

    public sealed record ResourceBudgetPolicy
    {
        public bool Enforce { get; init; }
        public int MaxActiveLocalGeneration { get; init; } = 2;
        public int MaxActiveLocalAgentic { get; init; } = 3;
        public int MaxActiveLocalApi { get; init; } = 2;
        public int MaxActiveLocalEmbedding { get; init; } = 2;
        public int MaxActiveLocalResearch { get; init; } = 2;
        public int MaxActiveBackgroundCpu { get; init; } = 4;
        public double VramSafetyMarginGb { get; init; } = Hardware.VramSafetyPlanner.SafetyBufferGb;
        public double RamSafetyMarginGb { get; init; } = 2.0;
        public double MaxEstimatedVramGb { get; init; }
        public int MaxContextTokensPerRequest { get; init; } = 32768;
        public bool AllowCpuFallbackSuggestion { get; init; }
        public bool AllowCloudFallbackSuggestion { get; init; }
        public bool DegradeBackgroundFirst { get; init; } = true;
        public bool QueueInsteadOfReject { get; init; } = true;
    }

    public interface IInferenceResourceBudgetService
    {
        ResourceBudgetPolicy Policy { get; }

        InferenceResourceEstimate Estimate(InferenceResourceRequest request);

        (InferenceAdmissionDecision Decision, IDisposable Lease) TryAdmit(InferenceResourceRequest request);

        InferenceResourceBudget Snapshot();

        event Action? Changed;
    }


    public sealed record InferenceResourceEstimated(InferenceResourceClass Class, double VramGb, int ContextTokens, ResourceEstimateConfidence Confidence) : DomainEvent
    {
        public override string EventName => "resources.estimated";
        public override string Summary => $"Resource estimate ({Class}): ~{VramGb:0.0} GB VRAM for {ContextTokens} ctx tokens ({Confidence})";
    }

    public sealed record InferenceAdmissionAllowed(InferenceResourceClass Class, bool WithWarning) : DomainEvent
    {
        public override string EventName => "resources.admission.allowed";
        public override string Summary => $"Inference admitted ({Class}){(WithWarning ? " with warning" : "")}";
    }

    public sealed record InferenceAdmissionQueued(InferenceResourceClass Class, string Reason2) : DomainEvent
    {
        public override string EventName => "resources.admission.queued";
        public override string Summary => $"Inference queue advised ({Class}): {Reason2}";
    }

    public sealed record InferenceAdmissionRejected(InferenceResourceClass Class, string Reason2, bool Advisory) : DomainEvent
    {
        public override string EventName => "resources.admission.rejected";
        public override string Summary => $"Inference rejection {(Advisory ? "ADVISED" : "applied")} ({Class}): {Reason2}";
    }

    public sealed record InferenceResourcePressureChanged(double EstimatedVramGb, double SafeBudgetGb, int ActiveContexts) : DomainEvent
    {
        public override string EventName => "resources.pressure.changed";
        public override string Summary => $"Resource pressure: ~{EstimatedVramGb:0.0}/{SafeBudgetGb:0.0} GB tracked across {ActiveContexts} active context(s)";
    }
}
