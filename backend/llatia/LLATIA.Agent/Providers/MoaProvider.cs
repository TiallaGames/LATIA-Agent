
using System.Collections;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLATIA.Agent.Engine;
using LLATIA.Agent.Events;

namespace LLATIA.Agent.Providers;

public sealed record MoaModelSlot(
    string Provider,
    string Model,
    string? ReasoningEffort = null,
    int? MaxTokens = null)
{
    public string Label => string.IsNullOrWhiteSpace(ReasoningEffort)
        ? $"{Provider}:{Model}"
        : $"{Provider}:{Model}[reasoning={ReasoningEffort}]";
}

public sealed record MoaPreset(
    string Name,
    bool Enabled,
    IReadOnlyList<MoaModelSlot> ReferenceModels,
    MoaModelSlot Aggregator,
    double? ReferenceTemperature,
    double? AggregatorTemperature,
    int? ReferenceMaxTokens,
    string Fanout);

public sealed record MoaConfiguration(
    string DefaultPreset,
    string ActivePreset,
    bool SaveTraces,
    string TraceDirectory,
    IReadOnlyDictionary<string, MoaPreset> Presets)
{
    public const string DefaultPresetName = "default";

    private static readonly MoaModelSlot[] DefaultReferences =
    [
        new("openai-codex", "gpt-5.5"),
        new("openrouter", "deepseek/deepseek-v4-pro"),
    ];

    private static readonly MoaModelSlot DefaultAggregator =
        new("openrouter", "anthropic/claude-opus-4.8");

    public MoaPreset Resolve(string? name)
    {
        var requested = string.IsNullOrWhiteSpace(name) ? DefaultPreset : name.Trim();
        if (!Presets.TryGetValue(requested, out var preset))
        {
            throw new KeyNotFoundException($"Unknown Mixture of Agents preset '{requested}'.");
        }

        return preset;
    }

    public static MoaConfiguration Parse(object? raw)
    {
        var root = AsDictionary(raw) ?? new Dictionary<string, object?>(StringComparer.Ordinal);
        var presets = new Dictionary<string, MoaPreset>(StringComparer.Ordinal);
        var presetRoot = AsDictionary(Get(root, "presets"));
        if (presetRoot is not null)
        {
            foreach (var pair in presetRoot)
            {
                var name = pair.Key.Trim();
                if (name.Length > 0)
                {
                    presets[name] = ParsePreset(name, pair.Value);
                }
            }
        }

        if (presets.Count == 0)
        {
            presets[DefaultPresetName] = ParsePreset(DefaultPresetName, root);
        }

        var defaultName = Text(Get(root, "default_preset"));
        if (defaultName.Length == 0 || !presets.ContainsKey(defaultName))
        {
            defaultName = presets.Keys.First();
        }

        var activeName = Text(Get(root, "active_preset"));
        if (!presets.ContainsKey(activeName))
        {
            activeName = string.Empty;
        }

        return new MoaConfiguration(
            defaultName,
            activeName,
            Boolean(Get(root, "save_traces"), false),
            Text(Get(root, "trace_dir")),
            presets);
    }

    public Dictionary<string, object?> ToConfigTree()
    {
        var presets = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var pair in Presets)
        {
            presets[pair.Key] = PresetTree(pair.Value);
        }

        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["default_preset"] = DefaultPreset,
            ["active_preset"] = ActivePreset,
            ["save_traces"] = SaveTraces,
            ["trace_dir"] = TraceDirectory,
            ["presets"] = presets,
        };
    }

    private static MoaPreset ParsePreset(string name, object? raw)
    {
        var value = AsDictionary(raw) ?? new Dictionary<string, object?>(StringComparer.Ordinal);
        var references = new List<MoaModelSlot>();
        if (Get(value, "reference_models") is IEnumerable enumerable
            && Get(value, "reference_models") is not string)
        {
            foreach (var item in enumerable)
            {
                if (ParseSlot(item) is { } slot)
                {
                    references.Add(slot);
                }
            }
        }

        if (references.Count == 0)
        {
            references.AddRange(DefaultReferences);
        }

        var aggregator = ParseSlot(Get(value, "aggregator")) ?? DefaultAggregator;
        var fanout = Text(Get(value, "fanout")).ToLowerInvariant();
        if (fanout is not ("per_iteration" or "user_turn"))
        {
            fanout = "per_iteration";
        }

        return new MoaPreset(
            name,
            Boolean(Get(value, "enabled"), true),
            references,
            aggregator,
            NullableDouble(Get(value, "reference_temperature")),
            NullableDouble(Get(value, "aggregator_temperature")),
            PositiveInt(Get(value, "reference_max_tokens")),
            fanout);
    }

    private static MoaModelSlot? ParseSlot(object? raw)
    {
        var value = AsDictionary(raw);
        if (value is null)
        {
            return null;
        }

        var provider = Text(Get(value, "provider"));
        var model = Text(Get(value, "model"));
        if (provider.Length == 0 || model.Length == 0
            || provider.Equals("moa", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var effort = NormalizeEffort(Get(value, "reasoning_effort"));
        return new MoaModelSlot(provider, model, effort, PositiveInt(Get(value, "max_tokens")));
    }

    private static Dictionary<string, object?> PresetTree(MoaPreset preset) => new(StringComparer.Ordinal)
    {
        ["enabled"] = preset.Enabled,
        ["reference_models"] = preset.ReferenceModels.Select(SlotTree).ToArray(),
        ["aggregator"] = SlotTree(preset.Aggregator),
        ["reference_temperature"] = preset.ReferenceTemperature,
        ["aggregator_temperature"] = preset.AggregatorTemperature,
        ["reference_max_tokens"] = preset.ReferenceMaxTokens,
        ["fanout"] = preset.Fanout,
    };

    private static Dictionary<string, object?> SlotTree(MoaModelSlot slot)
    {
        var value = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["provider"] = slot.Provider,
            ["model"] = slot.Model,
        };
        if (!string.IsNullOrWhiteSpace(slot.ReasoningEffort))
        {
            value["reasoning_effort"] = slot.ReasoningEffort;
        }

        if (slot.MaxTokens is > 0)
        {
            value["max_tokens"] = slot.MaxTokens;
        }

        return value;
    }

    private static string? NormalizeEffort(object? value)
    {
        if (value is false)
        {
            return "none";
        }

        var text = Text(value).ToLowerInvariant();
        return text is "none" or "minimal" or "low" or "medium" or "high" or "xhigh" or "max" or "ultra"
            ? text
            : null;
    }

    private static IReadOnlyDictionary<string, object?>? AsDictionary(object? value)
    {
        if (value is IReadOnlyDictionary<string, object?> readOnly)
        {
            return readOnly;
        }

        if (value is IDictionary<string, object?> generic)
        {
            return new Dictionary<string, object?>(generic, StringComparer.Ordinal);
        }

        if (value is IDictionary dictionary)
        {
            var result = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (DictionaryEntry pair in dictionary)
            {
                var key = Convert.ToString(pair.Key, CultureInfo.InvariantCulture)?.Trim();
                if (!string.IsNullOrEmpty(key))
                {
                    result[key] = pair.Value;
                }
            }

            return result;
        }

        return null;
    }

    private static object? Get(IReadOnlyDictionary<string, object?> value, string key)
        => value.FirstOrDefault(pair => string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase)).Value;

    private static string Text(object? value)
        => Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim() ?? string.Empty;

    private static bool Boolean(object? value, bool fallback) => value switch
    {
        bool flag => flag,
        string text when bool.TryParse(text, out var flag) => flag,
        _ => fallback,
    };

    private static int? PositiveInt(object? value)
        => int.TryParse(Text(value), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
           && number > 0
            ? number
            : null;

    private static double? NullableDouble(object? value)
        => double.TryParse(Text(value), NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
           && double.IsFinite(number)
            ? number
            : null;
}

public sealed record MoaRuntimeSlot(
    MoaModelSlot Configuration,
    IModelProvider? Provider,
    string? UnavailableReason = null,
    MoaUsageRoute? UsageRoute = null);

public sealed record MoaUsageRoute(
    string ProviderId,
    string Model,
    string? BaseUrl,
    ModelProviderApiMode ApiMode);

public sealed record MoaTraceOptions(bool Enabled, string Directory)
{
    public static MoaTraceOptions Disabled { get; } = new(false, string.Empty);
}

public sealed class MoaProvider : IModelProvider, IModelProviderStreamPolicy
{
    private const int ReferenceToolResultBudget = 4_000;
    private const string AdvisoryInstruction =
        "[The conversation above is the current state of the task. Give your most intelligent judgement: "
        + "what is going on, what should happen next, what risks or mistakes you see, and how the acting agent should proceed.]";
    private const string ReferenceSystemPrompt =
        "You are a reference advisor in a Mixture of Agents (MoA) process. You are NOT the acting agent and you do NOT execute anything: "
        + "you cannot call tools, run commands, browse, or access files, repositories, or URLs, and you should not try to or apologize for being unable to. "
        + "A separate aggregator/orchestrator model holds those capabilities and will take the actual actions.\n\n"
        + "The conversation below is the current state of a task handled by that acting agent. Give your most intelligent analysis: understand the goal, "
        + "reason about the problem, and advise what to do next. Surface concrete next steps and tool-use strategy, likely pitfalls and risks, and anything "
        + "the acting agent may have missed. Assume referenced files, URLs, and systems exist and reason from the context instead of asking for access.\n\n"
        + "Respond with advice directly—no preamble or access disclaimer. This is private guidance for the aggregator, not an answer shown to the user.";

    private readonly string _sessionId;
    private readonly MoaPreset _preset;
    private readonly IReadOnlyList<MoaRuntimeSlot> _references;
    private readonly MoaRuntimeSlot _aggregator;
    private readonly IAgentEventBus _events;
    private readonly MoaTraceOptions _trace;
    private readonly IUsageCostEstimator _usageCostEstimator;
    private readonly SemaphoreSlim _turnGate = new(1, 1);
    private string _referenceCacheKey = string.Empty;
    private IReadOnlyList<ReferenceResult> _referenceCache = Array.Empty<ReferenceResult>();

    public MoaProvider(
        string sessionId,
        MoaPreset preset,
        IReadOnlyList<MoaRuntimeSlot> references,
        MoaRuntimeSlot aggregator,
        IAgentEventBus events,
        MoaTraceOptions? trace = null,
        IUsageCostEstimator? usageCostEstimator = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        _sessionId = sessionId;
        _preset = preset ?? throw new ArgumentNullException(nameof(preset));
        _references = references ?? throw new ArgumentNullException(nameof(references));
        _aggregator = aggregator ?? throw new ArgumentNullException(nameof(aggregator));
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _trace = trace ?? MoaTraceOptions.Disabled;
        _usageCostEstimator = usageCostEstimator ?? UnknownUsageCostEstimator.Instance;
        if (_aggregator.Provider is null)
        {
            throw new ArgumentException("A Mixture of Agents preset requires an available aggregator provider.", nameof(aggregator));
        }
    }

    public ModelProviderApiMode ApiMode => _aggregator.Provider!.ApiMode;

    public TimeSpan StaleTimeout => _aggregator.Provider is IModelProviderStreamPolicy policy
        ? policy.StaleTimeout
        : AgentEngineOptions.DefaultStaleTimeout;

    public async IAsyncEnumerable<ModelStreamEvent> StreamChatAsync(
        ModelChatRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        await _turnGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var advisory = BuildAdvisoryMessages(request.Messages);
            var signatureMessages = _preset.Fanout == "user_turn"
                ? ThroughLastRealUser(advisory)
                : advisory;
            var key = BuildCacheKey(signatureMessages);
            IReadOnlyList<ReferenceResult> references;
            var cacheHit = key == _referenceCacheKey && _referenceCache.Count > 0;
            if (cacheHit)
            {
                references = _referenceCache;
            }
            else
            {
                references = _preset.Enabled
                    ? await RunReferencesAsync(advisory, request, cancellationToken).ConfigureAwait(false)
                    : Array.Empty<ReferenceResult>();
                _referenceCacheKey = key;
                _referenceCache = references;
                await PublishReferencesAsync(references, cancellationToken).ConfigureAwait(false);
            }

            var aggregatorRequest = CloneForAggregator(request, references);
            var referenceUsage = cacheHit ? ModelUsageTotal.Empty : SumUsage(references.Select(item => item.Usage));
            var aggregatorUsage = ModelUsageTotal.Empty;
            FinishEvent? finish = null;
            var aggregatorText = new StringBuilder();
            var aggregatorReasoning = new StringBuilder();
            var aggregatorToolDeltas = new JsonArray();
            await foreach (var item in _aggregator.Provider!
                               .StreamChatAsync(aggregatorRequest, cancellationToken)
                               .ConfigureAwait(false))
            {
                switch (item)
                {
                    case ProviderFailureEvent:
                        yield return item;
                        yield break;
                    case TextDeltaEvent text:
                        aggregatorText.Append(text.Text);
                        yield return item;
                        break;
                    case ReasoningDeltaEvent reasoning:
                        aggregatorReasoning.Append(reasoning.Text);
                        yield return item;
                        break;
                    case ToolCallDeltaEvent tool:
                        aggregatorToolDeltas.Add(new JsonObject
                        {
                            ["index"] = tool.Index,
                            ["id"] = tool.Id,
                            ["name"] = tool.Name,
                            ["arguments_delta"] = tool.ArgumentsDelta,
                            ["initial_arguments"] = tool.InitialArguments?.DeepClone(),
                        });
                        yield return item;
                        break;
                    case UsageEvent usage:
                        aggregatorUsage = ModelUsageTotal.From(usage.Usage);
                        break;
                    case FinishEvent completed:
                        finish = completed;
                        break;
                    default:
                        yield return item;
                        break;
                }
            }

            var combined = referenceUsage + aggregatorUsage;
            var componentCosts = new List<UsageCostResult>();
            if (!cacheHit)
            {
                componentCosts.AddRange(references
                    .Where(item => item.Cost is not null)
                    .Select(item => item.Cost!));
            }

            var aggregatorCost = await EstimateCostAsync(
                _aggregator,
                aggregatorUsage,
                cancellationToken).ConfigureAwait(false);
            componentCosts.Add(aggregatorCost);
            var combinedCost = CombineCosts(componentCosts);
            yield return new UsageEvent(combined.ToUsage(combinedCost, componentCosts.Count));

            if (finish is not null)
            {
                yield return finish with { Model = finish.Model ?? _aggregator.Configuration.Model };
            }

            if (references.Count > 0)
            {
                await SaveTraceAsync(
                    references,
                    cacheHit,
                    aggregatorRequest.Messages,
                    aggregatorText.ToString(),
                    aggregatorReasoning.ToString(),
                    aggregatorToolDeltas,
                    aggregatorUsage,
                    aggregatorCost,
                    cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _turnGate.Release();
        }
    }

    private async Task<IReadOnlyList<ReferenceResult>> RunReferencesAsync(
        IReadOnlyList<ModelMessage> advisory,
        ModelChatRequest source,
        CancellationToken cancellationToken)
    {
        using var concurrency = new SemaphoreSlim(Math.Min(4, Math.Max(1, _references.Count)));
        var tasks = _references.Select((slot, index) => RunReferenceAsync(
            slot,
            index,
            advisory,
            source,
            concurrency,
            cancellationToken)).ToArray();
        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private async Task<ReferenceResult> RunReferenceAsync(
        MoaRuntimeSlot slot,
        int index,
        IReadOnlyList<ModelMessage> advisory,
        ModelChatRequest source,
        SemaphoreSlim concurrency,
        CancellationToken cancellationToken)
    {
        var messages = new List<ModelMessage>(advisory.Count + 1)
        {
            ModelMessage.Text("system", ReferenceSystemPrompt),
        };
        messages.AddRange(advisory.Select(CloneMessage));
        if (slot.Provider is null)
        {
            return new ReferenceResult(
                index,
                slot.Configuration.Label,
                $"[failed: {slot.UnavailableReason ?? "provider unavailable"}]",
                ModelUsageTotal.Empty,
                null,
                messages);
        }

        await concurrency.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ReasoningConfiguration? reasoning = null;
            if (!string.IsNullOrWhiteSpace(slot.Configuration.ReasoningEffort))
            {
                ReasoningConfigurationResolver.TryParse(slot.Configuration.ReasoningEffort, out reasoning!);
            }

            var text = new StringBuilder();
            var thought = new StringBuilder();
            var usage = ModelUsageTotal.Empty;
            await foreach (var item in slot.Provider.StreamChatAsync(
                               new ModelChatRequest
                               {
                                   Model = slot.Configuration.Model,
                                   Messages = messages,
                                   Tools = Array.Empty<JsonObject>(),
                                   MaxOutputTokens = slot.Configuration.MaxTokens
                                                     ?? _preset.ReferenceMaxTokens,
                                   Temperature = _preset.ReferenceTemperature,
                                   Reasoning = reasoning,
                                   FastMode = false,
                                   AdditionalParameters = new Dictionary<string, JsonNode?>(StringComparer.Ordinal),
                               },
                               cancellationToken).ConfigureAwait(false))
            {
                switch (item)
                {
                    case ProviderFailureEvent failure:
                        throw failure.ToException();
                    case TextDeltaEvent delta:
                        text.Append(delta.Text);
                        break;
                    case ReasoningDeltaEvent delta:
                        thought.Append(delta.Text);
                        break;
                    case UsageEvent current:
                        usage = ModelUsageTotal.From(current.Usage);
                        break;
                }
            }

            var output = text.Length > 0 ? text.ToString() : thought.ToString();
            if (string.IsNullOrWhiteSpace(output))
            {
                output = "[failed: reference returned no usable text]";
            }

            var cost = await EstimateCostAsync(slot, usage, cancellationToken).ConfigureAwait(false);
            return new ReferenceResult(
                index,
                slot.Configuration.Label,
                output.Trim(),
                usage,
                cost,
                messages);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is ModelProviderException
                                          or HttpRequestException
                                          or IOException
                                          or InvalidOperationException
                                          or NotSupportedException)
        {
            var reason = exception is ModelProviderException provider
                ? provider.Kind.ToString().ToLowerInvariant()
                : exception.GetType().Name;
            return new ReferenceResult(
                index,
                slot.Configuration.Label,
                $"[failed: {reason}]",
                ModelUsageTotal.Empty,
                UsageCostResult.Unknown,
                messages);
        }
        finally
        {
            concurrency.Release();
        }
    }

    private async Task PublishReferencesAsync(
        IReadOnlyList<ReferenceResult> references,
        CancellationToken cancellationToken)
    {
        for (var index = 0; index < references.Count; index++)
        {
            var reference = references[index];
            await _events.PublishAsync(
                new AgentEvent(
                    AgentEventType.MoaReference,
                    _sessionId,
                    JsonSerializer.SerializeToElement(new
                    {
                        index = index + 1,
                        count = references.Count,
                        label = reference.Label,
                        text = reference.Text,
                    })),
                cancellationToken).ConfigureAwait(false);
        }

        if (references.Count > 0)
        {
            await _events.PublishAsync(
                new AgentEvent(
                    AgentEventType.MoaAggregating,
                    _sessionId,
                    JsonSerializer.SerializeToElement(new
                    {
                        aggregator = _aggregator.Configuration.Label,
                        ref_count = references.Count,
                    })),
                cancellationToken).ConfigureAwait(false);
        }
    }

    private ModelChatRequest CloneForAggregator(
        ModelChatRequest source,
        IReadOnlyList<ReferenceResult> references)
    {
        var messages = source.Messages.Select(CloneMessage).ToList();
        if (references.Count > 0)
        {
            var joined = string.Join(
                "\n\n",
                references.Select((reference, index) =>
                    $"Reference {index + 1} — {reference.Label}:\n{reference.Text}"));
            var guidance =
                "[Mixture of Agents reference context]\n"
                + $"Preset: {_preset.Name}\n"
                + $"Aggregator/acting model: {_aggregator.Configuration.Label}\n"
                + $"References: {string.Join(", ", references.Select(item => item.Label))}\n\n"
                + "Use these reference responses as private context. You are the aggregator and acting model: answer the user directly or call tools as needed.\n\n"
                + joined;
            AttachGuidance(messages, guidance);
        }

        ReasoningConfiguration? reasoning = null;
        if (!string.IsNullOrWhiteSpace(_aggregator.Configuration.ReasoningEffort))
        {
            ReasoningConfigurationResolver.TryParse(_aggregator.Configuration.ReasoningEffort, out reasoning!);
        }

        return new ModelChatRequest
        {
            Model = _aggregator.Configuration.Model,
            Messages = messages,
            Tools = source.Tools,
            ToolCatalogFingerprint = source.ToolCatalogFingerprint,
            MaxOutputTokens = source.MaxOutputTokens,
            Temperature = _preset.AggregatorTemperature ?? source.Temperature,
            Reasoning = reasoning ?? source.Reasoning,
            FastMode = source.FastMode,
            ServiceTier = source.ServiceTier,
            BypassResponseCache = source.BypassResponseCache,
            NativeResponsesCompaction = source.NativeResponsesCompaction,
            AdditionalParameters = source.AdditionalParameters,
        };
    }

    private static IReadOnlyList<ModelMessage> BuildAdvisoryMessages(IReadOnlyList<ModelMessage> messages)
    {
        var result = new List<ModelMessage>();
        foreach (var message in messages)
        {
            var role = message.Role.Trim().ToLowerInvariant();
            if (role == "system")
            {
                continue;
            }

            if (role == "tool")
            {
                var toolText = Truncate(ExtractText(message.Content), ReferenceToolResultBudget);
                var label = string.IsNullOrWhiteSpace(message.Name) ? "tool" : message.Name;
                var block = $"[tool result: {label}]\n{toolText}";
                if (result.Count > 0 && result[^1].Role == "assistant")
                {
                    result[^1] = ModelMessage.Text(
                        "assistant",
                        JoinText(ExtractText(result[^1].Content), block));
                }
                else
                {
                    result.Add(ModelMessage.Text("user", block));
                }

                continue;
            }

            var content = ExtractText(message.Content);
            if (role == "assistant" && message.ToolCalls.Count > 0)
            {
                var calls = string.Join(
                    "\n",
                    message.ToolCalls.Select(call =>
                        $"[called tool: {call.Name}({call.Arguments?.ToJsonString() ?? "{}"})]"));
                content = JoinText(content, calls);
            }

            if (content.Length > 0)
            {
                result.Add(ModelMessage.Text(role == "assistant" ? "assistant" : "user", content));
            }
        }

        if (result.Count > 0 && result[^1].Role == "assistant")
        {
            result.Add(ModelMessage.Text("user", AdvisoryInstruction));
        }

        return result;
    }

    private static IReadOnlyList<ModelMessage> ThroughLastRealUser(IReadOnlyList<ModelMessage> messages)
    {
        for (var index = messages.Count - 1; index >= 0; index--)
        {
            if (messages[index].Role == "user"
                && !string.Equals(ExtractText(messages[index].Content), AdvisoryInstruction, StringComparison.Ordinal))
            {
                return messages.Take(index + 1).ToArray();
            }
        }

        return messages;
    }

    private string BuildCacheKey(IReadOnlyList<ModelMessage> messages)
    {
        var value = new StringBuilder(_preset.Name);
        foreach (var slot in _references)
        {
            value.Append('\0').Append(slot.Configuration.Label);
        }

        foreach (var message in messages)
        {
            value.Append('\0').Append(message.Role).Append(':').Append(ExtractText(message.Content));
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value.ToString())));
    }

    private static ModelMessage CloneMessage(ModelMessage source) => new(
        source.Role,
        source.Content?.DeepClone())
    {
        ToolCalls = source.ToolCalls.Select(call => call with { Arguments = call.Arguments?.DeepClone() }).ToArray(),
        ToolCallId = source.ToolCallId,
        Name = source.Name,
        CacheablePrefixLength = source.CacheablePrefixLength,
        PromptManifest = source.PromptManifest,
        ReasoningContent = source.ReasoningContent,
        ProviderStateItems = source.ProviderStateItems
            .Select(item => (JsonObject)item.DeepClone())
            .ToArray(),
    };

    private static void AttachGuidance(IList<ModelMessage> messages, string guidance)
    {
        if (messages.Count > 0 && messages[^1].Role == "user")
        {
            var last = messages[^1];
            if (last.Content is JsonValue scalar && scalar.TryGetValue<string>(out var text))
            {
                messages[^1] = last with { Content = JsonValue.Create(text + "\n\n" + guidance) };
                return;
            }

            if (last.Content is JsonArray parts)
            {
                var clone = (JsonArray)parts.DeepClone();
                clone.Add(new JsonObject { ["type"] = "text", ["text"] = "\n\n" + guidance });
                messages[^1] = last with { Content = clone };
                return;
            }
        }

        messages.Add(ModelMessage.Text("user", guidance));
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

        if (content is JsonArray parts)
        {
            var values = new List<string>();
            foreach (var part in parts)
            {
                if (part is JsonObject block)
                {
                    var type = block["type"]?.GetValue<string>() ?? string.Empty;
                    var blockText = block["text"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(blockText))
                    {
                        values.Add(blockText);
                    }
                    else if (type.Contains("image", StringComparison.OrdinalIgnoreCase))
                    {
                        values.Add("[image attachment]");
                    }
                }
                else if (part is JsonValue value && value.TryGetValue<string>(out var partText))
                {
                    values.Add(partText);
                }
            }

            return string.Join("\n", values);
        }

        return content.ToJsonString();
    }

    private static string JoinText(string first, string second)
        => first.Length == 0 ? second : second.Length == 0 ? first : first + "\n" + second;

    private static string Truncate(string value, int budget)
    {
        if (value.Length <= budget)
        {
            return value;
        }

        var half = budget / 2;
        return value[..half]
               + $"\n[... {value.Length - (half * 2)} chars omitted ...]\n"
               + value[^half..];
    }

    private static ModelUsageTotal SumUsage(IEnumerable<ModelUsageTotal> values)
        => values.Aggregate(ModelUsageTotal.Empty, (current, value) => current + value);

    private async ValueTask<UsageCostResult> EstimateCostAsync(
        MoaRuntimeSlot slot,
        ModelUsageTotal usage,
        CancellationToken cancellationToken)
    {
        if (!usage.HasValue || slot.UsageRoute is not { } route)
        {
            return UsageCostResult.Unknown;
        }

        return await _usageCostEstimator.EstimateAsync(
            route.ProviderId,
            route.Model,
            route.BaseUrl,
            route.ApiMode,
            usage.ToUsage(),
            cancellationToken).ConfigureAwait(false);
    }

    private static UsageCostResult CombineCosts(IEnumerable<UsageCostResult> costs)
    {
        var values = costs.ToArray();
        if (values.Length == 0)
        {
            return UsageCostResult.Unknown;
        }

        var known = values.All(value => value.AmountUsd is not null);
        return new UsageCostResult(
            known ? values.Sum(value => value.AmountUsd!.Value) : null,
            known ? MergeLabels(values.Select(value => value.Status)) : "unknown",
            MergeLabels(values.Select(value => value.Source)),
            MergeNullableLabels(values.Select(value => value.PricingVersion)),
            MergeNullableLabels(values.Select(value => value.BillingMode)),
            MergeNullableLabels(values.Select(value => value.BillingProvider)),
            MergeNullableLabels(values.Select(value => value.BillingBaseUrl)));
    }

    private static string MergeLabels(IEnumerable<string> values)
    {
        var distinct = values.Distinct(StringComparer.Ordinal).ToArray();
        return distinct.Length == 1 ? distinct[0] : "mixed";
    }

    private static string? MergeNullableLabels(IEnumerable<string?> values)
    {
        var distinct = values.Distinct(StringComparer.Ordinal).ToArray();
        return distinct.Length == 1 ? distinct[0] : "mixed";
    }

    private async Task SaveTraceAsync(
        IReadOnlyList<ReferenceResult> references,
        bool referenceCacheHit,
        IReadOnlyList<ModelMessage> aggregatorInput,
        string aggregatorOutput,
        string aggregatorReasoning,
        JsonArray toolCallDeltas,
        ModelUsageTotal aggregatorUsage,
        UsageCostResult aggregatorCost,
        CancellationToken cancellationToken)
    {
        if (!_trace.Enabled || string.IsNullOrWhiteSpace(_trace.Directory))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(_trace.Directory);
            var referenceNodes = new JsonArray();
            foreach (var reference in references)
            {
                referenceNodes.Add(new JsonObject
                {
                    ["label"] = reference.Label,
                    ["input_messages"] = TraceMessages(reference.InputMessages),
                    ["output"] = reference.Text,
                    ["usage"] = TraceUsage(reference.Usage, reference.Cost),
                });
            }

            var trace = new JsonObject
            {
                ["timestamp"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                ["session_id"] = _sessionId,
                ["preset"] = _preset.Name,
                ["reference_cache_hit"] = referenceCacheHit,
                ["reference_outputs"] = referenceNodes,
                ["aggregator"] = new JsonObject
                {
                    ["label"] = _aggregator.Configuration.Label,
                    ["input_messages"] = TraceMessages(aggregatorInput),
                    ["output"] = aggregatorOutput,
                    ["reasoning"] = aggregatorReasoning,
                    ["tool_call_deltas"] = toolCallDeltas.DeepClone(),
                    ["usage"] = TraceUsage(aggregatorUsage, aggregatorCost),
                    ["streamed"] = true,
                },
            };
            var fileName = string.Concat(_sessionId.Select(character =>
                Path.GetInvalidFileNameChars().Contains(character) ? '_' : character));
            var path = Path.Combine(_trace.Directory, fileName + ".jsonl");
            await File.AppendAllTextAsync(
                path,
                trace.ToJsonString() + Environment.NewLine,
                Encoding.UTF8,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is IOException
                                          or UnauthorizedAccessException
                                          or ArgumentException
                                          or NotSupportedException
                                          or JsonException)
        {
        }
    }

    private static JsonArray TraceMessages(IEnumerable<ModelMessage> messages)
    {
        var result = new JsonArray();
        foreach (var message in messages)
        {
            var calls = new JsonArray();
            foreach (var call in message.ToolCalls)
            {
                calls.Add(new JsonObject
                {
                    ["id"] = call.Id,
                    ["name"] = call.Name,
                    ["arguments"] = call.Arguments?.DeepClone(),
                });
            }

            result.Add(new JsonObject
            {
                ["role"] = message.Role,
                ["content"] = message.Content?.DeepClone(),
                ["tool_calls"] = calls,
                ["tool_call_id"] = message.ToolCallId,
                ["name"] = message.Name,
            });
        }

        return result;
    }

    private static JsonObject TraceUsage(ModelUsageTotal usage, UsageCostResult? cost) => new()
    {
        ["input_tokens"] = usage.Input,
        ["output_tokens"] = usage.Output,
        ["total_tokens"] = usage.Total,
        ["cache_read_tokens"] = usage.CacheRead,
        ["cache_write_tokens"] = usage.CacheWrite,
        ["reasoning_tokens"] = usage.Reasoning,
        ["estimated_cost_usd"] = cost?.AmountUsd,
        ["cost_status"] = cost?.Status,
        ["cost_source"] = cost?.Source,
        ["pricing_version"] = cost?.PricingVersion,
    };

    private sealed record ReferenceResult(
        int Index,
        string Label,
        string Text,
        ModelUsageTotal Usage,
        UsageCostResult? Cost,
        IReadOnlyList<ModelMessage> InputMessages);

    private readonly record struct ModelUsageTotal(
        long Input,
        long Output,
        long Total,
        long CacheRead,
        long CacheWrite,
        long Reasoning,
        bool HasValue)
    {
        public static ModelUsageTotal Empty => new(0, 0, 0, 0, 0, 0, false);

        public static ModelUsageTotal From(ModelUsage usage)
        {
            var input = usage.InputTokens ?? 0;
            var output = usage.OutputTokens ?? 0;
            var cacheRead = usage.CacheReadTokens ?? 0;
            var cacheWrite = usage.CacheWriteTokens ?? 0;
            return new ModelUsageTotal(
                input,
                output,
                usage.TotalTokens ?? input + cacheRead + cacheWrite + output,
                cacheRead,
                cacheWrite,
                usage.ReasoningTokens ?? 0,
                true);
        }

        public ModelUsage ToUsage(UsageCostResult? cost = null, long apiCalls = 1)
            => HasValue
                ? new ModelUsage(Input, Output, Total, CacheRead, CacheWrite, Reasoning, cost, apiCalls)
                : new ModelUsage(null, null, null, null, null, null, cost, apiCalls);

        public static ModelUsageTotal operator +(ModelUsageTotal left, ModelUsageTotal right)
            => new(
                left.Input + right.Input,
                left.Output + right.Output,
                left.Total + right.Total,
                left.CacheRead + right.CacheRead,
                left.CacheWrite + right.CacheWrite,
                left.Reasoning + right.Reasoning,
                left.HasValue || right.HasValue);
    }
}
