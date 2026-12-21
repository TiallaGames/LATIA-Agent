using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Recovery;
using LLATIA.Core.Evals;

namespace LLATIA.Services.Agent;

public sealed class DesktopRecordedAgentReplayStore : IRecordedAgentReplayStore
{
    private readonly AgentEngineHost _host;
    private readonly IOperationLedger _operations;

    public DesktopRecordedAgentReplayStore(
        AgentEngineHost host,
        IOperationLedger operations)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _operations = operations ?? throw new ArgumentNullException(nameof(operations));
    }

    public Task<ReplayCaptureHandle> BeginReplayTurnAsync(
        ReplayTurnCapture capture,
        CancellationToken cancellationToken = default)
        => Store.BeginReplayTurnAsync(capture, cancellationToken);

    public Task<string> BeginReplayProviderRequestAsync(
        ReplayCaptureHandle handle,
        ReplayProviderRequestCapture capture,
        CancellationToken cancellationToken = default)
        => Store.BeginReplayProviderRequestAsync(handle, capture, cancellationToken);

    public Task CompleteReplayProviderRequestAsync(
        string requestId,
        ReplayProviderResponseCapture capture,
        CancellationToken cancellationToken = default)
        => Store.CompleteReplayProviderRequestAsync(requestId, capture, cancellationToken);

    public Task RecordReplayToolAsync(
        ReplayCaptureHandle handle,
        ReplayToolCapture capture,
        CancellationToken cancellationToken = default)
        => Store.RecordReplayToolAsync(handle, capture, cancellationToken);

    public Task CompleteReplayTurnAsync(
        ReplayCaptureHandle handle,
        ReplayTurnCompletion completion,
        CancellationToken cancellationToken = default)
        => Store.CompleteReplayTurnAsync(handle, completion, cancellationToken);

    public Task<IReadOnlyList<ReplayCaseSummary>> ListReplayCasesAsync(
        int maximum = 100,
        CancellationToken cancellationToken = default)
        => Store.ListReplayCasesAsync(maximum, cancellationToken);

    public Task<RecordedReplayCase?> LoadReplayCaseAsync(
        string caseId,
        CancellationToken cancellationToken = default)
        => Store.LoadReplayCaseAsync(caseId, cancellationToken);

    public async Task<ReplayForkResult> ForkReplayAsync(
        ReplayForkRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!_operations.IsHealthy)
        {
            return new ReplayForkResult(
                false,
                null,
                "operation_ledger_unavailable",
                request.FromTurnOrdinal);
        }

        OperationRecord? operation = null;
        try
        {
            operation = await _operations.PrepareAsync(
                    new OperationPrepareRequest
                    {
                        Kind = "agent.replay.fork",
                        IdempotencyKey = ReplayPrivacy.Hash(
                            request.CaseId,
                            request.FromTurnOrdinal.ToString(
                                System.Globalization.CultureInfo.InvariantCulture),
                            request.VariantLabel),
                        RetryPolicy = OperationRetryPolicy.Never,
                        SafetyRequirements = OperationSafetyRequirement.Permission,
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            operation = await _operations.MarkStartedAsync(operation.Id, cancellationToken)
                .ConfigureAwait(false);
            var result = await Store.ForkReplayAsync(request, cancellationToken)
                .ConfigureAwait(false);
            if (!result.Created)
            {
                await _operations.FailAsync(
                        operation.Id,
                        result.Code,
                        definitelyNotStarted: true,
                        cancellationToken)
                    .ConfigureAwait(false);
                return result;
            }

            await _operations.MarkSideEffectCommittedAsync(
                    operation.Id,
                    "replay_fork_recorded",
                    result.ForkId,
                    cancellationToken)
                .ConfigureAwait(false);
            await _operations.CompleteAsync(
                    operation.Id,
                    "replay_fork_completed",
                    cancellationToken)
                .ConfigureAwait(false);
            return result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            if (operation is not null)
            {
                try
                {
                    await _operations.MarkUnknownAsync(
                            operation.Id,
                            "replay_fork_unknown",
                            CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch
                {
                }
            }

            return new ReplayForkResult(
                false,
                null,
                "replay_fork_failed_closed",
                request.FromTurnOrdinal);
        }
    }

    private IRecordedAgentReplayStore Store => _host.IsReady
        ? _host.Sessions
        : throw new InvalidOperationException("agent_host_not_ready");
}
