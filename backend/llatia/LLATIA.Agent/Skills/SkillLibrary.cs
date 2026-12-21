
using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LLATIA.Agent.SystemPrompt;
using LLATIA.Agent.Toolsets;
using YamlDotNet.Serialization;

namespace LLATIA.Agent.Skills;

public sealed record SkillLibraryOptions
{
    public Func<string,bool>? IsEnabled { get; init; }
    public Func<long>? FilterGeneration { get; init; }
    public const int DefaultPromptTokenBudget = 3_000;

    public IReadOnlyList<string>? ExternalDirectories { get; init; }

    public string? ProjectDirectory { get; init; }

    public ProjectSkillDiscoverySnapshot? ProjectDiscovery { get; init; }

    public IReadOnlySet<string>? DisabledSkills { get; init; }

    public string? CurrentPlatform { get; init; }

    public IReadOnlySet<string>? ActiveEnvironments { get; init; }

    public IReadOnlyDictionary<string, string?>? Environment { get; init; }

    public ToolsetCatalog? ToolsetCatalog { get; init; }

    public IReadOnlyList<string>? EnabledToolsets { get; init; }

    public int? PromptTokenBudget { get; init; } = DefaultPromptTokenBudget;

    public bool SeedBundledSkills { get; init; }
}

public sealed partial class SkillLibrary : IVersionedSkillsIndexPromptProvider
{
    private const int CharactersPerTokenEstimate = 4;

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

    private static readonly HashSet<string> SkillsToolNames = new(
        ["skills_list", "skill_view", "skill_manage"],
        StringComparer.Ordinal);

    private const string PromptPrefix =
        "## Skills\n"
        + "Before replying, scan this index. Load each relevant or partially relevant Skill "
        + "with skill_view(name) and follow it; when unsure, prefer loading because Skills "
        + "define task-specific workflows and user conventions.";

    private const string PromptManageGuidance =
        " Patch stale or incomplete loaded Skills with skill_manage, and after difficult "
        + "reusable work offer to save the workflow as a Skill.";

    private const string PromptIndexOpening = "\n\n<available_skills>\n";

    private const string PromptSuffix =
        "</available_skills>\n\n"
        + "Only proceed without loading a skill if genuinely none are relevant to the task.";

    private readonly object _gate = new();
    private readonly string _agentHomeDirectory;
    private readonly string _localSkillsDirectory;
    private readonly SkillLibraryOptions _options;
    private readonly IReadOnlyList<string> _externalDirectories;
    private readonly ProjectSkillDiscoverySnapshot _projectDiscovery;
    private readonly IReadOnlyList<string> _projectDirectories;
    private readonly HashSet<string> _disabledSkills;
    private SkillDocument[] _documents = [];
    private Dictionary<string, string> _categoryDescriptions =
        new(StringComparer.Ordinal);
    private long _generation;

