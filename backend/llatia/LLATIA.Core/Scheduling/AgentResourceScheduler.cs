
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Events;
using LLATIA.Core.Security;

namespace LLATIA.Core.Scheduling
{
    public sealed class AgentResourceScheduler : IAgentResourceScheduler
    {
        private static readonly TimeSpan EventWindow = TimeSpan.FromMinutes(5);

        private readonly object _gate = new();
        private readonly IDomainEventBus? _bus;
        private readonly Dictionary<AgentResourceClass, int> _active = new();
        private readonly Dictionary<string, AgentResourcePermit> _permits = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Dictionary<AgentResourceClass, int>> _perTaskUsed = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _subagentsPerParent = new(StringComparer.Ordinal);
        private readonly List<QueueEntry> _queue = new();
        private bool _shutdown;

        private long _requests, _granted, _released, _rejected, _deferred, _securityBlocked, _expired, _budgetExceeded;
        private long _windowRequests, _windowGranted, _windowReleased;
        private DateTimeOffset _windowStarted = DateTimeOffset.UtcNow;
        private AgentResourcePressure _pressure = AgentResourcePressure.Normal;

        public AgentResourceScheduler(AgentResourcePolicy? policy = null, IDomainEventBus? bus = null)
        {
            Policy = (policy ?? new AgentResourcePolicy()).Normalized();
            _bus = bus;
        }

        public AgentResourcePolicy Policy { get; }

        public event Action? Changed;


        public AgentResourceAcquireResult TryAcquire(AgentResourceRequest request)
            => AcquireCore(request, allowQueue: false, out _);

        public async Task<AgentResourceAcquireResult> AcquireAsync(AgentResourceRequest request, CancellationToken ct = default)
        {
            var result = AcquireCore(request, allowQueue: true, out var entry);
            if (entry is null) return result;

            var timeout = request.QueueTimeout ?? Policy.DefaultQueueTimeout;
            using var registration = ct.Register(() => CompleteQueued(entry, null, "cancelled"));
            var winner = await Task.WhenAny(entry.Tcs.Task, Task.Delay(timeout, CancellationToken.None)).ConfigureAwait(false);
            if (winner != entry.Tcs.Task)
                CompleteQueued(entry, null, "queue timeout");

            var permit = await entry.Tcs.Task.ConfigureAwait(false);
            if (permit is not null)
                return new AgentResourceAcquireResult(new AgentResourceAdmissionDecision(AgentResourceAdmissionKind.Allow, "granted from queue"), permit);

            Interlocked.Increment(ref _rejected);
            Publish(new AgentResourceRejected(request.Class, entry.FailureReason ?? "queue wait ended")
            { Severity = DomainEventSeverity.Warning });
            return new AgentResourceAcquireResult(
                new AgentResourceAdmissionDecision(AgentResourceAdmissionKind.Reject, entry.FailureReason ?? "queue wait ended"), null);
        }

