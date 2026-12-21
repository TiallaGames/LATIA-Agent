
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Artifacts;
using LLATIA.Core.Connectors;
using LLATIA.Core.Events;

namespace LLATIA.Core.Mcp;

public sealed class McpDiscoveryService : IMcpDiscoveryService
{
    private readonly IAgentConnectorService _connectors;
    private readonly IDomainEventBus? _bus;
    private readonly IArtifactStore? _artifacts;

    private readonly object _gate = new();
    private readonly Dictionary<string, McpDiscoveryResult> _results = new(StringComparer.OrdinalIgnoreCase);

    public event Action? Changed;

    public McpDiscoveryService(IAgentConnectorService connectors, IDomainEventBus? bus = null, IArtifactStore? artifacts = null)
    {
        _connectors = connectors ?? throw new ArgumentNullException(nameof(connectors));
        _bus = bus;
        _artifacts = artifacts;
        _connectors.ToolExposureFilter = ShouldExpose;
    }

    private bool ShouldExpose(AgentConnectorId id, string rawTool)
    {
        var latest = Latest(id);
        if (latest is null) return true;
        foreach (var t in latest.Tools)
            if (string.Equals(t.OriginalName, rawTool, StringComparison.OrdinalIgnoreCase))
                return t.Exposed;
        return true;
    }

    public McpDiscoveryResult? Latest(AgentConnectorId connectorId)
    {
        lock (_gate) return _results.TryGetValue(connectorId.Value, out var r) ? r : null;
    }

    public IReadOnlyList<McpDiscoveryResult> All()
    {
        lock (_gate) return _results.Values.OrderByDescending(r => r.DiscoveredUtc).ToArray();
    }

    public McpToolExposurePolicy PolicyFor(AgentConnectorId connectorId)
    {
        var conn = _connectors.GetConnector(connectorId);
        var cfg = conn?.Config;
        if (cfg is null) return McpToolExposurePolicy.Default;
        return new McpToolExposurePolicy
        {
            Enabled = conn!.Enabled,
            Trusted = cfg.Trusted,
            AllowlistMode = cfg.EnabledTools.Count > 0,
            EnabledTools = cfg.EnabledTools,
            DisabledTools = cfg.DisabledTools,
            PermissionCategory = "ConnectorRead / ConnectorAction",
            RequireApprovalForSideEffects = true,
        };
    }

    public Task<McpDiscoveryResult> ValidateAsync(AgentConnectorId connectorId, CancellationToken ct = default)
        => DiscoverAsync(connectorId, ct);

