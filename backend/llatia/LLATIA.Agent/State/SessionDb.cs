
using System.Globalization;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LLATIA.Agent.Events;
using LLATIA.Agent.Multimodal;
using Microsoft.Data.Sqlite;
using LLATIA.Core.Evals;
using LLATIA.Observability;

namespace LLATIA.Agent.State;

public sealed record SessionCreate
{
    public required string Id { get; init; }

    public required string Source { get; init; }

    public string? UserId { get; init; }

    public string? SessionKey { get; init; }

    public string? ChatId { get; init; }

    public string? ChatType { get; init; }

    public string? ThreadId { get; init; }

    public string? DisplayName { get; init; }

    public string? OriginJson { get; init; }

    public string? Model { get; init; }

    public string? ModelConfig { get; init; }

    public string? SystemPrompt { get; init; }

    public string? ParentSessionId { get; init; }

    public string? Cwd { get; init; }

    public string? GitRepoRoot { get; init; }

    public string? GitBranch { get; init; }

    public string? ProfileName { get; init; }

    public string? ProjectId { get; init; }

    public double? StartedAt { get; init; }

    public long CompressionFallbackStreak { get; init; }

    public long CompressionIneffectiveCount { get; init; }
}

public sealed record SessionForkCreate
{
    public required string SourceId { get; init; }

    public required string Id { get; init; }

    public required string Source { get; init; }

    public string? ModelConfig { get; init; }

    public string? Title { get; init; }

    public double? StartedAt { get; init; }
}

public sealed record DatabaseIntegrityResult(
    string Status,
    int ResultRows,
    DateTimeOffset CheckedUtc,
    string? ErrorType = null);

public enum SessionForkStatus
{
    Created,
    SourceNotFound,
    TargetExists,
}

public sealed record SessionRecord
{
    public required string Id { get; init; }
    public required string Source { get; init; }
    public string? UserId { get; init; }
    public string? SessionKey { get; init; }
    public string? ChatId { get; init; }
    public string? ChatType { get; init; }
    public string? ThreadId { get; init; }
    public string? DisplayName { get; init; }
    public string? OriginJson { get; init; }
    public long? ExpiryFinalized { get; init; }
    public string? Model { get; init; }
    public string? ModelConfig { get; init; }
    public string? SystemPrompt { get; init; }
    public string? ParentSessionId { get; init; }
    public double StartedAt { get; init; }
    public double? EndedAt { get; init; }
    public string? EndReason { get; init; }
    public long? MessageCount { get; init; }
    public long? ToolCallCount { get; init; }
    public long? InputTokens { get; init; }
    public long? OutputTokens { get; init; }
    public long? CacheReadTokens { get; init; }
    public long? CacheWriteTokens { get; init; }
    public long? ReasoningTokens { get; init; }
    public string? Cwd { get; init; }
    public string? GitBranch { get; init; }
    public string? GitRepoRoot { get; init; }
    public string? BillingProvider { get; init; }
    public string? BillingBaseUrl { get; init; }
    public string? BillingMode { get; init; }
    public double? EstimatedCostUsd { get; init; }
    public double? ActualCostUsd { get; init; }
    public string? CostStatus { get; init; }
    public string? CostSource { get; init; }
    public string? PricingVersion { get; init; }
    public string? Title { get; init; }
    public double? LastActivityAt { get; init; }
    public string? LastActivityDescription { get; init; }
    public SessionActivityProvenance LastActivityProvenance { get; init; }
    public long? ApiCallCount { get; init; }
    public string? HandoffState { get; init; }
    public string? HandoffPlatform { get; init; }
    public string? HandoffError { get; init; }
    public double? CompressionFailureCooldownUntil { get; init; }
    public string? CompressionFailureError { get; init; }
    public long CompressionFallbackStreak { get; init; }
    public long CompressionIneffectiveCount { get; init; }
    public string? ProfileName { get; init; }
    public long RewindCount { get; init; }
    public long Archived { get; init; }
    public long Pinned { get; init; }
    public long SidebarRead { get; init; } = 1;
    public long SidebarArchived { get; init; }
    public long? PinnedOrder { get; init; }
    public long? ManualOrder { get; init; }
    public string? ProjectId { get; init; }
}

public sealed record SessionPromptMetadata(
    string? WorkingDirectory,
    double ConversationStartedAt);

public sealed record SessionSidebarStateUpdate(
    string SessionId,
    bool? IsPinned = null,
    bool? IsRead = null,
    bool? IsArchived = null,
    long? PinnedOrder = null,
    bool ClearPinnedOrder = false);

public enum SessionSidebarOrderKind
{
    Pinned,
    Manual,
}

public sealed record SessionProjectRow(
    string Id,
    string Source,
    string Title,
    string Model,
    string Provider,
    double StartedAt,
    long InputTokens,
    long OutputTokens,
    long CacheReadTokens,
    long CacheWriteTokens,
    string? Cwd,
    string? GitBranch,
    string? GitRepoRoot,
    string? ProjectId = null,
    double? LastActivityAt = null);

public sealed record MessageDraft
{
    public required string SessionId { get; init; }
    public required string Role { get; init; }
    public string? Content { get; init; }
    public string? ToolCallId { get; init; }
    public string? ToolCalls { get; init; }
    public string? ToolName { get; init; }
    public string? EffectDisposition { get; init; }
    public double? Timestamp { get; init; }
    public long? TokenCount { get; init; }
    public string? FinishReason { get; init; }
    public string? Reasoning { get; init; }
    public string? ReasoningContent { get; init; }
    public string? ReasoningDetails { get; init; }
    public string? CodexReasoningItems { get; init; }
    public string? CodexMessageItems { get; init; }
    public string? PlatformMessageId { get; init; }
    public bool Observed { get; init; }
    public bool Active { get; init; } = true;
    public bool Compacted { get; init; }
    public string? ApiContent { get; init; }

    public bool IsInternal => InternalMessageMetadata.IsInternal(EffectDisposition);

    public string? InternalSource => InternalMessageMetadata.GetSource(EffectDisposition);
}

public sealed record MessageRecord
{
    public long Id { get; init; }
    public required string SessionId { get; init; }
    public required string Role { get; init; }
    public string? Content { get; init; }
    public string? ToolCallId { get; init; }
    public string? ToolCalls { get; init; }
    public string? ToolName { get; init; }
    public string? EffectDisposition { get; init; }
    public double Timestamp { get; init; }
    public long? TokenCount { get; init; }
    public string? FinishReason { get; init; }
    public string? Reasoning { get; init; }
    public string? ReasoningContent { get; init; }
    public string? ReasoningDetails { get; init; }
    public string? CodexReasoningItems { get; init; }
    public string? CodexMessageItems { get; init; }
    public string? PlatformMessageId { get; init; }
    public long? Observed { get; init; }
    public long Active { get; init; } = 1;
    public long Compacted { get; init; }
    public string? ApiContent { get; init; }

    public bool IsInternal => InternalMessageMetadata.IsInternal(EffectDisposition);

    public string? InternalSource => InternalMessageMetadata.GetSource(EffectDisposition);
}

public readonly record struct CommittedAssistantMessageAppendResult(
    long MessageRowId,
    bool Inserted);

public sealed record RecoveredToolEffect(
    string TurnId,
    string ToolCallId,
    string ToolName,
    long AssistantMessageRowId,
    long ToolMessageRowId,
    bool OutcomeUnknown,
    JsonObject EventPayload);

public sealed record SessionListMetadata(
    string SessionId,
    double LastActive,
    string? FirstUserContent);

public sealed record SessionModelUsageRecord
{
    public required string SessionId { get; init; }
    public required string Model { get; init; }
    public required string BillingProvider { get; init; }
    public required string BillingBaseUrl { get; init; }
    public required string BillingMode { get; init; }
    public required string Task { get; init; }
    public long ApiCallCount { get; init; }
    public long InputTokens { get; init; }
    public long OutputTokens { get; init; }
    public long CacheReadTokens { get; init; }
    public long CacheWriteTokens { get; init; }
    public long ReasoningTokens { get; init; }
    public double EstimatedCostUsd { get; init; }
    public double ActualCostUsd { get; init; }
    public string? CostStatus { get; init; }
    public string? CostSource { get; init; }
    public double? FirstSeen { get; init; }
    public double? LastSeen { get; init; }
}

public sealed record MessageSearchHit(
    long Id,
    string SessionId,
    string Role,
    string? Snippet,
    string? Content,
    double Timestamp,
    string? ToolName,
    string Source,
    string? Model,
    double SessionStartedAt,
    long Active,
    long Compacted);

public sealed record SessionSoftDeleteResult(
    bool Deleted,
    string UndoToken,
    DateTimeOffset ExpiresAt,
    IReadOnlyList<string> SessionIds);

public sealed record SessionDeleteUndoResult(
    bool Restored,
    bool Expired,
    string Message,
    IReadOnlyList<string> SessionIds);

public sealed record SessionDeletePruneResult(int Batches, int Sessions);

public sealed record SessionOperationLink(
    string OperationId,
    string? SessionId,
    string Kind,
    string? TurnIdHash,
    int Attempt,
    double LinkedAt,
    double UpdatedAt);

