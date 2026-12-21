
using System;
using System.Collections.Generic;
using Microsoft.Extensions.DependencyInjection;
using LLATIA.Core.Security;

namespace LLATIA.Services.Security
{
    public static class AppSecurityPolicyRules
    {
        public static IReadOnlyList<SecurityPolicyRule> Build(AppSettings settings, IServiceProvider sp)
        {
            var rules = new List<SecurityPolicyRule>();
            var fullAccess = sp.GetService<Core.Permissions.IToolPermissionService>()?.FullAccessOverride == true;
            void Add(string id, SecurityPolicyCategory cat, SecurityPolicyDecisionKind decision,
                SecurityPolicyRiskLevel risk, SecurityPolicyRuleSource source, string description,
                string? constraint = null, string? fix = null)
                => rules.Add(new SecurityPolicyRule(id, cat, decision, risk, source, description)
                { Constraint = constraint, FixHint = fix });

            if (settings.AllowWebSearch)
                Add("net.websearch.on", SecurityPolicyCategory.NetworkAccess, SecurityPolicyDecisionKind.AllowWithConstraints,
                    SecurityPolicyRiskLevel.Medium, SecurityPolicyRuleSource.GlobalPolicy,
                    "Web search is enabled — queries go to the configured search scraper.",
                    constraint: "intent-gated per message; results pass the tool-result boundary");
            else
                Add("net.websearch.off", SecurityPolicyCategory.NetworkAccess, SecurityPolicyDecisionKind.Deny,
                    SecurityPolicyRiskLevel.Medium, SecurityPolicyRuleSource.GlobalPolicy,
                    "Web search is OFF — agent web retrieval is refused.",
                    fix: "Enable web search in Settings if you want live results.");

            if (!settings.BrowserAutomationEnabled)
                Add("browser.off", SecurityPolicyCategory.BrowserRead, SecurityPolicyDecisionKind.Deny,
                    SecurityPolicyRiskLevel.Medium, SecurityPolicyRuleSource.BrowserPolicy,
                    "Browser automation is OFF — every browser action is refused.",
                    fix: "Enable it in Settings → Browser Automation (isolated, cookieless context).");
            else
            {
                Add("browser.read.on", SecurityPolicyCategory.BrowserRead, SecurityPolicyDecisionKind.AllowWithConstraints,
                    SecurityPolicyRiskLevel.Medium, SecurityPolicyRuleSource.BrowserPolicy,
                    "Browser reading is enabled for the allowed target classes only.",
                    constraint: $"targets: {(settings.BrowserAllowLocalhost ? "localhost " : "")}{(settings.BrowserAllowPublicWeb ? "public-web " : "")}{(settings.BrowserAllowFilePreviews ? "file-previews" : "")}".Trim());
                Add(
                    fullAccess ? "browser.action.full_access" : "browser.action.approval",
                    SecurityPolicyCategory.BrowserAction,
                    fullAccess ? SecurityPolicyDecisionKind.AllowWithConstraints : SecurityPolicyDecisionKind.RequireApproval,
                    SecurityPolicyRiskLevel.High,
                    fullAccess ? SecurityPolicyRuleSource.UserOverride : SecurityPolicyRuleSource.BrowserPolicy,
                    fullAccess
                        ? "Full Access allows browser actions without approval prompts; configured URL policies still apply."
                        : "Click/type browser actions always require approval (existing browser policy).");
                Add(settings.BrowserAllowPublicWeb ? "browser.publicweb.on" : "browser.publicweb.off",
                    SecurityPolicyCategory.PublicWeb,
                    settings.BrowserAllowPublicWeb ? SecurityPolicyDecisionKind.RequireApproval : SecurityPolicyDecisionKind.Deny,
                    SecurityPolicyRiskLevel.High, SecurityPolicyRuleSource.BrowserPolicy,
                    settings.BrowserAllowPublicWeb
                        ? "Public-web browsing is enabled — every navigation stays URL-policy + permission gated."
                        : "Public-web browsing is OFF.",
                    constraint: settings.BrowserAllowPublicWeb && !string.IsNullOrWhiteSpace(settings.BrowserAllowedDomains)
                        ? "domain allow-list active" : null);
            }

            if (string.IsNullOrWhiteSpace(settings.AgenticWorkspaceRoot))
                Add("workspace.unset", SecurityPolicyCategory.WorkspaceAccess, SecurityPolicyDecisionKind.Deny,
                    SecurityPolicyRiskLevel.Medium, SecurityPolicyRuleSource.WorkspacePolicy,
                    "No workspace folder is set — agent file tools are disabled entirely.",
                    fix: "Pick a folder in Settings → Agentic Search to enable confined file tools.");
            else
            {
                Add("workspace.confined", SecurityPolicyCategory.WorkspaceAccess, SecurityPolicyDecisionKind.AllowWithConstraints,
                    SecurityPolicyRiskLevel.Medium, SecurityPolicyRuleSource.WorkspacePolicy,
                    "File tools are confined to the configured workspace folder (traversal is rejected).",
                    constraint: "workspace-root only; list/search/read");
                Add("file.read.scope", SecurityPolicyCategory.FileRead, SecurityPolicyDecisionKind.AllowWithConstraints,
                    SecurityPolicyRiskLevel.Medium, SecurityPolicyRuleSource.WorkspacePolicy,
                    "Reads outside the workspace root are refused by the file scanner.",
                    constraint: "resolved-path must stay inside the root");
                Add("file.write.none", SecurityPolicyCategory.FileWrite, SecurityPolicyDecisionKind.Deny,
                    SecurityPolicyRiskLevel.High, SecurityPolicyRuleSource.SystemDefault,
                    "Agent file tools are read-only today — there is no write tool.",
                    fix: "A future write tool must arrive permission-gated.");
            }

            Add("tools.profile", SecurityPolicyCategory.ToolRead, SecurityPolicyDecisionKind.AllowWithConstraints,
                SecurityPolicyRiskLevel.Low, SecurityPolicyRuleSource.PermissionProfile,
                $"Tool calls run under the '{settings.PermissionProfile}' permission profile.",
                constraint: "per-category defaults + per-call verdicts (Tool Permission System is authoritative)");
            Add(
                fullAccess ? "tools.full_access" : "tools.write.approval",
                SecurityPolicyCategory.ToolWrite,
                fullAccess ? SecurityPolicyDecisionKind.AllowWithConstraints : SecurityPolicyDecisionKind.RequireApproval,
                SecurityPolicyRiskLevel.High,
                fullAccess ? SecurityPolicyRuleSource.UserOverride : SecurityPolicyRuleSource.PermissionProfile,
                fullAccess
                    ? "Full Access authorizes known tool actions, including high-risk and desktop-control actions. Explicit credential and configured network policies apply."
                    : "State-changing tool actions require approval per the permission profile.");
            if (!settings.PermissionApprovalsEnabled)
                Add("tools.approvals.off", SecurityPolicyCategory.ToolWrite, SecurityPolicyDecisionKind.RequireReview,
                    SecurityPolicyRiskLevel.High, SecurityPolicyRuleSource.UserOverride,
                    "Approval PROMPTS are disabled — policy still applies, but nothing asks first.",
                    fix: "Re-enable approvals in Settings → Agent Permissions.");

            Add("connector.start.approval", SecurityPolicyCategory.ConnectorAction, SecurityPolicyDecisionKind.RequireApproval,
                SecurityPolicyRiskLevel.High, SecurityPolicyRuleSource.ConnectorPolicy,
                "Starting a connector and every side-effect tool call are permission-gated (existing gateway).");
            Add("connector.read.gated", SecurityPolicyCategory.ConnectorRead, SecurityPolicyDecisionKind.AllowWithConstraints,
                SecurityPolicyRiskLevel.Medium, SecurityPolicyRuleSource.ConnectorPolicy,
                "Connector reads run only on explicitly started connectors.",
                constraint: "disabled by default; per-call permission checks");
            Add("mcp.tool.gated", SecurityPolicyCategory.McpTool, SecurityPolicyDecisionKind.RequireApproval,
                SecurityPolicyRiskLevel.High, SecurityPolicyRuleSource.ConnectorPolicy,
                "MCP tool calls ride the connector permission gate; side-effect tools always ask.");
            Add("plugin.capability.review", SecurityPolicyCategory.PluginCapability, SecurityPolicyDecisionKind.RequireApproval,
                SecurityPolicyRiskLevel.Medium, SecurityPolicyRuleSource.PluginManifest,
                "Plugin install/enable revalidates the manifest and is approval-gated; plugins never run scripts.",
                constraint: "manifests REQUEST capabilities; only user policy grants them");

            Add("process.lora.sandbox", SecurityPolicyCategory.LoraTraining, SecurityPolicyDecisionKind.RequireApproval,
                SecurityPolicyRiskLevel.Critical, SecurityPolicyRuleSource.GlobalPolicy,
                "LoRA training runs ONLY through the sandbox: argument-array exec, path allowlists, minimal env, offline flags, bounded logs, tree-kill.",
                constraint: "ExternalScript High approval every run; adapter must validate before any reload");
            Add("process.external.deny", SecurityPolicyCategory.ExternalProcess, SecurityPolicyDecisionKind.Deny,
                SecurityPolicyRiskLevel.Critical, SecurityPolicyRuleSource.SystemDefault,
                "Arbitrary external processes are not a capability — only the LoRA sandbox path exists.");

            if (settings.EnableLocalApi)
            {
                var hasKey = settings.HasUsableLocalApiKey(sp.GetService<Core.Api.ILocalApiSecurityGateway>());
                Add("api.on", SecurityPolicyCategory.LocalApiAccess, SecurityPolicyDecisionKind.AllowWithConstraints,
                    SecurityPolicyRiskLevel.Medium, SecurityPolicyRuleSource.GlobalPolicy,
                    hasKey
                        ? "Local API is ON and requires a valid bearer token."
                        : "Local API is waiting for a valid key.",
                    constraint: "loopback HTTP; rate limits + body caps enforced per request",
                    fix: hasKey ? null : "Generate an API key in Settings → Connectivity.");
            }
            else
                Add("api.off", SecurityPolicyCategory.LocalApiAccess, SecurityPolicyDecisionKind.Deny,
                    SecurityPolicyRiskLevel.Low, SecurityPolicyRuleSource.GlobalPolicy, "Local API server is OFF.");

            if (string.IsNullOrWhiteSpace(settings.ApiBaseUrl))
                Add("cloud.localonly", SecurityPolicyCategory.CloudModelUse, SecurityPolicyDecisionKind.Deny,
                    SecurityPolicyRiskLevel.Medium, SecurityPolicyRuleSource.GlobalPolicy,
                    "No cloud endpoint is configured — the app is local-only (the private default).");
            else
                Add("cloud.configured", SecurityPolicyCategory.CloudModelUse, SecurityPolicyDecisionKind.AllowWithConstraints,
                    SecurityPolicyRiskLevel.High, SecurityPolicyRuleSource.GlobalPolicy,
                    "A cloud LLM endpoint is configured — routed requests may leave this machine.",
                    constraint: "model-router policy decides per request; local-only mode blocks fallback");
            Add("cloud.embeddings.local", SecurityPolicyCategory.EmbeddingCloudUse, SecurityPolicyDecisionKind.Deny,
                SecurityPolicyRiskLevel.Medium, SecurityPolicyRuleSource.SystemDefault,
                "Embeddings are computed locally (GGUF) — no cloud embedding path exists.");
            var voiceCloud = false;
            try { voiceCloud = sp.GetService<Core.Voice.ITtsService>()?.Policy.AllowCloud == true; } catch { }
            Add(voiceCloud ? "voice.cloud.on" : "voice.cloud.off", SecurityPolicyCategory.VoiceCloudUse,
                voiceCloud ? SecurityPolicyDecisionKind.RequireReview : SecurityPolicyDecisionKind.Deny,
                SecurityPolicyRiskLevel.High, SecurityPolicyRuleSource.GlobalPolicy,
                voiceCloud ? "Cloud speech is ALLOWED — audio/text may reach a cloud provider when configured."
                           : "Cloud speech is OFF — voice stays local.",
                fix: voiceCloud ? "Disable cloud speech in Settings → Voice & Speech for fully local behavior." : null);

            Add(settings.AllowRag ? "memory.read.on" : "memory.read.off", SecurityPolicyCategory.MemoryRead,
                settings.AllowRag ? SecurityPolicyDecisionKind.Allow : SecurityPolicyDecisionKind.Deny,
                SecurityPolicyRiskLevel.Low, SecurityPolicyRuleSource.GlobalPolicy,
                settings.AllowRag ? "Memory retrieval (RAG) is enabled." : "Memory retrieval is OFF for replies.");
            Add("memory.write.curated", SecurityPolicyCategory.MemoryWrite, SecurityPolicyDecisionKind.AllowWithConstraints,
                SecurityPolicyRiskLevel.Medium, SecurityPolicyRuleSource.SystemDefault,
                "Memory writes flow through extraction/curation with provenance; user feedback can revise/reject.",
                constraint: "bounded layers/TTLs; rejected+sensitive excluded from retrieval");
            Add("memory.sensitive.excluded", SecurityPolicyCategory.SensitiveMemory, SecurityPolicyDecisionKind.RequireReview,
                SecurityPolicyRiskLevel.High, SecurityPolicyRuleSource.SystemDefault,
                "Sensitive-flagged memories are excluded from retrieval by default; revealing them is an explicit per-item action.");
            Add("pii.redaction", SecurityPolicyCategory.PiiStorage, SecurityPolicyDecisionKind.AllowWithConstraints,
                SecurityPolicyRiskLevel.High, SecurityPolicyRuleSource.SystemDefault,
                "Every recorded summary passes the central redactor; private-key-grade content is REJECTED from storage.",
                constraint: "SecretRedactor on all diagnostics/artifacts; reject-grade content never stored");

            Add("ipc.loopback", SecurityPolicyCategory.IpcCommand, SecurityPolicyDecisionKind.AllowWithConstraints,
                SecurityPolicyRiskLevel.Medium, SecurityPolicyRuleSource.SystemDefault,
                "IPC accepts loopback companion-client commands on the configured port; malformed payloads are rejected.",
                constraint: "local socket only; bounded message schema");
            Add("unity.control.gated", SecurityPolicyCategory.UnityControl, SecurityPolicyDecisionKind.RequireApproval,
                SecurityPolicyRiskLevel.Medium, SecurityPolicyRuleSource.PermissionProfile,
                "Unity process control (start/stop) rides the existing tool-permission gate.");

            Add("artifact.export.redacted", SecurityPolicyCategory.ArtifactExport, SecurityPolicyDecisionKind.AllowWithConstraints,
                SecurityPolicyRiskLevel.Medium, SecurityPolicyRuleSource.SystemDefault,
                "Exports/diagnostic bundles are redaction-passed before leaving the store.",
                constraint: "SecretRedactor belt-and-braces on every export");

            if (settings.DeveloperMode)
                Add("mode.developer", SecurityPolicyCategory.ToolRead, SecurityPolicyDecisionKind.AllowWithConstraints,
                    SecurityPolicyRiskLevel.Low, SecurityPolicyRuleSource.DeveloperMode,
                    "Developer Mode reveals diagnostics/details — tool permissions remain fully enforced.",
                    constraint: "visibility only; never a bypass");

            return rules;
        }
    }
}
