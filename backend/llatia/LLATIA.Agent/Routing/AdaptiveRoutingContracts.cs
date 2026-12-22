using System.Text.Json.Nodes;
using LLATIA.Agent.Engine;
using LLATIA.Agent.Providers;

namespace LLATIA.Agent.Routing;

public enum AdaptiveRoutingObjective
{
    Balanced,
    LocalFirst,
    PrivacyLock,
    CostCap,
    QualityMax,
    Deadline,
}

public enum ProviderTaskKind
{
    Chat,
    Coding,
    Research,
    Vision,
    ToolUse,
}

public enum ProviderDataSensitivity
{
    Public,
    Internal,
    Confidential,
}

public sealed record AdaptiveRoutingPolicy
{
    public bool Enabled { get; init; }
    public AdaptiveRoutingObjective Objective { get; init; } = AdaptiveRoutingObjective.Balanced;
    public bool RequireLocalOnly { get; init; }
    public bool AllowCloudFallback { get; init; }
    public bool CloudFallbackWasExplicitlyAuthorized { get; init; }
    public decimal? CostCapUsd { get; init; }
    public int DeadlineMilliseconds { get; init; } = 30_000;
    public int MaxConcurrentLocalRequests { get; init; } = 1;
    public int MaxWarmLocalModels { get; init; } = 1;
}

public sealed record ProviderRoutingInput(
    ProviderTaskKind TaskKind,
    ProviderDataSensitivity Sensitivity,
    int EstimatedInputTokens,
    int EstimatedOutputTokens,
    bool RequiresTools,
    bool RequiresVision,
    bool RequiresReasoning,
    string SessionId,
    string TurnId);

public sealed record AdaptiveProviderCandidate(
    string Id,
    ProviderRuntimeRoute Route,
    IProviderRuntime Runtime,
    ModelMetadata Metadata,
    bool IsLocal,
    bool IsPrimary,
    double? EstimatedWeightVramGb = null,
    string? PolicyBlockReason = null);

public sealed record AdaptiveRouteRank(
    string CandidateId,
    string ProviderId,
    string Model,
    bool Eligible,
    double Score,
    string Reason);

public sealed record AdaptiveRouteDecision
{
    public required string DecisionId { get; init; }
    public bool IsSatisfied { get; init; }
    public string SelectedCandidateId { get; init; } = string.Empty;
    public string ProviderId { get; init; } = string.Empty;
    public string Model { get; init; } = string.Empty;
    public string DataBoundary { get; init; } = string.Empty;
    public string Reason { get; init; } = string.Empty;
    public decimal? EstimatedCostUsd { get; init; }
    public int EstimatedLatencyMilliseconds { get; init; }
    public bool CloudFallbackUsed { get; init; }
    public bool UserOverrideAvailable { get; init; } = true;
    public bool UserOverrideApplied { get; init; }
    public string OverrideCandidateId { get; init; } = string.Empty;
    public string SessionFingerprint { get; init; } = string.Empty;
    public string TurnFingerprint { get; init; } = string.Empty;
    public IReadOnlyList<AdaptiveRouteRank> RankedCandidates { get; init; } = [];
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
}

public enum AdaptiveRouteFeedbackKind
{
    Helpful,
    Incorrect,
}

public sealed record AdaptiveRouteFeedback(
    string FeedbackId,
    string DecisionId,
    string SelectedCandidateId,
    AdaptiveRouteFeedbackKind Kind,
    string ReplacementCandidateId,
    DateTimeOffset CreatedAt);

public sealed record ProviderHealthSnapshot(
    string CandidateId,
    double SuccessRate,
    int ConsecutiveFailures,
    double AverageLatencyMilliseconds,
    DateTimeOffset? RetryAfter);

public sealed record LocalModelResourceSnapshot(
    double? TotalVramGb,
    double SafetyMarginGb,
    double TrackedVramGb,
    string ResidentModel,
    int ActiveRequests)
{
    public int ResidentContextTokens { get; init; }
    public bool ResidentManagesMemory { get; init; }
}

public sealed record LocalRuntimeResourcePolicySnapshot(
    string Profile,
    int MaxConcurrentRequests,
    int MaxWarmModels,
    int ContextLimitTokens,
    int GpuOffloadPercent,
    double AdditionalVramReserveGb,
    double VramRoutingPenaltyPerGb,
    bool BackgroundWorkAllowed,
    string Reason)
{
    public static LocalRuntimeResourcePolicySnapshot Unrestricted { get; } = new(
        "performance",
        32,
        8,
        4_000_000,
        100,
        0,
        0,
        true,
        "no Desktop resource policy is attached");
}

