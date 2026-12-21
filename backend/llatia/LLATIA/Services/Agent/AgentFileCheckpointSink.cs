using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Tools;
using LLATIA.Core.Checkpoints;

namespace LLATIA.Services.Agent;

internal sealed class AgentFileCheckpointSink : IFileMutationCheckpointSink
{
    private const long MaximumSnapshotBytes = 1L * 1024 * 1024;
    private readonly ICheckpointService _service;
    private readonly int _maximumSnapshots;
    private readonly object _gate = new();
    private readonly Queue<CheckpointId> _owned = new();

    public AgentFileCheckpointSink(ICheckpointService service, int maximumSnapshots)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _maximumSnapshots = Math.Clamp(maximumSnapshots, 1, 10_000);
    }

    public async ValueTask<IFileMutationCheckpoint?> CaptureAsync(
        string sessionId,
        IReadOnlyList<string> paths,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var normalized = paths
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(Path.GetFullPath)
                .Distinct(OperatingSystem.IsWindows()
                    ? StringComparer.OrdinalIgnoreCase
                    : StringComparer.Ordinal)
                .ToArray();
            if (normalized.Length == 0)
            {
                return null;
            }

            var snapshots = new List<FileSnapshot>(normalized.Length);
            var skippedOversize = new List<string>();
            var skippedUnreadable = new List<string>();
            long total = 0;
            foreach (var path in normalized)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!File.Exists(path))
                {
                    if (Directory.Exists(path))
                    {
                        skippedUnreadable.Add(path);
                    }
                    else
                    {
                        snapshots.Add(new FileSnapshot(path, Existed: false, Bytes: null));
                    }
                    continue;
                }

                try
                {
                    var remaining = MaximumSnapshotBytes - total;
                    var size = new FileInfo(path).Length;
                    if (size > remaining)
                    {
                        skippedOversize.Add(path);
                        continue;
                    }

                    var bytes = await ReadBoundedSnapshotAsync(
                            path,
                            remaining,
                            cancellationToken)
                        .ConfigureAwait(false);
                    if (bytes is null)
                    {
                        skippedOversize.Add(path);
                        continue;
                    }

                    total += bytes.LongLength;
                    snapshots.Add(new FileSnapshot(path, Existed: true, bytes));
                }
                catch (Exception exception) when (IsSnapshotFailure(exception))
                {
                    skippedUnreadable.Add(path);
                }
            }

            var skipped = skippedOversize
                .Concat(skippedUnreadable)
                .Distinct(PathComparer)
                .ToArray();
            var warning = BuildCaptureWarning(skippedOversize, skippedUnreadable);

            var record = _service.Create(new CheckpointRequest
            {
                Scope = CheckpointScope.Other,
                Kind = CheckpointKind.Other,
                Source = "Agent file tools",
                CorrelationId = sessionId,
                Target = CheckpointTarget.For(
                    "workspace-files",
                    normalized.Length == 1
                        ? Path.GetFileName(normalized[0])
                        : $"{normalized.Length} workspace files"),
                Description = skipped.Length == 0
                    ? "Snapshot captured before an Agent write or patch operation."
                    : "Partial snapshot captured before an Agent write or patch operation.",
                PayloadSizeBytes = total,
                Rollback = token => RestoreAsync(snapshots, skipped, token),
            });
            if (record is null)
            {
                return new WarningOnlyHandle(
                    AppendSentence(
                        warning,
                        "No rollback checkpoint was created because the checkpoint store rejected the snapshot."));
            }

            lock (_gate)
            {
                _owned.Enqueue(record.Id);
                while (_owned.Count > _maximumSnapshots)
                {
                    _service.Expire(_owned.Dequeue());
                }
            }

            return new Handle(_service, record.Id, warning);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new WarningOnlyHandle(
                "No rollback checkpoint was created because the pre-mutation files could not be captured.");
        }
    }

    private static async Task<byte[]?> ReadBoundedSnapshotAsync(
        string path,
        long maximumBytes,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.ReadWrite | FileShare.Delete,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
            });
        if (stream.Length > maximumBytes)
        {
            return null;
        }

        var bytes = new byte[checked((int)stream.Length)];
        var read = 0;
        while (read < bytes.Length)
        {
            var count = await stream.ReadAsync(
                    bytes.AsMemory(read, bytes.Length - read),
                    cancellationToken)
                .ConfigureAwait(false);
            if (count == 0)
            {
                break;
            }

            read += count;
        }

        var probe = new byte[1];
        if (await stream.ReadAsync(probe, cancellationToken).ConfigureAwait(false) != 0)
        {
            return null;
        }

        if (read != bytes.Length)
        {
            Array.Resize(ref bytes, read);
        }

        return bytes;
    }

    private static async Task<RollbackResult> RestoreAsync(
        IReadOnlyList<FileSnapshot> snapshots,
        IReadOnlyList<string> skipped,
        CancellationToken cancellationToken)
    {
        var restored = 0;
        var failedDeletes = new List<string>();
        var failedRestores = new List<string>();
        foreach (var snapshot in snapshots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!snapshot.Existed)
            {
                try
                {
                    var attributes = TryGetAttributes(snapshot.Path);
                    if (attributes is null)
                    {
                        restored++;
                    }
                    else if (attributes.Value.HasFlag(FileAttributes.Directory))
                    {
                        failedDeletes.Add(snapshot.Path);
                    }
                    else
                    {
                        File.Delete(snapshot.Path);
                        restored++;
                    }
                }
                catch (Exception exception) when (IsSnapshotFailure(exception))
                {
                    failedDeletes.Add(snapshot.Path);
                }
                continue;
            }

            string? temporary = null;
            try
            {
                var parent = Path.GetDirectoryName(snapshot.Path);
                if (string.IsNullOrWhiteSpace(parent))
                {
                    failedRestores.Add(snapshot.Path);
                    continue;
                }

                Directory.CreateDirectory(parent);
                temporary = Path.Combine(parent, $".llatia-rollback.{Guid.NewGuid():N}");
                await File.WriteAllBytesAsync(temporary, snapshot.Bytes!, cancellationToken)
                    .ConfigureAwait(false);
                File.Move(temporary, snapshot.Path, overwrite: true);
                temporary = null;
                restored++;
            }
            catch (Exception exception) when (IsSnapshotFailure(exception))
            {
                failedRestores.Add(snapshot.Path);
            }
            finally
            {
                if (temporary is not null)
                {
                    try
                    {
                        File.Delete(temporary);
                    }
                    catch
                    {
                    }
                }
            }
        }

        if (skipped.Count > 0 || failedDeletes.Count > 0 || failedRestores.Count > 0)
        {
            var details = new List<string>();
            AddRestoreDetail(details, "not captured", skipped);
            AddRestoreDetail(details, "could not remove", failedDeletes);
            AddRestoreDetail(details, "could not restore", failedRestores);
            var prefix = restored == 0
                ? "No workspace file was restored."
                : $"Restored {restored} workspace file(s).";
            return RollbackResult.Manual(
                $"{prefix} Manual action is required for {string.Join("; ", details)}.");
        }

        return RollbackResult.Ok(
            $"Restored {restored} workspace file(s) captured before the Agent mutation.");
    }

    private static FileAttributes? TryGetAttributes(string path)
    {
        try
        {
            return File.GetAttributes(path);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static bool IsSnapshotFailure(Exception exception) =>
        exception is IOException
            or UnauthorizedAccessException
            or ArgumentException
            or NotSupportedException;

    private static string? BuildCaptureWarning(
        IReadOnlyList<string> skippedOversize,
        IReadOnlyList<string> skippedUnreadable)
    {
        var warnings = new List<string>();
        if (skippedOversize.Count > 0)
        {
            warnings.Add(
                $"Rollback checkpoint skipped files outside its size budget: {DescribePaths(skippedOversize)}.");
        }
        if (skippedUnreadable.Count > 0)
        {
            warnings.Add(
                $"Rollback checkpoint could not read: {DescribePaths(skippedUnreadable)}.");
        }

        if (warnings.Count == 0)
        {
            return null;
        }

        warnings.Add("Changes to those files cannot be restored from this checkpoint.");
        return string.Join(' ', warnings);
    }

    private static void AddRestoreDetail(
        ICollection<string> details,
        string label,
        IReadOnlyList<string> paths)
    {
        if (paths.Count > 0)
        {
            details.Add($"{label}: {DescribePaths(paths)}");
        }
    }

    private static string DescribePaths(IReadOnlyList<string> paths)
    {
        const int maximumShown = 5;
        var shown = paths
            .Take(maximumShown)
            .Select(path => Path.GetFileName(path) is { Length: > 0 } name ? name : path)
            .ToArray();
        var suffix = paths.Count > maximumShown
            ? $" (+{paths.Count - maximumShown} more)"
            : string.Empty;
        return string.Join(", ", shown) + suffix;
    }

    private static string AppendSentence(string? first, string second) =>
        string.IsNullOrWhiteSpace(first) ? second : $"{first} {second}";

    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private sealed record FileSnapshot(string Path, bool Existed, byte[]? Bytes);

    private sealed class Handle(
        ICheckpointService service,
        CheckpointId id,
        string? warning)
        : IFileMutationCheckpoint
    {
        private int _completed;

        public string? Warning { get; } = warning;

        public void Commit()
        {
            if (Interlocked.Exchange(ref _completed, 1) == 0)
            {
                service.Commit(id, "Agent file mutation completed.");
            }
        }

        public void Fail(string message)
        {
            if (Interlocked.Exchange(ref _completed, 1) == 0)
            {
                service.Fail(id, message);
            }
        }
    }

    private sealed class WarningOnlyHandle(string warning) : IFileMutationCheckpoint
    {
        public string Warning { get; } = warning;

        public void Commit()
        {
        }

        public void Fail(string message)
        {
        }
    }
}
