using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LLATIA.Agent.Providers;
using LLATIA.Core.Evals;

namespace LLATIA.Agent.Engine;

public sealed partial class AgentEngine
{
    private const int MaxContinueIntentRecoveries = 2;
    private const int MaxWebSearchesPerTurn = 50;
    private const int MaxSubagentSpawnsPerTurn = 50;
    private const int IdenticalCallNoticeThreshold = 3;
    private const int IdenticalResultStubMinimumCharacters = 512;
    private const string SkillCreationReminder =
        "Review whether this task revealed a verified, reusable workflow or a correction to a loaded Skill. "
        + "If useful and consistent with the user's intent and current permissions, use skill_manage to save or update it. "
        + "Keep transient progress in session history, never include credentials or private data, and do not create duplicate or speculative Skills.";

    private ToolResult ApplySkillCreationReminder(ToolResult result, ToolInvocation invocation, ToolLoopGuard guard)
    {
        if (result.IsError || _options.IsCron || _options.SkillCreationNudgeInterval == 0
            || _options.InteractionProfile?.Invoke() is { } profile && !profile.AllowsTool("skill_manage")
            || !guard.ShouldRemindAboutSkills(invocation.Call.Name, _options.SkillCreationNudgeInterval)) return result;
        if (!_tools.Schemas.Any(schema => (schema["function"]?["name"] ?? schema["name"])?.GetValue<string>() == "skill_manage")) return result;
        var content = result.Content;
        try
        {
            if (JsonNode.Parse(content) is JsonObject structured)
            {
                structured["skill_creation_reminder"] = SkillCreationReminder;
                content = structured.ToJsonString();
            }
            else content += "\n\n[Skill maintenance reminder]\n" + SkillCreationReminder;
        }
        catch (JsonException) { content += "\n\n[Skill maintenance reminder]\n" + SkillCreationReminder; }
        return result with { Content = content };
    }
    private const string ContinueIntentRecoveryPrompt =
        "You announced an immediate next action but ended before doing it. Continue now: "
        + "use the appropriate available tool instead of narrating another plan. If no tool is "
        + "actually needed, provide the complete final answer now.";

