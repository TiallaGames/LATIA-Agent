namespace LLATIA.Agent.ArtifactGraph;

public enum VisualFindingSeverity
{
    Info,
    Warning,
    Error,
}

public enum VisualFindingKind
{
    PixelDifference,
    SizeMismatch,
    Contrast,
    Overflow,
    AccessibleName,
    TargetSize,
    VisualModel,
}

public sealed record VisualCaptureProfile(
    string Theme,
    double DpiScale,
    int Width,
    int Height)
{
    public string Key => $"{Theme.Trim().ToLowerInvariant()}@{DpiScale:0.##}";

    public string DisplayText => $"{Theme} · {DpiScale * 100:0}% · {Width}×{Height}";
}

public sealed record VisualAuditElement
{
    public required string Reference { get; init; }

    public required string Role { get; init; }

    public string Name { get; init; } = string.Empty;

    public double X { get; init; }

    public double Y { get; init; }

    public double Width { get; init; }

    public double Height { get; init; }

    public bool IsVisible { get; init; } = true;

    public bool IsFocusable { get; init; }

    public bool HasContentOverflow { get; init; }

    public string? Foreground { get; init; }

    public string? Background { get; init; }

    public double FontSize { get; init; } = 14;

    public bool IsBold { get; init; }

    public ArtifactSourceAnchor? Anchor { get; init; }
}

public sealed record VisualCapture
{
    public required VisualCaptureProfile Profile { get; init; }

    public required byte[] PngBytes { get; init; }

    public IReadOnlyList<VisualAuditElement> Elements { get; init; } = [];

    public ArtifactSourceAnchor? Source { get; init; }
}

public sealed record VisualFinding
{
    public required string Id { get; init; }

    public required VisualFindingKind Kind { get; init; }

    public required VisualFindingSeverity Severity { get; init; }

    public required string Rule { get; init; }

    public required string Message { get; init; }

    public required string ProfileKey { get; init; }

    public ArtifactSourceAnchor? Anchor { get; init; }

    public double? X { get; init; }

    public double? Y { get; init; }

    public double? Width { get; init; }

    public double? Height { get; init; }
}

public sealed record VisualEvaluationReport
{
    public const string CurrentRubric = "LLATIA visual rubric 1.0";

    public string Rubric { get; init; } = CurrentRubric;

    public required VisualCaptureProfile Profile { get; init; }

    public double ChangedPixelRatio { get; init; }

    public double MeanColorDelta { get; init; }

    public double Similarity { get; init; }

    public IReadOnlyList<VisualFinding> Findings { get; init; } = [];

    public string PrivacyRoute { get; init; } = "offline_rules";

    public string? LocalModelSummary { get; init; }

    public DateTimeOffset EvaluatedUtc { get; init; } = DateTimeOffset.UtcNow;

    public bool Passed => Findings.All(finding => finding.Severity != VisualFindingSeverity.Error);

    public string Summary =>
        $"{(Passed ? "Pass" : "Attention")} · {Similarity:P1} similar · " +
        $"{Findings.Count(finding => finding.Severity == VisualFindingSeverity.Error)} errors · " +
        $"{Findings.Count(finding => finding.Severity == VisualFindingSeverity.Warning)} warnings";
}

public sealed record VisualEvaluationResult(
    VisualEvaluationReport Report,
    byte[] DiffPng);
