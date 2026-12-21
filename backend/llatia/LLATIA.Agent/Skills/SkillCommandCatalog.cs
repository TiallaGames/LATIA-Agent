
using System.Text.RegularExpressions;

namespace LLATIA.Agent.Skills;

public enum SkillSlashCommandKind
{
    Skill,
    Bundle,
    Learn,
}

public sealed record SkillSlashCommand(
    string Command,
    string Name,
    string Description,
    SkillSlashCommandKind Kind,
    SkillDocument? Skill = null,
    SkillBundle? Bundle = null);

public sealed record SlashCommandEntry(
    string Command,
    string Description,
    string Category,
    string Kind);

public sealed record SlashCommandCategory(
    string Name,
    IReadOnlyList<SlashCommandEntry> Entries);

public sealed record CommandsCatalogResult(
    IReadOnlyList<SlashCommandEntry> Entries,
    IReadOnlyList<SlashCommandCategory> Categories,
    int SkillCount,
    int BundleCount);

public sealed record SlashCompletionItem(
    string Text,
    string Display,
    string Meta,
    string Group);

public sealed record SlashCompletionResult(
    IReadOnlyList<SlashCompletionItem> Items,
    int ReplaceFrom = 1);

public sealed partial class SkillCommandCatalog
{
    public const int MaxStackedSkills = 5;

    private readonly SkillLibrary _library;
    private readonly SkillBundleCatalog _bundles;
    private readonly HashSet<string> _coreCommands;

    public SkillCommandCatalog(
        SkillLibrary library,
        SkillBundleCatalog bundles,
        IEnumerable<string>? coreCommands = null)
    {
        _library = library ?? throw new ArgumentNullException(nameof(library));
        _bundles = bundles ?? throw new ArgumentNullException(nameof(bundles));
        _coreCommands = new HashSet<string>(
            (coreCommands ?? Array.Empty<string>())
                .Select(command => command.Trim().TrimStart('/').ToLowerInvariant())
                .Where(command => command.Length > 0),
            StringComparer.Ordinal);
    }

    public IReadOnlyList<SkillSlashCommand> Commands
    {
        get
        {
            _library.Refresh();
            _bundles.Refresh();
            var commands = new Dictionary<string, SkillSlashCommand>(StringComparer.Ordinal);
            foreach (var bundle in _bundles.Bundles)
            {
                if (_coreCommands.Contains(bundle.Slug))
                {
                    continue;
                }

                commands.TryAdd(bundle.Command, new SkillSlashCommand(
                    bundle.Command,
                    bundle.Name,
                    bundle.Description,
                    SkillSlashCommandKind.Bundle,
                    Bundle: bundle));
            }

            foreach (var skill in _library.ListVisible())
            {
                var slug = Slugify(skill.Metadata.Name);
                if (slug.Length == 0 || _coreCommands.Contains(slug))
                {
                    continue;
                }

                var command = "/" + slug;
                commands.TryAdd(command, new SkillSlashCommand(
                    command,
                    skill.Metadata.Name,
                    skill.Metadata.Description.Length == 0
                        ? $"Invoke the {skill.Metadata.Name} skill"
                        : skill.Metadata.Description,
                    SkillSlashCommandKind.Skill,
                    Skill: skill));
            }

            return commands.Values
                .OrderBy(command => command.Command, StringComparer.Ordinal)
                .ToArray();
        }
    }

    public bool TryResolve(string token, out SkillSlashCommand command)
    {
        var normalized = NormalizeCommand(token);
        command = Commands.FirstOrDefault(candidate =>
            string.Equals(candidate.Command, normalized, StringComparison.Ordinal))!;
        return command is not null;
    }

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

    public static string NormalizeCommand(string token)
        => "/" + token.Trim().TrimStart('/').Replace('_', '-').ToLowerInvariant();

    [GeneratedRegex("[^a-z0-9-]", RegexOptions.CultureInvariant)]
    private static partial Regex InvalidCharactersRegex();

