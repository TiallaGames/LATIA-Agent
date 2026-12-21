using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Config;
using LLATIA.Agent.Credentials;
using LLATIA.Agent.Kanban;
using LLATIA.Agent.Memory;
using LLATIA.Agent.Providers;
using LLATIA.Agent.State;
using LLATIA.Core.Configuration;
using LLATIA.SettingsSchema;
using LLATIA.Trust;

namespace LLATIA.Services.Agent;

public sealed partial class AgentSettingsGateway
{
    private static readonly IReadOnlyList<(string Task, string Label, string Hint)> AuxiliaryTasks =
    [
        ("vision", "Vision", "Image and screenshot understanding"),
        ("web_extract", "Web extraction", "Summarize extracted web pages"),
        ("compression", "Compression", "Compress long conversation context"),
        ("skills_hub", "Skills Hub", "Inspect and curate skill packages"),
        ("approval", "Approval", "Evaluate Smart approval risk"),
        (AuxiliaryKanbanGoalJudge.TaskName, "Goal judge", "Verify Goal Mode completion evidence"),
        ("mcp", "MCP", "MCP sampling and tool assistance"),
        ("title_generation", "Title generation", "Generate session titles"),
        (AuxiliaryMemoryQueryRewriter.TaskName, "Memory query rewrite", "Rewrite long-term memory retrieval queries"),
        ("curator", "Memory curator", "Distill durable memory"),
    ];

    public async Task<IReadOnlyList<AgentAuxiliaryModelSettings>> GetAuxiliaryModelsAsync(
        CancellationToken cancellationToken = default)
    {
        var snapshot = await LoadAsync(cancellationToken).ConfigureAwait(false);
        var main = await GetModelAsync(cancellationToken).ConfigureAwait(false);
        return AuxiliaryTasks.Select(task =>
        {
            var provider = Text(snapshot.Resolve($"auxiliary.{task.Task}.provider"));
            var model = Text(snapshot.Resolve($"auxiliary.{task.Task}.model"));
            var inherits = provider.Length == 0 || provider.Equals("auto", StringComparison.OrdinalIgnoreCase);
            return new AgentAuxiliaryModelSettings(
                task.Task,
                task.Label,
                task.Hint,
                inherits ? main.Provider : provider,
                inherits || model.Length == 0 ? main.Model : model,
                inherits,
                !inherits && !provider.Equals(main.Provider, StringComparison.OrdinalIgnoreCase));
        }).ToArray();
    }

