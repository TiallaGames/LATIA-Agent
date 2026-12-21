using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using LLATIA.Core.Configuration;
using LLATIA.Core.Events;

namespace LLATIA.Services.Configuration
{
    public sealed class ConfigurationReloadService : IConfigurationReloadService
    {
        private sealed record KeyClass(
            ConfigurationReloadScope Scope,
            ConfigurationReloadRequirement Requirement,
            ConfigurationChangeRisk Risk,
            string[] Affected,
            string UserMessage,
            bool IsSecret = false,
            bool PermissionReview = false);

        private readonly AppSettings _settings;
        private readonly ConfigurationReloadPolicy _policy;
        private readonly IDomainEventBus? _bus;
        private readonly Func<Core.Validation.ConfigurationValidationReport?>? _latestValidation;
        private readonly object _gate = new();
        private readonly List<ConfigurationChangeImpact> _history = new();
        private readonly Dictionary<string, ConfigurationReloadRequirement> _pending = new(StringComparer.Ordinal);
        private Dictionary<string, string> _baseline = new(StringComparer.Ordinal);
        private DateTimeOffset _pendingSince = DateTimeOffset.UtcNow;
        private Timer? _debounce;
        private bool _started;

        public ConfigurationReloadService(AppSettings settings, ConfigurationReloadPolicy? policy = null,
            IDomainEventBus? bus = null, Func<Core.Validation.ConfigurationValidationReport?>? latestValidation = null)
        {
            _settings = settings;
            _policy = policy ?? new ConfigurationReloadPolicy();
            _bus = bus;
            _latestValidation = latestValidation;
        }

        public event Action? Changed;

        public IReadOnlyList<ConfigurationChangeImpact> RecentChanges
        {
            get { lock (_gate) return _history.ToList(); }
        }

        public ConfigurationRestartRequirement PendingRestart
        {
            get
            {
                lock (_gate)
                {
                    var worst = ConfigurationReloadRequirement.Immediate;
                    foreach (var r in _pending.Values) if (Rank(r) > Rank(worst)) worst = r;
                    return new ConfigurationRestartRequirement(_pending.Keys.OrderBy(k => k).ToList(), worst, _pendingSince);
                }
            }
        }

        public void Start()
        {
            lock (_gate)
            {
                if (_started) return;
                _started = true;
                _baseline = Flatten(_settings);
            }
            _settings.Changed += OnSettingsChanged;
        }

        public ConfigurationReloadRequirement Classify(string key) =>
            Registry.TryGetValue(key, out var cls) ? cls.Requirement
            : Core.Configuration.AgentReloadCatalog.Find(key) is { } agent ? agent.Requirement
            : _policy.UnknownKeyDefault;


        private void OnSettingsChanged()
        {
            lock (_gate)
            {
                _debounce?.Dispose();
                _debounce = new Timer(_ => ProcessChanges(), null, _policy.ChangeDebounce, Timeout.InfiniteTimeSpan);
            }
        }

