using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using LLATIA.Core.Configuration;
using LLATIA.SettingsSchema;

namespace LLATIA.Services.Configuration
{
    public static class AppSettingDescriptors
    {
        public static readonly IReadOnlyList<string> ImmediateRebuildKeys = new[]
        {
            nameof(AppSettings.EnableLocalApi), nameof(AppSettings.LocalApiPort), nameof(AppSettings.BrowserDriverMode),
        };

        public static IReadOnlyList<SettingDescriptor> Build(AppSettings settings, IConfigurationReloadService reload)
        {
            var rebuildKeys = new HashSet<string>(ImmediateRebuildKeys, StringComparer.Ordinal);
            var list = new List<SettingDescriptor>();

            SettingDescriptor Configurable(string key, string display, string category, string[] affected,
                string warning, Func<SettingValidationResult>? validate = null, bool secret = false, bool securityReview = false)
            {
                var req = reload.Classify(key);
                var behavior = SettingApplyBehaviorMap.From(req);
                var schema = DesktopSettingsSchema.DesktopApplicationDescriptors.FirstOrDefault(item =>
                    string.Equals(item.Key, key, StringComparison.Ordinal)) ?? new SettingDescriptor
                {
                    Key = key,
                    DisplayName = display,
                    Category = category,
                    Behavior = behavior,
                };
                return schema with
                {
                    Behavior = behavior, Requirement = req,
                    AffectedServices = affected, Availability = SettingAvailability.Configurable,
                    HasImmediateRebuild = behavior == SettingApplyBehavior.RuntimeRebuild && rebuildKeys.Contains(key),
                    SecurityReview = securityReview, WarningText = warning,
                    PlainLanguage = schema.PlainLanguage.Length > 0
                        ? schema.PlainLanguage
                        : SettingApplyBehaviorMap.PlainLabel(behavior),
                    IsSecret = secret, IsWriteOnly = secret,
                    CurrentValueSummary = () => Summary(settings, key, secret),
                    Validate = validate,
                };
            }

            SettingDescriptor Managed(string key, string display, string category, SettingApplyBehavior behavior,
                string[] affected, string note)
            {
                var schema = DesktopSettingsSchema.DesktopApplicationDescriptors.FirstOrDefault(item =>
                    string.Equals(item.Key, key, StringComparison.Ordinal)) ?? new SettingDescriptor
                {
                    Key = key,
                    DisplayName = display,
                    Category = category,
                    Behavior = behavior,
                };
                return schema with
                {
                    Behavior = behavior,
                    Requirement = behavior == SettingApplyBehavior.RestartRequired
                        ? ConfigurationReloadRequirement.RequiresAppRestart : ConfigurationReloadRequirement.RequiresServiceRestart,
                    AffectedServices = affected, Availability = SettingAvailability.FixedManaged,
                    Visibility = SettingVisibility.Managed,
                    WarningText = note, PlainLanguage = "Managed by the app — not a user setting in this build.",
                    CurrentValueSummary = () => "(managed)",
                };
            }

            list.Add(Configurable(nameof(AppSettings.AgenticWorkspaceRoot), "Agentic workspace folder", "Agentic",
                new[] { "AgenticTools", "SkillSystem", "Subagents" },
                "Restart needed so the file-tool sandbox rebuilds on the new folder.",
                validate: () => DirOk(settings.AgenticWorkspaceRoot, "workspace folder")));

            list.Add(Configurable(nameof(AppSettings.BrowserDriverMode), "Browser driver mode", "Browser",
                new[] { "BrowserAutomation" },
                "New browser sessions use the new driver after a quick refresh; active sessions keep the old one until they close."));

            list.Add(Configurable(nameof(AppSettings.ModelRepositoryPath), "Model library folder", "AI Model",
                new[] { "ModelScanner" }, "Restart needed so the model library watches the new folder.",
                validate: () => DirOk(settings.ModelRepositoryPath, "model folder")));

            list.Add(Configurable(nameof(AppSettings.ModelLoadMode), "Inference backend mode", "Inference backend",
                new[] { "LlamaEngine" }, "Restart the app to switch the GPU/CPU backend."));
            list.Add(Configurable(nameof(AppSettings.AllowCpuFallback), "Allow CPU fallback", "Inference backend",
                new[] { "LlamaEngine" }, "Applies at the next model load."));
            list.Add(Configurable(nameof(AppSettings.LoraFailurePolicy), "LoRA failure policy", "Inference backend",
                new[] { "LlamaEngine" }, "Applies at the next model load."));

            list.Add(Configurable(nameof(AppSettings.EnableLocalApi), "Local API on/off", "Local API",
                new[] { "OpenAiServer" }, "The local API restarts itself when this changes."));
            list.Add(Configurable(nameof(AppSettings.LocalApiPort), "Local API port", "Local API",
                new[] { "OpenAiServer" }, "The local API rebinds to the new port."));

            list.Add(Configurable(nameof(AppSettings.PromptTemplateOverride), "Prompt template override", "Prompt template",
                new[] { "LlamaEngine", "ContextPool" }, "Reload the model to render with the new prompt format."));

            list.Add(Configurable(nameof(AppSettings.EmbeddingModelPath), "Embedding model file", "Memory / Embeddings",
                new[] { "EmbeddingProvider", "RAG" },
                "New embeddings use it on next load; re-embed the corpus so old memories match.",
                validate: () => FileOk(settings.EmbeddingModelPath, "embedding model")));

            list.Add(Managed(nameof(AppSettings.TelemetryExternalExporterEnabled), "External telemetry exporter", "Diagnostics",
                SettingApplyBehavior.HotReload, new[] { "Observability" },
                "Unavailable in this Desktop build. Standard telemetry and diagnostic bundles remain local-only."));
            list.Add(Configurable(nameof(AppSettings.TelemetryEnterpriseAuditEnabled), "Enterprise audit stream", "Diagnostics",
                new[] { "Observability" }, "Keeps enterprise audit separate from product analytics and stores only allowlisted fields."));
            list.Add(Configurable(nameof(AppSettings.TelemetryProductAnalyticsEnabled), "Product analytics stream", "Diagnostics",
                new[] { "Observability" }, "Aggregate product telemetry only; personal productivity scoring is prohibited."));

            list.Add(Managed("ConnectorConfiguration", "MCP / connector configuration", "Connectors",
                SettingApplyBehavior.RuntimeRebuild, new[] { "ConnectorGateway", "McpDiscovery" },
                "Connectors and MCP servers are managed at runtime by the Connector Gateway, not a settings file — changes apply per (re)connect."));
            list.Add(Managed("ActiveModelFilePath", "Active model file", "AI Model",
                SettingApplyBehavior.RuntimeRebuild, new[] { "LlamaEngine" },
                "The active model is chosen at load time (model picker), not stored as a path setting; switching reloads the engine."));
            list.Add(Managed("DreamingLearningPromptPaths", "Dreaming / Learning prompt paths", "Memory / Learning",
                SettingApplyBehavior.RestartRequired, new[] { "Dreaming", "AgentLearning" },
                "Dreaming and Learning prompts ship with the app via a versioned loader — not a user-set path."));
            list.Add(Managed("ExtensionPackageRoots", "Extension / plugin package roots", "Extensions",
                SettingApplyBehavior.RestartRequired, new[] { "PluginRegistry", "ExtensionSupplyChain" },
                "Plugin/skill/extension package roots are fixed/managed under the app-data folder."));
            list.Add(Managed("LogVerbosity", "Logging / diagnostic verbosity", "Diagnostics",
                SettingApplyBehavior.RestartRequired, new[] { "Logging" },
                "The log level is set at startup; changing it needs an app restart in this build."));
            list.Add(Managed("MemoryDatabasePath", "Memory database location", "Memory / Storage",
                SettingApplyBehavior.RestartRequired, new[] { "MemoryStore" },
                "The memory database lives in the managed app-data folder and is not relocatable in this build."));

            return list;
        }