    [GeneratedRegex("-{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex MultipleHyphensRegex();
}

public sealed class SkillCommandApi
{
    private readonly SkillCommandCatalog _catalog;

    public SkillCommandApi(SkillCommandCatalog catalog)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
    }

    public CommandsCatalogResult CommandsCatalog()
    {
        var commands = _catalog.Commands;
        var entries = commands.Select(command => new SlashCommandEntry(
                command.Command,
                Truncate(command.Description, 120, "…"),
                command.Kind == SkillSlashCommandKind.Bundle ? "Skill bundles" : "Skills",
                command.Kind == SkillSlashCommandKind.Bundle ? "bundle" : "skill"))
            .ToArray();
        var categories = entries
            .GroupBy(entry => entry.Category)
            .OrderBy(group => group.Key == "Skill bundles" ? 0 : 1)
            .Select(group => new SlashCommandCategory(group.Key, group.ToArray()))
            .ToArray();
        return new CommandsCatalogResult(
            entries,
            categories,
            commands.Count(command => command.Kind == SkillSlashCommandKind.Skill),
            commands.Count(command => command.Kind == SkillSlashCommandKind.Bundle));
    }

    public SlashCompletionResult CompleteSlash(string text, int limit = 30)
    {
        if (limit <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(limit));
        }

        if (string.IsNullOrEmpty(text) || !text.StartsWith('/'))
        {
            return new SlashCompletionResult([]);
        }

        var commands = _catalog.Commands;
        if (text.Any(char.IsWhiteSpace))
        {
            return CompleteStacked(text, commands, limit);
        }

        var word = text[1..].ToLowerInvariant().Replace('_', '-');
        var items = commands
            .Where(command => command.Command[1..].StartsWith(word, StringComparison.Ordinal))
            .Take(limit)
            .Select(command => Completion(command, word))
            .ToArray();
        return new SlashCompletionResult(items);
    }

    private static SlashCompletionResult CompleteStacked(
        string text,
        IReadOnlyList<SkillSlashCommand> commands,
        int limit)
    {
        var tokens = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var endsWithWhitespace = char.IsWhiteSpace(text[^1]);
        var completed = endsWithWhitespace ? tokens : tokens[..^1];
        var current = endsWithWhitespace || tokens.Length == 0 ? string.Empty : tokens[^1];
        var skillByCommand = commands
            .Where(command => command.Kind == SkillSlashCommandKind.Skill)
            .ToDictionary(command => command.Command, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var token in completed)
        {
            var normalized = SkillCommandCatalog.NormalizeCommand(token);
            if (!skillByCommand.ContainsKey(normalized) || !seen.Add(normalized))
            {
                return new SlashCompletionResult([]);
            }
        }

        if (seen.Count >= SkillCommandCatalog.MaxStackedSkills
            || !current.StartsWith('/'))
        {
            return new SlashCompletionResult([]);
        }

        var currentCommand = SkillCommandCatalog.NormalizeCommand(current);
        var items = skillByCommand.Values
            .Where(command => !seen.Contains(command.Command))
            .Where(command => command.Command.StartsWith(currentCommand, StringComparison.Ordinal))
            .Take(limit)
            .Select(command => new SlashCompletionItem(
                command.Command == currentCommand ? command.Command + " " : command.Command,
                command.Command,
                "⚡ " + Truncate(command.Description, 50, "..."),
                "Skills"))
            .ToArray();
        return new SlashCompletionResult(items, Math.Max(1, text.LastIndexOf('/') + 1));
    }

    private static SlashCompletionItem Completion(SkillSlashCommand command, string typedWord)
    {
        var exact = string.Equals(command.Command[1..], typedWord, StringComparison.Ordinal);
        if (command.Kind == SkillSlashCommandKind.Bundle)
        {
            return new SlashCompletionItem(
                exact ? command.Command + " " : command.Command,
                command.Command,
                $"▣ {Truncate(command.Description, 50, "...")} ({command.Bundle!.Skills.Count} skills)",
                "Skill bundles");
        }

        return new SlashCompletionItem(
            exact ? command.Command + " " : command.Command,
            command.Command,
            "⚡ " + Truncate(command.Description, 50, "..."),
            "Skills");
    }

    private static string Truncate(string value, int length, string suffix)
        => value.Length > length ? value[..length] + suffix : value;
}
