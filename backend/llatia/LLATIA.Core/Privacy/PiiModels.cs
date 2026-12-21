
using System;
using System.Collections.Generic;
using LLATIA.Core.Events;

namespace LLATIA.Core.Privacy
{
    public enum PiiEntityType
    {
        Email = 0, Phone, Address, PersonName, ApiKey, BearerToken, Password, PrivateKey, AuthToken,
        CreditCard, GovernmentId, BankAccount, LocalPath, WorkspacePath, UrlWithSecret,
        Medical, Financial, Location, UnknownSensitive,
    }

    public enum PiiRiskLevel { Low = 0, Medium = 1, High = 2, Critical = 3 }

    public enum PiiScrubAction
    {
        Allow = 0, MarkSensitive, Redact, Hash, StoreSummaryOnly, RequireUserReview, RejectStorage,
    }

    public enum PiiContentSource
    {
        UserAuthored = 0,
        ModelExtracted,
        WebDerived,
        ToolOutput,
        Diagnostic,
        AgentConversation,
    }

    public sealed record PiiDetectionRequest(string? Text)
    {
        public PiiContentSource Source { get; init; } = PiiContentSource.ModelExtracted;
        public string Surface { get; init; } = "memory";
    }

    public sealed record PiiEntity(
        PiiEntityType Type,
        PiiRiskLevel Risk,
        int Start,
        int Length,
        string RedactedPreview,
        PiiScrubAction RecommendedAction,
        double Confidence,
        string PolicyReason);

    public sealed record PiiDetectionResult(
        IReadOnlyList<PiiEntity> Entities,
        PiiScrubAction Action,
        PiiRiskLevel WorstRisk,
        string RedactedText,
        string Summary)
    {
        public bool HasFindings => Entities.Count > 0;
        public static PiiDetectionResult Clean(string text) => new(
            Array.Empty<PiiEntity>(), PiiScrubAction.Allow, PiiRiskLevel.Low, text, "no sensitive entities detected");
    }

    public sealed record PiiScrubPolicy
    {
        public bool AskBeforeSensitiveMemory { get; init; } = true;

        public bool RedactLocalPaths { get; init; } = true;

        public bool RejectWebDerivedPii { get; init; } = true;

        public bool DetectWeakHeuristics { get; init; }

        public int MaxEntitiesReported { get; init; } = 32;

        public PiiScrubPolicy Normalized() => this with
        {
            MaxEntitiesReported = Math.Clamp(MaxEntitiesReported, 4, 256),
        };
    }

    public sealed record PiiReviewRequest(
        string SubjectId,
        string Surface,
        IReadOnlyList<PiiEntityType> EntityTypes,
        PiiRiskLevel WorstRisk,
        string RedactedPreview);

    public enum PiiReviewDecision { ApproveStore = 0, StoreRedacted, Reject, KeepSensitive }

    public interface IPiiScrubber
    {
        PiiScrubPolicy Policy { get; }

        PiiDetectionResult Detect(PiiDetectionRequest request);

        string Scrub(string? text, PiiContentSource source = PiiContentSource.Diagnostic);
    }


    public sealed record PiiDetected(string Surface, PiiEntityType Type, PiiRiskLevel Risk, long TotalDetections) : DomainEvent
    {
        public override string EventName => "pii.detected";
        public override string Summary => $"PII detected on {Surface}: {Type} ({Risk}); {TotalDetections} total";
    }

    public sealed record PiiScrubbed(string Surface, int EntityCount, PiiScrubAction Action) : DomainEvent
    {
        public override string EventName => "pii.scrubbed";
        public override string Summary => $"PII scrub on {Surface}: {EntityCount} entit(ies) → {Action}";
    }

    public sealed record PiiReviewRequested(string Surface, PiiRiskLevel Risk, int EntityCount) : DomainEvent
    {
        public override string EventName => "pii.review-requested";
        public override string Summary => $"Sensitive content on {Surface} awaits review ({EntityCount} entit(ies), {Risk})";
    }

    public sealed record PiiReviewDecisionRecorded(string Surface, PiiReviewDecision Decision) : DomainEvent
    {
        public override string EventName => "pii.review-decision";
        public override string Summary => $"Sensitive-content review on {Surface}: {Decision}";
    }

    public sealed record SensitiveMemoryRejected(PiiEntityType Type, long TotalRejected) : DomainEvent
    {
        public override string EventName => "pii.memory-rejected";
        public override string Summary => $"Sensitive content was NOT stored as memory ({Type}); {TotalRejected} total";
    }
}
