using System.Text.Json;

namespace LLATIA.PluginSdk;

public static class PluginProtocol
{
    public const int CurrentVersion = 1;
    public const int MinimumVersion = 1;
    public const int MaximumIdentifierLength = 128;
    public const int MaximumMessageBytes = 1024 * 1024;
}

public interface ILlatiaPlugin : IAsyncDisposable
{
    ValueTask<PluginDescriptor> InitializeAsync(
        PluginInitializationContext context,
        CancellationToken cancellationToken = default);

    ValueTask<PluginInvocationResult> InvokeAsync(
        PluginInvocation invocation,
        CancellationToken cancellationToken = default);

    ValueTask StopAsync(CancellationToken cancellationToken = default);
}

public interface IPluginBroker
{
    ValueTask<PluginBrokerResult> ReadFileAsync(
        string capabilityId,
        string path,
        CancellationToken cancellationToken = default);

    ValueTask<PluginBrokerResult> WriteFileAsync(
        string capabilityId,
        string path,
        ReadOnlyMemory<byte> content,
        CancellationToken cancellationToken = default);

    ValueTask<PluginBrokerResult> SendHttpAsync(
        PluginHttpRequest request,
        CancellationToken cancellationToken = default);

    ValueTask<PluginBrokerResult> UseSecretAsync(
        string capabilityId,
        string operation,
        JsonElement input,
        CancellationToken cancellationToken = default);
}

public sealed record PluginInitializationContext
{
    public required string PluginId { get; init; }
    public required string PluginVersion { get; init; }
    public required string PrivateDataRoot { get; init; }
    public required IPluginBroker Broker { get; init; }
    public IReadOnlyList<string> GrantedCapabilityIds { get; init; } = [];
    public IReadOnlyDictionary<string, string> HostMetadata { get; init; } =
        new Dictionary<string, string>(StringComparer.Ordinal);
}

public sealed record PluginDescriptor
{
    public required string PluginId { get; init; }
    public required string Version { get; init; }
    public int ProtocolVersion { get; init; } = PluginProtocol.CurrentVersion;
    public IReadOnlyList<PluginToolDescriptor> Tools { get; init; } = [];
    public IReadOnlyList<PluginUiDescriptor> UiContributions { get; init; } = [];
    public IReadOnlyList<PluginMcpDescriptor> McpContributions { get; init; } = [];
    public IReadOnlyList<PluginBackgroundDescriptor> BackgroundCapabilities { get; init; } = [];
    public bool SupportsBackgroundWork { get; init; }
}

public sealed record PluginToolDescriptor
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string Description { get; init; } = string.Empty;
    public JsonElement InputSchema { get; init; }
    public int TimeoutMilliseconds { get; init; } = 30_000;
    public int MaximumResultCharacters { get; init; } = 64_000;
}

public sealed record PluginUiDescriptor
{
    public required string Id { get; init; }
    public required string Area { get; init; }
    public required string Kind { get; init; }
    public required string Title { get; init; }
    public string? CommandId { get; init; }
    public string? Route { get; init; }
    public string? Icon { get; init; }
    public int Order { get; init; }
}

public sealed record PluginMcpDescriptor
{
    public required string Id { get; init; }
    public required string ConnectorId { get; init; }
    public string Transport { get; init; } = "broker";
}

public sealed record PluginBackgroundDescriptor
{
    public required string Id { get; init; }
    public int MinimumIntervalSeconds { get; init; }
    public int MaximumRunSeconds { get; init; }
}

public enum PluginInvocationKind
{
    Tool,
    Mcp,
    Command,
    Background,
    Health,
}

public sealed record PluginInvocation
{
    public required string RequestId { get; init; }
    public required PluginInvocationKind Kind { get; init; }
    public required string Target { get; init; }
    public JsonElement Input { get; init; }
    public string? SessionId { get; init; }
    public DateTimeOffset DeadlineUtc { get; init; }
}

public sealed record PluginInvocationResult
{
    public bool Success { get; init; }
    public JsonElement Output { get; init; }
    public string? ErrorCode { get; init; }
    public string? RedactedError { get; init; }

    public static PluginInvocationResult Failure(string code, string message) =>
        new() { Success = false, ErrorCode = code, RedactedError = message };
}

public sealed record PluginHttpRequest
{
    public required string CapabilityId { get; init; }
    public required string Method { get; init; }
    public required string Uri { get; init; }
    public IReadOnlyDictionary<string, string> Headers { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    public byte[]? Body { get; init; }
}

public sealed record PluginBrokerResult
{
    public bool Success { get; init; }
    public byte[]? Content { get; init; }
    public string? ContentType { get; init; }
    public int? StatusCode { get; init; }
    public string? ErrorCode { get; init; }
    public string? RedactedError { get; init; }

    public static PluginBrokerResult Denied(string code, string message) =>
        new() { Success = false, ErrorCode = code, RedactedError = message };
}
