using LLATIA.Core.Agents;
using LLATIA.Core.Permissions;
using LLATIA.PluginSdk;
using System.Text.Json.Nodes;

namespace LLATIA.Core.Plugins;

public sealed partial class AgentPluginService
{
    public IReadOnlyList<PluginRuntimeHealth> RuntimeHealth =>
        _runtime?.Health ?? Array.Empty<PluginRuntimeHealth>();

    public async ValueTask<PluginInvocationResult> InvokeAsync(
        AgentPluginId id,
        PluginInvocation invocation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        var plugin = Get(id);
        if (plugin is null || !plugin.Enabled || !plugin.IsValid)
        {
            return PluginInvocationResult.Failure("plugin_not_enabled", "Plugin is not enabled.");
        }
        if (plugin.Manifest.Kind != AgentPluginKind.Code || _runtime is null)
        {
            return PluginInvocationResult.Failure("plugin_not_executable", "Plugin has no isolated code runtime.");
        }
        if (!IsDeclaredInvocation(plugin.Manifest, invocation))
        {
            return PluginInvocationResult.Failure("contribution_not_declared", "Invocation target is not declared by the signed manifest.");
        }
        if (plugin.RequiresReauthorization)
        {
            return PluginInvocationResult.Failure("reauthorization_required", "Plugin permissions changed and require authorization.");
        }

        try
        {
            if (!plugin.RuntimeReady)
            {
                var descriptor = await _runtime.StartAsync(plugin, cancellationToken).ConfigureAwait(false);
                EnsureRuntimeDescriptorMatchesManifest(plugin.Manifest, descriptor);
                plugin.RuntimeReady = true;
            }
            var result = await _runtime.InvokeAsync(plugin, invocation, cancellationToken).ConfigureAwait(false);
            if (result.Success)
            {
                plugin.ConsecutiveRuntimeFailures = 0;
            }
            else
            {
                plugin.ConsecutiveRuntimeFailures++;
            }
            return result;
        }
        catch (Exception exception)
        {
            plugin.ConsecutiveRuntimeFailures++;
            if (plugin.ConsecutiveRuntimeFailures >= 5)
            {
                await QuarantineRuntimeFailureAsync(
                    plugin,
                    exception.GetType().Name,
                    cancellationToken).ConfigureAwait(false);
            }
            return PluginInvocationResult.Failure(
                "plugin_runtime_failure",
                $"Plugin runtime failed: {exception.GetType().Name}.");
        }
        finally
        {
            RaiseChanged();
        }
    }

