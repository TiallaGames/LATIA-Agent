using System;
using System.Collections.Generic;
using System.Linq;
using LLATIA.Core.Events;

namespace LLATIA.Core.Tokens
{
    public sealed class TokenAccountingService : ITokenAccountingService
    {
        private readonly object _gate = new();
        private readonly List<TokenUsage> _recent = new();
        private readonly Func<string, TokenCountResult?>? _exactCounter;
        private readonly Func<int?>? _contextWindow;
        private readonly IDomainEventBus? _bus;
        private readonly int _historyLimit;

        public TokenAccountingService(
            Func<string, TokenCountResult?>? exactCounter = null,
            Func<int?>? contextWindow = null,
            IDomainEventBus? bus = null,
            int historyLimit = 50)
        {
            _exactCounter = exactCounter;
            _contextWindow = contextWindow;
            _bus = bus;
            _historyLimit = Math.Max(10, historyLimit);
        }

        public event Action? Changed;

        public int? CurrentContextWindow
        {
            get { try { return _contextWindow?.Invoke(); } catch { return null; } }
        }

        public TokenCountResult Count(TokenCountRequest request)
        {
            var text = request?.Text;
            if (string.IsNullOrEmpty(text)) return new TokenCountResult(0, TokenAccountingMode.ExactLocalTokenizer, null);

            if (_exactCounter is not null)
            {
                try
                {
                    var exact = _exactCounter(text);
                    if (exact is not null) return exact;
                }
                catch {                                                                             }
            }
            return new TokenCountResult(Math.Max(1, text.Length / 4), TokenAccountingMode.HeuristicFallback, "chars/4");
        }

        public void Record(TokenUsage usage)
        {
            if (usage is null) return;
            lock (_gate)
            {
                _recent.Insert(0, usage);
                if (_recent.Count > _historyLimit) _recent.RemoveAt(_recent.Count - 1);
            }
            try
            {
                _bus?.Publish(new TokenUsageRecorded(usage.Source, usage.InputTokens, usage.OutputTokens,
                    usage.TotalTokens, usage.Mode, usage.Label) { Source = "Tokens" });
            }
            catch {                   }
            try { Changed?.Invoke(); } catch { }
        }

        public IReadOnlyList<TokenUsage> Recent
        {
            get { lock (_gate) return _recent.ToList(); }
        }

        public TokenBudgetResult CheckBudget(int inputTokens, TokenBudget? budget = null,
            TokenAccountingMode mode = TokenAccountingMode.Unknown, string? label = null)
        {
            try
            {
                budget ??= new TokenBudget { ContextWindow = CurrentContextWindow ?? new TokenBudget().ContextWindow };
                var effectiveLimit = Math.Max(256,
                    (budget.MaxInputTokens ?? budget.ContextWindow - budget.ReservedOutputTokens));
                var remaining = effectiveLimit - inputTokens;
                var fits = inputTokens <= effectiveLimit;
                var near = fits && inputTokens >= effectiveLimit * budget.WarningThreshold;
                var tag = label ?? "request";

                if (!fits)
                {
                    try { _bus?.Publish(new TokenBudgetExceeded(inputTokens, effectiveLimit, tag) { Source = "Tokens", Severity = DomainEventSeverity.Warning }); }
                    catch { }
                }
                else if (near)
                {
                    try { _bus?.Publish(new TokenBudgetWarningRaised(inputTokens, effectiveLimit, 100.0 * inputTokens / effectiveLimit, tag) { Source = "Tokens", Severity = DomainEventSeverity.Warning }); }
                    catch { }
                }
                return new TokenBudgetResult(fits, near, inputTokens, effectiveLimit, remaining, mode);
            }
            catch
            {
                return new TokenBudgetResult(true, false, inputTokens, int.MaxValue, int.MaxValue, mode);
            }
        }
    }
}
