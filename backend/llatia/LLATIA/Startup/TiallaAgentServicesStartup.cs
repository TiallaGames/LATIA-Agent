using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using LLATIA.Agent.Automations;
using LLATIA.Agent.Config;
using LLATIA.Agent.Skills;
using LLATIA.Core.Agents;
using LLATIA.Core.Agentic;
using LLATIA.Core.Agentic.Tools;
using LLATIA.Core.Ai;
using LLATIA.Core.Artifacts;
using LLATIA.Core.Automations;
using LLATIA.Core.Browser;
using LLATIA.Core.Checkpoints;
using LLATIA.Core.Connectors;
using LLATIA.Core.Events;
using LLATIA.Core.Memory;
using LLATIA.Core.Permissions;
using LLATIA.Core.Skills;
using LLATIA.Core.Subagents;
using LLATIA.Core.Web;
using LLATIA.Services;

namespace LLATIA.Startup
{
    internal static class TiallaAgenticTools
    {
        internal static IAgenticTool[] BuildBuiltinAgenticTools(IServiceProvider sp, AppSettings settings)
        {
            var agenticOptions = new AgenticSearchOptions { WorkspaceRoot = settings.AgenticWorkspaceRoot ?? string.Empty };
            var scanner = new WorkspaceFileScanner(agenticOptions);
            var perms = sp.GetService<IToolPermissionService>();
            return new IAgenticTool[]
            {
                new SearchMemoryTool(sp.GetRequiredService<IRagService>()),
                new RecallConversationTool(sp.GetRequiredService<MemoryStore>()),
                new WebSearchTool(sp.GetRequiredService<WebScraperService>(), isEnabled: () => settings.AllowWebSearch, permissions: perms),
                new ListFilesTool(scanner, agenticOptions, perms),
                new SearchFilesTool(scanner, agenticOptions, perms),
                new ReadFileTool(scanner, agenticOptions, perms),
            };
        }

        internal static IEnumerable<IAgenticTool> CollectDynamicAgenticTools(IServiceProvider sp)
        {
            var list = new List<IAgenticTool>();
            var connectors = sp.GetService<IAgentConnectorService>();
            if (connectors is not null) list.AddRange(connectors.GetActiveAgenticTools());
            var browser = sp.GetService<IBrowserAutomationService>();
            if (browser is not null) list.AddRange(browser.GetAgenticTools());
            var subagents = sp.GetService<ISubagentSupervisor>();
            if (subagents is not null) list.AddRange(subagents.GetAgenticTools());
            return list;
        }
    }

