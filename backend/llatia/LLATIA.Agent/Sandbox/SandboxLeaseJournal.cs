using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

namespace LLATIA.Agent.Sandbox;

internal sealed class SandboxLeaseJournal
{
    private const string Format = "llatia-sandbox-lease-v1";
    private const string MetadataFileName = ".llatia-lease.json";
    private const string LockFileName = ".llatia-lease.lock";
    private const int MaximumMetadataBytes = 16 * 1024;
    private const int MaximumCleanupEntries = 10_000;
    private static readonly ConcurrentDictionary<string, byte> LiveBrokers =
        new(StringComparer.Ordinal);
    private static readonly object JournalGate = new();
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };

    private readonly string _brokerId;
    private readonly TimeProvider _timeProvider;
    private readonly SandboxStorage _storage;
    private readonly ConcurrentDictionary<string, FileStream> _leaseLocks =
        new(StringComparer.Ordinal);
    private int _disposed;

    public SandboxLeaseJournal(
        string brokerId,
        TimeProvider timeProvider,
        SandboxStorage storage)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(brokerId);
        _brokerId = brokerId;
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        if (!LiveBrokers.TryAdd(brokerId, 0))
        {
            throw new InvalidOperationException("The sandbox broker journal is already registered.");
        }
    }

    public void Write(SandboxLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (!string.Equals(lease.BrokerId, _brokerId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The lease belongs to another sandbox broker.");
        }

        lock (JournalGate)
        {
            var sandboxRoot = EnsureSandboxRoot(lease.WorkspaceRoot);
            var leaseDirectory = ResolveDirectLeaseDirectory(sandboxRoot, lease.Id);
            if (Directory.Exists(leaseDirectory) || File.Exists(leaseDirectory))
            {
                throw new IOException("The sandbox lease directory already exists.");
            }

            Directory.CreateDirectory(leaseDirectory);
            RejectReparsePoint(leaseDirectory, "A sandbox lease directory cannot be a reparse point.");
            FileStream? leaseLock = null;
            try
            {
                leaseLock = new FileStream(
                    Path.Combine(leaseDirectory, LockFileName),
                    FileMode.CreateNew,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.WriteThrough);
                leaseLock.WriteByte(1);
                leaseLock.Flush(flushToDisk: true);
                if (!_leaseLocks.TryAdd(lease.Id, leaseLock))
                {
                    throw new InvalidOperationException("The sandbox lease lock is already tracked.");
                }

                var metadata = new LeaseMetadata(
                    Format,
                    lease.Id,
                    _brokerId,
                    lease.Profile.Id,
                    lease.Backend,
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(lease.WorkspaceRoot)),
                    lease.CreatedAt,
                    lease.ExpiresAt);
                var payload = JsonSerializer.Serialize(metadata, JsonOptions);
                if (Encoding.UTF8.GetByteCount(payload) > MaximumMetadataBytes)
                {
                    throw new InvalidDataException("The sandbox lease metadata exceeded its safety limit.");
                }

                File.WriteAllText(
                    Path.Combine(leaseDirectory, MetadataFileName),
                    payload,
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                _storage.EnsurePrivateRoot(
                    lease.WorkspaceRoot,
                    lease.Id,
                    lease.PrivateRoot);
            }
            catch
            {
                if (_leaseLocks.TryRemove(lease.Id, out var tracked))
                {
                    tracked.Dispose();
                }
                else
                {
                    leaseLock?.Dispose();
                }
                TryDeleteFailedWriteDirectory(sandboxRoot, leaseDirectory, lease.Id);
                throw;
            }
        }
    }

    public int CleanupStale(
        string workspaceRoot,
        IReadOnlySet<string> activeLeaseIds)
    {
        ArgumentNullException.ThrowIfNull(activeLeaseIds);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        lock (JournalGate)
        {
            var sandboxRoot = EnsureSandboxRoot(workspaceRoot);
            var removed = 0;
            foreach (var directory in Directory.EnumerateDirectories(sandboxRoot))
            {
                if (!TryReadValidatedMetadata(
                        sandboxRoot,
                        directory,
                        workspaceRoot,
                        out var metadata))
                {
                    continue;
                }

                var activeHere = activeLeaseIds.Contains(metadata.LeaseId)
                                 && string.Equals(
                                     metadata.BrokerId,
                                     _brokerId,
                                     StringComparison.Ordinal);
                var ownerIsLive = LiveBrokers.ContainsKey(metadata.BrokerId);
                var expired = metadata.ExpiresAt <= _timeProvider.GetUtcNow();
                if (activeHere || (!expired && ownerIsLive))
                {
                    continue;
                }

                if (TryDeleteValidatedLeaseDirectory(
                        sandboxRoot,
                        directory,
                        workspaceRoot,
                        metadata.LeaseId,
                        expectedBrokerId: null))
                {
                    removed++;
                }
            }

            return removed;
        }
    }

    public void Release(SandboxLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        lock (JournalGate)
        {
            if (_leaseLocks.TryRemove(lease.Id, out var leaseLock))
            {
                leaseLock.Dispose();
            }

            string sandboxRoot;
            string leaseDirectory;
            try
            {
                sandboxRoot = EnsureSandboxRoot(lease.WorkspaceRoot);
                leaseDirectory = ResolveDirectLeaseDirectory(sandboxRoot, lease.Id);
            }
            catch (Exception exception) when (IsExpectedFileException(exception))
            {
                return;
            }

            _ = TryDeleteValidatedLeaseDirectory(
                sandboxRoot,
                leaseDirectory,
                lease.WorkspaceRoot,
                lease.Id,
                _brokerId);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            foreach (var leaseLock in _leaseLocks.Values)
            {
                leaseLock.Dispose();
            }
            _leaseLocks.Clear();
            LiveBrokers.TryRemove(_brokerId, out _);
        }
    }

    private static bool TryDeleteValidatedLeaseDirectory(
        string sandboxRoot,
        string leaseDirectory,
        string workspaceRoot,
        string expectedLeaseId,
        string? expectedBrokerId)
    {
        try
        {
            if (!TryReadValidatedMetadata(
                    sandboxRoot,
                    leaseDirectory,
                    workspaceRoot,
                    out var metadata)
                || !string.Equals(metadata.LeaseId, expectedLeaseId, StringComparison.Ordinal)
                || expectedBrokerId is not null
                && !string.Equals(metadata.BrokerId, expectedBrokerId, StringComparison.Ordinal)
                || ContainsReparsePointOrExcessiveTree(leaseDirectory))
            {
                return false;
            }

            var verified = ResolveDirectLeaseDirectory(sandboxRoot, metadata.LeaseId);
            if (!string.Equals(
                    Path.TrimEndingDirectorySeparator(verified),
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(leaseDirectory)),
                    PathComparison))
            {
                return false;
            }

            var lockPath = Path.Combine(verified, LockFileName);
            if (!File.Exists(lockPath))
            {
                return false;
            }
            RejectReparsePoint(lockPath, "Sandbox lease locks cannot be reparse points.");
            using (var cleanupLock = new FileStream(
                       lockPath,
                       FileMode.Open,
                       FileAccess.ReadWrite,
                       FileShare.None,
                       bufferSize: 1,
                       FileOptions.None))
            {
                if (cleanupLock.Length != 1)
                {
                    return false;
                }
            }
            if (ContainsReparsePointOrExcessiveTree(verified))
            {
                return false;
            }
            if (OperatingSystem.IsWindows()
                && metadata.Backend == ExecutionBackendKind.WindowsAppContainer
                && !WindowsAppContainer.TryDeleteProfileForLease(metadata.LeaseId))
            {
                return false;
            }
            Directory.Delete(verified, recursive: true);
            return true;
        }
        catch (Exception exception) when (IsExpectedFileException(exception))
        {
            return false;
        }
    }

    private static void TryDeleteFailedWriteDirectory(
        string sandboxRoot,
        string leaseDirectory,
        string leaseId)
    {
        try
        {
            var verified = ResolveDirectLeaseDirectory(sandboxRoot, leaseId);
            if (!string.Equals(
                    Path.TrimEndingDirectorySeparator(verified),
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(leaseDirectory)),
                    PathComparison)
                || !Directory.Exists(verified)
                || ContainsReparsePointOrExcessiveTree(verified))
            {
                return;
            }
            Directory.Delete(verified, recursive: true);
        }
        catch (Exception exception) when (IsExpectedFileException(exception))
        {
        }
    }

    private static bool TryReadValidatedMetadata(
        string sandboxRoot,
        string leaseDirectory,
        string workspaceRoot,
        out LeaseMetadata metadata)
    {
        metadata = default!;
        try
        {
            var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(leaseDirectory));
            var parent = Path.TrimEndingDirectorySeparator(
                Path.GetDirectoryName(directory)
                ?? throw new InvalidDataException("The lease directory has no parent."));
            if (!string.Equals(
                    parent,
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(sandboxRoot)),
                    PathComparison)
                || !IsLeaseId(Path.GetFileName(directory))
                || !Directory.Exists(directory))
            {
                return false;
            }

            RejectReparsePoint(directory, "Sandbox cleanup does not follow reparse points.");
            var metadataPath = Path.Combine(directory, MetadataFileName);
            if (!File.Exists(metadataPath))
            {
                return false;
            }
            RejectReparsePoint(metadataPath, "Sandbox metadata cannot be a reparse point.");
            var info = new FileInfo(metadataPath);
            if (info.Length is <= 0 or > MaximumMetadataBytes)
            {
                return false;
            }

            var candidate = JsonSerializer.Deserialize<LeaseMetadata>(
                File.ReadAllText(metadataPath, Encoding.UTF8),
                JsonOptions);
            if (candidate is null
                || !string.Equals(candidate.Format, Format, StringComparison.Ordinal)
                || !IsLeaseId(candidate.LeaseId)
                || !string.Equals(candidate.LeaseId, Path.GetFileName(directory), StringComparison.Ordinal)
                || !IsBrokerId(candidate.BrokerId)
                || string.IsNullOrWhiteSpace(candidate.ProfileId)
                || candidate.ProfileId.Length > 256
                || !Enum.IsDefined(candidate.Backend)
                || candidate.CreatedAt > candidate.ExpiresAt
                || !PathsEqual(candidate.WorkspaceRoot, workspaceRoot))
            {
                return false;
            }

            metadata = candidate;
            return true;
        }
        catch (Exception exception) when (IsExpectedFileException(exception)
                                           || exception is JsonException)
        {
            return false;
        }
    }

    private string EnsureSandboxRoot(string workspaceRoot) =>
        _storage.EnsureWorkspaceLeaseRoot(workspaceRoot);

    private static string ResolveDirectLeaseDirectory(string sandboxRoot, string leaseId)
    {
        if (!IsLeaseId(leaseId))
        {
            throw new InvalidDataException("The sandbox lease id is invalid.");
        }

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sandboxRoot));
        var candidate = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(Path.Combine(root, leaseId)));
        var parent = Path.TrimEndingDirectorySeparator(
            Path.GetDirectoryName(candidate)
            ?? throw new InvalidDataException("The sandbox lease directory has no parent."));
        if (!string.Equals(parent, root, PathComparison))
        {
            throw new InvalidDataException("The sandbox lease directory escaped its journal root.");
        }
        return candidate;
    }

    private static bool ContainsReparsePointOrExcessiveTree(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        var entries = 0;
        while (pending.TryPop(out var directory))
        {
            RejectReparsePoint(directory, "Sandbox cleanup does not follow reparse points.");
            foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                entries++;
                if (entries > MaximumCleanupEntries)
                {
                    return true;
                }
                RejectReparsePoint(entry.FullName, "Sandbox cleanup does not follow reparse points.");
                if (entry is DirectoryInfo child)
                {
                    pending.Push(child.FullName);
                }
            }
        }
        return false;
    }

    private static void RejectReparsePoint(string path, string message)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException(message);
        }
    }

    private static bool IsLeaseId(string value) =>
        value.Length == 38
        && value.StartsWith("lease_", StringComparison.Ordinal)
        && value.AsSpan(6).ToString().All(Uri.IsHexDigit);

    private static bool IsBrokerId(string value) =>
        value.Length == 39
        && value.StartsWith("broker_", StringComparison.Ordinal)
        && value.AsSpan(7).ToString().All(Uri.IsHexDigit);

    private static bool PathsEqual(string left, string right) =>
        string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
            PathComparison);

    private static bool IsExpectedFileException(Exception exception) =>
        exception is IOException
            or UnauthorizedAccessException
            or ArgumentException
            or NotSupportedException
            or InvalidOperationException;

    private sealed record LeaseMetadata(
        string Format,
        string LeaseId,
        string BrokerId,
        string ProfileId,
        ExecutionBackendKind Backend,
        string WorkspaceRoot,
        DateTimeOffset CreatedAt,
        DateTimeOffset ExpiresAt);
}
