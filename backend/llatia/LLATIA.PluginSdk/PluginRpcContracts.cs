using System.Text.Json;
using System.Text.Json.Serialization;

namespace LLATIA.PluginSdk;

public enum PluginRpcMessageKind
{
    Request,
    Response,
    BrokerRequest,
    BrokerResponse,
    Event,
}

public sealed record PluginRpcEnvelope
{
    public int ProtocolVersion { get; init; } = PluginProtocol.CurrentVersion;
    public required PluginRpcMessageKind Kind { get; init; }
    public required string Id { get; init; }
    public string? Method { get; init; }
    public JsonElement Payload { get; init; }
    public bool Success { get; init; } = true;
    public string? ErrorCode { get; init; }
    public string? RedactedError { get; init; }
}

public sealed record PluginHostStartRequest
{
    public required string PluginId { get; init; }
    public required string PluginVersion { get; init; }
    public required string AssemblyPath { get; init; }
    public required string EntryType { get; init; }
    public required string PrivateDataRoot { get; init; }
    public IReadOnlyList<string> GrantedCapabilityIds { get; init; } = [];
}

public sealed record PluginBrokerCall
{
    public required string Operation { get; init; }
    public required string CapabilityId { get; init; }
    public string? Path { get; init; }
    public string? Method { get; init; }
    public string? Uri { get; init; }
    public IReadOnlyDictionary<string, string> Headers { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    public byte[]? Content { get; init; }
    public JsonElement Input { get; init; }
}

public static class PluginRpcJson
{
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        MaxDepth = 32,
    };

    public static JsonElement ToElement<T>(T value) =>
        JsonSerializer.SerializeToElement(value, Options);
}
