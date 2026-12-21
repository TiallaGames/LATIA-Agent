
using System;
using System.Collections.Generic;
using System.Linq;
using LLATIA.Core.Events;

namespace LLATIA.Core.Correlation;

public enum CorrelationTerminalStatus { Active = 0, Completed = 1, Failed = 2, Cancelled = 3 }

public sealed record CorrelationGroup(
    string CorrelationId,
    string SourceChannel,
    DateTimeOffset FirstUtc,
    DateTimeOffset LastUtc,
    double DurationMs,
    int EventCount,
    int WarningCount,
    int ErrorCount,
    CorrelationTerminalStatus TerminalStatus,
    IReadOnlyList<string> TaskIds,
    IReadOnlyList<string> EventNames,
    string? RedactedErrorSummary);

public static class CorrelationGrouping
{
    private const int MaxTaskIds = 8;
    private const int MaxEventNames = 16;

    public static IReadOnlyList<CorrelationGroup> Build(IEnumerable<DomainEventEnvelope> recent, int maxGroups = 50)
    {
        if (recent is null) return Array.Empty<CorrelationGroup>();

        var buckets = new Dictionary<string, List<DomainEventEnvelope>>(StringComparer.Ordinal);
        foreach (var env in recent)
        {
            if (env is null || string.IsNullOrEmpty(env.CorrelationId)) continue;
            if (!buckets.TryGetValue(env.CorrelationId!, out var list))
                buckets[env.CorrelationId!] = list = new List<DomainEventEnvelope>();
            list.Add(env);
        }

        var groups = new List<CorrelationGroup>(buckets.Count);
        foreach (var (id, events) in buckets)
            groups.Add(BuildOne(id, events));

        return groups
            .OrderByDescending(g => g.LastUtc)
            .Take(Math.Max(1, maxGroups))
            .ToList();
    }

    private static CorrelationGroup BuildOne(string correlationId, List<DomainEventEnvelope> events)
    {
        var first = events.Min(e => e.TimestampUtc);
        var last = events.Max(e => e.TimestampUtc);

        var sourceChannel =
            events.Select(e => e.Event).OfType<CorrelationRootCreated>().FirstOrDefault()?.SourceKind.ToString()
            ?? events.Where(e => !string.IsNullOrEmpty(e.Source))
                     .GroupBy(e => e.Source).OrderByDescending(g => g.Count()).FirstOrDefault()?.Key
            ?? "Unknown";

        var names = events.Select(e => e.EventName).Where(n => !string.IsNullOrEmpty(n))
            .Distinct(StringComparer.Ordinal).ToList();

        var taskIds = events.Select(e => e.TaskId).Where(t => !string.IsNullOrEmpty(t))
            .Distinct(StringComparer.Ordinal).Take(MaxTaskIds).ToList()!;

        var warnings = events.Count(e => e.Severity == DomainEventSeverity.Warning);
        var errors = events.Count(e => e.Severity is DomainEventSeverity.Error or DomainEventSeverity.Critical);

        var terminal =
            names.Any(EndsWithFailed) ? CorrelationTerminalStatus.Failed
            : names.Any(n => n.EndsWith(".cancelled", StringComparison.OrdinalIgnoreCase)) ? CorrelationTerminalStatus.Cancelled
            : names.Any(n => n.EndsWith(".completed", StringComparison.OrdinalIgnoreCase)) ? CorrelationTerminalStatus.Completed
            : CorrelationTerminalStatus.Active;

        var worst = events
            .Where(e => e.Severity is DomainEventSeverity.Error or DomainEventSeverity.Critical or DomainEventSeverity.Warning)
            .OrderByDescending(e => e.Severity).ThenByDescending(e => e.TimestampUtc)
            .FirstOrDefault();
        var error = worst is null ? null : Clip(worst.Summary, 160);

        return new CorrelationGroup(
            correlationId, sourceChannel, first, last, (last - first).TotalMilliseconds,
            events.Count, warnings, errors, terminal,
            taskIds, names.Take(MaxEventNames).ToList(), error);
    }

    private static bool EndsWithFailed(string n) =>
        n.EndsWith(".failed", StringComparison.OrdinalIgnoreCase) ||
        n.EndsWith(".error", StringComparison.OrdinalIgnoreCase);

    private static string Clip(string? s, int max) =>
        string.IsNullOrEmpty(s) ? "" : (s!.Length <= max ? s : s[..max] + "…");
}

public interface ICorrelationGroupProvider
{
    IReadOnlyList<CorrelationGroup> RecentGroups(int maxGroups = 50, int scanEvents = 500);
    CorrelationGroup? Get(string correlationId, int scanEvents = 500);
}

public sealed class CorrelationGroupProvider : ICorrelationGroupProvider
{
    private readonly IDomainEventBus _bus;
    public CorrelationGroupProvider(IDomainEventBus bus) => _bus = bus ?? throw new ArgumentNullException(nameof(bus));

    public IReadOnlyList<CorrelationGroup> RecentGroups(int maxGroups = 50, int scanEvents = 500)
    {
        try { return CorrelationGrouping.Build(_bus.RecentEvents(Math.Max(16, scanEvents)), maxGroups); }
        catch { return Array.Empty<CorrelationGroup>(); }
    }

    public CorrelationGroup? Get(string correlationId, int scanEvents = 500)
    {
        if (string.IsNullOrEmpty(correlationId)) return null;
        try
        {
            var matching = _bus.RecentEvents(Math.Max(16, scanEvents))
                .Where(e => string.Equals(e.CorrelationId, correlationId, StringComparison.Ordinal));
            return CorrelationGrouping.Build(matching, 1).FirstOrDefault();
        }
        catch { return null; }
    }
}
