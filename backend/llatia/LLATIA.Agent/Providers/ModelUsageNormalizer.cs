
using System.Text.Json;

namespace LLATIA.Agent.Providers;

internal static class ModelUsageNormalizer
{
    public static ModelUsage FromOpenAiChat(JsonElement usage)
    {
        var promptDetails = ReadObject(usage, "prompt_tokens_details", "input_tokens_details");
        var completionDetails = ReadObject(
            usage,
            "completion_tokens_details",
            "output_tokens_details");
        var cacheRead = ReadInt64(promptDetails, "cached_tokens")
            ?? ReadInt64(usage, "cache_read_input_tokens");
        var cacheWrite = ReadInt64(
                promptDetails,
                "cache_write_tokens",
                "cache_creation_tokens")
            ?? ReadInt64(usage, "cache_creation_input_tokens");

        return ModelUsage.FromInclusiveInputTotal(
            ReadInt64(usage, "prompt_tokens", "input_tokens"),
            ReadInt64(usage, "completion_tokens", "output_tokens"),
            ReadInt64(usage, "total_tokens"),
            cacheRead,
            cacheWrite,
            ReadInt64(completionDetails, "reasoning_tokens"));
    }

    public static ModelUsage FromResponses(JsonElement usage)
    {
        var inputDetails = ReadObject(usage, "input_tokens_details", "prompt_tokens_details");
        var outputDetails = ReadObject(
            usage,
            "output_tokens_details",
            "completion_tokens_details");
        var cacheRead = ReadInt64(inputDetails, "cached_tokens")
            ?? ReadInt64(usage, "cache_read_input_tokens");
        var cacheWrite = ReadInt64(
                inputDetails,
                "cache_creation_tokens",
                "cache_write_tokens")
            ?? ReadInt64(usage, "cache_creation_input_tokens");

        return ModelUsage.FromInclusiveInputTotal(
            ReadInt64(usage, "input_tokens", "prompt_tokens"),
            ReadInt64(usage, "output_tokens", "completion_tokens"),
            ReadInt64(usage, "total_tokens"),
            cacheRead,
            cacheWrite,
            ReadInt64(outputDetails, "reasoning_tokens"));
    }

    public static ModelUsage FromAnthropic(JsonElement usage)
        => ModelUsage.FromExclusiveInput(
            ReadInt64(usage, "input_tokens"),
            ReadInt64(usage, "output_tokens"),
            ReadInt64(usage, "cache_read_input_tokens"),
            ReadInt64(usage, "cache_creation_input_tokens"));

    public static long? ReadInt64(JsonElement element, params string[] names)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var name in names)
        {
            if (element.TryGetProperty(name, out var value)
                && value.ValueKind == JsonValueKind.Number
                && value.TryGetInt64(out var parsed))
            {
                return parsed;
            }
        }

        return null;
    }

    private static JsonElement ReadObject(JsonElement element, params string[] names)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var name in names)
            {
                if (element.TryGetProperty(name, out var value)
                    && value.ValueKind == JsonValueKind.Object)
                {
                    return value;
                }
            }
        }

        return default;
    }
}
