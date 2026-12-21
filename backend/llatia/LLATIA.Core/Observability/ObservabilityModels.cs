
using System;
using System.Collections.Generic;

namespace LLATIA.Core.Observability;

public enum ObservabilitySeverity { Info, Warning, Error, Critical }

public enum ObservabilitySource { Host, Ai, Memory, Agents, Permissions, Browser, Automations, Unity, Ipc, Artifacts, Checkpoints, Other }

public sealed record ObservabilityHealthItem(string Label, string Value, ObservabilitySeverity Severity);

public sealed record ObservabilityMetric(string Label, double Value, string? Unit = null);

public sealed record ObservabilityTimelineItem(
    DateTimeOffset TimestampUtc,
    string Source,
    string EventType,
    ObservabilitySeverity Severity,
    string? CorrelationId,
    string? TaskId,
    string Summary);

public sealed record ObservabilityFilter
{
    public string? Source { get; init; }
    public ObservabilitySeverity MinSeverity { get; init; } = ObservabilitySeverity.Info;
    public string? TaskId { get; init; }
    public string? CorrelationId { get; init; }

    public bool Matches(ObservabilityTimelineItem item)
    {
        if (item is null) return false;
        if (item.Severity < MinSeverity) return false;
        if (!IsAny(Source) && !string.Equals(item.Source, Source, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.IsNullOrEmpty(TaskId) && !ContainsCI(item.TaskId, TaskId)) return false;
        if (!string.IsNullOrEmpty(CorrelationId) && !ContainsCI(item.CorrelationId, CorrelationId)) return false;
        return true;
    }

    private static bool IsAny(string? s) => string.IsNullOrEmpty(s) || string.Equals(s, "All", StringComparison.OrdinalIgnoreCase);
    private static bool ContainsCI(string? haystack, string needle) =>
        haystack is not null && haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);
}

public sealed record ObservabilitySnapshot(
    DateTimeOffset CapturedUtc,
    IReadOnlyList<ObservabilityHealthItem> Health,
    IReadOnlyList<ObservabilityMetric> Metrics,
    IReadOnlyList<ObservabilityTimelineItem> Timeline);
