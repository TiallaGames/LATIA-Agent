
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLATIA.Agent.ContextCompiler;
using LLATIA.Agent.Credentials;
using LLATIA.Agent.Network;

namespace LLATIA.Agent.Providers;

public sealed class AnthropicProvider : IModelProvider
{
    private const int MaxSseEventCharacters = 1024 * 1024;
    private const int DefaultMaxOutputTokens = 128_000;
    private const string AnthropicVersion = "2023-06-01";
    private const string FastModeBeta = "fast-mode-2026-02-01";
    private const string KimiContextManagementBeta = "context-management-2025-06-27";
    private const string ClaudeCodeVersionFallback = "2.1.74";

    private static readonly string[] CommonBetas =
    [
        "interleaved-thinking-2025-05-14",
        "fine-grained-tool-streaming-2025-05-14",
    ];

    private static readonly string[] OAuthOnlyBetas =
    [
        "claude-code-20250219",
        "oauth-2025-04-20",
    ];

    private static readonly string[] LegacyManualThinkingClaudeSubstrings =
    [
        "claude-3",
        "claude-opus-4-0", "claude-opus-4.0", "claude-opus-4-1", "claude-opus-4.1",
        "claude-sonnet-4-0", "claude-sonnet-4.0",
        "claude-opus-4-2025", "claude-sonnet-4-2025",
        "claude-opus-4-5", "claude-opus-4.5",
        "claude-sonnet-4-5", "claude-sonnet-4.5",
        "claude-haiku-4-5", "claude-haiku-4.5",
    ];

    private static readonly string[] NoXHighClaudeSubstrings =
    [
        "claude-opus-4-6", "claude-opus-4.6",
        "claude-sonnet-4-6", "claude-sonnet-4.6",
    ];

