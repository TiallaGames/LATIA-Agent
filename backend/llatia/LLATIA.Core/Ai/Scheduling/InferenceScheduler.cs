
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Agents;
using LLATIA.Core.Ai.Routing;
using LLATIA.Core.Events;

namespace LLATIA.Core.Ai.Scheduling;

public sealed class InferenceScheduler : IInferenceScheduler
{
    private const int MaxHistory = 100;

    private sealed class Ticket
    {
        public required InferenceRequestId Id { get; init; }
        public required InferenceRequest Request { get; init; }
        public long Seq { get; init; }
        public TaskCompletionSource Start { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public required CancellationTokenSource Linked { get; init; }
        public required CancellationTokenSource TimeoutCts { get; init; }
        public CancellationToken CallerToken { get; init; }
        public InferenceCancellationReason ExplicitReason;
        public DateTimeOffset EnqueuedUtc { get; } = DateTimeOffset.UtcNow;
        public DateTimeOffset? StartedUtc;
        public bool Finished;
    }

    private readonly InferenceSchedulerPolicyStore _policies;
    private readonly IDomainEventBus? _bus;
    private readonly IAgentTaskService? _tasks;
    private readonly IModelRouter? _router;

    private readonly object _gate = new();
    private readonly List<Ticket> _pending = new();
    private readonly Dictionary<string, Ticket> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<InferenceLane, int> _active = new()
    {
        [InferenceLane.LocalGeneration] = 0, [InferenceLane.LocalFreshContext] = 0,
        [InferenceLane.Cloud] = 0, [InferenceLane.Embedding] = 0,
    };
    private readonly Dictionary<string, InferenceWorkItem> _items = new(StringComparer.Ordinal);
    private readonly List<string> _order = new();
    private readonly CancellationTokenSource _shutdownCts = new();

    private long _seq;
    private long _completed, _rejected, _cancelled, _failed, _startedCount, _totalWaitMs;
    private volatile bool _shutdown;
    private volatile bool _degraded;

    public event Action? Changed;

    public InferenceScheduler(InferenceSchedulerPolicyStore policies,
        IDomainEventBus? bus = null, IAgentTaskService? tasks = null, IModelRouter? router = null)
    {
        _policies = policies ?? throw new ArgumentNullException(nameof(policies));
        _bus = bus;
        _tasks = tasks;
        _router = router;
    }

    public InferenceQueuePolicy Policy => _policies.Get();
    public void SetPolicy(InferenceQueuePolicy policy) { _policies.Set(policy); Pump(); RaiseChanged(); }

    public InferenceStreamHandle EnqueueStream(InferenceRequest request,
        Func<CancellationToken, IAsyncEnumerable<string>> executor, CancellationToken callerToken = default)
    {
        request ??= new InferenceRequest();
        var id = InferenceRequestId.New();

        if (!Policy.Enabled || _degraded)
            return new InferenceStreamHandle(id,
                InferenceSchedulingDecision.Accept(id, 0, "pass-through (scheduler disabled)"),
                executor(callerToken));

        var admission = Admit(request, id);
        if (!admission.Accepted)
            return new InferenceStreamHandle(id, admission, RejectedStream(admission.Reason));

        var ticket = CreateTicket(id, request, callerToken);
        return new InferenceStreamHandle(id, admission, RunStream(ticket, executor),
            cancel: () => TryCancel(id));
    }

    private static async IAsyncEnumerable<string> RejectedStream(string reason)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        throw new InvalidOperationException($"Inference request rejected: {reason}");
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
    }

