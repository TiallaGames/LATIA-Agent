using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Approvals;
using LLATIA.Agent.ComputerUse;
using LLATIA.Agent.Config;
using LLATIA.Agent.Context;
using LLATIA.Agent.Cron;
using LLATIA.Agent.Credentials;
using LLATIA.Agent.Mcp;
using LLATIA.Agent.Memory;
using LLATIA.Agent.Providers;
using LLATIA.Agent.Skills;
using LLATIA.Core.Configuration;
using LLATIA.SettingsSchema;
using LLATIA.Trust;

namespace LLATIA.Services.Agent;

public interface IAgentSettingsGateway
{
    Task<AgentModelSettings> GetModelAsync(CancellationToken cancellationToken = default);
    Task<AgentModelSettings> SaveModelAsync(string model, string provider, string reasoningEffort, CancellationToken cancellationToken = default);
    Task<AgentModelSettings> SaveModelOptionsAsync(string model, string provider, string reasoningEffort, bool fastMode, CancellationToken cancellationToken = default);
    Task<AgentModelPresetSettings> SaveModelPresetAsync(string provider, string model, string reasoningEffort, bool fastMode, CancellationToken cancellationToken = default);
    Task<AgentModelCatalog> GetModelCatalogAsync(bool refresh = false, CancellationToken cancellationToken = default);
    Task<AgentModelCatalog> RefreshModelCatalogAsync(CancellationToken cancellationToken = default);
    Task<AgentProviderUsageSnapshot> GetProviderUsageAsync(string provider, string model, bool forceRefresh = false, CancellationToken cancellationToken = default);
    Task<AgentModelCatalog> SetModelVisibilityAsync(string provider, string model, bool isVisible, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AgentAuxiliaryModelSettings>> GetAuxiliaryModelsAsync(CancellationToken cancellationToken = default);
    Task<AgentAuxiliaryModelSettings> SaveAuxiliaryModelAsync(string task, string provider, string model, CancellationToken cancellationToken = default);
    Task ResetAuxiliaryModelAsync(string task, CancellationToken cancellationToken = default);
    Task ResetAllAuxiliaryModelsAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AgentFallbackRouteSettings>> GetFallbackRoutesAsync(CancellationToken cancellationToken = default);
    Task SaveFallbackRoutesAsync(IReadOnlyList<AgentFallbackRouteSettings> routes, CancellationToken cancellationToken = default);
    Task<AgentMoaConfigurationSettings> GetMoaConfigurationAsync(CancellationToken cancellationToken = default);
    Task<AgentMoaConfigurationSettings> SaveMoaConfigurationAsync(AgentMoaConfigurationSettings configuration, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AgentProviderSettings>> GetProvidersAsync(CancellationToken cancellationToken = default);
    Task<AgentProviderSettings> SaveProviderKeyAsync(string providerId, string secret, CancellationToken cancellationToken = default);
    Task<AgentProviderSettings> SetProviderEnabledAsync(string providerId, bool enabled, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AgentCustomEndpointSettings>> GetCustomEndpointsAsync(CancellationToken cancellationToken = default);
    Task<AgentCustomEndpointSaveResult> SaveCustomEndpointAsync(AgentCustomEndpointUpdate update, CancellationToken cancellationToken = default);
    Task<AgentCustomEndpointValidation> ValidateCustomEndpointAsync(AgentCustomEndpointUpdate update, CancellationToken cancellationToken = default);
    Task<bool> ActivateCustomEndpointAsync(string id, CancellationToken cancellationToken = default);
    Task<bool> DeleteCustomEndpointAsync(string id, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AgentProviderAccountSettings>> GetProviderAccountsAsync(CancellationToken cancellationToken = default);
    Task<AgentProviderLoginStart> StartProviderLoginAsync(string providerId, CancellationToken cancellationToken = default);
    Task<AgentProviderLoginStatus> PollProviderLoginAsync(string providerId, string sessionId, CancellationToken cancellationToken = default);
    Task<AgentProviderLoginStatus> SubmitProviderLoginCodeAsync(string providerId, string sessionId, string code, CancellationToken cancellationToken = default);
    Task CancelProviderLoginAsync(string sessionId, CancellationToken cancellationToken = default);
    Task<bool> DisconnectProviderAccountAsync(string providerId, CancellationToken cancellationToken = default);
    AgentConfigurationPaths GetConfigurationPaths();
    Task<ConfigurationDoctorReport> InspectConfigurationAsync(CancellationToken cancellationToken = default);
    Task<AgentMemorySettings> GetMemoryAsync(string personaId, CancellationToken cancellationToken = default);
    Task<AgentMemorySettings> SaveMemoryScopeAsync(string personaId, bool shared, CancellationToken cancellationToken = default);
    Task<AgentMemoryPendingWrite> QueueMemoryWriteAsync(string personaId, MemoryTarget target, string content, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AgentMemoryPendingWrite>> GetPendingMemoryWritesAsync(CancellationToken cancellationToken = default);
    Task<AgentMemoryReviewResult> ReviewMemoryWriteAsync(string id, bool approve, CancellationToken cancellationToken = default);
    Task<AgentApprovalSettings> GetApprovalsAsync(CancellationToken cancellationToken = default);
    Task<AgentApprovalSettings> SaveApprovalsAsync(string mode, bool yolo, CancellationToken cancellationToken = default);
    Task<AgentApprovalSettings> SaveApprovalYoloAsync(bool yolo, CancellationToken cancellationToken = default);
    Task<AgentApprovalSettings> AddAllowlistEntryAsync(string entry, CancellationToken cancellationToken = default);
    Task<AgentComputerUseSettings> GetComputerUseAsync(CancellationToken cancellationToken = default);
    Task<ComputerUseDoctorReport> InspectComputerUseAsync(CancellationToken cancellationToken = default);
    Task<AgentComputerUseSettings> EnableComputerUseAsync(AgentComputerUseEnableRequest request, CancellationToken cancellationToken = default);
    Task<AgentComputerUseSettings> DisableComputerUseAsync(CancellationToken cancellationToken = default);
    void EmergencyStopComputerUse();
    Task<IReadOnlyList<AgentSkillSettings>> GetSkillsAsync(CancellationToken cancellationToken = default);
    Task<AgentSkillSettings?> ToggleSkillAsync(string name, CancellationToken cancellationToken = default);
    Task<IReadOnlyDictionary<string,IReadOnlyDictionary<string,bool>>> GetSkillModesAsync(CancellationToken cancellationToken = default)
        => Task.FromException<IReadOnlyDictionary<string,IReadOnlyDictionary<string,bool>>>(new NotSupportedException());
    Task SetSkillModeAsync(string name,string mode,bool enabled,CancellationToken cancellationToken = default)
        => Task.FromException(new NotSupportedException());
    Task<string> GetSkillContentAsync(string name, CancellationToken cancellationToken = default);
    Task<AgentProjectSkillTrustSettings> GetProjectSkillTrustAsync(string? projectDirectory = null, CancellationToken cancellationToken = default);
    Task<AgentProjectSkillTrustSettings> SetProjectSkillTrustAsync(string projectDirectory, bool trusted, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AgentSkillPendingWrite>> GetPendingSkillWritesAsync(CancellationToken cancellationToken = default);
    Task<bool> ReviewSkillWriteAsync(string id, bool approve, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AgentCronSettings>> GetCronJobsAsync(CancellationToken cancellationToken = default);
    Task<AgentCronSettings> CreateCronJobAsync(string name, string prompt, string schedule, CancellationToken cancellationToken = default);
    Task<AgentCronSettings?> ToggleCronJobAsync(string id, CancellationToken cancellationToken = default);
    Task<bool> TriggerCronJobAsync(string id, CancellationToken cancellationToken = default);
    Task<bool> DeleteCronJobAsync(string id, CancellationToken cancellationToken = default);
    Task<string> GetCronOutputAsync(string id, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AgentMcpServerSettings>> GetMcpServersAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AgentMcpCatalogSettings>> GetMcpCatalogAsync(CancellationToken cancellationToken = default);
    Task<AgentMcpServerSettings> ImportMcpCatalogEntryAsync(string name, CancellationToken cancellationToken = default);
    Task<AgentMcpServerSettings?> SetMcpServerEnabledAsync(string name, bool enabled, CancellationToken cancellationToken = default);
    Task<AgentMcpServerSettings> AddMcpServerAsync(string name, string endpoint, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AgentMcpConnectionView>> GetMcpConnectionsAsync(CancellationToken cancellationToken = default)
        => Task.FromException<IReadOnlyList<AgentMcpConnectionView>>(new NotSupportedException());
    Task SaveMcpConnectionAsync(AgentMcpConnectionUpdate update, CancellationToken cancellationToken = default)
        => Task.FromException(new NotSupportedException());
    Task<bool> DeleteMcpServerAsync(string name, CancellationToken cancellationToken = default);
    Task<AgentMcpSetupProposal> PreviewMcpSetupAsync(string server, string action, CancellationToken cancellationToken = default);
    Task<AgentMcpSetupResult> ApplyMcpSetupAsync(string server, string action, CancellationToken cancellationToken = default);
    Task<AgentMcpRuntimeSettings> GetMcpRuntimeAsync(CancellationToken cancellationToken = default);
    Task<AgentMcpRuntimeSettings> SaveMcpAutoReloadAsync(bool enabled, CancellationToken cancellationToken = default);
    Task<AgentMcpReloadSettings> ReloadMcpAsync(CancellationToken cancellationToken = default);
    Task<AgentContextSettings> GetContextAsync(CancellationToken cancellationToken = default);
    Task<AgentContextSettings> SaveContextAsync(int contextLength, double compressionThreshold, CancellationToken cancellationToken = default);
    Task<AgentConfigSectionSettings> GetConfigSectionAsync(string sectionId, CancellationToken cancellationToken = default);
    Task<AgentConfigValuePreview> PreviewConfigValueAsync(string key, object? value, CancellationToken cancellationToken = default);
    Task<AgentConfigValuePreview> PreviewConfigValueResetAsync(string key, CancellationToken cancellationToken = default);
    Task<AgentConfigValueApplyResult> ApplyConfigValueAsync(string previewId, CancellationToken cancellationToken = default);
    Task<AgentConfigValueSettings> SaveConfigValueAsync(string key, object? value, CancellationToken cancellationToken = default);
    Task<AgentConfigValueSettings> ResetConfigValueAsync(string key, CancellationToken cancellationToken = default);
    Task<string> ExportConfigJsonAsync(CancellationToken cancellationToken = default);
    Task<AgentConfigImportPreview> PreviewConfigImportAsync(string json, CancellationToken cancellationToken = default);
    Task<AgentConfigImportApplyResult> ApplyConfigImportAsync(string previewId, CancellationToken cancellationToken = default);
    Task<AgentConfigImportApplyResult> RollbackConfigImportAsync(string rollbackId, CancellationToken cancellationToken = default);
    Task ImportConfigJsonAsync(string json, CancellationToken cancellationToken = default);
    Task ResetConfigAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AgentCredentialSettings>> GetCredentialsAsync(string category, CancellationToken cancellationToken = default);
    Task<AgentCredentialSaveResult> SaveCredentialAsync(string key, string value, CancellationToken cancellationToken = default);
    Task DeleteCredentialAsync(string key, CancellationToken cancellationToken = default);
    Task<AgentNetworkPolicySettings> GetNetworkPolicyAsync(CancellationToken cancellationToken = default);
    Task<AgentNetworkPolicySettings> RequestNetworkDomainAsync(string domain, string reason, CancellationToken cancellationToken = default);
    Task<AgentNetworkPolicySettings> RequestNetworkEndpointAsync(string domain, int port, string reason, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AgentSecretSourceSettings>> GetSecretSourceHealthAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AgentArchivedSessionSettings>> GetArchivedSessionsAsync(CancellationToken cancellationToken = default);
    Task RestoreArchivedSessionAsync(string sessionId, CancellationToken cancellationToken = default);
    Task PermanentlyDeleteArchivedSessionAsync(string sessionId, CancellationToken cancellationToken = default);
}

public interface IAgentConfigurationChangeSource
{
    event Action<string>? ConfigurationChanged;
}

public sealed record AgentModelSettings(
    string Model,
    string Provider,
    string ReasoningEffort,
    IReadOnlyList<string> SuggestedModels,
    bool FastMode = false);

public sealed record AgentModelPresetSettings(
    string ProviderId,
    string Model,
    string ReasoningEffort,
    bool FastMode);

public sealed record AgentModelChoiceSettings(
    string ProviderId,
    string ProviderName,
    string Model,
    bool IsCurrent,
    bool IsVisible,
    bool IsAuthenticated,
    bool SupportsReasoning,
    bool SupportsFastMode,
    string ReasoningEffort = "medium",
    bool FastMode = false,
    string? FastVariantModel = null,
    bool? SupportsVision = null,
    IReadOnlyList<string>? SupportedReasoningEfforts = null,
    bool ReasoningRequired = false);

public sealed record AgentModelProviderCatalog(
    string Id,
    string DisplayName,
    bool IsAuthenticated,
    string Warning,
    IReadOnlyList<AgentModelChoiceSettings> Models);

public sealed record AgentModelCatalog(
    string CurrentModel,
    string CurrentProvider,
    string ReasoningEffort,
    IReadOnlyList<AgentModelProviderCatalog> Providers,
    DateTimeOffset LoadedAt,
    bool WasRefreshed,
    bool FastMode = false,
    IReadOnlyList<AgentModelRefreshReceipt>? RefreshReceipts = null,
    ModelMetadataRefreshResult? PublicMetadataRefresh = null,
    int? ContextWindow = null);

public sealed record AgentProviderUsageWindow(
    string Id,
    string Label,
    double? UsedPercent,
    DateTimeOffset? ResetsAt = null,
    string Detail = "");

public sealed record AgentProviderUsageSnapshot(
    string ProviderId,
    string ProviderName,
    string Source,
    DateTimeOffset FetchedAt,
    string Plan,
    IReadOnlyList<AgentProviderUsageWindow> Windows,
    IReadOnlyList<string> Details,
    string UnavailableReason = "",
    string Warning = "")
{
    public bool IsAvailable => Windows.Count > 0 || Details.Count > 0;

    public bool IsStale => DateTimeOffset.UtcNow - FetchedAt > TimeSpan.FromMinutes(15);
}

public sealed record AgentModelRefreshReceipt(
    string ProviderId,
    bool Succeeded,
    string OutcomeCode,
    IReadOnlyList<string> Models,
    DateTimeOffset CompletedUtc);

public sealed record AgentAuxiliaryModelSettings(
    string Task,
    string Label,
    string Hint,
    string Provider,
    string Model,
    bool InheritsMain,
    bool IsStaleProvider);

public sealed record AgentFallbackRouteSettings(string Provider, string Model);

public sealed record AgentMoaModelSlotSettings(
    string Provider,
    string Model,
    string ReasoningEffort = "",
    int? MaxTokens = null);

public sealed record AgentMoaPresetSettings(
    string Name,
    bool Enabled,
    IReadOnlyList<AgentMoaModelSlotSettings> ReferenceModels,
    AgentMoaModelSlotSettings Aggregator,
    double? ReferenceTemperature,
    double? AggregatorTemperature,
    int? ReferenceMaxTokens,
    string Fanout);

public sealed record AgentMoaConfigurationSettings(
    string DefaultPreset,
    string ActivePreset,
    bool SaveTraces,
    string TraceDirectory,
    IReadOnlyList<AgentMoaPresetSettings> Presets);

public enum AgentProviderReadiness
{
    Ready,
    NeedsKeys,
    NeedsAuthentication,
    NeedsSetup,
}

public enum ConfigurationSetupStatus
{
    Ready,
    NeedsKey,
    NeedsAuth,
    NeedsRuntime,
    Conflict,
    Deprecated,
}

public sealed record AgentProviderSettings(
    string Id,
    string DisplayName,
    string KeyEnvironmentVariable,
    string MaskedKey,
    bool IsConfigured,
    string ValidationText,
    bool AllowsAnonymous,
    AgentProviderReadiness Readiness,
    bool IsEnabled = true)
{
    public string DestinationPreview { get; init; } = "No destination";

    public string SecretSourceStatus { get; init; } = "No secret source";

    public bool IsReady => IsEnabled && Readiness == AgentProviderReadiness.Ready;
    public bool IsDisabled => !IsEnabled;
    public bool NeedsAttention => IsEnabled && !IsReady;
    public string ReadinessText => !IsEnabled ? "Disabled" : Readiness switch
    {
        AgentProviderReadiness.Ready => "Ready",
        AgentProviderReadiness.NeedsKeys => "Needs API key",
        AgentProviderReadiness.NeedsAuthentication => "Needs sign-in",
        AgentProviderReadiness.NeedsSetup => "Needs setup",
        _ => "Unavailable",
    };
    public string ToggleActionText => IsEnabled ? "Disable" : "Enable";
    public string RepairActionText => Readiness switch
    {
        AgentProviderReadiness.NeedsKeys => "Add key",
        AgentProviderReadiness.NeedsAuthentication => "Sign in",
        AgentProviderReadiness.NeedsSetup => "Set up",
        _ => string.Empty,
    };
}

public sealed record AgentCustomEndpointSettings(
    string Id,
    string Name,
    string BaseUrl,
    string Model,
    int? ContextLength,
    bool DiscoverModels,
    bool HasApiKey,
    string ApiKeyPreview,
    bool IsCurrent,
    IReadOnlyList<string> Models,
    bool IsEnabled = true,
    bool AllowsAnonymous = false,
    DateTimeOffset? LastValidatedUtc = null)
{
    public string ProviderId => $"custom:{Id}";

    public bool IsDisabled => !IsEnabled;

    public bool IsActive => IsEnabled && IsCurrent;

    public bool CanActivate => IsEnabled && !IsCurrent;

    public bool HasRecentValidation
    {
        get
        {
            var now = DateTimeOffset.UtcNow;
            return LastValidatedUtc is { } validated
                   && validated >= now.AddDays(-30)
                   && validated <= now.AddMinutes(5);
        }
    }
}

public enum AgentCustomEndpointSecretAction
{
    Preserve,
    Replace,
    Clear,
}

public sealed record AgentCustomEndpointUpdate(
    string Id,
    string Name,
    string BaseUrl,
    string Model,
    string? ApiKey = null,
    int? ContextLength = null,
    bool DiscoverModels = true,
    bool MakeDefault = true,
    bool IsEnabled = true,
    AgentCustomEndpointSecretAction SecretAction = AgentCustomEndpointSecretAction.Preserve,
    bool RequireSuccessfulValidation = false);

public sealed record AgentCustomEndpointSaveResult(
    string Id,
    IReadOnlyList<AgentCustomEndpointSettings> Endpoints);

public sealed record AgentCustomEndpointValidation(
    bool Ok,
    bool Reachable,
    string Message,
    IReadOnlyList<string> Models);

public sealed record AgentProviderAccountSettings(
    string Id,
    string DisplayName,
    string Flow,
    string CliCommand,
    string DocsUrl,
    bool IsConnected,
    bool IsFeatured,
    bool CanDisconnect,
    string StatusText,
    string SourceLabel,
    string DisconnectHint,
    bool IsOAuthConnected)
{
    public bool IsDeviceCode => string.Equals(Flow, "device_code", StringComparison.Ordinal);
    public bool IsPkce => string.Equals(Flow, "pkce", StringComparison.Ordinal);
    public bool IsExternal => string.Equals(Flow, "external", StringComparison.Ordinal);
    public AgentProviderReadiness Readiness => IsConnected
        ? AgentProviderReadiness.Ready
        : AgentProviderReadiness.NeedsAuthentication;
    public bool IsReady => Readiness == AgentProviderReadiness.Ready;
    public bool NeedsAttention => !IsReady;
    public string ReadinessText => IsReady ? "Ready" : "Needs sign-in";
    public string ActionText => IsConnected ? "Connected" : IsExternal ? "Open terminal" : "Connect";
}

public sealed record AgentProviderLoginStart(
    string ProviderId,
    string ProviderName,
    string Flow,
    string SessionId,
    string BrowserUrl,
    string UserCode,
    string ExternalCommand,
    int PollIntervalSeconds,
    string Message);

public sealed record AgentProviderLoginStatus(
    string ProviderId,
    string SessionId,
    string Status,
    string Message)
{
    public bool IsComplete => Status is "approved" or "error" or "expired" or "cancelled";
    public bool IsApproved => Status == "approved";
}

public sealed record AgentConfigurationPaths(string ConfigYamlPath, string EnvPath, string AuthJsonPath, string Directory);

public sealed record AgentMemorySettings(
    string PersonaId,
    bool IsShared,
    string MemoryContent,
    string UserContent,
    string MemoryUsage,
    string UserUsage,
    string MemoryPath,
    string UserPath);

public sealed record AgentMemoryPendingWrite(
    string Id,
    string PersonaId,
    MemoryTarget Target,
    string Summary,
    DateTimeOffset CreatedAt,
    string Content);

public sealed record AgentMemoryReviewResult(bool Success, bool Approved, string Message);

public sealed record AgentApprovalSettings(
    string Mode,
    bool IsYolo,
    IReadOnlyList<string> Allowlist,
    string PersistenceNote);

public sealed record AgentComputerUseSettings(
    bool IsEnabled,
    IReadOnlyList<string> AllowedApplications,
    bool AllowCloudVision,
    string SafetyVersion,
    string StatusText,
    IReadOnlyList<AgentComputerUseRegionSettings>? AllowedRegions = null);

public sealed record AgentComputerUseRegionSettings(
    string Application,
    double X,
    double Y,
    double Width,
    double Height)
{
    public ComputerUseNormalizedRegion ToRegion() => new(X, Y, Width, Height);
}

public sealed record AgentComputerUseEnableRequest(
    IReadOnlyList<string> AllowedApplications,
    bool AllowCloudVision,
    bool FirstConfirmationAccepted,
    string SecondConfirmationText,
    IReadOnlyList<AgentComputerUseRegionSettings>? AllowedRegions = null);

public sealed record AgentSkillSettings(
    string Name,
    string Description,
    string Category,
    bool IsEnabled,
    bool IsExternal,
    string SourcePath,
    bool IsProject = false,
    bool IsPlatformCompatible = true,
    bool IsEnvironmentCompatible = true,
    IReadOnlyList<string>? RequiredTools = null,
    string? License = null,
    bool IsBundled = false,
    string? Version = null,
    IReadOnlyList<string>? References = null)
{
    public string Source => IsProject ? "Project" : IsExternal ? "External" : "Local";
}

public sealed record AgentProjectSkillTrustSettings(
    string ProjectDirectory,
    string? ProjectRoot,
    bool DiscoveryEnabled,
    bool IsTrusted,
    int SkillCount,
    bool SkillCountIsLimited,
    IReadOnlyList<string> SkillDirectories);

public sealed record AgentSkillPendingWrite(string Id, string Action, string Summary, DateTimeOffset CreatedAt);

public sealed record AgentCronSettings(
    string Id,
    string Name,
    string Prompt,
    string Schedule,
    bool IsEnabled,
    string State,
    string NextRun,
    string LastStatus,
    string LastFireError);

public sealed record AgentMcpServerSettings(string Name, string Transport, string Endpoint, bool IsEnabled);

public sealed record AgentMcpCatalogSettings(
    string Name,
    string DisplayName,
    string Description,
    string Transport,
    string Endpoint,
    string Source,
    string SetupInstructions,
    bool IsImported);

public sealed record AgentMcpReloadSettings(int ServerCount, int ToolCount, IReadOnlyList<string> Errors, string Message);

public sealed record AgentMcpRuntimeSettings(bool AutoReloadOnConfigChange, string Note);

public sealed record AgentMcpSetupProposal(
    string Server,
    string Action,
    string Status,
    bool CanApply,
    string DisplayName,
    string Detail,
    string SetupInstructions);

public sealed record AgentMcpSetupResult(
    bool Success,
    string Status,
    string Server,
    string Detail,
    bool ReloadQueued,
    string SetupInstructions);

public sealed record AgentContextSettings(
    int ContextLength,
    double CompressionThreshold,
    bool CompressionEnabled,
    string EffectiveNote);

public enum AgentConfigFieldKind
{
    Toggle,
    Text,
    Integer,
    Number,
    Choice,
    StringList,
    Json,
}

public sealed record AgentConfigFieldSettings(
    string Key,
    string Group,
    string Label,
    string Description,
    AgentConfigFieldKind Kind,
    object? Value,
    object? DefaultValue,
    IReadOnlyList<string> Options,
    double? Minimum = null,
    double? Maximum = null,
    string DependsOnKey = "",
    string DependsOnValue = "",
    bool RequiresRestart = false,
    SettingValueSource Source = SettingValueSource.Default,
    SettingVisibility Visibility = SettingVisibility.Standard,
    IReadOnlyList<string>? SearchKeywords = null);

public sealed record AgentConfigSectionSettings(
    string Id,
    string Title,
    string Description,
    IReadOnlyList<AgentConfigFieldSettings> Fields,
    IReadOnlyList<string>? ExtensionSlots = null);

public sealed record AgentConfigValueSettings(string Key, object? Value, string Message);

public sealed record AgentConfigValuePreview(
    string PreviewId,
    string Key,
    string Summary,
    IReadOnlyList<string> Changes,
    DateTimeOffset ExpiresUtc)
{
    public bool CanApply => PreviewId.Length > 0;
}

public sealed record AgentConfigValueApplyResult(
    ConfigurationSetupStatus Status,
    string Key,
    object? Value,
    SettingValueSource Source,
    string Message)
{
    public bool Succeeded => Status == ConfigurationSetupStatus.Ready;
}

public sealed record AgentConfigImportPreview(
    string PreviewId,
    ConfigurationSetupStatus Status,
    string Summary,
    IReadOnlyList<string> Changes,
    IReadOnlyList<string> Migrations,
    DateTimeOffset ExpiresUtc)
{
    public bool CanApply => Status == ConfigurationSetupStatus.Ready && PreviewId.Length > 0;
    public bool HasChanges => Changes.Count > 0;
    public bool HasMigrations => Migrations.Count > 0;
}

public sealed record AgentConfigImportApplyResult(
    ConfigurationSetupStatus Status,
    string Message,
    string RollbackId = "")
{
    public bool Succeeded => Status == ConfigurationSetupStatus.Ready;
    public bool CanRollback => Succeeded && RollbackId.Length > 0;
}

public sealed record AgentCredentialSettings(
    string Key,
    string DisplayName,
    string ProviderId,
    string ProviderName,
    string Category,
    string Description,
    string DocumentationUrl,
    bool IsSecret,
    bool IsAdvanced,
    bool IsCustom,
    bool IsConfigured,
    string MaskedValue);

public sealed record AgentCredentialSaveResult(
    AgentCredentialSettings Credential,
    bool WasValidated,
    string Message);

public sealed record AgentNetworkPolicySettings(
    string EffectiveMode,
    bool EnterpriseLocked,
    string PolicyHash,
    IReadOnlyList<string> RulePreviews,
    IReadOnlyList<string> PendingDomainRequests,
    IReadOnlyList<string> RecentReceipts,
    string Summary);

public sealed record AgentSecretSourceSettings(
    string Id,
    string DisplayName,
    string Status,
    string Detail,
    DateTimeOffset CheckedUtc);

public sealed record AgentArchivedSessionSettings(
    string Id,
    string Title,
    string Preview,
    string Model,
    string WorkingDirectory,
    DateTimeOffset StartedAt,
    long MessageCount);

public sealed partial class AgentSettingsGateway : IAgentSettingsGateway, IAgentConfigurationChangeSource
{
    private static readonly JsonSerializerOptions PendingJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    private static readonly IReadOnlyList<string> ReasoningEfforts =
        ["auto", "none", "minimal", "low", "medium", "high", "xhigh", "max", "ultra"];
    private readonly AgentHome _home;
    private readonly AgentConfigStore _config;
    private readonly CronStore _cron;
    private readonly CronExecutionLedger _cronExecutions;
    private readonly AgentConfigApprovalAllowlistStore _allowlist;
    private readonly AgentEngineHost? _host;
    private readonly IComputerUseRuntime _computerUse;
    private readonly IAgentMemoryWriteObserver? _memoryWriteObserver;
    private readonly IMcpReloadScheduler? _mcpReloadScheduler;
    private readonly Func<string?>? _projectDirectory;
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    public AgentSettingsGateway(
        AgentHome home,
        AgentEngineHost? host = null,
        IComputerUseRuntime? computerUse = null,
        IAgentMemoryWriteObserver? memoryWriteObserver = null,
        IMcpReloadScheduler? mcpReloadScheduler = null,
        Func<string?>? projectDirectory = null)
    {
        _home = home ?? throw new ArgumentNullException(nameof(home));
        _host = host;
        _computerUse = computerUse ?? new ComputerUseRuntime(
            new UnavailableComputerUseBackend("The Settings gateway has no native desktop backend."));
        _memoryWriteObserver = memoryWriteObserver;
        _mcpReloadScheduler = mcpReloadScheduler;
        _projectDirectory = projectDirectory;
        _config = new AgentConfigStore(home);
        _cron = new CronStore(home.CronDirectory);
        _cronExecutions = new CronExecutionLedger(home.CronDirectory);
        _allowlist = new AgentConfigApprovalAllowlistStore(home);
    }

    public AgentHome Home => _home;

    public event Action<string>? ConfigurationChanged;

    private void PublishConfigurationChanged(string key)
    {
        try
        {
            ConfigurationChanged?.Invoke(key);
        }
        catch
        {
        }
    }

    public async Task<ConfigurationDoctorReport> InspectConfigurationAsync(
        CancellationToken cancellationToken = default)
    {
        var report = await new AgentConfigurationDoctor(_home).InspectAsync(cancellationToken).ConfigureAwait(false);
        var configuration = await _config.ReadConfigAsync(cancellationToken).ConfigureAwait(false);
        var findings = report.Findings.ToList();
        foreach (var alias in DesktopSettingsSchema.FindDeprecatedConfigAliases(configuration))
        {
            if (findings.Any(item => string.Equals(item.SettingKey, alias.Alias, StringComparison.Ordinal))) continue;
            findings.Add(new ConfigurationDoctorFinding(
                "config.deprecated_key",
                "config",
                ConfigurationFindingSeverity.Warning,
                $"Configuration key {alias.Alias} is deprecated and remains preserved until explicit migration.",
                alias.Alias,
                $"Preview migration to {alias.Canonical} before v{alias.RemoveInVersion}; Doctor never edits the file."));
        }
        return report with { Findings = findings };
    }

    public async Task<AgentModelSettings> GetModelAsync(CancellationToken cancellationToken = default)
    {
        var snapshot = await LoadAsync(cancellationToken).ConfigureAwait(false);
        var model = Text(snapshot.Resolve("model.default"));
        var provider = Text(snapshot.Resolve("model.provider", "HERMES_INFERENCE_PROVIDER"));
        if (provider.Length == 0 && _host?.TiallaAccount is not null) provider = "tialla-ai";
        if (provider == "tialla-ai" && model is not ("gpt" or "claude")) model = "qwen4";
        var effort = Text(snapshot.Resolve("agent.reasoning_effort"));
        var serviceTier = Text(snapshot.Resolve("agent.service_tier")).ToLowerInvariant();
        var fastMode = IsTrue(snapshot.Resolve("agent.fast_mode"))
                       || serviceTier is "fast" or "priority" or "on";
        return new AgentModelSettings(
            model.Length == 0 ? LocalLlamaRoute.DefaultModel : model,
            provider.Length == 0 ? LocalLlamaRoute.PresetName : provider,
            ReasoningEfforts.Contains(effort, StringComparer.OrdinalIgnoreCase) ? effort.ToLowerInvariant() : "auto",
            ProviderCatalog.Definitions
                .Where(item => ProviderAvailabilityPolicy.IsEnabled(snapshot, item.Id))
                .Select(item => item.DefaultModel)
                .Where(item => item.Length > 0)
                .Append(LocalLlamaRoute.DefaultModel)
                .Append(model)
                .Where(item => item.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToArray(),
            fastMode);
    }

    public async Task<AgentModelSettings> SaveModelAsync(
        string model,
        string provider,
        string reasoningEffort,
        CancellationToken cancellationToken = default)
    {
        var current = await GetModelAsync(cancellationToken).ConfigureAwait(false);
        return await SaveModelOptionsAsync(
                model,
                provider,
                reasoningEffort,
                current.FastMode,
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<AgentModelSettings> SaveModelOptionsAsync(
        string model,
        string provider,
        string reasoningEffort,
        bool fastMode,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        var effort = NormalizeReasoningEffort(reasoningEffort);
        var snapshot = await LoadAsync(cancellationToken).ConfigureAwait(false);
        if (!ProviderAvailabilityPolicy.IsEnabled(snapshot, provider))
        {
            var key = ProviderAvailabilityPolicy.ConfigurationKey(provider);
            throw new InvalidOperationException(
                $"Provider '{key}' is disabled. Enable it before selecting it for a session.");
        }

        await WithWriteLockAsync(async () =>
        {
            await _config.SetAsync("model.default", model.Trim(), cancellationToken).ConfigureAwait(false);
            await _config.SetAsync("model.provider", provider.Trim(), cancellationToken).ConfigureAwait(false);
            await _config.SetAsync("agent.reasoning_effort", effort, cancellationToken).ConfigureAwait(false);
            await _config.SetAsync("agent.fast_mode", fastMode, cancellationToken).ConfigureAwait(false);
            await _config.SetAsync(
                "agent.service_tier",
                fastMode ? "priority" : string.Empty,
                cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
        PublishConfigurationChanged("model");
        return await GetModelAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AgentProviderSettings>> GetProvidersAsync(
        CancellationToken cancellationToken = default)
    {
        var snapshot = await LoadAsync(cancellationToken).ConfigureAwait(false);
        var authRoot = await new AuthJsonStore(_home).ReadAsync(cancellationToken).ConfigureAwait(false);
        var authProviders = authRoot["providers"] as JsonObject;
        var resolvedCredentials = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var credentialResolver = new LLATIA.Agent.Credentials.CredentialResolver(snapshot, new AuthJsonStore(_home));
        foreach (var definition in ProviderCatalog.Definitions)
        {
            if (definition.Id == "tialla-ai")
            {
                resolvedCredentials[definition.Id] = _host?.TiallaAccount?.State.Profile?.IsEmailVerified == true ? "tialla-account" : string.Empty;
                continue;
            }
            var credential = await credentialResolver.ResolveAsync(
                new ProviderCredentialRequest
                {
                    ProviderId = definition.Id,
                    CredentialScope = definition.Id,
                    BaseUrl = definition.BaseUrl,
                    EnvironmentVariables = definition.ApiKeyEnvironmentVariables,
                    AllowStoredCredential = true,
                },
                cancellationToken).ConfigureAwait(false);
            resolvedCredentials[definition.Id] = credential?.Source ?? string.Empty;
        }
        return ProviderCatalog.Definitions
            .OrderBy(item => item.DisplayName, StringComparer.Ordinal)
            .Select(definition =>
            {
                var isEnabled = ProviderAvailabilityPolicy.IsEnabled(snapshot, definition.Id);
                var configuredPair = definition.ApiKeyEnvironmentVariables
                    .Select(name => (Name: name, Value: snapshot.Environment.GetValueOrDefault(name)))
                    .FirstOrDefault(pair =>
                        ProviderCredential.IsUsableForProvider(definition.Id, pair.Value)
                        && !ProviderCredentialLifecycle.IsSourceSuppressed(
                            authRoot,
                            definition.Id,
                            $"env:{pair.Name}"));
                var hasKey = ProviderCredential.IsUsableForProvider(
                    definition.Id,
                    configuredPair.Value);
                var keyName = configuredPair.Name
                    ?? definition.ApiKeyEnvironmentVariables.FirstOrDefault()
                    ?? string.Empty;
                var requiresExternalAuth = definition.ApiKeyEnvironmentVariables.Count == 0 && !definition.AllowsAnonymous;
                var storedState = authProviders?
                    .FirstOrDefault(pair => string.Equals(pair.Key, definition.Id, StringComparison.OrdinalIgnoreCase))
                    .Value as JsonObject;
                var hasStoredCredential = storedState is not null
                    && new[] { "agent_key", "access_token", "api_key", "token", "oauth_token" }
                        .Select(field => storedState[field]?.GetValue<string>())
                        .Any(value => ProviderCredential.IsUsableForProvider(definition.Id, value));
                var resolvedSource = resolvedCredentials.GetValueOrDefault(definition.Id);
                hasStoredCredential |= !string.IsNullOrWhiteSpace(resolvedSource);
                var endpointReady = HasUsableProviderEndpoint(definition, snapshot);
                var readiness = !endpointReady
                    ? AgentProviderReadiness.NeedsSetup
                    : hasKey || hasStoredCredential || definition.AllowsAnonymous
                        ? AgentProviderReadiness.Ready
                        : requiresExternalAuth
                            ? AgentProviderReadiness.NeedsAuthentication
                            : AgentProviderReadiness.NeedsKeys;
                var configured = readiness == AgentProviderReadiness.Ready;
                var validation = readiness switch
                {
                    AgentProviderReadiness.Ready when hasKey => "Configured · local credential validation passed",
                    AgentProviderReadiness.Ready when hasStoredCredential => "Connected account · stored token available",
                    AgentProviderReadiness.Ready => "No key required · endpoint configured",
                    AgentProviderReadiness.NeedsAuthentication => "Connect an OAuth/provider account",
                    AgentProviderReadiness.NeedsSetup => "Configure an absolute HTTP or HTTPS endpoint",
                    _ => "API key required",
                };
                return new AgentProviderSettings(
                    definition.Id,
                    definition.DisplayName,
                    keyName,
                    hasKey
                        ? Mask(configuredPair.Value!)
                        : hasStoredCredential
                            ? "Account"
                            : readiness == AgentProviderReadiness.Ready && definition.AllowsAnonymous
                                ? "No key required"
                                : "Not configured",
                    configured,
                    validation,
                    definition.AllowsAnonymous,
                    readiness,
                    isEnabled)
                {
                    DestinationPreview = ProviderDestinationPreview(definition, snapshot),
                    SecretSourceStatus = hasKey
                        ? "Environment legacy source · migration recommended"
                        : SecretSourceLabel(resolvedSource),
                };
            })
            .ToArray();
    }

    public async Task<AgentProviderSettings> SetProviderEnabledAsync(
        string providerId,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        if (!ProviderCatalog.TryGet(providerId, out var definition))
        {
            throw new KeyNotFoundException($"Provider '{providerId}' is not known.");
        }

        var selectedProvider = (await GetModelAsync(cancellationToken).ConfigureAwait(false)).Provider;
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var root = CloneCustomConfig(await _config.ReadConfigAsync(cancellationToken).ConfigureAwait(false));
            var providers = EnsureEndpointMap(root, "providers");
            var key = providers.Keys.FirstOrDefault(candidate =>
                          string.Equals(
                              ProviderCatalog.Normalize(candidate),
                              definition.Id,
                              StringComparison.OrdinalIgnoreCase))
                      ?? definition.Id;
            var entry = EndpointMap(providers.GetValueOrDefault(key)) is { } current
                ? current.ToDictionary(
                    pair => pair.Key,
                    pair => CloneEndpointValue(pair.Value),
                    StringComparer.Ordinal)
                : new Dictionary<string, object?>(StringComparer.Ordinal);
            entry["enabled"] = enabled;
            providers[key] = entry;

            if (!enabled
                && string.Equals(
                    ProviderCatalog.Normalize(selectedProvider),
                    definition.Id,
                    StringComparison.OrdinalIgnoreCase))
            {
                AssignLocalModelAsDefault(root);
            }

            await _config.ReplaceConfigAsync(root, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }

        PublishConfigurationChanged("providers");
        return (await GetProvidersAsync(cancellationToken).ConfigureAwait(false))
            .First(item => string.Equals(item.Id, definition.Id, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<AgentProviderSettings> SaveProviderKeyAsync(
        string providerId,
        string secret,
        CancellationToken cancellationToken = default)
    {
        if (!ProviderCatalog.TryGet(providerId, out var definition))
        {
            throw new KeyNotFoundException($"Provider '{providerId}' is not known.");
        }

        var keyName = definition.ApiKeyEnvironmentVariables.FirstOrDefault()
            ?? throw new InvalidOperationException($"Provider '{providerId}' uses OAuth or anonymous authentication.");
        if (!ProviderCredential.IsUsableSecret(secret))
        {
            throw new ArgumentException("The API key is empty or a known placeholder.", nameof(secret));
        }
        if (!ProviderCredential.IsUsableForProvider(definition.Id, secret))
        {
            throw new ArgumentException(
                $"The API key format is not valid for provider '{definition.DisplayName}'.",
                nameof(secret));
        }
        SecretRedactor.RememberKnownSecret(secret.Trim());

        if (definition.Id == "openrouter")
        {
            await WithWriteLockAsync(() => SaveOAuthTokensAsync("openrouter", secret.Trim(), null,
                new JsonObject { ["source"] = "api-key-ui", ["auth_mode"] = "api_key", ["base_url"] = definition.BaseUrl }, cancellationToken), cancellationToken).ConfigureAwait(false);
            return (await GetProvidersAsync(cancellationToken).ConfigureAwait(false)).First(item => item.Id == "openrouter");
        }

        await WithWriteLockAsync(
            () => new ProviderCredentialLifecycle(_home).SaveAsync(
                keyName,
                secret.Trim(),
                cancellationToken),
            cancellationToken).ConfigureAwait(false);
        return (await GetProvidersAsync(cancellationToken).ConfigureAwait(false))
            .First(item => string.Equals(item.Id, definition.Id, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<AgentMemorySettings> GetMemoryAsync(
        string personaId,
        CancellationToken cancellationToken = default)
    {
        var normalizedPersona = MemoryScopeResolver.NormalizePersonaId(personaId);
        var snapshot = await LoadAsync(cancellationToken).ConfigureAwait(false);
        var options = MemoryOptions.FromConfiguration(snapshot);
        var resolver = new MemoryScopeResolver(_home);
        var memoryPath = resolver.Resolve(normalizedPersona, MemoryFileKind.Memory, options.Scope);
        var userPath = resolver.Resolve(normalizedPersona, MemoryFileKind.User, options.Scope);
        var memoryContent = await ReadTextSafeAsync(memoryPath, cancellationToken).ConfigureAwait(false);
        var userContent = await ReadTextSafeAsync(userPath, cancellationToken).ConfigureAwait(false);
        return new AgentMemorySettings(
            normalizedPersona,
            options.Scope == MemoryScope.Shared,
            memoryContent,
            userContent,
            Usage(memoryContent, options.MemoryCharacterLimit),
            Usage(userContent, options.UserCharacterLimit),
            memoryPath,
            userPath);
    }

    public async Task<AgentMemorySettings> SaveMemoryScopeAsync(
        string personaId,
        bool shared,
        CancellationToken cancellationToken = default)
    {
        await WithWriteLockAsync(
            () => _config.SetAsync("agent.memory_scope", shared ? "shared" : "isolated", cancellationToken),
            cancellationToken).ConfigureAwait(false);
        return await GetMemoryAsync(personaId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<AgentMemoryPendingWrite> QueueMemoryWriteAsync(
        string personaId,
        MemoryTarget target,
        string content,
        CancellationToken cancellationToken = default)
    {
        var normalizedPersona = MemoryScopeResolver.NormalizePersonaId(personaId);
        ArgumentException.ThrowIfNullOrWhiteSpace(content);
        var normalizedContent = content.Trim();
        var record = new AgentMemoryPendingWrite(
            Guid.NewGuid().ToString("N")[..8],
            normalizedPersona,
            target,
            $"Add to {(target == MemoryTarget.User ? "USER.md" : "MEMORY.md")}",
            DateTimeOffset.UtcNow,
            normalizedContent);
        await WithWriteLockAsync(
            () => WritePendingAsync(record, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        return record;
    }

    public async Task<IReadOnlyList<AgentMemoryPendingWrite>> GetPendingMemoryWritesAsync(
        CancellationToken cancellationToken = default)
    {
        var directory = MemoryPendingDirectory;
        if (!Directory.Exists(directory))
        {
            return [];
        }

        var result = new List<AgentMemoryPendingWrite>();
        foreach (var path in Directory.EnumerateFiles(directory, "*.json").Order(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var json = await File.ReadAllTextAsync(path, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
                var record = JsonSerializer.Deserialize<AgentMemoryPendingWrite>(json, PendingJsonOptions);
                if (record is not null && PendingIdPattern().IsMatch(record.Id))
                {
                    result.Add(record);
                }
            }
            catch (JsonException)
            {
            }
            catch (IOException)
            {
            }
        }

        return result.OrderBy(item => item.CreatedAt).ThenBy(item => item.Id, StringComparer.Ordinal).ToArray();
    }

    public async Task<AgentMemoryReviewResult> ReviewMemoryWriteAsync(
        string id,
        bool approve,
        CancellationToken cancellationToken = default)
    {
        if (!PendingIdPattern().IsMatch(id ?? string.Empty))
        {
            return new AgentMemoryReviewResult(false, approve, "Pending memory write not found.");
        }

        return await WithWriteLockAsync(async () =>
        {
            var path = Path.Combine(MemoryPendingDirectory, id + ".json");
            if (!File.Exists(path))
            {
                return new AgentMemoryReviewResult(false, approve, "Pending memory write not found.");
            }

            AgentMemoryPendingWrite? pending;
            try
            {
                pending = JsonSerializer.Deserialize<AgentMemoryPendingWrite>(
                    await File.ReadAllTextAsync(path, Encoding.UTF8, cancellationToken).ConfigureAwait(false),
                    PendingJsonOptions);
            }
            catch (JsonException)
            {
                return new AgentMemoryReviewResult(false, approve, "Pending memory write is unreadable.");
            }

            if (pending is null || !string.Equals(pending.Id, id, StringComparison.Ordinal))
            {
                return new AgentMemoryReviewResult(false, approve, "Pending memory write is invalid.");
            }

            if (!approve)
            {
                File.Delete(path);
                return new AgentMemoryReviewResult(true, false, "Memory write rejected; persistent memory was unchanged.");
            }

            var snapshot = await LoadAsync(cancellationToken).ConfigureAwait(false);
            var memory = new MemoryManager(
                new MemoryScopeResolver(_home),
                pending.PersonaId,
                MemoryOptions.FromConfiguration(snapshot));
            var result = await memory.AddAsync(pending.Target, pending.Content, cancellationToken).ConfigureAwait(false);
            if (!result.Success)
            {
                return new AgentMemoryReviewResult(false, true, result.Error ?? "Memory write was rejected by the engine.");
            }

            if (_memoryWriteObserver is not null)
            {
                try
                {
                    await _memoryWriteObserver
                        .OnMemoryWrittenAsync(memory, result, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch
                {
                }
            }

            File.Delete(path);
            return new AgentMemoryReviewResult(true, true, result.Message ?? "Memory write approved and saved.");
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<AgentApprovalSettings> GetApprovalsAsync(CancellationToken cancellationToken = default)
    {
        var snapshot = await LoadAsync(cancellationToken).ConfigureAwait(false);
        var options = ApprovalOptionsFactory.FromConfig(snapshot);
        var allowlist = await _allowlist.LoadAsync(cancellationToken).ConfigureAwait(false);
        return new AgentApprovalSettings(
            ApprovalOptionsFactory.FormatMode(options.Mode),
            options.ProcessYolo,
            allowlist.Order(StringComparer.Ordinal).ToArray(),
            "Approval mode updates config.yaml. Auto runs within the workspace; Full Access grants host filesystem, terminal and network execution without approval prompts. YOLO updates .env for new hosts.");
    }

    public async Task<AgentApprovalSettings> SaveApprovalsAsync(
        string mode,
        bool yolo,
        CancellationToken cancellationToken = default)
    {
        if (!ApprovalOptionsFactory.TryParseMode(mode, out var parsedMode))
        {
            throw new ArgumentException(
                "Approval mode must be smart, manual, off, or full_access.",
                nameof(mode));
        }
        var normalizedMode = ApprovalOptionsFactory.FormatMode(parsedMode);
        var effectiveYolo = parsedMode != ApprovalMode.FullAccess && yolo;

        await WithWriteLockAsync(async () =>
        {
            await _config.SetAsync("approvals.mode", normalizedMode, cancellationToken).ConfigureAwait(false);
            await _config.SetApprovalYoloAsync(effectiveYolo, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
        PublishConfigurationChanged("approvals");
        return await GetApprovalsAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<AgentApprovalSettings> SaveApprovalYoloAsync(
        bool yolo,
        CancellationToken cancellationToken = default)
    {
        await WithWriteLockAsync(async () =>
        {
            await _config.SetApprovalYoloAsync(yolo, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
        PublishConfigurationChanged("approvals.yolo");
        return await GetApprovalsAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<AgentApprovalSettings> AddAllowlistEntryAsync(
        string entry,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entry);
        var entries = (await _allowlist.LoadAsync(cancellationToken).ConfigureAwait(false))
            .ToHashSet(StringComparer.Ordinal);
        entries.Add(entry.Trim());
        await _allowlist.SaveAsync(entries, cancellationToken).ConfigureAwait(false);
        return await GetApprovalsAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<AgentComputerUseSettings> GetComputerUseAsync(
        CancellationToken cancellationToken = default)
    {
        var snapshot = await LoadAsync(cancellationToken).ConfigureAwait(false);
        var enabled = IsTrue(snapshot.Resolve("computer_use.enabled"));
        var scopes = ComputerUseScope.NormalizeApplications(
            Strings(snapshot.Resolve("computer_use.allowed_apps")));
        var allowCloudVision = IsTrue(snapshot.Resolve("computer_use.allow_cloud_vision"));
        var safetyVersion = Text(snapshot.Resolve("computer_use.safety_version"));
        var regionMap = ComputerUseOptions.ParseRegions(
            Strings(snapshot.Resolve("computer_use.allowed_regions")),
            scopes);
        var regions = regionMap
            .SelectMany(pair => pair.Value.Select(region => new AgentComputerUseRegionSettings(
                pair.Key,
                region.X,
                region.Y,
                region.Width,
                region.Height)))
            .ToArray();
        var valid = enabled
                    && scopes.Count > 0
                    && scopes.All(scope => !ComputerUseSafetyPolicy.IsHardDeniedApplication(scope))
                    && scopes.All(scope => regionMap.TryGetValue(scope, out var allowed) && allowed.Count > 0)
                    && string.Equals(safetyVersion, ComputerUseSafetyPolicy.SafetyVersion, StringComparison.Ordinal);
        return new AgentComputerUseSettings(
            valid,
            scopes,
            allowCloudVision,
            safetyVersion,
            valid
                ? "Computer Use is enabled for the selected application scopes. Matching Session/Always/Full Permission grants may suppress duplicate prompts."
                : enabled
                    ? "Computer Use configuration is incomplete or from an older safety version; the tool remains disabled."
                    : "Computer Use is off by default and is not exposed to the model.",
            regions);
    }

    public Task<ComputerUseDoctorReport> InspectComputerUseAsync(
        CancellationToken cancellationToken = default) =>
        new ComputerUseDoctor(_computerUse).InspectAsync(cancellationToken);

    public async Task<AgentComputerUseSettings> EnableComputerUseAsync(
        AgentComputerUseEnableRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.FirstConfirmationAccepted)
        {
            throw new InvalidOperationException("The first Computer Use risk confirmation was not accepted.");
        }

        if (!string.Equals(
                request.SecondConfirmationText?.Trim(),
                ComputerUseSafetyPolicy.SecondConfirmationText,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The second Computer Use risk confirmation was not accepted.");
        }

        var requestedScopes = ComputerUseScope.NormalizeApplications(request.AllowedApplications);
        if (requestedScopes.Count == 0)
        {
            throw new InvalidOperationException("Select at least one application scope before enabling Computer Use.");
        }

        if (requestedScopes.Any(ComputerUseSafetyPolicy.IsHardDeniedApplication))
        {
            throw new InvalidOperationException("LLATIA, terminals, credential managers, and other protected applications cannot be allowed.");
        }

        var requestedRegions = (request.AllowedRegions is { Count: > 0 }
                ? request.AllowedRegions
                : requestedScopes.Select(scope => new AgentComputerUseRegionSettings(scope, 0, 0, 1, 1)).ToArray())
            .Select(item => item with { Application = ComputerUseScope.NormalizeApplication(item.Application) })
            .Where(item => requestedScopes.Contains(item.Application, StringComparer.Ordinal))
            .Distinct()
            .ToArray();
        if (requestedScopes.Any(scope => !requestedRegions.Any(region => region.Application == scope))
            || requestedRegions.Any(region => !region.ToRegion().IsValid))
        {
            throw new InvalidOperationException("Every allowed application needs at least one valid normalized region inside 0..1.");
        }

        var doctor = await InspectComputerUseAsync(cancellationToken).ConfigureAwait(false);
        if (!doctor.IsReady)
        {
            throw new InvalidOperationException("Computer Use Doctor did not pass; enablement was not saved.");
        }

        var availableScopes = doctor.Windows
            .Where(window => !ComputerUseSafetyPolicy.IsHardDeniedWindow(window.Application, window.Title))
            .Select(window => window.ScopeKey)
            .ToHashSet(StringComparer.Ordinal);
        if (requestedScopes.Any(scope => !availableScopes.Contains(scope)))
        {
            throw new InvalidOperationException("One or more selected application scopes are stale or unavailable. Refresh Doctor and select again.");
        }

        await WithWriteLockAsync(async () =>
        {
            await _config.SetAsync("computer_use.allowed_apps", requestedScopes.ToList(), cancellationToken).ConfigureAwait(false);
            await _config.SetAsync(
                "computer_use.allowed_regions",
                requestedRegions.Select(FormatRegion).ToList(),
                cancellationToken).ConfigureAwait(false);
            await _config.SetAsync("computer_use.allow_cloud_vision", request.AllowCloudVision, cancellationToken).ConfigureAwait(false);
            await _config.SetAsync("computer_use.safety_version", ComputerUseSafetyPolicy.SafetyVersion, cancellationToken).ConfigureAwait(false);
            await _config.SetAsync("computer_use.enabled_at", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false);
            await _config.SetAsync("computer_use.enabled", true, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
        if (_host?.IsReady == true)
        {
            await _host.ReloadComputerUseAsync(cancellationToken).ConfigureAwait(false);
        }
        return await GetComputerUseAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<AgentComputerUseSettings> DisableComputerUseAsync(
        CancellationToken cancellationToken = default)
    {
        await WithWriteLockAsync(
            () => _config.SetAsync("computer_use.enabled", false, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        _computerUse.EmergencyStop();
        if (_host?.IsReady == true)
        {
            await _host.ReloadComputerUseAsync(cancellationToken).ConfigureAwait(false);
        }
        return await GetComputerUseAsync(cancellationToken).ConfigureAwait(false);
    }

    public void EmergencyStopComputerUse()
    {
        if (_host?.IsReady == true)
        {
            _host.EmergencyStopComputerUse();
        }
        else
        {
            _computerUse.EmergencyStop();
        }
    }

    private static string FormatRegion(AgentComputerUseRegionSettings value) =>
        $"{value.Application}:" + string.Join(
            ',',
            new[] { value.X, value.Y, value.Width, value.Height }
                .Select(number => number.ToString("0.######", CultureInfo.InvariantCulture)));

    public Task<IReadOnlyList<AgentSkillSettings>> GetSkillsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var library = CreateSkillLibrary();
        IReadOnlyList<AgentSkillSettings> result = library.Documents
            .Select(document => new AgentSkillSettings(
                document.Metadata.Name,
                document.Metadata.Description,
                document.Category,
                !library.IsDisabled(document.Metadata.Name),
                document.IsExternal,
                document.SkillFilePath,
                document.IsProject,
                document.IsPlatformCompatible,
                document.IsEnvironmentCompatible,
                document.Metadata.Conditions.RequiresTools,
                document.Metadata.License,
                BundledSkillSource(document),document.Metadata.Version,
                Directory.Exists(Path.Combine(document.SkillDirectory,"references"))?Directory.EnumerateFiles(Path.Combine(document.SkillDirectory,"references")).Take(64).Select(Path.GetFileName).OfType<string>().ToArray():[]))
            .OrderBy(item => item.Name, StringComparer.Ordinal)
            .ToArray();
        return Task.FromResult(result);
    }

    public async Task<AgentSkillSettings?> ToggleSkillAsync(
        string name,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        await WithWriteLockAsync(async () =>
        {
            var snapshot = await LoadAsync(cancellationToken).ConfigureAwait(false);
            var disabled = Strings(snapshot.Resolve("skills.disabled")).ToHashSet(StringComparer.Ordinal);
            if (!disabled.Remove(name.Trim()))
            {
                disabled.Add(name.Trim());
            }

            await _config.SetAsync(
                "skills.disabled",
                disabled.Order(StringComparer.Ordinal).ToList(),
                cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
        if (_host?.IsReady == true)
        {
            await _host.ReloadSkillsAsync(cancellationToken).ConfigureAwait(false);
        }

        return (await GetSkillsAsync(cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(item => string.Equals(item.Name, name.Trim(), StringComparison.Ordinal));
    }

    public Task<string> GetSkillContentAsync(string name, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var library = CreateSkillLibrary();
        return Task.FromResult(library.TryGet(name, out var document)
            ? document.Content
            : "Skill not found.");
    }

    public Task<AgentProjectSkillTrustSettings> GetProjectSkillTrustAsync(
        string? projectDirectory = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(ToProjectSkillTrustSettings(ProjectSkillDiscovery.Inspect(
            _home.Directory,
            projectDirectory ?? _projectDirectory?.Invoke())));
    }

    public async Task<AgentProjectSkillTrustSettings> SetProjectSkillTrustAsync(
        string projectDirectory,
        bool trusted,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectDirectory);
        var projectRoot = ProjectSkillDiscovery.FindProjectRoot(projectDirectory);
        if (projectRoot is null)
        {
            return await GetProjectSkillTrustAsync(projectDirectory, cancellationToken)
                .ConfigureAwait(false);
        }

        await WithWriteLockAsync(async () =>
        {
            var snapshot = await LoadAsync(cancellationToken).ConfigureAwait(false);
            var configured = Strings(snapshot.Resolve("skills.trusted_project_dirs"));
            var kept = new List<string>();
            var alreadyTrusted = false;
            foreach (var entry in configured)
            {
                var normalized = ProjectSkillDiscovery.NormalizeTrustedRoots(
                        [entry],
                        _home.Directory)
                    .FirstOrDefault();
                if (normalized is not null
                    && ProjectSkillDiscovery.PathsEqual(normalized, projectRoot))
                {
                    alreadyTrusted = true;
                    if (trusted)
                    {
                        kept.Add(projectRoot);
                    }
                    continue;
                }

                kept.Add(entry);
            }

            if (trusted && !alreadyTrusted)
            {
                kept.Add(projectRoot);
            }

            await _config.SetAsync(
                "skills.trusted_project_dirs",
                kept.Distinct(OperatingSystem.IsWindows()
                        ? StringComparer.OrdinalIgnoreCase
                        : StringComparer.Ordinal)
                    .OrderBy(path => path, OperatingSystem.IsWindows()
                        ? StringComparer.OrdinalIgnoreCase
                        : StringComparer.Ordinal)
                    .ToList(),
                cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);

        return await GetProjectSkillTrustAsync(projectDirectory, cancellationToken)
            .ConfigureAwait(false);
    }

    public Task<IReadOnlyList<AgentSkillPendingWrite>> GetPendingSkillWritesAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var queue = new SkillApprovalQueue(_home.Directory);
        IReadOnlyList<AgentSkillPendingWrite> result = queue.Pending()
            .Select(item => new AgentSkillPendingWrite(item.Id, item.Action, item.Summary, item.CreatedAt))
            .ToArray();
        return Task.FromResult(result);
    }

    public Task<bool> ReviewSkillWriteAsync(
        string id,
        bool approve,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var library = CreateSkillLibrary();
        var queue = new SkillApprovalQueue(_home.Directory);
        if (!approve)
        {
            return Task.FromResult(queue.Reject(id));
        }

        var api = new SkillsApi(new SkillManagerService(library, queue));
        var result = api.Approve(id);
        return Task.FromResult(result["success"]?.GetValue<bool>() == true);
    }

    public async Task<IReadOnlyList<AgentCronSettings>> GetCronJobsAsync(
        CancellationToken cancellationToken = default)
    {
        var jobs = await _cron.ListAsync(cancellationToken).ConfigureAwait(false);
        var latest = await _cronExecutions.LatestByJobIdsAsync(
            jobs.Select(job => job.Id),
            cancellationToken).ConfigureAwait(false);
        return jobs
            .Select(job => ToCronSettings(
                job,
                latest.GetValueOrDefault(job.Id)))
            .ToArray();
    }

    public async Task<AgentCronSettings> CreateCronJobAsync(
        string name,
        string prompt,
        string schedule,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        ArgumentException.ThrowIfNullOrWhiteSpace(schedule);
        var job = await _cron.CreateAsync(
            new CronJobCreateRequest
            {
                Name = string.IsNullOrWhiteSpace(name) ? "Scheduled task" : name.Trim(),
                Prompt = prompt.Trim(),
                Schedule = schedule.Trim(),
            },
            cancellationToken).ConfigureAwait(false);
        return ToCronSettings(job);
    }

    public async Task<AgentCronSettings?> ToggleCronJobAsync(
        string id,
        CancellationToken cancellationToken = default)
    {
        var current = await _cron.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (current is null)
        {
            return null;
        }

        return ToCronSettings(await _cron.UpdateAsync(
            id,
            new CronJobPatch { Enabled = !current.Enabled },
            cancellationToken).ConfigureAwait(false));
    }

    public async Task<bool> TriggerCronJobAsync(string id, CancellationToken cancellationToken = default)
    {
        await _cron.TriggerAsync(id, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public Task<bool> DeleteCronJobAsync(string id, CancellationToken cancellationToken = default)
        => _cron.DeleteAsync(id, cancellationToken);

    public async Task<string> GetCronOutputAsync(string id, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var directory = Path.Combine(_cron.OutputDirectory, id.Trim());
        if (!Directory.Exists(directory))
        {
            return "No output has been recorded for this task.";
        }

        var latest = Directory.EnumerateFiles(directory, "*.md")
            .OrderDescending(StringComparer.Ordinal)
            .FirstOrDefault();
        return latest is null
            ? "No output has been recorded for this task."
            : await File.ReadAllTextAsync(latest, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AgentMcpServerSettings>> GetMcpServersAsync(
        CancellationToken cancellationToken = default)
        => (await new McpConfigurationLoader(_home).LoadAsync(cancellationToken).ConfigureAwait(false))
            .Select(server => new AgentMcpServerSettings(
                server.Name,
                server.IsHttp ? "HTTP" : "stdio",
                server.Url?.ToString() ?? server.Command ?? string.Empty,
                server.Enabled))
            .ToArray();

    public async Task<IReadOnlyList<AgentMcpCatalogSettings>> GetMcpCatalogAsync(
        CancellationToken cancellationToken = default)
    {
        var installed = (await GetMcpServersAsync(cancellationToken).ConfigureAwait(false))
            .Select(server => server.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return McpCatalog.Entries
            .Select(entry => new AgentMcpCatalogSettings(
                entry.Name,
                entry.DisplayName,
                entry.Description,
                entry.IsHttp ? "HTTP" : "stdio",
                entry.Url?.ToString() ?? $"{entry.Command} {string.Join(' ', entry.Arguments)}".Trim(),
                entry.Source.ToString(),
                entry.SetupInstructions,
                installed.Contains(entry.Name)))
            .ToArray();
    }

    public async Task<AgentMcpServerSettings> ImportMcpCatalogEntryAsync(
        string name,
        CancellationToken cancellationToken = default)
    {
        var entry = McpCatalog.Get(name)
            ?? throw new ArgumentException($"Unknown MCP catalog entry '{name}'.", nameof(name));
        var pinProblems = McpCatalog.ValidateExactVersionPins();
        if (pinProblems.Count > 0)
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine, pinProblems));
        }

        await WithWriteLockAsync(
            async () =>
            {
                var rawConfig = await _config.ReadConfigAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (rawConfig.TryGetValue("mcp_servers", out var rawServers))
                {
                    if (rawServers is not IReadOnlyDictionary<string, object?> servers)
                    {
                        throw new InvalidOperationException(
                            "The configured mcp_servers value is invalid; repair it before importing a catalog entry.");
                    }

                    if (servers.Keys.Any(server => string.Equals(
                            server,
                            entry.Name,
                            StringComparison.OrdinalIgnoreCase)))
                    {
                        throw new InvalidOperationException(
                            $"MCP server '{entry.Name}' is already configured; remove or edit it explicitly instead of overwriting it from the catalog.");
                    }
                }

                await _config.SetAsync(
                        $"mcp_servers.{entry.Name}",
                        entry.ToConfigValue(enabled: false),
                        cancellationToken)
                    .ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
        return (await GetMcpServersAsync(cancellationToken).ConfigureAwait(false))
            .First(server => string.Equals(server.Name, entry.Name, StringComparison.Ordinal));
    }

    public async Task<AgentMcpServerSettings?> SetMcpServerEnabledAsync(
        string name,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        var normalizedName = name?.Trim().ToLowerInvariant() ?? string.Empty;
        if (!McpServerNamePattern().IsMatch(normalizedName))
        {
            return null;
        }

        var current = (await GetMcpServersAsync(cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(server => string.Equals(server.Name, normalizedName, StringComparison.Ordinal));
        if (current is null)
        {
            return null;
        }

        await WithWriteLockAsync(
            () => _config.SetAsync(
                $"mcp_servers.{normalizedName}.enabled",
                enabled,
                cancellationToken),
            cancellationToken).ConfigureAwait(false);
        return (await GetMcpServersAsync(cancellationToken).ConfigureAwait(false))
            .First(server => string.Equals(server.Name, normalizedName, StringComparison.Ordinal));
    }

    public async Task<AgentMcpServerSettings> AddMcpServerAsync(
        string name,
        string endpoint,
        CancellationToken cancellationToken = default)
    {
        var normalizedName = name?.Trim().ToLowerInvariant() ?? string.Empty;
        if (!McpServerNamePattern().IsMatch(normalizedName))
        {
            throw new ArgumentException("MCP server names must match [a-z0-9][a-z0-9_-]{0,63}.", nameof(name));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(endpoint);
        var normalizedEndpoint = endpoint.Trim();
        Dictionary<string, object?> value;
        if (Uri.TryCreate(normalizedEndpoint, UriKind.Absolute, out var uri)
            && uri.Scheme is "http" or "https")
        {
            value = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["url"] = normalizedEndpoint,
                ["enabled"] = true,
            };
        }
        else
        {
            value = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["command"] = normalizedEndpoint,
                ["enabled"] = true,
            };
        }

        await WithWriteLockAsync(
            () => _config.SetAsync($"mcp_servers.{normalizedName}", value, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        return (await GetMcpServersAsync(cancellationToken).ConfigureAwait(false))
            .First(item => string.Equals(item.Name, normalizedName, StringComparison.Ordinal));
    }

    public async Task<bool> DeleteMcpServerAsync(string name, CancellationToken cancellationToken = default)
    {
        var normalizedName = name?.Trim().ToLowerInvariant() ?? string.Empty;
        if (!McpServerNamePattern().IsMatch(normalizedName))
        {
            return false;
        }

        var existed = (await GetMcpServersAsync(cancellationToken).ConfigureAwait(false))
            .Any(item => string.Equals(item.Name, normalizedName, StringComparison.Ordinal));
        if (!existed)
        {
            return false;
        }

        await WithWriteLockAsync(
            () => _config.SetAsync($"mcp_servers.{normalizedName}", null, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        return !(await GetMcpServersAsync(cancellationToken).ConfigureAwait(false))
            .Any(item => string.Equals(item.Name, normalizedName, StringComparison.Ordinal));
    }

    public Task<AgentMcpSetupProposal> PreviewMcpSetupAsync(
        string server,
        string action,
        CancellationToken cancellationToken = default)
        => PreviewMcpSetupCoreAsync(server, action, cancellationToken);

    public async Task<AgentMcpSetupResult> ApplyMcpSetupAsync(
        string server,
        string action,
        CancellationToken cancellationToken = default)
    {
        var result = await WithWriteLockAsync(async () =>
        {
            var proposal = await PreviewMcpSetupCoreAsync(server, action, cancellationToken)
                .ConfigureAwait(false);
            if (!proposal.CanApply)
            {
                var harmless = proposal.Status is "already_installed" or "already_enabled";
                return new AgentMcpSetupResult(
                    harmless,
                    proposal.Status,
                    proposal.Server,
                    proposal.Detail,
                    ReloadQueued: false,
                    proposal.SetupInstructions);
            }

            switch (proposal.Action)
            {
                case "install":
                {
                    var entry = McpCatalog.Get(proposal.Server)
                        ?? throw new InvalidOperationException(
                            $"MCP catalog entry '{proposal.Server}' disappeared before installation.");
                    var pinProblems = McpCatalog.ValidateExactVersionPins();
                    if (pinProblems.Count > 0)
                    {
                        throw new InvalidOperationException(string.Join(Environment.NewLine, pinProblems));
                    }

                    await _config.SetAsync(
                            $"mcp_servers.{entry.Name}",
                            entry.ToConfigValue(enabled: true),
                            cancellationToken)
                        .ConfigureAwait(false);
                    break;
                }
                case "enable":
                case "authorize":
                {
                    var loaded = await new McpConfigurationLoader(_home)
                        .LoadAsync(cancellationToken)
                        .ConfigureAwait(false);
                    var configured = loaded.First(serverConfig => string.Equals(
                        serverConfig.Name,
                        proposal.Server,
                        StringComparison.OrdinalIgnoreCase));
                    if (!configured.Enabled)
                    {
                        await _config.SetAsync(
                                $"mcp_servers.{configured.Name}.enabled",
                                true,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }

                    break;
                }
                default:
                    throw new InvalidOperationException(
                        $"Unsupported MCP setup action '{proposal.Action}'.");
            }

            return new AgentMcpSetupResult(
                true,
                proposal.Action switch
                {
                    "install" => "installed",
                    "enable" => "enabled",
                    _ => "authorization_queued",
                },
                proposal.Server,
                proposal.Action == "authorize"
                    ? "OAuth will start from the system browser after the active Agent turn finishes."
                    : "The server will connect after the active Agent turn finishes.",
                ReloadQueued: false,
                proposal.SetupInstructions);
        }, cancellationToken).ConfigureAwait(false);

        if (!result.Success || result.Status.StartsWith("already_", StringComparison.Ordinal))
        {
            return result;
        }

        var queued = _mcpReloadScheduler?.RequestReloadWhenIdle() == true;
        PublishConfigurationChanged("mcp_servers");
        return result with
        {
            ReloadQueued = queued,
            Detail = queued
                ? result.Detail + " Do not retry this setup request; the tools become available on a later turn."
                : result.Detail + " Open Settings > MCP and choose Reload after this turn.",
        };
    }

    private async Task<AgentMcpSetupProposal> PreviewMcpSetupCoreAsync(
        string server,
        string action,
        CancellationToken cancellationToken)
    {
        var normalizedServer = server?.Trim().ToLowerInvariant() ?? string.Empty;
        var normalizedAction = action?.Trim().ToLowerInvariant() ?? string.Empty;
        if (!McpServerNamePattern().IsMatch(normalizedServer))
        {
            return new AgentMcpSetupProposal(
                normalizedServer,
                normalizedAction,
                "invalid_server",
                CanApply: false,
                normalizedServer,
                "MCP server names must match [a-z0-9][a-z0-9_-]{0,63}.",
                string.Empty);
        }

        if (normalizedAction is not ("install" or "enable" or "authorize"))
        {
            return new AgentMcpSetupProposal(
                normalizedServer,
                normalizedAction,
                "invalid_action",
                CanApply: false,
                normalizedServer,
                "MCP setup action must be install, enable, or authorize.",
                string.Empty);
        }

        var loaded = await new McpConfigurationLoader(_home)
            .LoadWithDiagnosticsAsync(cancellationToken)
            .ConfigureAwait(false);
        var invalid = loaded.Errors.FirstOrDefault(pair => string.Equals(
            pair.Key,
            normalizedServer,
            StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(invalid.Key))
        {
            return new AgentMcpSetupProposal(
                normalizedServer,
                normalizedAction,
                "invalid_configuration",
                CanApply: false,
                normalizedServer,
                invalid.Value,
                string.Empty);
        }

        var configured = loaded.Servers.FirstOrDefault(item => string.Equals(
            item.Name,
            normalizedServer,
            StringComparison.OrdinalIgnoreCase));
        var catalog = McpCatalog.Get(normalizedServer);
        var displayName = catalog?.DisplayName ?? configured?.Name ?? normalizedServer;
        var setupInstructions = catalog?.SetupInstructions ?? string.Empty;

        return normalizedAction switch
        {
            "install" when catalog is null => new AgentMcpSetupProposal(
                normalizedServer,
                normalizedAction,
                "unknown_catalog_entry",
                CanApply: false,
                displayName,
                "That name is not in LLATIA's reviewed MCP catalog. Available entries: "
                + string.Join(", ", McpCatalog.Entries.Select(entry => entry.Name)) + ".",
                string.Empty),
            "install" when configured is not null => new AgentMcpSetupProposal(
                configured.Name,
                normalizedAction,
                configured.Enabled ? "already_installed" : "already_configured",
                CanApply: false,
                displayName,
                configured.Enabled
                    ? "The MCP server is already installed and enabled."
                    : "The MCP server is already configured but disabled; use action=enable so its existing settings are preserved.",
                setupInstructions),
            "install" => new AgentMcpSetupProposal(
                catalog!.Name,
                normalizedAction,
                "ready",
                CanApply: true,
                displayName,
                $"Install and enable the reviewed {catalog.DisplayName} catalog template from {catalog.Source.Host}; "
                + (catalog.IsHttp
                    ? "after this turn LLATIA will connect to its configured HTTP endpoint and register its tools."
                    : "after this turn LLATIA may download/start its exactly pinned local package and register its tools."),
                setupInstructions),
            "enable" when configured is null => new AgentMcpSetupProposal(
                normalizedServer,
                normalizedAction,
                "not_configured",
                CanApply: false,
                displayName,
                "That MCP server is not configured. Install a reviewed catalog entry first or add it in Settings > MCP.",
                setupInstructions),
            "enable" when configured.Enabled => new AgentMcpSetupProposal(
                configured.Name,
                normalizedAction,
                "already_enabled",
                CanApply: false,
                displayName,
                "The MCP server is already enabled.",
                setupInstructions),
            "enable" => new AgentMcpSetupProposal(
                configured!.Name,
                normalizedAction,
                "ready",
                CanApply: true,
                displayName,
                $"Enable the existing {configured.Name} MCP configuration without replacing its endpoint, credentials, trust, or tool filters; "
                + (configured.IsHttp
                    ? "after this turn LLATIA will connect to its configured HTTP endpoint."
                    : "after this turn LLATIA will start its configured local process."),
                setupInstructions),
            "authorize" when configured is null => new AgentMcpSetupProposal(
                normalizedServer,
                normalizedAction,
                "not_configured",
                CanApply: false,
                displayName,
                "That MCP server is not configured.",
                setupInstructions),
            "authorize" when !configured.IsHttp => new AgentMcpSetupProposal(
                configured.Name,
                normalizedAction,
                "oauth_not_supported",
                CanApply: false,
                displayName,
                "OAuth authorization is available only for HTTP MCP servers.",
                setupInstructions),
            "authorize" when configured.OAuth is null => new AgentMcpSetupProposal(
                configured.Name,
                normalizedAction,
                "oauth_not_configured",
                CanApply: false,
                displayName,
                "This HTTP MCP server has no OAuth configuration. Add its reviewed OAuth settings in Settings > MCP first.",
                setupInstructions),
            _ => new AgentMcpSetupProposal(
                configured!.Name,
                normalizedAction,
                "ready",
                CanApply: true,
                displayName,
                $"Enable {configured.Name} if needed, then start its configured OAuth flow after the current turn is idle.",
                setupInstructions),
        };
    }

    public async Task<AgentMcpRuntimeSettings> GetMcpRuntimeAsync(
        CancellationToken cancellationToken = default)
    {
        var snapshot = await LoadAsync(cancellationToken).ConfigureAwait(false);
        var configured = snapshot.Resolve("mcp.auto_reload_on_config_change");
        var enabled = configured is null || IsTrue(configured);
        return new AgentMcpRuntimeSettings(
            enabled,
            enabled
                ? "Changes to mcp_servers are applied automatically once every active Session is idle."
                : "Automatic reload is disabled. Use Reload MCP to apply configuration changes manually.");
    }

    public async Task<AgentMcpRuntimeSettings> SaveMcpAutoReloadAsync(
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        await WithWriteLockAsync(
            () => _config.SetAsync(
                "mcp.auto_reload_on_config_change",
                enabled,
                cancellationToken),
            cancellationToken).ConfigureAwait(false);
        PublishConfigurationChanged("mcp.auto_reload_on_config_change");
        return await GetMcpRuntimeAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<AgentMcpReloadSettings> ReloadMcpAsync(CancellationToken cancellationToken = default)
    {
        var loaded = await new McpConfigurationLoader(_home)
            .LoadWithDiagnosticsAsync(cancellationToken)
            .ConfigureAwait(false);
        var serverCount = loaded.Servers.Count;
        if (_host?.IsReady != true)
        {
            var errors = loaded.Errors
                .Select(pair => $"{pair.Key}: {pair.Value}")
                .ToArray();
            return new AgentMcpReloadSettings(
                serverCount,
                0,
                errors,
                errors.Length == 0
                    ? "Configuration reloaded and validated. Start the Agent engine to connect servers."
                    : $"Loaded {serverCount} valid server(s); {errors.Length} invalid definition(s) were skipped.");
        }

        var result = await _host.ReloadMcpAsync(cancellationToken).ConfigureAwait(false);
        return new AgentMcpReloadSettings(
            serverCount,
            result.RegisteredTools.Count,
            result.Errors.Select(pair => $"{pair.Key}: {pair.Value}").ToArray(),
            result.Errors.Count == 0
                ? $"Reloaded {serverCount} server(s) and registered {result.RegisteredTools.Count} tool(s)."
                : $"Reloaded with {result.Errors.Count} server error(s).");
    }

    public async Task<AgentContextSettings> GetContextAsync(CancellationToken cancellationToken = default)
    {
        var options = ContextOptions.FromConfiguration(await LoadAsync(cancellationToken).ConfigureAwait(false));
        return new AgentContextSettings(
            options.ContextLength,
            options.ThresholdPercent,
            options.Enabled,
            $"Compression starts at the effective model threshold"
            + (options.ThresholdTokensCap is { } cap
                ? $" or absolute cap {cap:N0} tokens, whichever comes first"
                : string.Empty)
            + $"; target ratio {options.SummaryTargetRatio:P0}, protecting {options.ProtectFirstN} first and {options.ProtectLastN} last messages.");
    }

    public async Task<AgentContextSettings> SaveContextAsync(
        int contextLength,
        double compressionThreshold,
        CancellationToken cancellationToken = default)
    {
        if (contextLength < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(contextLength));
        }

        _ = new ContextOptions
        {
            ContextLength = contextLength == 0
                ? ModelMetadataCatalog.DefaultFallbackContext
                : contextLength,
            ThresholdPercent = compressionThreshold,
        }.Validate();
        await WithWriteLockAsync(async () =>
        {
            if (contextLength == 0)
            {
                await _config.RemoveConfigValueAsync("model_context_length", cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await _config.SetAsync("model_context_length", contextLength, cancellationToken).ConfigureAwait(false);
            }
            await _config.RemoveConfigValueAsync("model.context_length", cancellationToken).ConfigureAwait(false);
            await _config.SetAsync("compression.threshold", compressionThreshold, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
        return await GetContextAsync(cancellationToken).ConfigureAwait(false);
    }

    private string MemoryPendingDirectory => Path.Combine(_home.Directory, "pending", "memory");

    private Task<AgentConfigSnapshot> LoadAsync(CancellationToken cancellationToken)
        => AgentConfigSnapshot.LoadAsync(_home, cancellationToken: cancellationToken);

    private SkillLibrary CreateSkillLibrary()
        => new(
            _home.Directory,
            new SkillLibraryOptions
            {
                ProjectDirectory = _projectDirectory?.Invoke(),
                SeedBundledSkills = false,
            });

    private static AgentProjectSkillTrustSettings ToProjectSkillTrustSettings(
        ProjectSkillDiscoverySnapshot discovery)
        => new(
            discovery.RequestedDirectory ?? string.Empty,
            discovery.ProjectRoot,
            discovery.DiscoveryEnabled,
            discovery.IsTrusted,
            discovery.SkillCount,
            discovery.SkillCountIsLimited,
            discovery.SkillDirectories);

    private static AgentCronSettings ToCronSettings(
        CronJob job,
        CronExecutionRecord? execution = null)
        => new(
            job.Id,
            job.Name,
            job.Prompt,
            job.Schedule.Display,
            job.Enabled,
            execution?.Status is CronExecutionStatus.Claimed
                or CronExecutionStatus.Running
                or CronExecutionStatus.Unknown
                    ? CronExecutionLedger.StatusName(execution.Status)
                    : job.State,
            job.NextRunAt?.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) ?? "—",
            execution is null
                ? job.LastStatus ?? "—"
                : $"{CronExecutionLedger.StatusName(execution.Status)} · " +
                  $"{(execution.FinishedAt ?? execution.StartedAt ?? execution.ClaimedAt).ToLocalTime():g}",
            job.LastFireError is null
                ? string.Empty
                : $"Missed scheduled fire · {job.LastFireError.At.ToLocalTime():g} · " +
                  job.LastFireError.Detail);

    private async Task WritePendingAsync(AgentMemoryPendingWrite record, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(MemoryPendingDirectory);
        var path = Path.Combine(MemoryPendingDirectory, record.Id + ".json");
        var temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(
                temporary,
                JsonSerializer.Serialize(record, PendingJsonOptions),
                new UTF8Encoding(false),
                cancellationToken).ConfigureAwait(false);
            File.Move(temporary, path, overwrite: false);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    private async Task WithWriteLockAsync(Func<Task> action, CancellationToken cancellationToken)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _home.EnsureDirectoryStructure();
            await action().ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task<T> WithWriteLockAsync<T>(Func<Task<T>> action, CancellationToken cancellationToken)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _home.EnsureDirectoryStructure();
            return await action().ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private static string Text(object? value)
        => Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim() ?? string.Empty;

    private static bool HasUsableProviderEndpoint(
        ProviderDefinition definition,
        AgentConfigSnapshot snapshot)
    {
        var configuredProvider = Text(snapshot.Resolve("model.provider"));
        var isConfiguredProvider = string.Equals(
            ProviderCatalog.Normalize(configuredProvider),
            definition.Id,
            StringComparison.OrdinalIgnoreCase);
        var configuredBaseUrl = isConfiguredProvider
            ? Text(snapshot.Resolve("model.base_url"))
            : string.Empty;
        if (configuredBaseUrl.Length > 0)
        {
            return IsAbsoluteHttpEndpoint(configuredBaseUrl);
        }

        if (string.Equals(definition.Id, "custom", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var environmentBaseUrl = definition.BaseUrlEnvironmentVariable.Length > 0
            ? Text(snapshot.Environment.GetValueOrDefault(definition.BaseUrlEnvironmentVariable))
            : string.Empty;
        return environmentBaseUrl.Length > 0
            ? IsAbsoluteHttpEndpoint(environmentBaseUrl)
            : IsAbsoluteHttpEndpoint(definition.BaseUrl);
    }

    private static string ProviderDestinationPreview(
        ProviderDefinition definition,
        AgentConfigSnapshot snapshot)
    {
        var configuredProvider = Text(snapshot.Resolve("model.provider"));
        var candidate = string.Equals(
                ProviderCatalog.Normalize(configuredProvider),
                definition.Id,
                StringComparison.OrdinalIgnoreCase)
            ? Text(snapshot.Resolve("model.base_url"))
            : string.Empty;
        if (candidate.Length == 0 && definition.BaseUrlEnvironmentVariable.Length > 0)
        {
            candidate = Text(snapshot.Environment.GetValueOrDefault(definition.BaseUrlEnvironmentVariable));
        }
        if (candidate.Length == 0)
        {
            candidate = definition.BaseUrl;
        }
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https"))
        {
            return "No network destination configured";
        }
        var port = uri.IsDefaultPort ? uri.Scheme == "https" ? 443 : 80 : uri.Port;
        return $"{uri.Scheme}://{uri.IdnHost}:{port} · path/query hidden";
    }

    private static string SecretSourceLabel(string? source)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return "No secret source";
        }
        if (source.StartsWith("environment", StringComparison.OrdinalIgnoreCase))
        {
            return "Environment legacy source · migration recommended";
        }
        if (source.StartsWith("auth.json", StringComparison.OrdinalIgnoreCase))
        {
            return "Legacy auth store · migration recommended";
        }
        if (source.StartsWith("external", StringComparison.OrdinalIgnoreCase))
        {
            return "External provider store · read-only";
        }
        return "Configured secret source · value hidden";
    }

    private static bool IsAbsoluteHttpEndpoint(string? value)
        => Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri)
           && uri.Scheme is "http" or "https";

    private static bool IsTrue(object? value)
        => value is bool flag
           ? flag
           : bool.TryParse(Text(value), out var parsed) && parsed;

    private static string NormalizeReasoningEffort(string? value)
    {
        var effort = value?.Trim().ToLowerInvariant() ?? "auto";
        if (!ReasoningEfforts.Contains(effort, StringComparer.Ordinal))
        {
            throw new ArgumentException(
                "Reasoning effort must be auto, none, minimal, low, medium, high, xhigh, max, or ultra.",
                nameof(value));
        }

        return effort;
    }

    private static IReadOnlyList<string> Strings(object? value)
    {
        if (value is string single)
        {
            return string.IsNullOrWhiteSpace(single) ? [] : [single.Trim()];
        }

        return value is IEnumerable values
            ? values.Cast<object?>()
                .Select(Text)
                .Where(item => item.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToArray()
            : [];
    }

    private static string Mask(string value)
    {
        return value.Length <= 4 ? "••••••••" : $"••••••••{value[^4..]}";
    }

    private static string Usage(string content, int limit)
    {
        var count = content.EnumerateRunes().Count();
        return $"{count.ToString("N0", CultureInfo.CurrentCulture)} / {limit.ToString("N0", CultureInfo.CurrentCulture)} chars";
    }

    private static async Task<string> ReadTextSafeAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return string.Empty;
        }

        try
        {
            return await File.ReadAllTextAsync(path, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        }
        catch (IOException)
        {
            return string.Empty;
        }
        catch (UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    [GeneratedRegex("^[0-9a-f]{8}$", RegexOptions.CultureInvariant)]
    private static partial Regex PendingIdPattern();

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex McpServerNamePattern();
}
