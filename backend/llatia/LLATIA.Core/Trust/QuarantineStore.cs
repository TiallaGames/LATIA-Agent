
using LLATIA.Core.Events;
using SharedTrust = LLATIA.Trust;

namespace LLATIA.Core.Trust;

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
    [LiteDB.BsonId]
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public QuarantineReason Reason { get; set; }
    public string SourceKind { get; set; } = string.Empty;
    public string? RefId { get; set; }
    public string RedactedSummary { get; set; } = string.Empty;
    public InformationTrust Trust { get; set; } = InformationTrust.Quarantined;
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
    [LiteDB.BsonId]
    public string Signature { get; set; } = string.Empty;
    public string Scope { get; set; } = "learning";
    public string? Note { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresUtc { get; set; } = DateTime.UtcNow.AddDays(180);
}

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
}

public sealed class QuarantineStore : IQuarantineStore, IDisposable
{
    private readonly SharedTrust.IQuarantineStore _inner;
    private readonly IDomainEventBus? _bus;
    private readonly bool _ownsInner;
    private bool _disposed;

    public QuarantineStore(string databasePath, IDomainEventBus? bus = null)
        : this(new SharedTrust.QuarantineStore(databasePath), bus, ownsInner: true)
    {
    }

    public QuarantineStore(
        SharedTrust.IQuarantineStore sharedStore,
        IDomainEventBus? bus = null)
        : this(sharedStore, bus, ownsInner: false)
    {
    }

    private QuarantineStore(
        SharedTrust.IQuarantineStore sharedStore,
        IDomainEventBus? bus,
        bool ownsInner)
    {
        _inner = sharedStore ?? throw new ArgumentNullException(nameof(sharedStore));
        _bus = bus;
        _ownsInner = ownsInner;
        _inner.Changed += OnChanged;
        _inner.Audited += OnAudited;
    }

    public int PendingCount => _inner.PendingCount;
    public int SuppressionCount => _inner.SuppressionCount;
    public event Action? Changed;

    public string Quarantine(QuarantineEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var shared = ToShared(entry);
        var id = _inner.Quarantine(shared);
        CopyBack(shared, entry);
        return id;
    }

    public bool IsQuarantined(string? refId, string? signature = null)
        => _inner.IsQuarantined(refId, signature);

    public IReadOnlyList<QuarantineEntry> Pending(int max = 50)
        => _inner.Pending(max).Select(FromShared).ToArray();

    public IReadOnlyList<QuarantineEntry> Recent(int max = 100)
        => _inner.Recent(max).Select(FromShared).ToArray();

    public bool Review(string entryId, bool release, string? note = null)
        => _inner.Review(entryId, release, note);

    public void Suppress(string signature, string scope = "learning", string? note = null)
        => _inner.Suppress(signature, scope, note);

    public bool IsSuppressed(string? signature, string scope = "learning")
        => _inner.IsSuppressed(signature, scope);

    private static SharedTrust.QuarantineEntry ToShared(QuarantineEntry entry)
        => new()
        {
            Id = entry.Id,
            Reason = (SharedTrust.QuarantineReason)(int)entry.Reason,
            SourceKind = entry.SourceKind,
            RefId = entry.RefId,
            RedactedSummary = entry.RedactedSummary,
            Trust = InformationTrustPolicy.ToShared(entry.Trust),
            CorrelationId = entry.CorrelationId,
            TaskId = entry.TaskId,
            Signature = entry.Signature,
            CreatedUtc = entry.CreatedUtc,
            Status = (SharedTrust.QuarantineStatus)(int)entry.Status,
            ReviewedUtc = entry.ReviewedUtc,
            ReviewNote = entry.ReviewNote,
        };

    private static QuarantineEntry FromShared(SharedTrust.QuarantineEntry entry)
        => new()
        {
            Id = entry.Id,
            Reason = (QuarantineReason)(int)entry.Reason,
            SourceKind = entry.SourceKind,
            RefId = entry.RefId,
            RedactedSummary = entry.RedactedSummary,
            Trust = InformationTrustPolicy.FromShared(entry.Trust),
            CorrelationId = entry.CorrelationId,
            TaskId = entry.TaskId,
            Signature = entry.Signature,
            CreatedUtc = entry.CreatedUtc,
            Status = (QuarantineStatus)(int)entry.Status,
            ReviewedUtc = entry.ReviewedUtc,
            ReviewNote = entry.ReviewNote,
        };

    private static void CopyBack(SharedTrust.QuarantineEntry source, QuarantineEntry target)
    {
        target.Id = source.Id;
        target.RedactedSummary = source.RedactedSummary;
        target.Status = (QuarantineStatus)(int)source.Status;
        target.ReviewedUtc = source.ReviewedUtc;
        target.ReviewNote = source.ReviewNote;
    }

    private void OnChanged()
    {
        try
        {
            Changed?.Invoke();
        }
        catch
        {
        }
    }

    private void OnAudited(SharedTrust.QuarantineAuditEvent audit)
    {
        DomainEvent? domainEvent = audit.EventName switch
        {
            "trust.quarantined" when audit.Reason is not null => new InformationQuarantined(
                audit.SourceKind ?? "unknown",
                audit.Reason.Value.ToString()),
            "trust.quarantine.reviewed" when audit.EntryId is not null && audit.Released is not null
                => new QuarantineReviewed(audit.EntryId, audit.Released.Value),
            _ => null,
        };
        if (domainEvent is null)
        {
            return;
        }

        try
        {
            _bus?.Publish(domainEvent with { Source = "Trust" });
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _inner.Changed -= OnChanged;
        _inner.Audited -= OnAudited;
        if (_ownsInner && _inner is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }
}
