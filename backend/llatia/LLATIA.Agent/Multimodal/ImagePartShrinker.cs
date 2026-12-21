
using System.Buffers.Binary;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using LLATIA.Agent.Providers;
using SkiaSharp;

namespace LLATIA.Agent.Multimodal;

public static partial class ImagePartShrinker
{
    public const int TargetBytes = 4 * 1024 * 1024;
    public const int DefaultMaxDimension = 8_000;

    public static bool TryShrink(
        IReadOnlyList<ModelMessage> messages,
        out IReadOnlyList<ModelMessage> shrunk,
        int maxDimension = DefaultMaxDimension,
        bool force = false)
    {
        ArgumentNullException.ThrowIfNull(messages);
        maxDimension = Math.Clamp(maxDimension, 512, DefaultMaxDimension);
        var changed = false;
        var result = new List<ModelMessage>(messages.Count);
        foreach (var message in messages)
        {
            var content = message.Content?.DeepClone();
            if (content is JsonArray parts)
            {
                foreach (var part in parts.OfType<JsonObject>())
                {
                    changed |= TryShrinkPart(part, maxDimension, force);
                }
            }

            result.Add(new ModelMessage(message.Role, content)
            {
                ToolCalls = message.ToolCalls,
                ToolCallId = message.ToolCallId,
                Name = message.Name,
                CacheablePrefixLength = message.CacheablePrefixLength,
                PromptManifest = message.PromptManifest,
                ReasoningContent = message.ReasoningContent,
                ProviderStateItems = message.ProviderStateItems
                    .Select(item => (JsonObject)item.DeepClone())
                    .ToArray(),
                IsCompressedSummary = message.IsCompressedSummary,
            });
        }

        shrunk = changed ? result : messages;
        return changed;
    }

    public static int ParseMaxDimension(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return DefaultMaxDimension;
        }

        var match = MaxDimensionPattern().Match(message);
        return match.Success && int.TryParse(match.Groups[1].Value, out var parsed)
            ? Math.Clamp(parsed, 512, DefaultMaxDimension)
            : DefaultMaxDimension;
    }

    private static bool TryShrinkPart(JsonObject part, int maxDimension, bool force)
    {
        var type = MultimodalMessageCodec.ReadString(part["type"])?.ToLowerInvariant();
        string? dataUrl = null;
        Action<string>? replace = null;
        if (type is "image_url" or "input_image")
        {
            if (part["image_url"] is JsonObject imageObject)
            {
                dataUrl = MultimodalMessageCodec.ReadString(imageObject["url"]);
                replace = value => imageObject["url"] = value;
            }
            else
            {
                dataUrl = MultimodalMessageCodec.ReadString(part["image_url"]);
                replace = value => part["image_url"] = value;
            }
        }
        else if (type == "image" && part["source"] is JsonObject source
                 && string.Equals(MultimodalMessageCodec.ReadString(source["type"]), "base64", StringComparison.OrdinalIgnoreCase))
        {
            var mediaType = MultimodalMessageCodec.ReadString(source["media_type"]) ?? "image/png";
            var base64 = MultimodalMessageCodec.ReadString(source["data"]);
            dataUrl = base64 is null ? null : $"data:{mediaType};base64,{base64}";
            replace = value =>
            {
                var comma = value.IndexOf(',');
                source["type"] = "base64";
                source["media_type"] = "image/jpeg";
                source["data"] = comma >= 0 ? value[(comma + 1)..] : value;
            };
        }

        if (replace is null || !TryParseDataUrl(dataUrl, out var bytes))
        {
            return false;
        }

        var originalUrl = dataUrl!;
        var exceedsByteBudget = originalUrl.Length > TargetBytes;
        if (!force
            && !exceedsByteBudget
            && TryReadPngDimensions(bytes, out var pngWidth, out var pngHeight)
            && Math.Max(pngWidth, pngHeight) <= maxDimension)
        {
            return false;
        }

        try
        {
            return TryShrinkWithSkia(bytes, originalUrl, maxDimension, force, replace);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return false;
        }
    }

    private static bool TryShrinkWithSkia(
        byte[] bytes,
        string originalUrl,
        int maxDimension,
        bool force,
        Action<string> replace)
    {
        using var original = SKBitmap.Decode(bytes);
        if (original is null || original.Width <= 0 || original.Height <= 0)
        {
            return false;
        }

        var largest = Math.Max(original.Width, original.Height);
        var exceedsByteBudget = originalUrl.Length > TargetBytes;
        var exceedsDimension = largest > maxDimension;
        if (!force && !exceedsByteBudget && !exceedsDimension)
        {
            return false;
        }

        var dimensionScale = Math.Min(1d, (double)maxDimension / largest);
        var byteScale = exceedsByteBudget
            ? Math.Sqrt((double)TargetBytes / originalUrl.Length) * 0.90
            : 1d;
        var scale = Math.Min(dimensionScale, byteScale);
        if (force && scale >= 0.99)
        {
            scale = 0.75;
        }

        var width = Math.Max(1, (int)Math.Floor(original.Width * scale));
        var height = Math.Max(1, (int)Math.Floor(original.Height * scale));
        using var resized = original.Resize(new SKImageInfo(width, height), SKSamplingOptions.Default);
        if (resized is null)
        {
            return false;
        }

        using var image = SKImage.FromBitmap(resized);
        using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, 82);
        var replacement = encoded?.ToArray();
        if (replacement is null)
        {
            return false;
        }

        var replacementUrl = $"data:image/jpeg;base64,{Convert.ToBase64String(replacement)}";
        if (exceedsByteBudget && replacementUrl.Length >= originalUrl.Length)
        {
            return false;
        }

        if (!exceedsByteBudget && !exceedsDimension && replacementUrl.Length >= originalUrl.Length)
        {
            return false;
        }

        replace(replacementUrl);
        return true;
    }

    private static bool TryReadPngDimensions(byte[] bytes, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (bytes.Length < 24
            || bytes[0] != 0x89 || bytes[1] != 0x50 || bytes[2] != 0x4E || bytes[3] != 0x47
            || bytes[4] != 0x0D || bytes[5] != 0x0A || bytes[6] != 0x1A || bytes[7] != 0x0A
            || bytes[12] != (byte)'I' || bytes[13] != (byte)'H'
            || bytes[14] != (byte)'D' || bytes[15] != (byte)'R')
        {
            return false;
        }

        width = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16, 4));
        height = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20, 4));
        return width > 0 && height > 0;
    }

    private static bool TryParseDataUrl(string? value, out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(value)
            || !value.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var marker = value.IndexOf(";base64,", StringComparison.OrdinalIgnoreCase);
        if (marker < 0)
        {
            return false;
        }

        try
        {
            bytes = Convert.FromBase64String(value[(marker + 8)..]);
            return bytes.Length > 0;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    [GeneratedRegex(@"max(?:imum)? allowed size[^0-9]{0,32}(\d{3,5})\s*pixels?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MaxDimensionPattern();
}
