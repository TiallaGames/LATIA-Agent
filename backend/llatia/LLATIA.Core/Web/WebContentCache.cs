
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using LiteDB;
using LLATIA.Core.Events;

namespace LLATIA.Core.Web;

public enum WebContentSourceKind
{
    WebSearchResult = 0,
    BrowserSnapshot = 1,
    RenderedWebPage = 2,
    ResearchEvidence = 3,
    WebExtractedText = 4,
    WebDerivedMemory = 5,
}

public enum WebContentFreshness { Unknown = 0, Fresh = 1, Stale = 2, Expired = 3, Pinned = 4 }

public enum WebContentDedupDecision
{
    NewContent = 0,
    DuplicateUrlSameHash = 1,
    DuplicateUrlChangedHash = 2,
    DuplicateContentDifferentUrl = 3,
    ExistingPinned = 4,
    RefreshRequired = 5,
    SkipStore = 6,
}

public sealed record WebContentCanonicalizationResult(
    string OriginalUrl,
    string CanonicalUrl,
    string NormalizedUrlHash,
    bool RemovedTrackingParams,
    bool RedactedSecretParams,
    string Host);

public sealed record WebContentFingerprint(
    string CanonicalUrl,
    string NormalizedUrlHash,
    string? ContentHash,
    string? TitleHash,
    WebContentSourceKind Kind);

public sealed record WebContentRef(string Url, string? Title, WebContentSourceKind Kind)
{
    public string? FinalUrl { get; init; }
    public string? ContentHash { get; init; }
    public string? ArtifactId { get; init; }
    public string? TaskId { get; init; }
    public string? CorrelationId { get; init; }
    public DateTimeOffset? SourceTimestampUtc { get; init; }
}

public sealed class WebContentCacheRecord
{
    public ObjectId Id { get; set; } = ObjectId.NewObjectId();
    public string CanonicalUrl { get; set; } = "";
    public string NormalizedUrlHash { get; set; } = "";
    public string SafeOriginalUrl { get; set; } = "";
    public string? FinalUrl { get; set; }
    public string Host { get; set; } = "";
    public string? ContentHash { get; set; }
    public string? TitleHash { get; set; }
    public WebContentSourceKind Kind { get; set; }
    public DateTime CapturedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime LastSeenAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? StaleAtUtc { get; set; }
    public DateTime? ExpiresAtUtc { get; set; }
    public bool Pinned { get; set; }
    public int SeenCount { get; set; } = 1;
    public int DuplicateCount { get; set; }
    public WebContentFreshness LastFreshness { get; set; } = WebContentFreshness.Fresh;
    public string? ArtifactId { get; set; }
    public string? TaskId { get; set; }
    public string? CorrelationId { get; set; }

    public WebContentFreshness FreshnessAt(DateTime nowUtc) =>
        Pinned ? WebContentFreshness.Pinned
        : ExpiresAtUtc is { } x && x <= nowUtc ? WebContentFreshness.Expired
        : StaleAtUtc is { } s && s <= nowUtc ? WebContentFreshness.Stale
        : WebContentFreshness.Fresh;
}

public sealed record WebContentRetentionPolicy
{
    public TimeSpan WebSearchResultTtl { get; init; } = TimeSpan.FromHours(12);
    public TimeSpan BrowserSnapshotTtl { get; init; } = TimeSpan.FromDays(3);
    public TimeSpan RenderedWebPageTtl { get; init; } = TimeSpan.FromDays(3);
    public TimeSpan ResearchEvidenceStaleAfter { get; init; } = TimeSpan.FromDays(7);
    public TimeSpan WebExtractedTextTtl { get; init; } = TimeSpan.FromDays(3);
    public TimeSpan WebDerivedMemoryStaleAfter { get; init; } = TimeSpan.FromDays(14);
    public double StaleFractionOfTtl { get; init; } = 0.5;
    public int MaxRecords { get; init; } = 5000;

    public WebContentRetentionPolicy Normalized() => this with
    {
        StaleFractionOfTtl = Math.Clamp(StaleFractionOfTtl, 0.1, 1.0),
        MaxRecords = Math.Clamp(MaxRecords, 100, 100_000),
    };

