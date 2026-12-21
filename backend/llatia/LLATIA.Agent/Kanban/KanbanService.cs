using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LLATIA.Agent.Config;
using Microsoft.Data.Sqlite;

namespace LLATIA.Agent.Kanban;

public sealed partial class KanbanService : IKanbanService
{
    private const int BusyRetryCount = 4;
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> DatabaseGates =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> MetadataGates =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly JsonSerializerOptions BoardJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = true,
    };

    private readonly KanbanPaths _paths;
    private readonly TimeProvider _timeProvider;

    public KanbanService(AgentHome home, TimeProvider? timeProvider = null)
    {
        _paths = new KanbanPaths(home ?? throw new ArgumentNullException(nameof(home)));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public string RootDirectory => _paths.Root;

    public async Task InitializeBoardAsync(
        string? board = null,
        CancellationToken cancellationToken = default)
    {
        var slug = board is null
            ? await GetCurrentBoardAsync(cancellationToken).ConfigureAwait(false)
            : _paths.NormalizeBoardSlug(board);
        if (!_paths.BoardExists(slug))
        {
            throw new KeyNotFoundException($"Kanban board '{slug}' does not exist.");
        }

        await using var connection = await OpenAsync(slug, cancellationToken).ConfigureAwait(false);
    }

    public async Task<KanbanBoardRecord> CreateBoardAsync(
        KanbanBoardCreate create,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(create);
        var slug = _paths.NormalizeBoardSlug(create.Slug, defaultWhenBlank: false);
        var current = await ReadBoardMetadataAsync(slug, cancellationToken).ConfigureAwait(false);
        var record = current with
        {
            Name = NormalizeBoardName(create.Name, slug),
            Description = create.Description ?? current.Description,
            Icon = create.Icon ?? current.Icon,
            Color = create.Color ?? current.Color,
            DefaultWorkdir = NormalizeWorkdir(create.DefaultWorkdir ?? current.DefaultWorkdir),
            CreatedAt = current.CreatedAt ?? DateTimeOffset.UtcNow,
        };
        await WriteBoardMetadataAsync(record, cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(slug, cancellationToken).ConfigureAwait(false);
        return record;
    }

    public async Task<IReadOnlyList<KanbanBoardRecord>> ListBoardsAsync(
        bool includeArchived = true,
        CancellationToken cancellationToken = default)
    {
        var records = new List<KanbanBoardRecord>
        {
            await ReadBoardMetadataAsync(KanbanConstants.DefaultBoard, cancellationToken)
                .ConfigureAwait(false),
        };
        if (Directory.Exists(_paths.BoardsRoot))
        {
            foreach (var directory in Directory.EnumerateDirectories(_paths.BoardsRoot)
                .OrderBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var candidate = Path.GetFileName(directory);
                string slug;
                try
                {
                    slug = _paths.NormalizeBoardSlug(candidate, defaultWhenBlank: false);
                }
                catch (ArgumentException)
                {
                    continue;
                }

                if (slug == KanbanConstants.DefaultBoard
                    || (!_paths.BoardExists(slug)))
                {
                    continue;
                }

                var record = await ReadBoardMetadataAsync(slug, cancellationToken)
                    .ConfigureAwait(false);
                if (includeArchived || !record.Archived)
                {
                    records.Add(record);
                }
            }
        }

        return records;
    }

    public async Task<KanbanBoardRecord?> GetBoardAsync(
        string? board = null,
        CancellationToken cancellationToken = default)
    {
        var slug = board is null
            ? await GetCurrentBoardAsync(cancellationToken).ConfigureAwait(false)
            : _paths.NormalizeBoardSlug(board);
        return _paths.BoardExists(slug)
            ? await ReadBoardMetadataAsync(slug, cancellationToken).ConfigureAwait(false)
            : null;
    }

    public async Task<KanbanBoardRecord> UpdateBoardAsync(
        string board,
        KanbanBoardUpdate update,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        var slug = _paths.NormalizeBoardSlug(board, defaultWhenBlank: false);
        if (!_paths.BoardExists(slug))
        {
            throw new KeyNotFoundException($"Kanban board '{slug}' does not exist.");
        }

        var current = await ReadBoardMetadataAsync(slug, cancellationToken).ConfigureAwait(false);
        var record = current with
        {
            Name = NormalizeBoardName(update.Name, slug),
            Description = update.Description,
            Icon = update.Icon,
            Color = update.Color,
            DefaultWorkdir = NormalizeWorkdir(update.DefaultWorkdir),
            Archived = update.Archived,
            CreatedAt = current.CreatedAt ?? DateTimeOffset.UtcNow,
        };
        await WriteBoardMetadataAsync(record, cancellationToken).ConfigureAwait(false);
        if (record.Archived
            && string.Equals(
                await GetCurrentBoardAsync(cancellationToken).ConfigureAwait(false),
                slug,
                StringComparison.Ordinal))
        {
            await SetCurrentBoardAsync(KanbanConstants.DefaultBoard, cancellationToken)
                .ConfigureAwait(false);
        }

        return record;
    }

    public async Task<string> GetCurrentBoardAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (File.Exists(_paths.CurrentBoardPath))
            {
                var text = await File.ReadAllTextAsync(
                    _paths.CurrentBoardPath,
                    Encoding.UTF8,
                    cancellationToken).ConfigureAwait(false);
                var slug = _paths.NormalizeBoardSlug(text, defaultWhenBlank: false);
                if (_paths.BoardExists(slug))
                {
                    var metadata = await ReadBoardMetadataAsync(slug, cancellationToken)
                        .ConfigureAwait(false);
                    if (!metadata.Archived)
                    {
                        return slug;
                    }
                }
            }
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException or JsonException)
        {
        }

        return KanbanConstants.DefaultBoard;
    }

    public async Task SetCurrentBoardAsync(
        string board,
        CancellationToken cancellationToken = default)
    {
        var slug = _paths.NormalizeBoardSlug(board, defaultWhenBlank: false);
        if (!_paths.BoardExists(slug))
        {
            throw new KeyNotFoundException($"Kanban board '{slug}' does not exist.");
        }

        var metadata = await ReadBoardMetadataAsync(slug, cancellationToken).ConfigureAwait(false);
        if (metadata.Archived)
        {
            throw new InvalidOperationException("An archived board cannot become active.");
        }

        var gate = MetadataGates.GetOrAdd(_paths.CurrentBoardPath, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (slug == KanbanConstants.DefaultBoard)
            {
                File.Delete(_paths.CurrentBoardPath);
                return;
            }

            Directory.CreateDirectory(_paths.KanbanDirectory);
            await WriteAtomicTextAsync(
                _paths.CurrentBoardPath,
                slug + "\n",
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<string> ResolveBoardAsync(
        string? board,
        CancellationToken cancellationToken)
    {
        var slug = board is null
            ? await GetCurrentBoardAsync(cancellationToken).ConfigureAwait(false)
            : _paths.NormalizeBoardSlug(board);
        if (!_paths.BoardExists(slug))
        {
            throw new KeyNotFoundException($"Kanban board '{slug}' does not exist.");
        }

        return slug;
    }

    private async Task<T> ReadAsync<T>(
        string? board,
        Func<SqliteConnection, string, CancellationToken, Task<T>> reader,
        CancellationToken cancellationToken)
    {
        var slug = await ResolveBoardAsync(board, cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(slug, cancellationToken).ConfigureAwait(false);
        return await reader(connection, slug, cancellationToken).ConfigureAwait(false);
    }

    private async Task<T> WriteAsync<T>(
        string? board,
        Func<SqliteConnection, SqliteTransaction, string, CancellationToken, Task<T>> writer,
        CancellationToken cancellationToken)
    {
        var slug = await ResolveBoardAsync(board, cancellationToken).ConfigureAwait(false);
        SqliteException? lastBusy = null;
        for (var attempt = 0; attempt < BusyRetryCount; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var connection = await OpenAsync(slug, cancellationToken).ConfigureAwait(false);
            try
            {
                await using var transaction = connection.BeginTransaction(deferred: false);
                var result = await writer(connection, transaction, slug, cancellationToken)
                    .ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                return result;
            }
            catch (SqliteException exception) when (IsBusy(exception))
            {
                lastBusy = exception;
                if (attempt + 1 < BusyRetryCount)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(50 * (1 << attempt)), cancellationToken)
                        .ConfigureAwait(false);
                }
            }
        }

        throw new KanbanConcurrencyException(
            $"Kanban database remained busy after {BusyRetryCount} attempts ({lastBusy?.SqliteErrorCode}).");
    }

    private async Task<SqliteConnection> OpenAsync(
        string board,
        CancellationToken cancellationToken)
    {
        var path = _paths.DatabasePath(board);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = false,
            ForeignKeys = true,
        }.ToString());
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await ExecuteNonQueryAsync(
                connection,
                "PRAGMA busy_timeout=10000; PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL;",
                cancellationToken).ConfigureAwait(false);
            if (await NeedsMigrationAsync(connection, cancellationToken).ConfigureAwait(false))
            {
                var gate = DatabaseGates.GetOrAdd(path, static _ => new SemaphoreSlim(1, 1));
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (await NeedsMigrationAsync(connection, cancellationToken).ConfigureAwait(false))
                    {
                        await MigrateAsync(connection, cancellationToken).ConfigureAwait(false);
                    }
                }
                finally
                {
                    gate.Release();
                }
            }

            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<bool> NeedsMigrationAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var tasks = await ReadColumnsAsync(connection, "tasks", cancellationToken).ConfigureAwait(false);
        if (!tasks.Contains("block_recurrences"))
        {
            return true;
        }

        var events = await ReadColumnsAsync(connection, "task_events", cancellationToken)
            .ConfigureAwait(false);
        var runs = await ReadColumnsAsync(connection, "task_runs", cancellationToken)
            .ConfigureAwait(false);
        var attachments = await ReadColumnsAsync(connection, "task_attachments", cancellationToken)
            .ConfigureAwait(false);
        return !events.Contains("run_id")
            || !runs.Contains("error")
            || !attachments.Contains("stored_path");
    }

    private static async Task MigrateAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var transaction = connection.BeginTransaction(deferred: false);
        var quickCheck = await ExecuteScalarStringAsync(
            connection,
            transaction,
            "PRAGMA quick_check;",
            cancellationToken).ConfigureAwait(false);
        if (!string.Equals(quickCheck, "ok", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Kanban database failed SQLite quick_check; no repair was attempted.");
        }

        await ExecuteNonQueryAsync(connection, transaction, CreateTablesSql, cancellationToken)
            .ConfigureAwait(false);
        await EnsureColumnsAsync(connection, transaction, "tasks", TaskColumns, cancellationToken)
            .ConfigureAwait(false);
        await EnsureColumnsAsync(connection, transaction, "task_events", EventColumns, cancellationToken)
            .ConfigureAwait(false);
        await EnsureColumnsAsync(connection, transaction, "task_runs", RunColumns, cancellationToken)
            .ConfigureAwait(false);
        await EnsureColumnsAsync(connection, transaction, "task_attachments", AttachmentColumns, cancellationToken)
            .ConfigureAwait(false);

        var taskColumns = await ReadColumnsAsync(connection, transaction, "tasks", cancellationToken)
            .ConfigureAwait(false);
        if (taskColumns.Contains("spawn_failures"))
        {
            await ExecuteNonQueryAsync(
                connection,
                transaction,
                "UPDATE tasks SET consecutive_failures=MAX(0, COALESCE(spawn_failures, 0)) WHERE consecutive_failures=0;",
                cancellationToken).ConfigureAwait(false);
        }

        if (taskColumns.Contains("last_spawn_error"))
        {
            await ExecuteNonQueryAsync(
                connection,
                transaction,
                "UPDATE tasks SET last_failure_error=last_spawn_error WHERE last_failure_error IS NULL;",
                cancellationToken).ConfigureAwait(false);
        }

        await ExecuteNonQueryAsync(connection, transaction, RepairSql, cancellationToken)
            .ConfigureAwait(false);
        await ExecuteNonQueryAsync(connection, transaction, CreateIndexesSql, cancellationToken)
            .ConfigureAwait(false);
        await ExecuteNonQueryAsync(
            connection,
            transaction,
            $"PRAGMA user_version={KanbanConstants.SchemaVersion};",
            cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private async Task<KanbanBoardRecord> ReadBoardMetadataAsync(
        string board,
        CancellationToken cancellationToken)
    {
        var slug = _paths.NormalizeBoardSlug(board);
        BoardMetadataDocument? document = null;
        var path = _paths.BoardMetadataPath(slug);
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length <= 1024 * 1024)
            {
                var json = await File.ReadAllTextAsync(path, Encoding.UTF8, cancellationToken)
                    .ConfigureAwait(false);
                document = JsonSerializer.Deserialize<BoardMetadataDocument>(json, BoardJsonOptions);
            }
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or JsonException)
        {
            document = null;
        }

        return new KanbanBoardRecord(
            slug,
            NormalizeBoardName(document?.Name, slug),
            document?.Description ?? string.Empty,
            document?.Icon ?? string.Empty,
            document?.Color ?? string.Empty,
            NormalizePersistedWorkdir(document?.DefaultWorkdir),
            document?.CreatedAt is { } createdAt
                ? DateTimeOffset.FromUnixTimeSeconds(createdAt)
                : null,
            document?.Archived ?? false,
            _paths.DatabasePath(slug));
    }

    private async Task WriteBoardMetadataAsync(
        KanbanBoardRecord record,
        CancellationToken cancellationToken)
    {
        var path = _paths.BoardMetadataPath(record.Slug);
        var gate = MetadataGates.GetOrAdd(path, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var document = new BoardMetadataDocument
            {
                Slug = record.Slug,
                Name = record.Name,
                Description = record.Description,
                Icon = record.Icon,
                Color = record.Color,
                DefaultWorkdir = record.DefaultWorkdir,
                CreatedAt = (record.CreatedAt ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds(),
                Archived = record.Archived,
            };
            var json = JsonSerializer.Serialize(document, BoardJsonOptions) + "\n";
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await WriteAtomicTextAsync(path, json, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task WriteAtomicTextAsync(
        string path,
        string content,
        CancellationToken cancellationToken)
    {
        var temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(
                temporary,
                content,
                new UTF8Encoding(false),
                cancellationToken).ConfigureAwait(false);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static string NormalizeBoardName(string? name, string slug)
        => string.IsNullOrWhiteSpace(name)
            ? KanbanPaths.DefaultDisplayName(slug)
            : name.Trim()[..Math.Min(name.Trim().Length, 200)];

    private static string? NormalizeWorkdir(string? workdir)
    {
        if (string.IsNullOrWhiteSpace(workdir))
        {
            return null;
        }

        var trimmed = workdir.Trim();
        if (!Path.IsPathFullyQualified(trimmed))
        {
            throw new ArgumentException("Board default_workdir must be an absolute path.", nameof(workdir));
        }

        return Path.GetFullPath(trimmed);
    }

    private static string? NormalizePersistedWorkdir(string? workdir)
    {
        try
        {
            return NormalizeWorkdir(workdir);
        }
        catch (Exception exception) when (
            exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static bool IsBusy(SqliteException exception)
        => exception.SqliteErrorCode is 5 or 6;

    private static async Task<HashSet<string>> ReadColumnsAsync(
        SqliteConnection connection,
        string table,
        CancellationToken cancellationToken)
        => await ReadColumnsAsync(connection, transaction: null, table, cancellationToken)
            .ConfigureAwait(false);

    private static async Task<HashSet<string>> ReadColumnsAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string table,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"PRAGMA table_info(\"{table}\");";
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            columns.Add(reader.GetString(reader.GetOrdinal("name")));
        }

        return columns;
    }

    private static async Task EnsureColumnsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string table,
        IReadOnlyDictionary<string, string> definitions,
        CancellationToken cancellationToken)
    {
        var columns = await ReadColumnsAsync(connection, transaction, table, cancellationToken)
            .ConfigureAwait(false);
        foreach (var definition in definitions)
        {
            if (columns.Contains(definition.Key))
            {
                continue;
            }

            await ExecuteNonQueryAsync(
                connection,
                transaction,
                $"ALTER TABLE \"{table}\" ADD COLUMN \"{definition.Key}\" {definition.Value};",
                cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task ExecuteNonQueryAsync(
        SqliteConnection connection,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ExecuteNonQueryAsync(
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

    private static async Task<string?> ExecuteScalarStringAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return (string?)await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
    }

    private sealed class BoardMetadataDocument
    {
        public string? Slug { get; set; }

        public string? Name { get; set; }

        public string? Description { get; set; }

        public string? Icon { get; set; }

        public string? Color { get; set; }

        public string? DefaultWorkdir { get; set; }

        public long? CreatedAt { get; set; }

        public bool Archived { get; set; }
    }

    private static readonly IReadOnlyDictionary<string, string> TaskColumns =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["body"] = "TEXT",
            ["assignee"] = "TEXT",
            ["priority"] = "INTEGER NOT NULL DEFAULT 0",
            ["created_by"] = "TEXT",
            ["created_at"] = "INTEGER NOT NULL DEFAULT 0",
            ["started_at"] = "INTEGER",
            ["completed_at"] = "INTEGER",
            ["workspace_kind"] = "TEXT NOT NULL DEFAULT 'scratch'",
            ["workspace_path"] = "TEXT",
            ["branch_name"] = "TEXT",
            ["project_id"] = "TEXT",
            ["claim_lock"] = "TEXT",
            ["claim_expires"] = "INTEGER",
            ["tenant"] = "TEXT",
            ["result"] = "TEXT",
            ["idempotency_key"] = "TEXT",
            ["consecutive_failures"] = "INTEGER NOT NULL DEFAULT 0",
            ["worker_pid"] = "INTEGER",
            ["last_failure_error"] = "TEXT",
            ["max_runtime_seconds"] = "INTEGER",
            ["last_heartbeat_at"] = "INTEGER",
            ["current_run_id"] = "INTEGER",
            ["workflow_template_id"] = "TEXT",
            ["current_step_key"] = "TEXT",
            ["skills"] = "TEXT",
            ["model_override"] = "TEXT",
            ["max_retries"] = "INTEGER",
            ["goal_mode"] = "INTEGER NOT NULL DEFAULT 0",
            ["goal_max_turns"] = "INTEGER",
            ["session_id"] = "TEXT",
            ["block_kind"] = "TEXT",
            ["block_recurrences"] = "INTEGER NOT NULL DEFAULT 0",
        };

    private static readonly IReadOnlyDictionary<string, string> EventColumns =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["run_id"] = "INTEGER",
            ["payload"] = "TEXT",
        };

    private static readonly IReadOnlyDictionary<string, string> RunColumns =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["profile"] = "TEXT",
            ["step_key"] = "TEXT",
            ["claim_lock"] = "TEXT",
            ["claim_expires"] = "INTEGER",
            ["worker_pid"] = "INTEGER",
            ["max_runtime_seconds"] = "INTEGER",
            ["last_heartbeat_at"] = "INTEGER",
            ["ended_at"] = "INTEGER",
            ["outcome"] = "TEXT",
            ["summary"] = "TEXT",
            ["metadata"] = "TEXT",
            ["error"] = "TEXT",
        };

    private static readonly IReadOnlyDictionary<string, string> AttachmentColumns =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["task_id"] = "TEXT NOT NULL DEFAULT ''",
            ["filename"] = "TEXT NOT NULL DEFAULT ''",
            ["stored_path"] = "TEXT NOT NULL DEFAULT ''",
            ["content_type"] = "TEXT",
            ["size"] = "INTEGER NOT NULL DEFAULT 0",
            ["uploaded_by"] = "TEXT",
            ["created_at"] = "INTEGER NOT NULL DEFAULT 0",
        };

    private const string CreateTablesSql =
        """
        CREATE TABLE IF NOT EXISTS tasks (
            id TEXT PRIMARY KEY,
            title TEXT NOT NULL,
            body TEXT,
            assignee TEXT,
            status TEXT NOT NULL,
            priority INTEGER NOT NULL DEFAULT 0,
            created_by TEXT,
            created_at INTEGER NOT NULL,
            started_at INTEGER,
            completed_at INTEGER,
            workspace_kind TEXT NOT NULL DEFAULT 'scratch',
            workspace_path TEXT,
            branch_name TEXT,
            project_id TEXT,
            claim_lock TEXT,
            claim_expires INTEGER,
            tenant TEXT,
            result TEXT,
            idempotency_key TEXT,
            consecutive_failures INTEGER NOT NULL DEFAULT 0,
            worker_pid INTEGER,
            last_failure_error TEXT,
            max_runtime_seconds INTEGER,
            last_heartbeat_at INTEGER,
            current_run_id INTEGER,
            workflow_template_id TEXT,
            current_step_key TEXT,
            skills TEXT,
            model_override TEXT,
            max_retries INTEGER,
            goal_mode INTEGER NOT NULL DEFAULT 0,
            goal_max_turns INTEGER,
            session_id TEXT,
            block_kind TEXT,
            block_recurrences INTEGER NOT NULL DEFAULT 0
        );
        CREATE TABLE IF NOT EXISTS task_links (
            parent_id TEXT NOT NULL,
            child_id TEXT NOT NULL,
            PRIMARY KEY (parent_id, child_id)
        );
        CREATE TABLE IF NOT EXISTS task_comments (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            task_id TEXT NOT NULL,
            author TEXT NOT NULL,
            body TEXT NOT NULL,
            created_at INTEGER NOT NULL
        );
        CREATE TABLE IF NOT EXISTS task_events (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            task_id TEXT NOT NULL,
            run_id INTEGER,
            kind TEXT NOT NULL,
            payload TEXT,
            created_at INTEGER NOT NULL
        );
        CREATE TABLE IF NOT EXISTS task_runs (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            task_id TEXT NOT NULL,
            profile TEXT,
            step_key TEXT,
            status TEXT NOT NULL,
            claim_lock TEXT,
            claim_expires INTEGER,
            worker_pid INTEGER,
            max_runtime_seconds INTEGER,
            last_heartbeat_at INTEGER,
            started_at INTEGER NOT NULL,
            ended_at INTEGER,
            outcome TEXT,
            summary TEXT,
            metadata TEXT,
            error TEXT
        );
        CREATE TABLE IF NOT EXISTS task_attachments (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            task_id TEXT NOT NULL,
            filename TEXT NOT NULL,
            stored_path TEXT NOT NULL,
            content_type TEXT,
            size INTEGER NOT NULL DEFAULT 0,
            uploaded_by TEXT,
            created_at INTEGER NOT NULL
        );
        CREATE TABLE IF NOT EXISTS kanban_notify_subs (
            task_id TEXT NOT NULL,
            platform TEXT NOT NULL,
            chat_id TEXT NOT NULL,
            thread_id TEXT NOT NULL DEFAULT '',
            user_id TEXT,
            notifier_profile TEXT,
            created_at INTEGER NOT NULL,
            last_event_id INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (task_id, platform, chat_id, thread_id)
        );
        """;

    private const string CreateIndexesSql =
        """
        CREATE INDEX IF NOT EXISTS idx_tasks_assignee_status ON tasks(assignee, status);
        CREATE INDEX IF NOT EXISTS idx_tasks_status ON tasks(status);
        CREATE INDEX IF NOT EXISTS idx_tasks_tenant ON tasks(tenant);
        CREATE INDEX IF NOT EXISTS idx_tasks_idempotency ON tasks(idempotency_key);
        CREATE INDEX IF NOT EXISTS idx_tasks_session_id ON tasks(session_id);
        CREATE INDEX IF NOT EXISTS idx_links_child ON task_links(child_id);
        CREATE INDEX IF NOT EXISTS idx_links_parent ON task_links(parent_id);
        CREATE INDEX IF NOT EXISTS idx_comments_task ON task_comments(task_id, created_at);
        CREATE INDEX IF NOT EXISTS idx_events_task ON task_events(task_id, created_at);
        CREATE INDEX IF NOT EXISTS idx_events_run ON task_events(run_id, id);
        CREATE INDEX IF NOT EXISTS idx_runs_task ON task_runs(task_id, started_at);
        CREATE INDEX IF NOT EXISTS idx_runs_status ON task_runs(status);
        CREATE INDEX IF NOT EXISTS idx_attachments_task ON task_attachments(task_id, created_at);
        CREATE INDEX IF NOT EXISTS idx_notify_task ON kanban_notify_subs(task_id);
        """;

    private const string RepairSql =
        """
        UPDATE tasks SET title='Untitled task' WHERE title IS NULL OR trim(title)='';
        UPDATE tasks SET status='triage'
         WHERE status IS NULL OR status NOT IN
            ('triage','todo','scheduled','ready','running','blocked','review','done','archived');
        UPDATE tasks SET workspace_kind='scratch'
         WHERE workspace_kind IS NULL OR workspace_kind NOT IN ('scratch','worktree','dir');
        UPDATE tasks SET priority=0 WHERE priority IS NULL;
        UPDATE tasks SET created_at=CAST(strftime('%s','now') AS INTEGER)
         WHERE created_at IS NULL OR created_at <= 0;
        UPDATE tasks SET consecutive_failures=MAX(0, COALESCE(consecutive_failures, 0));
        UPDATE tasks SET goal_mode=CASE WHEN goal_mode=1 THEN 1 ELSE 0 END;
        UPDATE tasks SET block_recurrences=MAX(0, COALESCE(block_recurrences, 0));
        UPDATE tasks SET block_kind=NULL
         WHERE block_kind IS NOT NULL
           AND block_kind NOT IN ('dependency','needs_input','capability','transient');
        """;
}