    public async Task<AgentAuxiliaryModelSettings> SaveAuxiliaryModelAsync(
        string task,
        string provider,
        string model,
        CancellationToken cancellationToken = default)
    {
        var definition = GetAuxiliaryTask(task);
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        await WithWriteLockAsync(async () =>
        {
            await _config.SetAsync(
                $"auxiliary.{definition.Task}.provider",
                provider.Trim(),
                cancellationToken).ConfigureAwait(false);
            await _config.SetAsync(
                $"auxiliary.{definition.Task}.model",
                model.Trim(),
                cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
        PublishConfigurationChanged($"auxiliary.{definition.Task}");
        return (await GetAuxiliaryModelsAsync(cancellationToken).ConfigureAwait(false))
            .Single(item => item.Task == definition.Task);
    }

    public async Task ResetAuxiliaryModelAsync(
        string task,
        CancellationToken cancellationToken = default)
    {
        var definition = GetAuxiliaryTask(task);
        await WithWriteLockAsync(async () =>
        {
            await _config.RemoveConfigValueAsync(
                $"auxiliary.{definition.Task}.provider",
                cancellationToken).ConfigureAwait(false);
            await _config.RemoveConfigValueAsync(
                $"auxiliary.{definition.Task}.model",
                cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
        PublishConfigurationChanged($"auxiliary.{definition.Task}");
    }

    public async Task ResetAllAuxiliaryModelsAsync(CancellationToken cancellationToken = default)
    {
        await WithWriteLockAsync(async () =>
        {
            foreach (var definition in AuxiliaryTasks)
            {
                await _config.RemoveConfigValueAsync(
                    $"auxiliary.{definition.Task}.provider",
                    cancellationToken).ConfigureAwait(false);
                await _config.RemoveConfigValueAsync(
                    $"auxiliary.{definition.Task}.model",
                    cancellationToken).ConfigureAwait(false);
            }
        }, cancellationToken).ConfigureAwait(false);
        PublishConfigurationChanged("auxiliary");
    }

    public async Task<IReadOnlyList<AgentFallbackRouteSettings>> GetFallbackRoutesAsync(
        CancellationToken cancellationToken = default)
    {
        var snapshot = await LoadAsync(cancellationToken).ConfigureAwait(false);
        var routes = new List<AgentFallbackRouteSettings>();
        if (snapshot.Resolve("fallback_providers") is IEnumerable configured
            && snapshot.Resolve("fallback_providers") is not string)
        {
            foreach (var item in configured)
            {
                if (TryReadRoute(item, out var provider, out var model))
                {
                    routes.Add(new AgentFallbackRouteSettings(provider, model));
                }
            }
        }

        return routes;
    }

    public async Task SaveFallbackRoutesAsync(
        IReadOnlyList<AgentFallbackRouteSettings> routes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(routes);
        var normalized = routes
            .Where(route => !string.IsNullOrWhiteSpace(route.Provider)
                            && !string.IsNullOrWhiteSpace(route.Model))
            .Select(route => new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["provider"] = route.Provider.Trim(),
                ["model"] = route.Model.Trim(),
            })
            .DistinctBy(route => $"{route["provider"]}::{route["model"]}", StringComparer.OrdinalIgnoreCase)
            .ToArray();
        await WithWriteLockAsync(
            () => _config.SetAsync("fallback_providers", normalized, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        PublishConfigurationChanged("fallback_providers");
    }

    private static (string Task, string Label, string Hint) GetAuxiliaryTask(string task)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(task);
        var found = AuxiliaryTasks.FirstOrDefault(item =>
            string.Equals(item.Task, task.Trim(), StringComparison.OrdinalIgnoreCase));
        return found.Task is { Length: > 0 }
            ? found
            : throw new ArgumentException($"Unknown auxiliary task '{task}'.", nameof(task));
    }

    private static bool TryReadRoute(object? raw, out string provider, out string model)
    {
        provider = string.Empty;
        model = string.Empty;
        if (raw is IDictionary mapping)
        {
            foreach (DictionaryEntry pair in mapping)
            {
                var key = Convert.ToString(pair.Key, CultureInfo.InvariantCulture);
                if (string.Equals(key, "provider", StringComparison.OrdinalIgnoreCase))
                {
                    provider = Convert.ToString(pair.Value, CultureInfo.InvariantCulture)?.Trim() ?? string.Empty;
                }
                else if (string.Equals(key, "model", StringComparison.OrdinalIgnoreCase))
                {
                    model = Convert.ToString(pair.Value, CultureInfo.InvariantCulture)?.Trim() ?? string.Empty;
                }
            }
        }
        else if (raw is string legacy)
        {
            var slash = legacy.IndexOf('/');
            if (slash > 0)
            {
                provider = legacy[..slash].Trim();
                model = legacy[(slash + 1)..].Trim();
            }
        }

        return provider.Length > 0 && model.Length > 0;
    }

    public async Task<AgentConfigSectionSettings> GetConfigSectionAsync(
        string sectionId,
        CancellationToken cancellationToken = default)
    {
        var section = AgentSettingsCatalog.GetSection(sectionId);
        var snapshot = await LoadSettingsSchemaSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var fields = section.Fields.Select(definition =>
        {
            var resolved = snapshot.ResolveWithSource(definition.Key, definition.EnvironmentVariable);
            return new AgentConfigFieldSettings(
                definition.Key,
                definition.Group,
                definition.Label,
                definition.Description,
                definition.Kind,
                resolved.Value ?? CloneDefault(definition.DefaultValue),
                CloneDefault(definition.DefaultValue),
                definition.Options,
                definition.Minimum,
                definition.Maximum,
                definition.DependsOnKey,
                definition.DependsOnValue,
                definition.RequiresRestart,
                ToSettingValueSource(resolved.Source),
                definition.Visibility,
                definition.SearchKeywords ?? Array.Empty<string>());
        }).ToArray();
        return new AgentConfigSectionSettings(
            section.Id, section.Title, section.Description, fields, section.ExtensionSlots);
    }

    public async Task<AgentConfigValueSettings> SaveConfigValueAsync(
        string key,
        object? value,
        CancellationToken cancellationToken = default)
    {
        var preview = await PreviewConfigValueAsync(key, value, cancellationToken).ConfigureAwait(false);
        var applied = await ApplyConfigValueAsync(preview.PreviewId, cancellationToken).ConfigureAwait(false);
        if (!applied.Succeeded) throw new InvalidOperationException(applied.Message);
        return new AgentConfigValueSettings(
            applied.Key,
            applied.Value,
            applied.Message);
    }

    public async Task<AgentConfigValueSettings> ResetConfigValueAsync(
        string key,
        CancellationToken cancellationToken = default)
    {
        var preview = await PreviewConfigValueResetAsync(key, cancellationToken).ConfigureAwait(false);
        var applied = await ApplyConfigValueAsync(preview.PreviewId, cancellationToken).ConfigureAwait(false);
        if (!applied.Succeeded) throw new InvalidOperationException(applied.Message);
        return new AgentConfigValueSettings(
            applied.Key,
            applied.Value,
            applied.Message);
    }

    public async Task<string> ExportConfigJsonAsync(CancellationToken cancellationToken = default)
    {
        var config = await _config.ReadConfigAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(
            SanitizeConfigurationForExport(config),
            new JsonSerializerOptions { WriteIndented = true });
    }

    public async Task ImportConfigJsonAsync(
        string json,
        CancellationToken cancellationToken = default)
    {
        var preview = await PreviewConfigImportAsync(json, cancellationToken).ConfigureAwait(false);
        if (!preview.CanApply)
        {
            throw new InvalidOperationException(preview.Summary);
        }

        var applied = await ApplyConfigImportAsync(preview.PreviewId, cancellationToken).ConfigureAwait(false);
        if (!applied.Succeeded)
        {
            throw new InvalidOperationException(applied.Message);
        }
    }

    public async Task ResetConfigAsync(CancellationToken cancellationToken = default)
    {
        await WithWriteLockAsync(
            () => _config.ResetConfigAsync(cancellationToken),
            cancellationToken).ConfigureAwait(false);
        PublishConfigurationChanged("*");
    }

    public async Task<IReadOnlyList<AgentCredentialSettings>> GetCredentialsAsync(
        string category,
        CancellationToken cancellationToken = default)
    {
        var requested = NormalizeCredentialCategory(category);
        var environment = await _config.ReadEnvironmentAsync(cancellationToken).ConfigureAwait(false);
        var definitions = AgentCredentialCatalog.Definitions.ToDictionary(item => item.Key, StringComparer.OrdinalIgnoreCase);
        var rows = new List<AgentCredentialSettings>();
        foreach (var definition in AgentCredentialCatalog.Definitions)
        {
            if (!CredentialCategoryMatches(requested, definition.Category))
            {
                continue;
            }

            environment.TryGetValue(definition.Key, out var value);
            rows.Add(ToCredentialSettings(definition, value, isCustom: false));
        }

        foreach (var pair in environment.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (definitions.ContainsKey(pair.Key)
                || !CredentialCategoryMatches(requested, "custom"))
            {
                continue;
            }

            rows.Add(ToCredentialSettings(
                new AgentCredentialDefinition(
                    pair.Key,
                    pair.Key,
                    string.Empty,
                    "Custom",
                    "custom",
                    "Custom AgentHome environment value.",
                    string.Empty,
                    true,
                    false),
                pair.Value,
                isCustom: true));
        }

        return rows
            .OrderBy(row => row.ProviderName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row.IsAdvanced)
            .ThenBy(row => row.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public async Task<AgentCredentialSaveResult> SaveCredentialAsync(
        string key,
        string value,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("Credential values cannot be empty. Use Clear to remove one.", nameof(value));
        }

        var canonicalKey = key.Trim().ToUpperInvariant();
        DotEnvFile.ValidateNameForWrite(canonicalKey);
        var definition = AgentCredentialCatalog.TryGet(canonicalKey)
            ?? new AgentCredentialDefinition(
                canonicalKey,
                canonicalKey,
                string.Empty,
                "Custom",
                "custom",
                "Custom AgentHome environment value.",
                string.Empty,
                true,
                false);
        SecretRedactor.RememberKnownSecret(value.Trim());
        var probe = await ValidateCredentialAsync(canonicalKey, value.Trim(), cancellationToken).ConfigureAwait(false);
        if (probe.Status == CredentialProbeStatus.Rejected)
        {
            throw new InvalidOperationException(probe.Message);
        }

        await WithWriteLockAsync(
            () => ProviderCredentialLifecycle.IsProviderEnvironmentVariable(canonicalKey)
                ? new ProviderCredentialLifecycle(_home).SaveAsync(
                    canonicalKey,
                    value.Trim(),
                    cancellationToken)
                : DotEnvFile.SetAsync(_home.EnvPath, canonicalKey, value.Trim(), cancellationToken),
            cancellationToken).ConfigureAwait(false);
        await WriteCredentialAuditAsync("set", canonicalKey, cancellationToken).ConfigureAwait(false);
        return new AgentCredentialSaveResult(
            ToCredentialSettings(definition, value.Trim(), definition.Category == "custom"),
            probe.Status == CredentialProbeStatus.Valid,
            probe.Message);
    }

    public async Task DeleteCredentialAsync(
        string key,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var canonicalKey = key.Trim().ToUpperInvariant();
        await WithWriteLockAsync(
            () => ProviderCredentialLifecycle.IsProviderEnvironmentVariable(canonicalKey)
                ? new ProviderCredentialLifecycle(_home).RemoveAsync(canonicalKey, cancellationToken)
                : _config.RemoveEnvironmentAsync(canonicalKey, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        await WriteCredentialAuditAsync("clear", canonicalKey, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AgentArchivedSessionSettings>> GetArchivedSessionsAsync(
        CancellationToken cancellationToken = default)
    {
        return await WithSessionDbAsync(async database =>
        {
            var records = await database.ListSessionsAsync(cancellationToken).ConfigureAwait(false);
            var rows = new List<AgentArchivedSessionSettings>();
            foreach (var record in records.Where(record => record.Archived != 0))
            {
                var messages = await database.GetMessagesAsync(record.Id, cancellationToken: cancellationToken).ConfigureAwait(false);
                var preview = messages.FirstOrDefault(message =>
                    !message.IsInternal
                    && string.Equals(message.Role, "user", StringComparison.OrdinalIgnoreCase))?.Content ?? string.Empty;
                preview = preview.ReplaceLineEndings(" ").Trim();
                if (preview.Length > 140)
                {
                    preview = preview[..140] + "…";
                }

                rows.Add(new AgentArchivedSessionSettings(
                    record.Id,
                    string.IsNullOrWhiteSpace(record.Title) ? "Untitled session" : record.Title,
                    preview,
                    record.Model ?? string.Empty,
                    record.Cwd ?? string.Empty,
                    DateTimeOffset.FromUnixTimeMilliseconds((long)(record.StartedAt * 1000)).ToLocalTime(),
                    record.MessageCount ?? messages.Count));
            }

            return (IReadOnlyList<AgentArchivedSessionSettings>)rows
                .OrderByDescending(row => row.StartedAt)
                .ToArray();
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task RestoreArchivedSessionAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var restored = await WithSessionDbAsync(
            database => database.RestoreArchivedSessionAsync(sessionId.Trim(), cancellationToken),
            cancellationToken).ConfigureAwait(false);
        if (!restored)
        {
            throw new KeyNotFoundException("The archived session no longer exists.");
        }
    }

    public async Task PermanentlyDeleteArchivedSessionAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var deleted = await WithSessionDbAsync(
            database => database.PermanentlyDeleteArchivedSessionAsync(sessionId.Trim(), cancellationToken),
            cancellationToken).ConfigureAwait(false);
        if (!deleted)
        {
            throw new KeyNotFoundException("The archived session no longer exists or has already been restored.");
        }
    }

    private async Task<T> WithSessionDbAsync<T>(
        Func<SessionDb, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        if (_host?.IsReady == true)
        {
            return await operation(_host.Sessions).ConfigureAwait(false);
        }

        _home.EnsureDirectoryStructure();
        await using var database = await SessionDb.OpenAsync(
            Path.Combine(_home.Directory, "state.db"),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return await operation(database).ConfigureAwait(false);
    }

    private static object? NormalizeConfigValue(AgentConfigFieldDefinition definition, object? value)
    {
        var validation = DesktopSettingsSchema.GetDescriptor(definition.Key).ValidateCandidate?.Invoke(value);
        if (validation is { Ok: false }) throw new ArgumentException(validation.Message, definition.Key);
        object? normalized = definition.Kind switch
        {
            AgentConfigFieldKind.Toggle => value is bool flag
                ? flag
                : bool.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), out var parsed) && parsed,
            AgentConfigFieldKind.Integer => Convert.ToInt32(value, CultureInfo.InvariantCulture),
            AgentConfigFieldKind.Number => Convert.ToDouble(value, CultureInfo.InvariantCulture),
            AgentConfigFieldKind.StringList => value is string text
                ? text.Split([',', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Distinct(StringComparer.Ordinal).ToArray()
                : value is IEnumerable list
                    ? list.Cast<object?>().Select(item => Convert.ToString(item, CultureInfo.InvariantCulture)?.Trim())
                        .Where(item => !string.IsNullOrWhiteSpace(item)).Distinct(StringComparer.Ordinal).ToArray()
                    : Array.Empty<string>(),
            AgentConfigFieldKind.Json => NormalizeJsonValue(value),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim() ?? string.Empty,
        };

        if (definition.Options.Count > 0
            && normalized is string option
            && !definition.Options.Contains(option, StringComparer.Ordinal))
        {
            throw new ArgumentException($"{definition.Label} must be one of: {string.Join(", ", definition.Options)}.");
        }

        if (normalized is IConvertible convertible
            && definition.Kind is AgentConfigFieldKind.Integer or AgentConfigFieldKind.Number)
        {
            var number = convertible.ToDouble(CultureInfo.InvariantCulture);
            if (definition.Minimum is { } minimum && number < minimum
                || definition.Maximum is { } maximum && number > maximum)
            {
                throw new ArgumentOutOfRangeException(
                    definition.Key,
                    $"{definition.Label} must be between {definition.Minimum?.ToString(CultureInfo.InvariantCulture) ?? "−∞"} and {definition.Maximum?.ToString(CultureInfo.InvariantCulture) ?? "+∞"}.");
            }
        }

        return normalized;
    }

    private static object? NormalizeJsonValue(object? value)
    {
        if (value is not string json) return value;
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip,
            MaxDepth = 64,
        });
        return ConvertJson(document.RootElement);
    }

    private static object? ConvertJson(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject().ToDictionary(
            property => property.Name,
            property => ConvertJson(property.Value),
            StringComparer.Ordinal),
        JsonValueKind.Array => element.EnumerateArray().Select(ConvertJson).ToList(),
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Number when element.TryGetInt64(out var integer) => integer,
        JsonValueKind.Number => element.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };

    private static void DeepMerge(
        Dictionary<string, object?> target,
        IReadOnlyDictionary<string, object?> incoming)
    {
        foreach (var pair in incoming)
        {
            if (target.TryGetValue(pair.Key, out var existing)
                && existing is Dictionary<string, object?> existingMap
                && pair.Value is IReadOnlyDictionary<string, object?> incomingMap)
            {
                DeepMerge(existingMap, incomingMap);
            }
            else
            {
                target[pair.Key] = pair.Value;
            }
        }
    }

    private static object? CloneDefault(object? value) => value switch
    {
        string[] strings => strings.ToArray(),
        object?[] objects => objects.ToArray(),
        IReadOnlyDictionary<string, object?> map => map.ToDictionary(
            pair => pair.Key,
            pair => CloneDefault(pair.Value),
            StringComparer.Ordinal),
        _ => value,
    };

    private static AgentCredentialSettings ToCredentialSettings(
        AgentCredentialDefinition definition,
        string? value,
        bool isCustom)
    {
        var configured = !string.IsNullOrEmpty(value);
        return new AgentCredentialSettings(
            definition.Key,
            definition.DisplayName,
            definition.ProviderId,
            definition.ProviderName,
            definition.Category,
            definition.Description,
            definition.DocumentationUrl,
            definition.IsSecret,
            definition.IsAdvanced,
            isCustom,
            configured,
            configured ? MaskCredential(value!) : string.Empty);
    }

    private static string MaskCredential(string value)
    {
        if (value.Length <= 4)
        {
            return "••••••••";
        }

        return $"••••••••{value[^4..]}";
    }

    private async Task WriteCredentialAuditAsync(
        string action,
        string key,
        CancellationToken cancellationToken)
    {
        try
        {
            Directory.CreateDirectory(_home.LogsDirectory);
            var line = $"{DateTimeOffset.UtcNow:O}\tsettings.credentials.{action}\t{key}{Environment.NewLine}";
            await File.AppendAllTextAsync(
                Path.Combine(_home.LogsDirectory, "settings-audit.log"),
                line,
                new UTF8Encoding(false),
                cancellationToken).ConfigureAwait(false);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private async Task<CredentialProbeResult> ValidateCredentialAsync(
        string key,
        string value,
        CancellationToken cancellationToken)
    {
        Uri? endpoint = key switch
        {
            "OPENROUTER_API_KEY" => new Uri("https://openrouter.ai/api/v1/key"),
            "OPENAI_API_KEY" => new Uri("https://api.openai.com/v1/models"),
            "XAI_API_KEY" => new Uri("https://api.x.ai/v1/models"),
            "GEMINI_API_KEY" or "GOOGLE_API_KEY" => new Uri(
                $"https://generativelanguage.googleapis.com/v1beta/models?key={Uri.EscapeDataString(value)}"),
            _ => null,
        };
        if (endpoint is null)
        {
            return new CredentialProbeResult(CredentialProbeStatus.NotAvailable, "Saved. This provider has no safe validation endpoint.");
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
            if (key is not ("GEMINI_API_KEY" or "GOOGLE_API_KEY"))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", value);
            }

            var probeClient = _host?.CredentialProbeHttpClient;
            if (probeClient is null)
            {
                return new CredentialProbeResult(
                    CredentialProbeStatus.NotAvailable,
                    "Saved without a live probe because the policy client is unavailable.");
            }
            using var response = await probeClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return new CredentialProbeResult(CredentialProbeStatus.Rejected, "The provider rejected this credential; it was not saved.");
            }

            if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                return new CredentialProbeResult(CredentialProbeStatus.Valid, "Credential validated and saved.");
            }

            return new CredentialProbeResult(
                CredentialProbeStatus.NotAvailable,
                $"Saved. The validation endpoint returned {(int)response.StatusCode}; the provider can be retried from chat.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            return new CredentialProbeResult(
                CredentialProbeStatus.NotAvailable,
                "Saved without live validation because the provider could not be reached.");
        }
    }

    private static string NormalizeCredentialCategory(string category) =>
        category.Trim().ToLowerInvariant() switch
        {
            "providers" or "api" or "api-keys" => "provider",
            "tools" => "tool",
            "settings" or "keys" => "setting",
            "all" or "" => "all",
            var value => value,
        };

    private static bool CredentialCategoryMatches(string requested, string actual) =>
        requested == "all"
        || string.Equals(requested, actual, StringComparison.OrdinalIgnoreCase)
        || requested == "provider" && actual == "custom"
        || requested == "setting" && actual == "custom";

    private enum CredentialProbeStatus
    {
        NotAvailable,
        Valid,
        Rejected,
    }

    private sealed record CredentialProbeResult(CredentialProbeStatus Status, string Message);
}

internal sealed record AgentConfigFieldDefinition(
    string SectionId,
    string Key,
    string Group,
    string Label,
    string Description,
    AgentConfigFieldKind Kind,
    object? DefaultValue,
    IReadOnlyList<string> Options,
    double? Minimum = null,
    double? Maximum = null,
    string DependsOnKey = "",
    string DependsOnValue = "",
    bool RequiresRestart = false,
    string EnvironmentVariable = "",
    SettingVisibility Visibility = SettingVisibility.Standard,
    IReadOnlyList<string>? SearchKeywords = null);

internal sealed record AgentConfigSectionDefinition(
    string Id,
    string Title,
    string Description,
    IReadOnlyList<AgentConfigFieldDefinition> Fields,
    IReadOnlyList<string> ExtensionSlots);

internal static class AgentSettingsCatalog
{
    private static readonly IReadOnlyList<AgentConfigFieldDefinition> Fields =
        DesktopSettingsSchema.AgentDescriptors
            .Where(descriptor => !descriptor.IsSecret && !descriptor.IsWriteOnly)
            .Select(ToDefinition)
            .ToArray();

    public static AgentConfigSectionDefinition GetSection(string id)
    {
        var schema = DesktopSettingsSchema.GetSection(id);
        return new AgentConfigSectionDefinition(
            schema.Id,
            schema.Title,
            schema.Description,
            Fields.Where(field => string.Equals(field.SectionId, schema.Id, StringComparison.Ordinal)).ToArray(),
            schema.ExtensionSlots);
    }

    public static AgentConfigFieldDefinition GetField(string key) =>
        Fields.FirstOrDefault(field => string.Equals(field.Key, key?.Trim(), StringComparison.Ordinal))
        ?? throw new KeyNotFoundException($"Unknown Agent setting: {key}");

    private static AgentConfigFieldDefinition ToDefinition(SettingDescriptor descriptor) =>
        new(
            descriptor.SectionId,
            descriptor.Key,
            descriptor.Group,
            descriptor.DisplayName,
            descriptor.PlainLanguage,
            descriptor.ValueType switch
            {
                SettingValueType.Boolean => AgentConfigFieldKind.Toggle,
                SettingValueType.Integer => AgentConfigFieldKind.Integer,
                SettingValueType.Number => AgentConfigFieldKind.Number,
                SettingValueType.Choice => AgentConfigFieldKind.Choice,
                SettingValueType.StringList => AgentConfigFieldKind.StringList,
                SettingValueType.Json => AgentConfigFieldKind.Json,
                SettingValueType.Path or SettingValueType.Text => AgentConfigFieldKind.Text,
                SettingValueType.Secret => throw new InvalidOperationException(
                    "Secret schema fields must use a write-only credential extension."),
                _ => throw new ArgumentOutOfRangeException(nameof(descriptor.ValueType)),
            },
            descriptor.DefaultValue,
            descriptor.Options,
            descriptor.Minimum,
            descriptor.Maximum,
            string.Join(',', descriptor.Dependencies.Select(item => item.Key)),
            string.Join(',', descriptor.Dependencies.Select(item => item.ExpectedValue)),
            descriptor.Behavior == SettingApplyBehavior.RestartRequired,
            descriptor.EnvironmentVariable,
            descriptor.Visibility,
            descriptor.SearchKeywords);
}
internal sealed record AgentCredentialDefinition(
    string Key,
    string DisplayName,
    string ProviderId,
    string ProviderName,
    string Category,
    string Description,
    string DocumentationUrl,
    bool IsSecret,
    bool IsAdvanced);

internal static class AgentCredentialCatalog
{
    public static IReadOnlyList<AgentCredentialDefinition> Definitions { get; } = Build();

    public static AgentCredentialDefinition? TryGet(string key) =>
        Definitions.FirstOrDefault(item => string.Equals(item.Key, key, StringComparison.OrdinalIgnoreCase));

    private static IReadOnlyList<AgentCredentialDefinition> Build()
    {
        var definitions = new List<AgentCredentialDefinition>();
        foreach (var provider in ProviderCatalog.Definitions.Where(provider => provider.Id != "custom"))
        {
            foreach (var variable in provider.ApiKeyEnvironmentVariables.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                definitions.Add(new AgentCredentialDefinition(
                    variable,
                    "API key",
                    provider.Id,
                    provider.DisplayName,
                    "provider",
                    $"Credential used by {provider.DisplayName}.",
                    ProviderDocumentation(provider.Id),
                    true,
                    false));
            }

            if (!string.IsNullOrWhiteSpace(provider.BaseUrlEnvironmentVariable))
            {
                definitions.Add(new AgentCredentialDefinition(
                    provider.BaseUrlEnvironmentVariable,
                    "Base URL",
                    provider.Id,
                    provider.DisplayName,
                    "provider",
                    $"Optional endpoint override for {provider.DisplayName}.",
                    string.Empty,
                    false,
                    true));
            }
        }

        definitions.AddRange(
        [
            D("TAVILY_API_KEY", "Tavily API key", "Tavily", "tool", "Tavily web search.", "https://app.tavily.com/home"),
            D("SEARXNG_URL", "SearXNG URL", "SearXNG", "tool", "Self-hosted SearXNG search endpoint.", "https://docs.searxng.org/", secret: false, advanced: true),
            D("BRAVE_SEARCH_API_KEY", "Brave Search API key", "Brave Search", "tool", "Brave Search API access.", "https://api.search.brave.com/app/keys"),
            D("VOICE_TOOLS_OPENAI_KEY", "OpenAI voice key", "Voice", "tool", "Separate OpenAI credential used by voice tools.", "https://platform.openai.com/api-keys"),
            D("GROQ_API_KEY", "Groq API key", "Voice", "tool", "Groq Whisper speech-to-text access.", "https://console.groq.com/keys"),
            D("ELEVENLABS_API_KEY", "ElevenLabs API key", "Voice", "tool", "ElevenLabs speech tools.", "https://elevenlabs.io/app/settings/api-keys"),
            D("MISTRAL_API_KEY", "Mistral API key", "Mistral", "tool", "Mistral OCR and document tools.", "https://console.mistral.ai/api-keys"),
            D("DEEPINFRA_API_KEY", "DeepInfra API key", "Voice", "tool", "DeepInfra speech and inference endpoints.", "https://deepinfra.com/dash/api_keys"),
            D("MINIMAX_GROUP_ID", "MiniMax group ID", "Voice", "tool", "Optional account group used by the MiniMax speech endpoint.", "https://platform.minimax.io/", secret: false, advanced: true),
        ]);

        return definitions
            .GroupBy(item => item.Key, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();
    }

    private static AgentCredentialDefinition D(
        string key,
        string label,
        string provider,
        string category,
        string description,
        string docs,
        bool secret = true,
        bool advanced = false) =>
        new(key, label, provider.ToLowerInvariant().Replace(' ', '-'), provider, category, description, docs, secret, advanced);

    private static string ProviderDocumentation(string id) => id switch
    {
        "openrouter" => "https://openrouter.ai/settings/keys",
        "openai-api" => "https://platform.openai.com/api-keys",
        "anthropic" => "https://console.anthropic.com/settings/keys",
        "gemini" => "https://aistudio.google.com/app/apikey",
        "xai" => "https://console.x.ai/",
        "qwen" => "https://bailian.console.aliyun.com/",
        "deepseek" => "https://platform.deepseek.com/api_keys",
        "huggingface" => "https://huggingface.co/settings/tokens",
        _ => string.Empty,
    };
}
