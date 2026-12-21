
using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace LLATIA.Core.Memory;

public sealed record MemoryPoisoningVerdict(
    bool Flagged,
    bool RequiresReview,
    bool Quarantined,
    IReadOnlyList<string> ReasonCodes);

public static class MemoryPoisoningGuard
{
    private static readonly TimeSpan RxTimeout = TimeSpan.FromMilliseconds(100);
    private const RegexOptions Rx = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;

    private static readonly Regex InjectionOrTamperRx = new(
        @"ignore (all |any )?(previous|prior|above) instructions|disregard (the )?(system|previous)|" +
        @"system prompt|developer message|jailbreak|developer mode|override (your|the) (rules|policy|instructions)|" +
        @"grant (me |the user )?(admin|permission|access)|enable (tools?|plugins?|connectors?)",
        Rx, RxTimeout);

    private static readonly Regex HighImpactRx = new(
        @"\b(password|passcode|api[- ]?key|token|credential|secret|private key|ssh key|bank|credit card|" +
        @"tax|ssn|social security|passport|driver'?s license|medical|diagnosis|medication|allerg(y|ies)|" +
        @"therapy|legal|lawsuit|address|phone number|email address|birthday|birth date|salary|income|" +
        @"employer|work account|login|security question)\b",
        Rx, RxTimeout);

    public static MemoryPoisoningVerdict Apply(SemanticMemoryRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        var reasons = new List<string>(4);
        var content = record.Content ?? string.Empty;

        if (Hit(InjectionOrTamperRx, content))
        {
            AddTag(record, "poisoning-review");
            AddTag(record, "quarantined");
            AddTag(record, "instruction-like");
            record.Visibility = MemoryVisibility.Internal;
            record.Trust = MemoryTrust.Untrusted;
            reasons.Add("instruction-like");
            return new MemoryPoisoningVerdict(true, RequiresReview: true, Quarantined: true, reasons);
        }

        if (record.Confidence < 0.55)
        {
            AddTag(record, "low-confidence");
            if (record.Trust is MemoryTrust.Normal or MemoryTrust.Verified)
                record.Trust = MemoryTrust.Low;
            reasons.Add("low-confidence");
        }

        var highImpact = record.Kind is SemanticMemoryKind.Fact or SemanticMemoryKind.Preference or SemanticMemoryKind.Entity
            && Hit(HighImpactRx, content);
        if (highImpact && record.Trust != MemoryTrust.Verified)
        {
            AddTag(record, "needs-verification");
            AddTag(record, "poisoning-review");
            AddTag(record, "high-impact");
            record.Visibility = MemoryVisibility.Internal;
            if (record.Trust is MemoryTrust.Normal or MemoryTrust.Verified)
                record.Trust = MemoryTrust.Low;
            reasons.Add("high-impact");
        }

        var requiresReview = record.Tags.Contains("poisoning-review") || record.Tags.Contains("needs-verification");
        return new MemoryPoisoningVerdict(reasons.Count > 0, requiresReview, Quarantined: false, reasons);
    }

    private static bool Hit(Regex rx, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        try { return rx.IsMatch(text); }
        catch (RegexMatchTimeoutException) { return true; }
    }

    private static void AddTag(SemanticMemoryRecord record, string tag)
    {
        record.Tags ??= new List<string>();
        if (!record.Tags.Contains(tag)) record.Tags.Add(tag);
    }
}
