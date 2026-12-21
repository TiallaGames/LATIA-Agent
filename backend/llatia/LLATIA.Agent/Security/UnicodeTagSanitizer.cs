
using System.Text;
using System.Text.Json.Nodes;

namespace LLATIA.Agent.Security;

public static class UnicodeTagSanitizer
{
    private const char TagHighSurrogate = '\uDB40';
    private const char TagLowStart = '\uDC00';
    private const char TagLowEnd = '\uDC7F';
    private const char TagSpecLowStart = '\uDC20';
    private const char TagSpecLowEnd = '\uDC7E';
    private const char CancelTagLow = '\uDC7F';
    private const char BlackFlagHigh = '\uD83C';
    private const char BlackFlagLow = '\uDFF4';

    public static string StripUnsafeTags(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length < 2 || value.IndexOf(TagHighSurrogate) < 0)
        {
            return value;
        }

        StringBuilder? result = null;
        var copyStart = 0;
        var index = 0;
        while (index < value.Length)
        {
            if (TrySkipEmojiTagSequence(value, index, out var sequenceEnd))
            {
                index = sequenceEnd;
                continue;
            }

            if (IsTagPair(value, index))
            {
                result ??= new StringBuilder(value.Length);
                result.Append(value, copyStart, index - copyStart);
                index += 2;
                copyStart = index;
                continue;
            }

            index++;
        }

        if (result is null)
        {
            return value;
        }

        result.Append(value, copyStart, value.Length - copyStart);
        return result.ToString();
    }

    public static bool ContainsUnsafeTags(string value)
        => !ReferenceEquals(value, StripUnsafeTags(value));

    public static JsonNode? StripJsonStringValues(JsonNode? node)
        => node switch
        {
            null => null,
            JsonValue value when value.TryGetValue<string>(out var text)
                => JsonValue.Create(StripUnsafeTags(text)),
            JsonObject value => StripObject(value),
            JsonArray value => new JsonArray(
                value.Select(StripJsonStringValues).ToArray()),
            _ => node.DeepClone(),
        };

    private static JsonObject StripObject(JsonObject source)
    {
        var result = new JsonObject();
        foreach (var (name, value) in source)
        {
            if (ContainsUnsafeTags(name))
            {
                throw new InvalidDataException(
                    "MCP JSON property names may not contain invisible Unicode TAG characters.");
            }
            result[name] = StripJsonStringValues(value);
        }
        return result;
    }

    private static bool IsTagPair(string value, int index)
        => index + 1 < value.Length
           && value[index] == TagHighSurrogate
           && value[index + 1] is >= TagLowStart and <= TagLowEnd;

    private static bool TrySkipEmojiTagSequence(
        string value,
        int index,
        out int sequenceEnd)
    {
        sequenceEnd = index;
        if (index + 1 >= value.Length
            || value[index] != BlackFlagHigh
            || value[index + 1] != BlackFlagLow)
        {
            return false;
        }

        var cursor = index + 2;
        var specCount = 0;
        while (cursor + 1 < value.Length
               && value[cursor] == TagHighSurrogate
               && value[cursor + 1] is >= TagSpecLowStart and <= TagSpecLowEnd)
        {
            specCount++;
            cursor += 2;
        }

        if (specCount == 0
            || cursor + 1 >= value.Length
            || value[cursor] != TagHighSurrogate
            || value[cursor + 1] != CancelTagLow)
        {
            return false;
        }

        sequenceEnd = cursor + 2;
        return true;
    }
}
