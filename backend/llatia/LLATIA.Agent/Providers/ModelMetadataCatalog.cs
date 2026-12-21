using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLATIA.Agent.Config;

namespace LLATIA.Agent.Providers;

public enum ModelMetadataSource
{
    LocalCache,
    BuiltInSnapshot,
    ConservativeDefault,
}

public sealed record ModelPricing(
    decimal? InputCostPerMillion,
    decimal? OutputCostPerMillion,
    decimal? CacheReadCostPerMillion,
    decimal? CacheWriteCostPerMillion,
    decimal? ReasoningCostPerMillion = null,
    string Source = "provider_models_api",
    string PricingVersion = "models.dev/api.json");

public sealed record ModelMetadata(
    string ProviderId,
    string ModelId,
    int ContextWindow,
    int MaxOutputTokens,
    bool SupportsTools,
    bool SupportsVision,
    bool SupportsReasoning,
    string ModelFamily,
    ModelMetadataSource Source,
    ModelPricing? Pricing = null);

public sealed record ModelMetadataRefreshResult(
    bool Updated,
    bool UsedExistingCache,
    int ProviderCount,
    int ModelCount,
    string? FailureKind = null);

public sealed class ModelMetadataCatalog
{
    public const int DefaultFallbackContext = 256_000;
    public const int MinimumContextLength = 64_000;
    public const int DefaultMaxOutputTokens = 8_192;
    public const int MaximumCatalogBytes = 64 * 1024 * 1024;

    public static readonly Uri DefaultCatalogUri = new("https://models.dev/api.json");
    public static readonly TimeSpan CacheTimeToLive = TimeSpan.FromHours(1);
    public static readonly TimeSpan NetworkTimeout = TimeSpan.FromSeconds(15);

    private static readonly HttpClient SharedHttpClient = new(
        new FailClosedNetworkHandler(),
        disposeHandler: true);

