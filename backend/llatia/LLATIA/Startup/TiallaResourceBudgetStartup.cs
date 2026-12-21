using System.IO;
using Microsoft.Extensions.DependencyInjection;
using LLATIA.Core.Ai;
using LLATIA.Core.Ai.Resources;
using LLATIA.Core.Events;
using LLATIA.Core.Hardware;
using LLATIA.Services;

namespace LLATIA.Startup
{
    public static class TiallaResourceBudgetStartup
    {
        public static IServiceCollection AddTiallaResourceBudget(this IServiceCollection services, AppSettings settings)
        {
            services.AddSingleton<IInferenceResourceBudgetService>(sp => new ResourceBudgetService(
                policy: new ResourceBudgetPolicy(),
                vramProbe: () =>
                {
                    if (settings.VramBudgetGb > 0) return (settings.VramBudgetGb, "(manual budget)");
                    var reading = sp.GetService<IVramProbe>()?.Detect();
                    return reading is { } r && r.TotalGb > 0 ? (r.TotalGb, r.AdapterName) : null;
                },
                loadedModelInfo: () =>
                {
                    var manager = sp.GetService<LlamaEngineManager>();
                    var engine = sp.GetService<AiEngineFactory>()?.Current as LlamaServerEngine;
                    if (manager?.LoadedModelPath is not { } path || engine is null) return null;
                    long bytes = 0;
                    try { bytes = new FileInfo(path).Length; } catch {                                           }
                    return (bytes, engine.ContextSize, 0);
                },
                bus: sp.GetService<IDomainEventBus>()));
            return services;
        }
    }
}
