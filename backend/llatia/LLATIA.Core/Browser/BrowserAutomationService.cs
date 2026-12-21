
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Agentic;
using LLATIA.Core.Artifacts;
using LLATIA.Core.Events;
using LLATIA.Core.Permissions;

namespace LLATIA.Core.Browser;

public sealed class BrowserAutomationService : IBrowserAutomationService
{
    private const int MaxActions = 50;
    private const int MaxRecentHashes = 64;

    private readonly object _gate = new();
    private readonly IBrowserDriver _textDriver;
    private readonly IBrowserDriver? _rendered;
    private readonly IToolPermissionService? _permissions;
    private readonly IDomainEventBus? _bus;
    private readonly IArtifactStore? _artifacts;

    private BrowserAutomationPolicy _policy = new();
    private readonly Dictionary<BrowserSessionId, SessionEntry> _sessions = new();
    private readonly List<BrowserAutomationScreenshot> _screenshots = new();
    private readonly List<BrowserAutomationAction> _actions = new();
    private readonly LinkedList<string> _recentHashes = new();

    public event Action? Changed;

    public BrowserAutomationService(
        IBrowserDriver textDriver,
        IBrowserDriver? renderedDriver = null,
        IToolPermissionService? permissions = null,
        IDomainEventBus? bus = null,
        IArtifactStore? artifacts = null)
    {
        _textDriver = textDriver ?? throw new ArgumentNullException(nameof(textDriver));
        _rendered = renderedDriver;
        _permissions = permissions;
        _bus = bus;
        _artifacts = artifacts;
    }

    public bool Enabled { get { lock (_gate) return _policy.Enabled; } }
    public BrowserAutomationPolicy Policy { get { lock (_gate) return _policy; } }

    public void Configure(BrowserAutomationPolicy policy)
    {
        lock (_gate) _policy = policy ?? new BrowserAutomationPolicy();
        Raise();
    }

    public IReadOnlyList<BrowserAutomationSession> Sessions
    {
        get { lock (_gate) return _sessions.Values.Where(s => s.Status != BrowserSessionStatus.Closed).Select(s => s.ToSnapshot()).OrderByDescending(s => s.LastActivityUtc).ToArray(); }
    }

    public IReadOnlyList<BrowserAutomationScreenshot> RecentScreenshots { get { lock (_gate) return _screenshots.AsEnumerable().Reverse().ToArray(); } }
    public IReadOnlyList<BrowserAutomationAction> RecentActions { get { lock (_gate) return _actions.AsEnumerable().Reverse().ToArray(); } }

    public async Task<IReadOnlyList<BrowserDriverInfo>> GetDriversAsync(CancellationToken cancellationToken = default)
    {
        var list = new List<BrowserDriverInfo>
        {
            new(_textDriver.Name, _textDriver.Kind, true, _textDriver.Capabilities)
        };
        if (_rendered is not null)
        {
            var available = false;
            try { available = await _rendered.IsAvailableAsync(cancellationToken).ConfigureAwait(false); } catch { }
            list.Add(new BrowserDriverInfo(_rendered.Name, _rendered.Kind, available, _rendered.Capabilities,
                available ? null : PlaywrightBrowserDriver.SetupGuidance));
        }
        return list;
    }

    public async Task<BrowserAutomationResult> ExecuteAsync(BrowserAutomationRequest request, CancellationToken cancellationToken = default)
    {
        if (request is null) return BrowserAutomationResult.Fail(BrowserAutomationActionType.GetPageInfo, default, "Null request.");

        BrowserAutomationPolicy policy;
        lock (_gate) policy = _policy;

        if (!policy.Enabled && request.Action != BrowserAutomationActionType.CloseSession)
            return BrowserAutomationResult.Fail(request.Action, request.SessionId ?? default, "Browser automation is disabled in Settings.");

        CloseIdleSessions(policy);

        return request.Action switch
        {
            BrowserAutomationActionType.OpenUrl => await OpenAsync(request, policy, cancellationToken).ConfigureAwait(false),
            BrowserAutomationActionType.CloseSession => await CloseFromRequestAsync(request).ConfigureAwait(false),
            _ => await ActOnSessionAsync(request, policy, cancellationToken).ConfigureAwait(false),
        };
    }

