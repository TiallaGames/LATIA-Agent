using System;
using System.IO;
using Microsoft.Extensions.DependencyInjection;
using LLATIA.Agent.Config;
using LLATIA.Core.Events;
using LLATIA.Core.Trust;
using LLATIA.Services;
using SharedTrust = LLATIA.Trust;

namespace LLATIA.Startup
{
    public static class TiallaTrustPipelineStartup
    {
        public static IServiceCollection AddTiallaTrustPipeline(this IServiceCollection services, AppSettings settings)
        {
            services.AddSingleton<SharedTrust.IQuarantineStore>(_ =>
            {
                var home = AgentHome.Resolve();
                var store = new SharedTrust.QuarantineStore(
                    Path.Combine(home.Directory, "trust", "quarantine.db"));
                store.ImportFrom(Path.Combine(
                    LLATIA.Services.BackendStoragePaths.DocumentsDirectory,
                    "quarantine.db"));
                return store;
            });

            services.AddSingleton<IQuarantineStore>(sp =>
                new QuarantineStore(
                    sp.GetRequiredService<SharedTrust.IQuarantineStore>(),
                    sp.GetService<IDomainEventBus>()));

            services.AddSingleton<IMemoryWriteGate>(sp =>
                new MemoryWriteGate(
                    piiScrubber: sp.GetService<Core.Privacy.IPiiScrubber>(),
                    quarantineStore: sp.GetService<IQuarantineStore>(),
                    securityPolicy: sp.GetService<Core.Security.ISecurityPolicyCenter>(),
                    bus: sp.GetService<IDomainEventBus>()));

            services.AddSingleton<IContaminationScanner>(sp =>
                new ContaminationScanner(
                    store: sp.GetService<Core.Memory.MemoryStore>(),
                    piiScrubber: sp.GetService<Core.Privacy.IPiiScrubber>(),
                    quarantineStore: sp.GetService<IQuarantineStore>(),
                    checkpointService: sp.GetService<Core.Checkpoints.ICheckpointService>(),
                    bus: sp.GetService<IDomainEventBus>()));

            return services;
        }
    }
}
