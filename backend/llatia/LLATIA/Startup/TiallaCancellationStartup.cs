using Microsoft.Extensions.DependencyInjection;
using LLATIA.Core.Ai.Cancellation;
using LLATIA.Core.Events;

namespace LLATIA.Startup
{
    public static class TiallaCancellationStartup
    {
        public static IServiceCollection AddTiallaCancellationTracking(this IServiceCollection services)
        {
            services.AddSingleton<IInferenceCancellationTracker>(sp =>
                new InferenceCancellationTracker(sp.GetService<IDomainEventBus>()));
            return services;
        }
    }
}
