
using System;
using System.Collections.Generic;

namespace LLATIA.Core.Automations;

public static class AutomationPresets
{
    public static AutomationDefinition DailyMemoryCuration() => new()
    {
        Id = AutomationId.New(),
        Name = "Daily memory curation",
        Description = "Each morning, ask the memory-curator subagent to review + propose consolidations (suggestion-only).",
        Status = AutomationStatus.Disabled,
        Schedule = new AutomationSchedule { Type = AutomationScheduleType.Daily, DailyHour = 9, DailyMinute = 0 },
        Action = new AutomationAction { Target = AutomationTarget.MemoryMaintenance, SubagentId = "memory-curator-agent", Prompt = "Review recent long-term memories and propose a keep/merge/update/drop plan." },
        ApprovalPolicy = AutomationApprovalPolicy.AllowSafeReadOnly,
    };

    public static AutomationDefinition HealthCheck(int intervalMinutes = 60) => new()
    {
        Id = AutomationId.New(),
        Name = "Periodic health check",
        Description = "Check model / local API / IPC / Unity status and record a snapshot.",
        Status = AutomationStatus.Disabled,
        Schedule = new AutomationSchedule { Type = AutomationScheduleType.Interval, IntervalMinutes = Math.Max(5, intervalMinutes) },
        Action = new AutomationAction { Target = AutomationTarget.HealthCheck },
        ApprovalPolicy = AutomationApprovalPolicy.AllowSafeReadOnly,
    };

    public static AutomationDefinition WeeklySummary() => new()
    {
        Id = AutomationId.New(),
        Name = "Weekly diagnostics summary",
        Description = "Each week, run the diagnostics subagent to summarize local state + suggestions.",
        Status = AutomationStatus.Disabled,
        Schedule = new AutomationSchedule { Type = AutomationScheduleType.Weekly, DailyHour = 9, DailyMinute = 0, DaysOfWeek = new[] { DayOfWeek.Monday } },
        Action = new AutomationAction { Target = AutomationTarget.Diagnostic, SubagentId = "diagnostics-agent", Prompt = "Summarize the local system state and flag anything worth attention." },
        ApprovalPolicy = AutomationApprovalPolicy.AllowSafeReadOnly,
    };

    public static AutomationDefinition WebMonitor(string query = "latest updates") => new()
    {
        Id = AutomationId.New(),
        Name = "Web monitor",
        Description = "Periodically research a query on the web (only runs if web access + permission allow it).",
        Status = AutomationStatus.Disabled,
        Schedule = new AutomationSchedule { Type = AutomationScheduleType.Interval, IntervalMinutes = 180 },
        Action = new AutomationAction { Target = AutomationTarget.WebResearch, SubagentId = "web-research-agent", Prompt = query },
        ApprovalPolicy = AutomationApprovalPolicy.UsePermissionProfile,
    };

    public static AutomationDefinition UrlChangeMonitor(string url = "https://example.com/") => new()
    {
        Id = AutomationId.New(),
        Name = "URL change monitor",
        Description = "Fetch a bounded URL resource and wake the research agent only when its exact response bytes change.",
        Status = AutomationStatus.Disabled,
        Schedule = new AutomationSchedule { Type = AutomationScheduleType.Interval, IntervalMinutes = 60 },
        Monitor = new AutomationMonitorDefinition
        {
            SourceKind = AutomationMonitorSourceKind.Url,
            Source = url.Trim(),
        },
        Action = new AutomationAction
        {
            Target = AutomationTarget.WebResearch,
            SubagentId = "web-research-agent",
            Prompt = "Analyze the observed resource change and report only information that is materially useful.",
        },
        ApprovalPolicy = AutomationApprovalPolicy.UsePermissionProfile,
    };

    public static AutomationDefinition ProactiveCompanion() => new()
    {
        Id = AutomationId.New(),
        Name = "Proactive companion",
        Description = "When a suitable quiet moment is detected, let the active persona decide whether a brief check-in would be welcome. Disabled until explicitly enabled.",
        Status = AutomationStatus.Disabled,
        Schedule = new AutomationSchedule
        {
            Type = AutomationScheduleType.Interval,
            IntervalMinutes = 1,
        },
        Action = new AutomationAction { Target = AutomationTarget.ProactiveCompanion },
        ApprovalPolicy = AutomationApprovalPolicy.AllowSafeReadOnly,
        AllowOverlap = false,
    };

    public static IReadOnlyList<(string Key, string Label, Func<AutomationDefinition> Factory)> Catalog { get; } = new (string, string, Func<AutomationDefinition>)[]
    {
        ("memory", "Daily memory curation", DailyMemoryCuration),
        ("health", "Periodic health check", () => HealthCheck()),
        ("weekly", "Weekly diagnostics summary", WeeklySummary),
        ("web", "Web monitor", () => WebMonitor()),
        ("url-monitor", "URL change monitor", () => UrlChangeMonitor()),
        ("proactive-companion", "Proactive companion", ProactiveCompanion),
    };
}
