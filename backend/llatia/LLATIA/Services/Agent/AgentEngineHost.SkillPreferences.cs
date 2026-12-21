using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Config;

namespace LLATIA.Services.Agent;

public sealed partial class AgentEngineHost
{
    private sealed record SkillPreferences(IReadOnlySet<string> Disabled,IReadOnlyDictionary<string,IReadOnlyDictionary<string,bool>> Modes);
    private volatile SkillPreferences _skillPreferences=new(new HashSet<string>(StringComparer.Ordinal),new Dictionary<string,IReadOnlyDictionary<string,bool>>());
    private long _skillFilterGeneration;
    public async Task ReloadSkillPreferencesAsync(bool rescan, CancellationToken ct)
    {
        var configuration=await AgentConfigSnapshot.LoadAsync(Home,cancellationToken:ct).ConfigureAwait(false);
        _skillPreferences=ReadSkillPreferences(configuration);
        Interlocked.Increment(ref _skillFilterGeneration);
        if(rescan){_skillLibrary?.Refresh();foreach(var scope in _sessionSkillScopes.Values)scope.Library.Refresh();}
    }
    private static SkillPreferences ReadSkillPreferences(AgentConfigSnapshot config)
    {
        var disabled=config.Resolve("skills.disabled") is System.Collections.IEnumerable values&&values is not string
            ? values.Cast<object?>().Select(value=>Convert.ToString(value)??"").ToHashSet(StringComparer.Ordinal):new HashSet<string>(StringComparer.Ordinal);
        return new SkillPreferences(disabled,ReadSkillModes(config));
    }
    internal static IReadOnlyDictionary<string,IReadOnlyDictionary<string,bool>> ReadSkillModes(AgentConfigSnapshot config)
    {
        var result=new Dictionary<string,IReadOnlyDictionary<string,bool>>(StringComparer.Ordinal);
        if(config.Resolve("skills.mode_overrides") is IReadOnlyDictionary<string,object?> skills)
            foreach(var pair in skills)
                if(pair.Value is IReadOnlyDictionary<string,object?> modes)result[pair.Key]=modes.Where(mode=>mode.Key is "work" or "code" or "learn" or "chat").ToDictionary(mode=>mode.Key,mode=>ReadConfigurationBoolean(mode.Value),StringComparer.Ordinal);
        return result;
    }
    private bool SkillEnabledForSession(string sessionId,string name)
    {
        var preferences=_skillPreferences;
        if(preferences.Disabled.Contains(name))return false;
        var mode=_interactionProfiles.TryGetValue(sessionId,out var profile)?profile.Mode:"work";
        return !preferences.Modes.TryGetValue(name,out var modes)||!modes.TryGetValue(mode,out var enabled)||enabled;
    }
}
