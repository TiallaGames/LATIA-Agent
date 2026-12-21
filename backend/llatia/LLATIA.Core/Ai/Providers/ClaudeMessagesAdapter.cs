
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Core.Ai.Providers;

public sealed class ClaudeMessagesAdapter : IAiProviderAdapter
{
    private const string AnthropicVersion = "2023-06-01";
    private const AiProviderCapabilities ClaudeBaseCapabilities =
        AiProviderCapabilities.Chat
        | AiProviderCapabilities.Streaming
        | AiProviderCapabilities.ToolsNative
        | AiProviderCapabilities.NativeSystemPrompt
        | AiProviderCapabilities.NativeToolMessages
        | AiProviderCapabilities.UsageReporting
        | AiProviderCapabilities.LongContext;

    private readonly HttpClient _http;

    public ClaudeMessagesAdapter(HttpClient http) => _http = http ?? throw new ArgumentNullException(nameof(http));

    public AiProviderKind Kind => AiProviderKind.ClaudeNative;

    public AiProviderCapabilities BaseCapabilities => ClaudeBaseCapabilities;

    public async Task<AiProviderValidationResult> ValidateAsync(
        AiProviderEndpoint endpoint, string? apiKey, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(endpoint.BaseUrl)) return new(false, "Base URL is not set.");
        if (string.IsNullOrWhiteSpace(endpoint.ModelId)) return new(false, "Model id is not set.");
        if (string.IsNullOrWhiteSpace(apiKey)) return new(false, "API key is not stored.", new AiProviderError(AiProviderErrorKind.AuthFailure, "API key is not stored."));

