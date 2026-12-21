using System.Text;
using System.Text.RegularExpressions;

namespace LLATIA.Agent.Approvals;

internal static class ApprovalExecutionParser
{
    internal const string ParserLimitDescription = "command parser limit exceeded";
    internal const string MalformedExecutionDescription =
        "command parser limit or malformed executable payload";

    private const int MaxCommandChars = 128_000;
    private const int MaxSeparatorFreeCommandChars = 4_096;
    private const int MaxSegments = 25_000;

    private static readonly Regex EnvironmentAssignmentPattern = new(
        "^[A-Za-z_][A-Za-z0-9_]*=.*$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));
    private static readonly Regex ProgramBearingPattern = new(
        "(?:^|\\s)(?:py(?:\\.exe)?|python[23]?(?:\\.\\d+)*(?:\\.exe)?|node(?:js)?(?:\\.exe)?|perl[0-9]*(?:\\.\\d+)*(?:\\.exe)?|ruby[0-9.]*(?:\\.exe)?|php(?:\\.exe)?|powershell(?:\\.exe)?|pwsh(?:\\.exe)?|bash|sh|zsh|ksh|sort|rg|ag|man)(?:\\s|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> InterpreterExecFlags =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            ["python"] = Set("-c"),
            ["node"] = Set("-e", "--eval", "-p", "--print"),
            ["perl"] = Set("-e", "--eval"),
            ["ruby"] = Set("-e"),
            ["php"] = Set("-r"),
            ["powershell"] = Set("-command", "-c", "-file", "-f"),
        };

    private static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> InterpreterOptionsWithArgument =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            ["python"] = Set("-W", "-X", "--check-hash-based-pycs"),
            ["node"] = Set("-C", "--conditions", "--cpu-prof-dir", "--diagnostic-dir", "--icu-data-dir", "--import", "--loader", "--openssl-config", "--require", "--title"),
            ["perl"] = Set("-0", "-F", "-I", "-M", "-m", "-x"),
            ["ruby"] = Set("-C", "-E", "-F", "-I", "-K", "-r"),
            ["php"] = Set("-c", "-d", "-z"),
            ["powershell"] = Set("-configurationname", "-custompipename", "-executionpolicy", "-inputformat", "-outputformat", "-settingsfile", "-version", "-windowstyle", "-workingdirectory"),
        };

