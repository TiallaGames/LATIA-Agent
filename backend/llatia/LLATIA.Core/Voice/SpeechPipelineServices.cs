
using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Agents;
using LLATIA.Core.Events;

namespace LLATIA.Core.Voice;

public sealed class SpeechPipelinePolicyStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string _path;
    private readonly object _gate = new();

    public SpeechPipelinePolicyStore(string path) => _path = path ?? "voice-policy.json";

    public SpeechPipelinePolicy Load()
    {
        lock (_gate)
        {
            try
            {
                if (File.Exists(_path))
                {
                    var loaded = JsonSerializer.Deserialize<SpeechPipelinePolicy>(File.ReadAllText(_path), Json);
                    if (loaded is not null) return loaded.Normalized();
                }
            }
            catch {                                   }
            return SpeechPipelinePolicy.Default;
        }
    }

    public void Save(SpeechPipelinePolicy policy)
    {
        lock (_gate)
        {
            try
            {
                var dir = Path.GetDirectoryName(Path.GetFullPath(_path));
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(_path, JsonSerializer.Serialize((policy ?? SpeechPipelinePolicy.Default).Normalized(), Json));
            }
            catch {                               }
        }
    }
}

public sealed class VoiceInputService : IVoiceInputService
{
    private readonly ISpeechToTextProvider? _stt;
    private readonly Func<SpeechPipelinePolicy> _policy;
    private readonly IDomainEventBus? _bus;

    private readonly object _gate = new();
    private volatile VoiceInputSession? _active;
    private CancellationTokenSource? _cts;

    public event Action? Changed;

    public VoiceInputService(ISpeechToTextProvider? stt, Func<SpeechPipelinePolicy>? policyProvider = null, IDomainEventBus? bus = null)
    {
        _stt = stt;
        _policy = policyProvider ?? (() => SpeechPipelinePolicy.Default);
        _bus = bus;
    }

    public bool IsAvailable => ProviderUsable(out _);
    public VoiceInputSession? ActiveSession => _active;

    public SpeechPipelineState State => _active?.State switch
    {
        VoiceInputState.Listening => SpeechPipelineState.Listening,
        VoiceInputState.Transcribing => SpeechPipelineState.Transcribing,
        _ => ProviderUsable(out _) ? SpeechPipelineState.Idle : SpeechPipelineState.Unavailable,
    };

    private bool ProviderUsable(out string reason)
    {
        if (_stt is null || !_stt.IsAvailable || !_stt.Capabilities.HasFlag(VoiceCapability.SpeechToText))
        { reason = "No speech-to-text provider is configured."; return false; }
        if (_stt.Kind == VoiceProviderKind.Cloud && !SafePolicy().AllowCloud)
        { reason = "The configured STT provider is CLOUD and cloud speech is not allowed by policy."; return false; }
        reason = "";
        return true;
    }

