
using System;
using System.Net.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using LLATIA.Core.Agents;
using LLATIA.Core.Agentic;
using LLATIA.Core.Ai;
using LLATIA.Core.Artifacts;
using LLATIA.Core.Checkpoints;
using LLATIA.Core.Events;
using LLATIA.Core.Memory;
using LLATIA.Core.Memory.Curator;
using LLATIA.Core.Memory.Feedback;
using LLATIA.Core.Memory.TemporalGraph;
using LLATIA.Core.Permissions;
using LLATIA.Core.Persona;
using LLATIA.Core.Web;

namespace LLATIA.Core;

public static class HostServiceRegistration
{
    public static IServiceCollection AddLLATIAHost(this IServiceCollection services)
    {
        services.AddSingleton<HttpClient>(_ => new HttpClient());

        services.AddSingleton<IAgentTaskService>(sp => new AgentTaskService(
            sp.GetService<IDomainEventBus>(),
            correlation: sp.GetService<Correlation.ICorrelationContextAccessor>()));

        services.AddSingleton<IAgentTaskStore>(sp =>
        {
            var memPath = Opt(sp).DatabasePath;
            var dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(memPath)) ?? ".";
            return new LiteDbAgentTaskStore(System.IO.Path.Combine(dir, "tialla-agent-tasks.db"));
        });

        services.AddSingleton<Correlation.CorrelationContextService>(_ => new Correlation.CorrelationContextService());
        services.AddSingleton<Correlation.ICorrelationContextAccessor>(sp => sp.GetRequiredService<Correlation.CorrelationContextService>());
        services.AddSingleton<Correlation.ICorrelationContextFactory>(sp => sp.GetRequiredService<Correlation.CorrelationContextService>());

        services.AddSingleton<IDomainEventBus>(sp => new DomainEventBus(sp,
            correlationAccessor: sp.GetService<Correlation.ICorrelationContextAccessor>(),
            correlationFactory: sp.GetService<Correlation.ICorrelationContextFactory>()));

        services.AddSingleton<Correlation.ICorrelationGroupProvider>(sp =>
            new Correlation.CorrelationGroupProvider(sp.GetRequiredService<IDomainEventBus>()));

        services.AddSingleton<Scheduling.IAgentResourceScheduler>(sp =>
            new Scheduling.AgentResourceScheduler(bus: sp.GetService<IDomainEventBus>()));

        services.AddSingleton<ICheckpointService>(sp => new CheckpointService(
            sp.GetService<IDomainEventBus>(),
            sp.GetService<IArtifactStore>()));

        services.AddSingleton<IToolPermissionService>(sp => new ToolPermissionService(
            sp.GetService<IAgentTaskService>(), sp.GetService<ICheckpointService>()));

        services.AddSingleton<MemoryStore>(sp => new MemoryStore(Opt(sp).DatabasePath, sp.GetService<IDomainEventBus>()));
        services.AddSingleton<ITemporalMemoryGraph>(sp => new LiteDbTemporalMemoryGraph(
            sp.GetRequiredService<MemoryStore>(),
            sp.GetService<IDomainEventBus>()));
        services.AddSingleton<Memory.MemoryGraph.ICausalMemoryGraph>(sp =>
            new Memory.MemoryGraph.LiteDbCausalMemoryGraph(
                sp.GetRequiredService<MemoryStore>(),
                sp.GetService<IDomainEventBus>()));

