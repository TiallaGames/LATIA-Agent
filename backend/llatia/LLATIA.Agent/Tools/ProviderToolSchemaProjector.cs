
using System.Text.Json.Nodes;

namespace LLATIA.Agent.Tools;

internal static class ProviderToolSchemaProjector
{
    private static readonly HashSet<string> OpenAiProviders = new(StringComparer.Ordinal)
    {
        "openai",
        "openai-api",
        "openai-chat",
        "openai-codex",
        "azure-openai",
        "codex",
    };

    private const string ReplaceOnlyDescription =
        "Replace one unique old_string in path with new_string using fuzzy matching; "
        + "set replace_all only when every occurrence should change.";

    public static IReadOnlyList<JsonObject> Project(
        IReadOnlyList<JsonObject> schemas,
        string? provider,
        string? model,
        out bool changed)
    {
        ArgumentNullException.ThrowIfNull(schemas);
        changed = false;
        if (IsOpenAiFamily(provider, model))
        {
            return schemas;
        }

        JsonObject[]? projected = null;
        for (var index = 0; index < schemas.Count; index++)
        {
            if (!IsPatchSchema(schemas[index]))
            {
                continue;
            }

            var replacement = (JsonObject)schemas[index].DeepClone();
            if (replacement["function"] is not JsonObject function
                || function["parameters"] is not JsonObject parameters
                || parameters["properties"] is not JsonObject properties)
            {
                continue;
            }

            function["description"] = ReplaceOnlyDescription;
            properties.Remove("mode");
            properties.Remove("patch");
            parameters["required"] = new JsonArray(
                JsonValue.Create("path"),
                JsonValue.Create("old_string"),
                JsonValue.Create("new_string"));

            projected ??= schemas.ToArray();
            projected[index] = replacement;
            changed = true;
        }

        return projected ?? schemas;
    }

    internal static bool IsOpenAiFamily(string? provider, string? model)
    {
        var normalizedProvider = provider?.Trim().ToLowerInvariant() ?? string.Empty;
        if (OpenAiProviders.Contains(normalizedProvider))
        {
            return true;
        }

        var normalizedModel = model?.Trim().ToLowerInvariant() ?? string.Empty;
        if (normalizedModel.Contains("openai/", StringComparison.Ordinal))
        {
            return true;
        }

        var separator = normalizedModel.LastIndexOf('/');
        var slug = separator >= 0 ? normalizedModel[(separator + 1)..] : normalizedModel;
        return slug.StartsWith("gpt-", StringComparison.Ordinal)
               || slug.StartsWith("gpt.", StringComparison.Ordinal)
               || slug.StartsWith("chatgpt", StringComparison.Ordinal)
               || slug.StartsWith("codex", StringComparison.Ordinal)
               || slug.StartsWith("o1", StringComparison.Ordinal)
               || slug.StartsWith("o3", StringComparison.Ordinal)
               || slug.StartsWith("o4", StringComparison.Ordinal)
               || slug.StartsWith("o5", StringComparison.Ordinal);
    }

    private static bool IsPatchSchema(JsonObject schema)
    {
        if (schema["function"] is not JsonObject function
            || function["name"] is not JsonValue name
            || !name.TryGetValue<string>(out var value))
        {
            return false;
        }

        return string.Equals(value, "patch", StringComparison.Ordinal);
    }
}
