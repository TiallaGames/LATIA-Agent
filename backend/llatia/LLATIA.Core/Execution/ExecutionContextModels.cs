
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Events;

namespace LLATIA.Core.Execution;


public enum ExecutionContextKind
{
    ChatTurn = 0, AgentTask = 1, AgenticLoopStep = 2, ToolCall = 3, RagRetrieval = 4,
    WebSearch = 5, BrowserAutomation = 6, ConnectorCall = 7, MemoryMaintenance = 8,
    PersonaLoad = 9, UnityCommand = 10, LocalApiRequest = 11, BackgroundTask = 12,
}

public enum ExecutionContextSource { Unknown = 0, Ui = 1, LocalApi = 2, Unity = 3, Automation = 4, Background = 5, Agentic = 6, System = 7 }

public enum ExecutionContextStatus
{
    Created = 0, Running = 1, Completed = 2, Failed = 3, Cancelled = 4, BudgetExhausted = 5, CleanupFailed = 6,
}


public sealed record ExecutionContextBudget
{
    public int MaxTokens { get; init; }
    public int MaxToolCalls { get; init; }
    public int MaxOutputChars { get; init; }
    public int MaxChildContexts { get; init; }

    public static ExecutionContextBudget Unlimited { get; } = new();

    public bool IsUnlimited => MaxTokens <= 0 && MaxToolCalls <= 0 && MaxOutputChars <= 0 && MaxChildContexts <= 0;

    public static ExecutionContextBudget DefaultFor(ExecutionContextKind kind) => kind switch
    {
        ExecutionContextKind.ChatTurn => new() { MaxToolCalls = 8, MaxChildContexts = 16 },
        ExecutionContextKind.AgentTask => new() { MaxToolCalls = 24, MaxChildContexts = 32 },
        ExecutionContextKind.AgenticLoopStep => new() { MaxToolCalls = 4, MaxChildContexts = 6 },
        ExecutionContextKind.ToolCall => new() { MaxToolCalls = 1, MaxChildContexts = 2 },
        ExecutionContextKind.WebSearch => new() { MaxToolCalls = 8, MaxChildContexts = 8 },
        ExecutionContextKind.BrowserAutomation => new() { MaxToolCalls = 10, MaxChildContexts = 10 },
        ExecutionContextKind.ConnectorCall => new() { MaxToolCalls = 4, MaxChildContexts = 4 },
        ExecutionContextKind.LocalApiRequest => new() { MaxToolCalls = 8, MaxChildContexts = 16 },
        ExecutionContextKind.BackgroundTask => new() { MaxToolCalls = 6, MaxChildContexts = 8 },
        _ => Unlimited,
    };

    private static int Tighter(int a, int b)
    {
        if (a <= 0) return b;
        if (b <= 0) return a;
        return Math.Min(a, b);
    }

    public ExecutionContextBudget NarrowUnder(ExecutionContextBudget ceiling) => new()
    {
        MaxTokens = Tighter(MaxTokens, ceiling.MaxTokens),
        MaxToolCalls = Tighter(MaxToolCalls, ceiling.MaxToolCalls),
        MaxOutputChars = Tighter(MaxOutputChars, ceiling.MaxOutputChars),
        MaxChildContexts = Tighter(MaxChildContexts, ceiling.MaxChildContexts),
    };
}

public sealed record ExecutionBudgetUsage(int Tokens, int ToolCalls, int OutputChars, int Children)
{
    public string Summary => $"tools {ToolCalls}, tokens {Tokens}, out {OutputChars}, children {Children}";
}


public sealed record ExecutionPermissionSnapshot
{
    public string Profile { get; init; } = "Standard";
    public bool ApprovalsRequired { get; init; } = true;
    public int RiskCeiling { get; init; } = 3;
    public IReadOnlyList<string>? AllowedToolCategories { get; init; }

    public static ExecutionPermissionSnapshot Default { get; } = new();

    public ExecutionPermissionSnapshot NarrowUnder(ExecutionPermissionSnapshot parent)
    {
        IReadOnlyList<string>? categories = AllowedToolCategories;
        if (parent.AllowedToolCategories is not null)
        {
            var parentSet = new HashSet<string>(parent.AllowedToolCategories, StringComparer.OrdinalIgnoreCase);
            categories = AllowedToolCategories is null
                ? parent.AllowedToolCategories
                : new List<string>(System.Linq.Enumerable.Where(AllowedToolCategories, parentSet.Contains));
        }
        return this with
        {
            ApprovalsRequired = parent.ApprovalsRequired || ApprovalsRequired,
            RiskCeiling = Math.Min(parent.RiskCeiling, RiskCeiling),
            AllowedToolCategories = categories,
        };
    }
}


public sealed class ExecutionContextResourceLease
{
    private readonly Func<ValueTask>? _release;
    private int _released;

    public ExecutionContextResourceLease(string id, string kind, Func<ValueTask>? release)
    { Id = id; Kind = kind; _release = release; }

