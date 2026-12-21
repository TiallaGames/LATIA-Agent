using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Services.Messaging.Platforms;

internal sealed class SlackMessageAdapter : HttpMessagePlatformAdapter
{
    private string _botUserId = string.Empty;

    public SlackMessageAdapter(
        MessageGatewayPlatformOptions options,
        HttpClient? client = null)
        : base(options, new Uri("https://slack.com/api/"), client)
    {
        AccountId = options.StableAccountId;
        DisplayName = "Slack";
        Http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", options.Token);
    }

    public override string PlatformId => "slack";

    public override int MaximumMessageCharacters => 4_000;

    public override async Task<PlatformIdentity> InitializeAsync(
        CancellationToken cancellationToken = default)
    {
        using var document = await SendForJsonAsync(Get("auth.test"), cancellationToken)
            .ConfigureAwait(false);
        var root = RequireOk(document.RootElement);
        BindVerifiedAccountId(RequiredString(root, "team_id", PlatformId));
        _botUserId = JsonString(root, "user_id");
        DisplayName = JsonString(root, "team") is { Length: > 0 } teamName
            ? teamName
            : "Slack";
        return new PlatformIdentity(AccountId, DisplayName);
    }

    public override async Task<PlatformPollResult> PollAsync(
        string? cursor,
        CancellationToken cancellationToken = default)
    {
        var checkpoints = ParseCursor(cursor);
        var messages = new List<PlatformInboundMessage>();
        foreach (var channel in PollChannels())
        {
            checkpoints.TryGetValue(channel, out var oldest);
            var nextOldest = await PollChannelAsync(
                channel,
                oldest,
                messages,
                cancellationToken).ConfigureAwait(false);
            if (nextOldest.Length > 0)
            {
                checkpoints[channel] = nextOldest;
            }
        }

        return new PlatformPollResult(
            messages.OrderBy(message => message.ReceivedAt).ToArray(),
            JsonSerializer.Serialize(checkpoints));
    }

