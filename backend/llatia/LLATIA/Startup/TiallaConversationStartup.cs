using System;
using System.Collections.Generic;
using Microsoft.Extensions.DependencyInjection;
using LLATIA.Core.Agentic;
using LLATIA.Core.Ai;
using LLATIA.Core.Conversation;
using LLATIA.Core.Events;
using LLATIA.Core.Memory;
using LLATIA.Core.Research;
using LLATIA.Core.Subagents;
using LLATIA.Core.Web;
using LLATIA.Services;

namespace LLATIA.Startup
{
    public static class TiallaConversationStartup
    {
        public static IServiceCollection AddTiallaConversation(this IServiceCollection services, AppSettings settings)
        {
            services.AddSingleton<IConversationOrchestrator>(sp =>
            {
                var chatFactory = sp.GetService<AiEngineFactory>();
                var agentic = sp.GetService<AgenticSearchEngine>();
                var assembler = sp.GetService<ContextAssembler>();
                var background = sp.GetService<IAiEngine>();
                var search = sp.GetService<SearchOrchestrator>();
                var research = sp.GetService<IResearchOrchestrator>();
                var subagents = sp.GetService<ISubagentCoordinator>();

                ConversationCapabilitySnapshot Snapshot() => new()
                {
                    ChatEngineReady = SafeReady(chatFactory?.Current) || SafeReady(background),
                    AgenticEngineReady = SafeReady(agentic),
                    MemoryAvailable = settings.AllowRag,
                    WebSearchAllowed = settings.AllowWebSearch && search is not null,
                    BrowserAllowed = settings.BrowserAutomationEnabled,
                    WorkspaceAvailable = !string.IsNullOrWhiteSpace(settings.AgenticWorkspaceRoot),
                    McpToolsAvailable = sp.GetService<Core.Connectors.IAgentConnectorService>() is not null,
                    ResearchAvailable = research is not null && settings.AllowWebSearch,
                    SubagentsAvailable = settings.SubagentsEnabled && subagents is not null,
                    LocalOnly = false,
                    CloudAllowed = false,
                    ApprovalsEnabled = settings.PermissionApprovalsEnabled,
                };

                var adapters = new List<IConversationModeAdapter>
                {
                    new ChatModeAdapter(ConversationExecutionMode.DirectChat, assembler, background),
                    new ChatModeAdapter(ConversationExecutionMode.ChatWithMemory, assembler, background),
                    new ChatModeAdapter(ConversationExecutionMode.ChatWithWebContext, assembler, background, search),
                    new ChatModeAdapter(ConversationExecutionMode.OfflineFallback, assembler, background),
                    new AgenticModeAdapter(agentic, assembler),
                    new ResearchModeAdapter(research, assembler),
                    new SubagentModeAdapter(subagents, assembler),
                };

                return new ConversationOrchestrator(
                    Snapshot,
                    adapters,
                    policy: null,
                    securityPolicy: sp.GetService<Core.Security.ISecurityPolicyCenter>(),
                    agentTasks: sp.GetService<Core.Agents.IAgentTaskService>(),
                    bus: sp.GetService<IDomainEventBus>());
            });

            return services;

            static bool SafeReady(IAiEngine? engine)
            {
                try { return engine is { IsReady: true }; } catch { return false; }
            }
        }
    }
}
