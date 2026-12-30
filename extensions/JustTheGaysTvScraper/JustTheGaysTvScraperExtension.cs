using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cove.Core.DTOs;
using Cove.Plugins;
using Cove.Sdk;
using KariDownloads.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace JustTheGaysTvScraper;

public sealed class JustTheGaysTvScraperExtension : CoveExtensionBase, IScraperProvider
{
    public const string VideoScraperId = "karinauts.scrapers.just-the-gays-tv.video";
    public const string PerformerScraperId = "karinauts.scrapers.just-the-gays-tv.performer";
    public const string DefaultStudioName = "JustTheGays";
    public const int MaxSearchResults = 10;
    private static readonly TimeSpan SearchCacheTtl = TimeSpan.FromSeconds(90);

    private static readonly Regex CdnThumbBaseRegex = new(
        @"https://cdn\.gff\.network/[a-z0-9-]+/thumbnails/",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] SupportedDomains =
    [
        "justthegays.tv"
    ];

    private static readonly Regex SceneOrClipPathRegex = new(
        @"^/(?:(?:p\d+/)?(?<kind>video|embed|clip)/(?:watch-later/)?|playlists/[a-zA-Z0-9_-]+/(?<kind>watch)/)(?<slug>(?!watch-later/?$)[a-zA-Z0-9_-]+)/?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PerformerPathRegex = new(
        @"^/performer/(?<slug>[a-zA-Z0-9_-]+)/?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TvBootstrapVideoRegex = new(
        @"video:\{(?<video>.*?)\},(?:inQuickies|related):",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex TvBootstrapClipRegex = new(
        @"clip:\{(?<clip>.*?)\},(?:siblings|pindex|related|uses):",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex TvPerformerSpanRegex = new(
        @"(?is)<span\b[^>]*\bclass\s*=\s*['""][^'""]*performer-with-follow[^'""]*['""][^>]*>\s*<a\b[^>]*href\s*=\s*['""][^'""]*/performer/[^'""]+['""][^>]*>(?<name>.*?)</a>",
        RegexOptions.Compiled);

    private static readonly Regex TvFeaturingParagraphRegex = new(
        @"(?is)<p\b[^>]*>\s*Featuring\s+(?<block>.*?)</p>",
        RegexOptions.Compiled);

    private static readonly Regex TvAnchorPerformerRegex = new(
        @"(?is)<a\b[^>]*href\s*=\s*['""][^'""]*/performer/[^'""]+['""][^>]*>(?<name>.*?)</a>",
        RegexOptions.Compiled);

    private static readonly Regex TvCategorySpanRegex = new(
        @"(?is)<span\b[^>]*\bclass\s*=\s*['""][^'""]*\bcategory\b[^'""]*['""][^>]*>\s*<a\b[^>]*href\s*=\s*['""][^'""]*/(?:p\d+/)?category/[^'""]+['""][^>]*>(?<name>.*?)</a>",
        RegexOptions.Compiled);

    private static readonly Regex TvFiledUnderParagraphRegex = new(
        @"(?is)(?:video is filed under|filed under)\s+(?<block>.*?)</p>",
        RegexOptions.Compiled);

    private static readonly Regex TvAnchorCategoryRegex = new(
        @"(?is)<a\b[^>]*href\s*=\s*['""][^'""]*/(?:p\d+/)?category/[^'""]+['""][^>]*>(?<name>.*?)</a>",
        RegexOptions.Compiled);

    private readonly ConcurrentDictionary<string, (ScrapedVideoDto Video, DateTime Expiry)> _videoCache =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, (ScrapedPerformerDto Performer, DateTime Expiry)> _performerCache =
        new(StringComparer.OrdinalIgnoreCase);

    private IServiceProvider? _services;

    private static readonly ScraperDescriptor VideoDescriptor = new(
        VideoScraperId,
        "JustTheGays.tv Video Scraper",
        ScraperEntity.Video,
        ScraperCapabilities.ByUrl | ScraperCapabilities.ByName,
        ["justthegays.tv/video/", "justthegays.tv/embed/", "justthegays.tv/clip/", "justthegays.tv/playlists/"]);

    private static readonly ScraperDescriptor PerformerDescriptor = new(
        PerformerScraperId,
        "JustTheGays.tv Performer Scraper",
        ScraperEntity.Performer,
        ScraperCapabilities.ByUrl,
        ["justthegays.tv/performer/"]);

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
        if (!IsSupportedVideoUrl(sourceUrl))
        {
            var fallbackTitle = CleanTvTitle(request.Input.Title ?? string.Empty);
            if (!string.IsNullOrWhiteSpace(fallbackTitle) && !fallbackTitle.Equals("Untitled", StringComparison.OrdinalIgnoreCase))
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

        var normalizedUrl = NormalizeVideoUrl(sourceUrl!);
        if (_videoCache.TryGetValue(normalizedUrl, out var entry) && entry.Expiry > DateTime.UtcNow)
            return entry.Video;

        var html = await FetchHtmlWithRetryAsync(CreateHttpClient(), normalizedUrl, ct);
        var parsed = ParseVideoHtml(html, normalizedUrl, request.Input);
        _videoCache[normalizedUrl] = (parsed, DateTime.UtcNow.AddMinutes(5));
        return parsed;
    }

    public async Task<IReadOnlyList<ScrapedVideoDto>> SearchVideosAsync(
        ScraperRequest<string> request,
        CancellationToken ct)
    {
        var query = CleanSearchQuery(request.Input);
        if (string.IsNullOrWhiteSpace(query))
            return [];

        var searchUrl = $"https://justthegays.tv/search?q={Uri.EscapeDataString(query)}";
        var html = await FetchHtmlWithRetryAsync(CreateHttpClient(), searchUrl, ct);
        var results = ParseSearchResultsHtml(html, searchUrl, query);

        // Pre-populate _videoCache for search candidates that already carry structured SvelteKit/JSON-LD metadata
        // (title + date + performers + tags + thumbnail). Cove's ScraperService.EnrichNameSearchCandidatesAsync
        // immediately calls ScrapeVideoAsync on returned search candidates; serving them from the short-lived
        // cache avoids dozens of redundant 2.5s-paced HTTP hits (which otherwise time out and trip the firewall).
        var expiry = DateTime.UtcNow.Add(SearchCacheTtl);
        foreach (var item in results)
        {
            var itemUrl = item.Urls.FirstOrDefault();
            if (!IsSupportedVideoUrl(itemUrl)
                || string.IsNullOrWhiteSpace(item.Title)
                || string.IsNullOrWhiteSpace(item.Date))
            {
                continue;
            }

            var normalizedUrl = NormalizeVideoUrl(itemUrl!);
            if (!_videoCache.TryGetValue(normalizedUrl, out var existing) || existing.Expiry <= DateTime.UtcNow)
            {
                _videoCache[normalizedUrl] = (item, expiry);
            }
        }

        return results;
    }

    public async Task<ScrapedPerformerDto?> ScrapePerformerAsync(
        ScraperRequest<PerformerScrapeInput> request,
        CancellationToken ct)
    {
        var sourceUrl = FindFirstSupportedUrl(request.Input.Url, request.Input.Urls, IsSupportedPerformerUrl);
        if (!IsSupportedPerformerUrl(sourceUrl))
            return null;

        var normalizedUrl = sourceUrl!.Trim();
        if (_performerCache.TryGetValue(normalizedUrl, out var entry) && entry.Expiry > DateTime.UtcNow)
            return entry.Performer;

        var html = await FetchHtmlWithRetryAsync(CreateHttpClient(), normalizedUrl, ct);
        var parsed = ParsePerformerHtml(html, normalizedUrl, request.Input);
        _performerCache[normalizedUrl] = (parsed, DateTime.UtcNow.AddMinutes(5));
        return parsed;
    }

    public static bool IsSupportedVideoUrl(string? url)
    {
        if (!DownloaderUtilities.IsHttpUrl(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        if (!DownloaderUtilities.IsAnyHost(uri.ToString(), SupportedDomains))
            return false;

        return SceneOrClipPathRegex.IsMatch(uri.AbsolutePath);
    }

    public static bool IsSupportedPerformerUrl(string? url)
    {
        if (!DownloaderUtilities.IsHttpUrl(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        if (!DownloaderUtilities.IsAnyHost(uri.ToString(), SupportedDomains))
            return false;

        return PerformerPathRegex.IsMatch(uri.AbsolutePath);
    }

    public static string NormalizeVideoUrl(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            return url;

        var match = SceneOrClipPathRegex.Match(uri.AbsolutePath);
        if (match.Success)
        {
            var kind = match.Groups["kind"].Value.ToLowerInvariant();
            var slug = match.Groups["slug"].Value;
            if (kind == "embed")
                return $"https://justthegays.tv/video/{slug}";
            if (kind == "clip")
            {
                var pMatch = Regex.Match(uri.AbsolutePath, @"^/(p\d+)/");
                return pMatch.Success
                    ? $"https://justthegays.tv/{pMatch.Groups[1].Value}/clip/{slug}"
                    : $"https://justthegays.tv/clip/{slug}";
            }
            return $"https://justthegays.tv/video/{slug}";
        }

        return uri.ToString();
    }

    internal static ScrapedVideoDto ParseVideoHtml(string html, string pageUrl, VideoScrapeInput? fallbackInput = null)
    {
        string? title = null;
        string? description = null;
        string? date = null;
        string? imageUrl = null;
        var performers = new List<string>();
        var tags = new List<string>();

        foreach (var doc in DownloaderUtilities.ExtractJsonLdBlocks(html))
        {
            using (doc)
            {
                InspectTvJsonLd(doc.RootElement, ref title, ref description, ref date, ref imageUrl, performers);
            }
        }

        var bootstrapMatch = TvBootstrapVideoRegex.Match(html);
        if (bootstrapMatch.Success)
        {
            var videoBlock = bootstrapMatch.Groups["video"].Value;

            title ??= ExtractJsStringProperty(videoBlock, "jtg_title")
                ?? ExtractJsStringProperty(videoBlock, "title");

            date ??= ScraperUtilities.NormalizeIsoDate(ExtractJsStringProperty(videoBlock, "upload_date"));

            var categoriesMatch = Regex.Match(videoBlock, @"categories\s*:\s*\[(?<items>.*?)\]", RegexOptions.Singleline);
            if (categoriesMatch.Success)
            {
                foreach (Match nameMatch in Regex.Matches(categoriesMatch.Groups["items"].Value, @"name\s*:\s*""(?<val>(?:[^""\\]|\\.)+)"""))
                {
                    tags.Add(Regex.Unescape(nameMatch.Groups["val"].Value));
                }
            }

            var performersMatch = Regex.Match(videoBlock, @"performers\s*:\s*\[(?<items>.*?)\]", RegexOptions.Singleline);
            if (performersMatch.Success)
            {
                foreach (Match nameMatch in Regex.Matches(performersMatch.Groups["items"].Value, @"name\s*:\s*""(?<val>(?:[^""\\]|\\.)+)"""))
                {
                    var name = Regex.Unescape(nameMatch.Groups["val"].Value).Trim();
                    if (!string.IsNullOrWhiteSpace(name) && !name.Equals("unknown", StringComparison.OrdinalIgnoreCase))
                        performers.Add(name);
                }
            }
        }

        var clipMatch = TvBootstrapClipRegex.Match(html);
        if (clipMatch.Success)
        {
            var clipBlock = clipMatch.Groups["clip"].Value;

            title ??= ExtractJsStringProperty(clipBlock, "title");
            date ??= ScraperUtilities.NormalizeIsoDate(
                ExtractJsStringProperty(clipBlock, "readyAt")
                ?? ExtractJsStringProperty(clipBlock, "createdAt"));

            var clipCategoriesMatch = Regex.Match(clipBlock, @"categories\s*:\s*\[(?<items>.*?)\]", RegexOptions.Singleline);
            if (clipCategoriesMatch.Success)
            {
                foreach (Match nameMatch in Regex.Matches(clipCategoriesMatch.Groups["items"].Value, @"name\s*:\s*""(?<val>(?:[^""\\]|\\.)+)"""))
                {
                    tags.Add(Regex.Unescape(nameMatch.Groups["val"].Value));
                }
            }

            var clipPerformersMatch = Regex.Match(clipBlock, @"performers\s*:\s*\[(?<items>.*?)\]", RegexOptions.Singleline);
            if (clipPerformersMatch.Success)
            {
                foreach (Match nameMatch in Regex.Matches(clipPerformersMatch.Groups["items"].Value, @"name\s*:\s*""(?<val>(?:[^""\\]|\\.)+)"""))
                {
                    var name = Regex.Unescape(nameMatch.Groups["val"].Value).Trim();
                    if (!string.IsNullOrWhiteSpace(name) && !name.Equals("unknown", StringComparison.OrdinalIgnoreCase))
                        performers.Add(name);
                }
            }
        }

        if (performers.Count == 0)
        {
            foreach (Match match in TvPerformerSpanRegex.Matches(html))
            {
                var name = ScraperUtilities.CleanText(Regex.Replace(match.Groups["name"].Value, "<.*?>", string.Empty));
                if (!string.IsNullOrWhiteSpace(name) && !name.Equals("unknown", StringComparison.OrdinalIgnoreCase))
                    performers.Add(name);
            }

            if (performers.Count == 0)
            {
                var featuringMatch = TvFeaturingParagraphRegex.Match(html);
                if (featuringMatch.Success)
                {
                    foreach (Match match in TvAnchorPerformerRegex.Matches(featuringMatch.Groups["block"].Value))
                    {
                        var name = ScraperUtilities.CleanText(Regex.Replace(match.Groups["name"].Value, "<.*?>", string.Empty));
                        if (!string.IsNullOrWhiteSpace(name) && !name.Equals("unknown", StringComparison.OrdinalIgnoreCase))
                            performers.Add(name);
                    }
                }
            }
        }

        if (tags.Count == 0)
        {
            foreach (Match match in TvCategorySpanRegex.Matches(html))
            {
                if (match.Value.Contains("performer-with-follow", StringComparison.OrdinalIgnoreCase))
                    continue;

                var name = ScraperUtilities.CleanText(Regex.Replace(match.Groups["name"].Value, "<.*?>", string.Empty));
                if (!string.IsNullOrWhiteSpace(name))
                    tags.Add(name);
            }

            if (tags.Count == 0)
            {
                var filedUnderMatch = TvFiledUnderParagraphRegex.Match(html);
                if (filedUnderMatch.Success)
                {
                    foreach (Match match in TvAnchorCategoryRegex.Matches(filedUnderMatch.Groups["block"].Value))
                    {
                        var name = ScraperUtilities.CleanText(Regex.Replace(match.Groups["name"].Value, "<.*?>", string.Empty));
                        if (!string.IsNullOrWhiteSpace(name))
                            tags.Add(name);
                    }
                }
            }
        }

        title ??= CleanTvTitle(DownloaderUtilities.ExtractHtmlTitle(html))
            ?? fallbackInput?.Title
            ?? "JustTheGays Video";

        description ??= DownloaderUtilities.ExtractMetaContent(html, "og:description")
            ?? DownloaderUtilities.ExtractMetaContent(html, "description")
            ?? fallbackInput?.Details;
        var cleanedDescription = CleanTvDetails(description);

        imageUrl ??= DownloaderUtilities.ExtractMetaContent(html, "og:image")
            ?? DownloaderUtilities.ExtractMetaContent(html, "twitter:image");
        if (!string.IsNullOrWhiteSpace(imageUrl) && !imageUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            var rel = imageUrl.TrimStart('/');
            if (rel.StartsWith("thumbnails/", StringComparison.OrdinalIgnoreCase))
                rel = rel["thumbnails/".Length..];
            var cdnThumbBase = ExtractCdnThumbBaseUrl(html);
            imageUrl = !string.IsNullOrWhiteSpace(cdnThumbBase)
                ? $"{cdnThumbBase}{rel}"
                : $"https://static.jtg.network/thumbnails/{rel}";
        }

        var code = ExtractTvCode(pageUrl) ?? fallbackInput?.Code;

        return new ScrapedVideoDto
        {
            SourceScraperId = VideoScraperId,
            Title = CleanTvTitle(title) ?? "JustTheGays Video",
            Code = code,
            Date = date ?? fallbackInput?.Date,
            Details = cleanedDescription,
            ImageUrl = imageUrl,
            StudioName = DefaultStudioName,
            PerformerNames = ScraperUtilities.DeduplicateStrings(performers),
            TagNames = ScraperUtilities.DeduplicateStrings(tags),
            Urls = [pageUrl]
        };
    }

    internal static IReadOnlyList<ScrapedVideoDto> ParseSearchResultsHtml(string html, string baseSearchUrl, string? query = null)
    {
        var results = new List<ScrapedVideoDto>();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Detect live CDN base (cdn.gff.network/<site-id>/thumbnails/) so relative SvelteKit thumbnails resolve
        // to the working CDN rather than dead static.jtg.network (HTTP 523).
        var cdnThumbBase = ExtractCdnThumbBaseUrl(html);

        // Parse performer/category mappings from SvelteKit search data if available
        var svelteInfo = ExtractSvelteSearchItems(html, cdnThumbBase);

        // First check JSON-LD SearchResultsPage / ItemList
        foreach (var doc in DownloaderUtilities.ExtractJsonLdBlocks(html))
        {
            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object
                    && root.TryGetProperty("mainEntity", out var mainEntity)
                    && mainEntity.TryGetProperty("itemListElement", out var itemList)
                    && itemList.ValueKind == JsonValueKind.Array)
                {
                    foreach (var entry in itemList.EnumerateArray())
                    {
                        if (entry.TryGetProperty("item", out var item))
                        {
                            var name = ScraperUtilities.CleanText(TryGetJsonString(item, "name"));
                            var url = TryGetJsonString(item, "url");
                            if (string.IsNullOrWhiteSpace(name)
                                || name.Equals("null", StringComparison.OrdinalIgnoreCase)
                                || string.IsNullOrWhiteSpace(url)
                                || !IsSupportedVideoUrl(url))
                            {
                                continue;
                            }

                            if (seenUrls.Add(url))
                            {
                                var thumb = TryGetJsonString(item, "thumbnailUrl");
                                if (!string.IsNullOrWhiteSpace(thumb) && !thumb.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                                {
                                    var rel = thumb.TrimStart('/');
                                    var thumbPath = rel.StartsWith("thumbnails/", StringComparison.OrdinalIgnoreCase)
                                        ? rel["thumbnails/".Length..]
                                        : rel;
                                    thumb = !string.IsNullOrWhiteSpace(cdnThumbBase)
                                        ? $"{cdnThumbBase}{thumbPath}"
                                        : (rel.StartsWith("thumbnails/", StringComparison.OrdinalIgnoreCase)
                                            ? $"https://static.jtg.network/{rel}"
                                            : $"https://static.jtg.network/thumbnails/{rel}");
                                }

                                var code = ExtractTvCode(url);
                                var slug = ExtractTvSlug(url);
                                SvelteSearchMeta? extra = null;
                                if (!string.IsNullOrWhiteSpace(slug))
                                    svelteInfo.TryGetValue(slug, out extra);
                                if (extra == null && !string.IsNullOrWhiteSpace(code))
                                    svelteInfo.TryGetValue(code, out extra);

                                results.Add(new ScrapedVideoDto
                                {
                                    SourceScraperId = VideoScraperId,
                                    Title = CleanTvTitle(name) ?? name,
                                    Code = code,
                                    Date = ScraperUtilities.NormalizeIsoDate(TryGetJsonString(item, "uploadDate")) ?? extra?.Date,
                                    Details = CleanTvDetails(TryGetJsonString(item, "description")),
                                    ImageUrl = thumb ?? extra?.ImageUrl,
                                    StudioName = DefaultStudioName,
                                    PerformerNames = extra?.PerformerNames != null ? [.. extra.PerformerNames] : [],
                                    TagNames = extra?.TagNames != null ? [.. extra.TagNames] : [],
                                    Urls = [url]
                                });
                            }
                        }
                    }
                }
            }
        }

        if (results.Count > 0)
            return RankAndCapSearchResults(results, query);

        // If JSON-LD wasn't present, check if SvelteKit items gave full results
        if (svelteInfo.Count > 0)
        {
            foreach (var (_, item) in svelteInfo)
            {
                if (seenUrls.Add(item.Url))
                {
                    results.Add(new ScrapedVideoDto
                    {
                        SourceScraperId = VideoScraperId,
                        Title = item.Title,
                        Code = item.Code,
                        Date = item.Date,
                        ImageUrl = item.ImageUrl,
                        StudioName = DefaultStudioName,
                        PerformerNames = [.. item.PerformerNames],
                        TagNames = [.. item.TagNames],
                        Urls = [item.Url]
                    });
                }
            }
            if (results.Count > 0)
                return RankAndCapSearchResults(results, query);
        }

        // Fallback: parse video cards/links from HTML
        foreach (Match match in Regex.Matches(html, @"(?is)<a\b[^>]*href\s*=\s*['""](?<href>/(?:video|clip)/[^'""]+)['""][^>]*>(?<inner>.*?)</a>"))
        {
            var href = match.Groups["href"].Value.Trim();
            var fullUrl = $"https://justthegays.tv{href}";
            if (!IsSupportedVideoUrl(fullUrl) || !seenUrls.Add(fullUrl))
                continue;

            var title = CleanTvTitle(ScraperUtilities.CleanText(match.Groups["inner"].Value));
            if (string.IsNullOrWhiteSpace(title))
                continue;

            results.Add(new ScrapedVideoDto
            {
                SourceScraperId = VideoScraperId,
                Title = title,
                Code = ExtractTvCode(fullUrl),
                StudioName = DefaultStudioName,
                Urls = [fullUrl]
            });
        }

        return RankAndCapSearchResults(results, query);
    }

    private static string? ExtractCdnThumbBaseUrl(string html)
    {
        var match = CdnThumbBaseRegex.Match(html);
        return match.Success ? match.Value : null;
    }

    private static IReadOnlyList<ScrapedVideoDto> RankAndCapSearchResults(
        List<ScrapedVideoDto> results,
        string? query)
    {
        if (results.Count <= 1)
            return results;

        if (!string.IsNullOrWhiteSpace(query))
        {
            var queryTokens = TokenizeForSimilarity(query);
            if (queryTokens.Count > 0)
            {
                return results
                    .Select((item, index) => (Item: item, Index: index, Score: ComputeTokenSimilarity(queryTokens, item.Title)))
                    .OrderByDescending(x => x.Score)
                    .ThenBy(x => x.Index)
                    .Take(MaxSearchResults)
                    .Select(x => x.Item)
                    .ToList();
            }
        }

        return results.Count > MaxSearchResults ? results.Take(MaxSearchResults).ToList() : results;
    }

    private static HashSet<string> TokenizeForSimilarity(string? text)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(text))
            return set;

        foreach (Match m in Regex.Matches(text.ToLowerInvariant(), @"[a-z0-9]{2,}"))
            set.Add(m.Value);
        return set;
    }

    private static double ComputeTokenSimilarity(HashSet<string> queryTokens, string? candidateTitle)
    {
        var candTokens = TokenizeForSimilarity(candidateTitle);
        if (queryTokens.Count == 0 || candTokens.Count == 0)
            return 0;

        var overlap = 0;
        foreach (var token in queryTokens)
        {
            if (candTokens.Contains(token))
                overlap++;
        }

        return (2.0 * overlap) / (queryTokens.Count + candTokens.Count);
    }

    private static string? CleanSearchQuery(string? rawQuery)
    {
        var trimmed = rawQuery?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            return null;

        var s = Regex.Replace(trimmed, @"^(?:justthegays\.tv\s*[-–—|:]\s*)+", string.Empty, RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\s*\[(?:1080|720|480)p\]\s*", " ", RegexOptions.IgnoreCase);
        var cleaned = CleanTvTitle(s);
        return string.IsNullOrWhiteSpace(cleaned) ? trimmed : cleaned;
    }

    private static Dictionary<string, SvelteSearchMeta> ExtractSvelteSearchItems(string html, string? cdnThumbBase = null)
    {
        var map = new Dictionary<string, SvelteSearchMeta>(StringComparer.OrdinalIgnoreCase);

        var match = Regex.Match(html, @"videos\s*:\s*\[(?<items>.*?)\]\s*,\s*currentPage:", RegexOptions.Singleline);
        if (!match.Success)
            return map;

        var itemsContent = match.Groups["items"].Value;
        var itemMatches = Regex.Matches(itemsContent, @"\{id:""(?<id>[^""]+)"",slug:""(?<slug>[^""]+)"".*?\}", RegexOptions.Singleline);

        foreach (Match itemMatch in itemMatches)
        {
            var block = itemMatch.Value;
            var slug = ExtractJsStringProperty(block, "slug");
            if (string.IsNullOrWhiteSpace(slug))
                continue;

            var title = ExtractJsStringProperty(block, "jtg_title")
                ?? ExtractJsStringProperty(block, "title");
            var date = ScraperUtilities.NormalizeIsoDate(ExtractJsStringProperty(block, "upload_date"));

            var thumb = ExtractJsStringProperty(block, "thumbnail");
            string? thumbUrl = null;
            if (!string.IsNullOrWhiteSpace(thumb))
            {
                var rel = thumb.TrimStart('/');
                if (rel.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                {
                    thumbUrl = rel;
                }
                else if (!string.IsNullOrWhiteSpace(cdnThumbBase))
                {
                    if (rel.EndsWith(".avif", StringComparison.OrdinalIgnoreCase))
                        rel = rel[..^5] + ".jpg";
                    thumbUrl = $"{cdnThumbBase}{rel}";
                }
                else
                {
                    thumbUrl = $"https://static.jtg.network/thumbnails/{rel}";
                }
            }

            var performers = new List<string>();
            var perfMatch = Regex.Match(block, @"performer_names\s*:\s*\[(?<pnames>.*?)\]");
            if (perfMatch.Success)
            {
                foreach (Match nm in Regex.Matches(perfMatch.Groups["pnames"].Value, @"""(?<val>(?:[^""\\]|\\.)+)"""))
                {
                    var name = Regex.Unescape(nm.Groups["val"].Value).Trim();
                    if (!string.IsNullOrWhiteSpace(name) && !name.Equals("unknown", StringComparison.OrdinalIgnoreCase))
                        performers.Add(name);
                }
            }

            var tags = new List<string>();
            var catMatch = Regex.Match(block, @"category_names\s*:\s*\[(?<cnames>.*?)\]");
            if (catMatch.Success)
            {
                foreach (Match cm in Regex.Matches(catMatch.Groups["cnames"].Value, @"""(?<val>(?:[^""\\]|\\.)+)"""))
                    tags.Add(Regex.Unescape(cm.Groups["val"].Value).Trim());
            }

            var fullUrl = $"https://justthegays.tv/video/{slug}";
            var code = ExtractTvCode(fullUrl) ?? slug;

            var meta = new SvelteSearchMeta(
                fullUrl,
                code,
                CleanTvTitle(title) ?? slug,
                date,
                thumbUrl,
                ScraperUtilities.DeduplicateStrings(performers),
                ScraperUtilities.DeduplicateStrings(tags));

            map[code] = meta;
            map[slug] = meta;
        }

        return map;
    }

    private sealed record SvelteSearchMeta(
        string Url,
        string Code,
        string Title,
        string? Date,
        string? ImageUrl,
        IReadOnlyList<string> PerformerNames,
        IReadOnlyList<string> TagNames);

    internal static ScrapedPerformerDto ParsePerformerHtml(string html, string pageUrl, PerformerScrapeInput? fallbackInput = null)
    {
        string? name = null;
        string? imageUrl = null;
        string? description = null;

        foreach (var doc in DownloaderUtilities.ExtractJsonLdBlocks(html))
        {
            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object
                    && string.Equals(TryGetJsonString(root, "@type"), "Person", StringComparison.OrdinalIgnoreCase))
                {
                    name ??= TryGetJsonString(root, "name");
                    description ??= TryGetJsonString(root, "description");
                    imageUrl ??= TryGetJsonString(root, "image");
                }
            }
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            var rawTitle = DownloaderUtilities.ExtractHtmlTitle(html);
            if (!string.IsNullOrWhiteSpace(rawTitle))
            {
                name = Regex.Replace(rawTitle, @"\s+(?:porn\b.*|videos\s*[-|]\s*.*)$", string.Empty, RegexOptions.IgnoreCase).Trim();
                name = CleanTvTitle(name);
            }
        }

        name = ScraperUtilities.CleanText(name) ?? fallbackInput?.Name ?? "Unknown";

        imageUrl ??= DownloaderUtilities.ExtractMetaContent(html, "og:image");
        if (!string.IsNullOrWhiteSpace(imageUrl) && !imageUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            var rel = imageUrl.TrimStart('/');
            if (rel.StartsWith("thumbnails/", StringComparison.OrdinalIgnoreCase))
                rel = rel["thumbnails/".Length..];
            var cdnThumbBase = ExtractCdnThumbBaseUrl(html);
            imageUrl = !string.IsNullOrWhiteSpace(cdnThumbBase)
                ? $"{cdnThumbBase}{rel}"
                : $"https://static.jtg.network/thumbnails/{rel}";
        }

        description ??= DownloaderUtilities.ExtractMetaContent(html, "og:description")
            ?? fallbackInput?.Details;

        return new ScrapedPerformerDto
        {
            SourceScraperId = PerformerScraperId,
            Name = name,
            Gender = "Male",
            Details = CleanTvDetails(description),
            ImageUrl = imageUrl,
            Urls = [pageUrl]
        };
    }

    private static void InspectTvJsonLd(
        JsonElement element,
        ref string? title,
        ref string? description,
        ref string? date,
        ref string? imageUrl,
        List<string> performers)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                InspectTvJsonLd(item, ref title, ref description, ref date, ref imageUrl, performers);
            return;
        }

        if (element.ValueKind != JsonValueKind.Object)
            return;

        var type = TryGetJsonString(element, "@type");
        if (!string.Equals(type, "VideoObject", StringComparison.OrdinalIgnoreCase))
            return;

        title ??= TryGetJsonString(element, "name");
        description ??= TryGetJsonString(element, "description");
        date ??= ScraperUtilities.NormalizeIsoDate(TryGetJsonString(element, "uploadDate") ?? TryGetJsonString(element, "datePublished"));

        if (imageUrl == null && element.TryGetProperty("thumbnailUrl", out var thumbProp))
        {
            if (thumbProp.ValueKind == JsonValueKind.String)
                imageUrl = thumbProp.GetString();
            else if (thumbProp.ValueKind == JsonValueKind.Array)
                imageUrl = thumbProp.EnumerateArray().FirstOrDefault(x => x.ValueKind == JsonValueKind.String).GetString();
        }

        if (element.TryGetProperty("actor", out var actorProp))
        {
            if (actorProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var actor in actorProp.EnumerateArray())
                {
                    var actorName = actor.ValueKind == JsonValueKind.String
                        ? actor.GetString()
                        : TryGetJsonString(actor, "name");
                    if (!string.IsNullOrWhiteSpace(actorName))
                        performers.Add(actorName);
                }
            }
            else if (actorProp.ValueKind == JsonValueKind.Object)
            {
                var actorName = TryGetJsonString(actorProp, "name");
                if (!string.IsNullOrWhiteSpace(actorName))
                    performers.Add(actorName);
            }
        }
    }

