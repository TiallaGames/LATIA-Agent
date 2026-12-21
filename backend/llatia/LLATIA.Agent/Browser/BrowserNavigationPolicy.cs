using System.Net;
using LLATIA.Agent.Config;
using LLATIA.Agent.Network;
using LLATIA.Agent.Web;
using SharedTrust = LLATIA.Trust;

namespace LLATIA.Agent.Browser;

public sealed record BrowserNavigationDecision(bool Allowed, string? ErrorType, string? Message)
{
    public static BrowserNavigationDecision Allow() => new(true, null, null);

    public static BrowserNavigationDecision Deny(string errorType, string message) =>
        new(false, errorType, message);
}

public sealed class BrowserNavigationPolicy
{
    public const int MaximumUrlCharacters = 4_096;

    private static readonly HashSet<string> SensitiveQueryNames = new(
        [
            "accesstoken", "apikey", "apitoken", "authorization", "authtoken",
            "bearertoken", "clientsecret", "credential", "key", "oauth", "password",
            "passwd", "secret", "sessionid", "signature", "token",
            "xamzsecuritytoken", "xamzsignature",
        ],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> AlwaysBlockedHostnames = new(
        ["metadata.google.internal", "metadata.goog"],
        StringComparer.OrdinalIgnoreCase);

    private readonly Func<Uri, CancellationToken, ValueTask<bool>> _publicSafetyCheck;
    private readonly INetworkPolicyBroker? _networkPolicy;

    public BrowserNavigationPolicy(
        Func<Uri, CancellationToken, ValueTask<bool>>? publicSafetyCheck = null)
    {
        _publicSafetyCheck = publicSafetyCheck ?? new WebUrlSafetyPolicy().IsSafeAsync;
    }

    private BrowserNavigationPolicy(INetworkPolicyBroker networkPolicy)
    {
        _networkPolicy = networkPolicy ?? throw new ArgumentNullException(nameof(networkPolicy));
        _publicSafetyCheck = new WebUrlSafetyPolicy().IsSafeAsync;
    }

    public static BrowserNavigationPolicy FromConfiguration(AgentConfigSnapshot configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var webPolicy = WebUrlSafetyPolicy.FromConfiguration(configuration);
        return new BrowserNavigationPolicy(webPolicy.IsSafeAsync);
    }

    public static BrowserNavigationPolicy FromNetworkPolicy(INetworkPolicyBroker networkPolicy)
        => new(networkPolicy);

    public async ValueTask<BrowserNavigationDecision> EvaluateAsync(
        Uri uri,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        cancellationToken.ThrowIfCancellationRequested();

        if (!uri.IsAbsoluteUri
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrWhiteSpace(uri.Host))
        {
            return BrowserNavigationDecision.Deny(
                "invalid_url",
                "Browser navigation accepts only absolute HTTP(S) URLs.");
        }

        var metadataDecision = EvaluateUrlMetadata(uri);
        if (metadataDecision is not null)
        {
            return metadataDecision;
        }

        if (IsAlwaysBlocked(uri.Host))
        {
            return BrowserNavigationDecision.Deny(
                "cloud_metadata",
                "Blocked: URL targets a cloud metadata endpoint.");
        }
        if (_networkPolicy is not null)
        {
            var decision = await _networkPolicy.AuthorizeAsync(
                new NetworkRequestContext
                {
                    Uri = uri,
                    Method = "GET",
                    Purpose = NetworkPurpose.Browser,
                    ToolName = "browser_navigate",
                    DataClassification = NetworkDataClassification.Internal,
                    RequestedMaximumUploadBytes = 64 * 1024,
                    RequestedMaximumDownloadBytes = 32L * 1024 * 1024,
                    AcceptedMimeTypes = ["*/*"],
                },
                cancellationToken).ConfigureAwait(false);
            return decision.Allowed
                ? BrowserNavigationDecision.Allow()
                : BrowserNavigationDecision.Deny(
                    "network_policy_denied",
                    $"Blocked by network policy ({decision.Reason}; receipt={decision.Receipt?.Id ?? "unavailable"}).");
        }

        return await _publicSafetyCheck(uri, cancellationToken).ConfigureAwait(false)
            ? BrowserNavigationDecision.Allow()
            : BrowserNavigationDecision.Deny(
                "unsafe_destination",
                "Blocked: URL targets a private, reserved, unresolved, or cloud-metadata destination.");
    }

    public static BrowserNavigationDecision EvaluateLocalFileUri(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!uri.IsAbsoluteUri || !uri.IsFile)
        {
            return BrowserNavigationDecision.Deny(
                "invalid_url",
                "Local browser preview requires an absolute file URL.");
        }

        if (!BrowserLocalFileAccessPolicy.TryParseFileUrl(uri, out var localUrl))
        {
            return BrowserNavigationDecision.Deny(
                "invalid_url",
                "Local browser preview requires a valid absolute file URL.");
        }

        return EvaluateUrlMetadata(uri, localUrl.Query, localUrl.Fragment)
               ?? BrowserNavigationDecision.Allow();
    }

