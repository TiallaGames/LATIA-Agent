
using System.Collections;
using System.Globalization;
using LLATIA.Agent.Config;

namespace LLATIA.Agent.Mcp;

public enum McpServerTrust
{
    Untrusted,

    Full,
}

public sealed record McpToolFilter
{
    public bool IncludeConfigured { get; init; }

    public IReadOnlySet<string> Include { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    public IReadOnlySet<string> Exclude { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    public bool Prompts { get; init; } = true;

    public bool Resources { get; init; } = true;

    public bool HasIncludeFilter => IncludeConfigured || Include.Count > 0;

    public bool Allows(string toolName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        return HasIncludeFilter
            ? Include.Contains(toolName)
            : !Exclude.Contains(toolName);
    }
}

public sealed record McpOAuthConfiguration
{
    public required string TokenCachePath { get; init; }

    public Uri RedirectUri { get; init; } = new("http://127.0.0.1:51131/oauth/callback");

    public string? ClientId { get; init; }

    public string? ClientSecret { get; init; }

    public IReadOnlyList<string> Scopes { get; init; } = Array.Empty<string>();

    public IReadOnlyDictionary<string, string> AdditionalAuthorizationParameters { get; init; }
        = new Dictionary<string, string>(StringComparer.Ordinal);
}

public sealed record McpTlsConfiguration
{
    public string? ClientCertificatePath { get; init; }

    public string? ClientKeyPath { get; init; }

    public string? ClientKeyPassword { get; init; }

    public string? ServerCaCertificatePath { get; init; }

    public bool HasClientCertificate => !string.IsNullOrWhiteSpace(ClientCertificatePath);
}

public sealed record McpSamplingConfiguration
{
    public bool Enabled { get; init; } = true;

    public string? Model { get; init; }

    public int MaxTokensCap { get; init; } = 4_096;

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);
}

public sealed record McpElicitationConfiguration
{
    public bool Enabled { get; init; } = true;

    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(5);
}

public sealed record McpServerConfiguration
{
    public required string Name { get; init; }

    public bool Enabled { get; init; } = true;

    public McpServerTrust Trust { get; init; } = McpServerTrust.Untrusted;

    public bool Lazy { get; init; }

    public string? Command { get; init; }

    public IReadOnlyList<string> Arguments { get; init; } = Array.Empty<string>();

    public IReadOnlyDictionary<string, string> Environment { get; init; }
        = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public Uri? Url { get; init; }

    public IReadOnlyDictionary<string, string> Headers { get; init; }
        = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public McpOAuthConfiguration? OAuth { get; init; }

    public McpTlsConfiguration? Tls { get; init; }

    public McpSamplingConfiguration Sampling { get; init; } = new();

    public McpElicitationConfiguration Elicitation { get; init; } = new();

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(300);

    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(60);

    public TimeSpan? IdleTimeout { get; init; }

    public bool SupportsParallelToolCalls { get; init; }

    public McpToolFilter Tools { get; init; } = new();

    public bool IsHttp => Url is not null;

    public void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Name);
        if (Url is null && string.IsNullOrWhiteSpace(Command))
        {
            throw new InvalidOperationException(
                $"MCP server '{Name}' requires command or url.");
        }

        if (Timeout <= TimeSpan.Zero || ConnectTimeout <= TimeSpan.Zero)
        {
            throw new InvalidOperationException(
                $"MCP server '{Name}' timeouts must be positive.");
        }

        if (IdleTimeout <= TimeSpan.Zero)
        {
            throw new InvalidOperationException(
                $"MCP server '{Name}' idle_timeout_seconds must be positive or omitted.");
        }

        if (OAuth is not null && Url is null)
        {
            throw new InvalidOperationException(
                $"MCP server '{Name}' OAuth requires an HTTP url.");
        }

        if (Tls is not null && Url is null)
        {
            throw new InvalidOperationException(
                $"MCP server '{Name}' TLS options require an HTTP url.");
        }

        if (OAuth is not null
            && (!OAuth.RedirectUri.IsAbsoluteUri
                || OAuth.RedirectUri.Scheme is not ("http" or "https")))
        {
            throw new InvalidOperationException(
                $"MCP server '{Name}' oauth.redirect_uri must be absolute HTTP(S).");
        }

