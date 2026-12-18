using System.Net;
using System.Text.RegularExpressions;
using Cove.Core.DTOs;
using Cove.Plugins;
using Cove.Sdk;
using KariDownloads.Shared;
using KariDownloads.Shared.Access;
using Microsoft.Extensions.DependencyInjection;

namespace GayforfansScraper;

public sealed class GayforfansScraperExtension : CoveExtensionBase, IScraperProvider
{
    public const string ExtensionId = "karinauts.scrapers.gayforfans";
    public const string PrimaryScraperId = "karinauts.scrapers.gayforfans.video";
    public const string DefaultStudioName = "GayForFans";

    private static readonly Regex VideoPathRegex = new(
        @"^/video/(?<slug>[^/?#]+)/?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DataPublicIdRegex = new(
        @"data-public-id\s*=\s*['""](?<id>[a-zA-Z0-9_-]+)['""]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CategoryLinkRegex = new(
        @"(?is)<a\b[^>]*href\s*=\s*['""](?:https?://(?:www\.)?gayforfans\.com)?/category/[^'""]+['""][^>]*>(?<text>.*?)</a>",
        RegexOptions.Compiled);

    private static readonly Regex SearchVideoLinkRegex = new(
        @"(?is)<a\b[^>]*href\s*=\s*['""](?<href>(?:https?://(?:www\.)?gayforfans\.com)?/video/(?<slug>[^'""/?#]+))['""][^>]*>(?<inner>.*?)</a>",
        RegexOptions.Compiled);

    private static readonly Regex ImgSrcRegex = new(
        @"(?is)<img\b[^>]*\bsrc\s*=\s*['""](?<src>https?://[^'""]+)['""]",
        RegexOptions.Compiled);

    private static readonly Regex ImgAltRegex = new(
        @"(?is)<img\b[^>]*\balt\s*=\s*(?:""(?<alt>[^""]+)""|'(?<alt>[^']+)')",
        RegexOptions.Compiled);

