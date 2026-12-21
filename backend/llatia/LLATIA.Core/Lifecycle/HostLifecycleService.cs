using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Events;
using LLATIA.Core.Health;

namespace LLATIA.Core.Lifecycle
{
    public sealed class HostLifecycleService : IHostLifecycleService
    {
        private readonly object _gate = new();
        private readonly List<IHostedLifecycleParticipant> _participants = new();
        private readonly Dictionary<string, ServiceLifecycleState> _lastStates = new(StringComparer.Ordinal);
        private readonly LifecyclePolicy _policy;
        private readonly IDomainEventBus? _bus;
        private readonly Action? _requestHealthRefresh;

        private HostLifecycleState _state = HostLifecycleState.NotStarted;
        private LifecyclePhase _phase = LifecyclePhase.LoadSettings;
        private DateTimeOffset _lastTransition = DateTimeOffset.UtcNow;
        private string? _errorSummary;
        private LifecycleShutdownProgress? _shutdownProgress;
        private Task<LifecycleTransitionResult>? _shutdownTask;

        public HostLifecycleService(LifecyclePolicy? policy = null, IDomainEventBus? bus = null,
            Action? requestHealthRefresh = null)
        {
            _policy = policy ?? new LifecyclePolicy();
            _bus = bus;
            _requestHealthRefresh = requestHealthRefresh;
        }

        public HostLifecycleState State { get { lock (_gate) return _state; } }
        public LifecyclePhase Phase { get { lock (_gate) return _phase; } }

        public event Action<LifecycleSnapshot>? Changed;

        public void RegisterParticipant(IHostedLifecycleParticipant participant)
        {
            if (participant is null) return;
            lock (_gate)
            {
                if (_participants.Any(p => p.Descriptor.Id == participant.Descriptor.Id)) return;
                _participants.Add(participant);
            }
        }


        public void ReportPhase(LifecyclePhase phase)
        {
            HostLifecycleState from;
            lock (_gate)
            {
                if (_state is not (HostLifecycleState.NotStarted or HostLifecycleState.Starting)) return;
                from = _state;
                _state = HostLifecycleState.Starting;
                _phase = phase;
                _lastTransition = DateTimeOffset.UtcNow;
            }
            Publish(new HostLifecycleTransitionStarted(from, HostLifecycleState.Starting, phase));
            if (from != HostLifecycleState.Starting)
                Publish(new HostLifecycleStateChanged(from, HostLifecycleState.Starting));
            AfterTransition(requestHealth: false);
        }

        public void MarkRunning()
        {
            HostLifecycleState from;
            HostLifecycleState to;
            lock (_gate)
            {
                if (_state is HostLifecycleState.Stopping or HostLifecycleState.Stopped or HostLifecycleState.Failed) return;
                if (_state is HostLifecycleState.Running or HostLifecycleState.Degraded) return;
                from = _state;
                to = ComputeBlockersLocked().Count > 0 ? HostLifecycleState.Degraded : HostLifecycleState.Running;
                _state = to;
                _phase = LifecyclePhase.Ready;
                _lastTransition = DateTimeOffset.UtcNow;
            }
            Publish(new HostLifecycleStateChanged(from, to));
            Publish(new HostLifecycleTransitionCompleted(to, LifecyclePhase.Ready, 0));
            AfterTransition(requestHealth: true);
        }

        public void MarkFailed(string redactedReason)
        {
            HostLifecycleState from;
            lock (_gate)
            {
                if (_state is HostLifecycleState.Failed or HostLifecycleState.Stopped) return;
                from = _state;
                _state = HostLifecycleState.Failed;
                _errorSummary = redactedReason;
                _lastTransition = DateTimeOffset.UtcNow;
            }
            Publish(new HostLifecycleStateChanged(from, HostLifecycleState.Failed) { Severity = DomainEventSeverity.Error });
            AfterTransition(requestHealth: false);
        }


