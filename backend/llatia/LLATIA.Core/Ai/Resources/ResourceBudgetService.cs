using System;
using System.Collections.Generic;
using System.Linq;
using LLATIA.Core.Events;

namespace LLATIA.Core.Ai.Resources
{
    public sealed class ResourceBudgetService : IInferenceResourceBudgetService
    {
        private readonly object _gate = new();
        private readonly Dictionary<InferenceResourceClass, int> _active = new();
        private readonly Dictionary<InferenceResourceClass, long> _activeKvBytes = new();
        private readonly List<string> _recent = new();
        private readonly Func<(double TotalGb, string Adapter)?>? _vramProbe;
        private readonly Func<(long FileBytes, int ContextTokens, int GpuLayers)?>? _loadedModelInfo;
        private readonly IDomainEventBus? _bus;

        public ResourceBudgetService(
            ResourceBudgetPolicy? policy = null,
            Func<(double TotalGb, string Adapter)?>? vramProbe = null,
            Func<(long FileBytes, int ContextTokens, int GpuLayers)?>? loadedModelInfo = null,
            IDomainEventBus? bus = null)
        {
            Policy = policy ?? new ResourceBudgetPolicy();
            _vramProbe = vramProbe;
            _loadedModelInfo = loadedModelInfo;
            _bus = bus;
        }

        public ResourceBudgetPolicy Policy { get; }

        public event Action? Changed;


        public InferenceResourceEstimate Estimate(InferenceResourceRequest request)
        {
            try
            {
                var model = SafeModelInfo();
                var ctx = Math.Min(Math.Max(request.ContextTokens ?? model?.ContextTokens ?? 4096, 0), Policy.MaxContextTokensPerRequest);
                var kvBytes = (long)(ctx * 0.5 * 1024 * 1024);
                var kv = new KvCacheEstimate(kvBytes, ctx, ResourceEstimateConfidence.Heuristic);

                var fileBytes = request.ModelFileBytes ?? model?.FileBytes ?? 0;
                var layers = request.GpuLayerCount ?? model?.GpuLayers;
                var vram = kvBytes;
                var ram = kvBytes / 4;

                int activeOfClass;
                lock (_gate) activeOfClass = _active.TryGetValue(request.Class, out var n) ? n : 0;

                var confidence = fileBytes > 0 ? ResourceEstimateConfidence.Heuristic : ResourceEstimateConfidence.Unknown;
                var warnings = new List<string>();
                if ((request.ContextTokens ?? 0) > Policy.MaxContextTokensPerRequest)
                    warnings.Add($"Requested context exceeds the per-request cap ({Policy.MaxContextTokensPerRequest:N0}); estimate clamped.");

                return new InferenceResourceEstimate(vram, ram, kv, activeOfClass, confidence)
                {
                    GpuLayerCount = layers,
                    Warnings = warnings,
                    Reason = $"KV ≈ 0.5 MB/token × {ctx:N0} tokens (heuristic; weights counted once in the aggregate).",
                };
            }
            catch
            {
                return new InferenceResourceEstimate(0, 0, new KvCacheEstimate(0, 0, ResourceEstimateConfidence.Unknown),
                    0, ResourceEstimateConfidence.Unknown)
                { Reason = "Estimation failed — treated as unknown (budgeting degrades gracefully)." };
            }
        }

        public (InferenceAdmissionDecision Decision, IDisposable Lease) TryAdmit(InferenceResourceRequest request)
        {
            try
            {
                var estimate = Estimate(request);
                var decision = Decide(request, estimate);
                Record(request, decision);

                var grant = !Policy.Enforce
                            || decision.Kind is InferenceAdmissionKind.Allowed or InferenceAdmissionKind.AllowedWithWarning;
                var lease = grant ? AcquireLease(request.Class, estimate.Kv.Bytes) : NoopLease.Instance;
                return (decision, lease);
            }
            catch
            {
                return (new InferenceAdmissionDecision(InferenceAdmissionKind.Allowed,
                        Estimate(request), "Budgeting failed — allowed (graceful degradation).")
                { AdvisoryOnly = true }, NoopLease.Instance);
            }
        }

