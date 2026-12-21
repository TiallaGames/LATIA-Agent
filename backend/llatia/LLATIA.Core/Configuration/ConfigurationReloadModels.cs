using System;
using System.Collections.Generic;
using LLATIA.Core.Events;

namespace LLATIA.Core.Configuration
{

    public enum ConfigurationReloadRequirement
    {
        Immediate = 0,
        RequiresServiceRestart = 1,
        RequiresAppRestart = 2,
        RequiresModelReload = 3,
        RequiresConnectorRestart = 4,
        RequiresApiRestart = 5,
        RequiresIpcRestart = 6,
        RequiresReindex = 7,
        RequiresPermissionReview = 8,
        NotReloadable = 9,
    }

    public enum ConfigurationReloadScope
    {
        Ui, Permissions, Network, AiModel, Memory, Agentic, Connector, UnityIpc, Storage, Account, Other,
    }

    public enum ConfigurationChangeRisk { Low = 0, Medium = 1, High = 2 }

    public sealed record ConfigurationReloadPolicy
    {
        public TimeSpan ChangeDebounce { get; init; } = TimeSpan.FromSeconds(1);
        public ConfigurationReloadRequirement UnknownKeyDefault { get; init; } = ConfigurationReloadRequirement.RequiresAppRestart;
        public int MaxHistory { get; init; } = 20;
    }

    public sealed record ConfigurationSettingChange(
        string Key,
        ConfigurationReloadScope Scope,
        string OldValueSummary,
        string NewValueSummary,
        ConfigurationReloadRequirement Requirement,
        IReadOnlyList<string> AffectedServices,
        ConfigurationChangeRisk Risk,
        string UserMessage,
        string DeveloperDetails)
    {
        public string? ValidationNote { get; init; }
    }

    public sealed record ConfigurationChangeSet(
        string Id,
        DateTimeOffset DetectedUtc,
        IReadOnlyList<ConfigurationSettingChange> Changes);

    public sealed record ConfigurationChangeImpact(
        ConfigurationChangeSet ChangeSet,
        ConfigurationReloadRequirement WorstRequirement,
        IReadOnlyList<string> AffectedServices,
        bool NeedsPermissionReview,
        bool NeedsAppRestart,
        string PlainSummary);

    public sealed record ConfigurationApplyResult(
        bool Success,
        IReadOnlyList<string> AppliedLiveKeys,
        IReadOnlyList<string> PendingKeys,
        string? Error = null);

    public sealed record ConfigurationRestartRequirement(
        IReadOnlyList<string> PendingKeys,
        ConfigurationReloadRequirement WorstRequirement,
        DateTimeOffset SinceUtc)
    {
        public bool Any => PendingKeys.Count > 0;
    }

    public sealed record ReloadParticipantDescriptor(
        string Name,
        IReadOnlyList<string> Keys,
        bool HandledLive,
        string Note);

    public interface IReloadableOptionsParticipant
    {
        ReloadParticipantDescriptor Descriptor { get; }
        System.Threading.Tasks.Task<ConfigurationApplyResult> ApplyAsync(ConfigurationChangeSet changes, System.Threading.CancellationToken ct);
    }

    public interface IConfigurationReloadService
    {
        void Start();

        ConfigurationReloadRequirement Classify(string key);

        IReadOnlyList<ConfigurationChangeImpact> RecentChanges { get; }

        ConfigurationRestartRequirement PendingRestart { get; }

        IReadOnlyList<ReloadParticipantDescriptor> Participants { get; }

        event Action? Changed;
    }


    public sealed record ConfigurationChangeDetected(int ChangedKeys, ConfigurationReloadRequirement WorstRequirement) : DomainEvent
    {
        public override string EventName => "config.change.detected";
        public override string Summary => $"Configuration change detected: {ChangedKeys} key(s), worst impact {WorstRequirement}";
    }

    public sealed record ConfigurationReloadStarted(int Keys) : DomainEvent
    {
        public override string EventName => "config.reload.started";
        public override string Summary => $"Configuration reload pass started ({Keys} key(s))";
    }

    public sealed record ConfigurationReloadCompleted(int AppliedLive, int Pending) : DomainEvent
    {
        public override string EventName => "config.reload.completed";
        public override string Summary => $"Configuration reload pass completed: {AppliedLive} applied live, {Pending} pending";
    }

    public sealed record ConfigurationReloadFailed(string Stage) : DomainEvent
    {
        public override string EventName => "config.reload.failed";
        public override string Summary => $"Configuration reload pass failed at {Stage} (changes remain saved)";
    }

    public sealed record ConfigurationRestartRequired(string Key, ConfigurationReloadRequirement Requirement) : DomainEvent
    {
        public override string EventName => "config.restart.required";
        public override string Summary => $"Setting '{Key}' needs {Requirement} to take full effect";
    }

    public sealed record ConfigurationPermissionReviewRequired(string Key) : DomainEvent
    {
        public override string EventName => "config.permission.review";
        public override string Summary => $"Setting '{Key}' expands a security surface — review recommended (runtime gates still apply)";
    }


    public sealed record AgentConfigChangeDetected(int ChangedKeys, ConfigurationReloadRequirement Worst) : DomainEvent
    {
        public override string EventName => "agent-config.change-detected";
        public override string Summary => $"Agent configuration changed ({ChangedKeys} key(s); worst: {Worst})";
    }

    public sealed record AgentConfigReloadStarted(int ChangedKeys) : DomainEvent
    {
        public override string EventName => "agent-config.reload-started";
        public override string Summary => $"Agent configuration reload pass started ({ChangedKeys} key(s))";
    }

    public sealed record AgentConfigReloadCompleted(int AppliedLive, int PendingRestart) : DomainEvent
    {
        public override string EventName => "agent-config.reload-completed";
        public override string Summary => $"Agent configuration reload: {AppliedLive} applied live, {PendingRestart} pending restart/rebuild";
    }

    public sealed record AgentConfigReloadFailed(string Stage) : DomainEvent
    {
        public override string EventName => "agent-config.reload-failed";
        public override string Summary => $"Agent configuration reload failed at {Stage} (settings remain saved; module may be degraded)";
    }

    public sealed record AgentConfigPermissionReviewRequired(string Key) : DomainEvent
    {
        public override string EventName => "agent-config.permission-review";
        public override string Summary => $"Agent setting '{Key}' expands a security surface — review recommended";
    }

    public sealed record AgentConfigRestartRequired(string Key, ConfigurationReloadRequirement Requirement) : DomainEvent
    {
        public override string EventName => "agent-config.restart-required";
        public override string Summary => $"Agent setting '{Key}' needs {Requirement} to apply";
    }

    public sealed record AgentCatalogRefreshed(string Catalog, string TriggerKey) : DomainEvent
    {
        public override string EventName => "agent-config.catalog-refreshed";
        public override string Summary => $"Agent {Catalog} catalog refreshed (trigger: {TriggerKey})";
    }
}