    public static class TiallaExtensionServicesStartup
    {
        public static IServiceCollection AddTiallaExtensionServices(this IServiceCollection services, AppSettings settings)
        {
            services.AddSingleton<IAgentSkillService>(_ =>
            {
                var userSkills = System.IO.Path.Combine(
                    LLATIA.Services.BackendStoragePaths.DocumentsDirectory, "Skills");
                var pluginSkills = System.IO.Path.Combine(
                    LLATIA.Services.BackendStoragePaths.DocumentsDirectory, "PluginSkills");
                var project = ProjectSkillDiscovery.Inspect(
                    AgentHome.Resolve().Directory,
                    settings.AgenticWorkspaceRoot);
                var roots = project.TrustedSkillDirectories
                    .Select(path => new AgentSkillRoot(AgentSkillScope.Project, path))
                    .Concat(
                    [
                        new AgentSkillRoot(
                            AgentSkillScope.System,
                            System.IO.Path.Combine(AppContext.BaseDirectory, "skills")),
                        new AgentSkillRoot(AgentSkillScope.User, userSkills),
                        new AgentSkillRoot(AgentSkillScope.User, pluginSkills),
                    ])
                    .ToList();

                return new AgentSkillService(new AgentSkillOptions
                {
                    Roots = roots,
                    UserSkillsRoot = userSkills,
                    SeedBuiltInSkills = true
                });
            });

            services.AddSingleton<Core.Skills.Learning.ISkillLearningService>(sp =>
            {
                var userSkills = System.IO.Path.Combine(
                    LLATIA.Services.BackendStoragePaths.DocumentsDirectory, "Skills");
                return new Core.Skills.Learning.SkillLearningService(
                    sp.GetService<IAgentSkillService>(),
                    installRoot: userSkills,
                    policy: null,
                    tasks: sp.GetService<IAgentTaskService>(),
                    bus: sp.GetService<IDomainEventBus>(),
                    checkpoints: sp.GetService<ICheckpointService>(),
                    permissions: sp.GetService<IToolPermissionService>(),
                    artifacts: sp.GetService<IArtifactStore>(),
                    memory: sp.GetService<MemoryStore>());
            });

            services.AddSingleton<Core.Plugins.IAgentPluginService>(sp =>
            {
                var root = LLATIA.Services.BackendStoragePaths.DocumentsDirectory;
                var store = new Core.Plugins.PluginRegistryStore(System.IO.Path.Combine(root, "plugins.json"));
                return new Core.Plugins.AgentPluginService(
                    managedDir: System.IO.Path.Combine(root, "Plugins"),
                    pluginSkillsRoot: System.IO.Path.Combine(root, "PluginSkills"),
                    store: store,
                    enabled: true,
                    skills: sp.GetService<IAgentSkillService>(),
                    connectors: new ConnectorConfigStore(System.IO.Path.Combine(root, "connectors.json")),
                    permissions: sp.GetService<IToolPermissionService>(),
                    checkpoints: sp.GetService<ICheckpointService>(),
                    tasks: sp.GetService<IAgentTaskService>(),
                    artifacts: sp.GetService<IArtifactStore>(),
                    bus: sp.GetService<IDomainEventBus>(),
                    supplyChain: sp.GetService<Core.Extensions.SupplyChain.IExtensionPreInstallValidator>(),
                    enterprisePolicy: Core.Plugins.PluginEnterprisePolicy.Load(
                        System.IO.Path.Combine(root, "plugin-enterprise-policy.json")),
                    runtime: sp.GetService<Core.Plugins.IPluginRuntimeSupervisor>(),
                    contributionPublisher: sp.GetService<Core.Plugins.IPluginContributionPublisher>(),
                    networkGrants: sp.GetService<Core.Plugins.IPluginNetworkGrantManager>());
            });

            return services;
        }
    }

