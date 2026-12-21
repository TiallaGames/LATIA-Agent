
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Core.Persona;

public interface IPersonaBundleService
{
    IReadOnlyList<PersonaBundle> Bundles { get; }

    PersonaBundle? GetBundle(string personaId);

    string? ActiveBundlePersonaId { get; }

    IReadOnlyList<string> PreferredSkillIdsForActivePersona { get; }

    void Reload();

    PersonaBundleValidationResult Validate(string personaId);

    PersonaBundleEffective? ComputeEffective(string personaId);

    Task<PersonaBundleActivationResult> ActivateAsync(string personaId, CancellationToken ct = default);

    void Deactivate();

    string? ExportBundleJson(string personaId, bool createArtifact = false);

    PersonaBundleValidationResult ImportBundleJson(string personaId, string json);

    event Action? Changed;
}
