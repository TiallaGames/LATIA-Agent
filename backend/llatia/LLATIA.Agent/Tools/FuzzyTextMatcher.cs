
using System.Text;

namespace LLATIA.Agent.Tools;

public sealed record FuzzyReplaceResult(
    string Content,
    int MatchCount,
    string? Strategy,
    string? Error)
{
    public bool Success => Error is null && MatchCount > 0;
}

public static class FuzzyTextMatcher
{
    private static readonly IReadOnlyDictionary<char, string> UnicodeMap =
        new Dictionary<char, string>
        {
            ['\u201c'] = "\"",
            ['\u201d'] = "\"",
            ['\u2018'] = "'",
            ['\u2019'] = "'",
            ['\u2014'] = "--",
            ['\u2013'] = "-",
            ['\u2026'] = "...",
            ['\u00a0'] = " ",
        };

    public static FuzzyReplaceResult FindAndReplace(
        string content,
        string oldString,
        string newString,
        bool replaceAll = false)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(oldString);
        ArgumentNullException.ThrowIfNull(newString);

        if (oldString.Length == 0)
        {
            return Failure(content, "old_string cannot be empty");
        }

        if (string.IsNullOrWhiteSpace(oldString))
        {
            return Failure(content, "old_string is only whitespace; provide non-blank text to match");
        }

        if (string.Equals(oldString, newString, StringComparison.Ordinal))
        {
            return Failure(content, "old_string and new_string are identical");
        }

        (string Name, Func<string, string, List<TextSpan>> Find)[] strategies =
        [
            ("exact", FindExact),
            ("line_trimmed", FindLineTrimmed),
            ("whitespace_normalized", FindWhitespaceNormalized),
            ("indentation_flexible", FindIndentationFlexible),
            ("escape_normalized", FindEscapeNormalized),
            ("trimmed_boundary", FindTrimmedBoundary),
            ("unicode_normalized", FindUnicodeNormalized),
            ("block_anchor", FindBlockAnchor),
            ("context_aware", FindContextAware),
        ];

        foreach (var strategy in strategies)
        {
            var matches = strategy.Find(content, oldString);
            if (matches.Count == 0)
            {
                continue;
            }

            if (matches.Count > 1 && !replaceAll)
            {
                return Failure(
                    content,
                    $"Found {matches.Count} matches for old_string. Provide more context to make it unique, or use replace_all=true. Matches:\n{FormatMatchLocations(content, matches)}");
            }

            if (replaceAll
                && matches.Count > 1
                && strategy.Name is "block_anchor" or "context_aware")
            {
                return Failure(
                    content,
                    $"Found {matches.Count} approximate matches via the '{strategy.Name}' strategy; replace_all only applies to precise matches. Provide the exact text, including whitespace.");
            }

            if (strategy.Name != "exact")
            {
                var driftError = DetectEscapeDrift(content, matches, oldString, newString);
                if (driftError is not null)
                {
                    return Failure(content, driftError);
                }
            }

            var effectiveNew = MaybeUnescapeNewString(newString, content, matches);
            if (strategy.Name == "unicode_normalized")
            {
                effectiveNew = PreserveUnicode(content, matches, oldString, effectiveNew);
            }

            var replaced = ApplyReplacements(
                content,
                matches,
                effectiveNew,
                strategy.Name == "exact" ? null : oldString);
            return new FuzzyReplaceResult(replaced, matches.Count, strategy.Name, null);
        }

