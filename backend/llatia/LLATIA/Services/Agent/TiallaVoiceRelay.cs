using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Identity;

namespace LLATIA.Services.Agent;

internal static class TiallaVoiceRelay
{
    public const string TtsUrl = "https://tiallagames.com/inference/v1/tts";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(180) };

    public static async Task<object> SynthesizeAsync(
        TiallaAccountService account,
        string text,
        double speed,
        string? refAudioPath,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("text is required.");
        var spoken = text.Trim();
        if (spoken.Length > 500) spoken = spoken[..500];
        var token = await account.GetAiAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(token)) throw new InvalidOperationException("请先登录 TIALLA 账号后再使用云端语音。");

        var payload = new
        {
            text = spoken,
            text_lang = DetectLanguage(spoken),
            prompt_lang = "ja",
            media_type = "wav",
            speed_factor = Math.Clamp(speed, 0.5, 2),
            prompt_text = "",
            ref_audio_path = NormalizeReference(refAudioPath) ?? "28_QuietClarity.wav",
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, TtsUrl)
        {
            Content = JsonContent.Create(payload),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var message = ReadError(bytes, (int)response.StatusCode);
            if ((int)response.StatusCode == 429)
                message = "语音额度不足或请求过于频繁。请查看 TIALLA AI 用量，可购买次数包、升级套餐或改用自己的 API。";
            else if ((int)response.StatusCode == 404)
                message = "云端语音接口尚未部署，服务器没有转发语音请求。";
            else if ((int)response.StatusCode == 503 && message.Contains("offline", StringComparison.OrdinalIgnoreCase))
                message = "当前没有在线的云端语音节点。请确认语音服务和语音节点已启动。";
            else if ((int)response.StatusCode == 503)
                message = "云端语音合成失败：" + message;
            throw new InvalidOperationException(message);
        }

        var decoded = DecodeAudio(bytes, response.Content.Headers.ContentType?.MediaType);
        return new { audioBase64 = Convert.ToBase64String(decoded.Audio), format = decoded.Format };
    }

    internal static (byte[] Audio, string Format) DecodeAudio(byte[] bytes, string? contentType)
    {
        if (bytes.Length == 0) throw new InvalidOperationException("TIALLA 云端语音没有返回音频。");
        var payload = UnwrapJsonAudio(bytes) ?? bytes;
        if (IsWave(payload)) return (payload, "wav");
        if (IsMp3(payload)) return (payload, "mp3");
        if (LooksLikeJson(bytes))
            throw new InvalidOperationException(ReadError(bytes, 200));
        if (string.Equals(contentType, "audio/mpeg", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(contentType, "audio/mp3", StringComparison.OrdinalIgnoreCase))
            return (payload, "mp3");
        throw new InvalidOperationException("TIALLA 云端语音没有返回可播放的音频。");
    }

    private static byte[]? UnwrapJsonAudio(byte[] bytes)
    {
        if (!LooksLikeJson(bytes)) return null;
        try
        {
            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            foreach (var name in new[] { "audioBase64", "audio", "data", "wav" })
            {
                if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
                    continue;
                var encoded = value.GetString();
                if (string.IsNullOrWhiteSpace(encoded)) continue;
                try { return Convert.FromBase64String(encoded); }
                catch (FormatException) { }
            }
        }
        catch (JsonException) { }
        return null;
    }

    private static bool LooksLikeJson(byte[] bytes)
    {
        for (var i = 0; i < bytes.Length; i++)
        {
            var b = bytes[i];
            if (b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') continue;
            return b == (byte)'{';
        }
        return false;
    }

    private static bool IsWave(byte[] bytes)
        => bytes.Length >= 12
           && bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F'
           && bytes[8] == (byte)'W' && bytes[9] == (byte)'A' && bytes[10] == (byte)'V' && bytes[11] == (byte)'E';

    private static bool IsMp3(byte[] bytes)
        => bytes.Length >= 3 && (
            (bytes[0] == (byte)'I' && bytes[1] == (byte)'D' && bytes[2] == (byte)'3')
            || (bytes[0] == 0xFF && (bytes[1] & 0xE0) == 0xE0));

    private static string DetectLanguage(string text)
    {
        foreach (var ch in text)
        {
            if (ch is >= '\u3040' and <= '\u30ff') return "ja";
        }
        foreach (var ch in text)
        {
            if (ch is >= '\u4e00' and <= '\u9fff') return "zh";
        }
        return "zh";
    }

    private static string? NormalizeReference(string? refAudioPath)
    {
        if (string.IsNullOrWhiteSpace(refAudioPath)) return null;
        var name = Path.GetFileName(refAudioPath.Trim());
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    private static string ReadError(byte[] bytes, int status)
    {
        try
        {
            using var document = JsonDocument.Parse(bytes);
            if (document.RootElement.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var message))
                    return message.GetString() ?? $"TIALLA 云端语音失败（{status}）。";
                if (error.ValueKind == JsonValueKind.String)
                    return error.GetString() ?? $"TIALLA 云端语音失败（{status}）。";
            }
            if (document.RootElement.TryGetProperty("message", out var top) && top.ValueKind == JsonValueKind.String)
                return top.GetString() ?? $"TIALLA 云端语音失败（{status}）。";
        }
        catch (JsonException) { }
        var text = Encoding.UTF8.GetString(bytes);
        return string.IsNullOrWhiteSpace(text) ? $"TIALLA 云端语音失败（{status}）。" : text.Trim();
    }
}
