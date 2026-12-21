
using System;
using System.Collections.Generic;
using System.Linq;

namespace LLATIA.Core.Connectors;

public enum AgentConnectorType { Internal, McpStdio, McpHttp, Http, LocalCli, Browser, Unknown }

public enum AgentConnectorStatus { Disabled, NotConfigured, Starting, Ready, Failed, Stopped }

public enum AgentConnectorApprovalMode { Prompt, Auto, Deny }

[Flags]
public enum AgentConnectorCapability { None = 0, Tools = 1, Resources = 2, Prompts = 4, Instructions = 8 }

public readonly record struct AgentConnectorId(string Value)
{
    public static AgentConnectorId From(string? raw)
    {
        var s = (raw ?? string.Empty).Trim().ToLowerInvariant();
        var chars = s.Select(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '.' ? c : '-').ToArray();
        return new AgentConnectorId(new string(chars).Trim('-'));
    }
    public bool IsEmpty => string.IsNullOrEmpty(Value);
    public override string ToString() => Value;
}

public sealed record AgentConnectorTool(string Name, string NamespacedName, string Description, bool ReadOnly, string? InputSchema = null);

public sealed record AgentConnectorResource(string Uri, string Name, string? Description = null);

public sealed record AgentConnectorPrompt(string Name, string? Description = null);

public sealed record AgentConnectorAuth(string Kind, bool Configured)
{
    public static AgentConnectorAuth None { get; } = new("none", true);
}

public sealed record AgentConnectorError(string Message, string? Detail = null)
{
    public DateTimeOffset TimeUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record AgentConnectorAuditEntry
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public DateTimeOffset TimeUtc { get; init; } = DateTimeOffset.UtcNow;
    public string ConnectorId { get; init; } = "";
    public string Event { get; init; } = "";
    public string? Detail { get; init; }
    public bool Success { get; init; } = true;
}

public sealed record AgentConnectorConfig
{
    public required string Id { get; init; }
    public AgentConnectorType Type { get; init; } = AgentConnectorType.Unknown;
    public bool Enabled { get; init; }
    public bool Trusted { get; init; }
    public string? Command { get; init; }
    public IReadOnlyList<string> Args { get; init; } = Array.Empty<string>();
    public IReadOnlyDictionary<string, string> Env { get; init; } = new Dictionary<string, string>();
    public IReadOnlyList<string> EnabledTools { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> DisabledTools { get; init; } = Array.Empty<string>();
    public AgentConnectorApprovalMode DefaultApprovalMode { get; init; } = AgentConnectorApprovalMode.Prompt;
    public int StartupTimeoutMs { get; init; } = 15000;
    public int ToolTimeoutMs { get; init; } = 30000;
    public string? Instructions { get; init; }
    public string? Url { get; init; }

    public bool ToolAllowed(string toolName)
    {
        if (DisabledTools.Any(t => string.Equals(t, toolName, StringComparison.OrdinalIgnoreCase))) return false;
        if (EnabledTools.Count == 0) return true;
        return EnabledTools.Any(t => string.Equals(t, toolName, StringComparison.OrdinalIgnoreCase));
    }

    public IReadOnlyList<string> RedactedEnvKeys => Env.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();
}

public sealed record AgentConnector
{
    public required AgentConnectorId Id { get; init; }
    public required AgentConnectorType Type { get; init; }
    public required AgentConnectorStatus Status { get; init; }
    public AgentConnectorConfig? Config { get; init; }

    public string DisplayName { get; init; } = "";
    public string Instructions { get; init; } = "";
    public AgentConnectorAuth Auth { get; init; } = AgentConnectorAuth.None;
    public AgentConnectorError? Error { get; init; }

    public IReadOnlyList<AgentConnectorTool> Tools { get; init; } = Array.Empty<AgentConnectorTool>();
    public IReadOnlyList<AgentConnectorResource> Resources { get; init; } = Array.Empty<AgentConnectorResource>();
    public IReadOnlyList<AgentConnectorPrompt> Prompts { get; init; } = Array.Empty<AgentConnectorPrompt>();

    public bool Enabled { get; init; }

    public bool IsExternal => Type is not (AgentConnectorType.Internal or AgentConnectorType.Unknown);
    public bool IsReady => Status == AgentConnectorStatus.Ready;
    public int ToolCount => Tools.Count;
    public int ResourceCount => Resources.Count;
    public int PromptCount => Prompts.Count;
    public AgentConnectorApprovalMode ApprovalMode => Config?.DefaultApprovalMode ?? AgentConnectorApprovalMode.Prompt;

    public AgentConnectorCapability Capabilities
    {
        get
        {
            var c = AgentConnectorCapability.None;
            if (Tools.Count > 0) c |= AgentConnectorCapability.Tools;
            if (Resources.Count > 0) c |= AgentConnectorCapability.Resources;
            if (Prompts.Count > 0) c |= AgentConnectorCapability.Prompts;
            if (!string.IsNullOrWhiteSpace(Instructions)) c |= AgentConnectorCapability.Instructions;
            return c;
        }
    }

    public bool HighRisk => IsExternal && Type is AgentConnectorType.McpStdio or AgentConnectorType.LocalCli or AgentConnectorType.Browser;

    public string RedactedConfigSummary
    {
        get
        {
            if (Config is null) return Type.ToString();
            var parts = new List<string> { Type.ToString() };
            if (!string.IsNullOrWhiteSpace(Config.Command))
                parts.Add($"cmd: {Config.Command} ({Config.Args.Count} arg{(Config.Args.Count == 1 ? "" : "s")})");
            if (!string.IsNullOrWhiteSpace(Config.Url)) parts.Add("url: (configured)");
            if (Config.Env.Count > 0) parts.Add($"env: {Config.Env.Count} var{(Config.Env.Count == 1 ? "" : "s")} (hidden)");
            return string.Join(" · ", parts);
        }
    }
}
