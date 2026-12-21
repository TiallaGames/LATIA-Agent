using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLATIA.Agent.Config;

namespace LLATIA.Agent.Mcp;

internal sealed record McpManifestTool
{
    public required string Name { get; init; }

    public string Description { get; init; } = string.Empty;

    public JsonObject InputSchema { get; init; } = new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject(),
    };

    public bool? ReadOnlyHint { get; init; }
}

internal sealed record McpManifestCapabilities
{
    public bool Resources { get; init; }

    public bool Prompts { get; init; }
}

internal sealed record McpServerManifest
{
    public required string Fingerprint { get; init; }

    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;

    public IReadOnlyList<McpManifestTool> Tools { get; init; } = Array.Empty<McpManifestTool>();

    public McpManifestCapabilities Capabilities { get; init; } = new();
}

internal sealed class McpManifestCache
{
    internal const int FormatVersion = 1;
    internal const int MaximumServers = 64;
    internal const int MaximumToolsPerServer = 512;
    internal const int MaximumSchemaBytes = 128 * 1024;
    internal const long MaximumCacheBytes = 2L * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private readonly SemaphoreSlim _gate = new(1, 1);

    public McpManifestCache(AgentHome home)
    {
        ArgumentNullException.ThrowIfNull(home);
        CachePath = Path.Combine(home.Directory, "mcp-manifests.json");
    }

    internal string CachePath { get; }

    internal async Task<McpServerManifest?> TryReadAsync(
        string serverName,
        string fingerprint,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverName);
        ArgumentException.ThrowIfNullOrWhiteSpace(fingerprint);
        try
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var document = await ReadDocumentCoreAsync(cancellationToken).ConfigureAwait(false);
                if (document is null
                    || !document.Servers.TryGetValue(serverName, out var manifest)
                    || !string.Equals(
                        manifest.Fingerprint,
                        fingerprint,
                        StringComparison.Ordinal)
                    || !IsValidManifest(manifest))
                {
                    return null;
                }

