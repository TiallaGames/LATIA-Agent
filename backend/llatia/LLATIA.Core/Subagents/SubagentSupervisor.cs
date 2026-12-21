
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Agentic;
using LLATIA.Core.Agents;
using LLATIA.Core.Ai;
using LLATIA.Core.Skills;

namespace LLATIA.Core.Subagents;

public sealed class SubagentSupervisor : ISubagentSupervisor
{
    private const int MaxInvocations = 50;
    private static readonly AsyncLocal<int> _depth = new();

    private readonly object _gate = new();
    private readonly SubagentConfigStore _store;
    private readonly Func<IReadOnlyList<IAgenticTool>> _availableTools;
    private readonly Func<IAiEngine> _completionFactory;
    private readonly AgenticSearchOptions _baseOptions;
    private readonly IAgentTaskService? _tasks;
    private readonly IAgentSkillService? _skills;
    private readonly SemaphoreSlim _concurrency;

    private bool _enabled;
    private Dictionary<SubagentId, SubagentDefinition> _defs = new();
    private List<string> _errors = new();
    private readonly HashSet<SubagentId> _userDisabled = new();
    private readonly Dictionary<SubagentId, SubagentStatus> _status = new();
    private readonly Dictionary<SubagentId, SubagentError?> _lastError = new();
    private readonly Dictionary<SubagentId, Guid?> _current = new();
    private readonly Dictionary<Guid, CancellationTokenSource> _running = new();
    private readonly List<SubagentInvocation> _history = new();

    public event Action? Changed;

