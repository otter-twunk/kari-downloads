using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;
using Cove.Plugins;
using KariDownloads.Shared.Access;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace KariDownloads.Shared;

/// <summary>
/// Shared authentication, session caching, and age-gate / Cloudflare diagnostics
/// for BoyfriendTV extensions (<c>boyfriend.tv</c> and <c>boyfriendtv.com</c>).
/// </summary>
internal sealed class BoyfriendtvAuthHelper
{
    public static readonly string[] SupportedDomains = ["boyfriend.tv", "boyfriendtv.com"];
    public static readonly TimeSpan SiteRequestInterval = TimeSpan.FromSeconds(2.5);

    private static readonly Regex FormRegex = new(
        @"(?is)<form\b(?<attrs>[^>]*)>(?<body>.*?)</form>",
        RegexOptions.Compiled);

    private static readonly Regex InputRegex = new(
        @"(?is)<input\b(?<attrs>[^>]*)>",
        RegexOptions.Compiled);

    private static readonly Regex AttrRegex = new(
        @"([a-zA-Z_:][-a-zA-Z0-9_:.]*)\s*=\s*(?:(['""])(.*?)\2|([^\s>]+))",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    // Captures the full opening tag so the caller can inspect class names (e.g. skip sidebar tiles).
    private static readonly Regex PerformerLinkRegex = new(
        @"(?is)(?<open><a\b[^>]*href=['""](?:https?://[^'""]+)?/pornstars/[^'""]+/['""][^>]*>)(?<name>.*?)</a>",
        RegexOptions.Compiled);

    private static readonly Regex TagLinkRegex = new(
        @"(?is)(?<open><a\b[^>]*href=['""](?:https?://[^'""]+)?/tags/[^'""]+['""][^>]*>)(?<name>.*?)</a>",
        RegexOptions.Compiled);

    private static readonly Regex ClassAttrRegex = new(
        @"(?is)\bclass\s*=\s*['""](?<c>[^'""]*)['""]",
        RegexOptions.Compiled);

    private readonly ConcurrentDictionary<string, CachedSession> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, FailedLogin> _failedCredentials = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _loginLock = new(1, 1);

    public async Task<Dictionary<string, string>> GetSessionHeadersAsync(
        HttpClient client,
        string targetUrl,
        IServiceProvider? services,
        IConfiguration? configuration,
        string extensionId,
        string extensionName,
        CancellationToken ct)
    {
        var (_, headers) = await ResolvePageTargetAndHeadersAsync(
            client,
            targetUrl,
            services,
            configuration,
            extensionId,
            extensionName,
            ct);
        return headers;
    }

    /// <summary>
    /// Resolves both the effective page URL to request and its session headers.
    /// Prefers <c>www.boyfriend.tv</c> (which avoids the Cloudflare challenge on legacy
    /// <c>boyfriendtv.com</c>) whenever cookies exist for <c>boyfriend.tv</c> or no vault cookies
    /// exist for <c>boyfriendtv.com</c>. When the session vault only holds cookies scoped to
    /// <c>boyfriendtv.com</c>, preserves/uses <c>www.boyfriendtv.com</c> so RFC 6265 exact-host
    /// cookie selection can actually attach them instead of sending a cookieless request.
    /// </summary>
    public async Task<(string TargetUrl, Dictionary<string, string> Headers)> ResolvePageTargetAndHeadersAsync(
        HttpClient client,
        string targetUrl,
        IServiceProvider? services,
        IConfiguration? configuration,
        string extensionId,
        string extensionName,
        CancellationToken ct)
    {
        var canonicalUrl = CanonicalizePageUrl(targetUrl);
        var effectiveUrl = canonicalUrl;
        var origin = GetOrigin(effectiveUrl);

        var (resolvedUrl, cookie, userAgent) = await ResolveSessionWithTargetAsync(
            client,
            targetUrl,
            canonicalUrl,
            origin,
            services,
            configuration,
            extensionId,
            extensionName,
            ct);

        effectiveUrl = resolvedUrl;
        origin = GetOrigin(effectiveUrl);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Referer"] = origin + "/"
        };

        if (!string.IsNullOrWhiteSpace(cookie))
            headers["Cookie"] = cookie;
        if (!string.IsNullOrWhiteSpace(userAgent))
            headers["User-Agent"] = userAgent;

        return (effectiveUrl, headers);
    }

    public static string? BuildLegacyAliasUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return null;