    private static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> ReadToolExecFlags =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            ["sort"] = Set("--compress-program"),
            ["rg"] = Set("--pre", "--hostname-bin"),
            ["ag"] = Set("--pager"),
            ["man"] = Set("--pager", "--html", "-P", "-H"),
        };

    private static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> ReadToolLongOptionsWithArgument =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            ["rg"] = Set("--after-context", "--before-context", "--color", "--colors", "--context", "--context-separator", "--dfa-size-limit", "--encoding", "--engine", "--field-context-separator", "--field-match-separator", "--file", "--generate", "--glob", "--hostname-bin", "--hyperlink-format", "--iglob", "--ignore-file", "--max-columns", "--max-count", "--max-depth", "--max-filesize", "--path-separator", "--pre", "--pre-glob", "--regex-size-limit", "--regexp", "--replace", "--sort", "--sortr", "--threads", "--type", "--type-add", "--type-clear", "--type-not"),
            ["sort"] = Set("--batch-size", "--buffer-size", "--compress-program", "--field-separator", "--files0-from", "--key", "--output", "--parallel", "--random-source", "--sort", "--temporary-directory"),
            ["man"] = Set("--config-file", "--encoding", "--extension", "--locale", "--manpath", "--pager", "--preprocessor", "--prompt", "--recode", "--sections", "--systems"),
            ["ag"] = Set("--ackmate-dir-filter", "--color-line-number", "--color-match", "--color-path", "--depth", "--filename-pattern", "--file-search-regex", "--ignore", "--ignore-dir", "--max-count", "--pager", "--path-to-ignore", "--width", "--workers"),
        };

    private static readonly IReadOnlyDictionary<string, IReadOnlySet<char>> ReadToolShortOptionsWithArgument =
        new Dictionary<string, IReadOnlySet<char>>(StringComparer.Ordinal)
        {
            ["rg"] = SetChars("efEmjgdtTABCMr"),
            ["sort"] = SetChars("koStT"),
            ["man"] = SetChars("CRLmMSserEPp"),
            ["ag"] = SetChars("gGmpW"),
        };

    private static readonly IReadOnlySet<string> GrepLongOptionsWithArgument = Set(
        "--after-context", "--before-context", "--binary-files", "--context",
        "--directories", "--devices", "--exclude", "--exclude-dir",
        "--exclude-from", "--include", "--label", "--max-count", "--regexp", "--file");
    private static readonly IReadOnlySet<char> GrepShortOptionsWithArgument = SetChars("ABCDDdefm");
    private static readonly IReadOnlySet<string> SudoOptionsWithArgument = Set(
        "-c", "--close-from", "-g", "--group", "-h", "--host",
        "-p", "--prompt", "-u", "--user");
    private static readonly IReadOnlySet<string> Wrappers = Set(
        "exec", "nohup", "setsid", "time", "command", "builtin");
    private static readonly IReadOnlySet<string> BashOptionsWithArgument = Set(
        "-O", "+O", "-o", "+o", "--init-file", "--rcfile");
    private static readonly IReadOnlySet<char> BashShortOptionLetters = SetChars(
        "ilrsDcabefhkmnptuvxBCEHPTOo");

    internal static bool ExceedsLimits(string command)
    {
        if (command.Length > MaxCommandChars)
        {
            return true;
        }

        var hasSeparator = false;
        var separators = 0;
        foreach (var character in command)
        {
            if (character is not (';' or '&' or '|' or '\n'))
            {
                continue;
            }

            hasSeparator = true;
            if (++separators >= MaxSegments)
            {
                return true;
            }
        }

        return command.Length > MaxSeparatorFreeCommandChars && !hasSeparator;
    }

    internal static IReadOnlyList<ExecutionFinding> FindExecutionMechanisms(string command)
    {
        var findings = new List<ExecutionFinding>();
        foreach (var segment in SplitTopLevelSegments(command))
        {
            var tokens = Tokenize(segment.Text, segment.Offset);
            if (tokens is null)
            {
                if (LooksProgramBearing(segment.Text))
                {
                    findings.Add(new ExecutionFinding(MalformedExecutionDescription));
                }

                continue;
            }

            var executableIndex = FindExecutableIndex(tokens);
            if (executableIndex < 0)
            {
                continue;
            }

            var executable = FileName(tokens[executableIndex].Value);
            var arguments = tokens.Skip(executableIndex + 1).ToArray();
            var family = InterpreterFamily(executable);
            if (family is not null)
            {
                var flag = FindInterpreterExecFlag(family, arguments);
                if (flag is not null)
                {
                    findings.Add(new ExecutionFinding("script execution via -e/-c flag"));
                    continue;
                }

                if (arguments.Any(token => token.Value.StartsWith("<<", StringComparison.Ordinal)))
                {
                    findings.Add(new ExecutionFinding("script execution via heredoc"));
                    continue;
                }
            }

            if (executable is "bash" or "sh" or "zsh" or "ksh")
            {
                var shell = FindBashExecPayload(arguments);
                if (shell.Found)
                {
                    findings.Add(new ExecutionFinding(
                        "shell command via -c/-lc flag",
                        shell.Payload));
                }
            }

            if (ReadToolExecFlags.ContainsKey(executable))
            {
                var readTool = FindReadToolExecution(executable, arguments);
                if (readTool is not null)
                {
                    findings.Add(new ExecutionFinding(
                        $"arbitrary program execution via {executable} {readTool.Value.Option}",
                        readTool.Value.Payload));
                }
            }
        }

        return findings;
    }

    internal static string CreateGrepSafeVariant(string command, out bool malformed)
    {
        malformed = false;
        var spans = new List<(int Start, int End)>();
        foreach (var segment in SplitTopLevelSegments(command))
        {
            var tokens = Tokenize(segment.Text, segment.Offset);
            if (tokens is null)
            {
                if (Regex.IsMatch(
                        segment.Text,
                        "(?:^|\\s)(?:grep|egrep)(?:\\s|$)",
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                        TimeSpan.FromSeconds(1))
                    && segment.Text.Contains("-P", StringComparison.Ordinal))
                {
                    malformed = true;
                }

                continue;
            }

            var executableIndex = FindExecutableIndex(tokens);
            if (executableIndex < 0
                || FileName(tokens[executableIndex].Value) is not ("grep" or "egrep"))
            {
                continue;
            }

            var arguments = tokens.Skip(executableIndex + 1).ToArray();
            var pcre = false;
            var explicitPatterns = false;
            var patternIndexes = new List<int>();
            int? operandIndex = null;
            var options = true;
            for (var index = 0; index < arguments.Length;)
            {
                var token = arguments[index].Value;
                if (options && token == "--")
                {
                    options = false;
                    index++;
                    continue;
                }

                if (options && token.StartsWith("--", StringComparison.Ordinal))
                {
                    var (option, attached) = SplitOption(token);
                    if (option == "--perl-regexp")
                    {
                        pcre = true;
                    }

                    if (option is "--regexp" or "--file")
                    {
                        explicitPatterns = true;
                    }

                    if (GrepLongOptionsWithArgument.Contains(option) && attached is null)
                    {
                        if (index + 1 >= arguments.Length)
                        {
                            malformed = true;
                            return command;
                        }

                        if (option == "--regexp")
                        {
                            patternIndexes.Add(index + 1);
                        }

                        index += 2;
                        continue;
                    }

                    if (option == "--regexp" && attached is not null)
                    {
                        patternIndexes.Add(index);
                    }

                    index++;
                    continue;
                }

                if (options && token.StartsWith("-", StringComparison.Ordinal) && token != "-")
                {
                    var characters = token.AsSpan(1);
                    for (var shortIndex = 0; shortIndex < characters.Length; shortIndex++)
                    {
                        var option = characters[shortIndex];
                        if (option == 'P')
                        {
                            pcre = true;
                        }

                        if (option is 'e' or 'f')
                        {
                            explicitPatterns = true;
                        }

                        if (!GrepShortOptionsWithArgument.Contains(option))
                        {
                            continue;
                        }

                        if (shortIndex + 1 < characters.Length)
                        {
                            if (option == 'e')
                            {
                                patternIndexes.Add(index);
                            }
                        }
                        else
                        {
                            if (index + 1 >= arguments.Length)
                            {
                                malformed = true;
                                return command;
                            }

                            if (option == 'e')
                            {
                                patternIndexes.Add(index + 1);
                            }

                            index++;
                        }

                        break;
                    }

                    index++;
                    continue;
                }

                operandIndex ??= index;
                index++;
            }

            if (!explicitPatterns)
            {
                if (operandIndex is null)
                {
                    malformed |= pcre;
                    continue;
                }

                patternIndexes.Add(operandIndex.Value);
            }

            if (!pcre)
            {
                continue;
            }

            foreach (var index in patternIndexes)
            {
                if (arguments[index].IsInertSingleQuoted)
                {
                    spans.Add((arguments[index].Start, arguments[index].End));
                }
            }
        }

        if (spans.Count == 0)
        {
            return command;
        }

        var builder = new StringBuilder(command);
        foreach (var (start, end) in spans.OrderByDescending(span => span.Start))
        {
            builder.Remove(start, end - start);
            builder.Insert(start, new string(' ', end - start));
        }

        return builder.ToString();
    }

    private static IEnumerable<ShellSegment> SplitTopLevelSegments(string command)
    {
        var start = 0;
        char? quote = null;
        var escaped = false;
        for (var index = 0; index < command.Length; index++)
        {
            var character = command[index];
            if (escaped)
            {
                escaped = false;
                continue;
            }

            if (character == '\\' && quote != '\'')
            {
                escaped = true;
                continue;
            }

            if (quote is not null)
            {
                if (character == quote)
                {
                    quote = null;
                }

                continue;
            }

            if (character is '\'' or '"')
            {
                quote = character;
                continue;
            }

            if (character is not (';' or '&' or '|' or '\n' or '(' or '{'))
            {
                continue;
            }

            if (start < index)
            {
                yield return new ShellSegment(command[start..index], start);
            }

            if (character is '&' or '|'
                && index + 1 < command.Length
                && command[index + 1] == character)
            {
                index++;
            }

            start = index + 1;
        }

        if (start < command.Length)
        {
            yield return new ShellSegment(command[start..], start);
        }
    }

    private static IReadOnlyList<ShellToken>? Tokenize(string segment, int baseOffset)
    {
        var tokens = new List<ShellToken>();
        for (var index = 0; index < segment.Length;)
        {
            while (index < segment.Length
                   && (char.IsWhiteSpace(segment[index]) || segment[index] is ')' or '}'))
            {
                index++;
            }

            if (index >= segment.Length)
            {
                break;
            }

            var tokenStart = index;
            if (segment[index] is '<' or '>')
            {
                var punctuation = segment[index].ToString();
                if (index + 1 < segment.Length && segment[index + 1] == segment[index])
                {
                    punctuation += segment[index];
                    index++;
                }

                index++;
                tokens.Add(new ShellToken(
                    punctuation,
                    baseOffset + tokenStart,
                    baseOffset + index,
                    false));
                continue;
            }

            var value = new StringBuilder();
            char? quote = null;
            while (index < segment.Length)
            {
                var character = segment[index];
                if (quote is not null)
                {
                    if (character == quote)
                    {
                        quote = null;
                        index++;
                    }
                    else if (character == '\\' && quote == '"' && index + 1 < segment.Length)
                    {
                        value.Append(segment[index + 1]);
                        index += 2;
                    }
                    else
                    {
                        value.Append(character);
                        index++;
                    }

                    continue;
                }

                if (character is '\'' or '"')
                {
                    quote = character;
                    index++;
                    continue;
                }

                if (character == '\\')
                {
                    if (index + 1 >= segment.Length)
                    {
                        return null;
                    }

                    value.Append(segment[index + 1]);
                    index += 2;
                    continue;
                }

                if (char.IsWhiteSpace(character) || character is '<' or '>' or ')' or '}')
                {
                    break;
                }

                value.Append(character);
                index++;
            }

            if (quote is not null)
            {
                return null;
            }

            var raw = segment[tokenStart..index];
            var inertSingleQuoted =
                (raw.Length >= 2 && raw[0] == '\'' && raw[^1] == '\'')
                || (raw.Contains("='", StringComparison.Ordinal) && raw.EndsWith('\''));
            tokens.Add(new ShellToken(
                value.ToString(),
                baseOffset + tokenStart,
                baseOffset + index,
                inertSingleQuoted));
        }

        return tokens;
    }

    private static int FindExecutableIndex(IReadOnlyList<ShellToken> tokens)
    {
        var index = 0;
        while (index < tokens.Count)
        {
            var token = tokens[index].Value;
            var lower = FileName(token);
            if (EnvironmentAssignmentPattern.IsMatch(token))
            {
                index++;
                continue;
            }

            if (lower == "sudo")
            {
                index++;
                while (index < tokens.Count && tokens[index].Value.StartsWith("-", StringComparison.Ordinal))
                {
                    var (option, attached) = SplitOption(tokens[index].Value);
                    index++;
                    if (attached is null && SudoOptionsWithArgument.Contains(option) && index < tokens.Count)
                    {
                        index++;
                    }
                }

                continue;
            }

            if (lower == "env")
            {
                index++;
                while (index < tokens.Count
                       && (tokens[index].Value.StartsWith("-", StringComparison.Ordinal)
                           || EnvironmentAssignmentPattern.IsMatch(tokens[index].Value)))
                {
                    index++;
                }

                continue;
            }

            if (Wrappers.Contains(lower))
            {
                index++;
                while (index < tokens.Count && tokens[index].Value.StartsWith("-", StringComparison.Ordinal))
                {
                    index++;
                }

                continue;
            }

            return index;
        }

        return -1;
    }

    private static string? InterpreterFamily(string executable)
    {
        if (Regex.IsMatch(executable, "^py(?:\\.exe)?$|^python[23]?(?:\\.\\d+)*(?:\\.exe)?$", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
        {
            return "python";
        }

        if (Regex.IsMatch(executable, "^node(?:js)?(?:\\.exe)?$", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
        {
            return "node";
        }

        if (Regex.IsMatch(executable, "^perl[0-9]*(?:\\.\\d+)*(?:\\.exe)?$", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
        {
            return "perl";
        }

        if (Regex.IsMatch(executable, "^ruby[0-9.]*(?:\\.exe)?$", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
        {
            return "ruby";
        }

        if (Regex.IsMatch(executable, "^php(?:\\.exe)?$", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
        {
            return "php";
        }

        return Regex.IsMatch(executable, "^(?:powershell|pwsh)(?:\\.exe)?$", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1))
            ? "powershell"
            : null;
    }

    private static string? FindInterpreterExecFlag(
        string family,
        IReadOnlyList<ShellToken> arguments)
    {
        var skipValue = false;
        foreach (var argument in arguments)
        {
            var token = argument.Value;
            if (skipValue)
            {
                skipValue = false;
                continue;
            }

            if (token == "--")
            {
                break;
            }

            if (family != "powershell" && !token.StartsWith("-", StringComparison.Ordinal))
            {
                break;
            }

            var (option, attached) = SplitOption(token);
            var comparable = family == "powershell" ? option.ToLowerInvariant() : option;
            if (InterpreterExecFlags[family].Contains(comparable))
            {
                return comparable;
            }

            var optionsWithArgument = InterpreterOptionsWithArgument[family];
            var hasAttachedOptionValue = optionsWithArgument.Any(shortOption =>
                shortOption.StartsWith("-", StringComparison.Ordinal)
                && !shortOption.StartsWith("--", StringComparison.Ordinal)
                && option.StartsWith(shortOption, StringComparison.Ordinal)
                && option.Length > shortOption.Length);
            if (family != "powershell"
                && !option.StartsWith("--", StringComparison.Ordinal)
                && option.Length > 2
                && !hasAttachedOptionValue)
            {
                foreach (var character in option.AsSpan(1))
                {
                    var shortOption = "-" + character;
                    if (InterpreterExecFlags[family].Contains(shortOption))
                    {
                        return shortOption;
                    }
                }
            }

            if (optionsWithArgument.Contains(comparable) && attached is null)
            {
                skipValue = true;
            }
        }

        return null;
    }

    private static (bool Found, string? Payload) FindBashExecPayload(
        IReadOnlyList<ShellToken> arguments)
    {
        for (var index = 0; index < arguments.Count;)
        {
            var token = arguments[index].Value;
            if (token == "--" || token.Length == 0 || token[0] is not ('-' or '+'))
            {
                break;
            }

            if (BashOptionsWithArgument.Contains(token))
            {
                index += 2;
                continue;
            }

            if (token.StartsWith("--", StringComparison.Ordinal))
            {
                index++;
                continue;
            }

            var characters = token.AsSpan(1);
            if (characters.IsEmpty || ContainsInvalidBashOptionCharacter(characters))
            {
                index++;
                continue;
            }

            var consumesArgument = characters.Contains('O') || characters.Contains('o');
            if (!characters.Contains('c'))
            {
                index += 1 + (consumesArgument ? 1 : 0);
                continue;
            }

            var payloadIndex = index + 1 + (consumesArgument ? 1 : 0);
            return (true, payloadIndex < arguments.Count ? arguments[payloadIndex].Value : null);
        }

        return (false, null);
    }

    private static (string Option, string Payload)? FindReadToolExecution(
        string tool,
        IReadOnlyList<ShellToken> arguments)
    {
        for (var index = 0; index < arguments.Count;)
        {
            var token = arguments[index].Value;
            if (token == "--")
            {
                break;
            }

            var (option, payload) = SplitOption(token);
            string? matched = ReadToolExecFlags[tool].Contains(option) ? option : null;
            if (tool == "man"
                && token.Length > 2
                && (token.StartsWith("-P", StringComparison.Ordinal)
                    || token.StartsWith("-H", StringComparison.Ordinal)))
            {
                matched = token[..2];
                payload = token[2..];
            }

            if (matched is not null)
            {
                if (payload is null && index + 1 < arguments.Count)
                {
                    payload = arguments[index + 1].Value;
                }

                if (!string.IsNullOrEmpty(payload))
                {
                    return (matched, payload);
                }

                index++;
                continue;
            }

            if (ReadToolLongOptionsWithArgument[tool].Contains(option) && payload is null)
            {
                index += 2;
                continue;
            }

            if (token.StartsWith("-", StringComparison.Ordinal)
                && !token.StartsWith("--", StringComparison.Ordinal)
                && token.Length > 1)
            {
                var consumed = false;
                for (var shortIndex = 1; shortIndex < token.Length; shortIndex++)
                {
                    if (!ReadToolShortOptionsWithArgument[tool].Contains(token[shortIndex]))
                    {
                        continue;
                    }

                    index += shortIndex == token.Length - 1 ? 2 : 1;
                    consumed = true;
                    break;
                }

                if (consumed)
                {
                    continue;
                }
            }

            index++;
        }

        return null;
    }

    private static bool LooksProgramBearing(string segment)
    {
        try
        {
            return ProgramBearingPattern.IsMatch(segment);
        }
        catch (RegexMatchTimeoutException)
        {
            return true;
        }
    }

    private static bool ContainsInvalidBashOptionCharacter(ReadOnlySpan<char> characters)
    {
        foreach (var character in characters)
        {
            if (!BashShortOptionLetters.Contains(character))
            {
                return true;
            }
        }

        return false;
    }

    private static (string Option, string? Attached) SplitOption(string token)
    {
        var separator = token.IndexOf('=');
        return separator < 0
            ? (token, null)
            : (token[..separator], token[(separator + 1)..]);
    }

    private static string FileName(string executable)
    {
        var normalized = executable.Replace('\\', '/');
        var separator = normalized.LastIndexOf('/');
        return (separator < 0 ? normalized : normalized[(separator + 1)..]).ToLowerInvariant();
    }

    private static HashSet<string> Set(params string[] values) =>
        new(values, StringComparer.Ordinal);

    private static HashSet<char> SetChars(string values) => [.. values];

    private sealed record ShellSegment(string Text, int Offset);

    private sealed record ShellToken(
        string Value,
        int Start,
        int End,
        bool IsInertSingleQuoted);
}

internal sealed record ExecutionFinding(string Description, string? Payload = null);
