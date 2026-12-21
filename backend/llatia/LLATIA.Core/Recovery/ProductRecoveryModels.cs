
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Events;

namespace LLATIA.Core.Recovery;


public enum RecoveryState
{
    Normal = 0,
    Degraded = 1,
    NeedsAttention = 2,
    SafeMode = 3,
    RepairInProgress = 4,
    RepairCompleted = 5,
    RepairFailed = 6,
    RestartRequired = 7,
    OfflineOnly = 8
}

public enum RecoveryReason
{
    ModelLoadFailure = 0,
    InvalidModelPath = 1,
    NativeBackendUnavailable = 2,
    SettingsValidationCritical = 3,
    LocalApiUnsafeExposure = 4,
    CorruptedOrLockedStore = 5,
    FailedMemoryMigration = 6,
    ContaminatedOrQuarantinedMemory = 7,
    IncompletePreviousShutdown = 8,
    LeakedChildProcess = 9,
    ExtensionValidationFailure = 10,
    RevokedOrQuarantinedPackage = 11,
    PermissionPolicyConflict = 12,
    MissingRuntimeWiring = 13,
    FailedBackgroundJobLoop = 14,
    ArtifactStoreFailure = 15,
    SyncOrAuthFailure = 16,
    StoragePressure = 17,
    RepeatedCrashMarker = 18,
    UnknownCriticalException = 19
}

public enum RecoverySeverity { Info = 0, Warning = 1, Critical = 2 }

public enum RecoveryActionRisk
{
    ReadOnly = 0,
    Reversible = 1,
    Destructive = 2,
    PrivacySensitive = 3,
    ExternalProcess = 4
}

public enum RecoveryActionKind
{
    ResetUnsafeExposure = 0, RegenerateApiKey = 1, DisableAllExtensions = 2, DisableOneExtension = 3,
    DisableAutomations = 4, DisableWebBrowserTools = 5, DisableAgenticTools = 6, SwitchOfflineOnly = 7,
    ClearRuntimeCaches = 8, RebuildVectorIndex = 9, RerunMemorySynthesis = 10, RunContaminationScan = 11,
    QuarantineSuspiciousMemories = 12, MarkTasksInterrupted = 13, RebuildPromptCache = 14,
    RestoreSettingsCheckpoint = 15, ResetSettingsSafeDefaults = 16, ValidateStore = 17,
    ExportDiagnosticBundle = 18, OpenBackupFolder = 19, RetryModelLoad = 20, ModelCpuOfflineFallback = 21,
    RecreateDerivedStore = 22, MarkCacheForRebuild = 23, Custom = 24
}

public enum RecoveryActionOutcome { Completed = 0, Failed = 1, RequiresConfirmation = 2, RequiresCheckpoint = 3, Unavailable = 4, RequiresRestart = 5 }

public sealed record RecoveryAction
{
    public required string Id { get; init; }
    public required RecoveryActionKind Kind { get; init; }
    public required string Title { get; init; }
    public string PlainDescription { get; init; } = "";
    public RecoveryActionRisk Risk { get; init; } = RecoveryActionRisk.ReadOnly;
    public IReadOnlyList<RecoveryReason> Addresses { get; init; } = Array.Empty<RecoveryReason>();
    public bool RequiresRestart { get; init; }
    public Func<CancellationToken, Task<string>>? ExecuteAsync { get; init; }
    public Func<CancellationToken, Task>? RollbackAsync { get; init; }
}

public sealed record RecoveryActionResult(
    string ActionId, RecoveryActionOutcome Outcome, string RedactedNote, double ElapsedMs)
{
    public string CheckpointId { get; init; } = "";
}

