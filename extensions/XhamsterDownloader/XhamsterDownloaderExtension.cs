using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cove.Core.DTOs;
using Cove.Plugins;
using Cove.Sdk;
using KariDownloads.Shared;
using KariDownloads.Shared.Access;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace XhamsterDownloader;

public sealed class XhamsterDownloaderExtension : CoveExtensionBase, IDownloaderProvider
{
    public const string ExtensionId = "karinauts.downloaders.xhamster";
    public const string PrimaryDownloaderId = "karinauts.downloaders.xhamster.video";
    public const string DefaultStudioName = "xHamster";

    private static readonly string[] SupportedDomains =
    [
        "xhamster.com",
        "xhamster2.com",
        "xhamster3.com",
        "xhamster4.com",
        "xhamster18.com",
        "xhamster19.com",
        "xhamster.desi",
        "xh.video"
    ];

    private static readonly Regex VideoPathRegex = new(
        @"^/(?:videos/(?:[^/?#]*-)?(?<id>xh[a-zA-Z0-9]+|\d+)|movies/(?<mid>\d+)(?:/[^/?#]+)?|e/(?<eid>xh[a-zA-Z0-9]+|\d+))/?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DirectMp4UrlRegex = new(
        @"https?://[^\s""'<>\\]*xhcdn\.com[^\s""'<>\\]*\.mp4(?!\.m3u8)(?:\?[^\s""'<>\\]*)?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HlsUrlRegex = new(
        @"https?://[^\s""'<>\\]*xhcdn\.com[^\s""'<>\\]*\.m3u8(?:\?[^\s""'<>\\]*)?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HeightRegex = new(
        @"(?<h>2160|1440|1080|720|480|360|240)p",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ResolutionAttrRegex = new(
        @"RESOLUTION=(?<w>\d+)x(?<h>\d+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BandwidthAttrRegex = new(
        @"BANDWIDTH=(?<bw>\d+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TitleSuffixRegex = new(
        @"\s*[-|–]\s*xHamster(?:\.com)?\s*$",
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
            "xHamster Video",
            DownloaderEntity.Video,
            [
                "https://xhamster.com/videos/*",
                "https://*.xhamster.com/videos/*",
                "https://xhamster.com/movies/*",
                "https://*.xhamster.com/movies/*",
                "https://xh.video/e/*"
            ],
            DownloaderCapabilities.InlineMetadata
                | DownloaderCapabilities.MultiQuality
                | DownloaderCapabilities.ResumeSupported)
    ];

    public async Task<DownloaderUrlMatch?> MatchAsync(string url, CancellationToken ct = default)
    {
        if (!TryParseVideoUrl(url, out var canonicalUrl, out var videoId))
            return null;

        try
        {
            var html = await FetchPageHtmlAsync(canonicalUrl, ct);
            var parsed = ParsePage(html, canonicalUrl, videoId);
            var qualityOptions = parsed.Streams
                .Select(s => new DownloaderQualityOption(s.QualityId, s.Label) { Width = s.Width, Height = s.Height })
                .ToList();

            return new DownloaderUrlMatch(
                PrimaryDownloaderId,
                parsed.CanonicalUrl,
                QualityOptions: qualityOptions.Count > 0 ? qualityOptions : null,
                Label: parsed.Title,
                SourceUrl: parsed.CanonicalUrl);
        }
        catch
        {
            return new DownloaderUrlMatch(
                PrimaryDownloaderId,
                canonicalUrl,
                Label: DownloaderUtilities.DeriveTitleFromUrl(canonicalUrl, "xHamster Video"),
                SourceUrl: canonicalUrl);
        }
    }

    public async Task<DownloaderResult?> DownloadAsync(
        DownloaderRequest request,
        IDownloaderHost host,
        CancellationToken ct = default)
    {
        if (!TryParseVideoUrl(request.Url, out var canonicalUrl, out var videoId))
            throw new InvalidOperationException($"Unsupported xHamster URL: {request.Url}");

        host.ReportProgress(5.0, "Fetching xHamster video page...");
        var html = await FetchPageHtmlAsync(canonicalUrl, ct);
        var parsed = ParsePage(html, canonicalUrl, videoId);

        if (parsed.Streams.Count == 0)
            throw new InvalidOperationException($"No downloadable video stream found on xHamster page: {canonicalUrl}");

        var selected = SelectStream(parsed.Streams, request.QualityId, request.MaxHeight)
            ?? parsed.Streams[0];

        var safeBase = DownloaderUtilities.SanitizeFileName(parsed.Title, $"xhamster-{parsed.Code ?? videoId}");
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Referer"] = parsed.CanonicalUrl,
            ["Origin"] = "https://xhamster.com"
        };

