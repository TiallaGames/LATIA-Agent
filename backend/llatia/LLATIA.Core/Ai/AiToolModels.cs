
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace LLATIA.Core.Ai;

public readonly record struct AiToolCallId(string Value)
{
    public static AiToolCallId New() => new("call_" + Guid.NewGuid().ToString("N")[..12]);
    public static AiToolCallId From(string? raw) => new(string.IsNullOrWhiteSpace(raw) ? New().Value : raw!.Trim());
    public bool IsEmpty => string.IsNullOrEmpty(Value);
    public override string ToString() => Value;
}

public sealed record AiToolCallFunction(string Name, string ArgumentsJson);

public sealed record AiToolCall
{
    public required AiToolCallId Id { get; init; }
    public required AiToolCallFunction Function { get; init; }
    public int Index { get; init; }
}

public sealed record AiToolDefinition
{
    public required string Name { get; init; }
    public string Description { get; init; } = "";
    public string ParametersJsonSchema { get; init; } = "{}";
}

public enum AiToolChoiceMode { Auto, None, Required, Specific }

public sealed record AiToolChoice
{
    public AiToolChoiceMode Mode { get; init; } = AiToolChoiceMode.Auto;
    public string? ToolName { get; init; }

    public static AiToolChoice Auto { get; } = new();
    public static AiToolChoice None { get; } = new() { Mode = AiToolChoiceMode.None };
    public static AiToolChoice Required { get; } = new() { Mode = AiToolChoiceMode.Required };
    public static AiToolChoice For(string toolName) => new() { Mode = AiToolChoiceMode.Specific, ToolName = toolName };
}

public sealed record AiToolResultMessage
{
    public required AiToolCallId ToolCallId { get; init; }
    public string ToolName { get; init; } = "";
    public string Content { get; init; } = "";
    public bool IsError { get; init; }
}

public enum AiToolCallMode
{
    NativePreferred,
    NativeOnly,
    PromptFallback,
    Disabled
}

public sealed record AiToolExecutionPolicy
{
    public int MaxToolCalls { get; init; } = 8;
    public int MaxArgumentBytes { get; init; } = 8 * 1024;
    public int MaxResultBytes { get; init; } = 16 * 1024;
    public bool RequireValidation { get; init; } = true;
    public bool TreatResultsAsUntrusted { get; init; } = true;

    public static AiToolExecutionPolicy Default { get; } = new();
}

public sealed record AiStructuredResponse
{
    public string Text { get; init; } = "";
    public IReadOnlyList<AiToolCall> ToolCalls { get; init; } = Array.Empty<AiToolCall>();
    public AiFinishReason FinishReason { get; init; } = AiFinishReason.Unknown;
    public int? PromptTokens { get; init; }
    public int? CompletionTokens { get; init; }
    public int? TotalTokens { get; init; }

    public bool HasToolCalls => ToolCalls.Count > 0;
}

public enum AiToolPathDecision { Native, PromptFallback, Disabled, Unsupported }

public static class AiToolCallNegotiator
{
    public static AiToolPathDecision Negotiate(AiToolCallMode mode, bool toolsNative, bool toolsPromptFallback) => mode switch
    {
        AiToolCallMode.Disabled => AiToolPathDecision.Disabled,
        AiToolCallMode.NativeOnly => toolsNative ? AiToolPathDecision.Native : AiToolPathDecision.Unsupported,
        AiToolCallMode.PromptFallback => toolsPromptFallback ? AiToolPathDecision.PromptFallback : AiToolPathDecision.Unsupported,
        _ => toolsNative ? AiToolPathDecision.Native
           : toolsPromptFallback ? AiToolPathDecision.PromptFallback
           : AiToolPathDecision.Unsupported,
    };
}

public static class AiToolSchemaValidator
{
    public const int MaxNameLength = 64;
    public const int MaxDescriptionLength = 1024;
    public const int MaxSchemaBytes = 8 * 1024;
    public const int MaxTools = 64;

    public static bool TryNormalize(AiToolDefinition definition, out AiToolDefinition normalized, out string? error)
    {
        normalized = definition;
        error = null;
        if (definition is null) { error = "tool definition is null"; return false; }

        var name = (definition.Name ?? "").Trim();
        if (name.Length is 0 or > MaxNameLength) { error = $"tool name missing or longer than {MaxNameLength}"; return false; }
        foreach (var c in name)
            if (!(char.IsLetterOrDigit(c) || c is '_' or '-' or '.')) { error = $"tool name '{Clip(name, 32)}' has invalid characters"; return false; }

        var description = definition.Description ?? "";
        if (description.Length > MaxDescriptionLength) description = description[..MaxDescriptionLength] + "…";
        description = LLATIA.Core.Agents.SecretRedactor.Redact(description);

        var schema = string.IsNullOrWhiteSpace(definition.ParametersJsonSchema) ? "{}" : definition.ParametersJsonSchema!;
        if (Encoding.UTF8.GetByteCount(schema) > MaxSchemaBytes) { error = $"parameters schema exceeds {MaxSchemaBytes} bytes"; return false; }
        try
        {
            using var doc = JsonDocument.Parse(schema);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) { error = "parameters schema must be a JSON object"; return false; }
            if (root.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String &&
                !string.Equals(t.GetString(), "object", StringComparison.OrdinalIgnoreCase))
            { error = "parameters schema root type must be 'object'"; return false; }
            if (root.TryGetProperty("required", out var req) && req.ValueKind != JsonValueKind.Array)
            { error = "'required' must be an array"; return false; }
        }
        catch (JsonException) { error = "parameters schema is not valid JSON"; return false; }

        normalized = definition with { Name = name, Description = description, ParametersJsonSchema = schema };
        return true;
    }

    public static IReadOnlyList<AiToolDefinition> NormalizeMany(IEnumerable<AiToolDefinition>? definitions, out IReadOnlyList<string> errors)
    {
        var ok = new List<AiToolDefinition>();
        var errs = new List<string>();
        errors = errs;
        if (definitions is null) return ok;
        foreach (var d in definitions)
        {
            if (ok.Count >= MaxTools) { errs.Add($"tool list truncated at {MaxTools}"); break; }
            if (TryNormalize(d, out var n, out var why)) ok.Add(n);
            else errs.Add(why ?? "invalid tool definition");
        }
        return ok;
    }

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}
