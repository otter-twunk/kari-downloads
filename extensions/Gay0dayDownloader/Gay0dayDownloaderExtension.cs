using System.Text.Json;
using System.Text.RegularExpressions;
using Cove.Core.DTOs;
using Cove.Plugins;
using Cove.Sdk;
using KariDownloads.Shared;
using KariDownloads.Shared.Access;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Gay0dayDownloader;

public sealed class Gay0dayDownloaderExtension : CoveExtensionBase, IDownloaderProvider
{
    public const string PrimaryDownloaderId = "karinauts.downloaders.gay0day.video";
    public const string DefaultStudioName = "Gay0Day";
    private static readonly string[] SupportedDomains = ["gay0day.com"];

    private static readonly Regex VideoIdRegex = new(@"/videos/(?<id>\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SponsoredByRegex = new(@"Sponsored by:\s*<a\b[^>]*>(?<studio>.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex ModelsBlockRegex = new(@"Models:\s*(?<models>.*?)(?:</div>|Tags:|Sponsored by:)", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex TagsBlockRegex = new(@"Tags:\s*(?<tags>.*?)(?:</div>|Models:|Sponsored by:)", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex AnchorTextRegex = new(@"<a\b[^>]*>(?<text>.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (ResolvedMediaPage Page, DateTime Expiry)> _pageCache =
        new(StringComparer.OrdinalIgnoreCase);

    private IServiceProvider? _services;
    private IConfiguration? _configuration;

    private static readonly DownloaderDescriptor PrimaryDescriptor = new(
        PrimaryDownloaderId,
        "Gay0day Downloader",
        DownloaderEntity.Video,
        ["https://gay0day.com/*", "https://*.gay0day.com/*"],
        DownloaderCapabilities.InlineMetadata | DownloaderCapabilities.MultiQuality);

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

        var pageInfo = await TryInspectPageAsync(url, host: null, ct);
        var qualityOptions = pageInfo?.Streams
            .Where(s => !string.IsNullOrWhiteSpace(s.QualityId))
            .Select(s => new DownloaderQualityOption(s.QualityId, s.Height != null ? $"{s.Height}p" : s.QualityId) { Height = s.Height })
            .DistinctBy(q => q.Id)
            .ToList();

        return new DownloaderUrlMatch(
            PrimaryDescriptor.Id,
            url,
            QualityOptions: qualityOptions is { Count: > 0 } ? qualityOptions : null,
            Label: pageInfo?.Title ?? DownloaderUtilities.DeriveTitleFromUrl(url, "Gay0day Downloader"));
    }

    public async Task<DownloaderResult?> DownloadAsync(
        DownloaderRequest request,
        IDownloaderHost host,
        CancellationToken ct)
    {
        if (!string.Equals(request.DownloaderId, PrimaryDescriptor.Id, StringComparison.OrdinalIgnoreCase))
            return null;

        if (!IsSupportedUrl(request.Url))
            throw new InvalidOperationException($"Unsupported URL for Gay0day Downloader: {request.Url}");

        host.ReportProgress(5.0, "Inspecting media page...");
        var pageInfo = await InspectPageAsync(request.Url, host, ct);

        var selectedStream = SelectStream(pageInfo.Streams, request.QualityId, request.MaxHeight)
            ?? throw new InvalidOperationException($"Could not locate a suitable video stream for {request.Url}");

        host.ReportProgress(10.0, "Starting media stream download...");
        var extension = DownloaderUtilities.EnsureExtensionFromUrl(selectedStream.VideoUrl.TrimEnd('/'), ".mp4");
        var originalFileName = DownloaderUtilities.SanitizeFileName(pageInfo.Title) + extension;
        var localFileName = "downloaded" + extension;

        var localPath = await DownloaderUtilities.DownloadToTempFileAsync(
            CreateHttpClient(host),
            selectedStream.VideoUrl,
            host,
            localFileName,
            ct,
            headers: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Referer"] = pageInfo.PageUrl });

        return await MediaFinalizer.CompleteVideoAsync(new DownloaderResult(
            LocalPath: Path.GetFileName(localPath),
            OriginalFilename: originalFileName,
            InlineVideoMetadata: new ScrapedVideoDto
            {
                Title = pageInfo.Title,
                Code = pageInfo.Code,
                Date = pageInfo.Date,
                Details = pageInfo.Description,
                ImageUrl = pageInfo.ImageUrl,
                Urls = [request.SourceUrl ?? request.Url],
                StudioName = pageInfo.StudioName ?? DefaultStudioName,
                PerformerNames = pageInfo.PerformerNames,
                TagNames = pageInfo.TagNames
            }), host, FfmpegLocator.Resolve(_configuration, "karinauts.downloaders.gay0day"), ct);
    }

    public static bool IsSupportedUrl(string? url)
    {
        return DownloaderUtilities.IsHttpUrl(url)
            && DownloaderUtilities.IsAnyHost(url, SupportedDomains);
    }

    internal async Task<ResolvedMediaPage?> TryInspectPageAsync(string url, IDownloaderHost? host, CancellationToken ct)
    {
        try
        {
            return await InspectPageAsync(url, host, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (AccessWire.TryRead(ex, out _))
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    internal async Task<ResolvedMediaPage> InspectPageAsync(string url, IDownloaderHost? host, CancellationToken ct)
    {
        var revision = await KariDownloadsBridge.GetSiteRevisionAsync("gay0day.com", ct);
        var cacheKey = $"{url}|{revision}";
        if (_pageCache.TryGetValue(cacheKey, out var entry) && entry.Expiry > DateTime.UtcNow)
            return entry.Page;

        var doc = await RequestExecutor.FetchDocumentAsync(
            CreateHttpClient(host),
            new Uri(url),
            AccessOperation.Page,
            ct,
            parserVersion: "gay0day-v2");

        var parsed = ParsePage(doc.Body, doc.FinalUri.AbsoluteUri);
        _pageCache[cacheKey] = (parsed, DateTime.UtcNow.AddMinutes(5));
        return parsed;
    }

    internal static ResolvedMediaPage ParsePage(string html, string url)
    {
        var streams = ExtractMediaStreams(html, url);
        if (streams.Count == 0)
            throw new InvalidOperationException($"Could not locate a direct media stream on {url}");

        var fallbackTitle = DownloaderUtilities.DeriveTitleFromUrl(url, "Gay0day Video");
        var rawTitle = DownloaderUtilities.ExtractFirstMatch(html, @"(?is)<div\b[^>]*class\s*=\s*['""][^'""]*\bheadline\b[^'""]*['""][^>]*>\s*<h1[^>]*>(.*?)</h1>")
            ?? DownloaderUtilities.ExtractFirstMatch(html, @"(?is)<h1[^>]*>(.*?)</h1>")
            ?? DownloaderUtilities.ExtractMetaContent(html, "og:title")
            ?? DownloaderUtilities.ExtractHtmlTitle(html);

        var title = ScraperUtilities.CleanText(rawTitle) ?? fallbackTitle;
        if (title.EndsWith(" @ Gay0Day", StringComparison.OrdinalIgnoreCase))
            title = title[..^10].Trim();

        var description = DownloaderUtilities.ExtractMetaContent(html, "og:description")
            ?? DownloaderUtilities.ExtractMetaContent(html, "description");

        string? code = null;
        var codeMatch = VideoIdRegex.Match(url);
        if (codeMatch.Success)
            code = codeMatch.Groups["id"].Value;

        string? date = null;
        string? imageUrl = DownloaderUtilities.ExtractMetaContent(html, "og:image");
        string? studioName = null;
        var performers = new List<string>();
        var tags = new List<string>();

        // Inspect JSON-LD blocks
        foreach (var doc in DownloaderUtilities.ExtractJsonLdBlocks(html))
        {
            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("@type", out var typeProp) && typeProp.ValueEquals("VideoObject"))
                {
                    if (string.IsNullOrWhiteSpace(title) || title == fallbackTitle)
                    {
                        if (root.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String)
                            title = nameProp.GetString() ?? title;
                    }

                    if (string.IsNullOrWhiteSpace(description) && root.TryGetProperty("description", out var descProp) && descProp.ValueKind == JsonValueKind.String)
                        description = descProp.GetString();

                    if (root.TryGetProperty("uploadDate", out var uploadDateProp) && uploadDateProp.ValueKind == JsonValueKind.String)
                        date = ScraperUtilities.NormalizeIsoDate(uploadDateProp.GetString());

                    if (string.IsNullOrWhiteSpace(imageUrl) && root.TryGetProperty("thumbnailUrl", out var thumbProp) && thumbProp.ValueKind == JsonValueKind.String)
                        imageUrl = thumbProp.GetString();
                }
            }
        }

        // Scoped HTML fallbacks / specifics for Gay0day
        var studio = ExtractStudio(html, studioName ?? DefaultStudioName);
        var performersList = ExtractPerformers(html);
        if (performersList.Count > 0)
            performers.AddRange(performersList);

        var tagsList = ExtractTags(html, tags);

        return new ResolvedMediaPage(
            PageUrl: url,
            Title: title,
            Code: code,
            Streams: streams,
            Description: description,
            Date: date,
            ImageUrl: imageUrl,
            StudioName: studio,
            PerformerNames: ScraperUtilities.DeduplicateStrings(performers),
            TagNames: ScraperUtilities.DeduplicateStrings(tagsList));
    }

    internal static string ExtractVideoDetailsSection(string html)
    {
        var tabMatch = Regex.Match(
            html,
            @"(?is)<div\b[^>]*\bid=['""]tab_video_info['""][^>]*>(?<content>.*?)(?=<div\b[^>]*\bid=['""]tab_|<div\b[^>]*class=['""][^'""]*\bfooter|<div\b[^>]*class=['""][^'""]*\blist-videos|<!-- BROWSE|</body>|$)");
        if (tabMatch.Success)
            return tabMatch.Groups["content"].Value;

        var blockMatch = Regex.Match(
            html,
            @"(?is)<div\b[^>]*class=['""][^'""]*\bblock-details\b[^'""]*['""][^>]*>(?<content>.*?)(?=<div\b[^>]*\bid=['""]tab_|<div\b[^>]*class=['""][^'""]*\bfooter|<div\b[^>]*class=['""][^'""]*\blist-videos|<!-- BROWSE|</body>|$)");
        if (blockMatch.Success)
            return blockMatch.Groups["content"].Value;

        var infoMatch = Regex.Match(
            html,
            @"(?is)<div\b[^>]*class=['""][^'""]*\bvideo-info\b[^'""]*['""][^>]*>(?<content>.*?)(?=<div\b[^>]*class=['""][^'""]*\bfooter|<div\b[^>]*class=['""][^'""]*\blist-videos|<!-- BROWSE|</body>|$)");
        if (infoMatch.Success)
            return infoMatch.Groups["content"].Value;

        return string.Empty;
    }

    internal static List<string> ExtractPerformers(string html)
    {
        var performers = new List<string>();
        var detailsSection = ExtractVideoDetailsSection(html);
        if (string.IsNullOrWhiteSpace(detailsSection))
            return performers;

        var modelsItemMatch = Regex.Match(
            detailsSection,
            @"(?is)<div\b[^>]*class=['""][^'""]*\bitem\b[^'""]*['""][^>]*>\s*Models:\s*(?<content>.*?)</div>");

        var modelsBlock = modelsItemMatch.Success
            ? modelsItemMatch.Groups["content"].Value
            : Regex.Match(detailsSection, @"(?is)\bModels:\s*(?<content>.*?)(?:</div>|<div\b|Tags:|Sponsored by:)").Groups["content"].Value;

        if (!string.IsNullOrWhiteSpace(modelsBlock))
        {
            foreach (Match anchor in Regex.Matches(modelsBlock, @"(?is)<a\b[^>]*href=['""][^'""]*/models/[^/'""]+/?['""][^>]*>(?<name>[^<]+)</a>"))
            {
                var name = ScraperUtilities.CleanText(anchor.Groups["name"].Value);
                if (!string.IsNullOrWhiteSpace(name) && !name.Equals("PornStars", StringComparison.OrdinalIgnoreCase))
                    performers.Add(name);
            }
        }

        return ScraperUtilities.DeduplicateStrings(performers);
    }

    internal static string ExtractStudio(string html, string defaultStudio = DefaultStudioName)
    {
        var detailsSection = ExtractVideoDetailsSection(html);
        if (!string.IsNullOrWhiteSpace(detailsSection))
        {
            var sponsorMatch = Regex.Match(
                detailsSection,
                @"(?is)<div\b[^>]*class=['""][^'""]*\bitem\b[^'""]*['""][^>]*>\s*Sponsored by:\s*<a\b[^>]*>(?<studio>[^<]+)</a>");

            if (!sponsorMatch.Success)
                sponsorMatch = Regex.Match(detailsSection, @"(?is)Sponsored by:\s*<a\b[^>]*>(?<studio>[^<]+)</a>");

            if (sponsorMatch.Success)
            {
                var studio = ScraperUtilities.CleanText(sponsorMatch.Groups["studio"].Value);
                if (!string.IsNullOrWhiteSpace(studio))
                    return studio;
            }
        }

        return defaultStudio;
    }

    internal static List<string> ExtractTags(string html, IReadOnlyList<string>? fallbackTags = null)
    {
        var tags = new List<string>();
        var detailsSection = ExtractVideoDetailsSection(html);
        if (!string.IsNullOrWhiteSpace(detailsSection))
        {
            var tagsItemMatch = Regex.Match(
                detailsSection,
                @"(?is)<div\b[^>]*class=['""][^'""]*\bitem\b[^'""]*['""][^>]*>\s*Tags:\s*(?<content>.*?)</div>");

            var tagsBlock = tagsItemMatch.Success
                ? tagsItemMatch.Groups["content"].Value
                : Regex.Match(detailsSection, @"(?is)\bTags:\s*(?<content>.*?)(?:</div>|<div\b|Models:|Sponsored by:)").Groups["content"].Value;

            if (!string.IsNullOrWhiteSpace(tagsBlock))
            {
                foreach (Match anchor in Regex.Matches(tagsBlock, @"(?is)<a\b[^>]*href=['""][^'""]*/tags/[^/'""]+/?['""][^>]*>(?<tag>[^<]+)</a>"))
                {
                    var tag = ScraperUtilities.CleanText(anchor.Groups["tag"].Value);
                    if (!string.IsNullOrWhiteSpace(tag))
                        tags.Add(tag);
                }
            }
        }

        if (tags.Count == 0 && fallbackTags != null)
        {
            foreach (var t in fallbackTags)
            {
                if (!t.Equals("gay porn", StringComparison.OrdinalIgnoreCase)
                    && !t.Equals("gayporn", StringComparison.OrdinalIgnoreCase)
                    && !t.Equals("gay xxx", StringComparison.OrdinalIgnoreCase)
                    && !t.Equals("gay0day", StringComparison.OrdinalIgnoreCase)
                    && !t.Equals("gay sex", StringComparison.OrdinalIgnoreCase)
                    && !t.Equals("gay tube", StringComparison.OrdinalIgnoreCase)
                    && !t.Equals("gay porn stars", StringComparison.OrdinalIgnoreCase))
                {
                    tags.Add(t);
                }
            }
        }

        return ScraperUtilities.DeduplicateStrings(tags);
    }

    internal static List<MediaStream> ExtractMediaStreams(string html, string pageUrl)
    {
        var streams = new List<MediaStream>();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Check all <source> tags with src and optional title/label/res
        foreach (Match match in Regex.Matches(html, @"(?is)<source\b[^>]*\bsrc\s*=\s*['""](?<url>[^'""]+)['""][^>]*>"))
        {
            var raw = match.Groups["url"].Value.Trim();
            var resolved = ResolveUrl(raw, pageUrl);
            if (!string.IsNullOrWhiteSpace(resolved) && seenUrls.Add(resolved))
            {
                var tag = match.Value;
                var resMatch = Regex.Match(tag, @"(?:title|label|res|size)\s*=\s*['""](?<q>[^'""]+)['""]", RegexOptions.IgnoreCase);
                var qStr = resMatch.Success ? resMatch.Groups["q"].Value.Trim() : null;
                var height = ParseHeight(qStr ?? resolved);
                var qId = qStr ?? (height != null ? $"{height}p" : "default");
                streams.Add(new MediaStream(resolved, qId, height, streams.Count == 0));
            }
        }

        // 2. Check JSON-LD contentUrl
        foreach (var doc in DownloaderUtilities.ExtractJsonLdBlocks(html))
        {
            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("contentUrl", out var contentUrlProp) && contentUrlProp.ValueKind == JsonValueKind.String)
                {
                    var raw = contentUrlProp.GetString()?.Trim();
                    var resolved = ResolveUrl(raw ?? "", pageUrl);
                    if (!string.IsNullOrWhiteSpace(resolved) && seenUrls.Add(resolved))
                    {
                        var height = ParseHeight(resolved);
                        streams.Add(new MediaStream(resolved, height != null ? $"{height}p" : "default", height, streams.Count == 0));
                    }
                }
            }
        }

        // 3. OpenGraph video meta
        var candidate = DownloaderUtilities.ExtractMetaContent(html, "og:video:secure_url")
            ?? DownloaderUtilities.ExtractMetaContent(html, "og:video:url")
            ?? DownloaderUtilities.ExtractMetaContent(html, "og:video");

        if (!string.IsNullOrWhiteSpace(candidate))
        {
            var resolved = ResolveUrl(candidate, pageUrl);
            if (!string.IsNullOrWhiteSpace(resolved) && seenUrls.Add(resolved))
            {
                var height = ParseHeight(resolved);
                streams.Add(new MediaStream(resolved, height != null ? $"{height}p" : "default", height, streams.Count == 0));
            }
        }

        // 4. Raw mp4 stream link
        var rawMatch = Regex.Match(html, @"(?is)(https?://[^'""<>\s]+\.(?:mp4|m4v)(?:[/?][^'""<>\s]*)?)");
        if (rawMatch.Success)
        {
            var resolved = ResolveUrl(rawMatch.Value, pageUrl);
            if (!string.IsNullOrWhiteSpace(resolved) && seenUrls.Add(resolved))
            {
                var height = ParseHeight(resolved);
                streams.Add(new MediaStream(resolved, height != null ? $"{height}p" : "default", height, streams.Count == 0));
            }
        }

        return streams;
    }

    internal static MediaStream? SelectStream(IReadOnlyList<MediaStream> streams, string? requestedQualityId, int? maxHeight)
    {
        if (streams.Count == 0)
            return null;

        if (!string.IsNullOrWhiteSpace(requestedQualityId))
        {
            var match = streams.FirstOrDefault(s => string.Equals(s.QualityId, requestedQualityId, StringComparison.OrdinalIgnoreCase));
            if (match != null)
                return match;
        }

        var candidates = streams.AsEnumerable();
        if (maxHeight is > 0)
        {
            var withinLimit = candidates.Where(s => s.Height == null || s.Height <= maxHeight.Value).ToList();
            if (withinLimit.Count > 0)
                candidates = withinLimit;
        }

        return candidates
            .OrderByDescending(s => s.Height ?? 0)
            .ThenByDescending(s => s.IsDefault)
            .FirstOrDefault();
    }

    private static int? ParseHeight(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var trimmed = text.Trim();
        var isUrl = trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains('/');

        var pattern = isUrl
            ? @"(?<!\d)(2160|1440|1080|720|540|480|360|240|144)p(?![a-z0-9])"
            : @"(?<!\d)(2160|1440|1080|720|540|480|360|240|144)p?(?!\d)";

        var numMatch = Regex.Match(trimmed, pattern, RegexOptions.IgnoreCase);
        if (numMatch.Success && int.TryParse(numMatch.Groups[1].Value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var h))
            return h;

        return null;
    }

    internal static string? ExtractMediaUrl(string html, string pageUrl)
    {
        var streams = ExtractMediaStreams(html, pageUrl);
        return streams.FirstOrDefault()?.VideoUrl;
    }

    private static string? ResolveUrl(string candidate, string pageUrl)
    {
        if (string.IsNullOrWhiteSpace(candidate))
            return null;

        if (Uri.TryCreate(candidate, UriKind.Absolute, out var absolute))
            return absolute.ToString();

        if (Uri.TryCreate(new Uri(pageUrl), candidate, out var relative))
            return relative.ToString();

        return null;
    }

    private HttpClient CreateHttpClient(IDownloaderHost? host = null)
    {
        if (host != null)
            return host.HttpClients.CreateClient(PrimaryDownloaderId);

        var factory = _services?.GetService<IHttpClientFactory>();
        return factory != null ? factory.CreateClient(PrimaryDownloaderId) : DownloaderUtilities.CreateFallbackHttpClient();
    }

    internal sealed record MediaStream(
        string VideoUrl,
        string QualityId,
        int? Height,
        bool IsDefault);

    internal sealed record ResolvedMediaPage(
        string PageUrl,
        string Title,
        string? Code,
        List<MediaStream> Streams,
        string? Description,
        string? Date,
        string? ImageUrl,
        string? StudioName,
        List<string> PerformerNames,
        List<string> TagNames)
    {
        public string MediaUrl => Streams.FirstOrDefault()?.VideoUrl ?? string.Empty;
    }
}
