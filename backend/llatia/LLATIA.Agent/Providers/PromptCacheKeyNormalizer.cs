using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace LLATIA.Agent.Providers;

internal static class PromptCacheKeyNormalizer
{
    public const int MaxWireCharacters = 64;

    public static string? Normalize(JsonNode? value)
    {
        if (value is null)
        {
            return null;
        }

        var key = value is JsonValue scalar && scalar.TryGetValue<string>(out var text)
            ? text
            : value.ToJsonString();
        key = key.Trim();
        if (key.Length == 0)
        {
            return null;
        }

        if (key.Length <= MaxWireCharacters)
        {
            return key;
        }

        var digest = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(key)))
            .ToLowerInvariant();
        return $"pck_{digest[..24]}";
    }
}