    public static class TiallaAgentServicesStartup
    {
        public static IServiceCollection AddTiallaAgentServices(this IServiceCollection services, AppSettings settings)
        {
            services.AddSingleton<AgenticToolRegistry>(sp =>
            {
                var agenticOptions = new AgenticSearchOptions
                {
                    WorkspaceRoot = settings.AgenticWorkspaceRoot ?? string.Empty
                };
                var tools = TiallaAgenticTools.BuildBuiltinAgenticTools(sp, settings);
                return new AgenticToolRegistry(tools, agenticOptions,
                    boundary: sp.GetService<ToolObservationBoundary>(),
                    dynamicTools: () => TiallaAgenticTools.CollectDynamicAgenticTools(sp),
                    toolGate: name =>
                        sp.GetService<Core.Persona.IPersonaProfileService>()?.IsToolAllowedForActivePersona(name) ?? true);
            });
            services.AddSingleton(sp =>
            {
                var agenticOptions = new AgenticSearchOptions
                {
                    WorkspaceRoot = settings.AgenticWorkspaceRoot ?? string.Empty
                };
                var registry = sp.GetRequiredService<AgenticToolRegistry>();
                var completion = new SharedWeightsAiEngine(sp.GetRequiredService<SharedModelHost>(),
                    sp.GetService<Core.Ai.Contexts.IAiContextPool>(),
                    sp.GetService<Core.Ai.Resources.IInferenceResourceBudgetService>(),
                    Core.Ai.Resources.InferenceResourceClass.LocalAgenticContext,
                    "agentic-react",
                    contextTokenCap: 8192);
                return new AgenticSearchEngine(completion, registry, agenticOptions,
                    agentTasks: sp.GetService<IAgentTaskService>(),
                    skills: sp.GetService<IAgentSkillService>(),
                    bus: sp.GetService<IDomainEventBus>(),
                    scheduler: sp.GetService<Core.Ai.Scheduling.IInferenceScheduler>(),
                    planner: sp.GetService<Core.Planning.IQueryPlanner>(),
                    resources: sp.GetService<Core.Scheduling.IAgentResourceScheduler>());
            });

            services.AddSingleton<Core.Research.IResearchOrchestrator>(sp =>
            {
                var scraper = sp.GetService<WebScraperService>() ?? new WebScraperService();
                var search = new SearchOrchestrator(scraper, new SearchContentPruner(),
                    contentCache: sp.GetService<Core.Web.IWebContentCache>(),
                    boundary: sp.GetService<ToolObservationBoundary>());
                return new Core.Research.ResearchOrchestrator(
                    sp.GetService<IRagService>(),
                    search,
                    sp.GetService<IBrowserAutomationService>(),
                    sp.GetService<IToolPermissionService>(),
                    sp.GetService<IAgentTaskService>(),
                    sp.GetService<IDomainEventBus>(),
                    sp.GetService<IArtifactStore>(),
                    feedback: sp.GetService<Core.Memory.Feedback.IUserFeedbackService>(),
                    trace: sp.GetService<ITraceStore>(),
                    planner: sp.GetService<Core.Planning.IQueryPlanner>(),
                    webCache: sp.GetService<Core.Web.IWebContentCache>());
            });

            services.AddSingleton<IBrowserDriver>(_ => new HttpFetchBrowserDriver());
            services.AddSingleton<PlaywrightBrowserDriver>();
            services.AddSingleton<IBrowserAutomationService>(sp =>
                new BrowserAutomationService(
                    sp.GetRequiredService<IBrowserDriver>(),
                    sp.GetService<PlaywrightBrowserDriver>(),
                    sp.GetService<IToolPermissionService>(),
                    sp.GetService<IDomainEventBus>(),
                    sp.GetService<IArtifactStore>()));

            services.AddSingleton<ISubagentSupervisor>(sp =>
            {
                var subagentsPath = System.IO.Path.Combine(
                    LLATIA.Services.BackendStoragePaths.DocumentsDirectory, "subagents.json");
                var baseOptions = new AgenticSearchOptions { WorkspaceRoot = settings.AgenticWorkspaceRoot ?? string.Empty };
                IReadOnlyList<IAgenticTool> SubagentToolPool()
                {
                    var pool = new List<IAgenticTool>(TiallaAgenticTools.BuildBuiltinAgenticTools(sp, settings));
                    var conn = sp.GetService<IAgentConnectorService>();
                    if (conn is not null) pool.AddRange(conn.GetActiveAgenticTools());
                    var br = sp.GetService<IBrowserAutomationService>();
                    if (br is not null) pool.AddRange(br.GetAgenticTools());
                    return pool;
                }
                return new SubagentSupervisor(
                    new SubagentConfigStore(subagentsPath),
                    SubagentToolPool,
                    () => new SharedWeightsAiEngine(sp.GetRequiredService<SharedModelHost>(),
                        sp.GetService<Core.Ai.Contexts.IAiContextPool>(),
                        sp.GetService<Core.Ai.Resources.IInferenceResourceBudgetService>(),
                        Core.Ai.Resources.InferenceResourceClass.LocalAgenticContext,
                        "subagent",
                        contextTokenCap: 8192),
                    baseOptions,
                    tasks: sp.GetService<IAgentTaskService>(),
                    skills: sp.GetService<IAgentSkillService>(),
                    maxConcurrent: settings.MaxConcurrentSubagents);
            });

            services.AddSingleton<ISubagentCoordinator>(sp =>
            {
                var root = LLATIA.Services.BackendStoragePaths.DocumentsDirectory;
                return new SubagentCoordinator(
                    sp.GetRequiredService<ISubagentSupervisor>(),
                    new SubagentPolicyStore(System.IO.Path.Combine(root, "subagent-supervisor-policy.json")),
                    new SubagentConfigStore(System.IO.Path.Combine(root, "subagents.json")),
                    tasks: sp.GetService<IAgentTaskService>(),
                    permissions: sp.GetService<IToolPermissionService>(),
                    checkpoints: sp.GetService<ICheckpointService>(),
                    artifacts: sp.GetService<IArtifactStore>(),
                    bus: sp.GetService<IDomainEventBus>(),
                    plugins: sp.GetService<Core.Plugins.IAgentPluginService>());
            });

            services.AddSingleton<IAutomationPreflightValidator>(sp =>
                new AutomationDependencyPreflightValidator(
                    skills: sp.GetService<IAgentSkillService>(),
                    connectors: sp.GetService<IAgentConnectorService>(),
                    subagents: sp.GetService<ISubagentSupervisor>(),
                    curator: sp.GetService<Core.Memory.Curator.IMemoryCurator>(),
                    subagentModelReady: () => sp.GetService<SharedModelHost>()?.IsLoaded == true));
            services.AddSingleton<IAutomationMonitorProbe>(sp =>
                new BrokeredUrlAutomationMonitorProbe(
                    networkPolicy: () => sp.GetService<Services.Agent.AgentEngineHost>()?.NetworkPolicyBroker,
                    permissions: sp.GetService<IToolPermissionService>()));
            services.AddSingleton<IAutomationStateStore>(_ =>
                new AutomationJsonStateStore(System.IO.Path.Combine(
                    LLATIA.Services.BackendStoragePaths.DocumentsDirectory,
                    "automation-state.json")));
            services.AddSingleton<AutomationSchedulerService>(sp =>
            {
                var automationsPath = System.IO.Path.Combine(
                    LLATIA.Services.BackendStoragePaths.DocumentsDirectory, "automations.json");
                return new AutomationSchedulerService(
                    new AutomationStore(automationsPath),
                    new SystemClock(),
                    tasks: sp.GetService<IAgentTaskService>(),
                    permissions: sp.GetService<IToolPermissionService>(),
                    supervisor: sp.GetService<ISubagentSupervisor>(),
                    checkpoints: sp.GetService<ICheckpointService>(),
                    curator: sp.GetService<Core.Memory.Curator.IMemoryCurator>(),
                    preflightValidator: sp.GetService<IAutomationPreflightValidator>(),
                    monitorProbe: sp.GetService<IAutomationMonitorProbe>(),
                    stateStore: sp.GetService<IAutomationStateStore>(),
                    proactiveCompanion: sp.GetService<IProactiveCompanionService>());
            });
            services.AddSingleton<IAutomationScheduler>(sp => sp.GetRequiredService<AutomationSchedulerService>());
            services.AddHostedService(sp => sp.GetRequiredService<AutomationSchedulerService>());

            return services;
        }
    }

