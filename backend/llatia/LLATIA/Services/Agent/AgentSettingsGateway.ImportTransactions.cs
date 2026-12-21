using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Config;
using LLATIA.SettingsSchema;
using LLATIA.Trust;

namespace LLATIA.Services.Agent;

public sealed partial class AgentSettingsGateway
{
    private static readonly TimeSpan ImportPreviewLifetime = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan ImportRollbackLifetime = TimeSpan.FromMinutes(30);
    private static readonly byte[] SecretComparisonKey = RandomNumberGenerator.GetBytes(32);
    private const int MaximumImportTransactions = 8;
    private const int MaximumDiffLines = 200;
    private const int MaximumImportJsonBytes = 4 * 1024 * 1024;

    private readonly object _importTransactionGate = new();
    private readonly Dictionary<string, PendingImport> _pendingImports = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingRollback> _pendingRollbacks = new(StringComparer.Ordinal);

    public async Task<AgentConfigImportPreview> PreviewConfigImportAsync(
        string json,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        if (Encoding.UTF8.GetByteCount(json) > MaximumImportJsonBytes)
        {
            throw new ArgumentException("The imported configuration must not exceed 4 MiB.", nameof(json));
        }

        using var document = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip,
            MaxDepth = 64,
        });
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("The imported configuration must be a JSON object.", nameof(json));
        }

        var incoming = (Dictionary<string, object?>)ConvertJson(document.RootElement)!;
        var secretPaths = new List<string>();
        FindInlineSecrets(incoming, string.Empty, secretPaths);
        if (secretPaths.Count > 0)
        {
            var preview = string.Join(", ", secretPaths.Take(4));
            if (secretPaths.Count > 4) preview += $" and {secretPaths.Count - 4} more";
            return new AgentConfigImportPreview(
                string.Empty,
                ConfigurationSetupStatus.Conflict,
                $"Import blocked: secret values are write-only. Remove {preview}, then add credentials through Provider setup.",
                [],
                [],
                DateTimeOffset.UtcNow);
        }

        var migrations = new List<string>();
        var migrationConflicts = new List<string>();
        MigrateKnownAliases(incoming, migrations, migrationConflicts);
        if (migrationConflicts.Count > 0)
        {
            return new AgentConfigImportPreview(
                string.Empty,
                ConfigurationSetupStatus.Conflict,
                "Import blocked: legacy and current fields disagree. Resolve the listed migration conflicts first.",
                migrationConflicts.Take(MaximumDiffLines).ToArray(),
                migrations.Take(MaximumDiffLines).ToArray(),
                DateTimeOffset.UtcNow);
        }

        var existing = CloneConfig(await _config.ReadConfigAsync(cancellationToken).ConfigureAwait(false));
        var merged = CloneConfig(existing);
        DeepMerge(merged, incoming);
        var changes = BuildConfigurationDiff(existing, merged);
        var now = DateTimeOffset.UtcNow;
        var expires = now.Add(ImportPreviewLifetime);
        var previewId = NewTransactionId();
        var pending = new PendingImport(
            previewId,
            ConfigurationFingerprint(existing),
            merged,
            changes,
            migrations.ToArray(),
            now,
            expires);

        lock (_importTransactionGate)
        {
            PurgeExpiredTransactions(now);
            TrimOldest(_pendingImports, item => item.CreatedUtc);
            _pendingImports[previewId] = pending;
        }

        var summary = changes.Count == 0
            ? "Preview ready: the imported values already match the active configuration."
            : $"Preview ready: {changes.Count} change(s). Review them before the atomic apply.";
        return new AgentConfigImportPreview(
            previewId,
            ConfigurationSetupStatus.Ready,
            summary,
            changes,
            migrations.ToArray(),
            expires);
    }

    public async Task<AgentConfigImportApplyResult> ApplyConfigImportAsync(
        string previewId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(previewId);
        PendingImport? pending;
        lock (_importTransactionGate)
        {
            PurgeExpiredTransactions(DateTimeOffset.UtcNow);
            _pendingImports.Remove(previewId.Trim(), out pending);
        }

        if (pending is null)
        {
            return new AgentConfigImportApplyResult(
                ConfigurationSetupStatus.Conflict,
                "The import preview expired or was already used. Create a new preview; no files were changed.");
        }

        AgentConfigImportApplyResult result;
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = CloneConfig(await _config.ReadConfigAsync(cancellationToken).ConfigureAwait(false));
            if (!string.Equals(
                    ConfigurationFingerprint(current),
                    pending.BaseFingerprint,
                    StringComparison.Ordinal))
            {
                return new AgentConfigImportApplyResult(
                    ConfigurationSetupStatus.Conflict,
                    "Configuration changed after the preview. Create a new preview; no files were changed.");
            }

            await _config.ReplaceConfigAsync(pending.Merged, cancellationToken).ConfigureAwait(false);
            var rollbackId = NewTransactionId();
            var now = DateTimeOffset.UtcNow;
            var rollback = new PendingRollback(
                rollbackId,
                ConfigurationFingerprint(pending.Merged),
                current,
                now,
                now.Add(ImportRollbackLifetime));
            lock (_importTransactionGate)
            {
                PurgeExpiredTransactions(now);
                TrimOldest(_pendingRollbacks, item => item.CreatedUtc);
                _pendingRollbacks[rollbackId] = rollback;
            }

            result = new AgentConfigImportApplyResult(
                ConfigurationSetupStatus.Ready,
                "Configuration applied atomically. Use Roll back to restore the exact pre-import snapshot.",
                rollbackId);
        }
        finally
        {
            _writeGate.Release();
        }

        PublishConfigurationChanged("*");
        return result;
    }

    public async Task<AgentConfigImportApplyResult> RollbackConfigImportAsync(
        string rollbackId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rollbackId);
        PendingRollback? rollback;
        lock (_importTransactionGate)
        {
            PurgeExpiredTransactions(DateTimeOffset.UtcNow);
            _pendingRollbacks.Remove(rollbackId.Trim(), out rollback);
        }

        if (rollback is null)
        {
            return new AgentConfigImportApplyResult(
                ConfigurationSetupStatus.Conflict,
                "The rollback window expired or this rollback was already used. No files were changed.");
        }

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = CloneConfig(await _config.ReadConfigAsync(cancellationToken).ConfigureAwait(false));
            if (!string.Equals(
                    ConfigurationFingerprint(current),
                    rollback.AppliedFingerprint,
                    StringComparison.Ordinal))
            {
                return new AgentConfigImportApplyResult(
                    ConfigurationSetupStatus.Conflict,
                    "Configuration changed after the import. Rollback was stopped to avoid overwriting newer edits.");
            }

            await _config.ReplaceConfigAsync(rollback.Previous, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }

        PublishConfigurationChanged("*");
        return new AgentConfigImportApplyResult(
            ConfigurationSetupStatus.Ready,
            "Import rolled back atomically to the exact pre-import configuration.");
    }

    private static Dictionary<string, object?> CloneConfig(IReadOnlyDictionary<string, object?> source)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var pair in source)
        {
            result[pair.Key] = CloneConfigurationValue(pair.Value);
        }
        return result;
    }

    private static Dictionary<string, object?> SanitizeConfigurationForExport(
        IReadOnlyDictionary<string, object?> source)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var pair in source)
        {
            if (IsSecretField(pair.Key) && HasInlineSecretValue(pair.Value)) continue;
            if (ContainsUnlabelledSecret(pair.Value)) continue;
            result[pair.Key] = pair.Value switch
            {
                IReadOnlyDictionary<string, object?> map => SanitizeConfigurationForExport(map),
                IDictionary<string, object?> map => SanitizeConfigurationForExport(
                    new Dictionary<string, object?>(map, StringComparer.Ordinal)),
                IEnumerable sequence when pair.Value is not string => sequence.Cast<object?>()
                    .Select(SanitizeExportValue)
                    .ToList(),
                _ => CloneConfigurationValue(pair.Value),
            };
        }
        return result;
    }

    private static object? SanitizeExportValue(object? value) => value switch
    {
        IReadOnlyDictionary<string, object?> map => SanitizeConfigurationForExport(map),
        IDictionary<string, object?> map => SanitizeConfigurationForExport(
            new Dictionary<string, object?>(map, StringComparer.Ordinal)),
        IEnumerable sequence when value is not string => sequence.Cast<object?>().Select(SanitizeExportValue).ToList(),
        string text when ContainsUnlabelledSecret(text) => "[write-only: omitted]",
        _ => CloneConfigurationValue(value),
    };

    private static object? CloneConfigurationValue(object? value) => value switch
    {
        null => null,
        IReadOnlyDictionary<string, object?> map => CloneConfig(map),
        IDictionary<string, object?> map => CloneConfig(new Dictionary<string, object?>(map, StringComparer.Ordinal)),
        IEnumerable sequence when value is not string => sequence.Cast<object?>().Select(CloneConfigurationValue).ToList(),
        _ => value,
    };

    private static string ConfigurationFingerprint(IReadOnlyDictionary<string, object?> config)
    {
        var canonical = Canonicalize(config);
        var json = JsonSerializer.Serialize(canonical);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
    }

    private static object? Canonicalize(object? value) => value switch
    {
        null => null,
        IReadOnlyDictionary<string, object?> map => map
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ToDictionary(pair => pair.Key, pair => Canonicalize(pair.Value), StringComparer.Ordinal),
        IDictionary<string, object?> map => map
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ToDictionary(pair => pair.Key, pair => Canonicalize(pair.Value), StringComparer.Ordinal),
        IEnumerable sequence when value is not string => sequence.Cast<object?>().Select(Canonicalize).ToArray(),
        sbyte or byte or short or ushort or int or uint or long or ulong =>
            Convert.ToDecimal(value, CultureInfo.InvariantCulture),
        float number when float.IsFinite(number) => Convert.ToDecimal(number, CultureInfo.InvariantCulture),
        double number when double.IsFinite(number) => Convert.ToDecimal(number, CultureInfo.InvariantCulture),
        decimal number => number,
        float number => number.ToString("R", CultureInfo.InvariantCulture),
        double number => number.ToString("R", CultureInfo.InvariantCulture),
        _ => value,
    };

    private static IReadOnlyList<string> BuildConfigurationDiff(
        IReadOnlyDictionary<string, object?> before,
        IReadOnlyDictionary<string, object?> after)
    {
        var oldValues = new Dictionary<string, string>(StringComparer.Ordinal);
        var newValues = new Dictionary<string, string>(StringComparer.Ordinal);
        FlattenConfiguration(before, string.Empty, oldValues);
        FlattenConfiguration(after, string.Empty, newValues);
        var paths = oldValues.Keys.Concat(newValues.Keys).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        var lines = new List<string>();
        foreach (var path in paths)
        {
            oldValues.TryGetValue(path, out var oldValue);
            newValues.TryGetValue(path, out var newValue);
            if (string.Equals(oldValue, newValue, StringComparison.Ordinal)) continue;
            var writeOnly = IsWriteOnlyDescription(oldValue) || IsWriteOnlyDescription(newValue);
            lines.Add(writeOnly
                ? oldValue is null
                    ? $"Add {path} = [write-only value configured]"
                    : newValue is null
                        ? $"Remove {path} [write-only value]"
                        : $"Change {path}: [write-only value changed]"
                : oldValue is null
                    ? $"Add {path} = {newValue}"
                    : newValue is null
                        ? $"Remove {path}"
                        : $"Change {path}: {oldValue} → {newValue}");
            if (lines.Count == MaximumDiffLines)
            {
                lines.Add("Additional changes omitted from this bounded preview.");
                break;
            }
        }
        return lines;
    }

    private static void FlattenConfiguration(
        object? value,
        string path,
        IDictionary<string, string> destination,
        bool isSecret = false)
    {
        if (isSecret)
        {
            destination[path] = DescribeSecretValue(value);
            return;
        }

        switch (value)
        {
            case IReadOnlyDictionary<string, object?> map:
                if (map.Count == 0 && path.Length > 0) destination[path] = "{}";
                foreach (var pair in map.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                {
                    FlattenConfiguration(
                        pair.Value,
                        JoinPath(path, pair.Key),
                        destination,
                        IsSecretField(pair.Key));
                }
                break;
            case IDictionary<string, object?> map:
                FlattenConfiguration(new Dictionary<string, object?>(map, StringComparer.Ordinal), path, destination);
                break;
            case IEnumerable sequence when value is not string:
                var values = sequence.Cast<object?>().ToArray();
                destination[path] = DescribeSequence(values);
                break;
            default:
                destination[path] = DescribeConfigurationValue(value);
                break;
        }
    }

    private static string DescribeSequence(IReadOnlyList<object?> values)
    {
        var canonical = Canonicalize(values.Select(SanitizeExportValue).ToArray());
        var json = JsonSerializer.Serialize(canonical);
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)))[..12];
        return $"[{values.Count} item(s), fingerprint {fingerprint}]";
    }

    private static string DescribeSecretValue(object? value)
    {
        if (value is null) return "[write-only: empty]";
        if (value is string text)
        {
            var trimmed = text.Trim();
            if (trimmed.Length == 0) return "[write-only: empty]";
            if (IsSecretReference(trimmed))
            {
                var fingerprint = Convert.ToHexString(HMACSHA256.HashData(
                    SecretComparisonKey,
                    Encoding.UTF8.GetBytes(trimmed)))[..12];
                return $"[write-only: reference#{fingerprint}]";
            }
        }
        return "[write-only: configured]";
    }

    private static bool IsWriteOnlyDescription(string? value)
        => value?.StartsWith("[write-only:", StringComparison.Ordinal) == true;

    private static string DescribeConfigurationValue(object? value)
    {
        if (ContainsUnlabelledSecret(value)) return "[write-only: configured]";
        var text = value switch
        {
            null => "null",
            bool flag => flag ? "true" : "false",
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture) ?? string.Empty,
            _ => value.ToString() ?? string.Empty,
        };
        text = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return text.Length <= 96 ? text : text[..96] + "…";
    }

    private static void FindInlineSecrets(object? value, string path, ICollection<string> findings)
    {
        if (value is IReadOnlyDictionary<string, object?> map)
        {
            foreach (var pair in map)
            {
                var childPath = JoinPath(path, pair.Key);
                if (IsSecretField(pair.Key) && HasInlineSecretValue(pair.Value))
                {
                    findings.Add(childPath);
                    continue;
                }
                FindInlineSecrets(pair.Value, childPath, findings);
            }
            return;
        }

        if (value is IDictionary<string, object?> dictionary)
        {
            FindInlineSecrets(new Dictionary<string, object?>(dictionary, StringComparer.Ordinal), path, findings);
            return;
        }

        if (value is IEnumerable sequence and not string)
        {
            var index = 0;
            foreach (var item in sequence)
            {
                FindInlineSecrets(item, $"{path}[{index++}]", findings);
            }
            return;
        }

        if (ContainsUnlabelledSecret(value)) findings.Add(path);
    }

    private static bool IsSecretField(string key)
    {
        var normalized = key.Trim().Replace('-', '_').ToLowerInvariant();
        if (normalized.EndsWith("_env", StringComparison.Ordinal)
            || normalized is "key_env" or "secret_source") return false;
        if (normalized.Length > 0
            && SecretKeyRouter.IsSecretEnvironmentKey(normalized.ToUpperInvariant())) return true;
        return normalized is "api" or "api_key" or "key" or "agent_key" or "password" or "passwd" or "pwd"
            or "passphrase" or "secret" or "token" or "access_token" or "refresh_token"
            or "bearer_token" or "oauth_token" or "client_secret" or "credential" or "credentials"
            or "authorization" or "proxy_authorization" or "cookie" or "set_cookie" or "jwt"
            or "private_key" or "access_key" or "secret_key"
            || normalized.EndsWith("_api_key", StringComparison.Ordinal)
            || normalized.EndsWith("_password", StringComparison.Ordinal)
            || normalized.EndsWith("_token", StringComparison.Ordinal)
            || normalized.EndsWith("_secret", StringComparison.Ordinal)
            || normalized.EndsWith("_ref", StringComparison.Ordinal)
            || normalized.EndsWith("_private_key", StringComparison.Ordinal)
            || normalized.EndsWith("_access_key", StringComparison.Ordinal)
            || normalized.EndsWith("_secret_key", StringComparison.Ordinal);
    }

    private static bool HasInlineSecretValue(object? value)
    {
        if (value is null) return false;
        if (value is not string text) return true;
        var trimmed = text.Trim();
        if (trimmed.Length == 0) return false;
        return !IsSecretReference(trimmed);
    }

    private static bool IsSecretReference(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.StartsWith("${", StringComparison.Ordinal) && trimmed.EndsWith('}'))
        {
            return IsEnvironmentReferenceName(trimmed[2..^1]);
        }
        foreach (var prefix in new[] { "op://", "bw://" })
        {
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                var locator = trimmed[prefix.Length..];
                if (locator.Length == 0 || locator.Any(char.IsControl)) return false;
                if (prefix.Equals("bw://", StringComparison.OrdinalIgnoreCase)) return true;
                return locator.Split('/', StringSplitOptions.RemoveEmptyEntries).Length >= 3;
            }
        }
        return false;
    }

    private static bool IsEnvironmentReferenceName(string value)
    {
        if (value.Length == 0 || !(char.IsLetter(value[0]) || value[0] == '_')) return false;
        return value.All(character => char.IsLetterOrDigit(character) || character == '_');
    }

    private static bool ContainsUnlabelledSecret(object? value)
        => value is string text
           && !IsSecretReference(text.Trim())
           && SecretRedactor.ContainsRejectGradeContent(text);

    private static void MigrateKnownAliases(
        IDictionary<string, object?> incoming,
        ICollection<string> migrations,
        ICollection<string> conflicts) =>
        DesktopSettingsSchema.ApplyConfigMigrations(incoming, migrations, conflicts);
    private static string JoinPath(string prefix, string key) => prefix.Length == 0 ? key : $"{prefix}.{key}";

    private static string NewTransactionId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    private void PurgeExpiredTransactions(DateTimeOffset now)
    {
        foreach (var key in _pendingImports.Where(pair => pair.Value.ExpiresUtc <= now).Select(pair => pair.Key).ToArray())
            _pendingImports.Remove(key);
        foreach (var key in _pendingRollbacks.Where(pair => pair.Value.ExpiresUtc <= now).Select(pair => pair.Key).ToArray())
            _pendingRollbacks.Remove(key);
    }

    private static void TrimOldest<T>(IDictionary<string, T> items, Func<T, DateTimeOffset> createdAt)
    {
        while (items.Count >= MaximumImportTransactions)
        {
            var oldest = items.OrderBy(pair => createdAt(pair.Value)).First().Key;
            items.Remove(oldest);
        }
    }

    private sealed record PendingImport(
        string Id,
        string BaseFingerprint,
        IReadOnlyDictionary<string, object?> Merged,
        IReadOnlyList<string> Changes,
        IReadOnlyList<string> Migrations,
        DateTimeOffset CreatedUtc,
        DateTimeOffset ExpiresUtc);

    private sealed record PendingRollback(
        string Id,
        string AppliedFingerprint,
        IReadOnlyDictionary<string, object?> Previous,
        DateTimeOffset CreatedUtc,
        DateTimeOffset ExpiresUtc);
}
