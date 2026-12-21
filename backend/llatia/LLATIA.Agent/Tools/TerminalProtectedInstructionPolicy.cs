using System.Text;
using System.Text.RegularExpressions;

namespace LLATIA.Agent.Tools;

internal static class TerminalProtectedInstructionPolicy
{
    private static readonly HashSet<string> CopyDestinationCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "copy-item", "cpi", "cp", "install",
    };

    private static readonly HashSet<string> MoveCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "move-item", "mi", "mv", "rename-item", "rni", "ren",
    };

    private static readonly HashSet<string> FirstTargetCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "set-content", "sc", "add-content", "ac", "out-file", "new-item", "ni",
    };

    private static readonly HashSet<string> AllTargetCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "clear-content", "clc", "remove-item", "ri", "rm", "del", "erase", "tee", "tee-object",
        "touch", "truncate",
    };

    private static readonly HashSet<string> PathParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "path", "literalpath", "filepath", "destination", "destinationpath", "target", "targetpath",
        "newname",
    };

    private static readonly HashSet<string> NestedShells = new(StringComparer.OrdinalIgnoreCase)
    {
        "bash", "sh", "zsh", "pwsh", "powershell", "powershell.exe", "cmd", "cmd.exe",
    };

    public static IReadOnlyList<ProtectedTerminalWrite> FindProtectedWrites(
        string command,
        string workingDirectory,
        FileSafetyPolicy safety)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ArgumentNullException.ThrowIfNull(safety);
        if (string.IsNullOrWhiteSpace(command))
        {
            return [];
        }

        var matches = new Dictionary<string, ProtectedTerminalWrite>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        Analyze(command, workingDirectory, safety, matches, depth: 0);
        var comparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        return matches.Values
            .OrderBy(match => match.ResolvedPath, comparer)
            .ToArray();
    }

    public static bool MentionsProtectedInstruction(string command, string workingDirectory, FileSafetyPolicy safety)
    {
        foreach (Match match in Regex.Matches(command, @"[A-Za-z0-9_.:-]+(?:[\\/][A-Za-z0-9_.:-]+)*"))
        {
            if (safety.GetProtectedInstructionReason(match.Value, match.Value, workingDirectory) is not null)
                return true;
        }
        return false;
    }

    private static void Analyze(
        string command,
        string workingDirectory,
        FileSafetyPolicy safety,
        IDictionary<string, ProtectedTerminalWrite> matches,
        int depth)
    {
        if (depth > 2)
        {
            return;
        }

        var tokens = ExpandSimpleVariables(Tokenize(command));
        if (tokens.Count == 0)
        {
            return;
        }

        for (var index = 0; index < tokens.Count - 1; index++)
        {
            if (tokens[index].Kind == ShellTokenKind.Redirection
                && tokens[index + 1].Kind == ShellTokenKind.Word)
            {
                AddIfProtected(tokens[index + 1].Value, workingDirectory, safety, matches);
            }
        }

        foreach (var segment in SplitSegments(tokens))
        {
            AnalyzeSegment(segment, workingDirectory, safety, matches, depth);
        }
    }

    private static void AnalyzeSegment(
        IReadOnlyList<ShellToken> segment,
        string workingDirectory,
        FileSafetyPolicy safety,
        IDictionary<string, ProtectedTerminalWrite> matches,
        int depth)
    {
        var words = segment
            .Where(token => token.Kind == ShellTokenKind.Word)
            .Select(token => token.Value)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .ToArray();
        if (words.Length == 0)
        {
            return;
        }

        for (var index = 0; index < words.Length - 1; index++)
        {
            var launcher = NormalizeCommandName(words[index]);
            if (!NestedShells.Contains(launcher))
            {
                continue;
            }

            var option = words[index + 1];
            if (option.Equals("-c", StringComparison.OrdinalIgnoreCase)
                || option.Equals("-command", StringComparison.OrdinalIgnoreCase)
                || option.Equals("-encodedcommand", StringComparison.OrdinalIgnoreCase)
                || option.Equals("/c", StringComparison.OrdinalIgnoreCase))
            {
                if (index + 2 < words.Length
                    && !option.Equals("-encodedcommand", StringComparison.OrdinalIgnoreCase))
                {
                    Analyze(words[index + 2], workingDirectory, safety, matches, depth + 1);
                }
                break;
            }
        }

        var commandIndex = -1;
        var commandName = string.Empty;
        for (var index = 0; index < words.Length; index++)
        {
            var candidate = NormalizeCommandName(words[index]);
            if (CopyDestinationCommands.Contains(candidate)
                || MoveCommands.Contains(candidate)
                || FirstTargetCommands.Contains(candidate)
                || AllTargetCommands.Contains(candidate))
            {
                commandIndex = index;
                commandName = candidate;
                break;
            }
        }
        if (commandIndex < 0)
        {
            return;
        }

        var arguments = words[(commandIndex + 1)..];
        for (var index = 0; index < arguments.Length; index++)
        {
            var argument = arguments[index];
            if (TrySplitNamedArgument(argument, out var parameter, out var inlineValue)
                && PathParameters.Contains(parameter))
            {
                if (!string.IsNullOrWhiteSpace(inlineValue))
                {
                    AddIfProtected(inlineValue, workingDirectory, safety, matches);
                }
                else if (index + 1 < arguments.Length)
                {
                    AddIfProtected(arguments[++index], workingDirectory, safety, matches);
                }
            }
        }

        var positionals = arguments
            .Where(argument => !LooksLikeOption(argument))
            .ToArray();
        if (CopyDestinationCommands.Contains(commandName))
        {
            if (positionals.Length > 0)
            {
                AddIfProtected(positionals[^1], workingDirectory, safety, matches);
            }
        }
        else if (MoveCommands.Contains(commandName))
        {
            foreach (var positional in positionals)
            {
                AddIfProtected(positional, workingDirectory, safety, matches);
            }
        }
        else if (FirstTargetCommands.Contains(commandName))
        {
            if (positionals.Length > 0)
            {
                AddIfProtected(positionals[0], workingDirectory, safety, matches);
            }
        }
        else
        {
            foreach (var positional in positionals)
            {
                AddIfProtected(positional, workingDirectory, safety, matches);
            }
        }

        if (CopyDestinationCommands.Contains(commandName))
        {
            return;
        }
        foreach (var argument in arguments)
        {
            AddIfProtected(argument, workingDirectory, safety, matches);
        }
    }

    private static void AddIfProtected(
        string candidate,
        string workingDirectory,
        FileSafetyPolicy safety,
        IDictionary<string, ProtectedTerminalWrite> matches)
    {
        var requested = NormalizeCandidate(candidate);
        if (string.IsNullOrWhiteSpace(requested))
        {
            return;
        }

        string resolved;
        try
        {
            resolved = safety.ResolvePath(requested, workingDirectory);
        }
        catch (Exception exception) when (
            exception is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            resolved = Path.Combine(workingDirectory, requested);
        }

        string? reason;
        try
        {
            reason = safety.GetProtectedInstructionReason(requested, resolved, workingDirectory);
        }
        catch (Exception exception) when (
            exception is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            return;
        }
        if (reason is null)
        {
            return;
        }

        string canonical;
        try
        {
            canonical = Path.GetFullPath(resolved);
        }
        catch
        {
            canonical = requested;
        }
        matches[canonical] = new ProtectedTerminalWrite(requested, canonical, reason);
    }

    private static string NormalizeCandidate(string value)
    {
        var candidate = value.Trim().Trim('"', '\'', '`', '(', ')', '[', ']', '{', '}', ',', ';');
        var assignment = candidate.IndexOfAny(['=', ':']);
        if (candidate.StartsWith('-') && assignment > 0 && assignment + 1 < candidate.Length)
        {
            candidate = candidate[(assignment + 1)..];
        }
        return candidate.Trim().Trim('"', '\'', '`', '(', ')', '[', ']', '{', '}', ',', ';');
    }

    private static bool TrySplitNamedArgument(
        string argument,
        out string parameter,
        out string? value)
    {
        parameter = string.Empty;
        value = null;
        if (!argument.StartsWith('-') || argument.Length < 2)
        {
            return false;
        }

        var separator = argument.IndexOfAny(['=', ':'], 1);
        parameter = (separator < 0 ? argument[1..] : argument[1..separator]).TrimStart('-');
        if (separator >= 0 && separator + 1 < argument.Length)
        {
            value = argument[(separator + 1)..];
        }
        return true;
    }

    private static bool LooksLikeOption(string value) =>
        value.StartsWith('-') && !value.StartsWith("./", StringComparison.Ordinal);

    private static string NormalizeCommandName(string value)
    {
        var candidate = NormalizeCandidate(value).Replace('\\', '/');
        var slash = candidate.LastIndexOf('/');
        if (slash >= 0)
        {
            candidate = candidate[(slash + 1)..];
        }
        return candidate.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? candidate[..^4]
            : candidate;
    }

    private static IEnumerable<IReadOnlyList<ShellToken>> SplitSegments(
        IReadOnlyList<ShellToken> tokens)
    {
        var segment = new List<ShellToken>();
        foreach (var token in tokens)
        {
            if (token.Kind == ShellTokenKind.Separator)
            {
                if (segment.Count > 0)
                {
                    yield return segment;
                    segment = [];
                }
                continue;
            }
            segment.Add(token);
        }
        if (segment.Count > 0)
        {
            yield return segment;
        }
    }

    private static IReadOnlyList<ShellToken> Tokenize(string command)
    {
        var result = new List<ShellToken>();
        var buffer = new StringBuilder();
        char quote = '\0';

        void FlushWord()
        {
            if (buffer.Length == 0) return;
            result.Add(new ShellToken(buffer.ToString(), ShellTokenKind.Word));
            buffer.Clear();
        }

        for (var index = 0; index < command.Length; index++)
        {
            var current = command[index];
            if (quote != '\0')
            {
                if (current == quote)
                {
                    quote = '\0';
                }
                else
                {
                    buffer.Append(current);
                }
                continue;
            }

            if (current is '\'' or '"' or '`')
            {
                quote = current;
                continue;
            }
            if (current is '\r' or '\n')
            {
                FlushWord();
                result.Add(new ShellToken(";", ShellTokenKind.Separator));
                if (current == '\r' && index + 1 < command.Length && command[index + 1] == '\n') index++;
                continue;
            }
            if (char.IsWhiteSpace(current))
            {
                FlushWord();
                continue;
            }

            if (current is ';' or '|'
                || current == '&' && index + 1 < command.Length && command[index + 1] == '&')
            {
                FlushWord();
                var op = current.ToString();
                if (index + 1 < command.Length && command[index + 1] == current)
                {
                    op += command[++index];
                }
                result.Add(new ShellToken(op, ShellTokenKind.Separator));
                continue;
            }

            if (current == '>'
                || char.IsDigit(current) && index + 1 < command.Length && command[index + 1] == '>'
                || current == '*' && index + 1 < command.Length && command[index + 1] == '>')
            {
                FlushWord();
                var op = current.ToString();
                if (current != '>') op += command[++index];
                if (index + 1 < command.Length && command[index + 1] == '>') op += command[++index];
                result.Add(new ShellToken(op, ShellTokenKind.Redirection));
                continue;
            }

            buffer.Append(current);
        }
        FlushWord();
        return result;
    }

    private static IReadOnlyList<ShellToken> ExpandSimpleVariables(
        IReadOnlyList<ShellToken> tokens)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < tokens.Count; index++)
        {
            if (tokens[index].Kind != ShellTokenKind.Word)
            {
                continue;
            }

            var word = tokens[index].Value;
            var separator = word.IndexOf('=');
            if (separator > 0 && separator + 1 < word.Length)
            {
                AddVariable(values, word[..separator], word[(separator + 1)..]);
                continue;
            }
            if (index + 2 < tokens.Count
                && tokens[index + 1] is { Kind: ShellTokenKind.Word, Value: "=" }
                && tokens[index + 2].Kind == ShellTokenKind.Word)
            {
                AddVariable(values, word, tokens[index + 2].Value);
            }
        }
        if (values.Count == 0)
        {
            return tokens;
        }

        return tokens
            .Select(token => token.Kind == ShellTokenKind.Word
                             && values.TryGetValue(token.Value, out var expanded)
                ? token with { Value = expanded }
                : token)
            .ToArray();
    }

    private static void AddVariable(
        IDictionary<string, string> values,
        string rawName,
        string value)
    {
        var name = rawName.Trim().TrimStart('$').Trim('{', '}').Trim('%');
        if (string.IsNullOrWhiteSpace(name)
            || name.Any(character => !char.IsLetterOrDigit(character) && character != '_'))
        {
            return;
        }

        values["$" + name] = value;
        values["${" + name + "}"] = value;
        values["%" + name + "%"] = value;
    }

    private readonly record struct ShellToken(string Value, ShellTokenKind Kind);

    private enum ShellTokenKind
    {
        Word,
        Separator,
        Redirection,
    }
}

internal sealed record ProtectedTerminalWrite(
    string RequestedPath,
    string ResolvedPath,
    string Reason);