    private static readonly Regex DurationOnlyRegex = new(
        @"^\d{1,2}:\d{2}(?::\d{2})?(?:\s+\d{3,4}p)?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TitleSuffixRegex = new(
        @"\s*(?:\|\s*GayForFans|-\s*Watch\s+gay\s+porn\s+for\s+free\s+on\s+GayForFans\.com)\s*$",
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
            "GayForFans Video",
            ScraperEntity.Video,
            ScraperCapabilities.ByUrl | ScraperCapabilities.ByName,
            [
                "gayforfans.com/video/*",
                "www.gayforfans.com/video/*"
            ])
    ];

    public bool IsSupportedUrl(string url) => TryParseVideoUrl(url, out _, out _);

    public async Task<ScrapedVideoDto?> ScrapeVideoAsync(ScraperRequest<VideoScrapeInput> request, CancellationToken ct = default)
    {
        var url = request.Input.Url ?? request.Input.Urls.FirstOrDefault();
        if (!TryParseVideoUrl(url, out var canonicalUrl, out var slug))
            return null;

        if (!IsAllowedHost(canonicalUrl, request.Permissions))
            return null;

        var doc = await RequestExecutor.FetchDocumentAsync(CreateHttpClient(), new Uri(canonicalUrl), AccessOperation.Metadata, ct);
        return ParseVideoHtml(doc.Body, canonicalUrl, slug);
    }

    public async Task<IReadOnlyList<ScrapedVideoDto>> SearchVideosAsync(ScraperRequest<string> request, CancellationToken ct = default)
    {
        var query = ScraperUtilities.CleanText(request.Input);
        if (string.IsNullOrWhiteSpace(query))
            return [];

        var searchUrl = $"https://gayforfans.com/search?q={Uri.EscapeDataString(query)}";
        if (!IsAllowedHost(searchUrl, request.Permissions))
            return [];

        var doc = await RequestExecutor.FetchDocumentAsync(CreateHttpClient(), new Uri(searchUrl), AccessOperation.Search, ct);
        return ParseSearchResultsHtml(doc.Body);
    }

    internal static bool TryParseVideoUrl(string? url, out string canonicalUrl, out string slug)
    {
        canonicalUrl = string.Empty;
        slug = string.Empty;
        if (!DownloaderUtilities.IsHttpUrl(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        if (!DownloaderUtilities.IsHost(uri, "gayforfans.com"))
            return false;

        var m = VideoPathRegex.Match(uri.AbsolutePath);
        if (!m.Success)
            return false;

        slug = m.Groups["slug"].Value;
        canonicalUrl = $"https://gayforfans.com/video/{slug}";
        return true;
    }

    internal static ScrapedVideoDto ParseVideoHtml(string html, string canonicalUrl, string? slug = null)
    {
        var structured = ScraperUtilities.ExtractStructuredMetadata(html, DefaultStudioName);

        var publicId = DataPublicIdRegex.Match(html) is { Success: true } idMatch
            ? idMatch.Groups["id"].Value
            : slug;

        var structuredTitle = !string.Equals(structured.Title, DefaultStudioName, StringComparison.OrdinalIgnoreCase)
            ? structured.Title
            : null;

        var rawTitle = ScraperUtilities.ExtractMetaContent(html, "og:title")
            ?? structuredTitle
            ?? DownloaderUtilities.ExtractHtmlTitle(html)
            ?? DownloaderUtilities.DeriveTitleFromUrl(canonicalUrl, "GayForFans Video");

        var title = TitleSuffixRegex.Replace(rawTitle, string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(title))
            title = rawTitle.Trim();

        var tags = new List<string>(structured.TagNames);
        foreach (Match m in CategoryLinkRegex.Matches(html))
        {
            var text = ScraperUtilities.CleanText(DownloaderUtilities.CleanHtmlFragment(m.Groups["text"].Value));
            if (string.IsNullOrWhiteSpace(text) || text.StartsWith("See all", StringComparison.OrdinalIgnoreCase))
                continue;
            tags.Add(text);
        }

        return new ScrapedVideoDto
        {
            Title = title,
            Code = publicId,
            Date = structured.Date,
            Details = structured.Description,
            ImageUrl = structured.ImageUrl ?? ScraperUtilities.ExtractMetaContent(html, "og:image"),
            StudioName = DefaultStudioName,
            PerformerNames = ScraperUtilities.DeduplicateStrings(structured.PerformerNames),
            TagNames = ScraperUtilities.DeduplicateStrings(tags),
            Urls = [canonicalUrl]
        };
    }

    internal static List<ScrapedVideoDto> ParseSearchResultsHtml(string html, int maxResults = 25)
    {
        var order = new List<string>();
        var items = new Dictionary<string, (string? Title, string? ImageUrl)>(StringComparer.OrdinalIgnoreCase);

        foreach (Match m in SearchVideoLinkRegex.Matches(html))
        {
            var href = WebUtility.HtmlDecode(m.Groups["href"].Value).Trim();
            var fullUrl = href.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? href
                : "https://gayforfans.com" + href;

            var inner = m.Groups["inner"].Value;
            var imgSrc = ImgSrcRegex.Match(inner) is { Success: true } imgM ? WebUtility.HtmlDecode(imgM.Groups["src"].Value) : null;
            var imgAlt = ImgAltRegex.Match(inner) is { Success: true } altM ? ScraperUtilities.CleanText(altM.Groups["alt"].Value) : null;
            var textTitle = ScraperUtilities.CleanText(DownloaderUtilities.CleanHtmlFragment(inner));
            if (!string.IsNullOrWhiteSpace(textTitle) && DurationOnlyRegex.IsMatch(textTitle))
                textTitle = null;
            var title = !string.IsNullOrWhiteSpace(textTitle) ? textTitle : imgAlt;

            if (items.TryGetValue(fullUrl, out var existing))
            {
                items[fullUrl] = (
                    string.IsNullOrWhiteSpace(existing.Title) ? title : existing.Title,
                    string.IsNullOrWhiteSpace(existing.ImageUrl) ? imgSrc : existing.ImageUrl);
                continue;
            }

            if (order.Count >= maxResults)
                continue;

            order.Add(fullUrl);
            items[fullUrl] = (title, imgSrc);
        }

        return order.Select(u =>
        {
            var (t, img) = items[u];
            return new ScrapedVideoDto
            {
                Title = t ?? DownloaderUtilities.DeriveTitleFromUrl(u, "GayForFans Video"),
                ImageUrl = img,
                StudioName = DefaultStudioName,
                Urls = [u]
            };
        }).ToList();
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
