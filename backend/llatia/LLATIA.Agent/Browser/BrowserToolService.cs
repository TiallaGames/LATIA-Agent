
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLATIA.Agent.Approvals;
using LLATIA.Agent.ArtifactGraph;
using LLATIA.Agent.Engine;
using LLATIA.Agent.Events;
using LLATIA.Agent.Providers;
using LLATIA.Agent.Tools;
using LLATIA.Agent.Toolsets;

namespace LLATIA.Agent.Browser;

public sealed partial class BrowserToolService
{
    public const int MaximumSnapshotCharacters = 15_000;
    public const int MaximumStoredSnapshotCharacters = 2_000_000;
    public const int MaximumResultCharacters = 24_000;

    private readonly BrowserSupervisor _supervisor;
    private readonly IAgentEventBus _eventBus;
    private readonly BrowserNavigationPolicy _navigationPolicy;
    private readonly Func<bool> _isAvailable;
    private readonly Func<ToolAvailabilityContext, bool> _availabilityCheck;
    private readonly IApprovalPipeline? _approvals;
    private readonly IAuxiliaryClient _visionClient;
    private readonly string? _snapshotCacheDirectory;
    private readonly IArtifactVisualValidationService? _visualValidation;

    public BrowserToolService(
        BrowserSupervisor supervisor,
        IAgentEventBus eventBus,
        BrowserNavigationPolicy? navigationPolicy = null,
        Func<bool>? isAvailable = null,
        IApprovalPipeline? approvals = null,
        IAuxiliaryClient? visionClient = null,
        string? snapshotCacheDirectory = null,
        IArtifactVisualValidationService? visualValidation = null)
    {
        _supervisor = supervisor ?? throw new ArgumentNullException(nameof(supervisor));
        _eventBus = eventBus ?? throw new ArgumentNullException(nameof(eventBus));
        _navigationPolicy = navigationPolicy ?? new BrowserNavigationPolicy();
        _isAvailable = isAvailable
            ?? (() => BrowserSupervisor.FindInstalledBrowsers().Count > 0);
        _availabilityCheck = _ => _isAvailable();
        _approvals = approvals;
        _visionClient = visionClient ?? UnavailableAuxiliaryClient.Instance;
        _snapshotCacheDirectory = string.IsNullOrWhiteSpace(snapshotCacheDirectory)
            ? null
            : Path.GetFullPath(snapshotCacheDirectory);
        _visualValidation = visualValidation;
    }

    public void Register(ToolRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);

        registry.Register(new ToolEntry(
            "browser_navigate",
            "browser",
            NavigateSchema(),
            NavigateAsync,
            Check: _availabilityCheck,
            Description:
                "Navigate an isolated Chrome/Edge web page or Workspace HTML preview and return a compact accessibility snapshot. " +
                "Prefer web_search/web_extract for non-interactive content.",
            Emoji: "🌐",
            MaxResultSizeCharacters: MaximumResultCharacters));

        registry.Register(new ToolEntry(
            "browser_snapshot",
            "browser",
            SnapshotSchema(),
            SnapshotAsync,
            Check: _availabilityCheck,
            Description:
                "Refresh the current page's AI accessibility snapshot and element refs.",
            Emoji: "🧭",
            MaxResultSizeCharacters: MaximumResultCharacters));

