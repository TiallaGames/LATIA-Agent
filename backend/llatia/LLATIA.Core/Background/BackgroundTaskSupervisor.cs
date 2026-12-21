using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Agents;
using LLATIA.Core.Events;

namespace LLATIA.Core.Background
{
    public sealed class BackgroundTaskSupervisor : IBackgroundTaskSupervisor
    {
        private const int MaxRunRecords = 10;

        private sealed class TaskState
        {
            public required BackgroundTaskRegistration Registration;
            public BackgroundTaskStatus Status = BackgroundTaskStatus.NotStarted;
            public DateTimeOffset? LastStartedUtc;
            public DateTimeOffset? LastCompletedUtc;
            public TimeSpan? LastDuration;
            public string? LastErrorSummary;
            public int RetryCount;
            public int ConsecutiveFailures;
            public DateTimeOffset? NextRetryUtc;
            public DateTimeOffset? NextRunUtc;
            public Timer? Timer;
            public Timer? RetryTimer;
            public CancellationTokenSource? RunCts;
            public Task? RunningTask;
            public readonly List<BackgroundTaskRunRecord> Records = new();
        }

        private readonly object _gate = new();
        private readonly Dictionary<string, TaskState> _tasks = new(StringComparer.OrdinalIgnoreCase);
        private readonly IDomainEventBus? _bus;
        private readonly CancellationTokenSource _master = new();
        private readonly Random _jitter = new();
        private bool _started;
        private bool _stopped;

        public BackgroundTaskSupervisor(IDomainEventBus? bus = null,
            Correlation.ICorrelationContextFactory? correlation = null,
            Scheduling.IAgentResourceScheduler? resources = null,
            Execution.IExecutionContextFactory? contexts = null)
        {
            _bus = bus;
            _correlation = correlation;
            _resources = resources;
            _contexts = contexts;
        }

        private readonly Correlation.ICorrelationContextFactory? _correlation;
        private readonly Scheduling.IAgentResourceScheduler? _resources;
        private readonly Execution.IExecutionContextFactory? _contexts;

        public bool IsRunning { get { lock (_gate) return _started && !_stopped; } }

        public event Action? Changed;


        public void Register(BackgroundTaskRegistration registration)
        {
            if (registration is null || string.IsNullOrWhiteSpace(registration.Id.Value)) return;
            lock (_gate)
            {
                if (_tasks.ContainsKey(registration.Id.Value)) return;
                var state = new TaskState
                {
                    Registration = registration,
                    Status = !registration.Enabled ? BackgroundTaskStatus.Disabled
                        : registration.Run is null ? BackgroundTaskStatus.Scheduled
                        : BackgroundTaskStatus.NotStarted,
                };
                _tasks[registration.Id.Value] = state;
                if (_started) ScheduleLocked(state, initial: true);
            }
            Publish(new BackgroundTaskRegistered(registration.Id.Value, registration.Kind, registration.Run is null));
            NotifyChanged();
        }

        public void Unregister(BackgroundTaskId id)
        {
            lock (_gate)
            {
                if (!_tasks.TryGetValue(id.Value, out var state)) return;
                state.Timer?.Dispose();
                state.RetryTimer?.Dispose();
                try { state.RunCts?.Cancel(); } catch { }
                _tasks.Remove(id.Value);
            }
            NotifyChanged();
        }

        public void Start()
        {
            int count;
            lock (_gate)
            {
                if (_started || _stopped) return;
                _started = true;
                foreach (var state in _tasks.Values) ScheduleLocked(state, initial: true);
                count = _tasks.Count;
            }
            Publish(new BackgroundTaskSupervisorStarted(count));
            NotifyChanged();
        }

        private void ScheduleLocked(TaskState state, bool initial)
        {
            var reg = state.Registration;
            if (reg.Run is null || !reg.Enabled || reg.Policy.Interval is not { } interval) return;

            var due = initial
                ? (reg.Policy.RunOnStartup ? reg.Policy.StartupDelay : reg.Policy.StartupDelay + interval)
                : interval;
            if (due < TimeSpan.FromSeconds(1)) due = TimeSpan.FromSeconds(1);

            state.NextRunUtc = DateTimeOffset.UtcNow + due;
            if (state.Status is BackgroundTaskStatus.NotStarted or BackgroundTaskStatus.Succeeded) state.Status = BackgroundTaskStatus.Scheduled;
            state.Timer?.Dispose();
            state.Timer = new Timer(_ => TryRun(reg.Id, manual: false), null, due, interval);
        }