    private async IAsyncEnumerable<string> RunStream(Ticket ticket,
        Func<CancellationToken, IAsyncEnumerable<string>> executor,
        [EnumeratorCancellation] CancellationToken enumeratorToken = default)
    {
        var cancelReason = InferenceCancellationReason.None;
        try { await ticket.Start.Task.WaitAsync(ticket.Linked.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { cancelReason = Classify(ticket); }
        if (enumeratorToken.IsCancellationRequested && cancelReason == InferenceCancellationReason.None)
            cancelReason = InferenceCancellationReason.CallerCancelled;
        if (cancelReason != InferenceCancellationReason.None)
        {
            FinishCancelledBeforeStart(ticket, cancelReason);
            throw new OperationCanceledException($"Inference [{ticket.Id}] cancelled in queue ({cancelReason}).");
        }

        var sw = Stopwatch.StartNew();
        Exception? error = null;
        IAsyncEnumerator<string>? source = null;
        try
        {
            try { source = executor(ticket.Linked.Token).GetAsyncEnumerator(ticket.Linked.Token); }
            catch (Exception ex) { error = ex; }

            if (source is not null)
            {
                while (true)
                {
                    var moved = false;
                    string? token = null;
                    try
                    {
                        moved = await source.MoveNextAsync().ConfigureAwait(false);
                        if (moved) token = source.Current;
                    }
                    catch (Exception ex) { error = ex; }

                    if (error is not null || !moved) break;
                    yield return token!;
                }
            }
        }
        finally
        {
            if (source is not null) { try { await source.DisposeAsync().ConfigureAwait(false); } catch { } }
            FinishRun(ticket, sw.ElapsedMilliseconds, error);
        }

        if (error is not null) ExceptionDispatchInfo.Capture(error).Throw();
    }

    public async Task<T> EnqueueAsync<T>(InferenceRequest request,
        Func<CancellationToken, Task<T>> work, CancellationToken callerToken = default)
    {
        request ??= new InferenceRequest();
        var id = InferenceRequestId.New();

        if (!Policy.Enabled || _degraded)
            return await work(callerToken).ConfigureAwait(false);

        var admission = Admit(request, id);
        if (!admission.Accepted)
            throw new InvalidOperationException($"Inference request rejected: {admission.Reason}");

        var ticket = CreateTicket(id, request, callerToken);

        try { await ticket.Start.Task.WaitAsync(ticket.Linked.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            var reason = Classify(ticket);
            FinishCancelledBeforeStart(ticket, reason);
            throw new OperationCanceledException($"Inference [{ticket.Id}] cancelled in queue ({reason}).");
        }

        var sw = Stopwatch.StartNew();
        try
        {
            var result = await work(ticket.Linked.Token).ConfigureAwait(false);
            FinishRun(ticket, sw.ElapsedMilliseconds, null);
            return result;
        }
        catch (Exception ex)
        {
            FinishRun(ticket, sw.ElapsedMilliseconds, ex);
            throw;
        }
    }

    public async Task<InferenceResult> EnqueueCompleteAsync(InferenceRequest request,
        Func<CancellationToken, Task<string>> work, CancellationToken callerToken = default)
    {
        var id = InferenceRequestId.New();
        var enqueuedUtc = DateTimeOffset.UtcNow;
        try
        {
            var sw = Stopwatch.StartNew();
            var text = await EnqueueAsync(request, work, callerToken).ConfigureAwait(false);
            return new InferenceResult { Id = id, Success = true, Text = text, DurationMs = sw.ElapsedMilliseconds };
        }
        catch (OperationCanceledException)
        {
            return new InferenceResult
            {
                Id = id, Success = false, Error = "cancelled",
                CancellationReason = InferenceCancellationReason.CallerCancelled,
                QueueWaitMs = (long)(DateTimeOffset.UtcNow - enqueuedUtc).TotalMilliseconds,
            };
        }
        catch (Exception ex)
        {
            return new InferenceResult { Id = id, Success = false, Error = Clip(ex.Message, 160) };
        }
    }

    public bool TryCancel(InferenceRequestId id, InferenceCancellationReason reason = InferenceCancellationReason.CallerCancelled)
    {
        Ticket? ticket;
        lock (_gate) _byId.TryGetValue(id.Value, out ticket);
        if (ticket is null || ticket.Finished) return false;
        ticket.ExplicitReason = reason;
        try { ticket.Linked.Cancel(); } catch { }
        return true;
    }

    public int GetQueuePosition(InferenceRequestId id)
    {
        lock (_gate)
        {
            if (!_byId.TryGetValue(id.Value, out var t) || t.Finished) return -1;
            if (t.StartedUtc is not null) return 0;
            var ordered = _pending.OrderBy(p => (int)p.Request.Priority).ThenBy(p => p.Seq).ToList();
            var idx = ordered.FindIndex(p => p.Id.Value == id.Value);
            return idx < 0 ? -1 : idx + 1;
        }
    }

    public IReadOnlyList<InferenceWorkItem> Snapshot(int max = 50)
    {
        lock (_gate)
        {
            var take = Math.Clamp(max, 1, MaxHistory);
            return _order.AsEnumerable().Reverse().Take(take)
                .Select(i => _items[i]).ToArray();
        }
    }

    public InferenceSchedulerStats Stats
    {
        get
        {
            lock (_gate)
            {
                var byKind = _pending.GroupBy(p => p.Request.Kind.ToString())
                    .ToDictionary(g => g.Key, g => g.Count());
                var started = Interlocked.Read(ref _startedCount);
                return new InferenceSchedulerStats
                {
                    QueueDepthTotal = _pending.Count,
                    QueueDepthByKind = byKind,
                    ActiveTotal = _active.Values.Sum(),
                    ActiveLocalGeneration = _active[InferenceLane.LocalGeneration],
                    ActiveFreshContexts = _active[InferenceLane.LocalFreshContext],
                    ActiveCloud = _active[InferenceLane.Cloud],
                    ActiveEmbedding = _active[InferenceLane.Embedding],
                    AverageWaitMs = started == 0 ? 0 : (double)Interlocked.Read(ref _totalWaitMs) / started,
                    CompletedCount = Interlocked.Read(ref _completed),
                    RejectedCount = Interlocked.Read(ref _rejected),
                    CancelledCount = Interlocked.Read(ref _cancelled),
                    FailedCount = Interlocked.Read(ref _failed),
                };
            }
        }
    }

    public async Task ShutdownAsync()
    {
        _shutdown = true;
        List<Ticket> queued;
        lock (_gate) queued = _pending.ToList();
        foreach (var t in queued) { t.ExplicitReason = InferenceCancellationReason.Shutdown; try { t.Linked.Cancel(); } catch { } }

        for (var i = 0; i < 50; i++)
        {
            int active; lock (_gate) active = _active.Values.Sum();
            if (active == 0) break;
            await Task.Delay(100).ConfigureAwait(false);
        }
        try { _shutdownCts.Cancel(); } catch { }
    }

    private InferenceSchedulingDecision Admit(InferenceRequest request, InferenceRequestId id)
    {
        if (_shutdown) return RejectNow(request, id, "scheduler is shutting down");

        if (request.Lane == InferenceLane.Cloud && _router is not null)
        {
            try
            {
                var decision = _router.Decide(ModelRouteRequest.For(MapRouteKind(request.Kind), request.CorrelationId, request.TaskId));
                if (!decision.IsSatisfied)
                    return RejectNow(request, id, $"route unavailable: {Clip(decision.Reason, 120)}");
            }
            catch {                                                  }
        }

        int position;
        lock (_gate)
        {
            var policy = Policy;
            if (_pending.Count >= policy.MaxQueuedTotal)
                return RejectNow(request, id, $"queue full ({policy.MaxQueuedTotal})");
            var clientKey = request.Kind + "|" + request.ClientId;
            var perClient = _pending.Count(p => (p.Request.Kind + "|" + p.Request.ClientId) == clientKey);
            if (perClient >= policy.MaxQueuedPerClient)
                return RejectNow(request, id, $"client queue full ({policy.MaxQueuedPerClient} for {request.Kind})");
            position = _pending.Count(p => (int)p.Request.Priority <= (int)request.Priority) + 1;
        }
        return InferenceSchedulingDecision.Accept(id, position);
    }

    private InferenceSchedulingDecision RejectNow(InferenceRequest request, InferenceRequestId id, string reason)
    {
        Interlocked.Increment(ref _rejected);
        RecordItem(new InferenceWorkItem
        {
            Id = id, Kind = request.Kind, Priority = request.Priority, Lane = request.Lane,
            Label = Clip(request.Label, 80), State = InferenceWorkState.Rejected,
            CancellationReason = InferenceCancellationReason.QueueRejected,
            FinishedUtc = DateTimeOffset.UtcNow, Error = reason,
        });
        Publish(new InferenceQueueRejectedEvent(id.Value, request.Kind.ToString(), reason)
        { Severity = DomainEventSeverity.Warning }, request.CorrelationId);
        RaiseChanged();
        return InferenceSchedulingDecision.Reject(id, reason);
    }

    private Ticket CreateTicket(InferenceRequestId id, InferenceRequest request, CancellationToken callerToken)
    {
        var policy = Policy;
        var timeoutSeconds = request.TimeoutSeconds ?? policy.DefaultTimeoutSeconds;
        var timeoutCts = new CancellationTokenSource();
        if (timeoutSeconds > 0) timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, 3600)));
        var linked = CancellationTokenSource.CreateLinkedTokenSource(callerToken, timeoutCts.Token, _shutdownCts.Token);

        var ticket = new Ticket
        {
            Id = id, Request = request, Seq = Interlocked.Increment(ref _seq),
            Linked = linked, TimeoutCts = timeoutCts, CallerToken = callerToken,
        };

        int position;
        lock (_gate)
        {
            _pending.Add(ticket);
            _byId[id.Value] = ticket;
            position = _pending.Count(p => (int)p.Request.Priority <= (int)request.Priority);
            RecordItemLocked(new InferenceWorkItem
            {
                Id = id, Kind = request.Kind, Priority = request.Priority, Lane = request.Lane,
                Label = Clip(request.Label, 80), State = InferenceWorkState.Queued, EnqueuedUtc = ticket.EnqueuedUtc,
            });
        }
        Publish(new InferenceQueuedEvent(id.Value, request.Kind.ToString(), request.Lane.ToString(), position), request.CorrelationId);
        RaiseChanged();
        Pump();
        return ticket;
    }

