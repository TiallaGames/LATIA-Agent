
using System;
using System.Collections.Generic;
using System.Linq;
using LLATIA.Core.Events;

namespace LLATIA.Core.Observability
{
    public sealed record AgentMetric(string Group, string Name, double Value, string Display);

    public sealed record AgentLatencyMetric(string Operation, double AvgMs, double MaxMs, int Samples);

    public sealed record AgentQueueMetric(string Queue, int Depth, int Active, string Status);

    public sealed record AgentToolMetric(string Name, int Count, int Failures);

    public sealed record AgentPermissionMetric(
        long Evaluations, long Allowed, long Denied, long ApprovalsRequired, long Conflicts, long Previews);

    public sealed record AgentMemoryMetric(
        int SemanticMemories, int ChatMessages,
        int WebCacheTotal, int WebCacheStale, int WebCacheExpired,
        int ArtifactCount, long ArtifactBytes, int TraceCount,
        long ArtifactPhysicalBytes = 0);

    public sealed record AgentResourceMetric(
        int TotalActive, int TotalQueued, string Pressure,
        long Granted, long Rejected, long Deferred, long SecurityBlocked, long ExpiredPermits);

    public sealed record AgentFailureSummary(
        int RecentWarnings, int RecentErrors, IReadOnlyList<string> TopFailureSources);

    public sealed record AgentCorrelationSummary(
        long RootsCreated, long ChildOperations, long ExternalAccepted, long ExternalRejected,
        long PropagationMisses, double RecentEventCoveragePercent);

    public sealed record AgentObservabilitySnapshot(
        DateTimeOffset ComputedUtc,
        IReadOnlyList<AgentMetric> EventHistogram,
        IReadOnlyList<AgentQueueMetric> Queues,
        IReadOnlyList<AgentToolMetric> BoundaryCounters,
        AgentPermissionMetric? Permissions,
        AgentMemoryMetric? Memory,
        AgentResourceMetric? Resources,
        AgentFailureSummary Failures,
        AgentCorrelationSummary? Correlation,
        IReadOnlyList<AgentLatencyMetric> Latency,
        IReadOnlyList<string> UnavailableSections);


    public sealed record AgentObservabilitySnapshotUpdated(int MetricCount) : DomainEvent
    {
        public override string EventName => "agent-observability.snapshot";
        public override string Summary => $"Agent observability snapshot updated ({MetricCount} metric(s))";
    }

    public sealed record AgentMetricThresholdExceeded(string Metric, double Value, double Threshold) : DomainEvent
    {
        public override string EventName => "agent-observability.threshold";
        public override string Summary => $"Agent metric '{Metric}' exceeded its threshold ({Value:0.#} > {Threshold:0.#})";
    }

    public sealed record AgentFailureSummaryUpdated(int Warnings, int Errors) : DomainEvent
    {
        public override string EventName => "agent-observability.failures";
        public override string Summary => $"Agent failure summary: {Errors} error(s), {Warnings} warning(s) in the recent window";
    }


    public static class AgentObservabilityBuilder
    {
        private const int RecentEventWindow = 300;
        private const int MaxHistogramRows = 16;

