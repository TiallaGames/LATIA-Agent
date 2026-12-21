using System;
using System.IO;
using Microsoft.Extensions.DependencyInjection;
using LLATIA.Core.Events;
using LLATIA.Core.Extensions.SupplyChain;
using LLATIA.Services;

namespace LLATIA.Startup
{
    public static class TiallaExtensionSupplyChainStartup
    {
        public static IServiceCollection AddTiallaExtensionSupplyChain(this IServiceCollection services, AppSettings settings)
        {
            var root = LLATIA.Services.BackendStoragePaths.DocumentsDirectory;

            services.AddSingleton<IExtensionSupplyChainService>(sp => new ExtensionSupplyChainService(
                databasePath: Path.Combine(root, "extension-supplychain.db"),
                managedRoot: Path.Combine(root, "Extensions"),
                signatureVerifier: new NullExtensionSignatureVerifier(),
                piiScrubber: sp.GetService<Core.Privacy.IPiiScrubber>(),
                checkpointService: sp.GetService<Core.Checkpoints.ICheckpointService>(),
                bus: sp.GetService<IDomainEventBus>(),
                appVersion: static () => typeof(BackendHost).Assembly.GetName().Version ?? new Version(0, 0, 0)));

            services.AddSingleton<IExtensionPreInstallValidator>(sp =>
                (ExtensionSupplyChainService)sp.GetRequiredService<IExtensionSupplyChainService>());

            return services;
        }
    }
}
