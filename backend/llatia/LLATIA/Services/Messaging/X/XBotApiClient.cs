using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Services.Messaging.X;

internal sealed class XBotApiClient : IAsyncDisposable
{
    private const long MaximumResponseBytes = 8L * 1024 * 1024;
    public static readonly Uri ApiBaseUri = new("https://api.x.com/2/");

    private readonly HttpClient _http;
    private bool _disposed;

    public XBotApiClient(string userAccessToken, HttpMessageHandler? handler = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userAccessToken);
        _http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: true);
        _http.Timeout = TimeSpan.FromSeconds(30);
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            userAccessToken);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("LLATIA-XBot/1.0");
    }

    public async Task<XAuthenticatedUser> GetAuthenticatedUserAsync(
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            new Uri(ApiBaseUri, "users/me?user.fields=username"));
        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        using var document = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
        if (!document.RootElement.TryGetProperty("data", out var data))
        {
            throw new XBotProtocolException("X users/me response did not contain data.");
        }

        var id = ReadString(data, "id");
        var username = ReadString(data, "username");
        if (id.Length == 0 || username.Length == 0)
        {
            throw new XBotProtocolException("X users/me response omitted id or username.");
        }

        return new XAuthenticatedUser(id, username);
    }

    public async Task<XMentionPage> GetMentionsPageAsync(
        string userId,
        string? sinceId,
        string? paginationToken,
        int maximumResults,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        var query = new List<string>
        {
            $"max_results={Math.Clamp(maximumResults, 5, 100).ToString(CultureInfo.InvariantCulture)}",
            "tweet.fields=author_id%2Cconversation_id%2Ccreated_at%2Creferenced_tweets",
        };
        if (!string.IsNullOrWhiteSpace(sinceId))
        {
            query.Add($"since_id={Uri.EscapeDataString(sinceId)}");
        }

        if (!string.IsNullOrWhiteSpace(paginationToken))
        {
            query.Add($"pagination_token={Uri.EscapeDataString(paginationToken)}");
        }

        var uri = new Uri(
            ApiBaseUri,
            $"users/{Uri.EscapeDataString(userId)}/mentions?{string.Join('&', query)}");
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        using var document = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
        var mentions = new List<XMention>();
        if (document.RootElement.TryGetProperty("data", out var data)
            && data.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in data.EnumerateArray())
            {
                var id = ReadString(item, "id");
                var text = ReadString(item, "text");
                var authorId = ReadString(item, "author_id");
                var conversationId = ReadString(item, "conversation_id");
                if (id.Length == 0 || authorId.Length == 0)
                {
                    continue;
                }

                mentions.Add(new XMention(
                    id,
                    authorId,
                    conversationId.Length == 0 ? id : conversationId,
                    text,
                    IsRetweet(item)));
            }
        }

        string? newestId = null;
        string? nextToken = null;
        if (document.RootElement.TryGetProperty("meta", out var meta))
        {
            newestId = OptionalString(meta, "newest_id");
            nextToken = OptionalString(meta, "next_token");
        }

        return new XMentionPage(mentions, newestId, nextToken);
    }

    public async Task<string> PostReplyAsync(
        string postId,
        string text,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(postId);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(ApiBaseUri, "tweets"))
        {
            Content = JsonContent.Create(new
            {
                text,
                reply = new { in_reply_to_tweet_id = postId },
            }),
        };
        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        using var document = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
        if (!document.RootElement.TryGetProperty("data", out var data)
            || string.IsNullOrWhiteSpace(ReadString(data, "id")))
        {
            throw new XBotProtocolException("X create-post response did not contain a post id.");
        }

        return ReadString(data, "id");
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }

        _disposed = true;
        _http.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var response = await _http.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        if (response.Content.Headers.ContentLength is > MaximumResponseBytes)
        {
            response.Dispose();
            throw new XBotProtocolException("X API response exceeded the safety limit.");
        }

        if (response.IsSuccessStatusCode)
        {
            return response;
        }

        var statusCode = response.StatusCode;
        var retryAt = statusCode == HttpStatusCode.TooManyRequests
            ? ReadRateLimitReset(response)
            : null;
        response.Dispose();
        if (retryAt is not null)
        {
            throw new XRateLimitException(retryAt.Value);
        }

        if (statusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new XPermissionException((int)statusCode);
        }

        throw new XBotProtocolException($"X API request failed with HTTP {(int)statusCode}.");
    }

    private static async Task<JsonDocument> ReadJsonAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        await response.Content.LoadIntoBufferAsync(MaximumResponseBytes, cancellationToken)
            .ConfigureAwait(false);
        var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    private static DateTimeOffset? ReadRateLimitReset(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("x-rate-limit-reset", out var values)
            || !long.TryParse(values.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds))
        {
            return DateTimeOffset.UtcNow.AddMinutes(1);
        }

        try
        {
            return DateTimeOffset.FromUnixTimeSeconds(seconds);
        }
        catch (ArgumentOutOfRangeException)
        {
            return DateTimeOffset.UtcNow.AddMinutes(1);
        }
    }

    private static bool IsRetweet(JsonElement item)
    {
        if (!item.TryGetProperty("referenced_tweets", out var references)
            || references.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        return references.EnumerateArray().Any(reference =>
            string.Equals(ReadString(reference, "type"), "retweeted", StringComparison.Ordinal));
    }

    private static string ReadString(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(property, out var value)
            && value.ValueKind == JsonValueKind.String
                ? value.GetString()?.Trim() ?? string.Empty
                : string.Empty;

    private static string? OptionalString(JsonElement element, string property)
    {
        var value = ReadString(element, property);
        return value.Length == 0 ? null : value;
    }
}

internal sealed record XAuthenticatedUser(string Id, string Username);

internal sealed record XMention(
    string Id,
    string AuthorId,
    string ConversationId,
    string Text,
    bool IsRetweet);

internal sealed record XMentionPage(
    IReadOnlyList<XMention> Mentions,
    string? NewestId,
    string? NextToken);

internal sealed class XBotProtocolException(string message) : Exception(message);

internal sealed class XPermissionException(int statusCode)
    : Exception($"X API authorization failed with HTTP {statusCode}.")
{
    public int StatusCode { get; } = statusCode;
}

internal sealed class XRateLimitException(DateTimeOffset retryAt)
    : Exception("X API rate limit reached.")
{
    public DateTimeOffset RetryAt { get; } = retryAt;
}
