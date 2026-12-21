using System.Net;
using System.Net.Http.Headers;
using LLATIA.Agent.Web;

namespace LLATIA.Agent.Kanban;

public interface IKanbanAttachmentDownloader
{
    Task<KanbanAttachmentRecord> AttachAsync(
        string? board,
        string taskId,
        Uri source,
        string? filename = null,
        string? uploadedBy = null,
        CancellationToken cancellationToken = default);
}

public sealed class KanbanAttachmentDownloader : IKanbanAttachmentDownloader, IDisposable
{
    public const int MaximumRedirects = 5;
    public static readonly TimeSpan DownloadTimeout = TimeSpan.FromSeconds(60);

    private readonly IKanbanService _kanban;
    private readonly Func<Uri, CancellationToken, ValueTask<bool>> _safetyCheck;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private bool _disposed;

    public KanbanAttachmentDownloader(
        IKanbanService kanban,
        WebUrlSafetyPolicy? safetyPolicy = null,
        HttpMessageHandler? handler = null,
        HttpClient? httpClient = null)
        : this(
            kanban,
            (safetyPolicy ?? new WebUrlSafetyPolicy()).IsSafeAsync,
            handler,
            httpClient)
    {
    }

    internal KanbanAttachmentDownloader(
        IKanbanService kanban,
        Func<Uri, CancellationToken, ValueTask<bool>> safetyCheck,
        HttpMessageHandler? handler = null,
        HttpClient? httpClient = null)
    {
        _kanban = kanban ?? throw new ArgumentNullException(nameof(kanban));
        _safetyCheck = safetyCheck ?? throw new ArgumentNullException(nameof(safetyCheck));
        if (handler is not null && httpClient is not null)
        {
            throw new ArgumentException("Specify either an HTTP handler or a brokered client, not both.");
        }
        _ownsHttpClient = httpClient is null;
        _httpClient = httpClient ?? new HttpClient(handler ?? CreateHandler(), disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    public async Task<KanbanAttachmentRecord> AttachAsync(
        string? board,
        string taskId,
        Uri source,
        string? filename = null,
        string? uploadedBy = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(source);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(DownloadTimeout);
        var current = source;
        for (var redirects = 0; ; redirects++)
        {
            if (!await _safetyCheck(current, timeout.Token).ConfigureAwait(false))
            {
                throw new InvalidOperationException(
                    "Attachment URL was rejected by the network safety policy.");
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
            using var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeout.Token).ConfigureAwait(false);
            if (IsRedirect(response.StatusCode))
            {
                if (redirects >= MaximumRedirects || response.Headers.Location is null)
                {
                    throw new HttpRequestException(
                        $"Attachment download exceeded {MaximumRedirects} redirects.");
                }

                current = response.Headers.Location.IsAbsoluteUri
                    ? response.Headers.Location
                    : new Uri(current, response.Headers.Location);
                continue;
            }

            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is > KanbanConstants.AttachmentMaximumBytes)
            {
                throw new KanbanAttachmentTooLargeException(
                    KanbanConstants.AttachmentMaximumBytes);
            }

            var safeFilename = string.IsNullOrWhiteSpace(filename)
                ? FilenameFromResponse(response.Content.Headers, current)
                : filename.Trim();
            await using var content = await response.Content.ReadAsStreamAsync(timeout.Token)
                .ConfigureAwait(false);
            return await _kanban.AddAttachmentAsync(
                board,
                taskId,
                safeFilename,
                content,
                response.Content.Headers.ContentType?.MediaType,
                uploadedBy,
                timeout.Token).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    private static SocketsHttpHandler CreateHandler()
        => new()
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(15),
        };

    private static bool IsRedirect(HttpStatusCode status)
        => status is HttpStatusCode.Moved
            or HttpStatusCode.Redirect
            or HttpStatusCode.RedirectMethod
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static string FilenameFromResponse(HttpContentHeaders headers, Uri source)
    {
        var header = headers.ContentDisposition?.FileNameStar
            ?? headers.ContentDisposition?.FileName;
        if (!string.IsNullOrWhiteSpace(header))
        {
            return header.Trim().Trim('"');
        }

        var candidate = Uri.UnescapeDataString(Path.GetFileName(source.AbsolutePath));
        return string.IsNullOrWhiteSpace(candidate) ? "attachment" : candidate;
    }
}