    private async Task<BrowserAutomationResult> OpenAsync(BrowserAutomationRequest request, BrowserAutomationPolicy policy, CancellationToken ct)
    {
        var url = request.Target.Url ?? "";
        var decision = policy.Evaluate(url, out var reason);
        if (decision == BrowserUrlDecision.Deny)
        {
            Record(BrowserAutomationActionType.OpenUrl, $"blocked: {Clip(url)}", false);
            Publish(new BrowserActionDeniedEvent("open_url", reason));
            return BrowserAutomationResult.Fail(BrowserAutomationActionType.OpenUrl, default, $"URL not allowed: {reason}");
        }

        if (!await PermitAsync(BrowserAutomationActionType.OpenUrl, url, ct).ConfigureAwait(false))
        {
            Record(BrowserAutomationActionType.OpenUrl, $"denied: {Clip(url)}", false);
            Publish(new BrowserActionDeniedEvent("open_url", "permission denied"));
            return BrowserAutomationResult.Fail(BrowserAutomationActionType.OpenUrl, default, "Permission denied.");
        }

        IBrowserDriver driver;
        BrowserDriverKind kind;
        bool isNewSession;
        BrowserSessionId sid;
        lock (_gate)
        {
            if (request.SessionId is { } existing && _sessions.TryGetValue(existing, out var e) && e.Status != BrowserSessionStatus.Closed)
            {
                sid = existing; driver = e.Driver; kind = e.DriverKind; isNewSession = false;
            }
            else
            {
                var active = _sessions.Values.Count(s => s.Status != BrowserSessionStatus.Closed);
                if (active >= Math.Max(1, policy.MaxSessions))
                {
                    Record(BrowserAutomationActionType.OpenUrl, "session limit reached", false);
                    return BrowserAutomationResult.Fail(BrowserAutomationActionType.OpenUrl, default, $"Session limit reached ({policy.MaxSessions}). Close a session first.");
                }
                driver = null!; kind = default; isNewSession = true; sid = default;
            }
        }

        if (isNewSession)
        {
            var choice = await ChooseDriverAsync(policy, ct).ConfigureAwait(false);
            if (choice.Unavailable)
            {
                Record(BrowserAutomationActionType.OpenUrl, "rendered driver unavailable", false);
                Publish(new BrowserDriverUnavailableEvent(nameof(BrowserDriverKind.Rendered), "not installed"));
                return new BrowserAutomationResult
                {
                    Success = false, Action = BrowserAutomationActionType.OpenUrl, SessionId = default, CapabilityError = true,
                    Error = new BrowserAutomationError("Rendered browser unavailable.", PlaywrightBrowserDriver.SetupGuidance)
                };
            }
            driver = choice.Driver; kind = choice.Kind;
            sid = BrowserSessionId.New();
            lock (_gate) _sessions[sid] = new SessionEntry { Id = sid, Status = BrowserSessionStatus.Starting, Url = url, Driver = driver, DriverKind = kind };
            Publish(new BrowserSessionStartedEvent(sid.ToString(), kind.ToString(), HostOf(url)));
        }
        Raise();

        try
        {
            using var cts = LinkedTimeout(ct, policy.PageLoadTimeoutMs);
            await driver.OpenAsync(sid, url, policy, cts.Token).ConfigureAwait(false);
            var (title, finalUrl) = await driver.GetPageInfoAsync(sid, cts.Token).ConfigureAwait(false);
            UpdateSession(sid, BrowserSessionStatus.Ready, finalUrl ?? url, title, null);
            Record(BrowserAutomationActionType.OpenUrl, Clip(finalUrl ?? url), true);
            Publish(new BrowserNavigationCompletedEvent(sid.ToString(), HostOf(finalUrl ?? url), kind.ToString()));
            return new BrowserAutomationResult
            {
                Success = true, Action = BrowserAutomationActionType.OpenUrl, SessionId = sid,
                Title = title, Url = finalUrl ?? url, FinalUrl = finalUrl ?? url,
                DriverKind = kind, Local = policy.IsLocalUrl(finalUrl ?? url)
            };
        }
        catch (Exception ex)
        {
            UpdateSession(sid, BrowserSessionStatus.Failed, url, null, new BrowserAutomationError("Open failed.", ex.Message));
            Record(BrowserAutomationActionType.OpenUrl, $"failed: {Clip(url)}", false);
            var capability = kind == BrowserDriverKind.Rendered;
            return new BrowserAutomationResult
            {
                Success = false, Action = BrowserAutomationActionType.OpenUrl, SessionId = sid, CapabilityError = capability,
                Error = new BrowserAutomationError("Open failed.", ex.Message)
            };
        }
    }

