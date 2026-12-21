namespace LLATIA.Agent.Providers;

public sealed record ModelReasoningCapabilities(
    bool SupportsReasoning,
    IReadOnlyList<string> SupportedEfforts,
    bool RequiresReasoning = false)
{
    public static ModelReasoningCapabilities None { get; } = new(false, []);

    public static ModelReasoningCapabilities Toggle { get; } = new(true, []);

    public bool SupportsEffortSelection => SupportedEfforts.Count > 0;
}

public static class ModelReasoningCapabilityResolver
{
    private static readonly string[] ExtendedReasoningEfforts =
        ["minimal", "low", "medium", "high", "xhigh", "max", "ultra"];

    private static readonly string[] OpenAiEfforts =
        ["minimal", "low", "medium", "high", "xhigh", "max"];

    private static readonly string[] AnthropicEfforts =
        ["low", "medium", "high", "xhigh", "max"];

    private static readonly string[] DeepSeekEfforts =
        ["low", "medium", "high", "max"];

    public static ModelReasoningCapabilities Resolve(
        string providerId,
        string model,
        bool supportsReasoning)
    {
        var provider = ProviderCatalog.Normalize(providerId ?? string.Empty);
        if (LocalLlamaRoute.IsPreset(providerId))
        {
            return ModelReasoningCapabilities.Toggle;
        }

        var isKimiFamily = provider is "kimi-coding" or "kimi-coding-cn";
        var isGlm53Route = provider is "zai" or "openrouter" or "nous"
                           && IsGlm53(model);
        if (!supportsReasoning && !isKimiFamily && !isGlm53Route)
        {
            return ModelReasoningCapabilities.None;
        }

        if (provider == "anthropic"
            && model.Contains("haiku", StringComparison.OrdinalIgnoreCase))
        {
            return ModelReasoningCapabilities.None;
        }

        if (provider == "qwen" || IsQwenLocalRoute(providerId ?? string.Empty, model))
        {
            return ModelReasoningCapabilities.Toggle;
        }

        if (isKimiFamily)
        {
            if (KimiEndpointPolicy.IsK3Model(model))
            {
                return new ModelReasoningCapabilities(
                    SupportsReasoning: true,
                    SupportedEfforts: ["max", "high", "low"],
                    RequiresReasoning: true);
            }

            return KimiEndpointPolicy.RequiresPreservedThinking(model)
                ? new ModelReasoningCapabilities(true, [], RequiresReasoning: true)
                : ModelReasoningCapabilities.Toggle;
        }

        if (isGlm53Route)
        {
            return new ModelReasoningCapabilities(
                SupportsReasoning: true,
                SupportedEfforts: ["max", "high", "low"],
                RequiresReasoning: true);
        }

        var efforts = provider switch
        {
            "openai-api" or "openai-codex" or "xai" => OpenAiEfforts,
            "anthropic" => AnthropicEfforts,
            "openrouter" or "nous" => ExtendedReasoningEfforts,
            "deepseek" => DeepSeekEfforts,
            "zai" when IsGlm52(model) => ["high", "max"],
            "ollama-cloud" => ["low", "medium", "high", "max"],
            _ => [],
        };

        return efforts.Length > 0
            ? new ModelReasoningCapabilities(true, efforts)
            : provider == "zai"
                ? ModelReasoningCapabilities.Toggle
                : ModelReasoningCapabilities.None;
    }

    public static bool LooksReasoningCapable(string model)
    {
        var value = model ?? string.Empty;
        return value.Contains("gpt-5", StringComparison.OrdinalIgnoreCase)
               || value.Contains("codex", StringComparison.OrdinalIgnoreCase)
               || value.Contains("claude", StringComparison.OrdinalIgnoreCase)
               || value.Contains("reason", StringComparison.OrdinalIgnoreCase)
               || value.Contains("thinking", StringComparison.OrdinalIgnoreCase)
               || value.Contains("gemini-3", StringComparison.OrdinalIgnoreCase)
               || value.Contains("glm-5", StringComparison.OrdinalIgnoreCase)
               || value.Contains("qwen3", StringComparison.OrdinalIgnoreCase)
               || value.Contains("deepseek-v4", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsQwenLocalRoute(string providerId, string model)
    {
        var provider = providerId?.Trim().ToLowerInvariant() ?? string.Empty;
        return (provider is "vllm" or "sglang"
                || provider.Contains("vllm", StringComparison.Ordinal)
                || provider.Contains("sglang", StringComparison.Ordinal))
               && model.Contains("qwen", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsGlm52(string model)
        => model.Contains("glm-5.2", StringComparison.OrdinalIgnoreCase)
           || model.Contains("glm-5-2", StringComparison.OrdinalIgnoreCase)
           || model.Contains("glm-5p2", StringComparison.OrdinalIgnoreCase);

    private static bool IsGlm53(string model)
        => model.Contains("glm-5.3", StringComparison.OrdinalIgnoreCase)
           || model.Contains("glm-5-3", StringComparison.OrdinalIgnoreCase)
           || model.Contains("glm-5p3", StringComparison.OrdinalIgnoreCase);
}
