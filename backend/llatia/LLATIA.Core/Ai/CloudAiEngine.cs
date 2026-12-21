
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

namespace LLATIA.Core.Ai;

public sealed record CloudEngineOptions
{
    public required string BaseUrl { get; init; }

    public required string ApiKey { get; init; }

    public required string Model { get; init; }

    public string? Organization { get; init; }

    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(2);
}

public sealed class CloudAiEngine : IAiEngine
{
    private readonly CloudEngineOptions _options;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private volatile bool _ready;

    public CloudAiEngine(CloudEngineOptions options, HttpClient? http = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        if (http is null)
        {
            _http = new HttpClient { Timeout = options.Timeout };
            _ownsHttp = true;
        }
        else
        {
            _http = http;
            _ownsHttp = false;
        }
    }

    public AiEngineKind Kind => AiEngineKind.Cloud;
    public string ModelId => _options.Model;
    public bool IsReady => _ready;
    public AiFinishReason LastFinishReason { get; private set; } = AiFinishReason.Unknown;

    public Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey)) throw new InvalidOperationException("API key is required.");
        if (string.IsNullOrWhiteSpace(_options.BaseUrl)) throw new InvalidOperationException("BaseUrl is required.");
        if (string.IsNullOrWhiteSpace(_options.Model)) throw new InvalidOperationException("Model is required.");
        _ready = true;
        return Task.CompletedTask;
    }

    public async IAsyncEnumerable<string> InferStreamAsync(
        AiChatRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (!_ready) throw new InvalidOperationException("Engine not initialized. Call InitializeAsync first.");

        LastFinishReason = AiFinishReason.Unknown;

        using var httpRequest = BuildRequest(request);

        using var response = await _http
            .SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            var error = await SafeReadAsync(response, cancellationToken).ConfigureAwait(false);
            LastFinishReason = AiFinishReason.Error;
            throw new HttpRequestException($"Cloud inference failed ({(int)response.StatusCode} {response.StatusCode}): {error}");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        string? line;
        while ((line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false)) is not null)
        {
            if (line.Length == 0 || !line.StartsWith("data:", StringComparison.Ordinal))
                continue;

            var data = line.AsSpan(5).Trim().ToString();
            if (data == "[DONE]") { LastFinishReason = AiFinishReason.EndOfSequence; yield break; }

            var token = TryExtractDelta(data);
            if (!string.IsNullOrEmpty(token)) yield return token!;
        }

        LastFinishReason = AiFinishReason.EndOfSequence;
    }

    private HttpRequestMessage BuildRequest(AiChatRequest request)
    {
        var messages = request.Messages
            .WithSystemPrompt(request.SystemPrompt)
            .Select(m => new Dictionary<string, string> { ["role"] = m.Role.ToWireRole(), ["content"] = m.Content })
            .ToList();

        var s = request.Sampling;
        var payload = new Dictionary<string, object?>
        {
            ["model"] = _options.Model,
            ["messages"] = messages,
            ["stream"] = true,
            ["temperature"] = s.Temperature,
            ["top_p"] = s.TopP,
        };
        if (s.MaxTokens > 0) payload["max_tokens"] = s.MaxTokens;
        if (s.StopSequences is { Count: > 0 }) payload["stop"] = s.StopSequences;

        var json = JsonSerializer.Serialize(payload);

        var httpRequest = new HttpRequestMessage(HttpMethod.Post, $"{_options.BaseUrl.TrimEnd('/')}/chat/completions")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey);
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (!string.IsNullOrWhiteSpace(_options.Organization))
            httpRequest.Headers.TryAddWithoutValidation("OpenAI-Organization", _options.Organization);

        return httpRequest;
    }

    private static string? TryExtractDelta(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("choices", out var choices) ||
                choices.ValueKind != JsonValueKind.Array ||
                choices.GetArrayLength() == 0)
                return null;

            var first = choices[0];
            if (first.TryGetProperty("delta", out var delta) &&
                delta.TryGetProperty("content", out var content) &&
                content.ValueKind == JsonValueKind.String)
                return content.GetString();

            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task<string> SafeReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try { return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false); }
        catch { return "<no body>"; }
    }

    public ValueTask DisposeAsync()
    {
        if (_ownsHttp) _http.Dispose();
        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }
}