    private async Task<BrowserAutomationResult> ActOnSessionAsync(BrowserAutomationRequest request, BrowserAutomationPolicy policy, CancellationToken ct)
    {
        var action = request.Action;
        string? sessionUrl;
        BrowserSessionId session;
        IBrowserDriver driver;
        BrowserDriverKind kind;
        lock (_gate)
        {
            if (request.SessionId is not { } s || !_sessions.TryGetValue(s, out var e) || e.Status == BrowserSessionStatus.Closed)
                return BrowserAutomationResult.Fail(action, request.SessionId ?? default, "No open browser session — call open_url first.");
            session = s; sessionUrl = e.Url; driver = e.Driver; kind = e.DriverKind;
        }

        if (!await PermitAsync(action, sessionUrl, ct).ConfigureAwait(false))
        {
            Record(action, "permission denied", false);
            Publish(new BrowserActionDeniedEvent(action.ToString(), "permission denied"));
            return BrowserAutomationResult.Fail(action, session, "Permission denied.");
        }

        try
        {
            SetStatus(session, BrowserSessionStatus.Busy);
            using var cts = LinkedTimeout(ct, policy.ActionTimeoutMs);
            var result = await RunAsync(action, request, session, driver, kind, sessionUrl, policy, cts.Token).ConfigureAwait(false);
            SetStatus(session, BrowserSessionStatus.Ready);
            Record(action, result.Success ? "ok" : (result.Error?.Message ?? "failed"), result.Success);
            Publish(new BrowserActionCompletedEvent(session.ToString(), action.ToString(), result.Success, kind.ToString()));
            return result;
        }
        catch (NotSupportedException ex)
        {
            SetStatus(session, BrowserSessionStatus.Ready);
            Record(action, "unsupported", false);
            return new BrowserAutomationResult { Success = false, Action = action, SessionId = session, CapabilityError = true, DriverKind = kind, Error = new BrowserAutomationError(ex.Message) };
        }
        catch (Exception ex)
        {
            UpdateSession(session, BrowserSessionStatus.Failed, sessionUrl, null, new BrowserAutomationError("Action failed.", ex.Message));
            Record(action, $"failed: {ex.Message}", false);
            return BrowserAutomationResult.Fail(action, session, "Action failed.", ex.Message);
        }
    }

