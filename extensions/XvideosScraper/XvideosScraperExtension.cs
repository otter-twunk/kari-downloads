using System.Net;
using System.Text.RegularExpressions;
using Cove.Core.DTOs;
using Cove.Plugins;
using Cove.Sdk;
using KariDownloads.Shared;
using KariDownloads.Shared.Access;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace XvideosScraper;

public sealed class XvideosScraperExtension : CoveExtensionBase, IScraperProvider
{
    public const string PrimaryScraperId = "karinauts.scrapers.xvideos.video";
    public const string DefaultStudioName = "XVideos";

    private static readonly string[] SupportedDomains =
    [
        "xvideos.com",
        "xvideos2.com",
        "xvideos3.com",
        "xvideos4.com",
        "xvideos5.com"
    ];

    private static readonly Regex EncodedVideoPathRegex = new(
        @"^/video\.(?<id>[a-zA-Z0-9]+)(?:/(?:[^/]+/0/|0/)?(?<slug>[^/?#]+))?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex LegacyNumericVideoPathRegex = new(
        @"^/video(?<id>\d+)(?:/(?<slug>[^/?#]+))?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex EmbedFramePathRegex = new(
        @"^/embedframe/(?<id>[a-zA-Z0-9]+)/?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ProfVideoClickPathRegex = new(
        @"^/prof-video-click/[^/]+/[^/]+/(?<id>[a-zA-Z0-9]+)(?:/(?<slug>[^/?#]+))?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SetVideoTitleRegex = new(
        @"html5player\.setVideoTitle\(\s*'(?<val>(?:\\'|[^'])*)'\s*\)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SetEncodedIdRegex = new(
        @"html5player\.setEncodedIdVideo\(\s*['""](?<id>[a-zA-Z0-9]+)['""]\s*\)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SetThumbUrl169Regex = new(
        @"html5player\.setThumbUrl169\(\s*['""](?<url>https?://[^'""]+)['""]\s*\)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SetThumbUrlRegex = new(
        @"html5player\.setThumbUrl\(\s*['""](?<url>https?://[^'""]+)['""]\s*\)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SetUploaderNameRegex = new(
        @"html5player\.setUploaderName\(\s*'(?<val>(?:\\'|[^'])*)'\s*\)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SetVideoUrlPathRegex = new(
        @"html5player\.setVideoURL\(\s*['""](?<path>/[^'""]+)['""]\s*\)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MainUploaderRegex = new(
        @"(?is)<li\b[^>]*class\s*=\s*['""][^'""]*\bmain-uploader\b[^'""]*['""][^>]*>.*?<span\b[^>]*class\s*=\s*['""][^'""]*\bname\b[^'""]*['""][^>]*>(?:\s*<span\b[^>]*>.*?</span>)*\s*(?<name>[^<]+)",
        RegexOptions.Compiled);

    private static readonly Regex ModelItemRegex = new(
        @"(?is)<li\b[^>]*class\s*=\s*['""][^'""]*\bmodel\b[^'""]*['""][^>]*>.*?<span\b[^>]*class\s*=\s*['""][^'""]*\bname\b[^'""]*['""][^>]*>(?<name>.*?)</span>",
        RegexOptions.Compiled);

    private static readonly Regex KeywordTagRegex = new(
        @"(?is)<a\b[^>]*href\s*=\s*['""]/tags/[^'""]+['""][^>]*class\s*=\s*['""][^'""]*\bis-keyword\b[^'""]*['""][^>]*>(?<tag>[^<]+)</a>",
        RegexOptions.Compiled);

    private static readonly Regex VideoDescriptionRegex = new(
        @"(?is)<p\b[^>]*class\s*=\s*['""][^'""]*\bvideo-description\b[^'""]*['""][^>]*>(?<desc>.*?)</p>",
        RegexOptions.Compiled);

    private static readonly Regex TitleSuffixRegex = new(
        @"\s*-\s*XVIDEOS(?:\.COM)?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SearchThumbBlockSplitRegex = new(
        @"(?is)(?=<div\b[^>]*class\s*=\s*['""][^'""]*\bthumb-block\b[^'""]*['""])",
        RegexOptions.Compiled);

    private static readonly Regex SearchDataEidRegex = new(
        @"data-eid\s*=\s*['""](?<eid>[a-zA-Z0-9]+)['""]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SearchTitleLinkRegex = new(
        @"(?is)<p\b[^>]*class\s*=\s*['""][^'""]*\btitle\b[^'""]*['""][^>]*>\s*<a\b[^>]*href\s*=\s*['""](?<href>[^'""]+)['""][^>]*?(?:title\s*=\s*['""](?<title>[^'""]+)['""][^>]*)?>(?<inner>.*?)</a>",
        RegexOptions.Compiled);