        var host = uri.Host;
        if (host.Equals("boyfriendtv.com", StringComparison.OrdinalIgnoreCase)
            || host.Equals("www.boyfriendtv.com", StringComparison.OrdinalIgnoreCase))
        {
            var builder = new UriBuilder(uri) { Scheme = Uri.UriSchemeHttps, Port = -1 };
            return builder.Uri.AbsoluteUri;
        }

        if (host.Equals("boyfriend.tv", StringComparison.OrdinalIgnoreCase)
            || host.Equals("www.boyfriend.tv", StringComparison.OrdinalIgnoreCase))
        {
            var builder = new UriBuilder(uri) { Scheme = Uri.UriSchemeHttps, Host = "www.boyfriendtv.com", Port = -1 };
            return builder.Uri.AbsoluteUri;
        }

        return null;
    }

    /// <summary>
    /// Rewrites legacy <c>boyfriendtv.com</c> page URLs to <c>www.boyfriend.tv</c>.
    /// The legacy domain sits behind a Cloudflare bot challenge (HTTP 403 for non-browser
    /// clients), while the same <c>/videos/&lt;id&gt;/&lt;slug&gt;/</c> path on boyfriend.tv is served directly.
    /// </summary>
    public static string CanonicalizePageUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return url;

        var host = uri.Host;
        if (!host.Equals("boyfriendtv.com", StringComparison.OrdinalIgnoreCase)
            && !host.Equals("www.boyfriendtv.com", StringComparison.OrdinalIgnoreCase))
        {
            return url;
        }

        var builder = new UriBuilder(uri) { Scheme = Uri.UriSchemeHttps, Host = "www.boyfriend.tv", Port = -1 };
        return builder.Uri.AbsoluteUri;
    }

    public static string GetOrigin(string? url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            var host = uri.Host;
            if (host.Equals("boyfriend.tv", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".boyfriend.tv", StringComparison.OrdinalIgnoreCase)
                || host.Equals("boyfriendtv.com", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".boyfriendtv.com", StringComparison.OrdinalIgnoreCase))
            {
                return $"{uri.Scheme}://{uri.Authority}";
            }
        }

        return "https://www.boyfriend.tv";
    }

    public static async Task<string> FetchPageHtmlAsync(
        HttpClient client,
        string url,
        IReadOnlyDictionary<string, string> headers,
        IConfiguration? configuration,
        string extensionId,
        string extensionName,
        string defaultUserAgent,
        CancellationToken ct,
        bool canonicalizeUrl = true)
    {
        if (canonicalizeUrl)
            url = CanonicalizePageUrl(url);
        const string hostKey = "boyfriend.tv";
        var minIntervalMs = (long)Math.Max(0, SiteRequestInterval.TotalMilliseconds);

        var userAgent = GetConfiguredUserAgent(
            configuration,
            extensionId,
            extensionName,
            headers.TryGetValue("User-Agent", out var pushedUa) && !string.IsNullOrWhiteSpace(pushedUa)
                ? pushedUa
                : defaultUserAgent);

        var revision = await KariDownloadsBridge.GetSiteRevisionAsync(hostKey, ct);
        var cookieHash = KariDownloadsBridge.ComputeCookieHash(headers);
        var cacheKey = $"boyfriend.tv|{KariDownloadsBridge.StripFragment(url)}|{revision}|{cookieHash}|{userAgent}";

        var cachedHtml = await KariDownloadsBridge.TryGetCachedHtmlAsync(cacheKey, SiteRequestGate.Clock(), ct);
        if (!string.IsNullOrEmpty(cachedHtml))
            return cachedHtml;

        var acquire = await KariDownloadsBridge.AcquireHostGateAsync(hostKey, minIntervalMs, SiteRequestGate.Clock(), ct);
        if (!acquire.Allowed)
        {
            var blockedUntil = acquire.BlockedUntil ?? SiteRequestGate.Clock() + SiteRequestGate.DefaultBlock;
            var failure = new AccessFailure(hostKey, hostKey, AccessKind.RateLimited, "HOST_GATE_BLOCKED", blockedUntil);
            var msg = string.IsNullOrWhiteSpace(acquire.BlockReason)
                ? AccessWire.FormatUserMessage(failure)
                : acquire.BlockReason!;
            throw AccessWire.ToCompatibleException(failure, msg);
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
                return cachedHtml;

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.TryParseAdd(userAgent);
            request.Headers.AcceptLanguage.TryParseAdd("en-US,en;q=0.9");
            foreach (var (key, value) in headers)
            {
                if (!string.Equals(key, "User-Agent", StringComparison.OrdinalIgnoreCase))
                    request.Headers.TryAddWithoutValidation(key, value);
            }

            using var response = await client.SendAsync(request, ct);
            var html = await response.Content.ReadAsStringAsync(ct);

            try
            {
                await ThrowIfBlockedOrAgeGatedAsync(response, html, url, ct);
            }
            catch (Exception ex) when (AccessWire.TryRead(ex, out var failure) && failure != null)
            {
                if (failure.Kind is AccessKind.RateLimited or AccessKind.ChallengeRequired)
                {
                    blockedUntilToRelease = failure.RetryAt ?? SiteRequestGate.Clock() + SiteRequestGate.DefaultBlock;
                    blockReasonToRelease = ex.Message;
                    isRateLimitToRelease = failure.Kind == AccessKind.RateLimited;
                }
                throw;
            }

            response.EnsureSuccessStatusCode();
            await KariDownloadsBridge.StoreCachedHtmlAsync(cacheKey, html, SiteRequestGate.Clock(), ct);
            return html;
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

    public static async Task ThrowIfBlockedOrAgeGatedAsync(HttpResponseMessage response, string html, string url, CancellationToken ct)
    {
        var statusCode = response.StatusCode;
        var siteKey = "boyfriend.tv";
        var host = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.IdnHost : siteKey;

        if (statusCode == HttpStatusCode.TooManyRequests)
        {
            var retryAt = AccessClassifier.ResolveRetryAt(response, SiteRequestGate.Clock());
            var failure = new AccessFailure(siteKey, host, AccessKind.RateLimited, "RATE_LIMITED", retryAt, (int)statusCode);
            var msg = AccessWire.FormatUserMessage(failure);
            await KariDownloadsBridge.ReportBarrierAsync(url, SiteBarrierKind.RateLimited, msg, retryAt, ct);
            throw AccessWire.ToCompatibleException(failure, msg);
        }

        if (IsCloudflareChallenge(statusCode, html) || IsCloudflareMitigated(response))
        {
            var domainHint = host.EndsWith("boyfriendtv.com", StringComparison.OrdinalIgnoreCase)
                ? " Your saved cookies are scoped to boyfriendtv.com (which is behind Cloudflare); open https://www.boyfriend.tv in your browser, sign in with your age-verified account, and import cookies from boyfriend.tv instead."
                : " Open https://www.boyfriend.tv in your browser, pass the check, and share the site session in Cove.";
            var msg = $"BoyfriendTV returned a Cloudflare challenge for {url} (HTTP {(int)statusCode}).{domainHint}";
            await KariDownloadsBridge.ReportBarrierAsync(url, SiteBarrierKind.ChallengeRequired, msg, null, ct);
            throw AccessWire.ToCompatibleException(new AccessFailure(siteKey, host, AccessKind.ChallengeRequired, "BROWSER_CHALLENGE", null, (int)statusCode), msg);
        }

        if (statusCode == HttpStatusCode.Unauthorized || statusCode == HttpStatusCode.Forbidden)
        {
            var msg = $"BoyfriendTV denied access to {url} (HTTP {(int)statusCode}). " +
                "Check the BoyfriendTV login on the Cove Downloads page or push a fresh session from your browser.";
            await KariDownloadsBridge.ReportBarrierAsync(url, SiteBarrierKind.LoginRequired, msg, null, ct);
            throw AccessWire.ToCompatibleException(new AccessFailure(siteKey, host, AccessKind.LoginRequired, "LOGIN_REQUIRED", null, (int)statusCode), msg);
        }

        if (HasVideoContent(html))
            return;

        if (IsIdentityAgeVerificationWall(html))
        {
            var msg = $"BoyfriendTV returned an age-verification wall for {url}. " +
                "Videos are only served to signed-in, age-verified accounts. Sign in via your browser and share the site session.";
            await KariDownloadsBridge.ReportBarrierAsync(url, SiteBarrierKind.AgeConfirmationRequired, msg, null, ct);
            throw AccessWire.ToCompatibleException(new AccessFailure(siteKey, host, AccessKind.AgeVerificationRequired, "AGE_VERIFICATION_REQUIRED", null, (int)statusCode), msg);
        }

        if (IsConsentOrLoginWall(html))
        {
            var msg = $"BoyfriendTV returned an age-verification or login wall for {url}. " +
                "Videos are only served to signed-in, age-verified accounts. Sign in via your browser and share the site session.";
            await KariDownloadsBridge.ReportBarrierAsync(url, SiteBarrierKind.AgeConfirmationRequired, msg, null, ct);
            throw AccessWire.ToCompatibleException(new AccessFailure(siteKey, host, AccessKind.AgeConfirmationRequired, "AGE_CONFIRMATION_REQUIRED", null, (int)statusCode), msg);
        }
    }

    public static void ThrowIfBlockedOrAgeGated(HttpStatusCode statusCode, string html, string url)
    {
        using var dummy = new HttpResponseMessage(statusCode);
        ThrowIfBlockedOrAgeGatedAsync(dummy, html, url, CancellationToken.None).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Extracts the performers and tags that belong to the video itself. Live pages list them in
    /// JSON-LD (<c>actor</c> / <c>keywords</c>) and in <c>model-card</c> / <c>btn-tag</c> links, but also
    /// carry a site-wide "popular models" sidebar (<c>mtile-*</c> tiles with stat counters) and
    /// "See more" links that must not be attributed to the video.
    /// </summary>
    public static (List<string> Performers, List<string> Tags) ExtractVideoPerformersAndTags(
        string html,
        IEnumerable<string> structuredPerformers,
        IEnumerable<string> structuredTags,
        Func<string, string> clean)
    {
        var performers = new List<string>();
        AddDistinct(performers, structuredPerformers);
        AddDistinct(performers, CollectLinks(html, PerformerLinkRegex, clean));

        var tags = new List<string>();
        AddDistinct(tags, structuredTags);
        AddDistinct(tags, CollectLinks(html, TagLinkRegex, clean));

        return (performers, tags);
    }

    private static void AddDistinct(List<string> target, IEnumerable<string> values)
    {
        foreach (var value in values)
        {
            var trimmed = value?.Trim();
            if (IsUsableLinkText(trimmed) && !target.Contains(trimmed!, StringComparer.OrdinalIgnoreCase))
                target.Add(trimmed!);
        }
    }

    private static IEnumerable<string> CollectLinks(string html, Regex regex, Func<string, string> clean)
    {
        if (string.IsNullOrEmpty(html))
            yield break;

        foreach (Match match in regex.Matches(html))
        {
            var classMatch = ClassAttrRegex.Match(match.Groups["open"].Value);
            var classes = classMatch.Success ? classMatch.Groups["c"].Value : string.Empty;

            // Skip the site-wide "popular models" sidebar tiles and the top-nav "Tags" link.
            if (classes.Contains("mtile", StringComparison.OrdinalIgnoreCase)
                || classes.Contains("tKey", StringComparison.Ordinal))
                continue;

            yield return clean(match.Groups["name"].Value);
        }
    }

    private static bool IsUsableLinkText(string? text) =>
        !string.IsNullOrWhiteSpace(text)
        && !text.Contains(">>>", StringComparison.Ordinal)
        && !text.Contains("See more", StringComparison.OrdinalIgnoreCase)
        && text.Length <= 80;

    private static bool HasVideoContent(string html) =>
        html.Contains("playerConfig", StringComparison.OrdinalIgnoreCase)
        || html.Contains("mediaDefinitions", StringComparison.OrdinalIgnoreCase)
        || html.Contains("\"@type\":\"VideoObject\"", StringComparison.OrdinalIgnoreCase)
        || html.Contains("\"@type\": \"VideoObject\"", StringComparison.OrdinalIgnoreCase);

    public static bool IsCloudflareChallenge(HttpStatusCode statusCode, string html)
    {
        if (string.IsNullOrWhiteSpace(html))
            return statusCode is HttpStatusCode.Forbidden or HttpStatusCode.ServiceUnavailable;

        // Cloudflare injects background beacons (/cdn-cgi/challenge-platform/scripts/precursor|jsd/...)
        // into normal pages, so that path alone is not a challenge. A page carrying real content never is.
        if (HasVideoContent(html))
            return false;

        return html.Contains("cf_chl_opt", StringComparison.OrdinalIgnoreCase)
            || html.Contains("/cdn-cgi/challenge-platform/h/", StringComparison.OrdinalIgnoreCase)
            || (html.Contains("<title>Just a moment...</title>", StringComparison.OrdinalIgnoreCase)
                && html.Contains("challenges.cloudflare.com", StringComparison.OrdinalIgnoreCase));
    }

    public static bool HasHomepageOrListingContent(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
            return false;

        if (HasVideoContent(html))
            return true;

        if (IsCloudflareChallenge(HttpStatusCode.OK, html)
            || IsIdentityAgeVerificationWall(html)
            || HasActiveConsentOverlay(html))
        {
            return false;
        }

        // An authenticated/unblocked boyfriend.tv homepage or listing contains video links without an active overlay.
        return html.Contains("/videos/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasActiveConsentOverlay(string html)
        => html.Contains("cb-rta-locked", StringComparison.OrdinalIgnoreCase)
        || html.Contains("id=\"ageNotice\" class=\"cb-show\"", StringComparison.OrdinalIgnoreCase)
        || html.Contains("id='ageNotice' class='cb-show'", StringComparison.OrdinalIgnoreCase)
        || html.Contains("rta-section cb-show", StringComparison.OrdinalIgnoreCase)
        || Regex.IsMatch(html, @"ageRequired\s*:\s*true[\s\S]{0,120}ageVerified\s*:\s*false", RegexOptions.IgnoreCase);

    public static bool IsIdentityAgeVerificationWall(string html)
    {
        if (string.IsNullOrWhiteSpace(html) || HasVideoContent(html))
            return false;

        return html.Contains("Age verification required", StringComparison.OrdinalIgnoreCase)
            || html.Contains("/age-verification", StringComparison.OrdinalIgnoreCase)
            || html.Contains("age-verification-modal", StringComparison.OrdinalIgnoreCase)
            || html.Contains("api.ageverif.com", StringComparison.OrdinalIgnoreCase)
            || html.Contains("/api/age-verify/oauth2-callback", StringComparison.OrdinalIgnoreCase)
            || html.Contains("id=\"ageVerifyButton\"", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsConsentOrLoginWall(string html)
    {
        if (string.IsNullOrWhiteSpace(html) || HasVideoContent(html))
            return false;

        return html.Contains("verify your age", StringComparison.OrdinalIgnoreCase)
            || html.Contains("agegate", StringComparison.OrdinalIgnoreCase)
            || html.Contains("must be logged in to watch", StringComparison.OrdinalIgnoreCase)
            || html.Contains("rta-section", StringComparison.OrdinalIgnoreCase)
            || html.Contains("rta_terms_accepted", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsAgeVerificationOrLoginWall(string html)
        => IsIdentityAgeVerificationWall(html) || IsConsentOrLoginWall(html);

    private async Task<(string TargetUrl, string? CookieHeader, string? UserAgent)> ResolveSessionWithTargetAsync(
        HttpClient client,
        string originalUrl,
        string canonicalUrl,
        string origin,
        IServiceProvider? services,
        IConfiguration? configuration,
        string extensionId,
        string extensionName,
        CancellationToken ct)
    {
        // 1. Explicit cookie setting in extension configuration takes precedence if set
        var configuredCookie = GetConfiguredCookie(configuration, extensionId, extensionName);
        if (!string.IsNullOrWhiteSpace(configuredCookie))
            return (canonicalUrl, configuredCookie, null);

        // 2. Pushed browser session via Cove Downloader Helper / Session Vault (exact-URI scoped)
        string? fallbackUserAgent = null;
        if (Uri.TryCreate(canonicalUrl, UriKind.Absolute, out var canonicalUri))
        {
            var canonicalSession = await KariDownloadsBridge.GetSessionHeadersForUriAsync(canonicalUri, AccessOperation.Page, ct);
            if (!string.IsNullOrWhiteSpace(canonicalSession?.CookieHeader))
                return (canonicalUrl, canonicalSession!.CookieHeader, canonicalSession.UserAgent);
            if (!string.IsNullOrWhiteSpace(canonicalSession?.UserAgent))
                fallbackUserAgent = canonicalSession!.UserAgent;
        }

        // 2b. If no cookies matched www.boyfriend.tv, check whether the session vault holds cookies
        //     scoped to the legacy boyfriendtv.com domain (respecting RFC 6265 exact-host isolation).
        var legacyAliasUrl = BuildLegacyAliasUrl(originalUrl);
        if (!string.IsNullOrWhiteSpace(legacyAliasUrl)
            && !string.Equals(legacyAliasUrl, canonicalUrl, StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(legacyAliasUrl, UriKind.Absolute, out var legacyUri))
        {
            var legacySession = await KariDownloadsBridge.GetSessionHeadersForUriAsync(legacyUri, AccessOperation.Page, ct);
            if (!string.IsNullOrWhiteSpace(legacySession?.CookieHeader))
                return (legacyAliasUrl, legacySession!.CookieHeader, legacySession.UserAgent ?? fallbackUserAgent);
            if (string.IsNullOrWhiteSpace(fallbackUserAgent) && !string.IsNullOrWhiteSpace(legacySession?.UserAgent))
                fallbackUserAgent = legacySession!.UserAgent;
        }

        // 3. Live Cove Downloader Credentials (Downloads page > site login entry)
        var login = FindSiteLogin(services?.GetService<IDownloaderSiteLoginProvider>(), canonicalUrl);
        if (login == null)
            return (canonicalUrl, null, fallbackUserAgent);

        // A browser Cookie header pasted into the Password field is used as-is. This is the
        // reliable path: BoyfriendTV's /login/ page sits behind a Cloudflare bot challenge.
        if (TryParseCookieHeader(login.Password, out var pastedCookie))
            return (canonicalUrl, pastedCookie, fallbackUserAgent);

        if (string.IsNullOrWhiteSpace(login.Password))
            return (canonicalUrl, null, fallbackUserAgent);

        var credKey = $"{origin}|{login.Username}|{login.SavedAt?.Ticks ?? 0}|{login.Password.GetHashCode()}";
        if (_sessions.TryGetValue(credKey, out var cached) && cached.Expiry > DateTime.UtcNow)
            return (canonicalUrl, cached.CookieHeader, fallbackUserAgent);

        if (_failedCredentials.TryGetValue(credKey, out var failure) && failure.RetryAfter > DateTime.UtcNow)
            throw new InvalidOperationException(failure.Message);

        await _loginLock.WaitAsync(ct);
        try
        {
            if (_sessions.TryGetValue(credKey, out cached) && cached.Expiry > DateTime.UtcNow)
                return (canonicalUrl, cached.CookieHeader, fallbackUserAgent);

            if (_failedCredentials.TryGetValue(credKey, out failure) && failure.RetryAfter > DateTime.UtcNow)
                throw new InvalidOperationException(failure.Message);

            var sessionCookie = await PerformLoginAsync(client, origin, login, ct);
            _sessions[credKey] = new CachedSession(sessionCookie, DateTime.UtcNow.AddMinutes(30));
            _failedCredentials.TryRemove(credKey, out _);
            return (canonicalUrl, sessionCookie, fallbackUserAgent);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _failedCredentials[credKey] = new FailedLogin(DateTime.UtcNow.AddMinutes(5), ex.Message);
            throw;
        }
        finally
        {
            _loginLock.Release();
        }
    }

    private static async Task<string> PerformLoginAsync(
        HttpClient client,
        string origin,
        DownloaderSiteLogin login,
        CancellationToken ct)
    {
        var loginPageUrl = $"{origin}/login/";
        var cookies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        using var getRequest = new HttpRequestMessage(HttpMethod.Get, loginPageUrl);
        getRequest.Headers.UserAgent.TryParseAdd(DownloaderUtilities.DefaultUserAgent);
        getRequest.Headers.AcceptLanguage.TryParseAdd("en-US,en;q=0.9");
        getRequest.Headers.Referrer = new Uri(origin + "/");

        using var getResponse = await client.SendAsync(getRequest, ct);
        var loginHtml = await getResponse.Content.ReadAsStringAsync(ct);
        CollectResponseCookies(getResponse, cookies);

        if (IsCloudflareChallenge(getResponse.StatusCode, loginHtml) || IsCloudflareMitigated(getResponse))
        {
            throw new InvalidOperationException(
                "BoyfriendTV's /login/ page is protected by a Cloudflare bot challenge, so Cove cannot sign in with a " +
                "username and password. " + CookieInstructions);
        }

        getResponse.EnsureSuccessStatusCode();

        var (actionUrl, formFields) = ExtractLoginForm(loginHtml, loginPageUrl, login.Username, login.Password);
        var validatedAction = ValidateLoginAction(new Uri(loginPageUrl), actionUrl);

        using var postRequest = new HttpRequestMessage(HttpMethod.Post, validatedAction)
        {
            Content = new FormUrlEncodedContent(formFields)
        };
        postRequest.Headers.UserAgent.TryParseAdd(DownloaderUtilities.DefaultUserAgent);
        postRequest.Headers.AcceptLanguage.TryParseAdd("en-US,en;q=0.9");
        postRequest.Headers.Referrer = new Uri(loginPageUrl);
        postRequest.Headers.TryAddWithoutValidation("Origin", origin);
        if (cookies.Count > 0)
            postRequest.Headers.TryAddWithoutValidation("Cookie", FormatCookieHeader(cookies));

        using var postResponse = await client.SendAsync(postRequest, ct);
        var postHtml = await postResponse.Content.ReadAsStringAsync(ct);
        CollectResponseCookies(postResponse, cookies);

        if (IsCloudflareChallenge(postResponse.StatusCode, postHtml) || IsCloudflareMitigated(postResponse))
        {
            throw new InvalidOperationException(
                "BoyfriendTV login submission was blocked by a Cloudflare bot challenge. " + CookieInstructions);
        }

        // Verify the POST itself issued a session/auth cookie (the seeded consent cookies don't count).
        var hasSessionCookie = postResponse.Headers.TryGetValues("Set-Cookie", out var postSetCookies)
            && postSetCookies
                .Select(h => h.Split(';', 2)[0].Split('=', 2)[0].Trim())
                .Any(name => !NonSessionCookieNames.Contains(name));

        if (!hasSessionCookie || postHtml.Contains("Invalid username or password", StringComparison.OrdinalIgnoreCase)
            || postHtml.Contains("incorrect username or password", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "BoyfriendTV login failed. Verify the username and password of the BoyfriendTV login on the Cove Downloads page, " +
                "or paste a browser Cookie header into its Password field instead.");
        }

        return FormatCookieHeader(cookies);
    }

    internal static (string ActionUrl, Dictionary<string, string> Fields) ExtractLoginForm(
        string html,
        string loginPageUrl,
        string username,
        string password)
    {
        var baseUri = new Uri(loginPageUrl);
        string? selectedAction = null;
        string? selectedBody = null;

        foreach (Match formMatch in FormRegex.Matches(html))
        {
            var attrs = ParseAttributes(formMatch.Groups["attrs"].Value);
            var body = formMatch.Groups["body"].Value;
            var action = attrs.GetValueOrDefault("action");

            if (body.Contains("password", StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrWhiteSpace(action) && action.Contains("login", StringComparison.OrdinalIgnoreCase)))
            {
                selectedAction = action;
                selectedBody = body;
                break;
            }
        }

        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? usernameField = null;
        string? passwordField = null;

        if (!string.IsNullOrEmpty(selectedBody))
        {
            foreach (Match inputMatch in InputRegex.Matches(selectedBody))
            {
                var attrs = ParseAttributes(inputMatch.Groups["attrs"].Value);
                if (!attrs.TryGetValue("name", out var name) || string.IsNullOrWhiteSpace(name))
                    continue;

                var type = attrs.GetValueOrDefault("type")?.ToLowerInvariant() ?? "text";
                var value = attrs.GetValueOrDefault("value") ?? string.Empty;

                if (type == "hidden")
                {
                    fields[name] = value;
                }
                else if (type == "password" && passwordField == null)
                {
                    passwordField = name;
                }
                else if (type is "text" or "email" && usernameField == null)
                {
                    usernameField = name;
                }
            }
        }

        fields[usernameField ?? "username"] = username;
        fields[passwordField ?? "pass"] = password;

        var actionUrl = loginPageUrl;
        if (!string.IsNullOrWhiteSpace(selectedAction) && Uri.TryCreate(baseUri, selectedAction, out var resolved))
            actionUrl = resolved.ToString();

        return (actionUrl, fields);
    }

    public static string GetConfiguredUserAgent(IConfiguration? configuration, string extensionId, string extensionName, string fallback)
    {
        if (configuration == null)
            return fallback;

        var raw = configuration["userAgent"]
            ?? configuration[$"{extensionId}:userAgent"]
            ?? configuration[$"{extensionName}:userAgent"];

        return string.IsNullOrWhiteSpace(raw) ? fallback : raw.Trim();
    }

    internal static Uri ValidateLoginAction(Uri page, string? action)
    {
        var resolved = string.IsNullOrWhiteSpace(action) ? page : new Uri(page, action);
        if (resolved.Scheme != Uri.UriSchemeHttps ||
            resolved.UserInfo.Length != 0 ||
            !resolved.IsDefaultPort ||
            !resolved.IdnHost.Equals(page.IdnHost, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("LOGIN_ACTION_NOT_ALLOWED");
        }
        return resolved;
    }

    private static string? GetConfiguredCookie(IConfiguration? configuration, string extensionId, string extensionName)
    {
        if (configuration == null)
            return null;

        var raw = configuration["cookie"]
            ?? configuration[$"{extensionId}:cookie"]
            ?? configuration[$"{extensionName}:cookie"];

        return string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
    }

    private static void CollectResponseCookies(HttpResponseMessage response, Dictionary<string, string> cookies)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var setCookies))
            return;

        foreach (var header in setCookies)
        {
            var semiIdx = header.IndexOf(';');
            var pair = (semiIdx >= 0 ? header[..semiIdx] : header).Trim();
            var eqIdx = pair.IndexOf('=');
            if (eqIdx <= 0)
                continue;

            var name = pair[..eqIdx].Trim();
            var val = pair[(eqIdx + 1)..].Trim();
            if (!string.IsNullOrWhiteSpace(name))
                cookies[name] = val;
        }
    }

    private static string FormatCookieHeader(Dictionary<string, string> cookies)
        => string.Join("; ", cookies.Select(kvp => $"{kvp.Key}={kvp.Value}"));

    private static Dictionary<string, string> ParseAttributes(string rawAttributes)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in AttrRegex.Matches(rawAttributes))
        {
            var key = match.Groups[1].Value;
            var val = match.Groups[3].Success ? match.Groups[3].Value : match.Groups[4].Value;
            if (!string.IsNullOrWhiteSpace(key))
                result[key] = WebUtility.HtmlDecode(val);
        }

        return result;
    }

    /// <summary>
    /// Looks up the Downloads-page site login for a BoyfriendTV URL. Users commonly save the entry
    /// under either domain (e.g. <c>https://www.boyfriendtv.com/</c>) while page URLs are
    /// canonicalized to <c>www.boyfriend.tv</c>, so every host alias is tried.
    /// </summary>
    internal static DownloaderSiteLogin? FindSiteLogin(IDownloaderSiteLoginProvider? provider, string targetUrl)
    {
        if (provider == null)
            return null;

        var direct = provider.FindForUrl(targetUrl);
        if (direct != null)
            return direct;

        var pathAndQuery = Uri.TryCreate(targetUrl, UriKind.Absolute, out var uri) ? uri.PathAndQuery : "/";
        foreach (var host in LoginHostAliases)
        {
            var login = provider.FindForUrl($"https://{host}{pathAndQuery}")
                ?? provider.FindForUrl($"https://{host}/");
            if (login != null)
                return login;
        }

        return null;
    }

    /// <summary>
    /// Detects a browser Cookie header pasted into the login entry's Password field,
    /// e.g. <c>PHPSESSID=abc123</c> or <c>Cookie: PHPSESSID=abc; kt_member=xyz</c>.
    /// </summary>
    internal static bool TryParseCookieHeader(string? value, out string cookieHeader)
    {
        cookieHeader = string.Empty;
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var trimmed = value.Trim();
        if (trimmed.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed["Cookie:".Length..].Trim();

        if (!trimmed.Contains('=') || !CookiePairsRegex.IsMatch(trimmed))
            return false;

        cookieHeader = trimmed.TrimEnd(';', ' ');
        return true;
    }

    private static bool IsCloudflareMitigated(HttpResponseMessage response)
        => response.Headers.TryGetValues("Cf-Mitigated", out var values)
            && values.Any(v => v.Contains("challenge", StringComparison.OrdinalIgnoreCase));

    private static readonly string[] LoginHostAliases =
        ["www.boyfriend.tv", "boyfriend.tv", "www.boyfriendtv.com", "boyfriendtv.com"];

    private static readonly HashSet<string> NonSessionCookieNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "age_verified", "rta_terms_accepted", "cookies_accepted", "traffic_type", "mobileVersionWeb",
        "__cf_bm", "cf_clearance", "_cfuvid"
    };

    // One or more name=value pairs separated by ';' with no spaces inside the first value,
    // so ordinary passwords (which rarely look like "token=value") are not mistaken for cookies.
    private static readonly Regex CookiePairsRegex = new(
        @"^[!#$%&'*+.^_`|~0-9A-Za-z-]+=[^;\s]*(\s*;\s*[!#$%&'*+.^_`|~0-9A-Za-z-]+=[^;]*)*;?$",
        RegexOptions.Compiled);

    private const string CookieInstructions =
        "Sign in to boyfriend.tv in your browser with an age-verified account, copy the request Cookie header " +
        "(browser dev tools > Network > any boyfriend.tv page request > Request Headers > Cookie), and paste it into " +
        "the Password field of the BoyfriendTV login on the Cove Downloads page, or into the extension's Cookie Header setting.";

    private sealed record CachedSession(string CookieHeader, DateTime Expiry);

    private sealed record FailedLogin(DateTime RetryAfter, string Message);
}
