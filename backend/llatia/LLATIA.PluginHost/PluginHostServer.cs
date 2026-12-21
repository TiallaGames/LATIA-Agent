using System.Reflection;
using System.Text;
using System.Text.Json;
using LLATIA.PluginSdk;

namespace LLATIA.PluginHost;

internal sealed class PluginHostServer : IAsyncDisposable
{
    private readonly TextReader _input;
    private readonly TextWriter _output;
    private readonly SemaphoreSlim _writerGate = new(1, 1);
    private readonly SemaphoreSlim _requestGate = new(1, 1);
    private readonly SemaphoreSlim _requestSlots = new(16, 16);
    private readonly CancellationTokenSource _stopping = new();
    private readonly HostBrokerProxy _broker;
    private readonly List<Task> _requests = [];
    private PluginLoadContext? _loadContext;
    private ILlatiaPlugin? _plugin;
    private PluginDescriptor? _descriptor;
    private int _disposed;

    public PluginHostServer(TextReader input, TextWriter output)
    {
        _input = input ?? throw new ArgumentNullException(nameof(input));
        _output = output ?? throw new ArgumentNullException(nameof(output));
        _broker = new HostBrokerProxy(SendAsync);
    }

    public async Task<int> RunAsync()
    {
        while (!_stopping.IsCancellationRequested)
        {
            var line = await _input.ReadLineAsync(_stopping.Token).ConfigureAwait(false);
            if (line is null)
            {
                break;
            }
            if (Encoding.UTF8.GetByteCount(line) > PluginProtocol.MaximumMessageBytes)
            {
                await SendProtocolErrorAsync("message_too_large", "RPC message exceeds the byte limit.")
                    .ConfigureAwait(false);
                return 65;
            }

            PluginRpcEnvelope? envelope;
            try
            {
                envelope = JsonSerializer.Deserialize<PluginRpcEnvelope>(line, PluginRpcJson.Options);
            }
            catch (JsonException)
            {
                await SendProtocolErrorAsync("invalid_json", "RPC message is invalid JSON.")
                    .ConfigureAwait(false);
                continue;
            }

            if (envelope is null || envelope.ProtocolVersion != PluginProtocol.CurrentVersion)
            {
                await SendProtocolErrorAsync("protocol_mismatch", "Unsupported plugin RPC version.")
                    .ConfigureAwait(false);
                continue;
            }
            if (envelope.Kind == PluginRpcMessageKind.BrokerResponse)
            {
                _broker.TryComplete(envelope);
                continue;
            }
            if (envelope.Kind != PluginRpcMessageKind.Request)
            {
                await ReplyFailureAsync(envelope.Id, "message_kind", "Unexpected RPC message kind.")
                    .ConfigureAwait(false);
                continue;
            }

            if (!_requestSlots.Wait(0))
            {
                await ReplyFailureAsync(envelope.Id, "host_busy", "PluginHost reached its pending invocation limit.")
                    .ConfigureAwait(false);
                continue;
            }
            var task = HandleRequestSeriallyAsync(envelope);
            lock (_requests)
            {
                _requests.Add(task);
                _requests.RemoveAll(static request => request.IsCompleted);
            }
        }

        _stopping.Cancel();
        Task[] outstanding;
        lock (_requests)
        {
            outstanding = _requests.ToArray();
        }
        try
        {
            await Task.WhenAll(outstanding).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch
        {
        }
        return 0;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _stopping.Cancel();
        _broker.Dispose();
        if (_plugin is not null)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await _plugin.StopAsync(timeout.Token).AsTask().WaitAsync(timeout.Token).ConfigureAwait(false); } catch { }
            try { await _plugin.DisposeAsync().AsTask().WaitAsync(timeout.Token).ConfigureAwait(false); } catch { }
            _plugin = null;
        }
        _descriptor = null;
        _loadContext?.Unload();
        _loadContext = null;
        _writerGate.Dispose();
        _requestGate.Dispose();
        _stopping.Dispose();
    }

    private async Task HandleRequestSeriallyAsync(PluginRpcEnvelope envelope)
    {
        var entered = false;
        try
        {
            await _requestGate.WaitAsync(_stopping.Token).ConfigureAwait(false);
            entered = true;
            switch (envelope.Method)
            {
                case "host.start":
                    await StartPluginAsync(envelope).ConfigureAwait(false);
                    break;
                case "host.ping":
                    await ReplyAsync(envelope.Id, PluginRpcJson.ToElement(new
                    {
                        ready = _plugin is not null,
                        pluginId = _descriptor?.PluginId,
                        protocolVersion = PluginProtocol.CurrentVersion,
                    })).ConfigureAwait(false);
                    break;
                case "plugin.invoke":
                    await InvokeAsync(envelope).ConfigureAwait(false);
                    break;
                case "host.stop":
                    await StopPluginAsync(envelope.Id).ConfigureAwait(false);
                    break;
                default:
                    await ReplyFailureAsync(envelope.Id, "unknown_method", "Unknown RPC method.")
                        .ConfigureAwait(false);
                    break;
            }
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            await ReplyFailureAsync(
                envelope.Id,
                "host_failure",
                HostErrorRedactor.SafeMessage(exception)).ConfigureAwait(false);
        }
        finally
        {
            if (entered) _requestGate.Release();
            _requestSlots.Release();
        }
    }

    private async Task StartPluginAsync(PluginRpcEnvelope envelope)
    {
        if (_plugin is not null)
        {
            await ReplyFailureAsync(envelope.Id, "already_started", "PluginHost already has a plugin.")
                .ConfigureAwait(false);
            return;
        }

        var request = envelope.Payload.Deserialize<PluginHostStartRequest>(PluginRpcJson.Options)
            ?? throw new InvalidDataException("Plugin start request is missing.");
        ValidateIdentifier(request.PluginId, nameof(request.PluginId));
        ValidateIdentifier(request.EntryType, nameof(request.EntryType));
        if (!string.Equals(request.PrivateDataRoot, "plugin-data", StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException("Plugin private data must use the brokered logical root.");
        }
        var assemblyPath = Path.GetFullPath(request.AssemblyPath);
        var workingRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Environment.CurrentDirectory));
        if (!IsUnderRoot(workingRoot, assemblyPath) || !File.Exists(assemblyPath))
        {
            throw new UnauthorizedAccessException("Plugin assembly is outside the isolated package root.");
        }

        _loadContext = new PluginLoadContext(assemblyPath);
        var assembly = _loadContext.LoadFromAssemblyPath(assemblyPath);
        var entryType = assembly.GetType(request.EntryType, throwOnError: true, ignoreCase: false)
            ?? throw new TypeLoadException("Plugin entry type was not found.");
        if (!typeof(ILlatiaPlugin).IsAssignableFrom(entryType) || entryType.IsAbstract)
        {
            throw new TypeLoadException("Plugin entry type does not implement ILlatiaPlugin.");
        }
        _plugin = Activator.CreateInstance(entryType) as ILlatiaPlugin
            ?? throw new InvalidOperationException("Plugin entry type could not be constructed.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var descriptor = await _plugin.InitializeAsync(new PluginInitializationContext
        {
            PluginId = request.PluginId,
            PluginVersion = request.PluginVersion,
            PrivateDataRoot = "plugin-data",
            Broker = _broker,
            GrantedCapabilityIds = request.GrantedCapabilityIds,
            HostMetadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["protocol"] = PluginProtocol.CurrentVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["isolation"] = "brokered-process",
            },
        }, timeout.Token).ConfigureAwait(false);
        ValidateDescriptor(request, descriptor);
        _descriptor = descriptor;
        await ReplyAsync(envelope.Id, PluginRpcJson.ToElement(descriptor)).ConfigureAwait(false);
    }

    private async Task InvokeAsync(PluginRpcEnvelope envelope)
    {
        var plugin = _plugin ?? throw new InvalidOperationException("Plugin is not started.");
        var invocation = envelope.Payload.Deserialize<PluginInvocation>(PluginRpcJson.Options)
            ?? throw new InvalidDataException("Plugin invocation is missing.");
        if (invocation.DeadlineUtc <= DateTimeOffset.UtcNow)
        {
            await ReplyFailureAsync(envelope.Id, "deadline_exceeded", "Invocation deadline elapsed.")
                .ConfigureAwait(false);
            return;
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
        timeout.CancelAfter(invocation.DeadlineUtc - DateTimeOffset.UtcNow);
        try
        {
            var result = await plugin.InvokeAsync(invocation, timeout.Token).ConfigureAwait(false);
            await ReplyAsync(envelope.Id, PluginRpcJson.ToElement(result)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            await ReplyFailureAsync(envelope.Id, "deadline_exceeded", "Plugin invocation timed out.")
                .ConfigureAwait(false);
        }
    }

    private async Task StopPluginAsync(string requestId)
    {
        if (_plugin is not null)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await _plugin.StopAsync(timeout.Token).ConfigureAwait(false); } catch { }
        }
        await ReplyAsync(requestId, PluginRpcJson.ToElement(new { stopped = true }))
            .ConfigureAwait(false);
        _stopping.Cancel();
    }

    private async ValueTask SendAsync(PluginRpcEnvelope envelope, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(envelope, PluginRpcJson.Options);
        if (Encoding.UTF8.GetByteCount(json) > PluginProtocol.MaximumMessageBytes)
        {
            throw new InvalidDataException("RPC response exceeds the byte limit.");
        }
        await _writerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _output.WriteLineAsync(json.AsMemory(), cancellationToken).ConfigureAwait(false);
            await _output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writerGate.Release();
        }
    }

    private ValueTask ReplyAsync(string id, JsonElement payload) => SendAsync(new PluginRpcEnvelope
    {
        Kind = PluginRpcMessageKind.Response,
        Id = id,
        Payload = payload,
    }, _stopping.Token);

    private ValueTask ReplyFailureAsync(string id, string code, string message) => SendAsync(new PluginRpcEnvelope
    {
        Kind = PluginRpcMessageKind.Response,
        Id = id,
        Success = false,
        ErrorCode = code,
        RedactedError = message,
        Payload = PluginRpcJson.ToElement(new { }),
    }, CancellationToken.None);

    private ValueTask SendProtocolErrorAsync(string code, string message) => SendAsync(new PluginRpcEnvelope
    {
        Kind = PluginRpcMessageKind.Event,
        Id = "protocol_" + Guid.NewGuid().ToString("N"),
        Method = "host.protocolError",
        Success = false,
        ErrorCode = code,
        RedactedError = message,
        Payload = PluginRpcJson.ToElement(new { }),
    }, CancellationToken.None);

    private static void ValidateDescriptor(PluginHostStartRequest request, PluginDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (descriptor.ProtocolVersion != PluginProtocol.CurrentVersion
            || !string.Equals(descriptor.PluginId, request.PluginId, StringComparison.Ordinal)
            || !string.Equals(descriptor.Version, request.PluginVersion, StringComparison.Ordinal))
        {
            throw new InvalidDataException("Plugin descriptor does not match its signed manifest.");
        }
        var contributionIds = descriptor.Tools.Select(tool => tool.Id)
            .Concat(descriptor.UiContributions.Select(item => item.Id))
            .Concat(descriptor.McpContributions.Select(item => item.Id))
            .Concat(descriptor.BackgroundCapabilities.Select(item => item.Id))
            .ToArray();
        foreach (var id in contributionIds)
        {
            ValidateIdentifier(id, "contribution id");
        }
        if (contributionIds.Distinct(StringComparer.Ordinal).Count() != contributionIds.Length)
        {
            throw new InvalidDataException("Plugin descriptor contains duplicate contribution ids.");
        }
    }

    private static void ValidateIdentifier(string value, string name)
    {
        if (string.IsNullOrWhiteSpace(value)
            || value.Length > PluginProtocol.MaximumIdentifierLength
            || value.Any(character => !(char.IsLetterOrDigit(character)
                || character is '.' or '_' or '-' or ':' or '+')))
        {
            throw new InvalidDataException($"Invalid {name}.");
        }
    }

    private static bool IsUnderRoot(string root, string candidate)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return string.Equals(root, candidate, comparison)
            || candidate.StartsWith(root + Path.DirectorySeparatorChar, comparison)
            || candidate.StartsWith(root + Path.AltDirectorySeparatorChar, comparison);
    }
}
