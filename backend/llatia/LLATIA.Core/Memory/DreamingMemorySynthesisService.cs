using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using LLATIA.Core.Agents;
using LLATIA.Core.Ai;
using LLATIA.Core.Artifacts;
using LLATIA.Core.Events;
using LLATIA.Core.Memory.Curator;
using LLATIA.Core.Memory.Feedback;
using LLATIA.Core.Memory.Profile;
using LLATIA.Core.Memory.Prompts;

namespace LLATIA.Core.Memory;

public sealed record DreamingMemorySynthesisOptions
{
    public bool EnableModelSynthesis { get; init; } = true;
    public bool EnableSummarySnapshots { get; init; } = true;
    public bool EnableCuratorScan { get; init; } = true;
    public bool RunAfterExtraction { get; init; } = true;
    public TimeSpan TriggerDebounce { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan RunTimeout { get; init; } = TimeSpan.FromMinutes(3);
    public int MaxMemoriesToScan { get; init; } = 240;
    public int MaxCandidatesToSend { get; init; } = 80;
    public int MaxProposalsPerRun { get; init; } = 60;
    public int SummaryMaxItems { get; init; } = 160;
}

public sealed record DreamingMemorySynthesisResult(
    string RunId,
    int MemoriesScanned,
    int ExpiredTouched,
    int SynthesisProposals,
    int CuratorProposals,
    string? SummaryArtifactId,
    string? Error = null)
{
    public bool Failed => Error is not null;
}

public interface IDreamingMemorySynthesisService
{
    Task<DreamingMemorySynthesisResult> RunOnceAsync(string? reason = null, CancellationToken ct = default);
}

public sealed class DreamingMemorySynthesisService : IHostedService, IDreamingMemorySynthesisService, IDisposable
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly MemoryStore _store;
    private readonly IMemoryPromptLibrary? _prompts;
    private readonly IAiEngine? _engine;
    private readonly IMemoryCurator? _curator;
    private readonly IUserFeedbackService? _feedback;
    private readonly IArtifactStore? _artifacts;
    private readonly IAgentTaskService? _tasks;
    private readonly IDomainEventBus? _bus;
    private readonly MemoryIngestionService? _ingestion;
    private readonly DreamingMemorySynthesisOptions _options;
    private readonly List<IDisposable> _subscriptions = new();
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private DateTimeOffset _lastQueued = DateTimeOffset.MinValue;
    private bool _disposed;

    public DreamingMemorySynthesisService(
        MemoryStore store,
        IMemoryPromptLibrary? prompts = null,
        IAiEngine? engine = null,
        IMemoryCurator? curator = null,
        IUserFeedbackService? feedback = null,
        IArtifactStore? artifacts = null,
        IAgentTaskService? tasks = null,
        IDomainEventBus? bus = null,
        MemoryIngestionService? ingestion = null,
        DreamingMemorySynthesisOptions? options = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _prompts = prompts;
        _engine = engine;
        _curator = curator;
        _feedback = feedback;
        _artifacts = artifacts;
        _tasks = tasks;
        _bus = bus;
        _ingestion = ingestion;
        _options = options ?? new DreamingMemorySynthesisOptions();
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_options.RunAfterExtraction && _ingestion is not null)
            _ingestion.ExtractionCompleted += OnExtractionCompleted;

        if (_bus is not null)
        {
            _subscriptions.Add(_bus.Subscribe<UserFeedbackAppliedEvent>((_, _) => { Queue("user feedback"); return Task.CompletedTask; }));
            _subscriptions.Add(_bus.Subscribe<MemoryEditedEvent>((e, _) => { if (e.Applied) Queue("memory edited"); return Task.CompletedTask; }));
            _subscriptions.Add(_bus.Subscribe<MemoryCurationProposalAppliedEvent>((_, _) => { Queue("curation applied"); return Task.CompletedTask; }));
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        return Task.CompletedTask;
    }

    private void OnExtractionCompleted(string conversationId, int memoriesSaved)
    {
        if (memoriesSaved > 0) Queue("memory extraction");
    }

