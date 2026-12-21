using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using LLATIA.Agent.Approvals;
using LLATIA.Agent.Engine;

namespace LLATIA.Agent.SafetyTwin;

public interface ISafetyTwinDispatcher
{
    bool HasSafetyTwin { get; }
}

public sealed class SafetyTwinToolDispatcher :
    IToolDispatcher,
    IToolPreflightDispatcher,
    IToolParallelismDispatcher,
    ISafetyTwinDispatcher,
    IToolCatalogVersionProvider
{
    private static readonly TimeSpan PreparedLifetime = TimeSpan.FromSeconds(45);
    private readonly IToolDispatcher _inner;
    private readonly SafetyTwinCoordinator _coordinator;
    private readonly IApprovalPipeline? _approvals;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<PreparedKey, PreparedInvocation> _prepared = new();

    public SafetyTwinToolDispatcher(
        IToolDispatcher inner,
        SafetyTwinCoordinator coordinator,
        IApprovalPipeline? approvals = null,
        TimeProvider? timeProvider = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _approvals = approvals;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public bool HasSafetyTwin => true;

    public IReadOnlyList<JsonObject> Schemas => _inner.Schemas;

    public bool TryGetCatalogVersion(out long version)
    {
        if (_inner is IToolCatalogVersionProvider versioned)
        {
            return versioned.TryGetCatalogVersion(out version);
        }

        version = 0;
        return false;
    }

    public async ValueTask<ToolResult?> PrepareAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        if (!_coordinator.Enabled)
        {
            return _inner is IToolPreflightDispatcher disabledPreflight
                ? await disabledPreflight.PrepareAsync(call, context, cancellationToken)
                    .ConfigureAwait(false)
                : null;
        }

        await PrunePreparedAsync().ConfigureAwait(false);
        var invocation = _coordinator.CreateInvocation(call, context);
        try
        {
            await _coordinator.PersistPreparedAsync(invocation, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return Error(
                "safety_twin_journal",
                "Safety Twin could not durably prepare the impact receipt. The tool was not started.");
        }

        if (invocation.Plan.OmittedEffects > 0)
        {
            var blocked = await FinalizeBestEffortAsync(
                invocation,
                SafetyTwinReceiptStatus.Blocked,
                "plan_too_large").ConfigureAwait(false);
            return Error(
                "safety_twin_plan_too_large",
                $"Safety Twin found {invocation.Plan.OmittedEffects} effect(s) beyond the 32-effect approval bound. Split the operation; nothing was started.",
                blocked);
        }

        if (IsUnobservableProcessContinuation(call) && !(_approvals?.IsUnrestrictedFullAccess == true && !context.IsCron))
        {
            var blocked = await FinalizeBestEffortAsync(
                invocation,
                SafetyTwinReceiptStatus.Blocked,
                "observation_unavailable").ConfigureAwait(false);
            return Error(
                "safety_twin_observation_unavailable",
                "Safety Twin cannot verify side effects triggered through a long-lived process stdin. The input was not sent.",
                blocked);
        }

        if (HasUnobservableProcessCapability(call, out var unavailableCapability)
            && !(_approvals?.IsUnrestrictedFullAccess == true && !context.IsCron))
        {
            var blocked = await FinalizeBestEffortAsync(
                invocation,
                SafetyTwinReceiptStatus.Blocked,
                "observation_unavailable").ConfigureAwait(false);
            return Error(
                "safety_twin_observation_unavailable",
                $"Safety Twin cannot verify a shell process with the '{unavailableCapability}' capability. Nothing was started.",
                blocked);
        }

        ToolResult? rejected;
        using (SafetyTwinRuntime.Enter(invocation))
        {
            try
            {
                rejected = _inner is IToolPreflightDispatcher preflight
                    ? await preflight.PrepareAsync(call, context, cancellationToken)
                        .ConfigureAwait(false)
                    : null;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await ReleaseInnerAsync(call, context).ConfigureAwait(false);
                await FinalizeBestEffortAsync(
                    invocation,
                    SafetyTwinReceiptStatus.Failed,
                    "cancelled").ConfigureAwait(false);
                throw;
            }
            catch (SafetyTwinViolationException)
            {
                await ReleaseInnerAsync(call, context).ConfigureAwait(false);
                await FinalizeBestEffortAsync(
                    invocation,
                    SafetyTwinReceiptStatus.Blocked,
                    "safety_overrun").ConfigureAwait(false);
                return Error(
                    "safety_twin_overrun",
                    "Safety Twin blocked an undeclared effect during preflight.");
            }
            catch
            {
                await ReleaseInnerAsync(call, context).ConfigureAwait(false);
                await FinalizeBestEffortAsync(
                    invocation,
                    SafetyTwinReceiptStatus.Failed,
                    "failed").ConfigureAwait(false);
                return Error(
                    "safety_twin_preflight",
                    "Safety Twin preflight failed before the tool started.");
            }
        }

        if (invocation.UnplannedEffects > 0)
        {
            await ReleaseInnerAsync(call, context).ConfigureAwait(false);
            var blocked = await FinalizeBestEffortAsync(
                invocation,
                SafetyTwinReceiptStatus.Blocked,
                "safety_overrun").ConfigureAwait(false);
            return Error(
                "safety_twin_overrun",
                "Safety Twin blocked an undeclared effect during preflight.",
                blocked);
        }

        if (rejected is not null)
        {
            await FinalizeBestEffortAsync(
                invocation,
                SafetyTwinReceiptStatus.Rejected,
                "approval_denied").ConfigureAwait(false);
            return rejected;
        }

        if (invocation.Plan.Risk >= SafetyTwinRisk.High
            && invocation.Plan.HasSideEffects
            && !invocation.ApprovalPresented
            && !invocation.PolicyAuthorized
            && !context.SafetyTwinPolicyAuthorized)
        {
            if (_approvals is null)
            {
                await ReleaseInnerAsync(call, context).ConfigureAwait(false);
                await FinalizeBestEffortAsync(
                    invocation,
                    SafetyTwinReceiptStatus.Blocked,
                    "approval_denied").ConfigureAwait(false);
                return Error(
                    "safety_twin_approval",
                    "A high-risk Safety Twin plan has no approval boundary. The tool was not started.");
            }

            ApprovalDecision decision;
            try
            {
                using (SafetyTwinRuntime.Enter(invocation))
                {
                    decision = await _approvals.RequestAsync(
                        new ApprovalRequest(
                            context.SessionId,
                            "safety-twin:" + invocation.Plan.PlanId,
                            "Approve the structured Safety Twin impact plan",
                            $"Plan {invocation.Plan.PlanId} · {invocation.Plan.Effects.Count} effect(s) · {invocation.Plan.RiskText}",
                            IsCron: context.IsCron,
                            AllowPermanent: false,
                            ToolName: call.Name,
                            ToolCallId: call.Id,
                            ForceOnce: true),
                        cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await ReleaseInnerAsync(call, context).ConfigureAwait(false);
                await FinalizeBestEffortAsync(
                    invocation,
                    SafetyTwinReceiptStatus.Failed,
                    "cancelled").ConfigureAwait(false);
                throw;
            }
            catch
            {
                await ReleaseInnerAsync(call, context).ConfigureAwait(false);
                await FinalizeBestEffortAsync(
                    invocation,
                    SafetyTwinReceiptStatus.Failed,
                    "failed").ConfigureAwait(false);
                return Error(
                    "safety_twin_approval",
                    "Safety Twin approval could not be completed. The tool was not started.");
            }
            if (!decision.Approved)
            {
                await ReleaseInnerAsync(call, context).ConfigureAwait(false);
                await FinalizeBestEffortAsync(
                    invocation,
                    SafetyTwinReceiptStatus.Rejected,
                    "approval_denied").ConfigureAwait(false);
                return Error(
                    "safety_twin_approval",
                    decision.Message ?? "Safety Twin approval was denied.");
            }
        }

        var key = PreparedKey.For(call, context, invocation.Plan.PlanId);
        if (_prepared.TryGetValue(key, out var prior))
        {
            _prepared.TryRemove(new KeyValuePair<PreparedKey, PreparedInvocation>(key, prior));
            await FinalizeBestEffortAsync(
                prior.Invocation,
                SafetyTwinReceiptStatus.Unknown,
                "failed").ConfigureAwait(false);
        }
        _prepared[key] = new PreparedInvocation(
            invocation,
            call,
            context,
            _timeProvider.GetUtcNow());
        return null;
    }

    public async ValueTask<ToolResult> ExecuteAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        if (!_coordinator.Enabled)
        {
            return await _inner.ExecuteAsync(call, context, cancellationToken)
                .ConfigureAwait(false);
        }

        var plan = SafetyTwinPlanner.Create(call, context, _timeProvider);
        var key = PreparedKey.For(call, context, plan.PlanId);
        if (!_prepared.TryRemove(key, out var prepared))
        {
            var rejected = await PrepareAsync(call, context, cancellationToken)
                .ConfigureAwait(false);
            if (rejected is not null)
            {
                return rejected;
            }
            if (!_prepared.TryRemove(key, out prepared))
            {
                return Error(
                    "safety_twin_preparation",
                    "Safety Twin preparation could not be consumed. The tool was not started.");
            }
        }

        var invocation = prepared.Invocation;
        var requiresWorkspaceObservation = RequiresWorkspaceObservation(call, invocation.Plan);
        using var workspaceObserver = SafetyTwinWorkspaceObserver.TryStart(invocation);
        if (requiresWorkspaceObservation && workspaceObserver is null)
        {
            await ReleaseInnerAsync(call, context).ConfigureAwait(false);
            var blocked = await FinalizeBestEffortAsync(
                invocation,
                SafetyTwinReceiptStatus.Blocked,
                "observation_unavailable").ConfigureAwait(false);
            return Error(
                "safety_twin_observation_unavailable",
                "Safety Twin could not start its bounded workspace observer. Nothing was started.",
                blocked);
        }

        var workspaceObservationHealthy = true;
        ToolResult result;
        try
        {
            using (SafetyTwinRuntime.Enter(invocation))
            {
                result = await _inner.ExecuteAsync(call, context, cancellationToken)
                    .ConfigureAwait(false);
                workspaceObservationHealthy = workspaceObserver?.Commit(invocation) ?? true;
                if (!result.IsError)
                {
                    invocation.CommitSuccessfulResult(call.Name);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            workspaceObservationHealthy = workspaceObserver?.Commit(invocation) ?? true;
            await FinalizeBestEffortAsync(
                invocation,
                !workspaceObservationHealthy || invocation.HasObservedFileMutation || invocation.ObservationLimited
                    ? SafetyTwinReceiptStatus.Unknown
                    : SafetyTwinReceiptStatus.Failed,
                !workspaceObservationHealthy
                    ? "observation_unavailable"
                    : invocation.HasObservedFileMutation
                    ? "partial_outcome_unknown"
                    : "cancelled").ConfigureAwait(false);
            throw;
        }
        catch (SafetyTwinViolationException)
        {
            workspaceObservationHealthy = workspaceObserver?.Commit(invocation) ?? true;
            var blocked = await FinalizeBestEffortAsync(
                invocation,
                SafetyTwinReceiptStatus.Blocked,
                "safety_overrun").ConfigureAwait(false);
            return Error(
                "safety_twin_overrun",
                "Safety Twin blocked an undeclared effect before it started.",
                blocked);
        }
        catch
        {
            workspaceObservationHealthy = workspaceObserver?.Commit(invocation) ?? true;
            await FinalizeBestEffortAsync(
                invocation,
                !workspaceObservationHealthy || invocation.HasObservedFileMutation || invocation.ObservationLimited
                    ? SafetyTwinReceiptStatus.Unknown
                    : SafetyTwinReceiptStatus.Failed,
                !workspaceObservationHealthy
                    ? "observation_unavailable"
                    : invocation.HasObservedFileMutation
                    ? "partial_outcome_unknown"
                    : "failed").ConfigureAwait(false);
            throw;
        }

        var externalOutcomeUnknown = result.IsError && invocation.ExternalAttempted;
        var partialFileOutcomeUnknown = result.IsError && invocation.HasObservedFileMutation;
        var backgroundRunning = !result.IsError && IsOpenEndedBackground(call);
        var processObservationLimited = invocation.ObservationLimited || !result.IsError && (HasNetworkCapability(call) || invocation.UnrestrictedProcess);
        var status = invocation.UnplannedEffects > 0
            ? SafetyTwinReceiptStatus.Blocked
            : !workspaceObservationHealthy
                || externalOutcomeUnknown
                || partialFileOutcomeUnknown
                || backgroundRunning
                || processObservationLimited
                ? SafetyTwinReceiptStatus.Unknown
                : result.IsError
                ? SafetyTwinReceiptStatus.Failed
                : SafetyTwinReceiptStatus.Completed;
        var outcome = invocation.UnplannedEffects > 0
            ? "safety_overrun"
            : !workspaceObservationHealthy
                ? "observation_unavailable"
                : externalOutcomeUnknown
                ? "external_outcome_unknown"
                : partialFileOutcomeUnknown
                    ? "partial_outcome_unknown"
                : backgroundRunning
                    ? "background_running"
                    : processObservationLimited
                        ? invocation.ObservationLimited ? "extension_observation_limited" : invocation.UnrestrictedProcess ? "host_process_observation_limited" : "network_process_observation_limited"
                    : result.IsError ? "tool_error" : "ok";
        SafetyTwinReceipt receipt;
        try
        {
            receipt = await _coordinator.FinalizeAsync(invocation, status, outcome)
                .ConfigureAwait(false);
        }
        catch
        {
            receipt = _coordinator.PublishUnknown(invocation, "journal_unavailable");
            return Error(
                "safety_twin_journal",
                "The tool returned, but Safety Twin could not finalize its durable receipt. The outcome is unknown; inspect before retrying.",
                receipt);
        }

        var payload = result.EventPayload?.DeepClone() as JsonObject ?? new JsonObject();
        payload["safety_twin_receipt"] = SafetyTwinJson.ToReceiptPayload(receipt);
        if (externalOutcomeUnknown || partialFileOutcomeUnknown)
        {
            return result with
            {
                Content = "Safety Twin: part or all of this operation may already have been applied. "
                          + "Inspect the receipt before retrying.\n" + result.Content,
                EventPayload = payload,
            };
        }
        return result with { EventPayload = payload };
    }

    public async ValueTask ReleaseAsync(
        ToolCall call,
        ToolExecutionContext context)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(context);
        foreach (var pair in _prepared.Where(pair => pair.Key.Matches(call, context)).ToArray())
        {
            if (_prepared.TryRemove(pair))
            {
                await FinalizeBestEffortAsync(
                    pair.Value.Invocation,
                    SafetyTwinReceiptStatus.Rejected,
                    "cancelled").ConfigureAwait(false);
            }
        }
        await ReleaseInnerAsync(call, context).ConfigureAwait(false);
    }

    public ToolParallelismDecision GetParallelism(
        ToolCall call,
        ToolExecutionContext context) =>
        _inner is IToolParallelismDispatcher parallelism
            ? parallelism.GetParallelism(call, context)
            : ToolParallelismDecision.Sequential;

    private async ValueTask ReleaseInnerAsync(
        ToolCall call,
        ToolExecutionContext context)
    {
        if (_inner is IToolPreflightDispatcher preflight)
        {
            await preflight.ReleaseAsync(call, context).ConfigureAwait(false);
        }
    }

    private async ValueTask<SafetyTwinReceipt> FinalizeBestEffortAsync(
        SafetyTwinInvocation invocation,
        SafetyTwinReceiptStatus status,
        string outcome)
    {
        try
        {
            return await _coordinator.FinalizeAsync(invocation, status, outcome)
                .ConfigureAwait(false);
        }
        catch
        {
            return _coordinator.PublishUnknown(invocation, "journal_unavailable");
        }
    }

    private async ValueTask PrunePreparedAsync()
    {
        var cutoff = _timeProvider.GetUtcNow() - PreparedLifetime;
        foreach (var pair in _prepared.Where(pair => pair.Value.CreatedUtc < cutoff).ToArray())
        {
            if (_prepared.TryRemove(pair))
            {
                await ReleaseInnerAsync(pair.Value.Call, pair.Value.Context)
                    .ConfigureAwait(false);
                await FinalizeBestEffortAsync(
                    pair.Value.Invocation,
                    SafetyTwinReceiptStatus.Unknown,
                    "failed").ConfigureAwait(false);
            }
        }
    }

    private static ToolResult Error(
        string code,
        string message,
        SafetyTwinReceipt? receipt = null)
    {
        var payload = new JsonObject
        {
            ["error"] = code,
            ["message"] = message,
        };
        JsonObject? eventPayload = null;
        if (receipt is not null)
        {
            eventPayload = new JsonObject
            {
                ["safety_twin_receipt"] = SafetyTwinJson.ToReceiptPayload(receipt),
            };
        }
        return new ToolResult(payload.ToJsonString(), IsError: true, EventPayload: eventPayload);
    }

    private static bool IsOpenEndedBackground(ToolCall call) =>
        string.Equals(call.Name, "terminal", StringComparison.Ordinal)
        && call.Arguments["background"] is JsonValue value
        && value.TryGetValue<bool>(out var background)
        && background;

    private static bool IsUnobservableProcessContinuation(ToolCall call) =>
        string.Equals(call.Name, "process", StringComparison.Ordinal)
        && call.Arguments["action"] is JsonValue value
        && value.TryGetValue<string>(out var action)
        && action?.Trim().ToLowerInvariant() is "write" or "submit";

    private static bool HasUnobservableProcessCapability(
        ToolCall call,
        out string capability)
    {
        capability = string.Empty;
        if (!string.Equals(call.Name, "terminal", StringComparison.Ordinal)
            || call.Arguments["capabilities"] is not JsonArray capabilities)
        {
            return false;
        }

        foreach (var item in capabilities.OfType<JsonValue>())
        {
            if (!item.TryGetValue<string>(out var text))
            {
                continue;
            }
            var normalized = text?.Trim().ToLowerInvariant();
            if (normalized is "host_write")
            {
                capability = normalized;
                return true;
            }
        }
        return false;
    }

    private static bool HasNetworkCapability(ToolCall call) =>
        string.Equals(call.Name, "terminal", StringComparison.Ordinal)
        && call.Arguments["capabilities"] is JsonArray capabilities
        && capabilities.OfType<JsonValue>().Any(value =>
            value.TryGetValue<string>(out var text)
            && string.Equals(text?.Trim(), "network", StringComparison.OrdinalIgnoreCase));

    private static bool RequiresWorkspaceObservation(
        ToolCall call,
        SafetyTwinPlan plan) =>
        call.Name is "terminal" or "execute_code"
        && plan.Rules.Any(rule =>
            rule.Kind == SafetyTwinEffectKind.File && rule.AllowWorkspacePaths);

    private sealed record PreparedInvocation(
        SafetyTwinInvocation Invocation,
        ToolCall Call,
        ToolExecutionContext Context,
        DateTimeOffset CreatedUtc);

    private sealed record PreparedKey(
        string SessionId,
        string CallId,
        string ToolName,
        int Iteration,
        string PlanId,
        string? TurnId)
    {
        public static PreparedKey For(
            ToolCall call,
            ToolExecutionContext context,
            string planId) => new(
            context.SessionId,
            call.Id,
            call.Name,
            context.Iteration,
            planId,
            context.TurnId);

        public bool Matches(ToolCall call, ToolExecutionContext context) =>
            string.Equals(SessionId, context.SessionId, StringComparison.Ordinal)
            && string.Equals(CallId, call.Id, StringComparison.Ordinal)
            && string.Equals(ToolName, call.Name, StringComparison.Ordinal)
            && Iteration == context.Iteration
            && string.Equals(TurnId, context.TurnId, StringComparison.Ordinal);
    }
}
