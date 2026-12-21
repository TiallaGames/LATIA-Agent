using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace LLATIA.Agent.Recovery;

public sealed class OperationLedger : IOperationLedger
{
    public const int SchemaVersion = 1;
    private const int MaximumRows = 10_000;
    private readonly string _databasePath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly AsyncLocal<StartupRecoveryToken?> _startupRecoveryScope = new();
    private volatile bool _startupRecoveryCompleted;
    private volatile bool _initialized;
    private volatile bool _healthy;
    private OperationLedgerHealth _health = new(false, "not-initialized", 0, DateTimeOffset.MinValue);

    public OperationLedger(string? databasePath = null, bool requireStartupRecovery = false)
    {
        _databasePath = string.IsNullOrWhiteSpace(databasePath)
            ? ResolveDefaultPath()
            : Path.GetFullPath(databasePath);
        _startupRecoveryCompleted = !requireStartupRecovery;
    }

    public event Action? Changed;

    public bool IsHealthy => _initialized && _healthy;

    public OperationLedgerHealth Health => _health;

    internal IDisposable EnterStartupRecoveryScope()
    {
        var token = new StartupRecoveryToken();
        var previous = _startupRecoveryScope.Value;
        _startupRecoveryScope.Value = token;
        return new StartupRecoveryScope(this, token, previous);
    }

    internal void CompleteStartupRecovery()
    {
        _startupRecoveryCompleted = true;
        NotifyChanged();
    }

