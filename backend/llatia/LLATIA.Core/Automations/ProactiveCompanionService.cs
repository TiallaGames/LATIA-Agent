namespace LLATIA.Core.Automations;

public sealed class ProactiveCompanionService : IProactiveCompanionService
{
    private readonly IProactiveCompanionStateStore _stateStore;
    private readonly IProactiveCompanionSnapshotProvider _snapshotProvider;
    private readonly IProactiveCompanionDecisionContextProvider _contextProvider;
    private readonly IProactiveCompanionDecisionRuntime _decisionRuntime;
    private readonly IProactiveCompanionMessageCommitter _committer;
    private readonly IProactiveCompanionDeliveryReconciler? _deliveryReconciler;
    private readonly SemaphoreSlim _stateGate = new(1, 1);
    private readonly SemaphoreSlim _decisionGate = new(1, 1);
    private readonly object _lifecycleSync = new();
    private CancellationTokenSource? _activeDecisionCancellation;
    private long _lifecycleRevision;
    private long _userActivityRevision;
    private int _decisionInProgress;

    public ProactiveCompanionService(
        IProactiveCompanionStateStore stateStore,
        IProactiveCompanionSnapshotProvider snapshotProvider,
        IProactiveCompanionDecisionContextProvider contextProvider,
        IProactiveCompanionDecisionRuntime decisionRuntime,
        IProactiveCompanionMessageCommitter committer)
    {
        _stateStore = stateStore ?? throw new ArgumentNullException(nameof(stateStore));
        _snapshotProvider = snapshotProvider ?? throw new ArgumentNullException(nameof(snapshotProvider));
        _contextProvider = contextProvider ?? throw new ArgumentNullException(nameof(contextProvider));
        _decisionRuntime = decisionRuntime ?? throw new ArgumentNullException(nameof(decisionRuntime));
        _committer = committer ?? throw new ArgumentNullException(nameof(committer));
        _deliveryReconciler = committer as IProactiveCompanionDeliveryReconciler;
    }

    public bool IsDecisionInProgress => Volatile.Read(ref _decisionInProgress) != 0;

