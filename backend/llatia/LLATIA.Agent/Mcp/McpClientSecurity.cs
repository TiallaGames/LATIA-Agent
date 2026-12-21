
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using LLATIA.Agent.Network;
using System.Text;
using System.Text.Json;
using LLATIA.Agent.Config;
using LLATIA.Agent.Engine;
using ModelContextProtocol;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace LLATIA.Agent.Mcp;

public sealed record McpSamplingInvocation(
    string ServerName,
    ToolExecutionContext ExecutionContext,
    McpSamplingConfiguration Configuration);

public sealed record McpElicitationInvocation(
    string ServerName,
    ToolExecutionContext ExecutionContext,
    McpElicitationConfiguration Configuration);

public interface IMcpClientInteractionHandler
{
    Task<string?> AuthorizeAsync(
        string serverName,
        Uri authorizationUri,
        Uri redirectUri,
        CancellationToken cancellationToken);

    ValueTask<CreateMessageResult> SampleAsync(
        McpSamplingInvocation invocation,
        CreateMessageRequestParams request,
        CancellationToken cancellationToken);

    ValueTask<ElicitResult> ElicitAsync(
        McpElicitationInvocation invocation,
        ElicitRequestParams request,
        CancellationToken cancellationToken);
}

public sealed class DefaultMcpClientInteractionHandler : IMcpClientInteractionHandler
{
    public static DefaultMcpClientInteractionHandler Instance { get; } = new();

    private DefaultMcpClientInteractionHandler()
    {
    }

    public Task<string?> AuthorizeAsync(
        string serverName,
        Uri authorizationUri,
        Uri redirectUri,
        CancellationToken cancellationToken)
        => McpLoopbackOAuth.AuthorizeAsync(
            serverName,
            authorizationUri,
            redirectUri,
            cancellationToken);

    public ValueTask<CreateMessageResult> SampleAsync(
        McpSamplingInvocation invocation,
        CreateMessageRequestParams request,
        CancellationToken cancellationToken)
        => ValueTask.FromException<CreateMessageResult>(new McpException(
            $"MCP sampling for '{invocation.ServerName}' has no model bridge."));

    public ValueTask<ElicitResult> ElicitAsync(
        McpElicitationInvocation invocation,
        ElicitRequestParams request,
        CancellationToken cancellationToken)
        => ValueTask.FromException<ElicitResult>(new McpException(
            $"MCP elicitation for '{invocation.ServerName}' has no user interaction bridge."));
}

public sealed class McpFileTokenCache : ITokenCache
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
    };

    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public McpFileTokenCache(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = System.IO.Path.GetFullPath(path);
    }

    public string Path => _path;

    public async ValueTask StoreTokensAsync(
        TokenContainer tokens,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var json = JsonSerializer.Serialize(tokens, JsonOptions) + Environment.NewLine;
            RememberTokenValues(json);
            await AtomicFile.WriteTextAsync(_path, json, cancellationToken).ConfigureAwait(false);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(
                    _path,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask<TokenContainer?> GetTokensAsync(
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_path))
            {
                return null;
            }

            try
            {
                await using var stream = new FileStream(
                    _path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    4096,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                return await JsonSerializer.DeserializeAsync<TokenContainer>(
                    stream,
                    JsonOptions,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is JsonException or IOException)
            {
                return null;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static void RememberTokenValues(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            Visit(document.RootElement, string.Empty);
        }
        catch (JsonException)
        {
        }

        static void Visit(JsonElement element, string propertyName)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in element.EnumerateObject())
                {
                    Visit(property.Value, property.Name);
                }
                return;
            }
            if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in element.EnumerateArray())
                {
                    Visit(item, propertyName);
                }
                return;
            }
            if (element.ValueKind == JsonValueKind.String
                && (propertyName.Contains("token", StringComparison.OrdinalIgnoreCase)
                    || propertyName.Contains("secret", StringComparison.OrdinalIgnoreCase)))
            {
                LLATIA.Trust.SecretRedactor.RememberKnownSecret(element.GetString());
            }
        }
    }
}

internal static class McpOAuthConnectionCoordinator
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    public static async ValueTask<IDisposable?> AcquireAsync(
        McpOAuthConfiguration? configuration,
        CancellationToken cancellationToken)
    {
        if (configuration is null)
        {
            return null;
        }

        var key = System.IO.Path.GetFullPath(configuration.TokenCachePath);
        var gate = Gates.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new Lease(gate);
    }

    private sealed class Lease(SemaphoreSlim gate) : IDisposable
    {
        private SemaphoreSlim? _gate = gate;

        public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release();
    }
}

