using Microsoft.Extensions.DependencyInjection;
using LLATIA.Core.Agentic;
using LLATIA.Core.Events;

namespace LLATIA.Startup
{
    public static class TiallaToolBoundaryStartup
    {
        public static IServiceCollection AddTiallaToolBoundary(this IServiceCollection services)
        {
            services.AddSingleton<ToolObservationBoundary>(sp => new ToolObservationBoundary(
                policy: new ToolObservationBoundaryPolicy(),
                bus: sp.GetService<IDomainEventBus>()));
            services.AddSingleton<IToolObservationRenderer>(sp => sp.GetRequiredService<ToolObservationBoundary>());

            return services;
        }
    }
}
