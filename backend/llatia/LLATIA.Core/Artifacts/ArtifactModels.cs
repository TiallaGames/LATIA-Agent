
using System;
using System.Collections.Generic;

namespace LLATIA.Core.Artifacts;

public enum ArtifactKind
{
    Markdown, PlainText, Json, Csv, Image, Screenshot, Report, LogSummary, DiagnosticSnapshot,
    ModelConfig, RagEvaluation, WebResearchSummary, MemoryCurationSummary, AutomationRunSummary, Unknown,
    WebPageSnapshot, WebExtractedText, WebSearchResultSet,
    ResearchPlan, ResearchEvidenceBundle, SourceCitationBundle, RagRetrievalSnapshot,
    SkillLearningDraft, SkillLearningSummary, UserFeedbackSummary, CodeSnippet
}

public enum ArtifactStorageMode { Inline, FileBacked, ExternalReference }

public enum ArtifactRedactionStatus { NotNeeded, Redacted, RejectedSensitive, Unknown }

public enum ArtifactRetentionPolicy { Default, Pinned, Ephemeral }

public enum ArtifactSourceType { Task, Skill, Subagent, Connector, Browser, Automation, Permission, Diagnostic, Manual, Unknown }

public sealed record ArtifactSource(ArtifactSourceType Type, string? Id = null)
{
    public static ArtifactSource Manual { get; } = new(ArtifactSourceType.Manual);
}

public sealed record ArtifactRef(string ArtifactId, ArtifactKind Kind, string Title);

public sealed record ArtifactError(string Message, string? Detail = null);

public sealed class ArtifactRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public ArtifactKind Kind { get; set; } = ArtifactKind.Unknown;
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public string? TaskId { get; set; }
    public string? CorrelationId { get; set; }
    public ArtifactSourceType SourceType { get; set; } = ArtifactSourceType.Unknown;
    public string? SourceId { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    public long SizeBytes { get; set; }
    public string ContentType { get; set; } = "text/plain";
    public ArtifactStorageMode StorageMode { get; set; } = ArtifactStorageMode.Inline;

    public string? StoragePath { get; set; }

    public string? InlineContent { get; set; }

    public List<string> Tags { get; set; } = new();
    public ArtifactRetentionPolicy RetentionPolicy { get; set; } = ArtifactRetentionPolicy.Default;
    public string PreviewText { get; set; } = "";
    public ArtifactRedactionStatus RedactionStatus { get; set; } = ArtifactRedactionStatus.Unknown;

    public string? ContentHash { get; set; }

    public bool IsImage => Kind is ArtifactKind.Image or ArtifactKind.Screenshot;
    public ArtifactRef ToRef() => new(Id, Kind, Title);
    public ArtifactMetadata ToMetadata() => new(Id, Kind, Title, Description, TaskId, CorrelationId, SizeBytes, ContentType, CreatedUtc, RedactionStatus, new List<string>(Tags), RetentionPolicy);
}

public sealed record ArtifactMetadata(
    string Id, ArtifactKind Kind, string Title, string Description, string? TaskId, string? CorrelationId,
    long SizeBytes, string ContentType, DateTime CreatedUtc, ArtifactRedactionStatus RedactionStatus,
    IReadOnlyList<string> Tags, ArtifactRetentionPolicy RetentionPolicy);

public sealed record ArtifactPreview
{
    public required ArtifactMetadata Metadata { get; init; }
    public string PreviewText { get; init; } = "";
    public bool IsImage { get; init; }
    public byte[]? ImageBytes { get; init; }
    public string? ImagePath { get; init; }
    public bool Truncated { get; init; }
}

public sealed record ArtifactRetentionConfig
{
    public int MaxArtifacts { get; init; } = 500;
    public long MaxTotalBytes { get; init; } = 256L * 1024 * 1024;
    public int MaxScreenshots { get; init; } = 50;
    public int MaxInlineBytes { get; init; } = 64 * 1024;
    public long MaxArtifactBytes { get; init; } = 16L * 1024 * 1024;
    public int MaxTraces { get; init; } = 1000;
    public int MaxTraceEvents { get; init; } = 20000;
    public TimeSpan MaxTraceAge { get; init; } = TimeSpan.FromDays(30);
    public bool CleanupOnStartup { get; init; } = true;
}