    public (DateTime? StaleAt, DateTime? ExpiresAt) For(WebContentSourceKind kind, DateTime capturedUtc) => kind switch
    {
        WebContentSourceKind.WebSearchResult => Ttl(capturedUtc, WebSearchResultTtl),
        WebContentSourceKind.BrowserSnapshot => Ttl(capturedUtc, BrowserSnapshotTtl),
        WebContentSourceKind.RenderedWebPage => Ttl(capturedUtc, RenderedWebPageTtl),
        WebContentSourceKind.WebExtractedText => Ttl(capturedUtc, WebExtractedTextTtl),
        WebContentSourceKind.ResearchEvidence => (capturedUtc.Add(ResearchEvidenceStaleAfter), null),
        _ => (capturedUtc.Add(WebDerivedMemoryStaleAfter), null),
    };

    private (DateTime?, DateTime?) Ttl(DateTime captured, TimeSpan ttl)
        => (captured.Add(TimeSpan.FromTicks((long)(ttl.Ticks * StaleFractionOfTtl))), captured.Add(ttl));
}

public sealed record WebContentDedupResult(
    WebContentDedupDecision Decision,
    WebContentFreshness Freshness,
    WebContentCacheRecord? Record);

public interface IWebContentCanonicalizer
{
    WebContentCanonicalizationResult Canonicalize(string url);
    string? HashContent(string? text);
}

public interface IWebContentCache
{
    WebContentRetentionPolicy Policy { get; }
    WebContentDedupResult Observe(WebContentRef contentRef);
    WebContentFreshness FreshnessFor(string? url);
    (int Total, int Fresh, int Stale, int Expired, int Pinned) Counts();
    IReadOnlyList<WebContentCacheRecord> Recent(int max = 20);
    int CleanupExpired();
    bool MarkStale(string url);
    bool Pin(string url, bool pinned);
    long Hits { get; }
    long Misses { get; }
    long DuplicatesDetected { get; }
    event Action? Changed;
}


public sealed class WebContentCanonicalizer : IWebContentCanonicalizer
{
    private static readonly Regex TrackingParam = new(
        @"^(utm_\w+|fbclid|gclid|gclsrc|dclid|msclkid|mc_eid|mc_cid|igshid|yclid|spm|ref_src|ref_url|_hsenc|_hsmi|vero_id|wickedid|twclid|s_cid|cmpid|mkt_tok)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SecretParam = new(
        @"(key|token|secret|password|passwd|auth|signature|sig|credential|bearer|session)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public WebContentCanonicalizationResult Canonicalize(string url)
    {
        var original = (url ?? "").Trim();
        if (original.Length == 0 || !Uri.TryCreate(original, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return new WebContentCanonicalizationResult(original, original, Hash(original), false, false, "");
        }

        var removedTracking = false;
        var redactedSecret = false;

        var kept = new List<(string K, string V)>();
        var query = uri.Query.TrimStart('?');
        if (query.Length > 0)
        {
            foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=');
                var k = eq < 0 ? pair : pair[..eq];
                var v = eq < 0 ? "" : pair[(eq + 1)..];
                if (TrackingParam.IsMatch(k)) { removedTracking = true; continue; }
                if (SecretParam.IsMatch(k)) { redactedSecret = true; continue; }
                kept.Add((k, v));
            }
            kept.Sort(static (a, b) => string.CompareOrdinal(a.K, b.K));
        }

        var scheme = uri.Scheme.ToLowerInvariant();
        var host = uri.Host.ToLowerInvariant();
        var port = uri.IsDefaultPort ? "" : ":" + uri.Port;
        var path = uri.AbsolutePath;
        if (path.Length > 1 && path.EndsWith('/')) path = path.TrimEnd('/');

        var sb = new StringBuilder(original.Length);
        sb.Append(scheme).Append("://").Append(host).Append(port).Append(path);
        for (var i = 0; i < kept.Count; i++)
            sb.Append(i == 0 ? '?' : '&').Append(kept[i].K).Append('=').Append(kept[i].V);

        var canonical = sb.ToString();
        return new WebContentCanonicalizationResult(original, canonical, Hash(canonical), removedTracking, redactedSecret, host);
    }

    public string? HashContent(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var sb = new StringBuilder(text!.Length);
        var lastWs = false;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch)) { if (!lastWs) { sb.Append(' '); lastWs = true; } }
            else { sb.Append(char.ToLowerInvariant(ch)); lastWs = false; }
        }
        return Hash(sb.ToString().Trim());
    }

    private static string Hash(string s)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(s ?? ""));
        return Convert.ToHexString(bytes.AsSpan(0, 12)).ToLowerInvariant();
    }
}


