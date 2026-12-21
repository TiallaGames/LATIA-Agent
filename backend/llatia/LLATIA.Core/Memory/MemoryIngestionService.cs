
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Ai;
using LLATIA.Core.Memory.MemoryGraph;

namespace LLATIA.Core.Memory;

public sealed record MemoryIngestionOptions
{
    public int SegmentSize { get; init; } = 12;

    public int MinTurnsToExtract { get; init; } = 2;

    public int TurnThreshold { get; init; } = 6;

    public long TokenThreshold { get; init; } = 1500;

    public double ContextPressureThreshold { get; init; } = 0.85;

    public TimeSpan MinExtractionInterval { get; init; } = TimeSpan.FromSeconds(20);

    public TimeSpan ExtractionTimeout { get; init; } = TimeSpan.FromMinutes(2);

    public bool ScopeMemoriesToConversation { get; init; } = true;
}

public sealed record MemoryIngestionWriteContext(
    Trust.MemoryWriterKind Writer,
    Privacy.PiiContentSource ContentSource,
    bool UserAuthored = false)
{
    public static MemoryIngestionWriteContext CoreExtraction { get; } = new(
        Trust.MemoryWriterKind.Extraction,
        Privacy.PiiContentSource.ModelExtracted);

    public static MemoryIngestionWriteContext AgentConversation { get; } = new(
        Trust.MemoryWriterKind.AgentProviderSync,
        Privacy.PiiContentSource.AgentConversation);
}