        private AgentResourceAcquireResult AcquireCore(AgentResourceRequest request, bool allowQueue, out QueueEntry? queued)
        {
            queued = null;
            if (request is null)
                return Decide(AgentResourceAdmissionKind.Reject, "null request");

            Interlocked.Increment(ref _requests);
            Interlocked.Increment(ref _windowRequests);

            switch (request.SecurityDecision)
            {
                case SecurityPolicyDecisionKind.Deny:
                    Interlocked.Increment(ref _securityBlocked);
                    Publish(new AgentResourceRejected(request.Class, "security policy denied") { Severity = DomainEventSeverity.Warning });
                    return Decide(AgentResourceAdmissionKind.Reject, "security policy denied — permits never override policy");
                case SecurityPolicyDecisionKind.RequireApproval:
                case SecurityPolicyDecisionKind.RequireReview:
                    Interlocked.Increment(ref _securityBlocked);
                    return Decide(AgentResourceAdmissionKind.RequireApproval,
                        "approval must be resolved before a permit is issued");
            }

            lock (_gate)
            {
                SweepExpiredLocked();

                if (_shutdown)
                    return Decide(AgentResourceAdmissionKind.Unavailable, "scheduler is shut down");

                if (request.TaskId is { Length: > 0 } taskId && Policy.PerTaskBudget.TryGetValue(request.Class, out var budget))
                {
                    var limit = request.Priority >= AgentResourcePriority.Automation
                        ? Math.Max(1, (int)(budget * Policy.NonInteractiveBudgetFactor))
                        : budget;
                    var used = _perTaskUsed.TryGetValue(taskId, out var map) && map.TryGetValue(request.Class, out var u) ? u : 0;
                    if (used >= limit)
                    {
                        Interlocked.Increment(ref _budgetExceeded);
                        Publish(new AgentResourceBudgetExceeded(request.Class, taskId, limit) { Severity = DomainEventSeverity.Warning });
                        return Decide(AgentResourceAdmissionKind.Reject, $"per-task budget for {request.Class} reached ({limit})");
                    }
                }

                if (request.Class == AgentResourceClass.SubagentInvocation && request.ParentTaskId is { Length: > 0 } parent)
                {
                    var fanOut = _subagentsPerParent.TryGetValue(parent, out var n) ? n : 0;
                    if (fanOut >= Policy.MaxSubagentsPerParent)
                    {
                        Interlocked.Increment(ref _rejected);
                        Publish(new AgentResourceRejected(request.Class, $"fan-out cap {Policy.MaxSubagentsPerParent} reached") { Severity = DomainEventSeverity.Warning });
                        return Decide(AgentResourceAdmissionKind.Reject,
                            $"subagent fan-out cap ({Policy.MaxSubagentsPerParent} per parent) reached");
                    }
                }

                if (request.Priority >= AgentResourcePriority.Background && _pressure >= Policy.DeferBackgroundAt)
                {
                    Interlocked.Increment(ref _deferred);
                    return Decide(AgentResourceAdmissionKind.DeferBackground,
                        $"deferred under {_pressure} pressure — retry when load drops",
                        retryAfter: TimeSpan.FromSeconds(30));
                }

                var cap = Policy.MaxActive.TryGetValue(request.Class, out var c) ? c : 4;
                var active = _active.TryGetValue(request.Class, out var a) ? a : 0;
                if (active < cap)
                {
                    var permit = GrantLocked(request);
                    return new AgentResourceAcquireResult(
                        new AgentResourceAdmissionDecision(AgentResourceAdmissionKind.Allow,
                            cap == int.MaxValue ? "pass-through (delegated to the Inference Scheduler)" : "capacity available"),
                        permit);
                }

                if (!allowQueue)
                    return Decide(AgentResourceAdmissionKind.Queue, $"{request.Class} at capacity ({cap}) — AcquireAsync would queue");

                var classQueued = _queue.Count(q => q.Request.Class == request.Class);
                if (_queue.Count >= Policy.MaxQueueDepth || classQueued >= Policy.MaxQueuePerClass)
                {
                    Interlocked.Increment(ref _rejected);
                    Publish(new AgentResourceRejected(request.Class, "queue full") { Severity = DomainEventSeverity.Warning });
                    return Decide(AgentResourceAdmissionKind.Reject, "agent resource queue is full");
                }

                var entry = new QueueEntry(request);
                var index = _queue.FindIndex(q => q.Request.Priority > request.Priority);
                if (index < 0) _queue.Add(entry); else _queue.Insert(index, entry);
                queued = entry;
                UpdatePressureLocked();
                Publish(new AgentResourceQueued(request.Class, _queue.Count, request.Priority));
                RaiseChanged();
                return new AgentResourceAcquireResult(
                    new AgentResourceAdmissionDecision(AgentResourceAdmissionKind.Queue, "waiting for capacity")
                    { QueuePosition = _queue.IndexOf(entry) + 1 }, null);
            }
        }


