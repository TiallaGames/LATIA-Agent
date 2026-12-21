using System;
using Microsoft.Extensions.DependencyInjection;
using LLATIA.Core.Agents;
using LLATIA.Core.Ai;
using LLATIA.Core.Artifacts;
using LLATIA.Core.Automations;
using LLATIA.Core.Browser;
using LLATIA.Core.Checkpoints;
using LLATIA.Core.Events;
using LLATIA.Core.Memory;
using LLATIA.Core.Permissions;
using LLATIA.Agent.ArtifactGraph;

namespace LLATIA.Startup
{
    public static class TiallaArtifactsAndTracingStartup
    {
        public static IServiceCollection AddTiallaArtifactsAndTracing(this IServiceCollection services)
        {
            services.AddSingleton<ArtifactTraceStore>(_ =>
            {
                var root = LLATIA.Services.BackendStoragePaths.DocumentsDirectory;
                return new ArtifactTraceStore(System.IO.Path.Combine(root, "tialla-trace-store.db"), System.IO.Path.Combine(root, "artifacts"));
            });
            services.AddSingleton<IArtifactStore>(sp => sp.GetRequiredService<ArtifactTraceStore>());
            services.AddSingleton<ITraceStore>(sp => sp.GetRequiredService<ArtifactTraceStore>());
            services.AddSingleton<VisualEvaluationService>();
            services.AddSingleton<IArtifactGraphStore>(sp =>
                new ArtifactGraphStore(sp.GetRequiredService<IArtifactStore>()));
            services.AddSingleton<IArtifactVisualValidationService>(sp =>
                new ArtifactVisualValidationService(
                    sp.GetRequiredService<IArtifactStore>(),
                    sp.GetRequiredService<IArtifactGraphStore>(),
                    sp.GetRequiredService<VisualEvaluationService>()));
            services.AddSingleton<TraceArtifactBridge>(sp => new TraceArtifactBridge(
                sp.GetRequiredService<IArtifactStore>(), sp.GetRequiredService<ITraceStore>(),
                sp.GetService<IAgentTaskService>(), sp.GetService<IToolPermissionService>(),
                sp.GetService<IBrowserAutomationService>(), sp.GetService<IAutomationScheduler>()));

            services.AddSingleton<DomainEventPublisherBridge>(sp => new DomainEventPublisherBridge(
                sp.GetRequiredService<IDomainEventBus>(),
                sp.GetService<IAgentTaskService>(), sp.GetService<IToolPermissionService>(),
                sp.GetService<EngineLifecycleManager>(), sp.GetService<IAutomationScheduler>(),
                sp.GetService<IBrowserAutomationService>(), sp.GetService<IArtifactStore>(),
                sp.GetService<MemoryIngestionService>()));

            services.AddSingleton<Core.Agents.AgentTaskPersistenceBridge>(sp =>
                new Core.Agents.AgentTaskPersistenceBridge(
                    sp.GetRequiredService<IAgentTaskService>(),
                    sp.GetRequiredService<Core.Agents.IAgentTaskStore>(),
                    sp.GetService<IDomainEventBus>(),
                    sp.GetService<IArtifactStore>(),
                    sp.GetService<ICheckpointService>()));

            return services;
        }
    }
}
