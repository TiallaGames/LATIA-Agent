
using System;
using System.Collections.Generic;
using LLATIA.Core.Events;

namespace LLATIA.Core.Scheduling
{
    public enum AgentResourceClass
    {
        ModelInference = 0, Embedding, ToolCall, FileTool, WebSearch, BrowserSession, BrowserAction,
        ConnectorCall, McpToolCall, SubagentInvocation, ResearchRun, AutomationRun, BackgroundJob,
        ArtifactWrite, ExternalProcess, UnityCommand,
    }

    public enum AgentResourcePriority
    {
        UserInteractive = 0, UserInteractiveLow = 1, Agentic = 2, Research = 3,
        Automation = 4, Background = 5, Maintenance = 6,
    }

    public enum AgentResourceAdmissionKind
    {
        Allow = 0, Queue, Reject, RequireApproval, DeferBackground, CancelLowerPriority, Unavailable,
    }

    public enum AgentResourcePressure { Normal = 0, Elevated = 1, High = 2 }

    public sealed record AgentResourceRequest(AgentResourceClass Class, string SourceModule)
    {
        public string? TaskId { get; init; }
        public string? ParentTaskId { get; init; }
        public string? CorrelationId { get; init; }
        public string? OperationId { get; init; }
        public AgentResourcePriority Priority { get; init; } = AgentResourcePriority.Agentic;
        public double EstimatedCost { get; init; } = 1.0;
        public TimeSpan? QueueTimeout { get; init; }
        public Security.SecurityPolicyDecisionKind? SecurityDecision { get; init; }
    }

    public sealed record AgentResourcePolicy
    {
        public IReadOnlyDictionary<AgentResourceClass, int> MaxActive { get; init; } = new Dictionary<AgentResourceClass, int>
        {
            [AgentResourceClass.ModelInference] = int.MaxValue,
            [AgentResourceClass.Embedding] = int.MaxValue,
            [AgentResourceClass.ToolCall] = 6,
            [AgentResourceClass.FileTool] = 4,
            [AgentResourceClass.WebSearch] = 2,
            [AgentResourceClass.BrowserSession] = 2,
            [AgentResourceClass.BrowserAction] = 2,
            [AgentResourceClass.ConnectorCall] = 4,
            [AgentResourceClass.McpToolCall] = 4,
            [AgentResourceClass.SubagentInvocation] = 4,
            [AgentResourceClass.ResearchRun] = 1,
            [AgentResourceClass.AutomationRun] = 2,
            [AgentResourceClass.BackgroundJob] = 2,
            [AgentResourceClass.ArtifactWrite] = 4,
            [AgentResourceClass.ExternalProcess] = 1,
            [AgentResourceClass.UnityCommand] = 2,
        };

        public IReadOnlyDictionary<AgentResourceClass, int> PerTaskBudget { get; init; } = new Dictionary<AgentResourceClass, int>
        {
            [AgentResourceClass.ToolCall] = 24,
            [AgentResourceClass.BrowserAction] = 10,
            [AgentResourceClass.McpToolCall] = 10,
            [AgentResourceClass.WebSearch] = 8,
            [AgentResourceClass.ArtifactWrite] = 20,
            [AgentResourceClass.SubagentInvocation] = 4,
        };

        public int MaxSubagentsPerParent { get; init; } = 2;

        public double NonInteractiveBudgetFactor { get; init; } = 0.5;

        public int MaxQueueDepth { get; init; } = 64;
        public int MaxQueuePerClass { get; init; } = 16;
        public TimeSpan DefaultQueueTimeout { get; init; } = TimeSpan.FromMinutes(2);

        public TimeSpan PermitTtl { get; init; } = TimeSpan.FromMinutes(5);

        public double ElevatedPressureAt { get; init; } = 0.70;
        public double HighPressureAt { get; init; } = 0.90;

        public AgentResourcePressure DeferBackgroundAt { get; init; } = AgentResourcePressure.Elevated;

        public bool AllowCancelLowerPriority { get; init; }