    public async Task DiscoverAllAsync(CancellationToken ct = default)
    {
        var ids = _connectors.Connectors.Where(c => c.IsExternal && c.Enabled).Select(c => c.Id).ToList();
        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            try { await DiscoverAsync(id, ct).ConfigureAwait(false); } catch {                }
        }
    }

    public async Task<McpDiscoveryResult> DiscoverAsync(AgentConnectorId connectorId, CancellationToken ct = default)
    {
        Publish(new McpDiscoveryStartedEvent(connectorId.Value));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var conn = _connectors.GetConnector(connectorId);
            if (conn is null)
            {
                var r0 = NotConfigured(connectorId.Value);
                Store(r0);
                Publish(new McpDiscoveryFailedEvent(connectorId.Value, "not configured"));
                Changed?.Invoke();
                return r0;
            }

            if (conn.Status != AgentConnectorStatus.Ready && conn.IsExternal && conn.Enabled)
            {
                await _connectors.StartAsync(connectorId, ct).ConfigureAwait(false);
                conn = _connectors.GetConnector(connectorId) ?? conn;
            }

            sw.Stop();
            var status = MapStatus(conn.Status);
            var trusted = conn.Config?.Trusted ?? false;
            var warnings = new List<string>();

            var tools = new List<McpToolDescriptor>();
            foreach (var t in conn.Tools)
            {
                var validation = McpSchemaValidator.Validate(t.InputSchema);
                if (!validation.Valid) warnings.Add($"Tool '{t.Name}' disabled — invalid schema: {validation.Reason}");
                var risk = t.ReadOnly ? McpToolRisk.Low : (trusted ? McpToolRisk.Medium : McpToolRisk.High);
                tools.Add(new McpToolDescriptor
                {
                    ServerId = connectorId.Value,
                    ConnectorId = connectorId.Value,
                    OriginalName = t.Name,
                    NamespacedName = t.NamespacedName,
                    Description = McpSchemaValidator.ClipDescription(t.Description),
                    InputSchema = t.InputSchema,
                    RequiredPermission = t.ReadOnly ? "ConnectorRead" : "ConnectorAction",
                    Risk = risk,
                    ReadOnly = t.ReadOnly,
                    ReadOnlyHint = t.ReadOnly,
                    Enabled = true,
                    Exposed = validation.Valid,
                    Validation = validation,
                });
            }

            var resources = conn.Resources.Select(r => new McpResourceDescriptor(r.Uri, r.Name, r.Description)).ToList();
            var prompts = conn.Prompts.Select(p => new McpPromptDescriptor(p.Name, p.Description)).ToList();

            var server = new McpServerDescriptor
            {
                ConnectorId = connectorId.Value,
                DisplayName = conn.DisplayName,
                Type = conn.Type,
                Status = status,
                RedactedConfigSummary = conn.RedactedConfigSummary,
                Trusted = trusted,
                Trust = trusted
                    ? McpServerTrustLevel.Full
                    : McpServerTrustLevel.Untrusted,
                ToolCount = tools.Count,
                ResourceCount = resources.Count,
                PromptCount = prompts.Count,
            };

            var result = new McpDiscoveryResult
            {
                ConnectorId = connectorId.Value,
                Status = status,
                Server = server,
                Tools = tools,
                Resources = resources,
                Prompts = prompts,
                Warnings = warnings,
                Error = conn.Error?.Message,
                LatencyMs = sw.ElapsedMilliseconds,
            };
            Store(result);

            foreach (var t in tools.Where(t => t.Exposed).Take(50))
                Publish(new McpToolExposedEvent(t.NamespacedName, t.Risk.ToString()));
            Publish(new McpDiscoveryCompletedEvent(connectorId.Value, tools.Count, resources.Count, prompts.Count));
            WriteSummaryArtifact(result);
            Changed?.Invoke();
            return result;
        }
        catch (Exception ex)
        {
            sw.Stop();
            var r = new McpDiscoveryResult
            {
                ConnectorId = connectorId.Value,
                Status = McpDiscoveryStatus.Failed,
                Server = new McpServerDescriptor { ConnectorId = connectorId.Value, Status = McpDiscoveryStatus.Failed },
                Error = ex.Message,
                LatencyMs = sw.ElapsedMilliseconds,
            };
            Store(r);
            Publish(new McpDiscoveryFailedEvent(connectorId.Value, ex.Message));
            Changed?.Invoke();
            return r;
        }
    }

    public int ClearDiagnostics()
    {
        int n;
        lock (_gate) { n = _results.Count; _results.Clear(); }
        if (n > 0) Changed?.Invoke();
        return n;
    }

    private void Store(McpDiscoveryResult r) { lock (_gate) _results[r.ConnectorId] = r; }

    private static McpDiscoveryStatus MapStatus(AgentConnectorStatus s) => s switch
    {
        AgentConnectorStatus.Ready => McpDiscoveryStatus.Ready,
        AgentConnectorStatus.Starting => McpDiscoveryStatus.Starting,
        AgentConnectorStatus.Failed => McpDiscoveryStatus.Failed,
        AgentConnectorStatus.Disabled => McpDiscoveryStatus.Disabled,
        AgentConnectorStatus.NotConfigured => McpDiscoveryStatus.NotConfigured,
        _ => McpDiscoveryStatus.Degraded
    };

    private static McpDiscoveryResult NotConfigured(string id) => new()
    {
        ConnectorId = id,
        Status = McpDiscoveryStatus.NotConfigured,
        Server = new McpServerDescriptor { ConnectorId = id, Status = McpDiscoveryStatus.NotConfigured },
        Error = "Connector not configured.",
    };

    private void WriteSummaryArtifact(McpDiscoveryResult r)
    {
        if (_artifacts is null) return;
        try
        {
            var lines = new List<string>
            {
                $"# MCP Discovery — {r.ConnectorId}",
                $"- Status: {r.Status}",
                $"- Tools: {r.Server.ToolCount} (exposed {r.ExposedToolCount}, invalid {r.InvalidToolCount})",
                $"- Resources: {r.Server.ResourceCount}",
                $"- Prompts: {r.Server.PromptCount}",
                $"- Latency: {r.LatencyMs} ms",
            };
            if (r.Warnings.Count > 0) { lines.Add(""); lines.Add("Warnings:"); lines.AddRange(r.Warnings.Take(20).Select(w => "- " + w)); }
            _artifacts.CreateText(ArtifactKind.DiagnosticSnapshot, $"MCP discovery {r.ConnectorId}", string.Join("\n", lines),
                new ArtifactSource(ArtifactSourceType.Connector), description: "MCP discovery summary (counts only).",
                tags: new[] { "mcp", "discovery" });
        }
        catch {                                     }
    }

    private void Publish(IDomainEvent e) { try { _bus?.Publish(e); } catch { } }
}
