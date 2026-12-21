using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Services.Agent;

public sealed partial class AgentSettingsGateway
{
    public async Task<IReadOnlyDictionary<string,IReadOnlyDictionary<string,bool>>> GetSkillModesAsync(CancellationToken cancellationToken = default)
        => AgentEngineHost.ReadSkillModes(await LoadAsync(cancellationToken).ConfigureAwait(false));
    public async Task SetSkillModeAsync(string name,string mode,bool enabled,CancellationToken cancellationToken = default)
    {
        if(mode is not ("work" or "chat" or "code" or "learn"))throw new ArgumentException("Unknown skill mode.");
        if(!CreateSkillLibrary().TryGet(name,out _))throw new ArgumentException("Unknown skill.");
        await WithWriteLockAsync(async()=>{
            var modes=(await GetSkillModesAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(pair=>pair.Key,pair=>pair.Value,StringComparer.Ordinal);
            var values=modes.TryGetValue(name,out var current)?current.ToDictionary(pair=>pair.Key,pair=>pair.Value,StringComparer.Ordinal):new Dictionary<string,bool>(StringComparer.Ordinal);
            values[mode]=enabled;modes[name]=values;
            await _config.SetAsync("skills.mode_overrides",modes,cancellationToken).ConfigureAwait(false);
        },cancellationToken).ConfigureAwait(false);
        if(_host is not null)await _host.ReloadSkillPreferencesAsync(false,cancellationToken).ConfigureAwait(false);
        PublishConfigurationChanged("skills.mode_overrides");
    }
}
