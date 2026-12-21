
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Ai;
using LLATIA.Core.Events;

namespace LLATIA.Core.Context;

public sealed class ConversationCompactionService : IConversationCompactionService
{
    public delegate Task<bool> ArchiveCallback(string conversationId, IReadOnlyList<ChatMessage> window, CancellationToken ct);

    public delegate bool EngineResetCallback(string conversationId);

    private readonly ISessionCompactionStore _store;
    private readonly IConversationSummarizer _summarizer;
    private readonly Func<string?, int> _count;
    private readonly ArchiveCallback? _archive;
    private readonly EngineResetCallback? _reset;
    private readonly IDomainEventBus? _bus;
    private readonly ContextCompactionPolicy _policy;

    private readonly object _gate = new();
    private readonly Dictionary<string, ContextPressureSnapshot> _pressure = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ContextAssemblyDiagnostics> _assembly = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _degraded = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _resetFailed = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<ContextPressureSnapshot> _recentPressure = new();
    private readonly LinkedList<CompactionResult> _recentCompactions = new();
    private const int MaxRecent = 100;

    public ConversationCompactionService(
        ISessionCompactionStore store,
        IConversationSummarizer summarizer,
        Func<string?, int> tokenCounter,
        ArchiveCallback? archive = null,
        EngineResetCallback? engineReset = null,
        IDomainEventBus? bus = null,
        ContextCompactionPolicy? policy = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _summarizer = summarizer ?? throw new ArgumentNullException(nameof(summarizer));
        _count = tokenCounter ?? (s => string.IsNullOrEmpty(s) ? 0 : s!.Length / 4);
        _archive = archive;
        _reset = engineReset;
        _bus = bus;
        _policy = (policy ?? ContextCompactionPolicy.Default).Normalized();
    }

    public ContextCompactionPolicy Policy => _policy;
    public event Action? Changed;


    public ContextPressureSnapshot UpdatePressure(ContextPressureInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var ctxSize = Math.Max(256, input.ContextSize);
        var live = Math.Max(input.RequestPromptTokens, input.SummaryTokens + input.RecentTailTokens + input.MemoryTokens)
                   + Math.Max(0, input.GeneratedTokens);
        var ratio = Math.Clamp(live / (double)ctxSize, 0, 1.5);
        var state = _policy.Classify(ratio);

        var snap = new ContextPressureSnapshot(
            input.ConversationId, ctxSize, live, input.RequestPromptTokens, input.RecentTailTokens,
            input.SummaryTokens, input.MemoryTokens, input.GeneratedTokens, ratio, state, input.Estimated,
            DateTimeOffset.UtcNow);

        lock (_gate)
        {
            _pressure[input.ConversationId] = snap;
            _recentPressure.AddFirst(snap);
            while (_recentPressure.Count > MaxRecent) _recentPressure.RemoveLast();
        }
        Publish(new ContextPressureUpdated(input.ConversationId, ratio, state, input.Estimated)
        { Severity = state == ContextPressureState.Critical ? DomainEventSeverity.Warning : DomainEventSeverity.Info });
        Raise();
        return snap;
    }

    public ContextPressureSnapshot? GetPressure(string conversationId)
    {
        lock (_gate) return _pressure.TryGetValue(conversationId ?? "", out var s) ? s : null;
    }

    public IReadOnlyList<ContextPressureSnapshot> RecentPressure(int max = 50)
    {
        lock (_gate) return _recentPressure.Take(Math.Max(1, max)).ToList();
    }

    public IReadOnlyList<CompactionResult> RecentCompactions(int max = 50)
    {
        lock (_gate) return _recentCompactions.Take(Math.Max(1, max)).ToList();
    }

    public bool IsDegraded(string conversationId) { lock (_gate) return _degraded.Contains(conversationId ?? ""); }
    public bool EngineResetFailed(string conversationId) { lock (_gate) return _resetFailed.Contains(conversationId ?? ""); }