    private static BrowserNavigationDecision? EvaluateUrlMetadata(
        Uri uri,
        string? query = null,
        string? fragment = null)
    {
        if (uri.OriginalString.Length > MaximumUrlCharacters)
        {
            return BrowserNavigationDecision.Deny(
                "url_too_long",
                $"Browser URL exceeds {MaximumUrlCharacters} characters.");
        }
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            return BrowserNavigationDecision.Deny(
                "credential_in_url",
                "Browser URLs must not contain user information or credentials.");
        }
        if (ContainsSensitiveQueryName(query ?? uri.Query)
            || ContainsSensitiveQueryName(fragment ?? uri.Fragment)
            || BrowserOutputRedactor.ContainsSecretShape(Decode(uri.OriginalString)))
        {
            return BrowserNavigationDecision.Deny(
                "credential_in_url",
                "Blocked: URL contains a credential-like parameter or token.");
        }
        return null;
    }

    private static bool IsAlwaysBlocked(string host)
    {
        var normalized = host.TrimEnd('.');
        if (AlwaysBlockedHostnames.Contains(normalized)
            || !IPAddress.TryParse(normalized, out var address))
        {
            return AlwaysBlockedHostnames.Contains(normalized);
        }
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var octets = address.GetAddressBytes();
            return (octets[0] == 169 && octets[1] == 254)
                || (octets[0] == 100 && octets[1] == 100
                    && octets[2] == 100 && octets[3] == 200);
        }
        return address.Equals(IPAddress.Parse("fd00:ec2::254"));
    }

    private static bool ContainsSensitiveQueryName(string value)
    {
        var trimmed = value.TrimStart('?', '#');
        foreach (var component in trimmed.Split(
            ['&', ';'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var separator = component.IndexOf('=');
            var rawName = separator < 0 ? component : component[..separator];
            var name = Decode(rawName)
                .Replace("-", string.Empty, StringComparison.Ordinal)
                .Replace("_", string.Empty, StringComparison.Ordinal)
                .Trim();
            if (SensitiveQueryNames.Contains(name))
            {
                return true;
            }
        }
        return false;
    }

    private static string Decode(string value)
    {
        try
        {
            return Uri.UnescapeDataString(value);
        }
        catch (UriFormatException)
        {
            return value;
        }
    }
}

internal static class BrowserOutputRedactor
{
    public static bool ContainsSecretShape(string value) =>
        SharedTrust.SecretRedactor.ContainsSecretShape(value);

    public static string Redact(string? value)
    {
        return SharedTrust.SecretRedactor.Redact(value)
            .Replace("sk-***", "[redacted-secret]", StringComparison.OrdinalIgnoreCase)
            .Replace("rk-***", "[redacted-secret]", StringComparison.OrdinalIgnoreCase)
            .Replace("pk-***", "[redacted-secret]", StringComparison.OrdinalIgnoreCase)
            .Replace("tk-***", "[redacted-secret]", StringComparison.OrdinalIgnoreCase)
            .Replace("Bearer ***", "Bearer [redacted]", StringComparison.OrdinalIgnoreCase)
            .Replace("=***", "=[redacted]", StringComparison.Ordinal);
    }
}
