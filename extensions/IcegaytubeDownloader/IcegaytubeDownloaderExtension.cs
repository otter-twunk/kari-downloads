using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Cove.Core.DTOs;
using Cove.Plugins;
using Cove.Sdk;
using KariDownloads.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace IcegaytubeDownloader;

public sealed class IcegaytubeDownloaderExtension : CoveExtensionBase, IDownloaderProvider
{
    public const string ExtensionId = "karinauts.downloaders.icegaytube";
    public const string PrimaryDownloaderId = "karinauts.downloaders.icegaytube.video";
    public const string DefaultStudioName = "Ice Gay Tube";

    private static readonly Regex MoviePathRegex = new(
        @"^/(?:[a-z]{2}/)?movies/(?<id>\d+)(?:/(?<slug>[^/?#]+))?/?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex VideoSourceRegex = new(
        @"(?is)<source\b[^>]*\bsrc\s*=\s*['""](?<src>https?://[^'""]+)['""][^>]*\btype\s*=\s*['""](?<type>application/x-mpegURL|video/mp4)['""]",
        RegexOptions.Compiled);

    private static readonly Regex VideoSourceRevRegex = new(
        @"(?is)<source\b[^>]*\btype\s*=\s*['""](?<type>application/x-mpegURL|video/mp4)['""][^>]*\bsrc\s*=\s*['""](?<src>https?://[^'""]+)['""]",
        RegexOptions.Compiled);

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