        RegisterInteractions(registry);
        RegisterVision(registry);
        RegisterVisualValidation(registry);
    }

    private async ValueTask<ToolResult> NavigateAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        var supplied = String(call.Arguments, "url");
        if (!TryNormalizeUrl(supplied, out var target))
        {
            return Error(
                "Browser navigation requires a valid absolute HTTP(S) URL or Workspace file URL.",
                "browser_navigate",
                "invalid_url");
        }

        var navigationUrl = target!.AbsoluteUri;
        BrowserNavigationDecision initialDecision;
        if (target!.IsFile)
        {
            initialDecision = BrowserNavigationPolicy.EvaluateLocalFileUri(target);
            if (!initialDecision.Allowed)
            {
                return Error(
                    initialDecision.Message!,
                    "browser_navigate",
                    initialDecision.ErrorType!);
            }
            var localDecision = await _supervisor.PrepareLocalFileNavigationAsync(
                    context.SessionId,
                    target,
                    context.SandboxRoot,
                    context.ExecutionProfileId,
                    cancellationToken)
                .ConfigureAwait(false);
            if (!localDecision.Allowed)
            {
                return Error(
                    localDecision.Message!,
                    "browser_navigate",
                    localDecision.ErrorType!);
            }
            target = localDecision.Uri!;
            navigationUrl = localDecision.NavigationUrl!;
            initialDecision = BrowserNavigationDecision.Allow();
        }
        else
        {
            _supervisor.ClearLocalFileAccess(context.SessionId);
            initialDecision = await _navigationPolicy.EvaluateAsync(target, cancellationToken)
                .ConfigureAwait(false);
        }
        if (!initialDecision.Allowed)
        {
            await ProgressAsync(
                context.SessionId,
                call.Id,
                target!,
                "blocked",
                "Browser navigation blocked by safety policy.",
                cancellationToken).ConfigureAwait(false);
            return Error(
                initialDecision.Message!,
                "browser_navigate",
                initialDecision.ErrorType!);
        }

        await ProgressAsync(
            context.SessionId,
            call.Id,
            target!,
            "navigating",
            "Opening isolated Chrome/Edge page…",
            cancellationToken).ConfigureAwait(false);

        try
        {
            var outcome = await _supervisor.RunAsync(
                context.SessionId,
                async (page, token) =>
                {
                    var navigation = await page.NavigateAsync(navigationUrl, token).ConfigureAwait(false);
                    if (!Uri.TryCreate(navigation.Url, UriKind.Absolute, out var finalUri))
                    {
                        await ResetQuietlyAsync(page, token).ConfigureAwait(false);
                        return NavigationOutcome.Blocked(
                            "Browser returned an invalid redirect target.",
                            "invalid_redirect");
                    }

                    BrowserNavigationDecision redirectDecision;
                    if (finalUri.IsFile)
                    {
                        redirectDecision = BrowserNavigationPolicy.EvaluateLocalFileUri(finalUri);
                        if (redirectDecision.Allowed)
                        {
                            var localRedirect = await _supervisor.PrepareLocalFileNavigationAsync(
                                    context.SessionId,
                                    finalUri,
                                    context.SandboxRoot,
                                    context.ExecutionProfileId,
                                    token)
                                .ConfigureAwait(false);
                            redirectDecision = localRedirect.Allowed
                                ? BrowserNavigationDecision.Allow()
                                : BrowserNavigationDecision.Deny(
                                    localRedirect.ErrorType!,
                                    localRedirect.Message!);
                        }
                    }
                    else
                    {
                        redirectDecision = await _navigationPolicy
                            .EvaluateAsync(finalUri, token)
                            .ConfigureAwait(false);
                    }
                    if (!redirectDecision.Allowed)
                    {
                        await ResetQuietlyAsync(page, token).ConfigureAwait(false);
                        return NavigationOutcome.Blocked(
                            "Blocked: browser redirect landed on an unsafe destination.",
                            "unsafe_redirect");
                    }

                    await ProgressAsync(
                        context.SessionId,
                        call.Id,
                        target!,
                        "snapshotting",
                        "Capturing accessibility snapshot…",
                        token).ConfigureAwait(false);
                    BrowserPageSnapshot? snapshot = null;
                    try
                    {
                        snapshot = await page.SnapshotAsync(full: false, token)
                            .ConfigureAwait(false);
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        return NavigationOutcome.Success(
                            navigation,
                            snapshot: null,
                            "Page opened, but its accessibility snapshot was unavailable.");
                    }
                    return NavigationOutcome.Success(navigation, snapshot, snapshotError: null);
                },
                cancellationToken).ConfigureAwait(false);

            if (outcome.Error is not null)
            {
                await ProgressAsync(
                    context.SessionId,
                    call.Id,
                    target!,
                    "blocked",
                    "Browser redirect blocked by safety policy.",
                    cancellationToken).ConfigureAwait(false);
                return Error(outcome.Error, "browser_navigate", outcome.ErrorType!);
            }

            await ProgressAsync(
                context.SessionId,
                call.Id,
                target!,
                "complete",
                "Browser page ready.",
                cancellationToken).ConfigureAwait(false);
            return await NavigationResultAsync(outcome, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            await ProgressAsync(
                context.SessionId,
                call.Id,
                target!,
                "error",
                "Browser navigation failed.",
                cancellationToken).ConfigureAwait(false);
            return BrowserException(exception, "browser_navigate");
        }
    }

    private async ValueTask<ToolResult> SnapshotAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        var full = Boolean(call.Arguments, "full");
        await ProgressAsync(
            context.SessionId,
            call.Id,
            uri: null,
            "snapshotting",
            "Refreshing accessibility snapshot…",
            cancellationToken).ConfigureAwait(false);
        try
        {
            var outcome = await _supervisor.RunAsync(
                context.SessionId,
                async (page, token) =>
                {
                    var current = await CheckCurrentPageAsync(
                            context.SessionId,
                            page,
                            token)
                        .ConfigureAwait(false);
                    if (current.Error is not null)
                    {
                        return SnapshotOutcome.Blocked(
                            current.Error,
                            current.ErrorType!);
                    }
                    var currentSnapshot = await page.SnapshotAsync(full, token)
                        .ConfigureAwait(false);
                    return SnapshotOutcome.Success(currentSnapshot, current.Uri!);
                },
                cancellationToken).ConfigureAwait(false);
            if (outcome.Error is not null)
            {
                return Error(outcome.Error, "browser_snapshot", outcome.ErrorType!);
            }

            await ProgressAsync(
                context.SessionId,
                call.Id,
                outcome.CurrentUri,
                "complete",
                "Accessibility snapshot ready.",
                cancellationToken).ConfigureAwait(false);
            return await SnapshotResultAsync(
                outcome.Snapshot!,
                full,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            await ProgressAsync(
                context.SessionId,
                call.Id,
                uri: null,
                "error",
                "Browser snapshot failed.",
                cancellationToken).ConfigureAwait(false);
            return BrowserException(exception, "browser_snapshot");
        }
    }

    private async Task<ToolResult> NavigationResultAsync(
        NavigationOutcome outcome,
        CancellationToken cancellationToken)
    {
        var navigation = outcome.Navigation!;
        var payload = new JsonObject
        {
            ["success"] = true,
            ["url"] = SafeUrl(navigation.Url),
            ["title"] = Clip(BrowserOutputRedactor.Redact(navigation.Title), 500),
            ["status_code"] = navigation.StatusCode,
        };
        if (outcome.Snapshot is not null)
        {
            await AddSnapshotAsync(
                payload,
                outcome.Snapshot,
                full: false,
                cancellationToken).ConfigureAwait(false);
        }
        if (outcome.SnapshotError is not null)
        {
            payload["snapshot_error"] = outcome.SnapshotError;
        }
        return Success(payload, "browser_navigate");
    }

    private async Task<ToolResult> SnapshotResultAsync(
        BrowserPageSnapshot snapshot,
        bool full,
        CancellationToken cancellationToken)
    {
        var payload = new JsonObject
        {
            ["success"] = true,
            ["url"] = SafeUrl(snapshot.Url),
            ["title"] = Clip(BrowserOutputRedactor.Redact(snapshot.Title), 500),
        };
        await AddSnapshotAsync(payload, snapshot, full, cancellationToken).ConfigureAwait(false);
        return Success(payload, "browser_snapshot");
    }

    private async Task AddSnapshotAsync(
        JsonObject payload,
        BrowserPageSnapshot snapshot,
        bool full,
        CancellationToken cancellationToken)
    {
        var redacted = RedactSnapshot(snapshot.Tree);
        var projection = await TruncateSnapshotAsync(redacted, cancellationToken)
            .ConfigureAwait(false);
        payload["snapshot"] = projection.Text;
        payload["element_count"] = snapshot.ElementCount;
        payload["full"] = full;
        payload["truncated"] = projection.Truncated;
        if (projection.StoredPath is not null)
        {
            payload["snapshot_path"] = projection.StoredPath;
        }
        AddPendingDialogs(payload, snapshot.PendingDialogs ?? []);
    }

    private ValueTask<BrowserNavigationDecision> EvaluateCurrentPageAsync(
        string sessionId,
        Uri uri,
        CancellationToken cancellationToken) =>
        uri.IsFile
            ? _supervisor.ValidateLocalFileCurrentPageAsync(
                sessionId,
                uri,
                cancellationToken)
            : _navigationPolicy.EvaluateAsync(uri, cancellationToken);

    private static string RedactSnapshot(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        const int chunkCharacters = 16_384;
        if (value.Length <= chunkCharacters)
        {
            return BrowserOutputRedactor.Redact(value);
        }

        var redacted = new StringBuilder(value.Length);
        var start = 0;
        while (start < value.Length)
        {
            var candidate = Math.Min(start + chunkCharacters, value.Length);
            var end = candidate;
            if (candidate < value.Length)
            {
                var newline = value.LastIndexOf('\n', candidate - 1, candidate - start);
                if (newline >= start)
                {
                    end = newline + 1;
                }
                else
                {
                    newline = value.IndexOf('\n', candidate);
                    end = newline < 0 ? value.Length : newline + 1;
                }
            }
            redacted.Append(BrowserOutputRedactor.Redact(value[start..end]));
            start = end;
        }
        return redacted.ToString();
    }

    private async Task<SnapshotProjection> TruncateSnapshotAsync(
        string value,
        CancellationToken cancellationToken)
    {
        if (value.Length <= MaximumSnapshotCharacters)
        {
            return new SnapshotProjection(value, false, null);
        }

        var storedPath = await StoreFullSnapshotAsync(value, cancellationToken).ConfigureAwait(false);
        var lines = value.Split('\n');
        var kept = new List<string>();
        var characters = 0;
        var reserve = Math.Min(
            240 + (storedPath?.Length ?? 0),
            MaximumSnapshotCharacters / 2);
        foreach (var line in lines)
        {
            if (characters + line.Length + 1 > MaximumSnapshotCharacters - reserve)
            {
                break;
            }
            kept.Add(line);
            characters += line.Length + 1;
        }
        if (kept.Count == 0)
        {
            kept.Add(value[..(MaximumSnapshotCharacters - reserve)]);
        }
        var omitted = Math.Max(1, lines.Length - kept.Count);
        var note = storedPath is null
            ? $"[... {omitted} more accessibility-tree lines truncated; call browser_snapshot again after narrowing the page.]"
            : $"[... {omitted} more accessibility-tree lines truncated — full snapshot: " +
              $"read_file path=\"{storedPath}\" offset={kept.Count + 1} limit=200]";
        var suffix = "\n\n" + note;
        var visible = string.Join('\n', kept);
        if (visible.Length + suffix.Length > MaximumSnapshotCharacters)
        {
            visible = visible[..Math.Max(0, MaximumSnapshotCharacters - suffix.Length)];
        }
        return new SnapshotProjection(visible + suffix, true, storedPath);
    }

    private async Task<string?> StoreFullSnapshotAsync(
        string redactedSnapshot,
        CancellationToken cancellationToken)
    {
        if (_snapshotCacheDirectory is null)
        {
            return null;
        }

        try
        {
            var originalLength = redactedSnapshot.Length;
            var content = redactedSnapshot;
            if (originalLength > MaximumStoredSnapshotCharacters)
            {
                var capNote =
                    $"\n\n[... stored copy truncated at {MaximumStoredSnapshotCharacters:N0} " +
                    $"characters of {originalLength:N0} ...]";
                content = redactedSnapshot[..(MaximumStoredSnapshotCharacters - capNote.Length)]
                    + capNote;
            }
            var bytes = Encoding.UTF8.GetBytes(content);
            var digest = Convert.ToHexStringLower(SHA256.HashData(bytes))[..10];
            var path = Path.Combine(
                _snapshotCacheDirectory,
                $"browser-snapshot-{digest}.txt");
            await SymlinkSafeSpillWriter.WriteTextAsync(
                    _snapshotCacheDirectory,
                    path,
                    content,
                    cancellationToken)
                .ConfigureAwait(false);
            return path;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private async ValueTask ProgressAsync(
        string sessionId,
        string callId,
        Uri? uri,
        string stage,
        string status,
        CancellationToken cancellationToken)
    {
        var payload = new JsonObject
        {
            ["stage"] = stage,
            ["status"] = status,
            ["tool_call_id"] = callId,
        };
        if (uri is not null)
        {
            payload["origin"] = uri.GetLeftPart(UriPartial.Authority);
        }
        await _eventBus.PublishAsync(
            new AgentEvent(
                AgentEventType.BrowserProgress,
                sessionId,
                JsonSerializer.SerializeToElement(payload)),
            cancellationToken).ConfigureAwait(false);
    }

    private static ToolResult BrowserException(Exception exception, string action) =>
        exception switch
        {
            BrowserNotNavigatedException => Error(
                "Call browser_navigate before requesting a browser snapshot.",
                action,
                "not_navigated"),
            BrowserCapacityException => Error(
                "Browser session capacity is full; close another session or wait for idle cleanup.",
                action,
                "capacity"),
            BrowserUnavailableException => Error(
                "Chrome/Edge browser service is unavailable. Install a supported branded browser and retry.",
                action,
                "browser_unavailable"),
            BrowserDialogPendingException => Error(
                "A browser dialog is blocking the page. Inspect pending_dialogs and call browser_dialog first.",
                action,
                "dialog_pending"),
            BrowserDialogNotFoundException => Error(
                "No matching browser dialog is pending.",
                action,
                "dialog_not_found"),
            BrowserDialogAmbiguousException => Error(
                "More than one browser dialog is pending; pass dialog_id to choose one.",
                action,
                "dialog_ambiguous"),
            _ => Error(
                "Browser operation failed. The page may have closed, crashed, or exceeded its timeout.",
                action,
                "browser_operation"),
        };

    private static async ValueTask ResetQuietlyAsync(
        IBrowserPage page,
        CancellationToken cancellationToken)
    {
        try
        {
            await page.ResetAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
        }
    }

    private static bool TryNormalizeUrl(string? supplied, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(supplied))
        {
            return false;
        }
        var candidate = supplied.Trim();
        if (!candidate.Contains("://", StringComparison.Ordinal))
        {
            candidate = "https://" + candidate;
        }
        return Uri.TryCreate(candidate, UriKind.Absolute, out uri)
            && (uri.Scheme is "http" or "https" || uri.IsFile);
    }

    private static string? String(JsonObject source, string property)
    {
        if (source[property] is not JsonValue value)
        {
            return null;
        }
        return value.TryGetValue<string>(out var text) ? text : null;
    }

    private static bool Boolean(JsonObject source, string property)
    {
        if (source[property] is not JsonValue value)
        {
            return false;
        }
        if (value.TryGetValue<bool>(out var boolean))
        {
            return boolean;
        }
        return value.TryGetValue<string>(out var text)
            && bool.TryParse(text, out boolean)
            && boolean;
    }

    private static string SafeUrl(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            return string.Empty;
        }
        if (uri.IsFile
            && BrowserLocalFileAccessPolicy.TryParseFileUrl(uri, out var localUrl))
        {
            return BrowserNavigationPolicy.EvaluateLocalFileUri(uri).Allowed
                ? BrowserOutputRedactor.Redact(localUrl.FileUri.AbsoluteUri + localUrl.Query)
                : localUrl.FileUri.AbsoluteUri;
        }
        var builder = new UriBuilder(uri)
        {
            UserName = string.Empty,
            Password = string.Empty,
            Fragment = string.Empty,
        };
        return BrowserOutputRedactor.Redact(builder.Uri.AbsoluteUri);
    }

    private static string Clip(string value, int maximum) =>
        value.Length <= maximum ? value : value[..maximum] + "…";

    private static ToolResult Success(JsonObject payload, string action) =>
        new(payload.ToJsonString(), EventPayload: Event(action));

    private static ToolResult Error(string message, string action, string errorType) =>
        new(
            new JsonObject
            {
                ["success"] = false,
                ["error"] = BrowserOutputRedactor.Redact(message),
                ["error_type"] = errorType,
                ["tool"] = action,
            }.ToJsonString(),
            IsError: true,
            EventPayload: Event(action));

    private static JsonObject Event(string action) => new()
    {
        ["integration"] = "browser",
        ["action"] = action,
        ["untrusted_source"] = true,
    };

    private static JsonObject NavigateSchema() => new()
    {
        ["description"] =
            "Navigate to an HTTP(S) URL or an HTML file inside the current Workspace in an isolated " +
            "Chrome/Edge browser. Returns a compact AI accessibility snapshot with element refs. " +
            "Prefer web_search/web_extract for plain-text retrieval.",
        ["parameters"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["url"] = new JsonObject
                {
                    ["type"] = "string",
                    ["description"] =
                        "Absolute HTTP(S) URL, or file:/// URL for an .html/.htm file inside the current Workspace.",
                    ["maxLength"] = BrowserNavigationPolicy.MaximumUrlCharacters,
                },
            },
            ["required"] = new JsonArray("url"),
            ["additionalProperties"] = false,
        },
    };

    private static JsonObject SnapshotSchema() => new()
    {
        ["description"] =
            "Get the current page accessibility tree. full=false is depth-bounded; full=true captures " +
            "the complete tree before the 15000-character model limit. Truncated snapshots include " +
            "a redacted cache path for read_file paging.",
        ["parameters"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["full"] = new JsonObject
                {
                    ["type"] = "boolean",
                    ["default"] = false,
                },
            },
            ["required"] = new JsonArray(),
            ["additionalProperties"] = false,
        },
    };

    private sealed record NavigationOutcome(
        BrowserPageInfo? Navigation,
        BrowserPageSnapshot? Snapshot,
        string? SnapshotError,
        string? Error,
        string? ErrorType)
    {
        public static NavigationOutcome Success(
            BrowserPageInfo navigation,
            BrowserPageSnapshot? snapshot,
            string? snapshotError) =>
            new(navigation, snapshot, snapshotError, null, null);

        public static NavigationOutcome Blocked(string error, string errorType) =>
            new(null, null, null, error, errorType);
    }

    private sealed record SnapshotOutcome(
        BrowserPageSnapshot? Snapshot,
        Uri? CurrentUri,
        string? Error,
        string? ErrorType)
    {
        public static SnapshotOutcome Success(BrowserPageSnapshot snapshot, Uri currentUri) =>
            new(snapshot, currentUri, null, null);

        public static SnapshotOutcome Blocked(string error, string errorType) =>
            new(null, null, error, errorType);
    }

    private sealed record SnapshotProjection(
        string Text,
        bool Truncated,
        string? StoredPath);
}
