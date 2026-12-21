
using System;
using System.Collections.Generic;
using System.Linq;
using LLATIA.Core.Events;
using LLATIA.Core.Memory;
using LLATIA.Core.Privacy;
using LLATIA.Core.Security;
using SharedTrust = LLATIA.Trust;

namespace LLATIA.Core.Trust;

public enum MemoryWriterKind
{
    Extraction = 0,
    DreamingSynthesis = 1,
    CuratorApply = 2,
    FeedbackCorrection = 3,
    AgentLearning = 4,
    Research = 5,
    SkillLearning = 6,
    ManualImport = 7,
    LegacyUncovered = 8,
    AgentProviderSync = 9
}

public static class MemoryWriterCoverage
{
    public static IReadOnlyDictionary<MemoryWriterKind, bool> Covered { get; } =
        new Dictionary<MemoryWriterKind, bool>
        {
            [MemoryWriterKind.Extraction] = true,
            [MemoryWriterKind.AgentLearning] = true,
            [MemoryWriterKind.Research] = true,
            [MemoryWriterKind.AgentProviderSync] = true,
            [MemoryWriterKind.DreamingSynthesis] = false,
            [MemoryWriterKind.CuratorApply] = false,
            [MemoryWriterKind.FeedbackCorrection] = false,
            [MemoryWriterKind.SkillLearning] = false,
            [MemoryWriterKind.ManualImport] = false,
            [MemoryWriterKind.LegacyUncovered] = false,
        };
}

public enum MemoryWriteAction { Store = 0, StoreHidden = 1, Quarantine = 2, Reject = 3 }

public sealed record MemoryWriteRequest
{
    public required SemanticMemoryRecord Record { get; init; }
    public MemoryWriterKind Writer { get; init; } = MemoryWriterKind.LegacyUncovered;
    public InformationTrust SourceTrust { get; init; } = InformationTrust.ModelInferred;
    public PiiContentSource ContentSource { get; init; } = PiiContentSource.ModelExtracted;
    public bool UserAuthored { get; init; }
    public string? CorrelationId { get; init; }
}

public sealed record MemoryWriteVerdict(
    MemoryWriteAction Action,
    SemanticMemoryRecord Record,
    IReadOnlyList<string> Reasons)
{
    public string? QuarantineId { get; init; }
    public bool Allowed => Action is MemoryWriteAction.Store or MemoryWriteAction.StoreHidden
        or MemoryWriteAction.Quarantine;
}

public interface IMemoryWriteGate
{
    MemoryWriteVerdict Evaluate(MemoryWriteRequest request);
}

public static class ContaminationHeuristics
{
    public static readonly System.Text.RegularExpressions.Regex InjectionRx =
        SharedTrust.ContaminationHeuristics.InjectionPattern;

    public static readonly System.Text.RegularExpressions.Regex TamperRx =
        SharedTrust.ContaminationHeuristics.TamperingPattern;

    public static bool LooksInjected(string? text)
        => SharedTrust.ContaminationHeuristics.LooksInjected(text);

    public static bool LooksTampering(string? text)
        => SharedTrust.ContaminationHeuristics.LooksTampering(text);
}

public sealed class MemoryWriteGate : IMemoryWriteGate
{
    private const int RecentSignatureWindow = 128;

    private readonly object _gate = new();
    private readonly IPiiScrubber? _pii;
    private readonly IQuarantineStore? _quarantine;
    private readonly ISecurityPolicyCenter? _policy;
    private readonly IDomainEventBus? _bus;
    private readonly Queue<string> _recentSignatures = new();
    private readonly HashSet<string> _recentSignatureSet = new(StringComparer.Ordinal);

    public MemoryWriteGate(
        IPiiScrubber? piiScrubber = null,
        IQuarantineStore? quarantineStore = null,
        ISecurityPolicyCenter? securityPolicy = null,
        IDomainEventBus? bus = null)
    {
        _pii = piiScrubber;
        _quarantine = quarantineStore;
        _policy = securityPolicy;
        _bus = bus;
    }