    public async Task<VoiceInputSession> StartAsync(VoiceInputRequest request, CancellationToken ct = default)
    {
        request ??= new VoiceInputRequest();

        if (request.Source == VoiceInputSource.Microphone)
        {
            Publish(new VoiceProviderUnavailableEvent("microphone capture (no capture provider in v1)"));
            return Complete(new VoiceInputSession
            {
                Source = request.Source, State = VoiceInputState.Unavailable,
                Error = "Microphone capture is not available yet — attach an audio file instead.",
            });
        }

        if (!ProviderUsable(out var reason))
        {
            Publish(new VoiceProviderUnavailableEvent("speech-to-text"));
            return Complete(new VoiceInputSession
            {
                Source = request.Source, State = VoiceInputState.Unavailable, Error = reason,
            });
        }

        if (request.Source == VoiceInputSource.AudioFile)
        {
            if (string.IsNullOrWhiteSpace(request.FilePath))
                return Complete(new VoiceInputSession { Source = request.Source, State = VoiceInputState.Failed, Error = "No audio file selected." });
            bool exists;
            try { exists = File.Exists(request.FilePath); } catch { exists = false; }
            if (!exists)
                return Complete(new VoiceInputSession { Source = request.Source, State = VoiceInputState.Failed, Error = "The audio file was not found." });
        }

        CancellationTokenSource cts;
        lock (_gate)
        {
            if (_active?.State is VoiceInputState.Listening or VoiceInputState.Transcribing)
                return _active!;
            _cts?.Dispose();
            _cts = cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _active = new VoiceInputSession { Source = request.Source, State = VoiceInputState.Transcribing };
        }
        SafeChanged();
        Publish(new VoiceInputStartedEvent(request.Source.ToString()));

        var started = DateTimeOffset.UtcNow;
        try
        {
            var result = await _stt!.TranscribeAsync(request, cts.Token).ConfigureAwait(false);

            if (result.Success)
            {
                var clean = SecretRedactor.Redact(result.Text) ?? "";
                if (clean.Length > 16_000) clean = clean[..16_000];
                result = result with { Text = clean };
                Publish(new SpeechRecognizedEvent(clean.Length, result.Confidence, result.ProviderId));
            }

            var duration = (long)(DateTimeOffset.UtcNow - started).TotalMilliseconds;
            Publish(new VoiceInputCompletedEvent(request.Source.ToString(), result.Success, duration));
            return Complete(_active! with
            {
                State = result.Success ? VoiceInputState.Completed : VoiceInputState.Failed,
                DurationMs = duration,
                Result = result,
                Error = result.Success ? null : result.Error,
            });
        }
        catch (OperationCanceledException)
        {
            Publish(new VoiceInputCompletedEvent(request.Source.ToString(), Success: false,
                (long)(DateTimeOffset.UtcNow - started).TotalMilliseconds));
            return Complete(_active! with { State = VoiceInputState.Cancelled, Error = "Cancelled." });
        }
        catch (Exception ex)
        {
            var redacted = SecretRedactor.Redact(ex.Message);
            Publish(new VoiceInputCompletedEvent(request.Source.ToString(), Success: false, 0));
            return Complete(_active! with { State = VoiceInputState.Failed, Error = Clip(redacted, 160) });
        }
    }

    public void Cancel()
    {
        try { _cts?.Cancel(); } catch {                        }
    }

    private VoiceInputSession Complete(VoiceInputSession session)
    {
        lock (_gate) _active = session;
        SafeChanged();
        return session;
    }

    private SpeechPipelinePolicy SafePolicy()
    {
        try { return _policy() ?? SpeechPipelinePolicy.Default; } catch { return SpeechPipelinePolicy.Default; }
    }

    private void Publish(DomainEvent evt)
    {
        try { _bus?.Publish(evt with { Source = "Voice" }); } catch {                   }
    }

    private void SafeChanged()
    {
        try { Changed?.Invoke(); } catch {                                                    }
    }

    private static string Clip(string? s, int max) =>
        string.IsNullOrEmpty(s) ? "" : (s!.Length <= max ? s : s[..max] + "…");
}

public sealed class TtsService : ITtsService
{
    private readonly ITtsProvider? _tts;
    private readonly SpeechPipelinePolicyStore _store;
    private readonly Action<string>? _captionSink;
    private readonly Func<VoiceProfile?>? _personaVoice;
    private readonly IDomainEventBus? _bus;

    private volatile SpeechPipelinePolicy _policy;
    private volatile bool _speaking;
    private CancellationTokenSource? _speakCts;
    private readonly object _gate = new();

    public event Action? Changed;

    public TtsService(
        ITtsProvider? tts,
        SpeechPipelinePolicyStore store,
        Action<string>? captionSink = null,
        Func<VoiceProfile?>? personaVoiceProvider = null,
        IDomainEventBus? bus = null)
    {
        _tts = tts;
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _captionSink = captionSink;
        _personaVoice = personaVoiceProvider;
        _bus = bus;
        _policy = _store.Load();
    }

