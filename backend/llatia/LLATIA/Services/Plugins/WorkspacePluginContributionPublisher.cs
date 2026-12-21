using System;
using System.Collections.Generic;
using System.Linq;
using LLATIA.Core.Plugins;
using LLATIA.Services.Agent;

namespace LLATIA.Services.Plugins;

public sealed class WorkspacePluginContributionPublisher : IPluginContributionPublisher, IDisposable
{
    private readonly IWorkspaceContributionRegistry _registry;
    private readonly object _gate = new();
    private readonly Dictionary<string, IDisposable> _registrations = new(StringComparer.OrdinalIgnoreCase);

    public WorkspacePluginContributionPublisher(IWorkspaceContributionRegistry registry) =>
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));

    public void Replace(
        AgentPluginId pluginId,
        string publisherId,
        IReadOnlyList<AgentPluginUiContribution> contributions)
    {
        ArgumentNullException.ThrowIfNull(contributions);
        var source = WorkspaceContributionSource.IsolatedPlugin(pluginId.Value, publisherId);
        var safe = contributions.Select(item => Map(pluginId, source, item))
            .Where(item => item is not null)
            .Cast<WorkspaceContribution>()
            .ToArray();
        IDisposable? registration = safe.Length == 0 ? null : _registry.RegisterMany(safe);
        lock (_gate)
        {
            if (_registrations.Remove(pluginId.Value, out var previous)) previous.Dispose();
            if (registration is not null) _registrations[pluginId.Value] = registration;
        }
    }

    public void Remove(AgentPluginId pluginId)
    {
        lock (_gate)
        {
            if (_registrations.Remove(pluginId.Value, out var registration)) registration.Dispose();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var registration in _registrations.Values) registration.Dispose();
            _registrations.Clear();
        }
    }

    private static WorkspaceContribution? Map(
        AgentPluginId pluginId,
        WorkspaceContributionSource source,
        AgentPluginUiContribution item)
    {
        var id = $"plugin.{pluginId.Value}.{item.Id}";
        var commonArea = item.Area.Trim();
        return item.Kind.Trim().ToLowerInvariant() switch
        {
            "command" when commonArea == WorkspaceContributionAreas.Commands
                           && !string.IsNullOrWhiteSpace(item.CommandId) => new WorkspaceCommandContribution
            {
                Id = id,
                Area = WorkspaceContributionAreas.Commands,
                Source = source,
                FallbackTitle = item.Title,
                Order = item.Order,
                CommandId = item.CommandId!,
                Icon = SafeIcon(item.Icon),
            },
            "settings" when commonArea == WorkspaceContributionAreas.Settings => new WorkspaceSettingsContribution
            {
                Id = id,
                Area = WorkspaceContributionAreas.Settings,
                Source = source,
                FallbackTitle = item.Title,
                Order = item.Order,
                Route = $"plugin://{pluginId.Value}/{item.Id}",
                Icon = SafeIcon(item.Icon) ?? string.Empty,
            },
            "pane" when commonArea is WorkspaceContributionAreas.ToolPanes
                or WorkspaceContributionAreas.InspectorPanes
                or WorkspaceContributionAreas.OverlayPanes => new WorkspacePaneContribution
            {
                Id = id,
                Area = commonArea,
                Source = source,
                FallbackTitle = item.Title,
                Order = item.Order,
                PaneId = id,
                Icon = SafeIcon(item.Icon) ?? string.Empty,
                DefaultLocation = commonArea == WorkspaceContributionAreas.OverlayPanes
                    ? WorkspacePaneLocation.Overlay
                    : commonArea == WorkspaceContributionAreas.InspectorPanes
                        ? WorkspacePaneLocation.Right
                        : WorkspacePaneLocation.Bottom,
            },
            "sidebar" when commonArea == WorkspaceContributionAreas.Sidebar => new WorkspaceSidebarContribution
            {
                Id = id,
                Area = WorkspaceContributionAreas.Sidebar,
                Source = source,
                FallbackTitle = item.Title,
                Order = item.Order,
                SidebarId = id,
                Icon = SafeIcon(item.Icon) ?? string.Empty,
            },
            "status" when commonArea == WorkspaceContributionAreas.Status => new WorkspaceStatusContribution
            {
                Id = id,
                Area = WorkspaceContributionAreas.Status,
                Source = source,
                FallbackTitle = item.Title,
                Order = item.Order,
                StatusId = id,
            },
            _ => null,
        };
    }

    private static string? SafeIcon(string? icon) =>
        string.IsNullOrWhiteSpace(icon) || icon.Length > 8 ? null : icon;
}