public sealed record LocalModelAdmission(
    bool Allowed,
    double EstimatedRequestVramGb,
    double ProjectedVramGb,
    string Reason,
    bool IsWarm = false,
    bool WillQueue = false,
    double ScoreAdjustment = 0,
    string ResourceProfile = "performance");

public interface IProviderRoutingClassifier
{
    ValueTask<ProviderRoutingInput> ClassifyAsync(
        IReadOnlyList<ModelMessage> messages,
        IReadOnlyList<JsonObject>? tools,
        int estimatedOutputTokens,
        string sessionId,
        string turnId,
        CancellationToken cancellationToken = default);
}

public sealed class DeterministicProviderRoutingClassifier : IProviderRoutingClassifier
{
    public static DeterministicProviderRoutingClassifier Instance { get; } = new();

    private DeterministicProviderRoutingClassifier() { }

    public ValueTask<ProviderRoutingInput> ClassifyAsync(
        IReadOnlyList<ModelMessage> messages,
        IReadOnlyList<JsonObject>? tools,
        int estimatedOutputTokens,
        string sessionId,
        string turnId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(ProviderRoutingClassifier.Classify(
            messages,
            tools,
            estimatedOutputTokens,
            sessionId,
            turnId));
    }
}

public static class ProviderRoutingClassifier
{
    private static readonly string[] CodingTerms =
    [
        "code", "compile", "build", "debug", "refactor", "repository", "git", "class", "function",
        "代码", "编译", "构建", "调试", "重构", "仓库",
    ];

    private static readonly string[] ResearchTerms =
    [
        "research", "sources", "compare", "paper", "evidence", "survey",
        "研究", "来源", "对比", "论文", "证据",
    ];

    private static readonly string[] ConfidentialTerms =
    [
        "confidential", "private", "credential", "password", "secret", "patient", "medical", "ssn",
        "机密", "隐私", "凭据", "密码", "密钥", "患者", "病历", "身份证",
    ];

    public static ProviderRoutingInput Classify(
        IReadOnlyList<ModelMessage> messages,
        IReadOnlyList<JsonObject>? tools,
        int estimatedOutputTokens,
        string sessionId,
        string turnId)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var text = LatestUserText(messages);
        if (text.Length > 16_384)
        {
            text = text[..16_384];
        }

        var lower = text.ToLowerInvariant();
        var vision = lower.Contains("\"image", StringComparison.Ordinal)
                     || lower.Contains("data:image/", StringComparison.Ordinal)
                     || lower.Contains("screenshot", StringComparison.Ordinal)
                     || lower.Contains("截图", StringComparison.Ordinal);
        var sensitivity = ConfidentialTerms.Any(lower.Contains)
            ? ProviderDataSensitivity.Confidential
            : lower.Contains("internal", StringComparison.Ordinal)
              || lower.Contains("内部", StringComparison.Ordinal)
                ? ProviderDataSensitivity.Internal
                : ProviderDataSensitivity.Public;
        var taskKind = vision
            ? ProviderTaskKind.Vision
            : CodingTerms.Any(lower.Contains)
                ? ProviderTaskKind.Coding
                : ResearchTerms.Any(lower.Contains)
                    ? ProviderTaskKind.Research
                    : tools is { Count: > 0 }
                        ? ProviderTaskKind.ToolUse
                        : ProviderTaskKind.Chat;
        var estimatedInput = Math.Max(1, messages.Sum(message =>
            Math.Min(message.Content?.ToJsonString().Length ?? 0, 100_000)) / 4);
        return new ProviderRoutingInput(
            taskKind,
            sensitivity,
            estimatedInput,
            Math.Max(1, estimatedOutputTokens),
            RequiresTools: tools is { Count: > 0 },
            RequiresVision: vision,
            RequiresReasoning: taskKind is ProviderTaskKind.Coding or ProviderTaskKind.Research,
            sessionId,
            turnId);
    }

    public static string LatestUserText(IReadOnlyList<ModelMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var user = messages.LastOrDefault(message =>
            string.Equals(message.Role, "user", StringComparison.OrdinalIgnoreCase));
        return user?.Content?.ToJsonString() ?? string.Empty;
    }
}
