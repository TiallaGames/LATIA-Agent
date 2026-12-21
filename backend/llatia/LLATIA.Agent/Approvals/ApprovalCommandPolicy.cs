
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace LLATIA.Agent.Approvals;

public sealed record CommandRisk(bool IsMatch, string? Key = null, string? Description = null)
{
    public static CommandRisk None { get; } = new(false);
}

public static class ApprovalCommandPolicy
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);
    private const RegexOptions DetectionOptions =
        RegexOptions.IgnoreCase
        | RegexOptions.Singleline
        | RegexOptions.CultureInvariant
        | RegexOptions.Compiled;

    private const string CommandPosition =
        "(?:^|[\\n`]|\\$\\()\\s*"
        + "(?:sudo\\s+(?:-[^\\s]+\\s+)*)?"
        + "(?:env\\s+(?:\\w+=\\S*\\s+)*)?"
        + "(?:(?:exec|nohup|setsid|time)\\s+)*\\s*";

    private const string HardlineSystemDirectories =
        "/home|/home/\\*|/root|/root/\\*|/etc|/etc/\\*|/usr|/usr/\\*|"
        + "/var|/var/\\*|/bin|/bin/\\*|/sbin|/sbin/\\*|/boot|/boot/\\*|/lib|/lib/\\*";

    private const string SshSensitivePath =
        "(?:~|\\$home|\\$\\{home\\})/\\.ssh(?:/|$)";
    private const string AgentEnvPath =
        "(?:~/\\.hermes/|(?:\\$home|\\$\\{home\\})/\\.hermes/|"
        + "(?:\\$hermes_home|\\$\\{hermes_home\\})/)\\.env\\b";
    private const string AgentConfigPath =
        "(?:~/\\.hermes/|(?:\\$home|\\$\\{home\\})/\\.hermes/|"
        + "(?:\\$hermes_home|\\$\\{hermes_home\\})/)config\\.yaml\\b";
    private const string ProjectEnvPath =
        "(?:(?:/|\\.{1,2}/)?(?:[^\\s/\"'`]+/)*\\.env(?:\\.[^/\\s\"'`]+)*)";
    private const string ProjectConfigPath =
        "(?:(?:/|\\.{1,2}/)?(?:[^\\s/\"'`]+/)*config\\.yaml)";
    private const string ShellRcFiles =
        "(?:~|\\$home|\\$\\{home\\})/\\.(?:bashrc|zshrc|profile|bash_profile|zprofile)\\b";
    private const string CredentialFiles =
        "(?:~|\\$home|\\$\\{home\\})/\\.(?:netrc|pgpass|npmrc|pypirc)\\b";
    private const string SystemConfigPath =
        "(?:/etc/|/private/(?:etc|var|tmp|home)/)";
    private const string CommandTail = "(?:\\s*(?:&&|\\|\\||;).*)?$";
    private const string WriteTargetBoundary = "(?=[\\s;&|<>\"']|$)";

    private static readonly string SensitiveWriteTarget =
        "(?:" + SystemConfigPath + "|/dev/sd|" + SshSensitivePath + "|"
        + AgentEnvPath + "|" + AgentConfigPath + "|" + ShellRcFiles + "|"
        + CredentialFiles + ")";
    private static readonly string UserSensitiveWriteTarget =
        "(?:" + SshSensitivePath + "|" + ShellRcFiles + "|" + CredentialFiles + ")";
    private static readonly string ProjectSensitiveWriteTarget =
        "(?:" + ProjectEnvPath + "|" + ProjectConfigPath + ")";

    private static readonly Regex AnsiEscapePattern = new(
        "(?:\\x1B\\[[0-?]*[ -/]*[@-~]|\\x1B\\][^\\a]*(?:\\a|\\x1B\\\\)|\\x1B[@-_])",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        RegexTimeout);
    private static readonly Regex LineContinuationPattern = new(
        "\\\\\\r?\\n",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        RegexTimeout);
    private static readonly Regex ShellEscapePattern = new(
        "\\\\([^\\n])",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        RegexTimeout);
    private static readonly Regex EmptyQuotePattern = new(
        "''|\"\"",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        RegexTimeout);
    private static readonly Regex IfsPattern = new(
        "\\$\\{IFS\\b[^}]*\\}|\\$IFS\\b",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        RegexTimeout);
    private static readonly Regex SudoStdinPattern = Compile(
        "(?:^|[;&|`\\n]|&&|\\|\\||\\$\\()\\s*sudo\\s+-S\\b");
    private static readonly Regex AllowlistShellOperatorPattern = new(
        "(?:\\n|&&|\\|\\||[;&|<>`]|\\$\\()",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly IReadOnlyList<PatternEntry> HardlinePatterns =
        BuildHardlinePatterns();
    private static readonly IReadOnlyList<PatternEntry> DangerousPatterns =
        BuildDangerousPatterns();

    private static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> ApprovalKeyAliasMap =
        BuildApprovalKeyAliasMap();

    public static CommandRisk DetectHardline(string command)
    {
        ArgumentNullException.ThrowIfNull(command);
        var analysis = AnalyzeCommand(command);
        if (analysis.ParserLimitExceeded)
        {
            return ParserLimitRisk();
        }

        if (analysis.MalformedGrep)
        {
            return new CommandRisk(
                true,
                ApprovalExecutionParser.MalformedExecutionDescription,
                ApprovalExecutionParser.MalformedExecutionDescription);
        }

        foreach (var variant in analysis.Variants)
        {
            foreach (var entry in HardlinePatterns)
            {
                try
                {
                    if (entry.Pattern.IsMatch(variant))
                    {
                        return new CommandRisk(true, entry.Description, entry.Description);
                    }
                }
                catch (RegexMatchTimeoutException)
                {
                    return new CommandRisk(
                        true,
                        "command safety evaluation timeout",
                        "command safety evaluation timeout");
                }
            }
        }

        return CommandRisk.None;
    }

    public static CommandRisk DetectDangerous(string command)
    {
        ArgumentNullException.ThrowIfNull(command);
        var analysis = AnalyzeCommand(command);
        if (analysis.ParserLimitExceeded)
        {
            return ParserLimitRisk();
        }

        foreach (var variant in analysis.Variants)
        {
            foreach (var entry in DangerousPatterns)
            {
                try
                {
                    if (entry.Pattern.IsMatch(variant))
                    {
                        return new CommandRisk(true, entry.Description, entry.Description);
                    }
                }
                catch (RegexMatchTimeoutException)
                {
                    return new CommandRisk(
                        true,
                        "command safety evaluation timeout",
                        "command safety evaluation timeout");
                }
            }
        }

        var execution = analysis.ExecutionFindings.FirstOrDefault();
        if (execution is not null)
        {
            return new CommandRisk(true, execution.Description, execution.Description);
        }

        return CommandRisk.None;
    }

    internal static IReadOnlySet<string> ApprovalKeyAliases(string approvalKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(approvalKey);
        return ApprovalKeyAliasMap.TryGetValue(approvalKey, out var aliases)
            ? aliases
            : new HashSet<string>([approvalKey], StringComparer.Ordinal);
    }

    public static bool IsSudoStdinGuess(string command, bool sudoPasswordConfigured)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (sudoPasswordConfigured)
        {
            return false;
        }

        try
        {
            return DetectionVariants(command).Any(variant => SudoStdinPattern.IsMatch(variant));
        }
        catch (RegexMatchTimeoutException)
        {
            return true;
        }
    }

    public static string? MatchUserDeny(
        string command,
        IEnumerable<string> denyPatterns)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(denyPatterns);
        var patterns = denyPatterns
            .Where(pattern => !string.IsNullOrWhiteSpace(pattern))
            .Select(pattern => pattern.Trim())
            .ToArray();

        foreach (var variant in DetectionVariants(command))
        {
            var candidate = variant.Trim();
            foreach (var pattern in patterns)
            {
                if (GlobMatches(pattern, candidate, ignoreCase: true, failClosedOnTimeout: true))
                {
                    return pattern;
                }
            }
        }

        return null;
    }

    public static bool MatchesCommandAllowlist(
        string command,
        IEnumerable<string> allowlist)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(allowlist);
        var candidate = command.Trim();
        if (candidate.Length == 0 || AllowlistShellOperatorPattern.IsMatch(candidate))
        {
            return false;
        }

        foreach (var rawPattern in allowlist)
        {
            var pattern = rawPattern?.Trim();
            if (string.IsNullOrEmpty(pattern))
            {
                continue;
            }

            if (string.Equals(candidate, pattern, StringComparison.Ordinal))
            {
                return true;
            }

            if (pattern.IndexOfAny(['*', '?', '[']) >= 0
                && GlobMatches(pattern, candidate, ignoreCase: false, failClosedOnTimeout: false))
            {
                return true;
            }
        }

        return false;
    }

    public static bool ShouldSkipHostGuards(string environmentType, bool hasHostAccess)
    {
        var normalized = (environmentType ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized == "docker")
        {
            return !hasHostAccess;
        }

        return normalized is "singularity" or "modal" or "daytona";
    }

    internal static string NormalizeForDetection(string command)
    {
        var normalized = AnsiEscapePattern.Replace(command, string.Empty)
            .Replace("\0", string.Empty, StringComparison.Ordinal)
            .Normalize(NormalizationForm.FormKC);
        normalized = LineContinuationPattern.Replace(normalized, string.Empty);
        normalized = ShellEscapePattern.Replace(normalized, "$1");
        normalized = EmptyQuotePattern.Replace(normalized, string.Empty);
        return IfsPattern.Replace(normalized, " ");
    }

    private static IEnumerable<string> DetectionVariants(string command)
    {
        var normalized = NormalizeForDetection(command);
        yield return normalized;
        var marked = MarkCommandStarts(normalized);
        if (!string.Equals(marked, normalized, StringComparison.Ordinal))
        {
            yield return marked;
        }
    }

    private static CommandAnalysis AnalyzeCommand(string command)
    {
        if (ApprovalExecutionParser.ExceedsLimits(command))
        {
            return CommandAnalysis.ParserLimit;
        }

        var normalized = NormalizeForDetection(command);
        var grepSafe = ApprovalExecutionParser.CreateGrepSafeVariant(
            normalized,
            out var malformedGrep);
        var variants = new List<string>();
        var variantSet = new HashSet<string>(StringComparer.Ordinal);
        var findings = new List<ExecutionFinding>();
        AddVariant(grepSafe, variants, variantSet);
        AddVariant(MarkCommandStarts(grepSafe), variants, variantSet);

        var pending = new Queue<(string Command, int Depth)>();
        var parsed = new HashSet<string>(StringComparer.Ordinal) { normalized };
        pending.Enqueue((normalized, 0));
        var expandedCharacters = normalized.Length;
        while (pending.Count > 0)
        {
            var (candidate, depth) = pending.Dequeue();
            foreach (var finding in ApprovalExecutionParser.FindExecutionMechanisms(candidate))
            {
                findings.Add(finding);
                if (string.IsNullOrWhiteSpace(finding.Payload))
                {
                    continue;
                }

                var payload = finding.Payload!;
                expandedCharacters += payload.Length;
                if (depth >= 8
                    || expandedCharacters > 128_000
                    || ApprovalExecutionParser.ExceedsLimits(payload))
                {
                    return new CommandAnalysis(
                        variants,
                        findings,
                        ParserLimitExceeded: true,
                        malformedGrep);
                }

                var payloadSafe = ApprovalExecutionParser.CreateGrepSafeVariant(
                    payload,
                    out var malformedPayloadGrep);
                malformedGrep |= malformedPayloadGrep;
                AddVariant(payloadSafe, variants, variantSet);
                AddVariant(MarkCommandStarts(payloadSafe), variants, variantSet);
                if (parsed.Add(payload))
                {
                    pending.Enqueue((payload, depth + 1));
                }
            }
        }

        return new CommandAnalysis(
            variants,
            findings,
            ParserLimitExceeded: false,
            malformedGrep);
    }

    private static void AddVariant(
        string variant,
        ICollection<string> variants,
        ISet<string> seen)
    {
        if (seen.Add(variant))
        {
            variants.Add(variant);
        }
    }

    private static CommandRisk ParserLimitRisk() => new(
        true,
        ApprovalExecutionParser.ParserLimitDescription,
        ApprovalExecutionParser.ParserLimitDescription);

    private static string MarkCommandStarts(string command)
    {
        var starts = new HashSet<int>();
        char? quote = null;
        for (var index = 0; index < command.Length; index++)
        {
            var character = command[index];
            if (quote == '\'')
            {
                if (character == '\'')
                {
                    quote = null;
                }

                continue;
            }

            if (quote == '"')
            {
                if (character == '\\' && index + 1 < command.Length)
                {
                    index++;
                    continue;
                }

                if (character == '"')
                {
                    quote = null;
                    continue;
                }

                if (character == '$' && index + 1 < command.Length && command[index + 1] == '(')
                {
                    AddStart(command, starts, index + 2);
                    index++;
                }

                continue;
            }

            if (character is '\'' or '"')
            {
                quote = character;
                continue;
            }

            if (character == '\\' && index + 1 < command.Length)
            {
                index++;
                continue;
            }

            if (character == '$' && index + 1 < command.Length && command[index + 1] == '(')
            {
                AddStart(command, starts, index + 2);
                index++;
                continue;
            }

            if (character is '(' or '{' or ';' or '\n')
            {
                AddStart(command, starts, index + 1);
                continue;
            }

            if (character is '&' or '|')
            {
                var next = index + 1 < command.Length && command[index + 1] == character
                    ? index + 2
                    : index + 1;
                AddStart(command, starts, next);
                if (next == index + 2)
                {
                    index++;
                }
            }
        }

        if (starts.Count == 0)
        {
            return command;
        }

        var builder = new StringBuilder(command);
        foreach (var start in starts.Where(start => start > 0).OrderDescending())
        {
            builder.Insert(start, '\n');
        }

        return builder.ToString();
    }

    private static void AddStart(string command, ISet<int> starts, int offset)
    {
        while (offset < command.Length && char.IsWhiteSpace(command[offset]))
        {
            offset++;
        }

        if (offset < command.Length)
        {
            starts.Add(offset);
        }
    }

    private static IReadOnlyList<PatternEntry> BuildHardlinePatterns()
    {
        var rmPrefix = CommandPosition + "rm\\s+(-[^\\s]*\\s+)*";
        return
        [
            Entry(
                rmPrefix + HardlineRmPath("/(?:(?:\\.\\.?)?/)*(?:\\.\\.?)?\\**|/ \\*"),
                "recursive delete of root filesystem"),
            Entry(
                rmPrefix + HardlineRmPath(HardlineSystemDirectories),
                "recursive delete of system directory"),
            Entry(
                rmPrefix + HardlineRmPath("(?:~|\\$\\{?HOME\\}?)(?:/?|/\\*)?"),
                "recursive delete of home directory"),
            Entry("\\bmkfs(\\.[a-z0-9]+)?\\b", "format filesystem (mkfs)"),
            Entry(
                "\\bdd\\b[^\\n]*\\bof=/dev/(sd|nvme|hd|mmcblk|vd|xvd)[a-z0-9]*",
                "dd to raw block device"),
            Entry(
                ">\\s*/dev/(sd|nvme|hd|mmcblk|vd|xvd)[a-z0-9]*\\b",
                "redirect to raw block device"),
            Entry(":\\(\\)\\s*\\{\\s*:\\s*\\|\\s*:\\s*&\\s*\\}\\s*;\\s*:", "fork bomb"),
            Entry("\\bkill\\s+(-[^\\s]+\\s+)*-1\\b", "kill all processes"),
            Entry(CommandPosition + "(shutdown|reboot|halt|poweroff)\\b", "system shutdown/reboot"),
            Entry(CommandPosition + "init\\s+[06]\\b", "init 0/6 (shutdown/reboot)"),
            Entry(
                CommandPosition + "systemctl\\s+(poweroff|reboot|halt|kexec)\\b",
                "systemctl poweroff/reboot"),
            Entry(CommandPosition + "telinit\\s+[06]\\b", "telinit 0/6 (shutdown/reboot)"),
        ];
    }

    private static IReadOnlyList<PatternEntry> BuildDangerousPatterns()
    {
        return
        [
            Entry("\\brm\\s+(-[^\\s]*\\s+)*/", "delete in root path"),
            Entry("\\brm\\s+-[^\\s]*r", "recursive delete"),
            Entry("\\brm\\s+--recursive\\b", "recursive delete (long flag)"),
            Entry(
                "\\brm\\s+(?!--(?:\\s|$))(?:(?!\\s--(?:\\s|$))[^\\n\"';|&])*\\s"
                + "(?:-[a-z]*r[a-z]*\\b|--recursive\\b)",
                "recursive delete (flags after operands)"),
            Entry("\\bcmd(?:\\.exe)?\\s+/(?:c|k)\\s+.*\\b(?:del|erase|rd|rmdir)\\b", "Windows cmd destructive delete"),
            Entry("\\b(?:powershell|pwsh)(?:\\.exe)?\\b(?:\\s+-\\S+)*\\s+(?:-(?:command|c)\\s+)?[\"']?(?:remove-item|rmdir|erase|del|rd|ri|rm)\\b", "Windows PowerShell destructive delete"),
            Entry("\\b(?:powershell|pwsh)(?:\\.exe)?\\b.*\\s-(?:encodedcommand|enc|e)\\b", "PowerShell encoded command execution"),
            Entry("\\bchmod\\s+(-[^\\s]*\\s+)*(777|666|o\\+[rwx]*w|a\\+[rwx]*w)\\b", "world/other-writable permissions"),
            Entry("\\bchmod\\s+--recursive\\b.*(777|666|o\\+[rwx]*w|a\\+[rwx]*w)", "recursive world/other-writable (long flag)"),
            Entry("\\bchown\\s+(-[^\\s]*)?R\\s+root", "recursive chown to root"),
            Entry("\\bchown\\s+--recur[a-z]*\\b.*root", "recursive chown to root (long flag)"),
            Entry("\\bmkfs\\b", "format filesystem"),
            Entry("\\bdd\\s+.*if=", "disk copy"),
            Entry(">\\s*/dev/sd", "write to block device"),
            Entry("\\bDROP\\s+(TABLE|DATABASE)\\b", "SQL DROP"),
            Entry("\\bDELETE\\s+FROM\\b(?![^\\n]*\\bWHERE\\b)", "SQL DELETE without WHERE"),
            Entry("\\bTRUNCATE\\s+(TABLE)?\\s*\\w", "SQL TRUNCATE"),
            Entry(">\\s*" + SystemConfigPath, "overwrite system config"),
            Entry("\\bsystemctl\\s+(-[^\\s]+\\s+)*(stop|restart|disable|mask)\\b", "stop/restart system service"),
            Entry("\\bkill\\s+-9\\s+-1\\b", "kill all processes"),
            Entry("\\bpkill\\s+-9\\b", "force kill processes"),
            Entry("\\bkillall\\s+(-[^\\s]*\\s+)*-(9|KILL|SIGKILL)\\b", "force kill processes (killall -KILL)"),
            Entry("\\bkillall\\s+(-[^\\s]*\\s+)*-s\\s+(KILL|SIGKILL|9)\\b", "force kill processes (killall -s KILL)"),
            Entry("\\bkillall\\s+(-[^\\s]*\\s+)*-r\\b", "kill processes by regex (killall -r)"),
            Entry(":\\(\\)\\s*\\{\\s*:\\s*\\|\\s*:\\s*&\\s*\\}\\s*;\\s*:", "fork bomb"),
            Entry("\\b(curl|wget)\\b.*\\|\\s*(?:[/\\w]*/)?(?:ba)?sh(?:\\s|$|-c)", "pipe remote content to shell"),
            Entry("\\b(bash|sh|zsh|ksh)\\s+<\\s*<?\\s*\\(\\s*(curl|wget)\\b", "execute remote script via process substitution"),
            Entry("(?:\\beval\\b|\\bsource\\b|\\.)\\s*(?:\\$\\(\\s*|`\\s*)(?:curl|wget)\\b", "execute remote content via command substitution"),
            Entry("\\b(base64|base32|base16)\\s+(?:-[dD]|--decode)\\b.*\\|\\s*\\b(bash|sh|zsh|ksh|dash)\\b", "pipe decoded content to shell (possible command obfuscation)"),
            Entry("\\bxxd\\s+-r\\b.*\\|\\s*\\b(bash|sh|zsh|ksh|dash)\\b", "pipe xxd-decoded content to shell (possible command obfuscation)"),
            Entry("\\becho\\b[^|]*\\|\\s*\\btr\\b[^|]*\\|\\s*\\b(bash|sh|zsh|ksh|dash)\\b", "pipe tr-transformed output to shell (possible command obfuscation)"),
            Entry("\\bopenssl\\b.*\\b(?:base64|enc)\\b[^|]*\\s+-[dD]\\b[^|]*\\|\\s*\\b(bash|sh|zsh|ksh|dash)\\b", "pipe openssl-decoded content to shell (possible command obfuscation)"),
            Entry("\\btee\\b.*[\"']?" + SensitiveWriteTarget, "overwrite system file via tee"),
            Entry(">>?\\s*[\"']?" + SensitiveWriteTarget, "overwrite system file via redirection"),
            Entry("\\btee\\b.*[\"']?" + ProjectSensitiveWriteTarget + "[\"']?" + WriteTargetBoundary, "overwrite project env/config via tee"),
            Entry(">>?\\s*[\"']?" + ProjectSensitiveWriteTarget + "[\"']?" + WriteTargetBoundary, "overwrite project env/config via redirection"),
            Entry("\\bxargs\\s+.*\\brm\\b", "xargs with rm"),
            Entry("\\bfind\\b.*-exec(?:dir)?\\s+(/\\S*/)?rm\\b", "find -exec/-execdir rm"),
            Entry("\\bfind\\b.*-delete\\b", "find -delete"),
            Entry("\\bhermes\\s+(?:-{1,2}\\S+(?:\\s+\\S+)?\\s+)*gateway\\s+(stop|restart)\\b", "stop/restart hermes gateway (kills running agents)"),
            Entry("\\bhermes\\s+update\\b", "hermes update (restarts gateway, kills running agents)"),
            Entry(
                "\\bdocker\\s+(?:-{1,2}\\S+(?:[=\\s]\\S+)?\\s+)*(?:-h|--host)[=\\s]+\\S+",
                "docker with remote daemon redirect (-H/--host)"),
            Entry(
                "\\bdocker\\s+(?:-{1,2}\\S+(?:[=\\s]\\S+)?\\s+)*(?:-c|--context)[=\\s]+\\S+",
                "docker with daemon redirect (--context: alternate daemon)"),
            Entry(
                "\\bdocker\\s+context\\s+use\\b",
                "docker context use (switches default daemon for future commands)"),
            Entry(
                "\\bpodman\\s+(?:-{1,2}\\S+(?:[=\\s]\\S+)?\\s+)*(?:--url|--connection|--identity)[=\\s]+\\S+",
                "podman with remote daemon redirect (--url/--connection/--identity)"),
            Entry(
                "\\bpodman\\s+(?:-{1,2}\\S+(?:[=\\s]\\S+)?\\s+)*(?:-r\\b|--remote\\b)",
                "podman remote mode (-r/--remote: remote daemon)"),
            Entry(
                "\\b(?:docker_host|docker_context|container_host|container_connection)=\\S+",
                "docker/podman daemon redirect via environment"),
            Entry(
                "\\bdocker(?:-compose|\\s+compose)\\s+(?:-{1,2}\\S+(?:[=\\s]\\S+)?\\s+)*(restart|stop|kill|down)\\b",
                "docker compose restart/stop/kill/down (container lifecycle)"),
            Entry(
                "\\bdocker\\s+(?:-{1,2}\\S+(?:[=\\s]\\S+)?\\s+)*(restart|stop|kill)\\b",
                "docker restart/stop/kill (container lifecycle)"),
            Entry("gateway\\s+run\\b.*(&\\s*$|&\\s*;|\\bdisown\\b|\\bsetsid\\b)", "start gateway outside systemd (use 'systemctl --user restart hermes-gateway')"),
            Entry("\\bnohup\\b.*gateway\\s+run\\b", "start gateway outside systemd (use 'systemctl --user restart hermes-gateway')"),
            Entry("\\b(pkill|killall)\\b.*\\b(hermes|gateway|cli\\.py)\\b", "kill hermes/gateway process (self-termination)"),
            Entry("\\bkill\\b.*\\$\\(\\s*(pgrep|pidof)\\b", "kill process via pgrep/pidof expansion (self-termination)"),
            Entry("\\bkill\\b.*`\\s*(pgrep|pidof)\\b", "kill process via backtick pgrep/pidof expansion (self-termination)"),
            Entry("\\blaunchctl\\s+(stop|kickstart|bootout|unload|kill|disable|remove)\\b.*\\b(hermes|ai\\.hermes)\\b", "stop/restart hermes launchd service (kills running agents)"),
            Entry("\\b(cp|mv|install)\\b.*\\s" + SystemConfigPath, "copy/move file into system config path"),
            Entry("\\b(cp|mv|install)\\b.*\\s[\"']?" + ProjectSensitiveWriteTarget + "[\"']?" + CommandTail, "overwrite project env/config file"),
            Entry("\\b(cp|mv|install)\\b.*\\s[\"']?" + SensitiveWriteTarget + "[^\\s\"']*[\"']?" + CommandTail, "copy/move file into sensitive credential/SSH/shell-rc path"),
            Entry("\\bsed\\s+-[^\\s]*i.*(?:" + UserSensitiveWriteTarget + ")[^\\s\"']*", "in-place edit of sensitive credential/SSH/shell-rc path"),
            Entry("\\bsed\\s+--in-place\\b.*(?:" + UserSensitiveWriteTarget + ")[^\\s\"']*", "in-place edit of sensitive credential/SSH/shell-rc path (long flag)"),
            Entry("\\b(?:perl|ruby)\\b.*(?:^|\\s)-[^\\s]*i\\b.*(?:" + UserSensitiveWriteTarget + ")[^\\s\"']*", "in-place edit of sensitive credential/SSH/shell-rc path (perl/ruby)"),
            Entry("\\bsed\\s+-[^\\s]*i.*\\s" + SystemConfigPath, "in-place edit of system config"),
            Entry("\\bsed\\s+--in-place\\b.*\\s" + SystemConfigPath, "in-place edit of system config (long flag)"),
            Entry("\\bsed\\s+-[^\\s]*i.*(?:" + AgentConfigPath + "|" + AgentEnvPath + ")", "in-place edit of agent configuration or credentials"),
            Entry("\\bsed\\s+--in-place\\b.*(?:" + AgentConfigPath + "|" + AgentEnvPath + ")", "in-place edit of agent configuration or credentials (long flag)"),
            Entry("\\b(?:perl|ruby)\\b.*(?:^|\\s)-[^\\s]*i\\b.*(?:" + AgentConfigPath + "|" + AgentEnvPath + ")", "in-place edit of agent configuration or credentials (perl/ruby)"),
            Entry("\\b(bash|sh|zsh|ksh)\\s+<<", "shell execution via heredoc"),
            Entry("\\bgit\\s+reset\\s+--h(?:a(?:r(?:d)?)?)?\\b", "git reset --hard (destroys uncommitted changes)"),
            Entry("\\bgit\\s+push\\b.*--forc[a-z]*\\b", "git force push (rewrites remote history)"),
            Entry("\\bgit\\s+push\\b.*-f\\b", "git force push short flag (rewrites remote history)"),
            Entry("\\bgit\\s+clean\\s+-[^\\s]*f", "git clean with force (deletes untracked files)"),
            Entry("\\bgit\\s+branch\\s+-D\\b", "git branch force delete"),
            Entry("\\bgit\\s+branch\\b[^;|&\\n]*?(?:-d\\b|--delete\\b)[^;|&\\n]*?(?:-f\\b|--force\\b)", "git branch force delete (long flags)"),
            Entry("\\bgit\\s+branch\\b[^;|&\\n]*?(?:-f\\b|--force\\b)[^;|&\\n]*?(?:-d\\b|--delete\\b)", "git branch force delete (long flags, force-first)"),
            Entry("\\bchmod\\s+\\+x\\b.*[;&|]+\\s*\\./", "chmod +x followed by immediate execution"),
            Entry("\\bsudo\\b[^;|&\\n]*?\\s+(?:-s\\b|--st[a-z]*\\b|-a\\b|--a[a-z]*\\b)", "sudo with privilege flag (stdin/askpass/shell/list)"),
            Entry("\\bsudo\\b[^;|&\\n]*?\\s+-[a-z]*[sa][a-z]*\\b", "sudo with combined-flag privilege escalation"),
        ];
    }

    private static string HardlineRmPath(string pathAlternative)
    {
        return "(?:[\"'](?:" + pathAlternative + ")[\"']|(?:"
            + pathAlternative + ")(?:\\s|$|[)`;|&]))";
    }

    private static IReadOnlyDictionary<string, IReadOnlySet<string>> BuildApprovalKeyAliasMap()
    {
        var aliases = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
        AddAliases(
            aliases,
            "script execution via -e/-c flag",
            "(python[23]?|perl|ruby|node)\\s+-[ec]\\s+");
        AddAliases(
            aliases,
            "script execution via heredoc",
            "(python[23]?|perl|ruby|node)\\s+<<");
        return aliases;
    }

    private static void AddAliases(
        IDictionary<string, IReadOnlySet<string>> destination,
        string canonical,
        string legacy)
    {
        var values = new HashSet<string>([canonical, legacy], StringComparer.Ordinal);
        destination[canonical] = values;
        destination[legacy] = values;
    }

    private static PatternEntry Entry(string pattern, string description)
    {
        return new PatternEntry(Compile(pattern), description);
    }

    private static Regex Compile(string pattern)
    {
        return new Regex(pattern, DetectionOptions, RegexTimeout);
    }

    private static bool GlobMatches(
        string pattern,
        string candidate,
        bool ignoreCase,
        bool failClosedOnTimeout)
    {
        try
        {
            var options = RegexOptions.Singleline | RegexOptions.CultureInvariant;
            if (ignoreCase)
            {
                options |= RegexOptions.IgnoreCase;
            }

            return new Regex(
                GlobToRegex(pattern),
                options,
                RegexTimeout).IsMatch(candidate);
        }
        catch (RegexMatchTimeoutException)
        {
            return failClosedOnTimeout;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static string GlobToRegex(string glob)
    {
        var builder = new StringBuilder("\\A");
        for (var index = 0; index < glob.Length; index++)
        {
            var character = glob[index];
            switch (character)
            {
                case '*':
                    builder.Append(".*");
                    break;
                case '?':
                    builder.Append('.');
                    break;
                case '[':
                {
                    var end = glob.IndexOf(']', index + 1);
                    if (end <= index + 1)
                    {
                        builder.Append("\\[");
                        break;
                    }

                    var content = glob[(index + 1)..end];
                    builder.Append('[');
                    if (content[0] is '!' or '^')
                    {
                        builder.Append('^');
                        content = content[1..];
                    }

                    foreach (var item in content)
                    {
                        if (item is '\\' or ']')
                        {
                            builder.Append('\\');
                        }

                        builder.Append(item);
                    }

                    builder.Append(']');
                    index = end;
                    break;
                }
                default:
                    builder.Append(Regex.Escape(character.ToString(CultureInfo.InvariantCulture)));
                    break;
            }
        }

        builder.Append("\\z");
        return builder.ToString();
    }

    private sealed record PatternEntry(Regex Pattern, string Description);

    private sealed record CommandAnalysis(
        IReadOnlyList<string> Variants,
        IReadOnlyList<ExecutionFinding> ExecutionFindings,
        bool ParserLimitExceeded,
        bool MalformedGrep)
    {
        public static CommandAnalysis ParserLimit { get; } = new(
            Array.Empty<string>(),
            Array.Empty<ExecutionFinding>(),
            ParserLimitExceeded: true,
            MalformedGrep: false);
    }
}
