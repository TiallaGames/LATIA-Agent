using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Services.Agent;
using LLATIA.SettingsSchema;
using LLATIA.Trust;

namespace LLATIA.Services.Configuration;

public enum DesktopDoctorFix
{
    None,
    AddKey,
    SignIn,
    OpenLocalRuntime,
    SelectModel,
    ReviewConflict,
    ReviewDeprecated,
}

public sealed record DesktopConfigurationDoctorRequest(
    string TargetId,
    string ProviderId,
    string Model,
    string ModelDirectory,
    bool LocalRuntimeReady,
    bool EndpointValidated,
    bool VramConfigurationSafe,
    string VramMessage);

public sealed record DesktopConfigurationDoctorItem(
    string Code,
    ConfigurationSetupStatus Status,
    string Title,
    string Detail,
    string FixLabel,
    DesktopDoctorFix Fix,
    bool IsBlocking)
{
    public string StatusText => Status.ToString();
    public bool HasFix => Fix != DesktopDoctorFix.None && FixLabel.Length > 0;
}

public sealed record DesktopConfigurationDoctorReport(
    ConfigurationSetupStatus Status,
    string Summary,
    IReadOnlyList<DesktopConfigurationDoctorItem> Items,
    DateTimeOffset InspectedUtc)
{
    public string StatusText => Status.ToString();
    public bool IsReady => Status == ConfigurationSetupStatus.Ready;
}

public sealed class DesktopConfigurationDoctor
{
    private readonly IAgentSettingsGateway _gateway;

    public DesktopConfigurationDoctor(IAgentSettingsGateway gateway)
    {
        _gateway = gateway ?? throw new ArgumentNullException(nameof(gateway));
    }

    public async Task<DesktopConfigurationDoctorReport> InspectAsync(
        DesktopConfigurationDoctorRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var items = new List<DesktopConfigurationDoctorItem>();

        if (string.Equals(request.TargetId, "local", StringComparison.OrdinalIgnoreCase))
        {
            InspectLocal(request, items);
        }
        else
        {
            await InspectCloudAsync(request, items, cancellationToken).ConfigureAwait(false);
        }

        var raw = await _gateway.InspectConfigurationAsync(cancellationToken).ConfigureAwait(false);
        foreach (var finding in raw.Findings
                     .Where(finding => finding.Severity >= ConfigurationFindingSeverity.Warning)
                     .Take(8))
        {
            var normalized = NormalizeFinding(finding);
            if (items.Any(item => item.Status == normalized.Status
                                  && item.Fix == normalized.Fix)) continue;
            items.Add(normalized);
        }

        var aliasUsage = DesktopSettingsSchema.GetAliasUsageSnapshot()
            .Where(pair => pair.Value > 0)
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Take(8)
            .ToArray();
        if (aliasUsage.Length > 0)
        {
            items.Add(new DesktopConfigurationDoctorItem(
                "desktop.settings.legacy_alias_usage",
                ConfigurationSetupStatus.Deprecated,
                "Legacy Settings alias used",
                string.Join(", ", aliasUsage.Select(pair => $"{pair.Key}={pair.Value}")),
                $"Migrate before v{DesktopSettingsSchema.AliasRemovalVersion}",
                DesktopDoctorFix.ReviewDeprecated,
                false));
        }

        if (items.Count == 0)
        {
            items.Add(new DesktopConfigurationDoctorItem(
                "desktop.ready",
                ConfigurationSetupStatus.Ready,
                "Configuration is ready",
                "The selected route has credentials/runtime, a model, and no blocking configuration conflict.",
                string.Empty,
                DesktopDoctorFix.None,
                false));
        }

        var status = OverallStatus(items);
        var blocking = items.Count(item => item.IsBlocking);
        var summary = status == ConfigurationSetupStatus.Ready
            ? "Ready — the selected route can be used. No configuration was changed by Doctor."
            : $"{status} — {blocking} blocking item(s). Choose a listed fix; Doctor never changes configuration silently.";
        return new DesktopConfigurationDoctorReport(status, summary, items, DateTimeOffset.UtcNow);
    }

