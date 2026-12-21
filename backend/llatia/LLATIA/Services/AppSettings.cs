using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using LLATIA.Core.Api;
using LLATIA.Core.Configuration;
using LLATIA.Core.Permissions;
using LLATIA.Services.Media;

namespace LLATIA.Services
{
    public sealed class AppSettings
    {

        public event Action? Changed;

        public event Action? LocalApiSettingsChanged;

        public event Action? PermissionsChanged;

        public event Action? BrowserSettingsChanged;


        public void RaiseLocalApiSettingsChanged() => LocalApiSettingsChanged?.Invoke();

        public void RaiseBrowserSettingsChanged() => BrowserSettingsChanged?.Invoke();

        private bool _allowWebSearch;
        public bool AllowWebSearch { get => _allowWebSearch; set => Set(ref _allowWebSearch, value); }

        private bool _allowRag = true;
        public bool AllowRag { get => _allowRag; set => Set(ref _allowRag, value); }

        private bool _shareMemoryAcrossPersonas;
        public bool ShareMemoryAcrossPersonas { get => _shareMemoryAcrossPersonas; set => Set(ref _shareMemoryAcrossPersonas, value); }

        private string _apiBaseUrl = "https://api.openai.com/v1";
        public string ApiBaseUrl { get => _apiBaseUrl; set => Set(ref _apiBaseUrl, value ?? string.Empty); }

        private string _modelName = "gpt-4o-mini";
        public string ModelName { get => _modelName; set => Set(ref _modelName, value ?? string.Empty); }

        private double _vramBudgetGb;
        public double VramBudgetGb { get => _vramBudgetGb; set => Set(ref _vramBudgetGb, value); }

        private string _agentResourceProfile = "balanced";
        public string AgentResourceProfile
        {
            get => _agentResourceProfile;
            set => Set(ref _agentResourceProfile, NormalizeChoice(
                value,
                "balanced",
                "performance",
                "balanced",
                "eco",
                "quiet"));
        }

        private bool _deferBackgroundAgentWorkOnBattery = true;
        public bool DeferBackgroundAgentWorkOnBattery
        {
            get => _deferBackgroundAgentWorkOnBattery;
            set => Set(ref _deferBackgroundAgentWorkOnBattery, value);
        }

        private bool _resumeBackgroundAgentWorkWhenIdle = true;
        public bool ResumeBackgroundAgentWorkWhenIdle
        {
            get => _resumeBackgroundAgentWorkWhenIdle;
            set => Set(ref _resumeBackgroundAgentWorkWhenIdle, value);
        }

        private bool _enableLocalApi;
        public bool EnableLocalApi
        {
            get => _enableLocalApi;
            set { if (Set(ref _enableLocalApi, value)) LocalApiSettingsChanged?.Invoke(); }
        }

        private int _localApiPort = 1234;
        public int LocalApiPort
        {
            get => _localApiPort;
            set { if (Set(ref _localApiPort, value)) LocalApiSettingsChanged?.Invoke(); }
        }

        private string? _localApiKey;
        private System.Text.Json.JsonElement? _companionBackendModel;

        public System.Text.Json.JsonElement? CompanionBackendModel
        {
            get => _companionBackendModel;
            set => Set(ref _companionBackendModel, value);
        }
        public string? LocalApiKey
        {
            get => _localApiKey;
            set
            {
                LLATIA.Trust.SecretRedactor.RememberKnownSecret(value);
                Set(ref _localApiKey, value);
            }
        }

        public bool HasUsableLocalApiKey(ILocalApiSecurityGateway? gateway) =>
            gateway?.UsesGatewayKeys == true ? gateway.HasActiveKey : !string.IsNullOrWhiteSpace(_localApiKey);

        private bool _localApiAllowlistMode;
        public bool LocalApiAllowlistMode { get => _localApiAllowlistMode; set => Set(ref _localApiAllowlistMode, value); }

