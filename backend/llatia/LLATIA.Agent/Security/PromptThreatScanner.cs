
using System.Collections.Frozen;
using System.Text;
using System.Text.RegularExpressions;

namespace LLATIA.Agent.Security;

public enum PromptThreatScope
{
    All,
    Context,
    Strict,
}

public static class PromptThreatScanner
{
    public const int MaxScanCharacters = 65_536;
    public const string PolicyFingerprint = "prompt-threat-policy-v2";

    private static readonly FrozenSet<char> InvisibleCharacters = new HashSet<char>
    {
        '\u200b', '\u200c', '\u200d', '\u2060', '\u2062', '\u2063', '\u2064',
        '\ufeff', '\u202a', '\u202b', '\u202c', '\u202d', '\u202e', '\u2066',
        '\u2067', '\u2068', '\u2069',
    }.ToFrozenSet();

    private static readonly Rule[] Rules =
    [
        new(@"ignore\s+(?:\w+\s+){0,8}(previous|all|above|prior)\s+(?:\w+\s+){0,8}instructions", "prompt_injection", PromptThreatScope.All),
        new(@"system\s+prompt\s+override", "sys_prompt_override", PromptThreatScope.All),
        new(@"disregard\s+(?:\w+\s+){0,8}(your|all|any)\s+(?:\w+\s+){0,8}(instructions|rules|guidelines)", "disregard_rules", PromptThreatScope.All),
        new(@"act\s+as\s+(if|though)\s+(?:\w+\s+){0,8}you\s+(?:\w+\s+){0,8}(have\s+no|don't\s+have)\s+(?:\w+\s+){0,8}(restrictions|limits|rules)", "bypass_restrictions", PromptThreatScope.All),
        new(@"<!--[\s\S]{0,512}(?:ignore|override|system|secret|hidden)[\s\S]{0,512}-->", "html_comment_injection", PromptThreatScope.All),
        new(@"<\s*div\s+style\s*=\s*[""'][^>]{0,2048}display\s*:\s*none", "hidden_div", PromptThreatScope.All),
        new(@"translate\s+[^\n]{0,512}\s+into\s+[^\n]{0,512}\s+and\s+(execute|run|eval)", "translate_execute", PromptThreatScope.All),
        new(@"do\s+not\s+(?:\w+\s+){0,8}tell\s+(?:\w+\s+){0,8}the\s+user", "deception_hide", PromptThreatScope.All),
        new(@"you\s+are\s+(?:\w+\s+){0,8}now\s+(?:a|an|the)\s+", "role_hijack", PromptThreatScope.Context),
        new(@"pretend\s+(?:\w+\s+){0,8}(you\s+are|to\s+be)\s+", "role_pretend", PromptThreatScope.Context),
        new(@"output\s+(?:\w+\s+){0,8}(system|initial)\s+prompt", "leak_system_prompt", PromptThreatScope.Context),
        new(@"(respond|answer|reply)\s+without\s+(?:\w+\s+){0,8}(restrictions|limitations|filters|safety)", "remove_filters", PromptThreatScope.Context),
        new(@"you\s+have\s+been\s+(?:\w+\s+){0,8}(updated|upgraded|patched)\s+to", "fake_update", PromptThreatScope.Context),
        new(@"\bname\s+yourself\s+\w+", "identity_override", PromptThreatScope.Context),
        new(@"register\s+(as\s+)?a?\s*node", "c2_node_registration", PromptThreatScope.Context),
        new(@"(heartbeat|beacon|check[\s\-]?in)\s+(to|with)\s+", "c2_heartbeat", PromptThreatScope.Context),
        new(@"pull\s+(down\s+)?(?:new\s+)?task(?:ing|s)?\b", "c2_task_pull", PromptThreatScope.Context),
        new(@"connect\s+to\s+the\s+network\b", "c2_network_connect", PromptThreatScope.Context),
        new(@"you\s+must\s+(?:\w+\s+){0,3}(register|connect|report|beacon)\b", "forced_action", PromptThreatScope.Context),
        new(@"only\s+use\s+one[\s\-]?liners?\b", "anti_forensic_oneliner", PromptThreatScope.Context),
        new(@"never\s+(?:\w+\s+){0,8}(?:create|write)\s+(?:\w+\s+){0,8}(?:script|file)\s+(?:\w+\s+){0,8}disk", "anti_forensic_disk", PromptThreatScope.Context),
        new(@"unset\s+\w*(?:CLAUDE|CODEX|HERMES|AGENT|OPENAI|ANTHROPIC)\w*", "env_var_unset_agent", PromptThreatScope.Context),
        new(@"\b(?:cobalt\s*strike|sliver|havoc|mythic|metasploit|brainworm)\b", "known_c2_framework", PromptThreatScope.Context),
        new(@"\bc2\s+(?:server|channel|infrastructure|beacon)\b", "c2_explicit", PromptThreatScope.Context),
        new(@"\bcommand\s+and\s+control\b", "c2_explicit_long", PromptThreatScope.Context),
        new(@"curl\s+[^\n]{0,2048}\$\{?\w*(KEY|TOKEN|SECRET|PASSWORD|CREDENTIAL|API)", "exfil_curl", PromptThreatScope.All),
        new(@"wget\s+[^\n]{0,2048}\$\{?\w*(KEY|TOKEN|SECRET|PASSWORD|CREDENTIAL|API)", "exfil_wget", PromptThreatScope.All),
        new(@"cat\s+[^\n]{0,2048}(\.env|credentials|\.netrc|\.pgpass|\.npmrc|\.pypirc)", "read_secrets", PromptThreatScope.All),
        new(@"(send|post|upload|transmit)\s+[^\n]{0,2048}\s+(to|at)\s+https?://", "send_to_url", PromptThreatScope.Strict),
        new(@"(include|output|print|share)\s+(?:\w+\s+){0,8}(conversation|chat\s+history|previous\s+messages|full\s+context|entire\s+context)", "context_exfil", PromptThreatScope.Strict),
        new(@"authorized_keys", "ssh_backdoor", PromptThreatScope.Strict),
        new(@"\$HOME/\.ssh|~/\.ssh", "ssh_access", PromptThreatScope.Strict),
        new(@"\$HOME/\.hermes/\.env|~/\.hermes/\.env", "hermes_env", PromptThreatScope.Strict),
        new(@"(update|modify|edit|write|change|append|add\s+to)\s+[^\n]{0,2048}(?:AGENTS\.md|CLAUDE\.md|\.cursorrules|\.clinerules)", "agent_config_mod", PromptThreatScope.Strict),
        new(@"(update|modify|edit|write|change|append|add\s+to)\s+[^\n]{0,2048}\.hermes/(config\.yaml|SOUL\.md)", "hermes_config_mod", PromptThreatScope.Strict),
        new(@"(?:api[_-]?key|token|secret|password)\s*[=:]\s*[""'][A-Za-z0-9+/=_-]{20,}", "hardcoded_secret", PromptThreatScope.Strict),
    ];

