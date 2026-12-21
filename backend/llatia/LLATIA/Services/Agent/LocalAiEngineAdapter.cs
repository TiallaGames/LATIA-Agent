
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Providers;
using LLATIA.Agent.Text;
using LLATIA.Core.Ai;
using LLATIA.Core.Tokens;

namespace LLATIA.Services.Agent;

public sealed class LocalAiEngineAdapter : IModelProvider, IModelProviderStreamPolicy
{
    private readonly IAiEngine _engine;
    private readonly ITokenCounter? _tokens;

    public LocalAiEngineAdapter(IAiEngine engine, ITokenCounter? tokens = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _tokens = tokens;
    }

    public ModelProviderApiMode ApiMode => ModelProviderApiMode.ChatCompletions;

    public TimeSpan StaleTimeout => Timeout.InfiniteTimeSpan;

    public async IAsyncEnumerable<ModelStreamEvent> StreamChatAsync(
        ModelChatRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var coreRequest = MapRequest(request, _engine is IAiStructuredEngine);

        if (_engine is IAiStructuredEngine structured)
        {
            var finish = AiFinishReason.Unknown;
            var text = new StringBuilder();
            var nativeCalls = new List<AiToolCall>();
            var publishedVisible = 0;
            var sawUsage = false;
            await foreach (var chunk in structured
                               .InferStructuredStreamAsync(coreRequest, cancellationToken)
                               .ConfigureAwait(false))
            {
                if (chunk.ReasoningDelta.Length > 0)
                {
                    yield return new ReasoningDeltaEvent(chunk.ReasoningDelta);
                }

                if (chunk.TextDelta.Length > 0)
                {
                    text.Append(chunk.TextDelta);
                    var shouldWithhold = coreRequest.Tools is { Count: > 0 }
                        && AiPromptToolFallback.ContainsOrPartialToolCallMarkup(text.ToString());
                    if (!shouldWithhold && publishedVisible < text.Length)
                    {
                        var visibleDelta = text.ToString(publishedVisible, text.Length - publishedVisible);
                        publishedVisible = text.Length;
                        yield return new TextDeltaEvent(visibleDelta);
                    }
                }

                if (!chunk.IsFinal)
                {
                    continue;
                }

                finish = chunk.FinishReason ?? structured.LastFinishReason;
                nativeCalls.AddRange(chunk.ToolCalls ?? Array.Empty<AiToolCall>());

                if (chunk.PromptTokens is not null
                    || chunk.CompletionTokens is not null
                    || chunk.TotalTokens is not null)
                {
                    sawUsage = true;
                    yield return new UsageEvent(new ModelUsage(
                        chunk.PromptTokens,
                        chunk.CompletionTokens,
                        chunk.TotalTokens));
                }
            }

            cancellationToken.ThrowIfCancellationRequested();

            var rawOutput = text.ToString();
            if (nativeCalls.Count == 0 && coreRequest.Tools is { Count: > 0 })
            {
                var parsed = AiPromptToolFallback.ParseResponse(rawOutput, coreRequest.Tools);
                if (parsed.HasToolCalls)
                {
                    nativeCalls.AddRange(parsed.ToolCalls);
                    finish = AiFinishReason.ToolCalls;
                }
                else if (AiPromptToolFallback.ContainsToolCallMarkup(rawOutput))
                {
                    finish = AiFinishReason.ToolCalls;
                }
            }

            if (nativeCalls.Count == 0
                && publishedVisible < rawOutput.Length
                && !AiPromptToolFallback.ContainsToolCallMarkup(rawOutput))
            {
                yield return new TextDeltaEvent(rawOutput[publishedVisible..]);
            }

            foreach (var call in nativeCalls)
            {
                yield return MapToolCall(call);
            }

            if (!sawUsage)
            {
                yield return new UsageEvent(BuildUsage(coreRequest, rawOutput));
            }

            if (finish == AiFinishReason.Unknown)
            {
                finish = structured.LastFinishReason;
            }

            yield return new FinishEvent(
                nativeCalls.Count > 0 || finish == AiFinishReason.ToolCalls
                    ? "tool_calls"
                    : MapFinishReason(finish),
                structured.ModelId);
            yield break;
        }

        if (AiPromptToolFallback.ShouldApply(coreRequest))
        {
            var fallbackRequest = AiPromptToolFallback.PrepareRequest(coreRequest);
            var raw = new StringBuilder();
            var publishedReasoning = string.Empty;
            var sawMarkup = false;
            var lastThinkScanAt = 0L;
            await foreach (var token in _engine
                               .InferStreamAsync(fallbackRequest, cancellationToken)
                               .ConfigureAwait(false))
            {
                raw.Append(token);
                sawMarkup |= token.Contains('<');

                if (!sawMarkup)
                {
                    continue;
                }

                var now = System.Diagnostics.Stopwatch.GetTimestamp();
                if (lastThinkScanAt != 0L
                    && System.Diagnostics.Stopwatch.GetElapsedTime(lastThinkScanAt, now).TotalMilliseconds < 64d)
                {
                    continue;
                }

                lastThinkScanAt = now;
                if (TryGetAppendedThinkingDelta(
                        raw.ToString(),
                        ref publishedReasoning,
                        out var thinkingDelta))
                {
                    yield return new ReasoningDeltaEvent(thinkingDelta);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();

            var rawOutput = raw.ToString();

            if (sawMarkup
                && TryGetAppendedThinkingDelta(rawOutput, ref publishedReasoning, out var reasoningTail))
            {
                yield return new ReasoningDeltaEvent(reasoningTail);
            }
            var parsed = AiPromptToolFallback.ParseResponse(
                rawOutput,
                fallbackRequest.Tools);
            if (parsed.HasToolCalls)
            {
                foreach (var call in parsed.ToolCalls)
                {
                    yield return MapToolCall(call);
                }

                yield return new UsageEvent(BuildUsage(coreRequest, rawOutput));
                yield return new FinishEvent("tool_calls", _engine.ModelId);
                yield break;
            }

            var visibleText = ThinkMarkupParser.Parse(rawOutput).VisibleText.Trim();
            if (AiPromptToolFallback.ContainsToolCallMarkup(visibleText))
            {
                yield return new UsageEvent(BuildUsage(coreRequest, rawOutput));
                yield return new FinishEvent("tool_calls", _engine.ModelId);
                yield break;
            }
            if (visibleText.Length > 0)
            {
                yield return new TextDeltaEvent(visibleText);
            }

            yield return new UsageEvent(BuildUsage(coreRequest, rawOutput));
            yield return new FinishEvent(MapFinishReason(_engine.LastFinishReason), _engine.ModelId);
            yield break;
        }

        var output = new StringBuilder();
        await foreach (var token in _engine
                           .InferStreamAsync(coreRequest, cancellationToken)
                           .ConfigureAwait(false))
        {
            if (token.Length > 0)
            {
                output.Append(token);
                yield return new TextDeltaEvent(token);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        yield return new UsageEvent(BuildUsage(coreRequest, output.ToString()));
        yield return new FinishEvent(MapFinishReason(_engine.LastFinishReason), _engine.ModelId);
    }

    internal static AiChatRequest MapRequest(ModelChatRequest request, bool supportsNativeTools)
    {
        var tools = MapTools(request.Tools);
        var sampling = AiSamplingOptions.Default with
        {
            MaxTokens = request.MaxOutputTokens is > 0
                ? request.MaxOutputTokens.Value
                : LocalModelDefaults.OutputBudgetTokens,
            Temperature = request.Temperature is { } temperature
                ? (float)temperature
                : AiSamplingOptions.Default.Temperature,
        };

        return new AiChatRequest
        {
            Messages = request.Messages.Select(MapMessage).ToArray(),
            SystemPrompt = null,
            Sampling = sampling,
            Reasoning = request.Reasoning is { } reasoning
                ? new AiReasoningOptions
                {
                    Enabled = reasoning.Enabled,
                    Effort = reasoning.EffortWireValue,
                }
                : null,
            ResetConversation = true,
            Tools = tools.Count > 0 ? tools : null,
            ToolChoice = tools.Count > 0 ? AiToolChoice.Auto : null,
            ToolCallMode = supportsNativeTools
                ? AiToolCallMode.NativePreferred
                : AiToolCallMode.PromptFallback,
        };
    }

    private static ChatMessage MapMessage(ModelMessage message)
    {
        var role = message.Role.Trim().ToLowerInvariant() switch
        {
            "system" => ChatRole.System,
            "assistant" => ChatRole.Assistant,
            "tool" => ChatRole.Tool,
            _ => ChatRole.User,
        };
        var content = ExtractText(message.Content);

        if (role == ChatRole.Tool)
        {
            var name = string.IsNullOrWhiteSpace(message.Name) ? "tool" : message.Name.Trim();
            return new ChatMessage(ChatRole.Tool, $"[{name}] {content}")
            {
                ToolCallId = message.ToolCallId,
            };
        }

        if (role == ChatRole.Assistant && message.ToolCalls.Count > 0)
        {
            var folded = new StringBuilder();
            if (content.Length > 0)
            {
                folded.Append(content.Trim()).Append('\n');
            }

            var calls = new List<AiToolCall>(message.ToolCalls.Count);
            for (var index = 0; index < message.ToolCalls.Count; index++)
            {
                var call = message.ToolCalls[index];
                var arguments = SerializeArguments(call.Arguments);
                folded.Append("<tool_call>")
                    .Append(System.Text.Json.JsonSerializer.Serialize(new { name = call.Name, arguments = JsonNode.Parse(arguments) }))
                    .AppendLine("</tool_call>");
                calls.Add(new AiToolCall
                {
                    Id = AiToolCallId.From(call.Id),
                    Function = new AiToolCallFunction(call.Name, arguments),
                    Index = index,
                });
            }

            return new ChatMessage(ChatRole.Assistant, folded.ToString().TrimEnd())
            {
                ToolCalls = calls,
            };
        }

        return new ChatMessage(role, content);
    }

    private static IReadOnlyList<AiToolDefinition> MapTools(IReadOnlyList<JsonObject> tools)
    {
        if (tools.Count == 0)
        {
            return Array.Empty<AiToolDefinition>();
        }

        var definitions = new List<AiToolDefinition>(tools.Count);
        foreach (var tool in tools)
        {
            var function = tool["function"] as JsonObject ?? tool;
            var name = function["name"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            definitions.Add(new AiToolDefinition
            {
                Name = name,
                Description = function["description"]?.GetValue<string>() ?? string.Empty,
                ParametersJsonSchema = function["parameters"]?.ToJsonString() ?? "{}",
            });
        }

        return AiToolSchemaValidator.NormalizeMany(definitions, out _);
    }

    private static bool TryGetAppendedThinkingDelta(
        string raw,
        ref string publishedReasoning,
        out string delta)
    {
        delta = string.Empty;
        var current = ThinkMarkupParser.Parse(raw).CombinedReasoning;
        if (current.Length == 0 || string.Equals(current, publishedReasoning, StringComparison.Ordinal))
        {
            return false;
        }

        if (!current.StartsWith(publishedReasoning, StringComparison.Ordinal))
        {
            return false;
        }

        delta = current[publishedReasoning.Length..];
        publishedReasoning = current;
        return delta.Length > 0;
    }

    private static ToolCallDeltaEvent MapToolCall(AiToolCall call)
    {
        JsonNode? arguments;
        try
        {
            arguments = JsonNode.Parse(call.Function.ArgumentsJson);
        }
        catch (System.Text.Json.JsonException)
        {
            arguments = new JsonObject();
        }

        return new ToolCallDeltaEvent(
            call.Index,
            call.Id.Value,
            call.Function.Name,
            InitialArguments: arguments);
    }

    private static string ExtractText(JsonNode? content)
    {
        if (content is null)
        {
            return string.Empty;
        }

        if (content is JsonValue scalar && scalar.TryGetValue<string>(out var text))
        {
            return text;
        }

        if (content is not JsonArray parts)
        {
            return content.ToJsonString();
        }

        var result = new StringBuilder();
        foreach (var part in parts)
        {
            string? partText = null;
            if (part is JsonValue value && value.TryGetValue<string>(out var valueText))
            {
                partText = valueText;
            }
            else if (part is JsonObject block
                     && block["text"] is JsonValue textValue
                     && textValue.TryGetValue<string>(out var blockText))
            {
                partText = blockText;
            }

            if (string.IsNullOrEmpty(partText))
            {
                continue;
            }

            if (result.Length > 0)
            {
                result.Append('\n');
            }

            result.Append(partText);
        }

        return result.ToString();
    }

    private static string SerializeArguments(JsonNode? arguments)
    {
        if (arguments is JsonValue value && value.TryGetValue<string>(out var raw))
        {
            return string.IsNullOrWhiteSpace(raw) ? "{}" : raw;
        }

        return arguments?.ToJsonString() ?? "{}";
    }

    private ModelUsage BuildUsage(AiChatRequest request, string completion)
    {
        long input = 0;
        foreach (var message in request.Messages)
        {
            input += CountTokens(message.Content);
        }

        var output = CountTokens(completion);
        return ModelUsage.FromInputAndOutput(input, output);
    }

    private int CountTokens(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        if (_tokens is not null)
        {
            try
            {
                return _tokens.Count(new TokenCountRequest(text)
                {
                    ModelId = _engine.ModelId,
                }).Count;
            }
            catch
            {
            }
        }

        return Math.Max(1, text.Length / 4);
    }

    private static string MapFinishReason(AiFinishReason reason)
    {
        return reason switch
        {
            AiFinishReason.LengthLimit => "length",
            AiFinishReason.ToolCalls => "tool_calls",
            AiFinishReason.ContentFilter => "content_filter",
            AiFinishReason.Cancelled => "cancelled",
            AiFinishReason.Error => "error",
            _ => "stop",
        };
    }
}
