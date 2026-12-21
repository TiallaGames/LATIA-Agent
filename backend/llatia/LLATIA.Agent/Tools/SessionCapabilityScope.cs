
using LLATIA.Agent.Recovery;

namespace LLATIA.Agent.Tools;

public sealed class SessionCapabilityScope : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly List<IAsyncDisposable> _resources = [];
    private readonly CancellationTokenSource _lifetime = new();
    private bool _disposed;

    public SessionCapabilityScope(
        string sessionId,
        TimeProvider? timeProvider = null,
        IOperationLedger? operationLedger = null,
        Func<OperationRecord, string?, CancellationToken, Task>? operationLink = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        SessionId = sessionId;
        Tools = new ToolRegistry(timeProvider, operationLedger, operationLink);
        Lifetime = _lifetime.Token;
    }

    public string SessionId { get; }

    public ToolRegistry Tools { get; }

    public CancellationToken Lifetime { get; }

    public IAsyncDisposable RegisterTool(ToolEntry entry, bool allowOverride = false)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var registration = Tools.RegisterScoped(entry, allowOverride);
            _resources.Add(registration);
            return registration;
        }
    }

    public T Track<T>(T resource) where T : IAsyncDisposable
    {
        ArgumentNullException.ThrowIfNull(resource);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _resources.Add(resource);
        }

        return resource;
    }

    public async ValueTask DisposeAsync()
    {
        IAsyncDisposable[] resources;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            resources = _resources.ToArray();
            _resources.Clear();
        }

        try
        {
            _lifetime.Cancel();
        }
        catch (AggregateException)
        {
        }
        for (var index = resources.Length - 1; index >= 0; index--)
        {
            try
            {
                await resources[index].DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }

        foreach (var name in Tools.Names)
        {
            Tools.Deregister(name);
        }

        _lifetime.Dispose();
    }
}
