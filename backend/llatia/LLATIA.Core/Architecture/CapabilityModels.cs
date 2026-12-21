
using System;
using System.Collections.Generic;
using LLATIA.Core.Events;

namespace LLATIA.Core.Architecture;


public enum ImplementationStatus
{
    Planned = 0,
    PromptIssued = 1,
    ImplementedPartial = 2,
    ImplementedPendingOptimization = 3,
    ImplementedPendingHardening = 4,
    ImplementedPendingCoverageExpansion = 5,
    ImplementedPendingRiskMitigation = 6,
    Complete = 7,
    Deprecated = 8,
    Blocked = 9,
    NotApplicable = 10
}

public static class ImplementationStatusPolicy
{
    public static bool ClaimsImplemented(ImplementationStatus s) => s is ImplementationStatus.ImplementedPartial
        or ImplementationStatus.ImplementedPendingOptimization or ImplementationStatus.ImplementedPendingHardening
        or ImplementationStatus.ImplementedPendingCoverageExpansion or ImplementationStatus.ImplementedPendingRiskMitigation
        or ImplementationStatus.Complete;

    public static bool ExemptFromWiring(ImplementationStatus s) => s is ImplementationStatus.Planned
        or ImplementationStatus.PromptIssued or ImplementationStatus.Blocked or ImplementationStatus.NotApplicable
        or ImplementationStatus.Deprecated;
}

public enum CapabilityLedgerState
{
    Unknown = 0,
    ImplementedElsewhereShared = 1,
    CompletedForScope = 2,
    PromptIssuedUnconfirmed = 3,
    ImplementedOptimizationPending = 4,
    ImplementedRiskMitigationPending = 5,
    VerificationFailed = 6
}


public enum CapabilitySurfaceKind
{
    Service = 0,
    HostedService = 1,
    StartupInitializer = 2,
    UiViewModel = 3,
    UiView = 4,
    Navigation = 5,
    ApiRoute = 6,
    IpcOpcode = 7,
    Event = 8,
    ConfigKey = 9,
    ConfigValidator = 10,
    HealthProbe = 11,
    LifecycleParticipant = 12,
    EnforcementAction = 13,
    PromptTemplate = 14,
    BackgroundJob = 15,
    ArtifactIntegration = 16,
    TestSuite = 17,
    EvalSuite = 18
}

public sealed record CapabilitySurface(CapabilitySurfaceKind Kind, string Id)
{
    public bool Required { get; init; } = true;
}

public sealed record CapabilityDependency(string CapabilityId, bool Required = true);

public enum CapabilityEvidenceKind
{
    TypeExists = 0,
    FileExists = 1,
    ServiceResolves = 2,
    HostedRegistered = 3,
    StartupRegistered = 4,
    RuntimeEntryPoint = 5,
    UiSurfaceExists = 6,
    ApiSurfaceExists = 7,
    IpcSurfaceExists = 8,
    EnforcementExists = 9,
    HealthProbeExists = 10,
    LifecycleExists = 11,
    EventDefined = 12,
    ConfigValidatorExists = 13,
    PromptResourceValid = 14,
    ConfigResourceValid = 15,
    ArtifactIntegrationExists = 16,
    TestSuiteExists = 17,
    DeterministicTestPasses = 18,
    EvalSuiteExists = 19
}

public sealed record CapabilityStatusEvidence(CapabilityEvidenceKind Kind, string Subject, bool Satisfied, string Note);

public enum CapabilityVerificationConfidence
{
    Unverified = 0,
    Structural = 1,
    Wired = 2,
    Tested = 3
}

public enum CapabilityVerificationOutcome
{
    NotVerified = 0,
    Verified = 1,
    VerifiedWithGaps = 2,
    StatusMismatch = 3,
    WiringMissing = 4,
    Failed = 5
}

