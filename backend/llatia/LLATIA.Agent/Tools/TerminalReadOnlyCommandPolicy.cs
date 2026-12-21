using System.Text;

namespace LLATIA.Agent.Tools;

internal static class TerminalReadOnlyCommandPolicy
{
    private static readonly HashSet<string> PowerShellReadCommands = new(
        StringComparer.OrdinalIgnoreCase)
    {
        "cat", "dir", "echo", "format-hex", "gc", "gci", "get-childitem",
        "get-content", "get-filehash", "get-item", "get-location", "get-process",
        "get-service", "gi", "gl", "gps", "ls", "ps", "pwd", "resolve-path",
        "select-string", "sls", "test-path", "type", "write-output",
    };

    private static readonly HashSet<string> BashReadCommands = new(StringComparer.Ordinal)
    {
        "basename", "cat", "df", "dirname", "du", "echo", "file", "grep",
        "head", "ls", "printf", "pwd", "readlink", "realpath", "stat", "tail",
        "tree", "type", "wc",
    };

    private static readonly HashSet<string> GitReadSubcommands = new(StringComparer.Ordinal)
    {
        "for-each-ref", "ls-files", "ls-tree", "rev-parse", "show-ref",
    };

    public static bool IsStrictlyReadOnly(string command, TerminalShell shell)
    {
        if (!TryTokenize(command, shell, out var tokens) || tokens.Count == 0)
        {
            return false;
        }

        var executable = NormalizeExecutable(tokens[0], shell);
        if (executable is null)
        {
            return false;
        }

        var arguments = tokens.Skip(1).ToArray();
        if (EqualsCommand(executable, "rg", shell))
        {
            return IsSafeRipgrep(arguments);
        }

        if (EqualsCommand(executable, "git", shell))
        {
            return IsSafeGit(arguments);
        }

        var allowlist = shell == TerminalShell.PowerShell
            ? PowerShellReadCommands
            : BashReadCommands;
        return allowlist.Contains(executable);
    }

    private static bool IsSafeRipgrep(IReadOnlyList<CommandToken> arguments)
    {
        var noConfig = false;
        var endOfOptions = false;
        foreach (var argument in arguments)
        {
            if (!endOfOptions && argument.Text == "--")
            {
                endOfOptions = true;
                continue;
            }

            if (!endOfOptions)
            {
                if (argument.Text.Equals("--no-config", StringComparison.Ordinal))
                {
                    noConfig = true;
                }
                if (argument.Text.Equals("--pre", StringComparison.Ordinal)
                    || argument.Text.StartsWith("--pre=", StringComparison.Ordinal)
                    || argument.Text.Equals("--pre-glob", StringComparison.Ordinal)
                    || argument.Text.StartsWith("--pre-glob=", StringComparison.Ordinal)
                    || argument.Text.Equals("--search-zip", StringComparison.Ordinal)
                    || argument.Text.StartsWith("--search-zip=", StringComparison.Ordinal)
                    || IsShortOptionBundleWith(argument.Text, 'z'))
                {
                    return false;
                }
            }

            if (!endOfOptions && argument.HasUnquotedGlob)
            {
                return false;
            }
        }

        return noConfig;
    }

    private static bool IsSafeGit(IReadOnlyList<CommandToken> arguments)
    {
        if (arguments.Count == 1
            && arguments[0].Text is "--version" or "-v")
        {
            return true;
        }

        var index = 0;
        while (index < arguments.Count
               && arguments[index].Text is "--no-pager" or "--no-optional-locks")
        {
            index++;
        }

        if (index >= arguments.Count
            || arguments[index].Text.StartsWith("-", StringComparison.Ordinal))
        {
            return false;
        }

        var subcommand = arguments[index++].Text;
        if (!GitReadSubcommands.Contains(subcommand))
        {
            return false;
        }

        var endOfOptions = false;
        for (; index < arguments.Count; index++)
        {
            var argument = arguments[index];
            if (!endOfOptions && argument.Text == "--")
            {
                endOfOptions = true;
                continue;
            }

            if (!endOfOptions && argument.HasUnquotedGlob)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsShortOptionBundleWith(string value, char option)
    {
        if (value.Length < 2
            || value[0] != '-'
            || value.StartsWith("--", StringComparison.Ordinal))
        {
            return false;
        }

        return value.AsSpan(1).Contains(option);
    }

    private static bool EqualsCommand(string actual, string expected, TerminalShell shell) =>
        string.Equals(
            actual,
            expected,
            shell == TerminalShell.PowerShell
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal);

    private static string? NormalizeExecutable(CommandToken token, TerminalShell shell)
    {
        if (token.WasQuoted
            || token.Text.Length == 0
            || token.Text.IndexOfAny(['/', '\\', ':']) >= 0)
        {
            return null;
        }

        var executable = token.Text;
        if (executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            executable = executable[..^4];
        }

        return shell == TerminalShell.PowerShell
            ? executable.ToLowerInvariant()
            : executable;
    }

    private static bool TryTokenize(
        string? command,
        TerminalShell shell,
        out IReadOnlyList<CommandToken> tokens)
    {
        tokens = [];
        if (string.IsNullOrWhiteSpace(command) || command.Length > 128_000)
        {
            return false;
        }

        var result = new List<CommandToken>();
        var current = new StringBuilder();
        var tokenStarted = false;
        var tokenWasQuoted = false;
        var hasUnquotedGlob = false;
        char quote = '\0';

        void Flush()
        {
            if (!tokenStarted)
            {
                return;
            }

            result.Add(new CommandToken(
                current.ToString(),
                tokenWasQuoted,
                hasUnquotedGlob));
            current.Clear();
            tokenStarted = false;
            tokenWasQuoted = false;
            hasUnquotedGlob = false;
        }

        for (var index = 0; index < command.Length; index++)
        {
            var character = command[index];
            if (quote != '\0')
            {
                if (character == quote)
                {
                    if (quote == '\''
                        && shell == TerminalShell.PowerShell
                        && index + 1 < command.Length
                        && command[index + 1] == '\'')
                    {
                        current.Append('\'');
                        index++;
                    }
                    else
                    {
                        quote = '\0';
                    }
                    continue;
                }

                if (quote == '"' && character is '$' or '`')
                {
                    return false;
                }
                if (quote == '"'
                    && shell == TerminalShell.Bash
                    && character == '\\')
                {
                    return false;
                }

                current.Append(character);
                continue;
            }

            if (character is '\'' or '"')
            {
                quote = character;
                tokenStarted = true;
                tokenWasQuoted = true;
                continue;
            }

            if (character is '\r' or '\n')
            {
                return false;
            }

            if (character is ' ' or '\t')
            {
                Flush();
                continue;
            }
            if (char.IsWhiteSpace(character))
            {
                return false;
            }

            if (character is ';' or '|' or '&' or '>' or '<' or '`' or '$'
                or '(' or ')' or '{' or '}' or '#' or '@' or '\0')
            {
                return false;
            }

            tokenStarted = true;
            if (character is '*' or '?' or '[')
            {
                hasUnquotedGlob = true;
            }
            current.Append(character);
        }

        if (quote != '\0')
        {
            return false;
        }

        Flush();
        tokens = result;
        return result.Count > 0 && result.Count <= 256;
    }

    private readonly record struct CommandToken(
        string Text,
        bool WasQuoted,
        bool HasUnquotedGlob);
}
