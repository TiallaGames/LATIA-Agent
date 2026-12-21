using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;

namespace LLATIA.Agent.Subagents;

internal static class SubagentOutputContract
{
    internal const int MaximumSchemaCharacters = 64 * 1024;
    internal const int MaximumReportedErrors = 10;

    private const string ContractHeader = "OUTPUT CONTRACT (machine-validated)";

    internal static bool TryNormalize(
        JsonNode? raw,
        out JsonObject? schema,
        out string? error)
    {
        schema = null;
        error = null;
        if (raw is null)
        {
            return true;
        }

        JsonNode? candidate = raw;
        if (raw is JsonValue value && value.TryGetValue<string>(out var encoded))
        {
            try
            {
                candidate = JsonNode.Parse(encoded);
            }
            catch (JsonException)
            {
                error = "output_schema must be a JSON Schema object, not an invalid JSON string.";
                return false;
            }
        }

        if (candidate is not JsonObject objectSchema)
        {
            error = "output_schema must be a JSON Schema object.";
            return false;
        }

        var serialized = objectSchema.ToJsonString();
        if (serialized.Length > MaximumSchemaCharacters)
        {
            error = $"output_schema exceeds the {MaximumSchemaCharacters:N0}-character limit.";
            return false;
        }

        try
        {
            _ = JsonSchema.FromText(serialized);
        }
        catch (Exception exception) when (exception is JsonException
                                          or JsonSchemaException
                                          or InvalidOperationException
                                          or ArgumentException)
        {
            error = "output_schema is not a valid JSON Schema: " + exception.Message;
            return false;
        }

        schema = (JsonObject)objectSchema.DeepClone();
        return true;
    }

    internal static string AppendToContext(string? context, JsonObject schema)
    {
        var block = $"""
            {ContractHeader}:
            Your FINAL response must be one JSON value that validates against the JSON Schema below.
            Return no prose before or after the JSON. A single ```json code fence is accepted.
            {schema.ToJsonString(new JsonSerializerOptions { WriteIndented = true })}
            """;
        var prefix = context?.TrimEnd();
        return string.IsNullOrWhiteSpace(prefix) ? block : $"{prefix}\n\n{block}";
    }

    internal static SubagentSchemaValidation Validate(string? text, JsonObject schema)
    {
        var candidate = ExtractJsonCandidate(text);
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return SubagentSchemaValidation.Failure(
                "Response was empty; expected JSON matching the output contract.");
        }

        try
        {
            using var instance = JsonDocument.Parse(candidate);
            var compiled = JsonSchema.FromText(schema.ToJsonString());
            var result = compiled.Evaluate(
                instance.RootElement,
                new EvaluationOptions { OutputFormat = OutputFormat.List });
            if (result.IsValid)
            {
                return SubagentSchemaValidation.Success;
            }

            var errors = new List<string>(MaximumReportedErrors);
            CollectErrors(result, errors);
            if (errors.Count == 0)
            {
                errors.Add("$: response did not satisfy the output contract.");
            }
            return new SubagentSchemaValidation(false, errors);
        }
        catch (JsonException exception)
        {
            return SubagentSchemaValidation.Failure("Response is not valid JSON: " + exception.Message);
        }
        catch (Exception exception) when (exception is JsonSchemaException
                                          or InvalidOperationException
                                          or ArgumentException)
        {
            return SubagentSchemaValidation.Failure(
                "Output contract evaluation failed: " + exception.Message);
        }
    }

    internal static string BuildRetryMessage(IReadOnlyList<string> errors)
    {
        var detail = string.Join(Environment.NewLine, errors.Select(error => $"- {error}"));
        return $"""
            Your previous final response was rejected by the output contract validator.
            Validation errors:
            {detail}

            Reply with ONLY the corrected JSON value matching the OUTPUT CONTRACT from your task context.
            Do not include prose or an explanation.
            """;
    }

    internal static string ExtractJsonCandidate(string? text)
    {
        var raw = text?.Trim() ?? string.Empty;
        if (raw.StartsWith("```", StringComparison.Ordinal))
        {
            var firstLine = raw.IndexOf('\n');
            if (firstLine < 0)
            {
                return raw;
            }

            var fence = raw[..firstLine].TrimEnd('\r').Trim();
            if (!string.Equals(fence, "```", StringComparison.Ordinal)
                && !string.Equals(fence, "```json", StringComparison.OrdinalIgnoreCase))
            {
                return raw;
            }

            var fencedValue = raw[(firstLine + 1)..].TrimEnd();
            if (!fencedValue.EndsWith("```", StringComparison.Ordinal))
            {
                return raw;
            }

            return fencedValue[..^3].Trim();
        }

        return raw;
    }

    private static void CollectErrors(EvaluationResults result, List<string> errors)
    {
        if (errors.Count >= MaximumReportedErrors)
        {
            return;
        }

        if (result.Errors is { } resultErrors)
        {
            foreach (var message in resultErrors.Values)
            {
                var pointer = result.InstanceLocation.ToString();
                var path = string.IsNullOrEmpty(pointer) ? "$" : "$" + pointer;
                errors.Add($"{path}: {message}");
                if (errors.Count >= MaximumReportedErrors)
                {
                    return;
                }
            }
        }

        foreach (var detail in result.Details ?? [])
        {
            CollectErrors(detail, errors);
            if (errors.Count >= MaximumReportedErrors)
            {
                return;
            }
        }
    }
}

internal sealed record SubagentSchemaValidation(bool IsValid, IReadOnlyList<string> Errors)
{
    internal static SubagentSchemaValidation Success { get; } = new(true, Array.Empty<string>());

    internal static SubagentSchemaValidation Failure(string error) => new(false, [error]);
}
