
using System;
using System.Collections.Generic;
using System.Linq;

namespace LLATIA.Core.Ai.Routing;

public enum ModelRouteKind
{
    Chat,
    AgentPlanning,
    ToolSynthesis,
    Summarization,
    MemoryExtraction,
    Embedding,
    EmotionClassification,
    Code,
    Vision,
    Audio,
    LocalApi
}

[Flags]
public enum ModelCapability
{
    None = 0,
    Chat = 1 << 0,
    Streaming = 1 << 1,
    ToolsNative = 1 << 2,
    ToolsPromptFallback = 1 << 3,
    Embeddings = 1 << 4,
    Vision = 1 << 5,
    AudioInput = 1 << 6,
    Code = 1 << 7,
    LongContext = 1 << 8,
    Local = 1 << 9,
    Cloud = 1 << 10,
    SharedWeights = 1 << 11,
    SeparateContext = 1 << 12,
    SupportsJsonMode = 1 << 13
}

public enum ModelRouteAvailability { Local, Cloud, Unavailable }

public enum ModelLatencyPreference { Fast, Balanced, Quality }

public enum ModelRoutingObjective { Balanced, LocalFirst, PrivacyLock, CostCap, QualityMax, Deadline }

public enum ModelLatencyClass { Unknown, Fast, Balanced, Slow }

public enum ModelCostClass { Unknown, Free, Low, Medium, High }

public sealed record ModelEndpointDescriptor
{
    public required string Id { get; init; }
    public string DisplayName { get; init; } = "";
    public string Provider { get; init; } = "";
    public string ModelId { get; init; } = "";
    public ModelCapability Capabilities { get; init; } = ModelCapability.None;
    public bool IsLocal { get; init; } = true;
    public bool IsAvailable { get; init; }
    public ModelLatencyClass LatencyClass { get; init; } = ModelLatencyClass.Unknown;
    public ModelCostClass CostClass { get; init; } = ModelCostClass.Unknown;
    public string RedactedDetail { get; init; } = "";
}

public sealed record ModelRouteProfile
{
    public ModelRouteKind Kind { get; init; } = ModelRouteKind.Chat;
    public string? PreferredEndpointId { get; init; }
    public ModelCapability RequiredCapabilities { get; init; } = ModelCapability.None;
}

public sealed record ModelRoutePolicy
{
    public bool Enabled { get; init; }
    public string DefaultLocalEndpointId { get; init; } = ModelEndpointIds.LocalChat;
    public string DefaultCloudEndpointId { get; init; } = "";
    public string SmallFastEndpointId { get; init; } = "";
    public string EmbeddingEndpointId { get; init; } = ModelEndpointIds.EmbeddingLocal;
    public IReadOnlyList<ModelRouteProfile> Profiles { get; init; } = Array.Empty<ModelRouteProfile>();
    public IReadOnlyList<string> FallbackOrder { get; init; } = Array.Empty<string>();
    public bool AllowCloudFallback { get; init; }
    public bool RequireLocalOnly { get; init; }
    public ModelLatencyPreference LatencyPreference { get; init; } = ModelLatencyPreference.Balanced;
    public ModelRoutingObjective Objective { get; init; } = ModelRoutingObjective.Balanced;
    public decimal? CostCapUsd { get; init; }
    public int DeadlineMilliseconds { get; init; } = 30_000;
    public int MaxConcurrentLocalRequests { get; init; } = 1;
    public int MaxWarmLocalModels { get; init; } = 1;

    public static ModelRoutePolicy Default { get; } = new();

    public ModelRoutePolicy Normalized() => this with
    {
        DefaultLocalEndpointId = string.IsNullOrWhiteSpace(DefaultLocalEndpointId) ? ModelEndpointIds.LocalChat : DefaultLocalEndpointId.Trim(),
        DefaultCloudEndpointId = DefaultCloudEndpointId?.Trim() ?? "",
        SmallFastEndpointId = SmallFastEndpointId?.Trim() ?? "",
        EmbeddingEndpointId = string.IsNullOrWhiteSpace(EmbeddingEndpointId) ? ModelEndpointIds.EmbeddingLocal : EmbeddingEndpointId.Trim(),
        Profiles = Profiles ?? Array.Empty<ModelRouteProfile>(),
        FallbackOrder = FallbackOrder ?? Array.Empty<string>(),
        CostCapUsd = CostCapUsd is > 0 ? decimal.Min(CostCapUsd.Value, 1_000m) : null,
        DeadlineMilliseconds = Math.Clamp(DeadlineMilliseconds, 250, 600_000),
        MaxConcurrentLocalRequests = Math.Clamp(MaxConcurrentLocalRequests, 1, 32),
        MaxWarmLocalModels = Math.Clamp(MaxWarmLocalModels, 1, 8),
    };

    public string Summary =>
        $"{(Enabled ? "enabled" : "disabled (built-in defaults)")} · objective:{Objective} · latency:{LatencyPreference} · "
        + $"cloud-fallback:{(AllowCloudFallback ? "on" : "off")} · local-only:{(RequireLocalOnly ? "on" : "off")} · "
        + $"deadline:{DeadlineMilliseconds}ms · local:{MaxConcurrentLocalRequests} active/{MaxWarmLocalModels} warm";
}

public sealed record ModelRouteRequest
{
    public ModelRouteKind Kind { get; init; } = ModelRouteKind.Chat;
    public ModelCapability RequiredCapabilities { get; init; } = ModelCapability.None;
    public bool RequireLocalOnly { get; init; }
    public string? PreferredEndpointId { get; init; }
    public string? CorrelationId { get; init; }
    public string? TaskId { get; init; }
    public string Hint { get; init; } = "";

    public static ModelRouteRequest For(ModelRouteKind kind, string? correlationId = null, string? taskId = null) =>
        new() { Kind = kind, CorrelationId = correlationId, TaskId = taskId };
}

public sealed record ModelRouteDecision
{
    public ModelRouteKind Kind { get; init; }
    public string EndpointId { get; init; } = "";
    public string Provider { get; init; } = "";
    public string ModelId { get; init; } = "";
    public ModelRouteAvailability Availability { get; init; } = ModelRouteAvailability.Unavailable;
    public string Reason { get; init; } = "";
    public IReadOnlyList<string> FallbackChain { get; init; } = Array.Empty<string>();
    public bool FallbackUsed { get; init; }
    public ModelCapability Capabilities { get; init; } = ModelCapability.None;
    public ModelLatencyClass LatencyClass { get; init; } = ModelLatencyClass.Unknown;
    public ModelCostClass CostClass { get; init; } = ModelCostClass.Unknown;

    public bool IsSatisfied => Availability != ModelRouteAvailability.Unavailable;

    public static ModelRouteDecision Unavailable(ModelRouteKind kind, string reason, IReadOnlyList<string>? chain = null) =>
        new() { Kind = kind, Reason = reason, Availability = ModelRouteAvailability.Unavailable, FallbackChain = chain ?? Array.Empty<string>() };
}

public static class ModelEndpointIds
{
    public const string LocalChat = "local-chat";
    public const string CloudChat = "cloud-chat";
    public const string AgenticLoop = "agentic-loop";
    public const string EmbeddingLocal = "embedding-local";
}
