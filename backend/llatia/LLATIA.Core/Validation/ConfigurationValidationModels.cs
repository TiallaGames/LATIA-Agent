using System;
using System.Collections.Generic;
using LLATIA.Core.Events;

namespace LLATIA.Core.Validation
{

    public enum ConfigurationValidationSeverity
    {
        Info = 0,
        Warning = 1,
        Error = 2,
        Critical = 3,
    }

    public enum ConfigurationValidationCategory
    {
        AiModel, LocalApi, CloudProvider, ModelRouter, InferenceScheduler, ContextPool,
        Memory, Rag, Agentic, Workspace, BrowserAutomation, Connector, Plugin, Persona,
        Voice, Auth, SyncedSettings, UnityProcess, Ipc, Security, Storage, Ui,
    }

    public enum ConfigurationValidationScope
    {
        Startup, SettingsSave, BeforeRun, BeforeEnable, Import, Export, DeveloperMode,
    }

    public sealed record ConfigurationValidationFixHint(
        string Summary,
        string? SettingsSection = null);

    public sealed record ConfigurationValidationItem(
        string Id,
        ConfigurationValidationCategory Category,
        ConfigurationValidationSeverity Severity,
        string Message)
    {
        public string? SettingKey { get; init; }

        public string? DisplayValue { get; init; }

        public ConfigurationValidationFixHint? FixHint { get; init; }

        public bool CanContinue { get; init; } = true;

        public bool RequiresRestart { get; init; }

        public string Source { get; init; } = "";
    }

    public sealed record ConfigurationValidationRequest(ConfigurationValidationScope Scope)
    {
        public IReadOnlyList<ConfigurationValidationCategory>? Categories { get; init; }

        public IReadOnlyList<string>? ChangedKeys { get; init; }
    }

    public sealed record ConfigurationValidationReport(
        string RunId,
        ConfigurationValidationScope Scope,
        DateTimeOffset StartedUtc,
        TimeSpan Duration,
        IReadOnlyList<ConfigurationValidationItem> Items)
    {
        public int InfoCount => Count(ConfigurationValidationSeverity.Info);
        public int WarningCount => Count(ConfigurationValidationSeverity.Warning);
        public int ErrorCount => Count(ConfigurationValidationSeverity.Error);
        public int CriticalCount => Count(ConfigurationValidationSeverity.Critical);

        public bool HasBlocking
        {
            get { foreach (var i in Items) if (!i.CanContinue) return true; return false; }
        }

        public ConfigurationValidationSeverity WorstSeverity
        {
            get
            {
                var worst = ConfigurationValidationSeverity.Info;
                foreach (var i in Items) if (i.Severity > worst) worst = i.Severity;
                return worst;
            }
        }

        private int Count(ConfigurationValidationSeverity s)
        {
            var n = 0;
            foreach (var i in Items) if (i.Severity == s) n++;
            return n;
        }

        public string PlainSummary()
        {
            if (Items.Count == 0) return "All settings look good.";
            if (CriticalCount > 0) return $"{CriticalCount} critical issue(s) need attention — some features may not work until fixed.";
            if (ErrorCount > 0) return $"{ErrorCount} setting problem(s) found — the app runs, but the affected features won't work.";
            if (WarningCount > 0) return $"{WarningCount} suggestion(s) found — everything runs, a few settings could be improved.";
            return "All settings look good.";
        }
    }

    public interface IConfigurationModuleValidator
    {
        string Name { get; }
        ConfigurationValidationCategory Category { get; }
        void Validate(ConfigurationValidationRequest request, List<ConfigurationValidationItem> items);
    }

    public sealed class DelegateConfigurationValidator : IConfigurationModuleValidator
    {
        private readonly Action<ConfigurationValidationRequest, List<ConfigurationValidationItem>> _run;
        public DelegateConfigurationValidator(string name, ConfigurationValidationCategory category,
            Action<ConfigurationValidationRequest, List<ConfigurationValidationItem>> run)
        { Name = name; Category = category; _run = run; }

        public string Name { get; }
        public ConfigurationValidationCategory Category { get; }
        public void Validate(ConfigurationValidationRequest request, List<ConfigurationValidationItem> items) => _run(request, items);
    }

    public interface IConfigurationValidator
    {
        ConfigurationValidationReport? LatestReport { get; }

        event Action<ConfigurationValidationReport>? ReportChanged;

        ConfigurationValidationReport Validate(ConfigurationValidationRequest request);

        string? ExportReportArtifact();
    }


    public sealed record ConfigurationValidationStarted(ConfigurationValidationScope Scope, int ValidatorCount) : DomainEvent
    {
        public override string EventName => "config.validation.started";
        public override string Summary => $"Configuration validation started ({Scope}; {ValidatorCount} validators)";
    }

    public sealed record ConfigurationValidationCompleted(
        ConfigurationValidationScope Scope, int Infos, int Warnings, int Errors, int Criticals, double DurationMs) : DomainEvent
    {
        public override string EventName => "config.validation.completed";
        public override string Summary =>
            $"Configuration validation completed ({Scope}): {Criticals} critical, {Errors} error(s), {Warnings} warning(s), {Infos} info in {DurationMs:0} ms";
    }

    public sealed record ConfigurationValidationFailed(ConfigurationValidationScope Scope, string ValidatorName) : DomainEvent
    {
        public override string EventName => "config.validation.failed";
        public override string Summary => $"Configuration validator '{ValidatorName}' failed during {Scope} validation (run continued)";
    }

    public sealed record ConfigurationValidationWarningRaised(
        ConfigurationValidationScope Scope, int Warnings, int Errors, int Criticals, string TopCategories) : DomainEvent
    {
        public override string EventName => "config.validation.warning";
        public override string Summary =>
            $"Configuration validation raised {Criticals + Errors + Warnings} finding(s) ({Scope}) — top: {TopCategories}";
    }


    public sealed record SettingsValidationStarted(string Section, ConfigurationValidationScope Scope) : DomainEvent
    {
        public override string EventName => "settings.validation.started";
        public override string Summary => $"Settings validation started ({Section}; {Scope})";
    }

    public sealed record SettingsValidationCompleted(
        string Section, ConfigurationValidationScope Scope, int Findings, ConfigurationValidationSeverity Worst) : DomainEvent
    {
        public override string EventName => "settings.validation.completed";
        public override string Summary => $"Settings validation completed ({Section}; {Scope}): {Findings} finding(s), worst {Worst}";
    }

    public sealed record SettingsValidationErrorShown(string Section, int Errors) : DomainEvent
    {
        public override string EventName => "settings.validation.error-shown";
        public override string Summary => $"Settings section '{Section}' is showing {Errors} validation error(s)";
    }

    public sealed record SettingsSaveBlockedByValidation(string Section, int BlockingCount) : DomainEvent
    {
        public override string EventName => "settings.validation.save-blocked";
        public override string Summary => $"Settings change in '{Section}' was blocked by {BlockingCount} validation finding(s)";
    }
}
