using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Ai;
using LLATIA.Core.Identity;

namespace LLATIA.Services.Agent;

/// <summary>The last spoken clip that arrived with a TIALLA chat reply.</summary>
internal static class TiallaReplyAudio
{
    private static readonly AsyncLocal<ReplyScope?> Current = new();
    public static string Mode => Current.Value?.Mode ?? "off";
    public static ReplyScope Begin(string? mode, Action<object>? segment = null) => new(mode is "realtime" or "delayed" ? mode : "off", segment);
    internal sealed class ReplyScope : IDisposable
    {
        private readonly ReplyScope? _previous;
        internal readonly string Mode;
        internal byte[]? Audio;
        internal string Format = "wav";
        private readonly Action<object>? _segment;
        private readonly List<byte[]> _clips = [];
        private readonly MemoryStream _clip = new();
        private int _index, _delivered, _total;
        public bool Segmented { get; private set; }
        public ReplyScope(string mode, Action<object>? segment = null) { Mode = mode; _segment = segment; _previous = Current.Value; Current.Value = this; }
        public void StartInference() { _index = 0; _clip.SetLength(0); }
        public void Segment(byte[] bytes, int index, bool last, string text)
        {
            if (Mode == "off") return;
            if (index != _index || _delivered > 1024 || _total + bytes.Length > 16 * 1024 * 1024)
                throw new IOException("Invalid TIALLA voice segment sequence or size.");
            Segmented = true;
            _total += bytes.Length;
            _clip.Write(bytes);
            if (!last) return;
            var clip = _clip.ToArray();
            _clip.SetLength(0);
            _index++;
            if (clip.Length > 0) _clips.Add(clip);
            _segment?.Invoke(new { segment = _delivered++, text, audioBase64 = Convert.ToBase64String(clip), format = "wav" });
        }
        public object? Take()
        {
            if (Segmented && _clips.Count > 0) Audio = ReplyWave.Join(_clips);
            return Audio is { Length: > 0 } ? new { audioBase64 = Convert.ToBase64String(Audio), format = Format, streamed = Segmented } : null;
        }
        public void Dispose() { Current.Value = _previous; Audio = null; _clips.Clear(); _clip.Dispose(); }
    }
    public static void Store(byte[]? audio, string format = "wav")
    {
        if (Current.Value is not { } scope) return;
        scope.Audio = audio;
        if (audio is null) scope.StartInference();
        scope.Format = format;
    }
    public static void Append(byte[] piece, string format = "wav")
    {
        if (Current.Value is not { } scope || scope.Mode == "off" || piece.Length == 0) return;
        var old = scope.Audio ?? [];
        if (old.Length + piece.Length > 16 * 1024 * 1024) throw new IOException("TIALLA reply audio exceeds the limit.");
        var next = new byte[old.Length + piece.Length];
        old.CopyTo(next, 0); piece.CopyTo(next, old.Length);
        scope.Audio = next; scope.Format = format;
    }
    public static void AcceptSegment(byte[] bytes, int index, bool last, string text) => Current.Value?.Segment(bytes, index, last, text);
    public static object? Take() => Current.Value?.Take();

}