internal sealed class McpOAuthCallbackException(string message, Exception? innerException = null)
    : InvalidOperationException(message, innerException);

internal static class McpHttpTransportFactory
{
    public static IClientTransport Create(
        McpServerConfiguration configuration,
        IMcpClientInteractionHandler interactions,
        IBrokeredHttpClientFactory? httpClientFactory)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(interactions);
        if (httpClientFactory is null)
        {
            throw new InvalidOperationException(
                "MCP HTTP transport is disabled because no network policy client is available.");
        }
        var options = CreateOptions(configuration, interactions);
        var httpClient = httpClientFactory.CreateClient(
            new NetworkClientDescriptor
            {
                Purpose = NetworkPurpose.McpHttp,
                ToolName = $"mcp:{configuration.Name}",
                DataClassification = NetworkDataClassification.Credential,
                MaximumUploadBytes = 8L * 1024 * 1024,
                MaximumDownloadBytes = 32L * 1024 * 1024,
                AcceptedMimeTypes =
                [
                    "application/json", "text/event-stream", "application/x-ndjson", "text/plain",
                ],
            },
            configuration.Tls is null
                ? null
                : handler => ConfigureTls(handler, configuration.Tls));
        return new HttpClientTransport(options, httpClient, loggerFactory: null, ownsHttpClient: true);
    }

    private static void ConfigureTls(SocketsHttpHandler handler, McpTlsConfiguration tls)
    {
        ArgumentNullException.ThrowIfNull(tls);
        handler.SslOptions.ClientCertificates ??= new X509CertificateCollection();
        if (tls.HasClientCertificate)
        {
            handler.SslOptions.ClientCertificates.Add(LoadClientCertificate(tls));
        }

        if (!string.IsNullOrWhiteSpace(tls.ServerCaCertificatePath))
        {
            var root = X509CertificateLoader.LoadCertificateFromFile(
                tls.ServerCaCertificatePath);
            handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
            {
                if (certificate is null
                    || (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != SslPolicyErrors.None)
                {
                    return false;
                }

                using var chain = new X509Chain();
                chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.CustomTrustStore.Add(root);
                return chain.Build(new X509Certificate2(certificate));
            };
        }

    }

    private static HttpClientTransportOptions CreateOptions(
        McpServerConfiguration configuration,
        IMcpClientInteractionHandler interactions)
    {
        var options = new HttpClientTransportOptions
        {
            Name = configuration.Name,
            Endpoint = configuration.Url!,
            TransportMode = HttpTransportMode.AutoDetect,
            ConnectionTimeout = configuration.ConnectTimeout,
            AdditionalHeaders = new Dictionary<string, string>(
                configuration.Headers,
                StringComparer.OrdinalIgnoreCase),
        };
        if (configuration.OAuth is { } oauth)
        {
            options.OAuth = new ClientOAuthOptions
            {
                RedirectUri = oauth.RedirectUri,
                ClientId = oauth.ClientId,
                ClientSecret = oauth.ClientSecret,
                Scopes = oauth.Scopes,
                AdditionalAuthorizationParameters = new Dictionary<string, string>(
                    oauth.AdditionalAuthorizationParameters,
                    StringComparer.Ordinal),
                TokenCache = new McpFileTokenCache(oauth.TokenCachePath),
                AuthorizationRedirectDelegate = (authorizationUri, redirectUri, cancellationToken) =>
                    interactions.AuthorizeAsync(
                        configuration.Name,
                        authorizationUri,
                        redirectUri,
                        cancellationToken),
            };
        }

        return options;
    }

    private static X509Certificate2 LoadClientCertificate(McpTlsConfiguration tls)
    {
        var certificatePath = tls.ClientCertificatePath!;
        var extension = System.IO.Path.GetExtension(certificatePath);
        if (tls.ClientKeyPath is null
            && (extension.Equals(".pfx", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".p12", StringComparison.OrdinalIgnoreCase)))
        {
            return X509CertificateLoader.LoadPkcs12FromFile(
                certificatePath,
                tls.ClientKeyPassword,
                PrivateKeyStorageFlags());
        }

        using var pem = string.IsNullOrEmpty(tls.ClientKeyPassword)
            ? X509Certificate2.CreateFromPemFile(
                certificatePath,
                tls.ClientKeyPath ?? certificatePath)
            : X509Certificate2.CreateFromEncryptedPemFile(
                certificatePath,
                tls.ClientKeyPassword,
                tls.ClientKeyPath ?? certificatePath);
        return X509CertificateLoader.LoadPkcs12(
            pem.Export(X509ContentType.Pkcs12),
            password: null,
            PrivateKeyStorageFlags());
    }

    private static X509KeyStorageFlags PrivateKeyStorageFlags()
        => OperatingSystem.IsWindows()
            ? X509KeyStorageFlags.UserKeySet
            : X509KeyStorageFlags.EphemeralKeySet;
}