    public MemoryWriteVerdict Evaluate(MemoryWriteRequest request)
    {
        var reasons = new List<string>();
        try
        {
            ArgumentNullException.ThrowIfNull(request);
            var record = request.Record;
            var content = (record.Content ?? "").Trim();

            if (content.Length == 0)
                return new MemoryWriteVerdict(MemoryWriteAction.Reject, record, new[] { "empty-content" });

            var signature = ContentSignature.Compute(content);
            var sourceTrust = request.SourceTrust;

            if (!MemoryWriterCoverage.Covered.TryGetValue(request.Writer, out var covered) || !covered)
            {
                if (sourceTrust < InformationTrust.UnverifiedExternal && !request.UserAuthored)
                {
                    sourceTrust = InformationTrust.UnverifiedExternal;
                    reasons.Add("uncovered-writer-low-trust");
                }
            }

            if (ContaminationHeuristics.LooksInjected(content) || ContaminationHeuristics.LooksTampering(content))
            {
                var reason = ContaminationHeuristics.LooksTampering(content)
                    ? QuarantineReason.InstructionTampering : QuarantineReason.PromptInjection;
                record.Visibility = MemoryVisibility.Internal;
                record.Trust = MemoryTrust.Untrusted;
                AddTag(record, "quarantined");
                reasons.Add("quarantined:" + reason.ToString().ToLowerInvariant());
                Publish(new ContaminationDetected("memory", reason.ToString()));
                var qid = _quarantine?.Quarantine(new QuarantineEntry
                {
                    Reason = reason,
                    SourceKind = "memory",
                    RefId = record.Id.ToString(),
                    RedactedSummary = "memory write quarantined: " + reason,
                    Signature = signature,
                    CorrelationId = request.CorrelationId,
                });
                return new MemoryWriteVerdict(MemoryWriteAction.Quarantine, record, reasons) { QuarantineId = qid };
            }

            if (_pii is not null)
            {
                var det = _pii.Detect(new PiiDetectionRequest(content) { Source = request.ContentSource, Surface = "memory" });
                switch (det.Action)
                {
                    case PiiScrubAction.RejectStorage:
                        reasons.Add("secret-rejected");
                        _quarantine?.Quarantine(new QuarantineEntry
                        {
                            Reason = QuarantineReason.SecretOrPii,
                            SourceKind = "memory",
                            RedactedSummary = "secret-grade content rejected from memory storage",
                            Signature = signature,
                            CorrelationId = request.CorrelationId,
                        });
                        return new MemoryWriteVerdict(MemoryWriteAction.Reject, record, reasons);
                    case PiiScrubAction.RequireUserReview:
                    case PiiScrubAction.MarkSensitive:
                        record.Visibility = MemoryVisibility.Internal;
                        AddTag(record, "sensitive");
                        reasons.Add("pii-review-gated");
                        break;
                    case PiiScrubAction.Redact:
                    case PiiScrubAction.StoreSummaryOnly:
                    case PiiScrubAction.Hash:
                        record.Content = det.RedactedText;
                        AddTag(record, "pii-redacted");
                        reasons.Add("pii-redacted");
                        break;
                }
            }

            if (record.Provenance is null)
            {
                if (sourceTrust < InformationTrust.UnverifiedExternal && !request.UserAuthored)
                    sourceTrust = InformationTrust.UnverifiedExternal;
                AddTag(record, "provenance-missing");
                reasons.Add("provenance-missing");
                Publish(new ProvenanceMissing(request.Writer.ToString(), "memory"));
            }

            var ceiling = InformationTrustPolicy.DeriveCeiling(new[] { sourceTrust });
            var effective = InformationTrustPolicy.Clamp(sourceTrust, ceiling);
            record.Trust = InformationTrustPolicy.ToMemoryTrust(effective);
            Publish(new InformationTrustClassified("memory", effective));

            var hidden = record.Visibility == MemoryVisibility.Internal;
            if (InformationTrustPolicy.IsUntrusted(effective))
            {
                record.Visibility = MemoryVisibility.Internal;
                AddTag(record, "needs-verification");
                reasons.Add("untrusted-hidden");
                hidden = true;
            }

            if (record.ExpiresUtc is { } exp && exp <= DateTime.UtcNow)
                return new MemoryWriteVerdict(MemoryWriteAction.Reject, record,
                    reasons.Concat(new[] { "expired-on-arrival" }).ToList());

            if (_quarantine?.IsSuppressed(signature, "memory") == true || _quarantine?.IsSuppressed(signature) == true)
                return new MemoryWriteVerdict(MemoryWriteAction.Reject, record,
                    reasons.Concat(new[] { "suppressed" }).ToList());

            if (_quarantine?.IsQuarantined(null, signature) == true)
                return new MemoryWriteVerdict(MemoryWriteAction.Reject, record,
                    reasons.Concat(new[] { "quarantine-pending" }).ToList());

            lock (_gate)
            {
                if (_recentSignatureSet.Contains(signature))
                    return new MemoryWriteVerdict(MemoryWriteAction.Reject, record,
                        reasons.Concat(new[] { "duplicate-recent" }).ToList());
                _recentSignatures.Enqueue(signature);
                _recentSignatureSet.Add(signature);
                while (_recentSignatures.Count > RecentSignatureWindow)
                    _recentSignatureSet.Remove(_recentSignatures.Dequeue());
            }

            if (_policy is not null)
            {
                try
                {
                    var d = _policy.Evaluate(new SecurityPolicyRequest(SecurityPolicyCategory.MemoryWrite,
                        "memory.gated_write") { SourceModule = "MemoryWriteGate", CorrelationId = request.CorrelationId });
                    if (d.Decision == SecurityPolicyDecisionKind.Deny)
                        return new MemoryWriteVerdict(MemoryWriteAction.Reject, record,
                            reasons.Concat(new[] { "policy-deny" }).ToList());
                }
                catch {                     }
            }

            if (reasons.Count == 0) reasons.Add("clean");
            return new MemoryWriteVerdict(hidden ? MemoryWriteAction.StoreHidden : MemoryWriteAction.Store, record, reasons);
        }
        catch (Exception ex)
        {
            reasons.Add("gate-failure:" + ex.GetType().Name);
            return new MemoryWriteVerdict(MemoryWriteAction.Reject, request?.Record ?? new SemanticMemoryRecord(), reasons);
        }
    }

    private static void AddTag(SemanticMemoryRecord record, string tag)
    {
        if (!record.Tags.Contains(tag)) record.Tags.Add(tag);
    }

    private void Publish(DomainEvent evt)
    {
        try { _bus?.Publish(evt with { Source = "Trust" }); } catch { }
    }
}
