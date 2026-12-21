
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using LLATIA.Core.Events;

namespace LLATIA.Core.Configuration;

public sealed class ConfigurationBackupService : IConfigurationBackupService
{
    private sealed class MetaDto { public string Reason { get; set; } = ""; public DateTimeOffset CreatedUtc { get; set; } }

    private const string BackupExtension = ".bak";
    private readonly object _gate = new();
    private readonly string _dir;
    private readonly int _maxBackups;
    private readonly IDomainEventBus? _bus;

    public ConfigurationBackupService(string backupDirectory, int maxBackups = 20, IDomainEventBus? bus = null)
    {
        _dir = Path.GetFullPath(backupDirectory);
        _maxBackups = Math.Max(1, maxBackups);
        _bus = bus;
    }

    public string BackupDirectory => _dir;

    public ConfigurationBackupInfo? CreateBackup(string sourceFile, string reason)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(sourceFile) || !File.Exists(sourceFile)) return null;
            Directory.CreateDirectory(_dir);

            var name = Path.GetFileNameWithoutExtension(sourceFile);
            var id = $"{name}.{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss-fff}{BackupExtension}";
            var target = Path.Combine(_dir, id);
            if (!Path.GetFullPath(target).StartsWith(_dir, StringComparison.OrdinalIgnoreCase)) return null;

            lock (_gate)
            {
                File.Copy(sourceFile, target, overwrite: false);
                var info = new FileInfo(target);
                try
                {
                    File.WriteAllText(target + ".meta",
                        JsonSerializer.Serialize(new MetaDto { Reason = Clip(reason, 120), CreatedUtc = DateTimeOffset.UtcNow }));
                }
                catch {                            }

                Prune();
                Publish(new ConfigurationBackupCreated(Clip(reason, 60)));
                return new ConfigurationBackupInfo(id, target, info.CreationTimeUtc, info.Length, reason);
            }
        }
        catch { return null; }
    }

    public IReadOnlyList<ConfigurationBackupInfo> List()
    {
        try
        {
            if (!Directory.Exists(_dir)) return Array.Empty<ConfigurationBackupInfo>();
            var result = new List<ConfigurationBackupInfo>();
            foreach (var path in Directory.EnumerateFiles(_dir, "*" + BackupExtension))
            {
                var fi = new FileInfo(path);
                var reason = "";
                DateTimeOffset created = fi.CreationTimeUtc;
                try
                {
                    if (File.Exists(path + ".meta"))
                    {
                        var meta = JsonSerializer.Deserialize<MetaDto>(File.ReadAllText(path + ".meta"));
                        if (meta is not null) { reason = meta.Reason; created = meta.CreatedUtc; }
                    }
                }
                catch {                                  }
                result.Add(new ConfigurationBackupInfo(Path.GetFileName(path), path, created, fi.Length, reason));
            }
            return result.OrderByDescending(b => b.CreatedUtc).ToList();
        }
        catch { return Array.Empty<ConfigurationBackupInfo>(); }
    }

    public ConfigurationBackupInfo? RestoreLatest(string targetFile)
    {
        var latest = List().FirstOrDefault();
        if (latest is null) return null;
        return Restore(latest.Id, targetFile) ? latest : null;
    }

    public bool Restore(string backupId, string targetFile)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(backupId) || string.IsNullOrWhiteSpace(targetFile)) return false;
            var source = Path.Combine(_dir, Path.GetFileName(backupId));
            if (!File.Exists(source)) return false;
            if (!Path.GetFullPath(source).StartsWith(_dir, StringComparison.OrdinalIgnoreCase)) return false;

            lock (_gate)
            {
                var dir = Path.GetDirectoryName(Path.GetFullPath(targetFile));
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var tmp = targetFile + ".restore.tmp";
                File.Copy(source, tmp, overwrite: true);
                File.Move(tmp, targetFile, overwrite: true);
            }
            Publish(new ConfigurationBackupRestored());
            return true;
        }
        catch { return false; }
    }

    private void Prune()
    {
        try
        {
            var backups = Directory.EnumerateFiles(_dir, "*" + BackupExtension)
                .Select(p => new FileInfo(p))
                .OrderByDescending(f => f.CreationTimeUtc)
                .ToList();
            for (var i = _maxBackups; i < backups.Count; i++)
            {
                try { backups[i].Delete(); } catch { }
                try { File.Delete(backups[i].FullName + ".meta"); } catch { }
            }
        }
        catch {                              }
    }

    private static string Clip(string s, int max) => string.IsNullOrEmpty(s) ? "" : s.Length <= max ? s : s[..max];

    private void Publish(DomainEvent evt)
    {
        try { _bus?.Publish(evt with { Source = "ConfigBackup" }); } catch { }
    }
}
