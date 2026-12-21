
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Events;

namespace LLATIA.Core.Extensions.SupplyChain;


public enum ExtensionPackageKind
{
    Plugin = 0,
    Skill = 1,
    ConnectorDefinition = 2,
    McpServerDefinition = 3,
    PersonaPackage = 4,
    PersonaBundle = 5,
    PromptPackage = 6,
    LoraAdapter = 7,
    LoraTrainingScript = 8,
    BrowserDriver = 9,
    EvalSuite = 10,
    Unknown = 11
}

public enum ExtensionPackageSource
{
    BuiltIn = 0,
    LocalUserAuthored = 1,
    LocalImported = 2,
    SignedTrustedPublisher = 3,
    SignedUnknownPublisher = 4,
    UnsignedLocal = 5,
    RemoteDownloaded = 6,
    PluginContributed = 7,
    GeneratedByAgent = 8,
    GeneratedByLearning = 9,
    Unknown = 10
}

public static class ExtensionSourcePolicy
{
    public static bool QuarantineOnArrival(ExtensionPackageSource s)
        => s is ExtensionPackageSource.RemoteDownloaded or ExtensionPackageSource.Unknown;

    public static bool RequiresReview(ExtensionPackageSource s)
        => s is not (ExtensionPackageSource.BuiltIn or ExtensionPackageSource.LocalUserAuthored);

    public static bool DraftOnly(ExtensionPackageSource s)
        => s is ExtensionPackageSource.GeneratedByAgent or ExtensionPackageSource.GeneratedByLearning;

    public static bool FailClosed(ExtensionPackageSource s) => s == ExtensionPackageSource.Unknown;
}

public sealed record ExtensionPackageIdentity(string PackageId, ExtensionPackageKind Kind, string PublisherId)
{
    public override string ToString() => $"{PackageId} ({Kind}, publisher: {(string.IsNullOrEmpty(PublisherId) ? "none" : PublisherId)})";
}

public sealed record ExtensionPackageVersion(int Major, int Minor, int Patch) : IComparable<ExtensionPackageVersion>
{
    public static ExtensionPackageVersion Zero { get; } = new(0, 0, 0);

    public int CompareTo(ExtensionPackageVersion? other)
    {
        if (other is null) return 1;
        var c = Major.CompareTo(other.Major);
        if (c != 0) return c;
        c = Minor.CompareTo(other.Minor);
        return c != 0 ? c : Patch.CompareTo(other.Patch);
    }

    public override string ToString() => $"{Major}.{Minor}.{Patch}";

    public static bool TryParse(string? text, out ExtensionPackageVersion version)
    {
        version = Zero;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var parts = text.Trim().Split('.');
        if (parts.Length is < 1 or > 4) return false;
        var nums = new int[3];
        for (var i = 0; i < 3; i++)
        {
            if (i < parts.Length)
            {
                if (!int.TryParse(parts[i], out nums[i]) || nums[i] < 0) return false;
            }
        }
        version = new ExtensionPackageVersion(nums[0], nums[1], nums[2]);
        return true;
    }
}

public sealed record ExtensionPackageDependency(string PackageId, string MinVersion = "")
{
    public bool Optional { get; init; }
}

public sealed record ExtensionPackageCapability(string Kind, string Id)
{
}

public sealed record ExtensionPackagePermissionRequest(string Category, string Scope, string Reason = "");

public sealed record ExtensionPackageFile(string Path, string Sha256, long SizeBytes);

public sealed record ExtensionPackageIntegrity(
    string ContentHash,
    int FileCount,
    long TotalBytes,
    bool AllHashesVerified);


