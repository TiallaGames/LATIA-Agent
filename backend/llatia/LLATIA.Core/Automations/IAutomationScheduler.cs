
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Core.Automations;

public interface IAutomationScheduler
{
    IReadOnlyList<AutomationDefinition> Automations { get; }
    IReadOnlyList<AutomationRun> RecentRuns { get; }
    IReadOnlyList<AutomationAuditEntry> RecentAudit(int max = 100);
    IReadOnlyList<string> Errors { get; }

    AutomationDefinition? Get(AutomationId id);

    AutomationId Create(AutomationDefinition definition);

    void Update(AutomationDefinition definition);

    void SetStatus(AutomationId id, AutomationStatus status);

    void Delete(AutomationId id);

    Task<AutomationRun> RunNowAsync(AutomationId id, CancellationToken cancellationToken = default);

    void CancelRun(Guid runId);

    DateTimeOffset? ComputeNextRun(AutomationId id);

    void SetHealthProbe(Func<CancellationToken, Task<string>> probe);

    event Action? Changed;
}
