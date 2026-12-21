using System.Collections.Generic;

namespace LLATIA.Services.Agent;

public static class WorkspaceBuiltInContributions
{
    public static IWorkspaceContributionRegistry CreateRegistry()
    {
        var registry = new WorkspaceContributionRegistry();
        _ = registry.RegisterMany(All);
        return registry;
    }

    public static IReadOnlyList<WorkspaceContribution> All { get; } =
    [
        Pane("core.workspace.explorer", "explorer", "▤", "Explorer", 10),
        Pane("core.workspace.review", "review", "±", "Review", 20),
        Pane("core.workspace.terminal", "terminal", "⌁", "Terminal", 30),
        Pane("core.workspace.browser", "browser", "◎", "Browser", 40),
        Pane("core.workspace.kanban", "kanban", "▦", "Board", 50),
        new WorkspacePaneContribution
        {
            Id = "core.workspace.preview",
            Area = WorkspaceContributionAreas.InspectorPanes,
            PaneId = "preview",
            Icon = "◫",
            FallbackTitle = "Preview",
            TitleKey = "workspace.pane.preview",
            Order = 10,
            DefaultLocation = WorkspacePaneLocation.Right,
            DefaultOpen = true,
        },
        new WorkspacePaneContribution
        {
            Id = "core.workspace.agents",
            Area = WorkspaceContributionAreas.OverlayPanes,
            PaneId = "agents",
            Icon = "⋈",
            FallbackTitle = "Sub Agents",
            TitleKey = "workspace.pane.agents",
            Order = 10,
            DefaultLocation = WorkspacePaneLocation.Overlay,
        },
        Command("core.command.openTerminal", "workspace.openTerminal", "Terminal", 10),
        Command("core.command.openExplorer", "workspace.openExplorer", "Explorer", 20),
        Command("core.command.openReview", "workspace.openReview", "Review", 30),
        Command("core.command.openBrowser", "workspace.openBrowser", "Browser", 40),
        Command("core.command.openKanban", "workspace.openKanban", "Board", 50),
        Command("core.command.openAgents", "workspace.openAgents", "Sub Agents", 60),
        new WorkspaceKeybindingContribution
        {
            Id = "core.keybinding.terminal",
            Area = WorkspaceContributionAreas.Keybindings,
            Gesture = "Ctrl+`",
            CommandId = "workspace.openTerminal",
            FallbackTitle = "Open Terminal",
            TitleKey = "workspace.command.openTerminal",
            Order = 10,
        },
        Sidebar("core.sidebar.sessions", "sessions", "Sessions", 10),
        Sidebar("core.sidebar.projects", "projects", "Projects", 20),
        Sidebar("core.sidebar.agents", "agents", "Sub Agents", 30),
        new WorkspaceStatusContribution
        {
            Id = "core.status.session",
            Area = WorkspaceContributionAreas.Status,
            StatusId = "session-status",
            FallbackTitle = "Session status",
            TitleKey = "workspace.status.session",
            Order = 10,
        },
        new WorkspaceStatusContribution
        {
            Id = "core.status.permissions",
            Area = WorkspaceContributionAreas.Status,
            StatusId = "permission-mode",
            FallbackTitle = "Permission mode",
            TitleKey = "workspace.status.permissions",
            Alignment = WorkspaceStatusAlignment.Right,
            Order = 100,
        },
        Settings("core.settings.models", "Settings/models", "Models", 10),
        Settings("core.settings.tools", "Settings/tools", "Tools", 20),
        Settings("core.settings.permissions", "Settings/permissions", "Permissions", 30),
        SessionAction("core.session.rename", "session.rename", "Rename", 10),
        SessionAction("core.session.branch", "session.branch", "Branch", 20),
        SessionAction("core.session.archive", "session.archive", "Archive", 30),
        SessionAction("core.session.delete", "session.delete", "Delete", 40, isDestructive: true),
    ];

    private static WorkspacePaneContribution Pane(
        string id,
        string paneId,
        string icon,
        string title,
        int order)
        => new()
        {
            Id = id,
            Area = WorkspaceContributionAreas.ToolPanes,
            PaneId = paneId,
            Icon = icon,
            FallbackTitle = title,
            TitleKey = $"workspace.pane.{paneId}",
            Order = order,
            DefaultLocation = WorkspacePaneLocation.Right,
        };

    private static WorkspaceCommandContribution Command(
        string id,
        string commandId,
        string title,
        int order)
        => new()
        {
            Id = id,
            Area = WorkspaceContributionAreas.Commands,
            CommandId = commandId,
            FallbackTitle = title,
            TitleKey = $"workspace.command.{commandId[(commandId.LastIndexOf('.') + 1)..]}",
            Order = order,
        };

    private static WorkspaceSidebarContribution Sidebar(
        string id,
        string sidebarId,
        string title,
        int order)
        => new()
        {
            Id = id,
            Area = WorkspaceContributionAreas.Sidebar,
            SidebarId = sidebarId,
            FallbackTitle = title,
            TitleKey = $"workspace.sidebar.{sidebarId}",
            Order = order,
        };

    private static WorkspaceSettingsContribution Settings(
        string id,
        string route,
        string title,
        int order)
        => new()
        {
            Id = id,
            Area = WorkspaceContributionAreas.Settings,
            Route = route,
            FallbackTitle = title,
            TitleKey = $"workspace.settings.{title.ToLowerInvariant()}",
            Order = order,
        };

    private static WorkspaceSessionActionContribution SessionAction(
        string id,
        string actionId,
        string title,
        int order,
        bool isDestructive = false)
        => new()
        {
            Id = id,
            Area = WorkspaceContributionAreas.SessionActions,
            ActionId = actionId,
            FallbackTitle = title,
            TitleKey = $"workspace.sessionAction.{actionId[(actionId.LastIndexOf('.') + 1)..]}",
            Order = order,
            IsDestructive = isDestructive,
        };
}
