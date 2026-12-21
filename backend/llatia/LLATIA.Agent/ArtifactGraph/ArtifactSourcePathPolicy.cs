namespace LLATIA.Agent.ArtifactGraph;

public static class ArtifactSourcePathPolicy
{
    public static string? ResolveWorkspaceFile(string? supplied, string workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(supplied) || string.IsNullOrWhiteSpace(workspaceRoot))
        {
            return null;
        }
        try
        {
            var root = Path.GetFullPath(workspaceRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var candidate = Path.GetFullPath(Path.IsPathRooted(supplied)
                ? supplied
                : Path.Combine(root, supplied));
            var relative = Path.GetRelativePath(root, candidate);
            if (relative == ".."
                || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                || Path.IsPathRooted(relative)
                || !File.Exists(candidate))
            {
                return null;
            }

            var current = candidate;
            while (!string.Equals(current, root, StringComparison.OrdinalIgnoreCase))
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                {
                    return null;
                }
                current = Path.GetDirectoryName(current) ?? string.Empty;
                if (current.Length == 0)
                {
                    return null;
                }
            }
            return candidate;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }
}