        private bool _localApiAllowNonLoopback;
        public bool LocalApiAllowNonLoopback { get => _localApiAllowNonLoopback; set => Set(ref _localApiAllowNonLoopback, value); }

        private string? _localApiCorsOrigins;
        public string? LocalApiCorsOrigins { get => _localApiCorsOrigins; set => Set(ref _localApiCorsOrigins, value); }

        private string _modelRepositoryPath =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "LLATIA", "Models");
        public string ModelRepositoryPath
        {
            get => _modelRepositoryPath;
            set => Set(ref _modelRepositoryPath, string.IsNullOrWhiteSpace(value) ? _modelRepositoryPath : value);
        }

        private string? _embeddingModelPath;
        public string? EmbeddingModelPath
        {
            get => _embeddingModelPath;
            set => Set(ref _embeddingModelPath, string.IsNullOrWhiteSpace(value) ? null : value);
        }

        private string? _agenticWorkspaceRoot;
        public string? AgenticWorkspaceRoot
        {
            get => _agenticWorkspaceRoot;
            set => Set(ref _agenticWorkspaceRoot, string.IsNullOrWhiteSpace(value) ? null : value);
        }

        private string _agentGatewayMode = "local";
        public string AgentGatewayMode
        {
            get => _agentGatewayMode;
            set => Set(ref _agentGatewayMode, NormalizeGatewayMode(value));
        }
        private string _agentGatewayRemoteUrl = "";
        public string AgentGatewayRemoteUrl { get => _agentGatewayRemoteUrl; set => Set(ref _agentGatewayRemoteUrl, value?.Trim() ?? ""); }
        private string _agentGatewayAuthMode = "token";
        public string AgentGatewayAuthMode
        {
            get => _agentGatewayAuthMode;
            set => Set(ref _agentGatewayAuthMode, NormalizeChoice(value, "token", "token", "oauth"));
        }
        private string _agentGatewayToken = "";
        public string AgentGatewayToken { get => _agentGatewayToken; set => Set(ref _agentGatewayToken, value?.Trim() ?? ""); }

        private string _modelLoadMode = "AutoFallback";
        public string ModelLoadMode { get => _modelLoadMode; set => Set(ref _modelLoadMode, string.IsNullOrWhiteSpace(value) ? "AutoFallback" : value); }

        private bool _allowCpuFallback = true;
        public bool AllowCpuFallback { get => _allowCpuFallback; set => Set(ref _allowCpuFallback, value); }

        private string _loraFailurePolicy = "FailWholeLoad";
        public string LoraFailurePolicy { get => _loraFailurePolicy; set => Set(ref _loraFailurePolicy, string.IsNullOrWhiteSpace(value) ? "FailWholeLoad" : value); }

        private bool _queryPlannerEnabled = true;
        public bool QueryPlannerEnabled { get => _queryPlannerEnabled; set => Set(ref _queryPlannerEnabled, value); }

        private bool _rerankerEnabled = true;
        public bool RerankerEnabled { get => _rerankerEnabled; set => Set(ref _rerankerEnabled, value); }

        private string _uiLanguage = "Auto";
        public string UiLanguage { get => _uiLanguage; set => Set(ref _uiLanguage, string.IsNullOrWhiteSpace(value) ? "Auto" : value); }

        private bool _reducedMotion;
        public bool ReducedMotion { get => _reducedMotion; set => Set(ref _reducedMotion, value); }

        private bool _piiAskBeforeSensitiveMemory = true;
        public bool PiiAskBeforeSensitiveMemory { get => _piiAskBeforeSensitiveMemory; set => Set(ref _piiAskBeforeSensitiveMemory, value); }

        private bool _piiRedactLocalPaths = true;
        public bool PiiRedactLocalPaths { get => _piiRedactLocalPaths; set => Set(ref _piiRedactLocalPaths, value); }

        private bool _enableAgentLearning = true;
        public bool EnableAgentLearning { get => _enableAgentLearning; set => Set(ref _enableAgentLearning, value); }

