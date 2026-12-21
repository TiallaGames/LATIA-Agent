
using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using YamlDotNet.Serialization;

namespace LLATIA.Agent.Skills;

public sealed record ProjectSkillDiscoverySnapshot(
    bool DiscoveryEnabled,
    string? RequestedDirectory,
    string? ProjectRoot,
    IReadOnlyList<string> SkillDirectories,
    int SkillCount,
    bool SkillCountIsLimited,
    bool IsTrusted)
{
    public bool HasProject => !string.IsNullOrWhiteSpace(ProjectRoot);

    public bool HasSkills => SkillCount > 0;

    public IReadOnlyList<string> TrustedSkillDirectories => IsTrusted
        ? SkillDirectories
        : [];
}

public static partial class ProjectSkillDiscovery
{
    public const int MaximumProjectRootDepth = 64;
    public const int MaximumReportedSkillCount = 200;

    public static IReadOnlyList<string> ProjectSkillSubdirectories { get; } =
        [Path.Combine(".llatia", "skills"), Path.Combine(".agents", "skills"), ".skills"];

    private static readonly HashSet<string> ExcludedDirectories = new(
        [
            ".git", ".github", ".hub", ".archive", ".venv", "venv",
            "node_modules", "site-packages", "__pycache__", ".tox", ".nox",
            ".pytest_cache", ".mypy_cache", ".ruff_cache",
        ],
        StringComparer.Ordinal);

    private static readonly HashSet<string> SupportDirectories = new(
        ["references", "templates", "assets", "scripts"],
        StringComparer.Ordinal);

    public static ProjectSkillDiscoverySnapshot Inspect(
        string agentHomeDirectory,
        string? startDirectory,
        bool? discoveryEnabled = null,
        IReadOnlyList<string>? trustedProjectDirectories = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentHomeDirectory);
        var agentHome = Path.GetFullPath(agentHomeDirectory);
        var configuration = ReadConfiguration(agentHome);
        var enabled = discoveryEnabled ?? configuration.DiscoveryEnabled;
        var requested = CanonicalizeOptional(startDirectory, agentHome);
        if (requested is null)
        {
            return new ProjectSkillDiscoverySnapshot(
                enabled,
                requested,
                null,
                [],
                0,
                false,
                false);
        }

        var root = FindProjectRoot(requested);
        if (root is null)
        {
            return new ProjectSkillDiscoverySnapshot(
                enabled,
                requested,
                null,
                [],
                0,
                false,
                false);
        }

        var trusted = NormalizeTrustedRoots(
                trustedProjectDirectories ?? configuration.TrustedProjectDirectories,
                agentHome)
            .Contains(root);
        if (!enabled)
        {
            return new ProjectSkillDiscoverySnapshot(
                false,
                requested,
                root,
                [],
                0,
                false,
                trusted);
        }

