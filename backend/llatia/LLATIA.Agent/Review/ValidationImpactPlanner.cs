using System.Xml.Linq;
using System.Xml;

namespace LLATIA.Agent.Review;

public sealed class ValidationImpactPlanner
{
    private const int MaximumProjectFiles = 512;
    private const long MaximumProjectFileBytes = 2L * 1024 * 1024;
    public ReviewValidationPlan CreatePlan(
        string worktreeId,
        string repositoryRoot,
        IEnumerable<string> changedPaths,
        string fingerprint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(worktreeId);
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryRoot);
        ArgumentNullException.ThrowIfNull(changedPaths);
        var root = Path.GetFullPath(repositoryRoot);
        var paths = changedPaths
            .Select(Normalize)
            .Where(path => path.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var steps = new List<ReviewValidationStep>();
        var projects = DiscoverProjects(root);
        var affectedProjects = ResolveAffectedProjects(root, paths, projects);
        var desktopProject = Path.GetFullPath(Path.Combine(root, "LLATIA.Desktop", "LLATIA.Desktop.csproj"));
        if (paths.Any(IsDesktopGraphPath) && File.Exists(desktopProject))
        {
            affectedProjects.Add(desktopProject);
        }

        foreach (var project in affectedProjects.OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            var affectedFiles = paths.Where(path => IsOwnedByProject(root, path, project)).ToArray();
            steps.Add(new ReviewValidationStep(
                "build-" + ReviewFingerprint.Compute([project])[..12],
                "build",
                "dotnet",
                ["build", project, "-c", "Release", "--no-restore"],
                root,
                string.Equals(project, desktopProject, StringComparison.OrdinalIgnoreCase)
                    ? "Desktop graph changed; compile the actual Desktop entry project."
                    : "Source changed inside this owning project; compile only that affected project.",
                affectedFiles.Length > 0 ? affectedFiles : paths));
        }

        var testProjects = projects
            .Where(project => IsTestProject(project.Key))
            .Select(project => project.Key)
            .Where(project => affectedProjects.Contains(project)
                              || DependsOnAny(project, affectedProjects, projects, new HashSet<string>(StringComparer.OrdinalIgnoreCase)))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        foreach (var testProject in testProjects)
        {
            steps.Add(new ReviewValidationStep(
                "test-" + ReviewFingerprint.Compute([testProject])[..12],
                "test",
                "dotnet",
                ["test", testProject, "-c", "Release", "--no-restore"],
                root,
                "This is the nearest test project whose dependency graph includes an affected project.",
                paths));
        }

        var deduplicated = steps
            .GroupBy(step => step.DisplayCommand, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();
        return new ReviewValidationPlan(
            "plan_" + Guid.NewGuid().ToString("N"),
            worktreeId,
            fingerprint,
            deduplicated,
            DateTimeOffset.UtcNow);
    }

    private static bool IsWithin(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return relative != ".."
               && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
               && !Path.IsPathRooted(relative);
    }

    private static string Normalize(string value)
        => (value ?? string.Empty).Trim().Replace('\\', '/').TrimStart('/');

    private static Dictionary<string, IReadOnlyList<string>> DiscoverProjects(string root)
    {
        var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        EnsureNoReparsePoints(root, root);
        var enumeration = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            MaxRecursionDepth = 48,
            MatchCasing = MatchCasing.CaseInsensitive,
        };
        foreach (var path in Directory.EnumerateFiles(root, "*.csproj", enumeration))
        {
            var fullPath = Path.GetFullPath(path);
            if (!IsWithin(root, fullPath) || HasGeneratedSegment(Path.GetRelativePath(root, fullPath)))
            {
                continue;
            }
            EnsureNoReparsePoints(root, fullPath);
            if (new FileInfo(fullPath).Length > MaximumProjectFileBytes)
            {
                throw new InvalidOperationException(
                    $"Project discovery refused a .csproj larger than {MaximumProjectFileBytes / 1024 / 1024} MiB.");
            }
            if (result.Count >= MaximumProjectFiles)
            {
                throw new InvalidOperationException(
                    $"Project discovery exceeded the bounded {MaximumProjectFiles}-project limit.");
            }
            var references = new List<string>();
            try
            {
                using var stream = new FileStream(
                    fullPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    64 * 1024,
                    FileOptions.SequentialScan);
                using var reader = XmlReader.Create(stream, new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                    MaxCharactersInDocument = MaximumProjectFileBytes,
                    MaxCharactersFromEntities = 0,
                });
                var document = XDocument.Load(reader, LoadOptions.None);
                foreach (var include in document.Descendants()
                             .Where(node => node.Name.LocalName == "ProjectReference")
                             .Select(node => node.Attribute("Include")?.Value)
                             .Where(value => !string.IsNullOrWhiteSpace(value)))
                {
                    var reference = Path.GetFullPath(Path.Combine(
                        Path.GetDirectoryName(fullPath)!,
                        include!.Replace('/', Path.DirectorySeparatorChar)));
                    if (IsWithin(root, reference)
                        && (!File.Exists(reference) || IsPathReparseFree(root, reference)))
                    {
                        references.Add(reference);
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Xml.XmlException)
            {
            }
            result[fullPath] = references;
        }
        return result;
    }

    private static bool IsPathReparseFree(string root, string path)
    {
        try
        {
            EnsureNoReparsePoints(root, path);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static void EnsureNoReparsePoints(string root, string path)
    {
        var canonicalRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        var current = Path.GetFullPath(path);
        if (!IsWithin(canonicalRoot, current) && !string.Equals(canonicalRoot, current, StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException("Validation project discovery escaped the worktree root.");
        }
        while (true)
        {
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            {
                throw new UnauthorizedAccessException(
                    "Validation project discovery refuses reparse points and junctions inside an untrusted worktree.");
            }
            if (string.Equals(current.TrimEnd(Path.DirectorySeparatorChar), canonicalRoot, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            current = Path.GetDirectoryName(current)
                      ?? throw new UnauthorizedAccessException("Validation project discovery escaped the worktree root.");
        }
    }

    private static HashSet<string> ResolveAffectedProjects(
        string root,
        IReadOnlyList<string> paths,
        IReadOnlyDictionary<string, IReadOnlyList<string>> projects)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var relativePath in paths)
        {
            var fullPath = Path.GetFullPath(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
            if (!IsWithin(root, fullPath))
            {
                continue;
            }
            if (relativePath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
                && projects.ContainsKey(fullPath))
            {
                result.Add(fullPath);
                continue;
            }
            var owner = projects.Keys
                .Where(project => IsWithin(Path.GetDirectoryName(project)!, fullPath))
                .OrderByDescending(project => Path.GetDirectoryName(project)!.Length)
                .FirstOrDefault();
            if (owner is not null)
            {
                result.Add(owner);
            }
        }
        return result;
    }

    private static bool DependsOnAny(
        string project,
        IReadOnlySet<string> affected,
        IReadOnlyDictionary<string, IReadOnlyList<string>> projects,
        ISet<string> visited)
    {
        if (!visited.Add(project) || !projects.TryGetValue(project, out var references))
        {
            return false;
        }
        return references.Any(reference => affected.Contains(reference)
                                           || DependsOnAny(reference, affected, projects, visited));
    }

    private static bool IsTestProject(string path)
    {
        var file = Path.GetFileNameWithoutExtension(path);
        return file.Contains("Test", StringComparison.OrdinalIgnoreCase)
               || Path.GetDirectoryName(path)?.Split(Path.DirectorySeparatorChar)
                   .Any(segment => segment.Contains("Test", StringComparison.OrdinalIgnoreCase)) == true;
    }

    private static bool IsOwnedByProject(string root, string relativePath, string project)
    {
        var fullPath = Path.GetFullPath(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        return IsWithin(Path.GetDirectoryName(project)!, fullPath);
    }

    private static bool IsDesktopGraphPath(string path)
        => path.EndsWith(".axaml", StringComparison.OrdinalIgnoreCase)
           || path.StartsWith("LLATIA/", StringComparison.OrdinalIgnoreCase)
           || path.StartsWith("LLATIA.Agent/", StringComparison.OrdinalIgnoreCase)
           || path.StartsWith("LLATIA.Core/", StringComparison.OrdinalIgnoreCase);

    private static bool HasGeneratedSegment(string relativePath)
        => relativePath.Replace('\\', '/').Split('/')
            .Any(segment => segment.Equals("bin", StringComparison.OrdinalIgnoreCase)
                            || segment.Equals("obj", StringComparison.OrdinalIgnoreCase)
                            || segment.Equals(".git", StringComparison.OrdinalIgnoreCase));
}
