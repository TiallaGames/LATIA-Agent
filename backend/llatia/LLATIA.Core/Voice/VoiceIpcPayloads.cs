
using System;
using System.Collections.Generic;

namespace LLATIA.Core.Voice;


public sealed record VoiceSpeakStartedPayload(
    string UtteranceId, string VoiceId, string? Caption, long DurationEstimateMs, string? Language = null);

public sealed record VoiceSpeakChunkPayload(
    string UtteranceId, int Index, bool IsFinal, string? Caption, string? AudioRef, long DurationMs);

public sealed record VoiceSpeakCompletedPayload(string UtteranceId, long DurationMs, bool CaptionFallback);

public sealed record VoiceSpeakCancelledPayload(string UtteranceId, string? Reason = null);

public sealed record VoiceLipSyncHintPayload(
    string UtteranceId,
    IReadOnlyList<SpeechVisemeFrame> Visemes,
    IReadOnlyList<LipSyncHint>? Coarse = null);

public sealed record VoiceEmotionHintPayload(string UtteranceId, string Emotion, double Intensity, long? AtMs = null);


public sealed record VoiceInputStartedPayload(string SessionId, string? Language = null);

public sealed record VoiceInputStoppedPayload(string SessionId, long DurationMs);

public sealed record VoiceInputAudioRefPayload(string SessionId, string? FilePath, string? ArtifactId, long DurationMs);

public sealed record VoiceInputErrorPayload(string SessionId, string Code, string Message);
