using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Config;
using LLATIA.Core.Configuration;

namespace LLATIA.Services.Agent;

public sealed partial class AgentSettingsGateway
{
    private static readonly TimeSpan SettingPreviewLifetime = TimeSpan.FromMinutes(10);
    private const int MaximumSettingTransactions = 32;
    private readonly object _settingTransactionGate = new();
    private readonly Dictionary<string, PendingSettingTransaction> _pendingSettingTransactions = new(StringComparer.Ordinal);

    public Task<AgentConfigValuePreview> PreviewConfigValueAsync(
        string key,
        object? value,
        CancellationToken cancellationToken = default) =>
        PreviewConfigValueCoreAsync(key, value, reset: false, cancellationToken);

    public Task<AgentConfigValuePreview> PreviewConfigValueResetAsync(
        string key,
        CancellationToken cancellationToken = default) =>
        PreviewConfigValueCoreAsync(key, null, reset: true, cancellationToken);

    public async Task<AgentConfigValueApplyResult> ApplyConfigValueAsync(
        string previewId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(previewId);
        PendingSettingTransaction? pending;
        lock (_settingTransactionGate)
        {
            PurgeExpiredSettingTransactions(DateTimeOffset.UtcNow);
            _pendingSettingTransactions.Remove(previewId.Trim(), out pending);
        }

        if (pending is null)
        {
            return new AgentConfigValueApplyResult(
                ConfigurationSetupStatus.Conflict,
                string.Empty,
                null,
                SettingValueSource.Default,
                "The setting preview expired or was already used. Create a new preview; no files were changed.");
        }

        var wroteCandidate = false;
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var definition = AgentSettingsCatalog.GetField(pending.Key);
            var current = CloneConfig(await _config.ReadConfigAsync(cancellationToken).ConfigureAwait(false));
            if (!string.Equals(
                    ConfigurationFingerprint(current),
                    pending.BaseFingerprint,
                    StringComparison.Ordinal))
            {
                return new AgentConfigValueApplyResult(
                    ConfigurationSetupStatus.Conflict,
                    pending.Key,
                    null,
                    SettingValueSource.Default,
                    "Configuration changed after the preview. Review the latest value; no files were changed.");
            }
            var effectiveBeforeWrite = await LoadSettingsSchemaSnapshotAsync(cancellationToken).ConfigureAwait(false);
            if (effectiveBeforeWrite.ResolveWithSource(definition.Key, definition.EnvironmentVariable).Source
                == AgentConfigValueSource.Managed)
            {
                return new AgentConfigValueApplyResult(
                    ConfigurationSetupStatus.Conflict,
                    pending.Key,
                    null,
                    SettingValueSource.Managed,
                    "The active runtime now manages this setting. No files were changed.");
            }
            if (!pending.HasChanges)
            {
                var unchanged = await LoadSettingsSchemaSnapshotAsync(cancellationToken).ConfigureAwait(false);
                var resolved = unchanged.ResolveWithSource(definition.Key, definition.EnvironmentVariable);
                var source = ToSettingValueSource(resolved.Source);
                return new AgentConfigValueApplyResult(
                    ConfigurationSetupStatus.Ready,
                    pending.Key,
                    resolved.Value ?? CloneDefault(definition.DefaultValue),
                    source,
                    $"No persisted change was needed; the effective {SourceLabel(source)} value was verified.");
            }

            try
            {
                await _config.ReplaceConfigAsync(pending.Candidate, cancellationToken).ConfigureAwait(false);
                wroteCandidate = true;

                var reloaded = CloneConfig(await _config.ReadConfigAsync(CancellationToken.None).ConfigureAwait(false));
                if (!string.Equals(
                        ConfigurationFingerprint(reloaded),
                        ConfigurationFingerprint(pending.Candidate),
                        StringComparison.Ordinal))
                {
                    throw new InvalidDataException("The reloaded configuration did not match the staged transaction.");
                }

                var snapshot = await LoadSettingsSchemaSnapshotAsync(CancellationToken.None).ConfigureAwait(false);
                var resolved = snapshot.ResolveWithSource(definition.Key, definition.EnvironmentVariable);
                var value = resolved.Value ?? CloneDefault(definition.DefaultValue);
                var source = ToSettingValueSource(resolved.Source);
                PublishConfigurationChanged(pending.Key);
                return new AgentConfigValueApplyResult(
                    ConfigurationSetupStatus.Ready,
                    pending.Key,
                    value,
                    source,
                    pending.Reset
                        ? definition.RequiresRestart
                            ? $"Restored the effective {SourceLabel(source)} value. New sessions use it; restart to rebuild all services."
                            : $"Restored the effective {SourceLabel(source)} value and verified it after reload."
                        : definition.RequiresRestart
                            ? "Saved atomically. New sessions use this value; restart to rebuild all services."
                            : "Saved atomically and verified after reload.");
            }
            catch (Exception exception)
            {
                if (wroteCandidate)
                {
                    try
                    {
                        await _config.ReplaceConfigAsync(current, CancellationToken.None).ConfigureAwait(false);
                        var rolledBack = CloneConfig(await _config.ReadConfigAsync(CancellationToken.None).ConfigureAwait(false));
                        if (!string.Equals(
                                ConfigurationFingerprint(rolledBack),
                                ConfigurationFingerprint(current),
                                StringComparison.Ordinal))
                        {
                            throw new InvalidDataException("Rollback verification failed.");
                        }
                    }
                    catch (Exception rollbackException)
                    {
                        return new AgentConfigValueApplyResult(
                            ConfigurationSetupStatus.Conflict,
                            pending.Key,
                            null,
                            SettingValueSource.Default,
                            $"Apply failed ({exception.GetType().Name}) and rollback needs manual review ({rollbackException.GetType().Name}). No values are shown.");
                    }
                }

                if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested) throw;
                return new AgentConfigValueApplyResult(
                    ConfigurationSetupStatus.Conflict,
                    pending.Key,
                    null,
                    SettingValueSource.Default,
                    wroteCandidate
                        ? $"Apply failed during reload ({exception.GetType().Name}); the previous configuration was restored and verified."
                        : $"Apply failed before replacement ({exception.GetType().Name}); the configuration was not changed.");
            }
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task<AgentConfigValuePreview> PreviewConfigValueCoreAsync(
        string key,
        object? value,
        bool reset,
        CancellationToken cancellationToken)
    {
        var definition = AgentSettingsCatalog.GetField(key);
        var descriptor = LLATIA.SettingsSchema.DesktopSettingsSchema.GetDescriptor(definition.Key);
        if (descriptor.IsSecret || descriptor.IsWriteOnly)
            throw new InvalidOperationException("Secret settings are write-only and must use the credential editor.");
        if (descriptor.Visibility == SettingVisibility.Managed
            || descriptor.Availability == SettingAvailability.FixedManaged)
        {
            throw new InvalidOperationException(
                $"{definition.Label} is managed by the application and cannot be changed from Settings.");
        }
        var effective = await LoadSettingsSchemaSnapshotAsync(cancellationToken).ConfigureAwait(false);
        if (effective.ResolveWithSource(definition.Key, definition.EnvironmentVariable).Source
            == AgentConfigValueSource.Managed)
        {
            throw new InvalidOperationException(
                $"{definition.Label} is managed by the active runtime and cannot be changed from Settings.");
        }

        var normalized = reset ? null : NormalizeConfigValue(definition, value);
        var current = CloneConfig(await _config.ReadConfigAsync(cancellationToken).ConfigureAwait(false));
        var candidate = CloneConfig(current);
        if (reset) RemoveSettingPath(candidate, definition.Key);
        else SetSettingPath(candidate, definition.Key, normalized);

        var baseFingerprint = ConfigurationFingerprint(current);
        var candidateFingerprint = ConfigurationFingerprint(candidate);
        IReadOnlyList<string> changes = BuildConfigurationDiff(current, candidate);
        var hasChanges = !string.Equals(baseFingerprint, candidateFingerprint, StringComparison.Ordinal);
        if (hasChanges && changes.Count == 0)
        {
            changes = [$"Normalize {definition.Key} to its schema-declared {definition.Kind} representation."];
        }
        var now = DateTimeOffset.UtcNow;
        var expires = now.Add(SettingPreviewLifetime);
        var id = NewTransactionId();
        var pending = new PendingSettingTransaction(
            id,
            definition.Key,
            baseFingerprint,
            candidate,
            reset,
            hasChanges,
            now,
            expires);
        lock (_settingTransactionGate)
        {
            PurgeExpiredSettingTransactions(now);
            while (_pendingSettingTransactions.Count >= MaximumSettingTransactions)
            {
                var oldest = _pendingSettingTransactions.OrderBy(pair => pair.Value.CreatedUtc).First().Key;
                _pendingSettingTransactions.Remove(oldest);
            }
            _pendingSettingTransactions[id] = pending;
        }

        return new AgentConfigValuePreview(
            id,
            definition.Key,
            changes.Count == 0
                ? "No persisted change; applying only verifies and reloads the current value."
                : reset
                    ? "Review the reset diff before restoring the next effective source."
                    : "Review the typed diff before the atomic replacement.",
            changes,
            expires);
    }

