using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cove.Core.DTOs;
using Cove.Plugins;
using Cove.Sdk;
using KariDownloads.Shared;
using KariDownloads.Shared.Access;
using Microsoft.Extensions.DependencyInjection;

namespace GoldGayScraper;

public sealed class GoldGayScraperExtension : CoveExtensionBase, IScraperProvider
{
    public const string ExtensionId = "karinauts.scrapers.gold-gay";
    public const string PrimaryScraperId = "karinauts.scrapers.gold-gay.video";
    public const string DefaultStudioName = "Gold Gay Tube";

    private static readonly Regex GalleryPathRegex = new(
        @"/(?:[^/?#]+/)*gal_id=(?<id>\d+)/?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex GalleryQueryRegex = new(
        @"(?:^|[?&])gal_id=(?<id>\d+)(?:&|$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MainH1Regex = new(
        @"(?is)<main\b[^>]*>.*?<h1\b[^>]*>(?<title>.*?)</h1>",
        RegexOptions.Compiled);

    private static readonly Regex AnyH1Regex = new(
        @"(?is)<h1\b[^>]*>(?<title>.*?)</h1>",
        RegexOptions.Compiled);

    private static readonly Regex HtmlTitleTagRegex = new(
        @"(?is)<title\b[^>]*>(?<title>.*?)</title>",
        RegexOptions.Compiled);

    private static readonly Regex TitleSuffixRegex = new(
        @"\s*[-–|]\s*(?:www\.)?Gold\s*Gay\s*Tube(?:\.com)?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex WatchDescriptionTitleRegex = new(
        @"^Watch\s+(?<title>.+?)\s+video\s*[-–|]\s*(?:www\.)?gold-gay\.com\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex VideoPosterRegex = new(
        @"(?is)<video\b[^>]*\bposter\s*=\s*(?:""(?<poster>https?://[^""]+)""|'(?<poster>https?://[^']+)')",
        RegexOptions.Compiled);

    private static readonly Regex VideoDetailsBlockRegex = new(
        @"(?is)<div\b[^>]*class\s*=\s*[""'][^""']*\bb-video-details\b[^""']*[""'][^>]*>(?<body>.*?)<div\s+class\s*=\s*[""']clearfix[""']",
        RegexOptions.Compiled);

    private static readonly Regex ChannelTemplateRegex = new(
        @"(?is)<template\b[^>]*id\s*=\s*[""']galleryChannel-data-template[""'][^>]*>(?<json>.*?)</template>",
        RegexOptions.Compiled);

    private static readonly Regex TagsTemplateRegex = new(
        @"(?is)<template\b[^>]*id\s*=\s*[""']galleryTags-data-template[""'][^>]*>(?<json>.*?)</template>",
        RegexOptions.Compiled);

    private static readonly Regex ChannelLinkRegex = new(
        @"(?is)<a\b[^>]*href\s*=\s*[""']/channels/[^""']+[""'][^>]*>(?<name>.*?)</a>",
        RegexOptions.Compiled);

    private static readonly Regex DateAddedRegex = new(
        @"(?is)<div\b[^>]*class\s*=\s*[""'][^""']*\bdate-added\b[^""']*[""'][^>]*>.*?<span\b[^>]*>(?<date>[^<]+)</span>",
        RegexOptions.Compiled);

    private static readonly Regex TagLinkRegex = new(
        @"(?is)<a\b[^>]*href\s*=\s*[""']/s\.php\?query=[^""']+[""'][^>]*>(?<name>.*?)</a>",
        RegexOptions.Compiled);

    private static readonly Regex PornstarLinkRegex = new(
        @"(?is)<a\b[^>]*href\s*=\s*[""']/pornstars/[^""']+[""'][^>]*>(?<name>.*?)</a>",
        RegexOptions.Compiled);

    private static readonly Regex SearchCardRegex = new(
        @"(?is)<a\b(?<attrs>[^>]*\bhref\s*=\s*[""'](?<href>/gal_id=(?<id>\d+))[""'][^>]*)>(?<inner>.*?)</a>",
        RegexOptions.Compiled);

