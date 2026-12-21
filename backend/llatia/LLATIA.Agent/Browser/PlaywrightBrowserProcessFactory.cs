using Microsoft.Playwright;
using System.Text.Json;
using System.Text.RegularExpressions;
using LLATIA.Agent.ArtifactGraph;
using LLATIA.Agent.Network;

namespace LLATIA.Agent.Browser;

internal static class BrowserExecutableLocator
{
    public static IReadOnlyList<BrowserInstallation> FindInstalled()
    {
        var candidates = new List<BrowserInstallation>();

        if (OperatingSystem.IsWindows())
        {
            AddWindowsCandidates(candidates);
        }
        else if (OperatingSystem.IsMacOS())
        {
            candidates.Add(new BrowserInstallation(
                BrowserChannels.Chrome,
                "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome"));
            candidates.Add(new BrowserInstallation(
                BrowserChannels.Edge,
                "/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge"));
        }
        else if (OperatingSystem.IsLinux())
        {
            AddLinuxCandidates(candidates);
        }

        return candidates
            .Where(candidate => File.Exists(candidate.ExecutablePath))
            .GroupBy(candidate => candidate.Channel, StringComparer.Ordinal)
            .Select(group => group.First())
            .OrderBy(candidate => candidate.Channel == BrowserChannels.Chrome ? 0 : 1)
            .ToArray();
    }

    private static void AddWindowsCandidates(List<BrowserInstallation> candidates)
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        Add(candidates, BrowserChannels.Chrome, programFiles, "Google", "Chrome", "Application", "chrome.exe");
        Add(candidates, BrowserChannels.Chrome, programFilesX86, "Google", "Chrome", "Application", "chrome.exe");
        Add(candidates, BrowserChannels.Chrome, localAppData, "Google", "Chrome", "Application", "chrome.exe");
        Add(candidates, BrowserChannels.Edge, programFilesX86, "Microsoft", "Edge", "Application", "msedge.exe");
        Add(candidates, BrowserChannels.Edge, programFiles, "Microsoft", "Edge", "Application", "msedge.exe");
        Add(candidates, BrowserChannels.Edge, localAppData, "Microsoft", "Edge", "Application", "msedge.exe");
    }

    private static void AddLinuxCandidates(List<BrowserInstallation> candidates)
    {
        foreach (var path in SearchPath("google-chrome", "google-chrome-stable"))
        {
            candidates.Add(new BrowserInstallation(BrowserChannels.Chrome, path));
        }
        foreach (var path in SearchPath("microsoft-edge", "microsoft-edge-stable"))
        {
            candidates.Add(new BrowserInstallation(BrowserChannels.Edge, path));
        }
    }

    private static IEnumerable<string> SearchPath(params string[] names)
    {
        var directories = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var name in names)
        {
            foreach (var directory in directories)
            {
                string candidate;
                try
                {
                    candidate = Path.Combine(directory, name);
                }
                catch (ArgumentException)
                {
                    continue;
                }
                if (File.Exists(candidate))
                {
                    yield return candidate;
                    break;
                }
            }
        }
    }

    private static void Add(
        List<BrowserInstallation> candidates,
        string channel,
        string root,
        params string[] components)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            return;
        }
        candidates.Add(new BrowserInstallation(
            channel,
            Path.Combine([root, .. components])));
    }
}

internal sealed class PlaywrightBrowserProcessFactory : IBrowserProcessFactory
{
    private readonly INetworkPolicyBroker _networkPolicy;
    private readonly BrowserLocalFileAccessPolicy _localFiles;
    private readonly BrokeredBrowserProxy _policyProxy;
    private IPlaywright? _playwright;
    private BrowserProxyEndpoint? _proxyEndpoint;
    private bool _disposed;

    public PlaywrightBrowserProcessFactory(
        INetworkPolicyBroker networkPolicy,
        BrowserLocalFileAccessPolicy? localFiles = null)
    {
        _networkPolicy = networkPolicy ?? throw new ArgumentNullException(nameof(networkPolicy));
        _localFiles = localFiles ?? new BrowserLocalFileAccessPolicy(executionBroker: null);
        _policyProxy = new BrokeredBrowserProxy(networkPolicy);
    }

    public async ValueTask<IBrowserProcess> LaunchAsync(
        BrowserLaunchRequest request,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        _playwright ??= await Playwright.CreateAsync().ConfigureAwait(false);
        _proxyEndpoint ??= _policyProxy.Start();
        var failures = new List<Exception>();

        foreach (var channel in request.Channels)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var browser = await _playwright.Chromium.LaunchAsync(
                    new BrowserTypeLaunchOptions
                    {
                        Channel = channel,
                        Headless = request.Headless,
                        Timeout = (float)request.LaunchTimeout.TotalMilliseconds,
                        Proxy = new Proxy
                        {
                            Server = _proxyEndpoint.Server,
                            Username = _proxyEndpoint.Username,
                            Password = _proxyEndpoint.Password,
                            Bypass = "localhost,.localhost,127.0.0.1,[::1]",
                        },
                        Args =
                        [
                            "--disable-quic",
                            "--force-webrtc-ip-handling-policy=disable_non_proxied_udp",
                            "--webrtc-ip-handling-policy=disable_non_proxied_udp",
                            "--disable-features=AsyncDns,DnsOverHttps",
                        ],
                    }).ConfigureAwait(false);
                if (cancellationToken.IsCancellationRequested)
                {
                    await browser.CloseAsync().ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                }
                return new PlaywrightBrowserProcess(
                    browser,
                    channel,
                    request,
                    _networkPolicy,
                    _localFiles);
            }
            catch (PlaywrightException exception)
            {
                failures.Add(exception);
            }
        }

        var attempted = string.Join(", ", request.Channels);
        throw new BrowserUnavailableException(
            $"No supported branded browser could be launched (tried: {attempted}). " +
            "Install Google Chrome or Microsoft Edge; LLATIA does not download a browser runtime.",
            failures.FirstOrDefault() ?? new InvalidOperationException("No browser channel was attempted."));
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _playwright?.Dispose();
        _playwright = null;
        await _policyProxy.DisposeAsync().ConfigureAwait(false);
    }
}

internal sealed class PlaywrightBrowserProcess : IBrowserProcess
{
    private readonly IBrowser _browser;
    private readonly BrowserLaunchRequest _request;
    private readonly INetworkPolicyBroker _networkPolicy;
    private readonly BrowserLocalFileAccessPolicy _localFiles;
    private int _connected = 1;
    private bool _disposed;

