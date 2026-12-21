using Microsoft.Extensions.DependencyInjection;
using LLATIA.Core.Ai.Prompting;
using LLATIA.Services;

namespace LLATIA.Startup
{
    public static class TiallaPromptTemplatesStartup
    {
        public static IServiceCollection AddTiallaPromptTemplates(this IServiceCollection services, AppSettings settings)
        {
            services.AddSingleton<IPromptTemplateDetector>(_ =>
                new PromptTemplateDetector(overrideProvider: () => settings.PromptTemplateOverride));
            return services;
        }
    }
}
