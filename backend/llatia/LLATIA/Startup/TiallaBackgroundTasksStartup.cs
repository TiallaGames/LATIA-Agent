using Microsoft.Extensions.DependencyInjection;
using LLATIA.Core.Background;
using LLATIA.Core.Events;
using LLATIA.Services;
using LLATIA.Services.Background;

namespace LLATIA.Startup
{
    public static class TiallaBackgroundTasksStartup
    {
        public static IServiceCollection AddTiallaBackgroundTasks(this IServiceCollection services, AppSettings settings)
        {
            services.AddSingleton<IBackgroundTaskSupervisor>(sp =>
            {
                var supervisor = new BackgroundTaskSupervisor(sp.GetService<IDomainEventBus>(),
                    correlation: sp.GetService<Core.Correlation.ICorrelationContextFactory>(),
                    resources: sp.GetService<Core.Scheduling.IAgentResourceScheduler>(),
                    contexts: sp.GetService<Core.Execution.IExecutionContextFactory>());
                foreach (var registration in AppBackgroundTasks.Build(settings, sp))
                    supervisor.Register(registration);
                return supervisor;
            });
            return services;
        }
    }
}
