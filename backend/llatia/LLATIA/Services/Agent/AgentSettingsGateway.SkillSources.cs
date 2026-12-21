using System;
using System.IO;
using LLATIA.Agent.Skills;

namespace LLATIA.Services.Agent;

public sealed partial class AgentSettingsGateway
{
    private bool BundledSkillSource(SkillDocument document)
    {
        if(document.IsExternal||document.IsProject)return false;
        var relative=Path.GetRelativePath(Path.Combine(_home.Directory,"skills"),document.SkillDirectory);
        if(relative==".."||relative.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal)||Path.IsPathRooted(relative))return false;
        return File.Exists(Path.Combine(BundledSkillSeeder.DefaultAssetRoot,"bundled",relative,"SKILL.md"));
    }
}
