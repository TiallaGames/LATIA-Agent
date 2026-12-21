using Microsoft.Extensions.DependencyInjection;
using LLATIA.Core.Events;
using LLATIA.Core.Memory.Rerank;
using LLATIA.Services;

namespace LLATIA.Startup
{
    public static class TiallaRerankerStartup
    {
        public static IServiceCollection AddTiallaReranker(this IServiceCollection services, AppSettings settings)
        {
            services.AddSingleton<IRerankerProvider>(sp => new RerankerProvider(
                enabled: () => settings.RerankerEnabled,
                policy: new RerankPolicy(),
                bus: sp.GetService<IDomainEventBus>()));

            return services;
        }
    }
}