    private void Queue(string reason)
    {
        try
        {
            if (_disposed) return;
            lock (_gate)
            {
                var now = DateTimeOffset.UtcNow;
                if (now - _lastQueued < _options.TriggerDebounce) return;
                _lastQueued = now;
            }

            _ = Task.Run(() => RunOnceAsync(reason, _stop.Token), CancellationToken.None);
        }
        catch { }
    }

    public async Task<DreamingMemorySynthesisResult> RunOnceAsync(string? reason = null, CancellationToken ct = default)
    {
        if (!await _runGate.WaitAsync(0, ct).ConfigureAwait(false))
            return new DreamingMemorySynthesisResult("dreaming-skipped", 0, 0, 0, 0, null, "already running");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (_options.RunTimeout > TimeSpan.Zero) timeout.CancelAfter(_options.RunTimeout);
        var token = timeout.Token;
        var runId = "dream_" + Guid.NewGuid().ToString("N")[..8];
        var correlation = runId;
        AgentTaskId? taskId = null;
        string? summaryArtifact = null;

        try
        {
            if (_tasks is not null)
            {
                var snap = _tasks.CreateTask(AgentTaskKind.MemoryMaintenance, "Dreaming memory synthesis", "DreamingMemory", correlation);
                taskId = snap.Id;
                _tasks.Start(taskId.Value, reason is null ? "Synthesizing memory" : "Synthesizing memory: " + reason);
                _tasks.SetPlan(taskId.Value, "Refresh long-term memory through review-gated Dreaming synthesis.", new[]
                {
                    new AgentTaskPlanStep("Load active memory", AgentTaskStepStatus.Running),
                    new AgentTaskPlanStep("Run synthesis planning"),
                    new AgentTaskPlanStep("Register review proposals"),
                    new AgentTaskPlanStep("Refresh memory summary"),
                    new AgentTaskPlanStep("Run deterministic curator scan"),
                });
            }

            token.ThrowIfCancellationRequested();
            var all = await _store.GetAllSemanticMemoriesAsync(token).ConfigureAwait(false);
            var records = all.Take(Math.Max(1, _options.MaxMemoriesToScan)).ToList();
            _tasks?.ReportProgress(taskId!.Value, $"Loaded {records.Count} memory row(s).", 15);
            _tasks?.UpdatePlanStep(taskId!.Value, 0, AgentTaskStepStatus.Completed);

            var expired = await _store.CleanupExpiredAsync(token).ConfigureAwait(false);
            var synthesisCreated = 0;
            if (_options.EnableModelSynthesis)
            {
                _tasks?.UpdatePlanStep(taskId!.Value, 1, AgentTaskStepStatus.Running);
                var plan = await TryRunModelSynthesisAsync(records, runId, correlation, token).ConfigureAwait(false);
                if (plan is not null && _curator is not null)
                {
                    var proposals = DreamingSynthesisMapper.ToCurationProposals(plan, runId, correlation)
                        .Take(Math.Max(1, _options.MaxProposalsPerRun)).ToList();
                    _tasks?.UpdatePlanStep(taskId!.Value, 2, AgentTaskStepStatus.Running);
                    synthesisCreated = _curator.RegisterExternalProposals(proposals, _options.MaxProposalsPerRun).Count;
                }
                _tasks?.UpdatePlanStep(taskId!.Value, 1, AgentTaskStepStatus.Completed);
                _tasks?.UpdatePlanStep(taskId!.Value, 2, AgentTaskStepStatus.Completed, $"{synthesisCreated} proposal(s)");
            }
            else
            {
                _tasks?.UpdatePlanStep(taskId!.Value, 1, AgentTaskStepStatus.Skipped);
                _tasks?.UpdatePlanStep(taskId!.Value, 2, AgentTaskStepStatus.Skipped);
            }

            if (_options.EnableSummarySnapshots)
            {
                _tasks?.UpdatePlanStep(taskId!.Value, 3, AgentTaskStepStatus.Running);
                summaryArtifact = await WriteSummarySnapshotAsync(records, runId, correlation, taskId, token).ConfigureAwait(false);
                _tasks?.UpdatePlanStep(taskId!.Value, 3, AgentTaskStepStatus.Completed, summaryArtifact is null ? "no artifact" : summaryArtifact);
                if (summaryArtifact is not null && taskId is { } t)
                    _tasks?.AddArtifact(t, new AgentTaskArtifactRef("artifact", "Memory summary snapshot", summaryArtifact, "text/markdown"));
            }

            var curatorCreated = 0;
            if (_options.EnableCuratorScan && _curator is not null)
            {
                _tasks?.UpdatePlanStep(taskId!.Value, 4, AgentTaskStepStatus.Running);
                var curation = await _curator.ScanAsync(new MemoryCurationRequest
                {
                    DryRun = true,
                    MaxScan = _options.MaxMemoriesToScan,
                    MaxProposals = _options.MaxProposalsPerRun,
                    Source = "DreamingMemory",
                    CorrelationId = correlation,
                    TaskId = taskId?.ToString(),
                }, token).ConfigureAwait(false);
                curatorCreated = curation.ProposalsCreated;
                _tasks?.UpdatePlanStep(taskId!.Value, 4, AgentTaskStepStatus.Completed, $"{curatorCreated} proposal(s)");
            }

            var result = new DreamingMemorySynthesisResult(runId, records.Count, expired, synthesisCreated, curatorCreated, summaryArtifact);
            _tasks?.Complete(taskId!.Value,
                $"Dreaming complete: {records.Count} scanned, {synthesisCreated + curatorCreated} proposal(s), {expired} expired item(s) touched.");
            return result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _tasks?.Fail(taskId!.Value, "Dreaming memory synthesis cancelled.");
            return new DreamingMemorySynthesisResult(runId, 0, 0, 0, 0, summaryArtifact, "cancelled");
        }
        catch (Exception ex)
        {
            var message = SecretRedactor.Redact(ex.Message) ?? ex.GetType().Name;
            _tasks?.Fail(taskId!.Value, "Dreaming memory synthesis failed.", message);
            return new DreamingMemorySynthesisResult(runId, 0, 0, 0, 0, summaryArtifact, message);
        }
        finally
        {
            _runGate.Release();
        }
    }

