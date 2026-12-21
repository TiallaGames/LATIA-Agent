using System;
using System.IO;
using Microsoft.Extensions.DependencyInjection;
using LLATIA.Core.Events;
using LLATIA.Core.Learning;
using LLATIA.Services;

namespace LLATIA.Startup
{
    public static class TiallaAgentLearningStartup
    {
        public static IServiceCollection AddTiallaAgentLearning(this IServiceCollection services, AppSettings settings)
        {
            services.AddSingleton<IAgentLearningService>(sp =>
            {
                var root = LLATIA.Services.BackendStoragePaths.DocumentsDirectory;
                return new AgentLearningService(
                    databasePath: Path.Combine(root, "learning.db"),
                    policy: () => new LearningPolicy
                    {
                        EnableAutomaticLearning = settings.EnableAgentLearning,
                        AskBeforeLearning = settings.AgentLearningAskFirst,
                        AutoApplyLowRiskMemory = settings.AgentLearningAutoApplyMemory,
                    },
                    redaction: sp.GetService<Core.Redaction.IRedactionService>(),
                    piiScrubber: sp.GetService<Core.Privacy.IPiiScrubber>(),
                    securityPolicy: sp.GetService<Core.Security.ISecurityPolicyCenter>(),
                    memoryStore: sp.GetService<Core.Memory.MemoryStore>(),
                    skillLearning: sp.GetService<Core.Skills.Learning.ISkillLearningService>(),
                    artifactStore: sp.GetService<Core.Artifacts.IArtifactStore>(),
                    checkpointService: sp.GetService<Core.Checkpoints.ICheckpointService>(),
                    bus: sp.GetService<IDomainEventBus>(),
                    tasks: sp.GetService<Core.Agents.IAgentTaskService>(),
                    evalsFolder: Path.Combine(root, "Evals"),
                    executionGuard: sp.GetService<Core.Permissions.IExecutionBoundaryGuard>(),
                    writeGate: sp.GetService<Core.Trust.IMemoryWriteGate>(),
                    quarantineStore: sp.GetService<Core.Trust.IQuarantineStore>());
            });

            services.AddSingleton<LearningTriggers>(sp => new LearningTriggers(
                sp.GetRequiredService<IAgentLearningService>(),
                sp.GetService<IDomainEventBus>(),
                enabled: () => settings.EnableAgentLearning,
                ingestion: sp.GetService<Core.Memory.MemoryIngestionService>()));
            services.AddHostedService(sp => sp.GetRequiredService<LearningTriggers>());

            return services;
        }
    }
}