    private void Pump()
    {
        try
        {
            var toStart = new List<Ticket>();
            lock (_gate)
            {
                var policy = Policy;
                foreach (var lane in _active.Keys.ToList())
                {
                    var cap = LaneCapacity(policy, lane);
                    while (_active[lane] < cap)
                    {
                        var next = _pending
                            .Where(p => p.Request.Lane == lane)
                            .OrderBy(p => (int)p.Request.Priority).ThenBy(p => p.Seq)
                            .FirstOrDefault();
                        if (next is null) break;
                        _pending.Remove(next);
                        _active[lane]++;
                        next.StartedUtc = DateTimeOffset.UtcNow;
                        MutateItemLocked(next.Id, i => i with
                        {
                            State = InferenceWorkState.Running,
                            StartedUtc = next.StartedUtc,
                            QueueWaitMs = (long)(next.StartedUtc.Value - i.EnqueuedUtc).TotalMilliseconds,
                        });
                        toStart.Add(next);
                    }
                }
            }
            foreach (var t in toStart)
            {
                var wait = (long)((t.StartedUtc ?? DateTimeOffset.UtcNow) - t.EnqueuedUtc).TotalMilliseconds;
                Interlocked.Increment(ref _startedCount);
                Interlocked.Add(ref _totalWaitMs, wait);
                Publish(new InferenceWorkStartedEvent(t.Id.Value, t.Request.Kind.ToString(), t.Request.Lane.ToString(), wait), t.Request.CorrelationId);
                ReportTask(t, $"inference [{t.Id}] started after {wait} ms in queue");
                t.Start.TrySetResult();
            }
            if (toStart.Count > 0) RaiseChanged();
        }
        catch (Exception ex)
        {
            _degraded = true;
            Publish(new InferenceSchedulerDegradedEvent(Clip(ex.Message, 120)) { Severity = DomainEventSeverity.Warning }, null);
            List<Ticket> all;
            lock (_gate) { all = _pending.ToList(); _pending.Clear(); }
            foreach (var t in all) t.Start.TrySetResult();
        }
    }

