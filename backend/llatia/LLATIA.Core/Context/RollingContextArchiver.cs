
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Ai;
using LLATIA.Core.Memory;

namespace LLATIA.Core.Context;

public sealed class RollingContextArchiver
{
    private readonly MemoryStore _store;
    private readonly IMemoryExtractor? _extractor;
    private readonly Func<string?, int> _count;
    private readonly ConcurrentDictionary<string, ConversationContextManager> _managers = new(StringComparer.OrdinalIgnoreCase);

    public RollingContextArchiver(MemoryStore store, IMemoryExtractor? extractor = null, Func<string?, int>? tokenCounter = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _extractor = extractor;
        _count = tokenCounter ?? (s => MemoryStore.EstimateTokens(s));
    }

    public Task<bool> ArchiveAsync(string conversationId, IReadOnlyList<ChatMessage> window, CancellationToken ct)
    {
        if (window is null || window.Count == 0) return Task.FromResult(true);
        var ccm = _managers.GetOrAdd(
            string.IsNullOrWhiteSpace(conversationId) ? "default" : conversationId,
            id => new ConversationContextManager(id, _store, _count, _extractor));
        return ccm.ArchiveRoundsAsync(window, ct);
    }
}
