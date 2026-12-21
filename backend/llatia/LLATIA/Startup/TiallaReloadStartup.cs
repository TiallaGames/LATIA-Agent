using Microsoft.Extensions.DependencyInjection;
using LLATIA.Core.Configuration;
using LLATIA.Core.Events;
using LLATIA.Services;
using LLATIA.Services.Configuration;

namespace LLATIA.Startup
{
    public static class TiallaReloadStartup
    {
        public static IServiceCollection AddTiallaConfigurationReload(this IServiceCollection services, AppSettings settings)
        {
            services.AddSingleton<IConfigurationReloadService>(sp => new ConfigurationReloadService(
                settings,
                policy: new ConfigurationReloadPolicy(),
                bus: sp.GetService<IDomainEventBus>(),
                latestValidation: () => sp.GetService<Core.Validation.IConfigurationValidator>()?.LatestReport));
            return services;
        }
    }
}