    private static void SetSettingPath(IDictionary<string, object?> root, string path, object? value)
    {
        var segments = path.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) throw new ArgumentException("A setting key is required.", nameof(path));
        IDictionary<string, object?> current = root;
        for (var index = 0; index < segments.Length - 1; index++)
        {
            if (!current.TryGetValue(segments[index], out var child))
            {
                var map = new Dictionary<string, object?>(StringComparer.Ordinal);
                current[segments[index]] = map;
                current = map;
                continue;
            }
            if (child is not IDictionary<string, object?> existing)
            {
                throw new InvalidDataException(
                    $"The parent path for {path} is not an object. Resolve the configuration conflict before saving.");
            }
            current = existing;
        }
        current[segments[^1]] = CloneConfigurationValue(value);
    }

    private static void RemoveSettingPath(IDictionary<string, object?> root, string path)
    {
        var segments = path.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) return;
        var parents = new Stack<(IDictionary<string, object?> Parent, string Key)>();
        IDictionary<string, object?> current = root;
        for (var index = 0; index < segments.Length - 1; index++)
        {
            if (!current.TryGetValue(segments[index], out var child) || child is not IDictionary<string, object?> map) return;
            parents.Push((current, segments[index]));
            current = map;
        }
        if (!current.Remove(segments[^1])) return;
        while (current.Count == 0 && parents.TryPop(out var parent))
        {
            parent.Parent.Remove(parent.Key);
            current = parent.Parent;
        }
    }

    private void PurgeExpiredSettingTransactions(DateTimeOffset now)
    {
        foreach (var id in _pendingSettingTransactions
                     .Where(pair => pair.Value.ExpiresUtc <= now)
                     .Select(pair => pair.Key)
                     .ToArray())
            _pendingSettingTransactions.Remove(id);
    }

    private Task<AgentConfigSnapshot> LoadSettingsSchemaSnapshotAsync(CancellationToken cancellationToken)
    {
        if (_host?.IsReady != true) return LoadAsync(cancellationToken);
        var active = _host.Configuration;
        return AgentConfigSnapshot.LoadAsync(
            _home,
            active.Arguments,
            active.Defaults,
            cancellationToken: cancellationToken);
    }

    private static SettingValueSource ToSettingValueSource(AgentConfigValueSource source) => source switch
    {
        AgentConfigValueSource.User => SettingValueSource.User,
        AgentConfigValueSource.Environment => SettingValueSource.Environment,
        AgentConfigValueSource.Managed => SettingValueSource.Managed,
        _ => SettingValueSource.Default,
    };

    private static string SourceLabel(SettingValueSource source) => source switch
    {
        SettingValueSource.User => "user",
        SettingValueSource.Environment => "environment",
        SettingValueSource.Managed => "managed",
        _ => "default",
    };

    private sealed record PendingSettingTransaction(
        string Id,
        string Key,
        string BaseFingerprint,
        IReadOnlyDictionary<string, object?> Candidate,
        bool Reset,
        bool HasChanges,
        DateTimeOffset CreatedUtc,
        DateTimeOffset ExpiresUtc);
}
