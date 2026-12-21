
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Events;

namespace LLATIA.Core.DataLifecycle
{
    public enum DataLifecycleScope
    {
        Memory = 0, WebCache, Artifacts, Traces, Logs, EvalReports, MediaCache, UserFeedback,
        PermissionAudit, AgentTasks, Checkpoints, PersonaLibrary, PluginRegistry, ConnectorConfig,
        SettingsSnapshots, DiagnosticBundles, AgentLearning,
    }

    public enum DataLifecycleRetentionClass
    {
        Default = 0, Pinned, UserApproved, Ephemeral, Sensitive, Expired, Rebuildable, Imported, Diagnostic,
    }

    public enum DataLifecycleAction
    {
        Keep = 0, MarkStale, Expire, Hide, SoftDelete, Delete, Compact, Export, Backup, Restore,
        Rebuild, RequireReview,
    }

    public enum StoragePressureLevel { Normal = 0, Warning = 1, Critical = 2 }

    public sealed record DataLifecycleItem(
        string Id,
        DataLifecycleScope Scope,
        string RedactedSummary,
        long SizeBytes,
        DateTimeOffset CreatedUtc,
        DateTimeOffset? LastAccessedUtc,
        DateTimeOffset? ExpiresUtc,
        DataLifecycleRetentionClass RetentionClass,
        bool Pinned,
        bool Sensitive,
        DataLifecycleAction Recommendation)
    {
        public string? TaskId { get; init; }
        public string? CorrelationId { get; init; }
        public IReadOnlyList<string> DependencyRefs { get; init; } = Array.Empty<string>();
        public string RiskLevel { get; init; } = "Low";
    }

    public sealed record DataLifecycleScopeUsage(long Bytes, int ItemCount, int PinnedCount, string Summary);

    public sealed record DataLifecycleScopeProvider(
        DataLifecycleScope Scope,
        Func<DataLifecycleScopeUsage> GetUsage,
        Func<CancellationToken, Task<int>>? CleanupExpired = null,
        Func<DataExportRequest, CancellationToken, Task<string?>>? ExportText = null)
    {
        public DataLifecycleRetentionClass RetentionClass { get; init; } = DataLifecycleRetentionClass.Default;
        public bool DestructiveCleanup { get; init; }
        public string Notes { get; init; } = "";
    }

    public sealed record DataLifecyclePolicy
    {
        public long WarningBytes { get; init; } = 2L * 1024 * 1024 * 1024;
        public long CriticalBytes { get; init; } = 5L * 1024 * 1024 * 1024;
        public int MaxPlanItems { get; init; } = 64;
        public int MaxLifecycleHistory { get; init; } = 20;

        public DataLifecyclePolicy Normalized() => this with
        {
            WarningBytes = Math.Max(64L * 1024 * 1024, WarningBytes),
            CriticalBytes = Math.Max(WarningBytes + 1, CriticalBytes),
            MaxPlanItems = Math.Clamp(MaxPlanItems, 8, 512),
            MaxLifecycleHistory = Math.Clamp(MaxLifecycleHistory, 4, 100),
        };
    }

    public sealed record DataLifecyclePlanItem(
        DataLifecycleScope Scope,
        DataLifecycleAction Action,
        DataLifecycleRetentionClass RetentionClass,
        int EstimatedItems,
        long EstimatedBytes,
        int PinnedPreserved,
        string Reason)
    {
        public string RiskLevel { get; init; } = "Low";
        public bool Executable { get; init; } = true;
    }

    public sealed record DataLifecyclePlan(
        string PlanId,
        DateTimeOffset CreatedUtc,
        IReadOnlyList<DataLifecyclePlanItem> Items,
        long TotalEstimatedBytes,
        int TotalEstimatedItems,
        int TotalPinnedPreserved,
        StoragePressureLevel PressureAtPlanTime);

    public sealed record DataLifecycleExecutionResult(
        string PlanId,
        DateTimeOffset StartedUtc,
        TimeSpan Duration,
        IReadOnlyDictionary<DataLifecycleScope, int> RemovedByScope,
        IReadOnlyList<string> Errors,
        bool Cancelled)
    {
        public int TotalRemoved
        {
            get { var n = 0; foreach (var v in RemovedByScope.Values) n += v; return n; }
        }
    }

    public sealed record DataExportRequest(IReadOnlyList<DataLifecycleScope> Scopes)
    {
        public bool Redacted { get; init; } = true;
        public string? Reason { get; init; }
    }

    public sealed record DataExportManifest(
        int SchemaVersion,
        string AppVersion,
        string Kind,
        IReadOnlyList<string> Scopes,
        IReadOnlyDictionary<string, int> Counts,
        bool Redacted,
        DateTimeOffset CreatedUtc);

