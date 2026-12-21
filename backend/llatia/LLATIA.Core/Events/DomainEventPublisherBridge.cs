
using System;
using System.Collections.Generic;
using LLATIA.Core.Agents;
using LLATIA.Core.Ai;
using LLATIA.Core.Artifacts;
using LLATIA.Core.Automations;
using LLATIA.Core.Browser;
using LLATIA.Core.Memory;
using LLATIA.Core.Permissions;

namespace LLATIA.Core.Events;

public sealed class DomainEventPublisherBridge : IDisposable
{
    private readonly IDomainEventBus _bus;
    private readonly IAgentTaskService? _tasks;
    private readonly IToolPermissionService? _permissions;
    private readonly EngineLifecycleManager? _engine;
    private readonly IAutomationScheduler? _scheduler;
    private readonly IBrowserAutomationService? _browser;
    private readonly IArtifactStore? _artifacts;
    private readonly MemoryIngestionService? _ingestion;

    private readonly object _gate = new();
    private readonly HashSet<Guid> _completedTasks = new();
    private readonly HashSet<Guid> _startedRuns = new();
    private readonly HashSet<Guid> _completedRuns = new();
    private readonly HashSet<Guid> _seenShots = new();
    private readonly HashSet<string> _seenArtifacts = new(StringComparer.Ordinal);
    private bool _started, _disposed;

    public DomainEventPublisherBridge(
        IDomainEventBus bus,
        IAgentTaskService? tasks = null,
        IToolPermissionService? permissions = null,
        EngineLifecycleManager? engine = null,
        IAutomationScheduler? scheduler = null,
        IBrowserAutomationService? browser = null,
        IArtifactStore? artifacts = null,
        MemoryIngestionService? ingestion = null)
    {
        _bus = bus ?? throw new ArgumentNullException(nameof(bus));
        _tasks = tasks;
        _permissions = permissions;
        _engine = engine;
        _scheduler = scheduler;
        _browser = browser;
        _artifacts = artifacts;
        _ingestion = ingestion;
    }

    public void Start()
    {
        if (_started) return;
        _started = true;
        if (_tasks is not null) { _tasks.TaskCreated += OnTaskCreated; _tasks.TaskUpdated += OnTaskUpdated; }
        if (_permissions is not null) _permissions.AuditAdded += OnPermissionAudit;
        if (_engine is not null) { _engine.ModelLoaded += OnModelLoaded; _engine.ModelUnloaded += OnModelUnloaded; }
        if (_scheduler is not null) _scheduler.Changed += OnSchedulerChanged;
        if (_browser is not null) _browser.Changed += OnBrowserChanged;
        if (_artifacts is not null) _artifacts.ArtifactsChanged += OnArtifactsChanged;
        if (_ingestion is not null) _ingestion.ExtractionCompleted += OnExtractionCompleted;
    }

    private void OnModelLoaded() =>
        _bus.Publish(new ModelLoadedEvent(_engine?.ModelId ?? "(model)") { Source = "Ai" });

    private void OnModelUnloaded(EngineUnloadReason reason) =>
        _bus.Publish(new ModelUnloadedEvent(_engine?.ModelId ?? "(model)", reason.ToString()) { Source = "Ai" });

    private void OnTaskCreated(AgentTaskSnapshot s) =>
        _bus.Publish(new AgentTaskStartedEvent(s.Kind.ToString(), s.Title)
        { Source = "Agents", TaskId = s.Id.ToString(), CorrelationId = s.CorrelationId });

    private void OnTaskUpdated(AgentTaskSnapshot s)
    {
        if (!s.IsTerminal) return;
        lock (_gate) { if (!_completedTasks.Add(s.Id.Value)) return; }
        _bus.Publish(new AgentTaskCompletedEvent(s.Kind.ToString(), s.Status.ToString(), s.Summary ?? s.Error?.Message)
        { Source = "Agents", TaskId = s.Id.ToString(), CorrelationId = s.CorrelationId, Severity = SeverityFor(s.Status) });
    }

