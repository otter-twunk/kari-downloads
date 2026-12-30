using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace KariDownloads.Shared.Access;

internal static class EffectiveHeaders
{
    public const string DefaultUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    public const string ThisvidClientUserAgent = "KariDownloads/1.0";

    public static bool IsBlockedThisvidUserAgent(string? ua)
        => string.IsNullOrWhiteSpace(ua)
        || ((ua.Contains("Windows NT", StringComparison.OrdinalIgnoreCase)
             || ua.Contains("Macintosh", StringComparison.OrdinalIgnoreCase))
            && ua.Contains("Chrome/", StringComparison.OrdinalIgnoreCase));

    public static string ResolveUserAgentForUri(Uri? destination, string candidateUa)
    {
        if (destination != null &&
            PolicyMatch.HostMatches(destination.IdnHost, "thisvid.com") &&
            IsBlockedThisvidUserAgent(candidateUa))
        {
            return ThisvidClientUserAgent;
        }

        return candidateUa;
    }

    private static readonly HashSet<string> AllowedSuppliedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "User-Agent",
        "Accept",
        "Accept-Language",
        "Referer",
        "Origin",
        "Range",
        "If-Range",
        "sec-ch-ua",
        "sec-ch-ua-mobile",
        "sec-ch-ua-platform",
        "sec-fetch-dest",
        "sec-fetch-mode",
        "sec-fetch-site",
        "upgrade-insecure-requests"
    };

    public static void Apply(
        HttpRequestMessage request,
        IReadOnlyDictionary<string, string>? supplied,
        RequestSessionContext? session,
        string defaultUserAgent = DefaultUserAgent)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (supplied != null)
        {
            foreach (var (key, value) in supplied)
            {
                if (!AllowedSuppliedHeaders.Contains(key))
                    throw new ArgumentException($"UNAPPROVED_REQUEST_HEADER:{key}");
                if (value is null || value.Length > 8192 || value.Any(char.IsControl))
                    throw new ArgumentException($"INVALID_REQUEST_HEADER:{key}");
                result[key] = value;
            }
        }

        // An authenticated session owns its User-Agent as a unit with its cookies.
        var ua = !string.IsNullOrWhiteSpace(session?.UserAgent)
            ? session.UserAgent!
            : result.GetValueOrDefault("User-Agent", defaultUserAgent);
        if (ua.Length > 512 || ua.Any(char.IsControl))
            ua = defaultUserAgent;
        ua = ResolveUserAgentForUri(request.RequestUri, ua);

        result["User-Agent"] = ua;
        if (!result.ContainsKey("Accept-Language"))
            result["Accept-Language"] = "en-US,en;q=0.9";

        if (result.TryGetValue("Referer", out var rawReferer) && request.RequestUri != null)
        {
            var sanitized = SanitizeReferer(rawReferer, request.RequestUri);
            if (sanitized == null)
                result.Remove("Referer");
            else
                result["Referer"] = sanitized;
        }

        foreach (var (key, value) in result)
        {
            request.Headers.Remove(key);
            if (!request.Headers.TryAddWithoutValidation(key, value))
                throw new InvalidOperationException($"HEADER_NOT_APPLICABLE:{key}");
        }

        request.Headers.Remove("Cookie");
        if (!string.IsNullOrWhiteSpace(session?.CookieHeader))
            request.Headers.TryAddWithoutValidation("Cookie", session.CookieHeader);
    }

    public static string? SanitizeReferer(string? rawReferer, Uri destination)
    {
        if (string.IsNullOrWhiteSpace(rawReferer) || !Uri.TryCreate(rawReferer, UriKind.Absolute, out var refUri))
            return null;

        if (refUri.Scheme != Uri.UriSchemeHttps && refUri.Scheme != Uri.UriSchemeHttp)
            return null;

        var builder = new UriBuilder(refUri)
        {
            UserName = string.Empty,
            Password = string.Empty,
            Query = string.Empty,
            Fragment = string.Empty
        };

        if (!string.Equals(refUri.IdnHost, destination.IdnHost, StringComparison.OrdinalIgnoreCase))
            builder.Path = "/";

        return builder.Uri.AbsoluteUri;
    }
}

