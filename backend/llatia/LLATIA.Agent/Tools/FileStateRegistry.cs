
namespace LLATIA.Agent.Tools;

public sealed class FileStateRegistry
{
    public const int MaxPathsPerAgent = 4096;
    public const int MaxGlobalWriters = 4096;

    private readonly object _stateGate = new();
    private readonly object _lockGate = new();
    private readonly Dictionary<string, OrderedMap<string, ReadStamp>> _reads =
        new(StringComparer.Ordinal);
    private readonly OrderedMap<string, WriterStamp> _lastWriters;
    private readonly Dictionary<string, SemaphoreSlim> _pathLocks;
    private readonly StringComparer _pathComparer;
    private readonly TimeProvider _timeProvider;

    public FileStateRegistry(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _pathComparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        _lastWriters = new OrderedMap<string, WriterStamp>(_pathComparer);
        _pathLocks = new Dictionary<string, SemaphoreSlim>(_pathComparer);
    }

    public static FileStateRegistry Shared { get; } = new();

    public async ValueTask<IAsyncDisposable> AcquirePathAsync(
        string resolvedPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resolvedPath);
        SemaphoreSlim semaphore;
        lock (_lockGate)
        {
            if (!_pathLocks.TryGetValue(resolvedPath, out semaphore!))
            {
                semaphore = new SemaphoreSlim(1, 1);
                _pathLocks.Add(resolvedPath, semaphore);
            }
        }

