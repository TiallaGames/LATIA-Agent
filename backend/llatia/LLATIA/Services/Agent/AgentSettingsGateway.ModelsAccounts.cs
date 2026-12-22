
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Config;
using LLATIA.Agent.Credentials;
using LLATIA.Agent.Providers;

namespace LLATIA.Services.Agent;

public sealed partial class AgentSettingsGateway
{
    private static readonly TimeSpan OAuthLifetime = TimeSpan.FromMinutes(15);
    private const int MaximumNousRecommendationBytes = 512 * 1024;

    private static readonly IReadOnlyDictionary<string, string[]> CuratedModels =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["openai-codex"] =
            [
                "gpt-5.6-sol", "gpt-5.6-sol-pro", "gpt-5.6-terra", "gpt-5.6-terra-pro",
                "gpt-5.6-luna", "gpt-5.6-luna-pro", "gpt-5.5", "gpt-5.4-mini",
                "gpt-5.4", "gpt-5.3-codex", "gpt-5.3-codex-spark",
            ],
            ["openai-api"] =
            [
                "gpt-5.6-sol", "gpt-5.6-sol-pro", "gpt-5.6-terra", "gpt-5.6-terra-pro",
                "gpt-5.6-luna", "gpt-5.6-luna-pro", "gpt-5.5", "gpt-5.4",
                "gpt-5.4-mini", "gpt-5.4-nano", "gpt-5-mini", "gpt-5.3-codex",
                "gpt-4.1", "gpt-4o", "gpt-4o-mini",
            ],
            ["openrouter"] =
            [
                "anthropic/claude-fable-5", "anthropic/claude-opus-4.8",
                "anthropic/claude-sonnet-5", "openai/gpt-5.6-sol",
                "openai/gpt-5.6-terra", "openai/gpt-5.6-luna",
                "google/gemini-3.1-pro-preview", "google/gemini-3.5-flash",
                "z-ai/glm-5.3", "z-ai/glm-5.3-flash", "deepseek/deepseek-v4-pro",
                "qwen/qwen3.8-max", "qwen/qwen3.8-flash",
                "moonshotai/kimi-k2.7-code",
                "minimax/minimax-m3", "minimax/minimax-m3:free",
                "thinkingmachines/inkling:free", "thinkingmachines/inkling-small:free",
            ],
            ["nous"] =
            [
                "anthropic/claude-fable-5", "anthropic/claude-opus-4.8",
                "anthropic/claude-sonnet-5", "openai/gpt-5.6-sol",
                "openai/gpt-5.6-terra", "openai/gpt-5.6-luna",
                "google/gemini-3.1-pro-preview", "z-ai/glm-5.3", "z-ai/glm-5.3-flash",
                "deepseek/deepseek-v4-pro", "qwen/qwen3.8-max", "qwen/qwen3.8-flash",
                "moonshotai/kimi-k2.7-code",
                "minimax/minimax-m3",
            ],
            ["anthropic"] =
            [
                "claude-fable-5", "claude-sonnet-5", "claude-opus-4-8", "claude-opus-4-7",
                "claude-opus-4-6", "claude-sonnet-4-6", "claude-haiku-4-5-20251001",
            ],
            ["gemini"] =
            [
                "gemini-3.1-pro-preview", "gemini-3-pro-preview", "gemini-3.5-flash",
                "gemini-3.1-flash-lite-preview",
            ],
            ["zai"] =
            [
                "glm-5.3", "glm-5.3-flash", "glm-5.2", "glm-5.1", "glm-5",
                "glm-5v-turbo", "glm-4.7",
            ],
            ["qwen"] =
            [
                "qwen3.8-flash", "qwen3.7-plus", "qwen3.7-max", "qwen3-max-2026-01-23",
                "qwen3.6-plus", "qwen3.5-plus", "qwen3-coder-plus", "qwen3-coder-next",
            ],
            ["kimi-coding"] = ["kimi-k3", "kimi-k2.7-code", "kimi-k2.6", "kimi-k2.5"],
            ["kimi-coding-cn"] = ["kimi-k3", "kimi-k2.7-code", "kimi-k2.6", "kimi-k2.5"],
            ["minimax"] = ["MiniMax-M3", "MiniMax-M2.7", "MiniMax-M2.5", "MiniMax-M2.1"],
            ["minimax-cn"] = ["MiniMax-M3", "MiniMax-M2.7", "MiniMax-M2.5", "MiniMax-M2.1"],
            ["deepseek"] = ["deepseek-v4-pro", "deepseek-v4-flash", "deepseek-chat", "deepseek-reasoner"],
            ["nvidia"] = ["nvidia/nemotron-3-ultra-550b-a55b", "nvidia/nemotron-3-super-120b-a12b"],
            ["xiaomi"] = ["mimo-v2.5-pro", "mimo-v2.5", "mimo-v2-pro", "mimo-v2-flash"],
        };

    private static readonly AccountDefinition[] AccountDefinitions =
    [
        new("openrouter", "OpenRouter", "pkce", "", "https://openrouter.ai/docs/guides/overview/auth/oauth", true),
        new("nous", "Nous Portal", "device_code", "", "https://portal.nousresearch.com", true),
        new("openai-codex", "OpenAI OAuth (ChatGPT)", "device_code", "", "https://platform.openai.com/docs"),
        new("qwen-oauth", "Qwen (via Qwen CLI)", "external", "qwen", "https://github.com/QwenLM/qwen-code"),
        new("minimax-oauth", "MiniMax (OAuth)", "external", "", "https://www.minimax.io"),
        new("xai-oauth", "xAI Grok OAuth (SuperGrok / Premium+)", "external", "", ""),
        new("anthropic", "Anthropic OAuth", "external", "claude setup-token", "https://docs.claude.com/en/docs/claude-code"),
    ];

    private readonly ConcurrentDictionary<string, OAuthSession> _oauthSessions = new(StringComparer.Ordinal);

    private HttpClient AccountHttpClient => _host?.AccountAuthenticationHttpClient
        ?? throw new InvalidOperationException(
            "Provider account network access is unavailable until the Desktop policy broker is ready.");

    private ProviderResolver CreateDesktopProviderResolver(AgentConfigSnapshot configuration)
        => _host?.CreateProviderResolverForDesktop(configuration)
           ?? throw new InvalidOperationException(
               "Provider resolution is unavailable until the Desktop secret source is ready.");

    public AgentConfigurationPaths GetConfigurationPaths()
        => new(_home.ConfigYamlPath, _home.EnvPath, _home.AuthJsonPath, _home.Directory);

    public Task<AgentModelCatalog> GetModelCatalogAsync(
        bool refresh = false,
        CancellationToken cancellationToken = default)
        => LoadModelCatalogAsync(refresh, refreshPublicMetadata: false, cancellationToken);

    public Task<AgentModelCatalog> RefreshModelCatalogAsync(CancellationToken cancellationToken = default)
        => LoadModelCatalogAsync(refresh: true, refreshPublicMetadata: true, cancellationToken);

    private async Task<AgentModelCatalog> LoadModelCatalogAsync(
        bool refresh,
        bool refreshPublicMetadata,
        CancellationToken cancellationToken)
    {
        var current = await GetModelAsync(cancellationToken).ConfigureAwait(false);
        var providers = await GetProvidersAsync(cancellationToken).ConfigureAwait(false);
        var providerStatus = providers.ToDictionary(item => item.Id, StringComparer.OrdinalIgnoreCase);
        var snapshot = await LoadAsync(cancellationToken).ConfigureAwait(false);
        var hidden = new HashSet<string>(
            Strings(snapshot.Resolve("model.hidden")),
            StringComparer.OrdinalIgnoreCase);
        var presets = ReadModelPresets(snapshot.Resolve("model.presets"));
        var cached = await ReadModelCacheAsync(cancellationToken).ConfigureAwait(false);
        var refreshReceipts = new List<AgentModelRefreshReceipt>();
        var metadataCatalog = _host?.GetModelMetadataCatalog() ?? new ModelMetadataCatalog(_home);

        if (refresh)
        {
            foreach (var definition in ProviderCatalog.Definitions)
            {
                if (providerStatus.TryGetValue(definition.Id, out var status)
                    && status.IsEnabled
                    && status.IsConfigured)
                {
                    var live = await TryRefreshModelsAsync(definition, cancellationToken).ConfigureAwait(false);
                    refreshReceipts.Add(live);
                    if (live.Succeeded && live.Models.Count > 0)
                    {
                        cached[definition.Id] = live.Models;
                    }
                }
            }

            await WriteModelCacheAsync(cached, cancellationToken).ConfigureAwait(false);
        }

        var publicMetadataRefresh = refreshPublicMetadata
            ? await metadataCatalog.RefreshAsync(cancellationToken: cancellationToken).ConfigureAwait(false)
            : null;
        var rows = new List<AgentModelProviderCatalog>();
        var localModel = LocalLlamaRoute.IsPreset(current.Provider)
                         && !string.IsNullOrWhiteSpace(current.Model)
            ? current.Model
            : Text(snapshot.Resolve("local_llama.model"));
        if (string.IsNullOrWhiteSpace(localModel))
        {
            localModel = LocalLlamaRoute.DefaultModel;
        }
        var localKey = ModelVisibilityKey(LocalLlamaRoute.PresetName, localModel);
        presets.TryGetValue(localKey, out var localPreset);
        rows.Add(new AgentModelProviderCatalog(
            LocalLlamaRoute.PresetName,
            LocalLlamaRoute.DisplayName,
            true,
            "Load a GGUF in Model Manager before sending a prompt.",
            [
                new AgentModelChoiceSettings(
                    LocalLlamaRoute.PresetName,
                    LocalLlamaRoute.DisplayName,
                    localModel,
                    LocalLlamaRoute.IsPreset(current.Provider)
                    && string.Equals(current.Model, localModel, StringComparison.OrdinalIgnoreCase),
                    !hidden.Contains(localKey),
                    true,
                    true,
                    false,
                    LocalLlamaRoute.IsPreset(current.Provider)
                        ? NormalizeToggleReasoning(current.ReasoningEffort)
                        : NormalizeToggleReasoning(localPreset?.ReasoningEffort),
                    false,
                    SupportsVision: false,
                    SupportedReasoningEfforts: _host?.SupportsLocalReasoningEffort == true ? ["none","low","high","xhigh"] : ["none","medium"]),
            ]));

        var moa = MoaConfiguration.Parse(snapshot.Resolve("moa"));
        var moaResolver = CreateDesktopProviderResolver(snapshot);
        var moaChoices = new List<AgentModelChoiceSettings>();
        foreach (var preset in moa.Presets.Values)
        {
            var authenticated = false;
            ModelMetadata? metadata = null;
            try
            {
                var acting = await moaResolver.ResolveAsync(
                    new ProviderResolutionRequest
                    {
                        Provider = preset.Aggregator.Provider,
                        Model = preset.Aggregator.Model,
                    },
                    cancellationToken).ConfigureAwait(false);
                authenticated = true;
                metadata = await metadataCatalog.ResolveAsync(
                    acting.ProviderId,
                    acting.Model,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (
                exception is ProviderResolutionException
                    or ArgumentException
                    or NotSupportedException)
            {
            }

            var capability = ModelReasoningCapabilityResolver.Resolve(
                preset.Aggregator.Provider,
                preset.Aggregator.Model,
                metadata?.SupportsReasoning == true
                || ModelReasoningCapabilityResolver.LooksReasoningCapable(preset.Aggregator.Model));
            var isCurrent = current.Provider.Equals("moa", StringComparison.OrdinalIgnoreCase)
                            && current.Model.Equals(preset.Name, StringComparison.Ordinal);
            moaChoices.Add(new AgentModelChoiceSettings(
                "moa",
                "Mixture of Agents",
                preset.Name,
                isCurrent,
                !hidden.Contains(ModelVisibilityKey("moa", preset.Name)),
                authenticated,
                capability.SupportsReasoning,
                SupportsFastMode(preset.Aggregator.Model),
                NormalizeReasoningEffort(
                    capability,
                    isCurrent ? current.ReasoningEffort : preset.Aggregator.ReasoningEffort),
                isCurrent && current.FastMode,
                SupportsVision: metadata is null ? null : metadata.SupportsVision,
                SupportedReasoningEfforts: capability.SupportedEfforts,
                ReasoningRequired: capability.RequiresReasoning));
        }

        if (moaChoices.Count > 0)
        {
            rows.Add(new AgentModelProviderCatalog(
                "moa",
                "Mixture of Agents",
                moaChoices.Any(choice => choice.IsAuthenticated),
                moaChoices.All(choice => !choice.IsAuthenticated)
                    ? "Connect the acting aggregator provider before selecting a preset."
                    : string.Empty,
                moaChoices));
        }

        foreach (var endpoint in (await GetCustomEndpointsAsync(cancellationToken).ConfigureAwait(false))
                     .Where(item => item.IsEnabled))
        {
            var providerId = endpoint.ProviderId;
            var endpointAuthenticated = endpoint.HasApiKey || endpoint.AllowsAnonymous;
            var models = endpoint.Models
                .Append(endpoint.Model)
                .Where(item => !string.IsNullOrWhiteSpace(item))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToDictionary(model => model, StringComparer.OrdinalIgnoreCase);
            var choices = await Task.WhenAll(models.Keys.Select(async model =>
            {
                var key = ModelVisibilityKey(providerId, model);
                var fastVariant = FindFastVariant(model, models);
                var baseModel = model.EndsWith("-fast", StringComparison.OrdinalIgnoreCase)
                                && models.ContainsKey(model[..^5])
                    ? model[..^5]
                    : model;
                presets.TryGetValue(ModelVisibilityKey(providerId, baseModel), out var preset);
                var isCurrentFamily = string.Equals(current.Provider, providerId, StringComparison.OrdinalIgnoreCase)
                                      && (string.Equals(current.Model, model, StringComparison.OrdinalIgnoreCase)
                                          || fastVariant is not null
                                          && string.Equals(current.Model, fastVariant, StringComparison.OrdinalIgnoreCase));
                var metadata = await metadataCatalog.ResolveAsync(
                    "custom",
                    model,
                    endpoint.BaseUrl,
                    cancellationToken).ConfigureAwait(false);
                bool? supportsVision = metadata.Source == ModelMetadataSource.ConservativeDefault
                    ? null
                    : metadata.SupportsVision;
                var capability = ModelReasoningCapabilityResolver.Resolve(
                    providerId,
                    model,
                    metadata.SupportsReasoning
                    || ModelReasoningCapabilityResolver.LooksReasoningCapable(model));
                return new AgentModelChoiceSettings(
                    providerId,
                    endpoint.Name,
                    model,
                    isCurrentFamily,
                    !hidden.Contains(key),
                    endpointAuthenticated,
                    capability.SupportsReasoning,
                    SupportsFastMode(model) || fastVariant is not null,
                    NormalizeReasoningEffort(
                        capability,
                        isCurrentFamily ? current.ReasoningEffort : preset?.ReasoningEffort),
                    isCurrentFamily
                        ? current.FastMode
                          || fastVariant is not null
                          && string.Equals(current.Model, fastVariant, StringComparison.OrdinalIgnoreCase)
                        : preset?.FastMode ?? false,
                    fastVariant,
                    supportsVision,
                    capability.SupportedEfforts,
                    capability.RequiresReasoning);
            })).ConfigureAwait(false);
            if (choices.Length > 0)
            {
                rows.Add(new AgentModelProviderCatalog(
                    providerId,
                    endpoint.Name,
                    endpointAuthenticated,
                    endpoint.HasApiKey
                        ? string.Empty
                        : endpoint.AllowsAnonymous
                            ? "Explicit anonymous endpoint; no API key is configured."
                            : "A credential or explicit anonymous validation is required.",
                    choices));
            }
        }

        foreach (var definition in ProviderCatalog.Definitions
                     .OrderBy(item => ProviderOrder(item.Id))
                     .ThenBy(item => item.DisplayName, StringComparer.Ordinal))
        {
            providerStatus.TryGetValue(definition.Id, out var status);
            if (status?.IsEnabled == false)
            {
                continue;
            }

            var authenticated = status?.IsConfigured == true;
            var isCurrent = string.Equals(
                ProviderCatalog.Normalize(current.Provider),
                definition.Id,
                StringComparison.OrdinalIgnoreCase);
            var choiceProviderId = isCurrent
                ? current.Provider
                : definition.Id;
            if (!authenticated && !isCurrent && !definition.AllowsAnonymous)
            {
                continue;
            }

            var models = new List<string>();
            var effectiveBaseUrl = definition.BaseUrl;
            if (KimiEndpointPolicy.IsKimiProvider(definition.Id) && authenticated)
            {
                try
                {
                    var resolved = await CreateDesktopProviderResolver(snapshot).ResolveAsync(
                        new ProviderResolutionRequest { Provider = definition.Id },
                        cancellationToken).ConfigureAwait(false);
                    effectiveBaseUrl = resolved.BaseUrl;
                }
                catch (ProviderResolutionException)
                {
                }
            }

            if (cached.TryGetValue(definition.Id, out var cachedModels))
            {
                models.AddRange(KimiEndpointPolicy.IsKimiProvider(definition.Id)
                    ? KimiEndpointPolicy.FilterDiscoveredModels(definition.Id, effectiveBaseUrl, cachedModels)
                    : cachedModels);
            }

            if (KimiEndpointPolicy.IsKimiProvider(definition.Id))
            {
                models.AddRange(KimiEndpointPolicy.GetCuratedModels(definition.Id, effectiveBaseUrl));
            }
            else if (CuratedModels.TryGetValue(definition.Id, out var curated))
            {
                models.AddRange(curated);
            }

            if (!string.IsNullOrWhiteSpace(definition.DefaultModel))
            {
                models.Add(definition.DefaultModel);
            }

            if (isCurrent && !string.IsNullOrWhiteSpace(current.Model))
            {
                models.Insert(0, current.Model);
            }

            var modelIds = models
                .Where(item => !string.IsNullOrWhiteSpace(item))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToDictionary(model => model, StringComparer.OrdinalIgnoreCase);
            var choices = await Task.WhenAll(modelIds.Keys
                .Select(async model =>
                {
                    var key = ModelVisibilityKey(choiceProviderId, model);
                    var fastVariant = FindFastVariant(model, modelIds);
                    var baseModel = model.EndsWith("-fast", StringComparison.OrdinalIgnoreCase)
                                    && modelIds.ContainsKey(model[..^5])
                        ? model[..^5]
                        : model;
                    presets.TryGetValue(ModelVisibilityKey(choiceProviderId, baseModel), out var preset);
                    var isCurrentFamily = isCurrent
                                          && (string.Equals(current.Model, model, StringComparison.OrdinalIgnoreCase)
                                              || (fastVariant is not null
                                                  && string.Equals(current.Model, fastVariant, StringComparison.OrdinalIgnoreCase)));
                    var metadata = await metadataCatalog.ResolveAsync(
                        definition.Id,
                        model,
                        effectiveBaseUrl,
                        cancellationToken).ConfigureAwait(false);
                    bool? supportsVision = metadata.Source == ModelMetadataSource.ConservativeDefault
                        ? null
                        : metadata.SupportsVision;
                    var capability = ModelReasoningCapabilityResolver.Resolve(
                        choiceProviderId,
                        model,
                        metadata.SupportsReasoning
                        || ModelReasoningCapabilityResolver.LooksReasoningCapable(model));
                    return new AgentModelChoiceSettings(
                        choiceProviderId,
                        definition.DisplayName,
                        model,
                        isCurrentFamily,
                        !hidden.Contains(key),
                        authenticated,
                        capability.SupportsReasoning,
                        SupportsFastMode(model) || fastVariant is not null,
                        NormalizeReasoningEffort(
                            capability,
                            isCurrentFamily ? current.ReasoningEffort : preset?.ReasoningEffort),
                        isCurrentFamily
                            ? current.FastMode
                              || (fastVariant is not null
                                  && string.Equals(current.Model, fastVariant, StringComparison.OrdinalIgnoreCase))
                            : preset?.FastMode ?? false,
                        fastVariant,
                        supportsVision,
                        capability.SupportedEfforts,
                        capability.RequiresReasoning);
                })).ConfigureAwait(false);
            if (choices.Length == 0)
            {
                continue;
            }

            rows.Add(new AgentModelProviderCatalog(
                definition.Id,
                definition.DisplayName,
                authenticated,
                authenticated ? string.Empty : "Provider setup is required before this model can run.",
                choices));
        }

        var contextWindow = _host is null
            ? null
            : await _host.ReadCurrentContextWindowAsync(current.Provider, current.Model, cancellationToken)
                .ConfigureAwait(false);

        return new AgentModelCatalog(
            current.Model,
            current.Provider,
            current.ReasoningEffort,
            rows,
            DateTimeOffset.Now,
            refresh,
            current.FastMode,
            refreshReceipts,
            publicMetadataRefresh,
            contextWindow);
    }

    public async Task<AgentModelPresetSettings> SaveModelPresetAsync(
        string provider,
        string model,
        string reasoningEffort,
        bool fastMode,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        var effort = NormalizeReasoningEffort(reasoningEffort);
        var normalizedProvider = provider.Trim();
        var normalizedModel = model.Trim();
        var preset = new AgentModelPresetSettings(normalizedProvider, normalizedModel, effort, fastMode);

        await WithWriteLockAsync(async () =>
        {
            var snapshot = await LoadAsync(cancellationToken).ConfigureAwait(false);
            var values = ReadModelPresetNodes(snapshot.Resolve("model.presets"));
            values[ModelVisibilityKey(normalizedProvider, normalizedModel)] = new Dictionary<string, object?>
            {
                ["reasoning_effort"] = effort,
                ["fast_mode"] = fastMode,
            };
            await _config.SetAsync("model.presets", values, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);

        PublishConfigurationChanged("model.presets");

        return preset;
    }

    public async Task<AgentMoaConfigurationSettings> GetMoaConfigurationAsync(
        CancellationToken cancellationToken = default)
    {
        var snapshot = await LoadAsync(cancellationToken).ConfigureAwait(false);
        return ToMoaSettings(MoaConfiguration.Parse(snapshot.Resolve("moa")));
    }

    public async Task<AgentMoaConfigurationSettings> SaveMoaConfigurationAsync(
        AgentMoaConfigurationSettings configuration,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (configuration.Presets.Count == 0)
        {
            throw new ArgumentException("At least one Mixture of Agents preset is required.", nameof(configuration));
        }

        var presets = new Dictionary<string, MoaPreset>(StringComparer.Ordinal);
        foreach (var value in configuration.Presets)
        {
            var name = value.Name?.Trim() ?? string.Empty;
            if (name.Length == 0 || presets.ContainsKey(name))
            {
                throw new ArgumentException("Mixture of Agents preset names must be non-empty and unique.", nameof(configuration));
            }

            if (value.ReferenceModels.Count == 0)
            {
                throw new ArgumentException($"Preset '{name}' needs at least one reference model.", nameof(configuration));
            }

            var references = value.ReferenceModels
                .Select(slot => ValidateMoaSlot(slot, $"preset '{name}' reference"))
                .ToArray();
            var aggregator = ValidateMoaSlot(value.Aggregator, $"preset '{name}' aggregator");
            var fanout = value.Fanout?.Trim().ToLowerInvariant();
            if (fanout is not ("per_iteration" or "user_turn"))
            {
                throw new ArgumentException($"Preset '{name}' has an invalid fan-out cadence.", nameof(configuration));
            }

            if (value.ReferenceTemperature is { } referenceTemperature && !double.IsFinite(referenceTemperature)
                || value.AggregatorTemperature is { } aggregatorTemperature && !double.IsFinite(aggregatorTemperature))
            {
                throw new ArgumentException($"Preset '{name}' has a non-finite temperature.", nameof(configuration));
            }

            if (value.ReferenceMaxTokens is <= 0)
            {
                throw new ArgumentException($"Preset '{name}' reference token cap must be positive or empty.", nameof(configuration));
            }

            presets[name] = new MoaPreset(
                name,
                value.Enabled,
                references,
                aggregator,
                value.ReferenceTemperature,
                value.AggregatorTemperature,
                value.ReferenceMaxTokens,
                fanout);
        }

        var defaultName = configuration.DefaultPreset?.Trim() ?? string.Empty;
        if (!presets.ContainsKey(defaultName))
        {
            throw new ArgumentException("The default Mixture of Agents preset must exist.", nameof(configuration));
        }

        var activeName = configuration.ActivePreset?.Trim() ?? string.Empty;
        if (activeName.Length > 0 && !presets.ContainsKey(activeName))
        {
            throw new ArgumentException("The active Mixture of Agents preset must exist or be empty.", nameof(configuration));
        }

        var normalized = new MoaConfiguration(
            defaultName,
            activeName,
            configuration.SaveTraces,
            configuration.TraceDirectory?.Trim() ?? string.Empty,
            presets);
        await WithWriteLockAsync(
            () => _config.SetAsync("moa", normalized.ToConfigTree(), cancellationToken),
            cancellationToken).ConfigureAwait(false);
        PublishConfigurationChanged("moa");
        return ToMoaSettings(normalized);
    }

    public async Task<AgentModelCatalog> SetModelVisibilityAsync(
        string provider,
        string model,
        bool isVisible,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        var snapshot = await LoadAsync(cancellationToken).ConfigureAwait(false);
        var hidden = new HashSet<string>(Strings(snapshot.Resolve("model.hidden")), StringComparer.OrdinalIgnoreCase);
        var key = ModelVisibilityKey(provider, model);
        if (isVisible)
        {
            hidden.Remove(key);
        }
        else
        {
            hidden.Add(key);
        }

        await WithWriteLockAsync(
            () => _config.SetAsync("model.hidden", hidden.Order(StringComparer.Ordinal).ToArray(), cancellationToken),
            cancellationToken).ConfigureAwait(false);
        PublishConfigurationChanged("model.hidden");
        return await GetModelCatalogAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static AgentMoaConfigurationSettings ToMoaSettings(MoaConfiguration value) => new(
        value.DefaultPreset,
        value.ActivePreset,
        value.SaveTraces,
        value.TraceDirectory,
        value.Presets.Values.Select(preset => new AgentMoaPresetSettings(
            preset.Name,
            preset.Enabled,
            preset.ReferenceModels.Select(ToMoaSlotSettings).ToArray(),
            ToMoaSlotSettings(preset.Aggregator),
            preset.ReferenceTemperature,
            preset.AggregatorTemperature,
            preset.ReferenceMaxTokens,
            preset.Fanout)).ToArray());

    private static AgentMoaModelSlotSettings ToMoaSlotSettings(MoaModelSlot value)
        => new(value.Provider, value.Model, value.ReasoningEffort ?? string.Empty, value.MaxTokens);

    private static MoaModelSlot ValidateMoaSlot(AgentMoaModelSlotSettings value, string label)
    {
        ArgumentNullException.ThrowIfNull(value);
        var provider = value.Provider?.Trim() ?? string.Empty;
        var model = value.Model?.Trim() ?? string.Empty;
        if (provider.Length == 0 || model.Length == 0)
        {
            throw new ArgumentException($"The {label} provider and model are required.");
        }

        if (provider.Equals("moa", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"The {label} cannot recursively target the Mixture of Agents provider.");
        }

        var effort = value.ReasoningEffort?.Trim().ToLowerInvariant() ?? string.Empty;
        if (effort.Length > 0
            && effort is not ("none" or "minimal" or "low" or "medium" or "high" or "xhigh" or "max" or "ultra"))
        {
            throw new ArgumentException($"The {label} reasoning effort is invalid.");
        }

        if (value.MaxTokens is <= 0)
        {
            throw new ArgumentException($"The {label} token cap must be positive or empty.");
        }

        return new MoaModelSlot(
            provider,
            model,
            effort.Length == 0 ? null : effort,
            value.MaxTokens);
    }

    public async Task<IReadOnlyList<AgentProviderAccountSettings>> GetProviderAccountsAsync(
        CancellationToken cancellationToken = default)
    {
        var root = await new AuthJsonStore(_home).ReadAsync(cancellationToken).ConfigureAwait(false);
        var providers = root["providers"] as JsonObject;
        var apiProviders = (await GetProvidersAsync(cancellationToken).ConfigureAwait(false))
            .ToDictionary(item => item.Id, StringComparer.OrdinalIgnoreCase);
        var rows = new List<AgentProviderAccountSettings>();

        foreach (var definition in AccountDefinitions)
        {
            var stored = FindObject(providers, RuntimeProviderId(definition.Id));
            var hasStoredToken = HasUsableToken(stored)
                                 && (!string.Equals(
                                         definition.Id,
                                         "anthropic",
                                         StringComparison.OrdinalIgnoreCase)
                                     || stored is not null
                                     && LLATIA.Agent.Secrets.AnthropicOAuthSecretSource
                                         .LooksLikeOAuthState(stored));
            var externalPath = FindExternalCredentialPath(definition.Id);
            var apiConfigured = apiProviders.TryGetValue(RuntimeProviderId(definition.Id), out var provider)
                                && provider.IsConfigured
                                && provider.MaskedKey != "Not configured";
            var connected = hasStoredToken
                            || externalPath is not null
                            || definition.Flow != "external" && apiConfigured;
            var source = hasStoredToken
                ? $"{_home.AuthJsonPath} · {RuntimeProviderId(definition.Id)}"
                : externalPath
                  ?? (apiConfigured ? provider!.KeyEnvironmentVariable : string.Empty);
            var owned = hasStoredToken;
            rows.Add(new AgentProviderAccountSettings(
                definition.Id,
                definition.Name,
                definition.Flow,
                definition.CliCommand,
                definition.DocsUrl,
                connected,
                definition.Featured,
                owned,
                connected ? "Connected" : definition.Flow == "external" ? "Managed by provider CLI" : "Not connected",
                source,
                connected && !owned ? "Managed outside LLATIA; disconnect it in that provider's CLI or API Keys." : string.Empty,
                hasStoredToken || externalPath is not null));
        }

        return rows;
    }

    public async Task<AgentProviderLoginStart> StartProviderLoginAsync(
        string providerId,
        CancellationToken cancellationToken = default)
    {
        var definition = FindAccount(providerId);
        RemoveExpiredOAuthSessions();
        if (definition.Flow == "external")
        {
            if (string.IsNullOrWhiteSpace(definition.CliCommand))
                throw new NotSupportedException($"LLATIA cannot initiate {definition.Name} authorization. Use the provider's API key or an existing configured credential.");
            return new AgentProviderLoginStart(
                definition.Id,
                definition.Name,
                definition.Flow,
                string.Empty,
                string.Empty,
                string.Empty,
                definition.CliCommand,
                0,
                $"Run `{definition.CliCommand}` in a terminal, then return here and choose \"I've signed in\".");
        }

        return definition.Id switch
        {
            "openrouter" => await StartOpenRouterLoginAsync(definition, cancellationToken).ConfigureAwait(false),
            "openai-codex" => await StartCodexLoginAsync(definition, cancellationToken).ConfigureAwait(false),
            "nous" => await StartNousLoginAsync(definition, cancellationToken).ConfigureAwait(false),
            _ => throw new NotSupportedException($"Provider login is not implemented for '{definition.Id}'."),
        };
    }

    public Task<AgentProviderLoginStatus> PollProviderLoginAsync(
        string providerId,
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_oauthSessions.TryGetValue(sessionId, out var session)
            || !string.Equals(session.ProviderId, providerId, StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(new AgentProviderLoginStatus(providerId, sessionId, "expired", "Login session was not found or expired."));
        }

        return Task.FromResult(new AgentProviderLoginStatus(providerId, sessionId, session.Status, session.Message));
    }

    public Task<AgentProviderLoginStatus> SubmitProviderLoginCodeAsync(
        string providerId,
        string sessionId,
        string code,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new AgentProviderLoginStatus(
            providerId,
            sessionId,
            "unsupported",
            "In-app Anthropic code exchange is disabled. Connect with `claude setup-token`."));
    }

    public Task CancelProviderLoginAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_oauthSessions.TryRemove(sessionId, out var session))
        {
            session.Cancellation.Cancel();
            session.Cancellation.Dispose();
        }

        return Task.CompletedTask;
    }

    public async Task<bool> DisconnectProviderAccountAsync(
        string providerId,
        CancellationToken cancellationToken = default)
    {
        var runtimeId = RuntimeProviderId(providerId);
        var removed = false;
        await new AuthJsonStore(_home).UpdateAsync(root =>
        {
            if (root["providers"] is JsonObject providers)
            {
                var key = providers.Select(pair => pair.Key)
                    .FirstOrDefault(key => string.Equals(key, runtimeId, StringComparison.OrdinalIgnoreCase));
                if (key is not null)
                {
                    removed = providers.Remove(key);
                }
            }

            if (string.Equals(ReadNodeString(root["active_provider"]), runtimeId, StringComparison.OrdinalIgnoreCase))
            {
                root["active_provider"] = null;
            }
        }, cancellationToken).ConfigureAwait(false);
        return removed;
    }

    private async Task<AgentProviderLoginStart> StartCodexLoginAsync(
        AccountDefinition definition,
        CancellationToken cancellationToken)
    {
        using var response = await AccountHttpClient.PostAsJsonAsync(
            "https://auth.openai.com/api/accounts/deviceauth/usercode",
            new { client_id = OpenAiCodexOAuthTokenRefresher.ClientId },
            cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"OpenAI device login could not start (HTTP {(int)response.StatusCode}).");
        }

        using var document = await JsonDocument.ParseAsync(
            await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        var userCode = ReadJsonString(document.RootElement, "user_code");
        var deviceAuthId = ReadJsonString(document.RootElement, "device_auth_id");
        if (string.IsNullOrWhiteSpace(userCode) || string.IsNullOrWhiteSpace(deviceAuthId))
        {
            throw new InvalidOperationException("OpenAI device login returned an incomplete response.");
        }

        var interval = Math.Max(3, ReadJsonInt(document.RootElement, "interval", 5));
        var session = CreateOAuthSession(definition.Id, definition.Flow);
        session.UserCode = userCode;
        session.DeviceCode = deviceAuthId;
        session.PollInterval = interval;
        session.Message = "Enter the code in the browser. LLATIA will connect automatically after approval.";
        _ = Task.Run(() => RunCodexLoginAsync(session), CancellationToken.None);
        return new AgentProviderLoginStart(
            definition.Id,
            definition.Name,
            definition.Flow,
            session.Id,
            "https://auth.openai.com/codex/device",
            userCode,
            string.Empty,
            interval,
            session.Message);
    }

    private async Task RunCodexLoginAsync(OAuthSession session)
    {
        try
        {
            var deadline = DateTimeOffset.UtcNow + OAuthLifetime;
            JsonElement tokenExchange = default;
            var approved = false;
            while (DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(TimeSpan.FromSeconds(session.PollInterval), session.Cancellation.Token).ConfigureAwait(false);
                using var response = await AccountHttpClient.PostAsJsonAsync(
                    "https://auth.openai.com/api/accounts/deviceauth/token",
                    new { device_auth_id = session.DeviceCode, user_code = session.UserCode },
                    session.Cancellation.Token).ConfigureAwait(false);
                if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
                {
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    throw new HttpRequestException($"OpenAI device polling failed with HTTP {(int)response.StatusCode}.");
                }

                using var document = await JsonDocument.ParseAsync(
                    await response.Content.ReadAsStreamAsync(session.Cancellation.Token).ConfigureAwait(false),
                    cancellationToken: session.Cancellation.Token).ConfigureAwait(false);
                tokenExchange = document.RootElement.Clone();
                approved = true;
                break;
            }

            if (!approved)
            {
                session.Status = "expired";
                session.Message = "The OpenAI device code expired before approval.";
                return;
            }

            var authorizationCode = ReadJsonString(tokenExchange, "authorization_code");
            var verifier = ReadJsonString(tokenExchange, "code_verifier");
            if (string.IsNullOrWhiteSpace(authorizationCode) || string.IsNullOrWhiteSpace(verifier))
            {
                throw new InvalidOperationException("OpenAI approval returned an incomplete exchange response.");
            }

            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = authorizationCode,
                ["redirect_uri"] = "https://auth.openai.com/deviceauth/callback",
                ["client_id"] = OpenAiCodexOAuthTokenRefresher.ClientId,
                ["code_verifier"] = verifier,
            });
            using var tokenResponse = await AccountHttpClient.PostAsync(
                "https://auth.openai.com/oauth/token",
                form,
                session.Cancellation.Token).ConfigureAwait(false);
            if (!tokenResponse.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"OpenAI token exchange failed with HTTP {(int)tokenResponse.StatusCode}.");
            }

            using var tokens = await JsonDocument.ParseAsync(
                await tokenResponse.Content.ReadAsStreamAsync(session.Cancellation.Token).ConfigureAwait(false),
                cancellationToken: session.Cancellation.Token).ConfigureAwait(false);
            var access = ReadJsonString(tokens.RootElement, "access_token");
            if (!ProviderCredential.IsUsableSecret(access))
            {
                throw new InvalidOperationException("OpenAI token exchange did not return an access token.");
            }

            await SaveOAuthTokensAsync(
                "openai-codex",
                access!,
                ReadJsonString(tokens.RootElement, "refresh_token"),
                new JsonObject
                {
                    ["base_url"] = "https://chatgpt.com/backend-api/codex",
                    ["last_refresh"] = DateTimeOffset.UtcNow.ToString("O"),
                    ["auth_mode"] = "chatgpt",
                    ["source"] = "device-code",
                },
                session.Cancellation.Token).ConfigureAwait(false);
            session.Status = "approved";
            session.Message = "OpenAI account connected.";
        }
        catch (OperationCanceledException)
        {
            session.Status = "cancelled";
            session.Message = "Login cancelled.";
        }
        catch (Exception exception)
        {
            session.Status = "error";
            session.Message = $"OpenAI login failed ({exception.GetType().Name}).";
        }
    }

    private async Task<AgentProviderLoginStart> StartNousLoginAsync(
        AccountDefinition definition,
        CancellationToken cancellationToken)
    {
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = "hermes-cli",
            ["scope"] = "inference:invoke",
        });
        using var response = await AccountHttpClient.PostAsync(
            "https://portal.nousresearch.com/api/oauth/device/code",
            form,
            cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Nous Portal login could not start (HTTP {(int)response.StatusCode}).");
        }

        using var document = await JsonDocument.ParseAsync(
            await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        var deviceCode = ReadJsonString(document.RootElement, "device_code");
        var userCode = ReadJsonString(document.RootElement, "user_code");
        var browserUrl = ReadJsonString(document.RootElement, "verification_uri_complete")
                         ?? ReadJsonString(document.RootElement, "verification_uri");
        if (string.IsNullOrWhiteSpace(deviceCode) || string.IsNullOrWhiteSpace(userCode) || string.IsNullOrWhiteSpace(browserUrl))
        {
            throw new InvalidOperationException("Nous Portal returned an incomplete device-code response.");
        }

        var interval = Math.Max(1, ReadJsonInt(document.RootElement, "interval", 2));
        var expires = Math.Max(60, ReadJsonInt(document.RootElement, "expires_in", 900));
        var session = CreateOAuthSession(definition.Id, definition.Flow);
        session.DeviceCode = deviceCode;
        session.UserCode = userCode;
        session.PollInterval = interval;
        session.ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(expires);
        session.Message = "Approve access in Nous Portal. LLATIA will connect automatically.";
        _ = Task.Run(() => RunNousLoginAsync(session), CancellationToken.None);
        return new AgentProviderLoginStart(
            definition.Id,
            definition.Name,
            definition.Flow,
            session.Id,
            browserUrl,
            userCode,
            string.Empty,
            interval,
            session.Message);
    }

    private async Task RunNousLoginAsync(OAuthSession session)
    {
        try
        {
            while (DateTimeOffset.UtcNow < session.ExpiresAt)
            {
                using var form = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
                    ["client_id"] = "hermes-cli",
                    ["device_code"] = session.DeviceCode,
                });
                using var response = await AccountHttpClient.PostAsync(
                    "https://portal.nousresearch.com/api/oauth/token",
                    form,
                    session.Cancellation.Token).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    using var tokens = await JsonDocument.ParseAsync(
                        await response.Content.ReadAsStreamAsync(session.Cancellation.Token).ConfigureAwait(false),
                        cancellationToken: session.Cancellation.Token).ConfigureAwait(false);
                    var access = ReadJsonString(tokens.RootElement, "access_token");
                    if (!ProviderCredential.IsUsableSecret(access))
                    {
                        throw new InvalidOperationException("Nous Portal did not return an access token.");
                    }

                    await SaveOAuthTokensAsync(
                        "nous",
                        access!,
                        ReadJsonString(tokens.RootElement, "refresh_token"),
                        new JsonObject
                        {
                            ["portal_base_url"] = "https://portal.nousresearch.com",
                            ["inference_base_url"] = ReadJsonString(tokens.RootElement, "inference_base_url")
                                                     ?? "https://inference-api.nousresearch.com/v1",
                            ["client_id"] = "hermes-cli",
                            ["scope"] = ReadJsonString(tokens.RootElement, "scope") ?? "inference:invoke",
                            ["source"] = "device_code",
                        },
                        session.Cancellation.Token).ConfigureAwait(false);
                    session.Status = "approved";
                    session.Message = "Nous Portal account connected.";
                    return;
                }

                var error = await ReadOAuthErrorAsync(response, session.Cancellation.Token).ConfigureAwait(false);
                if (error == "authorization_pending")
                {
                    await Task.Delay(TimeSpan.FromSeconds(session.PollInterval), session.Cancellation.Token).ConfigureAwait(false);
                    continue;
                }

                if (error == "slow_down")
                {
                    session.PollInterval = Math.Min(30, session.PollInterval + 1);
                    await Task.Delay(TimeSpan.FromSeconds(session.PollInterval), session.Cancellation.Token).ConfigureAwait(false);
                    continue;
                }

                throw new HttpRequestException("Nous Portal rejected the device login request.");
            }

            session.Status = "expired";
            session.Message = "The Nous Portal device code expired before approval.";
        }
        catch (OperationCanceledException)
        {
            session.Status = "cancelled";
            session.Message = "Login cancelled.";
        }
        catch (Exception exception)
        {
            session.Status = "error";
            session.Message = $"Nous Portal login failed ({exception.GetType().Name}).";
        }
    }

    private async Task SaveOAuthTokensAsync(
        string providerId,
        string accessToken,
        string? refreshToken,
        JsonObject metadata,
        CancellationToken cancellationToken)
    {
        await new AuthJsonStore(_home).UpdateAsync(root =>
        {
            var providers = root["providers"] as JsonObject ?? new JsonObject();
            root["providers"] = providers;
            var state = metadata.DeepClone() as JsonObject ?? new JsonObject();
            state["access_token"] = accessToken;
            if (ProviderCredential.IsUsableSecret(refreshToken))
            {
                state["refresh_token"] = refreshToken;
            }

            providers[providerId] = state;
            root["active_provider"] = providerId;
        }, cancellationToken).ConfigureAwait(false);
        if (providerId == "openrouter")
            await DotEnvFile.RemoveAsync(_home.EnvPath, "OPENROUTER_API_KEY", cancellationToken).ConfigureAwait(false);
    }

    private async Task<AgentModelRefreshReceipt> TryRefreshModelsAsync(
        ProviderDefinition definition,
        CancellationToken cancellationToken)
    {
        AgentModelRefreshReceipt Receipt(
            bool succeeded,
            string outcomeCode,
            IReadOnlyList<string>? models = null)
            => new(definition.Id, succeeded, outcomeCode, models ?? [], DateTimeOffset.UtcNow);

        try
        {
            var snapshot = await LoadAsync(cancellationToken).ConfigureAwait(false);
            var resolved = await CreateDesktopProviderResolver(snapshot).ResolveAsync(
                new ProviderResolutionRequest { Provider = definition.Id },
                cancellationToken).ConfigureAwait(false);
            var credential = resolved.Credential;
            var effectiveBaseUrl = resolved.BaseUrl;
            if (definition.Id == "openai-codex" && credential is not null)
            {
                using var request = new HttpRequestMessage(
                    HttpMethod.Get,
                    "https://chatgpt.com/backend-api/codex/models?client_version=1.0.0");
                using var response = await SendAccountRequestAsync(
                    request,
                    credential,
                    cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    return Receipt(false, $"http_{(int)response.StatusCode}");
                }

                using var document = await JsonDocument.ParseAsync(
                    await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false),
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                return Receipt(true, "live_response", ReadModelIds(document.RootElement, "models", "slug"));
            }

            if (string.IsNullOrWhiteSpace(effectiveBaseUrl)
                || (!definition.AllowsAnonymous && credential is null))
            {
                return Receipt(false, "provider_not_probeable");
            }

            if (definition.ApiMode == ModelProviderApiMode.AnthropicMessages
                && string.Equals(definition.Id, "anthropic", StringComparison.OrdinalIgnoreCase))
            {
                var anthropicBaseUrl = effectiveBaseUrl.TrimEnd('/');
                var modelsUrl = anthropicBaseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
                    ? anthropicBaseUrl + "/models"
                    : anthropicBaseUrl + "/v1/models";
                using var modelsRequest = new HttpRequestMessage(HttpMethod.Get, modelsUrl);
                modelsRequest.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
                using var modelsResponse = await SendAnthropicModelsRequestAsync(
                    modelsRequest,
                    credential!,
                    cancellationToken).ConfigureAwait(false);
                if (!modelsResponse.IsSuccessStatusCode)
                {
                    return Receipt(false, $"http_{(int)modelsResponse.StatusCode}");
                }

                using var modelsDocument = await JsonDocument.ParseAsync(
                    await modelsResponse.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false),
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                return Receipt(true, "live_response", ReadModelIds(modelsDocument.RootElement, "data", "id"));
            }

            var modelsBaseUrl = KimiEndpointPolicy.IsKimiProvider(definition.Id)
                ? KimiEndpointPolicy.ResolveModelsBaseUrl(effectiveBaseUrl)
                : effectiveBaseUrl.TrimEnd('/');
            using var listRequest = new HttpRequestMessage(HttpMethod.Get, modelsBaseUrl + "/models");
            using var listResponse = await SendAccountRequestAsync(
                listRequest,
                credential,
                cancellationToken).ConfigureAwait(false);
            if (!listResponse.IsSuccessStatusCode)
            {
                return Receipt(false, $"http_{(int)listResponse.StatusCode}");
            }

            using var listDocument = await JsonDocument.ParseAsync(
                await listResponse.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            var models = ReadModelIds(listDocument.RootElement, "data", "id");
            IReadOnlyList<string> filtered = KimiEndpointPolicy.IsKimiProvider(definition.Id)
                ? KimiEndpointPolicy.FilterDiscoveredModels(definition.Id, effectiveBaseUrl, models)
                : models;
            if (string.Equals(definition.Id, "nous", StringComparison.OrdinalIgnoreCase))
            {
                var recommendations = await TryReadNousRecommendedModelsAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (recommendations.Count > 0)
                {
                    filtered = filtered
                        .Concat(recommendations)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                }
            }

            return Receipt(true, "live_response", filtered);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is HttpRequestException
                or JsonException
                or TaskCanceledException
                or ProviderResolutionException
                or UriFormatException)
        {
            return Receipt(false, exception.GetType().Name);
        }
    }

    private async Task<IReadOnlyList<string>> TryReadNousRecommendedModelsAsync(
        CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                "https://portal.nousresearch.com/api/nous/recommended-models");
            using var response = await AccountHttpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode
                || response.Content.Headers.ContentLength is > MaximumNousRecommendationBytes)
            {
                return [];
            }

            await using var input = await response.Content.ReadAsStreamAsync(cancellationToken)
                .ConfigureAwait(false);
            using var output = new MemoryStream();
            var buffer = new byte[16 * 1024];
            while (output.Length <= MaximumNousRecommendationBytes)
            {
                var remaining = (int)Math.Min(
                    buffer.Length,
                    MaximumNousRecommendationBytes + 1L - output.Length);
                var read = await input.ReadAsync(
                    buffer.AsMemory(0, remaining),
                    cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken)
                    .ConfigureAwait(false);
            }

            if (output.Length > MaximumNousRecommendationBytes)
            {
                return [];
            }

            using var document = JsonDocument.Parse(output.ToArray());
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return [];
            }

            var models = new List<string>();
            foreach (var tier in new[] { "freeRecommendedModels", "paidRecommendedModels" })
            {
                if (!document.RootElement.TryGetProperty(tier, out var entries)
                    || entries.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var entry in entries.EnumerateArray())
                {
                    if (entry.ValueKind == JsonValueKind.Object
                        && entry.TryGetProperty("modelName", out var value)
                        && value.ValueKind == JsonValueKind.String
                        && value.GetString()?.Trim() is { Length: > 0 and <= 512 } model)
                    {
                        models.Add(model);
                    }
                }
            }

            return models.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is HttpRequestException
                or JsonException
                or IOException
                or TaskCanceledException
                or InvalidOperationException)
        {
            return [];
        }
    }

    private async Task<HttpResponseMessage> SendAccountRequestAsync(
        HttpRequestMessage request,
        ProviderCredential? credential,
        CancellationToken cancellationToken)
    {
        if (credential is null)
        {
            return await AccountHttpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        return await credential.UseAsync(
            async (material, leaseToken) =>
            {
                var secret = new string(material.Span);
                var codexCatalogRequest = request.RequestUri is { } requestUri
                    && requestUri.Host.Equals("chatgpt.com", StringComparison.OrdinalIgnoreCase)
                    && requestUri.AbsolutePath.Equals(
                        "/backend-api/codex/models",
                        StringComparison.OrdinalIgnoreCase);
                if (codexCatalogRequest)
                {
                    CodexOAuthModelCatalog.ApplyRequestHeaders(request, secret);
                }
                else
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue(
                        "Bearer",
                        secret);
                }

                try
                {
                    return await AccountHttpClient.SendAsync(request, leaseToken).ConfigureAwait(false);
                }
                finally
                {
                    request.Headers.Authorization = null;
                    if (codexCatalogRequest)
                    {
                        request.Headers.Remove("ChatGPT-Account-ID");
                        request.Headers.Remove("originator");
                        request.Headers.Remove("User-Agent");
                    }
                }
            },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendAnthropicModelsRequestAsync(
        HttpRequestMessage request,
        ProviderCredential credential,
        CancellationToken cancellationToken)
    {
        return await credential.UseAsync(
            async (material, leaseToken) =>
            {
                var secret = new string(material.Span);
                var usesBearer = secret.StartsWith("sk-ant-oat", StringComparison.OrdinalIgnoreCase)
                                 || credential.Source.Contains("oauth", StringComparison.OrdinalIgnoreCase);
                if (usesBearer)
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
                }
                else
                {
                    request.Headers.TryAddWithoutValidation("x-api-key", secret);
                }
                try
                {
                    return await AccountHttpClient.SendAsync(request, leaseToken).ConfigureAwait(false);
                }
                finally
                {
                    request.Headers.Authorization = null;
                    request.Headers.Remove("x-api-key");
                }
            },
            cancellationToken).ConfigureAwait(false);
    }

    private string ModelCachePath => Path.Combine(_home.Directory, "provider_models_cache.json");

    private async Task<Dictionary<string, IReadOnlyList<string>>> ReadModelCacheAsync(
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(ModelCachePath))
        {
            return result;
        }

        try
        {
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(ModelCachePath, cancellationToken).ConfigureAwait(false));
            var root = document.RootElement;
            if (root.TryGetProperty("providers", out var providers) && providers.ValueKind == JsonValueKind.Object)
            {
                root = providers;
            }

            if (root.ValueKind != JsonValueKind.Object)
            {
                return result;
            }

            foreach (var provider in root.EnumerateObject())
            {
                if (provider.Value.ValueKind == JsonValueKind.Array)
                {
                    result[provider.Name] = provider.Value.EnumerateArray()
                        .Where(item => item.ValueKind == JsonValueKind.String)
                        .Select(item => item.GetString() ?? string.Empty)
                        .Where(item => item.Length > 0)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
        }

        return result;
    }

    private async Task WriteModelCacheAsync(
        IReadOnlyDictionary<string, IReadOnlyList<string>> providers,
        CancellationToken cancellationToken)
    {
        _home.EnsureDirectoryStructure();
        var payload = new
        {
            updated_at = DateTimeOffset.UtcNow,
            providers = providers.ToDictionary(pair => pair.Key, pair => pair.Value),
        };
        var temporary = ModelCachePath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(
                temporary,
                JsonSerializer.Serialize(payload, PendingJsonOptions),
                new UTF8Encoding(false),
                cancellationToken).ConfigureAwait(false);
            File.Move(temporary, ModelCachePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    private OAuthSession CreateOAuthSession(string providerId, string flow)
    {
        var session = new OAuthSession
        {
            Id = Base64Url(RandomNumberGenerator.GetBytes(16)),
            ProviderId = providerId,
            Flow = flow,
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow + OAuthLifetime,
        };
        _oauthSessions[session.Id] = session;
        return session;
    }

    private void RemoveExpiredOAuthSessions()
    {
        foreach (var pair in _oauthSessions)
        {
            if (pair.Value.ExpiresAt <= DateTimeOffset.UtcNow
                && _oauthSessions.TryRemove(pair.Key, out var expired))
            {
                expired.Cancellation.Cancel();
                expired.Cancellation.Dispose();
            }
        }
    }

    private static AccountDefinition FindAccount(string providerId)
        => AccountDefinitions.FirstOrDefault(item => string.Equals(item.Id, providerId, StringComparison.OrdinalIgnoreCase))
           ?? throw new KeyNotFoundException($"Provider account '{providerId}' is not known.");

    private static string RuntimeProviderId(string accountId)
        => accountId == "claude-code" ? "anthropic" : accountId;

    private static int ProviderOrder(string id)
        => id switch
        {
            "nous" => 0,
            "openai-codex" => 1,
            "openai-api" => 2,
            "anthropic" => 3,
            "openrouter" => 4,
            _ => 20,
        };

    private static string ModelVisibilityKey(string provider, string model)
        => $"{provider.Trim().ToLowerInvariant()}::{model.Trim()}";

    private static string? FindFastVariant(string model, IReadOnlyDictionary<string, string> models)
    {
        if (model.EndsWith("-fast", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var candidate = model + "-fast";
        return models.GetValueOrDefault(candidate);
    }

    private static Dictionary<string, object?> ReadModelPresetNodes(object? value)
    {
        if (value is IReadOnlyDictionary<string, object?> readOnly)
        {
            return readOnly.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        }

        if (value is IDictionary<string, object?> values)
        {
            return values.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        }

        return new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
    }

    private static IReadOnlyDictionary<string, AgentModelPresetSettings> ReadModelPresets(object? value)
    {
        var presets = new Dictionary<string, AgentModelPresetSettings>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in ReadModelPresetNodes(value))
        {
            var fields = pair.Value switch
            {
                IReadOnlyDictionary<string, object?> readOnly => readOnly,
                IDictionary<string, object?> dictionary => new Dictionary<string, object?>(dictionary),
                _ => null,
            };
            if (fields is null)
            {
                continue;
            }

            fields.TryGetValue("reasoning_effort", out var effortValue);
            fields.TryGetValue("fast_mode", out var fastValue);
            var effort = Text(effortValue).ToLowerInvariant();
            if (!ReasoningEfforts.Contains(effort, StringComparer.Ordinal))
            {
                effort = "medium";
            }

            var separator = pair.Key.IndexOf("::", StringComparison.Ordinal);
            var provider = separator > 0 ? pair.Key[..separator] : string.Empty;
            var model = separator > 0 && separator < pair.Key.Length - 2
                ? pair.Key[(separator + 2)..]
                : pair.Key;
            presets[pair.Key] = new AgentModelPresetSettings(provider, model, effort, IsTrue(fastValue));
        }

        return presets;
    }

    private static bool SupportsFastMode(string model)
        => ModelFastModeConfiguration.SupportsParameter(model);

    private static string NormalizeReasoningEffort(
        ModelReasoningCapabilities capability,
        string? effort)
    {
        if (!capability.SupportsReasoning)
        {
            return "none";
        }

        var normalized = effort?.Trim().ToLowerInvariant();
        if (!ReasoningEfforts.Contains(normalized, StringComparer.Ordinal))
        {
            normalized = "medium";
        }

        if (normalized == "none" && capability.RequiresReasoning)
        {
            normalized = capability.SupportedEfforts.FirstOrDefault() ?? "medium";
        }

        if (normalized != "none"
            && capability.SupportedEfforts.Count > 0
            && !capability.SupportedEfforts.Contains(normalized, StringComparer.OrdinalIgnoreCase))
        {
            normalized = capability.SupportedEfforts.FirstOrDefault(value =>
                             value.Equals("medium", StringComparison.OrdinalIgnoreCase))
                         ?? capability.SupportedEfforts[0];
        }

        return normalized ?? "medium";
    }

    private static string NormalizeToggleReasoning(string? effort)
        => effort?.Trim().ToLowerInvariant() switch {
            "none" or "off" => "none", "low" => "low", "xhigh" => "xhigh",
            "high" or "medium" => "high", _ => "none"
        };

    private static JsonObject? FindObject(JsonObject? parent, string key)
    {
        if (parent is null)
        {
            return null;
        }

        return parent.FirstOrDefault(pair => string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase)).Value as JsonObject;
    }

    private static bool HasUsableToken(JsonObject? state)
        => state is not null && new[] { "agent_key", "access_token", "api_key", "token", "oauth_token" }
            .Select(field => ReadNodeString(state[field]))
            .Any(ProviderCredential.IsUsableSecret);

    private static string? FindExternalCredentialPath(string providerId)
    {
        var user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var paths = providerId switch
        {
            "openai-codex" => new[] { Path.Combine(user, ".codex", "auth.json") },
            "qwen-oauth" => new[] { Path.Combine(user, ".qwen", "oauth_creds.json"), Path.Combine(user, ".qwen", "auth.json") },
            "anthropic" or "claude-code" => new[] { Path.Combine(user, ".claude", ".credentials.json") },
            _ => [],
        };
        return paths.FirstOrDefault(File.Exists);
    }

    private static IReadOnlyList<string> ReadModelIds(JsonElement root, string arrayName, string idName)
    {
        if (!root.TryGetProperty(arrayName, out var array) || array.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return array.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.Object)
            .Where(item => !item.TryGetProperty("visibility", out var visibility)
                           || visibility.ValueKind != JsonValueKind.String
                           || visibility.GetString() is not ("hide" or "hidden"))
            .Select(item => ReadJsonString(item, idName) ?? string.Empty)
            .Where(item => item.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string? ReadJsonString(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object
           && element.TryGetProperty(name, out var value)
           && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int ReadJsonInt(JsonElement element, string name, int fallback)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
        {
            return fallback;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
        {
            return number;
        }

        return value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out number)
            ? number
            : fallback;
    }

    private static string? ReadNodeString(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static async Task<string> ReadOAuthErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            using var document = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            return ReadJsonString(document.RootElement, "error") ?? string.Empty;
        }
        catch (JsonException)
        {
            return string.Empty;
        }
    }

    private static string Base64Url(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed record AccountDefinition(
        string Id,
        string Name,
        string Flow,
        string CliCommand,
        string DocsUrl,
        bool Featured = false);

    private sealed class OAuthSession
    {
        public required string Id { get; init; }
        public required string ProviderId { get; init; }
        public required string Flow { get; init; }
        public required DateTimeOffset CreatedAt { get; init; }
        public DateTimeOffset ExpiresAt { get; set; }
        public CancellationTokenSource Cancellation { get; } = new();
        public string Status { get; set; } = "pending";
        public string Message { get; set; } = string.Empty;
        public string DeviceCode { get; set; } = string.Empty;
        public string UserCode { get; set; } = string.Empty;
        public int PollInterval { get; set; } = 2;
    }
}
