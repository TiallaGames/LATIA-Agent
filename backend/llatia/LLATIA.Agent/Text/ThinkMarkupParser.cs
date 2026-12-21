using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LLATIA.Agent.Text;

public sealed record ThinkMarkupSegment(string Text, bool IsComplete);

public sealed record ThinkMarkupParseResult(
    string VisibleText,
    IReadOnlyList<ThinkMarkupSegment> Segments,
    bool HasPendingTag)
{
    public string CombinedReasoning => string.Join(
        "\n\n",
        Segments
            .Select(segment => segment.Text)
            .Where(text => !string.IsNullOrWhiteSpace(text)));
}

public sealed record ThinkMarkupDetails(
    string NativeReasoning,
    IReadOnlyList<ThinkMarkupSegment> Segments);

public static class ThinkMarkupParser
{
    private const string DetailsKind = "llatia.think-segments.v1";
    private const string ThinkName = "think";

    private static readonly JsonSerializerOptions DetailsJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static ThinkMarkupParseResult Parse(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return new ThinkMarkupParseResult(string.Empty, Array.Empty<ThinkMarkupSegment>(), false);
        }

        if (raw.IndexOf('<') < 0)
        {
            return new ThinkMarkupParseResult(raw, Array.Empty<ThinkMarkupSegment>(), false);
        }

        var visible = new StringBuilder(raw.Length);
        var segments = new List<ThinkMarkupSegment>();
        StringBuilder? currentReasoning = null;
        var depth = 0;
        var cursor = 0;
        var pendingTag = false;
        var sawThinkTag = false;
        var fencedMarker = '\0';
        var fencedMarkerLength = 0;
        var inlineBacktickLength = 0;

        while (cursor < raw.Length)
        {
            if (TryReadCodeDelimiter(
                    raw,
                    cursor,
                    ref fencedMarker,
                    ref fencedMarkerLength,
                    ref inlineBacktickLength,
                    out var delimiterLength))
            {
                Append(raw, cursor, delimiterLength, depth, visible, currentReasoning);
                cursor += delimiterLength;
                continue;
            }

            var insideCode = fencedMarker != '\0' || inlineBacktickLength > 0;
            if (!insideCode && raw[cursor] == '<' && !IsEscaped(raw, cursor))
            {
                var status = TryReadThinkTag(raw, cursor, out var tag);
                if (status == TagReadStatus.Pending)
                {
                    pendingTag = true;
                    break;
                }

                if (status == TagReadStatus.Complete)
                {
                    cursor = tag.End;
                    var isFirstMarker = !sawThinkTag;
                    sawThinkTag = true;
                    if (tag.IsSelfClosing)
                    {
                        continue;
                    }

                    if (!tag.IsClosing)
                    {
                        if (depth == 0)
                        {
                            currentReasoning = new StringBuilder();
                        }

                        depth++;
                        continue;
                    }

                    if (depth == 0)
                    {
                        if (isFirstMarker)
                        {
                            var prefix = visible.ToString();
                            if (!string.IsNullOrWhiteSpace(prefix))
                            {
                                segments.Add(new ThinkMarkupSegment(prefix, IsComplete: true));
                            }

                            visible.Clear();
                            continue;
                        }

                        visible.Append(raw, tag.Start, tag.End - tag.Start);
                        continue;
                    }

                    depth--;
                    if (depth == 0 && currentReasoning is not null)
                    {
                        segments.Add(new ThinkMarkupSegment(currentReasoning.ToString(), IsComplete: true));
                        currentReasoning = null;
                    }

                    continue;
                }
            }

            Append(raw, cursor, 1, depth, visible, currentReasoning);
            cursor++;
        }

        if (depth > 0 && currentReasoning is not null)
        {
            segments.Add(new ThinkMarkupSegment(currentReasoning.ToString(), IsComplete: false));
        }

