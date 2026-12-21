
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Core.Ai.Scheduling;

public interface IInferenceScheduler
{
    InferenceQueuePolicy Policy { get; }
    void SetPolicy(InferenceQueuePolicy policy);

    InferenceStreamHandle EnqueueStream(InferenceRequest request,
        Func<CancellationToken, IAsyncEnumerable<string>> executor, CancellationToken callerToken = default);

    Task<T> EnqueueAsync<T>(InferenceRequest request,
        Func<CancellationToken, Task<T>> work, CancellationToken callerToken = default);

    Task<InferenceResult> EnqueueCompleteAsync(InferenceRequest request,
        Func<CancellationToken, Task<string>> work, CancellationToken callerToken = default);

    bool TryCancel(InferenceRequestId id, InferenceCancellationReason reason = InferenceCancellationReason.CallerCancelled);

    int GetQueuePosition(InferenceRequestId id);

    IReadOnlyList<InferenceWorkItem> Snapshot(int max = 50);

    InferenceSchedulerStats Stats { get; }

    Task ShutdownAsync();

    event Action? Changed;
}