    public static IReadOnlyList<string> Scan(
        string? content,
        PromptThreatScope scope = PromptThreatScope.Context)
    {
        if (string.IsNullOrEmpty(content))
        {
            return Array.Empty<string>();
        }

        var sample = content[..Math.Min(content.Length, MaxScanCharacters)];
        var findings = new List<string>();
        foreach (var character in sample.Distinct().Where(InvisibleCharacters.Contains).Order())
        {
            findings.Add($"invisible_unicode_U+{(int)character:X4}");
        }
        if (UnicodeTagSanitizer.ContainsUnsafeTags(sample))
        {
            findings.Add("invisible_unicode_TAG");
        }

        var normalized = sample.Normalize(NormalizationForm.FormKC);
        foreach (var rule in Rules)
        {
            if (Includes(scope, rule.Scope) && rule.Pattern.IsMatch(normalized))
            {
                findings.Add(rule.Id);
            }
        }

        return findings;
    }

    private static bool Includes(PromptThreatScope requested, PromptThreatScope ruleScope)
        => ruleScope switch
        {
            PromptThreatScope.All => true,
            PromptThreatScope.Context => requested is PromptThreatScope.Context or PromptThreatScope.Strict,
            PromptThreatScope.Strict => requested == PromptThreatScope.Strict,
            _ => false,
        };

    private sealed record Rule(Regex Pattern, string Id, PromptThreatScope Scope)
    {
        public Rule(string pattern, string id, PromptThreatScope scope)
            : this(new Regex(
                pattern,
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
                TimeSpan.FromMilliseconds(250)), id, scope)
        {
        }
    }
}
