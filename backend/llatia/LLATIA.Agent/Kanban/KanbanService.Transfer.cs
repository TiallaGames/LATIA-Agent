using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LLATIA.Agent.Kanban;

public sealed partial class KanbanService
{
    private const string BoardArchiveFormat = "llatia-kanban-board";
    private const int BoardArchiveFormatVersion = 1;
    private const int BoardArchiveMaximumEntries = 20_000;
    private const long BoardArchiveMaximumBytes = 4L * 1024 * 1024 * 1024;
    private const long BoardArchiveMaximumDatabaseBytes = 1024L * 1024 * 1024;
    private const long BoardArchiveMaximumMetadataBytes = 1024 * 1024;
    private const double BoardArchiveMaximumCompressionRatio = 500d;

    public async Task<KanbanBoardExportResult> ExportBoardAsync(
        string board,
        string destinationPath,
        bool includeAttachments = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        var slug = _paths.NormalizeBoardSlug(board, defaultWhenBlank: false);
        if (!_paths.BoardExists(slug))
        {
            throw new KeyNotFoundException($"Kanban board '{slug}' does not exist.");
        }

        var destination = NormalizeArchiveDestination(destinationPath);
        if (IsPathInside(destination, _paths.KanbanDirectory))
        {
            throw new InvalidOperationException(
                "Board archives cannot overwrite files inside LLATIA's live Kanban storage.");
        }

        if (File.Exists(destination))
        {
            throw new IOException($"Archive already exists: {destination}");
        }

        var destinationDirectory = Path.GetDirectoryName(destination)
            ?? throw new InvalidOperationException("The archive destination has no parent directory.");
        Directory.CreateDirectory(destinationDirectory);

        var temporaryRoot = Directory.CreateTempSubdirectory("llatia-board-export-").FullName;
        var stagedRoot = Path.Combine(temporaryRoot, slug);
        var stagedDatabase = Path.Combine(stagedRoot, "kanban.db");
        var temporaryArchive = Path.Combine(
            destinationDirectory,
            $".{Path.GetFileName(destination)}.{Guid.NewGuid():N}.tmp");
        try
        {
            Directory.CreateDirectory(stagedRoot);
            await CreateBoardSnapshotAsync(slug, stagedDatabase, cancellationToken)
                .ConfigureAwait(false);

            int attachmentFiles;
            int droppedAttachmentRows;
            Dictionary<string, long> counts;
            await using (var snapshot = await OpenTransferDatabaseAsync(
                             stagedDatabase,
                             SqliteOpenMode.ReadWrite,
                             cancellationToken).ConfigureAwait(false))
            {
                await ScrubMachineLocalStateAsync(snapshot, cancellationToken).ConfigureAwait(false);
                (attachmentFiles, droppedAttachmentRows) = await PrepareSnapshotAttachmentsAsync(
                    snapshot,
                    slug,
                    Path.Combine(stagedRoot, "attachments"),
                    includeAttachments,
                    cancellationToken).ConfigureAwait(false);
                counts = await CountPortableRowsAsync(snapshot, cancellationToken).ConfigureAwait(false);
                await ExecuteNonQueryAsync(
                    snapshot,
                    "PRAGMA journal_mode=DELETE; PRAGMA wal_checkpoint(TRUNCATE);",
                    cancellationToken).ConfigureAwait(false);
            }

            var metadata = await ReadBoardMetadataAsync(slug, cancellationToken).ConfigureAwait(false);
            var portableMetadata = new BoardMetadataDocument
            {
                Slug = slug,
                Name = metadata.Name,
                Description = metadata.Description,
                Icon = metadata.Icon,
                Color = metadata.Color,
                DefaultWorkdir = null,
                CreatedAt = metadata.CreatedAt?.ToUnixTimeSeconds(),
                Archived = false,
            };
            await WriteArchiveJsonAsync(
                Path.Combine(stagedRoot, "board.json"),
                portableMetadata,
                cancellationToken).ConfigureAwait(false);

            var manifest = new BoardArchiveManifest
            {
                Format = BoardArchiveFormat,
                FormatVersion = BoardArchiveFormatVersion,
                Board = slug,
                BoardName = metadata.Name,
                ExportedAt = _timeProvider.GetUtcNow().ToUnixTimeSeconds(),
                IncludesAttachments = includeAttachments,
                Counts = counts,
                AttachmentFiles = attachmentFiles,
            };
            await WriteArchiveJsonAsync(
                Path.Combine(stagedRoot, "manifest.json"),
                manifest,
                cancellationToken).ConfigureAwait(false);

            await CreateBoardZipAsync(
                temporaryRoot,
                slug,
                temporaryArchive,
                cancellationToken).ConfigureAwait(false);
            File.Move(temporaryArchive, destination, overwrite: false);

            return new KanbanBoardExportResult(
                slug,
                destination,
                new FileInfo(destination).Length,
                attachmentFiles,
                droppedAttachmentRows);
        }
        finally
        {
            TryDeleteTransferFile(temporaryArchive);
            TryDeleteDirectory(temporaryRoot);
        }
    }

