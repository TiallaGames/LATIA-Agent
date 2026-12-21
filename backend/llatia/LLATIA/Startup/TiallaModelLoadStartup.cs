using System;
using Microsoft.Extensions.DependencyInjection;
using LLATIA.Core.Ai.Loading;
using LLATIA.Core.Events;
using LLATIA.Services;

namespace LLATIA.Startup
{
    public static class TiallaModelLoadStartup
    {
        public static IServiceCollection AddTiallaModelLoadFallback(this IServiceCollection services, AppSettings settings)
        {
            services.AddSingleton<IModelLoadFallbackService>(sp => new ModelLoadFallbackService(
                policyProvider: () =>
                {
                    var mode = Enum.TryParse<ModelLoadMode>(settings.ModelLoadMode, true, out var m) ? m : ModelLoadMode.AutoFallback;
                    return new ModelLoadPolicy
                    {
                        Mode = mode,
                        AllowCpuFallback = NativeBackendPolicy.AllowsCpuRetry(mode) || settings.AllowCpuFallback,
                        LoraPolicy = Enum.TryParse<LoraFailurePolicy>(settings.LoraFailurePolicy, true, out var l) ? l : LoraFailurePolicy.FailWholeLoad,
                    };
                },
                bus: sp.GetService<IDomainEventBus>()));
            return services;
        }
    }
}
