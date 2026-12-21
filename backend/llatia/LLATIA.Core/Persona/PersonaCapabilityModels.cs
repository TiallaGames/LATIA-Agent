
using System;
using System.Collections.Generic;
using System.Linq;
using LLATIA.Core.Events;
using LLATIA.Core.Memory;

namespace LLATIA.Core.Persona;

public static class PersonaSchema
{
    public const int LegacyPersonaSchemaVersion = 1;
    public const int CurrentPersonaSchemaVersion = 2;
    public const int CurrentCapabilitySchemaVersion = 1;
}

public enum PersonaSafetyStyle { Default = 0, Cautious, Playful, Strict, AssistantLike, CompanionLike }

public enum PersonaMemorySensitivity { ExcludeSensitive = 0, IncludeSensitive = 1 }

public enum PersonaRagVisibility { Default = 0, AllLayers, PreferredLayersOnly, Minimal }

public sealed record PersonaToolPolicy
{
    public IReadOnlyList<string> AllowedTools { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> DeniedTools { get; init; } = Array.Empty<string>();
    public bool HasRestrictions => AllowedTools.Count > 0 || DeniedTools.Count > 0;
    public static PersonaToolPolicy Unrestricted { get; } = new();
}

public sealed record PersonaMemoryPolicy
{
    public bool AllowMemoryRead { get; init; } = true;
    public bool AllowMemoryWrite { get; init; } = true;

    public IReadOnlyList<MemoryLayer> PreferredLayers { get; init; } = AllLayers;

    public PersonaMemorySensitivity Sensitivity { get; init; } = PersonaMemorySensitivity.ExcludeSensitive;
    public PersonaRagVisibility RagVisibility { get; init; } = PersonaRagVisibility.Default;

    public static IReadOnlyList<MemoryLayer> AllLayers { get; } =
        new[] { MemoryLayer.Working, MemoryLayer.Episodic, MemoryLayer.Semantic, MemoryLayer.ProceduralSkill };
    public static PersonaMemoryPolicy Default { get; } = new();
}

public sealed record PersonaAnimationMap
{
    public IReadOnlyDictionary<string, string> Triggers { get; init; } = EmptyMap;

    public IReadOnlyDictionary<string, string> EmotionAnimations { get; init; } = EmptyMap;

    public bool IsEmpty => Triggers.Count == 0 && EmotionAnimations.Count == 0;

    private static readonly IReadOnlyDictionary<string, string> EmptyMap =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    public static PersonaAnimationMap Empty { get; } = new();

    public static string? NormalizeName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim().ToLowerInvariant();
        if (s.Length > 64) return null;
        if (s.Contains("..", StringComparison.Ordinal)) return null;
        foreach (var c in s)
            if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.')) return null;
        return s;
    }
}

public sealed record PersonaVoiceProfile
{
    public bool Enabled { get; init; }
    public string? VoiceId { get; init; }
    public string? TtsStyle { get; init; }
    public double SpeakingRate { get; init; } = 1.0;
    public double Pitch { get; init; } = 0.0;

    public PersonaVoiceProfile Normalized() => this with
    {
        VoiceId = PersonaAnimationMap.NormalizeName(VoiceId),
        TtsStyle = string.IsNullOrWhiteSpace(TtsStyle) ? null : TtsStyle!.Trim().Length <= 64 ? TtsStyle.Trim() : TtsStyle.Trim()[..64],
        SpeakingRate = Math.Clamp(double.IsFinite(SpeakingRate) ? SpeakingRate : 1.0, 0.5, 2.0),
        Pitch = Math.Clamp(double.IsFinite(Pitch) ? Pitch : 0.0, -1.0, 1.0),
    };

    public static PersonaVoiceProfile Default { get; } = new();
}

public sealed record PersonaModelPreferences
{
    public string? ChatEndpointId { get; init; }
    public string? PlanningEndpointId { get; init; }
    public string? SummarizationEndpointId { get; init; }
    public string? EmotionEndpointId { get; init; }
    public string? VoiceEndpointId { get; init; }

    public bool HasAny =>
        !string.IsNullOrWhiteSpace(ChatEndpointId) || !string.IsNullOrWhiteSpace(PlanningEndpointId) ||
        !string.IsNullOrWhiteSpace(SummarizationEndpointId) || !string.IsNullOrWhiteSpace(EmotionEndpointId) ||
        !string.IsNullOrWhiteSpace(VoiceEndpointId);

    public static PersonaModelPreferences Default { get; } = new();
}

public sealed record PersonaUiPreferences
{
    public bool? ShowLyricsOverlay { get; init; }
    public bool? ShowTaskStatus { get; init; }
    public bool? AutoSpeak { get; init; }
    public bool? CompactMode { get; init; }
    public bool HasAny => ShowLyricsOverlay.HasValue || ShowTaskStatus.HasValue || AutoSpeak.HasValue || CompactMode.HasValue;
    public static PersonaUiPreferences Default { get; } = new();
}

public sealed record PersonaCapabilityProfile
{
    public int SchemaVersion { get; init; } = PersonaSchema.CurrentCapabilitySchemaVersion;

    public PersonaToolPolicy ToolPolicy { get; init; } = PersonaToolPolicy.Unrestricted;

