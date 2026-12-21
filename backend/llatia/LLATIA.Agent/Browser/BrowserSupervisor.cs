
using System.Runtime.ExceptionServices;
using System.Globalization;
using LLATIA.Agent.ArtifactGraph;
using LLATIA.Agent.Config;
using LLATIA.Agent.Network;
using LLATIA.Agent.Sandbox;
using Microsoft.Playwright;

namespace LLATIA.Agent.Browser;

public sealed class BrowserSupervisorOptions
{
    public static readonly IReadOnlyList<string> DefaultChannelPreference =
        [BrowserChannels.Chrome, BrowserChannels.Edge];

    public IReadOnlyList<string> ChannelPreference { get; init; } =
        DefaultChannelPreference;

    public int MaxSessions { get; init; } = 4;

    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromMinutes(10);

    public TimeSpan LaunchTimeout { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan NavigationTimeout { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan ActionTimeout { get; init; } = TimeSpan.FromSeconds(15);

    public BrowserDialogPolicy DialogPolicy { get; init; } = BrowserDialogPolicy.MustRespond;

    public TimeSpan DialogTimeout { get; init; } = TimeSpan.FromMinutes(5);

    public bool Headless { get; init; } = true;

    public static BrowserSupervisorOptions FromConfiguration(AgentConfigSnapshot configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var configuredChannel = Convert.ToString(
            configuration.Resolve("browser.channel"),
            CultureInfo.InvariantCulture)?.Trim().ToLowerInvariant();
        IReadOnlyList<string> channels = configuredChannel switch
        {
            "chrome" or "google-chrome" => [BrowserChannels.Chrome],
            "edge" or "msedge" or "microsoft-edge" => [BrowserChannels.Edge],
            _ => DefaultChannelPreference,
        };

        return new BrowserSupervisorOptions
        {
            ChannelPreference = channels,
            MaxSessions = ReadBoundedInt(
                configuration.Resolve("browser.max_sessions"),
                fallback: 4,
                minimum: 1,
                maximum: 16),
            IdleTimeout = TimeSpan.FromSeconds(ReadBoundedInt(
                configuration.Resolve("browser.idle_timeout_seconds"),
                fallback: 600,
                minimum: 30,
                maximum: 86_400)),
            LaunchTimeout = TimeSpan.FromSeconds(ReadBoundedInt(
                configuration.Resolve("browser.launch_timeout_seconds"),
                fallback: 30,
                minimum: 5,
                maximum: 120)),
            NavigationTimeout = TimeSpan.FromSeconds(ReadBoundedInt(
                configuration.Resolve("browser.navigation_timeout_seconds"),
                fallback: 30,
                minimum: 5,
                maximum: 120)),
            ActionTimeout = TimeSpan.FromSeconds(ReadBoundedInt(
                configuration.Resolve("browser.action_timeout_seconds"),
                fallback: 15,
                minimum: 3,
                maximum: 120)),
            DialogPolicy = ReadDialogPolicy(configuration.Resolve("browser.dialog_policy")),
            DialogTimeout = TimeSpan.FromSeconds(ReadBoundedInt(
                configuration.Resolve("browser.dialog_timeout_seconds"),
                fallback: 300,
                minimum: 5,
                maximum: 600)),
            Headless = true,
        };
    }

    private static BrowserDialogPolicy ReadDialogPolicy(object? value) =>
        Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim().ToLowerInvariant() switch
        {
            "auto_dismiss" or "dismiss" => BrowserDialogPolicy.AutoDismiss,
            "auto_accept" or "accept" => BrowserDialogPolicy.AutoAccept,
            _ => BrowserDialogPolicy.MustRespond,
        };

    private static int ReadBoundedInt(object? value, int fallback, int minimum, int maximum)
    {
        int parsed;
        if (value is null)
        {
            return fallback;
        }
        if (value is IConvertible convertible)
        {
            try
            {
                parsed = convertible.ToInt32(CultureInfo.InvariantCulture);
            }
            catch (Exception exception) when (
                exception is FormatException or InvalidCastException or OverflowException)
            {
                return fallback;
            }
        }
        else
        {
            return fallback;
        }
        return Math.Clamp(parsed, minimum, maximum);
    }
}

public static class BrowserChannels
{
    public const string Chrome = "chrome";
    public const string Edge = "msedge";

    internal static bool IsSupported(string? channel) =>
        string.Equals(channel, Chrome, StringComparison.Ordinal)
        || string.Equals(channel, Edge, StringComparison.Ordinal);
}

public enum BrowserDialogPolicy
{
    MustRespond,
    AutoDismiss,
    AutoAccept,
}

public sealed record BrowserInstallation(string Channel, string ExecutablePath);

public sealed record BrowserSupervisorState(
    bool Running,
    bool Connected,
    string? Channel,
    int ActiveSessions,
    int MaximumSessions);

public sealed record BrowserPageInfo(string Url, string Title, int? StatusCode);

internal sealed record BrowserPageSnapshot(
    string Url,
    string Title,
    string Tree,
    int ElementCount,
    IReadOnlyList<BrowserDialogInfo>? PendingDialogs = null);

internal sealed record BrowserDialogInfo(
    string Id,
    string Type,
    string Message,
    string? DefaultPrompt,
    DateTimeOffset OpenedAt,
    bool? Multiple = null);

internal enum BrowserInteractionKind
{
    Click,
    Type,
    Scroll,
    Back,
    Press,
}

internal sealed record BrowserInteractionRequest(
    BrowserInteractionKind Kind,
    string? Reference = null,
    string? Text = null,
    string? Direction = null,
    string? Key = null);

internal sealed record BrowserInteractionResult(
    string Url,
    IReadOnlyList<BrowserDialogInfo> PendingDialogs);

internal sealed record BrowserDialogResponseRequest(
    string Action,
    string? PromptText,
    string? DialogId,
    IReadOnlyList<string> FilePaths);

internal sealed record BrowserDialogResponseResult(
    string Url,
    string Action,
    BrowserDialogInfo Dialog,
    IReadOnlyList<BrowserDialogInfo> PendingDialogs);

internal sealed record BrowserImageInfo(
    string Source,
    string Alt,
    int Width,
    int Height);

internal sealed record BrowserScreenshot(
    byte[] Bytes,
    int Width,
    int Height);

internal sealed record BrowserVideoFrame(
    int FrameNumber,
    string DataUrl,
    double TimestampSeconds,
    int Width,
    int Height);

internal sealed record BrowserVideoFrameSet(
    double DurationSeconds,
    int SourceWidth,
    int SourceHeight,
    int TotalSampleFrames,
    IReadOnlyList<BrowserVideoFrame> Frames);

internal sealed record BrowserVideoFrameExtractionRequest(
    int MaximumFrames,
    int MaximumWidth,
    int MaximumHeight,
    double? StartTimeSeconds = null,
    double? EndTimeSeconds = null,
    int? StartFrame = null,
    int? EndFrame = null);

public sealed class BrowserCapacityException(string message) : InvalidOperationException(message);

public sealed class BrowserUnavailableException : InvalidOperationException
{
    public BrowserUnavailableException(string message)
        : base(message)
    {
    }

    public BrowserUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

internal sealed class BrowserVideoDecodeException : Exception
{
    public BrowserVideoDecodeException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

internal sealed class BrowserScreenshotCaptureException : TimeoutException
{
    public BrowserScreenshotCaptureException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

internal sealed class BrowserNotNavigatedException()
    : InvalidOperationException("Call browser_navigate before requesting a browser snapshot.");

internal sealed class BrowserDialogPendingException()
    : InvalidOperationException("A browser dialog is already pending.");

internal sealed class BrowserDialogNotFoundException()
    : InvalidOperationException("No matching browser dialog is pending.");

internal sealed class BrowserDialogAmbiguousException()
    : InvalidOperationException("More than one browser dialog is pending.");

internal sealed record BrowserLaunchRequest(
    IReadOnlyList<string> Channels,
    bool Headless,
    TimeSpan LaunchTimeout,
    TimeSpan NavigationTimeout,
    TimeSpan ActionTimeout,
    BrowserDialogPolicy DialogPolicy,
    TimeSpan DialogTimeout);

internal interface IBrowserProcessFactory : IAsyncDisposable
{
    ValueTask<IBrowserProcess> LaunchAsync(
        BrowserLaunchRequest request,
        CancellationToken cancellationToken);
}

internal interface IBrowserProcess : IAsyncDisposable
{
    string Channel { get; }

    bool IsConnected { get; }

    event Action? Disconnected;

    ValueTask<IBrowserPage> NewSessionAsync(
        string sessionId,
        CancellationToken cancellationToken);
}

internal interface IBrowserPage : IAsyncDisposable
{
    string Url { get; }

    IReadOnlyList<BrowserDialogInfo> PendingDialogs { get; }

    ValueTask<BrowserPageInfo> NavigateAsync(
        string url,
        CancellationToken cancellationToken);

    ValueTask RefreshAsync(
        bool bypassCache,
        CancellationToken cancellationToken);

    ValueTask<BrowserPageSnapshot> SnapshotAsync(
        bool full,
        CancellationToken cancellationToken);

    ValueTask<BrowserInteractionResult> InteractAsync(
        BrowserInteractionRequest request,
        CancellationToken cancellationToken);

    ValueTask<IReadOnlyList<BrowserImageInfo>> GetImagesAsync(
        int maximum,
        CancellationToken cancellationToken);

    ValueTask<BrowserScreenshot> CaptureScreenshotAsync(
        CancellationToken cancellationToken);

    ValueTask<BrowserVideoFrameSet> ExtractVideoFramesAsync(
        ReadOnlyMemory<byte> videoBytes,
        string mediaType,
        BrowserVideoFrameExtractionRequest request,
        CancellationToken cancellationToken);

    ValueTask<VisualCapture> CaptureVisualAsync(
        VisualCaptureProfile profile,
        CancellationToken cancellationToken);

    ValueTask<BrowserDialogResponseResult> RespondToDialogAsync(
        BrowserDialogResponseRequest request,
        CancellationToken cancellationToken);

    ValueTask ResetAsync(CancellationToken cancellationToken);
}

public sealed class BrowserSupervisor : IAsyncDisposable
{
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly Dictionary<string, BrowserSession> _sessions =
        new(StringComparer.Ordinal);
    private readonly IBrowserProcessFactory _factory;
    private readonly BrowserSupervisorOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly BrowserLocalFileAccessPolicy _localFiles;

    private IBrowserProcess? _process;
    private int _disconnectObserved;
    private bool _disposed;

    public BrowserSupervisor(
        BrowserSupervisorOptions? options = null,
        INetworkPolicyBroker? networkPolicy = null,
        IExecutionBroker? executionBroker = null)
    {
        _options = Validate(options ?? new BrowserSupervisorOptions());
        _timeProvider = TimeProvider.System;
        _localFiles = new BrowserLocalFileAccessPolicy(executionBroker);
        _factory = new PlaywrightBrowserProcessFactory(
            networkPolicy ?? new DefaultNetworkPolicyBroker(),
            _localFiles);
    }

    internal BrowserSupervisor(
        IBrowserProcessFactory factory,
        BrowserSupervisorOptions options,
        TimeProvider? timeProvider = null)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _options = Validate(options ?? throw new ArgumentNullException(nameof(options)));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _localFiles = new BrowserLocalFileAccessPolicy(executionBroker: null);
    }

    internal ValueTask<BrowserLocalFileNavigationDecision> PrepareLocalFileNavigationAsync(
        string sessionId,
        Uri uri,
        string sandboxRoot,
        string executionProfileId,
        CancellationToken cancellationToken) =>
        _localFiles.PrepareNavigationAsync(
            sessionId,
            uri,
            sandboxRoot,
            executionProfileId,
            cancellationToken);

    internal ValueTask<BrowserNavigationDecision> ValidateLocalFileCurrentPageAsync(
        string sessionId,
        Uri uri,
        CancellationToken cancellationToken) =>
        _localFiles.ValidateCurrentPageAsync(sessionId, uri, cancellationToken);

    internal void ClearLocalFileAccess(string sessionId) => _localFiles.Clear(sessionId);

    public static IReadOnlyList<BrowserInstallation> FindInstalledBrowsers() =>
        BrowserExecutableLocator.FindInstalled();

    internal async ValueTask<T> RunAsync<T>(
        string sessionId,
        Func<IBrowserPage, CancellationToken, ValueTask<T>> operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(operation);

        var session = await ReserveSessionAsync(sessionId, cancellationToken)
            .ConfigureAwait(false);
        var retireAfterFailure = false;
        try
        {
            await session.OperationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (session.Retired)
                {
                    throw new BrowserUnavailableException(
                        "The previous browser operation left this Session unavailable. Retry once to use a fresh page.");
                }
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    return await operation(session.Page, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (ShouldRetireAfterFailure(exception))
                {
                    session.Retired = true;
                    retireAfterFailure = true;
                    throw;
                }
            }
            finally
            {
                Volatile.Write(ref session.LastUsedUtcTicks, UtcTicks());
                session.OperationGate.Release();
            }
        }
        finally
        {
            Interlocked.Decrement(ref session.Reservations);
            if (retireAfterFailure)
            {
                await RetireFailedSessionAsync(session).ConfigureAwait(false);
            }
        }
    }

    public async ValueTask<int> ReapIdleAsync(CancellationToken cancellationToken = default)
    {
        List<BrowserSession> reaped;
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            reaped = CollectIdleSessionsLocked(UtcTicks());
        }
        finally
        {
            _lifecycleGate.Release();
        }

        foreach (var session in reaped)
        {
            await DisposeSessionAsync(session).ConfigureAwait(false);
        }
        return reaped.Count;
    }

    public async ValueTask<bool> StopSessionAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        BrowserSession? session;
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (!_sessions.Remove(sessionId, out session))
            {
                return false;
            }
            session.Retired = true;
        }
        finally
        {
            _lifecycleGate.Release();
        }

        await WaitForReservationsAsync(session!, cancellationToken).ConfigureAwait(false);
        await DisposeSessionAsync(session!).ConfigureAwait(false);
        return true;
    }

    public async ValueTask<BrowserSupervisorState> GetStateAsync(
        CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            var connected = _process is not null
                && Volatile.Read(ref _disconnectObserved) == 0
                && _process.IsConnected;
            return new BrowserSupervisorState(
                _process is not null,
                connected,
                connected ? _process!.Channel : null,
                _sessions.Count,
                _options.MaxSessions);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        List<BrowserSession> sessions;
        IBrowserProcess? process;

        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            sessions = _sessions.Values.ToList();
            _sessions.Clear();
            foreach (var session in sessions)
            {
                session.Retired = true;
            }

            process = _process;
            _process = null;
            if (process is not null)
            {
                process.Disconnected -= OnProcessDisconnected;
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }

        foreach (var session in sessions)
        {
            await WaitForReservationsAsync(session, CancellationToken.None).ConfigureAwait(false);
            await DisposeSessionAsync(session).ConfigureAwait(false);
        }
        if (process is not null)
        {
            await DisposeQuietlyAsync(process).ConfigureAwait(false);
        }
        _localFiles.ClearAll();
        await DisposeQuietlyAsync(_factory).ConfigureAwait(false);
        _lifecycleGate.Dispose();
    }

    private async ValueTask<BrowserSession> ReserveSessionAsync(
        string sessionId,
        CancellationToken cancellationToken)
    {
        List<BrowserSession> staleSessions = [];
        IBrowserProcess? staleProcess = null;
        BrowserSession? reserved = null;
        Exception? failure = null;

        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();

            if (_process is not null
                && (Volatile.Read(ref _disconnectObserved) != 0 || !_process.IsConnected))
            {
                staleSessions.AddRange(_sessions.Values);
                _sessions.Clear();
                foreach (var session in staleSessions)
                {
                    session.Retired = true;
                }

                staleProcess = _process;
                staleProcess.Disconnected -= OnProcessDisconnected;
                _process = null;
                Volatile.Write(ref _disconnectObserved, 0);
            }

            staleSessions.AddRange(CollectIdleSessionsLocked(UtcTicks()));

            if (_process is null)
            {
                var request = new BrowserLaunchRequest(
                    _options.ChannelPreference,
                    _options.Headless,
                    _options.LaunchTimeout,
                    _options.NavigationTimeout,
                    _options.ActionTimeout,
                    _options.DialogPolicy,
                    _options.DialogTimeout);
                _process = await _factory.LaunchAsync(request, cancellationToken)
                    .ConfigureAwait(false);
                _process.Disconnected += OnProcessDisconnected;
                Volatile.Write(ref _disconnectObserved, 0);
            }

            if (_sessions.TryGetValue(sessionId, out var existing) && !existing.Retired)
            {
                reserved = existing;
            }
            else
            {
                if (existing is not null)
                {
                    _sessions.Remove(sessionId);
                    staleSessions.Add(existing);
                }

                if (_sessions.Count >= _options.MaxSessions)
                {
                    failure = new BrowserCapacityException(
                        $"Browser session capacity is {_options.MaxSessions}; close a session or wait for idle cleanup.");
                }
                else
                {
                    var page = await _process.NewSessionAsync(sessionId, cancellationToken)
                        .ConfigureAwait(false);
                    reserved = new BrowserSession(sessionId, page, UtcTicks());
                    _sessions.Add(sessionId, reserved);
                }
            }

            if (reserved is not null)
            {
                Interlocked.Increment(ref reserved.Reservations);
                Volatile.Write(ref reserved.LastUsedUtcTicks, UtcTicks());
            }
        }
        catch (Exception exception)
        {
            failure = exception;
        }
        finally
        {
            _lifecycleGate.Release();
        }

        foreach (var stale in staleSessions.Distinct())
        {
            await WaitForReservationsAsync(stale, CancellationToken.None).ConfigureAwait(false);
            await DisposeSessionAsync(stale).ConfigureAwait(false);
        }
        if (staleProcess is not null)
        {
            await DisposeQuietlyAsync(staleProcess).ConfigureAwait(false);
        }
        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
        return reserved!;
    }

