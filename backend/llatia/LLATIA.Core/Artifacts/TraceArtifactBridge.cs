
using System;
using System.Collections.Generic;
using System.Linq;
using LLATIA.Core.Agents;
using LLATIA.Core.Automations;
using LLATIA.Core.Browser;
using LLATIA.Core.Permissions;

namespace LLATIA.Core.Artifacts;

public sealed class TraceArtifactBridge : IDisposable
{
    private readonly IArtifactStore _artifacts;
    private readonly ITraceStore _traces;
    private readonly IAgentTaskService? _tasks;
    private readonly IToolPermissionService? _permissions;
    private readonly IBrowserAutomationService? _browser;
    private readonly IAutomationScheduler? _scheduler;

    private readonly object _gate = new();
    private readonly Dictionary<string, int> _taskEventsSeen = new();
    private readonly HashSet<Guid> _seenScreenshots = new();
    private readonly HashSet<Guid> _seenRuns = new();
    private bool _started, _disposed;

    public TraceArtifactBridge(IArtifactStore artifacts, ITraceStore traces,
        IAgentTaskService? tasks = null, IToolPermissionService? permissions = null,
        IBrowserAutomationService? browser = null, IAutomationScheduler? scheduler = null)
    {
        _artifacts = artifacts ?? throw new ArgumentNullException(nameof(artifacts));
        _traces = traces ?? throw new ArgumentNullException(nameof(traces));
        _tasks = tasks;
        _permissions = permissions;
        _browser = browser;
        _scheduler = scheduler;
    }

    public void Start()
    {
        if (_started) return;
        _started = true;
        if (_tasks is not null) { _tasks.TaskCreated += OnTaskCreated; _tasks.TaskUpdated += OnTaskUpdated; }
        if (_permissions is not null) _permissions.AuditAdded += OnPermissionAudit;
        if (_browser is not null) _browser.Changed += OnBrowserChanged;
        if (_scheduler is not null) _scheduler.Changed += OnSchedulerChanged;
    }

    private void OnTaskCreated(AgentTaskSnapshot s)
    {
        var id = s.Id.ToString();
        _traces.EnsureTrace(id, s.Title, TraceSourceType.Task, taskId: id, correlationId: s.CorrelationId);
        SyncTaskEvents(s);
    }

    private void OnTaskUpdated(AgentTaskSnapshot s) => SyncTaskEvents(s);

    private void SyncTaskEvents(AgentTaskSnapshot s)
    {
        var id = s.Id.ToString();
        int seen;
        lock (_gate) _taskEventsSeen.TryGetValue(id, out seen);
        var events = s.Events;
        for (var i = seen; i < events.Count; i++)
        {
            var e = events[i];
            var (type, sev) = MapTaskEvent(e.Type);
            _traces.Append(id, type, e.Message, sev, taskId: id, correlationId: s.CorrelationId);
        }
        lock (_gate) _taskEventsSeen[id] = events.Count;
    }

    private void OnPermissionAudit(ToolPermissionAuditEntry e)
    {
        var traceId = string.IsNullOrEmpty(e.TaskId) ? "permissions" : e.TaskId!;
        if (string.IsNullOrEmpty(e.TaskId))
            _traces.EnsureTrace(traceId, "Permission decisions", TraceSourceType.Permission, sourceId: "permissions");
        var sev = e.Decision == ToolPermissionDecision.Deny ? TraceSeverity.Warning : TraceSeverity.Info;
        _traces.Append(traceId, TraceEventType.ToolPermissionDecided,
            $"{e.Category} {e.Decision}: {e.ResourceSummary}", sev, detail: e.Note, taskId: e.TaskId, correlationId: e.CorrelationId);
    }

