
using SharedTrust = LLATIA.Trust;

namespace LLATIA.Agent.Memory;

public enum AgentMemoryWriteAction
{
    Store = 0,
    Quarantine = 1,
    Reject = 2,
}

public sealed record AgentMemoryWriteRequest
{
    public required string Content { get; init; }
    public string Target { get; init; } = "memory";
    public string SourceKind { get; init; } = "agent-memory";
    public string? SourceId { get; init; }
    public string? CorrelationId { get; init; }
    public bool UserAuthored { get; init; }
    public SharedTrust.TrustLevel SourceTrust { get; init; } = SharedTrust.TrustLevel.ModelInferred;
    public IReadOnlyList<string> ParentRefs { get; init; } = [];
    public IReadOnlyList<SharedTrust.TrustLevel> ParentTrust { get; init; } = [];
    public IReadOnlyList<string> ThreatCodes { get; init; } = [];
    public DateTimeOffset? ExpiresUtc { get; init; }
}

public sealed record AgentMemoryWriteVerdict(
    AgentMemoryWriteAction Action,
    SharedTrust.TrustLevel EffectiveTrust,
    IReadOnlyList<string> Reasons,
    string? QuarantineId = null)
{
    public bool Allowed => Action == AgentMemoryWriteAction.Store;
}

public interface IAgentMemoryWriteGate
{
    AgentMemoryWriteVerdict Evaluate(AgentMemoryWriteRequest request);
    bool IsExcludedFromActiveMemory(string content, out string reasonCode);
}

public sealed class AgentMemoryWriteGate : IAgentMemoryWriteGate
{
    private readonly SharedTrust.IQuarantineStore _quarantine;
    private readonly TimeProvider _timeProvider;

