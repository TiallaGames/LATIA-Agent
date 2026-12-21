using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using LLATIA.Core.Plugins;

namespace LLATIA.Services.Plugins;

public sealed class PluginNetworkGrantManager : IPluginNetworkGrantManager
{
    private readonly ConcurrentDictionary<string, Grant> _grants =
        new(StringComparer.OrdinalIgnoreCase);

    public void Replace(
        AgentPluginId pluginId,
        string packageDigestSha256,
        string permissionFingerprint,
        IReadOnlyList<AgentPluginNetworkCapability> capabilities)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        if (!IsSha256(packageDigestSha256) || !IsSha256(permissionFingerprint))
        {
            _grants.TryRemove(pluginId.Value, out _);
            throw new ArgumentException("Plugin network grants require exact SHA-256 authorization bindings.");
        }
        _grants[pluginId.Value] = new Grant(
            packageDigestSha256,
            permissionFingerprint,
            capabilities.Select(item => item with
            {
                Domains = item.Domains.ToArray(),
                Methods = item.Methods.ToArray(),
            }).ToArray());
    }

    public void Remove(AgentPluginId pluginId) => _grants.TryRemove(pluginId.Value, out _);

    public bool IsAuthorizationActive(
        AgentPluginId pluginId,
        string packageDigestSha256,
        string permissionFingerprint) =>
        _grants.TryGetValue(pluginId.Value, out var grant)
        && string.Equals(grant.PackageDigest, packageDigestSha256, StringComparison.Ordinal)
        && string.Equals(grant.PermissionFingerprint, permissionFingerprint, StringComparison.Ordinal);

    public bool IsGranted(
        AgentPluginId pluginId,
        string packageDigestSha256,
        string permissionFingerprint,
        string capabilityId,
        Uri uri,
        string method)
    {
        if (!_grants.TryGetValue(pluginId.Value, out var grant)
            || !string.Equals(grant.PackageDigest, packageDigestSha256, StringComparison.Ordinal)
            || !string.Equals(grant.PermissionFingerprint, permissionFingerprint, StringComparison.Ordinal))
            return false;
        var capability = grant.Capabilities.FirstOrDefault(item =>
            string.Equals(item.Id, capabilityId, StringComparison.Ordinal));
        return capability is not null
               && capability.Methods.Contains(method, StringComparer.OrdinalIgnoreCase)
               && capability.Domains.Any(domain => DomainMatches(domain, uri.IdnHost));
    }

    private static bool DomainMatches(string declared, string host)
    {
        declared = declared.TrimEnd('.');
        host = host.TrimEnd('.');
        if (declared.StartsWith("*.", StringComparison.Ordinal))
        {
            var suffix = declared[1..];
            return host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && host.Length > suffix.Length;
        }
        return string.Equals(declared, host, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSha256(string value) =>
        value.Length == 64 && value.All(Uri.IsHexDigit);

    private sealed record Grant(
        string PackageDigest,
        string PermissionFingerprint,
        IReadOnlyList<AgentPluginNetworkCapability> Capabilities);
}
