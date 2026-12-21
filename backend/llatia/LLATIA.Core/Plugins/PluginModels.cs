
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace LLATIA.Core.Plugins;

public readonly record struct AgentPluginId(string Value)
{
    public static AgentPluginId From(string? raw)
    {
        var s = (raw ?? string.Empty).Trim().ToLowerInvariant();
        var chars = s.Select(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '.' ? c : '-').ToArray();
        var slug = new string(chars).Trim('-', '.', '_');
        return new AgentPluginId(slug);
    }
    public bool IsEmpty => string.IsNullOrWhiteSpace(Value);
    public override string ToString() => Value;
}

public readonly record struct AgentPluginVersion(int Major, int Minor, int Patch, string? Suffix)
{
    public static AgentPluginVersion Zero => new(0, 0, 0, null);

    public static AgentPluginVersion Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return Zero;
        var s = raw.Trim().TrimStart('v', 'V');
        string? suffix = null;
        var dash = s.IndexOfAny(new[] { '-', '+' });
        if (dash >= 0) { suffix = s[(dash + 1)..]; s = s[..dash]; }
        var parts = s.Split('.');
        int P(int i) => i < parts.Length && int.TryParse(parts[i], out var n) && n >= 0 ? n : 0;
        return new AgentPluginVersion(P(0), P(1), P(2), string.IsNullOrWhiteSpace(suffix) ? null : suffix);
    }

    public bool AtLeast(AgentPluginVersion other)
    {
        if (Major != other.Major) return Major > other.Major;
        if (Minor != other.Minor) return Minor > other.Minor;
        return Patch >= other.Patch;
    }

    public bool IsZero => Major == 0 && Minor == 0 && Patch == 0 && Suffix is null;
    public int CompareTo(AgentPluginVersion other)
    {
        var major = Major.CompareTo(other.Major);
        if (major != 0) return major;
        var minor = Minor.CompareTo(other.Minor);
        if (minor != 0) return minor;
        return Patch.CompareTo(other.Patch);
    }
    public override string ToString() => Suffix is null ? $"{Major}.{Minor}.{Patch}" : $"{Major}.{Minor}.{Patch}-{Suffix}";
}

public enum AgentPluginStatus
{
    Discovered,
    Installed,
    Enabled,
    Disabled,
    Invalid,
    UpdateAvailable,
    PendingAuthorization,
    Quarantined,
    RollbackAvailable,
    Removed,
}

public enum AgentPluginSignatureStatus
{
    Unsigned,
    RequiredMissing,
    SignatureUnsupported,
    SignatureValid,
    SignatureInvalid,
    CertificateInvalid,
    PublisherMismatch,
    PublisherNotAllowed,
}

public enum AgentPluginKind { Content, Code }

public enum AgentPluginSourceKind { LocalFolder, LocalArchive, Catalog }

public sealed record AgentPluginSource(AgentPluginSourceKind Kind, string Location);

[Flags]
public enum AgentPluginCapability
{
    None = 0,
    Skills = 1 << 0,
    Prompts = 1 << 1,
    Connectors = 1 << 2,
    Mcp = 1 << 3,
    Assets = 1 << 4,
    ProcessCli = 1 << 5,
    Tools = 1 << 6,
    Ui = 1 << 7,
    Network = 1 << 8,
    FileSystem = 1 << 9,
    Secrets = 1 << 10,
    Background = 1 << 11,
    Code = 1 << 12,
}

public sealed record AgentPluginDependency(string PluginId, string? MinVersion = null);

public sealed record AgentPluginPermissionRequirement(
    string Category,
    string Scope = "",
    string Risk = "Medium",
    bool AlwaysRequired = true,
    string Reason = "");

public sealed record AgentPluginSkillRef(string RelativePath, string SkillId, string Name);

public sealed record AgentPluginConnectorRef(string RelativePath, string ConnectorId, string Type);

public sealed record AgentPluginPromptRef(string RelativePath, string Name);

public sealed record AgentPluginPublisher
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public required string CertificateSha256 { get; init; }
    public string? Website { get; init; }
}

public sealed record AgentPluginSignatureDescriptor
{
    public required string Algorithm { get; init; }
    public required string CertificatePath { get; init; }
    public required string SignaturePath { get; init; }
}

public sealed record AgentPluginEntrypoint
{
    public required string AssemblyPath { get; init; }
    public required string TypeName { get; init; }
    public int ProtocolVersion { get; init; } = 1;
}

public sealed record AgentPluginLicenseInfo
{
    public required string Expression { get; init; }
    public required string FilePath { get; init; }
}

