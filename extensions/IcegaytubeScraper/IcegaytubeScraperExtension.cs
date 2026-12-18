using System.Net;
using System.Text.RegularExpressions;
using Cove.Core.DTOs;
using Cove.Plugins;
using Cove.Sdk;
using KariDownloads.Shared;
using KariDownloads.Shared.Access;
using Microsoft.Extensions.DependencyInjection;

namespace IcegaytubeScraper;

public sealed class IcegaytubeScraperExtension : CoveExtensionBase, IScraperProvider
{
    public const string ExtensionId = "karinauts.scrapers.icegaytube";
    public const string PrimaryScraperId = "karinauts.scrapers.icegaytube.video";
    public const string DefaultStudioName = "Ice Gay Tube";

    private static readonly Regex MoviePathRegex = new(
        @"^/(?:[a-z]{2}/)?movies/(?<id>\d+)(?:/(?<slug>[^/?#]+))?/?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex VideoPosterRegex = new(
        @"(?is)<video\b[^>]*\bposter\s*=\s*['""](?<poster>https?://[^'""]+)['""]",
        RegexOptions.Compiled);

    private static readonly Regex PornstarLinkRegex = new(
        @"(?is)<a\b[^>]*href\s*=\s*['""]/pornstar/[^'""]+['""][^>]*>(?<name>.*?)</a>",
        RegexOptions.Compiled);

    private static readonly Regex CategoryLinkRegex = new(
        @"(?is)<a\b[^>]*href\s*=\s*['""]/category/[^'""]+['""][^>]*>(?<name>.*?)</a>",
        RegexOptions.Compiled);

    private static readonly Regex TitleSuffixRegex = new(
        @"\s+at\s+Ice\s+Gay\s+Tube\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SearchCardRegex = new(
        @"(?is)<a\b[^>]*href\s*=\s*['""](?<href>/movies/(?<id>\d+)/[^'""]+)['""][^>]*>(?<inner>.*?)</a>",
        RegexOptions.Compiled);

    private static readonly Regex TitleAttrRegex = new(
        @"\btitle\s*=\s*(?:""(?<title>[^""]+)""|'(?<title>[^']+)')",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ThumbUrlRegex = new(
        @"(?:srcset|src)\s*=\s*['""](?<src>https?://[^'""\s]+)['""]",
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
            "Ice Gay Tube Video",
            ScraperEntity.Video,
            ScraperCapabilities.ByUrl | ScraperCapabilities.ByName,
            [
                "icegaytube.tv/movies/*",
                "www.icegaytube.tv/movies/*"
            ])
    ];

    public bool IsSupportedUrl(string url) => TryParseMovieUrl(url, out _, out _);

    public async Task<ScrapedVideoDto?> ScrapeVideoAsync(ScraperRequest<VideoScrapeInput> request, CancellationToken ct = default)
    {
        var url = request.Input.Url ?? request.Input.Urls.FirstOrDefault();
        if (!TryParseMovieUrl(url, out var canonicalUrl, out var movieId))
            return null;

        if (!IsAllowedHost(canonicalUrl, request.Permissions))
            return null;

        var doc = await RequestExecutor.FetchDocumentAsync(CreateHttpClient(), new Uri(canonicalUrl), AccessOperation.Metadata, ct);
        return ParseVideoHtml(doc.Body, canonicalUrl, movieId);
    }

    public async Task<IReadOnlyList<ScrapedVideoDto>> SearchVideosAsync(ScraperRequest<string> request, CancellationToken ct = default)
    {
        var query = ScraperUtilities.CleanText(request.Input);
        if (string.IsNullOrWhiteSpace(query))
            return [];

        var searchUrl = $"https://www.icegaytube.tv/search/{Uri.EscapeDataString(query)}";
        if (!IsAllowedHost(searchUrl, request.Permissions))
            return [];

        var doc = await RequestExecutor.FetchDocumentAsync(CreateHttpClient(), new Uri(searchUrl), AccessOperation.Search, ct);
        return ParseSearchResultsHtml(doc.Body);
    }

