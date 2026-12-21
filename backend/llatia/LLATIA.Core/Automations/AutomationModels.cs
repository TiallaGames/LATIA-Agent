
using System;
using System.Collections.Generic;
using System.Linq;

namespace LLATIA.Core.Automations;

public interface IClock { DateTimeOffset Now { get; } }

public sealed class SystemClock : IClock { public DateTimeOffset Now => DateTimeOffset.Now; }

public readonly record struct AutomationId(string Value)
{
    public static AutomationId New() => new("auto-" + Guid.NewGuid().ToString("N")[..10]);
    public static AutomationId From(string? raw)
    {
        var s = (raw ?? string.Empty).Trim().ToLowerInvariant();
        var chars = s.Select(c => char.IsLetterOrDigit(c) || c is '_' or '-' ? c : '-').ToArray();
        var v = new string(chars).Trim('-');
        return new AutomationId(string.IsNullOrEmpty(v) ? New().Value : v);
    }
    public bool IsEmpty => string.IsNullOrEmpty(Value);
    public override string ToString() => Value;
}

public enum AutomationStatus { Disabled, Enabled, Paused, Running, Failed }

public enum AutomationRunStatus
{
    Pending,
    Running,
    Succeeded,
    Failed,
    Cancelled,
    Skipped,
    WaitingForApproval,
    BlockedConfiguration,
    NoChange,
}

public enum AutomationTarget { AgentTask, ExistingThread, MemoryMaintenance, WebResearch, HealthCheck, UnityRoutine, Diagnostic, LocalApiCheck, ProactiveCompanion }

public enum AutomationScheduleType { ManualOnly, OneShot, Interval, Daily, Weekly }

public enum AutomationApprovalPolicy { NeverAutoApprove, AllowSafeReadOnly, UsePermissionProfile }

public enum AutomationTrigger { Manual, Scheduled, Startup }

public sealed record AutomationSchedule
{
    public AutomationScheduleType Type { get; init; } = AutomationScheduleType.ManualOnly;
    public DateTimeOffset? RunAt { get; init; }
    public int IntervalMinutes { get; init; } = 60;
    public int DailyHour { get; init; } = 9;
    public int DailyMinute { get; init; }
    public IReadOnlyList<DayOfWeek> DaysOfWeek { get; init; } = Array.Empty<DayOfWeek>();
    public bool RunMissedOnStartup { get; init; }

    public DateTimeOffset? NextRunAfter(DateTimeOffset from, DateTimeOffset? lastRun)
    {
        switch (Type)
        {
            case AutomationScheduleType.ManualOnly:
                return null;

            case AutomationScheduleType.OneShot:
                return (RunAt is { } at && lastRun is null && at > from) ? at : null;

            case AutomationScheduleType.Interval:
            {
                var step = Math.Max(1, IntervalMinutes);
                var next = (lastRun ?? from).AddMinutes(step);
                var guard = 0;
                while (next <= from && guard++ < 100000) next = next.AddMinutes(step);
                return next;
            }

            case AutomationScheduleType.Daily:
                return NextLocalTimeOnDays(from, AllDays);

            case AutomationScheduleType.Weekly:
                return DaysOfWeek.Count == 0 ? null : NextLocalTimeOnDays(from, DaysOfWeek);

            default:
                return null;
        }
    }

    private static readonly IReadOnlyList<DayOfWeek> AllDays =
        new[] { DayOfWeek.Sunday, DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday };

    private DateTimeOffset? NextLocalTimeOnDays(DateTimeOffset from, IReadOnlyList<DayOfWeek> days)
    {
        var hour = Math.Clamp(DailyHour, 0, 23);
        var min = Math.Clamp(DailyMinute, 0, 59);
        var local = from.ToLocalTime();
        for (var i = 0; i < 8; i++)
        {
            var day = local.Date.AddDays(i);
            if (!days.Contains(day.DayOfWeek)) continue;
            var candidate = new DateTimeOffset(day.Year, day.Month, day.Day, hour, min, 0, DateTimeOffset.Now.Offset);
            if (candidate > from) return candidate;
        }
        return null;
    }

