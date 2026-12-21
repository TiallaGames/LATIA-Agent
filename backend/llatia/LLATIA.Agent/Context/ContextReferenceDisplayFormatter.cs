
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LLATIA.Agent.Context;

public static class ContextReferenceDisplayFormatter
{
    public const string MetadataHeader = "--- LLATIA Context Reference Index ---";
    public const string WarningsHeader = "--- Context Warnings ---";
    public const string AttachedHeader = "--- Attached Context ---";

    private const string MetadataPrefix = "<!-- llatia-context-references:v2:";
    private const string MetadataSuffix = " -->";
    private const int MaximumMetadataPayloadCharacters = 2 * 1024 * 1024;
    private const int MaximumMetadataDirectives = 4096;
    private const int MaximumDirectiveCharacters = 16 * 1024;
    private const int MaximumOriginalMessageCharacters = 4 * 1024;

    private static readonly Regex StagedBlock = new(
        @"^🧾 git diff --staged \(",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(100));

    private static readonly Regex DiffBlock = new(
        @"^🧾 git diff \(",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(100));

    private static readonly Regex GitLogBlock = new(
        @"^🧾 git log -(?<count>\d+) -p \(",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(100));

    internal static string CreateMetadata(
        string originalMessage,
        IEnumerable<string> directives)
    {
        ArgumentNullException.ThrowIfNull(originalMessage);
        ArgumentNullException.ThrowIfNull(directives);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var bounded = directives
            .Where(directive => !string.IsNullOrWhiteSpace(directive))
            .Where(directive => directive.Length <= MaximumDirectiveCharacters)
            .Where(directive => directive.IndexOfAny(['\r', '\n']) < 0)
            .Where(seen.Add)
            .Take(MaximumMetadataDirectives)
            .ToArray();
        var payload = new ReferenceMetadataPayload(
            originalMessage.Length <= MaximumOriginalMessageCharacters
                ? originalMessage
                : null,
            bounded);
        var json = JsonSerializer.SerializeToUtf8Bytes(payload);
        return MetadataPrefix + Convert.ToBase64String(json) + MetadataSuffix;
    }

    public static string RestoreDirectives(string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (TryReadMetadata(
                content,
                out var contextStart,
                out var originalMessage,
                out var indexedDirectives))
        {
            if (originalMessage is not null)
            {
                return originalMessage;
            }
            return Combine(indexedDirectives, content[..contextStart]);
        }

        return RestoreLegacyContextRow(content);
    }

    private static bool TryReadMetadata(
        string content,
        out int contextStart,
        out string? originalMessage,
        out IReadOnlyList<string> directives)
    {
        contextStart = -1;
        originalMessage = null;
        directives = [];
        var firstContextHeader = FirstNonNegative(
            FindLineHeader(content, WarningsHeader),
            FindLineHeader(content, AttachedHeader));
        if (firstContextHeader < 0)
        {
            return false;
        }
        var searchFrom = 0;
        while (searchFrom < content.Length)
        {
            var prefixIndex = content.IndexOf(MetadataPrefix, searchFrom, StringComparison.Ordinal);
            if (prefixIndex < 0)
            {
                return false;
            }

            var suffixIndex = content.IndexOf(MetadataSuffix, prefixIndex, StringComparison.Ordinal);
            var lineEnd = content.IndexOf('\n', prefixIndex);
            if (suffixIndex < 0 || (lineEnd >= 0 && suffixIndex > lineEnd))
            {
                searchFrom = prefixIndex + MetadataPrefix.Length;
                continue;
            }

            var headerIndex = content.LastIndexOf(
                MetadataHeader,
                prefixIndex,
                StringComparison.Ordinal);
            if (headerIndex < 0
                || headerIndex >= firstContextHeader
                || !IsLineStart(content, headerIndex)
                || !IsSingleLineBreak(content.AsSpan(
                    headerIndex + MetadataHeader.Length,
                    prefixIndex - headerIndex - MetadataHeader.Length)))
            {
                searchFrom = prefixIndex + MetadataPrefix.Length;
                continue;
            }

            var encoded = content[
                (prefixIndex + MetadataPrefix.Length)..suffixIndex];
            if (encoded.Length > MaximumMetadataPayloadCharacters
                || !TryDecodeMetadata(
                    encoded,
                    out var decodedOriginal,
                    out var decodedDirectives))
            {
                searchFrom = prefixIndex + MetadataPrefix.Length;
                continue;
            }

            contextStart = headerIndex;
            originalMessage = decodedOriginal;
            directives = decodedDirectives;
            return true;
        }

        return false;
    }

