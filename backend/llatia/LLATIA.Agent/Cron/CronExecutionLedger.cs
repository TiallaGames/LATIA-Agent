
using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace LLATIA.Agent.Cron;

public enum CronExecutionStatus
{
    Claimed,
    Running,
    Completed,
    Failed,
    Unknown,
}

public sealed record CronExecutionRecord(
    string Id,
    string JobId,
    string Source,
    string OwnerInstanceId,
    int ProcessId,
    long? ProcessStartedAtTicks,
    CronExecutionStatus Status,
    DateTimeOffset ClaimedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    string? Error);

public sealed record CronExecutionCursor(DateTimeOffset ClaimedAt, string Id);

public interface ICronProcessProbe
{
    bool IsSameProcessAlive(int processId, long? processStartedAtTicks);
}

public sealed class SystemCronProcessProbe : ICronProcessProbe
{
    public bool IsSameProcessAlive(int processId, long? processStartedAtTicks)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            if (process.HasExited)
            {
                return false;
            }

            if (processStartedAtTicks is null)
            {
                return true;
            }

            try
            {
                return process.StartTime.ToUniversalTime().Ticks == processStartedAtTicks.Value;
            }
            catch (Exception exception) when (
                exception is InvalidOperationException
                    or System.ComponentModel.Win32Exception
                    or NotSupportedException)
            {
                return true;
            }
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (Exception exception) when (
            exception is System.ComponentModel.Win32Exception
                or NotSupportedException)
        {
            return true;
        }
    }
}

public sealed class CronExecutionLedger
{
    public const int DefaultMaximumTerminalExecutions = 1_000;
    private const string InterruptedError =
        "Scheduler restarted after this execution's owner exited before a durable terminal state; whether side effects ran is unknown.";
    private static readonly string ProcessOwnerInstanceId = Guid.NewGuid().ToString("N");

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ICronClock _clock;
    private readonly ICronProcessProbe _processProbe;
    private readonly int _maximumTerminalExecutions;
    private readonly string _ownerInstanceId;
    private readonly int _processId;
    private readonly long? _processStartedAtTicks;

    public CronExecutionLedger(
        string cronDirectory,
        ICronClock? clock = null,
        ICronProcessProbe? processProbe = null,
        int maximumTerminalExecutions = DefaultMaximumTerminalExecutions)
        : this(
            cronDirectory,
            clock,
            processProbe,
            maximumTerminalExecutions,
            ProcessOwnerInstanceId,
            Environment.ProcessId,
            CurrentProcessStartedAtTicks())
    {
    }