    private static void InspectLocal(
        DesktopConfigurationDoctorRequest request,
        ICollection<DesktopConfigurationDoctorItem> items)
    {
        if (string.IsNullOrWhiteSpace(request.ModelDirectory)
            || !Path.IsPathFullyQualified(request.ModelDirectory)
            || !Directory.Exists(request.ModelDirectory))
        {
            items.Add(new DesktopConfigurationDoctorItem(
                "desktop.local.directory",
                ConfigurationSetupStatus.NeedsRuntime,
                "Choose a local model directory",
                "Select an existing directory that contains a licensed GGUF file. LLATIA will not download a model automatically.",
                "Choose directory",
                DesktopDoctorFix.OpenLocalRuntime,
                true));
        }

        if (!request.VramConfigurationSafe)
        {
            items.Add(new DesktopConfigurationDoctorItem(
                "desktop.local.vram",
                ConfigurationSetupStatus.Conflict,
                "Unsafe memory plan",
                string.IsNullOrWhiteSpace(request.VramMessage)
                    ? "The requested context/offload/concurrency exceeds the verified VRAM budget."
                    : request.VramMessage,
                "Lower context/offload/concurrency",
                DesktopDoctorFix.OpenLocalRuntime,
                true));
        }

        if (!request.LocalRuntimeReady)
        {
            items.Add(new DesktopConfigurationDoctorItem(
                "desktop.local.runtime",
                ConfigurationSetupStatus.NeedsRuntime,
                "Local runtime needs a loaded model",
                "Load the selected GGUF successfully before making the local route active.",
                "Load local model",
                DesktopDoctorFix.OpenLocalRuntime,
                true));
        }
    }

    private async Task InspectCloudAsync(
        DesktopConfigurationDoctorRequest request,
        ICollection<DesktopConfigurationDoctorItem> items,
        CancellationToken cancellationToken)
    {
        if (request.ProviderId.StartsWith("custom", StringComparison.OrdinalIgnoreCase))
        {
            if (!request.EndpointValidated)
            {
                items.Add(new DesktopConfigurationDoctorItem(
                    "desktop.cloud.endpoint",
                    ConfigurationSetupStatus.NeedsRuntime,
                    "Endpoint has not passed discovery",
                    "Run the explicit test request. A reachable /models response is required before activation.",
                    "Test endpoint",
                    DesktopDoctorFix.SelectModel,
                    true));
            }
        }
        else
        {
            var providers = await _gateway.GetProvidersAsync(cancellationToken).ConfigureAwait(false);
            var provider = providers.FirstOrDefault(item => string.Equals(
                item.Id,
                request.ProviderId,
                StringComparison.OrdinalIgnoreCase));
            if (provider is null)
            {
                items.Add(new DesktopConfigurationDoctorItem(
                    "desktop.cloud.provider",
                    ConfigurationSetupStatus.Conflict,
                    "Provider is unavailable",
                    "The selected provider is not registered in this Desktop build.",
                    "Choose another target",
                    DesktopDoctorFix.ReviewConflict,
                    true));
            }
            else if (!provider.IsEnabled)
            {
                items.Add(new DesktopConfigurationDoctorItem(
                    "desktop.cloud.disabled",
                    ConfigurationSetupStatus.Conflict,
                    "Provider is disabled",
                    $"{provider.DisplayName} is disabled. Re-enable it explicitly in Provider settings.",
                    "Review provider",
                    DesktopDoctorFix.ReviewConflict,
                    true));
            }
            else if (!provider.IsReady)
            {
                var status = provider.Readiness switch
                {
                    AgentProviderReadiness.NeedsKeys => ConfigurationSetupStatus.NeedsKey,
                    AgentProviderReadiness.NeedsAuthentication => ConfigurationSetupStatus.NeedsAuth,
                    _ => ConfigurationSetupStatus.NeedsRuntime,
                };
                var fix = status switch
                {
                    ConfigurationSetupStatus.NeedsKey => DesktopDoctorFix.AddKey,
                    ConfigurationSetupStatus.NeedsAuth => DesktopDoctorFix.SignIn,
                    _ => DesktopDoctorFix.SelectModel,
                };
                items.Add(new DesktopConfigurationDoctorItem(
                    "desktop.cloud.credential",
                    status,
                    $"{provider.DisplayName} is not connected",
                    provider.ValidationText,
                    status == ConfigurationSetupStatus.NeedsKey ? "Add API key" : status == ConfigurationSetupStatus.NeedsAuth ? "Sign in" : "Review endpoint",
                    fix,
                    true));
            }
        }

        if (string.IsNullOrWhiteSpace(request.Model))
        {
            items.Add(new DesktopConfigurationDoctorItem(
                "desktop.cloud.model",
                ConfigurationSetupStatus.NeedsRuntime,
                "Select a discovered model",
                "Refresh the provider catalog and select a model before activation.",
                "Discover models",
                DesktopDoctorFix.SelectModel,
                true));
        }
    }