    public bool RequestEngineReset(string conversationId)
    {
        var id = string.IsNullOrWhiteSpace(conversationId) ? "default" : conversationId;
        var ok = false;
        if (_reset is not null) { try { ok = _reset(id); } catch { ok = false; } }
        lock (_gate) { if (ok || _reset is null) _resetFailed.Remove(id); else _resetFailed.Add(id); }
        Publish(new ContextEngineContextReset(id, ok) { Severity = ok || _reset is null ? DomainEventSeverity.Info : DomainEventSeverity.Warning });
        Raise();
        return ok;
    }

    public void ForgetCompaction(string conversationId)
    {
        var id = string.IsNullOrWhiteSpace(conversationId) ? "default" : conversationId;
        try { _store.Remove(id); } catch {                                                                    }
        lock (_gate)
        {
            _pressure.Remove(id);
            _assembly.Remove(id);
            _degraded.Remove(id);
            _resetFailed.Remove(id);
        }
        Raise();
    }


    public SessionCompaction? GetActiveCompaction(string conversationId) => _store.Get(conversationId);

    public void ReportAssembly(string conversationId, ContextAssemblyDiagnostics diagnostics)
    {
        if (string.IsNullOrWhiteSpace(conversationId) || diagnostics is null) return;
        lock (_gate) _assembly[conversationId] = diagnostics;
    }

    public ContextAssemblyDiagnostics GetAssembly(string conversationId)
    {
        lock (_gate) return _assembly.TryGetValue(conversationId ?? "", out var d) ? d : ContextAssemblyDiagnostics.Empty;
    }


