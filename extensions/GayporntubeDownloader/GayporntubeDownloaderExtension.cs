using System.Net;
using System.Text.RegularExpressions;
using Cove.Core.DTOs;
using Cove.Plugins;
using Cove.Sdk;
using KariDownloads.Shared;
using KariDownloads.Shared.Access;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace GayporntubeDownloader;

public sealed class GayporntubeDownloaderExtension : CoveExtensionBase, IDownloaderProvider
{
    public const string ExtensionId = "karinauts.downloaders.gayporntube";
    public const string PrimaryDownloaderId = "karinauts.downloaders.gayporntube.video";
    public const string StudioName = "GayPornTube";
    private const int ParallelMaxConcurrency = 6;
    private const long ParallelChunkSizeBytes = 1024 * 1024;
    private static readonly TimeSpan ParallelIdleReadTimeout = TimeSpan.FromSeconds(18);
    private static readonly string[] SupportedDomains = ["gayporntube.com"];

    private static readonly Regex VideoPathRegex = new(
        @"^/(?:video|embed)/\d+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex VideoIdRegex = new(
        @"/(?:video|embed)/(?<id>\d+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TitleSuffixRegex = new(
        @"\s*(?:\||-)\s*GayPornTube(?:\.com)?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CategoryAnchorRegex = new(
        @"(?is)<div[^>]*class=""[^""]*video-info-categories[^""]*""[^>]*>(?<content>.*?)</div>",
        RegexOptions.Compiled);

    private static readonly Regex AnchorTextRegex = new(
        @"(?is)<a\b[^>]*>(?<name>[^<]+)</a>",
        RegexOptions.Compiled);

    private static readonly Regex VideoSourceRegex = new(
        @"(?is)<source\b[^>]*src=['""](?<url>[^'""]+)['""]",
        RegexOptions.Compiled);

    private static readonly Regex VideoTagSrcRegex = new(
        @"(?is)<video\b[^>]*src=['""](?<url>[^'""]+)['""]",
        RegexOptions.Compiled);

    private static readonly Regex VideoPosterRegex = new(
        @"(?is)<video\b[^>]*poster=['""](?<url>[^'""]+)['""]",
        RegexOptions.Compiled);

    private static readonly Regex GetFileUrlRegex = new(
        @"(?is)(?:https?://[^'""<>\s]+)?/get_file/\d+/[a-f0-9]+/\d+/\d+/\d+\.mp4[^\s'""]*",
        RegexOptions.Compiled);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (ResolvedMediaPage Page, DateTime Expiry)> _pageCache =
        new(StringComparer.OrdinalIgnoreCase);

    private IServiceProvider? _services;
    private IConfiguration? _configuration;

    private static readonly DownloaderDescriptor PrimaryDescriptor = new(
        PrimaryDownloaderId,
        "GayPornTube Downloader",
        DownloaderEntity.Video,
        ["https://gayporntube.com/video/*", "https://*.gayporntube.com/video/*", "https://gayporntube.com/embed/*", "https://*.gayporntube.com/embed/*"],
        DownloaderCapabilities.InlineMetadata
            | DownloaderCapabilities.MultiQuality
            | DownloaderCapabilities.RangeRequests
            | DownloaderCapabilities.ResumeSupported);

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

    public Task<DownloaderUrlMatch?> MatchAsync(string url, CancellationToken ct)
    {
        if (!IsSupportedUrl(url))
            return Task.FromResult<DownloaderUrlMatch?>(null);

        return Task.FromResult<DownloaderUrlMatch?>(new DownloaderUrlMatch(
            PrimaryDescriptor.Id,
            url,
            QualityOptions: null,
            Label: DownloaderUtilities.DeriveTitleFromUrl(url, "GayPornTube Downloader")));
    }

