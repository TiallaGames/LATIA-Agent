
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLATIA.Core.Events;

namespace LLATIA.Core.Configuration;

public sealed class ConfigurationMigrationService : IConfigurationMigrationService
{
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    private readonly object _gate = new();
    private readonly List<ConfigurationMigrationStep> _steps;
    private readonly IConfigurationBackupService _backups;
    private readonly IDomainEventBus? _bus;
    private readonly int _maxHistory;
    private readonly List<ConfigurationMigrationResult> _history = new();

    public ConfigurationMigrationService(
        IReadOnlyList<ConfigurationMigrationStep> steps,
        IConfigurationBackupService backups,
        ConfigurationSchemaVersion? currentVersion = null,
        IDomainEventBus? bus = null,
        int maxHistory = 10)
    {
        _steps = (steps ?? Array.Empty<ConfigurationMigrationStep>()).OrderBy(s => s.FromVersion).ToList();
        _backups = backups;
        CurrentVersion = currentVersion ?? ConfigurationSchemaVersion.Current;
        _bus = bus;
        _maxHistory = Math.Max(1, maxHistory);
    }

    public ConfigurationSchemaVersion CurrentVersion { get; }
    public IReadOnlyList<ConfigurationMigrationStep> Steps => _steps;
    public ConfigurationMigrationResult? LastResult { get; private set; }
    public IReadOnlyList<ConfigurationMigrationResult> History { get { lock (_gate) return _history.ToList(); } }
    public event Action? Changed;

    public IReadOnlyList<ConfigurationMigrationStep> Plan(ConfigurationSchemaVersion from)
    {
        var chain = new List<ConfigurationMigrationStep>();
        var v = from.Value;
        while (v < CurrentVersion.Value)
        {
            var step = _steps.FirstOrDefault(s => s.FromVersion == v && s.ToVersion == v + 1);
            if (step is null) break;
            chain.Add(step);
            v++;
        }
        return chain;
    }

    public ConfigurationMigrationResult MigrateFile(string configFilePath)
    {
        var sw = Stopwatch.StartNew();
        ConfigurationMigrationResult result;
        try
        {
            result = Run(configFilePath, sw);
        }
        catch (Exception ex)
        {
            result = new ConfigurationMigrationResult(ConfigurationMigrationOutcome.Failed,
                ConfigurationSchemaVersion.Unversioned, CurrentVersion,
                Array.Empty<ConfigurationMigrationStepRecord>(), null,
                "migration coordinator fault: " + ex.GetType().Name, DateTimeOffset.UtcNow, sw.Elapsed.TotalMilliseconds);
        }
        Record(result);
        return result;
    }

    private ConfigurationMigrationResult Run(string path, Stopwatch sw)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return Result(ConfigurationMigrationOutcome.NoConfigFile, CurrentVersion, CurrentVersion,
                null, "no configuration file yet (fresh install)", sw);

        JsonObject obj;
        try
        {
            var text = File.ReadAllText(path);
            var node = JsonNode.Parse(text);
            if (node is not JsonObject parsed) throw new JsonException("root is not an object");
            obj = parsed;
        }
        catch
        {
            Publish(new ConfigurationMalformedDetected { Severity = DomainEventSeverity.Warning });
            return Result(ConfigurationMigrationOutcome.MalformedConfig, ConfigurationSchemaVersion.Unversioned, CurrentVersion,
                null, "configuration file is not valid JSON — left untouched for recovery", sw);
        }

        var from = new ConfigurationSchemaVersion(ReadVersion(obj));

        if (from > CurrentVersion)
            return Result(ConfigurationMigrationOutcome.NewerThanSupported, from, CurrentVersion,
                null, $"config is {from} but this build supports {CurrentVersion} — not downgraded", sw);

        if (from >= CurrentVersion)
            return Result(ConfigurationMigrationOutcome.NotNeeded, from, CurrentVersion, null, "already current", sw);

