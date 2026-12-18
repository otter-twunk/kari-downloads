using System.Net;
using System.Text.RegularExpressions;
using Cove.Core.DTOs;
using Cove.Plugins;
using Cove.Sdk;
using KariDownloads.Shared;
using KariDownloads.Shared.Access;
using Microsoft.Extensions.DependencyInjection;

namespace AllbonerScraper;

public sealed class AllbonerScraperExtension : CoveExtensionBase, IScraperProvider
{
    public const string ExtensionId = "karinauts.scrapers.allboner";
    public const string PrimaryScraperId = "karinauts.scrapers.allboner.video";
    public const string DefaultStudioName = "AllBoner";

    private static readonly Regex VideoPathRegex = new(
        @"^/(?:videos|embed)/(?<id>\d+)(?:/(?<slug>[^/?#]+))?/?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex FlashvarsBlockRegex = new(
        @"(?is)var\s+flashvars\s*=\s*\{(?<body>.*?)\}\s*;",
        RegexOptions.Compiled);

    private static readonly Regex FlashvarEntryRegex = new(
        @"(?<key>[a-zA-Z0-9_]+)\s*:\s*'(?<val>(?:\\'|[^'])*)'",
        RegexOptions.Compiled);

    private static readonly Regex SiteLinkRegex = new(
        @"(?is)<a\b[^>]*href\s*=\s*['""](?:https?://(?:www\.)?allboner\.com)?/sites/[^'""]+['""][^>]*>(?<name>.*?)</a>",
        RegexOptions.Compiled);

    private static readonly Regex SearchVideoLinkRegex = new(
        @"(?is)<a\b[^>]*href\s*=\s*['""](?<href>(?:https?://(?:www\.)?allboner\.com)?/videos/(?<id>\d+)/[^'""]+)['""][^>]*>(?<inner>.*?)</a>",
        RegexOptions.Compiled);

