
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Agents;
using LLATIA.Core.Artifacts;
using LLATIA.Core.Checkpoints;
using LLATIA.Core.Events;

namespace LLATIA.Core.Recovery;

public sealed record ProductRecoveryPolicy
{
    public int CrashLoopThreshold { get; init; } = 3;
    public int MaxRecentRuns { get; init; } = 30;
    public int MaxBundleSectionChars { get; init; } = 64_000;
}

public interface ICrashLoopMarker
{
    int BeginStartup();
    void MarkReady();
    int FailedStartups { get; }
}

public sealed class CrashLoopMarkerFileStore : ICrashLoopMarker
{
    private sealed class MarkerDto { public bool InProgress { get; set; } public int Failures { get; set; } public DateTimeOffset StartedUtc { get; set; } }

    private readonly object _gate = new();
    private readonly string _path;

    public CrashLoopMarkerFileStore(string directory)
    {
        Directory.CreateDirectory(directory);
        _path = Path.Combine(directory, "startup-marker.json");
    }

    public int FailedStartups { get { lock (_gate) return Read()?.Failures ?? 0; } }

    public int BeginStartup()
    {
        lock (_gate)
        {
            var marker = Read() ?? new MarkerDto();
            if (marker.InProgress) marker.Failures++;
            marker.InProgress = true;
            marker.StartedUtc = DateTimeOffset.UtcNow;
            Write(marker);
            return marker.Failures;
        }
    }

    public void MarkReady()
    {
        lock (_gate) Write(new MarkerDto { InProgress = false, Failures = 0, StartedUtc = DateTimeOffset.UtcNow });
    }

    private MarkerDto? Read()
    {
        try { return File.Exists(_path) ? JsonSerializer.Deserialize<MarkerDto>(File.ReadAllText(_path)) : null; }
        catch { return null; }
    }

    private void Write(MarkerDto marker)
    {
        try { File.WriteAllText(_path, JsonSerializer.Serialize(marker)); } catch { }
    }
}

public sealed class InMemoryCrashLoopMarker : ICrashLoopMarker
{
    private bool _inProgress;
    public int FailedStartups { get; private set; }
    public int BeginStartup() { if (_inProgress) FailedStartups++; _inProgress = true; return FailedStartups; }
    public void MarkReady() { _inProgress = false; FailedStartups = 0; }
}

public sealed class ProductRecoveryService : IProductRecoveryService
{
    private readonly object _gate = new();
    private readonly ProductRecoveryPolicy _policy;
    private readonly ICrashLoopMarker _crashMarker;
    private readonly IReadOnlyList<RecoveryCheck> _checks;
    private readonly IReadOnlyList<Func<StoreIntegrityRow>> _storeProbes;
    private readonly List<RecoveryAction> _actions = new();
    private readonly IReadOnlyList<DiagnosticSection> _bundleSections;
    private readonly ICheckpointService? _checkpoints;
    private readonly IArtifactStore? _artifacts;
    private readonly IDomainEventBus? _bus;
    private readonly string? _bundleRoot;

    private RecoveryState _state = RecoveryState.Normal;
    private RecoverySnapshot? _snapshot;
    private readonly HashSet<SafeModeProfile> _activeProfiles = new();
    private readonly List<RecoveryRun> _runs = new();

    public event Action? Changed;

    public ProductRecoveryService(
        ProductRecoveryPolicy? policy = null,
        ICrashLoopMarker? crashMarker = null,
        IReadOnlyList<RecoveryCheck>? checks = null,
        IReadOnlyList<Func<StoreIntegrityRow>>? storeProbes = null,
        IReadOnlyList<RecoveryAction>? actions = null,
        IReadOnlyList<DiagnosticSection>? bundleSections = null,
        ICheckpointService? checkpointService = null,
        IArtifactStore? artifactStore = null,
        IDomainEventBus? bus = null,
        string? bundleRoot = null)
    {
        _policy = policy ?? new ProductRecoveryPolicy();
        _crashMarker = crashMarker ?? new InMemoryCrashLoopMarker();
        _checks = checks ?? Array.Empty<RecoveryCheck>();
        _storeProbes = storeProbes ?? Array.Empty<Func<StoreIntegrityRow>>();
        if (actions is not null) _actions.AddRange(actions);
        _bundleSections = bundleSections ?? Array.Empty<DiagnosticSection>();
        _checkpoints = checkpointService;
        _artifacts = artifactStore;
        _bus = bus;
        _bundleRoot = bundleRoot;
    }

