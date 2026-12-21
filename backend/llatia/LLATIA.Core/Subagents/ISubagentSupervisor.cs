
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Agentic;

namespace LLATIA.Core.Subagents;

public interface ISubagentSupervisor
{
    bool Enabled { get; set; }

    IReadOnlyList<Subagent> Subagents { get; }

    IReadOnlyList<string> Errors { get; }

    Subagent? GetSubagent(SubagentId id);
    SubagentStatus GetSubagentStatus(SubagentId id);

    Subagent? SelectSubagent(string taskKindOrHint, string userRequest);

    void SetEnabled(SubagentId id, bool enabled);
    void Reload();

    Task<SubagentResult> InvokeSubagent(SubagentId id, SubagentRequest request, CancellationToken cancellationToken = default);

    void CancelInvocation(Guid invocationId);

    IReadOnlyList<SubagentInvocation> GetRecentInvocations(int max = 50);

    IReadOnlyList<IAgenticTool> GetAgenticTools();

    event Action? Changed;
}
