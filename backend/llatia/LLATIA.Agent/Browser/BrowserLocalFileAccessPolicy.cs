using System.Collections.Concurrent;
using LLATIA.Agent.Sandbox;
using LLATIA.Agent.SafetyTwin;

namespace LLATIA.Agent.Browser;

internal sealed record BrowserLocalFileNavigationDecision(
    bool Allowed,
    Uri? Uri,
    string? NavigationUrl,
    string? ErrorType,
    string? Message)
{
    public static BrowserLocalFileNavigationDecision Allow(Uri uri, string navigationUrl) =>
        new(true, uri, navigationUrl, null, null);

    public static BrowserLocalFileNavigationDecision Deny(string errorType, string message) =>
        new(false, null, null, errorType, message);
}

internal sealed record BrowserLocalFileUrl(
    Uri FileUri,
    string Query,
    string Fragment);

internal sealed record BrowserLocalFileResponse(
    byte[] Body,
    string ContentType);

internal sealed class BrowserLocalFileAccessPolicy
{
    public const long MaximumFileBytes = 32L * 1024 * 1024;

    private static readonly HashSet<string> HtmlExtensions = new(
        [".html", ".htm"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> PreviewResourceExtensions = new(
        [
            ".html", ".htm", ".css", ".js", ".mjs", ".json", ".map", ".svg",
            ".png", ".jpg", ".jpeg", ".gif", ".webp", ".ico", ".woff", ".woff2",
            ".ttf", ".otf", ".wasm", ".txt",
        ],
        StringComparer.OrdinalIgnoreCase);

    private readonly IExecutionBroker? _executionBroker;
    private readonly ConcurrentDictionary<string, Registration> _registrations =
        new(StringComparer.Ordinal);

    public BrowserLocalFileAccessPolicy(IExecutionBroker? executionBroker)
    {
        _executionBroker = executionBroker;
    }

    public async ValueTask<BrowserLocalFileNavigationDecision> PrepareNavigationAsync(
        string sessionId,
        Uri supplied,
        string sandboxRoot,
        string executionProfileId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(supplied);
        if (_executionBroker is null)
        {
            return BrowserLocalFileNavigationDecision.Deny(
                "local_preview_unavailable",
                "Local browser preview is unavailable in this runtime.");
        }
        if (!supplied.IsFile)
        {
            return BrowserLocalFileNavigationDecision.Deny(
                "invalid_url",
                "Local browser preview requires an absolute file URL.");
        }
        if (!TryParseFileUrl(supplied, out var localUrl))
        {
            return BrowserLocalFileNavigationDecision.Deny(
                "invalid_url",
                "Local browser preview requires a valid absolute file URL.");
        }

        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sandboxRoot));
            var resolved = _executionBroker.NormalizeAndAuthorizePath(
                root,
                executionProfileId,
                localUrl.FileUri.LocalPath,
                ExecutionPathAccess.Read);
            if (!HtmlExtensions.Contains(Path.GetExtension(resolved)))
            {
                return BrowserLocalFileNavigationDecision.Deny(
                    "unsupported_local_preview",
                    "Local browser navigation accepts only .html or .htm entry files.");
            }

            await using (var lease = _executionBroker.AcquireLease(
                             root,
                             executionProfileId,
                             TimeSpan.FromMinutes(2)))
            await using (var file = SafePathOperationGuard.OpenExistingFile(lease, resolved))
            {
                if (file.Length > MaximumFileBytes)
                {
                    return BrowserLocalFileNavigationDecision.Deny(
                        "local_file_too_large",
                        $"Local preview files cannot exceed {MaximumFileBytes / (1024 * 1024)} MiB.");
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            _registrations[sessionId] = new Registration(
                root,
                executionProfileId);
            return BrowserLocalFileNavigationDecision.Allow(
                new Uri(resolved),
                BuildNavigationUrl(resolved, localUrl));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is ArgumentException
                or IOException
                or UnauthorizedAccessException
                or InvalidOperationException
                or NotSupportedException)
        {
            return BrowserLocalFileNavigationDecision.Deny(
                exception is FileNotFoundException or DirectoryNotFoundException
                    ? "local_file_not_found"
                    : "local_file_denied",
                exception is FileNotFoundException or DirectoryNotFoundException
                    ? "The local preview file was not found."
                    : "The local preview file is outside the authorized Workspace or failed its file safety checks.");
        }
    }

    public async ValueTask<BrowserLocalFileResponse?> ReadAsync(
        string sessionId,
        Uri uri,
        CancellationToken cancellationToken)
    {
        if (_executionBroker is null
            || !uri.IsFile
            || !_registrations.TryGetValue(sessionId, out var registration))
        {
            return null;
        }

        try
        {
            if (!TryParseFileUrl(uri, out var localUrl))
            {
                return null;
            }
            var resolved = NormalizeRegisteredPath(registration, localUrl.FileUri.LocalPath);
            if (!PreviewResourceExtensions.Contains(Path.GetExtension(resolved)))
            {
                return null;
            }
            await using var lease = _executionBroker.AcquireLease(
                registration.SandboxRoot,
                registration.ExecutionProfileId,
                TimeSpan.FromMinutes(2));
            await using var file = SafePathOperationGuard.OpenExistingFile(lease, resolved);
            if (file.Length is < 0 or > MaximumFileBytes || file.Length > int.MaxValue)
            {
                return null;
            }

            var body = new byte[checked((int)file.Length)];
            file.Stream.Position = 0;
            await file.Stream.ReadExactlyAsync(body, cancellationToken).ConfigureAwait(false);
            return new BrowserLocalFileResponse(body, ContentType(resolved));
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception exception) when (
            exception is ArgumentException
                or IOException
                or UnauthorizedAccessException
                or InvalidOperationException
                or NotSupportedException)
        {
            return null;
        }
    }

    public async ValueTask<BrowserNavigationDecision> ValidateCurrentPageAsync(
        string sessionId,
        Uri uri,
        CancellationToken cancellationToken)
    {
        if (_executionBroker is null
            || !uri.IsFile
            || !_registrations.TryGetValue(sessionId, out var registration))
        {
            return BrowserNavigationDecision.Deny(
                "local_file_denied",
                "The current local page is not an authorized Workspace preview.");
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryParseFileUrl(uri, out var localUrl))
            {
                return BrowserNavigationDecision.Deny(
                    "invalid_url",
                    "The current local browser page has an invalid file URL.");
            }
            var resolved = NormalizeRegisteredPath(registration, localUrl.FileUri.LocalPath);
            if (!HtmlExtensions.Contains(Path.GetExtension(resolved)))
            {
                return BrowserNavigationDecision.Deny(
                    "unsupported_local_preview",
                    "The current local browser page is not an HTML Workspace preview.");
            }

            await using var lease = _executionBroker.AcquireLease(
                registration.SandboxRoot,
                registration.ExecutionProfileId,
                TimeSpan.FromMinutes(2));
            await using var file = SafePathOperationGuard.OpenExistingFile(lease, resolved);
            if (file.Length > MaximumFileBytes)
            {
                return BrowserNavigationDecision.Deny(
                    "local_file_too_large",
                    $"Local preview files cannot exceed {MaximumFileBytes / (1024 * 1024)} MiB.");
            }

            return BrowserNavigationDecision.Allow();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is ArgumentException
                or IOException
                or UnauthorizedAccessException
                or InvalidOperationException
                or NotSupportedException)
        {
            return BrowserNavigationDecision.Deny(
                exception is FileNotFoundException or DirectoryNotFoundException
                    ? "local_file_not_found"
                    : "local_file_denied",
                exception is FileNotFoundException or DirectoryNotFoundException
                    ? "The current local preview file was not found."
                    : "The current local page is outside the authorized Workspace or failed its file safety checks.");
        }
    }