    private async Task<MemorySynthesisPlan?> TryRunModelSynthesisAsync(
        IReadOnlyList<SemanticMemoryRecord> records,
        string runId,
        string correlation,
        CancellationToken ct)
    {
        if (_prompts is null || !_prompts.IsAvailable(MemoryPromptId.Synthesizer)) return null;
        if (_engine is null || !_engine.IsReady) return null;

        var active = records.Where(r => !DreamingMemoryContext.IsExcludedRecord(r, FeedbackFor(r))).ToList();
        var candidates = active
            .Where(r => string.Equals(r.ExtractionVersion, "memory-extractor.v1", StringComparison.OrdinalIgnoreCase)
                        || r.CreatedUtc >= DateTime.UtcNow.AddDays(-14))
            .Take(_options.MaxCandidatesToSend).ToList();

        var rendered = _prompts.TryRender(MemoryPromptId.Synthesizer, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["current_date"] = DateTime.UtcNow.ToString("yyyy-MM-dd"),
            ["existing_memories_json"] = JsonSerializer.Serialize(active.Take(_options.MaxMemoriesToScan).Select(ToMemoryDto), Json),
            ["candidates_json"] = JsonSerializer.Serialize(candidates.Select(ToMemoryDto), Json),
            ["user_controls_json"] = DreamingMemoryContext.BuildSummaryValues(records, FeedbackFor, maxItems: _options.SummaryMaxItems)["user_controls_json"],
            ["curator_policy_json"] = "{\"proposalOnly\":true,\"maxProposals\":" + _options.MaxProposalsPerRun + ",\"source\":\"DreamingMemory\"}",
        });
        if (string.IsNullOrWhiteSpace(rendered)) return null;

