
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using LiteDB;
using LLATIA.Core.Ai;
using LLATIA.Core.Events;
using LLATIA.Core.Memory.MemoryGraph;
using LLATIA.Core.Memory.TemporalGraph;

namespace LLATIA.Core.Memory;

public enum SemanticMemoryKind
{
    Entity = 0,
    Fact = 1,
    Summary = 2,
    Preference = 3
}

public sealed class ChatLogEntry
{
    public ObjectId Id { get; set; } = ObjectId.NewObjectId();
    public string ConversationId { get; set; } = "default";
    public ChatRole Role { get; set; }
    public string Content { get; set; } = string.Empty;
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;

    public int TokenEstimate { get; set; }
}

public sealed class SemanticMemoryRecord
{
    public ObjectId Id { get; set; } = ObjectId.NewObjectId();
    public SemanticMemoryKind Kind { get; set; }

    public string Key { get; set; } = string.Empty;

    public string Content { get; set; } = string.Empty;

    public List<string> Keywords { get; set; } = new();

    public string? ConversationId { get; set; }

    public string? OriginSessionId { get; set; }

    public double Importance { get; set; } = 1.0;

    public float[]? Embedding { get; set; }

    public string? EmbeddingModelId { get; set; }

    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime LastAccessedUtc { get; set; } = DateTime.UtcNow;

    public ObjectId? SourceMessageId { get; set; }


    public MemoryLayer Layer { get; set; } = MemoryLayer.Semantic;

    public double Confidence { get; set; } = 1.0;

    public MemoryVisibility Visibility { get; set; } = MemoryVisibility.Normal;

    public MemoryTrust Trust { get; set; } = MemoryTrust.Normal;

    public DateTime? ExpiresUtc { get; set; }

    public List<string> Tags { get; set; } = new();

    public string? ConflictGroupId { get; set; }


    public string? TemporalSubject { get; set; }

    public string? TemporalPredicate { get; set; }

    public string? TemporalValue { get; set; }

    public string? TemporalType { get; set; }

    public DateTime? ValidFromUtc { get; set; }

    public DateTime? ValidToUtc { get; set; }

    public DateTime? SupersededUtc { get; set; }

    public string? SupersededByMemoryId { get; set; }

    public string? PromotedFromId { get; set; }

    public int SchemaVersion { get; set; } = 1;

    public List<string> SourceMessageIds { get; set; } = new();
    public string? SourceTraceId { get; set; }
    public string? SourceArtifactId { get; set; }

    public string? SourceUrl { get; set; }

    public string? ExtractionVersion { get; set; }

    public MemoryProvenance? Provenance { get; set; }


    public string? SourceTurnId { get; set; }

    public string? SourceHash { get; set; }

    public MemoryEpistemicKind EpistemicKind { get; set; } = MemoryEpistemicKind.Unknown;

    public MemorySensitivity Sensitivity { get; set; } = MemorySensitivity.Normal;

    public List<string> CausalParentMemoryIds { get; set; } = new();

    public bool IsFrozen { get; set; }

    public MemoryLifecycleState LifecycleState { get; set; } = MemoryLifecycleState.Active;
    public DateTime? InvalidatedUtc { get; set; }
    public string? InvalidationReason { get; set; }

    [BsonIgnore] public string MemoryScope => string.IsNullOrWhiteSpace(ConversationId) ? "global" : ConversationId!;

    [BsonIgnore] public bool IsExpired => ExpiresUtc is { } x && x <= DateTime.UtcNow;
}

public sealed record MemoryWipePreview(int ChatMessages, int SemanticMemories);

public sealed record MemoryWipeResult(
    string UndoToken,
    DateTime ExpiresUtc,
    string BackupPath,
    int ChatMessages,
    int SemanticMemories);

public sealed record MemoryWipeUndoResult(
    bool Restored,
    string Message,
    int ChatMessages,
    int SemanticMemories);

public sealed class MemoryWipeSnapshotRecord
{
    public ObjectId Id { get; set; } = ObjectId.NewObjectId();
    public string Token { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresUtc { get; set; } = DateTime.UtcNow.AddMinutes(30);
    public string BackupPath { get; set; } = string.Empty;
    public List<ChatLogEntry> ChatEntries { get; set; } = new();
    public List<SemanticMemoryRecord> SemanticEntries { get; set; } = new();
}

internal sealed class MemoryWipeBackupFile
{
    public int SchemaVersion { get; set; } = 1;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresUtc { get; set; }
    public string UndoToken { get; set; } = string.Empty;
    public int ChatMessages { get; set; }
    public int SemanticMemories { get; set; }
    public List<ChatLogEntry> ChatEntries { get; set; } = new();
    public List<SemanticMemoryRecord> SemanticEntries { get; set; } = new();
}

public sealed class MemoryStore : IDisposable
{
    public const string ChatCollection = "chat_messages";
    public const string SemanticCollection = "semantic_memory";
    private const string WipeSnapshotsCollection = "memory_wipe_snapshots";
    private static readonly JsonSerializerOptions WipeBackupJson = CreateWipeBackupJsonOptions();

    private readonly LiteDatabase _db;
    private readonly ReaderWriterLockSlim _gate = new(LockRecursionPolicy.NoRecursion);
    private readonly IDomainEventBus? _bus;
    private readonly string _databasePath;
    private long _semanticRevision;
    private bool _disposed;

    public long SemanticRevision => Interlocked.Read(ref _semanticRevision);

