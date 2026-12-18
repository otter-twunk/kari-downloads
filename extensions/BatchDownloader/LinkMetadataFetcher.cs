using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using KariDownloads.Shared;

namespace BatchDownloader;

public sealed record FetchedLinkMetadata(
    string Status, // "Fetched" | "Skipped" | "Blocked" | "Failed"
    string? Title = null,
    string? Description = null,
    string? ThumbnailUrl = null,
    string? SourceSite = null,
    string? CanonicalUrl = null);

public sealed record XStatusInfo(
    bool IsXStatus,
    string CanonicalUrl,
    string? Handle,
    string? StatusId);

public sealed class LinkMetadataFetcher : IDisposable
{
    private const int MaxResponseBytes = 512 * 1024; // 512 KB cap
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    private static readonly Regex XStatusPathRegex = new(
        @"^/(?:(?<handle>[A-Za-z0-9_]{1,32})|i/web)/status/(?<id>\d+)(?<suffix>/(?:video|photo)/\d+)?/?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MetaTagRegex = new(
        @"<meta\b[^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CanonicalLinkRegex = new(
        @"<link\b[^>]*rel\s*=\s*[""']?canonical[""']?[^>]*href\s*=\s*[""']([^""']+)[""']|<link\b[^>]*href\s*=\s*[""']([^""']+)[""'][^>]*rel\s*=\s*[""']?canonical[""']?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> XHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "x.com", "www.x.com", "m.x.com", "mobile.x.com",
        "twitter.com", "www.twitter.com", "m.twitter.com", "mobile.twitter.com",
        "fxtwitter.com", "www.fxtwitter.com",
        "vxtwitter.com", "www.vxtwitter.com",
        "fixupx.com", "www.fixupx.com",
        "fixvx.com", "www.fixvx.com",
    };

    private readonly HttpClient _http;
    private readonly bool _skipDnsCheck;

