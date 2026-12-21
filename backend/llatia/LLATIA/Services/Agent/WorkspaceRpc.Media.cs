using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Voice;

namespace LLATIA.Services.Agent;

public sealed partial class WorkspaceRpc
{
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _speechRequests = new(StringComparer.Ordinal);

    private async Task<object> SynthesizeSpeechAsync(JsonElement args, CancellationToken ct)
    {
        if (_speech is null) throw new NotSupportedException("Configure a text-to-speech provider first.");
        var text = Text(args, "text");
        if (text.Length > 12_000) throw new ArgumentException("Speak a shorter selection (maximum 12,000 characters).");
        var requestId = Text(args, "requestId");
        if (!Guid.TryParse(requestId, out _)) throw new ArgumentException("Invalid speech request identifier.");
        if (_speechRequests.Count >= 4) throw new InvalidOperationException("Finish or cancel the current speech request first.");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        if (!_speechRequests.TryAdd(requestId, lifetime)) throw new InvalidOperationException("Speech request already exists.");
        try
        {
            var result = await _speech.SynthesizeAsync(new TtsRequest { Text = text, Output = TtsOutputMode.Artifact, CorrelationId = requestId }, lifetime.Token).ConfigureAwait(false);
            if (!result.Success || string.IsNullOrWhiteSpace(result.AudioArtifactId) || !File.Exists(result.AudioArtifactId))
                throw new InvalidOperationException(result.Error ?? "The speech provider returned no audio.");
            if (new FileInfo(result.AudioArtifactId).Length > 12 * 1024 * 1024) throw new InvalidOperationException("Generated audio exceeds the playback limit.");
            var data = await File.ReadAllBytesAsync(result.AudioArtifactId, lifetime.Token).ConfigureAwait(false);
            return new { requestId, status = "ready", base64 = Convert.ToBase64String(data), format = Path.GetExtension(result.AudioArtifactId).Equals(".wav", StringComparison.OrdinalIgnoreCase) ? "wav" : "mp3", durationMs = result.DurationEstimateMs, cacheKey = requestId };
        }
        finally { _speechRequests.TryRemove(requestId, out _); }
    }

    private bool CancelSpeech(string requestId)
    {
        if (!_speechRequests.TryGetValue(requestId, out var request)) return false;
        try { request.Cancel(); return true; } catch (ObjectDisposedException) { return false; }
    }
}
