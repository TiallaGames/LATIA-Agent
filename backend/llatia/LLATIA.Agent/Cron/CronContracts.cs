
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Cronos;

namespace LLATIA.Agent.Cron;

public interface ICronClock
{
    DateTimeOffset UtcNow { get; }

    TimeZoneInfo TimeZone { get; }

    ValueTask DelayAsync(TimeSpan delay, CancellationToken cancellationToken = default);
}

public sealed class SystemCronClock : ICronClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;

    public TimeZoneInfo TimeZone => TimeZoneInfo.Local;

    public ValueTask DelayAsync(TimeSpan delay, CancellationToken cancellationToken = default)
        => new(Task.Delay(delay, cancellationToken));
}

public sealed record CronSchedule
{
    public required string Kind { get; init; }

    public double? Minutes { get; init; }

    public string? Expr { get; init; }

    public DateTimeOffset? RunAt { get; init; }

    public required string Display { get; init; }
}

public static partial class CronScheduleParser
{
    public static readonly TimeSpan OneShotGrace = TimeSpan.FromSeconds(120);

    public static CronSchedule Parse(string input, ICronClock clock)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(input);
        ArgumentNullException.ThrowIfNull(clock);
        var value = input.Trim();

        var interval = EveryPattern().Match(value);
        if (interval.Success)
        {
            var minutes = ToMinutes(
                interval.Groups["amount"].Success
                    ? interval.Groups["amount"].Value
                    : "1",
                interval.Groups["unit"].Success
                    ? interval.Groups["unit"].Value
                    : interval.Groups["unit_only"].Value);
            return new CronSchedule
            {
                Kind = "interval",
                Minutes = minutes,
                Display = value,
            };
        }

        var relative = RelativePattern().Match(value);
        if (relative.Success)
        {
            var minutes = ToMinutes(
                relative.Groups["amount"].Success
                    ? relative.Groups["amount"].Value
                    : "1",
                relative.Groups["unit"].Success
                    ? relative.Groups["unit"].Value
                    : relative.Groups["unit_only"].Value);
            return new CronSchedule
            {
                Kind = "once",
                RunAt = clock.UtcNow.AddMinutes(minutes),
                Display = value,
            };
        }

