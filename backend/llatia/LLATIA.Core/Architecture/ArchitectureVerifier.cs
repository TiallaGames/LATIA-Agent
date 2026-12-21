
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Artifacts;
using LLATIA.Core.Events;
using LLATIA.Core.Memory.Prompts;
using LLATIA.Core.Permissions;

namespace LLATIA.Core.Architecture;

public sealed record ArchitectureVerificationOptions
{
    public bool IncludeDocumentationDrift { get; init; } = true;
    public string? DocsBaseDirectory { get; init; }
    public IReadOnlySet<string> TestedCapabilityIds { get; init; } = new HashSet<string>(StringComparer.Ordinal);
    public IReadOnlySet<string>? EnforcementIds { get; init; }
    public int MaxDocBytes { get; init; } = 64 * 1024;
}

public interface IArchitectureVerifier
{
    ArchitectureReport? LatestReport { get; }
    event Action? Changed;

    Task<ArchitectureReport> VerifyAsync(ArchitectureVerificationOptions? options = null, CancellationToken cancellationToken = default);

    string? ExportReportArtifact();
}

public sealed class ArchitectureVerifier : IArchitectureVerifier
{
    private readonly object _gate = new();
    private readonly Func<ManifestLoadResult> _manifestSource;
    private readonly Func<IReadOnlyList<ICapabilityDescriptorProvider>> _providers;
    private readonly IServiceProvider? _services;
    private readonly IArtifactStore? _artifacts;
    private readonly IDomainEventBus? _bus;
    private ArchitectureReport? _latest;

    public event Action? Changed;

    public ArchitectureVerifier(
        Func<ManifestLoadResult>? manifestSource = null,
        Func<IReadOnlyList<ICapabilityDescriptorProvider>>? descriptorProviders = null,
        IServiceProvider? services = null,
        IArtifactStore? artifactStore = null,
        IDomainEventBus? bus = null)
    {
        _manifestSource = manifestSource ?? (static () => CapabilityManifestStore.LoadDefault());
        _providers = descriptorProviders ?? (static () => Array.Empty<ICapabilityDescriptorProvider>());
        _services = services;
        _artifacts = artifactStore;
        _bus = bus;
    }

    public ArchitectureReport? LatestReport { get { lock (_gate) return _latest; } }