        string downloadedPath;
        string originalFilename;

        if (!selected.IsHls)
        {
            var fileName = safeBase + ".mp4";
            host.ReportProgress(15.0, $"Downloading {selected.Label} MP4 from xHamster...");
            downloadedPath = await DownloaderUtilities.DownloadToTempFileAsync(
                CreateHttpClient(),
                selected.Url,
                host,
                fileName,
                ct,
                headers,
                startProgress: 15.0,
                endProgress: 92.0);
            originalFilename = fileName;
        }
        else
        {
            host.ReportProgress(15.0, $"Resolving HLS playlist ({selected.Label})...");
            downloadedPath = await DownloadHlsAsync(
                selected.Url,
                request.MaxHeight,
                host.TempDirectory,
                safeBase + ".ts",
                headers,
                host,
                ct);
            originalFilename = safeBase + ".ts";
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

    private async Task<string> DownloadHlsAsync(
        string playlistUrl,
        int? maxHeight,
        string tempDirectory,
        string fileName,
        IReadOnlyDictionary<string, string> headers,
        IDownloaderHost host,
        CancellationToken ct)
    {
        var client = CreateHttpClient();
        var playlistText = await FetchStringAsync(client, playlistUrl, headers, ct);

        string mediaPlaylistUrl = playlistUrl;
        string mediaPlaylistText = playlistText;

        var variants = ParseHlsVariants(playlistText, playlistUrl);
        if (variants.Count > 0)
        {
            var bestVariant = SelectStream(variants, qualityId: null, maxHeight: maxHeight) ?? variants[0];
            mediaPlaylistUrl = bestVariant.Url;
            mediaPlaylistText = await FetchStringAsync(client, mediaPlaylistUrl, headers, ct);
        }

        var segments = ParseHlsSegments(mediaPlaylistText, mediaPlaylistUrl);
        if (segments.Count == 0)
            throw new InvalidOperationException($"HLS playlist contained no downloadable segments: {mediaPlaylistUrl}");

        Directory.CreateDirectory(tempDirectory);
        var destinationPath = Path.Combine(tempDirectory, fileName);

        await using var output = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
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

            var pct = 20.0 + ((i + 1) / (double)segments.Count) * 72.0;
            host.ReportProgress(pct, $"Downloading HLS segment {i + 1}/{segments.Count}...");
        }

        return destinationPath;
    }

