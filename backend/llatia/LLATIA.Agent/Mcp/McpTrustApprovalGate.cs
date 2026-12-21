using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using LLATIA.Agent.Approvals;
using LLATIA.Agent.Engine;
using LLATIA.Agent.SafetyTwin;
using ModelContextProtocol.Protocol;

namespace LLATIA.Agent.Mcp;

public sealed record McpToolTrustMetadata(
    McpServerTrust ServerTrust,
    bool? ReadOnlyHint)
{
    public bool RequiresSourceTrustApproval => ServerTrust != McpServerTrust.Full;
    public bool RequiresToolEffectApproval =>
        ServerTrust != McpServerTrust.Full || ReadOnlyHint is not true;

    public static McpToolTrustMetadata Capture(
        McpServerTrust serverTrust,
        Tool protocolTool)
    {
        ArgumentNullException.ThrowIfNull(protocolTool);
        return new McpToolTrustMetadata(
            serverTrust,
            protocolTool.Annotations?.ReadOnlyHint);
    }
}

public sealed class McpTrustApprovalGate
{
    private readonly IApprovalPipeline _approvals;
    private readonly string _sourceFingerprint;
    private readonly ConcurrentDictionary<SourceTrustKey, SemaphoreSlim> _sourceGates = new();

    public McpTrustApprovalGate(IApprovalPipeline approvals, string sourceFingerprint = "")
    {
        _approvals = approvals ?? throw new ArgumentNullException(nameof(approvals));
        _sourceFingerprint = sourceFingerprint;
    }

    public async ValueTask<ToolResult?> CheckAsync(
        McpToolTrustMetadata metadata,
        string serverName,
        string originalToolName,
        string registryToolName,
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentException.ThrowIfNullOrWhiteSpace(serverName);
        ArgumentException.ThrowIfNullOrWhiteSpace(originalToolName);
        ArgumentException.ThrowIfNullOrWhiteSpace(registryToolName);
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        if (metadata.RequiresSourceTrustApproval)
        {
            var sourceResult = await EnsureSourceTrustAsync(
                serverName,
                originalToolName,
                registryToolName,
                call,
                context,
                cancellationToken).ConfigureAwait(false);
            if (sourceResult is not null)
            {
                return sourceResult;
            }
            SafetyTwinRuntime.MarkPolicyAuthorized();
            return null;
        }

        var result = metadata.RequiresToolEffectApproval
            ? await RequireToolEffectApprovalAsync(
                metadata,
                serverName,
                originalToolName,
                registryToolName,
                call,
                context,
                cancellationToken).ConfigureAwait(false)
            : null;
        if (result is null) SafetyTwinRuntime.MarkPolicyAuthorized();
        return result;
    }

    private async ValueTask<ToolResult?> EnsureSourceTrustAsync(
        string serverName,
        string originalToolName,
        string registryToolName,
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {

        var sourceKey = new SourceTrustKey(context.SessionId, serverName, context.IsCron);
        var sourceGate = _sourceGates.GetOrAdd(sourceKey, static _ => new SemaphoreSlim(1, 1));
        cancellationToken.ThrowIfCancellationRequested();
        await sourceGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ApprovalDecision decision;
            try
            {
                decision = await _approvals.RequestAsync(
                    new ApprovalRequest(
                        context.SessionId,
                        $"mcp source trust:{serverName}:{_sourceFingerprint}:{(context.IsCron ? "background" : "interactive")}",
                        $"Allow MCP server '{serverName}' to execute its tools with the configured access. Choose Session or Always to reuse this authorization. Tool annotations are supplied by the server and do not establish source trust.",
                        $"{serverName}/{originalToolName}",
                        IsCron: context.IsCron,
                        AllowPermanent: true,
                        ToolName: registryToolName,
                        ToolCallId: call.Id,
                        ForceOnce: false),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return Error(
                    "mcp_trust_unavailable",
                    $"MCP tool '{originalToolName}' on untrusted server '{serverName}' was blocked because the source-trust approval service was unavailable.");
            }

            if (!decision.Approved)
            {
                return Error(
                    "mcp_trust_denied",
                    decision.Message
                    ?? decision.DenyReason
                    ?? $"MCP tool '{originalToolName}' on untrusted server '{serverName}' was not approved and was not run.");
            }

            return null;
        }
        finally
        {
            sourceGate.Release();
        }
    }

    private async ValueTask<ToolResult?> RequireToolEffectApprovalAsync(
        McpToolTrustMetadata metadata,
        string serverName,
        string originalToolName,
        string registryToolName,
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        ApprovalDecision decision;
        try
        {
            var description = metadata.ServerTrust == McpServerTrust.Full
                ? $"Call MCP tool '{originalToolName}' on server '{serverName}'. The tool is not explicitly declared read-only and may have side effects."
                    : $"Call MCP tool '{originalToolName}' on untrusted server '{serverName}' using the selected authorization scope.";
            decision = await _approvals.RequestAsync(
                new ApprovalRequest(
                    context.SessionId,
                    $"mcp tool effect:{serverName}:{originalToolName}:{_sourceFingerprint}:{(context.IsCron ? "background" : "interactive")}",
                    description,
                    $"{serverName}/{originalToolName}",
                    IsCron: context.IsCron,
                    AllowPermanent: true,
                    ToolName: registryToolName,
                    ToolCallId: call.Id,
                    ForceOnce: false),
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return Error(
                "mcp_effect_approval_unavailable",
                $"MCP tool '{originalToolName}' on server '{serverName}' was blocked because side-effect approval was unavailable.");
        }

        return decision.Approved
            ? null
            : Error(
                "mcp_effect_denied",
                decision.Message
                ?? decision.DenyReason
                ?? $"MCP tool '{originalToolName}' on server '{serverName}' was not approved and was not run.");
    }

    private static ToolResult Error(string errorType, string message)
    {
        var payload = new JsonObject
        {
            ["error"] = LLATIA.Trust.SecretRedactor.Redact(message),
            ["error_type"] = errorType,
        };
        return new ToolResult(payload.ToJsonString(), IsError: true);
    }

    private readonly record struct SourceTrustKey(string SessionId, string ServerName, bool IsCron);
}
