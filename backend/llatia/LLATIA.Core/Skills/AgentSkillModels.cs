
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace LLATIA.Core.Skills;

public enum AgentSkillScope { System, User, Project, Persona }

public enum AgentSkillStatus { Ready, Disabled, Invalid }

public enum AgentSkillArea { Chat, AgenticSearch, Memory, Web, Unity, Persona, LoRA, Diagnostics, Code }

public enum AgentSkillTriggerPolicy { Explicit, Implicit }

public enum AgentSkillInvocationSource { ExplicitUser, Planner, Manual }

public readonly record struct AgentSkillId(string Value)
{
    public static AgentSkillId From(string? raw)
    {
        var s = (raw ?? string.Empty).Trim().ToLowerInvariant();
        var sb = new StringBuilder(s.Length);
        var lastDash = false;
        foreach (var ch in s)
        {
            if (char.IsLetterOrDigit(ch) || ch == '_') { sb.Append(ch); lastDash = false; }
            else if (!lastDash && sb.Length > 0) { sb.Append('-'); lastDash = true; }
        }
        return new AgentSkillId(sb.ToString().Trim('-'));
    }

    public bool IsEmpty => string.IsNullOrEmpty(Value);
    public override string ToString() => Value;
}

public sealed record AgentSkillSource(AgentSkillScope Scope, string RootPath, string Directory);

public sealed record AgentSkillDependency(string Kind, string Name);

public sealed record AgentSkillManifest
{
    public required AgentSkillId Id { get; init; }
    public required string Name { get; init; }
    public string DisplayName { get; init; } = "";
    public string Description { get; init; } = "";
    public string Version { get; init; } = "";
    public string Author { get; init; } = "";
    public bool AllowImplicitInvocation { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();
    public IReadOnlyList<AgentSkillArea> AppliesTo { get; init; } = Array.Empty<AgentSkillArea>();
    public IReadOnlyList<string> RequiredTools { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> RequiredPermissions { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> References { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Scripts { get; init; } = Array.Empty<string>();
    public DateTimeOffset? CreatedUtc { get; init; }
    public DateTimeOffset? UpdatedUtc { get; init; }
}

public sealed record AgentSkill
{
    public required AgentSkillManifest Manifest { get; init; }
    public required AgentSkillSource Source { get; init; }

    public string InstructionPath { get; init; } = "";

    public bool Enabled { get; init; } = true;

    public string? Error { get; init; }

    public AgentSkillId Id => Manifest.Id;
    public string Name => Manifest.Name;
    public string DisplayName => string.IsNullOrWhiteSpace(Manifest.DisplayName) ? Manifest.Name : Manifest.DisplayName;
    public string Description => Manifest.Description;
    public AgentSkillScope Scope => Source.Scope;
    public IReadOnlyList<string> Tags => Manifest.Tags;
    public IReadOnlyList<AgentSkillArea> AppliesTo => Manifest.AppliesTo;
    public IReadOnlyList<string> RequiredTools => Manifest.RequiredTools;
    public IReadOnlyList<string> RequiredPermissions => Manifest.RequiredPermissions;
    public bool AllowImplicitInvocation => Manifest.AllowImplicitInvocation;
    public AgentSkillTriggerPolicy TriggerPolicy => Manifest.AllowImplicitInvocation ? AgentSkillTriggerPolicy.Implicit : AgentSkillTriggerPolicy.Explicit;

    public bool HasScripts => Manifest.Scripts.Count > 0;
    public bool IsValid => string.IsNullOrEmpty(Error);
    public AgentSkillStatus Status => !IsValid ? AgentSkillStatus.Invalid : Enabled ? AgentSkillStatus.Ready : AgentSkillStatus.Disabled;

    public bool RequiresApproval => HasScripts || Manifest.RequiredPermissions.Any(IsHighRiskPermission);

    public IReadOnlyList<AgentSkillDependency> Dependencies
    {
        get
        {
            var list = new List<AgentSkillDependency>(Manifest.RequiredTools.Count + Manifest.RequiredPermissions.Count);
            foreach (var t in Manifest.RequiredTools) list.Add(new AgentSkillDependency("tool", t));
            foreach (var p in Manifest.RequiredPermissions) list.Add(new AgentSkillDependency("permission", p));
            return list;
        }
    }

    private static readonly HashSet<string> HighRiskPermissions = new(StringComparer.OrdinalIgnoreCase)
    {
        "Process", "FileWrite", "ExternalScript", "Browser", "ComputerUse", "Network", "SecretAccess"
    };

    private static bool IsHighRiskPermission(string p) => HighRiskPermissions.Contains(p.Trim());
}

public sealed record AgentSkillInvocation(AgentSkillId SkillId, string Name, AgentSkillInvocationSource Source, string? RawMarker = null);

public sealed record AgentSkillExecutionResult(AgentSkillId SkillId, bool Success, string? Instructions, string? Error)
{
    public static AgentSkillExecutionResult Ok(AgentSkillId id, string instructions) => new(id, true, instructions, null);
    public static AgentSkillExecutionResult Fail(AgentSkillId id, string error) => new(id, false, null, error);
}

public sealed record AgentSkillDetails(AgentSkill Skill, string Instructions, IReadOnlyList<string> References);