    private static readonly IReadOnlyDictionary<string, string> ProviderToModelsDev
        = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["openrouter"] = "openrouter",
            ["novita"] = "novita-ai",
            ["anthropic"] = "anthropic",
            ["openai"] = "openai",
            ["openai-api"] = "openai",
            ["openai-codex"] = "openai",
            ["zai"] = "zai",
            ["kimi"] = "kimi-for-coding",
            ["kimi-coding"] = "kimi-for-coding",
            ["moonshot"] = "kimi-for-coding",
            ["stepfun"] = "stepfun",
            ["kimi-coding-cn"] = "kimi-for-coding",
            ["minimax"] = "minimax",
            ["minimax-oauth"] = "minimax",
            ["minimax-cn"] = "minimax-cn",
            ["deepseek"] = "deepseek",
            ["alibaba"] = "alibaba",
            ["qwen"] = "alibaba",
            ["dashscope"] = "alibaba",
            ["tongyi"] = "alibaba",
            ["copilot"] = "github-copilot",
            ["opencode-zen"] = "opencode",
            ["opencode-go"] = "opencode-go",
            ["gemini"] = "google",
            ["google"] = "google",
            ["kilocode"] = "kilo",
            ["fireworks"] = "fireworks-ai",
            ["huggingface"] = "huggingface",
            ["xai"] = "xai",
            ["xai-oauth"] = "xai",
            ["grok"] = "xai",
            ["x-ai"] = "xai",
            ["x.ai"] = "xai",
            ["nvidia"] = "nvidia",
            ["xiaomi"] = "xiaomi",
            ["groq"] = "groq",
            ["mistral"] = "mistral",
            ["togetherai"] = "togetherai",
            ["perplexity"] = "perplexity",
            ["cohere"] = "cohere",
            ["ollama-cloud"] = "ollama-cloud",
        };

    private static readonly IReadOnlyDictionary<string, ModelMetadata> BuiltInSnapshot
        = new Dictionary<string, ModelMetadata>(StringComparer.OrdinalIgnoreCase)
        {
            [Key("openrouter", "anthropic/claude-sonnet-5")] = new(
                "openrouter", "anthropic/claude-sonnet-5", 1_000_000, 64_000,
                SupportsTools: true, SupportsVision: true, SupportsReasoning: true,
                "claude-sonnet", ModelMetadataSource.BuiltInSnapshot),
            [Key("openrouter", "anthropic/claude-opus-4.6")] = new(
                "openrouter", "anthropic/claude-opus-4.6", 1_000_000, 128_000,
                SupportsTools: true, SupportsVision: true, SupportsReasoning: true,
                "claude-opus", ModelMetadataSource.BuiltInSnapshot),
            [Key("openrouter", "qwen/qwen3.8-max")] = new(
                "openrouter", "qwen/qwen3.8-max", 1_000_000, 131_072,
                SupportsTools: true, SupportsVision: true, SupportsReasoning: true,
                "qwen3.8", ModelMetadataSource.BuiltInSnapshot),
            [Key("openrouter", "qwen/qwen3.8-flash")] = new(
                "openrouter", "qwen/qwen3.8-flash", 1_000_000, 131_072,
                SupportsTools: true, SupportsVision: true, SupportsReasoning: true,
                "qwen3.8", ModelMetadataSource.BuiltInSnapshot),
            [Key("openrouter", "thinkingmachines/inkling:free")] = new(
                "openrouter", "thinkingmachines/inkling:free", 1_048_576, 131_072,
                SupportsTools: true, SupportsVision: false, SupportsReasoning: true,
                "inkling", ModelMetadataSource.BuiltInSnapshot),
            [Key("openrouter", "thinkingmachines/inkling-small:free")] = new(
                "openrouter", "thinkingmachines/inkling-small:free", 1_048_576, 131_072,
                SupportsTools: true, SupportsVision: false, SupportsReasoning: true,
                "inkling", ModelMetadataSource.BuiltInSnapshot),
            [Key("openrouter", "minimax/minimax-m3")] = new(
                "openrouter", "minimax/minimax-m3", 1_000_000, 131_072,
                SupportsTools: true, SupportsVision: false, SupportsReasoning: false,
                "minimax-m3", ModelMetadataSource.BuiltInSnapshot),
            [Key("openrouter", "minimax/minimax-m3:free")] = new(
                "openrouter", "minimax/minimax-m3:free", 1_000_000, 131_072,
                SupportsTools: true, SupportsVision: false, SupportsReasoning: false,
                "minimax-m3", ModelMetadataSource.BuiltInSnapshot),
            [Key("nous", "qwen/qwen3.8-max")] = new(
                "nous", "qwen/qwen3.8-max", 1_000_000, 131_072,
                SupportsTools: true, SupportsVision: true, SupportsReasoning: true,
                "qwen3.8", ModelMetadataSource.BuiltInSnapshot),
            [Key("nous", "qwen/qwen3.8-flash")] = new(
                "nous", "qwen/qwen3.8-flash", 1_000_000, 131_072,
                SupportsTools: true, SupportsVision: true, SupportsReasoning: true,
                "qwen3.8", ModelMetadataSource.BuiltInSnapshot),
            [Key("openrouter", "z-ai/glm-5.3")] = new(
                "openrouter", "z-ai/glm-5.3", 1_000_000, 131_072,
                SupportsTools: true, SupportsVision: false, SupportsReasoning: true,
                "glm-5.3", ModelMetadataSource.BuiltInSnapshot),
            [Key("openrouter", "z-ai/glm-5.3-flash")] = new(
                "openrouter", "z-ai/glm-5.3-flash", 1_000_000, 131_072,
                SupportsTools: true, SupportsVision: true, SupportsReasoning: true,
                "glm-5.3", ModelMetadataSource.BuiltInSnapshot),
            [Key("nous", "z-ai/glm-5.3")] = new(
                "nous", "z-ai/glm-5.3", 1_000_000, 131_072,
                SupportsTools: true, SupportsVision: false, SupportsReasoning: true,
                "glm-5.3", ModelMetadataSource.BuiltInSnapshot),
            [Key("nous", "z-ai/glm-5.3-flash")] = new(
                "nous", "z-ai/glm-5.3-flash", 1_000_000, 131_072,
                SupportsTools: true, SupportsVision: true, SupportsReasoning: true,
                "glm-5.3", ModelMetadataSource.BuiltInSnapshot),
            [Key("zai", "glm-5.3")] = new(
                "zai", "glm-5.3", 1_000_000, 131_072,
                SupportsTools: true, SupportsVision: false, SupportsReasoning: true,
                "glm-5.3", ModelMetadataSource.BuiltInSnapshot),
            [Key("zai", "glm-5.3-flash")] = new(
                "zai", "glm-5.3-flash", 1_000_000, 131_072,
                SupportsTools: true, SupportsVision: true, SupportsReasoning: true,
                "glm-5.3", ModelMetadataSource.BuiltInSnapshot),
            [Key("anthropic", "claude-sonnet-5")] = new(
                "anthropic", "claude-sonnet-5", 1_000_000, 64_000,
                SupportsTools: true, SupportsVision: true, SupportsReasoning: true,
                "claude-sonnet", ModelMetadataSource.BuiltInSnapshot),
            [Key("anthropic", "claude-opus-4-6")] = new(
                "anthropic", "claude-opus-4-6", 1_000_000, 128_000,
                SupportsTools: true, SupportsVision: true, SupportsReasoning: true,
                "claude-opus", ModelMetadataSource.BuiltInSnapshot),
            [Key("anthropic", "claude-sonnet-4-6")] = new(
                "anthropic", "claude-sonnet-4-6", 1_000_000, 64_000,
                SupportsTools: true, SupportsVision: true, SupportsReasoning: true,
                "claude-sonnet", ModelMetadataSource.BuiltInSnapshot),
            [Key("openai", "gpt-5.4")] = new(
                "openai", "gpt-5.4", 1_050_000, 128_000,
                SupportsTools: true, SupportsVision: true, SupportsReasoning: true,
                "gpt-5", ModelMetadataSource.BuiltInSnapshot),
            [Key("alibaba", "qwen3.7-plus")] = new(
                "alibaba", "qwen3.7-plus", 1_048_576, 32_768,
                SupportsTools: true, SupportsVision: false, SupportsReasoning: true,
                "qwen3", ModelMetadataSource.BuiltInSnapshot),
            [Key("alibaba", "qwen3.8-flash")] = new(
                "alibaba", "qwen3.8-flash", 1_000_000, 131_072,
                SupportsTools: true, SupportsVision: true, SupportsReasoning: true,
                "qwen3.8", ModelMetadataSource.BuiltInSnapshot),
            [Key("alibaba", "qwen3.7-max")] = new(
                "alibaba", "qwen3.7-max", 262_144, 32_768,
                SupportsTools: true, SupportsVision: false, SupportsReasoning: true,
                "qwen3", ModelMetadataSource.BuiltInSnapshot),
            [Key("alibaba", "qwen3-max-2026-01-23")] = new(
                "alibaba", "qwen3-max-2026-01-23", 262_144, 32_768,
                SupportsTools: true, SupportsVision: false, SupportsReasoning: true,
                "qwen3", ModelMetadataSource.BuiltInSnapshot),
            [Key("kimi-for-coding", "kimi-k3")] = new(
                "kimi-for-coding", "kimi-k3", KimiEndpointPolicy.K3ContextWindow,
                KimiEndpointPolicy.K3DefaultMaxOutputTokens,
                SupportsTools: true, SupportsVision: true, SupportsReasoning: true,
                "kimi-k3", ModelMetadataSource.BuiltInSnapshot),
            [Key("kimi-for-coding", "k3")] = new(
                "kimi-for-coding", "k3", KimiEndpointPolicy.K3CodingFallbackContextWindow,
                KimiEndpointPolicy.K3DefaultMaxOutputTokens,
                SupportsTools: true, SupportsVision: true, SupportsReasoning: true,
                "kimi-k3", ModelMetadataSource.BuiltInSnapshot),
            [Key("kimi-for-coding", "kimi-for-coding")] = new(
                "kimi-for-coding", "kimi-for-coding", 262_144, 131_072,
                SupportsTools: true, SupportsVision: true, SupportsReasoning: true,
                "kimi-for-coding", ModelMetadataSource.BuiltInSnapshot),
            [Key("kimi-for-coding", "kimi-for-coding-highspeed")] = new(
                "kimi-for-coding", "kimi-for-coding-highspeed", 262_144, 131_072,
                SupportsTools: true, SupportsVision: true, SupportsReasoning: true,
                "kimi-for-coding", ModelMetadataSource.BuiltInSnapshot),
        };

    private readonly string _cachePath;
    private readonly HttpClient _httpClient;
    private readonly Uri _catalogUri;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly SemaphoreSlim _cacheReadGate = new(1, 1);
    private volatile CacheSnapshot? _cacheSnapshot;

    private sealed record CacheSnapshot(long Length, DateTime LastWriteTime, JsonElement Root);

    public ModelMetadataCatalog(
        AgentHome home,
        HttpClient? httpClient = null,
        Uri? catalogUri = null)
    {
        ArgumentNullException.ThrowIfNull(home);
        _cachePath = Path.Combine(home.Directory, "models_dev_cache.json");
        _httpClient = httpClient ?? SharedHttpClient;
        _catalogUri = catalogUri ?? DefaultCatalogUri;
        if (!_catalogUri.IsAbsoluteUri
            || (_catalogUri.Scheme != Uri.UriSchemeHttp
                && _catalogUri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("The models.dev catalog URI must be absolute HTTP(S).", nameof(catalogUri));
        }
    }

    public string CachePath => _cachePath;

    private sealed class FailClosedNetworkHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => Task.FromException<HttpResponseMessage>(new HttpRequestException(
                "Model metadata network access requires the Desktop policy broker."));
    }

    public async Task<ModelMetadataRefreshResult> RefreshAsync(
        bool forceRefresh = true,
        CancellationToken cancellationToken = default)
    {
        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!forceRefresh && IsCacheFresh())
            {
                var fresh = await TryLoadCacheObjectAsync(cancellationToken).ConfigureAwait(false);
                if (IsUsableCatalog(fresh))
                {
                    return DescribeCatalog(fresh!, updated: false, usedExistingCache: true);
                }
            }

            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(NetworkTimeout);
                using var request = new HttpRequestMessage(HttpMethod.Get, _catalogUri);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                request.Headers.UserAgent.ParseAdd("LLATIA-Agent/1.0");
                using var response = await _httpClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    timeout.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    return await DescribeExistingCacheAsync(
                        $"HTTP_{(int)response.StatusCode}").ConfigureAwait(false);
                }

                if (response.Content.Headers.ContentLength is > MaximumCatalogBytes)
                {
                    return await DescribeExistingCacheAsync("CatalogTooLarge").ConfigureAwait(false);
                }

                await response.Content.LoadIntoBufferAsync(MaximumCatalogBytes, timeout.Token)
                    .ConfigureAwait(false);
                await using var responseStream = await response.Content
                    .ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                var network = await JsonNode.ParseAsync(
                    responseStream,
                    cancellationToken: timeout.Token).ConfigureAwait(false) as JsonObject;
                if (!IsUsableCatalog(network))
                {
                    return await DescribeExistingCacheAsync("InvalidCatalog").ConfigureAwait(false);
                }

                var existing = await TryLoadCacheObjectAsync(timeout.Token).ConfigureAwait(false);
                var merged = existing is null
                    ? new JsonObject()
                    : (JsonObject)existing.DeepClone();
                MergeInto(merged, network!);
                var json = merged.ToJsonString(new JsonSerializerOptions { WriteIndented = false })
                    + Environment.NewLine;
                if (Encoding.UTF8.GetByteCount(json) > MaximumCatalogBytes)
                {
                    return await DescribeExistingCacheAsync("CatalogTooLarge").ConfigureAwait(false);
                }

                await AtomicFile.WriteTextAsync(_cachePath, json, timeout.Token).ConfigureAwait(false);
                _cacheSnapshot = null;
                return DescribeCatalog(merged, updated: true, usedExistingCache: false);
            }
            catch (HttpRequestException exception)
                when (exception.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded
                    && !cancellationToken.IsCancellationRequested)
            {
                return await DescribeExistingCacheAsync("CatalogTooLarge").ConfigureAwait(false);
            }
            catch (Exception exception) when (
                !cancellationToken.IsCancellationRequested
                && exception is (HttpRequestException
                    or OperationCanceledException
                    or JsonException
                    or IOException
                    or UnauthorizedAccessException
                    or NotSupportedException
                    or InvalidOperationException))
            {
                return await DescribeExistingCacheAsync(exception.GetType().Name).ConfigureAwait(false);
            }
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    public ValueTask<ModelMetadata> ResolveAsync(
        string providerId,
        string modelId,
        CancellationToken cancellationToken = default)
        => ResolveAsync(providerId, modelId, baseUrl: null, cancellationToken);

    public async ValueTask<ModelMetadata> ResolveAsync(
        string providerId,
        string modelId,
        string? baseUrl,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        if (string.Equals(providerId, "tialla-ai", StringComparison.OrdinalIgnoreCase))
            return new ModelMetadata("tialla-ai", modelId, 8192, modelId == "qwen4" ? 2048 : 1024, true, false, false,
                modelId, ModelMetadataSource.BuiltInSnapshot);

        var canonicalProvider = ProviderToModelsDev.TryGetValue(providerId, out var mapped)
            ? mapped
            : providerId.Trim().ToLowerInvariant();
        var normalizedModel = modelId.Trim();
        var endpointContext = KimiEndpointPolicy.ResolveEndpointScopedContextWindow(
            providerId,
            normalizedModel,
            baseUrl);

        var cached = await TryResolveCacheAsync(
            canonicalProvider,
            normalizedModel,
            cancellationToken);
        if (cached is not null)
        {
            var resolved = endpointContext is { } scopedContext
                ? cached with { ContextWindow = scopedContext }
                : cached;
            return CodexOAuthModelCatalog.ApplyConservativeLimits(
                providerId,
                normalizedModel,
                resolved);
        }

        if (BuiltInSnapshot.TryGetValue(Key(canonicalProvider, normalizedModel), out var snapshot))
        {
            var resolved = endpointContext is { } scopedContext
                ? snapshot with { ContextWindow = scopedContext }
                : snapshot;
            return CodexOAuthModelCatalog.ApplyConservativeLimits(
                providerId,
                normalizedModel,
                resolved);
        }

        var fallback = new ModelMetadata(
            canonicalProvider,
            normalizedModel,
            endpointContext ?? DefaultFallbackContext,
            DefaultMaxOutputTokens,
            SupportsTools: true,
            SupportsVision: false,
            SupportsReasoning: false,
            ModelFamily: string.Empty,
            ModelMetadataSource.ConservativeDefault);
        return CodexOAuthModelCatalog.ApplyConservativeLimits(
            providerId,
            normalizedModel,
            fallback);
    }

    private bool IsCacheFresh()
    {
        try
        {
            if (!File.Exists(_cachePath))
            {
                return false;
            }

            var age = DateTimeOffset.UtcNow - File.GetLastWriteTimeUtc(_cachePath);
            return age >= TimeSpan.Zero && age < CacheTimeToLive;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private async Task<ModelMetadataRefreshResult> DescribeExistingCacheAsync(string failureKind)
    {
        var existing = await TryLoadCacheObjectAsync(CancellationToken.None).ConfigureAwait(false);
        if (!IsUsableCatalog(existing))
        {
            return new ModelMetadataRefreshResult(
                Updated: false,
                UsedExistingCache: false,
                ProviderCount: 0,
                ModelCount: 0,
                FailureKind: failureKind);
        }

        return DescribeCatalog(
            existing!,
            updated: false,
            usedExistingCache: true,
            failureKind);
    }

    private async Task<JsonObject?> TryLoadCacheObjectAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_cachePath))
        {
            return null;
        }

        try
        {
            await using var stream = new FileStream(
                _cachePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                4096,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length > MaximumCatalogBytes)
            {
                return null;
            }

            return await JsonNode.ParseAsync(
                stream,
                cancellationToken: cancellationToken).ConfigureAwait(false) as JsonObject;
        }
        catch (Exception exception) when (
            exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsUsableCatalog(JsonObject? catalog)
        => catalog is { Count: > 0 }
            && catalog.Any(provider =>
                provider.Value is JsonObject providerObject
                && providerObject["models"] is JsonObject);

    private static ModelMetadataRefreshResult DescribeCatalog(
        JsonObject catalog,
        bool updated,
        bool usedExistingCache,
        string? failureKind = null)
    {
        var providerCount = 0;
        var modelCount = 0;
        foreach (var provider in catalog)
        {
            if (provider.Value is not JsonObject providerObject)
            {
                continue;
            }

            providerCount++;
            if (providerObject["models"] is JsonObject models)
            {
                modelCount += models.Count;
            }
        }

        return new ModelMetadataRefreshResult(
            updated,
            usedExistingCache,
            providerCount,
            modelCount,
            failureKind);
    }

    private static void MergeInto(JsonObject target, JsonObject incoming)
    {
        foreach (var property in incoming)
        {
            var targetName = target
                .Select(item => item.Key)
                .FirstOrDefault(name => name.Equals(property.Key, StringComparison.OrdinalIgnoreCase))
                ?? property.Key;
            if (property.Value is JsonObject incomingObject
                && target[targetName] is JsonObject targetObject)
            {
                MergeInto(targetObject, incomingObject);
                continue;
            }

            target[targetName] = property.Value?.DeepClone();
        }
    }

    private async ValueTask<ModelMetadata?> TryResolveCacheAsync(
        string providerId,
        string modelId,
        CancellationToken cancellationToken)
    {
        var root = await ReadCacheSnapshotAsync(cancellationToken).ConfigureAwait(false);
        if (!TryGetPropertyIgnoreCase(root, providerId, out var provider)
            || provider.ValueKind != JsonValueKind.Object
            || !TryGetPropertyIgnoreCase(provider, "models", out var models)
            || models.ValueKind != JsonValueKind.Object
            || !TryFindModel(models, modelId, out var entry, out var matchedModel))
        {
            return null;
        }

        return ParseEntry(providerId, matchedModel, entry);
    }

    private async ValueTask<JsonElement> ReadCacheSnapshotAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var file = new FileInfo(_cachePath);
        if (!file.Exists || file.Length > MaximumCatalogBytes)
        {
            return default;
        }

        var snapshot = _cacheSnapshot;
        if (snapshot is not null && snapshot.Length == file.Length && snapshot.LastWriteTime == file.LastWriteTimeUtc)
        {
            return snapshot.Root;
        }

        await _cacheReadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            file.Refresh();
            if (!file.Exists || file.Length > MaximumCatalogBytes)
            {
                return default;
            }

            var length = file.Length;
            var lastWriteTime = file.LastWriteTimeUtc;
            snapshot = _cacheSnapshot;
            if (snapshot is not null && snapshot.Length == length && snapshot.LastWriteTime == lastWriteTime)
            {
                return snapshot.Root;
            }

            JsonElement root;
            await using var stream = new FileStream(
                _cachePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                4096,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length > MaximumCatalogBytes)
            {
                return default;
            }

            try
            {
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                root = document.RootElement.Clone();
            }
            catch (JsonException)
            {
                root = default;
            }

            _cacheSnapshot = new CacheSnapshot(length, lastWriteTime, root);
            return root;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            return default;
        }
        finally
        {
            _cacheReadGate.Release();
        }
    }

    private static ModelMetadata? ParseEntry(
        string providerId,
        string modelId,
        JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var contextWindow = 0;
        var maxOutput = 0;
        if (TryGetPropertyIgnoreCase(entry, "limit", out var limit)
            && limit.ValueKind == JsonValueKind.Object)
        {
            contextWindow = ReadPositiveInt(limit, "context");
            maxOutput = ReadPositiveInt(limit, "output");
        }

        contextWindow = contextWindow > 0
            ? contextWindow
            : ReadPositiveInt(entry, "context_length");
        maxOutput = maxOutput > 0
            ? maxOutput
            : FirstPositive(
                ReadPositiveInt(entry, "max_output_tokens"),
                ReadPositiveInt(entry, "max_completion_tokens"));
        if (contextWindow <= 0)
        {
            return null;
        }

        var supportsVision = ReadBoolean(entry, "attachment");
        if (TryGetPropertyIgnoreCase(entry, "modalities", out var modalities)
            && modalities.ValueKind == JsonValueKind.Object
            && TryGetPropertyIgnoreCase(modalities, "input", out var input)
            && input.ValueKind == JsonValueKind.Array)
        {
            supportsVision = input.EnumerateArray().Any(item =>
                item.ValueKind == JsonValueKind.String
                && string.Equals(item.GetString(), "image", StringComparison.OrdinalIgnoreCase));
        }

        ModelPricing? pricing = null;
        if (TryGetPropertyIgnoreCase(entry, "cost", out var cost)
            && cost.ValueKind == JsonValueKind.Object)
        {
            var inputCost = ReadNonNegativeDecimal(cost, "input");
            var outputCost = ReadNonNegativeDecimal(cost, "output");
            var cacheReadCost = ReadNonNegativeDecimal(cost, "cache_read");
            var cacheWriteCost = ReadNonNegativeDecimal(cost, "cache_write");
            var reasoningCost = ReadNonNegativeDecimal(cost, "reasoning");
            if (inputCost is not null
                || outputCost is not null
                || cacheReadCost is not null
                || cacheWriteCost is not null
                || reasoningCost is not null)
            {
                pricing = new ModelPricing(
                    inputCost,
                    outputCost,
                    cacheReadCost,
                    cacheWriteCost,
                    reasoningCost);
            }
        }

        return new ModelMetadata(
            providerId,
            modelId,
            contextWindow,
            maxOutput > 0 ? maxOutput : DefaultMaxOutputTokens,
            ReadBoolean(entry, "tool_call"),
            supportsVision,
            ReadBoolean(entry, "reasoning"),
            ReadString(entry, "family"),
            ModelMetadataSource.LocalCache,
            pricing);
    }

    private static bool TryFindModel(
        JsonElement models,
        string modelId,
        out JsonElement entry,
        out string matchedModel)
    {
        if (models.TryGetProperty(modelId, out entry))
        {
            matchedModel = modelId;
            return true;
        }

        foreach (var model in models.EnumerateObject())
        {
            if (model.Name.Equals(modelId, StringComparison.OrdinalIgnoreCase))
            {
                entry = model.Value;
                matchedModel = model.Name;
                return true;
            }
        }

        foreach (var suffix in new[] { ":cloud", "-cloud" })
        {
            var suffixed = modelId + suffix;
            foreach (var model in models.EnumerateObject())
            {
                if (model.Name.Equals(suffixed, StringComparison.OrdinalIgnoreCase))
                {
                    entry = model.Value;
                    matchedModel = model.Name;
                    return true;
                }
            }
        }

        entry = default;
        matchedModel = string.Empty;
        return false;
    }

    private static bool TryGetPropertyIgnoreCase(
        JsonElement element,
        string propertyName,
        out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(propertyName, out value))
        {
            return true;
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.Name.Equals(propertyName, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static decimal? ReadNonNegativeDecimal(JsonElement element, string propertyName)
    {
        if (!TryGetPropertyIgnoreCase(element, propertyName, out var value)
            || value.ValueKind != JsonValueKind.Number
            || !value.TryGetDecimal(out var parsed)
            || parsed < 0)
        {
            return null;
        }

        return parsed;
    }

    private static int ReadPositiveInt(JsonElement element, string propertyName)
    {
        if (!TryGetPropertyIgnoreCase(element, propertyName, out var value))
        {
            return 0;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var integer))
        {
            return integer > 0 ? integer : 0;
        }

        return value.ValueKind == JsonValueKind.String
            && int.TryParse(value.GetString(), out integer)
            && integer > 0
                ? integer
                : 0;
    }

    private static bool ReadBoolean(JsonElement element, string propertyName)
        => TryGetPropertyIgnoreCase(element, propertyName, out var value)
            && value.ValueKind is JsonValueKind.True;

    private static string ReadString(JsonElement element, string propertyName)
        => TryGetPropertyIgnoreCase(element, propertyName, out var value)
            && value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? string.Empty
                : string.Empty;

    private static int FirstPositive(params int[] values)
        => values.FirstOrDefault(value => value > 0);

    private static string Key(string providerId, string modelId)
        => $"{providerId}\u001f{modelId}";
}
