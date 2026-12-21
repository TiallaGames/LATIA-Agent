
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Core.Ai.Providers;

public sealed class OpenAiCompatibleAdapter : IAiProviderAdapter
{
    private readonly HttpClient _http;

    public OpenAiCompatibleAdapter(HttpClient http) => _http = http ?? throw new ArgumentNullException(nameof(http));

    public AiProviderKind Kind => AiProviderKind.OpenAiCompatible;

    public AiProviderCapabilities BaseCapabilities =>
        AiProviderCapabilities.Chat | AiProviderCapabilities.Streaming | AiProviderCapabilities.ToolsPromptFallback;

    public async Task<AiProviderValidationResult> ValidateAsync(AiProviderEndpoint endpoint, string? apiKey, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(endpoint.BaseUrl)) return new(false, "Base URL is not set.");
        if (string.IsNullOrWhiteSpace(endpoint.ModelId)) return new(false, "Model id is not set.");
        try
        {
            using var cts = Linked(endpoint, cancellationToken);
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{endpoint.BaseUrl.TrimEnd('/')}/models");
            if (!string.IsNullOrEmpty(apiKey)) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode) return new(true, $"Reachable; /models returned {(int)resp.StatusCode}.");
            var err = AiProviderError.FromHttpStatus((int)resp.StatusCode);
            return new(false, $"Endpoint answered {(int)resp.StatusCode} ({err.Kind}).", err);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        { return new(false, "Cancelled.", AiProviderError.CancelledError()); }
        catch (OperationCanceledException)
        { return new(false, "Timed out.", AiProviderError.TimeoutError()); }
        catch (HttpRequestException)
        { return new(false, "Network failure (host unreachable).", AiProviderError.Network("Host unreachable.")); }
        catch (Exception)
        { return new(false, "Validation failed.", new AiProviderError(AiProviderErrorKind.Unknown, "Validation failed.")); }
    }

    public async Task<AiProviderResponse> CompleteAsync(AiProviderEndpoint endpoint, string? apiKey, AiProviderRequest request, CancellationToken cancellationToken = default)
    {
        if (ToolGuard(endpoint, request) is { } unsupported) return AiProviderResponse.Fail(unsupported);
        if (MediaGuard(endpoint, request) is { } unsupportedMedia) return AiProviderResponse.Fail(unsupportedMedia);
        try
        {
            using var cts = Linked(endpoint, cancellationToken);
            using var httpRequest = BuildRequest(endpoint, apiKey, request, stream: false);
            using var response = await _http.SendAsync(httpRequest, cts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return AiProviderResponse.Fail(await ReadErrorAsync(response, cts.Token).ConfigureAwait(false));

            var json = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string text = "";
            var finish = AiFinishReason.EndOfSequence;
            IReadOnlyList<AiToolCall> toolCalls = Array.Empty<AiToolCall>();
            if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0)
            {
                var first = choices[0];
                if (first.TryGetProperty("message", out var msg))
                {
                    if (msg.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
                        text = content.GetString() ?? "";
                    if (msg.TryGetProperty("tool_calls", out var tcs) && tcs.ValueKind == JsonValueKind.Array)
                        toolCalls = ParseToolCalls(tcs);
                }
                finish = MapFinish(first.TryGetProperty("finish_reason", out var fr) && fr.ValueKind == JsonValueKind.String ? fr.GetString() : null);
            }
            if (toolCalls.Count > 0 && finish == AiFinishReason.EndOfSequence) finish = AiFinishReason.ToolCalls;
            return AiProviderResponse.Ok(text, finish, TryParseUsage(root)) with { ToolCalls = toolCalls };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        { return AiProviderResponse.Fail(AiProviderError.CancelledError()); }
        catch (OperationCanceledException)
        { return AiProviderResponse.Fail(AiProviderError.TimeoutError()); }
        catch (HttpRequestException)
        { return AiProviderResponse.Fail(AiProviderError.Network("Network failure.")); }
        catch (JsonException)
        { return AiProviderResponse.Fail(new AiProviderError(AiProviderErrorKind.InvalidRequest, "Malformed provider response.")); }
        catch (Exception)
        { return AiProviderResponse.Fail(new AiProviderError(AiProviderErrorKind.Unknown, "Provider request failed.")); }
    }

    public async IAsyncEnumerable<AiProviderStreamChunk> StreamAsync(AiProviderEndpoint endpoint, string? apiKey, AiProviderRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (ToolGuard(endpoint, request) is { } unsupported)
        {
            yield return AiProviderStreamChunk.Fail(unsupported);
            yield break;
        }
        if (MediaGuard(endpoint, request) is { } unsupportedMedia)
        {
            yield return AiProviderStreamChunk.Fail(unsupportedMedia);
            yield break;
        }
        using var cts = Linked(endpoint, cancellationToken);

        HttpResponseMessage? response = null;
        AiProviderError? sendError = null;
        try
        {
            using var httpRequest = BuildRequest(endpoint, apiKey, request, stream: true);
            response = await _http.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { sendError = AiProviderError.CancelledError(); }
        catch (OperationCanceledException) { sendError = AiProviderError.TimeoutError(); }
        catch (HttpRequestException) { sendError = AiProviderError.Network("Network failure."); }
        catch (Exception) { sendError = new AiProviderError(AiProviderErrorKind.Unknown, "Provider request failed."); }

        if (sendError is not null || response is null)
        {
            yield return AiProviderStreamChunk.Fail(sendError ?? new AiProviderError(AiProviderErrorKind.Unknown, "No response."));
            yield break;
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                yield return AiProviderStreamChunk.Fail(await ReadErrorAsync(response, cts.Token).ConfigureAwait(false));
                yield break;
            }

            var finish = AiFinishReason.Unknown;
            AiProviderUsage? usage = null;
            var toolAccumulator = new ToolCallAccumulator();

            Stream? stream = null;
            AiProviderError? openError = null;
            try { stream = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false); }
            catch (Exception) { openError = AiProviderError.Network("Stream open failed."); }
            if (openError is not null || stream is null)
            {
                yield return AiProviderStreamChunk.Fail(openError ?? AiProviderError.Network("Stream open failed."));
                yield break;
            }

            await using (stream.ConfigureAwait(false))
            using (var reader = new StreamReader(stream, Encoding.UTF8))
            {
                while (true)
                {
                    string? line = null;
                    AiProviderError? readError = null;
                    try { line = await reader.ReadLineAsync(cts.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { readError = AiProviderError.CancelledError(); }
                    catch (OperationCanceledException) { readError = AiProviderError.TimeoutError(); }
                    catch (Exception) { readError = AiProviderError.Network("Stream read failed."); }

                    if (readError is not null) { yield return AiProviderStreamChunk.Fail(readError); yield break; }
                    if (line is null) break;
                    if (line.Length == 0 || !line.StartsWith("data:", StringComparison.Ordinal)) continue;

                    var data = line.AsSpan(5).Trim().ToString();
                    if (data == "[DONE]") break;
                    if (endpoint.Kind == AiProviderKind.LocalOpenAiCompatible && endpoint.Id.Value == "latia-owned-local" && data.Length > 0)
                        cts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(endpoint.TimeoutSeconds, 5, 600)));

                    var (delta, reasoningDelta, frameFinish, frameUsage) = ParseStreamFrame(data, toolAccumulator);
                    if (frameFinish is { } f) finish = f;
                    if (frameUsage is not null) usage = frameUsage;
                    if (!string.IsNullOrEmpty(reasoningDelta)) yield return AiProviderStreamChunk.Reasoning(reasoningDelta!);
                    if (!string.IsNullOrEmpty(delta)) yield return AiProviderStreamChunk.Delta(delta!);
                }
            }

            var assembled = toolAccumulator.Build();
            if (assembled is { Count: > 0 } && finish is AiFinishReason.Unknown or AiFinishReason.EndOfSequence)
                finish = AiFinishReason.ToolCalls;
            yield return AiProviderStreamChunk.Final(
                finish == AiFinishReason.Unknown ? AiFinishReason.EndOfSequence : finish, usage, assembled);
        }
    }

    private sealed class ToolCallAccumulator
    {
        private sealed class Entry { public string Id = ""; public string Name = ""; public readonly StringBuilder Args = new(); }
        private readonly SortedDictionary<int, Entry> _byIndex = new();

        public void Add(JsonElement toolCallsDelta)
        {
            if (toolCallsDelta.ValueKind != JsonValueKind.Array) return;
            foreach (var tc in toolCallsDelta.EnumerateArray())
            {
                var index = tc.TryGetProperty("index", out var ix) && ix.ValueKind == JsonValueKind.Number && ix.TryGetInt32(out var i) ? i : 0;
                if (!_byIndex.TryGetValue(index, out var entry)) _byIndex[index] = entry = new Entry();
                if (tc.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() is { Length: > 0 } idText)
                    entry.Id = idText;
                if (tc.TryGetProperty("function", out var fn) && fn.ValueKind == JsonValueKind.Object)
                {
                    if (fn.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String && name.GetString() is { Length: > 0 } nameText)
                        entry.Name = nameText;
                    if (fn.TryGetProperty("arguments", out var args) && args.ValueKind == JsonValueKind.String)
                        entry.Args.Append(args.GetString());
                }
            }
        }

        public IReadOnlyList<AiToolCall>? Build()
        {
            if (_byIndex.Count == 0) return null;
            var list = new List<AiToolCall>(_byIndex.Count);
            foreach (var (index, e) in _byIndex)
            {
                if (string.IsNullOrEmpty(e.Name)) continue;
                list.Add(new AiToolCall
                {
                    Id = AiToolCallId.From(e.Id),
                    Function = new AiToolCallFunction(e.Name, e.Args.Length == 0 ? "{}" : e.Args.ToString()),
                    Index = index,
                });
            }
            return list.Count == 0 ? null : list;
        }
    }

    private static IReadOnlyList<AiToolCall> ParseToolCalls(JsonElement array)
    {
        var list = new List<AiToolCall>();
        var index = 0;
        foreach (var tc in array.EnumerateArray())
        {
            if (tc.ValueKind != JsonValueKind.Object || !tc.TryGetProperty("function", out var fn) || fn.ValueKind != JsonValueKind.Object)
                continue;
            var name = fn.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
            if (string.IsNullOrWhiteSpace(name)) continue;
            var args = fn.TryGetProperty("arguments", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() ?? "{}" : "{}";
            var id = tc.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;
            list.Add(new AiToolCall { Id = AiToolCallId.From(id), Function = new AiToolCallFunction(name!, args), Index = index++ });
        }
        return list;
    }

    private static CancellationTokenSource Linked(AiProviderEndpoint endpoint, CancellationToken outer)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(outer);
        var timeout = Math.Clamp(endpoint.TimeoutSeconds, 5, 600);
        cts.CancelAfter(TimeSpan.FromSeconds(timeout));
        return cts;
    }

    private static AiProviderCapabilities EffectiveCapabilities(AiProviderEndpoint endpoint) =>
        (AiProviderCapabilities.Chat | AiProviderCapabilities.Streaming | AiProviderCapabilities.ToolsPromptFallback)
        | endpoint.CapabilityOverrides;

    private static AiProviderError? ToolGuard(AiProviderEndpoint endpoint, AiProviderRequest request)
    {
        if (request.Tools is not { Count: > 0 }) return null;
        var caps = EffectiveCapabilities(endpoint);
        var decision = AiToolCallNegotiator.Negotiate(request.ToolCallMode,
            caps.HasFlag(AiProviderCapabilities.ToolsNative), caps.HasFlag(AiProviderCapabilities.ToolsPromptFallback));
        return decision == AiToolPathDecision.Unsupported
            ? new AiProviderError(AiProviderErrorKind.UnsupportedCapability,
                $"Endpoint '{endpoint.Id}' does not support native tool calls (mode {request.ToolCallMode}).")
            : null;
    }

    private static AiProviderError? MediaGuard(AiProviderEndpoint endpoint, AiProviderRequest request)
    {
        var caps = EffectiveCapabilities(endpoint);
        foreach (var m in request.Messages)
        {
            if (m.ContentParts is not { Count: > 0 }) continue;
            foreach (var part in m.ContentParts)
            {
                switch (part)
                {
                    case AiImagePart when !caps.HasFlag(AiProviderCapabilities.Vision):
                    case AiScreenshotPart when !caps.HasFlag(AiProviderCapabilities.Vision):
                        return new AiProviderError(AiProviderErrorKind.UnsupportedCapability,
                            $"Endpoint '{endpoint.Id}' does not declare the Vision capability required for image content.");
                    case AiAudioPart when !caps.HasFlag(AiProviderCapabilities.Audio):
                        return new AiProviderError(AiProviderErrorKind.UnsupportedCapability,
                            $"Endpoint '{endpoint.Id}' does not declare the Audio capability required for audio content.");
                    case AiImagePart artImg when artImg.Media.IsArtifact:
                    case AiScreenshotPart:
                    case AiAudioPart:
                    case AiFilePart:
                        return new AiProviderError(AiProviderErrorKind.UnsupportedCapability,
                            "Artifact-ref media resolution is pending — only url-based image parts map natively in v1.");
                }
            }
        }
        return null;
    }

    private static bool ShouldSendNativeTools(AiProviderEndpoint endpoint, AiProviderRequest request)
    {
        if (request.Tools is not { Count: > 0 } || request.ToolCallMode == AiToolCallMode.Disabled) return false;
        var caps = EffectiveCapabilities(endpoint);
        return AiToolCallNegotiator.Negotiate(request.ToolCallMode,
            caps.HasFlag(AiProviderCapabilities.ToolsNative), caps.HasFlag(AiProviderCapabilities.ToolsPromptFallback))
            == AiToolPathDecision.Native;
    }

    private static HttpRequestMessage BuildRequest(AiProviderEndpoint endpoint, string? apiKey, AiProviderRequest request, bool stream)
    {
        var messages = new List<Dictionary<string, object?>>();
        if (!string.IsNullOrWhiteSpace(request.SystemPrompt) &&
            (request.Messages.Count == 0 || request.Messages[0].Role != ChatRole.System))
            messages.Add(new Dictionary<string, object?> { ["role"] = "system", ["content"] = request.SystemPrompt });

        var visionCapable = EffectiveCapabilities(endpoint).HasFlag(AiProviderCapabilities.Vision);
        foreach (var m in request.Messages)
        {
            object? content = m.Content;
            if (visionCapable && m.ContentParts is { Count: > 0 } &&
                m.ContentParts.Any(p => p is AiImagePart { Media.IsArtifact: false }))
            {
                var array = new List<object>();
                if (!string.IsNullOrEmpty(m.Content))
                    array.Add(new Dictionary<string, object?> { ["type"] = "text", ["text"] = m.Content });
                foreach (var part in m.ContentParts)
                    if (part is AiImagePart { Media.IsArtifact: false } img && img.Media.Url.Length > 0)
                        array.Add(new Dictionary<string, object?>
                        { ["type"] = "image_url", ["image_url"] = new Dictionary<string, object?> { ["url"] = img.Media.Url } });
                content = array;
            }

            var dict = new Dictionary<string, object?> { ["role"] = m.Role.ToWireRole(), ["content"] = content };
            if (m.Role == ChatRole.Tool && !string.IsNullOrEmpty(m.ToolCallId))
                dict["tool_call_id"] = m.ToolCallId;
            if (m.Role == ChatRole.Assistant && m.ToolCalls is { Count: > 0 })
                dict["tool_calls"] = m.ToolCalls.Select(tc => (object)new Dictionary<string, object?>
                {
                    ["id"] = tc.Id.Value,
                    ["type"] = "function",
                    ["function"] = new Dictionary<string, object?> { ["name"] = tc.Function.Name, ["arguments"] = tc.Function.ArgumentsJson },
                }).ToList();
            messages.Add(dict);
        }

        if (request.ToolResults is { Count: > 0 })
            foreach (var tr in request.ToolResults)
                messages.Add(new Dictionary<string, object?>
                { ["role"] = "tool", ["content"] = tr.Content, ["tool_call_id"] = tr.ToolCallId.Value });

        var s = request.Sampling;
        var payload = new Dictionary<string, object?>
        {
            ["model"] = string.IsNullOrWhiteSpace(request.ModelOverride) ? endpoint.ModelId : request.ModelOverride,
            ["messages"] = messages,
            ["stream"] = stream,
            ["temperature"] = s.Temperature,
            ["top_p"] = s.TopP,
        };
        if (endpoint.Kind == AiProviderKind.LocalOpenAiCompatible && endpoint.Id.Value == "latia-owned-local")
        {
            payload["cache_prompt"] = true;
            if (request.LocalThinking is bool thinking)
                payload["chat_template_kwargs"] = new { enable_thinking = thinking, reasoning_effort = request.LocalReasoningEffort ?? (thinking ? "high" : "off") };
        }
        if (s.MaxTokens > 0) payload["max_tokens"] = s.MaxTokens;
        if (s.StopSequences is { Count: > 0 }) payload["stop"] = s.StopSequences;

        if (ShouldSendNativeTools(endpoint, request))
        {
            payload["tools"] = request.Tools!.Select(t => (object)new Dictionary<string, object?>
            {
                ["type"] = "function",
                ["function"] = new Dictionary<string, object?>
                {
                    ["name"] = t.Name,
                    ["description"] = t.Description,
                    ["parameters"] = JsonSerializer.Deserialize<JsonElement>(
                        string.IsNullOrWhiteSpace(t.ParametersJsonSchema) ? "{}" : t.ParametersJsonSchema),
                },
            }).ToList();

            if (request.ToolChoice is { } choice)
                payload["tool_choice"] = choice.Mode switch
                {
                    AiToolChoiceMode.None => "none",
                    AiToolChoiceMode.Required => "required",
                    AiToolChoiceMode.Specific when !string.IsNullOrEmpty(choice.ToolName) => (object)new Dictionary<string, object?>
                    { ["type"] = "function", ["function"] = new Dictionary<string, object?> { ["name"] = choice.ToolName } },
                    _ => "auto",
                };
        }

        if (!string.IsNullOrEmpty(request.ResponseFormat) && EffectiveCapabilities(endpoint).HasFlag(AiProviderCapabilities.JsonMode))
            payload["response_format"] = new Dictionary<string, object?> { ["type"] = request.ResponseFormat };

        var httpRequest = new HttpRequestMessage(HttpMethod.Post, $"{endpoint.BaseUrl.TrimEnd('/')}/chat/completions")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrEmpty(apiKey))
            httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        if (stream)
            httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        return httpRequest;
    }

    private static (string? Delta, string? ReasoningDelta, AiFinishReason? Finish, AiProviderUsage? Usage) ParseStreamFrame(string json, ToolCallAccumulator toolAccumulator)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string? delta = null;
            string? reasoningDelta = null;
            AiFinishReason? finish = null;
            if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0)
            {
                var first = choices[0];
                if (first.TryGetProperty("delta", out var d) && d.ValueKind == JsonValueKind.Object)
                {
                    if (d.TryGetProperty("reasoning_content", out var rc) && rc.ValueKind == JsonValueKind.String)
                        reasoningDelta = rc.GetString();
                    else if (d.TryGetProperty("reasoning", out var r) && r.ValueKind == JsonValueKind.String)
                        reasoningDelta = r.GetString();
                    if (d.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String)
                        delta = c.GetString();
                    if (d.TryGetProperty("tool_calls", out var tcs))
                        toolAccumulator.Add(tcs);
                }
                if (first.TryGetProperty("finish_reason", out var fr) && fr.ValueKind == JsonValueKind.String)
                    finish = MapFinish(fr.GetString());
            }
            return (delta, reasoningDelta, finish, TryParseUsage(root));
        }
        catch (JsonException) { return (null, null, null, null); }
    }

    private static AiProviderUsage? TryParseUsage(JsonElement root)
    {
        if (!root.TryGetProperty("usage", out var u) || u.ValueKind != JsonValueKind.Object) return null;
        int Get(string name) => u.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : 0;
        var total = Get("total_tokens");
        var prompt = Get("prompt_tokens");
        var completion = Get("completion_tokens");
        return total == 0 && prompt == 0 && completion == 0 ? null : new AiProviderUsage(prompt, completion, total == 0 ? prompt + completion : total);
    }

    private static AiFinishReason MapFinish(string? finishReason) => finishReason switch
    {
        "stop" => AiFinishReason.EndOfSequence,
        "length" => AiFinishReason.LengthLimit,
        "tool_calls" => AiFinishReason.ToolCalls,
        "content_filter" => AiFinishReason.ContentFilter,
        null or "" => AiFinishReason.Unknown,
        _ => AiFinishReason.EndOfSequence,
    };

    private static async Task<AiProviderError> ReadErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        string? code = null;
        try
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var e))
            {
                if (e.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String) code = c.GetString();
                else if (e.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String) code = t.GetString();
            }
        }
        catch {                                }

        var status = (int)response.StatusCode;
        var err = AiProviderError.FromHttpStatus(status, code);
        if (code is not null && code.Contains("content", StringComparison.OrdinalIgnoreCase) && code.Contains("policy", StringComparison.OrdinalIgnoreCase))
            err = new AiProviderError(AiProviderErrorKind.ContentRefusal, $"HTTP {status}: {code}", status);
        return err;
    }
}
