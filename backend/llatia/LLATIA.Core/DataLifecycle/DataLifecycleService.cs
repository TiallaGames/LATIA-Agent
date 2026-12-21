
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Events;

namespace LLATIA.Core.DataLifecycle
{
    public sealed class DataLifecycleService : IDataLifecycleService
    {
        private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

        private readonly object _gate = new();
        private readonly IReadOnlyList<DataLifecycleScopeProvider> _providers;
        private readonly IDomainEventBus? _bus;
        private readonly string _exportsRoot;
        private readonly string _backupsRoot;
        private readonly List<DataLifecycleExecutionResult> _history = new();
        private StoragePressureLevel _pressure = StoragePressureLevel.Normal;

        public DataLifecycleService(
            IReadOnlyList<DataLifecycleScopeProvider> providers,
            string exportsRoot,
            string backupsRoot,
            DataLifecyclePolicy? policy = null,
            IDomainEventBus? bus = null)
        {
            _providers = providers ?? Array.Empty<DataLifecycleScopeProvider>();
            _exportsRoot = Path.GetFullPath(exportsRoot);
            _backupsRoot = Path.GetFullPath(backupsRoot);
            Policy = (policy ?? new DataLifecyclePolicy()).Normalized();
            _bus = bus;
        }

        public DataLifecyclePolicy Policy { get; }

        public event Action? Changed;

        public IReadOnlyList<DataLifecycleExecutionResult> RecentExecutions
        {
            get { lock (_gate) return _history.ToArray(); }
        }


        public StoragePressureSnapshot Scan()
        {
            Publish(new DataLifecycleScanStarted(_providers.Count));
            var usage = new Dictionary<DataLifecycleScope, DataLifecycleScopeUsage>();
            long totalKnown = 0;
            long knownScopes = 0;
            foreach (var provider in _providers)
            {
                DataLifecycleScopeUsage u;
                try { u = provider.GetUsage() ?? new DataLifecycleScopeUsage(-1, 0, 0, "unavailable"); }
                catch (Exception ex) { u = new DataLifecycleScopeUsage(-1, 0, 0, $"scan failed ({ex.GetType().Name})"); }
                usage[provider.Scope] = u;
                if (u.Bytes >= 0) { totalKnown += u.Bytes; knownScopes++; }
            }

            var level = totalKnown >= Policy.CriticalBytes ? StoragePressureLevel.Critical
                : totalKnown >= Policy.WarningBytes ? StoragePressureLevel.Warning
                : StoragePressureLevel.Normal;
            StoragePressureLevel previous;
            lock (_gate) { previous = _pressure; _pressure = level; }
            if (level != previous)
                Publish(new StoragePressureChanged(previous, level, totalKnown)
                { Severity = level == StoragePressureLevel.Critical ? DomainEventSeverity.Warning : DomainEventSeverity.Info });

            return new StoragePressureSnapshot(totalKnown, knownScopes, level, usage, DateTimeOffset.UtcNow);
        }


