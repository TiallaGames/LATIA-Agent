using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Services.Messaging.Platforms;

internal abstract class HttpMessagePlatformAdapter : IMessagePlatformAdapter
{
    private const long MaximumResponseBytes = 4 * 1024 * 1024;
    private readonly HttpClient _http;

    protected HttpMessagePlatformAdapter(
        MessageGatewayPlatformOptions options,
        Uri baseAddress,
        HttpClient? client = null)
    {
        Options = options ?? throw new ArgumentNullException(nameof(options));
        _http = client ?? new HttpClient();
        _http.BaseAddress = baseAddress;
        _http.Timeout = TimeSpan.FromSeconds(45);
        _http.MaxResponseContentBufferSize = MaximumResponseBytes;
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("LLATIA-MessageGateway/1.0");
    }

    public abstract string PlatformId { get; }

    public string AccountId { get; protected set; } = string.Empty;

    public string DisplayName { get; protected set; } = string.Empty;

    public abstract int MaximumMessageCharacters { get; }

    public virtual MessagePlatformCapabilities Capabilities =>
        MessagePlatformCapabilities.Polling
        | MessagePlatformCapabilities.Markdown
        | MessagePlatformCapabilities.InboundAttachmentMetadata
        | MessagePlatformCapabilities.ApprovalButtons
        | MessagePlatformCapabilities.Reauthorization;

    public MessageGatewayPlatformOptions Options { get; }

    protected HttpClient Http => _http;

    protected string BindVerifiedAccountId(string verifiedAccountId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(verifiedAccountId);
        verifiedAccountId = verifiedAccountId.Trim();
        if (Options.ConfiguredAccountId.Length > 0
            && !string.Equals(
                Options.ConfiguredAccountId,
                verifiedAccountId,
                StringComparison.Ordinal))
        {
            throw new MessagePlatformAuthenticationException(
                "The configured messaging account does not match the credential identity.");
        }

        AccountId = verifiedAccountId;
        return verifiedAccountId;
    }

    public abstract Task<PlatformIdentity> InitializeAsync(
        CancellationToken cancellationToken = default);

    public abstract Task<PlatformPollResult> PollAsync(
        string? cursor,
        CancellationToken cancellationToken = default);

    public abstract Task<PlatformSendReceipt> SendAsync(
        PlatformOutboundMessage message,
        CancellationToken cancellationToken = default);

    public Task<PlatformIdentity> ReauthorizeAsync(CancellationToken cancellationToken = default)
        => InitializeAsync(cancellationToken);

    protected async Task<JsonDocument> SendForJsonAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        using (request)
        using (var response = await _http.SendAsync(
                   request,
                   HttpCompletionOption.ResponseHeadersRead,
                   cancellationToken).ConfigureAwait(false))
        {
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                throw new MessagePlatformRateLimitException(ReadRetryAfter(response));
            }

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                throw new MessagePlatformAuthenticationException(
                    $"{PlatformId} rejected the configured credential.");
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new MessagePlatformProtocolException(
                    $"{PlatformId} returned HTTP {(int)response.StatusCode}.");
            }

            var length = response.Content.Headers.ContentLength;
            if (length is > MaximumResponseBytes)
            {
                throw new MessagePlatformProtocolException(
                    $"{PlatformId} response exceeded the safety limit.");
            }

            await using var responseStream = await response.Content.ReadAsStreamAsync(cancellationToken)
                .ConfigureAwait(false);
            await using var bounded = new MemoryStream();
            var buffer = new byte[16 * 1024];
            while (true)
            {
                var read = await responseStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }
                if (bounded.Length + read > MaximumResponseBytes)
                {
                    throw new MessagePlatformProtocolException(
                        $"{PlatformId} response exceeded the safety limit.");
                }
                await bounded.WriteAsync(buffer.AsMemory(0, read), cancellationToken)
                    .ConfigureAwait(false);
            }
            bounded.Position = 0;
            try
            {
                return await JsonDocument.ParseAsync(
                    bounded,
                    new JsonDocumentOptions { MaxDepth = 64 },
                    cancellationToken).ConfigureAwait(false);
            }
            catch (JsonException exception)
            {
                throw new MessagePlatformProtocolException(
                    $"{PlatformId} returned malformed JSON ({exception.GetType().Name}).");
            }
        }
    }

    protected static HttpRequestMessage Get(string relativeUri)
        => new(HttpMethod.Get, relativeUri);

    protected static string RequiredString(JsonElement element, string property, string platform)
    {
        if (element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(property, out var value)
            && value.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(value.GetString()))
        {
            return value.GetString()!;
        }

        throw new MessagePlatformProtocolException(
            $"{platform} response omitted {property}.");
    }

    protected static string JsonString(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object
           && element.TryGetProperty(property, out var value)
           && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    protected static long? JsonInt64(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object
           && element.TryGetProperty(property, out var value)
           && value.TryGetInt64(out var parsed)
            ? parsed
            : null;

    protected virtual ValueTask DisposeAsyncCore() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await DisposeAsyncCore().ConfigureAwait(false);
        _http.Dispose();
    }

    private static TimeSpan ReadRetryAfter(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter?.Delta is { } delta)
        {
            return ClampRetryAfter(delta);
        }

        if (response.Headers.RetryAfter?.Date is { } date)
        {
            return ClampRetryAfter(date - DateTimeOffset.UtcNow);
        }

        if (response.Headers.TryGetValues("Retry-After", out var values))
        {
            foreach (var value in values)
            {
                if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
                    && double.IsFinite(seconds))
                {
                    return TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 900));
                }
            }
        }

        return TimeSpan.FromSeconds(5);
    }

    private static TimeSpan ClampRetryAfter(TimeSpan value)
        => TimeSpan.FromSeconds(Math.Clamp(value.TotalSeconds, 1, 900));
}