    public override async Task<PlatformSendReceipt> SendAsync(
        PlatformOutboundMessage message,
        CancellationToken cancellationToken = default)
    {
        var payload = new JsonObject
        {
            ["channel"] = message.DestinationId,
            ["text"] = message.Text,
            ["mrkdwn"] = true,
            ["unfurl_links"] = false,
            ["unfurl_media"] = false,
        };
        if (!string.IsNullOrWhiteSpace(message.IdempotencyKey))
        {
            payload["client_msg_id"] = new Guid(
                SHA256.HashData(Encoding.UTF8.GetBytes(message.IdempotencyKey)).AsSpan(0, 16))
                .ToString("D");
        }
        if (!string.IsNullOrWhiteSpace(message.ReplyToMessageId))
        {
            payload["thread_ts"] = message.ReplyToMessageId;
        }

        if (message.Actions.Count > 0)
        {
            var elements = new JsonArray();
            var actionIndex = 0;
            foreach (var action in message.Actions.Take(5))
            {
                elements.Add(new JsonObject
                {
                    ["type"] = "button",
                    ["text"] = new JsonObject
                    {
                        ["type"] = "plain_text",
                        ["text"] = action.Label,
                    },
                    ["action_id"] = "llatia_approval_" + actionIndex,
                    ["value"] = action.Value,
                    ["style"] = action.Destructive ? "danger" : "primary",
                });
                actionIndex++;
            }

            payload["blocks"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "section",
                    ["text"] = new JsonObject
                    {
                        ["type"] = "mrkdwn",
                        ["text"] = message.Text,
                    },
                },
                new JsonObject
                {
                    ["type"] = "actions",
                    ["elements"] = elements,
                },
            };
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, "chat.postMessage")
        {
            Content = JsonContent.Create(payload),
        };
        using var document = await SendForJsonAsync(request, cancellationToken).ConfigureAwait(false);
        var root = RequireOk(document.RootElement);
        return new PlatformSendReceipt(RequiredString(root, "ts", PlatformId));
    }

    private async Task<string> PollChannelAsync(
        string channel,
        string? oldest,
        ICollection<PlatformInboundMessage> output,
        CancellationToken cancellationToken)
    {
        var highest = oldest ?? string.Empty;
        string? pageCursor = null;
        for (var page = 0; page < 10; page++)
        {
            var uri = "conversations.history?channel=" + Uri.EscapeDataString(channel)
                      + "&limit=100&inclusive=false"
                      + (!string.IsNullOrWhiteSpace(oldest)
                          ? "&oldest=" + Uri.EscapeDataString(oldest)
                          : string.Empty)
                      + (!string.IsNullOrWhiteSpace(pageCursor)
                          ? "&cursor=" + Uri.EscapeDataString(pageCursor)
                          : string.Empty);
            using var document = await SendForJsonAsync(Get(uri), cancellationToken)
                .ConfigureAwait(false);
            var root = RequireOk(document.RootElement);
            if (!root.TryGetProperty("messages", out var messages)
                || messages.ValueKind != JsonValueKind.Array)
            {
                throw new MessagePlatformProtocolException("Slack history response omitted messages.");
            }

            foreach (var item in messages.EnumerateArray())
            {
                var timestamp = JsonString(item, "ts");
                if (CompareSlackTimestamp(timestamp, highest) > 0)
                {
                    highest = timestamp;
                }

                var sender = JsonString(item, "user");
                if (sender.Length == 0
                    || string.Equals(sender, _botUserId, StringComparison.Ordinal)
                    || JsonString(item, "bot_id").Length > 0
                    || JsonString(item, "subtype").Length > 0)
                {
                    continue;
                }

                var text = JsonString(item, "text");
                var attachments = ParseAttachments(item);
                if (text.Length == 0 && attachments.Count == 0)
                {
                    continue;
                }

                output.Add(new PlatformInboundMessage
                {
                    PlatformMessageId = timestamp,
                    ConversationId = channel,
                    ConversationType = "channel",
                    SenderId = sender,
                    Text = text,
                    Title = "Slack " + channel,
                    ReceivedAt = ParseSlackTimestamp(timestamp),
                    Attachments = attachments,
                });
            }

            var hasMore = root.TryGetProperty("has_more", out var more)
                          && more.ValueKind == JsonValueKind.True;
            pageCursor = root.TryGetProperty("response_metadata", out var metadata)
                ? JsonString(metadata, "next_cursor")
                : string.Empty;
            if (!hasMore || string.IsNullOrWhiteSpace(pageCursor))
            {
                return highest;
            }
        }

        return oldest ?? string.Empty;
    }

    private IReadOnlyList<string> PollChannels()
    {
        if (Options.PollConversations.Count > 0)
        {
            return Options.PollConversations;
        }

        return Options.AllowedConversations
            .Where(channel => channel != "*")
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    private static IReadOnlyList<PlatformAttachment> ParseAttachments(JsonElement item)
    {
        if (!item.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var attachments = new List<PlatformAttachment>();
        foreach (var file in files.EnumerateArray().Take(20))
        {
            var id = JsonString(file, "id");
            if (id.Length == 0)
            {
                continue;
            }

            attachments.Add(new PlatformAttachment(
                id,
                JsonString(file, "name") is { Length: > 0 } name ? name : "slack-attachment",
                JsonString(file, "mimetype") is { Length: > 0 } mediaType
                    ? mediaType
                    : "application/octet-stream",
                JsonInt64(file, "size"),
                JsonString(file, "url_private")));
        }

        return attachments;
    }

    private static JsonElement RequireOk(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("ok", out var ok)
            && ok.ValueKind == JsonValueKind.True)
        {
            return root;
        }

        var error = JsonString(root, "error");
        if (error is "invalid_auth" or "not_authed" or "account_inactive" or "token_revoked")
        {
            throw new MessagePlatformAuthenticationException("Slack rejected the configured credential.");
        }

        throw new MessagePlatformProtocolException(
            error.Length == 0 ? "Slack API returned an unsuccessful result." : $"Slack API error: {error}.");
    }

    private static Dictionary<string, string> ParseCursor(string? cursor)
    {
        if (string.IsNullOrWhiteSpace(cursor))
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(cursor)
                   ?? new Dictionary<string, string>(StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            throw new MessagePlatformProtocolException("Slack cursor checkpoint is malformed.");
        }
    }

    private static int CompareSlackTimestamp(string left, string right)
    {
        if (right.Length == 0)
        {
            return left.Length == 0 ? 0 : 1;
        }

        return decimal.TryParse(left, NumberStyles.Number, CultureInfo.InvariantCulture, out var a)
               && decimal.TryParse(right, NumberStyles.Number, CultureInfo.InvariantCulture, out var b)
            ? a.CompareTo(b)
            : string.Compare(left, right, StringComparison.Ordinal);
    }

    private static DateTimeOffset ParseSlackTimestamp(string value)
        => decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var seconds)
            ? DateTimeOffset.FromUnixTimeMilliseconds((long)(seconds * 1000))
            : DateTimeOffset.UtcNow;
}
