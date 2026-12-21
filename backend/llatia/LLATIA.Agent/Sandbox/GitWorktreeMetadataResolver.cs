namespace LLATIA.Agent.Sandbox;

internal sealed record SandboxSupplementaryScope(string Path, bool Writable);

internal static class GitWorktreeMetadataResolver
{
    private const int MaximumControlFileBytes = 8 * 1024;
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    public static IReadOnlyList<SandboxSupplementaryScope> Resolve(
        string workspaceRoot,
        bool writable)
    {
        var workspace = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        var gitPointer = Path.Combine(workspace, ".git");
        if (!File.Exists(gitPointer) || Directory.Exists(gitPointer))
        {
            return [];
        }

        try
        {
            var pointer = ReadPlainControlFile(gitPointer);
            const string prefix = "gitdir:";
            if (!pointer.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return [];
            }

            var adminDirectory = ResolveRelative(
                workspace,
                pointer[prefix.Length..].Trim());
            RequirePlainDirectoryChain(adminDirectory);
            var commonPointer = ReadPlainControlFile(Path.Combine(adminDirectory, "commondir"));
            var commonDirectory = ResolveRelative(adminDirectory, commonPointer.Trim());
            RequirePlainDirectoryChain(commonDirectory);
            if (!string.Equals(
                    Path.GetFileName(commonDirectory),
                    ".git",
                    StringComparison.OrdinalIgnoreCase))
            {
                return [];
            }

            var relativeAdmin = Path.GetRelativePath(commonDirectory, adminDirectory);
            var adminSegments = relativeAdmin.Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries);
            if (adminSegments.Length != 2
                || !string.Equals(adminSegments[0], "worktrees", StringComparison.OrdinalIgnoreCase))
            {
                return [];
            }

            var backlink = ReadPlainControlFile(Path.Combine(adminDirectory, "gitdir")).Trim();
            var backlinkPath = ResolveRelative(adminDirectory, backlink);
            if (!PathsEqual(backlinkPath, gitPointer)
                || !File.Exists(Path.Combine(commonDirectory, "HEAD"))
                || !Directory.Exists(Path.Combine(commonDirectory, "objects"))
                || !Directory.Exists(Path.Combine(commonDirectory, "refs")))
            {
                return [];
            }

            return [new SandboxSupplementaryScope(commonDirectory, writable)];
        }
        catch (Exception exception) when (
            exception is ArgumentException
                or IOException
                or NotSupportedException
                or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static string ReadPlainControlFile(string path)
    {
        var full = Path.GetFullPath(path);
        if (!File.Exists(full)
            || (File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException("A Git worktree control file is missing or unsafe.");
        }

        using var stream = new FileStream(
            full,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            4_096,
            FileOptions.SequentialScan);
        if (stream.Length is <= 0 or > MaximumControlFileBytes)
        {
            throw new InvalidDataException("A Git worktree control file has an invalid size.");
        }
        using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static string ResolveRelative(string baseDirectory, string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(
            Path.IsPathFullyQualified(value)
                ? value
                : Path.Combine(baseDirectory, value)));
    }

    private static void RequirePlainDirectoryChain(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!Directory.Exists(full))
        {
            throw new DirectoryNotFoundException("A Git worktree metadata directory is missing.");
        }
        var volumeRoot = Path.GetPathRoot(full)
            ?? throw new IOException("A Git worktree metadata path has no filesystem root.");
        var current = Path.GetFullPath(volumeRoot);
        foreach (var segment in Path.GetRelativePath(volumeRoot, full).Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException("Git worktree metadata cannot traverse a reparse point.");
            }
        }
    }

    private static bool PathsEqual(string left, string right) => string.Equals(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
        PathComparison);
}
