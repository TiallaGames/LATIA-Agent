
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Agents;
using LLATIA.Core.Checkpoints;
using LLATIA.Core.Events;
using LLATIA.Core.Security;

namespace LLATIA.Core.Permissions;

public sealed record EnforcedActionContext
{
    public required string ActionId { get; init; }

    public string ResourceKind { get; init; } = "resource";
    public string ResourceDisplay { get; init; } = "";
    public string Reason { get; init; } = "";

    public AgentTaskId? TaskId { get; init; }
    public string? CorrelationId { get; init; }
    public string? SessionId { get; init; }
    public bool InsideWorkspace { get; init; }

    public bool NonInteractive { get; init; }

    public Func<bool>? Revalidate { get; init; }

    public Func<CheckpointRequest?>? Checkpoint { get; init; }
}

public sealed record EnforcementRunResult<T>(
    EnforcementOutcome Outcome,
    bool Allowed,
    bool Executed,
    T? Value,
    Guid RunId)
{
    public string Note { get; init; } = "";
    public ToolPermissionResult? Permission { get; init; }
    public SecurityPolicyDecision? Policy { get; init; }
    public string? CheckpointId { get; init; }
}

public interface IExecutionBoundaryGuard
{
    Task<EnforcementRunResult<T>> RunAsync<T>(
        EnforcedActionContext context, Func<CancellationToken, Task<T>> execute, CancellationToken cancellationToken = default);

    Task<EnforcementRunResult<bool>> RunAsync(
        EnforcedActionContext context, Func<CancellationToken, Task> execute, CancellationToken cancellationToken = default);

    IReadOnlyList<EnforcementAuditEntry> RecentEnforcement(int max = 100);

    EnforcementStats GetStats();

    event Action? Changed;
}

public sealed class ExecutionBoundaryGuard : IExecutionBoundaryGuard, IDisposable
{
    private const int MaxAudit = 300;

    private readonly object _gate = new();
    private readonly IEnforcementCoverageRegistry _registry;
    private readonly IToolPermissionService? _permissions;
    private readonly ISecurityPolicyCenter? _policy;
    private readonly ICheckpointService? _checkpoints;
    private readonly IDomainEventBus? _bus;
    private readonly List<EnforcementAuditEntry> _audit = new();

    private int _policyVersion;
    private long _runs, _allowed, _denied, _approvalsRequired, _executed, _execFailed, _cancelled,
        _revalidationFailed, _checkpointMissing, _policyChanged, _coverageMissing;
    private bool _disposed;

    public event Action? Changed;

    public ExecutionBoundaryGuard(
        IEnforcementCoverageRegistry registry,
        IToolPermissionService? permissions = null,
        ISecurityPolicyCenter? policyCenter = null,
        ICheckpointService? checkpointService = null,
        IDomainEventBus? bus = null)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _permissions = permissions;
        _policy = policyCenter;
        _checkpoints = checkpointService;
        _bus = bus;