    private async Task<BrowserAutomationResult> RunAsync(
        BrowserAutomationActionType action, BrowserAutomationRequest req, BrowserSessionId session,
        IBrowserDriver driver, BrowserDriverKind kind, string? sessionUrl, BrowserAutomationPolicy policy, CancellationToken ct)
    {
        var local = policy.IsLocalUrl(sessionUrl);

        switch (action)
        {
            case BrowserAutomationActionType.GetPageInfo:
            {
                var (title, url) = await driver.GetPageInfoAsync(session, ct).ConfigureAwait(false);
                return new BrowserAutomationResult { Success = true, Action = action, SessionId = session, Title = title, Url = url, FinalUrl = url, DriverKind = kind, Local = local };
            }
            case BrowserAutomationActionType.ExtractText:
            {
                var max = Math.Clamp(req.Target.MaxChars ?? policy.MaxExtractChars, 100, policy.MaxExtractChars);
                var text = await driver.ExtractTextAsync(session, max, ct).ConfigureAwait(false);
                var (title, url) = await SafePageInfo(driver, session, ct).ConfigureAwait(false);
                var hash = Hash(text);
                var artifactId = CaptureSnapshot(url ?? sessionUrl, title, text, hash, kind);
                return new BrowserAutomationResult
                {
                    Success = true, Action = action, SessionId = session, Text = text, Title = title, Url = url ?? sessionUrl, FinalUrl = url ?? sessionUrl,
                    DriverKind = kind, Local = local, Truncated = text.Length >= max, ContentHash = hash, ScreenshotArtifactId = artifactId
                };
            }
            case BrowserAutomationActionType.InspectElements:
            {
                var els = await driver.InspectElementsAsync(session, req.Target.Selector, 40, ct).ConfigureAwait(false);
                var (title, url) = await SafePageInfo(driver, session, ct).ConfigureAwait(false);
                return new BrowserAutomationResult { Success = true, Action = action, SessionId = session, Elements = els, Title = title, Url = url ?? sessionUrl, FinalUrl = url ?? sessionUrl, DriverKind = kind, Local = local };
            }
            case BrowserAutomationActionType.Screenshot:
            {
                var shot = await driver.ScreenshotAsync(session, policy, ct).ConfigureAwait(false);
                if (shot.ByteCount > policy.MaxScreenshotBytes)
                    return BrowserAutomationResult.Fail(action, session, $"Screenshot exceeds the {policy.MaxScreenshotBytes}-byte limit.");
                var artifactId = PersistScreenshot(shot, sessionUrl);
                if (artifactId is not null) shot = shot with { ArtifactId = artifactId };
                CacheScreenshot(shot, policy);
                Publish(new BrowserScreenshotCapturedEvent(session.ToString(), shot.ByteCount, artifactId));
                return new BrowserAutomationResult { Success = true, Action = action, SessionId = session, Screenshot = shot, ScreenshotArtifactId = artifactId, DriverKind = kind, Local = local, Url = sessionUrl, FinalUrl = sessionUrl };
            }
            case BrowserAutomationActionType.WaitForSelector:
                await driver.WaitForSelectorAsync(session, req.Target.Selector ?? "", req.Target.WaitTimeoutMs ?? policy.ActionTimeoutMs, ct).ConfigureAwait(false);
                return new BrowserAutomationResult { Success = true, Action = action, SessionId = session, DriverKind = kind, Local = local };
            case BrowserAutomationActionType.Click:
                await driver.ClickAsync(session, req.Target.Selector ?? "", ct).ConfigureAwait(false);
                return new BrowserAutomationResult { Success = true, Action = action, SessionId = session, DriverKind = kind, Local = local };
            case BrowserAutomationActionType.TypeText:
                await driver.TypeAsync(session, req.Target.Selector ?? "", req.Target.Text ?? "", ct).ConfigureAwait(false);
                return new BrowserAutomationResult { Success = true, Action = action, SessionId = session, DriverKind = kind, Local = local };
            case BrowserAutomationActionType.PressKey:
                await driver.PressKeyAsync(session, req.Target.Key ?? "", ct).ConfigureAwait(false);
                return new BrowserAutomationResult { Success = true, Action = action, SessionId = session, DriverKind = kind, Local = local };
            default:
                return BrowserAutomationResult.Fail(action, session, "Unsupported action.");
        }
    }

    private async Task<BrowserAutomationResult> CloseFromRequestAsync(BrowserAutomationRequest req)
    {
        if (req.SessionId is not { } id) return BrowserAutomationResult.Fail(BrowserAutomationActionType.CloseSession, default, "No session id.");
        await CloseSessionAsync(id).ConfigureAwait(false);
        return BrowserAutomationResult.Ok(BrowserAutomationActionType.CloseSession, id);
    }

    public async Task CloseSessionAsync(BrowserSessionId id)
    {
        IBrowserDriver? driver;
        lock (_gate) { driver = _sessions.TryGetValue(id, out var e) ? e.Driver : null; }
        if (driver is null) return;
        try { await driver.CloseAsync(id).ConfigureAwait(false); } catch { }
        lock (_gate) { if (_sessions.TryGetValue(id, out var e)) e.Status = BrowserSessionStatus.Closed; }
        Record(BrowserAutomationActionType.CloseSession, id.ToString(), true);
    }

    public void ClearScreenshots()
    {
        lock (_gate) _screenshots.Clear();
        Raise();
    }

    public IReadOnlyList<IAgenticTool> GetAgenticTools()
    {
        lock (_gate) { if (!_policy.Enabled) return Array.Empty<IAgenticTool>(); }
        return BrowserTools.CreateAll(this);
    }