        var localSkills = Path.Combine(agentHome, "skills");
        var directories = ProjectSkillSubdirectories
            .Select(relative => Path.GetFullPath(Path.Combine(root, relative)))
            .Where(Directory.Exists)
            .Where(path => !PathsEqual(path, localSkills))
            .Distinct(PathComparer)
            .ToArray();
        var (count, limited) = CountSkills(directories);
        return new ProjectSkillDiscoverySnapshot(
            enabled,
            requested,
            root,
            directories,
            count,
            limited,
            trusted);
    }

    public static string? FindProjectRoot(string? startDirectory)
    {
        if (string.IsNullOrWhiteSpace(startDirectory))
        {
            return null;
        }

        string current;
        try
        {
            current = Path.GetFullPath(startDirectory.Trim());
            if (File.Exists(current))
            {
                current = Path.GetDirectoryName(current) ?? current;
            }
        }
        catch (Exception exception) when (
            exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        var home = CanonicalizeOptional(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            AppContext.BaseDirectory);
        for (var depth = 0; depth < MaximumProjectRootDepth; depth++)
        {
            try
            {
                if (Directory.Exists(Path.Combine(current, ".git"))
                    || File.Exists(Path.Combine(current, ".git")))
                {
                    return home is not null && PathsEqual(current, home)
                        ? null
                        : current;
                }
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException)
            {
                return null;
            }

            var parent = Directory.GetParent(current)?.FullName;
            if (parent is null || PathsEqual(parent, current))
            {
                return null;
            }

            current = parent;
        }

        return null;
    }

    public static IReadOnlySet<string> NormalizeTrustedRoots(
        IEnumerable<string> entries,
        string agentHomeDirectory)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentException.ThrowIfNullOrWhiteSpace(agentHomeDirectory);
        var roots = new HashSet<string>(PathComparer);
        foreach (var entry in entries)
        {
            var normalized = CanonicalizeOptional(entry, agentHomeDirectory);
            if (normalized is not null)
            {
                roots.Add(normalized);
            }
        }

        return roots;
    }

    public static bool PathsEqual(string left, string right)
        => string.Equals(
            Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static (int Count, bool Limited) CountSkills(IEnumerable<string> roots)
    {
        var count = 0;
        foreach (var root in roots)
        {
            var pending = new Stack<DirectoryInfo>();
            pending.Push(new DirectoryInfo(root));
            while (pending.Count > 0)
            {
                var directory = pending.Pop();
                FileInfo[] files;
                DirectoryInfo[] children;
                try
                {
                    files = directory.GetFiles();
                    children = directory.GetDirectories();
                }
                catch (Exception exception) when (
                    exception is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                var hasSkill = files.Any(file =>
                    string.Equals(file.Name, "SKILL.md", StringComparison.Ordinal));
                if (hasSkill && ++count >= MaximumReportedSkillCount)
                {
                    return (count, true);
                }

                foreach (var child in children
                             .Where(child => !child.Attributes.HasFlag(FileAttributes.ReparsePoint))
                             .Where(child => !ExcludedDirectories.Contains(child.Name))
                             .Where(child => !hasSkill || !SupportDirectories.Contains(child.Name))
                             .OrderByDescending(child => child.Name, StringComparer.Ordinal))
                {
                    pending.Push(child);
                }
            }
        }

        return (count, false);
    }

    private static string? CanonicalizeOptional(string? value, string relativeBase)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        try
        {
            var expanded = EnvironmentReferenceRegex().Replace(value.Trim(), match =>
                Environment.GetEnvironmentVariable(match.Groups[1].Value) ?? match.Value);
            expanded = Environment.ExpandEnvironmentVariables(expanded);
            if (expanded == "~"
                || expanded.StartsWith("~/", StringComparison.Ordinal)
                || expanded.StartsWith("~\\", StringComparison.Ordinal))
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                expanded = expanded.Length == 1
                    ? home
                    : Path.Combine(home, expanded[2..]);
            }

            return Path.GetFullPath(Path.IsPathRooted(expanded)
                ? expanded
                : Path.Combine(relativeBase, expanded));
        }
        catch (Exception exception) when (
            exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static ProjectSkillsConfiguration ReadConfiguration(string agentHomeDirectory)
    {
        var path = Path.Combine(agentHomeDirectory, "config.yaml");
        if (!File.Exists(path))
        {
            return ProjectSkillsConfiguration.Default;
        }

        try
        {
            var raw = new DeserializerBuilder().Build()
                .Deserialize<object?>(File.ReadAllText(path, Encoding.UTF8));
            var root = NormalizeMapping(raw);
            var skills = NormalizeMapping(root.GetValueOrDefault("skills"));
            return new ProjectSkillsConfiguration(
                Boolean(skills.GetValueOrDefault("project_discovery"), fallback: true),
                Strings(skills.GetValueOrDefault("trusted_project_dirs")));
        }
        catch
        {
            return ProjectSkillsConfiguration.Default;
        }
    }

    private static Dictionary<string, object?> NormalizeMapping(object? value)
    {
        if (value is not IDictionary mapping)
        {
            return new Dictionary<string, object?>(StringComparer.Ordinal);
        }

        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (DictionaryEntry entry in mapping)
        {
            var key = Convert.ToString(entry.Key, CultureInfo.InvariantCulture);
            if (key is not null)
            {
                result[key] = entry.Value;
            }
        }

        return result;
    }

    private static IReadOnlyList<string> Strings(object? value)
    {
        if (value is null)
        {
            return [];
        }

        var values = value is IList list ? list.Cast<object?>() : [value];
        return values
            .Select(item => Convert.ToString(item, CultureInfo.InvariantCulture)?.Trim())
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Select(item => item!)
            .ToArray();
    }

    private static bool Boolean(object? value, bool fallback)
        => value switch
        {
            bool boolean => boolean,
            string text when bool.TryParse(text, out var parsed) => parsed,
            _ => fallback,
        };

    private static StringComparer PathComparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private sealed record ProjectSkillsConfiguration(
        bool DiscoveryEnabled,
        IReadOnlyList<string> TrustedProjectDirectories)
    {
        public static ProjectSkillsConfiguration Default { get; } = new(true, []);
    }

    [GeneratedRegex("\\$\\{([^}]+)\\}", RegexOptions.CultureInvariant)]
    private static partial Regex EnvironmentReferenceRegex();
}