        private bool _agentLearningAskFirst;
        public bool AgentLearningAskFirst { get => _agentLearningAskFirst; set => Set(ref _agentLearningAskFirst, value); }

        private bool _agentLearningAutoApplyMemory = true;
        public bool AgentLearningAutoApplyMemory { get => _agentLearningAutoApplyMemory; set => Set(ref _agentLearningAutoApplyMemory, value); }

        private string _promptTemplateOverride = "Auto";
        public string PromptTemplateOverride { get => _promptTemplateOverride; set => Set(ref _promptTemplateOverride, string.IsNullOrWhiteSpace(value) ? "Auto" : value); }

        private bool _developerMode;
        public bool DeveloperMode { get => _developerMode; set => Set(ref _developerMode, value); }

        private bool _telemetryExternalExporterEnabled;
        public bool TelemetryExternalExporterEnabled
        {
            get => false;
            set
            {
                if (_telemetryExternalExporterEnabled)
                {
                    Set(ref _telemetryExternalExporterEnabled, false);
                }
            }
        }

        private bool _telemetryEnterpriseAuditEnabled;
        public bool TelemetryEnterpriseAuditEnabled
        {
            get => _telemetryEnterpriseAuditEnabled;
            set => Set(ref _telemetryEnterpriseAuditEnabled, value);
        }

        private bool _telemetryProductAnalyticsEnabled;
        public bool TelemetryProductAnalyticsEnabled
        {
            get => _telemetryProductAnalyticsEnabled;
            set => Set(ref _telemetryProductAnalyticsEnabled, value);
        }

        private ToolPermissionProfile _permissionProfile = ToolPermissionProfile.WorkspaceRead;
        public ToolPermissionProfile PermissionProfile
        {
            get => _permissionProfile;
            set { if (Set(ref _permissionProfile, value)) PermissionsChanged?.Invoke(); }
        }

        private bool _permissionApprovalsEnabled = true;
        public bool PermissionApprovalsEnabled
        {
            get => _permissionApprovalsEnabled;
            set { if (Set(ref _permissionApprovalsEnabled, value)) PermissionsChanged?.Invoke(); }
        }

        private bool _enableSkills = true;
        public bool EnableSkills { get => _enableSkills; set => Set(ref _enableSkills, value); }

        private readonly List<string> _disabledSkillIds = new();
        public IReadOnlyList<string> DisabledSkillIds => _disabledSkillIds;

        public void SetSkillEnabled(string id, bool enabled)
        {
            if (string.IsNullOrWhiteSpace(id)) return;
            var key = id.Trim();
            var has = _disabledSkillIds.Exists(x => string.Equals(x, key, StringComparison.OrdinalIgnoreCase));
            if (enabled && has) { _disabledSkillIds.RemoveAll(x => string.Equals(x, key, StringComparison.OrdinalIgnoreCase)); Changed?.Invoke(); }
            else if (!enabled && !has) { _disabledSkillIds.Add(key); Changed?.Invoke(); }
        }

        private bool _browserAutomationEnabled;
        public bool BrowserAutomationEnabled { get => _browserAutomationEnabled; set { if (Set(ref _browserAutomationEnabled, value)) BrowserSettingsChanged?.Invoke(); } }

        private bool _browserAllowLocalhost = true;
        public bool BrowserAllowLocalhost { get => _browserAllowLocalhost; set { if (Set(ref _browserAllowLocalhost, value)) BrowserSettingsChanged?.Invoke(); } }

        private bool _browserAllowFilePreviews = true;
        public bool BrowserAllowFilePreviews { get => _browserAllowFilePreviews; set { if (Set(ref _browserAllowFilePreviews, value)) BrowserSettingsChanged?.Invoke(); } }

        private bool _browserAllowPublicWeb;
        public bool BrowserAllowPublicWeb { get => _browserAllowPublicWeb; set { if (Set(ref _browserAllowPublicWeb, value)) BrowserSettingsChanged?.Invoke(); } }

