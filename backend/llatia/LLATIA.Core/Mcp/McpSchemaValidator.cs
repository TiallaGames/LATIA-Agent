
using System;
using System.Text;
using System.Text.Json;

namespace LLATIA.Core.Mcp;

public static class McpSchemaValidator
{
    public const int MaxSchemaBytes = 8192;

    public static McpSchemaValidationResult Validate(string? schema)
    {
        if (string.IsNullOrWhiteSpace(schema)) return McpSchemaValidationResult.NoSchema;

        var bytes = Encoding.UTF8.GetByteCount(schema);
        if (bytes > MaxSchemaBytes) return new McpSchemaValidationResult(false, false, bytes, $"Schema too large ({bytes} bytes).");

        try
        {
            using var doc = JsonDocument.Parse(schema);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new McpSchemaValidationResult(false, false, bytes, "Schema root is not a JSON object.");

            var typeIsObject = root.TryGetProperty("type", out var ty) && ty.ValueKind == JsonValueKind.String
                               && string.Equals(ty.GetString(), "object", StringComparison.OrdinalIgnoreCase);
            var hasProps = root.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object;
            if (!typeIsObject && !hasProps)
                return new McpSchemaValidationResult(false, false, bytes, "Schema is not object-like (no type:object / properties).");

            return new McpSchemaValidationResult(true, true, bytes, null);
        }
        catch (Exception ex)
        {
            return new McpSchemaValidationResult(false, false, bytes, "Invalid JSON schema: " + ex.Message);
        }
    }

    public static string Sanitize(string? raw)
    {
        var sb = new StringBuilder((raw ?? "").Length);
        foreach (var ch in (raw ?? "").Trim().ToLowerInvariant())
            sb.Append(char.IsLetterOrDigit(ch) || ch == '_' ? ch : '_');
        return sb.ToString().Trim('_');
    }

    public static string Namespace(string serverId, string toolName) => $"mcp.{Sanitize(serverId)}.{Sanitize(toolName)}";

    public static string ClipDescription(string? s, int max = 500)
        => string.IsNullOrEmpty(s) ? "" : (s!.Length <= max ? s : s[..max] + "…");
}