    public async Task<ArchitectureReport> VerifyAsync(ArchitectureVerificationOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new ArchitectureVerificationOptions();
        var sw = Stopwatch.StartNew();
        var started = DateTimeOffset.UtcNow;
        ArchitectureReport report;
        try
        {
            report = await Task.Run(() => RunCore(options, started, sw, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            sw.Stop();
            report = new ArchitectureReport
            {
                StartedUtc = started,
                ElapsedMs = sw.Elapsed.TotalMilliseconds,
                VerifierFaulted = true,
                VerifierNote = "verifier fault: " + ex.GetType().Name,
            };
        }

        lock (_gate) _latest = report;
        Publish(new ArchitectureVerificationCompleted(
            report.Results.Count(r => r.Outcome is CapabilityVerificationOutcome.Verified or CapabilityVerificationOutcome.VerifiedWithGaps),
            report.MissingWiring.Count, report.Violations.Count, report.Drift.Count, report.ElapsedMs));
        RaiseChanged();
        return report;
    }


    private ArchitectureReport RunCore(ArchitectureVerificationOptions options, DateTimeOffset started, Stopwatch sw, CancellationToken ct)
    {
        var violations = new List<ArchitectureViolation>();
        var drift = new List<DocumentationDrift>();
        var results = new List<CapabilityVerificationResult>();
        var missingWiring = new List<string>();
        var withoutDescriptors = new List<string>();

        var load = _manifestSource();
        var manifest = load.Manifest;
        foreach (var err in load.Errors)
            violations.Add(new ArchitectureViolation("manifest-load", ArchitectureViolationSeverity.Critical, "manifest", err));

        var descriptors = new List<CapabilityDescriptor>();
        foreach (var provider in SafeProviders())
        {
            try { descriptors.AddRange(provider.Describe() ?? Array.Empty<CapabilityDescriptor>()); }
            catch (Exception ex)
            {
                violations.Add(new ArchitectureViolation("descriptor-provider-fault", ArchitectureViolationSeverity.Warning,
                    provider.GetType().Name, "provider threw: " + ex.GetType().Name));
            }
        }

        Publish(new ArchitectureVerificationStarted(manifest.Capabilities.Count, descriptors.Count));

        var allow = manifest.Allowlist;
        var enforcementIds = options.EnforcementIds ?? BuildDefaultEnforcementIds();

        foreach (var dup in manifest.Capabilities.GroupBy(c => c.Id, StringComparer.Ordinal).Where(g => g.Count() > 1))
            violations.Add(Apply(allow, new ArchitectureViolation("duplicate-capability-id",
                ArchitectureViolationSeverity.Critical, dup.Key, $"{dup.Count()} manifest entries share this id")));
        foreach (var dup in descriptors.GroupBy(d => d.Id, StringComparer.Ordinal).Where(g => g.Count() > 1))
            violations.Add(Apply(allow, new ArchitectureViolation("duplicate-capability-id",
                ArchitectureViolationSeverity.Critical, dup.Key, $"{dup.Count()} descriptors share this id")));

        var byId = manifest.Capabilities.GroupBy(c => c.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var descById = descriptors.GroupBy(d => d.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        foreach (var d in descriptors.Where(d => !byId.ContainsKey(d.Id)))
        {
            drift.Add(new DocumentationDrift("(manifest)", "capability-undocumented", d.Id,
                "a code-owned descriptor exists but the manifest/docs have no entry"));
            Publish(new DocumentationDriftDetected("(manifest)", "capability-undocumented"));
        }

        foreach (var record in manifest.Capabilities)
        {
            ct.ThrowIfCancellationRequested();
            descById.TryGetValue(record.Id, out var descriptor);
            var result = VerifyCapability(record, descriptor, options, enforcementIds, violations, allow);
            results.Add(result);

            if (result.Outcome == CapabilityVerificationOutcome.WiringMissing) missingWiring.Add(record.Id);
            if (descriptor is null && ImplementationStatusPolicy.ClaimsImplemented(record.Status))
                withoutDescriptors.Add(record.Id);

            if (result.Outcome is CapabilityVerificationOutcome.Verified or CapabilityVerificationOutcome.VerifiedWithGaps)
                Publish(new CapabilityStatusVerified(record.Id, record.Status, result.Confidence));
        }

        RunConformanceRules(manifest, descriptors, byId, enforcementIds, violations, allow);

        var dependencyIssues = ValidateDependencies(manifest, byId, results);

        if (options.IncludeDocumentationDrift)
            DetectDocumentationDrift(manifest, byId, results, missingWiring, drift, options);

        foreach (var v in violations.Where(v => !v.Allowlisted))
            Publish(new ArchitectureViolationDetected(v.RuleId, v.Severity, v.Subject));

        sw.Stop();
        var counts = manifest.Capabilities.GroupBy(c => c.Status)
            .ToDictionary(g => g.Key, g => g.Count());
        return new ArchitectureReport
        {
            StartedUtc = started,
            ElapsedMs = sw.Elapsed.TotalMilliseconds,
            ManifestCapabilityCount = manifest.Capabilities.Count,
            DescriptorCapabilityCount = descriptors.Count,
            Results = results,
            Violations = violations,
            Drift = drift,
            DependencyIssues = dependencyIssues,
            MissingWiring = missingWiring,
            CapabilitiesWithoutDescriptors = withoutDescriptors,
            StatusCounts = counts,
        };
    }


    private CapabilityVerificationResult VerifyCapability(
        CapabilityRecord record, CapabilityDescriptor? descriptor, ArchitectureVerificationOptions options,
        IReadOnlySet<string> enforcementIds, List<ArchitectureViolation> violations, IReadOnlyList<ArchitectureAllowlistEntry> allow)
    {
        var evidence = new List<CapabilityStatusEvidence>();
        var problems = new List<string>();
        var claims = ImplementationStatusPolicy.ClaimsImplemented(record.Status);

        if (record.Status == ImplementationStatus.PromptIssued || record.LedgerState == CapabilityLedgerState.PromptIssuedUnconfirmed)
            evidence.Add(new CapabilityStatusEvidence(CapabilityEvidenceKind.TypeExists, "(prompt-issued)", false,
                "a prompt/work-order is not implementation evidence; completion unconfirmed"));

        if (descriptor is null)
        {
            if (claims)
                problems.Add("no code-owned descriptor — status cannot be verified (confidence: Unverified)");
            return new CapabilityVerificationResult(record.Id, CapabilityVerificationOutcome.NotVerified,
                CapabilityVerificationConfidence.Unverified, evidence, problems);
        }

        if (descriptor.Status != record.Status)
        {
            problems.Add($"status mismatch: manifest {record.Status} vs code {descriptor.Status}");
            Publish(new CapabilityStatusMismatch(record.Id, record.Status, descriptor.Status));
        }

        var requiredFailed = false;
        var optionalFailed = false;

        void Grade(CapabilityEvidenceKind kind, string subject, bool ok, bool required, string note)
        {
            evidence.Add(new CapabilityStatusEvidence(kind, subject, ok, note));
            if (ok) return;
            if (required) { requiredFailed = true; problems.Add($"{kind}:{subject} — {note}"); }
            else optionalFailed = true;
        }

        foreach (var type in descriptor.ServiceTypes)
        {
            if (_services is null)
                Grade(CapabilityEvidenceKind.TypeExists, type.Name, true, required: false,
                    "type exists; no live container — structural evidence only");
            else
            {
                var ok = SafeResolve(type);
                Grade(CapabilityEvidenceKind.ServiceResolves, type.Name, ok, required: claims,
                    ok ? "service resolves from the live container" : "service did NOT resolve");
                if (!ok && claims) Publish(new CapabilityWiringMissing(record.Id, "service:" + type.Name));
            }
        }

        foreach (var type in descriptor.HostedServiceTypes)
        {
            if (_services is null)
                Grade(CapabilityEvidenceKind.TypeExists, type.Name, true, required: false, "structural only (no container)");
            else
            {
                var ok = SafeResolve(type);
                Grade(CapabilityEvidenceKind.HostedRegistered, type.Name, ok, required: claims,
                    ok ? "hosted runner resolvable" : "hosted runner NOT registered");
                if (!ok && claims) Publish(new CapabilityWiringMissing(record.Id, "hosted:" + type.Name));
            }
        }

        foreach (var evt in descriptor.EventTypes)
            Grade(CapabilityEvidenceKind.EventDefined, evt.Name, typeof(DomainEvent).IsAssignableFrom(evt),
                required: false, typeof(DomainEvent).IsAssignableFrom(evt) ? "event type defined" : "not a DomainEvent");

        foreach (var surface in descriptor.Surfaces)
        {
            switch (surface.Kind)
            {
                case CapabilitySurfaceKind.EnforcementAction:
                    Grade(CapabilityEvidenceKind.EnforcementExists, surface.Id, enforcementIds.Contains(surface.Id),
                        surface.Required && claims,
                        enforcementIds.Contains(surface.Id) ? "enforcement action registered" : "enforcement action id unknown");
                    break;
                case CapabilitySurfaceKind.PromptTemplate:
                    var promptOk = CheckPromptTemplate(surface.Id, out var promptNote);
                    Grade(CapabilityEvidenceKind.PromptResourceValid, surface.Id, promptOk, surface.Required && claims, promptNote);
                    break;
                case CapabilitySurfaceKind.TestSuite:
                    Grade(CapabilityEvidenceKind.TestSuiteExists, surface.Id, true, required: false, "test suite declared");
                    break;
                default:
                    if (!descriptor.Checks.Any(c => string.Equals(c.Subject, surface.Id, StringComparison.Ordinal)))
                        Grade(KindFor(surface.Kind), surface.Id, false, surface.Required && claims,
                            "declared surface has no verifying check — add a CapabilityCheck or mark it optional");
                    break;
            }
        }

        foreach (var check in descriptor.Checks)
        {
            bool ok;
            try { ok = check.Probe(_services); }
            catch { ok = false; }
            Grade(check.Kind, check.Subject, ok, check.Required && claims,
                ok ? "check passed" : "check failed");
            if (!ok && check.Required && claims) Publish(new CapabilityWiringMissing(record.Id, check.Kind + ":" + check.Subject));
        }

        var tested = options.TestedCapabilityIds.Contains(record.Id);
        if (tested)
            evidence.Add(new CapabilityStatusEvidence(CapabilityEvidenceKind.DeterministicTestPasses, record.Id, true,
                "deterministic tests recorded as passing by the test run"));

        if (record.Status == ImplementationStatus.Complete)
        {
            var hasTests = record.Tests.Count > 0 || descriptor.Surfaces.Any(s => s.Kind == CapabilitySurfaceKind.TestSuite);
            var unresolved = record.Limitations.Count > 0 || record.RiskMitigationPending.Count > 0;
            if (requiredFailed || !hasTests || unresolved || !tested)
            {
                var why = requiredFailed ? "required wiring failed"
                    : !hasTests ? "no tests/evals declared"
                    : unresolved ? "unresolved limitations/risk items"
                    : "deterministic test pass not recorded";
                problems.Add("Complete rejected: " + why);
                violations.Add(Apply(allow, new ArchitectureViolation("complete-without-evidence",
                    ArchitectureViolationSeverity.Critical, record.Id, why)));
                return new CapabilityVerificationResult(record.Id, CapabilityVerificationOutcome.StatusMismatch,
                    tested ? CapabilityVerificationConfidence.Tested
                        : _services is null ? CapabilityVerificationConfidence.Structural : CapabilityVerificationConfidence.Wired,
                    evidence, problems);
            }
        }

        var confidence = _services is null ? CapabilityVerificationConfidence.Structural : CapabilityVerificationConfidence.Wired;
        if (tested && !requiredFailed) confidence = CapabilityVerificationConfidence.Tested;

        CapabilityVerificationOutcome outcome;
        if (requiredFailed && claims) outcome = CapabilityVerificationOutcome.WiringMissing;
        else if (descriptor.Status != record.Status) outcome = CapabilityVerificationOutcome.StatusMismatch;
        else if (optionalFailed || problems.Count > 0) outcome = CapabilityVerificationOutcome.VerifiedWithGaps;
        else outcome = CapabilityVerificationOutcome.Verified;

        return new CapabilityVerificationResult(record.Id, outcome, confidence, evidence, problems);
    }

    private static CapabilityEvidenceKind KindFor(CapabilitySurfaceKind kind) => kind switch
    {
        CapabilitySurfaceKind.UiView or CapabilitySurfaceKind.UiViewModel or CapabilitySurfaceKind.Navigation
            => CapabilityEvidenceKind.UiSurfaceExists,
        CapabilitySurfaceKind.ApiRoute => CapabilityEvidenceKind.ApiSurfaceExists,
        CapabilitySurfaceKind.IpcOpcode => CapabilityEvidenceKind.IpcSurfaceExists,
        CapabilitySurfaceKind.HealthProbe => CapabilityEvidenceKind.HealthProbeExists,
        CapabilitySurfaceKind.LifecycleParticipant => CapabilityEvidenceKind.LifecycleExists,
        CapabilitySurfaceKind.ConfigValidator => CapabilityEvidenceKind.ConfigValidatorExists,
        CapabilitySurfaceKind.BackgroundJob => CapabilityEvidenceKind.HostedRegistered,
        CapabilitySurfaceKind.ArtifactIntegration => CapabilityEvidenceKind.ArtifactIntegrationExists,
        CapabilitySurfaceKind.EvalSuite => CapabilityEvidenceKind.EvalSuiteExists,
        CapabilitySurfaceKind.StartupInitializer => CapabilityEvidenceKind.StartupRegistered,
        _ => CapabilityEvidenceKind.RuntimeEntryPoint,
    };

    private bool CheckPromptTemplate(string id, out string note)
    {
        try
        {
            if (!Enum.TryParse<MemoryPromptId>(id, ignoreCase: true, out var promptId))
            { note = "unknown prompt template id"; return false; }
            var library = _services?.GetService(typeof(IMemoryPromptLibrary)) as IMemoryPromptLibrary;
            if (library is null) { note = "prompt library not resolvable — structural only"; return _services is null; }
            var ok = library.IsAvailable(promptId);
            note = ok ? "template loads and validates from config files" : "template missing or failed placeholder validation";
            return ok;
        }
        catch { note = "prompt check failed"; return false; }
    }


    private void RunConformanceRules(CapabilityManifest manifest, List<CapabilityDescriptor> descriptors,
        Dictionary<string, CapabilityRecord> byId, IReadOnlySet<string> enforcementIds,
        List<ArchitectureViolation> violations, IReadOnlyList<ArchitectureAllowlistEntry> allow)
    {
        try
        {
            foreach (var reference in typeof(ImplementationStatus).Assembly.GetReferencedAssemblies())
            {
                var name = reference.Name ?? "";
                if (name.StartsWith("Avalonia", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("CommunityToolkit.Mvvm", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "LLATIA", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "LLATIA.Server", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "LLATIA.Desktop", StringComparison.OrdinalIgnoreCase))
                    violations.Add(Apply(allow, new ArchitectureViolation("core-boundary",
                        ArchitectureViolationSeverity.Critical, name, "Core references a UI/Server assembly")));
            }
        }
        catch {                                 }

        try
        {
            if (_services?.GetService(typeof(IMemoryPromptLibrary)) is IMemoryPromptLibrary lib && lib.ResolvedDirectory is null)
                violations.Add(Apply(allow, new ArchitectureViolation("prompts-not-file-backed",
                    ArchitectureViolationSeverity.Warning, "IMemoryPromptLibrary",
                    "prompt library resolved no template directory — templates unavailable or embedded")));
        }
        catch { }

        foreach (var record in manifest.Capabilities)
        {
            if (ImplementationStatusPolicy.ClaimsImplemented(record.Status)
                && (string.IsNullOrWhiteSpace(record.Module) || string.IsNullOrWhiteSpace(record.Document)))
                violations.Add(Apply(allow, new ArchitectureViolation("owner-missing",
                    ArchitectureViolationSeverity.Warning, record.Id, "implemented capability without owning module/document")));

            if (record.LongRunning && !record.LifecycleDeclared)
                violations.Add(Apply(allow, new ArchitectureViolation("lifecycle-undeclared",
                    ArchitectureViolationSeverity.Warning, record.Id, "long-running capability without lifecycle/cancellation ownership")));

            if (record.PersistsSensitiveData && !record.RedactionDeclared)
                violations.Add(Apply(allow, new ArchitectureViolation("redaction-undeclared",
                    ArchitectureViolationSeverity.Critical, record.Id, "persists sensitive data without declared redaction/PII behavior")));

            if (record.ExternallyReachable && !record.SecurityPolicyDeclared)
                violations.Add(Apply(allow, new ArchitectureViolation("external-security-undeclared",
                    ArchitectureViolationSeverity.Critical, record.Id, "externally reachable surface without declared auth/security policy")));

            foreach (var id in record.EnforcementIds.Where(id => !enforcementIds.Contains(id)))
                violations.Add(Apply(allow, new ArchitectureViolation("enforcement-id-unknown",
                    ArchitectureViolationSeverity.Critical, record.Id, $"enforcement id '{id}' not in the enforcement catalog")));

            foreach (var typeName in record.Types.Concat(record.Interfaces))
                if (!TypeExistsAnywhere(typeName))
                    violations.Add(Apply(allow, new ArchitectureViolation("missing-type-reference",
                        ArchitectureViolationSeverity.Warning, record.Id, $"type '{typeName}' was not found in loaded assemblies")));
        }

        foreach (var d in descriptors.Where(d => d.Status == ImplementationStatus.Deprecated
                     || (byId.TryGetValue(d.Id, out var r) && r.Status == ImplementationStatus.Deprecated)))
            if (_services is not null && d.ServiceTypes.Any(SafeResolve))
                violations.Add(Apply(allow, new ArchitectureViolation("deprecated-registered",
                    ArchitectureViolationSeverity.Critical, d.Id, "deprecated capability still registers live services")));
    }


    private List<CapabilityDependencyIssue> ValidateDependencies(
        CapabilityManifest manifest, Dictionary<string, CapabilityRecord> byId, List<CapabilityVerificationResult> results)
    {
        var issues = new List<CapabilityDependencyIssue>();
        var resultById = results.GroupBy(r => r.CapabilityId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        foreach (var record in manifest.Capabilities)
        {
            foreach (var dep in record.ParseDependencies())
            {
                if (!byId.TryGetValue(dep.CapabilityId, out var target))
                {
                    if (dep.Required)
                    {
                        issues.Add(new CapabilityDependencyIssue(record.Id, dep.CapabilityId,
                            DependencyIssueKind.MissingRequired, "required dependency is not in the manifest"));
                        Publish(new CapabilityDependencyMissing(record.Id, dep.CapabilityId, Required: true));
                    }
                    continue;
                }

                if (dep.Required && target.Status is ImplementationStatus.NotApplicable or ImplementationStatus.Deprecated)
                    issues.Add(new CapabilityDependencyIssue(record.Id, dep.CapabilityId,
                        DependencyIssueKind.OptionalTreatedAsRequired,
                        $"dependency is {target.Status} — it must not be marked required"));

                if (dep.Required && ImplementationStatusPolicy.ClaimsImplemented(record.Status)
                    && target.Status == ImplementationStatus.Blocked)
                    issues.Add(new CapabilityDependencyIssue(record.Id, dep.CapabilityId,
                        DependencyIssueKind.BlockedDependency, "capability claims ready while a required dependency is Blocked"));

                if (dep.Required && resultById.TryGetValue(dep.CapabilityId, out var depResult)
                    && depResult.Outcome == CapabilityVerificationOutcome.WiringMissing)
                    issues.Add(new CapabilityDependencyIssue(record.Id, dep.CapabilityId,
                        DependencyIssueKind.Unavailable, "dependency registered in the manifest but its wiring verification failed"));
            }
        }

        var visiting = new HashSet<string>(StringComparer.Ordinal);
        var done = new HashSet<string>(StringComparer.Ordinal);
        var reported = new HashSet<string>(StringComparer.Ordinal);
        var stack = new List<string>();
        foreach (var record in manifest.Capabilities) Dfs(record.Id);
        return issues;

        void Dfs(string id)
        {
            if (done.Contains(id) || !byId.TryGetValue(id, out var record)) return;
            if (!visiting.Add(id)) return;
            stack.Add(id);
            foreach (var dep in record.ParseDependencies().Where(d => d.Required))
            {
                if (visiting.Contains(dep.CapabilityId))
                {
                    var start = stack.IndexOf(dep.CapabilityId);
                    var cycle = string.Join(" → ", stack.Skip(Math.Max(0, start)).Append(dep.CapabilityId));
                    if (reported.Add(cycle))
                        issues.Add(new CapabilityDependencyIssue(id, dep.CapabilityId, DependencyIssueKind.Circular, cycle));
                }
                else Dfs(dep.CapabilityId);
            }
            stack.RemoveAt(stack.Count - 1);
            visiting.Remove(id);
            done.Add(id);
        }
    }


    private void DetectDocumentationDrift(CapabilityManifest manifest, Dictionary<string, CapabilityRecord> byId,
        List<CapabilityVerificationResult> results, List<string> missingWiring,
        List<DocumentationDrift> drift, ArchitectureVerificationOptions options)
    {
        var resultById = results.GroupBy(r => r.CapabilityId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        foreach (var doc in manifest.Documents)
        {
            var path = CapabilityManifestStore.ResolveDocFile(doc.DocFile, options.DocsBaseDirectory);
            string? statusLine = null;
            if (string.IsNullOrWhiteSpace(doc.DocFile))
            {
            }
            else if (path is null)
            {
                Add(doc.Document, "doc-file-missing", doc.DocFile, "manifest references a doc file that was not found");
            }
            else
            {
                var text = ReadBounded(path, options.MaxDocBytes);
                var statusLines = ExtractStatusLines(text);
                statusLine = statusLines.FirstOrDefault();
                if (statusLines.Count > 1 && statusLines.Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
                    Add(doc.Document, "contradictory-status", doc.DocFile, "multiple, differing status lines in one document");
                if (statusLine is null)
                    Add(doc.Document, "status-block-missing", doc.DocFile, "no bounded '**Status:' line found");
                else if (!string.IsNullOrWhiteSpace(doc.ExistingIssuesStatus)
                         && !statusLine.Contains(doc.ExistingIssuesStatus, StringComparison.OrdinalIgnoreCase))
                    Add(doc.Document, "status-disagreement", doc.DocFile,
                        "document status line disagrees with the manifest status");

                foreach (var pattern in manifest.StaleClaimPatterns)
                {
                    try
                    {
                        if (Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                                TimeSpan.FromMilliseconds(120)))
                            Add(doc.Document, "stale-claim", pattern, "document contains a configured stale statement");
                    }
                    catch {                               }
                }
            }

            var zhPath = CapabilityManifestStore.ResolveDocFile(doc.DocFileZh, options.DocsBaseDirectory);
            if (zhPath is not null && !string.IsNullOrWhiteSpace(doc.ExistingIssuesStatus))
            {
                var zhText = ReadBounded(zhPath, options.MaxDocBytes);
                var zhStatus = ExtractStatusLines(zhText).FirstOrDefault();
                if (zhStatus is null || !zhStatus.Contains(doc.ExistingIssuesStatus, StringComparison.OrdinalIgnoreCase))
                    Add(doc.Document, "translated-status-disagreement", doc.DocFileZh,
                        "zh-CN mirror status line missing or disagrees with the canonical status");
            }

            if ((statusLine ?? doc.ExistingIssuesStatus).Contains("Implemented", StringComparison.OrdinalIgnoreCase))
            {
                var owned = byId.Values.Where(c => string.Equals(c.Document, doc.Document, StringComparison.OrdinalIgnoreCase));
                foreach (var capability in owned.Where(c => missingWiring.Contains(c.Id)))
                    Add(doc.Document, "implemented-without-runtime-evidence", capability.Id,
                        "documented as implemented, but a required wiring check failed");
            }
        }

        void Add(string document, string kind, string subject, string detail)
        {
            drift.Add(new DocumentationDrift(document, kind, subject, detail));
            Publish(new DocumentationDriftDetected(document, kind));
        }
    }

    private static List<string> ExtractStatusLines(string text)
    {
        var lines = new List<string>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("**Status:", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("**状态：", StringComparison.Ordinal)
                || line.StartsWith("**状态:", StringComparison.Ordinal))
                lines.Add(line);
        }
        return lines;
    }

    private static string ReadBounded(string path, int maxBytes)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var buffer = new byte[Math.Min(maxBytes, (int)Math.Min(stream.Length, int.MaxValue))];
            var read = stream.Read(buffer, 0, buffer.Length);
            return Encoding.UTF8.GetString(buffer, 0, read);
        }
        catch { return ""; }
    }


    public string? ExportReportArtifact()
    {
        var report = LatestReport;
        if (report is null || _artifacts is null) return null;
        try
        {
            var sb = new StringBuilder();
            sb.AppendLine("# Architecture conformance & implementation status report");
            sb.AppendLine();
            sb.AppendLine($"- Run: {report.StartedUtc:u} ({report.ElapsedMs:0} ms){(report.VerifierFaulted ? " — VERIFIER FAULTED: " + report.VerifierNote : "")}");
            sb.AppendLine($"- Manifest capabilities: {report.ManifestCapabilityCount}; code descriptors: {report.DescriptorCapabilityCount}");
            sb.AppendLine($"- Missing wiring: {report.MissingWiring.Count}; critical violations: {report.CriticalCount}; drift: {report.Drift.Count}; dependency issues: {report.DependencyIssues.Count}");
            sb.AppendLine();
            sb.AppendLine("## Status counts");
            foreach (var (status, count) in report.StatusCounts.OrderBy(p => p.Key))
                sb.AppendLine($"- {status}: {count}");
            sb.AppendLine();
            sb.AppendLine("## Missing runtime wiring");
            foreach (var id in report.MissingWiring) sb.AppendLine($"- {id}");
            sb.AppendLine();
            sb.AppendLine("## Violations");
            foreach (var v in report.Violations)
                sb.AppendLine($"- [{v.Severity}{(v.Allowlisted ? ", allowlisted" : "")}] {v.RuleId} — {v.Subject}: {v.Detail}");
            sb.AppendLine();
            sb.AppendLine("## Documentation drift");
            foreach (var d in report.Drift) sb.AppendLine($"- {d.Document} / {d.Kind} — {d.Subject}: {d.Detail}");
            sb.AppendLine();
            sb.AppendLine("## Dependency issues");
            foreach (var d in report.DependencyIssues) sb.AppendLine($"- {d.CapabilityId} → {d.DependencyId}: {d.Kind} ({d.Detail})");
            sb.AppendLine();
            sb.AppendLine("## Capabilities without code-owned descriptors (coverage gap)");
            foreach (var id in report.CapabilitiesWithoutDescriptors) sb.AppendLine($"- {id}");

            var artifact = _artifacts.CreateText(ArtifactKind.Report, "Architecture conformance report",
                sb.ToString(), new ArtifactSource(ArtifactSourceType.Diagnostic), description: "architecture ledger verification",
                tags: new[] { "architecture", "conformance" });
            if (artifact is not null) Publish(new ArchitectureReportExported("architecture-conformance"));
            return artifact?.Id;
        }
        catch { return null; }
    }


    private IReadOnlyList<ICapabilityDescriptorProvider> SafeProviders()
    {
        try { return _providers() ?? Array.Empty<ICapabilityDescriptorProvider>(); }
        catch { return Array.Empty<ICapabilityDescriptorProvider>(); }
    }

    private bool SafeResolve(Type type)
    {
        try { return _services?.GetService(type) is not null; }
        catch { return false; }
    }

    private static bool TypeExistsAnywhere(string typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName)) return true;
        try
        {
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (assembly.IsDynamic) continue;
                try
                {
                    if (assembly.GetType(typeName, throwOnError: false) is not null) return true;
                    foreach (var t in assembly.GetExportedTypes())
                        if (string.Equals(t.Name, typeName, StringComparison.Ordinal)) return true;
                }
                catch {                                                }
            }
        }
        catch { }
        return false;
    }

    private static IReadOnlySet<string> BuildDefaultEnforcementIds()
    {
        try
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in EnforcedActionCatalog.BuildDefault()) set.Add(entry.ActionId);
            return set;
        }
        catch { return new HashSet<string>(StringComparer.Ordinal); }
    }

    private static ArchitectureViolation Apply(IReadOnlyList<ArchitectureAllowlistEntry> allow, ArchitectureViolation violation)
        => allow.Any(a => string.Equals(a.RuleId, violation.RuleId, StringComparison.Ordinal)
                          && string.Equals(a.Subject, violation.Subject, StringComparison.Ordinal))
            ? violation with { Allowlisted = true }
            : violation;

    private void Publish(DomainEvent evt)
    {
        try { _bus?.Publish(evt with { Source = "Architecture" }); } catch { }
    }

    private void RaiseChanged()
    {
        try { Changed?.Invoke(); } catch { }
    }
}