        private void ProcessChanges()
        {
            try
            {
                Dictionary<string, string> current;
                Dictionary<string, string> previous;
                lock (_gate) { previous = _baseline; current = Flatten(_settings); _baseline = current; }

                var changes = new List<ConfigurationSettingChange>();
                foreach (var (key, newValue) in current)
                {
                    previous.TryGetValue(key, out var oldValue);
                    if (string.Equals(oldValue, newValue, StringComparison.Ordinal)) continue;
                    changes.Add(Describe(key, oldValue ?? "(unset)", newValue));
                }
                if (changes.Count == 0) return;

                Publish(new ConfigurationReloadStarted(changes.Count));

                var worst = ConfigurationReloadRequirement.Immediate;
                var affected = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
                var review = false;
                var appliedLive = new List<string>();
                var pendingNow = new List<string>();
                foreach (var c in changes)
                {
                    if (Rank(c.Requirement) > Rank(worst)) worst = c.Requirement;
                    foreach (var s in c.AffectedServices) affected.Add(s);
                    if (c.Requirement == ConfigurationReloadRequirement.RequiresPermissionReview) review = true;

                    if (c.Requirement is ConfigurationReloadRequirement.Immediate or ConfigurationReloadRequirement.RequiresPermissionReview
                        || (c.Requirement == ConfigurationReloadRequirement.RequiresApiRestart))
                        appliedLive.Add(c.Key);
                    else
                    {
                        pendingNow.Add(c.Key);
                        lock (_gate)
                        {
                            if (_pending.Count == 0) _pendingSince = DateTimeOffset.UtcNow;
                            _pending[c.Key] = c.Requirement;
                        }
                        Publish(new ConfigurationRestartRequired(c.Key, c.Requirement) { Severity = DomainEventSeverity.Warning });
                    }
                    if (c.Requirement == ConfigurationReloadRequirement.RequiresPermissionReview)
                        Publish(new ConfigurationPermissionReviewRequired(c.Key) { Severity = DomainEventSeverity.Warning });
                }

                var needsRestart = worst is ConfigurationReloadRequirement.RequiresAppRestart or ConfigurationReloadRequirement.NotReloadable;
                var impact = new ConfigurationChangeImpact(
                    new ConfigurationChangeSet(Guid.NewGuid().ToString("N")[..8], DateTimeOffset.UtcNow, changes),
                    worst, affected.ToList(), review, needsRestart,
                    PlainSummary(changes.Count, worst, review));

                lock (_gate)
                {
                    _history.Insert(0, impact);
                    if (_history.Count > _policy.MaxHistory) _history.RemoveAt(_history.Count - 1);
                }

                Publish(new ConfigurationChangeDetected(changes.Count, worst)
                { Severity = needsRestart ? DomainEventSeverity.Warning : DomainEventSeverity.Info });
                Publish(new ConfigurationReloadCompleted(appliedLive.Count, pendingNow.Count));

                var agentChanges = changes.Where(c =>
                    Core.Configuration.AgentReloadCatalog.TouchesAgentModule(c.AffectedServices)).ToList();
                if (agentChanges.Count > 0)
                {
                    var agentWorst = ConfigurationReloadRequirement.Immediate;
                    foreach (var c in agentChanges) if (Rank(c.Requirement) > Rank(agentWorst)) agentWorst = c.Requirement;

                    Publish(new AgentConfigReloadStarted(agentChanges.Count));
                    Publish(new AgentConfigChangeDetected(agentChanges.Count, agentWorst));
                    foreach (var c in agentChanges)
                    {
                        if (c.Requirement == ConfigurationReloadRequirement.RequiresPermissionReview)
                            Publish(new AgentConfigPermissionReviewRequired(c.Key) { Severity = DomainEventSeverity.Warning });
                        else if (c.Requirement != ConfigurationReloadRequirement.Immediate
                                 && c.Requirement != ConfigurationReloadRequirement.RequiresApiRestart)
                            Publish(new AgentConfigRestartRequired(c.Key, c.Requirement) { Severity = DomainEventSeverity.Warning });

                        if (c.Requirement == ConfigurationReloadRequirement.Immediate
                            && (c.Key == nameof(AppSettings.EnableSkills) || c.Key == nameof(AppSettings.SubagentsEnabled)))
                            Publish(new AgentCatalogRefreshed(
                                c.Key == nameof(AppSettings.EnableSkills) ? "skill" : "subagent", c.Key));
                    }
                    Publish(new AgentConfigReloadCompleted(
                        agentChanges.Count(c => c.Requirement is ConfigurationReloadRequirement.Immediate
                            or ConfigurationReloadRequirement.RequiresPermissionReview
                            or ConfigurationReloadRequirement.RequiresApiRestart),
                        agentChanges.Count(c => c.Requirement is not (ConfigurationReloadRequirement.Immediate
                            or ConfigurationReloadRequirement.RequiresPermissionReview
                            or ConfigurationReloadRequirement.RequiresApiRestart))));
                }

                try { Changed?.Invoke(); } catch { }
            }
            catch
            {
                Publish(new ConfigurationReloadFailed("change-detection") { Severity = DomainEventSeverity.Warning });
                Publish(new AgentConfigReloadFailed("change-detection") { Severity = DomainEventSeverity.Warning });
            }
        }

