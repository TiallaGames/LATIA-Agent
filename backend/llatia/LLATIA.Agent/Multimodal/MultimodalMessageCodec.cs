
using System.Text.Json;
using System.Text.Json.Nodes;
using LLATIA.Agent.Providers;

namespace LLATIA.Agent.Multimodal;

public static class MultimodalMessageCodec
{
    public const string MetadataKey = "_llatia_multimodal";

    public static string SerializeReferences(IReadOnlyList<ImageAttachmentReference> attachments)
    {
        ArgumentNullException.ThrowIfNull(attachments);
        return new JsonObject
        {
            [MetadataKey] = new JsonObject
            {
                ["version"] = 1,
                ["images"] = JsonSerializer.SerializeToNode(attachments),
            },
        }.ToJsonString();
    }

    public static IReadOnlyList<ImageAttachmentReference> ReadReferences(string? metadata)
        => ReadReferences(metadata, replayOnly: false);

    public static IReadOnlyList<ImageAttachmentReference> ReadReplayReferences(string? metadata)
        => ReadReferences(metadata, replayOnly: true);

    public static string? RetireReplay(string? metadata)
    {
        if (!TryReadEnvelope(metadata, out var root, out var envelope)
            || ReadImages(envelope).Count == 0
            || IsReplayRetired(envelope))
        {
            return metadata;
        }

        envelope["replay"] = false;
        return root.ToJsonString();
    }

    private static IReadOnlyList<ImageAttachmentReference> ReadReferences(
        string? metadata,
        bool replayOnly)
    {
        if (!TryReadEnvelope(metadata, out _, out var envelope)
            || replayOnly && IsReplayRetired(envelope))
        {
            return Array.Empty<ImageAttachmentReference>();
        }

        return ReadImages(envelope);
    }

    private static bool TryReadEnvelope(
        string? metadata,
        out JsonObject root,
        out JsonObject envelope)
    {
        root = null!;
        envelope = null!;
        if (string.IsNullOrWhiteSpace(metadata))
        {
            return false;
        }

        try
        {
            root = JsonNode.Parse(metadata) as JsonObject ?? new JsonObject();
            envelope = root[MetadataKey] as JsonObject ?? new JsonObject();
            return root.ContainsKey(MetadataKey) && root[MetadataKey] is JsonObject;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static IReadOnlyList<ImageAttachmentReference> ReadImages(JsonObject envelope)
    {
        try
        {
            return envelope["images"]?.Deserialize<ImageAttachmentReference[]>()
                   ?? Array.Empty<ImageAttachmentReference>();
        }
        catch (JsonException)
        {
            return Array.Empty<ImageAttachmentReference>();
        }
    }

    private static bool IsReplayRetired(JsonObject envelope)
        => envelope["replay"] is JsonValue value
           && value.TryGetValue<bool>(out var replay)
           && !replay;

    public static async Task<JsonNode> BuildContentAsync(
        string? text,
        IReadOnlyList<ImageAttachmentReference> attachments,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(attachments);
        if (attachments.Count == 0)
        {
            return JsonValue.Create(text ?? string.Empty)!;
        }

        var names = string.Join(", ", attachments.Select(item => item.Name));
        var displayText = string.IsNullOrWhiteSpace(text)
            ? $"Please inspect the attached image(s): {names}."
            : $"{text}\n\nAttached image(s): {names}.";
        var parts = new JsonArray
        {
            new JsonObject { ["type"] = "text", ["text"] = displayText },
        };
        foreach (var attachment in attachments)
        {
            cancellationToken.ThrowIfCancellationRequested();
            byte[] bytes;
            try
            {
                bytes = await File.ReadAllBytesAsync(attachment.Path, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException(
                    $"Attached image '{attachment.Name}' is no longer readable.",
                    exception);
            }

            parts.Add(new JsonObject
            {
                ["type"] = "image_url",
                ["image_url"] = new JsonObject
                {
                    ["url"] = $"data:{attachment.MediaType};base64,{Convert.ToBase64String(bytes)}",
                },
            });
        }

        return parts;
    }

    public static bool ContainsImages(IReadOnlyList<ModelMessage> messages)
        => messages.Any(message => ContainsImages(message.Content));

    public static bool TryStripImagesForRetry(
        IReadOnlyList<ModelMessage> messages,
        out IReadOnlyList<ModelMessage> stripped)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var changed = false;
        var result = new List<ModelMessage>(messages.Count);
        foreach (var message in messages)
        {
            JsonNode? content;
            if (message.Content is JsonArray parts)
            {
                var retained = new JsonArray();
                foreach (var part in parts)
                {
                    if (part is JsonObject partObject && IsImagePart(partObject))
                    {
                        changed = true;
                        continue;
                    }

                    retained.Add(part?.DeepClone());
                }

                content = retained.Count == 0
                    ? JsonValue.Create("[Attached image omitted for this retry because the provider could not decode it.]")
                    : retained;
            }
            else
            {
                content = message.Content?.DeepClone();
            }

            result.Add(CloneMessage(message, content));
        }

        stripped = changed ? result : messages;
        return changed;
    }

    internal static bool ContainsImages(JsonNode? content)
        => content is JsonArray parts && parts.OfType<JsonObject>().Any(IsImagePart);

    private static bool IsImagePart(JsonObject part)
        => ReadString(part["type"]) is { } type
           && (string.Equals(type, "image_url", StringComparison.OrdinalIgnoreCase)
               || string.Equals(type, "input_image", StringComparison.OrdinalIgnoreCase)
               || string.Equals(type, "image", StringComparison.OrdinalIgnoreCase));

    private static ModelMessage CloneMessage(ModelMessage message, JsonNode? content)
        => new(message.Role, content)
        {
            ToolCalls = message.ToolCalls
                .Select(call => call with { Arguments = call.Arguments?.DeepClone() })
                .ToArray(),
            ToolCallId = message.ToolCallId,
            Name = message.Name,
            CacheablePrefixLength = message.CacheablePrefixLength,
            PromptManifest = message.PromptManifest,
            ReasoningContent = message.ReasoningContent,
            ProviderStateItems = message.ProviderStateItems
                .Select(item => (JsonObject)item.DeepClone())
                .ToArray(),
            IsCompressedSummary = message.IsCompressedSummary,
        };

    internal static string? ReadString(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