internal static class McpLoopbackOAuth
{
    public static async Task<string?> AuthorizeAsync(
        string serverName,
        Uri authorizationUri,
        Uri redirectUri,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverName);
        ArgumentNullException.ThrowIfNull(authorizationUri);
        ArgumentNullException.ThrowIfNull(redirectUri);
        if (redirectUri.Scheme != Uri.UriSchemeHttp || !redirectUri.IsLoopback || redirectUri.Port <= 0)
        {
            throw new McpException(
                $"MCP OAuth for '{serverName}' requires a loopback HTTP redirect_uri.");
        }

        var expectedState = Query(authorizationUri).GetValueOrDefault("state");
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://{redirectUri.Host}:{redirectUri.Port}/");
        try
        {
            listener.Start();
        }
        catch (HttpListenerException exception)
        {
            throw new McpOAuthCallbackException(
                $"MCP OAuth for '{serverName}' cannot bind callback " +
                $"{redirectUri.Host}:{redirectUri.Port}; the address is already in use or unavailable.",
                exception);
        }
        try
        {
            Process.Start(new ProcessStartInfo(authorizationUri.AbsoluteUri)
            {
                UseShellExecute = true,
            });
            while (true)
            {
                var context = await listener.GetContextAsync()
                    .WaitAsync(cancellationToken).ConfigureAwait(false);
                var callback = context.Request.Url;
                var values = callback is null
                    ? new Dictionary<string, string>(StringComparer.Ordinal)
                    : Query(callback);
                var validPath = callback is not null && string.Equals(
                    callback.AbsolutePath.TrimEnd('/'),
                    redirectUri.AbsolutePath.TrimEnd('/'),
                    StringComparison.Ordinal);
                var validState = string.IsNullOrEmpty(expectedState)
                    || string.Equals(
                        expectedState,
                        values.GetValueOrDefault("state"),
                        StringComparison.Ordinal);
                if (!validPath || !validState)
                {
                    await RespondAsync(context.Response, 400, "OAuth callback rejected.")
                        .ConfigureAwait(false);
                    continue;
                }

                if (values.TryGetValue("error", out var error))
                {
                    await RespondAsync(context.Response, 400, "Authorization was not completed.")
                        .ConfigureAwait(false);
                    throw new McpException(
                        $"MCP OAuth for '{serverName}' failed ({error}).");
                }

                if (!values.TryGetValue("code", out var code) || string.IsNullOrWhiteSpace(code))
                {
                    await RespondAsync(context.Response, 400, "Authorization code is missing.")
                        .ConfigureAwait(false);
                    continue;
                }

                await RespondAsync(context.Response, 200, "Authorization complete. You may close this window.")
                    .ConfigureAwait(false);
                return code;
            }
        }
        finally
        {
            listener.Stop();
        }
    }

    private static Dictionary<string, string> Query(Uri uri)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pieces = pair.Split('=', 2);
            var key = Decode(pieces[0]);
            if (!string.IsNullOrEmpty(key))
            {
                result[key] = pieces.Length == 2 ? Decode(pieces[1]) : string.Empty;
            }
        }

        return result;
    }

    private static string Decode(string value)
        => Uri.UnescapeDataString(value.Replace('+', ' '));

    private static async Task RespondAsync(HttpListenerResponse response, int status, string message)
    {
        var body = Encoding.UTF8.GetBytes(
            $"<!doctype html><meta charset=\"utf-8\"><title>LLATIA MCP OAuth</title><p>{WebUtility.HtmlEncode(message)}</p>");
        response.StatusCode = status;
        response.ContentType = "text/html; charset=utf-8";
        response.ContentLength64 = body.Length;
        await response.OutputStream.WriteAsync(body).ConfigureAwait(false);
        response.Close();
    }
}