    public async ValueTask<ProactiveCompanionProbeResult> ProbeAsync(
        CancellationToken cancellationToken = default)
    {
        var rawSnapshot = await _snapshotProvider.ProbeAsync(cancellationToken)
            .ConfigureAwait(false);
        var snapshot = IsDecisionInProgress
            ? rawSnapshot with { GenerationBusy = true }
            : rawSnapshot;
        if (!ProactiveCompanionPolicy.IsValidSnapshot(snapshot))
        {
            return Blocked(
                snapshot,
                ProactiveCompanionBlockReason.InvalidRuntimeSnapshot,
                ProactiveCompanionProbeStatus.Blocked);
        }

        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var read = await _stateStore.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (!read.Succeeded)
            {
                return Blocked(
                    snapshot,
                    ProactiveCompanionBlockReason.StateUnavailable,
                    ProactiveCompanionProbeStatus.StateUnavailable,
                    read.Error);
            }

            var stateBeforeObservation = read.State;
            string? reconciliationDetail = null;
            if (stateBeforeObservation.PendingDelivery is { } pendingDelivery
                && !IsDecisionInProgress
                && HasElapsed(
                    pendingDelivery.ReservedAtUtc,
                    snapshot.NowUtc,
                    ProactiveCompanionLimits.DeliveryReconciliationGracePeriod)
                && _deliveryReconciler is not null)
            {
                ProactiveCompanionDeliveryLookupResult lookup;
                try
                {
                    lookup = await _deliveryReconciler.LookupAsync(
                            pendingDelivery,
                            cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    lookup = ProactiveCompanionDeliveryLookupResult.Unknown(exception.Message);
                }

                switch (lookup.Status)
                {
                    case ProactiveCompanionDeliveryLookupStatus.Committed:
                        stateBeforeObservation = ProactiveCompanionPolicy.MarkCommitted(
                            stateBeforeObservation,
                            pendingDelivery.SceneId,
                            lookup.CommittedAtUtc ?? pendingDelivery.ReservedAtUtc,
                            incrementUnanswered:
                                stateBeforeObservation.ProactiveEpoch
                                == pendingDelivery.GenerationEpoch);
                        reconciliationDetail = lookup.Receipt;
                        break;
                    case ProactiveCompanionDeliveryLookupStatus.NotFound:
                        stateBeforeObservation =
                            ProactiveCompanionPolicy.ClearDeliveryReservation(
                                stateBeforeObservation,
                                pendingDelivery.DeliveryId);
                        break;
                    case ProactiveCompanionDeliveryLookupStatus.Unknown:
                        reconciliationDetail = lookup.Error;
                        break;
                    default:
                        reconciliationDetail = "The proactive delivery lookup returned an unknown status.";
                        break;
                }
            }
            var observedState = ProactiveCompanionCandidateSelector.Observe(
                snapshot,
                stateBeforeObservation);
            var candidates = ProactiveCompanionCandidateSelector.RankCandidates(
                snapshot,
                stateBeforeObservation);

            var runtimeDecision = ProactiveCompanionPolicy.CanStart(snapshot, observedState);
            if (!runtimeDecision.Allowed)
            {
                var observationWrite = await _stateStore.WriteAsync(
                    observedState,
                    cancellationToken).ConfigureAwait(false);
                if (!observationWrite.Succeeded)
                {
                    return Blocked(
                        snapshot,
                        ProactiveCompanionBlockReason.StateUnavailable,
                        ProactiveCompanionProbeStatus.StateUnavailable,
                        observationWrite.Error);
                }
                return Blocked(snapshot, runtimeDecision.Reason, detail: reconciliationDetail);
            }

            ProactiveCompanionCandidate? selected = null;
            var firstPolicyBlock = ProactiveCompanionBlockReason.NoCandidate;
            var sawEvaluationBackoff = false;
            foreach (var candidate in candidates)
            {
                if (ProactiveCompanionPolicy.IsInEvaluationBackoff(
                    observedState,
                    candidate.SceneId,
                    snapshot.NowUtc))
                {
                    sawEvaluationBackoff = true;
                    continue;
                }

                var candidateDecision = ProactiveCompanionPolicy.CanStart(
                    snapshot,
                    observedState,
                    candidate);
                if (candidateDecision.Allowed)
                {
                    selected = candidate;
                    break;
                }
                if (firstPolicyBlock == ProactiveCompanionBlockReason.NoCandidate)
                {
                    firstPolicyBlock = candidateDecision.Reason;
                }
            }

            if (selected is null)
            {
                var observationWrite = await _stateStore.WriteAsync(
                    observedState,
                    cancellationToken).ConfigureAwait(false);
                if (!observationWrite.Succeeded)
                {
                    return Blocked(
                        snapshot,
                        ProactiveCompanionBlockReason.StateUnavailable,
                        ProactiveCompanionProbeStatus.StateUnavailable,
                        observationWrite.Error);
                }
                if (candidates.Count == 0)
                {
                    return Blocked(
                        snapshot,
                        ProactiveCompanionBlockReason.NoCandidate,
                        ProactiveCompanionProbeStatus.NoCandidate,
                        epoch: observedState.ProactiveEpoch);
                }
                return Blocked(
                    snapshot,
                    firstPolicyBlock != ProactiveCompanionBlockReason.NoCandidate
                        ? firstPolicyBlock
                        : sawEvaluationBackoff
                            ? ProactiveCompanionBlockReason.EvaluationBackoff
                            : ProactiveCompanionBlockReason.NoCandidate,
                    ProactiveCompanionProbeStatus.Blocked,
                    epoch: observedState.ProactiveEpoch);
            }

            var evaluatedState = ProactiveCompanionPolicy.MarkEvaluated(
                observedState,
                selected.SceneId,
                snapshot.NowUtc);
            var write = await _stateStore.WriteAsync(evaluatedState, cancellationToken)
                .ConfigureAwait(false);
            if (!write.Succeeded)
            {
                return Blocked(
                    snapshot,
                    ProactiveCompanionBlockReason.StateUnavailable,
                    ProactiveCompanionProbeStatus.StateUnavailable,
                    write.Error,
                    evaluatedState.ProactiveEpoch);
            }

            var probeId = Guid.NewGuid();
            return new ProactiveCompanionProbeResult
            {
                ProbeId = probeId,
                Status = ProactiveCompanionProbeStatus.Ready,
                Reason = ProactiveCompanionBlockReason.Allowed,
                Candidate = selected,
                Snapshot = snapshot,
                GenerationEpoch = evaluatedState.ProactiveEpoch,
                DeliveryId = "pc-" + probeId.ToString("N"),
                Detail = read.RecoveredFromCorruption ? read.Error : null,
            };
        }
        finally
        {
            _stateGate.Release();
        }
    }

