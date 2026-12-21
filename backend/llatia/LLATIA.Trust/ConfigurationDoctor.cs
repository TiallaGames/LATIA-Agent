
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace LLATIA.Trust;

public enum ConfigurationFindingSeverity
{
    Info = 0,
    Warning = 1,
    Error = 2,
    Critical = 3,
}

public sealed record ConfigurationDoctorFinding(
    string Code,
    string Category,
    ConfigurationFindingSeverity Severity,
    string Message,
    string? SettingKey = null,
    string? FixHint = null,
    bool CanContinue = true);

public interface IConfigurationDoctorCheck
{
    string Name { get; }

    ValueTask<IReadOnlyList<ConfigurationDoctorFinding>> InspectAsync(
        CancellationToken cancellationToken = default);
}

public sealed class DelegateConfigurationDoctorCheck : IConfigurationDoctorCheck
{
    private readonly Func<CancellationToken, ValueTask<IReadOnlyList<ConfigurationDoctorFinding>>> _inspect;

    public DelegateConfigurationDoctorCheck(
        string name,
        Func<CancellationToken, ValueTask<IReadOnlyList<ConfigurationDoctorFinding>>> inspect)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(inspect);
        Name = name;
        _inspect = inspect;
    }

    public string Name { get; }

    public ValueTask<IReadOnlyList<ConfigurationDoctorFinding>> InspectAsync(
        CancellationToken cancellationToken = default) => _inspect(cancellationToken);
}

public sealed record ConfigurationDoctorReport(
    string RunId,
    DateTimeOffset StartedAtUtc,
    TimeSpan Duration,
    IReadOnlyList<ConfigurationDoctorFinding> Findings)
{
    public int InfoCount => Count(ConfigurationFindingSeverity.Info);

    public int WarningCount => Count(ConfigurationFindingSeverity.Warning);

    public int ErrorCount => Count(ConfigurationFindingSeverity.Error);

    public int CriticalCount => Count(ConfigurationFindingSeverity.Critical);

    public bool HasBlocking => Findings.Any(finding => !finding.CanContinue);

    public bool IsHealthy => ErrorCount == 0 && CriticalCount == 0;

    public ConfigurationFindingSeverity WorstSeverity => Findings.Count == 0
        ? ConfigurationFindingSeverity.Info
        : Findings.Max(finding => finding.Severity);

    public string PlainSummary() => Findings.Count == 0
        ? "Config doctor found no issues."
        : $"Config doctor: {CriticalCount} critical, {ErrorCount} error, "
          + $"{WarningCount} warning, {InfoCount} info.";

    private int Count(ConfigurationFindingSeverity severity) =>
        Findings.Count(finding => finding.Severity == severity);
}

