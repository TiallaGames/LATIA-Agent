
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using LLATIA.Core.Events;

namespace LLATIA.Core.Security
{
    public sealed class SecurityPolicyCenter : ISecurityPolicyCenter
    {
        private readonly object _gate = new();
        private readonly Func<IReadOnlyList<SecurityPolicyRule>> _ruleProvider;
        private readonly IDomainEventBus? _bus;
        private readonly Correlation.ICorrelationContextAccessor? _correlation;
        private readonly LinkedList<SecurityPolicyAuditRecord> _audit = new();
        private readonly HashSet<string> _publishedConflicts = new(StringComparer.Ordinal);

        private long _evaluations, _allowed, _denied, _approvals, _conflicts, _previews, _auditCount;
        private long _windowEvaluations;
        private DateTimeOffset _windowStarted = DateTimeOffset.UtcNow;
        private int _lastSnapshotHash;

        public SecurityPolicyCenter(
            Func<IReadOnlyList<SecurityPolicyRule>> ruleProvider,
            SecurityPolicyProfile? profile = null,
            IDomainEventBus? bus = null,
            Correlation.ICorrelationContextAccessor? correlation = null)
        {
            _ruleProvider = ruleProvider ?? (() => Array.Empty<SecurityPolicyRule>());
            Profile = profile ?? new SecurityPolicyProfile();
            _bus = bus;
            _correlation = correlation;
        }

        public SecurityPolicyProfile Profile { get; }

        public event Action? Changed;


        public SecurityPolicyDecision Evaluate(SecurityPolicyRequest request)
        {
            try
            {
                var decision = EvaluateCore(request, audit: true);
                CountEvaluation(decision, request);
                return decision;
            }
            catch (Exception ex)
            {
                return new SecurityPolicyDecision(SecurityPolicyDecisionKind.NotApplicable,
                    request?.RiskHint ?? SecurityPolicyRiskLevel.Low,
                    Array.Empty<SecurityPolicyRule>(),
                    $"Policy center unavailable ({ex.GetType().Name}) — the runtime enforcer decides.");
            }
        }

        public SecurityPolicyPreview Preview(SecurityPolicyRequest request)
        {
            try
            {
                var decision = EvaluateCore(request, audit: false);
                Interlocked.Increment(ref _previews);
                Publish(new SecurityPolicyPreviewGenerated(request.Category, decision.Decision));

                var alternatives = decision.MatchedRules
                    .Where(r => !string.IsNullOrEmpty(r.FixHint))
                    .Select(r => r.FixHint!)
                    .Distinct()
                    .ToArray();

                return new SecurityPolicyPreview(
                    request,
                    decision,
                    AffectedResources: decision.RedactedResourceSummary is { Length: > 0 } res
                        ? new[] { res } : Array.Empty<string>(),
                    PolicySources: decision.MatchedRules.Select(r => r.Source).Distinct().ToArray(),
                    SafeAlternatives: alternatives);
            }
            catch (Exception ex)
            {
                var fallback = new SecurityPolicyDecision(SecurityPolicyDecisionKind.NotApplicable,
                    request?.RiskHint ?? SecurityPolicyRiskLevel.Low, Array.Empty<SecurityPolicyRule>(),
                    $"Preview unavailable ({ex.GetType().Name}).");
                return new SecurityPolicyPreview(request!, fallback,
                    Array.Empty<string>(), Array.Empty<SecurityPolicyRuleSource>(), Array.Empty<string>());
            }
        }

        private SecurityPolicyDecision EvaluateCore(SecurityPolicyRequest request, bool audit)
        {
            ArgumentNullException.ThrowIfNull(request);

            var rules = SafeRules();
            var matched = new List<SecurityPolicyRule>();
            foreach (var rule in rules)
            {
                if (rule.Category != request.Category) continue;
                bool applies;
                try { applies = rule.Applies?.Invoke(request) ?? true; }
                catch { applies = true; }
                if (applies) matched.Add(rule);
            }

            var conflicts = DetectConflicts(request.Category, matched);
            var risk = matched.Count == 0 ? request.RiskHint
                : (SecurityPolicyRiskLevel)Math.Max((int)request.RiskHint, matched.Max(r => (int)r.Risk));

            var kind = Combine(matched);
            string reason;
            if (matched.Count == 0)
            {
                kind = SecurityPolicyDecisionKind.NotApplicable;
                reason = "No policy rule covers this request — the runtime enforcer at the execution boundary decides.";
            }
            else if (kind == SecurityPolicyDecisionKind.Deny)
            {
                var deny = matched.First(r => r.Decision == SecurityPolicyDecisionKind.Deny);
                reason = $"{deny.Source}: {deny.Description}";
            }
            else if (kind == SecurityPolicyDecisionKind.RequireApproval
                     && request.Mode != SecurityOperationMode.Interactive
                     && risk >= Profile.NonInteractiveFailClosedAt)
            {
                kind = SecurityPolicyDecisionKind.Deny;
                reason = $"NonInteractiveMode: approval-required {risk} action cannot be auto-approved unattended (fail-closed).";
            }
            else
            {
                var lead = matched.OrderByDescending(r => (int)r.Decision).First();
                reason = $"{lead.Source}: {lead.Description}";
            }

            var constraints = matched
                .Where(r => !string.IsNullOrEmpty(r.Constraint))
                .Select(r => r.Constraint!)
                .Distinct()
                .ToArray();

            var redactedResource = Redact(request.ResourceSummary);
            var auditId = Guid.NewGuid().ToString("N")[..12];

            var decision = new SecurityPolicyDecision(kind, risk, matched, reason)
            {
                Constraints = constraints,
                ApprovalScopeAllowed = kind == SecurityPolicyDecisionKind.RequireApproval
                    ? request.RequestedScope : SecurityPolicyScope.Once,
                Conflicts = conflicts,
                RedactedResourceSummary = redactedResource,
                AuditId = auditId,
            };

            if (audit) RecordAudit(request, decision, auditId, redactedResource);
            return decision;
        }