internal static class UrlPolicy
{
    private static readonly Lazy<HttpClient> SafeSharedClient = new(CreateSafeHttpClientCore);

    public static HttpClient SharedSafeClient => SafeSharedClient.Value;

    public static bool IsPrivateOrReservedIp(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        if (IPAddress.IsLoopback(address))
            return true;

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = address.GetAddressBytes();
            var b0 = bytes[0];
            var b1 = bytes[1];

            if (b0 == 0) return true;                                       // 0.0.0.0/8
            if (b0 == 10) return true;                                      // 10.0.0.0/8
            if (b0 == 100 && b1 >= 64 && b1 <= 127) return true;            // 100.64.0.0/10 (CGNAT)
            if (b0 == 127) return true;                                     // 127.0.0.0/8
            if (b0 == 169 && b1 == 254) return true;                        // 169.254.0.0/16 (link-local)
            if (b0 == 172 && b1 >= 16 && b1 <= 31) return true;             // 172.16.0.0/12
            if (b0 == 192 && b1 == 0 && bytes[2] == 0) return true;         // 192.0.0.0/24
            if (b0 == 192 && b1 == 0 && bytes[2] == 2) return true;         // 192.0.2.0/24 (TEST-NET-1)
            if (b0 == 192 && b1 == 168) return true;                        // 192.168.0.0/16
            if (b0 == 198 && (b1 == 18 || b1 == 19)) return true;           // 198.18.0.0/15
            if (b0 == 198 && b1 == 51 && bytes[2] == 100) return true;      // 198.51.100.0/24
            if (b0 == 203 && b1 == 0 && bytes[2] == 113) return true;       // 203.0.113.0/24
            if (b0 >= 224) return true;                                     // Multicast & reserved (224.0.0.0/4+)
            return false;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.Equals(IPAddress.IPv6None) || address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.IPv6Loopback))
                return true;
            if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast || address.IsIPv6UniqueLocal)
                return true;

            var bytes = address.GetAddressBytes();
            // Documentation 2001:db8::/32
            if (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x0D && bytes[3] == 0xB8)
                return true;
            return false;
        }

        return true;
    }

    public static void ValidateUri(
        Uri target,
        IReadOnlySet<string>? allowedHosts = null,
        bool requireHttps = true)
    {
        if (!target.IsAbsoluteUri)
            throw new InvalidOperationException("DESTINATION_NOT_ALLOWED");

        var schemeOk = requireHttps
            ? string.Equals(target.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            : (string.Equals(target.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(target.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase));

        if (!schemeOk || !target.IsDefaultPort || target.UserInfo.Length != 0)
            throw new InvalidOperationException("DESTINATION_NOT_ALLOWED");

        var host = target.IdnHost.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(host) ||
            host == "localhost" ||
            host.EndsWith(".local", StringComparison.Ordinal) ||
            host.EndsWith(".internal", StringComparison.Ordinal) ||
            host.EndsWith(".ts.net", StringComparison.Ordinal) ||
            IPAddress.TryParse(host, out _))
        {
            throw new InvalidOperationException("DESTINATION_NOT_ALLOWED");
        }

        if (allowedHosts != null && allowedHosts.Count > 0)
        {
            var matched = allowedHosts.Any(h => PolicyMatch.HostMatches(host, h));
            if (!matched)
                throw new InvalidOperationException("DESTINATION_NOT_ALLOWED");
        }
    }

    public static Uri RedirectTarget(Uri current, HttpResponseMessage response)
    {
        var location = response.Headers.Location
            ?? throw new InvalidOperationException("REDIRECT_MISSING_LOCATION");
        return location.IsAbsoluteUri ? location : new Uri(current, location);
    }

    public static bool IsRedirect(HttpStatusCode statusCode)
    {
        var code = (int)statusCode;
        return code is 301 or 302 or 303 or 307 or 308;
    }

    public static HttpClient CreateSafeHttpClientCore()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectCallback = async (context, ct) =>
            {
                var host = context.DnsEndPoint.Host;
                if (IPAddress.TryParse(host, out var literalIp))
                {
                    if (IsPrivateOrReservedIp(literalIp))
                        throw new InvalidOperationException("DESTINATION_IP_NOT_ALLOWED");
                }

                var addresses = await Dns.GetHostAddressesAsync(host, ct);
                if (addresses.Length == 0)
                    throw new HttpRequestException($"DNS resolution returned no addresses for {host}");

                foreach (var addr in addresses)
                {
                    if (IsPrivateOrReservedIp(addr))
                        throw new InvalidOperationException("DESTINATION_IP_NOT_ALLOWED");
                }

                var selected = addresses[0];
                var socket = new Socket(selected.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                {
                    NoDelay = true
                };
                try
                {
                    await socket.ConnectAsync(selected, context.DnsEndPoint.Port, ct);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        };

        return new HttpClient(handler, disposeHandler: true);
    }
}

internal static class AccessClassifier
{
    public static readonly TimeSpan DefaultRateLimitWindow = TimeSpan.FromMinutes(20);

    public static AccessFailure? Classify(
        HttpResponseMessage response,
        string body,
        AccessOperation operation,
        string siteKey,
        DateTimeOffset now,
        Func<string, bool>? hasRealContent = null)
    {
        var uri = response.RequestMessage?.RequestUri;
        var host = uri?.IdnHost ?? siteKey;
        var status = (int)response.StatusCode;

        AccessFailure Make(AccessKind kind, string code, DateTimeOffset? retryAt = null)
            => new(siteKey, host, kind, code, retryAt, status);

        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            return Make(AccessKind.RateLimited, "RATE_LIMITED", ResolveRetryAt(response, now));

        if (response.Headers.TryGetValues("cf-mitigated", out var cfValues) &&
            cfValues.Any(v => v.Contains("challenge", StringComparison.OrdinalIgnoreCase)))
        {
            return Make(AccessKind.ChallengeRequired, "BROWSER_CHALLENGE");
        }

        if (IsSucuriInterstitial(response, body, status))
            return Make(AccessKind.ChallengeRequired, "BROWSER_CHALLENGE");

        if (status == 403 &&
            (body.Contains("looks automated", StringComparison.OrdinalIgnoreCase) ||
             body.Contains("Request blocked", StringComparison.OrdinalIgnoreCase)))
        {
            return Make(AccessKind.ChallengeRequired, "BROWSER_CHALLENGE");
        }

        if (response.StatusCode == HttpStatusCode.Unauthorized)
            return Make(AccessKind.LoginRequired, "LOGIN_REQUIRED");

        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            return Make(AccessKind.ContentUnavailable, "CONTENT_UNAVAILABLE");

        var realContent = hasRealContent?.Invoke(body) ?? DefaultHasRealContent(body);
        if (!realContent)
        {
            if (IsCloudflareChallengeHtml(status, body))
                return Make(AccessKind.ChallengeRequired, "BROWSER_CHALLENGE");

            if (IsPrivateVideoWall(siteKey, body))
                return Make(AccessKind.PermissionDenied, "PRIVATE_CONTENT_DENIED");

            if (IsIdentityAgeVerificationWall(body))
                return Make(AccessKind.AgeVerificationRequired, "AGE_VERIFICATION_REQUIRED");

            if (IsConsentWall(body))
                return Make(AccessKind.AgeConfirmationRequired, "AGE_CONFIRMATION_REQUIRED");

            if (IsLoginWall(body))
                return Make(AccessKind.LoginRequired, "LOGIN_REQUIRED");
        }

        if (operation is AccessOperation.Manifest or AccessOperation.Media or AccessOperation.Page &&
            IsPlaybackRestricted(siteKey, body))
        {
            return Make(AccessKind.PlaybackRestricted, "PLAYBACK_RESTRICTED");
        }

        if (response.StatusCode == HttpStatusCode.Forbidden)
            return Make(AccessKind.PermissionDenied, "ACCESS_DENIED");

        if (status >= 500)
            return Make(AccessKind.TransientNetworkFailure, "UPSTREAM_TEMPORARY_FAILURE");

        return null;
    }

    public static DateTimeOffset ResolveRetryAt(HttpResponseMessage response, DateTimeOffset now)
    {
        var retry = response.Headers.RetryAfter;
        if (retry?.Date is { } date && date > now)
            return date;

        if (retry?.Delta is { } delta && delta > TimeSpan.Zero)
        {
            try
            {
                return now + delta;
            }
            catch (ArgumentOutOfRangeException)
            {
                return DateTimeOffset.MaxValue;
            }
        }

        return now + DefaultRateLimitWindow;
    }

    private static bool DefaultHasRealContent(string body)
    {
        if (string.IsNullOrEmpty(body))
            return false;

        return body.Contains("playerConfig", StringComparison.OrdinalIgnoreCase)
            || body.Contains("mediaDefinitions", StringComparison.OrdinalIgnoreCase)
            || body.Contains("\"@type\":\"VideoObject\"", StringComparison.OrdinalIgnoreCase)
            || body.Contains("\"@type\": \"VideoObject\"", StringComparison.OrdinalIgnoreCase)
            || body.Contains("video_kgvid", StringComparison.OrdinalIgnoreCase)
            || body.Contains("\"playbacks\"", StringComparison.OrdinalIgnoreCase)
            || body.Contains("/get_file/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsCloudflareChallengeHtml(int status, string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return status is 403 or 503;

        return body.Contains("cf_chl_opt", StringComparison.OrdinalIgnoreCase)
            || body.Contains("/cdn-cgi/challenge-platform/h/", StringComparison.OrdinalIgnoreCase)
            || (body.Contains("<title>Just a moment...</title>", StringComparison.OrdinalIgnoreCase)
                && body.Contains("challenges.cloudflare.com", StringComparison.OrdinalIgnoreCase));
    }

    internal static bool IsSucuriChallengeRedirect(HttpResponseMessage response)
    {
        var status = (int)response.StatusCode;
        if (status is < 300 or >= 400)
            return false;

        var hasSucuriSignal = response.Headers.Server.ToString().Contains("Sucuri", StringComparison.OrdinalIgnoreCase)
            || response.Headers.Any(h => h.Key.StartsWith("X-Sucuri", StringComparison.OrdinalIgnoreCase));
        if (!hasSucuriSignal)
            return false;

        // Legitimate origin redirects behind Sucuri/Cloudproxy (e.g. WordPress trailing-slash,
        // ?p=<id> permalink, or /page-404/ 301/302/308 redirects) carry X-Redirect-By while
        // Sucuri still attaches Server: Sucuri/Cloudproxy and X-Sucuri-ID on every response.
        if (status is 301 or 302 or 308 && response.Headers.Contains("X-Redirect-By"))
            return false;

        return true;
    }

    private static bool IsSucuriInterstitial(HttpResponseMessage response, string body, int status)
    {
        var hasSucuriSignal = response.Headers.Server.ToString().Contains("Sucuri", StringComparison.OrdinalIgnoreCase)
            || response.Headers.Any(h => h.Key.StartsWith("X-Sucuri", StringComparison.OrdinalIgnoreCase))
            || body.Contains("sucuri_cloudproxy", StringComparison.OrdinalIgnoreCase);

        if (!hasSucuriSignal)
            return false;

        if (status is >= 300 and < 400)
            return IsSucuriChallengeRedirect(response);

        if (status is 403 or 503)
            return true;

        return status == 200 && body.Contains("sucuri_cloudproxy_js", StringComparison.OrdinalIgnoreCase);
    }

    public static bool HasSessionProbeContent(string siteKey, string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return false;

        if (DefaultHasRealContent(body))
            return true;

        if (siteKey.Equals("boyfriend.tv", StringComparison.OrdinalIgnoreCase))
        {
            if (IsCloudflareChallengeHtml(200, body)
                || IsIdentityAgeVerificationWall(body)
                || HasActiveBoyfriendtvConsentOverlay(body))
            {
                return false;
            }

            // Authenticated boyfriend.tv homepages render video links without an active age/RTA overlay.
            return body.Contains("/videos/", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static bool HasActiveBoyfriendtvConsentOverlay(string body)
        => body.Contains("cb-rta-locked", StringComparison.OrdinalIgnoreCase)
        || body.Contains("id=\"ageNotice\" class=\"cb-show\"", StringComparison.OrdinalIgnoreCase)
        || body.Contains("id='ageNotice' class='cb-show'", StringComparison.OrdinalIgnoreCase)
        || body.Contains("rta-section cb-show", StringComparison.OrdinalIgnoreCase)
        || System.Text.RegularExpressions.Regex.IsMatch(
            body,
            @"ageRequired\s*:\s*true[\s\S]{0,120}ageVerified\s*:\s*false",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static bool IsIdentityAgeVerificationWall(string body)
        => body.Contains("Age verification required", StringComparison.OrdinalIgnoreCase)
        || body.Contains("/age-verification", StringComparison.OrdinalIgnoreCase)
        || body.Contains("age-verification-modal", StringComparison.OrdinalIgnoreCase)
        || body.Contains("api.ageverif.com", StringComparison.OrdinalIgnoreCase)
        || body.Contains("/api/age-verify/oauth2-callback", StringComparison.OrdinalIgnoreCase)
        || body.Contains("id=\"ageVerifyButton\"", StringComparison.OrdinalIgnoreCase);

    private static bool IsConsentWall(string body)
        => body.Contains("cb-rta-locked", StringComparison.OrdinalIgnoreCase)
        || body.Contains("class=\"rta-section\"", StringComparison.OrdinalIgnoreCase)
        || body.Contains("class='rta-section'", StringComparison.OrdinalIgnoreCase)
        || body.Contains("rta_terms_accepted", StringComparison.OrdinalIgnoreCase)
        || body.Contains("agegate", StringComparison.OrdinalIgnoreCase);

    private static bool IsLoginWall(string body)
        => body.Contains("must be logged in to watch", StringComparison.OrdinalIgnoreCase)
        || body.Contains("log in to watch", StringComparison.OrdinalIgnoreCase)
        || body.Contains("only available to registered members", StringComparison.OrdinalIgnoreCase);

    private static bool IsPrivateVideoWall(string siteKey, string body)
    {
        if (!siteKey.Equals("thisvid.com", StringComparison.OrdinalIgnoreCase))
            return false;

        return body.Contains("This video is a private video uploaded by", StringComparison.OrdinalIgnoreCase)
            || body.Contains("only friends of", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPlaybackRestricted(string siteKey, string body)
        => siteKey.Equals("justthegays.tv", StringComparison.OrdinalIgnoreCase)
        && body.Contains("playback lockdown", StringComparison.OrdinalIgnoreCase);
}

internal static class RequestExecutor
{
    private const int MaxRedirects = 5;
    private const int MaxDocumentChars = 2_000_000;
    private static readonly TimeSpan DocumentRequestTimeout = TimeSpan.FromSeconds(25);

    public static async Task<ValidatedDocument> FetchDocumentAsync(
        HttpClient client,
        Uri target,
        AccessOperation operation,
        CancellationToken ct,
        IReadOnlyDictionary<string, string>? headers = null,
        TimeSpan? minIntervalOverride = null,
        string parserVersion = "v2",
        Func<string, bool>? hasRealContent = null,
        RequestSessionContext? sessionOverride = null)
    {
        var policy = SitePolicyRegistry.TryForUri(target);
        var siteKey = policy?.SiteKey ?? KariDownloadsBridge.NormalizeSiteKey(target.IdnHost) ?? target.IdnHost;
        var minInterval = minIntervalOverride ?? policy?.PageInterval ?? TimeSpan.FromMilliseconds(350);
        var minIntervalMs = (long)Math.Max(0, minInterval.TotalMilliseconds);

        for (var transientAttempt = 0; ; transientAttempt++)
        {
            var currentUri = target;
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (var hop = 0; hop <= MaxRedirects; hop++)
            {
                if (!visited.Add(currentUri.AbsoluteUri))
                    throw new InvalidOperationException("REDIRECT_LOOP_DETECTED");

                if (policy != null)
                {
                    var allowed = policy.PageHosts;
                    UrlPolicy.ValidateUri(currentUri, allowed, requireHttps: true);
                }
                else
                {
                    UrlPolicy.ValidateUri(currentUri, allowedHosts: null, requireHttps: false);
                }

                var hostKey = currentUri.IdnHost.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
                    ? currentUri.IdnHost[4..]
                    : currentUri.IdnHost;

                var session = sessionOverride != null &&
                    string.Equals(KariDownloadsBridge.NormalizeSiteKey(currentUri.IdnHost), sessionOverride.SiteKey, StringComparison.OrdinalIgnoreCase)
                    ? sessionOverride
                    : await KariDownloadsBridge.GetSessionHeadersForUriAsync(currentUri, operation, ct);
                var effectiveUa = EffectiveHeaders.ResolveUserAgentForUri(
                    currentUri,
                    !string.IsNullOrWhiteSpace(session?.UserAgent)
                        ? session.UserAgent!
                        : (headers != null && headers.TryGetValue("User-Agent", out var suppliedUa) ? suppliedUa : EffectiveHeaders.DefaultUserAgent));
                var acceptLang = headers != null && headers.TryGetValue("Accept-Language", out var suppliedLang)
                    ? suppliedLang
                    : "en-US,en;q=0.9";
                var cacheKey = CacheIdentity.DocumentKey(
                    currentUri,
                    AccessOwner.DefaultDesktopScope,
                    session,
                    effectiveUa,
                    acceptLang,
                    parserVersion);

                var cachedHtml = await KariDownloadsBridge.TryGetCachedHtmlAsync(cacheKey, SiteRequestGate.Clock(), ct);
                if (!string.IsNullOrEmpty(cachedHtml))
                {
                    return new ValidatedDocument(currentUri, cachedHtml, 200, "text/html", session, FromCache: true);
                }

                var acquire = await KariDownloadsBridge.AcquireHostGateAsync(hostKey, minIntervalMs, SiteRequestGate.Clock(), ct);
                if (!acquire.Allowed)
                {
                    var blockedUntil = acquire.BlockedUntil ?? SiteRequestGate.Clock() + AccessClassifier.DefaultRateLimitWindow;
                    var kind = Enum.TryParse<AccessKind>(acquire.BlockReason, out var parsedKind)
                        ? parsedKind
                        : AccessKind.RateLimited;
                    var failure = new AccessFailure(siteKey, hostKey, kind, "HOST_GATE_BLOCKED", blockedUntil);
                    throw AccessWire.ToCompatibleException(failure, acquire.BlockReason);
                }

                DateTimeOffset? blockedUntilToRelease = null;
                string? blockReasonToRelease = null;
                var isRateLimitToRelease = false;
                try
                {
                    if (acquire.WaitMs > 0)
                        await SiteRequestGate.Delay(TimeSpan.FromMilliseconds(acquire.WaitMs), ct);

                    cachedHtml = await KariDownloadsBridge.TryGetCachedHtmlAsync(cacheKey, SiteRequestGate.Clock(), ct);
                    if (!string.IsNullOrEmpty(cachedHtml))
                    {
                        return new ValidatedDocument(currentUri, cachedHtml, 200, "text/html", session, FromCache: true);
                    }

                    using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
                    EffectiveHeaders.Apply(request, headers, session, EffectiveHeaders.DefaultUserAgent);

                    using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    attemptCts.CancelAfter(DocumentRequestTimeout);
                    var attemptCt = attemptCts.Token;

                    HttpResponseMessage response;
                    try
                    {
                        response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, attemptCt);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        if (transientAttempt == 0)
                            goto retryTransient;
                        throw new TimeoutException($"Timed out after {(int)DocumentRequestTimeout.TotalSeconds}s waiting for response headers from {currentUri.AbsoluteUri}.");
                    }

                    using (response)
                    {
                        if (UrlPolicy.IsRedirect(response.StatusCode))
                        {
                            if (response.Headers.TryGetValues("cf-mitigated", out _) ||
                                AccessClassifier.IsSucuriChallengeRedirect(response))
                            {
                                var redirFailure = new AccessFailure(siteKey, hostKey, AccessKind.ChallengeRequired, "BROWSER_CHALLENGE", null, (int)response.StatusCode);
                                blockedUntilToRelease = SiteRequestGate.Clock() + AccessClassifier.DefaultRateLimitWindow;
                                blockReasonToRelease = AccessWire.FormatUserMessage(redirFailure);
                                await KariDownloadsBridge.ReportBarrierAsync(currentUri.AbsoluteUri, SiteBarrierKind.ChallengeRequired, blockReasonToRelease, blockedUntilToRelease, ct);
                                throw AccessWire.ToCompatibleException(redirFailure);
                            }

                            var nextUri = UrlPolicy.RedirectTarget(currentUri, response);
                            if (string.Equals(currentUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
                                !string.Equals(nextUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                            {
                                throw new InvalidOperationException("REDIRECT_SCHEME_DOWNGRADE");
                            }

                            currentUri = nextUri;
                            continue;
                        }

                        var mediaType = response.Content.Headers.ContentType?.MediaType;
                        if (!string.IsNullOrWhiteSpace(mediaType) &&
                            (mediaType.StartsWith("video/", StringComparison.OrdinalIgnoreCase) ||
                             mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ||
                             mediaType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)))
                        {
                            throw new InvalidDataException("UNEXPECTED_BINARY_DOCUMENT");
                        }

                        string body;
                        try
                        {
                            body = await ReadBoundedTextAsync(response, MaxDocumentChars, attemptCt);
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                        {
                            if (transientAttempt == 0)
                                goto retryTransient;
                            throw new TimeoutException($"Timed out after {(int)DocumentRequestTimeout.TotalSeconds}s reading response body from {currentUri.AbsoluteUri}.");
                        }

                        var failure = AccessClassifier.Classify(response, body, operation, siteKey, SiteRequestGate.Clock(), hasRealContent);
                        if (failure != null)
                        {
                            if (failure.Kind == AccessKind.TransientNetworkFailure && transientAttempt == 0)
                            {
                                // Retry once after releasing gate cleanly.
                                goto retryTransient;
                            }

                            if (failure.Kind is AccessKind.RateLimited or AccessKind.ChallengeRequired)
                            {
                                blockedUntilToRelease = failure.RetryAt ?? SiteRequestGate.Clock() + AccessClassifier.DefaultRateLimitWindow;
                                blockReasonToRelease = AccessWire.FormatUserMessage(failure);
                                isRateLimitToRelease = failure.Kind == AccessKind.RateLimited;
                                var legacyKind = failure.Kind == AccessKind.RateLimited
                                    ? SiteBarrierKind.RateLimited
                                    : SiteBarrierKind.ChallengeRequired;
                                await KariDownloadsBridge.ReportBarrierAsync(currentUri.AbsoluteUri, legacyKind, blockReasonToRelease, blockedUntilToRelease, ct);
                            }
                            else if (failure.Kind is AccessKind.LoginRequired or AccessKind.AgeConfirmationRequired or AccessKind.AgeVerificationRequired)
                            {
                                // User-action barriers do not impose a 20-minute host-gate rate-limit lockout;
                                // once the user pushes/imports a fresh session, retries should run immediately.
                                var legacyKind = failure.Kind == AccessKind.LoginRequired
                                    ? SiteBarrierKind.LoginRequired
                                    : SiteBarrierKind.AgeConfirmationRequired;
                                await KariDownloadsBridge.ReportBarrierAsync(currentUri.AbsoluteUri, legacyKind, AccessWire.FormatUserMessage(failure), null, ct);
                            }

                            throw AccessWire.ToCompatibleException(failure);
                        }

                        response.EnsureSuccessStatusCode();
                        var finalUri = response.RequestMessage?.RequestUri ?? currentUri;
                        await KariDownloadsBridge.StoreCachedHtmlAsync(cacheKey, body, SiteRequestGate.Clock(), ct);
                        return new ValidatedDocument(finalUri, body, (int)response.StatusCode, mediaType, session, FromCache: false);
                    }
                }
                finally
                {
                    await KariDownloadsBridge.ReleaseHostGateAsync(
                        hostKey,
                        acquire.LeaseId,
                        minIntervalMs,
                        SiteRequestGate.Clock(),
                        blockedUntilToRelease,
                        blockReasonToRelease,
                        CancellationToken.None,
                        isRateLimitToRelease);
                }
            }

            throw new InvalidOperationException("REDIRECT_LIMIT_EXCEEDED");

        retryTransient:
            await SiteRequestGate.Delay(TimeSpan.FromMilliseconds(400), ct);
        }
    }

    private static async Task<string> ReadBoundedTextAsync(HttpResponseMessage response, int maxChars, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var buffer = new char[16384];
        var sb = new StringBuilder();
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), ct)) > 0)
        {
            if (sb.Length + read > maxChars)
                throw new InvalidDataException("DOCUMENT_SIZE_LIMIT");
            sb.Append(buffer, 0, read);
        }
        return sb.ToString();
    }
}
