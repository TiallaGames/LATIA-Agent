using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LLATIA.Agent.Tools;

namespace LLATIA.Agent.Web;

public sealed class WebResultCache
{
    private const int MaximumSearchEntries = 128;
    private const int MaximumCachedSearchCharacters = 256_000;
    private const int MaximumExtractEntries = 500;
    private const int MaximumExtractCharacters = 2_000_000;
    private const int MaximumExtractEnvelopeBytes = 4_500_000;
    internal const int MaximumCacheExemptHostPatterns = 128;
    private const int MaximumHostPatternCharacters = 253;

    private static readonly int[] SearchLimitBuckets = [10, 20, 50, 100];
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly string? _cacheDirectory;
    private readonly bool _enabled;
    private readonly TimeSpan _timeToLive;
    private readonly string[] _cacheExemptHosts;
    private readonly object _searchGate = new();
    private readonly Dictionary<SearchKey, SearchEntry> _searchEntries = [];
    private readonly ConcurrentDictionary<
        SearchKey,
        Lazy<Task<WebSearchProviderResponse>>> _searchFlights = new();
    private int _extractWritesSincePrune;

    public WebResultCache(
        string? cacheDirectory,
        bool enabled = true,
        TimeSpan? timeToLive = null,
        IEnumerable<string>? cacheExemptHosts = null)
    {
        _cacheDirectory = string.IsNullOrWhiteSpace(cacheDirectory)
            ? null
            : Path.GetFullPath(cacheDirectory);
        _enabled = enabled;
        _timeToLive = TimeSpan.FromMinutes(Math.Clamp(
            (timeToLive ?? TimeSpan.FromMinutes(20)).TotalMinutes,
            1,
            1_440));
        _cacheExemptHosts = (cacheExemptHosts ?? [])
            .Select(pattern => TryNormalizeCacheExemptHostPattern(pattern, out var normalized)
                ? normalized
                : null)
            .Where(static pattern => pattern is not null)
            .Select(static pattern => pattern!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaximumCacheExemptHostPatterns)
            .ToArray();
    }

