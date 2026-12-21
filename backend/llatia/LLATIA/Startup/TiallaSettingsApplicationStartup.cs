using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using LLATIA.Core.Configuration;
using LLATIA.Core.Events;
using LLATIA.Services;
using LLATIA.Services.Configuration;

namespace LLATIA.Startup
{
    public static class TiallaSettingsApplicationStartup
    {
        public static IServiceCollection AddTiallaSettingsApplication(this IServiceCollection services, AppSettings settings)
        {
            services.AddSingleton<ISettingsApplicationService>(sp =>
            {
                var reload = sp.GetRequiredService<IConfigurationReloadService>();
                var descriptors = AppSettingDescriptors.Build(settings, reload);

                var adapters = new List<IRuntimeRebuildAdapter>
                {
                    new DelegateRuntimeRebuildAdapter("local-api-rebind",
                        new[] { nameof(AppSettings.EnableLocalApi), nameof(AppSettings.LocalApiPort) },
                        new[] { "OpenAiServer" },
                        _ => { settings.RaiseLocalApiSettingsChanged(); return Task.FromResult("local API rebound to current settings"); }),
                    new DelegateRuntimeRebuildAdapter("browser-policy",
                        new[] { nameof(AppSettings.BrowserDriverMode) },
                        new[] { "BrowserAutomation" },
                        _ => { settings.RaiseBrowserSettingsChanged(); return Task.FromResult("browser URL policy + driver re-applied for new sessions"); }),
                };

                return new SettingsApplicationService(
                    descriptors,
                    adapters,
                    restart: () => { sp.GetRequiredService<IHostApplicationLifetime>().StopApplication(); return true; },
                    bus: sp.GetService<IDomainEventBus>());
            });

            services.AddSingleton<IStartupInitializer, SettingsApplicationBridge>();
            return services;
        }

        private sealed class SettingsApplicationBridge : IStartupInitializer
        {
            public string Name => "settings-application-bridge";

            public void Initialize(IHost host)
            {
                var reload = host.Services.GetService<IConfigurationReloadService>();
                var apply = host.Services.GetService<ISettingsApplicationService>();
                if (reload is null || apply is null) return;

                void Sync()
                {
                    try
                    {
                        var pendingKeys = new HashSet<string>(reload.PendingRestart.PendingKeys, StringComparer.Ordinal);
                        foreach (var key in pendingKeys)
                        {
                            var d = apply.Describe(key);
                            if (d is { Behavior: SettingApplyBehavior.RestartRequired })
                                apply.NotePending(key, d.CurrentValueSummary?.Invoke() ?? "");
                        }
                        foreach (var p in apply.Pending)
                            if (!pendingKeys.Contains(p.Key)) apply.ClearPending(p.Key);
                    }
                    catch {                                                 }
                }

                reload.Changed += Sync;
                Sync();
            }
        }
    }
}