        private static SecurityPolicyDecisionKind Combine(List<SecurityPolicyRule> matched)
        {
            var kind = SecurityPolicyDecisionKind.NotApplicable;
            foreach (var rule in matched)
                if (rule.Decision > kind) kind = rule.Decision;
            return kind;
        }

        private SecurityPolicyConflict[] DetectConflicts(SecurityPolicyCategory category, List<SecurityPolicyRule> matched)
        {
            var denies = matched.Where(r => r.Decision == SecurityPolicyDecisionKind.Deny).ToArray();
            if (denies.Length == 0) return Array.Empty<SecurityPolicyConflict>();

            var allows = matched.Where(r =>
                r.Decision is SecurityPolicyDecisionKind.Allow or SecurityPolicyDecisionKind.AllowWithConstraints).ToArray();
            if (allows.Length == 0) return Array.Empty<SecurityPolicyConflict>();

            var conflicts = new List<SecurityPolicyConflict>();
            foreach (var allow in allows)
                foreach (var deny in denies)
                {
                    if (allow.Source == deny.Source) continue;
                    var conflict = new SecurityPolicyConflict(category, allow.Source, deny.Source,
                        $"{allow.Source} would allow ('{allow.Description}') but {deny.Source} denies ('{deny.Description}') — deny wins.");
                    conflicts.Add(conflict);

                    var signature = $"{category}|{allow.Source}|{deny.Source}";
                    bool isNew;
                    lock (_gate) isNew = _publishedConflicts.Count < 200 && _publishedConflicts.Add(signature);
                    if (isNew)
                    {
                        Interlocked.Increment(ref _conflicts);
                        Publish(new SecurityPolicyConflictDetected(category, conflict.Explanation)
                        { Severity = DomainEventSeverity.Warning });
                    }
                }
            return conflicts.ToArray();
        }


        public EffectiveSecurityPolicy GetEffectivePolicy(SecurityOperationMode mode = SecurityOperationMode.Interactive)
        {
            var rules = SafeRules();
            var entries = new List<EffectiveSecurityPolicyEntry>();
            var allConflicts = new List<SecurityPolicyConflict>();

            foreach (var category in Enum.GetValues<SecurityPolicyCategory>())
            {
                var probe = new SecurityPolicyRequest(category, "effective-policy-probe")
                { Mode = mode, SourceModule = "SecurityPolicyCenter" };
                var matched = rules.Where(r => r.Category == category).ToList();
                var conflicts = DetectConflicts(category, matched);
                allConflicts.AddRange(conflicts);

                var kind = Combine(matched);
                var risk = matched.Count == 0 ? SecurityPolicyRiskLevel.Low : matched.Max(r => r.Risk);
                if (kind == SecurityPolicyDecisionKind.RequireApproval
                    && mode != SecurityOperationMode.Interactive && risk >= Profile.NonInteractiveFailClosedAt)
                    kind = SecurityPolicyDecisionKind.Deny;

                var summary = matched.Count == 0
                    ? "No declared rule — runtime enforcer decides."
                    : matched.OrderByDescending(r => (int)r.Decision).First().Description;

                entries.Add(new EffectiveSecurityPolicyEntry(category, kind, risk,
                    matched.Select(r => r.Source).Distinct().ToArray(), summary));
            }

            return new EffectiveSecurityPolicy(DateTimeOffset.UtcNow, entries, allConflicts, rules.Count);
        }

        public IReadOnlyList<SecurityPolicyAuditRecord> RecentAudit(int max = 50)
        {
            lock (_gate) return _audit.Take(Math.Clamp(max, 1, Profile.MaxAuditRecords)).ToArray();
        }