    public async Task<DownloaderResult?> DownloadAsync(
        DownloaderRequest request,
        IDownloaderHost host,
        CancellationToken ct)
    {
        if (!string.Equals(request.DownloaderId, PrimaryDescriptor.Id, StringComparison.OrdinalIgnoreCase))
            return null;

        if (!IsSupportedUrl(request.Url))
            throw new InvalidOperationException($"Unsupported URL for GayPornTube Downloader: {request.Url}");

        host.ReportProgress(5.0, "Inspecting GayPornTube video page...");
        var pageInfo = await InspectPageAsync(request.Url, host, ct);

        var orderedStreams = OrderStreamsForSelection(pageInfo.Streams, request.QualityId, request.MaxHeight);
        if (orderedStreams.Count == 0)
            throw new InvalidOperationException($"Could not locate a suitable video stream for {request.Url}");

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Referer"] = pageInfo.PageUrl
        };

        var client = CreateHttpClient(host);
        string? localPath = null;
        string extension = ".mp4";
        Exception? lastStreamError = null;

        for (var i = 0; i < orderedStreams.Count; i++)
        {
            var candidate = orderedStreams[i];
            extension = DownloaderUtilities.EnsureExtensionFromUrl(candidate.VideoUrl, ".mp4");
            var localFileName = "downloaded" + extension;

            host.ReportProgress(15.0, "Downloading video stream (parallel chunks)...");
            try
            {
                // GayPornTube's remote_control.php throttles single connections (~120-164 KB/s after a ~1 MB burst)
                // and terminates long-running PHP responses after ~60s (HttpIOException: ResponseEnded).
                // Parallel 1 MB Range chunks keep each request inside the unthrottled burst window (~3s)
                // with per-read idle timeouts and mid-chunk byte-offset resume.
                localPath = await DownloaderUtilities.DownloadToTempFileParallelAsync(
                    client,
                    candidate.VideoUrl,
                    host,
                    localFileName,
                    ct,
                    headers: headers,
                    startProgress: 15.0,
                    endProgress: 95.0,
                    maxConcurrency: ParallelMaxConcurrency,
                    chunkSizeBytes: ParallelChunkSizeBytes,
                    idleReadTimeout: ParallelIdleReadTimeout,
                    maxAttemptsPerChunk: 6);
                break;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (AccessWire.TryRead(ex, out _))
            {
                throw;
            }
            catch (Exception ex) when (i + 1 < orderedStreams.Count)
            {
                lastStreamError = ex;
            }
        }

        if (string.IsNullOrWhiteSpace(localPath))
            throw new InvalidOperationException($"Failed to download video stream for {request.Url}: {lastStreamError?.Message}", lastStreamError);

        var originalFileName = DownloaderUtilities.SanitizeFileName(pageInfo.Title) + extension;

        return await MediaFinalizer.CompleteVideoAsync(new DownloaderResult(
            LocalPath: Path.GetFileName(localPath),
            OriginalFilename: originalFileName,
            InlineVideoMetadata: new ScrapedVideoDto
            {
                Title = pageInfo.Title,
                Code = pageInfo.VideoId,
                Date = pageInfo.Date,
                Details = pageInfo.Description,
                ImageUrl = pageInfo.PosterUrl,
                Urls = [request.SourceUrl ?? request.Url],
                StudioName = StudioName,
                PerformerNames = pageInfo.PerformerNames,
                TagNames = pageInfo.TagNames
            }),
            host,
            FfmpegLocator.Resolve(_configuration, ExtensionId),
            ct,
            requestUrl: request.Url);
    }

    public static bool IsSupportedUrl(string? url)
    {
        if (!DownloaderUtilities.IsHttpUrl(url) || !DownloaderUtilities.IsAnyHost(url, SupportedDomains))
            return false;

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        return VideoPathRegex.IsMatch(uri.AbsolutePath);
    }

    public static string NormalizeVideoUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            return url;

        var host = uri.Host;
        if (host.Equals("gayporntube.com", StringComparison.OrdinalIgnoreCase))
            host = "www.gayporntube.com";

        var path = uri.AbsolutePath;
        var videoMatch = Regex.Match(path, @"^/video/(?<id>\d+)(?:/(?<slug>[^/?#]+))?/?$", RegexOptions.IgnoreCase);
        if (videoMatch.Success)
        {
            var id = videoMatch.Groups["id"].Value;
            var slug = videoMatch.Groups["slug"].Value;
            if (string.IsNullOrWhiteSpace(slug))
                slug = "video";

            return $"https://{host}/video/{id}/{slug}";
        }