    public async Task<KanbanBoardImportResult> ImportBoardAsync(
        string archivePath,
        string? requestedSlug = null,
        bool activate = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        var archive = Path.GetFullPath(Environment.ExpandEnvironmentVariables(archivePath.Trim()));
        if (!File.Exists(archive))
        {
            throw new FileNotFoundException("Board archive was not found.", archive);
        }

        var temporaryRoot = Directory.CreateTempSubdirectory("llatia-board-import-").FullName;
        string? landedDirectory = null;
        string? importStagingDirectory = null;
        try
        {
            var extractedRoot = await ExtractAndValidateBoardArchiveAsync(
                archive,
                temporaryRoot,
                cancellationToken).ConfigureAwait(false);
            var manifest = await ReadArchiveJsonAsync<BoardArchiveManifest>(
                Path.Combine(extractedRoot, "manifest.json"),
                BoardArchiveMaximumMetadataBytes,
                cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidDataException("Board archive manifest is empty.");
            ValidateManifest(manifest);

            var sourceDatabase = Path.Combine(extractedRoot, "kanban.db");
            await ValidateImportedDatabaseAsync(sourceDatabase, cancellationToken).ConfigureAwait(false);

            var requested = _paths.NormalizeBoardSlug(
                string.IsNullOrWhiteSpace(requestedSlug) ? manifest.Board : requestedSlug,
                defaultWhenBlank: false);
            var target = GetAvailableImportedBoardSlug(requested);

            BoardMetadataDocument? importedMetadata = null;
            var metadataPath = Path.Combine(extractedRoot, "board.json");
            if (File.Exists(metadataPath))
            {
                importedMetadata = await ReadArchiveJsonAsync<BoardMetadataDocument>(
                    metadataPath,
                    BoardArchiveMaximumMetadataBytes,
                    cancellationToken).ConfigureAwait(false);
            }

            Directory.CreateDirectory(_paths.BoardsRoot);
            importStagingDirectory = Path.Combine(
                _paths.BoardsRoot,
                $".import-{target}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(importStagingDirectory);
            File.Copy(sourceDatabase, Path.Combine(importStagingDirectory, "kanban.db"), overwrite: false);
            var extractedAttachments = Path.Combine(extractedRoot, "attachments");
            if (Directory.Exists(extractedAttachments))
            {
                await CopyExtractedAttachmentsAsync(
                    extractedAttachments,
                    Path.Combine(importStagingDirectory, "attachments"),
                    cancellationToken).ConfigureAwait(false);
            }

            landedDirectory = _paths.BoardDirectory(target);
            if (Directory.Exists(landedDirectory) || _paths.BoardExists(target))
            {
                throw new IOException($"Kanban board '{target}' was created while the archive was importing.");
            }

            Directory.Move(importStagingDirectory, landedDirectory);
            importStagingDirectory = null;

            var importedName = NormalizeBoardName(
                importedMetadata?.Name ?? manifest.BoardName,
                target);
            var boardRecord = new KanbanBoardRecord(
                target,
                importedName,
                importedMetadata?.Description ?? string.Empty,
                importedMetadata?.Icon ?? string.Empty,
                importedMetadata?.Color ?? string.Empty,
                DefaultWorkdir: null,
                importedMetadata?.CreatedAt is { } createdAt
                    ? DateTimeOffset.FromUnixTimeSeconds(createdAt)
                    : _timeProvider.GetUtcNow(),
                Archived: false,
                _paths.DatabasePath(target));
            await WriteBoardMetadataAsync(boardRecord, cancellationToken).ConfigureAwait(false);

            await using var connection = await OpenAsync(target, cancellationToken).ConfigureAwait(false);
            var relocation = await RelocateImportedBoardAsync(
                connection,
                target,
                cancellationToken).ConfigureAwait(false);
            await ValidateImportedDatabaseAsync(_paths.DatabasePath(target), cancellationToken)
                .ConfigureAwait(false);

            if (activate)
            {
                await SetCurrentBoardAsync(target, cancellationToken).ConfigureAwait(false);
            }

            var warnings = new List<string>();
            if (target != requested)
            {
                warnings.Add($"The board name was already in use; imported as '{target}'.");
            }

            if (relocation.DroppedAttachmentRows > 0)
            {
                warnings.Add(
                    $"{relocation.DroppedAttachmentRows} missing or unsafe attachment record(s) were removed.");
            }

            if (relocation.TasksParked > 0)
            {
                warnings.Add(
                    $"{relocation.TasksParked} directory/worktree task(s) moved to Triage because their old workspace is not portable.");
            }

            landedDirectory = null;
            return new KanbanBoardImportResult(
                target,
                requested,
                target != requested,
                importedName,
                relocation.AttachmentFiles,
                relocation.DroppedAttachmentRows,
                relocation.TasksParked,
                warnings);
        }
        finally
        {
            if (importStagingDirectory is not null)
            {
                TryDeleteDirectory(importStagingDirectory);
            }

            if (landedDirectory is not null)
            {
                TryDeleteDirectory(landedDirectory);
            }

            TryDeleteDirectory(temporaryRoot);
        }
    }

    private async Task CreateBoardSnapshotAsync(
        string slug,
        string destination,
        CancellationToken cancellationToken)
    {
        await using var source = await OpenAsync(slug, cancellationToken).ConfigureAwait(false);
        await using var snapshot = await OpenTransferDatabaseAsync(
            destination,
            SqliteOpenMode.ReadWriteCreate,
            cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        source.BackupDatabase(snapshot);
        cancellationToken.ThrowIfCancellationRequested();
    }

    private async Task<(int AttachmentFiles, int DroppedAttachmentRows)>
        PrepareSnapshotAttachmentsAsync(
            SqliteConnection snapshot,
            string sourceBoard,
            string destinationRoot,
            bool includeAttachments,
            CancellationToken cancellationToken)
    {
        var rows = new List<(long Id, string TaskId, string StoredPath)>();
        await using (var command = snapshot.CreateCommand())
        {
            command.CommandText = "SELECT id, task_id, stored_path FROM task_attachments ORDER BY id;";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2)));
            }
        }

