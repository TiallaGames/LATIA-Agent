using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using LLATIA.Core;
using LLATIA.Core.Ai;
using LLATIA.Core.Artifacts;
using LLATIA.Core.Automations;
using LLATIA.Core.Browser;
using LLATIA.Core.Checkpoints;
using LLATIA.Core.Events;
using LLATIA.Core.Hardware;
using LLATIA.Core.Memory;
using LLATIA.Core.Permissions;
using LLATIA.Core.Skills;
using LLATIA.Core.Subagents;
using LLATIA.Server;
using LLATIA.Services;

namespace LLATIA.Startup
{
    public interface IStartupInitializer
    {
        string Name { get; }
        void Initialize(IHost host);
    }

    public static class TiallaRuntimeStartupCoordinator
    {
        public static void WireRuntime(IHost host, AppSettings settings, AppSettingsStore? settingsStore)
        {
            var lifecycle = host.Services.GetService<Core.Lifecycle.IHostLifecycleService>();
            lifecycle?.ReportPhase(Core.Lifecycle.LifecyclePhase.LoadSettings);
            lifecycle?.ReportPhase(Core.Lifecycle.LifecyclePhase.InitializeStorage);

            try { host.Services.GetService<CompanionProfileMigrationService>()?.Run(); }
            catch {                                                                  }

            var sharedModelHost = host.Services.GetService<SharedModelHost>();
            var apiLifecycle = host.Services.GetService<EngineLifecycleManager>();
            if (sharedModelHost is not null && apiLifecycle is not null)
            {
                sharedModelHost.WeightsChanged += () => _ = apiLifecycle.UnloadAsync(EngineUnloadReason.Manual);

                apiLifecycle.ModelUnloaded += reason =>
                {
                    if (reason != EngineUnloadReason.Idle) return;
                    var chat = host.Services.GetService<LlamaEngineManager>();
                    if (chat is null || chat.State == EngineState.Unloaded)
                        _ = sharedModelHost.UnloadAsync();
                };
            }

            settings.LocalApiSettingsChanged += () =>
            {
                if (EmbeddedHost.Active) return;
                var server = host.Services.GetService<OpenAiServerService>();
                _ = server?.ApplyAsync(settings.EnableLocalApi, settings.LocalApiPort);
            };

            var permissionService = host.Services.GetService<IToolPermissionService>();
            if (permissionService is not null)
            {
                permissionService.SetNetworkGate(() => settings.AllowWebSearch);
                permissionService.SetApprovalHandler(host.Services.GetRequiredService<LLATIA.Services.Agent.WorkspaceApprovalBroker>());
                permissionService.Configure(settings.PermissionProfile, settings.PermissionApprovalsEnabled);
                settings.PermissionsChanged += () => permissionService.Configure(settings.PermissionProfile, settings.PermissionApprovalsEnabled);
            }

            var skillService = host.Services.GetService<IAgentSkillService>();
            if (skillService is not null)
            {
                skillService.CatalogEnabled = settings.EnableSkills;
                foreach (var disabledId in settings.DisabledSkillIds)
                    skillService.SetEnabled(AgentSkillId.From(disabledId), false);
            }

            _ = host.Services.GetService<Core.Mcp.IMcpDiscoveryService>();

            var browserService = host.Services.GetService<IBrowserAutomationService>();
            if (browserService is not null)
            {
                browserService.Configure(BuildBrowserPolicy(settings));
                settings.BrowserSettingsChanged += () => browserService.Configure(BuildBrowserPolicy(settings));
            }

            var subagentSupervisor = host.Services.GetService<ISubagentSupervisor>();
            if (subagentSupervisor is not null)
            {
                subagentSupervisor.Enabled = settings.SubagentsEnabled;
                foreach (var disabledId in settings.DisabledSubagentIds)
                    subagentSupervisor.SetEnabled(SubagentId.From(disabledId), false);
            }

            _ = host.Services.GetService<ISubagentCoordinator>();

            var interactiveGate = host.Services.GetService<Core.Ai.Resources.IInteractiveInferenceGate>();
            if (interactiveGate is not null)
            {
                interactiveGate.Enabled = settings.InteractivePriorityEnabled;
                settings.Changed += () => interactiveGate.Enabled = settings.InteractivePriorityEnabled;
            }

            _ = host.Services.GetService<Core.Ai.Routing.ModelRouteAgenticBridge>();

            try
            {
                var dataRoot = LLATIA.Services.BackendStoragePaths.ApplicationDirectory;
                var options = host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<Core.TiallaHostOptions>>().Value;
                if (!string.IsNullOrEmpty(dataRoot))
                    LegacyPromptProfileMigration.Run(
                        dataRoot,
                        options.PersonaDirectory,
                        host.Services.GetRequiredService<Core.Persona.IPersonaProfileService>(),
                        host.Services.GetRequiredService<Core.Persona.IPersonaDeletionTombstoneStore>());
            }
            catch {                                                               }

            try { host.Services.GetService<Core.Persona.IPersonaProfileService>()?.Reload(); }
            catch {                                                                      }

            try { host.Services.GetService<Core.Persona.IPersonaBundleService>()?.Reload(); }
            catch {                                                          }

            try { host.Services.GetService<Core.Persona.IPersonaLibraryService>()?.Scan(); }
            catch {                                                           }

            var contextPool = host.Services.GetService<Core.Ai.Contexts.IAiContextPool>();
            var sharedHost = host.Services.GetService<SharedModelHost>();
            if (contextPool is not null && sharedHost is not null)
                sharedHost.WeightsChanged += () => contextPool.Invalidate("model weights changed (load/swap/unload)");

            host.Services.GetService<IAutomationScheduler>()?.SetHealthProbe(_ =>
            {
                var parts = new List<string>();
                var api = host.Services.GetService<OpenAiServerService>();
                parts.Add($"Local API: {(api?.IsListening == true ? "listening" : "stopped")}");
                return Task.FromResult("Health — " + string.Join(" · ", parts));
            });

            try { host.Services.GetService<ArtifactTraceStore>()?.Cleanup(); } catch { }
            host.Services.GetService<TraceArtifactBridge>()?.Start();

            try { _ = host.Services.GetService<MemoryStore>()?.CleanupExpiredAsync(); } catch { }

            host.Services.GetService<DomainEventPublisherBridge>()?.Start();

            host.Services.GetService<Core.Agents.AgentTaskPersistenceBridge>();

            host.Services.GetService<Core.Plugins.IAgentPluginService>();

            if (settingsStore is not null) settingsStore.Checkpoints = host.Services.GetService<ICheckpointService>();


            _ = host.Services.GetService<ModelScannerService>();


            LogVramEnvironment(host);

            try
            {
                host.Services.GetService<Core.Correlation.CorrelationContextService>()
                    ?.AttachBus(host.Services.GetService<Core.Events.IDomainEventBus>());
            }
            catch {                                            }

            lifecycle?.ReportPhase(Core.Lifecycle.LifecyclePhase.ValidateConfiguration);
            try
            {
                var configValidator = host.Services.GetService<Core.Validation.IConfigurationValidator>();
                var report = configValidator?.Validate(
                    new Core.Validation.ConfigurationValidationRequest(Core.Validation.ConfigurationValidationScope.Startup));
                if (report is not null)
                    Console.WriteLine($"[Config validation] {report.PlainSummary()} " +
                        $"({report.CriticalCount} critical / {report.ErrorCount} error / {report.WarningCount} warning / " +
                        $"{report.InfoCount} info in {report.Duration.TotalMilliseconds:0} ms)");

                if (configValidator is not null)
                {
                    System.Threading.Timer? revalidate = null;
                    settings.Changed += () =>
                    {
                        revalidate?.Dispose();
                        revalidate = new System.Threading.Timer(_ =>
                        {
                            try
                            {
                                configValidator.Validate(new Core.Validation.ConfigurationValidationRequest(
                                    Core.Validation.ConfigurationValidationScope.SettingsSave));
                            }
                            catch {                       }
                        }, null, 1200, System.Threading.Timeout.Infinite);
                    };
                }
            }
            catch {                                                       }

            lifecycle?.ReportPhase(Core.Lifecycle.LifecyclePhase.InitializeAi);
            lifecycle?.ReportPhase(Core.Lifecycle.LifecyclePhase.InitializeMemory);
            lifecycle?.ReportPhase(Core.Lifecycle.LifecyclePhase.InitializeAgentRuntime);
            lifecycle?.ReportPhase(Core.Lifecycle.LifecyclePhase.InitializeExtensions);
            lifecycle?.ReportPhase(Core.Lifecycle.LifecyclePhase.InitializePersona);

            try
            {
                var health = host.Services.GetService<Core.Health.IHealthService>();
                if (health is not null)
                {
                    _ = health.CheckAllAsync();
                    health.StartPeriodic();
                    if (sharedModelHost is not null) sharedModelHost.WeightsChanged += health.RefreshSoon;
                    settings.Changed += health.RefreshSoon;
                    if (lifecycle is not null) health.SnapshotChanged += lifecycle.ApplyHealth;
                }
            }
            catch {                                                   }

            try
            {
                var supervisor = host.Services.GetService<Core.Background.IBackgroundTaskSupervisor>();
                if (supervisor is not null)
                {
                    supervisor.Start();
                    var healthSvc = host.Services.GetService<Core.Health.IHealthService>();
                    if (healthSvc is not null)
                        healthSvc.SnapshotChanged += snap => supervisor.ReportExternalRun(
                            Core.Background.BackgroundTaskId.From("health.periodic"),
                            success: snap.OverallHealth != Core.Health.HealthStatus.Unknown,
                            duration: snap.Duration);
                }
            }
            catch {                                                        }

            try { host.Services.GetService<Core.Configuration.IConfigurationReloadService>()?.Start(); }
            catch {                                                         }

            foreach (var initializer in host.Services.GetServices<IStartupInitializer>())
            {
                try { initializer.Initialize(host); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[Startup] Initializer '{initializer.Name}' failed: {ex.Message}"); }
            }
        }

        private static BrowserAutomationPolicy BuildBrowserPolicy(AppSettings s) => new()
        {
            Enabled = s.BrowserAutomationEnabled,
            AllowLocalhost = s.BrowserAllowLocalhost,
            AllowFilePreviews = s.BrowserAllowFilePreviews,
            AllowPublicWeb = s.BrowserAllowPublicWeb,
            MaxSessions = s.BrowserMaxSessions,
            AllowedDomains = SplitCsv(s.BrowserAllowedDomains),
            BlockedDomains = SplitCsv(s.BrowserBlockedDomains),
            DriverMode = Enum.TryParse<BrowserDriverMode>(s.BrowserDriverMode, ignoreCase: true, out var m) ? m : BrowserDriverMode.TextDomOnly,
        };

        private static string[] SplitCsv(string? csv)
            => string.IsNullOrWhiteSpace(csv)
                ? Array.Empty<string>()
                : csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        private static void LogVramEnvironment(IHost host)
        {
            var reading = host.Services.GetService<IVramProbe>()?.Detect();
            if (reading is { } r)
                Console.WriteLine(
                    $"[VRAM shield] Detected GPU: {r.AdapterName} — {r.TotalGb:F1} GB VRAM. " +
                    $"Safe allocation budget: {Math.Max(0, r.TotalGb - VramSafetyPlanner.SafetyBufferGb):F1} GB " +
                    $"({VramSafetyPlanner.SafetyBufferGb:F1} GB reserved for OS + UI).");
            else
                Console.WriteLine(
                    "[VRAM shield] No GPU VRAM auto-detected (non-Windows or driver quirk). " +
                    "Set a manual 'Total VRAM override' in Settings to enable the shield.");
        }
    }
}
