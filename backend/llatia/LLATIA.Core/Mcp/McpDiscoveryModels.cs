
using System;
using System.Collections.Generic;
using LLATIA.Core.Connectors;

namespace LLATIA.Core.Mcp;

public enum McpDiscoveryStatus { NotConfigured, Disabled, Starting, Ready, Degraded, Failed }

public enum McpServerTrustLevel { Untrusted, Full }

public enum McpToolRisk { Low, Medium, High, Unknown }

public sealed record McpSchemaValidationResult(bool Valid, bool ObjectLike, int SchemaBytes, string? Reason)
{
    public static McpSchemaValidationResult NoSchema { get; } = new(true, false, 0, "No input schema (freeform arguments).");
}

public sealed record McpToolDescriptor
{
    public required string ServerId { get; init; }
    public required string ConnectorId { get; init; }
    public required string OriginalName { get; init; }
    public required string NamespacedName { get; init; }
    public string Description { get; init; } = "";

    public string? InputSchema { get; init; }
    public bool HasSchema => !string.IsNullOrEmpty(InputSchema);
    public string? ContentHint { get; init; }

    public string RequiredPermission { get; init; } = "ConnectorRead";
    public McpToolRisk Risk { get; init; } = McpToolRisk.Unknown;
    public bool ReadOnly { get; init; }
    public bool? ReadOnlyHint { get; init; }

    public bool Enabled { get; init; }
    public bool Exposed { get; init; }

    public McpSchemaValidationResult Validation { get; init; } = McpSchemaValidationResult.NoSchema;
    public DateTimeOffset LastDiscoveredUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record McpResourceDescriptor(string Uri, string Name, string? Description);
public sealed record McpPromptDescriptor(string Name, string? Description);

public sealed record McpServerDescriptor
{
    public required string ConnectorId { get; init; }
    public string DisplayName { get; init; } = "";
    public AgentConnectorType Type { get; init; }
    public McpDiscoveryStatus Status { get; init; }
    public string RedactedConfigSummary { get; init; } = "";
    public bool Trusted { get; init; }
    public McpServerTrustLevel Trust { get; init; } = McpServerTrustLevel.Untrusted;
    public int ToolCount { get; init; }
    public int ResourceCount { get; init; }
    public int PromptCount { get; init; }
}

public sealed record McpDiscoveryResult
{
    public required string ConnectorId { get; init; }
    public McpDiscoveryStatus Status { get; init; }
    public required McpServerDescriptor Server { get; init; }
    public IReadOnlyList<McpToolDescriptor> Tools { get; init; } = Array.Empty<McpToolDescriptor>();
    public IReadOnlyList<McpResourceDescriptor> Resources { get; init; } = Array.Empty<McpResourceDescriptor>();
    public IReadOnlyList<McpPromptDescriptor> Prompts { get; init; } = Array.Empty<McpPromptDescriptor>();
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
    public string? Error { get; init; }
    public long LatencyMs { get; init; }
    public DateTimeOffset DiscoveredUtc { get; init; } = DateTimeOffset.UtcNow;

    public int ExposedToolCount { get { var n = 0; foreach (var t in Tools) if (t.Exposed) n++; return n; } }
    public int InvalidToolCount { get { var n = 0; foreach (var t in Tools) if (!t.Validation.Valid) n++; return n; } }
    public bool Failed => Error is not null;
}

public sealed record McpToolExposurePolicy
{
    public bool Enabled { get; init; }
    public bool AllowlistMode { get; init; }
    public IReadOnlyList<string> EnabledTools { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> DisabledTools { get; init; } = Array.Empty<string>();
    public string PermissionCategory { get; init; } = "ConnectorRead";
    public McpToolRisk? RiskOverride { get; init; }
    public int MaxCallsPerTask { get; init; } = 25;
    public int MaxOutputBytes { get; init; } = 8000;
    public IReadOnlyList<string> AllowedTaskKinds { get; init; } = Array.Empty<string>();
    public string? AllowedRoute { get; init; }
    public bool RequireApprovalForSideEffects { get; init; } = true;
    public bool ReadOnlyMode { get; init; }
    public bool Trusted { get; init; }

    public static McpToolExposurePolicy Default { get; } = new();
}