    private void OnPermissionAudit(ToolPermissionAuditEntry e) =>
        _bus.Publish(new ToolPermissionDecidedEvent(e.Category.ToString(), e.Decision.ToString(), e.ResourceSummary)
        {
            Source = "Permissions",
            TaskId = e.TaskId,
            CorrelationId = e.CorrelationId,
            Severity = e.Decision == ToolPermissionDecision.Deny ? DomainEventSeverity.Warning : DomainEventSeverity.Info
        });

    private void OnSchedulerChanged()
    {
        if (_scheduler is null) return;
        IReadOnlyList<AutomationRun> runs;
        try { runs = _scheduler.RecentRuns; } catch { return; }
        foreach (var run in runs)
        {
            bool isNew, isDone;
            lock (_gate)
            {
                isNew = _startedRuns.Add(run.Id);
                isDone = run.FinishedUtc is not null && _completedRuns.Add(run.Id);
            }
            if (isNew)
                _bus.Publish(new AutomationRunStartedEvent(run.AutomationName) { Source = "Automations", TaskId = run.AgentTaskId });
            if (isDone)
                _bus.Publish(new AutomationRunCompletedEvent(run.AutomationName, run.Status.ToString(), run.Error?.Message ?? run.Summary)
                { Source = "Automations", TaskId = run.AgentTaskId, Severity = SeverityFor(run.Status) });
        }
    }

    private void OnBrowserChanged()
    {
        if (_browser is null) return;
        IReadOnlyList<BrowserAutomationScreenshot> shots;
        try { shots = _browser.RecentScreenshots; } catch { return; }
        foreach (var shot in shots)
        {
            lock (_gate) { if (!_seenShots.Add(shot.Id)) continue; }
            _bus.Publish(new BrowserActionCompletedEvent("Screenshot", shot.Url) { Source = "Browser" });
        }
    }

    private void OnArtifactsChanged()
    {
        if (_artifacts is null) return;
        IReadOnlyList<ArtifactMetadata> recent;
        try { recent = _artifacts.Recent(50); } catch { return; }
        foreach (var a in recent)
        {
            lock (_gate) { if (!_seenArtifacts.Add(a.Id)) continue; }
            _bus.Publish(new ArtifactCreatedEvent(a.Id, a.Kind.ToString(), a.Title)
            { Source = "Artifacts", TaskId = a.TaskId, CorrelationId = a.CorrelationId });
        }
    }

    private void OnExtractionCompleted(string conversationId, int memoriesSaved) =>
        _bus.Publish(new MemoryUpdatedEvent(conversationId, memoriesSaved) { Source = "Memory" });

    private static DomainEventSeverity SeverityFor(AgentTaskStatus status) => status switch
    {
        AgentTaskStatus.Failed => DomainEventSeverity.Error,
        AgentTaskStatus.Cancelled => DomainEventSeverity.Warning,
        _ => DomainEventSeverity.Info
    };

    private static DomainEventSeverity SeverityFor(AutomationRunStatus status) => status switch
    {
        AutomationRunStatus.Failed => DomainEventSeverity.Error,
        AutomationRunStatus.Skipped or AutomationRunStatus.Cancelled => DomainEventSeverity.Warning,
        _ => DomainEventSeverity.Info
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_tasks is not null) { _tasks.TaskCreated -= OnTaskCreated; _tasks.TaskUpdated -= OnTaskUpdated; }
        if (_permissions is not null) _permissions.AuditAdded -= OnPermissionAudit;
        if (_engine is not null) { _engine.ModelLoaded -= OnModelLoaded; _engine.ModelUnloaded -= OnModelUnloaded; }
        if (_scheduler is not null) _scheduler.Changed -= OnSchedulerChanged;
        if (_browser is not null) _browser.Changed -= OnBrowserChanged;
        if (_artifacts is not null) _artifacts.ArtifactsChanged -= OnArtifactsChanged;
        if (_ingestion is not null) _ingestion.ExtractionCompleted -= OnExtractionCompleted;
    }
}
