
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Events;

namespace LLATIA.Core.Conversation;

public enum ConversationExecutionMode
{
    DirectChat = 0,
    ChatWithMemory = 1,
    ChatWithWebContext = 2,
    AgenticTools = 3,
    Research = 4,
    SubagentCoordination = 5,
    ClarificationRequired = 6,
    Blocked = 7,
    OfflineFallback = 8
}

public enum ConversationModeOverride
{
    Auto = 0,
    ChatOnly = 1,
    MemoryAllowed = 2,
    ToolsAllowed = 3,
    Research = 4
}

public sealed record ConversationRequest
{
    public required string Prompt { get; init; }
    public string ConversationId { get; init; } = "default";

    public string Surface { get; init; } = "Chat";

    public string? CorrelationId { get; init; }
    public string? TaskId { get; init; }

    public bool HasConversationHistory { get; init; }

    public bool NonInteractive { get; init; }

    public ConversationModeOverride Override { get; init; } = ConversationModeOverride.Auto;

    public ConversationExecutionMode? ExplicitMode { get; init; }
}

public sealed record ConversationCapabilitySnapshot
{
    public bool ChatEngineReady { get; init; } = true;
    public bool AgenticEngineReady { get; init; }
    public bool MemoryAvailable { get; init; }
    public bool WebSearchAllowed { get; init; }
    public bool BrowserAllowed { get; init; }
    public bool WorkspaceAvailable { get; init; }
    public bool McpToolsAvailable { get; init; }
    public bool ResearchAvailable { get; init; }
    public bool SubagentsAvailable { get; init; }

    public bool LocalOnly { get; init; }

    public bool CloudAllowed { get; init; }

    public bool ApprovalsEnabled { get; init; } = true;

    public bool HealthDegraded { get; init; }

    public static ConversationCapabilitySnapshot ChatOnlyFallback { get; } = new();
}

public sealed record ConversationExecutionPolicy
{
    public int MaxEscalationDepth { get; init; } = 2;
    public int MaxExecutionSteps { get; init; } = 8;
    public int MaxToolCalls { get; init; } = 10;
    public TimeSpan MaxExecutionTime { get; init; } = TimeSpan.FromMinutes(5);

    public bool AllowEscalation { get; init; } = true;

    public static ConversationExecutionPolicy Default { get; } = new();
}

public sealed record ConversationExecutionReason(string Code, string Detail = "");

public sealed record ConversationExecutionStep(
    int Order,
    ConversationExecutionMode Mode,
    string ReasonCode,
    string Description = "");

public sealed record ConversationExecutionPlan
{
    public string PlanId { get; init; } = "cv_" + Guid.NewGuid().ToString("N")[..8];
    public int Revision { get; init; }
    public string? PreviousPlanId { get; init; }

    public ConversationExecutionMode Mode { get; init; } = ConversationExecutionMode.DirectChat;

    public IReadOnlyList<ConversationExecutionMode> FallbackModes { get; init; } = Array.Empty<ConversationExecutionMode>();

    public IReadOnlyList<string> Sources { get; init; } = Array.Empty<string>();

    public string ModelRoute { get; init; } = "chat-engine";

    public IReadOnlyList<string> AllowedTools { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> ExpectedPermissions { get; init; } = Array.Empty<string>();

    public string ResourceEstimate { get; init; } = "minimal";

    public string LatencyClass { get; init; } = "fast";

    public string CostClass { get; init; } = "local-free";

    public bool CitationsRequired { get; init; }

    public string MemoryPolicy { get; init; } = "default-context";

    public string StopConditions { get; init; } = "";

    public IReadOnlyList<ConversationExecutionReason> Reasons { get; init; } = Array.Empty<ConversationExecutionReason>();

    public string Surface { get; init; } = "Chat";
    public string ConversationId { get; init; } = "default";
    public string? CorrelationId { get; init; }
    public string? TaskId { get; init; }
    public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;

    public string SimpleLabel => Mode switch
    {
        ConversationExecutionMode.DirectChat => "Answering",
        ConversationExecutionMode.ChatWithMemory => "Using memory",
        ConversationExecutionMode.ChatWithWebContext => "Checking current information",
        ConversationExecutionMode.AgenticTools => "Working with tools",
        ConversationExecutionMode.Research => "Researching",
        ConversationExecutionMode.SubagentCoordination => "Working with helpers",
        ConversationExecutionMode.ClarificationRequired => "Needs a quick clarification",
        ConversationExecutionMode.Blocked => "Blocked by your settings",
        _ => "Answering (limited mode)"
    };
}

public enum ConversationOutcome
{
    Completed = 0,
    ClarificationRequired = 1,
    Blocked = 2,
    PermissionDenied = 3,
    ApprovalRequired = 4,
    ModelUnavailable = 5,
    AdmissionRejected = 6,
    InsufficientEvidence = 7,
    Cancelled = 8,
    Failed = 9
}

public sealed record ConversationExecutionResult
{
    public ConversationOutcome Outcome { get; init; } = ConversationOutcome.Completed;
    public ConversationExecutionMode FinalMode { get; init; }
    public required ConversationExecutionPlan Plan { get; init; }

