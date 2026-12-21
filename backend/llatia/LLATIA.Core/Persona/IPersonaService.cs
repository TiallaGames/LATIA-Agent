using System;
using System.Collections.Generic;

namespace LLATIA.Core.Persona;

public sealed record Persona
{
    public required string Id { get; init; }
    public string DisplayName { get; init; } = string.Empty;

    public required string Instruction { get; init; }

    public IReadOnlyList<string> Constraints { get; init; } = Array.Empty<string>();

    public string? TalkingStyle { get; init; }

    public string? LoraId { get; init; }
}

public interface IPersonaService
{
    Persona? Active { get; }

    IReadOnlyCollection<Persona> All { get; }

    void Register(Persona persona);

    bool Unregister(string personaId);

    bool SetActive(string personaId);

    string ComposeSystemPrompt();

    event Action<Persona?>? PersonaChanged;

}
