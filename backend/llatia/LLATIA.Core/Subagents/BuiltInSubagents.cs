
using System;
using System.Collections.Generic;

namespace LLATIA.Core.Subagents;

public static class BuiltInSubagents
{
    public static IReadOnlyList<SubagentDefinition> All { get; } = new[]
    {
        new SubagentDefinition
        {
            Id = SubagentId.From("research-agent"),
            Role = SubagentRole.Research,
            DisplayName = "Research Agent",
            Description = "Investigates a question using memory, conversation history, and (if allowed) the live web + page inspection.",
            Instructions = "You are a careful researcher. Break the question into sub-questions, gather evidence with the available tools, " +
                           "separate established facts from inference, cite the sources you used, and finish with a concise synthesis. Never guess when a tool can check.",
            AllowedTools = new[] { "search_memory", "recall_conversation", "web_search", "browser.get_page_info", "browser.extract_text" },
            RequiredPermissions = new[] { "Memory", "Network", "BrowserRead" },
            PreferredSkills = new[] { "web-research" },
            CapabilityTags = new[] { "research", "web", "memory", "synthesis" },
            ContextPolicy = SubagentContextPolicy.SharedTaskSummaryOnly,
            MemoryPolicy = SubagentMemoryPolicy.ReadOnly(SubagentMemoryAccess.Semantic | SubagentMemoryAccess.Episodic | SubagentMemoryAccess.Web | SubagentMemoryAccess.Artifact),
            RiskLevel = SubagentRiskLevel.Medium,
            MaxIterations = 4, MaxTokens = 1200, TimeoutSeconds = 90,
        },

        new SubagentDefinition
        {
            Id = SubagentId.From("memory-curator-agent"),
            Role = SubagentRole.MemoryCurator,
            DisplayName = "Memory Curator Agent",
            Description = "Reviews long-term memory and proposes consolidations/updates (suggestion-only — never writes).",
            Instructions = "You curate long-term memory. Sample relevant memories, find duplicates / stale / contradictory facts, and PROPOSE a keep/merge/update/drop plan with one-line reasons. " +
                           "You must NOT modify anything — output a suggestion the user can apply.",
            AllowedTools = new[] { "search_memory", "recall_conversation" },
            RequiredPermissions = new[] { "Memory" },
            PreferredSkills = new[] { "memory-curator" },
            CapabilityTags = new[] { "memory", "curation", "cleanup" },
            ContextPolicy = SubagentContextPolicy.SharedMemoryAllowed,
            MemoryPolicy = new SubagentMemoryPolicy
            {
                Access = SubagentMemoryAccess.Semantic | SubagentMemoryAccess.Episodic | SubagentMemoryAccess.Metadata,
                AllowLongTermWrite = false,
                WritesAreProposalOnly = true,
            },
            RiskLevel = SubagentRiskLevel.Low,
            MaxIterations = 4, MaxTokens = 1000, TimeoutSeconds = 90,
        },

        new SubagentDefinition
        {
            Id = SubagentId.From("unity-director-agent"),
            Role = SubagentRole.UnityDirector,
            DisplayName = "Unity Director Agent",
            Description = "Suggests desktop-companion/game state + animation commands as text (does not control Unity directly in this version).",
            Instructions = "You direct the desktop companion / game experience. Given the situation, propose specific state changes and animation cues as a short, ordered plan. " +
                           "You have no direct Unity-control tools here — output suggestions for the host to apply (which will require its own approval).",
            AllowedTools = System.Array.Empty<string>(),
            RequiredPermissions = new[] { "UnityControl" },
            CapabilityTags = new[] { "unity", "companion", "game", "animation" },
            ContextPolicy = SubagentContextPolicy.SharedTaskSummaryOnly,
            MemoryPolicy = SubagentMemoryPolicy.ReadOnly(SubagentMemoryAccess.UnityState),
            RiskLevel = SubagentRiskLevel.Medium,
            MaxIterations = 2, MaxTokens = 800, TimeoutSeconds = 45,
        },

        new SubagentDefinition
        {
            Id = SubagentId.From("diagnostics-agent"),
            Role = SubagentRole.Diagnostics,
            DisplayName = "Diagnostics Agent",
            Description = "Inspects local state (memory + workspace files, read-only) and suggests fixes.",
            Instructions = "You are a diagnostics specialist. Use the read-only tools to inspect the relevant state, identify the most likely cause, and suggest a concrete next step. " +
                           "Read-only: never change settings, files, or memory — recommend, don't act.",
            AllowedTools = new[] { "search_memory", "list_files", "search_files", "read_file" },
            RequiredPermissions = new[] { "Memory", "FileRead" },
            PreferredSkills = new[] { "rag-diagnostics", "model-load-troubleshooting" },
            CapabilityTags = new[] { "diagnostics", "files", "memory", "troubleshooting" },
            ContextPolicy = SubagentContextPolicy.ReadOnlyWorkspace,
            MemoryPolicy = SubagentMemoryPolicy.ReadOnly(SubagentMemoryAccess.Semantic | SubagentMemoryAccess.Diagnostics | SubagentMemoryAccess.Artifact),
            RiskLevel = SubagentRiskLevel.Low,
            MaxIterations = 4, MaxTokens = 1000, TimeoutSeconds = 90,
        },

        new SubagentDefinition
        {
            Id = SubagentId.From("web-research-agent"),
            Role = SubagentRole.WebResearch,
            DisplayName = "Web Research Agent",
            Description = "Focused live-web investigation with source tracking (web + page inspection only).",
            Instructions = "You research the live web. Run narrow searches, prefer primary sources, capture Title + URL for each claim, cross-check anything surprising, and end with a sourced synthesis. " +
                           "If the network is unavailable, say so plainly.",
            AllowedTools = new[] { "web_search", "browser.get_page_info", "browser.extract_text" },
            RequiredPermissions = new[] { "Network", "BrowserRead" },
            PreferredSkills = new[] { "web-research" },
            CapabilityTags = new[] { "web", "research", "sources", "news" },
            ContextPolicy = SubagentContextPolicy.IsolatedContext,
            MemoryPolicy = SubagentMemoryPolicy.ReadOnly(SubagentMemoryAccess.Web | SubagentMemoryAccess.Artifact),
            RiskLevel = SubagentRiskLevel.Medium,
            MaxIterations = 4, MaxTokens = 1200, TimeoutSeconds = 90,
        },

        new SubagentDefinition
        {
            Id = SubagentId.From("project-analysis-agent"),
            Role = SubagentRole.CodeReview,
            DisplayName = "Project Analysis Agent",
            Description = "Read-only inspection of workspace files + memory to summarize structure or answer code/project questions (never edits).",
            Instructions = "You analyze the local project read-only. Use the file + memory tools to locate the relevant code/config, summarize what you find, and answer the question with file references. " +
                           "You must NOT modify, create, or delete anything — describe and recommend only.",
            AllowedTools = new[] { "list_files", "search_files", "read_file", "search_memory" },
            RequiredPermissions = new[] { "FileRead", "Memory" },
            PreferredSkills = new[] { "rag-diagnostics" },
            CapabilityTags = new[] { "code", "project", "files", "analysis", "diagnostics" },
            ContextPolicy = SubagentContextPolicy.ReadOnlyWorkspace,
            MemoryPolicy = SubagentMemoryPolicy.ReadOnly(SubagentMemoryAccess.Semantic | SubagentMemoryAccess.Artifact),
            RiskLevel = SubagentRiskLevel.Low,
            MaxIterations = 4, MaxTokens = 1200, TimeoutSeconds = 90,
        },
    };
}
