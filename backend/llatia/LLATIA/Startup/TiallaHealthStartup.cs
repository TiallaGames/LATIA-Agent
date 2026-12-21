using System;
using System.Threading;
using Microsoft.Extensions.DependencyInjection;
using LLATIA.Core.Artifacts;
using LLATIA.Core.Events;
using LLATIA.Core.Health;
using LLATIA.Services;
using LLATIA.Services.Health;

namespace LLATIA.Startup
{
    public static class TiallaHealthStartup
    {
        public static IServiceCollection AddTiallaHealth(this IServiceCollection services, AppSettings settings)
        {
            services.AddSingleton<IHealthService>(sp =>
            {
                var probeServices = new HealthProbeServiceProvider(sp);
                return new HealthService(
                    AppHealthProbes.Build(settings, probeServices),
                    policy: new HealthPolicy(),
                    bus: sp.GetService<IDomainEventBus>(),
                    artifacts: sp.GetService<IArtifactStore>(),
                    onStopping: probeServices.Stop);
            });
            return services;
        }

        private sealed class HealthProbeServiceProvider(IServiceProvider inner) : IServiceProvider
        {
            private int _stopping;

            public object? GetService(Type serviceType)
            {
                if (Volatile.Read(ref _stopping) != 0)
                    return null;

                try
                {
                    return inner.GetService(serviceType);
                }
                catch (ObjectDisposedException)
                {
                    return null;
                }
            }

            public void Stop() => Interlocked.Exchange(ref _stopping, 1);
        }
    }
}
