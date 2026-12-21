using System.Globalization;
using System.Text.Json;

namespace LLATIA.Agent.State;

public enum RemoteHistoryPaginationKind
{
    Complete,
    ServerCursor,
    LatestOffset,
}

public sealed record RemoteHistoryPageEnvelope(
    string ResolvedSessionId,
    IReadOnlyList<JsonElement> Messages,
    RemoteHistoryPaginationKind PaginationKind,
    bool HasMore,
    string? UpstreamNextCursor,
    int RawReturned);

public static class RemoteHistoryProtocol
{
    public static RemoteHistoryPageEnvelope Parse(
        JsonElement root,
        string requestedSessionId,
        int requestedLimit)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestedSessionId);
        if (requestedLimit <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(requestedLimit));
        }

        var messages = FindMessageArray(root)
            ?.EnumerateArray()
            .Where(static item => item.ValueKind == JsonValueKind.Object)
            .Select(static item => item.Clone())
            .ToArray()
            ?? [];
        var resolvedSessionId = ReadString(root, "resolvedSessionId")
                                ?? ReadString(root, "session_id")
                                ?? ReadString(root, "sessionId")
                                ?? requestedSessionId;

        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("pagination", out var pagination)
            || pagination.ValueKind != JsonValueKind.Object)
        {
            return new RemoteHistoryPageEnvelope(
                resolvedSessionId,
                messages,
                RemoteHistoryPaginationKind.Complete,
                HasMore: false,
                UpstreamNextCursor: null,
                RawReturned: messages.Length);
        }

        var rawReturned = ReadInt32(pagination, "returned") ?? messages.Length;
        rawReturned = Math.Max(0, rawReturned);
        if (rawReturned != messages.Length)
        {
            throw new InvalidDataException(
                "The remote history pagination count does not match its message payload.");
        }

        var hasMore = ReadBoolean(pagination, "has_more")
                      ?? ReadBoolean(pagination, "hasMore");
        var upstreamCursor = ReadString(pagination, "next_cursor")
                             ?? ReadString(pagination, "nextCursor");
        if (hasMore is not null || upstreamCursor is not null)
        {
            if (hasMore == true && upstreamCursor is null)
            {
                throw new InvalidDataException(
                    "The remote history response reported another cursor page without a next cursor.");
            }

            var cursorHasMore = hasMore ?? true;
            RequireDurableUniqueMessageIds(messages);
            return new RemoteHistoryPageEnvelope(
                resolvedSessionId,
                messages,
                RemoteHistoryPaginationKind.ServerCursor,
                cursorHasMore,
                cursorHasMore ? upstreamCursor : null,
                rawReturned);
        }

        RequireDurableUniqueMessageIds(messages);
        return new RemoteHistoryPageEnvelope(
            resolvedSessionId,
            messages,
            RemoteHistoryPaginationKind.LatestOffset,
            HasMore: rawReturned >= requestedLimit,
            UpstreamNextCursor: null,
            RawReturned: rawReturned);
    }

    private static void RequireDurableUniqueMessageIds(IReadOnlyList<JsonElement> messages)
    {
        var seen = new HashSet<long>();
        foreach (var message in messages)
        {
            if (message.ValueKind != JsonValueKind.Object
                || !message.TryGetProperty("id", out var idElement)
                || !idElement.TryGetInt64(out var id)
                || id <= 0)
            {
                throw new InvalidDataException(
                    "A paged remote history response contained a message without a durable positive id.");
            }

            if (!seen.Add(id))
            {
                throw new InvalidDataException(
                    "A paged remote history response contained duplicate message ids.");
            }
        }
    }

    public static IReadOnlyList<T> SelectOlderOffsetPage<T>(
        IReadOnlyList<T> incoming,
        long? beforeExclusive,
        Func<T, long> messageIdSelector)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        ArgumentNullException.ThrowIfNull(messageIdSelector);
        if (beforeExclusive is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(beforeExclusive));
        }

        var seen = new HashSet<long>();
        var selected = new List<(long Id, int Ordinal, T Item)>(incoming.Count);
        for (var index = 0; index < incoming.Count; index++)
        {
            var item = incoming[index];
            var id = messageIdSelector(item);
            if (id <= 0
                || beforeExclusive is { } boundary && id >= boundary
                || !seen.Add(id))
            {
                continue;
            }

            selected.Add((id, index, item));
        }

        selected.Sort(static (left, right) =>
        {
            var idComparison = left.Id.CompareTo(right.Id);
            return idComparison != 0 ? idComparison : left.Ordinal.CompareTo(right.Ordinal);
        });
        return selected.Select(static entry => entry.Item).ToArray();
    }

    private static JsonElement? FindMessageArray(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array)
        {
            return root;
        }

        foreach (var name in new[] { "messages", "data" })
        {
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty(name, out var value)
                && value.ValueKind == JsonValueKind.Array)
            {
                return value;
            }
        }

        return null;
    }

    private static string? ReadString(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty(name, out var value)
            || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        var text = value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : value.ToString();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static int? ReadInt32(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty(name, out var value))
        {
            return null;
        }

        if (value.TryGetInt32(out var number))
        {
            return number;
        }

        return int.TryParse(
            value.ToString(),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out number)
            ? number
            : null;
    }

    private static bool? ReadBoolean(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(value.GetString(), out var parsed) => parsed,
            _ => null,
        };
    }
}