        if (Sampling.MaxTokensCap <= 0 || Sampling.Timeout <= TimeSpan.Zero)
        {
            throw new InvalidOperationException(
                $"MCP server '{Name}' sampling limits must be positive.");
        }

        if (Elicitation.Timeout <= TimeSpan.Zero)
        {
            throw new InvalidOperationException(
                $"MCP server '{Name}' elicitation timeout must be positive.");
        }

        ValidateFile(Tls?.ClientCertificatePath, "client_cert");
        ValidateFile(Tls?.ClientKeyPath, "client_key");
        ValidateFile(Tls?.ServerCaCertificatePath, "server_ca_cert");
        foreach (var pair in Headers.Where(pair => IsSecretName(pair.Key)))
        {
            LLATIA.Trust.SecretRedactor.RememberKnownSecret(pair.Value);
        }
        foreach (var pair in Environment.Where(pair => IsSecretName(pair.Key)))
        {
            LLATIA.Trust.SecretRedactor.RememberKnownSecret(pair.Value);
        }
        LLATIA.Trust.SecretRedactor.RememberKnownSecret(OAuth?.ClientSecret);
        LLATIA.Trust.SecretRedactor.RememberKnownSecret(Tls?.ClientKeyPassword);
    }

    private static bool IsSecretName(string name)
        => name.Contains("authorization", StringComparison.OrdinalIgnoreCase)
           || name.Contains("api-key", StringComparison.OrdinalIgnoreCase)
           || name.Contains("api_key", StringComparison.OrdinalIgnoreCase)
           || name.Contains("token", StringComparison.OrdinalIgnoreCase)
           || name.Contains("secret", StringComparison.OrdinalIgnoreCase)
           || name.Contains("password", StringComparison.OrdinalIgnoreCase)
           || name.Contains("cookie", StringComparison.OrdinalIgnoreCase);

    private void ValidateFile(string? path, string option)
    {
        if (!string.IsNullOrWhiteSpace(path) && !File.Exists(path))
        {
            throw new FileNotFoundException(
                $"MCP server '{Name}' {option} was not found.",
                path);
        }
    }
}

public interface IMcpConfigurationSource
{
    Task<IReadOnlyList<McpServerConfiguration>> LoadAsync(
        CancellationToken cancellationToken = default);
}

public sealed record McpConfigurationLoadResult(
    IReadOnlyList<McpServerConfiguration> Servers,
    IReadOnlyDictionary<string, string> Errors);

public sealed class McpConfigurationLoader : IMcpConfigurationSource
{
    private readonly AgentHome _home;

    public McpConfigurationLoader(AgentHome home)
    {
        _home = home ?? throw new ArgumentNullException(nameof(home));
    }

    internal AgentHome Home => _home;

    public async Task<IReadOnlyList<McpServerConfiguration>> LoadAsync(
        CancellationToken cancellationToken = default)
        => (await LoadWithDiagnosticsAsync(cancellationToken).ConfigureAwait(false)).Servers;