    public SubagentSupervisor(
        SubagentConfigStore store,
        Func<IReadOnlyList<IAgenticTool>> availableTools,
        Func<IAiEngine> completionFactory,
        AgenticSearchOptions baseOptions,
        IAgentTaskService? tasks = null,
        IAgentSkillService? skills = null,
        int maxConcurrent = 1)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _availableTools = availableTools ?? throw new ArgumentNullException(nameof(availableTools));
        _completionFactory = completionFactory ?? throw new ArgumentNullException(nameof(completionFactory));
        _baseOptions = baseOptions ?? throw new ArgumentNullException(nameof(baseOptions));
        _tasks = tasks;
        _skills = skills;
        _concurrency = new SemaphoreSlim(Math.Clamp(maxConcurrent, 1, 4));
        Reload();
    }

    public bool Enabled
    {
        get { lock (_gate) return _enabled; }
        set { lock (_gate) _enabled = value; Raise(); }
    }

    public IReadOnlyList<Subagent> Subagents
    {
        get { lock (_gate) return _defs.Values.OrderBy(d => d.Role.ToString(), StringComparer.Ordinal).Select(ToSnapshot).ToArray(); }
    }

    public IReadOnlyList<string> Errors { get { lock (_gate) return _errors.ToArray(); } }

    public Subagent? GetSubagent(SubagentId id)
    {
        lock (_gate) return _defs.TryGetValue(id, out var d) ? ToSnapshot(d) : null;
    }

    public SubagentStatus GetSubagentStatus(SubagentId id)
    {
        lock (_gate)
        {
            if (!_defs.TryGetValue(id, out var d)) return SubagentStatus.Offline;
            return EffectiveStatus(d);
        }
    }

    public Subagent? SelectSubagent(string taskKindOrHint, string userRequest)
    {
        var hint = ((taskKindOrHint ?? "") + " " + (userRequest ?? "")).ToLowerInvariant();
        var role = hint switch
        {
            _ when hint.Contains("memory") || hint.Contains("consolidat") => SubagentRole.MemoryCurator,
            _ when hint.Contains("diagnos") || hint.Contains("troubleshoot") || hint.Contains("debug") => SubagentRole.Diagnostics,
            _ when hint.Contains("unity") || hint.Contains("companion") || hint.Contains("game") || hint.Contains("animation") => SubagentRole.UnityDirector,
            _ when hint.Contains("web") || hint.Contains("news") || hint.Contains("latest") || hint.Contains("online") => SubagentRole.WebResearch,
            _ when hint.Contains("research") || hint.Contains("investigate") => SubagentRole.Research,
            _ => SubagentRole.Research
        };
        lock (_gate)
        {
            var def = _defs.Values.FirstOrDefault(d => d.Role == role && IsEnabled(d))
                   ?? _defs.Values.FirstOrDefault(IsEnabled);
            return def is null ? null : ToSnapshot(def);
        }
    }

    public void SetEnabled(SubagentId id, bool enabled)
    {
        lock (_gate) { if (enabled) _userDisabled.Remove(id); else _userDisabled.Add(id); }
        Raise();
    }

    public void Reload()
    {
        var configs = _store.Load(out var errors);
        lock (_gate)
        {
            _errors = errors.ToList();
            var map = new Dictionary<SubagentId, SubagentDefinition>();
            foreach (var d in BuiltInSubagents.All) map[d.Id] = d;
            foreach (var d in configs) map[d.Id] = d;
            _defs = map;
        }
        Raise();
    }

    public IReadOnlyList<SubagentInvocation> GetRecentInvocations(int max = 50)
    {
        lock (_gate)
        {
            var take = Math.Clamp(max, 1, MaxInvocations);
            var n = _history.Count;
            var slice = new SubagentInvocation[Math.Min(take, n)];
            for (var i = 0; i < slice.Length; i++) slice[i] = _history[n - 1 - i];
            return slice;
        }
    }

    public void CancelInvocation(Guid invocationId)
    {
        CancellationTokenSource? cts;
        lock (_gate) _running.TryGetValue(invocationId, out cts);
        try { cts?.Cancel(); } catch { }
    }

    public IReadOnlyList<IAgenticTool> GetAgenticTools()
    {
        lock (_gate) { if (!_enabled) return Array.Empty<IAgenticTool>(); }
        return new IAgenticTool[] { new DelegateToSubagentTool(this) };
    }

    public async Task<SubagentResult> InvokeSubagent(SubagentId id, SubagentRequest request, CancellationToken cancellationToken = default)
    {
        SubagentDefinition? def;
        bool enabled;
        lock (_gate) { _defs.TryGetValue(id, out def); enabled = _enabled; }

        var invId = Guid.NewGuid();
        if (!enabled) return SubagentResult.Fail(id, invId, "The Multi-Agent Supervisor is disabled.");
        if (def is null) return SubagentResult.Fail(id, invId, "Subagent not found.");
        lock (_gate) { if (!IsEnabled(def)) return SubagentResult.Fail(id, invId, "Subagent is disabled."); }

        if (_depth.Value >= 1)
            return SubagentResult.Fail(id, invId, "Recursive subagent delegation is not allowed (max depth 1).");

        var state = new InvocationState(invId, def, Summarize(request.UserRequest));
        AddHistory(state);
        SetStatus(def.Id, SubagentStatus.Busy, null, invId);

        if (!await _concurrency.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false))
        {
            Finish(state, SubagentStatus.Failed, new SubagentError("Busy: concurrent subagent limit reached."));
            SetStatus(def.Id, SubagentStatus.Available, state.Error, null);
            return SubagentResult.Fail(id, invId, "Concurrent subagent limit reached. Try again shortly.");
        }

        _depth.Value++;
        var invCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_gate) _running[invId] = invCts;

        AgentTaskId? taskId = null;
        if (_tasks is not null)
        {
            taskId = _tasks.CreateTask(AgentTaskKind.AgenticSearch, $"Subagent {def.Name}: {Summarize(request.UserRequest)}", "Subagent").Id;
            state.TaskId = taskId.Value.ToString();
            _tasks.AddSource(taskId.Value, new AgentTaskSource("subagent", $"{def.Id} ({def.Role})"));
            _tasks.Start(taskId.Value, "SubagentSelected");
        }
        Emit(state, "SubagentStarted", $"role={def.Role}");

        IAiEngine? completion = null;
        AgenticSearchEngine? engine = null;
        try
        {
            completion = _completionFactory();
            if (!completion.IsReady)
                return FailInvocation(state, taskId, "No model is loaded — load a model before running a subagent.");

            var available = _availableTools().ToDictionary(t => t.Name, t => t, StringComparer.OrdinalIgnoreCase);
            var allowed = new List<IAgenticTool>();
            foreach (var name in def.AllowedTools)
            {
                if (available.TryGetValue(name, out var tool)) allowed.Add(new SubagentToolWrapper(tool, taskId, _tasks, state, this));
                else Emit(state, "ToolUnavailable", name);
            }

            var options = _baseOptions with { MaxIterations = def.Budget.MaxIterations };
            var registry = new AgenticToolRegistry(allowed, options);
            engine = new AgenticSearchEngine(completion, registry, options, ownsCompletionEngine: true, agentTasks: null, skills: null);

            var aiReq = new AiChatRequest
            {
                Messages = new[] { new ChatMessage(ChatRole.User, request.UserRequest) },
                SystemPrompt = BuildSystemPrompt(def, request),
                Sampling = new AiSamplingOptions { MaxTokens = def.Budget.MaxTokens },
                ResetConversation = true
            };

            if (taskId is { } tg) _tasks!.SetPhase(tg, AgentTaskPhase.Generating, "Subagent reasoning");

            using var runCts = CancellationTokenSource.CreateLinkedTokenSource(invCts.Token);
            runCts.CancelAfter(TimeSpan.FromSeconds(def.Budget.TimeoutSeconds));

            string text;
            try
            {
                text = await engine.CompleteAsync(aiReq, runCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return FailInvocation(state, taskId, "Cancelled.");
            }
            catch (OperationCanceledException)
            {
                return FailInvocation(state, taskId, $"Subagent timed out after {def.Budget.TimeoutSeconds}s.");
            }

            text = text.Trim();
            Emit(state, "SubagentCompleted", $"{text.Length} chars");
            if (taskId is { } tc) _tasks!.Complete(tc, $"Subagent {def.Name} finished ({text.Length} chars)");
            Finish(state, SubagentStatus.Available, null, text);
            SetStatus(def.Id, SubagentStatus.Available, null, null);

            return new SubagentResult { Success = true, SubagentId = id, InvocationId = invId, Text = text, Status = SubagentStatus.Available };
        }
        catch (Exception ex)
        {
            return FailInvocation(state, taskId, "Subagent failed.", ex.Message);
        }
        finally
        {
            _depth.Value--;
            lock (_gate) _running.Remove(invId);
            try { invCts.Dispose(); } catch { }
            _concurrency.Release();
            if (engine is not null) await SafeDisposeAsync(engine).ConfigureAwait(false);
            else await SafeDisposeAsync(completion).ConfigureAwait(false);
            Raise();
        }
    }

    private SubagentResult FailInvocation(InvocationState state, AgentTaskId? taskId, string message, string? detail = null)
    {
        var err = new SubagentError(message, detail);
        Emit(state, "SubagentFailed", message);
        if (taskId is { } t) _tasks!.Fail(t, message, detail);
        Finish(state, SubagentStatus.Failed, err);
        SetStatus(state.Definition.Id, SubagentStatus.Failed, err, null);
        return SubagentResult.Fail(state.Definition.Id, state.Id, message, detail);
    }

    private string BuildSystemPrompt(SubagentDefinition def, SubagentRequest request)
    {
        var sb = new StringBuilder();
        sb.Append("You are ").Append(def.Name).Append(", a specialized ").Append(def.Role).Append(" subagent for LLATIA.\n");
        if (!string.IsNullOrWhiteSpace(def.Instructions)) sb.Append(def.Instructions).Append('\n');
        if (!string.IsNullOrWhiteSpace(request.TaskSummary)) sb.Append("\nTask context: ").Append(Clip(request.TaskSummary!, 800)).Append('\n');
        if (!string.IsNullOrWhiteSpace(request.Context)) sb.Append("Additional context: ").Append(Clip(request.Context!, 800)).Append('\n');
        sb.Append("\nUse ONLY the tools provided to you. Be concise; when finished, give a clear final answer.");
        return Clip(sb.ToString(), 4000);
    }

    private bool IsEnabled(SubagentDefinition d) { return d.Enabled && !_userDisabled.Contains(d.Id); }

    private SubagentStatus EffectiveStatus(SubagentDefinition d)
    {
        if (!IsEnabled(d)) return SubagentStatus.Disabled;
        return _status.TryGetValue(d.Id, out var s) && s is SubagentStatus.Busy or SubagentStatus.Failed ? s : SubagentStatus.Available;
    }

    private Subagent ToSnapshot(SubagentDefinition d)
    {
        _lastError.TryGetValue(d.Id, out var err);
        _current.TryGetValue(d.Id, out var cur);
        return new Subagent { Definition = d, Status = EffectiveStatus(d), LastError = err, CurrentInvocationId = cur };
    }

    private void SetStatus(SubagentId id, SubagentStatus status, SubagentError? error, Guid? current)
    {
        lock (_gate) { _status[id] = status; _lastError[id] = error; _current[id] = current; }
        Raise();
    }

    private void AddHistory(InvocationState state)
    {
        lock (_gate)
        {
            _history.Add(state.Snapshot());
            if (_history.Count > MaxInvocations) _history.RemoveRange(0, _history.Count - MaxInvocations);
        }
        Raise();
    }

    private void Emit(InvocationState state, string type, string message)
    {
        state.Events.Add(new SubagentEvent(type, message));
        ReplaceHistory(state);
    }

    private void Finish(InvocationState state, SubagentStatus status, SubagentError? error, string? resultText = null)
    {
        state.Status = status;
        state.Error = error;
        state.FinishedUtc = DateTimeOffset.UtcNow;
        if (resultText is not null) state.ResultSummary = Summarize(resultText);
        ReplaceHistory(state);
    }

    private void ReplaceHistory(InvocationState state)
    {
        lock (_gate)
        {
            var idx = _history.FindIndex(h => h.Id == state.Id);
            if (idx >= 0) _history[idx] = state.Snapshot();
        }
        Raise();
    }

    internal void EmitToolCall(InvocationState state, string toolName) => Emit(state, "SubagentToolCalled", toolName);

    private static string Summarize(string s) => Clip(s.Replace('\n', ' ').Trim(), 120);
    private static string Clip(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    private static async Task SafeDisposeAsync(IAiEngine? e) { if (e is not null) { try { await e.DisposeAsync().ConfigureAwait(false); } catch { } } }

    private void Raise() { try { Changed?.Invoke(); } catch { } }

    internal sealed class InvocationState
    {
        public Guid Id { get; }
        public SubagentDefinition Definition { get; }
        public string RequestSummary { get; }
        public SubagentStatus Status = SubagentStatus.Busy;
        public string? TaskId;
        public string? ResultSummary;
        public SubagentError? Error;
        public DateTimeOffset StartedUtc = DateTimeOffset.UtcNow;
        public DateTimeOffset? FinishedUtc;
        public List<SubagentEvent> Events { get; } = new();

        public InvocationState(Guid id, SubagentDefinition def, string requestSummary)
        {
            Id = id; Definition = def; RequestSummary = requestSummary;
            Events.Add(new SubagentEvent("SubagentSelected", $"{def.Id} ({def.Role})"));
        }

        public SubagentInvocation Snapshot() => new()
        {
            Id = Id,
            SubagentId = Definition.Id,
            SubagentName = Definition.Name,
            Role = Definition.Role,
            Status = Status,
            RequestSummary = RequestSummary,
            AgentTaskId = TaskId,
            ResultSummary = ResultSummary,
            Error = Error,
            StartedUtc = StartedUtc,
            FinishedUtc = FinishedUtc,
            Events = Events.ToArray(),
        };
    }
}