    private static readonly Regex TrailingContinueIntentPattern = new(
        "(?:\\blet me now\\b|\\bi(?:['’])?ll now\\b|\\bi will now\\b"
        + "|\\bnow i(?:['’]ll| will)\\b|\\bnext[,:] i\\b"
        + "|让我现在|现在(?:我)?(?:来|将|会)|接下来(?:我)?(?:来|将|会)"
        + "|下一步(?:我)?(?:来|将|会))"
        + "[^.!?。！？\\n]{0,100}[.:：。…]?\\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(50));

    private bool ShouldRecoverTrailingContinueIntent(ProviderTurn response)
    {
        if (response.ToolCalls.Count > 0
            || IsLengthLimited(response.FinishReason)
            || _tools.Schemas.Count == 0)
        {
            return false;
        }

        var text = response.Text.Trim();
        return text.Length is > 0 and <= 400
               && TrailingContinueIntentPattern.IsMatch(text[^Math.Min(180, text.Length)..]);
    }

    private async Task<TrailingContinueIntentRecovery> RecoverTrailingContinueIntentAsync(
        AgentTurnLease turnLease,
        ProviderTurn initial,
        string systemPrompt,
        string messageId,
        MutableUsage aggregateUsage,
        ReplayCaptureHandle? replayHandle,
        CancellationToken cancellationToken)
    {
        var current = initial;
        var activeSystemPrompt = systemPrompt;
        var attempts = 0;
        while (attempts < MaxContinueIntentRecoveries
               && ShouldRecoverTrailingContinueIntent(current))
        {
            attempts++;
            await PublishContinuationStatusAsync(
                    turnLease,
                    "recovering_continue_intent",
                    $"The model stopped after announcing its next action; continuing "
                    + $"({attempts}/{MaxContinueIntentRecoveries})...",
                    completed: false,
                    cancellationToken)
                .ConfigureAwait(false);

            activeSystemPrompt = await CompressForContinuationPressureAsync(
                    turnLease,
                    activeSystemPrompt,
                    current,
                    cancellationToken)
                .ConfigureAwait(false);

            IReadOnlyList<ModelMessage> BuildRecoveryMessages(
                IReadOnlyList<ModelMessage> baseMessages)
            {
                var messages = baseMessages.ToList();
                AppendContinueIntentScaffolding(messages, current);
                return messages;
            }

            var requestMessages = BuildRecoveryMessages(
                await BuildRequestMessagesAsync(
                        activeSystemPrompt,
                        cancellationToken,
                        turnLease)
                    .ConfigureAwait(false));
            var next = await ExecuteProviderWithRetryAsync(
                    turnLease,
                    requestMessages,
                    messageId,
                    cancellationToken,
                    systemPromptChanged: value => activeSystemPrompt = value,
                    contextRecovery: async recoveryToken =>
                    {
                        var recovered = await RecoverContextOverflowAsync(
                                turnLease,
                                activeSystemPrompt,
                                "continue the announced action",
                                recoveryToken)
                            .ConfigureAwait(false);
                        if (recovered is null)
                        {
                            return null;
                        }

                        activeSystemPrompt = recovered.SystemPrompt;
                        return BuildRecoveryMessages(recovered.Messages);
                    },
                    replayHandle: replayHandle)
                .ConfigureAwait(false);
            if (IsInterruptedProviderTurn(next))
            {
                current = MergeContinueIntentResponses(current, next);
                break;
            }

            var willRecoverAgain = attempts < MaxContinueIntentRecoveries
                                   && ShouldRecoverTrailingContinueIntent(next);
            await RecordProviderUsageAsync(
                    turnLease,
                    next,
                    aggregateUsage,
                    activeSystemPrompt,
                    captureContextUsageAnchor:
                        !IsDroppedToolCallResponse(next)
                        && !willRecoverAgain
                        && (next.ToolCalls.Count > 0
                            || (!IsLengthLimited(next.FinishReason)
                                && !RequiresVisibleAnswerRecovery(next))),
                    cancellationToken)
                .ConfigureAwait(false);
            current = MergeContinueIntentResponses(current, next);
        }

        await PublishContinuationStatusAsync(
                turnLease,
                ShouldRecoverTrailingContinueIntent(current)
                    ? "continue_intent_paused"
                    : "continue_intent_recovered",
                ShouldRecoverTrailingContinueIntent(current)
                    ? "The model again stopped after announcing an action; recovery limit reached."
                    : "The announced action continued.",
                completed: true,
                turnLease.SupersededToken)
            .ConfigureAwait(false);
        return new TrailingContinueIntentRecovery(current, activeSystemPrompt);
    }

    private static void AppendContinueIntentScaffolding(
        ICollection<ModelMessage> messages,
        ProviderTurn current)
    {
        messages.Add(new ModelMessage(
            "assistant",
            string.IsNullOrEmpty(current.Text) ? null : JsonValue.Create(current.Text))
        {
            ReasoningContent = current.HasNativeReasoning
                ? current.NativeReasoning
                : null,
            ProviderStateItems = current.ProviderStateItems.ToArray(),
        });
        messages.Add(ModelMessage.Text("user", ContinueIntentRecoveryPrompt));
    }

    private static ProviderTurn MergeContinueIntentResponses(
        ProviderTurn previous,
        ProviderTurn next)
    {
        var providerState = previous.ProviderStateItems.ToList();
        MergeContinuationProviderStateItems(providerState, next.ProviderStateItems);
        return next with
        {
            Text = AgentResponseContinuation.Merge(previous.Text, next.Text),
            Reasoning = JoinSegments(previous.Reasoning, next.Reasoning),
            NativeReasoning = previous.NativeReasoning + next.NativeReasoning,
            ProviderStateItems = providerState.ToArray(),
            HasNativeReasoning = previous.HasNativeReasoning || next.HasNativeReasoning,
            HasCommentary = previous.HasCommentary || next.HasCommentary,
            ThinkSegments = previous.ThinkSegments.Concat(next.ThinkSegments).ToArray(),
        };
    }

    private static ToolResult ApplyToolLoopObservation(
        ToolResult result,
        ToolLoopObservation observation)
    {
        if (observation.Stub is null && observation.Notice is null)
        {
            return result;
        }

        var content = observation.Stub ?? result.Content;
        if (observation.Notice is not null)
        {
            content = content.TrimEnd() + "\n\n" + observation.Notice;
        }
        var payload = result.EventPayload is null
            ? new JsonObject()
            : (JsonObject)result.EventPayload.DeepClone();
        payload["stall_guard_count"] = observation.Count;
        if (observation.Stub is not null)
        {
            payload["result_deduplicated"] = true;
            payload["result_reference_call_id"] = observation.ReferenceCallId;
        }

        return result with
        {
            Content = content,
            EventPayload = payload,
            ArtifactContent = observation.Stub is null ? result.ArtifactContent : null,
        };
    }

    private sealed class ToolLoopGuard
    {
        private int _callsSinceSkillSave;
        private int _lastSkillReminder;

        public bool ShouldRemindAboutSkills(string toolName, int interval)
        {
            if (toolName == "skill_manage") { _callsSinceSkillSave = 0; _lastSkillReminder = 0; return false; }
            if (++_callsSinceSkillSave - _lastSkillReminder < interval) return false;
            _lastSkillReminder = _callsSinceSkillSave;
            return true;
        }

        private int _webSearchCount;
        private int _subagentSpawnCount;
        private string? _signature;
        private string? _resultHash;
        private int _identicalCount;
        private string? _firstCallId;
        private readonly Dictionary<string, string> _artifactIds = new(StringComparer.Ordinal);

        public ToolResult? BeforeCall(ToolInvocation invocation)
        {
            if (invocation.ToolCall is null || invocation.Arguments is null)
            {
                return null;
            }

            if (string.Equals(invocation.Call.Name, "web_search", StringComparison.Ordinal))
            {
                if (_webSearchCount >= MaxWebSearchesPerTurn)
                {
                    return LoopCapError(
                        invocation.Call.Name,
                        MaxWebSearchesPerTurn,
                        "web searches");
                }
                _webSearchCount++;
                return null;
            }

            if (!string.Equals(invocation.Call.Name, "delegate_task", StringComparison.Ordinal))
            {
                return null;
            }

            var requested = CountSubagentSpawns(invocation.Arguments);
            if (requested == 0)
            {
                return null;
            }
            if (_subagentSpawnCount + requested > MaxSubagentSpawnsPerTurn)
            {
                return LoopCapError(
                    invocation.Call.Name,
                    MaxSubagentSpawnsPerTurn,
                    "subagent spawns");
            }
            _subagentSpawnCount += requested;
            return null;
        }

        public ToolLoopObservation Observe(
            ToolInvocation invocation,
            string result,
            bool failed)
        {
            var signature = BuildSignature(invocation);
            var resultHash = Hash(result);
            if (string.Equals(_signature, signature, StringComparison.Ordinal)
                && string.Equals(_resultHash, resultHash, StringComparison.Ordinal))
            {
                _identicalCount++;
            }
            else
            {
                _signature = signature;
                _resultHash = resultHash;
                _identicalCount = 1;
                _firstCallId = invocation.Call.Id;
            }

            var notice = !IsRepeatable(invocation.Call.Name)
                         && _identicalCount >= IdenticalCallNoticeThreshold
                ? $"[LLATIA note: this is consecutive identical call "
                  + $"#{_identicalCount} to {invocation.Call.Name}, with identical arguments "
                  + "and the same result. Do not repeat it unchanged; use the existing result, "
                  + "change the arguments, or choose another tool.]"
                : null;
            string? stub = null;
            if (!failed
                && _identicalCount >= 2
                && result.Length >= IdenticalResultStubMinimumCharacters)
            {
                var arguments = ToolArgumentDisplayRedactor.Redact(
                    invocation.Call.Name,
                    invocation.Arguments,
                    invocation.Call.RawArguments);
                var preview = arguments.Length <= 120 ? arguments : arguments[..120] + "…";
                var reference = string.IsNullOrWhiteSpace(_firstCallId)
                    ? string.Empty
                    : $" (tool_call_id {_firstCallId})";
                stub = $"[LLATIA note: this fresh {invocation.Call.Name} result is byte-identical "
                    + $"to the earlier result{reference}. Refer to that result; it has not changed. "
                    + $"Args: {preview}]";
                if (_firstCallId is not null
                    && _artifactIds.TryGetValue(_firstCallId, out var artifactId))
                {
                    stub += $"\n[The referenced full result is retained as artifact {artifactId}.]";
                }
            }

            return new ToolLoopObservation(
                notice,
                stub,
                _identicalCount,
                _firstCallId);
        }

        public void RecordArtifact(string toolCallId, JsonObject? eventPayload)
        {
            if (eventPayload?["result_artifact_id"] is JsonValue value
                && value.TryGetValue<string>(out var artifactId)
                && !string.IsNullOrWhiteSpace(artifactId))
            {
                _artifactIds[toolCallId] = artifactId;
            }
        }

        private static int CountSubagentSpawns(JsonObject arguments)
        {
            if (arguments["action"] is JsonValue actionValue
                && actionValue.TryGetValue<string>(out var action)
                && !string.IsNullOrWhiteSpace(action)
                && !string.Equals(action.Trim(), "spawn", StringComparison.OrdinalIgnoreCase))
            {
                return 0;
            }
            if (arguments["tasks"] is JsonArray tasks && tasks.Count > 0)
            {
                return tasks.Count;
            }
            return arguments["goal"] is JsonValue goal
                   && goal.TryGetValue<string>(out var text)
                   && !string.IsNullOrWhiteSpace(text)
                ? 1
                : 0;
        }

        private static ToolResult LoopCapError(string tool, int limit, string unit)
        {
            var payload = new JsonObject
            {
                ["error"] = "tool_loop_cap",
                ["tool"] = tool,
                ["limit"] = limit,
                ["unit"] = unit,
                ["message"] = $"This turn already reached the {limit} {unit} limit. "
                    + "Use the results already available and finish the task.",
            };
            return new ToolResult(
                payload.ToJsonString(),
                IsError: true,
                EventPayload: (JsonObject)payload.DeepClone());
        }

        private static bool IsRepeatable(string toolName)
            => string.Equals(toolName, "process", StringComparison.Ordinal)
               || toolName.EndsWith("_get_result", StringComparison.Ordinal)
               || toolName.EndsWith("_poll", StringComparison.Ordinal);

        private static string BuildSignature(ToolInvocation invocation)
        {
            var material = invocation.Arguments is null
                ? invocation.Call.RawArguments
                : CanonicalJson(invocation.Arguments);
            return invocation.Call.Name + ":" + Hash(material);
        }

        private static string CanonicalJson(JsonNode node)
        {
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                WriteCanonical(writer, node);
            }
            return Encoding.UTF8.GetString(stream.ToArray());
        }

        private static void WriteCanonical(Utf8JsonWriter writer, JsonNode? node)
        {
            switch (node)
            {
                case null:
                    writer.WriteNullValue();
                    break;
                case JsonObject owner:
                    writer.WriteStartObject();
                    foreach (var pair in owner.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                    {
                        writer.WritePropertyName(pair.Key);
                        WriteCanonical(writer, pair.Value);
                    }
                    writer.WriteEndObject();
                    break;
                case JsonArray array:
                    writer.WriteStartArray();
                    foreach (var child in array)
                    {
                        WriteCanonical(writer, child);
                    }
                    writer.WriteEndArray();
                    break;
                default:
                    node.WriteTo(writer);
                    break;
            }
        }

        private static string Hash(string value)
            => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }

    private sealed record ToolLoopObservation(
        string? Notice,
        string? Stub,
        int Count,
        string? ReferenceCallId);

    private sealed record TrailingContinueIntentRecovery(
        ProviderTurn Response,
        string SystemPrompt);
}