        public void RecordExecutionOutcome(string auditId, bool executed, string? note = null)
        {
            if (string.IsNullOrWhiteSpace(auditId)) return;
            try
            {
                string? safeNote = null;
                if (note is not null)
                {
                    safeNote = Agents.SecretRedactor.Redact(note);
                    if (safeNote.Length > 120) safeNote = safeNote[..120];
                }
                var changed = false;
                lock (_gate)
                {
                    for (var node = _audit.First; node is not null; node = node.Next)
                    {
                        if (!string.Equals(node.Value.AuditId, auditId, StringComparison.Ordinal)) continue;
                        node.Value = node.Value with { Executed = executed, ExecutionNote = safeNote };
                        changed = true;
                        break;
                    }
                }
                if (changed)
                {
                    try { Changed?.Invoke(); } catch { }
                }
            }
            catch {                                                                   }
        }

        public SecurityPolicyStats GetStats() => new(
            Interlocked.Read(ref _evaluations), Interlocked.Read(ref _allowed), Interlocked.Read(ref _denied),
            Interlocked.Read(ref _approvals), Interlocked.Read(ref _conflicts), Interlocked.Read(ref _previews),
            Interlocked.Read(ref _auditCount));

        public void Refresh()
        {
            try
            {
                var rules = SafeRules();
                var hash = 17;
                foreach (var r in rules.OrderBy(r => r.Id, StringComparer.Ordinal))
                    hash = unchecked(hash * 31 + r.Id.GetHashCode() * 7 + (int)r.Decision);
                if (hash == _lastSnapshotHash) return;
                _lastSnapshotHash = hash;

                var effective = GetEffectivePolicy();
                Publish(new SecurityPolicyChanged(rules.Count, effective.Conflicts.Count));
                try { Changed?.Invoke(); } catch { }
            }
            catch {                             }
        }


        private IReadOnlyList<SecurityPolicyRule> SafeRules()
        {
            try { return _ruleProvider() ?? Array.Empty<SecurityPolicyRule>(); }
            catch { return Array.Empty<SecurityPolicyRule>(); }
        }

        private void CountEvaluation(SecurityPolicyDecision decision, SecurityPolicyRequest request)
        {
            Interlocked.Increment(ref _evaluations);
            Interlocked.Increment(ref _windowEvaluations);
            switch (decision.Decision)
            {
                case SecurityPolicyDecisionKind.Allow:
                case SecurityPolicyDecisionKind.AllowWithConstraints:
                    Interlocked.Increment(ref _allowed);
                    break;
                case SecurityPolicyDecisionKind.Deny:
                    Interlocked.Increment(ref _denied);
                    Publish(new SecurityDecisionDenied(request.Category, request.ActionName, decision.Reason)
                    { Severity = DomainEventSeverity.Warning });
                    break;
                case SecurityPolicyDecisionKind.RequireApproval:
                    Interlocked.Increment(ref _approvals);
                    Publish(new SecurityApprovalRequired(request.Category, request.ActionName, decision.Risk));
                    break;
            }

            var now = DateTimeOffset.UtcNow;
            if (now - _windowStarted >= Profile.EvaluatedEventWindow)
            {
                var inWindow = Interlocked.Exchange(ref _windowEvaluations, 0);
                _windowStarted = now;
                if (inWindow > 0) Publish(new SecurityPolicyEvaluated(inWindow, Interlocked.Read(ref _evaluations)));
            }
        }

        private void RecordAudit(SecurityPolicyRequest request, SecurityPolicyDecision decision,
            string auditId, string? redactedResource)
        {
            var correlation = request.CorrelationId;
            if (string.IsNullOrEmpty(correlation))
            {
                try { correlation = _correlation?.Current?.Root.Value; } catch { }
            }

            var record = new SecurityPolicyAuditRecord(
                auditId, DateTimeOffset.UtcNow, request.Category, Clip(request.ActionName, 80),
                decision.Decision, decision.Risk, Clip(request.SourceModule, 60),
                redactedResource, correlation, request.TaskId, Clip(decision.Reason, 200));

            long total;
            lock (_gate)
            {
                _audit.AddFirst(record);
                while (_audit.Count > Profile.MaxAuditRecords) _audit.RemoveLast();
                total = Interlocked.Increment(ref _auditCount);
            }
            if (total % 50 == 1) Publish(new SecurityAuditRecorded(total));
        }

        private static string? Redact(string? text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            var redacted = Agents.SecretRedactor.Redact(text) ?? text;
            return Clip(redacted, 160);
        }

        private static string Clip(string? s, int max)
        {
            s ??= "";
            return s.Length <= max ? s : s[..max] + "…";
        }

        private void Publish(DomainEvent evt)
        {
            try { _bus?.Publish(evt with { Source = "SecurityPolicy" }); } catch {                   }
        }
    }
}
