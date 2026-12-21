
using System;
using System.Collections.Generic;

namespace LLATIA.Core.Persona;

public interface IPersonaProfileService
{
    IReadOnlyList<PersonaProfile> Profiles { get; }

    PersonaProfile? Get(string personaId);

    PersonaProfile? ActiveProfile { get; }

    void Reload();

    PersonaProfileValidationResult Validate(string personaId);

    PersonaEffectiveCapabilities? GetEffectivePersonaCapabilities(string personaId, PersonaCapabilityContext? context = null);

    bool IsToolAllowedForActivePersona(string toolName);

    bool SaveCapabilities(string personaId, PersonaCapabilityProfile capabilities, out string? error);

    string? ExportPersonaJson(string personaId, bool createArtifact = false);

    PersonaProfileValidationResult ImportPersonaJson(string json);

    event Action? Changed;
}
