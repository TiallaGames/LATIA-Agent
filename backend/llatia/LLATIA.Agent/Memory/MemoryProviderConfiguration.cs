
using System.Globalization;
using LLATIA.Agent.Config;

namespace LLATIA.Agent.Memory;

public enum MemoryProviderConfigFieldKind
{
    Text,
    Select,
    Secret,
    Boolean,
    Number,
    Json,
}

public sealed record MemoryProviderConfigFieldOption(
    string Value,
    string Label,
    string Description = "");

public sealed record MemoryProviderConfigField
{
    public required string Key { get; init; }

    public required string Label { get; init; }

    public MemoryProviderConfigFieldKind Kind { get; init; } = MemoryProviderConfigFieldKind.Text;

    public object? DefaultValue { get; init; }

    public string Description { get; init; } = "";

    public string Placeholder { get; init; } = "";

    public IReadOnlyList<MemoryProviderConfigFieldOption> Options { get; init; }
        = Array.Empty<MemoryProviderConfigFieldOption>();

    public string EnvironmentKey { get; init; } = "";

    public IReadOnlyList<string> Aliases { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> EnvironmentFallbacks { get; init; } = Array.Empty<string>();

    public bool Inline { get; init; }

    public string Group { get; init; } = "";

    public string Info { get; init; } = "";

    public double? Minimum { get; init; }

    public double? Maximum { get; init; }

    public string DependsOnKey { get; init; } = "";

    public string DependsOnValue { get; init; } = "";

    public bool RequiresRestart { get; init; }

    public bool IsSecret => Kind == MemoryProviderConfigFieldKind.Secret;
}

public sealed record MemoryProviderConfigSchema
{
    public required string Name { get; init; }

    public required string Label { get; init; }

    public string DocumentationUrl { get; init; } = "";

    public IReadOnlyList<MemoryProviderConfigField> Fields { get; init; }
        = Array.Empty<MemoryProviderConfigField>();

    public IReadOnlyList<MemoryProviderConfigField> InlineFields =>
        Fields.Where(item => item.Inline).ToArray();
}

public sealed record MemoryProviderConfigValue(
    MemoryProviderConfigField Field,
    object? Value,
    bool IsSet);

public static class MemoryProviderConfigProjection
{
    public static IReadOnlyList<MemoryProviderConfigValue> Read(
        MemoryProviderConfigSchema schema,
        AgentConfigSnapshot configuration)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(configuration);

        return schema.Fields.Select(field => ReadField(field, configuration)).ToArray();
    }

    private static MemoryProviderConfigValue ReadField(
        MemoryProviderConfigField field,
        AgentConfigSnapshot configuration)
    {
        if (field.IsSecret)
        {
            var environmentKeys = new[] { field.EnvironmentKey }
                .Concat(field.EnvironmentFallbacks)
                .Where(key => !string.IsNullOrWhiteSpace(key));
            var isSet = environmentKeys.Any(key =>
                configuration.Environment.TryGetValue(key, out var value)
                && !string.IsNullOrWhiteSpace(value));

            return new MemoryProviderConfigValue(field, Value: null, IsSet: isSet);
        }

        var value = configuration.Resolve(field.Key);
        if (value is null)
        {
            foreach (var alias in field.Aliases)
            {
                value = configuration.Resolve(alias);
                if (value is not null)
                {
                    break;
                }
            }
        }

        return new MemoryProviderConfigValue(
            field,
            value ?? field.DefaultValue,
            IsSet: value is not null);
    }
}