    public SpeechPipelinePolicy Policy => _policy;
    public bool IsAvailable => ProviderUsable(out _);
    public SpeechPipelineState State =>
        _speaking ? SpeechPipelineState.Speaking
        : ProviderUsable(out _) ? SpeechPipelineState.Idle
        : SpeechPipelineState.Unavailable;

    private bool ProviderUsable(out string reason)
    {
        if (_tts is null || !_tts.IsAvailable || !_tts.Capabilities.HasFlag(VoiceCapability.TextToSpeech))
        { reason = "No text-to-speech provider is configured."; return false; }
        if (_tts.Kind == VoiceProviderKind.Cloud && !_policy.AllowCloud)
        { reason = "The configured TTS provider is CLOUD and cloud speech is not allowed by policy."; return false; }
        reason = "";
        return true;
    }

    public async Task<TtsResult> SpeakAsync(TtsRequest request, CancellationToken ct = default)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Text))
            return TtsResult.Fail("Nothing to speak.");

        var policy = _policy;
        var text = SecretRedactor.Redact(request.Text.Trim()) ?? "";
        if (text.Length > policy.MaxTtsChars) text = text[..policy.MaxTtsChars];

        var voice = (request.Voice ?? SafePersonaVoice() ?? VoiceProfile.Default).Normalized();
        Publish(new TtsRequestedEvent(text.Length, voice.VoiceId ?? voice.Id));

        if (!ProviderUsable(out var reason))
        {
            Publish(new VoiceProviderUnavailableEvent("text-to-speech"));
            if (policy.CaptionFallbackWhenTtsUnavailable && _captionSink is not null)
            {
                try { _captionSink(text); } catch {                              }
                Publish(new TtsCompletedEvent("(captions)", 0, CaptionFallback: true));
                return TtsResult.Captioned();
            }
            return TtsResult.Unavailable(reason);
        }

        CancellationTokenSource cts;
        lock (_gate)
        {
            _speakCts?.Dispose();
            _speakCts = cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _speaking = true;
        }
        SafeChanged();
        Publish(new TtsStartedEvent(_tts!.ProviderId));

        try
        {
            if (policy.ShowCaptionsWhileSpeaking && voice.ShowCaptions && _captionSink is not null)
            {
                try { _captionSink(text); } catch {                   }
            }

            var result = await _tts.SynthesizeAsync(request with { Text = text, Voice = voice }, cts.Token).ConfigureAwait(false);

            if (result.Success) Publish(new TtsCompletedEvent(result.ProviderId, result.DurationEstimateMs, result.CaptionFallback));
            else Publish(new TtsFailedEvent(result.ProviderId, Clip(result.Error, 120)));
            return result;
        }
        catch (OperationCanceledException)
        {
            Publish(new TtsFailedEvent(_tts.ProviderId, "cancelled"));
            return TtsResult.Fail("Cancelled.", _tts.ProviderId);
        }
        catch (Exception ex)
        {
            var redacted = Clip(SecretRedactor.Redact(ex.Message), 160);
            Publish(new TtsFailedEvent(_tts.ProviderId, redacted));
            return TtsResult.Fail(redacted, _tts.ProviderId);
        }
        finally
        {
            lock (_gate) _speaking = false;
            SafeChanged();
        }
    }

    public void CancelSpeaking()
    {
        try { _speakCts?.Cancel(); } catch {                        }
    }

    public void UpdatePolicy(SpeechPipelinePolicy policy)
    {
        _policy = (policy ?? SpeechPipelinePolicy.Default).Normalized();
        _store.Save(_policy);
        SafeChanged();
    }

    private VoiceProfile? SafePersonaVoice()
    {
        try { return _personaVoice?.Invoke(); } catch { return null; }
    }

    private void Publish(DomainEvent evt)
    {
        try { _bus?.Publish(evt with { Source = "Voice" }); } catch {                   }
    }

    private void SafeChanged()
    {
        try { Changed?.Invoke(); } catch {                                                    }
    }

    private static string Clip(string? s, int max) =>
        string.IsNullOrEmpty(s) ? "" : (s!.Length <= max ? s : s[..max] + "…");
}
