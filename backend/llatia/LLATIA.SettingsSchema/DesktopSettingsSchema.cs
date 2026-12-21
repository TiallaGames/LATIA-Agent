using System.Collections;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using LLATIA.Agent.Memory;
using LLATIA.Core.Configuration;

namespace LLATIA.SettingsSchema;

public sealed record SettingsSchemaSection(
    string Id,
    string Route,
    string Title,
    string Description,
    IReadOnlyList<string> ExtensionSlots);

public sealed record SettingsSchemaSearchHit(
    string Key,
    string SectionId,
    string Route,
    string Label,
    string Description,
    string Group,
    SettingVisibility Visibility);

public sealed record LegacySettingsAlias(
    string Alias,
    string Canonical,
    string Kind,
    string RemoveInVersion);

public static class DesktopSettingsSchema
{
    public const string AliasRemovalVersion = "3.0";

    private static readonly IReadOnlyList<SettingsSchemaSection> SectionDefinitions =
    [
        S("model", "models", "Local Runtime", "Model context and local runtime defaults.", "local-runtime.model-picker", "local-runtime.engine-tuning"),
        S("provider", "providers", "Provider Defaults", "Provider-neutral request behavior. The account extension owns OAuth and endpoint-specific editors.", "provider.accounts", "provider.oauth"),
        S("gateway", "providers", "Gateway", "Gateway connection mode is edited by the validated connection extension.", "gateway.connection"),
        S("chat", "workspace", "Chat", "Conversation behavior, reasoning visibility, and image routing."),
        S("workspace", "workspace", "Workspace", "Default project and execution environment."),
        S("safety", "safety", "Safety", "Approvals, network boundaries, and recovery.", "safety.approvals", "safety.computer-use"),
        S("memory", "memory", "Memory & Context", "Persistent memory and context compression.", "memory.review", "memory.retrieval"),
        S("mcp", "tools", "MCP Runtime", "MCP reload behavior. Server lists and transports remain an extension editor.", "mcp.servers"),
        S("messaging", "tools", "Messaging Gateway", "Allowlisted enterprise messaging identities, channels and transport limits."),
        S("voice", "appearance", "Voice", "Speech-to-text, text-to-speech, recording, and playback."),
        S("advanced", "advanced", "Advanced", "Terminal and tool limits, Agent retries, and subagents."),
        S("web", "tools", "Web", "Search and extraction providers."),
    ];

    private static readonly IReadOnlyList<LegacySettingsAlias> AliasDefinitions =
    [
        RouteAlias("hermes-model", "models"), RouteAlias("system", "models"), RouteAlias("model", "models"),
        RouteAlias("hermes-providers", "providers"), RouteAlias("hermes-gateway", "providers"), RouteAlias("hermes-keys", "providers"),
        RouteAlias("connectivity", "tools"), RouteAlias("agent-mcp", "tools"), RouteAlias("agent-skills", "tools"), RouteAlias("connectors", "tools"),
        RouteAlias("hermes-chat", "workspace"), RouteAlias("hermes-workspace", "workspace"), RouteAlias("hermes-notifications", "workspace"), RouteAlias("hermes-archived", "workspace"),
        RouteAlias("hermes-appearance", "appearance"), RouteAlias("hermes-voice", "appearance"), RouteAlias("sync", "appearance"),
        RouteAlias("companion", "memory"), RouteAlias("intelligence", "memory"), RouteAlias("hermes-memory", "memory"),
        RouteAlias("agent-cron", "automation"), RouteAlias("hermes-safety", "safety"), RouteAlias("permissions", "safety"),
        RouteAlias("safety-data", "safety"), RouteAlias("security", "safety"), RouteAlias("hermes-about", "general"), RouteAlias("hermes-advanced", "advanced"),
        ConfigAlias("model.model", "model.default"),
        ConfigAlias("model_name", "model.default"),
        ConfigAlias("model_provider", "model.provider"),
        ConfigAlias("model.context_length", "model_context_length"),
        ConfigAlias("custom_providers", "providers"),
        ConfigAlias("display.tool_progress_overrides", "display.platforms"),
        ConfigAlias("delegation.max_async_children", "delegation.max_concurrent_children"),
        ConfigAlias("compression.summary_model", "auxiliary.compression.model"),
        ConfigAlias("compression.summary_provider", "auxiliary.compression.provider"),
        ConfigAlias("compression.summary_base_url", "auxiliary.compression.base_url"),
    ];

