using Microsoft.Extensions.DependencyInjection;
using LLATIA.Core.Agentic;
using LLATIA.Core.Ai;
using LLATIA.Server;
using LLATIA.Services;

namespace LLATIA.Startup
{
    public static class TiallaLocalApiServerStartup
    {
        public static IServiceCollection AddTiallaLocalApiServer(this IServiceCollection services, AppSettings settings, bool companionOnly = false, int? embeddedPort = null)
        {
            services.AddLLATIAOpenAiServer(
                new OpenAiServerOptions { Enabled = embeddedPort is not null || settings.EnableLocalApi, CompanionOnly = companionOnly, Port = embeddedPort ?? settings.LocalApiPort, ApiKeyProvider = () => settings.LocalApiKey },
                engineSelector: sp => sp.GetRequiredService<EngineLifecycleManager>(),
                agenticSelector: sp => sp.GetService<AgenticSearchEngine>());

            return services;
        }
    }
}
