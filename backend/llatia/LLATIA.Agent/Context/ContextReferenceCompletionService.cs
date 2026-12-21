
using LLATIA.Agent.Skills;

namespace LLATIA.Agent.Context;

public static class ContextReferenceCompletionService
{
    public const int DefaultLimit = 30;
    public const int MaximumScannedEntries = 10_000;

    private static readonly char[] QuoteRequiredCharacters =
        [' ', '\t', '\r', '\n', '(', ')', '[', ']', '{', '}', '<', '>', '"', '\'', '`'];

    public static SlashCompletionResult Complete(
        string word,
        string workingDirectory,
        int limit = DefaultLimit)
    {
        ArgumentNullException.ThrowIfNull(word);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        limit = Math.Clamp(limit, 1, DefaultLimit);
        if (!word.StartsWith('@'))
        {
            return new SlashCompletionResult([]);
        }

        var root = ResolveExistingLinkAncestor(Path.GetFullPath(workingDirectory));
        if (word.Length == 1)
        {
            return new SlashCompletionResult(
                [
                    Item("@diff", "@diff", "git diff"),
                    Item("@staged", "@staged", "staged diff"),
                    Item("@file:", "@file:", "attach file"),
                    Item("@folder:", "@folder:", "attach folder"),
                    Item("@url:", "@url:", "fetch URL"),
                    Item("@git:", "@git:", "git log"),
                ]);
        }

        var query = word[1..];
        string? prefix = null;
        string pathPart;
        if (query is "file" or "folder")
        {
            prefix = query;
            pathPart = string.Empty;
        }
        else if (query.StartsWith("file:", StringComparison.Ordinal)
                 || query.StartsWith("folder:", StringComparison.Ordinal))
        {
            var separator = query.IndexOf(':');
            prefix = query[..separator];
            pathPart = StripWrappers(query[(separator + 1)..]);
        }
        else
        {
            pathPart = query;
        }

        if (prefix is null
            && pathPart.Trim().Length >= 2
            && pathPart.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]) < 0)
        {
            return FuzzyFiles(root, pathPart.Trim(), limit);
        }

        if (prefix is null)
        {
            return new SlashCompletionResult([]);
        }

        var normalizedPart = pathPart.Replace('/', Path.DirectorySeparatorChar);
        string searchDirectory;
        string match;
        if (normalizedPart.Length == 0)
        {
            searchDirectory = root;
            match = string.Empty;
        }
        else if (normalizedPart.EndsWith(Path.DirectorySeparatorChar))
        {
            searchDirectory = ResolveWithinRoot(root, normalizedPart) ?? string.Empty;
            match = string.Empty;
        }
        else
        {
            var directoryPart = Path.GetDirectoryName(normalizedPart);
            searchDirectory = ResolveWithinRoot(root, directoryPart ?? ".") ?? string.Empty;
            match = Path.GetFileName(normalizedPart);
        }

        if (searchDirectory.Length == 0 || !Directory.Exists(searchDirectory))
        {
            return new SlashCompletionResult([]);
        }

        var wantDirectory = string.Equals(prefix, "folder", StringComparison.Ordinal);
        var items = new List<SlashCompletionItem>();
        try
        {
            foreach (var entry in new DirectoryInfo(searchDirectory)
                         .EnumerateFileSystemInfos()
                         .Where(entry => !entry.Name.StartsWith(".", StringComparison.Ordinal)
                             && !string.Equals(entry.Name, "__pycache__", StringComparison.Ordinal)
                             && !entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                         .OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (match.Length > 0
                    && !entry.Name.StartsWith(match, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var isDirectory = entry is DirectoryInfo;
                if (wantDirectory != isDirectory)
                {
                    continue;
                }
                var relative = NormalizeRelative(Path.GetRelativePath(root, entry.FullName));
                if (isDirectory)
                {
                    relative += "/";
                }
                items.Add(Item(
                    $"@{prefix}:{FormatReferenceValue(relative)}",
                    entry.Name + (isDirectory ? "/" : string.Empty),
                    isDirectory ? "dir" : NormalizeRelative(Path.GetDirectoryName(relative) ?? string.Empty)));
                if (items.Count >= limit)
                {
                    break;
                }
            }
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            return new SlashCompletionResult([]);
        }

        return new SlashCompletionResult(items);
    }

    public static string FormatReferenceValue(string value)
    {
        if (value.Length == 0 || value.IndexOfAny(QuoteRequiredCharacters) < 0)
        {
            return value;
        }
        if (!value.Contains('`'))
        {
            return $"`{value}`";
        }
        if (!value.Contains('"'))
        {
            return $"\"{value}\"";
        }
        if (!value.Contains('\''))
        {
            return $"'{value}'";
        }
        return value;
    }

    public static string NormalizeCompletionText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var separator = text.IndexOf(':');
        if (separator < 0
            || text[..separator] is not ("@file" or "@folder"))
        {
            return text;
        }

        var value = text[(separator + 1)..];
        if (value.Length >= 2
            && value[0] == value[^1]
            && value[0] is '`' or '"' or '\'')
        {
            return text;
        }
        return text[..(separator + 1)] + FormatReferenceValue(value);
    }

    public static bool IsSupportedCompletionText(string text)
    {
        if (text is "@file:" or "@folder:" or "@url:" or "@git:")
        {
            return true;
        }

        var parsed = ContextReferencePromptPreprocessor.Parse(text);
        return parsed.Count == 1
            && parsed[0].Start == 0
            && parsed[0].End == text.Length;
    }

    private static SlashCompletionResult FuzzyFiles(string root, string query, int limit)
    {
        var ranked = new List<(int Rank, int Length, string Relative, string Name)>();
        var pending = new Stack<string>();
        pending.Push(root);
        var scanned = 0;
        while (pending.Count > 0 && scanned < MaximumScannedEntries)
        {
            var directory = pending.Pop();
            FileSystemInfo[] entries;
            try
            {
                entries = new DirectoryInfo(directory)
                    .EnumerateFileSystemInfos()
                    .Where(entry => !entry.Name.StartsWith(".", StringComparison.Ordinal)
                        && !string.Equals(entry.Name, "__pycache__", StringComparison.Ordinal)
                        && !entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    .ToArray();
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var entry in entries)
            {
                scanned++;
                if (entry is DirectoryInfo)
                {
                    pending.Push(entry.FullName);
                    continue;
                }
                var rank = FuzzyRank(entry.Name, query);
                if (rank is null)
                {
                    continue;
                }
                var relative = NormalizeRelative(Path.GetRelativePath(root, entry.FullName));
                ranked.Add((rank.Value, relative.Length, relative, entry.Name));
            }
        }

        var items = ranked
            .OrderBy(candidate => candidate.Rank)
            .ThenBy(candidate => candidate.Length)
            .ThenBy(candidate => candidate.Relative, StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .Select(candidate => Item(
                $"@file:{FormatReferenceValue(candidate.Relative)}",
                candidate.Name,
                NormalizeRelative(Path.GetDirectoryName(candidate.Relative) ?? string.Empty)))
            .ToArray();
        return new SlashCompletionResult(items);
    }

    private static int? FuzzyRank(string name, string query)
    {
        if (name.StartsWith(query, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }
        if (name.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        var index = 0;
        foreach (var character in name)
        {
            if (char.ToUpperInvariant(character) == char.ToUpperInvariant(query[index]))
            {
                index++;
                if (index == query.Length)
                {
                    return 2;
                }
            }
        }
        return null;
    }

    private static string? ResolveWithinRoot(string root, string path)
    {
        try
        {
            var resolved = ResolveExistingLinkAncestor(Path.GetFullPath(path, root));
            var relative = Path.GetRelativePath(root, resolved);
            return !Path.IsPathFullyQualified(relative)
                   && !string.Equals(relative, "..", StringComparison.Ordinal)
                   && !relative.StartsWith(
                       ".." + Path.DirectorySeparatorChar,
                       OperatingSystem.IsWindows()
                           ? StringComparison.OrdinalIgnoreCase
                           : StringComparison.Ordinal)
                ? resolved
                : null;
        }
        catch (Exception exception) when (
            exception is ArgumentException or NotSupportedException or PathTooLongException
                or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string ResolveExistingLinkAncestor(string absolutePath)
    {
        var full = Path.GetFullPath(absolutePath);
        var root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root))
        {
            return full;
        }

        var cursor = root;
        var segments = full[root.Length..].Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        for (var index = 0; index < segments.Length; index++)
        {
            cursor = Path.Combine(cursor, segments[index]);
            if (!File.Exists(cursor) && !Directory.Exists(cursor))
            {
                for (var remainder = index + 1; remainder < segments.Length; remainder++)
                {
                    cursor = Path.Combine(cursor, segments[remainder]);
                }
                break;
            }

            FileSystemInfo info = Directory.Exists(cursor)
                ? new DirectoryInfo(cursor)
                : new FileInfo(cursor);
            cursor = info.ResolveLinkTarget(returnFinalTarget: true)?.FullName
                ?? info.FullName;
        }

        return Path.GetFullPath(cursor);
    }

    private static string StripWrappers(string value) =>
        value.Length >= 2
        && value[0] == value[^1]
        && value[0] is '`' or '"' or '\''
            ? value[1..^1]
            : value;

    private static string NormalizeRelative(string path) => path.Replace('\\', '/');

    private static SlashCompletionItem Item(string text, string display, string meta) =>
        new(text, display, meta, "context");
}
