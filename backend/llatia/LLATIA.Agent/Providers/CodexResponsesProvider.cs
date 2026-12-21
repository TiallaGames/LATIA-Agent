
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLATIA.Agent.Credentials;
using LLATIA.Agent.Network;

namespace LLATIA.Agent.Providers;

public sealed class CodexResponsesProvider :
    IModelProvider,
    INativeResponsesCompactionProvider
{
    private const int MaxResponsesCallIdLength = 64;
    private const int MaxResponsesFunctionNameLength = 64;
    private const int MaxSseEventCharacters = 1024 * 1024;
    private const int MaxErrorDetailCharacters = 600;
    private const int RetainedNativeCompactionUserTokens = 64_000;
    private const int RetainedNativeCompactionSummaryTokens = 32_000;
    private const string ProviderStateIssuerProperty = "_issuer_kind";
    private static readonly HashSet<string> ReservedAdditionalParameters = new(
        [
            "model", "instructions", "input", "tools", "tool_choice",
            "parallel_tool_calls", "stream", "store", "max_output_tokens",
            "reasoning", "include", "service_tier", "context_management",
        ],
        StringComparer.OrdinalIgnoreCase);

    private readonly HttpClient _httpClient;
    private readonly Uri _responsesEndpoint;
    private readonly ProviderCredential? _credential;
    private readonly bool _isCodexBackend;
    private readonly bool _isDirectOpenAiApi;
    private readonly bool _supportsEncryptedReasoning;
    private readonly string _providerStateIssuer;

    private sealed record ResponsesInputItem(JsonObject Value, ModelMessage Source);

    private sealed record ResponsesInputProjection(
        string Instructions,
        JsonArray Input,
        bool HasCompactionCheckpoint);

    private sealed class ResponsesOutputIndexTracker
    {
        private readonly Dictionary<string, int> _indexesByItemId =
            new(StringComparer.Ordinal);
        private readonly Dictionary<int, int> _indexesByWireIndex = [];
        private int _nextIndex;

        public int ResolveEvent(JsonElement owner)
        {
            var itemId = ReadString(owner, "item_id");
            if (owner.TryGetProperty("item", out var item)
                && item.ValueKind == JsonValueKind.Object)
            {
                itemId ??= ReadString(item, "id") ?? ReadString(item, "call_id");
            }

            return Resolve(itemId, ReadInt32(owner, "output_index"));
        }

        public int ResolveTerminalItem(JsonElement item, int wireIndex)
            => Resolve(
                ReadString(item, "id") ?? ReadString(item, "call_id"),
                wireIndex);

        private int Resolve(string? itemId, int? wireIndex)
        {
            if (!string.IsNullOrWhiteSpace(itemId)
                && _indexesByItemId.TryGetValue(itemId, out var existingById))
            {
                if (wireIndex is { } observedWireIndex)
                {
                    _indexesByWireIndex.TryAdd(observedWireIndex, existingById);
                }

                return existingById;
            }

            if (wireIndex is { } knownWireIndex
                && _indexesByWireIndex.TryGetValue(knownWireIndex, out var existingByWire))
            {
                if (!string.IsNullOrWhiteSpace(itemId))
                {
                    _indexesByItemId.TryAdd(itemId, existingByWire);
                }

                return existingByWire;
            }

            if (string.IsNullOrWhiteSpace(itemId) && wireIndex is null)
            {
                return 0;
            }

            var resolved = _nextIndex++;
            if (!string.IsNullOrWhiteSpace(itemId))
            {
                _indexesByItemId.TryAdd(itemId, resolved);
            }

            if (wireIndex is { } newWireIndex)
            {
                _indexesByWireIndex.TryAdd(newWireIndex, resolved);
            }

            return resolved;
        }
    }

    public CodexResponsesProvider(
        HttpClient httpClient,
        string baseUrl,
        string? bearerToken = null)
        : this(httpClient, baseUrl, CreateLegacyCredential(bearerToken))
    {
    }

    private CodexResponsesProvider(
        HttpClient httpClient,
        string baseUrl,
        ProviderCredential? credential)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _responsesEndpoint = BuildResponsesEndpoint(baseUrl);
        _credential = credential;
        var route = ResponsesRouteClassifier.Classify(_responsesEndpoint);
        _isCodexBackend = route.IsCodexBackend;
        _isDirectOpenAiApi = route.IsDirectOpenAiApi;
        _supportsEncryptedReasoning = _isCodexBackend || _isDirectOpenAiApi;
        _providerStateIssuer = ClassifyProviderStateIssuer(
            _responsesEndpoint,
            _isCodexBackend,
            _isDirectOpenAiApi);
    }

    public CodexResponsesProvider(HttpClient httpClient, ResolvedProvider resolvedProvider)
        : this(
            httpClient,
            resolvedProvider?.BaseUrl ?? throw new ArgumentNullException(nameof(resolvedProvider)),
            resolvedProvider.Credential)
    {
        if (resolvedProvider.ApiMode != ModelProviderApiMode.CodexResponses)
        {
            throw new ArgumentException(
                "Resolved provider must use codex_responses mode.",
                nameof(resolvedProvider));
        }
    }

    public ModelProviderApiMode ApiMode => ModelProviderApiMode.CodexResponses;

    NativeResponsesCompactionRouteCapability?
        INativeResponsesCompactionProvider.NativeResponsesCompactionCapability
        => _isCodexBackend || _isDirectOpenAiApi
            ? new NativeResponsesCompactionRouteCapability(_providerStateIssuer)
            : null;

    public async IAsyncEnumerable<ModelStreamEvent> StreamChatAsync(
        ModelChatRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateRequest(request);

        var payloadNode = BuildRequestPayload(
            request,
            _isCodexBackend,
            _supportsEncryptedReasoning,
            _isDirectOpenAiApi,
            _providerStateIssuer);
        var sentPromptCacheRetention = payloadNode.Any(pair => string.Equals(
            pair.Key,
            "prompt_cache_retention",
            StringComparison.OrdinalIgnoreCase));
        var payload = payloadNode.ToJsonString();
        HttpResponseMessage? response = null;
        try
        {
            response = await SendWithOAuthRecoveryAsync(payload, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ModelProviderException(
                ModelProviderErrorKind.Timeout,
                "The Responses provider request timed out.");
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
                string? detail = null;
                DateTimeOffset? bodyRetryAt = null;
                try
                {
                    var details = await ReadErrorDetailsAsync(
                        response.Content,
                        cancellationToken).ConfigureAwait(false);
                    detail = details.Signal;
                    bodyRetryAt = details.RetryAt;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    yield return new FinishEvent("interrupted");
                    yield break;
                }

                retryAt ??= bodyRetryAt;
                throw CreateHttpStatusException(
                    response.StatusCode,
                    detail,
                    retryAt,
                    sentPromptCacheRetention);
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
                    "The Responses provider stream timed out.");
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
                    "The Responses provider stream could not be opened.");
            }
            catch (IOException)
            {
                throw new ModelProviderException(
                    ModelProviderErrorKind.StreamInterrupted,
                    "The Responses provider stream could not be opened.");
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
                    _providerStateIssuer,
                    sentPromptCacheRetention,
                    cancellationToken).ConfigureAwait(false))
                {
                    yield return streamEvent;
                }
            }
        }
    }

    public override string ToString()
        => $"CodexResponsesProvider(Mode={ApiMode.ToWireName()}, CodexBackend={_isCodexBackend}, "
            + $"BearerConfigured={_credential is not null}, Secret=[redacted])";

    internal static bool IsNativeCompactionRejection(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception is ModelProviderException
               {
                   IsDefinitiveRejection: true,
                   Kind: ModelProviderErrorKind.ClientError,
                   StatusCode: 400 or 422,
               } rejection
               && (rejection.Message.Contains(
                       "context_management",
                       StringComparison.OrdinalIgnoreCase)
                   || rejection.Message.Contains(
                       "compact_threshold",
                       StringComparison.OrdinalIgnoreCase));
    }

    private async ValueTask<HttpResponseMessage> SendWithOAuthRecoveryAsync(
        string payload,
        CancellationToken cancellationToken)
    {
        var first = await SendOnceAsync(payload, cancellationToken).ConfigureAwait(false);
        if (!_isCodexBackend
            || _credential is null
            || first.Response.StatusCode != HttpStatusCode.Unauthorized)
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
        return (await SendOnceAsync(payload, cancellationToken).ConfigureAwait(false)).Response;
    }

    private async ValueTask<AuthenticatedResponse> SendOnceAsync(
        string payload,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, _responsesEndpoint)
        {
            Content = new StringContent(
                payload,
                Encoding.UTF8,
                "application/json"),
        };
        request.Headers.Accept.Add(
            new MediaTypeWithQualityHeaderValue("text/event-stream"));
        BrokeredHttpRequestOptions.NormalizeCallerCancellation(request);
        return await SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<AuthenticatedResponse> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        if (_credential is null)
        {
            if (_isCodexBackend)
            {
                ApplyCodexBackendHeaders(request, null);
            }
            return new AuthenticatedResponse(
                await _httpClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken).ConfigureAwait(false),
                CredentialFingerprint: null);
        }

        return await _credential.UseAsync(
            async (material, leaseToken) =>
            {
                var bearer = new string(material.Span);
                var fingerprint =
                    OpenAiCodexOAuthTokenRefresher.ComputeCredentialFingerprint(material.Span);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
                if (_isCodexBackend)
                {
                    ApplyCodexBackendHeaders(request, bearer);
                }
                try
                {
                    return new AuthenticatedResponse(
                        await _httpClient.SendAsync(
                            request,
                            HttpCompletionOption.ResponseHeadersRead,
                            leaseToken).ConfigureAwait(false),
                        fingerprint);
                }
                finally
                {
                    request.Headers.Authorization = null;
                    request.Headers.Remove("ChatGPT-Account-ID");
                }
            },
            cancellationToken).ConfigureAwait(false);
    }

    private readonly record struct AuthenticatedResponse(
        HttpResponseMessage Response,
        string? CredentialFingerprint);

    private static ProviderCredential? CreateLegacyCredential(string? value)
        => ProviderCredential.IsUsableSecret(value)
            ? new ProviderCredential(value!.Trim(), "legacy-constructor")
            : null;

    internal static JsonObject BuildRequestPayload(
        ModelChatRequest request,
        bool isCodexBackend,
        bool supportsEncryptedReasoning = true,
        bool isDirectOpenAiApi = false,
        string? providerStateIssuer = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateRequest(request);

        var nativeCompactionEligible = request.NativeResponsesCompaction is
            { CompactThreshold: > 0 }
            && (isCodexBackend || isDirectOpenAiApi);
        var projection = BuildResponsesInput(
            request.Messages,
            providerStateIssuer,
            nativeCompactionEligible);

        var payload = new JsonObject
        {
            ["model"] = request.Model,
            ["instructions"] = projection.Instructions,
            ["input"] = projection.Input,
            ["store"] = false,
            ["stream"] = true,
        };
        if (nativeCompactionEligible)
        {
            payload["context_management"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "compaction",
                    ["compact_threshold"] = request.NativeResponsesCompaction!.CompactThreshold,
                },
            };
        }

        if (supportsEncryptedReasoning)
        {
            payload["include"] = new JsonArray("reasoning.encrypted_content");
        }

        var tools = ProviderToolSchemaCache.GetOrCreate(
            ModelProviderApiMode.CodexResponses,
            "responses-function-schema-v2",
            request.ToolCatalogFingerprint,
            request.Tools,
            ConvertTools);
        if (tools.Count > 0)
        {
            payload["tools"] = tools;
            payload["tool_choice"] = "auto";
            payload["parallel_tool_calls"] = true;
        }

        if (!isCodexBackend && request.MaxOutputTokens is { } maxOutputTokens)
        {
            payload["max_output_tokens"] = maxOutputTokens;
        }

        if (request.Reasoning is { Enabled: true } reasoning)
        {
            var reasoningPayload = new JsonObject { ["summary"] = "auto" };
            if (reasoning.EffortWireValue is { } effort)
            {
                reasoningPayload["effort"] = effort == "minimal" ? "low" : effort;
            }

            payload["reasoning"] = reasoningPayload;
        }

        if (NormalizeServiceTier(request.ServiceTier) is { } serviceTier)
        {
            payload["service_tier"] = serviceTier;
        }
        else if (request.FastMode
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

            if (!ReservedAdditionalParameters.Contains(pair.Key))
            {
                payload[pair.Key] = pair.Value?.DeepClone();
            }
        }

        return payload;
    }

    internal static (JsonObject Surface, int ImageCount)?
        BuildNativeCompactionEstimateSurface(
        IReadOnlyList<ModelMessage> messages,
        string providerStateIssuer)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerStateIssuer);
        var projection = BuildResponsesInput(
            messages,
            providerStateIssuer,
            nativeCompactionEligible: true);
        if (!projection.HasCompactionCheckpoint)
        {
            return null;
        }

        var surface = new JsonObject
        {
            ["instructions"] = projection.Instructions,
            ["input"] = projection.Input,
        };
        var imageCount = ReplaceImagePayloadsForEstimate(surface);
        return (surface, imageCount);
    }

    private static ResponsesInputProjection BuildResponsesInput(
        IReadOnlyList<ModelMessage> messages,
        string? providerStateIssuer,
        bool nativeCompactionEligible)
    {
        var instructions = new List<string>();
        var items = new List<ResponsesInputItem>();
        foreach (var message in messages)
        {
            var role = message.Role.Trim().ToLowerInvariant();
            if (role == "system")
            {
                var systemText = ReadTextContent(message.Content);
                if (!string.IsNullOrWhiteSpace(systemText))
                {
                    instructions.Add(systemText);
                }

                continue;
            }

            if (role == "tool")
            {
                if (!string.IsNullOrWhiteSpace(message.ToolCallId))
                {
                    items.Add(new ResponsesInputItem(
                        new JsonObject
                        {
                            ["type"] = "function_call_output",
                            ["call_id"] = NormalizeCallId(message.ToolCallId),
                            ["output"] = ConvertToolOutput(message.Content),
                        },
                        message));
                }

                continue;
            }

            if (role is not ("user" or "assistant"))
            {
                continue;
            }

            if (role == "assistant")
            {
                foreach (var stateItem in message.ProviderStateItems)
                {
                    if (PrepareProviderStateItemForReplay(
                            stateItem,
                            providerStateIssuer) is not { } replayItem
                        || !nativeCompactionEligible
                        && IsCompactionInputItem(replayItem))
                    {
                        continue;
                    }

                    items.Add(new ResponsesInputItem(replayItem, message));
                }
            }

            var convertedContent = ConvertMessageContent(message.Content, role);
            if (convertedContent is not null && HasContent(convertedContent))
            {
                items.Add(new ResponsesInputItem(
                    new JsonObject
                    {
                        ["role"] = role,
                        ["content"] = convertedContent,
                    },
                    message));
            }

            if (role == "assistant")
            {
                foreach (var call in message.ToolCalls)
                {
                    items.Add(new ResponsesInputItem(
                        new JsonObject
                        {
                            ["type"] = "function_call",
                            ["call_id"] = NormalizeCallId(call.Id),
                            ["name"] = NormalizeReplayedFunctionName(call.Name),
                            ["arguments"] = SerializeToolArguments(call.Arguments),
                        },
                        message));
                }
            }
        }

        var hasCheckpoint = items.Any(item => IsCompactionInputItem(item.Value));
        var selected = nativeCompactionEligible && hasCheckpoint
            ? PrunePreCheckpointInput(items)
            : items;
        var input = new JsonArray();
        foreach (var item in selected)
        {
            input.Add(item.Value);
        }

        return new ResponsesInputProjection(
            string.Join("\n\n", instructions),
            input,
            hasCheckpoint);
    }

    private static IReadOnlyList<ResponsesInputItem> PrunePreCheckpointInput(
        IReadOnlyList<ResponsesInputItem> items)
    {
        var lastCheckpoint = -1;
        for (var index = 0; index < items.Count; index++)
        {
            if (IsCompactionInputItem(items[index].Value))
            {
                lastCheckpoint = index;
            }
        }

        if (lastCheckpoint < 0)
        {
            return items;
        }

        var firstCheckpoint = lastCheckpoint;
        while (firstCheckpoint > 0
               && IsCompactionInputItem(items[firstCheckpoint - 1].Value))
        {
            firstCheckpoint--;
        }

        var retainedReversed = new List<ResponsesInputItem>();
        var retainedSummaries = new HashSet<string>(StringComparer.Ordinal);
        var userTokensRemaining = RetainedNativeCompactionUserTokens;
        var summaryTokensRemaining = RetainedNativeCompactionSummaryTokens;
        for (var index = firstCheckpoint - 1; index >= 0; index--)
        {
            var item = items[index];
            if (!IsMessageInputItem(item.Value))
            {
                continue;
            }

            if (item.Source.IsCompressedSummary)
            {
                var summary = ReadTextContent(item.Source.Content);
                var summaryCost = ApproximateRetentionTokens(summary);
                if (summary.Length > 0
                    && summaryCost <= summaryTokensRemaining
                    && retainedSummaries.Add(summary))
                {
                    retainedReversed.Add(item);
                    summaryTokensRemaining -= summaryCost;
                }

                continue;
            }

            if (!string.Equals(item.Source.Role, "user", StringComparison.OrdinalIgnoreCase)
                || userTokensRemaining <= 0)
            {
                continue;
            }

            var text = ExtractInputText(item.Value["content"]);
            var hasContent = item.Value["content"] is { } content && HasContent(content);
            if (text.Length == 0 && !hasContent)
            {
                continue;
            }

            var userCost = ApproximateRetentionTokens(text);
            if (userCost <= userTokensRemaining)
            {
                retainedReversed.Add(item);
                userTokensRemaining -= userCost;
                continue;
            }

            if (item.Value["content"] is JsonValue scalar
                && scalar.TryGetValue<string>(out var scalarText))
            {
                var characterBudget = Math.Min(
                    scalarText.Length,
                    userTokensRemaining * 4);
                var truncatedText = scalarText[..characterBudget];
                if (!string.IsNullOrWhiteSpace(truncatedText)
                    && item.Value.DeepClone() is JsonObject truncated)
                {
                    truncated["content"] = truncatedText;
                    retainedReversed.Add(new ResponsesInputItem(truncated, item.Source));
                }
            }

            userTokensRemaining = 0;
        }

        retainedReversed.Reverse();
        var result = new List<ResponsesInputItem>(
            lastCheckpoint - firstCheckpoint + 1
            + retainedReversed.Count
            + items.Count - lastCheckpoint - 1);
        for (var index = firstCheckpoint; index <= lastCheckpoint; index++)
        {
            result.Add(items[index]);
        }
        result.AddRange(retainedReversed);
        for (var index = lastCheckpoint + 1; index < items.Count; index++)
        {
            result.Add(items[index]);
        }

        return result;
    }

    private static bool IsCompactionInputItem(JsonObject item)
        => string.Equals(
            ReadNodeString(item["type"]),
            "compaction",
            StringComparison.OrdinalIgnoreCase);

    private static bool IsMessageInputItem(JsonObject item)
    {
        var type = ReadNodeString(item["type"]);
        var role = ReadNodeString(item["role"]);
        return (type is null || string.Equals(type, "message", StringComparison.OrdinalIgnoreCase))
               && role is not null
               && (role.Equals("user", StringComparison.OrdinalIgnoreCase)
                   || role.Equals("assistant", StringComparison.OrdinalIgnoreCase));
    }

    private static int ApproximateRetentionTokens(string text)
        => Math.Max(1, text.Length / 4);

    private static string ExtractInputText(JsonNode? content)
    {
        if (content is JsonValue scalar && scalar.TryGetValue<string>(out var text))
        {
            return text;
        }

        if (content is not JsonArray parts)
        {
            return string.Empty;
        }

        var result = new StringBuilder();
        foreach (var part in parts)
        {
            if (part is JsonValue value && value.TryGetValue<string>(out var valueText))
            {
                result.Append(valueText);
                continue;
            }

            if (part is JsonObject item
                && ReadNodeString(item["text"]) is { } partText)
            {
                result.Append(partText);
            }
        }

        return result.ToString();
    }

    private static int ReplaceImagePayloadsForEstimate(JsonNode? node)
    {
        if (node is JsonObject item)
        {
            if (string.Equals(
                    ReadNodeString(item["type"]),
                    "input_image",
                    StringComparison.OrdinalIgnoreCase)
                && item["image_url"] is not null)
            {
                item["image_url"] = "[image]";
                return 1;
            }

            var count = 0;
            foreach (var child in item.ToArray())
            {
                count += ReplaceImagePayloadsForEstimate(child.Value);
            }

            return count;
        }

        if (node is not JsonArray array)
        {
            return 0;
        }

        var imageCount = 0;
        foreach (var child in array)
        {
            imageCount += ReplaceImagePayloadsForEstimate(child);
        }

        return imageCount;
    }

    private static string? NormalizeServiceTier(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "auto" or "default" or "flex" or "priority" => value.Trim().ToLowerInvariant(),
        _ => null,
    };

    private static bool IsResponsesContinuationItem(JsonObject item)
    {
        var type = ReadNodeString(item["type"])?.Trim().ToLowerInvariant();
        if (type is "reasoning" or "compaction")
        {
            return true;
        }

        if (type != "message")
        {
            return false;
        }

        var phase = ReadNodeString(item["phase"])?.Trim().ToLowerInvariant();
        return phase is "analysis" or "commentary";
    }

    internal static JsonObject? PrepareProviderStateItemForReplay(
        JsonObject item,
        string? currentIssuer)
    {
        if (!IsResponsesContinuationItem(item))
        {
            return null;
        }

        var itemIssuer = ReadNodeString(item[ProviderStateIssuerProperty]);
        if (itemIssuer is not null
            && !ProviderStateIssuersMatch(itemIssuer, currentIssuer))
        {
            return null;
        }

        var type = ReadNodeString(item["type"])?.Trim().ToLowerInvariant();
        if (type == "compaction")
        {
            var encryptedContent = ReadNodeString(item["encrypted_content"]);
            if (string.IsNullOrWhiteSpace(encryptedContent))
            {
                return null;
            }

            return new JsonObject
            {
                ["type"] = "compaction",
                ["encrypted_content"] = encryptedContent,
            };
        }

        if (item.DeepClone() is not JsonObject replayItem)
        {
            return null;
        }

        replayItem.Remove(ProviderStateIssuerProperty);
        return replayItem;
    }

    private static JsonArray ConvertTools(IReadOnlyList<JsonObject> source)
    {
        var tools = new JsonArray();
        foreach (var item in source)
        {
            var function = item["function"] as JsonObject;
            var name = ReadNodeString(function?["name"]);
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            tools.Add(new JsonObject
            {
                ["type"] = "function",
                ["name"] = name,
                ["description"] = function?["description"]?.DeepClone() ?? "",
                ["strict"] = false,
                ["parameters"] = ToolSchemaWireSanitizer.SanitizeSchema(
                    function?["parameters"] as JsonObject
                    ?? new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject(),
                    }),
            });
        }

        return tools;
    }

    private static JsonNode? ConvertMessageContent(JsonNode? content, string role)
    {
        if (content is null)
        {
            return null;
        }

        if (content is JsonValue scalar && scalar.TryGetValue<string>(out var text))
        {
            return JsonValue.Create(text);
        }

        if (content is not JsonArray parts)
        {
            return JsonValue.Create(content.ToJsonString());
        }

        var converted = new JsonArray();
        foreach (var part in parts)
        {
            if (part is JsonValue value && value.TryGetValue<string>(out var valueText))
            {
                converted.Add(new JsonObject
                {
                    ["type"] = role == "assistant" ? "output_text" : "input_text",
                    ["text"] = valueText,
                });
                continue;
            }

            if (part is not JsonObject item)
            {
                continue;
            }

            var type = ReadNodeString(item["type"])?.Trim().ToLowerInvariant();
            if (type is "text" or "input_text" or "output_text")
            {
                var partText = ReadNodeString(item["text"]);
                if (!string.IsNullOrEmpty(partText))
                {
                    converted.Add(new JsonObject
                    {
                        ["type"] = role == "assistant" ? "output_text" : "input_text",
                        ["text"] = partText,
                    });
                }

                continue;
            }

            if (role == "assistant" && type is "image_url" or "input_image")
            {
                converted.Add(new JsonObject
                {
                    ["type"] = "output_text",
                    ["text"] = "[Assistant image omitted during replay]",
                });
                continue;
            }

            if (role == "user" && type is "image_url" or "input_image")
            {
                var imageUrl = item["image_url"] switch
                {
                    JsonObject image => ReadNodeString(image["url"]),
                    JsonValue image when image.TryGetValue<string>(out var url) => url,
                    _ => null,
                };
                if (!string.IsNullOrWhiteSpace(imageUrl))
                {
                    var convertedImage = new JsonObject
                    {
                        ["type"] = "input_image",
                        ["image_url"] = imageUrl,
                    };
                    var detail = ReadNodeString(item["detail"])
                        ?? ReadNodeString((item["image_url"] as JsonObject)?["detail"]);
                    if (!string.IsNullOrWhiteSpace(detail))
                    {
                        convertedImage["detail"] = detail;
                    }

                    converted.Add(convertedImage);
                }
            }
        }

        return converted;
    }

    private static JsonNode ConvertToolOutput(JsonNode? content)
    {
        var converted = ConvertMessageContent(content, "user");
        return converted ?? JsonValue.Create(string.Empty)!;
    }

    private static bool HasContent(JsonNode content)
        => content switch
        {
            JsonValue value when value.TryGetValue<string>(out var text) => text.Length > 0,
            JsonArray array => array.Count > 0,
            _ => true,
        };

    private static string ReadTextContent(JsonNode? content)
    {
        if (content is JsonValue scalar && scalar.TryGetValue<string>(out var text))
        {
            return text;
        }

        if (content is not JsonArray array)
        {
            return content?.ToJsonString() ?? string.Empty;
        }

        return string.Join(
            "\n",
            array.OfType<JsonObject>()
                .Select(item => ReadNodeString(item["text"]))
                .Where(textPart => !string.IsNullOrWhiteSpace(textPart)));
    }

    private static async IAsyncEnumerable<ModelStreamEvent> ParseSseStreamAsync(
        Stream stream,
        string providerStateIssuer,
        bool sentPromptCacheRetention,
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
        string? wireEventName = null;
        var analysisOutputs = new HashSet<int>();
        var commentaryOutputs = new HashSet<int>();
        var textDeltaOutputs = new HashSet<int>();
        var completedMessageOutputs = new HashSet<int>();
        var completedCommentaryOutputs = new HashSet<int>();
        var outputIndexes = new ResponsesOutputIndexTracker();
        var sawUsableEvent = false;
        var sawTerminal = false;
        var sawDone = false;
        var sawToolCall = false;
        var providerStateKeys = new HashSet<string>(StringComparer.Ordinal);
        string? responseModel = null;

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

                if (line.StartsWith("event:", StringComparison.Ordinal))
                {
                    wireEventName = line[6..].Trim();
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
                        "The Responses provider sent an oversized SSE event.");
                }

                dataLines.Add(dataLine);
                continue;
            }

            var data = string.Join('\n', dataLines);
            dataLines.Clear();
            eventCharacters = 0;
            var fallbackEventName = wireEventName;
            wireEventName = null;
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
                    "The Responses provider sent malformed JSON in the SSE stream.");
            }

            using (document)
            {
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    throw new ModelProviderException(
                        ModelProviderErrorKind.ProtocolError,
                        "The Responses provider sent a non-object SSE payload.");
                }

                var eventType = ReadString(root, "type") ?? fallbackEventName ?? string.Empty;
                var outputIndex = outputIndexes.ResolveEvent(root);

                if (eventType == "error" || eventType == "response.failed")
                {
                    throw CreateSseErrorException(
                        root,
                        eventType,
                        sentPromptCacheRetention);
                }

                if (eventType == "response.output_item.added"
                    && root.TryGetProperty("item", out var addedItem)
                    && addedItem.ValueKind == JsonValueKind.Object)
                {
                    var itemType = ReadString(addedItem, "type");
                    var phase = ReadString(addedItem, "phase");
                    if (itemType == "message"
                        && phase?.Equals("commentary", StringComparison.OrdinalIgnoreCase) == true)
                    {
                        commentaryOutputs.Add(outputIndex);
                    }
                    else if (itemType == "message"
                        && phase?.Equals("analysis", StringComparison.OrdinalIgnoreCase) == true)
                    {
                        analysisOutputs.Add(outputIndex);
                    }

                    if (itemType is "function_call" or "custom_tool_call")
                    {
                        sawToolCall = true;
                        sawUsableEvent = true;
                        var announcedArguments = ReadString(addedItem, "arguments")
                            ?? ReadString(addedItem, "input");
                        yield return new ToolCallDeltaEvent(
                            outputIndex,
                            ReadString(addedItem, "call_id") ?? ReadString(addedItem, "id"),
                            ReadString(addedItem, "name"),
                            ArgumentsSnapshot: announcedArguments,
                            RequiresSuccessfulTerminal: true);
                    }

                    continue;
                }

                if (eventType.Contains("output_text.delta", StringComparison.Ordinal))
                {
                    var delta = ReadString(root, "delta");
                    if (!string.IsNullOrEmpty(delta))
                    {
                        sawUsableEvent = true;
                        textDeltaOutputs.Add(outputIndex);
                        if (commentaryOutputs.Contains(outputIndex))
                        {
                            yield return new CommentaryDeltaEvent(outputIndex, delta);
                        }
                        else if (analysisOutputs.Contains(outputIndex))
                        {
                            yield return new ReasoningDeltaEvent(delta);
                        }
                        else
                        {
                            yield return new TextDeltaEvent(delta);
                        }
                    }

                    continue;
                }

                if (eventType.Contains("reasoning", StringComparison.Ordinal)
                    && eventType.Contains("delta", StringComparison.Ordinal))
                {
                    var delta = ReadString(root, "delta");
                    if (!string.IsNullOrEmpty(delta))
                    {
                        sawUsableEvent = true;
                        yield return new ReasoningDeltaEvent(delta);
                    }

                    continue;
                }

                if (eventType.Contains("function_call_arguments.delta", StringComparison.Ordinal))
                {
                    var delta = ReadString(root, "delta");
                    if (!string.IsNullOrEmpty(delta))
                    {
                        sawToolCall = true;
                        sawUsableEvent = true;
                        yield return new ToolCallDeltaEvent(
                            outputIndex,
                            ArgumentsDelta: delta,
                            RequiresSuccessfulTerminal: true);
                    }

                    continue;
                }

                if (eventType == "response.output_item.done"
                    && root.TryGetProperty("item", out var doneItem)
                    && doneItem.ValueKind == JsonValueKind.Object)
                {
                    var itemType = ReadString(doneItem, "type");
                    if (itemType == "message")
                    {
                        var phase = ReadString(doneItem, "phase");
                        if (phase?.Equals("commentary", StringComparison.OrdinalIgnoreCase) == true)
                        {
                            commentaryOutputs.Add(outputIndex);
                        }
                        else if (phase?.Equals("analysis", StringComparison.OrdinalIgnoreCase) == true)
                        {
                            analysisOutputs.Add(outputIndex);
                        }
                    }

                    var stateEvent = CreateProviderStateEvent(
                        outputIndex,
                        doneItem,
                        providerStateKeys,
                        providerStateIssuer);
                    if (stateEvent is not null)
                    {
                        sawUsableEvent = true;
                        yield return stateEvent;
                    }

                    if (itemType is "function_call" or "custom_tool_call")
                    {
                        sawToolCall = true;
                        sawUsableEvent = true;
                        var rawArguments = ReadString(doneItem, "arguments")
                            ?? ReadString(doneItem, "input");
                        yield return new ToolCallDeltaEvent(
                            outputIndex,
                            ReadString(doneItem, "call_id") ?? ReadString(doneItem, "id"),
                            ReadString(doneItem, "name"),
                            ArgumentsSnapshot: rawArguments,
                            RequiresSuccessfulTerminal: true,
                            ConfirmsCall: true);
                    }
                    else if (itemType == "message")
                    {
                        if (!textDeltaOutputs.Contains(outputIndex))
                        {
                            var completedText = ReadOutputMessageText(doneItem);
                            if (!string.IsNullOrEmpty(completedText))
                            {
                                sawUsableEvent = true;
                                completedMessageOutputs.Add(outputIndex);
                                if (commentaryOutputs.Contains(outputIndex))
                                {
                                    yield return new CommentaryDeltaEvent(outputIndex, completedText);
                                }
                                else if (analysisOutputs.Contains(outputIndex))
                                {
                                    yield return new ReasoningDeltaEvent(completedText);
                                }
                                else
                                {
                                    yield return new TextDeltaEvent(completedText);
                                }
                            }
                        }

                        if (commentaryOutputs.Contains(outputIndex))
                        {
                            completedCommentaryOutputs.Add(outputIndex);
                            yield return new CommentaryCompleteEvent(outputIndex);
                        }
                    }

                    continue;
                }

                if (eventType == "response.function_call_arguments.done")
                {
                    var arguments = ReadString(root, "arguments");
                    if (arguments is not null)
                    {
                        sawToolCall = true;
                        sawUsableEvent = true;
                        yield return new ToolCallDeltaEvent(
                            outputIndex,
                            ArgumentsSnapshot: arguments,
                            RequiresSuccessfulTerminal: true);
                    }

                    continue;
                }

                if (eventType is "response.completed" or "response.incomplete")
                {
                    sawTerminal = true;
                    sawUsableEvent = true;
                    var response = root.TryGetProperty("response", out var responseElement)
                        && responseElement.ValueKind == JsonValueKind.Object
                            ? responseElement
                            : root;
                    responseModel = ReadString(response, "model") ?? responseModel;
                    if (response.TryGetProperty("output", out var output)
                        && output.ValueKind == JsonValueKind.Array)
                    {
                        var responseOutputIndex = 0;
                        foreach (var item in output.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.Object)
                            {
                                var stableOutputIndex = outputIndexes.ResolveTerminalItem(
                                    item,
                                    responseOutputIndex);
                                if (CreateProviderStateEvent(
                                        stableOutputIndex,
                                        item,
                                        providerStateKeys,
                                        providerStateIssuer) is { } stateEvent)
                                {
                                    yield return stateEvent;
                                }

                                var itemType = ReadString(item, "type");
                                var phase = ReadString(item, "phase");
                                var isCommentary = itemType == "message"
                                    && phase?.Equals(
                                        "commentary",
                                        StringComparison.OrdinalIgnoreCase) == true;
                                var isAnalysis = itemType == "message"
                                    && phase?.Equals(
                                        "analysis",
                                        StringComparison.OrdinalIgnoreCase) == true;
                                if (isCommentary)
                                {
                                    commentaryOutputs.Add(stableOutputIndex);
                                }
                                else if (isAnalysis)
                                {
                                    analysisOutputs.Add(stableOutputIndex);
                                }

                                var emittedFallbackText = false;
                                if (itemType == "message"
                                    && !completedMessageOutputs.Contains(stableOutputIndex)
                                    && !textDeltaOutputs.Contains(stableOutputIndex))
                                {
                                    var completedText = ReadOutputMessageText(item);
                                    if (!string.IsNullOrEmpty(completedText))
                                    {
                                        emittedFallbackText = true;
                                        if (isCommentary)
                                        {
                                            yield return new CommentaryDeltaEvent(
                                                stableOutputIndex,
                                                completedText);
                                        }
                                        else if (isAnalysis)
                                        {
                                            yield return new ReasoningDeltaEvent(completedText);
                                        }
                                        else
                                        {
                                            yield return new TextDeltaEvent(completedText);
                                        }
                                    }
                                }

                                if (isCommentary
                                    && (emittedFallbackText
                                        || completedCommentaryOutputs.Add(stableOutputIndex)))
                                {
                                    yield return new CommentaryCompleteEvent(stableOutputIndex);
                                }
                            }

                            responseOutputIndex++;
                        }
                    }

                    if (response.TryGetProperty("usage", out var usage)
                        && usage.ValueKind == JsonValueKind.Object)
                    {
                        yield return new UsageEvent(ModelUsageNormalizer.FromResponses(usage));
                    }

                    var reason = eventType == "response.incomplete"
                        ? ReadIncompleteReason(response) ?? "length"
                        : sawToolCall ? "tool_calls" : "stop";
                    yield return new FinishEvent(reason, responseModel);
                    break;
                }
            }

            if (sawTerminal || line is null)
            {
                break;
            }
        }

        if (cancellationToken.IsCancellationRequested)
        {
            yield return new FinishEvent("interrupted", responseModel);
            yield break;
        }

        if (sawTerminal)
        {
            yield break;
        }

        if (!sawUsableEvent)
        {
            throw new ModelProviderException(
                ModelProviderErrorKind.ProtocolError,
                "The Responses provider returned an empty SSE stream.");
        }

        if (sawDone)
        {
            yield return new FinishEvent(sawToolCall ? "tool_calls" : "stop", responseModel);
            yield break;
        }

        throw new ModelProviderException(
            ModelProviderErrorKind.StreamInterrupted,
            "The Responses provider stream ended before a terminal event.");
    }

    private static string? ReadOutputMessageText(JsonElement item)
    {
        if (!item.TryGetProperty("content", out var content)
            || content.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var parts = new List<string>();
        foreach (var part in content.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var text = ReadString(part, "text");
            if (!string.IsNullOrEmpty(text))
            {
                parts.Add(text);
            }
        }

        return parts.Count == 0 ? null : string.Concat(parts);
    }

    internal static ProviderStateItemEvent? CreateProviderStateEvent(
        int outputIndex,
        JsonElement item,
        ISet<string> seen,
        string providerStateIssuer)
    {
        var type = ReadString(item, "type")?.Trim().ToLowerInvariant();
        var phase = ReadString(item, "phase")?.Trim().ToLowerInvariant();
        var preserve = type is "reasoning" or "compaction"
                       || type == "message" && phase is "analysis" or "commentary";
        if (!preserve)
        {
            return null;
        }

        if (type == "compaction")
        {
            var encryptedContent = ReadString(item, "encrypted_content");
            if (string.IsNullOrWhiteSpace(encryptedContent))
            {
                return null;
            }

            var compactionKey = ReadString(item, "id") ?? $"{outputIndex}:{type}:{phase}";
            if (!seen.Add(compactionKey))
            {
                return null;
            }

            return new ProviderStateItemEvent(
                outputIndex,
                new JsonObject
                {
                    ["type"] = "compaction",
                    ["encrypted_content"] = encryptedContent,
                    [ProviderStateIssuerProperty] = providerStateIssuer,
                });
        }

        var key = ReadString(item, "id") ?? $"{outputIndex}:{type}:{phase}";
        if (!seen.Add(key))
        {
            return null;
        }

        if (JsonNode.Parse(item.GetRawText()) is not JsonObject state)
        {
            return null;
        }

        state[ProviderStateIssuerProperty] = providerStateIssuer;
        return new ProviderStateItemEvent(outputIndex, state);
    }

    private static string? ReadIncompleteReason(JsonElement response)
    {
        if (!response.TryGetProperty("incomplete_details", out var details)
            || details.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var reason = ReadString(details, "reason");
        return reason is "max_output_tokens" ? "length" : reason;
    }

    private static void ApplyCodexBackendHeaders(
        HttpRequestMessage request,
        string? accessToken)
    {
        request.Headers.TryAddWithoutValidation("User-Agent", "codex_cli_rs/0.0.0 (LLATIA)");
        request.Headers.TryAddWithoutValidation("originator", "codex_cli_rs");
        var accountId = TryReadChatGptAccountId(accessToken);
        if (!string.IsNullOrWhiteSpace(accountId))
        {
            request.Headers.TryAddWithoutValidation("ChatGPT-Account-ID", accountId);
        }
    }

    internal static string? TryReadChatGptAccountId(string? accessToken)
    {
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            return null;
        }

        try
        {
            var parts = accessToken.Split('.');
            if (parts.Length < 2)
            {
                return null;
            }

            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload += new string('=', (4 - payload.Length % 4) % 4);
            using var document = JsonDocument.Parse(Convert.FromBase64String(payload));
            return document.RootElement.TryGetProperty(
                    "https://api.openai.com/auth",
                    out var auth)
                && auth.ValueKind == JsonValueKind.Object
                    ? ReadString(auth, "chatgpt_account_id")
                    : null;
        }
        catch (Exception exception) when (
            exception is FormatException or JsonException)
        {
            return null;
        }
    }

    private static string NormalizeCallId(string? value)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return "call_unknown";
        }

        if (trimmed.Contains('|', StringComparison.Ordinal))
        {
            trimmed = trimmed.Split('|', 2)[0];
        }

        var normalized = trimmed.StartsWith("fc_", StringComparison.Ordinal)
            ? $"call_{trimmed[3..]}"
            : trimmed;
        if (normalized.Length <= MaxResponsesCallIdLength)
        {
            return normalized;
        }

        var digest = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))
            .ToLowerInvariant()[..32];
        return $"call_{digest}";
    }

    internal static string NormalizeReplayedFunctionName(string? value)
    {
        var trimmed = value?.Trim() ?? string.Empty;
        if (trimmed.Length is > 0 and <= MaxResponsesFunctionNameLength
            && trimmed.All(IsResponsesFunctionNameCharacter))
        {
            return trimmed;
        }

        var normalized = new StringBuilder(
            Math.Min(trimmed.Length, MaxResponsesFunctionNameLength));
        var previousWasReplacement = false;
        foreach (var character in trimmed)
        {
            if (IsResponsesFunctionNameCharacter(character))
            {
                normalized.Append(character);
                previousWasReplacement = false;
            }
            else if (!previousWasReplacement)
            {
                normalized.Append('_');
                previousWasReplacement = true;
            }

            if (normalized.Length >= MaxResponsesFunctionNameLength)
            {
                break;
            }
        }

        var repaired = normalized.ToString().Trim('_');
        return repaired.Length == 0 ? "fn" : repaired;
    }

    private static bool IsResponsesFunctionNameCharacter(char value)
        => value is >= 'a' and <= 'z'
           or >= 'A' and <= 'Z'
           or >= '0' and <= '9'
           or '_'
           or '-';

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
                "The Responses provider stream timed out.");
        }
        catch (IOException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (IOException)
        {
            throw new ModelProviderException(
                ModelProviderErrorKind.StreamInterrupted,
                "The Responses provider stream was interrupted.");
        }
        catch (HttpRequestException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (HttpRequestException)
        {
            throw new ModelProviderException(
                ModelProviderErrorKind.StreamInterrupted,
                "The Responses provider stream was interrupted.");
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
            "The Responses provider connection failed.",
            innerException: exception);
    }

    private static ModelProviderException CreateSseErrorException(
        JsonElement root,
        string eventType,
        bool sentPromptCacheRetention)
    {
        var error = root;
        JsonElement response = default;
        if (root.TryGetProperty("response", out response)
            && response.ValueKind == JsonValueKind.Object
            && response.TryGetProperty("error", out var responseError)
            && responseError.ValueKind == JsonValueKind.Object)
        {
            error = responseError;
        }
        else if (root.TryGetProperty("error", out var nestedError)
                 && nestedError.ValueKind == JsonValueKind.Object)
        {
            error = nestedError;
        }

        var code = ReadString(error, "code") ?? ReadString(root, "code");
        var parameter = ReadString(error, "param") ?? ReadString(root, "param");
        var providerMessage = ReadString(error, "message") ?? ReadString(root, "message");
        var signal = string.Join(
            ' ',
            new[] { code, parameter, providerMessage }
                .Where(value => !string.IsNullOrWhiteSpace(value)));
        var limit = ProviderLimitSignalParser.Parse(signal);
        var statusCode = ReadInt32(error, "status_code")
                         ?? ReadInt32(root, "status_code")
                         ?? InferSseStatusCode(code, signal, limit);
        var kind = statusCode switch
        {
            >= 400 and <= 499 => ModelProviderErrorKind.ClientError,
            >= 500 and <= 599 => ModelProviderErrorKind.ServerError,
            _ when IsServerErrorCode(code) => ModelProviderErrorKind.ServerError,
            _ when limit is not null || IsClientErrorCode(code) => ModelProviderErrorKind.ClientError,
            _ => ModelProviderErrorKind.StreamInterrupted,
        };
        var detail = FormatSseErrorDetail(code, providerMessage);
        return new ModelProviderException(
            kind,
            $"The Responses provider reported {eventType}."
            + (detail.Length == 0 ? string.Empty : $" {detail}"),
            statusCode,
            limit: limit,
            isServerInjectedParameterRejection:
                IsServerInjectedPromptCacheRetentionRejection(
                    statusCode,
                    signal,
                    sentPromptCacheRetention));
    }

    private static int? InferSseStatusCode(
        string? code,
        string signal,
        ModelProviderLimit? limit)
    {
        if (limit is not null)
        {
            return 400;
        }

        var normalizedCode = code?.Trim().ToLowerInvariant() ?? string.Empty;
        if (normalizedCode.Contains("rate_limit", StringComparison.Ordinal)
            || normalizedCode.Contains("too_many_requests", StringComparison.Ordinal))
        {
            return 429;
        }

        if (normalizedCode.Contains("authentication", StringComparison.Ordinal)
            || normalizedCode.Contains("invalid_api_key", StringComparison.Ordinal)
            || normalizedCode.Contains("unauthorized", StringComparison.Ordinal))
        {
            return 401;
        }

        if (normalizedCode.Contains("permission", StringComparison.Ordinal)
            || normalizedCode.Contains("forbidden", StringComparison.Ordinal))
        {
            return 403;
        }

        if (normalizedCode.Contains("not_found", StringComparison.Ordinal))
        {
            return 404;
        }

        if (normalizedCode.Contains("timeout", StringComparison.Ordinal))
        {
            return 408;
        }

        if (IsServerErrorCode(normalizedCode))
        {
            return normalizedCode.Contains("unavailable", StringComparison.Ordinal) ? 503 : 500;
        }

        return IsClientErrorCode(normalizedCode)
               || signal.Contains("invalid request", StringComparison.OrdinalIgnoreCase)
            ? 400
            : null;
    }

    private static bool IsServerErrorCode(string? code)
    {
        var normalized = code?.Trim().ToLowerInvariant() ?? string.Empty;
        return normalized.Contains("server_error", StringComparison.Ordinal)
               || normalized.Contains("internal_error", StringComparison.Ordinal)
               || normalized.Contains("overloaded", StringComparison.Ordinal)
               || normalized.Contains("service_unavailable", StringComparison.Ordinal)
               || normalized.Contains("temporarily_unavailable", StringComparison.Ordinal);
    }

    private static bool IsClientErrorCode(string? code)
    {
        var normalized = code?.Trim().ToLowerInvariant() ?? string.Empty;
        return normalized.Contains("invalid_request", StringComparison.Ordinal)
               || normalized.Contains("context_length", StringComparison.Ordinal)
               || normalized.Contains("content_policy", StringComparison.Ordinal)
               || normalized.Contains("model_not_found", StringComparison.Ordinal)
               || normalized.Contains("rate_limit", StringComparison.Ordinal)
               || normalized.Contains("authentication", StringComparison.Ordinal)
               || normalized.Contains("permission", StringComparison.Ordinal)
               || normalized.Contains("unauthorized", StringComparison.Ordinal)
               || normalized.Contains("forbidden", StringComparison.Ordinal);
    }

    private static string FormatSseErrorDetail(string? code, string? message)
    {
        var flattenedMessage = string.Join(
            ' ',
            (message ?? string.Empty).Split(
                ['\r', '\n'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        var detail = string.Join(
            ' ',
            new[]
            {
                string.IsNullOrWhiteSpace(code) ? null : $"Code: {code.Trim()}.",
                string.IsNullOrWhiteSpace(flattenedMessage) ? null : flattenedMessage,
            }.Where(value => value is not null));
        detail = LLATIA.Trust.SecretRedactor.Redact(detail);
        return detail.Length <= MaxErrorDetailCharacters
            ? detail
            : detail[..MaxErrorDetailCharacters] + "…";
    }

    private static async Task<ProviderErrorDetails> ReadErrorDetailsAsync(
        HttpContent content,
        CancellationToken cancellationToken)
    {
        DateTimeOffset? retryAt = null;
        try
        {
            var body = await content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(body))
            {
                return new ProviderErrorDetails(null);
            }

            retryAt = ProviderRetryHintReader.ReadBody(body);
            if (ProviderUsageLimitSignalDetector.IsMatch(body))
            {
                return new ProviderErrorDetails("usage limit reached", retryAt);
            }

            using var document = JsonDocument.Parse(body);
            if (!document.RootElement.TryGetProperty("error", out var error)
                || error.ValueKind != JsonValueKind.Object)
            {
                return new ProviderErrorDetails(null, retryAt);
            }

            var code = ReadString(error, "code");
            var message = ReadString(error, "message");
            var parameter = ReadString(error, "param");
            var flattenedMessage = string.Join(
                ' ',
                (message ?? string.Empty)
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            var detail = string.Join(
                ' ',
                new[]
                {
                    string.IsNullOrWhiteSpace(code)
                        ? null
                        : $"Code: {code.Trim()}.",
                    string.IsNullOrWhiteSpace(parameter)
                        ? null
                        : $"Parameter: {parameter.Trim()}.",
                    string.IsNullOrWhiteSpace(flattenedMessage) ? null : flattenedMessage,
                }.Where(value => value is not null));
            if (string.IsNullOrWhiteSpace(detail))
            {
                return new ProviderErrorDetails(null, retryAt);
            }

            detail = LLATIA.Trust.SecretRedactor.Redact(detail);
            var boundedDetail = detail.Length <= MaxErrorDetailCharacters
                ? detail
                : detail[..MaxErrorDetailCharacters] + "…";
            return new ProviderErrorDetails(boundedDetail, retryAt);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is JsonException
                                          or HttpRequestException
                                          or IOException
                                          or InvalidOperationException)
        {
            return new ProviderErrorDetails(null, retryAt);
        }
    }

    private static ModelProviderException CreateHttpStatusException(
        HttpStatusCode statusCode,
        string? detail = null,
        DateTimeOffset? retryAt = null,
        bool sentPromptCacheRetention = false)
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
            $"The Responses provider returned HTTP status {numericStatus}."
            + (string.IsNullOrWhiteSpace(detail) ? string.Empty : $" {detail}"),
            numericStatus,
            limit: ProviderLimitSignalParser.Parse(detail),
            retryAt: retryAt,
            isDefinitiveRejection: true,
            isServerInjectedParameterRejection:
                IsServerInjectedPromptCacheRetentionRejection(
                    numericStatus,
                    detail,
                    sentPromptCacheRetention));
    }

    private static bool IsServerInjectedPromptCacheRetentionRejection(
        int? statusCode,
        string? signal,
        bool sentPromptCacheRetention)
    {
        if (sentPromptCacheRetention
            || statusCode is not (400 or >= 500 and <= 599)
            || string.IsNullOrWhiteSpace(signal)
            || !signal.Contains(
                "prompt_cache_retention",
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return signal.Contains("not supported", StringComparison.OrdinalIgnoreCase)
               || signal.Contains("unsupported", StringComparison.OrdinalIgnoreCase)
               || signal.Contains("unknown", StringComparison.OrdinalIgnoreCase)
               || signal.Contains("unrecognized", StringComparison.OrdinalIgnoreCase);
    }

    private static Uri BuildResponsesEndpoint(string baseUrl)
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
        if (!path.EndsWith("/responses", StringComparison.OrdinalIgnoreCase))
        {
            path += "/responses";
        }

        builder.Path = path;
        return builder.Uri;
    }

    internal static string ClassifyProviderStateIssuer(
        Uri endpoint,
        bool isCodexBackend,
        bool isDirectOpenAiApi)
    {
        if (isCodexBackend)
        {
            return "codex_backend";
        }

        _ = isDirectOpenAiApi;
        return $"other:{NormalizeResponsesBaseUrl(endpoint)}";
    }

    private static bool ProviderStateIssuersMatch(string persistedIssuer, string? currentIssuer)
    {
        if (string.Equals(persistedIssuer, currentIssuer, StringComparison.Ordinal))
        {
            return true;
        }

        if (currentIssuer is null || !currentIssuer.StartsWith("other:", StringComparison.Ordinal))
        {
            return false;
        }

        var baseUrl = currentIssuer["other:".Length..];
        if (persistedIssuer.StartsWith("other:", StringComparison.Ordinal)
            && Uri.TryCreate(
                persistedIssuer["other:".Length..],
                UriKind.Absolute,
                out var persistedBaseUri)
            && Uri.TryCreate(baseUrl, UriKind.Absolute, out var currentBaseUri)
            && string.Equals(
                NormalizeResponsesBaseUrl(persistedBaseUri),
                NormalizeResponsesBaseUrl(currentBaseUri),
                StringComparison.Ordinal))
        {
            return true;
        }

        if (string.Equals(persistedIssuer, "openai_api", StringComparison.Ordinal)
            && Uri.TryCreate(baseUrl, UriKind.Absolute, out var directEndpoint)
            && directEndpoint.Host.Equals("api.openai.com", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (persistedIssuer.StartsWith("responses:", StringComparison.Ordinal)
            && Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri))
        {
            var responsesEndpoint = BuildResponsesEndpoint(baseUri.ToString());
            var endpointIdentity = responsesEndpoint.GetComponents(
                UriComponents.SchemeAndServer | UriComponents.Path,
                UriFormat.UriEscaped);
            var digest = Convert.ToHexString(
                    SHA256.HashData(Encoding.UTF8.GetBytes(endpointIdentity)))
                .ToLowerInvariant()[..16];
            return string.Equals(
                persistedIssuer,
                $"responses:{digest}",
                StringComparison.Ordinal);
        }

        return false;
    }

    private static string NormalizeResponsesBaseUrl(Uri endpoint)
    {
        var builder = new UriBuilder(endpoint)
        {
            Fragment = string.Empty,
            Query = string.Empty,
        };
        var path = builder.Path.TrimEnd('/');
        if (path.EndsWith("/responses", StringComparison.OrdinalIgnoreCase))
        {
            path = path[..^"/responses".Length];
        }

        builder.Path = path.Length == 0 ? "/" : path;
        var normalized = builder.Uri.GetComponents(
            UriComponents.SchemeAndServer | UriComponents.Path,
            UriFormat.UriEscaped);
        return normalized.TrimEnd('/');
    }

    private static string? ReadNodeString(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<string>(out var text)
            ? text
            : null;

    private static string? ReadString(JsonElement owner, string propertyName)
        => owner.TryGetProperty(propertyName, out var property)
            && property.ValueKind == JsonValueKind.String
                ? property.GetString()
                : null;

    private static int? ReadInt32(JsonElement owner, string propertyName)
    {
        if (!owner.TryGetProperty(propertyName, out var property))
        {
            return null;
        }

        if (property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out var number))
        {
            return number;
        }

        return property.ValueKind == JsonValueKind.String
            && int.TryParse(property.GetString(), out number)
                ? number
                : null;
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
                && long.TryParse(property.GetString(), out integer))
            {
                return integer;
            }
        }

        return null;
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
            throw new ArgumentOutOfRangeException(nameof(request));
        }
    }
}
