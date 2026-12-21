
using System.Collections;
using LLATIA.Agent.Config;
using LLATIA.Agent.Credentials;
using LLATIA.Agent.SafetyTwin;
using LLATIA.Agent.Secrets;
using LLATIA.Trust;

namespace LLATIA.Agent.Providers;

public sealed record ProviderDefinition(
    string Id,
    string DisplayName,
    ModelProviderApiMode ApiMode,
    string BaseUrl,
    IReadOnlyList<string> ApiKeyEnvironmentVariables,
    string BaseUrlEnvironmentVariable = "",
    string DefaultModel = "",
    bool AllowsAnonymous = false);

public static class ProviderCatalog
{
    private static readonly IReadOnlyDictionary<string, ProviderDefinition> Known
        = new Dictionary<string, ProviderDefinition>(StringComparer.OrdinalIgnoreCase)
        {
            ["tialla-ai"] = new(
                "tialla-ai", "TIALLA AI", ModelProviderApiMode.ChatCompletions,
                "https://tiallagames.com/inference/v1", [], DefaultModel: "qwen4"),
            ["openrouter"] = new(
                "openrouter", "OpenRouter", ModelProviderApiMode.ChatCompletions,
                "https://openrouter.ai/api/v1", ["OPENROUTER_API_KEY", "OPENAI_API_KEY"],
                "OPENROUTER_BASE_URL", "anthropic/claude-opus-4.6"),
            ["nous"] = new(
                "nous", "Nous Portal", ModelProviderApiMode.ChatCompletions,
                "https://inference-api.nousresearch.com/v1", [],
                DefaultModel: "anthropic/claude-opus-4.6"),
            ["openai-codex"] = new(
                "openai-codex", "OpenAI Codex", ModelProviderApiMode.CodexResponses,
                "https://chatgpt.com/backend-api/codex", [], DefaultModel: "gpt-5.4"),
            ["openai-api"] = new(
                "openai-api", "OpenAI API", ModelProviderApiMode.CodexResponses,
                "https://api.openai.com/v1", ["OPENAI_API_KEY"], "OPENAI_BASE_URL", "gpt-5.4"),
            ["anthropic"] = new(
                "anthropic", "Anthropic", ModelProviderApiMode.AnthropicMessages,
                "https://api.anthropic.com", ["ANTHROPIC_TOKEN", "CLAUDE_CODE_OAUTH_TOKEN", "ANTHROPIC_API_KEY"],
                "ANTHROPIC_BASE_URL", "claude-opus-4-6"),
            ["gemini"] = new(
                "gemini", "Google AI Studio", ModelProviderApiMode.ChatCompletions,
                "https://generativelanguage.googleapis.com/v1beta/openai", ["GOOGLE_API_KEY", "GEMINI_API_KEY"],
                "GEMINI_BASE_URL"),
            ["zai"] = new(
                "zai", "Z.AI / GLM", ModelProviderApiMode.ChatCompletions,
                "https://api.z.ai/api/paas/v4", ["GLM_API_KEY", "ZAI_API_KEY", "Z_AI_API_KEY"],
                "GLM_BASE_URL"),
            ["xai"] = new(
                "xai", "xAI / Grok", ModelProviderApiMode.CodexResponses,
                "https://api.x.ai/v1", ["XAI_API_KEY"], "XAI_BASE_URL"),
            ["qwen"] = new(
                "qwen", "Qwen / DashScope", ModelProviderApiMode.ChatCompletions,
                "https://dashscope.aliyuncs.com/compatible-mode/v1", ["DASHSCOPE_API_KEY"],
                "DASHSCOPE_BASE_URL"),
            ["kimi-coding"] = new(
                "kimi-coding", "Kimi / Moonshot", ModelProviderApiMode.ChatCompletions,
                "https://api.moonshot.ai/v1", ["MOONSHOT_API_KEY", "KIMI_API_KEY", "KIMI_CODING_API_KEY"],
                "KIMI_BASE_URL"),
            ["kimi-coding-cn"] = new(
                "kimi-coding-cn", "Kimi / Moonshot (China)", ModelProviderApiMode.ChatCompletions,
                "https://api.moonshot.cn/v1", ["KIMI_CN_API_KEY"]),
            ["minimax"] = new(
                "minimax", "MiniMax", ModelProviderApiMode.AnthropicMessages,
                "https://api.minimax.io/anthropic", ["MINIMAX_API_KEY"], "MINIMAX_BASE_URL"),
            ["minimax-cn"] = new(
                "minimax-cn", "MiniMax (China)", ModelProviderApiMode.AnthropicMessages,
                "https://api.minimaxi.com/anthropic", ["MINIMAX_CN_API_KEY"], "MINIMAX_CN_BASE_URL"),
            ["deepseek"] = new(
                "deepseek", "DeepSeek", ModelProviderApiMode.ChatCompletions,
                "https://api.deepseek.com/v1", ["DEEPSEEK_API_KEY"], "DEEPSEEK_BASE_URL"),
            ["nvidia"] = new(
                "nvidia", "NVIDIA NIM", ModelProviderApiMode.ChatCompletions,
                "https://integrate.api.nvidia.com/v1", ["NVIDIA_API_KEY"], "NVIDIA_BASE_URL"),
            ["huggingface"] = new(
                "huggingface", "Hugging Face", ModelProviderApiMode.ChatCompletions,
                "https://router.huggingface.co/v1", ["HF_TOKEN"], "HF_BASE_URL"),
            ["xiaomi"] = new(
                "xiaomi", "Xiaomi MiMo", ModelProviderApiMode.ChatCompletions,
                "https://api.xiaomimimo.com/v1", ["XIAOMI_API_KEY"], "XIAOMI_BASE_URL"),
            ["arcee"] = new(
                "arcee", "Arcee AI", ModelProviderApiMode.ChatCompletions,
                "https://api.arcee.ai/api/v1", ["ARCEEAI_API_KEY"], "ARCEE_BASE_URL"),
            ["kilocode"] = new(
                "kilocode", "Kilo Code", ModelProviderApiMode.ChatCompletions,
                "https://api.kilo.ai/api/gateway", ["KILOCODE_API_KEY"], "KILOCODE_BASE_URL"),
            ["ollama-cloud"] = new(
                "ollama-cloud", "Ollama Cloud", ModelProviderApiMode.ChatCompletions,
                "https://ollama.com/v1", ["OLLAMA_API_KEY"], "OLLAMA_BASE_URL"),
            ["custom"] = new(
                "custom", "Custom endpoint", ModelProviderApiMode.ChatCompletions,
                "", [], AllowsAnonymous: true),
        };