    internal static bool TryParseVideoUrl(string? url, out string canonicalUrl, out string videoId)
    {
        canonicalUrl = string.Empty;
        videoId = string.Empty;
        if (!DownloaderUtilities.IsHttpUrl(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        if (!DownloaderUtilities.IsAnyHost(url, SupportedDomains))
            return false;

        var match = VideoPathRegex.Match(uri.AbsolutePath);
        if (!match.Success)
            return false;

        var id = match.Groups["id"].Success ? match.Groups["id"].Value
            : match.Groups["mid"].Success ? match.Groups["mid"].Value
            : match.Groups["eid"].Value;

        if (string.IsNullOrWhiteSpace(id))
            return false;

        videoId = id;
        var builder = new UriBuilder(uri) { Query = string.Empty, Fragment = string.Empty };
        canonicalUrl = builder.Uri.AbsoluteUri;
        return true;
    }

    internal static ParsedXhamsterPage ParsePage(string html, string sourceUrl, string fallbackId)
    {
        var structured = ScraperUtilities.ExtractStructuredMetadata(html, DefaultStudioName);

        string? title = null;
        string? details = null;
        string? date = null;
        string? code = null;
        string? imageUrl = null;
        string? canonicalUrl = null;
        string? studioName = null;
        string? authorName = null;
        var performers = new List<string>();
        var tags = new List<string>();
        var streams = new List<StreamCandidate>();

        var initialsJson = ExtractWindowInitialsJson(html);
        if (!string.IsNullOrWhiteSpace(initialsJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(initialsJson);
                var root = doc.RootElement;

                if (root.TryGetProperty("videoModel", out var vm) && vm.ValueKind == JsonValueKind.Object)
                {
                    title = GetString(vm, "title");
                    details = GetString(vm, "description");
                    code = GetString(vm, "idHashSlug") ?? GetIdString(vm, "id");
                    imageUrl = GetString(vm, "thumbURL");
                    canonicalUrl = GetString(vm, "pageURL");

                    if (vm.TryGetProperty("created", out var createdEl) && createdEl.ValueKind == JsonValueKind.Number && createdEl.TryGetInt64(out var unix) && unix > 0)
                        date = DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

                    if (vm.TryGetProperty("author", out var authorEl) && authorEl.ValueKind == JsonValueKind.Object)
                        authorName = GetString(authorEl, "name");
                }

                if (root.TryGetProperty("videoEntity", out var ve) && ve.ValueKind == JsonValueKind.Object)
                {
                    title ??= GetString(ve, "title");
                    details ??= GetString(ve, "description");
                    imageUrl ??= GetString(ve, "thumbBig");
                }

                if (root.TryGetProperty("videoSponsor", out var sponsor) && sponsor.ValueKind == JsonValueKind.Object)
                {
                    studioName ??= GetString(sponsor, "title");
                }

                if (root.TryGetProperty("videoTagsComponent", out var tagsComp)
                    && tagsComp.ValueKind == JsonValueKind.Object
                    && tagsComp.TryGetProperty("tags", out var tagsArr)
                    && tagsArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var tagObj in tagsArr.EnumerateArray())
                    {
                        if (tagObj.ValueKind != JsonValueKind.Object)
                            continue;
                        var name = ScraperUtilities.CleanText(GetString(tagObj, "name"));
                        if (string.IsNullOrWhiteSpace(name))
                            continue;

                        if (GetBool(tagObj, "isChannel"))
                        {
                            studioName = name;
                        }
                        else if (GetBool(tagObj, "isPornstar") || GetBool(tagObj, "isCreator"))
                        {
                            performers.Add(name);
                        }
                        else if (GetBool(tagObj, "isCategory") || GetBool(tagObj, "isTag"))
                        {
                            if (!name.Equals("HD Videos", StringComparison.OrdinalIgnoreCase)
                                && !name.Equals("4K Videos", StringComparison.OrdinalIgnoreCase))
                            {
                                tags.Add(name);
                            }
                        }
                    }
                }

                if (root.TryGetProperty("xplayerSettings", out var xp)
                    && xp.ValueKind == JsonValueKind.Object
                    && xp.TryGetProperty("sources", out var sourcesObj)
                    && sourcesObj.ValueKind == JsonValueKind.Object)
                {
                    CollectJsonStreams(sourcesObj, streams);
                }
            }
            catch
            {
                // Fall back to regex/OpenGraph extraction below.
            }
        }

        // Direct MP4 and HLS URLs exposed in <link rel="preload"> or page HTML
        foreach (Match m in DirectMp4UrlRegex.Matches(html))
        {
            var url = WebUtility.HtmlDecode(m.Value);
            if (url.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)
                || url.Contains("_TPL_", StringComparison.OrdinalIgnoreCase)
                || url.Contains("media=hls", StringComparison.OrdinalIgnoreCase))
                continue;
            AddStreamIfNew(streams, url, isHls: false);
        }

        foreach (Match m in HlsUrlRegex.Matches(html))
        {
            var url = WebUtility.HtmlDecode(m.Value);
            AddStreamIfNew(streams, url, isHls: true);
        }

        var rawTitle = title
            ?? structured.Title
            ?? DownloaderUtilities.ExtractMetaContent(html, "og:title")
            ?? DownloaderUtilities.ExtractHtmlTitle(html)
            ?? DownloaderUtilities.DeriveTitleFromUrl(sourceUrl, "xHamster Video");

        var cleanTitle = TitleSuffixRegex.Replace(rawTitle, string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(cleanTitle))
            cleanTitle = rawTitle.Trim();

        var finalCanonical = DownloaderUtilities.IsHttpUrl(canonicalUrl) ? canonicalUrl! : sourceUrl;
        var finalStudio = ScraperUtilities.CleanText(studioName)
            ?? ScraperUtilities.CleanText(authorName)
            ?? DefaultStudioName;

        var metadata = new ScrapedVideoDto
        {
            Title = cleanTitle,
            Code = code ?? fallbackId,
            Date = date ?? structured.Date,
            Details = ScraperUtilities.CleanText(details) ?? structured.Description,
            ImageUrl = imageUrl ?? structured.ImageUrl ?? DownloaderUtilities.ExtractMetaContent(html, "og:image"),
            StudioName = finalStudio,
            PerformerNames = ScraperUtilities.DeduplicateStrings(performers.Concat(structured.PerformerNames)),
            TagNames = ScraperUtilities.DeduplicateStrings(tags.Concat(structured.TagNames)),
            Urls = [finalCanonical]
        };

        var orderedStreams = streams
            .OrderBy(s => s.IsHls ? 1 : 0)
            .ThenByDescending(s => s.Height ?? 0)
            .ToList();

        return new ParsedXhamsterPage(cleanTitle, code ?? fallbackId, finalCanonical, orderedStreams, metadata);
    }

