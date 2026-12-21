using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLATIA.Agent.Config;
using LLATIA.Agent.Providers;

namespace LLATIA.Agent.Credentials;

public sealed record ProviderCredentialLifecycleResult(
    string EnvironmentVariable,
    bool EnvironmentChanged,
    IReadOnlyList<string> Providers,
    IReadOnlyList<string> PoolPrunedProviders,
    IReadOnlyList<string> ConfigPaths,
    IReadOnlyList<string> InvalidatedModelCacheProviders);

public sealed class ProviderCredentialLifecycle
{
    private const string CredentialPoolProperty = "credential_pool";
    private const string SuppressedSourcesProperty = "suppressed_sources";
    private const string ProviderModelsCacheFileName = "provider_models_cache.json";

    private readonly AgentHome _home;
    private readonly AgentConfigStore _config;
    private readonly AuthJsonStore _authStore;

    public ProviderCredentialLifecycle(AgentHome home)
    {
        _home = home ?? throw new ArgumentNullException(nameof(home));
        _config = new AgentConfigStore(home);
        _authStore = new AuthJsonStore(home);
    }

    public static IReadOnlyList<string> ProvidersForEnvironmentVariable(string environmentVariable)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentVariable);
        var canonical = environmentVariable.Trim().ToUpperInvariant();
        return ProviderCatalog.Definitions
            .Where(definition => definition.ApiKeyEnvironmentVariables.Contains(
                canonical,
                StringComparer.OrdinalIgnoreCase))
            .Select(definition => definition.Id)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static bool IsProviderEnvironmentVariable(string environmentVariable)
        => ProvidersForEnvironmentVariable(environmentVariable).Count > 0;

    public async Task<ProviderCredentialLifecycleResult> SaveAsync(
        string environmentVariable,
        string value,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentVariable);
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        var canonical = environmentVariable.Trim().ToUpperInvariant();
        var normalizedValue = value.Trim();
        var environment = await DotEnvFile.LoadAsync(_home.EnvPath, cancellationToken).ConfigureAwait(false);
        environment.TryGetValue(canonical, out var previousValue);
        var configMutation = previousValue is { Length: > 0 }
                             && !string.Equals(previousValue, normalizedValue, StringComparison.Ordinal)
            ? await PrepareConfigMirrorMutationAsync(previousValue, normalizedValue, cancellationToken)
                .ConfigureAwait(false)
            : ConfigMirrorMutation.Empty;
        var providers = ProvidersForEnvironmentVariable(canonical);

        await DotEnvFile.SetAsync(_home.EnvPath, canonical, normalizedValue, cancellationToken)
            .ConfigureAwait(false);
        await ApplyConfigMirrorMutationAsync(configMutation, cancellationToken).ConfigureAwait(false);
        if (providers.Count > 0)
        {
            await _authStore.UpdateAsync(
                root => UnsuppressSources(root, providers, SourceFor(canonical)),
                cancellationToken).ConfigureAwait(false);
        }

        var invalidated = await InvalidateModelCacheAsync(providers, cancellationToken).ConfigureAwait(false);
        return new ProviderCredentialLifecycleResult(
            canonical,
            !string.Equals(previousValue, normalizedValue, StringComparison.Ordinal),
            providers,
            [],
            configMutation.Paths,
            invalidated);
    }

    public async Task<ProviderCredentialLifecycleResult> RemoveAsync(
        string environmentVariable,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentVariable);
        var canonical = environmentVariable.Trim().ToUpperInvariant();
        var environment = await DotEnvFile.LoadAsync(_home.EnvPath, cancellationToken).ConfigureAwait(false);
        environment.TryGetValue(canonical, out var previousValue);
        var configMutation = previousValue is { Length: > 0 }
            ? await PrepareConfigMirrorMutationAsync(previousValue, replacement: null, cancellationToken)
                .ConfigureAwait(false)
            : ConfigMirrorMutation.Empty;
        var registeredProviders = ProvidersForEnvironmentVariable(canonical);
        var prunedProviders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        await DotEnvFile.RemoveAsync(_home.EnvPath, canonical, cancellationToken).ConfigureAwait(false);
        await ApplyConfigMirrorMutationAsync(configMutation, cancellationToken).ConfigureAwait(false);
        if (registeredProviders.Count > 0 || await HasMatchingPoolEntryAsync(canonical, cancellationToken).ConfigureAwait(false))
        {
            await _authStore.UpdateAsync(
                root =>
                {
                    PruneEnvironmentPoolEntries(root, canonical, prunedProviders);
                    var affected = registeredProviders
                        .Concat(prunedProviders)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                    SuppressSources(root, affected, SourceFor(canonical));
                },
                cancellationToken).ConfigureAwait(false);
        }

        var providers = registeredProviders
            .Concat(prunedProviders)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var invalidated = await InvalidateModelCacheAsync(providers, cancellationToken).ConfigureAwait(false);
        return new ProviderCredentialLifecycleResult(
            canonical,
            previousValue is not null,
            providers,
            prunedProviders.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
            configMutation.Paths,
            invalidated);
    }

    public static bool IsSourceSuppressed(JsonObject authRoot, string providerId, string source)
    {
        ArgumentNullException.ThrowIfNull(authRoot);
        if (FindNode(authRoot, SuppressedSourcesProperty) is not JsonObject suppressed
            || FindNode(suppressed, providerId) is not JsonArray providerSources)
        {
            return false;
        }

        return providerSources
            .OfType<JsonValue>()
            .Any(value => value.TryGetValue<string>(out var text)
                          && string.Equals(text, source, StringComparison.Ordinal));
    }

    private async Task<bool> HasMatchingPoolEntryAsync(
        string environmentVariable,
        CancellationToken cancellationToken)
    {
        var root = await _authStore.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (FindNode(root, CredentialPoolProperty) is not JsonObject pools)
        {
            return false;
        }

        var source = SourceFor(environmentVariable);
        return pools
            .Select(pair => pair.Value)
            .OfType<JsonArray>()
            .SelectMany(entries => entries.OfType<JsonObject>())
            .Any(entry => string.Equals(ReadString(entry["source"]), source, StringComparison.Ordinal));
    }

    private static void PruneEnvironmentPoolEntries(
        JsonObject root,
        string environmentVariable,
        ISet<string> prunedProviders)
    {
        if (FindNode(root, CredentialPoolProperty) is not JsonObject pools)
        {
            return;
        }

        var source = SourceFor(environmentVariable);
        foreach (var pair in pools.ToArray())
        {
            if (pair.Value is not JsonArray entries)
            {
                continue;
            }

            var changed = false;
            for (var index = entries.Count - 1; index >= 0; index--)
            {
                if (entries[index] is JsonObject entry
                    && string.Equals(ReadString(entry["source"]), source, StringComparison.Ordinal))
                {
                    entries.RemoveAt(index);
                    changed = true;
                }
            }

            if (!changed)
            {
                continue;
            }

            prunedProviders.Add(pair.Key);
            if (entries.Count == 0)
            {
                pools.Remove(pair.Key);
            }
        }
    }

    private static void SuppressSources(
        JsonObject root,
        IEnumerable<string> providers,
        string source)
    {
        var providerIds = providers.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (providerIds.Length == 0)
        {
            return;
        }

        var suppressed = FindNode(root, SuppressedSourcesProperty) as JsonObject;
        if (suppressed is null)
        {
            suppressed = new JsonObject();
            root[SuppressedSourcesProperty] = suppressed;
        }

        foreach (var provider in providerIds)
        {
            var propertyName = FindPropertyName(suppressed, provider) ?? provider;
            var sources = suppressed[propertyName] as JsonArray;
            if (sources is null)
            {
                sources = new JsonArray();
                suppressed[propertyName] = sources;
            }

            if (!sources.OfType<JsonValue>().Any(value =>
                    value.TryGetValue<string>(out var text)
                    && string.Equals(text, source, StringComparison.Ordinal)))
            {
                sources.Add(source);
            }
        }
    }

    private static void UnsuppressSources(
        JsonObject root,
        IEnumerable<string> providers,
        string source)
    {
        var suppressedProperty = FindPropertyName(root, SuppressedSourcesProperty);
        if (suppressedProperty is null || root[suppressedProperty] is not JsonObject suppressed)
        {
            return;
        }

        foreach (var provider in providers.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var providerProperty = FindPropertyName(suppressed, provider);
            if (providerProperty is null || suppressed[providerProperty] is not JsonArray sources)
            {
                continue;
            }

            for (var index = sources.Count - 1; index >= 0; index--)
            {
                if (sources[index] is JsonValue value
                    && value.TryGetValue<string>(out var text)
                    && string.Equals(text, source, StringComparison.Ordinal))
                {
                    sources.RemoveAt(index);
                }
            }

            if (sources.Count == 0)
            {
                suppressed.Remove(providerProperty);
            }
        }

        if (suppressed.Count == 0)
        {
            root.Remove(suppressedProperty);
        }
    }

    private async Task<ConfigMirrorMutation> PrepareConfigMirrorMutationAsync(
        string previousValue,
        string? replacement,
        CancellationToken cancellationToken)
    {
        var raw = await _config.ReadConfigAsync(cancellationToken).ConfigureAwait(false);
        var config = ConfigTree.Normalize(raw) as Dictionary<string, object?>
            ?? new Dictionary<string, object?>(StringComparer.Ordinal);
        var paths = new List<string>();

        if (config.TryGetValue("model", out var model))
        {
            ReconcileMirror(model, "model", previousValue, replacement, paths);
        }

        if (config.TryGetValue("auxiliary", out var auxiliary)
            && auxiliary is Dictionary<string, object?> auxiliaryTasks)
        {
            foreach (var task in auxiliaryTasks)
            {
                ReconcileMirror(task.Value, $"auxiliary.{task.Key}", previousValue, replacement, paths);
            }
        }

        if (config.TryGetValue("custom_providers", out var customProviders))
        {
            if (customProviders is List<object?> list)
            {
                for (var index = 0; index < list.Count; index++)
                {
                    ReconcileMirror(
                        list[index],
                        $"custom_providers.{index}",
                        previousValue,
                        replacement,
                        paths);
                }
            }
            else if (customProviders is Dictionary<string, object?> map)
            {
                foreach (var provider in map)
                {
                    ReconcileMirror(
                        provider.Value,
                        $"custom_providers.{provider.Key}",
                        previousValue,
                        replacement,
                        paths);
                }
            }
        }

        return paths.Count == 0
            ? ConfigMirrorMutation.Empty
            : new ConfigMirrorMutation(config, paths.ToArray());
    }

    private static void ReconcileMirror(
        object? section,
        string path,
        string previousValue,
        string? replacement,
        ICollection<string> paths)
    {
        if (section is not Dictionary<string, object?> map)
        {
            return;
        }

        foreach (var field in new[] { "api_key", "api" })
        {
            if (!map.TryGetValue(field, out var current)
                || current is not string text
                || !string.Equals(text, previousValue, StringComparison.Ordinal))
            {
                continue;
            }

            if (replacement is { Length: > 0 })
            {
                map[field] = replacement;
            }
            else
            {
                map.Remove(field);
            }

            paths.Add($"{path}.{field}");
        }
    }

    private Task ApplyConfigMirrorMutationAsync(
        ConfigMirrorMutation mutation,
        CancellationToken cancellationToken)
        => mutation.Config is null
            ? Task.CompletedTask
            : _config.ReplaceConfigAsync(mutation.Config, cancellationToken);

    private async Task<IReadOnlyList<string>> InvalidateModelCacheAsync(
        IEnumerable<string> providers,
        CancellationToken cancellationToken)
    {
        var providerIds = providers
            .Where(provider => !string.IsNullOrWhiteSpace(provider))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var cachePath = Path.Combine(_home.Directory, ProviderModelsCacheFileName);
        if (providerIds.Length == 0 || !File.Exists(cachePath))
        {
            return [];
        }

        try
        {
            var root = JsonNode.Parse(
                await File.ReadAllTextAsync(cachePath, Encoding.UTF8, cancellationToken).ConfigureAwait(false))
                as JsonObject;
            if (root is null)
            {
                return [];
            }

            var providerRoot = FindNode(root, "providers") as JsonObject ?? root;
            var invalidated = new List<string>();
            foreach (var provider in providerIds)
            {
                var propertyName = FindPropertyName(providerRoot, provider);
                if (propertyName is not null && providerRoot.Remove(propertyName))
                {
                    invalidated.Add(provider);
                }
            }

            if (invalidated.Count == 0)
            {
                return [];
            }

            await AtomicFile.WriteTextAsync(
                cachePath,
                root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine,
                cancellationToken).ConfigureAwait(false);
            return invalidated;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    private static JsonNode? FindNode(JsonObject owner, string propertyName)
    {
        var actual = FindPropertyName(owner, propertyName);
        return actual is null ? null : owner[actual];
    }

    private static string? FindPropertyName(JsonObject owner, string propertyName)
        => owner.FirstOrDefault(pair => string.Equals(
            pair.Key,
            propertyName,
            StringComparison.OrdinalIgnoreCase)).Key;

    private static string? ReadString(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string SourceFor(string environmentVariable) => $"env:{environmentVariable}";

    private sealed record ConfigMirrorMutation(
        IReadOnlyDictionary<string, object?>? Config,
        IReadOnlyList<string> Paths)
    {
        public static ConfigMirrorMutation Empty { get; } = new(null, []);
    }
}
