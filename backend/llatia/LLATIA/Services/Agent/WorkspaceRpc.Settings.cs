using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.ComputerUse;
using LLATIA.SettingsSchema;

namespace LLATIA.Services.Agent;

public sealed partial class WorkspaceRpc
{
    private async Task<object?> InvokeSettingsAsync(string method, JsonElement args, CancellationToken ct)
    {
        switch (method)
        {
            case "skills.modes.get": return await _settings.GetSkillModesAsync(ct);
            case "skills.mode.set":
                if(_gateway.IsRemoteWorkspace)throw new NotSupportedException("Manage skill mode filters on the remote Agent.");
                await _settings.SetSkillModeAsync(Text(args,"name"),Text(args,"mode"),Boolean(args,"enabled"),ct);return true;
            case "skills.rescan":await LocalEngine.ReloadSkillPreferencesAsync(true,ct);return true;
            case "scheduled.list": case "scheduled.tools": case "scheduled.history": case "scheduled.add": case "scheduled.update": case "scheduled.delete": case "scheduled.toggle": case "scheduled.fire":
                if(_gateway.IsRemoteWorkspace)throw new NotSupportedException("Manage detailed schedules on the remote Agent.");
                return await LocalEngine.InvokeWorkspaceSchedulerAsync(method,args,ct);
            case "extensions.catalog": return Extensions.Query(Optional(args, "query"), Optional(args, "kind"), Optional(args, "origin"), Integer(args, "offset", 0), Integer(args, "limit", 30));
            case "extensions.details": return Extensions.Details(Text(args, "id"));
            case "extensions.import": return await Extensions.ImportAsync(Text(args, "id"), ct);
            case "extensions.syncSkills": return await Extensions.SyncSkillsAsync(ct);
            case "plugins.list": return Extensions.NativePlugins();
            case "plugins.preview": return Extensions.PreviewNative(Text(args, "path"));
            case "plugins.install": return await Extensions.InstallNativeAsync(Text(args, "path"), ct);
            case "plugins.enabled": return await Extensions.EnableNativeAsync(Text(args, "id"), Boolean(args, "enabled"), ct);
            case "plugins.uninstall": return await Extensions.UninstallNativeAsync(Text(args, "id"), ct);
            case "settings.sections":
                return DesktopSettingsSchema.Sections.Select(section => new
                {
                    section.Id, section.Title, section.Description,
                    fieldCount = DesktopSettingsSchema.AgentDescriptors.Count(field => field.SectionId == section.Id && !field.IsSecret && !field.IsWriteOnly),
                }).ToArray();
            case "settings.search": return DesktopSettingsSchema.Search(Optional(args, "query"), 60);
            case "settings.index":
                return DesktopSettingsSchema.AgentDescriptors.Where(field => !field.IsSecret && !field.IsWriteOnly)
                    .Select(field => new { field.Key, field.SectionId, label = field.DisplayName, description = field.PlainLanguage }).ToArray();
            case "config.section": return await _settings.GetConfigSectionAsync(Text(args, "sectionId"), ct);
            case "config.preview": return await _settings.PreviewConfigValueAsync(Text(args, "key"), ReadValue(args), ct);
            case "config.apply": return await _settings.ApplyConfigValueAsync(Text(args, "previewId"), ct);
            case "config.save": return await _settings.SaveConfigValueAsync(Text(args, "key"), ReadValue(args), ct);
            case "config.reset": return await _settings.ResetConfigValueAsync(Text(args, "key"), ct);
            case "config.export": return await _settings.ExportConfigJsonAsync(ct);
            case "config.import.preview": return await _settings.PreviewConfigImportAsync(Text(args, "json"), ct);
            case "config.import.apply": return await _settings.ApplyConfigImportAsync(Text(args, "previewId"), ct);
            case "config.import.rollback": return await _settings.RollbackConfigImportAsync(Text(args, "rollbackId"), ct);
            case "config.paths": return _settings.GetConfigurationPaths();
            case "config.inspect": return await _settings.InspectConfigurationAsync(ct);
            case "endpoints.list": return await _settings.GetCustomEndpointsAsync(ct);
            case "endpoints.save": return await _settings.SaveCustomEndpointAsync(Read<AgentCustomEndpointUpdate>(args), ct);
            case "endpoints.validate": return await _settings.ValidateCustomEndpointAsync(Read<AgentCustomEndpointUpdate>(args), ct);
            case "endpoints.activate": return await _settings.ActivateCustomEndpointAsync(Text(args, "id"), ct);
            case "endpoints.delete": return await _settings.DeleteCustomEndpointAsync(Text(args, "id"), ct);
            case "auxiliary.list": return await _settings.GetAuxiliaryModelsAsync(ct);
            case "auxiliary.save": return await _settings.SaveAuxiliaryModelAsync(Text(args, "task"), Optional(args, "provider") ?? "", Optional(args, "model") ?? "", ct);
            case "auxiliary.reset": await _settings.ResetAuxiliaryModelAsync(Text(args, "task"), ct); return true;
            case "fallback.get": return await _settings.GetFallbackRoutesAsync(ct);
            case "fallback.save": await _settings.SaveFallbackRoutesAsync(Read<AgentFallbackRouteSettings[]>(args.GetProperty("routes")), ct); return true;
            case "provider.accounts": return await _settings.GetProviderAccountsAsync(ct);
            case "provider.disconnect": return await _settings.DisconnectProviderAccountAsync(Text(args, "providerId"), ct);
            case "credential.list": return await _settings.GetCredentialsAsync(Optional(args, "category") ?? "all", ct);
            case "credential.save": return await _settings.SaveCredentialAsync(Text(args, "key"), Text(args, "value"), ct);
            case "credential.delete": await _settings.DeleteCredentialAsync(Text(args, "key"), ct); return true;
            case "credential.health": return await _settings.GetSecretSourceHealthAsync(ct);
            case "network.get": return await _settings.GetNetworkPolicyAsync(ct);
            case "network.request": return await _settings.RequestNetworkEndpointAsync(Text(args, "domain"), Integer(args, "port", 443), Text(args, "reason"), ct);
            case "computer.get": return await _settings.GetComputerUseAsync(ct);
            case "computer.inspect": return await _settings.InspectComputerUseAsync(ct);
            case "computer.policy": return new { confirmationText = ComputerUseSafetyPolicy.SecondConfirmationText };
            case "computer.enable": return await _settings.EnableComputerUseAsync(Read<AgentComputerUseEnableRequest>(args), ct);
            case "computer.disable": return await _settings.DisableComputerUseAsync(ct);
            case "computer.stop": _settings.EmergencyStopComputerUse(); return true;
            case "mcp.catalog": return await _settings.GetMcpCatalogAsync(ct);
            case "mcp.import": return await _settings.ImportMcpCatalogEntryAsync(Text(args, "name"), ct);
            case "mcp.runtime": return await _settings.GetMcpRuntimeAsync(ct);
            case "mcp.connections":
                if(_gateway.IsRemoteWorkspace)throw new NotSupportedException("Manage detailed MCP connections on the remote Agent.");
                return await _settings.GetMcpConnectionsAsync(ct);
            case "mcp.connection.add":
                if(_gateway.IsRemoteWorkspace)throw new NotSupportedException("Manage detailed MCP connections on the remote Agent.");
                await _settings.SaveMcpConnectionAsync(Read<AgentMcpConnectionUpdate>(args),ct);return true;
            case "mcp.status": return LocalEngine.McpConnectionStatus;
            case "mcp.tools": return LocalEngine.GetMcpToolNames(Text(args,"name"));
            case "mcp.autoReload": return await _settings.SaveMcpAutoReloadAsync(Boolean(args, "enabled"), ct);
            case "mcp.reload": return await _settings.ReloadMcpAsync(ct);
            case "skills.content": RequireLocalSettings(); return await _settings.GetSkillContentAsync(Text(args, "name"), ct);
            case "skills.pending": RequireLocalSettings(); return await _settings.GetPendingSkillWritesAsync(ct);
            case "skills.review": RequireLocalSettings(); return await _settings.ReviewSkillWriteAsync(Text(args, "id"), Boolean(args, "approve"), ct);
            case "skills.trust": RequireLocalSettings(); return await _settings.GetProjectSkillTrustAsync(Optional(args, "directory"), ct);
            case "skills.trust.set": RequireLocalSettings(); return await _settings.SetProjectSkillTrustAsync(Text(args, "directory"), Boolean(args, "trusted"), ct);
            case "cron.output": RequireLocalSettings(); return await _settings.GetCronOutputAsync(Text(args, "id"), ct);
            case "sessions.deleted": return await _settings.GetArchivedSessionsAsync(ct);
            case "sessions.restore": await _settings.RestoreArchivedSessionAsync(Text(args, "sessionId"), ct); return true;
            case "sessions.purge": await _settings.PermanentlyDeleteArchivedSessionAsync(Text(args, "sessionId"), ct); return true;
            default: throw new NotSupportedException("Unknown workspace method.");
        }
    }

    private ExtensionCatalogService Extensions => _extensions ?? throw new NotSupportedException("The extension service is unavailable.");

    private void RequireLocalSettings()
    {
        if (_gateway.IsRemoteWorkspace) throw new NotSupportedException("Manage this operation in the remote Agent's settings.");
    }

    private static object? ReadValue(JsonElement args) => args.TryGetProperty("value", out var value)
        ? ReadSettingValue(value) : throw new ArgumentException("A setting value is required.");

    private static object? ReadSettingValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => value.EnumerateObject().ToDictionary(item => item.Name, item => ReadSettingValue(item.Value), StringComparer.Ordinal),
        JsonValueKind.Array => value.EnumerateArray().Select(ReadSettingValue).ToArray(),
        JsonValueKind.Number when value.TryGetInt64(out var integer) => integer,
        JsonValueKind.Number => value.GetDouble(),
        JsonValueKind.String => value.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null => null,
        _ => throw new ArgumentException("Unsupported setting value."),
    };
}
