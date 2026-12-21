using Microsoft.Extensions.DependencyInjection;
using LLATIA.Core.Events;
using LLATIA.Core.Lifecycle;
using LLATIA.Services;
using LLATIA.Services.Lifecycle;

namespace LLATIA.Startup
{
    public static class TiallaLifecycleStartup
    {
        public static IServiceCollection AddTiallaLifecycle(this IServiceCollection services, AppSettings settings)
        {
            services.AddSingleton<IHostLifecycleService>(sp =>
            {
                var lifecycle = new HostLifecycleService(
                    policy: new LifecyclePolicy(),
                    bus: sp.GetService<IDomainEventBus>(),
                    requestHealthRefresh: () => sp.GetService<Core.Health.IHealthService>()?.RefreshSoon());
                foreach (var participant in AppLifecycleParticipants.Build(settings, sp))
                    lifecycle.RegisterParticipant(participant);
                return lifecycle;
            });
            return services;
        }
    }
}