    public async Task<McpConfigurationLoadResult> LoadWithDiagnosticsAsync(
        CancellationToken cancellationToken = default)
    {
        var snapshot = await AgentConfigSnapshot.LoadAsync(
            _home,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!TryMap(snapshot.Config, "mcp_servers", out var servers))
        {
            return new McpConfigurationLoadResult(
                Array.Empty<McpServerConfiguration>(),
                new Dictionary<string, string>(StringComparer.Ordinal));
        }

        var result = new List<McpServerConfiguration>();
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in servers.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (!TryMap(pair.Value, out var config))
            {
                errors[DiagnosticName(pair.Key)] =
                    "The server definition must be a mapping of MCP options.";
                continue;
            }

            try
            {
                var urlText = String(config, "url");
                Uri? url = null;
                if (!string.IsNullOrWhiteSpace(urlText)
                    && (!Uri.TryCreate(urlText, UriKind.Absolute, out url)
                        || url.Scheme is not ("http" or "https")))
                {
                    throw new FormatException(
                        $"MCP server '{pair.Key}' url must be absolute HTTP(S).");
                }

                var idleSeconds = Number(config, "idle_timeout_seconds", allowZero: true);
                var tools = TryMap(config, "tools", out var toolConfig)
                    ? toolConfig
                    : new Dictionary<string, object?>(StringComparer.Ordinal);
                var server = new McpServerConfiguration
                {
                    Name = pair.Key,
                    Enabled = Bool(config, "enabled", defaultValue: true),
                    Trust = ParseTrust(String(config, "trust")),
                    Lazy = Bool(config, "lazy", defaultValue: false),
                    Command = String(config, "command"),
                    Arguments = Strings(config, "args"),
                    Environment = StringMap(config, "env"),
                    Url = url,
                    Headers = StringMap(config, "headers"),
                    OAuth = ParseOAuth(pair.Key, config),
                    Tls = ParseTls(config),
                    Sampling = ParseSampling(config),
                    Elicitation = ParseElicitation(config),
                    Timeout = TimeSpan.FromSeconds(Number(config, "timeout") ?? 300),
                    ConnectTimeout = TimeSpan.FromSeconds(
                        Number(config, "connect_timeout") ?? 60),
                    IdleTimeout = idleSeconds is > 0
                        ? TimeSpan.FromSeconds(idleSeconds.Value)
                        : null,
                    SupportsParallelToolCalls = Bool(
                        config,
                        "supports_parallel_tool_calls",
                        defaultValue: false),
                    Tools = new McpToolFilter
                    {
                        IncludeConfigured = toolConfig.TryGetValue(
                            "include",
                            out var configuredInclude) && configuredInclude is not null,
                        Include = Strings(toolConfig, "include").ToHashSet(StringComparer.Ordinal),
                        Exclude = Strings(toolConfig, "exclude").ToHashSet(StringComparer.Ordinal),
                        Prompts = Bool(toolConfig, "prompts", defaultValue: true),
                        Resources = Bool(toolConfig, "resources", defaultValue: true),
                    },
                };
                var bundled = String(config, "llatia_bundled_runtime");
                if (server.Url is null && bundled is not null && McpCatalog.Get(bundled) is { BundledNodeModule: not null } entry)
                {
                    if (server.Arguments.Count == 0) throw new FormatException("A bundled MCP runtime requires its entry argument.");
                    var runtime = entry.CreateConfiguration(server.Enabled);
                    var environment = server.Environment.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
                    if (runtime.Environment.TryGetValue("ELECTRON_RUN_AS_NODE", out var nodeMode)) environment["ELECTRON_RUN_AS_NODE"] = nodeMode;
                    else environment.Remove("ELECTRON_RUN_AS_NODE");
                    server = server with
                    {
                        Command = runtime.Command,
                        Arguments = runtime.Arguments.Take(1).Concat(server.Arguments.Skip(1)).ToArray(),
                        Environment = environment,
                    };
                }
                server.Validate();
                result.Add(server);
            }
            catch (Exception exception) when (IsEntryValidationException(exception))
            {
                errors[DiagnosticName(pair.Key)] = SafeEntryValidationError(exception);
            }
        }

