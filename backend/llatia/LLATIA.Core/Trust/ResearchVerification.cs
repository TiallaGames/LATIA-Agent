
using System;
using System.Collections.Generic;
using System.Linq;
using LLATIA.Core.Research;

namespace LLATIA.Core.Trust;

public sealed record VerifiedClaim(
    string CitationId,
    string Title,
    int IndependentSupports,
    bool Conflicted,
    TrustVerificationStatus Status);

public sealed record ResearchVerificationReport(
    IReadOnlyList<VerifiedClaim> Claims,
    int EffectiveIndependentSources,
    bool HasConflicts,
    InformationTrust SummaryTrust)
{
    public bool Verified => SummaryTrust == InformationTrust.VerifiedResearch;
}

public static class ResearchVerification
{
    public static ResearchVerificationReport Assess(ResearchResult? result)
    {
        try
        {
            if (result is null || result.Sources.Count == 0)
                return new ResearchVerificationReport(Array.Empty<VerifiedClaim>(), 0, false, InformationTrust.UnverifiedExternal);

            var live = result.Sources.Where(s => !s.Discarded).ToList();
            var byHash = live
                .GroupBy(s => string.IsNullOrEmpty(s.ContentHash) ? "nohash:" + s.Id : s.ContentHash!)
                .Select(g => g.First())
                .ToList();
            var independentDomains = byHash
                .Select(s => DomainOf(s.Reference) ?? s.Kind.ToString() + ":" + s.Id)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count();

            var hasConflicts = result.Uncertainties.Count > 0;

            var evidenceCeiling = InformationTrustPolicy.DeriveCeiling(
                live.Select(s => MapResearchTrust(s.Trust)));

            var claims = (result.Synthesis?.Citations ?? Array.Empty<ResearchCitation>() as IReadOnlyList<ResearchCitation>)
                .Select(c => new VerifiedClaim(
                    c.Id,
                    c.Title,
                    IndependentSupports: independentDomains,
                    Conflicted: hasConflicts,
                    Status: hasConflicts ? TrustVerificationStatus.Conflicted
                        : independentDomains >= 2 ? TrustVerificationStatus.Verified
                        : independentDomains == 1 ? TrustVerificationStatus.Unverified
                        : TrustVerificationStatus.Unverified))
                .ToList();

            InformationTrust summaryTrust;
            if (InformationTrustPolicy.IsBlocked(evidenceCeiling))
                summaryTrust = InformationTrust.Quarantined;
            else if (hasConflicts)
                summaryTrust = InformationTrustPolicy.Clamp(InformationTrust.UnverifiedExternal, evidenceCeiling);
            else if (independentDomains >= 2)
                summaryTrust = InformationTrustPolicy.Escalate(evidenceCeiling, TrustEscalationSignal.VerifiedResearch, out _);
            else
                summaryTrust = InformationTrustPolicy.Clamp(InformationTrust.UnverifiedExternal, evidenceCeiling);

            return new ResearchVerificationReport(claims, independentDomains, hasConflicts, summaryTrust);
        }
        catch
        {
            return new ResearchVerificationReport(Array.Empty<VerifiedClaim>(), 0, true, InformationTrust.UnverifiedExternal);
        }
    }

    public static InformationTrust MapResearchTrust(ResearchTrust t) => t switch
    {
        ResearchTrust.Local => InformationTrust.ProjectLocal,
        ResearchTrust.Verified => InformationTrust.CorroboratedExternal,
        ResearchTrust.Web => InformationTrust.WebUntrusted,
        _ => InformationTrust.ToolUntrusted,
    };

    private static string? DomainOf(string? reference)
    {
        if (string.IsNullOrWhiteSpace(reference)) return null;
        return Uri.TryCreate(reference, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host)
            ? uri.Host.ToLowerInvariant()
            : null;
    }
}