    public static ExecutionContextResourceLease FromDisposable(string id, string kind, IDisposable disposable)
        => new(id, kind, () => { try { disposable.Dispose(); } catch { } return ValueTask.CompletedTask; });

    public string Id { get; }
    public string Kind { get; }
    public bool IsReleased => _released != 0;

    public async ValueTask ReleaseAsync()
    {
        if (Interlocked.Exchange(ref _released, 1) != 0) return;
        if (_release is not null) { try { await _release().ConfigureAwait(false); } catch {                            } }
    }
}

public sealed record ExecutionContextCleanupPolicy
{
    public bool RunOnDispose { get; init; } = true;
    public bool IsolateFailures { get; init; } = true;

    public static ExecutionContextCleanupPolicy Default { get; } = new();
}


public sealed record ExecutionContextOptions
{
    public required ExecutionContextKind Kind { get; init; }
    public ExecutionContextSource Source { get; init; } = ExecutionContextSource.Unknown;
    public string? TaskId { get; init; }
    public string? Identity { get; init; }
    public string? CorrelationId { get; init; }
    public TimeSpan? Timeout { get; init; }
    public ExecutionContextBudget? Budget { get; init; }
    public ExecutionPermissionSnapshot? Permission { get; init; }
    public ExecutionContextCleanupPolicy? CleanupPolicy { get; init; }
    public CancellationToken ExternalCancellation { get; init; }
    public string? Subsystem { get; init; }
}

public sealed record ExecutionContextResult(ExecutionContextStatus Status, string RedactedNote, double ElapsedMs)
{
    public bool Ok => Status == ExecutionContextStatus.Completed;
}

public sealed record ExecutionContextDiagnostics(
    string Id,
    ExecutionContextKind Kind,
    ExecutionContextStatus Status,
    string CorrelationId,
    string? ParentId,
    string? TaskId,
    ExecutionContextSource Source,
    string Subsystem,
    DateTimeOffset StartedUtc,
    double DurationMs,
    string BudgetUsage,
    int LeaseCount,
    bool CleanupFailed,
    string? RedactedError);


public interface IExecutionContextFactory
{
    ExecutionContext? Current { get; }

    ExecutionContextScope BeginRoot(ExecutionContextOptions options);

    ExecutionContextScope BeginChild(ExecutionContextOptions options);

    ExecutionContextScope BeginChild(ExecutionContext parent, ExecutionContextOptions options);
}

public sealed class ExecutionContextScope : IAsyncDisposable, IDisposable
{
    private readonly Action _onDispose;
    private int _disposed;

    internal ExecutionContextScope(ExecutionContext context, Action onDispose)
    { Context = context; _onDispose = onDispose; }

    public ExecutionContext Context { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Context.CompleteSync();
        try { _onDispose(); } catch { }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await Context.CompleteAsync().ConfigureAwait(false);
        try { _onDispose(); } catch { }
    }
}

public interface IExecutionContextRegistry
{
    IReadOnlyList<ExecutionContextDiagnostics> Recent(int max = 100);
    int ActiveCount { get; }
    int RecentFailureCount { get; }
    event Action? Changed;
}


public sealed record ExecutionContextCreated(string Id, ExecutionContextKind Kind, string CorrelationId, string? ParentId) : DomainEvent
{
    public override string EventName => "execution.context.created";
    public override string Summary => $"Execution context created: {Kind} {Id} (corr {CorrelationId}{(ParentId is null ? "" : $", parent {ParentId}")})";
}

public sealed record ExecutionContextStarted(string Id, ExecutionContextKind Kind) : DomainEvent
{
    public override string EventName => "execution.context.started";
    public override string Summary => $"Execution context started: {Kind} {Id}";
}

public sealed record ExecutionContextCompleted(string Id, ExecutionContextKind Kind, double ElapsedMs) : DomainEvent
{
    public override string EventName => "execution.context.completed";
    public override string Summary => $"Execution context completed: {Kind} {Id} ({ElapsedMs:0} ms)";
}

public sealed record ExecutionContextFailed(string Id, ExecutionContextKind Kind, string ErrorKind) : DomainEvent
{
    public override string EventName => "execution.context.failed";
    public override string Summary => $"Execution context failed: {Kind} {Id} ({ErrorKind})";
}

public sealed record ExecutionContextCancelled(string Id, ExecutionContextKind Kind) : DomainEvent
{
    public override string EventName => "execution.context.cancelled";
    public override string Summary => $"Execution context cancelled: {Kind} {Id}";
}

public sealed record ExecutionContextCleanupFailed(string Id, ExecutionContextKind Kind, int FailedCallbacks) : DomainEvent
{
    public override string EventName => "execution.context.cleanup_failed";
    public override string Summary => $"Execution context cleanup failed: {Kind} {Id} ({FailedCallbacks} callback(s)); other services unaffected";
}

public sealed record ExecutionContextBudgetExhausted(string Id, ExecutionContextKind Kind, string Dimension) : DomainEvent
{
    public override string EventName => "execution.context.budget_exhausted";
    public override string Summary => $"Execution context budget exhausted: {Kind} {Id} ({Dimension})";
}
