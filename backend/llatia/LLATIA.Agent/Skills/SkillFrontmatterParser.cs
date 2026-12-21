
using System.Collections;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using YamlDotNet.Serialization;

namespace LLATIA.Agent.Skills;

public static partial class SkillFrontmatterParser
{
    public const int MaxNameLength = 64;
    public const int MaxDescriptionLength = 1_024;

    private static readonly HashSet<string> KnownEnvironments = new(
        ["kanban", "docker", "s6"],
        StringComparer.Ordinal);

    public static SkillDocument ParseDocument(
        string content,
        string fallbackName,
        string skillDirectory,
        string skillFilePath,
        string sourceRoot,
        bool isExternal,
        string? directoryCategory = null,
        string? currentPlatform = null,
        IReadOnlySet<string>? activeEnvironments = null,
        bool isProject = false)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentException.ThrowIfNullOrWhiteSpace(fallbackName);
        ArgumentException.ThrowIfNullOrWhiteSpace(skillDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(skillFilePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceRoot);

        var issues = new List<string>();
        var (frontmatter, body) = ParseFrontmatter(content, issues);

        var declaredName = Scalar(frontmatter, "name");
        var name = string.IsNullOrWhiteSpace(declaredName)
            ? fallbackName.Trim()
            : declaredName.Trim();
        if (string.IsNullOrWhiteSpace(declaredName))
        {
            issues.Add("Frontmatter is missing a non-empty 'name'; the directory name was used.");
        }

        if (name.Length > MaxNameLength)
        {
            issues.Add($"Skill name exceeds {MaxNameLength} characters and was truncated.");
            name = name[..MaxNameLength];
        }

        var description = Scalar(frontmatter, "description")?.Trim() ?? string.Empty;
        if (description.Length == 0)
        {
            description = FirstBodyDescription(body);
            issues.Add("Frontmatter is missing a non-empty 'description'; body text was used.");
        }

        if (description.Length > MaxDescriptionLength)
        {
            issues.Add($"Skill description exceeds {MaxDescriptionLength} characters and was truncated.");
            description = description[..(MaxDescriptionLength - 3)] + "...";
        }

        var metadata = Mapping(frontmatter.TryGetValue("metadata", out var metadataRaw)
            ? metadataRaw
            : null);
        var agentMetadata = new Dictionary<string, object?>(Mapping(metadata.GetValueOrDefault("hermes")), StringComparer.Ordinal);
        foreach (var entry in Mapping(metadata.GetValueOrDefault("llatia")))
            agentMetadata[entry.Key] = entry.Value;

        var prerequisites = Mapping(frontmatter.TryGetValue("prerequisites", out var prereqRaw)
            ? prereqRaw
            : null);
        var setup = Mapping(frontmatter.TryGetValue("setup", out var setupRaw)
            ? setupRaw
            : null);
        var setupHelp = Scalar(setup, "help");

        var conditions = new SkillConditions(
            StringList(agentMetadata, "fallback_for_toolsets"),
            StringList(agentMetadata, "requires_toolsets"),
            StringList(agentMetadata, "fallback_for_tools"),
            StringList(agentMetadata, "requires_tools"));
        var manifestPath = Path.Combine(skillDirectory, "manifest.json");
        if (File.Exists(manifestPath) && new FileInfo(manifestPath).Length <= 65536)
        {
            try
            {
                using var manifest = JsonDocument.Parse(File.ReadAllText(manifestPath));
                if (manifest.RootElement.TryGetProperty("dependencies", out var dependencies) && dependencies.ValueKind == JsonValueKind.Array)
                {
                    conditions = conditions with { RequiresTools = conditions.RequiresTools.Concat(dependencies.EnumerateArray()
                        .Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString()!)
                        .Where(value => !string.IsNullOrWhiteSpace(value))).Distinct(StringComparer.Ordinal).ToArray() };
                }
            }
            catch (JsonException) { issues.Add("Skill runtime manifest is not valid JSON."); }
        }
        var config = ParseConfig(agentMetadata);
        var requiredEnvironment = ParseRequiredEnvironmentVariables(
            frontmatter,
            prerequisites,
            setup,
            setupHelp);
        var platforms = StringList(frontmatter, "platforms");
        var environments = StringList(frontmatter, "environments");
        var resolvedPlatform = string.IsNullOrWhiteSpace(currentPlatform)
            ? CurrentPlatform()
            : currentPlatform;
        var active = activeEnvironments ?? DetectActiveEnvironments();