    internal static string? ExtractWindowInitialsJson(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
            return null;

        var idx = html.IndexOf("window.initials", StringComparison.Ordinal);
        if (idx < 0)
            return null;

        var start = html.IndexOf('{', idx);
        if (start < 0)
            return null;

        var depth = 0;
        var inString = false;
        var escaped = false;

        for (var i = start; i < html.Length; i++)
        {
            var c = html[i];
            if (inString)
            {
                if (escaped)
                    escaped = false;
                else if (c == '\\')
                    escaped = true;
                else if (c == '"')
                    inString = false;
                continue;
            }

            if (c == '"')
            {
                inString = true;
            }
            else if (c == '{')
            {
                depth++;
            }
            else if (c == '}')
            {
                depth--;
                if (depth == 0)
                    return html[start..(i + 1)];
            }
        }

        return null;
    }

    private static void CollectJsonStreams(JsonElement sourcesObj, List<StreamCandidate> streams)
    {
        if (sourcesObj.TryGetProperty("standard", out var std) && std.ValueKind == JsonValueKind.Object)
        {
            foreach (var codecProp in std.EnumerateObject())
            {
                if (codecProp.Value.ValueKind != JsonValueKind.Array)
                    continue;
                foreach (var item in codecProp.Value.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                        continue;
                    var u = GetString(item, "url");
                    var q = GetString(item, "quality") ?? GetString(item, "label");
                    if (DownloaderUtilities.IsHttpUrl(u))
                        AddStreamIfNew(streams, u!, isHls: u!.Contains(".m3u8", StringComparison.OrdinalIgnoreCase), explicitLabel: q);
                }
            }
        }

        if (sourcesObj.TryGetProperty("hls", out var hls) && hls.ValueKind == JsonValueKind.Object)
        {
            foreach (var codecProp in hls.EnumerateObject())
            {
                if (codecProp.Value.ValueKind != JsonValueKind.Object)
                    continue;
                var u = GetString(codecProp.Value, "url");
                if (DownloaderUtilities.IsHttpUrl(u))
                    AddStreamIfNew(streams, u!, isHls: true);
            }
        }
    }

    private static void AddStreamIfNew(List<StreamCandidate> streams, string url, bool isHls, string? explicitLabel = null)
    {
        if (streams.Any(s => string.Equals(s.Url, url, StringComparison.OrdinalIgnoreCase)))
            return;

        var height = InferHeight(explicitLabel) ?? InferHeight(url);
        var qualityId = isHls
            ? (height is > 0 ? $"hls-{height}p" : "hls-auto")
            : (height is > 0 ? $"mp4-{height}p" : "mp4-default");
        var label = isHls
            ? (height is > 0 ? $"{height}p (HLS)" : "HLS")
            : (height is > 0 ? $"{height}p (MP4)" : "MP4");

        streams.Add(new StreamCandidate(qualityId, label, url, Width: null, Height: height, Bandwidth: null, IsHls: isHls));
    }

