using System;
using Microsoft.Extensions.DependencyInjection;
using LLATIA.Core.Events;
using LLATIA.Core.Privacy;
using LLATIA.Services;

namespace LLATIA.Startup
{
    public static class TiallaPiiStartup
    {
        public static IServiceCollection AddTiallaPiiScrub(this IServiceCollection services, AppSettings settings)
        {
            services.AddSingleton<IPiiScrubber>(sp => new PiiScrubber(
                bus: sp.GetService<IDomainEventBus>(),
                livePolicy: () => new PiiScrubPolicy
                {
                    AskBeforeSensitiveMemory = settings.PiiAskBeforeSensitiveMemory,
                    RedactLocalPaths = settings.PiiRedactLocalPaths,
                }));
            return services;
        }
    }
}