        if (_permissions is not null) _permissions.PolicyChanged += BumpPolicyVersion;
        if (_policy is not null) _policy.Changed += BumpPolicyVersion;
    }

    public async Task<EnforcementRunResult<bool>> RunAsync(
        EnforcedActionContext context, Func<CancellationToken, Task> execute, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(execute);
        return await RunAsync<bool>(context, async ct => { await execute(ct).ConfigureAwait(false); return true; },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<EnforcementRunResult<T>> RunAsync<T>(
        EnforcedActionContext context, Func<CancellationToken, Task<T>> execute, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(execute);
        var runId = Guid.NewGuid();
        Interlocked.Increment(ref _runs);

        try
        {
            if (context is null || string.IsNullOrWhiteSpace(context.ActionId))
            {
                Interlocked.Increment(ref _coverageMissing);
                RaiseChanged();
                return new EnforcementRunResult<T>(EnforcementOutcome.CoverageMissing, false, false, default, runId)
                { Note = "Denied: null or blank action id." };
            }

            var descriptor = _registry.Find(context.ActionId);
            if (descriptor is null)
            {
                Interlocked.Increment(ref _coverageMissing);
                Audit(runId, context, null, EnforcementOutcome.CoverageMissing, executed: false,
                    "unregistered executable action — denied fail-closed");
                Publish(new EnforcementCoverageGapDetected(context.ActionId));
                Publish(new ActionEnforcementRecorded(context.ActionId, EnforcementOutcome.CoverageMissing, ToolRiskLevel.High));
                RaiseChanged();
                return new EnforcementRunResult<T>(EnforcementOutcome.CoverageMissing, false, false, default, runId)
                { Note = "Denied: this action is not registered for enforcement." };
            }

            Audit(runId, context, descriptor, EnforcementOutcome.Requested, executed: false, context.Reason);

            SecurityPolicyDecision? policyDecision = EvaluatePolicy(context, descriptor);
            if (policyDecision is { Decision: SecurityPolicyDecisionKind.Deny })
            {
                Interlocked.Increment(ref _denied);
                Audit(runId, context, descriptor, EnforcementOutcome.Denied, executed: false,
                    "security policy deny: " + policyDecision.Reason);
                StampPolicy(policyDecision, executed: false, "denied before execution");
                Publish(new ActionEnforcementRecorded(descriptor.ActionId, EnforcementOutcome.Denied, descriptor.Risk));
                RaiseChanged();
                return new EnforcementRunResult<T>(EnforcementOutcome.Denied, false, false, default, runId)
                { Note = policyDecision.Reason, Policy = policyDecision };
            }

            if (_permissions is null)
            {
                Interlocked.Increment(ref _denied);
                Audit(runId, context, descriptor, EnforcementOutcome.Denied, executed: false,
                    "no permission service available — fail closed");
                RaiseChanged();
                return new EnforcementRunResult<T>(EnforcementOutcome.Denied, false, false, default, runId)
                { Note = "Denied: permission service unavailable.", Policy = policyDecision };
            }

            var request = ToolPermissionRequest.Create(
                descriptor.Category, descriptor.ActionId, descriptor.ActionId,
                context.ResourceKind, PermissionText.Clip(PermissionText.Redact(context.ResourceDisplay), 160),
                descriptor.Risk, context.Reason, context.TaskId, context.CorrelationId, context.SessionId,
                context.InsideWorkspace);

            ToolPermissionResult permission;
            IDisposable? unattended = context.NonInteractive ? _permissions.BeginNonInteractive() : null;
            try
            {
                permission = await _permissions.EvaluateAsync(request, cancellationToken).ConfigureAwait(false);
            }
            finally { unattended?.Dispose(); }

            if (!permission.IsAllowed)
            {
                Interlocked.Increment(ref _denied);
                var requiredApproval = permission.Reason.Contains("approval", StringComparison.OrdinalIgnoreCase);
                if (requiredApproval) Interlocked.Increment(ref _approvalsRequired);
                var outcome = requiredApproval ? EnforcementOutcome.Rejected : EnforcementOutcome.Denied;
                Audit(runId, context, descriptor,
                    requiredApproval ? EnforcementOutcome.ApprovalRequired : EnforcementOutcome.Denied,
                    executed: false, permission.Reason);
                if (requiredApproval)
                    Audit(runId, context, descriptor, EnforcementOutcome.Rejected, executed: false, permission.Reason);
                StampPolicy(policyDecision, executed: false, "not executed: " + permission.Reason);
                Publish(new ActionEnforcementRecorded(descriptor.ActionId, outcome, descriptor.Risk));
                RaiseChanged();
                return new EnforcementRunResult<T>(outcome, false, false, default, runId)
                { Note = permission.Reason, Permission = permission, Policy = policyDecision };
            }

            var versionAtDecision = Volatile.Read(ref _policyVersion);

            Interlocked.Increment(ref _allowed);
            if (permission.GrantedScope is not null)
            {
                Interlocked.Increment(ref _approvalsRequired);
                Audit(runId, context, descriptor, EnforcementOutcome.ApprovalRequired, executed: false, "approval requested");
                Audit(runId, context, descriptor, EnforcementOutcome.Approved, executed: false,
                    $"approved ({permission.GrantedScope})");
            }
            else
            {
                Audit(runId, context, descriptor, EnforcementOutcome.Allowed, executed: false, permission.Reason);
            }

            string? checkpointId = null;
            if (descriptor.CheckpointRequired)
            {
                var record = TryCreateCheckpoint(context);
                if (record is null)
                {
                    Interlocked.Increment(ref _checkpointMissing);
                    Audit(runId, context, descriptor, EnforcementOutcome.CheckpointMissing, executed: false,
                        "required checkpoint could not be created — mutation blocked");
                    StampPolicy(policyDecision, executed: false, "checkpoint missing");
                    Publish(new ActionEnforcementRecorded(descriptor.ActionId, EnforcementOutcome.CheckpointMissing, descriptor.Risk));
                    RaiseChanged();
                    return new EnforcementRunResult<T>(EnforcementOutcome.CheckpointMissing, true, false, default, runId)
                    { Note = "Blocked: required checkpoint unavailable.", Permission = permission, Policy = policyDecision };
                }
                checkpointId = record.Id.ToString();
            }

            if (cancellationToken.IsCancellationRequested)
            {
                Interlocked.Increment(ref _cancelled);
                Audit(runId, context, descriptor, EnforcementOutcome.Cancelled, executed: false, "cancelled before execution");
                StampPolicy(policyDecision, executed: false, "cancelled");
                RaiseChanged();
                return new EnforcementRunResult<T>(EnforcementOutcome.Cancelled, true, false, default, runId)
                { Note = "Cancelled before execution.", Permission = permission, Policy = policyDecision, CheckpointId = checkpointId };
            }

            if (!SafeRevalidate(context))
            {
                Interlocked.Increment(ref _revalidationFailed);
                Audit(runId, context, descriptor, EnforcementOutcome.RevalidationFailed, executed: false,
                    "target changed after approval (path/domain/tool/config) — rejected");
                StampPolicy(policyDecision, executed: false, "revalidation failed");
                Publish(new ActionEnforcementRecorded(descriptor.ActionId, EnforcementOutcome.RevalidationFailed, descriptor.Risk));
                RaiseChanged();
                return new EnforcementRunResult<T>(EnforcementOutcome.RevalidationFailed, false, false, default, runId)
                { Note = "Blocked: the action's target changed after approval.", Permission = permission, Policy = policyDecision, CheckpointId = checkpointId };
            }

            if (Volatile.Read(ref _policyVersion) != versionAtDecision)
            {
                Interlocked.Increment(ref _policyChanged);
                Audit(runId, context, descriptor, EnforcementOutcome.PolicyChangedBetween, executed: false,
                    "policy changed between decision and execution — re-request the action");
                StampPolicy(policyDecision, executed: false, "policy changed before execution");
                Publish(new ActionEnforcementRecorded(descriptor.ActionId, EnforcementOutcome.PolicyChangedBetween, descriptor.Risk));
                RaiseChanged();
                return new EnforcementRunResult<T>(EnforcementOutcome.PolicyChangedBetween, false, false, default, runId)
                { Note = "Blocked: policy changed after approval.", Permission = permission, Policy = policyDecision, CheckpointId = checkpointId };
            }

            try
            {
                var value = await execute(cancellationToken).ConfigureAwait(false);
                Interlocked.Increment(ref _executed);
                Audit(runId, context, descriptor, EnforcementOutcome.Executed, executed: true, "executed");
                StampPolicy(policyDecision, executed: true, "executed");
                RaiseChanged();
                return new EnforcementRunResult<T>(EnforcementOutcome.Executed, true, true, value, runId)
                { Permission = permission, Policy = policyDecision, CheckpointId = checkpointId };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Interlocked.Increment(ref _cancelled);
                Audit(runId, context, descriptor, EnforcementOutcome.Cancelled, executed: false, "cancelled during execution");
                StampPolicy(policyDecision, executed: false, "cancelled during execution");
                RaiseChanged();
                return new EnforcementRunResult<T>(EnforcementOutcome.Cancelled, true, false, default, runId)
                { Note = "Cancelled during execution.", Permission = permission, Policy = policyDecision, CheckpointId = checkpointId };
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _execFailed);
                Audit(runId, context, descriptor, EnforcementOutcome.ExecutionFailed, executed: false, ex.GetType().Name);
                StampPolicy(policyDecision, executed: false, "execution failed: " + ex.GetType().Name);
                Publish(new ActionEnforcementRecorded(descriptor.ActionId, EnforcementOutcome.ExecutionFailed, descriptor.Risk));
                RaiseChanged();
                return new EnforcementRunResult<T>(EnforcementOutcome.ExecutionFailed, true, false, default, runId)
                { Note = ex.GetType().Name, Permission = permission, Policy = policyDecision, CheckpointId = checkpointId };
            }
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _denied);
            Audit(runId, context, null, EnforcementOutcome.Denied, executed: false, "guard failure: " + ex.GetType().Name);
            RaiseChanged();
            return new EnforcementRunResult<T>(EnforcementOutcome.Denied, false, false, default, runId)
            { Note = "Denied: enforcement failure (fail closed)." };
        }
    }

    public IReadOnlyList<EnforcementAuditEntry> RecentEnforcement(int max = 100)
    {
        lock (_gate)
            return _audit.AsEnumerable().Reverse().Take(Math.Clamp(max, 1, MaxAudit)).ToList();
    }

    public EnforcementStats GetStats() => new(
        Interlocked.Read(ref _runs), Interlocked.Read(ref _allowed), Interlocked.Read(ref _denied),
        Interlocked.Read(ref _approvalsRequired), Interlocked.Read(ref _executed),
        Interlocked.Read(ref _execFailed), Interlocked.Read(ref _cancelled),
        Interlocked.Read(ref _revalidationFailed), Interlocked.Read(ref _checkpointMissing),
        Interlocked.Read(ref _policyChanged), Interlocked.Read(ref _coverageMissing));

    private SecurityPolicyDecision? EvaluatePolicy(EnforcedActionContext ctx, EnforcedActionDescriptor d)
    {
        if (_policy is null) return null;
        try
        {
            return _policy.Evaluate(new SecurityPolicyRequest(d.PolicyCategory, d.ActionId)
            {
                SourceModule = d.Module,
                ResourceSummary = PermissionText.Clip(PermissionText.Redact(ctx.ResourceDisplay), 120),
                TaskId = ctx.TaskId?.ToString(),
                CorrelationId = ctx.CorrelationId,
                Mode = ctx.NonInteractive ? SecurityOperationMode.NonInteractive : SecurityOperationMode.Interactive,
                RiskHint = d.Risk switch
                {
                    ToolRiskLevel.Critical => SecurityPolicyRiskLevel.Critical,
                    ToolRiskLevel.High => SecurityPolicyRiskLevel.High,
                    ToolRiskLevel.Medium => SecurityPolicyRiskLevel.Medium,
                    _ => SecurityPolicyRiskLevel.Low,
                },
            });
        }
        catch { return null; }
    }

    private void StampPolicy(SecurityPolicyDecision? decision, bool executed, string note)
    {
        if (_policy is null || decision is null || string.IsNullOrEmpty(decision.AuditId)) return;
        try { _policy.RecordExecutionOutcome(decision.AuditId, executed, note); } catch { }
    }

    private CheckpointRecord? TryCreateCheckpoint(EnforcedActionContext ctx)
    {
        if (_checkpoints is null || ctx.Checkpoint is null) return null;
        try
        {
            var request = ctx.Checkpoint();
            return request is null ? null : _checkpoints.Create(request);
        }
        catch { return null; }
    }

    private static bool SafeRevalidate(EnforcedActionContext ctx)
    {
        if (ctx.Revalidate is null) return true;
        try { return ctx.Revalidate(); }
        catch { return false; }
    }

    private void Audit(Guid runId, EnforcedActionContext? ctx, EnforcedActionDescriptor? d,
        EnforcementOutcome outcome, bool executed, string note)
    {
        var entry = new EnforcementAuditEntry
        {
            RunId = runId,
            ActionId = ctx?.ActionId ?? "(unknown)",
            Module = d?.Module ?? "(unregistered)",
            Outcome = outcome,
            Risk = d?.Risk ?? ToolRiskLevel.High,
            ResourceSummary = PermissionText.Clip(PermissionText.Redact(
                $"{ctx?.ResourceKind ?? "resource"}: {ctx?.ResourceDisplay ?? ""}"), 160),
            TaskId = ctx?.TaskId?.ToString(),
            CorrelationId = ctx?.CorrelationId,
            NonInteractive = ctx?.NonInteractive ?? false,
            Executed = executed,
            Note = PermissionText.Clip(PermissionText.Redact(note), 200),
        };
        lock (_gate)
        {
            _audit.Add(entry);
            if (_audit.Count > MaxAudit) _audit.RemoveRange(0, _audit.Count - MaxAudit);
        }
    }

    private void BumpPolicyVersion() => Interlocked.Increment(ref _policyVersion);

    private void Publish(DomainEvent evt)
    {
        try { _bus?.Publish(evt with { Source = "Enforcement" }); } catch { }
    }

    private void RaiseChanged()
    {
        try { Changed?.Invoke(); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_permissions is not null) _permissions.PolicyChanged -= BumpPolicyVersion;
        if (_policy is not null) _policy.Changed -= BumpPolicyVersion;
    }
}