    public string FinalText { get; init; } = "";

    public IReadOnlyList<string> Citations { get; init; } = Array.Empty<string>();

    public IReadOnlyList<ConversationExecutionStep> Steps { get; init; } = Array.Empty<ConversationExecutionStep>();

    public string UserExplanation { get; init; } = "";

    public string? Error { get; init; }

    public int Revisions { get; init; }
    public double ElapsedMs { get; init; }

    public bool Succeeded => Outcome == ConversationOutcome.Completed;
}


public enum ConversationAdapterFailure
{
    None = 0,
    ToolUnavailable = 1,
    PermissionDenied = 2,
    ApprovalRequired = 3,
    ModelUnavailable = 4,
    AdmissionRejected = 5,
    InsufficientEvidence = 6,
    Cancelled = 7,
    Error = 8
}

public sealed record ConversationAdapterResult(
    bool Success,
    string FinalText,
    ConversationAdapterFailure Failure = ConversationAdapterFailure.None)
{
    public IReadOnlyList<string> Citations { get; init; } = Array.Empty<string>();
    public string Note { get; init; } = "";
}

public interface IConversationModeAdapter
{
    ConversationExecutionMode Mode { get; }
    Task<ConversationAdapterResult> ExecuteAsync(
        ConversationRequest request, ConversationExecutionPlan plan, CancellationToken cancellationToken);
}


public interface IConversationOrchestrator
{
    ConversationExecutionPlan Plan(ConversationRequest request);

    Task<ConversationExecutionResult> ExecuteAsync(
        ConversationRequest request, ConversationExecutionPlan? plan = null, CancellationToken cancellationToken = default);

    IReadOnlyList<ConversationExecutionPlan> RecentPlans(int max = 20);

    event Action? Changed;
}


public sealed record ConversationPlanCreated(string PlanId, ConversationExecutionMode Mode, string Surface, int ReasonCount) : DomainEvent
{
    public override string EventName => "conversation.plan.created";
    public override string Summary => $"Conversation plan {PlanId}: {Mode} ({Surface}; {ReasonCount} reason(s))";
}

public sealed record ConversationModeSelected(string PlanId, ConversationExecutionMode Mode, string TopReasonCode) : DomainEvent
{
    public override string EventName => "conversation.mode.selected";
    public override string Summary => $"Conversation mode {Mode} selected ({TopReasonCode})";
}

public sealed record ConversationPlanRevised(string PlanId, string PreviousPlanId, int Revision, ConversationExecutionMode Mode) : DomainEvent
{
    public override string EventName => "conversation.plan.revised";
    public override string Summary => $"Conversation plan revised (rev {Revision}): {Mode}";
}

public sealed record ConversationEscalated(string PlanId, ConversationExecutionMode From, ConversationExecutionMode To, string ReasonCode) : DomainEvent
{
    public override string EventName => "conversation.escalated";
    public override string Summary => $"Conversation escalated {From} → {To} ({ReasonCode})";
}

public sealed record ConversationFallbackUsed(string PlanId, ConversationExecutionMode Mode, string ReasonCode) : DomainEvent
{
    public override string EventName => "conversation.fallback.used";
    public override string Summary => $"Conversation fallback: {Mode} ({ReasonCode})";
}

public sealed record ConversationClarificationRequired(string PlanId, string ReasonCode) : DomainEvent
{
    public override string EventName => "conversation.clarification.required";
    public override string Summary => $"Conversation needs clarification ({ReasonCode})";
}

public sealed record ConversationExecutionCompleted(
    string PlanId, ConversationExecutionMode FinalMode, int Revisions, double ElapsedMs, string Surface) : DomainEvent
{
    public override string EventName => "conversation.execution.completed";
    public override string Summary => $"Conversation completed via {FinalMode} (rev {Revisions}; {ElapsedMs:0} ms; {Surface})";
}

public sealed record ConversationExecutionFailed(string PlanId, ConversationExecutionMode Mode, ConversationOutcome Outcome) : DomainEvent
{
    public override string EventName => "conversation.execution.failed";
    public override string Summary => $"Conversation failed in {Mode}: {Outcome}";
}

public sealed record ConversationExecutionCancelled(string PlanId, ConversationExecutionMode Mode) : DomainEvent
{
    public override string EventName => "conversation.execution.cancelled";
    public override string Summary => $"Conversation cancelled in {Mode}";
}
