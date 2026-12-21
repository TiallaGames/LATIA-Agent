using System;
using System.IO;
using Microsoft.Extensions.DependencyInjection;
using LLATIA.Core.DataLifecycle;
using LLATIA.Core.Events;
using LLATIA.Services;
using LLATIA.Services.DataLifecycle;

namespace LLATIA.Startup
{
    public static class TiallaDataLifecycleStartup
    {
        public static IServiceCollection AddTiallaDataLifecycle(this IServiceCollection services, AppSettings settings)
        {
            services.AddSingleton<IDataLifecycleService>(sp =>
            {
                var root = LLATIA.Services.BackendStoragePaths.DocumentsDirectory;
                return new DataLifecycleService(
                    AppDataLifecycleScopes.Build(settings, sp),
                    exportsRoot: Path.Combine(root, "exports"),
                    backupsRoot: Path.Combine(root, "backups"),
                    bus: sp.GetService<IDomainEventBus>());
            });
            return services;
        }
    }
}
