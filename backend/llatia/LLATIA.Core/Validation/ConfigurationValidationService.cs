using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using LLATIA.Core.Artifacts;
using LLATIA.Core.Events;

namespace LLATIA.Core.Validation
{
    public sealed class ConfigurationValidationService : IConfigurationValidator
    {
        private readonly IReadOnlyList<IConfigurationModuleValidator> _validators;
        private readonly IDomainEventBus? _bus;
        private readonly IArtifactStore? _artifacts;
        private readonly object _gate = new();

        public ConfigurationValidationService(
            IReadOnlyList<IConfigurationModuleValidator> validators,
            IDomainEventBus? bus = null,
            IArtifactStore? artifacts = null)
        {
            _validators = validators ?? Array.Empty<IConfigurationModuleValidator>();
            _bus = bus;
            _artifacts = artifacts;
        }

        public ConfigurationValidationReport? LatestReport { get; private set; }

        public event Action<ConfigurationValidationReport>? ReportChanged;

        public ConfigurationValidationReport Validate(ConfigurationValidationRequest request)
        {
            request ??= new ConfigurationValidationRequest(ConfigurationValidationScope.Startup);
            var started = DateTimeOffset.UtcNow;
            var sw = Stopwatch.StartNew();
            var items = new List<ConfigurationValidationItem>();

            var selected = new List<IConfigurationModuleValidator>();
            foreach (var v in _validators)
            {
                if (request.Categories is { Count: > 0 } cats && !cats.Contains(v.Category)) continue;
                selected.Add(v);
            }

            try { _bus?.Publish(new ConfigurationValidationStarted(request.Scope, selected.Count) { Source = "ConfigValidation" }); }
            catch {                              }

            foreach (var validator in selected)
            {
                try
                {
                    validator.Validate(request, items);
                }
                catch (Exception ex)
                {
                    items.Add(new ConfigurationValidationItem(
                        $"validator.{validator.Name}.failed", validator.Category,
                        ConfigurationValidationSeverity.Error,
                        $"The '{validator.Name}' check could not run ({ex.GetType().Name}). Other checks continued.")
                    { Source = validator.Name });
                    try { _bus?.Publish(new ConfigurationValidationFailed(request.Scope, validator.Name) { Source = "ConfigValidation", Severity = DomainEventSeverity.Warning }); }
                    catch { }
                }
            }

            sw.Stop();
            var report = new ConfigurationValidationReport(
                Guid.NewGuid().ToString("N")[..12], request.Scope, started, sw.Elapsed, items);

            lock (_gate) LatestReport = report;

            try
            {
                _bus?.Publish(new ConfigurationValidationCompleted(
                    request.Scope, report.InfoCount, report.WarningCount, report.ErrorCount, report.CriticalCount,
                    sw.Elapsed.TotalMilliseconds)
                { Source = "ConfigValidation" });

                if (report.WarningCount + report.ErrorCount + report.CriticalCount > 0)
                {
                    var top = string.Join(", ", items
                        .Where(i => i.Severity >= ConfigurationValidationSeverity.Warning)
                        .GroupBy(i => i.Category)
                        .OrderByDescending(g => g.Count())
                        .Take(3)
                        .Select(g => g.Key.ToString()));
                    _bus?.Publish(new ConfigurationValidationWarningRaised(
                        request.Scope, report.WarningCount, report.ErrorCount, report.CriticalCount, top)
                    { Source = "ConfigValidation", Severity = DomainEventSeverity.Warning });
                }
            }
            catch {                              }

            try { ReportChanged?.Invoke(report); } catch {                                                }
            return report;
        }

        public string? ExportReportArtifact()
        {
            try
            {
                if (_artifacts is null) return null;
                var report = LatestReport ?? Validate(new ConfigurationValidationRequest(ConfigurationValidationScope.DeveloperMode));

                var sb = new StringBuilder();
                sb.AppendLine("# Configuration Validation Report");
                sb.AppendLine();
                sb.AppendLine($"- Run: `{report.RunId}` · Scope: {report.Scope} · {report.StartedUtc:u} · {report.Duration.TotalMilliseconds:0} ms");
                sb.AppendLine($"- Findings: {report.CriticalCount} critical · {report.ErrorCount} error · {report.WarningCount} warning · {report.InfoCount} info");
                sb.AppendLine();
                foreach (var group in report.Items.GroupBy(i => i.Category).OrderBy(g => g.Key.ToString()))
                {
                    sb.AppendLine($"## {group.Key}");
                    foreach (var i in group)
                    {
                        sb.Append($"- **{i.Severity}** `{i.Id}` — {i.Message}");
                        if (!string.IsNullOrEmpty(i.SettingKey)) sb.Append($" (setting: `{i.SettingKey}`)");
                        if (!string.IsNullOrEmpty(i.DisplayValue)) sb.Append($" [value: {i.DisplayValue}]");
                        if (i.RequiresRestart) sb.Append(" _(restart required)_");
                        if (!i.CanContinue) sb.Append(" _(blocking)_");
                        sb.AppendLine();
                        if (i.FixHint is not null) sb.AppendLine($"  - Fix: {i.FixHint.Summary}");
                    }
                    sb.AppendLine();
                }

                var text = Agents.SecretRedactor.Redact(sb.ToString()) ?? sb.ToString();
                var artifact = _artifacts.CreateText(
                    ArtifactKind.Report, "Configuration validation report", text,
                    new ArtifactSource(ArtifactSourceType.Diagnostic, "config-validation"),
                    description: "Redacted configuration validation report");
                return artifact?.Id;
            }
            catch { return null; }
        }
    }
}
