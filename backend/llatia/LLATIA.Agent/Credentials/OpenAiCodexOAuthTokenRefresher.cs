using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLATIA.Agent.Config;
using LLATIA.Agent.Providers;

namespace LLATIA.Agent.Credentials;

public sealed class OpenAiCodexOAuthTokenRefresher
{
    public const string ProviderId = "openai-codex";
    public const string ClientId = "app_EMoamEEZ73f0CkXaXp7hrann";

    private static readonly Uri DefaultTokenEndpoint =
        new("https://auth.openai.com/oauth/token");
    private static readonly TimeSpan ProactiveRefreshWindow = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan OpaqueTokenRefreshInterval = TimeSpan.FromDays(8);

    private readonly AuthJsonStore _authStore;
    private readonly HttpClient _httpClient;
    private readonly Uri _tokenEndpoint;
    private readonly string _clientId;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);

    public OpenAiCodexOAuthTokenRefresher(
        AuthJsonStore authStore,
        HttpClient httpClient)
        : this(authStore, httpClient, DefaultTokenEndpoint, ClientId, TimeProvider.System)
    {
    }

    internal OpenAiCodexOAuthTokenRefresher(
        AuthJsonStore authStore,
        HttpClient httpClient,
        Uri tokenEndpoint,
        string clientId,
        TimeProvider timeProvider)
    {
        _authStore = authStore ?? throw new ArgumentNullException(nameof(authStore));
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _tokenEndpoint = tokenEndpoint ?? throw new ArgumentNullException(nameof(tokenEndpoint));
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        _clientId = clientId;
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    public async ValueTask EnsureFreshAsync(
        string providerScope,
        CancellationToken cancellationToken = default)
    {
        if (!IsManagedProvider(providerScope))
        {
            return;
        }

        var state = await ReadStateAsync(cancellationToken).ConfigureAwait(false);
        if (state is null || !NeedsProactiveRefresh(state, UtcNow()))
        {
            return;
        }

        if (!ProviderCredential.IsUsableSecret(state.RefreshToken))
        {
            ThrowIfExpired(state, UtcNow());
            return;
        }

        var refreshed = await RefreshCoreAsync(
            rejectedCredentialFingerprint: null,
            force: false,
            cancellationToken).ConfigureAwait(false);
        if (!refreshed)
        {
            ThrowIfExpired(state, UtcNow());
        }
    }

    public ValueTask<bool> RefreshAfterUnauthorizedAsync(
        string providerScope,
        string? rejectedCredentialFingerprint,
        CancellationToken cancellationToken = default)
        => !IsManagedProvider(providerScope)
            ? ValueTask.FromResult(false)
            : RefreshCoreAsync(
                rejectedCredentialFingerprint,
                force: true,
                cancellationToken);

    internal static string ComputeCredentialFingerprint(ReadOnlySpan<char> credential)
    {
        if (credential.IsEmpty)
        {
            return string.Empty;
        }

        var bytes = new byte[Encoding.UTF8.GetByteCount(credential)];
        try
        {
            Encoding.UTF8.GetBytes(credential, bytes);
            return Convert.ToHexString(SHA256.HashData(bytes));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private async ValueTask<bool> RefreshCoreAsync(
        string? rejectedCredentialFingerprint,
        bool force,
        CancellationToken cancellationToken)
    {
        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var state = await ReadStateAsync(cancellationToken).ConfigureAwait(false);
            if (state is null || !ProviderCredential.IsUsableSecret(state.RefreshToken))
            {
                return false;
            }

            if (force
                && !string.IsNullOrWhiteSpace(rejectedCredentialFingerprint)
                && ProviderCredential.IsUsableSecret(state.AccessToken)
                && !string.Equals(
                    ComputeCredentialFingerprint(state.AccessToken.AsSpan()),
                    rejectedCredentialFingerprint,
                    StringComparison.Ordinal))
            {
                return true;
            }

            if (!force && !NeedsProactiveRefresh(state, UtcNow()))
            {
                return true;
            }

            var refreshToken = state.RefreshToken!;
            using var request = new HttpRequestMessage(HttpMethod.Post, _tokenEndpoint)
            {
                Content = JsonContent.Create(new
                {
                    client_id = _clientId,
                    grant_type = "refresh_token",
                    refresh_token = refreshToken,
                }),
            };
            request.Headers.Accept.Add(
                new MediaTypeWithQualityHeaderValue("application/json"));

            using var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return false;
            }

            using var document = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            var accessToken = ReadString(document.RootElement, "access_token");
            if (!ProviderCredential.IsUsableSecret(accessToken))
            {
                return false;
            }

            var rotatedRefreshToken = ReadString(document.RootElement, "refresh_token");
            var idToken = ReadString(document.RootElement, "id_token");
            var expiresAt = TryReadJwtExpiration(accessToken!)
                ?? TryReadExpiresIn(document.RootElement, UtcNow());
            await _authStore.UpdateAsync(root =>
            {
                var provider = FindProviderState(root);
                if (provider is null
                    || !string.Equals(
                        ReadString(provider["refresh_token"]),
                        refreshToken,
                        StringComparison.Ordinal))
                {
                    return;
                }

                provider["access_token"] = accessToken;
                if (ProviderCredential.IsUsableSecret(rotatedRefreshToken))
                {
                    provider["refresh_token"] = rotatedRefreshToken;
                }
                if (ProviderCredential.IsUsableSecret(idToken))
                {
                    provider["id_token"] = idToken;
                }
                provider["last_refresh"] = UtcNow().ToString("O");
                if (expiresAt is { } expiration)
                {
                    provider["expires_at"] = expiration.ToString("O");
                }
            }, cancellationToken).ConfigureAwait(false);

            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception exception) when (
            exception is HttpRequestException
                or JsonException
                or IOException
                or InvalidOperationException
                or TimeoutException)
        {
            return false;
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private async ValueTask<OAuthState?> ReadStateAsync(
        CancellationToken cancellationToken)
    {
        var root = await _authStore.ReadAsync(cancellationToken).ConfigureAwait(false);
        var provider = FindProviderState(root);
        if (provider is null)
        {
            return null;
        }

        var accessToken = ReadString(provider["access_token"]);
        var expiresAt = ProviderCredential.IsUsableSecret(accessToken)
            ? TryReadJwtExpiration(accessToken!)
              ?? ReadTimestamp(provider["expires_at"])
            : null;
        return new OAuthState(
            accessToken,
            ReadString(provider["refresh_token"]),
            expiresAt,
            ReadTimestamp(provider["last_refresh"]));
    }

    private static JsonObject? FindProviderState(JsonObject root)
    {
        if (root["providers"] is not JsonObject providers)
        {
            return null;
        }

        foreach (var pair in providers)
        {
            if (string.Equals(pair.Key, ProviderId, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Value as JsonObject;
            }
        }

        return null;
    }

    private static bool NeedsProactiveRefresh(OAuthState state, DateTimeOffset now)
    {
        if (!ProviderCredential.IsUsableSecret(state.AccessToken))
        {
            return ProviderCredential.IsUsableSecret(state.RefreshToken);
        }

        if (state.ExpiresAt is { } expiresAt)
        {
            return expiresAt <= now + ProactiveRefreshWindow;
        }

        return state.LastRefresh is { } lastRefresh
               && lastRefresh <= now - OpaqueTokenRefreshInterval;
    }

    private static void ThrowIfExpired(OAuthState state, DateTimeOffset now)
    {
        if (ProviderCredential.IsUsableSecret(state.AccessToken)
            && (state.ExpiresAt is null || state.ExpiresAt > now))
        {
            return;
        }

        throw new HttpRequestException(
            "The OpenAI OAuth session expired and could not be refreshed. Reconnect the OpenAI account.",
            inner: null,
            HttpStatusCode.Unauthorized);
    }

    private static DateTimeOffset? TryReadJwtExpiration(string accessToken)
    {
        try
        {
            var segments = accessToken.Split('.');
            if (segments.Length < 2)
            {
                return null;
            }

            var payload = segments[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + ((4 - payload.Length % 4) % 4), '=');
            using var document = JsonDocument.Parse(Convert.FromBase64String(payload));
            if (!document.RootElement.TryGetProperty("exp", out var exp))
            {
                return null;
            }

            var seconds = exp.ValueKind switch
            {
                JsonValueKind.Number when exp.TryGetInt64(out var number) => number,
                JsonValueKind.String when long.TryParse(exp.GetString(), out var number) => number,
                _ => 0,
            };
            return seconds > 0 ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;
        }
        catch (Exception exception) when (
            exception is FormatException
                or JsonException
                or ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static DateTimeOffset? TryReadExpiresIn(
        JsonElement root,
        DateTimeOffset now)
    {
        if (!root.TryGetProperty("expires_in", out var value))
        {
            return null;
        }

        var seconds = value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt64(out var number) => number,
            JsonValueKind.String when long.TryParse(value.GetString(), out var number) => number,
            _ => 0,
        };
        return seconds > 0 ? now.AddSeconds(seconds) : null;
    }

    private static DateTimeOffset? ReadTimestamp(JsonNode? node)
        => DateTimeOffset.TryParse(ReadString(node), out var timestamp)
            ? timestamp
            : null;

    private static string? ReadString(JsonNode? node)
        => node is JsonValue value
           && value.TryGetValue<string>(out var text)
           && !string.IsNullOrWhiteSpace(text)
            ? text.Trim()
            : null;

    private static string? ReadString(JsonElement owner, string propertyName)
        => owner.TryGetProperty(propertyName, out var property)
           && property.ValueKind == JsonValueKind.String
            ? property.GetString()?.Trim()
            : null;

    private DateTimeOffset UtcNow() => _timeProvider.GetUtcNow();

    private static bool IsManagedProvider(string providerScope)
        => string.Equals(
            ProviderCatalog.Normalize(providerScope),
            ProviderId,
            StringComparison.OrdinalIgnoreCase);

    private sealed record OAuthState(
        string? AccessToken,
        string? RefreshToken,
        DateTimeOffset? ExpiresAt,
        DateTimeOffset? LastRefresh);
}
