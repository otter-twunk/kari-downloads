using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cove.Core.DTOs;
using Cove.Plugins;
using Cove.Sdk;
using KariDownloads.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BoyfriendtvDownloader;

public sealed class BoyfriendtvDownloaderExtension : CoveExtensionBase, IDownloaderProvider
{
    public const string PrimaryDownloaderId = "karinauts.downloaders.boyfriendtv.video";
    public const string StudioName = "BoyFriendTV";
    private static readonly string[] SupportedDomains = BoyfriendtvAuthHelper.SupportedDomains;

    private static readonly Regex VideoOrEmbedPathRegex = new(
        @"^/(?:[a-z]{2}/)?(?:videos|embed)/",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex VideoIdRegex = new(
        @"/(?:videos|embed)/(?<id>\d+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MediaDefinitionsStartRegex = new(
        @"(?is)\bmediaDefinitions\s*[:=]\s*(?=\[)",
        RegexOptions.Compiled);

    private static readonly Regex FlashvarsStartRegex = new(
        @"(?is)\bflashvars_\d+\s*=\s*(?=\{)",
        RegexOptions.Compiled);

    private static readonly Regex PlayerConfigSourcesStartRegex = new(
        @"(?is)\bsources\s*:\s*(?=[\{\[])",
        RegexOptions.Compiled);

    private static readonly Regex JsonLdScriptRegex = new(
        @"(?is)<script\b[^>]*type\s*=\s*['""]application/ld\+json['""][^>]*>(?<json>.*?)</script>",
        RegexOptions.Compiled);

    private static readonly Regex VideoUrlPropertyRegex = new(
        @"(?is)""videoUrl""\s*:\s*""(?<url>[^""]+)""",
        RegexOptions.Compiled);

    private static readonly Regex PreviewOrTrailerUrlRegex = new(
        @"(?i)(?:^|[/_.-])(?:preview|trailer|thumb|teaser)(?:[/_.-]|$)",
        RegexOptions.Compiled);

    private static readonly Regex HlsResolutionRegex = new(
        @"RESOLUTION\s*=\s*(?<w>\d+)x(?<h>\d+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HlsBandwidthRegex = new(
        @"BANDWIDTH\s*=\s*(?<bw>\d+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HlsNameRegex = new(
        @"NAME\s*=\s*""(?<name>[^""]+)""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex FfmpegTimeRegex = new(
        @"time=(?<hours>\d{2}):(?<mins>\d{2}):(?<secs>\d{2}(?:\.\d+)?)",
        RegexOptions.Compiled);

    private static readonly Regex TitleSuffixRegex = new(
        @"\s*(?:\||-)\s*BoyFriendTV(?:\.com)?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private const int MaxConcurrentHlsSegments = 6;
    private static readonly ConcurrentDictionary<string, bool> FfmpegAvailabilityCache = new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, (ResolvedMediaPage Page, DateTime Expiry)> _pageCache =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly BoyfriendtvAuthHelper _auth = new();
    private IServiceProvider? _services;
    private IConfiguration? _configuration;

    private static readonly DownloaderDescriptor PrimaryDescriptor = new(
        PrimaryDownloaderId,
        "BoyfriendTV Downloader",
        DownloaderEntity.Video,
        [
            "https://boyfriend.tv/*",
            "https://*.boyfriend.tv/*",
            "https://boyfriendtv.com/*",
            "https://*.boyfriendtv.com/*"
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

    public Task<DownloaderUrlMatch?> MatchAsync(string url, CancellationToken ct)
    {
        if (!IsSupportedUrl(url))
            return Task.FromResult<DownloaderUrlMatch?>(null);

        // Match purely from URL structure without hitting boyfriendtv.com during staging.
        // Full page inspection and stream/quality resolution happen during DownloadAsync.
        return Task.FromResult<DownloaderUrlMatch?>(new DownloaderUrlMatch(
            PrimaryDescriptor.Id,
            url,
            QualityOptions: null,
            Label: DownloaderUtilities.DeriveTitleFromUrl(url, "BoyfriendTV Downloader")));
    }

    public async Task<DownloaderResult?> DownloadAsync(
        DownloaderRequest request,
        IDownloaderHost host,
        CancellationToken ct)
    {
        if (!string.Equals(request.DownloaderId, PrimaryDescriptor.Id, StringComparison.OrdinalIgnoreCase))
            return null;

        if (!IsSupportedUrl(request.Url))
            throw new InvalidOperationException($"Unsupported URL for BoyfriendTV Downloader: {request.Url}");

        host.ReportProgress(5.0, "Inspecting BoyfriendTV media page...");
        var client = CreateHttpClient(host);
        var (effectiveUrl, sessionHeaders) = await _auth.ResolvePageTargetAndHeadersAsync(
            client,
            request.Url,
            _services,
            _configuration,
            SafeExtensionId,
            SafeExtensionName,
            ct);

        var pageInfo = await InspectPageAsync(effectiveUrl, client, sessionHeaders, ct, canonicalizeUrl: false);

        var selectedStream = SelectStream(pageInfo.Streams, request.QualityId, request.MaxHeight)
            ?? throw new InvalidOperationException($"Could not resolve a suitable video stream for {request.Url}");

        var isHls = selectedStream.Format.Equals("hls", StringComparison.OrdinalIgnoreCase)
            || IsHlsUrl(selectedStream.VideoUrl);

        var downloadHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Referer"] = pageInfo.PageUrl
        };
        if (sessionHeaders.TryGetValue("User-Agent", out var ua) && !string.IsNullOrWhiteSpace(ua))
            downloadHeaders["User-Agent"] = ua;

        string localPath;
        if (isHls)
        {
            Directory.CreateDirectory(host.TempDirectory);
            localPath = await DownloadHlsAsync(
                client,
                selectedStream.VideoUrl,
                pageInfo.PageUrl,
                request.QualityId,
                request.MaxHeight,
                downloadHeaders,
                host,
                ct);
        }
        else
        {
            var directExtension = DownloaderUtilities.EnsureExtensionFromUrl(selectedStream.VideoUrl, ".mp4");
            localPath = await DownloaderUtilities.DownloadToTempFileAsync(
                client,
                selectedStream.VideoUrl,
                host,
                "downloaded" + directExtension,
                ct,
                headers: downloadHeaders);
        }

        var finalExtension = Path.GetExtension(localPath);
        if (string.IsNullOrWhiteSpace(finalExtension))
            finalExtension = ".mp4";
        var originalFileName = DownloaderUtilities.SanitizeFileName(pageInfo.Title) + finalExtension;

        var codeMatch = VideoIdRegex.Match(request.Url);
        var code = codeMatch.Success ? codeMatch.Groups["id"].Value : null;

        return await MediaFinalizer.CompleteVideoAsync(new DownloaderResult(
            LocalPath: Path.GetFileName(localPath),
            OriginalFilename: originalFileName,
            InlineVideoMetadata: new ScrapedVideoDto
            {
                Title = pageInfo.Title,
                Code = code,
                Details = pageInfo.Description,
                Date = pageInfo.Date,
                Urls = [request.SourceUrl ?? request.Url],
                StudioName = StudioName,
                PerformerNames = pageInfo.PerformerNames,
                TagNames = pageInfo.TagNames,
                ImageUrl = pageInfo.ImageUrl
            }), host, FfmpegLocator.Resolve(_configuration, "karinauts.downloaders.boyfriendtv"), ct);
    }

    public static bool IsSupportedUrl(string? url)
    {
        return DownloaderUtilities.IsHttpUrl(url)
            && DownloaderUtilities.IsAnyHost(url, SupportedDomains)
            && Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && VideoOrEmbedPathRegex.IsMatch(uri.AbsolutePath);
    }

    internal async Task<ResolvedMediaPage?> TryInspectPageAsync(string url, IDownloaderHost? host, CancellationToken ct)
    {
        if (SiteRequestGate.IsBlocked("https://boyfriend.tv/"))
            return null;

        try
        {
            var client = CreateHttpClient(host);
            var (effectiveUrl, headers) = await _auth.ResolvePageTargetAndHeadersAsync(
                client,
                url,
                _services,
                _configuration,
                SafeExtensionId,
                SafeExtensionName,
                ct);
            return await InspectPageAsync(effectiveUrl, client, headers, ct, canonicalizeUrl: false);
        }
        catch
        {
            return null;
        }
    }

    internal async Task<ResolvedMediaPage> InspectPageAsync(string url, IDownloaderHost? host, CancellationToken ct)
    {
        var client = CreateHttpClient(host);
        var (effectiveUrl, headers) = await _auth.ResolvePageTargetAndHeadersAsync(
            client,
            url,
            _services,
            _configuration,
            SafeExtensionId,
            SafeExtensionName,
            ct);
        return await InspectPageAsync(effectiveUrl, client, headers, ct, canonicalizeUrl: false);
    }

    private async Task<ResolvedMediaPage> InspectPageAsync(
        string url,
        HttpClient client,
        IReadOnlyDictionary<string, string> headers,
        CancellationToken ct,
        bool canonicalizeUrl = true)
    {
        if (canonicalizeUrl)
            url = BoyfriendtvAuthHelper.CanonicalizePageUrl(url);
        var revision = await KariDownloadsBridge.GetSiteRevisionAsync("boyfriend.tv", ct);
        var cookieKey = headers.TryGetValue("Cookie", out var c) ? c : string.Empty;
        var cacheKey = $"{url}|{revision}|{cookieKey}";
        if (_pageCache.TryGetValue(cacheKey, out var entry) && entry.Expiry > DateTime.UtcNow)
            return entry.Page;

        var html = await BoyfriendtvAuthHelper.FetchPageHtmlAsync(
            client,
            url,
            headers,
            _configuration,
            SafeExtensionId,
            SafeExtensionName,
            DownloaderUtilities.DefaultUserAgent,
            ct,
            canonicalizeUrl: false);

        var parsed = ParsePage(html, url);
        _pageCache[cacheKey] = (parsed, DateTime.UtcNow.AddMinutes(5));
        return parsed;
    }

    internal static ResolvedMediaPage ParsePage(string html, string pageUrl)
    {
        var rawTitle = DownloaderUtilities.ExtractHtmlTitle(html)
            ?? DownloaderUtilities.DeriveTitleFromUrl(pageUrl, "BoyfriendTV Video");
        var cleanTitle = CleanTitle(rawTitle);

        var structured = ScraperUtilities.ExtractStructuredMetadata(html, StudioName);
        var finalTitle = !string.IsNullOrWhiteSpace(structured.Title)
            ? CleanTitle(structured.Title)
            : cleanTitle;

        var (performers, tags) = BoyfriendtvAuthHelper.ExtractVideoPerformersAndTags(
            html, structured.PerformerNames, structured.TagNames, DownloaderUtilities.CleanHtmlFragment);

        var streams = ExtractMediaStreams(html, pageUrl);
        if (streams.Count == 0)
        {
            var fallbackUrl = ExtractFallbackMediaUrl(html, pageUrl);
            if (!string.IsNullOrWhiteSpace(fallbackUrl))
            {
                var format = IsHlsUrl(fallbackUrl) ? "hls" : "mp4";
                AddStreamIfNew(streams, new MediaStream(fallbackUrl, "default", format, null, true));
            }
        }

        if (streams.Count == 0)
            throw new InvalidOperationException($"Could not locate a media stream on {pageUrl}");

        return new ResolvedMediaPage(
            pageUrl,
            finalTitle,
            structured.Description,
            structured.Date,
            structured.ImageUrl,
            performers,
            tags,
            streams);
    }

    internal static string CleanTitle(string title)
    {
        var cleaned = TitleSuffixRegex.Replace(title.Trim(), string.Empty).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? "Untitled" : cleaned;
    }

    internal static List<MediaStream> ExtractMediaStreams(string html, string pageUrl)
    {
        var streams = new List<MediaStream>();

        // 1. Try mediaDefinitions JSON array (balanced brackets handle nested arrays/objects)
        foreach (Match mediaDefMatch in MediaDefinitionsStartRegex.Matches(html))
        {
            var json = ExtractBalancedJson(html, mediaDefMatch.Index + mediaDefMatch.Length);
            if (!string.IsNullOrEmpty(json))
                ParseMediaDefinitionsJson(json, pageUrl, streams);
        }

        // 2. Try flashvars JSON object
        foreach (Match flashvarsMatch in FlashvarsStartRegex.Matches(html))
        {
            var json = ExtractBalancedJson(html, flashvarsMatch.Index + flashvarsMatch.Length);
            if (string.IsNullOrEmpty(json))
                continue;

            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("mediaDefinitions", out var definitionsElem)
                    && definitionsElem.ValueKind == JsonValueKind.Array)
                {
                    ParseMediaDefinitionsArray(definitionsElem, pageUrl, streams);
                }
            }
            catch (JsonException)
            {
                // Ignore malformed flashvars JSON
            }
        }

        // 3. Try playerConfig.sources object or array (flat or nested quality maps)
        foreach (Match sourcesMatch in PlayerConfigSourcesStartRegex.Matches(html))
        {
            var json = ExtractBalancedJson(html, sourcesMatch.Index + sourcesMatch.Length);
            if (!string.IsNullOrEmpty(json))
                ParsePlayerConfigSourcesJson(json, pageUrl, streams);
        }

        // 4. Only check JSON-LD VideoObject.contentUrl and raw videoUrl regex when no authoritative
        //    player config (mediaDefinitions / flashvars / playerConfig.sources) produced a stream.
        //    Live boyfriend.tv pages often have stale/404 contentUrl or hover-preview MP4s alongside hlsAuto.
        if (streams.Count == 0)
        {
            ExtractJsonLdContentUrls(html, pageUrl, streams);
        }

        if (streams.Count == 0)
        {
            foreach (Match match in VideoUrlPropertyRegex.Matches(html))
            {
                var raw = match.Groups["url"].Value.Replace(@"\/", "/");
                var normalized = NormalizeMediaUrl(raw, pageUrl);
                if (string.IsNullOrWhiteSpace(normalized) || IsPreviewOrTrailerUrl(normalized))
                    continue;

                var format = IsHlsUrl(normalized) ? "hls" : "mp4";
                AddStreamIfNew(streams, new MediaStream(normalized, "default", format, null, true));
            }
        }

        return streams;
    }

    internal static bool IsHlsUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;

        return url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase)
            || url.Contains("/media=hls", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPreviewOrTrailerUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        return PreviewOrTrailerUrlRegex.IsMatch(uri.AbsolutePath);
    }

