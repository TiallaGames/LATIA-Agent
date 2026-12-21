
using System;
using System.Collections.Generic;
using System.Linq;

namespace LLATIA.Core.Subagents;

public static class SubagentSelector
{
    public static SubagentSelectionResult Select(
        IReadOnlyList<Subagent> subagents,
        SubagentSelectionRequest request,
        SubagentSupervisorPolicy policy)
    {
        subagents ??= Array.Empty<Subagent>();
        request ??= new SubagentSelectionRequest();
        policy = (policy ?? SubagentSupervisorPolicy.Default).Normalized();

        if (subagents.Count == 0)
            return SubagentSelectionResult.NoMatch("No subagents are registered.");

        (Subagent Sub, bool Eligible, string? Why) Eligibility(Subagent s)
        {
            var d = s.Definition;
            if (!s.Enabled || s.Status == SubagentStatus.Disabled) return (s, false, "disabled");
            if (d.IsPluginContributed && !policy.AllowPluginContributedSubagents)
                return (s, false, "plugin-contributed subagents are disabled by policy");
            if ((int)d.RiskLevel > (int)request.MaxRisk)
                return (s, false, $"risk {d.RiskLevel} exceeds requested max {request.MaxRisk}");
            return (s, true, null);
        }

        var assessed = subagents.Select(Eligibility).ToList();

        if (request.ExplicitSubagentId is { } reqId && !reqId.IsEmpty)
        {
            var match = assessed.FirstOrDefault(a => a.Sub.Id.Equals(reqId));
            if (match.Sub is null)
                return SubagentSelectionResult.NoMatch($"Requested subagent '{reqId}' is not registered.");
            if (!match.Eligible)
                return SubagentSelectionResult.NoMatch($"Requested subagent '{reqId}' is not selectable: {match.Why}.");
            var only = new[] { new SubagentSelectionCandidate(match.Sub.Id, match.Sub.Name, 100.0, "explicitly requested", true) };
            return SubagentSelectionResult.Pick(match.Sub.Id, match.Sub.Name, "Explicitly requested by id.", only);
        }

        var haystack = ($"{request.TaskKind} {request.Objective} {request.Source}").ToLowerInvariant();
        var reqCaps = new HashSet<string>(request.RequiredCapabilities.Select(c => c.Trim().ToLowerInvariant()), StringComparer.OrdinalIgnoreCase);
        var reqTools = new HashSet<string>(request.RequestedTools.Select(t => t.Trim()), StringComparer.OrdinalIgnoreCase);

        var candidates = new List<SubagentSelectionCandidate>();
        foreach (var a in assessed)
        {
            if (!a.Eligible)
            {
                candidates.Add(new SubagentSelectionCandidate(a.Sub.Id, a.Sub.Name, 0, "ineligible", false, a.Why));
                continue;
            }

            var d = a.Sub.Definition;
            double score = 0;
            var reasons = new List<string>();

            int reqCapHits = d.CapabilityTags.Count(t => reqCaps.Contains(t.Trim().ToLowerInvariant()));
            if (reqCapHits > 0) { score += 3.0 * reqCapHits; reasons.Add($"{reqCapHits} required capability tag(s)"); }
            int softTagHits = d.CapabilityTags.Count(t => t.Length > 2 && haystack.Contains(t.ToLowerInvariant()));
            if (softTagHits > 0) { score += 1.5 * softTagHits; reasons.Add($"{softTagHits} capability keyword(s)"); }

            if (RoleKeywords(d.Role).Any(k => haystack.Contains(k))) { score += 2.0; reasons.Add($"role {d.Role}"); }

            int toolHits = d.AllowedTools.Count(t => reqTools.Contains(t));
            if (toolHits > 0) { score += 1.0 * toolHits; reasons.Add($"{toolHits} requested tool(s)"); }

            if (!string.IsNullOrWhiteSpace(request.Source) &&
                (d.CapabilityTags.Any(t => string.Equals(t, request.Source, StringComparison.OrdinalIgnoreCase)) ||
                 RoleKeywords(d.Role).Any(k => request.Source.ToLowerInvariant().Contains(k))))
            { score += 0.5; reasons.Add("source hint"); }

            score += 0.1 * (3 - (int)d.RiskLevel);

            var reason = reasons.Count == 0 ? "no positive signal" : string.Join(", ", reasons);
            candidates.Add(new SubagentSelectionCandidate(d.Id, a.Sub.Name, Math.Round(score, 3), reason, true));
        }

        var ranked = candidates
            .Where(c => c.Eligible)
            .OrderByDescending(c => c.Score)
            .ThenBy(c => RiskOf(subagents, c.Id))
            .ThenBy(c => c.Id.Value, StringComparer.Ordinal)
            .ToList();

        var ordered = ranked.Concat(candidates.Where(c => !c.Eligible)).ToList();

        var best = ranked.FirstOrDefault();
        if (best is null)
            return SubagentSelectionResult.NoMatch("No enabled, policy-eligible subagent is available.", ordered);
        if (best.Score <= 0.3001)
            return SubagentSelectionResult.NoMatch(
                $"No subagent matched the task (no capability, role, or tool signal for \"{Clip(request.Objective, 80)}\").", ordered);

        return SubagentSelectionResult.Pick(best.Id, best.Name, $"Best match: {best.Reason} (score {best.Score:0.##}).", ordered);
    }

    private static int RiskOf(IReadOnlyList<Subagent> subs, SubagentId id)
        => subs.FirstOrDefault(s => s.Id.Equals(id))?.Definition.RiskLevel is { } r ? (int)r : 99;

    private static IEnumerable<string> RoleKeywords(SubagentRole role) => role switch
    {
        SubagentRole.Research => new[] { "research", "investigate", "analy", "compare", "summari" },
        SubagentRole.WebResearch => new[] { "web", "online", "news", "latest", "search", "url", "site" },
        SubagentRole.MemoryCurator => new[] { "memory", "consolidat", "curat", "dedup", "cleanup" },
        SubagentRole.Diagnostics => new[] { "diagnos", "troubleshoot", "debug", "why", "broken", "error", "fix" },
        SubagentRole.UnityDirector => new[] { "unity", "companion", "game", "animation", "mascot" },
        SubagentRole.CodeReview => new[] { "code", "project", "file", "function", "class", "refactor", "review" },
        SubagentRole.TestRunner => new[] { "test", "verify", "assert" },
        _ => new[] { "assist", "help" },
    };

    private static string Clip(string s, int max) => string.IsNullOrEmpty(s) ? "" : (s.Length <= max ? s : s[..max] + "…");
}
