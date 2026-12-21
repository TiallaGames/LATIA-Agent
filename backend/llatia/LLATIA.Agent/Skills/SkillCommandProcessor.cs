
using System.Text;
using LLATIA.Agent.Engine;

namespace LLATIA.Agent.Skills;

public sealed record SkillInvocationResult(
    string Message,
    string Command,
    SkillSlashCommandKind Kind,
    IReadOnlyList<string> LoadedSkills,
    IReadOnlyList<string> MissingSkills,
    IReadOnlyList<string> DisabledSkills,
    string? UserInstruction);

public sealed class SkillCommandProcessor : IUserPromptPreprocessor
{
    public const string SkillInvocationPrefix = "[IMPORTANT: The user has invoked the ";
    public const string SingleSkillMarker = "The full skill content is loaded below.]";
    public const string SingleSkillInstruction =
        "The user has provided the following instruction alongside the skill invocation: ";
    public const string BundleMarker = " skill bundle,";
    public const string BundleUserInstruction = "\nUser instruction: ";
    public const string BundleFirstSkillBlock = "\n\n[Loaded as part of the ";

    private readonly SkillLibrary _library;
    private readonly SkillCommandCatalog _catalog;

    public SkillCommandProcessor(
        SkillLibrary library,
        SkillCommandCatalog catalog)
    {
        _library = library ?? throw new ArgumentNullException(nameof(library));
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
    }

    public static SkillCommandProcessor CreateDefault(string agentHomeDirectory)
    {
        var library = new SkillLibrary(agentHomeDirectory);
        var bundles = new SkillBundleCatalog(agentHomeDirectory);
        var catalog = new SkillCommandCatalog(library, bundles, ["learn"]);
        return new SkillCommandProcessor(library, catalog);
    }

    public ValueTask<string> ProcessAsync(
        string prompt,
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        cancellationToken.ThrowIfCancellationRequested();
        var result = Process(prompt, sessionId);
        return ValueTask.FromResult(result?.Message ?? prompt);
    }

    public SkillInvocationResult? Process(string input, string? sessionId = null)
    {
        if (string.IsNullOrWhiteSpace(input) || !input.StartsWith('/'))
        {
            return null;
        }

        var firstSplit = input.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
        if (firstSplit.Length == 0)
        {
            return null;
        }

        var rest = firstSplit.Length > 1 ? firstSplit[1] : string.Empty;
        if (string.Equals(
                SkillCommandCatalog.NormalizeCommand(firstSplit[0]),
                "/learn",
                StringComparison.Ordinal))
        {
            var request = rest.Trim();
            return new SkillInvocationResult(
                LearnPromptBuilder.Build(request),
                "/learn",
                SkillSlashCommandKind.Learn,
                [],
                [],
                [],
                EmptyToNull(request));
        }

        if (!_catalog.TryResolve(firstSplit[0], out var first))
        {
            return null;
        }

        if (first.Kind == SkillSlashCommandKind.Bundle)
        {
            return BuildBundle(first, rest.Trim(), sessionId);
        }

        var commands = new List<SkillSlashCommand> { first };
        var seen = new HashSet<string>(StringComparer.Ordinal) { first.Command };
        var remaining = rest;
        while (commands.Count < SkillCommandCatalog.MaxStackedSkills)
        {
            var stripped = remaining.TrimStart();
            if (!stripped.StartsWith('/'))
            {
                break;
            }

            var split = stripped.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
            if (split.Length == 0
                || !_catalog.TryResolve(split[0], out var next)
                || next.Kind != SkillSlashCommandKind.Skill
                || !seen.Add(next.Command))
            {
                break;
            }

            commands.Add(next);
            remaining = split.Length > 1 ? split[1] : string.Empty;
        }

        var instruction = remaining.Trim();
        return commands.Count == 1
            ? BuildSingle(first, instruction, sessionId)
            : BuildStacked(commands, instruction, sessionId);
    }

