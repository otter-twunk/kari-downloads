using System.Net;
using System.Text.RegularExpressions;
using Cove.Core.DTOs;
using Cove.Plugins;
using Cove.Sdk;
using KariDownloads.Shared;
using KariDownloads.Shared.Access;
using Microsoft.Extensions.DependencyInjection;

namespace TnaflixScraper;

public sealed class TnaflixScraperExtension : CoveExtensionBase, IScraperProvider
{
    public const string ExtensionId = "karinauts.scrapers.tnaflix";
    public const string PrimaryScraperId = "karinauts.scrapers.tnaflix.video";
    public const string DefaultStudioName = "TNAFlix";

    private static readonly Regex VideoPathRegex = new(
        @"^/(?:(?:[^/?#]+/)+video(?<id>\d+)|video/(?<pid>\d+))/?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ProfileBadgeRegex = new(
        @"(?is)<a\b[^>]*class\s*=\s*['""][^'""]*\bbadge-video-info\b[^'""]*['""][^>]*href\s*=\s*['""][^'""]*/profile/[^'""]+['""][^>]*>(?<name>.*?)</a>",
        RegexOptions.Compiled);

    private static readonly Regex PornstarLinkRegex = new(
        @"(?is)<a\b[^>]*href\s*=\s*['""](?:https?://(?:www\.)?tnaflix\.com)?/pornstars?/[^'""]+['""][^>]*>(?<name>.*?)</a>",
        RegexOptions.Compiled);

    private static readonly Regex TagBadgeRegex = new(
        @"(?is)<a\b(?<attrs>[^>]*\bclass\s*=\s*['""][^'""]*\bbadge-video\b[^'""]*['""][^>]*)>(?<name>.*?)</a>",
        RegexOptions.Compiled);

    private static readonly Regex TitleSuffixRegex = new(
        @"\s*[-|–]\s*Tnaflix(?:\.com)?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SearchLinkRegex = new(
        @"(?is)<a\b[^>]*href\s*=\s*['""](?<href>(?:https?://(?:www\.)?tnaflix\.com)?/[^'""]+/video(?<id>\d+))['""][^>]*>(?<inner>.*?)</a>",
        RegexOptions.Compiled);

    private static readonly Regex ImgSrcRegex = new(
        @"(?is)<img\b[^>]*\bsrc\s*=\s*['""](?<src>https?://[^'""]+)['""]",
        RegexOptions.Compiled);

    private static readonly Regex ImgAltRegex = new(
        @"(?is)<img\b[^>]*\balt\s*=\s*(?:""(?<alt>[^""]+)""|'(?<alt>[^']+)')",
        RegexOptions.Compiled);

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
            "TNAFlix Video",
            ScraperEntity.Video,
            ScraperCapabilities.ByUrl | ScraperCapabilities.ByName,
            [
                "www.tnaflix.com/*/video*",
                "tnaflix.com/*/video*",
                "player.tnaflix.com/video/*"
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

        var searchUrl = $"https://www.tnaflix.com/search?what={Uri.EscapeDataString(query)}";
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

        if (!DownloaderUtilities.IsHost(uri, "tnaflix.com"))
            return false;

        var m = VideoPathRegex.Match(uri.AbsolutePath);
        if (!m.Success)
            return false;

        videoId = m.Groups["id"].Success ? m.Groups["id"].Value : m.Groups["pid"].Value;
        var builder = new UriBuilder(uri) { Query = string.Empty, Fragment = string.Empty };
        canonicalUrl = builder.Uri.AbsoluteUri;
        return true;
    }