    private async ValueTask RetireFailedSessionAsync(BrowserSession session)
    {
        var ownsRetirement = false;
        try
        {
            await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            if (_sessions.TryGetValue(session.SessionId, out var current)
                && ReferenceEquals(current, session))
            {
                _sessions.Remove(session.SessionId);
                ownsRetirement = true;
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }

        if (!ownsRetirement)
        {
            return;
        }

        await WaitForReservationsAsync(session, CancellationToken.None).ConfigureAwait(false);
        await DisposeSessionAsync(session).ConfigureAwait(false);
    }

    private static bool ShouldRetireAfterFailure(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is OperationCanceledException or TimeoutException)
            {
                return true;
            }

            if (current is PlaywrightException
                && current.Message.Contains("timeout", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private List<BrowserSession> CollectIdleSessionsLocked(long nowUtcTicks)
    {
        var threshold = _options.IdleTimeout.Ticks;
        var candidates = _sessions.Values
            .Where(session => Volatile.Read(ref session.Reservations) == 0)
            .Where(session => nowUtcTicks - Volatile.Read(ref session.LastUsedUtcTicks) >= threshold)
            .ToArray();
        foreach (var session in candidates)
        {
            if (_sessions.Remove(session.SessionId))
            {
                session.Retired = true;
            }
        }
        return candidates.ToList();
    }

    private void OnProcessDisconnected() =>
        Volatile.Write(ref _disconnectObserved, 1);

    private long UtcTicks() => _timeProvider.GetUtcNow().UtcDateTime.Ticks;

    private void ThrowIfDisposed() =>
        ObjectDisposedException.ThrowIf(_disposed, this);

    private static async ValueTask WaitForReservationsAsync(
        BrowserSession session,
        CancellationToken cancellationToken)
    {
        while (Volatile.Read(ref session.Reservations) != 0)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask DisposeSessionAsync(BrowserSession session)
    {
        _localFiles.Clear(session.SessionId);
        await session.OperationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await DisposeQuietlyAsync(session.Page).ConfigureAwait(false);
        }
        finally
        {
            session.OperationGate.Release();
            session.OperationGate.Dispose();
        }
    }

    private static async ValueTask DisposeQuietlyAsync(IAsyncDisposable disposable)
    {
        try
        {
            await disposable.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private static BrowserSupervisorOptions Validate(BrowserSupervisorOptions options)
    {
        if (options.MaxSessions is < 1 or > 16)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "Browser MaxSessions must be between 1 and 16.");
        }
        if (options.IdleTimeout <= TimeSpan.Zero
            || options.LaunchTimeout <= TimeSpan.Zero
            || options.NavigationTimeout <= TimeSpan.Zero
            || options.ActionTimeout <= TimeSpan.Zero
            || options.DialogTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "Browser timeouts must be positive.");
        }

        var channels = (options.ChannelPreference ?? [])
            .Where(channel => !string.IsNullOrWhiteSpace(channel))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (channels.Length == 0 || channels.Any(channel => !BrowserChannels.IsSupported(channel)))
        {
            throw new ArgumentException(
                "Browser channels may contain only 'chrome' and 'msedge'.",
                nameof(options));
        }
        if (!Enum.IsDefined(options.DialogPolicy))
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "Browser dialog policy is invalid.");
        }

        return new BrowserSupervisorOptions
        {
            ChannelPreference = channels,
            MaxSessions = options.MaxSessions,
            IdleTimeout = options.IdleTimeout,
            LaunchTimeout = options.LaunchTimeout,
            NavigationTimeout = options.NavigationTimeout,
            ActionTimeout = options.ActionTimeout,
            DialogPolicy = options.DialogPolicy,
            DialogTimeout = options.DialogTimeout,
            Headless = options.Headless,
        };
    }

    private sealed class BrowserSession(
        string sessionId,
        IBrowserPage page,
        long lastUsedUtcTicks)
    {
        public string SessionId { get; } = sessionId;

        public IBrowserPage Page { get; } = page;

        public SemaphoreSlim OperationGate { get; } = new(1, 1);

        public long LastUsedUtcTicks = lastUsedUtcTicks;

        public int Reservations;

        public volatile bool Retired;
    }
}
