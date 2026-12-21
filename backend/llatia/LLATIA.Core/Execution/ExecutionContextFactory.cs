
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using LLATIA.Core.Correlation;
using LLATIA.Core.Events;

namespace LLATIA.Core.Execution;

public sealed record ExecutionContextFactoryPolicy
{
    public int MaxRecent { get; init; } = 200;
    public int MaxDepth { get; init; } = 32;
}

public sealed class ExecutionContextFactory : IExecutionContextFactory, IExecutionContextRegistry
{
    private readonly AsyncLocal<ExecutionContext?> _current = new();

    private readonly object _gate = new();
    private readonly ExecutionContextFactoryPolicy _policy;
    private readonly ICorrelationContextAccessor? _correlation;
    private readonly IDomainEventBus? _bus;
    private readonly LinkedList<ExecutionContextDiagnostics> _recent = new();
    private int _active;

    public ExecutionContextFactory(
        ICorrelationContextAccessor? correlation = null, IDomainEventBus? bus = null, ExecutionContextFactoryPolicy? policy = null)
    {
        _correlation = correlation;
        _bus = bus;
        _policy = policy ?? new ExecutionContextFactoryPolicy();
    }

    public ExecutionContext? Current => _current.Value;


    public ExecutionContextScope BeginRoot(ExecutionContextOptions options)
    {
        var correlationId = options.CorrelationId
            ?? (_correlation?.Current?.Root is { IsEmpty: false } root ? root.Value : null)
            ?? CorrelationId.New().Value;
        var budget = options.Budget ?? ExecutionContextBudget.DefaultFor(options.Kind);
        var permission = options.Permission ?? ExecutionPermissionSnapshot.Default;
        return Activate(new ExecutionContext(NewId(), options, correlationId, parentId: null, depth: 0,
            budget, permission, parentToken: default, OnContextComplete, _bus), forceClosed: false);
    }

    public ExecutionContextScope BeginChild(ExecutionContextOptions options)
    {
        var parent = _current.Value;
        return parent is null ? BeginRoot(options) : BeginChild(parent, options);
    }

    public ExecutionContextScope BeginChild(ExecutionContext parent, ExecutionContextOptions options)
    {
        if (parent is null) return BeginRoot(options);

        var childOptions = options with
        {
            Source = options.Source == ExecutionContextSource.Unknown ? parent.Source : options.Source,
            Identity = options.Identity ?? parent.Identity,
            TaskId = options.TaskId ?? parent.TaskId,
        };
        var budget = (options.Budget ?? ExecutionContextBudget.DefaultFor(options.Kind)).NarrowUnder(parent.Budget);
        var permission = (options.Permission ?? parent.Permission).NarrowUnder(parent.Permission);
        var depth = parent.Depth + 1;

        var overBudget = !parent.TryStartChild() || depth > _policy.MaxDepth;

        var ctx = new ExecutionContext(NewId(), childOptions, parent.CorrelationId, parent.Id, depth,
            budget, permission, parent.Token, OnContextComplete, _bus);
        return Activate(ctx, forceClosed: overBudget);
    }

    private ExecutionContextScope Activate(ExecutionContext ctx, bool forceClosed)
    {
        lock (_gate) _active++;
        Publish(new ExecutionContextCreated(ctx.Id, ctx.Kind, ctx.CorrelationId, ctx.ParentId));
        ctx.Start();
        if (forceClosed) ctx.Cancel();

        var previous = _current.Value;
        _current.Value = ctx;
        return new ExecutionContextScope(ctx, () => _current.Value = previous);
    }


    public IReadOnlyList<ExecutionContextDiagnostics> Recent(int max = 100)
    {
        lock (_gate) return _recent.Take(Math.Max(1, max)).ToList();
    }

    public int ActiveCount { get { lock (_gate) return _active; } }

    public int RecentFailureCount
    {
        get { lock (_gate) return _recent.Count(d => d.Status is ExecutionContextStatus.Failed
            or ExecutionContextStatus.CleanupFailed or ExecutionContextStatus.BudgetExhausted); }
    }

    public event Action? Changed;

    private void OnContextComplete(ExecutionContext ctx)
    {
        var diagnostics = ctx.ToDiagnostics();
        lock (_gate)
        {
            if (_active > 0) _active--;
            _recent.AddFirst(diagnostics);
            while (_recent.Count > _policy.MaxRecent) _recent.RemoveLast();
        }
        try { Changed?.Invoke(); } catch { }
    }


    private static string NewId() => "exec-" + Guid.NewGuid().ToString("N")[..12];

    private void Publish(DomainEvent evt)
    {
        try { _bus?.Publish(evt with { Source = "ExecutionContext" }); } catch { }
    }
}
