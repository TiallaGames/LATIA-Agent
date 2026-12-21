
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using LLATIA.Core.Agents;

namespace LLATIA.Core.Events;

public sealed class DomainEventBus : IDomainEventBus
{
    private readonly IServiceProvider? _services;
    private readonly int _maxHistory;
    private readonly object _gate = new();
    private readonly LinkedList<DomainEventEnvelope> _history = new();
    private readonly List<Subscription> _subscribers = new();
    private readonly ConcurrentDictionary<Type, MethodInfo?> _handleMethods = new();
    private readonly Correlation.ICorrelationContextAccessor? _correlationAccessor;
    private readonly Correlation.ICorrelationContextFactory? _correlationFactory;

    public event Action? EventsChanged;

    public DomainEventBus(IServiceProvider? services = null, int maxHistory = 500,
        Correlation.ICorrelationContextAccessor? correlationAccessor = null,
        Correlation.ICorrelationContextFactory? correlationFactory = null)
    {
        _services = services;
        _maxHistory = Math.Clamp(maxHistory, 16, 10000);
        _correlationAccessor = correlationAccessor;
        _correlationFactory = correlationFactory;
    }

    public Task PublishAsync(IDomainEvent domainEvent, CancellationToken cancellationToken = default)
    {
        if (domainEvent is null) return Task.CompletedTask;

        DomainEventEnvelope envelope;
        try { envelope = BuildEnvelope(domainEvent); }
        catch { return Task.CompletedTask; }

        AddToHistory(envelope);
        RaiseChanged();

        var correlationId = envelope.CorrelationId;
        try { _ = Task.Run(() => DispatchAsync(domainEvent, correlationId, cancellationToken)); } catch {                      }
        return Task.CompletedTask;
    }

    public void Publish(IDomainEvent domainEvent) => _ = PublishAsync(domainEvent, CancellationToken.None);

    public IDisposable Subscribe<TEvent>(Func<TEvent, CancellationToken, Task> handler) where TEvent : IDomainEvent
    {
        if (handler is null) return NullDisposable.Instance;
        var sub = new Subscription(typeof(TEvent), (e, ct) => e is TEvent t ? handler(t, ct) : Task.CompletedTask);
        lock (_gate) _subscribers.Add(sub);
        return new Unsubscriber(this, sub);
    }

    public IReadOnlyList<DomainEventEnvelope> RecentEvents(int max = 100)
    {
        var cap = Math.Clamp(max, 1, _maxHistory);
        lock (_gate) return _history.Take(cap).ToArray();
    }

    public void ClearHistory()
    {
        lock (_gate) _history.Clear();
        RaiseChanged();
    }

    private DomainEventEnvelope BuildEnvelope(IDomainEvent e)
    {
        string summary;
        try { summary = Clip(SecretRedactor.Redact(e.Summary) ?? string.Empty, 300); }
        catch { summary = string.Empty; }

        var correlationId = e.CorrelationId;
        if (string.IsNullOrEmpty(correlationId))
        {
            try { correlationId = _correlationAccessor?.Current?.Root.Value; } catch {                       }
        }

        return new DomainEventEnvelope
        {
            EventName = string.IsNullOrEmpty(e.EventName) ? e.GetType().Name : e.EventName,
            Source = string.IsNullOrEmpty(e.Source) ? "Host" : e.Source,
            Severity = e.Severity,
            CorrelationId = correlationId,
            TaskId = e.TaskId,
            Summary = summary,
            Event = e
        };
    }

    private void AddToHistory(DomainEventEnvelope env)
    {
        lock (_gate)
        {
            _history.AddFirst(env);
            while (_history.Count > _maxHistory) _history.RemoveLast();
        }
    }

    private async Task DispatchAsync(IDomainEvent e, string? correlationId, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return;

        Correlation.ICorrelationScope? scope = null;
        if (_correlationFactory is not null && !string.IsNullOrEmpty(correlationId))
        {
            try
            {
                scope = _correlationFactory.BeginLinked(new Correlation.CorrelationContext
                {
                    Root = new Correlation.CorrelationId(correlationId!),
                    Operation = Correlation.OperationId.New(),
                    Source = Correlation.CorrelationSource.System,
                    TaskId = e.TaskId,
                    Causation = new Correlation.CausationId(string.IsNullOrEmpty(e.EventName) ? e.GetType().Name : e.EventName),
                });
            }
            catch { scope = null; }
        }
        try
        {
            await DispatchCoreAsync(e, ct).ConfigureAwait(false);
        }
        finally
        {
            try { scope?.Dispose(); } catch { }
        }
    }

    private async Task DispatchCoreAsync(IDomainEvent e, CancellationToken ct)
    {

        if (_services is not null)
        {
            var method = _handleMethods.GetOrAdd(e.GetType(),
                t => typeof(IDomainEventHandler<>).MakeGenericType(t).GetMethod("HandleAsync"));
            if (method is not null)
            {
                foreach (var handler in ResolveHandlers(e.GetType()))
                {
                    if (handler is null) continue;
                    if (ct.IsCancellationRequested) return;
                    try
                    {
                        if (method.Invoke(handler, new object[] { e, ct }) is Task task)
                            await task.ConfigureAwait(false);
                    }
                    catch {                                                                            }
                }
            }
        }

        Subscription[] subs;
        lock (_gate) subs = _subscribers.ToArray();
        foreach (var sub in subs)
        {
            if (ct.IsCancellationRequested) return;
            if (!sub.EventType.IsInstanceOfType(e)) continue;
            try { await sub.Invoke(e, ct).ConfigureAwait(false); } catch { }
        }
    }

    private IEnumerable<object?> ResolveHandlers(Type eventType)
    {
        try
        {
            var handlerType = typeof(IDomainEventHandler<>).MakeGenericType(eventType);
            return _services!.GetServices(handlerType);
        }
        catch { return Array.Empty<object?>(); }
    }

    private void RaiseChanged() { try { EventsChanged?.Invoke(); } catch { } }

    private static string Clip(string s, int max) { s ??= string.Empty; return s.Length <= max ? s : s[..max] + "…"; }

    private void Remove(Subscription sub) { lock (_gate) _subscribers.Remove(sub); }

    private sealed record Subscription(Type EventType, Func<IDomainEvent, CancellationToken, Task> Invoke);

    private sealed class Unsubscriber : IDisposable
    {
        private readonly DomainEventBus _bus;
        private readonly Subscription _sub;
        private bool _done;
        public Unsubscriber(DomainEventBus bus, Subscription sub) { _bus = bus; _sub = sub; }
        public void Dispose() { if (_done) return; _done = true; _bus.Remove(_sub); }
    }

    private sealed class NullDisposable : IDisposable
    {
        public static readonly NullDisposable Instance = new();
        public void Dispose() { }
    }
}