        public void ApplyHealth(HealthSnapshot snapshot)
        {
            if (snapshot is null) return;
            HostLifecycleState from, to;
            lock (_gate)
            {
                if (_state is not (HostLifecycleState.Running or HostLifecycleState.Degraded)) return;
                from = _state;
                to = snapshot.OverallReadiness == ReadinessStatus.Ready
                     && snapshot.OverallHealth == HealthStatus.Healthy
                     && ComputeBlockersLocked().Count == 0
                    ? HostLifecycleState.Running
                    : HostLifecycleState.Degraded;
                if (to == from) return;
                _state = to;
                _lastTransition = DateTimeOffset.UtcNow;
            }
            Publish(new HostLifecycleStateChanged(from, to)
            { Severity = to == HostLifecycleState.Degraded ? DomainEventSeverity.Warning : DomainEventSeverity.Info });
            AfterTransition(requestHealth: false);
        }


        public Task<LifecycleTransitionResult> BeginShutdownAsync(CancellationToken ct = default)
        {
            lock (_gate)
            {
                if (_shutdownTask is not null) return _shutdownTask;
                _shutdownTask = RunShutdownAsync(ct);
                return _shutdownTask;
            }
        }

        private async Task<LifecycleTransitionResult> RunShutdownAsync(CancellationToken ct)
        {
            HostLifecycleState from;
            lock (_gate)
            {
                from = _state;
                _state = HostLifecycleState.Stopping;
                _phase = LifecyclePhase.ShutdownBackgroundServices;
                _lastTransition = DateTimeOffset.UtcNow;
                _shutdownProgress = new LifecycleShutdownProgress(LifecyclePhase.ShutdownBackgroundServices, 0, 7);
            }
            Publish(new HostLifecycleStateChanged(from, HostLifecycleState.Stopping));
            AfterTransition(requestHealth: false);

            var errors = new List<string>();
            List<IHostedLifecycleParticipant> ordered;
            lock (_gate)
                ordered = _participants
                    .OrderBy(p => p.Descriptor.StopPhase)
                    .ThenBy(p => p.Descriptor.Order)
                    .ToList();

            foreach (var participant in ordered)
            {
                try
                {
                    var task = participant.StopAsync(ct);
                    var done = await Task.WhenAny(task, Task.Delay(_policy.ShutdownPhaseBudget, CancellationToken.None)).ConfigureAwait(false);
                    if (done != task)
                    {
                        errors.Add($"{participant.Descriptor.Id}: stop hook exceeded {_policy.ShutdownPhaseBudget.TotalSeconds:0}s (skipped)");
                        _ = task.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
                    }
                    else await task.ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    errors.Add($"{participant.Descriptor.Id}: {ex.GetType().Name}");
                    Publish(new LifecycleParticipantFailed(participant.Descriptor.Id, participant.Descriptor.IsRequired)
                    { Severity = DomainEventSeverity.Warning });
                }
            }

            var summary = errors.Count == 0 ? null : string.Join("; ", errors);
            lock (_gate) _errorSummary = summary ?? _errorSummary;
            return new LifecycleTransitionResult(errors.Count == 0, HostLifecycleState.Stopping, summary);
        }

        public void ReportShutdownPhase(LifecyclePhase phase)
        {
            var sw = Stopwatch.StartNew();
            lock (_gate)
            {
                if (_state is HostLifecycleState.Stopped) return;
                _state = HostLifecycleState.Stopping;
                _phase = phase;
                _lastTransition = DateTimeOffset.UtcNow;
                var completed = _shutdownProgress?.CompletedPhases + 1 ?? 1;
                _shutdownProgress = new LifecycleShutdownProgress(phase, completed, 7);
            }
            Publish(new ShutdownPhaseStarted(phase));
            AfterTransition(requestHealth: false);
            _ = sw;
        }