    private static int? TryParseHeight(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var trimmed = value.Trim().TrimEnd('p', 'P');
        return int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : null;
    }

    private static void AddStreamIfNew(List<MediaStream> streams, MediaStream candidate)
    {
        if (streams.All(s => !string.Equals(s.VideoUrl, candidate.VideoUrl, StringComparison.OrdinalIgnoreCase)))
            streams.Add(candidate);
    }

    /// <summary>
    /// Extracts a balanced JSON object (<c>{...}</c>) or array (<c>[...]</c>) starting at <paramref name="openIndex"/>,
    /// properly skipping string literals and escaped characters.
    /// </summary>
    internal static string? ExtractBalancedJson(string text, int openIndex)
    {
        if (openIndex < 0 || openIndex >= text.Length)
            return null;

        var open = text[openIndex];
        var close = open switch
        {
            '{' => '}',
            '[' => ']',
            _ => '\0'
        };
        if (close == '\0')
            return null;

        var depth = 0;
        var inString = false;
        var quoteChar = '\0';
        var escaped = false;

        for (var i = openIndex; i < text.Length; i++)
        {
            var ch = text[i];
            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                    continue;
                }
                if (ch == '\\')
                {
                    escaped = true;
                    continue;
                }
                if (ch == quoteChar)
                {
                    inString = false;
                }
                continue;
            }

