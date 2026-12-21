using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using LLATIA.Agent.Approvals;
using LLATIA.Core.Security;

namespace LLATIA.Policy;

public sealed class DesktopPolicyService : IDesktopPolicyService
{
    private readonly SignedDesktopPolicyBundleStore _bundles;
    private readonly DesktopPolicyReceiptJournal _journal;

    public DesktopPolicyService(
        SignedDesktopPolicyBundleStore bundles,
        DesktopPolicyReceiptJournal journal)
    {
        _bundles = bundles ?? throw new ArgumentNullException(nameof(bundles));
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _bundles.Changed += () => Changed?.Invoke();
    }

    public DesktopPolicyHealth Health
    {
        get
        {
            var bundleHealth = _bundles.Health;
            return _journal.IsHealthy
                ? bundleHealth
                : bundleHealth with
                {
                    IsHealthy = false,
                    IsFailClosed = true,
                    Summary = "Policy receipt integrity verification failed; protected operations fail closed.",
                };
        }
    }

    public event Action? Changed;
    public event Action<DesktopPolicyReceipt>? ReceiptAppended;

    public DesktopPolicyDecision Evaluate(DesktopPolicyEvaluationRequest request, bool recordReceipt = true)
    {
        ArgumentNullException.ThrowIfNull(request);
        var subjectHash = NormalizeHash(request.SubjectHash, request.Subject);
        var health = Health;
        DesktopPolicyDecision decision;
        if (!health.IsHealthy)
        {
            decision = CreateDecision(
                DesktopPolicyEffect.Deny,
                request,
                subjectHash,
                health.PolicyHash,
                "Managed policy validation is unavailable; fail closed.",
                ["managed-policy:fail-closed"]);
        }
        else
        {
            var matched = _bundles.Bundles
                .Where(bundle => ScopeMatches(bundle.Payload, request))
                .SelectMany(bundle => bundle.Payload.Rules
                    .Where(rule => RuleMatches(rule, request))
                    .Select(rule => new MatchedRule(bundle.Payload, rule)))
                .OrderByDescending(item => EffectRank(item.Rule.Effect))
                .ThenByDescending(item => ScopeRank(item.Bundle.Scope))
                .ThenByDescending(item => item.Bundle.Priority + item.Rule.Priority)
                .ThenBy(item => item.Bundle.BundleId, StringComparer.Ordinal)
                .ThenBy(item => item.Rule.Id, StringComparer.Ordinal)
                .ToArray();
            if (matched.Length == 0)
            {
                decision = CreateDecision(
                    DesktopPolicyEffect.NoMatch,
                    request,
                    subjectHash,
                    health.PolicyHash,
                    "No signed policy rule matched; existing enforcement decides.",
                    []);
            }
            else
            {
                var selected = matched[0];
                decision = CreateDecision(
                    selected.Rule.Effect,
                    request,
                    subjectHash,
                    health.PolicyHash,
                    selected.Rule.Reason,
                    matched.Select(item => item.Bundle.BundleId + ":" + item.Rule.Id).ToArray());
            }
        }

        if (!recordReceipt) return decision;
        try
        {
            var receipt = _journal.Append(new DesktopPolicyReceipt
            {
                ReceiptId = "policy_" + Guid.NewGuid().ToString("N"),
                TimestampUtc = DateTimeOffset.UtcNow,
                DecisionId = decision.DecisionId,
                Effect = decision.Effect,
                PolicyHash = decision.PolicyHash,
                Resource = request.Resource,
                Operation = Bound(request.Operation, 128),
                SubjectHash = subjectHash,
                Provider = Bound(request.Provider, 80),
                Model = Bound(request.Model, 160),
                DataBoundary = Bound(request.DataBoundary, 64),
                ToolNames = BoundList(request.ToolNames, 32, 80),
                NetworkHostHashes = HashList(request.NetworkHostHashes),
                FileScopeHashes = HashList(request.FileScopeHashes),
                ApprovalIds = HashList(request.ApprovalIds),
                ArtifactHashes = HashList(request.ArtifactHashes),
                ResultHash = NormalizeHash(request.ResultHash, string.Empty),
                MatchedRuleIds = decision.MatchedRuleIds.Select(item => Bound(item, 220)).ToArray(),
                ReasonCode = decision.MatchedRuleIds.FirstOrDefault() ?? "no-match",
            });
            try { ReceiptAppended?.Invoke(receipt); } catch { }
            return decision;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                              or CryptographicException or PlatformNotSupportedException)
        {
            return CreateDecision(
                DesktopPolicyEffect.Deny,
                request,
                subjectHash,
                health.PolicyHash,
                "Policy receipt journal is unavailable; fail closed.",
                ["managed-policy:audit-fail-closed"]);
        }
    }

