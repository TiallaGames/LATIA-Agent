using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using LLATIA.Core.Configuration;

namespace LLATIA.Services.Configuration
{
    public sealed class ConfigurationRecoveryService : IConfigurationRecoveryService
    {
        private static readonly IReadOnlyList<string> Resettable = new[]
        {
            nameof(AppSettings.ModelRepositoryPath), nameof(AppSettings.EmbeddingModelPath),
            nameof(AppSettings.AgenticWorkspaceRoot), nameof(AppSettings.LocalApiPort),
            nameof(AppSettings.BrowserDriverMode),
            nameof(AppSettings.UiLanguage),
            nameof(AppSettings.ApiBaseUrl),
            nameof(AppSettings.ModelName), nameof(AppSettings.PromptTemplateOverride),
            nameof(AppSettings.ModelLoadMode),
        };

        private static readonly HashSet<string> RestartKeys = new(StringComparer.Ordinal)
        {
            nameof(AppSettings.AgenticWorkspaceRoot), nameof(AppSettings.ModelRepositoryPath),
        };

        private readonly AppSettings _settings;
        private readonly IConfigurationBackupService _backups;
        private readonly AppSettingsStore _store;

        public ConfigurationRecoveryService(AppSettings settings, IConfigurationBackupService backups, AppSettingsStore store)
        {
            _settings = settings;
            _backups = backups;
            _store = store;
        }

        public IReadOnlyList<ConfigurationBackupInfo> Backups => _backups.List();

        public IReadOnlyList<string> ResettableKeys => Resettable;

        public ConfigurationRecoveryActionResult RestoreLatestBackup() => _store.RestoreLatestBackup(_backups);

        public ConfigurationRecoveryActionResult ResetSettingToDefault(string settingKey)
        {
            if (string.IsNullOrWhiteSpace(settingKey) || !Resettable.Contains(settingKey, StringComparer.Ordinal))
                return new ConfigurationRecoveryActionResult(false, false, "That setting cannot be reset here.");
            try
            {
                var liveProp = typeof(AppSettings).GetProperty(settingKey, BindingFlags.Public | BindingFlags.Instance);
                var dataProp = typeof(AppSettingsData).GetProperty(settingKey, BindingFlags.Public | BindingFlags.Instance);
                if (liveProp is null || dataProp is null || !liveProp.CanWrite)
                    return new ConfigurationRecoveryActionResult(false, false, "That setting cannot be reset here.");

                var defaultValue = dataProp.GetValue(new AppSettingsData());
                liveProp.SetValue(_settings, defaultValue);
                var restart = RestartKeys.Contains(settingKey);
                return new ConfigurationRecoveryActionResult(true, restart,
                    restart ? $"Reset “{settingKey}” to its default. Restart to fully apply."
                            : $"Reset “{settingKey}” to its default.");
            }
            catch (Exception ex) { return new ConfigurationRecoveryActionResult(false, false, "Reset failed: " + ex.GetType().Name); }
        }
    }
}
