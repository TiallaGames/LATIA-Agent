
using System;
using System.Collections.Generic;
using System.IO;
using LLATIA.Core.Agents;
using LLATIA.Core.Ai.Providers;
using LLATIA.Core.Memory;

namespace LLATIA.Core.Ai.Routing;

public sealed class ModelEndpointRegistry : IModelEndpointRegistry
{
    private readonly Func<IAiEngine?>? _chatEngine;
    private readonly Func<IAiEngine?>? _agenticEngine;
    private readonly IEmbeddingProvider? _embeddings;
    private readonly Func<ModelRoutePolicy>? _policy;
    private readonly bool _sharedWeights;
    private readonly IAiProviderRegistry? _providers;

    public ModelEndpointRegistry(
        Func<IAiEngine?>? chatEngine = null,
        Func<IAiEngine?>? agenticEngine = null,
        IEmbeddingProvider? embeddings = null,
        Func<ModelRoutePolicy>? policy = null,
        bool sharedWeights = true,
        IAiProviderRegistry? providers = null)
    {
        _chatEngine = chatEngine;
        _agenticEngine = agenticEngine;
        _embeddings = embeddings;
        _policy = policy;
        _sharedWeights = sharedWeights;
        _providers = providers;
    }

    public IReadOnlyList<ModelEndpointDescriptor> Endpoints
    {
        get
        {
            var list = new List<ModelEndpointDescriptor>(4);
            var chat = Try(_chatEngine);

            if (chat is { Kind: AiEngineKind.Local })
            {
                var caps = ModelCapability.Chat | ModelCapability.Streaming | ModelCapability.Local | ModelCapability.ToolsPromptFallback;
                if (_sharedWeights) caps |= ModelCapability.SharedWeights | ModelCapability.SeparateContext;
                list.Add(new ModelEndpointDescriptor
                {
                    Id = ModelEndpointIds.LocalChat,
                    DisplayName = "Local chat model (llama.cpp)",
                    Provider = "llamasharp",
                    ModelId = SafeModelName(chat.ModelId),
                    Capabilities = caps,
                    IsLocal = true,
                    IsAvailable = chat.IsReady,
                    LatencyClass = ModelLatencyClass.Balanced,
                    CostClass = ModelCostClass.Free,
                    RedactedDetail = chat.IsReady ? "loaded" : "not loaded",
                });
            }
            else
            {
                list.Add(new ModelEndpointDescriptor
                {
                    Id = ModelEndpointIds.LocalChat,
                    DisplayName = "Local chat model (llama.cpp)",
                    Provider = "llamasharp",
                    ModelId = "(no model loaded)",
                    Capabilities = ModelCapability.Chat | ModelCapability.Streaming | ModelCapability.Local | ModelCapability.ToolsPromptFallback,
                    IsLocal = true,
                    IsAvailable = false,
                    LatencyClass = ModelLatencyClass.Balanced,
                    CostClass = ModelCostClass.Free,
                    RedactedDetail = "no local model loaded",
                });
            }

            if (chat is { Kind: AiEngineKind.Cloud })
            {
                list.Add(new ModelEndpointDescriptor
                {
                    Id = ModelEndpointIds.CloudChat,
                    DisplayName = "Cloud chat (OpenAI-compatible)",
                    Provider = "openai-compatible",
                    ModelId = SafeModelName(chat.ModelId),
                    Capabilities = ModelCapability.Chat | ModelCapability.Streaming | ModelCapability.Cloud,
                    IsLocal = false,
                    IsAvailable = chat.IsReady,
                    LatencyClass = ModelLatencyClass.Unknown,
                    CostClass = ModelCostClass.Unknown,
                    RedactedDetail = "active cloud engine",
                });
            }
            else if (_policy is not null && !string.IsNullOrEmpty(Try(_policy)?.DefaultCloudEndpointId))
            {
                list.Add(new ModelEndpointDescriptor
                {
                    Id = ModelEndpointIds.CloudChat,
                    DisplayName = "Cloud chat (declared, not active)",
                    Provider = "openai-compatible",
                    ModelId = "(not active)",
                    Capabilities = ModelCapability.Chat | ModelCapability.Streaming | ModelCapability.Cloud,
                    IsLocal = false,
                    IsAvailable = false,
                    LatencyClass = ModelLatencyClass.Unknown,
                    CostClass = ModelCostClass.Unknown,
                    RedactedDetail = "declared in policy; the cloud engine is not the active engine",
                });
            }

            var agentic = Try(_agenticEngine);
            if (agentic is not null)
            {
                var caps = ModelCapability.Chat | ModelCapability.Local | ModelCapability.ToolsPromptFallback | ModelCapability.SeparateContext;
                if (_sharedWeights) caps |= ModelCapability.SharedWeights;
                list.Add(new ModelEndpointDescriptor
                {
                    Id = ModelEndpointIds.AgenticLoop,
                    DisplayName = "Agentic ReAct loop",
                    Provider = "agentic-react",
                    ModelId = SafeModelName(agentic.ModelId),
                    Capabilities = caps,
                    IsLocal = true,
                    IsAvailable = agentic.IsReady,
                    LatencyClass = ModelLatencyClass.Slow,
                    CostClass = ModelCostClass.Free,
                    RedactedDetail = agentic.IsReady ? "ready (borrows the loaded model)" : "requires a loaded model",
                });
            }

            if (_embeddings is not null)
            {
                bool avail; string mid;
                try { avail = _embeddings.IsAvailable; mid = _embeddings.ModelId; } catch { avail = false; mid = "(error)"; }
                list.Add(new ModelEndpointDescriptor
                {
                    Id = ModelEndpointIds.EmbeddingLocal,
                    DisplayName = "Local embedding model",
                    Provider = "gguf-embedding",
                    ModelId = SafeModelName(mid),
                    Capabilities = ModelCapability.Embeddings | ModelCapability.Local,
                    IsLocal = true,
                    IsAvailable = avail,
                    LatencyClass = ModelLatencyClass.Fast,
                    CostClass = ModelCostClass.Free,
                    RedactedDetail = avail ? "embedding model resident" : "no embedding model resident",
                });
            }

            if (_providers is not null)
            {
                try
                {
                    foreach (var p in _providers.Descriptors)
                    {
                        list.Add(new ModelEndpointDescriptor
                        {
                            Id = "provider:" + p.Id.Value,
                            DisplayName = p.DisplayName,
                            Provider = p.Kind.ToString(),
                            ModelId = string.IsNullOrEmpty(p.ModelId) ? "(not set)" : p.ModelId,
                            Capabilities = MapProviderCapabilities(p),
                            IsLocal = p.IsLocal,
                            IsAvailable = p.Enabled && p.Implemented &&
                                          p.Status is AiProviderStatus.Configured or AiProviderStatus.Validated,
                            LatencyClass = ModelLatencyClass.Unknown,
                            CostClass = p.IsLocal ? ModelCostClass.Free : ModelCostClass.Unknown,
                            RedactedDetail = $"{p.Status} · {p.RedactedBaseUrl}",
                        });
                    }
                }
                catch {                                                         }
            }

            return list;
        }
    }

