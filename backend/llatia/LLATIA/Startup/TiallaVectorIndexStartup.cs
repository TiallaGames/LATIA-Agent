using Microsoft.Extensions.DependencyInjection;
using LLATIA.Core.Events;
using LLATIA.Core.Memory;
using LLATIA.Core.Memory.Vector;

namespace LLATIA.Startup
{
    public static class TiallaVectorIndexStartup
    {
        public static IServiceCollection AddTiallaVectorIndex(this IServiceCollection services)
        {
            services.AddSingleton<IVectorIndexProvider>(sp => new VectorIndexProvider(
                sp.GetRequiredService<MemoryStore>(),
                policy: new VectorIndexPolicy(),
                bus: sp.GetService<IDomainEventBus>()));

            services.AddSingleton<ISemanticSearchProvider>(sp => new VectorIndexedSemanticSearchProvider(
                sp.GetRequiredService<IVectorIndexProvider>(),
                sp.GetRequiredService<MemoryStore>(),
                fallback: new BruteForceSemanticSearchProvider(sp.GetRequiredService<MemoryStore>())));

            return services;
        }
    }
}