    private static readonly Regex ResolutionAttrRegex = new(
        @"RESOLUTION=(?<w>\d+)x(?<h>\d+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BandwidthAttrRegex = new(
        @"BANDWIDTH=(?<bw>\d+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private IServiceProvider? _services;
    private IConfiguration? _configuration;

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

    public IReadOnlyList<DownloaderDescriptor> GetDownloaders() =>
    [
        new DownloaderDescriptor(
            PrimaryDownloaderId,
            "Ice Gay Tube Video",
            DownloaderEntity.Video,
            [
                "https://icegaytube.tv/movies/*",
                "https://www.icegaytube.tv/movies/*"
            ],
            DownloaderCapabilities.InlineMetadata
                | DownloaderCapabilities.MultiQuality
                | DownloaderCapabilities.ResumeSupported)
    ];

    public async Task<DownloaderUrlMatch?> MatchAsync(string url, CancellationToken ct = default)
    {
        if (!TryParseMovieUrl(url, out var canonicalUrl, out var movieId))
            return null;

        try
        {
            var html = await FetchStringAsync(CreateHttpClient(), canonicalUrl, headers: null, ct);
            var parsed = ParsePage(html, canonicalUrl, movieId);
            return new DownloaderUrlMatch(
                PrimaryDownloaderId,
                canonicalUrl,
                Label: parsed.Title,
                SourceUrl: canonicalUrl);
        }
        catch
        {
            return new DownloaderUrlMatch(
                PrimaryDownloaderId,
                canonicalUrl,
                Label: DownloaderUtilities.DeriveTitleFromUrl(canonicalUrl, "Ice Gay Tube Video"),
                SourceUrl: canonicalUrl);
        }
    }

    public async Task<DownloaderResult?> DownloadAsync(
        DownloaderRequest request,
        IDownloaderHost host,
        CancellationToken ct = default)
    {
        if (!TryParseMovieUrl(request.Url, out var canonicalUrl, out var movieId))
            throw new InvalidOperationException($"Unsupported Ice Gay Tube URL: {request.Url}");

        var client = CreateHttpClient();
        host.ReportProgress(5.0, "Fetching Ice Gay Tube video page...");
        var html = await FetchStringAsync(client, canonicalUrl, headers: null, ct);
        var parsed = ParsePage(html, canonicalUrl, movieId);

        if (string.IsNullOrWhiteSpace(parsed.StreamUrl))
            throw new InvalidOperationException($"No video stream found on Ice Gay Tube page: {canonicalUrl}");

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Referer"] = canonicalUrl,
            ["Origin"] = "https://www.icegaytube.tv"
        };

        var safeBase = DownloaderUtilities.SanitizeFileName(parsed.Title, $"icegaytube-{movieId}");
        string downloadedPath;
        string originalFilename;

        if (!parsed.IsHls)
        {
            originalFilename = safeBase + ".mp4";
            host.ReportProgress(15.0, "Downloading MP4 from Ice Gay Tube...");
            downloadedPath = await DownloaderUtilities.DownloadToTempFileAsync(
                client,
                parsed.StreamUrl,
                host,
                originalFilename,
                ct,
                headers,
                startProgress: 15.0,
                endProgress: 92.0);
        }
        else
        {
            host.ReportProgress(12.0, "Resolving Ice Gay Tube HLS playlist...");
            var playlistText = await FetchStringAsync(client, parsed.StreamUrl, headers, ct);
            var mediaPlaylistUrl = parsed.StreamUrl;
            var mediaPlaylistText = playlistText;

            var variants = ParseHlsVariants(playlistText, parsed.StreamUrl);
            if (variants.Count > 0)
            {
                var best = SelectVariant(variants, request.QualityId, request.MaxHeight) ?? variants[0];
                mediaPlaylistUrl = best.Url;
                mediaPlaylistText = await FetchStringAsync(client, mediaPlaylistUrl, headers, ct);
            }

            var segments = ParseHlsSegments(mediaPlaylistText, mediaPlaylistUrl);
            if (segments.Count == 0)
                throw new InvalidOperationException($"Ice Gay Tube HLS playlist contained no segments: {mediaPlaylistUrl}");

            Directory.CreateDirectory(host.TempDirectory);
            originalFilename = safeBase + ".ts";
            downloadedPath = Path.Combine(host.TempDirectory, originalFilename);

            await using var output = new FileStream(downloadedPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            for (var i = 0; i < segments.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                using var segReq = new HttpRequestMessage(HttpMethod.Get, segments[i]);
                segReq.Headers.UserAgent.ParseAdd(DownloaderUtilities.DefaultUserAgent);
                foreach (var kvp in headers)
                    segReq.Headers.TryAddWithoutValidation(kvp.Key, kvp.Value);

                using var segResp = await client.SendAsync(segReq, HttpCompletionOption.ResponseHeadersRead, ct);
                segResp.EnsureSuccessStatusCode();
                await using var segStream = await segResp.Content.ReadAsStreamAsync(ct);
                await segStream.CopyToAsync(output, ct);

                var pct = 18.0 + ((i + 1) / (double)segments.Count) * 74.0;
                host.ReportProgress(pct, $"Downloading segment {i + 1}/{segments.Count}...");
            }
        }

        return await MediaFinalizer.CompleteVideoAsync(
            new DownloaderResult(
                LocalPath: downloadedPath,
                OriginalFilename: originalFilename,
                InlineVideoMetadata: parsed.Metadata),
            host,
            FfmpegLocator.Resolve(_configuration, ExtensionId),
            ct);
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

    internal static ParsedIcegaytubePage ParsePage(string html, string canonicalUrl, string movieId)
    {
        var structured = ScraperUtilities.ExtractStructuredMetadata(html, DefaultStudioName);

        string? streamUrl = null;
        bool isHls = false;

        var srcMatch = VideoSourceRegex.Match(html);
        if (!srcMatch.Success)
            srcMatch = VideoSourceRevRegex.Match(html);

        if (srcMatch.Success)
        {
            streamUrl = WebUtility.HtmlDecode(srcMatch.Groups["src"].Value);
            isHls = srcMatch.Groups["type"].Value.Contains("mpegURL", StringComparison.OrdinalIgnoreCase);
        }

        var rawTitle = structured.Title
            ?? DownloaderUtilities.ExtractMetaContent(html, "og:title")
            ?? DownloaderUtilities.ExtractHtmlTitle(html)
            ?? DownloaderUtilities.DeriveTitleFromUrl(canonicalUrl, "Ice Gay Tube Video");

        var title = TitleSuffixRegex.Replace(rawTitle, string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(title))
            title = rawTitle.Trim();

        var poster = structured.ImageUrl
            ?? DownloaderUtilities.ExtractMetaContent(html, "og:image")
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

        var metadata = new ScrapedVideoDto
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

        return new ParsedIcegaytubePage(title, movieId, streamUrl, isHls, metadata);
    }

    internal static List<HlsVariant> ParseHlsVariants(string masterPlaylist, string masterUrl)
    {
        var variants = new List<HlsVariant>();
        if (string.IsNullOrWhiteSpace(masterPlaylist) || !Uri.TryCreate(masterUrl, UriKind.Absolute, out var baseUri))
            return variants;

        var lines = masterPlaylist.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = 0; i < lines.Length - 1; i++)
        {
            if (!lines[i].StartsWith("#EXT-X-STREAM-INF:", StringComparison.OrdinalIgnoreCase))
                continue;
            var next = lines[i + 1];
            if (next.StartsWith('#') || !Uri.TryCreate(baseUri, next, out var resolved))
                continue;

            int? height = null;
            var resMatch = ResolutionAttrRegex.Match(lines[i]);
            if (resMatch.Success && int.TryParse(resMatch.Groups["h"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var h))
                height = h;

            long? bw = null;
            var bwMatch = BandwidthAttrRegex.Match(lines[i]);
            if (bwMatch.Success && long.TryParse(bwMatch.Groups["bw"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedBw))
                bw = parsedBw;

            variants.Add(new HlsVariant(height is > 0 ? $"hls-{height}p" : $"hls-{variants.Count + 1}", resolved.AbsoluteUri, height, bw));
        }

        return variants;
    }

    internal static List<string> ParseHlsSegments(string mediaPlaylist, string mediaUrl)
    {
        var segments = new List<string>();
        if (string.IsNullOrWhiteSpace(mediaPlaylist) || !Uri.TryCreate(mediaUrl, UriKind.Absolute, out var baseUri))
            return segments;

        foreach (var line in mediaPlaylist.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line.StartsWith('#'))
                continue;
            if (Uri.TryCreate(baseUri, line, out var segUri))
                segments.Add(segUri.AbsoluteUri);
        }

        return segments;
    }

    private static HlsVariant? SelectVariant(IReadOnlyList<HlsVariant> variants, string? qualityId, int? maxHeight)
    {
        if (variants.Count == 0)
            return null;

        if (!string.IsNullOrWhiteSpace(qualityId))
        {
            var exact = variants.FirstOrDefault(v => string.Equals(v.QualityId, qualityId, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
                return exact;
        }

        if (maxHeight is > 0)
        {
            var within = variants
                .Where(v => v.Height is null || v.Height <= maxHeight)
                .OrderByDescending(v => v.Height ?? 0)
                .ThenByDescending(v => v.Bandwidth ?? 0)
                .FirstOrDefault();
            if (within is not null)
                return within;

            return variants.OrderBy(v => v.Height ?? int.MaxValue).First();
        }

        return variants
            .OrderByDescending(v => v.Height ?? 0)
            .ThenByDescending(v => v.Bandwidth ?? 0)
            .First();
    }

    private static async Task<string> FetchStringAsync(
        HttpClient client,
        string url,
        IReadOnlyDictionary<string, string>? headers,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd(DownloaderUtilities.DefaultUserAgent);
        if (headers is not null)
        {
            foreach (var kvp in headers)
                req.Headers.TryAddWithoutValidation(kvp.Key, kvp.Value);
        }

        using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(ct);
    }

    private HttpClient CreateHttpClient()
    {
        var factory = _services?.GetService<IHttpClientFactory>();
        return factory is not null ? factory.CreateClient(ExtensionId) : DownloaderUtilities.CreateFallbackHttpClient();
    }

    internal sealed record HlsVariant(string QualityId, string Url, int? Height, long? Bandwidth);

    internal sealed record ParsedIcegaytubePage(
        string Title,
        string Code,
        string? StreamUrl,
        bool IsHls,
        ScrapedVideoDto Metadata);
}