                return Clone(manifest);
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (Exception exception) when (IsCacheFailure(exception))
        {
            return null;
        }
    }

    internal async Task<bool> TryWriteAsync(
        string serverName,
        McpServerManifest manifest,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverName);
        ArgumentNullException.ThrowIfNull(manifest);
        if (!IsValidManifest(manifest))
        {
            return false;
        }

        try
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var current = await ReadDocumentCoreAsync(cancellationToken).ConfigureAwait(false)
                    ?? new McpManifestCacheDocument();
                var entries = current.Servers
                    .Where(pair => pair.Value is not null && IsValidManifest(pair.Value))
                    .ToDictionary(
                        pair => pair.Key,
                        pair => pair.Value,
                        StringComparer.Ordinal);
                entries[serverName] = Clone(manifest with { UpdatedAt = DateTimeOffset.UtcNow });
                entries = entries
                    .OrderByDescending(pair => pair.Value.UpdatedAt)
                    .ThenBy(pair => pair.Key, StringComparer.Ordinal)
                    .Take(MaximumServers)
                    .ToDictionary(
                        pair => pair.Key,
                        pair => pair.Value,
                        StringComparer.Ordinal);

                string json;
                while (true)
                {
                    json = JsonSerializer.Serialize(
                        new McpManifestCacheDocument
                        {
                            Version = FormatVersion,
                            Servers = entries,
                        },
                        JsonOptions);
                    if (Encoding.UTF8.GetByteCount(json) <= MaximumCacheBytes)
                    {
                        break;
                    }

                    var oldest = entries
                        .OrderBy(pair => pair.Value.UpdatedAt)
                        .ThenByDescending(pair => pair.Key, StringComparer.Ordinal)
                        .Select(pair => pair.Key)
                        .FirstOrDefault();
                    if (oldest is null || entries.Count == 1)
                    {
                        return false;
                    }
                    entries.Remove(oldest);
                }

                var directory = Path.GetDirectoryName(CachePath)!;
                Directory.CreateDirectory(directory);
                var temporary = Path.Combine(
                    directory,
                    $".{Path.GetFileName(CachePath)}.{Guid.NewGuid():N}.tmp");
                try
                {
                    await File.WriteAllTextAsync(
                        temporary,
                        json,
                        new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                        cancellationToken).ConfigureAwait(false);
                    File.Move(temporary, CachePath, overwrite: true);
                }
                finally
                {
                    try
                    {
                        File.Delete(temporary);
                    }
                    catch
                    {
                    }
                }

                return true;
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (Exception exception) when (IsCacheFailure(exception))
        {
            return false;
        }
    }

    internal static string ComputeFingerprint(McpServerConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var protocol = new JsonObject
        {
            ["cacheFormat"] = FormatVersion,
            ["transport"] = configuration.IsHttp ? "http" : "stdio",
            ["command"] = configuration.Command,
            ["arguments"] = ToJsonArray(configuration.Arguments),
            ["url"] = configuration.Url?.AbsoluteUri,
            ["environment"] = ToJsonObject(configuration.Environment),
            ["headers"] = ToJsonObject(configuration.Headers),
            ["supportsParallelToolCalls"] = configuration.SupportsParallelToolCalls,
            ["tools"] = new JsonObject
            {
                ["includeConfigured"] = configuration.Tools.HasIncludeFilter,
                ["include"] = ToJsonArray(configuration.Tools.Include.Order(StringComparer.Ordinal)),
                ["exclude"] = ToJsonArray(configuration.Tools.Exclude.Order(StringComparer.Ordinal)),
                ["prompts"] = configuration.Tools.Prompts,
                ["resources"] = configuration.Tools.Resources,
            },
            ["sampling"] = new JsonObject
            {
                ["enabled"] = configuration.Sampling.Enabled,
            },
            ["elicitation"] = new JsonObject
            {
                ["enabled"] = configuration.Elicitation.Enabled,
            },
            ["oauth"] = configuration.OAuth is null
                ? null
                : new JsonObject
                {
                    ["enabled"] = true,
                    ["redirectUri"] = configuration.OAuth.RedirectUri.AbsoluteUri,
                    ["clientId"] = configuration.OAuth.ClientId,
                    ["clientSecret"] = configuration.OAuth.ClientSecret,
                    ["scopes"] = ToJsonArray(configuration.OAuth.Scopes.Order(StringComparer.Ordinal)),
                    ["additionalAuthorizationParameters"] = ToJsonObject(
                        configuration.OAuth.AdditionalAuthorizationParameters),
                },
            ["tls"] = configuration.Tls is null
                ? null
                : new JsonObject
                {
                    ["clientCertificatePath"] = configuration.Tls.ClientCertificatePath,
                    ["clientKeyPath"] = configuration.Tls.ClientKeyPath,
                    ["clientKeyPassword"] = configuration.Tls.ClientKeyPassword,
                    ["serverCaCertificatePath"] = configuration.Tls.ServerCaCertificatePath,
                },
        };
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(protocol.ToJsonString()));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private async Task<McpManifestCacheDocument?> ReadDocumentCoreAsync(
        CancellationToken cancellationToken)
    {
        var info = new FileInfo(CachePath);
        if (!info.Exists || info.Length <= 0 || info.Length > MaximumCacheBytes)
        {
            return null;
        }

        var json = await File.ReadAllTextAsync(CachePath, cancellationToken).ConfigureAwait(false);
        var document = JsonSerializer.Deserialize<McpManifestCacheDocument>(json, JsonOptions);
        return document is { Version: FormatVersion }
               && document.Servers is not null
               && document.Servers.Count <= MaximumServers
            ? document
            : null;
    }

    private static bool IsValidManifest(McpServerManifest manifest)
    {
        if (string.IsNullOrWhiteSpace(manifest.Fingerprint)
            || manifest.Fingerprint.Length != 64
            || !manifest.Fingerprint.All(Uri.IsHexDigit)
            || manifest.Tools is null
            || manifest.Capabilities is null
            || manifest.Tools.Count > MaximumToolsPerServer)
        {
            return false;
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in manifest.Tools)
        {
            if (string.IsNullOrWhiteSpace(tool.Name)
                || tool.Name.Length > 256
                || tool.Description is null
                || tool.Description.Length > 8_192
                || tool.InputSchema is null
                || !names.Add(tool.Name)
                || Encoding.UTF8.GetByteCount(tool.InputSchema.ToJsonString()) > MaximumSchemaBytes)
            {
                return false;
            }
        }

        return true;
    }

    private static McpServerManifest Clone(McpServerManifest manifest) => manifest with
    {
        Tools = manifest.Tools.Select(tool => tool with
        {
            InputSchema = (JsonObject)tool.InputSchema.DeepClone(),
        }).ToArray(),
        Capabilities = manifest.Capabilities with { },
    };

    private static JsonArray ToJsonArray(IEnumerable<string> values)
    {
        var array = new JsonArray();
        foreach (var value in values)
        {
            array.Add(value);
        }
        return array;
    }

    private static JsonObject ToJsonObject(IReadOnlyDictionary<string, string> values)
    {
        var result = new JsonObject();
        foreach (var pair in values.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            result[pair.Key] = pair.Value;
        }
        return result;
    }

    private static bool IsCacheFailure(Exception exception) =>
        exception is not OutOfMemoryException
        && exception is not StackOverflowException
        && exception is not OperationCanceledException;

    private sealed record McpManifestCacheDocument
    {
        public int Version { get; init; }

        public IReadOnlyDictionary<string, McpServerManifest> Servers { get; init; }
            = new Dictionary<string, McpServerManifest>(StringComparer.Ordinal);
    }
}

internal sealed class McpConnectionSingleFlight
{
    private readonly object _gate = new();
    private Task? _task;

    public Task EnsureAsync(
        Func<CancellationToken, Task> initialize,
        CancellationToken lifetimeToken,
        CancellationToken callerToken)
    {
        ArgumentNullException.ThrowIfNull(initialize);
        callerToken.ThrowIfCancellationRequested();
        lifetimeToken.ThrowIfCancellationRequested();
        Task task;
        lock (_gate)
        {
            _task ??= initialize(lifetimeToken);
            task = _task;
        }

        return task.WaitAsync(callerToken);
    }

    internal Task? Current
    {
        get
        {
            lock (_gate)
            {
                return _task;
            }
        }
    }
}
