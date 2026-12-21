
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Agentic;

namespace LLATIA.Core.Connectors;

public interface IAgentConnectorService
{
    IReadOnlyList<AgentConnector> Connectors { get; }

    IReadOnlyList<string> Errors { get; }

    AgentConnector? GetConnector(AgentConnectorId id);

    void SetEnabled(AgentConnectorId id, bool enabled);

    Task StartAsync(AgentConnectorId id, CancellationToken cancellationToken = default);

    Task StopAsync(AgentConnectorId id);

    Task RefreshAsync(AgentConnectorId id, CancellationToken cancellationToken = default);

    void Reload();

    IReadOnlyList<AgentConnectorAuditEntry> RecentAudit(int max = 100);

    IReadOnlyList<IAgenticTool> GetActiveAgenticTools();

    Task<string> ExecuteToolAsync(AgentConnectorId connectorId, string toolName, JsonElement arguments, CancellationToken cancellationToken = default);

    Task ShutdownAllAsync();

    Func<AgentConnectorId, string, bool>? ToolExposureFilter { get; set; }

    event Action? ConnectorsChanged;
}
