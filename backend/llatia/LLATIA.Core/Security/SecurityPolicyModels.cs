
using System;
using System.Collections.Generic;
using LLATIA.Core.Events;

namespace LLATIA.Core.Security
{
    public enum SecurityPolicyCategory
    {
        ToolRead = 0, ToolWrite, FileRead, FileWrite, WorkspaceAccess, NetworkAccess, PublicWeb,
        BrowserRead, BrowserAction, ConnectorRead, ConnectorAction, McpTool, PluginCapability,
        ExternalProcess, LoraTraining, UnityControl, LocalApiAccess, CloudModelUse,
        EmbeddingCloudUse, VoiceCloudUse, MemoryRead, MemoryWrite, SensitiveMemory, PiiStorage,
        SyncedSettings, IpcCommand, ArtifactExport,
    }

    public enum SecurityPolicyDecisionKind
    {
        NotApplicable = 0,
        Allow,
        AllowWithConstraints,
        RequireReview,
        RequireApproval,
        Deny,
    }

    public enum SecurityPolicyRiskLevel { Low = 0, Medium = 1, High = 2, Critical = 3 }

    public enum SecurityPolicyRuleSource
    {
        SystemDefault = 0, GlobalPolicy, PermissionProfile, PersonaPolicy, PluginManifest,
        ConnectorPolicy, BrowserPolicy, WorkspacePolicy, UserOverride, SyncedSettingsPolicy,
        DeveloperMode, NonInteractiveMode, ManagedPolicy,
    }

    public enum SecurityPolicyScope { Once = 0, Task, Session, Persistent }

    public enum SecurityOperationMode { Interactive = 0, NonInteractive = 1, Background = 2 }

    public sealed record SecurityPolicyProfile
    {
        public string Name { get; init; } = "Default";
        public bool DenyWins => true;
        public SecurityPolicyRiskLevel NonInteractiveFailClosedAt { get; init; } = SecurityPolicyRiskLevel.High;
        public int MaxAuditRecords { get; init; } = 300;
        public TimeSpan EvaluatedEventWindow { get; init; } = TimeSpan.FromMinutes(5);
    }

    public sealed record SecurityPolicyRule(
        string Id,
        SecurityPolicyCategory Category,
        SecurityPolicyDecisionKind Decision,
        SecurityPolicyRiskLevel Risk,
        SecurityPolicyRuleSource Source,
        string Description)
    {
        public string? Constraint { get; init; }

        public string? FixHint { get; init; }

        public Func<SecurityPolicyRequest, bool>? Applies { get; init; }
    }

    public sealed record SecurityPolicyRequest(SecurityPolicyCategory Category, string ActionName)
    {
        public string? ResourceSummary { get; init; }
        public string SourceModule { get; init; } = "";
        public string? PersonaId { get; init; }
        public string? PluginId { get; init; }
        public string? ConnectorId { get; init; }
        public string? TaskId { get; init; }
        public string? CorrelationId { get; init; }
        public SecurityOperationMode Mode { get; init; } = SecurityOperationMode.Interactive;
        public SecurityPolicyScope RequestedScope { get; init; } = SecurityPolicyScope.Once;
        public SecurityPolicyRiskLevel RiskHint { get; init; } = SecurityPolicyRiskLevel.Low;
    }

    public sealed record SecurityPolicyConflict(
        SecurityPolicyCategory Category,
        SecurityPolicyRuleSource AllowSource,
        SecurityPolicyRuleSource DenySource,
        string Explanation);

    public sealed record SecurityPolicyDecision(
        SecurityPolicyDecisionKind Decision,
        SecurityPolicyRiskLevel Risk,
        IReadOnlyList<SecurityPolicyRule> MatchedRules,
        string Reason)
    {
        public IReadOnlyList<string> Constraints { get; init; } = Array.Empty<string>();
        public SecurityPolicyScope ApprovalScopeAllowed { get; init; } = SecurityPolicyScope.Once;
        public IReadOnlyList<SecurityPolicyConflict> Conflicts { get; init; } = Array.Empty<SecurityPolicyConflict>();
        public string? RedactedResourceSummary { get; init; }
        public DateTimeOffset? ExpiresAt { get; init; }
        public string AuditId { get; init; } = "";
    }