    private static readonly IReadOnlyDictionary<string, string> Aliases
        = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["openai"] = "openrouter",
            ["claude"] = "anthropic",
            ["claude-code"] = "anthropic",
            ["google"] = "gemini",
            ["google-gemini"] = "gemini",
            ["glm"] = "zai",
            ["z-ai"] = "zai",
            ["z.ai"] = "zai",
            ["zhipu"] = "zai",
            ["grok"] = "xai",
            ["x-ai"] = "xai",
            ["x.ai"] = "xai",
            ["dashscope"] = "qwen",
            ["tongyi"] = "qwen",
            ["kimi"] = "kimi-coding",
            ["moonshot"] = "kimi-coding",
            ["kimi-for-coding"] = "kimi-coding",
            ["kimi-cn"] = "kimi-coding-cn",
            ["moonshot-cn"] = "kimi-coding-cn",
            ["minimax-china"] = "minimax-cn",
            ["hf"] = "huggingface",
            ["kilo"] = "kilocode",
            ["kilo-code"] = "kilocode",
            ["ollama"] = "custom",
            ["vllm"] = "custom",
            ["sglang"] = "custom",
            ["llamacpp"] = "custom",
            ["llama.cpp"] = "custom",
            ["llama-cpp"] = "custom",
        };

    public static IReadOnlyList<string> AutoDetectionOrder { get; } =
    [
        "tialla-ai", "openrouter", "gemini", "zai", "xai", "qwen", "kimi-coding", "kimi-coding-cn", "arcee", "minimax",
        "anthropic", "minimax-cn", "deepseek", "nvidia", "kilocode",
        "huggingface", "xiaomi", "ollama-cloud",
    ];

    public static IReadOnlyCollection<ProviderDefinition> Definitions { get; }
        = Known.Values.ToArray();

    public static string Normalize(string provider)
    {
        var normalized = provider.Trim().ToLowerInvariant();
        return Aliases.TryGetValue(normalized, out var alias) ? alias : normalized;
    }

    public static bool TryGet(string provider, out ProviderDefinition definition)
    {
        return Known.TryGetValue(Normalize(provider), out definition!);
    }
}

