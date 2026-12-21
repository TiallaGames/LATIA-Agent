
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.PluginSdk;

namespace LLATIA.Core.Plugins;

public interface IAgentPluginService
{
    bool Enabled { get; }

    IReadOnlyList<AgentPlugin> Plugins { get; }

    AgentPlugin? Get(AgentPluginId id);

    void Refresh();

    AgentPluginValidationResult ValidatePackage(string sourcePath);

    AgentPluginPermissionPreview PreviewPermissions(string sourcePath);
    AgentPluginPermissionPreview PreviewPermissions(AgentPluginId id);

    Task<AgentPluginInstallResult> InstallAsync(AgentPluginInstallRequest request, CancellationToken cancellationToken = default);

    Task<AgentPluginInstallResult> UpdateAsync(AgentPluginId id, string sourcePath, CancellationToken cancellationToken = default);

    Task<AgentPluginInstallResult> RollbackAsync(AgentPluginId id, CancellationToken cancellationToken = default);

    Task<bool> EnableAsync(AgentPluginId id, CancellationToken cancellationToken = default);

    Task<bool> DisableAsync(AgentPluginId id, CancellationToken cancellationToken = default);

    Task<bool> UninstallAsync(AgentPluginId id, CancellationToken cancellationToken = default);

    ValueTask<PluginInvocationResult> InvokeAsync(
        AgentPluginId id,
        PluginInvocation invocation,
        CancellationToken cancellationToken = default);

    IReadOnlyList<PluginRuntimeHealth> RuntimeHealth { get; }

    Task<bool> ClearQuarantineAsync(AgentPluginId id, CancellationToken cancellationToken = default);

    IReadOnlyList<AgentPluginAuditEntry> RecentAudit(int max = 100);

    event Action? Changed;
}
