
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Core.Ai;

public sealed record SnapshotDiskConsentRequest(
    string Directory,
    long ProjectedTotalBytes,
    long PendingBytes,
    long FreeDiskBytes)
{
    public double FractionOfFreeSpace => FreeDiskBytes <= 0 ? 1d : (double)ProjectedTotalBytes / FreeDiskBytes;
}

public sealed record ConversationSnapshotCachePolicy
{
    public double MemoryFractionOfAvailable { get; init; } = 0.20;

    public double DiskFractionOfFree { get; init; } = 0.10;

    public double ConsentAtFractionOfFree { get; init; } = 0.02;

    public long ConsentNoticeBytes { get; init; } = 1L * 1024 * 1024 * 1024;

    public double RejectSingleAboveFractionOfFree { get; init; } = 0.05;

    public Func<string, long> ProbeFreeDiskBytes { get; init; } = DefaultFreeDiskBytes;

    public Func<long> ProbeAvailableMemoryBytes { get; init; } = DefaultAvailableMemoryBytes;

    public static long DefaultFreeDiskBytes(string directory)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(directory));
            return string.IsNullOrEmpty(root) ? 0 : new DriveInfo(root).AvailableFreeSpace;
        }
        catch
        {
            return 0;
        }
    }

    public static long DefaultAvailableMemoryBytes()
    {
        try
        {
            var info = GC.GetGCMemoryInfo();
            var free = info.TotalAvailableMemoryBytes - info.MemoryLoadBytes;
            return free > 0 ? free : 0;
        }
        catch
        {
            return 0;
        }
    }
}

public enum SnapshotAdmission
{
    Memory,
    Disk,
    RejectedTooLarge,
    RejectedNoConsent,
    Failed,
}

public sealed class ConversationSnapshotCache : IDisposable
{
    private readonly ConversationSnapshotCachePolicy _policy;
    private readonly string _directory;
    private readonly Func<SnapshotDiskConsentRequest, CancellationToken, Task<bool>>? _requestConsent;
    private readonly object _gate = new();

    private readonly Dictionary<string, MemoryEntry> _memory = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DiskEntry> _disk = new(StringComparer.Ordinal);
    private long _memoryBytes;
    private long _diskBytes;
    private long _tick;

    private bool? _diskConsent;

    private sealed class MemoryEntry
    {
        public required LlamaSharpEngine.ConversationSnapshot Snapshot { get; init; }
        public long Bytes { get; init; }
        public long LastUsed { get; set; }
    }

    private sealed class DiskEntry
    {
        public required string Path { get; init; }
        public long Bytes { get; init; }
        public long LastUsed { get; set; }
    }

    public ConversationSnapshotCache(
        string directory,
        ConversationSnapshotCachePolicy? policy = null,
        Func<SnapshotDiskConsentRequest, CancellationToken, Task<bool>>? requestConsent = null)
    {
        _directory = directory ?? throw new ArgumentNullException(nameof(directory));
        _policy = policy ?? new ConversationSnapshotCachePolicy();
        _requestConsent = requestConsent;
    }

    public long MemoryBytes { get { lock (_gate) return _memoryBytes; } }

    public long DiskBytes { get { lock (_gate) return _diskBytes; } }

    public long CurrentMemoryBudgetBytes =>
        (long)(_policy.ProbeAvailableMemoryBytes() * _policy.MemoryFractionOfAvailable);

    public long CurrentDiskBudgetBytes =>
        (long)(_policy.ProbeFreeDiskBytes(_directory) * _policy.DiskFractionOfFree);

    public async Task<SnapshotAdmission> StoreAsync(
        string key,
        LlamaSharpEngine.ConversationSnapshot snapshot,
        Func<string, bool> saveToFile,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(saveToFile);

        var bytes = Math.Max(0, snapshot.SizeInBytes);
        var freeDisk = _policy.ProbeFreeDiskBytes(_directory);

        if (bytes > freeDisk * _policy.RejectSingleAboveFractionOfFree)
        {
            snapshot.Dispose();
            return SnapshotAdmission.RejectedTooLarge;
        }

        Remove(key);

        var memoryBudget = CurrentMemoryBudgetBytes;
        if (bytes <= memoryBudget)
        {
            lock (_gate)
            {
                EvictMemoryUntilFitsLocked(bytes, memoryBudget);
                if (_memoryBytes + bytes <= memoryBudget)
                {
                    _memory[key] = new MemoryEntry { Snapshot = snapshot, Bytes = bytes, LastUsed = ++_tick };
                    _memoryBytes += bytes;
                    return SnapshotAdmission.Memory;
                }
            }
        }

        var admitted = await TryAdmitToDiskAsync(key, bytes, freeDisk, saveToFile, cancellationToken)
            .ConfigureAwait(false);
        snapshot.Dispose();
        return admitted;
    }