    public PlaywrightBrowserProcess(
        IBrowser browser,
        string channel,
        BrowserLaunchRequest request,
        INetworkPolicyBroker networkPolicy,
        BrowserLocalFileAccessPolicy localFiles)
    {
        _browser = browser;
        _request = request;
        _networkPolicy = networkPolicy ?? throw new ArgumentNullException(nameof(networkPolicy));
        _localFiles = localFiles ?? throw new ArgumentNullException(nameof(localFiles));
        Channel = channel;
        _browser.Disconnected += HandleDisconnected;
    }

    public string Channel { get; }

    public bool IsConnected =>
        !_disposed && Volatile.Read(ref _connected) != 0 && _browser.IsConnected;

    public event Action? Disconnected;

    public async ValueTask<IBrowserPage> NewSessionAsync(
        string sessionId,
        CancellationToken cancellationToken)
    {
        _ = sessionId;
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsConnected)
        {
            throw new BrowserUnavailableException("The branded browser process is disconnected.");
        }
        cancellationToken.ThrowIfCancellationRequested();

        IBrowserContext? context = null;
        try
        {
            context = await _browser.NewContextAsync(
                new BrowserNewContextOptions
                {
                    AcceptDownloads = false,
                    IgnoreHTTPSErrors = false,
                    JavaScriptEnabled = true,
                    Locale = "en-US",
                    ServiceWorkers = ServiceWorkerPolicy.Block,
                    ViewportSize = new ViewportSize { Width = 1280, Height = 800 },
                }).ConfigureAwait(false);
            context.SetDefaultTimeout((float)_request.ActionTimeout.TotalMilliseconds);
            context.SetDefaultNavigationTimeout((float)_request.NavigationTimeout.TotalMilliseconds);
            await context.RouteAsync("**/*", route => AuthorizeRouteAsync(route, sessionId))
                .ConfigureAwait(false);
            var page = await context.NewPageAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return new PlaywrightBrowserPage(
                context,
                page,
                _request.NavigationTimeout,
                _request.ActionTimeout,
                _request.DialogPolicy,
                _request.DialogTimeout);
        }
        catch
        {
            if (context is not null)
            {
                try
                {
                    await context.CloseAsync().ConfigureAwait(false);
                }
                catch
                {
                }
            }
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _browser.Disconnected -= HandleDisconnected;
        Interlocked.Exchange(ref _connected, 0);
        if (_browser.IsConnected)
        {
            await _browser.CloseAsync().ConfigureAwait(false);
        }
    }

    private void HandleDisconnected(object? sender, IBrowser browser)
    {
        _ = sender;
        _ = browser;
        if (Interlocked.Exchange(ref _connected, 0) != 0)
        {
            Disconnected?.Invoke();
        }
    }

    private async Task AuthorizeRouteAsync(IRoute route, string sessionId)
    {
        var request = route.Request;
        if (!Uri.TryCreate(request.Url, UriKind.Absolute, out var uri))
        {
            await route.AbortAsync("blockedbyclient").ConfigureAwait(false);
            return;
        }

        if (uri.IsFile)
        {
            if (request.Method is not ("GET" or "HEAD"))
            {
                await route.AbortAsync("blockedbyclient").ConfigureAwait(false);
                return;
            }

            using var localTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var local = await _localFiles.ReadAsync(sessionId, uri, localTimeout.Token)
                .ConfigureAwait(false);
            if (local is null)
            {
                await route.AbortAsync("blockedbyclient").ConfigureAwait(false);
                return;
            }

            await route.FulfillAsync(new RouteFulfillOptions
            {
                Status = 200,
                ContentType = local.ContentType,
                BodyBytes = request.Method == "HEAD" ? [] : local.Body,
                Headers = new Dictionary<string, string>
                {
                    ["Cache-Control"] = "no-store",
                    ["X-Content-Type-Options"] = "nosniff",
                },
            }).ConfigureAwait(false);
            return;
        }

        if (uri.Scheme is not ("http" or "https"))
        {
            await route.AbortAsync("blockedbyclient").ConfigureAwait(false);
            return;
        }

        var redirectedFrom = request.RedirectedFrom;
        var redirectHop = 0;
        var previousHost = default(string);
        if (redirectedFrom is not null)
        {
            if (Uri.TryCreate(redirectedFrom.Url, UriKind.Absolute, out var previous))
            {
                previousHost = previous.IdnHost;
            }
            for (var cursor = redirectedFrom; cursor is not null && redirectHop <= 8; cursor = cursor.RedirectedFrom)
            {
                redirectHop++;
            }
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var decision = await _networkPolicy.AuthorizeAsync(
            new NetworkRequestContext
            {
                Uri = uri,
                Method = request.Method,
                Purpose = NetworkPurpose.Browser,
                ToolName = "browser_request",
                SessionId = sessionId,
                RedirectHop = redirectHop,
                PreviousOriginHost = previousHost,
                DataClassification = NetworkDataClassification.Internal,
                RequestedMaximumUploadBytes = 8L * 1024 * 1024,
                RequestedMaximumDownloadBytes = 32L * 1024 * 1024,
                AcceptedMimeTypes = ["*/*"],
            },
            timeout.Token).ConfigureAwait(false);
        if (!decision.Allowed)
        {
            await route.AbortAsync("blockedbyclient").ConfigureAwait(false);
            return;
        }

        if (!string.IsNullOrWhiteSpace(previousHost)
            && !string.Equals(previousHost, uri.IdnHost, StringComparison.OrdinalIgnoreCase))
        {
            var headers = new Dictionary<string, string>(
                await request.AllHeadersAsync().ConfigureAwait(false),
                StringComparer.OrdinalIgnoreCase);
            foreach (var name in headers.Keys.Where(IsOriginCredentialHeader).ToArray())
            {
                headers.Remove(name);
            }
            await route.ContinueAsync(new RouteContinueOptions { Headers = headers })
                .ConfigureAwait(false);
            return;
        }
        await route.ContinueAsync().ConfigureAwait(false);
    }

    private static bool IsOriginCredentialHeader(string name)
        => name.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
           || name.Contains("api-key", StringComparison.OrdinalIgnoreCase)
           || name.Contains("token", StringComparison.OrdinalIgnoreCase)
           || name.Contains("secret", StringComparison.OrdinalIgnoreCase);
}

internal sealed class PlaywrightBrowserPage : IBrowserPage
{
    private static readonly Regex ElementReferencePattern = new(
        "\\[ref=(e[0-9]+)\\]",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(100));

