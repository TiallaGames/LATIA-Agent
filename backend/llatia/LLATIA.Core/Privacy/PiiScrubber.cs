
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using LLATIA.Core.Events;

namespace LLATIA.Core.Privacy
{
    public sealed class PiiScrubber : IPiiScrubber
    {
        private static readonly TimeSpan RegexBudget = TimeSpan.FromMilliseconds(100);

        private readonly IDomainEventBus? _bus;
        private readonly PiiScrubPolicy _defaultPolicy;
        private readonly Func<PiiScrubPolicy>? _livePolicy;
        private long _detections, _memoryRejections;

        public PiiScrubber(PiiScrubPolicy? policy = null, IDomainEventBus? bus = null,
            Func<PiiScrubPolicy>? livePolicy = null)
        {
            _defaultPolicy = (policy ?? new PiiScrubPolicy()).Normalized();
            _livePolicy = livePolicy;
            _bus = bus;
        }

        public PiiScrubPolicy Policy
        {
            get
            {
                try { return (_livePolicy?.Invoke() ?? _defaultPolicy).Normalized(); }
                catch { return _defaultPolicy; }
            }
        }

        public string Scrub(string? text, PiiContentSource source = PiiContentSource.Diagnostic)
            => Detect(new PiiDetectionRequest(text) { Source = source }).RedactedText;

        public PiiDetectionResult Detect(PiiDetectionRequest request)
        {
            try
            {
                var text = request?.Text;
                if (string.IsNullOrWhiteSpace(text)) return PiiDetectionResult.Clean(text ?? "");

                var entities = new List<PiiEntity>();

                var categories = new List<string>();
                _ = Agents.SecretRedactor.Redact(text, out var rejectGrade, categories);
                foreach (var category in categories.Distinct())
                {
                    var (type, reason) = category switch
                    {
                        "PrivateKey" => (PiiEntityType.PrivateKey, "private-key blocks are never stored"),
                        "ApiKey" => (PiiEntityType.ApiKey, "API keys are never stored"),
                        "BearerToken" => (PiiEntityType.BearerToken, "bearer tokens are never stored"),
                        "UrlQuerySecret" => (PiiEntityType.UrlWithSecret, "URLs carrying secrets are never stored"),
                        "UnknownSecret" => (PiiEntityType.Password, "key/password-shaped values are never stored"),
                        _ => (PiiEntityType.UnknownSensitive, "secret-like content"),
                    };
                    entities.Add(new PiiEntity(type, PiiRiskLevel.Critical, 0, 0, "(secret — never shown)",
                        PiiScrubAction.RejectStorage, 0.95, reason));
                }

                AddMatches(entities, text, EmailRegex, PiiEntityType.Email, PiiRiskLevel.Medium,
                    ContactAction(request!.Source), "contact info is review-gated", 0.9);
                AddPhoneMatches(entities, text, request.Source);
                AddLuhnMatches(entities, text, request.Source);
                AddMatches(entities, text, SsnRegex, PiiEntityType.GovernmentId, PiiRiskLevel.High,
                    HighPersonalAction(request.Source), "government-id-shaped value", 0.7);
                AddMatches(entities, text, IbanRegex, PiiEntityType.BankAccount, PiiRiskLevel.High,
                    HighPersonalAction(request.Source), "bank-account-shaped value", 0.7);
                if (Policy.RedactLocalPaths)
                {
                    AddMatches(entities, text, WindowsPathRegex, PiiEntityType.LocalPath, PiiRiskLevel.Low,
                        PiiScrubAction.Redact, "local paths are redacted in stored content", 0.85);
                    AddMatches(entities, text, UnixHomePathRegex, PiiEntityType.LocalPath, PiiRiskLevel.Low,
                        PiiScrubAction.Redact, "local paths are redacted in stored content", 0.8);
                }

                if (Policy.DetectWeakHeuristics)
                {
                    foreach (var (regex, type) in WeakKeywordRules)
                        AddMatches(entities, text, regex, type, PiiRiskLevel.Low,
                            PiiScrubAction.MarkSensitive, "keyword heuristic (low confidence)", 0.4);
                }

                if (entities.Count == 0) return PiiDetectionResult.Clean(text);
                if (entities.Count > Policy.MaxEntitiesReported)
                    entities = entities.Take(Policy.MaxEntitiesReported).ToList();

                var action = entities.Max(e => e.RecommendedAction);
                var worst = entities.Max(e => e.Risk);
                if (rejectGrade || entities.Any(e => e.Risk == PiiRiskLevel.Critical))
                    action = PiiScrubAction.RejectStorage;

                var redacted = BuildRedactedText(text, entities);
                var summary = $"{entities.Count} entit(ies): " +
                    string.Join(", ", entities.GroupBy(e => e.Type).Select(g => $"{g.Key}×{g.Count()}")) +
                    $" → {action}";

                foreach (var group in entities.GroupBy(e => e.Type))
                    Publish(new PiiDetected(request.Surface, group.Key, group.Max(e => e.Risk),
                        System.Threading.Interlocked.Add(ref _detections, group.Count())));

                return new PiiDetectionResult(entities, action, worst, redacted, summary);
            }
            catch
            {
                return new PiiDetectionResult(Array.Empty<PiiEntity>(), PiiScrubAction.RequireUserReview,
                    PiiRiskLevel.Medium, Agents.SecretRedactor.Redact(request?.Text) ?? "",
                    "scrubber fault — review required (fail-closed)");
            }
        }

