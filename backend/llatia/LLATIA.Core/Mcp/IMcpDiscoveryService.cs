
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Connectors;

namespace LLATIA.Core.Mcp;

public interface IMcpDiscoveryService
{
    Task<McpDiscoveryResult> DiscoverAsync(AgentConnectorId connectorId, CancellationToken ct = default);

    Task<McpDiscoveryResult> ValidateAsync(AgentConnectorId connectorId, CancellationToken ct = default);

    Task DiscoverAllAsync(CancellationToken ct = default);

    McpDiscoveryResult? Latest(AgentConnectorId connectorId);

    IReadOnlyList<McpDiscoveryResult> All();

    McpToolExposurePolicy PolicyFor(AgentConnectorId connectorId);

    int ClearDiagnostics();

    event Action? Changed;
}