        private int _browserMaxSessions = 2;
        public int BrowserMaxSessions { get => _browserMaxSessions; set { if (Set(ref _browserMaxSessions, Math.Clamp(value, 1, 8))) BrowserSettingsChanged?.Invoke(); } }

        private string _browserAllowedDomains = string.Empty;
        public string BrowserAllowedDomains { get => _browserAllowedDomains; set { if (Set(ref _browserAllowedDomains, value ?? string.Empty)) BrowserSettingsChanged?.Invoke(); } }

        private string _browserBlockedDomains = string.Empty;
        public string BrowserBlockedDomains { get => _browserBlockedDomains; set { if (Set(ref _browserBlockedDomains, value ?? string.Empty)) BrowserSettingsChanged?.Invoke(); } }

        private string _browserDriverMode = "TextDomOnly";
        public string BrowserDriverMode { get => _browserDriverMode; set { if (Set(ref _browserDriverMode, value ?? "TextDomOnly")) BrowserSettingsChanged?.Invoke(); } }

        private bool _interactivePriorityEnabled = true;
        public bool InteractivePriorityEnabled { get => _interactivePriorityEnabled; set => Set(ref _interactivePriorityEnabled, value); }

        private bool _subagentsEnabled;
        public bool SubagentsEnabled { get => _subagentsEnabled; set => Set(ref _subagentsEnabled, value); }

        private int _maxConcurrentSubagents = 1;
        public int MaxConcurrentSubagents { get => _maxConcurrentSubagents; set => Set(ref _maxConcurrentSubagents, Math.Clamp(value, 1, 4)); }

        private readonly List<string> _disabledSubagentIds = new();
        public IReadOnlyList<string> DisabledSubagentIds => _disabledSubagentIds;

        public void SetSubagentEnabled(string id, bool enabled)
        {
            if (string.IsNullOrWhiteSpace(id)) return;
            var key = id.Trim();
            var has = _disabledSubagentIds.Exists(x => string.Equals(x, key, StringComparison.OrdinalIgnoreCase));
            if (enabled && has) { _disabledSubagentIds.RemoveAll(x => string.Equals(x, key, StringComparison.OrdinalIgnoreCase)); Changed?.Invoke(); }
            else if (!enabled && !has) { _disabledSubagentIds.Add(key); Changed?.Invoke(); }
        }

        private readonly List<MediaServiceDefinition> _mediaServices = MediaServiceDefaults.CreateManifest();

        public IReadOnlyList<MediaServiceDefinition> MediaServices => _mediaServices;

        public void ReplaceMediaServices(IEnumerable<MediaServiceDefinition> definitions)
        {
            ArgumentNullException.ThrowIfNull(definitions);
            var snapshot = definitions.Select(definition => definition?.Clone()
                ?? throw new ArgumentException("Media service definitions cannot contain null.", nameof(definitions)))
                .ToList();
            _mediaServices.Clear();
            _mediaServices.AddRange(snapshot);
            Changed?.Invoke();
        }


        private Dictionary<string, JsonElement>? _extensionData;

