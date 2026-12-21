using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LLATIA.Core.Identity;

public sealed record TiallaAccountProfile(
    string Uuid, string Userid, string Email, string Username, bool IsEmailVerified,
    string? AvatarUrl = null, string? DisplayName = null);

internal sealed record TiallaAccountSession(
    string AccessToken, string RefreshToken, string SessionId,
    DateTimeOffset AccessExpiresAt, DateTimeOffset RefreshExpiresAt,
    TiallaAccountProfile User);

public sealed class TiallaAccountException(string code, string message, bool transient = false) : Exception(message)
{
    public string Code { get; } = code;
    public bool IsTransient { get; } = transient;
}

public sealed class TiallaAccountClient : IDisposable
{
    public static readonly Uri Origin = new("https://tialla.org/");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
    private readonly HttpClient _http;

    public TiallaAccountClient() : this(new HttpClient(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
    }) { Timeout = TimeSpan.FromSeconds(25), MaxResponseContentBufferSize = 512 * 1024 }) { }

    public TiallaAccountClient(HttpClient http) => _http = http;

    internal async Task<TiallaAccountSession> LoginAsync(string identifier, string password, string? factor, CancellationToken ct)
        => ToSession(await SendAsync<SessionResponse>(HttpMethod.Post, "auth/login",
            new { identifier, password, factor, deviceName = "LLATIA Desktop", devicePlatform = OperatingSystem.IsMacOS() ? "macOS" : OperatingSystem.IsWindows() ? "Windows" : "Linux" }, null, ct));

    internal async Task<TiallaAccountSession> RefreshAsync(string refreshToken, CancellationToken ct)
        => ToSession(await SendAsync<SessionResponse>(HttpMethod.Post, "auth/refresh", new { refreshToken }, null, ct));

    public async Task<TiallaAccountProfile> GetProfileAsync(string token, CancellationToken ct)
        => (await SendAsync<UserResponse>(HttpMethod.Get, "auth/me", null, token, ct)).User
            ?? throw InvalidResponse();

    internal async Task<JsonElement> DeviceTicketAsync(string token, CancellationToken ct)
    {
        var result = await SendAsync<JsonElement>(HttpMethod.Post, "auth/websocket-ticket",
            new { audience = "llatia-devices", capabilities = new[] { "relay" } }, token, ct);
        LLATIA.Trust.SecretRedactor.RememberKnownSecret(result.GetProperty("ticket").GetString()!);
        return result;
    }

    internal Task<JsonElement> GetAiAccessAsync(string token, CancellationToken ct)
        => SendAsync<JsonElement>(HttpMethod.Get, "ai/access", null, token, ct);

    internal Task<JsonElement> AiBillingAsync(string token, string action, JsonElement payload, CancellationToken ct)
    {
        var route = action switch {
            "terms" => "nova/terms",
            "consent" => "legal/consents",
            "checkout" => "ai/checkout",
            "portal" => "ai/portal",
            "topup" => "ai/topup",
            _ => throw new ArgumentException("Unsupported billing action.")
        };
        return SendAsync<JsonElement>(action == "terms" ? HttpMethod.Get : HttpMethod.Post, route,
            action == "terms" ? null : payload, token, ct);
    }

    public async Task RequestRegistrationCodeAsync(string email, CancellationToken ct)
        => _ = await SendAsync<JsonElement>(HttpMethod.Post, "auth/verification-codes", new { email }, null, ct);

    public async Task RegisterAsync(string userid, string email, string username, string password, string verificationCode, CancellationToken ct)
        => _ = await SendAsync<UserResponse>(HttpMethod.Post, "auth/register",
            new { userid, email, username, password, verificationCode }, null, ct);

    internal async Task LogoutAsync(string token, CancellationToken ct)
        => _ = await SendAsync<JsonElement>(HttpMethod.Post, "auth/logout", new { }, token, ct);

    private async Task<T> SendAsync<T>(HttpMethod method, string route, object? body, string? bearer, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, new Uri(Origin, "api/v1/" + route));
        request.Headers.Add("x-tialla-client", "llatia-desktop");
        if (!string.IsNullOrEmpty(bearer)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (body is not null) request.Content = JsonContent.Create(body, options: Json);
        try
        {
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NoContent)
            {
                if (route == "auth/logout") return default!;
                throw InvalidResponse();
            }
            if (route == "legal/consents" && response.IsSuccessStatusCode) return JsonSerializer.Deserialize<T>("{}")!;
            Envelope<T>? envelope = null;
            try
            {
                envelope = await response.Content.ReadFromJsonAsync<Envelope<T>>(Json, ct).ConfigureAwait(false);
            }
            catch (JsonException) when (!response.IsSuccessStatusCode) { }
            catch (NotSupportedException) when (!response.IsSuccessStatusCode) { }
            if (!response.IsSuccessStatusCode || envelope?.Success != true)
                throw Failure(response.StatusCode, envelope?.Error?.Code);
            return envelope.Data ?? throw InvalidResponse();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TiallaAccountException("timeout", "TIALLA account request timed out.", true);
        }
        catch (HttpRequestException ex)
        {
            var message = ex.HttpRequestError switch
            {
                HttpRequestError.NameResolutionError => "Could not resolve tialla.org. Check your network connection or DNS settings.",
                HttpRequestError.SecureConnectionError => "Could not establish a secure connection to the TIALLA account service.",
                _ => "TIALLA account service is temporarily unreachable.",
            };
            throw new TiallaAccountException("connection", message, true);
        }
        catch (JsonException) { throw InvalidResponse(); }
        catch (NotSupportedException) { throw InvalidResponse(); }
    }

    private static TiallaAccountSession ToSession(SessionResponse? response)
    {
        if (response is null || string.IsNullOrWhiteSpace(response.AccessToken) || string.IsNullOrWhiteSpace(response.RefreshToken)
            || string.IsNullOrWhiteSpace(response.SessionId) || response.User is null
            || string.IsNullOrWhiteSpace(response.User.Uuid) || response.ExpiresIn <= 0
            || response.RefreshExpiresAt <= DateTimeOffset.UtcNow)
            throw InvalidResponse();
        LLATIA.Trust.SecretRedactor.RememberKnownSecret(response.AccessToken);
        LLATIA.Trust.SecretRedactor.RememberKnownSecret(response.RefreshToken);
        return new TiallaAccountSession(response.AccessToken, response.RefreshToken, response.SessionId,
            DateTimeOffset.UtcNow.AddSeconds(Math.Min(response.ExpiresIn, 86400)), response.RefreshExpiresAt, response.User);
    }

    private static TiallaAccountException InvalidResponse()
        => new("response", "TIALLA returned an invalid account response.", true);

    private static TiallaAccountException Failure(HttpStatusCode status, string? code)
    {
        if (code is "MFA_REQUIRED" or "MFA_INVALID")
            return new(code, "Enter a valid authenticator or recovery code.");
        return status switch
        {
            HttpStatusCode.Unauthorized => new("unauthorized", "The credentials or session are no longer valid."),
            HttpStatusCode.Forbidden => new("forbidden", "TIALLA denied this account operation."),
            HttpStatusCode.Conflict => new("conflict", "An account or registration conflict occurred."),
            HttpStatusCode.TooManyRequests => new("rate_limit", "Too many account requests. Try again shortly.", true),
            HttpStatusCode.BadRequest => new("invalid_input", "Check the submitted account details and verification code."),
            _ => new("unavailable", "TIALLA account service is temporarily unavailable.", true),
        };
    }

    private sealed record Envelope<T>(bool Success, T? Data, ApiError? Error);
    private sealed record ApiError(string? Code);
    private sealed record UserResponse(TiallaAccountProfile? User);
    private sealed record SessionResponse(
        string AccessToken, string RefreshToken, string SessionId, int ExpiresIn,
        DateTimeOffset RefreshExpiresAt, TiallaAccountProfile? User);

    public void Dispose() => _http.Dispose();
}
