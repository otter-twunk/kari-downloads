using System.Collections.Concurrent;
using System.Net;

namespace KariDownloads.Shared;

/// <summary>
/// Paces requests to a site that rate-limits, and stops sending them once the site says to back off.
/// Requests to one host run one at a time, at least <c>minInterval</c> apart. A 429, or a firewall
/// challenge or block (a Sucuri 307 or 403/503 page, a Cloudflare cf-mitigated response, or
/// justthegays.tv's "looks automated" 403 page), blocks the host until its Retry-After expires
/// (20 minutes when none is given); requests in that window fail at once without touching the network,
/// because every refused request restarts the firewall's timer. Challenges are never answered.
/// </summary>
internal static class SiteRequestGate
{
    public static readonly TimeSpan DefaultBlock = TimeSpan.FromMinutes(20);

    private static readonly ConcurrentDictionary<string, HostState> States = new(StringComparer.OrdinalIgnoreCase);

    // Replaceable in tests.
    internal static Func<DateTimeOffset> Clock = () => DateTimeOffset.UtcNow;
    internal static Func<TimeSpan, CancellationToken, Task> Delay = Task.Delay;

    private sealed class HostState
    {
        public readonly SemaphoreSlim Lock = new(1, 1);
        public DateTimeOffset NextAllowed = DateTimeOffset.MinValue;
        public DateTimeOffset BlockedUntil = DateTimeOffset.MinValue;
        public string? BlockReason;
    }

    public static async Task<string> FetchHtmlAsync(
        HttpClient client,
        string url,
        TimeSpan minInterval,
        CancellationToken ct,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        var host = HostKey(new Uri(url));
        var state = States.GetOrAdd(host, _ => new HostState());

        await state.Lock.WaitAsync(ct);
        try
        {
            ThrowIfBlocked(host, state);

            var wait = state.NextAllowed - Clock();
            if (wait > TimeSpan.Zero)
                await Delay(wait, ct);

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.TryParseAdd(ScraperUtilities.DefaultUserAgent);
            request.Headers.AcceptLanguage.TryParseAdd("en-US,en;q=0.9");
            if (headers != null)
            {
                foreach (var (key, value) in headers)
                    request.Headers.TryAddWithoutValidation(key, value);
            }

            try
            {
                using var response = await client.SendAsync(request, ct);
                var body = await response.Content.ReadAsStringAsync(ct);

                if (IsBackOffResponse(response, body, out var reason))
                {
                    state.BlockedUntil = Clock() + RetryAfter(response);
                    state.BlockReason = reason;
                    ThrowIfBlocked(host, state);
                }

                response.EnsureSuccessStatusCode();
                return body;
            }
            finally
            {
                state.NextAllowed = Clock() + minInterval;
            }
        }
        finally
        {
            state.Lock.Release();
        }
    }

    /// <summary>True while the host is blocked; lets callers skip optional requests.</summary>
    public static bool IsBlocked(string url)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && States.TryGetValue(HostKey(uri), out var state)
            && state.BlockedUntil > Clock();
    }

    internal static void ResetForTests() => States.Clear();

    private static void ThrowIfBlocked(string host, HostState state)
    {
        var until = state.BlockedUntil;
        if (until <= Clock())
            return;

        var minutes = Math.Max(1, (int)Math.Ceiling((until - Clock()).TotalMinutes));
        throw new SiteRateLimitedException(
            host,
            until,
            $"{host} is rate-limiting requests ({state.BlockReason}). Requests to it are paused for about " +
            $"{minutes} more minute(s), until {until.ToLocalTime():HH:mm}; retry this item after that.");
    }

    private static bool IsBackOffResponse(HttpResponseMessage response, string body, out string reason)
    {
        var status = (int)response.StatusCode;
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            reason = "HTTP 429 Too Many Requests";
            return true;
        }

        // justthegays.tv's own firewall page: "Request blocked ... looks automated" (HTTP 403).
        if (status == 403
            && (body.Contains("looks automated", StringComparison.OrdinalIgnoreCase)
                || body.Contains("Request blocked", StringComparison.OrdinalIgnoreCase)))
        {
            reason = "the site's firewall blocked the request as automated traffic, HTTP 403";
            return true;
        }

        // Cloudflare marks challenge and block responses with cf-mitigated.
        if (response.Headers.Contains("cf-mitigated"))
        {
            reason = $"Cloudflare challenge, HTTP {status}";
            return true;
        }

        var firewall = IsSucuri(response, body);
        if (firewall && (status is >= 300 and < 400 || status is 403 or 503))
        {
            reason = $"Sucuri firewall challenge, HTTP {status}";
            return true;
        }

        if (firewall && status == 200 && body.Contains("sucuri_cloudproxy_js", StringComparison.OrdinalIgnoreCase))
        {
            reason = "Sucuri firewall challenge page";
            return true;
        }

        reason = string.Empty;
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
            return v > TimeSpan.FromHours(2) ? TimeSpan.FromHours(2) : v;
        return DefaultBlock;
    }

    private static string HostKey(Uri uri)
    {
        var host = uri.Host;
        return host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..] : host;
    }
}

internal sealed class SiteRateLimitedException(string host, DateTimeOffset blockedUntil, string message)
    : InvalidOperationException(message)
{
    public string Host { get; } = host;
    public DateTimeOffset BlockedUntil { get; } = blockedUntil;
}