        return Failure(content, "Could not find a match for old_string in the file");
    }

    public static bool IsAlreadyApplied(
        string content,
        string oldString,
        string newString)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(oldString);
        ArgumentNullException.ThrowIfNull(newString);
        return !string.IsNullOrWhiteSpace(oldString)
               && newString.Trim().Length >= 8
               && content.Contains(newString, StringComparison.Ordinal)
               && (string.Equals(oldString, newString, StringComparison.Ordinal)
                   || !content.Contains(oldString, StringComparison.Ordinal));
    }

    public static string FormatNoMatchHint(
        string? error,
        int matchCount,
        string oldString,
        string content,
        int contextLines = 2,
        int maxResults = 3)
    {
        if (matchCount != 0
            || error is null
            || !error.StartsWith("Could not find", StringComparison.Ordinal)
            || string.IsNullOrEmpty(oldString)
            || string.IsNullOrEmpty(content))
        {
            return string.Empty;
        }

        var oldLines = SplitLines(oldString);
        var contentLines = SplitLines(content);
        var anchor = oldLines.FirstOrDefault(line => !string.IsNullOrWhiteSpace(line))?.Trim();
        if (string.IsNullOrEmpty(anchor))
        {
            return string.Empty;
        }

        var candidates = contentLines
            .Select((line, index) => (Line: line, Index: index, Score: Similarity(anchor, line.Trim())))
            .Where(candidate => candidate.Line.Trim().Length > 0 && candidate.Score > .30)
            .OrderByDescending(candidate => candidate.Score)
            .Take(Math.Max(1, maxResults))
            .ToArray();
        if (candidates.Length == 0)
        {
            return string.Empty;
        }

        var snippets = new List<string>();
        var seen = new HashSet<(int Start, int End)>();
        foreach (var candidate in candidates)
        {
            var start = Math.Max(0, candidate.Index - contextLines);
            var end = Math.Min(contentLines.Length, candidate.Index + oldLines.Length + contextLines);
            if (!seen.Add((start, end)))
            {
                continue;
            }

            snippets.Add(string.Join(
                '\n',
                Enumerable.Range(start, end - start)
                    .Select(index => $"{index + 1,4}| {contentLines[index]}")));
        }

        if (snippets.Count == 0)
        {
            return string.Empty;
        }

        var hint = "\n\nDid you mean one of these sections?\n"
                   + string.Join("\n---\n", snippets);
        var sentAnchor = oldLines.First(line => !string.IsNullOrWhiteSpace(line));
        var bestLine = candidates[0].Line;
        if (string.Equals(bestLine.Trim(), sentAnchor.Trim(), StringComparison.Ordinal)
            && !string.Equals(bestLine, sentAnchor, StringComparison.Ordinal))
        {
            hint += "\n\nWhitespace difference detected (→ = tab, · = space):\n"
                    + $"  file has: {VisualizeLeadingWhitespace(bestLine)}\n"
                    + $"  you sent: {VisualizeLeadingWhitespace(sentAnchor)}\n"
                    + "Use the exact leading whitespace shown in 'file has'.";
        }

        return hint;
    }

    private static string FormatMatchLocations(
        string content,
        IReadOnlyList<TextSpan> matches,
        int maximum = 5)
    {
        var rows = new List<string>();
        foreach (var match in matches.Take(Math.Max(1, maximum)))
        {
            var line = 1;
            for (var index = 0; index < match.Start; index++)
            {
                if (content[index] == '\n')
                {
                    line++;
                }
            }

            var lineStart = match.Start == 0
                ? 0
                : content.LastIndexOf('\n', match.Start - 1) + 1;
            var lineEnd = content.IndexOf('\n', lineStart);
            if (lineEnd < 0)
            {
                lineEnd = content.Length;
            }

            var snippet = content[lineStart..lineEnd].Trim();
            if (snippet.Length > 80)
            {
                snippet = snippet[..77] + "...";
            }

            rows.Add($"  L{line}: {snippet}");
        }

        if (matches.Count > maximum)
        {
            rows.Add($"  ... and {matches.Count - maximum} more");
        }

        return string.Join('\n', rows);
    }

    private static string VisualizeLeadingWhitespace(string line)
    {
        var visible = new StringBuilder(line.Length);
        var index = 0;
        while (index < line.Length && line[index] is ' ' or '\t')
        {
            visible.Append(line[index] == '\t' ? '→' : '·');
            index++;
        }

        return visible.Append(line.AsSpan(index)).ToString();
    }

    private static FuzzyReplaceResult Failure(string content, string error) =>
        new(content, 0, null, error);

    private static List<TextSpan> FindExact(string content, string pattern)
    {
        var matches = new List<TextSpan>();
        var start = 0;
        while (start <= content.Length - pattern.Length)
        {
            var position = content.IndexOf(pattern, start, StringComparison.Ordinal);
            if (position < 0)
            {
                break;
            }

            matches.Add(new TextSpan(position, position + pattern.Length));
            start = position + pattern.Length;
        }

        return matches;
    }

    private static List<TextSpan> FindLineTrimmed(string content, string pattern)
    {
        var contentLines = SplitLines(content);
        var patternLines = SplitLines(pattern).Select(line => line.Trim()).ToArray();
        return FindLineWindows(
            content,
            contentLines,
            contentLines.Select(line => line.Trim()).ToArray(),
            patternLines);
    }

    private static List<TextSpan> FindWhitespaceNormalized(string content, string pattern)
    {
        var normalizedContent = NormalizeWhitespace(content);
        var normalizedPattern = NormalizeWhitespace(pattern).Text;
        var normalizedMatches = FindExact(normalizedContent.Text, normalizedPattern);
        return normalizedMatches
            .Where(span => span.Start < normalizedContent.OriginalStarts.Count && span.End > span.Start)
            .Select(span => new TextSpan(
                normalizedContent.OriginalStarts[span.Start],
                normalizedContent.OriginalEnds[span.End - 1]))
            .ToList();
    }

    private static List<TextSpan> FindIndentationFlexible(string content, string pattern)
    {
        var contentLines = SplitLines(content);
        var patternLines = SplitLines(pattern).Select(TrimLeading).ToArray();
        return FindLineWindows(
            content,
            contentLines,
            contentLines.Select(TrimLeading).ToArray(),
            patternLines);
    }

    private static List<TextSpan> FindEscapeNormalized(string content, string pattern)
    {
        var unescaped = pattern
            .Replace("\\n", "\n", StringComparison.Ordinal)
            .Replace("\\t", "\t", StringComparison.Ordinal)
            .Replace("\\r", "\r", StringComparison.Ordinal);
        return string.Equals(unescaped, pattern, StringComparison.Ordinal)
            ? []
            : FindExact(content, unescaped);
    }

    private static List<TextSpan> FindTrimmedBoundary(string content, string pattern)
    {
        var patternLines = SplitLines(pattern);
        if (patternLines.Length == 0)
        {
            return [];
        }

        patternLines[0] = patternLines[0].Trim();
        if (patternLines.Length > 1)
        {
            patternLines[^1] = patternLines[^1].Trim();
        }

        var contentLines = SplitLines(content);
        var matches = new List<TextSpan>();
        for (var index = 0; index + patternLines.Length <= contentLines.Length; index++)
        {
            var block = contentLines.Skip(index).Take(patternLines.Length).ToArray();
            block[0] = block[0].Trim();
            if (block.Length > 1)
            {
                block[^1] = block[^1].Trim();
            }

            if (block.SequenceEqual(patternLines, StringComparer.Ordinal))
            {
                matches.Add(LineSpan(content, contentLines, index, index + patternLines.Length));
            }
        }

        return matches;
    }

    private static List<TextSpan> FindUnicodeNormalized(string content, string pattern)
    {
        var normalizedContent = NormalizeUnicode(content);
        var normalizedPattern = NormalizeUnicode(pattern).Text;
        if (string.Equals(normalizedContent.Text, content, StringComparison.Ordinal)
            && string.Equals(normalizedPattern, pattern, StringComparison.Ordinal))
        {
            return [];
        }

        var normalizedMatches = FindExact(normalizedContent.Text, normalizedPattern);
        if (normalizedMatches.Count == 0)
        {
            var normalizedLines = SplitLines(normalizedContent.Text);
            normalizedMatches = FindLineWindows(
                normalizedContent.Text,
                normalizedLines,
                normalizedLines.Select(line => line.Trim()).ToArray(),
                SplitLines(normalizedPattern).Select(line => line.Trim()).ToArray());
        }

        return normalizedMatches
            .Where(span => span.Start < normalizedContent.OriginalStarts.Count && span.End > span.Start)
            .Select(span => new TextSpan(
                normalizedContent.OriginalStarts[span.Start],
                normalizedContent.OriginalEnds[span.End - 1]))
            .ToList();
    }

    private static List<TextSpan> FindBlockAnchor(string content, string pattern)
    {
        var normalizedPatternLines = SplitLines(NormalizeUnicode(pattern).Text);
        if (normalizedPatternLines.Length < 2)
        {
            return [];
        }

        var originalLines = SplitLines(content);
        var normalizedContentLines = SplitLines(NormalizeUnicode(content).Text);
        var first = normalizedPatternLines[0].Trim();
        var last = normalizedPatternLines[^1].Trim();
        var candidates = new List<int>();
        for (var index = 0;
             index + normalizedPatternLines.Length <= normalizedContentLines.Length;
             index++)
        {
            if (string.Equals(normalizedContentLines[index].Trim(), first, StringComparison.Ordinal)
                && string.Equals(
                    normalizedContentLines[index + normalizedPatternLines.Length - 1].Trim(),
                    last,
                    StringComparison.Ordinal))
            {
                candidates.Add(index);
            }
        }

        var threshold = candidates.Count == 1 ? .50 : .70;
        var matches = new List<TextSpan>();
        foreach (var index in candidates)
        {
            var similarity = normalizedPatternLines.Length <= 2
                ? 1
                : Similarity(
                    string.Join('\n', normalizedContentLines[(index + 1)..(index + normalizedPatternLines.Length - 1)]),
                    string.Join('\n', normalizedPatternLines[1..^1]));
            if (similarity >= threshold)
            {
                matches.Add(LineSpan(
                    content,
                    originalLines,
                    index,
                    index + normalizedPatternLines.Length));
            }
        }

        return matches;
    }

    private static List<TextSpan> FindContextAware(string content, string pattern)
    {
        var patternLines = SplitLines(pattern);
        var contentLines = SplitLines(content);
        if (patternLines.Length == 0)
        {
            return [];
        }

        var matches = new List<TextSpan>();
        for (var index = 0; index + patternLines.Length <= contentLines.Length; index++)
        {
            var similar = 0;
            for (var line = 0; line < patternLines.Length; line++)
            {
                if (Similarity(patternLines[line].Trim(), contentLines[index + line].Trim()) >= .80)
                {
                    similar++;
                }
            }

            if (similar >= patternLines.Length * .5)
            {
                matches.Add(LineSpan(content, contentLines, index, index + patternLines.Length));
            }
        }

        return matches;
    }

    private static List<TextSpan> FindLineWindows(
        string content,
        string[] originalLines,
        string[] normalizedContentLines,
        string[] normalizedPatternLines)
    {
        var matches = new List<TextSpan>();
        for (var index = 0;
             index + normalizedPatternLines.Length <= normalizedContentLines.Length;
             index++)
        {
            if (normalizedContentLines.AsSpan(index, normalizedPatternLines.Length)
                .SequenceEqual(normalizedPatternLines))
            {
                matches.Add(LineSpan(
                    content,
                    originalLines,
                    index,
                    index + normalizedPatternLines.Length));
            }
        }

        return matches;
    }

    private static TextSpan LineSpan(
        string content,
        string[] contentLines,
        int startLine,
        int endLine)
    {
        var start = 0;
        for (var index = 0; index < startLine; index++)
        {
            start += contentLines[index].Length + 1;
        }

        var end = 0;
        for (var index = 0; index < endLine; index++)
        {
            end += contentLines[index].Length + 1;
        }

        end = Math.Min(content.Length, Math.Max(start, end - 1));
        return new TextSpan(start, end);
    }

    private static string ApplyReplacements(
        string content,
        IReadOnlyList<TextSpan> matches,
        string newString,
        string? oldString)
    {
        var result = content;
        foreach (var match in matches.OrderByDescending(match => match.Start))
        {
            var replacement = oldString is null
                ? newString
                : ReindentReplacement(content[match.Start..match.End], oldString, newString);
            result = result[..match.Start] + replacement + result[match.End..];
        }

        return result;
    }

    private static string? DetectEscapeDrift(
        string content,
        IReadOnlyList<TextSpan> matches,
        string oldString,
        string newString)
    {
        if (!newString.Contains("\\'", StringComparison.Ordinal)
            && !newString.Contains("\\\"", StringComparison.Ordinal))
        {
            return null;
        }

        var regions = string.Concat(matches.Select(match => content[match.Start..match.End]));
        foreach (var suspect in new[] { "\\'", "\\\"" })
        {
            if (newString.Contains(suspect, StringComparison.Ordinal)
                && oldString.Contains(suspect, StringComparison.Ordinal)
                && !regions.Contains(suspect, StringComparison.Ordinal))
            {
                return $"Escape-drift detected: old_string and new_string contain literal {suspect}, but the matched file region does not. Re-read the file and retry without the spurious backslash.";
            }
        }

        return null;
    }

    private static string MaybeUnescapeNewString(
        string newString,
        string content,
        IReadOnlyList<TextSpan> matches)
    {
        if (!newString.Contains("\\t", StringComparison.Ordinal)
            && !newString.Contains("\\r", StringComparison.Ordinal))
        {
            return newString;
        }

        var regions = string.Concat(matches.Select(match => content[match.Start..match.End]));
        var result = newString;
        if (regions.Contains('\t'))
        {
            result = result.Replace("\\t", "\t", StringComparison.Ordinal);
        }

        if (regions.Contains('\r'))
        {
            result = result.Replace("\\r", "\r", StringComparison.Ordinal);
        }

        return result;
    }

    private static string ReindentReplacement(
        string fileRegion,
        string oldString,
        string newString)
    {
        if (newString.Length == 0)
        {
            return newString;
        }

        var oldFirst = SplitLines(oldString).FirstOrDefault(line => !string.IsNullOrWhiteSpace(line));
        var fileFirst = SplitLines(fileRegion).FirstOrDefault(line => !string.IsNullOrWhiteSpace(line));
        if (oldFirst is null || fileFirst is null)
        {
            return newString;
        }

        var oldIndent = LeadingWhitespace(oldFirst);
        var fileIndent = LeadingWhitespace(fileFirst);
        if (string.Equals(oldIndent, fileIndent, StringComparison.Ordinal))
        {
            return newString;
        }

        return string.Join(
            '\n',
            SplitLines(newString).Select(line =>
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    return line;
                }

                return line.StartsWith(oldIndent, StringComparison.Ordinal)
                    ? fileIndent + line[oldIndent.Length..]
                    : fileIndent + TrimLeading(line);
            }));
    }

    private static string PreserveUnicode(
        string content,
        IReadOnlyList<TextSpan> matches,
        string oldString,
        string newString)
    {
        var fileRegion = string.Concat(matches.Select(match => content[match.Start..match.End]));
        var normalizedOld = NormalizeUnicode(oldString).Text;
        var normalizedFile = NormalizeUnicode(fileRegion);
        if (!string.Equals(normalizedOld, normalizedFile.Text, StringComparison.Ordinal)
            || (long)(normalizedOld.Length + 1) * (newString.Length + 1) > 2_000_000)
        {
            return newString;
        }

        var distance = BuildEditDistance(normalizedOld, newString);
        var output = new StringBuilder();
        var oldIndex = 0;
        var newIndex = 0;
        var lastOriginalIndex = -1;
        while (oldIndex < normalizedOld.Length || newIndex < newString.Length)
        {
            if (oldIndex < normalizedOld.Length
                && newIndex < newString.Length
                && normalizedOld[oldIndex] == newString[newIndex])
            {
                var originalIndex = normalizedFile.OriginalStarts[oldIndex];
                if (originalIndex != lastOriginalIndex)
                {
                    output.Append(fileRegion[originalIndex]);
                    lastOriginalIndex = originalIndex;
                }

                oldIndex++;
                newIndex++;
                continue;
            }

            var current = distance[oldIndex, newIndex];
            if (oldIndex < normalizedOld.Length
                && newIndex < newString.Length
                && distance[oldIndex + 1, newIndex + 1] <= current)
            {
                output.Append(newString[newIndex]);
                oldIndex++;
                newIndex++;
                lastOriginalIndex = -1;
            }
            else if (newIndex < newString.Length
                && (oldIndex == normalizedOld.Length
                    || distance[oldIndex, newIndex + 1] <= distance[oldIndex + 1, newIndex]))
            {
                output.Append(newString[newIndex++]);
                lastOriginalIndex = -1;
            }
            else
            {
                oldIndex++;
                lastOriginalIndex = -1;
            }
        }

        return output.ToString();
    }

    private static int[,] BuildEditDistance(string left, string right)
    {
        var distance = new int[left.Length + 1, right.Length + 1];
        for (var index = left.Length; index >= 0; index--)
        {
            distance[index, right.Length] = left.Length - index;
        }

        for (var index = right.Length; index >= 0; index--)
        {
            distance[left.Length, index] = right.Length - index;
        }

        for (var leftIndex = left.Length - 1; leftIndex >= 0; leftIndex--)
        {
            for (var rightIndex = right.Length - 1; rightIndex >= 0; rightIndex--)
            {
                if (left[leftIndex] == right[rightIndex])
                {
                    distance[leftIndex, rightIndex] = distance[leftIndex + 1, rightIndex + 1];
                }
                else
                {
                    distance[leftIndex, rightIndex] = 1 + Math.Min(
                        distance[leftIndex + 1, rightIndex + 1],
                        Math.Min(
                            distance[leftIndex + 1, rightIndex],
                            distance[leftIndex, rightIndex + 1]));
                }
            }
        }

        return distance;
    }

    private static NormalizedText NormalizeWhitespace(string value)
    {
        var output = new StringBuilder(value.Length);
        var starts = new List<int>(value.Length);
        var ends = new List<int>(value.Length);
        for (var index = 0; index < value.Length; index++)
        {
            if (value[index] is ' ' or '\t')
            {
                var start = index;
                while (index + 1 < value.Length && value[index + 1] is ' ' or '\t')
                {
                    index++;
                }

                output.Append(' ');
                starts.Add(start);
                ends.Add(index + 1);
            }
            else
            {
                output.Append(value[index]);
                starts.Add(index);
                ends.Add(index + 1);
            }
        }

        return new NormalizedText(output.ToString(), starts, ends);
    }

    private static NormalizedText NormalizeUnicode(string value)
    {
        var output = new StringBuilder(value.Length);
        var starts = new List<int>(value.Length);
        var ends = new List<int>(value.Length);
        for (var index = 0; index < value.Length; index++)
        {
            var replacement = UnicodeMap.TryGetValue(value[index], out var mapped)
                ? mapped
                : value[index].ToString();
            foreach (var character in replacement)
            {
                output.Append(character);
                starts.Add(index);
                ends.Add(index + 1);
            }
        }

        return new NormalizedText(output.ToString(), starts, ends);
    }

    private static double Similarity(string left, string right)
    {
        if (left.Length == 0 && right.Length == 0)
        {
            return 1;
        }

        var matches = MatchingBlockLength(left, 0, left.Length, right, 0, right.Length);
        return 2d * matches / (left.Length + right.Length);
    }

    private static int MatchingBlockLength(
        string left,
        int leftStart,
        int leftEnd,
        string right,
        int rightStart,
        int rightEnd)
    {
        var (bestLeft, bestRight, length) = LongestCommonSubstring(
            left,
            leftStart,
            leftEnd,
            right,
            rightStart,
            rightEnd);
        if (length == 0)
        {
            return 0;
        }

        return length
            + MatchingBlockLength(left, leftStart, bestLeft, right, rightStart, bestRight)
            + MatchingBlockLength(
                left,
                bestLeft + length,
                leftEnd,
                right,
                bestRight + length,
                rightEnd);
    }

    private static (int Left, int Right, int Length) LongestCommonSubstring(
        string left,
        int leftStart,
        int leftEnd,
        string right,
        int rightStart,
        int rightEnd)
    {
        var previous = new int[rightEnd - rightStart + 1];
        var bestLength = 0;
        var bestLeft = leftStart;
        var bestRight = rightStart;
        for (var leftIndex = leftStart; leftIndex < leftEnd; leftIndex++)
        {
            var current = new int[previous.Length];
            for (var rightIndex = rightStart; rightIndex < rightEnd; rightIndex++)
            {
                if (left[leftIndex] != right[rightIndex])
                {
                    continue;
                }

                var relative = rightIndex - rightStart + 1;
                current[relative] = previous[relative - 1] + 1;
                if (current[relative] > bestLength)
                {
                    bestLength = current[relative];
                    bestLeft = leftIndex - bestLength + 1;
                    bestRight = rightIndex - bestLength + 1;
                }
            }

            previous = current;
        }

        return (bestLeft, bestRight, bestLength);
    }

    private static string LeadingWhitespace(string value)
    {
        var count = 0;
        while (count < value.Length && value[count] is ' ' or '\t')
        {
            count++;
        }

        return value[..count];
    }

    private static string TrimLeading(string value) => value.TrimStart(' ', '\t');

    private static string[] SplitLines(string value) => value.Split('\n');

    private readonly record struct TextSpan(int Start, int End);

    private sealed record NormalizedText(
        string Text,
        IReadOnlyList<int> OriginalStarts,
        IReadOnlyList<int> OriginalEnds);
}
