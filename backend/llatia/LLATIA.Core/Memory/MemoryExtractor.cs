
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Ai;
using LLATIA.Core.Memory.Prompts;

namespace LLATIA.Core.Memory;

public sealed class MemoryExtractor : IMemoryExtractor
{
    private readonly IAiEngine _engine;
    private readonly MemoryExtractionOptions _options;
    private readonly IMemoryPromptLibrary? _prompts;

    public MemoryExtractor(IAiEngine engine, MemoryExtractionOptions? options = null,
        IMemoryPromptLibrary? promptLibrary = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _options = options ?? new MemoryExtractionOptions();
        _prompts = promptLibrary;
    }

    public async Task<IReadOnlyList<ExtractedMemory>> ExtractAsync(
        IReadOnlyList<ChatMessage> recentTurns, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(recentTurns);
        if (recentTurns.Count == 0) return Array.Empty<ExtractedMemory>();

        var request = BuildRequest(recentTurns);
        var raw = await CompleteWithRetryAsync(request, cancellationToken).ConfigureAwait(false);
        return ParseResponse(raw);
    }

    private AiChatRequest BuildRequest(IReadOnlyList<ChatMessage> turns)
    {
        var sampling = new AiSamplingOptions { Temperature = _options.Temperature, TopP = 0.9f, MaxTokens = _options.MaxTokens };

        if (_prompts is not null && _prompts.IsAvailable(MemoryPromptId.Extractor))
        {
            var rendered = _prompts.TryRender(MemoryPromptId.Extractor, new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["current_date"] = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["transcript"] = BuildTranscript(turns),
                ["existing_memory_summary_json"] = "[]",
                ["source_metadata_json"] = "{\"source\":\"chat\"}",
                ["policy_summary_json"] = "{\"allowSensitive\":false,\"storeSecrets\":false}",
            });

            if (!string.IsNullOrEmpty(rendered))
                return new AiChatRequest
                {
                    Messages = new[] { new ChatMessage(ChatRole.User, rendered!) },
                    SystemPrompt = null,
                    Sampling = sampling,
                    ResetConversation = true
                };
        }

        return new AiChatRequest
        {
            Messages = new[] { new ChatMessage(ChatRole.User, BuildTranscript(turns)) },
            SystemPrompt = _options.SystemPrompt,
            Sampling = sampling,
            ResetConversation = true
        };
    }

    private static string BuildTranscript(IReadOnlyList<ChatMessage> turns)
    {
        var sb = new StringBuilder();
        sb.Append("Conversation segment to analyze:\n\n");
        foreach (var t in turns)
        {
            if (t.Role == ChatRole.System) continue;
            var who = t.Role switch
            {
                ChatRole.Assistant => "Assistant: ",
                ChatRole.Tool => "Tool: ",
                _ => "User: "
            };
            sb.Append(who).Append(t.Content.Trim()).Append('\n');
        }
        sb.Append("\nExtract memories as the JSON object now.");
        return sb.ToString();
    }

    private async Task<string> CompleteWithRetryAsync(AiChatRequest request, CancellationToken ct)
    {
        var attempt = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return await _engine.CompleteAsync(request, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (attempt < _options.MaxRetries && IsTransient(ex, ct))
            {
                var delay = ComputeBackoff(attempt, ex);
                attempt++;
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }
    }

    private static bool IsTransient(Exception ex, CancellationToken ct) => ex switch
    {
        HttpRequestException => true,
        IOException => true,
        TimeoutException => true,
        TaskCanceledException => !ct.IsCancellationRequested,
        _ => false
    };

    private TimeSpan ComputeBackoff(int attempt, Exception ex)
    {
        var baseDelay = LooksRateLimited(ex) ? _options.RateLimitRetryDelay : _options.BaseRetryDelay;
        var scaled = baseDelay.TotalMilliseconds * Math.Pow(2, attempt);
        var capped = Math.Min(scaled, _options.MaxRetryDelay.TotalMilliseconds);
        var jittered = capped * (0.5 + Random.Shared.NextDouble() * 0.5);
        return TimeSpan.FromMilliseconds(jittered);
    }

    private static bool LooksRateLimited(Exception ex)
    {
        var m = ex.Message;
        return m.Contains("429", StringComparison.Ordinal)
               || m.Contains("Too Many", StringComparison.OrdinalIgnoreCase)
               || m.Contains("rate limit", StringComparison.OrdinalIgnoreCase);
    }

    private IReadOnlyList<ExtractedMemory> ParseResponse(string raw)
    {
        var candidates = DreamingMemoryJson.ParseExtractorCandidates(raw, _options.MaxMemoriesPerCall, _options.MaxImportance);
        if (candidates.Count > 0) return candidates;

        var json = ExtractJsonObject(raw);
        if (json is null) return Array.Empty<ExtractedMemory>();

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("memories", out var arr) ||
                arr.ValueKind != JsonValueKind.Array)
                return Array.Empty<ExtractedMemory>();

            var list = new List<ExtractedMemory>();
            foreach (var el in arr.EnumerateArray())
            {
                if (list.Count >= _options.MaxMemoriesPerCall) break;
                if (el.ValueKind != JsonValueKind.Object) continue;

                var content = GetString(el, "content");
                if (string.IsNullOrWhiteSpace(content)) continue;

                var key = GetString(el, "key");
                var importance = Math.Clamp(GetDouble(el, "importance", 1.0), 0.0, _options.MaxImportance);

                list.Add(new ExtractedMemory
                {
                    Kind = ParseKind(GetString(el, "kind")),
                    Layer = ParseLayer(el),
                    Key = string.IsNullOrWhiteSpace(key) ? null : key!.Trim(),
                    Content = content!.Trim(),
                    Keywords = GetStringArray(el, "keywords"),
                    Tags = GetStringArray(el, "tags"),
                    Importance = importance
                });
            }
            return list;
        }
        catch (JsonException)
        {
            return Array.Empty<ExtractedMemory>();
        }
    }

    private static string? ExtractJsonObject(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var start = s.IndexOf('{');
        var end = s.LastIndexOf('}');
        return (start >= 0 && end > start) ? s.Substring(start, end - start + 1) : null;
    }

    private static SemanticMemoryKind ParseKind(string? kind) => kind?.Trim().ToLowerInvariant() switch
    {
        "entity" => SemanticMemoryKind.Entity,
        "preference" => SemanticMemoryKind.Preference,
        "summary" => SemanticMemoryKind.Summary,
        _ => SemanticMemoryKind.Fact
    };

    private static MemoryLayer? ParseLayer(JsonElement el)
    {
        var s = GetString(el, "layer") ?? GetString(el, "type");
        return string.IsNullOrWhiteSpace(s) ? null : MemoryLayerPolicy.Parse(s);
    }

    private static string? GetString(JsonElement el, string prop)
        => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static double GetDouble(JsonElement el, string prop, double fallback)
        => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)
            ? d : fallback;

    private static IReadOnlyList<string>? GetStringArray(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v) || v.ValueKind != JsonValueKind.Array) return null;
        var list = new List<string>();
        foreach (var item in v.EnumerateArray())
            if (item.ValueKind == JsonValueKind.String)
            {
                var s = item.GetString();
                if (!string.IsNullOrWhiteSpace(s)) list.Add(s!);
            }
        return list.Count > 0 ? list : null;
    }
}
