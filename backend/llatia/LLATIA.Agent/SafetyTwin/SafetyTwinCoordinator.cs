using LLATIA.Agent.Engine;

namespace LLATIA.Agent.SafetyTwin;

public sealed class SafetyTwinCoordinator
{
    private static SafetyTwinCoordinator _shared = new(
        SafetyTwinReceiptJournal.InMemory,
        enabled: false);

    private readonly SafetyTwinReceiptJournal _journal;
    private readonly TimeProvider _timeProvider;

    private SafetyTwinCoordinator(
        SafetyTwinReceiptJournal journal,
        bool enabled,
        TimeProvider? timeProvider = null)
    {
        _journal = journal;
        Enabled = enabled;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public static SafetyTwinCoordinator Shared => Volatile.Read(ref _shared);

    public bool Enabled { get; }

    public static SafetyTwinCoordinator ConfigureShared(string journalPath)
    {
        var configured = new SafetyTwinCoordinator(
            SafetyTwinReceiptJournal.ForPath(journalPath),
            enabled: true);
        Interlocked.Exchange(ref _shared, configured);
        return configured;
    }

    internal SafetyTwinInvocation CreateInvocation(
        ToolCall call,
        ToolExecutionContext context) => new(
        SafetyTwinPlanner.Create(call, context, _timeProvider));

    internal async ValueTask PersistPreparedAsync(
        SafetyTwinInvocation invocation,
        CancellationToken cancellationToken)
    {
        if (!Enabled || !invocation.Plan.HasSideEffects || invocation.PreparedPersisted)
        {
            return;
        }
        var receipt = BuildReceipt(
            invocation,
            SafetyTwinReceiptStatus.Prepared,
            "prepared");
        await _journal.AppendAsync(receipt, cancellationToken).ConfigureAwait(false);
        invocation.MarkPreparedPersisted();
    }

    internal async ValueTask<SafetyTwinReceipt> FinalizeAsync(
        SafetyTwinInvocation invocation,
        SafetyTwinReceiptStatus status,
        string outcomeCode)
    {
        var receipt = BuildReceipt(invocation, status, outcomeCode);
        try
        {
            if (Enabled
                && (invocation.Plan.HasSideEffects || invocation.UnplannedEffects > 0 || invocation.ObservationLimited))
            {
                await _journal.AppendAsync(receipt, CancellationToken.None).ConfigureAwait(false);
                SafetyTwinReceiptHub.Publish(receipt);
            }
            return receipt;
        }
        finally
        {
            invocation.Close();
        }
    }

    internal SafetyTwinReceipt PublishUnknown(
        SafetyTwinInvocation invocation,
        string outcomeCode)
    {
        var receipt = BuildReceipt(
            invocation,
            SafetyTwinReceiptStatus.Unknown,
            outcomeCode);
        if (invocation.Plan.HasSideEffects || invocation.UnplannedEffects > 0)
        {
            SafetyTwinReceiptHub.Publish(receipt);
        }
        invocation.Close();
        return receipt;
    }

    private SafetyTwinReceipt BuildReceipt(
        SafetyTwinInvocation invocation,
        SafetyTwinReceiptStatus status,
        string outcomeCode)
    {
        var observed = invocation.ObservedEffectIds;
        var missing = invocation.Plan.Effects.Count(effect =>
            !observed.Contains(effect.Id, StringComparer.Ordinal));
        return new SafetyTwinReceipt(
            invocation.ReceiptId,
            invocation.Plan.PlanId,
            invocation.Plan.SessionKey,
            invocation.Plan.ToolName,
            _timeProvider.GetUtcNow(),
            status,
            invocation.Plan.Risk,
            invocation.Plan.SimulationMode,
            invocation.Plan.IdempotencyKey,
            invocation.Plan.IdempotencyStrategy,
            invocation.Plan.Effects,
            invocation.Plan.Edges,
            observed,
            invocation.ContractConfirmedEffectIds,
            invocation.UnplannedEffects,
            missing,
            NormalizeOutcome(outcomeCode));
    }

    private static string NormalizeOutcome(string value) => value switch
    {
        "prepared" => "prepared",
        "ok" => "ok",
        "tool_error" => "tool_error",
        "approval_denied" => "approval_denied",
        "safety_overrun" => "safety_overrun",
        "cancelled" => "cancelled",
        "background_running" => "background_running",
        "network_process_observation_limited" => "network_process_observation_limited",
        "host_process_observation_limited" => "host_process_observation_limited",
        "extension_observation_limited" => "extension_observation_limited",
        "external_outcome_unknown" => "external_outcome_unknown",
        "partial_outcome_unknown" => "partial_outcome_unknown",
        "observation_unavailable" => "observation_unavailable",
        "plan_too_large" => "plan_too_large",
        "journal_unavailable" => "journal_unavailable",
        _ => "failed",
    };
}
