using SharedTrust = LLATIA.Trust;

namespace LLATIA.Agent.Memory;

public enum AgentQuarantineReviewDecision
{
    Release = 0,
    Reject = 1,
}

public sealed record AgentQuarantineItem(
    string Id,
    string SourceKind,
    string Reason,
    string RedactedSummary,
    DateTime CreatedUtc);

public sealed class AgentQuarantineService
{
    private readonly SharedTrust.IQuarantineStore _store;

    public AgentQuarantineService(SharedTrust.IQuarantineStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public IReadOnlyList<AgentQuarantineItem> Pending(int max = 50)
        => _store.Pending(max)
            .Select(entry => new AgentQuarantineItem(
                entry.Id,
                entry.SourceKind,
                entry.Reason.ToString(),
                entry.RedactedSummary,
                entry.CreatedUtc))
            .ToArray();

    public bool Review(string entryId, AgentQuarantineReviewDecision decision)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entryId);
        var entry = _store.Pending(200)
            .FirstOrDefault(candidate => string.Equals(candidate.Id, entryId, StringComparison.Ordinal));
        if (entry is null)
        {
            return false;
        }

        var reviewed = _store.Review(
            entryId,
            release: decision == AgentQuarantineReviewDecision.Release,
            note: "user-host review");
        if (reviewed
            && decision == AgentQuarantineReviewDecision.Reject
            && !string.IsNullOrWhiteSpace(entry.Signature))
        {
            _store.Suppress(entry.Signature, "memory", "rejected by user-host review");
        }

        return reviewed;
    }
}