        var copied = 0;
        var dropped = 0;
        var portablePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var transaction = snapshot.BeginTransaction(deferred: false);
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? taskId = null;
            string? fileName = null;
            string? sourcePath = null;
            try
            {
                taskId = _paths.ValidateTaskId(row.TaskId);
                sourcePath = Path.GetFullPath(row.StoredPath);
                fileName = Path.GetFileName(sourcePath);
                var info = new FileInfo(sourcePath);
                if (!includeAttachments
                    || string.IsNullOrWhiteSpace(fileName)
                    || !_paths.IsManagedAttachmentPath(sourceBoard, taskId, sourcePath)
                    || !info.Exists
                    || info.Length > KanbanConstants.AttachmentMaximumBytes
                    || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    throw new IOException("Attachment is missing, unsafe, or too large.");
                }

                var relative = $"attachments/{taskId}/{fileName}";
                if (!portablePaths.Add(relative))
                {
                    throw new IOException("Attachment archive path is duplicated.");
                }

                var destination = Path.Combine(destinationRoot, taskId, fileName);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                await CopyFileBoundedAsync(
                    sourcePath,
                    destination,
                    KanbanConstants.AttachmentMaximumBytes,
                    cancellationToken).ConfigureAwait(false);

                await using var update = snapshot.CreateCommand();
                update.Transaction = transaction;
                update.CommandText =
                    "UPDATE task_attachments SET filename=$filename,stored_path=$stored_path,size=$size "
                    + "WHERE id=$id;";
                AddParameter(update, "$filename", fileName);
                AddParameter(update, "$stored_path", relative);
                AddParameter(update, "$size", new FileInfo(destination).Length);
                AddParameter(update, "$id", row.Id);
                _ = await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                copied++;
            }
            catch (Exception exception) when (
                exception is IOException
                    or UnauthorizedAccessException
                    or ArgumentException
                    or NotSupportedException)
            {
                await using var delete = snapshot.CreateCommand();
                delete.Transaction = transaction;
                delete.CommandText = "DELETE FROM task_attachments WHERE id=$id;";
                AddParameter(delete, "$id", row.Id);
                _ = await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                dropped++;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        return (copied, dropped);
    }