    public static string? ExtractUserInstructionFromSkillMessage(string? content)
    {
        if (content is null)
        {
            return null;
        }

        if (!content.StartsWith(SkillInvocationPrefix, StringComparison.Ordinal))
        {
            return content;
        }

        if (content.Contains(BundleMarker, StringComparison.Ordinal))
        {
            var marker = content.IndexOf(BundleUserInstruction, StringComparison.Ordinal);
            if (marker < 0)
            {
                return null;
            }

            var instruction = content[(marker + BundleUserInstruction.Length)..];
            var block = instruction.IndexOf(BundleFirstSkillBlock, StringComparison.Ordinal);
            if (block >= 0)
            {
                instruction = instruction[..block];
            }

            return EmptyToNull(instruction.Trim());
        }

        if (!content.Contains(SingleSkillMarker, StringComparison.Ordinal))
        {
            return null;
        }

        var singleMarker = content.LastIndexOf(SingleSkillInstruction, StringComparison.Ordinal);
        if (singleMarker < 0)
        {
            return null;
        }

        var singleInstruction = content[(singleMarker + SingleSkillInstruction.Length)..];
        var runtime = singleInstruction.IndexOf("\n\n[Runtime note:", StringComparison.Ordinal);
        if (runtime >= 0)
        {
            singleInstruction = singleInstruction[..runtime];
        }

        return EmptyToNull(singleInstruction.Trim());
    }

    private SkillInvocationResult? BuildSingle(
        SkillSlashCommand command,
        string instruction,
        string? sessionId)
    {
        var document = command.Skill;
        if (document is null || !CanInvoke(document))
        {
            return null;
        }

        var activation =
            $"[IMPORTANT: The user has invoked the \"{document.Metadata.Name}\" skill, indicating they want "
            + "you to follow its instructions. The full skill content is loaded below.]";
        var message = BuildSkillMessage(
            document,
            activation,
            instruction,
            sessionId);
        return new SkillInvocationResult(
            message,
            command.Command,
            SkillSlashCommandKind.Skill,
            [document.Metadata.Name],
            [],
            [],
            EmptyToNull(instruction));
    }

    private SkillInvocationResult? BuildStacked(
        IReadOnlyList<SkillSlashCommand> commands,
        string instruction,
        string? sessionId)
    {
        var loaded = new List<string>();
        var missing = new List<string>();
        var disabled = new List<string>();
        var blocks = new List<string>();
        foreach (var command in commands)
        {
            var document = command.Skill;
            if (document is null)
            {
                missing.Add(command.Name);
                continue;
            }

            if (_library.IsDisabled(document.Metadata.Name))
            {
                disabled.Add(document.Metadata.Name);
                continue;
            }

            if (!document.IsPlatformCompatible)
            {
                missing.Add(document.Metadata.Name);
                continue;
            }

            var activation =
                $"[Loaded as part of the stacked skill invocation \"{document.Metadata.Name}\".]";
            blocks.Add(BuildSkillMessage(document, activation, string.Empty, sessionId));
            loaded.Add(document.Metadata.Name);
        }

        if (blocks.Count == 0)
        {
            return null;
        }

        var typed = string.Join(' ', commands.Select(command => command.Command));
        var header = new List<string>
        {
            $"[IMPORTANT: The user has invoked the \"{typed}\" stacked skill bundle, loading {loaded.Count} skills together. Treat every skill below as active guidance for this turn.]",
            string.Empty,
            $"Skills loaded: {string.Join(", ", loaded)}",
        };
        if (missing.Count > 0)
        {
            header.Add($"Skills missing (skipped): {string.Join(", ", missing)}");
        }

        if (disabled.Count > 0)
        {
            header.Add($"Skills disabled for this platform (skipped): {string.Join(", ", disabled)}");
        }

        if (instruction.Length > 0)
        {
            header.Add(string.Empty);
            header.Add("User instruction: " + instruction);
        }

        var message = string.Join("\n\n", [string.Join('\n', header), .. blocks]);
        return new SkillInvocationResult(
            message,
            typed,
            SkillSlashCommandKind.Bundle,
            loaded,
            missing,
            disabled,
            EmptyToNull(instruction));
    }

    private SkillInvocationResult? BuildBundle(
        SkillSlashCommand command,
        string instruction,
        string? sessionId)
    {
        var bundle = command.Bundle;
        if (bundle is null)
        {
            return null;
        }

        var loaded = new List<string>();
        var missing = new List<string>();
        var disabled = new List<string>();
        var blocks = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var identifier in bundle.Skills)
        {
            if (!seen.Add(identifier))
            {
                continue;
            }

            if (!_library.TryGet(identifier, out var document))
            {
                missing.Add(identifier);
                continue;
            }

            if (_library.IsDisabled(document.Metadata.Name))
            {
                disabled.Add(document.Metadata.Name);
                continue;
            }

            if (!document.IsPlatformCompatible)
            {
                missing.Add(identifier);
                continue;
            }

            var activation = $"[Loaded as part of the \"{bundle.Name}\" skill bundle.]";
            blocks.Add(BuildSkillMessage(document, activation, string.Empty, sessionId));
            loaded.Add(document.Metadata.Name);
        }