    public void Clear(string sessionId) => _registrations.TryRemove(sessionId, out _);

    public void ClearAll() => _registrations.Clear();

    private string NormalizeRegisteredPath(Registration registration, string path)
    {
        using var _ = SafetyTwinRuntime.Suppress();
        return _executionBroker!.NormalizeAndAuthorizePath(
            registration.SandboxRoot,
            registration.ExecutionProfileId,
            path,
            ExecutionPathAccess.Read);
    }

    private static string ContentType(string path) =>
        Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".html" or ".htm" => "text/html; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".js" or ".mjs" => "text/javascript; charset=utf-8",
            ".json" or ".map" => "application/json; charset=utf-8",
            ".svg" => "image/svg+xml",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".ico" => "image/x-icon",
            ".woff" => "font/woff",
            ".woff2" => "font/woff2",
            ".ttf" => "font/ttf",
            ".otf" => "font/otf",
            ".wasm" => "application/wasm",
            ".txt" => "text/plain; charset=utf-8",
            _ => "application/octet-stream",
        };

    internal static bool TryParseFileUrl(Uri supplied, out BrowserLocalFileUrl localUrl)
    {
        localUrl = default!;
        if (!supplied.IsAbsoluteUri || !supplied.IsFile)
        {
            return false;
        }

        var original = supplied.OriginalString.Trim();
        if (original.Length == 0)
        {
            return false;
        }
        var fragmentStart = original.IndexOf('#');
        var beforeFragment = fragmentStart < 0 ? original : original[..fragmentStart];
        var queryStart = beforeFragment.IndexOf('?');
        var filePart = queryStart < 0 ? beforeFragment : beforeFragment[..queryStart];
        var query = queryStart < 0 ? string.Empty : beforeFragment[queryStart..];
        var fragment = fragmentStart < 0 ? string.Empty : original[fragmentStart..];
        if (!Uri.TryCreate(filePart, UriKind.Absolute, out var fileUri)
            || !fileUri.IsFile
            || !string.IsNullOrEmpty(fileUri.UserInfo))
        {
            return false;
        }

        localUrl = new BrowserLocalFileUrl(
            fileUri,
            query,
            fragment);
        return true;
    }

    private static string BuildNavigationUrl(string resolvedPath, BrowserLocalFileUrl supplied) =>
        new Uri(resolvedPath).AbsoluteUri + supplied.Query + supplied.Fragment;

    private sealed record Registration(
        string SandboxRoot,
        string ExecutionProfileId);
}
