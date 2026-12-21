using Microsoft.Extensions.DependencyInjection;
using LLATIA.Core.Artifacts;
using LLATIA.Core.Events;
using LLATIA.Core.Validation;
using LLATIA.Services;
using LLATIA.Services.Validation;

namespace LLATIA.Startup
{
    public static class TiallaValidationStartup
    {
        public static IServiceCollection AddTiallaConfigurationValidation(this IServiceCollection services, AppSettings settings)
        {
            services.AddSingleton<IConfigurationValidator>(sp => new ConfigurationValidationService(
                AppConfigurationValidators.Build(settings, sp),
                bus: sp.GetService<IDomainEventBus>(),
                artifacts: sp.GetService<IArtifactStore>()));

            return services;
        }
    }
}