        private InferenceAdmissionDecision Decide(InferenceResourceRequest request, InferenceResourceEstimate estimate)
        {
            var advisory = !Policy.Enforce;
            var gpu = GpuSnapshot();

            if (gpu.VramKnown)
            {
                var cap = Policy.MaxEstimatedVramGb > 0 ? Policy.MaxEstimatedVramGb : Math.Max(0, gpu.TotalVramGb - gpu.SafetyMarginGb);
                var projected = gpu.EstimatedTrackedGb + estimate.EstimatedVramBytes / Gib;
                if (cap > 0 && projected > cap)
                {
                    if (!request.LocalOnly && Policy.AllowCloudFallbackSuggestion)
                        return new(InferenceAdmissionKind.PreferCloudFallback, estimate,
                            $"Projected tracked VRAM ~{projected:0.0} GB exceeds the {cap:0.0} GB budget — cloud fallback is allowed by policy.") { AdvisoryOnly = advisory };
                    if (Policy.AllowCpuFallbackSuggestion)
                        return new(InferenceAdmissionKind.PreferCpuFallback, estimate,
                            $"Projected tracked VRAM ~{projected:0.0} GB exceeds the {cap:0.0} GB budget — CPU fallback is allowed by policy.") { AdvisoryOnly = advisory };
                    if (Policy.QueueInsteadOfReject && request.IsInteractive)
                        return new(InferenceAdmissionKind.Queue, estimate,
                            $"Projected tracked VRAM ~{projected:0.0} GB exceeds the {cap:0.0} GB budget — wait for an active context to finish.") { AdvisoryOnly = advisory };
                    return new(InferenceAdmissionKind.Reject, estimate,
                        $"Projected tracked VRAM ~{projected:0.0} GB exceeds the {cap:0.0} GB budget.") { AdvisoryOnly = advisory };
                }
            }

            var max = MaxFor(request.Class);
            if (max > 0 && estimate.ActiveContextsOfClass >= max)
            {
                var isBackground = request.Class == InferenceResourceClass.BackgroundCpuTask || !request.IsInteractive;
                if (isBackground && Policy.DegradeBackgroundFirst)
                    return new(InferenceAdmissionKind.Queue, estimate,
                        $"{request.Class} is at its limit ({max}) — background work yields to interactive work.") { AdvisoryOnly = advisory };
                if (Policy.QueueInsteadOfReject)
                    return new(InferenceAdmissionKind.Queue, estimate,
                        $"{request.Class} is at its limit ({max}).") { AdvisoryOnly = advisory };
                return new(InferenceAdmissionKind.AllowedWithWarning, estimate,
                    $"{request.Class} exceeds its soft limit ({max}) — proceeding with a warning.") { AdvisoryOnly = advisory };
            }

            return estimate.Warnings.Count > 0
                ? new(InferenceAdmissionKind.AllowedWithWarning, estimate, string.Join(" ", estimate.Warnings)) { AdvisoryOnly = advisory }
                : new(InferenceAdmissionKind.Allowed, estimate, "Within budget.") { AdvisoryOnly = advisory };
        }


        public InferenceResourceBudget Snapshot()
        {
            Dictionary<InferenceResourceClass, int> active;
            List<string> recent;
            lock (_gate)
            {
                active = new Dictionary<InferenceResourceClass, int>(_active);
                recent = _recent.ToList();
            }
            return new InferenceResourceBudget(GpuSnapshot(), CpuSnapshot(), active, recent, Policy.Enforce);
        }

        private GpuBudgetSnapshot GpuSnapshot()
        {
            double totalGb = 0; var adapter = "(unknown)"; var known = false;
            try
            {
                if (_vramProbe?.Invoke() is { } probe && probe.TotalGb > 0)
                { totalGb = probe.TotalGb; adapter = probe.Adapter; known = true; }
            }
            catch {                                                       }

            double trackedGb;
            lock (_gate) trackedGb = _activeKvBytes.Values.Sum() / Gib;
            var model = SafeModelInfo();
            if (model is { FileBytes: > 0 }) trackedGb += model.Value.FileBytes / Gib;

            return new GpuBudgetSnapshot(totalGb, Policy.VramSafetyMarginGb, trackedGb, known, adapter);
        }

        private static CpuBudgetSnapshot CpuSnapshot()
        {
            try
            {
                var info = GC.GetGCMemoryInfo();
                var total = info.TotalAvailableMemoryBytes / Gib;
                var load = info.MemoryLoadBytes / Gib;
                var workingSet = Environment.WorkingSet / Gib;
                return new CpuBudgetSnapshot(total, Math.Max(0, total - load), workingSet);
            }
            catch { return new CpuBudgetSnapshot(0, 0, 0); }
        }

        private (long FileBytes, int ContextTokens, int GpuLayers)? SafeModelInfo()
        {
            try { return _loadedModelInfo?.Invoke(); } catch { return null; }
        }