        private AgentResourcePermit GrantLocked(AgentResourceRequest request)
        {
            var permit = new AgentResourcePermit(
                Guid.NewGuid().ToString("N")[..12], request.Class, request.TaskId, request.ParentTaskId,
                DateTimeOffset.UtcNow + Policy.PermitTtl, ReleasePermit, RenewPermit);

            _active[request.Class] = (_active.TryGetValue(request.Class, out var a) ? a : 0) + 1;
            _permits[permit.Id] = permit;

            if (request.TaskId is { Length: > 0 } taskId)
            {
                if (!_perTaskUsed.TryGetValue(taskId, out var map)) _perTaskUsed[taskId] = map = new();
                map[request.Class] = (map.TryGetValue(request.Class, out var u) ? u : 0) + 1;
            }
            if (request.Class == AgentResourceClass.SubagentInvocation && request.ParentTaskId is { Length: > 0 } parent)
                _subagentsPerParent[parent] = (_subagentsPerParent.TryGetValue(parent, out var n) ? n : 0) + 1;

            Interlocked.Increment(ref _granted);
            Interlocked.Increment(ref _windowGranted);
            MaybePublishWindow();
            UpdatePressureLocked();
            RaiseChanged();
            return permit;
        }

        private void ReleasePermit(AgentResourcePermit permit)
        {
            lock (_gate)
            {
                if (!_permits.Remove(permit.Id)) return;
                DecrementLocked(permit);
                Interlocked.Increment(ref _released);
                Interlocked.Increment(ref _windowReleased);
                DispatchQueueLocked();
                UpdatePressureLocked();
            }
            MaybePublishWindow();
            RaiseChanged();
        }

        private DateTimeOffset RenewPermit(AgentResourcePermit permit)
        {
            lock (_gate)
            {
                if (_permits.ContainsKey(permit.Id))
                    permit.ExpiresUtc = DateTimeOffset.UtcNow + Policy.PermitTtl;
                return permit.ExpiresUtc;
            }
        }

        private void DecrementLocked(AgentResourcePermit permit)
        {
            if (_active.TryGetValue(permit.Class, out var a)) _active[permit.Class] = Math.Max(0, a - 1);
            if (permit.Class == AgentResourceClass.SubagentInvocation && permit.ParentTaskId is { Length: > 0 } parent
                && _subagentsPerParent.TryGetValue(parent, out var n))
            {
                if (n <= 1) _subagentsPerParent.Remove(parent);
                else _subagentsPerParent[parent] = n - 1;
            }
        }

        private void SweepExpiredLocked()
        {
            if (_permits.Count == 0) return;
            var now = DateTimeOffset.UtcNow;
            List<AgentResourcePermit>? expired = null;
            foreach (var permit in _permits.Values)
                if (permit.ExpiresUtc <= now) (expired ??= new()).Add(permit);
            if (expired is null) return;

            foreach (var permit in expired)
            {
                _permits.Remove(permit.Id);
                DecrementLocked(permit);
                Interlocked.Increment(ref _expired);
                Publish(new AgentResourcePermitExpired(permit.Class, Interlocked.Read(ref _expired))
                { Severity = DomainEventSeverity.Warning });
            }
            DispatchQueueLocked();
        }

        private void DispatchQueueLocked()
        {
            for (var i = 0; i < _queue.Count;)
            {
                var entry = _queue[i];
                var cap = Policy.MaxActive.TryGetValue(entry.Request.Class, out var c) ? c : 4;
                var active = _active.TryGetValue(entry.Request.Class, out var a) ? a : 0;
                if (active >= cap) { i++; continue; }

                _queue.RemoveAt(i);
                var permit = GrantLocked(entry.Request);
                if (!entry.Tcs.TrySetResult(permit))
                    permit.Release();
            }
        }

        private void CompleteQueued(QueueEntry entry, AgentResourcePermit? permit, string reason)
        {
            lock (_gate) _queue.Remove(entry);
            entry.FailureReason = reason;
            entry.Tcs.TrySetResult(permit);
        }


        public AgentResourceBudget GetTaskBudget(string taskId)
        {
            lock (_gate)
            {
                var used = _perTaskUsed.TryGetValue(taskId ?? "", out var map)
                    ? new Dictionary<AgentResourceClass, int>(map)
                    : new Dictionary<AgentResourceClass, int>();
                return new AgentResourceBudget(taskId ?? "", used, Policy.PerTaskBudget);
            }
        }

