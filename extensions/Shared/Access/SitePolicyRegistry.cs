using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace KariDownloads.Shared.Access;

internal sealed record SitePolicy(
    string SiteKey,
    IReadOnlySet<string> PageHosts,
    IReadOnlySet<string> AllowedCookieDomains,
    IReadOnlySet<string> PermittedMediaHosts,
    IReadOnlySet<string> ExactCookieNames,
    IReadOnlyList<string> CookiePrefixes,
    TimeSpan PageInterval,
    int MediaConcurrency);

internal static class PolicyMatch
{
    public static bool HostMatches(string host, string domain)
    {
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(domain))
            return false;

        var cleanHost = host.Trim().TrimEnd('.').ToLowerInvariant();
        var cleanDomain = domain.Trim().TrimStart('.').TrimEnd('.').ToLowerInvariant();
        return cleanHost.Equals(cleanDomain, StringComparison.OrdinalIgnoreCase)
            || cleanHost.EndsWith("." + cleanDomain, StringComparison.OrdinalIgnoreCase);
    }

    public static bool Wanted(SitePolicy policy, string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;

        var trimmed = name.Trim();
        if (SitePolicyRegistry.IsTrackerCookie(trimmed))
            return false;

        if (SitePolicyRegistry.IsCloudflareClearanceCookie(trimmed))
            return true;

        return policy.ExactCookieNames.Contains(trimmed)
            || policy.CookiePrefixes.Any(p => trimmed.StartsWith(p, StringComparison.Ordinal));
    }
}

internal static class SitePolicyRegistry
{
    private static readonly HashSet<string> TrackerExactDenylist = new(StringComparer.OrdinalIgnoreCase)
    {
        "_gid", "_fbp", "_clck", "_clsk", "ads_prefs", "personalization_id"
    };

    private static readonly string[] TrackerPrefixDenylist =
    [
        "_ga", "_gat", "_gcl_", "__utm", "_pk_", "amplitude", "mp_", "intercom", "clarity"
    ];

    private static readonly HashSet<string> CloudflareExactCookies = new(StringComparer.Ordinal)
    {
        "cf_clearance", "__cf_bm", "_cfuvid"
    };

