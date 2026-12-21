
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using LLATIA.Core.Ai;

namespace LLATIA.Core.Agentic;

public static class AgenticToolCallMapper
{
    public static AiToolDefinition ToAiToolDefinition(ToolDefinition definition) => new()
    {
        Name = definition.Name,
        Description = definition.Description,
        ParametersJsonSchema = definition.ToOpenAiFunction()["function"]?["parameters"]?.ToJsonString() ?? "{}",
    };

    public static IReadOnlyList<AiToolDefinition> ToAiToolDefinitions(IEnumerable<ToolDefinition> definitions)
        => (definitions ?? Enumerable.Empty<ToolDefinition>()).Select(ToAiToolDefinition).ToArray();

    public static AiToolCall ToAiToolCall(ParsedToolCall call) => new()
    {
        Id = AiToolCallId.New(),
        Function = new AiToolCallFunction(call.ToolName, SafeRawJson(call.Arguments)),
    };

    public static AiToolResultMessage ToResultMessage(AiToolCall call, string observation, bool isError) => new()
    {
        ToolCallId = call.Id,
        ToolName = call.Function.Name,
        Content = observation ?? string.Empty,
        IsError = isError,
    };

    public static string SummarizeArguments(JsonElement arguments, int maxKeys = 6)
    {
        try
        {
            if (arguments.ValueKind != JsonValueKind.Object) return "";
            var keys = arguments.EnumerateObject().Select(p => p.Name).Take(maxKeys + 1).ToList();
            return keys.Count <= maxKeys ? string.Join(",", keys) : string.Join(",", keys.Take(maxKeys)) + ",…";
        }
        catch { return ""; }
    }

    private static string SafeRawJson(JsonElement arguments)
    {
        try { return arguments.ValueKind == JsonValueKind.Undefined ? "{}" : arguments.GetRawText(); }
        catch { return "{}"; }
    }
}