    public async Task<WebSearchProviderResponse> SearchAsync(
        WebSearchProvider provider,
        string query,
        int requestedLimit,
        CancellationToken cancellationToken)
    {
        if (!_enabled)
        {
            return await provider.SearchAsync(query, requestedLimit, cancellationToken)
                .ConfigureAwait(false);
        }

        var bucket = BucketLimit(requestedLimit);
        var key = new SearchKey(provider.Name, NormalizeQuery(query), bucket);
        if (TryGetSearch(key, out var cached))
        {
            return Slice(cached, requestedLimit);
        }

        var flight = _searchFlights.GetOrAdd(
            key,
            _ => new Lazy<Task<WebSearchProviderResponse>>(
                () => FetchAndStoreSearchAsync(
                    provider,
                    query,
                    bucket,
                    key,
                    cancellationToken),
                LazyThreadSafetyMode.ExecutionAndPublication));
        var task = flight.Value;
        _ = task.ContinueWith(
            _completedTask =>
            {
                if (_searchFlights.TryGetValue(key, out var current)
                    && ReferenceEquals(current, flight))
                {
                    _searchFlights.TryRemove(key, out _);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        var response = await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        return Slice(response, requestedLimit);
    }

    public async Task<WebExtractDocument?> TryGetExtractAsync(
        string provider,
        string requestUrl,
        CancellationToken cancellationToken)
    {
        if (!_enabled
            || _cacheDirectory is null
            || ShouldBypassExtractCache(requestUrl))
        {
            return null;
        }

        try
        {
            var path = ExtractPath(provider, requestUrl);
            var info = new FileInfo(path);
            info.Refresh();
            if (!info.Exists
                || info.Length <= 0
                || info.Length > MaximumExtractEnvelopeBytes
                || info.Attributes.HasFlag(FileAttributes.ReparsePoint)
                || info.LinkTarget is not null)
            {
                return null;
            }

            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                16 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var envelope = await JsonSerializer.DeserializeAsync<ExtractEnvelope>(
                    stream,
                    JsonOptions,
                    cancellationToken)
                .ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow;
            if (envelope is null
                || envelope.Version != 1
                || !string.Equals(envelope.Provider, provider, StringComparison.Ordinal)
                || !string.Equals(envelope.RequestUrl, requestUrl, StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(envelope.Content)
                || envelope.Content.Length > MaximumExtractCharacters
                || envelope.FetchedUtc > now.AddMinutes(5)
                || now - envelope.FetchedUtc >= _timeToLive)
            {
                return null;
            }

            return new WebExtractDocument(
                envelope.DocumentUrl,
                envelope.Title,
                envelope.Content,
                string.Empty,
                IsCached: true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or JsonException
                or ArgumentException)
        {
            return null;
        }
    }

    public async Task StoreExtractAsync(
        string provider,
        string requestUrl,
        WebExtractDocument document,
        CancellationToken cancellationToken)
    {
        if (!_enabled
            || _cacheDirectory is null
            || ShouldBypassExtractCache(requestUrl)
            || !string.IsNullOrWhiteSpace(document.Error))
        {
            return;
        }

        var content = string.IsNullOrEmpty(document.RawContent)
            ? document.Content ?? string.Empty
            : document.RawContent;
        if (string.IsNullOrWhiteSpace(content) || content.Length > MaximumExtractCharacters)
        {
            return;
        }

        try
        {
            var envelope = new ExtractEnvelope(
                1,
                provider,
                requestUrl,
                document.Url ?? requestUrl,
                document.Title ?? string.Empty,
                content,
                DateTimeOffset.UtcNow);
            var serialized = JsonSerializer.Serialize(envelope, JsonOptions);
            if (Encoding.UTF8.GetByteCount(serialized) > MaximumExtractEnvelopeBytes)
            {
                return;
            }

            await SymlinkSafeSpillWriter.WriteTextAsync(
                    _cacheDirectory,
                    ExtractPath(provider, requestUrl),
                    serialized,
                    cancellationToken)
                .ConfigureAwait(false);
            if (Interlocked.Increment(ref _extractWritesSincePrune) >= 32)
            {
                Interlocked.Exchange(ref _extractWritesSincePrune, 0);
                PruneExtractFiles();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
        }
    }

    private async Task<WebSearchProviderResponse> FetchAndStoreSearchAsync(
        WebSearchProvider provider,
        string query,
        int bucket,
        SearchKey key,
        CancellationToken cancellationToken)
    {
        var response = await provider.SearchAsync(query, bucket, cancellationToken)
            .ConfigureAwait(false);
        if (!response.Success)
        {
            return response;
        }

        var copy = CloneSearchResponse(response, bucket);
        var characters = copy.Results.Sum(item =>
            (item.Title?.Length ?? 0)
            + (item.Url?.Length ?? 0)
            + (item.Description?.Length ?? 0));
        if (characters <= MaximumCachedSearchCharacters)
        {
            lock (_searchGate)
            {
                var now = DateTimeOffset.UtcNow;
                SweepSearchEntries(now);
                if (_searchEntries.Count >= MaximumSearchEntries)
                {
                    var oldest = _searchEntries.MinBy(pair => pair.Value.StoredUtc);
                    _searchEntries.Remove(oldest.Key);
                }
                _searchEntries[key] = new SearchEntry(
                    now + _timeToLive,
                    now,
                    copy);
            }
        }
        return copy;
    }

    private bool TryGetSearch(SearchKey key, out WebSearchProviderResponse response)
    {
        lock (_searchGate)
        {
            var now = DateTimeOffset.UtcNow;
            if (_searchEntries.TryGetValue(key, out var entry))
            {
                if (entry.ExpiresUtc > now)
                {
                    response = CloneSearchResponse(entry.Response, key.Bucket) with
                    {
                        IsCached = true,
                    };
                    return true;
                }
                _searchEntries.Remove(key);
            }
        }

        response = WebSearchProviderResponse.Failure("cache miss");
        return false;
    }

    private void SweepSearchEntries(DateTimeOffset now)
    {
        foreach (var key in _searchEntries
                     .Where(pair => pair.Value.ExpiresUtc <= now)
                     .Select(pair => pair.Key)
                     .ToArray())
        {
            _searchEntries.Remove(key);
        }
    }

    private string ExtractPath(string provider, string requestUrl)
    {
        var digest = Convert.ToHexStringLower(SHA256.HashData(
            Encoding.UTF8.GetBytes($"{provider}\n{requestUrl}")))[..16];
        return Path.Combine(_cacheDirectory!, $"web-extract-{digest}.json");
    }

    private void PruneExtractFiles()
    {
        if (_cacheDirectory is null || !Directory.Exists(_cacheDirectory))
        {
            return;
        }

        try
        {
            var files = new DirectoryInfo(_cacheDirectory)
                .EnumerateFiles("web-extract-*.json", SearchOption.TopDirectoryOnly)
                .Where(file => !file.Attributes.HasFlag(FileAttributes.ReparsePoint)
                               && file.LinkTarget is null)
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .ToArray();
            foreach (var file in files.Skip(MaximumExtractEntries))
            {
                try
                {
                    file.Delete();
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
    }

    private static WebSearchProviderResponse Slice(
        WebSearchProviderResponse response,
        int requestedLimit)
    {
        if (!response.Success || response.Results.Count <= requestedLimit)
        {
            return CloneSearchResponse(response, requestedLimit);
        }
        return new WebSearchProviderResponse(
            true,
            response.Results.Take(requestedLimit).Select(Clone).ToArray(),
            IsCached: response.IsCached);
    }

    private static WebSearchProviderResponse CloneSearchResponse(
        WebSearchProviderResponse response,
        int maximumResults) => new(
        response.Success,
        response.Results.Take(maximumResults).Select(Clone).ToArray(),
        response.Error,
        response.IsCached);

    private static WebSearchResult Clone(WebSearchResult item) => new(
        item.Title,
        item.Url,
        item.Description,
        item.Position);

    private static string NormalizeQuery(string query) => string.Join(
        ' ',
        query.Trim().ToLowerInvariant().Split(
            (char[]?)null,
            StringSplitOptions.RemoveEmptyEntries));

    private static int BucketLimit(int limit) =>
        SearchLimitBuckets.FirstOrDefault(bucket => limit <= bucket, 100);

    private bool ShouldBypassExtractCache(string requestUrl)
    {
        if (!Uri.TryCreate(requestUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrWhiteSpace(uri.Host))
        {
            return true;
        }

        string host;
        try
        {
            host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        }
        catch (UriFormatException)
        {
            return true;
        }

        if (host.Length == 0 || IsLocalDevelopmentHost(host))
        {
            return true;
        }

        return _cacheExemptHosts.Any(pattern => HostMatchesPattern(host, pattern));
    }

    private static bool IsLocalDevelopmentHost(string host)
    {
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (IPAddress.TryParse(host, out var address))
        {
            return IsPrivateOrReserved(address);
        }

        return !host.Contains('.');
    }

    private static bool HostMatchesPattern(string host, string pattern)
    {
        if (IPAddress.TryParse(pattern, out _))
        {
            return string.Equals(host, pattern, StringComparison.OrdinalIgnoreCase);
        }

        return string.Equals(host, pattern, StringComparison.OrdinalIgnoreCase)
               || host.EndsWith($".{pattern}", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool TryNormalizeCacheExemptHostPattern(
        string? pattern,
        out string normalized)
    {
        normalized = string.Empty;
        var candidate = pattern?.Trim();
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        if (candidate.StartsWith("*.", StringComparison.Ordinal))
        {
            candidate = candidate[2..];
        }
        candidate = candidate.TrimEnd('.');
        if (candidate.Length == 0
            || candidate.Length > MaximumHostPatternCharacters
            || candidate.Contains('/')
            || candidate.Contains('\\')
            || candidate.Contains('@')
            || candidate.Any(char.IsWhiteSpace))
        {
            return false;
        }

        if (IPAddress.TryParse(candidate, out var address))
        {
            normalized = address.IsIPv4MappedToIPv6
                ? address.MapToIPv4().ToString()
                : address.ToString().ToLowerInvariant();
            return true;
        }

        if (candidate.Contains(':') || Uri.CheckHostName(candidate) == UriHostNameType.Unknown)
        {
            return false;
        }

        try
        {
            normalized = new UriBuilder(Uri.UriSchemeHttps, candidate)
                .Uri.IdnHost.TrimEnd('.').ToLowerInvariant();
            return normalized.Length is > 0 and <= MaximumHostPatternCharacters;
        }
        catch (UriFormatException)
        {
            normalized = string.Empty;
            return false;
        }
    }

    private static bool IsPrivateOrReserved(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }
        if (IPAddress.IsLoopback(address))
        {
            return true;
        }
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var octets = address.GetAddressBytes();
            return octets[0] == 0
                   || octets[0] == 10
                   || octets[0] == 127
                   || (octets[0] == 100 && octets[1] is >= 64 and <= 127)
                   || (octets[0] == 169 && octets[1] == 254)
                   || (octets[0] == 172 && octets[1] is >= 16 and <= 31)
                   || (octets[0] == 192 && octets[1] == 0 && octets[2] is 0 or 2)
                   || (octets[0] == 192 && octets[1] == 168)
                   || (octets[0] == 198 && octets[1] is 18 or 19)
                   || (octets[0] == 198 && octets[1] == 51 && octets[2] == 100)
                   || (octets[0] == 203 && octets[1] == 0 && octets[2] == 113)
                   || octets[0] >= 224;
        }

        if (address.Equals(IPAddress.IPv6Any)
            || address.Equals(IPAddress.IPv6None)
            || address.IsIPv6LinkLocal
            || address.IsIPv6SiteLocal
            || address.IsIPv6Multicast)
        {
            return true;
        }

        var bytes = address.GetAddressBytes();
        return (bytes[0] & 0xFE) == 0xFC
               || (bytes[0] == 0x20 && bytes[1] == 0x01
                   && bytes[2] == 0x0D && bytes[3] == 0xB8);
    }

    private readonly record struct SearchKey(string Provider, string Query, int Bucket);

    private sealed record SearchEntry(
        DateTimeOffset ExpiresUtc,
        DateTimeOffset StoredUtc,
        WebSearchProviderResponse Response);

    private sealed record ExtractEnvelope(
        int Version,
        string Provider,
        string RequestUrl,
        string DocumentUrl,
        string Title,
        string Content,
        DateTimeOffset FetchedUtc);
}
