
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLATIA.Agent.Events;
using LLATIA.Agent.Sandbox;
using LLATIA.Observability;
using LLATIA.Agent.SafetyTwin;
using SharedTrust = LLATIA.Trust;

namespace LLATIA.Agent.Approvals;

public sealed class ApprovalPipeline : IApprovalPipeline
{
    private readonly IAgentEventBus _events;
    private readonly IApprovalAllowlistStore _allowlistStore;
    private readonly ApprovalOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ISmartApprovalDecider? _smartDecider;
    private readonly ExecutionGrantAuthority _executionGrantAuthority;
    private readonly IStandardTelemetry? _telemetry;
    private readonly IDeclarativeApprovalPolicy? _declarativePolicy;
    private readonly object _stateGate = new();
    private readonly AsyncLocal<ApprovalMode?> _turnMode = new();
    private TaskCompletionSource _policyChanged = NewPolicySignal();
    private readonly SemaphoreSlim _allowlistGate = new(1, 1);
    private readonly Dictionary<string, HashSet<string>> _sessionApprovals =
        new(StringComparer.Ordinal);
    private readonly HashSet<string> _sessionYolo = new(StringComparer.Ordinal);
    private readonly HashSet<string> _permanentApprovals = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PendingApproval> _pending =
        new(StringComparer.Ordinal);
    private readonly object _approvalGateState = new();
    private readonly Dictionary<ApprovalCohortKey, ApprovalGate> _approvalGates = [];
    private bool _allowlistLoaded;
    private long _smartFallbackCount;
    private int _mode;

    public ApprovalPipeline(
        IAgentEventBus events,
        IApprovalAllowlistStore allowlistStore,
        ApprovalOptions? options = null,
        TimeProvider? timeProvider = null,
        ISmartApprovalDecider? smartDecider = null,
        ExecutionGrantAuthority? executionGrantAuthority = null,
        IStandardTelemetry? telemetry = null,
        IDeclarativeApprovalPolicy? declarativePolicy = null)
    {
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _allowlistStore = allowlistStore ?? throw new ArgumentNullException(nameof(allowlistStore));
        _options = options ?? new ApprovalOptions();
        _mode = (int)_options.Mode;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _smartDecider = smartDecider;
        _executionGrantAuthority = executionGrantAuthority
                                   ?? new ExecutionGrantAuthority(_timeProvider);
        _telemetry = telemetry;
        _declarativePolicy = declarativePolicy;
    }

    public int PendingCount => _pending.Count;

    public long SmartFallbackCount => Interlocked.Read(ref _smartFallbackCount);

    public bool IsFullAccess => CurrentMode == ApprovalMode.FullAccess;
    public bool IsUnrestrictedFullAccess => IsFullAccess && _options.AllowUnrestrictedFullAccess;

    public ApprovalMode EffectiveMode => CurrentMode;

    public IDisposable BeginTurnMode(ApprovalMode? mode = null)
    {
        if (mode is not null && !Enum.IsDefined(mode.Value)) throw new ArgumentOutOfRangeException(nameof(mode));
        var previous = _turnMode.Value;
        _turnMode.Value = mode;
        return new TurnModeScope(() => _turnMode.Value = previous);
    }

    private sealed class TurnModeScope(Action restore) : IDisposable
    {
        private Action? _restore = restore;
        public void Dispose() => Interlocked.Exchange(ref _restore, null)?.Invoke();
    }