    public IReadOnlyList<string> AllowedConnectors { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> DeniedConnectors { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> AllowedSkills { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> DeniedSkills { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> AllowedPlugins { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> RequiredPermissionCategories { get; init; } = Array.Empty<string>();

    public PersonaMemoryPolicy MemoryPolicy { get; init; } = PersonaMemoryPolicy.Default;
    public PersonaAnimationMap AnimationMap { get; init; } = PersonaAnimationMap.Empty;
    public PersonaVoiceProfile VoiceProfile { get; init; } = PersonaVoiceProfile.Default;
    public PersonaSafetyStyle SafetyStyle { get; init; } = PersonaSafetyStyle.Default;
    public PersonaModelPreferences ModelPreferences { get; init; } = PersonaModelPreferences.Default;
    public PersonaUiPreferences UiPreferences { get; init; } = PersonaUiPreferences.Default;

    public static PersonaCapabilityProfile Default { get; } = new();
}

public sealed record PersonaProfile
{
    public required string PersonaId { get; init; }
    public string DisplayName { get; init; } = "";

    public int SchemaVersion { get; init; } = PersonaSchema.LegacyPersonaSchemaVersion;

    public bool IsLegacy { get; init; } = true;

    public string SourceFileName { get; init; } = "(built-in)";

    public string PromptSummary { get; init; } = "";

    public PersonaCapabilityProfile Capabilities { get; init; } = PersonaCapabilityProfile.Default;
    public PersonaProfileValidationResult? Validation { get; init; }
}

public sealed record PersonaCapabilityIssue(string Code, string Message);

public sealed record PersonaProfileValidationResult
{
    public required string PersonaId { get; init; }
    public bool Ok { get; init; } = true;
    public bool IsLegacy { get; init; }
    public int SchemaVersion { get; init; } = PersonaSchema.LegacyPersonaSchemaVersion;
    public IReadOnlyList<PersonaCapabilityIssue> Errors { get; init; } = Array.Empty<PersonaCapabilityIssue>();
    public IReadOnlyList<PersonaCapabilityIssue> Warnings { get; init; } = Array.Empty<PersonaCapabilityIssue>();

    public IReadOnlyList<string> HighRiskRequests { get; init; } = Array.Empty<string>();

    public string Summary =>
        $"{(Ok ? "valid" : "invalid")}{(IsLegacy ? " (legacy)" : "")} — {Errors.Count} error(s), {Warnings.Count} warning(s)" +
        (HighRiskRequests.Count > 0 ? $", {HighRiskRequests.Count} high-risk request(s)" : "");
}

public sealed record PersonaCapabilityDecision(string Name, bool Allowed, string Reason);

public sealed record PersonaCapabilityContext
{
    public IReadOnlyList<string>? AvailableTools { get; init; }
    public IReadOnlyList<string>? AvailableSkills { get; init; }
    public IReadOnlyList<string>? AvailableConnectors { get; init; }
}

public sealed record PersonaEffectiveCapabilities
{
    public required string PersonaId { get; init; }
    public DateTimeOffset ComputedUtc { get; init; } = DateTimeOffset.UtcNow;

    public IReadOnlyList<PersonaCapabilityDecision> Tools { get; init; } = Array.Empty<PersonaCapabilityDecision>();
    public IReadOnlyList<PersonaCapabilityDecision> Skills { get; init; } = Array.Empty<PersonaCapabilityDecision>();
    public IReadOnlyList<PersonaCapabilityDecision> Connectors { get; init; } = Array.Empty<PersonaCapabilityDecision>();

    public bool MemoryRead { get; init; } = true;
    public bool MemoryWrite { get; init; } = true;
    public IReadOnlyList<MemoryLayer> MemoryLayers { get; init; } = PersonaMemoryPolicy.AllLayers;

    public IReadOnlyList<string> Notes { get; init; } = Array.Empty<string>();

    public string Summary
    {
        get
        {
            static string Part(string label, IReadOnlyList<PersonaCapabilityDecision> d) =>
                $"{label} {d.Count(x => x.Allowed)}/{d.Count}";
            return $"{Part("tools", Tools)}, {Part("skills", Skills)}, {Part("connectors", Connectors)}, " +
                   $"memory r/{(MemoryRead ? "✓" : "✗")} w/{(MemoryWrite ? "✓" : "✗")}, layers {MemoryLayers.Count}/4";
        }
    }
}


public sealed record PersonaLoadedEvent(string PersonaId, bool IsLegacy, int SchemaVersion) : DomainEvent
{
    public override string EventName => "PersonaLoaded";
    public override string Summary => $"Persona '{PersonaId}' loaded (schema v{SchemaVersion}{(IsLegacy ? ", legacy" : "")})";
}

public sealed record PersonaValidatedEvent(string PersonaId, int Warnings, int Errors, int HighRiskRequests) : DomainEvent
{
    public override string EventName => "PersonaValidated";
    public override string Summary =>
        $"Persona '{PersonaId}' validated: {Errors} error(s), {Warnings} warning(s), {HighRiskRequests} high-risk request(s)";
}

public sealed record PersonaActivatedEvent(string PersonaId, bool IsLegacy) : DomainEvent
{
    public override string EventName => "PersonaActivated";
    public override string Summary => $"Persona '{PersonaId}' activated{(IsLegacy ? " (legacy)" : "")}";
}

public sealed record PersonaCapabilityChangedEvent(string PersonaId) : DomainEvent
{
    public override string EventName => "PersonaCapabilityChanged";
    public override string Summary => $"Persona '{PersonaId}' capability profile changed";
}

public sealed record PersonaValidationFailedEvent(string PersonaId, string Reason) : DomainEvent
{
    public override string EventName => "PersonaValidationFailed";
    public override string Summary => $"Persona '{PersonaId}' validation failed: {Reason}";
}
