using System.Buffers;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace LLATIA.Agent.Kanban;

public sealed partial class KanbanService
{
    public async Task<KanbanAttachmentRecord> AddAttachmentAsync(
        string? board,
        string taskId,
        string filename,
        Stream content,
        string? contentType = null,
        string? uploadedBy = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (!content.CanRead)
        {
            throw new ArgumentException("Attachment stream must be readable.", nameof(content));
        }

        var normalizedTaskId = _paths.ValidateTaskId(taskId);
        var safeName = SanitizeAttachmentFilename(filename);
        var slug = await ResolveBoardAsync(board, cancellationToken).ConfigureAwait(false);
        if (await GetTaskAsync(slug, normalizedTaskId, cancellationToken).ConfigureAwait(false) is null)
        {
            throw new ArgumentException($"Unknown task '{normalizedTaskId}'.", nameof(taskId));
        }

        if (content.CanSeek)
        {
            try
            {
                if (content.Length - content.Position > KanbanConstants.AttachmentMaximumBytes)
                {
                    throw new KanbanAttachmentTooLargeException(
                        KanbanConstants.AttachmentMaximumBytes);
                }
            }
            catch (NotSupportedException)
            {
            }
        }

        var directory = _paths.TaskAttachmentsDirectory(slug, normalizedTaskId);
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(directory, $".upload-{Guid.NewGuid():N}.tmp");
        string? storedPath = null;
        long size = 0;
        try
        {
            var buffer = ArrayPool<byte>.Shared.Rent(81_920);
            try
            {
                await using var output = new FileStream(
                    temporaryPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 81_920,
                    FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.WriteThrough);
                while (true)
                {
                    var count = await content.ReadAsync(
                        buffer.AsMemory(0, buffer.Length),
                        cancellationToken).ConfigureAwait(false);
                    if (count == 0)
                    {
                        break;
                    }

                    if (size + count > KanbanConstants.AttachmentMaximumBytes)
                    {
                        throw new KanbanAttachmentTooLargeException(
                            KanbanConstants.AttachmentMaximumBytes);
                    }

                    await output.WriteAsync(
                        buffer.AsMemory(0, count),
                        cancellationToken).ConfigureAwait(false);
                    size += count;
                }

                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            storedPath = MoveToCollisionFreePath(temporaryPath, directory, safeName);
            temporaryPath = string.Empty;

            return await WriteAsync(
                slug,
                async (connection, transaction, _, token) =>
                {
                    if (await ReadTaskByIdAsync(
                        connection,
                        transaction,
                        normalizedTaskId,
                        token).ConfigureAwait(false) is null)
                    {
                        throw new ArgumentException(
                            $"Unknown task '{normalizedTaskId}'.",
                            nameof(taskId));
                    }

                    var createdAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    await using var command = connection.CreateCommand();
                    command.Transaction = transaction;
                    command.CommandText =
                        "INSERT INTO task_attachments "
                        + "(task_id, filename, stored_path, content_type, size, uploaded_by, created_at) "
                        + "VALUES($task_id, $filename, $stored_path, $content_type, $size, $uploaded_by, $created_at); "
                        + "SELECT last_insert_rowid();";
                    AddParameter(command, "$task_id", normalizedTaskId);
                    AddParameter(command, "$filename", Path.GetFileName(storedPath));
                    AddParameter(command, "$stored_path", storedPath);
                    AddParameter(command, "$content_type", NormalizeOptionalText(contentType, 500));
                    AddParameter(command, "$size", size);
                    AddParameter(command, "$uploaded_by", NormalizeOptionalText(uploadedBy, 200));
                    AddParameter(command, "$created_at", createdAt);
                    var id = Convert.ToInt64(
                        await command.ExecuteScalarAsync(token).ConfigureAwait(false),
                        CultureInfo.InvariantCulture);
                    await AppendEventAsync(
                        connection,
                        transaction,
                        normalizedTaskId,
                        "attached",
                        new
                        {
                            filename = Path.GetFileName(storedPath),
                            size,
                            by = NormalizeOptionalText(uploadedBy, 200),
                        },
                        token).ConfigureAwait(false);
                    return new KanbanAttachmentRecord(
                        id,
                        normalizedTaskId,
                        Path.GetFileName(storedPath),
                        storedPath,
                        NormalizeOptionalText(contentType, 500),
                        size,
                        NormalizeOptionalText(uploadedBy, 200),
                        FromUnixTime(createdAt));
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            TryDeleteFile(temporaryPath);
            if (storedPath is not null)
            {
                TryDeleteFile(storedPath);
            }

            throw;
        }
    }

    public Task<IReadOnlyList<KanbanAttachmentRecord>> ListAttachmentsAsync(
        string? board,
        string taskId,
        CancellationToken cancellationToken = default)
    {
        var normalizedTaskId = _paths.ValidateTaskId(taskId);
        return ReadAsync<IReadOnlyList<KanbanAttachmentRecord>>(
            board,
            (connection, _, token) => ReadAttachmentsAsync(
                connection,
                normalizedTaskId,
                token),
            cancellationToken);
    }

    public async Task<Stream> OpenAttachmentReadAsync(
        string? board,
        long attachmentId,
        CancellationToken cancellationToken = default)
    {
        if (attachmentId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(attachmentId));
        }

        var slug = await ResolveBoardAsync(board, cancellationToken).ConfigureAwait(false);
        var attachment = await ReadAsync<KanbanAttachmentRecord?>(
            slug,
            (connection, _, token) => ReadAttachmentAsync(
                connection,
                transaction: null,
                attachmentId,
                token),
            cancellationToken).ConfigureAwait(false);
        if (attachment is null)
        {
            throw new FileNotFoundException($"Kanban attachment {attachmentId} does not exist.");
        }

        if (!IsSafeManagedAttachmentPath(slug, attachment))
        {
            throw new InvalidDataException(
                "Attachment metadata points outside the board-managed attachment directory.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        return new FileStream(
            attachment.StoredPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81_920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    public async Task<KanbanAttachmentRecord?> DeleteAttachmentAsync(
        string? board,
        long attachmentId,
        CancellationToken cancellationToken = default)
    {
        if (attachmentId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(attachmentId));
        }

        var result = await WriteAsync(
            board,
            async (connection, transaction, slug, token) =>
            {
                var attachment = await ReadAttachmentAsync(
                    connection,
                    transaction,
                    attachmentId,
                    token).ConfigureAwait(false);
                if (attachment is null)
                {
                    return (Board: slug, Attachment: (KanbanAttachmentRecord?)null);
                }

                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "DELETE FROM task_attachments WHERE id=$id;";
                AddParameter(command, "$id", attachmentId);
                _ = await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                await AppendEventAsync(
                    connection,
                    transaction,
                    attachment.TaskId,
                    "attachment_removed",
                    new { filename = attachment.Filename },
                    token).ConfigureAwait(false);
                return (Board: slug, Attachment: (KanbanAttachmentRecord?)attachment);
            },
            cancellationToken).ConfigureAwait(false);

        if (result.Attachment is { } deleted)
        {
            DeleteManagedAttachmentFile(result.Board, deleted);
            TryDeleteEmptyTaskAttachmentDirectory(result.Board, deleted.TaskId);
        }

        return result.Attachment;
    }

    private static async Task<IReadOnlyList<KanbanAttachmentRecord>> ReadAttachmentsAsync(
        SqliteConnection connection,
        string taskId,
        CancellationToken cancellationToken,
        SqliteTransaction? transaction = null)
    {
        var attachments = new List<KanbanAttachmentRecord>();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "SELECT * FROM task_attachments WHERE task_id=$task_id "
            + "ORDER BY created_at ASC, id ASC;";
        AddParameter(command, "$task_id", taskId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            attachments.Add(ReadAttachment(reader));
        }

        return attachments;
    }

    private static async Task<KanbanAttachmentRecord?> ReadAttachmentAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        long attachmentId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT * FROM task_attachments WHERE id=$id;";
        AddParameter(command, "$id", attachmentId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadAttachment(reader)
            : null;
    }

    private static KanbanAttachmentRecord ReadAttachment(SqliteDataReader reader)
        => new(
            RequiredInt64(reader, "id"),
            RequiredString(reader, "task_id"),
            RequiredString(reader, "filename"),
            RequiredString(reader, "stored_path"),
            NullableString(reader, "content_type"),
            RequiredInt64(reader, "size"),
            NullableString(reader, "uploaded_by"),
            FromUnixTime(RequiredInt64(reader, "created_at")));

    private static string SanitizeAttachmentFilename(string? filename)
    {
        var leaf = (filename ?? string.Empty)
            .Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .LastOrDefault()
            ?.Trim()
            ?? string.Empty;
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        var normalized = new string(leaf
            .Where(character => !char.IsControl(character) && !invalid.Contains(character))
            .ToArray())
            .Trim()
            .TrimStart('.')
            .Trim();
        if (normalized.Length == 0)
        {
            throw new ArgumentException("Attachment filename is invalid.", nameof(filename));
        }

        return normalized[..Math.Min(normalized.Length, 200)];
    }

    private static string MoveToCollisionFreePath(
        string temporaryPath,
        string directory,
        string safeName)
    {
        var firstDot = safeName.IndexOf('.');
        var stem = firstDot < 0 ? safeName : safeName[..firstDot];
        var extension = firstDot < 0 ? string.Empty : safeName[firstDot..];
        for (var suffix = 0; suffix < 10_000; suffix++)
        {
            var candidateName = suffix == 0
                ? safeName
                : $"{stem} ({suffix}){extension}";
            var candidate = Path.Combine(directory, candidateName);
            try
            {
                File.Move(temporaryPath, candidate, overwrite: false);
                return Path.GetFullPath(candidate);
            }
            catch (IOException) when (File.Exists(candidate))
            {
            }
        }

        throw new IOException("Unable to allocate a collision-free attachment filename.");
    }

    private bool IsSafeManagedAttachmentPath(
        string board,
        KanbanAttachmentRecord attachment)
    {
        if (!_paths.IsManagedAttachmentPath(board, attachment.TaskId, attachment.StoredPath))
        {
            return false;
        }

        var taskDirectory = Path.GetFullPath(
            _paths.TaskAttachmentsDirectory(board, attachment.TaskId));
        var storedPath = Path.GetFullPath(attachment.StoredPath);
        if (!string.Equals(
            Path.GetDirectoryName(storedPath),
            taskDirectory,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            if (Directory.Exists(taskDirectory)
                && File.GetAttributes(taskDirectory).HasFlag(FileAttributes.ReparsePoint))
            {
                return false;
            }

            return !File.Exists(storedPath)
                || !File.GetAttributes(storedPath).HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void DeleteManagedAttachmentFile(
        string board,
        KanbanAttachmentRecord attachment)
    {
        if (IsSafeManagedAttachmentPath(board, attachment))
        {
            TryDeleteFile(attachment.StoredPath);
        }
    }

    private void TryDeleteEmptyTaskAttachmentDirectory(string board, string taskId)
    {
        var directory = _paths.TaskAttachmentsDirectory(board, taskId);
        try
        {
            if (Directory.Exists(directory)
                && !Directory.EnumerateFileSystemEntries(directory).Any()
                && !File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
            {
                Directory.Delete(directory, recursive: false);
            }
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}