        public AgentResourceUsageSnapshot GetSnapshot()
        {
            lock (_gate)
            {
                SweepExpiredLocked();
                var queuedByClass = _queue.GroupBy(q => q.Request.Class).ToDictionary(g => g.Key, g => g.Count());
                return new AgentResourceUsageSnapshot(
                    new Dictionary<AgentResourceClass, int>(_active),
                    queuedByClass,
                    _active.Values.Sum(),
                    _queue.Count,
                    _pressure,
                    Interlocked.Read(ref _granted),
                    Interlocked.Read(ref _rejected),
                    Interlocked.Read(ref _deferred),
                    Interlocked.Read(ref _securityBlocked),
                    Interlocked.Read(ref _expired),
                    Interlocked.Read(ref _budgetExceeded));
            }
        }

        public IReadOnlyList<AgentResourceQueueStats> GetQueueStats()
        {
            lock (_gate)
            {
                var now = DateTimeOffset.UtcNow;
                return _queue.GroupBy(q => q.Request.Class)
                    .Select(g => new AgentResourceQueueStats(g.Key, g.Count(),
                        (long)g.Max(q => (now - q.EnqueuedUtc).TotalMilliseconds)))
                    .ToArray();
            }
        }

        public void Shutdown()
        {
            List<QueueEntry> waiters;
            List<AgentResourcePermit> permits;
            lock (_gate)
            {
                if (_shutdown) return;
                _shutdown = true;
                waiters = _queue.ToList();
                _queue.Clear();
                permits = _permits.Values.ToList();
                _permits.Clear();
                _active.Clear();
            }
            foreach (var waiter in waiters)
            {
                waiter.FailureReason = "scheduler shut down";
                waiter.Tcs.TrySetResult(null);
            }
            foreach (var permit in permits) permit.Release();
            RaiseChanged();
        }


        private void UpdatePressureLocked()
        {
            double worst = 0;
            foreach (var (cls, cap) in Policy.MaxActive)
            {
                if (cap <= 0 || cap == int.MaxValue) continue;
                var active = _active.TryGetValue(cls, out var a) ? a : 0;
                worst = Math.Max(worst, active / (double)cap);
            }
            var next = worst >= Policy.HighPressureAt || _queue.Count > Policy.MaxQueueDepth / 2
                ? AgentResourcePressure.High
                : worst >= Policy.ElevatedPressureAt || _queue.Count > 0
                    ? AgentResourcePressure.Elevated
                    : AgentResourcePressure.Normal;
            if (next == _pressure) return;
            var previous = _pressure;
            _pressure = next;
            Publish(new AgentResourcePressureChanged(previous, next)
            { Severity = next == AgentResourcePressure.High ? DomainEventSeverity.Warning : DomainEventSeverity.Info });
        }

        private AgentResourceAcquireResult Decide(AgentResourceAdmissionKind kind, string reason, TimeSpan? retryAfter = null)
            => new(new AgentResourceAdmissionDecision(kind, reason) { RetryAfter = retryAfter }, null);

        private void MaybePublishWindow()
        {
            var now = DateTimeOffset.UtcNow;
            if (now - _windowStarted < EventWindow) return;
            _windowStarted = now;
            var requests = Interlocked.Exchange(ref _windowRequests, 0);
            var granted = Interlocked.Exchange(ref _windowGranted, 0);
            var released = Interlocked.Exchange(ref _windowReleased, 0);
            if (requests > 0) Publish(new AgentResourceRequested(requests, Interlocked.Read(ref _requests)));
            if (granted > 0) Publish(new AgentResourcePermitGranted(granted, Interlocked.Read(ref _granted)));
            if (released > 0) Publish(new AgentResourceReleased(released, Interlocked.Read(ref _released)));
        }

        private void Publish(DomainEvent evt)
        {
            try { _bus?.Publish(evt with { Source = "AgentResources" }); } catch {                   }
        }

        private void RaiseChanged()
        {
            try { Changed?.Invoke(); } catch {                                                }
        }

        private sealed class QueueEntry
        {
            public QueueEntry(AgentResourceRequest request) => Request = request;
            public AgentResourceRequest Request { get; }
            public DateTimeOffset EnqueuedUtc { get; } = DateTimeOffset.UtcNow;
            public TaskCompletionSource<AgentResourcePermit?> Tcs { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
            public string? FailureReason { get; set; }
        }
    }
}