    public SkillLibrary(
        string agentHomeDirectory,
        SkillLibraryOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentHomeDirectory);
        _agentHomeDirectory = Path.GetFullPath(agentHomeDirectory);
        _localSkillsDirectory = Path.Combine(_agentHomeDirectory, "skills");
        _options = options ?? new SkillLibraryOptions { SeedBundledSkills = true };
        if (_options.PromptTokenBudget <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "PromptTokenBudget must be positive or null.");
        }

        var config = ReadSkillsConfiguration();
        _projectDiscovery = _options.ProjectDiscovery
            ?? ProjectSkillDiscovery.Inspect(
                _agentHomeDirectory,
                _options.ProjectDirectory,
                config.ProjectDiscoveryEnabled,
                config.TrustedProjectDirectories);
        _projectDirectories = _projectDiscovery.TrustedSkillDirectories.ToArray();
        _externalDirectories = ResolveExternalDirectories(
            _options.ExternalDirectories ?? config.ExternalDirectories);
        _disabledSkills = new HashSet<string>(
            _options.DisabledSkills ?? config.DisabledSkills,
            StringComparer.Ordinal);
        if (_options.SeedBundledSkills)
        {
            try
            {
                new BundledSkillSeeder(_agentHomeDirectory)
                    .SeedIfChanged(_externalDirectories);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
            catch (InvalidDataException)
            {
            }
        }

        Refresh();
    }

    public string AgentHomeDirectory => _agentHomeDirectory;

    public string LocalSkillsDirectory => _localSkillsDirectory;

    public IReadOnlyList<string> ExternalDirectories => _externalDirectories.ToArray();

    public ProjectSkillDiscoverySnapshot ProjectDiscovery => _projectDiscovery;

    public IReadOnlyList<string> ProjectDirectories => _projectDirectories.ToArray();

    public long Generation => Interlocked.Read(ref _generation)+(_options.FilterGeneration?.Invoke()??0);

    public IReadOnlyList<SkillDocument> Documents
    {
        get
        {
            lock (_gate)
            {
                return _documents.ToArray();
            }
        }
    }

    public void Refresh()
    {
        var documents = new List<SkillDocument>();
        var categories = new Dictionary<string, string>(StringComparer.Ordinal);
        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        var roots = _projectDirectories
            .Select(path => new SkillRoot(path, IsExternal: true, IsProject: true))
            .Concat([new SkillRoot(_localSkillsDirectory, IsExternal: false, IsProject: false)])
            .Concat(_externalDirectories.Select(path =>
                new SkillRoot(path, IsExternal: true, IsProject: false)));
        foreach (var source in roots)
        {
            var root = source.Path;
            if (!Directory.Exists(root))
            {
                continue;
            }

            foreach (var skillFile in EnumerateIndexFiles(root, "SKILL.md"))
            {
                try
                {
                    var skillDirectory = Path.GetDirectoryName(skillFile)!;
                    var relativeDirectory = Path.GetRelativePath(root, skillDirectory);
                    var segments = relativeDirectory.Split(
                        [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                        StringSplitOptions.RemoveEmptyEntries);
                    var directoryCategory = segments.Length > 1
                        ? string.Join('/', segments[..^1])
                        : null;
                    var content = File.ReadAllText(skillFile, Encoding.UTF8);
                    var document = SkillFrontmatterParser.ParseDocument(
                        content,
                        Path.GetFileName(skillDirectory),
                        skillDirectory,
                        skillFile,
                        root,
                        source.IsExternal,
                        directoryCategory,
                        _options.CurrentPlatform,
                        _options.ActiveEnvironments,
                        source.IsProject);
                    if (seenNames.Add(document.Metadata.Name))
                    {
                        documents.Add(document);
                    }
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }

            foreach (var descriptionFile in EnumerateIndexFiles(root, "DESCRIPTION.md"))
            {
                try
                {
                    var directory = Path.GetDirectoryName(descriptionFile)!;
                    var category = Path.GetRelativePath(root, directory)
                        .Replace(Path.DirectorySeparatorChar, '/');
                    if (category == ".")
                    {
                        category = "general";
                    }

                    if (categories.ContainsKey(category))
                    {
                        continue;
                    }

                    var content = File.ReadAllText(descriptionFile, Encoding.UTF8);
                    var parsed = SkillFrontmatterParser.ParseDocument(
                        content,
                        category,
                        directory,
                        descriptionFile,
                        root,
                        source.IsExternal,
                        category,
                        _options.CurrentPlatform,
                        _options.ActiveEnvironments,
                        source.IsProject);
                    if (!string.IsNullOrWhiteSpace(parsed.Metadata.Description))
                    {
                        categories[category] = parsed.Metadata.Description.Trim().Trim('\'', '"');
                    }
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }

        lock (_gate)
        {
            _documents = documents
                .OrderBy(document => document.Category, StringComparer.Ordinal)
                .ThenBy(document => document.Metadata.Name, StringComparer.Ordinal)
                .ToArray();
            _categoryDescriptions = categories;
        }

        Interlocked.Increment(ref _generation);
    }

    public bool TryGet(string name, out SkillDocument document)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            document = null!;
            return false;
        }

        var normalized = name.Trim().Replace('\\', '/').TrimStart('/');
        lock (_gate)
        {
            document = _documents.FirstOrDefault(candidate =>
                string.Equals(candidate.Metadata.Name, normalized, StringComparison.Ordinal)
                || string.Equals(
                    Path.GetRelativePath(candidate.SourceRoot, candidate.SkillDirectory)
                        .Replace(Path.DirectorySeparatorChar, '/'),
                    normalized,
                    StringComparison.Ordinal))!;
            return document is not null;
        }
    }

    public bool IsDisabled(string name)
        => !string.IsNullOrWhiteSpace(name) && (_options.IsEnabled is {} enabled?!enabled(name.Trim()):_disabledSkills.Contains(name.Trim()));

    public IReadOnlyList<SkillDocument> ListVisible(
        IReadOnlySet<string>? availableTools = null,
        IReadOnlySet<string>? availableToolsets = null)
    {
        SkillDocument[] snapshot;
        lock (_gate)
        {
            snapshot = _documents.ToArray();
        }

        return snapshot
            .Where(document => document.IsPlatformCompatible)
            .Where(document => document.IsEnvironmentCompatible)
            .Where(document => !IsDisabled(document.Metadata.Name))
            .Where(document => ShouldShow(document.Metadata.Conditions, availableTools, availableToolsets))
            .ToArray();
    }

    public string BuildPrompt(IReadOnlyList<JsonObject> tools)
        => BuildPrompt(tools, null);

    public string BuildPrompt(
        IReadOnlyList<JsonObject> tools,
        IReadOnlyList<string>? toolsets)
    {
        ArgumentNullException.ThrowIfNull(tools);
        var availableTools = ExtractToolNames(tools);
        if (!availableTools.Overlaps(SkillsToolNames))
        {
            return string.Empty;
        }

        var availableToolsets = ResolveAvailableToolsets(availableTools, toolsets);
        var visible = ListVisible(availableTools, availableToolsets);
        if (visible.Count == 0)
        {
            return string.Empty;
        }

        Dictionary<string, string> categoryDescriptions;
        lock (_gate)
        {
            categoryDescriptions = new Dictionary<string, string>(
                _categoryDescriptions,
                StringComparer.Ordinal);
        }

        var lines = new List<string>();
        foreach (var group in visible.GroupBy(document => document.Category)
                     .OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            if (categoryDescriptions.TryGetValue(group.Key, out var categoryDescription)
                && !string.IsNullOrWhiteSpace(categoryDescription))
            {
                lines.Add($"  {group.Key}: {categoryDescription}");
            }
            else
            {
                lines.Add($"  {group.Key}:");
            }

            foreach (var document in group
                         .GroupBy(item => item.Metadata.Name, StringComparer.Ordinal)
                         .Select(items => items.First())
                         .OrderBy(item => item.Metadata.Name, StringComparer.Ordinal))
            {
                var description = PromptDescription(document.Metadata.Description);
                var provenance = document.IsProject ? "[project] " : string.Empty;
                lines.Add(description.Length == 0
                    ? $"    - {provenance}{document.Metadata.Name}"
                    : $"    - {provenance}{document.Metadata.Name}: {description}");
            }
        }

        return RenderWithinBudget(
            lines,
            availableTools.Contains("skill_manage"));
    }

    private IReadOnlySet<string> ResolveAvailableToolsets(
        IReadOnlySet<string> availableTools,
        IReadOnlyList<string>? explicitToolsets)
    {
        var catalog = _options.ToolsetCatalog;
        if (explicitToolsets is not null)
        {
            return catalog is null
                ? new HashSet<string>(explicitToolsets, StringComparer.Ordinal)
                : new HashSet<string>(
                    catalog.ResolveIncludedToolsetNames(explicitToolsets),
                    StringComparer.Ordinal);
        }

        if (_options.EnabledToolsets is not null)
        {
            return catalog is null
                ? new HashSet<string>(_options.EnabledToolsets, StringComparer.Ordinal)
                : new HashSet<string>(
                    catalog.ResolveIncludedToolsetNames(_options.EnabledToolsets),
                    StringComparer.Ordinal);
        }

        var inferred = new HashSet<string>(StringComparer.Ordinal);
        if (catalog is null)
        {
            return inferred;
        }

        foreach (var name in catalog.Names)
        {
            var definition = catalog.Get(name);
            if (definition?.Tools.Any(availableTools.Contains) == true)
            {
                inferred.Add(name);
            }
        }

        return inferred;
    }

    private string RenderWithinBudget(
        IReadOnlyList<string> lines,
        bool canManageSkills)
    {
        var prefix = PromptPrefix
            + (canManageSkills ? PromptManageGuidance : string.Empty)
            + PromptIndexOpening;
        if (_options.PromptTokenBudget is null)
        {
            return prefix + string.Join('\n', lines) + "\n" + PromptSuffix;
        }

        var maxCharacters = checked(_options.PromptTokenBudget.Value * CharactersPerTokenEstimate);
        var marker = $"  [...skills index truncated to ~{_options.PromptTokenBudget.Value} tokens...]\n";
        var builder = new StringBuilder(prefix);
        var suffixLength = PromptSuffix.Length + 1;
        var truncated = false;
        foreach (var line in lines)
        {
            if (builder.Length + line.Length + 1 + marker.Length + suffixLength > maxCharacters)
            {
                truncated = true;
                break;
            }

            builder.Append(line).Append('\n');
        }

        if (truncated)
        {
            builder.Append(marker);
        }

        builder.Append(PromptSuffix);
        if (builder.Length <= maxCharacters)
        {
            return builder.ToString();
        }

        var minimum = "## Skills\n<available_skills>\n"
            + marker
            + PromptSuffix;
        return minimum.Length <= maxCharacters
            ? minimum
            : minimum[..Math.Max(0, maxCharacters)];
    }

    private static bool ShouldShow(
        SkillConditions conditions,
        IReadOnlySet<string>? availableTools,
        IReadOnlySet<string>? availableToolsets)
    {
        if (availableTools is null && availableToolsets is null)
        {
            return true;
        }

        var tools = availableTools ?? new HashSet<string>(StringComparer.Ordinal);
        var toolsets = availableToolsets ?? new HashSet<string>(StringComparer.Ordinal);
        return !conditions.FallbackForToolsets.Any(toolsets.Contains)
            && !conditions.FallbackForTools.Any(tools.Contains)
            && conditions.RequiresToolsets.All(toolsets.Contains)
            && conditions.RequiresTools.All(tools.Contains);
    }

    private static HashSet<string> ExtractToolNames(IReadOnlyList<JsonObject> schemas)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var schema in schemas)
        {
            var function = schema["function"] as JsonObject ?? schema;
            if (function["name"] is JsonValue nameValue
                && nameValue.TryGetValue<string>(out var name)
                && !string.IsNullOrWhiteSpace(name))
            {
                result.Add(name.Trim());
            }
        }

        return result;
    }

    private static string PromptDescription(string value)
    {
        var description = value.Trim().Trim('\'', '"');
        return description.Length > 60
            ? description[..57] + "..."
            : description;
    }

    private IEnumerable<string> EnumerateIndexFiles(string root, string filename)
    {
        var pending = new Stack<DirectoryInfo>();
        var visited = new HashSet<string>(PathComparer);
        pending.Push(new DirectoryInfo(root));
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            string identity;
            try
            {
                identity = DirectoryIdentity(directory);
            }
            catch (IOException)
            {
                continue;
            }

            if (!visited.Add(identity))
            {
                continue;
            }

            FileInfo[] files;
            DirectoryInfo[] directories;
            try
            {
                files = directory.GetFiles();
                directories = directory.GetDirectories();
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }
            catch (IOException)
            {
                continue;
            }

            var hasSkill = files.Any(file =>
                string.Equals(file.Name, "SKILL.md", StringComparison.Ordinal));
            var match = files.FirstOrDefault(file =>
                string.Equals(file.Name, filename, StringComparison.Ordinal));
            if (match is not null)
            {
                yield return match.FullName;
            }

            foreach (var child in directories
                         .OrderByDescending(item => item.Name, StringComparer.Ordinal))
            {
                if (ExcludedDirectories.Contains(child.Name)
                    || (hasSkill && SupportDirectories.Contains(child.Name)))
                {
                    continue;
                }

                pending.Push(child);
            }
        }
    }

    private IReadOnlyList<string> ResolveExternalDirectories(IEnumerable<string> entries)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(PathComparer);
        var local = Path.GetFullPath(_localSkillsDirectory);
        foreach (var raw in entries)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var expanded = ExpandPath(raw.Trim());
            var path = Path.IsPathRooted(expanded)
                ? Path.GetFullPath(expanded)
                : Path.GetFullPath(Path.Combine(_agentHomeDirectory, expanded));
            if (PathsEqual(path, local) || !Directory.Exists(path) || !seen.Add(path))
            {
                continue;
            }

            result.Add(path);
        }

        return result;
    }

    private string ExpandPath(string value)
    {
        var expanded = EnvironmentReferenceRegex().Replace(value, match =>
        {
            var name = match.Groups[1].Value;
            string? replacement;
            if (_options.Environment is not null
                && _options.Environment.TryGetValue(name, out replacement))
            {
                return replacement ?? match.Value;
            }

            replacement = Environment.GetEnvironmentVariable(name);
            return replacement ?? match.Value;
        });
        expanded = Environment.ExpandEnvironmentVariables(expanded);
        if (expanded == "~" || expanded.StartsWith("~/", StringComparison.Ordinal)
            || expanded.StartsWith("~\\", StringComparison.Ordinal))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            expanded = expanded.Length == 1
                ? home
                : Path.Combine(home, expanded[2..]);
        }

        return expanded;
    }

    private SkillsConfiguration ReadSkillsConfiguration()
    {
        var path = Path.Combine(_agentHomeDirectory, "config.yaml");
        if (!File.Exists(path))
        {
            return SkillsConfiguration.Empty;
        }

        try
        {
            var raw = new DeserializerBuilder().Build()
                .Deserialize<object?>(File.ReadAllText(path, Encoding.UTF8));
            var root = NormalizeMapping(raw);
            var skills = NormalizeMapping(root.GetValueOrDefault("skills"));
            return new SkillsConfiguration(
                Strings(skills.GetValueOrDefault("external_dirs")),
                new HashSet<string>(
                    Strings(skills.GetValueOrDefault("disabled")),
                    StringComparer.Ordinal),
                Boolean(skills.GetValueOrDefault("project_discovery"), fallback: true),
                Strings(skills.GetValueOrDefault("trusted_project_dirs")));
        }
        catch
        {
            return SkillsConfiguration.Empty;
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

    private static string DirectoryIdentity(DirectoryInfo directory)
    {
        if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            return directory.ResolveLinkTarget(returnFinalTarget: true)?.FullName
                ?? directory.FullName;
        }

        return directory.FullName;
    }

    private static bool PathsEqual(string left, string right)
        => string.Equals(
            Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static StringComparer PathComparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private sealed record SkillsConfiguration(
        IReadOnlyList<string> ExternalDirectories,
        IReadOnlySet<string> DisabledSkills,
        bool ProjectDiscoveryEnabled,
        IReadOnlyList<string> TrustedProjectDirectories)
    {
        public static SkillsConfiguration Empty { get; } = new(
            [],
            new HashSet<string>(StringComparer.Ordinal),
            true,
            []);
    }

    private sealed record SkillRoot(string Path, bool IsExternal, bool IsProject);

    [GeneratedRegex("\\$\\{([^}]+)\\}", RegexOptions.CultureInvariant)]
    private static partial Regex EnvironmentReferenceRegex();
}
