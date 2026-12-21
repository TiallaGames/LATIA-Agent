
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using LLATIA.Core.DataLifecycle;
using LLATIA.Core.Learning;

namespace LLATIA.Services.DataLifecycle
{
    public static class AppDataLifecycleScopes
    {
        public static IReadOnlyList<DataLifecycleScopeProvider> Build(AppSettings settings, IServiceProvider sp)
        {
            var appRoot = LLATIA.Services.BackendStoragePaths.DocumentsDirectory;
            var personaDirectory = sp.GetService<Microsoft.Extensions.Options.IOptions<Core.TiallaHostOptions>>()?.Value.PersonaDirectory
                ?? Path.Combine(appRoot, "personas");
            var personaRoot = Path.GetDirectoryName(Path.GetFullPath(personaDirectory)) ?? appRoot;
            var providers = new List<DataLifecycleScopeProvider>
            {
                new(DataLifecycleScope.Memory,
                    GetUsage: () =>
                    {
                        var store = sp.GetService<Core.Memory.MemoryStore>();
                        if (store is null) return new DataLifecycleScopeUsage(-1, 0, 0, "memory store unavailable");
                        var semantic = store.CountSemanticMemoriesAsync().GetAwaiter().GetResult();
                        var chat = store.CountChatMessagesAsync().GetAwaiter().GetResult();
                        return new DataLifecycleScopeUsage(FileBytes(Path.Combine(appRoot, "tialla-memory.db")),
                            semantic + chat, 0, $"{semantic} memories · {chat} chat messages");
                    },
                    CleanupExpired: async ct =>
                    {
                        var store = sp.GetService<Core.Memory.MemoryStore>();
                        if (store is null) return 0;
                        await store.CleanupExpiredAsync().ConfigureAwait(false);
                        return 0;
                    },
                    ExportText: (req, ct) =>
                    {
                        var store = sp.GetService<Core.Memory.MemoryStore>();
                        if (store is null) return Task.FromResult<string?>(null);
                        var semantic = store.CountSemanticMemoriesAsync().GetAwaiter().GetResult();
                        var chat = store.CountChatMessagesAsync().GetAwaiter().GetResult();
                        return Task.FromResult<string?>(
                            $"# Memory summary (redacted)\n\n- Semantic memories: {semantic}\n- Chat messages: {chat}\n\n" +
                            "Raw memory content is reviewed and exported per-item from the Memory Palace.");
                    })
                {
                    RetentionClass = DataLifecycleRetentionClass.UserApproved,
                    Notes = "Only EXPIRED records sweep; content edits/deletes live in the Memory Palace.",
                },

                new(DataLifecycleScope.WebCache,
                    GetUsage: () =>
                    {
                        var cache = sp.GetService<Core.Web.IWebContentCache>();
                        if (cache is null) return new DataLifecycleScopeUsage(-1, 0, 0, "web cache unavailable");
                        var (total, fresh, stale, expired, pinned) = cache.Counts();
                        return new DataLifecycleScopeUsage(FileBytes(Path.Combine(appRoot, "tialla-web-cache.db")),
                            total, pinned, $"{fresh} fresh · {stale} stale · {expired} expired");
                    },
                    CleanupExpired: ct => Task.FromResult(sp.GetService<Core.Web.IWebContentCache>()?.CleanupExpired() ?? 0))
                {
                    RetentionClass = DataLifecycleRetentionClass.Rebuildable,
                    Notes = "Fingerprints only; pinned records are never removed.",
                },

                new(DataLifecycleScope.Artifacts,
                    GetUsage: () =>
                    {
                        var store = sp.GetService<Core.Artifacts.ArtifactTraceStore>();
                        if (store is null) return new DataLifecycleScopeUsage(-1, 0, 0, "artifact store unavailable");
                        var s = store.Stats();
                        var orphan = s.OrphanBlobCount > 0 ? $" · {s.OrphanBlobCount} orphan blob(s)" : "";
                        return new DataLifecycleScopeUsage(s.PhysicalBytes, s.ArtifactCount, 0,
                            $"{s.ArtifactCount} artifact(s) · {s.ScreenshotCount} screenshot(s) · DB {FormatBytes(s.DatabaseBytes)} · blobs {FormatBytes(s.BlobBytes)}{orphan}");
                    },
                    CleanupExpired: ct => Task.FromResult(sp.GetService<Core.Artifacts.ArtifactTraceStore>()?.Cleanup() ?? 0),
                    ExportText: (req, ct) =>
                    {
                        var store = sp.GetService<Core.Artifacts.ArtifactTraceStore>();
                        if (store is null) return Task.FromResult<string?>(null);
                        var s = store.Stats();
                        return Task.FromResult<string?>(
                            $"# Artifact store summary (redacted)\n\n- Artifacts: {s.ArtifactCount}\n- Screenshots: {s.ScreenshotCount}\n" +
                            $"- Traces: {s.TraceCount} ({s.EventCount} event(s))\n- Logical bytes: {s.TotalBytes:N0}\n" +
                            $"- Physical bytes: {s.PhysicalBytes:N0}\n- LiteDB bytes: {s.DatabaseBytes:N0}\n" +
                            $"- Inline bytes: {s.InlineBytes:N0}\n- Blob bytes: {s.BlobBytes:N0} ({s.BlobFileCount} file(s))\n" +
                            $"- Orphan blob bytes: {s.OrphanBlobBytes:N0} ({s.OrphanBlobCount} file(s))");
                    })
                {
                    RetentionClass = DataLifecycleRetentionClass.Default,
                    Notes = "Existing retention rules apply; pinned artifacts are preserved by the store.",
                },
                new(DataLifecycleScope.Traces,
                    GetUsage: () =>
                    {
                        var store = sp.GetService<Core.Artifacts.ArtifactTraceStore>();
                        if (store is null) return new DataLifecycleScopeUsage(-1, 0, 0, "trace store unavailable");
                        var s = store.Stats();
                        return new DataLifecycleScopeUsage(-1, s.TraceCount, 0, $"{s.TraceCount} trace(s) · {s.EventCount} event(s)");
                    },
                    CleanupExpired: ct => Task.FromResult(sp.GetService<Core.Artifacts.ArtifactTraceStore>()?.CleanupTraces() ?? 0))
                {
                    RetentionClass = DataLifecycleRetentionClass.Diagnostic,
                },

                FolderScope(DataLifecycleScope.DiagnosticBundles, Path.Combine(appRoot, "exports"), appRoot,
                    DataLifecycleRetentionClass.Ephemeral, "Export bundles; safe to clear (re-exportable)."),
                FolderScope(DataLifecycleScope.SettingsSnapshots, Path.Combine(appRoot, "backups"), appRoot,
                    DataLifecycleRetentionClass.Diagnostic, "Backup bundles; clear old ones after verifying."),
                FolderScope(DataLifecycleScope.EvalReports, Path.Combine(appRoot, "evals"), appRoot,
                    DataLifecycleRetentionClass.Diagnostic, "Eval fixture folder; reports live in the Artifact Store.",
                    cleanup: false),

                new(DataLifecycleScope.PersonaLibrary,
                    GetUsage: () => FolderUsage(personaDirectory, personaRoot, "persona packages"))
                {
                    RetentionClass = DataLifecycleRetentionClass.Imported,
                    DestructiveCleanup = true,
                    Notes = "Installed packages — remove only from the Persona Library with confirmation.",
                },
                new(DataLifecycleScope.PluginRegistry,
                    GetUsage: () => FolderUsage(Path.Combine(appRoot, "plugins"), appRoot, "plugin packages"))
                {
                    RetentionClass = DataLifecycleRetentionClass.Imported,
                    DestructiveCleanup = true,
                    Notes = "Installed packages — uninstall only from Agent Plugins with confirmation.",
                },
                new(DataLifecycleScope.AgentTasks,
                    GetUsage: () => new DataLifecycleScopeUsage(
                        FileBytes(Path.Combine(appRoot, "tialla-agent-tasks.db")), 0, 0, "durable task history (bounded by its store)"))
                {
                    RetentionClass = DataLifecycleRetentionClass.Default,
                    Notes = "The durable task store bounds itself; per-task purge is a follow-up.",
                },
                new(DataLifecycleScope.AgentLearning,
                    GetUsage: () =>
                    {
                        var learning = sp.GetService<IAgentLearningService>();
                        if (learning is null) return new DataLifecycleScopeUsage(-1, 0, 0, "agent learning store unavailable");
                        var s = learning.GetStats();
                        var itemCount = (int)Math.Min(int.MaxValue, s.ProposalsCreated + s.SignalsCollected + s.Runs);
                        return new DataLifecycleScopeUsage(
                            FileBytes(Path.Combine(appRoot, "learning.db")),
                            itemCount,
                            (int)Math.Min(int.MaxValue, s.Approved + s.AutoApplied),
                            $"{s.PendingNow} pending proposal(s) · {s.Runs} run(s) · {s.SignalsCollected} signal(s)");
                    },
                    CleanupExpired: ct => sp.GetService<IAgentLearningService>()?.RunDecayAsync(ct) ?? Task.FromResult(0),
                    ExportText: (req, ct) =>
                    {
                        var learning = sp.GetService<IAgentLearningService>();
                        if (learning is null) return Task.FromResult<string?>(null);
                        var s = learning.GetStats();
                        return Task.FromResult<string?>(
                            "# Agent learning summary (redacted)\n\n" +
                            $"- Runs: {s.Runs}\n- Signals collected: {s.SignalsCollected}\n" +
                            $"- Proposals created: {s.ProposalsCreated}\n- Pending now: {s.PendingNow}\n" +
                            $"- Auto-applied: {s.AutoApplied}\n- Approved: {s.Approved}\n" +
                            $"- Rejected: {s.Rejected}\n- Expired: {s.Expired}\n\n" +
                            "Proposal content, journal details, and effectiveness rows stay in the AI Learning review surface.");
                    })
                {
                    RetentionClass = DataLifecycleRetentionClass.UserApproved,
                    Notes = "Decay only expires stale pending proposals and journals low-value applied items; no learned content is silently deleted.",
                },
            };
            return providers;
        }