    public async ValueTask<ProactiveCompanionRunResult> DecideAsync(
        ProactiveCompanionProbeResult probe,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(probe);
        if (!probe.ShouldDispatch || probe.Candidate is null)
        {
            return new ProactiveCompanionRunResult(
                ProactiveCompanionRunStatus.Blocked,
                probe.Reason,
                "The proactive probe did not authorize model work.");
        }
        if (string.IsNullOrWhiteSpace(probe.DeliveryId))
        {
            return new ProactiveCompanionRunResult(
                ProactiveCompanionRunStatus.Blocked,
                ProactiveCompanionBlockReason.InvalidRuntimeSnapshot,
                "The proactive probe did not include a stable delivery id.");
        }
        if (!await _decisionGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return new ProactiveCompanionRunResult(ProactiveCompanionRunStatus.AlreadyRunning);
        }

        Interlocked.Exchange(ref _decisionInProgress, 1);
        var decisionCancellation = new CancellationTokenSource();
        long lifecycleRevision;
        lock (_lifecycleSync)
        {
            lifecycleRevision = _lifecycleRevision;
            _activeDecisionCancellation = decisionCancellation;
        }
        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            decisionCancellation.Token);
        var decisionToken = linkedCancellation.Token;
        try
        {
            var initialSnapshot = await _snapshotProvider.ProbeAsync(decisionToken)
                .ConfigureAwait(false);
            var initialRead = await ReadStateAsync(decisionToken).ConfigureAwait(false);
            if (!initialRead.Succeeded)
            {
                return StateUnavailable(initialRead.Error);
            }
            var initialDecision = ProactiveCompanionPolicy.CanCommit(
                initialSnapshot,
                initialRead.State,
                probe.Candidate,
                probe.GenerationEpoch);
            if (!initialDecision.Allowed)
            {
                return PolicyBlocked(initialDecision);
            }

            ProactiveCompanionDecisionContext context;
            string rawDecision;
            try
            {
                context = await _contextProvider.BuildAsync(
                    new ProactiveCompanionContextRequest(
                        probe.Candidate,
                        initialSnapshot,
                        initialRead.State,
                        probe.GenerationEpoch),
                    decisionToken).ConfigureAwait(false)
                    ?? ProactiveCompanionDecisionContext.Empty;
                rawDecision = await _decisionRuntime.DecideAsync(
                    new ProactiveCompanionDecisionRequest(
                        probe.Candidate,
                        initialSnapshot,
                        initialRead.State,
                        probe.GenerationEpoch,
                        context),
                    decisionToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (
                !cancellationToken.IsCancellationRequested
                && decisionCancellation.IsCancellationRequested)
            {
                return StaleLifecycle();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                return new ProactiveCompanionRunResult(
                    ProactiveCompanionRunStatus.RuntimeFailed,
                    Detail: exception.Message);
            }

            var parsed = ProactiveCompanionDecisionParser.Parse(rawDecision);
            if (parsed.Kind == ProactiveCompanionDecisionKind.Silent)
            {
                return new ProactiveCompanionRunResult(ProactiveCompanionRunStatus.Silent);
            }
            if (parsed.Kind != ProactiveCompanionDecisionKind.Send
                || string.IsNullOrWhiteSpace(parsed.Text))
            {
                return new ProactiveCompanionRunResult(
                    ProactiveCompanionRunStatus.InvalidDecision,
                    Detail: parsed.Error);
            }

            ProactiveCompanionRuntimeSnapshot commitSnapshot;
            try
            {
                commitSnapshot = await _snapshotProvider.ProbeAsync(decisionToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (
                !cancellationToken.IsCancellationRequested
                && decisionCancellation.IsCancellationRequested)
            {
                return StaleLifecycle();
            }

            long reservedUserActivityRevision;
            await _stateGate.WaitAsync(decisionToken).ConfigureAwait(false);
            try
            {
                var commitRead = await _stateStore.ReadAsync(decisionToken)
                    .ConfigureAwait(false);
                if (!commitRead.Succeeded)
                {
                    return StateUnavailable(commitRead.Error);
                }
                var commitDecision = ProactiveCompanionPolicy.CanCommit(
                    commitSnapshot,
                    commitRead.State,
                    probe.Candidate,
                    probe.GenerationEpoch);
                if (!commitDecision.Allowed)
                {
                    return PolicyBlocked(commitDecision);
                }
                lock (_lifecycleSync)
                {
                    if (_lifecycleRevision != lifecycleRevision)
                    {
                        return StaleLifecycle();
                    }
                    reservedUserActivityRevision = _userActivityRevision;
                }

                var reservedState = ProactiveCompanionPolicy.ReserveDelivery(
                    commitRead.State,
                    probe.DeliveryId,
                    probe.Candidate,
                    probe.GenerationEpoch,
                    commitSnapshot.NowUtc);
                var reservationWrite = await _stateStore.WriteAsync(
                        reservedState,
                        decisionToken)
                    .ConfigureAwait(false);
                if (!reservationWrite.Succeeded)
                {
                    return StateUnavailable(reservationWrite.Error);
                }
            }
            finally
            {
                _stateGate.Release();
            }

            if (!IsLifecycleCurrent(lifecycleRevision) || decisionToken.IsCancellationRequested)
            {
                var cleared = await ClearReservationAsync(probe.DeliveryId)
                    .ConfigureAwait(false);
                if (!cleared.Succeeded)
                {
                    return DeliveryUncertain(cleared.Error);
                }
                cancellationToken.ThrowIfCancellationRequested();
                return StaleLifecycle();
            }

            ProactiveCompanionCommitResult commit;
            try
            {
                commit = await _committer.CommitAsync(
                        new ProactiveCompanionCommitRequest(
                            probe.Candidate,
                            parsed.Text,
                            probe.GenerationEpoch,
                            commitSnapshot.NowUtc.ToUniversalTime(),
                            probe.DeliveryId),
                        decisionToken)
                    .ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                return DeliveryUncertain(exception.Message);
            }

            if (!commit.Committed)
            {
                if (!commit.DefinitelyNotCommitted)
                {
                    return DeliveryUncertain(commit.Reason);
                }

                var cleared = await ClearReservationAsync(probe.DeliveryId)
                    .ConfigureAwait(false);
                if (!cleared.Succeeded)
                {
                    return DeliveryUncertain(cleared.Error);
                }
                return new ProactiveCompanionRunResult(
                    ProactiveCompanionRunStatus.CommitRejected,
                    Detail: commit.Reason);
            }

            return await FinalizeCommittedAsync(
                    probe,
                    commitSnapshot.NowUtc,
                    reservedUserActivityRevision)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (
            !cancellationToken.IsCancellationRequested
            && decisionCancellation.IsCancellationRequested)
        {
            return StaleLifecycle();
        }
        finally
        {
            lock (_lifecycleSync)
            {
                if (ReferenceEquals(_activeDecisionCancellation, decisionCancellation))
                {
                    _activeDecisionCancellation = null;
                }
            }
            decisionCancellation.Dispose();
            Interlocked.Exchange(ref _decisionInProgress, 0);
            _decisionGate.Release();
        }
    }

    public ValueTask<ProactiveCompanionStateWriteResult> RecordUserActivityAsync(
        CancellationToken cancellationToken = default)
    {
        SignalLifecycleInvalidation(userActivity: true);
        return MutateAsync(ProactiveCompanionPolicy.MarkUserActivity, cancellationToken);
    }

    public ValueTask<ProactiveCompanionStateWriteResult> RecordNormalConversationStartedAsync(
        CancellationToken cancellationToken = default)
    {
        SignalLifecycleInvalidation(userActivity: false);
        return MutateAsync(ProactiveCompanionPolicy.MarkNormalConversationStarted, cancellationToken);
    }

    public ValueTask<ProactiveCompanionStateWriteResult> RecordNormalConversationEndedAsync(
        DateTimeOffset endedAtUtc,
        CancellationToken cancellationToken = default)
    {
        SignalLifecycleInvalidation(userActivity: false);
        return MutateAsync(
            state => ProactiveCompanionPolicy.MarkNormalConversationEnded(state, endedAtUtc),
            cancellationToken);
    }

    public ValueTask<ProactiveCompanionStateWriteResult> InvalidateAsync(
        CancellationToken cancellationToken = default)
    {
        SignalLifecycleInvalidation(userActivity: false);
        return MutateAsync(ProactiveCompanionPolicy.Invalidate, cancellationToken);
    }

    private async ValueTask<ProactiveCompanionStateReadResult> ReadStateAsync(
        CancellationToken cancellationToken)
    {
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await _stateStore.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _stateGate.Release();
        }
    }

    private static bool HasElapsed(
        DateTimeOffset startedAtUtc,
        DateTimeOffset nowUtc,
        TimeSpan minimum) =>
        nowUtc.ToUniversalTime() >= startedAtUtc.ToUniversalTime()
        && nowUtc.ToUniversalTime() - startedAtUtc.ToUniversalTime() >= minimum;

    private async ValueTask<ProactiveCompanionStateWriteResult> ClearReservationAsync(
        string deliveryId)
    {
        await _stateGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            var read = await _stateStore.ReadAsync(CancellationToken.None).ConfigureAwait(false);
            if (!read.Succeeded)
            {
                return ProactiveCompanionStateWriteResult.Failure(
                    read.Error ?? "Proactive companion state is unavailable.");
            }
            var cleared = ProactiveCompanionPolicy.ClearDeliveryReservation(
                read.State,
                deliveryId);
            return await _stateStore.WriteAsync(cleared, CancellationToken.None)
                .ConfigureAwait(false);
        }
        finally
        {
            _stateGate.Release();
        }
    }

    private async ValueTask<ProactiveCompanionRunResult> FinalizeCommittedAsync(
        ProactiveCompanionProbeResult probe,
        DateTimeOffset committedAtUtc,
        long reservedUserActivityRevision)
    {
        await _stateGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            var read = await _stateStore.ReadAsync(CancellationToken.None).ConfigureAwait(false);
            if (!read.Succeeded)
            {
                return new ProactiveCompanionRunResult(
                    ProactiveCompanionRunStatus.Committed,
                    Detail: read.Error,
                    StatePersisted: false);
            }
            if (!string.Equals(
                    read.State.PendingDelivery?.DeliveryId,
                    probe.DeliveryId,
                    StringComparison.Ordinal))
            {
                return new ProactiveCompanionRunResult(
                    ProactiveCompanionRunStatus.Committed,
                    Detail: "The committed delivery reservation could not be reconciled.",
                    StatePersisted: false);
            }

            long currentUserActivityRevision;
            lock (_lifecycleSync)
            {
                currentUserActivityRevision = _userActivityRevision;
            }
            var committedState = ProactiveCompanionPolicy.MarkCommitted(
                read.State,
                probe.Candidate!,
                committedAtUtc,
                incrementUnanswered:
                    currentUserActivityRevision == reservedUserActivityRevision);
            var write = await _stateStore.WriteAsync(committedState, CancellationToken.None)
                .ConfigureAwait(false);
            return new ProactiveCompanionRunResult(
                ProactiveCompanionRunStatus.Committed,
                Detail: write.Succeeded ? null : write.Error,
                StatePersisted: write.Succeeded);
        }
        finally
        {
            _stateGate.Release();
        }
    }

    private bool IsLifecycleCurrent(long revision)
    {
        lock (_lifecycleSync)
        {
            return _lifecycleRevision == revision;
        }
    }

    private void SignalLifecycleInvalidation(bool userActivity)
    {
        CancellationTokenSource? activeDecision;
        lock (_lifecycleSync)
        {
            _lifecycleRevision = NextRevision(_lifecycleRevision);
            if (userActivity)
            {
                _userActivityRevision = NextRevision(_userActivityRevision);
            }
            activeDecision = _activeDecisionCancellation;
        }

        if (activeDecision is null)
        {
            return;
        }

        try
        {
            var cancellation = activeDecision.CancelAsync();
            if (!cancellation.IsCompletedSuccessfully)
            {
                _ = ObserveCancellationAsync(cancellation);
            }
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static async Task ObserveCancellationAsync(Task cancellation)
    {
        try
        {
            await cancellation.ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private static long NextRevision(long revision) =>
        revision == long.MaxValue ? 0 : revision + 1;

    private async ValueTask<ProactiveCompanionStateWriteResult> MutateAsync(
        Func<ProactiveCompanionState, ProactiveCompanionState> mutation,
        CancellationToken cancellationToken)
    {
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var read = await _stateStore.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (!read.Succeeded)
            {
                return ProactiveCompanionStateWriteResult.Failure(
                    read.Error ?? "Proactive companion state is unavailable.");
            }
            return await _stateStore.WriteAsync(mutation(read.State), cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _stateGate.Release();
        }
    }

    private static ProactiveCompanionProbeResult Blocked(
        ProactiveCompanionRuntimeSnapshot snapshot,
        ProactiveCompanionBlockReason reason,
        ProactiveCompanionProbeStatus status = ProactiveCompanionProbeStatus.Blocked,
        string? detail = null,
        long epoch = 0) =>
        new()
        {
            Status = status,
            Reason = reason,
            Snapshot = snapshot,
            GenerationEpoch = epoch,
            Detail = detail,
        };

    private static ProactiveCompanionRunResult PolicyBlocked(
        ProactiveCompanionPolicyDecision decision) =>
        new(ProactiveCompanionRunStatus.Blocked, decision.Reason);

    private static ProactiveCompanionRunResult StateUnavailable(string? detail) =>
        new(
            ProactiveCompanionRunStatus.StateUnavailable,
            ProactiveCompanionBlockReason.StateUnavailable,
            detail);

    private static ProactiveCompanionRunResult StaleLifecycle() =>
        new(
            ProactiveCompanionRunStatus.Blocked,
            ProactiveCompanionBlockReason.StaleEpoch,
            "Conversation activity invalidated the proactive draft.");

    private static ProactiveCompanionRunResult DeliveryUncertain(string? detail) =>
        new(
            ProactiveCompanionRunStatus.DeliveryUncertain,
            ProactiveCompanionBlockReason.DeliveryUncertain,
            string.IsNullOrWhiteSpace(detail)
                ? "The proactive message delivery outcome is unknown."
                : detail);
}
