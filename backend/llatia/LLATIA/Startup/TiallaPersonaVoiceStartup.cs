using System;
using System.Collections.Generic;
using Microsoft.Extensions.DependencyInjection;
using LLATIA.Core;
using LLATIA.Core.Agents;
using LLATIA.Core.Artifacts;
using LLATIA.Core.Checkpoints;
using LLATIA.Core.Events;
using LLATIA.Core.Skills;
using LLATIA.Services;
using LLATIA.Services.Voice;

namespace LLATIA.Startup
{
    public static class TiallaPersonaServicesStartup
    {
        public static IServiceCollection AddTiallaPersonaServices(this IServiceCollection services)
        {
            services.AddSingleton<Core.Persona.IPersonaProfileService>(sp =>
            {
                var hostOptions = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<TiallaHostOptions>>().Value;
                return new Core.Persona.PersonaProfileService(
                    sp.GetRequiredService<Core.Persona.IPersonaService>(),
                    hostOptions.PersonaDirectory,
                    bus: sp.GetService<IDomainEventBus>(),
                    checkpoints: sp.GetService<ICheckpointService>(),
                    artifacts: sp.GetService<IArtifactStore>(),
                    availableTools: () => sp.GetRequiredService<Core.Agentic.AgenticToolRegistry>().AllToolNamesUnfiltered,
                    availableSkills: () =>
                    {
                        var skills = sp.GetService<IAgentSkillService>();
                        if (skills is null) return Array.Empty<string>();
                        var names = new List<string>();
                        foreach (var s in skills.Skills) names.Add(s.Id.Value);
                        return names;
                    },
                    availableConnectors: () =>
                    {
                        var gateway = sp.GetService<Core.Connectors.Gateway.IConnectorGateway>();
                        if (gateway is null) return Array.Empty<string>();
                        var names = new List<string>();
                        foreach (var session in gateway.Sessions) names.Add(session.Id.Value);
                        return names;
                    },
                    tombstones: sp.GetRequiredService<Core.Persona.IPersonaDeletionTombstoneStore>());
            });

            services.AddSingleton<Core.Persona.IPersonaLibraryService>(sp =>
            {
                var hostOptions = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<TiallaHostOptions>>().Value;
                return new Core.Persona.PersonaLibraryService(
                    sp.GetRequiredService<Core.Persona.IPersonaService>(),
                    hostOptions.PersonaDirectory,
                    profiles: sp.GetService<Core.Persona.IPersonaProfileService>(),
                    bundles: sp.GetService<Core.Persona.IPersonaBundleService>(),
                    bus: sp.GetService<IDomainEventBus>(),
                    checkpoints: sp.GetService<ICheckpointService>(),
                    artifacts: sp.GetService<IArtifactStore>(),
                    supplyChain: sp.GetService<Core.Extensions.SupplyChain.IExtensionPreInstallValidator>(),
                    tombstones: sp.GetRequiredService<Core.Persona.IPersonaDeletionTombstoneStore>());
            });

            services.AddSingleton<Core.Persona.IPersonaBundleService>(sp =>
            {
                var hostOptions = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<TiallaHostOptions>>().Value;
                return new Core.Persona.PersonaBundleService(
                    sp.GetRequiredService<Core.Persona.IPersonaService>(),
                    hostOptions.PersonaDirectory,
                    profiles: sp.GetService<Core.Persona.IPersonaProfileService>(),
                    lora: sp.GetService<Core.Persona.LoraWrapper>(),
                    bus: sp.GetService<IDomainEventBus>(),
                    checkpoints: sp.GetService<ICheckpointService>(),
                    artifacts: sp.GetService<IArtifactStore>(),
                    skills: () =>
                    {
                        var svc = sp.GetService<IAgentSkillService>();
                        if (svc is null) return Array.Empty<(string, bool, bool)>();
                        var list = new List<(string, bool, bool)>();
                        foreach (var s in svc.Skills) list.Add((s.Id.Value, s.Enabled, s.Error is null));
                        return list;
                    },
                    plugins: () =>
                    {
                        var svc = sp.GetService<Core.Plugins.IAgentPluginService>();
                        if (svc is null) return Array.Empty<(string, bool)>();
                        var list = new List<(string, bool)>();
                        foreach (var p in svc.Plugins) list.Add((p.Id.Value, p.Enabled));
                        return list;
                    },
                    connectors: () =>
                    {
                        var gateway = sp.GetService<Core.Connectors.Gateway.IConnectorGateway>();
                        if (gateway is null) return Array.Empty<(string, bool)>();
                        var list = new List<(string, bool)>();
                        foreach (var session in gateway.Sessions) list.Add((session.Id.Value, session.Enabled));
                        return list;
                    });
            });

            return services;
        }
    }

    public static class TiallaVoiceServicesStartup
    {
        public static IServiceCollection AddTiallaVoiceServices(this IServiceCollection services)
        {
            services.AddSingleton<Core.Voice.ITtsProvider>(sp =>
                new AgentTextToSpeechProvider(
                    Agent.Config.AgentHome.Resolve(),
                    configuration => sp.GetRequiredService<Services.Agent.AgentEngineHost>()
                        .CreateProviderResolverForDesktop(configuration)));
            services.AddSingleton<Core.Voice.ISpeechToTextProvider>(sp =>
                new AgentSpeechToTextProvider(
                    Agent.Config.AgentHome.Resolve(),
                    configuration => sp.GetRequiredService<Services.Agent.AgentEngineHost>()
                        .CreateProviderResolverForDesktop(configuration)));
            services.AddSingleton(sp => new Core.Voice.SpeechPipelinePolicyStore(
                System.IO.Path.Combine(LLATIA.Services.BackendStoragePaths.DocumentsDirectory, "voice-policy.json")));
            services.AddSingleton<Core.Voice.ITtsService>(sp =>
            {
                var store = sp.GetRequiredService<Core.Voice.SpeechPipelinePolicyStore>();
                return new Core.Voice.TtsService(
                    tts: sp.GetRequiredService<Core.Voice.ITtsProvider>(),
                    store: store,
                    personaVoiceProvider: () =>
                    {
                        var caps = sp.GetService<Core.Persona.IPersonaProfileService>()?.ActiveProfile?.Capabilities;
                        if (caps is null) return null;
                        var v = caps.VoiceProfile;
                        return new Core.Voice.VoiceProfile
                        {
                            Id = v.VoiceId ?? "persona-default",
                            VoiceId = v.VoiceId,
                            Style = v.TtsStyle,
                            Rate = v.SpeakingRate,
                            Pitch = v.Pitch,
                            AutoSpeak = caps.UiPreferences.AutoSpeak ?? false,
                            ShowCaptions = false,
                        };
                    },
                    bus: sp.GetService<IDomainEventBus>());
            });
            services.AddSingleton<Core.Voice.IVoiceInputService>(sp =>
                new Core.Voice.VoiceInputService(
                    stt: sp.GetRequiredService<Core.Voice.ISpeechToTextProvider>(),
                    policyProvider: () => (sp.GetRequiredService<Core.Voice.ITtsService>()).Policy,
                    bus: sp.GetService<IDomainEventBus>()));
            services.AddSingleton<AgentMicrophoneCaptureService>();

            return services;
        }
    }
}