public sealed class ProviderCredential
{
    private static readonly IReadOnlyDictionary<string, string[]> KnownApiKeyPrefixes
        = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["openrouter"] = ["sk-or-"],
        };

    private readonly string? _legacySecret;
    private readonly SecretHandle? _handle;
    private readonly ISecretSource? _secretSource;

    public ProviderCredential(string secret, string source)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(secret);
        _legacySecret = secret;
        Source = source;
        SecretRedactor.RememberKnownSecret(secret);
    }

    public ProviderCredential(SecretHandle handle, ISecretSource secretSource)
    {
        _handle = handle ?? throw new ArgumentNullException(nameof(handle));
        _secretSource = secretSource ?? throw new ArgumentNullException(nameof(secretSource));
        Source = $"{handle.SourceId}:{handle.DisplayName}";
    }

    public string Secret => _legacySecret
        ?? throw new InvalidOperationException(
            "This credential is handle-backed and can only be used through a short lease.");

    public string Source { get; }

    public bool IsHandleBacked => _handle is not null;

    public async ValueTask<T> UseAsync<T>(
        Func<ReadOnlyMemory<char>, CancellationToken, ValueTask<T>> operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        cancellationToken.ThrowIfCancellationRequested();
        if (_handle is null)
        {
            SafetyTwinRuntime.AuthorizeCredential(Source);
            SafetyTwinRuntime.CommitCredential(Source);
            return await operation(_legacySecret!.AsMemory(), cancellationToken).ConfigureAwait(false);
        }

        await using var lease = await _secretSource!
            .LeaseAsync(_handle, cancellationToken)
            .ConfigureAwait(false);
        return await lease.UseAsync(operation, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<bool> TryRefreshAsync(
        string? rejectedCredentialFingerprint,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _handle is not null
               && _secretSource is IRefreshableSecretSource refreshable
            ? refreshable.RefreshAsync(
                _handle,
                rejectedCredentialFingerprint,
                cancellationToken)
            : ValueTask.FromResult(false);
    }

    public override string ToString() => $"ProviderCredential(Source={Source}, Secret=[redacted])";

    public static bool IsUsableSecret(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var normalized = value.Trim().ToLowerInvariant();
        return !normalized.StartsWith("op://", StringComparison.Ordinal)
            && !normalized.StartsWith("bw://", StringComparison.Ordinal)
            && normalized is not (
            "none" or "null" or "changeme" or "your-key-here" or
            "no-key-required" or "dummy-lm-api-key");
    }

    public static bool IsUsableForProvider(string providerId, string? value)
    {
        if (!IsUsableSecret(value))
        {
            return false;
        }

        var normalizedProvider = ProviderCatalog.Normalize(providerId);
        return !KnownApiKeyPrefixes.TryGetValue(normalizedProvider, out var prefixes)
               || prefixes.Any(prefix => value!.Trim().StartsWith(prefix, StringComparison.Ordinal));
    }
}

public sealed class ProviderCredentialRequest
{
    public required string ProviderId { get; init; }

    public required string CredentialScope { get; init; }

    public required string BaseUrl { get; init; }

    public required IReadOnlyList<string> EnvironmentVariables { get; init; }

    public string? ExplicitSecret { get; init; }

    public bool AllowStoredCredential { get; init; } = true;

    public override string ToString()
        => $"ProviderCredentialRequest(Provider={ProviderId}, Scope={CredentialScope}, Secret=[redacted])";
}

public interface IProviderCredentialSource
{
    ValueTask<ProviderCredential?> ResolveAsync(
        ProviderCredentialRequest request,
        CancellationToken cancellationToken = default);
}

public interface IActiveProviderCredentialSource
{
    ValueTask<string?> GetActiveProviderAsync(
        CancellationToken cancellationToken = default);
}

public sealed class ConfigurationCredentialSource : IProviderCredentialSource
{
    private readonly AgentConfigSnapshot _configuration;

    public ConfigurationCredentialSource(AgentConfigSnapshot configuration)
    {
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
    }

    public ValueTask<ProviderCredential?> ResolveAsync(
        ProviderCredentialRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        if (ProviderCredential.IsUsableSecret(request.ExplicitSecret))
        {
            return ValueTask.FromResult<ProviderCredential?>(
                new ProviderCredential(request.ExplicitSecret!.Trim(), "configuration-explicit"));
        }

        foreach (var environmentVariable in request.EnvironmentVariables)
        {
            if (_configuration.Environment.TryGetValue(environmentVariable, out var value)
                && ProviderCredential.IsUsableForProvider(request.ProviderId, value))
            {
                return ValueTask.FromResult<ProviderCredential?>(
                    new ProviderCredential(value.Trim(), $"environment:{environmentVariable}"));
            }
        }

        return ValueTask.FromResult<ProviderCredential?>(null);
    }
}

public sealed class ProviderResolutionRequest
{
    public string? Provider { get; init; }

    public string? BaseUrl { get; init; }

    public string? ApiKey { get; init; }

    public string? Model { get; init; }
}

public sealed class ResolvedProvider
{
    public required string ProviderId { get; init; }

    public required string CredentialScope { get; init; }

    public required string RequestedProvider { get; init; }

    public required ModelProviderApiMode ApiMode { get; init; }

    public required string BaseUrl { get; init; }

    public required string Model { get; init; }

    public required string ResolutionSource { get; init; }

    public ProviderCredential? Credential { get; init; }

    public bool? PromptCaching { get; init; }

    public bool HasCredential => Credential is not null;

    public override string ToString()
        => $"ResolvedProvider(Provider={ProviderId}, Mode={ApiMode.ToWireName()}, "
            + $"BaseUrl={BaseUrl}, Model={Model}, Credential=[redacted])";
}

public enum ProviderResolutionErrorCode
{
    InvalidProvider,
    DisabledProvider,
    NoProviderConfigured,
    MissingCredential,
    MissingBaseUrl,
}

public sealed class ProviderResolutionException : Exception
{
    public ProviderResolutionException(
        ProviderResolutionErrorCode code,
        string providerId,
        string message)
        : base(message)
    {
        Code = code;
        ProviderId = providerId;
    }

    public ProviderResolutionErrorCode Code { get; }

    public string ProviderId { get; }
}

public sealed class ProviderResolver
{
    private readonly AgentConfigSnapshot _configuration;
    private readonly IProviderCredentialSource _credentialSource;

    public ProviderResolver(
        AgentConfigSnapshot configuration,
        IProviderCredentialSource? credentialSource = null)
    {
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _credentialSource = credentialSource ?? new ConfigurationCredentialSource(configuration);
    }

    public ProviderResolver(AgentConfigSnapshot configuration, AgentHome home)
        : this(
            configuration,
            new CredentialResolver(
                configuration,
                new AuthJsonStore(home ?? throw new ArgumentNullException(nameof(home)))))
    {
    }

    public async ValueTask<ResolvedProvider> ResolveAsync(
        ProviderResolutionRequest? request = null,
        CancellationToken cancellationToken = default)
    {
        request ??= new ProviderResolutionRequest();
        var configuredProvider = ReadString(_configuration.Resolve("model.provider", "HERMES_INFERENCE_PROVIDER"));
        var requested = FirstNonEmpty(request.Provider, configuredProvider, "auto").ToLowerInvariant();

        if (requested == "auto")
        {
            return await ResolveAutoAsync(request, configuredProvider, cancellationToken);
        }

        EnsureProviderEnabled(requested);

        if (requested == "custom"
            || requested.StartsWith("custom:", StringComparison.Ordinal)
            || LocalLlamaRoute.IsPreset(requested))
        {
            return await ResolveCustomAsync(requested, request, configuredProvider, "explicit", cancellationToken);
        }

        var normalized = ProviderCatalog.Normalize(requested);
        if (normalized == "custom")
        {
            return await ResolveCustomAsync(requested, request, configuredProvider, "explicit", cancellationToken);
        }

        if (!ProviderCatalog.TryGet(normalized, out var definition))
        {
            throw new ProviderResolutionException(
                ProviderResolutionErrorCode.InvalidProvider,
                normalized,
                $"Unknown provider '{normalized}'.");
        }

        return await ResolveKnownAsync(
            definition,
            requested,
            request,
            configuredProvider,
            "explicit",
            cancellationToken);
    }

    private async ValueTask<ResolvedProvider> ResolveAutoAsync(
        ProviderResolutionRequest request,
        string configuredProvider,
        CancellationToken cancellationToken)
    {
        var configuredBaseUrl = ResolveConfiguredBaseUrl(request, configuredProvider, "auto");
        if (!string.IsNullOrWhiteSpace(configuredBaseUrl)
            && IsCustomEndpoint(configuredBaseUrl)
            && ProviderAvailabilityPolicy.IsEnabled(_configuration, configuredProvider))
        {
            return await ResolveCustomAsync(
                "custom",
                request,
                configuredProvider,
                "auto-configured-endpoint",
                cancellationToken);
        }

        foreach (var providerId in ProviderCatalog.AutoDetectionOrder)
        {
            if (!ProviderAvailabilityPolicy.IsEnabled(_configuration, providerId))
            {
                continue;
            }

            var definition = ProviderCatalog.Definitions.First(item => item.Id == providerId);
            var resolved = await TryResolveKnownAsync(
                definition,
                "auto",
                request,
                configuredProvider,
                allowStoredCredential: false,
                resolutionSource: "auto-credential",
                cancellationToken);
            if (resolved is not null)
            {
                return resolved;
            }
        }

        if (_credentialSource is IActiveProviderCredentialSource activeProviderSource)
        {
            var activeProvider = await activeProviderSource.GetActiveProviderAsync(cancellationToken);
            if (!string.IsNullOrWhiteSpace(activeProvider)
                && ProviderCatalog.TryGet(activeProvider, out var activeDefinition)
                && ProviderAvailabilityPolicy.IsEnabled(_configuration, activeDefinition.Id))
            {
                var resolved = await TryResolveKnownAsync(
                    activeDefinition,
                    "auto",
                    request,
                    configuredProvider,
                    allowStoredCredential: true,
                    resolutionSource: "auth-active-provider",
                    cancellationToken);
                if (resolved is not null)
                {
                    return resolved;
                }
            }
        }

        throw new ProviderResolutionException(
            ProviderResolutionErrorCode.NoProviderConfigured,
            "auto",
            "No inference provider is configured; select a provider or configure a credential.");
    }

    private async ValueTask<ResolvedProvider?> TryResolveKnownAsync(
        ProviderDefinition definition,
        string requestedProvider,
        ProviderResolutionRequest request,
        string configuredProvider,
        bool allowStoredCredential,
        string resolutionSource,
        CancellationToken cancellationToken)
    {
        if (!ProviderAvailabilityPolicy.IsEnabled(_configuration, definition.Id))
        {
            return null;
        }

        var baseUrlResolution = ResolveBaseUrl(definition, request, configuredProvider, requestedProvider);
        var baseUrl = baseUrlResolution.BaseUrl;
        if (definition.Id == "tialla-ai") baseUrl = definition.BaseUrl;
        var explicitSecret = ResolveInlineSecret(request, configuredProvider, requestedProvider, null);
        var credential = await _credentialSource.ResolveAsync(
            new ProviderCredentialRequest
            {
                ProviderId = definition.Id,
                CredentialScope = definition.Id,
                BaseUrl = baseUrl,
                EnvironmentVariables = definition.ApiKeyEnvironmentVariables,
                ExplicitSecret = explicitSecret,
                AllowStoredCredential = allowStoredCredential,
            },
            cancellationToken);

        if (credential is null)
        {
            return null;
        }

        baseUrl = await ResolveRuntimeBaseUrlAsync(
            definition.Id,
            baseUrl,
            credential,
            baseUrlResolution.HasExplicitOverride,
            cancellationToken).ConfigureAwait(false);

        return CreateResolved(
            definition,
            requestedProvider,
            definition.Id,
            baseUrl,
            ResolveModel(request, null, definition),
            credential,
            resolutionSource);
    }

    private async ValueTask<ResolvedProvider> ResolveKnownAsync(
        ProviderDefinition definition,
        string requestedProvider,
        ProviderResolutionRequest request,
        string configuredProvider,
        string resolutionSource,
        CancellationToken cancellationToken)
    {
        EnsureProviderEnabled(definition.Id);
        var baseUrlResolution = ResolveBaseUrl(definition, request, configuredProvider, requestedProvider);
        var baseUrl = baseUrlResolution.BaseUrl;
        if (definition.Id == "tialla-ai") baseUrl = definition.BaseUrl;
        var explicitSecret = ResolveInlineSecret(request, configuredProvider, requestedProvider, null);
        var credential = await _credentialSource.ResolveAsync(
            new ProviderCredentialRequest
            {
                ProviderId = definition.Id,
                CredentialScope = definition.Id,
                BaseUrl = baseUrl,
                EnvironmentVariables = definition.ApiKeyEnvironmentVariables,
                ExplicitSecret = explicitSecret,
            },
            cancellationToken);

        if (credential is null && !definition.AllowsAnonymous)
        {
            throw new ProviderResolutionException(
                ProviderResolutionErrorCode.MissingCredential,
                definition.Id,
                $"No usable credential was found for provider '{definition.Id}'.");
        }

        baseUrl = await ResolveRuntimeBaseUrlAsync(
            definition.Id,
            baseUrl,
            credential,
            baseUrlResolution.HasExplicitOverride,
            cancellationToken).ConfigureAwait(false);

        return CreateResolved(
            definition,
            requestedProvider,
            definition.Id,
            baseUrl,
            ResolveModel(request, null, definition),
            credential,
            resolutionSource);
    }

    private void EnsureProviderEnabled(string provider)
    {
        if (ProviderAvailabilityPolicy.IsEnabled(_configuration, provider))
        {
            return;
        }

        var providerId = ProviderAvailabilityPolicy.ConfigurationKey(provider);
        throw new ProviderResolutionException(
            ProviderResolutionErrorCode.DisabledProvider,
            providerId,
            $"Provider '{providerId}' is disabled by providers.{providerId}.enabled=false.");
    }

    private async ValueTask<ResolvedProvider> ResolveCustomAsync(
        string requestedProvider,
        ProviderResolutionRequest request,
        string configuredProvider,
        string resolutionSource,
        CancellationToken cancellationToken)
    {
        var entry = FindCustomProvider(requestedProvider);
        if (entry is null && LocalLlamaRoute.IsPreset(requestedProvider))
        {
            entry = CreateLocalLlamaEntry();
        }

        if (requestedProvider.StartsWith("custom:", StringComparison.Ordinal)
            && entry is null)
        {
            throw new ProviderResolutionException(
                ProviderResolutionErrorCode.InvalidProvider,
                requestedProvider,
                $"Named custom provider '{requestedProvider}' was not found in config.yaml.");
        }

        var baseUrl = NormalizeBaseUrl(FirstNonEmpty(
            request.BaseUrl,
            entry?.BaseUrl,
            ResolveConfiguredBaseUrl(request, configuredProvider, requestedProvider)));
        if (baseUrl.Length == 0)
        {
            throw new ProviderResolutionException(
                ProviderResolutionErrorCode.MissingBaseUrl,
                requestedProvider,
                "A custom provider requires an absolute base URL.");
        }

        var scope = entry?.Scope ?? (
            requestedProvider.StartsWith("custom:", StringComparison.Ordinal)
                ? requestedProvider
                : "custom");
        var environmentVariables = entry?.KeyEnvironmentVariable is { Length: > 0 } keyEnvironment
            ? new[] { keyEnvironment }
            : Array.Empty<string>();
        var explicitSecret = ResolveInlineSecret(
            request,
            configuredProvider,
            requestedProvider,
            entry?.InlineApiKey);
        var credential = await _credentialSource.ResolveAsync(
            new ProviderCredentialRequest
            {
                ProviderId = "custom",
                CredentialScope = scope,
                BaseUrl = baseUrl,
                EnvironmentVariables = environmentVariables,
                ExplicitSecret = explicitSecret,
            },
            cancellationToken);

        var definition = new ProviderDefinition(
            "custom",
            entry?.DisplayName ?? "Custom endpoint",
            entry?.ApiMode ?? DetectApiMode(baseUrl),
            baseUrl,
            environmentVariables,
            DefaultModel: entry?.DefaultModel ?? string.Empty,
            AllowsAnonymous: true);
        var model = ResolveModel(request, entry, definition);
        return CreateResolved(
            definition,
            requestedProvider,
            scope,
            baseUrl,
            model,
            credential,
            resolutionSource,
            entry?.ResolvePromptCaching(model));
    }

    private ResolvedProvider CreateResolved(
        ProviderDefinition definition,
        string requestedProvider,
        string credentialScope,
        string baseUrl,
        string model,
        ProviderCredential? credential,
        string resolutionSource,
        bool? promptCaching = null)
    {
        return new ResolvedProvider
        {
            ProviderId = definition.Id,
            CredentialScope = credentialScope,
            RequestedProvider = requestedProvider,
            ApiMode = KimiEndpointPolicy.ResolveApiMode(definition.Id, baseUrl, definition.ApiMode),
            BaseUrl = baseUrl,
            Model = KimiEndpointPolicy.ResolveEndpointModelId(
                definition.Id,
                baseUrl,
                model),
            Credential = credential,
            PromptCaching = promptCaching,
            ResolutionSource = resolutionSource,
        };
    }

    private static async ValueTask<string> ResolveRuntimeBaseUrlAsync(
        string providerId,
        string resolvedBaseUrl,
        ProviderCredential? credential,
        bool hasExplicitBaseUrl,
        CancellationToken cancellationToken)
    {
        resolvedBaseUrl = NormalizeGeminiCompatibilityBaseUrl(providerId, resolvedBaseUrl);
        if (credential is null
            || !KimiEndpointPolicy.IsKimiProvider(providerId)
            || hasExplicitBaseUrl)
        {
            return resolvedBaseUrl;
        }

        var isCodingCredential = await credential.UseAsync(
            static (material, _) => ValueTask.FromResult(
                material.Span.StartsWith("sk-kimi-".AsSpan(), StringComparison.Ordinal)),
            cancellationToken).ConfigureAwait(false);
        return isCodingCredential
            ? KimiEndpointPolicy.CodingAnthropicBaseUrl
            : resolvedBaseUrl;
    }

    private static string NormalizeGeminiCompatibilityBaseUrl(
        string providerId,
        string resolvedBaseUrl)
    {
        if (!string.Equals(providerId, "gemini", StringComparison.OrdinalIgnoreCase)
            || !Uri.TryCreate(resolvedBaseUrl, UriKind.Absolute, out var uri)
            || !string.Equals(
                uri.Host,
                "generativelanguage.googleapis.com",
                StringComparison.OrdinalIgnoreCase))
        {
            return resolvedBaseUrl;
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        if (!string.Equals(path, "/v1beta", StringComparison.OrdinalIgnoreCase))
        {
            return resolvedBaseUrl;
        }

        var builder = new UriBuilder(uri)
        {
            Path = path + "/openai",
        };
        return builder.Uri.AbsoluteUri.TrimEnd('/');
    }

    private BaseUrlResolution ResolveBaseUrl(
        ProviderDefinition definition,
        ProviderResolutionRequest request,
        string configuredProvider,
        string requestedProvider)
    {
        var configured = ResolveConfiguredBaseUrl(request, configuredProvider, requestedProvider);
        var environmentBaseUrl = definition.BaseUrlEnvironmentVariable.Length > 0
            && _configuration.Environment.TryGetValue(definition.BaseUrlEnvironmentVariable, out var value)
                ? value
                : string.Empty;
        var result = NormalizeBaseUrl(FirstNonEmpty(
            request.BaseUrl,
            configured,
            environmentBaseUrl,
            definition.BaseUrl));
        if (result.Length == 0)
        {
            throw new ProviderResolutionException(
                ProviderResolutionErrorCode.MissingBaseUrl,
                definition.Id,
                $"Provider '{definition.Id}' has no configured base URL.");
        }

        return new BaseUrlResolution(
            result,
            !string.IsNullOrWhiteSpace(request.BaseUrl)
            || !string.IsNullOrWhiteSpace(configured)
            || !string.IsNullOrWhiteSpace(environmentBaseUrl));
    }

    private string ResolveConfiguredBaseUrl(
        ProviderResolutionRequest request,
        string configuredProvider,
        string requestedProvider)
    {
        if (!string.IsNullOrWhiteSpace(request.BaseUrl))
        {
            return request.BaseUrl;
        }

        if (!string.IsNullOrWhiteSpace(request.Provider)
            && !ProvidersMatch(configuredProvider, requestedProvider))
        {
            return string.Empty;
        }

        return ReadString(_configuration.Resolve("model.base_url"));
    }

    private string? ResolveInlineSecret(
        ProviderResolutionRequest request,
        string configuredProvider,
        string requestedProvider,
        string? customInlineSecret)
    {
        if (ProviderCredential.IsUsableSecret(request.ApiKey))
        {
            return request.ApiKey;
        }

        if (ProviderCredential.IsUsableSecret(customInlineSecret))
        {
            return customInlineSecret;
        }

        if (!string.IsNullOrWhiteSpace(request.Provider)
            && !ProvidersMatch(configuredProvider, requestedProvider))
        {
            return null;
        }

        var value = FirstNonEmpty(
            ReadString(_configuration.Resolve("model.api_key")),
            ReadString(_configuration.Resolve("model.api")));
        return ProviderCredential.IsUsableSecret(value) ? value : null;
    }

    private string ResolveModel(
        ProviderResolutionRequest request,
        CustomProviderEntry? customEntry,
        ProviderDefinition definition)
    {
        if (definition.Id == "tialla-ai")
        {
            var selected = FirstNonEmpty(request.Model, ReadString(_configuration.Resolve("model.default")));
            return selected is "qwen4" or "gpt" or "claude" ? selected : definition.DefaultModel;
        }
        return FirstNonEmpty(
            request.Model,
            ReadString(_configuration.Resolve("model.default")),
            ReadString(_configuration.Resolve("model.model")),
            customEntry?.DefaultModel,
            definition.DefaultModel);
    }

    private CustomProviderEntry? FindCustomProvider(string requestedProvider)
    {
        var requestedName = requestedProvider.StartsWith("custom:", StringComparison.Ordinal)
            ? requestedProvider["custom:".Length..]
            : requestedProvider;
        var requestedNormalized = NormalizeCustomName(requestedName);

        if (AsDictionary(_configuration.Resolve("providers")) is { } providers)
        {
            foreach (var pair in providers)
            {
                if (AsDictionary(pair.Value) is not { } entry)
                {
                    continue;
                }

                var displayName = FirstNonEmpty(ReadString(Get(entry, "name")), pair.Key);
                if (NormalizeCustomName(pair.Key) != requestedNormalized
                    && NormalizeCustomName(displayName) != requestedNormalized)
                {
                    continue;
                }

                var parsed = ParseCustomEntry(entry, displayName, $"custom:{NormalizeCustomName(pair.Key)}");
                if (parsed is not null)
                {
                    return parsed;
                }
            }
        }

        if (_configuration.Resolve("custom_providers") is IEnumerable customProviders)
        {
            foreach (var item in customProviders)
            {
                if (AsDictionary(item) is not { } entry)
                {
                    continue;
                }

                var displayName = ReadString(Get(entry, "name"));
                var providerKey = ReadString(Get(entry, "provider_key"));
                if (NormalizeCustomName(displayName) != requestedNormalized
                    && NormalizeCustomName(providerKey) != requestedNormalized)
                {
                    continue;
                }

                var scopeName = FirstNonEmpty(providerKey, displayName);
                var parsed = ParseCustomEntry(entry, displayName, $"custom:{NormalizeCustomName(scopeName)}");
                if (parsed is not null)
                {
                    return parsed;
                }
            }
        }

        return null;
    }

    private CustomProviderEntry CreateLocalLlamaEntry()
    {
        var configuredPort = ReadString(
            _configuration.Resolve("local_llama.port", LocalLlamaRoute.EnvironmentPort));
        var port = int.TryParse(
            configuredPort,
            System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture,
            out var parsedPort)
            && parsedPort is > 0 and <= 65535
                ? parsedPort
                : LocalLlamaRoute.DefaultPort;
        var baseUrl = FirstNonEmpty(
            ReadString(_configuration.Resolve("local_llama.base_url")),
            LocalLlamaRoute.BuildBaseUrl(port));
        var inlineApiKey = ConfigTree.TryGetValue(
            _configuration.Config,
            "local_llama.api_key",
            out var configuredApiKey)
                ? ReadString(configuredApiKey)
                : string.Empty;
        return new CustomProviderEntry(
            LocalLlamaRoute.PresetName,
            "LLATIA Local Llama",
            baseUrl,
            LocalLlamaRoute.EnvironmentApiKey,
            inlineApiKey,
            FirstNonEmpty(
                ReadString(_configuration.Resolve("local_llama.model")),
                LocalLlamaRoute.DefaultModel),
            ModelProviderApiMode.ChatCompletions,
            new Dictionary<string, bool>(StringComparer.Ordinal));
    }

    private static CustomProviderEntry? ParseCustomEntry(
        IReadOnlyDictionary<string, object?> entry,
        string displayName,
        string scope)
    {
        var baseUrl = FirstNonEmpty(
            ReadString(Get(entry, "api")),
            ReadString(Get(entry, "url")),
            ReadString(Get(entry, "base_url")));
        if (baseUrl.Length == 0)
        {
            return null;
        }

        var rawMode = FirstNonEmpty(
            ReadString(Get(entry, "api_mode")),
            ReadString(Get(entry, "transport")));
        var apiMode = ModelProviderApiModes.TryParse(rawMode, out var parsedMode)
            ? parsedMode
            : ModelProviderApiMode.ChatCompletions;
        var promptCachingByModel = ReadPromptCachingCapabilities(Get(entry, "models"));
        var configuredModels = ReadCustomModelIds(Get(entry, "models"));
        return new CustomProviderEntry(
            scope,
            displayName,
            baseUrl,
            ReadString(Get(entry, "key_env")),
            ReadString(Get(entry, "api_key")),
            FirstNonEmpty(
                ReadString(Get(entry, "default_model")),
                ReadString(Get(entry, "model")),
                configuredModels.FirstOrDefault()),
            apiMode,
            promptCachingByModel);
    }

    private static IReadOnlyList<string> ReadCustomModelIds(object? value)
    {
        if (AsDictionary(value) is { } modelMap)
        {
            return modelMap.Keys
                .Where(model => !string.IsNullOrWhiteSpace(model))
                .ToArray();
        }

        if (value is IEnumerable values && value is not string)
        {
            return values.Cast<object?>()
                .Select(ReadString)
                .Where(model => model.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
        }

        return [];
    }

    private static IReadOnlyDictionary<string, bool> ReadPromptCachingCapabilities(object? value)
    {
        var result = new Dictionary<string, bool>(StringComparer.Ordinal);
        if (AsDictionary(value) is not { } models)
        {
            return result;
        }

        foreach (var pair in models)
        {
            if (pair.Key.Length == 0
                || AsDictionary(pair.Value) is not { } model
                || Get(model, "prompt_caching") is not bool promptCaching)
            {
                continue;
            }

            result[pair.Key] = promptCaching;
        }

        return result;
    }

    private static ModelProviderApiMode DetectApiMode(string baseUrl)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri))
        {
            return ModelProviderApiMode.ChatCompletions;
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        if (uri.Host.Equals("api.anthropic.com", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith("/anthropic", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith("/anthropic/v1", StringComparison.OrdinalIgnoreCase)
            || (uri.Host.Equals("api.kimi.com", StringComparison.OrdinalIgnoreCase)
                && path.Contains("/coding", StringComparison.OrdinalIgnoreCase)))
        {
            return ModelProviderApiMode.AnthropicMessages;
        }

        if (uri.Host.Equals("api.openai.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("api.x.ai", StringComparison.OrdinalIgnoreCase))
        {
            return ModelProviderApiMode.CodexResponses;
        }

        return ModelProviderApiMode.ChatCompletions;
    }

    private static bool IsCustomEndpoint(string baseUrl)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri))
        {
            return false;
        }

        return !uri.Host.Equals("openrouter.ai", StringComparison.OrdinalIgnoreCase)
            && !uri.Host.EndsWith(".openrouter.ai", StringComparison.OrdinalIgnoreCase)
            && !uri.Host.Equals("api.anthropic.com", StringComparison.OrdinalIgnoreCase)
            && !uri.Host.Equals("api.openai.com", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeBaseUrl(string? value)
    {
        var normalized = value?.Trim().TrimEnd('/') ?? string.Empty;
        if (normalized.Length == 0)
        {
            return string.Empty;
        }

        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https"))
        {
            throw new ProviderResolutionException(
                ProviderResolutionErrorCode.MissingBaseUrl,
                "custom",
                "Provider base URL must be an absolute HTTP or HTTPS URL.");
        }

        return normalized;
    }

    private static bool ProvidersMatch(string configuredProvider, string requestedProvider)
    {
        if (string.IsNullOrWhiteSpace(configuredProvider))
        {
            return true;
        }

        if (configuredProvider.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            return requestedProvider.Equals("auto", StringComparison.OrdinalIgnoreCase);
        }

        if (configuredProvider.StartsWith("custom:", StringComparison.OrdinalIgnoreCase)
            || requestedProvider.StartsWith("custom:", StringComparison.OrdinalIgnoreCase))
        {
            return configuredProvider.Equals(requestedProvider, StringComparison.OrdinalIgnoreCase);
        }

        return ProviderCatalog.Normalize(configuredProvider)
            .Equals(ProviderCatalog.Normalize(requestedProvider), StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeCustomName(string value)
        => value.Trim().ToLowerInvariant().Replace(' ', '-');

    private static IReadOnlyDictionary<string, object?>? AsDictionary(object? value)
    {
        if (value is IReadOnlyDictionary<string, object?> readOnly)
        {
            return readOnly;
        }

        if (value is IDictionary<string, object?> dictionary)
        {
            return new Dictionary<string, object?>(dictionary, StringComparer.Ordinal);
        }

        if (value is IDictionary untyped)
        {
            var result = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (DictionaryEntry pair in untyped)
            {
                if (pair.Key is not null)
                {
                    result[Convert.ToString(pair.Key) ?? string.Empty] = pair.Value;
                }
            }

            return result;
        }

        return null;
    }

    private static object? Get(IReadOnlyDictionary<string, object?> dictionary, string key)
        => dictionary.TryGetValue(key, out var value) ? value : null;

    private static string ReadString(object? value) => value switch
    {
        null => string.Empty,
        string text => text.Trim(),
        _ => Convert.ToString(value)?.Trim() ?? string.Empty,
    };

    private static string FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim() ?? string.Empty;

    private sealed record CustomProviderEntry(
        string Scope,
        string DisplayName,
        string BaseUrl,
        string KeyEnvironmentVariable,
        string InlineApiKey,
        string DefaultModel,
        ModelProviderApiMode ApiMode,
        IReadOnlyDictionary<string, bool> PromptCachingByModel)
    {
        public bool? ResolvePromptCaching(string model)
            => PromptCachingByModel.TryGetValue(model, out var promptCaching)
                ? promptCaching
                : null;
    }

    private sealed record BaseUrlResolution(string BaseUrl, bool HasExplicitOverride);
}
