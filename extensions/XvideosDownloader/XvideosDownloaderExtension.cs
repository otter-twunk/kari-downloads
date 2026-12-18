using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Cove.Core.DTOs;
using Cove.Plugins;
using Cove.Sdk;
using KariDownloads.Shared;
using KariDownloads.Shared.Access;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace XvideosDownloader;

public sealed class XvideosDownloaderExtension : CoveExtensionBase, IDownloaderProvider
{
    public const string PrimaryDownloaderId = "karinauts.downloaders.xvideos.video";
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

    private static readonly Regex SetVideoHlsRegex = new(
        @"html5player\.setVideoHLS\(\s*['""](?<url>https?://[^'""]+)['""]\s*\)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SetVideoUrlHighRegex = new(
        @"html5player\.setVideoUrlHigh\(\s*['""](?<url>https?://[^'""]+)['""]\s*\)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SetVideoUrlLowRegex = new(
        @"html5player\.setVideoUrlLow\(\s*['""](?<url>https?://[^'""]+)['""]\s*\)",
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

    private static readonly Regex ResolutionAttrRegex = new(
        @"RESOLUTION=(?<w>\d+)x(?<h>\d+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BandwidthAttrRegex = new(
        @"BANDWIDTH=(?<bw>\d+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex NameAttrRegex = new(
        @"NAME=""(?<name>[^""]+)""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex UrlHeightRegex = new(
        @"(?:_|/|-)(?<h>2160|1440|1080|720|480|360|250|240)p(?:\.|_|-|/|$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HtmlTagStripRegex = new(
        @"<[^>]+>",
        RegexOptions.Compiled);

    private readonly ConcurrentDictionary<string, (ResolvedMediaPage Page, DateTime Expiry)> _pageCache =
        new(StringComparer.OrdinalIgnoreCase);

    private IServiceProvider? _services;
    private IConfiguration? _configuration;

    private static readonly DownloaderDescriptor PrimaryDescriptor = new(
        PrimaryDownloaderId,
        "XVideos Downloader",
        DownloaderEntity.Video,
        [
            "https://xvideos.com/*",
            "https://*.xvideos.com/*",
            "https://xvideos2.com/*",
            "https://*.xvideos2.com/*",
            "https://xvideos3.com/*",
            "https://*.xvideos3.com/*"
        ],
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

        var normalizedUrl = NormalizeVideoUrl(url);
        var pageInfo = await TryInspectPageAsync(normalizedUrl, host: null, ct);
        var qualityOptions = pageInfo?.Streams
            .Where(s => !string.IsNullOrWhiteSpace(s.QualityId))
            .Select(s => new DownloaderQualityOption(s.QualityId, s.Label)
            {
                Width = s.Width,
                Height = s.Height
            })
            .DistinctBy(q => q.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new DownloaderUrlMatch(
            PrimaryDescriptor.Id,
            normalizedUrl,
            QualityOptions: qualityOptions is { Count: > 0 } ? qualityOptions : null,
            Label: pageInfo?.Title ?? DownloaderUtilities.DeriveTitleFromUrl(normalizedUrl, "XVideos Video"),
            SourceUrl: string.Equals(url, normalizedUrl, StringComparison.OrdinalIgnoreCase) ? null : url);
    }

    public async Task<DownloaderResult?> DownloadAsync(
        DownloaderRequest request,
        IDownloaderHost host,
        CancellationToken ct)
    {
        if (!string.Equals(request.DownloaderId, PrimaryDescriptor.Id, StringComparison.OrdinalIgnoreCase))
            return null;

        if (!IsSupportedUrl(request.Url))
            throw new InvalidOperationException($"Unsupported URL for XVideos Downloader: {request.Url}");

        var targetUrl = NormalizeVideoUrl(request.Url);
        host.ReportProgress(5.0, "Inspecting XVideos video page...");
        var pageInfo = await InspectPageAsync(targetUrl, host, ct);

        var selectedStream = SelectStream(pageInfo.Streams, request.QualityId, request.MaxHeight)
            ?? throw new InvalidOperationException($"Could not locate a downloadable video stream for {targetUrl}");

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Referer"] = pageInfo.CanonicalUrl
        };

        var client = CreateHttpClient(host);
        string localPath;
        string originalExtension;

        if (selectedStream.IsHls)
        {
            host.ReportProgress(12.0, $"Downloading XVideos HLS stream ({selectedStream.Label})...");
            localPath = await DownloadHlsSegmentsAsync(client, selectedStream.Url, host, headers, ct);
            originalExtension = ".ts";
        }
        else
        {
            originalExtension = DownloaderUtilities.EnsureExtensionFromUrl(selectedStream.Url, ".mp4");
            var localFileName = "downloaded" + originalExtension;
            host.ReportProgress(15.0, $"Downloading XVideos MP4 stream ({selectedStream.Label})...");
            localPath = await DownloaderUtilities.DownloadToTempFileAsync(
                client,
                selectedStream.Url,
                host,
                localFileName,
                ct,
                headers: headers,
                startProgress: 15.0,
                endProgress: 95.0);
        }

        var originalFileName = DownloaderUtilities.SanitizeFileName(pageInfo.Title) + originalExtension;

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
                Urls = [request.SourceUrl ?? pageInfo.CanonicalUrl],
                StudioName = pageInfo.StudioName,
                PerformerNames = pageInfo.PerformerNames,
                TagNames = pageInfo.TagNames
            }),
            host,
            FfmpegLocator.Resolve(_configuration, "karinauts.downloaders.xvideos"),
            ct,
            requestUrl: request.Url);
    }

    public static bool IsSupportedUrl(string? url)
    {
        if (!DownloaderUtilities.IsHttpUrl(url) || !DownloaderUtilities.IsAnyHost(url, SupportedDomains))
            return false;

        return TryParseVideoReference(url!, out _);
    }

    public static string NormalizeVideoUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url) || !TryParseVideoReference(url.Trim(), out var videoRef))
            return url;

        if (videoRef.IsEmbed)
            return $"https://www.xvideos.com/embedframe/{videoRef.VideoId}";

        var slug = string.IsNullOrWhiteSpace(videoRef.Slug) ? "_" : videoRef.Slug;
        return videoRef.IsLegacyNumeric
            ? $"https://www.xvideos.com/video{videoRef.VideoId}/{slug}"
            : $"https://www.xvideos.com/video.{videoRef.VideoId}/{slug}";
    }

    internal static bool TryParseVideoReference(string url, out VideoReference videoRef)
    {
        videoRef = default!;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        var path = uri.AbsolutePath;

        var encodedMatch = EncodedVideoPathRegex.Match(path);
        if (encodedMatch.Success)
        {
            videoRef = new VideoReference(
                encodedMatch.Groups["id"].Value,
                encodedMatch.Groups["slug"].Success ? encodedMatch.Groups["slug"].Value : null,
                IsLegacyNumeric: false,
                IsEmbed: false);
            return true;
        }

        var numericMatch = LegacyNumericVideoPathRegex.Match(path);
        if (numericMatch.Success)
        {
            videoRef = new VideoReference(
                numericMatch.Groups["id"].Value,
                numericMatch.Groups["slug"].Success ? numericMatch.Groups["slug"].Value : null,
                IsLegacyNumeric: true,
                IsEmbed: false);
            return true;
        }

        var embedMatch = EmbedFramePathRegex.Match(path);
        if (embedMatch.Success)
        {
            var id = embedMatch.Groups["id"].Value;
            videoRef = new VideoReference(
                id,
                null,
                IsLegacyNumeric: id.All(char.IsDigit),
                IsEmbed: true);
            return true;
        }

        var profMatch = ProfVideoClickPathRegex.Match(path);
        if (profMatch.Success)
        {
            var id = profMatch.Groups["id"].Value;
            videoRef = new VideoReference(
                id,
                profMatch.Groups["slug"].Success ? profMatch.Groups["slug"].Value : null,
                IsLegacyNumeric: id.All(char.IsDigit),
                IsEmbed: false);
            return true;
        }

        return false;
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
        var normalizedUrl = NormalizeVideoUrl(url);
        if (_pageCache.TryGetValue(normalizedUrl, out var cached) && cached.Expiry > DateTime.UtcNow)
            return cached.Page;

        if (!TryParseVideoReference(normalizedUrl, out var videoRef))
            throw new InvalidOperationException($"Unsupported XVideos URL: {url}");

        var client = CreateHttpClient(host);
        var headers = GetDefaultHeaders();

        string? mainHtml = null;
        string? embedHtml = null;
        var canonicalUrl = normalizedUrl;

        if (videoRef.IsEmbed)
        {
            var embedDoc = await RequestExecutor.FetchDocumentAsync(
                client,
                new Uri(normalizedUrl),
                AccessOperation.Page,
                ct,
                headers,
                parserVersion: "xvideos-downloader-v1");
            embedHtml = embedDoc.Body;
        }
        else
        {
            var mainDoc = await RequestExecutor.FetchDocumentAsync(
                client,
                new Uri(normalizedUrl),
                AccessOperation.Page,
                ct,
                headers,
                parserVersion: "xvideos-downloader-v1");
            mainHtml = mainDoc.Body;
            canonicalUrl = mainDoc.FinalUri.AbsoluteUri;
        }

        var initialStreams = ExtractPlayerStreams(mainHtml ?? embedHtml ?? string.Empty);

        // XVideos main pages frequently omit setVideoHLS / setVideoUrlHigh in favor of an SFW intro;
        // the /embedframe/<id> endpoint exposes the full HLS master playlist and direct MP4 URLs.
        if (embedHtml is null && !initialStreams.HasFullStream)
        {
            var videoId = ExtractEncodedVideoId(mainHtml!) ?? videoRef.VideoId;
            var embedUri = new Uri($"https://www.xvideos.com/embedframe/{videoId}");
            var embedHeaders = new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase)
            {
                ["Referer"] = canonicalUrl
            };

            try
            {
                var embedDoc = await RequestExecutor.FetchDocumentAsync(
                    client,
                    embedUri,
                    AccessOperation.Page,
                    ct,
                    embedHeaders,
                    parserVersion: "xvideos-downloader-v1");
                embedHtml = embedDoc.Body;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Fall back to whatever stream URLs were discovered on the main page (e.g., JSON-LD contentUrl).
            }
        }

        var mergedStreams = MergePlayerStreams(
            initialStreams,
            embedHtml is not null ? ExtractPlayerStreams(embedHtml) : PlayerStreamUrls.Empty);

        var candidates = new List<StreamCandidate>();

        if (!string.IsNullOrWhiteSpace(mergedStreams.HlsMasterUrl))
        {
            var hlsVariants = await TryFetchHlsVariantsAsync(client, mergedStreams.HlsMasterUrl, canonicalUrl, ct);
            if (hlsVariants.Count > 0)
            {
                candidates.AddRange(hlsVariants);
            }
            else
            {
                candidates.Add(new StreamCandidate(
                    "hls-auto",
                    "Auto (HLS)",
                    mergedStreams.HlsMasterUrl,
                    Width: null,
                    Height: 1080,
                    Bandwidth: null,
                    IsHls: true));
            }
        }

        if (!string.IsNullOrWhiteSpace(mergedStreams.Mp4HighUrl))
        {
            var height = InferHeightFromUrl(mergedStreams.Mp4HighUrl) ?? 360;
            candidates.Add(new StreamCandidate(
                "mp4-high",
                $"{height}p (MP4)",
                mergedStreams.Mp4HighUrl,
                Width: null,
                Height: height,
                Bandwidth: null,
                IsHls: false));
        }

        if (!string.IsNullOrWhiteSpace(mergedStreams.Mp4LowUrl)
            && !string.Equals(mergedStreams.Mp4LowUrl, mergedStreams.Mp4HighUrl, StringComparison.OrdinalIgnoreCase))
        {
            var height = InferHeightFromUrl(mergedStreams.Mp4LowUrl) ?? 240;
            candidates.Add(new StreamCandidate(
                "mp4-low",
                $"{height}p (MP4)",
                mergedStreams.Mp4LowUrl,
                Width: null,
                Height: height,
                Bandwidth: null,
                IsHls: false));
        }

        var orderedStreams = candidates
            .DistinctBy(c => c.Url, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(c => c.Height ?? 0)
            .ThenByDescending(c => c.Bandwidth ?? 0)
            .ThenBy(c => c.IsHls ? 1 : 0)
            .ToList();

        var parsed = ParsePageMetadata(mainHtml, embedHtml, canonicalUrl, videoRef.VideoId, orderedStreams);
        _pageCache[normalizedUrl] = (parsed, DateTime.UtcNow.AddMinutes(3));
        return parsed;
    }

    internal static PlayerStreamUrls ExtractPlayerStreams(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
            return PlayerStreamUrls.Empty;

        var hls = ExtractRegexGroup(html, SetVideoHlsRegex, "url");
        var high = ExtractRegexGroup(html, SetVideoUrlHighRegex, "url");
        var low = ExtractRegexGroup(html, SetVideoUrlLowRegex, "url");

        if (string.IsNullOrWhiteSpace(high))
        {
            foreach (var doc in DownloaderUtilities.ExtractJsonLdBlocks(html))
            {
                using (doc)
                {
                    if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                        && doc.RootElement.TryGetProperty("contentUrl", out var contentUrlProp)
                        && contentUrlProp.ValueKind == System.Text.Json.JsonValueKind.String)
                    {
                        var candidate = contentUrlProp.GetString();
                        if (!string.IsNullOrWhiteSpace(candidate)
                            && !candidate.Contains("video_sfw.mp4", StringComparison.OrdinalIgnoreCase))
                        {
                            high = candidate;
                            break;
                        }
                    }
                }
            }
        }

        return new PlayerStreamUrls(hls, high, low);
    }

    internal static List<StreamCandidate> ParseHlsMasterPlaylist(string masterPlaylist, string masterUrl)
    {
        var results = new List<StreamCandidate>();
        if (string.IsNullOrWhiteSpace(masterPlaylist) || !Uri.TryCreate(masterUrl, UriKind.Absolute, out var baseUri))
            return results;

        var lines = masterPlaylist.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (!line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.OrdinalIgnoreCase))
                continue;

            string? variantLine = null;
            for (var j = i + 1; j < lines.Length; j++)
            {
                if (!lines[j].StartsWith('#'))
                {
                    variantLine = lines[j];
                    i = j;
                    break;
                }
            }

            if (string.IsNullOrWhiteSpace(variantLine))
                continue;

            if (!Uri.TryCreate(baseUri, variantLine, out var resolvedUri))
                continue;

            int? width = null;
            int? height = null;
            var resMatch = ResolutionAttrRegex.Match(line);
            if (resMatch.Success
                && int.TryParse(resMatch.Groups["w"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedW)
                && int.TryParse(resMatch.Groups["h"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedH))
            {
                width = parsedW;
                height = parsedH;
            }

            long? bandwidth = null;
            var bwMatch = BandwidthAttrRegex.Match(line);
            if (bwMatch.Success
                && long.TryParse(bwMatch.Groups["bw"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedBw))
            {
                bandwidth = parsedBw;
            }

            var nameMatch = NameAttrRegex.Match(line);
            var variantName = nameMatch.Success ? nameMatch.Groups["name"].Value.Trim() : null;
            height ??= InferHeightFromUrl(variantLine);

            var qualityId = height is > 0
                ? $"hls-{height}p"
                : !string.IsNullOrWhiteSpace(variantName)
                    ? $"hls-{variantName.ToLowerInvariant()}"
                    : $"hls-{results.Count + 1}";

            var label = height is > 0
                ? $"{height}p (HLS)"
                : !string.IsNullOrWhiteSpace(variantName)
                    ? $"{variantName} (HLS)"
                    : "HLS";

            results.Add(new StreamCandidate(
                qualityId,
                label,
                resolvedUri.AbsoluteUri,
                width,
                height,
                bandwidth,
                IsHls: true));
        }

        return results;
    }

    internal static List<string> ParseHlsSegmentUrls(string variantPlaylist, string variantUrl)
    {
        var segments = new List<string>();
        if (string.IsNullOrWhiteSpace(variantPlaylist) || !Uri.TryCreate(variantUrl, UriKind.Absolute, out var baseUri))
            return segments;

        var lines = variantPlaylist.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var line in lines)
        {
            if (line.StartsWith('#'))
                continue;

            if (Uri.TryCreate(baseUri, line, out var segUri))
                segments.Add(segUri.AbsoluteUri);
        }

        return segments;
    }

    internal static StreamCandidate? SelectStream(
        IReadOnlyList<StreamCandidate> streams,
        string? qualityId,
        int? maxHeight)
    {
        if (streams.Count == 0)
            return null;

        if (!string.IsNullOrWhiteSpace(qualityId))
        {
            var exact = streams.FirstOrDefault(s =>
                string.Equals(s.QualityId, qualityId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(s.Label, qualityId, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
                return exact;
        }

        if (maxHeight is > 0)
        {
            var withinCap = streams
                .Where(s => s.Height is null || s.Height <= maxHeight)
                .OrderByDescending(s => s.Height ?? 0)
                .ThenByDescending(s => s.Bandwidth ?? 0)
                .FirstOrDefault();
            if (withinCap is not null)
                return withinCap;

            return streams
                .OrderBy(s => s.Height ?? int.MaxValue)
                .First();
        }

        return streams
            .OrderByDescending(s => s.Height ?? 0)
            .ThenByDescending(s => s.Bandwidth ?? 0)
            .First();
    }

    internal static ResolvedMediaPage ParsePageMetadata(
        string? mainHtml,
        string? embedHtml,
        string sourceUrl,
        string fallbackVideoId,
        IReadOnlyList<StreamCandidate> streams)
    {
        var primaryHtml = mainHtml ?? embedHtml ?? string.Empty;
        var structured = ScraperUtilities.ExtractStructuredMetadata(primaryHtml, DefaultStudioName);

        var playerTitle = UnescapeJsSingleQuoted(ExtractRegexGroup(primaryHtml, SetVideoTitleRegex, "val"))
            ?? (embedHtml is not null ? UnescapeJsSingleQuoted(ExtractRegexGroup(embedHtml, SetVideoTitleRegex, "val")) : null);

        var rawTitle = structured.Title
            ?? playerTitle
            ?? ScraperUtilities.ExtractMetaContent(primaryHtml, "og:title")
            ?? DownloaderUtilities.ExtractHtmlTitle(primaryHtml)
            ?? DownloaderUtilities.DeriveTitleFromUrl(sourceUrl, "XVideos Video");

        var title = TitleSuffixRegex.Replace(rawTitle, string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(title))
            title = rawTitle.Trim();

        var videoId = ExtractEncodedVideoId(primaryHtml)
            ?? (embedHtml is not null ? ExtractEncodedVideoId(embedHtml) : null)
            ?? fallbackVideoId;

        var canonicalUrl = sourceUrl;
        var playerVideoPath = ExtractRegexGroup(primaryHtml, SetVideoUrlPathRegex, "path")
            ?? (embedHtml is not null ? ExtractRegexGroup(embedHtml, SetVideoUrlPathRegex, "path") : null);
        if (!string.IsNullOrWhiteSpace(playerVideoPath))
            canonicalUrl = "https://www.xvideos.com" + playerVideoPath;

        string? description = null;
        var descMatch = VideoDescriptionRegex.Match(primaryHtml);
        if (descMatch.Success)
        {
            var cleaned = ScraperUtilities.CleanText(HtmlTagStripRegex.Replace(descMatch.Groups["desc"].Value, " "));
            if (!string.IsNullOrWhiteSpace(cleaned))
                description = cleaned;
        }

        if (string.IsNullOrWhiteSpace(description))
            description = structured.Description;

        var posterUrl = ExtractRegexGroup(primaryHtml, SetThumbUrl169Regex, "url")
            ?? (embedHtml is not null ? ExtractRegexGroup(embedHtml, SetThumbUrl169Regex, "url") : null)
            ?? structured.ImageUrl
            ?? ExtractRegexGroup(primaryHtml, SetThumbUrlRegex, "url")
            ?? (embedHtml is not null ? ExtractRegexGroup(embedHtml, SetThumbUrlRegex, "url") : null);

        var uploaderName = CleanHtmlFragment(ExtractRegexGroup(primaryHtml, MainUploaderRegex, "name"))
            ?? UnescapeJsSingleQuoted(ExtractRegexGroup(primaryHtml, SetUploaderNameRegex, "val"))
            ?? (embedHtml is not null ? UnescapeJsSingleQuoted(ExtractRegexGroup(embedHtml, SetUploaderNameRegex, "val")) : null);

        var studioName = !string.IsNullOrWhiteSpace(uploaderName) ? uploaderName : DefaultStudioName;

        var performers = new List<string>();
        foreach (Match match in ModelItemRegex.Matches(primaryHtml))
        {
            var name = CleanHtmlFragment(match.Groups["name"].Value);
            if (!string.IsNullOrWhiteSpace(name) && !performers.Contains(name, StringComparer.OrdinalIgnoreCase))
                performers.Add(name);
        }

        var tags = new List<string>();
        foreach (Match match in KeywordTagRegex.Matches(primaryHtml))
        {
            var tag = ScraperUtilities.CleanText(WebUtility.HtmlDecode(match.Groups["tag"].Value));
            if (!string.IsNullOrWhiteSpace(tag) && !tags.Contains(tag, StringComparer.OrdinalIgnoreCase))
                tags.Add(tag);
        }

        return new ResolvedMediaPage(
            CanonicalUrl: canonicalUrl,
            VideoId: videoId,
            Title: title,
            Description: description,
            Date: structured.Date,
            PosterUrl: posterUrl,
            StudioName: studioName,
            PerformerNames: performers,
            TagNames: tags,
            Streams: streams);
    }

    private async Task<List<StreamCandidate>> TryFetchHlsVariantsAsync(
        HttpClient client,
        string hlsMasterUrl,
        string refererUrl,
        CancellationToken ct)
    {
        try
        {
            var masterText = await FetchTextAsync(client, hlsMasterUrl, refererUrl, ct);
            if (masterText.Contains("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase))
                return ParseHlsMasterPlaylist(masterText, hlsMasterUrl);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Fall back to Auto HLS or direct MP4 if the master manifest cannot be pre-fetched.
        }

        return [];
    }

    private async Task<string> DownloadHlsSegmentsAsync(
        HttpClient client,
        string playlistUrl,
        IDownloaderHost host,
        IReadOnlyDictionary<string, string> headers,
        CancellationToken ct)
    {
        Directory.CreateDirectory(host.TempDirectory);

        var referer = headers.TryGetValue("Referer", out var refHeader) ? refHeader : "https://www.xvideos.com/";
        var activeUrl = playlistUrl;
        var manifestText = await FetchTextAsync(client, activeUrl, referer, ct);

        if (manifestText.Contains("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase))
        {
            var variants = ParseHlsMasterPlaylist(manifestText, activeUrl);
            var bestVariant = SelectStream(variants, qualityId: null, maxHeight: null);
            if (bestVariant is not null)
            {
                activeUrl = bestVariant.Url;
                manifestText = await FetchTextAsync(client, activeUrl, referer, ct);
            }
        }

        var segmentUrls = ParseHlsSegmentUrls(manifestText, activeUrl);
        if (segmentUrls.Count == 0)
            throw new InvalidOperationException($"HLS playlist at {activeUrl} contained no downloadable segments.");

        var stagingTsPath = Path.Combine(host.TempDirectory, "downloaded.ts");
        if (File.Exists(stagingTsPath))
            File.Delete(stagingTsPath);

        const int batchSize = 4;
        await using (var output = File.Create(stagingTsPath))
        {
            for (var i = 0; i < segmentUrls.Count; i += batchSize)
            {
                ct.ThrowIfCancellationRequested();
                var count = Math.Min(batchSize, segmentUrls.Count - i);
                var tasks = new Task<byte[]>[count];
                for (var b = 0; b < count; b++)
                {
                    var segUrl = segmentUrls[i + b];
                    tasks[b] = DownloadSegmentWithRetryAsync(client, segUrl, referer, ct);
                }

                var buffers = await Task.WhenAll(tasks);
                foreach (var buffer in buffers)
                    await output.WriteAsync(buffer, ct);

                var completed = i + count;
                var progress = 15.0 + (78.0 * completed / segmentUrls.Count);
                host.ReportProgress(progress, $"Downloaded HLS segment {completed}/{segmentUrls.Count}");
            }
        }

        return stagingTsPath;
    }

    private static async Task<string> FetchTextAsync(
        HttpClient client,
        string url,
        string referer,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", DownloaderUtilities.DefaultUserAgent);
        req.Headers.TryAddWithoutValidation("Referer", referer);

        using var resp = await client.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(ct);
    }

    private static async Task<byte[]> DownloadSegmentWithRetryAsync(
        HttpClient client,
        string segmentUrl,
        string referer,
        CancellationToken ct)
    {
        Exception? lastError = null;
        for (var attempt = 1; attempt <= 4; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, segmentUrl);
                req.Headers.TryAddWithoutValidation("User-Agent", DownloaderUtilities.DefaultUserAgent);
                req.Headers.TryAddWithoutValidation("Referer", referer);

                using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct);
                resp.EnsureSuccessStatusCode();
                return await resp.Content.ReadAsByteArrayAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (attempt < 4)
            {
                lastError = ex;
                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), ct);
            }
        }

        throw new InvalidOperationException($"Failed to download HLS segment {segmentUrl}", lastError);
    }

    private static PlayerStreamUrls MergePlayerStreams(PlayerStreamUrls primary, PlayerStreamUrls secondary)
    {
        return new PlayerStreamUrls(
            HlsMasterUrl: primary.HlsMasterUrl ?? secondary.HlsMasterUrl,
            Mp4HighUrl: primary.Mp4HighUrl ?? secondary.Mp4HighUrl,
            Mp4LowUrl: primary.Mp4LowUrl ?? secondary.Mp4LowUrl);
    }

    private static string? ExtractEncodedVideoId(string html) => ExtractRegexGroup(html, SetEncodedIdRegex, "id");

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

    private static int? InferHeightFromUrl(string url)
    {
        var match = UrlHeightRegex.Match(url);
        if (match.Success && int.TryParse(match.Groups["h"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var height))
            return height;

        return null;
    }

    private static Dictionary<string, string> GetDefaultHeaders() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["User-Agent"] = DownloaderUtilities.DefaultUserAgent,
        ["Accept"] = "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8",
        ["Accept-Language"] = "en-US,en;q=0.9"
    };

    private HttpClient CreateHttpClient(IDownloaderHost? host)
    {
        if (host is not null)
            return host.HttpClients.CreateClient(PrimaryDescriptor.Id);

        var factory = _services?.GetService<IHttpClientFactory>();
        return factory is not null
            ? factory.CreateClient(PrimaryDescriptor.Id)
            : DownloaderUtilities.CreateFallbackHttpClient();
    }

    internal sealed record VideoReference(
        string VideoId,
        string? Slug,
        bool IsLegacyNumeric,
        bool IsEmbed);

    internal sealed record PlayerStreamUrls(
        string? HlsMasterUrl,
        string? Mp4HighUrl,
        string? Mp4LowUrl)
    {
        public static readonly PlayerStreamUrls Empty = new(null, null, null);
        public bool HasFullStream => !string.IsNullOrWhiteSpace(HlsMasterUrl);
    }

    internal sealed record StreamCandidate(
        string QualityId,
        string Label,
        string Url,
        int? Width,
        int? Height,
        long? Bandwidth,
        bool IsHls);

    internal sealed record ResolvedMediaPage(
        string CanonicalUrl,
        string VideoId,
        string Title,
        string? Description,
        string? Date,
        string? PosterUrl,
        string StudioName,
        List<string> PerformerNames,
        List<string> TagNames,
        IReadOnlyList<StreamCandidate> Streams);
}
