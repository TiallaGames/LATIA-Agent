using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using LLATIA.Agent.Sandbox;

namespace LLATIA.Agent.Execution.Backends;

public interface IManagedPortForward : IAsyncDisposable
{
    string Id { get; }
    int LocalPort { get; }
    int RemotePort { get; }
    DateTimeOffset ExpiresUtc { get; }
}

internal sealed class ProcessBridgePortForward : IManagedPortForward
{
    private readonly TcpListener _listener;
    private readonly Func<CancellationToken, ValueTask<BrokeredProcess>> _processFactory;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ConcurrentDictionary<string, BrokeredProcess> _processes = new(StringComparer.Ordinal);
    private readonly Task _acceptLoop;
    private int _disposed;

    private ProcessBridgePortForward(
        int remotePort,
        TimeSpan lifetime,
        Func<CancellationToken, ValueTask<BrokeredProcess>> processFactory)
    {
        Id = $"preview_{Guid.NewGuid():N}";
        RemotePort = remotePort;
        ExpiresUtc = DateTimeOffset.UtcNow + lifetime;
        _processFactory = processFactory;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start(backlog: 32);
        LocalPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = AcceptLoopAsync(_lifetime.Token);
        _ = ExpireAsync(lifetime);
    }

    public string Id { get; }
    public int LocalPort { get; }
    public int RemotePort { get; }
    public DateTimeOffset ExpiresUtc { get; }

    public static ProcessBridgePortForward Start(
        int remotePort,
        TimeSpan lifetime,
        Func<CancellationToken, ValueTask<BrokeredProcess>> processFactory) =>
        new(remotePort, lifetime, processFactory);

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
                _ = BridgeAsync(client, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (SocketException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task BridgeAsync(TcpClient client, CancellationToken cancellationToken)
    {
        var id = $"connection_{Guid.NewGuid():N}";
        BrokeredProcess? process = null;
        try
        {
            process = await _processFactory(cancellationToken).ConfigureAwait(false);
            if (!_processes.TryAdd(id, process))
            {
                throw new IOException("Could not track the preview bridge process.");
            }
            using (client)
            await using (process)
            await using (var network = client.GetStream())
            {
                var stderr = DrainAsync(process.StandardError.BaseStream, process, cancellationToken);
                var toRemote = PumpAsync(network, process.StandardInput.BaseStream, cancellationToken);
                var toLocal = PumpAsync(process.StandardOutput.BaseStream, network, cancellationToken);
                await Task.WhenAny(toRemote, toLocal, process.Completion).ConfigureAwait(false);
                process.Kill();
                try { await Task.WhenAll(toRemote, toLocal, stderr).ConfigureAwait(false); } catch { }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (IOException)
        {
            client.Dispose();
        }
        finally
        {
            _processes.TryRemove(id, out _);
        }
    }

    private static async Task PumpAsync(
        Stream source,
        Stream destination,
        CancellationToken cancellationToken)
    {
        await source.CopyToAsync(destination, 64 * 1024, cancellationToken).ConfigureAwait(false);
        await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task DrainAsync(
        Stream source,
        BrokeredProcess process,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        while (!cancellationToken.IsCancellationRequested)
        {
            var read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }
            _ = process.AccountOutput(read);
        }
    }

    private async Task ExpireAsync(TimeSpan lifetime)
    {
        try
        {
            await Task.Delay(lifetime, _lifetime.Token).ConfigureAwait(false);
            await DisposeAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _lifetime.Cancel();
        _listener.Stop();
        foreach (var process in _processes.Values)
        {
            process.Kill();
        }
        try { await _acceptLoop.ConfigureAwait(false); } catch { }
        foreach (var process in _processes.Values)
        {
            await process.DisposeAsync().ConfigureAwait(false);
        }
        _processes.Clear();
        _lifetime.Dispose();
    }
}

internal sealed class SshProcessPortForward : IManagedPortForward
{
    private readonly BrokeredProcess _process;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Task _stdout;
    private readonly Task _stderr;
    private int _disposed;

    private SshProcessPortForward(
        int localPort,
        int remotePort,
        TimeSpan lifetime,
        BrokeredProcess process)
    {
        Id = $"ssh_preview_{Guid.NewGuid():N}";
        LocalPort = localPort;
        RemotePort = remotePort;
        ExpiresUtc = DateTimeOffset.UtcNow + lifetime;
        _process = process;
        _process.StandardInput.Close();
        _stdout = DrainAsync(_process.StandardOutput.BaseStream, _process, _lifetime.Token);
        _stderr = DrainAsync(_process.StandardError.BaseStream, _process, _lifetime.Token);
        _ = ExpireAsync(lifetime);
    }

    public string Id { get; }
    public int LocalPort { get; }
    public int RemotePort { get; }
    public DateTimeOffset ExpiresUtc { get; }

    public static async ValueTask<SshProcessPortForward> StartAsync(
        int remotePort,
        TimeSpan lifetime,
        Func<int, CancellationToken, ValueTask<BrokeredProcess>> processFactory,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var port = ReserveEphemeralPort();
            var process = await processFactory(port, cancellationToken).ConfigureAwait(false);
            var forward = new SshProcessPortForward(port, remotePort, lifetime, process);
            try
            {
                if (await forward.WaitUntilListeningAsync(cancellationToken).ConfigureAwait(false))
                {
                    return forward;
                }
            }
            catch
            {
                await forward.DisposeAsync().ConfigureAwait(false);
                throw;
            }
            await forward.DisposeAsync().ConfigureAwait(false);
        }
        throw new RemoteBackendUnavailableException("SSH could not allocate a collision-free loopback preview port.");
    }

    private async Task<bool> WaitUntilListeningAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            while (!timeout.IsCancellationRequested && !_process.HasExited)
            {
                try
                {
                    using var probe = new TcpClient(AddressFamily.InterNetwork);
                    await probe.ConnectAsync(IPAddress.Loopback, LocalPort, timeout.Token).ConfigureAwait(false);
                    return true;
                }
                catch (SocketException)
                {
                    await Task.Delay(100, timeout.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }
        return false;
    }

    private static int ReserveEphemeralPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task DrainAsync(
        Stream source,
        BrokeredProcess process,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }
                _ = process.AccountOutput(read);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task ExpireAsync(TimeSpan lifetime)
    {
        try
        {
            await Task.Delay(lifetime, _lifetime.Token).ConfigureAwait(false);
            await DisposeAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _lifetime.Cancel();
        _process.Kill();
        try { await Task.WhenAll(_stdout, _stderr).ConfigureAwait(false); } catch { }
        await _process.DisposeAsync().ConfigureAwait(false);
        _lifetime.Dispose();
    }
}
