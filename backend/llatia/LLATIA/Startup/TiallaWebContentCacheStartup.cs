using System;
using Microsoft.Extensions.DependencyInjection;
using LLATIA.Core.Events;
using LLATIA.Core.Web;

namespace LLATIA.Startup
{
    public static class TiallaWebContentCacheStartup
    {
        public static IServiceCollection AddTiallaWebContentCache(this IServiceCollection services)
        {
            services.AddSingleton<IWebContentCanonicalizer>(_ => new WebContentCanonicalizer());
            services.AddSingleton<IWebContentCache>(sp =>
            {
                var root = LLATIA.Services.BackendStoragePaths.DocumentsDirectory;
                return new WebContentCache(
                    System.IO.Path.Combine(root, "tialla-web-cache.db"),
                    policy: new WebContentRetentionPolicy(),
                    canonicalizer: sp.GetRequiredService<IWebContentCanonicalizer>(),
                    bus: sp.GetService<IDomainEventBus>());
            });

            return services;
        }
    }
}
