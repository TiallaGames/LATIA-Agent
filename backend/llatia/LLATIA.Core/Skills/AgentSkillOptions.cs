
using System;
using System.Collections.Generic;

namespace LLATIA.Core.Skills;

public sealed record AgentSkillRoot(AgentSkillScope Scope, string Path);

public sealed record AgentSkillOptions
{
    public IReadOnlyList<AgentSkillRoot> Roots { get; init; } = Array.Empty<AgentSkillRoot>();

    public string? UserSkillsRoot { get; init; }

    public bool SeedBuiltInSkills { get; init; } = true;

    public int MaxFileBytes { get; init; } = 64 * 1024;

    public int MaxSkills { get; init; } = 200;
}
