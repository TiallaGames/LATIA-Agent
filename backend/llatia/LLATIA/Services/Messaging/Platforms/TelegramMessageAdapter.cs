using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Services.Messaging.Platforms;

internal sealed class TelegramMessageAdapter : HttpMessagePlatformAdapter
{
    public TelegramMessageAdapter(
        MessageGatewayPlatformOptions options,
        HttpClient? client = null)
        : base(
            options,
            new Uri($"https://api.telegram.org/bot{Uri.EscapeDataString(options.Token)}/"),
            client)
    {
        AccountId = options.StableAccountId;
        DisplayName = "Telegram";
    }

    public override string PlatformId => "telegram";

    public override int MaximumMessageCharacters => 4_096;

    public override async Task<PlatformIdentity> InitializeAsync(
        CancellationToken cancellationToken = default)
    {
        using var document = await SendForJsonAsync(Get("getMe"), cancellationToken)
            .ConfigureAwait(false);
        var result = RequireResult(document.RootElement);
        if (!result.TryGetProperty("id", out var id) || !id.TryGetInt64(out var numericId))
        {
            throw new MessagePlatformProtocolException(
                "Telegram identity response omitted the bot id.");
        }

        BindVerifiedAccountId(numericId.ToString(CultureInfo.InvariantCulture));
        var username = JsonString(result, "username");
        DisplayName = username.Length == 0 ? "Telegram" : "@" + username;
        return new PlatformIdentity(AccountId, DisplayName);
    }

