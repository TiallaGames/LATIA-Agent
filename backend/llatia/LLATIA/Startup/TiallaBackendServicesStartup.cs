using Microsoft.Extensions.DependencyInjection;
using LLATIA.Services;
using LLATIA.Services.Media;

namespace LLATIA.Startup
{
    public static class TiallaBackendServicesStartup
    {
        public static IServiceCollection AddTiallaBackendServices(this IServiceCollection services)
        {
            services.AddSingleton<ModelScannerService>();
            services.AddSingleton<HardwareMonitorService>();
            services.AddSingleton<IMediaServiceHost, MediaServiceHost>();
            services.AddSingleton<IComfyUiClient>(_ => new ComfyUiClient());
            services.AddSingleton<IVoiceSynthesisClient>(_ => new VoiceSynthesisClient());
            services.AddSingleton<IExternalMediaProviderRegistry, ExternalMediaProviderRegistry>();
            services.AddSingleton<IOpenAiImageGenerationClient, OpenAiImageGenerationClient>();
            services.AddSingleton<ISeedanceVideoGenerationClient, SeedanceVideoGenerationClient>();


            return services;
        }
    }
}