    private static readonly Regex TitleAttrRegex = new(
        @"\btitle\s*=\s*(?:""(?<title>[^""]+)""|'(?<title>[^']+)')",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CardHeadingRegex = new(
        @"(?is)<h3\b[^>]*class\s*=\s*[""'][^""']*\bthumb-item__title\b[^""']*[""'][^>]*>(?<title>.*?)</h3>",
        RegexOptions.Compiled);

    private static readonly Regex ThumbUrlRegex = new(
        @"\b(?:data-src|srcset|src)\s*=\s*(?:""(?<src>https?://[^""\s]+)""|'(?<src>https?://[^'\s]+)')",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CardAddedDateRegex = new(
        @"(?is)<span>\s*Added:\s*</span>\s*<span>(?<date>[^<]+)</span>",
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
            "Gold Gay Tube Video",
            ScraperEntity.Video,
            ScraperCapabilities.ByUrl | ScraperCapabilities.ByName,
            [
                "gold-gay.com/gal_id=*",
                "www.gold-gay.com/gal_id=*",
                "*.gold-gay.com/gal_id=*"
            ])
    ];

    public bool IsSupportedUrl(string url) => TryParseGalleryUrl(url, out _, out _);

    public async Task<ScrapedVideoDto?> ScrapeVideoAsync(ScraperRequest<VideoScrapeInput> request, CancellationToken ct = default)
    {
        string canonicalUrl = string.Empty;
        string galleryId = string.Empty;
        var matched = TryParseGalleryUrl(request.Input.Url, out canonicalUrl, out galleryId);
        if (!matched && request.Input.Urls is { Count: > 0 })
        {
            foreach (var candidate in request.Input.Urls)
            {
                if (TryParseGalleryUrl(candidate, out canonicalUrl, out galleryId))
                {
                    matched = true;
                    break;
                }
            }
        }

        if (!matched)
        {
            var fallbackTitle = ScraperUtilities.CleanText(request.Input.Title);
            if (!string.IsNullOrWhiteSpace(fallbackTitle))
            {
                var candidates = await SearchVideosAsync(
                    new ScraperRequest<string>(request.ScraperId, fallbackTitle, request.Permissions),
                    ct);
                var best = candidates.FirstOrDefault(c => c.Urls.Any(u => TryParseGalleryUrl(u, out _, out _)));
                var bestUrl = best?.Urls.FirstOrDefault(u => TryParseGalleryUrl(u, out _, out _));
                if (!string.IsNullOrWhiteSpace(bestUrl) && TryParseGalleryUrl(bestUrl, out canonicalUrl, out galleryId))
                    matched = true;
            }
        }

        if (!matched)
            return null;

        if (!IsAllowedHost(canonicalUrl, request.Permissions))
            return null;

        var doc = await RequestExecutor.FetchDocumentAsync(CreateHttpClient(), new Uri(canonicalUrl), AccessOperation.Metadata, ct);
        return ParseVideoHtml(doc.Body, canonicalUrl, galleryId);
    }

    public async Task<IReadOnlyList<ScrapedVideoDto>> SearchVideosAsync(ScraperRequest<string> request, CancellationToken ct = default)
    {
        var query = ScraperUtilities.CleanText(request.Input);
        if (string.IsNullOrWhiteSpace(query))
            return [];

        var searchUrl = $"https://www.gold-gay.com/s.php?query={Uri.EscapeDataString(query)}";
        if (!IsAllowedHost(searchUrl, request.Permissions))
            return [];

        var doc = await RequestExecutor.FetchDocumentAsync(CreateHttpClient(), new Uri(searchUrl), AccessOperation.Search, ct);
        return ParseSearchResultsHtml(doc.Body);
    }

    internal static bool TryParseGalleryUrl(string? url, out string canonicalUrl, out string galleryId)
    {
        canonicalUrl = string.Empty;
        galleryId = string.Empty;
        if (!DownloaderUtilities.IsHttpUrl(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        if (!DownloaderUtilities.IsHost(uri, "gold-gay.com"))
            return false;

        var m = GalleryPathRegex.Match(uri.AbsolutePath);
        if (!m.Success && !string.IsNullOrEmpty(uri.Query))
            m = GalleryQueryRegex.Match(uri.Query);

        if (!m.Success)
            return false;

        galleryId = m.Groups["id"].Value;
        canonicalUrl = $"https://www.gold-gay.com/gal_id={galleryId}";
        return true;
    }

    internal static ScrapedVideoDto ParseVideoHtml(string html, string canonicalUrl, string? galleryId = null)
    {
        var structured = ScraperUtilities.ExtractStructuredMetadata(html, DefaultStudioName);

        var title = ExtractVideoTitle(html, structured, galleryId);

        var poster = VideoPosterRegex.Match(html) is { Success: true } pm
            ? WebUtility.HtmlDecode(pm.Groups["poster"].Value)
            : structured.ImageUrl ?? ScraperUtilities.ExtractMetaContent(html, "og:image");

        var detailsBlock = VideoDetailsBlockRegex.Match(html) is { Success: true } dbm
            ? dbm.Groups["body"].Value
            : string.Empty;

        var studioName = ExtractChannelTitle(html, detailsBlock) ?? DefaultStudioName;

        string? date = null;
        var dateMatch = DateAddedRegex.Match(detailsBlock.Length > 0 ? detailsBlock : html);
        if (dateMatch.Success)
            date = ScraperUtilities.NormalizeIsoDate(dateMatch.Groups["date"].Value);
        date ??= structured.Date;

        var tags = ExtractTags(html, detailsBlock, structured.TagNames);

        var performers = new List<string>(structured.PerformerNames);
        if (detailsBlock.Length > 0)
        {
            foreach (Match m in PornstarLinkRegex.Matches(detailsBlock))
            {
                var name = ScraperUtilities.CleanText(DownloaderUtilities.CleanHtmlFragment(m.Groups["name"].Value));
                if (!string.IsNullOrWhiteSpace(name))
                    performers.Add(name);
            }
        }

        return new ScrapedVideoDto
        {
            Title = title,
            Code = galleryId,
            Date = date,
            Details = structured.Description,
            ImageUrl = poster,
            StudioName = studioName,
            PerformerNames = ScraperUtilities.DeduplicateStrings(performers),
            TagNames = ScraperUtilities.DeduplicateStrings(tags),
            Urls = [canonicalUrl]
        };
    }

    internal static string ExtractVideoTitle(string html, ScraperUtilities.StructuredPageMetadata structured, string? galleryId)
    {
        static bool IsBoilerplateTitle(string? candidate) =>
            string.IsNullOrWhiteSpace(candidate)
            || candidate.Equals("Free gay porn videos", StringComparison.OrdinalIgnoreCase)
            || candidate.Equals("Gold Gay Tube", StringComparison.OrdinalIgnoreCase)
            || candidate.Equals("Gold GayTube", StringComparison.OrdinalIgnoreCase)
            || candidate.Equals("Gold Gay Tube - Free Gay Porn Videos", StringComparison.OrdinalIgnoreCase);

        static string? CleanCandidate(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return null;
            var cleaned = ScraperUtilities.CleanText(DownloaderUtilities.CleanHtmlFragment(raw));
            if (string.IsNullOrWhiteSpace(cleaned))
                return null;
            cleaned = TitleSuffixRegex.Replace(cleaned, string.Empty).Trim();
            return IsBoilerplateTitle(cleaned) ? null : cleaned;
        }

        var mainH1Match = MainH1Regex.Match(html);
        if (mainH1Match.Success && CleanCandidate(mainH1Match.Groups["title"].Value) is { } mainTitle)
            return mainTitle;

        foreach (Match h1 in AnyH1Regex.Matches(html))
        {
            if (CleanCandidate(h1.Groups["title"].Value) is { } h1Title)
                return h1Title;
        }

        if (CleanCandidate(structured.Title) is { } structuredTitle)
            return structuredTitle;

        var titleTagMatch = HtmlTitleTagRegex.Match(html);
        if (titleTagMatch.Success && CleanCandidate(titleTagMatch.Groups["title"].Value) is { } pageTitle)
            return pageTitle;

        if (CleanCandidate(ScraperUtilities.ExtractMetaContent(html, "og:title")) is { } ogTitle)
            return ogTitle;

        var desc = structured.Description ?? ScraperUtilities.ExtractMetaContent(html, "description");
        if (!string.IsNullOrWhiteSpace(desc))
        {
            var descMatch = WatchDescriptionTitleRegex.Match(desc.Trim());
            if (descMatch.Success && CleanCandidate(descMatch.Groups["title"].Value) is { } descTitle)
                return descTitle;
        }

        return galleryId is not null ? $"Gold Gay Tube Video {galleryId}" : "Gold Gay Tube Video";
    }

    internal static List<ScrapedVideoDto> ParseSearchResultsHtml(string html, int maxResults = 25)
    {
        var results = new List<ScrapedVideoDto>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match m in SearchCardRegex.Matches(html))
        {
            var id = m.Groups["id"].Value;
            var fullUrl = $"https://www.gold-gay.com/gal_id={id}";
            if (!seen.Add(fullUrl))
                continue;

            var attrs = m.Groups["attrs"].Value;
            var inner = m.Groups["inner"].Value;

            var title = TitleAttrRegex.Match(attrs) is { Success: true } tm
                ? ScraperUtilities.CleanText(WebUtility.HtmlDecode(tm.Groups["title"].Value))
                : null;

            if (string.IsNullOrWhiteSpace(title) && CardHeadingRegex.Match(inner) is { Success: true } hm)
                title = ScraperUtilities.CleanText(DownloaderUtilities.CleanHtmlFragment(hm.Groups["title"].Value));

            var imgUrl = ThumbUrlRegex.Match(inner) is { Success: true } im
                ? WebUtility.HtmlDecode(im.Groups["src"].Value)
                : null;

            var date = CardAddedDateRegex.Match(inner) is { Success: true } dm
                ? ScraperUtilities.NormalizeIsoDate(dm.Groups["date"].Value)
                : null;

            results.Add(new ScrapedVideoDto
            {
                Title = title ?? $"Gold Gay Tube Video {id}",
                Code = id,
                Date = date,
                ImageUrl = imgUrl,
                StudioName = DefaultStudioName,
                Urls = [fullUrl]
            });

            if (results.Count >= maxResults)
                break;
        }

        return results;
    }

    private static string? ExtractChannelTitle(string html, string detailsBlock)
    {
        var tmpl = ChannelTemplateRegex.Match(html);
        if (tmpl.Success)
        {
            var rawJson = WebUtility.HtmlDecode(tmpl.Groups["json"].Value).Trim();
            if (!string.IsNullOrWhiteSpace(rawJson) && !rawJson.Equals("null", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    using var doc = JsonDocument.Parse(rawJson);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object
                        && doc.RootElement.TryGetProperty("title", out var titleEl)
                        && titleEl.ValueKind == JsonValueKind.String)
                    {
                        var channelTitle = ScraperUtilities.CleanText(titleEl.GetString());
                        if (!string.IsNullOrWhiteSpace(channelTitle))
                            return channelTitle;
                    }
                }
                catch (JsonException)
                {
                }
            }
        }

        if (detailsBlock.Length > 0)
        {
            var linkMatch = ChannelLinkRegex.Match(detailsBlock);
            if (linkMatch.Success)
            {
                var name = ScraperUtilities.CleanText(DownloaderUtilities.CleanHtmlFragment(linkMatch.Groups["name"].Value));
                if (!string.IsNullOrWhiteSpace(name))
                    return name;
            }
        }

        return null;
    }

    private static List<string> ExtractTags(string html, string detailsBlock, IReadOnlyList<string> structuredTags)
    {
        var tags = new List<string>();

        var tmpl = TagsTemplateRegex.Match(html);
        if (tmpl.Success)
        {
            var rawJson = WebUtility.HtmlDecode(tmpl.Groups["json"].Value).Trim();
            if (!string.IsNullOrWhiteSpace(rawJson) && rawJson.StartsWith('['))
            {
                try
                {
                    using var doc = JsonDocument.Parse(rawJson);
                    if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in doc.RootElement.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.Object
                                && item.TryGetProperty("title", out var titleEl)
                                && titleEl.ValueKind == JsonValueKind.String)
                            {
                                var t = ScraperUtilities.CleanText(titleEl.GetString());
                                if (!string.IsNullOrWhiteSpace(t))
                                    tags.Add(t);
                            }
                        }
                    }
                }
                catch (JsonException)
                {
                }
            }
        }

        if (detailsBlock.Length > 0)
        {
            foreach (Match m in TagLinkRegex.Matches(detailsBlock))
            {
                var name = ScraperUtilities.CleanText(DownloaderUtilities.CleanHtmlFragment(m.Groups["name"].Value));
                if (!string.IsNullOrWhiteSpace(name))
                    tags.Add(name);
            }
        }

        if (tags.Count == 0 && structuredTags.Count > 0)
            tags.AddRange(structuredTags);

        return tags;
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
