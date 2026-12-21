
using System;
using System.Text;
using LLATIA.Core.Agents;

namespace LLATIA.Core.Permissions;

public enum ToolPermissionCategory
{
    FileRead,
    FileWrite,
    Network,
    Process,
    UnityControl,
    LocalApi,
    Memory,
    Browser,
    ComputerUse,
    ExternalScript,
    SecretAccess,
    ConnectorRead,
    ConnectorAction,
    BrowserRead,
    BrowserAction,
    Unknown
}

public enum ToolPermissionDecision
{
    Allow,
    Deny,
    RequireApproval
}

public enum ToolPermissionScope
{
    Once,
    CurrentTask,
    CurrentSession,
    AlwaysForProfile
}

public enum ToolPermissionProfile
{
    ReadOnly,
    WorkspaceRead,
    WorkspaceWrite,
    TrustedLocal,
    SandboxAuto
}

public enum ToolRiskLevel
{
    Low,
    Medium,
    High,
    Critical
}

public sealed record ToolPermissionAction(string Title, string Name);

public sealed record ToolPermissionResource(string Kind, string Display);

public sealed record ToolPermissionRequest
{
    public required ToolPermissionCategory Category { get; init; }
    public required ToolPermissionAction Action { get; init; }
    public required ToolPermissionResource Resource { get; init; }

    public ToolRiskLevel Risk { get; init; } = ToolRiskLevel.Medium;

    public string Reason { get; init; } = "";

    public AgentTaskId? TaskId { get; init; }

    public string? CorrelationId { get; init; }

    public string? SessionId { get; init; }

    public bool InsideWorkspace { get; init; }

    public static ToolPermissionRequest Create(
        ToolPermissionCategory category,
        string actionName,
        string actionTitle,
        string resourceKind,
        string resourceDisplay,
        ToolRiskLevel risk = ToolRiskLevel.Medium,
        string reason = "",
        AgentTaskId? taskId = null,
        string? correlationId = null,
        string? sessionId = null,
        bool insideWorkspace = false) => new()
        {
            Category = category,
            Action = new ToolPermissionAction(actionTitle, actionName),
            Resource = new ToolPermissionResource(resourceKind, resourceDisplay),
            Risk = risk,
            Reason = reason,
            TaskId = taskId,
            CorrelationId = correlationId,
            SessionId = sessionId,
            InsideWorkspace = insideWorkspace
        };
}

public sealed record ToolPermissionResult(
    ToolPermissionDecision Decision,
    string Reason,
    ToolPermissionScope? GrantedScope,
    Guid AuditId)
{
    public bool IsAllowed => Decision == ToolPermissionDecision.Allow;
}

public sealed record ToolPermissionAuditEntry
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public DateTimeOffset TimeUtc { get; init; } = DateTimeOffset.UtcNow;
    public ToolPermissionCategory Category { get; init; }
    public string Action { get; init; } = "";
    public ToolPermissionDecision Decision { get; init; }
    public string ResourceSummary { get; init; } = "";
    public ToolPermissionProfile Profile { get; init; }
    public ToolRiskLevel Risk { get; init; }

    public ToolPermissionScope? GrantedScope { get; init; }

    public string? TaskId { get; init; }
    public string? CorrelationId { get; init; }

    public string? Note { get; init; }

    public bool ViaApproval { get; init; }
}

public static class PermissionText
{
    public static string Redact(string? s) => SecretRedactor.Redact(s);

    public static string Clip(string? s, int max)
    {
        s ??= string.Empty;
        return s.Length <= max ? s : s[..Math.Max(0, max)] + "…";
    }

    public static string ShortenPath(string? path, int max = 72)
    {
        var p = (path ?? string.Empty).Trim();
        if (p.Length <= max) return p;

        var norm = p.Replace('\\', '/');
        var segs = norm.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segs.Length >= 2)
        {
            var tail = "…/" + segs[^2] + "/" + segs[^1];
            if (tail.Length <= max) return tail;
            return "…/" + Clip(segs[^1], Math.Max(8, max - 2));
        }
        return Clip(p, max);
    }
}
