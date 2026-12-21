using System;
using System.Net.Http;
using Microsoft.Extensions.DependencyInjection;
using LLATIA.Core;
using LLATIA.Core.Agents;
using LLATIA.Core.Ai;
using LLATIA.Core.Agentic;
using LLATIA.Core.Artifacts;
using LLATIA.Core.Events;
using LLATIA.Core.Hardware;
using LLATIA.Core.Memory;
using LLATIA.Core.Permissions;
using LLATIA.Services;

namespace LLATIA.Startup
{
    public static class TiallaAiServicesStartup
    {
        public static IServiceCollection AddTiallaAiServices(this IServiceCollection services, AppSettings settings)
        {

            services.AddSingleton<LlamaEngineManager>();
            services.AddSingleton<ModelPersistenceService>();
            services.AddSingleton<PerformanceMemoryService>();
            services.AddSingleton<CompanionModelProfileService>();
            services.AddSingleton<CompanionProfileMigrationService>();
            services.AddSingleton<IVramProbe, WindowsVramProbe>();

            services.AddSingleton(sp =>
            {
                var host = sp.GetRequiredService<SharedModelHost>();
                return new EngineLifecycleManager(
                    engineFactory: async ct =>
                    {
                        var options = host.CurrentOptions
                            ?? throw new InvalidOperationException("No model is loaded for local inference — load one in the companion first.");
                        var apiEngine = new LlamaServerEngine(options, host);
                        await apiEngine.InitializeAsync(ct).ConfigureAwait(false);
                        return apiEngine;
                    },
                    idleTimeout: TimeSpan.FromMinutes(5));
            });

            services.AddSingleton<Core.Evals.IEvalHarness>(sp =>
            {
                var root = LLATIA.Services.BackendStoragePaths.DocumentsDirectory;
                return new Core.Evals.EvalHarness(
                    new Core.Evals.EvalFixtureLoader(System.IO.Path.Combine(root, "Evals")),
                    new Core.Evals.EvalPolicyStore(System.IO.Path.Combine(root, "eval-policy.json")),
                    router: sp.GetService<Core.Ai.Routing.IModelRouter>(),
                    liveLocalEngine: sp.GetService<IAiEngine>(),
                    tasks: sp.GetService<IAgentTaskService>(),
                    artifacts: sp.GetService<IArtifactStore>(),
                    bus: sp.GetService<IDomainEventBus>(),
                    retrievalDiagnostics: sp.GetService<Core.Memory.IRagService>() as Core.Memory.IRetrievalDiagnostics,
                    tokenCounter: sp.GetService<Core.Tokens.ITokenAccountingService>(),
                    replayStore: sp.GetService<Core.Evals.IRecordedAgentReplayStore>());
            });

            services.AddSingleton<Core.Ai.Contexts.IAiContextPool>(sp =>
            {
                var root = LLATIA.Services.BackendStoragePaths.DocumentsDirectory;
                return new Core.Ai.Contexts.AiContextPool(
                    new Core.Ai.Contexts.AiContextPoolPolicyStore(System.IO.Path.Combine(root, "context-pool.json")),
                    bus: sp.GetService<IDomainEventBus>());
            });

            services.AddSingleton<Core.Ai.Scheduling.IInferenceScheduler>(sp =>
            {
                var root = LLATIA.Services.BackendStoragePaths.DocumentsDirectory;
                return new Core.Ai.Scheduling.InferenceScheduler(
                    new Core.Ai.Scheduling.InferenceSchedulerPolicyStore(System.IO.Path.Combine(root, "inference-scheduler.json")),
                    bus: sp.GetService<IDomainEventBus>(),
                    tasks: sp.GetService<IAgentTaskService>(),
                    router: sp.GetService<Core.Ai.Routing.IModelRouter>());
            });

            services.AddSingleton<Core.Ai.Providers.IAiProviderFactory>(sp =>
                new Core.Ai.Providers.AiProviderFactory(sp.GetRequiredService<HttpClient>()));
            services.AddSingleton<Core.Ai.Providers.IAiProviderRegistry>(sp =>
            {
                var root = LLATIA.Services.BackendStoragePaths.DocumentsDirectory;
                return new Core.Ai.Providers.AiProviderRegistry(
                    new Core.Ai.Providers.AiProviderEndpointStore(System.IO.Path.Combine(root, "ai-providers.json")),
                    new Core.Ai.Providers.AiProviderKeyStore(System.IO.Path.Combine(root, "ai-provider-keys.bin")),
                    sp.GetRequiredService<Core.Ai.Providers.IAiProviderFactory>(),
                    sp.GetRequiredService<HttpClient>(),
                    legacyCloud: () =>
                    {
                        var o = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<TiallaHostOptions>>().Value;
                        return o.HasCloud ? o.BuildCloudOptions() : null;
                    },
                    permissions: sp.GetService<IToolPermissionService>(),
                    bus: sp.GetService<IDomainEventBus>());
            });

            services.AddSingleton<Core.Ai.Routing.IModelRouter>(sp =>
            {
                var root = LLATIA.Services.BackendStoragePaths.DocumentsDirectory;
                var store = new Core.Ai.Routing.ModelRoutePolicyStore(System.IO.Path.Combine(root, "model-routing.json"));
                var registry = new Core.Ai.Routing.ModelEndpointRegistry(
                    chatEngine: () => sp.GetRequiredService<AiEngineFactory>().Current,
                    agenticEngine: () => sp.GetService<AgenticSearchEngine>(),
                    embeddings: sp.GetService<IEmbeddingProvider>(),
                    policy: store.Get,
                    sharedWeights: true,
                    providers: sp.GetService<Core.Ai.Providers.IAiProviderRegistry>());
                return new Core.Ai.Routing.ModelRouter(store, registry,
                    bus: sp.GetService<IDomainEventBus>(),
                    tasks: sp.GetService<IAgentTaskService>());
            });
            services.AddSingleton<Core.Ai.Routing.ModelRouteAgenticBridge>(sp =>
                new Core.Ai.Routing.ModelRouteAgenticBridge(
                    sp.GetRequiredService<Core.Ai.Routing.IModelRouter>(),
                    sp.GetRequiredService<IDomainEventBus>()));

            return services;
        }
    }
}