    private static readonly Regex SearchThumbDataSrcRegex = new(
        @"(?is)<img\b[^>]*data-src\s*=\s*['""](?<src>https?://[^'""]+)['""]",
        RegexOptions.Compiled);

    private static readonly Regex SearchThumbSrcRegex = new(
        @"(?is)<img\b[^>]*\bsrc\s*=\s*['""](?<src>https?://[^'""]+)['""]",
        RegexOptions.Compiled);

    private static readonly Regex SearchUploaderNameRegex = new(
        @"(?is)<p\b[^>]*class\s*=\s*['""][^'""]*\bmetadata\b[^'""]*['""][^>]*>.*?<span\b[^>]*class\s*=\s*['""][^'""]*\bname\b[^'""]*['""][^>]*>(?<name>.*?)</span>",
        RegexOptions.Compiled);

    private static readonly Regex DurationSpanRegex = new(
        @"(?is)<span\b[^>]*class\s*=\s*['""][^'""]*\bduration\b[^'""]*['""][^>]*>.*?</span>",
        RegexOptions.Compiled);

    private static readonly Regex HtmlTagStripRegex = new(
        @"<[^>]+>",
        RegexOptions.Compiled);

    private IServiceProvider? _services;
    private IConfiguration? _configuration;

    private static readonly ScraperDescriptor PrimaryDescriptor = new(
        PrimaryScraperId,
        "XVideos Scraper",
        ScraperEntity.Video,
        ScraperCapabilities.ByUrl | ScraperCapabilities.ByName,
        [
            "xvideos.com/*",
            "*.xvideos.com/*",
            "xvideos2.com/*",
            "xvideos3.com/*"
        ]);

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

    public IReadOnlyList<ScraperDescriptor> GetScrapers() => [PrimaryDescriptor];