    internal static bool TryParseMovieUrl(string? url, out string canonicalUrl, out string movieId)
    {
        canonicalUrl = string.Empty;
        movieId = string.Empty;
        if (!DownloaderUtilities.IsHttpUrl(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        if (!DownloaderUtilities.IsHost(uri, "icegaytube.tv"))
            return false;

        var m = MoviePathRegex.Match(uri.AbsolutePath);
        if (!m.Success)
            return false;

        movieId = m.Groups["id"].Value;
        var slug = m.Groups["slug"].Success ? "/" + m.Groups["slug"].Value : string.Empty;
        canonicalUrl = $"https://www.icegaytube.tv/movies/{movieId}{slug}";
        return true;
    }

    internal static ScrapedVideoDto ParseVideoHtml(string html, string canonicalUrl, string? movieId = null)
    {
        var structured = ScraperUtilities.ExtractStructuredMetadata(html, DefaultStudioName);

        var rawTitle = structured.Title
            ?? ScraperUtilities.ExtractMetaContent(html, "og:title")
            ?? DownloaderUtilities.ExtractHtmlTitle(html)
            ?? DownloaderUtilities.DeriveTitleFromUrl(canonicalUrl, "Ice Gay Tube Video");

        var title = TitleSuffixRegex.Replace(rawTitle, string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(title))
            title = rawTitle.Trim();

        var poster = structured.ImageUrl
            ?? ScraperUtilities.ExtractMetaContent(html, "og:image")
            ?? (VideoPosterRegex.Match(html) is { Success: true } pm ? WebUtility.HtmlDecode(pm.Groups["poster"].Value) : null);

        var performers = new List<string>(structured.PerformerNames);
        foreach (Match m in PornstarLinkRegex.Matches(html))
        {
            var name = ScraperUtilities.CleanText(DownloaderUtilities.CleanHtmlFragment(m.Groups["name"].Value));
            if (!string.IsNullOrWhiteSpace(name))
                performers.Add(name);
        }

        var tags = new List<string>(structured.TagNames);
        foreach (Match m in CategoryLinkRegex.Matches(html))
        {
            var name = ScraperUtilities.CleanText(DownloaderUtilities.CleanHtmlFragment(m.Groups["name"].Value));
            if (!string.IsNullOrWhiteSpace(name))
                tags.Add(name);
        }

        return new ScrapedVideoDto
        {
            Title = title,
            Code = movieId,
            Date = structured.Date,
            Details = structured.Description,
            ImageUrl = poster,
            StudioName = DefaultStudioName,
            PerformerNames = ScraperUtilities.DeduplicateStrings(performers),
            TagNames = ScraperUtilities.DeduplicateStrings(tags),
            Urls = [canonicalUrl]
        };
    }

    internal static List<ScrapedVideoDto> ParseSearchResultsHtml(string html, int maxResults = 25)
    {
        var results = new List<ScrapedVideoDto>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match m in SearchCardRegex.Matches(html))
        {
            var href = WebUtility.HtmlDecode(m.Groups["href"].Value).Trim();
            var fullUrl = "https://www.icegaytube.tv" + href;
            if (!seen.Add(fullUrl))
                continue;

            var id = m.Groups["id"].Value;
            var tagHeader = m.Value;
            var title = TitleAttrRegex.Match(tagHeader) is { Success: true } tm
                ? ScraperUtilities.CleanText(WebUtility.HtmlDecode(tm.Groups["title"].Value))
                : ScraperUtilities.CleanText(DownloaderUtilities.CleanHtmlFragment(m.Groups["inner"].Value));

            var imgUrl = ThumbUrlRegex.Match(m.Groups["inner"].Value) is { Success: true } im
                ? WebUtility.HtmlDecode(im.Groups["src"].Value)
                : null;

            results.Add(new ScrapedVideoDto
            {
                Title = title ?? DownloaderUtilities.DeriveTitleFromUrl(fullUrl, "Ice Gay Tube Video"),
                Code = id,
                ImageUrl = imgUrl,
                StudioName = DefaultStudioName,
                Urls = [fullUrl]
            });

            if (results.Count >= maxResults)
                break;
        }

        return results;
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
