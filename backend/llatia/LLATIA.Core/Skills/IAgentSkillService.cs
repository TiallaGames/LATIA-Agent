
using System;
using System.Collections.Generic;

namespace LLATIA.Core.Skills;

public interface IAgentSkillService
{
    IReadOnlyList<AgentSkill> Skills { get; }

    IReadOnlyList<string> Errors { get; }

    bool CatalogEnabled { get; set; }

    AgentSkill? GetSkill(AgentSkillId id);

    AgentSkill? FindByName(string? nameOrId);

    void SetEnabled(AgentSkillId id, bool enabled);

    void Rescan();

    string GetSkillCatalogForPrompt(int maxChars = 1200, AgentSkillArea? area = null);

    AgentSkillExecutionResult LoadSkillInstructions(AgentSkillId id);

    AgentSkillDetails? GetSkillDetails(AgentSkillId id);

    AgentSkillInvocation? DetectExplicitInvocation(string? userText);

    event Action? SkillsChanged;
}
