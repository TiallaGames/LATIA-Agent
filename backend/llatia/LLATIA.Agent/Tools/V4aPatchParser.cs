
using System.Text.RegularExpressions;

namespace LLATIA.Agent.Tools;

internal enum V4aOperationKind
{
    Add,
    Update,
    Delete,
    Move,
}

internal sealed record V4aHunk(
    string OldText,
    string NewText,
    string? ContextHint,
    bool HasChanges);

internal sealed record V4aOperation(
    V4aOperationKind Kind,
    string Path,
    string? Destination,
    IReadOnlyList<V4aHunk> Hunks,
    string? AddedContent = null);

internal sealed record V4aParseResult(
    IReadOnlyList<V4aOperation> Operations,
    string? Error)
{
    public bool Success => Error is null;
}

internal static partial class V4aPatchParser
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);

    [GeneratedRegex(
        "^\\*\\*\\*\\s*(Update|Add|Delete)\\s+File:\\s*(.+)$",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex FileHeaderRegex();

    [GeneratedRegex(
        "^\\*\\*\\*\\s*Move\\s+File:\\s*(.+?)\\s*->\\s*(.+)$",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex MoveHeaderRegex();

    public static V4aParseResult Parse(string patch)
    {
        if (string.IsNullOrWhiteSpace(patch))
        {
            return Failure("patch content required");
        }

        var normalized = patch.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
        var lines = normalized.Split('\n');
        var first = Array.FindIndex(lines, line => line.Trim() == "*** Begin Patch");
        var last = Array.FindLastIndex(lines, line => line.Trim() == "*** End Patch");
        if (first < 0 || last <= first)
        {
            return Failure("V4A patch must contain *** Begin Patch and *** End Patch markers");
        }

        var operations = new List<V4aOperation>();
        var index = first + 1;
        while (index < last)
        {
            if (string.IsNullOrWhiteSpace(lines[index]))
            {
                index++;
                continue;
            }

            var move = MoveHeaderRegex().Match(lines[index]);
            if (move.Success)
            {
                var source = move.Groups[1].Value.Trim();
                var destination = move.Groups[2].Value.Trim();
                var traversal = ValidatePath(source) ?? ValidatePath(destination);
                if (traversal is not null)
                {
                    return Failure(traversal);
                }

                operations.Add(new V4aOperation(
                    V4aOperationKind.Move,
                    source,
                    destination,
                    []));
                index++;
                continue;
            }

            var header = FileHeaderRegex().Match(lines[index]);
            if (!header.Success)
            {
                return Failure($"Unexpected V4A line outside an operation: {lines[index]}");
            }

            var verb = header.Groups[1].Value;
            var path = header.Groups[2].Value.Trim();
            var pathError = ValidatePath(path);
            if (pathError is not null)
            {
                return Failure(pathError);
            }

            index++;
            var bodyStart = index;
            while (index < last
                && !FileHeaderRegex().IsMatch(lines[index])
                && !MoveHeaderRegex().IsMatch(lines[index]))
            {
                index++;
            }

            var body = lines[bodyStart..index];
            switch (verb)
            {
                case "Add":
                {
                    var added = new List<string>();
                    foreach (var line in body)
                    {
                        if (line.StartsWith('+'))
                        {
                            added.Add(line[1..]);
                        }
                        else if (!string.IsNullOrEmpty(line))
                        {
                            return Failure($"Add File body for '{path}' must contain only '+' lines");
                        }
                    }

                    operations.Add(new V4aOperation(
                        V4aOperationKind.Add,
                        path,
                        null,
                        [],
                        string.Join('\n', added)));
                    break;
                }

                case "Delete":
                    if (body.Any(line => !string.IsNullOrWhiteSpace(line)))
                    {
                        return Failure($"Delete File operation for '{path}' cannot have a body");
                    }

                    operations.Add(new V4aOperation(V4aOperationKind.Delete, path, null, []));
                    break;

                case "Update":
                {
                    var hunks = ParseHunks(path, body, out var hunkError);
                    if (hunkError is not null)
                    {
                        return Failure(hunkError);
                    }

                    operations.Add(new V4aOperation(V4aOperationKind.Update, path, null, hunks));
                    break;
                }
            }
        }

        return operations.Count == 0
            ? Failure("V4A patch contains no operations")
            : new V4aParseResult(operations, null);
    }

    public static FuzzyReplaceResult ApplyUpdate(string content, V4aOperation operation)
    {
        var current = content;
        var count = 0;
        var alreadyApplied = 0;
        foreach (var hunk in operation.Hunks)
        {
            if (!hunk.HasChanges)
            {
                continue;
            }

            if (hunk.OldText.Length == 0)
            {
                var insertion = InsertAdditionOnlyHunk(current, hunk);
                if (insertion.Error is not null)
                {
                    return insertion;
                }

                current = insertion.Content;
                count++;
                continue;
            }

            var result = FuzzyTextMatcher.FindAndReplace(
                current,
                hunk.OldText,
                hunk.NewText,
                replaceAll: false);
            if (!result.Success)
            {
                if (FuzzyTextMatcher.IsAlreadyApplied(
                        current,
                        hunk.OldText,
                        hunk.NewText))
                {
                    alreadyApplied++;
                    continue;
                }

                return result with
                {
                    Content = content,
                    MatchCount = 0,
                    Error = $"Could not apply V4A update to '{operation.Path}': {result.Error}",
                };
            }

            current = result.Content;
            count += result.MatchCount;
        }

        if (count == 0 && alreadyApplied > 0)
        {
            return new FuzzyReplaceResult(content, 1, "already_applied", null);
        }

        return count == 0
            ? new FuzzyReplaceResult(content, 0, null, "Patch contains no changes (only context lines were provided)")
            : new FuzzyReplaceResult(current, count, "v4a", null);
    }

    private static IReadOnlyList<V4aHunk> ParseHunks(
        string path,
        IReadOnlyList<string> lines,
        out string? error)
    {
        var hunks = new List<V4aHunk>();
        var oldLines = new List<string>();
        var newLines = new List<string>();
        var removedCount = 0;
        var addedCount = 0;
        string? contextHint = null;

        void FinishHunk()
        {
            if (oldLines.Count == 0 && newLines.Count == 0)
            {
                return;
            }

            hunks.Add(new V4aHunk(
                string.Join('\n', oldLines),
                string.Join('\n', newLines),
                contextHint,
                removedCount > 0 || addedCount > 0));
            oldLines.Clear();
            newLines.Clear();
            removedCount = 0;
            addedCount = 0;
            contextHint = null;
        }

        foreach (var line in lines)
        {
            if (line.StartsWith("@@", StringComparison.Ordinal))
            {
                FinishHunk();
                var trimmed = line.Trim();
                contextHint = trimmed.Length > 4 && trimmed.EndsWith("@@", StringComparison.Ordinal)
                    ? trimmed[2..^2].Trim()
                    : trimmed[2..].Trim();
                if (contextHint.Length == 0)
                {
                    contextHint = null;
                }

                continue;
            }

            if (line.Length == 0)
            {
                continue;
            }

            switch (line[0])
            {
                case ' ':
                    oldLines.Add(line[1..]);
                    newLines.Add(line[1..]);
                    break;
                case '-':
                    oldLines.Add(line[1..]);
                    removedCount++;
                    break;
                case '+':
                    newLines.Add(line[1..]);
                    addedCount++;
                    break;
                default:
                    error = $"Invalid V4A hunk line for '{path}': {line}";
                    return [];
            }
        }

        FinishHunk();
        if (hunks.Count == 0)
        {
            error = $"Update File operation for '{path}' must contain at least one hunk";
            return [];
        }

        error = null;
        return hunks;
    }

    private static FuzzyReplaceResult InsertAdditionOnlyHunk(string content, V4aHunk hunk)
    {
        if (string.IsNullOrEmpty(hunk.ContextHint))
        {
            var appended = content.TrimEnd('\n') + "\n" + hunk.NewText + "\n";
            return new FuzzyReplaceResult(appended, 1, "v4a_addition", null);
        }

        var occurrences = 0;
        var position = 0;
        var found = -1;
        while ((position = content.IndexOf(hunk.ContextHint, position, StringComparison.Ordinal)) >= 0)
        {
            occurrences++;
            found = position;
            position += Math.Max(1, hunk.ContextHint.Length);
        }

        if (occurrences == 0)
        {
            return new FuzzyReplaceResult(
                content,
                0,
                null,
                $"Addition-only hunk context hint '{hunk.ContextHint}' not found");
        }

        if (occurrences > 1)
        {
            return new FuzzyReplaceResult(
                content,
                0,
                null,
                $"Addition-only hunk context hint '{hunk.ContextHint}' is ambiguous ({occurrences} occurrences)");
        }

        var endOfLine = content.IndexOf('\n', found);
        var inserted = endOfLine < 0
            ? content + "\n" + hunk.NewText
            : content[..(endOfLine + 1)] + hunk.NewText + "\n" + content[(endOfLine + 1)..];
        return new FuzzyReplaceResult(inserted, 1, "v4a_addition", null);
    }

    private static string? ValidatePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "V4A file header requires a path";
        }

        var components = path.Split(
            ['/', '\\'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return components.Any(component => component == "..")
            ? $"V4A patch header contains '..' traversal: '{path}'"
            : null;
    }

    private static V4aParseResult Failure(string error) => new([], error);
}
