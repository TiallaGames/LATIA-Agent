
using System;
using System.Collections.Generic;
using System.Linq;
using LLATIA.Core.Events;
using LLATIA.Core.Security;

namespace LLATIA.Core.Permissions;

public enum EnforcementStatus
{
    EnforcedAtBoundary = 0,
    EnforcedByOwner = 1,
    PreviewOnly = 2,
    Missing = 3,
}

public enum NonInteractiveBehavior
{
    FailClosed = 0,
    AllowReadOnly = 1,
    InteractiveOnly = 2,
}

public sealed record EnforcedActionDescriptor
{
    public required string ActionId { get; init; }

    public required string Module { get; init; }

    public required ToolPermissionCategory Category { get; init; }

    public required SecurityPolicyCategory PolicyCategory { get; init; }

    public ToolRiskLevel Risk { get; init; } = ToolRiskLevel.Medium;

    public NonInteractiveBehavior NonInteractive { get; init; } = NonInteractiveBehavior.FailClosed;

    public string EnforcementLocation { get; init; } = "";

    public bool ApprovalSupported { get; init; } = true;

    public bool CheckpointRequired { get; init; }

    public EnforcementStatus Status { get; init; } = EnforcementStatus.Missing;

    public string Notes { get; init; } = "";

    public bool IsGap => Status is EnforcementStatus.PreviewOnly or EnforcementStatus.Missing;
}

public sealed record EnforcementCoverageReport(
    IReadOnlyList<EnforcedActionDescriptor> Entries,
    IReadOnlyList<string> DuplicateActionIds)
{
    public int Total => Entries.Count;
    public int EnforcedAtBoundary => Entries.Count(e => e.Status == EnforcementStatus.EnforcedAtBoundary);
    public int EnforcedByOwner => Entries.Count(e => e.Status == EnforcementStatus.EnforcedByOwner);
    public int PreviewOnly => Entries.Count(e => e.Status == EnforcementStatus.PreviewOnly);
    public int Missing => Entries.Count(e => e.Status == EnforcementStatus.Missing);
    public int Gaps => PreviewOnly + Missing;
    public IReadOnlyList<string> Modules => Entries.Select(e => e.Module).Distinct().OrderBy(m => m, StringComparer.Ordinal).ToList();

    public string PlainSummary() => Gaps == 0
        ? $"All {Total} protected action surfaces are enforced."
        : $"{Total - Gaps} of {Total} protected action surfaces enforced — {Missing} missing, {PreviewOnly} preview-only.";
}

public interface IEnforcementCoverageRegistry
{
    void Register(EnforcedActionDescriptor descriptor);

    void RegisterRange(IEnumerable<EnforcedActionDescriptor> descriptors);

    EnforcedActionDescriptor? Find(string actionId);

    IReadOnlyList<EnforcedActionDescriptor> All();

    EnforcementCoverageReport Report();

    event Action? Changed;
}

public sealed class EnforcementCoverageRegistry : IEnforcementCoverageRegistry
{
    private const int MaxEntries = 500;
    private readonly object _gate = new();
    private readonly Dictionary<string, EnforcedActionDescriptor> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _duplicates = new();

    public event Action? Changed;

    public void Register(EnforcedActionDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (string.IsNullOrWhiteSpace(descriptor.ActionId)) return;
        lock (_gate)
        {
            if (_entries.Count >= MaxEntries && !_entries.ContainsKey(descriptor.ActionId)) return;
            if (!_entries.TryAdd(descriptor.ActionId, descriptor))
            {
                if (!_duplicates.Contains(descriptor.ActionId)) _duplicates.Add(descriptor.ActionId);
                return;
            }
        }
        try { Changed?.Invoke(); } catch { }
    }

    public void RegisterRange(IEnumerable<EnforcedActionDescriptor> descriptors)
    {
        ArgumentNullException.ThrowIfNull(descriptors);
        foreach (var d in descriptors) Register(d);
    }

    public EnforcedActionDescriptor? Find(string actionId)
    {
        if (string.IsNullOrWhiteSpace(actionId)) return null;
        lock (_gate) return _entries.TryGetValue(actionId, out var d) ? d : null;
    }

    public IReadOnlyList<EnforcedActionDescriptor> All()
    {
        lock (_gate)
            return _entries.Values
                .OrderBy(e => e.Module, StringComparer.Ordinal)
                .ThenBy(e => e.ActionId, StringComparer.Ordinal).ToList();
    }

    public EnforcementCoverageReport Report()
    {
        lock (_gate)
            return new EnforcementCoverageReport(
                _entries.Values.OrderBy(e => e.Module, StringComparer.Ordinal)
                    .ThenBy(e => e.ActionId, StringComparer.Ordinal).ToList(),
                _duplicates.ToList());
    }
}


public enum EnforcementOutcome
{
    Requested = 0,
    Allowed = 1,
    Denied = 2,
    ApprovalRequired = 3,
    Approved = 4,
    Rejected = 5,
    Executed = 6,
    ExecutionFailed = 7,
    Cancelled = 8,
    PolicyChangedBetween = 9,
    RevalidationFailed = 10,
    CheckpointMissing = 11,
    CoverageMissing = 12,
}

public sealed record EnforcementAuditEntry
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid RunId { get; init; }
    public DateTimeOffset TimeUtc { get; init; } = DateTimeOffset.UtcNow;
    public string ActionId { get; init; } = "";
    public string Module { get; init; } = "";
    public EnforcementOutcome Outcome { get; init; }
    public ToolRiskLevel Risk { get; init; }
    public string ResourceSummary { get; init; } = "";
    public string? TaskId { get; init; }
    public string? CorrelationId { get; init; }
    public bool NonInteractive { get; init; }
    public bool Executed { get; init; }
    public string Note { get; init; } = "";
}

public sealed record EnforcementStats(
    long Runs, long AllowedCount, long DeniedCount, long ApprovalsRequired, long ExecutedCount,
    long ExecutionFailures, long CancelledCount, long RevalidationFailures, long CheckpointMisses,
    long PolicyChangedBetween, long CoverageMisses);


public sealed record EnforcementCoverageGapDetected(string ActionId) : DomainEvent
{
    public override string EventName => "enforcement.coverage.gap";
    public override string Summary => $"Unregistered executable action '{ActionId}' was denied (coverage missing)";
}

public sealed record ActionEnforcementRecorded(string ActionId, EnforcementOutcome Outcome, ToolRiskLevel Risk) : DomainEvent
{
    public override string EventName => "enforcement.action.recorded";
    public override string Summary => $"Enforcement: {ActionId} → {Outcome} (risk {Risk})";
}
