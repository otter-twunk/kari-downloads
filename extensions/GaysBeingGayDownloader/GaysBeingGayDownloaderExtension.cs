using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cove.Core.DTOs;
using Cove.Plugins;
using Cove.Sdk;
using KariDownloads.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace GaysBeingGayDownloader;

public sealed class GaysBeingGayDownloaderExtension : CoveExtensionBase, IDownloaderProvider
{
    // gaysbeinggay.com sits behind a Sucuri firewall that rate-limits bursts; see SiteRequestGate.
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

    private static readonly Regex VideoPathRegex = new(
        @"^/video/(?<slug>[a-zA-Z0-9_%-]+)(?:/embed)?/?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex WpJsonVideoRegex = new(
        @"^/wp-json/wp/v2/video/(?<id>\d+)/?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex VideopackUrlRegex = new(
        @"\[videopack\]\s*(?<url>https?:/+[^\s\[\]""'<>]+)\s*\[/videopack\]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HtmlSourceTagRegex = new(
        @"<(?:video|source)\b[^>]*\bsrc\s*=\s*['""](?<url>https?:/+[^'""\s<>]+\.(?:mp4|m4v|webm)(?:\?[^'""\s<>]*)?)['""]",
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
        DownloaderCapabilities.InlineMetadata);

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

        host.ReportProgress(5.0, "Inspecting GaysBeingGay.com media page...");
        var client = CreateHttpClient(host);
        var normalizedUrl = NormalizeSupportedUrl(request.Url);
        var pageInfo = await InspectPageAsync(normalizedUrl, client, ct);

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Referer"] = "https://gaysbeinggay.com/"
        };

        var extension = DownloaderUtilities.EnsureExtensionFromUrl(pageInfo.MediaUrl, ".mp4");
        var localFileName = "downloaded" + extension;
        var localPath = await DownloaderUtilities.DownloadToTempFileAsync(
            client,
            pageInfo.MediaUrl,
            host,
            localFileName,
            ct,
            headers: headers);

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

        if (VideoPathRegex.IsMatch(uri.AbsolutePath) || WpJsonVideoRegex.IsMatch(uri.AbsolutePath))
            return true;

        if (uri.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)
            || uri.AbsolutePath.EndsWith(".m4v", StringComparison.OrdinalIgnoreCase)
            || uri.AbsolutePath.EndsWith(".webm", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var query = uri.Query;
        return Regex.IsMatch(query, @"(?:^\?|&)(?:p|video_id)=\d+\b", RegexOptions.IgnoreCase);
    }

    public static string NormalizeSupportedUrl(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            return url;

        if (DownloaderUtilities.IsHost(uri, "gaysbeinggay.com"))
        {
            var match = VideoPathRegex.Match(uri.AbsolutePath);
            if (match.Success)
            {
                var slug = match.Groups["slug"].Value;
                return $"https://gaysbeinggay.com/video/{slug}/";
            }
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

        if (WpJsonVideoRegex.IsMatch(uri.AbsolutePath))
        {
            var json = await SiteRequestGate.FetchHtmlAsync(client, url, SiteRequestInterval, ct);
            var jsonPage = ParseWpJson(json, url);
            _pageCache[cacheKey] = (jsonPage, DateTime.UtcNow.AddMinutes(10));
            return jsonPage;
        }

        var html = await SiteRequestGate.FetchHtmlAsync(client, url, SiteRequestInterval, ct);
        if (Is404Html(html))
        {
            var searchTerms = ExtractSearchTermsFromUrl(url);
            if (!string.IsNullOrWhiteSpace(searchTerms))
            {
                var searchApiUrl = $"https://gaysbeinggay.com/wp-json/wp/v2/search?subtype=video&per_page=5&search={Uri.EscapeDataString(searchTerms)}";
                try
                {
                    var searchJson = await SiteRequestGate.FetchHtmlAsync(client, searchApiUrl, SiteRequestInterval, ct);
                    using var doc = JsonDocument.Parse(searchJson);
                    if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0)
                    {
                        var resolvedUrl = TryGetJsonString(doc.RootElement[0], "url");
                        if (!string.IsNullOrWhiteSpace(resolvedUrl) && !string.Equals(resolvedUrl, url, StringComparison.OrdinalIgnoreCase))
                        {
                            var resolvedPage = await InspectPageAsync(resolvedUrl, client, ct);
                            _pageCache[cacheKey] = (resolvedPage, DateTime.UtcNow.AddMinutes(10));
                            return resolvedPage;
                        }
                    }
                }
                catch (Exception ex) when (ex is not SiteRateLimitedException)
                {
                    // Fall through to error
                }
            }

            throw new InvalidOperationException($"The video at {url} has moved or is no longer available (404 Page Not Found).");
        }

        var parsedHtml = ParseHtml(html, url, allowMissingMedia: true);
        if (!string.IsNullOrWhiteSpace(parsedHtml.MediaUrl))
        {
            _pageCache[cacheKey] = (parsedHtml, DateTime.UtcNow.AddMinutes(10));
            if (!string.Equals(parsedHtml.PageUrl, url, StringComparison.OrdinalIgnoreCase))
                _pageCache[$"{parsedHtml.PageUrl}|{revision}"] = (parsedHtml, DateTime.UtcNow.AddMinutes(10));
            return parsedHtml;
        }

        var wpApiUrl = ExtractWpJsonUrl(html, url);
        if (!string.IsNullOrWhiteSpace(wpApiUrl))
        {
            var apiJson = await SiteRequestGate.FetchHtmlAsync(client, wpApiUrl, SiteRequestInterval, ct);
            var merged = MergeHtmlAndWpJson(parsedHtml, ParseWpJson(apiJson, url));
            _pageCache[cacheKey] = (merged, DateTime.UtcNow.AddMinutes(10));
            if (!string.Equals(merged.PageUrl, url, StringComparison.OrdinalIgnoreCase))
                _pageCache[$"{merged.PageUrl}|{revision}"] = (merged, DateTime.UtcNow.AddMinutes(10));
            return merged;
        }

        throw new InvalidOperationException($"Could not locate a media stream on {url}");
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

        var sourceMatch = HtmlSourceTagRegex.Match(html);
        if (sourceMatch.Success)
            return NormalizeMediaUrl(sourceMatch.Groups["url"].Value, pageUrl);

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
            if (pathMatch.Success)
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
        if (!pathMatch.Success)
            return null;

        var slug = pathMatch.Groups["slug"].Value;
        slug = Regex.Replace(slug, @"^\d+-+", string.Empty);
        slug = Regex.Replace(slug, @"-\d+(?:-\d+)*$", string.Empty);

        var terms = slug.Replace('-', ' ').Trim();
        return string.IsNullOrWhiteSpace(terms) ? null : terms;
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
