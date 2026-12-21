using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Config;
using LLATIA.Agent.Providers;
using LLATIA.Policy;

namespace LLATIA.Services.Agent;

public sealed partial class AgentEngineHost
{
    internal bool SupportsLocalReasoningEffort => _localAiEngine?.ModelId.Contains("qwen4", StringComparison.OrdinalIgnoreCase) == true;

    public async Task<object> CompleteWorkspaceModelAsync(JsonObject input, CancellationToken ct)
    {
        await EnsureWorkspaceReadyAsync(ct).ConfigureAwait(false);
        var config = await AgentConfigSnapshot.LoadAsync(Home, cancellationToken: ct).ConfigureAwait(false);
        var providerName = ReadConfigurationString(config.Resolve("model.provider", "HERMES_INFERENCE_PROVIDER"));
        var modelName = ReadConfigurationString(config.Resolve("model.default"));
        var resolver = CreateProviderResolverForDesktop(config);
        var resolved = await resolver.ResolveAsync(LocalLlamaRoute.IsPreset(providerName)
            ? LocalLlamaRoute.CreateResolutionRequest(LocalLlamaRoute.DefaultModel, _settings.LocalApiKey, _settings.LocalApiPort)
            : new ProviderResolutionRequest { Provider = string.IsNullOrWhiteSpace(providerName) ? "auto" : providerName,
                Model = string.IsNullOrWhiteSpace(modelName) ? null : modelName }, ct).ConfigureAwait(false);
        var catalog = new ModelMetadataCatalog(Home, _modelMetadataHttpClient
            ?? throw new InvalidOperationException("Model metadata is unavailable."));
        var metadata = await ResolveRuntimeModelMetadataAsync(resolved, catalog, ct).ConfigureAwait(false);
        if (_desktopPolicy is not null)
            PolicyProviderRuntime.AuthorizeRoute(_desktopPolicy, CreateProviderRuntimeRoute(resolved, metadata, reasoning: null));
        var messages = new List<ModelMessage>();
        foreach (var node in input["messages"] as JsonArray ?? throw new ArgumentException("Messages are required."))
        {
            if (node is not JsonObject message) throw new ArgumentException("Invalid message.");
            var role = message["role"]?.GetValue<string>() ?? "";
            if (role == "developer") role = "system";
            if (role is not ("user" or "assistant" or "system" or "tool")) throw new ArgumentException("Invalid message role.");
            var calls = new List<ModelToolCall>();
            if (message["tool_calls"] is JsonArray toolCalls)
                foreach (var call in toolCalls)
                    calls.Add(new ModelToolCall(call!["id"]!.GetValue<string>(), call["function"]!["name"]!.GetValue<string>(),
                        JsonNode.Parse(call["function"]!["arguments"]?.GetValue<string>() ?? "{}")));
            messages.Add(new ModelMessage(role, message["content"]?.DeepClone()) {
                ToolCalls = calls, ToolCallId = message["tool_call_id"]?.GetValue<string>(), Name = message["name"]?.GetValue<string>() });
        }
        if (messages.Count == 0) throw new ArgumentException("Messages cannot be empty.");
        var tools = new List<JsonObject>();
        if (input["tools"] is JsonArray definitions)
            foreach (var tool in definitions) if (tool is JsonObject value) tools.Add((JsonObject)value.DeepClone());
        var request = new ModelChatRequest { Model = resolved.Model, Messages = messages, Tools = tools,
            MaxOutputTokens = Math.Clamp(input["max_completion_tokens"]?.GetValue<int>() ?? input["max_tokens"]?.GetValue<int>() ?? 4096, 1, metadata.MaxOutputTokens),
            Temperature = input["temperature"]?.GetValue<double>() };
        var text = new StringBuilder();
        ModelUsage? usage = null;
        string? finish = null;
        var accumulated = new SortedDictionary<int, (string Id, string Name, StringBuilder Args)>();
        await foreach (var item in CreateProvider(resolved).StreamChatAsync(request, ct).WithCancellation(ct).ConfigureAwait(false))
            switch (item)
            {
                case ProviderFailureEvent failure: throw failure.ToException();
                case TextDeltaEvent delta: text.Append(delta.Text); break;
                case UsageEvent update: usage = update.Usage; break;
                case ToolCallDeltaEvent delta:
                    if (!accumulated.TryGetValue(delta.Index, out var call)) call = (delta.Id ?? "", delta.Name ?? "", new StringBuilder());
                    call.Id = delta.Id ?? call.Id; call.Name = delta.Name ?? call.Name;
                    if (delta.InitialArguments is not null) call.Args.Append(delta.InitialArguments.ToJsonString());
                    call.Args.Append(delta.ArgumentsDelta);
                    accumulated[delta.Index] = call; break;
                case FinishEvent done: finish = done.Reason; break;
            }
        if (finish is null) throw new InvalidOperationException("The model stream ended without a terminal response.");
        var outputCalls = new JsonArray();
        foreach (var call in accumulated.Values)
            outputCalls.Add(new JsonObject { ["id"] = call.Id, ["type"] = "function",
                ["function"] = new JsonObject { ["name"] = call.Name, ["arguments"] = call.Args.ToString() } });
        return new { id = "chatcmpl-" + Guid.NewGuid().ToString("N"), @object = "chat.completion", created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), model = resolved.Model,
            choices = new[] { new { index = 0, message = new JsonObject { ["role"] = "assistant", ["content"] = text.ToString(), ["tool_calls"] = outputCalls.Count > 0 ? outputCalls : null }, finish_reason = finish } },
            usage = new { prompt_tokens = usage?.InputTokens ?? 0, completion_tokens = usage?.OutputTokens ?? 0, total_tokens = usage?.TotalTokens ?? 0 } };
    }
}
