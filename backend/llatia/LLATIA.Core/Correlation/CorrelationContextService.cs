
using System;
using System.Threading;
using LLATIA.Core.Events;

namespace LLATIA.Core.Correlation
{
    public sealed class CorrelationContextService : ICorrelationContextAccessor, ICorrelationContextFactory
    {
        private static readonly TimeSpan MissEventWindow = TimeSpan.FromMinutes(1);

        private readonly AsyncLocal<CorrelationContext?> _current = new();
        private IDomainEventBus? _bus;

        private long _roots, _children, _externalAccepted, _externalRejected, _misses, _links;
        private long _lastMissEventTicks;

        public CorrelationContextService(CorrelationPropagationPolicy? policy = null, IDomainEventBus? bus = null)
        {
            Policy = policy ?? new CorrelationPropagationPolicy();
            _bus = bus;
        }

        public void AttachBus(IDomainEventBus? bus) => _bus ??= bus;

        public CorrelationPropagationPolicy Policy { get; }

        public CorrelationContext? Current => _current.Value;


        public ICorrelationScope BeginRoot(CorrelationSource source, string? taskId = null, string? requestId = null)
        {
            var context = new CorrelationContext
            {
                Root = CorrelationId.New(),
                Operation = OperationId.New(),
                Source = source,
                TaskId = taskId,
                RequestId = requestId,
            };
            Interlocked.Increment(ref _roots);
            Publish(new CorrelationRootCreated(context.Root.Value, source));
            return Activate(context);
        }

        public ICorrelationScope BeginChild(CorrelationSource? source = null, CausationId? causation = null)
        {
            var current = _current.Value;
            if (current is null)
            {
                RecordMiss();
                return BeginRoot(source ?? CorrelationSource.System);
            }
            return ActivateChild(current, source, causation);
        }

        public ICorrelationScope BeginLinked(CorrelationContext context, CorrelationSource? source = null)
        {
            if (context is null) return BeginChild(source);
            return ActivateChild(context, source, causation: new CausationId(context.Operation.Value));
        }

        public ICorrelationScope AcceptExternal(string? externalId, CorrelationSource source)
        {
            if (string.IsNullOrWhiteSpace(externalId))
                return BeginRoot(source);

            if (!Policy.IsValidExternalId(externalId))
            {
                var total = Interlocked.Increment(ref _externalRejected);
                Publish(new ExternalCorrelationRejected(source,
                    externalId!.Length > Policy.MaxExternalIdLength ? "too long" : "invalid format", total)
                { Severity = DomainEventSeverity.Warning });
                return BeginRoot(source);
            }

            Interlocked.Increment(ref _externalAccepted);
            var context = new CorrelationContext
            {
                Root = new CorrelationId(externalId!),
                Operation = OperationId.New(),
                Source = source,
            };
            Interlocked.Increment(ref _roots);
            Publish(new CorrelationRootCreated(context.Root.Value, CorrelationSource.External));
            return Activate(context);
        }

        public void Link(CorrelationId from, CorrelationId to, string relation)
        {
            if (from.IsEmpty || to.IsEmpty) return;
            Interlocked.Increment(ref _links);
            Publish(new CorrelationContextLinked(from.Value, to.Value, relation ?? ""));
        }

        public CorrelationDiagnostics GetDiagnostics() => new(
            Interlocked.Read(ref _roots),
            Interlocked.Read(ref _children),
            Interlocked.Read(ref _externalAccepted),
            Interlocked.Read(ref _externalRejected),
            Interlocked.Read(ref _misses),
            Interlocked.Read(ref _links));


        private ICorrelationScope ActivateChild(CorrelationContext parent, CorrelationSource? source, CausationId? causation)
        {
            var child = parent.Depth >= Policy.MaxDepth
                ? parent with { Operation = OperationId.New(), Causation = causation, CreatedUtc = DateTimeOffset.UtcNow }
                : parent.Child(source, causation);

            Interlocked.Increment(ref _children);
            if (Policy.PublishChildOperationEvents)
                Publish(new CorrelationChildOperationCreated(child.Root.Value, child.Operation.Value, child.Depth));
            return Activate(child);
        }

        private Scope Activate(CorrelationContext context)
        {
            var previous = _current.Value;
            _current.Value = context;
            return new Scope(this, previous, context);
        }

        private void RecordMiss()
        {
            var total = Interlocked.Increment(ref _misses);
            var now = DateTime.UtcNow.Ticks;
            var last = Interlocked.Read(ref _lastMissEventTicks);
            if (now - last < MissEventWindow.Ticks) return;
            if (Interlocked.CompareExchange(ref _lastMissEventTicks, now, last) != last) return;
            Publish(new CorrelationPropagationMissing(total));
        }

        private void Publish(DomainEvent evt)
        {
            try { _bus?.Publish(evt with { Source = "Correlation" }); } catch {                   }
        }

        private sealed class Scope : ICorrelationScope
        {
            private readonly CorrelationContextService _service;
            private readonly CorrelationContext? _previous;
            private bool _disposed;

            public Scope(CorrelationContextService service, CorrelationContext? previous, CorrelationContext context)
            {
                _service = service;
                _previous = previous;
                Context = context;
            }

            public CorrelationContext Context { get; }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                _service._current.Value = _previous;
            }
        }
    }
}
