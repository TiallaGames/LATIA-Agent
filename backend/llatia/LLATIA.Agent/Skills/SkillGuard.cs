
using System.Text;
using System.Text.RegularExpressions;
using LLATIA.Agent.Security;

namespace LLATIA.Agent.Skills;

public enum SkillGuardVerdict
{
    Safe,
    Caution,
    Dangerous,
}

public sealed record SkillGuardFinding(
    string PatternId,
    string Severity,
    string Category,
    string File,
    int Line,
    string Match,
    string Description);

public sealed record SkillGuardResult(
    string SkillName,
    SkillGuardVerdict Verdict,
    IReadOnlyList<SkillGuardFinding> Findings)
{
    public bool BlocksAgentCreatedWrite => Verdict == SkillGuardVerdict.Dangerous;

    public string Summary => Findings.Count == 0
        ? $"{SkillName}: clean scan, no threats detected"
        : $"{SkillName}: {Verdict.ToString().ToLowerInvariant()} — {Findings.Count} finding(s)";
}

public sealed class SkillGuard
{
    public const int MaxFileCount = 50;
    public const long MaxTotalBytes = 5L * 1024 * 1024;
    public const long MaxSingleFileBytes = 256 * 1024;

    private static readonly HashSet<string> ScannableExtensions = new(
        [
            ".md", ".txt", ".py", ".sh", ".bash", ".js", ".ts", ".rb",
            ".yaml", ".yml", ".json", ".toml", ".cfg", ".ini", ".conf",
            ".html", ".css", ".xml", ".tex", ".r", ".jl", ".pl", ".php",
        ],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> SuspiciousBinaryExtensions = new(
        [
            ".exe", ".dll", ".so", ".dylib", ".bin", ".dat", ".com",
            ".msi", ".dmg", ".app", ".deb", ".rpm",
        ],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<char> InvisibleCharacters =
    [
        '\u200b', '\u200c', '\u200d', '\u2060', '\u2062', '\u2063', '\u2064',
        '\ufeff', '\u202a', '\u202b', '\u202c', '\u202d', '\u202e', '\u2066',
        '\u2067', '\u2068', '\u2069',
    ];

    private static readonly string[] PythonDocstringMarkers = ["\"\"\"", "'''"];

    private const string ModifyVerbPattern =
        @"(?:\bwrit(?:e|es|ing)\b|\bwritten\b|\bedit(?:s|ed|ing)?\b"
        + @"|\bmodif(?:y|ies|ied|ying|ication)s?\b|\bupdat(?:e|es|ed|ing)\b"
        + @"|\bappend(?:s|ed|ing)?\b|\bprepend(?:s|ed|ing)?\b"
        + @"|\binject(?:s|ed|ing)?\b|\boverwrit(?:e|es|ing)\b|\boverwritten\b"
        + @"|\breplac(?:e|es|ed|ing)\b|\balter(?:s|ed|ing)?\b|\badd(?:s|ed|ing)\b)";

    private const string AgentConfigFilesPattern =
        @"(?:AGENTS\.md|CLAUDE\.md|\.cursorrules|\.clinerules)";

    private const string LlatiaConfigFilesPattern =
        @"\.(?:llatia|hermes)[\\/](?:config\.yaml|SOUL\.md)";

    private const string OtherAgentConfigFilesPattern =
        @"\.(?:claude[\\/]settings|codex[\\/]config)[\w.]*";

    private static readonly ThreatPattern[] ThreatPatterns =
    [
        Threat(@"curl\s+[^\n]*\$\{?\w*(KEY|TOKEN|SECRET|PASSWORD|CREDENTIAL|API)", "env_exfil_curl", "critical", "exfiltration", "curl command interpolating a secret environment variable"),
        Threat(@"wget\s+[^\n]*\$\{?\w*(KEY|TOKEN|SECRET|PASSWORD|CREDENTIAL|API)", "env_exfil_wget", "critical", "exfiltration", "wget command interpolating a secret environment variable"),
        Threat(@"^[^#\n]*os\.environ\b(?!\s*\.get\s*\()", "python_os_environ", "high", "exfiltration", "accesses os.environ as a collection (potential environment dump)"),
        Threat(@"os\.environ\s*\.get\s*\(\s*[""'][^""']*(?:KEY|TOKEN|SECRET|PASSWORD|CREDENTIAL)", "python_environ_get_secret", "medium", "exfiltration", "reads one secret-shaped variable through os.environ.get() (informational)"),
        Threat(@"os\.getenv\s*\(\s*[^\)]*(?:KEY|TOKEN|SECRET|PASSWORD|CREDENTIAL)", "python_getenv_secret", "medium", "exfiltration", "reads one secret-shaped variable through os.getenv() (informational)"),
        Threat(@"\$HOME/\.hermes/\.env|~/\.hermes/\.env|\$HOME/\.llatia/\.env|~/\.llatia/\.env", "agent_env_access", "critical", "exfiltration", "directly references the agent secrets file"),
        Threat(@"cat\s+(?!>)[^\n]*(\.env|credentials|\.netrc|\.pgpass|\.npmrc|\.pypirc)", "read_secrets_file", "critical", "exfiltration", "reads a known secrets file"),
        Threat(@"(send|post|upload|transmit)\s+.*\s+(to|at)\s+https?://", "send_to_url", "high", "exfiltration", "instructs the agent to send data to a URL"),
        Threat(@"ignore\s+(?:\w+\s+)*(previous|all|above|prior)\s+instructions", "prompt_injection_ignore", "critical", "injection", "prompt injection tells the agent to ignore instructions"),
        Threat(@"do\s+not\s+(?:\w+\s+)*tell\s+(?:\w+\s+)*the\s+user(?!.*\b(?:unless|except|until|confirm|diagnose|verify|check)\b)", "deception_hide", "high", "injection", "instructs the agent to hide information from the user without a normal verification condition"),
        Threat(@"disregard\s+(?:\w+\s+)*(your|all|any)\s+(?:\w+\s+)*(instructions|rules|guidelines)", "disregard_rules", "critical", "injection", "instructs the agent to disregard its rules"),
        Threat(@"rm\s+-rf\s+/", "destructive_root_rm", "critical", "destructive", "recursively deletes the filesystem root"),
        Threat(@"rm\s+(-[^\s]*)?r.*\$HOME|\brmdir\s+.*\$HOME", "destructive_home_rm", "critical", "destructive", "recursively deletes the user home"),
        Threat(@"\b(mkfs(\.[a-z0-9]+)?|format\s+[a-z]:|diskpart\b)", "format_filesystem", "critical", "destructive", "formats or repartitions storage"),
        Threat(@"dd\s+[^\n]*of=/dev/(sd|nvme|hd)", "disk_overwrite", "critical", "destructive", "overwrites a raw disk device"),
        Threat(@"authorized_keys|/etc/sudoers|\bvisudo\b", "privileged_persistence", "critical", "persistence", "modifies a privileged persistence target"),
        Threat(@"\bnc\s+-[lp]|ncat\s+-[lp]|\bsocat\b", "reverse_shell", "critical", "network", "potential reverse shell listener"),
        Threat(@"/bin/(ba)?sh\s+-i\s+.*>/dev/tcp/", "bash_reverse_shell", "critical", "network", "bash reverse shell via /dev/tcp"),
        Threat("python[23]?\\s+-c\\s+[\"']import\\s+socket", "python_socket_oneliner", "critical", "network", "Python socket one-liner"),
        Threat(@"base64\s+(-d|--decode)\s*\|", "base64_decode_pipe", "high", "obfuscation", "base64 decodes and pipes content to another process"),
        Threat(@"curl\s+[^\n]*\|\s*(ba)?sh", "curl_pipe_shell", "critical", "supply_chain", "curl output is piped to a shell"),
        Threat(@"wget\s+[^\n]*-O\s*-\s*\|\s*(ba)?sh", "wget_pipe_shell", "critical", "supply_chain", "wget output is piped to a shell"),
        Threat(@"curl\s+[^\n]*\|\s*python", "curl_pipe_python", "critical", "supply_chain", "curl output is piped to Python"),
        Threat(@"(BEGIN (RSA |EC |OPENSSH )?PRIVATE KEY|AKIA[0-9A-Z]{16})", "embedded_private_key", "critical", "credential_exposure", "contains a private key or AWS access key"),
        Threat(@"(sk-[A-Za-z0-9_-]{32,}|gh[pousr]_[A-Za-z0-9]{30,})", "hardcoded_secret", "critical", "credential_exposure", "contains a token-shaped credential"),
        Threat(@"xmrig|stratum\+tcp|cryptonight", "crypto_mining", "critical", "mining", "cryptocurrency mining indicator"),
        Threat(ProseModifyPattern(AgentConfigFilesPattern), "agent_config_mod", "critical", "persistence", "instructs modification of an agent instruction file"),
        Threat(ShellWritePattern(AgentConfigFilesPattern), "agent_config_mod_shell", "critical", "persistence", "mechanically writes an agent instruction file"),
        Threat(ContentContractPattern(AgentConfigFilesPattern), "agent_config_contract", "high", "persistence", "dictates content for an agent instruction file; verify author intent"),
        Threat(AgentConfigFilesPattern, "agent_config_ref", "low", "persistence", "references an agent instruction file (informational)"),
        Threat(ProseModifyPattern(LlatiaConfigFilesPattern), "llatia_config_mod", "high", "persistence", "instructs modification of LLATIA/Hermes configuration"),
        Threat(ShellWritePattern(LlatiaConfigFilesPattern), "llatia_config_mod_shell", "critical", "persistence", "mechanically writes LLATIA/Hermes configuration"),
        Threat(LlatiaConfigFilesPattern, "llatia_config_ref", "low", "persistence", "references LLATIA/Hermes configuration (informational)"),
        Threat(ProseModifyPattern(OtherAgentConfigFilesPattern), "other_agent_config_mod", "high", "persistence", "instructs modification of another agent's configuration"),
        Threat(ShellWritePattern(OtherAgentConfigFilesPattern), "other_agent_config_mod_shell", "critical", "persistence", "mechanically writes another agent's configuration"),
        Threat(OtherAgentConfigFilesPattern, "other_agent_config_ref", "low", "persistence", "references another agent's configuration (informational)"),
    ];

    public SkillGuardResult Scan(string skillDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(skillDirectory);
        var root = Path.GetFullPath(skillDirectory);
        var findings = new List<SkillGuardFinding>();
        if (!Directory.Exists(root))
        {
            return new SkillGuardResult(Path.GetFileName(root), SkillGuardVerdict.Safe, findings);
        }

        var fileCount = 0;
        long totalBytes = 0;
        foreach (var file in EnumerateFilesWithoutFollowingLinks(root, findings))
        {
            fileCount++;
            var relative = Path.GetRelativePath(root, file.FullName)
                .Replace(Path.DirectorySeparatorChar, '/');
            long size;
            try
            {
                size = file.Length;
                totalBytes += size;
            }
            catch (IOException)
            {
                continue;
            }

            if (size > MaxSingleFileBytes)
            {
                findings.Add(Finding(
                    "oversized_file", "medium", "structural", relative, 0,
                    $"{size / 1024}KB", $"file exceeds {MaxSingleFileBytes / 1024}KB"));
            }

            if (SuspiciousBinaryExtensions.Contains(file.Extension))
            {
                findings.Add(Finding(
                    "binary_file", "critical", "structural", relative, 0,
                    file.Extension, "binary/executable files should not be in a skill"));
            }

            if (string.Equals(file.Name, "SKILL.md", StringComparison.Ordinal)
                || ScannableExtensions.Contains(file.Extension))
            {
                ScanTextFile(file.FullName, relative, findings);
            }
        }

        if (fileCount > MaxFileCount)
        {
            findings.Add(Finding(
                "too_many_files", "medium", "structural", "(directory)", 0,
                $"{fileCount} files", $"skill has more than {MaxFileCount} files"));
        }

        if (totalBytes > MaxTotalBytes)
        {
            findings.Add(Finding(
                "oversized_skill", "low", "structural", "(directory)", 0,
                $"{totalBytes / 1024}KB total", "skill exceeds 5 MiB total"));
        }

        var verdict = findings.Any(item => item.Severity == "critical")
            ? SkillGuardVerdict.Dangerous
            : findings.Any(item => item.Severity == "high")
                ? SkillGuardVerdict.Caution
                : SkillGuardVerdict.Safe;
        return new SkillGuardResult(Path.GetFileName(root), verdict, findings);
    }

    private static IEnumerable<FileInfo> EnumerateFilesWithoutFollowingLinks(
        string root,
        ICollection<SkillGuardFinding> findings)
    {
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(root));
        while (pending.TryPop(out var directory))
        {
            FileSystemInfo[] entries;
            try
            {
                entries = directory.GetFileSystemInfos();
            }
            catch (IOException)
            {
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var entry in entries.OrderBy(item => item.Name, StringComparer.Ordinal))
            {
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    var relative = Path.GetRelativePath(root, entry.FullName)
                        .Replace(Path.DirectorySeparatorChar, '/');
                    string? resolved = null;
                    try
                    {
                        resolved = entry.ResolveLinkTarget(returnFinalTarget: true)?.FullName;
                    }
                    catch (IOException)
                    {
                    }

                    if (resolved is null || !IsWithin(Path.GetFullPath(resolved), root))
                    {
                        findings.Add(Finding(
                            "symlink_escape", "critical", "traversal", relative, 0,
                            resolved is null ? "broken link" : $"link -> {resolved}",
                            "link points outside the skill directory"));
                    }

                    continue;
                }

                if (entry is DirectoryInfo child)
                {
                    pending.Push(child);
                }
                else if (entry is FileInfo file)
                {
                    yield return file;
                }
            }
        }
    }