        var fields = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length is 5 or 6)
        {
            _ = ParseExpression(value, fields.Length);
            return new CronSchedule
            {
                Kind = "cron",
                Expr = value,
                Display = value,
            };
        }

        if (DateTimeOffset.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal,
            out var runAt))
        {
            return new CronSchedule
            {
                Kind = "once",
                RunAt = runAt.ToUniversalTime(),
                Display = value,
            };
        }

        throw new FormatException(
            "Schedule must be 'every N[m|h|d]', a bare unit such as 'hour', N[m|h|d], a 5/6-field cron expression, or ISO-8601.");
    }

    public static DateTimeOffset? FirstRun(CronSchedule schedule, ICronClock clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        return NextRun(schedule, clock.UtcNow, hasRun: false, clock.TimeZone);
    }

    public static DateTimeOffset? NextRun(
        CronSchedule schedule,
        DateTimeOffset from,
        bool hasRun,
        TimeZoneInfo timeZone)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        ArgumentNullException.ThrowIfNull(timeZone);
        return schedule.Kind switch
        {
            "once" => hasRun ? null : schedule.RunAt,
            "interval" => from.AddMinutes(PositiveMinutes(schedule.Minutes)),
            "cron" => GetCronOccurrence(schedule.Expr, from, timeZone),
            _ => throw new InvalidOperationException($"Unsupported schedule kind '{schedule.Kind}'."),
        };
    }

    private static DateTimeOffset? GetCronOccurrence(
        string? expression,
        DateTimeOffset from,
        TimeZoneInfo timeZone)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expression);
        var fieldCount = expression.Split(
            (char[]?)null,
            StringSplitOptions.RemoveEmptyEntries).Length;
        var cron = ParseExpression(expression, fieldCount);
        var next = cron.GetNextOccurrence(from.UtcDateTime, timeZone, inclusive: false);
        return next is null
            ? null
            : new DateTimeOffset(DateTime.SpecifyKind(next.Value, DateTimeKind.Utc));
    }

    private static CronExpression ParseExpression(string expression, int fieldCount)
        => CronExpression.Parse(
            expression,
            fieldCount == 6 ? CronFormat.IncludeSeconds : CronFormat.Standard);

    private static double ToMinutes(string amountText, string unitText)
    {
        if (!double.TryParse(
            amountText,
            NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture,
            out var amount)
            || !double.IsFinite(amount)
            || amount <= 0)
        {
            throw new FormatException("Schedule duration must be positive.");
        }

        var multiplier = unitText.Trim().ToLowerInvariant() switch
        {
            "" or "m" or "min" or "mins" or "minute" or "minutes" => 1d,
            "h" or "hr" or "hrs" or "hour" or "hours" => 60d,
            "d" or "day" or "days" => 1_440d,
            _ => throw new FormatException($"Unsupported schedule unit '{unitText}'."),
        };
        return amount * multiplier;
    }

    private static double PositiveMinutes(double? minutes)
    {
        if (minutes is null || !double.IsFinite(minutes.Value) || minutes <= 0)
        {
            throw new InvalidOperationException("Interval schedule requires positive minutes.");
        }

        return minutes.Value;
    }

    [GeneratedRegex(
        @"^every\s+(?:(?<amount>[0-9]+(?:\.[0-9]+)?)\s*(?<unit>m|mins?|minutes?|h|hrs?|hours?|d|days?)?|(?<unit_only>m|mins?|minutes?|h|hrs?|hours?|d|days?))$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EveryPattern();

    [GeneratedRegex(
        @"^(?:(?<amount>[0-9]+(?:\.[0-9]+)?)\s*(?<unit>m|mins?|minutes?|h|hrs?|hours?|d|days?)|(?<unit_only>m|mins?|minutes?|h|hrs?|hours?|d|days?))$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RelativePattern();
}

public sealed record CronRepeat
{
    public int? Times { get; init; }

    public int Completed { get; init; }
}

public sealed record CronFireError
{
    public DateTimeOffset At { get; init; }

    public required string Detail { get; init; }
}

public sealed record CronJob
{
    public DateTimeOffset? EndAt { get; init; }
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Prompt { get; init; }
    public required CronSchedule Schedule { get; init; }
    public bool Enabled { get; init; } = true;
    public DateTimeOffset? NextRunAt { get; init; }
    public string Deliver { get; init; } = "local";
    public IReadOnlyList<string> Skills { get; init; } = Array.Empty<string>();
    public string? Skill { get; init; }
    public string? Model { get; init; }
    public string? Provider { get; init; }
    public string? BaseUrl { get; init; }
    public string? Script { get; init; }
    public bool NoAgent { get; init; }
    public string? ContextFrom { get; init; }
    public JsonObject? Origin { get; init; }
    public IReadOnlyList<string> EnabledToolsets { get; init; } = Array.Empty<string>();
    public string? Workdir { get; init; }
    public string? Profile { get; init; }
    public string State { get; init; } = "scheduled";
    public CronRepeat? Repeat { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
    public DateTimeOffset? LastRunAt { get; init; }
    public string? LastStatus { get; init; }
    public string? LastError { get; init; }
    public CronFireError? LastFireError { get; init; }
}

public sealed record CronJobCreateRequest
{
    public bool Enabled { get; init; } = true;
    public DateTimeOffset? EndAt { get; init; }
    public int? MaxRuns { get; init; }
    public required string Prompt { get; init; }
    public required string Schedule { get; init; }
    public string? Name { get; init; }
    public string Deliver { get; init; } = "local";
    public IReadOnlyList<string>? Skills { get; init; }
    public string? Skill { get; init; }
    public string? Model { get; init; }
    public string? Provider { get; init; }
    public string? BaseUrl { get; init; }
    public string? Script { get; init; }
    public bool NoAgent { get; init; }
    public string? ContextFrom { get; init; }
    public JsonObject? Origin { get; init; }
    public IReadOnlyList<string>? EnabledToolsets { get; init; }
    public string? Workdir { get; init; }
    public string? Profile { get; init; }
}

public sealed record CronJobPatch
{
    public DateTimeOffset? EndAt { get; init; }
    public bool ClearEndAt { get; init; }
    public int? MaxRuns { get; init; }
    public bool ClearMaxRuns { get; init; }
    public JsonObject? Origin { get; init; }
    public string? Prompt { get; init; }
    public string? Schedule { get; init; }
    public string? Name { get; init; }
    public string? Deliver { get; init; }
    public bool? Enabled { get; init; }
    public string? Workdir { get; init; }
    public IReadOnlyList<string>? Skills { get; init; }
    public IReadOnlyList<string>? EnabledToolsets { get; init; }
}

public sealed record CronStoreDocument
{
    public IReadOnlyList<CronJob> Jobs { get; init; } = Array.Empty<CronJob>();

    public DateTimeOffset UpdatedAt { get; init; }
}

public sealed class CronPromptRejectedException : InvalidOperationException
{
    public CronPromptRejectedException(IReadOnlyList<string> findings)
        : base($"Cron prompt rejected by threat scan ({string.Join(", ", findings)}).")
    {
        Findings = findings;
    }

    public IReadOnlyList<string> Findings { get; }
}

public sealed class CronTerminalJobException(string message) : InvalidOperationException(message);