    public sealed record SecurityPolicyAuditRecord(
        string AuditId,
        DateTimeOffset TimestampUtc,
        SecurityPolicyCategory Category,
        string ActionName,
        SecurityPolicyDecisionKind Decision,
        SecurityPolicyRiskLevel Risk,
        string SourceModule,
        string? RedactedResourceSummary,
        string? CorrelationId,
        string? TaskId,
        string Reason)
    {
        public bool? Executed { get; init; }

        public string? ExecutionNote { get; init; }
    }

    public sealed record EffectiveSecurityPolicyEntry(
        SecurityPolicyCategory Category,
        SecurityPolicyDecisionKind Decision,
        SecurityPolicyRiskLevel Risk,
        IReadOnlyList<SecurityPolicyRuleSource> Sources,
        string Summary);

    public sealed record EffectiveSecurityPolicy(
        DateTimeOffset ComputedUtc,
        IReadOnlyList<EffectiveSecurityPolicyEntry> Entries,
        IReadOnlyList<SecurityPolicyConflict> Conflicts,
        int RuleCount);

    public sealed record SecurityPolicyPreview(
        SecurityPolicyRequest Request,
        SecurityPolicyDecision Decision,
        IReadOnlyList<string> AffectedResources,
        IReadOnlyList<SecurityPolicyRuleSource> PolicySources,
        IReadOnlyList<string> SafeAlternatives);

    public sealed record SecurityPolicyStats(
        long Evaluations, long Allowed, long Denied, long ApprovalsRequired,
        long ConflictsDetected, long PreviewsGenerated, long AuditRecords);

    public interface ISecurityPolicyCenter
    {
        SecurityPolicyProfile Profile { get; }

        SecurityPolicyDecision Evaluate(SecurityPolicyRequest request);

        SecurityPolicyPreview Preview(SecurityPolicyRequest request);

        EffectiveSecurityPolicy GetEffectivePolicy(SecurityOperationMode mode = SecurityOperationMode.Interactive);

        IReadOnlyList<SecurityPolicyAuditRecord> RecentAudit(int max = 50);

        void RecordExecutionOutcome(string auditId, bool executed, string? note = null);

        SecurityPolicyStats GetStats();

        event Action? Changed;

        void Refresh();
    }


    public sealed record SecurityPolicyEvaluated(long EvaluationsInWindow, long TotalEvaluations) : DomainEvent
    {
        public override string EventName => "security.policy-evaluated";
        public override string Summary => $"Security policy evaluated {EvaluationsInWindow}× this window ({TotalEvaluations} total)";
    }

    public sealed record SecurityPolicyPreviewGenerated(SecurityPolicyCategory Category, SecurityPolicyDecisionKind Decision) : DomainEvent
    {
        public override string EventName => "security.preview";
        public override string Summary => $"Security preview: {Category} → {Decision}";
    }

    public sealed record SecurityPolicyConflictDetected(SecurityPolicyCategory Category, string Explanation) : DomainEvent
    {
        public override string EventName => "security.conflict";
        public override string Summary => $"Security policy conflict ({Category}): {Explanation}";
    }

    public sealed record SecurityPolicyChanged(int RuleCount, int ConflictCount) : DomainEvent
    {
        public override string EventName => "security.policy-changed";
        public override string Summary => $"Security policy snapshot changed: {RuleCount} rule(s), {ConflictCount} conflict(s)";
    }

    public sealed record SecurityApprovalRequired(SecurityPolicyCategory Category, string ActionName, SecurityPolicyRiskLevel Risk) : DomainEvent
    {
        public override string EventName => "security.approval-required";
        public override string Summary => $"Approval required: {Category}/{ActionName} ({Risk})";
    }

    public sealed record SecurityDecisionDenied(SecurityPolicyCategory Category, string ActionName, string Reason) : DomainEvent
    {
        public override string EventName => "security.denied";
        public override string Summary => $"Denied: {Category}/{ActionName} — {Reason}";
    }

    public sealed record SecurityAuditRecorded(long TotalRecords) : DomainEvent
    {
        public override string EventName => "security.audit-recorded";
        public override string Summary => $"Security audit records: {TotalRecords} total";
    }
}