    private async Task<ImportRelocationResult> RelocateImportedBoardAsync(
        SqliteConnection connection,
        string board,
        CancellationToken cancellationToken)
    {
        await ScrubMachineLocalStateAsync(connection, cancellationToken).ConfigureAwait(false);

        var rows = new List<(long Id, string TaskId, string StoredPath)>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT id, task_id, stored_path FROM task_attachments ORDER BY id;";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2)));
            }
        }

        var restored = 0;
        var dropped = 0;
        var referencedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var transaction = connection.BeginTransaction(deferred: false);
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var taskId = _paths.ValidateTaskId(row.TaskId);
                var portable = NormalizeArchivePath(row.StoredPath);
                if (portable.Count != 3
                    || !string.Equals(portable[0], "attachments", StringComparison.Ordinal)
                    || !string.Equals(portable[1], taskId, StringComparison.Ordinal))
                {
                    throw new InvalidDataException("Attachment row has a non-portable path.");
                }

                var landed = Path.GetFullPath(Path.Combine(
                    _paths.TaskAttachmentsDirectory(board, taskId),
                    portable[2]));
                var info = new FileInfo(landed);
                if (!_paths.IsManagedAttachmentPath(board, taskId, landed)
                    || !info.Exists
                    || info.Length > KanbanConstants.AttachmentMaximumBytes
                    || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    throw new InvalidDataException("Attachment file is missing or unsafe.");
                }

                referencedPaths.Add(landed);
                await using var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText =
                    "UPDATE task_attachments SET filename=$filename,stored_path=$stored_path,size=$size "
                    + "WHERE id=$id;";
                AddParameter(update, "$filename", portable[2]);
                AddParameter(update, "$stored_path", landed);
                AddParameter(update, "$size", info.Length);
                AddParameter(update, "$id", row.Id);
                _ = await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                restored++;
            }
            catch (Exception exception) when (
                exception is IOException
                    or UnauthorizedAccessException
                    or ArgumentException
                    or InvalidDataException
                    or NotSupportedException)
            {
                await using var delete = connection.CreateCommand();
                delete.Transaction = transaction;
                delete.CommandText = "DELETE FROM task_attachments WHERE id=$id;";
                AddParameter(delete, "$id", row.Id);
                _ = await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                dropped++;
            }
        }

        int parked;
        await using (var park = connection.CreateCommand())
        {
            park.Transaction = transaction;
            park.CommandText =
                "UPDATE tasks SET status='triage' WHERE workspace_kind IN ('dir','worktree') "
                + "AND status IN ('ready','running','todo','scheduled'); SELECT changes();";
            parked = Convert.ToInt32(
                await park.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
        }

        await using (var resetPaths = connection.CreateCommand())
        {
            resetPaths.Transaction = transaction;
            resetPaths.CommandText = "UPDATE tasks SET workspace_path=NULL,branch_name=NULL;";
            _ = await resetPaths.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var importedEvent = connection.CreateCommand())
        {
            importedEvent.Transaction = transaction;
            importedEvent.CommandText =
                "INSERT INTO task_events(task_id,run_id,kind,payload,created_at) "
                + "SELECT id,NULL,'imported',$payload,$created_at FROM tasks;";
            AddParameter(
                importedEvent,
                "$payload",
                JsonSerializer.Serialize(new { board }, BoardJsonOptions));
            AddParameter(importedEvent, "$created_at", _timeProvider.GetUtcNow().ToUnixTimeSeconds());
            _ = await importedEvent.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        RemoveUnreferencedImportedAttachments(board, referencedPaths);
        return new ImportRelocationResult(restored, dropped, parked);
    }

    private async Task ScrubMachineLocalStateAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow().ToUnixTimeSeconds();
        await using var transaction = connection.BeginTransaction(deferred: false);
        await ExecuteTransferNonQueryAsync(
            connection,
            transaction,
            "DELETE FROM kanban_notify_subs;",
            cancellationToken).ConfigureAwait(false);
        await ExecuteTransferNonQueryAsync(
            connection,
            transaction,
            "UPDATE tasks SET claim_lock=NULL,claim_expires=NULL,worker_pid=NULL,current_run_id=NULL,"
            + "last_heartbeat_at=NULL,session_id=NULL,project_id=NULL,consecutive_failures=0,"
            + "last_failure_error=NULL;",
            cancellationToken).ConfigureAwait(false);
        await ExecuteTransferNonQueryAsync(
            connection,
            transaction,
            "UPDATE tasks SET status='ready' WHERE status='running';",
            cancellationToken).ConfigureAwait(false);
        await using (var runs = connection.CreateCommand())
        {
            runs.Transaction = transaction;
            runs.CommandText =
                "UPDATE task_runs SET status='released',outcome=COALESCE(outcome,'reclaimed'),"
                + "ended_at=COALESCE(ended_at,$now),last_heartbeat_at=NULL "
                + "WHERE status='running';";
            AddParameter(runs, "$now", now);
            _ = await runs.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await ExecuteTransferNonQueryAsync(
            connection,
            transaction,
            "UPDATE task_runs SET claim_lock=NULL,claim_expires=NULL,worker_pid=NULL;",
            cancellationToken).ConfigureAwait(false);
        await ExecuteTransferNonQueryAsync(
            connection,
            transaction,
            "UPDATE task_events SET payload=NULL WHERE kind IN "
            + "('claimed','spawned','heartbeat','reclaim_deferred','workspace_resolved');",
            cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task ExecuteTransferNonQueryAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<SqliteConnection> OpenTransferDatabaseAsync(
        string path,
        SqliteOpenMode mode,
        CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            ForeignKeys = true,
        }.ToString());
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await ExecuteNonQueryAsync(
                connection,
                "PRAGMA trusted_schema=OFF; PRAGMA busy_timeout=10000;",
                cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task ValidateImportedDatabaseAsync(
        string path,
        CancellationToken cancellationToken)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length <= 0 || info.Length > BoardArchiveMaximumDatabaseBytes)
        {
            throw new InvalidDataException("Board archive database is missing, empty, or too large.");
        }

        await using var connection = await OpenTransferDatabaseAsync(
            path,
            SqliteOpenMode.ReadOnly,
            cancellationToken).ConfigureAwait(false);
        await using (var integrity = connection.CreateCommand())
        {
            integrity.CommandText = "PRAGMA quick_check;";
            var result = Convert.ToString(
                await integrity.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
            if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Board database failed SQLite validation: {result}");
            }
        }

        await using var schema = connection.CreateCommand();
        schema.CommandText =
            "SELECT type,name,sql FROM sqlite_master WHERE type IN ('trigger','view') "
            + "OR upper(COALESCE(sql,'')) LIKE 'CREATE VIRTUAL TABLE%';";
        await using var reader = await schema.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidDataException(
                $"Board database contains unsupported schema object '{reader.GetString(1)}'.");
        }

        await using var required = connection.CreateCommand();
        required.CommandText =
            "SELECT COUNT(*) FROM sqlite_master WHERE type='table' "
            + "AND name IN ('tasks','task_links','task_comments','task_events','task_runs','task_attachments');";
        var tableCount = Convert.ToInt32(
            await required.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
        if (tableCount != 6)
        {
            throw new InvalidDataException("Board database is missing required Kanban tables.");
        }
    }

    private static async Task<Dictionary<string, long>> CountPortableRowsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        string[] tables =
            ["tasks", "task_links", "task_comments", "task_events", "task_runs", "task_attachments"];
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var table in tables)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT COUNT(*) FROM {table};";
            counts[table] = Convert.ToInt64(
                await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
        }

        return counts;
    }

    private static async Task CreateBoardZipAsync(
        string stagingRoot,
        string boardSlug,
        string archivePath,
        CancellationToken cancellationToken)
    {
        await using var output = new FileStream(
            archivePath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            81_920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        var boardRoot = Path.Combine(stagingRoot, boardSlug);
        foreach (var file in Directory.EnumerateFiles(boardRoot, "*", SearchOption.AllDirectories)
                     .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var info = new FileInfo(file);
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                continue;
            }

            var relative = Path.GetRelativePath(stagingRoot, file).Replace('\\', '/');
            var entry = archive.CreateEntry(relative, CompressionLevel.Optimal);
            await using var input = new FileStream(
                file,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                81_920,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using var entryStream = entry.Open();
            await input.CopyToAsync(entryStream, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<string> ExtractAndValidateBoardArchiveAsync(
        string archivePath,
        string destinationRoot,
        CancellationToken cancellationToken)
    {
        var archiveInfo = new FileInfo(archivePath);
        if (archiveInfo.Length <= 0 || archiveInfo.Length > BoardArchiveMaximumBytes)
        {
            throw new InvalidDataException("Board archive is empty or exceeds the compressed-size limit.");
        }

        await using var stream = new FileStream(
            archivePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            81_920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);
        if (archive.Entries.Count == 0 || archive.Entries.Count > BoardArchiveMaximumEntries)
        {
            throw new InvalidDataException("Board archive has no files or contains too many entries.");
        }

        string? rootName = null;
        long totalBytes = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<(ZipArchiveEntry Entry, IReadOnlyList<string> Parts, long Limit)>();
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var parts = NormalizeArchivePath(entry.FullName);
            rootName ??= parts[0];
            if (!string.Equals(rootName, parts[0], StringComparison.Ordinal))
            {
                throw new InvalidDataException("Board archive must contain exactly one top-level directory.");
            }

            if (IsZipLink(entry))
            {
                throw new InvalidDataException($"Archive entry '{entry.FullName}' is a link.");
            }

            if (string.IsNullOrEmpty(entry.Name))
            {
                continue;
            }

            var relative = parts.Skip(1).ToArray();
            long entryLimit;
            if (relative.Length == 1 && relative[0] is "manifest.json" or "board.json")
            {
                entryLimit = BoardArchiveMaximumMetadataBytes;
            }
            else if (relative.Length == 1 && relative[0] == "kanban.db")
            {
                entryLimit = BoardArchiveMaximumDatabaseBytes;
            }
            else if (relative.Length == 3 && relative[0] == "attachments")
            {
                _ = _paths.ValidateTaskId(relative[1]);
                if (!string.Equals(relative[2], Path.GetFileName(relative[2]), StringComparison.Ordinal))
                {
                    throw new InvalidDataException($"Archive attachment '{entry.FullName}' is unsafe.");
                }

                entryLimit = KanbanConstants.AttachmentMaximumBytes;
            }
            else
            {
                throw new InvalidDataException($"Archive entry '{entry.FullName}' is not part of a Board export.");
            }

            var normalized = string.Join('/', parts);
            if (!seen.Add(normalized))
            {
                throw new InvalidDataException($"Archive contains duplicate path '{normalized}'.");
            }

            if (entry.Length < 0 || entry.Length > entryLimit)
            {
                throw new InvalidDataException($"Archive entry '{entry.FullName}' exceeds its size limit.");
            }

            if (entry.Length > 1024 * 1024
                && entry.CompressedLength > 0
                && (double)entry.Length / entry.CompressedLength > BoardArchiveMaximumCompressionRatio)
            {
                throw new InvalidDataException(
                    $"Archive entry '{entry.FullName}' exceeds the compression-ratio limit.");
            }

            totalBytes = checked(totalBytes + entry.Length);
            if (totalBytes > BoardArchiveMaximumBytes)
            {
                throw new InvalidDataException("Board archive exceeds the uncompressed-size limit.");
            }

            files.Add((entry, parts, entryLimit));
        }

        if (rootName is null)
        {
            throw new InvalidDataException("Board archive has no root directory.");
        }

        var extractedRoot = Path.Combine(destinationRoot, rootName);
        foreach (var (entry, parts, limit) in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var destination = Path.Combine(destinationRoot, Path.Combine(parts.ToArray()));
            if (!IsPathInside(destination, destinationRoot))
            {
                throw new InvalidDataException($"Archive entry '{entry.FullName}' escapes its destination.");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            await using var input = entry.Open();
            await using var output = new FileStream(
                destination,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                81_920,
                FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.WriteThrough);
            await CopyStreamBoundedAsync(input, output, limit, cancellationToken).ConfigureAwait(false);
        }

        if (!File.Exists(Path.Combine(extractedRoot, "manifest.json"))
            || !File.Exists(Path.Combine(extractedRoot, "kanban.db")))
        {
            throw new InvalidDataException("Board archive is missing manifest.json or kanban.db.");
        }

        return extractedRoot;
    }

    private static IReadOnlyList<string> NormalizeArchivePath(string path)
    {
        var normalized = (path ?? string.Empty).Trim().Replace('\\', '/');
        if (normalized.Length == 0
            || normalized.IndexOf('\0') >= 0
            || normalized.StartsWith('/')
            || Path.IsPathRooted(normalized)
            || (normalized.Length >= 2 && char.IsLetter(normalized[0]) && normalized[1] == ':'))
        {
            throw new InvalidDataException($"Archive path '{path}' is not a safe relative path.");
        }

        var parts = normalized.Split(
            '/',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0
            || parts.Any(part => part is "." or ".."
                                 || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
        {
            throw new InvalidDataException($"Archive path '{path}' contains unsafe components.");
        }

        return parts;
    }

    private static bool IsZipLink(ZipArchiveEntry entry)
    {
        var unixType = (entry.ExternalAttributes >> 16) & 0xF000;
        return unixType == 0xA000
            || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0;
    }

    private static void ValidateManifest(BoardArchiveManifest manifest)
    {
        if (!string.Equals(manifest.Format, BoardArchiveFormat, StringComparison.Ordinal))
        {
            throw new InvalidDataException("Archive is not an LLATIA Board export.");
        }

        if (manifest.FormatVersion <= 0 || manifest.FormatVersion > BoardArchiveFormatVersion)
        {
            throw new InvalidDataException(
                $"Board archive format {manifest.FormatVersion} is not supported by this LLATIA version.");
        }

        if (string.IsNullOrWhiteSpace(manifest.Board))
        {
            throw new InvalidDataException("Board archive does not identify its source Board.");
        }
    }

    private string GetAvailableImportedBoardSlug(string requested)
    {
        if (!_paths.BoardExists(requested) && requested != KanbanConstants.DefaultBoard)
        {
            return requested;
        }

        var stem = requested[..Math.Min(requested.Length, 58)].TrimEnd('-', '_');
        if (stem.Length == 0)
        {
            stem = "board";
        }

        for (var suffix = 2; suffix < int.MaxValue; suffix++)
        {
            var candidate = $"{stem}-{suffix}";
            if (!_paths.BoardExists(candidate))
            {
                return candidate;
            }
        }

        throw new IOException("Could not allocate a unique Board slug.");
    }

    private static string NormalizeArchiveDestination(string path)
    {
        var expanded = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path.Trim()));
        return Path.HasExtension(expanded) ? expanded : expanded + ".llatia-board.zip";
    }

    private static bool IsPathInside(string candidate, string root)
    {
        var fullCandidate = Path.GetFullPath(candidate);
        var fullRoot = Path.GetFullPath(root)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return fullCandidate.StartsWith(fullRoot, comparison);
    }

    private static async Task WriteArchiveJsonAsync<T>(
        string path,
        T value,
        CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(value, BoardJsonOptions) + "\n";
        await File.WriteAllTextAsync(
            path,
            json,
            new UTF8Encoding(false),
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<T?> ReadArchiveJsonAsync<T>(
        string path,
        long maximumBytes,
        CancellationToken cancellationToken)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length <= 0 || info.Length > maximumBytes)
        {
            throw new InvalidDataException($"Archive JSON '{Path.GetFileName(path)}' is missing or too large.");
        }

        try
        {
            var json = await File.ReadAllTextAsync(path, Encoding.UTF8, cancellationToken)
                .ConfigureAwait(false);
            return JsonSerializer.Deserialize<T>(json, BoardJsonOptions);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException(
                $"Archive JSON '{Path.GetFileName(path)}' is invalid.",
                exception);
        }
    }

    private static async Task CopyFileBoundedAsync(
        string source,
        string destination,
        long maximumBytes,
        CancellationToken cancellationToken)
    {
        await using var input = new FileStream(
            source,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            81_920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var output = new FileStream(
            destination,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            81_920,
            FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.WriteThrough);
        await CopyStreamBoundedAsync(input, output, maximumBytes, cancellationToken).ConfigureAwait(false);
    }

    private static async Task CopyStreamBoundedAsync(
        Stream input,
        Stream output,
        long maximumBytes,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[81_920];
        long total = 0;
        while (true)
        {
            var read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            total = checked(total + read);
            if (total > maximumBytes)
            {
                throw new InvalidDataException("Archive entry exceeded its declared safety limit while reading.");
            }

            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task CopyExtractedAttachmentsAsync(
        string sourceRoot,
        string destinationRoot,
        CancellationToken cancellationToken)
    {
        foreach (var source in Directory.EnumerateFiles(sourceRoot, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(sourceRoot, source);
            var destination = Path.Combine(destinationRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            await CopyFileBoundedAsync(
                source,
                destination,
                KanbanConstants.AttachmentMaximumBytes,
                cancellationToken).ConfigureAwait(false);
        }
    }

    private void RemoveUnreferencedImportedAttachments(
        string board,
        IReadOnlySet<string> referencedPaths)
    {
        var root = _paths.AttachmentsRoot(board);
        if (!Directory.Exists(root))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var full = Path.GetFullPath(file);
            if (!referencedPaths.Contains(full))
            {
                TryDeleteTransferFile(full);
            }
        }
    }

    private static void TryDeleteTransferFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private sealed class BoardArchiveManifest
    {
        public string Format { get; set; } = string.Empty;

        public int FormatVersion { get; set; }

        public string Board { get; set; } = string.Empty;

        public string BoardName { get; set; } = string.Empty;

        public long ExportedAt { get; set; }

        public bool IncludesAttachments { get; set; }

        public Dictionary<string, long> Counts { get; set; } = new(StringComparer.Ordinal);

        public int AttachmentFiles { get; set; }
    }

    private sealed record ImportRelocationResult(
        int AttachmentFiles,
        int DroppedAttachmentRows,
        int TasksParked);
}
