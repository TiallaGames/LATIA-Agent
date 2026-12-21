
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Events;

namespace LLATIA.Core.Memory;

public sealed record EmbeddingRequest
{
    public required IReadOnlyList<string> Inputs { get; init; }
    public string? ModelOverride { get; init; }
    public string? CorrelationId { get; init; }
}

public sealed record EmbeddingVector(int Index, float[] Values);

public sealed record EmbeddingUsage(int PromptTokens, int TotalTokens)
{
    public static EmbeddingUsage Estimate(IReadOnlyList<string> inputs)
    {
        var chars = inputs.Sum(i => (long)(i?.Length ?? 0));
        var tokens = (int)Math.Min(int.MaxValue, chars / EmbeddingText.CharsPerToken + inputs.Count);
        return new EmbeddingUsage(tokens, tokens);
    }
}

public sealed record EmbeddingResult
{
    public bool Success { get; init; }
    public IReadOnlyList<EmbeddingVector> Vectors { get; init; } = Array.Empty<EmbeddingVector>();
    public string ModelId { get; init; } = "";
    public int Dimensions { get; init; }
    public EmbeddingUsage? Usage { get; init; }
    public string? Error { get; init; }
    public long DurationMs { get; init; }

    public static EmbeddingResult Ok(IReadOnlyList<EmbeddingVector> vectors, string modelId, int dimensions, EmbeddingUsage usage, long durationMs) =>
        new() { Success = true, Vectors = vectors, ModelId = modelId, Dimensions = dimensions, Usage = usage, DurationMs = durationMs };
    public static EmbeddingResult Fail(string error, string modelId = "") =>
        new() { Success = false, Error = error, ModelId = modelId };
}

[Flags]
public enum EmbeddingProviderCapabilities { None = 0, Batching = 1, Normalized = 2, Local = 4, Cloud = 8 }

public sealed record EmbeddingModelDescriptor
{
    public string ModelId { get; init; } = "(none)";
    public int? Dimensions { get; init; }
    public bool? Normalized { get; init; }
    public string DistanceMetric { get; init; } = "cosine";
    public bool IsLocal { get; init; } = true;
    public bool IsAvailable { get; init; }
    public int MaxInputChars { get; init; }
    public int MaxBatchSize { get; init; }
    public EmbeddingProviderCapabilities Capabilities { get; init; } = EmbeddingProviderCapabilities.Local | EmbeddingProviderCapabilities.Batching;

    public string Summary =>
        $"{ModelId} · {(Dimensions is { } d ? d + " dims" : "dims unknown")} · {DistanceMetric} · {(IsLocal ? "local" : "cloud")} · " +
        $"{(IsAvailable ? "available" : "unavailable")} · ≤{MaxBatchSize}/batch · ≤{MaxInputChars} chars/input";
}

public sealed record EmbeddingBatchPolicy
{
    public int MaxBatchSize { get; init; } = 16;
    public int MaxInputChars { get; init; } = 8_000;
    public int MaxTotalChars { get; init; } = 64_000;

    public static EmbeddingBatchPolicy Default { get; } = new();

    public EmbeddingBatchPolicy Normalized() => this with
    {
        MaxBatchSize = Math.Clamp(MaxBatchSize, 1, 64),
        MaxInputChars = Math.Clamp(MaxInputChars, 256, 32_000),
        MaxTotalChars = Math.Clamp(MaxTotalChars, 1_024, 256_000),
    };
}


public sealed record EmbeddingRequestStartedEvent(string ModelId, int Inputs, long TotalChars) : DomainEvent
{
    public override string EventName => "EmbeddingRequestStarted";
    public override string Summary => $"Embedding request started: {Inputs} input(s), {TotalChars} chars on {ModelId}";
}

public sealed record EmbeddingRequestCompletedEvent(string ModelId, int Vectors, int Dimensions, long DurationMs) : DomainEvent
{
    public override string EventName => "EmbeddingRequestCompleted";
    public override string Summary => $"Embedding request completed: {Vectors} vector(s) × {Dimensions} dims in {DurationMs} ms ({ModelId})";
}

public sealed record EmbeddingRequestFailedEvent(string ModelId, string Reason) : DomainEvent
{
    public override string EventName => "EmbeddingRequestFailed";
    public override string Summary => $"Embedding request failed on {ModelId} — {Reason}";
}

public sealed record EmbeddingModelMismatchDetectedEvent(string Expected, string Observed) : DomainEvent
{
    public override string EventName => "EmbeddingModelMismatchDetected";
    public override string Summary => $"Embedding model mismatch: expected '{Expected}', observed '{Observed}'";
}

public sealed class EmbeddingGateway
{
    private readonly IEmbeddingProvider _provider;
    private readonly LLATIA.Core.Ai.Scheduling.IInferenceScheduler? _scheduler;
    private readonly IDomainEventBus? _bus;
    private readonly EmbeddingBatchPolicy _policy;
    private int _observedDimensions;

    public EmbeddingGateway(IEmbeddingProvider provider,
        LLATIA.Core.Ai.Scheduling.IInferenceScheduler? scheduler = null,
        IDomainEventBus? bus = null,
        EmbeddingBatchPolicy? policy = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _scheduler = scheduler;
        _bus = bus;
        _policy = (policy ?? EmbeddingBatchPolicy.Default).Normalized();
    }

    public EmbeddingBatchPolicy Policy => _policy;

    public EmbeddingModelDescriptor Describe()
    {
        bool available; string modelId;
        try { available = _provider.IsAvailable; modelId = _provider.ModelId; } catch { available = false; modelId = "(error)"; }
        var dims = Volatile.Read(ref _observedDimensions);
        return new EmbeddingModelDescriptor
        {
            ModelId = modelId,
            Dimensions = dims > 0 ? dims : null,
            IsAvailable = available,
            MaxInputChars = _policy.MaxInputChars,
            MaxBatchSize = _policy.MaxBatchSize,
        };
    }

