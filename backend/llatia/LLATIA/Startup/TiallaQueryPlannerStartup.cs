using Microsoft.Extensions.DependencyInjection;
using LLATIA.Core.Events;
using LLATIA.Core.Planning;
using LLATIA.Services;

namespace LLATIA.Startup
{
    public static class TiallaQueryPlannerStartup
    {
        public static IServiceCollection AddTiallaQueryPlanner(this IServiceCollection services, AppSettings settings)
        {
            services.AddSingleton<IQueryPlanner>(sp => new QueryPlannerService(
                enabled: () => settings.QueryPlannerEnabled,
                policy: new QueryPlanPolicy(),
                bus: sp.GetService<IDomainEventBus>()));

            return services;
        }
    }
}