public sealed class MemoryIngestionService : IAsyncDisposable
{
    private sealed class ConvState
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public long TokensSinceLastExtraction;
        public int TurnsSinceLastExtraction;
        public long LastExtractionTicksUtc;
        public string? MemoryScopeId;
    }

    private readonly MemoryStore _store;
    private readonly IMemoryExtractor _extractor;
    private readonly MemoryIngestionOptions _options;
    private readonly Func<double>? _pressureProbe;
    private readonly IEmbeddingProvider? _embeddings;
    private readonly LLATIA.Core.Ai.Routing.IModelRouter? _router;
    private readonly LLATIA.Core.Ai.Scheduling.IInferenceScheduler? _scheduler;
    private readonly Privacy.IPiiScrubber? _pii;
    private readonly Trust.IMemoryWriteGate? _writeGate;
    private readonly Events.IDomainEventBus? _bus;
    private readonly ConcurrentDictionary<string, ConvState> _states = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _disposed;

    public event Action<string, int>? ExtractionCompleted;

    public event Action<string, Exception>? ExtractionFailed;

    public MemoryIngestionService(
        MemoryStore store,
        IMemoryExtractor extractor,
        MemoryIngestionOptions? options = null,
        Func<double>? contextPressureProbe = null,
        IEmbeddingProvider? embeddings = null,
        LLATIA.Core.Ai.Routing.IModelRouter? router = null,
        LLATIA.Core.Ai.Scheduling.IInferenceScheduler? scheduler = null,
        Privacy.IPiiScrubber? piiScrubber = null,
        Events.IDomainEventBus? bus = null,
        Trust.IMemoryWriteGate? writeGate = null)
    {
        _pii = piiScrubber;
        _bus = bus;
        _writeGate = writeGate;
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _extractor = extractor ?? throw new ArgumentNullException(nameof(extractor));
        _options = options ?? new MemoryIngestionOptions();
        _pressureProbe = contextPressureProbe;
        _embeddings = embeddings;
        _router = router;
        _scheduler = scheduler;
    }


    public void NotifyTurnCompleted(string conversationId, int approxTokens = 0, string? memoryScopeId = null)
    {
        if (_disposed) return;
        conversationId = Normalize(conversationId);
        var s = _states.GetOrAdd(conversationId, static _ => new ConvState());
        s.MemoryScopeId = NormalizeOptional(memoryScopeId);

        if (approxTokens > 0) Interlocked.Add(ref s.TokensSinceLastExtraction, approxTokens);
        Interlocked.Increment(ref s.TurnsSinceLastExtraction);

        if (ShouldExtract(s)) TryFireExtraction(conversationId, s);
    }

    public void NotifyContextPressure(string conversationId, string? memoryScopeId = null)
    {
        if (_disposed) return;
        conversationId = Normalize(conversationId);
        var s = _states.GetOrAdd(conversationId, static _ => new ConvState());
        s.MemoryScopeId = NormalizeOptional(memoryScopeId);
        TryFireExtraction(conversationId, s);
    }

    public async Task FlushAsync(string conversationId, CancellationToken cancellationToken = default)
    {
        if (_disposed) return;
        conversationId = Normalize(conversationId);
        var s = _states.GetOrAdd(conversationId, static _ => new ConvState());

        await s.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ResetCounters(s);
            await RunExtractionCoreAsync(conversationId, s.MemoryScopeId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            SafeRaise(ExtractionFailed, conversationId, ex);
        }
        finally
        {
            Interlocked.Exchange(ref s.LastExtractionTicksUtc, DateTime.UtcNow.Ticks);
            SafeRelease(s.Gate);
        }
    }

    public async Task FlushPendingAsync(CancellationToken cancellationToken = default)
    {
        foreach (var entry in _states)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.Value.TurnsSinceLastExtraction > 0 || entry.Value.Gate.CurrentCount == 0)
                await FlushAsync(entry.Key, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<int> IngestSegmentAsync(
        string conversationId,
        IReadOnlyList<ChatMessage> recentTurns,
        string? memoryScopeId = null,
        MemoryIngestionWriteContext? writeContext = null,
        CancellationToken cancellationToken = default,
        bool requireExtraction = false)
    {
        ArgumentNullException.ThrowIfNull(recentTurns);
        if (requireExtraction) ObjectDisposedException.ThrowIf(_disposed, this);
        if (_disposed || recentTurns.Count == 0 || (!requireExtraction && recentTurns.Count < _options.MinTurnsToExtract)) return 0;

        conversationId = Normalize(conversationId);
        var state = _states.GetOrAdd(conversationId, static _ => new ConvState());
        var requestedScope = NormalizeOptional(memoryScopeId);
        state.MemoryScopeId = requestedScope;
        await state.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ResetCounters(state);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (_options.ExtractionTimeout > TimeSpan.Zero) cts.CancelAfter(_options.ExtractionTimeout);
            return await ExtractAndPersistAsync(
                conversationId,
                requestedScope,
                recentTurns,
                writeContext ?? MemoryIngestionWriteContext.CoreExtraction,
                cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            SafeRaise(ExtractionFailed, conversationId, ex);
            throw;
        }
        finally
        {
            Interlocked.Exchange(ref state.LastExtractionTicksUtc, DateTime.UtcNow.Ticks);
            SafeRelease(state.Gate);
        }
    }

    private bool ShouldExtract(ConvState s)
    {
        if (_pressureProbe is not null)
        {
            double fill;
            try { fill = _pressureProbe(); } catch { fill = 0d; }
            if (fill >= _options.ContextPressureThreshold) return true;
        }

        if (_options.MinExtractionInterval > TimeSpan.Zero)
        {
            var lastTicks = Interlocked.Read(ref s.LastExtractionTicksUtc);
            if (lastTicks != 0 &&
                DateTime.UtcNow - new DateTime(lastTicks, DateTimeKind.Utc) < _options.MinExtractionInterval)
                return false;
        }

        if (Interlocked.Read(ref s.TokensSinceLastExtraction) >= _options.TokenThreshold) return true;
        if (Volatile.Read(ref s.TurnsSinceLastExtraction) >= _options.TurnThreshold) return true;
        return false;
    }

    private void TryFireExtraction(string conversationId, ConvState s)
    {
        if (_disposed) return;
        if (!s.Gate.Wait(0)) return;
        ResetCounters(s);
        _ = Task.Run(() => BackgroundExtractAsync(conversationId, s));
    }

    private async Task BackgroundExtractAsync(string conversationId, ConvState s)
    {
        try
        {
            await RunExtractionCoreAsync(conversationId, s.MemoryScopeId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            SafeRaise(ExtractionFailed, conversationId, ex);
        }
        finally
        {
            Interlocked.Exchange(ref s.LastExtractionTicksUtc, DateTime.UtcNow.Ticks);
            SafeRelease(s.Gate);
        }
    }

    private async Task RunExtractionCoreAsync(string conversationId, string? memoryScopeId, CancellationToken external)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(external);
        if (_options.ExtractionTimeout > TimeSpan.Zero) cts.CancelAfter(_options.ExtractionTimeout);
        var ct = cts.Token;

        var segment = await _store
            .GetRecentMessagesAsync(conversationId, _options.SegmentSize, ct)
            .ConfigureAwait(false);
        if (segment.Count < _options.MinTurnsToExtract) return;

        var turns = new List<ChatMessage>(segment.Count);
        foreach (var e in segment) turns.Add(new ChatMessage(e.Role, e.Content));
        await ExtractAndPersistAsync(
            conversationId,
            memoryScopeId,
            turns,
            MemoryIngestionWriteContext.CoreExtraction,
            ct).ConfigureAwait(false);
    }

    private async Task<int> ExtractAndPersistAsync(
        string conversationId,
        string? memoryScopeId,
        IReadOnlyList<ChatMessage> turns,
        MemoryIngestionWriteContext writeContext,
        CancellationToken ct)
    {
        try
        {
            _router?.Report(LLATIA.Core.Ai.Routing.ModelRouteRequest.For(
                LLATIA.Core.Ai.Routing.ModelRouteKind.MemoryExtraction, correlationId: conversationId));
        }
        catch { }

        var extracted = _scheduler is null
            ? await _extractor.ExtractAsync(turns, ct).ConfigureAwait(false)
            : await _scheduler.EnqueueAsync(
                LLATIA.Core.Ai.Scheduling.InferenceRequest.For(
                    LLATIA.Core.Ai.Scheduling.InferenceClientKind.MemoryExtraction,
                    LLATIA.Core.Ai.Scheduling.InferencePriority.Background,
                    LLATIA.Core.Ai.Scheduling.InferenceLane.LocalFreshContext,
                    "memory extraction") with { CorrelationId = conversationId },
                tk => _extractor.ExtractAsync(turns, tk), ct).ConfigureAwait(false);
        if (extracted.Count == 0)
        {
            SafeRaise(ExtractionCompleted, conversationId, 0);
            return 0;
        }

        var saved = 0;
        foreach (var m in extracted)
        {
            ct.ThrowIfCancellationRequested();
            if (!m.ShouldStore) continue;
            var record = ToRecord(m, conversationId, memoryScopeId);

            if (_writeGate is not null)
            {
                var verdict = _writeGate.Evaluate(new Trust.MemoryWriteRequest
                {
                    Record = record,
                    Writer = writeContext.Writer,
                    SourceTrust = Trust.InformationTrustPolicy.FromMemoryTrust(record.Trust),
                    ContentSource = writeContext.ContentSource,
                    UserAuthored = writeContext.UserAuthored,
                    CorrelationId = conversationId,
                });
                if (!verdict.Allowed) continue;
                record = verdict.Record;
            }
            else if (_pii is not null)
            {
                var pii = _pii.Detect(new Privacy.PiiDetectionRequest(record.Content)
                { Source = writeContext.ContentSource, Surface = "memory" });
                switch (pii.Action)
                {
                    case Privacy.PiiScrubAction.RejectStorage:
                        (_pii as Privacy.PiiScrubber)?.RecordMemoryRejection(
                            pii.Entities.FirstOrDefault()?.Type ?? Privacy.PiiEntityType.UnknownSensitive);
                        continue;

                    case Privacy.PiiScrubAction.RequireUserReview:
                        record.Visibility = MemoryVisibility.Internal;
                        record.Tags.Add("pii-review");
                        foreach (var t in pii.Entities.Select(e => $"pii:{e.Type.ToString().ToLowerInvariant()}").Distinct())
                            record.Tags.Add(t);
                        _bus?.Publish(new Privacy.PiiReviewRequested("memory", pii.WorstRisk, pii.Entities.Count)
                        { Source = "MemoryIngestion" });
                        break;

                    case Privacy.PiiScrubAction.Redact:
                    case Privacy.PiiScrubAction.StoreSummaryOnly:
                    case Privacy.PiiScrubAction.Hash:
                        record.Content = pii.RedactedText;
                        record.Tags.Add("pii-redacted");
                        break;

                    case Privacy.PiiScrubAction.MarkSensitive:
                        record.Visibility = MemoryVisibility.Internal;
                        record.Tags.Add("sensitive");
                        break;
                }
                if (pii.HasFindings)
                    _bus?.Publish(new Privacy.PiiScrubbed("memory", pii.Entities.Count, pii.Action)
                    { Source = "MemoryIngestion" });
            }

            var poisoning = MemoryPoisoningGuard.Apply(record);
            if (poisoning.Flagged)
            {
                var action = poisoning.Quarantined ? "quarantine" :
                    poisoning.RequiresReview ? "review" : "downgrade";
                _bus?.Publish(new MemoryPoisoningGuardedEvent(
                    action,
                    string.Join(",", poisoning.ReasonCodes),
                    record.Layer.ToString(),
                    record.Kind.ToString())
                { Source = "MemoryIngestion", CorrelationId = conversationId });
            }

            AttachTemporalProjection(record, m);

            var vector = await EmbedAsync(record, ct).ConfigureAwait(false);
            if (vector is not null)
            {
                record.Embedding = vector;
                record.EmbeddingModelId = _embeddings?.ModelId;
            }
            await _store.UpsertSemanticMemoryAsync(record, ct).ConfigureAwait(false);
            saved++;
        }
        SafeRaise(ExtractionCompleted, conversationId, saved);
        return saved;
    }

    private async Task<float[]?> EmbedAsync(SemanticMemoryRecord record, CancellationToken ct)
    {
        if (_embeddings is null) return null;
        var text = string.IsNullOrEmpty(record.Key) ? record.Content : $"{record.Key}: {record.Content}";
        try { return await _embeddings.EmbedAsync(text, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    private SemanticMemoryRecord ToRecord(ExtractedMemory m, string conversationId, string? memoryScopeId)
    {
        var keywords = m.Keywords is { Count: > 0 }
            ? m.Keywords.SelectMany(k => MemoryText.ExtractTerms(k)).Distinct().ToList()
            : MemoryText.ExtractTerms((m.Key ?? string.Empty) + " " + m.Content);

        var now = DateTime.UtcNow;

        var layer = m.Layer ?? MemoryLayerPolicy.FromKind(m.Kind);
        var ttl = MemoryLayerPolicy.For(layer).DefaultTtl;
        var tags = m.Tags is { Count: > 0 }
            ? m.Tags.Select(t => t.Trim().ToLowerInvariant()).Where(t => t.Length > 0).Distinct().Take(6).ToList()
            : new List<string>();

        var isDreaming = m.Confidence is not null || m.TrustLevel is not null
            || m.TemporalType is not null || m.Subject is not null || m.EvidenceSummary is not null;
        var extractionVersion = isDreaming ? "memory-extractor.v1" : "memory-extract-v2";
        var confidence = m.Confidence ?? 1.0;
        var trust = m.TrustLevel is null ? MemoryTrust.Normal : Prompts.DreamingMemoryJson.MapTrust(m.TrustLevel);
        var expires = m.ValidUntilUtc ?? (ttl is { } t ? now.Add(t) : (DateTime?)null);
        if (!string.IsNullOrWhiteSpace(m.TemporalType))
        {
            var temporal = "temporal:" + m.TemporalType!.Trim().ToLowerInvariant();
            if (!tags.Contains(temporal)) tags.Add(temporal);
        }

        var record = new SemanticMemoryRecord
        {
            Kind = m.Kind,
            Layer = layer,
            Key = m.Key ?? string.Empty,
            Content = m.Content.Trim(),
            Keywords = keywords,
            Tags = tags,
            ConversationId = layer == MemoryLayer.Working
                ? conversationId
                : memoryScopeId ?? (_options.ScopeMemoriesToConversation ? conversationId : null),
            OriginSessionId = conversationId,
            Importance = m.Importance,
            Confidence = confidence,
            Trust = trust,
            SchemaVersion = 2,
            ExtractionVersion = extractionVersion,
            ExpiresUtc = expires,
            CreatedUtc = now,
            LastAccessedUtc = now
        };

        record.EpistemicKind = string.Equals(m.TrustLevel, "UserProvided", StringComparison.OrdinalIgnoreCase)
            ? MemoryEpistemicKind.ExplicitUserFact
            : MemoryEpistemicKind.ModelInference;
        record.Sensitivity = m.Sensitivity?.Trim().ToLowerInvariant() switch
        {
            "personal" => MemorySensitivity.Personal,
            "sensitive" => MemorySensitivity.Sensitive,
            "secret_like" => MemorySensitivity.SecretBlocked,
            _ => MemorySensitivity.Normal,
        };

        if (m.SourceMessageIds is { Count: > 0 })
            record.SourceMessageIds = m.SourceMessageIds.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().ToList();
        if (m.SourceArtifactIds is { Count: > 0 })
            record.SourceArtifactId = m.SourceArtifactIds.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));

        if (IsExtractorSensitive(m))
        {
            record.Visibility = MemoryVisibility.Internal;
            record.Sensitivity = m.Sensitivity?.Contains("secret", StringComparison.OrdinalIgnoreCase) == true
                ? MemorySensitivity.SecretBlocked
                : MemorySensitivity.Sensitive;
            if (!record.Tags.Contains("sensitive")) record.Tags.Add("sensitive");
        }

        MemoryProvenanceWriter.Attach(record, new MemoryProvenance
        {
            CreatedBy = MemorySourceKind.ChatMessage,
            UpdatedBy = MemorySourceKind.ChatMessage,
            CorrelationId = conversationId,
            Sources =
            {
                new MemorySourceRef
                {
                    Kind = MemorySourceKind.ChatMessage,
                    SourceId = conversationId,
                    Title = "chat conversation window",
                    SourceTimestampUtc = now,
                },
            },
            Extraction = new MemoryExtractionInfo
            {
                CapturedAtUtc = now,
                ExtractedAtUtc = now,
                SchemaVersion = 2,
                ExtractionVersion = extractionVersion,
                ExtractorProvider = "local",
                Confidence = confidence,
            },
        });
        MemoryProvenanceWriter.Revise(record, MemorySourceKind.ChatMessage, conversationId, "create",
            changedFields: "Content,Keywords,Layer", newSummary: record.Content);
        return record;
    }

    private static void AttachTemporalProjection(SemanticMemoryRecord record, ExtractedMemory extracted)
    {
        if (record.Layer == MemoryLayer.Working
            || record.Visibility == MemoryVisibility.Internal
            || record.Trust == MemoryTrust.Untrusted)
            return;

        var subject = FirstNonEmpty(extracted.Subject, extracted.Key);
        var predicate = extracted.Predicate?.Trim();
        var value = extracted.Value?.Trim();
        if (string.IsNullOrWhiteSpace(subject)
            || string.IsNullOrWhiteSpace(predicate)
            || string.IsNullOrWhiteSpace(value))
            return;

        var original = extracted.Content.Trim();
        if (!string.Equals(record.Content, original, StringComparison.Ordinal))
            value = record.Content;
        if (string.IsNullOrWhiteSpace(value)) return;

        record.TemporalSubject = Clip(subject!, 256);
        record.TemporalPredicate = Clip(predicate!, 128);
        record.TemporalValue = Clip(value!, 512);
        record.TemporalType = NormalizeTemporalType(extracted.TemporalType);
        record.ValidFromUtc = AsUtc(extracted.ValidFromUtc);
        record.ValidToUtc = AsUtc(extracted.ValidUntilUtc);
        record.SchemaVersion = 3;

        record.Key = Clip(record.TemporalSubject + ":" + record.TemporalPredicate, 384);
        record.Keywords = record.Keywords
            .Concat(MemoryText.ExtractTerms(
                record.TemporalSubject + " " + record.TemporalPredicate + " " + record.TemporalValue))
            .Distinct(StringComparer.Ordinal)
            .Take(64)
            .ToList();
    }

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value))?.Trim();

    private static DateTime? AsUtc(DateTime? value) => value is null ? null : value.Value.Kind switch
    {
        DateTimeKind.Utc => value.Value,
        DateTimeKind.Local => value.Value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value.Value, DateTimeKind.Utc),
    };

    private static string NormalizeTemporalType(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "current_state" => "current_state",
        "future_event" => "future_event",
        "historical" => "historical",
        "expires" => "expires",
        _ => "stable",
    };

    private static string Clip(string value, int maxCharacters) =>
        value.Length <= maxCharacters ? value : value[..maxCharacters];

    private static string Normalize(string conversationId)
        => string.IsNullOrEmpty(conversationId) ? "default" : conversationId;

    private static string? NormalizeOptional(string? scopeId)
        => string.IsNullOrWhiteSpace(scopeId) ? null : scopeId.Trim();

    private static bool IsExtractorSensitive(ExtractedMemory m)
    {
        var s = m.Sensitivity?.Trim().ToLowerInvariant();
        if (s is "sensitive" or "secret_like") return true;
        var a = m.PiiActionHint?.Trim().ToLowerInvariant();
        return a is "marksensitive" or "requireuserreview" or "rejectstorage";
    }

    private static void ResetCounters(ConvState s)
    {
        Interlocked.Exchange(ref s.TokensSinceLastExtraction, 0L);
        Interlocked.Exchange(ref s.TurnsSinceLastExtraction, 0);
    }

    private static void SafeRelease(SemaphoreSlim gate)
    {
        try { gate.Release(); }
        catch (ObjectDisposedException) {                     }
        catch (SemaphoreFullException) {                        }
    }

    private static void SafeRaise<T>(Action<string, T>? handler, string conversationId, T arg)
    {
        try { handler?.Invoke(conversationId, arg); }
        catch {                                               }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        foreach (var s in _states.Values)
        {
            try
            {
                if (await s.Gate.WaitAsync(_options.ExtractionTimeout).ConfigureAwait(false))
                    SafeRelease(s.Gate);
            }
            catch {                   }
            s.Gate.Dispose();
        }
        _states.Clear();
    }
}