public enum RemoteHistoryCursorKind
{
    ServerCursor,
    LatestOffset,
}

public sealed record RemoteHistoryCursor(
    RemoteHistoryCursorKind Kind,
    string RequestedSessionId,
    string ResolvedSessionId,
    string? UpstreamCursor,
    int Offset,
    long? BeforeMessageId);

public static class RemoteHistoryCursorCodec
{
    public const int CurrentVersion = 1;

    private const int MaximumCursorLength = 8192;

    public static string EncodeServer(
        string requestedSessionId,
        string resolvedSessionId,
        string upstreamCursor)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(upstreamCursor);
        return Encode(
            RemoteHistoryCursorKind.ServerCursor,
            requestedSessionId,
            resolvedSessionId,
            upstreamCursor,
            offset: 0,
            beforeMessageId: null);
    }

    public static string EncodeOffset(
        string requestedSessionId,
        string resolvedSessionId,
        int offset,
        long beforeMessageId)
    {
        if (offset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(offset));
        }

        if (beforeMessageId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(beforeMessageId));
        }

        return Encode(
            RemoteHistoryCursorKind.LatestOffset,
            requestedSessionId,
            resolvedSessionId,
            upstreamCursor: null,
            offset,
            beforeMessageId);
    }

    public static bool TryDecodeBound(
        string? encoded,
        string expectedRequestedSessionId,
        out RemoteHistoryCursor cursor)
    {
        cursor = null!;
        if (string.IsNullOrWhiteSpace(encoded)
            || encoded.Length > MaximumCursorLength
            || string.IsNullOrWhiteSpace(expectedRequestedSessionId)
            || !IsBase64Url(encoded))
        {
            return false;
        }

        try
        {
            var normalized = encoded.Replace('-', '+').Replace('_', '/');
            normalized += (normalized.Length % 4) switch
            {
                0 => string.Empty,
                2 => "==",
                3 => "=",
                _ => throw new FormatException("Invalid base64url length."),
            };
            using var document = JsonDocument.Parse(Convert.FromBase64String(normalized));
            var root = document.RootElement;
            var version = ReadInt64(root, "v");
            var kindText = ReadString(root, "kind");
            var requestedSessionId = ReadString(root, "requestedSessionId");
            var resolvedSessionId = ReadString(root, "resolvedSessionId");
            if (version != CurrentVersion
                || requestedSessionId is null
                || resolvedSessionId is null
                || !string.Equals(
                    requestedSessionId,
                    expectedRequestedSessionId,
                    StringComparison.Ordinal))
            {
                return false;
            }

            if (string.Equals(kindText, "server", StringComparison.Ordinal))
            {
                var upstream = ReadString(root, "upstreamCursor");
                if (upstream is null)
                {
                    return false;
                }

                cursor = new RemoteHistoryCursor(
                    RemoteHistoryCursorKind.ServerCursor,
                    requestedSessionId,
                    resolvedSessionId,
                    upstream,
                    Offset: 0,
                    BeforeMessageId: null);
                return true;
            }

            if (!string.Equals(kindText, "offset", StringComparison.Ordinal)
                || ReadInt64(root, "offset") is not { } rawOffset
                || rawOffset is < 0 or > int.MaxValue
                || ReadInt64(root, "beforeMessageId") is not { } beforeMessageId
                || beforeMessageId <= 0)
            {
                return false;
            }

            cursor = new RemoteHistoryCursor(
                RemoteHistoryCursorKind.LatestOffset,
                requestedSessionId,
                resolvedSessionId,
                UpstreamCursor: null,
                (int)rawOffset,
                beforeMessageId);
            return true;
        }
        catch (Exception exception) when (exception is FormatException
                                          or JsonException
                                          or ArgumentException
                                          or OverflowException)
        {
            return false;
        }
    }

    private static string Encode(
        RemoteHistoryCursorKind kind,
        string requestedSessionId,
        string resolvedSessionId,
        string? upstreamCursor,
        int offset,
        long? beforeMessageId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestedSessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(resolvedSessionId);
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            v = CurrentVersion,
            kind = kind == RemoteHistoryCursorKind.ServerCursor ? "server" : "offset",
            requestedSessionId,
            resolvedSessionId,
            upstreamCursor,
            offset,
            beforeMessageId,
        });
        var encoded = Convert.ToBase64String(payload)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
        if (encoded.Length > MaximumCursorLength)
        {
            throw new ArgumentException("The upstream history cursor is too long.", nameof(upstreamCursor));
        }

        return encoded;
    }

    private static string? ReadString(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty(name, out var value)
            || value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var text = value.GetString();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static long? ReadInt64(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.TryGetInt64(out var number) ? number : null;
    }

    private static bool IsBase64Url(string value)
    {
        foreach (var character in value)
        {
            if (!char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_'))
            {
                return false;
            }
        }

        return true;
    }
}