        public bool RunOnce(BackgroundTaskId id)
        {
            lock (_gate)
            {
                if (!_tasks.TryGetValue(id.Value, out var state)) return false;
                if (state.Registration.Run is null || !state.Registration.SafeToRunOnDemand) return false;
                state.RetryCount = 0;
            }
            TryRun(id, manual: true);
            return true;
        }

        public bool Cancel(BackgroundTaskId id)
        {
            CancellationTokenSource? cts;
            lock (_gate)
            {
                if (!_tasks.TryGetValue(id.Value, out var state) || state.RunCts is null) return false;
                cts = state.RunCts;
            }
            try { cts.Cancel(); } catch { }
            Publish(new BackgroundTaskCancelled(id.Value));
            return true;
        }

        private void TryRun(BackgroundTaskId id, bool manual, int attempt = 1)
        {
            TaskState? state;
            BackgroundTaskRegistration reg;
            CancellationTokenSource cts;

            Scheduling.AgentResourcePermit? permit = null;
            if (_resources is not null)
            {
                var admission = _resources.TryAcquire(new Scheduling.AgentResourceRequest(
                    Scheduling.AgentResourceClass.BackgroundJob, "BackgroundTaskSupervisor")
                {
                    Priority = manual ? Scheduling.AgentResourcePriority.UserInteractiveLow
                                      : Scheduling.AgentResourcePriority.Background,
                });
                permit = admission.Permit;
                if (!admission.Admitted)
                {
                    NotifyChanged();
                    return;
                }
            }

            lock (_gate)
            {
                if (_stopped || !_tasks.TryGetValue(id.Value, out state)) { permit?.Release(); return; }
                reg = state.Registration;
                if (reg.Run is null || !reg.Enabled) { permit?.Release(); return; }
                if (state.RunningTask is { IsCompleted: false })
                {
                    if (reg.Policy.SkipIfAlreadyRunning || !manual) { permit?.Release(); return; }
                }
                cts = CancellationTokenSource.CreateLinkedTokenSource(_master.Token);
                state.RunCts = cts;
                state.Status = BackgroundTaskStatus.Running;
                state.LastStartedUtc = DateTimeOffset.UtcNow;
                state.NextRetryUtc = null;
                state.RunningTask = ExecuteAsync(state, reg, cts, attempt, permit);
            }
            NotifyChanged();
        }

