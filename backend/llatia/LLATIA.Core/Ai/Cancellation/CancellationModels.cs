using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using LLATIA.Core.Events;

namespace LLATIA.Core.Ai.Cancellation
{

    public enum CancellationOrigin
    {
        UserStop = 0, ApiClientDisconnected = 1, RequestTimeout = 2, SchedulerRejected = 3,
        QueueTimeout = 4, TaskCancelled = 5, AppShutdown = 6, ProviderTimeout = 7, PermissionDenied = 8,
        Unknown = 9,
    }

    public sealed record CancellationReason(CancellationOrigin Origin, string Label, DateTimeOffset AtUtc)
    {
        public static CancellationReason Of(CancellationOrigin origin, string label) =>
            new(origin, label, DateTimeOffset.UtcNow);
    }

    public sealed record CancellationPropagationResult(
        CancellationOrigin Origin,
        string Label,
        bool CleanupCompleted,
        bool Delayed,
        double DurationMs);

    public interface IInferenceCancellationTracker
    {
        void RecordRequested(CancellationOrigin origin, string label);
        void RecordPropagated(string label);
        void RecordCompleted(string label, bool cleanupOk, bool delayed = false);

        long RequestedCount { get; }
        long CompletedCount { get; }
        long DelayedCount { get; }
        IReadOnlyList<string> Recent { get; }
        event Action? Changed;
    }

    public sealed class InferenceCancellationTracker : IInferenceCancellationTracker
    {
        private readonly object _gate = new();
        private readonly List<string> _recent = new();
        private readonly IDomainEventBus? _bus;
        private long _requested, _completed, _delayed;

        public InferenceCancellationTracker(IDomainEventBus? bus = null) => _bus = bus;

        public event Action? Changed;

        public long RequestedCount { get { lock (_gate) return _requested; } }
        public long CompletedCount { get { lock (_gate) return _completed; } }
        public long DelayedCount { get { lock (_gate) return _delayed; } }

        public IReadOnlyList<string> Recent { get { lock (_gate) return _recent.ToList(); } }

        public void RecordRequested(CancellationOrigin origin, string label)
        {
            lock (_gate) { _requested++; Push($"{origin}: {label} — requested"); }
            Publish(new InferenceCancellationRequested(origin, label));
            Notify();
        }

        public void RecordPropagated(string label)
        {
            Publish(new InferenceCancellationPropagated(label));
        }

        public void RecordCompleted(string label, bool cleanupOk, bool delayed = false)
        {
            lock (_gate)
            {
                _completed++;
                if (delayed) _delayed++;
                Push($"{label} — {(cleanupOk ? "cleaned up" : "cleanup INCOMPLETE")}{(delayed ? " (delayed)" : "")}");
            }
            Publish(new InferenceCleanupCompleted(label, cleanupOk, delayed));
            if (!cleanupOk) Publish(new InferenceCancelled(label) { Severity = DomainEventSeverity.Warning });
            Notify();
        }

        private void Push(string line)
        {
            _recent.Insert(0, $"{DateTimeOffset.Now:HH:mm:ss} {line}");
            if (_recent.Count > 20) _recent.RemoveAt(_recent.Count - 1);
        }

        private void Publish(DomainEvent evt)
        {
            try { _bus?.Publish(evt with { Source = "Cancellation" }); } catch {                   }
        }

        private void Notify()
        {
            try { Changed?.Invoke(); } catch { }
        }
    }

    public sealed class InferenceCancellationScope : IDisposable
    {
        private readonly IInferenceCancellationTracker? _tracker;
        private readonly string _label;
        private readonly System.Diagnostics.Stopwatch _sw = System.Diagnostics.Stopwatch.StartNew();
        private int _classified;
        private CancellationOrigin _origin = CancellationOrigin.Unknown;
        private bool _cancelled;

        public InferenceCancellationScope(IInferenceCancellationTracker? tracker, string label)
        { _tracker = tracker; _label = label; }

        public void MarkCancelled(CancellationOrigin origin)
        {
            if (Interlocked.Exchange(ref _classified, 1) != 0) return;
            _origin = origin;
            _cancelled = true;
            _tracker?.RecordRequested(origin, _label);
            _tracker?.RecordPropagated(_label);
        }

        public CancellationPropagationResult Dispose(bool cleanupOk, bool delayed)
        {
            if (_cancelled) _tracker?.RecordCompleted(_label, cleanupOk, delayed);
            return new CancellationPropagationResult(_origin, _label, cleanupOk, delayed, _sw.Elapsed.TotalMilliseconds);
        }

        public void Dispose() => Dispose(cleanupOk: true, delayed: false);
    }


    public sealed record InferenceCancellationRequested(CancellationOrigin Origin, string Label) : DomainEvent
    {
        public override string EventName => "cancel.requested";
        public override string Summary => $"Cancellation requested ({Origin}): {Label}";
    }

    public sealed record InferenceCancellationPropagated(string Label) : DomainEvent
    {
        public override string EventName => "cancel.propagated";
        public override string Summary => $"Cancellation propagated: {Label}";
    }

    public sealed record InferenceCancelled(string Label) : DomainEvent
    {
        public override string EventName => "cancel.cancelled";
        public override string Summary => $"Inference cancelled: {Label}";
    }

    public sealed record ApiRequestClientDisconnected(string Endpoint) : DomainEvent
    {
        public override string EventName => "cancel.api.disconnected";
        public override string Summary => $"API client disconnected ({Endpoint})";
    }

    public sealed record InferenceCleanupCompleted(string Label, bool CleanupOk, bool Delayed) : DomainEvent
    {
        public override string EventName => "cancel.cleanup.completed";
        public override string Summary => $"Cancellation cleanup {(CleanupOk ? "completed" : "INCOMPLETE")} ({Label}){(Delayed ? " — delayed" : "")}";
    }
}