        public static AgentObservabilitySnapshot Build(
            IDomainEventBus? bus = null,
            Scheduling.IAgentResourceScheduler? resources = null,
            Security.ISecurityPolicyCenter? security = null,
            Web.IWebContentCache? webCache = null,
            Artifacts.ArtifactTraceStore? artifacts = null,
            Memory.MemoryStore? memoryStore = null,
            Correlation.ICorrelationContextFactory? correlation = null,
            Agentic.ToolObservationBoundary? boundary = null)
        {
            var unavailable = new List<string>();

            var histogram = Array.Empty<AgentMetric>() as IReadOnlyList<AgentMetric>;
            var failures = new AgentFailureSummary(0, 0, Array.Empty<string>());
            double coverage = -1;
            try
            {
                if (bus is null) unavailable.Add("events");
                else
                {
                    var recent = bus.RecentEvents(RecentEventWindow);
                    histogram = recent
                        .GroupBy(e => e.EventName)
                        .OrderByDescending(g => g.Count())
                        .Take(MaxHistogramRows)
                        .Select(g => new AgentMetric("events", g.Key, g.Count(), $"{g.Key} ×{g.Count()}"))
                        .ToArray();

                    var warnings = recent.Count(e => e.Severity == DomainEventSeverity.Warning);
                    var errors = recent.Count(e => e.Severity >= DomainEventSeverity.Error);
                    var topSources = recent
                        .Where(e => e.Severity >= DomainEventSeverity.Warning)
                        .GroupBy(e => e.Source)
                        .OrderByDescending(g => g.Count())
                        .Take(5)
                        .Select(g => $"{g.Key} ×{g.Count()}")
                        .ToArray();
                    failures = new AgentFailureSummary(warnings, errors, topSources);

                    if (recent.Count > 0)
                        coverage = 100.0 * recent.Count(e => !string.IsNullOrEmpty(e.CorrelationId)) / recent.Count;
                }
            }
            catch { unavailable.Add("events"); }

            var queues = new List<AgentQueueMetric>();
            AgentResourceMetric? resourceMetric = null;
            try
            {
                if (resources is null) unavailable.Add("resources");
                else
                {
                    var s = resources.GetSnapshot();
                    resourceMetric = new AgentResourceMetric(s.TotalActive, s.TotalQueued, s.Pressure.ToString(),
                        s.Granted, s.Rejected, s.Deferred, s.SecurityBlocked, s.ExpiredPermits);
                    foreach (var (cls, queued) in s.QueuedByClass.OrderByDescending(p => p.Value).Take(8))
                        queues.Add(new AgentQueueMetric(cls.ToString(), queued,
                            s.ActiveByClass.TryGetValue(cls, out var act) ? act : 0, s.Pressure.ToString()));
                    foreach (var (cls, active) in s.ActiveByClass.Where(p => p.Value > 0).OrderByDescending(p => p.Value).Take(8))
                        if (queues.All(q => q.Queue != cls.ToString()))
                            queues.Add(new AgentQueueMetric(cls.ToString(), 0, active, s.Pressure.ToString()));
                }
            }
            catch { unavailable.Add("resources"); }

            AgentPermissionMetric? permissions = null;
            try
            {
                if (security is null) unavailable.Add("security");
                else
                {
                    var s = security.GetStats();
                    permissions = new AgentPermissionMetric(s.Evaluations, s.Allowed, s.Denied,
                        s.ApprovalsRequired, s.ConflictsDetected, s.PreviewsGenerated);
                }
            }
            catch { unavailable.Add("security"); }

            AgentMemoryMetric? memory = null;
            try
            {
                var semantic = 0; var chat = 0;
                var hasAny = false;
                if (memoryStore is not null)
                {
                    semantic = memoryStore.CountSemanticMemoriesAsync().GetAwaiter().GetResult();
                    chat = memoryStore.CountChatMessagesAsync().GetAwaiter().GetResult();
                    hasAny = true;
                }
                var (webTotal, _, webStale, webExpired, _) = webCache?.Counts() ?? (0, 0, 0, 0, 0);
                hasAny |= webCache is not null;
                var artifactStats = artifacts?.Stats();
                hasAny |= artifactStats is not null;

                if (hasAny)
                    memory = new AgentMemoryMetric(semantic, chat, webTotal, webStale, webExpired,
                        artifactStats?.ArtifactCount ?? 0, artifactStats?.TotalBytes ?? 0, artifactStats?.TraceCount ?? 0,
                        artifactStats?.PhysicalBytes ?? 0);
                else unavailable.Add("memory");
            }
            catch { unavailable.Add("memory"); }

            var boundaryRows = new List<AgentToolMetric>();
            try
            {
                if (boundary is null) unavailable.Add("tool-boundary");
                else
                {
                    boundaryRows.Add(new AgentToolMetric("injection-warnings", (int)Math.Min(int.MaxValue, boundary.InjectionWarnings), 0));
                    boundaryRows.Add(new AgentToolMetric("truncations", (int)Math.Min(int.MaxValue, boundary.Truncations), 0));
                    boundaryRows.Add(new AgentToolMetric("redactions", (int)Math.Min(int.MaxValue, boundary.Redactions), 0));
                }
            }
            catch { unavailable.Add("tool-boundary"); }

            AgentCorrelationSummary? correlationSummary = null;
            try
            {
                if (correlation is not null)
                {
                    var d = correlation.GetDiagnostics();
                    correlationSummary = new AgentCorrelationSummary(d.RootsCreated, d.ChildOperationsCreated,
                        d.ExternalAccepted, d.ExternalRejected, d.PropagationMisses, Math.Max(0, coverage));
                }
                else if (coverage >= 0)
                    correlationSummary = new AgentCorrelationSummary(0, 0, 0, 0, 0, coverage);
                else unavailable.Add("correlation");
            }
            catch { unavailable.Add("correlation"); }

            return new AgentObservabilitySnapshot(
                DateTimeOffset.UtcNow, histogram, queues, boundaryRows,
                permissions, memory, resourceMetric, failures, correlationSummary,
                Latency: Array.Empty<AgentLatencyMetric>(),
                UnavailableSections: unavailable);
        }
    }
}