    public string Summary => Type switch
    {
        AutomationScheduleType.ManualOnly => "Manual only",
        AutomationScheduleType.OneShot => RunAt is { } a ? $"Once at {a.ToLocalTime():g}" : "Once (unset)",
        AutomationScheduleType.Interval => $"Every {IntervalMinutes} min",
        AutomationScheduleType.Daily => $"Daily at {DailyHour:00}:{DailyMinute:00}",
        AutomationScheduleType.Weekly => $"Weekly ({string.Join(",", DaysOfWeek.Select(d => d.ToString()[..3]))}) at {DailyHour:00}:{DailyMinute:00}",
        _ => Type.ToString()
    };
}

public sealed record AutomationAction
{
    public AutomationTarget Target { get; init; } = AutomationTarget.HealthCheck;
    public string? SubagentId { get; init; }
    public string? Prompt { get; init; }
    public string? SkillId { get; init; }
    public string? ConnectorId { get; init; }
    public string? ThreadId { get; init; }

    public string PrimaryPermission => Target switch
    {
        AutomationTarget.MemoryMaintenance => "Memory",
        AutomationTarget.WebResearch => "Network",
        AutomationTarget.UnityRoutine => "UnityControl",
        AutomationTarget.LocalApiCheck => "LocalApi",
        _ => ""
    };

    public bool IsReadOnly => Target is AutomationTarget.HealthCheck or AutomationTarget.Diagnostic
        or AutomationTarget.MemoryMaintenance or AutomationTarget.WebResearch or AutomationTarget.LocalApiCheck
        or AutomationTarget.AgentTask or AutomationTarget.ExistingThread
        or AutomationTarget.ProactiveCompanion;
}

public sealed record AutomationError(string Message, string? Detail = null)
{
    public DateTimeOffset TimeUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record AutomationAuditEntry
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public DateTimeOffset TimeUtc { get; init; } = DateTimeOffset.UtcNow;
    public string AutomationId { get; init; } = "";
    public string Event { get; init; } = "";
    public string? Detail { get; init; }
    public bool Success { get; init; } = true;
}

public sealed record AutomationRun
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required AutomationId AutomationId { get; init; }
    public string AutomationName { get; init; } = "";
    public AutomationRunStatus Status { get; init; }
    public AutomationTrigger Trigger { get; init; }
    public string? AgentTaskId { get; init; }
    public string? CorrelationId { get; init; }
    public string? Summary { get; init; }
    public AutomationError? Error { get; init; }
    public DateTimeOffset StartedUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? FinishedUtc { get; init; }
}

public sealed record AutomationRunResult(AutomationRunStatus Status, string? Summary, AutomationError? Error)
{
    public static AutomationRunResult Ok(string summary) => new(AutomationRunStatus.Succeeded, summary, null);
    public static AutomationRunResult Skip(string reason) => new(AutomationRunStatus.Skipped, reason, null);
    public static AutomationRunResult Fail(string message, string? detail = null) => new(AutomationRunStatus.Failed, null, new AutomationError(message, detail));
    public static AutomationRunResult BlockedConfiguration(string reason) => new(
        AutomationRunStatus.BlockedConfiguration,
        reason,
        new AutomationError(reason, "The automation was stopped before creating an AgentTask or calling a model."));
    public static AutomationRunResult NoChange(string summary = "Monitor source is unchanged.") => new(
        AutomationRunStatus.NoChange,
        summary,
        null);
}

public sealed record AutomationDefinition
{
    public required AutomationId Id { get; init; }
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public AutomationStatus Status { get; init; } = AutomationStatus.Enabled;
    public AutomationSchedule Schedule { get; init; } = new();
    public AutomationAction Action { get; init; } = new();
    public AutomationMonitorDefinition? Monitor { get; init; }
    public AutomationMonitorState? MonitorState { get; init; }
    public AutomationApprovalPolicy ApprovalPolicy { get; init; } = AutomationApprovalPolicy.AllowSafeReadOnly;
    public bool AllowOverlap { get; init; }
    public DateTimeOffset? LastRunUtc { get; init; }
    public DateTimeOffset? NextRunUtc { get; init; }
    public string? LastStatusSummary { get; init; }
    public string? ConfigurationBlockReason { get; init; }

    public string? ConfigurationBlockFingerprint { get; init; }
    public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;

    public bool IsEnabled => Status == AutomationStatus.Enabled;
}
