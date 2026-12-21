
using System;
using System.Collections.Generic;

namespace LLATIA.Core.Artifacts;

public sealed record ArtifactStorageStats(
    int ArtifactCount,
    long TotalBytes,
    int ScreenshotCount,
    int TraceCount,
    int EventCount,
    long InlineBytes = 0,
    long FileBackedBytes = 0,
    long ExternalReferenceBytes = 0,
    long DatabaseBytes = 0,
    long BlobBytes = 0,
    int BlobFileCount = 0,
    long OrphanBlobBytes = 0,
    int OrphanBlobCount = 0)
{
    public long PhysicalBytes => Math.Max(0, DatabaseBytes) + Math.Max(0, BlobBytes);
}

public interface IArtifactStore
{
    ArtifactRecord? CreateText(ArtifactKind kind, string title, string content, ArtifactSource source,
        string? taskId = null, string? correlationId = null, string? description = null,
        IEnumerable<string>? tags = null, ArtifactRetentionPolicy retention = ArtifactRetentionPolicy.Default);

    ArtifactRecord? CreateBytes(ArtifactKind kind, string title, byte[] data, string contentType, ArtifactSource source,
        string? taskId = null, string? correlationId = null, string? description = null,
        ArtifactRetentionPolicy retention = ArtifactRetentionPolicy.Default);

    ArtifactRecord? CreateFileReference(ArtifactKind kind, string title, string filePath, ArtifactSource source,
        string? taskId = null, string? correlationId = null);

    ArtifactMetadata? GetMetadata(string id);
    ArtifactPreview? GetPreview(string id, int maxChars = 4000);
    byte[]? GetBytes(string id);
    string? GetText(string id);

    IReadOnlyList<ArtifactMetadata> Recent(int max = 50);
    IReadOnlyList<ArtifactMetadata> ByTask(string taskId);
    IReadOnlyList<ArtifactMetadata> ByCorrelation(string correlationId);
    IReadOnlyList<ArtifactMetadata> ByKind(ArtifactKind kind, int max = 50);
    IReadOnlyList<ArtifactMetadata> ByTag(string tag, int max = 50);

    bool Delete(string id);

    ArtifactStorageStats Stats();

    int Cleanup();

    event Action? ArtifactsChanged;
}

public interface ITraceStore
{
    TraceRecord EnsureTrace(string traceId, string title, TraceSourceType sourceType,
        string? taskId = null, string? correlationId = null, string? sourceId = null);

    void Append(string traceId, TraceEventType type, string message, TraceSeverity severity = TraceSeverity.Info,
        string? detail = null, string? artifactId = null, string? taskId = null, string? correlationId = null);

    IReadOnlyList<TraceRecord> RecentTraces(int max = 50);
    TraceRecord? GetTrace(string traceId);
    TraceRecord? ByTask(string taskId);
    IReadOnlyList<TraceEvent> Timeline(string traceId, int max = 500);
    IReadOnlyList<TraceRecord> Query(TraceQuery query);

    int CleanupTraces();

    event Action? TraceChanged;
}
