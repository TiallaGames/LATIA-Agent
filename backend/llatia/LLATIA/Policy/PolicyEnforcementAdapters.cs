using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Engine;
using LLATIA.Agent.Network;
using LLATIA.Agent.Providers;
using LLATIA.Agent.Routing;
using LLATIA.Agent.Sandbox;

namespace LLATIA.Policy;

public sealed class PolicyProviderRuntime : IProviderRuntime
{
    private readonly IProviderRuntime _inner;
    private readonly IDesktopPolicyService _policy;

    public PolicyProviderRuntime(IProviderRuntime inner, IDesktopPolicyService policy)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
    }

    public IModelProvider Current => _inner.Current;
    public ProviderRuntimeRoute? CurrentRoute => _inner.CurrentRoute;
    public AdaptiveRouteDecision? LastRouteDecision => _inner.LastRouteDecision;

    public async ValueTask PrepareRouteAsync(
        ProviderRoutingInput input,
        CancellationToken cancellationToken = default)
    {
        await _inner.PrepareRouteAsync(input, cancellationToken).ConfigureAwait(false);
        AuthorizeRoute(_policy, _inner.CurrentRoute);
    }

    internal static void AuthorizeRoute(IDesktopPolicyService policy, ProviderRuntimeRoute? route)
    {
        var provider = route?.ProviderId ?? "unknown";
        var model = route?.Model ?? "unknown";
        var local = string.Equals(provider, "local", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(provider, "llatia-desktop", StringComparison.OrdinalIgnoreCase)
                    || provider.StartsWith("local-", StringComparison.OrdinalIgnoreCase)
                    || LocalLlamaRoute.IsPreset(route?.RequestedProvider);
        var decision = policy.Evaluate(new DesktopPolicyEvaluationRequest
        {
            Resource = DesktopPolicyResourceKind.Model,
            Operation = "model.invoke",
            Subject = provider + "/" + model,
            SubjectHash = DesktopPolicyService.HashIdentifier(provider + "/" + model),
            Provider = provider,
            Model = model,
            DataBoundary = local ? "local" : "cloud",
        });
        if (decision.Effect is DesktopPolicyEffect.Deny or DesktopPolicyEffect.Prompt)
        {
            throw new UnauthorizedAccessException(
                $"Signed policy {decision.Effect.ToString().ToLowerInvariant()} blocks this model route ({decision.DecisionId}).");
        }
    }

    public ValueTask<bool> TryRotateCredentialAsync(
        ClassifiedAgentError error,
        CancellationToken cancellationToken = default)
        => _inner.TryRotateCredentialAsync(error, cancellationToken);

    public ValueTask MarkSuccessAsync(CancellationToken cancellationToken = default)
        => _inner.MarkSuccessAsync(cancellationToken);
}

public sealed class PolicyExecutionBroker : IExecutionBroker
{
    private readonly IExecutionBroker _inner;
    private readonly IDesktopPolicyService _policy;