        var skillMetadata = new SkillMetadata(
            name,
            description,
            Scalar(frontmatter, "version"),
            Scalar(frontmatter, "license"),
            Scalar(frontmatter, "compatibility"),
            platforms,
            environments,
            ParseStringValue(agentMetadata.TryGetValue("tags", out var tags)
                ? tags
                : frontmatter.GetValueOrDefault("tags")),
            ParseStringValue(agentMetadata.TryGetValue("related_skills", out var related)
                ? related
                : frontmatter.GetValueOrDefault("related_skills")),
            Scalar(agentMetadata, "category"),
            string.IsNullOrWhiteSpace(directoryCategory) ? null : directoryCategory.Trim(),
            conditions,
            config,
            requiredEnvironment);

        return new SkillDocument(
            skillMetadata,
            content,
            body,
            Path.GetFullPath(skillDirectory),
            Path.GetFullPath(skillFilePath),
            Path.GetFullPath(sourceRoot),
            isExternal,
            MatchesPlatform(platforms, resolvedPlatform!),
            MatchesEnvironment(environments, active),
            issues,
            isProject);
    }

    public static bool MatchesPlatform(
        IReadOnlyList<string>? platforms,
        string currentPlatform)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(currentPlatform);
        if (platforms is null || platforms.Count == 0)
        {
            return true;
        }

        var current = NormalizePlatform(currentPlatform);
        return platforms.Any(platform =>
            string.Equals(NormalizePlatform(platform), current, StringComparison.Ordinal));
    }

    public static bool MatchesEnvironment(
        IReadOnlyList<string>? environments,
        IReadOnlySet<string> activeEnvironments)
    {
        ArgumentNullException.ThrowIfNull(activeEnvironments);
        if (environments is null || environments.Count == 0)
        {
            return true;
        }

        foreach (var value in environments)
        {
            var environment = value.Trim().ToLowerInvariant();
            if (environment.Length == 0)
            {
                continue;
            }

            if (!KnownEnvironments.Contains(environment)
                || activeEnvironments.Contains(environment))
            {
                return true;
            }
        }

        return false;
    }

    private static (Dictionary<string, object?> Frontmatter, string Body) ParseFrontmatter(
        string content,
        List<string> issues)
    {
        if (!content.StartsWith("---", StringComparison.Ordinal))
        {
            issues.Add("SKILL.md does not begin with YAML frontmatter.");
            return (new Dictionary<string, object?>(StringComparer.Ordinal), content);
        }

        var match = FrontmatterEndRegex().Match(content, 3);
        if (!match.Success)
        {
            issues.Add("SKILL.md frontmatter has no closing delimiter.");
            return (new Dictionary<string, object?>(StringComparer.Ordinal), content);
        }

        var yaml = content[3..match.Index];
        var body = content[(match.Index + match.Length)..];
        try
        {
            var raw = new DeserializerBuilder().Build().Deserialize<object?>(yaml);
            return (NormalizeMapping(raw), body);
        }
        catch (Exception exception)
        {
            issues.Add($"YAML frontmatter parse failed ({exception.GetType().Name}); top-level fallback parsing was used.");
            return (ParseSimpleKeyValues(yaml), body);
        }
    }

    private static Dictionary<string, object?> ParseSimpleKeyValues(string yaml)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var line in yaml.Split('\n'))
        {
            var separator = line.IndexOf(':');
            if (separator <= 0)
            {
                continue;
            }

            var key = line[..separator].Trim();
            if (key.Length == 0 || char.IsWhiteSpace(line[0]))
            {
                continue;
            }

            result[key] = line[(separator + 1)..].Trim().Trim('\'', '"');
        }

        return result;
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
            if (!string.IsNullOrWhiteSpace(key))
            {
                result[key] = Normalize(entry.Value);
            }
        }

        return result;
    }

    private static object? Normalize(object? value)
    {
        if (value is IDictionary)
        {
            return NormalizeMapping(value);
        }

        if (value is IList list)
        {
            return list.Cast<object?>().Select(Normalize).ToList();
        }

        return value;
    }

    private static Dictionary<string, object?> Mapping(object? value)
        => value as Dictionary<string, object?>
            ?? NormalizeMapping(value);

    private static string? Scalar(
        IReadOnlyDictionary<string, object?> mapping,
        string key)
    {
        if (!mapping.TryGetValue(key, out var value) || value is null)
        {
            return null;
        }

        var text = Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim();
        return string.IsNullOrEmpty(text) ? null : text.Trim('\'', '"');
    }

    private static IReadOnlyList<string> StringList(
        IReadOnlyDictionary<string, object?> mapping,
        string key)
        => mapping.TryGetValue(key, out var value)
            ? ParseStringValue(value)
            : [];

    private static IReadOnlyList<string> ParseStringValue(object? value)
    {
        if (value is null)
        {
            return [];
        }

        IEnumerable<object?> values = value is IList list
            ? list.Cast<object?>()
            : [value];
        var result = new List<string>();
        foreach (var item in values)
        {
            var text = Convert.ToString(item, CultureInfo.InvariantCulture)?.Trim();
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            text = text.TrimStart('[').TrimEnd(']');
            result.AddRange(text.Split(',')
                .Select(part => part.Trim().Trim('\'', '"'))
                .Where(part => part.Length > 0));
        }

        return result.Distinct(StringComparer.Ordinal).ToArray();
    }

    private static IReadOnlyList<SkillConfigVariable> ParseConfig(
        IReadOnlyDictionary<string, object?> agentMetadata)
    {
        if (!agentMetadata.TryGetValue("config", out var raw) || raw is null)
        {
            return [];
        }

        var items = raw is IList list ? list.Cast<object?>() : [raw];
        var result = new List<SkillConfigVariable>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            var entry = Mapping(item);
            var key = Scalar(entry, "key");
            var description = Scalar(entry, "description");
            if (key is null || description is null || !seen.Add(key))
            {
                continue;
            }

            entry.TryGetValue("default", out var defaultValue);
            result.Add(new SkillConfigVariable(
                key,
                description,
                defaultValue,
                Scalar(entry, "prompt") ?? description));
        }

        return result;
    }

    private static IReadOnlyList<SkillEnvironmentVariable> ParseRequiredEnvironmentVariables(
        IReadOnlyDictionary<string, object?> frontmatter,
        IReadOnlyDictionary<string, object?> prerequisites,
        IReadOnlyDictionary<string, object?> setup,
        string? setupHelp)
    {
        var result = new List<SkillEnvironmentVariable>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Add(object? raw, string? inheritedHelp = null)
        {
            if (raw is null)
            {
                return;
            }

            if (raw is string scalar)
            {
                AddMapping(new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["name"] = scalar,
                }, inheritedHelp);
                return;
            }

            if (raw is IList list)
            {
                foreach (var item in list)
                {
                    Add(item, inheritedHelp);
                }

                return;
            }

            AddMapping(Mapping(raw), inheritedHelp);
        }

        void AddMapping(IReadOnlyDictionary<string, object?> entry, string? inheritedHelp)
        {
            var name = Scalar(entry, "name") ?? Scalar(entry, "env_var");
            if (name is null || !EnvironmentVariableRegex().IsMatch(name) || !seen.Add(name))
            {
                return;
            }

            result.Add(new SkillEnvironmentVariable(
                name,
                Scalar(entry, "prompt") ?? $"Enter value for {name}",
                Scalar(entry, "help")
                    ?? Scalar(entry, "provider_url")
                    ?? Scalar(entry, "url")
                    ?? inheritedHelp,
                Scalar(entry, "required_for"),
                entry.TryGetValue("optional", out var optional) && IsTrue(optional)));
        }

        if (frontmatter.TryGetValue("required_environment_variables", out var required))
        {
            Add(required, setupHelp);
        }

        if (setup.TryGetValue("collect_secrets", out var secrets))
        {
            Add(secrets, setupHelp);
        }

        if (prerequisites.TryGetValue("env_vars", out var legacy))
        {
            Add(legacy, setupHelp);
        }

        return result;
    }

    private static bool IsTrue(object? value)
        => value is bool flag
            ? flag
            : bool.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), out var parsed)
                && parsed;

    private static string FirstBodyDescription(string body)
        => body.Split('\n')
            .Select(line => line.Trim())
            .FirstOrDefault(line => line.Length > 0 && !line.StartsWith('#'))
            ?? string.Empty;

    private static string CurrentPlatform()
    {
        if (OperatingSystem.IsWindows())
        {
            return "windows";
        }

        if (OperatingSystem.IsMacOS())
        {
            return "macos";
        }

        return "linux";
    }

    private static string NormalizePlatform(string value)
    {
        var normalized = value.Trim().ToLowerInvariant();
        return normalized switch
        {
            "win32" or "win" => "windows",
            "darwin" or "osx" => "macos",
            _ => normalized,
        };
    }

    private static IReadOnlySet<string> DetectActiveEnvironments()
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (File.Exists("/.dockerenv") || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER")))
        {
            result.Add("docker");
        }

        if (Directory.Exists("/run/s6") || Directory.Exists("/package/admin/s6-overlay"))
        {
            result.Add("s6");
        }

        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("HERMES_KANBAN_TASK"))
            || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("HERMES_KANBAN_BOARD")))
        {
            result.Add("kanban");
        }

        return result;
    }

    [GeneratedRegex("(?:\\r?\\n)---[ \\t]*(?:\\r?\\n|$)", RegexOptions.CultureInvariant)]
    private static partial Regex FrontmatterEndRegex();

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex EnvironmentVariableRegex();
}
