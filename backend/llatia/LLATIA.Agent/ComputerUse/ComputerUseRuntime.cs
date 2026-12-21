namespace LLATIA.Agent.ComputerUse;

public static class ComputerUsePlatform
{
    private static readonly object Gate = new();
    private static Func<IComputerUseBackend>? _factory;

    public static void RegisterBackendFactory(Func<IComputerUseBackend> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        lock (Gate)
        {
            _factory = factory;
        }
    }

    public static IComputerUseBackend CreateBackend()
    {
        Func<IComputerUseBackend>? factory;
        lock (Gate)
        {
            factory = _factory;
        }

        if (factory is null)
        {
            return new UnavailableComputerUseBackend(
                "No native Computer Use backend is registered for this application target.");
        }

        try
        {
            return factory() ?? new UnavailableComputerUseBackend(
                "The native Computer Use backend factory returned no backend.");
        }
        catch (Exception exception)
        {
            return new UnavailableComputerUseBackend(
                $"The native Computer Use backend could not start ({exception.GetType().Name}).");
        }
    }
}

public interface IComputerUseRuntime
{
    long EmergencyGeneration { get; }

    Task<ComputerUseBackendCapabilities> GetCapabilitiesAsync(
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ComputerUseWindow>> ListWindowsAsync(
        CancellationToken cancellationToken = default);

    Task<ComputerUseObservation> CaptureAsync(
        string windowId,
        ComputerUseCaptureMode mode,
        CancellationToken cancellationToken = default);

    Task<ComputerUseBackendResult> ExecuteBackendAsync(
        ComputerUseBackendAction action,
        long expectedEmergencyGeneration,
        CancellationToken cancellationToken = default);

    void EmergencyStop();
}

public sealed class ComputerUseRuntime : IComputerUseRuntime, IAsyncDisposable
{
    private readonly IComputerUseBackend _backend;
    private long _emergencyGeneration;

    public ComputerUseRuntime(IComputerUseBackend backend)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
    }

    public long EmergencyGeneration => Interlocked.Read(ref _emergencyGeneration);

    public Task<ComputerUseBackendCapabilities> GetCapabilitiesAsync(
        CancellationToken cancellationToken = default) =>
        _backend.GetCapabilitiesAsync(cancellationToken);

    public Task<IReadOnlyList<ComputerUseWindow>> ListWindowsAsync(
        CancellationToken cancellationToken = default) =>
        _backend.ListWindowsAsync(cancellationToken);

    public Task<ComputerUseObservation> CaptureAsync(
        string windowId,
        ComputerUseCaptureMode mode,
        CancellationToken cancellationToken = default) =>
        _backend.CaptureAsync(windowId, mode, cancellationToken);

    public async Task<ComputerUseBackendResult> ExecuteBackendAsync(
        ComputerUseBackendAction action,
        long expectedEmergencyGeneration,
        CancellationToken cancellationToken = default)
    {
        if (expectedEmergencyGeneration != EmergencyGeneration)
        {
            return new ComputerUseBackendResult(
                false,
                "Computer Use was stopped before this action could begin.",
                false,
                UserInterruptionDetected: true,
                Verified: false,
                Effect: ComputerUseEffects.SuspectedNoop,
                Code: "emergency_stop",
                DeliveryMode: action.DeliveryMode);
        }

        var result = await _backend.ExecuteAsync(action, cancellationToken).ConfigureAwait(false);
        if (expectedEmergencyGeneration != EmergencyGeneration)
        {
            return result with
            {
                Succeeded = false,
                Message = "Computer Use was stopped while the action was in progress; outcome is unknown.",
                UserInterruptionDetected = true,
                Verified = false,
                Effect = ComputerUseEffects.SuspectedNoop,
                Code = "emergency_stop",
                DeliveryMode = action.DeliveryMode,
            };
        }

        return result;
    }

    public void EmergencyStop()
    {
        Interlocked.Increment(ref _emergencyGeneration);
        _backend.EmergencyStop();
    }

    public ValueTask DisposeAsync() => _backend.DisposeAsync();
}

public sealed class UnavailableComputerUseBackend : IComputerUseBackend
{
    private readonly string _reason;

    public UnavailableComputerUseBackend(string reason)
    {
        _reason = string.IsNullOrWhiteSpace(reason)
            ? "Computer Use is unavailable on this platform."
            : reason.Trim();
    }

    public Task<ComputerUseBackendCapabilities> GetCapabilitiesAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new ComputerUseBackendCapabilities(
            "unavailable",
            Environment.OSVersion.Platform.ToString(),
            false,
            Environment.UserInteractive,
            false,
            false,
            false,
            false,
            false,
            "none",
            "none",
            "none",
            _reason));
    }

    public Task<IReadOnlyList<ComputerUseWindow>> ListWindowsAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<ComputerUseWindow>>([]);
    }

    public Task<ComputerUseObservation> CaptureAsync(
        string windowId,
        ComputerUseCaptureMode mode,
        CancellationToken cancellationToken = default) =>
        Task.FromException<ComputerUseObservation>(new PlatformNotSupportedException(_reason));

    public Task<ComputerUseBackendResult> ExecuteAsync(
        ComputerUseBackendAction action,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new ComputerUseBackendResult(
            false,
            _reason,
            false,
            Verified: false,
            Effect: ComputerUseEffects.SuspectedNoop,
            Code: "backend_unavailable",
            DeliveryMode: action.DeliveryMode));
    }

    public void EmergencyStop()
    {
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

