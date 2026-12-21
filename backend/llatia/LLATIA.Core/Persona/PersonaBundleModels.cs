
using System;
using System.Collections.Generic;
using System.Linq;
using LLATIA.Core.Events;

namespace LLATIA.Core.Persona;

public enum PersonaBundleSource
{
    None = 0,
    InlinePersonaJson,
    ExternalFile
}

public enum PersonaBundleRefKind
{
    Skill, Plugin, Connector, McpToolset, Prompt,
    LoraAdapter, UnityAnimationSet, VoiceProfile, MemoryPolicy, ModelRouteProfile, UiProfile
}

public enum PersonaBundleStatus { None = 0, Loaded, Validated, Active, ActivationFailed, Deactivated }

public enum PersonaBundleRefState
{
    Enabled,
    Preferred,
    Missing,
    Disabled,
    PendingApproval,
    Blocked
}

public sealed record PersonaBundleRef(PersonaBundleRefKind Kind, string Id)
{
    public override string ToString() => $"{Kind}:{Id}";
}

public sealed record PersonaBundleManifest
{
    public int SchemaVersion { get; init; } = PersonaSchema.CurrentCapabilitySchemaVersion;
    public string? Name { get; init; }

    public IReadOnlyList<string> Skills { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Plugins { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Connectors { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> McpToolsets { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> Prompts { get; init; } = Array.Empty<string>();

    public string? LoraAdapter { get; init; }
    public float? LoraScale { get; init; }

    public string? UnityAnimationSet { get; init; }
    public string? VoiceProfile { get; init; }
    public string? MemoryPolicy { get; init; }
    public string? ModelRouteProfile { get; init; }
    public string? UiProfile { get; init; }

    public bool IsEmpty =>
        Skills.Count == 0 && Plugins.Count == 0 && Connectors.Count == 0 && McpToolsets.Count == 0 &&
        Prompts.Count == 0 && string.IsNullOrWhiteSpace(LoraAdapter) && string.IsNullOrWhiteSpace(UnityAnimationSet) &&
        string.IsNullOrWhiteSpace(VoiceProfile) && string.IsNullOrWhiteSpace(MemoryPolicy) &&
        string.IsNullOrWhiteSpace(ModelRouteProfile) && string.IsNullOrWhiteSpace(UiProfile);

    public static PersonaBundleManifest Empty { get; } = new();
}

public sealed record PersonaBundle
{
    public required string PersonaId { get; init; }
    public PersonaBundleSource Source { get; init; } = PersonaBundleSource.None;
    public string SourceFileName { get; init; } = "";
    public PersonaBundleManifest Manifest { get; init; } = PersonaBundleManifest.Empty;
    public PersonaBundleStatus Status { get; init; } = PersonaBundleStatus.Loaded;
    public PersonaBundleValidationResult? Validation { get; init; }
}

public sealed record PersonaBundleConflict(PersonaBundleRefKind Kind, string RefId, string ConflictsWith, string Reason);

public sealed record PersonaBundleValidationResult
{
    public required string PersonaId { get; init; }
    public bool Ok { get; init; } = true;
    public IReadOnlyList<PersonaCapabilityIssue> Errors { get; init; } = Array.Empty<PersonaCapabilityIssue>();
    public IReadOnlyList<PersonaCapabilityIssue> Warnings { get; init; } = Array.Empty<PersonaCapabilityIssue>();
    public IReadOnlyList<string> HighRiskRequests { get; init; } = Array.Empty<string>();
    public IReadOnlyList<PersonaBundleConflict> Conflicts { get; init; } = Array.Empty<PersonaBundleConflict>();

    public string Summary =>
        $"{(Ok ? "valid" : "invalid")} — {Errors.Count} error(s), {Warnings.Count} warning(s), " +
        $"{Conflicts.Count} conflict(s){(HighRiskRequests.Count > 0 ? $", {HighRiskRequests.Count} high-risk" : "")}";
}

public sealed record PersonaBundleRefDecision(PersonaBundleRefKind Kind, string Id, PersonaBundleRefState State, string Reason);

public sealed record PersonaBundleEffective
{
    public required string PersonaId { get; init; }
    public DateTimeOffset ComputedUtc { get; init; } = DateTimeOffset.UtcNow;
    public IReadOnlyList<PersonaBundleRefDecision> Decisions { get; init; } = Array.Empty<PersonaBundleRefDecision>();
    public IReadOnlyList<string> Notes { get; init; } = Array.Empty<string>();

    public IReadOnlyList<PersonaBundleRefDecision> Where(PersonaBundleRefState state) =>
        Decisions.Where(d => d.State == state).ToList();

    public string Summary
    {
        get
        {
            int Count(PersonaBundleRefState s) => Decisions.Count(d => d.State == s);
            return $"{Decisions.Count} ref(s): {Count(PersonaBundleRefState.Enabled)} enabled, " +
                   $"{Count(PersonaBundleRefState.Preferred)} preferred, {Count(PersonaBundleRefState.Missing)} missing, " +
                   $"{Count(PersonaBundleRefState.Disabled)} disabled, {Count(PersonaBundleRefState.PendingApproval)} pending, " +
                   $"{Count(PersonaBundleRefState.Blocked)} blocked";
        }
    }
}

public sealed record PersonaBundleActivationResult
{
    public required string PersonaId { get; init; }
    public bool Success { get; init; }
    public PersonaBundleStatus Status { get; init; } = PersonaBundleStatus.None;
    public string? Error { get; init; }
    public string? CheckpointId { get; init; }
    public bool RolledBack { get; init; }
    public PersonaBundleEffective? Effective { get; init; }

    public static PersonaBundleActivationResult Ok(string personaId, PersonaBundleEffective? effective, string? checkpointId) =>
        new() { PersonaId = personaId, Success = true, Status = PersonaBundleStatus.Active, Effective = effective, CheckpointId = checkpointId };
    public static PersonaBundleActivationResult Fail(string personaId, string error, bool rolledBack = false) =>
        new() { PersonaId = personaId, Success = false, Status = PersonaBundleStatus.ActivationFailed, Error = error, RolledBack = rolledBack };
}


public sealed record PersonaBundleValidatedEvent(string PersonaId, int Warnings, int Errors, int Conflicts) : DomainEvent
{
    public override string EventName => "PersonaBundleValidated";
    public override string Summary =>
        $"Persona bundle '{PersonaId}' validated: {Errors} error(s), {Warnings} warning(s), {Conflicts} conflict(s)";
}

public sealed record PersonaBundleActivatedEvent(string PersonaId, int EnabledRefs, int BlockedRefs) : DomainEvent
{
    public override string EventName => "PersonaBundleActivated";
    public override string Summary => $"Persona bundle '{PersonaId}' activated: {EnabledRefs} enabled, {BlockedRefs} blocked/pending ref(s)";
}

public sealed record PersonaBundleActivationFailedEvent(string PersonaId, string Reason, bool RolledBack) : DomainEvent
{
    public override string EventName => "PersonaBundleActivationFailed";
    public override string Summary => $"Persona bundle '{PersonaId}' activation failed{(RolledBack ? " (rolled back)" : "")}: {Reason}";
}

public sealed record PersonaBundleDeactivatedEvent(string PersonaId) : DomainEvent
{
    public override string EventName => "PersonaBundleDeactivated";
    public override string Summary => $"Persona bundle '{PersonaId}' deactivated";
}

public sealed record PersonaBundleConflictDetectedEvent(string PersonaId, int Conflicts) : DomainEvent
{
    public override string EventName => "PersonaBundleConflictDetected";
    public override string Summary => $"Persona bundle '{PersonaId}' has {Conflicts} conflicting ref(s)";
}