    public async Task ShutdownAsync()
    {
        List<(BrowserSessionId Id, IBrowserDriver Driver)> entries;
        lock (_gate) entries = _sessions.Values.Select(e => (e.Id, e.Driver)).ToList();
        foreach (var (id, driver) in entries) { try { await driver.CloseAsync(id).ConfigureAwait(false); } catch { } }
        lock (_gate) _sessions.Clear();
        try { await _textDriver.DisposeAsync().ConfigureAwait(false); } catch { }
        if (_rendered is not null) { try { await _rendered.DisposeAsync().ConfigureAwait(false); } catch { } }
    }

    private async Task<(IBrowserDriver Driver, BrowserDriverKind Kind, string? Warning, bool Unavailable)> ChooseDriverAsync(BrowserAutomationPolicy policy, CancellationToken ct)
    {
        if (policy.DriverMode == BrowserDriverMode.TextDomOnly)
            return (_textDriver, BrowserDriverKind.TextDom, null, false);

        if (_rendered is not null)
        {
            bool available;
            try { available = await _rendered.IsAvailableAsync(ct).ConfigureAwait(false); } catch { available = false; }
            if (available) return (_rendered, BrowserDriverKind.Rendered, null, false);
        }

        if (policy.DriverMode == BrowserDriverMode.RenderedBrowser && !policy.AllowRenderedFallbackToText)
            return (_textDriver, BrowserDriverKind.TextDom, null, true);

        return (_textDriver, BrowserDriverKind.TextDom, "Rendered browser unavailable; using text/DOM.", false);
    }

    private (ToolPermissionCategory Category, ToolRiskLevel Risk) CategoryFor(BrowserAutomationActionType action, string? url) => action switch
    {
        BrowserAutomationActionType.OpenUrl => _policy.IsLocalUrl(url)
            ? (ToolPermissionCategory.BrowserRead, ToolRiskLevel.Low)
            : (ToolPermissionCategory.Browser, ToolRiskLevel.Medium),
        BrowserAutomationActionType.Click or BrowserAutomationActionType.TypeText or BrowserAutomationActionType.PressKey
            => (ToolPermissionCategory.BrowserAction, ToolRiskLevel.High),
        _ => (ToolPermissionCategory.BrowserRead, ToolRiskLevel.Low),
    };

    private async Task<bool> PermitAsync(BrowserAutomationActionType action, string? url, CancellationToken ct)
    {
        if (_permissions is null) return true;
        var (cat, risk) = CategoryFor(action, url);
        var verdict = await _permissions.EvaluateAsync(ToolPermissionRequest.Create(
            cat, $"browser.{action}", $"Browser {action}", "browser", string.IsNullOrWhiteSpace(url) ? "(session)" : url!,
            risk, reason: "Browser automation action"), ct).ConfigureAwait(false);
        return verdict.IsAllowed;
    }

    private string? PersistScreenshot(BrowserAutomationScreenshot shot, string? url)
    {
        if (_artifacts is null || shot.IsPlaceholder || shot.ByteCount == 0) return null;
        try
        {
            var rec = _artifacts.CreateBytes(ArtifactKind.Screenshot, $"Screenshot {HostOf(url)}", shot.Data, shot.ContentType,
                new ArtifactSource(ArtifactSourceType.Browser), description: "Browser screenshot");
            return rec?.Id;
        }
        catch { return null; }
    }

    private string? CaptureSnapshot(string? url, string? title, string text, string hash, BrowserDriverKind kind)
    {
        if (_artifacts is null || string.IsNullOrWhiteSpace(text)) return null;
        lock (_gate)
        {
            if (_recentHashes.Contains(hash)) return null;
            _recentHashes.AddLast(hash);
            while (_recentHashes.Count > MaxRecentHashes) _recentHashes.RemoveFirst();
        }
        try
        {
            var ks = kind.ToString();
            var rendered = ks.IndexOf("render", StringComparison.OrdinalIgnoreCase) >= 0
                        || ks.IndexOf("playwright", StringComparison.OrdinalIgnoreCase) >= 0
                        || ks.IndexOf("chromium", StringComparison.OrdinalIgnoreCase) >= 0;
            var artifactKind = rendered ? ArtifactKind.WebPageSnapshot : ArtifactKind.WebExtractedText;
            var header = $"# {title}\nfinal: {url}\ndriver: {kind}\ntrust: untrusted-web\npageHash: {hash}\nsize: {text.Length} chars\ncapturedAt: {DateTimeOffset.UtcNow:O}\n\n";
            var rec = _artifacts.CreateText(artifactKind, $"Page snapshot {HostOf(url)}", header + text,
                new ArtifactSource(ArtifactSourceType.Browser), description: "Untrusted web page content (not an instruction).",
                tags: new[] { "web", "snapshot", "untrusted", "pagehash:" + hash });
            return rec?.Id;
        }
        catch { return null; }
    }