    private static readonly SitePolicy[] AllPolicies =
    [
        new(
            SiteKey: "boyfriend.tv",
            PageHosts: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "www.boyfriend.tv", "boyfriend.tv", "boyfriendtv.com", "www.boyfriendtv.com"
            },
            AllowedCookieDomains: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "boyfriend.tv", "boyfriendtv.com"
            },
            PermittedMediaHosts: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "boyfriend.tv", "boyfriendtv.com"
            },
            ExactCookieNames: new HashSet<string>(StringComparer.Ordinal)
            {
                "PHPSESSID", "SESS", "uLogged", "_csrf_token", "cookies_accepted",
                "age_verified", "rta_terms_accepted", "remember_me", "kt_member", "kt_ips", "kt_tcookie"
            },
            CookiePrefixes: ["kt_"],
            PageInterval: TimeSpan.FromSeconds(2.5),
            MediaConcurrency: 2),

        new(
            SiteKey: "thisvid.com",
            PageHosts: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "thisvid.com", "www.thisvid.com"
            },
            AllowedCookieDomains: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "thisvid.com"
            },
            PermittedMediaHosts: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "thisvid.com"
            },
            ExactCookieNames: new HashSet<string>(StringComparer.Ordinal)
            {
                "PHPSESSID", "age_verified", "age_verification", "avs_verified", "kt_member", "kt_ips", "kt_tcookie"
            },
            CookiePrefixes: ["kt_", "age_", "agego", "ageverif", "avs_"],
            PageInterval: TimeSpan.FromMilliseconds(350),
            MediaConcurrency: 4),

        new(
            SiteKey: "x.com",
            PageHosts: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "x.com", "www.x.com", "m.x.com", "mobile.x.com",
                "twitter.com", "www.twitter.com", "m.twitter.com", "mobile.twitter.com"
            },
            AllowedCookieDomains: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "x.com", "twitter.com"
            },
            PermittedMediaHosts: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "video.twimg.com", "pbs.twimg.com"
            },
            ExactCookieNames: new HashSet<string>(StringComparer.Ordinal)
            {
                "auth_token", "ct0", "twid", "guest_id", "gt", "att", "lang"
            },
            CookiePrefixes: [],
            PageInterval: TimeSpan.FromMilliseconds(350),
            MediaConcurrency: 2),

        new(
            SiteKey: "justthegays.tv",
            PageHosts: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "justthegays.tv", "www.justthegays.tv"
            },
            AllowedCookieDomains: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "justthegays.tv"
            },
            PermittedMediaHosts: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "justthegays.tv", "gff.network", "jtg.network"
            },
            ExactCookieNames: new HashSet<string>(StringComparer.Ordinal)
            {
                "__Secure-better-auth.session_token", "better-auth.session_token",
                "jtg-returning", "jtg-vid",
                "PHPSESSID", "age_verified", "rta_terms_accepted", "kt_member", "kt_ips", "kt_tcookie"
            },
            CookiePrefixes: ["better-auth.", "__Secure-better-auth.", "jtg-", "kt_"],
            PageInterval: TimeSpan.FromSeconds(2.5),
            MediaConcurrency: 2),

        new(
            SiteKey: "justthegays.com",
            PageHosts: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "justthegays.com", "www.justthegays.com"
            },
            AllowedCookieDomains: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "justthegays.com"
            },
            PermittedMediaHosts: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "justthegays.com"
            },
            ExactCookieNames: new HashSet<string>(StringComparer.Ordinal)
            {
                "PHPSESSID", "age_verified"
            },
            CookiePrefixes: ["sucuri_cloudproxy_uuid_", "wordpress_logged_in_", "wordpress_sec_", "wp-settings-"],
            PageInterval: TimeSpan.FromSeconds(2.5),
            MediaConcurrency: 2),

        new(
            SiteKey: "gaysbeinggay.com",
            PageHosts: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "gaysbeinggay.com", "www.gaysbeinggay.com"
            },
            AllowedCookieDomains: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "gaysbeinggay.com"
            },
            PermittedMediaHosts: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "gaysbeinggay.com", "justthegays.plus", "justthegays.live", "justthegays.us", "hr1alfri.xyz"
            },
            ExactCookieNames: new HashSet<string>(StringComparer.Ordinal)
            {
                "PHPSESSID", "age_verified"
            },
            CookiePrefixes: ["sucuri_cloudproxy_uuid_", "wordpress_logged_in_", "wordpress_sec_", "wp-settings-"],
            PageInterval: TimeSpan.FromSeconds(2.5),
            MediaConcurrency: 2),

        new(
            SiteKey: "gay0day.com",
            PageHosts: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "gay0day.com", "www.gay0day.com"
            },
            AllowedCookieDomains: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "gay0day.com"
            },
            PermittedMediaHosts: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "gay0day.com"
            },
            ExactCookieNames: new HashSet<string>(StringComparer.Ordinal)
            {
                "PHPSESSID", "age_verified", "kt_member", "kt_ips", "kt_tcookie"
            },
            CookiePrefixes: ["kt_"],
            PageInterval: TimeSpan.FromMilliseconds(350),
            MediaConcurrency: 2),

        new(
            SiteKey: "gayfappy.com",
            PageHosts: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "gayfappy.com", "www.gayfappy.com"
            },
            AllowedCookieDomains: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "gayfappy.com"
            },
            PermittedMediaHosts: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "gayfappy.com"
            },
            ExactCookieNames: new HashSet<string>(StringComparer.Ordinal)
            {
                "PHPSESSID", "age_verified", "kt_member", "kt_ips", "kt_tcookie"
            },
            CookiePrefixes: ["kt_"],
            PageInterval: TimeSpan.FromMilliseconds(350),
            MediaConcurrency: 2),

        new(
            SiteKey: "gayporntube.com",
            PageHosts: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "gayporntube.com", "www.gayporntube.com"
            },
            AllowedCookieDomains: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "gayporntube.com"
            },
            PermittedMediaHosts: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "gayporntube.com"
            },
            ExactCookieNames: new HashSet<string>(StringComparer.Ordinal)
            {
                "PHPSESSID", "age_verified", "kt_member", "kt_ips", "kt_tcookie"
            },
            CookiePrefixes: ["kt_"],
            PageInterval: TimeSpan.FromMilliseconds(350),
            MediaConcurrency: 6),

        new(
            SiteKey: "xvideos.com",
            PageHosts: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "xvideos.com", "www.xvideos.com", "m.xvideos.com",
                "xvideos2.com", "www.xvideos2.com", "m.xvideos2.com",
                "xvideos3.com", "www.xvideos3.com", "m.xvideos3.com",
                "xvideos4.com", "www.xvideos4.com", "m.xvideos4.com",
                "xvideos5.com", "www.xvideos5.com", "m.xvideos5.com",
                "xvideos.es", "www.xvideos.es", "m.xvideos.es",
                "xvideos.red", "www.xvideos.red", "m.xvideos.red"
            },
            AllowedCookieDomains: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "xvideos.com", "xvideos2.com", "xvideos3.com", "xvideos4.com", "xvideos5.com", "xvideos.es", "xvideos.red"
            },
            PermittedMediaHosts: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "xvideos.com", "xvideos-cdn.com", "cdn77.org", "xnxx-cdn.com", "red-cdn.com", "gold-cdn.com", "others-cdn.com"
            },
            ExactCookieNames: new HashSet<string>(StringComparer.Ordinal)
            {
                "session_token", "xv_age_verified"
            },
            CookiePrefixes: ["xv_"],
            PageInterval: TimeSpan.FromMilliseconds(350),
            MediaConcurrency: 12),

        new(
            SiteKey: "xhamster.com",
            PageHosts: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "xhamster.com", "www.xhamster.com", "m.xhamster.com",
                "xhamster2.com", "xhamster3.com", "xhamster4.com",
                "xhamster18.com", "xhamster19.com", "xhamster.desi", "xh.video"
            },
            AllowedCookieDomains: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "xhamster.com", "xhamster2.com", "xhamster3.com", "xhamster4.com",
                "xhamster18.com", "xhamster19.com", "xhamster.desi", "xh.video"
            },
            PermittedMediaHosts: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "xhamster.com", "xhcdn.com"
            },
            ExactCookieNames: new HashSet<string>(StringComparer.Ordinal)
            {
                "prs", "lang", "video_quality"
            },
            CookiePrefixes: ["xh_"],
            PageInterval: TimeSpan.FromMilliseconds(500),
            MediaConcurrency: 3),

        new(
            SiteKey: "gayforfans.com",
            PageHosts: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "gayforfans.com", "www.gayforfans.com"
            },
            AllowedCookieDomains: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "gayforfans.com"
            },
            PermittedMediaHosts: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "gayforfans.com", "gff.network"
            },
            ExactCookieNames: new HashSet<string>(StringComparer.Ordinal)
            {
                "PHPSESSID", "age_verified"
            },
            CookiePrefixes: ["gff_"],
            PageInterval: TimeSpan.FromMilliseconds(400),
            MediaConcurrency: 3),

        new(
            SiteKey: "icegaytube.tv",
            PageHosts: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "icegaytube.tv", "www.icegaytube.tv"
            },
            AllowedCookieDomains: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "icegaytube.tv"
            },
            PermittedMediaHosts: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "icegaytube.tv"
            },
            ExactCookieNames: new HashSet<string>(StringComparer.Ordinal)
            {
                "PHPSESSID", "age_verified"
            },
            CookiePrefixes: [],
            PageInterval: TimeSpan.FromMilliseconds(400),
            MediaConcurrency: 3),

        new(
            SiteKey: "allboner.com",
            PageHosts: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "allboner.com", "www.allboner.com"
            },
            AllowedCookieDomains: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "allboner.com"
            },
            PermittedMediaHosts: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "allboner.com", "mjedge.net"
            },
            ExactCookieNames: new HashSet<string>(StringComparer.Ordinal)
            {
                "PHPSESSID", "age_verified", "kt_member", "kt_ips", "kt_tcookie"
            },
            CookiePrefixes: ["kt_"],
            PageInterval: TimeSpan.FromMilliseconds(500),
            MediaConcurrency: 2),

        new(
            SiteKey: "tnaflix.com",
            PageHosts: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "tnaflix.com", "www.tnaflix.com", "player.tnaflix.com"
            },
            AllowedCookieDomains: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "tnaflix.com"
            },
            PermittedMediaHosts: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "tnaflix.com"
            },
            ExactCookieNames: new HashSet<string>(StringComparer.Ordinal)
            {
                "PHPSESSID", "age_verified"
            },
            CookiePrefixes: [],
            PageInterval: TimeSpan.FromMilliseconds(500),
            MediaConcurrency: 2)
    ];

    private static readonly Dictionary<string, SitePolicy> BySiteKey =
        AllPolicies.ToDictionary(p => p.SiteKey, StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<SitePolicy> All => AllPolicies;

    public static IReadOnlyList<string> SupportedSiteKeys { get; } = AllPolicies.Select(p => p.SiteKey).ToArray();

    public static SitePolicy? TryGetBySiteKey(string? siteKey)
    {
        if (string.IsNullOrWhiteSpace(siteKey))
            return null;

        var normalized = KariDownloadsBridge.NormalizeSiteKey(siteKey);
        return normalized != null && BySiteKey.TryGetValue(normalized, out var policy) ? policy : null;
    }

    public static SitePolicy? TryForUri(Uri? uri)
    {
        if (uri == null || !uri.IsAbsoluteUri)
            return null;

        var key = KariDownloadsBridge.NormalizeSiteKey(uri.IdnHost);
        return key != null && BySiteKey.TryGetValue(key, out var policy) ? policy : null;
    }

    public static bool IsTrackerCookie(string name)
    {
        var lower = name.Trim().ToLowerInvariant();
        if (TrackerExactDenylist.Contains(lower))
            return true;

        foreach (var prefix in TrackerPrefixDenylist)
        {
            if (lower.StartsWith(prefix, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    public static bool IsCloudflareClearanceCookie(string name)
        => CloudflareExactCookies.Contains(name.Trim());
}

internal static class CookieSelector
{
    public static string BuildHeader(
        SiteSessionV2 session,
        Uri target,
        DateTimeOffset now,
        CookiePartition? partition = null)
    {
        if (!target.IsAbsoluteUri ||
            !string.Equals(target.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !target.IsDefaultPort ||
            target.UserInfo.Length != 0 ||
            session.RetainUntil <= now)
        {
            return string.Empty;
        }

        return string.Join("; ", session.Cookies
            .Where(c => Applies(c, target, now, partition))
            .OrderByDescending(c => c.Path.Length)
            .ThenBy(c => c.Name, StringComparer.Ordinal)
            .Select(c => $"{c.Name}={c.Value}"));
    }

    public static bool Applies(
        SiteCookie cookie,
        Uri target,
        DateTimeOffset now,
        CookiePartition? partition)
    {
        if (!target.IsAbsoluteUri)
            return false;

        if (cookie.ExpiresAt is { } expires && expires <= now)
            return false;

        if (cookie.Secure && !string.Equals(target.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;

        var domain = cookie.Domain.TrimStart('.');
        if (string.IsNullOrEmpty(domain))
            return false;

        if (cookie.HostOnly
            ? !target.IdnHost.Equals(domain, StringComparison.OrdinalIgnoreCase)
            : !PolicyMatch.HostMatches(target.IdnHost, domain))
        {
            return false;
        }

        if (!PathMatches(target.AbsolutePath, cookie.Path))
            return false;

        // Initial production policy: do not replay partitioned cookies over plain HTTP clients.
        if (cookie.Partition != null)
            return false;

        _ = partition;
        return true;
    }

    public static bool PathMatches(string requestPath, string cookiePath)
    {
        var req = string.IsNullOrEmpty(requestPath) ? "/" : requestPath;
        var path = string.IsNullOrEmpty(cookiePath) ? "/" : cookiePath;

        if (req.Equals(path, StringComparison.Ordinal))
            return true;

        if (!req.StartsWith(path, StringComparison.Ordinal))
            return false;

        return path.EndsWith('/') || (req.Length > path.Length && req[path.Length] == '/');
    }

    public static string BuildNetscapeCookiesTxt(
        SiteSessionV2 session,
        IReadOnlyCollection<string> approvedDomains,
        DateTimeOffset now)
    {
        var sb = new StringBuilder();
        sb.Append("# Netscape HTTP Cookie File\n");
        if (session.RetainUntil <= now)
            return sb.ToString();

        foreach (var c in session.Cookies)
        {
            if (c.Partition != null)
                continue;

            if (c.ExpiresAt is { } exp && exp <= now)
                continue;

            var cleanDomain = c.Domain.TrimStart('.').ToLowerInvariant();
            if (!approvedDomains.Any(d => PolicyMatch.HostMatches(cleanDomain, d)))
                continue;

            var domainCol = c.HostOnly ? cleanDomain : "." + cleanDomain;
            var includeSubdomains = c.HostOnly ? "FALSE" : "TRUE";
            var path = string.IsNullOrWhiteSpace(c.Path) ? "/" : c.Path;
            var secure = c.Secure ? "TRUE" : "FALSE";
            var expires = c.ExpiresAt is { } e ? e.ToUnixTimeSeconds() : 0L;

            sb.Append(domainCol).Append('\t')
              .Append(includeSubdomains).Append('\t')
              .Append(path).Append('\t')
              .Append(secure).Append('\t')
              .Append(expires.ToString(CultureInfo.InvariantCulture)).Append('\t')
              .Append(c.Name).Append('\t')
              .Append(c.Value).Append('\n');
        }

        return sb.ToString();
    }
}

internal static class CookieValidation
{
    private static readonly char[] InvalidNameChars =
        ['(', ')', '<', '>', '@', ',', ';', ':', '\\', '"', '/', '[', ']', '?', '=', '{', '}', ' ', '\t'];

    private static readonly IdnMapping Idn = new();

    public static DateTimeOffset? ParseExpiry(long? epoch)
    {
        if (epoch is null or <= 0)
            return null;

        try
        {
            return DateTimeOffset.FromUnixTimeSeconds(epoch.Value);
        }
        catch (ArgumentOutOfRangeException)
        {
            throw new ArgumentException("INVALID_COOKIE_EXPIRY");
        }
    }

    public static void ValidateAtom(string name, string value)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 256 ||
            name.Any(c => c < 0x21 || c > 0x7E) ||
            name.IndexOfAny(InvalidNameChars) >= 0)
        {
            throw new ArgumentException("INVALID_COOKIE_NAME");
        }

        // Allow valid RFC 6265 cookie-value printable ASCII including quoted values and commas,
        // while rejecting control characters and ';' which could split Cookie headers.
        if (value.Length > 8192 || value.Any(c => c < 0x20 || c >= 0x7F || c == ';'))
        {
            throw new ArgumentException("INVALID_COOKIE_VALUE");
        }
    }

    public static string ValidateAndNormalizeDomain(string? rawDomain, bool hostOnly, IReadOnlySet<string> allowedDomains)
    {
        if (string.IsNullOrWhiteSpace(rawDomain))
            throw new ArgumentException("INVALID_COOKIE_DOMAIN");

        var trimmed = rawDomain.Trim();
        if (trimmed.Any(char.IsControl))
            throw new ArgumentException("INVALID_COOKIE_DOMAIN");

        var withoutLeadingDot = trimmed.TrimStart('.').TrimEnd('.');
        if (string.IsNullOrEmpty(withoutLeadingDot) || withoutLeadingDot.Length > 253)
            throw new ArgumentException("INVALID_COOKIE_DOMAIN");

        string asciiHost;
        try
        {
            asciiHost = Idn.GetAscii(withoutLeadingDot).ToLowerInvariant();
        }
        catch (ArgumentException)
        {
            throw new ArgumentException("INVALID_COOKIE_DOMAIN");
        }

        if (IPAddress.TryParse(asciiHost, out _) ||
            asciiHost == "localhost" ||
            !asciiHost.Contains('.'))
        {
            throw new ArgumentException("INVALID_COOKIE_DOMAIN");
        }

        if (!allowedDomains.Any(allowed => PolicyMatch.HostMatches(asciiHost, allowed)))
            throw new ArgumentException("COOKIE_DOMAIN_MISMATCH");

        return hostOnly ? asciiHost : "." + asciiHost;
    }

    public static string ValidatePath(string? rawPath)
    {
        var path = string.IsNullOrWhiteSpace(rawPath) ? "/" : rawPath.Trim();
        if (path.Length > 1024 || !path.StartsWith('/') || path.Any(c => c < 0x20 || c >= 0x7F || c == ';'))
            throw new ArgumentException("INVALID_COOKIE_PATH");

        return path;
    }
}

internal static class CacheIdentity
{
    public static string DocumentKey(
        Uri uri,
        string ownerScope,
        RequestSessionContext? session,
        string userAgent,
        string acceptLanguage,
        string parserVersion)
    {
        var builder = new UriBuilder(uri) { Fragment = string.Empty };
        var material = string.Join(
            "\n",
            builder.Uri.AbsoluteUri,
            ownerScope,
            session?.SessionId ?? "public",
            session?.Revision.ToString(CultureInfo.InvariantCulture) ?? "0",
            userAgent,
            acceptLanguage,
            parserVersion);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material)));
    }
}