    private const string VideoFrameExtractionScript = """
        async ({ videoBase64, mediaType, frameCount, maxWidth, maxHeight,
                 startTimeSeconds, endTimeSeconds, startFrame, endFrame }) => {
          const video = document.createElement('video');
          let objectUrl = null;
          video.muted = true;
          video.playsInline = true;
          video.preload = 'auto';

          const waitForEvent = (name, timeoutMs) => new Promise((resolve, reject) => {
            let timeout;
            const cleanup = () => {
              clearTimeout(timeout);
              video.removeEventListener(name, onReady);
              video.removeEventListener('error', onError);
            };
            const onReady = () => {
              cleanup();
              resolve();
            };
            const onError = () => {
              cleanup();
              reject(new Error(`video decode failed (${video.error?.code || 'unknown'})`));
            };
            timeout = setTimeout(() => {
              cleanup();
              reject(new Error(`timed out waiting for video ${name}`));
            }, timeoutMs);
            video.addEventListener(name, onReady, { once: true });
            video.addEventListener('error', onError, { once: true });
          });

          const seek = async (time) => {
            if (Math.abs(video.currentTime - time) < 0.01 && video.readyState >= 2) {
              return;
            }
            const ready = waitForEvent('seeked', 15000);
            video.currentTime = time;
            await ready;
          };

          try {
            (document.body || document.documentElement).appendChild(video);
            const metadata = video.readyState >= 1
              ? Promise.resolve()
              : waitForEvent('loadedmetadata', 30000);
            const binary = atob(videoBase64);
            const bytes = new Uint8Array(binary.length);
            for (let index = 0; index < binary.length; index++) {
              bytes[index] = binary.charCodeAt(index);
            }
            objectUrl = URL.createObjectURL(new Blob([bytes], { type: mediaType }));
            video.src = objectUrl;
            video.load();
            await metadata;

            const duration = Number(video.duration);
            const sourceWidth = Number(video.videoWidth);
            const sourceHeight = Number(video.videoHeight);
            if (!Number.isFinite(duration) || duration <= 0
                || !Number.isFinite(sourceWidth) || sourceWidth <= 0
                || !Number.isFinite(sourceHeight) || sourceHeight <= 0) {
              throw new Error('video metadata is incomplete');
            }

            if (video.readyState < 2) {
              await waitForEvent('loadeddata', 30000);
            }

            const edgeInset = Math.min(0.1, duration * 0.02);
            const first = edgeInset;
            const last = Math.max(first, duration - edgeInset);
            const countForDuration = (seconds) => frameCount === 1 || seconds < 0.75
              ? 1
              : Math.min(frameCount, Math.max(2, Math.ceil(seconds / 2.25) + 1));
            const fullCount = countForDuration(duration);
            const timeline = Array.from({ length: fullCount }, (_, index) => ({
              frameNumber: index + 1,
              timestamp: fullCount === 1
                ? duration / 2
                : first + ((last - first) * index / (fullCount - 1)),
            }));

            let samples = timeline;
            let totalSampleFrames = fullCount;
            if (startFrame > 0 || endFrame > 0) {
              const requestedStart = startFrame > 0 ? Math.trunc(startFrame) : 1;
              const requestedEnd = endFrame > 0 ? Math.trunc(endFrame) : fullCount;
              if (requestedStart < 1 || requestedStart > fullCount || requestedEnd < requestedStart) {
                throw new Error(`requested frame range is outside 1-${fullCount}`);
              }
              samples = timeline.slice(requestedStart - 1, Math.min(requestedEnd, fullCount));
            } else if (startTimeSeconds >= 0 || endTimeSeconds >= 0) {
              const rangeStart = Math.max(0, startTimeSeconds >= 0 ? startTimeSeconds : 0);
              const rangeEnd = Math.min(duration, endTimeSeconds >= 0 ? endTimeSeconds : duration);
              if (rangeStart >= duration || rangeEnd <= rangeStart) {
                throw new Error(`requested time range is outside 0-${duration.toFixed(3)} seconds`);
              }
              const rangeFirst = Math.min(rangeEnd, Math.max(rangeStart, edgeInset));
              const rangeLast = Math.max(rangeFirst, Math.min(rangeEnd, duration - edgeInset));
              const rangeCount = countForDuration(rangeEnd - rangeStart);
              totalSampleFrames = rangeCount;
              samples = Array.from({ length: rangeCount }, (_, index) => ({
                frameNumber: index + 1,
                timestamp: rangeCount === 1
                  ? (rangeStart + rangeEnd) / 2
                  : rangeFirst + ((rangeLast - rangeFirst) * index / (rangeCount - 1)),
              }));
            }
            const scale = Math.min(1, maxWidth / sourceWidth, maxHeight / sourceHeight);
            const width = Math.max(1, Math.round(sourceWidth * scale));
            const height = Math.max(1, Math.round(sourceHeight * scale));
            const canvas = document.createElement('canvas');
            canvas.width = width;
            canvas.height = height;
            const context = canvas.getContext('2d', { alpha: false });
            if (!context) {
              throw new Error('video canvas is unavailable');
            }

            const frames = [];
            for (const sample of samples) {
              const timestamp = sample.timestamp;
              await seek(Math.min(timestamp, Math.max(0, duration - 0.001)));
              context.drawImage(video, 0, 0, width, height);
              frames.push({
                frameNumber: sample.frameNumber,
                dataUrl: canvas.toDataURL('image/jpeg', 0.78),
                timestampSeconds: timestamp,
                width,
                height,
              });
            }

            return JSON.stringify({
              durationSeconds: duration,
              sourceWidth,
              sourceHeight,
              totalSampleFrames,
              frames,
            });
          } finally {
            video.pause();
            video.removeAttribute('src');
            video.load();
            video.remove();
            if (objectUrl) {
              URL.revokeObjectURL(objectUrl);
            }
          }
        }
        """;

