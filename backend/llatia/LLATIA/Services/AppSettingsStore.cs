using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Checkpoints;
using LLATIA.Core.Configuration;

namespace LLATIA.Services
{
    public sealed class AppSettingsStore : IDisposable
    {
        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
        private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        private static readonly TimeSpan SaveDelay = TimeSpan.FromMilliseconds(750);

        private readonly string _path;
        private readonly object _sync = new();
        private static readonly byte[] ApiKeyEntropy = Encoding.UTF8.GetBytes("LLATIA.LocalApiKey.v1");
        private static readonly byte[] GatewayTokenEntropy = Encoding.UTF8.GetBytes("LLATIA.AgentGatewayToken.v1");
        private AppSettings? _settings;
        private string? _unreadableProtectedKey;
        private Timer? _debounce;
        private volatile bool _disposed;
        private bool _restorePending;

        public ICheckpointService? Checkpoints { get; set; }
        private DateTimeOffset _lastCheckpointUtc = DateTimeOffset.MinValue;

        public AppSettingsStore(string? path = null)
        {
            _path = string.IsNullOrWhiteSpace(path)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LLATIA", "settings.json")
                : path!;
        }

        public string FilePath => _path;

        internal bool ProtectLegacyCredentials()
        {
            try
            {
                if (!File.Exists(_path)) return true;
                if (JsonNode.Parse(File.ReadAllText(_path, Utf8)) is not JsonObject json) return true;
                var changed = ProtectLegacyCredential(json, nameof(AppSettingsData.LocalApiKey),
                    nameof(AppSettingsData.ProtectedLocalApiKey), ApiKeyEntropy);
                changed |= ProtectLegacyCredential(json, nameof(AppSettingsData.AgentGatewayToken),
                    nameof(AppSettingsData.ProtectedAgentGatewayToken), GatewayTokenEntropy);
                foreach (var property in json.Select(pair => pair.Key).Where(AppSettings.RetiredSettings.Contains).ToArray())
                    changed |= json.Remove(property);

                if (changed) WriteSettingsFile(json.ToJsonString(JsonOptions));
                return true;
            }
            catch (JsonException)
            {
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool ProtectLegacyCredential(JsonObject settings, string property, string protectedProperty, byte[] entropy)
        {
            var names = settings.Select(pair => pair.Key)
                .Where(name => string.Equals(name, property, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (names.Length == 0) return false;

            var value = settings[property] ?? settings[names[0]];
            if (value is JsonValue jsonValue && jsonValue.TryGetValue<string>(out var secret) && !string.IsNullOrWhiteSpace(secret))
            {
                settings[protectedProperty] = ProtectCredential(secret, entropy);
                LLATIA.Trust.SecretRedactor.RememberKnownSecret(secret);
            }
            foreach (var name in names) settings.Remove(name);
            return true;
        }

        public AppSettingsData Load()
        {
            try
            {
                if (File.Exists(_path))
                {
                    var data = JsonSerializer.Deserialize<AppSettingsData>(File.ReadAllText(_path, Utf8), JsonOptions);
                    if (data is not null)
                    {
                        if (!string.IsNullOrEmpty(data.ProtectedLocalApiKey))
                        {
                            try
                            {
                                data.LocalApiKey = UnprotectCredential(data.ProtectedLocalApiKey, ApiKeyEntropy);
                            }
                            catch (Exception ex) when (ex is CryptographicException or FormatException or PlatformNotSupportedException)
                            {
                                if (string.IsNullOrEmpty(data.LocalApiKey))
                                {
                                    _unreadableProtectedKey = data.ProtectedLocalApiKey;
                                    data.EnableLocalApi = false;
                                }
                            }
                        }
                        if (!string.IsNullOrEmpty(data.ProtectedAgentGatewayToken))
                        {
                            try
                            {
                                data.AgentGatewayToken = UnprotectCredential(data.ProtectedAgentGatewayToken, GatewayTokenEntropy);
                            }
                            catch (Exception ex) when (ex is CryptographicException or FormatException or PlatformNotSupportedException)
                            {
                            }
                        }
                        LLATIA.Trust.SecretRedactor.RememberKnownSecret(data.AgentGatewayToken);
                        return data;
                    }
                }
            }
            catch
            {
            }
            return new AppSettingsData();
        }

        public void Attach(AppSettings settings)
        {
            if (_disposed) return;
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            settings.Changed += OnSettingsChanged;
        }

        private void OnSettingsChanged()
        {
            if (_disposed) return;
            lock (_sync)
            {
                if (_restorePending) return;
                _debounce ??= new Timer(_ => SaveNow(), null, Timeout.Infinite, Timeout.Infinite);
                try { _debounce.Change(SaveDelay, Timeout.InfiniteTimeSpan); }
                catch (ObjectDisposedException) {                          }
            }
        }

        public void Flush() => SaveNow();

        internal ConfigurationRecoveryActionResult RestoreLatestBackup(IConfigurationBackupService backups)
        {
            lock (_sync)
            {
                if (_restorePending)
                    return new(false, true, "Restart LLATIA to apply the settings already restored.");
                if (_settings is not { } live || _disposed)
                    return new(false, false, "The settings store is unavailable.");

                try
                {
                    var snapshot = backups.List().FirstOrDefault();
                    if (snapshot is null)
                        return new(false, false, "No configuration backup is available to restore.");

                    if (JsonNode.Parse(File.ReadAllText(snapshot.Path, Utf8)) is not JsonObject restored)
                        return new(false, false, "The latest backup does not contain a settings object.");

                    foreach (var name in restored.Select(pair => pair.Key).Where(
                        key => AppSettings.CredentialSettings.Contains(key) || AppSettings.RetiredSettings.Contains(key)).ToArray())
                        restored.Remove(name);

                    var enabledKey = nameof(AppSettingsData.EnableLocalApi);
                    var secured = new AppSettingsData
                    {
                        LocalApiKey = live.LocalApiKey,
                        EnableLocalApi = restored[enabledKey]?.GetValue<bool>() ?? false,
                    };
                    PrepareCredentialsForSave(secured, live.AgentGatewayToken);
                    if (secured.ProtectedLocalApiKey is { } apiKey)
                        restored[nameof(AppSettingsData.ProtectedLocalApiKey)] = apiKey;
                    if (secured.ProtectedAgentGatewayToken is { } token)
                        restored[nameof(AppSettingsData.ProtectedAgentGatewayToken)] = token;
                    if (_unreadableProtectedKey is not null)
                        restored[enabledKey] = secured.EnableLocalApi;

                    var text = restored.ToJsonString(JsonOptions);
                    JsonSerializer.Deserialize<AppSettingsData>(text, JsonOptions);
                    if (!TryBackUpLiveSettings(live, backups))
                        return new(false, false, "The current settings could not be backed up. Restore was canceled.");

                    WriteRestoredSettingsFile(text);
                    return new(true, true,
                        $"Restored the backup from {snapshot.CreatedUtc.ToLocalTime():MMM d, HH:mm}. Restart LLATIA before making more settings changes.");
                }
                catch (Exception ex)
                {
                    return new(false, false, "Restore failed: " + ex.GetType().Name);
                }
            }
        }

        private bool TryBackUpLiveSettings(AppSettings live, IConfigurationBackupService backups)
        {
            var data = live.ToData();
            PrepareCredentialsForSave(data, live.AgentGatewayToken);
            var directory = Path.GetDirectoryName(Path.GetFullPath(_path))!;
            Directory.CreateDirectory(directory);
            var temporaryPath = Path.Combine(directory, "settings-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                File.WriteAllText(temporaryPath, JsonSerializer.Serialize(data, JsonOptions), Utf8);
                return backups.CreateBackup(temporaryPath, "pre-restore") is not null;
            }
            finally
            {
                try { File.Delete(temporaryPath); } catch { }
            }
        }

        private void WriteRestoredSettingsFile(string text)
        {
            WriteSettingsFile(text);
            _restorePending = true;
        }

        private void SaveNow()
        {
            var settings = _settings;
            if (settings is null) return;

            lock (_sync)
            {
                if (_restorePending) return;
                try
                {
                    var data = settings.ToData();
                    PrepareCredentialsForSave(data, settings.AgentGatewayToken);
                    TryCheckpointPrevious();
                    WriteSettingsFile(JsonSerializer.Serialize(data, JsonOptions));
                    if (!string.IsNullOrEmpty(settings.LocalApiKey)) _unreadableProtectedKey = null;
                }
                catch
                {
                }
            }
        }

        private void PrepareCredentialsForSave(AppSettingsData data, string gatewayToken)
        {
            data.ProtectedLocalApiKey = !string.IsNullOrEmpty(data.LocalApiKey)
                ? ProtectCredential(data.LocalApiKey, ApiKeyEntropy)
                : _unreadableProtectedKey;
            data.LocalApiKey = null;
            data.AgentGatewayToken = null;
            data.ProtectedAgentGatewayToken = string.IsNullOrWhiteSpace(gatewayToken)
                ? null
                : ProtectCredential(gatewayToken, GatewayTokenEntropy);
            if (_unreadableProtectedKey is not null && data.ProtectedLocalApiKey == _unreadableProtectedKey)
                data.EnableLocalApi = false;
        }

        private void WriteSettingsFile(string json)
        {
            var directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var tempFile = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(tempFile, json, Utf8);
                File.Move(tempFile, _path, overwrite: true);
            }
            finally
            {
                try { File.Delete(tempFile); } catch { }
            }
        }

        private static string ProtectCredential(string value, byte[] entropy)
        {
            if (!LLATIA.Core.Identity.PlatformProtectedData.IsSupported) throw new PlatformNotSupportedException();
            byte[] plaintext = Utf8.GetBytes(value);
            try { return Convert.ToBase64String(LLATIA.Core.Identity.PlatformProtectedData.Protect(plaintext, entropy, DataProtectionScope.CurrentUser)); }
            finally { CryptographicOperations.ZeroMemory(plaintext); }
        }

        private static string UnprotectCredential(string value, byte[] entropy)
        {
            if (!LLATIA.Core.Identity.PlatformProtectedData.IsSupported) throw new PlatformNotSupportedException();
            var plaintext = LLATIA.Core.Identity.PlatformProtectedData.Unprotect(Convert.FromBase64String(value), entropy, DataProtectionScope.CurrentUser);
            try { return Utf8.GetString(plaintext); }
            finally { CryptographicOperations.ZeroMemory(plaintext); }
        }

        private void TryCheckpointPrevious()
        {
            var cp = Checkpoints;
            var live = _settings;
            if (cp is null || live is null) return;
            try
            {
                var now = DateTimeOffset.UtcNow;
                if (now - _lastCheckpointUtc < TimeSpan.FromSeconds(30)) return;
                if (!File.Exists(_path)) return;

                var prevText = File.ReadAllText(_path, Utf8);
                if (prevText.Length > 512 * 1024) return;

                AppSettingsData? prev;
                try { prev = JsonSerializer.Deserialize<AppSettingsData>(prevText, JsonOptions); } catch { prev = null; }
                if (prev is null) return;
                prev.LocalApiKey = null;
                prev.ProtectedLocalApiKey = null;
                prev.AgentGatewayToken = null;
                prev.ProtectedAgentGatewayToken = null;
                if (prev.ExtensionData is { } extra)
                    foreach (var property in extra.Keys
                        .Where(property => AppSettings.RetiredSettings.Contains(property) || AppSettings.CredentialSettings.Contains(property))
                        .ToArray())
                        extra.Remove(property);
                _lastCheckpointUtc = now;

                cp.Create(new CheckpointRequest
                {
                    Scope = CheckpointScope.Settings,
                    Kind = CheckpointKind.SettingsSave,
                    Target = new CheckpointTarget("SettingsFile", "settings.json", "settings before save"),
                    Source = "Settings",
                    Description = "Previous settings snapshot with credentials excluded. Restart after rollback to apply it.",
                    PayloadSizeBytes = prevText.Length,
                    Rollback = _ =>
                    {
                        try
                        {
                            lock (_sync)
                            {
                                if (_restorePending)
                                    return Task.FromResult(RollbackResult.Fail("Restart LLATIA to apply the settings already restored."));
                                prev.LocalApiKey = live.LocalApiKey;
                                PrepareCredentialsForSave(prev, live.AgentGatewayToken);
                                WriteRestoredSettingsFile(JsonSerializer.Serialize(prev, JsonOptions));
                            }
                            return Task.FromResult(RollbackResult.Ok("Previous settings restored. Restart to apply them.", requiresRestart: true));
                        }
                        catch (Exception ex) { return Task.FromResult(RollbackResult.Fail("Could not restore the settings file.", ex.Message)); }
                    }
                });
            }
            catch {                                                       }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            if (_settings is not null) _settings.Changed -= OnSettingsChanged;
            lock (_sync) { _debounce?.Dispose(); _debounce = null; }

            SaveNow();
        }
    }
}