    private async Task<SnapshotAdmission> TryAdmitToDiskAsync(
        string key,
        long bytes,
        long freeDisk,
        Func<string, bool> saveToFile,
        CancellationToken cancellationToken)
    {
        long projected;
        var diskBudget = (long)(freeDisk * _policy.DiskFractionOfFree);
        lock (_gate)
        {
            EvictDiskUntilFitsLocked(bytes, diskBudget);
            projected = _diskBytes + bytes;
            if (projected > diskBudget)
                return SnapshotAdmission.RejectedTooLarge;
        }

        var consentThreshold = Math.Min(
            (long)(freeDisk * _policy.ConsentAtFractionOfFree),
            _policy.ConsentNoticeBytes);

        if (projected > consentThreshold)
        {
            bool? decided;
            lock (_gate) decided = _diskConsent;

            if (decided is null)
            {
                if (_requestConsent is null)
                    return SnapshotAdmission.RejectedNoConsent;

                bool granted;
                try
                {
                    granted = await _requestConsent(
                        new SnapshotDiskConsentRequest(_directory, projected, bytes, freeDisk),
                        cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    granted = false;
                }

                lock (_gate) _diskConsent ??= granted;
                decided = granted;
            }

            if (decided != true)
                return SnapshotAdmission.RejectedNoConsent;
        }

        var path = Path.Combine(_directory, SafeFileName(key) + ".kv");
        try
        {
            Directory.CreateDirectory(_directory);
            if (!saveToFile(path))
                return SnapshotAdmission.Failed;

            var actual = new FileInfo(path).Length;
            lock (_gate)
            {
                _disk[key] = new DiskEntry { Path = path, Bytes = actual, LastUsed = ++_tick };
                _diskBytes += actual;
            }
            return SnapshotAdmission.Disk;
        }
        catch
        {
            TryDelete(path);
            return SnapshotAdmission.Failed;
        }
    }

    public bool TryTake(
        string key,
        Func<string, bool> loadFromFile,
        out LlamaSharpEngine.ConversationSnapshot? snapshot)
    {
        snapshot = null;
        if (string.IsNullOrWhiteSpace(key)) return false;

        lock (_gate)
        {
            if (_memory.TryGetValue(key, out var hot))
            {
                hot.LastUsed = ++_tick;
                snapshot = hot.Snapshot;
                return true;
            }
        }

        DiskEntry? cold;
        lock (_gate)
        {
            if (!_disk.TryGetValue(key, out cold)) return false;
            cold.LastUsed = ++_tick;
        }

        try
        {
            return loadFromFile(cold.Path);
        }
        catch
        {
            return false;
        }
    }

    public void Remove(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return;

        LlamaSharpEngine.ConversationSnapshot? drop = null;
        string? file = null;
        lock (_gate)
        {
            if (_memory.Remove(key, out var hot))
            {
                _memoryBytes -= hot.Bytes;
                drop = hot.Snapshot;
            }
            if (_disk.Remove(key, out var cold))
            {
                _diskBytes -= cold.Bytes;
                file = cold.Path;
            }
        }
        drop?.Dispose();
        if (file is not null) TryDelete(file);
    }

    public void Clear()
    {
        List<LlamaSharpEngine.ConversationSnapshot> drops;
        List<string> files;
        lock (_gate)
        {
            drops = _memory.Values.Select(entry => entry.Snapshot).ToList();
            files = _disk.Values.Select(entry => entry.Path).ToList();
            _memory.Clear();
            _disk.Clear();
            _memoryBytes = 0;
            _diskBytes = 0;
        }

        foreach (var snapshot in drops) snapshot.Dispose();
        foreach (var file in files) TryDelete(file);
    }

    private void EvictMemoryUntilFitsLocked(long incoming, long budget)
    {
        while (_memoryBytes + incoming > budget && _memory.Count > 0)
        {
            var oldest = _memory.OrderBy(kv => kv.Value.LastUsed).First();
            _memory.Remove(oldest.Key);
            _memoryBytes -= oldest.Value.Bytes;
            oldest.Value.Snapshot.Dispose();
        }
    }

    private void EvictDiskUntilFitsLocked(long incoming, long budget)
    {
        while (_diskBytes + incoming > budget && _disk.Count > 0)
        {
            var oldest = _disk.OrderBy(kv => kv.Value.LastUsed).First();
            _disk.Remove(oldest.Key);
            _diskBytes -= oldest.Value.Bytes;
            TryDelete(oldest.Value.Path);
        }
    }

    private static string SafeFileName(string key)
    {
        Span<char> buffer = stackalloc char[key.Length];
        var invalid = Path.GetInvalidFileNameChars();
        for (var i = 0; i < key.Length; i++)
            buffer[i] = Array.IndexOf(invalid, key[i]) >= 0 ? '_' : key[i];
        return new string(buffer);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch {                                    }
    }

    public void Dispose()
    {
        List<LlamaSharpEngine.ConversationSnapshot> hot;
        List<string> cold;
        lock (_gate)
        {
            hot = _memory.Values.Select(e => e.Snapshot).ToList();
            cold = _disk.Values.Select(e => e.Path).ToList();
            _memory.Clear();
            _disk.Clear();
            _memoryBytes = 0;
            _diskBytes = 0;
        }
        foreach (var s in hot) s.Dispose();
        foreach (var f in cold) TryDelete(f);
    }
}