    private readonly IBrowserContext _context;
    private readonly IPage _page;
    private readonly TimeSpan _navigationTimeout;
    private readonly TimeSpan _operationTimeout;
    private readonly BrowserDialogPolicy _dialogPolicy;
    private readonly TimeSpan _dialogTimeout;
    private readonly object _promptGate = new();
    private readonly Dictionary<string, PendingBrowserPrompt> _pendingPrompts =
        new(StringComparer.Ordinal);
    private TaskCompletionSource<PendingBrowserPrompt> _promptArrived = NewPromptSignal();
    private BrowserPageSnapshot? _lastSnapshot;
    private Task? _activeAction;
    private long _promptSequence;
    private bool _disposed;

    public PlaywrightBrowserPage(
        IBrowserContext context,
        IPage page,
        TimeSpan navigationTimeout,
        TimeSpan actionTimeout,
        BrowserDialogPolicy dialogPolicy,
        TimeSpan dialogTimeout)
    {
        _context = context;
        _page = page;
        _navigationTimeout = navigationTimeout;
        _operationTimeout = navigationTimeout > actionTimeout
            ? navigationTimeout
            : actionTimeout;
        _dialogPolicy = dialogPolicy;
        _dialogTimeout = dialogTimeout;
        _page.Dialog += HandleDialog;
        _page.FileChooser += HandleFileChooser;
    }

    public string Url => _page.Url;

    public IReadOnlyList<BrowserDialogInfo> PendingDialogs => SnapshotPendingDialogs();

