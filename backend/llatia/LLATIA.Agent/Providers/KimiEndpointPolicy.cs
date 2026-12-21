namespace LLATIA.Agent.Providers;

public static class KimiEndpointPolicy
{
    public const string CodingAnthropicBaseUrl = "https://api.kimi.com/coding";
    public const string CodingOpenAiBaseUrl = "https://api.kimi.com/coding/v1";
    public const string CodingBaseUrl = CodingAnthropicBaseUrl;
    public const int K3ContextWindow = 1_048_576;
    public const int K3CodingFallbackContextWindow = 262_144;
    public const int K3DefaultMaxOutputTokens = 131_072;

    private static readonly string[] PublicModels =
    [
        "kimi-k3",
        "kimi-k2.7-code",
        "kimi-k2.7-code-highspeed",
        "kimi-k2.6",
        "kimi-k2.5",
    ];

    private static readonly string[] CodingModels =
    [
        "k3",
        "kimi-for-coding",
        "kimi-for-coding-highspeed",
    ];

    public static bool IsKimiProvider(string? providerId)
    {
        var normalized = providerId?.Trim().ToLowerInvariant();
        return normalized is "kimi" or "kimi-coding" or "kimi-for-coding"
            or "moonshot" or "kimi-coding-cn" or "kimi-cn" or "moonshot-cn";
    }

    public static string ResolveRuntimeBaseUrl(
        string providerId,
        string resolvedBaseUrl,
        string? apiKey,
        bool hasExplicitBaseUrl)
    {
        if (!IsKimiProvider(providerId)
            || hasExplicitBaseUrl
            || string.IsNullOrEmpty(apiKey)
            || !apiKey.StartsWith("sk-kimi-", StringComparison.Ordinal))
        {
            return resolvedBaseUrl;
        }

        return CodingAnthropicBaseUrl;
    }

    public static ModelProviderApiMode ResolveApiMode(
        string providerId,
        string baseUrl,
        ModelProviderApiMode fallback)
    {
        if (!IsKimiProvider(providerId))
        {
            return fallback;
        }

        if (IsCodingAnthropicEndpoint(baseUrl))
        {
            return ModelProviderApiMode.AnthropicMessages;
        }

        return IsCodingOpenAiEndpoint(baseUrl)
            ? ModelProviderApiMode.ChatCompletions
            : fallback;
    }

    public static bool IsConfirmedCodingEndpoint(string? baseUrl)
        => IsCodingAnthropicEndpoint(baseUrl) || IsCodingOpenAiEndpoint(baseUrl);

    public static bool IsCodingAnthropicEndpoint(string? baseUrl)
        => IsExactCodingPath(baseUrl, "coding");

    public static bool IsCodingOpenAiEndpoint(string? baseUrl)
        => IsExactCodingPath(baseUrl, "coding/v1");

    private static bool IsExactCodingPath(string? baseUrl, string expectedPath)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
            || !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !uri.Host.Equals("api.kimi.com", StringComparison.OrdinalIgnoreCase)
            || (!uri.IsDefaultPort && uri.Port != 443)
            || uri.UserInfo.Length != 0
            || uri.Query.Length != 0
            || uri.Fragment.Length != 0)
        {
            return false;
        }

        var path = uri.GetComponents(UriComponents.Path, UriFormat.UriEscaped).TrimEnd('/');
        return path.Equals(expectedPath, StringComparison.Ordinal);
    }

    public static string ResolveModelsBaseUrl(string baseUrl)
    {
        var normalized = baseUrl.TrimEnd('/');
        if (!IsConfirmedCodingEndpoint(normalized))
        {
            return normalized;
        }

        var uri = new Uri(normalized, UriKind.Absolute);
        var path = uri.GetComponents(UriComponents.Path, UriFormat.UriEscaped).TrimEnd('/');
        return path.Equals("coding", StringComparison.Ordinal)
            ? CodingOpenAiBaseUrl
            : normalized;
    }

    public static IReadOnlyList<string> GetCuratedModels(string providerId, string? baseUrl)
    {
        if (!IsKimiProvider(providerId))
        {
            return [];
        }

        return IsConfirmedCodingEndpoint(baseUrl) ? CodingModels : PublicModels;
    }

    public static IReadOnlyList<string> FilterDiscoveredModels(
        string providerId,
        string baseUrl,
        IEnumerable<string> models)
    {
        ArgumentNullException.ThrowIfNull(models);
        var codingEndpoint = IsKimiProvider(providerId) && IsConfirmedCodingEndpoint(baseUrl);
        return models
            .Where(model => !string.IsNullOrWhiteSpace(model))
            .Where(model => codingEndpoint
                ? !PublicModels.Contains(model.Trim(), StringComparer.OrdinalIgnoreCase)
                : !CodingModels.Contains(model.Trim(), StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static bool IsK3Model(string? modelId)
        => IsPublicK3Model(modelId) || IsCodingK3Model(modelId);

    public static bool IsPublicK3Model(string? modelId)
        => NormalizeModelId(modelId).Equals("kimi-k3", StringComparison.OrdinalIgnoreCase);

    public static bool IsCodingK3Model(string? modelId)
        => NormalizeModelId(modelId).Equals("k3", StringComparison.OrdinalIgnoreCase);

    public static bool RequiresPreservedThinking(string? modelId)
    {
        var model = NormalizeModelId(modelId);
        return IsK3Model(model)
               || model.StartsWith("kimi-k2.7-code", StringComparison.OrdinalIgnoreCase)
               || model.Equals("kimi-for-coding", StringComparison.OrdinalIgnoreCase)
               || model.Equals("kimi-for-coding-highspeed", StringComparison.OrdinalIgnoreCase);
    }

    public static string? NormalizeK3Effort(string? effort)
        => effort?.Trim().ToLowerInvariant() switch
        {
            "minimal" or "low" => "low",
            "medium" or "high" => "high",
            "xhigh" or "max" or "ultra" => "max",
            _ => null,
        };

    public static string ResolveEndpointModelId(
        string providerId,
        string? baseUrl,
        string modelId)
        => IsKimiProvider(providerId)
           && IsConfirmedCodingEndpoint(baseUrl)
           && IsPublicK3Model(modelId)
            ? "k3"
            : modelId;

    public static int? ResolveEndpointScopedContextWindow(
        string providerId,
        string modelId,
        string? baseUrl)
    {
        if (!IsKimiProvider(providerId) || !IsPublicK3Model(modelId))
        {
            return null;
        }

        return IsConfirmedCodingEndpoint(baseUrl)
            ? K3CodingFallbackContextWindow
            : K3ContextWindow;
    }

    private static string NormalizeModelId(string? modelId)
    {
        var normalized = modelId?.Trim() ?? string.Empty;
        var slash = normalized.LastIndexOf('/');
        return slash >= 0 && slash + 1 < normalized.Length
            ? normalized[(slash + 1)..]
            : normalized;
    }
}