    private static readonly ConcurrentDictionary<string, long> AliasUsage = new(StringComparer.Ordinal);

    public static IReadOnlyList<SettingsSchemaSection> Sections => SectionDefinitions;

    public static IReadOnlyList<SettingDescriptor> Descriptors { get; } = BuildDescriptors();

    public static IReadOnlyList<SettingDescriptor> AgentDescriptors { get; } =
        Descriptors.Where(item => item.StorageScope == SettingStorageScope.AgentConfiguration).ToArray();

    public static IReadOnlyList<SettingDescriptor> DesktopApplicationDescriptors { get; } =
        Descriptors.Where(item => item.StorageScope == SettingStorageScope.DesktopApplication).ToArray();

    public static IReadOnlyList<LegacySettingsAlias> Aliases => AliasDefinitions;

    public static SettingsSchemaSection GetSection(string id) =>
        SectionDefinitions.FirstOrDefault(section => string.Equals(section.Id, id?.Trim(), StringComparison.OrdinalIgnoreCase))
        ?? throw new KeyNotFoundException($"Unknown settings section: {id}");

    public static SettingDescriptor GetDescriptor(string key) =>
        Descriptors.FirstOrDefault(item => string.Equals(item.Key, key?.Trim(), StringComparison.Ordinal))
        ?? throw new KeyNotFoundException($"Unknown setting: {key}");

    public static IReadOnlyList<SettingDescriptor> GetSectionDescriptors(string id) =>
        AgentDescriptors.Where(item => string.Equals(item.SectionId, id, StringComparison.OrdinalIgnoreCase)).ToArray();

