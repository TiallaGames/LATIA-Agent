using System.Text.Json;

namespace LLATIA.Agent.State;

public sealed record SessionMessagePage(
    IReadOnlyList<MessageRecord> Messages,
    bool HasMore,
    long? NextBeforeMessageId);

public sealed record SessionHistoryCursor(
    string RequestedSessionId,
    string ResolvedSessionId,
    long BeforeMessageId);

public static class SessionHistoryCursorCodec
{
    public const int CurrentVersion = 1;

    private const int MaximumCursorLength = 4096;

    public static string Encode(
        string requestedSessionId,
        string resolvedSessionId,
        long beforeMessageId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestedSessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(resolvedSessionId);
        if (beforeMessageId <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(beforeMessageId),
                "A history cursor boundary must be a positive message id.");
        }

        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            v = CurrentVersion,
            requestedSessionId,
            resolvedSessionId,
            beforeMessageId,
        });
        return Convert.ToBase64String(payload)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    public static bool TryDecodeBound(
        string? encoded,
        string expectedRequestedSessionId,
        string expectedResolvedSessionId,
        out SessionHistoryCursor cursor)
    {
        cursor = null!;
        if (string.IsNullOrWhiteSpace(encoded)
            || encoded.Length > MaximumCursorLength
            || string.IsNullOrWhiteSpace(expectedRequestedSessionId)
            || string.IsNullOrWhiteSpace(expectedResolvedSessionId)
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

            var bytes = Convert.FromBase64String(normalized);
            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("v", out var version)
                || !version.TryGetInt32(out var parsedVersion)
                || parsedVersion != CurrentVersion
                || !TryReadRequiredString(root, "requestedSessionId", out var requestedSessionId)
                || !TryReadRequiredString(root, "resolvedSessionId", out var resolvedSessionId)
                || !root.TryGetProperty("beforeMessageId", out var boundary)
                || !boundary.TryGetInt64(out var beforeMessageId)
                || beforeMessageId <= 0
                || !string.Equals(
                    requestedSessionId,
                    expectedRequestedSessionId,
                    StringComparison.Ordinal)
                || !string.Equals(
                    resolvedSessionId,
                    expectedResolvedSessionId,
                    StringComparison.Ordinal))
            {
                return false;
            }

            cursor = new SessionHistoryCursor(
                requestedSessionId,
                resolvedSessionId,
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

    private static bool TryReadRequiredString(
        JsonElement root,
        string propertyName,
        out string value)
    {
        value = string.Empty;
        if (!root.TryGetProperty(propertyName, out var property)
            || property.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = property.GetString() ?? string.Empty;
        return !string.IsNullOrWhiteSpace(value);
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

public static class RetainedHistoryPageMerger
{
    public static int PrependUniqueOlder<T>(
        IList<T> retained,
        IReadOnlyList<T> incoming,
        ISet<long> retainedMessageIds,
        Func<T, long> messageIdSelector,
        long? beforeExclusive = null)
    {
        ArgumentNullException.ThrowIfNull(retained);
        ArgumentNullException.ThrowIfNull(incoming);
        ArgumentNullException.ThrowIfNull(retainedMessageIds);
        ArgumentNullException.ThrowIfNull(messageIdSelector);
        if (beforeExclusive is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(beforeExclusive));
        }

        var pageIds = new HashSet<long>();
        var selected = new List<(long Id, int Ordinal, T Item)>(incoming.Count);
        for (var index = 0; index < incoming.Count; index++)
        {
            var item = incoming[index];
            var id = messageIdSelector(item);
            if (id <= 0
                || beforeExclusive is { } boundary && id >= boundary
                || retainedMessageIds.Contains(id)
                || !pageIds.Add(id))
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

        for (var index = selected.Count - 1; index >= 0; index--)
        {
            retained.Insert(0, selected[index].Item);
        }

        foreach (var entry in selected)
        {
            retainedMessageIds.Add(entry.Id);
        }

        return selected.Count;
    }
}