    public static class TiallaConnectorServicesStartup
    {
        public static IServiceCollection AddTiallaConnectorServices(this IServiceCollection services, AppSettings settings)
        {
            services.AddSingleton<IAgentConnectorService>(sp =>
            {
                var connectorsPath = System.IO.Path.Combine(
                    LLATIA.Services.BackendStoragePaths.DocumentsDirectory, "connectors.json");
                var store = new ConnectorConfigStore(connectorsPath);
                return new AgentConnectorService(store, TiallaAgenticTools.BuildBuiltinAgenticTools(sp, settings), sp.GetService<IToolPermissionService>(), sp.GetService<IDomainEventBus>());
            });

            services.AddSingleton<Core.Mcp.IMcpDiscoveryService>(sp =>
                new Core.Mcp.McpDiscoveryService(
                    sp.GetRequiredService<IAgentConnectorService>(),
                    sp.GetService<IDomainEventBus>(),
                    sp.GetService<IArtifactStore>()));

            services.AddSingleton<Core.Connectors.Gateway.IConnectorGateway>(sp =>
            {
                var root = LLATIA.Services.BackendStoragePaths.DocumentsDirectory;
                return new Core.Connectors.Gateway.ConnectorGateway(
                    sp.GetRequiredService<IAgentConnectorService>(),
                    new Core.Connectors.Gateway.ConnectorPolicyStore(System.IO.Path.Combine(root, "connector-policies.json")),
                    new ConnectorConfigStore(System.IO.Path.Combine(root, "connectors.json")),
                    discovery: sp.GetService<Core.Mcp.IMcpDiscoveryService>(),
                    plugins: sp.GetService<Core.Plugins.IAgentPluginService>(),
                    permissions: sp.GetService<IToolPermissionService>(),
                    checkpoints: sp.GetService<ICheckpointService>(),
                    tasks: sp.GetService<IAgentTaskService>(),
                    artifacts: sp.GetService<IArtifactStore>(),
                    bus: sp.GetService<IDomainEventBus>());
            });

            return services;
        }
    }
}