        try
        {
            using var cts = Linked(endpoint, cancellationToken);
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{endpoint.BaseUrl.TrimEnd('/')}/models");
            AddHeaders(req, apiKey);
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode) return new(true, $"Reachable; /models returned {(int)resp.StatusCode}.");
            var err = await ReadErrorAsync(resp, cts.Token).ConfigureAwait(false);
            return new(false, $"Endpoint answered {(int)resp.StatusCode} ({err.Kind}).", err);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        { return new(false, "Cancelled.", AiProviderError.CancelledError()); }
        catch (OperationCanceledException)
        { return new(false, "Timed out.", AiProviderError.TimeoutError()); }
        catch (HttpRequestException)
        { return new(false, "Network failure (host unreachable).", AiProviderError.Network("Host unreachable.")); }
        catch
        { return new(false, "Validation failed.", new AiProviderError(AiProviderErrorKind.Unknown, "Validation failed.")); }
    }

    public async Task<AiProviderResponse> CompleteAsync(
        AiProviderEndpoint endpoint, string? apiKey, AiProviderRequest request, CancellationToken cancellationToken = default)
    {
        if (Guard(endpoint, apiKey, request) is { } error) return AiProviderResponse.Fail(error);
        try
        {
            using var cts = Linked(endpoint, cancellationToken);
            using var httpRequest = BuildRequest(endpoint, apiKey, request, stream: false);
            using var response = await _http.SendAsync(httpRequest, cts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return AiProviderResponse.Fail(await ReadErrorAsync(response, cts.Token).ConfigureAwait(false));

            var json = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var parsed = ParseMessage(doc.RootElement);
            return AiProviderResponse.Ok(parsed.Text, parsed.Finish, parsed.Usage) with { ToolCalls = parsed.ToolCalls };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        { return AiProviderResponse.Fail(AiProviderError.CancelledError()); }
        catch (OperationCanceledException)
        { return AiProviderResponse.Fail(AiProviderError.TimeoutError()); }
        catch (HttpRequestException)
        { return AiProviderResponse.Fail(AiProviderError.Network("Network failure.")); }
        catch (JsonException)
        { return AiProviderResponse.Fail(new AiProviderError(AiProviderErrorKind.InvalidRequest, "Malformed provider response.")); }
        catch
        { return AiProviderResponse.Fail(new AiProviderError(AiProviderErrorKind.Unknown, "Provider request failed.")); }
    }

    public async IAsyncEnumerable<AiProviderStreamChunk> StreamAsync(
        AiProviderEndpoint endpoint, string? apiKey, AiProviderRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (Guard(endpoint, apiKey, request) is { } error)
        {
            yield return AiProviderStreamChunk.Fail(error);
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
        catch { sendError = new AiProviderError(AiProviderErrorKind.Unknown, "Provider request failed."); }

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

            Stream? stream = null;
            AiProviderError? openError = null;
            try { stream = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false); }
            catch { openError = AiProviderError.Network("Stream open failed."); }
            if (openError is not null || stream is null)
            {
                yield return AiProviderStreamChunk.Fail(openError ?? AiProviderError.Network("Stream open failed."));
                yield break;
            }

            var finish = AiFinishReason.Unknown;
            AiProviderUsage? usage = null;
            var tools = new ClaudeToolAccumulator();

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
                    catch { readError = AiProviderError.Network("Stream read failed."); }

                    if (readError is not null) { yield return AiProviderStreamChunk.Fail(readError); yield break; }
                    if (line is null) break;
                    if (line.Length == 0 || !line.StartsWith("data:", StringComparison.Ordinal)) continue;

                    var data = line.AsSpan(5).Trim().ToString();
                    if (data.Length == 0 || data == "[DONE]") continue;

                    var frame = ParseStreamFrame(data, tools);
                    if (frame.Error is not null) { yield return AiProviderStreamChunk.Fail(frame.Error); yield break; }
                    if (frame.Finish is { } f) finish = f;
                    if (frame.Usage is not null) usage = frame.Usage;
                    if (!string.IsNullOrEmpty(frame.TextDelta)) yield return AiProviderStreamChunk.Delta(frame.TextDelta);
                }
            }

            var toolCalls = tools.Build();
            if (toolCalls is { Count: > 0 } && finish is AiFinishReason.Unknown or AiFinishReason.EndOfSequence)
                finish = AiFinishReason.ToolCalls;
            yield return AiProviderStreamChunk.Final(
                finish == AiFinishReason.Unknown ? AiFinishReason.EndOfSequence : finish, usage, toolCalls);
        }
    }

    private static AiProviderError? Guard(AiProviderEndpoint endpoint, string? apiKey, AiProviderRequest request)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            return new AiProviderError(AiProviderErrorKind.AuthFailure, "API key is not stored.");

        if (request.Tools is { Count: > 0 })
        {
            var caps = EffectiveCapabilities(endpoint);
            var decision = AiToolCallNegotiator.Negotiate(request.ToolCallMode,
                caps.HasFlag(AiProviderCapabilities.ToolsNative), caps.HasFlag(AiProviderCapabilities.ToolsPromptFallback));
            if (decision == AiToolPathDecision.Unsupported)
                return new AiProviderError(AiProviderErrorKind.UnsupportedCapability,
                    $"Endpoint '{endpoint.Id}' does not support native tool calls (mode {request.ToolCallMode}).");
        }

        var caps2 = EffectiveCapabilities(endpoint);
        foreach (var m in request.Messages)
        {
            if (m.ContentParts is not { Count: > 0 }) continue;
            foreach (var part in m.ContentParts)
            {
                switch (part)
                {
                    case AiImagePart when !caps2.HasFlag(AiProviderCapabilities.Vision):
                    case AiScreenshotPart when !caps2.HasFlag(AiProviderCapabilities.Vision):
                        return new AiProviderError(AiProviderErrorKind.UnsupportedCapability,
                            $"Endpoint '{endpoint.Id}' does not declare the Vision capability required for image content.");
                    case AiAudioPart when !caps2.HasFlag(AiProviderCapabilities.Audio):
                        return new AiProviderError(AiProviderErrorKind.UnsupportedCapability,
                            $"Endpoint '{endpoint.Id}' does not declare the Audio capability required for audio content.");
                    case AiImagePart { Media.IsArtifact: true }:
                    case AiScreenshotPart:
                    case AiAudioPart:
                    case AiFilePart:
                        return new AiProviderError(AiProviderErrorKind.UnsupportedCapability,
                            "Artifact-ref media resolution is pending; only url-based image parts map natively in v1.");
                }
            }
        }

        return null;
    }

    private static HttpRequestMessage BuildRequest(AiProviderEndpoint endpoint, string? apiKey, AiProviderRequest request, bool stream)
    {
        var system = BuildSystem(request);
        var messages = BuildMessages(endpoint, request);
        var s = request.Sampling;
        var payload = new Dictionary<string, object?>
        {
            ["model"] = string.IsNullOrWhiteSpace(request.ModelOverride) ? endpoint.ModelId : request.ModelOverride,
            ["max_tokens"] = Math.Max(1, s.MaxTokens),
            ["messages"] = messages,
            ["stream"] = stream,
        };
        if (!string.IsNullOrWhiteSpace(system)) payload["system"] = system;
        payload["temperature"] = s.Temperature;
        payload["top_p"] = s.TopP;
        if (s.StopSequences is { Count: > 0 }) payload["stop_sequences"] = s.StopSequences;

        if (ShouldSendNativeTools(endpoint, request))
        {
            payload["tools"] = request.Tools!.Select(t => (object)new Dictionary<string, object?>
            {
                ["name"] = t.Name,
                ["description"] = t.Description,
                ["input_schema"] = JsonSerializer.Deserialize<JsonElement>(
                    string.IsNullOrWhiteSpace(t.ParametersJsonSchema) ? "{}" : t.ParametersJsonSchema),
            }).ToList();

            if (request.ToolChoice is { } choice)
                payload["tool_choice"] = choice.Mode switch
                {
                    AiToolChoiceMode.None => new Dictionary<string, object?> { ["type"] = "none" },
                    AiToolChoiceMode.Required => new Dictionary<string, object?> { ["type"] = "any" },
                    AiToolChoiceMode.Specific when !string.IsNullOrEmpty(choice.ToolName)
                        => new Dictionary<string, object?> { ["type"] = "tool", ["name"] = choice.ToolName },
                    _ => new Dictionary<string, object?> { ["type"] = "auto" },
                };
        }

        var httpRequest = new HttpRequestMessage(HttpMethod.Post, $"{endpoint.BaseUrl.TrimEnd('/')}/messages")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        AddHeaders(httpRequest, apiKey);
        if (stream) httpRequest.Headers.Accept.ParseAdd("text/event-stream");
        return httpRequest;
    }

    private static string BuildSystem(AiProviderRequest request)
    {
        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(request.SystemPrompt)) lines.Add(request.SystemPrompt!);
        foreach (var m in request.Messages)
            if (m.Role == ChatRole.System && !string.IsNullOrWhiteSpace(m.Content))
                lines.Add(m.Content);
        return string.Join("\n\n", lines);
    }

    private static List<Dictionary<string, object?>> BuildMessages(AiProviderEndpoint endpoint, AiProviderRequest request)
    {
        var list = new List<Dictionary<string, object?>>();
        foreach (var m in request.Messages)
        {
            if (m.Role == ChatRole.System) continue;
            if (m.Role == ChatRole.Tool)
            {
                list.Add(new Dictionary<string, object?>
                {
                    ["role"] = "user",
                    ["content"] = new List<object>
                    {
                        new Dictionary<string, object?>
                        {
                            ["type"] = "tool_result",
                            ["tool_use_id"] = string.IsNullOrWhiteSpace(m.ToolCallId) ? AiToolCallId.New().Value : m.ToolCallId,
                            ["content"] = m.Content ?? "",
                        }
                    }
                });
                continue;
            }

            list.Add(new Dictionary<string, object?>
            {
                ["role"] = m.Role == ChatRole.Assistant ? "assistant" : "user",
                ["content"] = BuildContentBlocks(endpoint, m),
            });
        }

        if (request.ToolResults is { Count: > 0 })
        {
            list.Add(new Dictionary<string, object?>
            {
                ["role"] = "user",
                ["content"] = request.ToolResults.Select(tr => (object)new Dictionary<string, object?>
                {
                    ["type"] = "tool_result",
                    ["tool_use_id"] = tr.ToolCallId.Value,
                    ["content"] = tr.Content,
                    ["is_error"] = tr.IsError,
                }).ToList(),
            });
        }

        if (list.Count == 0)
            list.Add(new Dictionary<string, object?> { ["role"] = "user", ["content"] = new[] { new Dictionary<string, object?> { ["type"] = "text", ["text"] = "" } } });
        return list;
    }

    private static List<object> BuildContentBlocks(AiProviderEndpoint endpoint, ChatMessage m)
    {
        var blocks = new List<object>();
        var visionCapable = EffectiveCapabilities(endpoint).HasFlag(AiProviderCapabilities.Vision);

        if (!string.IsNullOrEmpty(m.Content))
            blocks.Add(new Dictionary<string, object?> { ["type"] = "text", ["text"] = m.Content });

        if (visionCapable && m.Role == ChatRole.User && m.ContentParts is { Count: > 0 })
        {
            foreach (var part in m.ContentParts)
            {
                if (part is AiTextPart txt && !string.IsNullOrEmpty(txt.Text))
                    blocks.Add(new Dictionary<string, object?> { ["type"] = "text", ["text"] = txt.Text });
                else if (part is AiImagePart { Media.IsArtifact: false } img && img.Media.Url.Length > 0)
                    blocks.Add(new Dictionary<string, object?>
                    {
                        ["type"] = "image",
                        ["source"] = new Dictionary<string, object?> { ["type"] = "url", ["url"] = img.Media.Url },
                    });
            }
        }

        if (m.Role == ChatRole.Assistant && m.ToolCalls is { Count: > 0 })
        {
            foreach (var tc in m.ToolCalls)
                blocks.Add(new Dictionary<string, object?>
                {
                    ["type"] = "tool_use",
                    ["id"] = tc.Id.Value,
                    ["name"] = tc.Function.Name,
                    ["input"] = ParseObjectOrEmpty(tc.Function.ArgumentsJson),
                });
        }

        if (blocks.Count == 0)
            blocks.Add(new Dictionary<string, object?> { ["type"] = "text", ["text"] = "" });
        return blocks;
    }

    private static JsonElement ParseObjectOrEmpty(string? json)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                ? doc.RootElement.Clone()
                : JsonDocument.Parse("{}").RootElement.Clone();
        }
        catch { return JsonDocument.Parse("{}").RootElement.Clone(); }
    }

    private static bool ShouldSendNativeTools(AiProviderEndpoint endpoint, AiProviderRequest request)
    {
        if (request.Tools is not { Count: > 0 } || request.ToolCallMode == AiToolCallMode.Disabled) return false;
        var caps = EffectiveCapabilities(endpoint);
        return AiToolCallNegotiator.Negotiate(request.ToolCallMode,
            caps.HasFlag(AiProviderCapabilities.ToolsNative), caps.HasFlag(AiProviderCapabilities.ToolsPromptFallback))
            == AiToolPathDecision.Native;
    }

    private static (string Text, IReadOnlyList<AiToolCall> ToolCalls, AiFinishReason Finish, AiProviderUsage? Usage) ParseMessage(JsonElement root)
    {
        var text = new StringBuilder();
        var tools = new List<AiToolCall>();
        var index = 0;
        if (root.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in content.EnumerateArray())
            {
                var type = block.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : "";
                if (type == "text" && block.TryGetProperty("text", out var tx) && tx.ValueKind == JsonValueKind.String)
                    text.Append(tx.GetString());
                else if (type == "tool_use")
                    AddToolCall(tools, block, index++);
            }
        }

        var stop = root.TryGetProperty("stop_reason", out var sr) && sr.ValueKind == JsonValueKind.String ? sr.GetString() : null;
        var finish = MapStopReason(stop);
        if (tools.Count > 0 && finish == AiFinishReason.EndOfSequence) finish = AiFinishReason.ToolCalls;
        return (text.ToString(), tools, finish, TryParseUsage(root));
    }

    private static void AddToolCall(List<AiToolCall> list, JsonElement block, int index)
    {
        var name = block.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
        if (string.IsNullOrWhiteSpace(name)) return;
        var id = block.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.String ? i.GetString() : null;
        var args = block.TryGetProperty("input", out var input) ? input.GetRawText() : "{}";
        list.Add(new AiToolCall { Id = AiToolCallId.From(id), Function = new AiToolCallFunction(name!, args), Index = index });
    }

    private sealed class ClaudeToolAccumulator
    {
        private sealed class Entry { public string Id = ""; public string Name = ""; public readonly StringBuilder Args = new(); }
        private readonly SortedDictionary<int, Entry> _entries = new();

        public void Start(int index, string id, string name)
        {
            if (!_entries.TryGetValue(index, out var e)) _entries[index] = e = new Entry();
            e.Id = id; e.Name = name;
        }

        public void Append(int index, string partialJson)
        {
            if (!_entries.TryGetValue(index, out var e)) _entries[index] = e = new Entry();
            e.Args.Append(partialJson);
        }

        public IReadOnlyList<AiToolCall>? Build()
        {
            if (_entries.Count == 0) return null;
            var list = new List<AiToolCall>();
            foreach (var (index, e) in _entries)
            {
                if (string.IsNullOrWhiteSpace(e.Name)) continue;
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

    private sealed record StreamFrame(string? TextDelta, AiFinishReason? Finish, AiProviderUsage? Usage, AiProviderError? Error);

    private static StreamFrame ParseStreamFrame(string json, ClaudeToolAccumulator tools)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var type = root.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : "";
            switch (type)
            {
                case "message_start":
                    return new(null, null, TryParseUsage(root.TryGetProperty("message", out var msg) ? msg : root), null);
                case "content_block_start":
                    if (root.TryGetProperty("index", out var si) && si.TryGetInt32(out var sIndex) &&
                        root.TryGetProperty("content_block", out var cb) &&
                        cb.TryGetProperty("type", out var bt) && bt.GetString() == "tool_use")
                    {
                        var id = cb.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() ?? "" : "";
                        var name = cb.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String ? nameEl.GetString() ?? "" : "";
                        tools.Start(sIndex, id, name);
                    }
                    return new(null, null, null, null);
                case "content_block_delta":
                    var index = root.TryGetProperty("index", out var ix) && ix.TryGetInt32(out var got) ? got : 0;
                    if (root.TryGetProperty("delta", out var d))
                    {
                        var deltaType = d.TryGetProperty("type", out var dt) && dt.ValueKind == JsonValueKind.String ? dt.GetString() : "";
                        if (deltaType == "text_delta" && d.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
                            return new(txt.GetString(), null, null, null);
                        if (deltaType == "input_json_delta" && d.TryGetProperty("partial_json", out var pj) && pj.ValueKind == JsonValueKind.String)
                            tools.Append(index, pj.GetString() ?? "");
                    }
                    return new(null, null, null, null);
                case "message_delta":
                    var finish = root.TryGetProperty("delta", out var md) &&
                                 md.TryGetProperty("stop_reason", out var stop) &&
                                 stop.ValueKind == JsonValueKind.String
                        ? MapStopReason(stop.GetString())
                        : (AiFinishReason?)null;
                    return new(null, finish, TryParseUsage(root), null);
                case "error":
                    return new(null, AiFinishReason.Error, null, ParseError(root));
                default:
                    return new(null, null, null, null);
            }
        }
        catch (JsonException) { return new(null, null, null, null); }
    }

    private static AiProviderUsage? TryParseUsage(JsonElement root)
    {
        if (!root.TryGetProperty("usage", out var u) || u.ValueKind != JsonValueKind.Object) return null;
        int Get(string name) => u.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : 0;
        var input = Get("input_tokens")
                    + Get("cache_creation_input_tokens")
                    + Get("cache_read_input_tokens");
        var output = Get("output_tokens");
        if (input == 0 && output == 0) return null;
        return new AiProviderUsage(input, output, input + output);
    }

    private static AiFinishReason MapStopReason(string? stopReason) => stopReason switch
    {
        "end_turn" => AiFinishReason.EndOfSequence,
        "stop_sequence" => AiFinishReason.StopSequence,
        "max_tokens" => AiFinishReason.LengthLimit,
        "tool_use" => AiFinishReason.ToolCalls,
        "refusal" => AiFinishReason.ContentFilter,
        null or "" => AiFinishReason.Unknown,
        _ => AiFinishReason.EndOfSequence,
    };

    private static CancellationTokenSource Linked(AiProviderEndpoint endpoint, CancellationToken outer)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(outer);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(endpoint.TimeoutSeconds, 5, 600)));
        return cts;
    }

    private static AiProviderCapabilities EffectiveCapabilities(AiProviderEndpoint endpoint) =>
        ClaudeBaseCapabilities | endpoint.CapabilityOverrides;

    private static void AddHeaders(HttpRequestMessage req, string? apiKey)
    {
        req.Headers.TryAddWithoutValidation("anthropic-version", AnthropicVersion);
        if (!string.IsNullOrWhiteSpace(apiKey))
            req.Headers.TryAddWithoutValidation("x-api-key", apiKey);
    }

    private static async Task<AiProviderError> ReadErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        string? code = null;
        try
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            code = ParseErrorCode(doc.RootElement);
        }
        catch { }
        return AiProviderError.FromHttpStatus((int)response.StatusCode, code);
    }

    private static AiProviderError ParseError(JsonElement root)
    {
        var code = ParseErrorCode(root);
        return new AiProviderError(AiProviderErrorKind.ProviderUnavailable, string.IsNullOrWhiteSpace(code) ? "Provider stream error." : code!, Retryable: true);
    }

    private static string? ParseErrorCode(JsonElement root)
    {
        if (root.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.Object)
        {
            if (e.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String) return t.GetString();
            if (e.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String) return c.GetString();
        }
        return root.TryGetProperty("type", out var rt) && rt.ValueKind == JsonValueKind.String ? rt.GetString() : null;
    }
}
