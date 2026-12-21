namespace LLATIA.Agent.ArtifactGraph;

public sealed record VisualArtifactRequest
{
    public required string Title { get; init; }

    public string? GraphId { get; init; }

    public string? TaskId { get; init; }

    public string? SessionId { get; init; }

    public string? WorktreeId { get; init; }

    public string ToolName { get; init; } = "visual-validation";

    public string ModelName { get; init; } = "offline-rules";

    public string? WorkingDirectory { get; init; }

    public string? SourcePath { get; init; }

    public int? SourceLine { get; init; }

    public string? HunkId { get; init; }

    public string? SourceFingerprint { get; init; }

    public IReadOnlyList<string> ReproductionCommands { get; init; } = [];

    public IReadOnlyList<string> DataSources { get; init; } = [];

    public required IReadOnlyList<VisualCapture> Captures { get; init; }

    public bool Sensitive { get; init; } = true;

    public string PrivacyRoute { get; init; } = "offline_rules";

    public string? LocalModelSummary { get; init; }
}

public interface IArtifactVisualValidationService
{
    ArtifactGraphSnapshot? CreateBaseline(VisualArtifactRequest request);

    ArtifactGraphSnapshot? Compare(string graphId, VisualArtifactRequest request);
}
