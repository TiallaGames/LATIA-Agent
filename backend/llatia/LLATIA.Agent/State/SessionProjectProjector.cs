namespace LLATIA.Agent.State;

public sealed record SessionProjectDefinition(
    string Id,
    string Name,
    IReadOnlyList<string> Folders,
    DateTimeOffset UpdatedAt,
    string? Color = null,
    string? Icon = null,
    DateTimeOffset? CreatedAt = null);

public sealed record SessionProjectProjection(
    SessionProjectDefinition Definition,
    DateTimeOffset LastActive,
    IReadOnlyList<string> SessionIds);

public static class SessionProjectProjector
{
    public static IReadOnlyList<SessionProjectProjection> Build(
        IReadOnlyCollection<SessionProjectDefinition> definitions,
        IReadOnlyCollection<SessionProjectRow> sessions)
    {
        var projects = definitions
            .Where(project => !string.IsNullOrWhiteSpace(project.Id))
            .DistinctBy(project => project.Id, StringComparer.Ordinal)
            .ToArray();
        var members = projects.ToDictionary(project => project.Id,
            _ => new List<SessionProjectRow>(), StringComparer.Ordinal);
        foreach (var session in sessions)
        {
            var id = ResolveProjectId(projects, session.ProjectId, session.Cwd, session.GitRepoRoot);
            if (id is not null && members.TryGetValue(id, out var rows)) rows.Add(session);
        }

        return projects.Select(project =>
        {
            var rows = members[project.Id];
            var lastActive = rows.Count == 0 ? project.UpdatedAt
                : DateTimeOffset.FromUnixTimeMilliseconds((long)(rows.Max(row => row.LastActivityAt ?? row.StartedAt) * 1000));
            return new SessionProjectProjection(project, lastActive,
                rows.Select(row => row.Id).ToArray());
        }).OrderByDescending(project => project.LastActive)
          .ThenBy(project => project.Definition.Name, StringComparer.OrdinalIgnoreCase)
          .ToArray();
    }

    public static string? ResolveProjectId(
        IEnumerable<SessionProjectDefinition> definitions,
        string? membership,
        string? workingDirectory,
        string? repositoryRoot)
    {
        if (membership is not null)
        {
            return membership.Length > 0
                && definitions.Any(project => string.Equals(project.Id, membership, StringComparison.Ordinal))
                ? membership : null;
        }

        return definitions
            .Select(project => new
            {
                Project = project,
                CwdScore = FolderDepth(project.Folders, workingDirectory),
                RepoScore = FolderDepth(project.Folders, repositoryRoot),
            })
            .Where(candidate => candidate.CwdScore >= 0 || candidate.RepoScore >= 0)
            .OrderByDescending(candidate => Math.Max(candidate.CwdScore, candidate.RepoScore))
            .ThenByDescending(candidate => candidate.CwdScore >= candidate.RepoScore)
            .ThenBy(candidate => candidate.Project.CreatedAt ?? candidate.Project.UpdatedAt)
            .ThenBy(candidate => candidate.Project.Id, StringComparer.Ordinal)
            .Select(candidate => candidate.Project.Id)
            .FirstOrDefault();
    }

    public static bool IsAbsolutePath(string? path)
        => !string.IsNullOrWhiteSpace(path) && (path.StartsWith('/') || path.StartsWith(@"\\")
            || (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '/' or '\\'));

    public static bool PathsEqual(string? left, string? right)
    {
        var first = NormalizePath(left);
        var second = NormalizePath(right);
        return first.Length > 0 && second.Length > 0
            && string.Equals(first, second, Comparison(first, second));
    }

    public static bool IsPathWithin(string? candidate, string? folder)
    {
        var path = NormalizePath(candidate);
        var root = NormalizePath(folder);
        if (path.Length == 0 || root.Length == 0) return false;
        var comparison = Comparison(path, root);
        return string.Equals(path, root, comparison)
            || path.StartsWith(root.EndsWith('/') ? root : root + "/", comparison);
    }

    private static int FolderDepth(IEnumerable<string> folders, string? path)
        => folders.Where(folder => IsPathWithin(path, folder))
            .Select(folder => NormalizePath(folder).Split('/', StringSplitOptions.RemoveEmptyEntries).Length)
            .DefaultIfEmpty(-1).Max();

    private static string NormalizePath(string? path)
    {
        if (!IsAbsolutePath(path)) return string.Empty;
        var value = path!.Trim().Normalize();
        if (IsWindowsPath(value)) value = value.Replace('\\', '/');
        var rootLength = value.Length >= 3 && value[1] == ':' ? 3 : value.StartsWith("//") ? 2 : 1;
        var root = value[..rootLength];
        var segments = new List<string>();
        var protectedSegments = root == "//" ? 2 : 0;
        foreach (var segment in value[rootLength..].Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".") continue;
            if (segment == "..")
            {
                if (segments.Count > protectedSegments) segments.RemoveAt(segments.Count - 1);
                continue;
            }
            segments.Add(segment);
        }
        return root + string.Join('/', segments);
    }

    private static StringComparison Comparison(string first, string second)
        => IsWindowsPath(first) && IsWindowsPath(second)
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static bool IsWindowsPath(string path)
        => path.StartsWith("//") || path.StartsWith(@"\\")
            || (path.Length >= 2 && path[1] == ':');
}