    public void SetMode(ApprovalMode mode)
    {
        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode));
        }

        lock (_stateGate)
        {
            if ((ApprovalMode)Volatile.Read(ref _mode) == mode) return;
            Volatile.Write(ref _mode, (int)mode);
            if (mode == ApprovalMode.Manual) _sessionYolo.Clear();
            NotifyPolicyChanged();
        }
    }

    public async ValueTask<ApprovalDecision> EvaluateCommandAsync(
        string command,
        CommandApprovalContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(context.SessionId);
        cancellationToken.ThrowIfCancellationRequested();

        var capabilityRequest = context.CapabilityRequest?.NormalizeAndValidate();
        if (capabilityRequest is not null)
        {
            if (!string.Equals(
                    capabilityRequest.SessionId,
                    context.SessionId,
                    StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    "The capability request session does not match the approval context.",
                    nameof(context));
            }
            if (!string.IsNullOrWhiteSpace(context.ToolCallId)
                && !string.Equals(
                    capabilityRequest.ToolCallId,
                    context.ToolCallId,
                    StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    "The capability request tool call does not match the approval context.",
                    nameof(context));
            }
        }

        if (!context.RequireExplicitApproval && capabilityRequest is null
            && ApprovalCommandPolicy.ShouldSkipHostGuards(
            context.EnvironmentType,
            context.HasHostAccess))
        {
            return ApprovalDecision.AllowNotRequired();
        }

        var hardline = ApprovalCommandPolicy.DetectHardline(command);
        if (hardline.IsMatch)
        {
            return new ApprovalDecision(
                false,
                ApprovalOutcome.HardlineBlocked,
                $"BLOCKED (hardline): {hardline.Description}. This action cannot be " +
                "executed through the agent in any approval mode.",
                hardline.Key);
        }

        if (ApprovalCommandPolicy.IsSudoStdinGuess(
            command,
            context.SudoPasswordConfigured))
        {
            return new ApprovalDecision(
                false,
                ApprovalOutcome.HardlineBlocked,
                "BLOCKED: sudo password guessing through stdin (sudo -S) is not allowed.",
                "sudo password guessing via stdin (sudo -S)");
        }

        var denyPattern = ApprovalCommandPolicy.MatchUserDeny(command, _options.DenyPatterns);
        if (denyPattern is not null)
        {
            return new ApprovalDecision(
                false,
                ApprovalOutcome.UserDenyBlocked,
                $"BLOCKED: command matches approvals.deny rule '{denyPattern}'.",
                denyPattern);
        }

        var declarativeDecision = _declarativePolicy?.Evaluate(
            new DeclarativeApprovalPolicyRequest(
                context.SessionId,
                capabilityRequest?.ToolName ?? "terminal",
                capabilityRequest is null ? "command.execute" : "capability.grant",
                context.IsCron,
                capabilityRequest?.Capabilities ?? ExecutionCapability.ExecuteProcess));
        if (declarativeDecision?.Effect == DeclarativeApprovalEffect.Deny)
        {
            return new ApprovalDecision(
                false,
                ApprovalOutcome.UserDenyBlocked,
                $"BLOCKED by signed policy {ShortPolicyHash(declarativeDecision.PolicyHash)}: "
                + declarativeDecision.Reason,
                declarativeDecision.DecisionId,
                DenyReason: declarativeDecision.Reason);
        }
        var forcePolicyPrompt = declarativeDecision?.Effect == DeclarativeApprovalEffect.Prompt;

        if (context.RequireExplicitApproval && capabilityRequest is null)
        {
            var commandDanger = ApprovalCommandPolicy.DetectDangerous(command);
            var description = forcePolicyPrompt
                ? $"Signed policy requires approval: {declarativeDecision!.Reason}"
                : commandDanger.IsMatch ? commandDanger.Description! : "Execute one workspace command.";
            if (!string.IsNullOrWhiteSpace(context.WorkingDirectory))
                description += " Working directory: " + context.WorkingDirectory;
            return await RequestCoreAsync(new ApprovalRequest(
                context.SessionId, "terminal:workspace:" + (context.WorkspaceRoot ?? context.WorkingDirectory ?? string.Empty), description, command,
                context.IsCron, AllowPermanent: false, ToolName: "terminal",
                ToolCallId: context.ToolCallId, ForceOnce: forcePolicyPrompt, OneOperationOnly: forcePolicyPrompt,
                RequiresHumanConfirmation: forcePolicyPrompt || commandDanger.IsMatch,
                RequiresPolicyConfirmation: forcePolicyPrompt), cancellationToken);
        }

        if (capabilityRequest is null)
        {
            await EnsureAllowlistLoadedAsync(cancellationToken);
            if (ApprovalCommandPolicy.MatchesCommandAllowlist(
                command,
                SnapshotPermanentApprovals())
                && !forcePolicyPrompt)
            {
                return ApprovalDecision.AllowNotRequired();
            }
        }

        var danger = ApprovalCommandPolicy.DetectDangerous(command);
        if (capabilityRequest is not null)
        {
            var capabilityNames = FormatCapabilities(capabilityRequest.Capabilities);
            var description = danger.IsMatch
                ? $"{danger.Description}; grant one-time execution capabilities: {capabilityNames}"
                : $"Grant one-time execution capabilities: {capabilityNames}";
            return await RequestCoreAsync(
                new ApprovalRequest(
                    context.SessionId,
                    BuildCapabilityApprovalKey(capabilityRequest),
                    description,
                    command,
                    context.IsCron,
                    AllowPermanent: false,
                    ToolName: capabilityRequest.ToolName,
                    ToolCallId: capabilityRequest.ToolCallId,
                    ForceOnce: true,
                    CapabilityRequest: capabilityRequest,
                    RequiresHumanConfirmation: forcePolicyPrompt || danger.IsMatch,
                    RequiresPolicyConfirmation: forcePolicyPrompt),
                cancellationToken);
        }

        if (!danger.IsMatch && !forcePolicyPrompt)
        {
            return ApprovalDecision.AllowNotRequired();
        }

        var request = new ApprovalRequest(
            context.SessionId,
            forcePolicyPrompt
                ? $"policy:{declarativeDecision!.DecisionId}"
                : danger.Key!,
            forcePolicyPrompt
                ? $"Signed policy requires approval: {declarativeDecision!.Reason}"
                : danger.Description!,
            command,
            context.IsCron,
            AllowPermanent: !forcePolicyPrompt,
            ToolName: "terminal",
            ToolCallId: context.ToolCallId,
            ForceOnce: forcePolicyPrompt,
            OneOperationOnly: forcePolicyPrompt,
            RequiresHumanConfirmation: forcePolicyPrompt || danger.IsMatch,
            RequiresPolicyConfirmation: forcePolicyPrompt);

        if (forcePolicyPrompt)
        {
            return await RequestCoreAsync(request, cancellationToken);
        }

        if (IsKeyApproved(context.SessionId, request.ApprovalKey)
            || context.IsCron
            || CurrentMode != ApprovalMode.Smart
            || _smartDecider is null)
        {
            return await RequestCoreAsync(request, cancellationToken);
        }

        SmartApprovalVerdict verdict;
        try
        {
            verdict = await _smartDecider.DecideAsync(
                new SmartApprovalInput(
                    context.SessionId,
                    ApprovalDisplayRedactor.Redact(command),
                    ApprovalDisplayRedactor.Redact(danger.Description!),
                    danger.Key!),
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            Interlocked.Increment(ref _smartFallbackCount);
            verdict = SmartApprovalVerdict.Escalate;
        }

        if (verdict == SmartApprovalVerdict.Approve)
        {
            return ApprovalDecision.AllowNotRequired();
        }

        if (verdict == SmartApprovalVerdict.Deny)
        {
            request = request with
            {
                AllowPermanent = false,
                SmartDenied = true,
            };
        }

        return await RequestCoreAsync(request, cancellationToken);
    }

    private static string ShortPolicyHash(string value)
        => string.IsNullOrWhiteSpace(value)
            ? "unknown"
            : value.Length <= 12 ? value : value[..12];

    public ValueTask<ApprovalDecision> RequestAsync(
        ApprovalRequest request,
        CancellationToken cancellationToken = default)
    {
        var policy = _declarativePolicy?.Evaluate(new DeclarativeApprovalPolicyRequest(
            request.SessionId, request.ToolName ?? "tool",
            request.CapabilityRequest is null ? "tool.invoke" : "capability.grant",
            request.IsCron, request.CapabilityRequest?.Capabilities ?? ExecutionCapability.None));
        if (policy?.Effect == DeclarativeApprovalEffect.Deny)
            return ValueTask.FromResult(new ApprovalDecision(false, ApprovalOutcome.UserDenyBlocked,
                $"BLOCKED by signed policy {ShortPolicyHash(policy.PolicyHash)}: {policy.Reason}",
                policy.DecisionId, DenyReason: policy.Reason));
        if (policy?.Effect == DeclarativeApprovalEffect.Prompt)
            request = request with
            {
                Description = $"Signed policy requires approval: {policy.Reason}",
                ForceOnce = true, OneOperationOnly = true, AllowPermanent = false,
                RequiresHumanConfirmation = true, RequiresPolicyConfirmation = true,
            };
        return RequestCoreAsync(request, cancellationToken);
    }

    public bool Respond(string requestId, ApprovalChoice choice, string? reason = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        if (!_pending.TryGetValue(requestId, out var pending))
        {
            return false;
        }

        var redactedReason = string.IsNullOrWhiteSpace(reason)
            ? null
            : SharedTrust.SecretRedactor.Redact(reason.Trim());
        var clippedReason = redactedReason is null
            ? null
            : redactedReason[..Math.Min(redactedReason.Length, 1000)];
        return pending.Completion.TrySetResult(new ApprovalResponse(choice, clippedReason));
    }

    public bool RespondForSession(
        string requestId,
        string sessionId,
        ApprovalChoice choice,
        string? reason = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (!_pending.TryGetValue(requestId, out var pending)
            || !string.Equals(pending.Request.SessionId, sessionId, StringComparison.Ordinal))
        {
            return false;
        }

        return Respond(requestId, choice, reason);
    }

    public void SetSessionYolo(string sessionId, bool enabled)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        lock (_stateGate)
        {
            var changed = enabled
                ? _sessionYolo.Add(sessionId)
                : _sessionYolo.Remove(sessionId);
            if (changed) NotifyPolicyChanged();
        }
    }

    private static TaskCompletionSource NewPolicySignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void NotifyPolicyChanged()
    {
        var previous = _policyChanged;
        _policyChanged = NewPolicySignal();
        previous.TrySetResult();
    }

    private Task ObservePolicyChanges()
    {
        lock (_stateGate) return _policyChanged.Task;
    }

    public void ClearSession(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        lock (_stateGate)
        {
            _sessionApprovals.Remove(sessionId);
            _sessionYolo.Remove(sessionId);
        }

        foreach (var pair in _pending.Where(
            pair => string.Equals(pair.Value.Request.SessionId, sessionId, StringComparison.Ordinal)))
        {
            pair.Value.Completion.TrySetResult(
                new ApprovalResponse(ApprovalChoice.Deny, "session ended"));
        }
    }

    public int CancelPendingTool(string toolName, string reason = "emergency stop")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        var cancelled = 0;
        foreach (var pair in _pending.Where(pair => string.Equals(
                     pair.Value.Request.ToolName,
                     toolName,
                     StringComparison.Ordinal)))
        {
            if (pair.Value.Completion.TrySetResult(new ApprovalResponse(ApprovalChoice.Deny, reason)))
            {
                cancelled++;
            }
        }

        return cancelled;
    }

    private async ValueTask<ApprovalDecision> RequestCoreAsync(
        ApprovalRequest request,
        CancellationToken cancellationToken)
    {
        request = NormalizeCapabilityRequest(request);
        ValidateRequest(request);
        await EnsureAllowlistLoadedAsync(cancellationToken);
        if (TryAllowRememberedRequest(request, out var remembered)) return remembered;
        if (TryAllowByCurrentMode(request, out var automatic)) return automatic;
        var gateKey = ApprovalCohortKey.From(request);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var lease = JoinApprovalGate(gateKey);
            try
            {
                if (lease.LeaderCompletion is not null)
                {
                    ApprovalDecision? decision = null;
                    try
                    {
                        decision = await RequestUnderGateAsync(request, cancellationToken);
                        return decision;
                    }
                    finally
                    {
                        CompleteApprovalAttempt(
                            lease.Gate,
                            lease.LeaderCompletion,
                            decision);
                    }
                }

                var sharedDecision = await lease.DecisionTask.WaitAsync(cancellationToken);
                if (sharedDecision is not null
                    && sharedDecision.Outcome is not (ApprovalOutcome.Once or ApprovalOutcome.NotRequired)
                    && sharedDecision.CapabilityGrant is null)
                {
                    RecordCoalescedDecision(request, sharedDecision);
                    if (sharedDecision.Approved) SafetyTwinRuntime.MarkPolicyAuthorized();
                    return sharedDecision;
                }

            }
            finally
            {
                ReleaseApprovalGate(gateKey, lease.Gate);
            }
        }
    }

    private ApprovalGateLease JoinApprovalGate(ApprovalCohortKey key)
    {
        lock (_approvalGateState)
        {
            if (!_approvalGates.TryGetValue(key, out var gate))
            {
                gate = new ApprovalGate();
                _approvalGates.Add(key, gate);
            }

            gate.Leases++;
            if (gate.ActiveCompletion is not null)
            {
                return new ApprovalGateLease(
                    gate,
                    gate.ActiveCompletion.Task,
                    LeaderCompletion: null);
            }

            var completion = new TaskCompletionSource<ApprovalDecision?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            gate.ActiveCompletion = completion;
            return new ApprovalGateLease(gate, completion.Task, completion);
        }
    }

    private void CompleteApprovalAttempt(
        ApprovalGate gate,
        TaskCompletionSource<ApprovalDecision?> completion,
        ApprovalDecision? decision)
    {
        lock (_approvalGateState)
        {
            if (ReferenceEquals(gate.ActiveCompletion, completion))
            {
                gate.ActiveCompletion = null;
            }

            completion.TrySetResult(decision);
        }
    }

    private void ReleaseApprovalGate(ApprovalCohortKey key, ApprovalGate gate)
    {
        lock (_approvalGateState)
        {
            gate.Leases--;
            if (gate.Leases > 0 || gate.ActiveCompletion is not null)
            {
                return;
            }

            _approvalGates.Remove(key);
        }
    }

    private void RecordCoalescedDecision(
        ApprovalRequest request,
        ApprovalDecision decision)
    {
        _telemetry?.RecordEvent(
            StandardEventKind.Approval,
            "approval.request",
            "coalesced",
            decision.Outcome.ToString(),
            request.SessionId,
            new Dictionary<string, object?>
            {
                ["approval.id"] = decision.RequestId,
                ["approval.kind"] = request.CapabilityRequest is null
                    ? "tool"
                    : "execution_capability",
                ["approval.coalesced"] = true,
                ["tool.name"] = request.ToolName,
            });
    }

    private async ValueTask<ApprovalDecision> RequestUnderGateAsync(
        ApprovalRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        await EnsureAllowlistLoadedAsync(cancellationToken);
        if (TryAllowRememberedRequest(request, out var remembered)) return remembered;
        if (TryAllowByCurrentMode(request, out var modeDecision)) return modeDecision;

        if (request.IsCron)
        {
            if (!request.OneOperationOnly
                && !request.ForceOnce
                && _options.CronMode == CronApprovalMode.Approve)
            {
                SafetyTwinRuntime.MarkPolicyAuthorized();
                return ApprovalDecision.AllowNotRequired();
            }
            return new ApprovalDecision(
                false,
                ApprovalOutcome.CronDenied,
                "BLOCKED: approval is required, but this cron run has no user present. " +
                "approvals.cron_mode is deny.",
                request.ApprovalKey);
        }

        var requestId = Guid.NewGuid().ToString("N");
        var pending = new PendingApproval(request);
        if (!_pending.TryAdd(requestId, pending))
        {
            return new ApprovalDecision(
                false,
                ApprovalOutcome.Denied,
                "BLOCKED: could not create an approval request.",
                request.ApprovalKey);
        }

        ApprovalDecision? finalDecision = null;
        try
        {
            try
            {
                await PublishRequestAsync(requestId, request, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return new ApprovalDecision(
                    false,
                    ApprovalOutcome.Denied,
                    "BLOCKED: failed to publish the approval request.",
                    request.ApprovalKey,
                    requestId);
            }

            var response = await WaitForResponseAsync(
                requestId, pending, cancellationToken);

            finalDecision = await ApplyResponseAsync(requestId, request, response, cancellationToken);
            return finalDecision;
        }
        finally
        {
            _pending.TryRemove(requestId, out _);
            var completed = pending.Completion.Task.IsCompletedSuccessfully
                ? pending.Completion.Task.Result
                : null;
            var resolved = completed is not null
                && completed.AutomaticDecision?.Outcome != ApprovalOutcome.TimedOut;
            var resolution = !resolved ? "expired"
                : completed!.AutomaticDecision is { } automatic ? (automatic.Approved ? "policy_allowed" : "policy_denied")
                : completed.Choice.ToString();
            _telemetry?.RecordEvent(
                StandardEventKind.Approval,
                "approval.request",
                "complete",
                resolution,
                request.SessionId,
                new Dictionary<string, object?>
                {
                    ["approval.id"] = requestId,
                    ["approval.kind"] = request.CapabilityRequest is null
                        ? "tool"
                        : "execution_capability",
                    ["tool.name"] = request.ToolName,
                });
            _telemetry?.RecordEvent(
                StandardEventKind.Approval,
                "approval.request",
                "complete",
                resolution,
                request.SessionId,
                new Dictionary<string, object?>
                {
                    ["approval.id"] = requestId,
                    ["approval.kind"] = request.CapabilityRequest is null
                        ? "tool"
                        : "execution_capability",
                    ["tool.name"] = request.ToolName,
                },
                TelemetryPurpose.EnterpriseAudit);
            try
            {
                await _events.PublishAsync(
                    new AgentEvent(
                        AgentEventType.ApprovalExpire,
                        request.SessionId,
                        ToElement(new JsonObject
                        {
                            ["request_id"] = requestId,
                            ["status"] = resolved ? "resolved" : "expired",
                            ["approved"] = finalDecision?.Approved ?? false,
                        })),
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    private async Task<ApprovalResponse> WaitForResponseAsync(
        string requestId,
        PendingApproval pending,
        CancellationToken cancellationToken)
    {
        var request = pending.Request;
        var timeoutResponse = new ApprovalResponse(ApprovalChoice.Deny, null,
            new ApprovalDecision(false, ApprovalOutcome.TimedOut,
                "BLOCKED: approval timed out without a response. Silence is not consent.",
                request.ApprovalKey, requestId));
        var timeout = _options.Timeout == Timeout.InfiniteTimeSpan
            ? Timeout.InfiniteTimeSpan : _options.Timeout < TimeSpan.Zero ? TimeSpan.Zero : _options.Timeout;
        using var timer = timeout == Timeout.InfiniteTimeSpan ? null : _timeProvider.CreateTimer(
            _ => pending.Completion.TrySetResult(timeoutResponse),
            null, timeout, Timeout.InfiniteTimeSpan);
        if (timeout == TimeSpan.Zero) pending.Completion.TrySetResult(timeoutResponse);

        while (!pending.Completion.Task.IsCompleted)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var policyChanged = ObservePolicyChanges();
            if (TryAllowRememberedRequest(request, out var decision)
                || TryAllowByCurrentMode(request, out decision))
            {
                pending.Completion.TrySetResult(new(decision.Approved ? ApprovalChoice.Once : ApprovalChoice.Deny, null,
                    decision with { ApprovalKey = request.ApprovalKey, RequestId = requestId }));
            }
            else
            {
                await Task.WhenAny(pending.Completion.Task, policyChanged)
                    .WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return await pending.Completion.Task.ConfigureAwait(false);
    }

    private bool TryAllowRememberedRequest(ApprovalRequest request, out ApprovalDecision decision)
    {
        decision = default!;
        if (request.OneOperationOnly || request.ForceOnce || request.RequiresPolicyConfirmation
            || request.CapabilityRequest is not null || !IsKeyApproved(request.SessionId, request.ApprovalKey))
            return false;
        SafetyTwinRuntime.MarkPolicyAuthorized();
        decision = new ApprovalDecision(true, ApprovalOutcome.NotRequired, "Allowed by the remembered scope.", request.ApprovalKey);
        return true;
    }

    private bool TryAllowByCurrentMode(ApprovalRequest request, out ApprovalDecision decision)
    {
        decision = default!;
        if (request.IsCron || (CurrentMode != ApprovalMode.FullAccess && !IsBypassActive(request.SessionId)))
            return false;

        var fullAccess = IsFullAccess;
        if (request.RequiresPolicyConfirmation || (!fullAccess && (request.OneOperationOnly || request.RequiresHumanConfirmation
            || (SafetyTwinRuntime.CurrentPlan is { } plan && PlanRequiresHumanConfirmation(plan)))))
        {
            decision = new ApprovalDecision(false, ApprovalOutcome.Denied,
                "This protected operation requires an explicit manual approval. Automatic mode did not run it.",
                request.ApprovalKey);
            return true;
        }

        if (request.CapabilityRequest is { } capabilities)
        {
            var unrestrictedGrant = fullAccess && IsUnrestrictedFullAccess
                && capabilities.BaseProfileId == ExecutionProfile.WorkspaceWriteProfileId;
            if (!unrestrictedGrant && !CanAutomaticallyIssueFullAccessGrant(capabilities.Capabilities))
            {
                decision = new ApprovalDecision(false, ApprovalOutcome.Denied,
                    "This elevated capability requires explicit manual approval.", request.ApprovalKey);
                return true;
            }
            try
            {
                var grant = _executionGrantAuthority.IssueApproved(capabilities, $"automatic:{Guid.NewGuid():N}",
                    unrestricted: unrestrictedGrant);
                SafetyTwinRuntime.MarkPolicyAuthorized();
                decision = new ApprovalDecision(true, ApprovalOutcome.NotRequired,
                    "Allowed by automatic approval policy.", request.ApprovalKey, CapabilityGrant: grant);
                return true;
            }
            catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
            {
                decision = new ApprovalDecision(false, ApprovalOutcome.Denied,
                    "The requested scoped execution grant could not be issued.", request.ApprovalKey);
                return true;
            }
        }

        SafetyTwinRuntime.MarkPolicyAuthorized();
        decision = new ApprovalDecision(true, ApprovalOutcome.NotRequired,
            "Allowed by automatic approval policy.", request.ApprovalKey);
        return true;
    }

    private async ValueTask<ApprovalDecision> ApplyResponseAsync(
        string requestId,
        ApprovalRequest request,
        ApprovalResponse response,
        CancellationToken cancellationToken)
    {
        if (response.AutomaticDecision is { } automaticDecision) return automaticDecision;

        if (request.OneOperationOnly
            && response.Choice is not ApprovalChoice.Once and not ApprovalChoice.Deny)
        {
            return new ApprovalDecision(
                false,
                ApprovalOutcome.Denied,
                "BLOCKED: this protected operation can only be approved once by a present user.",
                request.ApprovalKey,
                requestId);
        }

        if (request.CapabilityRequest is not null
            && response.Choice is ApprovalChoice.Session
                or ApprovalChoice.Always
                or ApprovalChoice.SessionAll)
        {
            return new ApprovalDecision(
                false,
                ApprovalOutcome.Denied,
                "BLOCKED: elevated capabilities can only be approved once for this exact tool call.",
                request.ApprovalKey,
                requestId);
        }

        if ((request.SmartDenied || request.ForceOnce)
            && response.Choice is ApprovalChoice.Session or ApprovalChoice.Always)
        {
            response = response with { Choice = ApprovalChoice.Once };
        }

        switch (response.Choice)
        {
            case ApprovalChoice.Once:
            {
                ExecutionCapabilityGrant? capabilityGrant = null;
                if (request.CapabilityRequest is not null)
                {
                    try
                    {
                        capabilityGrant = _executionGrantAuthority.IssueApproved(
                            request.CapabilityRequest,
                            requestId);
                    }
                    catch (Exception exception) when (
                        exception is ArgumentException
                            or IOException
                            or NotSupportedException
                            or UnauthorizedAccessException)
                    {
                        return new ApprovalDecision(
                            false,
                            ApprovalOutcome.Denied,
                            "BLOCKED: the one-time execution grant could not be issued.",
                            request.ApprovalKey,
                            requestId);
                    }
                }

                return new ApprovalDecision(
                    true,
                    ApprovalOutcome.Once,
                    ApprovalKey: request.ApprovalKey,
                    RequestId: requestId,
                    CapabilityGrant: capabilityGrant);
            }

            case ApprovalChoice.Session:
                ApproveForSession(request.SessionId, request.ApprovalKey);
                return new ApprovalDecision(
                    true,
                    ApprovalOutcome.Session,
                    ApprovalKey: request.ApprovalKey,
                    RequestId: requestId);

            case ApprovalChoice.SessionAll:
                ApproveForSession(request.SessionId, request.ApprovalKey);
                SetSessionYolo(request.SessionId, true);
                SafetyTwinRuntime.MarkPolicyAuthorized();
                return new ApprovalDecision(
                    true,
                    ApprovalOutcome.Session,
                    "Approvals are disabled for the rest of this session.",
                    request.ApprovalKey,
                    requestId);

            case ApprovalChoice.Always when request.AllowPermanent:
                ApproveForSession(request.SessionId, request.ApprovalKey);
                if (await PersistPermanentAsync(request.ApprovalKey, cancellationToken))
                {
                    return new ApprovalDecision(
                        true,
                        ApprovalOutcome.Always,
                        ApprovalKey: request.ApprovalKey,
                        RequestId: requestId);
                }

                return new ApprovalDecision(
                    true,
                    ApprovalOutcome.Session,
                    "Permanent approval could not be saved; approval applies to this session only.",
                    request.ApprovalKey,
                    requestId);

            case ApprovalChoice.Always:
                ApproveForSession(request.SessionId, request.ApprovalKey);
                return new ApprovalDecision(
                    true,
                    ApprovalOutcome.Session,
                    ApprovalKey: request.ApprovalKey,
                    RequestId: requestId);

            default:
                return new ApprovalDecision(
                    false,
                    ApprovalOutcome.Denied,
                    "BLOCKED: the user denied this action. Do not retry it through another path.",
                    request.ApprovalKey,
                    requestId,
                    response.Reason);
        }
    }

    private static bool CanAutomaticallyIssueFullAccessGrant(
        ExecutionCapability capabilities) =>
        (capabilities & (ExecutionCapability.HostWrite
                         | ExecutionCapability.Docker
                         | ExecutionCapability.Wsl2)) == ExecutionCapability.None;

    private static bool PlanRequiresHumanConfirmation(SafetyTwinPlan plan) =>
        plan.Risk == SafetyTwinRisk.Critical
        || plan.Effects.Any(effect =>
            effect.Risk == SafetyTwinRisk.Critical
            || effect.Reversibility == SafetyTwinReversibility.Irreversible
            || IsDestructiveEffectOperation(effect.Operation));

    private static bool IsDestructiveEffectOperation(string operation) =>
        operation.Trim().ToLowerInvariant() is
            "delete"
            or "remove"
            or "drop"
            or "truncate"
            or "format"
            or "wipe"
            or "erase"
            or "shutdown"
            or "reboot"
            or "poweroff"
            or "kill";

    private bool IsBypassActive(string sessionId)
    {
        if (CurrentMode == ApprovalMode.FullAccess)
        {
            return false;
        }
        if ((_turnMode.Value is null && _options.ProcessYolo) || CurrentMode == ApprovalMode.Off)
        {
            return true;
        }

        lock (_stateGate)
        {
            return _sessionYolo.Contains(sessionId);
        }
    }

    private ApprovalMode CurrentMode => _turnMode.Value ?? (ApprovalMode)Volatile.Read(ref _mode);

    private bool IsKeyApproved(string sessionId, string key)
    {
        var aliases = ApprovalCommandPolicy.ApprovalKeyAliases(key);
        lock (_stateGate)
        {
            return aliases.Any(_permanentApprovals.Contains)
                || (_sessionApprovals.TryGetValue(sessionId, out var approvals)
                    && aliases.Any(approvals.Contains));
        }
    }

    private void ApproveForSession(string sessionId, string key)
    {
        lock (_stateGate)
        {
            if (!_sessionApprovals.TryGetValue(sessionId, out var approvals))
            {
                approvals = new HashSet<string>(StringComparer.Ordinal);
                _sessionApprovals.Add(sessionId, approvals);
            }

            if (approvals.Add(key)) NotifyPolicyChanged();
        }
    }

    private async Task EnsureAllowlistLoadedAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _allowlistLoaded))
        {
            return;
        }

        await _allowlistGate.WaitAsync(cancellationToken);
        try
        {
            if (_allowlistLoaded)
            {
                return;
            }

            try
            {
                var stored = await _allowlistStore.LoadAsync(cancellationToken);
                lock (_stateGate)
                {
                    _permanentApprovals.UnionWith(stored);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
            }

            Volatile.Write(ref _allowlistLoaded, true);
        }
        finally
        {
            _allowlistGate.Release();
        }
    }

    private async Task<bool> PersistPermanentAsync(
        string approvalKey,
        CancellationToken cancellationToken)
    {
        await _allowlistGate.WaitAsync(cancellationToken);
        try
        {
            HashSet<string> snapshot;
            bool added;
            lock (_stateGate)
            {
                added = _permanentApprovals.Add(approvalKey);
                snapshot = new HashSet<string>(_permanentApprovals, StringComparer.Ordinal);
            }

            try
            {
                await _allowlistStore.SaveAsync(snapshot, cancellationToken);
                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                if (added)
                {
                    lock (_stateGate)
                    {
                        _permanentApprovals.Remove(approvalKey);
                    }
                }

                throw;
            }
            catch
            {
                if (added)
                {
                    lock (_stateGate)
                    {
                        _permanentApprovals.Remove(approvalKey);
                    }
                }

                return false;
            }
        }
        finally
        {
            _allowlistGate.Release();
        }
    }

    private IReadOnlySet<string> SnapshotPermanentApprovals()
    {
        lock (_stateGate)
        {
            return new HashSet<string>(_permanentApprovals, StringComparer.Ordinal);
        }
    }

    private async ValueTask PublishRequestAsync(
        string requestId,
        ApprovalRequest request,
        CancellationToken cancellationToken)
    {
        _telemetry?.RecordEvent(
            StandardEventKind.Approval,
            "approval.request",
            "pending",
            "waiting",
            request.SessionId,
            new Dictionary<string, object?>
            {
                ["approval.id"] = requestId,
                ["approval.kind"] = request.CapabilityRequest is null
                    ? "tool"
                    : "execution_capability",
                ["tool.name"] = request.ToolName,
            });
        _telemetry?.RecordEvent(
            StandardEventKind.Approval,
            "approval.request",
            "pending",
            "waiting",
            request.SessionId,
            new Dictionary<string, object?>
            {
                ["approval.id"] = requestId,
                ["approval.kind"] = request.CapabilityRequest is null
                    ? "tool"
                    : "execution_capability",
                ["tool.name"] = request.ToolName,
            },
            TelemetryPurpose.EnterpriseAudit);
        SafetyTwinRuntime.MarkApprovalPresented();
        var allowsSessionWide = request.CapabilityRequest is null;
        var choices = request.OneOperationOnly
            ? new JsonArray("once", "deny")
            : request.SmartDenied || request.ForceOnce
            ? allowsSessionWide
                ? new JsonArray("once", "sessionall", "deny")
                : new JsonArray("once", "deny")
            : request.AllowPermanent
                ? new JsonArray("sessionall", "session", "once", "always", "deny")
                : new JsonArray("sessionall", "session", "once", "deny");
        var payload = new JsonObject
        {
            ["request_id"] = requestId,
            ["command"] = ApprovalDisplayRedactor.Redact(request.DisplayTarget),
            ["description"] = ApprovalDisplayRedactor.Redact(request.Description),
            ["pattern_key"] = request.ApprovalKey,
            ["choices"] = choices,
            ["allow_permanent"] = request.AllowPermanent
                                    && !request.SmartDenied
                                    && !request.ForceOnce
                                    && !request.OneOperationOnly,
            ["timeout_seconds"] = Math.Max(0, (int)_options.Timeout.TotalSeconds),
        };
        if (request.SmartDenied)
        {
            payload["smart_denied"] = true;
        }
        if (request.ForceOnce)
        {
            payload["forced_once"] = true;
        }
        if (request.OneOperationOnly)
        {
            payload["one_operation_only"] = true;
        }
        if (request.RequiresHumanConfirmation)
        {
            payload["human_confirmation_required"] = true;
        }
        if (!string.IsNullOrWhiteSpace(request.ToolName))
        {
            payload["tool_name"] = request.ToolName;
        }

        if (!string.IsNullOrWhiteSpace(request.ToolCallId))
        {
            payload["tool_call_id"] = request.ToolCallId;
        }

        if (SafetyTwinRuntime.CurrentPlan is { HasSideEffects: true } safetyTwinPlan)
        {
            payload["safety_twin"] = SafetyTwinJson.ToApprovalPayload(safetyTwinPlan);
        }

        if (request.CapabilityRequest is { } capabilityRequest)
        {
            var capabilities = new JsonArray();
            foreach (var capability in CapabilityNames(capabilityRequest.Capabilities))
            {
                capabilities.Add(capability);
            }

            payload["request_kind"] = "execution_capability";
            payload["capabilities"] = capabilities;
            payload["grant_scope"] = "single_tool_call";
            payload["workspace"] = ApprovalDisplayRedactor.Redact(
                capabilityRequest.WorkspaceRoot);
            payload["cwd"] = ApprovalDisplayRedactor.Redact(
                capabilityRequest.WorkingDirectory);
            payload["base_profile"] = ApprovalDisplayRedactor.Redact(
                capabilityRequest.BaseProfileId);
            if (capabilityRequest.MaximumLeaseLifetime is { } maximumLeaseLifetime)
            {
                payload["maximum_lease_seconds"] = checked((long)Math.Ceiling(
                    maximumLeaseLifetime.TotalSeconds));
            }
        }

        await _events.PublishAsync(
            new AgentEvent(
                AgentEventType.ApprovalRequest,
                request.SessionId,
                ToElement(payload)),
            cancellationToken);
    }

    private static JsonElement ToElement(JsonObject payload)
    {
        using var document = JsonDocument.Parse(payload.ToJsonString());
        return document.RootElement.Clone();
    }

    private static ApprovalRequest NormalizeCapabilityRequest(ApprovalRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.OneOperationOnly)
        {
            request = request with
            {
                AllowPermanent = false,
                ForceOnce = true,
                RequiresHumanConfirmation = true,
            };
        }

        if (request.CapabilityRequest is not { } capabilityRequest)
        {
            return request;
        }

        var normalized = capabilityRequest.NormalizeAndValidate();
        if (!string.Equals(request.SessionId, normalized.SessionId, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "The capability request session does not match the approval request.",
                nameof(request));
        }
        if (!string.IsNullOrWhiteSpace(request.ToolName)
            && !string.Equals(request.ToolName, normalized.ToolName, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "The capability request tool name does not match the approval request.",
                nameof(request));
        }
        if (!string.IsNullOrWhiteSpace(request.ToolCallId)
            && !string.Equals(request.ToolCallId, normalized.ToolCallId, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "The capability request tool call does not match the approval request.",
                nameof(request));
        }

        return request with
        {
            ApprovalKey = BuildCapabilityApprovalKey(normalized),
            AllowPermanent = false,
            ToolName = normalized.ToolName,
            ToolCallId = normalized.ToolCallId,
            ForceOnce = true,
            CapabilityRequest = normalized,
        };
    }

    private static string BuildCapabilityApprovalKey(ExecutionCapabilityRequest request) =>
        $"execution-capability:{request.ToolName}:{request.ToolCallId}:{(int)request.Capabilities}";

    private static string FormatCapabilities(ExecutionCapability capabilities) =>
        string.Join(", ", CapabilityNames(capabilities));

    private static IEnumerable<string> CapabilityNames(ExecutionCapability capabilities)
    {
        if (capabilities.HasFlag(ExecutionCapability.Network))
        {
            yield return "network";
        }
        if (capabilities.HasFlag(ExecutionCapability.HostRead))
        {
            yield return "host_read";
        }
        if (capabilities.HasFlag(ExecutionCapability.HostWrite))
        {
            yield return "host_write";
        }
        if (capabilities.HasFlag(ExecutionCapability.Docker))
        {
            yield return "docker";
        }
        if (capabilities.HasFlag(ExecutionCapability.Wsl2))
        {
            yield return "wsl2";
        }
    }

    private static void ValidateRequest(ApprovalRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ApprovalKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Description);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.DisplayTarget);
    }

    private sealed record ApprovalResponse(
        ApprovalChoice Choice, string? Reason, ApprovalDecision? AutomaticDecision = null);

    private sealed class PendingApproval
    {
        public PendingApproval(ApprovalRequest request)
        {
            Request = request;
            Completion = new TaskCompletionSource<ApprovalResponse>(
                TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public ApprovalRequest Request { get; }

        public TaskCompletionSource<ApprovalResponse> Completion { get; }
    }

    private readonly record struct ApprovalCohortKey(
        string SessionId,
        string ApprovalKey,
        string Description,
        string DisplayTarget,
        bool IsCron,
        bool AllowPermanent,
        string ToolName,
        bool SmartDenied,
        bool ForceOnce,
        bool OneOperationOnly,
        bool HasCapabilityRequest,
        bool RequiresHumanConfirmation,
        bool IsInAppOperation,
        bool RequiresPolicyConfirmation)
    {
        public static ApprovalCohortKey From(ApprovalRequest request) => new(
            request.SessionId,
            request.ApprovalKey,
            request.OneOperationOnly || request.ForceOnce || request.RequiresHumanConfirmation || request.CapabilityRequest is not null ? request.Description : string.Empty,
            request.OneOperationOnly || request.ForceOnce || request.RequiresHumanConfirmation || request.CapabilityRequest is not null ? request.DisplayTarget : string.Empty,
            request.IsCron,
            request.AllowPermanent,
            request.OneOperationOnly || request.ForceOnce || request.RequiresHumanConfirmation || request.CapabilityRequest is not null ? request.ToolName ?? string.Empty : string.Empty,
            request.SmartDenied,
            request.ForceOnce,
            request.OneOperationOnly,
            request.CapabilityRequest is not null,
            request.RequiresHumanConfirmation,
            request.IsInAppOperation,
            request.RequiresPolicyConfirmation);
    }

    private sealed record ApprovalGateLease(
        ApprovalGate Gate,
        Task<ApprovalDecision?> DecisionTask,
        TaskCompletionSource<ApprovalDecision?>? LeaderCompletion);

    private sealed class ApprovalGate
    {
        public int Leases { get; set; }

        public TaskCompletionSource<ApprovalDecision?>? ActiveCompletion { get; set; }
    }
}

internal static class ApprovalDisplayRedactor
{
    public static string Redact(string value) => SharedTrust.SecretRedactor.Redact(value);
}