public sealed class WebContentCache : IWebContentCache, IDisposable
{
    private readonly object _gate = new();
    private readonly LiteDatabase? _db;
    private readonly IWebContentCanonicalizer _canon;
    private readonly IDomainEventBus? _bus;
    private long _hits, _misses, _duplicates;
    private bool _disposed;

    private const string Collection = "web_content_cache";

    public WebContentCache(string databasePath, WebContentRetentionPolicy? policy = null,
        IWebContentCanonicalizer? canonicalizer = null, IDomainEventBus? bus = null)
    {
        Policy = (policy ?? new WebContentRetentionPolicy()).Normalized();
        _canon = canonicalizer ?? new WebContentCanonicalizer();
        _bus = bus;
        try
        {
            var dir = Path.GetDirectoryName(databasePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            _db = new LiteDatabase(new ConnectionString { Filename = databasePath, Connection = ConnectionType.Shared });
            var col = _db.GetCollection<WebContentCacheRecord>(Collection);
            col.EnsureIndex(x => x.NormalizedUrlHash);
            col.EnsureIndex(x => x.ContentHash);
            col.EnsureIndex(x => x.Kind);
            col.EnsureIndex(x => x.ExpiresAtUtc);
            col.EnsureIndex(x => x.ArtifactId);
            col.EnsureIndex(x => x.LastSeenAtUtc);
        }
        catch { _db = null; }
    }

    public WebContentRetentionPolicy Policy { get; }
    public long Hits => Interlocked.Read(ref _hits);
    public long Misses => Interlocked.Read(ref _misses);
    public long DuplicatesDetected => Interlocked.Read(ref _duplicates);
    public event Action? Changed;

    public WebContentDedupResult Observe(WebContentRef contentRef)
    {
        if (_db is null || _disposed || contentRef is null || string.IsNullOrWhiteSpace(contentRef.Url))
            return new WebContentDedupResult(WebContentDedupDecision.SkipStore, WebContentFreshness.Unknown, null);
        try
        {
            lock (_gate)
            {
                var now = DateTime.UtcNow;
                var canon = _canon.Canonicalize(contentRef.FinalUrl ?? contentRef.Url);
                var safeOriginal = _canon.Canonicalize(contentRef.Url).CanonicalUrl;
                var titleHash = _canon.HashContent(contentRef.Title);
                var col = _db.GetCollection<WebContentCacheRecord>(Collection);

                var existing = col.Query()
                    .Where(x => x.NormalizedUrlHash == canon.NormalizedUrlHash && x.Kind == contentRef.Kind)
                    .FirstOrDefault();

                if (existing is not null)
                {
                    Interlocked.Increment(ref _hits);
                    var freshness = existing.FreshnessAt(now);
                    var sameHash = string.Equals(existing.ContentHash, contentRef.ContentHash, StringComparison.Ordinal)
                                   || (existing.ContentHash is null && contentRef.ContentHash is null);

                    WebContentDedupDecision decision;
                    if (existing.Pinned) decision = WebContentDedupDecision.ExistingPinned;
                    else if (!sameHash && contentRef.ContentHash is not null)
                    {
                        decision = WebContentDedupDecision.DuplicateUrlChangedHash;
                        existing.ContentHash = contentRef.ContentHash;
                        existing.CapturedAtUtc = now;
                        (existing.StaleAtUtc, existing.ExpiresAtUtc) = Policy.For(contentRef.Kind, now);
                        freshness = WebContentFreshness.Fresh;
                    }
                    else if (freshness is WebContentFreshness.Stale or WebContentFreshness.Expired)
                    {
                        decision = WebContentDedupDecision.RefreshRequired;
                        Publish(new WebContentRefreshSuggestedEvent(existing.Host, contentRef.Kind.ToString()));
                    }
                    else
                    {
                        decision = WebContentDedupDecision.DuplicateUrlSameHash;
                        existing.DuplicateCount++;
                        Interlocked.Increment(ref _duplicates);
                        Publish(new WebContentDuplicateDetectedEvent(decision.ToString(), existing.Host));
                    }

                    PublishFreshnessTransition(existing, freshness);
                    existing.LastSeenAtUtc = now;
                    existing.SeenCount++;
                    existing.LastFreshness = freshness;
                    if (contentRef.ArtifactId is not null) existing.ArtifactId = contentRef.ArtifactId;
                    col.Update(existing);
                    RaiseChanged();
                    return new WebContentDedupResult(decision, freshness, existing);
                }

                Interlocked.Increment(ref _misses);

                var contentTwin = contentRef.ContentHash is null ? null
                    : col.Query().Where(x => x.ContentHash == contentRef.ContentHash).FirstOrDefault();

                var (staleAt, expiresAt) = Policy.For(contentRef.Kind, now);
                var rec = new WebContentCacheRecord
                {
                    CanonicalUrl = canon.CanonicalUrl,
                    NormalizedUrlHash = canon.NormalizedUrlHash,
                    SafeOriginalUrl = safeOriginal,
                    FinalUrl = contentRef.FinalUrl is null ? null : canon.CanonicalUrl,
                    Host = canon.Host,
                    ContentHash = contentRef.ContentHash,
                    TitleHash = titleHash,
                    Kind = contentRef.Kind,
                    CapturedAtUtc = now,
                    LastSeenAtUtc = now,
                    StaleAtUtc = staleAt,
                    ExpiresAtUtc = expiresAt,
                    ArtifactId = contentRef.ArtifactId,
                    TaskId = contentRef.TaskId,
                    CorrelationId = contentRef.CorrelationId,
                };
                col.Insert(rec);
                EnforceBound(col, now);

                if (contentTwin is not null)
                {
                    Interlocked.Increment(ref _duplicates);
                    contentTwin.DuplicateCount++;
                    col.Update(contentTwin);
                    Publish(new WebContentDuplicateDetectedEvent(nameof(WebContentDedupDecision.DuplicateContentDifferentUrl), canon.Host));
                    RaiseChanged();
                    return new WebContentDedupResult(WebContentDedupDecision.DuplicateContentDifferentUrl, WebContentFreshness.Fresh, rec);
                }

                Publish(new WebContentCachedEvent(contentRef.Kind.ToString(), canon.Host));
                RaiseChanged();
                return new WebContentDedupResult(WebContentDedupDecision.NewContent, WebContentFreshness.Fresh, rec);
            }
        }
        catch
        {
            return new WebContentDedupResult(WebContentDedupDecision.SkipStore, WebContentFreshness.Unknown, null);
        }
    }

    public WebContentFreshness FreshnessFor(string? url)
    {
        if (_db is null || _disposed || string.IsNullOrWhiteSpace(url)) return WebContentFreshness.Unknown;
        try
        {
            lock (_gate)
            {
                var canon = _canon.Canonicalize(url!);
                var col = _db.GetCollection<WebContentCacheRecord>(Collection);
                var rec = col.Query().Where(x => x.NormalizedUrlHash == canon.NormalizedUrlHash).FirstOrDefault();
                if (rec is null) return WebContentFreshness.Unknown;
                var f = rec.FreshnessAt(DateTime.UtcNow);
                PublishFreshnessTransition(rec, f);
                if (f != rec.LastFreshness) { rec.LastFreshness = f; col.Update(rec); }
                return f;
            }
        }
        catch { return WebContentFreshness.Unknown; }
    }

    public (int Total, int Fresh, int Stale, int Expired, int Pinned) Counts()
    {
        if (_db is null || _disposed) return (0, 0, 0, 0, 0);
        try
        {
            lock (_gate)
            {
                var now = DateTime.UtcNow;
                var all = _db.GetCollection<WebContentCacheRecord>(Collection).FindAll();
                int total = 0, fresh = 0, stale = 0, expired = 0, pinned = 0;
                foreach (var r in all)
                {
                    total++;
                    switch (r.FreshnessAt(now))
                    {
                        case WebContentFreshness.Pinned: pinned++; break;
                        case WebContentFreshness.Expired: expired++; break;
                        case WebContentFreshness.Stale: stale++; break;
                        default: fresh++; break;
                    }
                }
                return (total, fresh, stale, expired, pinned);
            }
        }
        catch { return (0, 0, 0, 0, 0); }
    }

    public IReadOnlyList<WebContentCacheRecord> Recent(int max = 20)
    {
        if (_db is null || _disposed) return Array.Empty<WebContentCacheRecord>();
        try
        {
            lock (_gate)
            {
                return _db.GetCollection<WebContentCacheRecord>(Collection).Query()
                    .OrderByDescending(x => x.LastSeenAtUtc).Limit(Math.Clamp(max, 1, 100)).ToList();
            }
        }
        catch { return Array.Empty<WebContentCacheRecord>(); }
    }

    public int CleanupExpired()
    {
        if (_db is null || _disposed) return 0;
        try
        {
            lock (_gate)
            {
                var now = DateTime.UtcNow;
                var col = _db.GetCollection<WebContentCacheRecord>(Collection);
                var removed = col.DeleteMany(x => !x.Pinned && x.ExpiresAtUtc != null && x.ExpiresAtUtc <= now);
                if (removed > 0) RaiseChanged();
                return removed;
            }
        }
        catch { return 0; }
    }

    public bool MarkStale(string url) => Mutate(url, (rec, now) =>
    {
        rec.StaleAtUtc = now;
        Publish(new WebContentMarkedStaleEvent(rec.Host));
    });

    public bool Pin(string url, bool pinned) => Mutate(url, (rec, _) => rec.Pinned = pinned);

    private bool Mutate(string url, Action<WebContentCacheRecord, DateTime> mutate)
    {
        if (_db is null || _disposed || string.IsNullOrWhiteSpace(url)) return false;
        try
        {
            lock (_gate)
            {
                var canon = _canon.Canonicalize(url);
                var col = _db.GetCollection<WebContentCacheRecord>(Collection);
                var rec = col.Query().Where(x => x.NormalizedUrlHash == canon.NormalizedUrlHash).FirstOrDefault();
                if (rec is null) return false;
                mutate(rec, DateTime.UtcNow);
                col.Update(rec);
                RaiseChanged();
                return true;
            }
        }
        catch { return false; }
    }

    private void EnforceBound(ILiteCollection<WebContentCacheRecord> col, DateTime now)
    {
        if (col.Count() <= Policy.MaxRecords) return;
        col.DeleteMany(x => !x.Pinned && x.ExpiresAtUtc != null && x.ExpiresAtUtc <= now);
        while (col.Count() > Policy.MaxRecords)
        {
            var oldest = col.Query().Where(x => !x.Pinned).OrderBy(x => x.LastSeenAtUtc).FirstOrDefault();
            if (oldest is null) break;
            col.Delete(oldest.Id);
        }
    }

    private void PublishFreshnessTransition(WebContentCacheRecord rec, WebContentFreshness now)
    {
        if (now == rec.LastFreshness) return;
        if (now == WebContentFreshness.Stale) Publish(new WebContentMarkedStaleEvent(rec.Host));
        else if (now == WebContentFreshness.Expired) Publish(new WebContentExpiredEvent(rec.Host));
    }

    private void Publish(DomainEvent evt)
    {
        try { _bus?.Publish(evt with { Source = "WebCache" }); } catch { }
    }

    private void RaiseChanged() { try { Changed?.Invoke(); } catch { } }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            try { _db?.Dispose(); } catch { }
        }
    }
}


public sealed record WebContentCachedEvent(string Kind, string Host) : DomainEvent
{
    public override string EventName => "WebContentCached";
    public override string Summary => $"Web content cached ({Kind}; {Host})";
}

public sealed record WebContentDuplicateDetectedEvent(string Decision, string Host) : DomainEvent
{
    public override string EventName => "WebContentDuplicateDetected";
    public override string Summary => $"Web duplicate detected ({Decision}; {Host})";
}

public sealed record WebContentMarkedStaleEvent(string Host) : DomainEvent
{
    public override string EventName => "WebContentMarkedStale";
    public override string Summary => $"Web content marked stale ({Host})";
}

public sealed record WebContentExpiredEvent(string Host) : DomainEvent
{
    public override string EventName => "WebContentExpired";
    public override string Summary => $"Web content expired ({Host})";
}

public sealed record WebContentRefreshSuggestedEvent(string Host, string Kind) : DomainEvent
{
    public override string EventName => "WebContentRefreshSuggested";
    public override string Summary => $"Web refresh suggested ({Kind}; {Host}) — stale/expired content was requested again";
}
