using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Events;

namespace LLATIA.Core.Health
{

    public enum HealthStatus { Healthy = 0, Degraded = 1, Unhealthy = 2, Unavailable = 3, Unknown = 4 }

    public enum ReadinessStatus { Ready = 0, Partial = 1, NotReady = 2, OptionalUnavailable = 3, Unknown = 4 }

    public enum HealthSeverity { Info = 0, Warning = 1, Error = 2, Critical = 3 }

    public enum HealthCategory
    {
        Storage, AiEngine, LocalApi, Memory, Rag, Agentic, Connector, Plugin,
        BrowserAutomation, Persona, Voice, Auth, Sync, UnityProcess, Ipc,
        Automation, Subagents, Configuration,
    }

    public sealed record DegradedReason(string Code, string Message);

    public sealed record HealthProbeResult(
        string ProbeId,
        string DisplayName,
        HealthCategory Category,
        HealthStatus Status,
        ReadinessStatus Readiness,
        string Message)
    {
        public HealthSeverity Severity { get; init; } = HealthSeverity.Info;
        public IReadOnlyList<DegradedReason> DegradedReasons { get; init; } = Array.Empty<DegradedReason>();
        public DateTimeOffset LastCheckedUtc { get; init; } = DateTimeOffset.UtcNow;
        public TimeSpan Duration { get; init; }
        public bool CanRecover { get; init; } = true;
        public string? FixHint { get; init; }
        public bool RequiresRestart { get; init; }
        public string? Details { get; init; }
        public bool IsOptional { get; init; }
    }

    public sealed record HealthPolicy
    {
        public TimeSpan ProbeTimeout { get; init; } = TimeSpan.FromSeconds(3);
        public TimeSpan PeriodicInterval { get; init; } = TimeSpan.FromSeconds(30);
        public TimeSpan TriggerDebounce { get; init; } = TimeSpan.FromSeconds(2);
    }

    public sealed record HealthSnapshot(
        string Id,
        DateTimeOffset TakenUtc,
        TimeSpan Duration,
        IReadOnlyList<HealthProbeResult> Results,
        HealthStatus OverallHealth,
        ReadinessStatus OverallReadiness,
        int CriticalCount,
        int WarningCount,
        int OptionalUnavailableCount,
        ReadinessStatus ReadyForChat,
        ReadinessStatus ReadyForAgentic,
        ReadinessStatus ReadyForCompanion,
        ReadinessStatus ReadyForResearch)
    {
        public HealthProbeResult? Get(string probeId)
        {
            foreach (var r in Results) if (r.ProbeId == probeId) return r;
            return null;
        }

        public string PlainSummary()
        {
            if (OverallHealth == HealthStatus.Unhealthy) return "Something important isn't working — open Settings → Health for details.";
            if (ReadyForChat == ReadinessStatus.NotReady) return "Needs a model — load one in the Model Library to start chatting.";
            if (Get("storage.memory")?.Status is HealthStatus.Unhealthy or HealthStatus.Unavailable) return "Memory is unavailable — chat works, but the companion won't remember.";
            if (ReadyForCompanion is ReadinessStatus.OptionalUnavailable or ReadinessStatus.NotReady) return "Ready — companion not connected (optional).";
            if (OverallHealth == HealthStatus.Degraded) return "Ready, with warnings — see Settings → Health.";
            return "Ready.";
        }
    }

    public interface IHealthProbe
    {
        string Id { get; }
        string DisplayName { get; }
        HealthCategory Category { get; }
        bool IsOptional { get; }
        Task<HealthProbeResult> CheckAsync(CancellationToken ct);
    }

    public sealed class DelegateHealthProbe : IHealthProbe
    {
        private readonly Func<HealthProbeResult> _check;
        public DelegateHealthProbe(string id, string displayName, HealthCategory category, bool isOptional,
            Func<HealthProbeResult> check)
        { Id = id; DisplayName = displayName; Category = category; IsOptional = isOptional; _check = check; }

        public string Id { get; }
        public string DisplayName { get; }
        public HealthCategory Category { get; }
        public bool IsOptional { get; }
        public Task<HealthProbeResult> CheckAsync(CancellationToken ct) => Task.Run(_check, ct);
    }

    public interface IHealthService : IDisposable
    {
        HealthSnapshot? LatestSnapshot { get; }
        event Action<HealthSnapshot>? SnapshotChanged;

        Task<HealthSnapshot> CheckAllAsync(CancellationToken ct = default);

        void RefreshSoon();

        void StartPeriodic();

        Task StopAsync(CancellationToken ct = default);

        string? ExportReportArtifact();
    }


    public sealed record HealthCheckStarted(int ProbeCount) : DomainEvent
    {
        public override string EventName => "health.check.started";
        public override string Summary => $"Health check started ({ProbeCount} probes)";
    }

    public sealed record HealthCheckCompleted(
        HealthStatus Overall, ReadinessStatus Readiness, int Criticals, int Warnings, int OptionalUnavailable, double DurationMs) : DomainEvent
    {
        public override string EventName => "health.check.completed";
        public override string Summary =>
            $"Health check completed: {Overall}/{Readiness} — {Criticals} critical, {Warnings} warning, {OptionalUnavailable} optional-unavailable in {DurationMs:0} ms";
    }

    public sealed record HealthStatusChanged(HealthStatus Previous, HealthStatus Current) : DomainEvent
    {
        public override string EventName => "health.status.changed";
        public override string Summary => $"Overall health changed: {Previous} → {Current}";
    }

    public sealed record ReadinessChanged(ReadinessStatus Previous, ReadinessStatus Current) : DomainEvent
    {
        public override string EventName => "health.readiness.changed";
        public override string Summary => $"Overall readiness changed: {Previous} → {Current}";
    }
}