        public AgentResourcePolicy Normalized() => this with
        {
            MaxSubagentsPerParent = Math.Clamp(MaxSubagentsPerParent, 1, 16),
            NonInteractiveBudgetFactor = Math.Clamp(NonInteractiveBudgetFactor, 0.1, 1.0),
            MaxQueueDepth = Math.Clamp(MaxQueueDepth, 4, 1024),
            MaxQueuePerClass = Math.Clamp(MaxQueuePerClass, 1, 256),
            DefaultQueueTimeout = DefaultQueueTimeout < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1)
                : DefaultQueueTimeout > TimeSpan.FromMinutes(30) ? TimeSpan.FromMinutes(30) : DefaultQueueTimeout,
            PermitTtl = PermitTtl < TimeSpan.FromSeconds(10) ? TimeSpan.FromSeconds(10)
                : PermitTtl > TimeSpan.FromHours(2) ? TimeSpan.FromHours(2) : PermitTtl,
            ElevatedPressureAt = Math.Clamp(ElevatedPressureAt, 0.1, 0.95),
            HighPressureAt = Math.Clamp(HighPressureAt, 0.2, 1.0),
        };
    }

    public sealed record AgentResourceAdmissionDecision(
        AgentResourceAdmissionKind Kind,
        string Reason)
    {
        public int? QueuePosition { get; init; }
        public TimeSpan? RetryAfter { get; init; }
    }

    public sealed class AgentResourcePermit : IDisposable
    {
        private readonly Action<AgentResourcePermit>? _release;
        private readonly Func<AgentResourcePermit, DateTimeOffset>? _renew;
        private int _released;

        internal AgentResourcePermit(string id, AgentResourceClass cls, string? taskId, string? parentTaskId,
            DateTimeOffset expiresUtc, Action<AgentResourcePermit>? release, Func<AgentResourcePermit, DateTimeOffset>? renew)
        {
            Id = id;
            Class = cls;
            TaskId = taskId;
            ParentTaskId = parentTaskId;
            GrantedUtc = DateTimeOffset.UtcNow;
            ExpiresUtc = expiresUtc;
            _release = release;
            _renew = renew;
        }

        public string Id { get; }
        public AgentResourceClass Class { get; }
        public string? TaskId { get; }
        public string? ParentTaskId { get; }
        public DateTimeOffset GrantedUtc { get; }
        public DateTimeOffset ExpiresUtc { get; internal set; }
        public bool IsReleased => _released != 0;

        public DateTimeOffset Renew() => _renew?.Invoke(this) ?? ExpiresUtc;

        public void Release()
        {
            if (System.Threading.Interlocked.Exchange(ref _released, 1) != 0) return;
            try { _release?.Invoke(this); } catch {                                             }
        }

        public void Dispose() => Release();
    }

    public sealed record AgentResourceAcquireResult(AgentResourceAdmissionDecision Decision, AgentResourcePermit? Permit)
    {
        public bool Admitted => Permit is not null;
    }

    public sealed record AgentResourceLease(string PermitId, AgentResourceClass Class, string? TaskId, DateTimeOffset ExpiresUtc);

    public sealed record AgentResourceBudget(
        string TaskId,
        IReadOnlyDictionary<AgentResourceClass, int> Used,
        IReadOnlyDictionary<AgentResourceClass, int> Limits);

    public sealed record AgentResourceQueueStats(AgentResourceClass Class, int Queued, long OldestWaitMs);

    public sealed record AgentResourceUsageSnapshot(
        IReadOnlyDictionary<AgentResourceClass, int> ActiveByClass,
        IReadOnlyDictionary<AgentResourceClass, int> QueuedByClass,
        int TotalActive,
        int TotalQueued,
        AgentResourcePressure Pressure,
        long Granted,
        long Rejected,
        long Deferred,
        long SecurityBlocked,
        long ExpiredPermits,
        long BudgetExceeded);

    public interface IAgentResourceScheduler
    {
        AgentResourcePolicy Policy { get; }

        AgentResourceAcquireResult TryAcquire(AgentResourceRequest request);

        Task<AgentResourceAcquireResult> AcquireAsync(AgentResourceRequest request, CancellationToken ct = default);

        AgentResourceBudget GetTaskBudget(string taskId);

        AgentResourceUsageSnapshot GetSnapshot();
        IReadOnlyList<AgentResourceQueueStats> GetQueueStats();

        event Action? Changed;

        void Shutdown();
    }


    public sealed record AgentResourceRequested(long RequestsInWindow, long TotalRequests) : DomainEvent
    {
        public override string EventName => "agent-resource.requested";
        public override string Summary => $"Agent resource requests: {RequestsInWindow} this window ({TotalRequests} total)";
    }

    public sealed record AgentResourcePermitGranted(long GrantedInWindow, long TotalGranted) : DomainEvent
    {
        public override string EventName => "agent-resource.granted";
        public override string Summary => $"Agent resource permits granted: {GrantedInWindow} this window ({TotalGranted} total)";
    }

    public sealed record AgentResourceQueued(AgentResourceClass Class, int QueueDepth, AgentResourcePriority Priority) : DomainEvent
    {
        public override string EventName => "agent-resource.queued";
        public override string Summary => $"Agent resource queued ({Class}, {Priority}); depth {QueueDepth}";
    }

    public sealed record AgentResourceRejected(AgentResourceClass Class, string Reason) : DomainEvent
    {
        public override string EventName => "agent-resource.rejected";
        public override string Summary => $"Agent resource rejected ({Class}): {Reason}";
    }

    public sealed record AgentResourceReleased(long ReleasedInWindow, long TotalReleased) : DomainEvent
    {
        public override string EventName => "agent-resource.released";
        public override string Summary => $"Agent resource permits released: {ReleasedInWindow} this window ({TotalReleased} total)";
    }

    public sealed record AgentResourcePermitExpired(AgentResourceClass Class, long TotalExpired) : DomainEvent
    {
        public override string EventName => "agent-resource.permit-expired";
        public override string Summary => $"Agent resource permit EXPIRED unreleased ({Class}) — possible leak; {TotalExpired} total";
    }

    public sealed record AgentResourcePressureChanged(AgentResourcePressure Previous, AgentResourcePressure Current) : DomainEvent
    {
        public override string EventName => "agent-resource.pressure";
        public override string Summary => $"Agent resource pressure: {Previous} → {Current}";
    }

    public sealed record AgentResourceBudgetExceeded(AgentResourceClass Class, string TaskId, int Limit) : DomainEvent
    {
        public override string EventName => "agent-resource.budget-exceeded";
        public override string Summary => $"Per-task budget exceeded ({Class}, task {TaskId}): limit {Limit}";
    }
}