        private ConfigurationSettingChange Describe(string key, string oldValue, string newValue)
        {
            var cls = Registry.TryGetValue(key, out var known)
                ? known
                : Core.Configuration.AgentReloadCatalog.Find(key) is { } agent
                    ? new KeyClass(agent.Scope, agent.Requirement, agent.Risk, agent.Modules.ToArray(), agent.Message,
                        PermissionReview: agent.PermissionReview)
                    : new KeyClass(ConfigurationReloadScope.Other, _policy.UnknownKeyDefault, ConfigurationChangeRisk.Medium,
                        new[] { "Unknown" }, "This setting is not classified yet — assume an app restart is needed.");

            string Show(string v) => cls.IsSecret ? (v is "(unset)" or "" ? "(not set)" : "(set)") : Clip(v);

            string? validationNote = null;
            try
            {
                var report = _latestValidation?.Invoke();
                if (report is not null)
                    validationNote = report.Items.FirstOrDefault(i => string.Equals(i.SettingKey, key, StringComparison.Ordinal))?.Message;
            }
            catch {                     }

            var requirement = cls.PermissionReview ? ConfigurationReloadRequirement.RequiresPermissionReview : cls.Requirement;
            return new ConfigurationSettingChange(
                key, cls.Scope, Show(oldValue), Show(newValue), requirement,
                cls.Affected, cls.Risk, cls.UserMessage,
                DeveloperDetails: $"{key}: {Show(oldValue)} → {Show(newValue)} · {requirement} · affects {string.Join(", ", cls.Affected)}")
            { ValidationNote = validationNote };
        }

        private static string PlainSummary(int count, ConfigurationReloadRequirement worst, bool review)
        {
            var core = worst switch
            {
                ConfigurationReloadRequirement.Immediate => "This change takes effect now.",
                ConfigurationReloadRequirement.RequiresApiRestart => "Applied — the local API restarts itself automatically.",
                ConfigurationReloadRequirement.RequiresPermissionReview => "Applied — this expands what the companion may reach; permission prompts still apply.",
                ConfigurationReloadRequirement.RequiresReindex => "Saved — existing memory needs a re-embed to use it fully.",
                ConfigurationReloadRequirement.RequiresModelReload => "Saved — reload the model for it to take effect.",
                ConfigurationReloadRequirement.RequiresConnectorRestart => "Saved — restart the affected connector to apply.",
                ConfigurationReloadRequirement.RequiresServiceRestart => "Saved — takes effect on the next reconnect/restart of the affected service.",
                _ => "Saved — restart the app for this to take effect.",
            };
            return count == 1 ? core : $"{count} settings changed. {core}";
        }


        public IReadOnlyList<ReloadParticipantDescriptor> Participants { get; } = new List<ReloadParticipantDescriptor>
        {
            new("Local API server", new[] { nameof(AppSettings.EnableLocalApi), nameof(AppSettings.LocalApiPort), nameof(AppSettings.LocalApiKey) },
                HandledLive: true, "LocalApiSettingsChanged hook rebinds the server live; the key is read per request."),
            new("Tool permissions", new[] { nameof(AppSettings.PermissionProfile), nameof(AppSettings.PermissionApprovalsEnabled), nameof(AppSettings.AllowWebSearch) },
                HandledLive: true, "PermissionsChanged hook reconfigures the policy; the network gate is a live check."),
            new("Browser automation", new[] { nameof(AppSettings.BrowserAutomationEnabled), nameof(AppSettings.BrowserAllowLocalhost), nameof(AppSettings.BrowserAllowFilePreviews), nameof(AppSettings.BrowserAllowPublicWeb), nameof(AppSettings.BrowserMaxSessions), nameof(AppSettings.BrowserAllowedDomains), nameof(AppSettings.BrowserBlockedDomains), nameof(AppSettings.BrowserDriverMode) },
                HandledLive: true, "BrowserSettingsChanged hook re-applies the URL policy live."),
            new("Embeddings", new[] { nameof(AppSettings.EmbeddingModelPath) },
                HandledLive: false, "The provider reads the path on next load; existing vectors need a re-embed (Settings → Embeddings)."),
        };


