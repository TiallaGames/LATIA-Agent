
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Agents;
using LLATIA.Core.Events;

namespace LLATIA.Core.Execution;

public sealed class ExecutionContext
{
    private readonly object _gate = new();
    private readonly CancellationTokenSource _cts;
    private readonly List<ExecutionContextResourceLease> _leases = new();
    private readonly List<Func<ValueTask>> _cleanups = new();
    private readonly Action<ExecutionContext>? _onComplete;
    private readonly IDomainEventBus? _bus;
    private readonly long _startTicks = Environment.TickCount64;

    private int _tokens, _toolCalls, _outputChars, _children;
    private bool _budgetExhausted, _failed, _cleanupFailed, _completed;
    private string? _redactedError;
    private ExecutionContextStatus _status = ExecutionContextStatus.Created;

    internal ExecutionContext(
        string id, ExecutionContextOptions options, string correlationId, string? parentId, int depth,
        ExecutionContextBudget budget, ExecutionPermissionSnapshot permission, CancellationToken parentToken,
        Action<ExecutionContext>? onComplete, IDomainEventBus? bus)
    {
        Id = id;
        Kind = options.Kind;
        Source = options.Source;
        TaskId = options.TaskId;
        Identity = options.Identity;
        CorrelationId = correlationId;
        ParentId = parentId;
        Depth = depth;
        Budget = budget;
        Permission = permission;
        CleanupPolicy = options.CleanupPolicy ?? ExecutionContextCleanupPolicy.Default;
        Subsystem = options.Subsystem ?? Kind.ToString();
        StartedUtc = DateTimeOffset.UtcNow;
        _onComplete = onComplete;
        _bus = bus;

        _cts = parentToken == default && options.ExternalCancellation == default
            ? new CancellationTokenSource()
            : CancellationTokenSource.CreateLinkedTokenSource(parentToken, options.ExternalCancellation);
        if (options.Timeout is { } t && t > TimeSpan.Zero) { try { _cts.CancelAfter(t); } catch { } }
    }

    public string Id { get; }
    public ExecutionContextKind Kind { get; }
    public ExecutionContextSource Source { get; }
    public string CorrelationId { get; }
    public string? ParentId { get; }
    public string? TaskId { get; }
    public string? Identity { get; }
    public int Depth { get; }
    public string Subsystem { get; }
    public DateTimeOffset StartedUtc { get; }
    public ExecutionContextBudget Budget { get; }
    public ExecutionPermissionSnapshot Permission { get; }
    public ExecutionContextCleanupPolicy CleanupPolicy { get; }

    public CancellationToken Token => _cts.Token;
    public bool IsCancellationRequested => _cts.IsCancellationRequested;
    public ExecutionContextStatus Status { get { lock (_gate) return _status; } }
    public ExecutionBudgetUsage Usage { get { lock (_gate) return new ExecutionBudgetUsage(_tokens, _toolCalls, _outputChars, _children); } }

    internal void Start()
    {
        lock (_gate) if (_status == ExecutionContextStatus.Created) _status = ExecutionContextStatus.Running;
        Publish(new ExecutionContextStarted(Id, Kind));
    }


    public bool TryConsumeToolCall() => TryConsume(ref _toolCalls, Budget.MaxToolCalls, "tool-calls");
    public bool TryConsumeTokens(int n) => TryConsume(ref _tokens, Budget.MaxTokens, "tokens", Math.Max(1, n));
    public bool TryConsumeOutput(int chars) => TryConsume(ref _outputChars, Budget.MaxOutputChars, "output", Math.Max(1, chars));
    internal bool TryStartChild() => TryConsume(ref _children, Budget.MaxChildContexts, "child-contexts");

    private bool TryConsume(ref int counter, int cap, string dimension, int amount = 1)
    {
        lock (_gate)
        {
            if (_status is ExecutionContextStatus.Completed or ExecutionContextStatus.Failed
                or ExecutionContextStatus.Cancelled) return false;
            if (cap > 0 && counter + amount > cap)
            {
                if (!_budgetExhausted)
                {
                    _budgetExhausted = true;
                    Publish(new ExecutionContextBudgetExhausted(Id, Kind, dimension) { Severity = DomainEventSeverity.Warning });
                }
                return false;
            }
            counter += amount;
            return true;
        }
    }


