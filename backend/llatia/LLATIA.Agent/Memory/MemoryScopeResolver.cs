
using System.Text.RegularExpressions;
using LLATIA.Agent.Config;

namespace LLATIA.Agent.Memory;

public enum MemoryScope
{
    Isolated,
    Shared,
}

public enum MemoryFileKind
{
    Memory,
    User,
}

public sealed partial class MemoryScopeResolver
{
    private readonly string _agentHomeRoot;

    public MemoryScopeResolver(string agentHomeRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentHomeRoot);
        _agentHomeRoot = Path.GetFullPath(agentHomeRoot);
    }

    public MemoryScopeResolver(AgentHome home)
        : this((home ?? throw new ArgumentNullException(nameof(home))).BaseDirectory)
    {
    }

    public string AgentHomeRoot => _agentHomeRoot;

    public string Resolve(string personaId, MemoryFileKind kind, MemoryScope scope)
    {
        var persona = NormalizePersonaId(personaId);
        if (kind == MemoryFileKind.User)
        {
            return Path.Combine(_agentHomeRoot, "memories-shared", "USER.md");
        }

        return scope == MemoryScope.Shared
            ? Path.Combine(_agentHomeRoot, "memories-shared", "MEMORY.md")
            : Path.Combine(
                _agentHomeRoot,
                "profiles",
                $"llatia-{persona}",
                "memories",
                "MEMORY.md");
    }

    public string ResolveStateDb(string personaId)
        => Path.Combine(
            _agentHomeRoot,
            "profiles",
            $"llatia-{NormalizePersonaId(personaId)}",
            "state.db");

    public static string ResolveRagNamespace(string personaId, MemoryScope scope)
    {
        var persona = NormalizePersonaId(personaId);
        return scope == MemoryScope.Shared
            ? "agent-rag:shared"
            : $"agent-rag:persona:{persona}";
    }

    public IReadOnlyList<string> EnumerateSharedProfileStateDbs()
    {
        var profiles = Path.Combine(_agentHomeRoot, "profiles");
        if (!Directory.Exists(profiles))
        {
            return Array.Empty<string>();
        }

        return Directory.EnumerateDirectories(profiles, "llatia-*")
            .Select(path => Path.Combine(path, "state.db"))
            .Where(File.Exists)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    public static MemoryScope ParseScope(object? value)
        => value?.ToString()?.Trim().ToLowerInvariant() switch
        {
            "shared" => MemoryScope.Shared,
            _ => MemoryScope.Isolated,
        };

    public static string NormalizePersonaId(string personaId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(personaId);
        var normalized = personaId.Trim().ToLowerInvariant();
        if (normalized.StartsWith("llatia-", StringComparison.Ordinal))
        {
            normalized = normalized[7..];
        }

        if (!PersonaIdPattern().IsMatch(normalized))
        {
            throw new ArgumentException(
                "Persona ids must match [a-z0-9][a-z0-9_-]{0,55}.",
                nameof(personaId));
        }

        return normalized;
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,55}$", RegexOptions.CultureInvariant)]
    private static partial Regex PersonaIdPattern();
}