internal sealed class SubagentToolWrapper : IAgenticTool
{
    private readonly IAgenticTool _inner;
    private readonly AgentTaskId? _taskId;
    private readonly IAgentTaskService? _tasks;
    private readonly SubagentSupervisor.InvocationState _state;
    private readonly SubagentSupervisor _supervisor;

    public SubagentToolWrapper(IAgenticTool inner, AgentTaskId? taskId, IAgentTaskService? tasks, SubagentSupervisor.InvocationState state, SubagentSupervisor supervisor)
    {
        _inner = inner; _taskId = taskId; _tasks = tasks; _state = state; _supervisor = supervisor;
    }

    public string Name => _inner.Name;
    public ToolDefinition Definition => _inner.Definition;

    public System.Threading.Tasks.Task<string> InvokeAsync(System.Text.Json.JsonElement arguments, CancellationToken cancellationToken = default)
    {
        if (_taskId is { } t && _tasks is not null) _tasks.ToolCalled(t, _inner.Name);
        _supervisor.EmitToolCall(_state, _inner.Name);
        return _inner.InvokeAsync(arguments, cancellationToken);
    }
}

internal sealed class DelegateToSubagentTool : IAgenticTool
{
    private readonly ISubagentSupervisor _supervisor;
    public DelegateToSubagentTool(ISubagentSupervisor supervisor) => _supervisor = supervisor;

    public string Name => "delegate_to_subagent";
    public ToolDefinition Definition => new(
        Name,
        "Delegate a bounded task to a specialized subagent (e.g. research-agent, diagnostics-agent). Returns the subagent's answer. Cannot be nested.",
        new[]
        {
            new ToolParameter("subagent_id", "string", "The subagent id (e.g. research-agent).", Required: true),
            new ToolParameter("request", "string", "The task/question for the subagent.", Required: true),
        });

    public async System.Threading.Tasks.Task<string> InvokeAsync(System.Text.Json.JsonElement arguments, CancellationToken cancellationToken = default)
    {
        var id = SubagentId.From(ToolArgs.GetString(arguments, "subagent_id"));
        var request = ToolArgs.GetString(arguments, "request").Trim();
        if (id.IsEmpty || request.Length == 0) return "delegate_to_subagent: 'subagent_id' and 'request' are required.";
        var result = await _supervisor.InvokeSubagent(id, new SubagentRequest { UserRequest = request }, cancellationToken).ConfigureAwait(false);
        return result.Success ? result.Text : $"[subagent '{id}' failed] {result.Error?.Message}";
    }
}
