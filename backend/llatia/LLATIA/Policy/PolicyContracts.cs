using System;
using System.Collections.Generic;
using LLATIA.Agent.Approvals;
using LLATIA.Core.Security;

namespace LLATIA.Policy;

public enum DesktopPolicyEffect
{
    NoMatch = 0,
    Allow = 1,
    Prompt = 2,
    Deny = 3,
}

public enum DesktopPolicyResourceKind
{
    Any = 0,
    Model = 1,
    Tool = 2,
    File = 3,
    Network = 4,
    Approval = 5,
    DataResidency = 6,
    Artifact = 7,
}

public enum DesktopPolicyBundleScope
{
    User = 0,
    Workspace = 1,
    Organization = 2,
    System = 3,
}

public sealed record DesktopPolicyRuleDocument
{
    public required string Id { get; init; }
    public DesktopPolicyResourceKind Resource { get; init; } = DesktopPolicyResourceKind.Any;
    public DesktopPolicyEffect Effect { get; init; } = DesktopPolicyEffect.Deny;
    public string Operation { get; init; } = "*";
    public string SubjectPattern { get; init; } = "*";
    public string DataBoundary { get; init; } = "*";
    public SecurityPolicyCategory? SecurityCategory { get; init; }
    public int Priority { get; init; }
    public string Reason { get; init; } = "Managed policy rule matched.";
}

public sealed record DesktopPolicyBundlePayload
{
    public int SchemaVersion { get; init; } = 1;
    public required string BundleId { get; init; }
    public required string Version { get; init; }
    public DesktopPolicyBundleScope Scope { get; init; }
    public string ScopeId { get; init; } = "*";
    public int Priority { get; init; }
    public required DateTimeOffset IssuedUtc { get; init; }
    public DateTimeOffset? ExpiresUtc { get; init; }
    public IReadOnlyList<DesktopPolicyRuleDocument> Rules { get; init; } = [];
}

public sealed record SignedDesktopPolicyEnvelope
{
    public int EnvelopeVersion { get; init; } = 1;
    public required string Algorithm { get; init; }
    public required string CertificateBase64 { get; init; }
    public required string PayloadBase64 { get; init; }
    public required string SignatureBase64 { get; init; }
}

public sealed record VerifiedDesktopPolicyBundle(
    DesktopPolicyBundlePayload Payload,
    string PayloadHash,
    string CertificateThumbprint,
    string SourcePath);

public sealed record DesktopPolicyHealth(
    bool IsHealthy,
    bool IsFailClosed,
    string Summary,
    string PolicyHash,
    int ActiveBundleCount,
    int ActiveRuleCount,
    string? StagedBundleId = null);

public sealed record DesktopPolicyEvaluationRequest
{
    public required DesktopPolicyResourceKind Resource { get; init; }
    public required string Operation { get; init; }

    public string Subject { get; init; } = string.Empty;
    public string SubjectHash { get; init; } = string.Empty;
    public string Provider { get; init; } = string.Empty;
    public string Model { get; init; } = string.Empty;
    public string DataBoundary { get; init; } = "local";
    public IReadOnlyList<string> ToolNames { get; init; } = [];
    public IReadOnlyList<string> NetworkHostHashes { get; init; } = [];
    public IReadOnlyList<string> FileScopeHashes { get; init; } = [];
    public IReadOnlyList<string> ApprovalIds { get; init; } = [];
    public IReadOnlyList<string> ArtifactHashes { get; init; } = [];
    public string ResultHash { get; init; } = string.Empty;
    public string WorkspaceScopeId { get; init; } = string.Empty;
    public string OrganizationScopeId { get; init; } = string.Empty;
}

public sealed record DesktopPolicyDecision(
    DesktopPolicyEffect Effect,
    string DecisionId,
    string PolicyHash,
    string Reason,
    IReadOnlyList<string> MatchedRuleIds)
{
    public bool IsDenied => Effect == DesktopPolicyEffect.Deny;
    public bool RequiresPrompt => Effect == DesktopPolicyEffect.Prompt;
}

public sealed record DesktopPolicyReceipt
{
    public int SchemaVersion { get; init; } = 1;
    public required string ReceiptId { get; init; }
    public required DateTimeOffset TimestampUtc { get; init; }
    public required string DecisionId { get; init; }
    public required DesktopPolicyEffect Effect { get; init; }
    public required string PolicyHash { get; init; }
    public required DesktopPolicyResourceKind Resource { get; init; }
    public required string Operation { get; init; }
    public required string SubjectHash { get; init; }
    public string Provider { get; init; } = string.Empty;
    public string Model { get; init; } = string.Empty;
    public string DataBoundary { get; init; } = string.Empty;
    public IReadOnlyList<string> ToolNames { get; init; } = [];
    public IReadOnlyList<string> NetworkHostHashes { get; init; } = [];
    public IReadOnlyList<string> FileScopeHashes { get; init; } = [];
    public IReadOnlyList<string> ApprovalIds { get; init; } = [];
    public IReadOnlyList<string> ArtifactHashes { get; init; } = [];
    public string ResultHash { get; init; } = string.Empty;
    public IReadOnlyList<string> MatchedRuleIds { get; init; } = [];
    public required string ReasonCode { get; init; }
    public string PreviousHash { get; init; } = string.Empty;
    public string EntryHash { get; init; } = string.Empty;
    public string SignatureBase64 { get; init; } = string.Empty;
}

public sealed record DesktopPolicyExportResult(bool Succeeded, string Message, string? Path = null);

public interface IDesktopPolicyService : IDeclarativeApprovalPolicy
{
    DesktopPolicyHealth Health { get; }
    event Action? Changed;
    event Action<DesktopPolicyReceipt>? ReceiptAppended;

    DesktopPolicyDecision Evaluate(DesktopPolicyEvaluationRequest request, bool recordReceipt = true);
    IReadOnlyList<SecurityPolicyRule> BuildSecurityRules();
    IReadOnlyList<DesktopPolicyReceipt> RecentReceipts(int maximum = 50);
    DesktopPolicyExportResult StageBundle(string sourcePath, string? expectedSha256 = null);
    DesktopPolicyExportResult ApplyStagedBundle();
    DesktopPolicyExportResult RollbackLastUpdate();
    DesktopPolicyExportResult ExportVerificationPackage(string destinationPath);
}
