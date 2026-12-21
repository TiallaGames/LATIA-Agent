using System.Text.Json.Serialization;

namespace LLATIA.Agent.ArtifactGraph;

public enum ArtifactGraphNodeKind
{
    Source,
    Preview,
    Screenshot,
    Test,
    Diff,
    Provenance,
    Evaluation,
}

public enum ArtifactAnchorKind
{
    None,
    Dom,
    Control,
    File,
    Hunk,
}

public sealed record ArtifactSourceAnchor
{
    public ArtifactAnchorKind Kind { get; init; }

    public string? FilePath { get; init; }

    public int? Line { get; init; }

    public string? HunkId { get; init; }

    public string? DomSelector { get; init; }

    public string? ControlId { get; init; }

    public string? PageUrl { get; init; }

    [JsonIgnore]
    public string DisplayText => Kind switch
    {
        ArtifactAnchorKind.Hunk => $"{FilePath ?? "file"}:{Line?.ToString() ?? "?"} · {HunkId ?? "hunk"}",
        ArtifactAnchorKind.File => Line is { } line ? $"{FilePath}:{line}" : FilePath ?? "file",
        ArtifactAnchorKind.Dom => $"{PageUrl ?? "page"} · {DomSelector ?? "DOM"}",
        ArtifactAnchorKind.Control => ControlId ?? "control",
        _ => "No source anchor",
    };
}

public sealed record ArtifactGraphNode
{
    public required string Id { get; init; }

    public required ArtifactGraphNodeKind Kind { get; init; }

    public required string Label { get; init; }

    public string? ArtifactId { get; init; }

    public string? ContentHash { get; init; }

    public string? MediaType { get; init; }

    public string? Phase { get; init; }

    public string? Theme { get; init; }

    public double? DpiScale { get; init; }

    public int? Width { get; init; }

    public int? Height { get; init; }

    public ArtifactSourceAnchor? Source { get; init; }

    public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record ArtifactGraphEdge(
    string From,
    string To,
    string Relation);

public sealed record ArtifactAnnotation
{
    public required string Id { get; init; }

    public required string NodeId { get; init; }

    public required string Body { get; init; }

    public double X { get; init; }

    public double Y { get; init; }

    public double Width { get; init; } = 0.02;

    public double Height { get; init; } = 0.02;

    public required ArtifactSourceAnchor Anchor { get; init; }

    public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record ArtifactReproductionRecipe
{
    public const string CurrentSchema = "llatia.visual-artifact/v1";

    public string Schema { get; init; } = CurrentSchema;

    public string Producer { get; init; } = "LLATIA Desktop";

    public string Tool { get; init; } = "visual-validation";

    public string Model { get; init; } = "offline-rules";

    public string Rubric { get; init; } = VisualEvaluationReport.CurrentRubric;

    public string? WorkingDirectory { get; init; }

    public string? SourceFingerprint { get; init; }

    public string? WorktreeId { get; init; }

    public IReadOnlyList<string> Commands { get; init; } = [];

    public IReadOnlyList<string> DataSources { get; init; } = [];

    public IReadOnlyList<VisualCaptureProfile> CaptureMatrix { get; init; } = [];

    public bool ChatIndependent { get; init; } = true;

    public bool PixelsRemainLocal { get; init; } = true;
}

public sealed record ArtifactGraphDocument
{
    public const int CurrentVersion = 1;

    public int Version { get; init; } = CurrentVersion;

    public required string GraphId { get; init; }

    public int Revision { get; init; } = 1;

    public required string Title { get; init; }

    public string? TaskId { get; init; }

    public string? SessionId { get; init; }

    public string? WorktreeId { get; init; }

    public string? Summary { get; init; }

    public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;

    public DateTimeOffset UpdatedUtc { get; init; } = DateTimeOffset.UtcNow;

    public IReadOnlyList<ArtifactGraphNode> Nodes { get; init; } = [];

    public IReadOnlyList<ArtifactGraphEdge> Edges { get; init; } = [];

    public IReadOnlyList<ArtifactAnnotation> Annotations { get; init; } = [];

    public IReadOnlyList<VisualFinding> Findings { get; init; } = [];

    public required ArtifactReproductionRecipe Reproduction { get; init; }

    [JsonIgnore]
    public bool HasComparison => Nodes.Any(node => node.Kind == ArtifactGraphNodeKind.Diff);
}

public sealed record ArtifactGraphSnapshot(
    ArtifactGraphDocument Document,
    string ManifestArtifactId,
    DateTimeOffset SavedUtc);