        private static readonly IReadOnlyDictionary<string, KeyClass> Registry = new Dictionary<string, KeyClass>(StringComparer.Ordinal)
        {
            [nameof(AppSettings.DeveloperMode)] = new(ConfigurationReloadScope.Ui, ConfigurationReloadRequirement.Immediate, ConfigurationChangeRisk.Low, new[] { "Navigation", "SettingsView" }, "This change takes effect now."),


            [nameof(AppSettings.AllowWebSearch)] = new(ConfigurationReloadScope.Permissions, ConfigurationReloadRequirement.Immediate, ConfigurationChangeRisk.High, new[] { "PermissionService", "WebSearch" }, "Applied — the companion may now reach the web; permission prompts still apply.", PermissionReview: true),
            [nameof(AppSettings.BrowserAllowPublicWeb)] = new(ConfigurationReloadScope.Permissions, ConfigurationReloadRequirement.Immediate, ConfigurationChangeRisk.High, new[] { "BrowserAutomation" }, "Applied — public-web browsing allowed; URL policy + permissions still gate each action.", PermissionReview: true),
            [nameof(AppSettings.BrowserAutomationEnabled)] = new(ConfigurationReloadScope.Permissions, ConfigurationReloadRequirement.Immediate, ConfigurationChangeRisk.High, new[] { "BrowserAutomation" }, "Applied — browser automation enabled; every action stays permission-gated.", PermissionReview: true),
            [nameof(AppSettings.PermissionApprovalsEnabled)] = new(ConfigurationReloadScope.Permissions, ConfigurationReloadRequirement.Immediate, ConfigurationChangeRisk.High, new[] { "PermissionService" }, "Applied — approval prompting changed; the permission policy itself still applies.", PermissionReview: true),
            [nameof(AppSettings.PermissionProfile)] = new(ConfigurationReloadScope.Permissions, ConfigurationReloadRequirement.Immediate, ConfigurationChangeRisk.High, new[] { "PermissionService" }, "Applied — the permission profile changed for all future tool calls.", PermissionReview: true),
            [nameof(AppSettings.ApiBaseUrl)] = new(ConfigurationReloadScope.Network, ConfigurationReloadRequirement.Immediate, ConfigurationChangeRisk.High, new[] { "CloudEngine" }, "Applied — cloud endpoint changed; used on the next cloud call. Nothing is sent without the existing cloud policy.", PermissionReview: true),
            [nameof(AppSettings.ModelName)] = new(ConfigurationReloadScope.Network, ConfigurationReloadRequirement.Immediate, ConfigurationChangeRisk.Medium, new[] { "CloudEngine" }, "Applied — used on the next cloud call."),

            [nameof(AppSettings.EnableLocalApi)] = new(ConfigurationReloadScope.Network, ConfigurationReloadRequirement.RequiresApiRestart, ConfigurationChangeRisk.Medium, new[] { "OpenAiServer" }, "Applied — the local API restarts itself automatically."),
            [nameof(AppSettings.LocalApiPort)] = new(ConfigurationReloadScope.Network, ConfigurationReloadRequirement.RequiresApiRestart, ConfigurationChangeRisk.Medium, new[] { "OpenAiServer" }, "Applied — the local API rebinds to the new port automatically."),
            [nameof(AppSettings.LocalApiKey)] = new(ConfigurationReloadScope.Network, ConfigurationReloadRequirement.Immediate, ConfigurationChangeRisk.Medium, new[] { "OpenAiServer" }, "This change takes effect now (checked per request).", IsSecret: true),


            [nameof(AppSettings.VramBudgetGb)] = new(ConfigurationReloadScope.AiModel, ConfigurationReloadRequirement.Immediate, ConfigurationChangeRisk.Low, new[] { "VramShield" }, "This change takes effect now (checked at the next model load)."),
            [nameof(AppSettings.AgentResourceProfile)] = new(ConfigurationReloadScope.AiModel, ConfigurationReloadRequirement.Immediate, ConfigurationChangeRisk.Low, new[] { "AgentRouter", "SubagentScheduler", "LlamaEngine" }, "Applied immediately; running calls keep their current lease."),
            [nameof(AppSettings.DeferBackgroundAgentWorkOnBattery)] = new(ConfigurationReloadScope.AiModel, ConfigurationReloadRequirement.Immediate, ConfigurationChangeRisk.Low, new[] { "SubagentScheduler" }, "Applied immediately to queued and future background work."),
            [nameof(AppSettings.ResumeBackgroundAgentWorkWhenIdle)] = new(ConfigurationReloadScope.AiModel, ConfigurationReloadRequirement.Immediate, ConfigurationChangeRisk.Low, new[] { "SubagentScheduler" }, "Applied immediately to queued and future background work."),
            [nameof(AppSettings.ModelRepositoryPath)] = new(ConfigurationReloadScope.AiModel, ConfigurationReloadRequirement.RequiresAppRestart, ConfigurationChangeRisk.Medium, new[] { "ModelScanner" }, "Saved — restart the app so the model library watches the new folder."),

            [nameof(AppSettings.ModelLoadMode)] = new(ConfigurationReloadScope.AiModel, ConfigurationReloadRequirement.RequiresAppRestart, ConfigurationChangeRisk.Medium, new[] { "LlamaEngine" }, "Saved — restart the app to switch the inference backend (GPU/CPU)."),
            [nameof(AppSettings.AllowCpuFallback)] = new(ConfigurationReloadScope.AiModel, ConfigurationReloadRequirement.RequiresModelReload, ConfigurationChangeRisk.Low, new[] { "LlamaEngine" }, "Saved — applies at the next model load."),
            [nameof(AppSettings.LoraFailurePolicy)] = new(ConfigurationReloadScope.AiModel, ConfigurationReloadRequirement.RequiresModelReload, ConfigurationChangeRisk.Medium, new[] { "LlamaEngine" }, "Saved — applies at the next model load."),

            [nameof(AppSettings.PromptTemplateOverride)] = new(ConfigurationReloadScope.AiModel, ConfigurationReloadRequirement.RequiresModelReload, ConfigurationChangeRisk.Medium, new[] { "LlamaEngine", "ContextPool" }, "Saved — reload the model to render with the new prompt format (pooled contexts invalidate on reload)."),

            [nameof(AppSettings.EmbeddingModelPath)] = new(ConfigurationReloadScope.Memory, ConfigurationReloadRequirement.RequiresReindex, ConfigurationChangeRisk.Medium, new[] { "EmbeddingProvider", "RAG" }, "Saved — new embeddings use it on next load; RE-EMBED the corpus (Settings → Embeddings) so old memories match. Nothing reindexes silently."),
            [nameof(AppSettings.AllowRag)] = new(ConfigurationReloadScope.Memory, ConfigurationReloadRequirement.Immediate, ConfigurationChangeRisk.Low, new[] { "RAG" }, "This change takes effect now."),
            [nameof(AppSettings.RerankerEnabled)] = new(ConfigurationReloadScope.Memory, ConfigurationReloadRequirement.Immediate, ConfigurationChangeRisk.Low, new[] { "RAG", "Reranker" }, "This change takes effect now (next retrieval uses it)."),
            [nameof(AppSettings.QueryPlannerEnabled)] = new(ConfigurationReloadScope.Memory, ConfigurationReloadRequirement.Immediate, ConfigurationChangeRisk.Low, new[] { "RAG", "Planner", "Agentic" }, "This change takes effect now (next message uses it)."),

            [nameof(AppSettings.UiLanguage)] = new(ConfigurationReloadScope.Ui, ConfigurationReloadRequirement.Immediate, ConfigurationChangeRisk.Low, new[] { "Localization" }, "Navigation and Simple Mode update now; some open pages refresh on next load."),
            [nameof(AppSettings.ReducedMotion)] = new(ConfigurationReloadScope.Ui, ConfigurationReloadRequirement.Immediate, ConfigurationChangeRisk.Low, new[] { "Localization" }, "This change takes effect now."),

            [nameof(AppSettings.PiiAskBeforeSensitiveMemory)] = new(ConfigurationReloadScope.Permissions, ConfigurationReloadRequirement.Immediate, ConfigurationChangeRisk.High, new[] { "PiiScrub", "MemoryIngestion" }, "Applied — new extracted memories follow the new review policy; secrets stay rejected regardless.", PermissionReview: true),
            [nameof(AppSettings.PiiRedactLocalPaths)] = new(ConfigurationReloadScope.Permissions, ConfigurationReloadRequirement.Immediate, ConfigurationChangeRisk.Medium, new[] { "PiiScrub", "MemoryIngestion" }, "Applied — affects how NEW memories are stored; existing memories are unchanged."),

            [nameof(AppSettings.AgenticWorkspaceRoot)] = new(ConfigurationReloadScope.Agentic, ConfigurationReloadRequirement.RequiresAppRestart, ConfigurationChangeRisk.Medium, new[] { "AgenticTools", "SkillSystem", "Subagents" }, "Saved — restart the app to rebuild the file-tool sandbox on the new folder."),
            [nameof(AppSettings.EnableSkills)] = new(ConfigurationReloadScope.Agentic, ConfigurationReloadRequirement.Immediate, ConfigurationChangeRisk.Medium, new[] { "SkillSystem" }, "This change takes effect now."),
            [nameof(AppSettings.SubagentsEnabled)] = new(ConfigurationReloadScope.Agentic, ConfigurationReloadRequirement.Immediate, ConfigurationChangeRisk.Medium, new[] { "SubagentSupervisor" }, "This change takes effect now."),
            [nameof(AppSettings.MaxConcurrentSubagents)] = new(ConfigurationReloadScope.Agentic, ConfigurationReloadRequirement.RequiresAppRestart, ConfigurationChangeRisk.Low, new[] { "SubagentSupervisor" }, "Saved — restart the app to change the concurrency limit."),


        };