public sealed record AgentPluginToolContribution
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string Description { get; init; } = string.Empty;
    public JsonElement InputSchema { get; init; }
    public int TimeoutMilliseconds { get; init; } = 30_000;
    public int MaximumResultCharacters { get; init; } = 64_000;
}

public sealed record AgentPluginUiContribution
{
    public required string Id { get; init; }
    public required string Area { get; init; }
    public required string Kind { get; init; }
    public required string Title { get; init; }
    public string? CommandId { get; init; }
    public string? Route { get; init; }
    public string? Icon { get; init; }
    public int Order { get; init; }
}

public sealed record AgentPluginMcpContribution
{
    public required string Id { get; init; }
    public required string ConnectorId { get; init; }
    public string Transport { get; init; } = "broker";
}

public sealed record AgentPluginNetworkCapability
{
    public required string Id { get; init; }
    public IReadOnlyList<string> Domains { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Methods { get; init; } = ["GET"];
    public long MaximumRequestBytes { get; init; } = 512 * 1024;
    public long MaximumResponseBytes { get; init; } = 512 * 1024;
}

public sealed record AgentPluginFileSystemCapability
{
    public required string Id { get; init; }
    public required string Root { get; init; }
    public bool Read { get; init; } = true;
    public bool Write { get; init; }
}

public sealed record AgentPluginSecretCapability
{
    public required string Id { get; init; }
    public required string Scope { get; init; }
    public bool Optional { get; init; }
}

public sealed record AgentPluginBackgroundCapability
{
    public required string Id { get; init; }
    public int MinimumIntervalSeconds { get; init; } = 900;
    public int MaximumRunSeconds { get; init; } = 60;
}

public sealed record AgentPluginPermissionDiff
{
    public IReadOnlyList<string> Added { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Removed { get; init; } = Array.Empty<string>();
    public bool RequiresReauthorization => Added.Count > 0;
    public bool IsEmpty => Added.Count == 0 && Removed.Count == 0;
}

public sealed record AgentPluginManifest
{
    public int ManifestVersion { get; init; } = 1;
    public AgentPluginKind Kind { get; init; } = AgentPluginKind.Content;
    public required AgentPluginId Id { get; init; }
    public string Name { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string Description { get; init; } = "";
    public AgentPluginVersion Version { get; init; } = AgentPluginVersion.Zero;
    public string Author { get; init; } = "";
    public string? Homepage { get; init; }
    public string? SourceUrl { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();
    public AgentPluginCapability Capabilities { get; init; } = AgentPluginCapability.None;

    public IReadOnlyList<AgentPluginSkillRef> Skills { get; init; } = Array.Empty<AgentPluginSkillRef>();
    public IReadOnlyList<AgentPluginPromptRef> Prompts { get; init; } = Array.Empty<AgentPluginPromptRef>();
    public IReadOnlyList<AgentPluginConnectorRef> Connectors { get; init; } = Array.Empty<AgentPluginConnectorRef>();
    public IReadOnlyList<string> McpServers { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Assets { get; init; } = Array.Empty<string>();
    public IReadOnlyList<AgentPluginToolContribution> Tools { get; init; } = Array.Empty<AgentPluginToolContribution>();
    public IReadOnlyList<AgentPluginUiContribution> UiContributions { get; init; } = Array.Empty<AgentPluginUiContribution>();
    public IReadOnlyList<AgentPluginMcpContribution> McpContributions { get; init; } = Array.Empty<AgentPluginMcpContribution>();
    public IReadOnlyList<AgentPluginNetworkCapability> NetworkCapabilities { get; init; } = Array.Empty<AgentPluginNetworkCapability>();
    public IReadOnlyList<AgentPluginFileSystemCapability> FileSystemCapabilities { get; init; } = Array.Empty<AgentPluginFileSystemCapability>();
    public IReadOnlyList<AgentPluginSecretCapability> SecretCapabilities { get; init; } = Array.Empty<AgentPluginSecretCapability>();
    public IReadOnlyList<AgentPluginBackgroundCapability> BackgroundCapabilities { get; init; } = Array.Empty<AgentPluginBackgroundCapability>();
    public AgentPluginEntrypoint? Entrypoint { get; init; }
    public AgentPluginPublisher? Publisher { get; init; }
    public AgentPluginSignatureDescriptor? PackageSignature { get; init; }
    public AgentPluginLicenseInfo? License { get; init; }
    public string? SbomPath { get; init; }

    public IReadOnlyList<AgentPluginPermissionRequirement> RequiredPermissions { get; init; } = Array.Empty<AgentPluginPermissionRequirement>();
    public string? MinAppVersion { get; init; }
    public IReadOnlyList<AgentPluginDependency> Dependencies { get; init; } = Array.Empty<AgentPluginDependency>();

    public string? Checksum { get; init; }
    public string? SignatureMetadata { get; init; }
    public bool AllowImplicitInvocation { get; init; }
}

public sealed record AgentPluginValidationResult
{
    public bool Valid { get; init; }
    public IReadOnlyList<string> Errors { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
    public AgentPluginSignatureStatus Signature { get; init; } = AgentPluginSignatureStatus.Unsigned;
    public string? PublisherId { get; init; }
    public string? PublisherCertificateSha256 { get; init; }
    public string? PackageDigestSha256 { get; init; }
    public bool HasSbom { get; init; }
    public bool HasLicense { get; init; }
    public int SkillCount { get; init; }
    public int ConnectorCount { get; init; }
    public int PromptCount { get; init; }
    public int AssetCount { get; init; }
    public int FileCount { get; init; }
    public long TotalBytes { get; init; }

    public static AgentPluginValidationResult Fail(params string[] errors) => new() { Valid = false, Errors = errors };
}

public sealed record AgentPluginPermissionPreview
{
    public IReadOnlyList<AgentPluginPermissionRequirement> Requirements { get; init; } = Array.Empty<AgentPluginPermissionRequirement>();
    public bool RequiresApproval { get; init; }
    public bool UnsignedNeedsApproval { get; init; }
    public AgentPluginCapability Capabilities { get; init; } = AgentPluginCapability.None;
    public string Publisher { get; init; } = "Unknown publisher";
    public string SignatureSummary { get; init; } = "Unsigned";
    public bool OrganizationTrusted { get; init; }
    public string OrganizationTrustSummary { get; init; } = "No organization trust policy is enforced.";
    public string SbomSummary { get; init; } = "Not supplied";
    public string LicenseSummary { get; init; } = "Not supplied";
    public AgentPluginPermissionDiff Diff { get; init; } = new();
}

public sealed record AgentPluginAuditEntry(string PluginId, string Action, string Outcome, string? Note = null)
{
    public DateTimeOffset TimeUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record AgentPluginInstallRequest
{
    public required string SourcePath { get; init; }
    public AgentPluginSourceKind Kind { get; init; } = AgentPluginSourceKind.LocalFolder;
    public bool RequireApproval { get; init; } = true;
    public bool EnableAfterInstall { get; init; }
    public string? CorrelationId { get; init; }
}

public sealed record AgentPluginInstallResult
{
    public bool Success { get; init; }
    public AgentPluginId PluginId { get; init; }
    public AgentPluginStatus Status { get; init; }
    public AgentPluginValidationResult? Validation { get; init; }
    public string? Error { get; init; }
    public string? CheckpointId { get; init; }
    public string? ArtifactId { get; init; }
    public AgentPluginPermissionDiff PermissionDiff { get; init; } = new();
    public bool RequiresReauthorization { get; init; }
    public bool RollbackAvailable { get; init; }

    public static AgentPluginInstallResult Fail(string error, AgentPluginValidationResult? validation = null)
        => new() { Success = false, Status = AgentPluginStatus.Invalid, Error = error, Validation = validation };
}

public sealed class AgentPlugin
{
    public required AgentPluginId Id { get; init; }
    public required AgentPluginManifest Manifest { get; init; }
    public AgentPluginSource Source { get; init; } = new(AgentPluginSourceKind.LocalFolder, "");
    public string InstallPath { get; init; } = "";
    public AgentPluginSignatureStatus Signature { get; set; } = AgentPluginSignatureStatus.Unsigned;
    public string? Checksum { get; set; }
    public DateTimeOffset InstalledUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedUtc { get; set; } = DateTimeOffset.UtcNow;

    public AgentPluginStatus Status { get; set; } = AgentPluginStatus.Installed;
    public bool Enabled { get; set; }

    public IReadOnlyList<string> ContributedSkillIds { get; set; } = Array.Empty<string>();
    public IReadOnlyList<string> ContributedConnectorIds { get; set; } = Array.Empty<string>();
    public IReadOnlyList<string> ValidationWarnings { get; set; } = Array.Empty<string>();
    public string? ValidationError { get; set; }
    public string PermissionFingerprint { get; set; } = string.Empty;
    public string ApprovedPermissionFingerprint { get; set; } = string.Empty;
    public string ApprovedPackageDigestSha256 { get; set; } = string.Empty;
    public bool RequiresReauthorization { get; set; }
    public bool RuntimeReady { get; set; }
    public int ConsecutiveRuntimeFailures { get; set; }
    public string? QuarantineReason { get; set; }
    public AgentPluginVersion? RollbackVersion { get; set; }

    public bool IsValid => Status is not AgentPluginStatus.Invalid and not AgentPluginStatus.Quarantined
                           && ValidationError is null;
}