    private void OnBrowserChanged()
    {
        if (_browser is null) return;
        IReadOnlyList<BrowserAutomationScreenshot> shots;
        try { shots = _browser.RecentScreenshots; } catch { return; }
        foreach (var shot in shots)
        {
            lock (_gate) { if (!_seenScreenshots.Add(shot.Id)) continue; }
            var title = $"Screenshot {(string.IsNullOrEmpty(shot.Url) ? "(session)" : shot.Url)}";
            var art = _artifacts.CreateBytes(ArtifactKind.Screenshot, title, shot.Data, shot.ContentType,
                new ArtifactSource(ArtifactSourceType.Browser), retention: ArtifactRetentionPolicy.Default);
            _traces.EnsureTrace("browser", "Browser automation", TraceSourceType.Browser, sourceId: "browser");
            _traces.Append("browser", TraceEventType.BrowserActionCompleted, title, TraceSeverity.Info, artifactId: art?.Id);
        }
    }

    private void OnSchedulerChanged()
    {
        if (_scheduler is null) return;
        IReadOnlyList<AutomationRun> runs;
        try { runs = _scheduler.RecentRuns; } catch { return; }
        foreach (var run in runs)
        {
            if (run.FinishedUtc is null) continue;
            lock (_gate) { if (!_seenRuns.Add(run.Id)) continue; }

            var traceId = string.IsNullOrEmpty(run.AgentTaskId) ? "automations" : run.AgentTaskId!;
            if (string.IsNullOrEmpty(run.AgentTaskId))
                _traces.EnsureTrace(traceId, "Automations", TraceSourceType.Automation, sourceId: "automations");

            var body = run.Error?.Message ?? run.Summary ?? "(no summary)";
            var art = _artifacts.CreateText(ArtifactKind.AutomationRunSummary, $"{run.AutomationName} — {run.Status}", body,
                new ArtifactSource(ArtifactSourceType.Automation, run.AutomationName), taskId: run.AgentTaskId);
            var sev = run.Status == AutomationRunStatus.Failed ? TraceSeverity.Error
                    : run.Status == AutomationRunStatus.Skipped ? TraceSeverity.Warning : TraceSeverity.Info;
            _traces.Append(traceId, TraceEventType.AutomationRunStarted, $"{run.AutomationName}: {run.Status}", sev,
                artifactId: art?.Id, taskId: run.AgentTaskId);
        }
    }

    private static (TraceEventType Type, TraceSeverity Severity) MapTaskEvent(AgentTaskEventType t) => t switch
    {
        AgentTaskEventType.Created => (TraceEventType.TaskCreated, TraceSeverity.Info),
        AgentTaskEventType.Started => (TraceEventType.TaskStarted, TraceSeverity.Info),
        AgentTaskEventType.PhaseChanged => (TraceEventType.TaskPhaseChanged, TraceSeverity.Info),
        AgentTaskEventType.SourceUsed => (TraceEventType.Info, TraceSeverity.Info),
        AgentTaskEventType.ToolCalled => (TraceEventType.ToolCallStarted, TraceSeverity.Info),
        AgentTaskEventType.ArtifactCreated => (TraceEventType.ArtifactCreated, TraceSeverity.Info),
        AgentTaskEventType.Progress => (TraceEventType.Info, TraceSeverity.Info),
        AgentTaskEventType.Warning => (TraceEventType.Warning, TraceSeverity.Warning),
        AgentTaskEventType.Error => (TraceEventType.Error, TraceSeverity.Error),
        AgentTaskEventType.Completed => (TraceEventType.Completed, TraceSeverity.Info),
        AgentTaskEventType.Cancelled => (TraceEventType.Cancelled, TraceSeverity.Warning),
        _ => (TraceEventType.Info, TraceSeverity.Info)
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_tasks is not null) { _tasks.TaskCreated -= OnTaskCreated; _tasks.TaskUpdated -= OnTaskUpdated; }
        if (_permissions is not null) _permissions.AuditAdded -= OnPermissionAudit;
        if (_browser is not null) _browser.Changed -= OnBrowserChanged;
        if (_scheduler is not null) _scheduler.Changed -= OnSchedulerChanged;
    }
}