        await semaphore.WaitAsync(cancellationToken);
        return new AsyncReleaser(semaphore);
    }

    public void RecordRead(string taskId, string resolvedPath, bool partial = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        ArgumentException.ThrowIfNullOrWhiteSpace(resolvedPath);
        if (!TryGetMtime(resolvedPath, out var mtime))
        {
            return;
        }

        var stamp = new ReadStamp(mtime, _timeProvider.GetUtcNow(), partial);
        lock (_stateGate)
        {
            var agentReads = GetAgentReads(taskId);
            agentReads.Set(resolvedPath, stamp);
            agentReads.Trim(MaxPathsPerAgent);
        }
    }

    public void NoteWrite(string taskId, string resolvedPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        ArgumentException.ThrowIfNullOrWhiteSpace(resolvedPath);
        if (!TryGetMtime(resolvedPath, out var mtime))
        {
            return;
        }

        var now = _timeProvider.GetUtcNow();
        lock (_stateGate)
        {
            _lastWriters.Set(resolvedPath, new WriterStamp(taskId, now));
            _lastWriters.Trim(MaxGlobalWriters);
            var agentReads = GetAgentReads(taskId);
            agentReads.Set(resolvedPath, new ReadStamp(mtime, now, Partial: false));
            agentReads.Trim(MaxPathsPerAgent);
        }
    }

    public string? CheckStale(string taskId, string resolvedPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        ArgumentException.ThrowIfNullOrWhiteSpace(resolvedPath);

        ReadStamp? read = null;
        WriterStamp? writer = null;
        lock (_stateGate)
        {
            if (_reads.TryGetValue(taskId, out var agentReads)
                && agentReads.TryGetValue(resolvedPath, out var readStamp))
            {
                read = readStamp;
            }

            if (_lastWriters.TryGetValue(resolvedPath, out var writerStamp))
            {
                writer = writerStamp;
            }
        }

        if (read is null && writer is null)
        {
            return null;
        }

        if (!TryGetMtime(resolvedPath, out var currentMtime))
        {
            return null;
        }

        if (writer is not null
            && !string.Equals(writer.TaskId, taskId, StringComparison.Ordinal))
        {
            if (read is null)
            {
                return $"{resolvedPath} was modified by sibling subagent '{writer.TaskId}', but this agent never read it. Read the file before writing.";
            }

            if (writer.WrittenAt > read.ReadAt)
            {
                return $"{resolvedPath} was modified by sibling subagent '{writer.TaskId}' after this agent's last read. Re-read the file before writing.";
            }
        }

        if (read is not null)
        {
            if (currentMtime != read.ModifiedAt)
            {
                return $"{resolvedPath} was modified since this agent last read it (external edit or unrecorded writer). Re-read the file before writing.";
            }

            if (read.Partial)
            {
                return $"{resolvedPath} was last read with offset/limit pagination. Re-read the whole file before overwriting it.";
            }

            return null;
        }

        return $"{resolvedPath} was not read by this agent. Read the file first so the write does not overwrite another writer's work.";
    }

    public IReadOnlyDictionary<string, IReadOnlyList<string>> WritesSince(
        string excludedTaskId,
        DateTimeOffset since,
        IEnumerable<string> paths)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(excludedTaskId);
        ArgumentNullException.ThrowIfNull(paths);
        var selected = new HashSet<string>(paths, _pathComparer);
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        lock (_stateGate)
        {
            foreach (var pair in _lastWriters.Items)
            {
                if (string.Equals(pair.Value.TaskId, excludedTaskId, StringComparison.Ordinal)
                    || pair.Value.WrittenAt < since
                    || !selected.Contains(pair.Key))
                {
                    continue;
                }

                if (!result.TryGetValue(pair.Value.TaskId, out var writerPaths))
                {
                    writerPaths = [];
                    result.Add(pair.Value.TaskId, writerPaths);
                }

                writerPaths.Add(pair.Key);
            }
        }

        return result.ToDictionary(
            pair => pair.Key,
            pair => (IReadOnlyList<string>)pair.Value.ToArray(),
            StringComparer.Ordinal);
    }

    public IReadOnlyList<string> KnownReads(string taskId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        lock (_stateGate)
        {
            return _reads.TryGetValue(taskId, out var reads)
                ? reads.Items.Select(pair => pair.Key).ToArray()
                : [];
        }
    }

    internal void Clear()
    {
        lock (_stateGate)
        {
            _reads.Clear();
            _lastWriters.Clear();
        }

        lock (_lockGate)
        {
            foreach (var semaphore in _pathLocks.Values)
            {
                semaphore.Dispose();
            }

            _pathLocks.Clear();
        }
    }

    private OrderedMap<string, ReadStamp> GetAgentReads(string taskId)
    {
        if (!_reads.TryGetValue(taskId, out var reads))
        {
            reads = new OrderedMap<string, ReadStamp>(_pathComparer);
            _reads.Add(taskId, reads);
        }

        return reads;
    }

    private static bool TryGetMtime(string path, out DateTime modifiedAt)
    {
        try
        {
            if (!File.Exists(path))
            {
                modifiedAt = default;
                return false;
            }

            modifiedAt = File.GetLastWriteTimeUtc(path);
            return true;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            modifiedAt = default;
            return false;
        }
    }

    private sealed record ReadStamp(
        DateTime ModifiedAt,
        DateTimeOffset ReadAt,
        bool Partial);

    private sealed record WriterStamp(string TaskId, DateTimeOffset WrittenAt);

    private sealed class AsyncReleaser : IAsyncDisposable
    {
        private SemaphoreSlim? _semaphore;

        public AsyncReleaser(SemaphoreSlim semaphore)
        {
            _semaphore = semaphore;
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref _semaphore, null)?.Release();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class OrderedMap<TKey, TValue>
        where TKey : notnull
    {
        private readonly Dictionary<TKey, LinkedListNode<KeyValuePair<TKey, TValue>>> _nodes;
        private readonly LinkedList<KeyValuePair<TKey, TValue>> _order = [];

        public OrderedMap(IEqualityComparer<TKey> comparer)
        {
            _nodes = new Dictionary<TKey, LinkedListNode<KeyValuePair<TKey, TValue>>>(comparer);
        }

        public IEnumerable<KeyValuePair<TKey, TValue>> Items => _order;

        public void Set(TKey key, TValue value)
        {
            if (_nodes.TryGetValue(key, out var existing))
            {
                existing.Value = new KeyValuePair<TKey, TValue>(key, value);
                return;
            }

            var node = _order.AddLast(new KeyValuePair<TKey, TValue>(key, value));
            _nodes.Add(key, node);
        }

        public bool TryGetValue(TKey key, out TValue value)
        {
            if (_nodes.TryGetValue(key, out var node))
            {
                value = node.Value.Value;
                return true;
            }

            value = default!;
            return false;
        }

        public void Trim(int maximum)
        {
            while (_nodes.Count > maximum && _order.First is not null)
            {
                _nodes.Remove(_order.First.Value.Key);
                _order.RemoveFirst();
            }
        }

        public void Clear()
        {
            _nodes.Clear();
            _order.Clear();
        }
    }
}