    private static DesktopConfigurationDoctorItem NormalizeFinding(ConfigurationDoctorFinding finding)
    {
        var text = $"{finding.Code} {finding.Category} {finding.Message} {finding.FixHint}".ToLowerInvariant();
        ConfigurationSetupStatus status;
        DesktopDoctorFix fix;
        string label;
        if (text.Contains("deprecated", StringComparison.Ordinal) || text.Contains("legacy", StringComparison.Ordinal))
        {
            status = ConfigurationSetupStatus.Deprecated;
            fix = DesktopDoctorFix.ReviewDeprecated;
            label = "Review migration";
        }
        else if (text.Contains("conflict", StringComparison.Ordinal)
                 || text.Contains("duplicate", StringComparison.Ordinal)
                 || text.Contains("ambiguous", StringComparison.Ordinal))
        {
            status = ConfigurationSetupStatus.Conflict;
            fix = DesktopDoctorFix.ReviewConflict;
            label = "Review conflict";
        }
        else if (text.Contains("oauth", StringComparison.Ordinal)
                 || text.Contains("sign in", StringComparison.Ordinal)
                 || text.Contains("authentication", StringComparison.Ordinal))
        {
            status = ConfigurationSetupStatus.NeedsAuth;
            fix = DesktopDoctorFix.SignIn;
            label = "Sign in";
        }
        else if (text.Contains("credential", StringComparison.Ordinal)
                 || text.Contains("api key", StringComparison.Ordinal)
                 || text.Contains("secret", StringComparison.Ordinal))
        {
            status = ConfigurationSetupStatus.NeedsKey;
            fix = DesktopDoctorFix.AddKey;
            label = "Add key";
        }
        else if (text.Contains("runtime", StringComparison.Ordinal)
                 || text.Contains("backend", StringComparison.Ordinal)
                 || text.Contains("model", StringComparison.Ordinal)
                 || text.Contains("endpoint", StringComparison.Ordinal))
        {
            status = ConfigurationSetupStatus.NeedsRuntime;
            fix = DesktopDoctorFix.SelectModel;
            label = "Review runtime";
        }
        else
        {
            status = ConfigurationSetupStatus.Conflict;
            fix = DesktopDoctorFix.ReviewConflict;
            label = "Review configuration";
        }

        return new DesktopConfigurationDoctorItem(
            finding.Code,
            status,
            finding.Category,
            finding.Message,
            string.IsNullOrWhiteSpace(finding.FixHint) ? label : finding.FixHint!,
            fix,
            !finding.CanContinue || finding.Severity >= ConfigurationFindingSeverity.Error);
    }

    private static ConfigurationSetupStatus OverallStatus(IEnumerable<DesktopConfigurationDoctorItem> items)
    {
        static int Rank(ConfigurationSetupStatus status) => status switch
        {
            ConfigurationSetupStatus.Conflict => 6,
            ConfigurationSetupStatus.NeedsRuntime => 5,
            ConfigurationSetupStatus.NeedsAuth => 4,
            ConfigurationSetupStatus.NeedsKey => 3,
            ConfigurationSetupStatus.Deprecated => 2,
            _ => 1,
        };

        return items.OrderByDescending(item => item.IsBlocking)
            .ThenByDescending(item => Rank(item.Status))
            .Select(item => item.Status)
            .FirstOrDefault(ConfigurationSetupStatus.Ready);
    }
}
