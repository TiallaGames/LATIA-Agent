
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Config;
using LLATIA.Agent.Recovery;
using Microsoft.Data.Sqlite;

namespace LLATIA.Services.Messaging;

public sealed class ExternalMessageDeliveryLedger : IExternalMessageDeliveryLedger
{
    public const int MaximumRecoveryAttempts = 3;
    public const int MaximumRows = 500;
    private const int MaximumGlobalRecoveryRows = 10_000;
    public const string RecoveredReplyMarker = "♻️ 重启恢复（可能重复）：\n";
    public static readonly TimeSpan StaleAfter = TimeSpan.FromHours(24);
    public static readonly TimeSpan TerminalRetention = TimeSpan.FromDays(7);

    private static readonly string ProcessOwnerInstanceId = Guid.NewGuid().ToString("N");
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly IExternalDeliveryProcessProbe _processProbe;
    private readonly string _ownerInstanceId;
    private readonly int _processId;
    private readonly long? _processStartedAtTicks;
    private readonly IOperationLedger? _operationLedger;

    public ExternalMessageDeliveryLedger(AgentHome home, IOperationLedger? operationLedger = null)
        : this(Path.Combine(
            (home ?? throw new ArgumentNullException(nameof(home))).Directory,
            "state.db"),
            new SystemExternalDeliveryProcessProbe(),
            ProcessOwnerInstanceId,
            Environment.ProcessId,
            CurrentProcessStartedAtTicks(),
            operationLedger)
    {
    }

    public ExternalMessageDeliveryLedger(string databasePath)
        : this(
            databasePath,
            new SystemExternalDeliveryProcessProbe(),
            ProcessOwnerInstanceId,
            Environment.ProcessId,
            CurrentProcessStartedAtTicks(),
            operationLedger: null)
    {
    }

