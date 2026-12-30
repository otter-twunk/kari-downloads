using System.Net;
using KariDownloads.Shared.Access;

namespace KariDownloads.Shared;

/// <summary>
/// Paces requests to a site that rate-limits, and stops sending them once the site says to back off.
/// Requests to one host run one at a time, at least <c>minInterval</c> apart, shared across all
/// <c>kari-downloads</c> extensions via <see cref="KariDownloadsBridge"/>. A 429, or a firewall
/// challenge or block (a Sucuri 307 or 403/503 page, a Cloudflare cf-mitigated response, or
/// justthegays.tv's "looks automated" 403 page), blocks the host until its Retry-After expires
/// (20 minutes when none is given); requests in that window fail at once without touching the network,
/// because every refused request restarts the firewall's timer. Challenges are never answered.
/// </summary>
internal static class SiteRequestGate
{
    public static readonly TimeSpan DefaultBlock = TimeSpan.FromMinutes(20);

    // Replaceable in tests.
    internal static Func<DateTimeOffset> Clock = () => DateTimeOffset.UtcNow;
    internal static Func<TimeSpan, CancellationToken, Task> Delay = Task.Delay;

    public static async Task<string> FetchHtmlAsync(
        HttpClient client,
        string url,
        TimeSpan minInterval,
        CancellationToken ct,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        var uri = new Uri(url);
        var host = HostKey(uri);
        var minIntervalMs = (long)Math.Max(0, minInterval.TotalMilliseconds);

        // Resolve exact-URI scoped session (if any) without overriding explicit caller headers.
        var session = await KariDownloadsBridge.GetSessionHeadersForUriAsync(uri, AccessOperation.Page, ct);
        var effectiveUa = !string.IsNullOrWhiteSpace(session?.UserAgent)
            ? session.UserAgent!
            : (headers != null && headers.TryGetValue("User-Agent", out var suppliedUa) ? suppliedUa : DownloaderUtilities.DefaultUserAgent);
        var acceptLang = headers != null && headers.TryGetValue("Accept-Language", out var suppliedLang)
            ? suppliedLang
            : "en-US,en;q=0.9";
        var cacheKey = CacheIdentity.DocumentKey(uri, AccessOwner.DefaultDesktopScope, session, effectiveUa, acceptLang, "v2");

        // Check short-lived HTML cache first so post-import scrapers reuse downloader HTML with 0 extra hits.
        var cachedHtml = await KariDownloadsBridge.TryGetCachedHtmlAsync(cacheKey, Clock(), ct);
        if (!string.IsNullOrEmpty(cachedHtml))
            return cachedHtml;

        var acquire = await KariDownloadsBridge.AcquireHostGateAsync(host, minIntervalMs, Clock(), ct);
        if (!acquire.Allowed)
            ThrowBlocked(host, acquire.BlockedUntil ?? Clock() + DefaultBlock, acquire.BlockReason);

        DateTimeOffset? blockedUntil = null;
        string? blockReason = null;
        var isRateLimit = false;

        try
        {
            if (acquire.WaitMs > 0)
                await Delay(TimeSpan.FromMilliseconds(acquire.WaitMs), ct);

            // Re-check cache after waiting on the host lock.
            cachedHtml = await KariDownloadsBridge.TryGetCachedHtmlAsync(cacheKey, Clock(), ct);
            if (!string.IsNullOrEmpty(cachedHtml))
                return cachedHtml;

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            EffectiveHeaders.Apply(request, headers, session, DownloaderUtilities.DefaultUserAgent);

            using var response = await client.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);

            if (IsBackOffResponse(response, body, out var reason, out var barrierKind))
            {
                var retryDelta = RetryAfter(response);
                blockedUntil = Clock() + retryDelta;
                blockReason = reason;
                isRateLimit = barrierKind == SiteBarrierKind.RateLimited;
                await KariDownloadsBridge.ReportBarrierAsync(url, barrierKind, reason, blockedUntil, ct);
                ThrowBlocked(host, blockedUntil.Value, blockReason, barrierKind);
            }

            response.EnsureSuccessStatusCode();
            await KariDownloadsBridge.StoreCachedHtmlAsync(cacheKey, body, Clock(), ct);
            return body;
        }
        finally
        {
            await KariDownloadsBridge.ReleaseHostGateAsync(
                host,
                acquire.LeaseId,
                minIntervalMs,
                Clock(),
                blockedUntil,
                blockReason,
                CancellationToken.None,
                isRateLimit);
        }
    }

    public static async Task<(HttpStatusCode StatusCode, string Body)> PostJsonAsync(
        HttpClient client,
        string url,
        string jsonPayload,
        TimeSpan minInterval,
        CancellationToken ct,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        var uri = new Uri(url);
        var host = HostKey(uri);
        var minIntervalMs = (long)Math.Max(0, minInterval.TotalMilliseconds);

        var session = await KariDownloadsBridge.GetSessionHeadersForUriAsync(uri, AccessOperation.Page, ct);
        var acquire = await KariDownloadsBridge.AcquireHostGateAsync(host, minIntervalMs, Clock(), ct);
        if (!acquire.Allowed)
            ThrowBlocked(host, acquire.BlockedUntil ?? Clock() + DefaultBlock, acquire.BlockReason);

        DateTimeOffset? blockedUntil = null;
        string? blockReason = null;
        var isRateLimit = false;

        try
        {
            if (acquire.WaitMs > 0)
                await Delay(TimeSpan.FromMilliseconds(acquire.WaitMs), ct);

            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(jsonPayload, System.Text.Encoding.UTF8, "application/json")
            };
            EffectiveHeaders.Apply(request, headers, session, DownloaderUtilities.DefaultUserAgent);

            using var response = await client.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);

            if (IsBackOffResponse(response, body, out var reason, out var barrierKind))
            {
                var retryDelta = RetryAfter(response);
                blockedUntil = Clock() + retryDelta;
                blockReason = reason;
                isRateLimit = barrierKind == SiteBarrierKind.RateLimited;
                await KariDownloadsBridge.ReportBarrierAsync(url, barrierKind, reason, blockedUntil, ct);
                ThrowBlocked(host, blockedUntil.Value, blockReason, barrierKind);
            }

            return (response.StatusCode, body);
        }
        finally
        {
            await KariDownloadsBridge.ReleaseHostGateAsync(
                host,
                acquire.LeaseId,
                minIntervalMs,
                Clock(),
                blockedUntil,
                blockReason,
                CancellationToken.None,
                isRateLimit);
        }
    }

    /// <summary>True while the host is blocked; lets callers skip optional requests.</summary>
    public static bool IsBlocked(string url)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && KariDownloadsBridge.IsHostGateBlockedAsync(HostKey(uri), Clock(), CancellationToken.None)
                .GetAwaiter().GetResult();
    }

    internal static void ResetForTests()
    {
        KariDownloadsBridge.ResetRemoteForTestsAsync().GetAwaiter().GetResult();
    }

    private static IReadOnlyDictionary<string, string>? MergeSessionHeaders(
        IReadOnlyDictionary<string, string>? headers,
        BridgedSiteSession? session)
    {
        if (session == null)
            return headers;

        var merged = headers != null
            ? new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(session.CookieHeader) && !merged.ContainsKey("Cookie"))
            merged["Cookie"] = session.CookieHeader;

        if (!string.IsNullOrWhiteSpace(session.UserAgent) && !merged.ContainsKey("User-Agent"))
            merged["User-Agent"] = session.UserAgent;

        return merged;
    }

    private static bool HasHeader(IReadOnlyDictionary<string, string>? headers, string name)
        => headers != null && headers.ContainsKey(name);

    private static string BuildCacheKey(string url, IReadOnlyDictionary<string, string>? headers)
        => $"{KariDownloadsBridge.StripFragment(url.Trim())}|{KariDownloadsBridge.ComputeCookieHash(headers)}";

    private static void ThrowBlocked(
        string host,
        DateTimeOffset until,
        string? reason,
        SiteBarrierKind barrierKind = SiteBarrierKind.RateLimited)
    {
        var minutes = Math.Max(1, (int)Math.Ceiling((until - Clock()).TotalMinutes));
        var msg = $"{host} is rate-limiting requests ({reason}). Requests to it are paused for about " +
            $"{minutes} more minute(s), until {until.ToLocalTime():HH:mm}; retry this item after that.";
        var ex = new SiteRateLimitedException(host, until, msg, barrierKind);
        ex.Data["KariBarrier"] = barrierKind.ToString();
        throw ex;
    }

    private static bool IsBackOffResponse(
        HttpResponseMessage response,
        string body,
        out string reason,
        out SiteBarrierKind barrierKind)
    {
        var status = (int)response.StatusCode;
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            reason = "HTTP 429 Too Many Requests";
            barrierKind = SiteBarrierKind.RateLimited;
            return true;
        }

        // justthegays.tv's own firewall page: "Request blocked ... looks automated" (HTTP 403).
        if (status == 403
            && (body.Contains("looks automated", StringComparison.OrdinalIgnoreCase)
                || body.Contains("Request blocked", StringComparison.OrdinalIgnoreCase)))
        {
            reason = "the site's firewall blocked the request as automated traffic, HTTP 403";
            barrierKind = SiteBarrierKind.ChallengeRequired;
            return true;
        }

        // Cloudflare marks challenge and block responses with cf-mitigated.
        if (response.Headers.Contains("cf-mitigated"))
        {
            reason = $"Cloudflare challenge, HTTP {status}";
            barrierKind = SiteBarrierKind.ChallengeRequired;
            return true;
        }

        var firewall = IsSucuri(response, body);
        if (firewall && (status is >= 300 and < 400 || status is 403 or 503))
        {
            reason = $"Sucuri firewall challenge, HTTP {status}";
            barrierKind = SiteBarrierKind.ChallengeRequired;
            return true;
        }

        if (firewall && status == 200 && body.Contains("sucuri_cloudproxy_js", StringComparison.OrdinalIgnoreCase))
        {
            reason = "Sucuri firewall challenge page";
            barrierKind = SiteBarrierKind.ChallengeRequired;
            return true;
        }

        reason = string.Empty;
        barrierKind = SiteBarrierKind.None;
        return false;
    }

    private static bool IsSucuri(HttpResponseMessage response, string body)
    {
        if (response.Headers.Server.ToString().Contains("Sucuri", StringComparison.OrdinalIgnoreCase))
            return true;
        if (response.Headers.Any(h => h.Key.StartsWith("X-Sucuri", StringComparison.OrdinalIgnoreCase)))
            return true;
        return body.Contains("sucuri", StringComparison.OrdinalIgnoreCase);
    }

    private static TimeSpan RetryAfter(HttpResponseMessage response)
    {
        var retryAfter = response.Headers.RetryAfter;
        TimeSpan? value = retryAfter?.Delta
            ?? (retryAfter?.Date is { } date ? date - Clock() : null);
        if (value is { } v && v > TimeSpan.Zero)
            return v;
        return DefaultBlock;
    }

    private static string HostKey(Uri uri)
    {
        var host = uri.Host;
        return host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..] : host;
    }
}

internal sealed class SiteRateLimitedException(
    string host,
    DateTimeOffset blockedUntil,
    string message,
    SiteBarrierKind barrierKind = SiteBarrierKind.RateLimited)
    : InvalidOperationException(message)
{
    public string Host { get; } = host;
    public DateTimeOffset BlockedUntil { get; } = blockedUntil;
    public SiteBarrierKind BarrierKind { get; } = barrierKind;
}
