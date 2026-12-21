
using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using LLATIA.Core.Events;

namespace LLATIA.Core.Configuration;


public readonly record struct ConfigurationSchemaVersion(int Value) : IComparable<ConfigurationSchemaVersion>
{
    public static ConfigurationSchemaVersion Current { get; } = new(2);

    public static ConfigurationSchemaVersion Unversioned { get; } = new(0);

    public int CompareTo(ConfigurationSchemaVersion other) => Value.CompareTo(other.Value);
    public static bool operator <(ConfigurationSchemaVersion a, ConfigurationSchemaVersion b) => a.Value < b.Value;
    public static bool operator >(ConfigurationSchemaVersion a, ConfigurationSchemaVersion b) => a.Value > b.Value;
    public static bool operator <=(ConfigurationSchemaVersion a, ConfigurationSchemaVersion b) => a.Value <= b.Value;
    public static bool operator >=(ConfigurationSchemaVersion a, ConfigurationSchemaVersion b) => a.Value >= b.Value;
    public override string ToString() => $"v{Value}";

    public const string JsonPropertyName = "SchemaVersion";
}


public sealed record ConfigurationMigrationStep(
    int FromVersion,
    int ToVersion,
    string Description,
    Action<JsonObject> Apply);

public static class MigrationHelpers
{
    public const string LegacyNode = "_legacy";

    public static void RenameKey(JsonObject obj, string oldKey, string newKey)
    {
        if (obj is null || !obj.TryGetPropertyValue(oldKey, out var value)) return;
        if (!obj.ContainsKey(newKey)) obj[newKey] = value?.DeepClone();
        obj.Remove(oldKey);
    }

    public static void MoveToLegacy(JsonObject obj, string key)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var value)) return;
        if (obj[LegacyNode] is not JsonObject legacy) { legacy = new JsonObject(); obj[LegacyNode] = legacy; }
        legacy[key] = value?.DeepClone();
        obj.Remove(key);
    }
}

public enum ConfigurationMigrationOutcome
{
    NoConfigFile = 0,
    NotNeeded = 1,
    Migrated = 2,
    Failed = 3,
    MalformedConfig = 4,
    NewerThanSupported = 5,
}

public sealed record ConfigurationMigrationStepRecord(int FromVersion, int ToVersion, string Description, bool Ok, string Note);

public sealed record ConfigurationMigrationResult(
    ConfigurationMigrationOutcome Outcome,
    ConfigurationSchemaVersion FromVersion,
    ConfigurationSchemaVersion ToVersion,
    IReadOnlyList<ConfigurationMigrationStepRecord> Steps,
    string? BackupPath,
    string RedactedNote,
    DateTimeOffset WhenUtc,
    double ElapsedMs)
{
    public bool Changed => Outcome == ConfigurationMigrationOutcome.Migrated;
    public bool RequiresSafeMode => Outcome is ConfigurationMigrationOutcome.Failed
        or ConfigurationMigrationOutcome.MalformedConfig or ConfigurationMigrationOutcome.NewerThanSupported;

    public static ConfigurationMigrationResult None(ConfigurationMigrationOutcome outcome, string note) =>
        new(outcome, ConfigurationSchemaVersion.Current, ConfigurationSchemaVersion.Current,
            Array.Empty<ConfigurationMigrationStepRecord>(), null, note, DateTimeOffset.UtcNow, 0);
}

public interface IConfigurationMigrationService
{
    ConfigurationSchemaVersion CurrentVersion { get; }
    IReadOnlyList<ConfigurationMigrationStep> Steps { get; }

    IReadOnlyList<ConfigurationMigrationStep> Plan(ConfigurationSchemaVersion from);

    ConfigurationMigrationResult MigrateFile(string configFilePath);

    ConfigurationMigrationResult? LastResult { get; }
    IReadOnlyList<ConfigurationMigrationResult> History { get; }
    event Action? Changed;
}


public sealed record ConfigurationBackupInfo(string Id, string Path, DateTimeOffset CreatedUtc, long SizeBytes, string Reason);

public interface IConfigurationBackupService
{
    string BackupDirectory { get; }

    ConfigurationBackupInfo? CreateBackup(string sourceFile, string reason);

    IReadOnlyList<ConfigurationBackupInfo> List();

    ConfigurationBackupInfo? RestoreLatest(string targetFile);

    bool Restore(string backupId, string targetFile);
}


public sealed record ConfigurationRecoveryActionResult(bool Ok, bool RequiresRestart, string RedactedNote);

public interface IConfigurationRecoveryService
{
    IReadOnlyList<ConfigurationBackupInfo> Backups { get; }

    ConfigurationRecoveryActionResult RestoreLatestBackup();

    IReadOnlyList<string> ResettableKeys { get; }

    ConfigurationRecoveryActionResult ResetSettingToDefault(string settingKey);
}


public sealed record ConfigurationMigrationNeeded(int FromVersion, int ToVersion, int Steps) : DomainEvent
{
    public override string EventName => "config.migration.needed";
    public override string Summary => $"Configuration migration needed: v{FromVersion} → v{ToVersion} ({Steps} step(s))";
}

public sealed record ConfigurationMigrationCompleted(int FromVersion, int ToVersion, int Steps, double ElapsedMs) : DomainEvent
{
    public override string EventName => "config.migration.completed";
    public override string Summary => $"Configuration migrated v{FromVersion} → v{ToVersion} ({Steps} step(s); {ElapsedMs:0} ms)";
}

public sealed record ConfigurationMigrationFailed(int FromVersion, int AtVersion, string Stage) : DomainEvent
{
    public override string EventName => "config.migration.failed";
    public override string Summary => $"Configuration migration failed at v{AtVersion} ({Stage}); original restored from backup";
}

public sealed record ConfigurationMalformedDetected() : DomainEvent
{
    public override string EventName => "config.malformed";
    public override string Summary => "The configuration file is not valid JSON — defaults loaded; file left untouched for recovery";
}

public sealed record ConfigurationBackupCreated(string Reason) : DomainEvent
{
    public override string EventName => "config.backup.created";
    public override string Summary => $"Configuration backup created ({Reason})";
}

public sealed record ConfigurationBackupRestored() : DomainEvent
{
    public override string EventName => "config.backup.restored";
    public override string Summary => "Configuration restored from a backup (restart required to fully apply)";
}
