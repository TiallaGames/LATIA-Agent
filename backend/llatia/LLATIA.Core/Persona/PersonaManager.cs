using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace LLATIA.Core.Persona;

public sealed class PersonaManager : IPersonaService
{
    private readonly ConcurrentDictionary<string, Persona> _personas = new(StringComparer.OrdinalIgnoreCase);
    private readonly IPersonaDeletionTombstoneStore? _tombstones;

    private volatile Persona? _active;

    public event Action<Persona?>? PersonaChanged;

    public PersonaManager(
        IEnumerable<Persona>? personas = null,
        string? activeId = null,
        IPersonaDeletionTombstoneStore? tombstones = null)
    {
        _tombstones = tombstones;
        if (personas is not null)
            foreach (var p in personas)
                if (p is not null
                    && !string.IsNullOrWhiteSpace(p.Id)
                    && _tombstones?.IsDeleted(p.Id) != true)
                    _personas[p.Id] = p;

        if (activeId is not null && _personas.TryGetValue(activeId, out var active))
            _active = active;
    }

    public Persona? Active => _active;
    public IReadOnlyCollection<Persona> All => _personas.Values.ToList();

    public void Register(Persona persona)
    {
        ArgumentNullException.ThrowIfNull(persona);
        if (string.IsNullOrWhiteSpace(persona.Id))
            throw new ArgumentException("Persona.Id is required.", nameof(persona));
        if (_tombstones?.IsDeleted(persona.Id) == true)
            return;
        _personas[persona.Id] = persona;

        var active = _active;
        if (active is not null && string.Equals(active.Id, persona.Id, StringComparison.OrdinalIgnoreCase))
        {
            _active = persona;
            Raise(PersonaChanged, persona);
        }
    }

    public bool Unregister(string personaId)
    {
        if (string.IsNullOrWhiteSpace(personaId)) return false;
        var removed = _personas.TryRemove(personaId, out _);
        if (!removed) return false;

        var active = _active;
        if (active is not null && string.Equals(active.Id, personaId, StringComparison.OrdinalIgnoreCase))
        {
            _active = null;
            Raise(PersonaChanged, null);
        }
        return true;
    }

    public bool SetActive(string personaId)
    {
        if (string.IsNullOrWhiteSpace(personaId) || !_personas.TryGetValue(personaId, out var p))
            return false;
        _active = p;
        Raise(PersonaChanged, p);
        return true;
    }

    public string ComposeSystemPrompt()
    {
        var p = _active;
        if (p is null) return string.Empty;

        var sb = new StringBuilder();
        sb.Append(p.Instruction.Trim());

        if (!string.IsNullOrWhiteSpace(p.TalkingStyle))
            sb.Append("\n\nSpeaking style: ").Append(p.TalkingStyle!.Trim());

        if (p.Constraints.Count > 0)
        {
            sb.Append("\n\nBehavioral guidelines:");
            foreach (var c in p.Constraints)
                if (!string.IsNullOrWhiteSpace(c))
                    sb.Append("\n- ").Append(c.Trim());
        }

        return sb.ToString();
    }

    private static void Raise<T>(Action<T>? handler, T arg)
    {
        try { handler?.Invoke(arg); }
        catch {                                                        }
    }
}
