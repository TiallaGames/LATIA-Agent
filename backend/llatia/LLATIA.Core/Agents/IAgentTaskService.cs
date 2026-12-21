
using System;
using System.Collections.Generic;
using System.Threading;

namespace LLATIA.Core.Agents;

public interface IAgentTaskService
{
    AgentTaskSnapshot CreateTask(AgentTaskKind kind, string title, string origin, string? correlationId = null);

    void Start(AgentTaskId id, string? message = null);

    void SetPhase(AgentTaskId id, string phase, string? message = null);

    void ReportProgress(AgentTaskId id, string message, double? percent = null);

    void AddSource(AgentTaskId id, AgentTaskSource source);

    void AddArtifact(AgentTaskId id, AgentTaskArtifactRef artifact);

    void ToolCalled(AgentTaskId id, string toolName, string? detail = null);

    void Warn(AgentTaskId id, string message);

    void MarkAwaitingApproval(AgentTaskId id, bool awaiting, string? message = null);

    void Complete(AgentTaskId id, string? summary = null);

    void Fail(AgentTaskId id, string message, string? detail = null);

    void Fail(AgentTaskId id, Exception exception);

    void Cancel(AgentTaskId id, string? reason = null);

    void RegisterCancellation(AgentTaskId id, CancellationTokenSource cts);


    void SetParent(AgentTaskId id, AgentTaskId parentId);

    void LinkAutomation(AgentTaskId id, string automationId, string? runId = null);

    void LinkSubagent(AgentTaskId id, string subagentId);

    void SetPlan(AgentTaskId id, string? summary, IReadOnlyList<AgentTaskPlanStep> steps);

    void UpdatePlanStep(AgentTaskId id, int index, AgentTaskStepStatus status, string? detail = null);

    void AttachCheckpoint(AgentTaskId id, AgentTaskCheckpointRef checkpoint);

    IReadOnlyList<AgentTaskSnapshot> RecentTasks(int max = 100);

    AgentTaskSnapshot? GetTask(AgentTaskId id);

    event Action<AgentTaskSnapshot>? TaskCreated;

    event Action<AgentTaskSnapshot>? TaskUpdated;
}