            if (ch is '"' or '\'')
            {
                inString = true;
                quoteChar = ch;
                continue;
            }

            if (ch == open)
            {
                depth++;
            }
            else if (ch == close)
            {
                depth--;
                if (depth == 0)
                    return text.Substring(openIndex, i - openIndex + 1);
            }
        }

        return null;
    }

    private static void ExtractJsonLdContentUrls(string html, string pageUrl, List<MediaStream> streams)
    {
        foreach (Match match in JsonLdScriptRegex.Matches(html))
        {
            var rawJson = match.Groups["json"].Value.Trim();
            if (string.IsNullOrEmpty(rawJson))
                continue;

            try
            {
                using var doc = JsonDocument.Parse(rawJson);
                InspectJsonLdElementForContentUrl(doc.RootElement, pageUrl, streams);
            }
            catch (JsonException)
            {
                // Ignore malformed JSON-LD
            }
        }
    }

    private static void InspectJsonLdElementForContentUrl(JsonElement element, string pageUrl, List<MediaStream> streams)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                InspectJsonLdElementForContentUrl(item, pageUrl, streams);
            return;
        }

        if (element.ValueKind != JsonValueKind.Object)
            return;

        if (element.TryGetProperty("@graph", out var graph))
            InspectJsonLdElementForContentUrl(graph, pageUrl, streams);

        var isVideoObject = element.TryGetProperty("@type", out var typeProp)
            && typeProp.ValueKind == JsonValueKind.String
            && string.Equals(typeProp.GetString(), "VideoObject", StringComparison.OrdinalIgnoreCase);

        if (isVideoObject
            && element.TryGetProperty("contentUrl", out var contentUrlProp)
            && contentUrlProp.ValueKind == JsonValueKind.String)
        {
            var normalized = NormalizeMediaUrl(contentUrlProp.GetString(), pageUrl);
            if (!string.IsNullOrWhiteSpace(normalized) && !IsPreviewOrTrailerUrl(normalized))
            {
                var format = IsHlsUrl(normalized) ? "hls" : "mp4";
                AddStreamIfNew(streams, new MediaStream(normalized, "default", format, null, false));
            }
        }
    }

    private static void ParsePlayerConfigSourcesJson(string json, string pageUrl, List<MediaStream> streams)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            ParsePlayerConfigSourcesElement(doc.RootElement, pageUrl, streams, parentKey: null);
        }
        catch (JsonException)
        {
            // Ignore malformed sources JSON
        }
    }

    private static void ParsePlayerConfigSourcesElement(
        JsonElement element,
        string pageUrl,
        List<MediaStream> streams,
        string? parentKey)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object)
                {
                    string? url = null;
                    if (item.TryGetProperty("src", out var srcProp) && srcProp.ValueKind == JsonValueKind.String)
                        url = srcProp.GetString();
                    else if (item.TryGetProperty("url", out var urlProp) && urlProp.ValueKind == JsonValueKind.String)
                        url = urlProp.GetString();
                    else if (item.TryGetProperty("file", out var fileProp) && fileProp.ValueKind == JsonValueKind.String)
                        url = fileProp.GetString();
                    else if (item.TryGetProperty("videoUrl", out var vUrlProp) && vUrlProp.ValueKind == JsonValueKind.String)
                        url = vUrlProp.GetString();

                    if (string.IsNullOrWhiteSpace(url))
                        continue;

                    var normalizedUrl = NormalizeMediaUrl(url, pageUrl);
                    if (string.IsNullOrWhiteSpace(normalizedUrl) || IsPreviewOrTrailerUrl(normalizedUrl))
                        continue;

                    string? label = null;
                    if (item.TryGetProperty("label", out var labelProp) && labelProp.ValueKind == JsonValueKind.String)
                        label = labelProp.GetString();
                    else if (item.TryGetProperty("quality", out var qProp) && qProp.ValueKind == JsonValueKind.String)
                        label = qProp.GetString();
                    else if (item.TryGetProperty("res", out var resProp) && resProp.ValueKind == JsonValueKind.Number && resProp.TryGetInt32(out var resNum))
                        label = resNum.ToString(CultureInfo.InvariantCulture);

                    string? type = item.TryGetProperty("type", out var typeProp) && typeProp.ValueKind == JsonValueKind.String
                        ? typeProp.GetString()
                        : null;

                    var isHls = (type != null && (type.Contains("mpegurl", StringComparison.OrdinalIgnoreCase) || type.Contains("hls", StringComparison.OrdinalIgnoreCase)))
                        || (parentKey != null && parentKey.Contains("hls", StringComparison.OrdinalIgnoreCase))
                        || IsHlsUrl(normalizedUrl);

                    var height = TryParseHeight(label);
                    var format = isHls ? "hls" : "mp4";
                    var qualityId = height != null ? height.Value.ToString(CultureInfo.InvariantCulture) : (label ?? parentKey ?? "default");
                    AddStreamIfNew(streams, new MediaStream(normalizedUrl, qualityId, format, height, false));
                }
                else if (item.ValueKind == JsonValueKind.String)
                {
                    AddSourceStringCandidate(parentKey ?? "default", item.GetString(), pageUrl, streams);
                }
            }
            return;
        }

        if (element.ValueKind != JsonValueKind.Object)
            return;

        foreach (var prop in element.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.String)
            {
                var effectiveKey = string.IsNullOrWhiteSpace(parentKey) ? prop.Name : $"{parentKey}:{prop.Name}";
                AddSourceStringCandidate(prop.Name, prop.Value.GetString(), pageUrl, streams, effectiveKey);
            }
            else if (prop.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            {
                ParsePlayerConfigSourcesElement(prop.Value, pageUrl, streams, prop.Name);
            }
        }
    }

    private static void AddSourceStringCandidate(
        string key,
        string? rawUrl,
        string pageUrl,
        List<MediaStream> streams,
        string? contextKey = null)
    {
        var normalizedUrl = NormalizeMediaUrl(rawUrl, pageUrl);
        if (string.IsNullOrWhiteSpace(normalizedUrl) || IsPreviewOrTrailerUrl(normalizedUrl))
            return;

        var hintKey = contextKey ?? key;
        var isHls = hintKey.Contains("hls", StringComparison.OrdinalIgnoreCase)
            || IsHlsUrl(normalizedUrl);

        var height = TryParseHeight(key);
        var format = isHls ? "hls" : "mp4";
        var qualityId = height != null ? height.Value.ToString(CultureInfo.InvariantCulture) : key;
        AddStreamIfNew(streams, new MediaStream(normalizedUrl, qualityId, format, height, key.Equals("hlsAuto", StringComparison.OrdinalIgnoreCase)));
    }

    private static void ParseMediaDefinitionsJson(string json, string pageUrl, List<MediaStream> streams)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                ParseMediaDefinitionsArray(doc.RootElement, pageUrl, streams);
            }
        }
        catch (JsonException)
        {
            // Ignore malformed JSON array
        }
    }

    private static void ParseMediaDefinitionsArray(JsonElement arrayElem, string pageUrl, List<MediaStream> streams)
    {
        foreach (var item in arrayElem.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;

            string? videoUrl = null;
            if (item.TryGetProperty("videoUrl", out var vUrl) && vUrl.ValueKind == JsonValueKind.String)
                videoUrl = vUrl.GetString();
            else if (item.TryGetProperty("url", out var urlProp) && urlProp.ValueKind == JsonValueKind.String)
                videoUrl = urlProp.GetString();

            if (string.IsNullOrWhiteSpace(videoUrl))
                continue;

            var normalizedUrl = NormalizeMediaUrl(videoUrl, pageUrl);
            if (string.IsNullOrWhiteSpace(normalizedUrl))
                continue;

            string? format = null;
            if (item.TryGetProperty("format", out var formatProp) && formatProp.ValueKind == JsonValueKind.String)
                format = formatProp.GetString()?.ToLowerInvariant();

            string? quality = null;
            int? height = null;
            if (item.TryGetProperty("quality", out var qProp))
            {
                if (qProp.ValueKind == JsonValueKind.String)
                {
                    quality = qProp.GetString();
                }
                else if (qProp.ValueKind == JsonValueKind.Number && qProp.TryGetInt32(out var qNum))
                {
                    quality = qNum.ToString(CultureInfo.InvariantCulture);
                    height = qNum;
                }
            }

            if (height == null)
                height = TryParseHeight(quality);

            var isDefault = item.TryGetProperty("defaultQuality", out var defProp)
                && defProp.ValueKind is JsonValueKind.True;

            var streamFormat = format ?? (IsHlsUrl(normalizedUrl) ? "hls" : "mp4");
            var qualityId = quality ?? (height != null ? $"{height}p" : "default");

            AddStreamIfNew(streams, new MediaStream(normalizedUrl, qualityId, streamFormat, height, isDefault));
        }
    }

    internal static string? NormalizeMediaUrl(string? rawUrl, string pageUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
            return null;

        var trimmed = rawUrl.Trim().Replace(@"\/", "/");

        // Handle BoyfriendTV /key= CDN paths
        if (trimmed.StartsWith("/key=", StringComparison.OrdinalIgnoreCase))
            return $"https://cdn.boyfriendtv.com{trimmed}";

        if (trimmed.StartsWith("//", StringComparison.Ordinal))
            return $"https:{trimmed}";

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var absUri))
            return absUri.ToString();

        if (Uri.TryCreate(new Uri(pageUrl), trimmed, out var relUri))
            return relUri.ToString();

        return null;
    }

    internal static string? ExtractFallbackMediaUrl(string html, string pageUrl)
    {
        var candidates = new[]
        {
            DownloaderUtilities.ExtractMetaContent(html, "og:video:secure_url"),
            DownloaderUtilities.ExtractMetaContent(html, "og:video:url"),
            DownloaderUtilities.ExtractMetaContent(html, "og:video"),
            DownloaderUtilities.ExtractFirstRawMatch(html, @"(?is)<video[^>]+src\s*=\s*['""]([^'""]+)['""]"),
            DownloaderUtilities.ExtractFirstRawMatch(html, @"(?is)<source[^>]+src\s*=\s*['""]([^'""]+)['""]"),
            DownloaderUtilities.ExtractFirstRawMatch(html, @"(?is)(https?://[^'""<>\s]+\.(?:mp4|m4v)(?:\?[^'""<>\s]*)?)")
        };

        foreach (var raw in candidates)
        {
            var normalized = NormalizeMediaUrl(raw, pageUrl);
            if (!string.IsNullOrWhiteSpace(normalized) && !IsPreviewOrTrailerUrl(normalized))
                return normalized;
        }

        return null;
    }

    internal static MediaStream? SelectStream(IReadOnlyList<MediaStream> streams, string? requestedQualityId, int? maxHeight)
    {
        if (streams.Count == 0)
            return null;

        // 1. Exact quality ID match if requested (prefer MP4 if multiple formats share the same qualityId)
        if (!string.IsNullOrWhiteSpace(requestedQualityId))
        {
            var requestedHeight = TryParseHeight(requestedQualityId);
            var match = streams
                .Where(s => string.Equals(s.QualityId, requestedQualityId, StringComparison.OrdinalIgnoreCase)
                    || (requestedHeight != null && s.Height == requestedHeight))
                .OrderByDescending(s => s.Format.Equals("mp4", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(s => s.IsDefault)
                .FirstOrDefault();
            if (match != null)
                return match;
        }

        // 2. Filter by maxHeight if requested
        var candidates = streams.AsEnumerable();
        if (maxHeight is > 0)
        {
            var withinLimit = candidates.Where(s => s.Height == null || s.Height <= maxHeight.Value).ToList();
            if (withinLimit.Count > 0)
                candidates = withinLimit;
        }

        // 3. Prefer MP4 over HLS, then highest resolution, then defaultQuality
        return candidates
            .OrderByDescending(s => s.Format.Equals("mp4", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(s => s.Height ?? 0)
            .ThenByDescending(s => s.IsDefault)
            .FirstOrDefault();
    }

    private async Task<string> DownloadHlsAsync(
        HttpClient client,
        string hlsUrl,
        string pageUrl,
        string? requestedQualityId,
        int? maxHeight,
        IReadOnlyDictionary<string, string> headers,
        IDownloaderHost host,
        CancellationToken ct)
    {
        var requestHeaders = BuildCdnHeaders(pageUrl, headers);
        host.ReportProgress(8.0, "Inspecting BoyfriendTV stream manifest...");

        var activePlaylistUrl = hlsUrl;
        double? totalDurationSeconds = null;

        try
        {
            string playlistText;

            using (var initialReq = CreateCdnRequest(hlsUrl, requestHeaders))
            using (var initialResp = await client.SendAsync(initialReq, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                initialResp.EnsureSuccessStatusCode();
                if (initialResp.RequestMessage?.RequestUri is { IsAbsoluteUri: true } finalUri)
                    activePlaylistUrl = finalUri.AbsoluteUri;

                var contentType = initialResp.Content.Headers.ContentType?.MediaType;
                var contentLength = initialResp.Content.Headers.ContentLength;
                await using var respStream = await initialResp.Content.ReadAsStreamAsync(ct);

                var peekBuffer = new byte[512];
                var peekRead = await ReadPrefixAsync(respStream, peekBuffer, ct);

                if (IsDirectVideoResponse(contentType, peekBuffer.AsSpan(0, peekRead)))
                {
                    var mp4Path = Path.Combine(host.TempDirectory, "downloaded.mp4");
                    await StreamDirectVideoAsync(respStream, peekBuffer, peekRead, contentLength, mp4Path, host, ct);
                    return mp4Path;
                }

                using var ms = new MemoryStream(Math.Max(peekRead, 4096));
                if (peekRead > 0)
                    ms.Write(peekBuffer, 0, peekRead);
                await respStream.CopyToAsync(ms, ct);
                playlistText = Encoding.UTF8.GetString(ms.ToArray());
            }

            if (playlistText.Contains("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase))
            {
                var variants = ParseHlsVariants(playlistText, activePlaylistUrl);
                var bestVariant = SelectHlsVariant(variants, requestedQualityId, maxHeight);
                if (bestVariant != null)
                {
                    var (variantText, variantFinalUrl) = await FetchCdnTextAsync(client, bestVariant.Url, requestHeaders, ct);
                    activePlaylistUrl = variantFinalUrl;
                    playlistText = variantText;
                }
            }

            var mediaPlaylist = ParseHlsMediaPlaylist(playlistText, activePlaylistUrl);
            totalDurationSeconds = mediaPlaylist.TotalDurationSeconds;

            if (mediaPlaylist.SegmentUrls.Count > 0 && !mediaPlaylist.RequiresFfmpegDemux)
            {
                var tsPath = Path.Combine(host.TempDirectory, "downloaded.ts");
                return await DownloadHlsSegmentsConcurrentAsync(
                    client,
                    mediaPlaylist.SegmentUrls,
                    tsPath,
                    requestHeaders,
                    host,
                    ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Fall back to FFmpeg when the CDN redirects to an unlisted host, rejects HttpClient
            // headers/TLS, or uses playlist features that require FFmpeg's native HLS demuxer.
            var ffmpegBinary = ResolveFfmpegPath(_configuration);
            if (!IsFfmpegAvailable(ffmpegBinary))
                throw;

            activePlaylistUrl = hlsUrl;
        }

        var fallbackMp4Path = Path.Combine(host.TempDirectory, "downloaded.mp4");
        return await DownloadHlsWithFfmpegAsync(
            activePlaylistUrl,
            fallbackMp4Path,
            pageUrl,
            totalDurationSeconds,
            headers,
            host,
            ct);
    }

    internal static bool IsDirectVideoResponse(string? contentType, ReadOnlySpan<byte> prefix)
    {
        if (!string.IsNullOrWhiteSpace(contentType))
        {
            if (contentType.Equals("video/mp4", StringComparison.OrdinalIgnoreCase)
                || contentType.Equals("video/quicktime", StringComparison.OrdinalIgnoreCase)
                || contentType.Equals("video/x-m4v", StringComparison.OrdinalIgnoreCase)
                || contentType.Equals("video/webm", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (prefix.Length >= 8)
        {
            var looksLikeM3u8 = prefix[0] == (byte)'#'
                && prefix[1] == (byte)'E'
                && prefix[2] == (byte)'X'
                && prefix[3] == (byte)'T';
            var hasFtyp = prefix[4] == (byte)'f'
                && prefix[5] == (byte)'t'
                && prefix[6] == (byte)'y'
                && prefix[7] == (byte)'p';
            if (!looksLikeM3u8 && hasFtyp)
                return true;
        }

        return false;
    }

    private static async Task<int> ReadPrefixAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct);
            if (read == 0)
                break;
            total += read;
        }
        return total;
    }

    private static async Task StreamDirectVideoAsync(
        Stream source,
        byte[] prefix,
        int prefixLength,
        long? totalBytes,
        string destinationPath,
        IDownloaderHost host,
        CancellationToken ct)
    {
        if (File.Exists(destinationPath))
            File.Delete(destinationPath);

        host.ReportProgress(10.0, "Downloading BoyfriendTV direct video...");
        await using var output = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        if (prefixLength > 0)
            await output.WriteAsync(prefix.AsMemory(0, prefixLength), ct);

        var copyBuffer = new byte[81920];
        long downloaded = prefixLength;
        var lastReportedPct = 10.0;

        int read;
        while ((read = await source.ReadAsync(copyBuffer, ct)) > 0)
        {
            await output.WriteAsync(copyBuffer.AsMemory(0, read), ct);
            downloaded += read;

            if (totalBytes is > 0)
            {
                var pct = 10.0 + (82.0 * Math.Clamp(downloaded / (double)totalBytes.Value, 0.0, 1.0));
                if (pct - lastReportedPct >= 1.0)
                {
                    lastReportedPct = pct;
                    host.ReportProgress(pct, $"Downloading BoyfriendTV video ({downloaded / 1048576.0:F1} MB)...");
                }
            }
        }
    }

    internal static List<HlsVariant> ParseHlsVariants(string masterPlaylist, string baseUrl)
    {
        var variants = new List<HlsVariant>();
        if (string.IsNullOrWhiteSpace(masterPlaylist) || !Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri))
            return variants;

        var lines = masterPlaylist.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (!line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.OrdinalIgnoreCase))
                continue;

            int? height = null;
            var resMatch = HlsResolutionRegex.Match(line);
            if (resMatch.Success && int.TryParse(resMatch.Groups["h"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedH))
                height = parsedH;

            long? bandwidth = null;
            var bwMatch = HlsBandwidthRegex.Match(line);
            if (bwMatch.Success && long.TryParse(bwMatch.Groups["bw"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedBw))
                bandwidth = parsedBw;

            var nameMatch = HlsNameRegex.Match(line);
            var name = nameMatch.Success ? nameMatch.Groups["name"].Value : null;

            string? uriLine = null;
            for (var j = i + 1; j < lines.Length; j++)
            {
                if (lines[j].StartsWith('#'))
                    continue;
                uriLine = lines[j];
                i = j;
                break;
            }

            if (!string.IsNullOrWhiteSpace(uriLine) && Uri.TryCreate(baseUri, uriLine, out var resolved))
                variants.Add(new HlsVariant(resolved.AbsoluteUri, height, bandwidth, name));
        }

        return variants;
    }

    internal static HlsVariant? SelectHlsVariant(IReadOnlyList<HlsVariant> variants, string? requestedQualityId, int? maxHeight)
    {
        if (variants.Count == 0)
            return null;

        if (!string.IsNullOrWhiteSpace(requestedQualityId))
        {
            var requestedHeight = TryParseHeight(requestedQualityId);
            var exact = variants
                .Where(v => (!string.IsNullOrWhiteSpace(v.Name) && string.Equals(v.Name, requestedQualityId, StringComparison.OrdinalIgnoreCase))
                    || (requestedHeight != null && v.Height == requestedHeight))
                .OrderByDescending(v => v.Bandwidth ?? 0)
                .FirstOrDefault();
            if (exact != null)
                return exact;
        }

        var candidates = variants.AsEnumerable();
        if (maxHeight is > 0)
        {
            var withinLimit = candidates.Where(v => v.Height == null || v.Height <= maxHeight.Value).ToList();
            if (withinLimit.Count > 0)
                candidates = withinLimit;
        }

        return candidates
            .OrderByDescending(v => v.Height ?? 0)
            .ThenByDescending(v => v.Bandwidth ?? 0)
            .FirstOrDefault();
    }

    internal static ParsedHlsMediaPlaylist ParseHlsMediaPlaylist(string mediaPlaylist, string baseUrl)
    {
        var segments = new List<string>();
        double totalDuration = 0;
        var hasDuration = false;
        var requiresFfmpeg = false;

        if (string.IsNullOrWhiteSpace(mediaPlaylist) || !Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri))
            return new ParsedHlsMediaPlaylist(segments, null, false);

        var lines = mediaPlaylist.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var line in lines)
        {
            if (line.StartsWith('#'))
            {
                if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
                {
                    var durPart = line["#EXTINF:".Length..];
                    var commaIdx = durPart.IndexOf(',');
                    if (commaIdx >= 0)
                        durPart = durPart[..commaIdx];
                    if (double.TryParse(durPart.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var dur) && dur > 0)
                    {
                        totalDuration += dur;
                        hasDuration = true;
                    }
                }
                else if (line.StartsWith("#EXT-X-KEY:", StringComparison.OrdinalIgnoreCase)
                    && !line.Contains("METHOD=NONE", StringComparison.OrdinalIgnoreCase))
                {
                    requiresFfmpeg = true;
                }
                else if (line.StartsWith("#EXT-X-MAP:", StringComparison.OrdinalIgnoreCase)
                    || line.StartsWith("#EXT-X-BYTERANGE:", StringComparison.OrdinalIgnoreCase))
                {
                    requiresFfmpeg = true;
                }

                continue;
            }

            if (Uri.TryCreate(baseUri, line, out var resolved))
                segments.Add(resolved.AbsoluteUri);
        }

        return new ParsedHlsMediaPlaylist(segments, hasDuration ? totalDuration : null, requiresFfmpeg);
    }

    private async Task<string> DownloadHlsSegmentsConcurrentAsync(
        HttpClient client,
        IReadOnlyList<string> segmentUrls,
        string destinationTsPath,
        IReadOnlyDictionary<string, string> requestHeaders,
        IDownloaderHost host,
        CancellationToken ct)
    {
        if (File.Exists(destinationTsPath))
            File.Delete(destinationTsPath);

        host.ReportProgress(10.0, $"Downloading {segmentUrls.Count} BoyfriendTV HLS segments...");

        var total = segmentUrls.Count;
        var concurrency = Math.Min(MaxConcurrentHlsSegments, total);
        var maxWindow = concurrency * 2;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = linkedCts.Token;

        using var downloadSlots = new SemaphoreSlim(concurrency, concurrency);
        using var windowSlots = new SemaphoreSlim(maxWindow, maxWindow);
        using var segmentReady = new SemaphoreSlim(0, maxWindow);

        var completedLock = new object();
        var completed = new Dictionary<int, byte[]>(maxWindow);
        Exception? workerError = null;

        await using var output = new FileStream(destinationTsPath, FileMode.Create, FileAccess.Write, FileShare.None, 131072, useAsync: true);

        var writerTask = Task.Run(async () =>
        {
            var nextIndex = 0;
            while (nextIndex < total)
            {
                await segmentReady.WaitAsync(token);

                while (true)
                {
                    byte[]? data = null;
                    lock (completedLock)
                    {
                        if (completed.Remove(nextIndex, out var found))
                            data = found;
                    }

                    if (data == null)
                        break;

                    await output.WriteAsync(data, token);
                    nextIndex++;
                    windowSlots.Release();

                    var pct = 10.0 + (82.0 * nextIndex / total);
                    host.ReportProgress(pct, $"Downloaded HLS segment {nextIndex}/{total}");
                }
            }
        }, token);

        var activeTasks = new List<Task>(maxWindow);
        try
        {
            for (var i = 0; i < total; i++)
            {
                await windowSlots.WaitAsync(token);
                var segIndex = i;
                var segUrl = segmentUrls[segIndex];

                var segTask = Task.Run(async () =>
                {
                    try
                    {
                        await downloadSlots.WaitAsync(token);
                        byte[] bytes;
                        try
                        {
                            bytes = await DownloadHlsSegmentWithRetryAsync(client, segUrl, requestHeaders, token);
                        }
                        finally
                        {
                            downloadSlots.Release();
                        }

                        lock (completedLock)
                        {
                            completed[segIndex] = bytes;
                        }
                        segmentReady.Release();
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                    {
                        lock (completedLock)
                        {
                            workerError ??= ex;
                        }
                        await linkedCts.CancelAsync();
                        throw;
                    }
                }, token);

                activeTasks.Add(segTask);
                if (activeTasks.Count >= maxWindow)
                    activeTasks.RemoveAll(t => t.IsCompletedSuccessfully);
            }

            await Task.WhenAll(activeTasks);
            await writerTask;
        }
        catch
        {
            await linkedCts.CancelAsync();
            try { await Task.WhenAll(activeTasks); } catch { /* surface primary exception */ }
            try { await writerTask; } catch { /* surface primary exception */ }

            if (workerError != null && !ct.IsCancellationRequested)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(workerError).Throw();
            throw;
        }

        return destinationTsPath;
    }

    private static async Task<byte[]> DownloadHlsSegmentWithRetryAsync(
        HttpClient client,
        string segmentUrl,
        IReadOnlyDictionary<string, string> requestHeaders,
        CancellationToken ct)
    {
        Exception? lastError = null;
        for (var attempt = 1; attempt <= 4; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (attempt > 1)
            {
                var delayMs = (250 * (1 << (attempt - 1))) + Random.Shared.Next(50, 200);
                await Task.Delay(delayMs, ct);
            }

            try
            {
                using var req = CreateCdnRequest(segmentUrl, requestHeaders);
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
            }
        }

        throw new InvalidOperationException($"Failed to download BoyfriendTV HLS segment {segmentUrl}: {lastError?.Message}", lastError);
    }

    private Dictionary<string, string> BuildCdnHeaders(string pageUrl, IReadOnlyDictionary<string, string> headers)
    {
        var userAgent = BoyfriendtvAuthHelper.GetConfiguredUserAgent(
            _configuration,
            SafeExtensionId,
            SafeExtensionName,
            headers.TryGetValue("User-Agent", out var pushedUa) && !string.IsNullOrWhiteSpace(pushedUa)
                ? pushedUa
                : DownloaderUtilities.DefaultUserAgent);

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["User-Agent"] = userAgent,
            ["Origin"] = BoyfriendtvAuthHelper.GetOrigin(pageUrl),
            ["Referer"] = pageUrl
        };

        foreach (var (k, v) in headers)
        {
            if (!result.ContainsKey(k))
                result[k] = v;
        }

        return result;
    }

    private static HttpRequestMessage CreateCdnRequest(string url, IReadOnlyDictionary<string, string> headers)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        foreach (var (k, v) in headers)
            req.Headers.TryAddWithoutValidation(k, v);
        return req;
    }

    private static async Task<(string Text, string FinalUrl)> FetchCdnTextAsync(
        HttpClient client,
        string url,
        IReadOnlyDictionary<string, string> headers,
        CancellationToken ct)
    {
        using var req = CreateCdnRequest(url, headers);
        using var resp = await client.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        var finalUrl = resp.RequestMessage?.RequestUri is { IsAbsoluteUri: true } uri
            ? uri.AbsoluteUri
            : url;
        var text = await resp.Content.ReadAsStringAsync(ct);
        return (text, finalUrl);
    }

    private async Task<string> DownloadHlsWithFfmpegAsync(
        string hlsUrl,
        string outputMp4Path,
        string pageUrl,
        double? totalDurationSeconds,
        IReadOnlyDictionary<string, string> headers,
        IDownloaderHost host,
        CancellationToken ct)
    {
        var ffmpegBinary = ResolveFfmpegPath(_configuration);
        if (!IsFfmpegAvailable(ffmpegBinary))
        {
            throw new InvalidOperationException(
                $"FFmpeg is required to download BoyfriendTV HLS streams, but '{ffmpegBinary}' could not be run. " +
                "Set Cove's FFmpeg path (Settings), set the extension's ffmpegPath setting, or add FFmpeg to PATH.");
        }

        if (File.Exists(outputMp4Path))
            File.Delete(outputMp4Path);

        host.ReportProgress(12.0, "Streaming and remuxing BoyfriendTV HLS via FFmpeg...");

        var cdnHeaders = BuildCdnHeaders(pageUrl, headers);
        var headerSb = new StringBuilder();
        foreach (var (k, v) in cdnHeaders)
            headerSb.Append($"{k}: {v}\r\n");

        var psi = new ProcessStartInfo
        {
            FileName = ffmpegBinary,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = false
        };

        psi.ArgumentList.Add("-nostdin");
        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add("-loglevel");
        psi.ArgumentList.Add("warning");
        psi.ArgumentList.Add("-stats");
        psi.ArgumentList.Add("-headers");
        psi.ArgumentList.Add(headerSb.ToString());
        psi.ArgumentList.Add("-http_persistent");
        psi.ArgumentList.Add("1");
        psi.ArgumentList.Add("-multiple_requests");
        psi.ArgumentList.Add("1");
        psi.ArgumentList.Add("-reconnect");
        psi.ArgumentList.Add("1");
        psi.ArgumentList.Add("-reconnect_at_eof");
        psi.ArgumentList.Add("1");
        psi.ArgumentList.Add("-reconnect_streamed");
        psi.ArgumentList.Add("1");
        psi.ArgumentList.Add("-reconnect_delay_max");
        psi.ArgumentList.Add("5");
        psi.ArgumentList.Add("-analyzeduration");
        psi.ArgumentList.Add("5000000");
        psi.ArgumentList.Add("-probesize");
        psi.ArgumentList.Add("5000000");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(hlsUrl);
        psi.ArgumentList.Add("-map");
        psi.ArgumentList.Add("0:v:0");
        psi.ArgumentList.Add("-map");
        psi.ArgumentList.Add("0:a:0?");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("copy");
        psi.ArgumentList.Add("-bsf:a");
        psi.ArgumentList.Add("aac_adtstoasc");
        psi.ArgumentList.Add("-movflags");
        psi.ArgumentList.Add("+faststart");
        psi.ArgumentList.Add(outputMp4Path);

        using var process = new Process { StartInfo = psi };
        if (!process.Start())
            throw new InvalidOperationException($"Failed to start FFmpeg process ({ffmpegBinary}) for HLS download.");

        var lastStderrLines = new Queue<string>(8);
        var readErrorTask = Task.Run(async () =>
        {
            while (!process.HasExited && !ct.IsCancellationRequested)
            {
                var line = await process.StandardError.ReadLineAsync(ct);
                if (line == null) break;

                if (lastStderrLines.Count >= 8)
                    lastStderrLines.Dequeue();
                lastStderrLines.Enqueue(line);

                var timeMatch = FfmpegTimeRegex.Match(line);
                if (timeMatch.Success)
                {
                    var h = double.Parse(timeMatch.Groups["hours"].Value, CultureInfo.InvariantCulture);
                    var m = double.Parse(timeMatch.Groups["mins"].Value, CultureInfo.InvariantCulture);
                    var s = double.Parse(timeMatch.Groups["secs"].Value, CultureInfo.InvariantCulture);
                    var currentSecs = (h * 3600) + (m * 60) + s;

                    if (totalDurationSeconds is > 0)
                    {
                        var fraction = Math.Clamp(currentSecs / totalDurationSeconds.Value, 0.0, 1.0);
                        host.ReportProgress(12.0 + (80.0 * fraction), $"Remuxing BoyfriendTV HLS ({currentSecs:F0}s / {totalDurationSeconds.Value:F0}s)...");
                    }
                    else
                    {
                        host.ReportProgress(50.0, $"Remuxing BoyfriendTV HLS ({currentSecs:F0}s processed)...");
                    }
                }
            }
        }, ct);

        try
        {
            await process.WaitForExitAsync(ct);
            await readErrorTask;
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch { /* best effort cleanup */ }
            throw;
        }

        if (process.ExitCode != 0 || !File.Exists(outputMp4Path) || new FileInfo(outputMp4Path).Length == 0)
        {
            var tail = string.Join(" | ", lastStderrLines);
            throw new InvalidOperationException(
                $"FFmpeg failed to remux BoyfriendTV HLS stream (exit code {process.ExitCode}): {tail}");
        }

        return outputMp4Path;
    }

    internal static string ResolveFfmpegPath(IConfiguration? configuration)
        => KariDownloads.Shared.FfmpegLocator.Resolve(configuration, "karinauts.downloaders.boyfriendtv");

    private static bool IsFfmpegAvailable(string ffmpegBinary)
    {
        if (FfmpegAvailabilityCache.TryGetValue(ffmpegBinary, out var cached) && cached)
            return true;

        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = ffmpegBinary,
                Arguments = "-version",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (proc == null) return false;
            proc.WaitForExit(3000);
            var available = proc.ExitCode == 0;
            if (available)
                FfmpegAvailabilityCache[ffmpegBinary] = true;
            return available;
        }
        catch
        {
            return false;
        }
    }

    private string SafeExtensionId => TryGetManifestValue(() => Id, PrimaryDownloaderId);
    private string SafeExtensionName => TryGetManifestValue(() => Name, nameof(BoyfriendtvDownloaderExtension));

    private static string TryGetManifestValue(Func<string> getter, string fallback)
    {
        try { return getter(); }
        catch (InvalidOperationException) { return fallback; }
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
        string Format,
        int? Height,
        bool IsDefault);

    internal sealed record HlsVariant(
        string Url,
        int? Height,
        long? Bandwidth,
        string? Name);

    internal sealed record ParsedHlsMediaPlaylist(
        List<string> SegmentUrls,
        double? TotalDurationSeconds,
        bool RequiresFfmpegDemux);

    internal sealed record ResolvedMediaPage(
        string PageUrl,
        string Title,
        string? Description,
        string? Date,
        string? ImageUrl,
        List<string> PerformerNames,
        List<string> TagNames,
        List<MediaStream> Streams);
}
