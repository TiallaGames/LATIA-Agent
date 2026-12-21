
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Events;

namespace LLATIA.Core.Voice;

public enum VoiceProviderKind
{
    Disabled = 0,
    Local,
    Cloud,
    OpenAiCompatible,
    ExternalProcess
}

[Flags]
public enum VoiceCapability
{
    None = 0,
    SpeechToText = 1,
    TextToSpeech = 2,
    StreamingTts = 4,
    VoiceCloning = 8,
    VisemeOutput = 16,
    EmotionHints = 32,
    AudioPlayback = 64
}

public enum VoiceInputSource { Microphone = 0, AudioFile, Artifact }

public enum VoiceInputState { Idle = 0, Listening, Transcribing, Completed, Cancelled, Failed, Unavailable }

public enum TtsOutputMode { Play = 0, Artifact, Stream }

public enum SpeechPipelineState { Idle = 0, Listening, Transcribing, Speaking, Unavailable }

public sealed record VoiceProfile
{
    public string Id { get; init; } = "default";
    public string? DisplayName { get; init; }
    public string? VoiceId { get; init; }
    public string? Style { get; init; }
    public string? Language { get; init; }
    public double Rate { get; init; } = 1.0;
    public double Pitch { get; init; } = 0.0;
    public bool AutoSpeak { get; init; }
    public bool ShowCaptions { get; init; } = true;

    public VoiceProfile Normalized() => this with
    {
        Rate = Math.Clamp(double.IsFinite(Rate) ? Rate : 1.0, 0.5, 2.0),
        Pitch = Math.Clamp(double.IsFinite(Pitch) ? Pitch : 0.0, -1.0, 1.0),
    };

    public static VoiceProfile Default { get; } = new();
}

public sealed record SpeechPipelinePolicy
{
    public int SchemaVersion { get; init; } = 1;

    public bool AllowCloud { get; init; }

    public bool RetainAudio { get; init; }

    public bool RequireTranscriptConfirmation { get; init; } = true;

    public bool AllowDirectSpeechCommands { get; init; }

    public bool CaptionFallbackWhenTtsUnavailable { get; init; } = true;

    public bool ShowCaptionsWhileSpeaking { get; init; } = true;

    public bool AllowVoiceCloning { get; init; }

    public int MaxAudioSeconds { get; init; } = 120;
    public int MaxTtsChars { get; init; } = 2000;

    public SpeechPipelinePolicy Normalized() => this with
    {
        MaxAudioSeconds = Math.Clamp(MaxAudioSeconds, 5, 600),
        MaxTtsChars = Math.Clamp(MaxTtsChars, 50, 8000),
        AllowVoiceCloning = false,
    };

    public static SpeechPipelinePolicy Default { get; } = new();
}

public sealed record VoiceInputRequest
{
    public VoiceInputSource Source { get; init; } = VoiceInputSource.AudioFile;
    public string? FilePath { get; init; }
    public string? ArtifactId { get; init; }
    public string? Language { get; init; }
    public string? CorrelationId { get; init; }
}

public sealed record VoiceInputSession
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public VoiceInputState State { get; init; } = VoiceInputState.Idle;
    public VoiceInputSource Source { get; init; }
    public DateTimeOffset StartedUtc { get; init; } = DateTimeOffset.UtcNow;
    public long DurationMs { get; init; }
    public SpeechRecognitionResult? Result { get; init; }
    public string? Error { get; init; }
}

public sealed record SpeechSegment(long StartMs, long EndMs, string Text);

public sealed record SpeechRecognitionResult
{
    public bool Success { get; init; }
    public string Text { get; init; } = "";
    public double? Confidence { get; init; }
    public string? Language { get; init; }
    public long DurationMs { get; init; }
    public IReadOnlyList<SpeechSegment> Segments { get; init; } = Array.Empty<SpeechSegment>();
    public string ProviderId { get; init; } = "";
    public string? ModelId { get; init; }
    public string? Error { get; init; }

    public static SpeechRecognitionResult Ok(string text, string providerId, long durationMs,
        double? confidence = null, string? language = null, IReadOnlyList<SpeechSegment>? segments = null, string? modelId = null) =>
        new()
        {
            Success = true, Text = text, ProviderId = providerId, DurationMs = durationMs,
            Confidence = confidence, Language = language, Segments = segments ?? Array.Empty<SpeechSegment>(), ModelId = modelId,
        };
    public static SpeechRecognitionResult Fail(string error, string providerId = "") =>
        new() { Success = false, Error = error, ProviderId = providerId };
    public static SpeechRecognitionResult Unavailable(string reason = "No speech-to-text provider is configured.") =>
        new() { Success = false, Error = reason, ProviderId = "(none)" };
}

public sealed record TtsRequest
{
    public required string Text { get; init; }
    public VoiceProfile? Voice { get; init; }
    public SpeechEmotionHint? Emotion { get; init; }
    public string? Language { get; init; }
    public double? Rate { get; init; }
    public double? Pitch { get; init; }
    public TtsOutputMode Output { get; init; } = TtsOutputMode.Play;
    public string? CorrelationId { get; init; }
}