    public RecoveryState State { get { lock (_gate) return _state; } }
    public RecoverySnapshot? Snapshot { get { lock (_gate) return _snapshot; } }
    public IReadOnlyList<RecoveryRun> RecentRuns { get { lock (_gate) return _runs.ToList(); } }

    public void BeginStartup() { try { _crashMarker.BeginStartup(); } catch { } }
    public void MarkStartupReady() { try { _crashMarker.MarkReady(); } catch { } }


    public Task<RecoverySnapshot> RunStartupChecksAsync(CancellationToken ct = default)
        => Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            var findings = new List<RecoveryFinding>();
            var stores = new List<StoreIntegrityRow>();
            var crashCount = 0;
            try
            {
                Publish(new StartupRecoveryCheckStarted(_checks.Count));

                crashCount = SafeGet(() => _crashMarker.FailedStartups);
                if (crashCount >= _policy.CrashLoopThreshold)
                {
                    findings.Add(new RecoveryFinding(RecoveryReason.RepeatedCrashMarker, RecoverySeverity.Critical,
                        "startup", $"{crashCount} consecutive failed startups"));
                    Publish(new CrashLoopDetected(crashCount));
                }

                foreach (var check in _checks)
                {
                    ct.ThrowIfCancellationRequested();
                    RecoveryCheckResult result;
                    try { result = check.Probe() ?? RecoveryCheckResult.Pass(); }
                    catch (Exception ex) { result = RecoveryCheckResult.Fail(RecoverySeverity.Warning, "check fault: " + ex.GetType().Name); }
                    if (result.Ok) continue;
                    var finding = new RecoveryFinding(check.Reason, result.Severity, check.Id, Clip(result.RedactedDetail, 160));
                    findings.Add(finding);
                    Publish(new RecoveryFindingDetected(finding.Reason, finding.Severity));
                }

                foreach (var probe in _storeProbes)
                {
                    StoreIntegrityRow row;
                    try { row = probe(); }
                    catch (Exception ex) { row = new StoreIntegrityRow("(probe)", Required: false, Readable: false, ex.GetType().Name); }
                    stores.Add(row);
                    if (!row.Readable)
                        findings.Add(new RecoveryFinding(RecoveryReason.CorruptedOrLockedStore,
                            row.Required ? RecoverySeverity.Critical : RecoverySeverity.Warning,
                            row.StoreId, "store unreadable" + (row.DerivedRebuildable ? " (derived; safe rebuild available)" : "")));
                }
                Publish(new StoreIntegrityCheckCompleted(stores.Count, stores.Count(s => !s.Readable)));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                findings.Add(new RecoveryFinding(RecoveryReason.UnknownCriticalException, RecoverySeverity.Critical,
                    "recovery", "startup checks faulted: " + ex.GetType().Name));
            }

