using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Identity;

namespace LLATIA.Services.Agent;

public sealed record GatewayOAuthCookie(string Name, string Value, string Domain, string Path, bool HttpOnly, bool Secure, double? ExpirationDate);

public sealed record AgentGatewayAuthProvider(string Name, string DisplayName, bool SupportsPassword);

public sealed record AgentGatewayProbeResult(
    Uri BaseUri,
    bool Reachable,
    string AuthMode,
    IReadOnlyList<AgentGatewayAuthProvider> Providers,
    string Version,
    string Error);

public sealed record AgentGatewayConnectionProfile(
    string Mode,
    Uri? RemoteUri,
    string AuthMode,
    bool TokenIsSet,
    string TokenPreview,
    bool OAuthConnected);

public sealed class AgentGatewayConnectionService
{
    private static readonly HashSet<string> GatewayCookieNames = new(StringComparer.Ordinal)
    {
        "__Host-hermes_session_at", "__Secure-hermes_session_at", "hermes_session_at",
        "__Host-hermes_session_rt", "__Secure-hermes_session_rt", "hermes_session_rt",
    };

    private static readonly HashSet<string> GatewayAccessCookieNames = new(StringComparer.Ordinal)
    {
        "__Host-hermes_session_at", "__Secure-hermes_session_at", "hermes_session_at",
    };

    private readonly AppSettings _settings;
    private readonly ISecureTokenVault _tokenVault;
    private readonly ISecureTokenVault _cookieVault;
    private readonly SemaphoreSlim _secretGate = new(1, 1);
    private List<PersistedCookie>? _cookies;
    private bool _initialized;

    public AgentGatewayConnectionService(AppSettings settings, string? storageDirectory = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        var baseDirectory = storageDirectory ?? Path.Combine(
            BackendStoragePaths.ApplicationDirectory,
            "gateway");
        if ((OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()))
        {
            _tokenVault = new WindowsDpapiTokenVault(Path.Combine(baseDirectory, "remote-token.bin"));
            _cookieVault = new WindowsDpapiTokenVault(Path.Combine(baseDirectory, "oauth-cookies.bin"));
        }
        else
        {
            _tokenVault = new InMemoryTokenVault();
            _cookieVault = new InMemoryTokenVault();
        }
    }

    public event Func<AgentGatewayConnectionProfile, Task>? ConnectionApplied;

    public async Task<AgentGatewayConnectionProfile> GetProfileAsync(
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        var token = await ReadGatewayTokenAsync().ConfigureAwait(false) ?? string.Empty;
        Uri? remote = null;
        if (!string.IsNullOrWhiteSpace(_settings.AgentGatewayRemoteUrl))
        {
            _ = Uri.TryCreate(_settings.AgentGatewayRemoteUrl, UriKind.Absolute, out remote);
        }

        var oauthConnected = remote is not null
            && await HasLiveCookieAsync(remote, GatewayCookieNames, cancellationToken).ConfigureAwait(false);
        return new AgentGatewayConnectionProfile(
            _settings.AgentGatewayMode,
            remote,
            _settings.AgentGatewayAuthMode,
            token.Length > 0,
            TokenPreview(token),
            oauthConnected);
    }