        public void CompleteShutdown(string? redactedErrorSummary = null)
        {
            HostLifecycleState from;
            lock (_gate)
            {
                if (_state == HostLifecycleState.Stopped) return;
                from = _state;
                _state = HostLifecycleState.Stopped;
                _phase = LifecyclePhase.CompleteShutdown;
                _lastTransition = DateTimeOffset.UtcNow;
                if (!string.IsNullOrEmpty(redactedErrorSummary)) _errorSummary = redactedErrorSummary;
                _shutdownProgress = new LifecycleShutdownProgress(LifecyclePhase.CompleteShutdown, 7, 7);
            }
            Publish(new ShutdownPhaseCompleted(LifecyclePhase.CompleteShutdown, 0, redactedErrorSummary is null));
            Publish(new HostLifecycleStateChanged(from, HostLifecycleState.Stopped));
            AfterTransition(requestHealth: false);
        }


        public LifecycleSnapshot Snapshot()
        {
            List<LifecycleParticipantState> states = new();
            List<LifecycleDegradedReason> reasons = new();
            List<string> blockers;
            HostLifecycleState host;
            LifecyclePhase phase;
            DateTimeOffset last;
            string? error;
            LifecycleShutdownProgress? progress;

            lock (_gate)
            {
                foreach (var p in _participants)
                {
                    var current = p.GetState();
                    states.Add(new LifecycleParticipantState(p.Descriptor.Id, p.Descriptor.DisplayName, p.Descriptor.IsRequired, current));

                    if (_lastStates.TryGetValue(p.Descriptor.Id, out var previous) && previous != current)
                        PublishLater(new ServiceLifecycleStateChanged(p.Descriptor.Id, previous, current));
                    _lastStates[p.Descriptor.Id] = current;

                    if (current is ServiceLifecycleState.Degraded or ServiceLifecycleState.Failed)
                        reasons.Add(new LifecycleDegradedReason(
                            current == ServiceLifecycleState.Failed ? "service.failed" : "service.degraded",
                            $"{p.Descriptor.DisplayName} is {current}.", p.Descriptor.Id));
                    else if (current == ServiceLifecycleState.Unavailable && p.Descriptor.IsRequired)
                        reasons.Add(new LifecycleDegradedReason("service.unavailable",
                            $"{p.Descriptor.DisplayName} is unavailable.", p.Descriptor.Id));
                }
                blockers = ComputeBlockersLocked();
                host = _state; phase = _phase; last = _lastTransition; error = _errorSummary; progress = _shutdownProgress;
            }
            FlushDeferred();

            var readiness = host switch
            {
                HostLifecycleState.Running => "Ready",
                HostLifecycleState.Degraded => blockers.Count > 0 ? "Not ready (blocked)" : "Partially ready",
                HostLifecycleState.Starting or HostLifecycleState.NotStarted => "Starting",
                HostLifecycleState.Stopping => "Not ready (shutting down)",
                HostLifecycleState.Stopped => "Stopped",
                _ => "Failed",
            };

            return new LifecycleSnapshot(host, phase, states, readiness, reasons, last, blockers, progress, error);
        }

        private List<string> ComputeBlockersLocked()
        {
            var blockers = new List<string>();
            foreach (var p in _participants)
            {
                if (!p.Descriptor.IsRequired) continue;
                var s = p.GetState();
                if (s is ServiceLifecycleState.Failed or ServiceLifecycleState.Unavailable or ServiceLifecycleState.NotInitialized)
                    blockers.Add($"{p.Descriptor.DisplayName} ({s})");
            }
            return blockers;
        }


        private readonly List<DomainEvent> _deferred = new();
        private void PublishLater(DomainEvent evt) { _deferred.Add(evt); }
        private void FlushDeferred()
        {
            DomainEvent[] toSend;
            lock (_gate) { if (_deferred.Count == 0) return; toSend = _deferred.ToArray(); _deferred.Clear(); }
            foreach (var evt in toSend) Publish(evt);
        }

        private void Publish(DomainEvent evt)
        {
            try { _bus?.Publish(evt with { Source = "Lifecycle" }); } catch {                   }
        }

        private void AfterTransition(bool requestHealth)
        {
            try { Changed?.Invoke(Snapshot()); } catch {                                               }
            if (requestHealth && _policy.RefreshHealthOnTransition)
            {
                try { _requestHealthRefresh?.Invoke(); } catch {                               }
            }
        }
    }
}