            var snapshot = Decide(findings, stores, crashCount, sw);
            lock (_gate)
            {
                _snapshot = snapshot;
                SetState(snapshot.State);
            }
            Publish(new StartupRecoveryCheckCompleted(snapshot.State, findings.Count, sw.Elapsed.TotalMilliseconds));
            RaiseChanged();
            return snapshot;
        }, ct);

    private RecoverySnapshot Decide(List<RecoveryFinding> findings, List<StoreIntegrityRow> stores, int crashCount, Stopwatch sw)
    {
        var criticals = findings.Where(f => f.Severity == RecoverySeverity.Critical).ToList();
        var profiles = new List<SafeModeProfile>();
        lock (_gate) profiles.AddRange(_activeProfiles);

        static bool IsModelReason(RecoveryReason r) => r is RecoveryReason.ModelLoadFailure
            or RecoveryReason.InvalidModelPath or RecoveryReason.NativeBackendUnavailable;
        var hardCriticals = criticals.Where(f => !IsModelReason(f.Reason)).ToList();
        var hasModelFailure = findings.Any(f => IsModelReason(f.Reason));

        var state = RecoveryState.Normal;
        if (hardCriticals.Count > 0) state = RecoveryState.SafeMode;
        else if (hasModelFailure) state = RecoveryState.OfflineOnly;
        else if (findings.Count > 0) state = findings.Any(f => f.Severity == RecoverySeverity.Warning)
            ? RecoveryState.Degraded : RecoveryState.NeedsAttention;

        if (criticals.Any(f => f.Reason is RecoveryReason.SettingsValidationCritical))
            AddProfile(profiles, SafeModeProfile.MinimalUiOnly);
        if (hasModelFailure)
            AddProfile(profiles, SafeModeProfile.NoModelOfflineOnly);
        if (criticals.Any(f => f.Reason == RecoveryReason.LocalApiUnsafeExposure))
            AddProfile(profiles, SafeModeProfile.DisableLocalApi);
        if (criticals.Any(f => f.Reason is RecoveryReason.ExtensionValidationFailure or RecoveryReason.RevokedOrQuarantinedPackage))
            AddProfile(profiles, SafeModeProfile.DisablePluginsGeneratedExtensions);
        if (criticals.Any(f => f.Reason == RecoveryReason.ContaminatedOrQuarantinedMemory))
            AddProfile(profiles, SafeModeProfile.DisableMemoryWrites);
        if (criticals.Any(f => f.Reason == RecoveryReason.RepeatedCrashMarker))
            AddProfile(profiles, SafeModeProfile.MinimalUiOnly);

        var requiredStoreDown = stores.Any(s => s is { Required: true, Readable: false });

        var decision = new RecoveryStartupDecision
        {
            State = state,
            ActiveProfiles = profiles,
            AllowModelLoad = state is RecoveryState.Normal or RecoveryState.Degraded or RecoveryState.NeedsAttention
                && !profiles.Contains(SafeModeProfile.NoModelOfflineOnly) && !profiles.Contains(SafeModeProfile.MinimalUiOnly)
                && !profiles.Contains(SafeModeProfile.DiagnosticsOnly),
            AllowLocalApi = state is RecoveryState.Normal or RecoveryState.Degraded or RecoveryState.NeedsAttention or RecoveryState.OfflineOnly
                && !profiles.Contains(SafeModeProfile.DisableLocalApi) && !profiles.Contains(SafeModeProfile.MinimalUiOnly)
                && !profiles.Contains(SafeModeProfile.DiagnosticsOnly),
            AllowConnectors = state is RecoveryState.Normal or RecoveryState.Degraded or RecoveryState.OfflineOnly
                && !profiles.Contains(SafeModeProfile.DisableWebBrowserConnectors)
                && !profiles.Contains(SafeModeProfile.DisablePluginsGeneratedExtensions),
            AllowAutomations = state is RecoveryState.Normal or RecoveryState.Degraded or RecoveryState.OfflineOnly
                && !profiles.Contains(SafeModeProfile.DisableAutomationsBackgroundMutations),
            AllowAgenticTools = state is RecoveryState.Normal or RecoveryState.Degraded or RecoveryState.OfflineOnly
                && !profiles.Contains(SafeModeProfile.DisableAgenticTools) && !profiles.Contains(SafeModeProfile.DiagnosticsOnly),
            AllowMemoryWrites = !profiles.Contains(SafeModeProfile.DisableMemoryWrites)
                && !profiles.Contains(SafeModeProfile.ReadOnlyMemory) && !requiredStoreDown,
            AllowCloud = state is RecoveryState.Normal or RecoveryState.Degraded,
            PlainLanguageNotice = state switch
            {
                RecoveryState.SafeMode => "Tialla started in Safe Mode. Your settings and memories are still accessible, and repair options are ready below.",
                RecoveryState.OfflineOnly => "The AI model could not load, but your settings and memories are still accessible.",
                RecoveryState.Degraded or RecoveryState.NeedsAttention => "Tialla started with warnings — see Recovery for details.",
                _ => "",
            },
        };

        if (requiredStoreDown && state != RecoveryState.SafeMode) state = RecoveryState.SafeMode;
        return new RecoverySnapshot(state, decision with { State = state }, findings, stores, crashCount, DateTimeOffset.UtcNow);
    }

    private static void AddProfile(List<SafeModeProfile> profiles, SafeModeProfile profile)
    {
        if (!profiles.Contains(profile)) profiles.Add(profile);
    }


    public void RegisterAction(RecoveryAction action)
    {
        ArgumentNullException.ThrowIfNull(action);
        lock (_gate)
        {
            if (_actions.Any(a => a.Id == action.Id)) return;
            _actions.Add(action);
        }
    }

    public RecoveryPlan BuildPlan()
    {
        var snapshot = Snapshot;
        var findings = snapshot?.Findings ?? Array.Empty<RecoveryFinding>();
        List<RecoveryAction> proposed;
        lock (_gate)
        {
            var reasons = findings.Select(f => f.Reason).ToHashSet();
            proposed = _actions
                .Where(a => a.Addresses.Count == 0 || a.Addresses.Any(reasons.Contains))
                .ToList();
        }
        foreach (var action in proposed) Publish(new RecoveryActionProposed(action.Id, action.Risk));
        return new RecoveryPlan(State, findings, proposed);
    }

    public async Task<RecoveryActionResult> ExecuteActionAsync(string actionId, bool confirmed = false, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        RecoveryAction? action;
        lock (_gate) action = _actions.FirstOrDefault(a => a.Id == actionId);
        if (action is null)
            return Record(new RecoveryActionResult(actionId, RecoveryActionOutcome.Unavailable, "unknown action", 0));
        if (action.ExecuteAsync is null)
            return Record(new RecoveryActionResult(actionId, RecoveryActionOutcome.Unavailable, "backing system unavailable", 0));

        if (action.Risk is RecoveryActionRisk.Destructive or RecoveryActionRisk.PrivacySensitive
            or RecoveryActionRisk.ExternalProcess && !confirmed)
            return Record(new RecoveryActionResult(actionId, RecoveryActionOutcome.RequiresConfirmation,
                "explicit confirmation required for " + action.Risk, sw.Elapsed.TotalMilliseconds));

        var checkpointId = "";
        if (action.Risk == RecoveryActionRisk.Reversible)
        {
            if (_checkpoints is null || action.RollbackAsync is null)
                return Record(new RecoveryActionResult(actionId, RecoveryActionOutcome.RequiresCheckpoint,
                    "reversible repair requires checkpoint support", sw.Elapsed.TotalMilliseconds));
            var rollback = action.RollbackAsync;
            var checkpoint = _checkpoints.Create(new CheckpointRequest
            {
                Scope = CheckpointScope.Other,
                Kind = CheckpointKind.Other,
                Target = CheckpointTarget.For("recovery", action.Kind.ToString(), action.Id),
                Source = "ProductRecovery",
                Description = "Repair action: " + action.Title,
                Rollback = async tk => { await rollback(tk).ConfigureAwait(false); return RollbackResult.Ok("repair reverted"); },
            });
            if (checkpoint is null)
                return Record(new RecoveryActionResult(actionId, RecoveryActionOutcome.RequiresCheckpoint,
                    "checkpoint creation failed — mutation refused", sw.Elapsed.TotalMilliseconds));
            checkpointId = checkpoint.Id.ToString();
        }

        Publish(new RecoveryActionStarted(actionId));
        var previous = State;
        SetStateSafe(RecoveryState.RepairInProgress);
        try
        {
            var note = await action.ExecuteAsync(ct).ConfigureAwait(false);
            sw.Stop();
            SetStateSafe(action.RequiresRestart ? RecoveryState.RestartRequired : RecoveryState.RepairCompleted);
            Publish(new RecoveryActionCompleted(actionId, sw.Elapsed.TotalMilliseconds));
            ExportRunArtifact(action, "completed", note);
            return Record(new RecoveryActionResult(actionId,
                action.RequiresRestart ? RecoveryActionOutcome.RequiresRestart : RecoveryActionOutcome.Completed,
                Clip(note, 200), sw.Elapsed.TotalMilliseconds) { CheckpointId = checkpointId });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { SetStateSafe(previous); throw; }
        catch (Exception ex)
        {
            sw.Stop();
            SetStateSafe(RecoveryState.RepairFailed);
            Publish(new RecoveryActionFailed(actionId, ex.GetType().Name));
            ExportRunArtifact(action, "failed", ex.GetType().Name);
            return Record(new RecoveryActionResult(actionId, RecoveryActionOutcome.Failed,
                ex.GetType().Name, sw.Elapsed.TotalMilliseconds) { CheckpointId = checkpointId });
        }
    }

    private RecoveryActionResult Record(RecoveryActionResult result)
    {
        lock (_gate)
        {
            _runs.Add(new RecoveryRun(result.ActionId, result, DateTimeOffset.UtcNow));
            while (_runs.Count > _policy.MaxRecentRuns) _runs.RemoveAt(0);
        }
        RaiseChanged();
        return result;
    }

    private void ExportRunArtifact(RecoveryAction action, string outcome, string note)
    {
        try
        {
            _artifacts?.CreateText(ArtifactKind.Report, $"Repair: {action.Title} ({outcome})",
                $"action: {action.Id}\nkind: {action.Kind}\nrisk: {action.Risk}\noutcome: {outcome}\nnote: {Clip(SecretRedactor.Redact(note), 400)}",
                new ArtifactSource(ArtifactSourceType.Diagnostic), description: "product recovery repair",
                tags: new[] { "recovery", "repair" });
        }
        catch { }
    }


    public void ActivateSafeMode(SafeModeProfile profile, RecoveryReason reason)
    {
        lock (_gate)
        {
            _activeProfiles.Add(profile);
            SetState(RecoveryState.SafeMode);
        }
        Publish(new SafeModeActivated(profile, reason));
        RaiseChanged();
    }

    public bool ExitSafeMode()
    {
        lock (_gate)
        {
            if (_snapshot?.Stores.Any(s => s is { Required: true, Readable: false }) == true) return false;
            _activeProfiles.Clear();
            SetState(RecoveryState.Normal);
        }
        Publish(new SafeModeExited());
        RaiseChanged();
        return true;
    }

    public bool IsProfileActive(SafeModeProfile profile)
    {
        lock (_gate) return _activeProfiles.Contains(profile)
            || (_snapshot?.Decision.ActiveProfiles.Contains(profile) ?? false);
    }


    public async Task<DiagnosticBundleResult> CreateDiagnosticBundleAsync(DiagnosticBundleRequest? request = null, CancellationToken ct = default)
    {
        try
        {
            request ??= new DiagnosticBundleRequest();
            var root = request.TargetDirectory ?? _bundleRoot;
            if (string.IsNullOrWhiteSpace(root))
                return new DiagnosticBundleResult(false, "", 0, 0, "", "no bundle directory configured");
            var bundleDir = Path.Combine(Path.GetFullPath(root), "diagnostic-" + DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss"));
            Directory.CreateDirectory(bundleDir);

            var redactions = 0;
            var sectionNames = new List<string>();
            var hashes = new StringBuilder();
            foreach (var section in _bundleSections)
            {
                ct.ThrowIfCancellationRequested();
                string content;
                try { content = section.Content() ?? ""; }
                catch (Exception ex) { content = "(section unavailable: " + ex.GetType().Name + ")"; }
                content = Clip(content, _policy.MaxBundleSectionChars);
                var redacted = SecretRedactor.Redact(content);
                if (!ReferenceEquals(redacted, content) && redacted != content) redactions++;
                if (!request.IncludePathDetails)
                    redacted = redacted.Replace(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "~");
                var fileName = Safe(section.Name) + ".md";
                await File.WriteAllTextAsync(Path.Combine(bundleDir, fileName), redacted, ct).ConfigureAwait(false);
                sectionNames.Add(fileName);
                hashes.AppendLine(fileName + ":" + Sha256(redacted));
            }

            var checksum = Sha256(hashes.ToString());
            var manifest = new
            {
                createdUtc = DateTimeOffset.UtcNow,
                appVersion = typeof(ProductRecoveryService).Assembly.GetName().Version?.ToString() ?? "",
                schemaVersion = 1,
                sections = sectionNames,
                checksum,
                privacyNote = "This bundle is redacted by construction: it contains NO prompts, chat transcripts, "
                    + "memory content, tool outputs, web page bodies, API keys, tokens, connector environment "
                    + "variables, model files, or databases. Full file paths are shortened unless explicitly allowed.",
            };
            await File.WriteAllTextAsync(Path.Combine(bundleDir, "manifest.json"),
                JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }), ct).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(bundleDir, "redaction-report.txt"),
                $"sections: {sectionNames.Count}\nsections with redactions applied: {redactions}\npath details included: {request.IncludePathDetails}\n",
                ct).ConfigureAwait(false);

            Publish(new DiagnosticBundleCreated(sectionNames.Count, redactions));
            return new DiagnosticBundleResult(true, bundleDir, sectionNames.Count, redactions, checksum, "bundle created");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return new DiagnosticBundleResult(false, "", 0, 0, "", "bundle failed: " + ex.GetType().Name);
        }
    }

    public static string? TryBackupFile(string sourceFile, string managedBackupRoot)
    {
        try
        {
            if (!File.Exists(sourceFile)) return null;
            var root = Path.GetFullPath(managedBackupRoot);
            Directory.CreateDirectory(root);
            var target = Path.Combine(root, Path.GetFileName(sourceFile) + "." + DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss") + ".bak");
            if (!Path.GetFullPath(target).StartsWith(root, StringComparison.OrdinalIgnoreCase)) return null;
            File.Copy(sourceFile, target, overwrite: false);
            File.WriteAllText(target + ".sha256", Sha256(File.ReadAllBytes(target)));
            return target;
        }
        catch { return null; }
    }


    private void SetState(RecoveryState next)
    {
        if (_state == next) return;
        var previous = _state;
        _state = next;
        Publish(new RecoveryStateChanged(previous, next));
    }

    private void SetStateSafe(RecoveryState next)
    {
        lock (_gate) SetState(next);
        RaiseChanged();
    }

    private static int SafeGet(Func<int> get)
    {
        try { return get(); } catch { return 0; }
    }

    private static string Sha256(string text) => Sha256(Encoding.UTF8.GetBytes(text));
    private static string Sha256(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static string Safe(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var c in name) sb.Append(char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '-');
        return sb.Length == 0 ? "section" : sb.ToString();
    }

    private static string Clip(string s, int max) => string.IsNullOrEmpty(s) ? "" : s.Length <= max ? s : s[..max];

    private void Publish(DomainEvent evt)
    {
        try { _bus?.Publish(evt with { Source = "Recovery" }); } catch { }
    }

    private void RaiseChanged()
    {
        try { Changed?.Invoke(); } catch { }
    }
}
