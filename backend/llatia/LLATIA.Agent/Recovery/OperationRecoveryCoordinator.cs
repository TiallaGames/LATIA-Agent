using System.Diagnostics;

namespace LLATIA.Agent.Recovery;

public interface IOperationRecoveryProbe
{
    string Kind { get; }

    Task ReconcileAsync(CancellationToken cancellationToken = default);
}

public sealed class DelegateOperationRecoveryProbe(
    string kind,
    Func<CancellationToken, Task> reconcile) : IOperationRecoveryProbe
{
    public string Kind { get; } = OperationLedger.NormalizeCode(kind, 64);

    public Task ReconcileAsync(CancellationToken cancellationToken = default)
        => reconcile(cancellationToken);
}

public interface IOperationReplayHandler
{
    string Kind { get; }

    Task<bool> RevalidateSafetyAsync(OperationRecord operation, CancellationToken cancellationToken);

    Task ReplayAsync(OperationRecord operation, CancellationToken cancellationToken);
}

public sealed class OperationRecoveryCoordinator
{
    private readonly IOperationLedger _ledger;
    private readonly IReadOnlyList<IOperationRecoveryProbe> _probes;
    private readonly IReadOnlyDictionary<string, IOperationReplayHandler> _replayers;
    private readonly HashSet<string> _inspected = new(StringComparer.Ordinal);
    private readonly object _inspectionGate = new();

    public OperationRecoveryCoordinator(
        IOperationLedger ledger,
        IEnumerable<IOperationRecoveryProbe>? probes = null,
        IEnumerable<IOperationReplayHandler>? replayers = null)
    {
        _ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
        _probes = (probes ?? []).ToArray();
        _replayers = (replayers ?? []).ToDictionary(item => item.Kind, StringComparer.Ordinal);
    }

    public OperationRecoveryMetrics? LastMetrics { get; private set; }

    public OperationCrashContext? LastCrashContext { get; private set; }

    public bool SideEffectsBlocked => !_ledger.IsHealthy || LastMetrics?.SideEffectsBlocked != false;

    public async Task<OperationRecoveryMetrics> RunStartupAsync(CancellationToken cancellationToken = default)
    {
        using var startupScope = (_ledger as OperationLedger)?.EnterStartupRecoveryScope();
        var started = DateTimeOffset.UtcNow;
        var timer = Stopwatch.StartNew();
        var health = await _ledger.InitializeAsync(cancellationToken).ConfigureAwait(false);
        if (!health.IsHealthy)
        {
            return LastMetrics = new OperationRecoveryMetrics(
                started, timer.Elapsed.TotalMilliseconds, 0, 0, 0, 0, true, health.Code);
        }

        try
        {
            RecoveryFaultInjector.Hit(RecoveryFaultInjector.RecoveryBeforeScan);
            LastCrashContext = await _ledger.GetLastRuntimeAsync(cancellationToken).ConfigureAwait(false);
            foreach (var probe in _probes)
            {
                await probe.ReconcileAsync(cancellationToken).ConfigureAwait(false);
            }

            var unresolved = await _ledger.ListUnresolvedAsync(10_000, cancellationToken)
                .ConfigureAwait(false);
            var prepared = 0;
            var finalized = 0;
            var unknown = 0;
            foreach (var operation in unresolved.OrderBy(item => item.PreparedAt))
            {
                cancellationToken.ThrowIfCancellationRequested();
                switch (operation.State)
                {
                    case OperationState.Prepared:
                        prepared++;
                        break;
                    case OperationState.Started:
                        _ = await _ledger.MarkUnknownAsync(
                            operation.Id,
                            "restart-during-side-effect",
                            cancellationToken).ConfigureAwait(false);
                        unknown++;
                        break;
                    case OperationState.SideEffectCommitted:
                        _ = await _ledger.CompleteAsync(
                            operation.Id,
                            "startup-finalized-receipt",
                            cancellationToken).ConfigureAwait(false);
                        finalized++;
                        break;
                    case OperationState.Unknown:
                        unknown++;
                        break;
                }
            }
            RecoveryFaultInjector.Hit(RecoveryFaultInjector.RecoveryAfterScan);
            var metrics = new OperationRecoveryMetrics(
                started,
                timer.Elapsed.TotalMilliseconds,
                unresolved.Count,
                prepared,
                finalized,
                unknown,
                false,
                "reconciled");
            LastMetrics = metrics;
            (_ledger as OperationLedger)?.CompleteStartupRecovery();
            return metrics;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return LastMetrics = new OperationRecoveryMetrics(
                started,
                timer.Elapsed.TotalMilliseconds,
                0,
                0,
                0,
                0,
                true,
                OperationLedger.NormalizeCode("recovery-" + exception.GetType().Name, 64));
        }
    }

    public async Task<IReadOnlyList<OperationRecord>> ListAsync(
        int maximum = 200,
        CancellationToken cancellationToken = default)
    {
        maximum = Math.Clamp(maximum, 1, 1_000);
        var rows = await _ledger.ListRecentAsync(10_000, cancellationToken).ConfigureAwait(false);
        return rows.Where(item => item.State is OperationState.Prepared
                                      or OperationState.Started
                                      or OperationState.SideEffectCommitted
                                      or OperationState.Failed
                                      or OperationState.Unknown)
            .Take(maximum)
            .ToArray();
    }

    public Task<OperationRecord> MarkResolvedAsync(
        string operationId,
        CancellationToken cancellationToken = default)
        => _ledger.MarkResolvedAsync(operationId, "manually-reconciled", cancellationToken);

    public void AcknowledgeInspection(string operationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        lock (_inspectionGate)
        {
            _inspected.Add(operationId);
        }
    }

    public async Task<string> RetryAsync(
        string operationId,
        CancellationToken cancellationToken = default)
    {
        var operation = (await _ledger.ListRecentAsync(10_000, cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(item => string.Equals(item.Id, operationId, StringComparison.Ordinal));
        if (operation is null) return "operation-not-found";
        if (operation.State == OperationState.Unknown)
        {
            lock (_inspectionGate)
            {
                if (!_inspected.Remove(operation.Id))
                    return "inspection-required";
            }
            operation = await _ledger.PrepareRetryAsync(operation.Id, cancellationToken)
                .ConfigureAwait(false);
        }
        else if (operation.State == OperationState.Failed && operation.DefinitelyNotStarted)
        {
            operation = await _ledger.PrepareRetryAsync(operation.Id, cancellationToken)
                .ConfigureAwait(false);
        }
        else if (operation.State != OperationState.Prepared)
        {
            return "reconciliation-required";
        }
        if (operation.RetryPolicy == OperationRetryPolicy.Never)
            return "retry-policy-blocked";
        if (!_replayers.TryGetValue(operation.Kind, out var replayer))
            return "retry-armed-original-surface";
        if (!await replayer.RevalidateSafetyAsync(operation, cancellationToken).ConfigureAwait(false))
            return "safety-prerequisite-failed";

        await replayer.ReplayAsync(operation, cancellationToken).ConfigureAwait(false);
        return "retry-dispatched";
    }
}