    internal static List<StreamCandidate> ParseHlsVariants(string masterPlaylist, string masterUrl)
    {
        var results = new List<StreamCandidate>();
        if (string.IsNullOrWhiteSpace(masterPlaylist) || !Uri.TryCreate(masterUrl, UriKind.Absolute, out var baseUri))
            return results;

        var lines = masterPlaylist.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = 0; i < lines.Length - 1; i++)
        {
            if (!lines[i].StartsWith("#EXT-X-STREAM-INF:", StringComparison.OrdinalIgnoreCase))
                continue;

            var variantLine = lines[i + 1];
            if (variantLine.StartsWith('#') || !Uri.TryCreate(baseUri, variantLine, out var resolved))
                continue;

            int? width = null;
            int? height = null;
            var resMatch = ResolutionAttrRegex.Match(lines[i]);
            if (resMatch.Success
                && int.TryParse(resMatch.Groups["w"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var w)
                && int.TryParse(resMatch.Groups["h"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var h))
            {
                width = w;
                height = h;
            }

            long? bw = null;
            var bwMatch = BandwidthAttrRegex.Match(lines[i]);
            if (bwMatch.Success && long.TryParse(bwMatch.Groups["bw"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedBw))
                bw = parsedBw;

            height ??= InferHeight(variantLine);
            var qId = height is > 0 ? $"hls-{height}p" : $"hls-{results.Count + 1}";
            var label = height is > 0 ? $"{height}p (HLS)" : "HLS";
            results.Add(new StreamCandidate(qId, label, resolved.AbsoluteUri, width, height, bw, IsHls: true));
        }

        return results;
    }

    internal static List<string> ParseHlsSegments(string mediaPlaylist, string mediaUrl)
    {
        var segments = new List<string>();
        if (string.IsNullOrWhiteSpace(mediaPlaylist) || !Uri.TryCreate(mediaUrl, UriKind.Absolute, out var baseUri))
            return segments;

        var lines = mediaPlaylist.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var line in lines)
        {
            if (line.StartsWith('#'))
                continue;
            if (Uri.TryCreate(baseUri, line, out var segUri))
                segments.Add(segUri.AbsoluteUri);
        }

        return segments;
    }

    internal static StreamCandidate? SelectStream(IReadOnlyList<StreamCandidate> streams, string? qualityId, int? maxHeight)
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
            var within = streams
                .Where(s => s.Height is null || s.Height <= maxHeight)
                .OrderBy(s => s.IsHls ? 1 : 0)
                .ThenByDescending(s => s.Height ?? 0)
                .ThenByDescending(s => s.Bandwidth ?? 0)
                .FirstOrDefault();
            if (within is not null)
                return within;

            return streams.OrderBy(s => s.Height ?? int.MaxValue).First();
        }

        return streams
            .OrderBy(s => s.IsHls ? 1 : 0)
            .ThenByDescending(s => s.Height ?? 0)
            .ThenByDescending(s => s.Bandwidth ?? 0)
            .First();
    }

    private static int? InferHeight(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var m = HeightRegex.Match(value);
        return m.Success && int.TryParse(m.Groups["h"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var h)
            ? h
            : null;
    }

    private static string? GetString(JsonElement obj, string prop)
        => obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static string? GetIdString(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el))
            return null;
        return el.ValueKind switch
        {
            JsonValueKind.String => el.GetString(),
            JsonValueKind.Number => el.GetRawText(),
            _ => null
        };
    }

    private static bool GetBool(JsonElement obj, string prop)
        => obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.True;

    private async Task<string> FetchPageHtmlAsync(string url, CancellationToken ct)
    {
        var doc = await RequestExecutor.FetchDocumentAsync(CreateHttpClient(), new Uri(url), AccessOperation.Metadata, ct);
        return doc.Body;
    }

    private static async Task<string> FetchStringAsync(
        HttpClient client,
        string url,
        IReadOnlyDictionary<string, string>? headers,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd(DownloaderUtilities.DefaultUserAgent);
        req.Headers.Accept.ParseAdd("text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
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

    internal sealed record StreamCandidate(
        string QualityId,
        string Label,
        string Url,
        int? Width,
        int? Height,
        long? Bandwidth,
        bool IsHls);

    internal sealed record ParsedXhamsterPage(
        string Title,
        string Code,
        string CanonicalUrl,
        IReadOnlyList<StreamCandidate> Streams,
        ScrapedVideoDto Metadata);
}
