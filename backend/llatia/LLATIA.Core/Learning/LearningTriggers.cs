
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using LLATIA.Core.Events;
using LLATIA.Core.Evals;
using LLATIA.Core.Memory.Curator;
using LLATIA.Core.Memory.Feedback;
using LLATIA.Core.Memory.Profile;
using LLATIA.Core.Skills.Learning;
using LLATIA.Core.Research;

namespace LLATIA.Core.Learning;

public sealed class LearningTriggers : IHostedService, IDisposable
{
    private readonly IAgentLearningService _learning;
    private readonly IDomainEventBus? _bus;
    private readonly Func<bool> _enabled;
    private readonly List<IDisposable> _subscriptions = new();
    private readonly Dictionary<LearningSignalSource, DateTimeOffset> _lastRun = new();
    private readonly Dictionary<string, int> _successCounts = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private readonly object _gate = new();
    private readonly CancellationTokenSource _cts = new();
    private bool _disposed;

    private readonly Memory.MemoryIngestionService? _ingestion;

    public LearningTriggers(IAgentLearningService learning, IDomainEventBus? bus, Func<bool>? enabled = null,
        Memory.MemoryIngestionService? ingestion = null)
    {
        _learning = learning ?? throw new ArgumentNullException(nameof(learning));
        _bus = bus;
        _enabled = enabled ?? (static () => true);
        _ingestion = ingestion;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_ingestion is not null)
            _ingestion.ExtractionCompleted += OnChatSegmentDistilled;

        if (_bus is null) return Task.CompletedTask;

        _subscriptions.Add(_bus.Subscribe<AgentTaskCompletedEvent>((e, ct) =>
        {
            var ok = IsSuccess(e.Status);
            var key = "task:" + e.Kind;
            Queue(LearningSignalSource.AgentTaskCompleted, new LearningSignal
            {
                Source = LearningSignalSource.AgentTaskCompleted,
                Key = key,
                Summary = $"Agent task '{e.Kind}' completed ({e.Status}).",
                Succeeded = ok,
                Occurrences = ok ? BumpCount(key) : 1,
            });
            return Task.CompletedTask;
        }));

        _subscriptions.Add(_bus.Subscribe<ResearchCompletedEvent>((e, ct) =>
        {
            Queue(LearningSignalSource.ResearchCompleted, new LearningSignal
            {
                Source = LearningSignalSource.ResearchCompleted,
                Key = "research:" + e.RunId,
                Summary = $"Research run completed with {e.Sources} source(s) and {e.Citations} citation(s).",
                Succeeded = true,
                FromUntrustedContent = true,
                SourceRefs = new[] { e.RunId },
            });
            return Task.CompletedTask;
        }));

        _subscriptions.Add(_bus.Subscribe<UserFeedbackAppliedEvent>((e, ct) =>
        {
            Queue(LearningSignalSource.UserFeedback, new LearningSignal
            {
                Source = LearningSignalSource.UserFeedback,
                Key = "feedback:" + e.Kind.ToLowerInvariant(),
                Summary = $"User feedback '{e.Kind}' on {e.TargetType}.",
                UserAuthored = true,
            });
            return Task.CompletedTask;
        }));

        _subscriptions.Add(_bus.Subscribe<MemoryCurationProposalAppliedEvent>((e, ct) =>
        {
            Queue(LearningSignalSource.MemoryCurationApplied, new LearningSignal
            {
                Source = LearningSignalSource.MemoryCurationApplied,
                Key = "curation:" + e.ProposalType,
                Summary = $"Memory curation proposal applied ({e.ProposalType}; {e.AffectedCount} affected).",
                SourceRefs = new[] { e.ProposalId },
            });
            return Task.CompletedTask;
        }));

        _subscriptions.Add(_bus.Subscribe<SkillLearningProposalApprovedEvent>((e, ct) =>
        {
            Queue(LearningSignalSource.SkillLearningApproved, new LearningSignal
            {
                Source = LearningSignalSource.SkillLearningApproved,
                Key = "skill:" + e.SkillName,
                Summary = $"Skill draft '{e.SkillName}' was approved.",
                UserAuthored = true,
                SourceRefs = new[] { e.ProposalId },
            });
            return Task.CompletedTask;
        }));

        _subscriptions.Add(_bus.Subscribe<EvalRunCompletedEvent>((e, ct) =>
        {
            if (e.Failed <= 0) return Task.CompletedTask;
            Queue(LearningSignalSource.EvalRun, new LearningSignal
            {
                Source = LearningSignalSource.EvalRun,
                Key = $"eval:failed:{e.SuiteId}",
                Summary = $"Eval suite '{e.SuiteId}' had {e.Failed} failed case(s) of {e.Passed + e.Failed}.",
                Succeeded = false,
                SourceRefs = new[] { e.RunId },
            });
            return Task.CompletedTask;
        }));

