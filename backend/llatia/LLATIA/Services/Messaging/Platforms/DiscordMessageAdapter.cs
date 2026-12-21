using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Services.Messaging.Platforms;

internal sealed class DiscordMessageAdapter : HttpMessagePlatformAdapter
{
    private string _botUserId = string.Empty;

    public DiscordMessageAdapter(
        MessageGatewayPlatformOptions options,
        HttpClient? client = null)
        : base(options, new Uri("https://discord.com/api/v10/"), client)
    {
        AccountId = options.StableAccountId;
        DisplayName = "Discord";
        Http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bot", options.Token);
    }

    public override string PlatformId => "discord";

    public override int MaximumMessageCharacters => 2_000;

    public override async Task<PlatformIdentity> InitializeAsync(
        CancellationToken cancellationToken = default)
    {
        using var document = await SendForJsonAsync(Get("users/@me"), cancellationToken)
            .ConfigureAwait(false);
        var root = document.RootElement;
        _botUserId = RequiredString(root, "id", PlatformId);
        BindVerifiedAccountId(_botUserId);
        DisplayName = JsonString(root, "username") is { Length: > 0 } username
            ? username
            : "Discord";
        return new PlatformIdentity(AccountId, DisplayName);
    }

    public override async Task<PlatformPollResult> PollAsync(
        string? cursor,
        CancellationToken cancellationToken = default)
    {
        var checkpoints = ParseCursor(cursor);
        var output = new List<PlatformInboundMessage>();
        foreach (var channel in PollChannels())
        {
            checkpoints.TryGetValue(channel, out var after);
            var highest = await PollChannelAsync(channel, after, output, cancellationToken)
                .ConfigureAwait(false);
            if (highest.Length > 0)
            {
                checkpoints[channel] = highest;
            }
        }

        return new PlatformPollResult(
            output.OrderBy(message => message.ReceivedAt).ToArray(),
            JsonSerializer.Serialize(checkpoints));
    }

    public override async Task<PlatformSendReceipt> SendAsync(
        PlatformOutboundMessage message,
        CancellationToken cancellationToken = default)
    {
        var payload = new JsonObject
        {
            ["content"] = message.Text,
            ["allowed_mentions"] = new JsonObject
            {
                ["parse"] = new JsonArray(),
            },
        };
        if (!string.IsNullOrWhiteSpace(message.IdempotencyKey))
        {
            payload["nonce"] = message.IdempotencyKey;
            payload["enforce_nonce"] = true;
        }
        if (message.Actions.Count > 0)
        {
            var buttons = new JsonArray();
            foreach (var action in message.Actions.Take(5))
            {
                buttons.Add(new JsonObject
                {
                    ["type"] = 2,
                    ["style"] = action.Destructive ? 4 : 1,
                    ["label"] = action.Label,
                    ["custom_id"] = action.Value,
                });
            }

            payload["components"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = 1,
                    ["components"] = buttons,
                },
            };
        }

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            "channels/" + Uri.EscapeDataString(message.DestinationId) + "/messages")
        {
            Content = JsonContent.Create(payload),
        };
        using var document = await SendForJsonAsync(request, cancellationToken).ConfigureAwait(false);
        return new PlatformSendReceipt(RequiredString(document.RootElement, "id", PlatformId));
    }

    private async Task<string> PollChannelAsync(
        string channel,
        string? originalAfter,
        ICollection<PlatformInboundMessage> output,
        CancellationToken cancellationToken)
    {
        var after = originalAfter ?? string.Empty;
        for (var page = 0; page < 10; page++)
        {
            var uri = "channels/" + Uri.EscapeDataString(channel) + "/messages?limit=100"
                      + (after.Length > 0 ? "&after=" + Uri.EscapeDataString(after) : string.Empty);
            using var document = await SendForJsonAsync(Get(uri), cancellationToken)
                .ConfigureAwait(false);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Array)
            {
                throw new MessagePlatformProtocolException("Discord channel history was not an array.");
            }

            var count = 0;
            var highest = after;
            foreach (var item in root.EnumerateArray())
            {
                count++;
                var id = JsonString(item, "id");
                if (CompareSnowflakes(id, highest) > 0)
                {
                    highest = id;
                }

                if (!item.TryGetProperty("author", out var author)
                    || author.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }
                var sender = JsonString(author, "id");
                var bot = author.TryGetProperty("bot", out var botValue)
                          && botValue.ValueKind == JsonValueKind.True;
                if (sender.Length == 0 || bot || string.Equals(sender, _botUserId, StringComparison.Ordinal))
                {
                    continue;
                }

                var text = JsonString(item, "content");
                var attachments = ParseAttachments(item);
                if (text.Length == 0 && attachments.Count == 0)
                {
                    continue;
                }

                output.Add(new PlatformInboundMessage
                {
                    PlatformMessageId = id,
                    ConversationId = channel,
                    ConversationType = "channel",
                    SenderId = sender,
                    Text = text,
                    Title = "Discord " + channel,
                    ReceivedAt = DateTimeOffset.TryParse(
                        JsonString(item, "timestamp"),
                        out var timestamp)
                        ? timestamp
                        : DateTimeOffset.UtcNow,
                    Attachments = attachments,
                });
            }

            if (count < 100 || string.Equals(highest, after, StringComparison.Ordinal))
            {
                return highest;
            }

            after = highest;
        }

        return originalAfter ?? string.Empty;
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
        if (!item.TryGetProperty("attachments", out var values)
            || values.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var attachments = new List<PlatformAttachment>();
        foreach (var value in values.EnumerateArray().Take(20))
        {
            var id = JsonString(value, "id");
            if (id.Length == 0)
            {
                continue;
            }

            attachments.Add(new PlatformAttachment(
                id,
                JsonString(value, "filename") is { Length: > 0 } name ? name : "discord-attachment",
                JsonString(value, "content_type") is { Length: > 0 } mediaType
                    ? mediaType
                    : "application/octet-stream",
                JsonInt64(value, "size"),
                JsonString(value, "url")));
        }

        return attachments;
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
            throw new MessagePlatformProtocolException("Discord cursor checkpoint is malformed.");
        }
    }

    private static int CompareSnowflakes(string left, string right)
    {
        if (right.Length == 0)
        {
            return left.Length == 0 ? 0 : 1;
        }

        return ulong.TryParse(left, out var a) && ulong.TryParse(right, out var b)
            ? a.CompareTo(b)
            : string.Compare(left, right, StringComparison.Ordinal);
    }
}
