using System;
using System.IO;
using System.Linq;
using LLATIA.Agent.Config;
using LLATIA.Agent.Events;
using LLATIA.Agent.Git;
using LLATIA.Agent.GitHub;
using LLATIA.Agent.ComputerUse;
using LLATIA.Agent.Kanban;
using LLATIA.Agent.Memory;
using LLATIA.Agent.Remote;
using LLATIA.Agent.Review;
using LLATIA.Agent.Recovery;
using LLATIA.Agent.Routing;
using LLATIA.Agent.Sandbox;
using LLATIA.Agent.Subagents;
using LLATIA.Core.Ai;
using LLATIA.Core.Ai.Resources;
using LLATIA.Core.Automations;
using LLATIA.Core.Evals;
using LLATIA.Core.Permissions;
using LLATIA.Core.Plugins;
using LLATIA.Services;
using LLATIA.Services.Agent;
using LLATIA.Services.Messaging;
using LLATIA.Services.Messaging.Platforms;
using LLATIA.Services.Messaging.QQ;
using LLATIA.Services.Messaging.X;
using LLATIA.Services.Plugins;
using LLATIA.Services.Diagnostics;
using LLATIA.Server;
using LLATIA.Observability;
using LLATIA.Policy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace LLATIA.Startup;

public static class TiallaAgentEngineStartup
{
    public static IServiceCollection AddTiallaAgentEngine(
        this IServiceCollection services,
        AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        services.AddSingleton<IComputerUseBackend>(_ => ComputerUsePlatform.CreateBackend());
        services.AddSingleton<ComputerUseRuntime>();
        services.AddSingleton<IComputerUseRuntime>(sp => sp.GetRequiredService<ComputerUseRuntime>());
        services.AddSingleton<ComputerUseDoctor>();
        services.AddSingleton<StandardTelemetry>(_ =>
        {
            var telemetry = new StandardTelemetry();
            telemetry.Configure(new TelemetryRuntimeSettings(
                ExternalExporterEnabled: false,
                EnterpriseAuditEnabled: settings.TelemetryEnterpriseAuditEnabled,
                ProductAnalyticsEnabled: settings.TelemetryProductAnalyticsEnabled));
            return telemetry;
        });
        services.AddSingleton<IStandardTelemetry>(sp => sp.GetRequiredService<StandardTelemetry>());
        services.AddSingleton(_ => new SanitizedCrashRingStore(AgentHome.Resolve()));
        services.AddSingleton<DesktopRuntimeTelemetrySampler>();
        services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<DesktopRuntimeTelemetrySampler>());
        services.AddSingleton<IDesktopDiagnosticBundleService, DesktopDiagnosticBundleService>();
        services.AddSingleton<DesktopResourceGovernor>();
        services.AddSingleton<ISubagentResourceWindowGate>(sp =>
            sp.GetRequiredService<DesktopResourceGovernor>());
        services.AddSingleton(_ => new AdaptiveRoutingReceiptStore(Path.Combine(
            AgentHome.Resolve().Directory,
            "routing")));
        services.AddSingleton<AdaptiveProviderRouter>();
        services.AddSingleton<LocalModelResourceScheduler>(sp =>
        {
            var governor = sp.GetRequiredService<DesktopResourceGovernor>();
            var scheduler = new LocalModelResourceScheduler(
                () =>
                {
                    var budget = sp.GetService<IInferenceResourceBudgetService>()?.Snapshot();
                    var host = sp.GetService<SharedModelHost>();
                    var configuredTotal = settings.VramBudgetGb > 0 ? settings.VramBudgetGb : (double?)null;
                    var total = budget?.Gpu.VramKnown == true ? budget.Gpu.TotalVramGb : configuredTotal;
                    var resident = host?.CurrentOptions?.ModelPath is { Length: > 0 } path
                        ? Path.GetFileNameWithoutExtension(path)
                        : string.Empty;
                    var tracked = budget?.Gpu.EstimatedTrackedGb ?? 0;
                    var strataResident = host?.IsLoaded == true && host.RuntimeName == "Strata";
                    if (strataResident && host?.CurrentOptions?.ModelPath is { } modelPath)
                    {
                        // Strata maps/streams GGUF weights; file size is not GPU residency.
                        tracked = Math.Max(0, tracked - new FileInfo(modelPath).Length / (1024d * 1024 * 1024));
                        if (governor.Snapshot.VramUsedBytes is { } used && used >= 0)
                            tracked = Math.Max(tracked, used / (1024d * 1024 * 1024));
                    }
                    return new LocalModelResourceSnapshot(
                        total,
                        budget?.Gpu.SafetyMarginGb ?? 1.5,
                        tracked,
                        resident,
                        budget?.ActiveByClass.Values.Sum() ?? 0)
                    { ResidentContextTokens = strataResident ? checked((int)(host!.CurrentOptions?.ContextSize ?? 0)) : 0,
                      ResidentManagesMemory = strataResident };
                },
                governor.LocalPolicySnapshot);
            governor.Changed += scheduler.NotifyResourcePolicyChanged;
            return scheduler;
        });
        services.AddSingleton<DefaultExecutionBroker>(sp => new DefaultExecutionBroker(
            telemetry: sp.GetRequiredService<IStandardTelemetry>(),
            operationLedger: sp.GetRequiredService<IOperationLedger>()));
        services.AddSingleton<IExecutionBroker>(sp => new PolicyExecutionBroker(
            sp.GetRequiredService<DefaultExecutionBroker>(),
            sp.GetRequiredService<IDesktopPolicyService>()));
        services.AddSingleton(sp => new WorktreeManager(
            Path.Combine(AgentHome.Resolve().Directory, "worktrees"),
            sp.GetRequiredService<IExecutionBroker>()));
        services.AddSingleton(_ => new ReviewWorkflowStore(Path.Combine(
            AgentHome.Resolve().Directory,
            "review")));
        services.AddSingleton<ValidationImpactPlanner>();
        services.AddSingleton(_ => new GitHubIntegrationStore(Path.Combine(
            AgentHome.Resolve().Directory,
            "github")));
        services.AddSingleton<AgentMemoryPalaceSynchronizer>(sp =>
            new AgentMemoryPalaceSynchronizer(
                sp.GetRequiredService<Core.Memory.MemoryStore>(),
                AgentHome.Resolve()));
        services.AddSingleton<IAgentMemoryWriteObserver>(sp =>
            sp.GetRequiredService<AgentMemoryPalaceSynchronizer>());
        services.AddSingleton<AgentEngineHost>();
        services.AddSingleton<IRecordedAgentReplayStore, DesktopRecordedAgentReplayStore>();
        services.AddSingleton<RemoteEnvironmentManager>(sp =>
        {
            var host = sp.GetRequiredService<AgentEngineHost>();
            var manager = new RemoteEnvironmentManager(
                sp.GetRequiredService<IExecutionBroker>(),
                Path.Combine(host.Home.Directory, "remote-environments"),
                host.AuthorizeRemoteExecutionAsync,
                () => host.NetworkPolicyBroker,
                Directory.Exists(settings.AgenticWorkspaceRoot)
                    ? settings.AgenticWorkspaceRoot
                    : Directory.GetCurrentDirectory(),
                sp.GetRequiredService<IOperationLedger>());
            host.AttachRemoteEnvironmentManager(manager);
            return manager;
        });
        services.AddSingleton<IGitHubExternalWriteApprovalGate>(sp =>
            new GitHubExternalWriteApprovalGate(sp.GetService<IToolPermissionService>()));
        services.AddSingleton<GitHubIntegrationService>(sp =>
        {
            var host = sp.GetRequiredService<AgentEngineHost>();
            return new GitHubIntegrationService(
                sp.GetRequiredService<GitHubIntegrationStore>(),
                sp.GetRequiredService<ReviewWorkflowStore>(),
                () => host.NetworkPolicyBroker,
                () => host.SecretSource,
                sp.GetRequiredService<IExecutionBroker>(),
                sp.GetRequiredService<WorktreeManager>(),
                sp.GetRequiredService<IGitHubExternalWriteApprovalGate>(),
                sp.GetRequiredService<IOperationLedger>());
        });
        services.AddSingleton<AgentGatewayConnectionService>();
        services.AddSingleton<LlatiaDesktopMaintenanceService>();
        services.AddSingleton<RemoteAgentWorkspaceGateway>();
        services.AddSingleton<HumanConversationTurnTracker>();
        services.AddSingleton<SwitchingAgentWorkspaceGateway>();
        services.AddSingleton<IAgentWorkspaceGateway>(sp => sp.GetRequiredService<SwitchingAgentWorkspaceGateway>());
        services.AddSingleton<IAgentSessionApi>(sp => sp.GetRequiredService<AgentEngineHost>());
        services.AddSingleton<LLATIA.Core.Api.ICompanionAgentApi>(sp => sp.GetRequiredService<AgentEngineHost>());
        services.AddSingleton<IExternalMessageAgent>(sp => sp.GetRequiredService<AgentEngineHost>());
        services.AddSingleton<IExternalMessageDeliveryLedger>(sp =>
            new ExternalMessageDeliveryLedger(
                sp.GetRequiredService<AgentEngineHost>().Home,
                sp.GetRequiredService<IOperationLedger>()));
        services.AddSingleton(sp => new MessageGatewayCursorStore(
            sp.GetRequiredService<AgentEngineHost>().Home));
        services.AddSingleton<IKanbanService>(sp =>
            new KanbanService(sp.GetRequiredService<AgentEngineHost>().Home));
        services.AddSingleton<IWorkspaceContributionRegistry>(_ =>
            WorkspaceBuiltInContributions.CreateRegistry());
        services.AddSingleton<WorkspacePluginContributionPublisher>();
        services.AddSingleton<IPluginContributionPublisher>(sp =>
            sp.GetRequiredService<WorkspacePluginContributionPublisher>());
        services.AddSingleton<PluginNetworkGrantManager>();
        services.AddSingleton<IPluginNetworkGrantManager>(sp =>
            sp.GetRequiredService<PluginNetworkGrantManager>());
        services.AddSingleton<IPluginRuntimeSupervisor>(sp =>
        {
            var root = LLATIA.Services.BackendStoragePaths.DocumentsDirectory;
            return new PluginRuntimeSupervisor(
                sp.GetRequiredService<IExecutionBroker>(),
                Path.Combine(root, "Plugins", ".packages"),
                Path.Combine(root, "PluginData"),
                Path.Combine(AppContext.BaseDirectory, "PluginHost", OperatingSystem.IsWindows() ? "LLATIA.PluginHost.exe" : "LLATIA.PluginHost"),
                enterprisePolicy: PluginEnterprisePolicy.Load(
                    Path.Combine(root, "plugin-enterprise-policy.json")),
                networkGrants: sp.GetRequiredService<IPluginNetworkGrantManager>(),
                networkPolicy: () => sp.GetService<AgentEngineHost>()?.NetworkPolicyBroker,
                secretSource: () => sp.GetService<AgentEngineHost>()?.SecretSource);
        });
        services.AddSingleton<IAgentPromptQueueStore>(sp =>
            new JsonAgentPromptQueueStore(Path.Combine(
                sp.GetRequiredService<AgentEngineHost>().Home.Directory,
                "workspace-prompt-queue.json"),
                sp.GetRequiredService<IOperationLedger>()));
        services.AddSingleton<IAgentSettingsGateway>(sp =>
        {
            var host = sp.GetRequiredService<AgentEngineHost>();
            return new AgentSettingsGateway(
                host.Home,
                host,
                sp.GetRequiredService<IComputerUseRuntime>(),
                sp.GetService<IAgentMemoryWriteObserver>(),
                sp.GetService<IMcpReloadScheduler>(),
                () => settings.AgenticWorkspaceRoot);
        });
        services.AddSingleton<IAgentEventBus>(sp => sp.GetRequiredService<SwitchingAgentWorkspaceGateway>());
        services.AddSingleton<IAgentWorkspaceProjectStore, JsonAgentWorkspaceProjectStore>();
        services.AddSingleton<WorkspaceTerminalService>();
        services.AddSingleton<WorkspaceGitReviewService>();
        services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<AgentEngineHost>());
        services.AddSingleton<McpConfigAutoReloadService>(sp =>
        {
            var host = sp.GetRequiredService<AgentEngineHost>();
            return new McpConfigAutoReloadService(host.Home, host);
        });
        services.AddSingleton<IMcpReloadScheduler>(sp =>
            sp.GetRequiredService<McpConfigAutoReloadService>());
        services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<McpConfigAutoReloadService>());
        services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<SwitchingAgentWorkspaceGateway>());
        services.AddSingleton<AgentCharacterPresentationBridge>();
        services.AddSingleton<IHostedService>(sp =>
            sp.GetRequiredService<AgentCharacterPresentationBridge>());
        services.AddSingleton<PersonaInjectionService>();
        services.AddSingleton<IPersonaInjectionService>(sp =>
            sp.GetRequiredService<PersonaInjectionService>());
        services.AddSingleton<IHostedService>(sp =>
            sp.GetRequiredService<PersonaInjectionService>());
        services.AddSingleton<IProactiveCompanionStateStore>(sp =>
            new ProactiveCompanionJsonStateStore(Path.Combine(
                sp.GetRequiredService<AgentEngineHost>().Home.Directory,
                "proactive-companion-state.json")));
        services.AddSingleton<DesktopProactiveCompanionAdapter>();
        services.AddSingleton<IProactiveCompanionSnapshotProvider>(sp =>
            sp.GetRequiredService<DesktopProactiveCompanionAdapter>());
        services.AddSingleton<IProactiveCompanionDecisionContextProvider>(sp =>
            sp.GetRequiredService<DesktopProactiveCompanionAdapter>());
        services.AddSingleton<IProactiveCompanionDecisionRuntime>(sp =>
            sp.GetRequiredService<DesktopProactiveCompanionAdapter>());
        services.AddSingleton<IProactiveCompanionMessageCommitter>(sp =>
            sp.GetRequiredService<DesktopProactiveCompanionAdapter>());
        services.AddSingleton<ProactiveCompanionService>();
        services.AddSingleton<IProactiveCompanionService>(sp =>
            sp.GetRequiredService<ProactiveCompanionService>());
        services.AddSingleton<ProactiveCompanionActivityBridge>();
        services.AddSingleton<IHostedService>(sp =>
            sp.GetRequiredService<ProactiveCompanionActivityBridge>());
        services.AddSingleton<QQBotGatewayService>();
        services.AddSingleton<IHostedService>(sp =>
            sp.GetRequiredService<QQBotGatewayService>());
        services.AddSingleton<XBotService>();
        services.AddSingleton<IHostedService>(sp =>
            sp.GetRequiredService<XBotService>());
        services.AddSingleton<UnifiedMessageGatewayService>();
        services.AddSingleton<IMessageGatewayHealthService>(sp =>
            sp.GetRequiredService<UnifiedMessageGatewayService>());
        services.AddSingleton<IHostedService>(sp =>
            sp.GetRequiredService<UnifiedMessageGatewayService>());
        return services;
    }
}
