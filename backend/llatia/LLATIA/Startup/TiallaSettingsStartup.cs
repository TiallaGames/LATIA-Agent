using System.IO;
using Microsoft.Extensions.DependencyInjection;
using LLATIA.Core.Configuration;
using LLATIA.Services.Configuration;

namespace LLATIA.Startup
{
    public sealed record AppSettingsBundle(Services.AppSettings Settings, Services.AppSettingsStore Store);

    public static class TiallaSettingsStartup
    {
        public static AppSettingsBundle AddTiallaSettings(this IServiceCollection services)
        {
            var store = new Services.AppSettingsStore(Services.BackendStoragePaths.IsIsolated
                ? Path.Combine(Services.BackendStoragePaths.ApplicationDirectory, "settings.json") : null);

            var backupDir = Path.Combine(Path.GetDirectoryName(store.FilePath) ?? ".", "config-backups");
            var backups = new ConfigurationBackupService(backupDir);
            var migration = new ConfigurationMigrationService(AppConfigurationMigrations.All, backups);
            if (store.ProtectLegacyCredentials())
                migration.MigrateFile(store.FilePath);

            var settings = new Services.AppSettings();
            settings.ApplyData(store.Load());
            store.Attach(settings);

            services.AddSingleton(settings);
            services.AddSingleton(store);
            services.AddSingleton<IConfigurationBackupService>(backups);
            services.AddSingleton<IConfigurationMigrationService>(migration);
            services.AddSingleton<IConfigurationRecoveryService>(
                _ => new ConfigurationRecoveryService(settings, backups, store));
            return new AppSettingsBundle(settings, store);
        }
    }
}
