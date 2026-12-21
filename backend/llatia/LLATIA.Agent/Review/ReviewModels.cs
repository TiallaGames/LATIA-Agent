using System.Security.Cryptography;
using System.Text;

namespace LLATIA.Agent.Review;

public enum ReviewDiffLineKind
{
    Metadata,
    Hunk,
    Context,
    Added,
    Removed,
}

public sealed record ReviewDiffLine(
    long Index,
    string Text,
    ReviewDiffLineKind Kind,
    int? OldLine,
    int? NewLine,
    string? HunkId)
{
    public bool IsAdded => Kind == ReviewDiffLineKind.Added;

    public bool IsRemoved => Kind == ReviewDiffLineKind.Removed;

    public bool IsContext => Kind is ReviewDiffLineKind.Context
        or ReviewDiffLineKind.Metadata
        or ReviewDiffLineKind.Hunk;

    public string LineNumberText => (OldLine, NewLine) switch
    {
        (not null, not null) => $"{OldLine} {NewLine}",
        (not null, null) => $"{OldLine} −",
        (null, not null) => $"+ {NewLine}",
        _ => string.Empty,
    };
}

public sealed record ReviewHunkDescriptor(
    string Id,
    string Header,
    long DiffLineIndex,
    int OldStart,
    int OldCount,
    int NewStart,
    int NewCount);

public sealed record ReviewDiffWindow(
    string Path,
    int Start,
    int PageSize,
    IReadOnlyList<ReviewDiffLine> Lines,
    IReadOnlyList<ReviewHunkDescriptor> Hunks,
    long ScannedLineCount,
    bool HasPrevious,
    bool HasNext,
    bool Truncated,
    string Fingerprint,
    string StatusText);

public enum ReviewSuggestionState
{
    None,
    Pending,
    Accepted,
    Rejected,
    Stale,
}

public sealed record ReviewInlineComment
{
    public required string Id { get; init; }

    public required string WorktreeId { get; init; }

    public required string FilePath { get; init; }

    public required long DiffLineIndex { get; init; }

    public int? OldLine { get; init; }

    public int? NewLine { get; init; }

    public string? HunkId { get; init; }

    public required string Body { get; init; }

    public string? Suggestion { get; init; }

    public string? ExpectedFileHash { get; init; }

    public ReviewSuggestionState SuggestionState { get; init; }

    public DateTimeOffset CreatedUtc { get; init; }

    public DateTimeOffset UpdatedUtc { get; init; }

    public string? ExternalCommentId { get; init; }

    public bool HasSuggestion => !string.IsNullOrWhiteSpace(Suggestion);

    public bool CanAccept => HasSuggestion && SuggestionState == ReviewSuggestionState.Pending;

    public string LocationText => NewLine is { } line
        ? $"{FilePath}:{line}"
        : FilePath;
}

public enum ReviewValidationStatus
{
    Planned,
    Queued,
    Running,
    Passed,
    Failed,
    Skipped,
}

public sealed record ReviewValidationStep(
    string Id,
    string Kind,
    string Executable,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    string Reason,
    IReadOnlyList<string> AffectedFiles)
{
    public string DisplayCommand => string.Join(
        " ",
        new[] { Executable }.Concat(Arguments).Select(QuoteArgument));

    private static string QuoteArgument(string value)
        => value.Any(char.IsWhiteSpace) || value.Contains('"', StringComparison.Ordinal)
            ? '"' + value.Replace("\"", "\\\"", StringComparison.Ordinal) + '"'
            : value;
}

public sealed record ReviewValidationPlan(
    string Id,
    string WorktreeId,
    string Fingerprint,
    IReadOnlyList<ReviewValidationStep> Steps,
    DateTimeOffset CreatedUtc)
{
    public const string ManualEvidenceStepId = "manual-review-evidence";

    public bool RequiresExplicitEvidence { get; init; }

    public string? EvidenceReason { get; init; }

    public bool HasSteps => Steps.Count > 0;

    public bool RequiresManualEvidence => RequiresExplicitEvidence && !HasSteps;

    public string Summary => HasSteps
        ? $"{Steps.Count} affected-scope validation step(s)"
        : RequiresManualEvidence
            ? "No executable validation step was inferred; persisted manual evidence is required"
            : "No executable validation step was inferred";
}

public sealed record ReviewValidationResult(
    string Id,
    string PlanId,
    string StepId,
    ReviewValidationStatus Status,
    DateTimeOffset StartedUtc,
    DateTimeOffset? FinishedUtc,
    int? ExitCode,
    string Summary,
    string? ReceiptId,
    string? ArtifactReference);

public sealed record StructuredChangeSummary
{
    public required string WorktreeId { get; init; }

    public required string Fingerprint { get; init; }

    public IReadOnlyList<string> Plan { get; init; } = [];

    public IReadOnlyList<string> ModifiedFiles { get; init; } = [];

    public IReadOnlyList<string> Risks { get; init; } = [];

    public IReadOnlyList<string> Tests { get; init; } = [];

    public IReadOnlyList<string> UnresolvedItems { get; init; } = [];

    public IReadOnlyList<string> Artifacts { get; init; } = [];

    public DateTimeOffset UpdatedUtc { get; init; }
}

public sealed record ReviewCheckpoint
{
    public required string Id { get; init; }

    public required string WorktreeId { get; init; }

    public required string RepositoryRoot { get; init; }

    public required string Branch { get; init; }

    public required string HeadCommit { get; init; }

    public required string BaseCommit { get; init; }

    public required string DiffFingerprint { get; init; }

    public required string Fingerprint { get; init; }

    public required string ConfirmedBy { get; init; }

    public DateTimeOffset ConfirmedUtc { get; init; }

    public string? ChangeSummaryFingerprint { get; init; }
}

public sealed record ReviewCheckpointContext(
    string WorktreeId,
    string RepositoryRoot,
    string Branch,
    string HeadCommit,
    string BaseCommit,
    string DiffFingerprint,
    string ChangeSummaryFingerprint)
{
    public string Fingerprint => ReviewFingerprint.Compute(
    [
        Path.GetFullPath(RepositoryRoot),
        WorktreeId,
        Branch,
        HeadCommit,
        BaseCommit,
        DiffFingerprint,
        ChangeSummaryFingerprint,
    ]);
}

public sealed record ReviewWorkflowState
{
    public int Version { get; init; } = 1;

    public string WorktreeId { get; init; } = string.Empty;

    public IReadOnlyList<ReviewInlineComment> Comments { get; init; } = [];

    public ReviewValidationPlan? ValidationPlan { get; init; }

    public IReadOnlyList<ReviewValidationResult> ValidationResults { get; init; } = [];

    public StructuredChangeSummary? ChangeSummary { get; init; }

    public ReviewCheckpoint? Checkpoint { get; init; }
}

public static class ReviewFingerprint
{
    public static string Compute(IEnumerable<string> values)
    {
        var canonical = string.Join(
            "\n",
            values.Where(value => value is not null).Select(value => value.Replace("\r\n", "\n", StringComparison.Ordinal)));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }
}