    public MemoryStore(string databasePath, IDomainEventBus? bus = null)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
            throw new ArgumentException("Database path is required.", nameof(databasePath));
        _bus = bus;
        _databasePath = Path.GetFullPath(databasePath);

        var dir = Path.GetDirectoryName(_databasePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var connection = new ConnectionString
        {
            Filename = _databasePath,
            Connection = ConnectionType.Shared,
            Upgrade = true
        };

        _db = new LiteDatabase(connection, new BsonMapper());
        InitializeIndexes();
    }

    private void InitializeIndexes()
    {
        var chat = _db.GetCollection<ChatLogEntry>(ChatCollection);
        chat.EnsureIndex(x => x.ConversationId);
        chat.EnsureIndex(x => x.TimestampUtc);

        var semantic = _db.GetCollection<SemanticMemoryRecord>(SemanticCollection);
        semantic.EnsureIndex(x => x.Keywords);
        semantic.EnsureIndex(x => x.Tags);
        semantic.EnsureIndex(x => x.Kind);
        semantic.EnsureIndex(x => x.ConversationId);
        semantic.EnsureIndex(x => x.Key);
        semantic.EnsureIndex(x => x.OriginSessionId);
        semantic.EnsureIndex(x => x.CreatedUtc);
        semantic.EnsureIndex(x => x.Layer);
        semantic.EnsureIndex(x => x.ExpiresUtc);
        semantic.EnsureIndex(x => x.TemporalSubject);
        semantic.EnsureIndex(x => x.TemporalPredicate);
        semantic.EnsureIndex(x => x.ValidFromUtc);
        semantic.EnsureIndex(x => x.ValidToUtc);
        semantic.EnsureIndex(x => x.SupersededUtc);

        semantic.EnsureIndex(x => x.Trust);
        semantic.EnsureIndex("ProvCreatedBy", "$.Provenance.CreatedBy");
        semantic.EnsureIndex("ProvTaskId", "$.Provenance.TaskId");
        semantic.EnsureIndex("ProvArtifactId", "$.Provenance.ArtifactId");
        semantic.EnsureIndex(x => x.SourceHash);
        semantic.EnsureIndex(x => x.EpistemicKind);
        semantic.EnsureIndex(x => x.Sensitivity);
        semantic.EnsureIndex(x => x.LifecycleState);
        semantic.EnsureIndex(x => x.IsFrozen);

        var wipe = _db.GetCollection<MemoryWipeSnapshotRecord>(WipeSnapshotsCollection);
        wipe.EnsureIndex(x => x.Token, unique: true);
        wipe.EnsureIndex(x => x.ExpiresUtc);

        TemporalMemoryGraphStorage.EnsureIndexes(_db);
        CausalMemoryGraphStorage.EnsureIndexes(_db);

        var causalScopes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var record in semantic.FindAll())
        {
            var needsUpdate = record.SchemaVersion < 4
                || string.IsNullOrWhiteSpace(record.SourceHash)
                || record.EpistemicKind == MemoryEpistemicKind.Unknown;
            CausalMemoryGraphStorage.NormalizeRecord(record);
            if (needsUpdate) semantic.Update(record);
            causalScopes.Add(CausalMemoryGraphStorage.ScopeOf(record.ConversationId));
        }
        foreach (var scope in causalScopes)
            CausalMemoryGraphStorage.RebuildScopeLocked(_db, scope);
    }

    public T Read<T>(Func<LiteDatabase, T> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        _gate.EnterReadLock();
        try { return read(_db); }
        finally { _gate.ExitReadLock(); }
    }

    public void Write(Action<LiteDatabase> write)
    {
        ArgumentNullException.ThrowIfNull(write);
        _gate.EnterWriteLock();
        try { write(_db); }
        finally { _gate.ExitWriteLock(); }
    }

    public T Write<T>(Func<LiteDatabase, T> write)
    {
        ArgumentNullException.ThrowIfNull(write);
        _gate.EnterWriteLock();
        try { return write(_db); }
        finally { _gate.ExitWriteLock(); }
    }

    public Task<T> ReadAsync<T>(Func<LiteDatabase, T> read, CancellationToken ct = default)
        => Task.Run(() => Read(read), ct);

    public Task WriteAsync(Action<LiteDatabase> write, CancellationToken ct = default)
        => Task.Run(() => Write(write), ct);

    public Task<T> WriteAsync<T>(Func<LiteDatabase, T> write, CancellationToken ct = default)
        => Task.Run(() => Write(write), ct);


