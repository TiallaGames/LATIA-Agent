using Microsoft.Extensions.DependencyInjection;
using LLATIA.Core.Artifacts;
using LLATIA.Core.Events;
using LLATIA.Core.Persona;
using LLATIA.Services;

namespace LLATIA.Startup
{
    public static class TiallaPromptPreviewStartup
    {
        public static IServiceCollection AddTiallaPromptPreview(this IServiceCollection services, AppSettings settings)
        {
            services.AddSingleton<IPromptPreviewService>(sp => new PromptPreviewService(
                personas: sp.GetService<IPersonaService>(),
                profiles: sp.GetService<IPersonaProfileService>(),
                bundles: sp.GetService<IPersonaBundleService>(),
                tokens: sp.GetService<Core.Tokens.ITokenAccountingService>(),
                templateKindProvider: () => settings.PromptTemplateOverride == "Auto"
                    ? "Auto (detected at model load)"
                    : settings.PromptTemplateOverride,
                routeSummaryProvider: () =>
                {
                    var router = sp.GetService<Core.Ai.Routing.IModelRouter>();
                    if (router is null) return null;
                    try
                    {
                        var d = router.Decide(Core.Ai.Routing.ModelRouteRequest.For(Core.Ai.Routing.ModelRouteKind.Chat));
                        return d.IsSatisfied ? d.EndpointId : d.Reason;
                    }
                    catch { return null; }
                },
                artifacts: sp.GetService<IArtifactStore>(),
                bus: sp.GetService<IDomainEventBus>()));

            return services;
        }
    }
}
