
using System;
using System.Collections.Generic;
using System.Linq;

namespace LLATIA.Core.Configuration
{
    public sealed record AgentReloadEntry(
        string Key,
        ConfigurationReloadScope Scope,
        ConfigurationReloadRequirement Requirement,
        ConfigurationChangeRisk Risk,
        IReadOnlyList<string> Modules,
        string Message)
    {
        public bool PermissionReview { get; init; }
    }

    public static class AgentReloadCatalog
    {
        public static readonly IReadOnlySet<string> AgentModules = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "AgenticTools", "SkillSystem", "Subagents", "SubagentSupervisor", "BrowserAutomation",
            "PermissionService", "SecurityPolicy", "ConnectorGateway", "McpDiscovery", "WebSearch",
            "AutomationScheduler", "ArtifactTraceStore", "EvalHarness", "AgentResources",
            "DataLifecycle", "RAG", "Planner", "Reranker", "Agentic",
        };

        public static bool TouchesAgentModule(IEnumerable<string>? modules) =>
            modules is not null && modules.Any(AgentModules.Contains);

        public static AgentReloadEntry? Find(string key) => ByKey.TryGetValue(key, out var e) ? e : null;

        public static IReadOnlyList<AgentReloadEntry> Entries { get; } = new List<AgentReloadEntry>
        {
            new(Key("BrowserDriverMode"), ConfigurationReloadScope.Agentic,
                ConfigurationReloadRequirement.RequiresServiceRestart, ConfigurationChangeRisk.Medium,
                new[] { "BrowserAutomation" },
                "Saved — NEW browser sessions use the new driver; active sessions keep the old one until they close (restart the browser service to switch immediately)."),
            new(Key("BrowserMaxSessions"), ConfigurationReloadScope.Agentic,
                ConfigurationReloadRequirement.Immediate, ConfigurationChangeRisk.Low,
                new[] { "BrowserAutomation" },
                "This change takes effect now (checked when the next session opens; existing sessions are not closed)."),
            new(Key("BrowserAllowedDomains"), ConfigurationReloadScope.Agentic,
                ConfigurationReloadRequirement.Immediate, ConfigurationChangeRisk.Medium,
                new[] { "BrowserAutomation" },
                "This change takes effect now — the URL policy re-applies live to every subsequent navigation."),
            new(Key("BrowserBlockedDomains"), ConfigurationReloadScope.Agentic,
                ConfigurationReloadRequirement.Immediate, ConfigurationChangeRisk.Medium,
                new[] { "BrowserAutomation" },
                "This change takes effect now — the URL policy re-applies live to every subsequent navigation."),
            new(Key("BrowserAllowLocalhost"), ConfigurationReloadScope.Agentic,
                ConfigurationReloadRequirement.Immediate, ConfigurationChangeRisk.Medium,
                new[] { "BrowserAutomation" },
                "This change takes effect now (target-class policy is a live check)."),
            new(Key("BrowserAllowFilePreviews"), ConfigurationReloadScope.Agentic,
                ConfigurationReloadRequirement.Immediate, ConfigurationChangeRisk.Medium,
                new[] { "BrowserAutomation" },
                "This change takes effect now (target-class policy is a live check)."),
        };

        private static readonly IReadOnlyDictionary<string, AgentReloadEntry> ByKey =
            Entries.ToDictionary(e => e.Key, StringComparer.Ordinal);

        private static string Key(string name) => name;
    }
}