        return new McpConfigurationLoadResult(result, errors);
    }

    private static bool IsEntryValidationException(Exception exception)
        => exception is FormatException or InvalidOperationException or ArgumentException
            or IOException or UnauthorizedAccessException or NotSupportedException
            or OverflowException;

    private static string SafeEntryValidationError(Exception exception)
    {
        var message = exception switch
        {
            FileNotFoundException => "A referenced TLS file was not found.",
            UnauthorizedAccessException => "A referenced file could not be accessed.",
            IOException => "A referenced file could not be validated.",
            NotSupportedException or ArgumentException =>
                "The server definition contains an invalid name or path.",
            OverflowException => "A numeric option is outside the supported range.",
            _ => LLATIA.Trust.SecretRedactor.Redact(exception.Message).Trim(),
        };
        if (string.IsNullOrWhiteSpace(message))
        {
            return "The server definition is invalid.";
        }

        const int maximumLength = 500;
        return message.Length <= maximumLength
            ? message
            : string.Concat(message.AsSpan(0, maximumLength - 1), "…");
    }

    private static string DiagnosticName(string value)
    {
        var safe = LLATIA.Trust.SecretRedactor.Redact(value).Trim();
        if (safe.Length == 0)
        {
            return "invalid-entry";
        }

        const int maximumLength = 64;
        return safe.Length <= maximumLength
            ? safe
            : string.Concat(safe.AsSpan(0, maximumLength - 1), "…");
    }

    private static McpServerTrust ParseTrust(string? value)
        => string.Equals(value?.Trim(), "full", StringComparison.OrdinalIgnoreCase)
            ? McpServerTrust.Full
            : McpServerTrust.Untrusted;

    private McpOAuthConfiguration? ParseOAuth(
        string serverName,
        IReadOnlyDictionary<string, object?> config)
    {
        var auth = String(config, "auth");
        if (string.IsNullOrWhiteSpace(auth))
        {
            return null;
        }

        if (!auth.Equals("oauth", StringComparison.OrdinalIgnoreCase))
        {
            throw new FormatException(
                $"MCP server '{serverName}' auth must be 'oauth' when set.");
        }

        var options = TryMap(config, "oauth", out var oauth)
            ? oauth
            : new Dictionary<string, object?>(StringComparer.Ordinal);
        var redirect = new Uri("http://127.0.0.1:51131/oauth/callback");
        var redirectText = String(options, "redirect_uri");
        if (!string.IsNullOrWhiteSpace(redirectText)
            && (!Uri.TryCreate(redirectText, UriKind.Absolute, out redirect)
                || redirect.Scheme is not ("http" or "https")))
        {
            throw new FormatException(
                $"MCP server '{serverName}' oauth.redirect_uri must be absolute HTTP(S).");
        }

        return new McpOAuthConfiguration
        {
            TokenCachePath = Path.Combine(
                _home.Directory,
                "mcp-tokens",
                McpNames.Sanitize(serverName) + ".json"),
            RedirectUri = redirect,
            ClientId = String(options, "client_id"),
            ClientSecret = String(options, "client_secret"),
            Scopes = Strings(options, "scopes"),
            AdditionalAuthorizationParameters = StringMap(
                options,
                "additional_authorization_parameters"),
        };
    }

    private McpTlsConfiguration? ParseTls(IReadOnlyDictionary<string, object?> config)
    {
        config.TryGetValue("client_cert", out var rawCertificate);
        var certificateParts = rawCertificate is string text
            ? (string.IsNullOrWhiteSpace(text) ? Array.Empty<string>() : [text.Trim()])
            : OrderedStrings(rawCertificate);
        var certificate = certificateParts.ElementAtOrDefault(0);
        var key = String(config, "client_key") ?? certificateParts.ElementAtOrDefault(1);
        var password = String(config, "client_key_password")
            ?? certificateParts.ElementAtOrDefault(2);
        var serverCa = String(config, "server_ca_cert");
        if (certificate is null && key is null && serverCa is null)
        {
            return null;
        }

        if (certificate is null && key is not null)
        {
            throw new FormatException("MCP client_key requires client_cert.");
        }

        if (certificateParts.Count is > 3)
        {
            throw new FormatException("MCP client_cert list accepts [cert, key, password].");
        }

        return new McpTlsConfiguration
        {
            ClientCertificatePath = ResolvePath(certificate),
            ClientKeyPath = ResolvePath(key),
            ClientKeyPassword = password,
            ServerCaCertificatePath = ResolvePath(serverCa),
        };
    }

    private static McpSamplingConfiguration ParseSampling(
        IReadOnlyDictionary<string, object?> config)
    {
        var options = TryMap(config, "sampling", out var sampling)
            ? sampling
            : new Dictionary<string, object?>(StringComparer.Ordinal);
        return new McpSamplingConfiguration
        {
            Enabled = CapabilityEnabled(config, "sampling", options, defaultValue: true),
            Model = String(options, "model"),
            MaxTokensCap = checked((int)(Number(options, "max_tokens_cap") ?? 4_096)),
            Timeout = TimeSpan.FromSeconds(Number(options, "timeout") ?? 30),
        };
    }

    private static McpElicitationConfiguration ParseElicitation(
        IReadOnlyDictionary<string, object?> config)
    {
        var options = TryMap(config, "elicitation", out var elicitation)
            ? elicitation
            : new Dictionary<string, object?>(StringComparer.Ordinal);
        return new McpElicitationConfiguration
        {
            Enabled = CapabilityEnabled(config, "elicitation", options, defaultValue: true),
            Timeout = TimeSpan.FromSeconds(Number(options, "timeout") ?? 300),
        };
    }

    private static bool CapabilityEnabled(
        IReadOnlyDictionary<string, object?> config,
        string key,
        IReadOnlyDictionary<string, object?> options,
        bool defaultValue)
    {
        if (options.Count > 0 || TryMap(config, key, out _))
        {
            return Bool(options, "enabled", defaultValue);
        }

        if (!config.TryGetValue(key, out var value) || value is null)
        {
            return defaultValue;
        }

        return Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim().ToLowerInvariant()
            switch
            {
                "server" or "enabled" or "true" or "1" or "yes" or "on" => true,
                "disabled" or "false" or "0" or "no" or "off" => false,
                _ => defaultValue,
            };
    }

    private string? ResolvePath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var path = value.Trim();
        if (path is "~" || path.StartsWith("~/", StringComparison.Ordinal)
            || path.StartsWith("~\\", StringComparison.Ordinal))
        {
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            path = path.Length == 1
                ? profile
                : Path.Combine(profile, path[2..]);
        }

        return Path.GetFullPath(path, _home.Directory);
    }

    private static bool TryMap(
        IReadOnlyDictionary<string, object?> map,
        string key,
        out IReadOnlyDictionary<string, object?> result)
    {
        if (map.TryGetValue(key, out var value))
        {
            return TryMap(value, out result);
        }

        result = new Dictionary<string, object?>(StringComparer.Ordinal);
        return false;
    }

    private static bool TryMap(
        object? value,
        out IReadOnlyDictionary<string, object?> result)
    {
        if (value is IReadOnlyDictionary<string, object?> readOnly)
        {
            result = readOnly;
            return true;
        }

        if (value is IDictionary<string, object?> dictionary)
        {
            result = new Dictionary<string, object?>(dictionary, StringComparer.Ordinal);
            return true;
        }

        result = new Dictionary<string, object?>(StringComparer.Ordinal);
        return false;
    }

    private static string? String(IReadOnlyDictionary<string, object?> map, string key)
        => map.TryGetValue(key, out var value)
            ? Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim()
            : null;

    private static double? Number(
        IReadOnlyDictionary<string, object?> map,
        string key,
        bool allowZero = false)
    {
        if (!map.TryGetValue(key, out var value) || value is null)
        {
            return null;
        }

        if (!double.TryParse(
            Convert.ToString(value, CultureInfo.InvariantCulture),
            NumberStyles.Float,
            CultureInfo.InvariantCulture,
            out var number)
            || !double.IsFinite(number)
            || number < 0
            || (!allowZero && number == 0))
        {
            throw new FormatException(
                $"MCP option '{key}' must be {(allowZero ? "non-negative" : "positive")}.");
        }

        return number;
    }

    private static bool Bool(
        IReadOnlyDictionary<string, object?> map,
        string key,
        bool defaultValue)
    {
        if (!map.TryGetValue(key, out var value) || value is null)
        {
            return defaultValue;
        }

        if (value is bool boolean)
        {
            return boolean;
        }

        return Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim().ToLowerInvariant()
            switch
            {
                "true" or "1" or "yes" or "on" => true,
                "false" or "0" or "no" or "off" => false,
                _ => defaultValue,
            };
    }

    private static IReadOnlyList<string> Strings(
        IReadOnlyDictionary<string, object?> map,
        string key)
    {
        if (!map.TryGetValue(key, out var value) || value is null)
        {
            return Array.Empty<string>();
        }

        if (value is string text)
        {
            return string.IsNullOrWhiteSpace(text) ? Array.Empty<string>() : [text.Trim()];
        }

        if (value is IEnumerable enumerable)
        {
            return enumerable.Cast<object?>()
                .Select(item => Convert.ToString(item, CultureInfo.InvariantCulture))
                .Where(item => !string.IsNullOrWhiteSpace(item))
                .Select(item => item!.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToArray();
        }

        return Array.Empty<string>();
    }

    private static IReadOnlyList<string> OrderedStrings(object? value)
    {
        if (value is not IEnumerable enumerable || value is string)
        {
            return Array.Empty<string>();
        }

        return enumerable.Cast<object?>()
            .Select(item => Convert.ToString(item, CultureInfo.InvariantCulture))
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Select(item => item!.Trim())
            .ToArray();
    }

    private static IReadOnlyDictionary<string, string> StringMap(
        IReadOnlyDictionary<string, object?> map,
        string key)
    {
        if (!map.TryGetValue(key, out var value) || !TryMap(value, out var values))
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        return values
            .Where(pair => pair.Value is not null)
            .ToDictionary(
                pair => pair.Key,
                pair => Convert.ToString(pair.Value, CultureInfo.InvariantCulture) ?? string.Empty,
                StringComparer.OrdinalIgnoreCase);
    }
}

