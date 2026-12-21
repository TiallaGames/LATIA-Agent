
using System.Collections;
using System.Text.RegularExpressions;
using LLATIA.Agent.Config;

namespace LLATIA.Agent.Providers;

public enum ReasoningEffort
{
    Minimal,
    Low,
    Medium,
    High,
    XHigh,
    Max,
    Ultra,
}

public sealed record ReasoningConfiguration(bool Enabled, ReasoningEffort? Effort = null)
{
    public static ReasoningConfiguration Disabled { get; } = new(false);

    public string? EffortWireValue => Effort switch
    {
        ReasoningEffort.Minimal => "minimal",
        ReasoningEffort.Low => "low",
        ReasoningEffort.Medium => "medium",
        ReasoningEffort.High => "high",
        ReasoningEffort.XHigh => "xhigh",
        ReasoningEffort.Max => "max",
        ReasoningEffort.Ultra => "ultra",
        null => null,
        _ => throw new ArgumentOutOfRangeException(),
    };
}

public enum ModelFastModeTransport
{
    None,
    OpenAiPriority,
    AnthropicSpeed,
}

public static class ModelFastModeConfiguration
{
    public static ModelFastModeTransport Resolve(string? model)
    {
        var value = NormalizeModel(model);
        if (value.Length == 0)
        {
            return ModelFastModeTransport.None;
        }

        if (value.StartsWith("claude-", StringComparison.OrdinalIgnoreCase)
            && (value.Contains("opus-4-6", StringComparison.OrdinalIgnoreCase)
                || value.Contains("opus-4.6", StringComparison.OrdinalIgnoreCase)))
        {
            return ModelFastModeTransport.AnthropicSpeed;
        }

        if (!value.Contains("codex", StringComparison.OrdinalIgnoreCase)
            && (value.StartsWith("gpt-", StringComparison.OrdinalIgnoreCase)
                || value.StartsWith("o1", StringComparison.OrdinalIgnoreCase)
                || value.StartsWith("o3", StringComparison.OrdinalIgnoreCase)
                || value.StartsWith("o4", StringComparison.OrdinalIgnoreCase)))
        {
            return ModelFastModeTransport.OpenAiPriority;
        }

        return ModelFastModeTransport.None;
    }

    public static bool SupportsParameter(string? model)
        => Resolve(model) != ModelFastModeTransport.None;

    private static string NormalizeModel(string? model)
    {
        var value = model?.Trim() ?? string.Empty;
        var slash = value.LastIndexOf('/');
        if (slash >= 0 && slash < value.Length - 1)
        {
            value = value[(slash + 1)..];
        }

        var colon = value.IndexOf(':');
        return colon > 0 ? value[..colon] : value;
    }
}

public enum ReasoningConfigurationSource
{
    ProviderDefault,
    Global,
    ModelOverride,
    SessionOverride,
}

public sealed record ReasoningResolution(
    ReasoningConfiguration? Configuration,
    ReasoningConfigurationSource Source,
    string? MatchedModelKey = null);

public static partial class ReasoningConfigurationResolver
{
    private static readonly string[] KnownProviders =
    [
        "anthropic", "openai", "google", "openrouter", "groq", "mistral",
        "xai", "cohere", "perplexity", "together", "fireworks", "deepseek",
    ];

    private static readonly string[] KnownAggregators =
    [
        "openrouter", "opencode", "fireworks", "groq", "together",
    ];

    public static ReasoningResolution Resolve(
        AgentConfigSnapshot configuration,
        string model,
        object? sessionOverride = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        if (sessionOverride is not null && TryParse(sessionOverride, out var session))
        {
            return new ReasoningResolution(session, ReasoningConfigurationSource.SessionOverride);
        }

        var overrides = ToDictionary(configuration.Resolve("agent.reasoning_overrides"));
        if (overrides is not null && !string.IsNullOrWhiteSpace(model))
        {
            foreach (var variant in CanonicalModelVariants(model))
            {
                if (!overrides.TryGetValue(variant, out var rawOverride)
                    || !TryParse(rawOverride, out var parsedOverride))
                {
                    continue;
                }

                return new ReasoningResolution(
                    parsedOverride,
                    ReasoningConfigurationSource.ModelOverride,
                    variant);
            }
        }

        var global = configuration.Resolve("agent.reasoning_effort");
        if (TryParse(global, out var parsedGlobal))
        {
            return new ReasoningResolution(parsedGlobal, ReasoningConfigurationSource.Global);
        }

        return new ReasoningResolution(null, ReasoningConfigurationSource.ProviderDefault);
    }

    public static bool TryParse(object? value, out ReasoningConfiguration configuration)
    {
        configuration = null!;
        if (value is false)
        {
            configuration = ReasoningConfiguration.Disabled;
            return true;
        }

        if (value is null or true)
        {
            return false;
        }

        var normalized = Convert.ToString(value)?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(normalized))
        {
            return false;
        }

        if (normalized is "none" or "false" or "disabled")
        {
            configuration = ReasoningConfiguration.Disabled;
            return true;
        }

        var effort = normalized switch
        {
            "minimal" => ReasoningEffort.Minimal,
            "low" => ReasoningEffort.Low,
            "medium" => ReasoningEffort.Medium,
            "high" => ReasoningEffort.High,
            "xhigh" => ReasoningEffort.XHigh,
            "max" => ReasoningEffort.Max,
            "ultra" => ReasoningEffort.Ultra,
            _ => (ReasoningEffort)(-1),
        };
        if (!Enum.IsDefined(effort))
        {
            return false;
        }

        configuration = new ReasoningConfiguration(true, effort);
        return true;
    }

    internal static IReadOnlyList<string> CanonicalModelVariants(string model)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var variants = new List<string>();

        void Add(string? value)
        {
            if (!string.IsNullOrEmpty(value) && seen.Add(value))
            {
                variants.Add(value);
            }
        }

        void AddWithDerivatives(string value)
        {
            Add(value);
            var allDashed = value.Replace('.', '-');
            Add(allDashed);
            var allDotted = value.Replace('-', '.');
            Add(allDotted);
            Add(DashVersionToDot().Replace(value, "$1.$2"));
            Add(DotVersionToDash().Replace(value, "$1-$2"));
            Add(DashVersionToDot().Replace(allDashed, "$1.$2"));
            Add(DotVersionToDash().Replace(allDotted, "$1-$2"));
        }

        AddWithDerivatives(model);
        var parts = model.Split('/');
        if (parts.Length >= 2)
        {
            AddWithDerivatives(parts[^1]);
        }

        if (parts.Length >= 3)
        {
            AddWithDerivatives(string.Join('/', parts.Skip(1)));
        }

        foreach (var bare in variants.Where(value => !value.Contains('/')).ToArray())
        {
            foreach (var provider in KnownProviders)
            {
                Add($"{provider}/{bare}");
            }
        }

        foreach (var singleSlash in variants.Where(value => value.Count(character => character == '/') == 1).ToArray())
        {
            foreach (var aggregator in KnownAggregators)
            {
                Add($"{aggregator}/{singleSlash}");
            }
        }

        return variants;
    }

    private static IReadOnlyDictionary<string, object?>? ToDictionary(object? value)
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

    [GeneratedRegex("([0-9])-([0-9])", RegexOptions.CultureInvariant)]
    private static partial Regex DashVersionToDot();

    [GeneratedRegex("([0-9])\\.([0-9])", RegexOptions.CultureInvariant)]
    private static partial Regex DotVersionToDash();
}