        private static Dictionary<string, string> Flatten(AppSettings settings)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                var element = JsonSerializer.SerializeToElement(settings.ToData());
                foreach (var prop in element.EnumerateObject())
                {
                    result[prop.Name] = prop.Value.ValueKind switch
                    {
                        JsonValueKind.Array => $"{prop.Value.GetArrayLength()} item(s)",
                        JsonValueKind.Object => $"{prop.Value.EnumerateObject().Count()} entries",
                        JsonValueKind.Null => "(unset)",
                        _ => prop.Value.ToString(),
                    };
                }
            }
            catch {                                                                }
            return result;
        }

        private static string Clip(string value) =>
            string.IsNullOrEmpty(value) ? "(empty)" : value.Length <= 60 ? value : value[..60] + "…";

        private static int Rank(ConfigurationReloadRequirement r) => r switch
        {
            ConfigurationReloadRequirement.Immediate => 0,
            ConfigurationReloadRequirement.RequiresPermissionReview => 1,
            ConfigurationReloadRequirement.RequiresApiRestart => 2,
            ConfigurationReloadRequirement.RequiresConnectorRestart => 3,
            ConfigurationReloadRequirement.RequiresServiceRestart => 4,
            ConfigurationReloadRequirement.RequiresIpcRestart => 5,
            ConfigurationReloadRequirement.RequiresReindex => 6,
            ConfigurationReloadRequirement.RequiresModelReload => 7,
            ConfigurationReloadRequirement.RequiresAppRestart => 8,
            _ => 9,
        };

        private void Publish(DomainEvent evt)
        {
            try { _bus?.Publish(evt with { Source = "ConfigReload" }); } catch {                   }
        }
    }
}
