
using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using YamlDotNet.Serialization;

namespace LLATIA.Agent.Skills;

public sealed record SkillBundle(
    string Name,
    string Slug,
    string Description,
    IReadOnlyList<string> Skills,
    string Instruction,
    string Path)
{
    public string Command => "/" + Slug;
}

public sealed partial class SkillBundleCatalog
{
    private readonly object _gate = new();
    private SkillBundle[] _bundles = [];

    public SkillBundleCatalog(string agentHomeDirectory, string? bundlesDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentHomeDirectory);
        var home = Path.GetFullPath(agentHomeDirectory);
        BundlesDirectory = Path.GetFullPath(
            string.IsNullOrWhiteSpace(bundlesDirectory)
                ? Path.Combine(home, "skill-bundles")
                : bundlesDirectory);
        Refresh();
    }

    public string BundlesDirectory { get; }

    public IReadOnlyList<SkillBundle> Bundles
    {
        get
        {
            lock (_gate)
            {
                return _bundles.ToArray();
            }
        }
    }

    public void Refresh()
    {
        if (!Directory.Exists(BundlesDirectory))
        {
            lock (_gate)
            {
                _bundles = [];
            }

            return;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var bundles = new List<SkillBundle>();
        foreach (var path in Directory.EnumerateFiles(BundlesDirectory, "*.yaml")
                     .Order(StringComparer.Ordinal)
                     .Concat(Directory.EnumerateFiles(BundlesDirectory, "*.yml")
                         .Order(StringComparer.Ordinal)))
        {
            var bundle = TryLoad(path);
            if (bundle is not null && seen.Add(bundle.Slug))
            {
                bundles.Add(bundle);
            }
        }

        lock (_gate)
        {
            _bundles = bundles.OrderBy(bundle => bundle.Slug, StringComparer.Ordinal).ToArray();
        }
    }

    public bool TryGetCommand(string command, out SkillBundle bundle)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            bundle = null!;
            return false;
        }

        var normalized = "/" + command.Trim().TrimStart('/').Replace('_', '-').ToLowerInvariant();
        lock (_gate)
        {
            bundle = _bundles.FirstOrDefault(item =>
                string.Equals(item.Command, normalized, StringComparison.Ordinal))!;
            return bundle is not null;
        }
    }

    public bool TryGet(string name, out SkillBundle bundle)
        => TryGetCommand("/" + Slugify(name), out bundle);

    public static string Slugify(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        var slug = name.Trim().ToLowerInvariant().Replace(' ', '-').Replace('_', '-');
        slug = InvalidCharactersRegex().Replace(slug, string.Empty);
        return MultipleHyphensRegex().Replace(slug, "-").Trim('-');
    }

    private static SkillBundle? TryLoad(string path)
    {
        try
        {
            var raw = new DeserializerBuilder().Build()
                .Deserialize<object?>(File.ReadAllText(path, Encoding.UTF8));
            var mapping = NormalizeMapping(raw);
            if (mapping.Count == 0)
            {
                return null;
            }

            var name = Scalar(mapping.GetValueOrDefault("name"))
                ?? Path.GetFileNameWithoutExtension(path);
            var skills = Strings(mapping.GetValueOrDefault("skills"));
            var slug = Slugify(name);
            if (name.Length == 0 || slug.Length == 0 || skills.Count == 0)
            {
                return null;
            }

            return new SkillBundle(
                name,
                slug,
                Scalar(mapping.GetValueOrDefault("description"))
                    ?? $"Load {skills.Count} skills as a bundle",
                skills,
                Scalar(mapping.GetValueOrDefault("instruction")) ?? string.Empty,
                Path.GetFullPath(path));
        }
        catch
        {
            return null;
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
            if (!string.IsNullOrWhiteSpace(key))
            {
                result[key] = entry.Value;
            }
        }

        return result;
    }

    private static string? Scalar(object? value)
    {
        var text = Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim();
        return string.IsNullOrEmpty(text) ? null : text;
    }

    private static IReadOnlyList<string> Strings(object? value)
    {
        if (value is not IList list)
        {
            return [];
        }

        return list.Cast<object?>()
            .Select(Scalar)
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Select(item => item!)
            .ToArray();
    }

    [GeneratedRegex("[^a-z0-9-]", RegexOptions.CultureInvariant)]
    private static partial Regex InvalidCharactersRegex();

    [GeneratedRegex("-{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex MultipleHyphensRegex();
}