    public async Task<CompactionResult> CompactAsync(CompactionRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var convId = string.IsNullOrWhiteSpace(request.ConversationId) ? "default" : request.ConversationId;
        var sw = Stopwatch.StartNew();

        if (!request.Manual)
        {
            var p = GetPressure(convId);
            if (p is not null && !p.NeedsCompaction)
                return Finish(CompactionResult.NotNeeded(convId));
        }

        var window = request.Window ?? Array.Empty<ChatMessage>();
        var keep = Math.Max(1, _policy.MinRecentTurnsToKeep);
        var sourceCount = Math.Max(0, window.Count - keep);
        if (sourceCount <= 0)
            return Finish(new CompactionResult(CompactionOutcome.Skipped, convId, null, false, false, "nothing old enough to compact", sw.Elapsed.TotalMilliseconds));

        var source = window.Take(sourceCount).ToList();
        Publish(new ContextCompactionStarted(convId, source.Count, request.Manual));

        if (_archive is not null)
        {
            bool archived;
            try { archived = await _archive(convId, source, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { return Degrade(convId, "archive", ex.GetType().Name, sw); }
            if (!archived) return Degrade(convId, "archive", "archive reported failure", sw);
        }

        if (!_summarizer.IsAvailable)
            return Degrade(convId, "summarize", "no summarizer engine available", sw);

        var previous = _store.Get(convId);
        string summaryText;
        bool redacted;
        try
        {
            var prompt = SessionCompactionPrompt.Build(
                SessionCompactionPrompt.LoadTemplate(), previous?.Summary, source, _policy.MaxSummaryTokens, out var redactedIn);
            var raw = await _summarizer.SummarizeAsync(prompt, _policy.MaxSummaryTokens, ct).ConfigureAwait(false);
            var (clean, redactedOut) = SessionCompactionPrompt.RedactTracked(raw ?? string.Empty);
            summaryText = EnforceTokenCap(clean.Trim(), _policy.MaxSummaryTokens);
            redacted = redactedIn || redactedOut;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { return Degrade(convId, "summarize", ex.GetType().Name, sw); }

        if (string.IsNullOrWhiteSpace(summaryText))
            return Degrade(convId, "summarize", "empty summary", sw);

        var sourceTokens = source.Sum(m => SafeCount(m.Content));
        var summaryTokens = SafeCount(summaryText);
        var compaction = new SessionCompaction
        {
            ConversationId = convId,
            CompactionId = "cmp-" + Guid.NewGuid().ToString("N")[..12],
            SourceFromIndex = 0,
            SourceToIndex = sourceCount - 1,
            SourceMessageCount = source.Count,
            SourceTokenEstimate = sourceTokens,
            Summary = summaryText,
            SummaryTokenEstimate = summaryTokens,
            PromptVersion = SessionCompactionPrompt.Version,
            ModelId = _summarizer.ModelId,
            PreviousCompactionId = previous?.CompactionId,
            Provenance = (request.MessageIds ?? Array.Empty<string>()).Take(sourceCount).ToList(),
            SourceHash = HashRange(convId, 0, sourceCount - 1, source.Count, previous?.CompactionId),
            ContainedRedactions = redacted,
            Estimated = true,
        };
        try { _store.Save(compaction); }
        catch (Exception ex) { return Degrade(convId, "persist", ex.GetType().Name, sw); }

        var resetConfirmed = false;
        if (_reset is not null)
        {
            try { resetConfirmed = _reset(convId); } catch { resetConfirmed = false; }
        }
        lock (_gate)
        {
            _degraded.Remove(convId);
            if (resetConfirmed || _reset is null) _resetFailed.Remove(convId); else _resetFailed.Add(convId);
        }

        Publish(new ContextLiveWindowTrimmed(convId, source.Count, sourceTokens));
        Publish(new ContextEngineContextReset(convId, resetConfirmed)
        { Severity = resetConfirmed || _reset is null ? DomainEventSeverity.Info : DomainEventSeverity.Warning });
        Publish(new ContextCompactionCompleted(convId, summaryTokens, sourceTokens, sw.Elapsed.TotalMilliseconds));

        return Finish(new CompactionResult(CompactionOutcome.Compacted, convId, compaction,
            EngineResetRequested: _reset is not null, EngineResetConfirmed: resetConfirmed,
            RedactedNote: redacted ? "summary redacted secret-like content" : "ok", sw.Elapsed.TotalMilliseconds));
    }


    private CompactionResult Degrade(string convId, string stage, string reason, Stopwatch sw)
    {
        lock (_gate) _degraded.Add(convId);
        Publish(new ContextCompactionFailed(convId, stage, reason) { Severity = DomainEventSeverity.Warning });
        Publish(new ContextCompactionDegraded(convId, $"{stage}: {reason}") { Severity = DomainEventSeverity.Warning });
        return Finish(new CompactionResult(
            _policy.KeepLiveWindowOnFailure ? CompactionOutcome.Degraded : CompactionOutcome.Failed,
            convId, null, false, false, $"{stage} failed; live window preserved", sw.Elapsed.TotalMilliseconds));
    }

    private CompactionResult Finish(CompactionResult result)
    {
        lock (_gate)
        {
            _recentCompactions.AddFirst(result);
            while (_recentCompactions.Count > MaxRecent) _recentCompactions.RemoveLast();
        }
        Raise();
        return result;
    }

    private string EnforceTokenCap(string text, int maxTokens)
    {
        if (string.IsNullOrEmpty(text)) return text;
        if (SafeCount(text) <= maxTokens) return text;
        var ratio = maxTokens / (double)Math.Max(1, SafeCount(text));
        var cut = Math.Max(16, (int)(text.Length * ratio));
        var clipped = text[..Math.Min(text.Length, cut)].TrimEnd();
        for (var i = 0; i < 3 && SafeCount(clipped) > maxTokens && clipped.Length > 16; i++)
            clipped = clipped[..(clipped.Length * 9 / 10)].TrimEnd();
        return clipped + " …[truncated]";
    }

    private int SafeCount(string? s)
    {
        try { return Math.Max(0, _count(s)); }
        catch { return string.IsNullOrEmpty(s) ? 0 : s!.Length / 4; }
    }

    private static string HashRange(string convId, int from, int to, int count, string? previousId)
    {
        var meta = $"{convId}|{from}|{to}|{count}|{previousId ?? "-"}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(meta)))[..32].ToLowerInvariant();
    }

    private void Publish(DomainEvent evt)
    {
        try { _bus?.Publish(evt with { Source = "RollingContext" }); } catch { }
    }

    private void Raise() { try { Changed?.Invoke(); } catch { } }
}
