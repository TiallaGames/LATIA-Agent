
using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LLATIA.Core.Agentic;

public sealed record ToolParameter(
    string Name,
    string Type,
    string Description,
    bool Required = false,
    IReadOnlyList<string>? Enum = null,
    object? Default = null);

public sealed record ToolDefinition(string Name, string Description, IReadOnlyList<ToolParameter> Parameters)
{
    public JsonObject ToOpenAiFunction()
    {
        var properties = new JsonObject();
        var required = new JsonArray();

        foreach (var p in Parameters)
        {
            var prop = new JsonObject
            {
                ["type"] = p.Type,
                ["description"] = p.Description
            };
            if (p.Enum is { Count: > 0 })
            {
                var en = new JsonArray();
                foreach (var v in p.Enum) en.Add(v);
                prop["enum"] = en;
            }
            properties[p.Name] = prop;
            if (p.Required) required.Add(p.Name);
        }

        return new JsonObject
        {
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = Name,
                ["description"] = Description,
                ["parameters"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = properties,
                    ["required"] = required,
                    ["additionalProperties"] = false
                }
            }
        };
    }

    public string ToPromptCatalogEntry()
    {
        var sb = new StringBuilder();
        sb.Append("- ").Append(Name).Append(": ").Append(Description).Append('\n');
        if (Parameters.Count == 0)
        {
            sb.Append("    args: (none)");
            return sb.ToString();
        }

        sb.Append("    args: ");
        for (var i = 0; i < Parameters.Count; i++)
        {
            var p = Parameters[i];
            if (i > 0) sb.Append(", ");
            sb.Append(p.Name).Append(" (").Append(p.Type);
            if (p.Required) sb.Append(", required");
            if (p.Enum is { Count: > 0 }) sb.Append(": ").Append(string.Join('|', p.Enum));
            sb.Append(')');
        }
        return sb.ToString();
    }
}

public static class ToolArgs
{
    public static string GetString(JsonElement args, string name, string fallback = "")
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var v)) return fallback;
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() ?? fallback,
            JsonValueKind.Number => v.ToString(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => fallback
        };
    }

    public static int GetInt(JsonElement args, string name, int fallback)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var v)) return fallback;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)) return n;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out var s)) return s;
        return fallback;
    }

    public static int GetIntClamped(JsonElement args, string name, int fallback, int min, int max)
        => Math.Clamp(GetInt(args, name, fallback), min, max);

    public static bool GetBool(JsonElement args, string name, bool fallback)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var v)) return fallback;
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String => bool.TryParse(v.GetString(), out var b) ? b : fallback,
            _ => fallback
        };
    }
}