public sealed record TtsStreamChunk
{
    public int Index { get; init; }
    public bool IsFinal { get; init; }
    public long DurationMs { get; init; }
    public string? Text { get; init; }
    public string? AudioRef { get; init; }
    public IReadOnlyList<SpeechVisemeFrame> Visemes { get; init; } = Array.Empty<SpeechVisemeFrame>();
}

public sealed record TtsResult
{
    public bool Success { get; init; }
    public string ProviderId { get; init; } = "";
    public string? ModelId { get; init; }
    public string? AudioArtifactId { get; init; }
    public long DurationEstimateMs { get; init; }
    public IReadOnlyList<SpeechVisemeFrame> Visemes { get; init; } = Array.Empty<SpeechVisemeFrame>();
    public bool CaptionFallback { get; init; }
    public string? Error { get; init; }

    public static TtsResult Ok(string providerId, long durationMs, string? artifactId = null,
        IReadOnlyList<SpeechVisemeFrame>? visemes = null, string? modelId = null) =>
        new() { Success = true, ProviderId = providerId, DurationEstimateMs = durationMs,
                AudioArtifactId = artifactId, Visemes = visemes ?? Array.Empty<SpeechVisemeFrame>(), ModelId = modelId };
    public static TtsResult Captioned() =>
        new() { Success = true, ProviderId = "(captions)", CaptionFallback = true };
    public static TtsResult Fail(string error, string providerId = "") =>
        new() { Success = false, Error = error, ProviderId = providerId };
    public static TtsResult Unavailable(string reason = "No text-to-speech provider is configured.") =>
        new() { Success = false, Error = reason, ProviderId = "(none)" };
}

public sealed record LipSyncHint(long AtMs, double MouthOpen);

public sealed record SpeechVisemeFrame(long AtMs, string VisemeId, double Weight);

public sealed record SpeechEmotionHint(string Emotion, double Intensity, long? AtMs = null);


public interface ISpeechToTextProvider
{
    VoiceProviderKind Kind { get; }
    string ProviderId { get; }
    VoiceCapability Capabilities { get; }
    bool IsAvailable { get; }

    Task<SpeechRecognitionResult> TranscribeAsync(VoiceInputRequest request, CancellationToken ct = default);
}

public interface ITtsProvider
{
    VoiceProviderKind Kind { get; }
    string ProviderId { get; }
    VoiceCapability Capabilities { get; }
    bool IsAvailable { get; }

    Task<TtsResult> SynthesizeAsync(TtsRequest request, CancellationToken ct = default);
}

public interface IVoiceInputService
{
    bool IsAvailable { get; }
    SpeechPipelineState State { get; }
    VoiceInputSession? ActiveSession { get; }

    Task<VoiceInputSession> StartAsync(VoiceInputRequest request, CancellationToken ct = default);

    void Cancel();

    event Action? Changed;
}

public interface ITtsService
{
    bool IsAvailable { get; }
    SpeechPipelineState State { get; }
    SpeechPipelinePolicy Policy { get; }

    Task<TtsResult> SpeakAsync(TtsRequest request, CancellationToken ct = default);

    void CancelSpeaking();

    void UpdatePolicy(SpeechPipelinePolicy policy);

    event Action? Changed;
}


public sealed record VoiceInputStartedEvent(string Source) : DomainEvent
{
    public override string EventName => "VoiceInputStarted";
    public override string Summary => $"Voice input started ({Source})";
}

public sealed record VoiceInputCompletedEvent(string Source, bool Success, long DurationMs) : DomainEvent
{
    public override string EventName => "VoiceInputCompleted";
    public override string Summary => $"Voice input {(Success ? "completed" : "failed")} ({Source}, {DurationMs} ms)";
}

public sealed record SpeechRecognizedEvent(int Chars, double? Confidence, string ProviderId) : DomainEvent
{
    public override string EventName => "SpeechRecognized";
    public override string Summary => $"Speech recognized: {Chars} char(s){(Confidence is { } c ? $", {c:P0} confidence" : "")} via {ProviderId}";
}

public sealed record TtsRequestedEvent(int Chars, string VoiceId) : DomainEvent
{
    public override string EventName => "TtsRequested";
    public override string Summary => $"TTS requested: {Chars} char(s), voice '{VoiceId}'";
}

public sealed record TtsStartedEvent(string ProviderId) : DomainEvent
{
    public override string EventName => "TtsStarted";
    public override string Summary => $"TTS started via {ProviderId}";
}

public sealed record TtsCompletedEvent(string ProviderId, long DurationMs, bool CaptionFallback) : DomainEvent
{
    public override string EventName => "TtsCompleted";
    public override string Summary => CaptionFallback
        ? "TTS unavailable — text shown as captions instead"
        : $"TTS completed via {ProviderId} ({DurationMs} ms)";
}

public sealed record TtsFailedEvent(string ProviderId, string Reason) : DomainEvent
{
    public override string EventName => "TtsFailed";
    public override string Summary => $"TTS failed via {ProviderId}: {Reason}";
}

public sealed record VoiceProviderUnavailableEvent(string What) : DomainEvent
{
    public override string EventName => "VoiceProviderUnavailable";
    public override string Summary => $"Voice provider unavailable: {What}";
}
