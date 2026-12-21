using Microsoft.Extensions.DependencyInjection;
using LLATIA.Core.Ai;
using LLATIA.Core.Events;
using LLATIA.Core.Tokens;

namespace LLATIA.Startup
{
    public static class TiallaTokensStartup
    {
        public static IServiceCollection AddTiallaTokenAccounting(this IServiceCollection services)
        {
            services.AddSingleton<ITokenAccountingService>(sp => new TokenAccountingService(
                exactCounter: text =>
                {
                    if (sp.GetService<AiEngineFactory>()?.Current is LlamaServerEngine local)
                        return new TokenCountResult(local.CountTokens(text), TokenAccountingMode.ExactLocalTokenizer, "local-model-vocab");
                    return null;
                },
                contextWindow: () => (sp.GetService<AiEngineFactory>()?.Current as LlamaServerEngine)?.ContextSize,
                bus: sp.GetService<IDomainEventBus>()));
            return services;
        }
    }
}