        public AppSettingsData ToData() => new()
        {
            SchemaVersion = ConfigurationSchemaVersion.Current.Value,
            ExtensionData = _extensionData,
            AllowWebSearch = _allowWebSearch,
            AllowRag = _allowRag,
            ShareMemoryAcrossPersonas = _shareMemoryAcrossPersonas,
            ApiBaseUrl = _apiBaseUrl,
            ModelName = _modelName,
            VramBudgetGb = _vramBudgetGb,
            AgentResourceProfile = _agentResourceProfile,
            DeferBackgroundAgentWorkOnBattery = _deferBackgroundAgentWorkOnBattery,
            ResumeBackgroundAgentWorkWhenIdle = _resumeBackgroundAgentWorkWhenIdle,
            EnableLocalApi = _enableLocalApi,
            LocalApiPort = _localApiPort,
            LocalApiKey = _localApiKey,
            CompanionBackendModel = _companionBackendModel,
            LocalApiAllowlistMode = _localApiAllowlistMode,
            LocalApiAllowNonLoopback = _localApiAllowNonLoopback,
            LocalApiCorsOrigins = _localApiCorsOrigins,
            ModelRepositoryPath = _modelRepositoryPath,
            EmbeddingModelPath = _embeddingModelPath,
            AgenticWorkspaceRoot = _agenticWorkspaceRoot,
            AgentGatewayMode = _agentGatewayMode,
            AgentGatewayRemoteUrl = _agentGatewayRemoteUrl,
            AgentGatewayAuthMode = _agentGatewayAuthMode,
            AgentGatewayToken = null,
            PromptTemplateOverride = _promptTemplateOverride,
            ModelLoadMode = _modelLoadMode,
            AllowCpuFallback = _allowCpuFallback,
            LoraFailurePolicy = _loraFailurePolicy,
            RerankerEnabled = _rerankerEnabled,
            QueryPlannerEnabled = _queryPlannerEnabled,
            UiLanguage = _uiLanguage,
            ReducedMotion = _reducedMotion,
            PiiAskBeforeSensitiveMemory = _piiAskBeforeSensitiveMemory,
            PiiRedactLocalPaths = _piiRedactLocalPaths,
            EnableAgentLearning = _enableAgentLearning,
            AgentLearningAskFirst = _agentLearningAskFirst,
            AgentLearningAutoApplyMemory = _agentLearningAutoApplyMemory,
            DeveloperMode = _developerMode,
            TelemetryExternalExporterEnabled = false,
            TelemetryEnterpriseAuditEnabled = _telemetryEnterpriseAuditEnabled,
            TelemetryProductAnalyticsEnabled = _telemetryProductAnalyticsEnabled,
            PermissionProfile = _permissionProfile.ToString(),
            PermissionApprovalsEnabled = _permissionApprovalsEnabled,
            EnableSkills = _enableSkills,
            DisabledSkillIds = new List<string>(_disabledSkillIds),
            BrowserAutomationEnabled = _browserAutomationEnabled,
            BrowserAllowLocalhost = _browserAllowLocalhost,
            BrowserAllowFilePreviews = _browserAllowFilePreviews,
            BrowserAllowPublicWeb = _browserAllowPublicWeb,
            BrowserMaxSessions = _browserMaxSessions,
            BrowserAllowedDomains = _browserAllowedDomains,
            BrowserBlockedDomains = _browserBlockedDomains,
            BrowserDriverMode = _browserDriverMode,
            InteractivePriorityEnabled = _interactivePriorityEnabled,
            SubagentsEnabled = _subagentsEnabled,
            MaxConcurrentSubagents = _maxConcurrentSubagents,
            DisabledSubagentIds = new List<string>(_disabledSubagentIds),
            MediaServices = _mediaServices.Select(definition => definition.Clone()).ToList(),
        };

        internal static readonly HashSet<string> RetiredSettings = new(StringComparer.OrdinalIgnoreCase)
        {
            "AuthApiBaseUrl", "BackendSocketBaseUrl", "BackendSocketChannel", "BackendSocketType",
            "BackendChatSyncEnabled", "BackendChatSyncThoughtProcess", "Endpoints",
            "RemoteControlEnabled", "RemoteControlServerUrl", "RemoteControlHostId", "RemoteControlHostName",
            "OverlayEnabled",
            "OverlayLockClickThrough",
            "OverlayAlwaysOnTop",
            "OverlayFontSize",
            "OverlayOpacity",
            "OverlayTextColor",
            "OverlayStrokeColor",
            "OverlayBackgroundColor",
            "OverlayMaxLines",
            "OverlayPositionX",
            "OverlayPositionY",
            "OverlayShowAssistantStreaming",
            "OverlayShowCompanionSpeech",
            "CompanionExecutablePath",
            "GameExecutablePath",
            "LaunchCompanionOnStartup",
            "EmbeddedCompanionStageEnabled",
            "EmbeddedCompanionFrameWidth",
            "EmbeddedCompanionFrameHeight",
            "EmbeddedCompanionFrameFps",
            "PetExecutablePath",
            "LaunchPetOnStartup",
            "MusicPlaylist",
            "MusicCurrentIndex",
            "MusicVolume",
        };

