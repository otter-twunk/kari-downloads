using System.Collections.Concurrent;
using KariDownloads.Shared;
using KariDownloads.Shared.Access;

namespace BatchDownloader;

public sealed record CachedThumbnail(
    byte[] Bytes,
    string ContentType,
    DateTimeOffset FetchedAt);

public sealed class ThumbnailProxyService : IDisposable
{
    private const int MaxThumbnailBytes = 5 * 1024 * 1024; // 5 MiB per thumbnail
    private const long MaxCacheTotalBytes = 40 * 1024 * 1024; // 40 MiB cache cap
    private const int MaxCacheEntries = 200;
    private const int MaxRedirects = 5;
    private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(6);
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(10);

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly SemaphoreSlim _cacheLock = new(1, 1);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _inFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CachedThumbnail> _cache = new(StringComparer.OrdinalIgnoreCase);
    private long _totalCachedBytes;

    public ThumbnailProxyService()
    {
        _http = UrlPolicy.CreateSafeHttpClientCore();
        _http.Timeout = FetchTimeout;
        _ownsHttp = true;
    }

    internal ThumbnailProxyService(HttpMessageHandler handler)
    {
        _http = new HttpClient(handler, disposeHandler: true) { Timeout = FetchTimeout };
        _ownsHttp = true;
    }

    public void Dispose()
    {
        if (_ownsHttp)
            _http.Dispose();
        _cacheLock.Dispose();
    }

    public async Task<CachedThumbnail?> GetOrFetchAsync(string? thumbnailUrl, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(thumbnailUrl) ||
            !Uri.TryCreate(thumbnailUrl.Trim(), UriKind.Absolute, out var initialUri) ||
            LinkMetadataFetcher.IsBlockedHostOrIp(initialUri))
        {
            return null;
        }

        var cacheKey = initialUri.AbsoluteUri;

        var cached = await TryGetCachedAsync(cacheKey);
        if (cached != null)
            return cached;

        var gate = _inFlight.GetOrAdd(cacheKey, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            cached = await TryGetCachedAsync(cacheKey);
            if (cached != null)
                return cached;

            var fetched = await FetchRemoteAsync(initialUri, ct);
            if (fetched != null)
                await PutCacheAsync(cacheKey, fetched);
            return fetched;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<CachedThumbnail?> TryGetCachedAsync(string key)
    {
        await _cacheLock.WaitAsync(CancellationToken.None);
        try
        {
            if (_cache.TryGetValue(key, out var item))
            {
                if (DateTimeOffset.UtcNow - item.FetchedAt <= CacheTtl)
                    return item;
                _cache.Remove(key);
                _totalCachedBytes = Math.Max(0, _totalCachedBytes - item.Bytes.Length);
            }
            return null;
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    private async Task PutCacheAsync(string key, CachedThumbnail entry)
    {
        await _cacheLock.WaitAsync(CancellationToken.None);
        try
        {
            if (_cache.TryGetValue(key, out var old))
            {
                _totalCachedBytes = Math.Max(0, _totalCachedBytes - old.Bytes.Length);
                _cache.Remove(key);
            }

            // Evict oldest entries if over count or byte budget
            while (_cache.Count >= MaxCacheEntries || _totalCachedBytes + entry.Bytes.Length > MaxCacheTotalBytes)
            {
                var oldestKey = _cache.OrderBy(kv => kv.Value.FetchedAt).Select(kv => kv.Key).FirstOrDefault();
                if (oldestKey == null) break;
                _totalCachedBytes = Math.Max(0, _totalCachedBytes - _cache[oldestKey].Bytes.Length);
                _cache.Remove(oldestKey);
            }

            _cache[key] = entry;
            _totalCachedBytes += entry.Bytes.Length;
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    private async Task<CachedThumbnail?> FetchRemoteAsync(Uri startUri, CancellationToken ct)
    {
        var currentUri = startUri;
        try
        {
            for (var hop = 0; hop <= MaxRedirects; hop++)
            {
                if (LinkMetadataFetcher.IsBlockedHostOrIp(currentUri))
                    return null;

                using var req = new HttpRequestMessage(HttpMethod.Get, currentUri);
                req.Headers.UserAgent.ParseAdd(DownloaderUtilities.DefaultUserAgent);
                req.Headers.Accept.ParseAdd("image/avif,image/webp,image/png,image/jpeg,image/*;q=0.8");

                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                if (UrlPolicy.IsRedirect(resp.StatusCode))
                {
                    if (hop == MaxRedirects)
                        return null;
                    var nextUri = UrlPolicy.RedirectTarget(currentUri, resp);
                    if (LinkMetadataFetcher.IsBlockedHostOrIp(nextUri))
                        return null;
                    currentUri = nextUri;
                    continue;
                }

                var finalUri = resp.RequestMessage?.RequestUri ?? currentUri;
                if (LinkMetadataFetcher.IsBlockedHostOrIp(finalUri))
                    return null;

                if (!resp.IsSuccessStatusCode)
                    return null;

                var mediaType = resp.Content.Headers.ContentType?.MediaType;
                if (string.IsNullOrWhiteSpace(mediaType) ||
                    !mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                if (resp.Content.Headers.ContentLength is > MaxThumbnailBytes)
                    return null;

                await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                using var ms = new MemoryStream();
                var buffer = new byte[16384];
                int read;
                while ((read = await stream.ReadAsync(buffer, ct)) > 0)
                {
                    if (ms.Length + read > MaxThumbnailBytes)
                        return null;
                    ms.Write(buffer, 0, read);
                }

                if (ms.Length == 0)
                    return null;

                return new CachedThumbnail(ms.ToArray(), mediaType, DateTimeOffset.UtcNow);
            }

            return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }
}