        private static DataLifecycleScopeProvider FolderScope(DataLifecycleScope scope, string folder, string root,
            DataLifecycleRetentionClass cls, string notes, bool cleanup = true) =>
            new(scope,
                GetUsage: () => FolderUsage(folder, root, scope.ToString()),
                CleanupExpired: cleanup
                    ? ct => Task.FromResult(DeleteOldFolderEntries(folder, root, TimeSpan.FromDays(14)))
                    : null)
            {
                RetentionClass = cls,
                Notes = notes,
            };

        private static DataLifecycleScopeUsage FolderUsage(string folder, string root, string label)
        {
            try
            {
                if (!DataLifecyclePathGuard.IsInsideRoot(folder, root) || !Directory.Exists(folder))
                    return new DataLifecycleScopeUsage(0, 0, 0, $"no {label} yet");
                long bytes = 0;
                var count = 0;
                foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
                {
                    bytes += new FileInfo(file).Length;
                    count++;
                }
                return new DataLifecycleScopeUsage(bytes, count, 0, $"{count} file(s)");
            }
            catch (Exception ex) { return new DataLifecycleScopeUsage(-1, 0, 0, $"scan failed ({ex.GetType().Name})"); }
        }

        private static int DeleteOldFolderEntries(string folder, string root, TimeSpan maxAge)
        {
            try
            {
                if (!DataLifecyclePathGuard.IsInsideRoot(folder, root) || !Directory.Exists(folder)) return 0;
                var cutoff = DateTime.UtcNow - maxAge;
                var removed = 0;
                foreach (var entry in Directory.EnumerateFileSystemEntries(folder))
                {
                    if (!DataLifecyclePathGuard.IsInsideRoot(entry, folder)) continue;
                    try
                    {
                        var info = new FileInfo(entry);
                        var isDir = (info.Attributes & FileAttributes.Directory) != 0;
                        var written = isDir ? new DirectoryInfo(entry).LastWriteTimeUtc : info.LastWriteTimeUtc;
                        if (written > cutoff) continue;
                        if (isDir) Directory.Delete(entry, recursive: true);
                        else File.Delete(entry);
                        removed++;
                    }
                    catch {                            }
                }
                return removed;
            }
            catch { return 0; }
        }

        private static long FileBytes(string path)
        {
            try { return File.Exists(path) ? new FileInfo(path).Length : 0; }
            catch { return -1; }
        }

        private static string FormatBytes(long bytes)
            => bytes < 0 ? "unknown"
            : bytes < 1024 ? $"{bytes} B"
            : bytes < 1024 * 1024 ? $"{bytes / 1024.0:0.#} KB"
            : $"{bytes / 1024.0 / 1024.0:0.#} MB";
    }
}
