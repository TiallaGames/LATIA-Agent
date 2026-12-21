using System;
using System.Collections.Generic;
using Microsoft.Extensions.DependencyInjection;
using LLATIA.Core.Lifecycle;

namespace LLATIA.Services.Lifecycle
{
    public static class AppLifecycleParticipants
    {
        public static IReadOnlyList<IHostedLifecycleParticipant> Build(AppSettings settings, IServiceProvider sp)
        {
            return new List<IHostedLifecycleParticipant>
            {
                P("settings.store", "Settings store", required: true,
                    LifecyclePhase.InitializeStorage, LifecyclePhase.FlushStores,
                    () => sp.GetService<AppSettingsStore>() is not null ? S.Ready : S.Failed),

                P("memory.store", "Memory database", required: true,
                    LifecyclePhase.InitializeMemory, LifecyclePhase.FlushStores,
                    () => sp.GetService<Core.Memory.MemoryStore>() is not null ? S.Ready : S.Failed),

                P("config.validation", "Configuration", required: true,
                    LifecyclePhase.ValidateConfiguration, LifecyclePhase.CompleteShutdown,
                    () =>
                    {
                        var report = sp.GetService<Core.Validation.IConfigurationValidator>()?.LatestReport;
                        if (report is null) return S.Initializing;
                        if (report.CriticalCount > 0) return S.Degraded;
                        return S.Ready;
                    }),

                P("artifact.store", "Artifact & trace store", required: false,
                    LifecyclePhase.InitializeStorage, LifecyclePhase.FlushStores,
                    () => sp.GetService<Core.Artifacts.ArtifactTraceStore>() is not null ? S.Ready : S.Unavailable),

                P("ai.engine", "Chat model", required: false,
                    LifecyclePhase.InitializeAi, LifecyclePhase.DisposeModel,
                    () =>
                    {
                        var engine = sp.GetService<LlamaEngineManager>();
                        if (engine is null) return S.Unavailable;
                        return engine.State switch
                        {
                            EngineState.Ready or EngineState.Inferring => S.Ready,
                            EngineState.Loading => S.Initializing,
                            _ => S.Unavailable,
                        };
                    }),

                P("api.server", "Local API server", required: false,
                    LifecyclePhase.StartLocalApi, LifecyclePhase.StopLocalApi,
                    () =>
                    {
                        if (!settings.EnableLocalApi) return S.Unavailable;
                        var server = sp.GetService<Server.OpenAiServerService>();
                        if (server is null) return S.Failed;
                        return server.IsListening ? S.Ready : S.Failed;
                    }),

                P("connector.gateway", "Connector gateway", required: false,
                    LifecyclePhase.InitializeExtensions, LifecyclePhase.StopConnectors,
                    () =>
                    {
                        var gateway = sp.GetService<Core.Connectors.Gateway.IConnectorGateway>();
                        if (gateway is null) return S.Unavailable;
                        var errors = sp.GetService<Core.Connectors.IAgentConnectorService>()?.Errors.Count ?? 0;
                        return errors > 0 ? S.Degraded : S.Ready;
                    }),

                P("plugin.registry", "Plugin registry", required: false,
                    LifecyclePhase.InitializeExtensions, LifecyclePhase.CompleteShutdown,
                    () => sp.GetService<Core.Plugins.IAgentPluginService>() is not null ? S.Ready : S.Unavailable),

                P("automation.scheduler", "Automation scheduler", required: false,
                    LifecyclePhase.StartBackgroundServices, LifecyclePhase.ShutdownBackgroundServices,
                    () => sp.GetService<Core.Automations.IAutomationScheduler>() is not null ? S.Ready : S.Unavailable),

                P("subagents.supervisor", "Subagent supervisor", required: false,
                    LifecyclePhase.InitializeAgentRuntime, LifecyclePhase.ShutdownBackgroundServices,
                    () => sp.GetService<Core.Subagents.ISubagentSupervisor>() is not null ? S.Ready : S.Unavailable),

                P("browser.automation", "Browser automation", required: false,
                    LifecyclePhase.InitializeAgentRuntime, LifecyclePhase.ShutdownBackgroundServices,
                    () =>
                    {
                        if (!settings.BrowserAutomationEnabled) return S.Unavailable;
                        return sp.GetService<Core.Browser.IBrowserAutomationService>() is not null ? S.Ready : S.Failed;
                    }),

                P("persona.profiles", "Persona profiles", required: false,
                    LifecyclePhase.InitializePersona, LifecyclePhase.CompleteShutdown,
                    () => sp.GetService<Core.Persona.IPersonaProfileService>() is not null ? S.Ready : S.Unavailable),

                P("voice.pipeline", "Voice pipeline", required: false,
                    LifecyclePhase.InitializePersona, LifecyclePhase.CompleteShutdown,
                    () =>
                    {
                        if (sp.GetService<Core.Voice.ITtsService>() is null) return S.Unavailable;
                        var hasProvider = sp.GetService<Core.Voice.ITtsProvider>() is not null
                                          || sp.GetService<Core.Voice.ISpeechToTextProvider>() is not null;
                        return hasProvider ? S.Ready : S.Unavailable;
                    }),

                P("health.service", "Health service", required: false,
                    LifecyclePhase.StartBackgroundServices, LifecyclePhase.CompleteShutdown,
                    () => sp.GetService<Core.Health.IHealthService>() is not null ? S.Ready : S.Unavailable),

                P("background.supervisor", "Background task supervisor", required: false,
                    LifecyclePhase.StartBackgroundServices, LifecyclePhase.ShutdownBackgroundServices,
                    () =>
                    {
                        var supervisor = sp.GetService<Core.Background.IBackgroundTaskSupervisor>();
                        if (supervisor is null) return S.Unavailable;
                        return supervisor.IsRunning ? S.Ready : S.Initializing;
                    }),
            };
        }


        private static class S
        {
            public const ServiceLifecycleState Ready = ServiceLifecycleState.Ready;
            public const ServiceLifecycleState Initializing = ServiceLifecycleState.Initializing;
            public const ServiceLifecycleState Degraded = ServiceLifecycleState.Degraded;
            public const ServiceLifecycleState Unavailable = ServiceLifecycleState.Unavailable;
            public const ServiceLifecycleState Failed = ServiceLifecycleState.Failed;
        }

        private static DelegateLifecycleParticipant P(string id, string name, bool required,
            LifecyclePhase startPhase, LifecyclePhase stopPhase, Func<ServiceLifecycleState> getState) =>
            new(new LifecycleParticipant(id, name, required, startPhase, stopPhase), getState);
    }
}
