
using LiteDB;

namespace LLATIA.Trust;

public enum QuarantineReason
{
    PromptInjection = 0,
    SecretOrPii = 1,
    MissingProvenance = 2,
    UnsupportedHighConfidence = 3,
    ConflictingTrustedSources = 4,
    UntrustedToolRequest = 5,
    InstructionTampering = 6,
    RepeatedlyRejected = 7,
    InvalidImport = 8,
    UnexpectedTrustEscalation = 9,
    PostStorageContamination = 10,
}

public enum QuarantineStatus
{
    Pending = 0,
    Released = 1,
    Rejected = 2,
    Expired = 3,
}

public sealed class QuarantineEntry
{
    [BsonId]
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public QuarantineReason Reason { get; set; }
    public string SourceKind { get; set; } = string.Empty;
    public string? RefId { get; set; }
    public string RedactedSummary { get; set; } = string.Empty;
    public TrustLevel Trust { get; set; } = TrustLevel.Quarantined;
    public string? CorrelationId { get; set; }
    public string? TaskId { get; set; }
    public string? Signature { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public QuarantineStatus Status { get; set; } = QuarantineStatus.Pending;
    public DateTime? ReviewedUtc { get; set; }
    public string? ReviewNote { get; set; }
}

public sealed class SuppressionRule
{
    [BsonId]
    public string Signature { get; set; } = string.Empty;

    public string Scope { get; set; } = "learning";
    public string? Note { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresUtc { get; set; } = DateTime.UtcNow.AddDays(180);
}

public sealed record QuarantineAuditEvent(
    string EventName,
    string? SourceKind = null,
    QuarantineReason? Reason = null,
    string? EntryId = null,
    bool? Released = null,
    string? CorrelationId = null,
    string? TaskId = null);

public interface IQuarantineStore
{
    string Quarantine(QuarantineEntry entry);
    bool IsQuarantined(string? refId, string? signature = null);
    IReadOnlyList<QuarantineEntry> Pending(int max = 50);
    IReadOnlyList<QuarantineEntry> Recent(int max = 100);
    bool Review(string entryId, bool release, string? note = null);
    void Suppress(string signature, string scope = "learning", string? note = null);
    bool IsSuppressed(string? signature, string scope = "learning");
    int SuppressionCount { get; }
    int PendingCount { get; }
    event Action? Changed;
    event Action<QuarantineAuditEvent>? Audited;
}

public sealed class QuarantineStore : IQuarantineStore, IDisposable
{
    private const int MaxRecentEntries = 400;
    private const int MaxSuppressions = 500;
    private const int MaxSummaryCharacters = 280;

    private readonly object _gate = new();
    private readonly LiteDatabase _database;
    private readonly string _databasePath;
    private bool _disposed;

    public QuarantineStore(string databasePath)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
        {
            throw new ArgumentException("Database path is required.", nameof(databasePath));
        }

        _databasePath = Path.GetFullPath(databasePath);
        var directory = Path.GetDirectoryName(_databasePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        _database = new LiteDatabase(
            new ConnectionString
            {
                Filename = _databasePath,
                Connection = ConnectionType.Direct,
            },
            new BsonMapper());
        lock (_gate)
        {
            _database.GetCollection<QuarantineEntry>("quarantine").EnsureIndex(entry => entry.Status);
            _database.GetCollection<SuppressionRule>("suppression").EnsureIndex(rule => rule.Scope);
        }
    }

    public event Action? Changed;
    public event Action<QuarantineAuditEvent>? Audited;

    public int ImportFrom(string legacyDatabasePath)
    {
        if (string.IsNullOrWhiteSpace(legacyDatabasePath))
        {
            return 0;
        }

        var sourcePath = Path.GetFullPath(legacyDatabasePath);
        if (string.Equals(sourcePath, _databasePath, StringComparison.OrdinalIgnoreCase)
            || !File.Exists(sourcePath))
        {
            return 0;
        }

        QuarantineEntry[] entries;
        SuppressionRule[] suppressions;
        try
        {
            using var source = new LiteDatabase(
                new ConnectionString
                {
                    Filename = sourcePath,
                    Connection = ConnectionType.Direct,
                },
                new BsonMapper());
            entries = source.GetCollection<QuarantineEntry>("quarantine").FindAll().ToArray();
            suppressions = source.GetCollection<SuppressionRule>("suppression").FindAll().ToArray();
        }
        catch
        {
            return 0;
        }

        var imported = 0;
        lock (_gate)
        {
            var quarantine = _database.GetCollection<QuarantineEntry>("quarantine");
            foreach (var entry in entries)
            {
                if (quarantine.FindById(entry.Id) is not null)
                {
                    continue;
                }

                entry.RedactedSummary = Clip(entry.RedactedSummary, MaxSummaryCharacters);
                quarantine.Insert(entry);
                imported++;
            }

            var suppression = _database.GetCollection<SuppressionRule>("suppression");
            foreach (var rule in suppressions)
            {
                var existing = suppression.FindById(rule.Signature);
                if (existing is null || existing.ExpiresUtc < rule.ExpiresUtc)
                {
                    suppression.Upsert(rule);
                    imported++;
                }
            }
        }

        if (imported > 0)
        {
            RaiseChanged();
        }

        return imported;
    }