        public void RecordMemoryRejection(PiiEntityType type)
            => Publish(new SensitiveMemoryRejected(type, System.Threading.Interlocked.Increment(ref _memoryRejections)));


        private PiiScrubAction ContactAction(PiiContentSource source) => source switch
        {
            PiiContentSource.WebDerived when Policy.RejectWebDerivedPii => PiiScrubAction.RejectStorage,
            PiiContentSource.AgentConversation => PiiScrubAction.RejectStorage,
            PiiContentSource.UserAuthored => PiiScrubAction.MarkSensitive,
            _ => Policy.AskBeforeSensitiveMemory ? PiiScrubAction.RequireUserReview : PiiScrubAction.MarkSensitive,
        };

        private PiiScrubAction HighPersonalAction(PiiContentSource source) =>
            (source == PiiContentSource.WebDerived && Policy.RejectWebDerivedPii)
                || source == PiiContentSource.AgentConversation
                ? PiiScrubAction.RejectStorage
                : PiiScrubAction.RequireUserReview;


        private void AddMatches(List<PiiEntity> entities, string text, Regex regex,
            PiiEntityType type, PiiRiskLevel risk, PiiScrubAction action, string reason, double confidence)
        {
            try
            {
                foreach (Match m in regex.Matches(text))
                {
                    if (!m.Success || m.Length == 0) continue;
                    entities.Add(new PiiEntity(type, risk, m.Index, m.Length,
                        MaskPreview(m.Value), action, confidence, reason));
                    if (entities.Count >= Policy.MaxEntitiesReported) return;
                }
            }
            catch (RegexMatchTimeoutException) {                                                 }
        }

        private void AddPhoneMatches(List<PiiEntity> entities, string text, PiiContentSource source)
        {
            try
            {
                foreach (Match m in PhoneRegex.Matches(text))
                {
                    if (!m.Success || m.Length == 0) continue;
                    var digits = m.Value.Count(char.IsDigit);
                    var hasShape = m.Value.StartsWith('+') || m.Value.Any(c => c is '-' or '.' or ' ' or '(');
                    if (digits is < 9 or > 15 || !hasShape) continue;
                    entities.Add(new PiiEntity(PiiEntityType.Phone, PiiRiskLevel.Medium, m.Index, m.Length,
                        MaskPreview(m.Value), ContactAction(source), 0.7, "contact info is review-gated"));
                    if (entities.Count >= Policy.MaxEntitiesReported) return;
                }
            }
            catch (RegexMatchTimeoutException) { }
        }

