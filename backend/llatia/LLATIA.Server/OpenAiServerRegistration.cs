using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using LLATIA.Core.Agents;
using LLATIA.Core.Permissions;
using LLATIA.Core.Ai;
using LLATIA.Core.Ai.Routing;

namespace LLATIA.Server;

public static class OpenAiServerRegistration
{
    public static IServiceCollection AddLLATIAOpenAiServer(
        this IServiceCollection services,
        OpenAiServerOptions options,
        Func<IServiceProvider, IAiEngine>? engineSelector = null,
        Func<IServiceProvider, IAiEngine?>? agenticSelector = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);

        services.AddSingleton(options);
        services.AddSingleton<ILocalApiRateLimiter>(sp => new LocalApiRateLimiter(
            policy: null,
            bus: sp.GetService<LLATIA.Core.Events.IDomainEventBus>()));
        services.AddSingleton(sp =>
        {
            var engine = engineSelector?.Invoke(sp) ?? sp.GetRequiredService<IAiEngine>();
            var agentic = agenticSelector?.Invoke(sp);
            var log = sp.GetService<ILogger<OpenAiServerService>>();
            var agentTasks = sp.GetService<IAgentTaskService>();
            var permissions = sp.GetService<IToolPermissionService>();
            var embeddings = sp.GetService<LLATIA.Core.Memory.EmbeddingGateway>();
            var tokens = sp.GetService<LLATIA.Core.Tokens.ITokenAccountingService>();
            var resources = sp.GetService<LLATIA.Core.Ai.Resources.IInferenceResourceBudgetService>();
            var limiter = sp.GetService<ILocalApiRateLimiter>();
            var cancellation = sp.GetService<LLATIA.Core.Ai.Cancellation.IInferenceCancellationTracker>();
            var orchestrator = sp.GetService<LLATIA.Core.Conversation.IConversationOrchestrator>();
            var shuttingDown = (Func<bool>)(() =>
                sp.GetService<LLATIA.Core.Shutdown.IShutdownCoordinator>()?.IsShutdownActive == true);
            var securityGateway = sp.GetService<LLATIA.Core.Api.ILocalApiSecurityGateway>();
            var executionContexts = sp.GetService<LLATIA.Core.Execution.IExecutionContextFactory>();
            var modelEndpoints = sp.GetService<IModelRouter>()?.Registry;
            var sessionApi = sp.GetService<IAgentSessionApi>();
            var companionApi = sp.GetService<LLATIA.Core.Api.ICompanionAgentApi>();
            return new OpenAiServerService(engine, options, log, agentic, agentTasks, permissions, embeddings, tokens, resources, limiter, cancellation, orchestrator, shuttingDown, securityGateway, executionContexts, modelEndpoints, sessionApi, companionApi);
        });
        services.AddHostedService(sp => sp.GetRequiredService<OpenAiServerService>());

        return services;
    }
}