        var plan = Plan(from);
        if (plan.Count == 0 || plan[^1].ToVersion != CurrentVersion.Value)
            return Result(ConfigurationMigrationOutcome.Failed, from, CurrentVersion, null,
                "no complete migration path — configuration left unchanged", sw);

        Publish(new ConfigurationMigrationNeeded(from.Value, CurrentVersion.Value, plan.Count));

        var backup = _backups.CreateBackup(path, $"pre-migration v{from.Value}->v{CurrentVersion.Value}");
        if (backup is null)
            return Result(ConfigurationMigrationOutcome.NotNeeded, from, CurrentVersion, null,
                "backup unavailable — migration deferred; configuration loaded as-is", sw);

        var records = new List<ConfigurationMigrationStepRecord>();
        var workingVersion = from.Value;
        foreach (var step in plan)
        {
            try
            {
                step.Apply(obj);
                records.Add(new ConfigurationMigrationStepRecord(step.FromVersion, step.ToVersion, step.Description, true, "ok"));
                workingVersion = step.ToVersion;
            }
            catch (Exception ex)
            {
                records.Add(new ConfigurationMigrationStepRecord(step.FromVersion, step.ToVersion, step.Description, false, ex.GetType().Name));
                _backups.Restore(backup.Id, path);
                Publish(new ConfigurationMigrationFailed(from.Value, step.FromVersion, "apply") { Severity = DomainEventSeverity.Warning });
                return Result(ConfigurationMigrationOutcome.Failed, from, CurrentVersion, backup.Path,
                    $"step v{step.FromVersion}->v{step.ToVersion} failed ({ex.GetType().Name}); original restored", sw, records);
            }
        }

        obj[ConfigurationSchemaVersion.JsonPropertyName] = CurrentVersion.Value;
        try
        {
            var migrated = obj.ToJsonString(WriteOptions);
            _ = JsonNode.Parse(migrated);
            var tmp = path + ".migrate.tmp";
            File.WriteAllText(tmp, migrated);
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            _backups.Restore(backup.Id, path);
            Publish(new ConfigurationMigrationFailed(from.Value, workingVersion, "write") { Severity = DomainEventSeverity.Warning });
            return Result(ConfigurationMigrationOutcome.Failed, from, CurrentVersion, backup.Path,
                "write failed (" + ex.GetType().Name + "); original restored", sw, records);
        }

        Publish(new ConfigurationMigrationCompleted(from.Value, CurrentVersion.Value, plan.Count, sw.Elapsed.TotalMilliseconds));
        return Result(ConfigurationMigrationOutcome.Migrated, from, CurrentVersion, backup.Path,
            $"migrated v{from.Value} → v{CurrentVersion.Value}", sw, records);
    }


    private static int ReadVersion(JsonObject obj)
    {
        try
        {
            if (obj.TryGetPropertyValue(ConfigurationSchemaVersion.JsonPropertyName, out var node)
                && node is JsonValue v && v.TryGetValue<int>(out var i))
                return i;
        }
        catch {                                 }
        return ConfigurationSchemaVersion.Unversioned.Value;
    }

    private static ConfigurationMigrationResult Result(
        ConfigurationMigrationOutcome outcome, ConfigurationSchemaVersion from, ConfigurationSchemaVersion to,
        string? backupPath, string note, Stopwatch sw, IReadOnlyList<ConfigurationMigrationStepRecord>? steps = null)
        => new(outcome, from, to, steps ?? Array.Empty<ConfigurationMigrationStepRecord>(), backupPath,
            note, DateTimeOffset.UtcNow, sw.Elapsed.TotalMilliseconds);

    private void Record(ConfigurationMigrationResult result)
    {
        lock (_gate)
        {
            LastResult = result;
            _history.Add(result);
            while (_history.Count > _maxHistory) _history.RemoveAt(0);
        }
        try { Changed?.Invoke(); } catch { }
    }

    private void Publish(DomainEvent evt)
    {
        try { _bus?.Publish(evt with { Source = "ConfigMigration" }); } catch { }
    }
}
