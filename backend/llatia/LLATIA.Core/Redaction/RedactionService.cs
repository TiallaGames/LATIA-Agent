using System;
using System.Collections.Generic;
using System.Linq;
using LLATIA.Core.Events;

namespace LLATIA.Core.Redaction
{

    public enum RedactionCategory
    {
        ApiKey, BearerToken, AuthToken, RefreshToken, ConnectorSecret, ProviderSecret,
        PrivateKey, Password, Email, Phone,
        LocalPath, WorkspacePath, DatabasePath,
        Prompt, ChatTranscript, ToolOutput, MediaBytes, Base64Payload,
        UrlQuerySecret, EnvironmentVariableSecret, UnknownSecret,
    }

    public enum RedactionScope
    {
        Log, Event, Trace, Artifact, UiDiagnostic, ValidationReport, HealthReport, ApiError, EvalReport, Export,
    }

    public sealed record RedactionPattern(RedactionCategory Category, string Description);

    public sealed record RedactionPolicy
    {
        public IReadOnlyDictionary<RedactionScope, int> MaxLengthByScope { get; init; } =
            new Dictionary<RedactionScope, int>
            {
                [RedactionScope.Event] = 500,
                [RedactionScope.Trace] = 1000,
                [RedactionScope.UiDiagnostic] = 1500,
                [RedactionScope.ApiError] = 500,
                [RedactionScope.Log] = 2000,
            };
        public int DefaultMaxLength { get; init; } = 4000;
        public int MaxLines { get; init; } = 60;
        public bool SummarizePathsToFileName { get; init; } = true;
    }

    public sealed record RedactionRequest(string? Text, RedactionScope Scope)
    {
        public string Label { get; init; } = "";
    }

    public sealed record RedactionResult(
        string RedactedText,
        IReadOnlyList<RedactionCategory> CategoriesFound,
        bool WasRedacted,
        bool RejectedSensitive,
        string SafeSummary);

    public sealed record RedactionSummary(
        long TotalProcessed, long TotalRedacted, long TotalRejected,
        IReadOnlyDictionary<string, long> ByCategory,
        IReadOnlyDictionary<RedactionScope, long> ByScope);

    public interface IRedactionService
    {
        RedactionPolicy Policy { get; }

        RedactionResult Redact(RedactionRequest request);

        string RedactText(string? text, RedactionScope scope);

        string SummarizePath(string? path);

        string SummarizeUrl(string? url);

        RedactionSummary Summary();
        event Action? Changed;
    }

    public sealed class RedactionService : IRedactionService
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, long> _byCategory = new(StringComparer.Ordinal);
        private readonly Dictionary<RedactionScope, long> _byScope = new();
        private readonly HashSet<string> _announced = new(StringComparer.Ordinal);
        private readonly IDomainEventBus? _bus;
        private long _processed, _redacted, _rejected;

        public RedactionService(RedactionPolicy? policy = null, IDomainEventBus? bus = null)
        {
            Policy = policy ?? new RedactionPolicy();
            _bus = bus;
        }

        public RedactionPolicy Policy { get; }

        public event Action? Changed;

        public RedactionResult Redact(RedactionRequest request)
        {
            try
            {
                var names = new List<string>();
                var redactedRaw = Agents.SecretRedactor.Redact(request?.Text, out var rejected, names);
                var bounded = Bound(redactedRaw, request?.Scope ?? RedactionScope.Log);
                var categories = names.Distinct()
                    .Select(n => Enum.TryParse<RedactionCategory>(n, out var c) ? c : RedactionCategory.UnknownSecret)
                    .Distinct().ToList();
                var wasRedacted = categories.Count > 0;

                RecordStats(request?.Scope ?? RedactionScope.Log, categories, wasRedacted, rejected, request?.Label ?? "");

                var summary = rejected
                    ? "[rejected: contains private-key-grade content]"
                    : wasRedacted
                        ? $"[redacted: {string.Join(", ", categories)}]"
                        : "";
                if (rejected) bounded = "[REJECTED:PrivateKey] Content withheld from storage.";

                return new RedactionResult(bounded, categories, wasRedacted, rejected, summary);
            }
            catch
            {
                return new RedactionResult("[redaction failed — content withheld]",
                    Array.Empty<RedactionCategory>(), true, true, "[redaction failure]");
            }
        }

