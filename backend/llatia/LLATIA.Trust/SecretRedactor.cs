
using System.Text.RegularExpressions;
using System.Collections.Concurrent;

namespace LLATIA.Trust;

public static class SecretRedactor
{
    private const int MaximumRememberedSecrets = 512;
    private static readonly ConcurrentDictionary<string, byte> KnownSecrets =
        new(StringComparer.Ordinal);
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);
    private const RegexOptions Options =
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant;

    private static readonly Regex PrivateKey = Pattern(
        @"-----BEGIN[A-Z ]*PRIVATE KEY-----[\s\S]*?(?:-----END[A-Z ]*PRIVATE KEY-----|\z)");
    private static readonly Regex DataUri = Pattern(
        @"data:[\w.+-]+/[\w.+-]+;base64,[A-Za-z0-9+/=]{32,}");
    private static readonly Regex LongBase64 = Pattern(
        @"\b[A-Za-z0-9+/]{200,}={0,2}\b");
    private static readonly Regex Bearer = Pattern(
        @"\bbearer\s+[A-Za-z0-9._~+/=-]{6,}");
    private static readonly Regex ProviderKey = Pattern(
        @"(?<![A-Za-z0-9])(?<kind>sk|rk|pk)-(?:(?:ant|proj)-)?[A-Za-z0-9_-]{6,}(?![A-Za-z0-9])");
    private static readonly Regex LocalApiKey = Pattern(
        @"(?<![A-Za-z0-9])(?<kind>tk|tc)-[a-f0-9]{24,}(?![A-Za-z0-9])");
    private static readonly Regex GitHubToken = Pattern(
        @"\b(?:gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,})\b");
    private static readonly Regex SlackToken = Pattern(
        @"\bxox[baprs]-[A-Za-z0-9-]{16,}\b");
    private static readonly Regex GoogleApiKey = Pattern(
        @"\bAIza[A-Za-z0-9_-]{20,}\b");
    private static readonly Regex AwsAccessKey = Pattern(
        @"\b(?:AKIA|ASIA)[A-Z0-9]{16}\b");
    private static readonly Regex Jwt = Pattern(
        @"\beyJ[A-Za-z0-9_-]{6,}\.[A-Za-z0-9_-]{6,}\.[A-Za-z0-9_-]{6,}\b");
    private static readonly Regex JsonSecret = Pattern(
        """(?<prefix>["']?(?:api[_-]?key|(?:protected[_-]?)?local[_-]?api[_-]?key|(?:protected[_-]?)?agent[_-]?gateway[_-]?token|x-hermes-session-token|token|ticket|secret|password|pwd|authorization|refresh[_-]?token|access[_-]?token|auth[_-]?token|client[_-]?secret|credential)["']?\s*:\s*)(?<quote>["'])(?:\\[^\r\n]|(?!\k<quote>)[^\\\r\n])+\k<quote>""");
    private static readonly Regex UrlQuerySecret = Pattern(
        @"([?&](?:key|api[_-]?key|apikey|token|ticket|secret|sig|signature|auth|authorization|password|code|access[_-]?token|refresh[_-]?token)=)[^&\s\""']+");
    private static readonly Regex CliFlagSecret = Pattern(
        @"(?<prefix>--?(?:api[-_]?key|token|secret|password|credential|authorization|access[-_]?token|refresh[-_]?token)(?:\s*=\s*|\s+))(?:\""[^\""\r\n]*\""|'[^'\r\n]*'|[^\s,;|&\""'`)}\]]+)");
    private static readonly Regex NamedSecretAssignment = Pattern(
        @"\b(?<key>(?:api[_-]?key|apikey|local[_-]?api[_-]?key|token|secret|password|pwd|authorization|refresh[_-]?token|access[_-]?token|auth[_-]?token|client[_-]?secret|credential)|[A-Za-z_][A-Za-z0-9_]*(?:_KEY|_TOKEN|_SECRET|_PASSWORD|_PWD|_CREDENTIAL|_AUTHORIZATION))\b\s*[=:]\s*(?:\""[^\""\r\n]*\""|'[^'\r\n]*'|[^\s,;|&\""'`)}\]]+)");

    private static readonly Regex[] SecretShapes =
    [
        PrivateKey,
        DataUri,
        LongBase64,
        Bearer,
        ProviderKey,
        LocalApiKey,
        GitHubToken,
        SlackToken,
        GoogleApiKey,
        AwsAccessKey,
        Jwt,
        JsonSecret,
        UrlQuerySecret,
        CliFlagSecret,
        NamedSecretAssignment,
    ];

    public static string Redact(string? text) => Redact(text, out _, null);

    public static string Redact(
        string? text,
        out bool rejectedSensitive,
        List<string>? categoriesFound)
    {
        rejectedSensitive = false;
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        try
        {
            var redacted = RedactKnownSecrets(text);
            if (PrivateKey.IsMatch(redacted))
            {
                rejectedSensitive = true;
                AddCategory(categoriesFound, "PrivateKey");
                redacted = PrivateKey.Replace(redacted, "[REDACTED:PrivateKey]");
            }
            redacted = Replace(redacted, DataUri, "[REDACTED:Base64Payload]", "Base64Payload", categoriesFound);
            redacted = Replace(redacted, LongBase64, "[REDACTED:Base64Payload]", "Base64Payload", categoriesFound);
            redacted = Replace(redacted, Bearer, "Bearer ***", "BearerToken", categoriesFound);
            redacted = Replace(
                redacted,
                ProviderKey,
                match => $"{match.Groups["kind"].Value}-***",
                "ApiKey",
                categoriesFound);
            redacted = Replace(redacted, LocalApiKey, "${kind}-***", "LocalApiKey", categoriesFound);
            redacted = Replace(redacted, GitHubToken, "gh***", "GitHubToken", categoriesFound);
            redacted = Replace(redacted, SlackToken, "xox-***", "SlackToken", categoriesFound);
            redacted = Replace(redacted, GoogleApiKey, "AIza***", "GoogleApiKey", categoriesFound);
            redacted = Replace(redacted, AwsAccessKey, "AKIA***", "AwsAccessKey", categoriesFound);
            redacted = Replace(redacted, Jwt, "[REDACTED:Jwt]", "Jwt", categoriesFound);
            redacted = Replace(redacted, JsonSecret, "${prefix}${quote}***${quote}", "JsonSecret", categoriesFound);
            redacted = Replace(redacted, UrlQuerySecret, "$1***", "UrlQuerySecret", categoriesFound);
            redacted = Replace(redacted, CliFlagSecret, "${prefix}***", "CliSecret", categoriesFound);
            redacted = Replace(
                redacted,
                NamedSecretAssignment,
                match => $"{match.Groups["key"].Value}=***",
                "UnknownSecret",
                categoriesFound);
            return redacted;
        }
        catch (RegexMatchTimeoutException)
        {
            AddCategory(categoriesFound, "InspectionLimit");
            return "[REDACTED:InspectionLimit]";
        }
    }

    public static string RedactKnownValue(string? text, string? knownSecret)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var withoutKnownSecret = string.IsNullOrEmpty(knownSecret)
            ? text
            : text.Replace(knownSecret, "***", StringComparison.Ordinal);
        return Redact(withoutKnownSecret);
    }

    public static void RememberKnownSecret(string? secret)
    {
        if (string.IsNullOrWhiteSpace(secret) || secret.Length < 4)
        {
            return;
        }
        if (KnownSecrets.Count >= MaximumRememberedSecrets)
        {
            return;
        }
        KnownSecrets.TryAdd(secret, 0);
    }

    public static bool ContainsSecretShape(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        try
        {
            return KnownSecrets.Keys.Any(secret => text.Contains(secret, StringComparison.Ordinal))
                   || SecretShapes.Any(pattern => pattern.IsMatch(text));
        }
        catch (RegexMatchTimeoutException)
        {
            return true;
        }
    }

    public static bool ContainsRejectGradeContent(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        try
        {
            return PrivateKey.IsMatch(text);
        }
        catch (RegexMatchTimeoutException)
        {
            return true;
        }
    }

    private static Regex Pattern(string pattern) => new(pattern, Options, RegexTimeout);

    private static string RedactKnownSecrets(string text)
    {
        var redacted = text;
        foreach (var secret in KnownSecrets.Keys.OrderByDescending(value => value.Length))
        {
            redacted = redacted.Replace(secret, "***", StringComparison.Ordinal);
        }
        return redacted;
    }

    private static string Replace(
        string value,
        Regex pattern,
        string replacement,
        string category,
        List<string>? categoriesFound)
    {
        if (!pattern.IsMatch(value))
        {
            return value;
        }

        AddCategory(categoriesFound, category);
        return pattern.Replace(value, replacement);
    }

    private static string Replace(
        string value,
        Regex pattern,
        MatchEvaluator replacement,
        string category,
        List<string>? categoriesFound)
    {
        if (!pattern.IsMatch(value))
        {
            return value;
        }

        AddCategory(categoriesFound, category);
        return pattern.Replace(value, replacement);
    }

    private static void AddCategory(List<string>? categoriesFound, string category)
    {
        if (categoriesFound is not null
            && !categoriesFound.Contains(category, StringComparer.Ordinal))
        {
            categoriesFound.Add(category);
        }
    }
}
