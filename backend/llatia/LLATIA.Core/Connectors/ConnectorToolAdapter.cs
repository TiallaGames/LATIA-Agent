
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Agentic;

namespace LLATIA.Core.Connectors;

internal sealed class ConnectorToolAdapter : IAgenticTool
{
    private readonly IAgentConnectorService _service;
    private readonly AgentConnectorId _connectorId;
    private readonly string _rawName;

    public ToolDefinition Definition { get; }
    public string Name => Definition.Name;

    public ConnectorToolAdapter(IAgentConnectorService service, AgentConnectorId connectorId, string rawName, ToolDefinition definition)
    {
        _service = service;
        _connectorId = connectorId;
        _rawName = rawName;
        Definition = definition;
    }

    public Task<string> InvokeAsync(JsonElement arguments, CancellationToken cancellationToken = default)
        => _service.ExecuteToolAsync(_connectorId, _rawName, arguments, cancellationToken);
}
