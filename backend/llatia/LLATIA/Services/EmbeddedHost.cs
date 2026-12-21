using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using LLATIA.Core.Api;
using LLATIA.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace LLATIA.Services
{
    public static class EmbeddedHost
    {
        public static bool Requested { get; } = Array.Exists(Environment.GetCommandLineArgs(),
            a => string.Equals(a, "--embedded", StringComparison.OrdinalIgnoreCase));

        public static int Port { get; } = int.TryParse(Environment.GetEnvironmentVariable("LLATIA_EMBED_PORT"), out var p)
            && p is > 1023 and < 65536 ? p : 0;

        private static int ParentPid { get; } = int.TryParse(Environment.GetEnvironmentVariable("LLATIA_EMBED_PARENT"), out var pid)
            && pid > 0 && pid != Environment.ProcessId ? pid : 0;

        public static bool Active { get; } = Requested && Port > 0 && ParentPid > 0
            && Environment.GetEnvironmentVariable("LLATIA_EMBED_TOKEN") is { Length: >= 32 };

        internal static string? CloudAccessToken { get; } = ReadCloudToken();
        internal static string CloudModel { get; } = Environment.GetEnvironmentVariable("LLATIA_EMBED_TIALLA_MODEL") is "gpt" or "claude" ? Environment.GetEnvironmentVariable("LLATIA_EMBED_TIALLA_MODEL")! : "qwen4";

        static bool Flag(string name) => Environment.GetEnvironmentVariable(name) == "1";

        private static string? ReadCloudToken()
        {
            var token = Active ? Environment.GetEnvironmentVariable("LLATIA_EMBED_TIALLA_TOKEN") : null;
            Environment.SetEnvironmentVariable("LLATIA_EMBED_TIALLA_TOKEN", null);
            if (!string.IsNullOrEmpty(token)) LLATIA.Trust.SecretRedactor.RememberKnownSecret(token);
            return token;
        }

        public static void Start(IServiceProvider services)
        {
            var token = Environment.GetEnvironmentVariable("LLATIA_EMBED_TOKEN") ?? "";
            Environment.SetEnvironmentVariable("LLATIA_EMBED_TOKEN", null);
            try
            {
                var gateway = (LocalApiSecurityGateway)services.GetRequiredService<ILocalApiSecurityGateway>();
                gateway.RegisterEmbeddedCompanionKey(token, Environment.GetEnvironmentVariable("LLATIA_EMBED_WORKSPACE"),
                    Flag("LLATIA_EMBED_EDITS"), Flag("LLATIA_EMBED_TASK_MODEL"), Flag("LLATIA_EMBED_TERMINAL"));
                LLATIA.Trust.SecretRedactor.RememberKnownSecret(token);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Embedded] Registration failed ({ex.GetType().Name}: {ex.Message}).");
                Environment.Exit(3);
            }
            WatchParent(services.GetRequiredService<IHostApplicationLifetime>());
        }

        public static LlamaConfigModel? ReadModelConfiguration()
        {
            var model = Environment.GetEnvironmentVariable("LLATIA_EMBED_MODEL");
            if (string.IsNullOrWhiteSpace(model) || !File.Exists(model)) return null;
            var config = new LlamaConfigModel { ModelPath = model };
            if (int.TryParse(Environment.GetEnvironmentVariable("LLATIA_EMBED_GPU_LAYERS"), out var layers))
                config.GpuLayers = Math.Clamp(layers, 0, 999);
            if (int.TryParse(Environment.GetEnvironmentVariable("LLATIA_EMBED_THREADS"), out var threads))
                config.Threads = Math.Clamp(threads, 0, Environment.ProcessorCount);
            return config;
        }

        static void WatchParent(IHostApplicationLifetime lifetime)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    using var parent = Process.GetProcessById(ParentPid);
                    await parent.WaitForExitAsync().ConfigureAwait(false);
                }
                catch { }
                lifetime.StopApplication();
            });
        }
    }
}