    public override async Task<PlatformPollResult> PollAsync(
        string? cursor,
        CancellationToken cancellationToken = default)
    {
        var offset = long.TryParse(cursor, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Max(0, parsed)
            : 0;
        var uri = "getUpdates?timeout=30&limit=100&allowed_updates="
                  + Uri.EscapeDataString("[\"message\",\"callback_query\"]")
                  + (offset > 0 ? "&offset=" + offset.ToString(CultureInfo.InvariantCulture) : string.Empty);
        using var document = await SendForJsonAsync(Get(uri), cancellationToken).ConfigureAwait(false);
        var result = RequireResult(document.RootElement);
        if (result.ValueKind != JsonValueKind.Array)
        {
            throw new MessagePlatformProtocolException("Telegram updates response was not an array.");
        }

        var messages = new List<PlatformInboundMessage>();
        var nextOffset = offset;
        foreach (var update in result.EnumerateArray())
        {
            if (update.TryGetProperty("update_id", out var updateId)
                && updateId.TryGetInt64(out var sequence))
            {
                nextOffset = Math.Max(nextOffset, sequence + 1);
            }

            if (update.TryGetProperty("message", out var message)
                && TryParseMessage(message, null, out var inbound))
            {
                messages.Add(inbound);
                continue;
            }

            if (update.TryGetProperty("callback_query", out var callback)
                && callback.ValueKind == JsonValueKind.Object
                && callback.TryGetProperty("message", out var callbackMessage)
                && callback.TryGetProperty("from", out var callbackSender)
                && TryParseMessage(
                    callbackMessage,
                    JsonString(callback, "data"),
                    out inbound,
                    callbackSender,
                    "callback:" + JsonString(callback, "id")))
            {
                messages.Add(inbound);
                var callbackId = JsonString(callback, "id");
                if (callbackId.Length > 0)
                {
                    await AcknowledgeCallbackAsync(callbackId, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        return new PlatformPollResult(
            messages,
            nextOffset > 0 ? nextOffset.ToString(CultureInfo.InvariantCulture) : cursor);
    }

    public override async Task<PlatformSendReceipt> SendAsync(
        PlatformOutboundMessage message,
        CancellationToken cancellationToken = default)
    {
        var payload = new JsonObject
        {
            ["chat_id"] = message.DestinationId,
            ["text"] = MessageContentPipeline.ToTelegramHtml(message.Text),
            ["parse_mode"] = "HTML",
            ["disable_web_page_preview"] = true,
        };
        if (long.TryParse(
                message.ReplyToMessageId,
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var replyTo))
        {
            payload["reply_parameters"] = new JsonObject { ["message_id"] = replyTo };
        }

        if (message.Actions.Count > 0)
        {
            var row = new JsonArray();
            foreach (var action in message.Actions.Take(4))
            {
                row.Add(new JsonObject
                {
                    ["text"] = action.Label,
                    ["callback_data"] = action.Value,
                });
            }

            payload["reply_markup"] = new JsonObject
            {
                ["inline_keyboard"] = new JsonArray(row),
            };
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, "sendMessage")
        {
            Content = JsonContent.Create(payload),
        };
        using var document = await SendForJsonAsync(request, cancellationToken).ConfigureAwait(false);
        var result = RequireResult(document.RootElement);
        var receipt = result.TryGetProperty("message_id", out var id) && id.TryGetInt64(out var numericId)
            ? numericId.ToString(CultureInfo.InvariantCulture)
            : throw new MessagePlatformProtocolException("Telegram send response omitted message_id.");
        return new PlatformSendReceipt(receipt);
    }

    private async Task AcknowledgeCallbackAsync(string callbackId, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "answerCallbackQuery")
        {
            Content = JsonContent.Create(new JsonObject { ["callback_query_id"] = callbackId }),
        };
        using var document = await SendForJsonAsync(request, cancellationToken).ConfigureAwait(false);
        _ = RequireResult(document.RootElement);
    }

    private static JsonElement RequireResult(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("ok", out var ok)
            && ok.ValueKind == JsonValueKind.True
            && root.TryGetProperty("result", out var result))
        {
            return result;
        }

        throw new MessagePlatformProtocolException("Telegram API returned an unsuccessful result.");
    }

    private static bool TryParseMessage(
        JsonElement message,
        string? actionValue,
        out PlatformInboundMessage inbound,
        JsonElement? senderOverride = null,
        string? messageIdOverride = null)
    {
        inbound = null!;
        if (message.ValueKind != JsonValueKind.Object
            || !message.TryGetProperty("chat", out var chat))
        {
            return false;
        }

        var sender = senderOverride ?? (message.TryGetProperty("from", out var from) ? from : default);
        var senderId = sender.ValueKind == JsonValueKind.Object
                       && sender.TryGetProperty("id", out var senderValue)
                       && senderValue.TryGetInt64(out var numericSender)
            ? numericSender.ToString(CultureInfo.InvariantCulture)
            : string.Empty;
        var conversationId = chat.TryGetProperty("id", out var chatId)
                             && chatId.TryGetInt64(out var numericChat)
            ? numericChat.ToString(CultureInfo.InvariantCulture)
            : string.Empty;
        var platformMessageId = messageIdOverride
                                ?? (message.TryGetProperty("message_id", out var messageId)
                                    && messageId.TryGetInt64(out var numericMessage)
                                    ? numericMessage.ToString(CultureInfo.InvariantCulture)
                                    : string.Empty);
        if (senderId.Length == 0 || conversationId.Length == 0 || platformMessageId.Length == 0)
        {
            return false;
        }

        var attachments = ParseAttachments(message);
        var text = JsonString(message, "text");
        if (text.Length == 0)
        {
            text = JsonString(message, "caption");
        }
        if (text.Length == 0 && attachments.Count == 0 && string.IsNullOrWhiteSpace(actionValue))
        {
            return false;
        }

        var type = JsonString(chat, "type");
        inbound = new PlatformInboundMessage
        {
            PlatformMessageId = platformMessageId,
            ConversationId = conversationId,
            ConversationType = type == "private" ? "direct" : "channel",
            SenderId = senderId,
            Text = text,
            Title = JsonString(chat, "title"),
            Attachments = attachments,
            ActionValue = actionValue,
        };
        return true;
    }

    private static IReadOnlyList<PlatformAttachment> ParseAttachments(JsonElement message)
    {
        var attachments = new List<PlatformAttachment>();
        if (message.TryGetProperty("document", out var document))
        {
            AddAttachment(attachments, document, "document");
        }
        if (message.TryGetProperty("audio", out var audio))
        {
            AddAttachment(attachments, audio, "audio");
        }
        if (message.TryGetProperty("video", out var video))
        {
            AddAttachment(attachments, video, "video");
        }
        if (message.TryGetProperty("photo", out var photos)
            && photos.ValueKind == JsonValueKind.Array)
        {
            var largest = photos.EnumerateArray().LastOrDefault();
            AddAttachment(attachments, largest, "image/jpeg");
        }

        return attachments;
    }

    private static void AddAttachment(
        ICollection<PlatformAttachment> attachments,
        JsonElement item,
        string fallbackType)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            return;
        }
        var id = JsonString(item, "file_id");
        if (id.Length == 0)
        {
            return;
        }
        var name = JsonString(item, "file_name");
        attachments.Add(new PlatformAttachment(
            id,
            name.Length == 0 ? "telegram-attachment" : name,
            JsonString(item, "mime_type") is { Length: > 0 } mediaType ? mediaType : fallbackType,
            JsonInt64(item, "file_size"),
            id));
    }
}