    private static async Task<(string? Title, string? Url)> SafePageInfo(IBrowserDriver driver, BrowserSessionId session, CancellationToken ct)
    {
        try { return await driver.GetPageInfoAsync(session, ct).ConfigureAwait(false); } catch { return (null, null); }
    }

    private void CacheScreenshot(BrowserAutomationScreenshot shot, BrowserAutomationPolicy policy)
    {
        lock (_gate)
        {
            _screenshots.Add(shot);
            var keep = Math.Max(1, policy.ScreenshotRetention);
            if (_screenshots.Count > keep) _screenshots.RemoveRange(0, _screenshots.Count - keep);
        }
        Raise();
    }

    private void CloseIdleSessions(BrowserAutomationPolicy policy)
    {
        List<BrowserSessionId> idle;
        lock (_gate)
        {
            var cutoff = DateTimeOffset.UtcNow.AddSeconds(-Math.Max(30, policy.IdleSessionSeconds));
            idle = _sessions.Values.Where(s => s.Status != BrowserSessionStatus.Closed && s.LastActivityUtc < cutoff).Select(s => s.Id).ToList();
        }
        foreach (var id in idle) _ = CloseSessionAsync(id);
    }

    private void UpdateSession(BrowserSessionId id, BrowserSessionStatus status, string? url, string? title, BrowserAutomationError? error)
    {
        lock (_gate)
        {
            if (!_sessions.TryGetValue(id, out var e)) return;
            e.Status = status;
            if (url is not null) e.Url = url;
            if (title is not null) e.Title = title;
            e.Error = error;
            e.LastActivityUtc = DateTimeOffset.UtcNow;
        }
        Raise();
    }

    private void SetStatus(BrowserSessionId id, BrowserSessionStatus status)
    {
        lock (_gate) { if (_sessions.TryGetValue(id, out var e)) { e.Status = status; e.LastActivityUtc = DateTimeOffset.UtcNow; } }
        Raise();
    }

    private void Record(BrowserAutomationActionType type, string summary, bool success)
    {
        lock (_gate)
        {
            _actions.Add(new BrowserAutomationAction(type, summary, success));
            if (_actions.Count > MaxActions) _actions.RemoveRange(0, _actions.Count - MaxActions);
        }
        Raise();
    }

    private void Publish(IDomainEvent e) { try { _bus?.Publish(e); } catch {                                               } }

    private static string HostOf(string? url)
        => Uri.TryCreate(url, UriKind.Absolute, out var u) ? (u.Scheme == Uri.UriSchemeFile ? "(file)" : u.Host) : "(unknown)";

    private static string Hash(string s)
    {
        unchecked { uint h = 2166136261; foreach (var c in s ?? "") { h ^= c; h *= 16777619; } return h.ToString("x8"); }
    }

    private static CancellationTokenSource LinkedTimeout(CancellationToken ct, int timeoutMs)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Math.Max(2000, timeoutMs));
        return cts;
    }

    private static string Clip(string s) => s.Length <= 120 ? s : s[..120] + "…";

    private void Raise() { try { Changed?.Invoke(); } catch { } }

    private sealed class SessionEntry
    {
        public BrowserSessionId Id;
        public BrowserSessionStatus Status = BrowserSessionStatus.Created;
        public string? Url;
        public string? Title;
        public IBrowserDriver Driver = null!;
        public BrowserDriverKind DriverKind;
        public DateTimeOffset CreatedUtc = DateTimeOffset.UtcNow;
        public DateTimeOffset LastActivityUtc = DateTimeOffset.UtcNow;
        public BrowserAutomationError? Error;

        public BrowserAutomationSession ToSnapshot() => new()
        {
            Id = Id, Status = Status, Url = Url, Title = Title, DriverKind = DriverKind,
            CreatedUtc = CreatedUtc, LastActivityUtc = LastActivityUtc, Error = Error
        };
    }
}
