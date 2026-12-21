using System.Globalization;
using LLATIA.Agent.Config;

namespace LLATIA.Agent.Providers;

public static class ProviderAvailabilityPolicy
{
    public static bool IsEnabled(AgentConfigSnapshot configuration, string? provider)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (string.IsNullOrWhiteSpace(provider)
            || string.Equals(provider, "auto", StringComparison.OrdinalIgnoreCase)
            || string.Equals(provider, "moa", StringComparison.OrdinalIgnoreCase)
            || LocalLlamaRoute.IsPreset(provider))
        {
            return true;
        }

        var key = ConfigurationKey(provider);
        if (key.Length == 0)
        {
            return true;
        }

        var value = configuration.Resolve($"providers.{key}.enabled");
        return value switch
        {
            null => true,
            bool flag => flag,
            byte number => number != 0,
            sbyte number => number != 0,
            short number => number != 0,
            ushort number => number != 0,
            int number => number != 0,
            uint number => number != 0,
            long number => number != 0,
            ulong number => number != 0,
            _ => ParseText(Convert.ToString(value, CultureInfo.InvariantCulture)),
        };
    }

    public static string ConfigurationKey(string provider)
    {
        var value = provider.Trim();
        if (value.StartsWith("custom:", StringComparison.OrdinalIgnoreCase))
        {
            return value["custom:".Length..].Trim().ToLowerInvariant();
        }

        return ProviderCatalog.Normalize(value);
    }

    private static bool ParseText(string? value)
    {
        var normalized = value?.Trim().ToLowerInvariant();
        return normalized is not ("false" or "0" or "no" or "off");
    }
}