public static class McpEnvironmentPolicy
{
    private static readonly IReadOnlySet<string> SafePosix = new HashSet<string>(
        ["PATH", "HOME", "USER", "LANG", "LC_ALL", "TERM", "SHELL", "TMPDIR"],
        StringComparer.Ordinal);

    private static readonly IReadOnlySet<string> SafeWindows = new HashSet<string>(
        [
            "PATH", "HOME", "USER", "LANG", "LC_ALL", "TERM", "SHELL", "TMPDIR",
            "ALLUSERSPROFILE", "APPDATA", "COMMONPROGRAMFILES",
            "COMMONPROGRAMFILES(X86)", "COMMONPROGRAMW6432", "COMPUTERNAME",
            "COMSPEC", "HOMEDRIVE", "HOMEPATH", "LOCALAPPDATA",
            "NUMBER_OF_PROCESSORS", "OS", "PATHEXT", "PROCESSOR_ARCHITECTURE",
            "PROGRAMDATA", "PROGRAMFILES", "PROGRAMFILES(X86)", "PROGRAMW6432",
            "PUBLIC", "SYSTEMDRIVE", "SYSTEMROOT", "TEMP", "TMP", "USERDOMAIN",
            "USERNAME", "USERPROFILE", "WINDIR",
        ],
        StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyDictionary<string, string?> BuildSafeEnvironment(
        IReadOnlyDictionary<string, string>? configured = null,
        IReadOnlyDictionary<string, string?>? processEnvironment = null)
        => BuildSafeEnvironment(configured, processEnvironment, OperatingSystem.IsWindows());

    internal static IReadOnlyDictionary<string, string?> BuildSafeEnvironment(
        IReadOnlyDictionary<string, string>? configured,
        IReadOnlyDictionary<string, string?>? processEnvironment,
        bool isWindows)
    {
        var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (processEnvironment is null)
        {
            foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
            {
                if (entry.Key is string key && entry.Value is string value && IsSafe(key, isWindows))
                {
                    result[key] = value;
                }
            }
        }
        else
        {
            foreach (var pair in processEnvironment.Where(pair => pair.Value is not null))
            {
                if (IsSafe(pair.Key, isWindows))
                {
                    result[pair.Key] = pair.Value;
                }
            }
        }

        if (configured is not null)
        {
            foreach (var pair in configured)
            {
                result[pair.Key] = pair.Value;
            }
        }

        return result;
    }

    private static bool IsSafe(string key, bool isWindows)
        => isWindows
            ? SafeWindows.Contains(key)
              || key.StartsWith("XDG_", StringComparison.OrdinalIgnoreCase)
            : SafePosix.Contains(key)
              || key.StartsWith("XDG_", StringComparison.Ordinal);
}

public static class McpNames
{
    public const string Prefix = "mcp__";

    public static string Tool(string serverName, string toolName)
        => $"{Prefix}{Sanitize(serverName)}__{Sanitize(toolName)}";

    public static string Toolset(string serverName) => $"mcp-{serverName}";

    public static string Sanitize(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var characters = value
            .Select(character => char.IsAsciiLetterOrDigit(character) || character == '_'
                ? character
                : '_')
            .ToArray();
        return new string(characters);
    }
}
