using System;
using System.IO;
using Microsoft.Extensions.DependencyInjection;
using LLATIA.Core.Ai;
using LLATIA.Core.Context;
using LLATIA.Core.Events;
using LLATIA.Core.Memory;
using LLATIA.Services;

namespace LLATIA.Startup
{
    public static class TiallaRollingContextStartup
    {
        public static IServiceCollection AddTiallaRollingContext(this IServiceCollection services, AppSettings settings)
        {
            services.AddSingleton<ISessionCompactionStore>(sp =>
            {
                var store = sp.GetService<AppSettingsStore>();
                var baseDir = store is not null ? Path.GetDirectoryName(store.FilePath) : null;
                var dir = Path.Combine(string.IsNullOrWhiteSpace(baseDir) ? "." : baseDir!, "compaction");
                return new SessionCompactionStore(dir);
            });

            services.AddSingleton<IConversationSummarizer>(sp =>
                new EngineConversationSummarizer(sp.GetService<IAiEngine>()));

            services.AddSingleton<RollingContextArchiver>(sp =>
                new RollingContextArchiver(
                    sp.GetRequiredService<MemoryStore>(),
                    sp.GetService<IMemoryExtractor>()));

            services.AddSingleton<IConversationCompactionService>(sp =>
            {
                var archiver = sp.GetRequiredService<RollingContextArchiver>();
                var engineMgr = sp.GetService<LlamaEngineManager>();
                return new ConversationCompactionService(
                    sp.GetRequiredService<ISessionCompactionStore>(),
                    sp.GetRequiredService<IConversationSummarizer>(),
                    tokenCounter: s => MemoryStore.EstimateTokens(s),
                    archive: archiver.ArchiveAsync,
                    engineReset: convId =>
                    {
                        if (engineMgr is null || !Guid.TryParse(convId, out var gid)) return false;
                        try { engineMgr.ForgetConversation(gid); return true; } catch { return false; }
                    },
                    bus: sp.GetService<IDomainEventBus>(),
                    policy: ContextCompactionPolicy.Default);
            });

            services.AddSingleton<IContextSummaryProvider>(sp => sp.GetRequiredService<IConversationCompactionService>());
            return services;
        }
    }
}