    private static readonly Regex TitleAttrRegex = new(
        @"\btitle\s*=\s*(?:""(?<title>[^""]+)""|'(?<title>[^']+)')",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ThumbSrcRegex = new(
        @"(?:data-original|data-src|src)\s*=\s*['""](?<src>https?://[^'""]+)['""]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TitleSuffixRegex = new(
        @"\s*[-|–]\s*AllBoner(?:\.com)?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private IServiceProvider? _services;

    public override Task InitializeAsync(IServiceProvider services, CancellationToken ct = default)
    {
        _services = services;
        KariDownloadsBridge.AttachServices(services);
        return Task.CompletedTask;
    }

    public IReadOnlyList<ScraperDescriptor> GetScrapers() =>
    [
        new ScraperDescriptor(
            PrimaryScraperId,
            "AllBoner Video",
            ScraperEntity.Video,
            ScraperCapabilities.ByUrl | ScraperCapabilities.ByName,
            [
                "allboner.com/videos/*",
                "www.allboner.com/videos/*",
                "allboner.com/embed/*",
                "www.allboner.com/embed/*"
            ])
    ];

    public bool IsSupportedUrl(string url) => TryParseVideoUrl(url, out _, out _);

    public async Task<ScrapedVideoDto?> ScrapeVideoAsync(ScraperRequest<VideoScrapeInput> request, CancellationToken ct = default)
    {
        var url = request.Input.Url ?? request.Input.Urls.FirstOrDefault();
        if (!TryParseVideoUrl(url, out var canonicalUrl, out var videoId))
            return null;

        if (!IsAllowedHost(canonicalUrl, request.Permissions))
            return null;

        var doc = await RequestExecutor.FetchDocumentAsync(CreateHttpClient(), new Uri(canonicalUrl), AccessOperation.Metadata, ct);
        return ParseVideoHtml(doc.Body, canonicalUrl, videoId);
    }

    public async Task<IReadOnlyList<ScrapedVideoDto>> SearchVideosAsync(ScraperRequest<string> request, CancellationToken ct = default)
    {
        var query = ScraperUtilities.CleanText(request.Input);
        if (string.IsNullOrWhiteSpace(query))
            return [];

        var searchUrl = $"https://www.allboner.com/search/{Uri.EscapeDataString(query)}/";
        if (!IsAllowedHost(searchUrl, request.Permissions))
            return [];

        var doc = await RequestExecutor.FetchDocumentAsync(CreateHttpClient(), new Uri(searchUrl), AccessOperation.Search, ct);
        return ParseSearchResultsHtml(doc.Body);
    }

    internal static bool TryParseVideoUrl(string? url, out string canonicalUrl, out string videoId)
    {
        canonicalUrl = string.Empty;
        videoId = string.Empty;
        if (!DownloaderUtilities.IsHttpUrl(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        if (!DownloaderUtilities.IsHost(uri, "allboner.com"))
            return false;

        var m = VideoPathRegex.Match(uri.AbsolutePath);
        if (!m.Success)
            return false;

        videoId = m.Groups["id"].Value;
        var slug = m.Groups["slug"].Success ? m.Groups["slug"].Value : null;
        canonicalUrl = string.IsNullOrWhiteSpace(slug)
            ? $"https://www.allboner.com/videos/{videoId}/"
            : $"https://www.allboner.com/videos/{videoId}/{slug}/";
        return true;
    }

    internal static ScrapedVideoDto ParseVideoHtml(string html, string canonicalUrl, string? fallbackId = null)
    {
        var structured = ScraperUtilities.ExtractStructuredMetadata(html, DefaultStudioName);
        var vars = ParseFlashvars(html);

        var rawTitle = vars.GetValueOrDefault("video_title")
            ?? structured.Title
            ?? ScraperUtilities.ExtractMetaContent(html, "og:title")
            ?? DownloaderUtilities.ExtractHtmlTitle(html)
            ?? DownloaderUtilities.DeriveTitleFromUrl(canonicalUrl, "AllBoner Video");

        var title = TitleSuffixRegex.Replace(WebUtility.HtmlDecode(rawTitle), string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(title))
            title = rawTitle.Trim();

        var code = vars.GetValueOrDefault("video_id") ?? fallbackId;
        var imageUrl = vars.GetValueOrDefault("preview_url")
            ?? structured.ImageUrl
            ?? ScraperUtilities.ExtractMetaContent(html, "og:image");

        var studioName = SiteLinkRegex.Match(html) is { Success: true } sm
            ? ScraperUtilities.CleanText(DownloaderUtilities.CleanHtmlFragment(sm.Groups["name"].Value))
            : null;
        studioName ??= DefaultStudioName;

        var performers = SplitCommaList(vars.GetValueOrDefault("video_models"))
            .Where(p => !p.Equals("pornstar", StringComparison.OrdinalIgnoreCase))
            .Concat(structured.PerformerNames);

        var tags = SplitCommaList(vars.GetValueOrDefault("video_categories"))
            .Concat(SplitCommaList(vars.GetValueOrDefault("video_tags")))
            .Concat(structured.TagNames);

        return new ScrapedVideoDto
        {
            Title = title,
            Code = code,
            Date = structured.Date,
            Details = structured.Description,
            ImageUrl = imageUrl,
            StudioName = studioName,
            PerformerNames = ScraperUtilities.DeduplicateStrings(performers),
            TagNames = ScraperUtilities.DeduplicateStrings(tags),
            Urls = [canonicalUrl]
        };
    }

    internal static List<ScrapedVideoDto> ParseSearchResultsHtml(string html, int maxResults = 25)
    {
        var results = new List<ScrapedVideoDto>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match m in SearchVideoLinkRegex.Matches(html))
        {
            var href = WebUtility.HtmlDecode(m.Groups["href"].Value).Trim();
            var fullUrl = href.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? href
                : "https://www.allboner.com" + href;

            if (!seen.Add(fullUrl))
                continue;

            var id = m.Groups["id"].Value;
            var title = TitleAttrRegex.Match(m.Value) is { Success: true } tm
                ? ScraperUtilities.CleanText(WebUtility.HtmlDecode(tm.Groups["title"].Value))
                : ScraperUtilities.CleanText(DownloaderUtilities.CleanHtmlFragment(m.Groups["inner"].Value));

            var thumb = ThumbSrcRegex.Match(m.Groups["inner"].Value) is { Success: true } im
                ? WebUtility.HtmlDecode(im.Groups["src"].Value)
                : null;

            results.Add(new ScrapedVideoDto
            {
                Title = title ?? DownloaderUtilities.DeriveTitleFromUrl(fullUrl, "AllBoner Video"),
                Code = id,
                ImageUrl = thumb,
                StudioName = DefaultStudioName,
                Urls = [fullUrl]
            });

            if (results.Count >= maxResults)
                break;
        }

        return results;
    }

    private static Dictionary<string, string> ParseFlashvars(string html)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var block = FlashvarsBlockRegex.Match(html);
        if (!block.Success)
            return result;

        foreach (Match m in FlashvarEntryRegex.Matches(block.Groups["body"].Value))
        {
            var key = m.Groups["key"].Value;
            var val = m.Groups["val"].Value.Replace("\\'", "'").Trim();
            if (!string.IsNullOrWhiteSpace(val))
                result[key] = val;
        }

        return result;
    }

    private static IEnumerable<string> SplitCommaList(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            yield break;
        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var cleaned = ScraperUtilities.CleanText(part);
            if (!string.IsNullOrWhiteSpace(cleaned))
                yield return cleaned;
        }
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

    private HttpClient CreateHttpClient()
    {
        var factory = _services?.GetService<IHttpClientFactory>();
        return factory is not null ? factory.CreateClient(ExtensionId) : ScraperUtilities.CreateFallbackHttpClient();
    }
}
