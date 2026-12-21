
using System;
using System.Collections.Generic;

namespace LLATIA.Core.Connectors.Gateway;

public enum ConnectorGatewayStatus { Idle, Discovering, Degraded }

public enum ConnectorLifecycleState { Disabled, Discovered, Validated, Stopped, Starting, Ready, Degraded }

public enum ConnectorHealth { Unknown, Healthy, Degraded, Failed, Disabled }

[Flags]
public enum ConnectorCapability { None = 0, Tools = 1, Resources = 2, Prompts = 4, Instructions = 8 }

public enum ConnectorTrustLevel { Internal, Trusted, Untrusted }

public sealed record ConnectorPolicy
{
    public bool Enabled { get; init; }
    public bool Trusted { get; init; }
    public bool ReadOnly { get; init; }
    public bool RequireApprovalForSideEffects { get; init; } = true;
    public bool RequireApprovalForUnknownRisk { get; init; } = true;

    public IReadOnlyList<string> AllowedTaskKinds { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> AllowedTools { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> DeniedTools { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> AllowedResources { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> DeniedResources { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> AllowedPrompts { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> DeniedPrompts { get; init; } = Array.Empty<string>();

    public int MaxCallsPerTask { get; init; } = 25;
    public long MaxOutputBytes { get; init; } = 16 * 1024;
    public int MaxRuntimeMs { get; init; } = 30000;

    public IReadOnlyList<string> PermissionCategories { get; init; } = Array.Empty<string>();

    public static ConnectorPolicy Default { get; } = new();

    public bool ToolAllowed(string toolName, bool readOnly)
    {
        if (ReadOnly && !readOnly) return false;
        foreach (var d in DeniedTools) if (string.Equals(d, toolName, StringComparison.OrdinalIgnoreCase)) return false;
        if (AllowedTools.Count == 0) return true;
        foreach (var a in AllowedTools) if (string.Equals(a, toolName, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}

public sealed record ConnectorResource
{
    public required string Id { get; init; }
    public required string SourceConnectorId { get; init; }
    public string Name { get; init; } = "";
    public string Title { get; init; } = "";
    public string? Description { get; init; }
    public string? MimeType { get; init; }
    public long? SizeEstimate { get; init; }
    public ConnectorTrustLevel Trust { get; init; } = ConnectorTrustLevel.Untrusted;
    public bool RequiresPermission { get; init; } = true;
    public DateTimeOffset LastDiscoveredUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record ConnectorPrompt
{
    public required string Id { get; init; }
    public required string SourceConnectorId { get; init; }
    public string Name { get; init; } = "";
    public string Title { get; init; } = "";
    public string? Description { get; init; }
    public ConnectorTrustLevel Trust { get; init; } = ConnectorTrustLevel.Untrusted;
    public bool RequiresPermission { get; init; } = true;
    public DateTimeOffset LastDiscoveredUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record ConnectorDiagnostics
{
    public required string ConnectorId { get; init; }
    public ConnectorLifecycleState State { get; init; }
    public ConnectorHealth Health { get; init; }
    public int ToolCount { get; init; }
    public int ResourceCount { get; init; }
    public int PromptCount { get; init; }
    public string? LastError { get; init; }
    public long? LatencyMs { get; init; }
    public DateTimeOffset? LastValidatedUtc { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
}

public sealed record ConnectorToolView(string Name, string NamespacedName, string Description, bool ReadOnly, bool Allowed);

public sealed record ConnectorRuntimeSession
{
    public required AgentConnectorId Id { get; init; }
    public required AgentConnectorType Type { get; init; }
    public ConnectorLifecycleState State { get; init; }
    public ConnectorHealth Health { get; init; }
    public string DisplayName { get; init; } = "";
    public string RedactedConfigSummary { get; init; } = "";
    public bool Enabled { get; init; }
    public bool Trusted { get; init; }
    public bool ReadOnly { get; init; }
    public bool HighRisk { get; init; }
    public bool IsExternal { get; init; }

    public string? PluginId { get; init; }
    public bool IsPluginContributed => !string.IsNullOrEmpty(PluginId);

    public ConnectorCapability Capabilities { get; init; } = ConnectorCapability.None;
    public int ToolCount { get; init; }
    public int ResourceCount { get; init; }
    public int PromptCount { get; init; }
    public string? LastError { get; init; }

    public IReadOnlyList<ConnectorToolView> Tools { get; init; } = Array.Empty<ConnectorToolView>();
    public ConnectorPolicy Policy { get; init; } = ConnectorPolicy.Default;
}

public sealed record ConnectorCatalogEntry
{
    public required string Id { get; init; }
    public string Name { get; init; } = "";
    public AgentConnectorType Type { get; init; } = AgentConnectorType.McpStdio;
    public string Description { get; init; } = "";
    public string? Author { get; init; }
    public IReadOnlyList<string> RequiredPermissions { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();
    public string ExampleConfigJson { get; init; } = "";
}