    public LinkMetadataFetcher()
        : this(new HttpClientHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
            AutomaticDecompression = DecompressionMethods.All,
        }, skipDnsCheck: false)
    {
    }

    internal LinkMetadataFetcher(HttpMessageHandler handler, bool skipDnsCheck = true)
    {
        _http = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = DefaultTimeout,
        };
        _skipDnsCheck = skipDnsCheck;
    }

    public void Dispose() => _http.Dispose();

    public static XStatusInfo ParseXStatusUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl) || !Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri))
            return new XStatusInfo(false, rawUrl?.Trim() ?? string.Empty, null, null);

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            return new XStatusInfo(false, rawUrl.Trim(), null, null);

        if (!XHosts.Contains(uri.Host))
            return new XStatusInfo(false, rawUrl.Trim(), null, null);

        var match = XStatusPathRegex.Match(uri.AbsolutePath);
        if (!match.Success)
            return new XStatusInfo(false, rawUrl.Trim(), null, null);

        var handle = match.Groups["handle"].Success ? match.Groups["handle"].Value : null;
        var statusId = match.Groups["id"].Value;
        var suffix = match.Groups["suffix"].Success ? match.Groups["suffix"].Value.ToLowerInvariant() : string.Empty;
        var canonicalPath = string.IsNullOrEmpty(handle)
            ? $"/i/web/status/{statusId}{suffix}"
            : $"/{handle}/status/{statusId}{suffix}";

        return new XStatusInfo(true, "https://x.com" + canonicalPath, handle, statusId);
    }

    public static bool IsSyntheticCompanionLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label))
            return true;
        return label.StartsWith("Forward to x-archive", StringComparison.OrdinalIgnoreCase);
    }

    public static string ExtractDomain(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return "unknown";
        var host = uri.Host.ToLowerInvariant();
        if (host.StartsWith("www.", StringComparison.Ordinal))
            host = host[4..];
        return host;
    }

    public static string FallbackTitleFromUrl(string url)
    {
        var xInfo = ParseXStatusUrl(url);
        if (xInfo.IsXStatus)
        {
            return !string.IsNullOrEmpty(xInfo.Handle)
                ? $"@{xInfo.Handle} · status {xInfo.StatusId}"
                : $"X status {xInfo.StatusId}";
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return url;

        var segments = uri.AbsolutePath
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        for (var i = segments.Length - 1; i >= 0; i--)
        {
            var seg = Uri.UnescapeDataString(segments[i]);
            seg = Regex.Replace(seg, @"\.(html?|php|aspx?|jsp)$", "", RegexOptions.IgnoreCase);
            seg = seg.Replace('-', ' ').Replace('_', ' ').Trim();
            seg = Regex.Replace(seg, @"\s+", " ");
            if (seg.Length >= 3 && !Regex.IsMatch(seg, @"^\d+$"))
                return seg.Length > 140 ? seg[..140] : seg;
        }

        return ExtractDomain(url);
    }

    public static bool IsBlockedHostOrIp(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            return true;

        var host = uri.Host.Trim().TrimEnd('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(host)
            || host == "localhost"
            || host.EndsWith(".localhost", StringComparison.Ordinal)
            || host.EndsWith(".local", StringComparison.Ordinal)
            || host.EndsWith(".internal", StringComparison.Ordinal))
        {
            return true;
        }

        if (IPAddress.TryParse(host, out var ip))
            return IsPrivateOrLoopbackIp(ip);

        return false;
    }

    public static bool IsPrivateOrLoopbackIp(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip))
            return true;

        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();

        var bytes = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork && bytes.Length == 4)
        {
            // 0.0.0.0/8, 10.0.0.0/8, 127.0.0.0/8, 169.254.0.0/16, 172.16.0.0/12, 192.168.0.0/16, 100.64.0.0/10
            if (bytes[0] == 0 || bytes[0] == 10 || bytes[0] == 127)
                return true;
            if (bytes[0] == 169 && bytes[1] == 254)
                return true;
            if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
                return true;
            if (bytes[0] == 192 && bytes[1] == 168)
                return true;
            if (bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127)
                return true;
            return false;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6 && bytes.Length == 16)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast || ip.Equals(IPAddress.IPv6Any))
                return true;
            // fc00::/7 unique local addresses
            if ((bytes[0] & 0xFE) == 0xFC)
                return true;
        }

        return false;
    }

    public async Task<FetchedLinkMetadata> FetchAsync(string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || IsBlockedHostOrIp(uri))
            return new FetchedLinkMetadata("Blocked");

        if (!_skipDnsCheck && !IPAddress.TryParse(uri.Host, out _))
        {
            try
            {
                var addresses = await Dns.GetHostAddressesAsync(uri.Host, ct);
                if (addresses.Length == 0 || addresses.Any(IsPrivateOrLoopbackIp))
                    return new FetchedLinkMetadata("Blocked");
            }
            catch
            {
                return new FetchedLinkMetadata("Failed");
            }
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.UserAgent.ParseAdd(DownloaderUtilities.DefaultUserAgent);
            req.Headers.Accept.ParseAdd("text/html,application/xhtml+xml;q=0.9,*/*;q=0.5");

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            var finalUri = resp.RequestMessage?.RequestUri ?? uri;
            if (IsBlockedHostOrIp(finalUri))
                return new FetchedLinkMetadata("Blocked");

            var code = (int)resp.StatusCode;
            if (code is 401 or 403 or 429 or 451)
                return new FetchedLinkMetadata("Blocked");
            if (!resp.IsSuccessStatusCode)
                return new FetchedLinkMetadata("Failed");

            var mediaType = resp.Content.Headers.ContentType?.MediaType;
            if (!string.IsNullOrWhiteSpace(mediaType) &&
                !mediaType.Contains("html", StringComparison.OrdinalIgnoreCase) &&
                !mediaType.Contains("xml", StringComparison.OrdinalIgnoreCase))
            {
                return new FetchedLinkMetadata("Skipped");
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            var html = await ReadBoundedStringAsync(stream, MaxResponseBytes, ct);
            if (string.IsNullOrWhiteSpace(html))
                return new FetchedLinkMetadata("Failed");

            return ParseHtmlMetadata(html, finalUri);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return new FetchedLinkMetadata("Failed");
        }
    }

    public static FetchedLinkMetadata ParseHtmlMetadata(string html, Uri baseUri)
    {
        string? ogTitle = null;
        string? twitterTitle = null;
        string? ogDesc = null;
        string? twitterDesc = null;
        string? metaDesc = null;
        string? ogImage = null;
        string? twitterImage = null;
        string? ogSiteName = null;

        foreach (Match tag in MetaTagRegex.Matches(html))
        {
            var raw = tag.Value;
            ogTitle ??= DownloaderUtilities.ExtractMetaContent(raw, "og:title");
            twitterTitle ??= DownloaderUtilities.ExtractMetaContent(raw, "twitter:title");
            ogDesc ??= DownloaderUtilities.ExtractMetaContent(raw, "og:description");
            twitterDesc ??= DownloaderUtilities.ExtractMetaContent(raw, "twitter:description");
            metaDesc ??= DownloaderUtilities.ExtractMetaContent(raw, "description");
            ogImage ??= DownloaderUtilities.ExtractMetaContent(raw, "og:image:secure_url")
                ?? DownloaderUtilities.ExtractMetaContent(raw, "og:image");
            twitterImage ??= DownloaderUtilities.ExtractMetaContent(raw, "twitter:image")
                ?? DownloaderUtilities.ExtractMetaContent(raw, "twitter:image:src");
            ogSiteName ??= DownloaderUtilities.ExtractMetaContent(raw, "og:site_name");
        }

        var title = CleanText(ogTitle ?? twitterTitle ?? DownloaderUtilities.ExtractHtmlTitle(html), 220);
        var description = CleanText(ogDesc ?? twitterDesc ?? metaDesc, 320);
        var sourceSite = CleanText(ogSiteName, 80);
        var thumbnailUrl = ResolveHttpUrl(ogImage ?? twitterImage, baseUri);

        string? canonicalUrl = null;
        var canonicalMatch = CanonicalLinkRegex.Match(html);
        if (canonicalMatch.Success)
        {
            var rawCanonical = canonicalMatch.Groups[1].Success
                ? canonicalMatch.Groups[1].Value
                : canonicalMatch.Groups[2].Value;
            canonicalUrl = ResolveHttpUrl(WebUtility.HtmlDecode(rawCanonical), baseUri);
        }

        var hasAny = !string.IsNullOrWhiteSpace(title)
            || !string.IsNullOrWhiteSpace(description)
            || !string.IsNullOrWhiteSpace(thumbnailUrl);

        return new FetchedLinkMetadata(
            Status: hasAny ? "Fetched" : "Skipped",
            Title: title,
            Description: description,
            ThumbnailUrl: thumbnailUrl,
            SourceSite: sourceSite,
            CanonicalUrl: canonicalUrl);
    }

    private static string? CleanText(string? raw, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        var decoded = WebUtility.HtmlDecode(raw);
        var collapsed = Regex.Replace(decoded, @"\s+", " ").Trim();
        if (string.IsNullOrEmpty(collapsed))
            return null;
        return collapsed.Length <= maxLen ? collapsed : collapsed[..maxLen].TrimEnd() + "…";
    }

    private static string? ResolveHttpUrl(string? raw, Uri baseUri)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        if (!Uri.TryCreate(baseUri, raw.Trim(), out var resolved))
            return null;
        if (resolved.Scheme != Uri.UriSchemeHttp && resolved.Scheme != Uri.UriSchemeHttps)
            return null;
        if (IsBlockedHostOrIp(resolved))
            return null;
        return resolved.AbsoluteUri;
    }

    private static async Task<string> ReadBoundedStringAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        var buffer = new byte[8192];
        using var ms = new MemoryStream();
        int read;
        while (ms.Length < maxBytes && (read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, maxBytes - ms.Length)), ct)) > 0)
        {
            ms.Write(buffer, 0, read);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }
}
