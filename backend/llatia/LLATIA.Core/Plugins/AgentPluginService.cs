
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Agents;
using LLATIA.Core.Artifacts;
using LLATIA.Core.Checkpoints;
using LLATIA.Core.Connectors;
using LLATIA.Core.Events;
using LLATIA.Core.Permissions;
using LLATIA.Core.Skills;

namespace LLATIA.Core.Plugins;

public sealed partial class AgentPluginService : IAgentPluginService
{
    private readonly string _managedDir;
    private readonly string _pluginSkillsRoot;
    private readonly string _trashDir;
    private readonly string _packagesDir;
    private readonly string _stagingDir;
    private readonly PluginRegistryStore _store;
    private readonly PluginLimits _limits;
    private readonly PluginEnterprisePolicy _enterprisePolicy;
    private readonly IPluginRuntimeSupervisor? _runtime;
    private readonly IPluginContributionPublisher _contributionPublisher;
    private readonly IPluginNetworkGrantManager _networkGrants;

    private readonly IAgentSkillService? _skills;
    private readonly ConnectorConfigStore? _connectors;
    private readonly IToolPermissionService? _permissions;
    private readonly ICheckpointService? _checkpoints;
    private readonly IAgentTaskService? _tasks;
    private readonly IArtifactStore? _artifacts;
    private readonly IDomainEventBus? _bus;
    private readonly string? _appVersion;
    private readonly Extensions.SupplyChain.IExtensionPreInstallValidator? _supplyChain;

    private readonly object _gate = new();
    private readonly Dictionary<string, AgentPlugin> _plugins = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _networkGrantGate = new();
    private readonly HashSet<string> _networkGrantIds = new(StringComparer.Ordinal);

    public bool Enabled { get; }
    public event Action? Changed;

    public AgentPluginService(
        string managedDir,
        string pluginSkillsRoot,
        PluginRegistryStore store,
        bool enabled = true,
        IAgentSkillService? skills = null,
        ConnectorConfigStore? connectors = null,
        IToolPermissionService? permissions = null,
        ICheckpointService? checkpoints = null,
        IAgentTaskService? tasks = null,
        IArtifactStore? artifacts = null,
        IDomainEventBus? bus = null,
        PluginLimits? limits = null,
        string? appVersion = null,
        Extensions.SupplyChain.IExtensionPreInstallValidator? supplyChain = null,
        PluginEnterprisePolicy? enterprisePolicy = null,
        IPluginRuntimeSupervisor? runtime = null,
        IPluginContributionPublisher? contributionPublisher = null,
        IPluginNetworkGrantManager? networkGrants = null)
    {
        _supplyChain = supplyChain;
        _managedDir = managedDir ?? throw new ArgumentNullException(nameof(managedDir));
        _pluginSkillsRoot = pluginSkillsRoot ?? throw new ArgumentNullException(nameof(pluginSkillsRoot));
        _trashDir = Path.Combine(_managedDir, ".trash");
        _packagesDir = Path.Combine(_managedDir, ".packages");
        _stagingDir = Path.Combine(_managedDir, ".staging");
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _limits = limits ?? PluginLimits.Default;
        _enterprisePolicy = enterprisePolicy ?? PluginEnterprisePolicy.Default;
        _runtime = runtime;
        _contributionPublisher = contributionPublisher ?? NullPluginContributionPublisher.Instance;
        _networkGrants = networkGrants ?? NullPluginNetworkGrantManager.Instance;
        Enabled = enabled;
        _skills = skills; _connectors = connectors; _permissions = permissions;
        _checkpoints = checkpoints; _tasks = tasks; _artifacts = artifacts; _bus = bus; _appVersion = appVersion;

        try
        {
            Directory.CreateDirectory(_managedDir);
            Directory.CreateDirectory(_packagesDir);
            Directory.CreateDirectory(_stagingDir);
            Directory.CreateDirectory(_pluginSkillsRoot);
        }
        catch { }
        Refresh();
    }

    public IReadOnlyList<AgentPlugin> Plugins
    {
        get { lock (_gate) return _plugins.Values.OrderByDescending(p => p.InstalledUtc).ToArray(); }
    }

    public AgentPlugin? Get(AgentPluginId id) { lock (_gate) return _plugins.TryGetValue(id.Value, out var p) ? p : null; }

    public IReadOnlyList<AgentPluginAuditEntry> RecentAudit(int max = 100) => _store.Audit(max);