public sealed record CapabilityVerificationResult(
    string CapabilityId,
    CapabilityVerificationOutcome Outcome,
    CapabilityVerificationConfidence Confidence,
    IReadOnlyList<CapabilityStatusEvidence> Evidence,
    IReadOnlyList<string> Problems)
{
    public DateTimeOffset VerifiedUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record CapabilityCheck(CapabilityEvidenceKind Kind, string Subject, Func<IServiceProvider?, bool> Probe)
{
    public bool Required { get; init; } = true;
}

public sealed record CapabilityDescriptor
{
    public required string Id { get; init; }
    public string DisplayName { get; init; } = "";
    public string Module { get; init; } = "";
    public ImplementationStatus Status { get; init; } = ImplementationStatus.ImplementedPartial;

    public IReadOnlyList<Type> ServiceTypes { get; init; } = Array.Empty<Type>();
    public IReadOnlyList<Type> HostedServiceTypes { get; init; } = Array.Empty<Type>();
    public IReadOnlyList<Type> EventTypes { get; init; } = Array.Empty<Type>();
    public IReadOnlyList<CapabilitySurface> Surfaces { get; init; } = Array.Empty<CapabilitySurface>();
    public IReadOnlyList<CapabilityDependency> Dependencies { get; init; } = Array.Empty<CapabilityDependency>();
    public IReadOnlyList<CapabilityCheck> Checks { get; init; } = Array.Empty<CapabilityCheck>();
}

public interface ICapabilityDescriptorProvider
{
    IReadOnlyList<CapabilityDescriptor> Describe();
}


public sealed record CapabilityRecord
{
    public required string Id { get; init; }
    public string Name { get; init; } = "";
    public string Document { get; init; } = "";
    public string Module { get; init; } = "";
    public ImplementationStatus Status { get; init; } = ImplementationStatus.Planned;
    public CapabilityLedgerState LedgerState { get; init; } = CapabilityLedgerState.Unknown;

    public IReadOnlyList<string> Types { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Interfaces { get; init; } = Array.Empty<string>();
    public string DiModule { get; init; } = "";
    public string StartupHook { get; init; } = "";
    public IReadOnlyList<string> EntryPoints { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> UiSurfaces { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> ApiSurfaces { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> IpcSurfaces { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> EnforcementIds { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> HealthProbes { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Events { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Tests { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> EvalSuites { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> ConfigKeys { get; init; } = Array.Empty<string>();
    public string ArtifactIntegration { get; init; } = "";

    public IReadOnlyList<string> Limitations { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> OptimizationPending { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> RiskMitigationPending { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> Dependencies { get; init; } = Array.Empty<string>();

    public bool LongRunning { get; init; }
    public bool LifecycleDeclared { get; init; }
    public bool PersistsSensitiveData { get; init; }
    public bool RedactionDeclared { get; init; }
    public bool ExternallyReachable { get; init; }
    public bool SecurityPolicyDeclared { get; init; }

    public DateTimeOffset? LastVerifiedUtc { get; init; }
    public string VerificationResult { get; init; } = "";

    public IEnumerable<CapabilityDependency> ParseDependencies()
    {
        foreach (var raw in Dependencies)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var optional = raw.EndsWith('?');
            yield return new CapabilityDependency(optional ? raw[..^1] : raw, Required: !optional);
        }
    }
}

public sealed record ManifestDocumentStatus
{
    public required string Document { get; init; }
    public string Title { get; init; } = "";
    public string FeatureExpansionStatus { get; init; } = "";
    public string OptimizationStatus { get; init; } = "";
    public string ExistingIssuesStatus { get; init; } = "";
    public string DocFile { get; init; } = "";
    public string DocFileZh { get; init; } = "";
}

public sealed record ArchitectureAllowlistEntry(string RuleId, string Subject, string Reason);

public sealed record CapabilityManifest
{
    public int SchemaVersion { get; init; } = 1;
    public string GeneratedNote { get; init; } = "";
    public IReadOnlyList<ManifestDocumentStatus> Documents { get; init; } = Array.Empty<ManifestDocumentStatus>();
    public IReadOnlyList<CapabilityRecord> Capabilities { get; init; } = Array.Empty<CapabilityRecord>();
    public IReadOnlyList<ArchitectureAllowlistEntry> Allowlist { get; init; } = Array.Empty<ArchitectureAllowlistEntry>();
    public IReadOnlyList<string> StaleClaimPatterns { get; init; } = Array.Empty<string>();
}


public enum ArchitectureViolationSeverity { Info = 0, Warning = 1, Critical = 2 }

public sealed record ArchitectureViolation(
    string RuleId, ArchitectureViolationSeverity Severity, string Subject, string Detail)
{
    public bool Allowlisted { get; init; }
}

public sealed record DocumentationDrift(string Document, string Kind, string Subject, string Detail);

public enum DependencyIssueKind
{
    MissingRequired = 0,
    Unavailable = 1,
    Circular = 2,
    BlockedDependency = 3,
    OptionalTreatedAsRequired = 4
}

public sealed record CapabilityDependencyIssue(string CapabilityId, string DependencyId, DependencyIssueKind Kind, string Detail);

public sealed record ArchitectureReport
{
    public DateTimeOffset StartedUtc { get; init; } = DateTimeOffset.UtcNow;
    public double ElapsedMs { get; init; }
    public int ManifestCapabilityCount { get; init; }
    public int DescriptorCapabilityCount { get; init; }
    public IReadOnlyList<CapabilityVerificationResult> Results { get; init; } = Array.Empty<CapabilityVerificationResult>();
    public IReadOnlyList<ArchitectureViolation> Violations { get; init; } = Array.Empty<ArchitectureViolation>();
    public IReadOnlyList<DocumentationDrift> Drift { get; init; } = Array.Empty<DocumentationDrift>();
    public IReadOnlyList<CapabilityDependencyIssue> DependencyIssues { get; init; } = Array.Empty<CapabilityDependencyIssue>();
    public IReadOnlyList<string> MissingWiring { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> CapabilitiesWithoutDescriptors { get; init; } = Array.Empty<string>();
    public IReadOnlyDictionary<ImplementationStatus, int> StatusCounts { get; init; }
        = new Dictionary<ImplementationStatus, int>();
    public bool VerifierFaulted { get; init; }
    public string VerifierNote { get; init; } = "";

    public int CriticalCount
    {
        get { var n = 0; foreach (var v in Violations) if (v is { Severity: ArchitectureViolationSeverity.Critical, Allowlisted: false }) n++; return n; }
    }

    public bool HasCriticalWiringGap => MissingWiring.Count > 0;
    public bool HasDriftOnly => !HasCriticalWiringGap && CriticalCount == 0 && Drift.Count > 0;
}


public sealed record ArchitectureVerificationStarted(int Capabilities, int Descriptors) : DomainEvent
{
    public override string EventName => "architecture.verification.started";
    public override string Summary => $"Architecture verification started ({Capabilities} manifest capabilities, {Descriptors} descriptors)";
}

public sealed record ArchitectureVerificationCompleted(int Verified, int WiringMissing, int Violations, int Drift, double ElapsedMs) : DomainEvent
{
    public override string EventName => "architecture.verification.completed";
    public override string Summary => $"Architecture verification completed: {Verified} verified, {WiringMissing} wiring-missing, {Violations} violations, {Drift} drift in {ElapsedMs:0} ms";
}

public sealed record ArchitectureViolationDetected(string RuleId, ArchitectureViolationSeverity ViolationSeverity, string Subject) : DomainEvent
{
    public override string EventName => "architecture.violation.detected";
    public override string Summary => $"Architecture violation [{ViolationSeverity}] {RuleId}: {Subject}";
}

public sealed record CapabilityStatusVerified(string CapabilityId, ImplementationStatus Status, CapabilityVerificationConfidence Confidence) : DomainEvent
{
    public override string EventName => "architecture.capability.verified";
    public override string Summary => $"Capability '{CapabilityId}' verified as {Status} ({Confidence})";
}

public sealed record CapabilityStatusMismatch(string CapabilityId, ImplementationStatus ManifestStatus, ImplementationStatus CodeStatus) : DomainEvent
{
    public override string EventName => "architecture.capability.status_mismatch";
    public override string Summary => $"Capability '{CapabilityId}' status mismatch: manifest {ManifestStatus} vs code {CodeStatus}";
}

public sealed record CapabilityWiringMissing(string CapabilityId, string Surface) : DomainEvent
{
    public override string EventName => "architecture.capability.wiring_missing";
    public override string Summary => $"Capability '{CapabilityId}' missing runtime wiring: {Surface}";
}

public sealed record CapabilityDependencyMissing(string CapabilityId, string DependencyId, bool Required) : DomainEvent
{
    public override string EventName => "architecture.capability.dependency_missing";
    public override string Summary => $"Capability '{CapabilityId}' dependency '{DependencyId}' missing (required: {Required})";
}

public sealed record DocumentationDriftDetected(string Document, string Kind) : DomainEvent
{
    public override string EventName => "architecture.documentation.drift";
    public override string Summary => $"Documentation drift in {Document}: {Kind}";
}

public sealed record ArchitectureReportExported(string ReportKind) : DomainEvent
{
    public override string EventName => "architecture.report.exported";
    public override string Summary => $"Architecture report exported ({ReportKind})";
}