    public void AddLease(ExecutionContextResourceLease lease)
    {
        if (lease is null) return;
        lock (_gate) _leases.Add(lease);
    }

    public void OnCleanup(Func<ValueTask> cleanup)
    {
        if (cleanup is null) return;
        lock (_gate) _cleanups.Add(cleanup);
    }

    public void Cancel()
    {
        try { _cts.Cancel(); } catch { }
    }

    public void MarkFailed(Exception ex) => MarkFailed(ex?.GetType().Name ?? "Exception");

    public void MarkFailed(string errorKind)
    {
        lock (_gate) { _failed = true; _redactedError ??= Redact(errorKind); }
    }

    public string Redact(string? text) => SecretRedactor.Redact(text ?? "");

    public string LoggingScope => $"exec:{Kind}:{Id} corr:{CorrelationId}{(ParentId is null ? "" : $" parent:{ParentId}")}";


    internal void CompleteSync() => CompleteAsync().AsTask().GetAwaiter().GetResult();

    internal async ValueTask CompleteAsync()
    {
        List<Func<ValueTask>> cleanups;
        List<ExecutionContextResourceLease> leases;
        lock (_gate)
        {
            if (_completed) return;
            _completed = true;
            cleanups = new List<Func<ValueTask>>(_cleanups);
            leases = new List<ExecutionContextResourceLease>(_leases);
        }

        var failedCleanups = 0;
        if (CleanupPolicy.RunOnDispose)
        {
            for (var i = cleanups.Count - 1; i >= 0; i--)
            {
                try { await cleanups[i]().ConfigureAwait(false); }
                catch
                {
                    failedCleanups++;
                    if (!CleanupPolicy.IsolateFailures) break;
                }
            }
            foreach (var lease in leases)
            {
                try { await lease.ReleaseAsync().ConfigureAwait(false); } catch { failedCleanups++; }
            }
        }

        var elapsed = Environment.TickCount64 - _startTicks;
        lock (_gate)
        {
            _cleanupFailed = failedCleanups > 0;
            _status = _cts.IsCancellationRequested ? ExecutionContextStatus.Cancelled
                : _failed ? ExecutionContextStatus.Failed
                : _budgetExhausted ? ExecutionContextStatus.BudgetExhausted
                : _cleanupFailed ? ExecutionContextStatus.CleanupFailed
                : ExecutionContextStatus.Completed;
        }

        switch (_status)
        {
            case ExecutionContextStatus.Cancelled: Publish(new ExecutionContextCancelled(Id, Kind)); break;
            case ExecutionContextStatus.Failed: Publish(new ExecutionContextFailed(Id, Kind, _redactedError ?? "error") { Severity = DomainEventSeverity.Warning }); break;
            default: Publish(new ExecutionContextCompleted(Id, Kind, elapsed)); break;
        }
        if (_cleanupFailed)
            Publish(new ExecutionContextCleanupFailed(Id, Kind, failedCleanups) { Severity = DomainEventSeverity.Warning });

        try { _onComplete?.Invoke(this); } catch { }
        try { _cts.Dispose(); } catch { }
    }

    internal ExecutionContextDiagnostics ToDiagnostics()
    {
        var elapsed = Environment.TickCount64 - _startTicks;
        ExecutionBudgetUsage usage; ExecutionContextStatus status; bool cleanupFailed; string? err;
        lock (_gate)
        {
            usage = new ExecutionBudgetUsage(_tokens, _toolCalls, _outputChars, _children);
            status = _status; cleanupFailed = _cleanupFailed; err = _redactedError;
        }
        int leaseCount; lock (_gate) leaseCount = _leases.Count;
        return new ExecutionContextDiagnostics(Id, Kind, status, CorrelationId, ParentId, TaskId, Source,
            Subsystem, StartedUtc, elapsed, usage.Summary, leaseCount, cleanupFailed, err);
    }

    public ExecutionContextResult ToResult()
    {
        var d = ToDiagnostics();
        return new ExecutionContextResult(d.Status, d.RedactedError ?? d.BudgetUsage, d.DurationMs);
    }

    private void Publish(DomainEvent evt)
    {
        try { _bus?.Publish(evt with { Source = "ExecutionContext", CorrelationId = CorrelationId, TaskId = TaskId }); } catch { }
    }
}
