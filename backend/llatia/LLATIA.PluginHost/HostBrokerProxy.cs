using System.Collections.Concurrent;
using System.Text.Json;
using LLATIA.PluginSdk;

namespace LLATIA.PluginHost;

internal sealed class HostBrokerProxy : IPluginBroker, IDisposable
{
    private static readonly TimeSpan BrokerTimeout = TimeSpan.FromSeconds(20);
    private readonly Func<PluginRpcEnvelope, CancellationToken, ValueTask> _send;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<PluginBrokerResult>> _pending =
        new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _pendingSlots = new(16, 16);
    private int _disposed;

    public HostBrokerProxy(Func<PluginRpcEnvelope, CancellationToken, ValueTask> send) =>
        _send = send ?? throw new ArgumentNullException(nameof(send));

    public ValueTask<PluginBrokerResult> ReadFileAsync(
        string capabilityId,
        string path,
        CancellationToken cancellationToken = default) =>
        CallAsync(new PluginBrokerCall
        {
            Operation = "filesystem.read",
            CapabilityId = capabilityId,
            Path = path,
        }, cancellationToken);

    public ValueTask<PluginBrokerResult> WriteFileAsync(
        string capabilityId,
        string path,
        ReadOnlyMemory<byte> content,
        CancellationToken cancellationToken = default) =>
        CallAsync(new PluginBrokerCall
        {
            Operation = "filesystem.write",
            CapabilityId = capabilityId,
            Path = path,
            Content = content.ToArray(),
        }, cancellationToken);

    public ValueTask<PluginBrokerResult> SendHttpAsync(
        PluginHttpRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return CallAsync(new PluginBrokerCall
        {
            Operation = "network.send",
            CapabilityId = request.CapabilityId,
            Method = request.Method,
            Uri = request.Uri,
            Headers = request.Headers,
            Content = request.Body,
        }, cancellationToken);
    }

    public ValueTask<PluginBrokerResult> UseSecretAsync(
        string capabilityId,
        string operation,
        JsonElement input,
        CancellationToken cancellationToken = default) =>
        CallAsync(new PluginBrokerCall
        {
            Operation = "secret." + operation,
            CapabilityId = capabilityId,
            Input = input,
        }, cancellationToken);

    public bool TryComplete(PluginRpcEnvelope envelope)
    {
        if (!_pending.TryRemove(envelope.Id, out var completion))
        {
            return false;
        }

        try
        {
            var result = envelope.Success
                ? envelope.Payload.Deserialize<PluginBrokerResult>(PluginRpcJson.Options)
                : PluginBrokerResult.Denied(
                    envelope.ErrorCode ?? "broker_error",
                    envelope.RedactedError ?? "Broker request failed.");
            completion.TrySetResult(result ?? PluginBrokerResult.Denied(
                "broker_contract",
                "Broker returned no result."));
        }
        catch
        {
            completion.TrySetResult(PluginBrokerResult.Denied(
                "broker_contract",
                "Broker returned an invalid result."));
        }
        return true;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        foreach (var pending in _pending.Values)
        {
            pending.TrySetResult(PluginBrokerResult.Denied(
                "host_stopping",
                "PluginHost is stopping."));
        }
        _pending.Clear();
    }

    private async ValueTask<PluginBrokerResult> CallAsync(
        PluginBrokerCall call,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(call.CapabilityId);
        if (!_pendingSlots.Wait(0))
            return PluginBrokerResult.Denied("broker_busy", "Plugin reached its pending broker-call limit.");
        var id = "broker_" + Guid.NewGuid().ToString("N");
        var completion = new TaskCompletionSource<PluginBrokerResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pending.TryAdd(id, completion))
        {
            _pendingSlots.Release();
            return PluginBrokerResult.Denied("broker_busy", "Broker request could not be queued.");
        }

        try
        {
            await _send(new PluginRpcEnvelope
            {
                Kind = PluginRpcMessageKind.BrokerRequest,
                Id = id,
                Method = call.Operation,
                Payload = PluginRpcJson.ToElement(call),
            }, cancellationToken).ConfigureAwait(false);
            return await completion.Task
                .WaitAsync(BrokerTimeout, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return PluginBrokerResult.Denied("broker_timeout", "Broker request timed out.");
        }
        finally
        {
            _pending.TryRemove(id, out _);
            _pendingSlots.Release();
        }
    }
}
