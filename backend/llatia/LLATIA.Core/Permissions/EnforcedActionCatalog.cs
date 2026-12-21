
using System.Collections.Generic;
using LLATIA.Core.Security;

namespace LLATIA.Core.Permissions;

public static class EnforcedActionCatalog
{
    public static IReadOnlyList<EnforcedActionDescriptor> BuildDefault()
    {
        var list = new List<EnforcedActionDescriptor>();
        void Add(string id, string module, ToolPermissionCategory cat, SecurityPolicyCategory pol,
            ToolRiskLevel risk, EnforcementStatus status, string location, string notes,
            NonInteractiveBehavior ni = NonInteractiveBehavior.FailClosed,
            bool approval = true, bool checkpoint = false)
            => list.Add(new EnforcedActionDescriptor
            {
                ActionId = id, Module = module, Category = cat, PolicyCategory = pol, Risk = risk,
                Status = status, EnforcementLocation = location, Notes = notes,
                NonInteractive = ni, ApprovalSupported = approval, CheckpointRequired = checkpoint,
            });

        Add("workspace.read_file", "Workspace", ToolPermissionCategory.FileRead, SecurityPolicyCategory.FileRead,
            ToolRiskLevel.Low, EnforcementStatus.EnforcedByOwner, "ReadFileTool.ExecuteAsync",
            "Workspace-confined read; permission evaluated per call.", NonInteractiveBehavior.AllowReadOnly);
        Add("workspace.search_files", "Workspace", ToolPermissionCategory.FileRead, SecurityPolicyCategory.FileRead,
            ToolRiskLevel.Low, EnforcementStatus.EnforcedByOwner, "SearchFilesTool.ExecuteAsync",
            "Workspace-confined search.", NonInteractiveBehavior.AllowReadOnly);
        Add("workspace.list_files", "Workspace", ToolPermissionCategory.FileRead, SecurityPolicyCategory.FileRead,
            ToolRiskLevel.Low, EnforcementStatus.EnforcedByOwner, "ListFilesTool.ExecuteAsync",
            "Workspace-confined listing.", NonInteractiveBehavior.AllowReadOnly);
        Add("workspace.write_file", "Workspace", ToolPermissionCategory.FileWrite, SecurityPolicyCategory.FileWrite,
            ToolRiskLevel.High, EnforcementStatus.Missing, "",
            "No write/move/delete tool ships yet — MUST route through the ExecutionBoundaryGuard when introduced.",
            checkpoint: true);
        Add("workspace.package_install", "Workspace", ToolPermissionCategory.Process, SecurityPolicyCategory.ExternalProcess,
            ToolRiskLevel.Critical, EnforcementStatus.Missing, "",
            "No package-installation tool ships yet — guard + checkpoint required when introduced.",
            checkpoint: true);

        Add("browser.open_read", "Browser", ToolPermissionCategory.BrowserRead, SecurityPolicyCategory.BrowserRead,
            ToolRiskLevel.Medium, EnforcementStatus.EnforcedByOwner, "BrowserAutomationService (per action)",
            "Open/read/snapshot gated by browser policy + permission category.", NonInteractiveBehavior.AllowReadOnly);
        Add("browser.interact", "Browser", ToolPermissionCategory.BrowserAction, SecurityPolicyCategory.BrowserAction,
            ToolRiskLevel.High, EnforcementStatus.EnforcedByOwner, "BrowserAutomationService (per action)",
            "Click/type/key gated; domain allow/block lists apply.");
        Add("browser.screenshot", "Browser", ToolPermissionCategory.BrowserRead, SecurityPolicyCategory.BrowserRead,
            ToolRiskLevel.Medium, EnforcementStatus.EnforcedByOwner, "BrowserAutomationService (per action)",
            "Screenshots stored via artifact store (redacted titles).", NonInteractiveBehavior.AllowReadOnly);

        Add("web.search", "Web", ToolPermissionCategory.Network, SecurityPolicyCategory.PublicWeb,
            ToolRiskLevel.Medium, EnforcementStatus.EnforcedByOwner, "WebSearchTool.ExecuteAsync",
            "Network category + live web-search master gate.", NonInteractiveBehavior.AllowReadOnly);

        Add("connector.lifecycle", "Connectors", ToolPermissionCategory.ConnectorAction, SecurityPolicyCategory.ConnectorAction,
            ToolRiskLevel.High, EnforcementStatus.EnforcedByOwner, "AgentConnectorService (enable/configure)",
            "Connector enable/config changes permission-gated.", checkpoint: true);
        Add("connector.resource_read", "Connectors", ToolPermissionCategory.ConnectorRead, SecurityPolicyCategory.ConnectorRead,
            ToolRiskLevel.Medium, EnforcementStatus.EnforcedByOwner, "ConnectorGateway (per call)",
            "Resource reads gated; results pass the tool-result boundary.", NonInteractiveBehavior.AllowReadOnly);
        Add("connector.tool_call", "Connectors", ToolPermissionCategory.ConnectorAction, SecurityPolicyCategory.McpTool,
            ToolRiskLevel.High, EnforcementStatus.EnforcedByOwner, "ConnectorGateway (per call)",
            "Side-effecting MCP/connector tool calls require approval outside trusted profiles.");
        Add("connector.prompt_import", "Connectors", ToolPermissionCategory.ConnectorRead, SecurityPolicyCategory.McpTool,
            ToolRiskLevel.High, EnforcementStatus.Missing, "",
            "MCP prompt imports are not yet evaluated at the boundary — treat imported prompts as untrusted data.");

        Add("plugin.capability_change", "Plugins", ToolPermissionCategory.Process, SecurityPolicyCategory.PluginCapability,
            ToolRiskLevel.High, EnforcementStatus.EnforcedByOwner, "AgentPluginService (install/enable)",
            "Install/enable permission-gated + manifest validation.", checkpoint: true);
        Add("plugin.uninstall", "Plugins", ToolPermissionCategory.Process, SecurityPolicyCategory.PluginCapability,
            ToolRiskLevel.Medium, EnforcementStatus.Missing, "",
            "Uninstall/update paths still need an explicit boundary evaluation.", checkpoint: true);

        Add("process.lora_training", "LoRA", ToolPermissionCategory.Process, SecurityPolicyCategory.LoraTraining,
            ToolRiskLevel.High, EnforcementStatus.EnforcedByOwner, "LoraTrainingSandbox (approve/run)",
            "Preview→approve→run sandbox; permission evaluated before launch.", NonInteractiveBehavior.InteractiveOnly);
        Add("process.external_exec", "Process", ToolPermissionCategory.ExternalScript, SecurityPolicyCategory.ExternalProcess,
            ToolRiskLevel.Critical, EnforcementStatus.Missing, "",
            "No general script/CLI execution tool ships — MUST route through the guard when introduced.",
            NonInteractiveBehavior.InteractiveOnly, checkpoint: true);

        Add("memory.curator_apply", "Memory", ToolPermissionCategory.Memory, SecurityPolicyCategory.MemoryWrite,
            ToolRiskLevel.High, EnforcementStatus.EnforcedByOwner, "MemoryCurator.ApplyAsync",
            "Review-first proposals; destructive applies permission-gated + checkpointed.", checkpoint: true);
        Add("memory.feedback_mutation", "Memory", ToolPermissionCategory.Memory, SecurityPolicyCategory.MemoryWrite,
            ToolRiskLevel.Medium, EnforcementStatus.EnforcedByOwner, "UserFeedbackService (safe apply)",
            "Checkpointed, permission-gated safe updates; hide preferred over delete.", checkpoint: true);
        Add("memory.palace_delete", "Memory", ToolPermissionCategory.Memory, SecurityPolicyCategory.MemoryWrite,
            ToolRiskLevel.High, EnforcementStatus.PreviewOnly, "",
            "Palace delete is UI-confirmed but not yet evaluated through the permission service.",
            NonInteractiveBehavior.InteractiveOnly, checkpoint: true);
        Add("memory.sensitive_reveal", "Memory", ToolPermissionCategory.Memory, SecurityPolicyCategory.SensitiveMemory,
            ToolRiskLevel.High, EnforcementStatus.PreviewOnly, "",
            "Sensitive-memory reveal is policy-explained (deny rule) but needs a boundary evaluation.",
            NonInteractiveBehavior.InteractiveOnly);
        Add("learning.memory_apply", "Learning", ToolPermissionCategory.Memory, SecurityPolicyCategory.MemoryWrite,
            ToolRiskLevel.Medium, EnforcementStatus.EnforcedAtBoundary, "AgentLearningService.StoreLearnedMemoryAsync (guard)",
            "Guard-enforced: decision immediately before the write, checkpoint-before-mutation, TOCTOU revalidation; " +
            "unattended approval-required applies revert to pending review.", checkpoint: true);
        Add("dreaming.extraction_store", "Memory", ToolPermissionCategory.Memory, SecurityPolicyCategory.MemoryWrite,
            ToolRiskLevel.Low, EnforcementStatus.EnforcedByOwner, "MemoryIngestionService (PII gate)",
            "Background chat distillation: deterministic PII gate + provenance; secrets rejected.",
            NonInteractiveBehavior.AllowReadOnly, approval: false);

        Add("persona.bundle_activate", "Persona", ToolPermissionCategory.Memory, SecurityPolicyCategory.PluginCapability,
            ToolRiskLevel.High, EnforcementStatus.PreviewOnly, "",
            "Bundle activation validates capabilities + rolls back on failure, but lacks a permission-service evaluation.",
            NonInteractiveBehavior.InteractiveOnly, checkpoint: true);
        Add("persona.import", "Persona", ToolPermissionCategory.FileRead, SecurityPolicyCategory.FileRead,
            ToolRiskLevel.Medium, EnforcementStatus.Missing, "",
            "Persona library import validates files but is not permission-evaluated yet.",
            NonInteractiveBehavior.InteractiveOnly, checkpoint: true);

        Add("settings.restore_import", "Settings", ToolPermissionCategory.FileWrite, SecurityPolicyCategory.FileWrite,
            ToolRiskLevel.High, EnforcementStatus.PreviewOnly, "",
            "Restore is VALIDATE-only today (no write path); a real restore must be guard + checkpoint gated.",
            NonInteractiveBehavior.InteractiveOnly, checkpoint: true);

        Add("artifact.export", "Artifacts", ToolPermissionCategory.FileWrite, SecurityPolicyCategory.ArtifactExport,
            ToolRiskLevel.Medium, EnforcementStatus.EnforcedByOwner, "SkillLearningService.ExportAsync / DataLifecycleService",
            "Exports are redacted bundles behind explicit user actions; skill export permission-gated.",
            NonInteractiveBehavior.InteractiveOnly);
        Add("data.cleanup_execute", "DataLifecycle", ToolPermissionCategory.FileWrite, SecurityPolicyCategory.FileWrite,
            ToolRiskLevel.Medium, EnforcementStatus.EnforcedByOwner, "DataLifecycleService (preview-first execute)",
            "Preview-first, confirm-to-execute; destructive scopes review-only.",
            NonInteractiveBehavior.InteractiveOnly);

        Add("localapi.agentic_invoke", "LocalApi", ToolPermissionCategory.LocalApi, SecurityPolicyCategory.LocalApiAccess,
            ToolRiskLevel.Medium, EnforcementStatus.EnforcedByOwner, "Per-tool boundaries via AgenticToolRegistry",
            "API key + rate limits at the server; the invoked tools hit their own permission boundaries.");

        Add("automation.run", "Automation", ToolPermissionCategory.Process, SecurityPolicyCategory.ToolWrite,
            ToolRiskLevel.Medium, EnforcementStatus.EnforcedByOwner, "AutomationSchedulerService (BeginNonInteractive)",
            "Unattended runs wrap the non-interactive scope: approval-required actions fail closed.");
        Add("subagent.spawn", "Subagents", ToolPermissionCategory.Process, SecurityPolicyCategory.ToolWrite,
            ToolRiskLevel.Medium, EnforcementStatus.EnforcedByOwner, "SubagentCoordinator",
            "Spawn gated; depth/count caps; subagents inherit tool-level boundaries.");
        Add("research.run", "Research", ToolPermissionCategory.Network, SecurityPolicyCategory.PublicWeb,
            ToolRiskLevel.Medium, EnforcementStatus.EnforcedByOwner, "ResearchOrchestrator",
            "Web research permission-gated; sources stay untrusted evidence.", NonInteractiveBehavior.AllowReadOnly);

        return list;
    }
}