    public int PendingCount
    {
        get
        {
            lock (_gate)
            {
                return _database.GetCollection<QuarantineEntry>("quarantine")
                    .FindAll()
                    .Count(entry => entry.Status == QuarantineStatus.Pending);
            }
        }
    }

    public int SuppressionCount
    {
        get
        {
            lock (_gate)
            {
                return _database.GetCollection<SuppressionRule>("suppression").Count();
            }
        }
    }

    public string Quarantine(QuarantineEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        entry.RedactedSummary = Clip(entry.RedactedSummary, MaxSummaryCharacters);
        lock (_gate)
        {
            var collection = _database.GetCollection<QuarantineEntry>("quarantine");
            collection.Insert(entry);
        }

        RaiseAudit(new QuarantineAuditEvent(
            "trust.quarantined",
            entry.SourceKind,
            entry.Reason,
            entry.Id,
            CorrelationId: entry.CorrelationId,
            TaskId: entry.TaskId));
        RaiseChanged();
        return entry.Id;
    }

    public bool IsQuarantined(string? refId, string? signature = null)
    {
        if (string.IsNullOrEmpty(refId) && string.IsNullOrEmpty(signature))
        {
            return false;
        }

        lock (_gate)
        {
            return _database.GetCollection<QuarantineEntry>("quarantine")
                .FindAll()
                .Any(entry => entry.Status == QuarantineStatus.Pending
                    && ((refId is not null && entry.RefId == refId)
                        || (signature is not null && entry.Signature == signature)));
        }
    }

    public IReadOnlyList<QuarantineEntry> Pending(int max = 50)
    {
        lock (_gate)
        {
            return _database.GetCollection<QuarantineEntry>("quarantine")
                .FindAll()
                .Where(entry => entry.Status == QuarantineStatus.Pending)
                .OrderByDescending(entry => entry.CreatedUtc)
                .Take(Math.Clamp(max, 1, 200))
                .ToArray();
        }
    }

    public IReadOnlyList<QuarantineEntry> Recent(int max = 100)
    {
        lock (_gate)
        {
            return _database.GetCollection<QuarantineEntry>("quarantine")
                .FindAll()
                .OrderByDescending(entry => entry.CreatedUtc)
                .Take(Math.Clamp(max, 1, MaxRecentEntries))
                .ToArray();
        }
    }

    public bool Review(string entryId, bool release, string? note = null)
    {
        if (string.IsNullOrWhiteSpace(entryId))
        {
            return false;
        }

        lock (_gate)
        {
            var collection = _database.GetCollection<QuarantineEntry>("quarantine");
            var entry = collection.FindById(entryId);
            if (entry is null || entry.Status != QuarantineStatus.Pending)
            {
                return false;
            }

            entry.Status = release ? QuarantineStatus.Released : QuarantineStatus.Rejected;
            entry.ReviewedUtc = DateTime.UtcNow;
            entry.ReviewNote = Clip(note ?? string.Empty, 160);
            collection.Update(entry);
        }

        RaiseAudit(new QuarantineAuditEvent(
            "trust.quarantine.reviewed",
            EntryId: entryId,
            Released: release));
        RaiseChanged();
        return true;
    }

    public void Suppress(string signature, string scope = "learning", string? note = null)
    {
        if (string.IsNullOrWhiteSpace(signature))
        {
            return;
        }

        lock (_gate)
        {
            var collection = _database.GetCollection<SuppressionRule>("suppression");
            collection.Upsert(new SuppressionRule
            {
                Signature = signature.Trim(),
                Scope = scope,
                Note = Clip(note ?? string.Empty, 120),
            });
            var count = collection.Count();
            if (count > MaxSuppressions)
            {
                foreach (var old in collection.FindAll()
                             .OrderBy(rule => rule.CreatedUtc)
                             .Take(count - MaxSuppressions)
                             .ToArray())
                {
                    collection.Delete(old.Signature);
                }
            }
        }

        RaiseChanged();
    }

    public bool IsSuppressed(string? signature, string scope = "learning")
    {
        if (string.IsNullOrWhiteSpace(signature))
        {
            return false;
        }

        lock (_gate)
        {
            var rule = _database.GetCollection<SuppressionRule>("suppression")
                .FindById(signature.Trim());
            return rule is not null
                && rule.Scope == scope
                && rule.ExpiresUtc > DateTime.UtcNow;
        }
    }

    private static string Clip(string value, int max)
        => value.Length <= max ? value : value[..max];

    private void RaiseChanged()
    {
        var handlers = Changed?.GetInvocationList();
        if (handlers is null)
        {
            return;
        }

        foreach (Action handler in handlers)
        {
            try
            {
                handler();
            }
            catch
            {
            }
        }
    }

    private void RaiseAudit(QuarantineAuditEvent auditEvent)
    {
        var handlers = Audited?.GetInvocationList();
        if (handlers is null)
        {
            return;
        }

        foreach (Action<QuarantineAuditEvent> handler in handlers)
        {
            try
            {
                handler(auditEvent);
            }
            catch
            {
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        lock (_gate)
        {
            _database.Dispose();
        }
    }
}
