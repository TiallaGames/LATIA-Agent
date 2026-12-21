using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Config;
using LLATIA.Agent.Providers;

namespace LLATIA.Services.Agent;

public sealed partial class AgentSettingsGateway
{
    public async Task<IReadOnlyList<AgentCustomEndpointSettings>> GetCustomEndpointsAsync(
        CancellationToken cancellationToken = default)
    {
        var snapshot = await LoadAsync(cancellationToken).ConfigureAwait(false);
        var auth = await new AuthJsonStore(_home).ReadAsync(cancellationToken).ConfigureAwait(false);
        var currentProvider = EndpointText(snapshot.Resolve("model.provider"));
        var providers = EndpointMap(snapshot.Resolve("providers"));
        if (providers is null)
        {
            return [];
        }

        var result = new List<AgentCustomEndpointSettings>();
        foreach (var pair in providers.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (EndpointMap(pair.Value) is not { } entry)
            {
                continue;
            }

            var baseUrl = EndpointText(EndpointGet(entry, "base_url"));
            var models = EndpointStrings(EndpointGet(entry, "models"));
            var model = EndpointText(EndpointGet(entry, "model"));
            if (model.Length == 0)
            {
                model = EndpointText(EndpointGet(entry, "default"));
            }

            if (model.Length == 0)
            {
                model = models.FirstOrDefault() ?? string.Empty;
            }

            if (!IsAbsoluteHttpEndpoint(baseUrl) || model.Length == 0)
            {
                continue;
            }

            var id = NormalizeCustomEndpointId(pair.Key);
            var scope = $"custom:{id}";
            var secret = ReadCustomEndpointSecret(auth, scope)
                         ?? EndpointText(EndpointGet(entry, "api_key"));
            if (!models.Contains(model, StringComparer.OrdinalIgnoreCase))
            {
                models = [model, .. models];
            }

            result.Add(new AgentCustomEndpointSettings(
                id,
                EndpointText(EndpointGet(entry, "name")) is { Length: > 0 } name ? name : pair.Key,
                baseUrl,
                model,
                EndpointPositiveInt(EndpointGet(entry, "context_length")),
                EndpointBool(EndpointGet(entry, "discover_models"), true),
                ProviderCredential.IsUsableSecret(secret),
                MaskCustomEndpointSecret(secret),
                string.Equals(currentProvider, scope, StringComparison.OrdinalIgnoreCase),
                models,
                EndpointBool(EndpointGet(entry, "enabled"), true),
                string.Equals(
                    EndpointText(EndpointGet(entry, "auth_mode")),
                    "anonymous",
                    StringComparison.OrdinalIgnoreCase),
                EndpointDateTimeOffset(EndpointGet(entry, "last_validated_utc"))));
        }

        return result;
    }