    public PolicyExecutionBroker(IExecutionBroker inner, IDesktopPolicyService policy)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
        _inner.ReceiptRecorded += OnInnerReceipt;
    }

    public event Action<ExecutionReceipt>? ReceiptRecorded;
    public ExecutionProfile DefaultProfile => _inner.DefaultProfile;
    public IReadOnlyList<ExecutionProfile> Profiles => _inner.Profiles;
    public IReadOnlyList<ExecutionBackendDescriptor> Backends => _inner.Backends;
    public IReadOnlyList<ExecutionReceipt> RecentReceipts => _inner.RecentReceipts;
    public IReadOnlyList<string> ActiveWorkspaceRoots => _inner.ActiveWorkspaceRoots;

    public ExecutionProfile ResolveProfile(string? profileId) => _inner.ResolveProfile(profileId);

    public bool HasCapability(string workingDirectory, string? profileId, ExecutionCapability capability)
    {
        if (!_inner.HasCapability(workingDirectory, profileId, capability)) return false;
        var decision = EvaluateTool("capability.check", capability.ToString(), workingDirectory, record: false);
        return decision.Effect is not (DesktopPolicyEffect.Deny or DesktopPolicyEffect.Prompt);
    }

    public bool IsPathAllowed(string workingDirectory, string? profileId, string path, ExecutionPathAccess access)
    {
        if (!_inner.IsPathAllowed(workingDirectory, profileId, path, access)) return false;
        var decision = EvaluateFile("file." + access.ToString().ToLowerInvariant(), path, workingDirectory, record: false);
        return decision.Effect is not (DesktopPolicyEffect.Deny or DesktopPolicyEffect.Prompt);
    }

    public string NormalizeAndAuthorizePath(
        string workingDirectory,
        string? profileId,
        string path,
        ExecutionPathAccess access)
    {
        var normalized = _inner.NormalizeAndAuthorizePath(workingDirectory, profileId, path, access);
        EnsureAllowed(EvaluateFile("file." + access.ToString().ToLowerInvariant(), normalized, workingDirectory), approved: false);
        return normalized;
    }

    public SandboxLease AcquireLease(string workingDirectory, string? profileId = null, TimeSpan? lifetime = null)
    {
        var profile = _inner.ResolveProfile(profileId);
        EnsureAllowed(EvaluateTool("lease.acquire", profile.Id, workingDirectory), approved: false);
        return _inner.AcquireLease(workingDirectory, profileId, lifetime);
    }

    public SandboxLease AcquireLease(ExecutionLeaseRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var decision = EvaluateTool(
            "lease.acquire.elevated",
            request.ToolName + ":" + request.ElevatedCapabilities,
            request.WorkingDirectory,
            [request.Grant.Id]);
        EnsureAllowed(decision, approved: true);
        return _inner.AcquireLease(request);
    }

    public ValueTask<BrokeredProcess> StartProcessAsync(
        ProcessStartInfo startInfo,
        SandboxLease lease,
        CancellationToken cancellationToken = default)
        => StartProcessAsync(startInfo, lease, new ExecutionProcessOptions(), cancellationToken);

    public ValueTask<BrokeredProcess> StartProcessAsync(
        ProcessStartInfo startInfo,
        SandboxLease lease,
        ExecutionProcessOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        ArgumentNullException.ThrowIfNull(lease);
        var decision = EvaluateTool(
            "process.start",
            startInfo.FileName,
            lease.AuthorizedWorkingDirectory ?? lease.WorkspaceRoot,
            string.IsNullOrWhiteSpace(lease.ApprovalRequestId) ? [] : [lease.ApprovalRequestId]);
        EnsureAllowed(decision, approved: !string.IsNullOrWhiteSpace(lease.ApprovalRequestId));
        return _inner.StartProcessAsync(startInfo, lease, options, cancellationToken);
    }

    public ValueTask<BrokeredProcess> StartProcessAsync(
        ProcessStartInfo startInfo,
        string workingDirectory,
        string? profileId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        EnsureAllowed(EvaluateTool("process.start", startInfo.FileName, workingDirectory), approved: false);
        return _inner.StartProcessAsync(startInfo, workingDirectory, profileId, cancellationToken);
    }

    public ExecutionReceipt RecordReceipt(ExecutionReceipt receipt) => _inner.RecordReceipt(receipt);
    public int CleanupStaleLeases() => _inner.CleanupStaleLeases();

    public async ValueTask DisposeAsync()
    {
        _inner.ReceiptRecorded -= OnInnerReceipt;
        await _inner.DisposeAsync().ConfigureAwait(false);
    }

    private DesktopPolicyDecision EvaluateTool(
        string operation,
        string subject,
        string workingDirectory,
        IReadOnlyList<string>? approvalIds = null,
        bool record = true)
        => _policy.Evaluate(new DesktopPolicyEvaluationRequest
        {
            Resource = DesktopPolicyResourceKind.Tool,
            Operation = operation,
            Subject = subject,
            SubjectHash = DesktopPolicyService.HashIdentifier(subject),
            ToolNames = [Path.GetFileName(subject)],
            FileScopeHashes = [DesktopPolicyService.HashIdentifier(Path.GetFullPath(workingDirectory))],
            ApprovalIds = approvalIds ?? [],
            DataBoundary = "local",
        }, record);

    private DesktopPolicyDecision EvaluateFile(
        string operation,
        string path,
        string workingDirectory,
        bool record = true)
        => _policy.Evaluate(new DesktopPolicyEvaluationRequest
        {
            Resource = DesktopPolicyResourceKind.File,
            Operation = operation,
            Subject = path,
            SubjectHash = DesktopPolicyService.HashIdentifier(path),
            FileScopeHashes =
            [
                DesktopPolicyService.HashIdentifier(path),
                DesktopPolicyService.HashIdentifier(Path.GetFullPath(workingDirectory)),
            ],
            DataBoundary = "local",
        }, record);

    private static void EnsureAllowed(DesktopPolicyDecision decision, bool approved)
    {
        if (decision.IsDenied)
            throw new UnauthorizedAccessException($"Signed policy denied this operation ({decision.DecisionId}).");
        if (decision.RequiresPrompt && !approved)
            throw new UnauthorizedAccessException($"Signed policy requires an explicit one-time approval ({decision.DecisionId}).");
    }

    private void OnInnerReceipt(ExecutionReceipt receipt)
    {
        _policy.Evaluate(new DesktopPolicyEvaluationRequest
        {
            Resource = DesktopPolicyResourceKind.Tool,
            Operation = "process.result",
            Subject = receipt.Executable ?? receipt.Operation,
            SubjectHash = DesktopPolicyService.HashIdentifier(receipt.Executable ?? receipt.Operation),
            ToolNames = string.IsNullOrWhiteSpace(receipt.Executable) ? [] : [Path.GetFileName(receipt.Executable)],
            FileScopeHashes = string.IsNullOrWhiteSpace(receipt.WorkingDirectory)
                ? []
                : [DesktopPolicyService.HashIdentifier(receipt.WorkingDirectory)],
            ApprovalIds = string.IsNullOrWhiteSpace(receipt.ApprovalRequestId) ? [] : [receipt.ApprovalRequestId],
            ResultHash = DesktopPolicyService.HashIdentifier(
                $"{receipt.Reason}|{receipt.ExitCode}|{receipt.OutputBytes}|{receipt.CompletedAt.UtcTicks}"),
            DataBoundary = receipt.NetworkAllowed ? "network-enabled" : "local",
        });
        try { ReceiptRecorded?.Invoke(receipt); } catch { }
    }
}