        services.AddSingleton<IUserFeedbackService>(sp =>
        {
            var memPath = Opt(sp).DatabasePath;
            var dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(memPath)) ?? ".";
            return new UserFeedbackService(
                System.IO.Path.Combine(dir, "tialla-user-feedback.db"),
                store: sp.GetService<MemoryStore>(),
                checkpoints: sp.GetService<ICheckpointService>(),
                permissions: sp.GetService<IToolPermissionService>(),
                bus: sp.GetService<IDomainEventBus>(),
                artifacts: sp.GetService<IArtifactStore>());
        });

        services.AddSingleton<IMemoryRanker, KeywordMemoryRanker>();
        services.AddSingleton<ISemanticSearchProvider>(sp => new BruteForceSemanticSearchProvider(sp.GetRequiredService<MemoryStore>()));
        services.AddSingleton<IRagService>(sp =>
            new RagService(
                sp.GetRequiredService<MemoryStore>(),
                sp.GetRequiredService<IMemoryRanker>(),
                sp.GetService<IEmbeddingProvider>(),
                sp.GetService<ISemanticSearchProvider>(),
                sp.GetService<IDomainEventBus>(),
                sp.GetService<IUserFeedbackService>(),
                sp.GetService<Memory.Rerank.IRerankerProvider>(),
                sp.GetService<Learning.IAgentLearningService>(),
                sp.GetService<ITemporalMemoryGraph>(),
                sp.GetService<Memory.MemoryGraph.ICausalMemoryGraph>()));
        services.AddSingleton<Memory.Prompts.IMemoryPromptLibrary>(_ => new Memory.Prompts.MemoryPromptLibrary());
        services.AddSingleton<ContextAssembler>(sp =>
            new ContextAssembler(
                sp.GetRequiredService<MemoryStore>(),
                sp.GetRequiredService<IRagService>(),
                sp.GetService<Memory.Prompts.IMemoryPromptLibrary>(),
                sp.GetService<Context.IContextSummaryProvider>()));

        services.AddSingleton<IMemoryCurator>(sp =>
            new MemoryCurator(
                sp.GetRequiredService<MemoryStore>(),
                policy: null,
                bus: sp.GetService<IDomainEventBus>(),
                checkpoints: sp.GetService<ICheckpointService>(),
                permissions: sp.GetService<IToolPermissionService>(),
                tasks: sp.GetService<IAgentTaskService>(),
                artifacts: sp.GetService<IArtifactStore>(),
                feedback: sp.GetService<IUserFeedbackService>()));

        services.AddSingleton<IPersonaDeletionTombstoneStore>(sp =>
            new PersonaDeletionTombstoneStore(Opt(sp).PersonaDirectory));
        services.AddSingleton<PersonaManager>(sp => new PersonaManager(
            tombstones: sp.GetRequiredService<IPersonaDeletionTombstoneStore>()));
        services.AddSingleton<IPersonaService>(sp => sp.GetRequiredService<PersonaManager>());
        services.AddSingleton<ICharacterPresentationService, CharacterPresentationService>();


        services.AddSingleton<PersonaFileLoader>();
        services.AddHostedService(sp => sp.GetRequiredService<PersonaFileLoader>());
        services.AddSingleton<LoraWrapper>(sp =>
        {
            var o = Opt(sp);
            var baseLocal = o.HasLocal
                ? o.BuildBaseLocalOptions()
                : new LlamaEngineOptions { ModelPath = o.Local?.ModelPath ?? string.Empty };
            return new LoraWrapper(baseLocal);
        });

        services.AddSingleton<SharedModelHost>();


        services.AddSingleton<AiEngineFactory>(sp =>
        {
            var o = Opt(sp);
            return new AiEngineFactory(
                localOptions: o.HasLocal ? o.BuildBaseLocalOptions() : null,
                cloudOptions: o.HasCloud ? o.BuildCloudOptions() : null,
                sharedHttp: sp.GetRequiredService<HttpClient>(),
                sharedHost: sp.GetRequiredService<SharedModelHost>());
        });

        services.AddSingleton<PromptPipelineInterceptor>(sp =>
            new PromptPipelineInterceptor(
                () => sp.GetRequiredService<AiEngineFactory>().GetRequired(),
                sp.GetRequiredService<IPersonaService>()));

        services.AddSingleton<LLATIA.Core.Ai.Resources.IInteractiveInferenceGate>(sp =>
            new LLATIA.Core.Ai.Resources.InteractiveInferenceGate(bus: sp.GetService<IDomainEventBus>()));

        services.AddSingleton<IAiEngine>(sp =>
        {
            var inner = BuildBackgroundEngine(
                Opt(sp), sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<SharedModelHost>(),
                sp.GetService<LLATIA.Core.Ai.Contexts.IAiContextPool>(),
                sp.GetService<LLATIA.Core.Ai.Resources.IInferenceResourceBudgetService>());
            var gate = sp.GetService<LLATIA.Core.Ai.Resources.IInteractiveInferenceGate>();
            return gate is null ? inner : new InteractivePriorityAiEngine(inner, gate, "background-memory");
        });

        services.AddSingleton<IMemoryExtractor>(sp => new MemoryExtractor(
            sp.GetRequiredService<IAiEngine>(),
            options: null,
            promptLibrary: sp.GetService<Memory.Prompts.IMemoryPromptLibrary>()));
        services.AddSingleton<MemoryIngestionService>(sp =>
            new MemoryIngestionService(
                sp.GetRequiredService<MemoryStore>(),
                sp.GetRequiredService<IMemoryExtractor>(),
                embeddings: sp.GetService<IEmbeddingProvider>(),
                router: sp.GetService<LLATIA.Core.Ai.Routing.IModelRouter>(),
                scheduler: sp.GetService<LLATIA.Core.Ai.Scheduling.IInferenceScheduler>(),
                piiScrubber: sp.GetService<Privacy.IPiiScrubber>(),
                bus: sp.GetService<IDomainEventBus>(),
                writeGate: sp.GetService<Trust.IMemoryWriteGate>()));

        services.AddSingleton<IDreamingMemorySynthesisService>(sp =>
            new DreamingMemorySynthesisService(
                sp.GetRequiredService<MemoryStore>(),
                prompts: sp.GetService<Memory.Prompts.IMemoryPromptLibrary>(),
                engine: sp.GetService<IAiEngine>(),
                curator: sp.GetService<IMemoryCurator>(),
                feedback: sp.GetService<IUserFeedbackService>(),
                artifacts: sp.GetService<IArtifactStore>(),
                tasks: sp.GetService<IAgentTaskService>(),
                bus: sp.GetService<IDomainEventBus>(),
                ingestion: sp.GetService<MemoryIngestionService>()));
        services.AddHostedService(sp => (DreamingMemorySynthesisService)sp.GetRequiredService<IDreamingMemorySynthesisService>());

        services.AddSingleton<Privacy.IPiiScrubber>(sp =>
            new Privacy.PiiScrubber(bus: sp.GetService<IDomainEventBus>()));

        services.AddSingleton<CorpusReembedder>(sp =>
            new CorpusReembedder(sp.GetRequiredService<MemoryStore>(), sp.GetRequiredService<IEmbeddingProvider>()));

        services.AddSingleton<WebScraperService>(_ => new WebScraperService());
        services.AddSingleton<SearchContentPruner>(_ => new SearchContentPruner());
        services.AddSingleton<SearchOrchestrator>(sp =>
            new SearchOrchestrator(
                sp.GetRequiredService<WebScraperService>(),
                sp.GetRequiredService<SearchContentPruner>(),
                queryRewriter: sp.GetRequiredService<IAiEngine>(),
                contentCache: sp.GetService<IWebContentCache>(),
                boundary: sp.GetService<ToolObservationBoundary>()));

        services.AddSingleton<AppDaemon>();
        services.AddHostedService(sp => sp.GetRequiredService<AppDaemon>());

        return services;
    }

    private static TiallaHostOptions Opt(IServiceProvider sp) =>
        sp.GetRequiredService<IOptions<TiallaHostOptions>>().Value;

    private static IAiEngine BuildBackgroundEngine(TiallaHostOptions o, HttpClient http, SharedModelHost shared,
        LLATIA.Core.Ai.Contexts.IAiContextPool? pool = null,
        LLATIA.Core.Ai.Resources.IInferenceResourceBudgetService? resources = null) => o.BackgroundEngine switch
    {
        BackgroundEngineMode.None  => new NullAiEngine(),
        BackgroundEngineMode.Cloud => o.HasCloud ? new CloudAiEngine(o.BuildCloudOptions(), http) : BackgroundSharedEngine(shared, pool, resources),
        BackgroundEngineMode.Local => o.HasLocal ? BackgroundLocalEngine(o, shared, pool, resources) : BackgroundSharedEngine(shared, pool, resources),
        _                          => o.HasCloud ? new CloudAiEngine(o.BuildCloudOptions(), http)
                                    : o.HasLocal ? BackgroundLocalEngine(o, shared, pool, resources)
                                    : BackgroundSharedEngine(shared, pool, resources)
    };

    private static IAiEngine BackgroundLocalEngine(TiallaHostOptions o, SharedModelHost shared,
        LLATIA.Core.Ai.Contexts.IAiContextPool? pool,
        LLATIA.Core.Ai.Resources.IInferenceResourceBudgetService? resources)
    {
        return BackgroundSharedEngine(shared, pool, resources);
    }

    private static SharedWeightsAiEngine BackgroundSharedEngine(SharedModelHost shared,
        LLATIA.Core.Ai.Contexts.IAiContextPool? pool,
        LLATIA.Core.Ai.Resources.IInferenceResourceBudgetService? resources) =>
        new(shared, pool, resources,
            LLATIA.Core.Ai.Resources.InferenceResourceClass.BackgroundCpuTask,
            "background-memory",
            contextTokenCap: 4096);

}