    public void Refresh()
    {
        try
        {
            var rebuilt = new Dictionary<string, AgentPlugin>(StringComparer.OrdinalIgnoreCase);
            var indexById = _store.Entries().ToDictionary(e => e.Id, StringComparer.OrdinalIgnoreCase);

            if (Directory.Exists(_managedDir))
            {
                var candidates = new Dictionary<string, (string Path, PluginIndexEntry? Index)>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in indexById.Values)
                {
                    var configured = string.IsNullOrWhiteSpace(entry.ManagedPath)
                        ? Path.Combine(_managedDir, entry.Id)
                        : entry.ManagedPath;
                    try
                    {
                        var full = Path.GetFullPath(configured);
                        if (IsUnder(_managedDir, full) && Directory.Exists(full))
                        {
                            candidates[full] = (full, entry);
                        }
                    }
                    catch { }
                }
                foreach (var legacy in Directory.EnumerateDirectories(_managedDir))
                {
                    if (Path.GetFileName(legacy).StartsWith(".", StringComparison.Ordinal)) continue;
                    var full = Path.GetFullPath(legacy);
                    if (!candidates.ContainsKey(full)) candidates[full] = (full, null);
                }

                foreach (var candidate in candidates.Values)
                {
                    var dir = candidate.Path;
                    var outcome = PluginValidator.Validate(dir, _limits, _enterprisePolicy);
                    if (outcome.Manifest is null) continue;
                    var m = outcome.Manifest;
                    var idx = candidate.Index ?? (indexById.TryGetValue(m.Id.Value, out var e) ? e : null);
                    var enabled = idx?.Enabled ?? false;
                    var fingerprint = PluginPermissionSet.Fingerprint(m);
                    var digest = outcome.Result.PackageDigestSha256 ?? m.Checksum ?? string.Empty;
                    var packageDrift = idx is not null
                        && !string.IsNullOrWhiteSpace(idx.ApprovedPackageDigestSha256)
                        && !string.Equals(idx.ApprovedPackageDigestSha256, digest, StringComparison.Ordinal);
                    var authorizationDrift = idx is not null
                        && (!string.Equals(idx.ApprovedPermissionFingerprint, fingerprint, StringComparison.Ordinal)
                            || !string.Equals(idx.ApprovedPackageDigestSha256, digest, StringComparison.Ordinal));

                    var plugin = new AgentPlugin
                    {
                        Id = m.Id,
                        Manifest = m,
                        Source = new AgentPluginSource(idx?.SourceKind ?? AgentPluginSourceKind.LocalFolder, idx?.SourceLocation ?? dir),
                        InstallPath = dir,
                        Signature = outcome.Result.Signature,
                        Checksum = m.Checksum,
                        InstalledUtc = idx?.InstalledUtc ?? DateTimeOffset.UtcNow,
                        UpdatedUtc = DateTimeOffset.UtcNow,
                        Enabled = enabled && outcome.Result.Valid,
                        ContributedSkillIds = m.Skills.Select(s => s.SkillId).ToArray(),
                        ContributedConnectorIds = m.Connectors.Select(c => c.ConnectorId).ToArray(),
                        ValidationWarnings = AppendAppVersionWarning(m, outcome.Result.Warnings),
                        ValidationError = !outcome.Result.Valid ? string.Join("; ", outcome.Result.Errors)
                            : packageDrift ? "Installed package digest changed after authorization." : null,
                        PermissionFingerprint = fingerprint,
                        ApprovedPermissionFingerprint = idx?.ApprovedPermissionFingerprint ?? "",
                        ApprovedPackageDigestSha256 = idx?.ApprovedPackageDigestSha256 ?? "",
                        RequiresReauthorization = authorizationDrift,
                        QuarantineReason = packageDrift
                            ? "Installed package integrity changed."
                            : idx?.QuarantineReason,
                        RollbackVersion = string.IsNullOrWhiteSpace(idx?.RollbackVersion)
                            ? null
                            : AgentPluginVersion.Parse(idx.RollbackVersion),
                    };
                    plugin.Status = packageDrift || idx?.Quarantined == true ? AgentPluginStatus.Quarantined
                                  : !outcome.Result.Valid ? AgentPluginStatus.Invalid
                                  : plugin.RequiresReauthorization ? AgentPluginStatus.PendingAuthorization
                                  : plugin.Enabled ? AgentPluginStatus.Enabled : AgentPluginStatus.Disabled;
                    if (packageDrift || idx?.Quarantined == true) plugin.Enabled = false;
                    rebuilt[m.Id.Value] = plugin;
                    Publish(new PluginDiscoveredEvent(m.Id.Value, outcome.Result.SkillCount, outcome.Result.ConnectorCount));
                }
            }

            lock (_gate) { _plugins.Clear(); foreach (var kv in rebuilt) _plugins[kv.Key] = kv.Value; }

            ReconcileNetworkGrants();

            MaterializeSkills();
            ReconcileConnectors();
            ReconcileUiContributions();
        }
        catch {                                          }
        RaiseChanged();
    }

    public AgentPluginValidationResult ValidatePackage(string sourcePath) =>
        PluginValidator.Validate(sourcePath, _limits, _enterprisePolicy).Result;

    public AgentPluginPermissionPreview PreviewPermissions(string sourcePath)
    {
        var outcome = PluginValidator.Validate(sourcePath, _limits, _enterprisePolicy);
        return BuildPreview(outcome.Manifest, outcome.Result.Signature);
    }

    public AgentPluginPermissionPreview PreviewPermissions(AgentPluginId id)
    {
        var p = Get(id);
        return p is null ? new AgentPluginPermissionPreview() : BuildPreview(p.Manifest, p.Signature);
    }

    private AgentPluginPermissionPreview BuildPreview(AgentPluginManifest? m, AgentPluginSignatureStatus sig)
    {
        if (m is null) return new AgentPluginPermissionPreview();
        var unsigned = sig is AgentPluginSignatureStatus.Unsigned
            or AgentPluginSignatureStatus.SignatureUnsupported
            or AgentPluginSignatureStatus.RequiredMissing;
        var sensitive = HasSensitiveCapabilities(m);
        var organizationTrusted = sig == AgentPluginSignatureStatus.SignatureValid
                                  && _enterprisePolicy.PolicyLoaded
                                  && _enterprisePolicy.RequirePublisherAllowlist
                                  && m.Publisher is not null
                                  && _enterprisePolicy.IsPublisherAllowed(m.Publisher);
        var requiresApproval = m.Kind == AgentPluginKind.Code
                               || sensitive
                               || !organizationTrusted
                               || m.RequiredPermissions.Count > 0;
        var preview = new AgentPluginPermissionPreview
        {
            Requirements = m.RequiredPermissions,
            Capabilities = m.Capabilities,
            UnsignedNeedsApproval = unsigned,
            RequiresApproval = requiresApproval,
            Publisher = m.Publisher?.DisplayName ?? "Unknown publisher",
            SignatureSummary = sig == AgentPluginSignatureStatus.SignatureValid
                ? "Cryptographically valid signature and certificate fingerprint"
                : sig.ToString(),
            OrganizationTrusted = organizationTrusted,
            OrganizationTrustSummary = organizationTrusted
                ? "Publisher and certificate are allowed by the loaded organization policy."
                : sig == AgentPluginSignatureStatus.SignatureValid
                    ? "Signature is valid, but this publisher is not organization-trusted by an enforced allowlist."
                    : "Publisher is not organization-trusted.",
            SbomSummary = string.IsNullOrWhiteSpace(m.SbomPath) ? "Not supplied" : m.SbomPath,
            LicenseSummary = m.License is null ? "Not supplied" : $"{m.License.Expression} · {m.License.FilePath}",
        };
        Publish(new PluginPermissionPreviewedEvent(m.Id.Value, m.RequiredPermissions.Count, preview.RequiresApproval));
        return preview;
    }

    public async Task<AgentPluginInstallResult> InstallAsync(AgentPluginInstallRequest request, CancellationToken cancellationToken = default)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.SourcePath))
            return AgentPluginInstallResult.Fail("No source path supplied.");

        var task = StartTask("Install plugin", request.CorrelationId);
        string? staging = null;
        try
        {
            if (_supplyChain is not null)
            {
                var sc = await _supplyChain.ValidateDirectoryAsync(request.SourcePath,
                    Extensions.SupplyChain.ExtensionPackageKind.Plugin,
                    Extensions.SupplyChain.ExtensionPackageSource.LocalImported, cancellationToken).ConfigureAwait(false);
                if (!sc.Valid)
                {
                    var why = "supply-chain validation failed: "
                        + (sc.Findings.FirstOrDefault(f => f.Severity == Extensions.SupplyChain.ExtensionFindingSeverity.Error)?.RuleId ?? "invalid");
                    Audit("(unknown)", "install", "rejected", why);
                    FailTask(task, why);
                    return AgentPluginInstallResult.Fail(why);
                }
            }

            var outcome = PluginValidator.Validate(request.SourcePath, _limits, _enterprisePolicy);
            if (outcome.Manifest is null || !outcome.Result.Valid)
            {
                var reason = outcome.Manifest is null ? (outcome.Result.Errors.FirstOrDefault() ?? "invalid package")
                                                      : string.Join("; ", outcome.Result.Errors);
                Publish(new PluginValidationFailedEvent(outcome.Manifest?.Id.Value ?? "(unknown)", Clip(reason, 160)));
                Audit("(unknown)", "install", "rejected", reason);
                FailTask(task, "Plugin invalid: " + reason);
                return AgentPluginInstallResult.Fail(reason, outcome.Result);
            }
            var m = outcome.Manifest;
            Publish(new PluginValidatedEvent(m.Id.Value, true, outcome.Result.Warnings.Count));
            var previous = Get(m.Id);
            var permissionDiff = PluginPermissionSet.Diff(previous?.Manifest, m);
            var downgrade = previous is not null && m.Version.CompareTo(previous.Manifest.Version) < 0;
            var permissionFingerprint = PluginPermissionSet.Fingerprint(m);
            var packageDigest = outcome.Result.PackageDigestSha256 ?? string.Empty;
            if (string.IsNullOrWhiteSpace(packageDigest))
            {
                return AgentPluginInstallResult.Fail("Package digest could not be computed.", outcome.Result);
            }
            var sensitive = HasSensitiveCapabilities(m);
            var trustedContentPolicy = m.Kind == AgentPluginKind.Content
                                       && outcome.Result.Signature == AgentPluginSignatureStatus.SignatureValid
                                       && _enterprisePolicy.PolicyLoaded
                                       && _enterprisePolicy.RequirePublisherAllowlist
                                       && m.Publisher is not null
                                       && _enterprisePolicy.IsPublisherAllowed(m.Publisher)
                                       && !sensitive;
            var mandatoryApproval = !trustedContentPolicy
                                    || permissionDiff.RequiresReauthorization
                                    || downgrade;

            if ((mandatoryApproval || request.RequireApproval) && _permissions is null)
            {
                Audit(m.Id.Value, "install", "rejected", "required approval service unavailable");
                return AgentPluginInstallResult.Fail("Required plugin approval service is unavailable.", outcome.Result);
            }
            if ((mandatoryApproval || request.RequireApproval) && !await PermitAsync(ToolPermissionCategory.FileWrite, "plugin_install",
                    $"Install plugin '{m.Id}'", "plugin", m.DisplayName.Length > 0 ? m.DisplayName : m.Name, ToolRiskLevel.High,
                    BuildInstallApprovalReason(m, permissionDiff, downgrade, packageDigest, permissionFingerprint), request.CorrelationId, cancellationToken).ConfigureAwait(false))
            {
                Audit(m.Id.Value, "install", "denied", "permission denied");
                FailTask(task, "Install denied by permission policy.");
                return AgentPluginInstallResult.Fail("Install denied by permission policy.", outcome.Result);
            }

            staging = Path.Combine(_stagingDir, $"{m.Id.Value}-{Guid.NewGuid():N}");
            if (!SafeCopyDir(request.SourcePath, staging, out var stagingError))
            {
                Audit(m.Id.Value, "install", "failed", stagingError);
                return AgentPluginInstallResult.Fail("Private staging copy failed.", outcome.Result);
            }
            var staged = PluginValidator.Validate(staging, _limits, _enterprisePolicy);
            var stagedDigest = staged.Result.PackageDigestSha256 ?? string.Empty;
            var stagedFingerprint = staged.Manifest is null ? string.Empty : PluginPermissionSet.Fingerprint(staged.Manifest);
            if (!staged.Result.Valid || staged.Manifest is null
                || !staged.Manifest.Id.Equals(m.Id)
                || !string.Equals(staged.Manifest.Version.ToString(), m.Version.ToString(), StringComparison.Ordinal)
                || !string.Equals(stagedDigest, packageDigest, StringComparison.Ordinal)
                || !string.Equals(stagedFingerprint, permissionFingerprint, StringComparison.Ordinal))
            {
                TryDeleteDir(staging);
                Audit(m.Id.Value, "install", "rejected", "staged package differs from approved source");
                return AgentPluginInstallResult.Fail("Staged package digest or permissions differ from the approved package.", staged.Result);
            }

            var versionDirectory = SafePathToken(m.Version.ToString());
            var dest = Path.Combine(_packagesDir, m.Id.Value, $"{versionDirectory}-{packageDigest[..16].ToLowerInvariant()}");
            var isUpdate = previous is not null;
            var previousIndex = _store.Get(m.Id.Value);
            string? rollbackPath = null;

            var cp = _checkpoints?.Create(new CheckpointRequest
            {
                Scope = CheckpointScope.Other,
                Kind = CheckpointKind.Other,
                Target = CheckpointTarget.For("plugin", m.Id.Value, m.Id.Value),
                Source = "Plugins",
                Description = $"Before installing plugin '{m.Id}'",
                CorrelationId = request.CorrelationId,
                Rollback = async _ =>
                {
                    TryDeleteDir(dest);
                    if (rollbackPath is not null && previous is not null && Directory.Exists(rollbackPath))
                    {
                        if (!TryMoveManagedDirectory(rollbackPath, previous.InstallPath, out var restoreError))
                            return RollbackResult.Fail("Retained plugin package could not be restored safely.");
                    }
                    if (previousIndex is null) _store.Remove(m.Id.Value);
                    else _store.Upsert(previousIndex);
                    Refresh();
                    await Task.CompletedTask;
                    return RollbackResult.Ok("Plugin install reverted.");
                }
            });

            if (Directory.Exists(dest))
            {
                var existingDestination = PluginValidator.Validate(dest, _limits, _enterprisePolicy);
                if (!existingDestination.Result.Valid
                    || !string.Equals(existingDestination.Result.PackageDigestSha256, packageDigest, StringComparison.Ordinal))
                {
                    TryDeleteDir(staging);
                    return AgentPluginInstallResult.Fail("Digest-addressed destination already exists with different contents.", staged.Result);
                }
                TryDeleteDir(staging);
            }
            else
            {
                if (!TryMoveManagedDirectory(staging, dest, out var activationError))
                    return AgentPluginInstallResult.Fail("Atomic package activation failed: " + activationError, staged.Result);
                MarkPackageReadOnly(dest);
            }

            if (isUpdate && previous is not null
                && !string.Equals(Path.GetFullPath(previous.InstallPath), Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase))
            {
                rollbackPath = MoveToRollback(previous.InstallPath, m.Id.Value, previous.Manifest.Version.ToString());
            }
            if (rollbackPath is not null
                && previousIndex?.RollbackPath is { Length: > 0 } olderRollback
                && !string.Equals(olderRollback, rollbackPath, StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteDir(olderRollback);
            }
            var retainedRollbackPath = rollbackPath ?? previousIndex?.RollbackPath;
            var retainedRollbackVersion = rollbackPath is not null
                ? previous?.Manifest.Version.ToString()
                : previousIndex?.RollbackVersion;
            _store.Upsert(new PluginIndexEntry(m.Id.Value, false, request.Kind, request.SourcePath)
            {
                ApprovedPermissionFingerprint = permissionFingerprint,
                ApprovedPackageDigestSha256 = packageDigest,
                ManagedPath = dest,
                RollbackPath = retainedRollbackPath,
                RollbackVersion = retainedRollbackVersion,
            });
            Refresh();
            var artId = WriteSummaryArtifact(m, outcome.Result, isUpdate ? "update" : "install", task);
            Publish(new PluginInstalledEvent(m.Id.Value, m.Version.ToString()));
            Audit(m.Id.Value, isUpdate ? "update" : "install", "ok", $"{outcome.Result.SkillCount} skill(s), {outcome.Result.ConnectorCount} connector(s)");

            if (request.EnableAfterInstall
                && !await EnableAsync(m.Id, cancellationToken).ConfigureAwait(false))
            {
                Audit(m.Id.Value, "enable_after_install", "failed", "package retained disabled");
            }

            CompleteTask(task, $"Installed '{m.Id}' v{m.Version}");
            var plugin = Get(m.Id);
            return new AgentPluginInstallResult
            {
                Success = true, PluginId = m.Id, Status = plugin?.Status ?? AgentPluginStatus.Installed,
                Validation = outcome.Result, CheckpointId = cp?.Id.ToString(), ArtifactId = artId,
                PermissionDiff = permissionDiff,
                RequiresReauthorization = plugin?.RequiresReauthorization ?? permissionDiff.RequiresReauthorization,
                RollbackAvailable = retainedRollbackPath is not null,
            };
        }
        catch (Exception ex)
        {
            FailTask(task, "Install error.");
            return AgentPluginInstallResult.Fail("Install error: " + Clip(SecretRedactor.Redact(ex.Message), 160));
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(staging)) TryDeleteDir(staging);
        }
    }

    public async Task<AgentPluginInstallResult> UpdateAsync(AgentPluginId id, string sourcePath, CancellationToken cancellationToken = default)
    {
        var existing = Get(id);
        if (existing is null) return AgentPluginInstallResult.Fail("Plugin is not installed.");
        var wasEnabled = existing.Enabled;

        var outcome = PluginValidator.Validate(sourcePath, _limits, _enterprisePolicy);
        if (outcome.Manifest is null || !outcome.Result.Valid)
            return AgentPluginInstallResult.Fail("New package is invalid.", outcome.Result);
        if (!outcome.Manifest.Id.Equals(id))
            return AgentPluginInstallResult.Fail("New package id does not match the installed plugin.");

        var permissionDiff = PluginPermissionSet.Diff(existing.Manifest, outcome.Manifest);
        var downgrade = outcome.Manifest.Version.CompareTo(existing.Manifest.Version) < 0;
        if ((permissionDiff.RequiresReauthorization || downgrade)
            && !await PermitAsync(
                ToolPermissionCategory.Process,
                downgrade ? "plugin_downgrade" : "plugin_permission_increase",
                downgrade ? $"Downgrade plugin '{id}'" : $"Authorize added permissions for '{id}'",
                "plugin",
                outcome.Manifest.DisplayName.Length > 0 ? outcome.Manifest.DisplayName : outcome.Manifest.Name,
                ToolRiskLevel.High,
                BuildInstallApprovalReason(
                    outcome.Manifest,
                    permissionDiff,
                    downgrade,
                    outcome.Result.PackageDigestSha256,
                    PluginPermissionSet.Fingerprint(outcome.Manifest)),
                null,
                cancellationToken).ConfigureAwait(false))
        {
            return AgentPluginInstallResult.Fail(
                downgrade ? "Plugin downgrade was denied." : "Plugin permission increase was denied.",
                outcome.Result);
        }

        if (wasEnabled) await DisableAsync(id, cancellationToken).ConfigureAwait(false);
        var result = await InstallAsync(new AgentPluginInstallRequest
        { SourcePath = sourcePath, Kind = AgentPluginSourceKind.LocalFolder, RequireApproval = true, EnableAfterInstall = wasEnabled }, cancellationToken).ConfigureAwait(false);
        return result;
    }

    public async Task<bool> EnableAsync(AgentPluginId id, CancellationToken cancellationToken = default)
    {
        var p = Get(id);
        if (p is null || !p.IsValid) return false;
        if (p.Enabled) return true;

        var candidateFingerprint = PluginPermissionSet.Fingerprint(p.Manifest);
        var candidateDigest = p.Checksum ?? string.Empty;
        if (candidateDigest.Length != 64 || candidateDigest.Any(character => !Uri.IsHexDigit(character)))
        {
            Audit(p.Id.Value, "enable", "rejected", "managed package digest unavailable");
            return false;
        }
        var previousApprovedFingerprint = p.ApprovedPermissionFingerprint;
        var previousApprovedDigest = p.ApprovedPackageDigestSha256;
        var authorizationPromoted = p.RequiresReauthorization;

        if (p.RequiresReauthorization
            && !await PermitAsync(
                ToolPermissionCategory.Process,
                "plugin_reauthorize",
                $"Authorize changed permissions for '{p.Id}'",
                "plugin",
                p.Manifest.DisplayName.Length > 0 ? p.Manifest.DisplayName : p.Manifest.Name,
                ToolRiskLevel.High,
                BuildInstallApprovalReason(
                    p.Manifest,
                    new AgentPluginPermissionDiff { Added = ["Permission fingerprint changed since the previous approval"] },
                    downgrade: false,
                    candidateDigest,
                    candidateFingerprint),
                null,
                cancellationToken).ConfigureAwait(false))
        {
            Audit(p.Id.Value, "reauthorize", "denied");
            return false;
        }

        if (!authorizationPromoted
            && (!string.Equals(previousApprovedFingerprint, candidateFingerprint, StringComparison.Ordinal)
                || !string.Equals(previousApprovedDigest, candidateDigest, StringComparison.Ordinal)))
        {
            Audit(p.Id.Value, "enable", "rejected", "authorization binding mismatch");
            return false;
        }

        var preview = BuildPreview(p.Manifest, p.Signature);
        if (preview.RequiresApproval && !await PermitAsync(EnableCategory(p.Manifest), "plugin_enable",
                $"Enable plugin '{p.Id}'", "plugin", p.Manifest.DisplayName.Length > 0 ? p.Manifest.DisplayName : p.Manifest.Name,
                EnableRisk(p.Manifest), "Enable a plugin's contributed skills/connectors", null, cancellationToken).ConfigureAwait(false))
        {
            Audit(p.Id.Value, "enable", "denied", "permission denied");
            return false;
        }

        var task = StartTask("Enable plugin", null);
        _checkpoints?.Create(new CheckpointRequest
        {
            Scope = CheckpointScope.Other, Kind = CheckpointKind.Other,
            Target = CheckpointTarget.For("plugin", p.Id.Value, p.Id.Value), Source = "Plugins",
            Description = $"Before enabling plugin '{p.Id}'",
            Rollback = async _ => { await DisableAsync(id).ConfigureAwait(false); return RollbackResult.Ok("Plugin disabled."); }
        });

        if (authorizationPromoted)
        {
            _store.SetAuthorization(p.Id.Value, candidateFingerprint, candidateDigest);
            p.ApprovedPermissionFingerprint = candidateFingerprint;
            p.ApprovedPackageDigestSha256 = candidateDigest;
            p.RequiresReauthorization = false;
        }
        p.PermissionFingerprint = candidateFingerprint;

        try
        {
            ReplaceNetworkGrant(p);
        }
        catch (Exception exception)
        {
            RestorePreviousAuthorization();
            Audit(p.Id.Value, "network_grant", "failed", exception.GetType().Name);
            FailTask(task, "Plugin network authorization could not be activated.");
            return false;
        }
        if (p.Manifest.Kind == AgentPluginKind.Code)
        {
            if (_runtime is null)
            {
                RestorePreviousAuthorization();
                Audit(p.Id.Value, "runtime_start", "failed", "isolated runtime unavailable");
                FailTask(task, "The isolated plugin runtime is unavailable.");
                return false;
            }
            try
            {
                var descriptor = await _runtime.StartAsync(p, cancellationToken).ConfigureAwait(false);
                EnsureRuntimeDescriptorMatchesManifest(p.Manifest, descriptor);
                p.RuntimeReady = true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                RestorePreviousAuthorization();
                FailTask(task, "Plugin enable was cancelled.");
                return false;
            }
            catch (Exception ex)
            {
                await QuarantineRuntimeFailureAsync(p, ex.GetType().Name, cancellationToken).ConfigureAwait(false);
                RestorePreviousAuthorization();
                FailTask(task, "Plugin initialization failed and the plugin was quarantined.");
                return false;
            }
        }

        _store.SetEnabled(p.Id.Value, true);
        lock (_gate) { p.Enabled = true; p.Status = AgentPluginStatus.Enabled; }
        MaterializeSkills();
        ImportConnectors(p);
        PublishUiContributions(p);
        Publish(new PluginEnabledEvent(p.Id.Value, p.Manifest.Skills.Count, p.Manifest.Connectors.Count));
        Audit(p.Id.Value, "enable", "ok");
        CompleteTask(task, $"Enabled '{p.Id}'");
        RaiseChanged();
        return true;

        void RestorePreviousAuthorization()
        {
            RemoveNetworkGrant(p.Id);
            if (!authorizationPromoted) return;
            _store.SetAuthorization(p.Id.Value, previousApprovedFingerprint, previousApprovedDigest);
            p.ApprovedPermissionFingerprint = previousApprovedFingerprint;
            p.ApprovedPackageDigestSha256 = previousApprovedDigest;
            p.RequiresReauthorization = true;
            p.Enabled = false;
            p.RuntimeReady = false;
        }
    }

    public async Task<bool> DisableAsync(AgentPluginId id, CancellationToken cancellationToken = default)
    {
        var p = Get(id);
        if (p is null) return false;
        if (_runtime is not null)
        {
            try { await _runtime.StopAsync(id, cancellationToken).ConfigureAwait(false); } catch { }
        }
        p.RuntimeReady = false;
        _store.SetEnabled(p.Id.Value, false);
        RemoveNetworkGrant(p.Id);
        lock (_gate) { p.Enabled = false; if (p.Status == AgentPluginStatus.Enabled) p.Status = AgentPluginStatus.Disabled; }
        MaterializeSkills();
        RemoveConnectors(p);
        _contributionPublisher.Remove(p.Id);
        Publish(new PluginDisabledEvent(p.Id.Value));
        Audit(p.Id.Value, "disable", "ok");
        RaiseChanged();
        await Task.CompletedTask;
        return true;
    }

    public async Task<bool> UninstallAsync(AgentPluginId id, CancellationToken cancellationToken = default)
    {
        var p = Get(id);
        if (p is null) return false;
        var task = StartTask("Uninstall plugin", null);
        try
        {
            if (p.Enabled) await DisableAsync(id, cancellationToken).ConfigureAwait(false);

            var dir = p.InstallPath;
            var previousIndex = _store.Get(p.Id.Value);
            var backup = MoveToTrash(dir, p.Id.Value);
            if (backup is null)
            {
                const string reason = "Installed package path is outside the validated managed boundary or contains a reparse point.";
                _store.SetQuarantine(p.Id.Value, true, reason);
                p.Enabled = false;
                p.Status = AgentPluginStatus.Quarantined;
                p.QuarantineReason = reason;
                Audit(p.Id.Value, "uninstall", "rejected", reason);
                FailTask(task, "Uninstall stopped at the managed filesystem boundary.");
                RaiseChanged();
                return false;
            }
            _checkpoints?.Create(new CheckpointRequest
            {
                Scope = CheckpointScope.Other, Kind = CheckpointKind.Other,
                Target = CheckpointTarget.For("plugin", p.Id.Value, p.Id.Value), Source = "Plugins",
                Description = $"Before uninstalling plugin '{p.Id}'",
                Rollback = async _ =>
                {
                    if (Directory.Exists(backup)
                        && TryMoveManagedDirectory(backup, dir, out var restoreError))
                    {
                        if (previousIndex is not null) _store.Upsert(previousIndex with { Enabled = false });
                        Refresh();
                        await Task.CompletedTask;
                        return RollbackResult.Ok("Plugin restored.");
                    }
                    await Task.CompletedTask;
                    return RollbackResult.Fail("Plugin backup could not be restored safely.");
                }
            });

            _store.Remove(p.Id.Value);
            RemoveNetworkGrant(p.Id);
            lock (_gate) _plugins.Remove(p.Id.Value);
            MaterializeSkills();
            RemoveConnectors(p);
            _contributionPublisher.Remove(p.Id);
            Publish(new PluginUninstalledEvent(p.Id.Value));
            Audit(p.Id.Value, "uninstall", "ok");
            CompleteTask(task, $"Uninstalled '{p.Id}'");
            RaiseChanged();
            return true;
        }
        catch
        {
            FailTask(task, "Uninstall error.");
            return false;
        }
    }

    private void MaterializeSkills()
    {
        try
        {
            if (Directory.Exists(_pluginSkillsRoot))
                foreach (var d in Directory.EnumerateDirectories(_pluginSkillsRoot)) TryDeleteDir(d);
            else
                Directory.CreateDirectory(_pluginSkillsRoot);

            AgentPlugin[] enabled;
            lock (_gate) enabled = _plugins.Values.Where(p => p.Enabled && p.IsValid).ToArray();
            foreach (var p in enabled)
            {
                foreach (var s in p.Manifest.Skills)
                {
                    var mdPath = Path.Combine(p.InstallPath, s.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                    var srcDir = Path.GetDirectoryName(mdPath);
                    if (srcDir is null || !Directory.Exists(srcDir)) continue;
                    var destName = p.Id.Value + "." + Path.GetFileName(srcDir);
                    SafeCopyDir(srcDir, Path.Combine(_pluginSkillsRoot, destName), out _);
                }
            }
        }
        catch { }
        try { _skills?.Rescan(); } catch { }
    }

    private void ImportConnectors(AgentPlugin p)
    {
        if (_connectors is null || p.Manifest.Connectors.Count == 0) return;
        try
        {
            var contents = new List<string>();
            foreach (var c in p.Manifest.Connectors)
            {
                var path = Path.Combine(p.InstallPath, c.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(path)) { try { contents.Add(File.ReadAllText(path)); } catch { } }
            }
            if (contents.Count > 0) _connectors.ImportPluginConnectors(p.Id.Value, contents);
        }
        catch { }
    }

    private void RemoveConnectors(AgentPlugin p) { try { _connectors?.RemovePluginConnectors(p.Id.Value); } catch { } }

    private void ReconcileConnectors()
    {
        if (_connectors is null) return;
        AgentPlugin[] all;
        lock (_gate) all = _plugins.Values.ToArray();
        foreach (var p in all)
        {
            if (p.Enabled && p.IsValid) ImportConnectors(p);
            else RemoveConnectors(p);
        }
    }

    private IReadOnlyList<string> AppendAppVersionWarning(AgentPluginManifest m, IReadOnlyList<string> warnings)
    {
        if (string.IsNullOrWhiteSpace(m.MinAppVersion) || string.IsNullOrWhiteSpace(_appVersion)) return warnings;
        var need = AgentPluginVersion.Parse(m.MinAppVersion);
        var have = AgentPluginVersion.Parse(_appVersion);
        if (!have.AtLeast(need))
            return warnings.Concat(new[] { $"Plugin requests app >= {need}; current app is {have}." }).ToArray();
        return warnings;
    }

    private async Task<bool> PermitAsync(ToolPermissionCategory cat, string action, string title, string resKind, string resDisplay,
        ToolRiskLevel risk, string reason, string? correlationId, CancellationToken ct)
    {
        if (_permissions is null) return false;
        try
        {
            var verdict = await _permissions.EvaluateAsync(ToolPermissionRequest.Create(
                cat, action, title, resKind, SecretRedactor.Redact(resDisplay), risk, reason, correlationId: correlationId), ct).ConfigureAwait(false);
            return verdict.IsAllowed;
        }
        catch { return false; }
    }

    private static ToolPermissionCategory EnableCategory(AgentPluginManifest m)
        => m.Capabilities.HasFlag(AgentPluginCapability.Connectors) || m.Capabilities.HasFlag(AgentPluginCapability.Mcp) ? ToolPermissionCategory.ConnectorAction
         : m.Capabilities.HasFlag(AgentPluginCapability.ProcessCli) ? ToolPermissionCategory.Process
         : ToolPermissionCategory.FileRead;

    private static ToolRiskLevel EnableRisk(AgentPluginManifest m)
        => m.Capabilities.HasFlag(AgentPluginCapability.Connectors) || m.Capabilities.HasFlag(AgentPluginCapability.Mcp) || m.Capabilities.HasFlag(AgentPluginCapability.ProcessCli)
            ? ToolRiskLevel.High : ToolRiskLevel.Medium;

    private AgentTaskId? StartTask(string title, string? correlation)
    {
        if (_tasks is null) return null;
        try { var s = _tasks.CreateTask(AgentTaskKind.Diagnostic, title, "Plugins", correlation); _tasks.Start(s.Id, title); return s.Id; }
        catch { return null; }
    }
    private void CompleteTask(AgentTaskId? id, string msg) { if (_tasks is not null && id is { } t) try { _tasks.Complete(t, msg); } catch { } }
    private void FailTask(AgentTaskId? id, string msg) { if (_tasks is not null && id is { } t) try { _tasks.Fail(t, msg); } catch { } }

    private string? WriteSummaryArtifact(AgentPluginManifest m, AgentPluginValidationResult v, string action, AgentTaskId? task)
    {
        if (_artifacts is null) return null;
        try
        {
            var content =
                $"# Plugin {action}: {m.Id}\n" +
                $"version: {m.Version}\nauthor: {m.Author}\nsignature: {v.Signature}\n" +
                $"capabilities: {m.Capabilities}\n" +
                $"skills: {v.SkillCount} · connectors: {v.ConnectorCount} · prompts: {v.PromptCount} · assets: {v.AssetCount}\n" +
                $"files: {v.FileCount} · bytes: {v.TotalBytes}\n" +
                (v.Warnings.Count > 0 ? "warnings:\n" + string.Join("\n", v.Warnings.Select(w => "- " + w)) + "\n" : "") +
                "(content-free summary; no secrets stored)";
            var rec = _artifacts.CreateText(ArtifactKind.DiagnosticSnapshot, $"Plugin {action}: {m.Id}", content,
                new ArtifactSource(ArtifactSourceType.Manual, task?.ToString()), taskId: task?.ToString(),
                description: "Local plugin " + action + " summary (counts only).", tags: new[] { "plugin", action });
            return rec?.Id;
        }
        catch { return null; }
    }

    private void Audit(string pluginId, string action, string outcome, string? note = null)
        => _store.AppendAudit(new AgentPluginAuditEntry(pluginId, action, outcome, note is null ? null : Clip(SecretRedactor.Redact(note), 160)));

    private void Publish(IDomainEvent evt) { try { _bus?.Publish(evt); } catch { } }
    private void RaiseChanged() { try { Changed?.Invoke(); } catch { } }

    private bool SafeCopyDir(string src, string dest, out string? error)
    {
        error = null;
        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(src));
            PluginPackageSignatureVerifier.EnsureNoReparseAncestorChain(root);
            var rootInfo = new DirectoryInfo(root);
            if (!rootInfo.Exists) { error = "source missing"; return false; }
            if ((rootInfo.Attributes & FileAttributes.ReparsePoint) != 0 || rootInfo.LinkTarget is not null)
            {
                error = "source root is a link or reparse point";
                return false;
            }
            if (!PrepareManagedCopyDestination(dest, out error)) return false;
            var pending = new Stack<string>();
            var copiedFiles = 0;
            var copiedDirectories = 0;
            long copiedBytes = 0;
            pending.Push(root);
            while (pending.Count > 0)
            {
                var current = pending.Pop();
                foreach (var entry in Directory.EnumerateFileSystemEntries(current, "*", SearchOption.TopDirectoryOnly))
                {
                    var full = Path.GetFullPath(entry);
                    if (!IsUnder(root, full)) throw new InvalidDataException("Package entry escapes its root.");
                    var attributes = File.GetAttributes(full);
                    var rel = Path.GetRelativePath(root, full);
                    var segments = rel.Split(
                        new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                        StringSplitOptions.RemoveEmptyEntries);
                    if ((attributes & FileAttributes.ReparsePoint) != 0
                        || rel.Length > _limits.MaxRelativePathCharacters
                        || segments.Length > _limits.MaxPathDepth
                        || segments.Any(segment => segment is "." or ".." || segment.Contains(':', StringComparison.Ordinal)))
                    {
                        throw new InvalidDataException("Package contains a link, reparse point, or unsafe path.");
                    }
                    var target = Path.GetFullPath(Path.Combine(dest, rel));
                    if (!IsUnder(Path.GetFullPath(dest), target))
                        throw new InvalidDataException("Package target escapes private staging.");
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        copiedDirectories = checked(copiedDirectories + 1);
                        if (copiedDirectories > _limits.MaxDirectoryCount)
                            throw new InvalidDataException("Package exceeded the staging directory-count limit.");
                        Directory.CreateDirectory(target);
                        pending.Push(full);
                    }
                    else
                    {
                        copiedFiles = checked(copiedFiles + 1);
                        if (copiedFiles > _limits.MaxFileCount)
                            throw new InvalidDataException("Package exceeded the staging file-count limit.");
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        CopyFileBounded(full, target, ref copiedBytes);
                    }
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            TryDeleteDir(dest, out _);
            error = SecretRedactor.Redact(ex.Message);
            return false;
        }
    }

    private void CopyFileBounded(string source, string destination, ref long copiedTotalBytes)
    {
        const int bufferSize = 64 * 1024;
        using var input = new FileStream(
            source,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize,
            FileOptions.SequentialScan);
        if (input.Length > _limits.MaxFileBytes)
            throw new InvalidDataException("Package exceeded the staging per-file byte limit.");
        using var output = new FileStream(
            destination,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize,
            FileOptions.SequentialScan | FileOptions.WriteThrough);
        var buffer = new byte[bufferSize];
        long copiedFileBytes = 0;
        while (true)
        {
            var read = input.Read(buffer, 0, buffer.Length);
            if (read == 0) break;
            copiedFileBytes = checked(copiedFileBytes + read);
            copiedTotalBytes = checked(copiedTotalBytes + read);
            if (copiedFileBytes > _limits.MaxFileBytes || copiedTotalBytes > _limits.MaxTotalBytes)
                throw new InvalidDataException("Package exceeded the staging byte limit while being copied.");
            output.Write(buffer, 0, read);
        }
        output.Flush(flushToDisk: true);
    }

    private static bool HasSensitiveCapabilities(AgentPluginManifest manifest) =>
        manifest.Kind == AgentPluginKind.Code
        || manifest.Capabilities.HasFlag(AgentPluginCapability.Connectors)
        || manifest.Capabilities.HasFlag(AgentPluginCapability.Mcp)
        || manifest.Capabilities.HasFlag(AgentPluginCapability.ProcessCli)
        || manifest.Capabilities.HasFlag(AgentPluginCapability.Network)
        || manifest.Capabilities.HasFlag(AgentPluginCapability.FileSystem)
        || manifest.Capabilities.HasFlag(AgentPluginCapability.Secrets)
        || manifest.Capabilities.HasFlag(AgentPluginCapability.Background)
        || manifest.RequiredPermissions.Count > 0;

    private static bool IsUnder(string root, string full)
    {
        var r = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(full, r, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(r + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static bool EscapesViaSymlink(string full, string root)
    {
        try { var t = File.ResolveLinkTarget(full, returnFinalTarget: true); return t is not null && !IsUnder(root, Path.GetFullPath(t.FullName)); }
        catch { return false; }
    }

    private static string Clip(string s, int max) { s ??= ""; return s.Length <= max ? s : s[..max] + "…"; }
}
