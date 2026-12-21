using System;
using System.Collections.Generic;

namespace LLATIA.Services.Agent;

public enum WorkspaceContributionKind
{
    Command,
    Keybinding,
    Pane,
    Sidebar,
    Status,
    Settings,
    SessionAction,
}

public enum WorkspaceContributionTrust
{
    Core,
    TrustedAssembly,
    IsolatedPlugin,
}

public enum WorkspacePaneLocation
{
    Main,
    Left,
    Right,
    Bottom,
    Overlay,
}

public enum WorkspaceStatusAlignment
{
    Left,
    Right,
}

public static class WorkspaceContributionAreas
{
    public const string Commands = "workspace.commands";
    public const string Keybindings = "workspace.keybindings";
    public const string ToolPanes = "workspace.toolPanes";
    public const string InspectorPanes = "workspace.inspectorPanes";
    public const string OverlayPanes = "workspace.overlayPanes";
    public const string Sidebar = "workspace.sidebar";
    public const string Status = "workspace.status";
    public const string Settings = "workspace.settings";
    public const string SessionActions = "workspace.sessionActions";
}

public sealed record WorkspaceContributionSource
{
    private WorkspaceContributionSource(
        string id,
        WorkspaceContributionTrust trust,
        string? assemblyName)
    {
        Id = id;
        Trust = trust;
        AssemblyName = assemblyName;
    }

    public string Id { get; }

    public WorkspaceContributionTrust Trust { get; }

    public string? AssemblyName { get; }

    public string? PublisherId { get; init; }

    public static WorkspaceContributionSource Core { get; } =
        new("core", WorkspaceContributionTrust.Core, assemblyName: null);

    public static WorkspaceContributionSource TrustedAssembly(string assemblyName)
    {
        if (string.IsNullOrWhiteSpace(assemblyName))
        {
            throw new ArgumentException("A trusted contribution requires an assembly name.", nameof(assemblyName));
        }

        var normalized = assemblyName.Trim();
        return new WorkspaceContributionSource(
            $"assembly:{normalized.ToLowerInvariant()}",
            WorkspaceContributionTrust.TrustedAssembly,
            normalized);
    }

    public static WorkspaceContributionSource IsolatedPlugin(string pluginId, string publisherId)
    {
        if (string.IsNullOrWhiteSpace(pluginId) || string.IsNullOrWhiteSpace(publisherId))
            throw new ArgumentException("An isolated plugin contribution requires plugin and publisher ids.");
        return new WorkspaceContributionSource(
            $"plugin:{pluginId.Trim().ToLowerInvariant()}",
            WorkspaceContributionTrust.IsolatedPlugin,
            assemblyName: null)
        {
            PublisherId = publisherId.Trim(),
        };
    }
}

public abstract record WorkspaceContribution
{
    public required string Id { get; init; }

    public required string Area { get; init; }

    public WorkspaceContributionSource Source { get; init; } = WorkspaceContributionSource.Core;

    public string TitleKey { get; init; } = string.Empty;

    public required string FallbackTitle { get; init; }

    public int Order { get; init; }

    public bool IsEnabled { get; init; } = true;

    public abstract WorkspaceContributionKind Kind { get; }

    public string ResolveTitle(Func<string, string?>? localize = null)
    {
        if (localize is not null && !string.IsNullOrWhiteSpace(TitleKey))
        {
            var localized = localize(TitleKey);
            if (!string.IsNullOrWhiteSpace(localized))
            {
                return localized;
            }
        }

        return FallbackTitle;
    }
}

public sealed record WorkspaceCommandContribution : WorkspaceContribution
{
    public override WorkspaceContributionKind Kind => WorkspaceContributionKind.Command;

    public required string CommandId { get; init; }

    public string? Icon { get; init; }
}

public sealed record WorkspaceKeybindingContribution : WorkspaceContribution
{
    public override WorkspaceContributionKind Kind => WorkspaceContributionKind.Keybinding;

    public required string Gesture { get; init; }

    public required string CommandId { get; init; }

    public string Scope { get; init; } = "workspace";
}

public sealed record WorkspacePaneContribution : WorkspaceContribution
{
    public override WorkspaceContributionKind Kind => WorkspaceContributionKind.Pane;

    public required string PaneId { get; init; }

    public string Icon { get; init; } = string.Empty;

    public WorkspacePaneLocation DefaultLocation { get; init; } = WorkspacePaneLocation.Bottom;

    public bool DefaultOpen { get; init; }

    public double MinimumSize { get; init; } = 180;
}

public sealed record WorkspaceSidebarContribution : WorkspaceContribution
{
    public override WorkspaceContributionKind Kind => WorkspaceContributionKind.Sidebar;

    public required string SidebarId { get; init; }

    public string Icon { get; init; } = string.Empty;
}

public sealed record WorkspaceStatusContribution : WorkspaceContribution
{
    public override WorkspaceContributionKind Kind => WorkspaceContributionKind.Status;

    public required string StatusId { get; init; }

    public WorkspaceStatusAlignment Alignment { get; init; } = WorkspaceStatusAlignment.Left;
}

public sealed record WorkspaceSettingsContribution : WorkspaceContribution
{
    public override WorkspaceContributionKind Kind => WorkspaceContributionKind.Settings;

    public required string Route { get; init; }

    public string Icon { get; init; } = string.Empty;
}

public sealed record WorkspaceSessionActionContribution : WorkspaceContribution
{
    public override WorkspaceContributionKind Kind => WorkspaceContributionKind.SessionAction;

    public required string ActionId { get; init; }

    public string? Icon { get; init; }

    public bool RequiresIdleSession { get; init; }

    public bool IsDestructive { get; init; }
}

public sealed record WorkspaceContributionsChangedEventArgs(
    long Version,
    IReadOnlyList<string> Areas);

public interface IWorkspaceContributionRegistry
{
    event EventHandler<WorkspaceContributionsChangedEventArgs>? Changed;

    long Version { get; }

    IDisposable Register(WorkspaceContribution contribution);

    IDisposable RegisterMany(IEnumerable<WorkspaceContribution> contributions);

    IReadOnlyList<TContribution> GetArea<TContribution>(string area)
        where TContribution : WorkspaceContribution;

    bool TryGet<TContribution>(
        string area,
        string id,
        out TContribution? contribution)
        where TContribution : WorkspaceContribution;
}