        private async Task ExecuteAsync(TaskState state, BackgroundTaskRegistration reg,
            CancellationTokenSource cts, int attempt, Scheduling.AgentResourcePermit? resourcePermit = null)
        {
            using var _ = resourcePermit;
            var sw = Stopwatch.StartNew();
            var context = new BackgroundTaskRunContext(cts.Token);

            using var correlationScope = _correlation?.BeginRoot(Correlation.CorrelationSource.BackgroundTask);

            await using var execScope = _contexts?.BeginRoot(new Execution.ExecutionContextOptions
            {
                Kind = Execution.ExecutionContextKind.BackgroundTask,
                Source = Execution.ExecutionContextSource.Background,
                ExternalCancellation = cts.Token,
                Subsystem = reg.Id.Value,
            });

            Publish(new BackgroundTaskStarted(reg.Id.Value, attempt));
            string? error = null;
            var cancelled = false;
            try
            {
                var captured = correlationScope?.Context;
                await Task.Run(async () =>
                {
                    using var inner = captured is null ? null : _correlation?.BeginLinked(captured);
                    await reg.Run!(context).ConfigureAwait(false);
                }, CancellationToken.None).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { cancelled = true; }
            catch (Exception ex)
            {
                var msg = SecretRedactor.Redact(ex.Message) ?? ex.Message;
                if (msg.Length > 200) msg = msg[..200] + "…";
                error = $"{ex.GetType().Name}: {msg}";
                try { execScope?.Context.MarkFailed(ex); } catch { }
            }
            sw.Stop();

            DomainEvent? followUp = null;
            lock (_gate)
            {
                state.RunCts = null;
                state.LastCompletedUtc = DateTimeOffset.UtcNow;
                state.LastDuration = sw.Elapsed;

                BackgroundTaskStatus status;
                if (cancelled) { status = BackgroundTaskStatus.Cancelled; state.ConsecutiveFailures = 0; }
                else if (error is null)
                {
                    status = reg.Policy.Interval is null ? BackgroundTaskStatus.Succeeded : BackgroundTaskStatus.Scheduled;
                    state.ConsecutiveFailures = 0;
                    state.RetryCount = 0;
                    state.LastErrorSummary = null;
                    if (reg.Policy.Interval is { } iv && !_stopped)
                        state.NextRunUtc = DateTimeOffset.UtcNow + iv;
                    followUp = new BackgroundTaskCompleted(reg.Id.Value, sw.Elapsed.TotalMilliseconds);
                }
                else
                {
                    state.ConsecutiveFailures++;
                    state.LastErrorSummary = error;
                    var retry = reg.Policy.Retry;
                    if (retry.Kind != BackgroundRetryKind.None && attempt < retry.MaxAttempts && !_stopped)
                    {
                        status = BackgroundTaskStatus.Retrying;
                        state.RetryCount = attempt;
                        var delay = ComputeRetryDelay(retry, attempt);
                        state.NextRetryUtc = DateTimeOffset.UtcNow + delay;
                        var next = attempt + 1;
                        state.RetryTimer?.Dispose();
                        state.RetryTimer = new Timer(_ => TryRun(reg.Id, manual: false, next), null, delay, Timeout.InfiniteTimeSpan);
                        followUp = new BackgroundTaskRetryScheduled(reg.Id.Value, next, delay.TotalSeconds);
                    }
                    else
                    {
                        status = BackgroundTaskStatus.Failed;
                        state.RetryCount = attempt;
                        followUp = new BackgroundTaskFailed(reg.Id.Value, attempt, error.Split(':')[0])
                        { Severity = reg.Policy.Criticality == BackgroundTaskCriticality.Critical ? DomainEventSeverity.Error : DomainEventSeverity.Warning };
                    }
                }
                state.Status = status;

                state.Records.Insert(0, new BackgroundTaskRunRecord(
                    Guid.NewGuid().ToString("N")[..8], state.LastStartedUtc ?? DateTimeOffset.UtcNow,
                    state.LastCompletedUtc, sw.Elapsed, status, error, attempt,
                    context.AgentTaskId, context.ProgressNote));
                if (state.Records.Count > MaxRunRecords) state.Records.RemoveAt(state.Records.Count - 1);
            }
            if (followUp is not null) Publish(followUp);
            NotifyChanged();
        }

        private TimeSpan ComputeRetryDelay(BackgroundTaskRetryPolicy retry, int attempt)
        {
            var delay = retry.Kind == BackgroundRetryKind.ExponentialBackoff
                ? TimeSpan.FromMilliseconds(retry.BaseDelay.TotalMilliseconds * Math.Pow(2, attempt - 1))
                : retry.BaseDelay;
            if (delay > retry.MaxDelay) delay = retry.MaxDelay;
            if (retry.UseJitter)
            {
                double factor;
                lock (_jitter) factor = 0.8 + _jitter.NextDouble() * 0.4;
                delay = TimeSpan.FromMilliseconds(delay.TotalMilliseconds * factor);
            }
            return delay < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : delay;
        }


        public void ReportExternalRun(BackgroundTaskId id, bool success, TimeSpan duration, string? errorSummary = null)
        {
            lock (_gate)
            {
                if (!_tasks.TryGetValue(id.Value, out var state) || state.Registration.Run is not null) return;
                var now = DateTimeOffset.UtcNow;
                state.LastStartedUtc = now - duration;
                state.LastCompletedUtc = now;
                state.LastDuration = duration;
                if (success) { state.ConsecutiveFailures = 0; state.LastErrorSummary = null; state.Status = BackgroundTaskStatus.Succeeded; }
                else
                {
                    state.ConsecutiveFailures++;
                    var msg = SecretRedactor.Redact(errorSummary) ?? errorSummary ?? "failed";
                    state.LastErrorSummary = msg.Length > 200 ? msg[..200] + "…" : msg;
                    state.Status = BackgroundTaskStatus.Degraded;
                }
                state.Records.Insert(0, new BackgroundTaskRunRecord(
                    Guid.NewGuid().ToString("N")[..8], state.LastStartedUtc.Value, now, duration,
                    state.Status, state.LastErrorSummary, 1));
                if (state.Records.Count > MaxRunRecords) state.Records.RemoveAt(state.Records.Count - 1);
            }
            NotifyChanged();
        }


        public IReadOnlyList<BackgroundTaskSnapshot> Snapshots()
        {
            lock (_gate)
            {
                return _tasks.Values.Select(s =>
                {
                    var status = s.Status;
                    if (s.Registration.Run is null && s.Registration.StatusProbe is not null
                        && status is BackgroundTaskStatus.Scheduled or BackgroundTaskStatus.Succeeded)
                    {
                        try { status = s.Registration.StatusProbe(); } catch { status = BackgroundTaskStatus.Degraded; }
                    }
                    return new BackgroundTaskSnapshot(
                        s.Registration.Id, s.Registration.DisplayName, s.Registration.Kind,
                        s.Registration.OwnerModule, s.Registration.Policy.Criticality, s.Registration.Enabled,
                        status, s.LastStartedUtc, s.LastCompletedUtc, s.LastDuration, s.LastErrorSummary,
                        s.RetryCount, s.NextRetryUtc, s.NextRunUtc,
                        s.RunCts?.IsCancellationRequested ?? false,
                        IsExternal: s.Registration.Run is null,
                        s.Registration.SafeToRunOnDemand,
                        s.Records.ToList());
                }).OrderBy(s => s.DisplayName).ToList();
            }
        }

        public IReadOnlyList<BackgroundTaskHealth> HealthView()
        {
            lock (_gate)
            {
                return _tasks.Values.Select(s => new BackgroundTaskHealth(
                    s.Registration.Id, s.Registration.Policy.Criticality, s.Status, s.ConsecutiveFailures)).ToList();
            }
        }


        public async Task ShutdownAllAsync(CancellationToken ct = default)
        {
            List<(TaskState State, Task Running)> graceful = new();
            int cancelled = 0;
            lock (_gate)
            {
                if (_stopped) return;
                _stopped = true;
                foreach (var state in _tasks.Values)
                {
                    state.Timer?.Dispose(); state.Timer = null;
                    state.RetryTimer?.Dispose(); state.RetryTimer = null;
                    state.NextRunUtc = null;
                    var behavior = state.Registration.Policy.Shutdown;
                    if (state.RunningTask is { IsCompleted: false } running)
                    {
                        switch (behavior)
                        {
                            case BackgroundShutdownBehavior.GracefulTimeout:
                                graceful.Add((state, running));
                                break;
                            case BackgroundShutdownBehavior.FireAndForget:
                                state.Status = BackgroundTaskStatus.Stopped;
                                break;
                            default:
                                try { state.RunCts?.Cancel(); } catch { }
                                cancelled++;
                                break;
                        }
                    }
                    if (state.Status is BackgroundTaskStatus.Scheduled or BackgroundTaskStatus.Retrying or BackgroundTaskStatus.NotStarted)
                        state.Status = BackgroundTaskStatus.Stopped;
                }
            }
            try { _master.Cancel(); } catch { }

            foreach (var (state, running) in graceful)
            {
                var done = await Task.WhenAny(running, Task.Delay(state.Registration.Policy.GracefulShutdownTimeout, CancellationToken.None)).ConfigureAwait(false);
                if (done != running)
                {
                    try { state.RunCts?.Cancel(); } catch { }
                    cancelled++;
                }
            }
            Publish(new BackgroundTaskSupervisorStopped(cancelled));
            NotifyChanged();
        }

        public void Dispose()
        {
            lock (_gate)
            {
                foreach (var state in _tasks.Values) { state.Timer?.Dispose(); state.RetryTimer?.Dispose(); try { state.RunCts?.Cancel(); } catch { } }
            }
            try { _master.Cancel(); } catch { }
            _master.Dispose();
        }


        private void Publish(DomainEvent evt)
        {
            try { _bus?.Publish(evt with { Source = "BackgroundTasks" }); } catch {                   }
        }

        private void NotifyChanged()
        {
            try { Changed?.Invoke(); } catch {                                                    }
        }
    }
}
