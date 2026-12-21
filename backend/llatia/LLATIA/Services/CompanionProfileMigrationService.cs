using System;
using System.Collections.Generic;
using System.IO;

namespace LLATIA.Services
{
    public sealed record CompanionMigrationReport(bool DidApply, string Reason, IReadOnlyList<string> MigratedPersonaIds)
    {
        public static CompanionMigrationReport Applied(IReadOnlyList<string> ids) => new(true, "applied", ids);
        public static CompanionMigrationReport Skipped(string reason) => new(false, reason, Array.Empty<string>());
    }

    public sealed class CompanionProfileMigrationService
    {
        private static readonly DateTimeOffset WindowStartUtc = new(2026, 6, 6, 15, 51, 42, TimeSpan.Zero);
        private static readonly DateTimeOffset WindowEndUtc = new(2026, 6, 8, 9, 9, 22, TimeSpan.Zero);

        private const int MigrationVersion = 1;

        private readonly CompanionModelProfileService _profiles;
        private readonly string _companionsPath;
        private readonly string _markerPath;
        private readonly string _backupDir;

        public CompanionProfileMigrationService(CompanionModelProfileService profiles, string? dataDirectory = null)
        {
            _profiles = profiles ?? throw new ArgumentNullException(nameof(profiles));
            var dir = string.IsNullOrWhiteSpace(dataDirectory)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LLATIA")
                : dataDirectory;
            _companionsPath = Path.Combine(dir, "companions.json");
            _markerPath = Path.Combine(dir, "migrations", $"flashattn-regression.v{MigrationVersion}.done");
            _backupDir = Path.Combine(dir, "config-backups");
        }

        public CompanionMigrationReport Run()
        {
            try
            {
                if (File.Exists(_markerPath))
                    return CompanionMigrationReport.Skipped("already applied (marker present)");

                var profiles = _profiles.Load();
                if (profiles.Count == 0)
                {
                    WriteMarker(Array.Empty<string>());
                    return CompanionMigrationReport.Skipped("no companion profiles");
                }

                var migrated = new List<string>();
                foreach (var p in profiles)
                {
                    if (!NeedsMigration(p)) continue;
                    p.Config.UseFlashAttention = true;
                    migrated.Add(p.PersonaId);
                }

                if (migrated.Count == 0)
                {
                    WriteMarker(migrated);
                    return CompanionMigrationReport.Skipped("no profiles in the regression window needed repair");
                }

                BackupCompanions();
                _profiles.SaveAll(profiles);
                WriteMarker(migrated);

                foreach (var id in migrated)
                    Console.WriteLine(
                        $"[CompanionMigration] Re-enabled Flash Attention for companion '{id}' — a stale " +
                        "UseFlashAttention=false was persisted during the 955b2f3..caeffc4 load-option regression window.");
                Console.WriteLine($"[CompanionMigration] Repaired {migrated.Count} companion profile(s); backup written to config-backups.");
                return CompanionMigrationReport.Applied(migrated);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[CompanionMigration] Skipped (error: {ex.Message}).");
                return CompanionMigrationReport.Skipped("error: " + ex.Message);
            }
        }

        private static bool NeedsMigration(CompanionModelProfile p)
        {
            if (p?.Config is not { UseFlashAttention: false }) return false;
            var when = p.UpdatedAtUtc.ToUniversalTime();
            return when >= WindowStartUtc && when <= WindowEndUtc;
        }

        private void BackupCompanions()
        {
            try
            {
                if (!File.Exists(_companionsPath)) return;
                Directory.CreateDirectory(_backupDir);
                var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss");
                var dest = Path.Combine(_backupDir, $"companions.{stamp}.flashattn-migration.bak.json");
                File.Copy(_companionsPath, dest, overwrite: false);
            }
            catch {                                                                                    }
        }

        private void WriteMarker(IReadOnlyList<string> migrated)
        {
            try
            {
                var markerDir = Path.GetDirectoryName(_markerPath);
                if (!string.IsNullOrEmpty(markerDir)) Directory.CreateDirectory(markerDir);
                var body =
                    $"version={MigrationVersion}\n" +
                    $"completedUtc={DateTimeOffset.UtcNow:O}\n" +
                    $"migrated={string.Join(",", migrated)}\n";
                File.WriteAllText(_markerPath, body);
            }
            catch {                                                                                       }
        }
    }
}
