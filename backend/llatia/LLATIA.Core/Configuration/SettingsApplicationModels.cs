
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Events;

namespace LLATIA.Core.Configuration;


public enum SettingApplyBehavior
{
    HotReload = 0,
    RuntimeRebuild = 1,
    RestartRequired = 2,
}

public enum SettingAvailability { Configurable = 0, FixedManaged = 1 }

public enum SettingValueType
{
    Boolean = 0,
    Text = 1,
    Integer = 2,
    Number = 3,
    Choice = 4,
    StringList = 5,
    Json = 6,
    Path = 7,
    Secret = 8,
}

public enum SettingValueSource
{
    Default = 0,
    User = 1,
    Environment = 2,
    Managed = 3,
}

public enum SettingVisibility
{
    Standard = 0,
    Advanced = 1,
    Developer = 2,
    Managed = 3,
}

public enum SettingStorageScope
{
    AgentConfiguration = 0,
    DesktopApplication = 1,
}

public sealed record SettingDependency(string Key, string ExpectedValue);

public sealed record SettingMigration(string Alias, string RemoveInVersion, bool Deprecated = true);

public sealed record SettingValidationResult(bool Ok, string Message)
{
    public static SettingValidationResult Pass() => new(true, "");
    public static SettingValidationResult Fail(string message) => new(false, message);
}

public sealed record SettingDescriptor
{
    public required string Key { get; init; }
    public required string DisplayName { get; init; }
    public required string Category { get; init; }
    public required SettingApplyBehavior Behavior { get; init; }
    public ConfigurationReloadRequirement Requirement { get; init; } = ConfigurationReloadRequirement.Immediate;
    public IReadOnlyList<string> AffectedServices { get; init; } = Array.Empty<string>();
    public SettingAvailability Availability { get; init; } = SettingAvailability.Configurable;
    public bool SecurityReview { get; init; }
    public bool HasImmediateRebuild { get; init; }
    public string WarningText { get; init; } = "";
    public string PlainLanguage { get; init; } = "";
    public bool IsSecret { get; init; }
    public bool IsWriteOnly { get; init; }
    public string SectionId { get; init; } = "";
    public string Route { get; init; } = "";
    public string Group { get; init; } = "";
    public SettingValueType ValueType { get; init; } = SettingValueType.Text;
    public object? DefaultValue { get; init; }
    public IReadOnlyList<string> Options { get; init; } = Array.Empty<string>();
    public double? Minimum { get; init; }
    public double? Maximum { get; init; }
    public IReadOnlyList<SettingDependency> Dependencies { get; init; } = Array.Empty<SettingDependency>();
    public SettingVisibility Visibility { get; init; } = SettingVisibility.Standard;
    public SettingStorageScope StorageScope { get; init; } = SettingStorageScope.DesktopApplication;
    public IReadOnlyList<SettingMigration> Migrations { get; init; } = Array.Empty<SettingMigration>();
    public IReadOnlyList<string> SearchKeywords { get; init; } = Array.Empty<string>();
    public string ExtensionSlot { get; init; } = "";
    public string EnvironmentVariable { get; init; } = "";
    public Func<string>? CurrentValueSummary { get; init; }
    public Func<SettingValidationResult>? Validate { get; init; }
    public Func<object?, SettingValidationResult>? ValidateCandidate { get; init; }
}


public sealed record SettingApplyPlan(
    string Key,
    SettingApplyBehavior Behavior,
    IReadOnlyList<string> AffectedServices,
    bool RequiresPersistFirst,
    bool HasImmediateRebuild,
    bool SecurityReview,
    string WarningText,
    string PlainLanguage);

public enum SettingApplyOutcome
{
    AppliedHot = 0,
    Rebuilt = 1,
    RebuiltDeferred = 2,
    RebuildFailedKeptPrevious = 3,
    PendingRestart = 4,
    ValidationFailed = 5,
    Cancelled = 6,
    NotConfigurable = 7,
    UnknownKey = 8,
}

public sealed record SettingApplyResult(
    string Key,
    SettingApplyBehavior Behavior,
    SettingApplyOutcome Outcome,
    string RedactedNote,
    double ElapsedMs,
    DateTimeOffset WhenUtc)
{
    public string AffectedService { get; init; } = "";
    public bool IsError => Outcome is SettingApplyOutcome.RebuildFailedKeptPrevious or SettingApplyOutcome.ValidationFailed;
    public bool RequiresRestart => Outcome == SettingApplyOutcome.PendingRestart;
}

public sealed record PendingRestartSetting(
    string Key,
    string DisplayName,
    SettingApplyBehavior Behavior,
    string SavedValueSummary,
    DateTimeOffset SinceUtc);


public interface IRuntimeRebuildAdapter
{
    string Id { get; }
    IReadOnlyList<string> OwnedKeys { get; }
    IReadOnlyList<string> AffectedServices { get; }
    Task<string> RebuildAsync(CancellationToken ct);
}

public sealed class DelegateRuntimeRebuildAdapter : IRuntimeRebuildAdapter
{
    private readonly Func<CancellationToken, Task<string>> _rebuild;

    public DelegateRuntimeRebuildAdapter(string id, IReadOnlyList<string> ownedKeys,
        IReadOnlyList<string> affectedServices, Func<CancellationToken, Task<string>> rebuild)
    {
        Id = id;
        OwnedKeys = ownedKeys;
        AffectedServices = affectedServices;
        _rebuild = rebuild;
    }