        private int MaxFor(InferenceResourceClass cls) => cls switch
        {
            InferenceResourceClass.LocalGeneration => Policy.MaxActiveLocalGeneration,
            InferenceResourceClass.LocalAgenticContext => Policy.MaxActiveLocalAgentic,
            InferenceResourceClass.LocalApiContext => Policy.MaxActiveLocalApi,
            InferenceResourceClass.LocalEmbedding => Policy.MaxActiveLocalEmbedding,
            InferenceResourceClass.LocalResearchContext => Policy.MaxActiveLocalResearch,
            InferenceResourceClass.BackgroundCpuTask => Policy.MaxActiveBackgroundCpu,
            _ => 0,
        };

        private IDisposable AcquireLease(InferenceResourceClass cls, long kvBytes)
        {
            lock (_gate)
            {
                _active[cls] = (_active.TryGetValue(cls, out var n) ? n : 0) + 1;
                _activeKvBytes[cls] = (_activeKvBytes.TryGetValue(cls, out var b) ? b : 0) + kvBytes;
            }
            PublishPressure();
            NotifyChanged();
            return new Lease(this, cls, kvBytes);
        }

        private void Release(InferenceResourceClass cls, long kvBytes)
        {
            lock (_gate)
            {
                if (_active.TryGetValue(cls, out var n)) _active[cls] = Math.Max(0, n - 1);
                if (_activeKvBytes.TryGetValue(cls, out var b)) _activeKvBytes[cls] = Math.Max(0, b - kvBytes);
            }
            PublishPressure();
            NotifyChanged();
        }

        private void Record(InferenceResourceRequest request, InferenceAdmissionDecision decision)
        {
            lock (_gate)
            {
                _recent.Insert(0, $"{DateTimeOffset.Now:HH:mm:ss} {request.Class}/{request.Label}: {decision.Kind}{(decision.AdvisoryOnly ? " (advisory)" : "")} — {decision.Reason}");
                if (_recent.Count > 20) _recent.RemoveAt(_recent.Count - 1);
            }
            try
            {
                _bus?.Publish(new InferenceResourceEstimated(request.Class,
                    decision.Estimate.EstimatedVramBytes / Gib, decision.Estimate.Kv.ContextTokens,
                    decision.Estimate.Confidence) { Source = "Resources" });
                DomainEvent evt = decision.Kind switch
                {
                    InferenceAdmissionKind.Allowed => new InferenceAdmissionAllowed(request.Class, false),
                    InferenceAdmissionKind.AllowedWithWarning => new InferenceAdmissionAllowed(request.Class, true),
                    InferenceAdmissionKind.Queue => new InferenceAdmissionQueued(request.Class, decision.Reason),
                    InferenceAdmissionKind.Reject or InferenceAdmissionKind.RequireLowerContext or InferenceAdmissionKind.RequireModelReload
                        => new InferenceAdmissionRejected(request.Class, decision.Reason, decision.AdvisoryOnly),
                    _ => new InferenceAdmissionAllowed(request.Class, true),
                };
                if (decision.Kind != InferenceAdmissionKind.Allowed) evt = evt with { Severity = DomainEventSeverity.Warning };
                _bus?.Publish(evt with { Source = "Resources" });
            }
            catch {                   }
        }

        private void PublishPressure()
        {
            try
            {
                var gpu = GpuSnapshot();
                int total;
                lock (_gate) total = _active.Values.Sum();
                _bus?.Publish(new InferenceResourcePressureChanged(gpu.EstimatedTrackedGb,
                    Math.Max(0, gpu.TotalVramGb - gpu.SafetyMarginGb), total) { Source = "Resources" });
            }
            catch { }
        }

        private void NotifyChanged()
        {
            try { Changed?.Invoke(); } catch { }
        }

        private const double Gib = 1024.0 * 1024.0 * 1024.0;

        private sealed class Lease : IDisposable
        {
            private ResourceBudgetService? _owner;
            private readonly InferenceResourceClass _cls;
            private readonly long _kvBytes;
            public Lease(ResourceBudgetService owner, InferenceResourceClass cls, long kvBytes)
            { _owner = owner; _cls = cls; _kvBytes = kvBytes; }
            public void Dispose()
            {
                var owner = System.Threading.Interlocked.Exchange(ref _owner, null);
                owner?.Release(_cls, _kvBytes);
            }
        }

        private sealed class NoopLease : IDisposable
        {
            public static readonly NoopLease Instance = new();
            public void Dispose() { }
        }
    }
}