        public DataLifecyclePlan CreateCleanupPlan()
        {
            var snapshot = Scan();
            var items = new List<DataLifecyclePlanItem>();

            foreach (var provider in _providers
                .OrderBy(p => p.RetentionClass switch
                {
                    DataLifecycleRetentionClass.Ephemeral => 0,
                    DataLifecycleRetentionClass.Rebuildable => 1,
                    DataLifecycleRetentionClass.Diagnostic => 2,
                    _ => 3,
                }))
            {
                if (items.Count >= Policy.MaxPlanItems) break;
                var usage = snapshot.UsageByScope.TryGetValue(provider.Scope, out var u)
                    ? u : new DataLifecycleScopeUsage(-1, 0, 0, "");

                if (provider.CleanupExpired is null || provider.DestructiveCleanup)
                {
                    if (provider.DestructiveCleanup)
                        items.Add(new DataLifecyclePlanItem(provider.Scope, DataLifecycleAction.RequireReview,
                            provider.RetentionClass, usage.ItemCount, Math.Max(0, usage.Bytes), usage.PinnedCount,
                            "Contains user content — review/delete only through its own page.")
                        { Executable = false, RiskLevel = "High" });
                    continue;
                }

                var action = provider.RetentionClass switch
                {
                    DataLifecycleRetentionClass.Ephemeral => DataLifecycleAction.Delete,
                    DataLifecycleRetentionClass.Rebuildable => DataLifecycleAction.Rebuild,
                    DataLifecycleRetentionClass.Diagnostic => DataLifecycleAction.Expire,
                    DataLifecycleRetentionClass.Sensitive => DataLifecycleAction.RequireReview,
                    _ => DataLifecycleAction.Expire,
                };
                var executable = action != DataLifecycleAction.RequireReview;
                items.Add(new DataLifecyclePlanItem(provider.Scope, action, provider.RetentionClass,
                    usage.ItemCount, Math.Max(0, usage.Bytes), usage.PinnedCount,
                    executable
                        ? $"Safe cleanup via the store's own expired/LRU sweep. {provider.Notes}".TrimEnd()
                        : $"Sensitive scope — review required. {provider.Notes}".TrimEnd())
                { Executable = executable, RiskLevel = executable ? "Low" : "Medium" });
            }

            var plan = new DataLifecyclePlan(
                Guid.NewGuid().ToString("N")[..10], DateTimeOffset.UtcNow, items,
                items.Where(i => i.Executable).Sum(i => Math.Max(0, i.EstimatedBytes)),
                items.Where(i => i.Executable).Sum(i => i.EstimatedItems),
                items.Sum(i => i.PinnedPreserved),
                snapshot.Level);
            Publish(new DataLifecyclePlanCreated(plan.PlanId, plan.Items.Count, plan.TotalEstimatedBytes));
            return plan;
        }

