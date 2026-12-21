
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLATIA.Agent.ContextCompiler;
using LLATIA.Agent.Network;

namespace LLATIA.Agent.Providers;

public sealed class OpenAiCompatProvider : IModelProvider
{
    private const int MaxSseEventCharacters = 1024 * 1024;
    private static readonly HashSet<string> NonTextContentPartTypes = new(
        ["image", "image_url", "input_image", "audio", "input_audio"],
        StringComparer.OrdinalIgnoreCase);
    private static readonly string[] TextContentPropertyNames =
        ["text", "content", "input_text", "output_text", "summary_text"];
    private static readonly HashSet<string> ReservedAdditionalParameters = new(
        ["model", "messages", "stream", "stream_options", "service_tier"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> KimiControlledParameters = new(
        ["max_tokens", "max_completion_tokens", "thinking", "reasoning_effort"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> K3FixedSamplingParameters = new(
        ["temperature", "top_p", "top_k", "n", "frequency_penalty", "presence_penalty"],
        StringComparer.OrdinalIgnoreCase);

    private readonly HttpClient _httpClient;
    private readonly Uri _chatCompletionsEndpoint;
    private readonly ProviderCredential? _credential;
    private readonly string _providerId = "custom";
    private readonly string _requestedProvider = "custom";
    private readonly bool _isKimiCodingOpenAiEndpoint;
    private readonly bool _isOllamaEndpoint;
    private readonly bool _isOpenRouterEndpoint;

    public OpenAiCompatProvider(
        HttpClient httpClient,
        string baseUrl,
        string? bearerToken = null)
        : this(httpClient, baseUrl, CreateLegacyCredential(bearerToken))
    {
    }

    private OpenAiCompatProvider(
        HttpClient httpClient,
        string baseUrl,
        ProviderCredential? credential)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        ArgumentNullException.ThrowIfNull(baseUrl);
        _chatCompletionsEndpoint = BuildChatCompletionsEndpoint(baseUrl);
        _isKimiCodingOpenAiEndpoint = KimiEndpointPolicy.IsCodingOpenAiEndpoint(baseUrl);
        _isOllamaEndpoint = LooksLikeOllamaEndpoint(baseUrl);
        _isOpenRouterEndpoint = IsOpenRouterEndpoint(_chatCompletionsEndpoint);
        _credential = credential;
    }

    public OpenAiCompatProvider(HttpClient httpClient, ResolvedProvider resolvedProvider)
        : this(
            httpClient,
            resolvedProvider?.BaseUrl ?? throw new ArgumentNullException(nameof(resolvedProvider)),
            resolvedProvider.Credential)
    {
        if (resolvedProvider.ApiMode != ModelProviderApiMode.ChatCompletions)
        {
            throw new ArgumentException(
                "Resolved provider must use chat_completions mode.",
                nameof(resolvedProvider));
        }

        _providerId = resolvedProvider.ProviderId;
        _requestedProvider = resolvedProvider.RequestedProvider;
    }

    public ModelProviderApiMode ApiMode => ModelProviderApiMode.ChatCompletions;

    public async IAsyncEnumerable<ModelStreamEvent> StreamChatAsync(
        ModelChatRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateRequest(request);

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, _chatCompletionsEndpoint)
        {
            Content = new StringContent(
                BuildRequestPayload(
                    request,
                    _providerId,
                    _requestedProvider,
                    _isKimiCodingOpenAiEndpoint,
                    _isOllamaEndpoint).ToJsonString(),
                Encoding.UTF8,
                "application/json"),
        };
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (request.BypassResponseCache && _isOpenRouterEndpoint)
        {
            _ = httpRequest.Headers.TryAddWithoutValidation("X-OpenRouter-Cache", "false");
        }
        BrokeredHttpRequestOptions.NormalizeCallerCancellation(httpRequest);
        HttpResponseMessage? response = null;
        try
        {
            response = await SendAsync(httpRequest, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ModelProviderException(
                ModelProviderErrorKind.Timeout,
                "The provider request timed out.");
        }
        catch (HttpRequestException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (HttpRequestException exception)
        {
            throw ClassifyTransportException(exception);
        }

        if (response is null)
        {
            yield return new FinishEvent("interrupted");
            yield break;
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var retryAt = ProviderRetryHintReader.Read(response);
                string? signal = null;
                DateTimeOffset? bodyRetryAt = null;
                try
                {
                    var details = await ProviderErrorSignalReader.ReadDetailsAsync(
                        response.Content,
                        cancellationToken).ConfigureAwait(false);
                    signal = details.Signal;
                    bodyRetryAt = details.RetryAt;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                }
                catch (HttpRequestException) when (cancellationToken.IsCancellationRequested)
                {
                }
                catch (IOException) when (cancellationToken.IsCancellationRequested)
                {
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    yield return new FinishEvent("interrupted");
                    yield break;
                }

                retryAt ??= bodyRetryAt;
                throw CreateHttpStatusException(response.StatusCode, signal, retryAt);
            }

            Stream? responseStream = null;
            try
            {
                responseStream = await response.Content.ReadAsStreamAsync(cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new ModelProviderException(
                    ModelProviderErrorKind.Timeout,
                    "The provider response stream timed out.");
            }
            catch (HttpRequestException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (IOException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (HttpRequestException)
            {
                throw new ModelProviderException(
                    ModelProviderErrorKind.StreamInterrupted,
                    "The provider response stream could not be opened.");
            }
            catch (IOException)
            {
                throw new ModelProviderException(
                    ModelProviderErrorKind.StreamInterrupted,
                    "The provider response stream could not be opened.");
            }

            if (responseStream is null)
            {
                yield return new FinishEvent("interrupted");
                yield break;
            }

            await using (responseStream)
            {
                await foreach (var streamEvent in ParseSseStreamAsync(
                    responseStream,
                    cancellationToken).ConfigureAwait(false))
                {
                    yield return streamEvent;
                }
            }
        }
    }

    public override string ToString()
        => $"OpenAiCompatProvider(Mode={ApiMode.ToWireName()}, BearerConfigured={_credential is not null}, Secret=[redacted])";

    private async ValueTask<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        if (_credential is null)
        {
            return await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
        }

        return await _credential.UseAsync(
            async (material, leaseToken) =>
            {
                var bearer = new string(material.Span);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
                try
                {
                    return await _httpClient.SendAsync(
                        request,
                        HttpCompletionOption.ResponseHeadersRead,
                        leaseToken).ConfigureAwait(false);
                }
                finally
                {
                    request.Headers.Authorization = null;
                }
            },
            cancellationToken).ConfigureAwait(false);
    }

    private static ProviderCredential? CreateLegacyCredential(string? value)
        => ProviderCredential.IsUsableSecret(value)
            ? new ProviderCredential(value!.Trim(), "legacy-constructor")
            : null;

    internal static JsonObject BuildRequestPayload(
        ModelChatRequest request,
        string providerId = "custom",
        string requestedProvider = "custom",
        bool isKimiCodingOpenAiEndpoint = false,
        bool isOllamaEndpoint = false)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateRequest(request);

        var isKimiRoute = KimiEndpointPolicy.IsKimiProvider(providerId)
                          || KimiEndpointPolicy.IsKimiProvider(requestedProvider)
                          || isKimiCodingOpenAiEndpoint;
        var isK3 = isKimiRoute && KimiEndpointPolicy.IsK3Model(request.Model);
        var hasPreservedThinking = request.Messages.Any(message =>
            string.Equals(message.Role, "assistant", StringComparison.OrdinalIgnoreCase)
            && message.ReasoningContent is not null);
        var replayKimiThinking = isKimiRoute
                                 && (KimiEndpointPolicy.RequiresPreservedThinking(request.Model)
                                     || request.Reasoning is { Enabled: true }
                                     || hasPreservedThinking);
        var messages = new JsonArray();
        foreach (var message in request.Messages)
        {
            var wireMessage = new JsonObject
            {
                ["role"] = message.Role,
                ["content"] = NormalizeMessageContentForWire(message),
            };
            if (string.Equals(message.Role, "assistant", StringComparison.OrdinalIgnoreCase)
                && (message.ReasoningContent is not null || replayKimiThinking))
            {
                wireMessage["reasoning_content"] = message.ReasoningContent ?? string.Empty;
            }
            if (message.ToolCalls.Count > 0)
            {
                var toolCalls = new JsonArray();
                foreach (var call in message.ToolCalls)
                {
                    toolCalls.Add(new JsonObject
                    {
                        ["id"] = call.Id,
                        ["type"] = "function",
                        ["function"] = new JsonObject
                        {
                            ["name"] = call.Name,
                            ["arguments"] = SerializeToolArguments(call.Arguments),
                        },
                    });
                }

                wireMessage["tool_calls"] = toolCalls;
            }

            if (!string.IsNullOrWhiteSpace(message.ToolCallId))
            {
                wireMessage["tool_call_id"] = message.ToolCallId;
            }

            if (!string.IsNullOrWhiteSpace(message.Name))
            {
                wireMessage["name"] = message.Name;
            }

            messages.Add(wireMessage);
        }

        var payload = new JsonObject
        {
            ["model"] = request.Model,
            ["messages"] = messages,
            ["stream"] = true,
            ["stream_options"] = new JsonObject { ["include_usage"] = true },
        };
        if (request.Tools.Count > 0)
        {
            var tools = ProviderToolSchemaCache.GetOrCreate(
                ModelProviderApiMode.ChatCompletions,
                isKimiRoute ? "chat-kimi-schema-v2" : "chat-function-schema-v2",
                request.ToolCatalogFingerprint,
                request.Tools,
                source =>
                {
                    var converted = new JsonArray();
                    foreach (var tool in source)
                    {
                        var wireTool = (JsonObject)tool.DeepClone();
                        if (isKimiRoute
                            && wireTool["function"] is JsonObject function
                            && function["parameters"] is JsonObject parameters)
                        {
                            function["parameters"] = KimiToolSchemaNormalizer.Normalize(parameters);
                        }

                        converted.Add(ToolSchemaWireSanitizer.SanitizeOpenAiTool(wireTool));
                    }

                    return converted;
                });

            payload["tools"] = tools;
        }

        if (request.MaxOutputTokens is { } maxOutputTokens)
        {
            payload[isKimiRoute ? "max_completion_tokens" : "max_tokens"] = maxOutputTokens;
        }

        if (!isK3 && request.Temperature is { } temperature)
        {
            payload["temperature"] = temperature;
        }

        ApplyReasoningConfiguration(
            payload,
            request,
            providerId,
            requestedProvider,
            isKimiCodingOpenAiEndpoint,
            isOllamaEndpoint);

        if (!isK3 && NormalizeServiceTier(request.ServiceTier) is { } serviceTier)
        {
            payload["service_tier"] = serviceTier;
        }
        else if (!isK3
            && request.FastMode
            && ModelFastModeConfiguration.Resolve(request.Model) == ModelFastModeTransport.OpenAiPriority)
        {
            payload["service_tier"] = "priority";
        }

        foreach (var pair in request.AdditionalParameters)
        {
            if (string.Equals(pair.Key, "prompt_cache_key", StringComparison.OrdinalIgnoreCase))
            {
                if (PromptCacheKeyNormalizer.Normalize(pair.Value) is { } promptCacheKey)
                {
                    payload["prompt_cache_key"] = promptCacheKey;
                }

                continue;
            }

            if (!ReservedAdditionalParameters.Contains(pair.Key)
                && (!isKimiRoute || !KimiControlledParameters.Contains(pair.Key))
                && (!isK3 || !K3FixedSamplingParameters.Contains(pair.Key)))
            {
                payload[pair.Key] = pair.Value?.DeepClone();
            }
        }

        return payload;
    }

    private static JsonNode? NormalizeMessageContentForWire(ModelMessage message)
    {
        if (!string.Equals(message.Role, "system", StringComparison.OrdinalIgnoreCase)
            || message.Content is not JsonValue scalar
            || !scalar.TryGetValue<string>(out var text)
            || ProviderCapabilityTransform.ResolveExplicitCachePrefix(
                text,
                message.PromptManifest,
                ModelProviderApiMode.ChatCompletions) is not int prefixLength
            || prefixLength <= 0
            || prefixLength > text.Length)
        {
            return message.Content?.DeepClone();
        }

        var marker = new JsonObject { ["type"] = "ephemeral" };
        var suffix = text[prefixLength..];
        if (string.IsNullOrWhiteSpace(suffix))
        {
            return new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = text,
                    ["cache_control"] = marker,
                },
            };
        }

        return new JsonArray
        {
            new JsonObject
            {
                ["type"] = "text",
                ["text"] = text[..prefixLength],
                ["cache_control"] = marker,
            },
            new JsonObject
            {
                ["type"] = "text",
                ["text"] = suffix,
            },
        };
    }

    private static string? NormalizeServiceTier(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "auto" or "default" or "flex" or "priority" => value.Trim().ToLowerInvariant(),
        _ => null,
    };

    private static void ApplyReasoningConfiguration(
        JsonObject payload,
        ModelChatRequest request,
        string providerId,
        string requestedProvider,
        bool isKimiCodingOpenAiEndpoint,
        bool isOllamaEndpoint)
    {
        var provider = ProviderCatalog.Normalize(providerId ?? string.Empty);
        var isKimiRoute = KimiEndpointPolicy.IsKimiProvider(provider)
                          || KimiEndpointPolicy.IsKimiProvider(requestedProvider)
                          || isKimiCodingOpenAiEndpoint;
        if (isKimiRoute)
        {
            var kimiReasoning = request.Reasoning;
            var hasPreservedThinking = request.Messages.Any(message =>
                string.Equals(message.Role, "assistant", StringComparison.OrdinalIgnoreCase)
                && message.ReasoningContent is not null);
            var requiresPreservedThinking = KimiEndpointPolicy.RequiresPreservedThinking(request.Model);
            var enableThinking = requiresPreservedThinking
                                 || hasPreservedThinking
                                 || kimiReasoning is { Enabled: true };
            if (enableThinking)
            {
                var thinking = new JsonObject
                {
                    ["type"] = "enabled",
                    ["keep"] = "all",
                };

                if (KimiEndpointPolicy.IsK3Model(request.Model)
                    && KimiEndpointPolicy.NormalizeK3Effort(kimiReasoning?.EffortWireValue) is { } kimiEffort)
                {
                    if (isKimiCodingOpenAiEndpoint
                        || KimiEndpointPolicy.IsCodingK3Model(request.Model))
                    {
                        thinking["effort"] = kimiEffort;
                    }
                    else
                    {
                        payload["reasoning_effort"] = kimiEffort;
                    }
                }

                payload["thinking"] = thinking;
            }
            else if (kimiReasoning is { Enabled: false })
            {
                payload["thinking"] = new JsonObject { ["type"] = "disabled" };
            }

            return;
        }

        if (request.Reasoning is not { } reasoning)
        {
            return;
        }

        if (provider == "qwen")
        {
            payload["enable_thinking"] = reasoning.Enabled;
            return;
        }

        if (IsQwenTemplateRoute(provider, requestedProvider, request.Model))
        {
            payload["chat_template_kwargs"] = new JsonObject
            {
                ["enable_thinking"] = reasoning.Enabled,
            };
            return;
        }

        if (provider == "openrouter")
        {
            if (IsMandatoryOpenRouterAnthropic(request.Model))
            {
                if (reasoning.Enabled && reasoning.EffortWireValue is { } verbosity)
                {
                    payload["verbosity"] = verbosity;
                }

                return;
            }

            payload["reasoning"] = IsGlm53(request.Model)
                ? BuildRequiredGlm53Reasoning(reasoning)
                : BuildUnifiedReasoning(reasoning);
            return;
        }

        if (provider == "nous")
        {
            if (IsGlm53(request.Model))
            {
                payload["reasoning"] = BuildRequiredGlm53Reasoning(reasoning);
            }
            else if (reasoning.Enabled)
            {
                payload["reasoning"] = BuildUnifiedReasoning(reasoning);
            }

            return;
        }

        if (provider == "zai" && SupportsGlmThinking(request.Model))
        {
            var isGlm53 = IsGlm53(request.Model);
            payload["thinking"] = new JsonObject
            {
                ["type"] = isGlm53 || reasoning.Enabled ? "enabled" : "disabled",
            };
            if (isGlm53)
            {
                if (NormalizeGlm53Effort(reasoning) is { } glm53Effort)
                {
                    payload["reasoning_effort"] = glm53Effort;
                }
            }
            else if (reasoning.Enabled
                     && IsGlm52(request.Model)
                     && reasoning.EffortWireValue is { } glmEffort)
            {
                payload["reasoning_effort"] = glmEffort is "xhigh" or "max" or "ultra"
                    ? "max"
                    : "high";
            }

            return;
        }

        if (provider == "deepseek" && SupportsDeepSeekThinking(request.Model))
        {
            payload["thinking"] = new JsonObject
            {
                ["type"] = reasoning.Enabled ? "enabled" : "disabled",
            };
            if (reasoning.Enabled && reasoning.EffortWireValue is { } deepSeekEffort)
            {
                if (deepSeekEffort is "xhigh" or "max" or "ultra")
                {
                    payload["reasoning_effort"] = "max";
                }
                else if (deepSeekEffort is "low" or "medium" or "high")
                {
                    payload["reasoning_effort"] = deepSeekEffort;
                }
            }

            return;
        }

        var isOllamaRoute = provider == "ollama-cloud"
                            || isOllamaEndpoint
                            || string.Equals(
                                requestedProvider?.Trim(),
                                "ollama",
                                StringComparison.OrdinalIgnoreCase);
        if (isOllamaRoute)
        {
            if (!reasoning.Enabled)
            {
                payload["reasoning_effort"] = "none";
                payload["think"] = false;
            }
            else if (reasoning.EffortWireValue is { } ollamaEffort)
            {
                payload["reasoning_effort"] = ollamaEffort is "xhigh" or "max" or "ultra"
                    ? "max"
                    : ollamaEffort;
            }
        }
    }

    internal static bool LooksLikeOllamaEndpoint(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl)
            || !Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https"))
        {
            return false;
        }

        if (uri.Port == 11434)
        {
            return true;
        }

        var host = uri.IdnHost.TrimEnd('.');
        return host.Equals("ollama.com", StringComparison.OrdinalIgnoreCase)
               || host.EndsWith(".ollama.com", StringComparison.OrdinalIgnoreCase)
               || host.Split('.', StringSplitOptions.RemoveEmptyEntries)
                   .Any(label => label.Equals("ollama", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsOpenRouterEndpoint(Uri endpoint)
    {
        var host = endpoint.IdnHost.TrimEnd('.');
        return host.Equals("openrouter.ai", StringComparison.OrdinalIgnoreCase)
               || host.EndsWith(".openrouter.ai", StringComparison.OrdinalIgnoreCase);
    }

    private static JsonObject BuildUnifiedReasoning(ReasoningConfiguration reasoning)
    {
        var payload = new JsonObject { ["enabled"] = reasoning.Enabled };
        if (reasoning.EffortWireValue is { } effort)
        {
            payload["effort"] = effort;
        }

        return payload;
    }

    private static JsonObject BuildRequiredGlm53Reasoning(ReasoningConfiguration reasoning)
    {
        var payload = new JsonObject { ["enabled"] = true };
        if (NormalizeGlm53Effort(reasoning) is { } effort)
        {
            payload["effort"] = effort;
        }

        return payload;
    }

    private static string? NormalizeGlm53Effort(ReasoningConfiguration reasoning)
    {
        if (!reasoning.Enabled)
        {
            return "low";
        }

        return reasoning.EffortWireValue switch
        {
            null => null,
            "minimal" or "low" => "low",
            "medium" or "high" => "high",
            "xhigh" or "max" or "ultra" => "max",
            _ => null,
        };
    }

    private static bool IsQwenTemplateRoute(
        string provider,
        string requestedProvider,
        string model)
    {
        if (provider != "custom" || !model.Contains("qwen", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var requested = requestedProvider?.Trim().ToLowerInvariant() ?? string.Empty;
        return requested is "vllm" or "sglang"
               || requested.Contains("vllm", StringComparison.Ordinal)
               || requested.Contains("sglang", StringComparison.Ordinal);
    }

    private static bool IsMandatoryOpenRouterAnthropic(string model)
    {
        var value = model.ToLowerInvariant();
        if (!value.Contains("claude", StringComparison.Ordinal))
        {
            return false;
        }

        string[] optional =
        [
            "claude-3", "claude-opus-4-0", "claude-opus-4.0",
            "claude-opus-4-1", "claude-opus-4.1", "claude-sonnet-4-0",
            "claude-sonnet-4.0", "claude-opus-4-2025", "claude-sonnet-4-2025",
            "claude-opus-4-5", "claude-opus-4.5", "claude-sonnet-4-5",
            "claude-sonnet-4.5", "claude-haiku-4-5", "claude-haiku-4.5",
        ];
        return !optional.Any(item => value.Contains(item, StringComparison.Ordinal));
    }

    private static bool SupportsGlmThinking(string model)
    {
        var value = model.Trim().ToLowerInvariant();
        return value.StartsWith("glm-5", StringComparison.Ordinal)
               || value.StartsWith("glm-4.5", StringComparison.Ordinal)
               || value.StartsWith("glm-4.6", StringComparison.Ordinal)
               || value.StartsWith("glm-4.7", StringComparison.Ordinal)
               || value.StartsWith("glm-4.8", StringComparison.Ordinal)
               || value.StartsWith("glm-4.9", StringComparison.Ordinal);
    }

    private static bool IsGlm52(string model)
        => model.Contains("glm-5.2", StringComparison.OrdinalIgnoreCase)
           || model.Contains("glm-5-2", StringComparison.OrdinalIgnoreCase)
           || model.Contains("glm-5p2", StringComparison.OrdinalIgnoreCase);

    private static bool IsGlm53(string model)
        => model.Contains("glm-5.3", StringComparison.OrdinalIgnoreCase)
           || model.Contains("glm-5-3", StringComparison.OrdinalIgnoreCase)
           || model.Contains("glm-5p3", StringComparison.OrdinalIgnoreCase);

    private static bool SupportsDeepSeekThinking(string model)
    {
        var value = model.Trim().ToLowerInvariant();
        return value == "deepseek-reasoner"
               || value.StartsWith("deepseek-v4", StringComparison.Ordinal)
               || value.StartsWith("deepseek-v5", StringComparison.Ordinal);
    }

    private static async IAsyncEnumerable<ModelStreamEvent> ParseSseStreamAsync(
        Stream stream,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(
            stream,
            Encoding.UTF8,
            detectEncodingFromByteOrderMarks: true,
            bufferSize: 4096,
            leaveOpen: true);
        var dataLines = new List<string>();
        var eventCharacters = 0;
        var sawCompletionEvent = false;
        var sawDone = false;
        var sawFinish = false;
        string? responseModel = null;
        string? finishReason = null;

        while (true)
        {
            var line = await ReadLineAsync(reader, cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                if (dataLines.Count == 0)
                {
                    break;
                }
            }
            else if (line.Length > 0)
            {
                if (line[0] == ':')
                {
                    continue;
                }

                if (!TryReadSseDataLine(line, out var dataLine))
                {
                    continue;
                }

                eventCharacters += dataLine.Length;
                if (eventCharacters > MaxSseEventCharacters)
                {
                    throw new ModelProviderException(
                        ModelProviderErrorKind.ProtocolError,
                        "The provider sent an oversized SSE event.");
                }

                dataLines.Add(dataLine);
                continue;
            }

            var data = string.Join('\n', dataLines);
            dataLines.Clear();
            eventCharacters = 0;
            if (data.Length == 0)
            {
                if (line is null)
                {
                    break;
                }

                continue;
            }

            if (string.Equals(data.Trim(), "[DONE]", StringComparison.Ordinal))
            {
                sawDone = true;
                break;
            }

            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(data);
            }
            catch (JsonException)
            {
                throw new ModelProviderException(
                    ModelProviderErrorKind.ProtocolError,
                    "The provider sent malformed JSON in the SSE stream.");
            }

            using (document)
            {
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    throw new ModelProviderException(
                        ModelProviderErrorKind.ProtocolError,
                        "The provider sent a non-object SSE payload.");
                }

                if (root.TryGetProperty("error", out _))
                {
                    throw new ModelProviderException(
                        ModelProviderErrorKind.StreamInterrupted,
                        "The provider reported an error inside the SSE stream.");
                }

                responseModel = ReadString(root, "model") ?? responseModel;

                if (root.TryGetProperty("usage", out var usageElement)
                    && usageElement.ValueKind == JsonValueKind.Object)
                {
                    yield return new UsageEvent(ModelUsageNormalizer.FromOpenAiChat(usageElement));
                }

                if (!root.TryGetProperty("choices", out var choices)
                    || choices.ValueKind != JsonValueKind.Array
                    || choices.GetArrayLength() == 0)
                {
                    if (line is null)
                    {
                        break;
                    }

                    continue;
                }

                var choice = choices[0];
                if (choice.ValueKind != JsonValueKind.Object)
                {
                    throw new ModelProviderException(
                        ModelProviderErrorKind.ProtocolError,
                        "The provider sent an invalid choice in the SSE stream.");
                }

                if (choice.TryGetProperty("delta", out var delta)
                    && delta.ValueKind == JsonValueKind.Object)
                {
                    var hasReasoning = false;
                    string? reasoning = null;
                    if (delta.TryGetProperty("reasoning_content", out var reasoningContent)
                        && reasoningContent.ValueKind == JsonValueKind.String)
                    {
                        hasReasoning = true;
                        reasoning = reasoningContent.GetString() ?? string.Empty;
                    }
                    else if (delta.TryGetProperty("reasoning", out var reasoningValue)
                             && reasoningValue.ValueKind == JsonValueKind.String)
                    {
                        hasReasoning = true;
                        reasoning = reasoningValue.GetString() ?? string.Empty;
                    }
                    else if (ReadReasoningDetails(delta) is { } reasoningDetails)
                    {
                        hasReasoning = true;
                        reasoning = reasoningDetails;
                    }

                    if (hasReasoning)
                    {
                        sawCompletionEvent = true;
                        yield return new ReasoningDeltaEvent(reasoning ?? string.Empty);
                    }

                    var content = ReadStreamingContent(delta);
                    if (!string.IsNullOrEmpty(content))
                    {
                        sawCompletionEvent = true;
                        yield return new TextDeltaEvent(content);
                    }

                    if (delta.TryGetProperty("tool_calls", out var toolCalls)
                        && toolCalls.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var toolCall in toolCalls.EnumerateArray())
                        {
                            if (toolCall.ValueKind != JsonValueKind.Object)
                            {
                                continue;
                            }

                            var index = toolCall.TryGetProperty("index", out var indexElement)
                                && indexElement.TryGetInt32(out var parsedIndex)
                                ? parsedIndex
                                : 0;
                            var id = ReadString(toolCall, "id");
                            string? name = null;
                            string? arguments = null;
                            if (toolCall.TryGetProperty("function", out var function)
                                && function.ValueKind == JsonValueKind.Object)
                            {
                                name = ReadString(function, "name");
                                arguments = ReadString(function, "arguments");
                            }

                            if (id is not null || name is not null || arguments is not null)
                            {
                                sawCompletionEvent = true;
                                yield return new ToolCallDeltaEvent(
                                    index,
                                    id,
                                    name,
                                    arguments);
                            }
                        }
                    }
                }

                var chunkFinishReason = ReadScalarAsString(choice, "finish_reason");
                if (!sawFinish && !string.IsNullOrWhiteSpace(chunkFinishReason))
                {
                    sawCompletionEvent = true;
                    sawFinish = true;
                    finishReason = chunkFinishReason;
                }
            }

            if (line is null)
            {
                break;
            }
        }

        if (cancellationToken.IsCancellationRequested)
        {
            yield return new FinishEvent("interrupted", responseModel);
            yield break;
        }

        if (!sawCompletionEvent)
        {
            throw new ModelProviderException(
                ModelProviderErrorKind.ProtocolError,
                "The provider returned an empty SSE stream.");
        }

        if (sawFinish)
        {
            yield return new FinishEvent(finishReason!, responseModel);
        }
        else if (sawDone)
        {
            yield return new FinishEvent("stop", responseModel);
        }
        else
        {
            throw new ModelProviderException(
                ModelProviderErrorKind.StreamInterrupted,
                "The provider SSE stream ended before a terminal event.");
        }
    }

    private static string SerializeToolArguments(JsonNode? arguments)
    {
        if (arguments is JsonValue value && value.TryGetValue<string>(out var raw))
        {
            return raw;
        }

        return arguments?.ToJsonString() ?? "{}";
    }

    private static async ValueTask<string?> ReadLineAsync(
        StreamReader reader,
        CancellationToken cancellationToken)
    {
        try
        {
            return await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (OperationCanceledException)
        {
            throw new ModelProviderException(
                ModelProviderErrorKind.Timeout,
                "The provider response stream timed out.");
        }
        catch (IOException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (IOException)
        {
            throw new ModelProviderException(
                ModelProviderErrorKind.StreamInterrupted,
                "The provider response stream was interrupted.");
        }
        catch (HttpRequestException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (HttpRequestException)
        {
            throw new ModelProviderException(
                ModelProviderErrorKind.StreamInterrupted,
                "The provider response stream was interrupted.");
        }
    }

    private static bool TryReadSseDataLine(string line, out string data)
    {
        data = string.Empty;
        if (!line.StartsWith("data", StringComparison.Ordinal)
            || (line.Length > 4 && line[4] != ':'))
        {
            return false;
        }

        if (line.Length == 4)
        {
            return true;
        }

        data = line[5..];
        if (data.StartsWith(' '))
        {
            data = data[1..];
        }

        return true;
    }

    private static ModelProviderException ClassifyTransportException(HttpRequestException exception)
    {
        if (exception.StatusCode is { } statusCode)
        {
            return CreateHttpStatusException(statusCode);
        }

        return new ModelProviderException(
            ModelProviderErrorKind.StreamInterrupted,
            "The provider connection failed.",
            innerException: exception);
    }

    private static ModelProviderException CreateHttpStatusException(
        HttpStatusCode statusCode,
        string? signal = null,
        DateTimeOffset? retryAt = null)
    {
        var numericStatus = (int)statusCode;
        var kind = numericStatus switch
        {
            >= 400 and <= 499 => ModelProviderErrorKind.ClientError,
            >= 500 and <= 599 => ModelProviderErrorKind.ServerError,
            _ => ModelProviderErrorKind.ProtocolError,
        };
        return new ModelProviderException(
            kind,
            $"The provider returned HTTP status {numericStatus}."
            + (string.IsNullOrWhiteSpace(signal) ? string.Empty : $" {signal}"),
            numericStatus,
            limit: ProviderLimitSignalParser.Parse(signal),
            retryAt: retryAt,
            isDefinitiveRejection: true);
    }

    private static string? ReadString(JsonElement owner, string propertyName)
    {
        return owner.TryGetProperty(propertyName, out var property)
            && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;
    }

    private static string? ReadStreamingContent(JsonElement delta)
    {
        if (!delta.TryGetProperty("content", out var content))
        {
            return null;
        }

        if (content.ValueKind == JsonValueKind.String)
        {
            return content.GetString();
        }

        if (content.ValueKind == JsonValueKind.Object)
        {
            return ReadTextContentPart(content);
        }

        if (content.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        StringBuilder? builder = null;
        foreach (var part in content.EnumerateArray())
        {
            var text = part.ValueKind == JsonValueKind.String
                ? part.GetString()
                : part.ValueKind == JsonValueKind.Object
                    ? ReadTextContentPart(part)
                    : null;
            if (string.IsNullOrEmpty(text))
            {
                continue;
            }

            builder ??= new StringBuilder();
            builder.Append(text);
        }

        return builder?.ToString();
    }

    private static string? ReadTextContentPart(JsonElement part)
    {
        var type = ReadString(part, "type");
        if (!string.IsNullOrWhiteSpace(type)
            && NonTextContentPartTypes.Contains(type.Trim()))
        {
            return null;
        }

        foreach (var propertyName in TextContentPropertyNames)
        {
            var text = ReadString(part, propertyName);
            if (text is not null)
            {
                return text;
            }
        }

        return null;
    }

    private static string? ReadScalarAsString(JsonElement owner, string propertyName)
    {
        if (!owner.TryGetProperty(propertyName, out var property)
            || property.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        return property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : property.GetRawText();
    }

    private static string? ReadReasoningDetails(JsonElement delta)
    {
        if (!delta.TryGetProperty("reasoning_details", out var details)
            || details.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var parts = new List<string>();
        foreach (var detail in details.EnumerateArray())
        {
            if (detail.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var text = ReadString(detail, "text") ?? ReadString(detail, "content");
            if (!string.IsNullOrEmpty(text))
            {
                parts.Add(text);
            }
        }

        return parts.Count == 0 ? null : string.Concat(parts);
    }

    private static long? ReadInt64(JsonElement owner, params string[] propertyNames)
    {
        foreach (var propertyName in propertyNames)
        {
            if (!owner.TryGetProperty(propertyName, out var property))
            {
                continue;
            }

            if (property.ValueKind == JsonValueKind.Number
                && property.TryGetInt64(out var integer))
            {
                return integer;
            }

            if (property.ValueKind == JsonValueKind.String
                && long.TryParse(
                    property.GetString(),
                    System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out integer))
            {
                return integer;
            }
        }

        return null;
    }

    private static Uri BuildChatCompletionsEndpoint(string baseUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);
        if (!Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var baseUri)
            || baseUri.Scheme is not ("http" or "https"))
        {
            throw new ArgumentException(
                "Provider base URL must be an absolute HTTP or HTTPS URL.",
                nameof(baseUrl));
        }

        var builder = new UriBuilder(baseUri);
        var path = builder.Path.TrimEnd('/');
        if (!path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            path += "/chat/completions";
        }

        builder.Path = path;
        return builder.Uri;
    }

    private static void ValidateRequest(ModelChatRequest request)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Model);
        ArgumentNullException.ThrowIfNull(request.Messages);
        if (request.Messages.Count == 0)
        {
            throw new ArgumentException("At least one message is required.", nameof(request));
        }

        foreach (var message in request.Messages)
        {
            ArgumentNullException.ThrowIfNull(message);
            ArgumentException.ThrowIfNullOrWhiteSpace(message.Role);
        }

        if (request.MaxOutputTokens is <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                "MaxOutputTokens must be positive when specified.");
        }
    }
}
