
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace LLATIA.Core.Ai.Scheduling;

public readonly record struct InferenceRequestId(string Value)
{
    public static InferenceRequestId New() => new("inf_" + Guid.NewGuid().ToString("N")[..12]);
    public bool IsEmpty => string.IsNullOrEmpty(Value);
    public override string ToString() => Value;
}

public enum InferenceClientKind
{
    Chat,
    LocalApi,
    Agentic,
    Research,
    MemoryExtraction,
    Summarization,
    Subagent,
    Automation,
    BackgroundMaintenance
}

public enum InferencePriority
{
    InteractiveHigh = 0,
    InteractiveNormal = 1,
    AgenticNormal = 2,
    Background = 3,
    Maintenance = 4
}

public enum InferenceLane
{
    LocalGeneration,
    LocalFreshContext,
    Cloud,
    Embedding
}

public enum InferenceWorkState { Queued, Running, Completed, Cancelled, Failed, Rejected, TimedOut }

public enum InferenceCancellationReason { None, CallerCancelled, Timeout, QueueRejected, Shutdown, Superseded }

public sealed record InferenceQueuePolicy
{
    public bool Enabled { get; init; } = true;

    public int MaxActiveLocalGeneration { get; init; } = 1;
    public int MaxActiveFreshContexts { get; init; } = 4;
    public int MaxActiveCloud { get; init; } = 2;
    public int MaxActiveEmbedding { get; init; } = 1;

    public int MaxQueuedPerClient { get; init; } = 8;
    public int MaxQueuedTotal { get; init; } = 32;
    public int DefaultTimeoutSeconds { get; init; } = 300;

    public static InferenceQueuePolicy Default { get; } = new();

    public InferenceQueuePolicy Normalized() => this with
    {
        MaxActiveLocalGeneration = Math.Clamp(MaxActiveLocalGeneration, 1, 2),
        MaxActiveFreshContexts = Math.Clamp(MaxActiveFreshContexts, 1, 8),
        MaxActiveCloud = Math.Clamp(MaxActiveCloud, 1, 8),
        MaxActiveEmbedding = Math.Clamp(MaxActiveEmbedding, 1, 4),
        MaxQueuedPerClient = Math.Clamp(MaxQueuedPerClient, 1, 64),
        MaxQueuedTotal = Math.Clamp(MaxQueuedTotal, 4, 256),
        DefaultTimeoutSeconds = Math.Clamp(DefaultTimeoutSeconds, 10, 3600),
    };

    public string Summary =>
        $"{(Enabled ? "enabled" : "disabled (pass-through)")} · local:{MaxActiveLocalGeneration} fresh:{MaxActiveFreshContexts} cloud:{MaxActiveCloud} embed:{MaxActiveEmbedding} · " +
        $"queue:{MaxQueuedTotal} (≤{MaxQueuedPerClient}/client) · timeout:{DefaultTimeoutSeconds}s";
}

public sealed record InferenceRequest
{
    public InferenceClientKind Kind { get; init; } = InferenceClientKind.Chat;
    public InferencePriority Priority { get; init; } = InferencePriority.InteractiveNormal;
    public InferenceLane Lane { get; init; } = InferenceLane.LocalGeneration;
    public string Label { get; init; } = "";
    public string ClientId { get; init; } = "";
    public string? CorrelationId { get; init; }
    public string? TaskId { get; init; }
    public int? TimeoutSeconds { get; init; }
    public int? EstimatedTokens { get; init; }

    public static InferenceRequest For(InferenceClientKind kind, InferencePriority priority, InferenceLane lane, string label = "") =>
        new() { Kind = kind, Priority = priority, Lane = lane, Label = label };
}

public sealed record InferenceSchedulingDecision
{
    public required InferenceRequestId Id { get; init; }
    public bool Accepted { get; init; }
    public string Reason { get; init; } = "";
    public int QueuePosition { get; init; } = -1;

    public static InferenceSchedulingDecision Accept(InferenceRequestId id, int position, string reason = "queued") =>
        new() { Id = id, Accepted = true, QueuePosition = position, Reason = reason };
    public static InferenceSchedulingDecision Reject(InferenceRequestId id, string reason) =>
        new() { Id = id, Accepted = false, Reason = reason };
}

public sealed record InferenceExecutionContext
{
    public required InferenceRequestId Id { get; init; }
    public InferenceLane Lane { get; init; }
    public DateTimeOffset StartedUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record InferenceWorkItem
{
    public required InferenceRequestId Id { get; init; }
    public InferenceClientKind Kind { get; init; }
    public InferencePriority Priority { get; init; }
    public InferenceLane Lane { get; init; }
    public string Label { get; init; } = "";
    public InferenceWorkState State { get; init; } = InferenceWorkState.Queued;
    public InferenceCancellationReason CancellationReason { get; init; } = InferenceCancellationReason.None;
    public DateTimeOffset EnqueuedUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedUtc { get; init; }
    public DateTimeOffset? FinishedUtc { get; init; }
    public long? QueueWaitMs { get; init; }
    public long? DurationMs { get; init; }
    public string? Error { get; init; }
}

public sealed record InferenceResult
{
    public required InferenceRequestId Id { get; init; }
    public bool Success { get; init; }
    public string Text { get; init; } = "";
    public string? Error { get; init; }
    public InferenceCancellationReason CancellationReason { get; init; } = InferenceCancellationReason.None;
    public long QueueWaitMs { get; init; }
    public long DurationMs { get; init; }
}

public sealed class InferenceStreamHandle
{
    private readonly Action? _cancel;

    public InferenceStreamHandle(InferenceRequestId id, InferenceSchedulingDecision decision,
        IAsyncEnumerable<string> stream, Action? cancel = null)
    {
        Id = id;
        Decision = decision;
        Stream = stream;
        _cancel = cancel;
    }

    public InferenceRequestId Id { get; }
    public InferenceSchedulingDecision Decision { get; }
    public IAsyncEnumerable<string> Stream { get; }

    public void Cancel() { try { _cancel?.Invoke(); } catch { } }
}

public sealed record InferenceSchedulerStats
{
    public int QueueDepthTotal { get; init; }
    public IReadOnlyDictionary<string, int> QueueDepthByKind { get; init; } = new Dictionary<string, int>();
    public int ActiveTotal { get; init; }
    public int ActiveLocalGeneration { get; init; }
    public int ActiveFreshContexts { get; init; }
    public int ActiveCloud { get; init; }
    public int ActiveEmbedding { get; init; }
    public double AverageWaitMs { get; init; }
    public long CompletedCount { get; init; }
    public long RejectedCount { get; init; }
    public long CancelledCount { get; init; }
    public long FailedCount { get; init; }

    public string Summary =>
        $"queued:{QueueDepthTotal} · active:{ActiveTotal} (local {ActiveLocalGeneration} / fresh {ActiveFreshContexts} / cloud {ActiveCloud} / embed {ActiveEmbedding}) · " +
        $"avg wait {AverageWaitMs:0} ms · done {CompletedCount} · rejected {RejectedCount} · cancelled {CancelledCount} · failed {FailedCount}";
}
