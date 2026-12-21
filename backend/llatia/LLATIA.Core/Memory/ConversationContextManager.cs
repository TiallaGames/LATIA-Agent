
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Ai;

namespace LLATIA.Core.Memory;

public sealed record ContextManagerOptions
{
    public int ContextSize { get; init; } = 4096;

    public int ReserveTokensForResponse { get; init; } = 512;

    public double ArchiveThreshold { get; init; } = 0.80;

    public double TargetAfterArchive { get; init; } = 0.60;

    public int MinRoundsToKeep { get; init; } = 2;

    public bool ArchiveVerbatim { get; init; } = true;

    public bool ArchiveDistilled { get; init; } = true;

    public double VerbatimImportance { get; init; } = 1.2;

    public bool ScopeMemoriesToConversation { get; init; } = true;

    public int PerMessageOverheadTokens { get; init; } = 4;
}

public sealed class ConversationContextManager : IDisposable
{
    private sealed class Entry
    {
        public required ChatMessage Message { get; init; }
        public required int Tokens { get; init; }
    }

    private readonly string _conversationId;
    private readonly MemoryStore _store;
    private readonly IMemoryExtractor? _extractor;
    private readonly Func<string?, int> _countTokens;
    private readonly ContextManagerOptions _options;

    private readonly object _sync = new();
    private readonly List<Entry> _window = new();
    private int _systemTokens;

    private readonly SemaphoreSlim _maintainGate = new(1, 1);

    private Task _distillTail = Task.CompletedTask;
    private volatile bool _disposed;

    public event Action<int, int>? Archived;

    public event Action<Exception>? ArchiveFailed;

    public ConversationContextManager(
        string conversationId,
        MemoryStore store,
        Func<string?, int> tokenCounter,
        IMemoryExtractor? extractor = null,
        ContextManagerOptions? options = null)
    {
        _conversationId = string.IsNullOrEmpty(conversationId) ? "default" : conversationId;
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _countTokens = tokenCounter ?? throw new ArgumentNullException(nameof(tokenCounter));
        _extractor = extractor;
        _options = options ?? new ContextManagerOptions();
    }

    private int UsableBudget => Math.Max(256, _options.ContextSize - Math.Max(0, _options.ReserveTokensForResponse));


    public void AddUserMessage(string content) => AddMessage(new ChatMessage(ChatRole.User, content ?? string.Empty));

    public void AddAssistantMessage(string content) => AddMessage(new ChatMessage(ChatRole.Assistant, content ?? string.Empty));

    public void AddMessage(ChatMessage message)
    {
        if (message is null) return;
        var tokens = SafeCount(message.Content);
        lock (_sync) _window.Add(new Entry { Message = message, Tokens = tokens });
    }

    public void Seed(IEnumerable<ChatMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        lock (_sync)
        {
            _window.Clear();
            foreach (var m in messages)
                if (m is not null)
                    _window.Add(new Entry { Message = m, Tokens = SafeCount(m.Content) });
        }
    }

    public void Clear()
    {
        lock (_sync) { _window.Clear(); _systemTokens = 0; }
    }


    public int CurrentTokenCount { get { lock (_sync) return MeasureUsedLocked(); } }

    public double CurrentFillRatio { get { lock (_sync) return MeasureUsedLocked() / (double)UsableBudget; } }

    public IReadOnlyList<ChatMessage> Snapshot()
    {
        lock (_sync) return _window.Select(e => e.Message).ToList();
    }


    public async Task<IReadOnlyList<ChatMessage>> MaintainAndGetWindowAsync(
        string? systemPrompt, CancellationToken cancellationToken = default)
    {
        if (_disposed) return Snapshot();

        var systemTokens = SafeCount(systemPrompt);
        lock (_sync) _systemTokens = systemTokens;

        await _maintainGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var budget = UsableBudget;
            var roundsArchived = 0;
            var tokensFreed = 0;
            var triggered = false;

            while (!_disposed)
            {
                cancellationToken.ThrowIfCancellationRequested();

                List<ChatMessage>? block;
                lock (_sync)
                {
                    var fill = MeasureUsedLocked() / (double)budget;
                    var stopAt = triggered ? _options.TargetAfterArchive : _options.ArchiveThreshold;
                    if (fill < stopAt) break;
                    if (!TryPeekOldestRoundLocked(out block)) break;
                }

                await ArchiveRoundAsync(block!, cancellationToken).ConfigureAwait(false);

                lock (_sync)
                {
                    var n = Math.Min(block.Count, _window.Count);
                    for (var i = 0; i < n; i++) tokensFreed += _window[i].Tokens;
                    _window.RemoveRange(0, n);
                }

                roundsArchived++;
                triggered = true;
            }

            if (roundsArchived > 0) SafeRaise(Archived, roundsArchived, tokensFreed);
        }
        finally
        {
            _maintainGate.Release();
        }