    public DeclarativeApprovalPolicyDecision Evaluate(DeclarativeApprovalPolicyRequest request)
    {
        var decision = Evaluate(new DesktopPolicyEvaluationRequest
        {
            Resource = DesktopPolicyResourceKind.Approval,
            Operation = request.Operation,
            Subject = request.ToolName + ":" + request.RequestedCapabilities,
            SubjectHash = HashIdentifier(request.ToolName + ":" + request.RequestedCapabilities),
            ToolNames = [request.ToolName],
            ApprovalIds = [request.SessionId],
            DataBoundary = request.IsBackground ? "background" : "interactive",
        });
        return new DeclarativeApprovalPolicyDecision(
            decision.Effect switch
            {
                DesktopPolicyEffect.Allow => DeclarativeApprovalEffect.Allow,
                DesktopPolicyEffect.Prompt => DeclarativeApprovalEffect.Prompt,
                DesktopPolicyEffect.Deny => DeclarativeApprovalEffect.Deny,
                _ => DeclarativeApprovalEffect.NoMatch,
            },
            decision.DecisionId,
            decision.PolicyHash,
            decision.Reason);
    }

    public IReadOnlyList<SecurityPolicyRule> BuildSecurityRules()
    {
        var health = Health;
        if (!health.IsHealthy)
        {
            return
            [
                FailClosedRule("managed.failclosed.process", SecurityPolicyCategory.ExternalProcess),
                FailClosedRule("managed.failclosed.network", SecurityPolicyCategory.NetworkAccess),
                FailClosedRule("managed.failclosed.cloud", SecurityPolicyCategory.CloudModelUse),
                FailClosedRule("managed.failclosed.tools", SecurityPolicyCategory.ToolWrite),
            ];
        }

        return _bundles.Bundles
            .SelectMany(bundle => bundle.Payload.Rules.Select(rule => (bundle, rule)))
            .Where(item => item.rule.SecurityCategory is not null)
            .OrderBy(item => item.bundle.Payload.BundleId, StringComparer.Ordinal)
            .ThenBy(item => item.rule.Id, StringComparer.Ordinal)
            .Select(item => new SecurityPolicyRule(
                "managed." + item.bundle.Payload.BundleId + "." + item.rule.Id,
                item.rule.SecurityCategory!.Value,
                MapDecision(item.rule.Effect),
                MapRisk(item.rule.Effect),
                SecurityPolicyRuleSource.ManagedPolicy,
                item.rule.Reason)
            {
                Constraint = $"signed bundle {item.bundle.Payload.BundleId}@{item.bundle.Payload.Version}; policy {ShortHash(health.PolicyHash)}",
            })
            .ToArray();
    }

    public IReadOnlyList<DesktopPolicyReceipt> RecentReceipts(int maximum = 50)
        => _journal.Recent(maximum);

    public DesktopPolicyExportResult StageBundle(string sourcePath, string? expectedSha256 = null)
        => _bundles.Stage(sourcePath, expectedSha256);

    public DesktopPolicyExportResult ApplyStagedBundle() => _bundles.ApplyStaged();

    public DesktopPolicyExportResult RollbackLastUpdate() => _bundles.Rollback();

    public DesktopPolicyExportResult ExportVerificationPackage(string destinationPath)
        => _journal.ExportVerificationPackage(destinationPath);

