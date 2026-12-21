using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Network;
using LLATIA.Core.Plugins;

namespace LLATIA.Services.Plugins;

internal sealed class PluginScopedNetworkPolicyBroker : INetworkPolicyBroker
{
    private readonly INetworkPolicyBroker _inner;
    private readonly IPluginNetworkGrantManager _grants;
    private readonly AgentPluginId _pluginId;
    private readonly string _packageDigest;
    private readonly string _permissionFingerprint;
    private readonly AgentPluginNetworkCapability _capability;

    public PluginScopedNetworkPolicyBroker(
        INetworkPolicyBroker inner,
        IPluginNetworkGrantManager grants,
        AgentPluginId pluginId,
        string packageDigest,
        string permissionFingerprint,
        AgentPluginNetworkCapability capability)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _grants = grants ?? throw new ArgumentNullException(nameof(grants));
        _pluginId = pluginId;
        _packageDigest = packageDigest;
        _permissionFingerprint = permissionFingerprint;
        _capability = capability ?? throw new ArgumentNullException(nameof(capability));
    }

    public NetworkPolicyMode Mode => _inner.Mode;
    public string PolicyHash => _inner.PolicyHash;
    public bool EnterpriseLocked => _inner.EnterpriseLocked;
    public NetworkPolicyPreview Preview => _inner.Preview;

    public async ValueTask<NetworkDecision> AuthorizeAsync(
        NetworkRequestContext request,
        CancellationToken cancellationToken = default)
    {
        var ordinary = await _inner.AuthorizeAsync(request, cancellationToken).ConfigureAwait(false);
        if (ordinary.Kind != NetworkDecisionKind.Deny
            || Mode != NetworkPolicyMode.Restricted
            || EnterpriseLocked
            || request.Purpose != NetworkPurpose.ToolConnector
            || !string.Equals(request.ExecutionProfileId, $"plugin:{_pluginId.Value}", StringComparison.Ordinal)
            || !string.Equals(request.ToolName, $"plugin:{_pluginId.Value}:{_capability.Id}", StringComparison.Ordinal)
            || !string.Equals(request.Uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrEmpty(request.Uri.UserInfo)
            || (!request.Uri.IsDefaultPort && request.Uri.Port != 443)
            || request.RedirectHop != 0
            || !_grants.IsGranted(
                _pluginId,
                _packageDigest,
                _permissionFingerprint,
                _capability.Id,
                request.Uri,
                request.Method))
        {
            return ordinary;
        }

        var (destination, error) = await NetworkDestinationGuard.ResolveAsync(
            request.Uri,
            allowSsh: false,
            cancellationToken).ConfigureAwait(false);
        if (destination is null || destination.ContainsPrivateAddress || !destination.ContainsPublicAddress)
        {
            return ordinary with { Reason = error ?? "private_destination" };
        }

        NetworkPolicyReceipt receipt;
        try
        {
            receipt = await _inner.RecordMutationAsync(new NetworkPolicyMutation(
                "plugin-grant-use",
                request.Uri.IdnHost,
                $"plugin={_pluginId.Value}; capability={_capability.Id}; digest={Short(_packageDigest)}; permission={Short(_permissionFingerprint)}",
                $"plugin:{_pluginId.Value}",
                PolicyHash,
                PolicyHash), cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            return ordinary with { RuleId = "plugin-grant-audit-fail-closed", Reason = "policy_ledger_unavailable" };
        }

        return new NetworkDecision(
            NetworkDecisionKind.Allow,
            $"plugin-grant:{_pluginId.Value}:{_capability.Id}",
            "signed_plugin_capability_allowed",
            PolicyHash,
            destination.Addresses,
            new NetworkPolicyConstraints(
                Math.Min(request.RequestedMaximumUploadBytes, _capability.MaximumRequestBytes),
                Math.Min(request.RequestedMaximumDownloadBytes, _capability.MaximumResponseBytes),
                0,
                request.AcceptedMimeTypes.ToArray(),
                false),
            receipt);
    }

    public IReadOnlyList<NetworkPolicyReceipt> GetRecentReceipts(int maximum = 50) =>
        _inner.GetRecentReceipts(maximum);

    public ValueTask<NetworkPolicyReceipt> RecordMutationAsync(
        NetworkPolicyMutation mutation,
        CancellationToken cancellationToken = default) =>
        _inner.RecordMutationAsync(mutation, cancellationToken);

    public ValueTask<NetworkEndpointGrant> ApproveEndpointAsync(
        NetworkEndpointGrantRequest request,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromException<NetworkEndpointGrant>(
            new UnauthorizedAccessException("Plugin-scoped network brokers cannot manage global endpoint grants."));

    public ValueTask<bool> RevokeEndpointAsync(
        string grantId,
        string actor,
        string reason,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(false);

    public IReadOnlyList<NetworkEndpointGrant> GetEndpointGrants() => [];

    private static string Short(string value) => value.Length <= 16 ? value : value[..16];
}