    public static IReadOnlyList<SettingsSchemaSearchHit> Search(string? query, int maximum = 12)
    {
        var normalized = query?.Trim() ?? string.Empty;
        if (normalized.Length == 0) return Array.Empty<SettingsSchemaSearchHit>();
        maximum = Math.Clamp(maximum, 1, 50);
        return AgentDescriptors
            .Where(item => item.Visibility != SettingVisibility.Managed
                           && !item.IsSecret
                           && !item.IsWriteOnly
                           && Matches(item, normalized))
            .OrderBy(item => item.DisplayName.StartsWith(normalized, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(item => item.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Take(maximum)
            .Select(item => new SettingsSchemaSearchHit(
                item.Key, item.SectionId, item.Route, item.DisplayName, item.PlainLanguage, item.Group, item.Visibility))
            .ToArray();
    }

    public static bool TryResolveRoute(string route, out string canonical)
    {
        var candidate = route?.Trim() ?? string.Empty;
        canonical = candidate;
        var alias = AliasDefinitions.FirstOrDefault(item =>
            item.Kind == "route" && string.Equals(item.Alias, candidate, StringComparison.OrdinalIgnoreCase));
        if (alias is null) return false;
        canonical = alias.Canonical;
        RecordAliasUsage(alias);
        return true;
    }

    public static IReadOnlyDictionary<string, long> GetAliasUsageSnapshot() =>
        AliasDefinitions.ToDictionary(
            item => AliasUsageKey(item),
            item => AliasUsage.TryGetValue(AliasUsageKey(item), out var count) ? count : 0,
            StringComparer.Ordinal);

    public static IReadOnlyList<LegacySettingsAlias> FindDeprecatedConfigAliases(
        IReadOnlyDictionary<string, object?> configuration) =>
        AliasDefinitions
            .Where(alias => alias.Kind == "config" && HasReadOnlyPath(configuration, alias.Alias))
            .ToArray();

    public static void ApplyConfigMigrations(
        IDictionary<string, object?> incoming,
        ICollection<string> migrations,
        ICollection<string> conflicts)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        ArgumentNullException.ThrowIfNull(migrations);
        ArgumentNullException.ThrowIfNull(conflicts);

        foreach (var alias in AliasDefinitions.Where(item => item.Kind == "config"))
        {
            if (alias.Alias == "custom_providers")
            {
                MergeProviderAlias(incoming, alias, migrations, conflicts);
                continue;
            }

            MoveAlias(incoming, alias, migrations, conflicts);
        }
    }

    private static bool Matches(SettingDescriptor item, string query)
    {
        if (item.Key.Contains(query, StringComparison.OrdinalIgnoreCase)
            || item.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
            || item.Group.Contains(query, StringComparison.OrdinalIgnoreCase)
            || item.PlainLanguage.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
        return item.SearchKeywords.Any(keyword => keyword.Contains(query, StringComparison.OrdinalIgnoreCase));
    }

    private static void MoveAlias(
        IDictionary<string, object?> root,
        LegacySettingsAlias alias,
        ICollection<string> migrations,
        ICollection<string> conflicts)
    {
        if (!TryGetPath(root, alias.Alias, out var legacyValue)) return;
        RecordAliasUsage(alias);
        if (TryGetPath(root, alias.Canonical, out var currentValue)
            && !ValuesEqual(legacyValue, currentValue))
        {
            conflicts.Add($"Conflict {alias.Alias} ↔ {alias.Canonical}.");
            return;
        }

        if (!TryGetPath(root, alias.Canonical, out _)
            && !TrySetPath(root, alias.Canonical, legacyValue))
        {
            conflicts.Add($"Conflict {alias.Alias} ↔ {alias.Canonical}: a parent field is not an object.");
            return;
        }
        RemovePath(root, alias.Alias);
        migrations.Add($"Migrate {alias.Alias} → {alias.Canonical}; remove before {alias.RemoveInVersion}.");
    }

    private static void MergeProviderAlias(
        IDictionary<string, object?> root,
        LegacySettingsAlias alias,
        ICollection<string> migrations,
        ICollection<string> conflicts)
    {
        if (!root.TryGetValue(alias.Alias, out var value)) return;
        RecordAliasUsage(alias);
        if (value is not IDictionary<string, object?> legacy)
        {
            conflicts.Add("Conflict custom_providers: the legacy field must be an object before migration.");
            return;
        }

        if (!root.TryGetValue(alias.Canonical, out var current))
        {
            root[alias.Canonical] = new Dictionary<string, object?>(legacy, StringComparer.Ordinal);
        }
        else if (current is IDictionary<string, object?> providers)
        {
            foreach (var pair in legacy)
            {
                if (providers.TryGetValue(pair.Key, out var existing) && !ValuesEqual(existing, pair.Value))
                    conflicts.Add($"Conflict custom_providers.{pair.Key} ↔ providers.{pair.Key}.");
                else if (!providers.ContainsKey(pair.Key)) providers[pair.Key] = pair.Value;
            }
            if (conflicts.Count > 0) return;
        }
        else
        {
            conflicts.Add("Conflict custom_providers ↔ providers: current providers is not an object.");
            return;
        }

        root.Remove(alias.Alias);
        migrations.Add($"Migrate {alias.Alias} → {alias.Canonical}; remove before {alias.RemoveInVersion}.");
    }

    private static bool TryGetPath(IDictionary<string, object?> root, string path, out object? value)
    {
        object? current = root;
        foreach (var segment in path.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            if (current is not IDictionary<string, object?> map || !map.TryGetValue(segment, out current))
            {
                value = null;
                return false;
            }
        }
        value = current;
        return true;
    }

    private static bool HasReadOnlyPath(IReadOnlyDictionary<string, object?> root, string path)
    {
        object? current = root;
        foreach (var segment in path.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            switch (current)
            {
                case IReadOnlyDictionary<string, object?> readOnly when readOnly.TryGetValue(segment, out var readOnlyChild):
                    current = readOnlyChild;
                    break;
                case IDictionary<string, object?> mutable when mutable.TryGetValue(segment, out var mutableChild):
                    current = mutableChild;
                    break;
                default:
                    return false;
            }
        }
        return true;
    }

    private static bool TrySetPath(IDictionary<string, object?> root, string path, object? value)
    {
        var segments = path.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) return false;
        IDictionary<string, object?> current = root;
        for (var index = 0; index < segments.Length - 1; index++)
        {
            if (!current.TryGetValue(segments[index], out var child))
            {
                var map = new Dictionary<string, object?>(StringComparer.Ordinal);
                current[segments[index]] = map;
                current = map;
                continue;
            }
            if (child is not IDictionary<string, object?> existing) return false;
            current = existing;
        }
        current[segments[^1]] = CloneValue(value);
        return true;
    }

    private static void RemovePath(IDictionary<string, object?> root, string path)
    {
        var segments = path.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) return;
        var parents = new Stack<(IDictionary<string, object?> Parent, string Key)>();
        IDictionary<string, object?> current = root;
        for (var index = 0; index < segments.Length - 1; index++)
        {
            if (!current.TryGetValue(segments[index], out var child) || child is not IDictionary<string, object?> map) return;
            parents.Push((current, segments[index]));
            current = map;
        }
        if (!current.Remove(segments[^1])) return;
        while (current.Count == 0 && parents.TryPop(out var parent))
        {
            parent.Parent.Remove(parent.Key);
            current = parent.Parent;
        }
    }

    private static object? CloneValue(object? value) => value switch
    {
        IDictionary<string, object?> map => map.ToDictionary(pair => pair.Key, pair => CloneValue(pair.Value), StringComparer.Ordinal),
        IReadOnlyDictionary<string, object?> map => map.ToDictionary(pair => pair.Key, pair => CloneValue(pair.Value), StringComparer.Ordinal),
        IEnumerable sequence when value is not string => sequence.Cast<object?>().Select(CloneValue).ToList(),
        _ => value,
    };

    private static bool ValuesEqual(object? left, object? right) =>
        string.Equals(JsonSerializer.Serialize(Canonical(left)), JsonSerializer.Serialize(Canonical(right)), StringComparison.Ordinal);

    private static object? Canonical(object? value) => value switch
    {
        IDictionary<string, object?> map => map.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ToDictionary(pair => pair.Key, pair => Canonical(pair.Value), StringComparer.Ordinal),
        IReadOnlyDictionary<string, object?> map => map.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ToDictionary(pair => pair.Key, pair => Canonical(pair.Value), StringComparer.Ordinal),
        IEnumerable sequence when value is not string => sequence.Cast<object?>().Select(Canonical).ToArray(),
        sbyte or byte or short or ushort or int or uint or long or ulong =>
            Convert.ToDecimal(value, CultureInfo.InvariantCulture),
        float number when float.IsFinite(number) => Convert.ToDecimal(number, CultureInfo.InvariantCulture),
        double number when double.IsFinite(number) => Convert.ToDecimal(number, CultureInfo.InvariantCulture),
        decimal number => number,
        float number => number.ToString("R", CultureInfo.InvariantCulture),
        double number => number.ToString("R", CultureInfo.InvariantCulture),
        _ => value,
    };

    private static void RecordAliasUsage(LegacySettingsAlias alias) =>
        AliasUsage.AddOrUpdate(AliasUsageKey(alias), 1, static (_, count) => checked(count + 1));

    private static string AliasUsageKey(LegacySettingsAlias alias) => $"{alias.Kind}:{alias.Alias}";

    private static LegacySettingsAlias RouteAlias(string alias, string canonical) =>
        new(alias, canonical, "route", AliasRemovalVersion);

    private static LegacySettingsAlias ConfigAlias(string alias, string canonical) =>
        new(alias, canonical, "config", AliasRemovalVersion);

    private static SettingsSchemaSection S(string id, string route, string title, string description, params string[] slots) =>
        new(id, route, title, description, slots);

    private static IReadOnlyList<SettingDescriptor> BuildDescriptors() =>
        AgentSettingDefinitions.Build().Concat(DesktopApplicationSettingDefinitions.Build()).ToArray();

    internal static SettingDescriptor Field(
        string section,
        string key,
        string group,
        string label,
        string description,
        SettingValueType type,
        object? defaultValue,
        IReadOnlyList<string>? options = null,
        double? minimum = null,
        double? maximum = null,
        string dependsKey = "",
        string dependsValue = "",
        bool restart = false,
        SettingVisibility visibility = SettingVisibility.Standard,
        string extensionSlot = "",
        params string[] searchKeywords)
    {
        var sectionDefinition = GetSection(section);
        var dependencies = dependsKey.Length == 0
            ? Array.Empty<SettingDependency>()
            : dependsKey.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select((dependencyKey, index) => new SettingDependency(
                    dependencyKey,
                    dependsValue.Split(',', StringSplitOptions.TrimEntries).ElementAtOrDefault(index) ?? string.Empty))
                .ToArray();
        var migrations = AliasDefinitions
            .Where(alias => alias.Kind == "config" && string.Equals(alias.Canonical, key, StringComparison.Ordinal))
            .Select(alias => new SettingMigration(alias.Alias, alias.RemoveInVersion))
            .ToArray();
        return new SettingDescriptor
        {
            Key = key,
            DisplayName = label,
            Category = sectionDefinition.Title,
            SectionId = section,
            Route = sectionDefinition.Route,
            Group = group,
            ValueType = type,
            DefaultValue = defaultValue,
            Options = options ?? Array.Empty<string>(),
            Minimum = minimum,
            Maximum = maximum,
            Dependencies = dependencies,
            Visibility = visibility,
            StorageScope = SettingStorageScope.AgentConfiguration,
            Migrations = migrations,
            SearchKeywords = searchKeywords,
            ExtensionSlot = extensionSlot,
            Behavior = restart ? SettingApplyBehavior.RestartRequired : SettingApplyBehavior.HotReload,
            Requirement = restart ? ConfigurationReloadRequirement.RequiresAppRestart : ConfigurationReloadRequirement.Immediate,
            WarningText = restart ? "New sessions use this value; restart to rebuild all services." : string.Empty,
            PlainLanguage = description,
            IsSecret = type == SettingValueType.Secret,
            IsWriteOnly = type == SettingValueType.Secret,
            ValidateCandidate = value => ValidateCandidate(type, label, value, options, minimum, maximum),
        };
    }

    internal static SettingValidationResult ValidateCandidate(
        SettingValueType type,
        string label,
        object? value,
        IReadOnlyList<string>? options,
        double? minimum,
        double? maximum)
    {
        try
        {
            if (type == SettingValueType.Secret)
                return SettingValidationResult.Fail("Secrets are write-only and must use the credential editor.");
            if (type == SettingValueType.Boolean && value is not bool
                && !bool.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), out _))
                return SettingValidationResult.Fail($"{label} must be true or false.");
            if (type == SettingValueType.Integer
                && !long.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                return SettingValidationResult.Fail($"{label} must be a whole number.");
            if (type == SettingValueType.Number
                && !double.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                return SettingValidationResult.Fail($"{label} must be a number.");
            if (type == SettingValueType.Choice && options is { Count: > 0 })
            {
                var choice = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
                if (!options.Contains(choice, StringComparer.Ordinal))
                    return SettingValidationResult.Fail($"{label} must be one of: {string.Join(", ", options)}.");
            }
            if (type is SettingValueType.Integer or SettingValueType.Number)
            {
                var number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                if (minimum is { } min && number < min || maximum is { } max && number > max)
                    return SettingValidationResult.Fail($"{label} must be between {minimum?.ToString(CultureInfo.InvariantCulture) ?? "−∞"} and {maximum?.ToString(CultureInfo.InvariantCulture) ?? "+∞"}.");
            }
            if (type == SettingValueType.Json && value is string json)
                using (JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = 64 })) { }
            return SettingValidationResult.Pass();
        }
        catch (Exception exception) when (exception is FormatException or OverflowException or JsonException)
        {
            return SettingValidationResult.Fail($"{label} has an invalid {type.ToString().ToLowerInvariant()} value.");
        }
    }

    internal static IEnumerable<SettingDescriptor> MemoryProviderFields() =>
        MemoryProviderConfigSchemas.LocalRag.Fields.Select(field => Field(
            "memory",
            field.Key,
            field.Group,
            field.Label,
            field.Description,
            field.Kind switch
            {
                MemoryProviderConfigFieldKind.Boolean => SettingValueType.Boolean,
                MemoryProviderConfigFieldKind.Number => SettingValueType.Number,
                MemoryProviderConfigFieldKind.Select => SettingValueType.Choice,
                MemoryProviderConfigFieldKind.Json => SettingValueType.Json,
                MemoryProviderConfigFieldKind.Text => SettingValueType.Text,
                MemoryProviderConfigFieldKind.Secret => SettingValueType.Secret,
                _ => throw new ArgumentOutOfRangeException(nameof(field.Kind)),
            },
            field.DefaultValue,
            field.Options.Select(option => option.Value).ToArray(),
            field.Minimum,
            field.Maximum,
            field.DependsOnKey,
            field.DependsOnValue,
            field.RequiresRestart));
}