    public sealed record DataExportResult(bool Success, string? Directory, DataExportManifest? Manifest, string? Error)
    {
        public string? ArtifactId { get; init; }
    }

    public sealed record DataBackupRequest(IReadOnlyList<DataLifecycleScope> Scopes)
    {
        public string? Reason { get; init; }
    }

    public sealed record DataBackupResult(bool Success, string? Directory, DataExportManifest? Manifest, string? Error);

    public sealed record DataRestoreRequest(string ManifestDirectory);

    public sealed record DataRestoreResult(
        bool ManifestValid,
        DataExportManifest? Manifest,
        IReadOnlyList<string> Issues,
        bool Applied)
    {
        public string Note { get; init; } =
            "Validated preview only — applying a restore goes through each service's own import flow.";
    }

    public sealed record StoragePressureSnapshot(
        long TotalManagedBytes,
        long KnownByteScopes,
        StoragePressureLevel Level,
        IReadOnlyDictionary<DataLifecycleScope, DataLifecycleScopeUsage> UsageByScope,
        DateTimeOffset ComputedUtc);

    public interface IDataLifecycleService
    {
        DataLifecyclePolicy Policy { get; }

        StoragePressureSnapshot Scan();

        DataLifecyclePlan CreateCleanupPlan();

        Task<DataLifecycleExecutionResult> ExecutePlanAsync(DataLifecyclePlan plan, CancellationToken ct = default);

        Task<DataExportResult> ExportAsync(DataExportRequest request, CancellationToken ct = default);

        Task<DataBackupResult> BackupAsync(DataBackupRequest request, CancellationToken ct = default);

        Task<DataRestoreResult> ValidateRestoreAsync(DataRestoreRequest request, CancellationToken ct = default);

        IReadOnlyList<DataLifecycleExecutionResult> RecentExecutions { get; }

        event Action? Changed;
    }

    public static class DataLifecyclePathGuard
    {
        public static bool IsInsideRoot(string? path, string? root)
        {
            if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(root)) return false;
            try
            {
                var fullPath = Path.GetFullPath(path!);
                var fullRoot = Path.GetFullPath(root!);
                return fullPath.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }
    }


    public sealed record DataLifecycleScanStarted(int ScopeCount) : DomainEvent
    {
        public override string EventName => "data-lifecycle.scan-started";
        public override string Summary => $"Data lifecycle scan started ({ScopeCount} scope(s))";
    }

    public sealed record DataLifecyclePlanCreated(string PlanId, int Items, long EstimatedBytes) : DomainEvent
    {
        public override string EventName => "data-lifecycle.plan-created";
        public override string Summary => $"Cleanup plan {PlanId}: {Items} step(s), ≤{EstimatedBytes / 1024.0 / 1024.0:0.#} MB";
    }

    public sealed record DataCleanupStarted(string PlanId, int ExecutableItems) : DomainEvent
    {
        public override string EventName => "data-lifecycle.cleanup-started";
        public override string Summary => $"Cleanup {PlanId} started ({ExecutableItems} executable step(s))";
    }

    public sealed record DataCleanupCompleted(string PlanId, int Removed, int Errors, bool Cancelled) : DomainEvent
    {
        public override string EventName => "data-lifecycle.cleanup-completed";
        public override string Summary => $"Cleanup {PlanId}: removed {Removed}, {Errors} error(s){(Cancelled ? ", CANCELLED" : "")}";
    }

    public sealed record DataExportCreated(int ScopeCount, bool Redacted) : DomainEvent
    {
        public override string EventName => "data-lifecycle.export-created";
        public override string Summary => $"Data export created ({ScopeCount} scope(s); redacted: {Redacted})";
    }

    public sealed record DataBackupCreated(int ScopeCount) : DomainEvent
    {
        public override string EventName => "data-lifecycle.backup-created";
        public override string Summary => $"Data backup created ({ScopeCount} scope(s))";
    }

    public sealed record DataRestoreStarted(string Kind) : DomainEvent
    {
        public override string EventName => "data-lifecycle.restore-started";
        public override string Summary => $"Restore validation started ({Kind})";
    }

    public sealed record DataRestoreCompleted(bool ManifestValid, bool Applied) : DomainEvent
    {
        public override string EventName => "data-lifecycle.restore-completed";
        public override string Summary => $"Restore validation completed (valid: {ManifestValid}; applied: {Applied})";
    }

    public sealed record StoragePressureChanged(StoragePressureLevel Previous, StoragePressureLevel Current, long TotalBytes) : DomainEvent
    {
        public override string EventName => "data-lifecycle.pressure";
        public override string Summary => $"Storage pressure: {Previous} → {Current} ({TotalBytes / 1024.0 / 1024.0:0.#} MB managed)";
    }
}