        private static string Summary(AppSettings settings, string key, bool secret)
        {
            try
            {
                var element = JsonSerializer.SerializeToElement(settings.ToData());
                if (!element.TryGetProperty(key, out var prop)) return "(n/a)";
                if (secret)
                    return prop.ValueKind is JsonValueKind.Null
                        || (prop.ValueKind == JsonValueKind.String && string.IsNullOrEmpty(prop.GetString()))
                        ? "(not set)" : "(set)";
                return prop.ValueKind switch
                {
                    JsonValueKind.Null => "(not set)",
                    JsonValueKind.Array => $"{prop.GetArrayLength()} item(s)",
                    JsonValueKind.String => Clip(prop.GetString() ?? ""),
                    _ => Clip(prop.ToString()),
                };
            }
            catch { return "(unavailable)"; }
        }

        private static string Clip(string v) =>
            string.IsNullOrEmpty(v) ? "(empty)" : v.Length <= 60 ? v : "…" + v[^57..];

        private static SettingValidationResult DirOk(string? path, string label) =>
            string.IsNullOrWhiteSpace(path) || Directory.Exists(path)
                ? SettingValidationResult.Pass()
                : SettingValidationResult.Fail($"The {label} does not exist.");

        private static SettingValidationResult FileOk(string? path, string label) =>
            string.IsNullOrWhiteSpace(path) || File.Exists(path)
                ? SettingValidationResult.Pass()
                : SettingValidationResult.Fail($"The {label} file was not found.");
    }
}