    public static string HashIdentifier(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value?.Trim() ?? string.Empty))).ToLowerInvariant();

    private static DesktopPolicyDecision CreateDecision(
        DesktopPolicyEffect effect,
        DesktopPolicyEvaluationRequest request,
        string subjectHash,
        string policyHash,
        string reason,
        IReadOnlyList<string> matchedRuleIds)
    {
        var identity = string.Join("\n",
            policyHash,
            request.Resource.ToString(),
            request.Operation.Trim().ToLowerInvariant(),
            subjectHash,
            request.Provider.Trim().ToLowerInvariant(),
            request.Model.Trim().ToLowerInvariant(),
            request.DataBoundary.Trim().ToLowerInvariant(),
            effect.ToString(),
            string.Join("|", matchedRuleIds));
        return new DesktopPolicyDecision(
            effect,
            "decision_" + HashIdentifier(identity)[..24],
            policyHash,
            Bound(reason, 256),
            matchedRuleIds);
    }

    private static bool ScopeMatches(DesktopPolicyBundlePayload bundle, DesktopPolicyEvaluationRequest request)
        => bundle.Scope switch
        {
            DesktopPolicyBundleScope.Workspace => IsScope(bundle.ScopeId, request.WorkspaceScopeId),
            DesktopPolicyBundleScope.Organization => IsScope(bundle.ScopeId, request.OrganizationScopeId),
            _ => true,
        };

    private static bool IsScope(string expected, string actual)
        => expected == "*" || string.Equals(expected.Trim(), actual.Trim(), StringComparison.Ordinal);

    private static bool RuleMatches(DesktopPolicyRuleDocument rule, DesktopPolicyEvaluationRequest request)
        => (rule.Resource == DesktopPolicyResourceKind.Any || rule.Resource == request.Resource)
           && Glob(rule.Operation, request.Operation)
           && Glob(rule.SubjectPattern, request.Subject)
           && Glob(rule.DataBoundary, request.DataBoundary);

    private static bool Glob(string pattern, string value)
    {
        pattern = pattern.Trim();
        value = value?.Trim() ?? string.Empty;
        if (pattern == "*") return true;
        var parts = pattern.Split('*');
        var position = 0;
        for (var index = 0; index < parts.Length; index++)
        {
            var part = parts[index];
            if (part.Length == 0) continue;
            var found = value.IndexOf(part, position, StringComparison.OrdinalIgnoreCase);
            if (found < 0 || (index == 0 && !pattern.StartsWith('*') && found != 0)) return false;
            position = found + part.Length;
        }
        return pattern.EndsWith('*') || parts[^1].Length == 0 || position == value.Length;
    }

    private static int EffectRank(DesktopPolicyEffect effect) => effect switch
    {
        DesktopPolicyEffect.Deny => 3,
        DesktopPolicyEffect.Prompt => 2,
        DesktopPolicyEffect.Allow => 1,
        _ => 0,
    };

    private static int ScopeRank(DesktopPolicyBundleScope scope) => scope switch
    {
        DesktopPolicyBundleScope.System => 3,
        DesktopPolicyBundleScope.Organization => 2,
        DesktopPolicyBundleScope.Workspace => 1,
        _ => 0,
    };

    private static SecurityPolicyRule FailClosedRule(string id, SecurityPolicyCategory category)
        => new(
            id,
            category,
            SecurityPolicyDecisionKind.Deny,
            SecurityPolicyRiskLevel.Critical,
            SecurityPolicyRuleSource.ManagedPolicy,
            "Managed policy is invalid or unreadable; protected operations fail closed.");

    private static SecurityPolicyDecisionKind MapDecision(DesktopPolicyEffect effect) => effect switch
    {
        DesktopPolicyEffect.Deny => SecurityPolicyDecisionKind.Deny,
        DesktopPolicyEffect.Prompt => SecurityPolicyDecisionKind.RequireApproval,
        DesktopPolicyEffect.Allow => SecurityPolicyDecisionKind.AllowWithConstraints,
        _ => SecurityPolicyDecisionKind.NotApplicable,
    };

    private static SecurityPolicyRiskLevel MapRisk(DesktopPolicyEffect effect) => effect switch
    {
        DesktopPolicyEffect.Deny => SecurityPolicyRiskLevel.Critical,
        DesktopPolicyEffect.Prompt => SecurityPolicyRiskLevel.High,
        _ => SecurityPolicyRiskLevel.Medium,
    };

    private static string NormalizeHash(string hash, string fallback)
    {
        var normalized = hash?.Trim().ToLowerInvariant() ?? string.Empty;
        return normalized.Length == 64 && normalized.All(Uri.IsHexDigit)
            ? normalized
            : HashIdentifier(fallback);
    }

    private static IReadOnlyList<string> HashList(IEnumerable<string> values)
        => values.Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => NormalizeHash(value, value))
            .Distinct(StringComparer.Ordinal)
            .Take(128)
            .ToArray();

    private static IReadOnlyList<string> BoundList(IEnumerable<string> values, int maximum, int maximumLength)
        => values.Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => Bound(value, maximumLength))
            .Distinct(StringComparer.Ordinal)
            .Take(maximum)
            .ToArray();

    private static string Bound(string value, int maximum)
    {
        var trimmed = value?.Trim() ?? string.Empty;
        return trimmed.Length <= maximum ? trimmed : trimmed[..maximum];
    }

    private static string ShortHash(string value) => value.Length <= 12 ? value : value[..12];

    private sealed record MatchedRule(DesktopPolicyBundlePayload Bundle, DesktopPolicyRuleDocument Rule);
}
