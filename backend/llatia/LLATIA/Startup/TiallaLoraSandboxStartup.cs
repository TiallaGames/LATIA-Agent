using Microsoft.Extensions.DependencyInjection;
using LLATIA.Core.Agents;
using LLATIA.Core.Ai;
using LLATIA.Core.Artifacts;
using LLATIA.Core.Checkpoints;
using LLATIA.Core.Events;
using LLATIA.Core.Permissions;
using LLATIA.Core.Persona;

namespace LLATIA.Startup
{
    public static class TiallaLoraSandboxStartup
    {
        public static IServiceCollection AddTiallaLoraSandbox(this IServiceCollection services)
        {
            services.AddSingleton<ILoraTrainingSandbox>(sp => new LoraTrainingSandbox(
                policy: new LoraTrainingSandboxPolicy(),
                permissions: sp.GetService<IToolPermissionService>(),
                tasks: sp.GetService<IAgentTaskService>(),
                artifacts: sp.GetService<IArtifactStore>(),
                checkpoints: sp.GetService<ICheckpointService>(),
                bus: sp.GetService<IDomainEventBus>(),
                lora: sp.GetService<LoraWrapper>(),
                factory: sp.GetService<AiEngineFactory>()));

            return services;
        }
    }
}