public sealed class ConfigurationDoctor
{
    private const int CodeLimit = 96;
    private const int CategoryLimit = 64;
    private const int SettingKeyLimit = 128;
    private const int MessageLimit = 512;
    private const int FixHintLimit = 512;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);
    private static readonly Regex WindowsAbsolutePath = new(
        @"(?<![A-Za-z0-9])(?:[A-Za-z]:[\\/]|\\\\)[^\r\n\t\""']+",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        RegexTimeout);
    private static readonly Regex UnixAbsolutePath = new(
        @"(?<![:A-Za-z0-9])/(?:[^/\s]+/)+[^\s\r\n\t\""']*",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        RegexTimeout);

    private readonly IReadOnlyList<IConfigurationDoctorCheck> _checks;
    private readonly TimeProvider _timeProvider;

    public ConfigurationDoctor(
        IEnumerable<IConfigurationDoctorCheck> checks,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(checks);
        _checks = checks.Where(check => check is not null).ToArray();
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public ConfigurationDoctorReport? LatestReport { get; private set; }

    public event Action<ConfigurationDoctorReport>? ReportChanged;

    public async Task<ConfigurationDoctorReport> InspectAsync(
        CancellationToken cancellationToken = default)
    {
        var startedAt = _timeProvider.GetUtcNow();
        var stopwatch = Stopwatch.StartNew();
        var findings = new List<ConfigurationDoctorFinding>();

        foreach (var check in _checks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var produced = await check.InspectAsync(cancellationToken).ConfigureAwait(false);
                if (produced is null)
                {
                    throw new InvalidOperationException("A configuration check returned no result.");
                }

                foreach (var finding in produced)
                {
                    if (finding is not null)
                    {
                        findings.Add(Sanitize(finding));
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                findings.Add(new ConfigurationDoctorFinding(
                    "doctor.check_failed",
                    "doctor",
                    ConfigurationFindingSeverity.Error,
                    $"A configuration check failed safely ({SafeTypeName(exception)}).",
                    SanitizeIdentifier(check.Name, SettingKeyLimit),
                    "Retry the inspection; if it repeats, review the application logs.",
                    CanContinue: true));
            }
        }

        stopwatch.Stop();
        var report = new ConfigurationDoctorReport(
            Guid.NewGuid().ToString("N"),
            startedAt,
            stopwatch.Elapsed,
            findings.AsReadOnly());
        LatestReport = report;
        NotifySubscribers(report);
        return report;
    }

    private static ConfigurationDoctorFinding Sanitize(ConfigurationDoctorFinding finding) => finding with
    {
        Code = SanitizeIdentifier(finding.Code, CodeLimit, "doctor.invalid_code"),
        Category = SanitizeIdentifier(finding.Category, CategoryLimit, "doctor"),
        Message = SanitizeText(finding.Message, MessageLimit, "Configuration issue detected."),
        SettingKey = SanitizeOptionalIdentifier(finding.SettingKey, SettingKeyLimit),
        FixHint = SanitizeOptionalText(finding.FixHint, FixHintLimit),
    };

    private static string SafeTypeName(Exception exception)
    {
        var name = exception.GetType().Name;
        return SanitizeIdentifier(name, 80, "Exception");
    }

    private static string SanitizeIdentifier(string? value, int limit, string fallback = "unknown")
    {
        if (LooksLikeAbsolutePath(value))
        {
            return fallback;
        }

        var redacted = SecretRedactor.Redact(value);
        var builder = new StringBuilder(Math.Min(redacted.Length, limit));
        foreach (var character in redacted)
        {
            if (builder.Length >= limit)
            {
                break;
            }

            builder.Append(char.IsAsciiLetterOrDigit(character)
                           || character is '.' or '_' or '-' or ':'
                ? character
                : '_');
        }

        var result = builder.ToString().Trim('_');
        return result.Length == 0 ? fallback : result;
    }

    private static string? SanitizeOptionalIdentifier(string? value, int limit) =>
        string.IsNullOrWhiteSpace(value) ? null : SanitizeIdentifier(value, limit);

    private static string SanitizeText(string? value, int limit, string fallback)
    {
        var redacted = RedactPaths(SecretRedactor.Redact(value));
        if (string.IsNullOrWhiteSpace(redacted))
        {
            return fallback;
        }

        var compact = string.Join(
            ' ',
            redacted.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return compact.Length <= limit ? compact : compact[..limit];
    }

    private static string? SanitizeOptionalText(string? value, int limit) =>
        string.IsNullOrWhiteSpace(value) ? null : SanitizeText(value, limit, string.Empty);

    private static bool LooksLikeAbsolutePath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        return trimmed.StartsWith('/')
               || trimmed.StartsWith("\\\\", StringComparison.Ordinal)
               || (trimmed.Length >= 3
                   && char.IsAsciiLetter(trimmed[0])
                   && trimmed[1] == ':'
                   && trimmed[2] is '\\' or '/');
    }

    private static string RedactPaths(string value)
    {
        try
        {
            return UnixAbsolutePath.Replace(
                WindowsAbsolutePath.Replace(value, "[PATH]"),
                "[PATH]");
        }
        catch (RegexMatchTimeoutException)
        {
            return "[REDACTED:InspectionLimit]";
        }
    }

    private void NotifySubscribers(ConfigurationDoctorReport report)
    {
        var handlers = ReportChanged;
        if (handlers is null)
        {
            return;
        }

        foreach (Action<ConfigurationDoctorReport> subscriber in handlers.GetInvocationList())
        {
            try
            {
                subscriber(report);
            }
            catch
            {
            }
        }
    }
}