        public async Task<DataLifecycleExecutionResult> ExecutePlanAsync(DataLifecyclePlan plan, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(plan);
            var sw = Stopwatch.StartNew();
            var removed = new Dictionary<DataLifecycleScope, int>();
            var errors = new List<string>();
            var cancelled = false;

            var executable = plan.Items.Where(i => i.Executable).ToList();
            Publish(new DataCleanupStarted(plan.PlanId, executable.Count));

            foreach (var item in executable)
            {
                if (ct.IsCancellationRequested) { cancelled = true; break; }
                var provider = _providers.FirstOrDefault(p => p.Scope == item.Scope);
                if (provider?.CleanupExpired is null) continue;
                try
                {
                    removed[item.Scope] = await provider.CleanupExpired(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { cancelled = true; break; }
                catch (Exception ex)
                {
                    errors.Add($"{item.Scope}: {ex.GetType().Name}");
                }
            }

            sw.Stop();
            var result = new DataLifecycleExecutionResult(plan.PlanId, DateTimeOffset.UtcNow - sw.Elapsed,
                sw.Elapsed, removed, errors, cancelled);
            lock (_gate)
            {
                _history.Insert(0, result);
                while (_history.Count > Policy.MaxLifecycleHistory) _history.RemoveAt(_history.Count - 1);
            }
            Publish(new DataCleanupCompleted(plan.PlanId, result.TotalRemoved, errors.Count, cancelled)
            { Severity = errors.Count > 0 ? DomainEventSeverity.Warning : DomainEventSeverity.Info });
            RaiseChanged();
            return result;
        }


        public async Task<DataExportResult> ExportAsync(DataExportRequest request, CancellationToken ct = default)
        {
            var (success, dir, manifest, error) = await WriteBundleAsync(
                "Export", _exportsRoot, request?.Scopes ?? Array.Empty<DataLifecycleScope>(), ct).ConfigureAwait(false);
            if (success) Publish(new DataExportCreated(manifest!.Scopes.Count, manifest.Redacted));
            return new DataExportResult(success, dir, manifest, error);
        }

        public async Task<DataBackupResult> BackupAsync(DataBackupRequest request, CancellationToken ct = default)
        {
            var (success, dir, manifest, error) = await WriteBundleAsync(
                "Backup", _backupsRoot, request?.Scopes ?? Array.Empty<DataLifecycleScope>(), ct).ConfigureAwait(false);
            if (success) Publish(new DataBackupCreated(manifest!.Scopes.Count));
            return new DataBackupResult(success, dir, manifest, error);
        }

        private async Task<(bool Success, string? Dir, DataExportManifest? Manifest, string? Error)> WriteBundleAsync(
            string kind, string root, IReadOnlyList<DataLifecycleScope> scopes, CancellationToken ct)
        {
            try
            {
                if (scopes.Count == 0) return (false, null, null, "no scopes selected");
                Directory.CreateDirectory(root);
                var dir = Path.Combine(root, $"{kind.ToLowerInvariant()}-{DateTime.UtcNow:yyyyMMdd-HHmmss}");
                if (!DataLifecyclePathGuard.IsInsideRoot(dir, root)) return (false, null, null, "unsafe target path");
                Directory.CreateDirectory(dir);

                var counts = new Dictionary<string, int>();
                foreach (var scope in scopes.Distinct())
                {
                    ct.ThrowIfCancellationRequested();
                    var provider = _providers.FirstOrDefault(p => p.Scope == scope);
                    if (provider?.ExportText is null) { counts[scope.ToString()] = 0; continue; }

                    var content = await provider.ExportText(new DataExportRequest(scopes), ct).ConfigureAwait(false);
                    if (string.IsNullOrEmpty(content)) { counts[scope.ToString()] = 0; continue; }

                    var redacted = Agents.SecretRedactor.Redact(content) ?? content;
                    var file = Path.Combine(dir, $"{scope.ToString().ToLowerInvariant()}.md");
                    if (!DataLifecyclePathGuard.IsInsideRoot(file, root)) continue;
                    await File.WriteAllTextAsync(file, redacted, ct).ConfigureAwait(false);
                    counts[scope.ToString()] = 1;
                }

                var manifest = new DataExportManifest(
                    SchemaVersion: 1,
                    AppVersion: typeof(DataLifecycleService).Assembly.GetName().Version?.ToString() ?? "0.0",
                    Kind: kind,
                    Scopes: scopes.Select(s => s.ToString()).Distinct().ToArray(),
                    Counts: counts,
                    Redacted: true,
                    CreatedUtc: DateTimeOffset.UtcNow);
                await File.WriteAllTextAsync(Path.Combine(dir, "manifest.json"),
                    JsonSerializer.Serialize(manifest, Json), ct).ConfigureAwait(false);

                RaiseChanged();
                return (true, dir, manifest, null);
            }
            catch (OperationCanceledException) { return (false, null, null, "cancelled"); }
            catch (Exception ex) { return (false, null, null, $"{kind.ToLowerInvariant()} failed ({ex.GetType().Name})"); }
        }

        public async Task<DataRestoreResult> ValidateRestoreAsync(DataRestoreRequest request, CancellationToken ct = default)
        {
            Publish(new DataRestoreStarted("manifest-validation"));
            var issues = new List<string>();
            DataExportManifest? manifest = null;
            try
            {
                var path = Path.Combine(request?.ManifestDirectory ?? "", "manifest.json");
                if (!File.Exists(path)) issues.Add("manifest.json not found in the selected folder");
                else
                {
                    manifest = JsonSerializer.Deserialize<DataExportManifest>(
                        await File.ReadAllTextAsync(path, ct).ConfigureAwait(false));
                    if (manifest is null) issues.Add("manifest.json is empty or invalid");
                    else
                    {
                        if (manifest.SchemaVersion != 1) issues.Add($"unsupported schema version {manifest.SchemaVersion}");
                        if (!manifest.Redacted) issues.Add("bundle is not marked redacted — refusing to preview");
                        if (manifest.Scopes.Count == 0) issues.Add("bundle contains no scopes");
                        foreach (var scope in manifest.Scopes)
                        {
                            var file = Path.Combine(request!.ManifestDirectory, $"{scope.ToLowerInvariant()}.md");
                            if (manifest.Counts.TryGetValue(scope, out var n) && n > 0 && !File.Exists(file))
                                issues.Add($"declared scope file missing: {scope}");
                        }
                    }
                }
            }
            catch (Exception ex) { issues.Add($"validation failed ({ex.GetType().Name})"); }

            var valid = manifest is not null && issues.Count == 0;
            Publish(new DataRestoreCompleted(valid, Applied: false));
            return new DataRestoreResult(valid, manifest, issues, Applied: false);
        }


        private void Publish(DomainEvent evt)
        {
            try { _bus?.Publish(evt with { Source = "DataLifecycle" }); } catch {                   }
        }

        private void RaiseChanged()
        {
            try { Changed?.Invoke(); } catch {                                                   }
        }
    }
}
