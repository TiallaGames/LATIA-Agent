
using System;
using System.Collections.Generic;
using LLATIA.Core.Events;

namespace LLATIA.Core.Memory.Profile;

public enum MemoryProfileSection
{
    All = 0,
    UserProfile,
    Preferences,
    ProjectFacts,
    Episodic,
    ProceduralSkill,
    SensitiveHidden,
    ChangeHistory
}

public enum MemoryVisibilityState { Visible = 0, Hidden, Sensitive, Expired }

public enum MemoryProfileSort { Recency = 0, Importance, Confidence }

public enum MemoryEditAction
{
    Correct,
    Approve,
    Reject,
    MarkImportant,
    MarkOutdated,
    MarkSensitive,
    Hide,
    Unhide,
    AddNote,
    RequestForget
}

public sealed record ProfileFact
{
    public required string MemoryId { get; init; }
    public string Key { get; init; } = "";
    public string Content { get; init; } = "";
    public string Trust { get; init; } = nameof(MemoryTrust.Normal);
    public double Confidence { get; init; } = 1.0;
    public DateTime UpdatedUtc { get; init; }
    public bool IsUserVerified { get; init; }
}

public sealed record UserPreference
{
    public required string MemoryId { get; init; }
    public string Content { get; init; } = "";
    public DateTime UpdatedUtc { get; init; }
    public bool IsUserVerified { get; init; }
}

public sealed record EditableUserProfile
{
    public IReadOnlyList<ProfileFact> Facts { get; init; } = Array.Empty<ProfileFact>();
    public IReadOnlyList<UserPreference> Preferences { get; init; } = Array.Empty<UserPreference>();
    public DateTimeOffset GeneratedUtc { get; init; } = DateTimeOffset.UtcNow;
    public string Summary => $"{Facts.Count} profile fact(s), {Preferences.Count} preference(s)";
}

public sealed record MemoryEditRequest
{
    public required string MemoryId { get; init; }
    public required MemoryEditAction Action { get; init; }
    public string? CorrectionText { get; init; }
    public string? Note { get; init; }
    public string Source { get; init; } = "Memory Palace";
}

public sealed record MemoryEditResult
{
    public required string MemoryId { get; init; }
    public required MemoryEditAction Action { get; init; }
    public bool Success { get; init; }
    public string? FeedbackId { get; init; }
    public string? Error { get; init; }

    public static MemoryEditResult Ok(string memoryId, MemoryEditAction action, string? feedbackId) =>
        new() { MemoryId = memoryId, Action = action, Success = true, FeedbackId = feedbackId };
    public static MemoryEditResult Fail(string memoryId, MemoryEditAction action, string error) =>
        new() { MemoryId = memoryId, Action = action, Success = false, Error = error };
}

public sealed record MemoryChangeRecord
{
    public DateTimeOffset WhenUtc { get; init; }
    public string MemoryId { get; init; } = "";
    public string Action { get; init; } = "";
    public string TargetLabel { get; init; } = "";
    public string? PreviousValueSummary { get; init; }
    public string? Detail { get; init; }
    public string Source { get; init; } = "";
}


public sealed record MemoryProfileViewedEvent(string Section, int Items) : DomainEvent
{
    public override string EventName => "MemoryProfileViewed";
    public override string Summary => $"Memory profile viewed: {Section} ({Items} item(s))";
}

public sealed record MemoryEditRequestedEvent(string Action, string Layer) : DomainEvent
{
    public override string EventName => "MemoryEditRequested";
    public override string Summary => $"Memory edit requested: {Action} on a {Layer} memory";
}

public sealed record MemoryEditedEvent(string Action, bool Applied) : DomainEvent
{
    public override string EventName => "MemoryEdited";
    public override string Summary => $"Memory edit {(Applied ? "applied" : "recorded")}: {Action}";
}

public sealed record MemoryCorrectionSubmittedEvent(string Layer) : DomainEvent
{
    public override string EventName => "MemoryCorrectionSubmitted";
    public override string Summary => $"User correction submitted for a {Layer} memory";
}

public sealed record MemoryVisibilityChangedEvent(string NewState) : DomainEvent
{
    public override string EventName => "MemoryVisibilityChanged";
    public override string Summary => $"Memory visibility changed -> {NewState}";
}

public sealed record UserProfileFactUpdatedEvent(string Action) : DomainEvent
{
    public override string EventName => "UserProfileFactUpdated";
    public override string Summary => $"User profile fact updated ({Action})";
}

public sealed record MemoryChangeHistoryRecordedEvent(string Action) : DomainEvent
{
    public override string EventName => "MemoryChangeHistoryRecorded";
    public override string Summary => $"Memory change history entry recorded ({Action})";
}
