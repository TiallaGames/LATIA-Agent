using Microsoft.Extensions.DependencyInjection;
using LLATIA.Core.Ai;
using LLATIA.Core.Artifacts;
using LLATIA.Core.Events;
using LLATIA.Core.Memory;
using LLATIA.Services;

namespace LLATIA.Startup
{
    public static class TiallaMemoryServicesStartup
    {
        public static IServiceCollection AddTiallaMemoryServices(this IServiceCollection services, AppSettings settings)
        {
            services.AddSingleton<IEmbeddingProvider>(sp => new DedicatedGgufEmbeddingProvider(
                modelPathProvider: () => settings.EmbeddingModelPath,
                fallback: new SharedWeightsEmbeddingProvider(sp.GetRequiredService<SharedModelHost>())));

            services.AddSingleton<EmbeddingGateway>(sp =>
                new EmbeddingGateway(
                    sp.GetRequiredService<IEmbeddingProvider>(),
                    scheduler: sp.GetService<Core.Ai.Scheduling.IInferenceScheduler>(),
                    bus: sp.GetService<IDomainEventBus>()));

            services.AddSingleton<PersistentEmbeddingReconciler>();

            services.AddSingleton<Core.Memory.Profile.IMemoryProfileService>(sp =>
                new Core.Memory.Profile.MemoryProfileService(
                    sp.GetRequiredService<MemoryStore>(),
                    feedback: sp.GetService<Core.Memory.Feedback.IUserFeedbackService>(),
                    curator: sp.GetService<Core.Memory.Curator.IMemoryCurator>(),
                    personaProfiles: sp.GetService<Core.Persona.IPersonaProfileService>(),
                    bus: sp.GetService<IDomainEventBus>()));

            return services;
        }
    }
}
