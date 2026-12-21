using System;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Services.Messaging.QQ;

internal sealed class QQBotApiClient : IAsyncDisposable
{
    public static readonly Uri ApiBaseUri = new("https://api.sgroup.qq.com/");
    public static readonly Uri TokenUri = new("https://bots.qq.com/app/getAppAccessToken");

    private readonly QQBotOptions _options;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private string? _accessToken;
    private DateTimeOffset _accessTokenExpiresAt;
    private bool _disposed;

    public QQBotApiClient(QQBotOptions options, HttpMessageHandler? handler = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: true);
        _http.Timeout = TimeSpan.FromSeconds(30);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("LLATIA-QQBot/1.0");
    }

    public async Task<Uri> GetGatewayUriAsync(CancellationToken cancellationToken)
    {
        using var response = await SendAuthorizedAsync(
            HttpMethod.Get,
            new Uri(ApiBaseUri, "gateway"),
            body: null,
            cancellationToken).ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("url", out var urlElement)
            || !Uri.TryCreate(urlElement.GetString(), UriKind.Absolute, out var uri)
            || uri.Scheme is not ("ws" or "wss"))
        {
            throw new QQBotProtocolException("QQ gateway response did not contain a WebSocket URL.");
        }

        return uri;
    }

    public async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (TokenIsFresh())
        {
            return _accessToken!;
        }

        await _tokenGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (TokenIsFresh())
            {
                return _accessToken!;
            }

            using var response = await _http.PostAsJsonAsync(
                TokenUri,
                new { appId = _options.AppId, clientSecret = _options.ClientSecret },
                cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new QQBotProtocolException(
                    $"QQ token request failed with HTTP {(int)response.StatusCode}.");
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("access_token", out var tokenElement)
                || string.IsNullOrWhiteSpace(tokenElement.GetString()))
            {
                throw new QQBotProtocolException("QQ token response did not contain access_token.");
            }

            var expiresIn = ReadExpiresIn(document.RootElement);
            _accessToken = tokenElement.GetString();
            _accessTokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(expiresIn);
            return _accessToken!;
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    public Task SendReplyAsync(
        QQInboundMessage message,
        string content,
        int messageSequence,
        CancellationToken cancellationToken)
    {
        var relative = message.ConversationType == QQConversationType.Direct
            ? $"v2/users/{Uri.EscapeDataString(message.ConversationId)}/messages"
            : $"v2/groups/{Uri.EscapeDataString(message.ConversationId)}/messages";
        return SendReplyCoreAsync(
            new Uri(ApiBaseUri, relative),
            new
            {
                content,
                msg_type = 0,
                msg_id = message.MessageId,
                msg_seq = messageSequence,
            },
            cancellationToken);
    }

    public void InvalidateAccessToken()
    {
        _accessToken = null;
        _accessTokenExpiresAt = default;
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }

        _disposed = true;
        _http.Dispose();
        _tokenGate.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task SendReplyCoreAsync(
        Uri uri,
        object body,
        CancellationToken cancellationToken)
    {
        using var response = await SendAuthorizedAsync(
            HttpMethod.Post,
            uri,
            body,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendAuthorizedAsync(
        HttpMethod method,
        Uri uri,
        object? body,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var token = await GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
            using var request = new HttpRequestMessage(method, uri)
            {
                Content = body is null ? null : JsonContent.Create(body),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("QQBot", token);
            var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                response.Dispose();
                InvalidateAccessToken();
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                var statusCode = (int)response.StatusCode;
                response.Dispose();
                throw new QQBotProtocolException($"QQ Bot API request failed with HTTP {statusCode}.");
            }

            return response;
        }

        throw new QQBotProtocolException("QQ Bot API authorization failed after token refresh.");
    }

    private bool TokenIsFresh()
        => !string.IsNullOrWhiteSpace(_accessToken)
            && DateTimeOffset.UtcNow < _accessTokenExpiresAt.AddSeconds(-60);

    private static int ReadExpiresIn(JsonElement root)
    {
        if (!root.TryGetProperty("expires_in", out var element))
        {
            return 7_200;
        }

        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var numeric))
        {
            return Math.Max(numeric, 60);
        }

        return element.ValueKind == JsonValueKind.String
            && int.TryParse(
                element.GetString(),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var parsed)
            ? Math.Max(parsed, 60)
            : 7_200;
    }
}

internal sealed class QQBotProtocolException(string message) : Exception(message);