    internal CronExecutionLedger(
        string cronDirectory,
        ICronClock? clock,
        ICronProcessProbe? processProbe,
        int maximumTerminalExecutions,
        string ownerInstanceId,
        int processId,
        long? processStartedAtTicks)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cronDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerInstanceId);
        if (maximumTerminalExecutions < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maximumTerminalExecutions),
                "Terminal execution retention cannot be negative.");
        }

        DatabasePath = Path.Combine(Path.GetFullPath(cronDirectory), "executions.db");
        _clock = clock ?? new SystemCronClock();
        _processProbe = processProbe ?? new SystemCronProcessProbe();
        _maximumTerminalExecutions = maximumTerminalExecutions;
        _ownerInstanceId = ownerInstanceId.Trim();
        _processId = processId;
        _processStartedAtTicks = processStartedAtTicks;
    }

    public string DatabasePath { get; }

    public async Task<CronExecutionRecord> CreateClaimedAsync(
        string jobId,
        string source,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        var record = new CronExecutionRecord(
            Guid.NewGuid().ToString("N"),
            jobId.Trim(),
            source.Trim(),
            _ownerInstanceId,
            _processId,
            _processStartedAtTicks,
            CronExecutionStatus.Claimed,
            _clock.UtcNow,
            StartedAt: null,
            FinishedAt: null,
            Error: null);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText =
                """
                INSERT INTO executions
                    (id, job_id, source, owner_instance_id, pid, process_started_at_ticks,
                     status, claimed_at)
                VALUES
                    ($id, $job_id, $source, $owner_instance_id, $pid,
                     $process_started_at_ticks, 'claimed', $claimed_at);
                """;
            Add(command, "$id", record.Id);
            Add(command, "$job_id", record.JobId);
            Add(command, "$source", record.Source);
            Add(command, "$owner_instance_id", record.OwnerInstanceId);
            Add(command, "$pid", record.ProcessId);
            Add(command, "$process_started_at_ticks", record.ProcessStartedAtTicks);
            Add(command, "$claimed_at", Format(record.ClaimedAt));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return record;
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<CronExecutionRecord?> MarkRunningAsync(
        string executionId,
        CancellationToken cancellationToken = default) =>
        TransitionAsync(
            executionId,
            """
            UPDATE executions
               SET status='running', started_at=$timestamp
             WHERE id=$id AND status='claimed';
            """,
            _clock.UtcNow,
            cancellationToken);

    public async Task<CronExecutionRecord?> FinishAsync(
        string executionId,
        bool succeeded,
        string? error = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        var status = succeeded ? "completed" : "failed";
        var safeError = succeeded
            ? null
            : BoundError(error, "unknown failure");

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken)
                .ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.Transaction = (SqliteTransaction)transaction;
            command.CommandText =
                """
                UPDATE executions
                   SET status=$status, finished_at=$finished_at, error=$error
                 WHERE id=$id AND status IN ('claimed','running');
                """;
            Add(command, "$status", status);
            Add(command, "$finished_at", Format(_clock.UtcNow));
            Add(command, "$error", safeError);
            Add(command, "$id", executionId.Trim());
            if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return null;
            }

            await PruneTerminalAsync(connection, (SqliteTransaction)transaction, cancellationToken)
                .ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return await ReadByIdAsync(connection, executionId.Trim(), cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<int> RecoverInterruptedAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            var inflight = new List<(string Id, string Owner, int Pid, long? StartedAt)>();
            await using (var select = connection.CreateCommand())
            {
                select.CommandText =
                    """
                    SELECT id, owner_instance_id, pid, process_started_at_ticks
                      FROM executions
                     WHERE status IN ('claimed','running');
                    """;
                await using var reader = await select.ExecuteReaderAsync(cancellationToken)
                    .ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    inflight.Add((
                        reader.GetString(0),
                        reader.GetString(1),
                        reader.GetInt32(2),
                        reader.IsDBNull(3) ? null : reader.GetInt64(3)));
                }
            }

            var changed = 0;
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken)
                .ConfigureAwait(false);
            foreach (var item in inflight)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.Equals(item.Owner, _ownerInstanceId, StringComparison.Ordinal)
                    || _processProbe.IsSameProcessAlive(item.Pid, item.StartedAt))
                {
                    continue;
                }

                await using var update = connection.CreateCommand();
                update.Transaction = (SqliteTransaction)transaction;
                update.CommandText =
                    """
                    UPDATE executions
                       SET status='unknown', finished_at=$finished_at, error=$error
                     WHERE id=$id AND status IN ('claimed','running');
                    """;
                Add(update, "$finished_at", Format(_clock.UtcNow));
                Add(update, "$error", InterruptedError);
                Add(update, "$id", item.Id);
                changed += await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            if (changed > 0)
            {
                await PruneTerminalAsync(connection, (SqliteTransaction)transaction, cancellationToken)
                    .ConfigureAwait(false);
            }
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return changed;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<CronExecutionRecord>> ListAsync(
        string? jobId = null,
        int limit = 50,
        CronExecutionCursor? before = null,
        CancellationToken cancellationToken = default)
    {
        limit = Math.Clamp(limit, 1, 500);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            var clauses = new List<string>();
            if (!string.IsNullOrWhiteSpace(jobId))
            {
                clauses.Add("job_id=$job_id");
                Add(command, "$job_id", jobId.Trim());
            }
            if (before is not null)
            {
                clauses.Add("(claimed_at < $before_at OR (claimed_at = $before_at AND id < $before_id))");
                Add(command, "$before_at", Format(before.ClaimedAt));
                Add(command, "$before_id", before.Id);
            }

            command.CommandText = "SELECT * FROM executions"
                + (clauses.Count == 0 ? "" : " WHERE " + string.Join(" AND ", clauses))
                + " ORDER BY claimed_at DESC, id DESC LIMIT $limit;";
            Add(command, "$limit", limit);
            var records = new List<CronExecutionRecord>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken)
                .ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                records.Add(ReadRecord(reader));
            }
            return records;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyDictionary<string, CronExecutionRecord>> LatestByJobIdsAsync(
        IEnumerable<string> jobIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(jobIds);
        var ids = jobIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (ids.Length == 0)
        {
            return new Dictionary<string, CronExecutionRecord>(StringComparer.Ordinal);
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            var placeholders = new string[ids.Length];
            for (var index = 0; index < ids.Length; index++)
            {
                placeholders[index] = "$job" + index.ToString(CultureInfo.InvariantCulture);
                Add(command, placeholders[index], ids[index]);
            }
            command.CommandText =
                $"""
                SELECT e.* FROM executions e
                 WHERE e.job_id IN ({string.Join(',', placeholders)})
                   AND e.id = (
                       SELECT e2.id FROM executions e2
                        WHERE e2.job_id=e.job_id
                        ORDER BY e2.claimed_at DESC, e2.id DESC LIMIT 1
                   );
                """;
            var result = new Dictionary<string, CronExecutionRecord>(StringComparer.Ordinal);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken)
                .ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var record = ReadRecord(reader);
                result[record.JobId] = record;
            }
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<CronExecutionRecord?> TransitionAsync(
        string executionId,
        string sql,
        DateTimeOffset timestamp,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            Add(command, "$timestamp", Format(timestamp));
            Add(command, "$id", executionId.Trim());
            if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
            {
                return null;
            }
            return await ReadByIdAsync(connection, executionId.Trim(), cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = false,
        }.ToString());
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await ExecuteNonQueryAsync(connection, "PRAGMA busy_timeout=5000;", cancellationToken)
                .ConfigureAwait(false);
            await ExecuteNonQueryAsync(connection, "PRAGMA journal_mode=WAL;", cancellationToken)
                .ConfigureAwait(false);
            await ExecuteNonQueryAsync(connection, "PRAGMA synchronous=FULL;", cancellationToken)
                .ConfigureAwait(false);
            await ExecuteNonQueryAsync(
                connection,
                """
                CREATE TABLE IF NOT EXISTS executions (
                    id TEXT PRIMARY KEY,
                    job_id TEXT NOT NULL,
                    source TEXT NOT NULL,
                    owner_instance_id TEXT NOT NULL,
                    pid INTEGER NOT NULL,
                    process_started_at_ticks INTEGER,
                    status TEXT NOT NULL CHECK(status IN
                        ('claimed','running','completed','failed','unknown')),
                    claimed_at TEXT NOT NULL,
                    started_at TEXT,
                    finished_at TEXT,
                    error TEXT
                );
                CREATE INDEX IF NOT EXISTS idx_executions_job_claimed
                    ON executions(job_id, claimed_at DESC, id DESC);
                CREATE INDEX IF NOT EXISTS idx_executions_status_claimed
                    ON executions(status, claimed_at DESC, id DESC);
                """,
                cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task PruneTerminalAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            DELETE FROM executions WHERE id IN (
                SELECT id FROM executions
                 WHERE status IN ('completed','failed','unknown')
                 ORDER BY claimed_at DESC, id DESC LIMIT -1 OFFSET $limit
            );
            """;
        Add(command, "$limit", _maximumTerminalExecutions);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<CronExecutionRecord?> ReadByIdAsync(
        SqliteConnection connection,
        string id,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM executions WHERE id=$id;";
        Add(command, "$id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadRecord(reader)
            : null;
    }

    private static CronExecutionRecord ReadRecord(SqliteDataReader reader) => new(
        reader.GetString(reader.GetOrdinal("id")),
        reader.GetString(reader.GetOrdinal("job_id")),
        reader.GetString(reader.GetOrdinal("source")),
        reader.GetString(reader.GetOrdinal("owner_instance_id")),
        reader.GetInt32(reader.GetOrdinal("pid")),
        NullableInt64(reader, "process_started_at_ticks"),
        ParseStatus(reader.GetString(reader.GetOrdinal("status"))),
        ParseTimestamp(reader.GetString(reader.GetOrdinal("claimed_at"))),
        NullableTimestamp(reader, "started_at"),
        NullableTimestamp(reader, "finished_at"),
        NullableString(reader, "error"));

    private static CronExecutionStatus ParseStatus(string value) => value switch
    {
        "claimed" => CronExecutionStatus.Claimed,
        "running" => CronExecutionStatus.Running,
        "completed" => CronExecutionStatus.Completed,
        "failed" => CronExecutionStatus.Failed,
        "unknown" => CronExecutionStatus.Unknown,
        _ => throw new InvalidDataException("The cron execution ledger contains an invalid status."),
    };

    public static string StatusName(CronExecutionStatus status) => status.ToString().ToLowerInvariant();

    private static DateTimeOffset ParseTimestamp(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private static DateTimeOffset? NullableTimestamp(SqliteDataReader reader, string name)
    {
        var ordinal = reader.GetOrdinal(name);
        return reader.IsDBNull(ordinal) ? null : ParseTimestamp(reader.GetString(ordinal));
    }

    private static long? NullableInt64(SqliteDataReader reader, string name)
    {
        var ordinal = reader.GetOrdinal(name);
        return reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal);
    }

    private static string? NullableString(SqliteDataReader reader, string name)
    {
        var ordinal = reader.GetOrdinal(name);
        return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }

    private static string Format(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static string BoundError(string? error, string fallback)
    {
        var safe = LLATIA.Trust.SecretRedactor.Redact(error ?? string.Empty).Trim();
        if (safe.Length == 0)
        {
            safe = fallback;
        }
        return safe.Length <= 1_000 ? safe : safe[..1_000];
    }

    private static long? CurrentProcessStartedAtTicks()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            return process.StartTime.ToUniversalTime().Ticks;
        }
        catch
        {
            return null;
        }
    }

    private static async Task ExecuteNonQueryAsync(
        SqliteConnection connection,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void Add(SqliteCommand command, string name, object? value) =>
        command.Parameters.AddWithValue(name, value ?? DBNull.Value);
}
