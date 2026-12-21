
using System;
using System.Collections.Generic;
using System.Linq;

namespace LLATIA.Core.Subagents;

public readonly record struct SubagentId(string Value)
{
    public static SubagentId From(string? raw)
    {
        var s = (raw ?? string.Empty).Trim().ToLowerInvariant();
        var chars = s.Select(c => char.IsLetterOrDigit(c) || c is '_' or '-' ? c : '-').ToArray();
        return new SubagentId(new string(chars).Trim('-'));
    }
    public bool IsEmpty => string.IsNullOrEmpty(Value);
    public override string ToString() => Value;
}

public enum SubagentRole { Research, MemoryCurator, UnityDirector, CodeReview, TestRunner, WebResearch, Diagnostics, GeneralAssistant }

public enum SubagentStatus { Disabled, Available, Busy, WaitingForApproval, Failed, Offline }

public enum SubagentContextPolicy { IsolatedContext, SharedTaskSummaryOnly, SharedMemoryAllowed, NoMemory, ReadOnlyWorkspace, ToolRestricted }

[Flags]
public enum SubagentCapability { None = 0, Memory = 1, Web = 2, Browser = 4, Files = 8, Connector = 16, Unity = 32 }

public sealed record SubagentToolPolicy(IReadOnlyList<string> AllowedTools, bool AllowWrites, bool AllowScripts);

public sealed record SubagentBudget(int MaxIterations, int MaxTokens, int TimeoutSeconds);

public sealed record SubagentError(string Message, string? Detail = null)
{
    public DateTimeOffset TimeUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record SubagentEvent(string Type, string Message)
{
    public DateTimeOffset TimeUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record SubagentDefinition
{
    public required SubagentId Id { get; init; }
    public required SubagentRole Role { get; init; }
    public string DisplayName { get; init; } = "";
    public bool Enabled { get; init; } = true;
    public string Description { get; init; } = "";
    public string Instructions { get; init; } = "";
    public IReadOnlyList<string> AllowedTools { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> RequiredPermissions { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> PreferredSkills { get; init; } = Array.Empty<string>();
    public SubagentContextPolicy ContextPolicy { get; init; } = SubagentContextPolicy.IsolatedContext;
    public int MaxIterations { get; init; } = 4;
    public int MaxTokens { get; init; } = 1200;
    public int TimeoutSeconds { get; init; } = 60;
    public string? ModelPreference { get; init; }

    public IReadOnlyList<string> CapabilityTags { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> AllowedConnectors { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> AllowedSkills { get; init; } = Array.Empty<string>();
    public string? ModelRouteKind { get; init; }
    public SubagentMemoryPolicy MemoryPolicy { get; init; } = SubagentMemoryPolicy.Default;
    public int ConcurrencyLimit { get; init; } = 1;
    public SubagentRiskLevel RiskLevel { get; init; } = SubagentRiskLevel.Low;
    public string? PluginId { get; init; }
    public bool IsPluginContributed => !string.IsNullOrEmpty(PluginId);

    public string Name => string.IsNullOrWhiteSpace(DisplayName) ? Id.Value : DisplayName;
    public SubagentBudget Budget => new(Math.Clamp(MaxIterations, 1, 8), Math.Clamp(MaxTokens, 128, 8192), Math.Clamp(TimeoutSeconds, 5, 600));

    public bool RequiresApproval =>
        AllowedTools.Any(IsActionTool) ||
        RequiredPermissions.Any(p => HighRiskPermissions.Contains(p.Trim()));

    public SubagentCapability Capabilities
    {
        get
        {
            var c = SubagentCapability.None;
            foreach (var t in AllowedTools)
            {
                var n = t.ToLowerInvariant();
                if (n.Contains("search_memory") || n.Contains("recall_conversation")) c |= SubagentCapability.Memory;
                if (n.Contains("web_search")) c |= SubagentCapability.Web;
                if (n.StartsWith("browser.", StringComparison.Ordinal)) c |= SubagentCapability.Browser;
                if (n.Contains("list_files") || n.Contains("search_files") || n.Contains("read_file")) c |= SubagentCapability.Files;
                if (n.StartsWith("mcp.", StringComparison.Ordinal)) c |= SubagentCapability.Connector;
                if (n.Contains("unity") || n.Contains("companion") || n.Contains("game")) c |= SubagentCapability.Unity;
            }
            return c;
        }
    }

    public SubagentToolPolicy ToolPolicy => new(AllowedTools, AllowWrites: false, AllowScripts: false);

    private static readonly HashSet<string> HighRiskPermissions = new(StringComparer.OrdinalIgnoreCase)
    { "Process", "FileWrite", "ExternalScript", "Browser", "BrowserAction", "ComputerUse", "ConnectorAction", "SecretAccess", "UnityControl" };

    private static bool IsActionTool(string tool)
    {
        var n = tool.ToLowerInvariant();
        return n.Contains("click") || n.Contains("type_text") || n.Contains("write") || n.Contains("press_key") || n.EndsWith(".launch") || n.Contains("delete");
    }
}

public sealed record Subagent
{
    public required SubagentDefinition Definition { get; init; }
    public SubagentStatus Status { get; init; }
    public SubagentError? LastError { get; init; }
    public Guid? CurrentInvocationId { get; init; }

    public SubagentId Id => Definition.Id;
    public string Name => Definition.Name;
    public SubagentRole Role => Definition.Role;
    public bool Enabled => Definition.Enabled;
    public int AllowedToolCount => Definition.AllowedTools.Count;
    public bool RequiresApproval => Definition.RequiresApproval;
}

public sealed record SubagentRequest
{
    public required string UserRequest { get; init; }
    public string? TaskSummary { get; init; }
    public string? Context { get; init; }
}

public sealed record SubagentInvocation
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required SubagentId SubagentId { get; init; }
    public required string SubagentName { get; init; }
    public SubagentRole Role { get; init; }
    public SubagentStatus Status { get; init; }
    public string RequestSummary { get; init; } = "";
    public string? AgentTaskId { get; init; }
    public string? ResultSummary { get; init; }
    public SubagentError? Error { get; init; }
    public DateTimeOffset StartedUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? FinishedUtc { get; init; }
    public IReadOnlyList<SubagentEvent> Events { get; init; } = Array.Empty<SubagentEvent>();
}

public sealed record SubagentResult
{
    public required bool Success { get; init; }
    public required SubagentId SubagentId { get; init; }
    public Guid InvocationId { get; init; }
    public string Text { get; init; } = "";
    public SubagentStatus Status { get; init; }
    public double? Confidence { get; init; }
    public IReadOnlyList<string> Sources { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> NextSteps { get; init; } = Array.Empty<string>();
    public SubagentError? Error { get; init; }

    public IReadOnlyList<string> Findings { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Citations { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> ArtifactRefs { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> ToolCallsSummary { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> OpenQuestions { get; init; } = Array.Empty<string>();
    public bool Advisory { get; init; } = true;

    public static SubagentResult Ok(SubagentId id, Guid invocation, string text) =>
        new() { Success = true, SubagentId = id, InvocationId = invocation, Text = text, Status = SubagentStatus.Available };
    public static SubagentResult Fail(SubagentId id, Guid invocation, string message, string? detail = null) =>
        new() { Success = false, SubagentId = id, InvocationId = invocation, Status = SubagentStatus.Failed, Error = new SubagentError(message, detail) };
}