    public async Task<ScrapedVideoDto?> ScrapeVideoAsync(
        ScraperRequest<VideoScrapeInput> request,
        CancellationToken ct)
    {
        var rawUrl = request.Input.Url ?? request.Input.Urls.FirstOrDefault();
        if (!IsSupportedUrl(rawUrl))
        {
            var fallbackTitle = ScraperUtilities.CleanText(request.Input.Title);
            if (!string.IsNullOrWhiteSpace(fallbackTitle))
            {
                var searchResults = await SearchVideosAsync(
                    new ScraperRequest<string>(PrimaryScraperId, fallbackTitle, request.Permissions),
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

        var sourceUrl = NormalizeVideoUrl(rawUrl!);
        var doc = await RequestExecutor.FetchDocumentAsync(
            CreateHttpClient(),
            new Uri(sourceUrl),
            AccessOperation.Metadata,
            ct,
            GetDefaultHeaders(),
            parserVersion: "xvideos-scraper-v1");

        return ParseVideoHtml(doc.Body, doc.FinalUri.AbsoluteUri, request.Input);
    }

    public async Task<IReadOnlyList<ScrapedVideoDto>> SearchVideosAsync(
        ScraperRequest<string> request,
        CancellationToken ct)
    {
        var query = request.Input?.Trim();
        if (string.IsNullOrWhiteSpace(query))
            return [];

        var searchUrl = $"https://www.xvideos.com/?k={Uri.EscapeDataString(query)}";
        var doc = await RequestExecutor.FetchDocumentAsync(
            CreateHttpClient(),
            new Uri(searchUrl),
            AccessOperation.Search,
            ct,
            GetDefaultHeaders(),
            parserVersion: "xvideos-scraper-v1");

        return ParseSearchResultsHtml(doc.Body, doc.FinalUri.AbsoluteUri);
    }

    public static bool IsSupportedUrl(string? url)
    {
        if (!DownloaderUtilities.IsHttpUrl(url) || !DownloaderUtilities.IsAnyHost(url, SupportedDomains))
            return false;

        return TryExtractVideoId(url!, out _, out _);
    }

    public static string NormalizeVideoUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            return url;

        var path = uri.AbsolutePath;

        var encodedMatch = EncodedVideoPathRegex.Match(path);
        if (encodedMatch.Success)
        {
            var id = encodedMatch.Groups["id"].Value;
            var slug = encodedMatch.Groups["slug"].Success ? encodedMatch.Groups["slug"].Value : "_";
            return $"https://www.xvideos.com/video.{id}/{slug}";
        }

        var numericMatch = LegacyNumericVideoPathRegex.Match(path);
        if (numericMatch.Success)
        {
            var id = numericMatch.Groups["id"].Value;
            var slug = numericMatch.Groups["slug"].Success ? numericMatch.Groups["slug"].Value : "_";
            return $"https://www.xvideos.com/video{id}/{slug}";
        }

        var embedMatch = EmbedFramePathRegex.Match(path);
        if (embedMatch.Success)
        {
            var id = embedMatch.Groups["id"].Value;
            return id.All(char.IsDigit)
                ? $"https://www.xvideos.com/video{id}/_"
                : $"https://www.xvideos.com/video.{id}/_";
        }

        var profMatch = ProfVideoClickPathRegex.Match(path);
        if (profMatch.Success)
        {
            var id = profMatch.Groups["id"].Value;
            var slug = profMatch.Groups["slug"].Success ? profMatch.Groups["slug"].Value : "_";
            return id.All(char.IsDigit)
                ? $"https://www.xvideos.com/video{id}/{slug}"
                : $"https://www.xvideos.com/video.{id}/{slug}";
        }

        return url;
    }

    internal static ScrapedVideoDto ParseVideoHtml(string html, string sourceUrl, VideoScrapeInput? fallbackInput = null)
    {
        var structured = ScraperUtilities.ExtractStructuredMetadata(html, DefaultStudioName);

        var playerTitle = UnescapeJsSingleQuoted(ExtractRegexGroup(html, SetVideoTitleRegex, "val"));
        var rawTitle = structured.Title
            ?? playerTitle
            ?? ScraperUtilities.ExtractMetaContent(html, "og:title")
            ?? DownloaderUtilities.ExtractHtmlTitle(html)
            ?? fallbackInput?.Title
            ?? "Untitled";

        var title = TitleSuffixRegex.Replace(rawTitle, string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(title))
            title = rawTitle.Trim();

        string? details = null;
        var descMatch = VideoDescriptionRegex.Match(html);
        if (descMatch.Success)
        {
            var cleaned = ScraperUtilities.CleanText(HtmlTagStripRegex.Replace(descMatch.Groups["desc"].Value, " "));
            if (!string.IsNullOrWhiteSpace(cleaned))
                details = cleaned;
        }

        if (string.IsNullOrWhiteSpace(details))
            details = structured.Description ?? fallbackInput?.Details;

        var date = structured.Date ?? ScraperUtilities.NormalizeIsoDate(fallbackInput?.Date);

        var code = ExtractRegexGroup(html, SetEncodedIdRegex, "id");
        if (string.IsNullOrWhiteSpace(code) && TryExtractVideoId(sourceUrl, out var urlVideoId, out _))
            code = urlVideoId;
        code ??= fallbackInput?.Code;

        var canonicalUrl = sourceUrl;
        var playerVideoPath = ExtractRegexGroup(html, SetVideoUrlPathRegex, "path");
        if (!string.IsNullOrWhiteSpace(playerVideoPath))
            canonicalUrl = "https://www.xvideos.com" + playerVideoPath;

        var imageUrl = ExtractRegexGroup(html, SetThumbUrl169Regex, "url")
            ?? structured.ImageUrl
            ?? ExtractRegexGroup(html, SetThumbUrlRegex, "url");

        var uploaderName = CleanHtmlFragment(ExtractRegexGroup(html, MainUploaderRegex, "name"))
            ?? UnescapeJsSingleQuoted(ExtractRegexGroup(html, SetUploaderNameRegex, "val"));
        var studioName = !string.IsNullOrWhiteSpace(uploaderName) ? uploaderName : DefaultStudioName;

        var performers = new List<string>();
        foreach (Match match in ModelItemRegex.Matches(html))
        {
            var name = CleanHtmlFragment(match.Groups["name"].Value);
            if (!string.IsNullOrWhiteSpace(name) && !performers.Contains(name, StringComparer.OrdinalIgnoreCase))
                performers.Add(name);
        }

        var tags = new List<string>();
        foreach (Match match in KeywordTagRegex.Matches(html))
        {
            var tag = ScraperUtilities.CleanText(WebUtility.HtmlDecode(match.Groups["tag"].Value));
            if (!string.IsNullOrWhiteSpace(tag) && !tags.Contains(tag, StringComparer.OrdinalIgnoreCase))
                tags.Add(tag);
        }

        return new ScrapedVideoDto
        {
            Title = title,
            Code = code,
            Date = date,
            Details = details,
            ImageUrl = imageUrl,
            Urls = [canonicalUrl],
            StudioName = studioName,
            PerformerNames = performers,
            TagNames = tags
        };
    }

    internal static IReadOnlyList<ScrapedVideoDto> ParseSearchResultsHtml(string html, string searchUrl)
    {
        if (string.IsNullOrWhiteSpace(html))
            return [];

        var baseUri = Uri.TryCreate(searchUrl, UriKind.Absolute, out var parsed)
            ? parsed
            : new Uri("https://www.xvideos.com/");

        var results = new List<ScrapedVideoDto>();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var chunk in SearchThumbBlockSplitRegex.Split(html))
        {
            if (!chunk.Contains("thumb-block", StringComparison.OrdinalIgnoreCase))
                continue;

            var titleMatch = SearchTitleLinkRegex.Match(chunk);
            if (!titleMatch.Success)
                continue;

            var rawHref = WebUtility.HtmlDecode(titleMatch.Groups["href"].Value.Trim());
            if (!Uri.TryCreate(baseUri, rawHref, out var resolvedUri))
                continue;

            var normalizedUrl = NormalizeVideoUrl(resolvedUri.AbsoluteUri);
            if (!IsSupportedUrl(normalizedUrl) || !seenUrls.Add(normalizedUrl))
                continue;

            var rawTitle = titleMatch.Groups["title"].Success && !string.IsNullOrWhiteSpace(titleMatch.Groups["title"].Value)
                ? WebUtility.HtmlDecode(titleMatch.Groups["title"].Value)
                : WebUtility.HtmlDecode(HtmlTagStripRegex.Replace(DurationSpanRegex.Replace(titleMatch.Groups["inner"].Value, " "), " "));

            var title = ScraperUtilities.CleanText(rawTitle);
            if (string.IsNullOrWhiteSpace(title))
                continue;

            var code = ExtractRegexGroup(chunk, SearchDataEidRegex, "eid");
            if (string.IsNullOrWhiteSpace(code) && TryExtractVideoId(normalizedUrl, out var idFromUrl, out _))
                code = idFromUrl;

            var imageUrl = ExtractRegexGroup(chunk, SearchThumbDataSrcRegex, "src");
            if (string.IsNullOrWhiteSpace(imageUrl))
            {
                var fallbackSrc = ExtractRegexGroup(chunk, SearchThumbSrcRegex, "src");
                if (!string.IsNullOrWhiteSpace(fallbackSrc)
                    && !fallbackSrc.Contains("lightbox-blank.gif", StringComparison.OrdinalIgnoreCase))
                {
                    imageUrl = fallbackSrc;
                }
            }

            var uploader = CleanHtmlFragment(ExtractRegexGroup(chunk, SearchUploaderNameRegex, "name"));

            results.Add(new ScrapedVideoDto
            {
                Title = title,
                Code = code,
                ImageUrl = imageUrl,
                Urls = [normalizedUrl],
                StudioName = !string.IsNullOrWhiteSpace(uploader) ? uploader : DefaultStudioName
            });

            if (results.Count >= 30)
                break;
        }

        return results;
    }

    private static bool TryExtractVideoId(string url, out string videoId, out bool isLegacyNumeric)
    {
        videoId = string.Empty;
        isLegacyNumeric = false;

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        var path = uri.AbsolutePath;

        var encodedMatch = EncodedVideoPathRegex.Match(path);
        if (encodedMatch.Success)
        {
            videoId = encodedMatch.Groups["id"].Value;
            return true;
        }

        var numericMatch = LegacyNumericVideoPathRegex.Match(path);
        if (numericMatch.Success)
        {
            videoId = numericMatch.Groups["id"].Value;
            isLegacyNumeric = true;
            return true;
        }

        var embedMatch = EmbedFramePathRegex.Match(path);
        if (embedMatch.Success)
        {
            videoId = embedMatch.Groups["id"].Value;
            isLegacyNumeric = videoId.All(char.IsDigit);
            return true;
        }

        var profMatch = ProfVideoClickPathRegex.Match(path);
        if (profMatch.Success)
        {
            videoId = profMatch.Groups["id"].Value;
            isLegacyNumeric = videoId.All(char.IsDigit);
            return true;
        }

        return false;
    }

    private static string? ExtractRegexGroup(string input, Regex regex, string groupName)
    {
        var match = regex.Match(input);
        if (!match.Success)
            return null;

        var value = match.Groups[groupName].Value.Trim();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static string? UnescapeJsSingleQuoted(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var unescaped = value
            .Replace("\\'", "'", StringComparison.Ordinal)
            .Replace("\\/", "/", StringComparison.Ordinal)
            .Replace("\\\\", "\\", StringComparison.Ordinal);
        return ScraperUtilities.CleanText(WebUtility.HtmlDecode(unescaped));
    }

    private static string? CleanHtmlFragment(string? fragment)
    {
        if (string.IsNullOrWhiteSpace(fragment))
            return null;

        var stripped = HtmlTagStripRegex.Replace(fragment, " ");
        return ScraperUtilities.CleanText(WebUtility.HtmlDecode(stripped));
    }

    private static Dictionary<string, string> GetDefaultHeaders() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["User-Agent"] = DownloaderUtilities.DefaultUserAgent,
        ["Accept"] = "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8",
        ["Accept-Language"] = "en-US,en;q=0.9"
    };

    private HttpClient CreateHttpClient()
    {
        var factory = _services?.GetService<IHttpClientFactory>();
        return factory is not null
            ? factory.CreateClient(PrimaryDescriptor.Id)
            : DownloaderUtilities.CreateFallbackHttpClient();
    }
}