    public bool ModelMatches(string? requestedModel)
    {
        if (string.IsNullOrWhiteSpace(requestedModel)) return true;
        var active = Describe().ModelId;
        return string.Equals(requestedModel, active, StringComparison.OrdinalIgnoreCase)
            || string.Equals(requestedModel, "embedding-local", StringComparison.OrdinalIgnoreCase)
            || string.Equals(requestedModel, "local-embedding", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<EmbeddingResult> EmbedBatchAsync(EmbeddingRequest request, CancellationToken cancellationToken = default)
    {
        if (request?.Inputs is not { Count: > 0 })
            return EmbeddingResult.Fail("input must be a non-empty string or array of strings");
        var inputs = request.Inputs;
        var descriptor = Describe();

        if (!ModelMatches(request.ModelOverride))
        {
            Publish(new EmbeddingModelMismatchDetectedEvent(descriptor.ModelId, request.ModelOverride ?? "") { Severity = DomainEventSeverity.Warning }, request.CorrelationId);
            return EmbeddingResult.Fail($"unknown embedding model '{request.ModelOverride}' (active: '{descriptor.ModelId}')", descriptor.ModelId);
        }
        if (inputs.Count > _policy.MaxBatchSize)
            return EmbeddingResult.Fail($"too many inputs ({inputs.Count} > {_policy.MaxBatchSize})", descriptor.ModelId);
        long totalChars = 0;
        for (var i = 0; i < inputs.Count; i++)
        {
            var len = inputs[i]?.Length ?? 0;
            if (len == 0) return EmbeddingResult.Fail($"input {i} is empty", descriptor.ModelId);
            if (len > _policy.MaxInputChars) return EmbeddingResult.Fail($"input {i} too large ({len} > {_policy.MaxInputChars} chars)", descriptor.ModelId);
            totalChars += len;
        }
        if (totalChars > _policy.MaxTotalChars)
            return EmbeddingResult.Fail($"batch too large ({totalChars} > {_policy.MaxTotalChars} chars)", descriptor.ModelId);
        if (!descriptor.IsAvailable)
            return EmbeddingResult.Fail("embedding provider unavailable (no embedding model resident)", descriptor.ModelId);

        Publish(new EmbeddingRequestStartedEvent(descriptor.ModelId, inputs.Count, totalChars), request.CorrelationId);
        var sw = Stopwatch.StartNew();
        try
        {
            var result = _scheduler is null
                ? await EmbedCoreAsync(inputs, descriptor.ModelId, cancellationToken).ConfigureAwait(false)
                : await _scheduler.EnqueueAsync(
                    LLATIA.Core.Ai.Scheduling.InferenceRequest.For(
                        LLATIA.Core.Ai.Scheduling.InferenceClientKind.LocalApi,
                        LLATIA.Core.Ai.Scheduling.InferencePriority.InteractiveNormal,
                        LLATIA.Core.Ai.Scheduling.InferenceLane.Embedding,
                        $"embed batch ({inputs.Count})") with { CorrelationId = request.CorrelationId },
                    ct => EmbedCoreAsync(inputs, descriptor.ModelId, ct), cancellationToken).ConfigureAwait(false);

            sw.Stop();
            if (!result.Success)
            {
                Publish(new EmbeddingRequestFailedEvent(descriptor.ModelId, result.Error ?? "failed") { Severity = DomainEventSeverity.Warning }, request.CorrelationId);
                return result;
            }
            result = result with { Usage = EmbeddingUsage.Estimate(inputs), DurationMs = sw.ElapsedMilliseconds };
            Publish(new EmbeddingRequestCompletedEvent(descriptor.ModelId, result.Vectors.Count, result.Dimensions, result.DurationMs), request.CorrelationId);
            return result;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Publish(new EmbeddingRequestFailedEvent(descriptor.ModelId, Clip(ex.Message, 120)) { Severity = DomainEventSeverity.Warning }, request.CorrelationId);
            return EmbeddingResult.Fail("embedding failed: " + Clip(ex.Message, 120), descriptor.ModelId);
        }
    }

    private async Task<EmbeddingResult> EmbedCoreAsync(IReadOnlyList<string> inputs, string modelId, CancellationToken ct)
    {
        var vectors = new List<EmbeddingVector>(inputs.Count);
        var dims = 0;
        for (var i = 0; i < inputs.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var vector = await _provider.EmbedAsync(inputs[i], ct).ConfigureAwait(false);
            if (vector is null || vector.Length == 0)
                return EmbeddingResult.Fail($"provider returned no vector for input {i} (model unloaded mid-batch?)", modelId);
            if (dims == 0) dims = vector.Length;
            else if (vector.Length != dims)
            {
                Publish(new EmbeddingModelMismatchDetectedEvent($"{dims} dims", $"{vector.Length} dims") { Severity = DomainEventSeverity.Warning }, null);
                return EmbeddingResult.Fail($"dimension mismatch inside batch ({vector.Length} != {dims}) — model changed mid-batch", modelId);
            }
            vectors.Add(new EmbeddingVector(i, vector));
        }
        if (dims > 0) Volatile.Write(ref _observedDimensions, dims);
        return EmbeddingResult.Ok(vectors, modelId, dims, EmbeddingUsage.Estimate(inputs), 0);
    }

    private void Publish(DomainEvent evt, string? correlationId)
    {
        try { _bus?.Publish(evt with { Source = "Embeddings", CorrelationId = correlationId }); } catch { }
    }

    private static string Clip(string? s, int max) => string.IsNullOrEmpty(s) ? "" : (s!.Length <= max ? s : s[..max] + "…");
}