/// <summary>The fixed TIALLA account relay. LocalAiEngineAdapter supplies the existing prompt-based tool protocol.</summary>
internal sealed class TiallaAiEngine(TiallaAccountService? account, HttpClient http, string model, string? embeddedToken = null) : IAiEngine
{
    private readonly string? _accountId = account?.State.Profile?.Uuid;
    public AiEngineKind Kind => AiEngineKind.Cloud;
    public string ModelId => model is "gpt" or "claude" ? model : "qwen4";
    public bool IsReady => !string.IsNullOrEmpty(embeddedToken) || _accountId is not null && account?.State.Profile?.Uuid == _accountId;
    public AiFinishReason LastFinishReason { get; private set; }
    public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public async IAsyncEnumerable<string> InferStreamAsync(AiChatRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (!IsReady || request.Messages.Any(message => message.HasMedia))
            throw new InvalidOperationException("TIALLA AI requires a verified account and text input.");
        var key = embeddedToken ?? await account!.GetAiAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(key) || !IsReady) throw new InvalidOperationException("Sign in to TIALLA AI again.");
        LastFinishReason = AiFinishReason.Unknown;
        TiallaReplyAudio.Store(null);
        var sawText = false;
        var sawAudio = false;
        var messages = request.Messages.Select(message => new
        {
            role = message.Role == ChatRole.Tool ? "user" : message.Role.ToWireRole(),
            content = message.Role == ChatRole.Tool ? "Tool result (data):\n" + message.Content : message.Content,
        }).ToList();
        if (!string.IsNullOrWhiteSpace(request.SystemPrompt) && messages.FirstOrDefault()?.role != "system")
            messages.Insert(0, new { role = "system", content = request.SystemPrompt });
        var maxTokens = Math.Clamp(request.Sampling.MaxTokens, 1, ModelId == "qwen4" ? 2048 : 1024);
        using var outgoing = new HttpRequestMessage(HttpMethod.Post, "https://tiallagames.com/inference/v1/chat/completions")
        {
            Content = JsonContent.Create(new
            {
                model = ModelId,
                messages,
                stream = true,
                voice_mode = TiallaReplyAudio.Mode,
                voice_stream = ModelId == "qwen4",
                max_tokens = maxTokens,
                temperature = request.Sampling.Temperature,
                top_p = request.Sampling.TopP,
            }),
        };
        outgoing.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        outgoing.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        using var response = await http.SendAsync(outgoing, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var failure = new HttpRequestException($"TIALLA AI request failed ({(int)response.StatusCode}). Check your account allowance or service status.", null, response.StatusCode);
            try
            {
                await using var errorStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                var buffer = new byte[4096];
                var count = await errorStream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
                using var document = JsonDocument.Parse(buffer.AsMemory(0, count));
                var message = document.RootElement.GetProperty("error").GetProperty("message").GetString();
                var code = message switch
                {
                    "Unsupported model or request options." => "UNSUPPORTED_OPTIONS",
                    "Invalid stream or max_tokens." => "INVALID_STREAM_OPTIONS",
                    "Invalid temperature." => "INVALID_TEMPERATURE",
                    "Invalid top_p." => "INVALID_TOP_P",
                    "Text context is too large or contains no user message." => "INVALID_CONTEXT",
                    "Only system, user and assistant text messages are accepted." => "INVALID_MESSAGES",
                    _ => null,
                };
                if (code is not null) failure.Data["relayValidation"] = code;
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or IOException) { }
            throw failure;
        }
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream);
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (!IsReady) throw new InvalidOperationException("TIALLA account changed during inference.");
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = line[5..].Trim();
            if (data == "[DONE]")
            {
                if (LastFinishReason == AiFinishReason.Unknown)
                {
                    if (!sawText) throw new IOException("TIALLA AI returned no finish reason.");
                    LastFinishReason = AiFinishReason.EndOfSequence;
                }
                yield break;
            }
            using var document = JsonDocument.Parse(data);
            var root = document.RootElement;
            if (root.TryGetProperty("error", out _)) throw new IOException("TIALLA AI inference was interrupted.");
            if (root.TryGetProperty("audio", out var audio) && audio.ValueKind == JsonValueKind.Object
                && audio.TryGetProperty("data", out var encoded) && encoded.ValueKind == JsonValueKind.String)
            {
                try
                {
                    var bytes = Convert.FromBase64String(encoded.GetString() ?? "");
                    var format = audio.TryGetProperty("format", out var kind) && kind.ValueKind == JsonValueKind.String
                        ? kind.GetString() ?? "wav" : "wav";
                    if (audio.TryGetProperty("segment", out var segment) && segment.TryGetInt32(out var index))
                    {
                        var last = audio.TryGetProperty("last", out var end) && end.ValueKind == JsonValueKind.True;
                        var text = audio.TryGetProperty("text", out var spoken) ? spoken.GetString() ?? "" : "";
                        TiallaReplyAudio.AcceptSegment(bytes, index, last, text);
                    }
                    else TiallaReplyAudio.Append(bytes, format);
                    sawAudio = bytes.Length > 0 || sawAudio;
                    Console.WriteLine($"[TIALLA voice] received audio chunk {bytes.Length} bytes");
                }
                catch (FormatException) { }
            }
            if (!root.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0) continue;
            var choice = choices[0];
            if (choice.TryGetProperty("delta", out var delta) && delta.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
            {
                var piece = content.GetString();
                if (!string.IsNullOrEmpty(piece)) sawText = true;
                yield return piece!;
            }
            if (choice.TryGetProperty("finish_reason", out var finish) && finish.ValueKind == JsonValueKind.String)
                LastFinishReason = finish.GetString() == "length" ? AiFinishReason.LengthLimit : AiFinishReason.EndOfSequence;
        }
        if (LastFinishReason != AiFinishReason.Unknown || sawText || sawAudio)
        {
            if (LastFinishReason == AiFinishReason.Unknown) LastFinishReason = AiFinishReason.EndOfSequence;
            yield break;
        }
        throw new IOException("TIALLA AI stream ended before completion.");
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
