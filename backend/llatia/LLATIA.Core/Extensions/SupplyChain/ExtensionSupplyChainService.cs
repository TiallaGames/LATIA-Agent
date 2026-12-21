
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LiteDB;
using LLATIA.Core.Checkpoints;
using LLATIA.Core.Events;

namespace LLATIA.Core.Extensions.SupplyChain;

public sealed class ExtensionSupplyChainService : IExtensionSupplyChainService, IExtensionPreInstallValidator, IDisposable
{
    private const int MaxSignalsPerPackage = 60;
    private const int ViolationQuarantineThreshold = 3;

    private readonly object _gate = new();
    private readonly LiteDatabase _db;
    private readonly string _managedRoot;
    private readonly ExtensionPackageValidator _validator;
    private readonly ICheckpointService? _checkpoints;
    private readonly IDomainEventBus? _bus;
    private readonly Dictionary<string, List<ExtensionRuntimeSignal>> _signals = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _violations = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public event Action? Changed;

    public ExtensionSupplyChainService(
        string databasePath,
        string managedRoot,
        ExtensionPackageValidator? validator = null,
        IExtensionSignatureVerifier? signatureVerifier = null,
        Privacy.IPiiScrubber? piiScrubber = null,
        ICheckpointService? checkpointService = null,
        IDomainEventBus? bus = null,
        Func<Version>? appVersion = null)
    {
        if (string.IsNullOrWhiteSpace(databasePath)) throw new ArgumentException("Database path required.", nameof(databasePath));
        if (string.IsNullOrWhiteSpace(managedRoot)) throw new ArgumentException("Managed root required.", nameof(managedRoot));
        var dir = Path.GetDirectoryName(Path.GetFullPath(databasePath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        _managedRoot = Path.GetFullPath(managedRoot);
        Directory.CreateDirectory(_managedRoot);
        _db = new LiteDatabase(new ConnectionString { Filename = databasePath, Connection = ConnectionType.Shared });
        _checkpoints = checkpointService;
        _bus = bus;
        _validator = validator ?? new ExtensionPackageValidator(
            signatureVerifier: signatureVerifier,
            piiScrubber: piiScrubber,
            publisherTrusted: IsPublisherTrusted,
            isRevoked: IsRevoked,
            appVersion: appVersion);
        lock (_gate)
        {
            _db.GetCollection<PackageRow>("packages").EnsureIndex(p => p.PackageId);
            _db.GetCollection<ExtensionPublisherTrustRecord>("publishers").EnsureIndex(p => p.PublisherId);
            _db.GetCollection<RevocationRow>("revocations").EnsureIndex(r => r.Target);
        }
    }


    public Task<ExtensionValidationResult> ValidateAsync(string packageDirectory, ExtensionPackageKind kind,
        ExtensionPackageSource source, CancellationToken ct = default)
        => ValidateDirectoryAsync(packageDirectory, kind, source, ct);

    public async Task<ExtensionValidationResult> ValidateDirectoryAsync(string packageDirectory, ExtensionPackageKind kind,
        ExtensionPackageSource source, CancellationToken ct = default)
    {
        Publish(new ExtensionValidationStarted(Path.GetFileName(packageDirectory.TrimEnd('/', '\\')), kind));
        var result = await _validator.ValidateAsync(packageDirectory, kind, source, ct).ConfigureAwait(false);
        Publish(new ExtensionValidationCompleted(result.Identity.PackageId, result.Valid, result.Findings.Count));
        if (!result.Valid)
            Publish(new ExtensionValidationFailed(result.Identity.PackageId,
                result.Findings.FirstOrDefault(f => f.Severity == ExtensionFindingSeverity.Error)?.RuleId ?? "unknown"));
        Publish(new ExtensionSignatureVerified(result.Identity.PackageId, result.Signature.Status));
        return result;
    }

    public ExtensionTrustDecision DecideTrust(ExtensionValidationResult validation)
    {
        if (!validation.Valid) return new ExtensionTrustDecision(ExtensionTrustDecisionKind.Reject, "validation failed");
        if (ExtensionSourcePolicy.FailClosed(validation.Source))
            return new ExtensionTrustDecision(ExtensionTrustDecisionKind.Reject, "unknown source fails closed");
        if (validation.Signature.Status is ExtensionSignatureStatus.Invalid or ExtensionSignatureStatus.Expired
            or ExtensionSignatureStatus.Revoked)
            return new ExtensionTrustDecision(ExtensionTrustDecisionKind.Reject, "unacceptable signature: " + validation.Signature.Status);
        if (ExtensionSourcePolicy.QuarantineOnArrival(validation.Source))
            return new ExtensionTrustDecision(ExtensionTrustDecisionKind.Quarantine, "remote/unknown packages quarantine until approved");
        if (ExtensionSourcePolicy.DraftOnly(validation.Source))
            return new ExtensionTrustDecision(ExtensionTrustDecisionKind.RequireReview, "generated packages stay draft + disabled until a human installs them");
        if (validation.Signature.Status == ExtensionSignatureStatus.ValidTrustedPublisher
            && validation.Source is ExtensionPackageSource.SignedTrustedPublisher or ExtensionPackageSource.BuiltIn)
            return new ExtensionTrustDecision(ExtensionTrustDecisionKind.Allow, "trusted publisher within declared capabilities");
        return new ExtensionTrustDecision(ExtensionTrustDecisionKind.RequireReview, "unsigned/unknown-publisher packages require review");
    }


    public async Task<ExtensionUpdatePlan> PlanInstallAsync(string packageDirectory, ExtensionPackageKind kind,
        ExtensionPackageSource source, CancellationToken ct = default)
    {
        var validation = await ValidateDirectoryAsync(packageDirectory, kind, source, ct).ConfigureAwait(false);
        var manifest = validation.Manifest ?? new ExtensionPackageManifest { PackageId = validation.Identity.PackageId };
        var existing = Get(validation.Identity.PackageId);
        var old = existing?.Manifest;

        static IReadOnlyList<string> Added(IEnumerable<string> next, IEnumerable<string>? previous)
            => next.Except(previous ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase).ToList();

        var addedPermissions = Added(manifest.RequestedPermissions.Select(p => p.Category + ":" + p.Scope),
            old?.RequestedPermissions.Select(p => p.Category + ":" + p.Scope));
        var addedCapabilities = Added(manifest.Capabilities.Select(c => c.Kind + ":" + c.Id),
            old?.Capabilities.Select(c => c.Kind + ":" + c.Id));
        var addedExecutables = Added(manifest.Executables, old?.Executables);
        var addedDomains = Added(manifest.NetworkDomains, old?.NetworkDomains);
        var addedCommands = Added(manifest.ConnectorCommands, old?.ConnectorCommands);
        var addedDependencies = Added(manifest.Dependencies.Select(d => d.PackageId),
            old?.Dependencies.Select(d => d.PackageId));

        var transitive = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { manifest.PackageId };
        var queue = new Queue<string>(manifest.Dependencies.Select(d => d.PackageId));
        var hops = 0;
        while (queue.Count > 0 && hops++ < 64)
        {
            var id = queue.Dequeue();
            if (!seen.Add(id)) continue;
            var dep = Get(id);
            if (dep?.Manifest is null)
            {
                if (manifest.Dependencies.Any(d => d.PackageId.Equals(id, StringComparison.OrdinalIgnoreCase) && !d.Optional))
                {
                    transitive.Add("(missing dependency) " + id);
                    Publish(new ExtensionDependencyConflictDetected(manifest.PackageId, id, "missing"));
                }
                continue;
            }
            if (dep.State is ExtensionPackageState.Quarantined or ExtensionPackageState.Revoked or ExtensionPackageState.Disabled)
            {
                transitive.Add($"({dep.State}) " + id);
                Publish(new ExtensionDependencyConflictDetected(manifest.PackageId, id, dep.State.ToString().ToLowerInvariant()));
            }
            foreach (var p in dep.Manifest.RequestedPermissions) transitive.Add(id + " → " + p.Category + ":" + p.Scope);
            foreach (var d2 in dep.Manifest.Dependencies)
            {
                if (seen.Contains(d2.PackageId) && d2.PackageId.Equals(manifest.PackageId, StringComparison.OrdinalIgnoreCase))
                    Publish(new ExtensionDependencyConflictDetected(manifest.PackageId, d2.PackageId, "cycle"));
                queue.Enqueue(d2.PackageId);
            }
        }

        var publisherChanged = old is not null && !string.Equals(old.PublisherId, manifest.PublisherId, StringComparison.Ordinal);
        var signatureChanged = existing is not null && existing.SignatureStatus != validation.Signature.Status;
        var sourceChanged = existing is not null && existing.Source != source;
        var broadens = addedPermissions.Count + addedExecutables.Count + addedDomains.Count
            + addedCommands.Count + addedDependencies.Count > 0;
        var renewed = existing is not null && (broadens || publisherChanged || signatureChanged || sourceChanged
            || addedCapabilities.Count > 0);

        var changedFiles = old is null
            ? manifest.Files.Select(f => f.Path).Take(50).ToList()
            : manifest.Files.Where(f => old.Files.FirstOrDefault(x =>
                    string.Equals(x.Path, f.Path, StringComparison.OrdinalIgnoreCase))?.Sha256 != f.Sha256)
                .Select(f => f.Path).Take(50).ToList();

        var trust = DecideTrust(validation);
        var plan = new ExtensionInstallPlan
        {
            Identity = validation.Identity,
            NewVersion = validation.Version,
            Validation = validation,
            AddedPermissions = addedPermissions,
            AddedCapabilities = addedCapabilities,
            AddedExecutables = addedExecutables,
            AddedNetworkDomains = addedDomains,
            AddedConnectorCommands = addedCommands,
            AddedDependencies = addedDependencies,
            TransitivePermissions = transitive.Distinct(StringComparer.OrdinalIgnoreCase).Take(60).ToList(),
            RequiresApproval = trust.Kind != ExtensionTrustDecisionKind.Allow || renewed,
            ApprovalReason = trust.Reason,
        };
        var update = new ExtensionUpdatePlan
        {
            Plan = plan,
            FromVersion = existing?.Version ?? ExtensionPackageVersion.Zero,
            PublisherChanged = publisherChanged,
            SignatureChanged = signatureChanged,
            SourceChanged = sourceChanged,
            ChangedFiles = changedFiles,
            RequiresRenewedApproval = renewed,
        };
        Publish(new ExtensionInstallPlanned(plan.Identity.PackageId, plan.RequiresApproval, renewed));
        return update;
    }

    public async Task<ExtensionPackage?> InstallAsync(string packageDirectory, ExtensionPackageKind kind,
        ExtensionPackageSource source, Func<ExtensionUpdatePlan, bool>? approve = null, CancellationToken ct = default)
    {
        try
        {
            var update = await PlanInstallAsync(packageDirectory, kind, source, ct).ConfigureAwait(false);
            var plan = update.Plan;
            var validation = plan.Validation!;
            if (!validation.Valid) return null;

            var trust = DecideTrust(validation);
            if (trust.Kind == ExtensionTrustDecisionKind.Reject) return null;

            if (plan.RequiresApproval || update.RequiresRenewedApproval || ExtensionSourcePolicy.DraftOnly(source)
                || trust.Kind is ExtensionTrustDecisionKind.Quarantine or ExtensionTrustDecisionKind.RequireReview)
            {
                if (approve is null || !approve(update)) return null;
            }

            var existing = Get(plan.Identity.PackageId);
            var versionDir = Path.Combine(PackagesDir(), Safe(plan.Identity.PackageId), plan.NewVersion.ToString());
            var stagingDir = Path.Combine(StagingDir(), Safe(plan.Identity.PackageId) + "-" + Guid.NewGuid().ToString("N")[..8]);

            var previousVersion = existing?.Version.ToString() ?? "";
            var self = this;
            var checkpoint = _checkpoints?.Create(new CheckpointRequest
            {
                Scope = CheckpointScope.Other,
                Kind = CheckpointKind.Other,
                Target = CheckpointTarget.For("extension", plan.Identity.PackageId, plan.NewVersion.ToString()),
                Source = "ExtensionSupplyChain",
                Description = $"Install {plan.Identity.PackageId} v{plan.NewVersion}",
                PayloadSizeBytes = validation.Integrity.TotalBytes,
                Rollback = _ =>
                {
                    var ok = self.ActivateVersion(plan.Identity.PackageId, previousVersion);
                    return Task.FromResult(ok
                        ? RollbackResult.Ok("previous extension version re-activated")
                        : RollbackResult.Ok("nothing to restore (fresh install rolled back to none)"));
                },
            });

            try
            {
                CopyConfined(packageDirectory, stagingDir);
                var staged = await _validator.ValidateAsync(stagingDir, kind, source, ct).ConfigureAwait(false);
                if (!staged.Valid || !string.Equals(staged.Integrity.ContentHash, validation.Integrity.ContentHash, StringComparison.OrdinalIgnoreCase))
                {
                    QuarantineDirectory(stagingDir);
                    Publish(new ExtensionQuarantined(plan.Identity.PackageId, "staged-revalidation-failed"));
                    return null;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(versionDir)!);
                if (Directory.Exists(versionDir)) Directory.Delete(versionDir, recursive: true);
                Directory.Move(stagingDir, versionDir);

                var state = ExtensionSourcePolicy.DraftOnly(source) ? ExtensionPackageState.Draft
                    : ExtensionSourcePolicy.QuarantineOnArrival(source) && trust.Kind == ExtensionTrustDecisionKind.Quarantine
                        ? ExtensionPackageState.Quarantined
                        : ExtensionPackageState.Active;

                var package = new ExtensionPackage
                {
                    Identity = plan.Identity,
                    Version = plan.NewVersion,
                    Source = source,
                    State = state,
                    ContentHash = validation.Integrity.ContentHash,
                    SignatureStatus = validation.Signature.Status,
                    InstallRoot = versionDir,
                    PreviousVersion = previousVersion,
                    CheckpointId = checkpoint?.Id.ToString() ?? "",
                    Manifest = validation.Manifest,
                };
                Upsert(package);

                if (existing is null) Publish(new ExtensionInstalled(plan.Identity.PackageId, plan.NewVersion.ToString()));
                else Publish(new ExtensionUpdated(plan.Identity.PackageId, previousVersion, plan.NewVersion.ToString()));
                RaiseChanged();
                return package;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch
            {
                QuarantineDirectory(stagingDir);
                return null;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return null; }
    }

    public Task<bool> RollbackAsync(string packageId, CancellationToken ct = default)
    {
        try
        {
            var package = Get(packageId);
            if (package is null || string.IsNullOrEmpty(package.PreviousVersion)) return Task.FromResult(false);
            var ok = ActivateVersion(packageId, package.PreviousVersion);
            if (ok)
            {
                Publish(new ExtensionRolledBack(packageId, package.PreviousVersion));
                RaiseChanged();
            }
            return Task.FromResult(ok);
        }
        catch { return Task.FromResult(false); }
    }

    public Task<bool> UninstallAsync(string packageId, CancellationToken ct = default)
    {
        try
        {
            var package = Get(packageId);
            if (package is null) return Task.FromResult(false);
            var packageRoot = Path.GetFullPath(Path.Combine(PackagesDir(), Safe(packageId)));
            if (packageRoot.StartsWith(PackagesDir(), StringComparison.OrdinalIgnoreCase) && Directory.Exists(packageRoot))
                Directory.Delete(packageRoot, recursive: true);
            lock (_gate) _db.GetCollection<PackageRow>("packages").DeleteMany(p => p.PackageId == packageId);
            RaiseChanged();
            return Task.FromResult(true);
        }
        catch { return Task.FromResult(false); }
    }

    public bool Disable(string packageId, string reason)
    {
        var package = Get(packageId);
        if (package is null) return false;
        Upsert(package with { State = ExtensionPackageState.Disabled });
        Publish(new ExtensionDisabled(packageId, Clip(reason, 60)));
        RaiseChanged();
        return true;
    }

    public bool QuarantinePackage(string packageId, string reason)
    {
        var package = Get(packageId);
        if (package is null) return false;
        Upsert(package with { State = ExtensionPackageState.Quarantined });
        Publish(new ExtensionQuarantined(packageId, Clip(reason, 60)));
        RaiseChanged();
        return true;
    }


    public void Revoke(ExtensionRevocationRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        lock (_gate) _db.GetCollection<RevocationRow>("revocations").Insert(RevocationRow.From(record));
        Publish(new ExtensionRevoked(record.Target, record.TargetKind));

        foreach (var package in Packages())
        {
            if (!Matches(record, package)) continue;
            Upsert(package with { State = ExtensionPackageState.Revoked });
            Publish(new ExtensionDisabled(package.Identity.PackageId, "revoked"));
        }
        RaiseChanged();
    }

    public bool IsRevoked(ExtensionPackageIdentity identity, string contentHash)
    {
        lock (_gate)
        {
            foreach (var row in _db.GetCollection<RevocationRow>("revocations").FindAll())
            {
                var record = row.ToRecord();
                if (record.TargetKind switch
                    {
                        ExtensionRevocationTargetKind.PackageVersion => record.Target.StartsWith(identity.PackageId + "@", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(record.Target, identity.PackageId, StringComparison.OrdinalIgnoreCase),
                        ExtensionRevocationTargetKind.ContentHash => string.Equals(record.Target, contentHash, StringComparison.OrdinalIgnoreCase),
                        ExtensionRevocationTargetKind.Publisher => string.Equals(record.Target, identity.PublisherId, StringComparison.OrdinalIgnoreCase)
                            && !string.IsNullOrEmpty(identity.PublisherId),
                        _ => false,
                    })
                    return true;
            }
        }
        return false;
    }

    private static bool Matches(ExtensionRevocationRecord record, ExtensionPackage package) => record.TargetKind switch
    {
        ExtensionRevocationTargetKind.PackageVersion =>
            string.Equals(record.Target, package.Identity.PackageId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(record.Target, package.Identity.PackageId + "@" + package.Version, StringComparison.OrdinalIgnoreCase),
        ExtensionRevocationTargetKind.ContentHash => string.Equals(record.Target, package.ContentHash, StringComparison.OrdinalIgnoreCase),
        ExtensionRevocationTargetKind.Publisher => string.Equals(record.Target, package.Identity.PublisherId, StringComparison.OrdinalIgnoreCase),
        ExtensionRevocationTargetKind.Dependency => package.Manifest?.Dependencies.Any(d =>
            string.Equals(d.PackageId, record.Target, StringComparison.OrdinalIgnoreCase)) == true,
        _ => false,
    };


    public void TrustPublisher(string publisherId, string note)
    {
        if (string.IsNullOrWhiteSpace(publisherId)) return;
        lock (_gate)
            _db.GetCollection<ExtensionPublisherTrustRecord>("publishers")
                .Upsert(publisherId, new ExtensionPublisherTrustRecord(publisherId, Clip(note, 120), DateTimeOffset.UtcNow));
        Publish(new ExtensionPublisherTrustChanged(publisherId, Trusted: true));
        RaiseChanged();
    }

    public void RevokePublisherTrust(string publisherId, string note)
    {
        if (string.IsNullOrWhiteSpace(publisherId)) return;
        lock (_gate)
            _db.GetCollection<ExtensionPublisherTrustRecord>("publishers")
                .Upsert(publisherId, new ExtensionPublisherTrustRecord(publisherId, Clip(note, 120), DateTimeOffset.UtcNow)
                { Revoked = true, RevokedUtc = DateTimeOffset.UtcNow });
        Publish(new ExtensionPublisherTrustChanged(publisherId, Trusted: false));
        RaiseChanged();
    }

    public bool IsPublisherTrusted(string publisherId)
    {
        if (string.IsNullOrWhiteSpace(publisherId)) return false;
        lock (_gate)
        {
            var record = _db.GetCollection<ExtensionPublisherTrustRecord>("publishers").FindById(publisherId);
            return record is { Revoked: false };
        }
    }

    public IReadOnlyList<ExtensionPublisherTrustRecord> Publishers()
    {
        lock (_gate) return _db.GetCollection<ExtensionPublisherTrustRecord>("publishers").FindAll().ToList();
    }


    public bool RecordRuntimeSignal(string packageId, ExtensionRuntimeSignalKind kind, string subject)
    {
        try
        {
            var package = Get(packageId);
            subject = Clip(subject, 120);
            var allowed = package is not null && package.State == ExtensionPackageState.Active
                && IsWithinDeclaration(package, kind, subject);

            lock (_gate)
            {
                if (!_signals.TryGetValue(packageId, out var list)) _signals[packageId] = list = new List<ExtensionRuntimeSignal>();
                list.Add(new ExtensionRuntimeSignal(packageId, kind, subject, DateTimeOffset.UtcNow));
                while (list.Count > MaxSignalsPerPackage) list.RemoveAt(0);
            }

            if (!allowed)
            {
                Publish(new ExtensionCapabilityViolationDetected(packageId, kind, subject));
                int count;
                lock (_gate) count = _violations[packageId] = _violations.TryGetValue(packageId, out var c) ? c + 1 : 1;
                if (count >= ViolationQuarantineThreshold && package is not null)
                    QuarantinePackage(packageId, "repeated capability violations");
            }
            return allowed;
        }
        catch { return false; }
    }

    private static bool IsWithinDeclaration(ExtensionPackage package, ExtensionRuntimeSignalKind kind, string subject)
    {
        var manifest = package.Manifest;
        if (manifest is null) return false;
        return kind switch
        {
            ExtensionRuntimeSignalKind.ToolExposed or ExtensionRuntimeSignalKind.ResourceExposed
                or ExtensionRuntimeSignalKind.PromptExposed
                => manifest.Capabilities.Any(c => string.Equals(c.Id, subject, StringComparison.OrdinalIgnoreCase)),
            ExtensionRuntimeSignalKind.PermissionCategoryRequested
                => manifest.RequestedPermissions.Any(p => string.Equals(p.Category, subject, StringComparison.OrdinalIgnoreCase)),
            ExtensionRuntimeSignalKind.DomainContacted
                => manifest.NetworkDomains.Any(d => subject.EndsWith(d, StringComparison.OrdinalIgnoreCase)),
            ExtensionRuntimeSignalKind.ManagedPathAccessed
                => manifest.FileRoots.Any(r => subject.StartsWith(r, StringComparison.OrdinalIgnoreCase)),
            ExtensionRuntimeSignalKind.ChildProcessStarted
                => manifest.Executables.Count > 0 || manifest.ConnectorCommands.Count > 0,
            ExtensionRuntimeSignalKind.UnexpectedCapabilityRequested => false,
            _ => true,
        };
    }

    public ExtensionRuntimeAttestation Attest(string packageId)
    {
        lock (_gate)
        {
            _signals.TryGetValue(packageId, out var list);
            _violations.TryGetValue(packageId, out var violations);
            var signals = (list ?? new List<ExtensionRuntimeSignal>()).ToList();
            var denied = signals.Count(s => s.Kind == ExtensionRuntimeSignalKind.PolicyDenied);
            return new ExtensionRuntimeAttestation(packageId, signals.Count, violations, denied,
                WithinDeclaredBehavior: violations == 0, signals.TakeLast(20).ToList());
        }
    }


    public async Task<string?> ExportAsync(string packageId, string targetDirectory, CancellationToken ct = default)
    {
        try
        {
            var package = Get(packageId);
            if (package?.Manifest is null || !Directory.Exists(package.InstallRoot)) return null;

            var validation = await _validator.ValidateAsync(package.InstallRoot, package.Identity.Kind, package.Source, ct).ConfigureAwait(false);
            if (validation.Findings.Any(f => f.RuleId is "secret-content")) return null;

            var exportDir = Path.Combine(Path.GetFullPath(targetDirectory), Safe(packageId) + "-" + package.Version);
            CopyConfined(package.InstallRoot, exportDir);

            var exported = package.Manifest with
            {
                ContentHash = validation.Integrity.ContentHash,
                CreatedUtc = DateTimeOffset.UtcNow,
            };
            var json = System.Text.Json.JsonSerializer.Serialize(exported, new System.Text.Json.JsonSerializerOptions
            { WriteIndented = true, Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } });
            await File.WriteAllTextAsync(Path.Combine(exportDir, ExtensionPackageValidator.ManifestFileName), json, ct).ConfigureAwait(false);
            return exportDir;
        }
        catch { return null; }
    }


    public IReadOnlyList<ExtensionPackage> Packages()
    {
        lock (_gate) return _db.GetCollection<PackageRow>("packages").FindAll().Select(r => r.ToPackage()).ToList();
    }

    public ExtensionPackage? Get(string packageId)
    {
        if (string.IsNullOrWhiteSpace(packageId)) return null;
        lock (_gate)
            return _db.GetCollection<PackageRow>("packages").FindOne(p => p.PackageId == packageId)?.ToPackage();
    }

    private bool ActivateVersion(string packageId, string version)
    {
        var package = Get(packageId);
        if (package is null) return false;
        if (string.IsNullOrEmpty(version))
        {
            lock (_gate) _db.GetCollection<PackageRow>("packages").DeleteMany(p => p.PackageId == packageId);
            RaiseChanged();
            return true;
        }
        var versionDir = Path.Combine(PackagesDir(), Safe(packageId), version);
        if (!Directory.Exists(versionDir)) return false;
        ExtensionPackageVersion.TryParse(version, out var parsed);
        Upsert(package with
        {
            Version = parsed,
            State = ExtensionPackageState.Active,
            InstallRoot = versionDir,
            PreviousVersion = "",
        });
        return true;
    }

    private void Upsert(ExtensionPackage package)
    {
        lock (_gate) _db.GetCollection<PackageRow>("packages").Upsert(package.Identity.PackageId, PackageRow.From(package));
    }

    private string PackagesDir() => Path.Combine(_managedRoot, "packages");
    private string StagingDir() => Path.Combine(_managedRoot, "staging");
    private string QuarantineDir() => Path.Combine(_managedRoot, "quarantine");

    private void QuarantineDirectory(string stagingDir)
    {
        try
        {
            if (!Directory.Exists(stagingDir)) return;
            Directory.CreateDirectory(QuarantineDir());
            var target = Path.Combine(QuarantineDir(), Path.GetFileName(stagingDir));
            if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
            Directory.Move(stagingDir, target);
        }
        catch { try { Directory.Delete(stagingDir, recursive: true); } catch { } }
    }

    private static void CopyConfined(string sourceDir, string targetDir)
    {
        var sourceRoot = Path.GetFullPath(sourceDir);
        Directory.CreateDirectory(targetDir);
        foreach (var file in Directory.EnumerateFiles(sourceRoot, "*", SearchOption.AllDirectories))
        {
            var info = new FileInfo(file);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget is not null) continue;
            var rel = Path.GetRelativePath(sourceRoot, file);
            if (rel.Contains("..", StringComparison.Ordinal)) continue;
            var target = Path.Combine(targetDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    private static string Safe(string id)
    {
        var sb = new System.Text.StringBuilder(id.Length);
        foreach (var c in id) sb.Append(char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_');
        return sb.Length == 0 ? "package" : sb.ToString();
    }

    private static string Clip(string s, int max) => string.IsNullOrEmpty(s) ? "" : s.Length <= max ? s : s[..max];

    private void Publish(DomainEvent evt)
    {
        try { _bus?.Publish(evt with { Source = "ExtensionSupplyChain" }); } catch { }
    }

    private void RaiseChanged()
    {
        try { Changed?.Invoke(); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_gate) _db.Dispose();
    }


    private sealed class PackageRow
    {
        [BsonId] public string PackageId { get; set; } = "";
        public int Kind { get; set; }
        public string PublisherId { get; set; } = "";
        public string Version { get; set; } = "0.0.0";
        public int Source { get; set; }
        public int State { get; set; }
        public string ContentHash { get; set; } = "";
        public int SignatureStatus { get; set; }
        public string InstallRoot { get; set; } = "";
        public string PreviousVersion { get; set; } = "";
        public string CheckpointId { get; set; } = "";
        public DateTime RegisteredUtc { get; set; } = DateTime.UtcNow;
        public string ManifestJson { get; set; } = "";

        public static PackageRow From(ExtensionPackage p) => new()
        {
            PackageId = p.Identity.PackageId,
            Kind = (int)p.Identity.Kind,
            PublisherId = p.Identity.PublisherId,
            Version = p.Version.ToString(),
            Source = (int)p.Source,
            State = (int)p.State,
            ContentHash = p.ContentHash,
            SignatureStatus = (int)p.SignatureStatus,
            InstallRoot = p.InstallRoot,
            PreviousVersion = p.PreviousVersion,
            CheckpointId = p.CheckpointId,
            RegisteredUtc = p.RegisteredUtc.UtcDateTime,
            ManifestJson = p.Manifest is null ? "" : System.Text.Json.JsonSerializer.Serialize(p.Manifest,
                new System.Text.Json.JsonSerializerOptions { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } }),
        };

        public ExtensionPackage ToPackage()
        {
            ExtensionPackageManifest? manifest = null;
            try
            {
                if (!string.IsNullOrEmpty(ManifestJson))
                    manifest = System.Text.Json.JsonSerializer.Deserialize<ExtensionPackageManifest>(ManifestJson,
                        new System.Text.Json.JsonSerializerOptions
                        {
                            PropertyNameCaseInsensitive = true,
                            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
                        });
            }
            catch { }
            ExtensionPackageVersion.TryParse(Version, out var version);
            return new ExtensionPackage
            {
                Identity = new ExtensionPackageIdentity(PackageId, (ExtensionPackageKind)Kind, PublisherId),
                Version = version,
                Source = (ExtensionPackageSource)Source,
                State = (ExtensionPackageState)State,
                ContentHash = ContentHash,
                SignatureStatus = (ExtensionSignatureStatus)SignatureStatus,
                InstallRoot = InstallRoot,
                PreviousVersion = PreviousVersion,
                CheckpointId = CheckpointId,
                RegisteredUtc = new DateTimeOffset(DateTime.SpecifyKind(RegisteredUtc, DateTimeKind.Utc)),
                Manifest = manifest,
            };
        }
    }

    private sealed class RevocationRow
    {
        [BsonId] public ObjectId Id { get; set; } = ObjectId.NewObjectId();
        public int TargetKind { get; set; }
        public string Target { get; set; } = "";
        public string Reason { get; set; } = "";
        public DateTime RevokedUtc { get; set; } = DateTime.UtcNow;

        public static RevocationRow From(ExtensionRevocationRecord r) => new()
        { TargetKind = (int)r.TargetKind, Target = r.Target, Reason = r.Reason, RevokedUtc = r.RevokedUtc.UtcDateTime };

        public ExtensionRevocationRecord ToRecord() => new((ExtensionRevocationTargetKind)TargetKind, Target, Reason,
            new DateTimeOffset(DateTime.SpecifyKind(RevokedUtc, DateTimeKind.Utc)));
    }
}
