
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Core.Subagents;

public interface ISubagentCoordinator
{
    SubagentSupervisorPolicy Policy { get; }

    void SetPolicy(SubagentSupervisorPolicy policy);

    IReadOnlyList<Subagent> Subagents { get; }

    SubagentSelectionResult Select(SubagentSelectionRequest request);

    SubagentHandoff CreateHandoff(SubagentId id, SubagentSelectionRequest request, string? parentTaskId = null, string? correlationId = null);

    Task<SubagentResult> InvokeAsync(SubagentHandoff handoff, CancellationToken cancellationToken = default);

    Task<SubagentAggregateResult> CoordinateAsync(SubagentSelectionRequest request, IReadOnlyList<SubagentId>? explicitTeam = null,
        string? parentTaskId = null, CancellationToken cancellationToken = default);

    Task<int> ImportPluginSubagentsAsync(CancellationToken cancellationToken = default);

    IReadOnlyList<SubagentInvocation> RecentInvocations(int max = 50);

    void CancelInvocation(Guid invocationId);

    event Action? Changed;
}
