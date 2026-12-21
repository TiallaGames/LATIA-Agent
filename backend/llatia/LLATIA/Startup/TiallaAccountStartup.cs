using System;
using System.IO;
using LLATIA.Core.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace LLATIA.Startup;

public static class TiallaAccountStartup
{
    public static IServiceCollection AddTiallaAccount(this IServiceCollection services)
    {
        services.AddSingleton<TiallaAccountClient>(_ => new TiallaAccountClient());
        services.AddSingleton<TiallaAccountService>(sp =>
        {
            ISecureTokenVault vault = (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
                ? new WindowsDpapiTokenVault(Path.Combine(
                    LLATIA.Services.BackendStoragePaths.ApplicationDirectory, "Identity", "tialla-account-v1.bin"))
                : new InMemoryTokenVault();
            return new TiallaAccountService(sp.GetRequiredService<TiallaAccountClient>(), vault);
        });
        services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<TiallaAccountService>());
        return services;
    }
}
