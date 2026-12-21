using Microsoft.Extensions.DependencyInjection;
using LLATIA.Core.Correlation;
using LLATIA.Core.Events;
using LLATIA.Core.Execution;

namespace LLATIA.Startup
{
    public static class TiallaExecutionContextStartup
    {
        public static IServiceCollection AddTiallaExecutionContexts(this IServiceCollection services)
        {
            services.AddSingleton<ExecutionContextFactory>(sp => new ExecutionContextFactory(
                sp.GetService<ICorrelationContextAccessor>(),
                sp.GetService<IDomainEventBus>()));
            services.AddSingleton<IExecutionContextFactory>(sp => sp.GetRequiredService<ExecutionContextFactory>());
            services.AddSingleton<IExecutionContextRegistry>(sp => sp.GetRequiredService<ExecutionContextFactory>());
            return services;
        }
    }
}
