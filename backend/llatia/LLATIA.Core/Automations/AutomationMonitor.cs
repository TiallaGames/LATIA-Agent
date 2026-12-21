using System;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Core.Automations;

public enum AutomationMonitorSourceKind
{
    Url,
}

public static class AutomationMonitorLimits
{
    public const int DefaultMaximumBytes = 256 * 1024;
    public const int AbsoluteMaximumBytes = 256 * 1024;
    public const int DefaultTimeoutSeconds = 30;
    public const int MaximumTimeoutSeconds = 30;
    public const int MaximumSourceCharacters = 8_192;
    public const int MaximumSnapshotCharacters = 32_768;
    public const int MaximumPromptOutputCharacters = 8_000;
    public const int MaximumPromptDiffCharacters = 4_000;
}

public static class AutomationMonitorSourceValidation
{
    private static readonly HashSet<string> SensitiveQueryNames = new(
        [
            "access_token", "api_key", "apikey", "auth_token", "authorization",
            "client_secret", "credential", "credentials", "jwt", "password",
            "passwd", "secret", "session_id", "signature", "token",
            "x_amz_security_token", "x_amz_signature", "x-amz-security-token",
            "x-amz-signature",
        ],
        StringComparer.OrdinalIgnoreCase);

    public static bool TryValidateUrl(
        string? source,
        [NotNullWhen(true)] out Uri? uri,
        out string error)
    {
        uri = null;
        var supplied = source?.Trim() ?? "";
        if (supplied.Length == 0
            || supplied.Length > AutomationMonitorLimits.MaximumSourceCharacters
            || !Uri.TryCreate(supplied, UriKind.Absolute, out var parsed)
            || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrWhiteSpace(parsed.Host))
        {
            error = "Monitor URL must be an absolute HTTP(S) URL.";
            return false;
        }
        if (!string.IsNullOrEmpty(parsed.UserInfo) || ContainsCredentialQuery(parsed))
        {
            error = "Monitor URLs cannot contain credentials or credential-like query parameters.";
            return false;
        }

        uri = parsed;
        error = "";
        return true;
    }

    private static bool ContainsCredentialQuery(Uri uri)
    {
        var query = uri.Query.TrimStart('?');
        if (query.Length == 0) return false;
        foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = part.IndexOf('=');
            var encodedName = separator < 0 ? part : part[..separator];
            string name;
            try { name = Uri.UnescapeDataString(encodedName.Replace('+', ' ')); }
            catch (UriFormatException) { return true; }
            if (SensitiveQueryNames.Contains(name.Trim())) return true;
        }
        return false;
    }
}

public sealed record AutomationMonitorDefinition
{
    public AutomationMonitorSourceKind SourceKind { get; init; } = AutomationMonitorSourceKind.Url;

    public string Source { get; init; } = "";

    public int MaximumBytes { get; init; } = AutomationMonitorLimits.DefaultMaximumBytes;

    public int TimeoutSeconds { get; init; } = AutomationMonitorLimits.DefaultTimeoutSeconds;

    public int ResolvedMaximumBytes => Math.Clamp(
        MaximumBytes,
        1,
        AutomationMonitorLimits.AbsoluteMaximumBytes);

    public int ResolvedTimeoutSeconds => Math.Clamp(
        TimeoutSeconds,
        1,
        AutomationMonitorLimits.MaximumTimeoutSeconds);
}

public sealed record AutomationMonitorState
{
    public string SourceFingerprint { get; init; } = "";

    public string LastContentHash { get; init; } = "";

    public string BoundedSnapshot { get; init; } = "";

    public bool SnapshotTruncated { get; init; }

    public DateTimeOffset LastChangedUtc { get; init; }
}

public sealed record AutomationMonitorProbeRequest(
    AutomationDefinition Definition,
    AutomationTrigger Trigger,
    AutomationMonitorDefinition Monitor);

public sealed record AutomationMonitorProbeResult(
    bool IsSuccess,
    ReadOnlyMemory<byte> Content,
    string? DisplayText,
    string? Error)
{
    public static AutomationMonitorProbeResult Observation(
        ReadOnlyMemory<byte> content,
        string? displayText = null)
        => new(true, content, displayText, null);

    public static AutomationMonitorProbeResult Utf8Observation(string text)
    {
        text ??= "";
        return Observation(Encoding.UTF8.GetBytes(text), text);
    }

    public static AutomationMonitorProbeResult Failure(string error)
        => new(false, ReadOnlyMemory<byte>.Empty, null,
            string.IsNullOrWhiteSpace(error) ? "Monitor source failed." : error.Trim());
}

public interface IAutomationMonitorProbe
{
    ValueTask<AutomationMonitorProbeResult> ProbeAsync(
        AutomationMonitorProbeRequest request,
        CancellationToken cancellationToken = default);
}