    internal ExternalMessageDeliveryLedger(
        string databasePath,
        IExternalDeliveryProcessProbe processProbe,
        string ownerInstanceId,
        int processId,
        long? processStartedAtTicks,
        IOperationLedger? operationLedger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        ArgumentNullException.ThrowIfNull(processProbe);
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerInstanceId);
        DatabasePath = Path.GetFullPath(databasePath);
        _processProbe = processProbe;
        _ownerInstanceId = ownerInstanceId.Trim();
        _processId = processId;
        _processStartedAtTicks = processStartedAtTicks;
        _operationLedger = operationLedger;
    }

    public string DatabasePath { get; }

    public async Task ReconcileGlobalAsync(CancellationToken cancellationToken = default)
    {
        if (_operationLedger is null)
        {
            return;
        }
        var rows = new List<(string Id, ExternalDeliveryState State, string? Receipt)>();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT obligation_id, state, platform_receipt_id
                  FROM external_delivery_obligations
                 WHERE state IN ('pending','attempting','failed','delivered')
                 ORDER BY updated_at DESC
                 LIMIT $maximum;
                """;
            Add(command, "$maximum", MaximumGlobalRecoveryRows);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add((
                    reader.GetString(0),
                    ParseState(reader.GetString(1)),
                    reader.IsDBNull(2) ? null : reader.GetString(2)));
            }
        }
        finally
        {
            _gate.Release();
        }

        foreach (var row in rows)
        {
            var operation = await _operationLedger.FindByIdempotencyKeyAsync(
                GlobalKey(row.Id),
                cancellationToken).ConfigureAwait(false);
            operation ??= await _operationLedger.PrepareAsync(new OperationPrepareRequest
            {
                Kind = "gateway-delivery",
                IdempotencyKey = GlobalKey(row.Id),
                LegacyReceiptId = row.Id,
                RetryPolicy = OperationRetryPolicy.PreparedOnly,
                SafetyRequirements = OperationSafetyRequirement.NetworkPolicy
                                     | OperationSafetyRequirement.Permission
                                     | OperationSafetyRequirement.IdempotentTarget,
            }, cancellationToken).ConfigureAwait(false);

            if (row.State == ExternalDeliveryState.Pending)
            {
                continue;
            }
            if (row.State == ExternalDeliveryState.Delivered)
            {
                if (operation.State == OperationState.Prepared)
                {
                    operation = await _operationLedger.MarkStartedAsync(operation.Id, cancellationToken)
                        .ConfigureAwait(false);
                }
                if (operation.State is OperationState.Started or OperationState.Unknown or OperationState.Failed)
                {
                    operation = await _operationLedger.MarkSideEffectCommittedAsync(
                        operation.Id,
                        "legacy-delivered",
                        row.Receipt ?? row.Id,
                        cancellationToken).ConfigureAwait(false);
                }
                if (operation.State == OperationState.SideEffectCommitted)
                {
                    _ = await _operationLedger.CompleteAsync(
                        operation.Id,
                        "gateway-reconciled",
                        cancellationToken).ConfigureAwait(false);
                }
                continue;
            }
            if (operation.State == OperationState.Prepared)
            {
                operation = await _operationLedger.MarkStartedAsync(operation.Id, cancellationToken)
                    .ConfigureAwait(false);
            }
            if (operation.State is OperationState.Started or OperationState.Failed)
            {
                _ = await _operationLedger.MarkUnknownAsync(
                    operation.Id,
                    "legacy-delivery-unresolved",
                    cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public static string ComputeObligationId(ExternalDeliveryCreate obligation)
    {
        ArgumentNullException.ThrowIfNull(obligation);
        Validate(obligation);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendHashField(hash, obligation.SessionKey.Trim());
        AppendHashField(hash, obligation.Platform.Trim().ToLowerInvariant());
        AppendHashField(hash, obligation.AccountId.Trim());
        AppendHashField(hash, obligation.DestinationId.Trim());
        AppendHashField(hash, obligation.ConversationType.Trim().ToLowerInvariant());
        AppendHashField(hash, obligation.PlatformMessageId.Trim());
        AppendHashField(hash, obligation.PartNumber.ToString(CultureInfo.InvariantCulture));
        AppendHashField(hash, obligation.PartCount.ToString(CultureInfo.InvariantCulture));
        AppendHashField(hash, obligation.Content);
        return Convert.ToHexString(hash.GetHashAndReset())
            [..24]
            .ToLowerInvariant();
    }

    public async Task<IReadOnlyList<ExternalDeliveryRegistration>> RegisterAsync(
        IReadOnlyList<ExternalDeliveryCreate> obligations,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(obligations);
        if (obligations.Count == 0)
        {
            return Array.Empty<ExternalDeliveryRegistration>();
        }

        foreach (var obligation in obligations)
        {
            Validate(obligation);
        }

        var now = DateTimeOffset.UtcNow;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken)
                .ConfigureAwait(false);
            var registrations = new List<ExternalDeliveryRegistration>(obligations.Count);
            foreach (var obligation in obligations)
            {
                var id = ComputeObligationId(obligation);
                await using var insert = connection.CreateCommand();
                insert.Transaction = (SqliteTransaction)transaction;
                insert.CommandText =
                    """
                    INSERT INTO external_delivery_obligations
                        (obligation_id, session_key, platform, account_id, destination_id,
                         conversation_type, platform_message_id, part_number, part_count,
                         content, state, recovery_attempts, created_at, updated_at,
                         owner_instance_id, owner_pid, owner_started_at_ticks)
                    VALUES
                        ($id, $session_key, $platform, $account_id, $destination_id,
                         $conversation_type, $platform_message_id, $part_number, $part_count,
                         $content, 'pending', 0, $now, $now,
                         $owner_instance_id, $owner_pid, $owner_started_at_ticks)
                    ON CONFLICT(obligation_id) DO NOTHING;
                    """;
                Add(insert, "$id", id);
                Add(insert, "$session_key", obligation.SessionKey.Trim());
                Add(insert, "$platform", obligation.Platform.Trim().ToLowerInvariant());
                Add(insert, "$account_id", obligation.AccountId.Trim());
                Add(insert, "$destination_id", obligation.DestinationId.Trim());
                Add(insert, "$conversation_type", obligation.ConversationType.Trim().ToLowerInvariant());
                Add(insert, "$platform_message_id", obligation.PlatformMessageId.Trim());
                Add(insert, "$part_number", obligation.PartNumber);
                Add(insert, "$part_count", obligation.PartCount);
                Add(insert, "$content", obligation.Content);
                Add(insert, "$now", Timestamp(now));
                Add(insert, "$owner_instance_id", _ownerInstanceId);
                Add(insert, "$owner_pid", _processId);
                Add(insert, "$owner_started_at_ticks", _processStartedAtTicks);
                var inserted = await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
                if (inserted)
                {
                    registrations.Add(new ExternalDeliveryRegistration(
                        id,
                        ExternalDeliveryDisposition.SendNow));
                    continue;
                }

                await using var existing = connection.CreateCommand();
                existing.Transaction = (SqliteTransaction)transaction;
                existing.CommandText =
                    """
                    SELECT state
                      FROM external_delivery_obligations
                     WHERE obligation_id=$id;
                    """;
                Add(existing, "$id", id);
                var state = ParseState((string?)await existing.ExecuteScalarAsync(cancellationToken)
                    .ConfigureAwait(false));
                registrations.Add(new ExternalDeliveryRegistration(
                    id,
                    state == ExternalDeliveryState.Delivered
                        ? ExternalDeliveryDisposition.AlreadyDelivered
                        : ExternalDeliveryDisposition.AwaitRecovery));
            }

            await PruneAsync(connection, (SqliteTransaction)transaction, now, cancellationToken)
                .ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            if (_operationLedger is not null)
            {
                for (var index = 0; index < obligations.Count; index++)
                {
                    var obligation = obligations[index];
                    var registration = registrations[index];
                    var operation = await _operationLedger.PrepareAsync(new OperationPrepareRequest
                    {
                        Kind = "gateway-delivery",
                        IdempotencyKey = GlobalKey(registration.ObligationId),
                        SessionId = obligation.SessionKey,
                        LegacyReceiptId = registration.ObligationId,
                        RetryPolicy = OperationRetryPolicy.PreparedOnly,
                        SafetyRequirements = OperationSafetyRequirement.NetworkPolicy
                                             | OperationSafetyRequirement.Permission
                                             | OperationSafetyRequirement.IdempotentTarget,
                    }, cancellationToken).ConfigureAwait(false);
                    if (registration.Disposition == ExternalDeliveryDisposition.SendNow
                        && operation.State != OperationState.Prepared)
                    {
                        registrations[index] = registration with
                        {
                            Disposition = operation.State is OperationState.Completed
                                or OperationState.SideEffectCommitted
                                ? ExternalDeliveryDisposition.AlreadyDelivered
                                : ExternalDeliveryDisposition.AwaitRecovery,
                        };
                        registration = registrations[index];
                    }
                    if (registration.Disposition == ExternalDeliveryDisposition.AlreadyDelivered
                        && operation.State == OperationState.Prepared)
                    {
                        operation = await _operationLedger.MarkStartedAsync(operation.Id, cancellationToken)
                            .ConfigureAwait(false);
                        operation = await _operationLedger.MarkSideEffectCommittedAsync(
                            operation.Id,
                            "legacy-delivered",
                            registration.ObligationId,
                            cancellationToken).ConfigureAwait(false);
                        _ = await _operationLedger.CompleteAsync(
                            operation.Id,
                            "gateway-finalized",
                            cancellationToken).ConfigureAwait(false);
                    }
                    else if (registration.Disposition == ExternalDeliveryDisposition.AwaitRecovery
                             && operation.State == OperationState.Prepared)
                    {
                        operation = await _operationLedger.MarkStartedAsync(operation.Id, cancellationToken)
                            .ConfigureAwait(false);
                        _ = await _operationLedger.MarkUnknownAsync(
                            operation.Id,
                            "legacy-delivery-unresolved",
                            cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            return registrations;
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task MarkAttemptingAsync(
        string obligationId,
        CancellationToken cancellationToken = default)
        => UpdateStateAsync(
            obligationId,
            ExternalDeliveryState.Attempting,
            platformReceiptId: null,
            errorCode: null,
            cancellationToken);

    public Task MarkDeliveredAsync(
        string obligationId,
        string? platformReceiptId = null,
        CancellationToken cancellationToken = default)
        => UpdateStateAsync(
            obligationId,
            ExternalDeliveryState.Delivered,
            platformReceiptId,
            errorCode: null,
            cancellationToken);

    public Task MarkFailedAsync(
        string obligationId,
        string? errorCode = null,
        CancellationToken cancellationToken = default)
        => UpdateStateAsync(
            obligationId,
            ExternalDeliveryState.Failed,
            platformReceiptId: null,
            NormalizeErrorCode(errorCode),
            cancellationToken);

    public async Task<IReadOnlyList<ExternalDeliveryRecovery>> ClaimRecoverableAsync(
        string platform,
        string accountId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(platform);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        var normalizedPlatform = platform.Trim().ToLowerInvariant();
        var normalizedAccount = accountId.Trim();
        var now = DateTimeOffset.UtcNow;
        var staleCutoff = now - StaleAfter;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            await using var transaction = connection.BeginTransaction(deferred: false);
            var candidates = new List<DeliveryCandidate>();
            await using (var select = connection.CreateCommand())
            {
                select.Transaction = (SqliteTransaction)transaction;
                select.CommandText =
                    """
                    SELECT obligation_id, session_key, platform, account_id, destination_id,
                           conversation_type, platform_message_id, content, part_number,
                           part_count, state, recovery_attempts, created_at,
                           owner_instance_id, owner_pid, owner_started_at_ticks
                      FROM external_delivery_obligations
                     WHERE platform=$platform
                       AND account_id=$account_id
                       AND state='pending'
                     ORDER BY created_at, part_number, obligation_id;
                    """;
                Add(select, "$platform", normalizedPlatform);
                Add(select, "$account_id", normalizedAccount);
                await using var reader = await select.ExecuteReaderAsync(cancellationToken)
                    .ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    candidates.Add(ReadCandidate(reader));
                }
            }

            var claimed = new List<ExternalDeliveryRecovery>();
            foreach (var candidate in candidates)
            {
                if (string.Equals(candidate.OwnerInstanceId, _ownerInstanceId, StringComparison.Ordinal)
                    || _processProbe.IsSameProcessAlive(
                        candidate.OwnerProcessId,
                        candidate.OwnerProcessStartedAtTicks))
                {
                    continue;
                }

                if (candidate.RecoveryAttempts >= MaximumRecoveryAttempts
                    || candidate.CreatedAt < staleCutoff)
                {
                    await AbandonAsync(
                            connection,
                            (SqliteTransaction)transaction,
                            candidate,
                            now,
                            cancellationToken)
                        .ConfigureAwait(false);
                    continue;
                }

                await using var claim = connection.CreateCommand();
                claim.Transaction = (SqliteTransaction)transaction;
                claim.CommandText =
                    """
                    UPDATE external_delivery_obligations
                       SET owner_instance_id=$new_owner_instance_id,
                           owner_pid=$new_owner_pid,
                           owner_started_at_ticks=$new_owner_started_at_ticks,
                           recovery_attempts=recovery_attempts + 1,
                           updated_at=$updated_at
                     WHERE obligation_id=$id
                       AND owner_instance_id=$old_owner_instance_id
                       AND state=$state;
                    """;
                Add(claim, "$new_owner_instance_id", _ownerInstanceId);
                Add(claim, "$new_owner_pid", _processId);
                Add(claim, "$new_owner_started_at_ticks", _processStartedAtTicks);
                Add(claim, "$updated_at", Timestamp(now));
                Add(claim, "$id", candidate.ObligationId);
                Add(claim, "$old_owner_instance_id", candidate.OwnerInstanceId);
                Add(claim, "$state", StateName(candidate.State));
                if (await claim.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
                {
                    continue;
                }

                claimed.Add(new ExternalDeliveryRecovery(
                    candidate.ObligationId,
                    candidate.SessionKey,
                    candidate.Platform,
                    candidate.AccountId,
                    candidate.DestinationId,
                    candidate.ConversationType,
                    candidate.PlatformMessageId,
                    candidate.Content,
                    candidate.PartNumber,
                    candidate.PartCount,
                    candidate.RecoveryAttempts + 1,
                    candidate.State != ExternalDeliveryState.Pending));
            }

            await PruneAsync(connection, (SqliteTransaction)transaction, now, cancellationToken)
                .ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return claimed;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task UpdateStateAsync(
        string obligationId,
        ExternalDeliveryState state,
        string? platformReceiptId,
        string? errorCode,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(obligationId);
        OperationRecord? globalOperation = null;
        if (_operationLedger is not null && state == ExternalDeliveryState.Attempting)
        {
            globalOperation = await _operationLedger.FindByIdempotencyKeyAsync(
                GlobalKey(obligationId),
                cancellationToken).ConfigureAwait(false);
            globalOperation ??= await _operationLedger.PrepareAsync(new OperationPrepareRequest
            {
                Kind = "gateway-delivery",
                IdempotencyKey = GlobalKey(obligationId),
                LegacyReceiptId = obligationId,
                RetryPolicy = OperationRetryPolicy.PreparedOnly,
                SafetyRequirements = OperationSafetyRequirement.NetworkPolicy
                                     | OperationSafetyRequirement.Permission
                                     | OperationSafetyRequirement.IdempotentTarget,
            }, cancellationToken).ConfigureAwait(false);
            if (globalOperation.State != OperationState.Prepared)
            {
                throw new InvalidOperationException(
                    "The delivery has an unresolved or completed global operation; automatic send is blocked.");
            }
            globalOperation = await _operationLedger.MarkStartedAsync(
                globalOperation.Id,
                cancellationToken).ConfigureAwait(false);
        }
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = state switch
            {
                ExternalDeliveryState.Attempting =>
                    """
                    UPDATE external_delivery_obligations
                       SET state='attempting', updated_at=$updated_at, last_error=NULL
                     WHERE obligation_id=$id
                       AND owner_instance_id=$owner_instance_id
                       AND state IN ('pending', 'attempting', 'failed');
                    """,
                ExternalDeliveryState.Delivered =>
                    """
                    UPDATE external_delivery_obligations
                       SET state='delivered', updated_at=$updated_at,
                           platform_receipt_id=$receipt_id, last_error=NULL
                     WHERE obligation_id=$id
                       AND owner_instance_id=$owner_instance_id
                       AND state='attempting';
                    """,
                ExternalDeliveryState.Failed =>
                    """
                    UPDATE external_delivery_obligations
                       SET state='failed', updated_at=$updated_at, last_error=$last_error
                     WHERE obligation_id=$id
                       AND owner_instance_id=$owner_instance_id
                       AND state='attempting';
                    """,
                _ => throw new ArgumentOutOfRangeException(nameof(state)),
            };
            Add(command, "$updated_at", Timestamp(DateTimeOffset.UtcNow));
            Add(command, "$id", obligationId.Trim());
            Add(command, "$owner_instance_id", _ownerInstanceId);
            Add(command, "$receipt_id", platformReceiptId);
            Add(command, "$last_error", errorCode);
            var updated = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            if (updated != 1)
            {
                throw new InvalidOperationException(
                    $"Delivery obligation '{obligationId.Trim()}' rejected the {StateName(state)} transition.");
            }

            if (_operationLedger is not null)
            {
                var operation = globalOperation ?? await _operationLedger.FindByIdempotencyKeyAsync(
                    GlobalKey(obligationId),
                    cancellationToken).ConfigureAwait(false);
                operation ??= await _operationLedger.PrepareAsync(new OperationPrepareRequest
                {
                    Kind = "gateway-delivery",
                    IdempotencyKey = GlobalKey(obligationId),
                    LegacyReceiptId = obligationId,
                    RetryPolicy = OperationRetryPolicy.PreparedOnly,
                    SafetyRequirements = OperationSafetyRequirement.NetworkPolicy
                                         | OperationSafetyRequirement.Permission
                                         | OperationSafetyRequirement.IdempotentTarget,
                }, cancellationToken).ConfigureAwait(false);
                switch (state)
                {
                    case ExternalDeliveryState.Attempting:
                        break;
                    case ExternalDeliveryState.Delivered:
                        if (operation.State == OperationState.Prepared)
                        {
                            operation = await _operationLedger.MarkStartedAsync(operation.Id, cancellationToken)
                                .ConfigureAwait(false);
                        }
                        operation = await _operationLedger.MarkSideEffectCommittedAsync(
                            operation.Id,
                            "platform-delivered",
                            platformReceiptId ?? obligationId,
                            cancellationToken).ConfigureAwait(false);
                        _ = await _operationLedger.CompleteAsync(
                            operation.Id,
                            "gateway-finalized",
                            cancellationToken).ConfigureAwait(false);
                        break;
                    case ExternalDeliveryState.Failed:
                        _ = await _operationLedger.MarkUnknownAsync(
                            operation.Id,
                            "gateway-" + NormalizeErrorCode(errorCode),
                            cancellationToken).ConfigureAwait(false);
                        break;
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string GlobalKey(string obligationId) => "gateway:" + obligationId.Trim();

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(DatabasePath)
            ?? throw new InvalidOperationException("Delivery ledger path has no parent directory.");
        Directory.CreateDirectory(directory);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true,
        }.ToString());
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var initialize = connection.CreateCommand();
            initialize.CommandText =
                """
                PRAGMA busy_timeout=10000;
                PRAGMA journal_mode=WAL;
                PRAGMA synchronous=FULL;
                CREATE TABLE IF NOT EXISTS external_delivery_obligations (
                    obligation_id TEXT PRIMARY KEY,
                    session_key TEXT NOT NULL,
                    platform TEXT NOT NULL,
                    account_id TEXT NOT NULL,
                    destination_id TEXT NOT NULL,
                    conversation_type TEXT NOT NULL,
                    platform_message_id TEXT NOT NULL,
                    part_number INTEGER NOT NULL,
                    part_count INTEGER NOT NULL,
                    content TEXT NOT NULL,
                    state TEXT NOT NULL,
                    recovery_attempts INTEGER NOT NULL DEFAULT 0,
                    created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL,
                    owner_instance_id TEXT NOT NULL,
                    owner_pid INTEGER NOT NULL,
                    owner_started_at_ticks INTEGER,
                    platform_receipt_id TEXT,
                    last_error TEXT,
                    CHECK (state IN ('pending', 'attempting', 'delivered', 'failed', 'abandoned')),
                    CHECK (part_number >= 1 AND part_count >= part_number),
                    CHECK (recovery_attempts >= 0)
                );
                CREATE INDEX IF NOT EXISTS idx_external_delivery_recovery
                    ON external_delivery_obligations(platform, account_id, state, created_at);
                CREATE INDEX IF NOT EXISTS idx_external_delivery_retention
                    ON external_delivery_obligations(state, updated_at);
                """;
            _ = await initialize.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task PruneAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using (var expire = connection.CreateCommand())
        {
            expire.Transaction = transaction;
            expire.CommandText =
                """
                UPDATE external_delivery_obligations
                   SET state='abandoned', updated_at=$now,
                       last_error='stale_delivery_obligation'
                 WHERE state IN ('pending', 'attempting', 'failed')
                   AND created_at < $stale_cutoff;
                """;
            Add(expire, "$now", Timestamp(now));
            Add(expire, "$stale_cutoff", Timestamp(now - StaleAfter));
            _ = await expire.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var retained = connection.CreateCommand())
        {
            retained.Transaction = transaction;
            retained.CommandText =
                """
                DELETE FROM external_delivery_obligations
                 WHERE state IN ('delivered', 'abandoned')
                   AND updated_at < $retention_cutoff;
                """;
            Add(retained, "$retention_cutoff", Timestamp(now - TerminalRetention));
            _ = await retained.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        long retainedTerminalCount;
        await using (var countRows = connection.CreateCommand())
        {
            countRows.Transaction = transaction;
            countRows.CommandText =
                """
                SELECT COUNT(*)
                  FROM external_delivery_obligations
                 WHERE state IN ('delivered', 'abandoned');
                """;
            retainedTerminalCount = (long)(await countRows.ExecuteScalarAsync(cancellationToken)
                .ConfigureAwait(false) ?? 0L);
        }

        var excess = Math.Max(0L, retainedTerminalCount - MaximumRows);
        if (excess == 0)
        {
            return;
        }

        await using var trim = connection.CreateCommand();
        trim.Transaction = transaction;
        trim.CommandText =
            """
            DELETE FROM external_delivery_obligations
             WHERE obligation_id IN (
                 SELECT obligation_id
                   FROM external_delivery_obligations
                  WHERE state IN ('delivered', 'abandoned')
                  ORDER BY updated_at,
                           obligation_id
                  LIMIT $excess
             );
            """;
        Add(trim, "$excess", excess);
        _ = await trim.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task AbandonAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        DeliveryCandidate candidate,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            UPDATE external_delivery_obligations
               SET state='abandoned', updated_at=$updated_at,
                   last_error=$last_error
             WHERE obligation_id=$id
               AND owner_instance_id=$owner_instance_id
               AND state=$state;
            """;
        Add(command, "$updated_at", Timestamp(now));
        Add(command, "$last_error", candidate.RecoveryAttempts >= MaximumRecoveryAttempts
            ? "recovery_attempt_limit"
            : "stale_delivery_obligation");
        Add(command, "$id", candidate.ObligationId);
        Add(command, "$owner_instance_id", candidate.OwnerInstanceId);
        Add(command, "$state", StateName(candidate.State));
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static DeliveryCandidate ReadCandidate(SqliteDataReader reader)
        => new(
            reader.GetString(reader.GetOrdinal("obligation_id")),
            reader.GetString(reader.GetOrdinal("session_key")),
            reader.GetString(reader.GetOrdinal("platform")),
            reader.GetString(reader.GetOrdinal("account_id")),
            reader.GetString(reader.GetOrdinal("destination_id")),
            reader.GetString(reader.GetOrdinal("conversation_type")),
            reader.GetString(reader.GetOrdinal("platform_message_id")),
            reader.GetString(reader.GetOrdinal("content")),
            reader.GetInt32(reader.GetOrdinal("part_number")),
            reader.GetInt32(reader.GetOrdinal("part_count")),
            ParseState(reader.GetString(reader.GetOrdinal("state"))),
            reader.GetInt32(reader.GetOrdinal("recovery_attempts")),
            DateTimeOffset.Parse(
                reader.GetString(reader.GetOrdinal("created_at")),
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind),
            reader.GetString(reader.GetOrdinal("owner_instance_id")),
            reader.GetInt32(reader.GetOrdinal("owner_pid")),
            reader.IsDBNull(reader.GetOrdinal("owner_started_at_ticks"))
                ? null
                : reader.GetInt64(reader.GetOrdinal("owner_started_at_ticks")));

    private static void Validate(ExternalDeliveryCreate obligation)
    {
        ArgumentNullException.ThrowIfNull(obligation);
        ArgumentException.ThrowIfNullOrWhiteSpace(obligation.SessionKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(obligation.Platform);
        ArgumentException.ThrowIfNullOrWhiteSpace(obligation.AccountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(obligation.DestinationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(obligation.ConversationType);
        ArgumentException.ThrowIfNullOrWhiteSpace(obligation.PlatformMessageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(obligation.Content);
        if (obligation.Platform.Any(character => !char.IsAsciiLetterOrDigit(character)
                && character is not '-' and not '_'))
        {
            throw new ArgumentException("Platform contains unsupported characters.", nameof(obligation));
        }

        if (obligation.PartNumber < 1
            || obligation.PartCount < obligation.PartNumber
            || obligation.PartCount > 1_000)
        {
            throw new ArgumentOutOfRangeException(
                nameof(obligation),
                "Delivery part bounds are invalid.");
        }

        if (Encoding.UTF8.GetByteCount(obligation.Content) > 1024 * 1024)
        {
            throw new ArgumentException("Delivery content exceeds 1 MiB.", nameof(obligation));
        }
    }

    private static ExternalDeliveryState ParseState(string? state)
        => state switch
        {
            "pending" => ExternalDeliveryState.Pending,
            "attempting" => ExternalDeliveryState.Attempting,
            "delivered" => ExternalDeliveryState.Delivered,
            "failed" => ExternalDeliveryState.Failed,
            "abandoned" => ExternalDeliveryState.Abandoned,
            _ => throw new InvalidDataException("Delivery ledger contains an unknown state."),
        };

    private static string StateName(ExternalDeliveryState state)
        => state.ToString().ToLowerInvariant();

    private static string Timestamp(DateTimeOffset timestamp)
        => timestamp.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    private static string? NormalizeErrorCode(string? errorCode)
    {
        if (string.IsNullOrWhiteSpace(errorCode))
        {
            return null;
        }

        var singleLine = errorCode.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (singleLine.Length == 0
            || singleLine.Any(character => !char.IsAsciiLetterOrDigit(character)
                && character is not '.' and not '_' and not '-'))
        {
            return "delivery_failed";
        }

        return singleLine[..Math.Min(singleLine.Length, 100)];
    }

    private static void Add(SqliteCommand command, string name, object? value)
        => command.Parameters.AddWithValue(name, value ?? DBNull.Value);

    private static void AppendHashField(IncrementalHash hash, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        Span<byte> length = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
        hash.AppendData(length);
        hash.AppendData(bytes);
    }

    private static long? CurrentProcessStartedAtTicks()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            return process.StartTime.ToUniversalTime().Ticks;
        }
        catch (Exception exception) when (
            exception is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    private sealed record DeliveryCandidate(
        string ObligationId,
        string SessionKey,
        string Platform,
        string AccountId,
        string DestinationId,
        string ConversationType,
        string PlatformMessageId,
        string Content,
        int PartNumber,
        int PartCount,
        ExternalDeliveryState State,
        int RecoveryAttempts,
        DateTimeOffset CreatedAt,
        string OwnerInstanceId,
        int OwnerProcessId,
        long? OwnerProcessStartedAtTicks);
}

internal interface IExternalDeliveryProcessProbe
{
    bool IsSameProcessAlive(int processId, long? processStartedAtTicks);
}

internal sealed class SystemExternalDeliveryProcessProbe : IExternalDeliveryProcessProbe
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
                exception is InvalidOperationException or Win32Exception or NotSupportedException)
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
        catch (Exception exception) when (exception is Win32Exception or NotSupportedException)
        {
            return true;
        }
    }
}