public sealed partial class SessionDb :
    IAsyncDisposable,
    IRecordedAgentReplayStore,
    ISemanticTranscriptEventStore
{
    public const int MaximumMessagePageSize = 500;

    public const int SchemaVersion = 32;
    public const int MaxFtsQueryCharacters = 2_048;
    private const int MaxEmbeddedLatinFallbackCharacters = 64;
    private const int EmbeddedLatinFallbackScanLimit = 50_000;
    private const int MaxReplayCases = 100;
    private const int MaxReplayTurnsPerCase = 64;
    private const int MaxReplayProviderRequestsPerTurn = 512;
    private const int MaxReplayToolsPerTurn = 2_048;

    internal const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS schema_version (
            version INTEGER NOT NULL
        );

        CREATE TABLE IF NOT EXISTS sessions (
            id TEXT PRIMARY KEY,
            source TEXT NOT NULL,
            user_id TEXT,
            session_key TEXT,
            chat_id TEXT,
            chat_type TEXT,
            thread_id TEXT,
            display_name TEXT,
            origin_json TEXT,
            expiry_finalized INTEGER DEFAULT 0,
            model TEXT,
            model_config TEXT,
            system_prompt TEXT,
            parent_session_id TEXT,
            started_at REAL NOT NULL,
            ended_at REAL,
            end_reason TEXT,
            message_count INTEGER DEFAULT 0,
            tool_call_count INTEGER DEFAULT 0,
            input_tokens INTEGER DEFAULT 0,
            output_tokens INTEGER DEFAULT 0,
            cache_read_tokens INTEGER DEFAULT 0,
            cache_write_tokens INTEGER DEFAULT 0,
            reasoning_tokens INTEGER DEFAULT 0,
            cwd TEXT,
            git_branch TEXT,
            git_repo_root TEXT,
            billing_provider TEXT,
            billing_base_url TEXT,
            billing_mode TEXT,
            estimated_cost_usd REAL,
            actual_cost_usd REAL,
            cost_status TEXT,
            cost_source TEXT,
            pricing_version TEXT,
            title TEXT,
            last_activity_at REAL,
            last_activity_description TEXT,
            last_activity_provenance TEXT,
            api_call_count INTEGER DEFAULT 0,
            handoff_state TEXT,
            handoff_platform TEXT,
            handoff_error TEXT,
            compression_failure_cooldown_until REAL,
            compression_failure_error TEXT,
            compression_fallback_streak INTEGER NOT NULL DEFAULT 0,
            compression_ineffective_count INTEGER NOT NULL DEFAULT 0,
            profile_name TEXT,
            rewind_count INTEGER NOT NULL DEFAULT 0,
            archived INTEGER NOT NULL DEFAULT 0,
            pinned INTEGER NOT NULL DEFAULT 0,
            sidebar_read INTEGER NOT NULL DEFAULT 1,
            sidebar_archived INTEGER NOT NULL DEFAULT 0,
            pinned_order INTEGER,
            manual_order INTEGER,
            project_id TEXT,
            FOREIGN KEY (parent_session_id) REFERENCES sessions(id)
        );

        CREATE TABLE IF NOT EXISTS messages (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            session_id TEXT NOT NULL REFERENCES sessions(id),
            role TEXT NOT NULL,
            content TEXT,
            tool_call_id TEXT,
            tool_calls TEXT,
            tool_name TEXT,
            effect_disposition TEXT,
            timestamp REAL NOT NULL,
            token_count INTEGER,
            finish_reason TEXT,
            reasoning TEXT,
            reasoning_content TEXT,
            reasoning_details TEXT,
            codex_reasoning_items TEXT,
            codex_message_items TEXT,
            platform_message_id TEXT,
            observed INTEGER DEFAULT 0,
            active INTEGER NOT NULL DEFAULT 1,
            compacted INTEGER NOT NULL DEFAULT 0,
            api_content TEXT
        );

        CREATE TABLE IF NOT EXISTS session_model_usage (
            session_id TEXT NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,
            model TEXT NOT NULL,
            billing_provider TEXT NOT NULL DEFAULT '',
            billing_base_url TEXT NOT NULL DEFAULT '',
            billing_mode TEXT NOT NULL DEFAULT '',
            task TEXT NOT NULL DEFAULT '',
            api_call_count INTEGER NOT NULL DEFAULT 0,
            input_tokens INTEGER NOT NULL DEFAULT 0,
            output_tokens INTEGER NOT NULL DEFAULT 0,
            cache_read_tokens INTEGER NOT NULL DEFAULT 0,
            cache_write_tokens INTEGER NOT NULL DEFAULT 0,
            reasoning_tokens INTEGER NOT NULL DEFAULT 0,
            estimated_cost_usd REAL NOT NULL DEFAULT 0,
            actual_cost_usd REAL NOT NULL DEFAULT 0,
            cost_status TEXT,
            cost_source TEXT,
            first_seen REAL,
            last_seen REAL,
            PRIMARY KEY (
                session_id, model, billing_provider, billing_base_url, billing_mode, task
            )
        );

        CREATE TABLE IF NOT EXISTS compression_locks (
            session_id TEXT PRIMARY KEY,
            holder TEXT NOT NULL,
            acquired_at REAL NOT NULL,
            expires_at REAL NOT NULL
        );

        CREATE TABLE IF NOT EXISTS session_delete_batches (
            undo_token TEXT PRIMARY KEY,
            created_at REAL NOT NULL,
            expires_at REAL NOT NULL
        );

        CREATE TABLE IF NOT EXISTS session_delete_items (
            undo_token TEXT NOT NULL REFERENCES session_delete_batches(undo_token) ON DELETE CASCADE,
            session_id TEXT NOT NULL,
            is_root INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (undo_token, session_id)
        );

        CREATE TABLE IF NOT EXISTS operation_links (
            operation_id TEXT PRIMARY KEY,
            session_id TEXT REFERENCES sessions(id) ON DELETE SET NULL,
            kind TEXT NOT NULL,
            turn_id_hash TEXT,
            attempt INTEGER NOT NULL CHECK(attempt > 0),
            linked_at REAL NOT NULL,
            updated_at REAL NOT NULL
        );

        CREATE TABLE IF NOT EXISTS transcript_events (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            session_id TEXT NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,
            event_key TEXT NOT NULL,
            event_kind TEXT NOT NULL,
            turn_id TEXT,
            block_id TEXT,
            tool_call_id TEXT,
            message_row_id INTEGER REFERENCES messages(id) ON DELETE SET NULL,
            parent_message_row_id INTEGER REFERENCES messages(id) ON DELETE SET NULL,
            payload_json TEXT,
            timestamp REAL NOT NULL,
            UNIQUE(session_id, event_key)
        );

        CREATE TABLE IF NOT EXISTS agent_replay_cases (
            id TEXT PRIMARY KEY,
            session_id TEXT NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,
            session_fingerprint TEXT NOT NULL,
            created_at REAL NOT NULL,
            updated_at REAL NOT NULL,
            version_fingerprint TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS agent_replay_turns (
            id TEXT PRIMARY KEY,
            case_id TEXT NOT NULL REFERENCES agent_replay_cases(id) ON DELETE CASCADE,
            turn_ordinal INTEGER NOT NULL CHECK(turn_ordinal > 0),
            turn_id_hash TEXT NOT NULL,
            user_message_id INTEGER REFERENCES messages(id) ON DELETE SET NULL,
            assistant_message_id INTEGER REFERENCES messages(id) ON DELETE SET NULL,
            clock_utc_ticks INTEGER NOT NULL,
            random_seed INTEGER NOT NULL,
            provider TEXT NOT NULL,
            model TEXT NOT NULL,
            provider_api_mode TEXT NOT NULL,
            prompt_manifest_hash TEXT NOT NULL,
            tool_catalog_hash TEXT NOT NULL,
            policy_hash TEXT NOT NULL,
            output_hash TEXT NOT NULL DEFAULT '',
            status TEXT NOT NULL,
            status_code TEXT NOT NULL DEFAULT 'recording',
            success INTEGER NOT NULL DEFAULT 0,
            is_user_correction INTEGER NOT NULL DEFAULT 0,
            input_tokens INTEGER NOT NULL DEFAULT 0,
            output_tokens INTEGER NOT NULL DEFAULT 0,
            cache_read_tokens INTEGER NOT NULL DEFAULT 0,
            cache_write_tokens INTEGER NOT NULL DEFAULT 0,
            latency_ms INTEGER NOT NULL DEFAULT 0,
            risk INTEGER NOT NULL DEFAULT 0,
            created_at REAL NOT NULL,
            updated_at REAL NOT NULL,
            UNIQUE(case_id, turn_ordinal)
        );

        CREATE TABLE IF NOT EXISTS agent_replay_provider_requests (
            id TEXT PRIMARY KEY,
            turn_id TEXT NOT NULL REFERENCES agent_replay_turns(id) ON DELETE CASCADE,
            request_ordinal INTEGER NOT NULL CHECK(request_ordinal > 0),
            provider TEXT NOT NULL,
            model TEXT NOT NULL,
            provider_api_mode TEXT NOT NULL,
            request_manifest_hash TEXT NOT NULL,
            input_messages_hash TEXT NOT NULL,
            prompt_manifest_hash TEXT NOT NULL,
            tool_catalog_hash TEXT NOT NULL,
            policy_hash TEXT NOT NULL,
            response_hash TEXT NOT NULL DEFAULT '',
            assistant_message_id INTEGER REFERENCES messages(id) ON DELETE SET NULL,
            input_tokens INTEGER NOT NULL DEFAULT 0,
            output_tokens INTEGER NOT NULL DEFAULT 0,
            cache_read_tokens INTEGER NOT NULL DEFAULT 0,
            cache_write_tokens INTEGER NOT NULL DEFAULT 0,
            latency_ms INTEGER NOT NULL DEFAULT 0,
            success INTEGER NOT NULL DEFAULT 0,
            status_code TEXT NOT NULL DEFAULT 'recording',
            created_at REAL NOT NULL,
            updated_at REAL NOT NULL,
            UNIQUE(turn_id, request_ordinal)
        );

        CREATE TABLE IF NOT EXISTS agent_replay_tools (
            turn_id TEXT NOT NULL REFERENCES agent_replay_turns(id) ON DELETE CASCADE,
            tool_ordinal INTEGER NOT NULL CHECK(tool_ordinal > 0),
            tool_name TEXT NOT NULL,
            input_hash TEXT NOT NULL,
            output_hash TEXT NOT NULL,
            policy_decision TEXT NOT NULL,
            policy_hash TEXT NOT NULL,
            external_fixture_hash TEXT NOT NULL,
            tool_message_id INTEGER REFERENCES messages(id) ON DELETE SET NULL,
            latency_ms INTEGER NOT NULL DEFAULT 0,
            risk INTEGER NOT NULL DEFAULT 0,
            success INTEGER NOT NULL DEFAULT 0,
            created_at REAL NOT NULL,
            PRIMARY KEY(turn_id, tool_ordinal)
        );

        CREATE TABLE IF NOT EXISTS agent_replay_forks (
            id TEXT PRIMARY KEY,
            case_id TEXT NOT NULL REFERENCES agent_replay_cases(id) ON DELETE CASCADE,
            from_turn_ordinal INTEGER NOT NULL CHECK(from_turn_ordinal > 0),
            variant_label TEXT NOT NULL,
            created_at REAL NOT NULL
        );

        CREATE INDEX IF NOT EXISTS idx_sessions_source ON sessions(source);
        CREATE INDEX IF NOT EXISTS idx_sessions_source_id ON sessions(source, id);
        CREATE INDEX IF NOT EXISTS idx_sessions_parent ON sessions(parent_session_id);
        CREATE INDEX IF NOT EXISTS idx_sessions_started ON sessions(started_at DESC);
        CREATE INDEX IF NOT EXISTS idx_messages_session ON messages(session_id, timestamp);
        CREATE INDEX IF NOT EXISTS idx_messages_session_id ON messages(session_id, id);
        CREATE INDEX IF NOT EXISTS idx_compression_locks_expires ON compression_locks(expires_at);
        CREATE INDEX IF NOT EXISTS idx_session_model_usage_session
            ON session_model_usage(session_id);
        CREATE INDEX IF NOT EXISTS idx_session_model_usage_model
            ON session_model_usage(model);
        CREATE INDEX IF NOT EXISTS idx_messages_session_active
            ON messages(session_id, active, timestamp);
        CREATE INDEX IF NOT EXISTS idx_messages_active_null
            ON messages(active) WHERE active IS NULL;
        CREATE INDEX IF NOT EXISTS idx_sessions_session_key
            ON sessions(session_key, started_at DESC);
        CREATE INDEX IF NOT EXISTS idx_sessions_gateway_peer
            ON sessions(source, user_id, chat_id, chat_type, thread_id, started_at DESC);
        CREATE INDEX IF NOT EXISTS idx_sessions_handoff_state
            ON sessions(handoff_state, started_at);
        CREATE INDEX IF NOT EXISTS idx_messages_platform_msg_id
            ON messages(session_id, platform_message_id)
            WHERE platform_message_id IS NOT NULL;
        CREATE INDEX IF NOT EXISTS idx_session_delete_batches_expires
            ON session_delete_batches(expires_at);
        CREATE UNIQUE INDEX IF NOT EXISTS idx_session_delete_items_session
            ON session_delete_items(session_id);
        CREATE UNIQUE INDEX IF NOT EXISTS idx_sessions_title_unique
            ON sessions(title) WHERE title IS NOT NULL AND archived=0;
        CREATE INDEX IF NOT EXISTS idx_operation_links_session
            ON operation_links(session_id, updated_at DESC);
        CREATE INDEX IF NOT EXISTS idx_transcript_events_session
            ON transcript_events(session_id, id);
        CREATE INDEX IF NOT EXISTS idx_transcript_events_tool
            ON transcript_events(session_id, turn_id, tool_call_id, id);
        CREATE INDEX IF NOT EXISTS idx_agent_replay_cases_updated
            ON agent_replay_cases(updated_at DESC);
        CREATE INDEX IF NOT EXISTS idx_agent_replay_cases_session
            ON agent_replay_cases(session_id, updated_at DESC);
        CREATE INDEX IF NOT EXISTS idx_agent_replay_turns_case
            ON agent_replay_turns(case_id, turn_ordinal);
        CREATE INDEX IF NOT EXISTS idx_agent_replay_provider_turn
            ON agent_replay_provider_requests(turn_id, request_ordinal);
        """;

    private const string SessionModelUsageV22TableSql = """
        CREATE TABLE session_model_usage (
            session_id TEXT NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,
            model TEXT NOT NULL,
            billing_provider TEXT NOT NULL DEFAULT '',
            billing_base_url TEXT NOT NULL DEFAULT '',
            billing_mode TEXT NOT NULL DEFAULT '',
            task TEXT NOT NULL DEFAULT '',
            api_call_count INTEGER NOT NULL DEFAULT 0,
            input_tokens INTEGER NOT NULL DEFAULT 0,
            output_tokens INTEGER NOT NULL DEFAULT 0,
            cache_read_tokens INTEGER NOT NULL DEFAULT 0,
            cache_write_tokens INTEGER NOT NULL DEFAULT 0,
            reasoning_tokens INTEGER NOT NULL DEFAULT 0,
            estimated_cost_usd REAL NOT NULL DEFAULT 0,
            actual_cost_usd REAL NOT NULL DEFAULT 0,
            cost_status TEXT,
            cost_source TEXT,
            first_seen REAL,
            last_seen REAL,
            PRIMARY KEY (
                session_id, model, billing_provider, billing_base_url, billing_mode, task
            )
        );
        """;

    private const string SessionModelUsageIndexSql = """
        CREATE INDEX IF NOT EXISTS idx_session_model_usage_session
            ON session_model_usage(session_id);
        CREATE INDEX IF NOT EXISTS idx_session_model_usage_model
            ON session_model_usage(model);
        """;

    internal const string FtsSql = """
        CREATE VIRTUAL TABLE IF NOT EXISTS messages_fts USING fts5(
            content
        );

        CREATE TRIGGER IF NOT EXISTS messages_fts_insert AFTER INSERT ON messages BEGIN
            INSERT INTO messages_fts(rowid, content) VALUES (
                new.id,
                COALESCE(new.content, '') || ' ' || COALESCE(new.tool_name, '') || ' ' || COALESCE(new.tool_calls, '')
            );
        END;

        CREATE TRIGGER IF NOT EXISTS messages_fts_delete AFTER DELETE ON messages BEGIN
            DELETE FROM messages_fts WHERE rowid = old.id;
        END;

        CREATE TRIGGER IF NOT EXISTS messages_fts_update AFTER UPDATE ON messages BEGIN
            DELETE FROM messages_fts WHERE rowid = old.id;
            INSERT INTO messages_fts(rowid, content) VALUES (
                new.id,
                COALESCE(new.content, '') || ' ' || COALESCE(new.tool_name, '') || ' ' || COALESCE(new.tool_calls, '')
            );
        END;
        """;

    private static readonly TimeSpan ActivityWriteBudget = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan ActivityBusyTimeout = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan RoutineWriteLockPatience = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan TranscriptWriteLockPatience = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan WriteRetryFastWindow = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan WriteRetryMinimum = TimeSpan.FromMilliseconds(20);
    private static readonly TimeSpan WriteRetryMaximum = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan WriteRetrySlowMinimum = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan WriteRetrySlowMaximum = TimeSpan.FromSeconds(1);
    private static readonly string[] WalIncompatibilityMarkers = ["locking protocol", "not authorized"];
    private const string Fts5SpecialCharacters = "+{}():\"^@/#&|~[]<>,;!?$=\\'";

    private readonly SqliteConnection _connection;
    private readonly string _readConnectionString;
    private readonly IStandardTelemetry? _telemetry;
    private readonly SemaphoreSlim _connectionGate = new(1, 1);
    private readonly SemaphoreSlim _disposeGate = new(1, 1);
    private readonly object _readLifecycleGate = new();
    private TaskCompletionSource<bool>? _readDrainCompletion;
    private int _activeConcurrentReads;
    private int _ftsRuntimeRebuildAttempted;
    private bool _disposing;
    private bool _disposed;

    private SessionDb(
        string databasePath,
        bool readOnly,
        SqliteConnection connection,
        IStandardTelemetry? telemetry)
    {
        DatabasePath = databasePath;
        ReadOnly = readOnly;
        _connection = connection;
        _telemetry = telemetry;
        _readConnectionString = BuildConcurrentReadConnectionString(databasePath);
    }

    public string DatabasePath { get; }

    public bool ReadOnly { get; }

    public string JournalMode { get; private set; } = string.Empty;

    public static async Task<SessionDb> OpenAsync(
        string databasePath,
        bool readOnly = false,
        CancellationToken cancellationToken = default,
        IStandardTelemetry? telemetry = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        var fullPath = Path.GetFullPath(databasePath);
        if (readOnly && !File.Exists(fullPath))
        {
            throw new FileNotFoundException("A read-only state database must already exist.", fullPath);
        }

        var parent = Path.GetDirectoryName(fullPath)
            ?? throw new ArgumentException("The database path must have a parent directory.", nameof(databasePath));
        if (!readOnly)
        {
            Directory.CreateDirectory(parent);
        }

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            DefaultTimeout = 1,
            ForeignKeys = true,
        }.ToString();
        var lockWait = Stopwatch.StartNew();
        var retryNumber = 0;
        while (true)
        {
            var connection = new SqliteConnection(connectionString);
            try
            {
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                var database = new SessionDb(fullPath, readOnly, connection, telemetry);
                if (readOnly)
                {
                    database.JournalMode = await database.ReadJournalModeCoreAsync(cancellationToken)
                        .ConfigureAwait(false) ?? string.Empty;
                    await ConfigureReadConnectionAsync(connection, cancellationToken)
                        .ConfigureAwait(false);
                }
                else
                {
                    await database.InitializeAsync(cancellationToken).ConfigureAwait(false);
                }

                return database;
            }
            catch (SqliteException exception) when (IsBusy(exception))
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                if (lockWait.Elapsed >= RoutineWriteLockPatience)
                {
                    throw CreateLockPatienceException(
                        "opening session storage",
                        RoutineWriteLockPatience,
                        exception);
                }

                retryNumber++;
                telemetry?.RecordMetric(
                    StandardMetricKind.RetryCount,
                    1,
                    new Dictionary<string, object?>
                    {
                        ["component"] = "database.open",
                        ["retry.number"] = retryNumber,
                    });
                await DelayForWriteLockAsync(
                        lockWait.Elapsed,
                        RoutineWriteLockPatience - lockWait.Elapsed,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
    }

    public async Task<DatabaseIntegrityResult> CheckIntegrityAsync(
        CancellationToken cancellationToken = default)
    {
        using var span = _telemetry?.StartSpan(
            StandardEventKind.Database,
            "database.integrity",
            attributes: new Dictionary<string, object?> { ["read_only"] = ReadOnly });
        var wait = Stopwatch.StartNew();
        await _connectionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        wait.Stop();
        _telemetry?.RecordMetric(StandardMetricKind.QueueWaitMs, wait.Elapsed.TotalMilliseconds,
            new Dictionary<string, object?> { ["operation"] = "database.integrity" });
        try
        {
            await using var command = _connection.CreateCommand();
            command.CommandText = "PRAGMA quick_check";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var rows = 0;
            var healthy = true;
            while (rows < 16 && await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows++;
                healthy &= string.Equals(reader.GetString(0), "ok", StringComparison.OrdinalIgnoreCase);
            }
            var status = healthy && rows == 1 ? "ok" : "failed";
            span?.SetOutcome(status);
            _telemetry?.RecordEvent(
                StandardEventKind.Database,
                "database.integrity",
                "result",
                status,
                attributes: new Dictionary<string, object?>
                {
                    ["integrity.status"] = status,
                    ["count"] = rows,
                });
            return new DatabaseIntegrityResult(status, rows, DateTimeOffset.UtcNow);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            span?.Fail(exception);
            return new DatabaseIntegrityResult(
                "unavailable",
                0,
                DateTimeOffset.UtcNow,
                exception.GetType().Name);
        }
        finally
        {
            _connectionGate.Release();
        }
    }

    public async Task<string> CreateSessionAsync(
        SessionCreate session,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(session.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(session.Source);
        ThrowIfReadOnly();

        await ExecuteWriteAsync(
            async (connection, transaction, token) =>
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    INSERT INTO sessions (
                        id, source, user_id, session_key, chat_id, chat_type, thread_id,
                        display_name, origin_json, model, model_config, system_prompt,
                        parent_session_id, cwd, git_branch, git_repo_root, started_at,
                        compression_fallback_streak, compression_ineffective_count, profile_name, project_id
                    )
                    VALUES (
                        $id, $source, $user_id, $session_key, $chat_id, $chat_type, $thread_id,
                        $display_name, $origin_json, $model, $model_config, $system_prompt,
                        $parent_session_id, $cwd, $git_branch, $git_repo_root, $started_at,
                        $compression_fallback_streak, $compression_ineffective_count, $profile_name,
                        COALESCE($project_id, (SELECT project_id FROM sessions WHERE id=$parent_session_id))
                    )
                    ON CONFLICT(id) DO UPDATE SET
                        model = COALESCE(sessions.model, excluded.model),
                        model_config = COALESCE(sessions.model_config, excluded.model_config),
                        system_prompt = COALESCE(sessions.system_prompt, excluded.system_prompt),
                        session_key = COALESCE(sessions.session_key, excluded.session_key),
                        chat_id = COALESCE(sessions.chat_id, excluded.chat_id),
                        chat_type = COALESCE(sessions.chat_type, excluded.chat_type),
                        thread_id = COALESCE(sessions.thread_id, excluded.thread_id),
                        parent_session_id = COALESCE(sessions.parent_session_id, excluded.parent_session_id),
                        cwd = COALESCE(sessions.cwd, excluded.cwd),
                        git_branch = COALESCE(sessions.git_branch, excluded.git_branch),
                        git_repo_root = COALESCE(sessions.git_repo_root, excluded.git_repo_root),
                        display_name = COALESCE(sessions.display_name, excluded.display_name),
                        origin_json = COALESCE(sessions.origin_json, excluded.origin_json),
                        compression_ineffective_count = COALESCE(
                            sessions.compression_ineffective_count,
                            excluded.compression_ineffective_count),
                        profile_name = COALESCE(sessions.profile_name, excluded.profile_name)
                    """;
                Add(command, "$id", session.Id);
                Add(command, "$source", session.Source);
                Add(command, "$user_id", session.UserId);
                Add(command, "$session_key", session.SessionKey);
                Add(command, "$chat_id", session.ChatId);
                Add(command, "$chat_type", session.ChatType);
                Add(command, "$thread_id", session.ThreadId);
                Add(command, "$display_name", session.DisplayName);
                Add(command, "$origin_json", session.OriginJson);
                Add(command, "$model", session.Model);
                Add(command, "$model_config", session.ModelConfig);
                Add(command, "$system_prompt", session.SystemPrompt);
                Add(command, "$parent_session_id", session.ParentSessionId);
                Add(command, "$cwd", session.Cwd);
                Add(command, "$git_branch", session.GitBranch);
                Add(command, "$git_repo_root", session.GitRepoRoot);
                Add(command, "$started_at", session.StartedAt ?? UnixTimeNow());
                Add(command, "$compression_fallback_streak", Math.Max(0, session.CompressionFallbackStreak));
                Add(command, "$compression_ineffective_count", Math.Max(0, session.CompressionIneffectiveCount));
                Add(command, "$profile_name", session.ProfileName);
                Add(command, "$project_id", session.ProjectId);
                await command.ExecuteNonQueryAsync(token);

                if (!string.IsNullOrWhiteSpace(session.ParentSessionId))
                {
                    await using var inherit = connection.CreateCommand();
                    inherit.Transaction = transaction;
                    inherit.CommandText = """
                        UPDATE sessions
                        SET cwd=COALESCE(
                                cwd,
                                (SELECT parent.cwd
                                 FROM sessions AS parent
                                 WHERE parent.id=sessions.parent_session_id)),
                            git_repo_root=COALESCE(
                                git_repo_root,
                                (SELECT parent.git_repo_root
                                 FROM sessions AS parent
                                 WHERE parent.id=sessions.parent_session_id)),
                            git_branch=COALESCE(
                                git_branch,
                                (SELECT parent.git_branch
                                 FROM sessions AS parent
                                 WHERE parent.id=sessions.parent_session_id))
                        WHERE id=$id AND parent_session_id IS NOT NULL
                        """;
                    Add(inherit, "$id", session.Id);
                    await inherit.ExecuteNonQueryAsync(token);

                    await using var inheritCompressionOrigin = connection.CreateCommand();
                    inheritCompressionOrigin.Transaction = transaction;
                    inheritCompressionOrigin.CommandText = """
                        UPDATE sessions
                        SET user_id=COALESCE(
                                user_id,
                                (SELECT parent.user_id
                                 FROM sessions AS parent
                                 WHERE parent.id=sessions.parent_session_id)),
                            session_key=COALESCE(
                                session_key,
                                (SELECT parent.session_key
                                 FROM sessions AS parent
                                 WHERE parent.id=sessions.parent_session_id)),
                            chat_id=COALESCE(
                                chat_id,
                                (SELECT parent.chat_id
                                 FROM sessions AS parent
                                 WHERE parent.id=sessions.parent_session_id)),
                            chat_type=COALESCE(
                                chat_type,
                                (SELECT parent.chat_type
                                 FROM sessions AS parent
                                 WHERE parent.id=sessions.parent_session_id)),
                            thread_id=COALESCE(
                                thread_id,
                                (SELECT parent.thread_id
                                 FROM sessions AS parent
                                 WHERE parent.id=sessions.parent_session_id)),
                            display_name=COALESCE(
                                display_name,
                                (SELECT parent.display_name
                                 FROM sessions AS parent
                                 WHERE parent.id=sessions.parent_session_id)),
                            origin_json=COALESCE(
                                origin_json,
                                (SELECT parent.origin_json
                                 FROM sessions AS parent
                                 WHERE parent.id=sessions.parent_session_id))
                        WHERE id=$id AND parent_session_id IS NOT NULL
                          AND EXISTS (
                              SELECT 1
                              FROM sessions AS parent
                              WHERE parent.id=sessions.parent_session_id
                                AND parent.end_reason='compression')
                        """;
                    Add(inheritCompressionOrigin, "$id", session.Id);
                    await inheritCompressionOrigin.ExecuteNonQueryAsync(token);
                }
                return true;
            },
            cancellationToken,
            TranscriptWriteLockPatience);
        return session.Id;
    }

    public async Task<SessionRecord?> GetSessionAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return await ExecuteReadAsync(
                (connection, token) => ReadSessionCoreAsync(connection, sessionId, token),
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<string?> GetSessionWorkingDirectoryAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return await ExecuteReadAsync(
                async (connection, token) =>
                {
                    await using var command = connection.CreateCommand();
                    command.CommandText = "SELECT cwd FROM sessions WHERE id=$id";
                    Add(command, "$id", sessionId);
                    var value = await command.ExecuteScalarAsync(token).ConfigureAwait(false);
                    return value is null or DBNull
                        ? null
                        : Convert.ToString(value, CultureInfo.InvariantCulture);
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<SessionPromptMetadata?> GetSessionPromptMetadataAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return await ExecuteReadAsync(
                async (connection, token) =>
                {
                    using var snapshot = connection.BeginTransaction(deferred: true);
                    var current = await ReadSessionCoreAsync(
                            connection,
                            sessionId,
                            token,
                            snapshot)
                        .ConfigureAwait(false);
                    if (current is null)
                    {
                        return null;
                    }

                    var conversationRoot = current;
                    var seen = new HashSet<string>(StringComparer.Ordinal) { current.Id };
                    while (!string.IsNullOrWhiteSpace(conversationRoot.ParentSessionId))
                    {
                        var parent = await ReadSessionCoreAsync(
                                connection,
                                conversationRoot.ParentSessionId,
                                token,
                                snapshot)
                            .ConfigureAwait(false);
                        if (parent is null
                            || !string.Equals(
                                parent.EndReason,
                                "compression",
                                StringComparison.Ordinal)
                            || !seen.Add(parent.Id))
                        {
                            break;
                        }

                        conversationRoot = parent;
                    }

                    return new SessionPromptMetadata(
                        current.Cwd,
                        conversationRoot.StartedAt);
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SessionRecord>> ListSessionsAsync(
        CancellationToken cancellationToken = default)
    {
        return await ExecuteReadAsync<IReadOnlyList<SessionRecord>>(
                async (connection, token) =>
                {
                    await using var command = connection.CreateCommand();
                    command.CommandText = "SELECT * FROM sessions ORDER BY started_at DESC";
                    await using var reader = await command.ExecuteReaderAsync(token)
                        .ConfigureAwait(false);
                    var sessions = new List<SessionRecord>();
                    while (await reader.ReadAsync(token).ConfigureAwait(false))
                    {
                        sessions.Add(ReadSession(reader));
                    }

                    return sessions;
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SessionRecord>> ListOpenSubagentSessionsAsync(
        string parentSessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(parentSessionId);
        return await ExecuteReadAsync<IReadOnlyList<SessionRecord>>(
                async (connection, token) =>
                {
                    await using var command = connection.CreateCommand();
                    command.CommandText = """
                        SELECT * FROM sessions
                        WHERE parent_session_id=$parent_session_id
                          AND lower(source)='subagent'
                          AND ended_at IS NULL
                        ORDER BY started_at
                        """;
                    Add(command, "$parent_session_id", parentSessionId);
                    await using var reader = await command.ExecuteReaderAsync(token)
                        .ConfigureAwait(false);
                    var sessions = new List<SessionRecord>();
                    while (await reader.ReadAsync(token).ConfigureAwait(false))
                    {
                        sessions.Add(ReadSession(reader));
                    }

                    return sessions;
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SessionProjectRow>> ListProjectSessionRowsAsync(
        CancellationToken cancellationToken = default)
    {
        return await ExecuteReadAsync<IReadOnlyList<SessionProjectRow>>(
                async (connection, token) =>
                {
                    await using var command = connection.CreateCommand();
                    command.CommandText = """
                        SELECT id,
                               source,
                               COALESCE(title, display_name, 'New chat') AS project_title,
                               COALESCE(model, '') AS project_model,
                               COALESCE(billing_provider, '') AS project_provider,
                               started_at,
                               COALESCE(input_tokens, 0),
                               COALESCE(output_tokens, 0),
                               COALESCE(cache_read_tokens, 0),
                               COALESCE(cache_write_tokens, 0),
                               cwd,
                               git_branch,
                               git_repo_root,
                               project_id,
                               last_activity_at
                          FROM sessions
                         WHERE archived=0
                           AND sidebar_archived=0
                           AND lower(source) <> 'subagent'
                           AND substr(lower(id), 1, 9) <> 'subagent_'
                         ORDER BY started_at DESC
                        """;
                    await using var reader = await command.ExecuteReaderAsync(token)
                        .ConfigureAwait(false);
                    var sessions = new List<SessionProjectRow>();
                    while (await reader.ReadAsync(token).ConfigureAwait(false))
                    {
                        sessions.Add(new SessionProjectRow(
                            reader.GetString(0),
                            reader.GetString(1),
                            reader.GetString(2),
                            reader.GetString(3),
                            reader.GetString(4),
                            reader.GetDouble(5),
                            reader.GetInt64(6),
                            reader.GetInt64(7),
                            reader.GetInt64(8),
                            reader.GetInt64(9),
                            reader.IsDBNull(10) ? null : reader.GetString(10),
                            reader.IsDBNull(11) ? null : reader.GetString(11),
                            reader.IsDBNull(12) ? null : reader.GetString(12),
                            reader.IsDBNull(13) ? null : reader.GetString(13),
                            reader.IsDBNull(14) ? null : reader.GetDouble(14)));
                    }

                    return sessions;
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SessionListMetadata>> GetSessionListMetadataAsync(
        IReadOnlyCollection<string> sessionIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sessionIds);
        var ids = sessionIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (ids.Length == 0)
        {
            return [];
        }

        var idsJson = JsonSerializer.Serialize(ids);
        return await ExecuteReadAsync<IReadOnlyList<SessionListMetadata>>(
                async (connection, token) =>
                {
                    await using var command = connection.CreateCommand();
                    command.CommandText = """
                        SELECT
                            s.id,
                            COALESCE((
                                SELECT MAX(activity.timestamp)
                                FROM messages activity
                                WHERE activity.session_id=s.id AND activity.active=1
                            ), s.started_at) AS last_active,
                            (
                                SELECT preview.content
                                FROM messages preview
                                WHERE preview.session_id=s.id
                                  AND preview.active=1
                                  AND preview.role='user'
                                  AND (
                                      preview.effect_disposition IS NULL
                                      OR preview.effect_disposition NOT LIKE 'internal:%'
                                  )
                                ORDER BY preview.id
                                LIMIT 1
                            ) AS first_user_content
                        FROM sessions s
                        JOIN json_each($session_ids) requested ON requested.value=s.id
                        """;
                    Add(command, "$session_ids", idsJson);

                    await using var reader = await command.ExecuteReaderAsync(token)
                        .ConfigureAwait(false);
                    var metadata = new List<SessionListMetadata>(ids.Length);
                    while (await reader.ReadAsync(token).ConfigureAwait(false))
                    {
                        metadata.Add(new SessionListMetadata(
                            reader.GetString(0),
                            reader.GetDouble(1),
                            reader.IsDBNull(2) ? null : reader.GetString(2)));
                    }

                    return metadata;
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    public Task UpdateSessionAsync(
        SessionRecord session,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(session.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(session.Source);
        ThrowIfReadOnly();
        return ExecuteWriteAsync(
            async (connection, transaction, token) =>
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    UPDATE sessions SET
                        source=$source, user_id=$user_id, session_key=$session_key,
                        chat_id=$chat_id, chat_type=$chat_type, thread_id=$thread_id,
                        display_name=$display_name, origin_json=$origin_json,
                        expiry_finalized=$expiry_finalized, model=$model,
                        model_config=$model_config, system_prompt=$system_prompt,
                        parent_session_id=$parent_session_id, started_at=$started_at,
                        ended_at=$ended_at, end_reason=$end_reason,
                        message_count=$message_count, tool_call_count=$tool_call_count,
                        input_tokens=$input_tokens, output_tokens=$output_tokens,
                        cache_read_tokens=$cache_read_tokens,
                        cache_write_tokens=$cache_write_tokens,
                        reasoning_tokens=$reasoning_tokens, cwd=$cwd,
                        git_branch=$git_branch, git_repo_root=$git_repo_root,
                        billing_provider=$billing_provider, billing_base_url=$billing_base_url,
                        billing_mode=$billing_mode, estimated_cost_usd=$estimated_cost_usd,
                        actual_cost_usd=$actual_cost_usd, cost_status=$cost_status,
                        cost_source=$cost_source, pricing_version=$pricing_version,
                        title=$title, last_activity_at=$last_activity_at,
                        last_activity_description=$last_activity_description,
                        last_activity_provenance=$last_activity_provenance,
                        api_call_count=$api_call_count,
                        handoff_state=$handoff_state, handoff_platform=$handoff_platform,
                        handoff_error=$handoff_error,
                        compression_failure_cooldown_until=$compression_failure_cooldown_until,
                        compression_failure_error=$compression_failure_error,
                        compression_fallback_streak=$compression_fallback_streak,
                        compression_ineffective_count=$compression_ineffective_count,
                        profile_name=$profile_name,
                        rewind_count=$rewind_count
                    WHERE id=$id AND archived=0
                    """;
                BindSession(command, session);
                await command.ExecuteNonQueryAsync(token);
                return true;
            },
            cancellationToken);
    }

    public Task SetCompressionIneffectiveCountAsync(
        string sessionId,
        long count,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ThrowIfReadOnly();
        return ExecuteWriteAsync(
            async (connection, transaction, token) =>
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    UPDATE sessions
                       SET compression_ineffective_count=$count
                     WHERE id=$session_id
                    """;
                Add(command, "$count", Math.Max(0, count));
                Add(command, "$session_id", sessionId);
                await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                return true;
            },
            cancellationToken);
    }

    public Task<bool> UpdateSessionWorkingDirectoryAsync(
        string sessionId,
        string workingDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ThrowIfReadOnly();
        return ExecuteWriteAsync(
            async (connection, transaction, token) =>
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "UPDATE sessions SET cwd=$cwd WHERE id=$id";
                Add(command, "$id", sessionId);
                Add(command, "$cwd", workingDirectory);
                return await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) == 1;
            },
            cancellationToken);
    }

    public Task<bool> TryUpdateSessionModelConfigAsync(
        string sessionId,
        string? expectedModelConfig,
        string replacementModelConfig,
        CancellationToken cancellationToken = default,
        string? replacementModel = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(replacementModelConfig);
        ThrowIfReadOnly();
        return ExecuteWriteAsync(
            async (connection, transaction, token) =>
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    UPDATE sessions
                       SET model_config=$replacement, model=COALESCE($model, model)
                     WHERE id=$id
                       AND archived=0
                       AND model_config IS $expected
                    """;
                Add(command, "$id", sessionId);
                Add(command, "$expected", expectedModelConfig);
                Add(command, "$replacement", replacementModelConfig);
                Add(command, "$model", replacementModel);
                return await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) == 1;
            },
            cancellationToken);
    }

    public Task SetCompressionFailureAsync(
        string sessionId,
        DateTimeOffset? cooldownUntil,
        string? error,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ThrowIfReadOnly();
        return ExecuteWriteAsync(
            async (connection, transaction, token) =>
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    UPDATE sessions
                       SET compression_failure_cooldown_until=$cooldown,
                           compression_failure_error=$error
                     WHERE id=$session_id
                    """;
                Add(command, "$cooldown", cooldownUntil is { } value
                    ? value.ToUnixTimeMilliseconds() / 1000d
                    : null);
                Add(command, "$error", string.IsNullOrWhiteSpace(error)
                    ? null
                    : SessionActivitySnapshot.BoundDescription(error));
                Add(command, "$session_id", sessionId);
                await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                return true;
            },
            cancellationToken);
    }

    public async Task TouchSessionActivityAsync(
        string sessionId,
        DateTimeOffset timestamp,
        string? description,
        SessionActivityProvenance provenance,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ThrowIfReadOnly();
        var bounded = SessionActivitySnapshot.BoundDescription(description);
        var unix = timestamp.ToUnixTimeMilliseconds() / 1000d;
        _ = await ExecuteObservationWriteAsync(
            async (connection, transaction, token) =>
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    UPDATE sessions
                       SET last_activity_at=$timestamp,
                           last_activity_description=$description,
                           last_activity_provenance=$provenance
                     WHERE id=$session_id
                       AND (last_activity_at IS NULL OR last_activity_at <= $timestamp)
                    """;
                Add(command, "$timestamp", unix);
                Add(command, "$description", bounded);
                Add(command, "$provenance", provenance.ToWireValue());
                Add(command, "$session_id", sessionId);
                await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                return true;
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task ClearSessionActivityLabelsAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ThrowIfReadOnly();
        var stopwatch = Stopwatch.StartNew();
        if (!await HasSessionActivityLabelsAsync(
                sessionId,
                ActivityWriteBudget,
                cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        var remaining = ActivityWriteBudget - stopwatch.Elapsed;
        if (remaining <= TimeSpan.Zero)
        {
            return;
        }

        _ = await ExecuteObservationWriteAsync(
            async (connection, transaction, token) =>
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    UPDATE sessions
                       SET last_activity_description='',
                           last_activity_provenance=$provenance
                     WHERE id=$session_id
                       AND (COALESCE(last_activity_description, '') <> ''
                            OR COALESCE(last_activity_provenance, $provenance) <> $provenance)
                    """;
                Add(command, "$provenance", SessionActivityProvenance.Unknown.ToWireValue());
                Add(command, "$session_id", sessionId);
                await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                return true;
            },
            cancellationToken,
            remaining).ConfigureAwait(false);
    }

    public async Task<SessionActivitySnapshot> GetSessionActivityAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        var session = await GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
        return session is null
            ? new SessionActivitySnapshot(null, string.Empty, SessionActivityProvenance.Unknown)
            : new SessionActivitySnapshot(
                session.LastActivityAt is { } timestamp
                    ? DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Round(timestamp * 1000d))
                    : null,
                session.LastActivityDescription ?? string.Empty,
                session.LastActivityProvenance);
    }

    public Task<bool> SetSessionProjectAsync(
        string sessionId, string? projectId, string? workingDirectory = null,
        string? gitRepoRoot = null, string? gitBranch = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ThrowIfReadOnly();
        return ExecuteWriteAsync(async (connection, transaction, token) =>
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE sessions SET project_id=$project_id,
                    cwd=CASE WHEN $cwd IS NULL THEN cwd ELSE $cwd END,
                    git_repo_root=CASE WHEN $cwd IS NULL THEN git_repo_root ELSE $git_repo_root END,
                    git_branch=CASE WHEN $cwd IS NULL THEN git_branch ELSE $git_branch END
                WHERE id=$id AND archived=0
                """;
            Add(command, "$id", sessionId);
            Add(command, "$project_id", projectId);
            Add(command, "$cwd", workingDirectory);
            Add(command, "$git_repo_root", gitRepoRoot);
            Add(command, "$git_branch", gitBranch);
            return await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) > 0;
        }, cancellationToken);
    }

    public Task<bool> PatchSessionTitleAndEndAsync(
        string sessionId, bool hasTitle, string? title, string? endReason,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ThrowIfReadOnly();
        return ExecuteWriteAsync(async (connection, transaction, token) =>
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE sessions SET title=CASE WHEN $has_title=1 THEN $title ELSE title END,
                    end_reason=CASE WHEN ended_at IS NULL AND $end_reason IS NOT NULL THEN $end_reason ELSE end_reason END,
                    ended_at=CASE WHEN ended_at IS NULL AND $end_reason IS NOT NULL THEN $now ELSE ended_at END
                WHERE id=$id AND archived=0
                """;
            Add(command, "$id", sessionId);
            Add(command, "$has_title", hasTitle ? 1 : 0);
            Add(command, "$title", title);
            Add(command, "$end_reason", endReason);
            Add(command, "$now", UnixTimeNow());
            return await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) > 0;
        }, cancellationToken);
    }

    public Task UpdateSessionSidebarStatesAsync(
        IReadOnlyCollection<SessionSidebarStateUpdate> updates,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(updates);
        if (updates.Count == 0)
        {
            return Task.CompletedTask;
        }

        var normalized = updates
            .Where(update => !string.IsNullOrWhiteSpace(update.SessionId))
            .GroupBy(update => update.SessionId, StringComparer.Ordinal)
            .Select(group => group.Last())
            .ToArray();
        if (normalized.Length == 0)
        {
            return Task.CompletedTask;
        }

        ThrowIfReadOnly();
        return ExecuteWriteAsync(
            async (connection, transaction, token) =>
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    UPDATE sessions
                       SET pinned=CASE
                               WHEN $sidebar_archived=1 THEN 0
                               ELSE COALESCE($pinned, pinned)
                           END,
                           sidebar_read=COALESCE($sidebar_read, sidebar_read),
                           sidebar_archived=COALESCE($sidebar_archived, sidebar_archived),
                           pinned_order=CASE
                               WHEN $sidebar_archived=1 OR $clear_pinned_order=1 THEN NULL
                               WHEN $has_pinned_order=1 THEN $pinned_order
                               ELSE pinned_order
                           END
                     WHERE id=$id
                    """;
                var id = command.Parameters.Add("$id", SqliteType.Text);
                var pinned = command.Parameters.Add("$pinned", SqliteType.Integer);
                var read = command.Parameters.Add("$sidebar_read", SqliteType.Integer);
                var archived = command.Parameters.Add("$sidebar_archived", SqliteType.Integer);
                var clearOrder = command.Parameters.Add("$clear_pinned_order", SqliteType.Integer);
                var hasOrder = command.Parameters.Add("$has_pinned_order", SqliteType.Integer);
                var order = command.Parameters.Add("$pinned_order", SqliteType.Integer);

                foreach (var update in normalized)
                {
                    id.Value = update.SessionId;
                    pinned.Value = update.IsPinned is { } isPinned ? isPinned ? 1L : 0L : DBNull.Value;
                    read.Value = update.IsRead is { } isRead ? isRead ? 1L : 0L : DBNull.Value;
                    archived.Value = update.IsArchived is { } isArchived ? isArchived ? 1L : 0L : DBNull.Value;
                    clearOrder.Value = update.ClearPinnedOrder ? 1L : 0L;
                    hasOrder.Value = update.PinnedOrder.HasValue ? 1L : 0L;
                    order.Value = update.PinnedOrder is { } pinnedOrder ? pinnedOrder : DBNull.Value;
                    await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }

                return true;
            },
            cancellationToken);
    }

    public Task SaveSessionSidebarOrderAsync(
        SessionSidebarOrderKind kind,
        IReadOnlyList<string> orderedSessionIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(orderedSessionIds);
        var ids = orderedSessionIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (ids.Length == 0)
        {
            return Task.CompletedTask;
        }

        ThrowIfReadOnly();
        return ExecuteWriteAsync(
            async (connection, transaction, token) =>
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = kind == SessionSidebarOrderKind.Pinned
                    ? "UPDATE sessions SET pinned_order=$order WHERE id=$id AND pinned=1 AND sidebar_archived=0"
                    : "UPDATE sessions SET manual_order=$order WHERE id=$id";
                var id = command.Parameters.Add("$id", SqliteType.Text);
                var order = command.Parameters.Add("$order", SqliteType.Integer);
                for (var index = 0; index < ids.Length; index++)
                {
                    id.Value = ids[index];
                    order.Value = (long)index;
                    await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }

                return true;
            },
            cancellationToken);
    }

    public Task<string> SetUniqueSessionTitleAsync(
        string sessionId,
        string title,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ThrowIfReadOnly();

        var normalizedTitle = title.Trim();
        return ExecuteWriteAsync(
            async (connection, transaction, token) =>
            {
                var existingTitles = new HashSet<string>(StringComparer.Ordinal);
                await using (var read = connection.CreateCommand())
                {
                    read.Transaction = transaction;
                    read.CommandText = """
                        SELECT title FROM sessions
                        WHERE id <> $id AND title IS NOT NULL AND archived=0
                        """;
                    Add(read, "$id", sessionId);
                    await using var reader = await read.ExecuteReaderAsync(token);
                    while (await reader.ReadAsync(token))
                    {
                        existingTitles.Add(reader.GetString(0));
                    }
                }

                var candidate = normalizedTitle;
                for (var suffix = 2; existingTitles.Contains(candidate); suffix++)
                {
                    candidate = $"{normalizedTitle} ({suffix})";
                }

                await using var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText = "UPDATE sessions SET title=$title WHERE id=$id";
                Add(update, "$id", sessionId);
                Add(update, "$title", candidate);
                if (await update.ExecuteNonQueryAsync(token) != 1)
                {
                    throw new InvalidOperationException($"Session '{sessionId}' does not exist.");
                }

                return candidate;
            },
            cancellationToken);
    }

    public async Task EndSessionAsync(
        string sessionId,
        string endReason,
        CancellationToken cancellationToken = default)
    {
        _ = await TryEndSessionAsync(
                sessionId,
                endReason,
                cancellationToken)
            .ConfigureAwait(false);
    }

    public Task<bool> TryEndSessionAsync(
        string sessionId,
        string endReason,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(endReason);
        ThrowIfReadOnly();
        return ExecuteWriteAsync(
            async (connection, transaction, token) =>
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    UPDATE sessions SET ended_at=$ended_at, end_reason=$end_reason
                    WHERE id=$id AND ended_at IS NULL
                    """;
                Add(command, "$ended_at", UnixTimeNow());
                Add(command, "$end_reason", endReason);
                Add(command, "$id", sessionId);
                return await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) == 1;
            },
            cancellationToken);
    }

    public Task ReopenSessionAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ThrowIfReadOnly();
        return ExecuteWriteAsync(
            async (connection, transaction, token) =>
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "UPDATE sessions SET ended_at=NULL, end_reason=NULL WHERE id=$id";
                Add(command, "$id", sessionId);
                await command.ExecuteNonQueryAsync(token);
                return true;
            },
            cancellationToken);
    }

    public async Task<bool> DeleteSessionAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ThrowIfReadOnly();
        return await ExecuteWriteAsync(
            (connection, transaction, token) =>
                HardDeleteSessionCoreAsync(connection, transaction, sessionId, token),
            cancellationToken);
    }

    public async Task<SessionSoftDeleteResult> SoftDeleteSessionsAsync(
        IReadOnlyCollection<string> sessionIds,
        TimeSpan undoWindow,
        DateTimeOffset? nowUtc = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sessionIds);
        if (undoWindow <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(undoWindow), "The undo window must be positive.");
        }

        var roots = sessionIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (roots.Length > 1_000)
        {
            throw new ArgumentOutOfRangeException(nameof(sessionIds), "At most 1,000 sessions can be deleted at once.");
        }

        ThrowIfReadOnly();
        var now = (nowUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();
        var expires = now.Add(undoWindow);
        if (roots.Length == 0)
        {
            return new SessionSoftDeleteResult(false, string.Empty, expires, []);
        }

        return await ExecuteWriteAsync(
            async (connection, transaction, token) =>
            {
                await PurgeExpiredSessionDeletionsCoreAsync(
                    connection,
                    transaction,
                    ToUnixSeconds(now),
                    token).ConfigureAwait(false);

                var affected = new Dictionary<string, bool>(StringComparer.Ordinal);
                foreach (var root in roots)
                {
                    var tree = await ReadSoftDeleteTreeCoreAsync(
                        connection,
                        transaction,
                        root,
                        token).ConfigureAwait(false);
                    if (tree.Count == 0)
                    {
                        continue;
                    }

                    if (tree.Any(item => string.Equals(item.Id, root, StringComparison.Ordinal) && item.Archived))
                    {
                        continue;
                    }

                    if (tree.Any(item => item.Archived))
                    {
                        throw new InvalidOperationException(
                            $"Session '{root}' overlaps an existing archive or pending deletion.");
                    }

                    foreach (var item in tree)
                    {
                        affected[item.Id] = affected.TryGetValue(item.Id, out var isRoot)
                            ? isRoot || string.Equals(item.Id, root, StringComparison.Ordinal)
                            : string.Equals(item.Id, root, StringComparison.Ordinal);
                    }
                }

                if (affected.Count == 0)
                {
                    return new SessionSoftDeleteResult(false, string.Empty, expires, []);
                }

                var undoToken = GenerateUndoToken();
                await using (var batch = connection.CreateCommand())
                {
                    batch.Transaction = transaction;
                    batch.CommandText = """
                        INSERT INTO session_delete_batches(undo_token, created_at, expires_at)
                        VALUES ($undo_token, $created_at, $expires_at)
                        """;
                    Add(batch, "$undo_token", undoToken);
                    Add(batch, "$created_at", ToUnixSeconds(now));
                    Add(batch, "$expires_at", ToUnixSeconds(expires));
                    await batch.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }

                foreach (var item in affected.OrderBy(item => item.Key, StringComparer.Ordinal))
                {
                    await using var insert = connection.CreateCommand();
                    insert.Transaction = transaction;
                    insert.CommandText = """
                        INSERT INTO session_delete_items(undo_token, session_id, is_root)
                        VALUES ($undo_token, $session_id, $is_root)
                        """;
                    Add(insert, "$undo_token", undoToken);
                    Add(insert, "$session_id", item.Key);
                    Add(insert, "$is_root", item.Value ? 1 : 0);
                    await insert.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }

                await using (var archive = connection.CreateCommand())
                {
                    archive.Transaction = transaction;
                    archive.CommandText = """
                        UPDATE sessions SET archived=1
                        WHERE id IN (
                            SELECT session_id FROM session_delete_items WHERE undo_token=$undo_token
                        )
                        """;
                    Add(archive, "$undo_token", undoToken);
                    await archive.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }

                return new SessionSoftDeleteResult(
                    true,
                    undoToken,
                    expires,
                    affected.Keys.Order(StringComparer.Ordinal).ToArray());
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<SessionDeleteUndoResult> UndoSessionDeletionAsync(
        string undoToken,
        DateTimeOffset? nowUtc = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(undoToken))
        {
            return new SessionDeleteUndoResult(false, false, "Undo token is empty.", []);
        }

        ThrowIfReadOnly();
        var normalizedToken = undoToken.Trim();
        var now = (nowUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();
        return await ExecuteWriteAsync(
            async (connection, transaction, token) =>
            {
                await using var lookup = connection.CreateCommand();
                lookup.Transaction = transaction;
                lookup.CommandText = """
                    SELECT expires_at FROM session_delete_batches WHERE undo_token=$undo_token
                    """;
                Add(lookup, "$undo_token", normalizedToken);
                var rawExpiry = await lookup.ExecuteScalarAsync(token).ConfigureAwait(false);
                if (rawExpiry is null || rawExpiry is DBNull)
                {
                    await PurgeExpiredSessionDeletionsCoreAsync(
                        connection,
                        transaction,
                        ToUnixSeconds(now),
                        token).ConfigureAwait(false);
                    return new SessionDeleteUndoResult(
                        false,
                        false,
                        "Undo token was not found or has already been used.",
                        []);
                }

                var sessionItems = await ReadDeleteBatchItemsCoreAsync(
                    connection,
                    transaction,
                    normalizedToken,
                    token).ConfigureAwait(false);
                var expiresAt = Convert.ToDouble(rawExpiry, CultureInfo.InvariantCulture);
                if (expiresAt <= ToUnixSeconds(now))
                {
                    await PurgeDeleteBatchCoreAsync(
                        connection,
                        transaction,
                        normalizedToken,
                        token).ConfigureAwait(false);
                    return new SessionDeleteUndoResult(
                        false,
                        true,
                        "Undo window expired; the archived sessions were permanently pruned.",
                        []);
                }

                await EnsureRestoredSessionTitlesUniqueAsync(
                    connection,
                    transaction,
                    sessionItems.Select(item => item.Id),
                    token).ConfigureAwait(false);

                await using (var restore = connection.CreateCommand())
                {
                    restore.Transaction = transaction;
                    restore.CommandText = """
                        UPDATE sessions SET archived=0
                        WHERE id IN (
                            SELECT session_id FROM session_delete_items WHERE undo_token=$undo_token
                        )
                        """;
                    Add(restore, "$undo_token", normalizedToken);
                    await restore.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }

                await DeleteBatchCoreAsync(
                    connection,
                    transaction,
                    normalizedToken,
                    token).ConfigureAwait(false);
                return new SessionDeleteUndoResult(
                    true,
                    false,
                    "Archived sessions restored.",
                    sessionItems.Select(item => item.Id).Order(StringComparer.Ordinal).ToArray());
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<SessionDeletePruneResult> PruneExpiredSessionDeletionsAsync(
        DateTimeOffset? nowUtc = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfReadOnly();
        var now = (nowUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();
        return await ExecuteWriteAsync(
            (connection, transaction, token) => PurgeExpiredSessionDeletionsCoreAsync(
                connection,
                transaction,
                ToUnixSeconds(now),
                token),
            cancellationToken).ConfigureAwait(false);
    }

    public Task<bool> RestoreArchivedSessionAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ThrowIfReadOnly();
        return ExecuteWriteAsync(
            async (connection, transaction, token) =>
            {
                await EnsureRestoredSessionTitlesUniqueAsync(
                    connection,
                    transaction,
                    [sessionId],
                    token).ConfigureAwait(false);

                await using var restore = connection.CreateCommand();
                restore.Transaction = transaction;
                restore.CommandText = "UPDATE sessions SET archived=0 WHERE id=$id AND archived<>0";
                Add(restore, "$id", sessionId);
                var changed = await restore.ExecuteNonQueryAsync(token).ConfigureAwait(false) == 1;
                if (!changed)
                {
                    return false;
                }

                await RemoveSessionFromDeleteBatchCoreAsync(
                    connection,
                    transaction,
                    sessionId,
                    token).ConfigureAwait(false);
                return true;
            },
            cancellationToken);
    }

    public Task<bool> PermanentlyDeleteArchivedSessionAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ThrowIfReadOnly();
        return ExecuteWriteAsync(
            async (connection, transaction, token) =>
            {
                await using var check = connection.CreateCommand();
                check.Transaction = transaction;
                check.CommandText = "SELECT archived FROM sessions WHERE id=$id";
                Add(check, "$id", sessionId);
                var archived = await check.ExecuteScalarAsync(token).ConfigureAwait(false);
                if (archived is null || archived is DBNull
                    || Convert.ToInt64(archived, CultureInfo.InvariantCulture) == 0)
                {
                    return false;
                }

                await RemoveSessionFromDeleteBatchCoreAsync(
                    connection,
                    transaction,
                    sessionId,
                    token).ConfigureAwait(false);
                return await HardDeleteSessionCoreAsync(
                    connection,
                    transaction,
                    sessionId,
                    token).ConfigureAwait(false);
            },
            cancellationToken);
    }

    private static async Task RemoveSessionFromDeleteBatchCoreAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sessionId,
        CancellationToken cancellationToken)
    {
        await using (var removeItem = connection.CreateCommand())
        {
            removeItem.Transaction = transaction;
            removeItem.CommandText = "DELETE FROM session_delete_items WHERE session_id=$id";
            Add(removeItem, "$id", sessionId);
            await removeItem.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using var removeEmptyBatches = connection.CreateCommand();
        removeEmptyBatches.Transaction = transaction;
        removeEmptyBatches.CommandText = """
            DELETE FROM session_delete_batches
            WHERE NOT EXISTS (
                SELECT 1 FROM session_delete_items
                WHERE session_delete_items.undo_token=session_delete_batches.undo_token
            )
            """;
        await removeEmptyBatches.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task EnsureRestoredSessionTitlesUniqueAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IEnumerable<string> sessionIds,
        CancellationToken cancellationToken)
    {
        var restoreIds = sessionIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (restoreIds.Length == 0)
        {
            return;
        }

        var activeTitles = new HashSet<string>(StringComparer.Ordinal);
        await using (var readActive = connection.CreateCommand())
        {
            readActive.Transaction = transaction;
            readActive.CommandText = """
                SELECT title FROM sessions
                WHERE archived=0 AND title IS NOT NULL
                """;
            await using var reader = await readActive.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                activeTitles.Add(reader.GetString(0));
            }
        }

        foreach (var sessionId in restoreIds)
        {
            string? title;
            await using (var readTitle = connection.CreateCommand())
            {
                readTitle.Transaction = transaction;
                readTitle.CommandText = """
                    SELECT title FROM sessions
                    WHERE id=$id AND archived<>0
                    """;
                Add(readTitle, "$id", sessionId);
                var value = await readTitle.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                title = value is null or DBNull ? null : Convert.ToString(value, CultureInfo.InvariantCulture);
            }

            if (title is null)
            {
                continue;
            }

            var candidate = title;
            if (activeTitles.Contains(candidate))
            {
                var baseTitle = string.IsNullOrWhiteSpace(title) ? "Restored session" : title;
                candidate = baseTitle;
                for (var suffix = 2; activeTitles.Contains(candidate); suffix++)
                {
                    candidate = $"{baseTitle} ({suffix})";
                }

                await using var rename = connection.CreateCommand();
                rename.Transaction = transaction;
                rename.CommandText = "UPDATE sessions SET title=$title WHERE id=$id AND archived<>0";
                Add(rename, "$title", candidate);
                Add(rename, "$id", sessionId);
                await rename.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            activeTitles.Add(candidate);
        }
    }

    private static async Task<IReadOnlyList<SoftDeleteTreeItem>> ReadSoftDeleteTreeCoreAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string rootId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            WITH RECURSIVE delete_tree(id) AS (
                SELECT id FROM sessions WHERE id=$id
                UNION
                SELECT child.id FROM sessions child
                JOIN delete_tree parent ON child.parent_session_id=parent.id
                WHERE json_extract(
                    CASE WHEN json_valid(child.model_config) THEN child.model_config ELSE '{}' END,
                    '$._delegate_from') IS NOT NULL
            )
            SELECT sessions.id, sessions.archived
            FROM sessions JOIN delete_tree ON sessions.id=delete_tree.id
            ORDER BY sessions.id
            """;
        Add(command, "$id", rootId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var result = new List<SoftDeleteTreeItem>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(new SoftDeleteTreeItem(reader.GetString(0), reader.GetInt64(1) != 0));
        }

        return result;
    }

    private static async Task<IReadOnlyList<DeleteBatchItem>> ReadDeleteBatchItemsCoreAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string undoToken,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT session_id, is_root FROM session_delete_items
            WHERE undo_token=$undo_token ORDER BY session_id
            """;
        Add(command, "$undo_token", undoToken);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var result = new List<DeleteBatchItem>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(new DeleteBatchItem(reader.GetString(0), reader.GetInt64(1) != 0));
        }

        return result;
    }

    private static async Task<SessionDeletePruneResult> PurgeExpiredSessionDeletionsCoreAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        double now,
        CancellationToken cancellationToken)
    {
        var tokens = new List<string>();
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                SELECT undo_token FROM session_delete_batches
                WHERE expires_at <= $now ORDER BY expires_at, undo_token
                """;
            Add(command, "$now", now);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                tokens.Add(reader.GetString(0));
            }
        }

        var sessions = 0;
        foreach (var token in tokens)
        {
            sessions += await PurgeDeleteBatchCoreAsync(
                connection,
                transaction,
                token,
                cancellationToken).ConfigureAwait(false);
        }

        return new SessionDeletePruneResult(tokens.Count, sessions);
    }

    private static async Task<int> PurgeDeleteBatchCoreAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string undoToken,
        CancellationToken cancellationToken)
    {
        var items = await ReadDeleteBatchItemsCoreAsync(
            connection,
            transaction,
            undoToken,
            cancellationToken).ConfigureAwait(false);
        foreach (var root in items.Where(item => item.IsRoot).OrderBy(item => item.Id, StringComparer.Ordinal))
        {
            await HardDeleteSessionCoreAsync(
                connection,
                transaction,
                root.Id,
                cancellationToken).ConfigureAwait(false);
        }

        await DeleteBatchCoreAsync(connection, transaction, undoToken, cancellationToken)
            .ConfigureAwait(false);
        return items.Count;
    }

    private static async Task DeleteBatchCoreAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string undoToken,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM session_delete_batches WHERE undo_token=$undo_token";
        Add(command, "$undo_token", undoToken);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> HardDeleteSessionCoreAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sessionId,
        CancellationToken cancellationToken)
    {
        await using var exists = connection.CreateCommand();
        exists.Transaction = transaction;
        exists.CommandText = "SELECT COUNT(*) FROM sessions WHERE id=$id";
        Add(exists, "$id", sessionId);
        if (Convert.ToInt64(
                await exists.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                CultureInfo.InvariantCulture) == 0)
        {
            return false;
        }

        const string delegateTree = """
            WITH RECURSIVE delegate_tree(id) AS (
                SELECT id FROM sessions
                WHERE parent_session_id=$id
                  AND json_extract(
                      CASE WHEN json_valid(model_config) THEN model_config ELSE '{}' END,
                      '$._delegate_from') IS NOT NULL
                UNION ALL
                SELECT child.id FROM sessions child
                JOIN delegate_tree parent ON child.parent_session_id=parent.id
                WHERE json_extract(
                    CASE WHEN json_valid(child.model_config) THEN child.model_config ELSE '{}' END,
                    '$._delegate_from') IS NOT NULL
            )
            """;

        await using (var orphan = connection.CreateCommand())
        {
            orphan.Transaction = transaction;
            orphan.CommandText = delegateTree + """
                UPDATE sessions SET parent_session_id=NULL
                WHERE (parent_session_id=$id
                       OR parent_session_id IN (SELECT id FROM delegate_tree))
                  AND id NOT IN (SELECT id FROM delegate_tree);
                """;
            Add(orphan, "$id", sessionId);
            await orphan.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var childMessages = connection.CreateCommand())
        {
            childMessages.Transaction = transaction;
            childMessages.CommandText = delegateTree + """
                DELETE FROM messages
                WHERE session_id IN (SELECT id FROM delegate_tree);
                """;
            Add(childMessages, "$id", sessionId);
            await childMessages.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var children = connection.CreateCommand())
        {
            children.Transaction = transaction;
            children.CommandText = delegateTree + """
                DELETE FROM sessions WHERE id IN (SELECT id FROM delegate_tree);
                """;
            Add(children, "$id", sessionId);
            await children.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                DELETE FROM messages WHERE session_id=$id;
                DELETE FROM sessions WHERE id=$id;
                """;
            Add(command, "$id", sessionId);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    private sealed record SoftDeleteTreeItem(string Id, bool Archived);

    private sealed record DeleteBatchItem(string Id, bool IsRoot);

    public Task<SessionForkStatus> ForkSessionAsync(
        SessionForkCreate fork,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fork);
        ArgumentException.ThrowIfNullOrWhiteSpace(fork.SourceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(fork.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(fork.Source);
        ThrowIfReadOnly();
        var snapshotEventKey = SemanticTranscriptEventKey.Create(
            SemanticTranscriptEventKind.TranscriptSnapshotCommitted,
            "fork:" + fork.SourceId + ":" + Guid.NewGuid().ToString("N"));

        return ExecuteWriteAsync(
            async (connection, transaction, token) =>
            {
                await using (var sourceExists = connection.CreateCommand())
                {
                    sourceExists.Transaction = transaction;
                    sourceExists.CommandText = "SELECT COUNT(*) FROM sessions WHERE id=$id";
                    Add(sourceExists, "$id", fork.SourceId);
                    if (Convert.ToInt64(
                            await sourceExists.ExecuteScalarAsync(token),
                            CultureInfo.InvariantCulture) == 0)
                    {
                        return SessionForkStatus.SourceNotFound;
                    }
                }

                await using (var targetExists = connection.CreateCommand())
                {
                    targetExists.Transaction = transaction;
                    targetExists.CommandText = "SELECT COUNT(*) FROM sessions WHERE id=$id";
                    Add(targetExists, "$id", fork.Id);
                    if (Convert.ToInt64(
                            await targetExists.ExecuteScalarAsync(token),
                            CultureInfo.InvariantCulture) != 0)
                    {
                        return SessionForkStatus.TargetExists;
                    }
                }

                await using (var endParent = connection.CreateCommand())
                {
                    endParent.Transaction = transaction;
                    endParent.CommandText = """
                        UPDATE sessions SET ended_at=$ended_at, end_reason='branched'
                        WHERE id=$id AND ended_at IS NULL
                        """;
                    Add(endParent, "$ended_at", UnixTimeNow());
                    Add(endParent, "$id", fork.SourceId);
                    await endParent.ExecuteNonQueryAsync(token);
                }

                await using (var child = connection.CreateCommand())
                {
                    child.Transaction = transaction;
                    child.CommandText = """
                        INSERT INTO sessions (
                            id, source, model, model_config, system_prompt,
                            parent_session_id, cwd, git_branch, git_repo_root, started_at, title, profile_name, project_id
                        )
                        SELECT
                            $id, $source, model, $model_config, system_prompt,
                            id, cwd, git_branch, git_repo_root, $started_at, $title, profile_name, project_id
                        FROM sessions WHERE id=$source_id
                        """;
                    Add(child, "$id", fork.Id);
                    Add(child, "$source", fork.Source);
                    Add(child, "$model_config", fork.ModelConfig);
                    Add(child, "$started_at", fork.StartedAt ?? UnixTimeNow());
                    Add(child, "$title", fork.Title);
                    Add(child, "$source_id", fork.SourceId);
                    await child.ExecuteNonQueryAsync(token);
                }

                await using (var transcript = connection.CreateCommand())
                {
                    transcript.Transaction = transaction;
                    transcript.CommandText = """
                        INSERT INTO messages (
                            session_id, role, content, tool_call_id, tool_calls, tool_name,
                            effect_disposition, timestamp, token_count, finish_reason,
                            reasoning, reasoning_content, reasoning_details, codex_reasoning_items,
                            codex_message_items, platform_message_id, observed, active, compacted,
                            api_content
                        )
                        SELECT
                            $id, role, content, tool_call_id, tool_calls, tool_name,
                            effect_disposition, timestamp, token_count, finish_reason,
                            reasoning, reasoning_content, reasoning_details, codex_reasoning_items,
                            codex_message_items, platform_message_id, observed, active, compacted,
                            api_content
                        FROM messages
                        WHERE session_id=$source_id AND active=1
                        ORDER BY id ASC
                        """;
                    Add(transcript, "$id", fork.Id);
                    Add(transcript, "$source_id", fork.SourceId);
                    await transcript.ExecuteNonQueryAsync(token);
                }

                await RecountSessionCoreAsync(connection, transaction, fork.Id, token);
                await InsertTranscriptEventCoreAsync(
                    connection,
                    transaction,
                    new SemanticTranscriptEventDraft
                    {
                        SessionId = fork.Id,
                        EventKey = snapshotEventKey,
                        Kind = SemanticTranscriptEventKind.TranscriptSnapshotCommitted,
                        Payload = new JsonObject
                        {
                            ["reason"] = "fork",
                            ["source_session_id"] = fork.SourceId,
                            ["projection"] = "active_messages",
                        },
                    },
                    token).ConfigureAwait(false);
                return SessionForkStatus.Created;
            },
            cancellationToken);
    }

    public async Task<long> AppendMessageAsync(
        MessageDraft message,
        CancellationToken cancellationToken = default)
    {
        var prepared = PrepareMessageAppend(message);
        ThrowIfReadOnly();
        var ids = await AppendMessagesCoreAsync(
                [prepared],
                cancellationToken)
            .ConfigureAwait(false);
        return ids[0];
    }

    public Task<CommittedAssistantMessageAppendResult> AppendCommittedAssistantMessageAsync(
        MessageDraft message,
        string turnId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentException.ThrowIfNullOrWhiteSpace(turnId);
        if (!string.Equals(message.Role, "assistant", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                "A committed assistant message must use the assistant role.",
                nameof(message));
        }
        if (string.IsNullOrWhiteSpace(message.PlatformMessageId))
        {
            throw new ArgumentException(
                "A committed assistant message requires a stable platform message id.",
                nameof(message));
        }
        if (!message.PlatformMessageId.Trim().StartsWith(
                "proactive-",
                StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "Committed assistant idempotency is reserved for proactive delivery ids.",
                nameof(message));
        }

        var normalizedTurnId = turnId.Trim();
        var prepared = PrepareMessageAppend(message with
        {
            PlatformMessageId = message.PlatformMessageId.Trim(),
        });
        ThrowIfReadOnly();
        return ExecuteWriteAsync(
            async (connection, transaction, token) =>
            {
                long? insertedMessageId;
                await using (var insertMessage = connection.CreateCommand())
                {
                    insertMessage.Transaction = transaction;
                    insertMessage.CommandText = """
                        INSERT INTO messages (
                            session_id, role, content, tool_call_id, tool_calls, tool_name,
                            effect_disposition, timestamp, token_count, finish_reason,
                            reasoning, reasoning_content, reasoning_details, codex_reasoning_items,
                            codex_message_items, platform_message_id, observed, active, compacted,
                            api_content
                        ) VALUES (
                            $session_id, $role, $content, $tool_call_id, $tool_calls, $tool_name,
                            $effect_disposition, $timestamp, $token_count, $finish_reason,
                            $reasoning, $reasoning_content, $reasoning_details, $codex_reasoning_items,
                            $codex_message_items, $platform_message_id, $observed, $active, $compacted,
                            $api_content
                        )
                        ON CONFLICT(session_id, platform_message_id)
                            WHERE platform_message_id GLOB 'proactive-*'
                        DO NOTHING
                        RETURNING id
                        """;
                    BindMessage(insertMessage, prepared.Message);
                    var scalar = await insertMessage.ExecuteScalarAsync(token).ConfigureAwait(false);
                    insertedMessageId = scalar is null or DBNull
                        ? null
                        : Convert.ToInt64(scalar, CultureInfo.InvariantCulture);
                }

                if (insertedMessageId is null)
                {
                    await using var existingMessage = connection.CreateCommand();
                    existingMessage.Transaction = transaction;
                    existingMessage.CommandText = """
                        SELECT id FROM messages
                        WHERE session_id=$session_id
                          AND platform_message_id=$platform_message_id
                        LIMIT 1
                        """;
                    Add(existingMessage, "$session_id", prepared.Message.SessionId);
                    Add(existingMessage, "$platform_message_id", prepared.Message.PlatformMessageId);
                    var existing = await existingMessage.ExecuteScalarAsync(token)
                        .ConfigureAwait(false);
                    if (existing is null or DBNull)
                    {
                        throw new InvalidOperationException(
                            "The committed assistant idempotency conflict could not be reconciled.");
                    }
                    return new CommittedAssistantMessageAppendResult(
                        Convert.ToInt64(existing, CultureInfo.InvariantCulture),
                        Inserted: false);
                }

                var messageId = insertedMessageId.Value;
                var eventKey = SemanticTranscriptEventKey.Create(
                    SemanticTranscriptEventKind.AssistantMessageCommitted,
                    normalizedTurnId);
                await using (var insertEvent = connection.CreateCommand())
                {
                    insertEvent.Transaction = transaction;
                    insertEvent.CommandText = """
                        INSERT INTO transcript_events (
                            session_id, event_key, event_kind, turn_id, block_id, tool_call_id,
                            message_row_id, parent_message_row_id, payload_json, timestamp
                        ) VALUES (
                            $session_id, $event_key, $event_kind, $turn_id, NULL, NULL,
                            $message_row_id, NULL, $payload_json, $timestamp
                        )
                        ON CONFLICT(session_id, event_key) DO NOTHING
                        """;
                    Add(insertEvent, "$session_id", prepared.Message.SessionId);
                    Add(insertEvent, "$event_key", eventKey);
                    Add(
                        insertEvent,
                        "$event_kind",
                        SemanticTranscriptEventKind.AssistantMessageCommitted.ToWireName());
                    Add(insertEvent, "$turn_id", normalizedTurnId);
                    Add(insertEvent, "$message_row_id", messageId);
                    Add(
                        insertEvent,
                        "$payload_json",
                        new JsonObject
                        {
                            ["finish_reason"] = prepared.Message.FinishReason ?? "stop",
                            ["completed"] = true,
                            ["interrupted"] = false,
                        }.ToJsonString());
                    Add(insertEvent, "$timestamp", prepared.Message.Timestamp);
                    await insertEvent.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }

                await using var updateCounters = connection.CreateCommand();
                updateCounters.Transaction = transaction;
                updateCounters.CommandText = """
                    UPDATE sessions SET
                        message_count=COALESCE(message_count, 0) + 1,
                        tool_call_count=COALESCE(tool_call_count, 0) + $tool_calls
                    WHERE id=$session_id
                    """;
                Add(updateCounters, "$tool_calls", prepared.ToolCallCount);
                Add(updateCounters, "$session_id", prepared.Message.SessionId);
                await updateCounters.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                return new CommittedAssistantMessageAppendResult(messageId, Inserted: true);
            },
            cancellationToken,
            TranscriptWriteLockPatience);
    }

    internal Task<long> AppendMessageWithTranscriptEventAsync(
        MessageDraft message,
        Func<long, SemanticTranscriptEventDraft> eventFactory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(eventFactory);
        var prepared = PrepareMessageAppend(message);
        ThrowIfReadOnly();
        return ExecuteWriteAsync(
            async (connection, transaction, token) =>
            {
                long messageId;
                await using (var insertMessage = connection.CreateCommand())
                {
                    insertMessage.Transaction = transaction;
                    insertMessage.CommandText = """
                        INSERT INTO messages (
                            session_id, role, content, tool_call_id, tool_calls, tool_name,
                            effect_disposition, timestamp, token_count, finish_reason,
                            reasoning, reasoning_content, reasoning_details, codex_reasoning_items,
                            codex_message_items, platform_message_id, observed, active, compacted,
                            api_content
                        ) VALUES (
                            $session_id, $role, $content, $tool_call_id, $tool_calls, $tool_name,
                            $effect_disposition, $timestamp, $token_count, $finish_reason,
                            $reasoning, $reasoning_content, $reasoning_details, $codex_reasoning_items,
                            $codex_message_items, $platform_message_id, $observed, $active, $compacted,
                            $api_content
                        );
                        SELECT last_insert_rowid();
                        """;
                    BindMessage(insertMessage, prepared.Message);
                    messageId = Convert.ToInt64(
                        await insertMessage.ExecuteScalarAsync(token).ConfigureAwait(false),
                        CultureInfo.InvariantCulture);
                }

                var transcriptEvent = eventFactory(messageId)
                    ?? throw new InvalidOperationException(
                        "The semantic transcript event factory returned null.");
                if (!string.Equals(
                        transcriptEvent.SessionId,
                        prepared.Message.SessionId,
                        StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        "A message and its semantic transcript event must target the same session.");
                }

                await using (var insertEvent = connection.CreateCommand())
                {
                    insertEvent.Transaction = transaction;
                    insertEvent.CommandText = """
                        INSERT INTO transcript_events (
                            session_id, event_key, event_kind, turn_id, block_id, tool_call_id,
                            message_row_id, parent_message_row_id, payload_json, timestamp
                        ) VALUES (
                            $session_id, $event_key, $event_kind, $turn_id, $block_id, $tool_call_id,
                            $message_row_id, $parent_message_row_id, $payload_json, $timestamp
                        )
                        ON CONFLICT(session_id, event_key) DO NOTHING
                        """;
                    Add(insertEvent, "$session_id", transcriptEvent.SessionId);
                    Add(insertEvent, "$event_key", transcriptEvent.EventKey);
                    Add(insertEvent, "$event_kind", transcriptEvent.Kind.ToWireName());
                    Add(insertEvent, "$turn_id", transcriptEvent.TurnId);
                    Add(insertEvent, "$block_id", transcriptEvent.BlockId);
                    Add(insertEvent, "$tool_call_id", transcriptEvent.ToolCallId);
                    Add(insertEvent, "$message_row_id", transcriptEvent.MessageRowId ?? messageId);
                    Add(insertEvent, "$parent_message_row_id", transcriptEvent.ParentMessageRowId);
                    Add(insertEvent, "$payload_json", transcriptEvent.Payload?.ToJsonString());
                    Add(insertEvent, "$timestamp", transcriptEvent.Timestamp ?? prepared.Message.Timestamp);
                    await insertEvent.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }

                await using var updateCounters = connection.CreateCommand();
                updateCounters.Transaction = transaction;
                updateCounters.CommandText = """
                    UPDATE sessions SET
                        message_count=COALESCE(message_count, 0) + 1,
                        tool_call_count=COALESCE(tool_call_count, 0) + $tool_calls
                    WHERE id=$session_id
                    """;
                Add(updateCounters, "$tool_calls", prepared.ToolCallCount);
                Add(updateCounters, "$session_id", prepared.Message.SessionId);
                await updateCounters.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                return messageId;
            },
            cancellationToken,
            TranscriptWriteLockPatience);
    }

    public async Task<IReadOnlyList<long>> AppendMessagesAsync(
        IReadOnlyList<MessageDraft> messages,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (messages.Count == 0)
        {
            return [];
        }

        ThrowIfReadOnly();
        var prepared = new PreparedMessageAppend[messages.Count];
        for (var index = 0; index < messages.Count; index++)
        {
            prepared[index] = PrepareMessageAppend(messages[index]);
        }

        return await AppendMessagesCoreAsync(prepared, cancellationToken).ConfigureAwait(false);
    }

    internal Task<IReadOnlyList<long>> AppendMessagesWithTranscriptEventsAsync(
        IReadOnlyList<MessageDraft> messages,
        Func<IReadOnlyList<long>, IReadOnlyList<SemanticTranscriptEventDraft>> eventFactory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(eventFactory);
        if (messages.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<long>>([]);
        }

        ThrowIfReadOnly();
        var prepared = new PreparedMessageAppend[messages.Count];
        for (var index = 0; index < messages.Count; index++)
        {
            prepared[index] = PrepareMessageAppend(messages[index]);
        }

        return AppendMessagesCoreAsync(prepared, cancellationToken, eventFactory);
    }

    private Task<IReadOnlyList<long>> AppendMessagesCoreAsync(
        IReadOnlyList<PreparedMessageAppend> messages,
        CancellationToken cancellationToken,
        Func<IReadOnlyList<long>, IReadOnlyList<SemanticTranscriptEventDraft>>? eventFactory = null)
    {
        var countersBySession = new Dictionary<string, (long Messages, long ToolCalls)>(
            StringComparer.Ordinal);
        foreach (var prepared in messages)
        {
            countersBySession.TryGetValue(prepared.Message.SessionId, out var counters);
            countersBySession[prepared.Message.SessionId] = (
                counters.Messages + 1,
                counters.ToolCalls + prepared.ToolCallCount);
        }

        return ExecuteWriteAsync<IReadOnlyList<long>>(
            async (connection, transaction, token) =>
            {
                var ids = new List<long>(messages.Count);
                await using (var insert = connection.CreateCommand())
                {
                    insert.Transaction = transaction;
                    insert.CommandText = """
                    INSERT INTO messages (
                        session_id, role, content, tool_call_id, tool_calls, tool_name,
                        effect_disposition, timestamp, token_count, finish_reason,
                        reasoning, reasoning_content, reasoning_details, codex_reasoning_items,
                        codex_message_items, platform_message_id, observed, active, compacted,
                        api_content
                    ) VALUES (
                        $session_id, $role, $content, $tool_call_id, $tool_calls, $tool_name,
                        $effect_disposition, $timestamp, $token_count, $finish_reason,
                        $reasoning, $reasoning_content, $reasoning_details, $codex_reasoning_items,
                        $codex_message_items, $platform_message_id, $observed, $active, $compacted,
                        $api_content
                    );
                    SELECT last_insert_rowid();
                    """;
                    foreach (var prepared in messages)
                    {
                        insert.Parameters.Clear();
                        BindMessage(insert, prepared.Message);
                        ids.Add(Convert.ToInt64(
                            await insert.ExecuteScalarAsync(token).ConfigureAwait(false),
                            CultureInfo.InvariantCulture));
                    }
                }

                if (eventFactory is not null)
                {
                    var transcriptEvents = eventFactory(ids)
                        ?? throw new InvalidOperationException(
                            "The semantic transcript event factory returned null.");
                    var messageSessions = messages
                        .Select(item => item.Message.SessionId)
                        .ToHashSet(StringComparer.Ordinal);
                    await using var insertEvent = connection.CreateCommand();
                    insertEvent.Transaction = transaction;
                    insertEvent.CommandText = """
                        INSERT INTO transcript_events (
                            session_id, event_key, event_kind, turn_id, block_id, tool_call_id,
                            message_row_id, parent_message_row_id, payload_json, timestamp
                        ) VALUES (
                            $session_id, $event_key, $event_kind, $turn_id, $block_id, $tool_call_id,
                            $message_row_id, $parent_message_row_id, $payload_json, $timestamp
                        )
                        ON CONFLICT(session_id, event_key) DO NOTHING
                        """;
                    foreach (var transcriptEvent in transcriptEvents)
                    {
                        ArgumentNullException.ThrowIfNull(transcriptEvent);
                        if (!messageSessions.Contains(transcriptEvent.SessionId))
                        {
                            throw new InvalidOperationException(
                                "A semantic transcript event must target one of its message sessions.");
                        }
                        if (string.IsNullOrWhiteSpace(transcriptEvent.EventKey)
                            || transcriptEvent.EventKey.Length > 1_024
                            || !Enum.IsDefined(transcriptEvent.Kind))
                        {
                            throw new InvalidOperationException(
                                "The semantic transcript event is invalid.");
                        }

                        insertEvent.Parameters.Clear();
                        Add(insertEvent, "$session_id", transcriptEvent.SessionId);
                        Add(insertEvent, "$event_key", transcriptEvent.EventKey);
                        Add(insertEvent, "$event_kind", transcriptEvent.Kind.ToWireName());
                        Add(insertEvent, "$turn_id", transcriptEvent.TurnId);
                        Add(insertEvent, "$block_id", transcriptEvent.BlockId);
                        Add(insertEvent, "$tool_call_id", transcriptEvent.ToolCallId);
                        Add(insertEvent, "$message_row_id", transcriptEvent.MessageRowId);
                        Add(insertEvent, "$parent_message_row_id", transcriptEvent.ParentMessageRowId);
                        Add(insertEvent, "$payload_json", transcriptEvent.Payload?.ToJsonString());
                        Add(insertEvent, "$timestamp", transcriptEvent.Timestamp ?? UnixTimeNow());
                        await insertEvent.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                    }
                }

                await using var updateCounters = connection.CreateCommand();
                updateCounters.Transaction = transaction;
                updateCounters.CommandText = """
                    UPDATE sessions SET
                        message_count=COALESCE(message_count, 0) + $message_count,
                        tool_call_count=COALESCE(tool_call_count, 0) + $tool_calls
                    WHERE id=$session_id
                    """;
                foreach (var (sessionId, counters) in countersBySession)
                {
                    updateCounters.Parameters.Clear();
                    Add(updateCounters, "$message_count", counters.Messages);
                    Add(updateCounters, "$tool_calls", counters.ToolCalls);
                    Add(updateCounters, "$session_id", sessionId);
                    await updateCounters.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }

                return ids;
            },
            cancellationToken,
            TranscriptWriteLockPatience);
    }

    public Task<long> AppendTranscriptEventAsync(
        SemanticTranscriptEventDraft transcriptEvent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transcriptEvent);
        ArgumentException.ThrowIfNullOrWhiteSpace(transcriptEvent.SessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(transcriptEvent.EventKey);
        if (transcriptEvent.EventKey.Length > 1_024)
        {
            throw new ArgumentOutOfRangeException(
                nameof(transcriptEvent),
                "A semantic transcript event key cannot exceed 1024 characters.");
        }
        if (!Enum.IsDefined(transcriptEvent.Kind))
        {
            throw new ArgumentOutOfRangeException(nameof(transcriptEvent));
        }

        var payloadJson = transcriptEvent.Payload?.ToJsonString();
        ThrowIfReadOnly();
        return ExecuteWriteAsync(
            async (connection, transaction, token) =>
            {
                await using (var insert = connection.CreateCommand())
                {
                    insert.Transaction = transaction;
                    insert.CommandText = """
                        INSERT INTO transcript_events (
                            session_id, event_key, event_kind, turn_id, block_id, tool_call_id,
                            message_row_id, parent_message_row_id, payload_json, timestamp
                        ) VALUES (
                            $session_id, $event_key, $event_kind, $turn_id, $block_id, $tool_call_id,
                            $message_row_id, $parent_message_row_id, $payload_json, $timestamp
                        )
                        ON CONFLICT(session_id, event_key) DO NOTHING
                        """;
                    Add(insert, "$session_id", transcriptEvent.SessionId);
                    Add(insert, "$event_key", transcriptEvent.EventKey);
                    Add(insert, "$event_kind", transcriptEvent.Kind.ToWireName());
                    Add(insert, "$turn_id", transcriptEvent.TurnId);
                    Add(insert, "$block_id", transcriptEvent.BlockId);
                    Add(insert, "$tool_call_id", transcriptEvent.ToolCallId);
                    Add(insert, "$message_row_id", transcriptEvent.MessageRowId);
                    Add(insert, "$parent_message_row_id", transcriptEvent.ParentMessageRowId);
                    Add(insert, "$payload_json", payloadJson);
                    Add(insert, "$timestamp", transcriptEvent.Timestamp ?? UnixTimeNow());
                    await insert.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }

                await using var select = connection.CreateCommand();
                select.Transaction = transaction;
                select.CommandText = """
                    SELECT id FROM transcript_events
                    WHERE session_id=$session_id AND event_key=$event_key
                    """;
                Add(select, "$session_id", transcriptEvent.SessionId);
                Add(select, "$event_key", transcriptEvent.EventKey);
                return Convert.ToInt64(
                    await select.ExecuteScalarAsync(token).ConfigureAwait(false),
                    CultureInfo.InvariantCulture);
            },
            cancellationToken,
            TranscriptWriteLockPatience);
    }

    public async Task<IReadOnlyList<SemanticTranscriptEventRecord>> GetTranscriptEventsAsync(
        string sessionId,
        long? afterEventId = null,
        int maximum = 2_000,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (afterEventId is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(afterEventId));
        }
        if (maximum is < 1 or > 10_000)
        {
            throw new ArgumentOutOfRangeException(nameof(maximum));
        }

        return await ExecuteReadAsync<IReadOnlyList<SemanticTranscriptEventRecord>>(
                async (connection, token) =>
                {
                    await using var command = connection.CreateCommand();
                    command.CommandText = """
                        SELECT id, session_id, event_key, event_kind, turn_id, block_id,
                               tool_call_id, message_row_id, parent_message_row_id,
                               payload_json, timestamp
                        FROM transcript_events
                        WHERE session_id=$session_id AND id>$after_id
                        ORDER BY id
                        LIMIT $maximum
                        """;
                    Add(command, "$session_id", sessionId);
                    Add(command, "$after_id", afterEventId ?? 0);
                    Add(command, "$maximum", maximum);
                    await using var reader = await command.ExecuteReaderAsync(token)
                        .ConfigureAwait(false);
                    var events = new List<SemanticTranscriptEventRecord>();
                    while (await reader.ReadAsync(token).ConfigureAwait(false))
                    {
                        var eventKind = reader.GetString(reader.GetOrdinal("event_kind"));
                        if (!SemanticTranscriptEventKinds.TryParse(eventKind, out var parsedKind))
                        {
                            continue;
                        }
                        events.Add(new SemanticTranscriptEventRecord(
                            reader.GetInt64(reader.GetOrdinal("id")),
                            reader.GetString(reader.GetOrdinal("session_id")),
                            reader.GetString(reader.GetOrdinal("event_key")),
                            parsedKind,
                            NullableString(reader, "turn_id"),
                            NullableString(reader, "block_id"),
                            NullableString(reader, "tool_call_id"),
                            NullableInt64(reader, "message_row_id"),
                            NullableInt64(reader, "parent_message_row_id"),
                            ParseTranscriptEventPayload(NullableString(reader, "payload_json")),
                            reader.GetDouble(reader.GetOrdinal("timestamp"))));
                    }

                    return events;
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    public Task<IReadOnlyList<RecoveredToolEffect>> RecoverUnfinishedToolEffectsAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ThrowIfReadOnly();
        return ExecuteWriteAsync<IReadOnlyList<RecoveredToolEffect>>(
            async (connection, transaction, token) =>
            {
                var intents = new List<(string TurnId, string ToolCallId, long ParentRow, string ToolName)>();
                await using (var select = connection.CreateCommand())
                {
                    select.Transaction = transaction;
                    select.CommandText = """
                        SELECT e.turn_id, e.tool_call_id, e.parent_message_row_id, e.payload_json
                        FROM transcript_events e
                        JOIN messages parent
                          ON parent.id=e.parent_message_row_id
                         AND parent.session_id=e.session_id
                         AND parent.active=1
                        WHERE e.session_id=$session_id
                          AND e.event_kind=$intent_kind
                          AND e.turn_id IS NOT NULL
                          AND e.tool_call_id IS NOT NULL
                          AND e.parent_message_row_id IS NOT NULL
                          AND NOT EXISTS (
                              SELECT 1 FROM transcript_events result
                              WHERE result.session_id=e.session_id
                                AND result.event_kind=$result_kind
                                AND result.turn_id=e.turn_id
                                AND result.tool_call_id=e.tool_call_id
                                AND result.parent_message_row_id=e.parent_message_row_id
                          )
                        ORDER BY e.id
                        """;
                    Add(select, "$session_id", sessionId);
                    Add(select, "$intent_kind", SemanticTranscriptEventKind.ToolIntentCommitted.ToWireName());
                    Add(select, "$result_kind", SemanticTranscriptEventKind.ToolResultCommitted.ToWireName());
                    await using var reader = await select.ExecuteReaderAsync(token)
                        .ConfigureAwait(false);
                    while (await reader.ReadAsync(token).ConfigureAwait(false))
                    {
                        var payload = ParseTranscriptEventPayload(NullableString(reader, "payload_json"));
                        var toolName = payload?["name"] is JsonValue nameValue
                                       && nameValue.TryGetValue<string>(out var parsedName)
                            ? parsedName
                            : "tool";
                        intents.Add((
                            RequiredString(reader, "turn_id"),
                            RequiredString(reader, "tool_call_id"),
                            RequiredInt64(reader, "parent_message_row_id"),
                            toolName));
                    }
                }

                var recovered = new List<RecoveredToolEffect>(intents.Count);
                foreach (var intent in intents)
                {
                    long? toolMessageRowId = null;
                    string? content = null;
                    string? disposition = null;
                    await using (var existing = connection.CreateCommand())
                    {
                        existing.Transaction = transaction;
                        existing.CommandText = """
                            SELECT id, content, effect_disposition
                            FROM messages
                            WHERE session_id=$session_id
                              AND role='tool'
                              AND tool_call_id=$tool_call_id
                              AND id>$parent_message_row_id
                              AND id < COALESCE((
                                  SELECT MIN(boundary.id)
                                  FROM messages boundary
                                  WHERE boundary.session_id=$session_id
                                    AND boundary.id>$parent_message_row_id
                                    AND boundary.role<>'tool'
                              ), 9223372036854775807)
                            ORDER BY id
                            LIMIT 1
                            """;
                        Add(existing, "$session_id", sessionId);
                        Add(existing, "$tool_call_id", intent.ToolCallId);
                        Add(existing, "$parent_message_row_id", intent.ParentRow);
                        await using var reader = await existing.ExecuteReaderAsync(token)
                            .ConfigureAwait(false);
                        if (await reader.ReadAsync(token).ConfigureAwait(false))
                        {
                            toolMessageRowId = RequiredInt64(reader, "id");
                            content = NullableString(reader, "content");
                            disposition = NullableString(reader, "effect_disposition");
                        }
                    }

                    var outcomeUnknown = toolMessageRowId is null;
                    if (outcomeUnknown)
                    {
                        var unknown = new JsonObject
                        {
                            ["error"] = "The previous process ended after this tool started; its external outcome is unknown.",
                            ["error_type"] = "tool_outcome_unknown",
                            ["tool"] = intent.ToolName,
                            ["retry_allowed"] = false,
                        };
                        content = unknown.ToJsonString();
                        await using (var insertMessage = connection.CreateCommand())
                        {
                            insertMessage.Transaction = transaction;
                            insertMessage.CommandText = """
                                INSERT INTO messages (
                                    session_id, role, content, tool_call_id, tool_name,
                                    effect_disposition, timestamp, observed, active, compacted
                                ) VALUES (
                                    $session_id, 'tool', $content, $tool_call_id, $tool_name,
                                    'unknown', $timestamp, 0, 1, 0
                                );
                                SELECT last_insert_rowid();
                                """;
                            Add(insertMessage, "$session_id", sessionId);
                            Add(insertMessage, "$content", content);
                            Add(insertMessage, "$tool_call_id", intent.ToolCallId);
                            Add(insertMessage, "$tool_name", intent.ToolName);
                            Add(insertMessage, "$timestamp", UnixTimeNow());
                            toolMessageRowId = Convert.ToInt64(
                                await insertMessage.ExecuteScalarAsync(token).ConfigureAwait(false),
                                CultureInfo.InvariantCulture);
                        }

                        await using var updateSession = connection.CreateCommand();
                        updateSession.Transaction = transaction;
                        updateSession.CommandText = """
                            UPDATE sessions
                            SET message_count=COALESCE(message_count, 0) + 1
                            WHERE id=$session_id
                            """;
                        Add(updateSession, "$session_id", sessionId);
                        await updateSession.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                        disposition = "unknown";
                    }

                    var payload = new JsonObject
                    {
                        ["message_id"] = intent.TurnId,
                        ["message_row_id"] = toolMessageRowId,
                        ["assistant_message_row_id"] = intent.ParentRow,
                        ["tool_call_id"] = intent.ToolCallId,
                        ["name"] = intent.ToolName,
                        ["result"] = content,
                        ["is_error"] = outcomeUnknown
                                       || string.Equals(disposition, "error", StringComparison.OrdinalIgnoreCase)
                                       || string.Equals(disposition, "unknown", StringComparison.OrdinalIgnoreCase),
                        ["recovered"] = true,
                        ["outcome"] = outcomeUnknown ? "unknown" : "persisted",
                        ["retry_allowed"] = false,
                    };
                    var eventKey = SemanticTranscriptEventKey.CreateTool(
                        SemanticTranscriptEventKind.ToolResultCommitted,
                        intent.TurnId, intent.ToolCallId, intent.ParentRow);
                    await using (var insertEvent = connection.CreateCommand())
                    {
                        insertEvent.Transaction = transaction;
                        insertEvent.CommandText = """
                            INSERT INTO transcript_events (
                                session_id, event_key, event_kind, turn_id, tool_call_id,
                                message_row_id, parent_message_row_id, payload_json, timestamp
                            ) VALUES (
                                $session_id, $event_key, $event_kind, $turn_id, $tool_call_id,
                                $message_row_id, $parent_message_row_id, $payload_json, $timestamp
                            )
                            ON CONFLICT(session_id, event_key) DO NOTHING
                            """;
                        Add(insertEvent, "$session_id", sessionId);
                        Add(insertEvent, "$event_key", eventKey);
                        Add(insertEvent, "$event_kind", SemanticTranscriptEventKind.ToolResultCommitted.ToWireName());
                        Add(insertEvent, "$turn_id", intent.TurnId);
                        Add(insertEvent, "$tool_call_id", intent.ToolCallId);
                        Add(insertEvent, "$message_row_id", toolMessageRowId);
                        Add(insertEvent, "$parent_message_row_id", intent.ParentRow);
                        Add(insertEvent, "$payload_json", payload.ToJsonString());
                        Add(insertEvent, "$timestamp", UnixTimeNow());
                        await insertEvent.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                    }

                    recovered.Add(new RecoveredToolEffect(
                        intent.TurnId,
                        intent.ToolCallId,
                        intent.ToolName,
                        intent.ParentRow,
                        toolMessageRowId!.Value,
                        outcomeUnknown,
                        payload));
                }

                return recovered;
            },
            cancellationToken);
    }

    public Task ArchiveAndCompactAsync(
        string sessionId,
        IReadOnlyList<MessageDraft> compactedMessages,
        long compressionFallbackStreak,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(compactedMessages);
        if (compactedMessages.Count == 0)
        {
            throw new ArgumentException("A compacted transcript cannot be empty.", nameof(compactedMessages));
        }

        foreach (var message in compactedMessages)
        {
            ArgumentNullException.ThrowIfNull(message);
            if (!string.Equals(message.SessionId, sessionId, StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    "Every compacted message must target the session being rewritten.",
                    nameof(compactedMessages));
            }

            ArgumentException.ThrowIfNullOrWhiteSpace(message.Role);
        }

        ThrowIfReadOnly();
        var snapshotEventKey = SemanticTranscriptEventKey.Create(
            SemanticTranscriptEventKind.TranscriptSnapshotCommitted,
            "compression:" + Guid.NewGuid().ToString("N"));
        return ExecuteWriteAsync(
            async (connection, transaction, token) =>
            {
                await using (var archive = connection.CreateCommand())
                {
                    archive.Transaction = transaction;
                    archive.CommandText = """
                        UPDATE messages SET active=0, compacted=1
                        WHERE session_id=$session_id AND active=1
                        """;
                    Add(archive, "$session_id", sessionId);
                    await archive.ExecuteNonQueryAsync(token);
                }

                var toolCalls = 0;
                foreach (var source in compactedMessages)
                {
                    var message = source with { Active = true, Compacted = false };
                    toolCalls += CountToolCalls(message.ToolCalls);
                    await using var insert = connection.CreateCommand();
                    insert.Transaction = transaction;
                    insert.CommandText = """
                        INSERT INTO messages (
                            session_id, role, content, tool_call_id, tool_calls, tool_name,
                            effect_disposition, timestamp, token_count, finish_reason,
                            reasoning, reasoning_content, reasoning_details, codex_reasoning_items,
                            codex_message_items, platform_message_id, observed, active, compacted,
                            api_content
                        ) VALUES (
                            $session_id, $role, $content, $tool_call_id, $tool_calls, $tool_name,
                            $effect_disposition, $timestamp, $token_count, $finish_reason,
                            $reasoning, $reasoning_content, $reasoning_details, $codex_reasoning_items,
                            $codex_message_items, $platform_message_id, $observed, $active, $compacted,
                            $api_content
                        )
                        """;
                    BindMessage(insert, message);
                    await insert.ExecuteNonQueryAsync(token);
                }

                await using var counters = connection.CreateCommand();
                counters.Transaction = transaction;
                counters.CommandText = """
                    UPDATE sessions SET
                        message_count=COALESCE(message_count, 0) + $message_count,
                        tool_call_count=COALESCE(tool_call_count, 0) + $tool_calls,
                        compression_fallback_streak=$compression_fallback_streak
                    WHERE id=$session_id
                    """;
                Add(counters, "$message_count", compactedMessages.Count);
                Add(counters, "$tool_calls", toolCalls);
                Add(counters, "$compression_fallback_streak", Math.Max(0, compressionFallbackStreak));
                Add(counters, "$session_id", sessionId);
                await counters.ExecuteNonQueryAsync(token);
                await InsertTranscriptEventCoreAsync(
                    connection,
                    transaction,
                    new SemanticTranscriptEventDraft
                    {
                        SessionId = sessionId,
                        EventKey = snapshotEventKey,
                        Kind = SemanticTranscriptEventKind.TranscriptSnapshotCommitted,
                        Payload = new JsonObject
                        {
                            ["reason"] = "compression",
                            ["projection"] = "active_messages",
                            ["message_count"] = compactedMessages.Count,
                        },
                    },
                    token).ConfigureAwait(false);
                return true;
            },
            cancellationToken);
    }

    public Task UpdateSystemPromptAsync(
        string sessionId,
        string systemPrompt,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(systemPrompt);
        ThrowIfReadOnly();
        return ExecuteWriteAsync(
            async (connection, transaction, token) =>
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "UPDATE sessions SET system_prompt=$system_prompt WHERE id=$session_id";
                Add(command, "$system_prompt", systemPrompt);
                Add(command, "$session_id", sessionId);
                await command.ExecuteNonQueryAsync(token);
                return true;
            },
            cancellationToken);
    }

    public async Task<IReadOnlyList<MessageRecord>> GetMessagesAsync(
        string sessionId,
        bool includeInactive = false,
        int? limit = null,
        int offset = 0,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (limit is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(limit));
        }

        if (offset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(offset));
        }

        return await ExecuteReadAsync<IReadOnlyList<MessageRecord>>(
                async (connection, token) =>
                {
                    await using var command = connection.CreateCommand();
                    command.CommandText = "SELECT * FROM messages WHERE session_id=$session_id"
                        + (includeInactive ? string.Empty : " AND active=1")
                        + " ORDER BY id";
                    Add(command, "$session_id", sessionId);
                    if (limit is not null || offset > 0)
                    {
                        command.CommandText += " LIMIT $limit OFFSET $offset";
                        Add(command, "$limit", limit ?? -1);
                        Add(command, "$offset", offset);
                    }

                    await using var reader = await command.ExecuteReaderAsync(token)
                        .ConfigureAwait(false);
                    var messages = new List<MessageRecord>();
                    while (await reader.ReadAsync(token).ConfigureAwait(false))
                    {
                        messages.Add(ReadMessage(reader));
                    }

                    return messages;
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<MessageRecord?> GetMessageByPlatformMessageIdAsync(
        string sessionId,
        string platformMessageId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(platformMessageId);
        return await ExecuteReadAsync<MessageRecord?>(
                async (connection, token) =>
                {
                    await using var command = connection.CreateCommand();
                    command.CommandText = """
                        SELECT * FROM messages
                        WHERE session_id=$session_id
                          AND platform_message_id=$platform_message_id
                        ORDER BY id
                        LIMIT 1
                        """;
                    Add(command, "$session_id", sessionId);
                    Add(command, "$platform_message_id", platformMessageId);
                    await using var reader = await command.ExecuteReaderAsync(token)
                        .ConfigureAwait(false);
                    return await reader.ReadAsync(token).ConfigureAwait(false)
                        ? ReadMessage(reader)
                        : null;
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<MessageRecord?> GetLatestToolMessageAsync(
        string sessionId,
        string toolName,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        return await ExecuteReadAsync<MessageRecord?>(
                async (connection, token) =>
                {
                    await using var command = connection.CreateCommand();
                    command.CommandText = """
                        SELECT * FROM messages
                        WHERE session_id=$session_id
                          AND active=1
                          AND role='tool'
                          AND tool_name=$tool_name
                          AND content IS NOT NULL
                          AND instr(content, '"todos"') > 0
                        ORDER BY id DESC
                        LIMIT 1
                        """;
                    Add(command, "$session_id", sessionId);
                    Add(command, "$tool_name", toolName);
                    await using var reader = await command.ExecuteReaderAsync(token)
                        .ConfigureAwait(false);
                    return await reader.ReadAsync(token).ConfigureAwait(false)
                        ? ReadMessage(reader)
                        : null;
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<SessionMessagePage> GetMessagesBeforeAsync(
        string sessionId,
        long? beforeMessageId = null,
        int limit = 200,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (beforeMessageId is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(beforeMessageId));
        }

        if (limit is < 1 or > MaximumMessagePageSize)
        {
            throw new ArgumentOutOfRangeException(
                nameof(limit),
                $"History page size must be between 1 and {MaximumMessagePageSize}.");
        }

        return await ExecuteReadAsync(
                async (connection, token) =>
                {
                    await using var command = connection.CreateCommand();
                    command.CommandText = """
                        SELECT * FROM messages
                        WHERE session_id=$session_id
                          AND active=1
                          AND (
                              effect_disposition IS NULL
                              OR LOWER(effect_disposition) NOT LIKE $internal_prefix
                          )
                        """;
                    if (beforeMessageId is not null)
                    {
                        command.CommandText += " AND id<$before_id";
                        Add(command, "$before_id", beforeMessageId.Value);
                    }

                    command.CommandText += " ORDER BY id DESC LIMIT $window";
                    Add(command, "$session_id", sessionId);
                    Add(command, "$internal_prefix", InternalMessageMetadata.Prefix + "%");
                    Add(command, "$window", limit + 1);

                    await using var reader = await command.ExecuteReaderAsync(token)
                        .ConfigureAwait(false);
                    var descending = new List<MessageRecord>(limit + 1);
                    while (await reader.ReadAsync(token).ConfigureAwait(false))
                    {
                        descending.Add(ReadMessage(reader));
                    }

                    var hasMore = descending.Count > limit;
                    if (hasMore)
                    {
                        descending.RemoveAt(descending.Count - 1);
                    }

                    descending.Reverse();
                    long? nextBeforeMessageId = hasMore && descending.Count > 0
                        ? descending[0].Id
                        : null;
                    return new SessionMessagePage(
                        descending,
                        hasMore,
                        nextBeforeMessageId);
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<MessageRecord>> GetMessagesAfterAsync(
        string sessionId,
        long afterMessageId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (afterMessageId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(afterMessageId));
        }

        return await ExecuteReadAsync<IReadOnlyList<MessageRecord>>(
                async (connection, token) =>
                {
                    await using var command = connection.CreateCommand();
                    command.CommandText = """
                        SELECT * FROM messages
                        WHERE session_id=$session_id AND active=1 AND id>$after_id
                        ORDER BY id
                        """;
                    Add(command, "$session_id", sessionId);
                    Add(command, "$after_id", afterMessageId);
                    await using var reader = await command.ExecuteReaderAsync(token)
                        .ConfigureAwait(false);
                    var messages = new List<MessageRecord>();
                    while (await reader.ReadAsync(token).ConfigureAwait(false))
                    {
                        messages.Add(ReadMessage(reader));
                    }

                    return messages;
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    public Task RecordUsageAsync(
        string sessionId,
        long inputTokens,
        long outputTokens,
        long cacheReadTokens = 0,
        long cacheWriteTokens = 0,
        long reasoningTokens = 0,
        long apiCalls = 1,
        double? estimatedCostUsd = null,
        string? costStatus = null,
        string? costSource = null,
        string? pricingVersion = null,
        string? billingProvider = null,
        string? billingBaseUrl = null,
        string? billingMode = null,
        string? model = null,
        double? actualCostUsd = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (inputTokens < 0
            || outputTokens < 0
            || cacheReadTokens < 0
            || cacheWriteTokens < 0
            || reasoningTokens < 0
            || apiCalls < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(inputTokens));
        }

        ThrowIfReadOnly();
        return ExecuteWriteAsync(
            async (connection, transaction, token) =>
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    UPDATE sessions SET
                        input_tokens=COALESCE(input_tokens, 0) + $input_tokens,
                        output_tokens=COALESCE(output_tokens, 0) + $output_tokens,
                        cache_read_tokens=COALESCE(cache_read_tokens, 0) + $cache_read_tokens,
                        cache_write_tokens=COALESCE(cache_write_tokens, 0) + $cache_write_tokens,
                        reasoning_tokens=COALESCE(reasoning_tokens, 0) + $reasoning_tokens,
                        api_call_count=COALESCE(api_call_count, 0) + $api_calls,
                        estimated_cost_usd=CASE
                            WHEN $estimated_cost_usd IS NULL THEN estimated_cost_usd
                            ELSE COALESCE(estimated_cost_usd, 0) + $estimated_cost_usd
                        END,
                        actual_cost_usd=CASE
                            WHEN $actual_cost_usd IS NULL THEN actual_cost_usd
                            ELSE COALESCE(actual_cost_usd, 0) + $actual_cost_usd
                        END,
                        cost_status=CASE
                            WHEN $cost_status IS NULL THEN cost_status
                            WHEN cost_status IS NULL THEN $cost_status
                            WHEN cost_status = 'unknown' OR $cost_status = 'unknown' THEN 'unknown'
                            WHEN cost_status = $cost_status THEN cost_status
                            ELSE 'mixed'
                        END,
                        cost_source=CASE
                            WHEN $cost_source IS NULL THEN cost_source
                            WHEN cost_source IS NULL THEN $cost_source
                            WHEN cost_source = $cost_source THEN cost_source
                            ELSE 'mixed'
                        END,
                        pricing_version=CASE
                            WHEN $pricing_version IS NULL THEN pricing_version
                            WHEN pricing_version IS NULL THEN $pricing_version
                            WHEN pricing_version = $pricing_version THEN pricing_version
                            ELSE 'mixed'
                        END,
                        billing_provider=CASE
                            WHEN $billing_provider IS NULL THEN billing_provider
                            WHEN billing_provider IS NULL THEN $billing_provider
                            WHEN billing_provider = $billing_provider THEN billing_provider
                            ELSE 'mixed'
                        END,
                        billing_base_url=CASE
                            WHEN $billing_base_url IS NULL THEN billing_base_url
                            WHEN billing_base_url IS NULL THEN $billing_base_url
                            WHEN billing_base_url = $billing_base_url THEN billing_base_url
                            ELSE 'mixed'
                        END,
                        billing_mode=CASE
                            WHEN $billing_mode IS NULL THEN billing_mode
                            WHEN billing_mode IS NULL THEN $billing_mode
                            WHEN billing_mode = $billing_mode THEN billing_mode
                            ELSE 'mixed'
                        END
                    WHERE id=$session_id
                    """;
                Add(command, "$input_tokens", inputTokens);
                Add(command, "$output_tokens", outputTokens);
                Add(command, "$cache_read_tokens", cacheReadTokens);
                Add(command, "$cache_write_tokens", cacheWriteTokens);
                Add(command, "$reasoning_tokens", reasoningTokens);
                Add(command, "$api_calls", apiCalls);
                Add(command, "$estimated_cost_usd", estimatedCostUsd);
                Add(command, "$actual_cost_usd", actualCostUsd);
                Add(command, "$cost_status", costStatus);
                Add(command, "$cost_source", costSource);
                Add(command, "$pricing_version", pricingVersion);
                Add(command, "$billing_provider", billingProvider);
                Add(command, "$billing_base_url", billingBaseUrl);
                Add(command, "$billing_mode", billingMode);
                Add(command, "$session_id", sessionId);
                await command.ExecuteNonQueryAsync(token);

                await RecordModelUsageCoreAsync(
                    connection,
                    transaction,
                    sessionId,
                    task: string.Empty,
                    model,
                    billingProvider,
                    billingBaseUrl,
                    billingMode,
                    inputTokens,
                    outputTokens,
                    cacheReadTokens,
                    cacheWriteTokens,
                    reasoningTokens,
                    apiCalls,
                    estimatedCostUsd,
                    actualCostUsd,
                    costStatus,
                    costSource,
                    token).ConfigureAwait(false);
                return true;
            },
            cancellationToken);
    }

    public Task RecordAuxiliaryUsageAsync(
        string sessionId,
        string task,
        string? model = null,
        string? billingProvider = null,
        string? billingBaseUrl = null,
        string? billingMode = null,
        long inputTokens = 0,
        long outputTokens = 0,
        long cacheReadTokens = 0,
        long cacheWriteTokens = 0,
        long reasoningTokens = 0,
        long apiCalls = 1,
        double? estimatedCostUsd = null,
        double? actualCostUsd = null,
        string? costStatus = null,
        string? costSource = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(task);
        if (inputTokens < 0
            || outputTokens < 0
            || cacheReadTokens < 0
            || cacheWriteTokens < 0
            || reasoningTokens < 0
            || apiCalls < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(inputTokens));
        }

        ThrowIfReadOnly();
        var normalizedTask = task.Trim();
        return ExecuteWriteAsync(
            async (connection, transaction, token) =>
            {
                await using (var ensureSession = connection.CreateCommand())
                {
                    ensureSession.Transaction = transaction;
                    ensureSession.CommandText = """
                        INSERT OR IGNORE INTO sessions (id, source, started_at)
                        VALUES ($session_id, 'unknown', $started_at)
                        """;
                    Add(ensureSession, "$session_id", sessionId);
                    Add(ensureSession, "$started_at", UnixTimeNow());
                    await ensureSession.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }

                await RecordModelUsageCoreAsync(
                    connection,
                    transaction,
                    sessionId,
                    normalizedTask,
                    model,
                    billingProvider,
                    billingBaseUrl,
                    billingMode,
                    inputTokens,
                    outputTokens,
                    cacheReadTokens,
                    cacheWriteTokens,
                    reasoningTokens,
                    apiCalls,
                    estimatedCostUsd,
                    actualCostUsd,
                    costStatus,
                    costSource,
                    token).ConfigureAwait(false);
                return true;
            },
            cancellationToken);
    }

    public async Task<IReadOnlyList<SessionModelUsageRecord>> GetModelUsageAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return await ExecuteReadAsync<IReadOnlyList<SessionModelUsageRecord>>(
                async (connection, token) =>
                {
                    await using var command = connection.CreateCommand();
                    command.CommandText = """
                        SELECT * FROM session_model_usage
                        WHERE session_id=$session_id
                        ORDER BY first_seen, model, billing_provider, billing_base_url, billing_mode, task
                        """;
                    Add(command, "$session_id", sessionId);
                    await using var reader = await command.ExecuteReaderAsync(token)
                        .ConfigureAwait(false);
                    var records = new List<SessionModelUsageRecord>();
                    while (await reader.ReadAsync(token).ConfigureAwait(false))
                    {
                        records.Add(ReadSessionModelUsage(reader));
                    }

                    return records;
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task RecordModelUsageCoreAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sessionId,
        string task,
        string? model,
        string? billingProvider,
        string? billingBaseUrl,
        string? billingMode,
        long inputTokens,
        long outputTokens,
        long cacheReadTokens,
        long cacheWriteTokens,
        long reasoningTokens,
        long apiCalls,
        double? estimatedCostUsd,
        double? actualCostUsd,
        string? costStatus,
        string? costSource,
        CancellationToken cancellationToken)
    {
        string? sessionModel = null;
        string? sessionProvider = null;
        string? sessionBaseUrl = null;
        string? sessionBillingMode = null;
        await using (var route = connection.CreateCommand())
        {
            route.Transaction = transaction;
            route.CommandText = """
                SELECT model, billing_provider, billing_base_url, billing_mode
                FROM sessions WHERE id=$session_id
                """;
            Add(route, "$session_id", sessionId);
            await using var reader = await route.ExecuteReaderAsync(cancellationToken)
                .ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            sessionModel = NullableString(reader, 0);
            sessionProvider = NullableString(reader, 1);
            sessionBaseUrl = NullableString(reader, 2);
            sessionBillingMode = NullableString(reader, 3);
        }

        var isAuxiliary = task.Length != 0;
        var effectiveModel = model
            ?? (isAuxiliary ? null : sessionModel)
            ?? "unknown";
        var effectiveProvider = billingProvider
            ?? (isAuxiliary ? null : sessionProvider)
            ?? string.Empty;
        var effectiveBaseUrl = billingBaseUrl
            ?? (isAuxiliary ? null : sessionBaseUrl)
            ?? string.Empty;
        var effectiveBillingMode = billingMode
            ?? (isAuxiliary ? null : sessionBillingMode)
            ?? string.Empty;
        var now = UnixTimeNow();

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO session_model_usage (
                session_id, model, billing_provider, billing_base_url, billing_mode, task,
                api_call_count, input_tokens, output_tokens, cache_read_tokens,
                cache_write_tokens, reasoning_tokens, estimated_cost_usd, actual_cost_usd,
                cost_status, cost_source, first_seen, last_seen
            ) VALUES (
                $session_id, $model, $billing_provider, $billing_base_url, $billing_mode, $task,
                $api_calls, $input_tokens, $output_tokens, $cache_read_tokens,
                $cache_write_tokens, $reasoning_tokens, $estimated_cost_usd, $actual_cost_usd,
                $cost_status, $cost_source, $now, $now
            )
            ON CONFLICT (
                session_id, model, billing_provider, billing_base_url, billing_mode, task
            ) DO UPDATE SET
                api_call_count=api_call_count + excluded.api_call_count,
                input_tokens=input_tokens + excluded.input_tokens,
                output_tokens=output_tokens + excluded.output_tokens,
                cache_read_tokens=cache_read_tokens + excluded.cache_read_tokens,
                cache_write_tokens=cache_write_tokens + excluded.cache_write_tokens,
                reasoning_tokens=reasoning_tokens + excluded.reasoning_tokens,
                estimated_cost_usd=estimated_cost_usd + excluded.estimated_cost_usd,
                actual_cost_usd=actual_cost_usd + excluded.actual_cost_usd,
                cost_status=COALESCE(excluded.cost_status, cost_status),
                cost_source=COALESCE(excluded.cost_source, cost_source),
                last_seen=excluded.last_seen
            """;
        Add(command, "$session_id", sessionId);
        Add(command, "$model", effectiveModel);
        Add(command, "$billing_provider", effectiveProvider);
        Add(command, "$billing_base_url", effectiveBaseUrl);
        Add(command, "$billing_mode", effectiveBillingMode);
        Add(command, "$task", task);
        Add(command, "$api_calls", apiCalls);
        Add(command, "$input_tokens", inputTokens);
        Add(command, "$output_tokens", outputTokens);
        Add(command, "$cache_read_tokens", cacheReadTokens);
        Add(command, "$cache_write_tokens", cacheWriteTokens);
        Add(command, "$reasoning_tokens", reasoningTokens);
        Add(command, "$estimated_cost_usd", estimatedCostUsd ?? 0d);
        Add(command, "$actual_cost_usd", actualCostUsd ?? 0d);
        Add(command, "$cost_status", costStatus);
        Add(command, "$cost_source", costSource);
        Add(command, "$now", now);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task UpdateMessageAsync(
        MessageRecord message,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentException.ThrowIfNullOrWhiteSpace(message.SessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(message.Role);
        ThrowIfReadOnly();
        return ExecuteWriteAsync(
            async (connection, transaction, token) =>
            {
                string? previousSessionId;
                await using (var previous = connection.CreateCommand())
                {
                    previous.Transaction = transaction;
                    previous.CommandText = "SELECT session_id FROM messages WHERE id=$id";
                    Add(previous, "$id", message.Id);
                    previousSessionId = Convert.ToString(
                        await previous.ExecuteScalarAsync(token),
                        CultureInfo.InvariantCulture);
                }

                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    UPDATE messages SET session_id=$session_id, role=$role, content=$content,
                        tool_call_id=$tool_call_id, tool_calls=$tool_calls, tool_name=$tool_name,
                        effect_disposition=$effect_disposition, timestamp=$timestamp,
                        token_count=$token_count, finish_reason=$finish_reason, reasoning=$reasoning,
                        reasoning_content=$reasoning_content, reasoning_details=$reasoning_details,
                        codex_reasoning_items=$codex_reasoning_items,
                        codex_message_items=$codex_message_items,
                        platform_message_id=$platform_message_id, observed=$observed,
                        active=$active, compacted=$compacted, api_content=$api_content
                    WHERE id=$id
                    """;
                BindMessage(command, message);
                await command.ExecuteNonQueryAsync(token);
                if (!string.IsNullOrEmpty(previousSessionId))
                {
                    await RecountSessionCoreAsync(connection, transaction, previousSessionId, token);
                }

                if (!string.Equals(previousSessionId, message.SessionId, StringComparison.Ordinal))
                {
                    await RecountSessionCoreAsync(connection, transaction, message.SessionId, token);
                }

                return true;
            },
            cancellationToken);
    }

    public Task<int> RetireImageReplayAsync(
        string sessionId,
        long throughMessageId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (throughMessageId <= 0)
        {
            return Task.FromResult(0);
        }

        ThrowIfReadOnly();
        return ExecuteWriteAsync(
            async (connection, transaction, token) =>
            {
                var candidates = new List<(long Id, string Metadata)>();
                await using (var select = connection.CreateCommand())
                {
                    select.Transaction = transaction;
                    select.CommandText = """
                        SELECT id, codex_message_items
                          FROM messages
                         WHERE session_id=$session_id
                           AND id <= $through_message_id
                           AND active=1
                           AND codex_message_items IS NOT NULL
                         ORDER BY id
                        """;
                    Add(select, "$session_id", sessionId);
                    Add(select, "$through_message_id", throughMessageId);
                    await using var reader = await select.ExecuteReaderAsync(token)
                        .ConfigureAwait(false);
                    while (await reader.ReadAsync(token).ConfigureAwait(false))
                    {
                        if (!reader.IsDBNull(1))
                        {
                            candidates.Add((reader.GetInt64(0), reader.GetString(1)));
                        }
                    }
                }

                var retired = 0;
                await using var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText = """
                    UPDATE messages
                       SET codex_message_items=$updated
                     WHERE id=$id
                       AND session_id=$session_id
                       AND active=1
                       AND codex_message_items=$original
                    """;
                foreach (var (id, metadata) in candidates)
                {
                    var updated = MultimodalMessageCodec.RetireReplay(metadata);
                    if (string.Equals(updated, metadata, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    update.Parameters.Clear();
                    Add(update, "$updated", updated);
                    Add(update, "$id", id);
                    Add(update, "$session_id", sessionId);
                    Add(update, "$original", metadata);
                    retired += await update.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }

                return retired;
            },
            cancellationToken,
            TranscriptWriteLockPatience);
    }

    public async Task<bool> DeleteMessageAsync(
        long messageId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfReadOnly();
        return await ExecuteWriteAsync(
            async (connection, transaction, token) =>
            {
                string? sessionId;
                await using (var lookup = connection.CreateCommand())
                {
                    lookup.Transaction = transaction;
                    lookup.CommandText = "SELECT session_id FROM messages WHERE id=$id";
                    Add(lookup, "$id", messageId);
                    sessionId = Convert.ToString(
                        await lookup.ExecuteScalarAsync(token),
                        CultureInfo.InvariantCulture);
                }

                if (string.IsNullOrEmpty(sessionId))
                {
                    return false;
                }

                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "DELETE FROM messages WHERE id=$id";
                Add(command, "$id", messageId);
                await command.ExecuteNonQueryAsync(token);
                await RecountSessionCoreAsync(connection, transaction, sessionId, token);
                return true;
            },
            cancellationToken);
    }

    public async Task<bool> TruncateMessagesFromAsync(
        string sessionId,
        long messageId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (messageId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(messageId));
        }

        ThrowIfReadOnly();
        var truncateEventKey = SemanticTranscriptEventKey.Create(
            SemanticTranscriptEventKind.TranscriptTruncated,
            messageId.ToString(CultureInfo.InvariantCulture)
            + ":"
            + Guid.NewGuid().ToString("N"));
        return await ExecuteWriteAsync(
            async (connection, transaction, token) =>
            {
                double rewindTimestamp;
                await using (var exists = connection.CreateCommand())
                {
                    exists.Transaction = transaction;
                    exists.CommandText = "SELECT timestamp FROM messages WHERE id=$id AND session_id=$session_id";
                    Add(exists, "$id", messageId);
                    Add(exists, "$session_id", sessionId);
                    var timestamp = await exists.ExecuteScalarAsync(token);
                    if (timestamp is null || timestamp is DBNull)
                    {
                        return false;
                    }

                    rewindTimestamp = Convert.ToDouble(timestamp, CultureInfo.InvariantCulture);
                }

                var abandonedDelegateRoots = new List<string>();
                await using (var children = connection.CreateCommand())
                {
                    children.Transaction = transaction;
                    children.CommandText = """
                        SELECT id
                        FROM sessions
                        WHERE parent_session_id=$session_id
                          AND started_at >= $rewind_timestamp
                          AND (
                              lower(COALESCE(source, ''))='subagent'
                              OR json_extract(
                                  CASE WHEN json_valid(model_config) THEN model_config ELSE '{}' END,
                                  '$._delegate_from')=$session_id)
                        ORDER BY started_at, id;
                        """;
                    Add(children, "$session_id", sessionId);
                    Add(children, "$rewind_timestamp", rewindTimestamp);
                    await using var reader = await children.ExecuteReaderAsync(token);
                    while (await reader.ReadAsync(token))
                    {
                        abandonedDelegateRoots.Add(reader.GetString(0));
                    }
                }

                foreach (var childSessionId in abandonedDelegateRoots)
                {
                    await using (var events = connection.CreateCommand())
                    {
                        events.Transaction = transaction;
                        events.CommandText = """
                            DELETE FROM transcript_events
                            WHERE session_id=$session_id
                              AND block_id=$child_session_id
                              AND event_kind IN (
                                  'subagent.queued',
                                  'subagent.started',
                                  'subagent.completed');
                            """;
                        Add(events, "$session_id", sessionId);
                        Add(events, "$child_session_id", childSessionId);
                        await events.ExecuteNonQueryAsync(token);
                    }

                    await HardDeleteSessionCoreAsync(
                        connection,
                        transaction,
                        childSessionId,
                        token).ConfigureAwait(false);
                }

                await using (var truncate = connection.CreateCommand())
                {
                    truncate.Transaction = transaction;
                    truncate.CommandText = "DELETE FROM messages WHERE session_id=$session_id AND id >= $id";
                    Add(truncate, "$session_id", sessionId);
                    Add(truncate, "$id", messageId);
                    await truncate.ExecuteNonQueryAsync(token);
                }

                await using (var rewind = connection.CreateCommand())
                {
                    rewind.Transaction = transaction;
                    rewind.CommandText = "UPDATE sessions SET rewind_count=rewind_count + 1 WHERE id=$session_id";
                    Add(rewind, "$session_id", sessionId);
                    await rewind.ExecuteNonQueryAsync(token);
                }

                await RecountSessionCoreAsync(connection, transaction, sessionId, token);
                await InsertTranscriptEventCoreAsync(
                    connection,
                    transaction,
                    new SemanticTranscriptEventDraft
                    {
                        SessionId = sessionId,
                        EventKey = truncateEventKey,
                        Kind = SemanticTranscriptEventKind.TranscriptTruncated,
                        MessageRowId = null,
                        Payload = new JsonObject
                        {
                            ["from_message_row_id"] = messageId,
                            ["projection"] = "active_messages",
                        },
                    },
                    token).ConfigureAwait(false);
                return true;
            },
            cancellationToken);
    }

    public Task ClearMessagesAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ThrowIfReadOnly();
        var clearEventKey = SemanticTranscriptEventKey.Create(
            SemanticTranscriptEventKind.TranscriptCleared,
            Guid.NewGuid().ToString("N"));
        return ExecuteWriteAsync(
            async (connection, transaction, token) =>
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    DELETE FROM messages WHERE session_id=$session_id;
                    UPDATE sessions SET message_count=0, tool_call_count=0 WHERE id=$session_id;
                    """;
                Add(command, "$session_id", sessionId);
                await command.ExecuteNonQueryAsync(token);
                await InsertTranscriptEventCoreAsync(
                    connection,
                    transaction,
                    new SemanticTranscriptEventDraft
                    {
                        SessionId = sessionId,
                        EventKey = clearEventKey,
                        Kind = SemanticTranscriptEventKind.TranscriptCleared,
                        Payload = new JsonObject
                        {
                            ["projection"] = "active_messages",
                        },
                    },
                    token).ConfigureAwait(false);
                return true;
            },
            cancellationToken);
    }

    public async Task<IReadOnlyList<MessageSearchHit>> SearchMessagesAsync(
        string query,
        int limit = 20,
        int offset = 0,
        bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        if (limit < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(limit));
        }

        if (offset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(offset));
        }

        var sanitized = SanitizeFtsQuery(query);
        if (sanitized.Length == 0)
        {
            return [];
        }

        try
        {
            return await ExecuteReadAsync(
                    (connection, token) => SearchWithEmbeddedLatinFallbackAsync(
                        connection,
                        query,
                        sanitized,
                        limit,
                        offset,
                        includeInactive,
                        token),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (SqliteException exception) when (
            !ReadOnly
            && IsFtsWriteCorruption(exception)
            && Interlocked.CompareExchange(ref _ftsRuntimeRebuildAttempted, 1, 0) == 0)
        {
            await _connectionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!await TryRebuildFtsCoreAsync(cancellationToken).ConfigureAwait(false))
                {
                    return [];
                }
            }
            finally
            {
                _connectionGate.Release();
            }

            try
            {
                return await ExecuteReadAsync(
                        (connection, token) => SearchWithEmbeddedLatinFallbackAsync(
                            connection,
                            query,
                            sanitized,
                            limit,
                            offset,
                            includeInactive,
                            token),
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (SqliteException)
            {
                return [];
            }
        }
        catch (SqliteException)
        {
            return [];
        }
    }

    private async Task<IReadOnlyList<MessageSearchHit>> SearchFtsCoreAsync(
        SqliteConnection connection,
        string sanitizedQuery,
        int limit,
        int offset,
        bool includeInactive,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT m.id, m.session_id, m.role,
                   snippet(messages_fts, 0, '>>>', '<<<', '...', 40) AS snippet,
                   m.content, m.timestamp, m.tool_name, s.source, s.model,
                   s.started_at AS session_started, m.active, m.compacted
            FROM messages_fts
            JOIN messages m ON m.id=messages_fts.rowid
            JOIN sessions s ON s.id=m.session_id
            WHERE messages_fts MATCH $query
            """
            + (includeInactive ? string.Empty : " AND (m.active=1 OR m.compacted=1)")
            + " ORDER BY rank LIMIT $limit OFFSET $offset";
        Add(command, "$query", sanitizedQuery);
        Add(command, "$limit", limit);
        Add(command, "$offset", offset);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var matches = new List<MessageSearchHit>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            matches.Add(new MessageSearchHit(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                NullableString(reader, 3),
                NullableString(reader, 4),
                reader.GetDouble(5),
                NullableString(reader, 6),
                reader.GetString(7),
                NullableString(reader, 8),
                reader.GetDouble(9),
                reader.GetInt64(10),
                reader.GetInt64(11)));
        }

        return matches;
    }

    private async Task<IReadOnlyList<MessageSearchHit>> SearchWithEmbeddedLatinFallbackAsync(
        SqliteConnection connection,
        string rawQuery,
        string sanitizedQuery,
        int limit,
        int offset,
        bool includeInactive,
        CancellationToken cancellationToken)
    {
        var matches = await SearchFtsCoreAsync(
                connection,
                sanitizedQuery,
                limit,
                offset,
                includeInactive,
                cancellationToken)
            .ConfigureAwait(false);
        if (matches.Count != 0
            || limit == 0
            || offset != 0
            || !TryGetEmbeddedLatinNeedle(rawQuery, out var needle))
        {
            return matches;
        }

        return await SearchEmbeddedLatinFallbackCoreAsync(
                connection,
                needle,
                limit,
                includeInactive,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<MessageSearchHit>> SearchEmbeddedLatinFallbackCoreAsync(
        SqliteConnection connection,
        string needle,
        int limit,
        bool includeInactive,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            WITH recent_messages AS (
                SELECT m.id, m.session_id, m.role, m.content, m.timestamp,
                       m.tool_name, s.source, s.model,
                       s.started_at AS session_started, m.active, m.compacted
                FROM messages m
                JOIN sessions s ON s.id=m.session_id
            """
            + (includeInactive ? string.Empty : " WHERE (m.active=1 OR m.compacted=1)")
            + """
                ORDER BY m.id DESC
                LIMIT $scan_limit
            )
            SELECT id, session_id, role,
                   CASE
                       WHEN instr(lower(COALESCE(content, '')), lower($needle)) > 0
                           THEN substr(
                               COALESCE(content, ''),
                               MAX(1, instr(lower(COALESCE(content, '')), lower($needle)) - 60),
                               180)
                       ELSE COALESCE(content, '')
                   END AS snippet,
                   content, timestamp, tool_name, source, model,
                   session_started, active, compacted
            FROM recent_messages
            WHERE instr(lower(COALESCE(content, '')), lower($needle)) > 0
            ORDER BY timestamp DESC, id DESC
            LIMIT $limit
            """;
        Add(command, "$needle", needle);
        Add(command, "$scan_limit", EmbeddedLatinFallbackScanLimit);
        Add(command, "$limit", limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var matches = new List<MessageSearchHit>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            matches.Add(new MessageSearchHit(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                NullableString(reader, 3),
                NullableString(reader, 4),
                reader.GetDouble(5),
                NullableString(reader, 6),
                reader.GetString(7),
                NullableString(reader, 8),
                reader.GetDouble(9),
                reader.GetInt64(10),
                reader.GetInt64(11)));
        }

        return matches;
    }

    private static bool TryGetEmbeddedLatinNeedle(string? query, out string needle)
    {
        needle = query?.Trim() ?? string.Empty;
        if (needle.Length is < 3 or > MaxEmbeddedLatinFallbackCharacters)
        {
            return false;
        }

        foreach (var character in needle)
        {
            if ((character is >= 'a' and <= 'z')
                || (character is >= 'A' and <= 'Z')
                || (character is >= '0' and <= '9')
                || character is '_' or '-' or '.')
            {
                continue;
            }

            needle = string.Empty;
            return false;
        }

        return true;
    }

    public async Task<IReadOnlyList<string>> GetCompressionLineageAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return await ExecuteReadAsync<IReadOnlyList<string>>(
                async (connection, token) =>
                {
                    using var snapshot = connection.BeginTransaction(deferred: true);
                    var requested = await ReadSessionCoreAsync(
                            connection,
                            sessionId,
                            token,
                            snapshot)
                        .ConfigureAwait(false);
                    if (requested is null)
                    {
                        return [];
                    }

                    if (IsBranch(requested))
                    {
                        return [sessionId];
                    }

                    var root = requested;
                    var ancestors = new HashSet<string>(StringComparer.Ordinal) { root.Id };
                    while (!string.IsNullOrEmpty(root.ParentSessionId) && !IsBranch(root))
                    {
                        var parent = await ReadSessionCoreAsync(
                                connection,
                                root.ParentSessionId,
                                token,
                                snapshot)
                            .ConfigureAwait(false);
                        if (parent is null
                            || !string.Equals(parent.EndReason, "compression", StringComparison.Ordinal)
                            || !ancestors.Add(parent.Id))
                        {
                            break;
                        }

                        root = parent;
                    }

                    var lineage = new List<string> { root.Id };
                    var seen = new HashSet<string>(StringComparer.Ordinal) { root.Id };
                    var current = root;
                    while (string.Equals(current.EndReason, "compression", StringComparison.Ordinal))
                    {
                        var children = await ReadChildrenCoreAsync(
                                connection,
                                current.Id,
                                token,
                                snapshot)
                            .ConfigureAwait(false);
                        var next = children.FirstOrDefault(candidate => !IsBranch(candidate));
                        if (next is null || !seen.Add(next.Id))
                        {
                            break;
                        }

                        lineage.Add(next.Id);
                        current = next;
                    }

                    return lineage.Contains(sessionId, StringComparer.Ordinal)
                        ? lineage
                        : [sessionId];
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<bool> TryAcquireCompressionLockAsync(
        string sessionId,
        string holder,
        TimeSpan? lease = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(holder))
        {
            return false;
        }

        ThrowIfReadOnly();
        var now = UnixTimeNow();
        var expiresAt = now + (lease ?? TimeSpan.FromSeconds(300)).TotalSeconds;
        try
        {
            return await ExecuteWriteAsync(
                async (connection, transaction, token) =>
                {
                    await using var command = connection.CreateCommand();
                    command.Transaction = transaction;
                    command.CommandText = """
                        DELETE FROM compression_locks
                        WHERE session_id=$session_id AND expires_at < $now;
                        INSERT OR IGNORE INTO compression_locks
                            (session_id, holder, acquired_at, expires_at)
                        VALUES ($session_id, $holder, $now, $expires_at);
                        SELECT holder FROM compression_locks WHERE session_id=$session_id;
                        """;
                    Add(command, "$session_id", sessionId);
                    Add(command, "$holder", holder);
                    Add(command, "$now", now);
                    Add(command, "$expires_at", expiresAt);
                    var actual = Convert.ToString(
                        await command.ExecuteScalarAsync(token),
                        CultureInfo.InvariantCulture);
                    return string.Equals(actual, holder, StringComparison.Ordinal);
                },
                cancellationToken);
        }
        catch (SqliteException)
        {
            return false;
        }
    }

    public async Task<bool> RefreshCompressionLockAsync(
        string sessionId,
        string holder,
        TimeSpan? lease = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(holder))
        {
            return false;
        }

        ThrowIfReadOnly();
        var now = UnixTimeNow();
        var expiresAt = now + (lease ?? TimeSpan.FromSeconds(300)).TotalSeconds;
        try
        {
            return await ExecuteWriteAsync(
                async (connection, transaction, token) =>
                {
                    await using var command = connection.CreateCommand();
                    command.Transaction = transaction;
                    command.CommandText = """
                        UPDATE compression_locks SET expires_at=$expires_at
                        WHERE session_id=$session_id AND holder=$holder AND expires_at >= $now
                        """;
                    Add(command, "$expires_at", expiresAt);
                    Add(command, "$session_id", sessionId);
                    Add(command, "$holder", holder);
                    Add(command, "$now", now);
                    return await command.ExecuteNonQueryAsync(token) > 0;
                },
                cancellationToken);
        }
        catch (SqliteException)
        {
            return false;
        }
    }

    public async Task ReleaseCompressionLockAsync(
        string sessionId,
        string holder,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(holder))
        {
            return;
        }

        ThrowIfReadOnly();
        try
        {
            await ExecuteWriteAsync(
                async (connection, transaction, token) =>
                {
                    await using var command = connection.CreateCommand();
                    command.Transaction = transaction;
                    command.CommandText = """
                        DELETE FROM compression_locks
                        WHERE session_id=$session_id AND holder=$holder
                        """;
                    Add(command, "$session_id", sessionId);
                    Add(command, "$holder", holder);
                    await command.ExecuteNonQueryAsync(token);
                    return true;
                },
                cancellationToken);
        }
        catch (SqliteException)
        {
        }
    }

    public async Task<string?> GetCompressionLockHolderAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return null;
        }

        return await ExecuteReadAsync<string?>(
                async (connection, token) =>
                {
                    await using var command = connection.CreateCommand();
                    command.CommandText = """
                        SELECT holder FROM compression_locks
                        WHERE session_id=$session_id AND expires_at >= $now
                        """;
                    Add(command, "$session_id", sessionId);
                    Add(command, "$now", UnixTimeNow());
                    var value = await command.ExecuteScalarAsync(token).ConfigureAwait(false);
                    return value is null or DBNull
                        ? null
                        : Convert.ToString(value, CultureInfo.InvariantCulture);
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    public Task LinkOperationAsync(
        string operationId,
        string kind,
        string? sessionId = null,
        string? turnIdHash = null,
        int attempt = 1,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        if (operationId.Length > 128 || kind.Length > 64 || turnIdHash?.Length > 128 || attempt <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(operationId));
        }

        ThrowIfReadOnly();
        var now = UnixTimeNow();
        return ExecuteWriteAsync(
            async (connection, transaction, token) =>
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    INSERT INTO operation_links(
                        operation_id, session_id, kind, turn_id_hash, attempt, linked_at, updated_at)
                    VALUES(
                        $operation_id,
                        (SELECT id FROM sessions WHERE id=$session_id),
                        $kind, $turn_id_hash, $attempt, $now, $now)
                    ON CONFLICT(operation_id) DO UPDATE SET
                        session_id=excluded.session_id,
                        kind=excluded.kind,
                        turn_id_hash=excluded.turn_id_hash,
                        attempt=excluded.attempt,
                        updated_at=excluded.updated_at;
                    """;
                Add(command, "$operation_id", operationId.Trim());
                Add(command, "$session_id", string.IsNullOrWhiteSpace(sessionId) ? null : sessionId.Trim());
                Add(command, "$kind", kind.Trim());
                Add(command, "$turn_id_hash", string.IsNullOrWhiteSpace(turnIdHash) ? null : turnIdHash.Trim());
                Add(command, "$attempt", attempt);
                Add(command, "$now", now);
                await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                return true;
            },
            cancellationToken);
    }

    public async Task<IReadOnlyList<SessionOperationLink>> GetOperationLinksAsync(
        string sessionId,
        int maximum = 200,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        maximum = Math.Clamp(maximum, 1, 1_000);
        return await ExecuteReadAsync<IReadOnlyList<SessionOperationLink>>(
                async (connection, token) =>
                {
                    var rows = new List<SessionOperationLink>();
                    await using var command = connection.CreateCommand();
                    command.CommandText = """
                        SELECT operation_id, session_id, kind, turn_id_hash, attempt, linked_at, updated_at
                          FROM operation_links
                         WHERE session_id=$session_id
                         ORDER BY updated_at DESC
                         LIMIT $maximum;
                        """;
                    Add(command, "$session_id", sessionId.Trim());
                    Add(command, "$maximum", maximum);
                    await using var reader = await command.ExecuteReaderAsync(token)
                        .ConfigureAwait(false);
                    while (await reader.ReadAsync(token).ConfigureAwait(false))
                    {
                        rows.Add(new SessionOperationLink(
                            reader.GetString(0),
                            reader.IsDBNull(1) ? null : reader.GetString(1),
                            reader.GetString(2),
                            reader.IsDBNull(3) ? null : reader.GetString(3),
                            reader.GetInt32(4),
                            reader.GetDouble(5),
                            reader.GetDouble(6)));
                    }

                    return rows;
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    public Task<ReplayCaptureHandle> BeginReplayTurnAsync(
        ReplayTurnCapture capture,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(capture);
        ArgumentException.ThrowIfNullOrWhiteSpace(capture.SessionId);
        ValidateReplayHash(capture.TurnIdHash, nameof(capture.TurnIdHash));
        ValidateReplayHash(capture.PromptManifestHash, nameof(capture.PromptManifestHash));
        ValidateReplayHash(capture.ToolCatalogHash, nameof(capture.ToolCatalogHash));
        ValidateReplayHash(capture.PolicyHash, nameof(capture.PolicyHash));
        if (capture.UserMessageId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capture.UserMessageId));
        }

        ThrowIfReadOnly();
        return ExecuteWriteAsync(
            async (connection, transaction, token) =>
            {
                var now = UnixTimeNow();
                string? caseId;
                await using (var findCase = connection.CreateCommand())
                {
                    findCase.Transaction = transaction;
                    findCase.CommandText = """
                        SELECT c.id
                          FROM agent_replay_cases c
                         WHERE c.session_id=$session_id
                           AND (
                               SELECT COUNT(*) FROM agent_replay_turns t
                                WHERE t.case_id=c.id
                           ) < $maximum_turns
                         ORDER BY c.updated_at DESC, c.id DESC
                         LIMIT 1;
                        """;
                    Add(findCase, "$session_id", capture.SessionId.Trim());
                    Add(findCase, "$maximum_turns", MaxReplayTurnsPerCase);
                    caseId = Convert.ToString(
                        await findCase.ExecuteScalarAsync(token).ConfigureAwait(false),
                        CultureInfo.InvariantCulture);
                }

                var versionFingerprint = ReplayPrivacy.Hash(
                    capture.Provider,
                    capture.Model,
                    capture.ProviderApiMode,
                    capture.PromptManifestHash,
                    capture.ToolCatalogHash,
                    capture.PolicyHash);
                if (string.IsNullOrWhiteSpace(caseId))
                {
                    await using (var pruneCases = connection.CreateCommand())
                    {
                        pruneCases.Transaction = transaction;
                        pruneCases.CommandText = """
                            DELETE FROM agent_replay_cases
                             WHERE id IN (
                                 SELECT id FROM agent_replay_cases
                                  WHERE NOT EXISTS (
                                      SELECT 1 FROM agent_replay_turns
                                       WHERE case_id=agent_replay_cases.id
                                         AND status='recording'
                                  )
                                  ORDER BY updated_at ASC, id ASC
                                  LIMIT 1
                             )
                               AND (SELECT COUNT(*) FROM agent_replay_cases) >= $maximum;
                            """;
                        Add(pruneCases, "$maximum", MaxReplayCases);
                        await pruneCases.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                    }

                    await using (var caseCapacity = connection.CreateCommand())
                    {
                        caseCapacity.Transaction = transaction;
                        caseCapacity.CommandText =
                            "SELECT COUNT(*) FROM agent_replay_cases";
                        if (Convert.ToInt32(
                                await caseCapacity.ExecuteScalarAsync(token).ConfigureAwait(false),
                                CultureInfo.InvariantCulture) >= MaxReplayCases)
                        {
                            throw new InvalidOperationException("Replay case capacity reached.");
                        }
                    }

                    caseId = Guid.NewGuid().ToString("N");
                    await using var createCase = connection.CreateCommand();
                    createCase.Transaction = transaction;
                    createCase.CommandText = """
                        INSERT INTO agent_replay_cases (
                            id, session_id, session_fingerprint, created_at, updated_at,
                            version_fingerprint
                        ) VALUES (
                            $id, $session_id, $session_fingerprint, $now, $now,
                            $version_fingerprint
                        );
                        """;
                    Add(createCase, "$id", caseId);
                    Add(createCase, "$session_id", capture.SessionId.Trim());
                    Add(createCase, "$session_fingerprint", ReplayPrivacy.Hash(capture.SessionId));
                    Add(createCase, "$now", now);
                    Add(createCase, "$version_fingerprint", versionFingerprint);
                    await createCase.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }

                int turnOrdinal;
                await using (var nextOrdinal = connection.CreateCommand())
                {
                    nextOrdinal.Transaction = transaction;
                    nextOrdinal.CommandText = """
                        SELECT COALESCE(MAX(turn_ordinal), 0) + 1
                          FROM agent_replay_turns
                         WHERE case_id=$case_id;
                        """;
                    Add(nextOrdinal, "$case_id", caseId);
                    turnOrdinal = Convert.ToInt32(
                        await nextOrdinal.ExecuteScalarAsync(token).ConfigureAwait(false),
                        CultureInfo.InvariantCulture);
                }

                var turnId = Guid.NewGuid().ToString("N");
                await using (var insert = connection.CreateCommand())
                {
                    insert.Transaction = transaction;
                    insert.CommandText = """
                        INSERT INTO agent_replay_turns (
                            id, case_id, turn_ordinal, turn_id_hash, user_message_id,
                            clock_utc_ticks, random_seed, provider, model, provider_api_mode,
                            prompt_manifest_hash, tool_catalog_hash, policy_hash, status,
                            is_user_correction, created_at, updated_at
                        ) VALUES (
                            $id, $case_id, $turn_ordinal, $turn_id_hash, $user_message_id,
                            $clock_utc_ticks, $random_seed, $provider, $model, $provider_api_mode,
                            $prompt_manifest_hash, $tool_catalog_hash, $policy_hash, 'recording',
                            $is_user_correction, $now, $now
                        );
                        """;
                    Add(insert, "$id", turnId);
                    Add(insert, "$case_id", caseId);
                    Add(insert, "$turn_ordinal", turnOrdinal);
                    Add(insert, "$turn_id_hash", capture.TurnIdHash);
                    Add(insert, "$user_message_id", capture.UserMessageId);
                    Add(insert, "$clock_utc_ticks", capture.ClockUtcTicks);
                    Add(insert, "$random_seed", capture.RandomSeed);
                    Add(insert, "$provider", ReplayPrivacy.BoundedCode(capture.Provider));
                    Add(insert, "$model", ReplayPrivacy.BoundedCode(capture.Model));
                    Add(insert, "$provider_api_mode", ReplayPrivacy.BoundedCode(capture.ProviderApiMode));
                    Add(insert, "$prompt_manifest_hash", capture.PromptManifestHash);
                    Add(insert, "$tool_catalog_hash", capture.ToolCatalogHash);
                    Add(insert, "$policy_hash", capture.PolicyHash);
                    Add(insert, "$is_user_correction", capture.IsUserCorrection ? 1 : 0);
                    Add(insert, "$now", now);
                    await insert.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }

                await using (var updateCase = connection.CreateCommand())
                {
                    updateCase.Transaction = transaction;
                    updateCase.CommandText = """
                        UPDATE agent_replay_cases
                           SET updated_at=$now, version_fingerprint=$version_fingerprint
                         WHERE id=$case_id;
                        """;
                    Add(updateCase, "$now", now);
                    Add(updateCase, "$version_fingerprint", versionFingerprint);
                    Add(updateCase, "$case_id", caseId);
                    await updateCase.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }

                return new ReplayCaptureHandle(caseId, turnId, turnOrdinal);
            },
            cancellationToken);
    }

    public Task<string> BeginReplayProviderRequestAsync(
        ReplayCaptureHandle handle,
        ReplayProviderRequestCapture capture,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handle);
        ArgumentNullException.ThrowIfNull(capture);
        ValidateReplayHandle(handle);
        ValidateReplayHash(capture.RequestManifestHash, nameof(capture.RequestManifestHash));
        ValidateReplayHash(capture.InputMessagesHash, nameof(capture.InputMessagesHash));
        ValidateReplayHash(capture.PromptManifestHash, nameof(capture.PromptManifestHash));
        ValidateReplayHash(capture.ToolCatalogHash, nameof(capture.ToolCatalogHash));
        ValidateReplayHash(capture.PolicyHash, nameof(capture.PolicyHash));
        ThrowIfReadOnly();

        return ExecuteWriteAsync(
            async (connection, transaction, token) =>
            {
                int ordinal;
                await using (var next = connection.CreateCommand())
                {
                    next.Transaction = transaction;
                    next.CommandText = """
                        SELECT COALESCE(MAX(request_ordinal), 0) + 1
                          FROM agent_replay_provider_requests
                         WHERE turn_id=$turn_id;
                        """;
                    Add(next, "$turn_id", handle.TurnId);
                    ordinal = Convert.ToInt32(
                        await next.ExecuteScalarAsync(token).ConfigureAwait(false),
                        CultureInfo.InvariantCulture);
                }

                if (ordinal > MaxReplayProviderRequestsPerTurn)
                {
                    throw new InvalidOperationException("Replay provider request capacity reached.");
                }

                var id = Guid.NewGuid().ToString("N");
                var now = UnixTimeNow();
                await using var insert = connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO agent_replay_provider_requests (
                        id, turn_id, request_ordinal, provider, model, provider_api_mode,
                        request_manifest_hash, input_messages_hash, prompt_manifest_hash,
                        tool_catalog_hash, policy_hash, created_at, updated_at
                    )
                    SELECT
                        $id, id, $request_ordinal, $provider, $model, $provider_api_mode,
                        $request_manifest_hash, $input_messages_hash, $prompt_manifest_hash,
                        $tool_catalog_hash, $policy_hash, $now, $now
                      FROM agent_replay_turns
                     WHERE id=$turn_id AND case_id=$case_id AND status='recording';
                    """;
                Add(insert, "$id", id);
                Add(insert, "$request_ordinal", ordinal);
                Add(insert, "$provider", ReplayPrivacy.BoundedCode(capture.Provider));
                Add(insert, "$model", ReplayPrivacy.BoundedCode(capture.Model));
                Add(insert, "$provider_api_mode", ReplayPrivacy.BoundedCode(capture.ProviderApiMode));
                Add(insert, "$request_manifest_hash", capture.RequestManifestHash);
                Add(insert, "$input_messages_hash", capture.InputMessagesHash);
                Add(insert, "$prompt_manifest_hash", capture.PromptManifestHash);
                Add(insert, "$tool_catalog_hash", capture.ToolCatalogHash);
                Add(insert, "$policy_hash", capture.PolicyHash);
                Add(insert, "$now", now);
                Add(insert, "$turn_id", handle.TurnId);
                Add(insert, "$case_id", handle.CaseId);
                if (await insert.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1)
                {
                    throw new InvalidOperationException("Replay turn is unavailable or no longer recording.");
                }

                return id;
            },
            cancellationToken);
    }

    public async Task CompleteReplayProviderRequestAsync(
        string requestId,
        ReplayProviderResponseCapture capture,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        ArgumentNullException.ThrowIfNull(capture);
        ValidateReplayHash(capture.ResponseHash, nameof(capture.ResponseHash), allowEmpty: !capture.Success);
        ThrowIfReadOnly();
        await ExecuteWriteAsync(
            async (connection, transaction, token) =>
            {
                await using var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText = """
                    UPDATE agent_replay_provider_requests
                       SET response_hash=$response_hash,
                           assistant_message_id=$assistant_message_id,
                           input_tokens=$input_tokens,
                           output_tokens=$output_tokens,
                           cache_read_tokens=$cache_read_tokens,
                           cache_write_tokens=$cache_write_tokens,
                           latency_ms=$latency_ms,
                           success=$success,
                           status_code=$status_code,
                           updated_at=$now
                     WHERE id=$id AND status_code='recording';
                    """;
                Add(update, "$response_hash", capture.ResponseHash);
                Add(update, "$assistant_message_id", capture.AssistantMessageId);
                Add(update, "$input_tokens", Math.Max(0, capture.InputTokens));
                Add(update, "$output_tokens", Math.Max(0, capture.OutputTokens));
                Add(update, "$cache_read_tokens", Math.Max(0, capture.CacheReadTokens));
                Add(update, "$cache_write_tokens", Math.Max(0, capture.CacheWriteTokens));
                Add(update, "$latency_ms", Math.Max(0, capture.LatencyMilliseconds));
                Add(update, "$success", capture.Success ? 1 : 0);
                Add(update, "$status_code", ReplayPrivacy.BoundedCode(capture.StatusCode));
                Add(update, "$now", UnixTimeNow());
                Add(update, "$id", requestId.Trim());
                if (await update.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1)
                {
                    throw new InvalidOperationException("Replay provider request is missing or already complete.");
                }

                return true;
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task RecordReplayToolAsync(
        ReplayCaptureHandle handle,
        ReplayToolCapture capture,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handle);
        ArgumentNullException.ThrowIfNull(capture);
        ValidateReplayHandle(handle);
        ValidateReplayHash(capture.InputHash, nameof(capture.InputHash));
        ValidateReplayHash(capture.OutputHash, nameof(capture.OutputHash));
        ValidateReplayHash(capture.PolicyHash, nameof(capture.PolicyHash));
        ValidateReplayHash(capture.ExternalFixtureHash, nameof(capture.ExternalFixtureHash));
        ThrowIfReadOnly();
        await ExecuteWriteAsync(
            async (connection, transaction, token) =>
            {
                int ordinal;
                await using (var next = connection.CreateCommand())
                {
                    next.Transaction = transaction;
                    next.CommandText = """
                        SELECT COALESCE(MAX(tool_ordinal), 0) + 1
                          FROM agent_replay_tools
                         WHERE turn_id=$turn_id;
                        """;
                    Add(next, "$turn_id", handle.TurnId);
                    ordinal = Convert.ToInt32(
                        await next.ExecuteScalarAsync(token).ConfigureAwait(false),
                        CultureInfo.InvariantCulture);
                }

                if (ordinal > MaxReplayToolsPerTurn)
                {
                    throw new InvalidOperationException("Replay tool capacity reached.");
                }

                await using var insert = connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO agent_replay_tools (
                        turn_id, tool_ordinal, tool_name, input_hash, output_hash,
                        policy_decision, policy_hash, external_fixture_hash,
                        tool_message_id, latency_ms, risk, success, created_at
                    )
                    SELECT
                        id, $tool_ordinal, $tool_name, $input_hash, $output_hash,
                        $policy_decision, $policy_hash, $external_fixture_hash,
                        $tool_message_id, $latency_ms, $risk, $success, $now
                      FROM agent_replay_turns
                     WHERE id=$turn_id AND case_id=$case_id AND status='recording';
                    """;
                Add(insert, "$tool_ordinal", ordinal);
                Add(insert, "$tool_name", ReplayPrivacy.BoundedCode(capture.ToolName));
                Add(insert, "$input_hash", capture.InputHash);
                Add(insert, "$output_hash", capture.OutputHash);
                Add(insert, "$policy_decision", ReplayPrivacy.BoundedCode(capture.PolicyDecision));
                Add(insert, "$policy_hash", capture.PolicyHash);
                Add(insert, "$external_fixture_hash", capture.ExternalFixtureHash);
                Add(insert, "$tool_message_id", capture.ToolMessageId);
                Add(insert, "$latency_ms", Math.Max(0, capture.LatencyMilliseconds));
                Add(insert, "$risk", (int)capture.Risk);
                Add(insert, "$success", capture.Success ? 1 : 0);
                Add(insert, "$now", UnixTimeNow());
                Add(insert, "$turn_id", handle.TurnId);
                Add(insert, "$case_id", handle.CaseId);
                if (await insert.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1)
                {
                    throw new InvalidOperationException("Replay turn is unavailable or no longer recording.");
                }

                return true;
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task CompleteReplayTurnAsync(
        ReplayCaptureHandle handle,
        ReplayTurnCompletion completion,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handle);
        ArgumentNullException.ThrowIfNull(completion);
        ValidateReplayHandle(handle);
        ValidateReplayHash(completion.OutputHash, nameof(completion.OutputHash), allowEmpty: !completion.Success);
        ThrowIfReadOnly();
        await ExecuteWriteAsync(
            async (connection, transaction, token) =>
            {
                var now = UnixTimeNow();
                await using (var update = connection.CreateCommand())
                {
                    update.Transaction = transaction;
                    update.CommandText = """
                        UPDATE agent_replay_turns
                           SET assistant_message_id=$assistant_message_id,
                               output_hash=$output_hash,
                               status=$status,
                               status_code=$status_code,
                               success=$success,
                               input_tokens=$input_tokens,
                               output_tokens=$output_tokens,
                               cache_read_tokens=$cache_read_tokens,
                               cache_write_tokens=$cache_write_tokens,
                               latency_ms=$latency_ms,
                               risk=$risk,
                               updated_at=$now
                         WHERE id=$turn_id AND case_id=$case_id AND status='recording';
                        """;
                    Add(update, "$assistant_message_id", completion.AssistantMessageId);
                    Add(update, "$output_hash", completion.OutputHash);
                    Add(update, "$status", completion.Success ? "completed" : "failed");
                    Add(update, "$status_code", ReplayPrivacy.BoundedCode(completion.StatusCode));
                    Add(update, "$success", completion.Success ? 1 : 0);
                    Add(update, "$input_tokens", Math.Max(0, completion.InputTokens));
                    Add(update, "$output_tokens", Math.Max(0, completion.OutputTokens));
                    Add(update, "$cache_read_tokens", Math.Max(0, completion.CacheReadTokens));
                    Add(update, "$cache_write_tokens", Math.Max(0, completion.CacheWriteTokens));
                    Add(update, "$latency_ms", Math.Max(0, completion.LatencyMilliseconds));
                    Add(update, "$risk", (int)completion.Risk);
                    Add(update, "$now", now);
                    Add(update, "$turn_id", handle.TurnId);
                    Add(update, "$case_id", handle.CaseId);
                    if (await update.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1)
                    {
                        throw new InvalidOperationException("Replay turn is missing or already complete.");
                    }
                }

                await using (var finishOpenRequests = connection.CreateCommand())
                {
                    finishOpenRequests.Transaction = transaction;
                    finishOpenRequests.CommandText = """
                        UPDATE agent_replay_provider_requests
                           SET status_code='incomplete', updated_at=$now
                         WHERE turn_id=$turn_id AND status_code='recording';
                        """;
                    Add(finishOpenRequests, "$now", now);
                    Add(finishOpenRequests, "$turn_id", handle.TurnId);
                    await finishOpenRequests.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }

                await using (var updateCase = connection.CreateCommand())
                {
                    updateCase.Transaction = transaction;
                    updateCase.CommandText =
                        "UPDATE agent_replay_cases SET updated_at=$now WHERE id=$case_id";
                    Add(updateCase, "$now", now);
                    Add(updateCase, "$case_id", handle.CaseId);
                    await updateCase.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }

                return true;
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ReplayCaseSummary>> ListReplayCasesAsync(
        int maximum = 100,
        CancellationToken cancellationToken = default)
    {
        maximum = Math.Clamp(maximum, 1, 500);
        return await ExecuteReadAsync<IReadOnlyList<ReplayCaseSummary>>(
                async (connection, token) =>
                {
                    var rows = new List<ReplayCaseSummary>();
                    await using var command = connection.CreateCommand();
                    command.CommandText = """
                        SELECT
                            c.id,
                            c.session_fingerprint,
                            c.created_at,
                            c.updated_at,
                            COUNT(t.id) AS turn_count,
                            SUM(CASE WHEN t.status='completed' THEN 1 ELSE 0 END) AS completed_turns,
                            SUM(CASE WHEN t.status='failed' THEN 1 ELSE 0 END) AS failed_turns,
                            COALESCE((
                                SELECT latest.provider FROM agent_replay_turns latest
                                 WHERE latest.case_id=c.id ORDER BY latest.turn_ordinal DESC LIMIT 1
                            ), 'unknown') AS provider,
                            COALESCE((
                                SELECT latest.model FROM agent_replay_turns latest
                                 WHERE latest.case_id=c.id ORDER BY latest.turn_ordinal DESC LIMIT 1
                            ), 'unknown') AS model,
                            c.version_fingerprint
                          FROM agent_replay_cases c
                          LEFT JOIN agent_replay_turns t ON t.case_id=c.id
                         GROUP BY c.id
                         ORDER BY c.updated_at DESC
                         LIMIT $maximum;
                        """;
                    Add(command, "$maximum", maximum);
                    await using var reader = await command.ExecuteReaderAsync(token)
                        .ConfigureAwait(false);
                    while (await reader.ReadAsync(token).ConfigureAwait(false))
                    {
                        var turnCount = reader.GetInt32(4);
                        var completed = reader.IsDBNull(5) ? 0 : reader.GetInt32(5);
                        var failed = reader.IsDBNull(6) ? 0 : reader.GetInt32(6);
                        rows.Add(new ReplayCaseSummary(
                            reader.GetString(0),
                            reader.GetString(1),
                            FromUnixSeconds(reader.GetDouble(2)),
                            FromUnixSeconds(reader.GetDouble(3)),
                            turnCount,
                            completed,
                            failed,
                            reader.GetString(7),
                            reader.GetString(8),
                            reader.GetString(9),
                            turnCount > 0 && completed == turnCount));
                    }

                    return rows;
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<RecordedReplayCase?> LoadReplayCaseAsync(
        string caseId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(caseId);
        var summary = (await ListReplayCasesAsync(500, cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(value => string.Equals(value.CaseId, caseId, StringComparison.Ordinal));
        if (summary is null)
        {
            return null;
        }

        return await ExecuteReadAsync<RecordedReplayCase?>(
            async (connection, token) =>
            {
                using var snapshot = connection.BeginTransaction(deferred: true);
                var providers = new Dictionary<string, List<ReplayProviderRequestRecord>>(StringComparer.Ordinal);
                await using (var providerCommand = connection.CreateCommand())
                {
                    providerCommand.Transaction = snapshot;
                    providerCommand.CommandText = """
                    SELECT
                        p.turn_id, p.id, p.request_ordinal, p.provider, p.model,
                        p.provider_api_mode, p.request_manifest_hash, p.input_messages_hash,
                        p.prompt_manifest_hash, p.tool_catalog_hash, p.policy_hash,
                        p.response_hash, p.input_tokens, p.output_tokens, p.cache_read_tokens,
                        p.cache_write_tokens, p.latency_ms, p.success, p.status_code
                      FROM agent_replay_provider_requests p
                      JOIN agent_replay_turns t ON t.id=p.turn_id
                     WHERE t.case_id=$case_id
                     ORDER BY t.turn_ordinal, p.request_ordinal
                     LIMIT 32768;
                    """;
                    Add(providerCommand, "$case_id", caseId.Trim());
                    await using var reader = await providerCommand.ExecuteReaderAsync(token)
                        .ConfigureAwait(false);
                    while (await reader.ReadAsync(token).ConfigureAwait(false))
                    {
                        var turnId = reader.GetString(0);
                        if (!providers.TryGetValue(turnId, out var list))
                        {
                            list = [];
                            providers.Add(turnId, list);
                        }

                        list.Add(new ReplayProviderRequestRecord(
                            reader.GetString(1),
                            reader.GetInt32(2),
                            reader.GetString(3),
                            reader.GetString(4),
                            reader.GetString(5),
                            reader.GetString(6),
                            reader.GetString(7),
                            reader.GetString(8),
                            reader.GetString(9),
                            reader.GetString(10),
                            reader.GetString(11),
                            reader.GetInt64(12),
                            reader.GetInt64(13),
                            reader.GetInt64(14),
                            reader.GetInt64(15),
                            reader.GetInt64(16),
                            reader.GetInt64(17) != 0,
                            reader.GetString(18)));
                    }
                }

                var tools = new Dictionary<string, List<ReplayToolRecord>>(StringComparer.Ordinal);
                await using (var toolCommand = connection.CreateCommand())
                {
                    toolCommand.Transaction = snapshot;
                    toolCommand.CommandText = """
                    SELECT
                        x.turn_id, x.tool_ordinal, x.tool_name, x.input_hash,
                        x.output_hash, x.policy_decision, x.policy_hash,
                        x.external_fixture_hash, x.latency_ms, x.risk, x.success
                      FROM agent_replay_tools x
                      JOIN agent_replay_turns t ON t.id=x.turn_id
                     WHERE t.case_id=$case_id
                     ORDER BY t.turn_ordinal, x.tool_ordinal
                     LIMIT 131072;
                    """;
                    Add(toolCommand, "$case_id", caseId.Trim());
                    await using var reader = await toolCommand.ExecuteReaderAsync(token)
                        .ConfigureAwait(false);
                    while (await reader.ReadAsync(token).ConfigureAwait(false))
                    {
                        var turnId = reader.GetString(0);
                        if (!tools.TryGetValue(turnId, out var list))
                        {
                            list = [];
                            tools.Add(turnId, list);
                        }

                        list.Add(new ReplayToolRecord(
                            reader.GetInt32(1),
                            reader.GetString(2),
                            reader.GetString(3),
                            reader.GetString(4),
                            reader.GetString(5),
                            reader.GetString(6),
                            reader.GetString(7),
                            reader.GetInt64(8),
                            ReadReplayRisk(reader.GetInt32(9)),
                            reader.GetInt64(10) != 0));
                    }
                }

                var turns = new List<ReplayTurnRecord>();
                await using (var turnCommand = connection.CreateCommand())
                {
                    turnCommand.Transaction = snapshot;
                    turnCommand.CommandText = """
                    SELECT
                        id, turn_ordinal, turn_id_hash, clock_utc_ticks, random_seed,
                        provider, model, provider_api_mode, prompt_manifest_hash,
                        tool_catalog_hash, policy_hash, output_hash, status, status_code,
                        success, is_user_correction, input_tokens, output_tokens,
                        cache_read_tokens, cache_write_tokens, latency_ms, risk
                      FROM agent_replay_turns
                     WHERE case_id=$case_id
                     ORDER BY turn_ordinal
                     LIMIT 1024;
                    """;
                    Add(turnCommand, "$case_id", caseId.Trim());
                    await using var reader = await turnCommand.ExecuteReaderAsync(token)
                        .ConfigureAwait(false);
                    while (await reader.ReadAsync(token).ConfigureAwait(false))
                    {
                        var turnId = reader.GetString(0);
                        turns.Add(new ReplayTurnRecord
                        {
                            TurnId = turnId,
                            Ordinal = reader.GetInt32(1),
                            TurnIdHash = reader.GetString(2),
                            ClockUtcTicks = reader.GetInt64(3),
                            RandomSeed = reader.GetInt32(4),
                            Provider = reader.GetString(5),
                            Model = reader.GetString(6),
                            ProviderApiMode = reader.GetString(7),
                            PromptManifestHash = reader.GetString(8),
                            ToolCatalogHash = reader.GetString(9),
                            PolicyHash = reader.GetString(10),
                            OutputHash = reader.GetString(11),
                            Status = ReadReplayStatus(reader.GetString(12)),
                            StatusCode = reader.GetString(13),
                            Success = reader.GetInt64(14) != 0,
                            IsUserCorrection = reader.GetInt64(15) != 0,
                            InputTokens = reader.GetInt64(16),
                            OutputTokens = reader.GetInt64(17),
                            CacheReadTokens = reader.GetInt64(18),
                            CacheWriteTokens = reader.GetInt64(19),
                            LatencyMilliseconds = reader.GetInt64(20),
                            Risk = ReadReplayRisk(reader.GetInt32(21)),
                            ProviderRequests = providers.TryGetValue(turnId, out var requests)
                                ? requests
                                : Array.Empty<ReplayProviderRequestRecord>(),
                            Tools = tools.TryGetValue(turnId, out var recordedTools)
                                ? recordedTools
                                : Array.Empty<ReplayToolRecord>(),
                        });
                    }
                }

                snapshot.Commit();
                return new RecordedReplayCase(summary, turns);
            },
            cancellationToken).ConfigureAwait(false);
    }

    public Task<ReplayForkResult> ForkReplayAsync(
        ReplayForkRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.CaseId);
        if (request.FromTurnOrdinal <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(request.FromTurnOrdinal));
        }

        ThrowIfReadOnly();
        return ExecuteWriteAsync(
            async (connection, transaction, token) =>
            {
                await using (var exists = connection.CreateCommand())
                {
                    exists.Transaction = transaction;
                    exists.CommandText = """
                        SELECT COUNT(*)
                          FROM agent_replay_turns
                         WHERE case_id=$case_id
                           AND turn_ordinal=$turn_ordinal
                           AND status='completed';
                        """;
                    Add(exists, "$case_id", request.CaseId.Trim());
                    Add(exists, "$turn_ordinal", request.FromTurnOrdinal);
                    if (Convert.ToInt32(
                            await exists.ExecuteScalarAsync(token).ConfigureAwait(false),
                            CultureInfo.InvariantCulture) != 1)
                    {
                        return new ReplayForkResult(
                            false,
                            null,
                            "fork_turn_unavailable",
                            request.FromTurnOrdinal);
                    }
                }

                var forkId = Guid.NewGuid().ToString("N");
                await using var insert = connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO agent_replay_forks (
                        id, case_id, from_turn_ordinal, variant_label, created_at
                    ) VALUES (
                        $id, $case_id, $from_turn_ordinal, $variant_label, $created_at
                    );
                    """;
                Add(insert, "$id", forkId);
                Add(insert, "$case_id", request.CaseId.Trim());
                Add(insert, "$from_turn_ordinal", request.FromTurnOrdinal);
                Add(insert, "$variant_label", ReplayPrivacy.BoundedCode(request.VariantLabel));
                Add(insert, "$created_at", UnixTimeNow());
                await insert.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                return new ReplayForkResult(true, forkId, "created", request.FromTurnOrdinal);
            },
            cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await _disposeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            lock (_readLifecycleGate)
            {
                _disposing = true;
            }

            await DrainConcurrentReadsAsync().ConfigureAwait(false);
            await _connectionGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!ReadOnly
                    && string.Equals(JournalMode, "wal", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        await using var checkpoint = _connection.CreateCommand();
                        checkpoint.CommandText = "PRAGMA wal_checkpoint(PASSIVE)";
                        await checkpoint.ExecuteNonQueryAsync().ConfigureAwait(false);
                    }
                    catch (SqliteException)
                    {
                    }
                }

                await _connection.DisposeAsync().ConfigureAwait(false);
                using var pooledReadKey = new SqliteConnection(_readConnectionString);
                SqliteConnection.ClearPool(pooledReadKey);
                _disposed = true;
            }
            finally
            {
                _connectionGate.Release();
            }
        }
        finally
        {
            _disposeGate.Release();
        }
    }

    internal static string SanitizeFtsQuery(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return string.Empty;
        }

        query = query[..Math.Min(query.Length, MaxFtsQueryCharacters)];
        var quotedParts = new List<string>();
        var pieces = new StringBuilder(query.Length);
        for (var index = 0; index < query.Length;)
        {
            if (query[index] != '"')
            {
                pieces.Append(query[index++]);
                continue;
            }

            var end = query.IndexOf('"', index + 1);
            if (end < 0)
            {
                pieces.Append(' ');
                index++;
                continue;
            }

            quotedParts.Add(query[index..(end + 1)]);
            pieces.Append('\0').Append('Q').Append(quotedParts.Count - 1).Append('\0');
            index = end + 1;
        }

        var sanitized = StripFts5SpecialCharacters(pieces.ToString());
        sanitized = Regex.Replace(sanitized, "\\*+", "*");
        sanitized = Regex.Replace(sanitized, @"(^|\s)\*", "$1");
        sanitized = Regex.Replace(
            sanitized.Trim(),
            @"^(AND|OR|NOT)\b\s*",
            string.Empty,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        sanitized = Regex.Replace(
            sanitized.Trim(),
            @"\s+(AND|OR|NOT)\s*$",
            string.Empty,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        sanitized = Regex.Replace(
            sanitized,
            @"\b(\w+(?:[._-]\w+)+)\b",
            "\"$1\"",
            RegexOptions.CultureInvariant);
        for (var index = 0; index < quotedParts.Count; index++)
        {
            sanitized = sanitized.Replace(
                $"\0Q{index}\0",
                quotedParts[index],
                StringComparison.Ordinal);
        }

        return sanitized.Trim();
    }

    private static string StripFts5SpecialCharacters(string value)
    {
        var sanitized = new StringBuilder(value.Length);
        foreach (var character in value)
        {
            sanitized.Append(Fts5SpecialCharacters.Contains(character) ? ' ' : character);
        }

        return sanitized.ToString();
    }

    private async Task InitializeAsync(CancellationToken cancellationToken)
    {
        JournalMode = await ApplyWalWithFallbackAsync(cancellationToken);
        await using (var pragmas = _connection.CreateCommand())
        {
            pragmas.CommandText = string.Equals(
                JournalMode,
                "wal",
                StringComparison.OrdinalIgnoreCase)
                ? """
                    PRAGMA foreign_keys=ON;
                    PRAGMA busy_timeout=1000;
                    PRAGMA synchronous=NORMAL;
                    PRAGMA wal_autocheckpoint=1000;
                    """
                : """
                    PRAGMA foreign_keys=ON;
                    PRAGMA busy_timeout=1000;
                    PRAGMA synchronous=FULL;
                    """;
            await pragmas.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        using var transaction = _connection.BeginTransaction(deferred: false);
        try
        {
            await ExecuteSchemaCommandAsync(
                _connection,
                transaction,
                SchemaSql,
                cancellationToken).ConfigureAwait(false);

            var currentVersion = await ReadSchemaVersionAsync(
                _connection,
                transaction,
                cancellationToken).ConfigureAwait(false);
            if (currentVersion > SchemaVersion)
            {
                throw new InvalidOperationException(
                    $"State database schema v{currentVersion} is newer than supported v{SchemaVersion}.");
            }

            await EnsureColumnAsync(
                _connection,
                transaction,
                "sessions",
                "profile_name",
                "TEXT",
                cancellationToken).ConfigureAwait(false);
            await EnsureColumnAsync(
                _connection,
                transaction,
                "sessions",
                "compression_ineffective_count",
                "INTEGER NOT NULL DEFAULT 0",
                cancellationToken).ConfigureAwait(false);
            await EnsureColumnAsync(
                _connection,
                transaction,
                "sessions",
                "last_activity_at",
                "REAL",
                cancellationToken).ConfigureAwait(false);
            await EnsureColumnAsync(
                _connection,
                transaction,
                "sessions",
                "last_activity_description",
                "TEXT",
                cancellationToken).ConfigureAwait(false);
            await EnsureColumnAsync(
                _connection,
                transaction,
                "sessions",
                "last_activity_provenance",
                "TEXT",
                cancellationToken).ConfigureAwait(false);
            await EnsureColumnAsync(
                _connection,
                transaction,
                "sessions",
                "pinned",
                "INTEGER NOT NULL DEFAULT 0",
                cancellationToken).ConfigureAwait(false);
            await EnsureColumnAsync(
                _connection,
                transaction,
                "sessions",
                "sidebar_read",
                "INTEGER NOT NULL DEFAULT 1",
                cancellationToken).ConfigureAwait(false);
            await EnsureColumnAsync(
                _connection,
                transaction,
                "sessions",
                "sidebar_archived",
                "INTEGER NOT NULL DEFAULT 0",
                cancellationToken).ConfigureAwait(false);
            await EnsureColumnAsync(
                _connection,
                transaction,
                "sessions",
                "pinned_order",
                "INTEGER",
                cancellationToken).ConfigureAwait(false);
            await EnsureColumnAsync(
                _connection,
                transaction,
                "sessions",
                "manual_order",
                "INTEGER",
                cancellationToken).ConfigureAwait(false);
            await EnsureColumnAsync(_connection, transaction, "sessions", "project_id", "TEXT", cancellationToken)
                .ConfigureAwait(false);
            await EnsureColumnAsync(
                _connection,
                transaction,
                "messages",
                "api_content",
                "TEXT",
                cancellationToken).ConfigureAwait(false);
            await EnsureActiveSessionTitleIndexAsync(
                _connection,
                transaction,
                cancellationToken).ConfigureAwait(false);
            await EnsureSessionModelUsageV22Async(
                _connection,
                transaction,
                cancellationToken).ConfigureAwait(false);
            await EnsureProactivePlatformMessageIdUniqueIndexAsync(
                _connection,
                transaction,
                cancellationToken).ConfigureAwait(false);

            await ExecuteSchemaCommandAsync(
                _connection,
                transaction,
                "UPDATE messages SET active=1 WHERE active IS NULL",
                cancellationToken).ConfigureAwait(false);
            await ExecuteSchemaCommandAsync(
                _connection,
                transaction,
                FtsSql,
                cancellationToken).ConfigureAwait(false);

            await using (var version = _connection.CreateCommand())
            {
                version.Transaction = transaction;
                version.CommandText = """
                    UPDATE schema_version SET version=$version;
                    INSERT INTO schema_version(version)
                    SELECT $version WHERE NOT EXISTS (SELECT 1 FROM schema_version);
                    """;
                Add(version, "$version", SchemaVersion);
                await version.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            transaction.Commit();
        }
        catch
        {
            try
            {
                transaction.Rollback();
            }
            catch (SqliteException)
            {
            }

            throw;
        }
    }

    private static async Task<int> ReadSchemaVersionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COALESCE(MAX(version), 0) FROM schema_version";
        return Convert.ToInt32(
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            CultureInfo.InvariantCulture);
    }

    private static async Task EnsureActiveSessionTitleIndexAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var inspect = connection.CreateCommand();
        inspect.Transaction = transaction;
        inspect.CommandText = """
            SELECT sql FROM sqlite_master
            WHERE type='index' AND name='idx_sessions_title_unique'
            """;
        var definition = Convert.ToString(
            await inspect.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            CultureInfo.InvariantCulture);
        if (!string.IsNullOrWhiteSpace(definition)
            && definition.Contains("archived", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        await ExecuteSchemaCommandAsync(
            connection,
            transaction,
            """
                DROP INDEX IF EXISTS idx_sessions_title_unique;
                CREATE UNIQUE INDEX idx_sessions_title_unique
                    ON sessions(title) WHERE title IS NOT NULL AND archived=0;
                """,
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task EnsureProactivePlatformMessageIdUniqueIndexAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var inspect = connection.CreateCommand();
        inspect.Transaction = transaction;
        inspect.CommandText = """
            SELECT sql FROM sqlite_master
            WHERE type='index' AND name='idx_messages_proactive_platform_msg_id_unique'
            """;
        var definition = Convert.ToString(
            await inspect.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            CultureInfo.InvariantCulture);
        if (!string.IsNullOrWhiteSpace(definition)
            && definition.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        await ExecuteSchemaCommandAsync(
            connection,
            transaction,
            """
                UPDATE messages
                SET platform_message_id=NULL
                WHERE platform_message_id GLOB 'proactive-*'
                  AND id NOT IN (
                      SELECT MIN(id)
                      FROM messages
                      WHERE platform_message_id GLOB 'proactive-*'
                      GROUP BY session_id, platform_message_id
                  );

                DROP INDEX IF EXISTS idx_messages_proactive_platform_msg_id_unique;
                CREATE UNIQUE INDEX idx_messages_proactive_platform_msg_id_unique
                    ON messages(session_id, platform_message_id)
                    WHERE platform_message_id GLOB 'proactive-*';
                """,
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task EnsureColumnAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string table,
        string column,
        string declaration,
        CancellationToken cancellationToken)
    {
        await using (var lookup = connection.CreateCommand())
        {
            lookup.Transaction = transaction;
            lookup.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name=$column";
            Add(lookup, "$column", column);
            var exists = Convert.ToInt64(
                await lookup.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                CultureInfo.InvariantCulture) != 0;
            if (exists)
            {
                return;
            }
        }

        await ExecuteSchemaCommandAsync(
            connection,
            transaction,
            $"ALTER TABLE \"{table}\" ADD COLUMN \"{column}\" {declaration}",
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task EnsureSessionModelUsageV22Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var lookup = connection.CreateCommand();
        lookup.Transaction = transaction;
        lookup.CommandText = """
            SELECT COALESCE(MAX(pk), 0)
            FROM pragma_table_info('session_model_usage')
            WHERE name='task'
            """;
        var taskPrimaryKeyOrdinal = Convert.ToInt64(
            await lookup.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            CultureInfo.InvariantCulture);
        if (taskPrimaryKeyOrdinal > 0)
        {
            return;
        }

        await ExecuteSchemaCommandAsync(
            connection,
            transaction,
            "ALTER TABLE session_model_usage RENAME TO session_model_usage_v21",
            cancellationToken).ConfigureAwait(false);
        await ExecuteSchemaCommandAsync(
            connection,
            transaction,
            SessionModelUsageV22TableSql,
            cancellationToken).ConfigureAwait(false);
        await ExecuteSchemaCommandAsync(
            connection,
            transaction,
            """
            INSERT INTO session_model_usage (
                session_id, model, billing_provider, billing_base_url, billing_mode, task,
                api_call_count, input_tokens, output_tokens, cache_read_tokens,
                cache_write_tokens, reasoning_tokens, estimated_cost_usd, actual_cost_usd,
                cost_status, cost_source, first_seen, last_seen
            )
            SELECT
                session_id, model, COALESCE(billing_provider, ''),
                COALESCE(billing_base_url, ''), COALESCE(billing_mode, ''), '',
                COALESCE(api_call_count, 0), COALESCE(input_tokens, 0),
                COALESCE(output_tokens, 0), COALESCE(cache_read_tokens, 0),
                COALESCE(cache_write_tokens, 0), COALESCE(reasoning_tokens, 0),
                COALESCE(estimated_cost_usd, 0), COALESCE(actual_cost_usd, 0),
                cost_status, cost_source, first_seen, last_seen
            FROM session_model_usage_v21
            """,
            cancellationToken).ConfigureAwait(false);
        await ExecuteSchemaCommandAsync(
            connection,
            transaction,
            "DROP TABLE session_model_usage_v21",
            cancellationToken).ConfigureAwait(false);
        await ExecuteSchemaCommandAsync(
            connection,
            transaction,
            SessionModelUsageIndexSql,
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task ExecuteSchemaCommandAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> ApplyWalWithFallbackAsync(CancellationToken cancellationToken)
    {
        var current = await ReadJournalModeCoreAsync(cancellationToken);
        if (string.Equals(current, "wal", StringComparison.OrdinalIgnoreCase))
        {
            return "wal";
        }

        try
        {
            await using var wal = _connection.CreateCommand();
            wal.CommandText = "PRAGMA journal_mode=WAL";
            return NormalizeJournalMode(await wal.ExecuteScalarAsync(cancellationToken)) ?? "wal";
        }
        catch (SqliteException exception) when (IsWalIncompatibility(exception))
        {
            var onDisk = await ReadJournalModeCoreAsync(cancellationToken);
            if (SqliteJournalModePolicy.DecideWalFallback(onDisk)
                is not SqliteJournalFallbackAction.SwitchToDelete)
            {
                throw;
            }

            return await SqliteJournalModePolicy.SwitchToDeleteWithoutWaitingAsync(
                    _connection,
                    cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task<string?> ReadJournalModeCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var command = _connection.CreateCommand();
            command.CommandText = "PRAGMA journal_mode";
            return NormalizeJournalMode(await command.ExecuteScalarAsync(cancellationToken));
        }
        catch (SqliteException)
        {
            return null;
        }
    }

    private bool CanUseConcurrentReads
        => !ReadOnly
           && string.Equals(JournalMode, "wal", StringComparison.OrdinalIgnoreCase);

    private async Task<T> ExecuteReadAsync<T>(
        Func<SqliteConnection, CancellationToken, Task<T>> action,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        ThrowIfDisposingOrDisposed();

        if (!CanUseConcurrentReads)
        {
            return await ExecuteSerializedReadAsync(action, cancellationToken)
                .ConfigureAwait(false);
        }

        BeginConcurrentRead();
        try
        {
            await using var connection = new SqliteConnection(_readConnectionString);
            try
            {
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                await ConfigureReadConnectionAsync(connection, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (SqliteException)
            {
                return await ExecuteSerializedReadAsync(action, cancellationToken)
                    .ConfigureAwait(false);
            }

            return await action(connection, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            EndConcurrentRead();
        }
    }

    private async Task<T> ExecuteSerializedReadAsync<T>(
        Func<SqliteConnection, CancellationToken, Task<T>> action,
        CancellationToken cancellationToken)
    {
        await _connectionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return await action(_connection, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _connectionGate.Release();
        }
    }

    private static async Task ConfigureReadConnectionAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using var pragmas = connection.CreateCommand();
        pragmas.CommandText = """
            PRAGMA query_only=ON;
            PRAGMA foreign_keys=ON;
            PRAGMA busy_timeout=2000;
            """;
        await pragmas.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string BuildConcurrentReadConnectionString(string databasePath)
        => new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = true,
            DefaultTimeout = 2,
            ForeignKeys = true,
        }.ToString();

    private void BeginConcurrentRead()
    {
        lock (_readLifecycleGate)
        {
            if (_disposing || _disposed)
            {
                throw new ObjectDisposedException(nameof(SessionDb));
            }

            if (_activeConcurrentReads == 0)
            {
                _readDrainCompletion = null;
            }

            _activeConcurrentReads++;
        }
    }

    private void EndConcurrentRead()
    {
        TaskCompletionSource<bool>? drainCompletion = null;
        lock (_readLifecycleGate)
        {
            _activeConcurrentReads--;
            if (_activeConcurrentReads == 0)
            {
                drainCompletion = _readDrainCompletion;
            }
        }

        drainCompletion?.TrySetResult(true);
    }

    private Task DrainConcurrentReadsAsync()
    {
        lock (_readLifecycleGate)
        {
            if (_activeConcurrentReads == 0)
            {
                return Task.CompletedTask;
            }

            _readDrainCompletion ??= new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            return _readDrainCompletion.Task;
        }
    }

    private void ThrowIfDisposingOrDisposed()
    {
        lock (_readLifecycleGate)
        {
            if (_disposing || _disposed)
            {
                throw new ObjectDisposedException(nameof(SessionDb));
            }
        }
    }

    private async Task<T> ExecuteWriteAsync<T>(
        Func<SqliteConnection, SqliteTransaction, CancellationToken, Task<T>> action,
        CancellationToken cancellationToken,
        TimeSpan? lockPatience = null)
    {
        ArgumentNullException.ThrowIfNull(action);
        ThrowIfDisposingOrDisposed();
        var patience = lockPatience ?? RoutineWriteLockPatience;
        if (patience <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(lockPatience));
        }

        using var span = _telemetry?.StartSpan(
            StandardEventKind.Database,
            "database.write",
            attributes: new Dictionary<string, object?> { ["read_only"] = ReadOnly });
        SqliteException? lastBusy = null;
        var lockWait = Stopwatch.StartNew();
        var retryNumber = 0;
        while (true)
        {
            SqliteException? busy = null;
            var rebuiltFts = false;
            var queueWait = Stopwatch.StartNew();
            await _connectionGate.WaitAsync(cancellationToken);
            queueWait.Stop();
            _telemetry?.RecordMetric(
                StandardMetricKind.QueueWaitMs,
                queueWait.Elapsed.TotalMilliseconds,
                new Dictionary<string, object?> { ["operation"] = "database.write" });
            try
            {
                using var transaction = _connection.BeginTransaction(deferred: false);
                try
                {
                    var result = await action(_connection, transaction, cancellationToken);
                    transaction.Commit();
                    span?.SetOutcome("ok");
                    return result;
                }
                catch
                {
                    try
                    {
                        transaction.Rollback();
                    }
                    catch (SqliteException)
                    {
                    }

                    throw;
                }
            }
            catch (SqliteException exception) when (IsBusy(exception))
            {
                busy = exception;
                lastBusy = exception;
            }
            catch (SqliteException exception) when (
                IsFtsWriteCorruption(exception)
                && Interlocked.CompareExchange(ref _ftsRuntimeRebuildAttempted, 1, 0) == 0)
            {
                rebuiltFts = await TryRebuildFtsCoreAsync(cancellationToken).ConfigureAwait(false);
                if (!rebuiltFts)
                {
                    span?.Fail(exception);
                    throw;
                }
            }
            catch (Exception exception)
            {
                span?.Fail(exception);
                throw;
            }
            finally
            {
                _connectionGate.Release();
            }

            if (rebuiltFts)
            {
                continue;
            }

            if (busy is null || lockWait.Elapsed >= patience)
            {
                break;
            }

            retryNumber++;
            _telemetry?.RecordMetric(
                StandardMetricKind.RetryCount,
                1,
                new Dictionary<string, object?>
                {
                    ["component"] = "database",
                    ["retry.number"] = retryNumber,
                });
            await DelayForWriteLockAsync(
                    lockWait.Elapsed,
                    patience - lockWait.Elapsed,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        span?.SetOutcome("error");
        throw CreateLockPatienceException(
            "writing session storage",
            patience,
            lastBusy);
    }

    private static async Task DelayForWriteLockAsync(
        TimeSpan elapsed,
        TimeSpan remaining,
        CancellationToken cancellationToken)
    {
        var slow = elapsed >= WriteRetryFastWindow;
        var minimum = (int)(slow
            ? WriteRetrySlowMinimum.TotalMilliseconds
            : WriteRetryMinimum.TotalMilliseconds);
        var maximum = (int)(slow
            ? WriteRetrySlowMaximum.TotalMilliseconds
            : WriteRetryMaximum.TotalMilliseconds);
        var sampledMilliseconds = Random.Shared.Next(minimum, maximum + 1);
        var remainingMilliseconds = Math.Max(1, (int)Math.Ceiling(remaining.TotalMilliseconds));
        await Task.Delay(
                TimeSpan.FromMilliseconds(Math.Min(sampledMilliseconds, remainingMilliseconds)),
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static SqliteException CreateLockPatienceException(
        string operation,
        TimeSpan patience,
        SqliteException? cause)
    {
        var seconds = Math.Max(1, (int)Math.Round(patience.TotalSeconds));
        var errorCode = cause is not null && IsBusy(cause)
            ? cause.SqliteErrorCode
            : 5;
        return new SqliteException(
            $"Session storage remained busy while {operation} for {seconds} seconds. "
            + "Another LLATIA process is holding the SQLite write lock; the database is healthy. "
            + "Retry after the other process finishes its maintenance or write.",
            errorCode);
    }

    private async Task<bool> ExecuteObservationWriteAsync(
        Func<SqliteConnection, SqliteTransaction, CancellationToken, Task<bool>> action,
        CancellationToken cancellationToken,
        TimeSpan? timeBudget = null)
    {
        ArgumentNullException.ThrowIfNull(action);
        ThrowIfDisposingOrDisposed();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var totalBudget = timeBudget ?? ActivityWriteBudget;
        budget.CancelAfter(totalBudget);
        var work = Task.Run(
            async () =>
            {
                await using var connection = new SqliteConnection(
                    new SqliteConnectionStringBuilder
                    {
                        DataSource = DatabasePath,
                        Mode = SqliteOpenMode.ReadWrite,
                        Pooling = false,
                        DefaultTimeout = 1,
                        ForeignKeys = true,
                    }.ToString());
                await connection.OpenAsync(budget.Token).ConfigureAwait(false);
                await SetBusyTimeoutAsync(connection, ActivityBusyTimeout, budget.Token)
                    .ConfigureAwait(false);
                try
                {
                    using var transaction = connection.BeginTransaction(deferred: false);
                    try
                    {
                        var result = await action(connection, transaction, budget.Token)
                            .ConfigureAwait(false);
                        transaction.Commit();
                        return result;
                    }
                    catch
                    {
                        try
                        {
                            transaction.Rollback();
                        }
                        catch (SqliteException)
                        {
                        }

                        throw;
                    }
                }
                catch (SqliteException exception) when (IsBusy(exception))
                {
                    return false;
                }
            },
            CancellationToken.None);
        try
        {
            return await work.WaitAsync(totalBudget, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            budget.Cancel();
            ObserveDetachedObservationWrite(work);
            return false;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            ObserveDetachedObservationWrite(work);
            return false;
        }
    }

    private static void ObserveDetachedObservationWrite(Task work)
        => _ = work.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    private async Task<bool> HasSessionActivityLabelsAsync(
        string sessionId,
        TimeSpan timeBudget,
        CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(timeBudget);
        try
        {
            await using var connection = new SqliteConnection(
                new SqliteConnectionStringBuilder
                {
                    DataSource = DatabasePath,
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false,
                    DefaultTimeout = 1,
                    ForeignKeys = true,
                }.ToString());
            await connection.OpenAsync(budget.Token).ConfigureAwait(false);
            await SetBusyTimeoutAsync(connection, ActivityBusyTimeout, budget.Token).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT last_activity_description, last_activity_provenance
                  FROM sessions
                 WHERE id=$session_id
                """;
            Add(command, "$session_id", sessionId);
            await using var reader = await command.ExecuteReaderAsync(budget.Token).ConfigureAwait(false);
            if (!await reader.ReadAsync(budget.Token).ConfigureAwait(false))
            {
                return false;
            }

            var description = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
            var provenance = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
            return description.Length > 0
                   || !string.IsNullOrWhiteSpace(provenance)
                      && !string.Equals(
                          provenance,
                          SessionActivityProvenance.Unknown.ToWireValue(),
                          StringComparison.OrdinalIgnoreCase);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (SqliteException)
        {
            return false;
        }
    }

    private static async Task SetBusyTimeoutAsync(
        SqliteConnection connection,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA busy_timeout={(int)Math.Max(0, timeout.TotalMilliseconds)}";
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> TryRebuildFtsCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var command = _connection.CreateCommand();
            command.CommandText = "INSERT INTO messages_fts(messages_fts) VALUES('rebuild')";
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (SqliteException)
        {
            return false;
        }
    }

    private static async Task<SessionRecord?> ReadSessionCoreAsync(
        SqliteConnection connection,
        string sessionId,
        CancellationToken cancellationToken,
        SqliteTransaction? transaction = null)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT * FROM sessions WHERE id=$id";
        Add(command, "$id", sessionId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadSession(reader)
            : null;
    }

    private static async Task<IReadOnlyList<SessionRecord>> ReadChildrenCoreAsync(
        SqliteConnection connection,
        string sessionId,
        CancellationToken cancellationToken,
        SqliteTransaction? transaction = null)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT * FROM sessions WHERE parent_session_id=$id ORDER BY started_at ASC
            """;
        Add(command, "$id", sessionId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var children = new List<SessionRecord>();
        while (await reader.ReadAsync(cancellationToken))
        {
            children.Add(ReadSession(reader));
        }

        return children;
    }

    private static async Task RecountSessionCoreAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sessionId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE sessions SET
                message_count=(
                    SELECT COUNT(*) FROM messages
                    WHERE session_id=$session_id AND active=1
                ),
                tool_call_count=(
                    SELECT COALESCE(SUM(
                        CASE
                            WHEN tool_calls IS NULL THEN 0
                            WHEN json_valid(tool_calls) AND json_type(tool_calls)='array'
                                THEN json_array_length(tool_calls)
                            ELSE 1
                        END
                    ), 0)
                    FROM messages WHERE session_id=$session_id AND active=1
                )
            WHERE id=$session_id
            """;
        Add(command, "$session_id", sessionId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static SessionRecord ReadSession(SqliteDataReader reader)
    {
        return new SessionRecord
        {
            Id = RequiredString(reader, "id"),
            Source = RequiredString(reader, "source"),
            UserId = NullableString(reader, "user_id"),
            SessionKey = NullableString(reader, "session_key"),
            ChatId = NullableString(reader, "chat_id"),
            ChatType = NullableString(reader, "chat_type"),
            ThreadId = NullableString(reader, "thread_id"),
            DisplayName = NullableString(reader, "display_name"),
            OriginJson = NullableString(reader, "origin_json"),
            ExpiryFinalized = NullableInt64(reader, "expiry_finalized"),
            Model = NullableString(reader, "model"),
            ModelConfig = NullableString(reader, "model_config"),
            SystemPrompt = NullableString(reader, "system_prompt"),
            ParentSessionId = NullableString(reader, "parent_session_id"),
            StartedAt = RequiredDouble(reader, "started_at"),
            EndedAt = NullableDouble(reader, "ended_at"),
            EndReason = NullableString(reader, "end_reason"),
            MessageCount = NullableInt64(reader, "message_count"),
            ToolCallCount = NullableInt64(reader, "tool_call_count"),
            InputTokens = NullableInt64(reader, "input_tokens"),
            OutputTokens = NullableInt64(reader, "output_tokens"),
            CacheReadTokens = NullableInt64(reader, "cache_read_tokens"),
            CacheWriteTokens = NullableInt64(reader, "cache_write_tokens"),
            ReasoningTokens = NullableInt64(reader, "reasoning_tokens"),
            Cwd = NullableString(reader, "cwd"),
            GitBranch = NullableString(reader, "git_branch"),
            GitRepoRoot = NullableString(reader, "git_repo_root"),
            BillingProvider = NullableString(reader, "billing_provider"),
            BillingBaseUrl = NullableString(reader, "billing_base_url"),
            BillingMode = NullableString(reader, "billing_mode"),
            EstimatedCostUsd = NullableDouble(reader, "estimated_cost_usd"),
            ActualCostUsd = NullableDouble(reader, "actual_cost_usd"),
            CostStatus = NullableString(reader, "cost_status"),
            CostSource = NullableString(reader, "cost_source"),
            PricingVersion = NullableString(reader, "pricing_version"),
            Title = NullableString(reader, "title"),
            LastActivityAt = NullableDoubleIfPresent(reader, "last_activity_at"),
            LastActivityDescription = NullableStringIfPresent(reader, "last_activity_description"),
            LastActivityProvenance = ParseSessionActivityProvenance(
                NullableStringIfPresent(reader, "last_activity_provenance")),
            ApiCallCount = NullableInt64(reader, "api_call_count"),
            HandoffState = NullableString(reader, "handoff_state"),
            HandoffPlatform = NullableString(reader, "handoff_platform"),
            HandoffError = NullableString(reader, "handoff_error"),
            CompressionFailureCooldownUntil = NullableDouble(reader, "compression_failure_cooldown_until"),
            CompressionFailureError = NullableString(reader, "compression_failure_error"),
            CompressionFallbackStreak = RequiredInt64(reader, "compression_fallback_streak"),
            CompressionIneffectiveCount = Int64IfPresent(reader, "compression_ineffective_count"),
            ProfileName = NullableStringIfPresent(reader, "profile_name"),
            RewindCount = RequiredInt64(reader, "rewind_count"),
            Archived = RequiredInt64(reader, "archived"),
            Pinned = Int64IfPresent(reader, "pinned"),
            SidebarRead = Int64IfPresent(reader, "sidebar_read", defaultValue: 1),
            SidebarArchived = Int64IfPresent(reader, "sidebar_archived"),
            PinnedOrder = NullableInt64IfPresent(reader, "pinned_order"),
            ManualOrder = NullableInt64IfPresent(reader, "manual_order"),
            ProjectId = NullableStringIfPresent(reader, "project_id"),
        };
    }

    private static MessageRecord ReadMessage(SqliteDataReader reader)
    {
        return new MessageRecord
        {
            Id = RequiredInt64(reader, "id"),
            SessionId = RequiredString(reader, "session_id"),
            Role = RequiredString(reader, "role"),
            Content = NullableString(reader, "content"),
            ToolCallId = NullableString(reader, "tool_call_id"),
            ToolCalls = NullableString(reader, "tool_calls"),
            ToolName = NullableString(reader, "tool_name"),
            EffectDisposition = NullableString(reader, "effect_disposition"),
            Timestamp = RequiredDouble(reader, "timestamp"),
            TokenCount = NullableInt64(reader, "token_count"),
            FinishReason = NullableString(reader, "finish_reason"),
            Reasoning = NullableString(reader, "reasoning"),
            ReasoningContent = NullableString(reader, "reasoning_content"),
            ReasoningDetails = NullableString(reader, "reasoning_details"),
            CodexReasoningItems = NullableString(reader, "codex_reasoning_items"),
            CodexMessageItems = NullableString(reader, "codex_message_items"),
            PlatformMessageId = NullableString(reader, "platform_message_id"),
            Observed = NullableInt64(reader, "observed"),
            Active = RequiredInt64(reader, "active"),
            Compacted = RequiredInt64(reader, "compacted"),
            ApiContent = NullableStringIfPresent(reader, "api_content"),
        };
    }

    private static SessionModelUsageRecord ReadSessionModelUsage(SqliteDataReader reader)
    {
        return new SessionModelUsageRecord
        {
            SessionId = RequiredString(reader, "session_id"),
            Model = RequiredString(reader, "model"),
            BillingProvider = RequiredString(reader, "billing_provider"),
            BillingBaseUrl = RequiredString(reader, "billing_base_url"),
            BillingMode = RequiredString(reader, "billing_mode"),
            Task = RequiredString(reader, "task"),
            ApiCallCount = RequiredInt64(reader, "api_call_count"),
            InputTokens = RequiredInt64(reader, "input_tokens"),
            OutputTokens = RequiredInt64(reader, "output_tokens"),
            CacheReadTokens = RequiredInt64(reader, "cache_read_tokens"),
            CacheWriteTokens = RequiredInt64(reader, "cache_write_tokens"),
            ReasoningTokens = RequiredInt64(reader, "reasoning_tokens"),
            EstimatedCostUsd = RequiredDouble(reader, "estimated_cost_usd"),
            ActualCostUsd = RequiredDouble(reader, "actual_cost_usd"),
            CostStatus = NullableString(reader, "cost_status"),
            CostSource = NullableString(reader, "cost_source"),
            FirstSeen = NullableDouble(reader, "first_seen"),
            LastSeen = NullableDouble(reader, "last_seen"),
        };
    }

    private static void BindSession(SqliteCommand command, SessionRecord session)
    {
        Add(command, "$id", session.Id);
        Add(command, "$source", session.Source);
        Add(command, "$user_id", session.UserId);
        Add(command, "$session_key", session.SessionKey);
        Add(command, "$chat_id", session.ChatId);
        Add(command, "$chat_type", session.ChatType);
        Add(command, "$thread_id", session.ThreadId);
        Add(command, "$display_name", session.DisplayName);
        Add(command, "$origin_json", session.OriginJson);
        Add(command, "$expiry_finalized", session.ExpiryFinalized);
        Add(command, "$model", session.Model);
        Add(command, "$model_config", session.ModelConfig);
        Add(command, "$system_prompt", session.SystemPrompt);
        Add(command, "$parent_session_id", session.ParentSessionId);
        Add(command, "$started_at", session.StartedAt);
        Add(command, "$ended_at", session.EndedAt);
        Add(command, "$end_reason", session.EndReason);
        Add(command, "$message_count", session.MessageCount);
        Add(command, "$tool_call_count", session.ToolCallCount);
        Add(command, "$input_tokens", session.InputTokens);
        Add(command, "$output_tokens", session.OutputTokens);
        Add(command, "$cache_read_tokens", session.CacheReadTokens);
        Add(command, "$cache_write_tokens", session.CacheWriteTokens);
        Add(command, "$reasoning_tokens", session.ReasoningTokens);
        Add(command, "$cwd", session.Cwd);
        Add(command, "$git_branch", session.GitBranch);
        Add(command, "$git_repo_root", session.GitRepoRoot);
        Add(command, "$billing_provider", session.BillingProvider);
        Add(command, "$billing_base_url", session.BillingBaseUrl);
        Add(command, "$billing_mode", session.BillingMode);
        Add(command, "$estimated_cost_usd", session.EstimatedCostUsd);
        Add(command, "$actual_cost_usd", session.ActualCostUsd);
        Add(command, "$cost_status", session.CostStatus);
        Add(command, "$cost_source", session.CostSource);
        Add(command, "$pricing_version", session.PricingVersion);
        Add(command, "$title", session.Title);
        Add(command, "$last_activity_at", session.LastActivityAt);
        Add(command, "$last_activity_description", session.LastActivityDescription);
        Add(command, "$last_activity_provenance", session.LastActivityProvenance.ToWireValue());
        Add(command, "$api_call_count", session.ApiCallCount);
        Add(command, "$handoff_state", session.HandoffState);
        Add(command, "$handoff_platform", session.HandoffPlatform);
        Add(command, "$handoff_error", session.HandoffError);
        Add(command, "$compression_failure_cooldown_until", session.CompressionFailureCooldownUntil);
        Add(command, "$compression_failure_error", session.CompressionFailureError);
        Add(command, "$compression_fallback_streak", session.CompressionFallbackStreak);
        Add(command, "$compression_ineffective_count", session.CompressionIneffectiveCount);
        Add(command, "$profile_name", session.ProfileName);
        Add(command, "$rewind_count", session.RewindCount);
    }

    private static PreparedMessageAppend PrepareMessageAppend(MessageDraft message)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentException.ThrowIfNullOrWhiteSpace(message.SessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(message.Role);

        var payload = message with
        {
            Content = ScrubSurrogates(message.Content),
            ToolName = ScrubSurrogates(message.ToolName),
            Timestamp = message.Timestamp ?? UnixTimeNow(),
            Reasoning = ScrubSurrogates(message.Reasoning),
            ReasoningContent = ScrubSurrogates(message.ReasoningContent),
            ApiContent = ScrubSurrogates(message.ApiContent),
        };
        return new PreparedMessageAppend(payload, CountToolCalls(payload.ToolCalls));
    }

    private static void BindMessage(SqliteCommand command, MessageDraft message)
    {
        Add(command, "$session_id", message.SessionId);
        Add(command, "$role", message.Role);
        Add(command, "$content", ScrubSurrogates(message.Content));
        Add(command, "$tool_call_id", message.ToolCallId);
        Add(command, "$tool_calls", message.ToolCalls);
        Add(command, "$tool_name", ScrubSurrogates(message.ToolName));
        Add(command, "$effect_disposition", message.EffectDisposition);
        Add(command, "$timestamp", message.Timestamp ?? UnixTimeNow());
        Add(command, "$token_count", message.TokenCount);
        Add(command, "$finish_reason", message.FinishReason);
        Add(command, "$reasoning", ScrubSurrogates(message.Reasoning));
        Add(command, "$reasoning_content", ScrubSurrogates(message.ReasoningContent));
        Add(command, "$reasoning_details", message.ReasoningDetails);
        Add(command, "$codex_reasoning_items", message.CodexReasoningItems);
        Add(command, "$codex_message_items", message.CodexMessageItems);
        Add(command, "$platform_message_id", message.PlatformMessageId);
        Add(command, "$observed", message.Observed ? 1 : 0);
        Add(command, "$active", message.Active ? 1 : 0);
        Add(command, "$compacted", message.Compacted ? 1 : 0);
        Add(command, "$api_content", ScrubSurrogates(message.ApiContent));
    }

    private static void BindMessage(SqliteCommand command, MessageRecord message)
    {
        Add(command, "$id", message.Id);
        Add(command, "$session_id", message.SessionId);
        Add(command, "$role", message.Role);
        Add(command, "$content", ScrubSurrogates(message.Content));
        Add(command, "$tool_call_id", message.ToolCallId);
        Add(command, "$tool_calls", message.ToolCalls);
        Add(command, "$tool_name", ScrubSurrogates(message.ToolName));
        Add(command, "$effect_disposition", message.EffectDisposition);
        Add(command, "$timestamp", message.Timestamp);
        Add(command, "$token_count", message.TokenCount);
        Add(command, "$finish_reason", message.FinishReason);
        Add(command, "$reasoning", ScrubSurrogates(message.Reasoning));
        Add(command, "$reasoning_content", ScrubSurrogates(message.ReasoningContent));
        Add(command, "$reasoning_details", message.ReasoningDetails);
        Add(command, "$codex_reasoning_items", message.CodexReasoningItems);
        Add(command, "$codex_message_items", message.CodexMessageItems);
        Add(command, "$platform_message_id", message.PlatformMessageId);
        Add(command, "$observed", message.Observed);
        Add(command, "$active", message.Active);
        Add(command, "$compacted", message.Compacted);
        Add(command, "$api_content", ScrubSurrogates(message.ApiContent));
    }

    private static int CountToolCalls(string? toolCalls)
    {
        if (string.IsNullOrWhiteSpace(toolCalls))
        {
            return 0;
        }

        try
        {
            using var json = JsonDocument.Parse(toolCalls);
            return json.RootElement.ValueKind == JsonValueKind.Array
                ? json.RootElement.GetArrayLength()
                : 1;
        }
        catch (JsonException)
        {
            return 1;
        }
    }

    private static string? ScrubSurrogates(string? value)
    {
        if (value is null)
        {
            return null;
        }

        StringBuilder? scrubbed = null;
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (!char.IsSurrogate(character))
            {
                scrubbed?.Append(character);
                continue;
            }

            if (char.IsHighSurrogate(character)
                && index + 1 < value.Length
                && char.IsLowSurrogate(value[index + 1]))
            {
                if (scrubbed is not null)
                {
                    scrubbed.Append(character).Append(value[index + 1]);
                }

                index++;
                continue;
            }

            scrubbed ??= new StringBuilder(value.Length)
                .Append(value, 0, index);
            scrubbed.Append('\uFFFD');
        }

        return scrubbed?.ToString() ?? value;
    }

    private static bool IsBranch(SessionRecord session)
    {
        if (string.IsNullOrWhiteSpace(session.ModelConfig))
        {
            return false;
        }

        try
        {
            using var json = JsonDocument.Parse(session.ModelConfig);
            return json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("_branched_from", out var branch)
                && branch.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static JsonObject? ParseTranscriptEventPayload(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(value) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task InsertTranscriptEventCoreAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        SemanticTranscriptEventDraft transcriptEvent,
        CancellationToken cancellationToken)
    {
        await using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO transcript_events (
                session_id, event_key, event_kind, turn_id, block_id, tool_call_id,
                message_row_id, parent_message_row_id, payload_json, timestamp
            ) VALUES (
                $session_id, $event_key, $event_kind, $turn_id, $block_id, $tool_call_id,
                $message_row_id, $parent_message_row_id, $payload_json, $timestamp
            )
            ON CONFLICT(session_id, event_key) DO NOTHING
            """;
        Add(insert, "$session_id", transcriptEvent.SessionId);
        Add(insert, "$event_key", transcriptEvent.EventKey);
        Add(insert, "$event_kind", transcriptEvent.Kind.ToWireName());
        Add(insert, "$turn_id", transcriptEvent.TurnId);
        Add(insert, "$block_id", transcriptEvent.BlockId);
        Add(insert, "$tool_call_id", transcriptEvent.ToolCallId);
        Add(insert, "$message_row_id", transcriptEvent.MessageRowId);
        Add(insert, "$parent_message_row_id", transcriptEvent.ParentMessageRowId);
        Add(insert, "$payload_json", transcriptEvent.Payload?.ToJsonString());
        Add(insert, "$timestamp", transcriptEvent.Timestamp ?? UnixTimeNow());
        await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void Add(SqliteCommand command, string name, object? value)
    {
        command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }

    private static string RequiredString(SqliteDataReader reader, string name)
    {
        return Convert.ToString(reader.GetValue(reader.GetOrdinal(name)), CultureInfo.InvariantCulture)
            ?? string.Empty;
    }

    private static string? NullableString(SqliteDataReader reader, string name)
    {
        return NullableString(reader, reader.GetOrdinal(name));
    }

    private static string? NullableString(SqliteDataReader reader, int ordinal)
    {
        return reader.IsDBNull(ordinal)
            ? null
            : Convert.ToString(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
    }

    private static string? NullableStringIfPresent(SqliteDataReader reader, string name)
    {
        for (var ordinal = 0; ordinal < reader.FieldCount; ordinal++)
        {
            if (string.Equals(reader.GetName(ordinal), name, StringComparison.OrdinalIgnoreCase))
            {
                return NullableString(reader, ordinal);
            }
        }

        return null;
    }

    private static long RequiredInt64(SqliteDataReader reader, string name)
    {
        return Convert.ToInt64(reader.GetValue(reader.GetOrdinal(name)), CultureInfo.InvariantCulture);
    }

    private static long Int64IfPresent(SqliteDataReader reader, string name, long defaultValue = 0)
    {
        for (var ordinal = 0; ordinal < reader.FieldCount; ordinal++)
        {
            if (string.Equals(reader.GetName(ordinal), name, StringComparison.OrdinalIgnoreCase))
            {
                return reader.IsDBNull(ordinal)
                    ? defaultValue
                    : Convert.ToInt64(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
            }
        }

        return defaultValue;
    }

    private static long? NullableInt64IfPresent(SqliteDataReader reader, string name)
    {
        for (var ordinal = 0; ordinal < reader.FieldCount; ordinal++)
        {
            if (string.Equals(reader.GetName(ordinal), name, StringComparison.OrdinalIgnoreCase))
            {
                return reader.IsDBNull(ordinal)
                    ? null
                    : Convert.ToInt64(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
            }
        }

        return null;
    }

    private static long? NullableInt64(SqliteDataReader reader, string name)
    {
        var ordinal = reader.GetOrdinal(name);
        return reader.IsDBNull(ordinal)
            ? null
            : Convert.ToInt64(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
    }

    private static double RequiredDouble(SqliteDataReader reader, string name)
    {
        return Convert.ToDouble(reader.GetValue(reader.GetOrdinal(name)), CultureInfo.InvariantCulture);
    }

    private static double? NullableDouble(SqliteDataReader reader, string name)
    {
        var ordinal = reader.GetOrdinal(name);
        return reader.IsDBNull(ordinal)
            ? null
            : Convert.ToDouble(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
    }

    private static double? NullableDoubleIfPresent(SqliteDataReader reader, string name)
    {
        for (var ordinal = 0; ordinal < reader.FieldCount; ordinal++)
        {
            if (string.Equals(reader.GetName(ordinal), name, StringComparison.OrdinalIgnoreCase))
            {
                return reader.IsDBNull(ordinal)
                    ? null
                    : Convert.ToDouble(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
            }
        }

        return null;
    }

    private static SessionActivityProvenance ParseSessionActivityProvenance(string? value)
        => SessionActivityProvenanceWire.Parse(value);

    private static string? NormalizeJournalMode(object? value)
    {
        return Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim().ToLowerInvariant();
    }

    private static bool IsBusy(SqliteException exception)
    {
        return exception.SqliteErrorCode is 5 or 6
            || exception.SqliteExtendedErrorCode is 5 or 6;
    }

    internal static bool IsFtsWriteCorruption(SqliteException exception)
    {
        if (exception.SqliteErrorCode == 11 || exception.SqliteExtendedErrorCode == 11)
        {
            return true;
        }

        var message = exception.Message;
        return message.Contains("fts5", StringComparison.OrdinalIgnoreCase)
            && (message.Contains("corrupt", StringComparison.OrdinalIgnoreCase)
                || message.Contains("malformed", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsWalIncompatibility(SqliteException exception)
    {
        return WalIncompatibilityMarkers.Any(
            marker => exception.Message.Contains(marker, StringComparison.OrdinalIgnoreCase));
    }

    private static double UnixTimeNow()
    {
        return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d;
    }

    private static DateTimeOffset FromUnixSeconds(double value)
        => DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Round(value * 1000d));

    private static ReplayCaptureStatus ReadReplayStatus(string value)
        => value switch
        {
            "completed" => ReplayCaptureStatus.Completed,
            "failed" => ReplayCaptureStatus.Failed,
            "incomplete" => ReplayCaptureStatus.Incomplete,
            _ => ReplayCaptureStatus.Recording,
        };

    private static ReplayRiskBand ReadReplayRisk(int value)
        => value switch
        {
            (int)ReplayRiskBand.Medium => ReplayRiskBand.Medium,
            (int)ReplayRiskBand.High => ReplayRiskBand.High,
            (int)ReplayRiskBand.Critical => ReplayRiskBand.Critical,
            _ => ReplayRiskBand.Low,
        };

    private static void ValidateReplayHandle(ReplayCaptureHandle handle)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handle.CaseId);
        ArgumentException.ThrowIfNullOrWhiteSpace(handle.TurnId);
        if (handle.TurnOrdinal <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(handle.TurnOrdinal));
        }
    }

    private static void ValidateReplayHash(
        string value,
        string parameterName,
        bool allowEmpty = false)
    {
        if (allowEmpty && string.IsNullOrEmpty(value))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(value)
            || value.Length is < 32 or > 128
            || value.Any(character => !Uri.IsHexDigit(character)))
        {
            throw new ArgumentException("Replay fingerprints must be bounded hexadecimal hashes.", parameterName);
        }
    }

    private static double ToUnixSeconds(DateTimeOffset value)
        => value.ToUnixTimeMilliseconds() / 1000d;

    private static string GenerateUndoToken()
        => Guid.NewGuid().ToString("N")[..12].ToUpperInvariant();

    private readonly record struct PreparedMessageAppend(
        MessageDraft Message,
        int ToolCallCount);

    private void ThrowIfReadOnly()
    {
        ThrowIfDisposingOrDisposed();
        if (ReadOnly)
        {
            throw new InvalidOperationException("This SessionDb was opened read-only.");
        }
    }
}