    public async Task<OperationLedgerHealth> InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                return _health;
            }

            try
            {
                var directory = Path.GetDirectoryName(_databasePath)
                    ?? throw new InvalidOperationException("ledger-parent-missing");
                Directory.CreateDirectory(directory);
                await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
                await ExecuteAsync(connection, null, "PRAGMA journal_mode=WAL;", cancellationToken).ConfigureAwait(false);
                await ExecuteAsync(connection, null, "PRAGMA synchronous=FULL;", cancellationToken).ConfigureAwait(false);
                await ExecuteAsync(connection, null, "PRAGMA foreign_keys=ON;", cancellationToken).ConfigureAwait(false);
                await ExecuteAsync(connection, null, "PRAGMA busy_timeout=5000;", cancellationToken).ConfigureAwait(false);

                using (var transaction = connection.BeginTransaction(deferred: false))
                {
                    await ExecuteAsync(connection, transaction, SchemaSql, cancellationToken).ConfigureAwait(false);
                    await using var version = connection.CreateCommand();
                    version.Transaction = transaction;
                    version.CommandText = "SELECT COALESCE(MAX(version), 0) FROM operation_ledger_meta;";
                    var current = Convert.ToInt32(
                        await version.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                        CultureInfo.InvariantCulture);
                    if (current > SchemaVersion)
                    {
                        throw new InvalidDataException("newer-schema");
                    }

                    await using (var integrity = connection.CreateCommand())
                    {
                        integrity.Transaction = transaction;
                        integrity.CommandText = "PRAGMA integrity_check;";
                        var result = Convert.ToString(
                            await integrity.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                            CultureInfo.InvariantCulture);
                        if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
                        {
                            throw new InvalidDataException("integrity-check-failed");
                        }
                    }

                    await using var setVersion = connection.CreateCommand();
                    setVersion.Transaction = transaction;
                    setVersion.CommandText = "DELETE FROM operation_ledger_meta; INSERT INTO operation_ledger_meta(version) VALUES ($version);";
                    Add(setVersion, "$version", SchemaVersion);
                    await setVersion.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    transaction.Commit();
                }

                _healthy = true;
                _health = new OperationLedgerHealth(true, "healthy", SchemaVersion, DateTimeOffset.UtcNow);
                _initialized = true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                _healthy = false;
                _health = new OperationLedgerHealth(
                    false,
                    NormalizeCode("initialize-" + exception.GetType().Name, 64),
                    0,
                    DateTimeOffset.UtcNow);
                _initialized = true;
            }

            return _health;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<OperationRecord> PrepareAsync(
        OperationPrepareRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var kind = NormalizeCode(request.Kind, 64);
        if (kind.Length == 0)
        {
            throw new ArgumentException("An operation kind is required.", nameof(request));
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(request.IdempotencyKey);
        var keyHash = HashIdentifier(request.IdempotencyKey);

        var result = await WriteAsync(async (connection, transaction, ct) =>
        {
            var existing = await FindByHashCoreAsync(connection, transaction, keyHash, ct).ConfigureAwait(false);
            if (existing is not null)
            {
                if (!string.Equals(existing.Kind, kind, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("The idempotency key is bound to another operation kind.");
                }
                return existing;
            }

            await using (var countCommand = connection.CreateCommand())
            {
                countCommand.Transaction = transaction;
                countCommand.CommandText = "SELECT COUNT(*) FROM operations;";
                var count = Convert.ToInt32(
                    await countCommand.ExecuteScalarAsync(ct).ConfigureAwait(false),
                    CultureInfo.InvariantCulture);
                if (count >= MaximumRows)
                {
                    await using var prune = connection.CreateCommand();
                    prune.Transaction = transaction;
                    prune.CommandText = """
                        DELETE FROM operations
                         WHERE id IN (
                            SELECT id FROM operations
                             WHERE state IN ('completed','failed')
                             ORDER BY updated_at
                             LIMIT $excess
                         );
                        """;
                    Add(prune, "$excess", count - MaximumRows + 1);
                    _ = await prune.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

                    await using var recount = connection.CreateCommand();
                    recount.Transaction = transaction;
                    recount.CommandText = "SELECT COUNT(*) FROM operations;";
                    var remaining = Convert.ToInt32(
                        await recount.ExecuteScalarAsync(ct).ConfigureAwait(false),
                        CultureInfo.InvariantCulture);
                    if (remaining >= MaximumRows)
                    {
                        throw new InvalidOperationException(
                            "The operation ledger is full of unresolved records; reconcile them before another side effect.");
                    }
                }
            }

            var id = "op_" + Guid.NewGuid().ToString("N");
            var now = DateTimeOffset.UtcNow;
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO operations(
                    id, kind, idempotency_key_hash, state, attempt, retry_policy,
                    safety_requirements, session_id_hash, turn_id_hash, legacy_receipt_hash,
                    definitely_not_started, prepared_at, updated_at)
                VALUES(
                    $id, $kind, $key_hash, 'prepared', 1, $retry_policy,
                    $safety, $session_hash, $turn_hash, $legacy_hash,
                    1, $now, $now);
                """;
            Add(command, "$id", id);
            Add(command, "$kind", kind);
            Add(command, "$key_hash", keyHash);
            Add(command, "$retry_policy", PolicyName(request.RetryPolicy));
            Add(command, "$safety", (int)request.SafetyRequirements);
            Add(command, "$session_hash", HashOptional(request.SessionId));
            Add(command, "$turn_hash", HashOptional(request.TurnId));
            Add(command, "$legacy_hash", HashOptional(request.LegacyReceiptId));
            Add(command, "$now", Format(now));
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await InsertEventAsync(connection, transaction, id, OperationState.Prepared, "prepared", now, ct)
                .ConfigureAwait(false);
            await UpdateRuntimeAsync(connection, transaction, id, HashOptional(request.TurnId), 1, OperationState.Prepared, now, ct)
                .ConfigureAwait(false);
            return (await FindCoreAsync(connection, transaction, id, ct).ConfigureAwait(false))!;
        }, RecoveryFaultInjector.LedgerBeforePrepareCommit, RecoveryFaultInjector.LedgerAfterPrepareCommit, cancellationToken)
            .ConfigureAwait(false);
        NotifyChanged();
        return result;
    }

    public async Task<OperationRecord> MarkStartedAsync(
        string operationId,
        CancellationToken cancellationToken = default)
    {
        var result = await TransitionAsync(
            operationId,
            [OperationState.Prepared],
            OperationState.Started,
            "started",
            setStarted: true,
            definitelyNotStarted: false,
            RecoveryFaultInjector.LedgerBeforeStartCommit,
            RecoveryFaultInjector.LedgerAfterStartCommit,
            cancellationToken).ConfigureAwait(false);
        return result;
    }

    public async Task<OperationRecord> MarkSideEffectCommittedAsync(
        string operationId,
        string receiptCode,
        string? receiptIdentifier = null,
        CancellationToken cancellationToken = default)
    {
        receiptCode = NormalizeCode(receiptCode, 64);
        var result = await WriteAsync(async (connection, transaction, ct) =>
        {
            var current = await RequireCoreAsync(connection, transaction, operationId, ct).ConfigureAwait(false);
            if (current.State == OperationState.SideEffectCommitted || current.State == OperationState.Completed)
            {
                return current;
            }
            RequireState(current, OperationState.Started, OperationState.Unknown, OperationState.Failed);
            var now = DateTimeOffset.UtcNow;
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE operations
                   SET state='side_effect_committed', receipt_code=$receipt_code,
                       receipt_hash=$receipt_hash, error_code=NULL,
                       side_effect_committed_at=$now, updated_at=$now
                 WHERE id=$id;
                """;
            Add(command, "$receipt_code", receiptCode);
            Add(command, "$receipt_hash", HashOptional(receiptIdentifier));
            Add(command, "$now", Format(now));
            Add(command, "$id", current.Id);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await InsertEventAsync(connection, transaction, current.Id, OperationState.SideEffectCommitted, receiptCode, now, ct)
                .ConfigureAwait(false);
            await UpdateRuntimeAsync(connection, transaction, current.Id, current.TurnIdHash, current.Attempt, OperationState.SideEffectCommitted, now, ct)
                .ConfigureAwait(false);
            return (await FindCoreAsync(connection, transaction, current.Id, ct).ConfigureAwait(false))!;
        }, RecoveryFaultInjector.LedgerBeforeReceiptCommit, RecoveryFaultInjector.LedgerAfterReceiptCommit, cancellationToken)
            .ConfigureAwait(false);
        NotifyChanged();
        return result;
    }

    public async Task<OperationRecord> CompleteAsync(
        string operationId,
        string receiptCode = "completed",
        CancellationToken cancellationToken = default)
    {
        receiptCode = NormalizeCode(receiptCode, 64);
        var result = await WriteAsync(async (connection, transaction, ct) =>
        {
            var current = await RequireCoreAsync(connection, transaction, operationId, ct).ConfigureAwait(false);
            if (current.State == OperationState.Completed)
            {
                return current;
            }
            RequireState(current, OperationState.SideEffectCommitted);
            var now = DateTimeOffset.UtcNow;
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE operations
                   SET state='completed', receipt_code=COALESCE(receipt_code, $receipt_code),
                       completed_at=$now, updated_at=$now
                 WHERE id=$id;
                """;
            Add(command, "$receipt_code", receiptCode);
            Add(command, "$now", Format(now));
            Add(command, "$id", current.Id);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await InsertEventAsync(connection, transaction, current.Id, OperationState.Completed, receiptCode, now, ct)
                .ConfigureAwait(false);
            await UpdateRuntimeAsync(connection, transaction, current.Id, current.TurnIdHash, current.Attempt, OperationState.Completed, now, ct)
                .ConfigureAwait(false);
            return (await FindCoreAsync(connection, transaction, current.Id, ct).ConfigureAwait(false))!;
        }, RecoveryFaultInjector.LedgerBeforeFinalizeCommit, RecoveryFaultInjector.LedgerAfterFinalizeCommit, cancellationToken)
            .ConfigureAwait(false);
        NotifyChanged();
        return result;
    }

    public Task<OperationRecord> FailAsync(
        string operationId,
        string errorCode,
        bool definitelyNotStarted,
        CancellationToken cancellationToken = default)
        => SetFailureAsync(operationId, errorCode, definitelyNotStarted, cancellationToken);

    public Task<OperationRecord> MarkUnknownAsync(
        string operationId,
        string errorCode,
        CancellationToken cancellationToken = default)
        => SetFailureAsync(operationId, errorCode, definitelyNotStarted: false, cancellationToken);

    public async Task<OperationRecord> MarkResolvedAsync(
        string operationId,
        string resolutionCode,
        CancellationToken cancellationToken = default)
    {
        resolutionCode = NormalizeCode(resolutionCode, 64);
        var result = await WriteAsync(async (connection, transaction, ct) =>
        {
            var current = await RequireCoreAsync(connection, transaction, operationId, ct).ConfigureAwait(false);
            RequireState(current, OperationState.Unknown);
            var now = DateTimeOffset.UtcNow;
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE operations
                   SET state='completed', receipt_code=$code, completed_at=$now,
                       resolved_at=$now, updated_at=$now
                 WHERE id=$id;
                """;
            Add(command, "$code", resolutionCode);
            Add(command, "$now", Format(now));
            Add(command, "$id", current.Id);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await InsertEventAsync(connection, transaction, current.Id, OperationState.Completed, resolutionCode, now, ct)
                .ConfigureAwait(false);
            await UpdateRuntimeAsync(
                    connection,
                    transaction,
                    current.Id,
                    current.TurnIdHash,
                    current.Attempt,
                    OperationState.Completed,
                    now,
                    ct)
                .ConfigureAwait(false);
            return (await FindCoreAsync(connection, transaction, current.Id, ct).ConfigureAwait(false))!;
        }, null, null, cancellationToken).ConfigureAwait(false);
        NotifyChanged();
        return result;
    }

    public async Task<OperationRecord> PrepareRetryAsync(
        string operationId,
        CancellationToken cancellationToken = default)
    {
        var result = await WriteAsync(async (connection, transaction, ct) =>
        {
            var current = await RequireCoreAsync(connection, transaction, operationId, ct).ConfigureAwait(false);
            if (current.State == OperationState.Prepared)
            {
                return current;
            }
            if (current.State is not (OperationState.Unknown or OperationState.Failed)
                || current.RetryPolicy != OperationRetryPolicy.ReconcileThenRetry
                || current.State == OperationState.Failed && !current.DefinitelyNotStarted)
            {
                throw new InvalidOperationException("This operation is not eligible for a reconciled retry.");
            }
            var now = DateTimeOffset.UtcNow;
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE operations
                   SET state='prepared', attempt=attempt + 1, definitely_not_started=1,
                       started_at=NULL, side_effect_committed_at=NULL, completed_at=NULL,
                       receipt_code=NULL, receipt_hash=NULL, error_code=NULL,
                       resolved_at=NULL, prepared_at=$now, updated_at=$now
                 WHERE id=$id;
                """;
            Add(command, "$now", Format(now));
            Add(command, "$id", current.Id);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await InsertEventAsync(connection, transaction, current.Id, OperationState.Prepared, "manual-retry-prepared", now, ct)
                .ConfigureAwait(false);
            var prepared = (await FindCoreAsync(connection, transaction, current.Id, ct).ConfigureAwait(false))!;
            await UpdateRuntimeAsync(connection, transaction, prepared.Id, prepared.TurnIdHash, prepared.Attempt, OperationState.Prepared, now, ct)
                .ConfigureAwait(false);
            return prepared;
        }, RecoveryFaultInjector.LedgerBeforePrepareCommit, RecoveryFaultInjector.LedgerAfterPrepareCommit, cancellationToken)
            .ConfigureAwait(false);
        NotifyChanged();
        return result;
    }

    public async Task<OperationRecord?> FindByIdempotencyKeyAsync(
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        return await ReadAsync(
            (connection, ct) => FindByHashCoreAsync(connection, null, HashIdentifier(idempotencyKey), ct),
            cancellationToken).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<OperationRecord>> ListUnresolvedAsync(
        int maximum = 200,
        CancellationToken cancellationToken = default)
        => ListCoreAsync(
            "WHERE state IN ('prepared','started','side_effect_committed','unknown')",
            maximum,
            cancellationToken);

    public Task<IReadOnlyList<OperationRecord>> ListRecentAsync(
        int maximum = 200,
        CancellationToken cancellationToken = default)
        => ListCoreAsync(string.Empty, maximum, cancellationToken);

    public Task<OperationCrashContext> GetLastRuntimeAsync(
        CancellationToken cancellationToken = default)
        => ReadAsync(async (connection, ct) =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT last_operation_id, last_turn_hash, last_attempt, last_state, updated_at
                  FROM operation_runtime
                 WHERE id=1;
                """;
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                return new OperationCrashContext(null, null, null, null, null);
            return new OperationCrashContext(
                GetNullable(reader, 0),
                GetNullable(reader, 1),
                reader.IsDBNull(2) ? null : reader.GetInt32(2),
                reader.IsDBNull(3) ? null : ParseState(reader.GetString(3)),
                ParseNullableTime(reader, 4));
        }, cancellationToken);

    private async Task<OperationRecord> SetFailureAsync(
        string operationId,
        string errorCode,
        bool definitelyNotStarted,
        CancellationToken cancellationToken)
    {
        errorCode = NormalizeCode(errorCode, 64);
        var result = await WriteAsync(async (connection, transaction, ct) =>
        {
            var current = await RequireCoreAsync(connection, transaction, operationId, ct).ConfigureAwait(false);
            if (current.State is OperationState.Completed or OperationState.SideEffectCommitted)
            {
                return current;
            }
            var next = definitelyNotStarted && current.State == OperationState.Prepared
                ? OperationState.Failed
                : OperationState.Unknown;
            var provenNotStarted = next == OperationState.Failed;
            var now = DateTimeOffset.UtcNow;
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE operations
                   SET state=$state, error_code=$error, definitely_not_started=$not_started,
                       updated_at=$now
                 WHERE id=$id;
                """;
            Add(command, "$state", StateName(next));
            Add(command, "$error", errorCode);
            Add(command, "$not_started", provenNotStarted ? 1 : 0);
            Add(command, "$now", Format(now));
            Add(command, "$id", current.Id);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await InsertEventAsync(connection, transaction, current.Id, next, errorCode, now, ct).ConfigureAwait(false);
            await UpdateRuntimeAsync(connection, transaction, current.Id, current.TurnIdHash, current.Attempt, next, now, ct)
                .ConfigureAwait(false);
            return (await FindCoreAsync(connection, transaction, current.Id, ct).ConfigureAwait(false))!;
        }, null, null, cancellationToken).ConfigureAwait(false);
        NotifyChanged();
        return result;
    }

    private async Task<OperationRecord> TransitionAsync(
        string operationId,
        OperationState[] allowed,
        OperationState next,
        string eventCode,
        bool setStarted,
        bool definitelyNotStarted,
        string? beforeHook,
        string? afterHook,
        CancellationToken cancellationToken)
    {
        var result = await WriteAsync(async (connection, transaction, ct) =>
        {
            var current = await RequireCoreAsync(connection, transaction, operationId, ct).ConfigureAwait(false);
            if (current.State == next || current.State > next && current.State != OperationState.Unknown)
            {
                return current;
            }
            if (!allowed.Contains(current.State))
            {
                throw new InvalidOperationException($"Operation transition {current.State} -> {next} is not allowed.");
            }
            var now = DateTimeOffset.UtcNow;
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = setStarted
                ? "UPDATE operations SET state=$state, started_at=$now, updated_at=$now, definitely_not_started=$not_started WHERE id=$id;"
                : "UPDATE operations SET state=$state, updated_at=$now, definitely_not_started=$not_started WHERE id=$id;";
            Add(command, "$state", StateName(next));
            Add(command, "$now", Format(now));
            Add(command, "$not_started", definitelyNotStarted ? 1 : 0);
            Add(command, "$id", current.Id);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await InsertEventAsync(connection, transaction, current.Id, next, eventCode, now, ct).ConfigureAwait(false);
            await UpdateRuntimeAsync(connection, transaction, current.Id, current.TurnIdHash, current.Attempt, next, now, ct)
                .ConfigureAwait(false);
            return (await FindCoreAsync(connection, transaction, current.Id, ct).ConfigureAwait(false))!;
        }, beforeHook, afterHook, cancellationToken).ConfigureAwait(false);
        NotifyChanged();
        return result;
    }

    private async Task<IReadOnlyList<OperationRecord>> ListCoreAsync(
        string where,
        int maximum,
        CancellationToken cancellationToken)
    {
        maximum = Math.Clamp(maximum, 1, MaximumRows);
        return await ReadAsync(async (connection, ct) =>
        {
            var rows = new List<OperationRecord>();
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT {Columns} FROM operations {where} ORDER BY updated_at DESC LIMIT $maximum;";
            Add(command, "$maximum", maximum);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                rows.Add(ReadRecord(reader));
            }
            return (IReadOnlyList<OperationRecord>)rows;
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<T> ReadAsync<T>(
        Func<SqliteConnection, CancellationToken, Task<T>> action,
        CancellationToken cancellationToken)
    {
        await EnsureHealthyAsync(cancellationToken).ConfigureAwait(false);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            return await action(connection, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationLedgerUnavailableException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ArgumentException)
        {
            throw;
        }
        catch (KeyNotFoundException)
        {
            throw;
        }
        catch (Exception exception)
        {
            MarkUnhealthy(exception);
            throw new OperationLedgerUnavailableException(_health.Code, exception);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<T> WriteAsync<T>(
        Func<SqliteConnection, SqliteTransaction, CancellationToken, Task<T>> action,
        string? beforeCommitHook,
        string? afterCommitHook,
        CancellationToken cancellationToken)
    {
        await EnsureHealthyAsync(cancellationToken).ConfigureAwait(false);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            using var transaction = connection.BeginTransaction(deferred: false);
            try
            {
                var result = await action(connection, transaction, cancellationToken).ConfigureAwait(false);
                if (beforeCommitHook is not null) RecoveryFaultInjector.Hit(beforeCommitHook);
                transaction.Commit();
                if (afterCommitHook is not null) RecoveryFaultInjector.Hit(afterCommitHook);
                return result;
            }
            catch
            {
                try { transaction.Rollback(); } catch (SqliteException) { }
                throw;
            }
        }
        catch (OperationLedgerUnavailableException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ArgumentException)
        {
            throw;
        }
        catch (KeyNotFoundException)
        {
            throw;
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception exception)
        {
            MarkUnhealthy(exception);
            throw new OperationLedgerUnavailableException(_health.Code, exception);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task EnsureHealthyAsync(CancellationToken cancellationToken)
    {
        if (!_initialized)
        {
            _ = await InitializeAsync(cancellationToken).ConfigureAwait(false);
        }
        if (!IsHealthy)
        {
            throw new OperationLedgerUnavailableException(_health.Code);
        }
        if (!_startupRecoveryCompleted && _startupRecoveryScope.Value?.IsActive != true)
        {
            throw new OperationLedgerUnavailableException("startup-reconciliation-pending");
        }
    }

    private void MarkUnhealthy(Exception exception)
    {
        _healthy = false;
        _health = new OperationLedgerHealth(
            false,
            NormalizeCode("runtime-" + exception.GetType().Name, 64),
            SchemaVersion,
            DateTimeOffset.UtcNow);
        NotifyChanged();
    }

    private void NotifyChanged()
    {
        try
        {
            Changed?.Invoke();
        }
        catch
        {
        }
    }

    private sealed class StartupRecoveryToken
    {
        public volatile bool IsActive = true;
    }

    private sealed class StartupRecoveryScope(
        OperationLedger owner,
        StartupRecoveryToken token,
        StartupRecoveryToken? previous) : IDisposable
    {
        private OperationLedger? _owner = owner;

        public void Dispose()
        {
            var current = Interlocked.Exchange(ref _owner, null);
            if (current is not null)
            {
                token.IsActive = false;
                if (ReferenceEquals(current._startupRecoveryScope.Value, token))
                {
                    current._startupRecoveryScope.Value = previous;
                }
            }
        }
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
        }.ToString());
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await ExecuteAsync(connection, null, "PRAGMA busy_timeout=5000; PRAGMA foreign_keys=ON;", cancellationToken)
                .ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task ExecuteAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<OperationRecord?> FindCoreAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string id,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {Columns} FROM operations WHERE id=$id;";
        Add(command, "$id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadRecord(reader) : null;
    }

    private static async Task<OperationRecord?> FindByHashCoreAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string hash,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {Columns} FROM operations WHERE idempotency_key_hash=$hash;";
        Add(command, "$hash", hash);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadRecord(reader) : null;
    }

    private static async Task<OperationRecord> RequireCoreAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string id,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return await FindCoreAsync(connection, transaction, id.Trim(), cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException("The operation record does not exist.");
    }

    private static async Task InsertEventAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string operationId,
        OperationState state,
        string code,
        DateTimeOffset at,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO operation_events(operation_id, state, code, occurred_at) VALUES ($id, $state, $code, $at);";
        Add(command, "$id", operationId);
        Add(command, "$state", StateName(state));
        Add(command, "$code", NormalizeCode(code, 64));
        Add(command, "$at", Format(at));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task UpdateRuntimeAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string operationId,
        string? turnHash,
        int attempt,
        OperationState state,
        DateTimeOffset at,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO operation_runtime(id, last_operation_id, last_turn_hash, last_attempt, last_state, updated_at)
            VALUES (1, $operation_id, $turn_hash, $attempt, $state, $at)
            ON CONFLICT(id) DO UPDATE SET
                last_operation_id=excluded.last_operation_id,
                last_turn_hash=excluded.last_turn_hash,
                last_attempt=excluded.last_attempt,
                last_state=excluded.last_state,
                updated_at=excluded.updated_at;
            """;
        Add(command, "$operation_id", operationId);
        Add(command, "$turn_hash", turnHash);
        Add(command, "$attempt", attempt);
        Add(command, "$state", StateName(state));
        Add(command, "$at", Format(at));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static OperationRecord ReadRecord(SqliteDataReader reader) => new(
        reader.GetString(0),
        reader.GetString(1),
        reader.GetString(2),
        ParseState(reader.GetString(3)),
        reader.GetInt32(4),
        ParsePolicy(reader.GetString(5)),
        (OperationSafetyRequirement)reader.GetInt32(6),
        GetNullable(reader, 7),
        GetNullable(reader, 8),
        GetNullable(reader, 9),
        GetNullable(reader, 10),
        GetNullable(reader, 11),
        GetNullable(reader, 12),
        reader.GetInt64(13) != 0,
        ParseTime(reader.GetString(14)),
        ParseNullableTime(reader, 15),
        ParseNullableTime(reader, 16),
        ParseNullableTime(reader, 17),
        ParseTime(reader.GetString(18)),
        ParseNullableTime(reader, 19));

    private static void RequireState(OperationRecord record, params OperationState[] states)
    {
        if (!states.Contains(record.State))
        {
            throw new InvalidOperationException($"Operation state {record.State} is not valid for this transition.");
        }
    }

    private static string ResolveDefaultPath()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(root))
        {
            root = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        }
        if (string.IsNullOrWhiteSpace(root))
        {
            root = AppContext.BaseDirectory;
        }
        return Path.Combine(root, "LLATIA", "Recovery", "operations.db");
    }

    public static string HashIdentifier(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value.Trim())))
            .ToLowerInvariant();
    }

    private static string? HashOptional(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : HashIdentifier(value);

    internal static string NormalizeCode(string? value, int maximum)
    {
        if (string.IsNullOrWhiteSpace(value)) return "unspecified";
        var builder = new StringBuilder(Math.Min(value.Length, maximum));
        foreach (var character in value.Trim().ToLowerInvariant())
        {
            if (builder.Length >= maximum) break;
            builder.Append(char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.' ? character : '-');
        }
        return builder.ToString().Trim('-');
    }

    private static string StateName(OperationState state) => state switch
    {
        OperationState.Prepared => "prepared",
        OperationState.Started => "started",
        OperationState.SideEffectCommitted => "side_effect_committed",
        OperationState.Completed => "completed",
        OperationState.Failed => "failed",
        OperationState.Unknown => "unknown",
        _ => throw new ArgumentOutOfRangeException(nameof(state)),
    };

    private static OperationState ParseState(string state) => state switch
    {
        "prepared" => OperationState.Prepared,
        "started" => OperationState.Started,
        "side_effect_committed" => OperationState.SideEffectCommitted,
        "completed" => OperationState.Completed,
        "failed" => OperationState.Failed,
        "unknown" => OperationState.Unknown,
        _ => throw new InvalidDataException("invalid-operation-state"),
    };

    private static string PolicyName(OperationRetryPolicy policy) => policy switch
    {
        OperationRetryPolicy.Never => "never",
        OperationRetryPolicy.PreparedOnly => "prepared_only",
        OperationRetryPolicy.ReconcileThenRetry => "reconcile_then_retry",
        _ => throw new ArgumentOutOfRangeException(nameof(policy)),
    };

    private static OperationRetryPolicy ParsePolicy(string policy) => policy switch
    {
        "never" => OperationRetryPolicy.Never,
        "prepared_only" => OperationRetryPolicy.PreparedOnly,
        "reconcile_then_retry" => OperationRetryPolicy.ReconcileThenRetry,
        _ => throw new InvalidDataException("invalid-retry-policy"),
    };

    private static string Format(DateTimeOffset value) => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseTime(string value) => DateTimeOffset.ParseExact(
        value,
        "O",
        CultureInfo.InvariantCulture,
        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    private static DateTimeOffset? ParseNullableTime(SqliteDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : ParseTime(reader.GetString(ordinal));

    private static string? GetNullable(SqliteDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static void Add(SqliteCommand command, string name, object? value)
        => command.Parameters.AddWithValue(name, value ?? DBNull.Value);

    private const string Columns = """
        id, kind, idempotency_key_hash, state, attempt, retry_policy, safety_requirements,
        session_id_hash, turn_id_hash, legacy_receipt_hash, receipt_code, receipt_hash,
        error_code, definitely_not_started, prepared_at, started_at,
        side_effect_committed_at, completed_at, updated_at, resolved_at
        """;

    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS operation_ledger_meta(version INTEGER NOT NULL);

        CREATE TABLE IF NOT EXISTS operations(
            id TEXT PRIMARY KEY,
            kind TEXT NOT NULL,
            idempotency_key_hash TEXT NOT NULL UNIQUE,
            state TEXT NOT NULL CHECK(state IN (
                'prepared','started','side_effect_committed','completed','failed','unknown')),
            attempt INTEGER NOT NULL CHECK(attempt > 0),
            retry_policy TEXT NOT NULL CHECK(retry_policy IN (
                'never','prepared_only','reconcile_then_retry')),
            safety_requirements INTEGER NOT NULL DEFAULT 0,
            session_id_hash TEXT,
            turn_id_hash TEXT,
            legacy_receipt_hash TEXT,
            receipt_code TEXT,
            receipt_hash TEXT,
            error_code TEXT,
            definitely_not_started INTEGER NOT NULL DEFAULT 1 CHECK(definitely_not_started IN (0,1)),
            prepared_at TEXT NOT NULL,
            started_at TEXT,
            side_effect_committed_at TEXT,
            completed_at TEXT,
            updated_at TEXT NOT NULL,
            resolved_at TEXT
        );

        CREATE TABLE IF NOT EXISTS operation_events(
            sequence INTEGER PRIMARY KEY AUTOINCREMENT,
            operation_id TEXT NOT NULL REFERENCES operations(id) ON DELETE CASCADE,
            state TEXT NOT NULL,
            code TEXT NOT NULL,
            occurred_at TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS operation_runtime(
            id INTEGER PRIMARY KEY CHECK(id=1),
            last_operation_id TEXT,
            last_turn_hash TEXT,
            last_attempt INTEGER,
            last_state TEXT,
            updated_at TEXT
        );

        CREATE INDEX IF NOT EXISTS idx_operations_state_updated ON operations(state, updated_at DESC);
        CREATE INDEX IF NOT EXISTS idx_operations_kind_updated ON operations(kind, updated_at DESC);
        CREATE INDEX IF NOT EXISTS idx_operation_events_operation ON operation_events(operation_id, sequence);
        """;
}
