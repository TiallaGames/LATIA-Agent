using LLATIA.PluginSdk;

namespace LLATIA.Core.Plugins;

public enum PluginRuntimeState
{
    Stopped,
    Starting,
    Ready,
    OpenCircuit,
    Quarantined,
    Failed,
}

public sealed record PluginRuntimeHealth
{
    public required string PluginId { get; init; }
    public PluginRuntimeState State { get; init; }
    public int ConsecutiveFailures { get; init; }
    public DateTimeOffset? CircuitOpenUntilUtc { get; init; }
    public string? RedactedReason { get; init; }
    public string IsolationBackend { get; init; } = "not-started";
    public long Invocations { get; init; }
    public long Timeouts { get; init; }
}

public interface IPluginRuntimeSupervisor : IAsyncDisposable
{
    IReadOnlyList<PluginRuntimeHealth> Health { get; }

    ValueTask<PluginDescriptor> StartAsync(
        AgentPlugin plugin,
        CancellationToken cancellationToken = default);

    ValueTask StopAsync(
        AgentPluginId pluginId,
        CancellationToken cancellationToken = default);

    ValueTask<PluginInvocationResult> InvokeAsync(
        AgentPlugin plugin,
        PluginInvocation invocation,
        CancellationToken cancellationToken = default);

    ValueTask QuarantineAsync(
        AgentPluginId pluginId,
        string redactedReason,
        CancellationToken cancellationToken = default);

    ValueTask<bool> ClearQuarantineAsync(
        AgentPluginId pluginId,
        CancellationToken cancellationToken = default);
}

public interface IPluginContributionPublisher
{
    void Replace(
        AgentPluginId pluginId,
        string publisherId,
        IReadOnlyList<AgentPluginUiContribution> contributions);

    void Remove(AgentPluginId pluginId);
}

public sealed class NullPluginContributionPublisher : IPluginContributionPublisher
{
    public static NullPluginContributionPublisher Instance { get; } = new();
    public void Replace(AgentPluginId pluginId, string publisherId, IReadOnlyList<AgentPluginUiContribution> contributions) { }
    public void Remove(AgentPluginId pluginId) { }
}

public interface IPluginNetworkGrantManager
{
    void Replace(
        AgentPluginId pluginId,
        string packageDigestSha256,
        string permissionFingerprint,
        IReadOnlyList<AgentPluginNetworkCapability> capabilities);

    void Remove(AgentPluginId pluginId);

    bool IsAuthorizationActive(
        AgentPluginId pluginId,
        string packageDigestSha256,
        string permissionFingerprint);

    bool IsGranted(
        AgentPluginId pluginId,
        string packageDigestSha256,
        string permissionFingerprint,
        string capabilityId,
        Uri uri,
        string method);
}

public sealed class NullPluginNetworkGrantManager : IPluginNetworkGrantManager
{
    public static NullPluginNetworkGrantManager Instance { get; } = new();
    public void Replace(AgentPluginId pluginId, string packageDigestSha256, string permissionFingerprint, IReadOnlyList<AgentPluginNetworkCapability> capabilities) { }
    public void Remove(AgentPluginId pluginId) { }
    public bool IsAuthorizationActive(AgentPluginId pluginId, string packageDigestSha256, string permissionFingerprint) => false;
    public bool IsGranted(AgentPluginId pluginId, string packageDigestSha256, string permissionFingerprint, string capabilityId, Uri uri, string method) => false;
}