public static class MemoryProviderConfigSchemas
{
    public static MemoryProviderConfigSchema LocalRag { get; } = new()
    {
        Name = MemoryProviderSelection.LocalRagProviderName,
        Label = "LLATIA local RAG",
        Fields =
        [
            new MemoryProviderConfigField
            {
                Key = ProviderMemorySurfaceOptions.QueryRewriteEnabledKey,
                Label = "Rewrite recall queries",
                Kind = MemoryProviderConfigFieldKind.Boolean,
                DefaultValue = false,
                Description = "Use the provider-agnostic auxiliary task to turn the latest message into a bounded memory question.",
                Info = "Invalid, unsafe, unavailable, or timed-out rewrites fail open to the original message.",
                Inline = true,
                Group = "Recall",
                DependsOnKey = "memory.provider",
                DependsOnValue = MemoryProviderSelection.LocalRagProviderName,
            },
            new MemoryProviderConfigField
            {
                Key = ProviderMemorySurfaceOptions.PrefetchTimeoutSecondsKey,
                Label = "Recall timeout",
                Kind = MemoryProviderConfigFieldKind.Number,
                DefaultValue = ProviderMemorySurfaceOptions.DefaultPrefetchTimeoutSeconds,
                Description = "Maximum seconds one provider recall may delay an Agent turn.",
                Info = "A timed-out provider is skipped until that exact call returns, preventing overlapping stuck requests.",
                Inline = true,
                Group = "Reliability",
                Minimum = 0.1,
                Maximum = 120,
                DependsOnKey = "memory.provider",
                DependsOnValue = MemoryProviderSelection.LocalRagProviderName,
            },
            new MemoryProviderConfigField
            {
                Key = ProviderMemorySurfaceOptions.ShutdownDrainTimeoutSecondsKey,
                Label = "Shutdown drain timeout",
                Kind = MemoryProviderConfigFieldKind.Number,
                DefaultValue = ProviderMemorySurfaceOptions.DefaultShutdownDrainTimeoutSeconds,
                Description = "Bounded time to drain provider writes when a Session or host is closing.",
                Info = "Queued writes retain FIFO order. A timeout is reported explicitly while active work finishes detached.",
                Group = "Reliability",
                Minimum = 0.1,
                Maximum = 120,
                DependsOnKey = "memory.provider",
                DependsOnValue = MemoryProviderSelection.LocalRagProviderName,
            },
        ],
    };

    public static IReadOnlyList<MemoryProviderConfigSchema> BuiltIn { get; } = [LocalRag];

    public static MemoryProviderConfigSchema? Find(string? name) =>
        BuiltIn.FirstOrDefault(schema => string.Equals(
            schema.Name,
            name?.Trim(),
            StringComparison.OrdinalIgnoreCase));
}

public sealed record ProviderMemorySurfaceOptions
{
    public const string QueryRewriteEnabledKey = "memory.query_rewrite_enabled";
    public const string PrefetchTimeoutSecondsKey = "memory.provider_prefetch_timeout_seconds";
    public const string ShutdownDrainTimeoutSecondsKey = "memory.shutdown_drain_timeout_seconds";
    public const string CheckpointTimeoutSecondsKey = "memory.checkpoint_timeout_seconds";
    public const double DefaultPrefetchTimeoutSeconds = 8;
    public const double DefaultShutdownDrainTimeoutSeconds = 5;

    public bool QueryRewriteEnabled { get; init; }

    public TimeSpan PrefetchTimeout { get; init; }
        = TimeSpan.FromSeconds(DefaultPrefetchTimeoutSeconds);

    public TimeSpan ShutdownDrainTimeout { get; init; }
        = TimeSpan.FromSeconds(DefaultShutdownDrainTimeoutSeconds);

    public TimeSpan CheckpointTimeout { get; init; } = TimeSpan.FromSeconds(120);

    public static ProviderMemorySurfaceOptions FromConfiguration(AgentConfigSnapshot configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return new ProviderMemorySurfaceOptions
        {
            QueryRewriteEnabled = ReadBoolean(configuration.Resolve(QueryRewriteEnabledKey)),
            CheckpointTimeout = TimeSpan.FromSeconds(ReadSeconds(configuration.Resolve(CheckpointTimeoutSecondsKey), 120)),
            PrefetchTimeout = TimeSpan.FromSeconds(ReadSeconds(
                configuration.Resolve(PrefetchTimeoutSecondsKey),
                DefaultPrefetchTimeoutSeconds)),
            ShutdownDrainTimeout = TimeSpan.FromSeconds(ReadSeconds(
                configuration.Resolve(ShutdownDrainTimeoutSecondsKey),
                DefaultShutdownDrainTimeoutSeconds)),
        };
    }

    private static bool ReadBoolean(object? value)
    {
        if (value is bool flag)
        {
            return flag;
        }

        return bool.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), out var parsed)
            && parsed;
    }

    private static double ReadSeconds(object? value, double fallback)
    {
        if (!double.TryParse(
                Convert.ToString(value, CultureInfo.InvariantCulture),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var seconds)
            || !double.IsFinite(seconds)
            || seconds <= 0)
        {
            return fallback;
        }

        return Math.Clamp(seconds, 0.1, 120);
    }
}