    public string Id { get; }
    public IReadOnlyList<string> OwnedKeys { get; }
    public IReadOnlyList<string> AffectedServices { get; }
    public Task<string> RebuildAsync(CancellationToken ct) => _rebuild(ct);
}


public sealed record SettingValueRow(string Key, string Behavior, string RedactedValueSummary, bool PendingRestart);

public sealed record SettingsApplicationDiagnostics(
    int DescriptorCount,
    int HotReloadCount,
    int RuntimeRebuildCount,
    int RestartRequiredCount,
    IReadOnlyList<SettingValueRow> Values,
    IReadOnlyList<PendingRestartSetting> Pending,
    IReadOnlyList<SettingApplyResult> RecentResults,
    IReadOnlyList<string> RecentErrors,
    bool CanSelfRestart,
    DateTimeOffset GeneratedUtc);


public interface ISettingsApplicationService
{
    IReadOnlyList<SettingDescriptor> Descriptors { get; }
    SettingDescriptor? Describe(string key);

    SettingApplyPlan Plan(string key);

    Task<SettingApplyResult> ApplyAsync(string key, CancellationToken ct = default);

    void NotePending(string key, string savedValueSummary);
    bool ClearPending(string key);

    IReadOnlyList<PendingRestartSetting> Pending { get; }
    IReadOnlyList<SettingApplyResult> RecentResults { get; }

    SettingsApplicationDiagnostics Diagnostics();

    bool CanSelfRestart { get; }
    bool RequestRestart();

    event Action? Changed;
}


public static class SettingApplyBehaviorMap
{
    public static SettingApplyBehavior From(ConfigurationReloadRequirement requirement) => requirement switch
    {
        ConfigurationReloadRequirement.Immediate => SettingApplyBehavior.HotReload,
        ConfigurationReloadRequirement.RequiresPermissionReview => SettingApplyBehavior.HotReload,
        ConfigurationReloadRequirement.RequiresApiRestart => SettingApplyBehavior.RuntimeRebuild,
        ConfigurationReloadRequirement.RequiresConnectorRestart => SettingApplyBehavior.RuntimeRebuild,
        ConfigurationReloadRequirement.RequiresServiceRestart => SettingApplyBehavior.RuntimeRebuild,
        ConfigurationReloadRequirement.RequiresIpcRestart => SettingApplyBehavior.RuntimeRebuild,
        ConfigurationReloadRequirement.RequiresModelReload => SettingApplyBehavior.RuntimeRebuild,
        ConfigurationReloadRequirement.RequiresReindex => SettingApplyBehavior.RuntimeRebuild,
        ConfigurationReloadRequirement.RequiresAppRestart => SettingApplyBehavior.RestartRequired,
        _ => SettingApplyBehavior.RestartRequired,
    };

    public static string PlainLabel(SettingApplyBehavior behavior) => behavior switch
    {
        SettingApplyBehavior.HotReload => "Applied now",
        SettingApplyBehavior.RuntimeRebuild => "Applies after a quick refresh",
        _ => "Will apply after restart",
    };
}


public sealed record SettingApplyPlanned(string Key, SettingApplyBehavior Behavior) : DomainEvent
{
    public override string EventName => "setting.apply.planned";
    public override string Summary => $"Setting '{Key}' apply planned ({Behavior})";
}

public sealed record SettingAppliedHot(string Key) : DomainEvent
{
    public override string EventName => "setting.apply.hot";
    public override string Summary => $"Setting '{Key}' applied live";
}

public sealed record SettingRuntimeRebuildStarted(string Key, string AdapterId) : DomainEvent
{
    public override string EventName => "setting.rebuild.started";
    public override string Summary => $"Runtime rebuild started for '{Key}' (adapter: {AdapterId})";
}

public sealed record SettingRuntimeRebuildCompleted(string Key, string AdapterId, double ElapsedMs) : DomainEvent
{
    public override string EventName => "setting.rebuild.completed";
    public override string Summary => $"Runtime rebuild completed for '{Key}' ({AdapterId}; {ElapsedMs:0} ms)";
}

public sealed record SettingRuntimeRebuildFailed(string Key, string AdapterId, string ErrorKind) : DomainEvent
{
    public override string EventName => "setting.rebuild.failed";
    public override string Summary => $"Runtime rebuild failed for '{Key}' ({AdapterId}; {ErrorKind}); previous instance kept";
}

public sealed record SettingApplyValidationFailed(string Key) : DomainEvent
{
    public override string EventName => "setting.apply.validation_failed";
    public override string Summary => $"Setting '{Key}' rejected by validation (change not applied)";
}

public sealed record SettingApplyCancelled(string Key) : DomainEvent
{
    public override string EventName => "setting.apply.cancelled";
    public override string Summary => $"Setting '{Key}' apply/rebuild cancelled";
}

public sealed record SettingRestartPending(string Key) : DomainEvent
{
    public override string EventName => "setting.restart.pending";
    public override string Summary => $"Setting '{Key}' saved — restart required to take effect";
}

public sealed record SettingRestartPendingCleared(string Key) : DomainEvent
{
    public override string EventName => "setting.restart.cleared";
    public override string Summary => $"Pending restart for '{Key}' cleared";
}

public sealed record AppSelfRestartRequested() : DomainEvent
{
    public override string EventName => "setting.restart.requested";
    public override string Summary => "Safe self-restart requested to apply pending settings";
}
