
using System.Text.Json.Nodes;
using LLATIA.Agent.Memory;
using LLATIA.Agent.Multimodal;
using LLATIA.Agent.State;
using LLATIA.Agent.SystemPrompt;

namespace LLATIA.Agent.Context;

public static class ContextTokenEstimator
{
    public const int ImageTokenCost = 1_500;

    public static int EstimateText(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        var span = text.AsSpan();
        if (span.IndexOfAnyInRange('\u0080', char.MaxValue) < 0)
        {
            return (text.Length + 3) / 4;
        }

        var dense = 0;
        foreach (var character in span)
        {
            if (IsCjkTokenDense(character))
            {
                dense++;
            }
        }

        return dense == 0
            ? (text.Length + 3) / 4
            : dense + (text.Length - dense + 3) / 4;
    }

    public static int EstimateMessage(MessageRecord message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var tokens = EstimateText(message.ApiContent ?? message.Content)
            + EstimateText(message.ToolCalls)
            + EstimateText(message.ToolCallId)
            + EstimateText(message.ToolName)
            + EstimateProviderReasoningTokens(
                message.ReasoningContent,
                message.CodexReasoningItems)
            + EstimateText(message.Role)
            + 4;
        return tokens + EstimateImageTokens(message.CodexMessageItems);
    }

    public static int EstimateMessage(ContextMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var tokens = EstimateText(message.ApiContent ?? message.Content)
            + EstimateText(message.ToolCalls)
            + EstimateText(message.ToolCallId)
            + EstimateText(message.ToolName)
            + EstimateProviderReasoningTokens(
                message.ReasoningContent,
                message.CodexReasoningItems)
            + EstimateText(message.Role)
            + 4;
        return tokens + EstimateImageTokens(message.CodexMessageItems);
    }

    public static int EstimateMessages(IEnumerable<MessageRecord> messages)
        => messages.Sum(EstimateMessage);

    public static int EstimateMessages(IEnumerable<ContextMessage> messages)
        => messages.Sum(EstimateMessage);

    public static int EstimateJson(IEnumerable<JsonObject> values)
        => EstimateText(new JsonArray(values.Select(value => value.DeepClone()).ToArray()).ToJsonString());

    public static int EstimateRequest(
        IReadOnlyList<MessageRecord> messages,
        string systemPrompt,
        IReadOnlyList<JsonObject> tools)
        => EstimateText(systemPrompt) + EstimateJson(tools) + EstimateMessages(messages);

    public static int EstimateRequest(
        IReadOnlyList<MessageRecord> messages,
        string systemPrompt,
        int toolTokens)
        => EstimateText(systemPrompt) + Math.Max(0, toolTokens) + EstimateMessages(messages);

    private static int EstimateImageTokens(string? metadata)
    {
        var count = MultimodalMessageCodec.ReadReplayReferences(metadata).Count;
        return count <= 0
            ? 0
            : Math.Min(count, int.MaxValue / ImageTokenCost) * ImageTokenCost;
    }

    private static int EstimateProviderReasoningTokens(
        string? reasoningContent,
        string? providerStateItems)
    {
        return EstimateText(!string.IsNullOrEmpty(providerStateItems)
            ? providerStateItems
            : reasoningContent);
    }

    private static bool IsCjkTokenDense(char character)
        => character is >= '\u1100' and <= '\u11ff'
            or >= '\u2e80' and <= '\u9fff'
            or >= '\ua960' and <= '\ua97f'
            or >= '\uac00' and <= '\ud7af'
            or >= '\uf900' and <= '\ufaff'
            or >= '\uff00' and <= '\uffef';
}

public static class ContextBreakdownCalculator
{
    private static readonly IReadOnlyDictionary<string, string> Colors
        = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["system_prompt"] = "var(--context-usage-system)",
            ["tool_definitions"] = "var(--context-usage-tools)",
            ["rules"] = "var(--context-usage-rules)",
            ["skills"] = "var(--context-usage-skills)",
            ["mcp"] = "var(--context-usage-mcp)",
            ["subagent_definitions"] = "var(--context-usage-subagents)",
            ["memory"] = "var(--context-usage-memory)",
            ["conversation"] = "var(--context-usage-conversation)",
        };

    public static ContextBreakdown Compute(
        SystemPromptParts prompt,
        MemoryTurnSnapshot memory,
        IReadOnlyList<JsonObject> tools,
        IReadOnlyList<MessageRecord> messages,
        int contextLength,
        int measuredTokens,
        string model)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        ArgumentNullException.ThrowIfNull(memory);
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(messages);

        var builtin = new List<JsonObject>();
        var mcp = new List<JsonObject>();
        var subagents = new List<JsonObject>();
        foreach (var tool in tools)
        {
            var function = tool["function"] as JsonObject ?? tool;
            var name = function["name"]?.GetValue<string>() ?? string.Empty;
            if (name.StartsWith("mcp_", StringComparison.Ordinal))
            {
                mcp.Add(tool);
            }
            else if (name == "delegate_task")
            {
                subagents.Add(tool);
            }
            else
            {
                builtin.Add(tool);
            }
        }

        var memoryText = memory.SystemContext ?? string.Empty;
        var volatileWithoutMemory = string.IsNullOrEmpty(memoryText)
            ? prompt.Volatile
            : prompt.Volatile.Replace(memoryText, string.Empty, StringComparison.Ordinal).Trim();
        var categories = new[]
        {
            Category(
                "system_prompt",
                "System prompt",
                string.Join(
                    '\n',
                    new[] { prompt.Stable, volatileWithoutMemory }
                        .Where(value => !string.IsNullOrEmpty(value)))),
            Category("tool_definitions", "Tool definitions", builtin),
            Category("rules", "Rules", prompt.Context),
            Category("skills", "Skills", string.Empty),
            Category("mcp", "MCP", mcp),
            Category("subagent_definitions", "Subagent definitions", subagents),
            Category("memory", "Memory", memoryText),
            new ContextBreakdownCategory(
                "conversation",
                "Conversation",
                ContextTokenEstimator.EstimateMessages(messages),
                Colors["conversation"]),
        }.Where(category => category.Tokens > 0).ToArray();

        var estimated = categories.Sum(category => category.Tokens);
        var used = measuredTokens > 0 ? measuredTokens : estimated;
        var percent = contextLength > 0
            ? Math.Clamp((int)Math.Round(used * 100d / contextLength), 0, 100)
            : 0;
        return new ContextBreakdown(
            categories,
            contextLength,
            percent,
            used,
            estimated,
            model);
    }

    private static ContextBreakdownCategory Category(string id, string label, string text)
        => new(id, label, ContextTokenEstimator.EstimateText(text), Colors[id]);

    private static ContextBreakdownCategory Category(
        string id,
        string label,
        IEnumerable<JsonObject> values)
    {
        var materialized = values as IReadOnlyCollection<JsonObject> ?? values.ToArray();
        return new ContextBreakdownCategory(
            id,
            label,
            materialized.Count == 0 ? 0 : ContextTokenEstimator.EstimateJson(materialized),
            Colors[id]);
    }
}
