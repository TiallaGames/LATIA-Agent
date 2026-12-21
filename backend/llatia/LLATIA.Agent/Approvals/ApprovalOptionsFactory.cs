
using System.Collections;
using System.Globalization;
using LLATIA.Agent.Config;

namespace LLATIA.Agent.Approvals;

public static class ApprovalOptionsFactory
{
    public static ApprovalOptions FromConfig(AgentConfigSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var mode = ParseMode(snapshot.Resolve("approvals.mode"));
        return new ApprovalOptions
        {
            Mode = mode,
            Timeout = ParseTimeout(snapshot.Resolve("approvals.timeout")),
            CronMode = ParseCronMode(snapshot.Resolve("approvals.cron_mode")),
            DenyPatterns = ParseStringList(snapshot.Resolve("approvals.deny")),
            ProcessYolo = mode != ApprovalMode.FullAccess
                && snapshot.Environment.TryGetValue("HERMES_YOLO_MODE", out var yolo)
                && IsTruthy(yolo),
        };
    }

    public static ApprovalMode ParseMode(object? value)
    {
        if (value is null)
        {
            return ApprovalMode.Smart;
        }

        return TryParseMode(value, out var mode)
            ? mode
            : ApprovalMode.Manual;
    }

    public static bool TryParseMode(object? value, out ApprovalMode mode)
    {
        if (value is bool boolean)
        {
            mode = boolean ? ApprovalMode.Manual : ApprovalMode.Off;
            return true;
        }

        var normalized = Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim().ToLowerInvariant();
        switch (normalized)
        {
            case "smart":
                mode = ApprovalMode.Smart;
                return true;
            case "auto" or "off":
                mode = ApprovalMode.Off;
                return true;
            case "manual":
                mode = ApprovalMode.Manual;
                return true;
            case "full_access" or "full-access" or "fullaccess":
                mode = ApprovalMode.FullAccess;
                return true;
            default:
                mode = default;
                return false;
        }
    }

    public static string FormatMode(ApprovalMode mode) => mode switch
    {
        ApprovalMode.Manual => "manual",
        ApprovalMode.Smart => "smart",
        ApprovalMode.Off => "off",
        ApprovalMode.FullAccess => "full_access",
        _ => throw new ArgumentOutOfRangeException(nameof(mode)),
    };

    public static CronApprovalMode ParseCronMode(object? value)
    {
        var normalized = Convert.ToString(value, CultureInfo.InvariantCulture)?
            .Trim()
            .ToLowerInvariant();
        return normalized is "approve" or "off" or "allow" or "yes"
            ? CronApprovalMode.Approve
            : CronApprovalMode.Deny;
    }

    private static TimeSpan ParseTimeout(object? value)
    {
        if (value is not null
            && int.TryParse(
                Convert.ToString(value, CultureInfo.InvariantCulture),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var seconds))
        {
            return seconds > 0 ? TimeSpan.FromSeconds(seconds) : ApprovalOptions.DefaultTimeout;
        }

        return ApprovalOptions.DefaultTimeout;
    }

    private static IReadOnlyList<string> ParseStringList(object? value)
    {
        if (value is string single)
        {
            return string.IsNullOrWhiteSpace(single) ? [] : [single.Trim()];
        }

        if (value is not IEnumerable enumerable)
        {
            return Array.Empty<string>();
        }

        return enumerable.Cast<object?>()
            .OfType<string>()
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Select(item => item.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    private static bool IsTruthy(string value)
    {
        return value.Trim().ToLowerInvariant() is "1" or "true" or "yes" or "on" or "y";
    }
}