    public Task AppendMessageAsync(ChatLogEntry entry, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.TokenEstimate <= 0) entry.TokenEstimate = EstimateTokens(entry.Content);
        return WriteAsync(db => { db.GetCollection<ChatLogEntry>(ChatCollection).Insert(entry); }, ct);
    }

    public Task<List<ChatLogEntry>> GetRecentMessagesAsync(
        string conversationId, int limit, CancellationToken ct = default)
    {
        if (limit <= 0) return Task.FromResult(new List<ChatLogEntry>());
        return ReadAsync(db =>
        {
            var col = db.GetCollection<ChatLogEntry>(ChatCollection);
            var recent = col.Query()
                .Where(x => x.ConversationId == conversationId)
                .OrderByDescending(x => x.TimestampUtc)
                .Limit(limit)
                .ToList();
            recent.Reverse();
            return recent;
        }, ct);
    }

    public async Task UpsertSemanticMemoryAsync(SemanticMemoryRecord record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        CausalMemoryGraphStorage.NormalizeRecord(record);
        var isNew = await WriteAsync(db =>
        {
            var col = db.GetCollection<SemanticMemoryRecord>(SemanticCollection);
            var existed = col.Exists(x => x.Id == record.Id);
            if (!existed && !TemporalMemoryGraphStorage.HasProjection(record) && !string.IsNullOrEmpty(record.Key))
            {
                var existing = col.Query()
                    .Where(x => x.Kind == record.Kind
                                && x.Key == record.Key
                                && x.ConversationId == record.ConversationId)
                    .FirstOrDefault();
                if (existing is not null)
                {
                    record.Id = existing.Id;
                    record.CreatedUtc = existing.CreatedUtc;
                    existed = true;
                }
            }
            var owns = db.BeginTrans();
            try
            {
                col.Upsert(record);
                TemporalMemoryGraphStorage.ProjectLocked(db, record);
                CausalMemoryGraphStorage.ProjectLocked(db, record);
                if (owns) db.Commit();
                return !existed;
            }
            catch
            {
                if (owns) db.Rollback();
                throw;
            }
        }, ct).ConfigureAwait(false);

        AdvanceSemanticRevision();
        PublishLifecycle(isNew, record);
    }

    private void PublishLifecycle(bool isNew, SemanticMemoryRecord r)
    {
        if (_bus is null) return;
        try
        {
            if (isNew)
                _bus.Publish(new MemoryCreatedEvent(r.Layer.ToString(), r.Kind.ToString(), r.OriginSessionId) { Source = "Memory", CorrelationId = r.OriginSessionId });
            else
                _bus.Publish(new MemoryUpdatedEvent(r.Layer.ToString(), r.Kind.ToString(), r.OriginSessionId) { Source = "Memory", CorrelationId = r.OriginSessionId });

            if (isNew && r.Provenance is { } prov)
                _bus.Publish(new MemoryProvenanceAttachedEvent(prov.CreatedBy.ToString(), prov.Sources.Count, r.Layer.ToString()) { Source = "Memory", CorrelationId = r.OriginSessionId });
            else if (isNew)
                _bus.Publish(new MemoryProvenanceMissingEvent("upsert") { Source = "Memory", CorrelationId = r.OriginSessionId });
        }
        catch {                                                        }
    }

    public async Task UpdateEmbeddingAsync(ObjectId id, float[]? embedding, string? embeddingModelId, CancellationToken ct = default)
    {
        var changed = await WriteAsync(db =>
        {
            var col = db.GetCollection<SemanticMemoryRecord>(SemanticCollection);
            var rec = col.FindById(id);
            if (rec is null) return false;
            rec.Embedding = embedding;
            rec.EmbeddingModelId = embeddingModelId;
            col.Update(rec);
            return true;
        }, ct).ConfigureAwait(false);
        if (changed) AdvanceSemanticRevision();
    }

    public Task<List<SemanticMemoryRecord>> FindSemanticCandidatesAsync(
        IReadOnlyList<string> terms, string? conversationId, int cap, CancellationToken ct = default, bool includeGlobal = true)
    {
        ArgumentNullException.ThrowIfNull(terms);
        return ReadAsync(db =>
        {
            var col = db.GetCollection<SemanticMemoryRecord>(SemanticCollection);
            var byId = new Dictionary<ObjectId, SemanticMemoryRecord>();

            foreach (var term in terms)
            {
                if (byId.Count >= cap) break;
                foreach (var rec in col.Find(x => x.Keywords.Contains(term)))
                {
                    if (conversationId is not null)
                    {
                        if (rec.ConversationId is null)
                        {
                            if (!includeGlobal) continue;
                        }
                        else if (!string.Equals(rec.ConversationId, conversationId, StringComparison.Ordinal))
                        {
                            continue;
                        }
                    }
                    else if (rec.ConversationId is null && !includeGlobal)
                    {
                        continue;
                    }
                    byId[rec.Id] = rec;
                    if (byId.Count >= cap) break;
                }
            }

            if (byId.Count < cap && terms.Any(MemoryText.ContainsCjk))
            {
                const int LegacyCjkScanCap = 5_000;
                var requested = new HashSet<string>(terms, StringComparer.Ordinal);
                var q = conversationId is null
                    ? includeGlobal
                        ? col.Query()
                        : col.Query().Where(x => x.ConversationId != null)
                    : includeGlobal
                        ? col.Query().Where(x => x.ConversationId == null || x.ConversationId == conversationId)
                        : col.Query().Where(x => x.ConversationId == conversationId);
                var legacyRows = q
                    .OrderByDescending(x => x.CreatedUtc)
                    .Limit(LegacyCjkScanCap)
                    .ToList();
                foreach (var rec in legacyRows)
                {
                    if (byId.ContainsKey(rec.Id)) continue;
                    var currentTerms = MemoryText.ExtractTerms(
                        string.IsNullOrEmpty(rec.Key) ? rec.Content : rec.Key + " " + rec.Content);
                    if (!currentTerms.Any(requested.Contains)) continue;
                    rec.Keywords = currentTerms;
                    byId[rec.Id] = rec;
                    if (byId.Count >= cap) break;
                }
            }
            return byId.Values.ToList();
        }, ct);
    }

    public Task<List<SemanticMemoryRecord>> GetSemanticForScopeAsync(
        string? conversationId, int cap, CancellationToken ct = default, bool includeGlobal = true)
    {
        if (cap <= 0) return Task.FromResult(new List<SemanticMemoryRecord>());
        return ReadAsync(db =>
        {
            var col = db.GetCollection<SemanticMemoryRecord>(SemanticCollection);
            var q = conversationId is null
                ? includeGlobal
                    ? col.Query()
                    : col.Query().Where(x => x.ConversationId != null)
                : includeGlobal
                    ? col.Query().Where(x => x.ConversationId == null || x.ConversationId == conversationId)
                    : col.Query().Where(x => x.ConversationId == conversationId);
            return q.Limit(cap).ToList();
        }, ct);
    }

    public Task TouchAccessedAsync(IReadOnlyList<ObjectId> ids, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count == 0) return Task.CompletedTask;
        return WriteAsync(db =>
        {
            var col = db.GetCollection<SemanticMemoryRecord>(SemanticCollection);
            var now = DateTime.UtcNow;
            foreach (var id in ids)
            {
                var rec = col.FindById(id);
                if (rec is null) continue;
                rec.LastAccessedUtc = now;
                col.Update(rec);
            }
        }, ct);
    }

    public async Task DeleteConversationAsync(string conversationId, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(conversationId)) return;
        var removed = await WriteAsync(db =>
        {
            db.GetCollection<ChatLogEntry>(ChatCollection).DeleteMany(x => x.ConversationId == conversationId);
            var semantic = db.GetCollection<SemanticMemoryRecord>(SemanticCollection);
            var ids = semantic.Find(x => x.ConversationId == conversationId).Select(x => x.Id).ToList();
            var count = semantic.DeleteMany(x => x.ConversationId == conversationId);
            foreach (var id in ids)
            {
                CausalMemoryGraphStorage.RemoveMemoryLocked(db, id);
                TemporalMemoryGraphStorage.RemoveMemoryLocked(db, id, pruneNodes: false);
            }
            TemporalMemoryGraphStorage.RemoveScopeLocked(db, conversationId);
            CausalMemoryGraphStorage.RemoveScopeLocked(db, conversationId);
            return count;
        }, ct).ConfigureAwait(false);
        if (removed > 0) AdvanceSemanticRevision();
    }

    public async Task DeleteConversationsAndMemoryScopesAsync(
        IEnumerable<string>? conversationIds,
        IEnumerable<string>? memoryScopeIds,
        CancellationToken ct = default)
    {
        var conversations = new HashSet<string>(
            (conversationIds ?? Array.Empty<string>())
                .Where(static x => !string.IsNullOrWhiteSpace(x))
                .Select(static x => x.Trim()),
            StringComparer.Ordinal);
        var scopes = new HashSet<string>(
            (memoryScopeIds ?? Array.Empty<string>())
                .Where(static x => !string.IsNullOrWhiteSpace(x))
                .Select(static x => x.Trim()),
            StringComparer.Ordinal);

        if (conversations.Count == 0 && scopes.Count == 0) return;

        var removed = await WriteAsync(db =>
        {
            var chat = db.GetCollection<ChatLogEntry>(ChatCollection);
            var semantic = db.GetCollection<SemanticMemoryRecord>(SemanticCollection);

            if (conversations.Count > 0)
                chat.DeleteMany(x => conversations.Contains(x.ConversationId));

            var doomed = semantic.Find(x =>
                (x.ConversationId != null && (scopes.Contains(x.ConversationId) || conversations.Contains(x.ConversationId))) ||
                (x.OriginSessionId != null && conversations.Contains(x.OriginSessionId))).ToList();
            var count = 0;
            foreach (var record in doomed)
            {
                CausalMemoryGraphStorage.RemoveMemoryLocked(db, record.Id);
                if (semantic.Delete(record.Id)) count++;
                TemporalMemoryGraphStorage.RemoveMemoryLocked(db, record.Id, restoreSuperseded: true);
            }
            foreach (var scope in scopes) TemporalMemoryGraphStorage.RemoveScopeLocked(db, scope);
            foreach (var conversation in conversations) TemporalMemoryGraphStorage.RemoveScopeLocked(db, conversation);
            foreach (var scope in scopes) CausalMemoryGraphStorage.RemoveScopeLocked(db, scope);
            foreach (var conversation in conversations) CausalMemoryGraphStorage.RemoveScopeLocked(db, conversation);
            return count;
        }, ct).ConfigureAwait(false);
        if (removed > 0) AdvanceSemanticRevision();
    }


    public Task TruncateHistoryFromMessageIdAsync(
        string sessionId, string targetMessageId, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(sessionId) || string.IsNullOrWhiteSpace(targetMessageId))
            return Task.CompletedTask;

        return WriteAsync(db =>
        {
            ObjectId targetId;
            try { targetId = new ObjectId(targetMessageId); }
            catch { return; }

            var col = db.GetCollection<ChatLogEntry>(ChatCollection);
            var target = col.FindById(targetId);
            if (target is null || !string.Equals(target.ConversationId, sessionId, StringComparison.Ordinal))
                return;

            var cutoff = target.TimestampUtc;
            col.DeleteMany(x => x.ConversationId == sessionId && x.TimestampUtc >= cutoff);
        }, ct);
    }

    public async Task EvictVectorsAfterTimestampAsync(
        string sessionId, DateTime cutoffTimestamp, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(sessionId)) return;
        var removed = await WriteAsync(db =>
        {
            var semantic = db.GetCollection<SemanticMemoryRecord>(SemanticCollection);
            var doomed = semantic.Find(x => x.OriginSessionId == sessionId && x.CreatedUtc >= cutoffTimestamp).ToList();
            foreach (var record in doomed)
            {
                CausalMemoryGraphStorage.RemoveMemoryLocked(db, record.Id);
                semantic.Delete(record.Id);
                TemporalMemoryGraphStorage.RemoveMemoryLocked(db, record.Id, restoreSuperseded: true);
            }
            return doomed.Count;
        }, ct).ConfigureAwait(false);
        if (removed > 0) AdvanceSemanticRevision();
    }

    public async Task RollbackBranchFromMessageIdAsync(
        string sessionId, string targetMessageId, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(sessionId) || string.IsNullOrWhiteSpace(targetMessageId)) return;

        var removed = await WriteAsync(db =>
        {
            ObjectId targetId;
            try { targetId = new ObjectId(targetMessageId); }
            catch { return 0; }

            var chat = db.GetCollection<ChatLogEntry>(ChatCollection);
            var target = chat.FindById(targetId);
            if (target is null || !string.Equals(target.ConversationId, sessionId, StringComparison.Ordinal))
                return 0;

            var cutoff = target.TimestampUtc;

            var owns = db.BeginTrans();
            try
            {
                chat.DeleteMany(x => x.ConversationId == sessionId && x.TimestampUtc >= cutoff);
                var semantic = db.GetCollection<SemanticMemoryRecord>(SemanticCollection);
                var doomed = semantic.Find(x => x.OriginSessionId == sessionId && x.CreatedUtc >= cutoff).ToList();
                foreach (var record in doomed)
                {
                    CausalMemoryGraphStorage.RemoveMemoryLocked(db, record.Id);
                    semantic.Delete(record.Id);
                    TemporalMemoryGraphStorage.RemoveMemoryLocked(db, record.Id, restoreSuperseded: true);
                }
                if (owns) db.Commit();
                return doomed.Count;
            }
            catch
            {
                if (owns) db.Rollback();
                throw;
            }
        }, ct).ConfigureAwait(false);
        if (removed > 0) AdvanceSemanticRevision();
    }

    public Task<int> CountChatMessagesAsync(CancellationToken ct = default)
        => ReadAsync(db => db.GetCollection<ChatLogEntry>(ChatCollection).Count(), ct);

    public Task<int> CountSemanticMemoriesAsync(CancellationToken ct = default)
        => ReadAsync(db => db.GetCollection<SemanticMemoryRecord>(SemanticCollection).Count(), ct);

    public Task<List<SemanticMemoryRecord>> GetAllSemanticMemoriesAsync(CancellationToken ct = default)
        => ReadAsync(db => db.GetCollection<SemanticMemoryRecord>(SemanticCollection)
                             .Query()
                             .OrderByDescending(x => x.CreatedUtc)
                             .ToList(), ct);

    public Task<List<SemanticMemoryRecord>> GetSemanticMemoriesByTagAsync(
        string tag,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tag);
        return ReadAsync(db => db.GetCollection<SemanticMemoryRecord>(SemanticCollection)
            .Find(x => x.Tags.Contains(tag))
            .ToList(), ct);
    }

    public sealed record SemanticMemoryPage(List<SemanticMemoryRecord> Items, int TotalCount, int Offset);

    public Task<SemanticMemoryPage> GetSemanticPageAsync(
        int offset, int limit, MemoryLayer? layer = null, string? search = null, CancellationToken ct = default)
        => ReadAsync(db =>
        {
            const int SearchScanCap = 20_000;
            offset = Math.Max(0, offset);
            limit = Math.Clamp(limit, 1, 1000);
            var col = db.GetCollection<SemanticMemoryRecord>(SemanticCollection);

            var terms = MemoryText.ExtractTerms(search);
            if (terms.Count == 0 && string.IsNullOrWhiteSpace(search))
            {
                int total;
                List<SemanticMemoryRecord> items;
                if (layer is { } l)
                {
                    total = col.Count(x => x.Layer == l);
                    items = col.Query().Where(x => x.Layer == l)
                               .OrderByDescending(x => x.CreatedUtc).Skip(offset).Limit(limit).ToList();
                }
                else
                {
                    total = col.Count();
                    items = col.Query()
                               .OrderByDescending(x => x.CreatedUtc).Skip(offset).Limit(limit).ToList();
                }
                return new SemanticMemoryPage(items, total, offset);
            }

            var byId = new Dictionary<ObjectId, SemanticMemoryRecord>();
            foreach (var term in terms)
            {
                if (byId.Count >= SearchScanCap) break;
                foreach (var rec in col.Find(x => x.Keywords.Contains(term)))
                {
                    byId[rec.Id] = rec;
                    if (byId.Count >= SearchScanCap) break;
                }
            }
            if (byId.Count == 0 && search!.Trim().Length >= 2)
            {
                var needle = search.Trim();
                var scanned = 0;
                foreach (var rec in col.Query().OrderByDescending(x => x.CreatedUtc).ToEnumerable())
                {
                    if (++scanned > SearchScanCap) break;
                    if ((rec.Content?.Contains(needle, StringComparison.OrdinalIgnoreCase) ?? false) ||
                        (rec.Key?.Contains(needle, StringComparison.OrdinalIgnoreCase) ?? false))
                        byId[rec.Id] = rec;
                }
            }

            IEnumerable<SemanticMemoryRecord> hits = byId.Values;
            if (layer is { } lf) hits = hits.Where(x => x.Layer == lf);
            var ordered = hits.OrderByDescending(x => x.CreatedUtc).ToList();
            return new SemanticMemoryPage(ordered.Skip(offset).Take(limit).ToList(), ordered.Count, offset);
        }, ct);

    public Task<List<ChatLogEntry>> GetMessagesBeforeAsync(
        string conversationId, DateTime beforeUtc, int limit, CancellationToken ct = default)
        => ReadAsync(db =>
        {
            var page = db.GetCollection<ChatLogEntry>(ChatCollection).Query()
                .Where(x => x.ConversationId == conversationId && x.TimestampUtc < beforeUtc)
                .OrderByDescending(x => x.TimestampUtc)
                .Limit(Math.Clamp(limit, 1, 500))
                .ToList();
            page.Reverse();
            return page;
        }, ct);

    public Task<ChatLogEntry?> FindChatMessageForBranchAsync(
        string conversationId, ChatRole role, string content, DateTime? approximateUtc = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(conversationId) || string.IsNullOrEmpty(content))
            return Task.FromResult<ChatLogEntry?>(null);

        return ReadAsync(db =>
        {
            var candidates = db.GetCollection<ChatLogEntry>(ChatCollection).Query()
                .Where(x => x.ConversationId == conversationId && x.Role == role && x.Content == content)
                .ToList();

            if (candidates.Count == 0) return null;
            if (approximateUtc is not { } near)
                return candidates.OrderByDescending(x => x.TimestampUtc).FirstOrDefault();

            return candidates
                .OrderBy(x => Math.Abs((x.TimestampUtc - near).Ticks))
                .ThenByDescending(x => x.TimestampUtc)
                .FirstOrDefault();
        }, ct);
    }

    public async Task DeleteSemanticMemoryAsync(SemanticMemoryRecord record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        var removed = await WriteAsync(db =>
        {
            var collection = db.GetCollection<SemanticMemoryRecord>(SemanticCollection);
            if (!collection.Exists(x => x.Id == record.Id)) return 0;
            var owns = db.BeginTrans();
            try
            {
                CausalMemoryGraphStorage.RemoveMemoryLocked(db, record.Id);
                var count = collection.DeleteMany(x => x.Id == record.Id);
                if (count > 0) TemporalMemoryGraphStorage.RemoveMemoryLocked(db, record.Id);
                if (owns) db.Commit();
                return count;
            }
            catch
            {
                if (owns) db.Rollback();
                throw;
            }
        }, ct).ConfigureAwait(false);
        if (removed > 0) AdvanceSemanticRevision();
    }


    public Task<List<SemanticMemoryRecord>> GetByIdsAsync(IReadOnlyList<ObjectId> ids, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count == 0) return Task.FromResult(new List<SemanticMemoryRecord>());
        return ReadAsync(db =>
        {
            var col = db.GetCollection<SemanticMemoryRecord>(SemanticCollection);
            var result = new List<SemanticMemoryRecord>(ids.Count);
            foreach (var id in ids)
            {
                var rec = col.FindById(id);
                if (rec is not null) result.Add(rec);
            }
            return result;
        }, ct);
    }

    public async Task<bool> MutateSemanticMemoryAsync(ObjectId id, Action<SemanticMemoryRecord> mutate, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        var changed = await WriteAsync(db =>
        {
            var col = db.GetCollection<SemanticMemoryRecord>(SemanticCollection);
            var rec = col.FindById(id);
            if (rec is null) return false;
            var owns = db.BeginTrans();
            try
            {
                mutate(rec);
                CausalMemoryGraphStorage.NormalizeRecord(rec);
                col.Update(rec);
                TemporalMemoryGraphStorage.ProjectLocked(db, rec);
                CausalMemoryGraphStorage.ProjectLocked(db, rec);
                if (rec.LifecycleState == MemoryLifecycleState.Invalidated
                    || rec.Visibility == MemoryVisibility.Internal
                    || rec.Trust == MemoryTrust.Untrusted
                    || rec.Sensitivity >= MemorySensitivity.Sensitive)
                {
                    CausalMemoryGraphStorage.PropagateSourceUnavailableLocked(
                        db, rec.Id, "source memory was hidden, rejected, or invalidated", false);
                }
                if (owns) db.Commit();
                return true;
            }
            catch
            {
                if (owns) db.Rollback();
                throw;
            }
        }, ct).ConfigureAwait(false);
        if (changed) AdvanceSemanticRevision();
        return changed;
    }

    public async Task RestoreRecordsAsync(IReadOnlyList<SemanticMemoryRecord> records, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (records.Count == 0) return;
        await WriteAsync(db =>
        {
            var col = db.GetCollection<SemanticMemoryRecord>(SemanticCollection);
            var scopes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var rec in records)
            {
                CausalMemoryGraphStorage.NormalizeRecord(rec);
                col.Upsert(rec);
                scopes.Add(TemporalMemoryGraphStorage.ScopeOf(rec.ConversationId));
            }
            foreach (var scope in scopes) TemporalMemoryGraphStorage.RebuildScopeLocked(db, scope);
            foreach (var scope in scopes) CausalMemoryGraphStorage.RebuildScopeLocked(db, scope);
        }, ct).ConfigureAwait(false);
        AdvanceSemanticRevision();
    }

    public async Task<int> DeleteByIdsAsync(IReadOnlyList<ObjectId> ids, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count == 0) return 0;
        var removed = await WriteAsync(db =>
        {
            var col = db.GetCollection<SemanticMemoryRecord>(SemanticCollection);
            var owns = db.BeginTrans();
            try
            {
                var n = 0;
                foreach (var id in ids)
                {
                    if (!col.Exists(x => x.Id == id)) continue;
                    CausalMemoryGraphStorage.RemoveMemoryLocked(db, id);
                    if (!col.Delete(id)) continue;
                    TemporalMemoryGraphStorage.RemoveMemoryLocked(db, id);
                    n++;
                }
                if (owns) db.Commit();
                return n;
            }
            catch
            {
                if (owns) db.Rollback();
                throw;
            }
        }, ct).ConfigureAwait(false);
        if (removed > 0) AdvanceSemanticRevision();
        return removed;
    }

    public async Task<int> CleanupExpiredAsync(CancellationToken ct = default)
    {
        var affected = await WriteAsync(db =>
        {
            var col = db.GetCollection<SemanticMemoryRecord>(SemanticCollection);
            var now = DateTime.UtcNow;
            var expired = col.Find(x => x.ExpiresUtc != null).Where(x => x.ExpiresUtc <= now).ToList();
            var n = 0;
            foreach (var rec in expired)
            {
                if (rec.Layer == MemoryLayer.Working)
                {
                    CausalMemoryGraphStorage.RemoveMemoryLocked(db, rec.Id);
                    col.Delete(rec.Id);
                    TemporalMemoryGraphStorage.RemoveMemoryLocked(db, rec.Id);
                    n++;
                }
                else if (rec.Layer == MemoryLayer.Episodic && rec.Importance < 1.0 && rec.Visibility != MemoryVisibility.Internal)
                {
                    rec.Visibility = MemoryVisibility.Internal;
                    rec.LifecycleState = MemoryLifecycleState.Invalidated;
                    rec.InvalidatedUtc = now;
                    rec.InvalidationReason = "memory TTL expired";
                    CausalMemoryGraphStorage.PropagateSourceUnavailableLocked(db, rec.Id, "source memory expired", false);
                    col.Update(rec);
                    TemporalMemoryGraphStorage.ProjectLocked(db, rec);
                    n++;
                }
            }
            return n;
        }, ct).ConfigureAwait(false);

        if (affected > 0) AdvanceSemanticRevision();
        if (affected > 0 && _bus is not null)
            try { _bus.Publish(new MemoryExpiredEvent(affected) { Source = "Memory" }); } catch { }
        return affected;
    }

    public async Task PromoteAsync(ObjectId id, MemoryLayer toLayer, CancellationToken ct = default)
    {
        var from = await WriteAsync(db =>
        {
            var col = db.GetCollection<SemanticMemoryRecord>(SemanticCollection);
            var rec = col.FindById(id);
            if (rec is null || rec.Layer == toLayer) return (MemoryLayer?)null;
            var prior = rec.Layer;
            rec.PromotedFromId = $"layer:{prior}";
            rec.Layer = toLayer;
            var ttl = MemoryLayerPolicy.For(toLayer).DefaultTtl;
            if (ttl is null) rec.ExpiresUtc = null;
            else if (rec.ExpiresUtc is null) rec.ExpiresUtc = DateTime.UtcNow.Add(ttl.Value);
            if (rec.Visibility == MemoryVisibility.Internal) rec.Visibility = MemoryVisibility.Normal;
            rec.SchemaVersion = 4;
            col.Update(rec);
            TemporalMemoryGraphStorage.ProjectLocked(db, rec);
            CausalMemoryGraphStorage.ProjectLocked(db, rec);
            return prior;
        }, ct).ConfigureAwait(false);

        if (from is not null) AdvanceSemanticRevision();
        if (from is { } fromLayer && _bus is not null)
            try { _bus.Publish(new MemoryPromotedEvent(fromLayer.ToString(), toLayer.ToString()) { Source = "Memory" }); } catch { }
    }

    public Task<MemoryWipePreview> GetWipePreviewAsync(CancellationToken ct = default)
        => ReadAsync(db => new MemoryWipePreview(
            db.GetCollection<ChatLogEntry>(ChatCollection).Count(),
            db.GetCollection<SemanticMemoryRecord>(SemanticCollection).Count()), ct);

    public async Task<MemoryWipeResult> WipeAllWithUndoAsync(TimeSpan undoWindow, CancellationToken ct = default)
    {
        if (undoWindow <= TimeSpan.Zero) undoWindow = TimeSpan.FromMinutes(30);
        var result = await WriteAsync(db =>
        {
            PurgeExpiredWipeSnapshotsLocked(db, DateTime.UtcNow);

            var chat = db.GetCollection<ChatLogEntry>(ChatCollection);
            var semantic = db.GetCollection<SemanticMemoryRecord>(SemanticCollection);
            var chatEntries = chat.Query().ToList();
            var semanticEntries = semantic.Query().ToList();

            var now = DateTime.UtcNow;
            var expires = now.Add(undoWindow);
            var token = GenerateWipeUndoToken();
            var backupPath = WriteWipeBackupFile(token, now, expires, chatEntries, semanticEntries);

            var snapshot = new MemoryWipeSnapshotRecord
            {
                Token = token,
                CreatedUtc = now,
                ExpiresUtc = expires,
                BackupPath = backupPath,
                ChatEntries = chatEntries,
                SemanticEntries = semanticEntries
            };

            var owns = db.BeginTrans();
            try
            {
                db.GetCollection<MemoryWipeSnapshotRecord>(WipeSnapshotsCollection).Insert(snapshot);
                TemporalMemoryGraphStorage.ClearAllLocked(db);
                CausalMemoryGraphStorage.ClearAllLocked(db);
                semantic.DeleteAll();
                chat.DeleteAll();
                if (owns) db.Commit();
            }
            catch
            {
                if (owns) db.Rollback();
                throw;
            }

            return new MemoryWipeResult(token, expires, backupPath, chatEntries.Count, semanticEntries.Count);
        }, ct).ConfigureAwait(false);
        if (result.SemanticMemories > 0) AdvanceSemanticRevision();
        return result;
    }

    public async Task WipeAllAsync(CancellationToken ct = default)
        => await WipeAllWithUndoAsync(TimeSpan.FromMinutes(30), ct).ConfigureAwait(false);

    public async Task<MemoryWipeUndoResult> UndoWipeAsync(string undoToken, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(undoToken))
            return new MemoryWipeUndoResult(false, "Undo token is empty.", 0, 0);

        var token = undoToken.Trim();
        var result = await WriteAsync(db =>
        {
            var now = DateTime.UtcNow;
            var snapshots = db.GetCollection<MemoryWipeSnapshotRecord>(WipeSnapshotsCollection);
            var snapshot = snapshots.FindOne(x => x.Token == token);
            if (snapshot is null)
            {
                PurgeExpiredWipeSnapshotsLocked(db, now);
                return new MemoryWipeUndoResult(false, "Undo token was not found or has already been used.", 0, 0);
            }

            if (snapshot.ExpiresUtc <= now)
            {
                snapshots.Delete(snapshot.Id);
                TryDeleteFile(snapshot.BackupPath);
                return new MemoryWipeUndoResult(false, "Undo window expired; the backup snapshot was discarded.", 0, 0);
            }

            var chat = db.GetCollection<ChatLogEntry>(ChatCollection);
            var semantic = db.GetCollection<SemanticMemoryRecord>(SemanticCollection);
            var owns = db.BeginTrans();
            try
            {
                foreach (var entry in snapshot.ChatEntries) chat.Upsert(entry);
                var scopes = new HashSet<string>(StringComparer.Ordinal);
                foreach (var record in snapshot.SemanticEntries)
                {
                    CausalMemoryGraphStorage.NormalizeRecord(record);
                    semantic.Upsert(record);
                    scopes.Add(TemporalMemoryGraphStorage.ScopeOf(record.ConversationId));
                }
                foreach (var scope in scopes) TemporalMemoryGraphStorage.RebuildScopeLocked(db, scope);
                foreach (var scope in scopes) CausalMemoryGraphStorage.RebuildScopeLocked(db, scope);
                snapshots.Delete(snapshot.Id);
                if (owns) db.Commit();
            }
            catch
            {
                if (owns) db.Rollback();
                throw;
            }

            return new MemoryWipeUndoResult(true, "Memory restored from the soft-delete snapshot.",
                snapshot.ChatEntries.Count, snapshot.SemanticEntries.Count);
        }, ct).ConfigureAwait(false);
        if (result.Restored && result.SemanticMemories > 0) AdvanceSemanticRevision();
        return result;
    }

    private string WriteWipeBackupFile(
        string token,
        DateTime createdUtc,
        DateTime expiresUtc,
        List<ChatLogEntry> chatEntries,
        List<SemanticMemoryRecord> semanticEntries)
    {
        var root = Path.Combine(Path.GetDirectoryName(_databasePath) ?? AppContext.BaseDirectory, "memory-wipe-backups");
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, $"memory-wipe-{createdUtc:yyyyMMdd-HHmmss}-{token}.json");
        var tmp = path + ".tmp";
        var file = new MemoryWipeBackupFile
        {
            CreatedUtc = createdUtc,
            ExpiresUtc = expiresUtc,
            UndoToken = token,
            ChatMessages = chatEntries.Count,
            SemanticMemories = semanticEntries.Count,
            ChatEntries = chatEntries,
            SemanticEntries = semanticEntries
        };

        File.WriteAllText(tmp, System.Text.Json.JsonSerializer.Serialize(file, WipeBackupJson), new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
        return path;
    }

    private static void PurgeExpiredWipeSnapshotsLocked(LiteDatabase db, DateTime nowUtc)
    {
        var snapshots = db.GetCollection<MemoryWipeSnapshotRecord>(WipeSnapshotsCollection);
        var expired = snapshots.Find(x => x.ExpiresUtc <= nowUtc).ToList();
        foreach (var snapshot in expired)
        {
            snapshots.Delete(snapshot.Id);
            TryDeleteFile(snapshot.BackupPath);
        }
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static string GenerateWipeUndoToken()
        => Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();

    private static JsonSerializerOptions CreateWipeBackupJsonOptions()
    {
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };
        options.Converters.Add(new LiteDbObjectIdJsonConverter());
        return options;
    }

    private sealed class LiteDbObjectIdJsonConverter : JsonConverter<ObjectId>
    {
        public override ObjectId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => new(reader.GetString() ?? ObjectId.Empty.ToString());

        public override void Write(Utf8JsonWriter writer, ObjectId value, JsonSerializerOptions options)
            => writer.WriteStringValue(value.ToString());
    }

    public static int EstimateTokens(string? text)
        => string.IsNullOrEmpty(text) ? 0 : Math.Max(1, text.Length / 4);

    private void AdvanceSemanticRevision()
        => Interlocked.Increment(ref _semanticRevision);

    internal void NotifySemanticGraphMutation() => AdvanceSemanticRevision();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _gate.EnterWriteLock();
        try { _db.Dispose(); }
        finally { _gate.ExitWriteLock(); }

        _gate.Dispose();
    }
}
