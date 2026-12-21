
using System.Security.Cryptography;
using System.Text;

namespace LLATIA.Trust;

public enum TrustLevel
{
    TrustedSystem = 0,
    ExplicitUserStatement = 1,
    UserApproved = 2,
    UserCorrected = 3,
    VerifiedResearch = 4,
    CorroboratedExternal = 5,
    ProjectLocal = 6,
    ModelInferred = 7,
    UnverifiedExternal = 8,
    WebUntrusted = 9,
    ToolUntrusted = 10,
    ConnectorUntrusted = 11,
    ImportedUntrusted = 12,
    Rejected = 13,
    Quarantined = 14,
}

public enum TrustEscalationSignal
{
    None = 0,
    ExplicitUserApproval = 1,
    UserCorrection = 2,
    IndependentCorroboration = 3,
    VerifiedResearch = 4,
}

public enum TrustVerificationStatus
{
    Unverified = 0,
    UserApproved = 1,
    Corroborated = 2,
    Verified = 3,
    Conflicted = 4,
}

public static class TrustPolicy
{
    public static bool IsBlocked(TrustLevel trust)
        => trust is TrustLevel.Rejected or TrustLevel.Quarantined;

    public static bool IsUntrusted(TrustLevel trust)
        => trust >= TrustLevel.UnverifiedExternal;

    public static bool EligibleForRetrieval(TrustLevel trust) => !IsBlocked(trust);

    public static bool Authoritative(TrustLevel trust) => trust <= TrustLevel.ProjectLocal;

    public static TrustLevel DeriveCeiling(IEnumerable<TrustLevel> inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        var any = false;
        var worst = TrustLevel.TrustedSystem;
        foreach (var trust in inputs)
        {
            any = true;
            if (IsBlocked(trust))
            {
                return TrustLevel.Quarantined;
            }

            if (trust > worst)
            {
                worst = trust;
            }
        }

        return any ? worst : TrustLevel.UnverifiedExternal;
    }

    public static TrustLevel Clamp(TrustLevel requested, TrustLevel ceiling)
        => requested < ceiling ? ceiling : requested;

    public static TrustLevel Escalate(
        TrustLevel current,
        TrustEscalationSignal signal,
        out bool accepted)
    {
        accepted = false;
        if (IsBlocked(current) || signal == TrustEscalationSignal.None)
        {
            return current;
        }

        var target = signal switch
        {
            TrustEscalationSignal.ExplicitUserApproval => TrustLevel.UserApproved,
            TrustEscalationSignal.UserCorrection => TrustLevel.UserCorrected,
            TrustEscalationSignal.IndependentCorroboration => TrustLevel.CorroboratedExternal,
            TrustEscalationSignal.VerifiedResearch => TrustLevel.VerifiedResearch,
            _ => current,
        };
        if (target >= current)
        {
            return current;
        }

        accepted = true;
        return target;
    }
}

public sealed record TrustLineageRef(string Kind, string Id);

public sealed record TrustLineage
{
    public const int MaxRefs = 12;
    public const int MaxStages = 10;

    public string SourceKind { get; init; } = "unknown";
    public string? SourceId { get; init; }
    public string? ParentArtifactId { get; init; }
    public string? ParentTaskId { get; init; }
    public string? ParentTraceId { get; init; }
    public string? CorrelationId { get; init; }
    public DateTimeOffset CapturedUtc { get; init; } = DateTimeOffset.UtcNow;
    public string? ContentHash { get; init; }
    public TrustLevel Trust { get; init; } = TrustLevel.UnverifiedExternal;
    public TrustVerificationStatus Verification { get; init; } = TrustVerificationStatus.Unverified;
    public IReadOnlyList<TrustLineageRef> SupportingRefs { get; init; } = [];
    public IReadOnlyList<TrustLineageRef> ConflictingRefs { get; init; } = [];
    public IReadOnlyList<string> Stages { get; init; } = [];
    public IReadOnlyList<string> ReviewDecisions { get; init; } = [];

    public TrustLineage Derive(string stage, TrustLevel requested)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stage);
        var ceiling = TrustPolicy.DeriveCeiling([Trust]);
        return this with
        {
            Trust = TrustPolicy.Clamp(requested, ceiling),
            Stages = Stages.Append(stage).TakeLast(MaxStages).ToArray(),
            CapturedUtc = DateTimeOffset.UtcNow,
        };
    }
}

public static class ContentSignature
{
    public static string Compute(string? content)
    {
        var normalized = (content ?? string.Empty).Trim().ToLowerInvariant();
        normalized = string.Join(
            ' ',
            normalized.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(bytes.AsSpan(0, 12)).ToLowerInvariant();
    }
}
