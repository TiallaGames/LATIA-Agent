
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Agents;

namespace LLATIA.Core.Permissions;

public sealed record ToolApprovalResponse(bool Approved, ToolPermissionScope Scope)
{
    public static ToolApprovalResponse Denied { get; } = new(false, ToolPermissionScope.Once);
    public static ToolApprovalResponse AllowOnce { get; } = new(true, ToolPermissionScope.Once);
}

public interface IToolApprovalHandler
{
    Task<ToolApprovalResponse> RequestApprovalAsync(ToolPermissionRequest request, CancellationToken cancellationToken);
}

public interface IToolPermissionService
{
    ToolPermissionProfile ActiveProfile { get; }

    bool ApprovalsEnabled { get; }

    bool FullAccessOverride { get; }

    Task<ToolPermissionResult> EvaluateAsync(ToolPermissionRequest request, CancellationToken cancellationToken = default);

    void Configure(ToolPermissionProfile profile, bool approvalsEnabled);

    void SetFullAccessOverride(bool enabled);

    void SetAgentApprovalOverride(bool automatic, bool fullAccess) => SetFullAccessOverride(automatic || fullAccess);

    IDisposable BeginAgentApprovalScope(bool automatic, bool fullAccess);

    void SetNetworkGate(Func<bool> isNetworkEnabled);

    void SetApprovalHandler(IToolApprovalHandler? handler);

    IDisposable BeginNonInteractive();

    void ClearSessionApprovals();

    void ClearTaskApprovals(AgentTaskId taskId);

    IReadOnlyList<ToolPermissionAuditEntry> RecentAudit(int max = 100);

    IReadOnlyDictionary<ToolPermissionCategory, ToolPermissionDecision> CurrentDefaults();

    string DescribePolicy();

    event Action<ToolPermissionAuditEntry>? AuditAdded;

    event Action? PolicyChanged;
}
