using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using LLATIA.Agent.Tools;
using LLATIA.Core.Ai.Loading;
using LLATIA.Core.Health;

namespace LLATIA.Services.Health
{
    public static class AppHealthProbes
    {
        public static IReadOnlyList<IHealthProbe> Build(AppSettings settings, IServiceProvider sp)
        {
            return new List<IHealthProbe>
            {
                Probe("storage.settings", "Settings store", HealthCategory.Storage, optional: false, () =>
                    sp.GetService<AppSettingsStore>() is not null
                        ? Ok("storage.settings", "Settings store", HealthCategory.Storage, "Settings persistence is available.")
                        : Bad("storage.settings", "Settings store", HealthCategory.Storage,
                            "The settings store is unavailable — changes will not persist.", HealthSeverity.Critical)),

                Probe("storage.memory", "Memory database", HealthCategory.Storage, optional: false, () =>
                    sp.GetService<Core.Memory.MemoryStore>() is not null
                        ? Ok("storage.memory", "Memory database", HealthCategory.Storage, "The memory database is accessible.")
                        : Bad("storage.memory", "Memory database", HealthCategory.Storage,
                            "The memory database is unavailable — chat memory and RAG are offline.", HealthSeverity.Error,
                            fix: "Check disk space / file locks on the memory database, then restart.")),

                Probe("storage.artifacts", "Artifact & trace store", HealthCategory.Storage, optional: false, () =>
                    sp.GetService<Core.Artifacts.ArtifactTraceStore>() is not null
                        ? Ok("storage.artifacts", "Artifact & trace store", HealthCategory.Storage, "Artifacts and traces are recording.")
                        : new HealthProbeResult("storage.artifacts", "Artifact & trace store", HealthCategory.Storage,
                            HealthStatus.Degraded, ReadinessStatus.Partial,
                            "The artifact/trace store is unavailable — diagnostics history is not recorded.")
                            { Severity = HealthSeverity.Warning }),

                Probe("ai.engine", "Chat model", HealthCategory.AiEngine, optional: false, () =>
                {
                    var engine = sp.GetService<LlamaEngineManager>();
                    if (engine is null)
                        return Bad("ai.engine", "Chat model", HealthCategory.AiEngine,
                            "The engine manager is unavailable.", HealthSeverity.Error);
                    return engine.State switch
                    {
                        EngineState.Ready or EngineState.Inferring => Ok("ai.engine", "Chat model", HealthCategory.AiEngine,
                            engine.State == EngineState.Inferring ? "Model loaded (generating now)." : "Model loaded and ready.",
                            details: $"state: {engine.State}"),
                        EngineState.Loading => new HealthProbeResult("ai.engine", "Chat model", HealthCategory.AiEngine,
                            HealthStatus.Degraded, ReadinessStatus.Partial, "A model is loading…") { Severity = HealthSeverity.Info },
                        _ => new HealthProbeResult("ai.engine", "Chat model", HealthCategory.AiEngine,
                            HealthStatus.Degraded, ReadinessStatus.NotReady, "No model is loaded — chat is not ready.")
                            { Severity = HealthSeverity.Warning, FixHint = "Load a model in the Model Library.", CanRecover = true },
                    };
                }),

                Probe("ai.backend", "Native backend", HealthCategory.AiEngine, optional: false, () =>
                {
                    var fallback = sp.GetService<IModelLoadFallbackService>();
                    var snap = fallback?.BackendStatus ?? NativeBackendRuntimeState.Snapshot;
                    return snap.Status switch
                    {
                        NativeBackendProbeStatus.Failed => new HealthProbeResult("ai.backend", "Native backend", HealthCategory.AiEngine,
                            HealthStatus.Unhealthy, ReadinessStatus.NotReady,
                            $"Native backend probe failed ({snap.FailureReason}).")
                            { Severity = HealthSeverity.Error, FixHint = snap.RecoveryHint },
                        _ when snap.FallbackUsed => new HealthProbeResult("ai.backend", "Native backend", HealthCategory.AiEngine,
                            HealthStatus.Degraded, ReadinessStatus.Partial,
                            "Native backend is running through fallback.")
                            { Severity = HealthSeverity.Warning, Details = snap.Summary, FixHint = snap.RecoveryHint },
                        _ => Ok("ai.backend", "Native backend", HealthCategory.AiEngine,
                            snap.Summary, details: $"policy: {snap.Policy}; selected: {snap.SelectedBackend}")
                    };
                }),

                Probe("ai.router", "Model router", HealthCategory.AiEngine, optional: false, () =>
                {
                    var router = sp.GetService<Core.Ai.Routing.IModelRouter>();
                    if (router is null)
                        return new HealthProbeResult("ai.router", "Model router", HealthCategory.AiEngine,
                            HealthStatus.Degraded, ReadinessStatus.Partial, "The model router is unavailable (engines keep their defaults).")
                            { Severity = HealthSeverity.Warning };
                    var endpoints = router.Registry.Endpoints.Count;
                    return Ok("ai.router", "Model router", HealthCategory.AiEngine,
                        router.Policy.Enabled ? "Routing policy active (observational)." : "Routing disabled (built-in defaults).",
                        details: $"{endpoints} endpoint(s) known");
                }),

                Probe("ai.scheduler", "Inference scheduler", HealthCategory.AiEngine, optional: false, () =>
                    sp.GetService<Core.Ai.Scheduling.IInferenceScheduler>() is not null
                        ? Ok("ai.scheduler", "Inference scheduler", HealthCategory.AiEngine, "Scheduler available.")
                        : new HealthProbeResult("ai.scheduler", "Inference scheduler", HealthCategory.AiEngine,
                            HealthStatus.Degraded, ReadinessStatus.Partial, "Scheduler unavailable — calls run unscheduled (original path).")
                            { Severity = HealthSeverity.Info }),

                Probe("ai.resources", "Resource budget", HealthCategory.AiEngine, optional: false, () =>
                {
                    var budget = sp.GetService<Core.Ai.Resources.IInferenceResourceBudgetService>();
                    if (budget is null)
                        return new HealthProbeResult("ai.resources", "Resource budget", HealthCategory.AiEngine,
                            HealthStatus.Degraded, ReadinessStatus.Partial, "Resource budgeting unavailable.")
                            { Severity = HealthSeverity.Info };
                    var snap = budget.Snapshot();
                    var active = 0; foreach (var kv in snap.ActiveByClass) active += kv.Value;
                    if (snap.Gpu.VramKnown)
                    {
                        var cap = System.Math.Max(0, snap.Gpu.TotalVramGb - snap.Gpu.SafetyMarginGb);
                        if (cap > 0 && snap.Gpu.EstimatedTrackedGb > cap)
                            return new HealthProbeResult("ai.resources", "Resource budget", HealthCategory.AiEngine,
                                HealthStatus.Degraded, ReadinessStatus.Partial,
                                $"Tracked inference work (~{snap.Gpu.EstimatedTrackedGb:0.0} GB est.) exceeds the safe VRAM budget ({cap:0.0} GB).")
                                { Severity = HealthSeverity.Warning, FixHint = "Let active tasks finish before starting more local work." };
                    }
                    return Ok("ai.resources", "Resource budget", HealthCategory.AiEngine,
                        $"{active} tracked context(s); ~{snap.Gpu.EstimatedTrackedGb:0.0} GB estimated.",
                        details: snap.Gpu.VramKnown ? $"VRAM: {snap.Gpu.TotalVramGb:0.0} GB ({snap.Gpu.AdapterName})" : "VRAM unknown — count limits only");
                }),

                Probe("ai.contextpool", "Context pool", HealthCategory.AiEngine, optional: false, () =>
                    sp.GetService<Core.Ai.Contexts.IAiContextPool>() is not null
                        ? Ok("ai.contextpool", "Context pool", HealthCategory.AiEngine, "Context pool available.")
                        : new HealthProbeResult("ai.contextpool", "Context pool", HealthCategory.AiEngine,
                            HealthStatus.Degraded, ReadinessStatus.Partial, "Context pool unavailable — fresh contexts are created per call.")
                            { Severity = HealthSeverity.Info }),

                Probe("api.server", "Local API server", HealthCategory.LocalApi, optional: true, () =>
                {
                    if (!settings.EnableLocalApi)
                        return Optional("api.server", "Local API server", HealthCategory.LocalApi,
                            "Local API is turned off (optional).");
                    var server = sp.GetService<Server.OpenAiServerService>();
                    if (server is null)
                        return Bad("api.server", "Local API server", HealthCategory.LocalApi,
                            "The local API service is unavailable.", HealthSeverity.Error);
                    if (!server.IsListening)
                        return Bad("api.server", "Local API server", HealthCategory.LocalApi,
                            $"Enabled but NOT listening on port {settings.LocalApiPort} — the port may be in use.",
                            HealthSeverity.Error, fix: "Change the port in Settings → Local API Server or free it, then toggle the API off/on.");
                    var reasons = new List<DegradedReason>();
                    var hasKey = settings.HasUsableLocalApiKey(sp.GetService<Core.Api.ILocalApiSecurityGateway>());
                    if (!hasKey)
                        reasons.Add(new("api.key.unset", "The API is waiting for a valid key."));
                    return Ok("api.server", "Local API server", HealthCategory.LocalApi,
                        $"Listening on port {settings.LocalApiPort}.",
                        details: $"API key: {(hasKey ? "(set)" : "(not set)")}")
                        with { DegradedReasons = reasons, Severity = reasons.Count > 0 ? HealthSeverity.Warning : HealthSeverity.Info };
                }),

                Probe("rag.vectorindex", "Vector index", HealthCategory.Rag, optional: false, () =>
                {
                    var provider = sp.GetService<Core.Memory.Vector.IVectorIndexProvider>();
                    if (provider is null)
                        return new HealthProbeResult("rag.vectorindex", "Vector index", HealthCategory.Rag,
                            HealthStatus.Degraded, ReadinessStatus.Partial, "Vector index unavailable — the original scan answers Route B.")
                            { Severity = HealthSeverity.Info };
                    var stats = provider.Stats();
                    return stats.Status switch
                    {
                        Core.Memory.Vector.VectorIndexBuildStatus.Ready => Ok("rag.vectorindex", "Vector index", HealthCategory.Rag,
                            $"{stats.IndexedCount} vector(s) indexed ({stats.Backend}).",
                            details: $"model: {stats.EmbeddingModelId ?? "(none)"} · dim {stats.Dimension} · last query {stats.LastQueryMs:0.0} ms · fallbacks {stats.FallbackCount}"),
                        Core.Memory.Vector.VectorIndexBuildStatus.Building => new HealthProbeResult("rag.vectorindex", "Vector index", HealthCategory.Rag,
                            HealthStatus.Degraded, ReadinessStatus.Partial, "Vector index rebuilding — scan fallback answers meanwhile.")
                            { Severity = HealthSeverity.Info },
                        Core.Memory.Vector.VectorIndexBuildStatus.NotBuilt => new HealthProbeResult("rag.vectorindex", "Vector index", HealthCategory.Rag,
                            HealthStatus.Degraded, ReadinessStatus.Partial, "Vector index not built yet — scan fallback in effect.")
                            { Severity = HealthSeverity.Info },
                        _ => new HealthProbeResult("rag.vectorindex", "Vector index", HealthCategory.Rag,
                            HealthStatus.Degraded, ReadinessStatus.Partial, $"Vector index {stats.Status} — scan fallback in effect.")
                            { Severity = HealthSeverity.Warning, FixHint = "Rebuild from Settings → Vector Index." },
                    };
                }),

                Probe("rag.embeddings", "Embeddings", HealthCategory.Rag, optional: false, () =>
                {
                    if (sp.GetService<Core.Memory.IEmbeddingProvider>() is null)
                        return new HealthProbeResult("rag.embeddings", "Embeddings", HealthCategory.Rag,
                            HealthStatus.Degraded, ReadinessStatus.NotReady, "No embedding provider — semantic retrieval is offline.")
                            { Severity = HealthSeverity.Warning };
                    var dedicated = !string.IsNullOrWhiteSpace(settings.EmbeddingModelPath);
                    if (dedicated && !File.Exists(settings.EmbeddingModelPath))
                        return new HealthProbeResult("rag.embeddings", "Embeddings", HealthCategory.Rag,
                            HealthStatus.Degraded, ReadinessStatus.Partial,
                            "The dedicated embedding model file is missing — falling back to shared chat weights.")
                            { Severity = HealthSeverity.Warning, FixHint = "Re-pick the GGUF in Settings → Embeddings." };
                    return Ok("rag.embeddings", "Embeddings", HealthCategory.Rag,
                        dedicated ? "Dedicated embedding model configured." : "Using shared chat-model weights (fallback).",
                        details: dedicated ? "mode: dedicated GGUF" : "mode: shared weights");
                }),

                Probe("agentic.tools", "Agent tools", HealthCategory.Agentic, optional: false, () =>
                {
                    var registry = sp.GetService<Core.Agentic.AgenticToolRegistry>();
                    if (registry is null)
                        return new HealthProbeResult("agentic.tools", "Agent tools", HealthCategory.Agentic,
                            HealthStatus.Degraded, ReadinessStatus.NotReady, "The agent tool registry is unavailable.")
                            { Severity = HealthSeverity.Warning };
                    var count = registry.AllToolNamesUnfiltered.Count;
                    return Ok("agentic.tools", "Agent tools", HealthCategory.Agentic,
                        $"{count} tool(s) registered.", details: string.IsNullOrWhiteSpace(settings.AgenticWorkspaceRoot)
                            ? "file tools: disabled (no workspace)" : "file tools: enabled");
                }),

                Probe("agentic.terminal", "Terminal backend", HealthCategory.Agentic, optional: false, () =>
                {
                    var backend = TerminalBackendProbe.ProbeLocalBackend();
                    return backend.IsReady
                        ? Ok(
                            "agentic.terminal",
                            "Terminal backend",
                            HealthCategory.Agentic,
                            backend.Description,
                            details: $"backend: {backend.Name}; {backend.Detail}")
                        : new HealthProbeResult(
                            "agentic.terminal",
                            "Terminal backend",
                            HealthCategory.Agentic,
                            HealthStatus.Degraded,
                            ReadinessStatus.Partial,
                            backend.Detail)
                        {
                            Severity = HealthSeverity.Warning,
                            FixHint = OperatingSystem.IsWindows()
                                ? "Repair or enable Windows PowerShell, then run Health checks again."
                                : "Install a POSIX /bin/sh-compatible shell, then run Health checks again.",
                        };
                }),

                Probe("agentic.permissions", "Tool permissions", HealthCategory.Agentic, optional: false, () =>
                    sp.GetService<Core.Permissions.IToolPermissionService>() is not null
                        ? Ok("agentic.permissions", "Tool permissions", HealthCategory.Agentic,
                            settings.PermissionApprovalsEnabled ? "Permission gate active (approvals on)." : "Permission gate active (approvals OFF).",
                            details: $"profile: {settings.PermissionProfile}")
                        : Bad("agentic.permissions", "Tool permissions", HealthCategory.Agentic,
                            "The permission service is unavailable — gated actions cannot be approved.", HealthSeverity.Error)),

                Probe("agentic.tasks", "Agent task runtime", HealthCategory.Agentic, optional: false, () =>
                    sp.GetService<Core.Agents.IAgentTaskService>() is not null
                        ? Ok("agentic.tasks", "Agent task runtime", HealthCategory.Agentic, "Task tracking available.")
                        : new HealthProbeResult("agentic.tasks", "Agent task runtime", HealthCategory.Agentic,
                            HealthStatus.Degraded, ReadinessStatus.Partial, "Task tracking unavailable — agent runs are untracked.")
                            { Severity = HealthSeverity.Warning }),

                Probe("connectors.gateway", "Connectors", HealthCategory.Connector, optional: false, () =>
                {
                    var gateway = sp.GetService<Core.Connectors.Gateway.IConnectorGateway>();
                    var service = sp.GetService<Core.Connectors.IAgentConnectorService>();
                    if (gateway is null || service is null)
                        return new HealthProbeResult("connectors.gateway", "Connectors", HealthCategory.Connector,
                            HealthStatus.Degraded, ReadinessStatus.Partial, "The connector layer is unavailable.")
                            { Severity = HealthSeverity.Warning };
                    var reasons = new List<DegradedReason>();
                    var shown = 0;
                    foreach (var err in service.Errors) { if (shown++ >= 3) break; reasons.Add(new($"connector.{shown}", err)); }
                    return Ok("connectors.gateway", "Connectors", HealthCategory.Connector,
                        reasons.Count == 0 ? $"{service.Connectors.Count} connector(s) configured."
                                           : $"{service.Connectors.Count} connector(s); {service.Errors.Count} config message(s).")
                        with { DegradedReasons = reasons,
                               Severity = reasons.Count > 0 ? HealthSeverity.Warning : HealthSeverity.Info,
                               Status = reasons.Count > 0 ? HealthStatus.Degraded : HealthStatus.Healthy };
                }),

                Probe("plugins.registry", "Plugins", HealthCategory.Plugin, optional: false, () =>
                {
                    var plugins = sp.GetService<Core.Plugins.IAgentPluginService>();
                    if (plugins is null)
                        return new HealthProbeResult("plugins.registry", "Plugins", HealthCategory.Plugin,
                            HealthStatus.Degraded, ReadinessStatus.Partial, "The plugin registry is unavailable.")
                            { Severity = HealthSeverity.Warning };
                    var enabled = 0;
                    foreach (var p in plugins.Plugins) if (p.Enabled) enabled++;
                    return Ok("plugins.registry", "Plugins", HealthCategory.Plugin,
                        $"{plugins.Plugins.Count} plugin(s) installed, {enabled} enabled.");
                }),

                Probe("browser.automation", "Browser automation", HealthCategory.BrowserAutomation, optional: true, () =>
                {
                    if (!settings.BrowserAutomationEnabled)
                        return Optional("browser.automation", "Browser automation", HealthCategory.BrowserAutomation,
                            "Browser automation is turned off (optional).");
                    return sp.GetService<Core.Browser.IBrowserAutomationService>() is not null
                        ? Ok("browser.automation", "Browser automation", HealthCategory.BrowserAutomation,
                            "Browser automation ready.",
                            details: $"public web: {(settings.BrowserAllowPublicWeb ? "allowed (policy-gated)" : "off")}")
                        : Bad("browser.automation", "Browser automation", HealthCategory.BrowserAutomation,
                            "Enabled but the service is unavailable.", HealthSeverity.Error);
                }),

                Probe("persona.active", "Active persona", HealthCategory.Persona, optional: false, () =>
                {
                    var personas = sp.GetService<Core.Persona.IPersonaProfileService>();
                    if (personas is null)
                        return new HealthProbeResult("persona.active", "Active persona", HealthCategory.Persona,
                            HealthStatus.Degraded, ReadinessStatus.Partial, "Persona profiles unavailable (default behavior).")
                            { Severity = HealthSeverity.Info };
                    var active = personas.ActiveProfile;
                    if (active is null)
                        return Ok("persona.active", "Active persona", HealthCategory.Persona,
                            "No explicit persona — default capabilities apply.");
                    var validation = personas.Validate(active.PersonaId);
                    if (validation.Errors.Count > 0)
                        return new HealthProbeResult("persona.active", "Active persona", HealthCategory.Persona,
                            HealthStatus.Degraded, ReadinessStatus.Partial,
                            $"Persona '{active.PersonaId}' has {validation.Errors.Count} capability error(s) — defaults applied for the broken parts.")
                            { Severity = HealthSeverity.Warning, FixHint = "Review it in Persona Lab → Capability Profile." };
                    return Ok("persona.active", "Active persona", HealthCategory.Persona,
                        $"Persona '{active.PersonaId}' valid.", details: validation.Warnings.Count > 0 ? $"{validation.Warnings.Count} warning(s)" : null);
                }),

                Probe("voice.provider", "Voice provider", HealthCategory.Voice, optional: true, () =>
                    sp.GetService<Core.Voice.ITtsProvider>() is null && sp.GetService<Core.Voice.ISpeechToTextProvider>() is null
                        ? Optional("voice.provider", "Voice provider", HealthCategory.Voice,
                            "No speech provider configured.")
                        : Ok("voice.provider", "Voice provider", HealthCategory.Voice, "A speech provider is configured.")),

                Probe("account.tialla", "TIALLA account", HealthCategory.Auth, optional: true, () =>
                {
                    var state = sp.GetService<Core.Identity.TiallaAccountService>()?.State;
                    return state?.Status == Core.Identity.TiallaAccountStatus.SignedIn
                        ? Ok("account.tialla", "TIALLA account", HealthCategory.Auth, "Device session is signed in.")
                        : Optional("account.tialla", "TIALLA account", HealthCategory.Auth,
                            state?.Status == Core.Identity.TiallaAccountStatus.Offline
                                ? "The signed-in account is temporarily offline."
                                : "Optional account sign-in is available.");
                }),

                Probe("automation.scheduler", "Automations", HealthCategory.Automation, optional: false, () =>
                    sp.GetService<Core.Automations.IAutomationScheduler>() is not null
                        ? Ok("automation.scheduler", "Automations", HealthCategory.Automation, "Automation scheduler running (hosted).")
                        : new HealthProbeResult("automation.scheduler", "Automations", HealthCategory.Automation,
                            HealthStatus.Degraded, ReadinessStatus.Partial, "Automation scheduler unavailable.")
                            { Severity = HealthSeverity.Warning }),

                Probe("subagents.supervisor", "Subagents", HealthCategory.Subagents, optional: false, () =>
                {
                    var supervisor = sp.GetService<Core.Subagents.ISubagentSupervisor>();
                    if (supervisor is null)
                        return new HealthProbeResult("subagents.supervisor", "Subagents", HealthCategory.Subagents,
                            HealthStatus.Degraded, ReadinessStatus.Partial, "Subagent supervisor unavailable.")
                            { Severity = HealthSeverity.Warning };
                    return Ok("subagents.supervisor", "Subagents", HealthCategory.Subagents,
                        supervisor.Enabled ? "Subagent delegation enabled." : "Subagent delegation disabled (master switch).");
                }),

                Probe("background.tasks", "Background tasks", HealthCategory.Automation, optional: false, () =>
                {
                    var supervisor = sp.GetService<Core.Background.IBackgroundTaskSupervisor>();
                    if (supervisor is null)
                        return new HealthProbeResult("background.tasks", "Background tasks", HealthCategory.Automation,
                            HealthStatus.Degraded, ReadinessStatus.Partial, "The background task supervisor is unavailable.")
                            { Severity = HealthSeverity.Warning };
                    var criticalFailed = 0; var otherFailed = 0; var total = 0;
                    foreach (var t in supervisor.HealthView())
                    {
                        total++;
                        if (t.IsHealthy) continue;
                        if (t.Criticality == Core.Background.BackgroundTaskCriticality.Critical) criticalFailed++;
                        else otherFailed++;
                    }
                    if (criticalFailed > 0)
                        return new HealthProbeResult("background.tasks", "Background tasks", HealthCategory.Automation,
                            HealthStatus.Unhealthy, ReadinessStatus.NotReady,
                            $"{criticalFailed} CRITICAL background task(s) failing.")
                            { Severity = HealthSeverity.Critical, FixHint = "Open Settings → Background Tasks for details." };
                    if (otherFailed > 0)
                        return new HealthProbeResult("background.tasks", "Background tasks", HealthCategory.Automation,
                            HealthStatus.Degraded, ReadinessStatus.Partial,
                            $"{otherFailed} background task(s) failing or degraded.")
                            { Severity = HealthSeverity.Warning, FixHint = "Open Settings → Background Tasks for details." };
                    return Ok("background.tasks", "Background tasks", HealthCategory.Automation,
                        $"{total} background task(s) supervised; all healthy.");
                }),

                Probe("config.validation", "Configuration", HealthCategory.Configuration, optional: false, () =>
                {
                    var validator = sp.GetService<Core.Validation.IConfigurationValidator>();
                    var report = validator?.LatestReport;
                    if (report is null)
                        return new HealthProbeResult("config.validation", "Configuration", HealthCategory.Configuration,
                            HealthStatus.Unknown, ReadinessStatus.Unknown, "No validation report yet.")
                            { Severity = HealthSeverity.Info, FixHint = "Run checks in Settings → Configuration Validation." };
                    if (report.CriticalCount > 0)
                        return new HealthProbeResult("config.validation", "Configuration", HealthCategory.Configuration,
                            HealthStatus.Unhealthy, ReadinessStatus.NotReady,
                            $"{report.CriticalCount} critical configuration issue(s).")
                            { Severity = HealthSeverity.Critical, FixHint = "Open Settings → Configuration Validation." };
                    if (report.ErrorCount > 0)
                        return new HealthProbeResult("config.validation", "Configuration", HealthCategory.Configuration,
                            HealthStatus.Degraded, ReadinessStatus.Partial,
                            $"{report.ErrorCount} configuration error(s); {report.WarningCount} warning(s).")
                            { Severity = HealthSeverity.Warning, FixHint = "Open Settings → Configuration Validation." };
                    return Ok("config.validation", "Configuration", HealthCategory.Configuration,
                        report.WarningCount > 0 ? $"Valid with {report.WarningCount} warning(s)." : "Configuration looks good.",
                        details: $"validated {report.StartedUtc.ToLocalTime():HH:mm:ss} ({report.Scope})");
                }),
                Probe("architecture.ledger", "Architecture conformance", HealthCategory.Configuration, optional: false, () =>
                {
                    var verifier = sp.GetService<Core.Architecture.IArchitectureVerifier>();
                    if (verifier is null)
                        return Optional("architecture.ledger", "Architecture conformance", HealthCategory.Configuration,
                            "Architecture verification is not registered (optional diagnostics).");
                    var report = verifier.LatestReport;
                    if (report is null)
                        return Ok("architecture.ledger", "Architecture conformance", HealthCategory.Configuration,
                            "Architecture verification has not run yet.");
                    if (report.VerifierFaulted)
                        return new HealthProbeResult("architecture.ledger", "Architecture conformance", HealthCategory.Configuration,
                            HealthStatus.Degraded, ReadinessStatus.Ready,
                            "Architecture verification itself failed — diagnostics are degraded.")
                        { Severity = HealthSeverity.Warning, Details = report.VerifierNote };
                    if (report.HasCriticalWiringGap)
                        return Bad("architecture.ledger", "Architecture conformance", HealthCategory.Configuration,
                            $"System setup needs attention — {report.MissingWiring.Count} documented capability(ies) are missing runtime wiring.",
                            HealthSeverity.Error, fix: "Open Settings → Developer → Architecture & Status for details.");
                    if (report.CriticalCount > 0 || report.Drift.Count > 0)
                        return new HealthProbeResult("architecture.ledger", "Architecture conformance", HealthCategory.Configuration,
                            HealthStatus.Degraded, ReadinessStatus.Ready,
                            $"Ready — {report.CriticalCount} critical violation(s), {report.Drift.Count} documentation drift item(s).")
                        { Severity = HealthSeverity.Warning };
                    return Ok("architecture.ledger", "Architecture conformance", HealthCategory.Configuration,
                        "Documented capabilities verified against runtime wiring.",
                        details: $"capabilities: {report.ManifestCapabilityCount}; descriptors: {report.DescriptorCapabilityCount}");
                }),

                Probe("shutdown.recovery", "Shutdown & recovery", HealthCategory.Configuration, optional: false, () =>
                {
                    var registry = sp.GetService<Core.Shutdown.IChildProcessRegistry>();
                    if (registry?.AnyAlive() == true && sp.GetService<Core.Shutdown.IShutdownCoordinator>()?.IsShutdownActive != true)
                        return Bad("shutdown.recovery", "Shutdown & recovery", HealthCategory.Configuration,
                            "A previously owned external process is still running.", HealthSeverity.Error,
                            fix: "Open Settings → Developer → Shutdown & Recovery for details.");
                    var recovery = sp.GetService<Core.Shutdown.StartupShutdownRecovery>();
                    var report = recovery?.Report;
                    if (report is null)
                        return Ok("shutdown.recovery", "Shutdown & recovery", HealthCategory.Configuration,
                            "Recovery checks have not run yet.");
                    if (report.PreviousShutdownIncomplete && report.Warnings.Count > 0)
                        return new HealthProbeResult("shutdown.recovery", "Shutdown & recovery", HealthCategory.Configuration,
                            HealthStatus.Degraded, ReadinessStatus.Ready, report.PlainLanguageNotice)
                        { Severity = HealthSeverity.Warning, Details = $"{report.Warnings.Count} warning(s); {report.OrphanedChildrenCleaned} orphan(s) cleaned" };
                    if (report.PreviousShutdownIncomplete)
                        return Ok("shutdown.recovery", "Shutdown & recovery", HealthCategory.Configuration,
                            report.PlainLanguageNotice);
                    return Ok("shutdown.recovery", "Shutdown & recovery", HealthCategory.Configuration,
                        "The previous shutdown completed normally.");
                }),

                Probe("extensions.supplychain", "Extension supply chain", HealthCategory.Plugin, optional: false, () =>
                {
                    var chain = sp.GetService<Core.Extensions.SupplyChain.IExtensionSupplyChainService>();
                    if (chain is null)
                        return new HealthProbeResult("extensions.supplychain", "Extension supply chain", HealthCategory.Plugin,
                            HealthStatus.Degraded, ReadinessStatus.Ready,
                            "Supply-chain service unavailable — new extension installs fail closed.")
                        { Severity = HealthSeverity.Warning };
                    var packages = chain.Packages();
                    var revokedActive = 0;
                    var drafts = 0;
                    var quarantined = 0;
                    foreach (var p in packages)
                    {
                        if (p.State == Core.Extensions.SupplyChain.ExtensionPackageState.Revoked) revokedActive++;
                        if (p.State == Core.Extensions.SupplyChain.ExtensionPackageState.Draft) drafts++;
                        if (p.State == Core.Extensions.SupplyChain.ExtensionPackageState.Quarantined) quarantined++;
                    }
                    if (revokedActive > 0)
                        return Bad("extensions.supplychain", "Extension supply chain", HealthCategory.Plugin,
                            $"{revokedActive} extension(s) match revocation records and were disabled.", HealthSeverity.Error,
                            fix: "Open Settings → Developer → Extension Supply Chain.");
                    if (quarantined > 0)
                        return new HealthProbeResult("extensions.supplychain", "Extension supply chain", HealthCategory.Plugin,
                            HealthStatus.Degraded, ReadinessStatus.Ready,
                            $"{quarantined} extension(s) are quarantined awaiting review.")
                        { Severity = HealthSeverity.Warning };
                    return Ok("extensions.supplychain", "Extension supply chain", HealthCategory.Plugin,
                        packages.Count == 0 ? "No supply-chain managed extensions yet."
                            : $"{packages.Count} managed extension(s); {drafts} draft(s).");
                }),

                Probe("localapi.security", "Local API security", HealthCategory.LocalApi, optional: true, () =>
                {
                    if (!settings.EnableLocalApi)
                        return Optional("localapi.security", "Local API security", HealthCategory.LocalApi,
                            "The local API is turned off.");
                    var gateway = sp.GetService<Core.Api.ILocalApiSecurityGateway>();
                    var host = settings.LocalApiAllowNonLoopback ? "(configurable)" : "127.0.0.1";
                    if (gateway is null)
                        return Ok("localapi.security", "Local API security", HealthCategory.LocalApi,
                            "Local API running with the legacy single-key gate (security gateway not registered).");
                    var posture = gateway.Posture(settings.EnableLocalApi, host);
                    if (!settings.HasUsableLocalApiKey(gateway))
                        return Bad("localapi.security", "Local API security", HealthCategory.LocalApi,
                            "The local API is waiting for a valid key.",
                            HealthSeverity.Error, fix: "Generate a key in Settings → Local API.");
                    if (posture.CorsWildcardWithAuth)
                        return Bad("localapi.security", "Local API security", HealthCategory.LocalApi,
                            "Wildcard CORS with authentication enabled is unsafe.", HealthSeverity.Error,
                            fix: "Use explicit origins in Settings → Local API Security.");
                    if (posture.ExposedBeyondLoopback)
                        return new HealthProbeResult("localapi.security", "Local API security", HealthCategory.LocalApi,
                            HealthStatus.Degraded, ReadinessStatus.Ready,
                            "The local API is exposed beyond this computer — other devices can reach it.")
                        { Severity = HealthSeverity.Warning };
                    if (posture.RecentAuthFailures >= 5)
                        return new HealthProbeResult("localapi.security", "Local API security", HealthCategory.LocalApi,
                            HealthStatus.Degraded, ReadinessStatus.Ready,
                            $"{posture.RecentAuthFailures} failed authentication attempt(s) recently.")
                        { Severity = HealthSeverity.Warning };
                    return Ok("localapi.security", "Local API security", HealthCategory.LocalApi,
                        $"Loopback-only, authenticated. {posture.KnownClients} known client(s); {posture.RecentDenied} recent rejection(s).");
                }),

                Probe("recovery.state", "Recovery & Safe Mode", HealthCategory.Configuration, optional: false, () =>
                {
                    var recovery = sp.GetService<Core.Recovery.IProductRecoveryService>();
                    if (recovery is null)
                        return Optional("recovery.state", "Recovery & Safe Mode", HealthCategory.Configuration,
                            "The recovery coordinator is not registered.");
                    var snapshot = recovery.Snapshot;
                    if (snapshot is null)
                        return Ok("recovery.state", "Recovery & Safe Mode", HealthCategory.Configuration,
                            "Startup recovery checks have not run yet.");
                    var criticals = 0; var warnings = 0;
                    foreach (var f in snapshot.Findings)
                    {
                        if (f.Severity == Core.Recovery.RecoverySeverity.Critical) criticals++;
                        else if (f.Severity == Core.Recovery.RecoverySeverity.Warning) warnings++;
                    }
                    return snapshot.State switch
                    {
                        Core.Recovery.RecoveryState.Normal => Ok("recovery.state", "Recovery & Safe Mode", HealthCategory.Configuration,
                            "Running normally — no recovery findings."),
                        Core.Recovery.RecoveryState.Degraded or Core.Recovery.RecoveryState.NeedsAttention =>
                            new HealthProbeResult("recovery.state", "Recovery & Safe Mode", HealthCategory.Configuration,
                                HealthStatus.Degraded, ReadinessStatus.Ready,
                                $"Running with {warnings} warning(s) — see Recovery & Diagnostics.") { Severity = HealthSeverity.Warning },
                        Core.Recovery.RecoveryState.OfflineOnly =>
                            new HealthProbeResult("recovery.state", "Recovery & Safe Mode", HealthCategory.Configuration,
                                HealthStatus.Degraded, ReadinessStatus.Partial,
                                "Offline-only: the AI model is unavailable, but settings and memories are accessible.")
                            { Severity = HealthSeverity.Warning },
                        _ => new HealthProbeResult("recovery.state", "Recovery & Safe Mode", HealthCategory.Configuration,
                                HealthStatus.Degraded, ReadinessStatus.Partial,
                                $"Safe Mode ({snapshot.State}): {criticals} critical finding(s). Repair options are available.")
                            { Severity = HealthSeverity.Error, FixHint = "Open Settings → Recovery & Diagnostics." },
                    };
                }),

                Probe("settings.apply", "Pending settings restart", HealthCategory.Configuration, optional: false, () =>
                {
                    var apply = sp.GetService<Core.Configuration.ISettingsApplicationService>();
                    if (apply is null)
                        return Optional("settings.apply", "Pending settings restart", HealthCategory.Configuration,
                            "The settings-application service is not registered.");
                    var pending = apply.Pending;
                    if (pending.Count == 0)
                        return Ok("settings.apply", "Pending settings restart", HealthCategory.Configuration,
                            "No settings are waiting for a restart.");
                    return new HealthProbeResult("settings.apply", "Pending settings restart", HealthCategory.Configuration,
                        HealthStatus.Degraded, ReadinessStatus.Ready,
                        $"{pending.Count} setting(s) saved but waiting for a restart to take effect.")
                    { Severity = HealthSeverity.Warning, FixHint = "Restart from the pending-restart banner to apply them." };
                }),

                Probe("config.migration", "Configuration version", HealthCategory.Configuration, optional: false, () =>
                {
                    var migration = sp.GetService<Core.Configuration.IConfigurationMigrationService>();
                    if (migration is null)
                        return Optional("config.migration", "Configuration version", HealthCategory.Configuration,
                            "The configuration migration service is not registered.");
                    var r = migration.LastResult;
                    if (r is { RequiresSafeMode: true })
                        return Bad("config.migration", "Configuration version", HealthCategory.Configuration,
                            $"The configuration could not be migrated safely ({r.Outcome}) — running on recovered/default settings.",
                            HealthSeverity.Error, fix: "Open Settings → Configuration Health to restore a backup or reset the affected setting.");
                    if (r is { Outcome: Core.Configuration.ConfigurationMigrationOutcome.Migrated })
                        return Ok("config.migration", "Configuration version", HealthCategory.Configuration,
                            $"Configuration migrated to schema {migration.CurrentVersion} (a backup was saved).");
                    return Ok("config.migration", "Configuration version", HealthCategory.Configuration,
                        $"Configuration is at schema {migration.CurrentVersion}.");
                }),

                Probe("execution.contexts", "Execution contexts", HealthCategory.Configuration, optional: false, () =>
                {
                    var registry = sp.GetService<Core.Execution.IExecutionContextRegistry>();
                    if (registry is null)
                        return Optional("execution.contexts", "Execution contexts", HealthCategory.Configuration,
                            "The execution-context registry is not registered.");
                    var failures = registry.RecentFailureCount;
                    if (failures > 0)
                        return new HealthProbeResult("execution.contexts", "Execution contexts", HealthCategory.Configuration,
                            HealthStatus.Degraded, ReadinessStatus.Ready,
                            $"{failures} recent execution context(s) failed, were cancelled, or hit a budget limit.")
                        { Severity = HealthSeverity.Warning, FixHint = "Open the Execution Contexts card (Developer Mode) for details." };
                    return Ok("execution.contexts", "Execution contexts", HealthCategory.Configuration,
                        $"{registry.ActiveCount} active; recent runs are clean.");
                }),

                Probe("chat.context", "Conversation context", HealthCategory.Configuration, optional: false, () =>
                {
                    var comp = sp.GetService<Core.Context.IConversationCompactionService>();
                    if (comp is null)
                        return Optional("chat.context", "Conversation context", HealthCategory.Configuration,
                            "The rolling-context service is not registered.");
                    var degraded = comp.RecentCompactions(20).Count(c => c.Outcome is Core.Context.CompactionOutcome.Degraded or Core.Context.CompactionOutcome.Failed);
                    if (degraded > 0)
                        return new HealthProbeResult("chat.context", "Conversation context", HealthCategory.Configuration,
                            HealthStatus.Degraded, ReadinessStatus.Ready,
                            $"{degraded} recent conversation(s) could not be compacted — the live window was preserved.")
                        { Severity = HealthSeverity.Warning, FixHint = "Open Conversation Context (Developer Mode) and use Compact now / Rebuild live context." };
                    return Ok("chat.context", "Conversation context", HealthCategory.Configuration,
                        "Long chats compact automatically; no degraded conversations.");
                }),
            };
        }


        private static DelegateHealthProbe Probe(string id, string name, HealthCategory category, bool optional,
            Func<HealthProbeResult> check) => new(id, name, category, optional, check);

        private static HealthProbeResult Ok(string id, string name, HealthCategory category, string message,
            string? details = null) =>
            new(id, name, category, HealthStatus.Healthy, ReadinessStatus.Ready, message) { Details = details };

        private static HealthProbeResult Bad(string id, string name, HealthCategory category, string message,
            HealthSeverity severity, string? fix = null) =>
            new(id, name, category, HealthStatus.Unhealthy, ReadinessStatus.NotReady, message)
            { Severity = severity, FixHint = fix };

        private static HealthProbeResult Optional(string id, string name, HealthCategory category, string message,
            string? fix = null) =>
            new(id, name, category, HealthStatus.Unavailable, ReadinessStatus.OptionalUnavailable, message)
            { Severity = HealthSeverity.Info, IsOptional = true, FixHint = fix };
    }
}
