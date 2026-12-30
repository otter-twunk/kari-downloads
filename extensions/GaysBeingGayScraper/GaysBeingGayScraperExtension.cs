using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cove.Core.DTOs;
using Cove.Plugins;
using Cove.Sdk;
using KariDownloads.Shared;
using KariDownloads.Shared.Access;
using Microsoft.Extensions.DependencyInjection;

namespace GaysBeingGayScraper;

public sealed class GaysBeingGayScraperExtension : CoveExtensionBase, IScraperProvider
{
    // gaysbeinggay.com sits behind a Sucuri firewall that rate-limits bursts; see SitePolicyRegistry & RequestExecutor.
    internal static readonly TimeSpan SiteRequestInterval = TimeSpan.FromSeconds(2.5);

    public const string ExtensionId = "karinauts.scrapers.gays-being-gay";
    public const string VideoScraperId = "karinauts.scrapers.gays-being-gay.video";
    public const string PerformerScraperId = "karinauts.scrapers.gays-being-gay.performer";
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

    private static readonly HashSet<string> ReservedSlugs = new(StringComparer.OrdinalIgnoreCase)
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

    private static readonly Regex PerformerPathRegex = new(
        @"^/performers?/(?<slug>[^/?#]+)/?$",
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

    private static readonly Regex SearchHeadingLinkRegex = new(
        @"<h[2-5]\b[^>]*class\s*=\s*['""][^'""]*\bpost-title\b[^'""]*['""][^>]*>\s*<a\b[^>]*href\s*=\s*['""](?<href>https?://(?:www\.)?gaysbeinggay\.com/video/[^'""]+)['""][^>]*>(?<inner>.*?)</a>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex SearchVideoLinkRegex = new(
        @"<a\b(?<attrs>[^>]*\bhref\s*=\s*['""](?<href>https?://(?:www\.)?gaysbeinggay\.com/video/[^'""]+)['""][^>]*)>(?<inner>.*?)</a>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex TitleAttrRegex = new(
        @"\btitle\s*=\s*(?:""(?<title>[^""]+)""|'(?<title>[^']+)')",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex GenericLogoRegex = new(
        @"/(?:squarelogo[a-zA-Z0-9_-]*|logo[a-zA-Z0-9_-]*|gaysbeinggay(?:-[a-zA-Z0-9_]+)?|default[a-zA-Z0-9_-]*|avatar[a-zA-Z0-9_-]*)\.(?:png|jpg|jpeg|webp)(?:\?|$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PostTagsDivRegex = new(
        @"<div\b[^>]*class\s*=\s*['""][^'""]*\bpost-tags\b[^'""]*['""][^>]*>(?<content>.*?)</div>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex PostTagsPerformerLinkRegex = new(
        @"<a\b[^>]*href\s*=\s*['""]https?://(?:www\.)?gaysbeinggay\.com/performers/[^'""]+['""][^>]*>(?<name>.*?)</a>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex SidebarFooterMenuRegex = new(
        @"<(?:nav|div|aside)\b[^>]*id\s*=\s*['""][^'""]*(?:sidebar|footer|menu)[^'""]*['""][^>]*>.*?</(?:nav|div|aside)>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex MenuUlRegex = new(
        @"<ul\b[^>]*class\s*=\s*['""][^'""]*\bmenu\b[^'""]*['""][^>]*>.*?</ul>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex JsonLdBlockRegex = new(
        @"<script\b[^>]*type\s*=\s*['""]application/ld\+json['""][^>]*>(.*?)</script>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex WpSizedImageSuffixRegex = new(
        @"-\d+x\d+\.[a-zA-Z0-9]+(?:\?|$)",
        RegexOptions.Compiled);

    private static readonly Regex ArticleBlockRegex = new(
        @"<article\b[^>]*>.*?</article>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex ArticleClassAttrRegex = new(
        @"<article\b[^>]*\bclass\s*=\s*(?:""(?<cls>[^""]+)""|'(?<cls>[^']+)')",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TitleDashSuffixRegex = new(
        @"\s*[-–—]\s*Gays\s*Being\s*Gay(?:\.com)?\b.*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TitlePipeSuffixRegex = new(
        @"\s*\|\s*Gays\s*Being\s*Gay(?:\.com)?\b.*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PerformerArchivesSuffixRegex = new(
        @"\s+Archives$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex VideoFileExtSuffixRegex = new(
        @"\.(?:mp4|m4v|mkv|mov|avi|wmv|webm|flv)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TrailingDashRegex = new(
        @"\s*[-–—]\s*$",
        RegexOptions.Compiled);

    private static readonly Regex DetailsPromo1Regex = new(
        @"\s*(?:[-–—]\s*)?(?:GaysBeingGay(?:\.com)?\s*[-–—]\s*)?Jerk to (?:the )?(?:hottest and best|best and hottest|hot) .*?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DetailsPromo2Regex = new(
        @"\s*(?:Thousands\s+of|Endless)\s+hours\s+of\s+(?:amateur|gay).*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DetailsPromo3Regex = new(
        @"\s*Stream the hottest and newest gay (?:sex and )?porn videos.*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DetailsPromo4Regex = new(
        @"\s*Creators include\b.*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TokenSplitRegex = new(
        @"[^a-z0-9]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "for", "with", "from", "his", "her", "him", "this", "that", "into", "onto", "gets", "get", "video", "part", "episode"
    };

    private IServiceProvider? _services;

    private static readonly ScraperDescriptor VideoDescriptor = new(
        VideoScraperId,
        "GaysBeingGay.com Video Scraper",
        ScraperEntity.Video,
        ScraperCapabilities.ByUrl | ScraperCapabilities.ByName,
        [
            "gaysbeinggay.com/video/",
            "www.gaysbeinggay.com/video/"
        ]);

    private static readonly ScraperDescriptor PerformerDescriptor = new(
        PerformerScraperId,
        "GaysBeingGay.com Performer Scraper",
        ScraperEntity.Performer,
        ScraperCapabilities.ByUrl,
        [
            "gaysbeinggay.com/performers/",
            "www.gaysbeinggay.com/performers/",
            "gaysbeinggay.com/performer/"
        ]);

    public override void ConfigureServices(IServiceCollection services, ExtensionContext context)
    {
    }

    public override Task InitializeAsync(IServiceProvider services, CancellationToken ct = default)
    {
        _services = services;
        KariDownloadsBridge.AttachServices(services);
        return Task.CompletedTask;
    }

    public IReadOnlyList<ScraperDescriptor> GetScrapers() => [VideoDescriptor, PerformerDescriptor];

    public async Task<ScrapedVideoDto?> ScrapeVideoAsync(
        ScraperRequest<VideoScrapeInput> request,
        CancellationToken ct)
    {
        var sourceUrl = FindFirstSupportedUrl(request.Input.Url, request.Input.Urls, IsSupportedVideoUrl);
        if (string.IsNullOrWhiteSpace(sourceUrl))
        {
            var fallbackTitle = CleanSearchQuery(request.Input.Title);
            if (!string.IsNullOrWhiteSpace(fallbackTitle))
            {
                var searchResults = await SearchVideosAsync(
                    new ScraperRequest<string>(VideoScraperId, fallbackTitle, request.Permissions),
                    ct);

                var resolvedUrl = searchResults.FirstOrDefault()?.Urls.FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(resolvedUrl))
                {
                    return await ScrapeVideoAsync(
                        new ScraperRequest<VideoScrapeInput>(
                            request.ScraperId,
                            new VideoScrapeInput
                            {
                                Url = resolvedUrl,
                                Title = fallbackTitle,
                                Code = request.Input.Code,
                                Date = request.Input.Date,
                                Details = request.Input.Details
                            },
                            request.Permissions),
                        ct);
                }
            }

            return null;
        }

        var normalizedUrl = NormalizeVideoUrl(sourceUrl);
        if (!IsAllowedHost(normalizedUrl, request.Permissions))
            return null;

        var client = CreateHttpClient();

        if (Uri.TryCreate(normalizedUrl, UriKind.Absolute, out var uri))
        {
            if (QueryPostIdRegex.Match(uri.Query) is { Success: true } queryIdMatch)
            {
                var apiUrl = $"https://gaysbeinggay.com/wp-json/wp/v2/video/{queryIdMatch.Groups["id"].Value}?_embed=1";
                var apiDoc = await FetchDocumentAsync(client, apiUrl, AccessOperation.Metadata, ct);
                return ParseVideoWpJson(apiDoc.Body, normalizedUrl, request.Input);
            }

            if (WpJsonVideoRegex.IsMatch(uri.AbsolutePath))
            {
                var jsonDoc = await FetchDocumentAsync(client, normalizedUrl, AccessOperation.Metadata, ct);
                return ParseVideoWpJson(jsonDoc.Body, normalizedUrl, request.Input);
            }
        }

        ValidatedDocument? pageDoc = null;
        var isNotFound = false;
        try
        {
            pageDoc = await FetchDocumentAsync(client, normalizedUrl, AccessOperation.Metadata, ct);
            isNotFound = Is404Html(pageDoc.Body)
                || pageDoc.FinalUri.AbsolutePath.Contains("/page-404/", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (AccessWire.TryRead(ex, out var af) && af?.Kind == AccessKind.ContentUnavailable)
        {
            isNotFound = true;
        }

        if (isNotFound)
        {
            var fallbackTitle = CleanSearchQuery(request.Input.Title);
            if (string.IsNullOrWhiteSpace(fallbackTitle))
                fallbackTitle = ExtractSearchTermsFromUrl(sourceUrl);

            if (!string.IsNullOrWhiteSpace(fallbackTitle))
            {
                var requestedCode = ExtractCode(normalizedUrl, null) ?? request.Input.Code;
                var searchResults = await SearchVideosAsync(
                    new ScraperRequest<string>(VideoScraperId, fallbackTitle, request.Permissions),
                    ct);

                var bestCandidate = searchResults
                    .Select(c => new
                    {
                        Candidate = c,
                        Url = c.Urls.FirstOrDefault(),
                        Score = ScoreRecoveryCandidate(requestedCode, fallbackTitle, c.Code, c.Title, c.Urls.FirstOrDefault() ?? string.Empty)
                    })
                    .Where(x => !string.IsNullOrWhiteSpace(x.Url)
                        && !string.Equals(x.Url, normalizedUrl, StringComparison.OrdinalIgnoreCase)
                        && x.Score >= 0.6)
                    .OrderByDescending(x => x.Score)
                    .FirstOrDefault();

                if (bestCandidate?.Url != null)
                {
                    return await ScrapeVideoAsync(
                        new ScraperRequest<VideoScrapeInput>(
                            request.ScraperId,
                            new VideoScrapeInput
                            {
                                Url = bestCandidate.Url,
                                Title = fallbackTitle,
                                Code = request.Input.Code,
                                Date = request.Input.Date,
                                Details = request.Input.Details
                            },
                            request.Permissions),
                        ct);
                }
            }

            return null;
        }

        var html = pageDoc!.Body;
        var parsedFromHtml = ParseVideoHtml(html, normalizedUrl, request.Input);

        // Avoid burning a second Sucuri-rate-limited WP-JSON request on every recent upload
        // (most recent gaysbeinggay.com posts have empty video_tag/video_category in WordPress).
        // Only enrich from WP-JSON when HTML lacked core metadata (title or both date & image).
        var needsApiEnrichment = string.Equals(parsedFromHtml.Title, "GaysBeingGay Video", StringComparison.Ordinal)
            || (string.IsNullOrWhiteSpace(parsedFromHtml.Date) && string.IsNullOrWhiteSpace(parsedFromHtml.ImageUrl));

        if (needsApiEnrichment)
        {
            var wpJsonUrl = ExtractWpJsonUrl(html, normalizedUrl);
            if (!string.IsNullOrWhiteSpace(wpJsonUrl) && IsAllowedHost(wpJsonUrl, request.Permissions))
            {
                try
                {
                    var apiDoc = await FetchDocumentAsync(client, wpJsonUrl, AccessOperation.Metadata, ct);
                    var parsedFromApi = ParseVideoWpJson(apiDoc.Body, normalizedUrl, request.Input);
                    return MergeVideoResults(parsedFromHtml, parsedFromApi);
                }
                catch (Exception ex) when (!IsBarrierException(ex))
                {
                    // Fall back to HTML-only result
                }
            }
        }

        return parsedFromHtml;
    }

    public async Task<IReadOnlyList<ScrapedVideoDto>> SearchVideosAsync(
        ScraperRequest<string> request,
        CancellationToken ct)
    {
        var query = CleanSearchQuery(request.Input);
        if (string.IsNullOrWhiteSpace(query))
            return [];

        var searchApiUrl = $"https://gaysbeinggay.com/wp-json/wp/v2/search?subtype=video&per_page=20&search={Uri.EscapeDataString(query)}";
        if (!IsAllowedHost(searchApiUrl, request.Permissions))
            return [];

        var client = CreateHttpClient();

        try
        {
            var jsonDoc = await FetchDocumentAsync(client, searchApiUrl, AccessOperation.Search, ct);
            return ParseSearchApiJson(jsonDoc.Body);
        }
        catch (Exception ex) when (!IsBarrierException(ex) || (AccessWire.TryRead(ex, out var af) && af?.Kind == AccessKind.ContentUnavailable))
        {
            var searchHtmlUrl = $"https://gaysbeinggay.com/?s={Uri.EscapeDataString(query)}";
            var htmlDoc = await FetchDocumentAsync(client, searchHtmlUrl, AccessOperation.Search, ct);
            return ParseSearchHtml(htmlDoc.Body, searchHtmlUrl);
        }
    }

    public async Task<ScrapedPerformerDto?> ScrapePerformerAsync(
        ScraperRequest<PerformerScrapeInput> request,
        CancellationToken ct)
    {
        var sourceUrl = FindFirstSupportedUrl(request.Input.Url, request.Input.Urls, IsSupportedPerformerUrl);
        if (string.IsNullOrWhiteSpace(sourceUrl))
            return null;

        var normalizedUrl = NormalizePerformerUrl(sourceUrl);
        if (!IsAllowedHost(normalizedUrl, request.Permissions))
            return null;

        var doc = await FetchDocumentAsync(CreateHttpClient(), normalizedUrl, AccessOperation.Metadata, ct);
        return ParsePerformerHtml(doc.Body, normalizedUrl, request.Input);
    }

    public static bool IsSupportedVideoUrl(string? url)
    {
        if (!DownloaderUtilities.IsHttpUrl(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        if (!DownloaderUtilities.IsAnyHost(uri.ToString(), SupportedDomains))
            return false;

        var videoMatch = VideoPathRegex.Match(uri.AbsolutePath);
        if (videoMatch.Success && !ReservedSlugs.Contains(videoMatch.Groups["slug"].Value))
            return true;

        if (WpJsonVideoRegex.IsMatch(uri.AbsolutePath))
            return true;

        return QueryPostIdRegex.IsMatch(uri.Query);
    }

    public static bool IsSupportedPerformerUrl(string? url)
    {
        if (!DownloaderUtilities.IsHttpUrl(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        if (!DownloaderUtilities.IsAnyHost(uri.ToString(), SupportedDomains))
            return false;

        var match = PerformerPathRegex.Match(uri.AbsolutePath);
        return match.Success && !ReservedSlugs.Contains(match.Groups["slug"].Value);
    }

    public static string NormalizeVideoUrl(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            return url;

        var match = VideoPathRegex.Match(uri.AbsolutePath);
        if (match.Success && !ReservedSlugs.Contains(match.Groups["slug"].Value))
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

        return uri.ToString();
    }

    public static string NormalizePerformerUrl(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            return url;

        var match = PerformerPathRegex.Match(uri.AbsolutePath);
        if (match.Success && !ReservedSlugs.Contains(match.Groups["slug"].Value))
            return $"https://gaysbeinggay.com/performers/{match.Groups["slug"].Value}/";

        if (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
            return new UriBuilder(uri) { Scheme = Uri.UriSchemeHttps, Port = -1 }.Uri.AbsoluteUri;

        return uri.ToString();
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

    internal static ScrapedVideoDto ParseVideoHtml(string html, string pageUrl, VideoScrapeInput? fallbackInput = null)
    {
        var articleHtml = ExtractPrimaryArticleHtml(html);

        var rawTitle = DownloaderUtilities.ExtractFirstMatch(articleHtml, @"(?is)<h1[^>]*>(.*?)</h1>")
            ?? ExtractJsonLdVideoName(html)
            ?? DownloaderUtilities.ExtractMetaContent(html, "og:title")
            ?? DownloaderUtilities.ExtractHtmlTitle(html);

        var title = CleanTitle(rawTitle)
            ?? fallbackInput?.Title
            ?? "GaysBeingGay Video";

        var rawDate = DownloaderUtilities.ExtractFirstRawMatch(articleHtml, @"(?is)<time\b[^>]*datetime\s*=\s*['""]([^'""]+)['""]")
            ?? ExtractJsonLdVideoDate(html)
            ?? DownloaderUtilities.ExtractMetaContent(html, "article:published_time")
            ?? DownloaderUtilities.ExtractMetaContent(html, "og:updated_time");
        var date = ScraperUtilities.NormalizeIsoDate(rawDate) ?? fallbackInput?.Date;

        var rawDetails = ExtractRawArticleDescription(articleHtml)
            ?? DownloaderUtilities.ExtractMetaContent(html, "og:description")
            ?? DownloaderUtilities.ExtractMetaContent(html, "description")
            ?? fallbackInput?.Details;

        var performers = ExtractPerformersFromHtml(articleHtml);

        var tags = new List<string>();
        foreach (Match match in CategoryLinkRegex.Matches(articleHtml))
        {
            var name = ScraperUtilities.CleanText(match.Groups["name"].Value);
            if (!string.IsNullOrWhiteSpace(name))
                tags.Add(name);
        }

        if (performers.Count == 0 || tags.Count == 0)
            ExtractArticleClassTerms(articleHtml, performers, tags);

        var cleanedDetails = CleanDetails(rawDetails, title);
        var imageUrl = ExtractVideoThumbnail(html);
        var code = ExtractCode(pageUrl, html) ?? fallbackInput?.Code;

        return new ScrapedVideoDto
        {
            SourceScraperId = VideoScraperId,
            Title = title,
            Code = code,
            Date = date,
            Details = cleanedDetails,
            ImageUrl = imageUrl,
            StudioName = DefaultStudioName,
            PerformerNames = ScraperUtilities.DeduplicateStrings(performers),
            TagNames = ScraperUtilities.DeduplicateStrings(tags),
            Urls = [pageUrl]
        };
    }

    internal static ScrapedVideoDto ParseVideoWpJson(string json, string fallbackPageUrl, VideoScrapeInput? fallbackInput = null)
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
            ?? fallbackInput?.Title
            ?? "GaysBeingGay Video";

        var date = ScraperUtilities.NormalizeIsoDate(TryGetJsonString(root, "date") ?? TryGetJsonString(root, "date_gmt"))
            ?? fallbackInput?.Date;

        var rawContent = TryGetRenderedText(root, "content")
            ?? TryGetRenderedText(root, "excerpt")
            ?? fallbackInput?.Details;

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

        string? code = null;
        if (root.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.Number)
            code = idProp.GetInt64().ToString(CultureInfo.InvariantCulture);
        code ??= ExtractCode(pageUrl, null) ?? fallbackInput?.Code;

        return new ScrapedVideoDto
        {
            SourceScraperId = VideoScraperId,
            Title = title,
            Code = code,
            Date = date,
            Details = cleanedDetails,
            ImageUrl = imageUrl,
            StudioName = DefaultStudioName,
            PerformerNames = ScraperUtilities.DeduplicateStrings(performers),
            TagNames = ScraperUtilities.DeduplicateStrings(tags),
            Urls = [pageUrl]
        };
    }

    internal static IReadOnlyList<ScrapedVideoDto> ParseSearchApiJson(string json)
    {
        var results = new List<ScrapedVideoDto>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return results;

        foreach (var item in doc.RootElement.EnumerateArray())
        {
            var rawTitle = TryGetJsonString(item, "title");
            var title = CleanTitle(rawTitle);
            var url = TryGetJsonString(item, "url");

            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(url) || !IsSupportedVideoUrl(url))
                continue;

            string? code = null;
            if (item.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.Number)
                code = idProp.GetInt64().ToString(CultureInfo.InvariantCulture);
            code ??= ExtractCode(url, null);

            string? imageUrl = null;
            if (item.TryGetProperty("_embedded", out var embedded) && embedded.ValueKind == JsonValueKind.Object
                && embedded.TryGetProperty("wp:featuredmedia", out var mediaList) && mediaList.ValueKind == JsonValueKind.Array
                && mediaList.GetArrayLength() > 0)
            {
                imageUrl = TryGetJsonString(mediaList[0], "source_url");
            }
            if (IsGenericLogo(imageUrl))
                imageUrl = null;

            results.Add(new ScrapedVideoDto
            {
                SourceScraperId = VideoScraperId,
                Title = title,
                Code = code,
                ImageUrl = imageUrl,
                StudioName = DefaultStudioName,
                Urls = [NormalizeVideoUrl(url)]
            });
        }

        return results;
    }

    internal static IReadOnlyList<ScrapedVideoDto> ParseSearchHtml(string html, string baseSearchUrl)
    {
        _ = baseSearchUrl;
        var results = new List<ScrapedVideoDto>();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var articleMatches = ArticleBlockRegex.Matches(html);
        if (articleMatches.Count > 0)
        {
            foreach (Match art in articleMatches)
            {
                var content = art.Value;

                string? href = null;
                string? title = null;

                var headingMatch = SearchHeadingLinkRegex.Match(content);
                if (headingMatch.Success)
                {
                    href = headingMatch.Groups["href"].Value.Trim();
                    title = CleanTitle(ScraperUtilities.CleanText(headingMatch.Groups["inner"].Value));
                }

                if (string.IsNullOrWhiteSpace(href) || string.IsNullOrWhiteSpace(title))
                {
                    var linkMatch = SearchVideoLinkRegex.Match(content);
                    if (linkMatch.Success)
                    {
                        href ??= linkMatch.Groups["href"].Value.Trim();
                        if (string.IsNullOrWhiteSpace(title))
                        {
                            var attrTitle = TitleAttrRegex.Match(linkMatch.Groups["attrs"].Value);
                            if (attrTitle.Success)
                                title = CleanTitle(ScraperUtilities.CleanText(attrTitle.Groups["title"].Value));
                        }
                        if (string.IsNullOrWhiteSpace(title))
                            title = CleanTitle(ScraperUtilities.CleanText(linkMatch.Groups["inner"].Value));
                    }
                }

                if (string.IsNullOrWhiteSpace(href) || string.IsNullOrWhiteSpace(title))
                    continue;

                var normalized = NormalizeVideoUrl(href);
                if (!IsSupportedVideoUrl(normalized) || !seenUrls.Add(normalized))
                    continue;

                var imgMatch = Regex.Match(content, @"<img\b[^>]*\b(?:src|data-src)\s*=\s*['""](?<url>https?://[^'""\s<>]+)['""]", RegexOptions.IgnoreCase);
                string? imageUrl = null;
                if (imgMatch.Success)
                {
                    imageUrl = imgMatch.Groups["url"].Value.Trim();
                    if (IsGenericLogo(imageUrl))
                        imageUrl = null;
                }

                var rawDate = DownloaderUtilities.ExtractFirstRawMatch(content, @"(?is)<time\b[^>]*datetime\s*=\s*['""]([^'""]+)['""]");
                var date = ScraperUtilities.NormalizeIsoDate(rawDate);

                results.Add(new ScrapedVideoDto
                {
                    SourceScraperId = VideoScraperId,
                    Title = title,
                    Code = ExtractCode(normalized, content),
                    Date = date,
                    ImageUrl = imageUrl,
                    StudioName = DefaultStudioName,
                    Urls = [normalized]
                });
            }
        }

        if (results.Count == 0)
        {
            foreach (Match match in SearchVideoLinkRegex.Matches(html))
            {
                var href = match.Groups["href"].Value.Trim();
                var normalized = NormalizeVideoUrl(href);
                if (!IsSupportedVideoUrl(normalized) || !seenUrls.Add(normalized))
                    continue;

                var title = CleanTitle(ScraperUtilities.CleanText(match.Groups["inner"].Value));
                if (string.IsNullOrWhiteSpace(title))
                {
                    var attrTitle = TitleAttrRegex.Match(match.Groups["attrs"].Value);
                    if (attrTitle.Success)
                        title = CleanTitle(ScraperUtilities.CleanText(attrTitle.Groups["title"].Value));
                }

                if (string.IsNullOrWhiteSpace(title))
                    continue;

                results.Add(new ScrapedVideoDto
                {
                    SourceScraperId = VideoScraperId,
                    Title = title,
                    Code = ExtractCode(normalized, null),
                    StudioName = DefaultStudioName,
                    Urls = [normalized]
                });
            }
        }

        return results;
    }

    internal static ScrapedPerformerDto ParsePerformerHtml(string html, string pageUrl, PerformerScrapeInput? fallbackInput = null)
    {
        var rawTitle = DownloaderUtilities.ExtractFirstMatch(html, @"(?is)<h1[^>]*>(.*?)</h1>")
            ?? DownloaderUtilities.ExtractMetaContent(html, "og:title")
            ?? DownloaderUtilities.ExtractHtmlTitle(html);

        var name = CleanTitle(rawTitle);
        if (!string.IsNullOrWhiteSpace(name))
            name = PerformerArchivesSuffixRegex.Replace(name, string.Empty).Trim();

        name = ScraperUtilities.CleanText(name) ?? fallbackInput?.Name ?? "Unknown";

        var imageUrl = DownloaderUtilities.ExtractMetaContent(html, "og:image");
        if (IsGenericLogo(imageUrl))
            imageUrl = null;

        var description = DownloaderUtilities.ExtractMetaContent(html, "og:description")
            ?? fallbackInput?.Details;

        return new ScrapedPerformerDto
        {
            SourceScraperId = PerformerScraperId,
            Name = name,
            Gender = "Male",
            Details = CleanDetails(description, name),
            ImageUrl = imageUrl,
            Urls = [pageUrl]
        };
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

    private static ScrapedVideoDto MergeVideoResults(ScrapedVideoDto primary, ScrapedVideoDto secondary)
    {
        var primaryImage = !IsGenericLogo(primary.ImageUrl) ? primary.ImageUrl : null;
        var secondaryImage = !IsGenericLogo(secondary.ImageUrl) ? secondary.ImageUrl : null;

        return new ScrapedVideoDto
        {
            SourceScraperId = VideoScraperId,
            Title = !string.IsNullOrWhiteSpace(primary.Title) && primary.Title != "GaysBeingGay Video" ? primary.Title : secondary.Title,
            Code = primary.Code ?? secondary.Code,
            Date = primary.Date ?? secondary.Date,
            Details = !string.IsNullOrWhiteSpace(primary.Details) ? primary.Details : secondary.Details,
            ImageUrl = primaryImage ?? secondaryImage,
            StudioName = DefaultStudioName,
            PerformerNames = primary.PerformerNames.Count > 0 ? primary.PerformerNames : secondary.PerformerNames,
            TagNames = primary.TagNames.Count > 0 ? primary.TagNames : secondary.TagNames,
            Urls = primary.Urls.Count > 0 ? primary.Urls : secondary.Urls
        };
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
            var stripped = PostTagsDivRegex.Replace(contentMatch.Groups["inner"].Value, string.Empty);
            var cleaned = ScraperUtilities.CleanText(stripped);
            if (!string.IsNullOrWhiteSpace(cleaned))
                return cleaned;
        }

        return null;
    }

    private static List<string> ExtractPerformersFromHtml(string html)
    {
        var performers = new List<string>();

        var postTagsMatch = PostTagsDivRegex.Match(html);
        if (postTagsMatch.Success)
        {
            var content = postTagsMatch.Groups["content"].Value;
            foreach (Match match in PostTagsPerformerLinkRegex.Matches(content))
            {
                var name = ScraperUtilities.CleanText(match.Groups["name"].Value);
                if (!IsIgnoredPerformerName(name))
                    performers.Add(name!);
            }

            if (performers.Count > 0)
                return ScraperUtilities.DeduplicateStrings(performers);
        }

        var searchScope = SidebarFooterMenuRegex.Replace(html, string.Empty);
        searchScope = MenuUlRegex.Replace(searchScope, string.Empty);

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
        var jsonLdMatches = JsonLdBlockRegex.Matches(html);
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
        foreach (Match match in JsonLdBlockRegex.Matches(html))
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

                var fullSize = candidateUrls.FirstOrDefault(u => !WpSizedImageSuffixRegex.IsMatch(u));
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
        var match = ArticleBlockRegex.Match(html);
        return match.Success ? match.Value : html;
    }

    public static string CleanSearchQuery(string? rawQuery)
    {
        var cleaned = ScraperUtilities.CleanText(rawQuery);
        if (string.IsNullOrWhiteSpace(cleaned))
            return string.Empty;

        cleaned = TitleDashSuffixRegex.Replace(cleaned, string.Empty);
        cleaned = TitlePipeSuffixRegex.Replace(cleaned, string.Empty);
        cleaned = VideoFileExtSuffixRegex.Replace(cleaned, string.Empty);
        cleaned = TrailingDashRegex.Replace(cleaned, string.Empty);

        return ScraperUtilities.CleanText(cleaned) ?? string.Empty;
    }

    private static string? CleanTitle(string? rawTitle)
    {
        var cleaned = CleanSearchQuery(rawTitle);
        return string.IsNullOrWhiteSpace(cleaned) ? null : cleaned;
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

        text = DetailsPromo1Regex.Replace(text, string.Empty);
        text = DetailsPromo2Regex.Replace(text, string.Empty);
        text = DetailsPromo3Regex.Replace(text, string.Empty);
        text = DetailsPromo4Regex.Replace(text, string.Empty);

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
            if (pathMatch.Success && !ReservedSlugs.Contains(pathMatch.Groups["slug"].Value))
            {
                var slug = pathMatch.Groups["slug"].Value;
                return $"https://gaysbeinggay.com/wp-json/wp/v2/video?slug={Uri.EscapeDataString(slug)}&_embed=1";
            }
        }

        return null;
    }

    private static string AppendEmbedQuery(string url)
        => url.Contains('?') ? $"{url}&_embed=1" : $"{url}?_embed=1";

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
        if (!pathMatch.Success || ReservedSlugs.Contains(pathMatch.Groups["slug"].Value))
            return null;

        var slug = Uri.UnescapeDataString(pathMatch.Groups["slug"].Value);
        slug = Regex.Replace(slug, @"^\d+-+", string.Empty);
        slug = Regex.Replace(slug, @"-\d+(?:-\d+)*$", string.Empty);

        var terms = slug.Replace('-', ' ').Replace('_', ' ').Trim();
        return string.IsNullOrWhiteSpace(terms) ? null : terms;
    }

    private static string? FindFirstSupportedUrl(
        string? primaryUrl,
        IEnumerable<string>? candidateUrls,
        Func<string?, bool> predicate)
    {
        if (predicate(primaryUrl))
            return primaryUrl;

        if (candidateUrls != null)
        {
            foreach (var url in candidateUrls)
            {
                if (predicate(url))
                    return url;
            }
        }

        return null;
    }

    private static bool IsAllowedHost(string url, ScraperPermissions? permissions)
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

    private HttpClient CreateHttpClient()
    {
        var factory = _services?.GetService<IHttpClientFactory>();
        return factory != null ? factory.CreateClient(VideoScraperId) : ScraperUtilities.CreateFallbackHttpClient();
    }
}