    public async Task<AgentGatewayProbeResult> ProbeAsync(
        string rawUrl,
        CancellationToken cancellationToken = default)
    {
        Uri baseUri;
        try
        {
            baseUri = NormalizeBaseUri(rawUrl);
        }
        catch (Exception exception)
        {
            return new AgentGatewayProbeResult(
                new Uri("http://localhost"), false, "unknown", [], string.Empty, exception.Message);
        }

        try
        {
            using var client = CreatePublicClient(TimeSpan.FromSeconds(8));
            using var status = await client.GetAsync(Endpoint(baseUri, "/api/status"), cancellationToken)
                .ConfigureAwait(false);
            status.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await status.Content.ReadAsStreamAsync(cancellationToken)
                .ConfigureAwait(false));
            var root = document.RootElement;
            var authMode = ReadBoolean(root, "auth_required") ? "oauth" : "token";
            var version = ReadString(root, "version");
            IReadOnlyList<AgentGatewayAuthProvider> providers = [];
            if (authMode == "oauth")
            {
                providers = await ReadAuthProvidersAsync(client, baseUri, cancellationToken).ConfigureAwait(false);
            }

            return new AgentGatewayProbeResult(baseUri, true, authMode, providers, version, string.Empty);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new AgentGatewayProbeResult(
                baseUri, false, "unknown", [], string.Empty, SafeNetworkMessage(exception));
        }
    }

    public async Task<bool> ImportGatewayLoginAsync(string rawUrl, IReadOnlyList<GatewayOAuthCookie> cookies, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        var uri = NormalizeBaseUri(rawUrl);
        if (uri.Scheme != "https" && !uri.IsLoopback)
            throw new ArgumentException("OAuth requires HTTPS or a loopback gateway.");
        var accepted = new List<Cookie>();
        foreach (var item in cookies)
        {
            if (!GatewayCookieNames.Contains(item.Name) || string.IsNullOrEmpty(item.Value) || item.Value.Length > 32_768)
                continue;
            var domain = item.Domain.TrimStart('.');
            if (!uri.Host.Equals(domain, StringComparison.OrdinalIgnoreCase)
                && !uri.Host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase)) continue;
            var cookie = new Cookie(item.Name, item.Value, item.Path, item.Domain)
            {
                HttpOnly = item.HttpOnly,
                Secure = item.Secure,
            };
            if (item.ExpirationDate is double expires)
                cookie.Expires = DateTimeOffset.FromUnixTimeSeconds((long)expires).UtcDateTime;
            if (!cookie.Expired)
            {
                LLATIA.Trust.SecretRedactor.RememberKnownSecret(item.Value);
                accepted.Add(cookie);
            }
        }
        if (!accepted.Any(cookie => GatewayAccessCookieNames.Contains(cookie.Name))) return false;
        await MergeCookiesAsync(accepted, cancellationToken).ConfigureAwait(false);
        return await HasLiveCookieAsync(uri, GatewayCookieNames, cancellationToken).ConfigureAwait(false);
    }

    public async Task SignOutGatewayAsync(string rawUrl, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await RemoveCookiesAsync(NormalizeBaseUri(rawUrl), GatewayCookieNames, cancellationToken).ConfigureAwait(false);
    }

    public async Task<AgentGatewayConnectionProfile> SaveAndApplyAsync(
        string mode,
        string? remoteUrl,
        string authMode,
        string? token,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        var normalizedMode = mode is "remote" or "cloud" ? "remote" : "local";
        Uri? uri = null;
        if (normalizedMode != "local")
        {
            uri = NormalizeBaseUri(remoteUrl ?? string.Empty);
        }

        var normalizedAuth = authMode == "oauth" ? "oauth" : "token";
        if (!string.IsNullOrWhiteSpace(token))
        {
            var trimmedToken = token.Trim();
            LLATIA.Trust.SecretRedactor.RememberKnownSecret(trimmedToken);
            await _tokenVault.SaveTokenAsync(trimmedToken).ConfigureAwait(false);
        }

        if (normalizedMode != "local" && normalizedAuth == "token"
            && string.IsNullOrEmpty(await ReadGatewayTokenAsync().ConfigureAwait(false)))
        {
            throw new InvalidOperationException("A remote gateway session token is required.");
        }

        if (normalizedMode != "local" && normalizedAuth == "oauth"
            && !await HasLiveCookieAsync(uri!, GatewayCookieNames, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("Sign in to the remote gateway before applying this connection.");
        }

        _settings.AgentGatewayMode = normalizedMode;
        _settings.AgentGatewayRemoteUrl = uri?.ToString().TrimEnd('/') ?? string.Empty;
        _settings.AgentGatewayAuthMode = normalizedAuth;
        _settings.AgentGatewayToken = string.Empty;

        var profile = await GetProfileAsync(cancellationToken).ConfigureAwait(false);
        if (ConnectionApplied is { } handlers)
        {
            foreach (var handler in handlers.GetInvocationList().Cast<Func<AgentGatewayConnectionProfile, Task>>())
            {
                await handler(profile).ConfigureAwait(false);
            }
        }

        return profile;
    }

    public async Task ClearSavedTokenAsync()
    {
        await _tokenVault.ClearTokenAsync().ConfigureAwait(false);
        _settings.AgentGatewayToken = string.Empty;
    }

    public async Task<(Uri BaseUri, string AuthMode, string? Token, Uri WebSocketUri)> ResolveConnectionAsync(
        CancellationToken cancellationToken = default)
    {
        var profile = await GetProfileAsync(cancellationToken).ConfigureAwait(false);
        if (profile.Mode == "local" || profile.RemoteUri is null)
        {
            throw new InvalidOperationException("The active Agent gateway is local.");
        }

        var token = profile.AuthMode == "token"
            ? await ReadGatewayTokenAsync().ConfigureAwait(false)
            : null;
        var ws = profile.AuthMode == "oauth"
            ? BuildWebSocketUri(profile.RemoteUri, "ticket", await MintWebSocketTicketAsync(profile.RemoteUri, cancellationToken).ConfigureAwait(false))
            : BuildWebSocketUri(profile.RemoteUri, "token", token ?? throw new InvalidOperationException("The remote gateway token is missing."));
        return (profile.RemoteUri, profile.AuthMode, token, ws);
    }

    public async Task<(bool Ok, string Version, string Message)> TestConnectionAsync(
        string rawUrl,
        string authMode,
        string? tokenDraft,
        CancellationToken cancellationToken = default)
    {
        var probe = await ProbeAsync(rawUrl, cancellationToken).ConfigureAwait(false);
        if (!probe.Reachable)
        {
            return (false, string.Empty, probe.Error);
        }

        var effectiveAuth = probe.AuthMode == "unknown" ? authMode : probe.AuthMode;
        string value;
        string kind;
        if (effectiveAuth == "oauth")
        {
            value = await MintWebSocketTicketAsync(probe.BaseUri, cancellationToken).ConfigureAwait(false);
            kind = "ticket";
        }
        else
        {
            value = string.IsNullOrWhiteSpace(tokenDraft)
                ? await ReadGatewayTokenAsync().ConfigureAwait(false) ?? string.Empty
                : tokenDraft.Trim();
            if (value.Length == 0)
            {
                return (false, probe.Version, "Enter a session token before testing this gateway.");
            }
            kind = "token";
        }

        try
        {
            using var socket = new ClientWebSocket();
            await socket.ConnectAsync(BuildWebSocketUri(probe.BaseUri, kind, value), cancellationToken)
                .ConfigureAwait(false);
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "connection test", cancellationToken)
                .ConfigureAwait(false);
            return (true, probe.Version, $"Connected to {probe.BaseUri} over HTTP and WebSocket.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return (false, probe.Version, $"HTTP reached the gateway, but /api/ws failed: {SafeNetworkMessage(exception)}");
        }
    }

    internal Task<HttpResponseMessage> SendGatewayAsync(
        HttpMethod method,
        Uri uri,
        object? body,
        string? connectionToken,
        CancellationToken cancellationToken = default)
        => SendAuthenticatedAsync(method, uri, connectionToken, body, cancellationToken, allowRedirects: false);

    private async Task<string?> ReadGatewayTokenAsync()
    {
        var token = await _tokenVault.ReadTokenAsync().ConfigureAwait(false);
        LLATIA.Trust.SecretRedactor.RememberKnownSecret(token);
        return token;
    }

    private async Task InitializeAsync(CancellationToken cancellationToken)
    {
        if (_initialized)
        {
            return;
        }

        await _secretGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(_settings.AgentGatewayToken))
            {
                if (string.IsNullOrEmpty(await ReadGatewayTokenAsync().ConfigureAwait(false)))
                    await _tokenVault.SaveTokenAsync(_settings.AgentGatewayToken.Trim()).ConfigureAwait(false);
                _settings.AgentGatewayToken = string.Empty;
            }

            var serialized = await _cookieVault.ReadTokenAsync().ConfigureAwait(false);
            try
            {
                _cookies = string.IsNullOrWhiteSpace(serialized)
                    ? []
                    : JsonSerializer.Deserialize<List<PersistedCookie>>(serialized) ?? [];
            }
            catch (JsonException)
            {
                _cookies = [];
            }

            _cookies.RemoveAll(cookie => !GatewayCookieNames.Contains(cookie.Name));
            RemoveExpiredCookies();
            _initialized = true;
        }
        finally
        {
            _secretGate.Release();
        }
    }

    private async Task<string> MintWebSocketTicketAsync(Uri baseUri, CancellationToken cancellationToken)
    {
        using var response = await SendAuthenticatedAsync(
            HttpMethod.Post,
            Endpoint(baseUri, "/api/auth/ws-ticket"),
            token: null,
            body: new { },
            cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false));
        var ticket = ReadString(document.RootElement, "ticket");
        if (ticket.Length == 0)
        {
            throw new InvalidOperationException("The gateway did not return a WebSocket ticket. Sign in again.");
        }
        return ticket;
    }

    private async Task<HttpResponseMessage> SendAuthenticatedAsync(
        HttpMethod method,
        Uri uri,
        string? token,
        object? body,
        CancellationToken cancellationToken,
        bool allowRedirects = true)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        var container = await BuildCookieContainerAsync(cancellationToken).ConfigureAwait(false);
        var handler = new HttpClientHandler
        {
            CookieContainer = container,
            UseCookies = true,
            AllowAutoRedirect = allowRedirects && string.IsNullOrWhiteSpace(token),
        };
        var client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(30),
        };
        using var request = new HttpRequestMessage(method, uri);
        if (!string.IsNullOrWhiteSpace(token))
        {
            request.Headers.TryAddWithoutValidation("X-Hermes-Session-Token", token);
            request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");
        }
        if (body is not null)
        {
            request.Content = new StringContent(
                JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        }

        try
        {
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            await MergeContainerCookiesAsync(container, cancellationToken).ConfigureAwait(false);
            return new OwnedHttpResponseMessage(response, client);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private async Task<IReadOnlyList<AgentGatewayAuthProvider>> ReadAuthProvidersAsync(
        HttpClient client,
        Uri baseUri,
        CancellationToken cancellationToken)
    {
        try
        {
            using var response = await client.GetAsync(Endpoint(baseUri, "/api/auth/providers"), cancellationToken)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancellationToken)
                .ConfigureAwait(false));
            if (!document.RootElement.TryGetProperty("providers", out var providers)
                || providers.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            return providers.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.Object && ReadString(item, "name").Length > 0)
                .Select(item => new AgentGatewayAuthProvider(
                    ReadString(item, "name"),
                    ReadString(item, "display_name") is { Length: > 0 } display ? display : ReadString(item, "name"),
                    ReadBoolean(item, "supports_password")))
                .ToArray();
        }
        catch
        {
            return [];
        }
    }

    private async Task<IReadOnlyList<Cookie>> ReadStoredCookiesAsync(CancellationToken cancellationToken)
    {
        await _secretGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RemoveExpiredCookies();
            return (_cookies ?? []).Select(ToCookie).ToArray();
        }
        finally
        {
            _secretGate.Release();
        }
    }

    private async Task<bool> HasLiveCookieAsync(
        Uri uri,
        IReadOnlySet<string> names,
        CancellationToken cancellationToken)
    {
        await _secretGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RemoveExpiredCookies();
            return (_cookies ?? []).Any(cookie => names.Contains(cookie.Name) && CookieMatches(cookie, uri));
        }
        finally
        {
            _secretGate.Release();
        }
    }

    private async Task<CookieContainer> BuildCookieContainerAsync(CancellationToken cancellationToken)
    {
        var container = new CookieContainer();
        foreach (var cookie in await ReadStoredCookiesAsync(cancellationToken).ConfigureAwait(false))
        {
            try { container.Add(cookie); } catch (CookieException) { }
        }
        return container;
    }

    private async Task MergeContainerCookiesAsync(CookieContainer container, CancellationToken cancellationToken)
        => await MergeCookiesAsync(container.GetAllCookies().Cast<Cookie>(), cancellationToken).ConfigureAwait(false);

    private async Task MergeCookiesAsync(IEnumerable<Cookie> cookies, CancellationToken cancellationToken)
    {
        await _secretGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _cookies ??= [];
            foreach (var cookie in cookies.Where(cookie =>
                         GatewayCookieNames.Contains(cookie.Name)))
            {
                _cookies.RemoveAll(existing =>
                    existing.Name == cookie.Name
                    && string.Equals(existing.Domain, cookie.Domain, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(existing.Path, cookie.Path, StringComparison.Ordinal));
                if (!cookie.Expired && !string.IsNullOrEmpty(cookie.Value))
                {
                    _cookies.Add(FromCookie(cookie));
                }
            }
            RemoveExpiredCookies();
            await PersistCookiesUnsafeAsync().ConfigureAwait(false);
        }
        finally
        {
            _secretGate.Release();
        }
    }

    private async Task RemoveCookiesAsync(
        Uri uri,
        IReadOnlySet<string> names,
        CancellationToken cancellationToken)
    {
        await _secretGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _cookies ??= [];
            _cookies.RemoveAll(cookie => names.Contains(cookie.Name) && CookieMatches(cookie, uri));
            await PersistCookiesUnsafeAsync().ConfigureAwait(false);
        }
        finally
        {
            _secretGate.Release();
        }
    }

    private void RemoveExpiredCookies()
    {
        var now = DateTimeOffset.UtcNow;
        _cookies?.RemoveAll(cookie => cookie.ExpiresUtc is not null && cookie.ExpiresUtc <= now);
    }

    private Task PersistCookiesUnsafeAsync() => _cookieVault.SaveTokenAsync(JsonSerializer.Serialize(_cookies ?? []));

    public static Uri NormalizeBaseUri(string rawUrl)
    {
        if (!Uri.TryCreate(rawUrl?.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https"))
        {
            throw new ArgumentException("Remote gateway URL must be an absolute http:// or https:// URL.", nameof(rawUrl));
        }
        var builder = new UriBuilder(uri) { Query = string.Empty, Fragment = string.Empty };
        builder.Path = builder.Path.TrimEnd('/');
        return new Uri(builder.Uri.ToString().TrimEnd('/'));
    }

    public static Uri Endpoint(Uri baseUri, string path)
        => new(baseUri.ToString().TrimEnd('/') + "/" + path.TrimStart('/'));

    private static Uri BuildWebSocketUri(Uri baseUri, string parameter, string value)
    {
        var builder = new UriBuilder(baseUri)
        {
            Scheme = baseUri.Scheme == "https" ? "wss" : "ws",
            Port = baseUri.IsDefaultPort ? -1 : baseUri.Port,
            Path = baseUri.AbsolutePath.TrimEnd('/') + "/api/ws",
            Query = $"{parameter}={Uri.EscapeDataString(value)}",
        };
        return builder.Uri;
    }

    private static HttpClient CreatePublicClient(TimeSpan timeout) => new(new HttpClientHandler
    {
        AllowAutoRedirect = true,
        UseCookies = false,
    }) { Timeout = timeout };

    private static string TokenPreview(string value) => value.Length switch
    {
        0 => string.Empty,
        <= 8 => "set",
        _ => "…" + value[^6..],
    };

    private static string ReadString(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(name, out var value)) return string.Empty;
        return value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : value.ToString();
    }

    private static bool ReadBoolean(JsonElement root, string name)
        => root.ValueKind == JsonValueKind.Object
           && root.TryGetProperty(name, out var value)
           && value.ValueKind is JsonValueKind.True;

    private static string SafeNetworkMessage(Exception exception) => exception switch
    {
        HttpRequestException http when !string.IsNullOrWhiteSpace(http.Message) => http.Message,
        WebSocketException socket when !string.IsNullOrWhiteSpace(socket.Message) => socket.Message,
        _ => exception.Message,
    };

    private static bool CookieMatches(PersistedCookie cookie, Uri uri)
    {
        var domain = cookie.Domain.TrimStart('.');
        return (uri.Host.Equals(domain, StringComparison.OrdinalIgnoreCase)
                || uri.Host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase))
               && (!cookie.Secure || uri.Scheme == "https")
               && (cookie.ExpiresUtc is null || cookie.ExpiresUtc > DateTimeOffset.UtcNow);
    }

    private static PersistedCookie FromCookie(Cookie cookie) => new(
        cookie.Name,
        cookie.Value,
        cookie.Domain,
        string.IsNullOrEmpty(cookie.Path) ? "/" : cookie.Path,
        cookie.Expires == DateTime.MinValue ? null : new DateTimeOffset(cookie.Expires.ToUniversalTime()),
        cookie.Secure,
        cookie.HttpOnly);

    private static Cookie ToCookie(PersistedCookie cookie)
    {
        var value = new Cookie(cookie.Name, cookie.Value, cookie.Path, cookie.Domain)
        {
            Secure = cookie.Secure,
            HttpOnly = cookie.HttpOnly,
        };
        if (cookie.ExpiresUtc is not null) value.Expires = cookie.ExpiresUtc.Value.UtcDateTime;
        return value;
    }

    private sealed record PersistedCookie(
        string Name,
        string Value,
        string Domain,
        string Path,
        DateTimeOffset? ExpiresUtc,
        bool Secure,
        bool HttpOnly);

    private sealed class OwnedHttpResponseMessage : HttpResponseMessage
    {
        private readonly HttpClient _owner;

        public OwnedHttpResponseMessage(HttpResponseMessage source, HttpClient owner)
            : base(source.StatusCode)
        {
            _owner = owner;
            Content = source.Content;
            ReasonPhrase = source.ReasonPhrase;
            RequestMessage = source.RequestMessage;
            Version = source.Version;
            foreach (var header in source.Headers) Headers.TryAddWithoutValidation(header.Key, header.Value);
            source.Content = null;
            source.Dispose();
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing) _owner.Dispose();
        }
    }
}