    private static readonly IReadOnlyDictionary<string, int> OutputLimits
        = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["claude-fable"] = 128_000,
            ["claude-opus-4-8"] = 128_000,
            ["claude-opus-4-7"] = 128_000,
            ["claude-opus-4-6"] = 128_000,
            ["claude-sonnet-4-6"] = 64_000,
            ["claude-opus-4-5"] = 64_000,
            ["claude-sonnet-4-5"] = 64_000,
            ["claude-haiku-4-5"] = 64_000,
            ["claude-opus-4"] = 32_000,
            ["claude-sonnet-4"] = 64_000,
            ["claude-3-7-sonnet"] = 128_000,
            ["claude-3-5-sonnet"] = 8_192,
            ["claude-3-5-haiku"] = 8_192,
            ["claude-3-opus"] = 4_096,
            ["claude-3-sonnet"] = 4_096,
            ["claude-3-haiku"] = 4_096,
            ["minimax"] = 131_072,
            ["qwen3"] = 65_536,
        };

    private static readonly HashSet<string> ReservedAdditionalParameters = new(
        ["model", "messages", "system", "max_tokens", "stream", "tools", "thinking", "output_config", "context_management", "speed"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> ResponsesOnlyParameters = new(
        ["instructions", "input", "store", "parallel_tool_calls"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> K3FixedSamplingParameters = new(
        ["temperature", "top_p", "top_k", "n", "frequency_penalty", "presence_penalty"],
        StringComparer.OrdinalIgnoreCase);

    private readonly HttpClient _httpClient;
    private readonly Uri _messagesEndpoint;
    private readonly ProviderCredential _credential;
    private readonly bool _isKimiCodingEndpoint;

    private string ProviderDisplayName => _isKimiCodingEndpoint ? "Kimi" : "Anthropic";

    public AnthropicProvider(HttpClient httpClient, string baseUrl, string credential)
        : this(httpClient, baseUrl, CreateLegacyCredential(credential))
    {
    }

    private AnthropicProvider(
        HttpClient httpClient,
        string baseUrl,
        ProviderCredential credential)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _isKimiCodingEndpoint = KimiEndpointPolicy.IsCodingAnthropicEndpoint(baseUrl);
        _messagesEndpoint = BuildMessagesEndpoint(baseUrl);
        _credential = credential ?? throw new ArgumentNullException(nameof(credential));
    }

    public AnthropicProvider(HttpClient httpClient, ResolvedProvider resolvedProvider)
        : this(
            httpClient,
            resolvedProvider?.BaseUrl ?? throw new ArgumentNullException(nameof(resolvedProvider)),
            resolvedProvider.Credential
                ?? throw new ArgumentException(
                    "Resolved Anthropic provider has no credential.",
                    nameof(resolvedProvider)))
    {
        if (resolvedProvider.ApiMode != ModelProviderApiMode.AnthropicMessages)
        {
            throw new ArgumentException(
                "Resolved provider must use anthropic_messages mode.",
                nameof(resolvedProvider));
        }
    }

    public ModelProviderApiMode ApiMode => ModelProviderApiMode.AnthropicMessages;

    public async IAsyncEnumerable<ModelStreamEvent> StreamChatAsync(
        ModelChatRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateRequest(request);

        var fastMode = request.FastMode
                       && !IsThirdPartyEndpoint(_messagesEndpoint)
                       && ModelFastModeConfiguration.Resolve(request.Model) == ModelFastModeTransport.AnthropicSpeed;

        HttpResponseMessage? response = null;
        try
        {
            response = await SendWithOAuthRecoveryAsync(request, fastMode, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ModelProviderException(
                ModelProviderErrorKind.Timeout,
                $"{ProviderDisplayName} request timed out.");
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
                var rejection = CreateHttpStatusException(response.StatusCode, signal, retryAt);
                if (ProviderUsageLimitSignalDetector.IsMatch(signal)
                    || response.StatusCode == HttpStatusCode.Forbidden
                    && retryAt is { } resetAt
                    && resetAt > DateTimeOffset.UtcNow)
                {
                    yield return ProviderFailureEvent.From(rejection);
                    yield break;
                }

                throw rejection;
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
                    $"{ProviderDisplayName} response stream timed out.");
            }
            catch (HttpRequestException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (HttpRequestException)
            {
                throw new ModelProviderException(
                    ModelProviderErrorKind.StreamInterrupted,
                    $"{ProviderDisplayName} response stream could not be opened.");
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
                    ProviderDisplayName,
                    _isKimiCodingEndpoint,
                    cancellationToken).ConfigureAwait(false))
                {
                    yield return streamEvent;
                }
            }
        }
    }

    public override string ToString()
        => $"AnthropicProvider(Mode={ApiMode.ToWireName()}, Auth=leased, Secret=[redacted])";

    private async ValueTask<HttpResponseMessage> SendWithOAuthRecoveryAsync(
        ModelChatRequest chatRequest,
        bool fastMode,
        CancellationToken cancellationToken)
    {
        var first = await SendAsync(chatRequest, fastMode, cancellationToken).ConfigureAwait(false);
        if (first.Response.StatusCode != HttpStatusCode.Unauthorized)
        {
            return first.Response;
        }

        var refreshed = await _credential.TryRefreshAsync(
            first.CredentialFingerprint,
            cancellationToken).ConfigureAwait(false);
        if (!refreshed)
        {
            return first.Response;
        }

        first.Response.Dispose();
        return (await SendAsync(chatRequest, fastMode, cancellationToken).ConfigureAwait(false)).Response;
    }

    private async ValueTask<AuthenticatedResponse> SendAsync(
        ModelChatRequest chatRequest,
        bool fastMode,
        CancellationToken cancellationToken)
    {
        return await _credential.UseAsync(
            async (material, leaseToken) =>
            {
                var secret = new string(material.Span);
                var credentialFingerprint =
                    OpenAiCodexOAuthTokenRefresher.ComputeCredentialFingerprint(material.Span);
                var isOAuth = !IsThirdPartyEndpoint(_messagesEndpoint) && IsOAuthToken(secret);
                var authenticationMode = _isKimiCodingEndpoint
                                         || RequiresBearerAuthentication(_messagesEndpoint)
                                         || isOAuth
                    ? AuthenticationMode.Bearer
                    : AuthenticationMode.ApiKey;
                var payload = BuildRequestPayload(chatRequest, fastMode, _isKimiCodingEndpoint);
                if (isOAuth)
                {
                    ApplyOAuthCompatibility(payload);
                }

                using var request = new HttpRequestMessage(HttpMethod.Post, _messagesEndpoint)
                {
                    Content = new StringContent(
                        payload.ToJsonString(),
                        Encoding.UTF8,
                        "application/json"),
                };
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
                BrokeredHttpRequestOptions.NormalizeCallerCancellation(request);
                request.Headers.TryAddWithoutValidation("anthropic-version", AnthropicVersion);
                var betas = BuildBetaHeader(
                    _messagesEndpoint,
                    isOAuth,
                    fastMode,
                    _isKimiCodingEndpoint);
                if (betas.Length > 0)
                {
                    request.Headers.TryAddWithoutValidation("anthropic-beta", betas);
                }
                if (authenticationMode == AuthenticationMode.Bearer)
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
                }
                else
                {
                    request.Headers.TryAddWithoutValidation("x-api-key", secret);
                }
                if (isOAuth)
                {
                    request.Headers.TryAddWithoutValidation(
                        "user-agent",
                        $"claude-code/{ClaudeCodeVersionFallback} (external, cli)");
                    request.Headers.TryAddWithoutValidation("x-app", "cli");
                }
                var response = await _httpClient.SendAsync(
                        request,
                        HttpCompletionOption.ResponseHeadersRead,
                        leaseToken)
                    .ConfigureAwait(false);
                return new AuthenticatedResponse(response, credentialFingerprint);
            },
            cancellationToken).ConfigureAwait(false);
    }

    private static ProviderCredential CreateLegacyCredential(string credential)
    {
        if (!ProviderCredential.IsUsableSecret(credential))
        {
            throw new ArgumentException(
                "Anthropic Messages requires a usable credential.",
                nameof(credential));
        }
        return new ProviderCredential(credential.Trim(), "legacy-constructor");
    }

    internal static JsonObject BuildRequestPayload(
        ModelChatRequest request,
        bool enableFastMode = false,
        bool isKimiCodingEndpoint = false)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateRequest(request);

        var normalizedModel = NormalizeModelName(request.Model);
        var messages = new JsonArray();
        JsonNode? system = null;
        foreach (var message in request.Messages)
        {
            var role = message.Role.Trim().ToLowerInvariant();
            if (role == "system")
            {
                system = NormalizeSystemContent(message);
                continue;
            }

            if (role == "tool")
            {
                if (string.IsNullOrWhiteSpace(message.ToolCallId))
                {
                    throw new ArgumentException(
                        "Anthropic tool results require a tool call id.",
                        nameof(request));
                }

                var toolResult = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "tool_result",
                        ["tool_use_id"] = message.ToolCallId,
                        ["content"] = message.Content?.DeepClone() ?? JsonValue.Create(string.Empty),
                    },
                };
                AppendMessage(messages, "user", toolResult);
                continue;
            }

            var normalizedContent = NormalizeMessageContent(role, message.Content);
            if (role == "assistant" && message.ProviderStateItems.Count > 0)
            {
                var blocks = new JsonArray();
                foreach (var stateItem in message.ProviderStateItems)
                {
                    if (IsAnthropicThinkingBlock(stateItem))
                    {
                        blocks.Add(stateItem.DeepClone());
                    }
                }

                var contentBlocks = ToContentBlocks(normalizedContent);
                foreach (var block in contentBlocks)
                {
                    blocks.Add(block?.DeepClone());
                }

                if (blocks.Count > 0)
                {
                    normalizedContent = blocks;
                }
            }

            if (role == "assistant" && message.ToolCalls.Count > 0)
            {
                var blocks = ToContentBlocks(normalizedContent);
                JsonObject? relocatedCacheControl = null;
                for (var index = blocks.Count - 1; index >= 0; index--)
                {
                    if (blocks[index] is JsonObject emptyBlock
                        && ReadNodeString(emptyBlock["type"]) == "text"
                        && ReadNodeString(emptyBlock["text"]) == "(empty)")
                    {
                        relocatedCacheControl ??= emptyBlock["cache_control"] as JsonObject;
                        blocks.RemoveAt(index);
                    }
                }

                foreach (var call in message.ToolCalls)
                {
                    blocks.Add(new JsonObject
                    {
                        ["type"] = "tool_use",
                        ["id"] = call.Id,
                        ["name"] = call.Name,
                        ["input"] = NormalizeToolArguments(call.Arguments),
                    });
                }

                if (relocatedCacheControl is not null)
                {
                    ApplyCacheControlToLastCacheableBlock(blocks, relocatedCacheControl);
                }

                normalizedContent = blocks;
            }

            AppendMessage(messages, role, normalizedContent);
        }

        if (messages.Count == 0)
        {
            throw new ArgumentException(
                "Anthropic Messages requires at least one non-system message.",
                nameof(request));
        }

        var effectiveMaxTokens = request.MaxOutputTokens
            ?? ResolveDefaultMaxOutputTokens(normalizedModel);
        var payload = new JsonObject
        {
            ["model"] = normalizedModel,
            ["messages"] = messages,
            ["max_tokens"] = effectiveMaxTokens,
            ["stream"] = true,
        };
        if (system is not null)
        {
            payload["system"] = system;
        }

        var tools = ProviderToolSchemaCache.GetOrCreate(
            ModelProviderApiMode.AnthropicMessages,
            isKimiCodingEndpoint ? "anthropic-kimi-schema-v2" : "anthropic-schema-v2",
            request.ToolCatalogFingerprint,
            request.Tools,
            source =>
            {
                var converted = ConvertTools(source);
                if (isKimiCodingEndpoint)
                {
                    foreach (var tool in converted.OfType<JsonObject>())
                    {
                        if (tool["input_schema"] is JsonObject inputSchema)
                        {
                            tool["input_schema"] = KimiToolSchemaNormalizer.Normalize(inputSchema);
                        }
                    }
                }

                foreach (var tool in converted.OfType<JsonObject>())
                {
                    if (tool["input_schema"] is JsonObject inputSchema)
                    {
                        tool["input_schema"] =
                            ToolSchemaWireSanitizer.SanitizeSchema(inputSchema);
                    }
                }

                return converted;
            });

        if (tools.Count > 0)
        {
            payload["tools"] = tools;
            payload["tool_choice"] = new JsonObject { ["type"] = "auto" };
        }

        var isKimiK3 = isKimiCodingEndpoint && KimiEndpointPolicy.IsK3Model(normalizedModel);
        if (!isKimiK3 && request.Temperature is { } temperature)
        {
            payload["temperature"] = temperature;
        }

        if (enableFastMode)
        {
            payload["speed"] = "fast";
        }

        foreach (var pair in request.AdditionalParameters)
        {
            if (!ReservedAdditionalParameters.Contains(pair.Key)
                && !ResponsesOnlyParameters.Contains(pair.Key))
            {
                if (isKimiK3 && K3FixedSamplingParameters.Contains(pair.Key))
                {
                    continue;
                }

                payload[pair.Key] = pair.Value?.DeepClone();
            }
        }

        ApplyReasoningConfiguration(
            payload,
            normalizedModel,
            request.Reasoning,
            isKimiCodingEndpoint,
            request.Messages.Any(message => message.ProviderStateItems.Count > 0));
        if (isKimiK3 || ForbidsSamplingParameters(normalizedModel))
        {
            payload.Remove("temperature");
            payload.Remove("top_p");
            payload.Remove("top_k");
        }

        return payload;
    }

    private static bool IsAnthropicThinkingBlock(JsonObject item)
    {
        var type = ReadNodeString(item["type"])?.Trim().ToLowerInvariant();
        return type is "thinking" or "redacted_thinking";
    }

    internal static int ResolveDefaultMaxOutputTokens(string model)
    {
        var normalized = NormalizeModelName(model).ToLowerInvariant().Replace('.', '-');
        var match = OutputLimits
            .Where(pair => normalized.Contains(pair.Key, StringComparison.Ordinal))
            .OrderByDescending(pair => pair.Key.Length)
            .FirstOrDefault();
        return string.IsNullOrEmpty(match.Key) ? DefaultMaxOutputTokens : match.Value;
    }

    private static async IAsyncEnumerable<ModelStreamEvent> ParseSseStreamAsync(
        Stream stream,
        string providerName,
        bool isKimiCodingEndpoint,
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
        var eventName = string.Empty;
        var sawStreamEvent = false;
        var sawTerminal = false;
        string? responseModel = null;
        string? rawStopReason = null;
        long? inputTokens = null;
        long? outputTokens = null;
        long? cacheReadTokens = null;
        long? cacheWriteTokens = null;
        var thinkingBlocks = new Dictionary<int, JsonObject>();
        var kimiTextByBlock = new Dictionary<int, string>();
        var kimiThinkingByBlock = new Dictionary<int, string>();

        while (true)
        {
            var line = await ReadLineAsync(reader, providerName, cancellationToken).ConfigureAwait(false);
            if (line is null && cancellationToken.IsCancellationRequested)
            {
                break;
            }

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

                if (TryReadSseField(line, "event", out var parsedEventName))
                {
                    eventName = parsedEventName;
                    continue;
                }

                if (!TryReadSseField(line, "data", out var dataLine))
                {
                    continue;
                }

                eventCharacters += dataLine.Length;
                if (eventCharacters > MaxSseEventCharacters)
                {
                    throw new ModelProviderException(
                        ModelProviderErrorKind.ProtocolError,
                        "Anthropic sent an oversized SSE event.");
                }

                dataLines.Add(dataLine);
                continue;
            }

            var data = string.Join('\n', dataLines);
            dataLines.Clear();
            eventCharacters = 0;
            var currentEventName = eventName;
            eventName = string.Empty;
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
                sawTerminal = true;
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
                    "Anthropic sent malformed JSON in the SSE stream.");
            }

            using (document)
            {
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    throw new ModelProviderException(
                        ModelProviderErrorKind.ProtocolError,
                        "Anthropic sent a non-object SSE payload.");
                }

                var eventType = ReadString(root, "type") ?? currentEventName;
                sawStreamEvent = true;
                switch (eventType)
                {
                    case "error":
                        throw new ModelProviderException(
                            ModelProviderErrorKind.StreamInterrupted,
                            "Anthropic reported an error inside the SSE stream.");

                    case "message_start":
                        if (root.TryGetProperty("message", out var message)
                            && message.ValueKind == JsonValueKind.Object)
                        {
                            responseModel = ReadString(message, "model") ?? responseModel;
                            if (message.TryGetProperty("usage", out var startUsage)
                                && startUsage.ValueKind == JsonValueKind.Object)
                            {
                                inputTokens = ModelUsageNormalizer.ReadInt64(
                                    startUsage,
                                    "input_tokens") ?? inputTokens;
                                outputTokens = ModelUsageNormalizer.ReadInt64(
                                    startUsage,
                                    "output_tokens") ?? outputTokens;
                                cacheReadTokens = ModelUsageNormalizer.ReadInt64(
                                    startUsage,
                                    "cache_read_input_tokens") ?? cacheReadTokens;
                                cacheWriteTokens = ModelUsageNormalizer.ReadInt64(
                                    startUsage,
                                    "cache_creation_input_tokens") ?? cacheWriteTokens;
                            }
                        }

                        break;

                    case "content_block_start":
                        if (root.TryGetProperty("content_block", out var contentBlock)
                            && contentBlock.ValueKind == JsonValueKind.Object)
                        {
                            var index = root.TryGetProperty("index", out var startIndex)
                                && startIndex.TryGetInt32(out var parsedStartIndex)
                                ? parsedStartIndex
                                : 0;
                            var blockType = ReadString(contentBlock, "type");
                            if (blockType is "thinking" or "redacted_thinking"
                                && JsonNode.Parse(contentBlock.GetRawText()) is JsonObject thinkingBlock)
                            {
                                thinkingBlocks[index] = thinkingBlock;
                                if (isKimiCodingEndpoint
                                    && blockType == "thinking"
                                    && ReadString(contentBlock, "thinking") is { Length: > 0 } initialThinking)
                                {
                                    kimiThinkingByBlock[index] = initialThinking;
                                    yield return new ReasoningDeltaEvent(initialThinking);
                                }
                            }

                            if (isKimiCodingEndpoint
                                && blockType == "text"
                                && ReadString(contentBlock, "text") is { Length: > 0 } initialText)
                            {
                                kimiTextByBlock[index] = initialText;
                                yield return new TextDeltaEvent(initialText);
                            }

                            if (blockType == "tool_use")
                            {
                                JsonNode? initialArguments = null;
                                if (contentBlock.TryGetProperty("input", out var input)
                                    && input.ValueKind == JsonValueKind.Object
                                    && input.EnumerateObject().Any())
                                {
                                    initialArguments = JsonNode.Parse(input.GetRawText());
                                }

                                yield return new ToolCallDeltaEvent(
                                    index,
                                    ReadString(contentBlock, "id"),
                                    ReadString(contentBlock, "name"),
                                    InitialArguments: initialArguments);
                            }
                        }

                        break;

                    case "content_block_delta":
                        if (root.TryGetProperty("delta", out var delta)
                            && delta.ValueKind == JsonValueKind.Object)
                        {
                            var deltaType = ReadString(delta, "type");
                            var index = root.TryGetProperty("index", out var deltaIndex)
                                && deltaIndex.TryGetInt32(out var parsedDeltaIndex)
                                ? parsedDeltaIndex
                                : 0;
                            if (deltaType == "text_delta")
                            {
                                var text = ReadString(delta, "text");
                                if (isKimiCodingEndpoint && !string.IsNullOrEmpty(text))
                                {
                                    text = NormalizeKimiCumulativeDelta(
                                        kimiTextByBlock,
                                        index,
                                        text);
                                }

                                if (!string.IsNullOrEmpty(text))
                                {
                                    yield return new TextDeltaEvent(text);
                                }
                            }
                            else if (deltaType == "thinking_delta")
                            {
                                var thinking = ReadString(delta, "thinking") ?? string.Empty;
                                if (isKimiCodingEndpoint && thinking.Length > 0)
                                {
                                    thinking = NormalizeKimiCumulativeDelta(
                                        kimiThinkingByBlock,
                                        index,
                                        thinking);
                                }

                                if (thinkingBlocks.TryGetValue(index, out var thinkingBlock))
                                {
                                    thinkingBlock["thinking"] =
                                        (ReadNodeString(thinkingBlock["thinking"]) ?? string.Empty)
                                        + thinking;
                                }

                                yield return new ReasoningDeltaEvent(thinking);
                            }
                            else if (deltaType == "signature_delta")
                            {
                                var signature = ReadString(delta, "signature") ?? string.Empty;
                                if (thinkingBlocks.TryGetValue(index, out var thinkingBlock))
                                {
                                    thinkingBlock["signature"] =
                                        (ReadNodeString(thinkingBlock["signature"]) ?? string.Empty)
                                        + signature;
                                }

                                if (signature.Length > 0)
                                {
                                    yield return new ProviderProgressEvent("anthropic.signature");
                                }
                            }
                            else if (deltaType == "citations_delta"
                                     && delta.TryGetProperty("citation", out var citation)
                                     && citation.ValueKind == JsonValueKind.Object
                                     && citation.EnumerateObject().Any())
                            {
                                yield return new ProviderProgressEvent("anthropic.citation");
                            }
                            else if (deltaType == "input_json_delta")
                            {
                                var partialJson = ReadString(delta, "partial_json");
                                if (partialJson is not null)
                                {
                                    yield return new ToolCallDeltaEvent(
                                        index,
                                        ArgumentsDelta: partialJson);
                                }
                            }
                        }

                        break;

                    case "content_block_stop":
                    {
                        var index = root.TryGetProperty("index", out var stopIndex)
                            && stopIndex.TryGetInt32(out var parsedStopIndex)
                            ? parsedStopIndex
                            : 0;
                        kimiTextByBlock.Remove(index);
                        kimiThinkingByBlock.Remove(index);
                        if (thinkingBlocks.Remove(index, out var thinkingBlock))
                        {
                            yield return new ProviderStateItemEvent(index, thinkingBlock);
                        }

                        break;
                    }

                    case "message_delta":
                        if (root.TryGetProperty("delta", out var messageDelta)
                            && messageDelta.ValueKind == JsonValueKind.Object)
                        {
                            rawStopReason = ReadString(messageDelta, "stop_reason") ?? rawStopReason;
                        }

                        if (root.TryGetProperty("usage", out var endUsage)
                            && endUsage.ValueKind == JsonValueKind.Object)
                        {
                            inputTokens = ModelUsageNormalizer.ReadInt64(
                                endUsage,
                                "input_tokens") ?? inputTokens;
                            outputTokens = ModelUsageNormalizer.ReadInt64(
                                endUsage,
                                "output_tokens") ?? outputTokens;
                            cacheReadTokens = ModelUsageNormalizer.ReadInt64(
                                endUsage,
                                "cache_read_input_tokens") ?? cacheReadTokens;
                            cacheWriteTokens = ModelUsageNormalizer.ReadInt64(
                                endUsage,
                                "cache_creation_input_tokens") ?? cacheWriteTokens;
                        }

                        break;

                    case "message_stop":
                        sawTerminal = true;
                        break;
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

        if (!sawStreamEvent)
        {
            throw new ModelProviderException(
                ModelProviderErrorKind.ProtocolError,
                $"{providerName} returned an empty SSE stream.");
        }

        if (!sawTerminal && string.IsNullOrWhiteSpace(rawStopReason))
        {
            throw new ModelProviderException(
                ModelProviderErrorKind.StreamInterrupted,
                $"{providerName} SSE stream ended before a terminal event.");
        }

        if (inputTokens is not null
            || outputTokens is not null
            || cacheReadTokens is not null
            || cacheWriteTokens is not null)
        {
            yield return new UsageEvent(ModelUsage.FromExclusiveInput(
                inputTokens,
                outputTokens,
                cacheReadTokens,
                cacheWriteTokens));
        }

        yield return new FinishEvent(MapFinishReason(rawStopReason), responseModel);
    }

    private static void ApplyReasoningConfiguration(
        JsonObject payload,
        string model,
        ReasoningConfiguration? reasoning,
        bool isKimiCodingEndpoint = false,
        bool hasPreservedThinking = false)
    {
        if (isKimiCodingEndpoint)
        {
            var enableThinking = KimiEndpointPolicy.RequiresPreservedThinking(model)
                                 || hasPreservedThinking
                                 || reasoning is { Enabled: true };
            if (!enableThinking)
            {
                return;
            }

            payload["thinking"] = new JsonObject { ["type"] = "enabled" };
            payload["context_management"] = new JsonObject
            {
                ["edits"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "clear_thinking_20251015",
                        ["keep"] = "all",
                    },
                },
            };
            if (KimiEndpointPolicy.IsK3Model(model)
                && KimiEndpointPolicy.NormalizeK3Effort(reasoning?.EffortWireValue) is { } kimiEffort)
            {
                payload["output_config"] = new JsonObject { ["effort"] = kimiEffort };
            }

            return;
        }

        if (reasoning is null
            || !reasoning.Enabled
            || model.Contains("haiku", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var effort = reasoning.EffortWireValue ?? "medium";
        if (SupportsAdaptiveThinking(model))
        {
            payload["thinking"] = new JsonObject
            {
                ["type"] = "adaptive",
                ["display"] = "summarized",
            };
            var adaptiveEffort = effort switch
            {
                "ultra" or "max" => "max",
                "xhigh" => SupportsXHighEffort(model) ? "xhigh" : "max",
                "high" => "high",
                "low" or "minimal" => "low",
                _ => "medium",
            };
            payload["output_config"] = new JsonObject { ["effort"] = adaptiveEffort };
            return;
        }

        var budget = effort switch
        {
            "xhigh" => 32_000,
            "high" => 16_000,
            "medium" => 8_000,
            "low" => 4_000,
            _ => 8_000,
        };
        payload["thinking"] = new JsonObject
        {
            ["type"] = "enabled",
            ["budget_tokens"] = budget,
        };
        payload["temperature"] = 1;
        var maxTokens = payload["max_tokens"]?.GetValue<int>() ?? DefaultMaxOutputTokens;
        payload["max_tokens"] = Math.Max(maxTokens, budget + 4_096);
    }

    private static void ApplyOAuthCompatibility(JsonObject payload)
    {
        var identityBlock = new JsonObject
        {
            ["type"] = "text",
            ["text"] = "You are Claude Code, Anthropic's official CLI for Claude.",
        };
        var systemBlocks = new JsonArray { identityBlock };
        if (payload["system"] is JsonArray existingBlocks)
        {
            foreach (var block in existingBlocks)
            {
                systemBlocks.Add(block?.DeepClone());
            }
        }
        else if (ReadNodeString(payload["system"]) is { Length: > 0 } systemText)
        {
            systemBlocks.Add(new JsonObject
            {
                ["type"] = "text",
                ["text"] = systemText,
            });
        }

        payload["system"] = systemBlocks;
        if (payload["tools"] is JsonArray tools)
        {
            foreach (var tool in tools.OfType<JsonObject>())
            {
                if (ReadNodeString(tool["name"]) is { } name)
                {
                    tool["name"] = ToOAuthToolName(name);
                }
            }
        }

        if (payload["messages"] is not JsonArray messages)
        {
            return;
        }

        foreach (var message in messages.OfType<JsonObject>())
        {
            if (message["content"] is not JsonArray content)
            {
                continue;
            }

            foreach (var block in content.OfType<JsonObject>())
            {
                if (ReadNodeString(block["type"]) == "tool_use"
                    && ReadNodeString(block["name"]) is { } name)
                {
                    block["name"] = ToOAuthToolName(name);
                }
            }
        }
    }

    private static string ToOAuthToolName(string name)
    {
        if (name.StartsWith("mcp__", StringComparison.Ordinal))
        {
            return name;
        }

        return name.StartsWith("mcp_", StringComparison.Ordinal)
            ? "mcp__" + name["mcp_".Length..]
            : "mcp__" + name;
    }

    private static JsonArray ConvertTools(IReadOnlyList<JsonObject> tools)
    {
        var converted = new JsonArray();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in tools)
        {
            JsonObject? function = null;
            if (tool.TryGetPropertyValue("function", out var functionNode))
            {
                function = functionNode as JsonObject;
            }

            if (function is null)
            {
                if (tool["name"] is not null)
                {
                    converted.Add(tool.DeepClone());
                }

                continue;
            }

            var name = ReadNodeString(function["name"]);
            if (string.IsNullOrWhiteSpace(name) || !seen.Add(name))
            {
                continue;
            }

            converted.Add(new JsonObject
            {
                ["name"] = name,
                ["description"] = ReadNodeString(function["description"]) ?? string.Empty,
                ["input_schema"] = function["parameters"]?.DeepClone()
                    ?? new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject(),
                    },
            });
        }

        return converted;
    }

    private static void AppendMessage(JsonArray messages, string role, JsonNode content)
    {
        if (role is not ("user" or "assistant"))
        {
            throw new ArgumentException(
                $"Role '{role}' cannot be represented by the P1 Anthropic Messages adapter.");
        }

        if (messages.Count > 0
            && messages[^1] is JsonObject previous
            && ReadNodeString(previous["role"]) == role)
        {
            previous["content"] = MergeMessageContent(previous["content"], content);
            return;
        }

        messages.Add(new JsonObject
        {
            ["role"] = role,
            ["content"] = content,
        });
    }

    private static JsonNode MergeMessageContent(JsonNode? left, JsonNode right)
    {
        if (ReadNodeString(left) is { } leftText
            && ReadNodeString(right) is { } rightText)
        {
            return JsonValue.Create(leftText + "\n" + rightText)!;
        }

        var blocks = ToContentBlocks(left);
        foreach (var block in ToContentBlocks(right))
        {
            blocks.Add(block?.DeepClone());
        }

        return blocks;
    }

    private static JsonArray ToContentBlocks(JsonNode? content)
    {
        var blocks = new JsonArray();
        if (ReadNodeString(content) is { } text)
        {
            blocks.Add(new JsonObject { ["type"] = "text", ["text"] = text });
        }
        else if (content is JsonArray array)
        {
            foreach (var item in array)
            {
                blocks.Add(item?.DeepClone());
            }
        }
        else if (content is not null)
        {
            blocks.Add(content.DeepClone());
        }

        return blocks;
    }

    private static JsonNode NormalizeMessageContent(string role, JsonNode? content)
    {
        if (content is null
            || ReadNodeString(content) is { } text && string.IsNullOrWhiteSpace(text)
            || content is JsonArray { Count: 0 })
        {
            return JsonValue.Create(role == "assistant" ? "(empty)" : "(empty message)")!;
        }

        if (content is not JsonArray parts)
        {
            return content.DeepClone();
        }

        var normalized = new JsonArray();
        JsonObject? relocatedCacheControl = null;
        var droppedBlankText = false;
        foreach (var part in parts)
        {
            if (part is not JsonObject item)
            {
                var scalarText = ReadNodeString(part);
                if (!string.IsNullOrWhiteSpace(scalarText))
                {
                    normalized.Add(new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = scalarText,
                    });
                }
                else
                {
                    droppedBlankText = true;
                }

                continue;
            }

            var type = ReadNodeString(item["type"])?.Trim().ToLowerInvariant();
            if (role == "user" && type is "image_url" or "input_image")
            {
                var imageUrl = item["image_url"] switch
                {
                    JsonObject image => ReadNodeString(image["url"]),
                    JsonValue image when image.TryGetValue<string>(out var url) => url,
                    _ => null,
                };
                if (TryConvertImageSource(imageUrl, out var source))
                {
                    normalized.Add(new JsonObject
                    {
                        ["type"] = "image",
                        ["source"] = source,
                    });
                }

                continue;
            }

            if (type is "input_text" or "output_text")
            {
                var itemText = ReadNodeString(item["text"]);
                if (string.IsNullOrWhiteSpace(itemText))
                {
                    droppedBlankText = true;
                    relocatedCacheControl ??= item["cache_control"] as JsonObject;
                    continue;
                }

                var textBlock = new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = itemText,
                };
                if (item["cache_control"] is JsonObject cacheControl)
                {
                    textBlock["cache_control"] = cacheControl.DeepClone();
                }

                normalized.Add(textBlock);
                continue;
            }

            if (type == "text")
            {
                var itemText = ReadNodeString(item["text"]);
                if (string.IsNullOrWhiteSpace(itemText))
                {
                    droppedBlankText = true;
                    relocatedCacheControl ??= item["cache_control"] as JsonObject;
                    continue;
                }
            }

            normalized.Add(item.DeepClone());
        }

        var hasCacheableBlock = normalized
            .OfType<JsonObject>()
            .Any(block => ReadNodeString(block["type"]) is "text" or "tool_use");
        if (normalized.Count == 0 || droppedBlankText && !hasCacheableBlock)
        {
            normalized.Add(new JsonObject
            {
                ["type"] = "text",
                ["text"] = role == "assistant" ? "(empty)" : "(empty message)",
            });
        }

        if (relocatedCacheControl is not null)
        {
            ApplyCacheControlToLastCacheableBlock(normalized, relocatedCacheControl);
        }

        return normalized;
    }

    private static void ApplyCacheControlToLastCacheableBlock(
        JsonArray blocks,
        JsonObject cacheControl)
    {
        for (var index = blocks.Count - 1; index >= 0; index--)
        {
            if (blocks[index] is not JsonObject block
                || ReadNodeString(block["type"]) is not ("text" or "tool_use"))
            {
                continue;
            }

            block["cache_control"] ??= cacheControl.DeepClone();
            return;
        }
    }

    private static bool TryConvertImageSource(string? imageUrl, out JsonObject source)
    {
        source = new JsonObject();
        if (string.IsNullOrWhiteSpace(imageUrl))
        {
            return false;
        }

        if (imageUrl.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
        {
            var marker = imageUrl.IndexOf(";base64,", StringComparison.OrdinalIgnoreCase);
            if (marker <= 5)
            {
                return false;
            }

            source["type"] = "base64";
            source["media_type"] = imageUrl[5..marker].ToLowerInvariant();
            source["data"] = imageUrl[(marker + 8)..];
            return true;
        }

        if (Uri.TryCreate(imageUrl, UriKind.Absolute, out var uri)
            && uri.Scheme is "http" or "https")
        {
            source["type"] = "url";
            source["url"] = imageUrl;
            return true;
        }

        return false;
    }

    private static JsonNode NormalizeToolArguments(JsonNode? arguments)
    {
        if (arguments is null)
        {
            return new JsonObject();
        }

        if (arguments is JsonValue value && value.TryGetValue<string>(out var raw))
        {
            try
            {
                return JsonNode.Parse(raw) ?? new JsonObject();
            }
            catch (JsonException)
            {
                return new JsonObject { ["_raw"] = raw };
            }
        }

        return arguments.DeepClone();
    }

    private static JsonNode? NormalizeSystemContent(ModelMessage message)
    {
        var content = message.Content;
        if (content is null)
        {
            return null;
        }

        if (content is JsonValue scalar
            && scalar.TryGetValue<string>(out var scalarText)
            && (message.PromptManifest is null
                    ? message.CacheablePrefixLength
                    : ProviderCapabilityTransform.ResolveExplicitCachePrefix(
                        scalarText,
                        message.PromptManifest,
                        ModelProviderApiMode.AnthropicMessages)) is int prefixLength
            && prefixLength > 0
            && prefixLength <= scalarText.Length)
        {
            var suffix = scalarText[prefixLength..];
            if (string.IsNullOrWhiteSpace(suffix))
            {
                return new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = scalarText,
                        ["cache_control"] = new JsonObject { ["type"] = "ephemeral" },
                    },
                };
            }

            var blocks = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = scalarText[..prefixLength],
                    ["cache_control"] = new JsonObject { ["type"] = "ephemeral" },
                },
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = suffix,
                },
            };

            return blocks;
        }

        if (content is JsonArray array)
        {
            var hasCacheControl = array.Any(item =>
                item is JsonObject block && block["cache_control"] is not null);
            if (hasCacheControl)
            {
                return array.DeepClone();
            }

            var text = string.Join(
                '\n',
                array
                    .OfType<JsonObject>()
                    .Where(block => ReadNodeString(block["type"]) == "text")
                    .Select(block => ReadNodeString(block["text"]) ?? string.Empty));
            return JsonValue.Create(text);
        }

        return content.DeepClone();
    }

    private static string NormalizeModelName(string model)
    {
        var normalized = model.Trim();
        if (normalized.StartsWith("anthropic/", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized["anthropic/".Length..];
        }

        if (normalized.StartsWith("claude-", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized.Replace('.', '-');
        }

        return normalized;
    }

    private static bool SupportsAdaptiveThinking(string model)
    {
        if (IsKimiFamilyModel(model))
        {
            return true;
        }

        if (!model.Contains("claude", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return !LegacyManualThinkingClaudeSubstrings.Any(value =>
            model.Contains(value, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsKimiFamilyModel(string model)
    {
        var normalized = model.Trim().ToLowerInvariant();
        var slash = normalized.LastIndexOf('/');
        if (slash >= 0 && slash + 1 < normalized.Length)
        {
            normalized = normalized[(slash + 1)..];
        }

        return normalized.Equals("k3", StringComparison.Ordinal)
               || normalized.StartsWith("kimi-", StringComparison.Ordinal)
               || normalized.StartsWith("kimi_", StringComparison.Ordinal)
               || normalized.StartsWith("moonshot-", StringComparison.Ordinal)
               || normalized.StartsWith("moonshot_", StringComparison.Ordinal)
               || normalized.StartsWith("k1.", StringComparison.Ordinal)
               || normalized.StartsWith("k1-", StringComparison.Ordinal)
               || normalized.StartsWith("k2.", StringComparison.Ordinal)
               || normalized.StartsWith("k2-", StringComparison.Ordinal)
               || normalized.StartsWith("k25", StringComparison.Ordinal)
               || normalized.StartsWith("k2.5", StringComparison.Ordinal);
    }

    private static bool SupportsXHighEffort(string model)
    {
        return SupportsAdaptiveThinking(model)
            && !NoXHighClaudeSubstrings.Any(value =>
                model.Contains(value, StringComparison.OrdinalIgnoreCase));
    }

    private static bool ForbidsSamplingParameters(string model)
    {
        if (!model.Contains("claude", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (NoXHighClaudeSubstrings.Any(value =>
            model.Contains(value, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        return !LegacyManualThinkingClaudeSubstrings.Any(value =>
            model.Contains(value, StringComparison.OrdinalIgnoreCase));
    }

    private static string MapFinishReason(string? rawReason)
    {
        return rawReason switch
        {
            "end_turn" => "stop",
            "tool_use" => "tool_calls",
            "max_tokens" or "model_context_window_exceeded" => "length",
            "stop_sequence" => "stop",
            "refusal" => "content_filter",
            _ => "stop",
        };
    }

    private static string BuildBetaHeader(
        Uri endpoint,
        bool isOAuth,
        bool fastMode,
        bool isKimiCodingEndpoint)
    {
        var betas = new List<string>(CommonBetas);
        if (IsMiniMaxEndpoint(endpoint))
        {
            betas.Remove("fine-grained-tool-streaming-2025-05-14");
        }

        if (IsAzureEndpoint(endpoint))
        {
            betas.Add("context-1m-2025-08-07");
        }

        if (isOAuth)
        {
            betas.AddRange(OAuthOnlyBetas);
        }

        if (isKimiCodingEndpoint)
        {
            betas.Add(KimiContextManagementBeta);
        }

        if (fastMode)
        {
            betas.Add(FastModeBeta);
        }

        return string.Join(',', betas);
    }

    private static bool IsOAuthToken(string credential)
    {
        if (credential.StartsWith("sk-ant-api", StringComparison.Ordinal))
        {
            return false;
        }

        return credential.StartsWith("sk-ant-", StringComparison.Ordinal)
            || credential.StartsWith("eyJ", StringComparison.Ordinal)
            || credential.StartsWith("cc-", StringComparison.Ordinal);
    }

    private static bool IsThirdPartyEndpoint(Uri endpoint)
    {
        return !endpoint.Host.Equals("api.anthropic.com", StringComparison.OrdinalIgnoreCase)
            && !endpoint.Host.EndsWith(".anthropic.com", StringComparison.OrdinalIgnoreCase);
    }

    private static bool RequiresBearerAuthentication(Uri endpoint)
    {
        return IsMiniMaxEndpoint(endpoint) || IsAzureEndpoint(endpoint);
    }

    private static bool IsMiniMaxEndpoint(Uri endpoint)
    {
        return (endpoint.Host.Equals("api.minimax.io", StringComparison.OrdinalIgnoreCase)
                || endpoint.Host.Equals("api.minimaxi.com", StringComparison.OrdinalIgnoreCase))
            && endpoint.AbsolutePath.Contains("/anthropic", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAzureEndpoint(Uri endpoint)
    {
        return endpoint.Host.EndsWith(".azure.com", StringComparison.OrdinalIgnoreCase)
            || endpoint.Host.Contains(".azure.", StringComparison.OrdinalIgnoreCase);
    }

    private static Uri BuildMessagesEndpoint(string baseUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);
        if (!Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var baseUri)
            || baseUri.Scheme is not ("http" or "https"))
        {
            throw new ArgumentException(
                "Anthropic base URL must be an absolute HTTP or HTTPS URL.",
                nameof(baseUrl));
        }

        var builder = new UriBuilder(baseUri);
        var path = builder.Path.TrimEnd('/');
        if (!path.EndsWith("/messages", StringComparison.OrdinalIgnoreCase))
        {
            path += path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
                ? "/messages"
                : "/v1/messages";
        }

        builder.Path = path;
        return builder.Uri;
    }

    private static async ValueTask<string?> ReadLineAsync(
        StreamReader reader,
        string providerName,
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
                $"{providerName} response stream timed out.");
        }
        catch (IOException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (IOException)
        {
            throw new ModelProviderException(
                ModelProviderErrorKind.StreamInterrupted,
                $"{providerName} response stream was interrupted.");
        }
        catch (HttpRequestException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (HttpRequestException)
        {
            throw new ModelProviderException(
                ModelProviderErrorKind.StreamInterrupted,
                $"{providerName} response stream was interrupted.");
        }
    }

    private static bool TryReadSseField(string line, string field, out string value)
    {
        value = string.Empty;
        if (!line.StartsWith(field, StringComparison.Ordinal)
            || (line.Length > field.Length && line[field.Length] != ':'))
        {
            return false;
        }

        if (line.Length == field.Length)
        {
            return true;
        }

        value = line[(field.Length + 1)..];
        if (value.StartsWith(' '))
        {
            value = value[1..];
        }

        return true;
    }

    private static string NormalizeKimiCumulativeDelta(
        IDictionary<int, string> textByBlock,
        int blockIndex,
        string update)
    {
        if (!textByBlock.TryGetValue(blockIndex, out var previous))
        {
            textByBlock[blockIndex] = update;
            return update;
        }

        if (update.Length > previous.Length
            && update.StartsWith(previous, StringComparison.Ordinal))
        {
            textByBlock[blockIndex] = update;
            return update[previous.Length..];
        }

        if (string.Equals(update, previous, StringComparison.Ordinal))
        {
            return string.Empty;
        }

        textByBlock[blockIndex] = previous + update;
        return update;
    }

    private ModelProviderException ClassifyTransportException(HttpRequestException exception)
    {
        return exception.StatusCode is { } statusCode
            ? CreateHttpStatusException(statusCode)
            : new ModelProviderException(
                ModelProviderErrorKind.StreamInterrupted,
                $"{ProviderDisplayName} connection failed.",
                innerException: exception);
    }

    private ModelProviderException CreateHttpStatusException(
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
            $"{ProviderDisplayName} returned HTTP status {numericStatus}."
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

    private static long? ReadInt64(JsonElement owner, string propertyName)
    {
        if (!owner.TryGetProperty(propertyName, out var property))
        {
            return null;
        }

        if (property.ValueKind == JsonValueKind.Number
            && property.TryGetInt64(out var integer))
        {
            return integer;
        }

        return property.ValueKind == JsonValueKind.String
            && long.TryParse(
                property.GetString(),
                System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture,
                out integer)
                    ? integer
                    : null;
    }

    private static string? ReadNodeString(JsonNode? node)
    {
        return node is JsonValue value && value.TryGetValue<string>(out var text)
            ? text
            : null;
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

    private enum AuthenticationMode
    {
        ApiKey,
        Bearer,
    }

    private sealed record AuthenticatedResponse(
        HttpResponseMessage Response,
        string CredentialFingerprint);
}