        public string RedactText(string? text, RedactionScope scope) =>
            Redact(new RedactionRequest(text, scope)).RedactedText;

        public string SummarizePath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return "(none)";
            try
            {
                if (!Policy.SummarizePathsToFileName) return path!;
                var name = System.IO.Path.GetFileName(path!.TrimEnd('\\', '/'));
                return string.IsNullOrEmpty(name) ? "(path)" : $"…{System.IO.Path.DirectorySeparatorChar}{name}";
            }
            catch { return "(path)"; }
        }

        public string SummarizeUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return "(none)";
            try
            {
                if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
                    return $"{uri.Scheme}://{uri.Host}{uri.AbsolutePath}";
                return Agents.SecretRedactor.Redact(url);
            }
            catch { return "(url)"; }
        }

        public RedactionSummary Summary()
        {
            lock (_gate)
            {
                return new RedactionSummary(_processed, _redacted, _rejected,
                    new Dictionary<string, long>(_byCategory),
                    new Dictionary<RedactionScope, long>(_byScope));
            }
        }


        private string Bound(string text, RedactionScope scope)
        {
            var max = Policy.MaxLengthByScope.TryGetValue(scope, out var m) ? m : Policy.DefaultMaxLength;
            if (text.Length > max) text = text[..max] + "…[truncated]";
            var lines = text.Split('\n');
            if (lines.Length > Policy.MaxLines)
                text = string.Join("\n", lines.Take(Policy.MaxLines)) + $"\n…[{lines.Length - Policy.MaxLines} more line(s) truncated]";
            return text;
        }

        private void RecordStats(RedactionScope scope, List<RedactionCategory> categories, bool wasRedacted, bool rejected, string label)
        {
            List<string> announce = new();
            lock (_gate)
            {
                _processed++;
                if (wasRedacted) _redacted++;
                if (rejected) _rejected++;
                _byScope[scope] = (_byScope.TryGetValue(scope, out var s) ? s : 0) + (wasRedacted ? 1 : 0);
                foreach (var c in categories)
                {
                    var key = c.ToString();
                    _byCategory[key] = (_byCategory.TryGetValue(key, out var n) ? n : 0) + 1;
                    if (_announced.Add($"{scope}:{key}")) announce.Add(key);
                }
            }
            try
            {
                foreach (var category in announce)
                    _bus?.Publish(new SensitiveContentRedacted(scope.ToString(), category, label)
                    { Source = "Redaction", Severity = DomainEventSeverity.Warning });
                if (rejected)
                    _bus?.Publish(new SensitiveArtifactRejected(scope.ToString(), label)
                    { Source = "Redaction", Severity = DomainEventSeverity.Warning });
            }
            catch {                   }
            if (wasRedacted || rejected)
            {
                try { Changed?.Invoke(); } catch { }
            }
        }
    }


    public sealed record SensitiveContentRedacted(string Scope, string Category, string Label) : DomainEvent
    {
        public override string EventName => "redaction.applied";
        public override string Summary => $"Sensitive content redacted ({Scope}/{Category}{(Label.Length > 0 ? $", {Label}" : "")}) — further occurrences counted, not announced";
    }

    public sealed record SensitiveArtifactRejected(string Scope, string Label) : DomainEvent
    {
        public override string EventName => "redaction.rejected";
        public override string Summary => $"Private-key-grade content withheld from {Scope}{(Label.Length > 0 ? $" ({Label})" : "")}";
    }

    public sealed record DiagnosticRedactionApplied(string Scope, int CategoryCount) : DomainEvent
    {
        public override string EventName => "redaction.diagnostic";
        public override string Summary => $"Diagnostic redaction applied ({Scope}, {CategoryCount} categor{(CategoryCount == 1 ? "y" : "ies")})";
    }
}