    private static bool TryDecodeMetadata(
        string encoded,
        out string? originalMessage,
        out IReadOnlyList<string> directives)
    {
        originalMessage = null;
        directives = [];
        try
        {
            var bytes = Convert.FromBase64String(encoded);
            var payload = JsonSerializer.Deserialize<ReferenceMetadataPayload>(bytes);
            var values = payload?.Directives;
            if (values is null
                || values.Length > MaximumMetadataDirectives
                || payload!.OriginalMessage?.Length > MaximumOriginalMessageCharacters)
            {
                return false;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var validated = new List<string>(values.Length);
            foreach (var value in values)
            {
                if (string.IsNullOrWhiteSpace(value)
                    || value.Length > MaximumDirectiveCharacters
                    || value.IndexOfAny(['\r', '\n']) >= 0)
                {
                    return false;
                }

                var parsed = ContextReferencePromptPreprocessor.Parse(value);
                if (parsed.Count != 1
                    || parsed[0].Start != 0
                    || parsed[0].End != value.Length)
                {
                    return false;
                }
                if (seen.Add(value))
                {
                    validated.Add(value);
                }
            }

            originalMessage = payload.OriginalMessage;
            directives = validated;
            return true;
        }
        catch (Exception exception) when (
            exception is FormatException or JsonException or NotSupportedException)
        {
            return false;
        }
    }

    private static string RestoreLegacyContextRow(string content)
    {
        var warningsIndex = FindLineHeader(content, WarningsHeader);
        var attachedIndex = FindLineHeader(content, AttachedHeader);
        if (attachedIndex < 0)
        {
            return warningsIndex < 0
                ? content
                : content[..warningsIndex].Trim();
        }

        var naturalEnd = warningsIndex >= 0 && warningsIndex < attachedIndex
            ? warningsIndex
            : attachedIndex;
        var candidates = new List<(int Start, string Text)>();
        var attachedStart = attachedIndex + AttachedHeader.Length;
        var attached = content[attachedStart..];
        var lineOffset = 0;
        var insideFence = false;
        var insideUntrustedFrame = false;
        foreach (var rawLine in attached.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (insideUntrustedFrame)
            {
                if (line.Contains("</untrusted_tool_result>", StringComparison.Ordinal))
                {
                    insideUntrustedFrame = false;
                }
                lineOffset += rawLine.Length + 1;
                continue;
            }
            if (line.StartsWith("<untrusted_tool_result ", StringComparison.Ordinal))
            {
                insideUntrustedFrame = true;
                lineOffset += rawLine.Length + 1;
                continue;
            }
            if (line.StartsWith("```", StringComparison.Ordinal))
            {
                insideFence = !insideFence;
                lineOffset += rawLine.Length + 1;
                continue;
            }
            if (insideFence)
            {
                lineOffset += rawLine.Length + 1;
                continue;
            }

            if (IsTrustedDirectiveLabel(line))
            {
                var parsed = ContextReferencePromptPreprocessor.Parse(line).FirstOrDefault();
                if (parsed is not null)
                {
                    candidates.Add((lineOffset + parsed.Start, parsed.Raw));
                }
            }
            if (StagedBlock.IsMatch(line))
            {
                candidates.Add((lineOffset, "@staged"));
            }
            else if (DiffBlock.IsMatch(line))
            {
                candidates.Add((lineOffset, "@diff"));
            }
            var git = GitLogBlock.Match(line);
            if (git.Success
                && int.TryParse(
                    git.Groups["count"].Value,
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var count))
            {
                candidates.Add((lineOffset, $"@git:{count.ToString(CultureInfo.InvariantCulture)}"));
            }
            lineOffset += rawLine.Length + 1;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var recovered = candidates
            .OrderBy(candidate => candidate.Start)
            .Select(candidate => candidate.Text)
            .Where(seen.Add)
            .ToArray();
        return Combine(recovered, content[..naturalEnd]);
    }

    private static string Combine(IReadOnlyList<string> directives, string naturalText)
    {
        var natural = naturalText.Trim();
        if (directives.Count == 0)
        {
            return natural;
        }

        var restored = string.Join(Environment.NewLine, directives);
        return natural.Length == 0
            ? restored
            : restored + Environment.NewLine + Environment.NewLine + natural;
    }

    private static int FindLineHeader(string content, string header)
    {
        var searchFrom = 0;
        while (searchFrom < content.Length)
        {
            var index = content.IndexOf(header, searchFrom, StringComparison.Ordinal);
            if (index < 0)
            {
                return -1;
            }
            var end = index + header.Length;
            if (IsLineStart(content, index)
                && (end == content.Length || content[end] is '\r' or '\n'))
            {
                return index;
            }
            searchFrom = index + header.Length;
        }
        return -1;
    }

    private static bool IsLineStart(string content, int index) =>
        index == 0 || content[index - 1] == '\n';

    private static bool IsSingleLineBreak(ReadOnlySpan<char> value) =>
        value.SequenceEqual("\n") || value.SequenceEqual("\r\n");

    private static int FirstNonNegative(int left, int right)
    {
        if (left < 0)
        {
            return right;
        }
        if (right < 0)
        {
            return left;
        }
        return Math.Min(left, right);
    }

    private static bool IsTrustedDirectiveLabel(string line) =>
        line.StartsWith("📄 @", StringComparison.Ordinal)
        || line.StartsWith("📁 @", StringComparison.Ordinal)
        || line.StartsWith("📎 @", StringComparison.Ordinal)
        || line.StartsWith("🌐 @", StringComparison.Ordinal);

    private sealed record ReferenceMetadataPayload(
        string? OriginalMessage,
        string[] Directives);
}
