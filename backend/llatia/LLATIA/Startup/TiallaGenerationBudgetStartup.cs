using Microsoft.Extensions.DependencyInjection;
using LLATIA.Core.Events;
using LLATIA.Core.Generation;

namespace LLATIA.Startup
{
    public static class TiallaGenerationBudgetStartup
    {
        public static IServiceCollection AddTiallaGenerationBudget(this IServiceCollection services, Services.AppSettings settings)
        {
            services.AddSingleton<IGenerationBudgetService>(sp =>
                new GenerationBudgetService(GenerationBudgetPolicy.Default, sp.GetService<IDomainEventBus>()));
            return services;
        }
    }
}