    private static string? CleanTvTitle(string? rawTitle)
    {
        var cleaned = ScraperUtilities.CleanText(rawTitle);
        if (string.IsNullOrWhiteSpace(cleaned))
            return null;

        cleaned = Regex.Replace(cleaned, @"\s*\|\s*JustTheGays.*$", string.Empty, RegexOptions.IgnoreCase);
        cleaned = Regex.Replace(cleaned, @"\s*[-–—]\s*(?:gay porn|stream amateur gay porn|[^-–—|]*\bPorn\b).*$", string.Empty, RegexOptions.IgnoreCase);
        cleaned = Regex.Replace(cleaned, @"\s*[-–—]\s*JustTheGays(?:\.tv)?\s*$", string.Empty, RegexOptions.IgnoreCase);
        return ScraperUtilities.CleanText(cleaned);
    }

    private static string? CleanTvDetails(string? rawDetails)
    {
        var text = ScraperUtilities.CleanText(rawDetails);
        if (string.IsNullOrWhiteSpace(text))
            return null;

        text = Regex.Replace(text, @"(?:^|\s+)Find it here on JustTheGays.*$", string.Empty, RegexOptions.IgnoreCase);
        text = Regex.Replace(
            text,
            @"^(?:Get off while streaming|Make a mess while watching|Watch(?:\s+now\s+100%\s+free)?|Prepare to (?:blow a huge load while watching|enjoy watching)|Get hot and horny as you watch|Enjoy streaming|Stream)\s+.+?\s+in the [a-z-]+ new video [""“].*?[""”]\.?\s*",
            string.Empty,
            RegexOptions.IgnoreCase);
        text = Regex.Replace(
            text,
            @"(?:^|\s+)This video has plenty of [a-z-]+ .*? action that will .*?\.(?:\s+|$)",
            " ",
            RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\s*Stream '.*?' and more hot .*?$", string.Empty, RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\s*Watch all \d+ .*? videos streaming .*?$", string.Empty, RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\s*All \d+ .*? scenes stream free .*?$", string.Empty, RegexOptions.IgnoreCase);
        return ScraperUtilities.CleanText(text);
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

    private static string? ExtractTvSlug(string pageUrl)
    {
        if (!Uri.TryCreate(pageUrl, UriKind.Absolute, out var uri))
            return null;

        var match = SceneOrClipPathRegex.Match(uri.AbsolutePath);
        return match.Success ? match.Groups["slug"].Value : null;
    }

    private static string? ExtractTvCode(string pageUrl)
    {
        if (!Uri.TryCreate(pageUrl, UriKind.Absolute, out var uri))
            return null;

        var match = SceneOrClipPathRegex.Match(uri.AbsolutePath);
        if (!match.Success)
            return null;

        var kind = match.Groups["kind"].Value;
        var slug = match.Groups["slug"].Value;
        if (string.Equals(kind, "clip", StringComparison.OrdinalIgnoreCase))
            return slug;

        var suffixMatch = Regex.Match(slug, @"-([a-z0-9]{2,8})$", RegexOptions.IgnoreCase);
        return suffixMatch.Success ? suffixMatch.Groups[1].Value : slug;
    }

    private static string? ExtractJsStringProperty(string jsObjectText, string propertyName)
    {
        var match = Regex.Match(
            jsObjectText,
            $@"\b{Regex.Escape(propertyName)}\s*:\s*""(?<val>(?:[^""\\]|\\.)*)""");
        return match.Success ? ScraperUtilities.CleanText(Regex.Unescape(match.Groups["val"].Value)) : null;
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

    // justthegays.tv's firewall blocks clients that look automated; requests go through SiteRequestGate,
    // which paces them and stops on a block instead of retrying into it.
    internal static readonly TimeSpan SiteRequestInterval = TimeSpan.FromSeconds(2.5);

    private static readonly IReadOnlyDictionary<string, string> BrowserDocumentHeaders = new Dictionary<string, string>
    {
        ["Accept"] = "text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,*/*;q=0.8",
        ["sec-ch-ua"] = "\"Chromium\";v=\"131\", \"Not_A Brand\";v=\"24\"",
        ["sec-ch-ua-mobile"] = "?0",
        ["sec-ch-ua-platform"] = "\"macOS\"",
        ["sec-fetch-dest"] = "document",
        ["sec-fetch-mode"] = "navigate",
        ["sec-fetch-site"] = "none",
        ["upgrade-insecure-requests"] = "1"
    };

    private static async Task<string> FetchHtmlWithRetryAsync(
        HttpClient client,
        string url,
        CancellationToken ct,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        var merged = new Dictionary<string, string>(BrowserDocumentHeaders, StringComparer.OrdinalIgnoreCase);
        if (headers != null)
        {
            foreach (var (k, v) in headers)
                merged[k] = v;
        }

        Exception? lastEx = null;

        // Only server errors and dropped connections are retried. A 429 or a firewall block stops the
        // host in SiteRequestGate (SiteRateLimitedException propagates), and other 4xx answers are final.
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            if (attempt > 1)
            {
                var delay = (400 * (1 << (attempt - 1))) + Random.Shared.Next(50, 200);
                await Task.Delay(delay, ct);
            }

            try
            {
                return await SiteRequestGate.FetchHtmlAsync(client, url, SiteRequestInterval, ct, merged);
            }
            catch (HttpRequestException ex) when (ex.StatusCode is null || (int)ex.StatusCode >= 500)
            {
                lastEx = ex;
            }
            catch (Exception ex) when (ex is IOException or TimeoutException)
            {
                lastEx = ex;
            }
        }

        throw new InvalidOperationException($"Failed to fetch HTML from {url} after 3 attempts: {lastEx?.Message}", lastEx);
    }

    private HttpClient CreateHttpClient()
    {
        var factory = _services?.GetService<IHttpClientFactory>();
        return factory != null ? factory.CreateClient(VideoScraperId) : ScraperUtilities.CreateFallbackHttpClient();
    }
}