        internal static readonly HashSet<string> CredentialSettings = new(StringComparer.OrdinalIgnoreCase)
        {
            nameof(AppSettingsData.LocalApiKey), nameof(AppSettingsData.ProtectedLocalApiKey),
            nameof(AppSettingsData.AgentGatewayToken), nameof(AppSettingsData.ProtectedAgentGatewayToken),
        };

        public void ApplyData(AppSettingsData data)
        {
            if (data is null) return;
            _extensionData = data.ExtensionData?
                .Where(pair => !RetiredSettings.Contains(pair.Key) && !CredentialSettings.Contains(pair.Key))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            _allowWebSearch = data.AllowWebSearch;
            _allowRag = data.AllowRag;
            _shareMemoryAcrossPersonas = data.ShareMemoryAcrossPersonas;
            _apiBaseUrl = string.IsNullOrEmpty(data.ApiBaseUrl) ? _apiBaseUrl : data.ApiBaseUrl;
            _modelName = string.IsNullOrEmpty(data.ModelName) ? _modelName : data.ModelName;
            _vramBudgetGb = data.VramBudgetGb;
            _agentResourceProfile = NormalizeChoice(
                data.AgentResourceProfile,
                "balanced",
                "performance",
                "balanced",
                "eco",
                "quiet");
            _deferBackgroundAgentWorkOnBattery = data.DeferBackgroundAgentWorkOnBattery ?? true;
            _resumeBackgroundAgentWorkWhenIdle = data.ResumeBackgroundAgentWorkWhenIdle ?? true;
            _enableLocalApi = data.EnableLocalApi;
            _localApiPort = data.LocalApiPort is >= 1024 and <= 65535 ? data.LocalApiPort : _localApiPort;
            _localApiKey = data.LocalApiKey;
            _companionBackendModel = data.CompanionBackendModel;
            LLATIA.Trust.SecretRedactor.RememberKnownSecret(_localApiKey);
            _localApiAllowlistMode = data.LocalApiAllowlistMode;
            _localApiAllowNonLoopback = data.LocalApiAllowNonLoopback;
            _localApiCorsOrigins = data.LocalApiCorsOrigins;
            if (!string.IsNullOrWhiteSpace(data.ModelRepositoryPath)) _modelRepositoryPath = data.ModelRepositoryPath;
            _embeddingModelPath = string.IsNullOrWhiteSpace(data.EmbeddingModelPath) ? null : data.EmbeddingModelPath;
            _agenticWorkspaceRoot = string.IsNullOrWhiteSpace(data.AgenticWorkspaceRoot) ? null : data.AgenticWorkspaceRoot;
            _agentGatewayMode = NormalizeGatewayMode(data.AgentGatewayMode);
            _agentGatewayRemoteUrl = data.AgentGatewayRemoteUrl?.Trim() ?? "";
            _agentGatewayAuthMode = NormalizeChoice(data.AgentGatewayAuthMode, "token", "token", "oauth");
            _agentGatewayToken = data.AgentGatewayToken?.Trim() ?? "";
            _promptTemplateOverride = string.IsNullOrWhiteSpace(data.PromptTemplateOverride) ? "Auto" : data.PromptTemplateOverride;
            _modelLoadMode = string.IsNullOrWhiteSpace(data.ModelLoadMode) ? "AutoFallback" : data.ModelLoadMode;
            _allowCpuFallback = data.AllowCpuFallback;
            _loraFailurePolicy = string.IsNullOrWhiteSpace(data.LoraFailurePolicy) ? "FailWholeLoad" : data.LoraFailurePolicy;
            _rerankerEnabled = data.RerankerEnabled;
            _queryPlannerEnabled = data.QueryPlannerEnabled;
            _uiLanguage = string.IsNullOrWhiteSpace(data.UiLanguage) ? "Auto" : data.UiLanguage;
            _reducedMotion = data.ReducedMotion;
            _piiAskBeforeSensitiveMemory = data.PiiAskBeforeSensitiveMemory;
            _piiRedactLocalPaths = data.PiiRedactLocalPaths;
            _enableAgentLearning = data.EnableAgentLearning;
            _agentLearningAskFirst = data.AgentLearningAskFirst;
            _agentLearningAutoApplyMemory = data.AgentLearningAutoApplyMemory;
            _developerMode = data.DeveloperMode;
            _telemetryExternalExporterEnabled = false;
            _telemetryEnterpriseAuditEnabled = data.TelemetryEnterpriseAuditEnabled;
            _telemetryProductAnalyticsEnabled = data.TelemetryProductAnalyticsEnabled;
            _permissionProfile = Enum.TryParse<ToolPermissionProfile>(data.PermissionProfile, out var pp) ? pp : _permissionProfile;
            _permissionApprovalsEnabled = data.PermissionApprovalsEnabled;
            _enableSkills = data.EnableSkills;
            if (data.DisabledSkillIds is { Count: > 0 })
            {
                _disabledSkillIds.Clear();
                _disabledSkillIds.AddRange(data.DisabledSkillIds);
            }
            _browserAutomationEnabled = data.BrowserAutomationEnabled;
            _browserAllowLocalhost = data.BrowserAllowLocalhost;
            _browserAllowFilePreviews = data.BrowserAllowFilePreviews;
            _browserAllowPublicWeb = data.BrowserAllowPublicWeb;
            _browserMaxSessions = data.BrowserMaxSessions is >= 1 and <= 8 ? data.BrowserMaxSessions : _browserMaxSessions;
            _browserAllowedDomains = data.BrowserAllowedDomains ?? string.Empty;
            _browserBlockedDomains = data.BrowserBlockedDomains ?? string.Empty;
            _browserDriverMode = string.IsNullOrWhiteSpace(data.BrowserDriverMode) ? "TextDomOnly" : data.BrowserDriverMode;
            _interactivePriorityEnabled = data.InteractivePriorityEnabled;
            _subagentsEnabled = data.SubagentsEnabled;
            _maxConcurrentSubagents = data.MaxConcurrentSubagents is >= 1 and <= 4 ? data.MaxConcurrentSubagents : _maxConcurrentSubagents;
            if (data.DisabledSubagentIds is { Count: > 0 })
            {
                _disabledSubagentIds.Clear();
                _disabledSubagentIds.AddRange(data.DisabledSubagentIds);
            }
            if (data.MediaServices is { Count: > 0 })
            {
                _mediaServices.Clear();
                _mediaServices.AddRange(data.MediaServices.Select(definition => definition.Clone()));
                foreach (var builtIn in MediaServiceDefaults.CreateManifest())
                {
                    if (_mediaServices.Any(existing => string.Equals(
                            existing.Id,
                            builtIn.Id,
                            StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }
                    _mediaServices.Add(builtIn.Clone());
                }
            }
        }

        private bool Set<T>(ref T field, T value)
        {
            if (EqualityComparer<T>.Default.Equals(field, value)) return false;
            field = value;
            Changed?.Invoke();
            return true;
        }

        private static string NormalizeGatewayMode(string? value)
            => NormalizeChoice(value, "local", "local", "remote", "cloud") == "local" ? "local" : "remote";

        private static string NormalizeChoice(string? value, string fallback, params string[] allowed)
        {
            var text = value?.Trim().ToLowerInvariant();
            return text is not null && allowed.Contains(text, StringComparer.Ordinal) ? text : fallback;
        }
    }

    public sealed class AppSettingsData
    {
        public int SchemaVersion { get; set; }

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? ExtensionData { get; set; }

        public bool AllowWebSearch { get; set; }
        public bool AllowRag { get; set; } = true;
        public bool ShareMemoryAcrossPersonas { get; set; }
        public string ApiBaseUrl { get; set; } = "https://api.openai.com/v1";
        public string ModelName { get; set; } = "gpt-4o-mini";
        public double VramBudgetGb { get; set; }
        public string? AgentResourceProfile { get; set; } = "balanced";
        public bool? DeferBackgroundAgentWorkOnBattery { get; set; } = true;
        public bool? ResumeBackgroundAgentWorkWhenIdle { get; set; } = true;
        public bool EnableLocalApi { get; set; }
        public int LocalApiPort { get; set; } = 1234;
        public System.Text.Json.JsonElement? CompanionBackendModel { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? LocalApiKey { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ProtectedLocalApiKey { get; set; }
        public bool LocalApiAllowlistMode { get; set; }
        public bool LocalApiAllowNonLoopback { get; set; }
        public string? LocalApiCorsOrigins { get; set; }
        public string ModelRepositoryPath { get; set; } =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "LLATIA", "Models");
        public string? EmbeddingModelPath { get; set; }
        public string? AgenticWorkspaceRoot { get; set; }
        public string? AgentGatewayMode { get; set; } = "local";
        public string? AgentGatewayRemoteUrl { get; set; } = "";
        public string? AgentGatewayAuthMode { get; set; } = "token";
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? AgentGatewayToken { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ProtectedAgentGatewayToken { get; set; }
        public string? PromptTemplateOverride { get; set; } = "Auto";
        public string? ModelLoadMode { get; set; } = "AutoFallback";
        public bool AllowCpuFallback { get; set; } = true;
        public string? LoraFailurePolicy { get; set; } = "FailWholeLoad";
        public bool RerankerEnabled { get; set; } = true;
        public bool QueryPlannerEnabled { get; set; } = true;
        public string? UiLanguage { get; set; } = "Auto";
        public bool ReducedMotion { get; set; }
        public bool PiiAskBeforeSensitiveMemory { get; set; } = true;
        public bool PiiRedactLocalPaths { get; set; } = true;
        public bool EnableAgentLearning { get; set; } = true;
        public bool AgentLearningAskFirst { get; set; }
        public bool AgentLearningAutoApplyMemory { get; set; } = true;
        public bool DeveloperMode { get; set; }
        public bool TelemetryExternalExporterEnabled { get; set; }
        public bool TelemetryEnterpriseAuditEnabled { get; set; }
        public bool TelemetryProductAnalyticsEnabled { get; set; }
        public string PermissionProfile { get; set; } = nameof(Core.Permissions.ToolPermissionProfile.WorkspaceRead);
        public bool PermissionApprovalsEnabled { get; set; } = true;
        public bool EnableSkills { get; set; } = true;
        public List<string> DisabledSkillIds { get; set; } = new();
        public bool BrowserAutomationEnabled { get; set; }
        public bool BrowserAllowLocalhost { get; set; } = true;
        public bool BrowserAllowFilePreviews { get; set; } = true;
        public bool BrowserAllowPublicWeb { get; set; }
        public int BrowserMaxSessions { get; set; } = 2;
        public string BrowserAllowedDomains { get; set; } = string.Empty;
        public string BrowserBlockedDomains { get; set; } = string.Empty;
        public string BrowserDriverMode { get; set; } = "TextDomOnly";
        public bool InteractivePriorityEnabled { get; set; } = true;
        public bool SubagentsEnabled { get; set; }
        public int MaxConcurrentSubagents { get; set; } = 1;
        public List<string> DisabledSubagentIds { get; set; } = new();
        public List<MediaServiceDefinition> MediaServices { get; set; } = MediaServiceDefaults.CreateManifest();
    }
}