        _subscriptions.Add(_bus.Subscribe<MemoryEditedEvent>((e, ct) =>
        {
            if (!e.Applied) return Task.CompletedTask;
            Queue(LearningSignalSource.PersonaProfileCorrection, new LearningSignal
            {
                Source = LearningSignalSource.PersonaProfileCorrection,
                Key = "profile:" + e.Action.ToLowerInvariant(),
                Summary = $"The user edited stored memory/profile ({e.Action}).",
                UserAuthored = true,
            });
            return Task.CompletedTask;
        }));

        _subscriptions.Add(_bus.Subscribe<UserProfileFactUpdatedEvent>((e, ct) =>
        {
            Queue(LearningSignalSource.PersonaProfileCorrection, new LearningSignal
            {
                Source = LearningSignalSource.PersonaProfileCorrection,
                Key = "profile-fact:" + e.Action.ToLowerInvariant(),
                Summary = $"The user updated a profile fact ({e.Action}).",
                UserAuthored = true,
            });
            return Task.CompletedTask;
        }));

        _subscriptions.Add(_bus.Subscribe<Conversation.ConversationExecutionCompleted>((e, ct) =>
        {
            Queue(LearningSignalSource.ChatCompleted, new LearningSignal
            {
                Source = LearningSignalSource.ChatCompleted,
                Key = "conversation:" + e.FinalMode.ToString().ToLowerInvariant(),
                Summary = $"A conversation completed via {e.FinalMode} ({e.Surface}).",
                SourceRefs = new[] { e.PlanId },
            });
            return Task.CompletedTask;
        }));

        _subscriptions.Add(_bus.Subscribe<AutomationRunCompletedEvent>((e, ct) =>
        {
            var ok = IsSuccess(e.Status);
            var key = "automation:" + e.AutomationName;
            Queue(LearningSignalSource.AutomationCompleted, new LearningSignal
            {
                Source = LearningSignalSource.AutomationCompleted,
                Key = key,
                Summary = $"Automation '{e.AutomationName}' completed ({e.Status}).",
                Succeeded = ok,
                Occurrences = ok ? BumpCount(key) : 1,
            });
            return Task.CompletedTask;
        }));

        return Task.CompletedTask;
    }

    public void OnChatSegmentDistilled(string conversationId, int memoriesSaved)
        => Queue(LearningSignalSource.ChatCompleted, new LearningSignal
        {
            Source = LearningSignalSource.ChatCompleted,
            Key = "chat:" + conversationId,
            Summary = $"A chat segment was distilled into {memoriesSaved} memory item(s).",
            ConversationId = conversationId,
        });

    internal void Queue(LearningSignalSource source, LearningSignal signal)
    {
        try
        {
            if (_disposed || !SafeEnabled()) return;
            if (!_learning.Policy.EnableAutomaticLearning) return;

            lock (_gate)
            {
                var now = DateTimeOffset.UtcNow;
                if (_lastRun.TryGetValue(source, out var last) && now - last < _learning.Policy.TriggerDebounce)
                    return;
                _lastRun[source] = now;
            }

            _ = Task.Run(async () =>
            {
                if (!await _runGate.WaitAsync(TimeSpan.FromSeconds(30), _cts.Token).ConfigureAwait(false)) return;
                try
                {
                    await _learning.AnalyzeAsync(new LearningRunRequest
                    {
                        Source = source,
                        Signals = new[] { signal },
                        CorrelationId = signal.CorrelationId,
                        TaskId = signal.TaskId,
                    }, _cts.Token).ConfigureAwait(false);
                }
                catch {                                                                              }
                finally { SafeRelease(); }
            }, CancellationToken.None);
        }
        catch {                                           }
    }

    private int BumpCount(string key)
    {
        lock (_gate)
        {
            _successCounts.TryGetValue(key, out var n);
            n++;
            if (_successCounts.Count > 256 && !_successCounts.ContainsKey(key))
                _successCounts.Clear();
            _successCounts[key] = n;
            return n;
        }
    }

    private static bool IsSuccess(string? status) =>
        status is not null &&
        (status.Contains("succe", StringComparison.OrdinalIgnoreCase) ||
         status.Contains("complete", StringComparison.OrdinalIgnoreCase) ||
         status.Equals("ok", StringComparison.OrdinalIgnoreCase));

    private bool SafeEnabled()
    {
        try { return _enabled(); } catch { return false; }
    }

    private void SafeRelease()
    {
        try { _runGate.Release(); }
        catch (ObjectDisposedException) { }
        catch (SemaphoreFullException) { }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_ingestion is not null)
        {
            try { _ingestion.ExtractionCompleted -= OnChatSegmentDistilled; } catch { }
        }
        try { _cts.Cancel(); } catch { }
        foreach (var s in _subscriptions)
        {
            try { s.Dispose(); } catch { }
        }
        _subscriptions.Clear();
        _cts.Dispose();
        _runGate.Dispose();
    }
}
