using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Extensions.DependencyInjection;
using LLATIA.Core.Validation;

namespace LLATIA.Services.Validation
{
    public static class AppConfigurationValidators
    {
        public static IReadOnlyList<IConfigurationModuleValidator> Build(AppSettings settings, IServiceProvider sp)
        {
            var list = new List<IConfigurationModuleValidator>
            {
                new DelegateConfigurationValidator("AiModel", ConfigurationValidationCategory.AiModel, (req, items) =>
                {
                    if (string.IsNullOrWhiteSpace(settings.ModelRepositoryPath))
                        items.Add(Item("ai.repo.unset", ConfigurationValidationCategory.AiModel, Sev.Info,
                            "No model repository folder is set — the model library will be empty until one is chosen.",
                            key: nameof(settings.ModelRepositoryPath),
                            hint: "Pick a folder in Settings → Model Library."));
                    else if (!Directory.Exists(settings.ModelRepositoryPath))
                        items.Add(Item("ai.repo.missing", ConfigurationValidationCategory.AiModel, Sev.Warning,
                            "The model repository folder does not exist yet (it will be created if possible).",
                            key: nameof(settings.ModelRepositoryPath), value: settings.ModelRepositoryPath,
                            hint: "Check the drive/path in Settings → Model Library."));

                    if (!string.IsNullOrWhiteSpace(settings.EmbeddingModelPath))
                    {
                        if (!File.Exists(settings.EmbeddingModelPath))
                            items.Add(Item("ai.embedding.missing", ConfigurationValidationCategory.AiModel, Sev.Error,
                                "The dedicated embedding model file was not found — embeddings fall back to the loaded chat model's shared weights.",
                                key: nameof(settings.EmbeddingModelPath), value: settings.EmbeddingModelPath,
                                hint: "Re-pick the GGUF file in Settings → Embeddings, or clear the path to use the fallback."));
                        else if (!settings.EmbeddingModelPath.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
                            items.Add(Item("ai.embedding.ext", ConfigurationValidationCategory.AiModel, Sev.Warning,
                                "The embedding model file does not have a .gguf extension — it may not load.",
                                key: nameof(settings.EmbeddingModelPath), value: Path.GetFileName(settings.EmbeddingModelPath),
                                hint: "Use a GGUF embedding model."));
                    }

                    if (settings.VramBudgetGb < 0 || settings.VramBudgetGb > 512)
                        items.Add(Item("ai.vram.range", ConfigurationValidationCategory.AiModel, Sev.Warning,
                            "The VRAM budget looks out of range (expected 0–512 GB).",
                            key: nameof(settings.VramBudgetGb), value: settings.VramBudgetGb.ToString("0.#"),
                            hint: "Set a realistic budget (or 0 for auto) in Settings → VRAM Safety."));

                    var templates = sp.GetService<Core.Ai.Prompting.IPromptTemplateDetector>();
                    if (templates?.Current is { } detection)
                    {
                        foreach (var warning in detection.Validation.Warnings)
                            items.Add(Item("ai.template.warning", ConfigurationValidationCategory.AiModel, Sev.Warning,
                                $"Prompt template: {warning}",
                                key: nameof(settings.PromptTemplateOverride), value: detection.DetectedKind.ToString(),
                                hint: "Review Settings → Prompt Template (override or reset to Auto)."));
                    }
                }),

                new DelegateConfigurationValidator("LocalApi", ConfigurationValidationCategory.LocalApi, (req, items) =>
                {
                    if (settings.LocalApiPort < 1 || settings.LocalApiPort > 65535)
                        items.Add(Item("api.port.invalid", ConfigurationValidationCategory.LocalApi, Sev.Error,
                            "The local API port is outside the valid range 1–65535 — the server cannot bind.",
                            key: nameof(settings.LocalApiPort), value: settings.LocalApiPort.ToString(),
                            hint: "Use a free port between 1024 and 65535 in Settings → Local API Server.",
                            canContinue: false));
                    else if (settings.LocalApiPort < 1024)
                        items.Add(Item("api.port.privileged", ConfigurationValidationCategory.LocalApi, Sev.Warning,
                            "Ports below 1024 are reserved on most systems — binding may need elevation or fail.",
                            key: nameof(settings.LocalApiPort), value: settings.LocalApiPort.ToString(),
                            hint: "Prefer a port between 1024 and 65535."));

                    if (settings.EnableLocalApi)
                        items.Add(!settings.HasUsableLocalApiKey(sp.GetService<Core.Api.ILocalApiSecurityGateway>())
                            ? Item("api.key.unset", ConfigurationValidationCategory.LocalApi, Sev.Warning,
                                "The local API is waiting for a valid key.",
                                key: nameof(settings.LocalApiKey), value: "(not set)",
                                hint: "Generate an API key in Settings → Connectivity to authorize clients.")
                            : Item("api.key.set", ConfigurationValidationCategory.LocalApi, Sev.Info,
                                "The local API requires an API key.",
                                key: nameof(settings.LocalApiKey), value: "(set)"));
                }),

                new DelegateConfigurationValidator("CloudProvider", ConfigurationValidationCategory.CloudProvider, (req, items) =>
                {
                    if (string.IsNullOrWhiteSpace(settings.ApiBaseUrl))
                    {
                        items.Add(Item("cloud.unset", ConfigurationValidationCategory.CloudProvider, Sev.Info,
                            "No cloud endpoint is configured — the app is local-only (this is the private default)."));
                        return;
                    }
                    if (!Uri.TryCreate(settings.ApiBaseUrl, UriKind.Absolute, out var uri)
                        || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                        items.Add(Item("cloud.url.invalid", ConfigurationValidationCategory.CloudProvider, Sev.Error,
                            "The cloud base URL is not a valid http(s) address — cloud calls will fail.",
                            key: nameof(settings.ApiBaseUrl), value: settings.ApiBaseUrl,
                            hint: "Use a full URL like https://api.example.com/v1 in Settings → Cloud LLM."));
                    else if (uri.Scheme == Uri.UriSchemeHttp)
                        items.Add(Item("cloud.url.http", ConfigurationValidationCategory.CloudProvider, Sev.Warning,
                            "The cloud endpoint uses plain HTTP — traffic is not encrypted.",
                            key: nameof(settings.ApiBaseUrl), value: settings.ApiBaseUrl,
                            hint: "Prefer an https endpoint."));

                    if (string.IsNullOrWhiteSpace(settings.ModelName))
                        items.Add(Item("cloud.model.unset", ConfigurationValidationCategory.CloudProvider, Sev.Warning,
                            "A cloud endpoint is set but no model id — requests may be rejected by the provider.",
                            key: nameof(settings.ModelName),
                            hint: "Enter the provider's model id in Settings → Cloud LLM."));
                }),

                new DelegateConfigurationValidator("ModelRouter", ConfigurationValidationCategory.ModelRouter, (req, items) =>
                {
                    var router = sp.GetService<Core.Ai.Routing.IModelRouter>();
                    if (router is null) return;
                    var policy = router.Policy;

                    if (policy.RequireLocalOnly && policy.AllowCloudFallback)
                        items.Add(Item("router.localonly.cloud", ConfigurationValidationCategory.ModelRouter, Sev.Warning,
                            "Routing policy enables cloud fallback AND local-only — local-only wins; cloud is never selected.",
                            hint: "Disable one of the two in Settings → Model Routing to make the intent explicit."));

                    foreach (var profile in policy.Profiles)
                    {
                        if (string.IsNullOrWhiteSpace(profile.PreferredEndpointId)) continue;
                        if (router.Registry.Get(profile.PreferredEndpointId!) is null)
                            items.Add(Item($"router.profile.{profile.Kind}.missing", ConfigurationValidationCategory.ModelRouter, Sev.Warning,
                                $"The {profile.Kind} route prefers an endpoint id that does not match any known endpoint — the router falls back to its defaults.",
                                value: profile.PreferredEndpointId,
                                hint: "Pick an existing endpoint in Settings → Model Routing."));
                    }

                    if (!string.IsNullOrWhiteSpace(policy.DefaultLocalEndpointId) && router.Registry.Get(policy.DefaultLocalEndpointId) is null)
                        items.Add(Item("router.local.missing", ConfigurationValidationCategory.ModelRouter, Sev.Warning,
                            "The default LOCAL endpoint id does not match any known endpoint.",
                            value: policy.DefaultLocalEndpointId,
                            hint: "Pick an existing endpoint in Settings → Model Routing."));

                    if (!string.IsNullOrWhiteSpace(policy.DefaultCloudEndpointId))
                    {
                        var cloudEp = router.Registry.Get(policy.DefaultCloudEndpointId);
                        if (cloudEp is null)
                            items.Add(Item("router.cloud.missing", ConfigurationValidationCategory.ModelRouter, Sev.Warning,
                                "The default cloud endpoint id does not match any known endpoint.",
                                value: policy.DefaultCloudEndpointId,
                                hint: "Pick an existing endpoint in Settings → Model Routing."));
                        else if (cloudEp.IsLocal)
                            items.Add(Item("router.cloud.local", ConfigurationValidationCategory.ModelRouter, Sev.Warning,
                                "The default CLOUD endpoint points at a LOCAL endpoint — cloud fallback would stay local.",
                                value: policy.DefaultCloudEndpointId));
                    }
                    else if (policy.AllowCloudFallback)
                        items.Add(Item("router.cloud.unset", ConfigurationValidationCategory.ModelRouter, Sev.Info,
                            "Cloud fallback is allowed but no default cloud endpoint is set — fallback never triggers."));
                }),

                new DelegateConfigurationValidator("InferenceScheduler", ConfigurationValidationCategory.InferenceScheduler, (req, items) =>
                    CheckPolicyFile(items, "scheduler.policy.corrupt", ConfigurationValidationCategory.InferenceScheduler,
                        "inference-scheduler.json", "Inference Scheduler")),
                new DelegateConfigurationValidator("ContextPool", ConfigurationValidationCategory.ContextPool, (req, items) =>
                    CheckPolicyFile(items, "pool.policy.corrupt", ConfigurationValidationCategory.ContextPool,
                        "context-pool.json", "Context Pool")),

                new DelegateConfigurationValidator("Memory", ConfigurationValidationCategory.Memory, (req, items) =>
                {
                    if (sp.GetService<Core.Memory.MemoryStore>() is null)
                        items.Add(Item("memory.store.unavailable", ConfigurationValidationCategory.Memory, Sev.Warning,
                            "The memory store is not available — chat memory and RAG will not function this session."));

                    var prompts = sp.GetService<Core.Memory.Prompts.IMemoryPromptLibrary>();
                    if (prompts is not null)
                    {
                        if (prompts.ResolvedDirectory is null)
                            items.Add(Item("memory.prompts.dir-missing", ConfigurationValidationCategory.Memory, Sev.Warning,
                                "The memory prompt templates folder (config/prompts/memory) was not found — the assistant uses its built-in memory prompts instead.",
                                hint: "Ship the config/prompts/memory templates next to the app to enable the Dreaming-style memory prompts."));
                        else
                            foreach (var st in prompts.GetAllStatus())
                            {
                                if (st.Ok) continue;
                                var why = !st.Loaded ? (st.Error ?? "not loaded")
                                    : st.MissingPlaceholders.Count > 0 ? $"missing placeholders: {string.Join(", ", st.MissingPlaceholders)}"
                                    : st.UndeclaredPlaceholders.Count > 0 ? $"unexpected placeholders: {string.Join(", ", st.UndeclaredPlaceholders)}"
                                    : (st.Error ?? "invalid");
                                items.Add(Item($"memory.prompts.{st.Id}".ToLowerInvariant(), ConfigurationValidationCategory.Memory, Sev.Error,
                                    $"Memory prompt template '{st.FileName}' is unavailable ({why}) — that memory step falls back to its built-in prompt.",
                                    value: st.FileName,
                                    hint: "Restore the template file in config/prompts/memory or fix its {{placeholders}}."));
                            }
                    }
                }),
                new DelegateConfigurationValidator("Rag", ConfigurationValidationCategory.Rag, (req, items) =>
                {
                    if (sp.GetService<Core.Memory.IEmbeddingProvider>() is null)
                        items.Add(Item("rag.embeddings.unavailable", ConfigurationValidationCategory.Rag, Sev.Warning,
                            "No embedding provider is available — semantic retrieval is disabled."));
                }),
                new DelegateConfigurationValidator("Workspace", ConfigurationValidationCategory.Workspace, (req, items) =>
                {
                    if (string.IsNullOrWhiteSpace(settings.AgenticWorkspaceRoot))
                        items.Add(Item("workspace.unset", ConfigurationValidationCategory.Workspace, Sev.Info,
                            "No workspace folder is set — the agent's file tools are disabled (memory tools still work).",
                            key: nameof(settings.AgenticWorkspaceRoot),
                            hint: "Pick a folder in Settings → Agentic Search to enable list/search/read file tools.",
                            requiresRestart: true));
                    else if (!Directory.Exists(settings.AgenticWorkspaceRoot))
                        items.Add(Item("workspace.missing", ConfigurationValidationCategory.Workspace, Sev.Error,
                            "The agent workspace folder does not exist — file tools will fail.",
                            key: nameof(settings.AgenticWorkspaceRoot), value: settings.AgenticWorkspaceRoot,
                            hint: "Re-pick an existing folder in Settings → Agentic Search.",
                            requiresRestart: true));
                    else
                        items.Add(Item("workspace.ok", ConfigurationValidationCategory.Workspace, Sev.Info,
                            "Agent file tools are confined to the configured workspace folder.",
                            key: nameof(settings.AgenticWorkspaceRoot), value: settings.AgenticWorkspaceRoot,
                            requiresRestart: true));
                }),

                new DelegateConfigurationValidator("ConfigPaths", ConfigurationValidationCategory.Workspace, (req, items) =>
                {
                    CheckFolderPath(items, "path.workspace", nameof(settings.AgenticWorkspaceRoot), settings.AgenticWorkspaceRoot, "workspace folder");
                    CheckFolderPath(items, "path.modelrepo", nameof(settings.ModelRepositoryPath), settings.ModelRepositoryPath, "model library folder");

                    CheckNoTraversal(items, "path.embedding", nameof(settings.EmbeddingModelPath), settings.EmbeddingModelPath, "embedding model");
                }),

                new DelegateConfigurationValidator("BrowserAutomation", ConfigurationValidationCategory.BrowserAutomation, (req, items) =>
                {
                    if (!Enum.TryParse<Core.Browser.BrowserDriverMode>(settings.BrowserDriverMode, true, out _)
                        && !string.IsNullOrWhiteSpace(settings.BrowserDriverMode))
                        items.Add(Item("browser.driver.unknown", ConfigurationValidationCategory.BrowserAutomation, Sev.Warning,
                            "Unknown browser driver mode — the safe text/DOM driver is used instead.",
                            key: nameof(settings.BrowserDriverMode), value: settings.BrowserDriverMode,
                            hint: "Choose a listed driver mode in Settings → Browser Automation."));

                    CheckDomainList(items, "browser.domains.allowed", nameof(settings.BrowserAllowedDomains), settings.BrowserAllowedDomains);
                    CheckDomainList(items, "browser.domains.blocked", nameof(settings.BrowserBlockedDomains), settings.BrowserBlockedDomains);

                    if (settings.BrowserAutomationEnabled)
                    {
                        if (!settings.BrowserAllowLocalhost && !settings.BrowserAllowPublicWeb && !settings.BrowserAllowFilePreviews)
                            items.Add(Item("browser.targets.none", ConfigurationValidationCategory.BrowserAutomation, Sev.Warning,
                                "Browser automation is enabled but every target class (localhost / public web / files) is off — every action will be refused.",
                                hint: "Enable at least one target class, or turn browser automation off."));
                        else if (settings.BrowserAllowPublicWeb && string.IsNullOrWhiteSpace(settings.BrowserAllowedDomains))
                            items.Add(Item("browser.publicweb.open", ConfigurationValidationCategory.BrowserAutomation, Sev.Info,
                                "Public web browsing has no domain allow-list — the URL policy and tool permissions still gate every action."));
                    }
                }),

                new DelegateConfigurationValidator("Connector", ConfigurationValidationCategory.Connector, (req, items) =>
                {
                    var connectors = sp.GetService<Core.Connectors.IAgentConnectorService>();
                    if (connectors is null) return;
                    var shown = 0;
                    foreach (var err in connectors.Errors)
                    {
                        if (shown++ >= 5)
                        {
                            items.Add(Item("connector.errors.more", ConfigurationValidationCategory.Connector, Sev.Warning,
                                $"…and {connectors.Errors.Count - 5} more connector configuration message(s).",
                                hint: "Open Settings → Agent Connectors for the full list."));
                            break;
                        }
                        items.Add(Item($"connector.error.{shown}", ConfigurationValidationCategory.Connector, Sev.Warning,
                            err, hint: "Review the connector entry in Settings → Agent Connectors."));
                    }
                }),

                new DelegateConfigurationValidator("Plugin", ConfigurationValidationCategory.Plugin, (req, items) =>
                {
                    var plugins = sp.GetService<Core.Plugins.IAgentPluginService>();
                    if (plugins is null) return;
                    var total = plugins.Plugins.Count;
                    if (total == 0) return;
                    var enabled = 0;
                    foreach (var p in plugins.Plugins) if (p.Enabled) enabled++;
                    items.Add(Item("plugin.summary", ConfigurationValidationCategory.Plugin, Sev.Info,
                        $"{total} plugin(s) installed, {enabled} enabled. Install/enable revalidates manifests and is permission-gated.",
                        value: $"{enabled}/{total}"));
                }),

                new DelegateConfigurationValidator("Persona", ConfigurationValidationCategory.Persona, (req, items) =>
                {
                    var personas = sp.GetService<Core.Persona.IPersonaProfileService>();
                    if (personas is null) return;
                    foreach (var profile in personas.Profiles)
                    {
                        var result = personas.Validate(profile.PersonaId);
                        foreach (var e in result.Errors)
                            items.Add(Item($"persona.{profile.PersonaId}.{e.Code}", ConfigurationValidationCategory.Persona, Sev.Error,
                                $"Persona '{profile.PersonaId}': {e.Message}",
                                hint: "Open Persona Lab → Capability Profile to review and fix."));
                        foreach (var w in result.Warnings)
                            items.Add(Item($"persona.{profile.PersonaId}.{w.Code}", ConfigurationValidationCategory.Persona, Sev.Warning,
                                $"Persona '{profile.PersonaId}': {w.Message}",
                                hint: "Missing skill/plugin/connector references are ignored at runtime (narrow-only)."));
                    }
                }),

                new DelegateConfigurationValidator("Voice", ConfigurationValidationCategory.Voice, (req, items) =>
                {
                    var tts = sp.GetService<Core.Voice.ITtsService>();
                    if (tts is null) return;
                    var policy = tts.Policy;
                    if (policy.AllowCloud)
                        items.Add(Item("voice.cloud.on", ConfigurationValidationCategory.Voice, Sev.Warning,
                            "Cloud speech is allowed — audio/text may leave this machine when a cloud provider is configured.",
                            hint: "Disable cloud speech in Settings → Voice & Speech for fully local behavior."));
                    if (policy.RetainAudio)
                        items.Add(Item("voice.retain.on", ConfigurationValidationCategory.Voice, Sev.Info,
                            "Voice audio retention is ON — recordings are kept after transcription."));
                    if (!policy.RequireTranscriptConfirmation)
                        items.Add(Item("voice.confirm.off", ConfigurationValidationCategory.Voice, Sev.Warning,
                            "Transcript confirmation is OFF — recognized speech could be sent without review.",
                            hint: "Re-enable confirmation in Settings → Voice & Speech."));
                }),

                new DelegateConfigurationValidator("Security", ConfigurationValidationCategory.Security, (req, items) =>
                {
                    if (settings.DeveloperMode)
                        items.Add(Item("security.devmode.on", ConfigurationValidationCategory.Security, Sev.Info,
                            "Developer Mode is ON — advanced surfaces are visible. Tool permissions are still enforced.",
                            key: nameof(settings.DeveloperMode)));

                    if (!settings.PermissionApprovalsEnabled)
                        items.Add(Item("security.approvals.off", ConfigurationValidationCategory.Security, Sev.Warning,
                            "Tool approval prompts are OFF — permission policy still applies, but nothing asks you before gated actions.",
                            key: nameof(settings.PermissionApprovalsEnabled),
                            hint: "Re-enable approvals in Settings → Agent Permissions."));

                    var surfaces = new List<string>();
                    if (settings.AllowWebSearch) surfaces.Add("web search");
                    if (settings.BrowserAutomationEnabled && settings.BrowserAllowPublicWeb) surfaces.Add("public-web browsing");
                    if (!string.IsNullOrWhiteSpace(settings.ApiBaseUrl)) surfaces.Add("cloud LLM");
                    if (surfaces.Count > 0)
                        items.Add(Item("security.network.summary", ConfigurationValidationCategory.Security, Sev.Info,
                            $"Network-reaching features enabled: {string.Join(", ", surfaces)}. Each remains permission-gated per call."));

                    if (settings.BrowserAutomationEnabled && settings.BrowserAllowPublicWeb && !settings.PermissionApprovalsEnabled)
                        items.Add(Item("security.policy.publicweb-no-approvals", ConfigurationValidationCategory.Security, Sev.Warning,
                            "Public-web browsing is enabled while approval PROMPTS are off — actions remain policy-gated, but nothing asks you first.",
                            hint: "Re-enable approvals in Settings → Agent Permissions, or turn public-web browsing off."));
                    var center = sp.GetService<Core.Security.ISecurityPolicyCenter>();
                    if (center is not null)
                    {
                        var effective = center.GetEffectivePolicy();
                        if (effective.Conflicts.Count > 0)
                            items.Add(Item("security.policy.conflicts", ConfigurationValidationCategory.Security, Sev.Warning,
                                $"The Security Policy Center detected {effective.Conflicts.Count} allow-vs-deny conflict(s) — deny wins; review the matrix.",
                                hint: "Open Settings → Security & Permissions Center (Developer Mode) for the conflict list."));
                    }
                }),

                new DelegateConfigurationValidator("Storage", ConfigurationValidationCategory.Storage, (req, items) =>
                {
                    try
                    {
                        var root = LLATIA.Services.BackendStoragePaths.DocumentsDirectory;
                        Directory.CreateDirectory(root);
                        var probe = Path.Combine(root, ".write-probe");
                        File.WriteAllText(probe, "ok");
                        File.Delete(probe);
                    }
                    catch (Exception ex)
                    {
                        items.Add(Item("storage.root.readonly", ConfigurationValidationCategory.Storage, Sev.Critical,
                            $"The app data folder (Documents\\LLATIA) is not writable ({ex.GetType().Name}) — settings, memory, and policies cannot persist.",
                            hint: "Check disk space and folder permissions."));
                    }
                }),
            };

            return list;
        }


        private static class Sev
        {
            public const ConfigurationValidationSeverity Info = ConfigurationValidationSeverity.Info;
            public const ConfigurationValidationSeverity Warning = ConfigurationValidationSeverity.Warning;
            public const ConfigurationValidationSeverity Error = ConfigurationValidationSeverity.Error;
            public const ConfigurationValidationSeverity Critical = ConfigurationValidationSeverity.Critical;
        }

        private static ConfigurationValidationItem Item(
            string id, ConfigurationValidationCategory category, ConfigurationValidationSeverity severity, string message,
            string? key = null, string? value = null, string? hint = null,
            bool canContinue = true, bool requiresRestart = false) =>
            new(id, category, severity, message)
            {
                SettingKey = key,
                DisplayValue = value,
                FixHint = hint is null ? null : new ConfigurationValidationFixHint(hint),
                CanContinue = canContinue,
                RequiresRestart = requiresRestart,
                Source = category.ToString(),
            };

        private static void CheckPolicyFile(List<ConfigurationValidationItem> items, string id,
            ConfigurationValidationCategory category, string fileName, string display)
        {
            try
            {
                var path = Path.Combine(LLATIA.Services.BackendStoragePaths.DocumentsDirectory, fileName);
                if (!File.Exists(path)) return;
                using var _ = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            }
            catch
            {
                items.Add(Item(id, category, Sev.Warning,
                    $"The {display} policy file is unreadable or corrupt — built-in defaults are in effect.",
                    key: fileName,
                    hint: $"Delete Documents\\LLATIA\\{fileName} to reset it cleanly."));
            }
        }

        private static void CheckDomainList(List<ConfigurationValidationItem> items, string id, string key, string? csv)
        {
            if (string.IsNullOrWhiteSpace(csv)) return;
            foreach (var entry in csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (entry.Contains("://", StringComparison.Ordinal) || entry.Contains(' ', StringComparison.Ordinal))
                {
                    items.Add(Item(id, ConfigurationValidationCategory.BrowserAutomation, Sev.Warning,
                        $"Domain list entries should be bare hostnames (found \"{entry}\").",
                        key: key, hint: "Use entries like example.com — no scheme, no spaces."));
                    return;
                }
            }
        }


        private static void CheckFolderPath(List<ConfigurationValidationItem> items, string id, string key, string? path, string label)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            if (Core.Configuration.ConfigurationPathSafety.HasTraversal(path))
            {
                items.Add(Item($"{id}.traversal", ConfigurationValidationCategory.Workspace, Sev.Error,
                    $"The {label} path contains \"..\" (directory traversal) — that is not allowed.",
                    key: key, value: Path.GetFileName(path.TrimEnd('/', '\\')),
                    hint: $"Pick a concrete folder for the {label} (no \"..\" segments).", canContinue: false));
                return;
            }
            if (Core.Configuration.ConfigurationPathSafety.LooksLikeFileNotFolder(path))
                items.Add(Item($"{id}.notfolder", ConfigurationValidationCategory.Workspace, Sev.Error,
                    $"The {label} points at a file, not a folder — it must be a directory (never a database, model, image, or settings file).",
                    key: key, value: Path.GetFileName(path),
                    hint: $"Choose a folder for the {label}, not a file.", canContinue: false));
        }

        private static void CheckNoTraversal(List<ConfigurationValidationItem> items, string id, string key, string? path, string label)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            if (Core.Configuration.ConfigurationPathSafety.HasTraversal(path))
                items.Add(Item($"{id}.traversal", ConfigurationValidationCategory.Workspace, Sev.Error,
                    $"The {label} path contains \"..\" (directory traversal) — that is not allowed.",
                    key: key, value: Path.GetFileName(path),
                    hint: $"Re-pick the {label} with a direct path (no \"..\" segments).", canContinue: false));
        }
    }
}
