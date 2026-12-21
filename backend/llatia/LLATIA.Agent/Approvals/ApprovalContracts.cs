
using LLATIA.Agent.Sandbox;

namespace LLATIA.Agent.Approvals;

public enum ApprovalMode
{
    Manual,
    Smart,
    Off,
    FullAccess,
}

public enum CronApprovalMode
{
    Deny,
    Approve,
}

public enum ApprovalChoice
{
    Once,
    Session,
    Always,

    SessionAll,
    Deny,
}

public enum ApprovalOutcome
{
    NotRequired,
    Once,
    Session,
    Always,
    Denied,
    TimedOut,
    HardlineBlocked,
    UserDenyBlocked,
    CronDenied,
}

public enum SmartApprovalVerdict
{
    Approve,
    Deny,
    Escalate,
}

public sealed record SmartApprovalInput(
    string SessionId,
    string RedactedTarget,
    string RedactedDescription,
    string ApprovalKey);

public interface ISmartApprovalDecider
{
    ValueTask<SmartApprovalVerdict> DecideAsync(
        SmartApprovalInput input,
        CancellationToken cancellationToken = default);
}

public enum DeclarativeApprovalEffect
{
    NoMatch,
    Allow,
    Prompt,
    Deny,
}

public sealed record DeclarativeApprovalPolicyRequest(
    string SessionId,
    string ToolName,
    string Operation,
    bool IsBackground,
    ExecutionCapability RequestedCapabilities);

public sealed record DeclarativeApprovalPolicyDecision(
    DeclarativeApprovalEffect Effect,
    string DecisionId,
    string PolicyHash,
    string Reason);

public interface IDeclarativeApprovalPolicy
{
    DeclarativeApprovalPolicyDecision Evaluate(DeclarativeApprovalPolicyRequest request);
}

public sealed record ApprovalOptions
{
    public static readonly TimeSpan DefaultTimeout = System.Threading.Timeout.InfiniteTimeSpan;

    public ApprovalMode Mode { get; init; } = ApprovalMode.Smart;

    public bool AllowUnrestrictedFullAccess { get; init; } = true;

    public TimeSpan Timeout { get; init; } = DefaultTimeout;

    public CronApprovalMode CronMode { get; init; } = CronApprovalMode.Deny;

    public IReadOnlyList<string> DenyPatterns { get; init; } = Array.Empty<string>();

    public bool ProcessYolo { get; init; }
}

public sealed record CommandApprovalContext(
    string SessionId,
    string EnvironmentType = "local",
    bool HasHostAccess = false,
    bool IsCron = false,
    string? ToolCallId = null,
    bool SudoPasswordConfigured = false,
    ExecutionCapabilityRequest? CapabilityRequest = null,
    bool RequireExplicitApproval = false,
    string? WorkingDirectory = null,
    string? WorkspaceRoot = null);

public sealed record ApprovalRequest(
    string SessionId,
    string ApprovalKey,
    string Description,
    string DisplayTarget,
    bool IsCron = false,
    bool AllowPermanent = true,
    string? ToolName = null,
    string? ToolCallId = null,
    bool SmartDenied = false,
    bool ForceOnce = false,
    bool OneOperationOnly = false,
    ExecutionCapabilityRequest? CapabilityRequest = null,
    bool RequiresHumanConfirmation = false,
    bool IsInAppOperation = false,
    bool RequiresPolicyConfirmation = false);

public sealed record ApprovalDecision(
    bool Approved,
    ApprovalOutcome Outcome,
    string? Message = null,
    string? ApprovalKey = null,
    string? RequestId = null,
    string? DenyReason = null,
    ExecutionCapabilityGrant? CapabilityGrant = null)
{
    public static ApprovalDecision AllowNotRequired() =>
        new(true, ApprovalOutcome.NotRequired);
}

public interface IApprovalPipeline
{
    bool IsFullAccess => false;
    bool IsUnrestrictedFullAccess => false;

    ValueTask<ApprovalDecision> EvaluateCommandAsync(
        string command,
        CommandApprovalContext context,
        CancellationToken cancellationToken = default);

    ValueTask<ApprovalDecision> RequestAsync(
        ApprovalRequest request,
        CancellationToken cancellationToken = default);

    bool Respond(string requestId, ApprovalChoice choice, string? reason = null);

    void SetMode(ApprovalMode mode) { }

    void SetSessionYolo(string sessionId, bool enabled);

    void ClearSession(string sessionId);
}