    private static int LaneCapacity(InferenceQueuePolicy p, InferenceLane lane) => lane switch
    {
        InferenceLane.LocalGeneration => p.MaxActiveLocalGeneration,
        InferenceLane.LocalFreshContext => p.MaxActiveFreshContexts,
        InferenceLane.Cloud => p.MaxActiveCloud,
        _ => p.MaxActiveEmbedding,
    };

    private InferenceCancellationReason Classify(Ticket t)
    {
        if (t.ExplicitReason != InferenceCancellationReason.None) return t.ExplicitReason;
        if (t.CallerToken.IsCancellationRequested) return InferenceCancellationReason.CallerCancelled;
        if (t.TimeoutCts.IsCancellationRequested) return InferenceCancellationReason.Timeout;
        if (_shutdown || _shutdownCts.IsCancellationRequested) return InferenceCancellationReason.Shutdown;
        return InferenceCancellationReason.CallerCancelled;
    }

    private void FinishCancelledBeforeStart(Ticket ticket, InferenceCancellationReason reason)
    {
        lock (_gate)
        {
            if (ticket.Finished) return;
            ticket.Finished = true;
            _pending.Remove(ticket);
            _byId.Remove(ticket.Id.Value);
            if (ticket.StartedUtc is not null) _active[ticket.Request.Lane] = Math.Max(0, _active[ticket.Request.Lane] - 1);
            MutateItemLocked(ticket.Id, i => i with
            {
                State = reason == InferenceCancellationReason.Timeout ? InferenceWorkState.TimedOut : InferenceWorkState.Cancelled,
                CancellationReason = reason, FinishedUtc = DateTimeOffset.UtcNow,
            });
        }
        Interlocked.Increment(ref _cancelled);
        Publish(new InferenceCancelledEvent(ticket.Id.Value, ticket.Request.Kind.ToString(), reason.ToString()), ticket.Request.CorrelationId);
        DisposeTicket(ticket);
        RaiseChanged();
        Pump();
    }

