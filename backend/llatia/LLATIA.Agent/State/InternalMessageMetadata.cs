namespace LLATIA.Agent.State;

public static class InternalMessageMetadata
{
    public const string Prefix = "internal:";

    public static string Create(string source)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        var normalized = source.Trim().ToLowerInvariant();
        if (normalized.Contains(':', StringComparison.Ordinal))
        {
            throw new ArgumentException("An internal message source cannot contain ':'.", nameof(source));
        }

        return Prefix + normalized;
    }

    public static bool IsInternal(string? effectDisposition)
        => effectDisposition?.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) == true;

    public static string? GetSource(string? effectDisposition)
    {
        if (!IsInternal(effectDisposition))
        {
            return null;
        }

        var source = effectDisposition![Prefix.Length..].Trim();
        return source.Length == 0 ? null : source.ToLowerInvariant();
    }
}