        if (blocks.Count == 0)
        {
            return null;
        }

        var header = new List<string>
        {
            $"[IMPORTANT: The user has invoked the \"{bundle.Name}\" skill bundle, loading {loaded.Count} skills together. Treat every skill below as active guidance for this turn.]",
            string.Empty,
            $"Bundle: {bundle.Name}",
            $"Skills loaded: {string.Join(", ", loaded)}",
        };
        if (missing.Count > 0)
        {
            header.Add($"Skills missing (skipped): {string.Join(", ", missing)}");
        }

        if (disabled.Count > 0)
        {
            header.Add($"Skills disabled for this platform (skipped): {string.Join(", ", disabled)}");
        }

        if (bundle.Instruction.Length > 0)
        {
            header.Add(string.Empty);
            header.Add("Bundle instruction: " + bundle.Instruction);
        }

        if (instruction.Length > 0)
        {
            header.Add(string.Empty);
            header.Add("User instruction: " + instruction);
        }

        var message = string.Join("\n\n", [string.Join('\n', header), .. blocks]);
        return new SkillInvocationResult(
            message,
            command.Command,
            SkillSlashCommandKind.Bundle,
            loaded,
            missing,
            disabled,
            EmptyToNull(instruction));
    }

    private static string BuildSkillMessage(
        SkillDocument document,
        string activationNote,
        string userInstruction,
        string? sessionId)
    {
        var content = document.Content.Replace(
            "${HERMES_SKILL_DIR}",
            document.SkillDirectory,
            StringComparison.Ordinal);
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            content = content.Replace(
                "${HERMES_SESSION_ID}",
                sessionId,
                StringComparison.Ordinal);
        }

        var parts = new List<string>
        {
            activationNote,
            string.Empty,
            content.Trim(),
            string.Empty,
            $"[Skill directory: {document.SkillDirectory}]",
            "Resolve any relative paths in this skill (e.g. `scripts/foo.js`, `templates/config.yaml`) against that directory, then run them with the terminal tool using the absolute path.",
        };
        var missingEnvironment = document.Metadata.RequiredEnvironmentVariables
            .Where(item => !item.Optional)
            .Where(item => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(item.Name)))
            .Select(item => item.Name)
            .ToArray();
        if (missingEnvironment.Length > 0)
        {
            parts.Add(string.Empty);
            parts.Add(
                $"[Skill setup note: Setup needed before using this skill: missing {string.Join(", ", missingEnvironment.Select(name => "$" + name))}.]");
        }

        var supporting = EnumerateSupportingFiles(document.SkillDirectory);
        if (supporting.Count > 0)
        {
            parts.Add(string.Empty);
            parts.Add("[This skill has supporting files:]");
            foreach (var relative in supporting)
            {
                parts.Add($"- {relative}  ->  {Path.Combine(document.SkillDirectory, relative.Replace('/', Path.DirectorySeparatorChar))}");
            }

            parts.Add(
                $"\nLoad any of these with skill_view(name=\"{document.Metadata.Name}\", file_path=\"<path>\"), or run scripts directly by absolute path.");
        }

        if (userInstruction.Length > 0)
        {
            parts.Add(string.Empty);
            parts.Add(SingleSkillInstruction + userInstruction);
        }

        return string.Join('\n', parts);
    }

    private static IReadOnlyList<string> EnumerateSupportingFiles(string skillDirectory)
    {
        var result = new List<string>();
        foreach (var name in new[] { "references", "templates", "scripts", "assets" })
        {
            var root = Path.Combine(skillDirectory, name);
            if (!Directory.Exists(root))
            {
                continue;
            }

            foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                         .Order(StringComparer.Ordinal))
            {
                var info = new FileInfo(path);
                if (!info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    result.Add(Path.GetRelativePath(skillDirectory, path)
                        .Replace(Path.DirectorySeparatorChar, '/'));
                }
            }
        }

        return result;
    }

    private bool CanInvoke(SkillDocument document)
        => document.IsPlatformCompatible && !_library.IsDisabled(document.Metadata.Name);

    private static string? EmptyToNull(string value)
        => value.Length == 0 ? null : value;
}