public sealed record ExtensionPackageManifest
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public required string PackageId { get; init; }
    public ExtensionPackageKind Kind { get; init; } = ExtensionPackageKind.Unknown;
    public string Version { get; init; } = "0.0.0";
    public string PublisherId { get; init; } = "";
    public ExtensionPackageSource Source { get; init; } = ExtensionPackageSource.Unknown;
    public string ContentHash { get; init; } = "";

    public IReadOnlyList<ExtensionPackageFile> Files { get; init; } = Array.Empty<ExtensionPackageFile>();
    public IReadOnlyList<ExtensionPackageCapability> Capabilities { get; init; } = Array.Empty<ExtensionPackageCapability>();
    public IReadOnlyList<ExtensionPackagePermissionRequest> RequestedPermissions { get; init; } = Array.Empty<ExtensionPackagePermissionRequest>();
    public IReadOnlyList<ExtensionPackageDependency> Dependencies { get; init; } = Array.Empty<ExtensionPackageDependency>();

    public IReadOnlyList<string> EntryPoints { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Executables { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> ConnectorCommands { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> NetworkDomains { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> FileRoots { get; init; } = Array.Empty<string>();

    public string MinAppVersion { get; init; } = "";
    public string MaxAppVersion { get; init; } = "";
    public string UpdateSource { get; init; } = "";
    public string License { get; init; } = "";
    public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;
}


public enum ExtensionSignatureStatus
{
    ValidTrustedPublisher = 0,
    ValidUnknownPublisher = 1,
    Unsigned = 2,
    Invalid = 3,
    Expired = 4,
    Revoked = 5,
    Unsupported = 6
}

public sealed record ExtensionSignatureEnvelope
{
    public int SchemaVersion { get; init; } = 1;
    public string PublisherId { get; init; } = "";
    public string Algorithm { get; init; } = "";
    public string KeyId { get; init; } = "";
    public string ManifestSha256 { get; init; } = "";
    public string Signature { get; init; } = "";
    public DateTimeOffset? ExpiresUtc { get; init; }
}

public sealed record ExtensionSignatureInfo(
    ExtensionSignatureStatus Status, string PublisherId, string Algorithm, string Note);

public interface IExtensionSignatureVerifier
{
    ExtensionSignatureInfo Verify(ExtensionSignatureEnvelope? envelope, string manifestSha256, bool publisherTrusted);
}

public sealed class NullExtensionSignatureVerifier : IExtensionSignatureVerifier
{
    public ExtensionSignatureInfo Verify(ExtensionSignatureEnvelope? envelope, string manifestSha256, bool publisherTrusted)
        => envelope is null
            ? new ExtensionSignatureInfo(ExtensionSignatureStatus.Unsigned, "", "", "no signature envelope present")
            : new ExtensionSignatureInfo(ExtensionSignatureStatus.Unsupported, envelope.PublisherId, envelope.Algorithm,
                "signature tooling not shipped yet — envelope recorded, validity NOT asserted");
}

public sealed record ExtensionPublisherTrustRecord(string PublisherId, string Note, DateTimeOffset TrustedUtc)
{
    public bool Revoked { get; init; }
    public DateTimeOffset? RevokedUtc { get; init; }
}


public enum ExtensionFindingSeverity { Info = 0, Warning = 1, Error = 2 }

public sealed record ExtensionValidationFinding(string RuleId, ExtensionFindingSeverity Severity, string Subject, string Detail);

public sealed record ExtensionValidationResult(
    ExtensionPackageIdentity Identity,
    ExtensionPackageVersion Version,
    ExtensionPackageSource Source,
    bool Valid,
    IReadOnlyList<ExtensionValidationFinding> Findings,
    ExtensionPackageIntegrity Integrity,
    ExtensionSignatureInfo Signature)
{
    public ExtensionPackageManifest? Manifest { get; init; }
    public bool HasErrors
    {
        get { foreach (var f in Findings) if (f.Severity == ExtensionFindingSeverity.Error) return true; return false; }
    }
}

public enum ExtensionTrustDecisionKind { Allow = 0, RequireReview = 1, Quarantine = 2, Reject = 3 }

public sealed record ExtensionTrustDecision(ExtensionTrustDecisionKind Kind, string Reason);

public enum ExtensionPackageState
{
    Discovered = 0, Validated = 1, AwaitingReview = 2, Staged = 3, Active = 4,
    Disabled = 5, Quarantined = 6, Revoked = 7, RolledBack = 8, Draft = 9
}

public sealed record ExtensionPackage
{
    public required ExtensionPackageIdentity Identity { get; init; }
    public ExtensionPackageVersion Version { get; init; } = ExtensionPackageVersion.Zero;
    public ExtensionPackageSource Source { get; init; } = ExtensionPackageSource.Unknown;
    public ExtensionPackageState State { get; init; } = ExtensionPackageState.Discovered;
    public string ContentHash { get; init; } = "";
    public ExtensionSignatureStatus SignatureStatus { get; init; } = ExtensionSignatureStatus.Unsigned;
    public string InstallRoot { get; init; } = "";
    public string PreviousVersion { get; init; } = "";
    public string CheckpointId { get; init; } = "";
    public DateTimeOffset RegisteredUtc { get; init; } = DateTimeOffset.UtcNow;
    public ExtensionPackageManifest? Manifest { get; init; }
}

public sealed record ExtensionInstallPlan
{
    public required ExtensionPackageIdentity Identity { get; init; }
    public ExtensionPackageVersion NewVersion { get; init; } = ExtensionPackageVersion.Zero;
    public ExtensionValidationResult? Validation { get; init; }
    public IReadOnlyList<string> AddedPermissions { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> AddedCapabilities { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> AddedExecutables { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> AddedNetworkDomains { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> AddedConnectorCommands { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> AddedDependencies { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> TransitivePermissions { get; init; } = Array.Empty<string>();
    public bool RequiresApproval { get; init; } = true;
    public string ApprovalReason { get; init; } = "";
}

public sealed record ExtensionUpdatePlan
{
    public required ExtensionInstallPlan Plan { get; init; }
    public ExtensionPackageVersion FromVersion { get; init; } = ExtensionPackageVersion.Zero;
    public bool PublisherChanged { get; init; }
    public bool SignatureChanged { get; init; }
    public bool SourceChanged { get; init; }
    public IReadOnlyList<string> ChangedFiles { get; init; } = Array.Empty<string>();
    public bool RequiresRenewedApproval { get; init; }
}


public enum ExtensionRuntimeSignalKind
{
    ToolExposed = 0, ResourceExposed = 1, PromptExposed = 2,
    PermissionCategoryRequested = 3, DomainContacted = 4, ManagedPathAccessed = 5,
    ChildProcessStarted = 6, BudgetUsage = 7, PolicyDenied = 8,
    UnexpectedCapabilityRequested = 9, FailureOrTimeout = 10
}

public sealed record ExtensionRuntimeSignal(string PackageId, ExtensionRuntimeSignalKind Kind, string Subject, DateTimeOffset TimestampUtc);

public sealed record ExtensionRuntimeAttestation(
    string PackageId,
    int SignalCount,
    int UnexpectedCount,
    int DeniedCount,
    bool WithinDeclaredBehavior,
    IReadOnlyList<ExtensionRuntimeSignal> RecentSignals);


public enum ExtensionRevocationTargetKind { PackageVersion = 0, ContentHash = 1, Publisher = 2, Dependency = 3, ExecutableHash = 4 }

public sealed record ExtensionRevocationRecord(
    ExtensionRevocationTargetKind TargetKind, string Target, string Reason, DateTimeOffset RevokedUtc);


public interface IExtensionSupplyChainService
{
    Task<ExtensionValidationResult> ValidateAsync(string packageDirectory, ExtensionPackageKind kind,
        ExtensionPackageSource source, CancellationToken ct = default);

    ExtensionTrustDecision DecideTrust(ExtensionValidationResult validation);

    Task<ExtensionUpdatePlan> PlanInstallAsync(string packageDirectory, ExtensionPackageKind kind,
        ExtensionPackageSource source, CancellationToken ct = default);

    Task<ExtensionPackage?> InstallAsync(string packageDirectory, ExtensionPackageKind kind,
        ExtensionPackageSource source, Func<ExtensionUpdatePlan, bool>? approve = null, CancellationToken ct = default);

    Task<bool> RollbackAsync(string packageId, CancellationToken ct = default);

    Task<bool> UninstallAsync(string packageId, CancellationToken ct = default);

    bool Disable(string packageId, string reason);
    bool QuarantinePackage(string packageId, string reason);

    void Revoke(ExtensionRevocationRecord record);
    bool IsRevoked(ExtensionPackageIdentity identity, string contentHash);

    void TrustPublisher(string publisherId, string note);
    void RevokePublisherTrust(string publisherId, string note);
    bool IsPublisherTrusted(string publisherId);
    IReadOnlyList<ExtensionPublisherTrustRecord> Publishers();

    bool RecordRuntimeSignal(string packageId, ExtensionRuntimeSignalKind kind, string subject);
    ExtensionRuntimeAttestation Attest(string packageId);

    Task<string?> ExportAsync(string packageId, string targetDirectory, CancellationToken ct = default);

    IReadOnlyList<ExtensionPackage> Packages();
    ExtensionPackage? Get(string packageId);
    event Action? Changed;
}

public interface IExtensionPreInstallValidator
{
    Task<ExtensionValidationResult> ValidateDirectoryAsync(string packageDirectory, ExtensionPackageKind kind,
        ExtensionPackageSource source, CancellationToken ct = default);
}


public sealed record ExtensionPackageDiscovered(string PackageId, ExtensionPackageKind Kind, ExtensionPackageSource PackageSource) : DomainEvent
{
    public override string EventName => "extension.package.discovered";
    public override string Summary => $"Extension '{PackageId}' discovered ({Kind}, {PackageSource})";
}

public sealed record ExtensionValidationStarted(string PackageId, ExtensionPackageKind Kind) : DomainEvent
{
    public override string EventName => "extension.validation.started";
    public override string Summary => $"Extension '{PackageId}' validation started ({Kind})";
}

public sealed record ExtensionValidationCompleted(string PackageId, bool Valid, int Findings) : DomainEvent
{
    public override string EventName => "extension.validation.completed";
    public override string Summary => $"Extension '{PackageId}' validation completed (valid: {Valid}; {Findings} finding(s))";
}

public sealed record ExtensionValidationFailed(string PackageId, string RuleId) : DomainEvent
{
    public override string EventName => "extension.validation.failed";
    public override string Summary => $"Extension '{PackageId}' validation failed ({RuleId})";
}

public sealed record ExtensionSignatureVerified(string PackageId, ExtensionSignatureStatus Status) : DomainEvent
{
    public override string EventName => "extension.signature.verified";
    public override string Summary => $"Extension '{PackageId}' signature: {Status}";
}

public sealed record ExtensionPublisherTrustChanged(string PublisherId, bool Trusted) : DomainEvent
{
    public override string EventName => "extension.publisher.trust_changed";
    public override string Summary => $"Publisher '{PublisherId}' trust changed (trusted: {Trusted})";
}

public sealed record ExtensionInstallPlanned(string PackageId, bool RequiresApproval, bool RenewedApproval) : DomainEvent
{
    public override string EventName => "extension.install.planned";
    public override string Summary => $"Extension '{PackageId}' install planned (approval: {RequiresApproval}; renewed: {RenewedApproval})";
}

public sealed record ExtensionInstalled(string PackageId, string Version) : DomainEvent
{
    public override string EventName => "extension.installed";
    public override string Summary => $"Extension '{PackageId}' v{Version} installed";
}

public sealed record ExtensionUpdated(string PackageId, string FromVersion, string ToVersion) : DomainEvent
{
    public override string EventName => "extension.updated";
    public override string Summary => $"Extension '{PackageId}' updated {FromVersion} → {ToVersion}";
}

public sealed record ExtensionRolledBack(string PackageId, string ToVersion) : DomainEvent
{
    public override string EventName => "extension.rolled_back";
    public override string Summary => $"Extension '{PackageId}' rolled back to v{ToVersion}";
}

public sealed record ExtensionDisabled(string PackageId, string ReasonCode) : DomainEvent
{
    public override string EventName => "extension.disabled";
    public override string Summary => $"Extension '{PackageId}' disabled ({ReasonCode})";
}

public sealed record ExtensionQuarantined(string PackageId, string ReasonCode) : DomainEvent
{
    public override string EventName => "extension.quarantined";
    public override string Summary => $"Extension '{PackageId}' quarantined ({ReasonCode})";
}

public sealed record ExtensionRevoked(string Target, ExtensionRevocationTargetKind TargetKind) : DomainEvent
{
    public override string EventName => "extension.revoked";
    public override string Summary => $"Extension revocation recorded ({TargetKind}: {Target})";
}

public sealed record ExtensionCapabilityViolationDetected(string PackageId, ExtensionRuntimeSignalKind Kind, string Subject) : DomainEvent
{
    public override string EventName => "extension.capability.violation";
    public override string Summary => $"Extension '{PackageId}' exceeded its declaration ({Kind}: {Subject}) — denied";
}

public sealed record ExtensionDependencyConflictDetected(string PackageId, string DependencyId, string ConflictKind) : DomainEvent
{
    public override string EventName => "extension.dependency.conflict";
    public override string Summary => $"Extension '{PackageId}' dependency conflict ({ConflictKind}: {DependencyId})";
}
