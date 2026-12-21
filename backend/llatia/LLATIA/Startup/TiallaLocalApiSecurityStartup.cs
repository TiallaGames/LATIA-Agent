using System;
using System.IO;
using Microsoft.Extensions.DependencyInjection;
using LLATIA.Core.Api;
using LLATIA.Core.Events;
using LLATIA.Services;

namespace LLATIA.Startup
{
    public static class TiallaLocalApiSecurityStartup
    {
        public static IServiceCollection AddTiallaLocalApiSecurity(this IServiceCollection services, AppSettings settings)
        {
            var root = LLATIA.Services.BackendStoragePaths.DocumentsDirectory;

            services.AddSingleton<ILocalApiSecurityGateway>(sp =>
            {
                var gateway = new LocalApiSecurityGateway(
                    policy: () => new LocalApiSecurityPolicy
                    {
                        AllowlistMode = !EmbeddedHost.Active && settings.LocalApiAllowlistMode,
                        EmbeddingsEnabled = true,
                        Exposure = new LocalApiExposurePolicy
                        { NonLoopbackExplicitlyEnabled = !EmbeddedHost.Active && settings.LocalApiAllowNonLoopback },
                        Cors = new LocalApiCorsPolicy
                        {
                            Enabled = !string.IsNullOrWhiteSpace(settings.LocalApiCorsOrigins),
                            AllowedOrigins = (settings.LocalApiCorsOrigins ?? "")
                                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                        },
                    },
                    statePath: EmbeddedHost.Active ? null : Path.Combine(root, "localapi-gateway.json"),
                    bus: sp.GetService<IDomainEventBus>());

                void EnsureAccessKey()
                {
                    if (!EmbeddedHost.Active && settings.EnableLocalApi && !gateway.UsesGatewayKeys && string.IsNullOrWhiteSpace(settings.LocalApiKey))
                    {
                        try
                        {
                            var (_, raw) = gateway.GenerateKey("default");
                            settings.LocalApiKey = raw;
                        }
                        catch (IOException)
                        {
                            settings.EnableLocalApi = false;
                            System.Diagnostics.Debug.WriteLine("[LocalApi] Key storage unavailable; API disabled.");
                        }
                    }
                }

                settings.LocalApiSettingsChanged += EnsureAccessKey;
                EnsureAccessKey();
                return gateway;
            });

            return services;
        }
    }
}