    public async Task<AgentCustomEndpointSaveResult> SaveCustomEndpointAsync(
        AgentCustomEndpointUpdate update,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        var id = NormalizeCustomEndpointId(
            string.IsNullOrWhiteSpace(update.Id) ? update.Name : update.Id);
        if (id.Length == 0)
        {
            throw new ArgumentException("Custom endpoint id must contain a letter or number.", nameof(update));
        }

        var name = update.Name.Trim();
        var model = update.Model.Trim();
        var baseUrl = NormalizeCustomEndpointBaseUrl(update.BaseUrl);
        if (name.Length == 0 || model.Length == 0)
        {
            throw new ArgumentException("Name and model are required.", nameof(update));
        }

        var secretAction = EffectiveSecretAction(update);

        var validation = update.DiscoverModels
            ? await ValidateCustomEndpointAsync(update, cancellationToken).ConfigureAwait(false)
            : null;
        if (update.RequireSuccessfulValidation && validation?.Ok != true)
        {
            throw new InvalidOperationException(validation?.Message ?? "The endpoint must pass an explicit live validation before it can be saved.");
        }
        var discovered = validation?.Models ?? [];
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var root = CloneCustomConfig(await _config.ReadConfigAsync(cancellationToken).ConfigureAwait(false));
            var providers = EnsureEndpointMap(root, "providers");
            var key = providers.Keys.FirstOrDefault(candidate =>
                          string.Equals(NormalizeCustomEndpointId(candidate), id, StringComparison.OrdinalIgnoreCase))
                      ?? id;
            var entry = EndpointMap(providers.GetValueOrDefault(key)) is { } current
                ? current.ToDictionary(pair => pair.Key, pair => CloneEndpointValue(pair.Value), StringComparer.Ordinal)
                : new Dictionary<string, object?>(StringComparer.Ordinal);
            var previousBaseUrl = EndpointText(EndpointGet(entry, "base_url"));
            var legacySecret = EndpointText(EndpointGet(entry, "api_key"));
            if (!ProviderCredential.IsUsableSecret(legacySecret))
            {
                legacySecret = EndpointText(EndpointGet(entry, "api"));
            }

            entry["name"] = name;
            entry["base_url"] = baseUrl;
            entry["model"] = model;
            entry["discover_models"] = update.DiscoverModels;
            entry["enabled"] = update.IsEnabled;
            entry.Remove("api_key");
            entry.Remove("api");
            if (secretAction == AgentCustomEndpointSecretAction.Clear)
            {
                entry["auth_mode"] = "anonymous";
            }
            else if (secretAction == AgentCustomEndpointSecretAction.Replace
                     || ProviderCredential.IsUsableSecret(legacySecret))
            {
                entry["auth_mode"] = "credential";
            }
            if (validation?.Ok == true)
            {
                entry["last_validated_utc"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            }
            else if (validation is not null
                     || secretAction is AgentCustomEndpointSecretAction.Replace or AgentCustomEndpointSecretAction.Clear
                     || !string.Equals(previousBaseUrl, baseUrl, StringComparison.OrdinalIgnoreCase))
            {
                entry.Remove("last_validated_utc");
            }
            if (update.ContextLength is > 0)
            {
                entry["context_length"] = update.ContextLength.Value;
            }
            else
            {
                entry.Remove("context_length");
            }

            entry["models"] = MergeCustomEndpointModels(
                EndpointGet(entry, "models"),
                discovered.Append(model));
            providers[key] = entry;
            if (update.MakeDefault && update.IsEnabled)
            {
                AssignCustomEndpointAsDefault(root, id, baseUrl, model, update.ContextLength);
            }
            else if (!update.IsEnabled
                     && IsCurrentCustomEndpoint(root, id))
            {
                AssignLocalModelAsDefault(root);
            }

            await _config.ReplaceConfigAsync(root, cancellationToken).ConfigureAwait(false);
            if (secretAction == AgentCustomEndpointSecretAction.Clear)
            {
                await DeleteCustomEndpointSecretAsync(id, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var secret = secretAction == AgentCustomEndpointSecretAction.Replace
                    ? update.ApiKey!
                    : legacySecret;
                if (ProviderCredential.IsUsableSecret(secret))
                {
                    await SaveCustomEndpointSecretAsync(id, secret, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _writeGate.Release();
        }

        PublishConfigurationChanged("providers");
        return new AgentCustomEndpointSaveResult(
            id,
            await GetCustomEndpointsAsync(cancellationToken).ConfigureAwait(false));
    }

    public async Task<AgentCustomEndpointValidation> ValidateCustomEndpointAsync(
        AgentCustomEndpointUpdate update,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        string baseUrl;
        try
        {
            baseUrl = NormalizeCustomEndpointBaseUrl(update.BaseUrl);
        }
        catch (ArgumentException exception)
        {
            return new(false, true, exception.Message, []);
        }

        var secretAction = EffectiveSecretAction(update);
        var secret = secretAction == AgentCustomEndpointSecretAction.Clear ? null : update.ApiKey;
        var id = NormalizeCustomEndpointId(update.Id);
        if (secretAction == AgentCustomEndpointSecretAction.Preserve && id.Length > 0)
        {
            var auth = await new AuthJsonStore(_home).ReadAsync(cancellationToken).ConfigureAwait(false);
            secret = ReadCustomEndpointSecret(auth, $"custom:{id}");
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, baseUrl.TrimEnd('/') + "/models");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (ProviderCredential.IsUsableSecret(secret))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret!.Trim());
        }

        try
        {
            using var response = await AccountHttpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return new(false, true, "The endpoint rejected the API key.", []);
            }

            if (!response.IsSuccessStatusCode)
            {
                return new(false, true, $"Endpoint returned HTTP {(int)response.StatusCode}.", []);
            }

            var payload = await ReadBoundedEndpointPayloadAsync(response, cancellationToken).ConfigureAwait(false);
            using var document = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 16 });
            var models = ParseCustomEndpointModels(document.RootElement);
            return new(
                true,
                true,
                models.Count == 0 ? "Endpoint is reachable." : $"Endpoint is reachable · {models.Count} model(s).",
                models);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(false, false, "Endpoint validation timed out.", []);
        }
        catch (Exception exception) when (
            exception is HttpRequestException or IOException or JsonException or NotSupportedException)
        {
            return new(false, false, $"Could not validate the endpoint ({exception.GetType().Name}).", []);
        }
    }

    public async Task<bool> ActivateCustomEndpointAsync(
        string id,
        CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeCustomEndpointId(id);
        var endpoint = (await GetCustomEndpointsAsync(cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(item => string.Equals(item.Id, normalized, StringComparison.OrdinalIgnoreCase));
        if (endpoint is null || !endpoint.IsEnabled)
        {
            return false;
        }

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var root = CloneCustomConfig(await _config.ReadConfigAsync(cancellationToken).ConfigureAwait(false));
            AssignCustomEndpointAsDefault(
                root,
                endpoint.Id,
                endpoint.BaseUrl,
                endpoint.Model,
                endpoint.ContextLength);
            await _config.ReplaceConfigAsync(root, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }

        PublishConfigurationChanged("model.provider");
        return true;
    }

    public async Task<bool> DeleteCustomEndpointAsync(
        string id,
        CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeCustomEndpointId(id);
        if (normalized.Length == 0)
        {
            return false;
        }

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var root = CloneCustomConfig(await _config.ReadConfigAsync(cancellationToken).ConfigureAwait(false));
            var providers = EnsureEndpointMap(root, "providers");
            var key = providers.Keys.FirstOrDefault(candidate =>
                string.Equals(NormalizeCustomEndpointId(candidate), normalized, StringComparison.OrdinalIgnoreCase));
            if (key is null)
            {
                return false;
            }

            providers.Remove(key);
            if (EndpointMap(root.GetValueOrDefault("model")) is { } model
                && string.Equals(
                    NormalizeCustomEndpointId(EndpointText(EndpointGet(model, "provider"))),
                    normalized,
                    StringComparison.OrdinalIgnoreCase))
            {
                AssignLocalModelAsDefault(root);
            }

            await _config.ReplaceConfigAsync(root, cancellationToken).ConfigureAwait(false);
            await DeleteCustomEndpointSecretAsync(normalized, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }

        PublishConfigurationChanged("providers");
        return true;
    }

    private static async Task<byte[]> ReadBoundedEndpointPayloadAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        const int maximumBytes = 2 * 1024 * 1024;
        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[32 * 1024];
        while (output.Length <= maximumBytes)
        {
            var read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return output.ToArray();
            }

            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        throw new JsonException("Endpoint model catalog exceeds the 2 MiB limit.");
    }

    private async Task SaveCustomEndpointSecretAsync(
        string id,
        string secret,
        CancellationToken cancellationToken)
    {
        var scope = $"custom:{NormalizeCustomEndpointId(id)}";
        await new AuthJsonStore(_home).UpdateAsync(root =>
        {
            var providers = root["providers"] as JsonObject ?? new JsonObject();
            root["providers"] = providers;
            var state = providers[scope] as JsonObject ?? new JsonObject();
            state["api_key"] = secret.Trim();
            state["source"] = "llatia-custom-endpoint";
            providers[scope] = state;
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task DeleteCustomEndpointSecretAsync(string id, CancellationToken cancellationToken)
    {
        var scope = $"custom:{NormalizeCustomEndpointId(id)}";
        await new AuthJsonStore(_home).UpdateAsync(root =>
        {
            if (root["providers"] is not JsonObject providers)
            {
                return;
            }

            var key = providers.FirstOrDefault(pair =>
                string.Equals(pair.Key, scope, StringComparison.OrdinalIgnoreCase)).Key;
            if (key is not null)
            {
                providers.Remove(key);
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    private static AgentCustomEndpointSecretAction EffectiveSecretAction(AgentCustomEndpointUpdate update)
    {
        var hasSecret = ProviderCredential.IsUsableSecret(update.ApiKey);
        if (update.SecretAction == AgentCustomEndpointSecretAction.Clear && hasSecret)
        {
            throw new ArgumentException("A custom endpoint credential cannot be replaced and cleared in the same request.", nameof(update));
        }
        if (update.SecretAction == AgentCustomEndpointSecretAction.Replace && !hasSecret)
        {
            throw new ArgumentException("Replacing a custom endpoint credential requires a non-empty value.", nameof(update));
        }
        return update.SecretAction == AgentCustomEndpointSecretAction.Preserve && hasSecret
            ? AgentCustomEndpointSecretAction.Replace
            : update.SecretAction;
    }

    private static void AssignCustomEndpointAsDefault(
        Dictionary<string, object?> root,
        string id,
        string baseUrl,
        string model,
        int? contextLength)
    {
        var current = EndpointMap(root.GetValueOrDefault("model"));
        var modelConfig = current?.ToDictionary(
                              pair => pair.Key,
                              pair => CloneEndpointValue(pair.Value),
                              StringComparer.Ordinal)
                          ?? new Dictionary<string, object?>(StringComparer.Ordinal);
        modelConfig["provider"] = $"custom:{NormalizeCustomEndpointId(id)}";
        modelConfig["default"] = model;
        modelConfig["base_url"] = baseUrl;
        if (contextLength is > 0)
        {
            modelConfig["context_length"] = contextLength.Value;
        }
        else
        {
            modelConfig.Remove("context_length");
        }

        modelConfig.Remove("api_key");
        modelConfig.Remove("api");
        root["model"] = modelConfig;
    }

    private static bool IsCurrentCustomEndpoint(
        IReadOnlyDictionary<string, object?> root,
        string id)
    {
        var model = EndpointMap(root.GetValueOrDefault("model"));
        var provider = model is null ? string.Empty : EndpointText(EndpointGet(model, "provider"));
        return string.Equals(
            provider,
            $"custom:{NormalizeCustomEndpointId(id)}",
            StringComparison.OrdinalIgnoreCase);
    }

    private static void AssignLocalModelAsDefault(Dictionary<string, object?> root)
    {
        var currentModel = EndpointMap(root.GetValueOrDefault("model"));
        var model = currentModel?.ToDictionary(
                        pair => pair.Key,
                        pair => CloneEndpointValue(pair.Value),
                        StringComparer.Ordinal)
                    ?? new Dictionary<string, object?>(StringComparer.Ordinal);
        model["provider"] = LocalLlamaRoute.PresetName;
        model["default"] = LocalLlamaRoute.DefaultModel;
        model["base_url"] = LocalLlamaRoute.BuildBaseUrl();
        model["context_length"] = LocalLlamaRoute.DefaultContextLength;
        model.Remove("api_key");
        model.Remove("api");
        root["model"] = model;

        var currentAgent = EndpointMap(root.GetValueOrDefault("agent"));
        var agent = currentAgent?.ToDictionary(
                        pair => pair.Key,
                        pair => CloneEndpointValue(pair.Value),
                        StringComparer.Ordinal)
                    ?? new Dictionary<string, object?>(StringComparer.Ordinal);
        agent["fast_mode"] = false;
        agent["service_tier"] = string.Empty;
        root["agent"] = agent;
    }

    private static IReadOnlyList<string> ParseCustomEndpointModels(JsonElement root)
    {
        var data = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var array)
            ? array
            : root;
        if (data.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return data.EnumerateArray()
            .Select(item => item.ValueKind == JsonValueKind.String
                ? item.GetString()
                : item.ValueKind == JsonValueKind.Object && item.TryGetProperty("id", out var modelId)
                    ? modelId.GetString()
                    : null)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(500)
            .ToArray();
    }

    private static string NormalizeCustomEndpointBaseUrl(string value)
    {
        var normalized = value?.Trim().TrimEnd('/') ?? string.Empty;
        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https"))
        {
            throw new ArgumentException("Endpoint URL must be an absolute HTTP or HTTPS URL.");
        }

        return normalized;
    }

    private static string NormalizeCustomEndpointId(string value)
    {
        var source = value?.Trim() ?? string.Empty;
        if (source.StartsWith("custom:", StringComparison.OrdinalIgnoreCase))
        {
            source = source["custom:".Length..];
        }

        var characters = source.ToLowerInvariant()
            .Select(character => char.IsLetterOrDigit(character) ? character : '-')
            .ToArray();
        return string.Join('-', new string(characters)
            .Split('-', StringSplitOptions.RemoveEmptyEntries));
    }

    private static string? ReadCustomEndpointSecret(JsonObject root, string scope)
    {
        if (root["providers"] is not JsonObject providers)
        {
            return null;
        }

        var state = providers.FirstOrDefault(pair =>
            string.Equals(pair.Key, scope, StringComparison.OrdinalIgnoreCase)).Value as JsonObject;
        return state?["api_key"]?.GetValue<string>();
    }

    private static string MaskCustomEndpointSecret(string? secret)
        => !ProviderCredential.IsUsableSecret(secret)
            ? string.Empty
            : secret!.Length <= 4 ? "••••••••" : $"••••••••{secret[^4..]}";

    private static Dictionary<string, object?> CloneCustomConfig(IReadOnlyDictionary<string, object?> source)
        => source.ToDictionary(
            pair => pair.Key,
            pair => CloneEndpointValue(pair.Value),
            StringComparer.Ordinal);

    private static object? CloneEndpointValue(object? value)
        => value switch
        {
            IReadOnlyDictionary<string, object?> map => map.ToDictionary(
                pair => pair.Key,
                pair => CloneEndpointValue(pair.Value),
                StringComparer.Ordinal),
            IDictionary dictionary => dictionary.Cast<DictionaryEntry>().ToDictionary(
                pair => Convert.ToString(pair.Key, CultureInfo.InvariantCulture) ?? string.Empty,
                pair => CloneEndpointValue(pair.Value),
                StringComparer.Ordinal),
            IEnumerable values when value is not string => values.Cast<object?>().Select(CloneEndpointValue).ToList(),
            _ => value,
        };

    private static Dictionary<string, object?> EnsureEndpointMap(
        Dictionary<string, object?> root,
        string key)
    {
        if (EndpointMap(root.GetValueOrDefault(key)) is { } current)
        {
            var writable = current.ToDictionary(
                pair => pair.Key,
                pair => CloneEndpointValue(pair.Value),
                StringComparer.Ordinal);
            root[key] = writable;
            return writable;
        }

        var created = new Dictionary<string, object?>(StringComparer.Ordinal);
        root[key] = created;
        return created;
    }

    private static IReadOnlyDictionary<string, object?>? EndpointMap(object? value)
        => value switch
        {
            IReadOnlyDictionary<string, object?> map => map,
            IDictionary dictionary => dictionary.Cast<DictionaryEntry>().ToDictionary(
                pair => Convert.ToString(pair.Key, CultureInfo.InvariantCulture) ?? string.Empty,
                pair => pair.Value,
                StringComparer.Ordinal),
            _ => null,
        };

    private static object? EndpointGet(IReadOnlyDictionary<string, object?> map, string key)
        => map.FirstOrDefault(pair => string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase)).Value;

    private static string EndpointText(object? value)
        => Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim() ?? string.Empty;

    private static int? EndpointPositiveInt(object? value)
        => int.TryParse(EndpointText(value), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
           && parsed > 0
            ? parsed
            : null;

    private static DateTimeOffset? EndpointDateTimeOffset(object? value)
        => DateTimeOffset.TryParse(
            EndpointText(value),
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out var parsed)
            ? parsed
            : null;

    private static bool EndpointBool(object? value, bool fallback)
        => value is bool flag
            ? flag
            : bool.TryParse(EndpointText(value), out var parsed) ? parsed : fallback;

    private static IReadOnlyList<string> EndpointStrings(object? value)
    {
        if (EndpointMap(value) is { } map)
        {
            return map.Keys
                .Where(item => item.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
        }

        return value is IEnumerable values && value is not string
            ? values.Cast<object?>()
                .Select(EndpointText)
                .Where(item => item.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray()
            : [];
    }

    private static object MergeCustomEndpointModels(
        object? current,
        IEnumerable<string> discovered)
    {
        var names = discovered
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (EndpointMap(current) is not { } map)
        {
            return names.Cast<object?>().ToList();
        }

        var merged = map.ToDictionary(
            pair => pair.Key,
            pair => CloneEndpointValue(pair.Value),
            StringComparer.Ordinal);
        foreach (var name in names)
        {
            if (!merged.ContainsKey(name))
            {
                merged[name] = new Dictionary<string, object?>(StringComparer.Ordinal);
            }
        }

        return merged;
    }
}