    public async ValueTask<BrowserPageInfo> NavigateAsync(
        string url,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        cancellationToken.ThrowIfCancellationRequested();

        IResponse? response = null;
        var interruptedByPrompt = await RunPromptAwareAsync(
            async () =>
            {
                response = await _page.GotoAsync(
                    url,
                    new PageGotoOptions
                    {
                        Timeout = (float)_navigationTimeout.TotalMilliseconds,
                        WaitUntil = WaitUntilState.DOMContentLoaded,
                    }).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
        var title = interruptedByPrompt
            ? _lastSnapshot?.Title ?? string.Empty
            : await _page.TitleAsync().ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return new BrowserPageInfo(_page.Url, title, response?.Status);
    }

    public async ValueTask RefreshAsync(
        bool bypassCache,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(_page.Url)
            || string.Equals(_page.Url, "about:blank", StringComparison.OrdinalIgnoreCase))
        {
            throw new BrowserNotNavigatedException();
        }
        cancellationToken.ThrowIfCancellationRequested();

        ICDPSession? session = null;
        try
        {
            if (bypassCache)
            {
                session = await _context.NewCDPSessionAsync(_page).ConfigureAwait(false);
                await session.SendAsync(
                    "Network.setCacheDisabled",
                    new Dictionary<string, object> { ["cacheDisabled"] = true })
                    .ConfigureAwait(false);
            }

            await _page.ReloadAsync(
                    new PageReloadOptions
                    {
                        Timeout = (float)_navigationTimeout.TotalMilliseconds,
                        WaitUntil = WaitUntilState.DOMContentLoaded,
                    })
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            if (session is not null)
            {
                try
                {
                    await session.SendAsync(
                        "Network.setCacheDisabled",
                        new Dictionary<string, object> { ["cacheDisabled"] = false })
                        .ConfigureAwait(false);
                }
                catch
                {
                }
                try
                {
                    await session.DetachAsync().ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }
    }

    public async ValueTask<BrowserPageSnapshot> SnapshotAsync(
        bool full,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(_page.Url)
            || string.Equals(_page.Url, "about:blank", StringComparison.OrdinalIgnoreCase))
        {
            throw new BrowserNotNavigatedException();
        }
        cancellationToken.ThrowIfCancellationRequested();

        var pending = SnapshotPendingDialogs();
        if (pending.Count > 0)
        {
            var cached = _lastSnapshot;
            return new BrowserPageSnapshot(
                _page.Url,
                cached?.Title ?? string.Empty,
                cached?.Tree ?? "- browser dialog is blocking the page",
                cached?.ElementCount ?? 0,
                pending);
        }

        var tree = await _page.Locator("body").AriaSnapshotAsync(
            new LocatorAriaSnapshotOptions
            {
                Boxes = false,
                Depth = full ? null : 6,
                Mode = AriaSnapshotMode.Ai,
            }).ConfigureAwait(false);
        var title = await _page.TitleAsync().ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var references = ElementReferencePattern.Matches(tree)
            .Select(match => match.Groups[1].Value)
            .Distinct(StringComparer.Ordinal)
            .Count();
        var snapshot = new BrowserPageSnapshot(
            _page.Url,
            title,
            tree,
            references,
            SnapshotPendingDialogs());
        _lastSnapshot = snapshot;
        return snapshot;
    }

    public async ValueTask<BrowserInteractionResult> InteractAsync(
        BrowserInteractionRequest request,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (SnapshotPendingDialogs().Count > 0)
        {
            throw new BrowserDialogPendingException();
        }

        await RunPromptAwareAsync(
            request.Kind switch
            {
                BrowserInteractionKind.Click => () =>
                    _page.Locator($"aria-ref={request.Reference}").ClickAsync(),
                BrowserInteractionKind.Type => () =>
                    _page.Locator($"aria-ref={request.Reference}").FillAsync(request.Text ?? string.Empty),
                BrowserInteractionKind.Scroll => () =>
                    _page.Mouse.WheelAsync(
                        0,
                        string.Equals(request.Direction, "up", StringComparison.Ordinal)
                            ? -500
                            : 500),
                BrowserInteractionKind.Back => async () =>
                {
                    await _page.GoBackAsync(
                        new PageGoBackOptions
                        {
                            WaitUntil = WaitUntilState.DOMContentLoaded,
                            Timeout = (float)_navigationTimeout.TotalMilliseconds,
                        }).ConfigureAwait(false);
                },
                BrowserInteractionKind.Press => () =>
                    _page.Keyboard.PressAsync(request.Key ?? string.Empty),
                _ => throw new ArgumentOutOfRangeException(nameof(request)),
            },
            cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return new BrowserInteractionResult(_page.Url, SnapshotPendingDialogs());
    }

    public async ValueTask<IReadOnlyList<BrowserImageInfo>> GetImagesAsync(
        int maximum,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (maximum < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maximum));
        }
        if (SnapshotPendingDialogs().Count > 0)
        {
            throw new BrowserDialogPendingException();
        }
        cancellationToken.ThrowIfCancellationRequested();

        var locator = _page.Locator("img");
        var count = Math.Min(maximum, await locator.CountAsync().ConfigureAwait(false));
        var images = new List<BrowserImageInfo>(count);
        for (var index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var image = locator.Nth(index);
            var source = await image.EvaluateAsync<string>(
                "img => (img.currentSrc || img.src || '').slice(0, 4097)").ConfigureAwait(false);
            if (source.Length > BrowserNavigationPolicy.MaximumUrlCharacters
                || !Uri.TryCreate(source, UriKind.Absolute, out var uri)
                || uri.Scheme is not ("http" or "https"))
            {
                continue;
            }
            var alt = await image.EvaluateAsync<string>(
                "img => (img.alt || '').slice(0, 1001)").ConfigureAwait(false);
            var width = await image.EvaluateAsync<int>("img => img.naturalWidth || 0")
                .ConfigureAwait(false);
            var height = await image.EvaluateAsync<int>("img => img.naturalHeight || 0")
                .ConfigureAwait(false);
            images.Add(new BrowserImageInfo(source, alt, width, height));
        }
        cancellationToken.ThrowIfCancellationRequested();
        return images;
    }

    public async ValueTask<BrowserScreenshot> CaptureScreenshotAsync(
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (SnapshotPendingDialogs().Count > 0)
        {
            throw new BrowserDialogPendingException();
        }
        cancellationToken.ThrowIfCancellationRequested();

        byte[] bytes;
        try
        {
            bytes = await _page.ScreenshotAsync(
                    new PageScreenshotOptions
                    {
                        Animations = ScreenshotAnimations.Disabled,
                        Caret = ScreenshotCaret.Hide,
                        FullPage = false,
                        OmitBackground = false,
                        Scale = ScreenshotScale.Device,
                        Timeout = (float)_operationTimeout.TotalMilliseconds,
                        Type = ScreenshotType.Png,
                    })
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException exception)
        {
            throw new BrowserScreenshotCaptureException(
                "Browser viewport capture exceeded its timeout before vision analysis began.",
                exception);
        }
        catch (PlaywrightException exception) when (
            exception.Message.Contains("timeout", StringComparison.OrdinalIgnoreCase))
        {
            throw new BrowserScreenshotCaptureException(
                "Browser viewport capture exceeded its timeout before vision analysis began.",
                exception);
        }
        cancellationToken.ThrowIfCancellationRequested();
        var viewport = _page.ViewportSize;
        return new BrowserScreenshot(
            bytes,
            viewport?.Width ?? 1280,
            viewport?.Height ?? 800);
    }

    public async ValueTask<BrowserVideoFrameSet> ExtractVideoFramesAsync(
        ReadOnlyMemory<byte> videoBytes,
        string mediaType,
        BrowserVideoFrameExtractionRequest request,
        CancellationToken cancellationToken)
    {
        const int maximumFrameDataUrlCharacters = 2 * 1024 * 1024;
        const int maximumTotalDataUrlCharacters = 48 * 1024 * 1024;

        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(request);
        if (videoBytes.IsEmpty)
        {
            throw new ArgumentException("Video data cannot be empty.", nameof(videoBytes));
        }
        if (string.IsNullOrWhiteSpace(mediaType)
            || !mediaType.StartsWith("video/", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("A video MIME type is required.", nameof(mediaType));
        }
        if (request.MaximumFrames is < 1 or > 32)
        {
            throw new ArgumentOutOfRangeException(nameof(request.MaximumFrames));
        }
        if (request.MaximumWidth is < 1 or > 2_560)
        {
            throw new ArgumentOutOfRangeException(nameof(request.MaximumWidth));
        }
        if (request.MaximumHeight is < 1 or > 1_600)
        {
            throw new ArgumentOutOfRangeException(nameof(request.MaximumHeight));
        }
        var hasTimeRange = request.StartTimeSeconds is not null
                           || request.EndTimeSeconds is not null;
        var hasFrameRange = request.StartFrame is not null || request.EndFrame is not null;
        if (hasTimeRange && hasFrameRange)
        {
            throw new ArgumentException(
                "Video extraction accepts either a time range or a frame range, not both.",
                nameof(request));
        }
        if (request.StartTimeSeconds is < 0
            || request.EndTimeSeconds is <= 0
            || (request.StartTimeSeconds is not null
                && request.EndTimeSeconds is not null
                && request.EndTimeSeconds <= request.StartTimeSeconds))
        {
            throw new ArgumentOutOfRangeException(nameof(request), "The video time range is invalid.");
        }
        if (request.StartFrame is <= 0
            || request.EndFrame is <= 0
            || (request.StartFrame is not null
                && request.EndFrame is not null
                && request.EndFrame < request.StartFrame))
        {
            throw new ArgumentOutOfRangeException(nameof(request), "The video frame range is invalid.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var videoBase64 = Convert.ToBase64String(videoBytes.Span);
        string resultJson;
        try
        {
            resultJson = await _page.EvaluateAsync<string>(
                    VideoFrameExtractionScript,
                    new Dictionary<string, object>
                    {
                        ["videoBase64"] = videoBase64,
                        ["mediaType"] = mediaType,
                        ["frameCount"] = request.MaximumFrames,
                        ["maxWidth"] = request.MaximumWidth,
                        ["maxHeight"] = request.MaximumHeight,
                        ["startTimeSeconds"] = request.StartTimeSeconds ?? -1d,
                        ["endTimeSeconds"] = request.EndTimeSeconds ?? -1d,
                        ["startFrame"] = request.StartFrame ?? 0,
                        ["endFrame"] = request.EndFrame ?? 0,
                    })
                .WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (PlaywrightException exception)
        {
            throw new BrowserVideoDecodeException(
                "The installed browser could not decode this video.",
                exception);
        }

        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            using var document = JsonDocument.Parse(resultJson);
            var root = document.RootElement;
            var duration = root.GetProperty("durationSeconds").GetDouble();
            var sourceWidth = root.GetProperty("sourceWidth").GetInt32();
            var sourceHeight = root.GetProperty("sourceHeight").GetInt32();
            var totalSampleFrames = root.GetProperty("totalSampleFrames").GetInt32();
            if (totalSampleFrames <= 0)
            {
                throw new BrowserVideoDecodeException(
                    "The installed browser returned an invalid sampled-frame count.");
            }
            var frames = new List<BrowserVideoFrame>(request.MaximumFrames);
            var totalCharacters = 0;
            foreach (var item in root.GetProperty("frames").EnumerateArray())
            {
                var dataUrl = item.GetProperty("dataUrl").GetString() ?? string.Empty;
                totalCharacters += dataUrl.Length;
                if (!dataUrl.StartsWith("data:image/jpeg;base64,", StringComparison.Ordinal)
                    || dataUrl.Length > maximumFrameDataUrlCharacters
                    || totalCharacters > maximumTotalDataUrlCharacters)
                {
                    throw new BrowserVideoDecodeException(
                        "The decoded video frames exceeded the safe input limit.");
                }
                var frameNumber = item.GetProperty("frameNumber").GetInt32();
                if (frameNumber is < 1 || frameNumber > totalSampleFrames)
                {
                    throw new BrowserVideoDecodeException(
                        "The installed browser returned an invalid sampled-frame number.");
                }
                frames.Add(new BrowserVideoFrame(
                    frameNumber,
                    dataUrl,
                    item.GetProperty("timestampSeconds").GetDouble(),
                    item.GetProperty("width").GetInt32(),
                    item.GetProperty("height").GetInt32()));
            }

            if (frames.Count == 0)
            {
                throw new BrowserVideoDecodeException(
                    "The installed browser returned no decodable video frames.");
            }

            return new BrowserVideoFrameSet(
                duration,
                sourceWidth,
                sourceHeight,
                totalSampleFrames,
                frames);
        }
        catch (BrowserVideoDecodeException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is JsonException
                or InvalidOperationException
                or KeyNotFoundException
                or FormatException
                or OverflowException)
        {
            throw new BrowserVideoDecodeException(
                "The installed browser returned invalid video frame data.",
                exception);
        }
    }

    public async ValueTask<VisualCapture> CaptureVisualAsync(
        VisualCaptureProfile profile,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(profile);
        if (SnapshotPendingDialogs().Count > 0)
        {
            throw new BrowserDialogPendingException();
        }
        cancellationToken.ThrowIfCancellationRequested();

        var cssWidth = Math.Clamp((int)Math.Round(profile.Width / profile.DpiScale), 320, 2_560);
        var cssHeight = Math.Clamp((int)Math.Round(profile.Height / profile.DpiScale), 240, 1_600);
        var session = await _context.NewCDPSessionAsync(_page).ConfigureAwait(false);
        try
        {
            await session.SendAsync(
                "Emulation.setDeviceMetricsOverride",
                new Dictionary<string, object>
                {
                    ["width"] = cssWidth,
                    ["height"] = cssHeight,
                    ["deviceScaleFactor"] = profile.DpiScale,
                    ["mobile"] = false,
                }).ConfigureAwait(false);
            await session.SendAsync(
                "Emulation.setEmulatedMedia",
                new Dictionary<string, object>
                {
                    ["media"] = "screen",
                    ["features"] = MediaFeatures(profile.Theme),
                }).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            var bytes = await _page.ScreenshotAsync(
                new PageScreenshotOptions
                {
                    Animations = ScreenshotAnimations.Disabled,
                    Caret = ScreenshotCaret.Hide,
                    FullPage = false,
                    OmitBackground = false,
                    Scale = ScreenshotScale.Device,
                    Type = ScreenshotType.Png,
                }).ConfigureAwait(false);
            var auditJson = await _page.EvaluateAsync<string>(VisualAuditScript).ConfigureAwait(false);
            var audited = JsonSerializer.Deserialize<BrowserVisualAuditDto[]>(
                              auditJson,
                              new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                          ?? [];
            var source = new ArtifactSourceAnchor
            {
                Kind = ArtifactAnchorKind.Dom,
                PageUrl = _page.Url,
                DomSelector = "html",
            };
            return new VisualCapture
            {
                Profile = profile with
                {
                    Width = Math.Max(1, (int)Math.Round(cssWidth * profile.DpiScale)),
                    Height = Math.Max(1, (int)Math.Round(cssHeight * profile.DpiScale)),
                },
                PngBytes = bytes,
                Source = source,
                Elements = audited.Take(2_000).Select(item => new VisualAuditElement
                {
                    Reference = item.Reference ?? "dom",
                    Role = item.Role ?? "element",
                    Name = item.Name ?? string.Empty,
                    X = item.X * profile.DpiScale,
                    Y = item.Y * profile.DpiScale,
                    Width = item.Width * profile.DpiScale,
                    Height = item.Height * profile.DpiScale,
                    IsVisible = true,
                    IsFocusable = item.IsFocusable,
                    HasContentOverflow = item.HasContentOverflow,
                    Foreground = item.Foreground,
                    Background = item.Background,
                    FontSize = item.FontSize * profile.DpiScale,
                    IsBold = item.FontWeight >= 600,
                    Anchor = new ArtifactSourceAnchor
                    {
                        Kind = ArtifactAnchorKind.Dom,
                        PageUrl = _page.Url,
                        DomSelector = item.Reference,
                    },
                }).ToArray(),
            };
        }
        finally
        {
            try
            {
                await session.SendAsync(
                    "Emulation.setEmulatedMedia",
                    new Dictionary<string, object>
                    {
                        ["media"] = string.Empty,
                        ["features"] = Array.Empty<object>(),
                    }).ConfigureAwait(false);
            }
            catch
            {
            }
            try
            {
                await session.SendAsync(
                    "Emulation.clearDeviceMetricsOverride",
                    new Dictionary<string, object>()).ConfigureAwait(false);
            }
            catch
            {
            }
            try
            {
                await session.DetachAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    private static object[] MediaFeatures(string theme)
    {
        var normalized = theme.Trim().ToLowerInvariant();
        return normalized switch
        {
            "dark" =>
            [
                new Dictionary<string, object> { ["name"] = "prefers-color-scheme", ["value"] = "dark" },
                new Dictionary<string, object> { ["name"] = "prefers-contrast", ["value"] = "no-preference" },
                new Dictionary<string, object> { ["name"] = "forced-colors", ["value"] = "none" },
            ],
            "high contrast" or "high-contrast" =>
            [
                new Dictionary<string, object> { ["name"] = "prefers-color-scheme", ["value"] = "dark" },
                new Dictionary<string, object> { ["name"] = "prefers-contrast", ["value"] = "more" },
                new Dictionary<string, object> { ["name"] = "forced-colors", ["value"] = "active" },
            ],
            _ =>
            [
                new Dictionary<string, object> { ["name"] = "prefers-color-scheme", ["value"] = "light" },
                new Dictionary<string, object> { ["name"] = "prefers-contrast", ["value"] = "no-preference" },
                new Dictionary<string, object> { ["name"] = "forced-colors", ["value"] = "none" },
            ],
        };
    }

    private const string VisualAuditScript = """
        () => {
          const selector = (element) => {
            if (element.id) return `#${CSS.escape(element.id)}`;
            const testId = element.getAttribute('data-testid');
            if (testId) return `[data-testid="${CSS.escape(testId)}"]`;
            const parts = [];
            let current = element;
            while (current && current.nodeType === Node.ELEMENT_NODE && parts.length < 6) {
              let part = current.tagName.toLowerCase();
              if (current.parentElement) {
                const siblings = Array.from(current.parentElement.children).filter(x => x.tagName === current.tagName);
                if (siblings.length > 1) part += `:nth-of-type(${siblings.indexOf(current) + 1})`;
              }
              parts.unshift(part);
              current = current.parentElement;
            }
            return parts.join(' > ');
          };
          const effectiveBackground = (element) => {
            let current = element;
            while (current) {
              const value = getComputedStyle(current).backgroundColor;
              if (value && value !== 'transparent' && !value.endsWith(', 0)')) return value;
              current = current.parentElement;
            }
            return getComputedStyle(document.documentElement).backgroundColor || 'rgb(255, 255, 255)';
          };
          const implicitRole = (element) => {
            const tag = element.tagName.toLowerCase();
            if (tag === 'a' && element.hasAttribute('href')) return 'link';
            if (tag === 'input') return element.type === 'checkbox' ? 'checkbox' : element.type === 'radio' ? 'radio' : 'textbox';
            return ({button:'button', select:'combobox', textarea:'textbox', img:'image'}[tag] || tag);
          };
          const accessibleName = (element) => {
            const labelled = element.getAttribute('aria-labelledby');
            const labelledText = labelled ? labelled.split(/\s+/).map(id => document.getElementById(id)?.textContent || '').join(' ') : '';
            return (element.getAttribute('aria-label') || labelledText || element.getAttribute('alt') || element.getAttribute('title') || element.innerText || element.value || '').trim().slice(0, 240);
          };
          const items = [];
          for (const element of document.querySelectorAll('body *')) {
            if (items.length >= 2000) break;
            const rect = element.getBoundingClientRect();
            const style = getComputedStyle(element);
            if (rect.width <= 0 || rect.height <= 0 || style.display === 'none' || style.visibility === 'hidden' || Number(style.opacity) === 0) continue;
            const fontWeight = Number.parseInt(style.fontWeight, 10);
            items.push({
              Reference: selector(element),
              Role: element.getAttribute('role') || implicitRole(element),
              Name: accessibleName(element),
              X: rect.x,
              Y: rect.y,
              Width: rect.width,
              Height: rect.height,
              IsFocusable: element.matches('a[href],button,input,select,textarea,[tabindex]:not([tabindex="-1"])'),
              HasContentOverflow: element.scrollWidth > element.clientWidth + 1 || element.scrollHeight > element.clientHeight + 1,
              Foreground: style.color,
              Background: effectiveBackground(element),
              FontSize: Number.parseFloat(style.fontSize) || 14,
              FontWeight: Number.isFinite(fontWeight) ? fontWeight : (style.fontWeight === 'bold' ? 700 : 400)
            });
          }
          return JSON.stringify(items);
        }
        """;

    private sealed record BrowserVisualAuditDto(
        string? Reference,
        string? Role,
        string? Name,
        double X,
        double Y,
        double Width,
        double Height,
        bool IsFocusable,
        bool HasContentOverflow,
        string? Foreground,
        string? Background,
        double FontSize,
        int FontWeight);

    public async ValueTask<BrowserDialogResponseResult> RespondToDialogAsync(
        BrowserDialogResponseRequest request,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        PendingBrowserPrompt prompt;
        Task<PendingBrowserPrompt> nextPrompt;
        lock (_promptGate)
        {
            if (_pendingPrompts.Count == 0)
            {
                throw new BrowserDialogNotFoundException();
            }
            if (!string.IsNullOrWhiteSpace(request.DialogId))
            {
                if (!_pendingPrompts.TryGetValue(request.DialogId, out prompt!))
                {
                    throw new BrowserDialogNotFoundException();
                }
            }
            else
            {
                if (_pendingPrompts.Count != 1)
                {
                    throw new BrowserDialogAmbiguousException();
                }
                prompt = _pendingPrompts.Values.Single();
            }

            if (prompt.FileChooser is not null
                && string.Equals(request.Action, "accept", StringComparison.Ordinal)
                && request.FilePaths.Count == 0)
            {
                throw new ArgumentException(
                    "Accepting a file chooser requires at least one safe file.",
                    nameof(request));
            }
            if (prompt.FileChooser is { IsMultiple: false }
                && request.FilePaths.Count > 1)
            {
                throw new ArgumentException(
                    "This file chooser accepts only one file.",
                    nameof(request));
            }
            if (prompt.Dialog is not null && request.FilePaths.Count > 0)
            {
                throw new ArgumentException(
                    "Files are valid only for a pending file chooser.",
                    nameof(request));
            }

            _pendingPrompts.Remove(prompt.Info.Id);
            prompt.Timeout.Cancel();
            nextPrompt = _promptArrived.Task;
        }

        if (prompt.Dialog is not null)
        {
            if (string.Equals(request.Action, "accept", StringComparison.Ordinal))
            {
                await prompt.Dialog.AcceptAsync(
                    string.Equals(prompt.Info.Type, "prompt", StringComparison.Ordinal)
                        ? request.PromptText ?? string.Empty
                        : null).ConfigureAwait(false);
            }
            else
            {
                await prompt.Dialog.DismissAsync().ConfigureAwait(false);
            }
        }
        else if (prompt.FileChooser is not null)
        {
            await prompt.FileChooser.SetFilesAsync(
                string.Equals(request.Action, "accept", StringComparison.Ordinal)
                    ? request.FilePaths
                    : Array.Empty<string>()).ConfigureAwait(false);
        }

        if (prompt.TriggeringAction is { } triggeringAction && !triggeringAction.IsCompleted)
        {
            var completed = await Task.WhenAny(triggeringAction, nextPrompt)
                .WaitAsync(_operationTimeout, cancellationToken)
                .ConfigureAwait(false);
            if (ReferenceEquals(completed, triggeringAction))
            {
                await triggeringAction.ConfigureAwait(false);
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new BrowserDialogResponseResult(
            _page.Url,
            request.Action,
            prompt.Info,
            SnapshotPendingDialogs());
    }

    public async ValueTask ResetAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        await DismissPendingPromptsAsync().ConfigureAwait(false);
        await _page.GotoAsync(
            "about:blank",
            new PageGotoOptions
            {
                Timeout = (float)_navigationTimeout.TotalMilliseconds,
                WaitUntil = WaitUntilState.Commit,
            }).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _page.Dialog -= HandleDialog;
        _page.FileChooser -= HandleFileChooser;
        await DismissPendingPromptsAsync().ConfigureAwait(false);
        await _context.CloseAsync().ConfigureAwait(false);
    }

    private async Task<bool> RunPromptAwareAsync(
        Func<Task> actionFactory,
        CancellationToken cancellationToken)
    {
        Task<PendingBrowserPrompt> promptSignal;
        lock (_promptGate)
        {
            if (_pendingPrompts.Count > 0)
            {
                throw new BrowserDialogPendingException();
            }
            promptSignal = _promptArrived.Task;
        }

        var action = actionFactory();
        lock (_promptGate)
        {
            _activeAction = action;
        }
        _ = action.ContinueWith(
            completed =>
            {
                _ = completed.Exception;
                lock (_promptGate)
                {
                    if (ReferenceEquals(_activeAction, completed))
                    {
                        _activeAction = null;
                    }
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        var completed = await Task.WhenAny(action, promptSignal)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        if (ReferenceEquals(completed, action))
        {
            await action.ConfigureAwait(false);
            if (_dialogPolicy == BrowserDialogPolicy.MustRespond)
            {
                try
                {
                    var latePrompt = await promptSignal
                        .WaitAsync(TimeSpan.FromMilliseconds(150), cancellationToken)
                        .ConfigureAwait(false);
                    lock (_promptGate)
                    {
                        latePrompt.TriggeringAction ??= action;
                    }
                    return true;
                }
                catch (TimeoutException)
                {
                }
            }
            return false;
        }

        var prompt = await promptSignal.ConfigureAwait(false);
        lock (_promptGate)
        {
            prompt.TriggeringAction ??= action;
        }
        return true;
    }

    private void HandleDialog(object? sender, IDialog dialog)
    {
        _ = sender;
        if (_dialogPolicy != BrowserDialogPolicy.MustRespond)
        {
            Observe(_dialogPolicy == BrowserDialogPolicy.AutoAccept
                ? dialog.AcceptAsync(
                    string.Equals(dialog.Type, "prompt", StringComparison.Ordinal)
                        ? dialog.DefaultValue
                        : null)
                : dialog.DismissAsync());
            return;
        }

        CapturePrompt(new PendingBrowserPrompt(
            new BrowserDialogInfo(
                NextPromptId(),
                dialog.Type,
                dialog.Message,
                dialog.DefaultValue,
                DateTimeOffset.UtcNow),
            dialog,
            fileChooser: null));
    }

    private void HandleFileChooser(object? sender, IFileChooser chooser)
    {
        _ = sender;
        if (_dialogPolicy != BrowserDialogPolicy.MustRespond)
        {
            Observe(chooser.SetFilesAsync(Array.Empty<string>()));
            return;
        }

        CapturePrompt(new PendingBrowserPrompt(
            new BrowserDialogInfo(
                NextPromptId(),
                "filechooser",
                "Page requested local file selection.",
                DefaultPrompt: null,
                DateTimeOffset.UtcNow,
                chooser.IsMultiple),
            dialog: null,
            chooser));
    }

    private void CapturePrompt(PendingBrowserPrompt prompt)
    {
        TaskCompletionSource<PendingBrowserPrompt> signal;
        lock (_promptGate)
        {
            if (_disposed)
            {
                Observe(DismissPromptAsync(prompt));
                return;
            }
            prompt.TriggeringAction = _activeAction;
            _pendingPrompts[prompt.Info.Id] = prompt;
            signal = _promptArrived;
            _promptArrived = NewPromptSignal();
        }
        signal.TrySetResult(prompt);
        Observe(ExpirePromptAsync(prompt));
    }

    private async Task ExpirePromptAsync(PendingBrowserPrompt prompt)
    {
        try
        {
            await Task.Delay(_dialogTimeout, prompt.Timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        lock (_promptGate)
        {
            if (!_pendingPrompts.Remove(prompt.Info.Id))
            {
                return;
            }
        }
        await DismissPromptAsync(prompt).ConfigureAwait(false);
    }

    private async Task DismissPendingPromptsAsync()
    {
        PendingBrowserPrompt[] prompts;
        lock (_promptGate)
        {
            prompts = _pendingPrompts.Values.ToArray();
            _pendingPrompts.Clear();
            foreach (var prompt in prompts)
            {
                prompt.Timeout.Cancel();
            }
        }
        foreach (var prompt in prompts)
        {
            try
            {
                await DismissPromptAsync(prompt).ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    private static Task DismissPromptAsync(PendingBrowserPrompt prompt) =>
        prompt.Dialog is not null
            ? prompt.Dialog.DismissAsync()
            : prompt.FileChooser!.SetFilesAsync(Array.Empty<string>());

    private IReadOnlyList<BrowserDialogInfo> SnapshotPendingDialogs()
    {
        lock (_promptGate)
        {
            return _pendingPrompts.Values
                .OrderBy(prompt => prompt.Info.OpenedAt)
                .Select(prompt => prompt.Info)
                .ToArray();
        }
    }

    private string NextPromptId() =>
        $"dialog-{Interlocked.Increment(ref _promptSequence)}";

    private static TaskCompletionSource<PendingBrowserPrompt> NewPromptSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static void Observe(Task task) =>
        _ = task.ContinueWith(
            completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    private sealed class PendingBrowserPrompt(
        BrowserDialogInfo info,
        IDialog? dialog,
        IFileChooser? fileChooser)
    {
        public BrowserDialogInfo Info { get; } = info;

        public IDialog? Dialog { get; } = dialog;

        public IFileChooser? FileChooser { get; } = fileChooser;

        public CancellationTokenSource Timeout { get; } = new();

        public Task? TriggeringAction { get; set; }
    }
}