        var embedMatch = Regex.Match(path, @"^/embed/(?<id>\d+)/?$", RegexOptions.IgnoreCase);
        if (embedMatch.Success)
        {
            var id = embedMatch.Groups["id"].Value;
            return $"https://{host}/video/{id}/video";
        }

        return uri.ToString();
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
        var revision = await KariDownloadsBridge.GetSiteRevisionAsync("gayporntube.com", ct);
        var targetUrl = NormalizeVideoUrl(url);
        var urlKey = $"{url}|{revision}";
        var targetKey = $"{targetUrl}|{revision}";

        if (_pageCache.TryGetValue(urlKey, out var cached) && cached.Expiry > DateTime.UtcNow)
            return cached.Page;

        if (_pageCache.TryGetValue(targetKey, out var targetCached) && targetCached.Expiry > DateTime.UtcNow)
            return targetCached.Page;

        var client = CreateHttpClient(host);

        try
        {
            var doc = await RequestExecutor.FetchDocumentAsync(
                client,
                new Uri(targetUrl),
                AccessOperation.Page,
                ct,
                parserVersion: "gayporntube-v2");
            var parsed = ParsePage(doc.Body, doc.FinalUri.AbsoluteUri);
            _pageCache[urlKey] = (parsed, DateTime.UtcNow.AddMinutes(10));
            _pageCache[targetKey] = (parsed, DateTime.UtcNow.AddMinutes(10));
            return parsed;
        }
        catch (Exception ex) when (ex is HttpRequestException ||
            (AccessWire.TryRead(ex, out var f) && f!.Kind == AccessKind.ContentUnavailable))
        {
            // Fallback to embed endpoint if video page returned 404/unavailable
            var idMatch = VideoIdRegex.Match(url);
            if (idMatch.Success && !targetUrl.Contains("/embed/"))
            {
                var embedUrl = $"https://www.gayporntube.com/embed/{idMatch.Groups["id"].Value}";
                var embedDoc = await RequestExecutor.FetchDocumentAsync(
                    client,
                    new Uri(embedUrl),
                    AccessOperation.Embed,
                    ct,
                    parserVersion: "gayporntube-v2");
                var embedPage = ParsePage(embedDoc.Body, embedUrl);
                _pageCache[urlKey] = (embedPage, DateTime.UtcNow.AddMinutes(10));
                _pageCache[$"{embedUrl}|{revision}"] = (embedPage, DateTime.UtcNow.AddMinutes(10));
                return embedPage;
            }
            throw;
        }
    }

    public static ResolvedMediaPage ParsePage(string html, string url)
    {
        var rawTitle = DownloaderUtilities.ExtractHtmlTitle(html)
            ?? DownloaderUtilities.ExtractFirstMatch(html, @"(?is)<h1[^>]*class=""[^""]*title[^""]*""[^>]*>(?<title>[^<]+)</h1>")
            ?? DownloaderUtilities.DeriveTitleFromUrl(url, "GayPornTube Video");

        var cleanTitle = TitleSuffixRegex.Replace(rawTitle, string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(cleanTitle))
            cleanTitle = DownloaderUtilities.DeriveTitleFromUrl(url, "GayPornTube Video");

        var rawDescription = DownloaderUtilities.ExtractMetaContent(html, "og:description")
            ?? DownloaderUtilities.ExtractMetaContent(html, "description");
        if (string.Equals(rawDescription?.Trim(), ".", StringComparison.Ordinal))
            rawDescription = null;

        var rawDate = DownloaderUtilities.ExtractMetaContent(html, "video:release_date");
        var date = ScraperUtilities.NormalizeIsoDate(rawDate);

        var streams = ExtractMediaStreams(html, url);
        if (streams.Count == 0)
            throw new InvalidOperationException($"Could not locate a direct media stream on {url}");

        var posterUrl = DownloaderUtilities.ExtractMetaContent(html, "og:image")
            ?? VideoPosterRegex.Match(html).Groups["url"].Value;
        if (string.IsNullOrWhiteSpace(posterUrl))
            posterUrl = null;
        else if (Uri.TryCreate(new Uri(url), posterUrl, out var fullPoster))
            posterUrl = fullPoster.ToString();

        var performers = ExtractPerformers(html);

        var tags = new List<string>();
        foreach (Match meta in Regex.Matches(html, @"(?is)<meta\b[^>]*property=['""]video:tag['""][^>]*content=['""](?<content>[^'""]+)['""]"))
        {
            var val = WebUtility.HtmlDecode(meta.Groups["content"].Value).Trim();
            if (!string.IsNullOrWhiteSpace(val) && !tags.Contains(val, StringComparer.OrdinalIgnoreCase))
                tags.Add(val);
        }

        var catMatch = CategoryAnchorRegex.Match(html);
        if (catMatch.Success)
        {
            foreach (Match anchor in AnchorTextRegex.Matches(catMatch.Groups["content"].Value))
            {
                var val = WebUtility.HtmlDecode(anchor.Groups["name"].Value).Trim();
                if (!string.IsNullOrWhiteSpace(val) && !tags.Contains(val, StringComparer.OrdinalIgnoreCase))
                    tags.Add(val);
            }
        }

        var keywords = DownloaderUtilities.ExtractMetaContent(html, "keywords");
        if (!string.IsNullOrWhiteSpace(keywords))
        {
            foreach (var kw in keywords.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!tags.Contains(kw, StringComparer.OrdinalIgnoreCase))
                    tags.Add(kw);
            }
        }

        var videoIdMatch = VideoIdRegex.Match(url);
        var videoId = videoIdMatch.Success ? videoIdMatch.Groups["id"].Value : null;

        return new ResolvedMediaPage(
            url,
            cleanTitle,
            videoId,
            streams,
            rawDescription,
            date,
            posterUrl,
            videoId,
            performers,
            tags);
    }

    internal static List<string> ExtractPerformers(string html)
    {
        var performers = new List<string>();
        foreach (Match meta in Regex.Matches(html, @"(?is)<meta\b[^>]*property=['""]video:actor['""][^>]*content=['""](?<name>[^'""]+)['""]"))
        {
            var name = ScraperUtilities.CleanText(meta.Groups["name"].Value);
            if (!string.IsNullOrWhiteSpace(name))
                performers.Add(name);
        }

        foreach (Match anchor in Regex.Matches(html, @"(?is)<a\b[^>]*href=['""][^'""]*/(?:models|pornstars|actors)/[^/'""]+/?['""][^>]*>(?<name>[^<]+)</a>"))
        {
            var name = ScraperUtilities.CleanText(anchor.Groups["name"].Value);
            if (!string.IsNullOrWhiteSpace(name) && !name.Equals("Models", StringComparison.OrdinalIgnoreCase) && !name.Equals("PornStars", StringComparison.OrdinalIgnoreCase))
                performers.Add(name);
        }

        return ScraperUtilities.DeduplicateStrings(performers);
    }

    public static List<MediaStream> ExtractMediaStreams(string html, string pageUrl)
    {
        var streams = new List<MediaStream>();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. <source> tags with src and optional title/label/size/res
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
                var qId = qStr ?? (height != null ? $"{height}p" : null);
                streams.Add(new MediaStream(resolved, qId, height, streams.Count == 0));
            }
        }

        // 2. <video src="...">
        var videoTagCandidate = VideoTagSrcRegex.Match(html).Groups["url"].Value;
        if (!string.IsNullOrWhiteSpace(videoTagCandidate))
        {
            var resolved = ResolveUrl(videoTagCandidate, pageUrl);
            if (!string.IsNullOrWhiteSpace(resolved) && seenUrls.Add(resolved))
            {
                var height = ParseHeight(resolved);
                streams.Add(new MediaStream(resolved, height != null ? $"{height}p" : null, height, streams.Count == 0));
            }
        }

        // 3. /get_file/ URL regex
        var getFileCandidate = GetFileUrlRegex.Match(html).Value;
        if (!string.IsNullOrWhiteSpace(getFileCandidate))
        {
            var resolved = ResolveUrl(getFileCandidate, pageUrl);
            if (!string.IsNullOrWhiteSpace(resolved) && seenUrls.Add(resolved))
            {
                var height = ParseHeight(resolved);
                streams.Add(new MediaStream(resolved, height != null ? $"{height}p" : null, height, streams.Count == 0));
            }
        }

        // 4. OpenGraph video meta
        var candidate = DownloaderUtilities.ExtractMetaContent(html, "og:video:secure_url")
            ?? DownloaderUtilities.ExtractMetaContent(html, "og:video:url")
            ?? DownloaderUtilities.ExtractMetaContent(html, "og:video");

        if (!string.IsNullOrWhiteSpace(candidate))
        {
            var resolved = ResolveUrl(candidate, pageUrl);
            if (!string.IsNullOrWhiteSpace(resolved) && seenUrls.Add(resolved))
            {
                var height = ParseHeight(resolved);
                streams.Add(new MediaStream(resolved, height != null ? $"{height}p" : null, height, streams.Count == 0));
            }
        }

        return streams;
    }

    internal static MediaStream? SelectStream(IReadOnlyList<MediaStream> streams, string? requestedQualityId, int? maxHeight)
        => OrderStreamsForSelection(streams, requestedQualityId, maxHeight).FirstOrDefault();

    internal static List<MediaStream> OrderStreamsForSelection(IReadOnlyList<MediaStream> streams, string? requestedQualityId, int? maxHeight)
    {
        if (streams.Count == 0)
            return [];

        var ordered = new List<MediaStream>(streams.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddIfNew(MediaStream stream)
        {
            if (seen.Add(stream.VideoUrl))
                ordered.Add(stream);
        }

        if (!string.IsNullOrWhiteSpace(requestedQualityId))
        {
            var match = streams.FirstOrDefault(s => string.Equals(s.QualityId, requestedQualityId, StringComparison.OrdinalIgnoreCase));
            if (match != null)
                AddIfNew(match);
        }

        var candidates = streams.AsEnumerable();
        if (maxHeight is > 0)
        {
            var withinLimit = candidates.Where(s => s.Height == null || s.Height <= maxHeight.Value).ToList();
            if (withinLimit.Count > 0)
                candidates = withinLimit;
        }

        foreach (var s in candidates
            .OrderByDescending(s => s.Height ?? 0)
            .ThenByDescending(s => s.IsDefault))
        {
            AddIfNew(s);
        }

        foreach (var s in streams
            .OrderByDescending(s => s.Height ?? 0)
            .ThenByDescending(s => s.IsDefault))
        {
            AddIfNew(s);
        }

        return ordered;
    }

    private static int? ParseHeight(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var pMatch = Regex.Match(text, @"\b(?<h>\d{3,4})p\b", RegexOptions.IgnoreCase);
        if (pMatch.Success && int.TryParse(pMatch.Groups["h"].Value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var hp))
            return hp;

        var stdMatch = Regex.Match(text, @"\b(?<h>240|360|480|540|720|1080|1440|2160|4320)\b");
        if (stdMatch.Success && int.TryParse(stdMatch.Groups["h"].Value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var hs))
            return hs;

        return null;
    }

    public static string? ExtractMediaUrl(string html, string pageUrl)
    {
        var streams = ExtractMediaStreams(html, pageUrl);
        return streams.FirstOrDefault()?.VideoUrl;
    }

    private static string? ResolveUrl(string candidate, string pageUrl)
    {
        if (string.IsNullOrWhiteSpace(candidate))
            return null;

        candidate = WebUtility.HtmlDecode(candidate.Trim());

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

    public sealed record MediaStream(
        string VideoUrl,
        string? QualityId,
        int? Height,
        bool IsDefault);

    public sealed record ResolvedMediaPage(
        string PageUrl,
        string Title,
        string? Code,
        List<MediaStream> Streams,
        string? Description,
        string? Date,
        string? PosterUrl,
        string? VideoId,
        List<string> PerformerNames,
        List<string> TagNames)
    {
        public string? MediaUrl => Streams.FirstOrDefault()?.VideoUrl;
    }
}