public sealed class PolicyNetworkBroker : INetworkPolicyBroker
{
    private readonly INetworkPolicyBroker _inner;
    private readonly IDesktopPolicyService _policy;

    public PolicyNetworkBroker(INetworkPolicyBroker inner, IDesktopPolicyService policy)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
    }

    public NetworkPolicyMode Mode => _inner.Mode;
    public string PolicyHash => DesktopPolicyService.HashIdentifier(_inner.PolicyHash + "|" + _policy.Health.PolicyHash);
    public bool EnterpriseLocked => _inner.EnterpriseLocked || _policy.Health.ActiveBundleCount > 0;
    public NetworkPolicyPreview Preview => _inner.Preview with { PolicyHash = PolicyHash, EnterpriseLocked = EnterpriseLocked };

    public async ValueTask<NetworkDecision> AuthorizeAsync(
        NetworkRequestContext request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var host = request.Uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        var signed = _policy.Evaluate(new DesktopPolicyEvaluationRequest
        {
            Resource = DesktopPolicyResourceKind.Network,
            Operation = request.Purpose + "." + request.Method.Trim().ToUpperInvariant(),
            Subject = host,
            SubjectHash = DesktopPolicyService.HashIdentifier(host),
            ToolNames = [request.ToolName],
            NetworkHostHashes = [DesktopPolicyService.HashIdentifier(host)],
            DataBoundary = request.DataClassification.ToString(),
            ApprovalIds = string.IsNullOrWhiteSpace(request.CallId) ? [] : [request.CallId],
        });
        if (signed.IsDenied)
        {
            return new NetworkDecision(
                NetworkDecisionKind.Deny,
                "signed-policy:" + signed.DecisionId,
                signed.Reason,
                PolicyHash,
                [],
                null,
                null);
        }

        var existing = await _inner.AuthorizeAsync(request, cancellationToken).ConfigureAwait(false);
        if (signed.RequiresPrompt && existing.Kind == NetworkDecisionKind.Allow)
        {
            return existing with
            {
                Kind = NetworkDecisionKind.RequireApproval,
                RuleId = "signed-policy:" + signed.DecisionId,
                Reason = signed.Reason,
                PolicyHash = PolicyHash,
            };
        }
        return existing with { PolicyHash = PolicyHash };
    }

    public IReadOnlyList<NetworkPolicyReceipt> GetRecentReceipts(int maximum = 50)
        => _inner.GetRecentReceipts(maximum);

    public ValueTask<NetworkPolicyReceipt> RecordMutationAsync(
        NetworkPolicyMutation mutation,
        CancellationToken cancellationToken = default)
        => _inner.RecordMutationAsync(mutation, cancellationToken);

    public ValueTask<NetworkEndpointGrant> ApproveEndpointAsync(
        NetworkEndpointGrantRequest request,
        CancellationToken cancellationToken = default)
        => _inner.ApproveEndpointAsync(request, cancellationToken);

    public ValueTask<bool> RevokeEndpointAsync(
        string grantId,
        string actor,
        string reason,
        CancellationToken cancellationToken = default)
        => _inner.RevokeEndpointAsync(grantId, actor, reason, cancellationToken);

    public IReadOnlyList<NetworkEndpointGrant> GetEndpointGrants() => _inner.GetEndpointGrants();
}