    private void FinishRun(Ticket ticket, long durationMs, Exception? error)
    {
        InferenceCancellationReason reason = InferenceCancellationReason.None;
        if (error is OperationCanceledException) reason = Classify(ticket);

        lock (_gate)
        {
            if (ticket.Finished) return;
            ticket.Finished = true;
            _byId.Remove(ticket.Id.Value);
            _active[ticket.Request.Lane] = Math.Max(0, _active[ticket.Request.Lane] - 1);
            MutateItemLocked(ticket.Id, i => i with
            {
                State = error is null ? InferenceWorkState.Completed
                      : reason == InferenceCancellationReason.Timeout ? InferenceWorkState.TimedOut
                      : reason != InferenceCancellationReason.None ? InferenceWorkState.Cancelled
                      : InferenceWorkState.Failed,
                CancellationReason = reason,
                FinishedUtc = DateTimeOffset.UtcNow,
                DurationMs = durationMs,
                Error = error is null || reason != InferenceCancellationReason.None ? null : Clip(error.Message, 160),
            });
        }

        if (error is null)
        {
            Interlocked.Increment(ref _completed);
            Publish(new InferenceWorkCompletedEvent(ticket.Id.Value, ticket.Request.Kind.ToString(), durationMs), ticket.Request.CorrelationId);
        }
        else if (reason != InferenceCancellationReason.None)
        {
            Interlocked.Increment(ref _cancelled);
            Publish(new InferenceCancelledEvent(ticket.Id.Value, ticket.Request.Kind.ToString(), reason.ToString()), ticket.Request.CorrelationId);
        }
        else
        {
            Interlocked.Increment(ref _failed);
            Publish(new InferenceFailedEvent(ticket.Id.Value, ticket.Request.Kind.ToString(), Clip(error.Message, 120))
            { Severity = DomainEventSeverity.Warning }, ticket.Request.CorrelationId);
        }
        DisposeTicket(ticket);
        RaiseChanged();
        Pump();
    }

    private static void DisposeTicket(Ticket t)
    {
        try { t.Linked.Dispose(); } catch { }
        try { t.TimeoutCts.Dispose(); } catch { }
    }

    private static ModelRouteKind MapRouteKind(InferenceClientKind kind) => kind switch
    {
        InferenceClientKind.Chat => ModelRouteKind.Chat,
        InferenceClientKind.LocalApi => ModelRouteKind.LocalApi,
        InferenceClientKind.Agentic or InferenceClientKind.Subagent or InferenceClientKind.Research => ModelRouteKind.AgentPlanning,
        InferenceClientKind.MemoryExtraction => ModelRouteKind.MemoryExtraction,
        InferenceClientKind.Summarization or InferenceClientKind.BackgroundMaintenance => ModelRouteKind.Summarization,
        _ => ModelRouteKind.Chat,
    };

    private void ReportTask(Ticket t, string message)
    {
        try
        {
            if (_tasks is not null && t.Request.TaskId is { } tid && Guid.TryParse(tid, out var g))
                _tasks.ReportProgress(new AgentTaskId(g), message);
        }
        catch { }
    }

    private void RecordItem(InferenceWorkItem item) { lock (_gate) RecordItemLocked(item); }

    private void RecordItemLocked(InferenceWorkItem item)
    {
        _items[item.Id.Value] = item;
        _order.Add(item.Id.Value);
        while (_order.Count > MaxHistory)
        {
            var drop = _order[0];
            _order.RemoveAt(0);
            _items.Remove(drop);
        }
    }

    private void MutateItemLocked(InferenceRequestId id, Func<InferenceWorkItem, InferenceWorkItem> mutate)
    {
        if (_items.TryGetValue(id.Value, out var item)) _items[id.Value] = mutate(item);
    }

    private void Publish(DomainEvent evt, string? correlationId)
    {
        try { _bus?.Publish(evt with { Source = "InferenceScheduler", CorrelationId = correlationId }); } catch { }
    }

    private void RaiseChanged() { try { Changed?.Invoke(); } catch { } }

    private static string Clip(string? s, int max) => string.IsNullOrEmpty(s) ? "" : (s!.Length <= max ? s : s[..max] + "…");
}