    public AgentMemoryWriteGate(
        SharedTrust.IQuarantineStore quarantine,
        TimeProvider? timeProvider = null)
    {
        _quarantine = quarantine ?? throw new ArgumentNullException(nameof(quarantine));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public AgentMemoryWriteVerdict Evaluate(AgentMemoryWriteRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var content = request.Content?.Trim() ?? string.Empty;
        if (content.Length == 0)
        {
            return Reject(SharedTrust.TrustLevel.Rejected, "empty-content");
        }

        var signature = SharedTrust.ContentSignature.Compute(content);
        try
        {
            if (_quarantine.IsSuppressed(signature, "memory")
                || _quarantine.IsSuppressed(signature))
            {
                return Reject(SharedTrust.TrustLevel.Rejected, "suppressed");
            }

            if (_quarantine.IsQuarantined(null, signature))
            {
                return Reject(SharedTrust.TrustLevel.Quarantined, "quarantine-pending");
            }

            var linkedToQuarantine = (!string.IsNullOrWhiteSpace(request.SourceId)
                    && _quarantine.IsQuarantined(request.SourceId))
                || request.ParentRefs.Any(reference =>
                    !string.IsNullOrWhiteSpace(reference)
                    && _quarantine.IsQuarantined(reference));
            if (linkedToQuarantine)
            {
                return Quarantine(
                    request,
                    signature,
                    SharedTrust.QuarantineReason.PostStorageContamination,
                    SharedTrust.TrustLevel.Quarantined,
                    "linked-to-quarantined");
            }

            var signals = SharedTrust.ContaminationHeuristics.Scan(content);
            if (request.ThreatCodes.Count > 0
                || signals != SharedTrust.ContaminationSignal.None)
            {
                var tampering = signals.HasFlag(SharedTrust.ContaminationSignal.InstructionTampering)
                    || request.ThreatCodes.Any(code =>
                        code.Contains("system", StringComparison.OrdinalIgnoreCase)
                        || code.Contains("config", StringComparison.OrdinalIgnoreCase)
                        || code.Contains("role", StringComparison.OrdinalIgnoreCase));
                return Quarantine(
                    request,
                    signature,
                    tampering
                        ? SharedTrust.QuarantineReason.InstructionTampering
                        : SharedTrust.QuarantineReason.PromptInjection,
                    SharedTrust.TrustLevel.Quarantined,
                    tampering ? "instruction-tampering" : "prompt-injection");
            }

            var sensitive = SharedTrust.SensitiveDataHeuristics.Scan(content);
            if (sensitive != SharedTrust.SensitiveDataSignal.None)
            {
                return Quarantine(
                    request,
                    signature,
                    SharedTrust.QuarantineReason.SecretOrPii,
                    SharedTrust.TrustLevel.Rejected,
                    "secret-or-pii",
                    AgentMemoryWriteAction.Reject);
            }

            var trustInputs = new List<SharedTrust.TrustLevel>(request.ParentTrust.Count + 1)
            {
                request.SourceTrust,
            };
            trustInputs.AddRange(request.ParentTrust);
            var effective = SharedTrust.TrustPolicy.DeriveCeiling(trustInputs);
            if (SharedTrust.TrustPolicy.IsBlocked(effective))
            {
                return Quarantine(
                    request,
                    signature,
                    SharedTrust.QuarantineReason.PostStorageContamination,
                    SharedTrust.TrustLevel.Quarantined,
                    "blocked-lineage");
            }

            var missingProvenance = string.IsNullOrWhiteSpace(request.SourceKind)
                || string.IsNullOrWhiteSpace(request.SourceId);
            if (missingProvenance && !request.UserAuthored)
            {
                effective = SharedTrust.TrustPolicy.Clamp(
                    effective,
                    SharedTrust.TrustLevel.UnverifiedExternal);
            }

            if (request.ExpiresUtc is { } expiresUtc
                && expiresUtc <= _timeProvider.GetUtcNow())
            {
                return Reject(SharedTrust.TrustLevel.Rejected, "expired-on-arrival");
            }

            if (SharedTrust.TrustPolicy.IsUntrusted(effective))
            {
                return Quarantine(
                    request,
                    signature,
                    missingProvenance
                        ? SharedTrust.QuarantineReason.MissingProvenance
                        : SharedTrust.QuarantineReason.UntrustedToolRequest,
                    SharedTrust.TrustLevel.Quarantined,
                    missingProvenance ? "provenance-missing" : "untrusted-source");
            }

            return new AgentMemoryWriteVerdict(
                AgentMemoryWriteAction.Store,
                effective,
                ["clean"]);
        }
        catch
        {
            return Reject(SharedTrust.TrustLevel.Rejected, "trust-gate-failure");
        }
    }

    public bool IsExcludedFromActiveMemory(string content, out string reasonCode)
    {
        reasonCode = string.Empty;
        if (string.IsNullOrWhiteSpace(content))
        {
            return false;
        }

        try
        {
            if (SharedTrust.SensitiveDataHeuristics.ContainsSensitiveData(content))
            {
                reasonCode = "secret-or-pii";
                return true;
            }

            var signature = SharedTrust.ContentSignature.Compute(content);
            if (_quarantine.IsQuarantined(null, signature))
            {
                reasonCode = "quarantine-pending";
                return true;
            }

            if (_quarantine.IsSuppressed(signature, "memory")
                || _quarantine.IsSuppressed(signature))
            {
                reasonCode = "suppressed";
                return true;
            }
        }
        catch
        {
            reasonCode = "trust-store-unavailable";
            return true;
        }

        return false;
    }

    private AgentMemoryWriteVerdict Quarantine(
        AgentMemoryWriteRequest request,
        string signature,
        SharedTrust.QuarantineReason reason,
        SharedTrust.TrustLevel effectiveTrust,
        string reasonCode,
        AgentMemoryWriteAction action = AgentMemoryWriteAction.Quarantine)
    {
        var id = _quarantine.Quarantine(new SharedTrust.QuarantineEntry
        {
            Reason = reason,
            SourceKind = NormalizeSourceKind(request.SourceKind),
            RefId = NormalizeOptional(request.SourceId),
            RedactedSummary = $"{NormalizeTarget(request.Target)} write blocked ({reasonCode}); signature {signature[..8]}",
            Trust = SharedTrust.TrustLevel.Quarantined,
            CorrelationId = NormalizeOptional(request.CorrelationId),
            Signature = signature,
        });
        return new AgentMemoryWriteVerdict(
            action,
            effectiveTrust,
            [reasonCode],
            id);
    }

    private static AgentMemoryWriteVerdict Reject(
        SharedTrust.TrustLevel effectiveTrust,
        string reason)
        => new(AgentMemoryWriteAction.Reject, effectiveTrust, [reason]);

    private static string NormalizeSourceKind(string? sourceKind)
    {
        var value = string.IsNullOrWhiteSpace(sourceKind) ? "unknown" : sourceKind.Trim();
        return value.Length <= 48 ? value : value[..48];
    }

    private static string NormalizeTarget(string? target)
        => target?.Trim().Equals("user", StringComparison.OrdinalIgnoreCase) == true
            ? "user"
            : "memory";

    private static string? NormalizeOptional(string? value)
    {
        var normalized = value?.Trim();
        if (string.IsNullOrEmpty(normalized))
        {
            return null;
        }

        return normalized.Length <= 128 ? normalized : normalized[..128];
    }
}