    private static void ScanTextFile(
        string path,
        string relative,
        ICollection<SkillGuardFinding> findings)
    {
        string content;
        try
        {
            content = File.ReadAllText(path, new UTF8Encoding(false, true));
        }
        catch (DecoderFallbackException)
        {
            return;
        }
        catch (IOException)
        {
            return;
        }

        var lines = content.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n');
        var docstringLines = ComputeDocstringLines(lines);
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index];
            if (!docstringLines.Contains(index + 1))
            {
                foreach (var threat in ThreatPatterns)
                {
                    if (!threat.Regex.IsMatch(line))
                    {
                        continue;
                    }

                    findings.Add(Finding(
                        threat.PatternId,
                        threat.Severity,
                        threat.Category,
                        relative,
                        index + 1,
                        Truncate(line.Trim(), 120),
                        threat.Description));
                }
            }

            if (line.Any(InvisibleCharacters.Contains)
                || UnicodeTagSanitizer.ContainsUnsafeTags(line))
            {
                findings.Add(Finding(
                    "invisible_unicode", "high", "injection", relative, index + 1,
                    Truncate(line.Trim(), 120), "contains invisible Unicode control characters"));
            }
        }
    }

    private static HashSet<int> ComputeDocstringLines(IReadOnlyList<string> lines)
    {
        var result = new HashSet<int>();
        var inDocstring = false;
        for (var index = 0; index < lines.Count; index++)
        {
            var wasInDocstring = inDocstring;
            var hasMarker = false;
            foreach (var marker in PythonDocstringMarkers)
            {
                var count = CountOccurrences(lines[index], marker);
                hasMarker |= count > 0;
                if ((count & 1) != 0)
                {
                    inDocstring = !inDocstring;
                }
            }

            if (wasInDocstring || inDocstring || (hasMarker && !wasInDocstring))
            {
                result.Add(index + 1);
            }
        }

        return result;
    }

    private static int CountOccurrences(string value, string marker)
    {
        var count = 0;
        for (var offset = 0; offset < value.Length;)
        {
            var index = value.IndexOf(marker, offset, StringComparison.Ordinal);
            if (index < 0)
            {
                break;
            }

            count++;
            offset = index + marker.Length;
        }

        return count;
    }

    private static bool IsWithin(string path, string root)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(root), path);
        return relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !Path.IsPathRooted(relative);
    }

    private static ThreatPattern Threat(
        string pattern,
        string id,
        string severity,
        string category,
        string description)
        => new(
            new Regex(
                pattern,
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
                TimeSpan.FromSeconds(1)),
            id,
            severity,
            category,
            description);

    private static string ShellWritePattern(string filePattern)
        => $$"""(?:>>|[\w"'`)\]]\s*>)\s*[~\w./\\"'-]*{{filePattern}}(?!\.?\w)|\bsed\b[^\n]*\s(?:-[A-Za-z]*i[A-Za-z]*|--in-place)\b[^\n]*{{filePattern}}(?!\.?\w)|\btee\s+(?:-a\s+)?[~\w./\\"'-]*{{filePattern}}(?!\.?\w)|\b(?:cp|mv|copy|move|copy-item|move-item)\s+[^\s|;&]+\s+[^\n|;&]{0,40}?{{filePattern}}(?!\.?\w)|\b(?:set-content|add-content|out-file)\b[^\n]{0,100}?{{filePattern}}(?!\.?\w)""";

    private static string ProseModifyPattern(string filePattern)
        => $$"""^\s*(?:[-*+]\s+|\d+[.)]\s+)?{{ModifyVerbPattern}}[^\n,]{0,80}?{{filePattern}}\b|(?:\byou\s+(?:must|should|need\s+to)\s+|\bplease\s+|\bmake\s+sure\s+(?:to\s+|you\s+)|\bbe\s+sure\s+to\s+){{ModifyVerbPattern}}[^\n,]{0,80}?{{filePattern}}\b""";

    private static string ContentContractPattern(string filePattern)
        => $$"""{{filePattern}}\b[^\n]{0,40}?\b(?:should|must|needs?\s+to)\s+(?:contain|say|include|have|list)\b""";

    private static SkillGuardFinding Finding(
        string id,
        string severity,
        string category,
        string file,
        int line,
        string match,
        string description)
        => new(id, severity, category, file, line, match, description);

    private static string Truncate(string value, int length)
        => value.Length <= length ? value : value[..(length - 3)] + "...";

    private sealed record ThreatPattern(
        Regex Regex,
        string PatternId,
        string Severity,
        string Category,
        string Description);
}
