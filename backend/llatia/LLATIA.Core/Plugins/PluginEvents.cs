
using LLATIA.Core.Events;

namespace LLATIA.Core.Plugins;

public sealed record PluginDiscoveredEvent(string PluginId, int Skills, int Connectors) : DomainEvent
{
    public override string EventName => "PluginDiscovered";
    public override string Summary => $"Plugin discovered '{PluginId}' ({Skills} skill(s), {Connectors} connector(s))";
}

public sealed record PluginInstalledEvent(string PluginId, string Version) : DomainEvent
{
    public override string EventName => "PluginInstalled";
    public override string Summary => $"Plugin installed '{PluginId}' v{Version}";
}

public sealed record PluginValidatedEvent(string PluginId, bool Valid, int Warnings) : DomainEvent
{
    public override string EventName => "PluginValidated";
    public override string Summary => $"Plugin validated '{PluginId}': {(Valid ? "ok" : "invalid")} ({Warnings} warning(s))";
}

public sealed record PluginEnabledEvent(string PluginId, int Skills, int Connectors) : DomainEvent
{
    public override string EventName => "PluginEnabled";
    public override string Summary => $"Plugin enabled '{PluginId}' (+{Skills} skill(s), +{Connectors} connector(s))";
}

public sealed record PluginDisabledEvent(string PluginId) : DomainEvent
{
    public override string EventName => "PluginDisabled";
    public override string Summary => $"Plugin disabled '{PluginId}'";
}

public sealed record PluginUninstalledEvent(string PluginId) : DomainEvent
{
    public override string EventName => "PluginUninstalled";
    public override string Summary => $"Plugin uninstalled '{PluginId}'";
}

public sealed record PluginValidationFailedEvent(string PluginId, string Reason) : DomainEvent
{
    public override string EventName => "PluginValidationFailed";
    public override string Summary => $"Plugin validation failed '{PluginId}': {Reason}";
}

public sealed record PluginPermissionPreviewedEvent(string PluginId, int Requirements, bool RequiresApproval) : DomainEvent
{
    public override string EventName => "PluginPermissionPreviewed";
    public override string Summary => $"Plugin permission preview '{PluginId}': {Requirements} requirement(s)" + (RequiresApproval ? " (approval required)" : "");
}
