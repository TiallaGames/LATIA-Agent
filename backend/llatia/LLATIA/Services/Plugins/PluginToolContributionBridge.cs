using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Engine;
using LLATIA.Agent.Tools;
using LLATIA.Core.Plugins;
using LLATIA.PluginSdk;

namespace LLATIA.Services.Plugins;

public sealed class PluginToolContributionBridge : IDisposable
{
    private readonly IAgentPluginService _plugins;
    private readonly object _gate = new();
    private readonly HashSet<string> _registered = new(StringComparer.Ordinal);
    private ToolRegistry? _registry;
    private int _disposed;

    public PluginToolContributionBridge(IAgentPluginService plugins)
    {
        _plugins = plugins ?? throw new ArgumentNullException(nameof(plugins));
        _plugins.Changed += OnPluginsChanged;
    }

    public void Register(ToolRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        lock (_gate)
        {
            _registry = registry;
            RebuildLocked();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _plugins.Changed -= OnPluginsChanged;
        lock (_gate)
        {
            if (_registry is not null)
            {
                foreach (var name in _registered) _registry.Deregister(name);
            }
            _registered.Clear();
            _registry = null;
        }
    }

    private void OnPluginsChanged()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        lock (_gate) RebuildLocked();
    }

    private void RebuildLocked()
    {
        var registry = _registry;
        if (registry is null) return;
        foreach (var name in _registered) registry.Deregister(name);
        _registered.Clear();

        foreach (var plugin in _plugins.Plugins.Where(plugin =>
                     plugin.Enabled
                     && plugin.IsValid
                     && !plugin.RequiresReauthorization
                     && plugin.Manifest.Kind == AgentPluginKind.Code))
        {
            foreach (var signedTool in plugin.Manifest.Tools)
            {
                if (registry.GetEntry(signedTool.Name) is not null) continue;
                var parameters = JsonNode.Parse(signedTool.InputSchema.GetRawText()) as JsonObject;
                if (parameters is null) continue;
                var schema = new JsonObject
                {
                    ["description"] = signedTool.Description,
                    ["parameters"] = parameters,
                };
                var pluginId = plugin.Id;
                var tool = signedTool;
                registry.Register(new ToolEntry(
                    tool.Name,
                    $"plugin:{pluginId.Value}",
                    schema,
                    (call, context, cancellationToken) => InvokeAsync(
                        pluginId,
                        tool,
                        call,
                        context,
                        cancellationToken),
                    IsAsync: true,
                    Description: tool.Description,
                    MaxResultSizeCharacters: tool.MaximumResultCharacters));
                _registered.Add(tool.Name);
            }

            foreach (var contribution in plugin.Manifest.McpContributions)
            {
                var name = McpToolName(plugin.Id, contribution.Id);
                if (registry.GetEntry(name) is not null) continue;
                var schema = new JsonObject
                {
                    ["description"] = $"Invoke MCP contribution '{contribution.ConnectorId}' through its isolated plugin host.",
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["additionalProperties"] = false,
                        ["required"] = new JsonArray("operation"),
                        ["properties"] = new JsonObject
                        {
                            ["operation"] = new JsonObject
                            {
                                ["type"] = "string",
                                ["description"] = "The signed contribution operation to invoke.",
                            },
                            ["input"] = new JsonObject
                            {
                                ["type"] = "object",
                                ["description"] = "Operation-specific input passed to the isolated plugin.",
                                ["additionalProperties"] = true,
                            },
                        },
                    },
                };
                var pluginId = plugin.Id;
                var signedMcp = contribution;
                registry.Register(new ToolEntry(
                    name,
                    $"plugin-mcp:{pluginId.Value}",
                    schema,
                    (call, context, cancellationToken) => InvokeMcpAsync(
                        pluginId,
                        signedMcp,
                        call,
                        context,
                        cancellationToken),
                    IsAsync: true,
                    Description: $"Brokered MCP contribution {contribution.ConnectorId}",
                    MaxResultSizeCharacters: 64_000));
                _registered.Add(name);
            }
        }
    }

    private async ValueTask<ToolResult> InvokeAsync(
        AgentPluginId pluginId,
        AgentPluginToolContribution tool,
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        using var document = JsonDocument.Parse(call.Arguments.ToJsonString());
        var result = await _plugins.InvokeAsync(pluginId, new PluginInvocation
        {
            RequestId = call.Id,
            Kind = PluginInvocationKind.Tool,
            Target = tool.Id,
            Input = document.RootElement.Clone(),
            SessionId = context.SessionId,
            DeadlineUtc = DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(tool.TimeoutMilliseconds),
        }, cancellationToken).ConfigureAwait(false);
        if (!result.Success)
        {
            return new ToolResult(JsonSerializer.Serialize(new
            {
                error = result.ErrorCode ?? "plugin_failed",
                message = result.RedactedError ?? "Isolated plugin invocation failed.",
            }), IsError: true);
        }
        var content = result.Output.ValueKind == JsonValueKind.Undefined
            ? "{}"
            : result.Output.GetRawText();
        return new ToolResult(content);
    }

    private async ValueTask<ToolResult> InvokeMcpAsync(
        AgentPluginId pluginId,
        AgentPluginMcpContribution contribution,
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        using var document = JsonDocument.Parse(call.Arguments.ToJsonString());
        var result = await _plugins.InvokeAsync(pluginId, new PluginInvocation
        {
            RequestId = call.Id,
            Kind = PluginInvocationKind.Mcp,
            Target = contribution.Id,
            Input = document.RootElement.Clone(),
            SessionId = context.SessionId,
            DeadlineUtc = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30),
        }, cancellationToken).ConfigureAwait(false);
        if (!result.Success)
        {
            return new ToolResult(JsonSerializer.Serialize(new
            {
                error = result.ErrorCode ?? "plugin_mcp_failed",
                message = result.RedactedError ?? "Isolated MCP contribution failed.",
            }), IsError: true);
        }
        return new ToolResult(result.Output.ValueKind == JsonValueKind.Undefined
            ? "{}"
            : result.Output.GetRawText());
    }

    private static string McpToolName(AgentPluginId pluginId, string contributionId) =>
        $"mcp__{SafeNameToken(pluginId.Value)}__{SafeNameToken(contributionId)}";

    private static string SafeNameToken(string value) => string.Concat(value.Select(character =>
        char.IsLetterOrDigit(character) || character == '_' ? char.ToLowerInvariant(character) : '_'));
}
