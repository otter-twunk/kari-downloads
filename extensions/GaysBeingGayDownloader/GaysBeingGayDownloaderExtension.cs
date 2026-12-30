using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cove.Core.DTOs;
using Cove.Plugins;
using Cove.Sdk;
using KariDownloads.Shared;
using KariDownloads.Shared.Access;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace GaysBeingGayDownloader;

public sealed class GaysBeingGayDownloaderExtension : CoveExtensionBase, IDownloaderProvider
{
    // gaysbeinggay.com sits behind a Sucuri firewall that rate-limits bursts; see SitePolicyRegistry & RequestExecutor.
    internal static readonly TimeSpan SiteRequestInterval = TimeSpan.FromSeconds(2.5);

    public const string ExtensionId = "karinauts.downloaders.gays-being-gay";
    public const string PrimaryDownloaderId = "karinauts.downloaders.gays-being-gay.video";
    public const string DefaultStudioName = "GaysBeingGay";

    private static readonly string[] SupportedDomains =
    [
        "gaysbeinggay.com"
    ];

    private static readonly HashSet<string> IgnoredPerformerNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "featured",
        "trending",
        "popular",
        "new",
        "latest"
    };

    private static readonly HashSet<string> ReservedVideoSlugs = new(StringComparer.OrdinalIgnoreCase)
    {
        "page",
        "feed",
        "embed"
    };

    private static readonly Regex VideoPathRegex = new(
        @"^/video/(?<slug>[^/?#]+)(?:/embed)?/?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex WpJsonVideoRegex = new(
        @"^/wp-json/wp/v2/video/(?<id>\d+)/?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex QueryPostIdRegex = new(
        @"(?:^\?|&)(?:p|video_id)=(?<id>\d+)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex VideopackUrlRegex = new(
        @"\[videopack\]\s*(?<url>https?:/+[^\s\[\]""'<>]+)\s*\[/videopack\]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HtmlMediaTagRegex = new(
        @"<(?:video|source)\b(?<attrs>[^>]*)/?>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex SrcAttrRegex = new(
        @"\bsrc\s*=\s*(?:""(?<url>https?:/+[^""\s<>]+)""|'(?<url>https?:/+[^'\s<>]+)')",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DataResAttrRegex = new(
        @"\b(?:data-res|label|title)\s*=\s*(?:""(?<res>[^""]+)""|'(?<res>[^']+)')",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TypeAttrRegex = new(
        @"\btype\s*=\s*(?:""(?<type>[^""]+)""|'(?<type>[^']+)')",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PerformerLinkRegex = new(
        @"(?is)<a\b[^>]*href\s*=\s*['""]https?://(?:www\.)?gaysbeinggay\.com/performers/[^'""]+['""][^>]*\brel\s*=\s*['""]tag['""][^>]*>(?<name>.*?)</a>" +
        @"|(?is)<a\b[^>]*\brel\s*=\s*['""]tag['""][^>]*href\s*=\s*['""]https?://(?:www\.)?gaysbeinggay\.com/performers/[^'""]+['""][^>]*>(?<name>.*?)</a>",
        RegexOptions.Compiled);

    private static readonly Regex CategoryLinkRegex = new(
        @"(?is)<a\b[^>]*href\s*=\s*['""]https?://(?:www\.)?gaysbeinggay\.com/categories/[^'""]+['""][^>]*\brel\s*=\s*['""]tag['""][^>]*>(?<name>.*?)</a>" +
        @"|(?is)<a\b[^>]*\brel\s*=\s*['""]tag['""][^>]*href\s*=\s*['""]https?://(?:www\.)?gaysbeinggay\.com/categories/[^'""]+['""][^>]*>(?<name>.*?)</a>",
        RegexOptions.Compiled);

    private static readonly Regex WpJsonLinkRegex = new(
        @"<link\b[^>]+rel\s*=\s*['""]alternate['""][^>]+type\s*=\s*['""]application/json['""][^>]+href\s*=\s*['""](?<href>https?://[^'""]+/wp-json/wp/v2/video/\d+)['""]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex GenericLogoRegex = new(
        @"/(?:squarelogo[a-zA-Z0-9_-]*|logo[a-zA-Z0-9_-]*|gaysbeinggay(?:-[a-zA-Z0-9_]+)?|default[a-zA-Z0-9_-]*|avatar[a-zA-Z0-9_-]*)\.(?:png|jpg|jpeg|webp)(?:\?|$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ArticleClassAttrRegex = new(
        @"<article\b[^>]*\bclass\s*=\s*(?:""(?<cls>[^""]+)""|'(?<cls>[^']+)')",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TokenSplitRegex = new(
        @"[^a-z0-9]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "for", "with", "from", "his", "her", "him", "this", "that", "into", "onto", "gets", "get", "video", "part", "episode"
    };

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (ResolvedMediaPage Page, DateTime Expiry)> _pageCache =
        new(StringComparer.OrdinalIgnoreCase);

    private IServiceProvider? _services;
    private IConfiguration? _configuration;

    private static readonly DownloaderDescriptor PrimaryDescriptor = new(
        PrimaryDownloaderId,
        "GaysBeingGay.com Video Downloader",
        DownloaderEntity.Video,
        [
            "https://gaysbeinggay.com/*",
            "https://*.gaysbeinggay.com/*",
            "http://gaysbeinggay.com/*",
            "http://*.gaysbeinggay.com/*"
        ],
        DownloaderCapabilities.InlineMetadata | DownloaderCapabilities.ResumeSupported);

    public override void ConfigureServices(IServiceCollection services, ExtensionContext context)
    {
        _configuration = context.Configuration;
    }

    public override Task InitializeAsync(IServiceProvider services, CancellationToken ct = default)
    {
        _services = services;
        _configuration ??= services.GetService<IConfiguration>();
        KariDownloadsBridge.AttachServices(services);
        return Task.CompletedTask;
    }

    public IReadOnlyList<DownloaderDescriptor> GetDownloaders() => [PrimaryDescriptor];

    public async Task<DownloaderUrlMatch?> MatchAsync(string url, CancellationToken ct)
    {
        if (!IsSupportedUrl(url))
            return null;

        var normalizedUrl = NormalizeSupportedUrl(url);

        // Return cached page info if already inspected; otherwise match purely from URL structure
        // without hitting gaysbeinggay.com (which sits behind a Sucuri rate-limiting firewall).
        // Full page inspection and metadata extraction happen during DownloadAsync.
        var revision = await KariDownloadsBridge.GetSiteRevisionAsync("gaysbeinggay.com", ct);
        if (_pageCache.TryGetValue($"{normalizedUrl}|{revision}", out var cached) && cached.Expiry > DateTime.UtcNow)
        {
            return new DownloaderUrlMatch(
                PrimaryDescriptor.Id,
                cached.Page.PageUrl,
                QualityOptions: null,
                Label: cached.Page.Title,
                SourceUrl: string.Equals(url, cached.Page.PageUrl, StringComparison.OrdinalIgnoreCase) ? null : url);
        }

        return new DownloaderUrlMatch(
            PrimaryDescriptor.Id,
            normalizedUrl,
            QualityOptions: null,
            Label: DeriveMatchLabel(normalizedUrl),
            SourceUrl: string.Equals(url, normalizedUrl, StringComparison.OrdinalIgnoreCase) ? null : url);
    }

    internal static string DeriveMatchLabel(string url)
    {
        var terms = ExtractSearchTermsFromUrl(url);
        if (!string.IsNullOrWhiteSpace(terms))
            return CultureInfo.InvariantCulture.TextInfo.ToTitleCase(terms);

        if (TryExtractQueryPostId(url, out var postId))
            return $"GaysBeingGay.com Video {postId}";

        return DownloaderUtilities.DeriveTitleFromUrl(url, "GaysBeingGay.com Video");
    }

    public async Task<DownloaderResult?> DownloadAsync(
        DownloaderRequest request,
        IDownloaderHost host,
        CancellationToken ct)
    {
        if (!string.Equals(request.DownloaderId, PrimaryDescriptor.Id, StringComparison.OrdinalIgnoreCase))
            return null;

        if (!IsSupportedUrl(request.Url))
            throw new InvalidOperationException($"Unsupported URL for GaysBeingGay.com Downloader: {request.Url}");

        var normalizedUrl = NormalizeSupportedUrl(request.Url);
        if (!IsAllowedHost(normalizedUrl, request.Permissions))
            throw new InvalidOperationException($"Network access to {normalizedUrl} is not permitted by downloader permissions.");

        host.ReportProgress(5.0, "Inspecting GaysBeingGay.com media page...");
        var client = CreateHttpClient(host);
        var pageInfo = await InspectPageAsync(normalizedUrl, client, ct);

        if (!Uri.TryCreate(pageInfo.MediaUrl, UriKind.Absolute, out var mediaUri))
            throw new InvalidOperationException($"Invalid media URL resolved from {normalizedUrl}: {pageInfo.MediaUrl}");

        // SSRF guard: reject private/local/reserved hosts, userinfo, non-default ports, and non-HTTP schemes.
        UrlPolicy.ValidateUri(mediaUri, allowedHosts: null, requireHttps: false);
        if (!IsAllowedHost(mediaUri.AbsoluteUri, request.Permissions))
            throw new InvalidOperationException($"Network access to resolved media host '{mediaUri.Host}' is not permitted by downloader permissions.");

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Referer"] = "https://gaysbeinggay.com/"
        };

        var extension = DownloaderUtilities.EnsureExtensionFromUrl(pageInfo.MediaUrl, ".mp4");
        var localFileName = "downloaded" + extension;

        // GaysBeingGay CDN hosts (LiteSpeed / CyberPanel-OLS) serve 206 Partial Content MP4s up to 2+ GB.
        // Parallel Range chunks with 20s idle read timeouts and mid-chunk byte-offset resume prevent
        // stalled sockets while automatically falling back to single-stream download on 200 OK or small files.
        host.ReportProgress(12.0, "Downloading MP4 from GaysBeingGay.com...");
        var localPath = await DownloaderUtilities.DownloadToTempFileParallelAsync(
            client,
            mediaUri.AbsoluteUri,
            host,
            localFileName,
            ct,
            headers: headers,
            startProgress: 12.0,
            endProgress: 92.0,
            maxConcurrency: 4,
            chunkSizeBytes: 4 * 1024 * 1024,
            idleReadTimeout: TimeSpan.FromSeconds(20));

        var finalExtension = Path.GetExtension(localPath);
        if (string.IsNullOrWhiteSpace(finalExtension))
            finalExtension = ".mp4";

        var originalFileName = DownloaderUtilities.SanitizeFileName(pageInfo.Title, "gaysbeinggay-video") + finalExtension;
        var canonicalSourceUrl = request.SourceUrl ?? pageInfo.PageUrl;

        return await MediaFinalizer.CompleteVideoAsync(
            new DownloaderResult(
                LocalPath: Path.GetFileName(localPath),
                OriginalFilename: originalFileName,
                InlineVideoMetadata: new ScrapedVideoDto
                {
                    Title = pageInfo.Title,
                    Code = pageInfo.Code,
                    Date = pageInfo.Date,
                    Details = pageInfo.Description,
                    ImageUrl = pageInfo.ImageUrl,
                    StudioName = DefaultStudioName,
                    PerformerNames = pageInfo.PerformerNames,
                    TagNames = pageInfo.TagNames,
                    Urls = [canonicalSourceUrl]
                }),
            host,
            FfmpegLocator.Resolve(_configuration, ExtensionId),
            ct,
            requestUrl: request.Url);
    }

    public static bool IsSupportedUrl(string? url)
    {
        if (!DownloaderUtilities.IsHttpUrl(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        if (!DownloaderUtilities.IsAnyHost(uri.ToString(), SupportedDomains))
            return false;

        var videoMatch = VideoPathRegex.Match(uri.AbsolutePath);
        if (videoMatch.Success && !ReservedVideoSlugs.Contains(videoMatch.Groups["slug"].Value))
            return true;

        if (WpJsonVideoRegex.IsMatch(uri.AbsolutePath))
            return true;

        if (uri.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)
            || uri.AbsolutePath.EndsWith(".m4v", StringComparison.OrdinalIgnoreCase)
            || uri.AbsolutePath.EndsWith(".webm", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return QueryPostIdRegex.IsMatch(uri.Query);
    }

    public static string NormalizeSupportedUrl(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            return url;

        if (DownloaderUtilities.IsHost(uri, "gaysbeinggay.com"))
        {
            var match = VideoPathRegex.Match(uri.AbsolutePath);
            if (match.Success && !ReservedVideoSlugs.Contains(match.Groups["slug"].Value))
            {
                var slug = match.Groups["slug"].Value;
                return $"https://gaysbeinggay.com/video/{slug}/";
            }

            var wpMatch = WpJsonVideoRegex.Match(uri.AbsolutePath);
            if (wpMatch.Success)
                return $"https://gaysbeinggay.com/wp-json/wp/v2/video/{wpMatch.Groups["id"].Value}";

            if (QueryPostIdRegex.Match(uri.Query) is { Success: true } qm)
                return $"https://gaysbeinggay.com/?post_type=video&p={qm.Groups["id"].Value}";

            if (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
                return new UriBuilder(uri) { Scheme = Uri.UriSchemeHttps, Port = -1 }.Uri.AbsoluteUri;
        }

        return uri.ToString();
    }

    internal async Task<ResolvedMediaPage> InspectPageAsync(string url, HttpClient client, CancellationToken ct)
    {
        var revision = await KariDownloadsBridge.GetSiteRevisionAsync("gaysbeinggay.com", ct);
        var cacheKey = $"{url}|{revision}";
        if (_pageCache.TryGetValue(cacheKey, out var cached) && cached.Expiry > DateTime.UtcNow)
            return cached.Page;

        var uri = new Uri(url);

        if (uri.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)
            || uri.AbsolutePath.EndsWith(".m4v", StringComparison.OrdinalIgnoreCase)
            || uri.AbsolutePath.EndsWith(".webm", StringComparison.OrdinalIgnoreCase))
        {
            var fallbackTitle = DownloaderUtilities.DeriveTitleFromUrl(url, DefaultStudioName);
            var directPage = new ResolvedMediaPage(
                PageUrl: url,
                Title: fallbackTitle,
                MediaUrl: url,
                Code: null,
                Date: null,
                Description: null,
                ImageUrl: null,
                PerformerNames: [],
                TagNames: []);
            _pageCache[cacheKey] = (directPage, DateTime.UtcNow.AddMinutes(10));
            return directPage;
        }

        // Route ?p=<id> / ?post_type=video&p=<id> directly to WP REST API to avoid an extra 301 hop through Sucuri.
        if (QueryPostIdRegex.Match(uri.Query) is { Success: true } queryIdMatch)
        {
            var apiUrl = $"https://gaysbeinggay.com/wp-json/wp/v2/video/{queryIdMatch.Groups["id"].Value}?_embed=1";
            var apiDoc = await FetchDocumentAsync(client, apiUrl, AccessOperation.Page, ct);
            var apiPage = ParseWpJson(apiDoc.Body, url);
            CachePage(cacheKey, revision, apiPage);
            return apiPage;
        }

        if (WpJsonVideoRegex.IsMatch(uri.AbsolutePath))
        {
            var doc = await FetchDocumentAsync(client, url, AccessOperation.Page, ct);
            var jsonPage = ParseWpJson(doc.Body, url);
            CachePage(cacheKey, revision, jsonPage);
            return jsonPage;
        }

        ValidatedDocument? pageDoc = null;
        var isNotFound = false;
        try
        {
            pageDoc = await FetchDocumentAsync(client, url, AccessOperation.Page, ct);
            isNotFound = Is404Html(pageDoc.Body)
                || pageDoc.FinalUri.AbsolutePath.Contains("/page-404/", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (AccessWire.TryRead(ex, out var af) && af?.Kind == AccessKind.ContentUnavailable)
        {
            isNotFound = true;
        }

        if (isNotFound)
        {
            var recovered = await TryRecoverMovedVideoAsync(url, client, ct);
            if (recovered != null)
            {
                CachePage(cacheKey, revision, recovered);
                return recovered;
            }

            throw new InvalidOperationException($"The video at {url} has moved or is no longer available (404 Page Not Found).");
        }

        var html = pageDoc!.Body;
        var parsedHtml = ParseHtml(html, url, allowMissingMedia: true);
        if (!string.IsNullOrWhiteSpace(parsedHtml.MediaUrl))
        {
            CachePage(cacheKey, revision, parsedHtml);
            return parsedHtml;
        }

        var wpApiUrl = ExtractWpJsonUrl(html, url);
        if (!string.IsNullOrWhiteSpace(wpApiUrl))
        {
            var apiDoc = await FetchDocumentAsync(client, wpApiUrl, AccessOperation.Page, ct);
            var merged = MergeHtmlAndWpJson(parsedHtml, ParseWpJson(apiDoc.Body, url));
            CachePage(cacheKey, revision, merged);
            return merged;
        }

        throw new InvalidOperationException($"Could not locate a media stream on {url}");
    }

    private void CachePage(string cacheKey, long revision, ResolvedMediaPage page)
    {
        var expiry = DateTime.UtcNow.AddMinutes(10);
        _pageCache[cacheKey] = (page, expiry);
        var canonicalKey = $"{page.PageUrl}|{revision}";
        if (!string.Equals(canonicalKey, cacheKey, StringComparison.OrdinalIgnoreCase))
            _pageCache[canonicalKey] = (page, expiry);
    }

    private async Task<ResolvedMediaPage?> TryRecoverMovedVideoAsync(string originalUrl, HttpClient client, CancellationToken ct)
    {
        var searchTerms = ExtractSearchTermsFromUrl(originalUrl);
        if (string.IsNullOrWhiteSpace(searchTerms))
            return null;

        var requestedCode = ExtractCode(originalUrl, null);
        var searchApiUrl = $"https://gaysbeinggay.com/wp-json/wp/v2/search?subtype=video&per_page=5&search={Uri.EscapeDataString(searchTerms)}";
        try
        {
            var searchDoc = await FetchDocumentAsync(client, searchApiUrl, AccessOperation.Search, ct);
            using var doc = JsonDocument.Parse(searchDoc.Body);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
                return null;

            string? bestUrl = null;
            double bestScore = 0;

            foreach (var item in doc.RootElement.EnumerateArray())
            {
                var candidateUrl = TryGetJsonString(item, "url");
                if (string.IsNullOrWhiteSpace(candidateUrl) || !IsSupportedUrl(candidateUrl))
                    continue;

                var normalizedCandidate = NormalizeSupportedUrl(candidateUrl);
                if (string.Equals(normalizedCandidate, originalUrl, StringComparison.OrdinalIgnoreCase))
                    continue;

                var candidateTitle = TryGetJsonString(item, "title");
                var candidateCode = ExtractCode(normalizedCandidate, null);
                if (item.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.Number)
                    candidateCode ??= idProp.GetInt64().ToString(CultureInfo.InvariantCulture);

                var score = ScoreRecoveryCandidate(requestedCode, searchTerms, candidateCode, candidateTitle, normalizedCandidate);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestUrl = normalizedCandidate;
                }
            }

            if (bestUrl != null && bestScore >= 0.6)
                return await InspectPageAsync(bestUrl, client, ct);
        }
        catch (Exception ex) when (!IsBarrierException(ex))
        {
            // Fall through to 404 error
        }

        return null;
    }

    internal static double ScoreRecoveryCandidate(
        string? requestedCode,
        string requestedTerms,
        string? candidateCode,
        string? candidateTitle,
        string candidateUrl)
    {
        if (!string.IsNullOrWhiteSpace(requestedCode)
            && !string.IsNullOrWhiteSpace(candidateCode)
            && string.Equals(requestedCode, candidateCode, StringComparison.Ordinal))
        {
            return 1.0;
        }

        var reqTokens = ExtractMeaningfulTokens(requestedTerms);
        if (reqTokens.Count == 0)
            return 0.0;

        var candText = $"{ScraperUtilities.CleanText(candidateTitle)} {ExtractSearchTermsFromUrl(candidateUrl)}";
        var candTokens = ExtractMeaningfulTokens(candText);
        if (candTokens.Count == 0)
            return 0.0;

        var overlap = reqTokens.Count(candTokens.Contains);
        return (double)overlap / reqTokens.Count;
    }

    private static HashSet<string> ExtractMeaningfulTokens(string? text)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(text))
            return set;

        foreach (var part in TokenSplitRegex.Split(text))
        {
            if (part.Length >= 3 && !StopWords.Contains(part))
                set.Add(part);
        }

        return set;
    }

    internal static ResolvedMediaPage ParseHtml(string html, string pageUrl, bool allowMissingMedia = false)
    {
        var articleHtml = ExtractPrimaryArticleHtml(html);

        var rawTitle = DownloaderUtilities.ExtractFirstMatch(articleHtml, @"(?is)<h1[^>]*>(.*?)</h1>")
            ?? ExtractJsonLdVideoName(html)
            ?? DownloaderUtilities.ExtractMetaContent(html, "og:title")
            ?? DownloaderUtilities.ExtractHtmlTitle(html);

        var title = CleanTitle(rawTitle)
            ?? DownloaderUtilities.DeriveTitleFromUrl(pageUrl, DefaultStudioName);

        var rawDate = DownloaderUtilities.ExtractFirstRawMatch(articleHtml, @"(?is)<time\b[^>]*datetime\s*=\s*['""]([^'""]+)['""]")
            ?? ExtractJsonLdVideoDate(html)
            ?? DownloaderUtilities.ExtractMetaContent(html, "article:published_time")
            ?? DownloaderUtilities.ExtractMetaContent(html, "og:updated_time");
        var date = ScraperUtilities.NormalizeIsoDate(rawDate);

        var rawDetails = ExtractRawArticleDescription(articleHtml)
            ?? DownloaderUtilities.ExtractMetaContent(html, "og:description")
            ?? DownloaderUtilities.ExtractMetaContent(html, "description");

        var performers = ExtractPerformersFromHtml(articleHtml);

        var tags = new List<string>();
        foreach (Match match in CategoryLinkRegex.Matches(articleHtml))
        {
            var name = ScraperUtilities.CleanText(match.Groups["name"].Value);
            if (!string.IsNullOrWhiteSpace(name))
                tags.Add(name);
        }

        // Fall back to <article class="... categories-xxx video_tag-yyy ..."> when link containers are absent.
        if (performers.Count == 0 || tags.Count == 0)
            ExtractArticleClassTerms(articleHtml, performers, tags);

        var cleanedDetails = CleanDetails(rawDetails, title);
        var imageUrl = ExtractVideoThumbnail(html);

        var mediaUrl = ExtractGenericMediaUrl(articleHtml, pageUrl)
            ?? ExtractGenericMediaUrl(html, pageUrl);

        if (string.IsNullOrWhiteSpace(mediaUrl) && !allowMissingMedia)
            throw new InvalidOperationException($"Could not locate a direct video stream on {pageUrl}");

        return new ResolvedMediaPage(
            PageUrl: pageUrl,
            Title: title,
            MediaUrl: mediaUrl ?? string.Empty,
            Code: ExtractCode(pageUrl, html),
            Date: date,
            Description: cleanedDetails,
            ImageUrl: imageUrl,
            PerformerNames: ScraperUtilities.DeduplicateStrings(performers),
            TagNames: ScraperUtilities.DeduplicateStrings(tags));
    }

    internal static ResolvedMediaPage ParseWpJson(string json, string fallbackPageUrl)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Array)
        {
            if (root.GetArrayLength() == 0)
                throw new InvalidOperationException($"Empty WordPress video response for {fallbackPageUrl}");
            root = root[0];
        }

        var pageUrl = TryGetJsonString(root, "link") ?? fallbackPageUrl;
        var rawTitle = TryGetRenderedText(root, "title");
        var title = CleanTitle(rawTitle)
            ?? DownloaderUtilities.DeriveTitleFromUrl(pageUrl, DefaultStudioName);

        var date = ScraperUtilities.NormalizeIsoDate(TryGetJsonString(root, "date") ?? TryGetJsonString(root, "date_gmt"));
        var rawContent = TryGetRenderedText(root, "content") ?? TryGetRenderedText(root, "excerpt");

        var performers = new List<string>();
        var tags = new List<string>();

        ExtractEmbeddedTerms(root, performers, tags);

        if ((performers.Count == 0 || tags.Count == 0)
            && root.TryGetProperty("class_list", out var classList)
            && classList.ValueKind == JsonValueKind.Array)
        {
            var needPerformers = performers.Count == 0;
            var needTags = tags.Count == 0;
            foreach (var item in classList.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                    continue;
                var cls = item.GetString() ?? string.Empty;
                if (needTags && cls.StartsWith("categories-", StringComparison.OrdinalIgnoreCase))
                {
                    tags.Add(FormatTaxonomySlug(cls["categories-".Length..]));
                }
                else if (needPerformers && cls.StartsWith("video_tag-", StringComparison.OrdinalIgnoreCase))
                {
                    var performer = FormatTaxonomySlug(cls["video_tag-".Length..]);
                    if (!IsIgnoredPerformerName(performer))
                        performers.Add(performer);
                }
            }
        }

        string? imageUrl = null;
        if (root.TryGetProperty("_embedded", out var embedded) && embedded.ValueKind == JsonValueKind.Object
            && embedded.TryGetProperty("wp:featuredmedia", out var mediaList) && mediaList.ValueKind == JsonValueKind.Array
            && mediaList.GetArrayLength() > 0)
        {
            imageUrl = TryGetJsonString(mediaList[0], "source_url");
        }

        if (IsGenericLogo(imageUrl))
            imageUrl = null;

        var cleanedDetails = CleanDetails(rawContent, title);
        var playbacks = TryGetJsonString(root, "playbacks") ?? string.Empty;
        var mediaUrl = ExtractMediaUrlFromPlaybacks(playbacks, pageUrl)
            ?? ExtractGenericMediaUrl(rawContent ?? string.Empty, pageUrl)
            ?? throw new InvalidOperationException($"WordPress video payload did not contain a playback URL for {pageUrl}");

        string? code = null;
        if (root.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.Number)
            code = idProp.GetInt64().ToString(CultureInfo.InvariantCulture);
        code ??= ExtractCode(pageUrl, null);

        return new ResolvedMediaPage(
            PageUrl: pageUrl,
            Title: title,
            MediaUrl: mediaUrl,
            Code: code,
            Date: date,
            Description: cleanedDetails,
            ImageUrl: imageUrl,
            PerformerNames: ScraperUtilities.DeduplicateStrings(performers),
            TagNames: ScraperUtilities.DeduplicateStrings(tags));
    }

    internal static string? NormalizeMediaUrl(string? candidate, string? baseUrl = null)
    {
        if (string.IsNullOrWhiteSpace(candidate))
            return null;

        var cleaned = WebUtility.HtmlDecode(candidate).Replace(@"\/", "/").Trim();
        if (string.IsNullOrWhiteSpace(cleaned))
            return null;

        // Repair malformed single-slash scheme seen on some gaysbeinggay.com posts
        // (e.g. "https:/p.justthegays.plus/gbg/12.26/mig/176832v.mp4").
        cleaned = Regex.Replace(cleaned, @"^(https?:)/(?!/)", "$1//", RegexOptions.IgnoreCase);

        if (cleaned.StartsWith("//", StringComparison.Ordinal))
            cleaned = "https:" + cleaned;

        if (Uri.TryCreate(cleaned, UriKind.Absolute, out var absolute))
            return absolute.ToString();

        if (!string.IsNullOrWhiteSpace(baseUrl)
            && Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri)
            && Uri.TryCreate(baseUri, cleaned, out var relative))
        {
            return relative.ToString();
        }

        return null;
    }

    private static string? ExtractGenericMediaUrl(string html, string pageUrl)
    {
        var playbacksUrl = ExtractMediaUrlFromPlaybacks(html, pageUrl);
        if (!string.IsNullOrWhiteSpace(playbacksUrl))
            return playbacksUrl;

        var bestSourceUrl = ExtractBestHtmlSourceUrl(html, pageUrl);
        if (!string.IsNullOrWhiteSpace(bestSourceUrl))
            return bestSourceUrl;

        foreach (var metaProp in new[] { "og:video:secure_url", "og:video:url", "og:video" })
        {
            var metaVal = DownloaderUtilities.ExtractMetaContent(html, metaProp);
            if (!string.IsNullOrWhiteSpace(metaVal)
                && Regex.IsMatch(metaVal, @"\.(?:mp4|m4v|webm)(?:\?|$)", RegexOptions.IgnoreCase))
            {
                return NormalizeMediaUrl(metaVal, pageUrl);
            }
        }

        var rawMp4 = DownloaderUtilities.ExtractFirstRawMatch(
            html,
            @"(https?:/+[^'""<>\s\\]+\.(?:mp4|m4v)(?:\?[^'""<>\s\\]+)?)");

        return NormalizeMediaUrl(rawMp4, pageUrl);
    }

    internal static string? ExtractBestHtmlSourceUrl(string html, string pageUrl)
    {
        string? bestUrl = null;
        int bestScore = int.MinValue;

        foreach (Match tagMatch in HtmlMediaTagRegex.Matches(html))
        {
            var attrs = tagMatch.Groups["attrs"].Value;
            var srcMatch = SrcAttrRegex.Match(attrs);
            if (!srcMatch.Success)
                continue;

            var normalized = NormalizeMediaUrl(srcMatch.Groups["url"].Value, pageUrl);
            if (string.IsNullOrWhiteSpace(normalized))
                continue;

            var typeAttr = TypeAttrRegex.Match(attrs) is { Success: true } tm ? tm.Groups["type"].Value : string.Empty;
            var isVideoExt = Regex.IsMatch(normalized, @"\.(?:mp4|m4v|webm)(?:\?|$)", RegexOptions.IgnoreCase);
            var isVideoMime = typeAttr.StartsWith("video/", StringComparison.OrdinalIgnoreCase);
            if (!isVideoExt && !isVideoMime)
                continue;

            var resAttr = DataResAttrRegex.Match(attrs) is { Success: true } rm ? rm.Groups["res"].Value : string.Empty;
            var score = ScoreVideoSource(normalized, resAttr, typeAttr);
            if (score > bestScore)
            {
                bestScore = score;
                bestUrl = normalized;
            }
        }

        return bestUrl;
    }

    private static int ScoreVideoSource(string url, string resLabel, string mimeType)
    {
        var score = 0;

        if (resLabel.Equals("full", StringComparison.OrdinalIgnoreCase)
            || resLabel.Equals("original", StringComparison.OrdinalIgnoreCase)
            || resLabel.Equals("source", StringComparison.OrdinalIgnoreCase))
        {
            score += 5000;
        }
        else if (Regex.Match(resLabel, @"(?<p>\d{3,4})\s*p?", RegexOptions.IgnoreCase) is { Success: true } resNum
            && int.TryParse(resNum.Groups["p"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedP))
        {
            score += parsedP;
        }
        else if (resLabel.Contains("4k", StringComparison.OrdinalIgnoreCase))
        {
            score += 2160;
        }
        else if (resLabel.Contains("hd", StringComparison.OrdinalIgnoreCase))
        {
            score += 1080;
        }

        if (mimeType.Contains("mp4", StringComparison.OrdinalIgnoreCase)
            || url.Contains(".mp4", StringComparison.OrdinalIgnoreCase))
        {
            score += 100;
        }

        return score;
    }

    private static string? ExtractMediaUrlFromPlaybacks(string text, string? pageUrl = null)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var normalized = text.Replace(@"\/", "/");
        var match = VideopackUrlRegex.Match(normalized);
        if (match.Success)
            return NormalizeMediaUrl(match.Groups["url"].Value, pageUrl);

        return null;
    }

    private static void ExtractArticleClassTerms(string articleHtml, List<string> performers, List<string> tags)
    {
        var classMatch = ArticleClassAttrRegex.Match(articleHtml);
        if (!classMatch.Success)
            return;

        var needPerformers = performers.Count == 0;
        var needTags = tags.Count == 0;
        foreach (var cls in classMatch.Groups["cls"].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (needTags && cls.StartsWith("categories-", StringComparison.OrdinalIgnoreCase))
            {
                tags.Add(FormatTaxonomySlug(cls["categories-".Length..]));
            }
            else if (needPerformers && cls.StartsWith("video_tag-", StringComparison.OrdinalIgnoreCase))
            {
                var performer = FormatTaxonomySlug(cls["video_tag-".Length..]);
                if (!IsIgnoredPerformerName(performer))
                    performers.Add(performer);
            }
        }
    }

    private static void ExtractEmbeddedTerms(JsonElement root, List<string> performers, List<string> tags)
    {
        if (!root.TryGetProperty("_embedded", out var embedded) || embedded.ValueKind != JsonValueKind.Object)
            return;
        if (!embedded.TryGetProperty("wp:term", out var termGroups) || termGroups.ValueKind != JsonValueKind.Array)
            return;

        foreach (var group in termGroups.EnumerateArray())
        {
            if (group.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var term in group.EnumerateArray())
            {
                if (term.ValueKind != JsonValueKind.Object)
                    continue;

                var taxonomy = TryGetJsonString(term, "taxonomy");
                var name = ScraperUtilities.CleanText(TryGetJsonString(term, "name"));
                if (string.IsNullOrWhiteSpace(name))
                    continue;

                if (string.Equals(taxonomy, "categories", StringComparison.OrdinalIgnoreCase))
                {
                    tags.Add(name);
                }
                else if (string.Equals(taxonomy, "video_tag", StringComparison.OrdinalIgnoreCase)
                    && !IsIgnoredPerformerName(name))
                {
                    performers.Add(name);
                }
            }
        }
    }

    private static string? ExtractWpJsonUrl(string html, string pageUrl)
    {
        var linkMatch = WpJsonLinkRegex.Match(html);
        if (linkMatch.Success)
        {
            var raw = WebUtility.HtmlDecode(linkMatch.Groups["href"].Value).Trim();
            return AppendEmbedQuery(raw);
        }

        if (Uri.TryCreate(pageUrl, UriKind.Absolute, out var uri))
        {
            var pathMatch = VideoPathRegex.Match(uri.AbsolutePath);
            if (pathMatch.Success && !ReservedVideoSlugs.Contains(pathMatch.Groups["slug"].Value))
            {
                var slug = pathMatch.Groups["slug"].Value;
                return $"https://gaysbeinggay.com/wp-json/wp/v2/video?slug={Uri.EscapeDataString(slug)}&_embed=1";
            }
        }

        return null;
    }

    private static string AppendEmbedQuery(string url)
        => url.Contains('?') ? $"{url}&_embed=1" : $"{url}?_embed=1";

    private static ResolvedMediaPage MergeHtmlAndWpJson(ResolvedMediaPage htmlPage, ResolvedMediaPage apiPage)
    {
        var htmlImage = !IsGenericLogo(htmlPage.ImageUrl) ? htmlPage.ImageUrl : null;
        var apiImage = !IsGenericLogo(apiPage.ImageUrl) ? apiPage.ImageUrl : null;

        return new ResolvedMediaPage(
            PageUrl: htmlPage.PageUrl,
            Title: !string.IsNullOrWhiteSpace(apiPage.Title) ? apiPage.Title : htmlPage.Title,
            MediaUrl: !string.IsNullOrWhiteSpace(htmlPage.MediaUrl) ? htmlPage.MediaUrl : apiPage.MediaUrl,
            Code: htmlPage.Code ?? apiPage.Code,
            Date: htmlPage.Date ?? apiPage.Date,
            Description: !string.IsNullOrWhiteSpace(htmlPage.Description) ? htmlPage.Description : apiPage.Description,
            ImageUrl: htmlImage ?? apiImage,
            PerformerNames: htmlPage.PerformerNames.Count > 0 ? htmlPage.PerformerNames : apiPage.PerformerNames,
            TagNames: htmlPage.TagNames.Count > 0 ? htmlPage.TagNames : apiPage.TagNames);
    }

    private static bool IsIgnoredPerformerName(string? name)
        => string.IsNullOrWhiteSpace(name) || IgnoredPerformerNames.Contains(name.Trim());

    private static bool IsGenericLogo(string? imageUrl)
    {
        if (string.IsNullOrWhiteSpace(imageUrl))
            return true;

        if (imageUrl.Contains("gravatar.com", StringComparison.OrdinalIgnoreCase))
            return true;

        return GenericLogoRegex.IsMatch(imageUrl);
    }

    private static string? ExtractRawArticleDescription(string articleHtml)
    {
        var pMatch = DownloaderUtilities.ExtractFirstMatch(
            articleHtml,
            @"(?is)<div\b[^>]*class\s*=\s*['""][^'""]*\b(?:post-content|entry-content)\b[^'""]*['""][^>]*>.*?<p>(.*?)</p>");
        if (!string.IsNullOrWhiteSpace(pMatch))
            return pMatch;

        var contentMatch = Regex.Match(
            articleHtml,
            @"(?is)<div\b[^>]*class\s*=\s*['""][^'""]*\b(?:post-content|entry-content)\b[^'""]*['""][^>]*>(?<inner>.*?)</div>");
        if (contentMatch.Success)
        {
            var stripped = Regex.Replace(
                contentMatch.Groups["inner"].Value,
                @"(?is)<div\b[^>]*class\s*=\s*['""][^'""]*\bpost-tags\b[^'""]*['""][^>]*>.*?</div>",
                string.Empty);
            var cleaned = ScraperUtilities.CleanText(stripped);
            if (!string.IsNullOrWhiteSpace(cleaned))
                return cleaned;
        }

        return null;
    }

    private static List<string> ExtractPerformersFromHtml(string html)
    {
        var performers = new List<string>();

        var postTagsMatch = Regex.Match(
            html,
            @"(?is)<div\b[^>]*class\s*=\s*['""][^'""]*\bpost-tags\b[^'""]*['""][^>]*>(?<content>.*?)</div>");

        if (postTagsMatch.Success)
        {
            var content = postTagsMatch.Groups["content"].Value;
            foreach (Match match in Regex.Matches(
                content,
                @"(?is)<a\b[^>]*href\s*=\s*['""]https?://(?:www\.)?gaysbeinggay\.com/performers/[^'""]+['""][^>]*>(?<name>.*?)</a>"))
            {
                var name = ScraperUtilities.CleanText(match.Groups["name"].Value);
                if (!IsIgnoredPerformerName(name))
                    performers.Add(name!);
            }

            if (performers.Count > 0)
                return ScraperUtilities.DeduplicateStrings(performers);
        }

        var searchScope = Regex.Replace(html, @"(?is)<(?:nav|div|aside)\b[^>]*id\s*=\s*['""][^'""]*(?:sidebar|footer|menu)[^'""]*['""][^>]*>.*?</(?:nav|div|aside)>", string.Empty);
        searchScope = Regex.Replace(searchScope, @"(?is)<ul\b[^>]*class\s*=\s*['""][^'""]*\bmenu\b[^'""]*['""][^>]*>.*?</ul>", string.Empty);

        foreach (Match match in PerformerLinkRegex.Matches(searchScope))
        {
            var rawTag = match.Value;
            if (rawTag.Contains("menu-item", StringComparison.OrdinalIgnoreCase)
                || rawTag.Contains("menu-title", StringComparison.OrdinalIgnoreCase)
                || rawTag.Contains("menu-icon", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var name = ScraperUtilities.CleanText(match.Groups["name"].Value);
            if (!IsIgnoredPerformerName(name))
                performers.Add(name!);
        }

        return ScraperUtilities.DeduplicateStrings(performers);
    }

    private static string? ExtractVideoThumbnail(string html)
    {
        var jsonLdMatches = Regex.Matches(html, @"(?is)<script\b[^>]*type\s*=\s*['""]application/ld\+json['""][^>]*>(.*?)</script>");
        foreach (Match match in jsonLdMatches)
        {
            var json = match.Groups[1].Value.Trim();
            if (string.IsNullOrWhiteSpace(json))
                continue;

            try
            {
                using var doc = JsonDocument.Parse(json);
                var thumb = FindThumbnailInJsonLd(doc.RootElement);
                if (!string.IsNullOrWhiteSpace(thumb) && !IsGenericLogo(thumb))
                    return thumb;
            }
            catch
            {
                // Continue checking other JSON-LD blocks
            }
        }

        var ogImage = DownloaderUtilities.ExtractMetaContent(html, "og:image");
        if (!string.IsNullOrWhiteSpace(ogImage) && !IsGenericLogo(ogImage))
            return ogImage;

        var twitterImage = DownloaderUtilities.ExtractMetaContent(html, "twitter:image");
        if (!string.IsNullOrWhiteSpace(twitterImage) && !IsGenericLogo(twitterImage))
            return twitterImage;

        var poster = DownloaderUtilities.ExtractFirstRawMatch(html, @"(?is)<video\b[^>]*\bposter\s*=\s*['""](?<poster>https?://[^'""]+)['""]");
        if (!string.IsNullOrWhiteSpace(poster) && !IsGenericLogo(poster))
            return poster;

        var wpPostImage = DownloaderUtilities.ExtractFirstRawMatch(html, @"(?is)<img\b[^>]*\bclass\s*=\s*['""][^'""]*\bwp-post-image\b[^'""]*['""][^>]*\bsrc\s*=\s*['""](?<src>https?://[^'""]+)['""]")
            ?? DownloaderUtilities.ExtractFirstRawMatch(html, @"(?is)<img\b[^>]*\bsrc\s*=\s*['""](?<src>https?://[^'""]+)['""][^>]*\bclass\s*=\s*['""][^'""]*\bwp-post-image\b[^'""]*['""]");
        if (!string.IsNullOrWhiteSpace(wpPostImage) && !IsGenericLogo(wpPostImage))
            return wpPostImage;

        return null;
    }

    private static string? ExtractJsonLdVideoName(string html)
        => ExtractJsonLdVideoProperty(html, "name");

    private static string? ExtractJsonLdVideoDate(string html)
        => ExtractJsonLdVideoProperty(html, "datePublished") ?? ExtractJsonLdVideoProperty(html, "uploadDate");

    private static string? ExtractJsonLdVideoProperty(string html, string propertyName)
    {
        var jsonLdMatches = Regex.Matches(html, @"(?is)<script\b[^>]*type\s*=\s*['""]application/ld\+json['""][^>]*>(.*?)</script>");
        foreach (Match match in jsonLdMatches)
        {
            var json = match.Groups[1].Value.Trim();
            if (string.IsNullOrWhiteSpace(json))
                continue;

            try
            {
                using var doc = JsonDocument.Parse(json);
                var val = FindVideoObjectProperty(doc.RootElement, propertyName);
                if (!string.IsNullOrWhiteSpace(val))
                    return val;
            }
            catch
            {
                // Ignore malformed JSON-LD blocks
            }
        }

        return null;
    }

    private static string? FindVideoObjectProperty(JsonElement element, string propertyName)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                var found = FindVideoObjectProperty(item, propertyName);
                if (!string.IsNullOrWhiteSpace(found))
                    return found;
            }
            return null;
        }

        if (element.ValueKind != JsonValueKind.Object)
            return null;

        if (element.TryGetProperty("@graph", out var graph) && graph.ValueKind == JsonValueKind.Array)
        {
            var found = FindVideoObjectProperty(graph, propertyName);
            if (!string.IsNullOrWhiteSpace(found))
                return found;
        }

        if (element.TryGetProperty("@type", out var typeProp)
            && typeProp.ValueKind == JsonValueKind.String
            && string.Equals(typeProp.GetString(), "VideoObject", StringComparison.OrdinalIgnoreCase))
        {
            return TryGetJsonString(element, propertyName);
        }

        return null;
    }

    private static string? FindThumbnailInJsonLd(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                var found = FindThumbnailInJsonLd(item);
                if (!string.IsNullOrWhiteSpace(found))
                    return found;
            }
            return null;
        }

        if (element.ValueKind != JsonValueKind.Object)
            return null;

        if (element.TryGetProperty("@graph", out var graph) && graph.ValueKind == JsonValueKind.Array)
        {
            var found = FindThumbnailInJsonLd(graph);
            if (!string.IsNullOrWhiteSpace(found))
                return found;
        }

        if (element.TryGetProperty("thumbnailUrl", out var thumbProp))
        {
            if (thumbProp.ValueKind == JsonValueKind.String)
            {
                var str = thumbProp.GetString();
                if (!string.IsNullOrWhiteSpace(str) && !IsGenericLogo(str))
                    return str;
            }
            else if (thumbProp.ValueKind == JsonValueKind.Array)
            {
                var candidateUrls = new List<string>();
                foreach (var item in thumbProp.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        var url = item.GetString();
                        if (!string.IsNullOrWhiteSpace(url) && !IsGenericLogo(url))
                            candidateUrls.Add(url);
                    }
                }

                var fullSize = candidateUrls.FirstOrDefault(u => !Regex.IsMatch(u, @"-\d+x\d+\.[a-zA-Z0-9]+(?:\?|$)"));
                var candidate = fullSize ?? candidateUrls.FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(candidate))
                    return candidate;
            }
        }

        if (element.TryGetProperty("image", out var imageProp))
        {
            if (imageProp.ValueKind == JsonValueKind.String)
            {
                var str = imageProp.GetString();
                if (!string.IsNullOrWhiteSpace(str) && !IsGenericLogo(str))
                    return str;
            }
            else if (imageProp.ValueKind == JsonValueKind.Object
                && imageProp.TryGetProperty("url", out var urlProp)
                && urlProp.ValueKind == JsonValueKind.String)
            {
                var str = urlProp.GetString();
                if (!string.IsNullOrWhiteSpace(str) && !IsGenericLogo(str))
                    return str;
            }
        }

        return null;
    }

    private static string ExtractPrimaryArticleHtml(string html)
    {
        var match = Regex.Match(html, @"(?is)<article\b[^>]*>.*?</article>");
        return match.Success ? match.Value : html;
    }

    private static string? CleanTitle(string? rawTitle)
    {
        var cleaned = ScraperUtilities.CleanText(rawTitle);
        if (string.IsNullOrWhiteSpace(cleaned))
            return null;

        cleaned = Regex.Replace(cleaned, @"\s*[-–—]\s*GaysBeingGay(?:\.com)?\b.*$", string.Empty, RegexOptions.IgnoreCase);
        cleaned = Regex.Replace(cleaned, @"\s*\|\s*GaysBeingGay(?:\.com)?\b.*$", string.Empty, RegexOptions.IgnoreCase);
        return ScraperUtilities.CleanText(cleaned);
    }

    private static string? CleanDetails(string? rawDetails, string? title)
    {
        var text = ScraperUtilities.CleanText(rawDetails);
        if (string.IsNullOrWhiteSpace(text))
            return null;

        if (!string.IsNullOrWhiteSpace(title))
        {
            var escapedTitle = Regex.Escape(title);
            text = Regex.Replace(
                text,
                $@"^{escapedTitle}\s*[-–—]\s*GaysBeingGay(?:\.com)?\s*(?:\|\s*GaysBeingGay(?:\.com)?\s*)?[-–—]\s*",
                string.Empty,
                RegexOptions.IgnoreCase);

            text = Regex.Replace(
                text,
                $@"^Watch\s+{escapedTitle}\s+online\s+on\s+GaysBeingGay(?:\.com)?\.?$",
                string.Empty,
                RegexOptions.IgnoreCase);
        }

        text = Regex.Replace(
            text,
            @"\s*(?:[-–—]\s*)?(?:GaysBeingGay(?:\.com)?\s*[-–—]\s*)?Jerk to (?:the )?(?:hottest and best|best and hottest|hot) .*?$",
            string.Empty,
            RegexOptions.IgnoreCase);
        text = Regex.Replace(
            text,
            @"\s*(?:Thousands\s+of|Endless)\s+hours\s+of\s+(?:amateur|gay).*$",
            string.Empty,
            RegexOptions.IgnoreCase);
        text = Regex.Replace(
            text,
            @"\s*Stream the hottest and newest gay (?:sex and )?porn videos.*$",
            string.Empty,
            RegexOptions.IgnoreCase);
        text = Regex.Replace(
            text,
            @"\s*Creators include\b.*$",
            string.Empty,
            RegexOptions.IgnoreCase);

        return ScraperUtilities.CleanText(text);
    }

    private static string FormatTaxonomySlug(string slug)
    {
        var withoutNumericSuffix = Regex.Replace(slug, @"-\d{4,}$", string.Empty);
        var words = withoutNumericSuffix.Split('-', StringSplitOptions.RemoveEmptyEntries);
        return CultureInfo.InvariantCulture.TextInfo.ToTitleCase(string.Join(' ', words));
    }

    private static string? ExtractCode(string pageUrl, string? html)
    {
        if (Uri.TryCreate(pageUrl, UriKind.Absolute, out var uri))
        {
            var pathMatch = VideoPathRegex.Match(uri.AbsolutePath);
            if (pathMatch.Success)
            {
                var slug = pathMatch.Groups["slug"].Value;
                var leadingId = Regex.Match(slug, @"^(\d+)-");
                if (leadingId.Success)
                    return leadingId.Groups[1].Value;
            }

            if (QueryPostIdRegex.Match(uri.Query) is { Success: true } qm)
                return qm.Groups["id"].Value;
        }

        if (!string.IsNullOrWhiteSpace(html))
        {
            var postIdMatch = Regex.Match(html, @"\bpost-(?<id>\d+)\b");
            if (postIdMatch.Success)
                return postIdMatch.Groups["id"].Value;

            var playerWrapMatch = Regex.Match(html, @"data-player-wrap-id\s*=\s*['""](?<id>\d+)['""]", RegexOptions.IgnoreCase);
            if (playerWrapMatch.Success)
                return playerWrapMatch.Groups["id"].Value;

            var apiMatch = WpJsonLinkRegex.Match(html);
            if (apiMatch.Success)
            {
                var idMatch = Regex.Match(apiMatch.Groups["href"].Value, @"/video/(?<id>\d+)");
                if (idMatch.Success)
                    return idMatch.Groups["id"].Value;
            }
        }

        return null;
    }

    private static bool TryExtractQueryPostId(string? url, out string postId)
    {
        postId = string.Empty;
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        var m = QueryPostIdRegex.Match(uri.Query);
        if (!m.Success)
            return false;

        postId = m.Groups["id"].Value;
        return true;
    }

    private static string? TryGetJsonString(JsonElement element, string propertyName)
    {
        if (element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(propertyName, out var prop)
            && prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString();
        }

        return null;
    }

    private static string? TryGetRenderedText(JsonElement element, string propertyName)
    {
        if (element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(propertyName, out var prop)
            && prop.ValueKind == JsonValueKind.Object)
        {
            return TryGetJsonString(prop, "rendered");
        }

        return null;
    }

    public static bool Is404Html(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
            return true;

        if (html.Contains("/page-404/", StringComparison.OrdinalIgnoreCase))
            return true;

        if (Regex.IsMatch(html, @"<title>\s*404\b", RegexOptions.IgnoreCase))
            return true;

        if (Regex.IsMatch(html, @"<body\b[^>]*\bclass\s*=\s*['""][^'""]*\berror404\b", RegexOptions.IgnoreCase))
            return true;

        if (html.Contains("Page Not Found", StringComparison.OrdinalIgnoreCase)
            && (html.Contains("The video you're looking for has moved", StringComparison.OrdinalIgnoreCase)
                || html.Contains("looking for has moved", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    public static string? ExtractSearchTermsFromUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return null;

        var pathMatch = VideoPathRegex.Match(uri.AbsolutePath);
        if (!pathMatch.Success || ReservedVideoSlugs.Contains(pathMatch.Groups["slug"].Value))
            return null;

        var slug = Uri.UnescapeDataString(pathMatch.Groups["slug"].Value);
        slug = Regex.Replace(slug, @"^\d+-+", string.Empty);
        slug = Regex.Replace(slug, @"-\d+(?:-\d+)*$", string.Empty);

        var terms = slug.Replace('-', ' ').Replace('_', ' ').Trim();
        return string.IsNullOrWhiteSpace(terms) ? null : terms;
    }

    private static bool IsAllowedHost(string url, DownloaderPermissions? permissions)
    {
        if (permissions?.AllowNetworkHosts is not { Count: > 0 } allowed)
            return true;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        foreach (var host in allowed)
        {
            if (host == "*")
                return true;
            var clean = host.Trim().TrimStart('*').TrimStart('.');
            if (uri.Host.Equals(clean, StringComparison.OrdinalIgnoreCase)
                || uri.Host.EndsWith("." + clean, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static bool IsBarrierException(Exception ex)
        => ex is SiteRateLimitedException or SiteBarrierException || AccessWire.TryRead(ex, out _);

    private static Task<ValidatedDocument> FetchDocumentAsync(
        HttpClient client,
        string url,
        AccessOperation operation,
        CancellationToken ct)
    {
        return RequestExecutor.FetchDocumentAsync(
            client,
            new Uri(url),
            operation,
            ct,
            minIntervalOverride: SiteRequestInterval,
            hasRealContent: static body =>
                body.Contains("video_kgvid", StringComparison.OrdinalIgnoreCase)
                || body.Contains("kg-video-js", StringComparison.OrdinalIgnoreCase)
                || body.Contains("\"playbacks\"", StringComparison.OrdinalIgnoreCase)
                || body.Contains("\"@type\":\"VideoObject\"", StringComparison.OrdinalIgnoreCase)
                || body.Contains("post-title", StringComparison.OrdinalIgnoreCase));
    }

    private HttpClient CreateHttpClient(IDownloaderHost? host = null)
    {
        if (host != null)
            return host.HttpClients.CreateClient(PrimaryDownloaderId);

        var factory = _services?.GetService<IHttpClientFactory>();
        return factory != null ? factory.CreateClient(PrimaryDownloaderId) : DownloaderUtilities.CreateFallbackHttpClient();
    }

    internal sealed record ResolvedMediaPage(
        string PageUrl,
        string Title,
        string MediaUrl,
        string? Code,
        string? Date,
        string? Description,
        string? ImageUrl,
        List<string> PerformerNames,
        List<string> TagNames);
}