public sealed record RecoveryFinding(RecoveryReason Reason, RecoverySeverity Severity, string Subject, string RedactedDetail)
{
    public DateTimeOffset DetectedUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record RecoveryPlan(
    RecoveryState State,
    IReadOnlyList<RecoveryFinding> Findings,
    IReadOnlyList<RecoveryAction> ProposedActions)
{
    public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record RecoveryRun(string ActionId, RecoveryActionResult Result, DateTimeOffset StartedUtc);


public enum SafeModeProfile
{
    MinimalUiOnly = 0,
    NoModelOfflineOnly = 1,
    DisableLocalApi = 2,
    DisableAgenticTools = 3,
    DisableWebBrowserConnectors = 4,
    DisablePluginsGeneratedExtensions = 5,
    DisableAutomationsBackgroundMutations = 6,
    DisableMemoryWrites = 7,
    ReadOnlyMemory = 8,
    ResetRuntimeCaches = 9,
    DiagnosticsOnly = 10
}

public sealed record RecoveryStartupDecision
{
    public RecoveryState State { get; init; } = RecoveryState.Normal;
    public IReadOnlyList<SafeModeProfile> ActiveProfiles { get; init; } = Array.Empty<SafeModeProfile>();
    public bool AllowModelLoad { get; init; } = true;
    public bool AllowLocalApi { get; init; } = true;
    public bool AllowConnectors { get; init; } = true;
    public bool AllowAutomations { get; init; } = true;
    public bool AllowAgenticTools { get; init; } = true;
    public bool AllowMemoryWrites { get; init; } = true;
    public bool AllowCloud { get; init; } = true;
    public string PlainLanguageNotice { get; init; } = "";
}

public sealed record RecoverySnapshot(
    RecoveryState State,
    RecoveryStartupDecision Decision,
    IReadOnlyList<RecoveryFinding> Findings,
    IReadOnlyList<StoreIntegrityRow> Stores,
    int CrashCount,
    DateTimeOffset CheckedUtc);


public sealed record RecoveryCheck(string Id, RecoveryReason Reason, Func<RecoveryCheckResult> Probe);

public sealed record RecoveryCheckResult(bool Ok, RecoverySeverity Severity, string RedactedDetail)
{
    public static RecoveryCheckResult Pass() => new(true, RecoverySeverity.Info, "");
    public static RecoveryCheckResult Fail(RecoverySeverity severity, string redactedDetail)
        => new(false, severity, redactedDetail);
}

public sealed record StoreIntegrityRow(string StoreId, bool Required, bool Readable, string RedactedDetail)
{
    public bool DerivedRebuildable { get; init; }
    public bool MarkedForRebuild { get; init; }
}


public sealed record DiagnosticBundleRequest
{
    public bool IncludePathDetails { get; init; }
    public string? TargetDirectory { get; init; }
}

public sealed record DiagnosticBundleResult(
    bool Success,
    string BundlePath,
    int SectionCount,
    int RedactionCount,
    string Checksum,
    string RedactedNote);

public sealed record DiagnosticSection(string Name, Func<string> Content);


public interface IProductRecoveryService
{
    RecoveryState State { get; }
    RecoverySnapshot? Snapshot { get; }
    IReadOnlyList<RecoveryRun> RecentRuns { get; }
    event Action? Changed;

    Task<RecoverySnapshot> RunStartupChecksAsync(CancellationToken ct = default);

    RecoveryPlan BuildPlan();

    Task<RecoveryActionResult> ExecuteActionAsync(string actionId, bool confirmed = false, CancellationToken ct = default);

    void ActivateSafeMode(SafeModeProfile profile, RecoveryReason reason);
    bool ExitSafeMode();

    bool IsProfileActive(SafeModeProfile profile);

    Task<DiagnosticBundleResult> CreateDiagnosticBundleAsync(DiagnosticBundleRequest? request = null, CancellationToken ct = default);

    void BeginStartup();
    void MarkStartupReady();
}


public sealed record RecoveryStateChanged(RecoveryState Previous, RecoveryState Current) : DomainEvent
{
    public override string EventName => "recovery.state.changed";
    public override string Summary => $"Recovery state: {Previous} → {Current}";
}

public sealed record SafeModeActivated(SafeModeProfile Profile, RecoveryReason Reason) : DomainEvent
{
    public override string EventName => "recovery.safemode.activated";
    public override string Summary => $"Safe Mode activated ({Profile}; reason: {Reason})";
}

public sealed record SafeModeExited() : DomainEvent
{
    public override string EventName => "recovery.safemode.exited";
    public override string Summary => "Safe Mode exited";
}

public sealed record StartupRecoveryCheckStarted(int Checks) : DomainEvent
{
    public override string EventName => "recovery.startup.check_started";
    public override string Summary => $"Startup recovery checks started ({Checks} checks)";
}

public sealed record StartupRecoveryCheckCompleted(RecoveryState State, int Findings, double ElapsedMs) : DomainEvent
{
    public override string EventName => "recovery.startup.check_completed";
    public override string Summary => $"Startup recovery checks completed: {State} ({Findings} finding(s); {ElapsedMs:0} ms)";
}

public sealed record RecoveryFindingDetected(RecoveryReason Reason, RecoverySeverity RecoverySeverity) : DomainEvent
{
    public override string EventName => "recovery.finding.detected";
    public override string Summary => $"Recovery finding: {Reason} ({RecoverySeverity})";
}

public sealed record RecoveryActionProposed(string ActionId, RecoveryActionRisk Risk) : DomainEvent
{
    public override string EventName => "recovery.action.proposed";
    public override string Summary => $"Recovery action proposed: {ActionId} ({Risk})";
}

public sealed record RecoveryActionStarted(string ActionId) : DomainEvent
{
    public override string EventName => "recovery.action.started";
    public override string Summary => $"Recovery action started: {ActionId}";
}

public sealed record RecoveryActionCompleted(string ActionId, double ElapsedMs) : DomainEvent
{
    public override string EventName => "recovery.action.completed";
    public override string Summary => $"Recovery action completed: {ActionId} ({ElapsedMs:0} ms)";
}

public sealed record RecoveryActionFailed(string ActionId, string Kind) : DomainEvent
{
    public override string EventName => "recovery.action.failed";
    public override string Summary => $"Recovery action failed: {ActionId} ({Kind})";
}

public sealed record DiagnosticBundleCreated(int Sections, int Redactions) : DomainEvent
{
    public override string EventName => "recovery.bundle.created";
    public override string Summary => $"Diagnostic bundle created ({Sections} sections; {Redactions} redaction(s))";
}

public sealed record CrashLoopDetected(int FailedStartups) : DomainEvent
{
    public override string EventName => "recovery.crashloop.detected";
    public override string Summary => $"Crash loop detected ({FailedStartups} failed startup(s))";
}

public sealed record StoreIntegrityCheckCompleted(int Stores, int Unreadable) : DomainEvent
{
    public override string EventName => "recovery.store.integrity_completed";
    public override string Summary => $"Store integrity check completed ({Unreadable}/{Stores} unreadable)";
}

public sealed record ModelRecoverySuggested(string SuggestionCode) : DomainEvent
{
    public override string EventName => "recovery.model.suggested";
    public override string Summary => $"Model recovery suggested ({SuggestionCode})";
}

public sealed record ExtensionRecoverySuggested(string SuggestionCode) : DomainEvent
{
    public override string EventName => "recovery.extension.suggested";
    public override string Summary => $"Extension recovery suggested ({SuggestionCode})";
}

public sealed record MemoryRecoverySuggested(string SuggestionCode) : DomainEvent
{
    public override string EventName => "recovery.memory.suggested";
    public override string Summary => $"Memory recovery suggested ({SuggestionCode})";
}