    public async Task<bool> ClearQuarantineAsync(
        AgentPluginId id,
        CancellationToken cancellationToken = default)
    {
        var plugin = Get(id);
        if (plugin is null || plugin.Status != AgentPluginStatus.Quarantined || _runtime is null)
        {
            return false;
        }
        if (!await PermitAsync(
                ToolPermissionCategory.Process,
                "plugin_clear_quarantine",
                $"Clear quarantine for '{id}'",
                "plugin",
                plugin.Manifest.DisplayName.Length > 0 ? plugin.Manifest.DisplayName : plugin.Manifest.Name,
                ToolRiskLevel.High,
                "Retry a code plugin after repeated crashes or policy failures.",
                null,
                cancellationToken).ConfigureAwait(false))
        {
            return false;
        }
        if (!await _runtime.ClearQuarantineAsync(id, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }
        _store.SetQuarantine(id.Value, false, null);
        plugin.QuarantineReason = null;
        plugin.ConsecutiveRuntimeFailures = 0;
        plugin.Status = AgentPluginStatus.Disabled;
        plugin.Enabled = false;
        Audit(id.Value, "quarantine_clear", "ok");
        RaiseChanged();
        return true;
    }

    public async Task<AgentPluginInstallResult> RollbackAsync(
        AgentPluginId id,
        CancellationToken cancellationToken = default)
    {
        var plugin = Get(id);
        var index = _store.Get(id.Value);
        if (plugin is null || index?.RollbackPath is not { Length: > 0 } rollbackPath
            || !Directory.Exists(rollbackPath))
        {
            return AgentPluginInstallResult.Fail("No rollback package is available.");
        }
        var validation = PluginValidator.Validate(rollbackPath, _limits, _enterprisePolicy);
        if (!validation.Result.Valid || validation.Manifest is null || !validation.Manifest.Id.Equals(id))
        {
            return AgentPluginInstallResult.Fail("Rollback package failed validation.", validation.Result);
        }
        var rollbackDigest = validation.Result.PackageDigestSha256 ?? string.Empty;
        var rollbackFingerprint = PluginPermissionSet.Fingerprint(validation.Manifest);
        var rollbackDiff = PluginPermissionSet.Diff(plugin.Manifest, validation.Manifest);
        if (string.IsNullOrWhiteSpace(rollbackDigest)
            || !await PermitAsync(
                ToolPermissionCategory.FileWrite,
                "plugin_rollback",
                $"Rollback plugin '{id}'",
                "plugin",
                plugin.Manifest.DisplayName.Length > 0 ? plugin.Manifest.DisplayName : plugin.Manifest.Name,
                ToolRiskLevel.High,
                BuildInstallApprovalReason(
                    validation.Manifest,
                    rollbackDiff,
                    downgrade: true,
                    rollbackDigest,
                    rollbackFingerprint),
                null,
                cancellationToken).ConfigureAwait(false))
        {
            return AgentPluginInstallResult.Fail("Plugin rollback was denied.", validation.Result);
        }

        if (plugin.Enabled)
        {
            await DisableAsync(id, cancellationToken).ConfigureAwait(false);
        }
        RemoveNetworkGrant(id);
        var currentPath = plugin.InstallPath;
        var restoredPath = Path.Combine(
            _packagesDir,
            id.Value,
            $"{SafePathToken(validation.Manifest.Version.ToString())}-{rollbackDigest[..16].ToLowerInvariant()}");
        var currentBackup = MoveToRollback(currentPath, id.Value, plugin.Manifest.Version.ToString());
        if (currentBackup is null)
        {
            const string reason = "Current package path is outside the validated managed boundary or contains a reparse point.";
            _store.SetQuarantine(id.Value, true, reason);
            plugin.Enabled = false;
            plugin.Status = AgentPluginStatus.Quarantined;
            plugin.QuarantineReason = reason;
            return AgentPluginInstallResult.Fail("Plugin rollback stopped at the managed filesystem boundary.", validation.Result);
        }
        var movedRollbackPackage = false;
        string? duplicateRollbackPackage = null;
        try
        {
            if (Directory.Exists(restoredPath))
            {
                var existing = PluginValidator.Validate(restoredPath, _limits, _enterprisePolicy);
                if (!existing.Result.Valid
                    || !string.Equals(existing.Result.PackageDigestSha256, rollbackDigest, StringComparison.Ordinal))
                {
                    throw new InvalidDataException("Rollback destination digest mismatch.");
                }
                duplicateRollbackPackage = rollbackPath;
            }
            else
            {
                if (!TryMoveManagedDirectory(rollbackPath, restoredPath, out var moveError))
                    throw new InvalidDataException("Rollback package could not be activated safely: " + moveError);
                movedRollbackPackage = true;
                MarkPackageReadOnly(restoredPath);
            }
            _store.Upsert(index with
            {
                Enabled = false,
                ApprovedPermissionFingerprint = rollbackFingerprint,
                ApprovedPackageDigestSha256 = rollbackDigest,
                ManagedPath = restoredPath,
                RollbackPath = currentBackup,
                RollbackVersion = plugin.Manifest.Version.ToString(),
                Quarantined = false,
                QuarantineReason = null,
            });
            Refresh();
            if (duplicateRollbackPackage is not null)
                TryDeleteDir(duplicateRollbackPackage, out _);
            var restored = Get(id);
            Audit(id.Value, "rollback", "ok", $"restored {validation.Manifest.Version}");
            return new AgentPluginInstallResult
            {
                Success = true,
                PluginId = id,
                Status = restored?.Status ?? AgentPluginStatus.RollbackAvailable,
                Validation = validation.Result,
                PermissionDiff = rollbackDiff,
                RequiresReauthorization = restored?.RequiresReauthorization ?? false,
                RollbackAvailable = currentBackup is not null,
            };
        }
        catch (Exception exception)
        {
            if (movedRollbackPackage
                && Directory.Exists(restoredPath)
                && !Directory.Exists(rollbackPath))
            {
                TryMoveManagedDirectory(restoredPath, rollbackPath, out _);
            }
            if (!Directory.Exists(currentPath) && currentBackup is not null && Directory.Exists(currentBackup))
            {
                TryMoveManagedDirectory(currentBackup, currentPath, out _);
            }
            Refresh();
            return AgentPluginInstallResult.Fail(
                "Plugin rollback failed: " + SecretRedactor.Redact(exception.GetType().Name),
                validation.Result);
        }
    }

    private void ReconcileUiContributions()
    {
        AgentPlugin[] all;
        lock (_gate) all = _plugins.Values.ToArray();
        foreach (var plugin in all)
        {
            if (plugin.Enabled && plugin.IsValid) PublishUiContributions(plugin);
            else _contributionPublisher.Remove(plugin.Id);
        }
    }

    private void ReconcileNetworkGrants()
    {
        AgentPlugin[] all;
        lock (_gate) all = _plugins.Values.ToArray();
        lock (_networkGrantGate)
        {
            foreach (var pluginId in _networkGrantIds)
                _networkGrants.Remove(new AgentPluginId(pluginId));
            _networkGrantIds.Clear();

            foreach (var plugin in all)
            {
                if (plugin.Enabled && plugin.IsValid && !plugin.RequiresReauthorization)
                    ReplaceNetworkGrant(plugin);
            }
        }
    }

    private void ReplaceNetworkGrant(AgentPlugin plugin)
    {
        lock (_networkGrantGate)
        {
            _networkGrants.Replace(
                plugin.Id,
                plugin.ApprovedPackageDigestSha256,
                plugin.ApprovedPermissionFingerprint,
                plugin.Manifest.NetworkCapabilities);
            _networkGrantIds.Add(plugin.Id.Value);
        }
    }

    private void RemoveNetworkGrant(AgentPluginId id)
    {
        lock (_networkGrantGate)
        {
            _networkGrants.Remove(id);
            _networkGrantIds.Remove(id.Value);
        }
    }

    private void PublishUiContributions(AgentPlugin plugin)
    {
        if (plugin.Manifest.UiContributions.Count == 0)
        {
            _contributionPublisher.Remove(plugin.Id);
            return;
        }
        _contributionPublisher.Replace(
            plugin.Id,
            plugin.Manifest.Publisher?.Id ?? "legacy-content",
            plugin.Manifest.UiContributions);
    }

    private async ValueTask QuarantineRuntimeFailureAsync(
        AgentPlugin plugin,
        string redactedReason,
        CancellationToken cancellationToken)
    {
        var reason = Clip(SecretRedactor.Redact(redactedReason), 160);
        if (_runtime is not null)
        {
            try { await _runtime.QuarantineAsync(plugin.Id, reason, cancellationToken).ConfigureAwait(false); } catch { }
        }
        _store.SetQuarantine(plugin.Id.Value, true, reason);
        RemoveNetworkGrant(plugin.Id);
        plugin.Enabled = false;
        plugin.RuntimeReady = false;
        plugin.Status = AgentPluginStatus.Quarantined;
        plugin.QuarantineReason = reason;
        _contributionPublisher.Remove(plugin.Id);
        MaterializeSkills();
        RemoveConnectors(plugin);
        Audit(plugin.Id.Value, "quarantine", "ok", reason);
    }

    private static string BuildInstallApprovalReason(
        AgentPluginManifest manifest,
        AgentPluginPermissionDiff diff,
        bool downgrade,
        string? packageDigest,
        string? permissionFingerprint)
    {
        var publisher = manifest.Publisher?.DisplayName ?? "legacy/unknown publisher";
        var parts = new List<string>
        {
            $"Publisher: {publisher}.",
            $"Signature requirement: {(manifest.Kind == AgentPluginKind.Code ? "mandatory for code" : "content policy dependent")}.",
            $"Approved package SHA-256: {packageDigest ?? "unavailable"}.",
            $"Approved permission fingerprint: {permissionFingerprint ?? "unavailable"}.",
        };
        if (diff.Added.Count > 0)
        {
            parts.Add($"Permission additions ({diff.Added.Count}): {string.Join(", ", diff.Added.Take(8))}.");
        }
        if (diff.Removed.Count > 0) parts.Add($"Permission removals: {diff.Removed.Count}.");
        if (downgrade) parts.Add("This is a version downgrade; the current version remains available for rollback.");
        return string.Join(" ", parts);
    }

    private static bool IsDeclaredInvocation(AgentPluginManifest manifest, PluginInvocation invocation) =>
        invocation.Kind switch
        {
            PluginInvocationKind.Tool => manifest.Tools.Any(tool =>
                string.Equals(tool.Id, invocation.Target, StringComparison.Ordinal)
                || string.Equals(tool.Name, invocation.Target, StringComparison.Ordinal)),
            PluginInvocationKind.Mcp => manifest.McpContributions.Any(item =>
                string.Equals(item.Id, invocation.Target, StringComparison.Ordinal)),
            PluginInvocationKind.Command => manifest.UiContributions.Any(item =>
                string.Equals(item.CommandId, invocation.Target, StringComparison.Ordinal)),
            PluginInvocationKind.Background => manifest.BackgroundCapabilities.Any(item =>
                string.Equals(item.Id, invocation.Target, StringComparison.Ordinal)),
            PluginInvocationKind.Health => true,
            _ => false,
        };

    private static void EnsureRuntimeDescriptorMatchesManifest(
        AgentPluginManifest manifest,
        PluginDescriptor descriptor)
    {
        if (!string.Equals(descriptor.PluginId, manifest.Id.Value, StringComparison.Ordinal)
            || !string.Equals(descriptor.Version, manifest.Version.ToString(), StringComparison.Ordinal)
            || descriptor.ProtocolVersion != manifest.Entrypoint?.ProtocolVersion)
        {
            throw new InvalidDataException("Runtime descriptor identity does not match the signed manifest.");
        }
        EnsureSameSet(manifest.Tools.Select(item => item.Id), descriptor.Tools.Select(item => item.Id), "tools");
        EnsureSameSet(manifest.UiContributions.Select(item => item.Id), descriptor.UiContributions.Select(item => item.Id), "UI contributions");
        EnsureSameSet(manifest.McpContributions.Select(item => item.Id), descriptor.McpContributions.Select(item => item.Id), "MCP contributions");
        EnsureSameSet(manifest.BackgroundCapabilities.Select(item => item.Id), descriptor.BackgroundCapabilities.Select(item => item.Id), "background capabilities");
        if (manifest.Tools.Count != descriptor.Tools.Count
            || manifest.UiContributions.Count != descriptor.UiContributions.Count
            || manifest.McpContributions.Count != descriptor.McpContributions.Count
            || manifest.BackgroundCapabilities.Count != descriptor.BackgroundCapabilities.Count)
        {
            throw new InvalidDataException("Runtime descriptor contains duplicate or undeclared contributions.");
        }
        foreach (var signed in manifest.Tools)
        {
            var runtime = descriptor.Tools.Single(item => string.Equals(item.Id, signed.Id, StringComparison.Ordinal));
            if (!string.Equals(runtime.Name, signed.Name, StringComparison.Ordinal)
                || !string.Equals(runtime.Description, signed.Description, StringComparison.Ordinal)
                || runtime.TimeoutMilliseconds != signed.TimeoutMilliseconds
                || runtime.MaximumResultCharacters != signed.MaximumResultCharacters
                || !JsonNode.DeepEquals(
                    JsonNode.Parse(runtime.InputSchema.GetRawText()),
                    JsonNode.Parse(signed.InputSchema.GetRawText())))
            {
                throw new InvalidDataException($"Runtime tool '{signed.Id}' differs from the signed manifest.");
            }
        }
        foreach (var signed in manifest.UiContributions)
        {
            var runtime = descriptor.UiContributions.Single(item => string.Equals(item.Id, signed.Id, StringComparison.Ordinal));
            if (!string.Equals(runtime.Area, signed.Area, StringComparison.Ordinal)
                || !string.Equals(runtime.Kind, signed.Kind, StringComparison.Ordinal)
                || !string.Equals(runtime.Title, signed.Title, StringComparison.Ordinal)
                || !string.Equals(runtime.CommandId, signed.CommandId, StringComparison.Ordinal)
                || !string.Equals(runtime.Route, signed.Route, StringComparison.Ordinal)
                || !string.Equals(runtime.Icon, signed.Icon, StringComparison.Ordinal)
                || runtime.Order != signed.Order)
            {
                throw new InvalidDataException($"Runtime UI contribution '{signed.Id}' differs from the signed manifest.");
            }
        }
        foreach (var signed in manifest.McpContributions)
        {
            var runtime = descriptor.McpContributions.Single(item => string.Equals(item.Id, signed.Id, StringComparison.Ordinal));
            if (!string.Equals(runtime.ConnectorId, signed.ConnectorId, StringComparison.Ordinal)
                || !string.Equals(runtime.Transport, signed.Transport, StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Runtime MCP contribution '{signed.Id}' differs from the signed manifest.");
            }
        }
        foreach (var signed in manifest.BackgroundCapabilities)
        {
            var runtime = descriptor.BackgroundCapabilities.Single(item =>
                string.Equals(item.Id, signed.Id, StringComparison.Ordinal));
            if (runtime.MinimumIntervalSeconds != signed.MinimumIntervalSeconds
                || runtime.MaximumRunSeconds != signed.MaximumRunSeconds)
            {
                throw new InvalidDataException($"Runtime background capability '{signed.Id}' differs from the signed manifest.");
            }
        }
        if (descriptor.SupportsBackgroundWork != (manifest.BackgroundCapabilities.Count > 0))
        {
            throw new InvalidDataException("Runtime background capability does not match the signed manifest.");
        }
    }

    private static void EnsureSameSet(
        IEnumerable<string> signed,
        IEnumerable<string> runtime,
        string label)
    {
        var expected = new HashSet<string>(signed, StringComparer.Ordinal);
        var actual = new HashSet<string>(runtime, StringComparer.Ordinal);
        if (!expected.SetEquals(actual))
        {
            throw new InvalidDataException($"Runtime {label} do not match the signed manifest.");
        }
    }
}
