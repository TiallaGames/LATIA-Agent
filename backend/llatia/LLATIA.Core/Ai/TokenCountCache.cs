namespace LLATIA.Core.Ai;

internal sealed class TokenCountCache(int maxEntries = 512, int maxBytes = 2 * 1024 * 1024, int maxTextLength = 16384) : IDisposable
{
    private sealed record Entry(string Text, int Tokens, int Bytes);
    private readonly object _gate = new();
    private readonly Dictionary<string, LinkedListNode<Entry>> _entries = new(StringComparer.Ordinal);
    private readonly LinkedList<Entry> _recent = new();
    private int _bytes;
    private bool _disposed;

    public bool TryGet(string text, out int tokens)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(text, out var node))
            {
                _recent.Remove(node);
                _recent.AddLast(node);
                tokens = node.Value.Tokens;
                return true;
            }
        }
        tokens = 0;
        return false;
    }

    public void Put(string text, int tokens)
    {
        if (tokens < 0 || text.Length > maxTextLength) return;
        var bytes = (long)text.Length * sizeof(char) + 96;
        if (bytes > maxBytes || maxEntries <= 0) return;
        lock (_gate)
        {
            if (_disposed) return;
            if (_entries.Remove(text, out var old))
            {
                _recent.Remove(old);
                _bytes -= old.Value.Bytes;
            }
            while (_recent.First is { } first && (_entries.Count >= maxEntries || _bytes + bytes > maxBytes))
            {
                _recent.RemoveFirst();
                _entries.Remove(first.Value.Text);
                _bytes -= first.Value.Bytes;
            }
            var entry = new Entry(text, tokens, (int)bytes);
            _entries.Add(text, _recent.AddLast(entry));
            _bytes += entry.Bytes;
        }
    }

    public void Dispose()
    {
        lock (_gate) { _disposed = true; _entries.Clear(); _recent.Clear(); _bytes = 0; }
    }
}
