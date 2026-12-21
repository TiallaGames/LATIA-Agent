
using System;
using System.Collections.Generic;
using LiteDB;

namespace LLATIA.Core.Memory.Feedback;

public enum UserFeedbackTargetType
{
    Memory,
    RetrievalResult,
    ResearchEvidence,
    ResearchCitation,
    Artifact,
    AgentTask,
    AssistantAnswer,
    ToolResult
}

public enum UserFeedbackKind
{
    Approve,
    Reject,
    Correct,
    RateHelpful,
    RateUnhelpful,
    MarkOutdated,
    MarkSensitive,
    MarkImportant,
    MarkWrong,
    AddNote
}

public enum UserFeedbackDecision
{
    Recorded,
    Applied,
    Skipped,
    Reverted,
    Failed
}

public enum FeedbackRedactionStatus { NotNeeded, Redacted, RejectedSensitive }

public sealed record UserFeedbackTarget(UserFeedbackTargetType Type, string Id)
{
    public string? Reference { get; init; }

    public string? Label { get; init; }

    public static UserFeedbackTarget For(UserFeedbackTargetType type, string id, string? reference = null, string? label = null)
        => new(type, id) { Reference = reference, Label = label };
}

public sealed record UserCorrection
{
    public string? Text { get; init; }

    public IReadOnlyDictionary<string, string>? Fields { get; init; }

    public string? PreviousValueSummary { get; init; }

    public bool HasContent => !string.IsNullOrWhiteSpace(Text) || (Fields is { Count: > 0 });
}

public sealed record FeedbackWeight
{
    public double Approved { get; init; } = 1.0;
    public double Helpful { get; init; } = 0.6;
    public double Important { get; init; } = 1.0;
    public double RejectedPenalty { get; init; } = 2.0;
    public double WrongPenalty { get; init; } = 3.0;
    public double OutdatedPenalty { get; init; } = 0.8;
    public double SensitivePenalty { get; init; } = 1.5;
    public double UnhelpfulPenalty { get; init; } = 0.5;

    public double ResearchUseful { get; init; } = 0.12;
    public double ResearchWrong { get; init; } = 0.30;
    public double ResearchOutdated { get; init; } = 0.15;
    public double ResearchTrusted { get; init; } = 0.10;
    public double ResearchDistrusted { get; init; } = 0.20;
    public double ResearchMaxAbs { get; init; } = 0.30;

    public static FeedbackWeight Default { get; } = new();
}

public sealed record FeedbackPolicy
{
    public bool ExcludeRejectedByDefault { get; init; } = true;
    public bool ExcludeWrongByDefault { get; init; } = true;
    public bool ExcludeSensitiveByDefault { get; init; } = true;
    public bool DownrankOutdated { get; init; } = true;

    public bool RequirePermissionToMutateMemory { get; init; } = true;

    public bool PreferHideOverDelete { get; init; } = true;

    public bool AllowDomainTrustFromSingleRating { get; init; }

    public int MaxNoteChars { get; init; } = 600;
    public int MaxCorrectionChars { get; init; } = 1000;
    public int MaxLabelChars { get; init; } = 160;
    public int MaxPreviousValueChars { get; init; } = 400;

    public FeedbackWeight Weights { get; init; } = FeedbackWeight.Default;

    public static FeedbackPolicy Default { get; } = new();
}

public sealed record FeedbackSummary
{
    public UserFeedbackTargetType TargetType { get; init; }
    public string TargetId { get; init; } = "";

    public bool Approved { get; init; }
    public bool Rejected { get; init; }
    public bool Corrected { get; init; }
    public bool Outdated { get; init; }
    public bool Sensitive { get; init; }
    public bool Important { get; init; }
    public bool Wrong { get; init; }

    public int HelpfulCount { get; init; }
    public int UnhelpfulCount { get; init; }
    public int NoteCount { get; init; }
    public int TotalCount { get; init; }

    public double Score { get; init; }

    public DateTimeOffset? LatestUtc { get; init; }

    public bool HasFeedback => TotalCount > 0;

    public bool HiddenByDefault { get; init; }

    public static FeedbackSummary Empty(UserFeedbackTargetType type, string id)
        => new() { TargetType = type, TargetId = id };
}

public sealed class UserFeedbackRecord
{
    public ObjectId Id { get; set; } = ObjectId.NewObjectId();

    public string FeedbackId { get; set; } = Guid.NewGuid().ToString("N");

    public UserFeedbackTargetType TargetType { get; set; }
    public string TargetId { get; set; } = "";

    public string? TargetReference { get; set; }

    public string? TargetLabel { get; set; }

    public string? MemoryId { get; set; }
    public string? ArtifactId { get; set; }
    public string? TaskId { get; set; }
    public string? CorrelationId { get; set; }

    public UserFeedbackKind Kind { get; set; }

    public int? Rating { get; set; }

    public string? CorrectionText { get; set; }

    public Dictionary<string, string>? CorrectedFields { get; set; }

    public string? PreviousValueSummary { get; set; }

    public string? Note { get; set; }

    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    public string Source { get; set; } = "User";

    public UserFeedbackDecision Status { get; set; } = UserFeedbackDecision.Recorded;

    public FeedbackRedactionStatus Redaction { get; set; } = FeedbackRedactionStatus.NotNeeded;

    public string? ResultingMemoryId { get; set; }

    public string? ResultingProposalId { get; set; }

    public bool FromUser { get; set; } = true;

    public string? Error { get; set; }

    [BsonIgnore] public bool IsCorrection => Kind == UserFeedbackKind.Correct;
}

public sealed record UserFeedbackSubmission
{
    public required UserFeedbackTargetType TargetType { get; init; }
    public required string TargetId { get; init; }
    public required UserFeedbackKind Kind { get; init; }

    public string? TargetReference { get; init; }
    public string? TargetLabel { get; init; }

    public string? MemoryId { get; init; }
    public string? ArtifactId { get; init; }
    public string? TaskId { get; init; }
    public string? CorrelationId { get; init; }

    public int? Rating { get; init; }
    public UserCorrection? Correction { get; init; }
    public string? Note { get; init; }

    public string Source { get; init; } = "User";

    public bool FromUser { get; init; } = true;

    public bool ApplyToMemory { get; init; } = true;
}