        private void AddLuhnMatches(List<PiiEntity> entities, string text, PiiContentSource source)
        {
            try
            {
                foreach (Match m in CardCandidateRegex.Matches(text))
                {
                    var digits = new string(m.Value.Where(char.IsDigit).ToArray());
                    if (digits.Length is < 13 or > 19 || !PassesLuhn(digits)) continue;
                    entities.Add(new PiiEntity(PiiEntityType.CreditCard, PiiRiskLevel.High, m.Index, m.Length,
                        $"****-…-{digits[^4..]}", HighPersonalAction(source), 0.9,
                        "Luhn-valid card number"));
                }
            }
            catch (RegexMatchTimeoutException) { }
        }

        internal static bool PassesLuhn(string digits)
        {
            var sum = 0;
            var doubleIt = false;
            for (var i = digits.Length - 1; i >= 0; i--)
            {
                var d = digits[i] - '0';
                if (doubleIt) { d *= 2; if (d > 9) d -= 9; }
                sum += d;
                doubleIt = !doubleIt;
            }
            return sum % 10 == 0;
        }

        private static string BuildRedactedText(string text, List<PiiEntity> entities)
        {
            var result = text;
            foreach (var e in entities.Where(e => e.Length > 0).OrderByDescending(e => e.Start))
            {
                if (e.Start + e.Length > result.Length) continue;
                result = result[..e.Start] + $"[pii:{e.Type.ToString().ToLowerInvariant()}]" + result[(e.Start + e.Length)..];
            }
            return Agents.SecretRedactor.Redact(result) ?? result;
        }

        private static string MaskPreview(string value)
        {
            if (value.Length <= 4) return new string('•', value.Length);
            return $"{value[0]}…{value[^1]} ({value.Length} chars)";
        }

        private void Publish(DomainEvent evt)
        {
            try { _bus?.Publish(evt with { Source = "PiiScrub" }); } catch {                   }
        }


        private static readonly Regex EmailRegex = new(
            @"\b[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,24}\b",
            RegexOptions.Compiled, RegexBudget);

        private static readonly Regex PhoneRegex = new(
            @"(?<!\w)(\+?\d{1,3}[-. (]{0,2})?(\(?\d{2,4}\)?[-. ]?){2,4}\d{2,4}(?!\w)",
            RegexOptions.Compiled, RegexBudget);

        private static readonly Regex CardCandidateRegex = new(
            @"\b(?:\d[ -]?){13,19}\b", RegexOptions.Compiled, RegexBudget);

        private static readonly Regex SsnRegex = new(
            @"\b\d{3}-\d{2}-\d{4}\b", RegexOptions.Compiled, RegexBudget);

        private static readonly Regex IbanRegex = new(
            @"\b[A-Z]{2}\d{2}[A-Z0-9]{11,30}\b", RegexOptions.Compiled, RegexBudget);

        private static readonly Regex WindowsPathRegex = new(
            @"(?:[A-Za-z]:\\|\\\\[\w.$-]+\\)[^\s""'<>|*?]{2,200}",
            RegexOptions.Compiled, RegexBudget);

        private static readonly Regex UnixHomePathRegex = new(
            @"(?:~|/home|/Users)/[^\s""'<>|*?]{2,200}",
            RegexOptions.Compiled, RegexBudget);

        private static readonly (Regex Regex, PiiEntityType Type)[] WeakKeywordRules =
        {
            (new Regex(@"(?i)\b(diagnos\w+|prescription|medication|blood type|allerg\w+)\b", RegexOptions.Compiled, RegexBudget), PiiEntityType.Medical),
            (new Regex(@"(?i)\b(salary|net worth|account balance|tax id)\b", RegexOptions.Compiled, RegexBudget), PiiEntityType.Financial),
            (new Regex(@"(?i)\b(lives at|home address|my address is)\b", RegexOptions.Compiled, RegexBudget), PiiEntityType.Address),
        };
    }
}