        var raw = await _engine.CompleteAsync(new AiChatRequest
        {
            Messages = new[] { new ChatMessage(ChatRole.User, rendered!) },
            SystemPrompt = null,
            ResetConversation = true,
            Sampling = new AiSamplingOptions { Temperature = 0.1f, TopP = 0.9f, MaxTokens = 768 },
        }, ct).ConfigureAwait(false);

        return DreamingMemoryJson.ParseSynthesisPlan(raw);
    }

    private async Task<string?> WriteSummarySnapshotAsync(
        IReadOnlyList<SemanticMemoryRecord> records,
        string runId,
        string correlation,
        AgentTaskId? taskId,
        CancellationToken ct)
    {
        if (_artifacts is null) return null;
        var values = DreamingMemoryContext.BuildSummaryValues(records, FeedbackFor, maxItems: _options.SummaryMaxItems);
        string body;

        if (_prompts is not null && _prompts.IsAvailable(MemoryPromptId.Summary) && _engine is { IsReady: true })
        {
            var rendered = _prompts.TryRender(MemoryPromptId.Summary, values);
            body = string.IsNullOrWhiteSpace(rendered)
                ? BuildDeterministicSummary(values)
                : await _engine.CompleteAsync(new AiChatRequest
                {
                    Messages = new[] { new ChatMessage(ChatRole.User, rendered!) },
                    SystemPrompt = null,
                    ResetConversation = true,
                    Sampling = new AiSamplingOptions { Temperature = 0.1f, TopP = 0.9f, MaxTokens = 512 },
                }, ct).ConfigureAwait(false);
        }
        else
        {
            body = BuildDeterministicSummary(values);
        }

        var artifact = _artifacts.CreateText(
            ArtifactKind.Report,
            "Memory summary snapshot " + runId,
            body,
            new ArtifactSource(ArtifactSourceType.Task, taskId?.ToString()),
            taskId: taskId?.ToString(),
            correlationId: correlation,
            description: "Dreaming memory summary snapshot.",
            tags: new[] { "memory", "dreaming", "summary" });
        return artifact?.Id;
    }

    private FeedbackSummary? FeedbackFor(SemanticMemoryRecord record)
    {
        try { return _feedback?.Summarize(UserFeedbackTargetType.Memory, record.Id.ToString()); }
        catch { return null; }
    }

    private static object ToMemoryDto(SemanticMemoryRecord r) => new
    {
        id = r.Id.ToString(),
        key = string.IsNullOrWhiteSpace(r.Key) ? null : r.Key,
        content = r.Content,
        kind = r.Kind.ToString(),
        layer = r.Layer.ToString(),
        confidence = Math.Round(r.Confidence, 3),
        importance = Math.Round(r.Importance, 3),
        trust = r.Trust.ToString(),
        validUntil = r.ExpiresUtc?.ToString("yyyy-MM-dd"),
        tags = r.Tags is { Count: > 0 } ? r.Tags.Take(12).ToArray() : null,
    };

    private static string BuildDeterministicSummary(IReadOnlyDictionary<string, string> values)
    {
        return "# Memory Summary Snapshot\n\n" +
               "- Generated: " + DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss 'UTC'") + "\n" +
               "- Active memory data: `" + Clip(values.TryGetValue("active_memories_json", out var a) ? a : "[]", 1200) + "`\n" +
               "- User controls: `" + Clip(values.TryGetValue("user_controls_json", out var u) ? u : "{}", 800) + "`\n";
    }

    private static string Clip(string text, int max)
        => text.Length <= max ? text : text[..max] + "...";

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_ingestion is not null)
        {
            try { _ingestion.ExtractionCompleted -= OnExtractionCompleted; } catch { }
        }
        try { _stop.Cancel(); } catch { }
        foreach (var s in _subscriptions)
        {
            try { s.Dispose(); } catch { }
        }
        _subscriptions.Clear();
        _stop.Dispose();
        _runGate.Dispose();
    }
}
