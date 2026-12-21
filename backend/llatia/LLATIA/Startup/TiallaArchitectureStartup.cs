using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using LLATIA.Core.Architecture;
using LLATIA.Core.Events;
using LLATIA.Services;

namespace LLATIA.Startup
{
    public static class TiallaArchitectureStartup
    {
        public static IServiceCollection AddTiallaArchitectureLedger(this IServiceCollection services, AppSettings settings)
        {
            services.AddSingleton(_ => Services.Architecture.AppCapabilityDescriptors.Build());

            services.AddSingleton<IArchitectureVerifier>(sp => new ArchitectureVerifier(
                manifestSource: static () => CapabilityManifestStore.LoadDefault(),
                descriptorProviders: () => sp.GetServices<ICapabilityDescriptorProvider>().ToList(),
                services: sp,
                artifactStore: sp.GetService<Core.Artifacts.IArtifactStore>(),
                bus: sp.GetService<IDomainEventBus>()));

            services.AddSingleton<IStartupInitializer>(sp => new ArchitectureStartupInitializer(sp));

            return services;
        }

        private sealed class ArchitectureStartupInitializer : IStartupInitializer
        {
            private readonly IServiceProvider _services;
            public ArchitectureStartupInitializer(IServiceProvider services) => _services = services;

            public string Name => "ArchitectureLedger";

            public void Initialize(IHost host)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(20)).ConfigureAwait(false);
                        var verifier = _services.GetService<IArchitectureVerifier>();
                        if (verifier is null) return;
                        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                        await verifier.VerifyAsync(cancellationToken: cts.Token).ConfigureAwait(false);
                    }
                    catch {                                                              }
                });
            }
        }
    }
}