    internal static ScrapedVideoDto ParseVideoHtml(string html, string canonicalUrl, string? videoId = null)
    {
        var structured = ScraperUtilities.ExtractStructuredMetadata(html, DefaultStudioName);

        var rawTitle = structured.Title
            ?? ScraperUtilities.ExtractMetaContent(html, "og:title")
            ?? DownloaderUtilities.ExtractHtmlTitle(html)
            ?? DownloaderUtilities.DeriveTitleFromUrl(canonicalUrl, "TNAFlix Video");

        var title = TitleSuffixRegex.Replace(rawTitle, string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(title))
            title = rawTitle.Trim();

        var uploader = ProfileBadgeRegex.Match(html) is { Success: true } pm
            ? ScraperUtilities.CleanText(DownloaderUtilities.CleanHtmlFragment(pm.Groups["name"].Value))
            : null;
        var studioName = !string.IsNullOrWhiteSpace(uploader) ? uploader : DefaultStudioName;

        var performers = new List<string>(structured.PerformerNames);
        foreach (Match m in PornstarLinkRegex.Matches(html))
        {
            var name = ScraperUtilities.CleanText(DownloaderUtilities.CleanHtmlFragment(m.Groups["name"].Value));
            if (!string.IsNullOrWhiteSpace(name) && !name.Equals("Pornstars", StringComparison.OrdinalIgnoreCase))
                performers.Add(name);
        }

        var tags = new List<string>(structured.TagNames);
        foreach (Match m in TagBadgeRegex.Matches(html))
        {
            var attrs = m.Groups["attrs"].Value;
            if (attrs.Contains("badge-video-info", StringComparison.OrdinalIgnoreCase))
                continue;
            var name = ScraperUtilities.CleanText(DownloaderUtilities.CleanHtmlFragment(m.Groups["name"].Value));
            if (!string.IsNullOrWhiteSpace(name))
                tags.Add(name);
        }

        return new ScrapedVideoDto
        {
            Title = title,
            Code = videoId,
            Date = structured.Date,
            Details = structured.Description,
            ImageUrl = structured.ImageUrl ?? ScraperUtilities.ExtractMetaContent(html, "og:image"),
            StudioName = studioName,
            PerformerNames = ScraperUtilities.DeduplicateStrings(performers),
            TagNames = ScraperUtilities.DeduplicateStrings(tags),
            Urls = [canonicalUrl]
        };
    }

    internal static List<ScrapedVideoDto> ParseSearchResultsHtml(string html, int maxResults = 25)
    {
        var order = new List<string>();
        var items = new Dictionary<string, (string Id, string? Title, string? ImageUrl)>(StringComparer.OrdinalIgnoreCase);

        foreach (Match m in SearchLinkRegex.Matches(html))
        {
            var href = WebUtility.HtmlDecode(m.Groups["href"].Value).Trim();
            var fullUrl = href.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? href
                : "https://www.tnaflix.com" + href;
            var id = m.Groups["id"].Value;
            var inner = m.Groups["inner"].Value;

            var imgSrc = ImgSrcRegex.Match(inner) is { Success: true } im ? WebUtility.HtmlDecode(im.Groups["src"].Value) : null;
            var imgAlt = ImgAltRegex.Match(inner) is { Success: true } am ? ScraperUtilities.CleanText(WebUtility.HtmlDecode(am.Groups["alt"].Value)) : null;
            var textTitle = ScraperUtilities.CleanText(DownloaderUtilities.CleanHtmlFragment(inner));
            var title = !string.IsNullOrWhiteSpace(imgAlt) ? imgAlt : textTitle;

            if (items.TryGetValue(fullUrl, out var existing))
            {
                items[fullUrl] = (
                    existing.Id,
                    string.IsNullOrWhiteSpace(existing.Title) ? title : existing.Title,
                    string.IsNullOrWhiteSpace(existing.ImageUrl) ? imgSrc : existing.ImageUrl);
                continue;
            }

            if (order.Count >= maxResults)
                continue;

            order.Add(fullUrl);
            items[fullUrl] = (id, title, imgSrc);
        }

        return order.Select(u =>
        {
            var (id, t, img) = items[u];
            return new ScrapedVideoDto
            {
                Title = t ?? DownloaderUtilities.DeriveTitleFromUrl(u, "TNAFlix Video"),
                Code = id,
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
