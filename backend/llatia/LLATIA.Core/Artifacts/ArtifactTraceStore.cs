
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using LiteDB;
using LLATIA.Core.Agents;

namespace LLATIA.Core.Artifacts;

public sealed class ArtifactTraceStore : IArtifactStore, ITraceStore, IDisposable
{
    private const string ArtifactCollection = "artifacts";
    private const string TraceCollection = "traces";
    private const string EventCollection = "trace_events";

    private readonly object _gate = new();
    private readonly LiteDatabase _db;
    private readonly ILiteCollection<ArtifactRecord> _artifacts;
    private readonly ILiteCollection<TraceRecord> _traces;
    private readonly ILiteCollection<TraceEvent> _events;
    private readonly string _databasePath;
    private readonly string _blobDir;
    private readonly ArtifactRetentionConfig _config;
    private bool _disposed;

    public event Action? ArtifactsChanged;
    public event Action? TraceChanged;

    public ArtifactTraceStore(string databasePath, string blobDirectory, ArtifactRetentionConfig? config = null)
    {
        if (string.IsNullOrWhiteSpace(databasePath)) throw new ArgumentException("Database path is required.", nameof(databasePath));
        _config = config ?? new ArtifactRetentionConfig();
        _databasePath = Path.GetFullPath(databasePath);
        _blobDir = Path.GetFullPath(blobDirectory ?? throw new ArgumentNullException(nameof(blobDirectory)));

        var dir = Path.GetDirectoryName(_databasePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        try { Directory.CreateDirectory(_blobDir); } catch { }

        _db = new LiteDatabase(new ConnectionString { Filename = _databasePath, Connection = ConnectionType.Shared, Upgrade = true });
        _artifacts = _db.GetCollection<ArtifactRecord>(ArtifactCollection);
        _traces = _db.GetCollection<TraceRecord>(TraceCollection);
        _events = _db.GetCollection<TraceEvent>(EventCollection);
        _artifacts.EnsureIndex(x => x.TaskId);
        _artifacts.EnsureIndex(x => x.CorrelationId);
        _artifacts.EnsureIndex(x => x.Kind);
        _artifacts.EnsureIndex(x => x.CreatedUtc);
        _traces.EnsureIndex(x => x.TaskId);
        _traces.EnsureIndex(x => x.UpdatedUtc);
        _events.EnsureIndex(x => x.TraceId);
        _events.EnsureIndex(x => x.TimeUtc);
    }

    public ArtifactRecord? CreateText(ArtifactKind kind, string title, string content, ArtifactSource source,
        string? taskId = null, string? correlationId = null, string? description = null,
        IEnumerable<string>? tags = null, ArtifactRetentionPolicy retention = ArtifactRetentionPolicy.Default)
    {
        try
        {
            var (text, status) = RedactText(content ?? string.Empty);
            var bytes = Encoding.UTF8.GetByteCount(text);
            if (bytes > _config.MaxArtifactBytes) return null;

            var rec = NewRecord(kind, title, description, source, taskId, correlationId, tags, retention);
            rec.SizeBytes = bytes;
            rec.ContentType = ContentTypeFor(kind);
            rec.RedactionStatus = status;
            rec.PreviewText = Clip(text, 600);
            rec.ContentHash = Sha256(Encoding.UTF8.GetBytes(text));

            if (bytes <= _config.MaxInlineBytes)
            {
                rec.StorageMode = ArtifactStorageMode.Inline;
                rec.InlineContent = text;
            }
            else
            {
                rec.StorageMode = ArtifactStorageMode.FileBacked;
                rec.StoragePath = WriteBlob(rec.Id, ExtFor(kind), Encoding.UTF8.GetBytes(text));
            }

            Insert(rec);
            return rec;
        }
        catch { return null; }
    }

    public ArtifactRecord? CreateBytes(ArtifactKind kind, string title, byte[] data, string contentType, ArtifactSource source,
        string? taskId = null, string? correlationId = null, string? description = null,
        ArtifactRetentionPolicy retention = ArtifactRetentionPolicy.Default)
    {
        try
        {
            if (data is null || data.LongLength > _config.MaxArtifactBytes) return null;
            var rec = NewRecord(kind, title, description, source, taskId, correlationId, null, retention);
            rec.SizeBytes = data.Length;
            rec.ContentType = string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType;
            rec.StorageMode = ArtifactStorageMode.FileBacked;
            rec.RedactionStatus = ArtifactRedactionStatus.NotNeeded;
            rec.PreviewText = $"({kind}, {data.Length} bytes)";
            rec.ContentHash = Sha256(data);
            rec.StoragePath = WriteBlob(rec.Id, ExtForContentType(contentType), data);
            Insert(rec);
            return rec;
        }
        catch { return null; }
    }

    public ArtifactRecord? CreateFileReference(ArtifactKind kind, string title, string filePath, ArtifactSource source,
        string? taskId = null, string? correlationId = null)
    {
        try
        {
            var rec = NewRecord(kind, title, null, source, taskId, correlationId, null, ArtifactRetentionPolicy.Pinned);
            rec.StorageMode = ArtifactStorageMode.ExternalReference;
            rec.StoragePath = filePath;
            rec.SizeBytes = File.Exists(filePath) ? new FileInfo(filePath).Length : 0;
            rec.ContentType = ContentTypeFor(kind);
            rec.RedactionStatus = ArtifactRedactionStatus.Unknown;
            rec.PreviewText = $"(external file: {Path.GetFileName(filePath)})";
            Insert(rec);
            return rec;
        }
        catch { return null; }
    }

    public ArtifactMetadata? GetMetadata(string id)
    {
        lock (_gate) { var r = _artifacts.FindById(id); return r?.ToMetadata(); }
    }

    public ArtifactPreview? GetPreview(string id, int maxChars = 4000)
    {
        ArtifactRecord? rec;
        lock (_gate) rec = _artifacts.FindById(id);
        if (rec is null) return null;

        if (rec.IsImage)
        {
            var bytes = SafeReadBlob(rec);
            return new ArtifactPreview { Metadata = rec.ToMetadata(), IsImage = true, ImageBytes = bytes, ImagePath = rec.StoragePath, PreviewText = rec.PreviewText };
        }

        var text = GetText(id) ?? rec.PreviewText;
        var truncated = text.Length > maxChars;
        return new ArtifactPreview { Metadata = rec.ToMetadata(), IsImage = false, PreviewText = truncated ? text[..maxChars] + "…" : text, Truncated = truncated };
    }

    public byte[]? GetBytes(string id)
    {
        ArtifactRecord? rec;
        lock (_gate) rec = _artifacts.FindById(id);
        if (rec is null) return null;
        if (rec.StorageMode == ArtifactStorageMode.Inline) return rec.InlineContent is null ? null : Encoding.UTF8.GetBytes(rec.InlineContent);
        return SafeReadBlob(rec);
    }

    public string? GetText(string id)
    {
        ArtifactRecord? rec;
        lock (_gate) rec = _artifacts.FindById(id);
        if (rec is null || rec.IsImage) return rec is null ? null : null;
        if (rec.StorageMode == ArtifactStorageMode.Inline) return rec.InlineContent;
        var bytes = SafeReadBlob(rec);
        return bytes is null ? null : Encoding.UTF8.GetString(bytes);
    }

    public IReadOnlyList<ArtifactMetadata> Recent(int max = 50)
    {
        lock (_gate) return _artifacts.FindAll().OrderByDescending(a => a.CreatedUtc).Take(Math.Clamp(max, 1, 500)).Select(a => a.ToMetadata()).ToArray();
    }

    IReadOnlyList<ArtifactMetadata> IArtifactStore.ByTask(string taskId)
    {
        lock (_gate) return _artifacts.Find(a => a.TaskId == taskId).OrderByDescending(a => a.CreatedUtc).Select(a => a.ToMetadata()).ToArray();
    }

    public IReadOnlyList<ArtifactMetadata> ByCorrelation(string correlationId)
    {
        lock (_gate) return _artifacts.Find(a => a.CorrelationId == correlationId).OrderByDescending(a => a.CreatedUtc).Select(a => a.ToMetadata()).ToArray();
    }

    public IReadOnlyList<ArtifactMetadata> ByKind(ArtifactKind kind, int max = 50)
    {
        lock (_gate) return _artifacts.Find(a => a.Kind == kind).OrderByDescending(a => a.CreatedUtc).Take(Math.Clamp(max, 1, 500)).Select(a => a.ToMetadata()).ToArray();
    }

    public IReadOnlyList<ArtifactMetadata> ByTag(string tag, int max = 50)
    {
        lock (_gate) return _artifacts.FindAll().Where(a => a.Tags.Contains(tag)).OrderByDescending(a => a.CreatedUtc).Take(Math.Clamp(max, 1, 500)).Select(a => a.ToMetadata()).ToArray();
    }

    public bool Delete(string id)
    {
        try
        {
            lock (_gate)
            {
                var rec = _artifacts.FindById(id);
                if (rec is null) return false;
                if (rec.StorageMode == ArtifactStorageMode.FileBacked && !string.IsNullOrEmpty(rec.StoragePath))
                    try { File.Delete(rec.StoragePath); } catch { }
                _artifacts.Delete(id);
            }
            RaiseArtifacts();
            return true;
        }
        catch { return false; }
    }

    public ArtifactStorageStats Stats()
    {
        List<ArtifactRecord> all;
        int traceCount;
        int eventCount;
        lock (_gate)
        {
            all = _artifacts.FindAll().ToList();
            traceCount = _traces.Count();
            eventCount = _events.Count();
        }

        var files = OwnedBlobFiles().ToList();
        var referenced = ReferencedBlobPaths(all);
        var orphan = files.Where(f => !referenced.Contains(f)).ToList();
        var blobBytes = files.Sum(SafeFileBytes);

        return new ArtifactStorageStats(
            all.Count,
            all.Sum(a => a.SizeBytes),
            all.Count(a => a.IsImage),
            traceCount,
            eventCount,
            InlineBytes: all.Where(a => a.StorageMode == ArtifactStorageMode.Inline).Sum(a => a.SizeBytes),
            FileBackedBytes: all.Where(a => a.StorageMode == ArtifactStorageMode.FileBacked).Sum(a => a.SizeBytes),
            ExternalReferenceBytes: all.Where(a => a.StorageMode == ArtifactStorageMode.ExternalReference).Sum(a => a.SizeBytes),
            DatabaseBytes: SafeFileBytes(_databasePath),
            BlobBytes: blobBytes,
            BlobFileCount: files.Count,
            OrphanBlobBytes: orphan.Sum(SafeFileBytes),
            OrphanBlobCount: orphan.Count);
    }

    public int Cleanup()
    {
        var deleted = 0;
        try
        {
            List<ArtifactRecord> all;
            lock (_gate) all = _artifacts.FindAll().ToList();

            foreach (var e in all.Where(a => a.RetentionPolicy == ArtifactRetentionPolicy.Ephemeral).ToList())
                if (Delete(e.Id)) { deleted++; all.Remove(e); }

            var deletable = all.Where(a => a.RetentionPolicy != ArtifactRetentionPolicy.Pinned).OrderBy(a => a.CreatedUtc).ToList();

            var overCount = all.Count - _config.MaxArtifacts;
            for (var i = 0; i < deletable.Count && overCount > 0; i++) { if (Delete(deletable[i].Id)) { deleted++; overCount--; } }

            lock (_gate) all = _artifacts.FindAll().ToList();
            var total = all.Sum(a => a.SizeBytes);
            foreach (var a in all.Where(a => a.RetentionPolicy != ArtifactRetentionPolicy.Pinned).OrderBy(a => a.CreatedUtc))
            {
                if (total <= _config.MaxTotalBytes) break;
                if (Delete(a.Id)) { deleted++; total -= a.SizeBytes; }
            }

            lock (_gate) all = _artifacts.FindAll().ToList();
            var shots = all.Where(a => a.IsImage && a.RetentionPolicy != ArtifactRetentionPolicy.Pinned).OrderBy(a => a.CreatedUtc).ToList();
            for (var i = 0; i < shots.Count - _config.MaxScreenshots; i++) if (Delete(shots[i].Id)) deleted++;
        }
        catch { }
        CleanupOrphanBlobs();
        CleanupTraces();
        return deleted;
    }

    public TraceRecord EnsureTrace(string traceId, string title, TraceSourceType sourceType,
        string? taskId = null, string? correlationId = null, string? sourceId = null)
    {
        lock (_gate)
        {
            var existing = _traces.FindById(traceId);
            if (existing is not null) return existing;
            var rec = new TraceRecord
            {
                Id = string.IsNullOrEmpty(traceId) ? Guid.NewGuid().ToString("N") : traceId,
                Title = Clip(SecretRedactor.Redact(title), 160),
                TaskId = taskId, CorrelationId = correlationId, SourceType = sourceType, SourceId = sourceId,
            };
            try { _traces.Upsert(rec); } catch { }
            return rec;
        }
    }

    public void Append(string traceId, TraceEventType type, string message, TraceSeverity severity = TraceSeverity.Info,
        string? detail = null, string? artifactId = null, string? taskId = null, string? correlationId = null)
    {
        try
        {
            lock (_gate)
            {
                var trace = _traces.FindById(traceId);
                if (trace is null)
                {
                    trace = new TraceRecord { Id = string.IsNullOrEmpty(traceId) ? Guid.NewGuid().ToString("N") : traceId, Title = Clip(SecretRedactor.Redact(message), 160), TaskId = taskId, CorrelationId = correlationId };
                    _traces.Upsert(trace);
                }
                var ev = new TraceEvent
                {
                    TraceId = trace.Id, TaskId = taskId ?? trace.TaskId, CorrelationId = correlationId ?? trace.CorrelationId,
                    Type = type, Severity = severity, Message = Clip(SecretRedactor.Redact(message), 400),
                    Detail = detail is null ? null : Clip(SecretRedactor.Redact(detail), 800), ArtifactId = artifactId,
                };
                _events.Insert(ev);
                trace.EventCount++;
                trace.UpdatedUtc = DateTime.UtcNow;
                if (severity > trace.MaxSeverity) trace.MaxSeverity = severity;
                if (type is TraceEventType.Completed or TraceEventType.Cancelled or TraceEventType.Error) trace.Status = type.ToString();
                _traces.Update(trace);
            }
            RaiseTrace();
        }
        catch {                                                     }
    }

    public IReadOnlyList<TraceRecord> RecentTraces(int max = 50)
    {
        lock (_gate) return _traces.FindAll().OrderByDescending(t => t.UpdatedUtc).Take(Math.Clamp(max, 1, 500)).ToArray();
    }

    public TraceRecord? GetTrace(string traceId) { lock (_gate) return _traces.FindById(traceId); }

    TraceRecord? ITraceStore.ByTask(string taskId)
    {
        lock (_gate) return _traces.Find(t => t.TaskId == taskId).OrderByDescending(t => t.UpdatedUtc).FirstOrDefault();
    }

    public IReadOnlyList<TraceEvent> Timeline(string traceId, int max = 500)
    {
        lock (_gate) return _events.Find(e => e.TraceId == traceId).OrderBy(e => e.TimeUtc).Take(Math.Clamp(max, 1, 5000)).ToArray();
    }

    public IReadOnlyList<TraceRecord> Query(TraceQuery query)
    {
        lock (_gate)
        {
            IEnumerable<TraceRecord> q = _traces.FindAll();
            if (!string.IsNullOrEmpty(query.TaskId)) q = q.Where(t => t.TaskId == query.TaskId);
            if (!string.IsNullOrEmpty(query.CorrelationId)) q = q.Where(t => t.CorrelationId == query.CorrelationId);
            if (query.SourceType is { } st) q = q.Where(t => t.SourceType == st);
            if (query.MinSeverity is { } ms) q = q.Where(t => t.MaxSeverity >= ms);
            if (query.Since is { } since) q = q.Where(t => t.UpdatedUtc >= since);
            return q.OrderByDescending(t => t.UpdatedUtc).Take(Math.Clamp(query.Max, 1, 500)).ToArray();
        }
    }

    public int CleanupTraces()
    {
        var deleted = 0;
        try
        {
            lock (_gate)
            {
                var cutoff = DateTime.UtcNow - _config.MaxTraceAge;
                foreach (var t in _traces.Find(t => t.UpdatedUtc < cutoff).ToList())
                { _events.DeleteMany(e => e.TraceId == t.Id); _traces.Delete(t.Id); deleted++; }

                var all = _traces.FindAll().OrderBy(t => t.UpdatedUtc).ToList();
                var over = all.Count - _config.MaxTraces;
                for (var i = 0; i < over && i < all.Count; i++)
                { _events.DeleteMany(e => e.TraceId == all[i].Id); _traces.Delete(all[i].Id); deleted++; }

                var eventCount = _events.Count();
                if (eventCount > _config.MaxTraceEvents)
                {
                    var oldest = _events.FindAll().OrderBy(e => e.TimeUtc).Take(eventCount - _config.MaxTraceEvents).Select(e => e.Id).ToList();
                    foreach (var id in oldest) _events.Delete(id);
                }
            }
            RaiseTrace();
        }
        catch { }
        return deleted;
    }

    private ArtifactRecord NewRecord(ArtifactKind kind, string title, string? description, ArtifactSource source,
        string? taskId, string? correlationId, IEnumerable<string>? tags, ArtifactRetentionPolicy retention) => new()
    {
        Kind = kind,
        Title = Clip(SecretRedactor.Redact(title ?? ""), 160),
        Description = Clip(SecretRedactor.Redact(description ?? ""), 400),
        TaskId = taskId,
        CorrelationId = correlationId,
        SourceType = source?.Type ?? ArtifactSourceType.Unknown,
        SourceId = source?.Id,
        Tags = tags?.Take(12).ToList() ?? new List<string>(),
        RetentionPolicy = retention,
    };

    private void Insert(ArtifactRecord rec)
    {
        lock (_gate) _artifacts.Insert(rec);
        RaiseArtifacts();
    }

    private string WriteBlob(string id, string ext, byte[] data)
    {
        var path = Path.Combine(_blobDir, $"{id}.{ext}");
        File.WriteAllBytes(path, data);
        return path;
    }

    private int CleanupOrphanBlobs()
    {
        try
        {
            List<ArtifactRecord> all;
            lock (_gate) all = _artifacts.FindAll().ToList();
            var referenced = ReferencedBlobPaths(all);
            var removed = 0;
            foreach (var path in OwnedBlobFiles())
            {
                if (referenced.Contains(path)) continue;
                try { File.Delete(path); removed++; } catch { }
            }
            return removed;
        }
        catch { return 0; }
    }

    private HashSet<string> ReferencedBlobPaths(IEnumerable<ArtifactRecord> records)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in records)
        {
            if (r.StorageMode != ArtifactStorageMode.FileBacked || string.IsNullOrWhiteSpace(r.StoragePath)) continue;
            if (TryOwnedBlobPath(r.StoragePath, out var full)) set.Add(full);
        }
        return set;
    }

    private IEnumerable<string> OwnedBlobFiles()
    {
        if (!Directory.Exists(_blobDir)) yield break;
        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(_blobDir, "*", SearchOption.TopDirectoryOnly).ToList(); }
        catch { yield break; }

        foreach (var f in files)
            if (TryOwnedBlobPath(f, out var full)) yield return full;
    }

    private bool TryOwnedBlobPath(string path, out string fullPath)
    {
        fullPath = "";
        try
        {
            var root = Path.GetFullPath(_blobDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                       + Path.DirectorySeparatorChar;
            var full = Path.GetFullPath(path);
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return false;
            fullPath = full;
            return true;
        }
        catch { return false; }
    }

    private static long SafeFileBytes(string? path)
    {
        try { return string.IsNullOrWhiteSpace(path) || !File.Exists(path) ? 0 : new FileInfo(path).Length; }
        catch { return 0; }
    }

    private static byte[]? SafeReadBlob(ArtifactRecord rec)
    {
        try { return string.IsNullOrEmpty(rec.StoragePath) || !File.Exists(rec.StoragePath) ? null : File.ReadAllBytes(rec.StoragePath); }
        catch { return null; }
    }

    private static (string Text, ArtifactRedactionStatus Status) RedactText(string content)
    {
        if (string.IsNullOrEmpty(content)) return (content, ArtifactRedactionStatus.NotNeeded);
        if (content.Contains("PRIVATE KEY", StringComparison.OrdinalIgnoreCase))
            return ("[content rejected: contained a private key]", ArtifactRedactionStatus.RejectedSensitive);
        var red = SecretRedactor.Redact(content);
        return (red, red.Equals(content, StringComparison.Ordinal) ? ArtifactRedactionStatus.NotNeeded : ArtifactRedactionStatus.Redacted);
    }

    private static string ContentTypeFor(ArtifactKind kind) => kind switch
    {
        ArtifactKind.Markdown or ArtifactKind.Report or ArtifactKind.WebResearchSummary or ArtifactKind.MemoryCurationSummary or ArtifactKind.AutomationRunSummary or ArtifactKind.LogSummary or ArtifactKind.DiagnosticSnapshot
            or ArtifactKind.ResearchPlan or ArtifactKind.ResearchEvidenceBundle or ArtifactKind.SourceCitationBundle or ArtifactKind.SkillLearningDraft or ArtifactKind.SkillLearningSummary or ArtifactKind.UserFeedbackSummary => "text/markdown",
        ArtifactKind.Json or ArtifactKind.ModelConfig or ArtifactKind.RagEvaluation or ArtifactKind.WebSearchResultSet or ArtifactKind.RagRetrievalSnapshot => "application/json",
        ArtifactKind.Csv => "text/csv",
        ArtifactKind.Image or ArtifactKind.Screenshot => "image/png",
        _ => "text/plain"
    };

    private static string ExtFor(ArtifactKind kind) => kind switch
    {
        ArtifactKind.Markdown or ArtifactKind.Report or ArtifactKind.ResearchPlan or ArtifactKind.ResearchEvidenceBundle or ArtifactKind.SourceCitationBundle or ArtifactKind.SkillLearningDraft or ArtifactKind.SkillLearningSummary or ArtifactKind.UserFeedbackSummary => "md",
        ArtifactKind.Json or ArtifactKind.ModelConfig or ArtifactKind.RagEvaluation or ArtifactKind.WebSearchResultSet or ArtifactKind.RagRetrievalSnapshot => "json",
        ArtifactKind.Csv => "csv",
        _ => "txt"
    };

    private static string ExtForContentType(string? ct) => (ct ?? "").ToLowerInvariant() switch
    {
        "image/png" => "png",
        "image/jpeg" or "image/jpg" => "jpg",
        "image/webp" => "webp",
        _ => "bin"
    };

    private static string Sha256(byte[] data)
    {
        try { return Convert.ToHexString(SHA256.HashData(data)); } catch { return ""; }
    }

    private static string Clip(string? s, int max) { s ??= ""; return s.Length <= max ? s : s[..max] + "…"; }

    private void RaiseArtifacts() { try { ArtifactsChanged?.Invoke(); } catch { } }
    private void RaiseTrace() { try { TraceChanged?.Invoke(); } catch { } }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _db.Dispose(); } catch { }
    }
}
