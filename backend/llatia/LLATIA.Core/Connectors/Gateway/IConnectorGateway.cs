
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Core.Connectors.Gateway;

public interface IConnectorGateway
{
    ConnectorGatewayStatus Status { get; }

    IReadOnlyList<ConnectorRuntimeSession> Sessions { get; }
    ConnectorRuntimeSession? Get(AgentConnectorId id);

    IReadOnlyList<ConnectorResource> Resources { get; }
    IReadOnlyList<ConnectorPrompt> Prompts { get; }

    IReadOnlyList<ConnectorCatalogEntry> Catalog { get; }

    IReadOnlyList<AgentConnectorAuditEntry> RecentAudit(int max = 100);
    ConnectorDiagnostics GetDiagnostics(AgentConnectorId id);

    void Refresh();

    Task ValidateAsync(AgentConnectorId id, CancellationToken cancellationToken = default);
    Task StartAsync(AgentConnectorId id, CancellationToken cancellationToken = default);
    Task StopAsync(AgentConnectorId id, CancellationToken cancellationToken = default);
    Task RestartAsync(AgentConnectorId id, CancellationToken cancellationToken = default);
    Task RefreshConnectorAsync(AgentConnectorId id, CancellationToken cancellationToken = default);
    void Disable(AgentConnectorId id);

    Task ShutdownAsync();

    ConnectorPolicy GetPolicy(AgentConnectorId id);
    Task SetPolicyAsync(AgentConnectorId id, ConnectorPolicy policy, CancellationToken cancellationToken = default);

    string PreviewResource(ConnectorResource resource);
    Task<string> ReadResourceAsync(ConnectorResource resource, CancellationToken cancellationToken = default);
    Task<string?> ImportPromptAsDraftAsync(ConnectorPrompt prompt, CancellationToken cancellationToken = default);
    Task<string?> AttachResourceArtifactAsync(ConnectorResource resource, CancellationToken cancellationToken = default);

    IReadOnlyList<string> PreviewCatalogPermissions(string catalogId);
    Task<bool> ImportCatalogEntryAsync(string catalogId, CancellationToken cancellationToken = default);
    Task<bool> ImportLocalConnectorFileAsync(string path, CancellationToken cancellationToken = default);

    event Action? Changed;
}