    private static ModelCapability MapProviderCapabilities(AiProviderDescriptor p)
    {
        var c = ModelCapability.None;
        var a = p.Capabilities;
        if (a.HasFlag(AiProviderCapabilities.Chat)) c |= ModelCapability.Chat;
        if (a.HasFlag(AiProviderCapabilities.Streaming)) c |= ModelCapability.Streaming;
        if (a.HasFlag(AiProviderCapabilities.ToolsNative)) c |= ModelCapability.ToolsNative;
        if (a.HasFlag(AiProviderCapabilities.ToolsPromptFallback)) c |= ModelCapability.ToolsPromptFallback;
        if (a.HasFlag(AiProviderCapabilities.JsonMode)) c |= ModelCapability.SupportsJsonMode;
        if (a.HasFlag(AiProviderCapabilities.Embeddings)) c |= ModelCapability.Embeddings;
        if (a.HasFlag(AiProviderCapabilities.Vision)) c |= ModelCapability.Vision;
        if (a.HasFlag(AiProviderCapabilities.Audio)) c |= ModelCapability.AudioInput;
        if (a.HasFlag(AiProviderCapabilities.Code)) c |= ModelCapability.Code;
        if (a.HasFlag(AiProviderCapabilities.LongContext)) c |= ModelCapability.LongContext;
        c |= p.IsLocal ? ModelCapability.Local : ModelCapability.Cloud;
        return c;
    }

    public ModelEndpointDescriptor? Get(string endpointId)
    {
        if (string.IsNullOrWhiteSpace(endpointId)) return null;
        foreach (var e in Endpoints)
            if (string.Equals(e.Id, endpointId, StringComparison.OrdinalIgnoreCase)) return e;
        return null;
    }

    private static string SafeModelName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "(unknown)";
        var name = raw!;
        try { if (name.Contains('/') || name.Contains('\\')) name = Path.GetFileName(name); } catch { }
        return SecretRedactor.Redact(name);
    }

    private static T? Try<T>(Func<T?>? f) where T : class
    {
        if (f is null) return null;
        try { return f(); } catch { return null; }
    }
}
