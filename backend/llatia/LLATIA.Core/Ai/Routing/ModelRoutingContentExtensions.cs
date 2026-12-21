
using System.Collections.Generic;
using System.Linq;

namespace LLATIA.Core.Ai.Routing;

public static class ModelRoutingContentExtensions
{
    public static ModelCapability RequiredCapabilitiesFor(IReadOnlyList<AiContentPart>? parts)
    {
        var caps = ModelCapability.None;
        if (parts is not { Count: > 0 }) return caps;
        if (AiContentParts.HasImage(parts)) caps |= ModelCapability.Vision;
        if (AiContentParts.HasAudio(parts)) caps |= ModelCapability.AudioInput;
        return caps;
    }

    public static ModelCapability RequiredCapabilitiesFor(IReadOnlyList<ChatMessage> messages)
    {
        var caps = ModelCapability.None;
        if (messages is not { Count: > 0 }) return caps;
        foreach (var m in messages)
            caps |= RequiredCapabilitiesFor(m.ContentParts);
        return caps;
    }

    public static ModelRouteRequest ForContent(ModelRouteKind kind, IReadOnlyList<ChatMessage> messages,
        string? correlationId = null, bool requireLocalOnly = false) => new()
    {
        Kind = kind,
        RequiredCapabilities = RequiredCapabilitiesFor(messages),
        RequireLocalOnly = requireLocalOnly,
        CorrelationId = correlationId,
    };
}
