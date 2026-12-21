using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Events;

namespace LLATIA.Core.Background
{

    public sealed record BackgroundTaskId(string Value)
    {
        public static BackgroundTaskId From(string value) => new(value ?? "");
        public override string ToString() => Value;
    }

    public enum BackgroundTaskKind
    {
        MemoryExtraction, MemoryCuration, RagReindex, WebRefresh, ConnectorRefresh,
        HealthCheck, SyncSettings, ArtifactCleanup, TraceCleanup, BrowserSessionCleanup,
        IpcWatchdog, BackendSocketWatchdog, AutomationLoop, ModelWarmup, Custom,
    }

    public enum BackgroundTaskStatus
    {
        NotStarted = 0, Scheduled = 1, Running = 2, Succeeded = 3, Failed = 4,
        Retrying = 5, Cancelled = 6, Disabled = 7, Degraded = 8, Stopped = 9,
    }

    public enum BackgroundTaskCriticality { Critical = 0, Important = 1, Optional = 2 }

    public enum BackgroundRetryKind { None = 0, FixedDelay = 1, ExponentialBackoff = 2 }

    public enum BackgroundShutdownBehavior { CancelImmediately = 0, GracefulTimeout = 1, FireAndForget = 2 }

    public sealed record BackgroundTaskRetryPolicy(
        BackgroundRetryKind Kind = BackgroundRetryKind.None,
        int MaxAttempts = 3)
    {
        public TimeSpan BaseDelay { get; init; } = TimeSpan.FromSeconds(30);
        public TimeSpan MaxDelay { get; init; } = TimeSpan.FromMinutes(15);
        public bool UseJitter { get; init; } = true;
    }

    public sealed record BackgroundTaskPolicy
    {
        public TimeSpan? Interval { get; init; }
        public TimeSpan StartupDelay { get; init; } = TimeSpan.FromSeconds(60);
        public bool RunOnStartup { get; init; }
        public bool SkipIfAlreadyRunning { get; init; } = true;
        public BackgroundTaskRetryPolicy Retry { get; init; } = new();
        public BackgroundTaskCriticality Criticality { get; init; } = BackgroundTaskCriticality.Optional;
        public BackgroundShutdownBehavior Shutdown { get; init; } = BackgroundShutdownBehavior.CancelImmediately;
        public TimeSpan GracefulShutdownTimeout { get; init; } = TimeSpan.FromSeconds(5);
    }

    public sealed class BackgroundTaskRunContext
    {
        public BackgroundTaskRunContext(CancellationToken ct) => CancellationToken = ct;
        public CancellationToken CancellationToken { get; }
        public string? ProgressNote { get; set; }
        public string? AgentTaskId { get; set; }
    }

    public sealed record BackgroundTaskRegistration(
        BackgroundTaskId Id,
        string DisplayName,
        BackgroundTaskKind Kind,
        string OwnerModule,
        BackgroundTaskPolicy Policy)
    {
        public bool Enabled { get; init; } = true;

        public Func<BackgroundTaskRunContext, Task>? Run { get; init; }

        public Func<BackgroundTaskStatus>? StatusProbe { get; init; }

        public bool SafeToRunOnDemand { get; init; }
    }

    public sealed record BackgroundTaskRunRecord(
        string RunId,
        DateTimeOffset StartedUtc,
        DateTimeOffset? CompletedUtc,
        TimeSpan Duration,
        BackgroundTaskStatus Status,
        string? ErrorSummary,
        int Attempt,
        string? AgentTaskId = null,
        string? ProgressNote = null);

    public sealed record BackgroundTaskHealth(
        BackgroundTaskId Id, BackgroundTaskCriticality Criticality, BackgroundTaskStatus Status,
        int ConsecutiveFailures)
    {
        public bool IsHealthy => Status is not (BackgroundTaskStatus.Failed or BackgroundTaskStatus.Degraded);
    }

    public sealed record BackgroundTaskSnapshot(
        BackgroundTaskId Id,
        string DisplayName,
        BackgroundTaskKind Kind,
        string OwnerModule,
        BackgroundTaskCriticality Criticality,
        bool Enabled,
        BackgroundTaskStatus Status,
        DateTimeOffset? LastStartedUtc,
        DateTimeOffset? LastCompletedUtc,
        TimeSpan? LastDuration,
        string? LastErrorSummary,
        int RetryCount,
        DateTimeOffset? NextRetryUtc,
        DateTimeOffset? NextRunUtc,
        bool IsCancellationRequested,
        bool IsExternal,
        bool SafeToRunOnDemand,
        IReadOnlyList<BackgroundTaskRunRecord> RecentRuns);

    public interface IBackgroundTaskSupervisor : IDisposable
    {
        bool IsRunning { get; }

        void Register(BackgroundTaskRegistration registration);
        void Unregister(BackgroundTaskId id);

        void Start();

        bool RunOnce(BackgroundTaskId id);

        bool Cancel(BackgroundTaskId id);

        void ReportExternalRun(BackgroundTaskId id, bool success, TimeSpan duration, string? errorSummary = null);

        IReadOnlyList<BackgroundTaskSnapshot> Snapshots();
        IReadOnlyList<BackgroundTaskHealth> HealthView();

        event Action? Changed;

        Task ShutdownAllAsync(CancellationToken ct = default);
    }


    public sealed record BackgroundTaskRegistered(string TaskId, BackgroundTaskKind Kind, bool External) : DomainEvent(TaskId)
    {
        public override string EventName => "background.task.registered";
        public override string Summary => $"Background task registered: {TaskId} ({Kind}{(External ? ", external" : "")})";
    }

    public sealed record BackgroundTaskStarted(string TaskId, int Attempt) : DomainEvent(TaskId)
    {
        public override string EventName => "background.task.started";
        public override string Summary => $"Background task started: {TaskId} (attempt {Attempt})";
    }

    public sealed record BackgroundTaskCompleted(string TaskId, double DurationMs) : DomainEvent(TaskId)
    {
        public override string EventName => "background.task.completed";
        public override string Summary => $"Background task completed: {TaskId} in {DurationMs:0} ms";
    }

    public sealed record BackgroundTaskFailed(string TaskId, int Attempt, string ErrorType) : DomainEvent(TaskId)
    {
        public override string EventName => "background.task.failed";
        public override string Summary => $"Background task FAILED: {TaskId} (attempt {Attempt}, {ErrorType})";
    }

    public sealed record BackgroundTaskRetryScheduled(string TaskId, int NextAttempt, double DelaySeconds) : DomainEvent(TaskId)
    {
        public override string EventName => "background.task.retry";
        public override string Summary => $"Background task retry scheduled: {TaskId} (attempt {NextAttempt} in {DelaySeconds:0}s)";
    }

    public sealed record BackgroundTaskCancelled(string TaskId) : DomainEvent(TaskId)
    {
        public override string EventName => "background.task.cancelled";
        public override string Summary => $"Background task cancelled: {TaskId}";
    }

    public sealed record BackgroundTaskSupervisorStarted(int TaskCount) : DomainEvent
    {
        public override string EventName => "background.supervisor.started";
        public override string Summary => $"Background task supervisor started ({TaskCount} tasks)";
    }

    public sealed record BackgroundTaskSupervisorStopped(int CancelledTasks) : DomainEvent
    {
        public override string EventName => "background.supervisor.stopped";
        public override string Summary => $"Background task supervisor stopped ({CancelledTasks} task(s) cancelled)";
    }
}