        return new ThinkMarkupParseResult(visible.ToString(), segments, pendingTag);
    }

    public static string? SerializeDetails(
        string? nativeReasoning,
        IReadOnlyList<ThinkMarkupSegment>? segments)
    {
        var normalizedNative = nativeReasoning ?? string.Empty;
        var normalizedSegments = segments?
            .Where(segment => !string.IsNullOrWhiteSpace(segment.Text))
            .ToArray() ?? Array.Empty<ThinkMarkupSegment>();
        if (string.IsNullOrWhiteSpace(normalizedNative) && normalizedSegments.Length == 0)
        {
            return null;
        }

        return JsonSerializer.Serialize(
            new PersistedDetails(DetailsKind, normalizedNative, normalizedSegments),
            DetailsJsonOptions);
    }

    public static bool TryDeserializeDetails(string? json, out ThinkMarkupDetails details)
    {
        details = new ThinkMarkupDetails(string.Empty, Array.Empty<ThinkMarkupSegment>());
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            var persisted = JsonSerializer.Deserialize<PersistedDetails>(json, DetailsJsonOptions);
            if (persisted is null || !string.Equals(persisted.Kind, DetailsKind, StringComparison.Ordinal))
            {
                return false;
            }

            details = new ThinkMarkupDetails(
                persisted.NativeReasoning ?? string.Empty,
                persisted.Segments ?? Array.Empty<ThinkMarkupSegment>());
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static void Append(
        string raw,
        int start,
        int length,
        int depth,
        StringBuilder visible,
        StringBuilder? reasoning)
    {
        if (depth > 0)
        {
            reasoning?.Append(raw, start, length);
        }
        else
        {
            visible.Append(raw, start, length);
        }
    }

    private static bool TryReadCodeDelimiter(
        string raw,
        int cursor,
        ref char fencedMarker,
        ref int fencedMarkerLength,
        ref int inlineBacktickLength,
        out int delimiterLength)
    {
        delimiterLength = 0;
        var marker = raw[cursor];
        if (marker is not ('`' or '~'))
        {
            return false;
        }

        var runLength = CountRun(raw, cursor, marker);
        var atFenceStart = IsFenceLineStart(raw, cursor);
        if (fencedMarker != '\0')
        {
            if (atFenceStart
                && marker == fencedMarker
                && runLength >= fencedMarkerLength
                && IsFenceCloser(raw, cursor + runLength))
            {
                fencedMarker = '\0';
                fencedMarkerLength = 0;
            }

            delimiterLength = runLength;
            return true;
        }

        if (inlineBacktickLength == 0 && atFenceStart && runLength >= 3)
        {
            fencedMarker = marker;
            fencedMarkerLength = runLength;
            delimiterLength = runLength;
            return true;
        }

        if (marker != '`')
        {
            return false;
        }

        if (inlineBacktickLength == 0)
        {
            inlineBacktickLength = runLength;
        }
        else if (inlineBacktickLength == runLength)
        {
            inlineBacktickLength = 0;
        }

        delimiterLength = runLength;
        return true;
    }

    private static bool IsFenceCloser(string raw, int cursor)
    {
        if (cursor >= raw.Length)
        {
            return false;
        }

        for (var index = cursor; index < raw.Length && raw[index] != '\n'; index++)
        {
            if (raw[index] is not (' ' or '\t' or '\r'))
            {
                return false;
            }
        }

        return true;
    }

    private static int CountRun(string raw, int cursor, char marker)
    {
        var end = cursor + 1;
        while (end < raw.Length && raw[end] == marker)
        {
            end++;
        }

        return end - cursor;
    }

    private static bool IsEscaped(string raw, int cursor)
    {
        var backslashes = 0;
        for (var index = cursor - 1; index >= 0 && raw[index] == '\\'; index--)
        {
            backslashes++;
        }

        return backslashes % 2 == 1;
    }

    private static bool IsFenceLineStart(string raw, int cursor)
    {
        var lineStart = raw.LastIndexOf('\n', Math.Max(0, cursor - 1));
        lineStart = lineStart < 0 ? 0 : lineStart + 1;
        var indentation = cursor - lineStart;
        if (indentation > 3)
        {
            return false;
        }

        for (var index = lineStart; index < cursor; index++)
        {
            if (raw[index] != ' ')
            {
                return false;
            }
        }

        return true;
    }

    private static TagReadStatus TryReadThinkTag(string raw, int start, out ThinkTag tag)
    {
        tag = default;
        var cursor = start + 1;
        var closing = false;
        if (cursor < raw.Length && raw[cursor] == '/')
        {
            closing = true;
            cursor++;
        }

        for (var nameIndex = 0; nameIndex < ThinkName.Length; nameIndex++)
        {
            if (cursor >= raw.Length)
            {
                return PrefixMatches(raw, start) ? TagReadStatus.Pending : TagReadStatus.None;
            }

            if (char.ToLowerInvariant(raw[cursor]) != ThinkName[nameIndex])
            {
                return TagReadStatus.None;
            }

            cursor++;
        }

        if (cursor >= raw.Length)
        {
            return TagReadStatus.Pending;
        }

        if (raw[cursor] is not ('>' or '/' or ' ' or '\t' or '\r' or '\n'))
        {
            return TagReadStatus.None;
        }

        if (closing)
        {
            while (cursor < raw.Length && char.IsWhiteSpace(raw[cursor]))
            {
                cursor++;
            }

            if (cursor >= raw.Length)
            {
                return TagReadStatus.Pending;
            }

            if (raw[cursor] != '>')
            {
                return TagReadStatus.None;
            }

            tag = new ThinkTag(start, cursor + 1, IsClosing: true, IsSelfClosing: false);
            return TagReadStatus.Complete;
        }

        if (raw[cursor] == '/')
        {
            cursor++;
            while (cursor < raw.Length && char.IsWhiteSpace(raw[cursor]))
            {
                cursor++;
            }

            if (cursor >= raw.Length)
            {
                return TagReadStatus.Pending;
            }

            if (raw[cursor] != '>')
            {
                return TagReadStatus.None;
            }

            tag = new ThinkTag(start, cursor + 1, IsClosing: false, IsSelfClosing: true);
            return TagReadStatus.Complete;
        }

        var quote = '\0';
        for (; cursor < raw.Length; cursor++)
        {
            var character = raw[cursor];
            if (quote != '\0')
            {
                if (character == quote)
                {
                    quote = '\0';
                }

                continue;
            }

            if (character is '\'' or '"')
            {
                quote = character;
                continue;
            }

            if (character != '>')
            {
                continue;
            }

            var beforeClose = cursor - 1;
            while (beforeClose >= start && char.IsWhiteSpace(raw[beforeClose]))
            {
                beforeClose--;
            }

            tag = new ThinkTag(
                start,
                cursor + 1,
                IsClosing: false,
                IsSelfClosing: beforeClose >= start && raw[beforeClose] == '/');
            return TagReadStatus.Complete;
        }

        return TagReadStatus.Pending;
    }

    private static bool PrefixMatches(string raw, int start)
    {
        var candidate = raw[start..];
        return "<think".StartsWith(candidate, StringComparison.OrdinalIgnoreCase)
               || "</think".StartsWith(candidate, StringComparison.OrdinalIgnoreCase);
    }

    private enum TagReadStatus
    {
        None,
        Pending,
        Complete,
    }

    private readonly record struct ThinkTag(
        int Start,
        int End,
        bool IsClosing,
        bool IsSelfClosing);

    private sealed record PersistedDetails(
        string Kind,
        string? NativeReasoning,
        IReadOnlyList<ThinkMarkupSegment>? Segments);
}