        return Snapshot();
    }

    public Task FlushDistillationAsync()
    {
        Task tail;
        lock (_sync) tail = _distillTail;
        return tail;
    }

    private int MeasureUsedLocked()
    {
        var overheadPerMsg = Math.Max(0, _options.PerMessageOverheadTokens);
        var sum = _systemTokens + overheadPerMsg;
        foreach (var e in _window) sum += e.Tokens + overheadPerMsg;
        return sum;
    }

    private bool TryPeekOldestRoundLocked(out List<ChatMessage>? block)
    {
        block = null;
        if (_window.Count == 0) return false;

        var keepFloorMsgs = Math.Max(0, _options.MinRoundsToKeep) * 2;

        var end = -1;
        for (var i = 0; i < _window.Count; i++)
        {
            if (_window[i].Message.Role == ChatRole.Assistant) { end = i; break; }
        }

        var blockSize = end >= 0 ? end + 1 : 1;
        if (_window.Count - blockSize < keepFloorMsgs) return false;

        block = _window.GetRange(0, blockSize).Select(e => e.Message).ToList();
        return true;
    }

    public Task<bool> ArchiveRoundsAsync(IReadOnlyList<ChatMessage> rounds, CancellationToken cancellationToken = default)
        => _disposed ? Task.FromResult(true) : ArchiveRoundAsync(rounds, cancellationToken);

    private async Task<bool> ArchiveRoundAsync(IReadOnlyList<ChatMessage> round, CancellationToken ct)
    {
        if (round is null || round.Count == 0) return true;
        var ok = true;

        if (_options.ArchiveVerbatim)
        {
            try
            {
                var transcript = BuildTranscript(round);
                var now = DateTime.UtcNow;
                var record = new SemanticMemoryRecord
                {
                    Kind = SemanticMemoryKind.Summary,
                    Key = string.Empty,
                    Content = transcript,
                    Keywords = MemoryText.ExtractTerms(transcript),
                    ConversationId = _options.ScopeMemoriesToConversation ? _conversationId : null,
                    OriginSessionId = _conversationId,
                    Importance = _options.VerbatimImportance,
                    CreatedUtc = now,
                    LastAccessedUtc = now
                };
                await _store.UpsertSemanticMemoryAsync(record, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { SafeRaise(ArchiveFailed, ex); ok = false; }
        }

        if (_options.ArchiveDistilled && _extractor is not null)
            QueueDistillation(round);

        return ok;
    }

    private void QueueDistillation(IReadOnlyList<ChatMessage> round)
    {
        var snapshot = round.ToList();
        lock (_sync)
        {
            _distillTail = _distillTail.ContinueWith(
                async _ =>
                {
                    if (_disposed) return;
                    try
                    {
                        var memories = await _extractor!.ExtractAsync(snapshot, CancellationToken.None).ConfigureAwait(false);
                        foreach (var m in memories)
                            await _store.UpsertSemanticMemoryAsync(ToRecord(m), CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex) { SafeRaise(ArchiveFailed, ex); }
                },
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default).Unwrap();
        }
    }

    private SemanticMemoryRecord ToRecord(ExtractedMemory m)
    {
        var keywords = m.Keywords is { Count: > 0 }
            ? m.Keywords.SelectMany(k => MemoryText.ExtractTerms(k)).Distinct().ToList()
            : MemoryText.ExtractTerms((m.Key ?? string.Empty) + " " + m.Content);

        var now = DateTime.UtcNow;
        return new SemanticMemoryRecord
        {
            Kind = m.Kind,
            Key = m.Key ?? string.Empty,
            Content = m.Content.Trim(),
            Keywords = keywords,
            ConversationId = _options.ScopeMemoriesToConversation ? _conversationId : null,
            OriginSessionId = _conversationId,
            Importance = m.Importance,
            CreatedUtc = now,
            LastAccessedUtc = now
        };
    }

    private static string BuildTranscript(IReadOnlyList<ChatMessage> round)
    {
        var sb = new StringBuilder("[Archived conversation excerpt]\n");
        foreach (var m in round)
        {
            var tag = m.Role switch
            {
                ChatRole.System => "System",
                ChatRole.User => "User",
                ChatRole.Assistant => "Assistant",
                ChatRole.Tool => "Tool",
                _ => "User"
            };
            sb.Append(tag).Append(": ").Append(m.Content?.Trim()).Append('\n');
        }
        return sb.ToString().TrimEnd();
    }

    private int SafeCount(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        try { return Math.Max(0, _countTokens(text)); }
        catch { return Math.Max(1, text.Length / 4); }
    }

    private static void SafeRaise(Action<int, int>? handler, int a, int b)
    {
        try { handler?.Invoke(a, b); } catch {                                                        }
    }

    private static void SafeRaise(Action<Exception>? handler, Exception ex)
    {
        try { handler?.Invoke(ex); } catch {               }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _maintainGate.Dispose(); } catch {                   }
    }
}
