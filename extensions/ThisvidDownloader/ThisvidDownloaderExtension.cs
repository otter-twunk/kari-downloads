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
using Microsoft.Extensions.Logging;

namespace ThisvidDownloader;

public sealed class ThisvidDownloaderExtension : CoveExtensionBase, IDownloaderProvider
{
    public const string PrimaryDownloaderId = "karinauts.downloaders.thisvid.video";
    public const string DefaultStudioName = "ThisVid";
    private const int ParallelMaxConcurrency = 4;
    private const long ParallelChunkSizeBytes = 1024 * 1024;
    private static readonly TimeSpan ParallelIdleReadTimeout = TimeSpan.FromSeconds(18);
    private static readonly string[] SupportedDomains = ["thisvid.com"];

    private static readonly Regex VideoPathRegex = new(
        @"^/(?:videos|embed|playlist/\d+/video)/",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PlaylistVideoRegex = new(
        @"^/playlist/\d+/video/(?<slug>[^/?#]+)/?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex VideoIdRegex = new(
        @"/(?:videos|embed)/(?<id>\d+)|(?:data-video-id=[""'](?<id>\d+)[""']|video(?:Id|_id):\s*['""]?(?<id>\d+))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex LicenseCodeRegex = new(
        @"(?is)\blicense_code\s*:\s*['""](?<code>[^'""]+)['""]",
        RegexOptions.Compiled);

    private static readonly Regex TitleSuffixRegex = new(
        @"\s*-\s*ThisVid(?:\.com)?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DescriptionParagraphRegex = new(
        @"<ul[^>]*class=[""'][^""']*\bdescription\b[^""']*[""'][^>]*>.*?<li>\s*<p>(?<desc>.*?)</p>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex AddedDateRegex = new(
        @"<span>\s*Added:\s*</span>\s*(?<date>\d{1,2}\s+[A-Za-z]+\s+\d{4})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CategoriesBlockRegex = new(
        @"<li>\s*<span>\s*Categories:\s*</span>(?<content>.*?)</li>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex TagsBlockRegex = new(
        @"<li>\s*<span>\s*Tags:\s*</span>(?<content>.*?)</li>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex AnchorRegex = new(
        @"<a\b[^>]*>(?<text>[^<]+)</a>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex FlashvarsPostfixRegex = new(
        @"(?is)postfix\s*:\s*['""](?<postfix>[^'""]+)['""]",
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
        @"(?is)https?://[^'""<>\s]+/get_file/\d+/[a-f0-9]+/\d+/\d+/\d+\.mp4[^\s'""]*",
        RegexOptions.Compiled);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (ResolvedMediaPage Page, DateTime Expiry)> _pageCache =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly Func<string, IReadOnlyList<string>, string, CancellationToken, Task<(int ExitCode, string Stdout, string Stderr)>>? _ytDlpRunner;
    private IServiceProvider? _services;
    private IConfiguration? _configuration;

    [ActivatorUtilitiesConstructor]
    public ThisvidDownloaderExtension() { }

    public ThisvidDownloaderExtension(
        Func<string, IReadOnlyList<string>, string, CancellationToken, Task<(int ExitCode, string Stdout, string Stderr)>> ytDlpRunner)
    {
        _ytDlpRunner = ytDlpRunner;
    }

    private static readonly DownloaderDescriptor PrimaryDescriptor = new(
        PrimaryDownloaderId,
        "ThisVid Downloader",
        DownloaderEntity.Video,
        ["https://thisvid.com/*", "https://*.thisvid.com/*"],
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

        var normalizedUrl = NormalizeVideoUrl(url);
        return Task.FromResult<DownloaderUrlMatch?>(new DownloaderUrlMatch(
            PrimaryDescriptor.Id,
            normalizedUrl,
            QualityOptions: null,
            Label: DownloaderUtilities.DeriveTitleFromUrl(normalizedUrl, "ThisVid Downloader"),
            SourceUrl: string.Equals(url, normalizedUrl, StringComparison.OrdinalIgnoreCase) ? null : url));
    }

    public async Task<DownloaderResult?> DownloadAsync(
        DownloaderRequest request,
        IDownloaderHost host,
        CancellationToken ct)
    {
        if (!string.Equals(request.DownloaderId, PrimaryDescriptor.Id, StringComparison.OrdinalIgnoreCase))
            return null;

        if (!IsSupportedUrl(request.Url))
            throw new InvalidOperationException($"Unsupported URL for ThisVid Downloader: {request.Url}");

        var targetUrl = NormalizeVideoUrl(request.Url);

        host.ReportProgress(5.0, "Inspecting ThisVid media page...");
        var pageInfo = await InspectPageAsync(targetUrl, host, ct);

        var orderedStreams = OrderStreamsForSelection(pageInfo.Streams, request.QualityId, request.MaxHeight);
        if (orderedStreams.Count == 0)
            throw new InvalidOperationException($"Could not locate a suitable video stream for {targetUrl}");

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Referer"] = pageInfo.PageUrl
        };

        var logger = host.CreateLogger("ThisvidDownloader");
        var legacyCookie = GetLegacyConfiguredCookieOnly(targetUrl);
        string? localPath = null;
        string? originalFileName = null;
        Exception? lastStreamError = null;

        for (var i = 0; i < orderedStreams.Count; i++)
        {
            var candidate = orderedStreams[i];
            var extension = DownloaderUtilities.EnsureExtensionFromUrl(candidate.VideoUrl, ".mp4");
            originalFileName = DownloaderUtilities.SanitizeFileName(pageInfo.Title) + extension;
            var localFileName = "downloaded" + extension;

            RequestSessionContext? legacySession = null;
            if (!string.IsNullOrWhiteSpace(legacyCookie) &&
                DownloaderUtilities.IsAnyHost(candidate.VideoUrl, SupportedDomains) &&
                Uri.TryCreate(candidate.VideoUrl, UriKind.Absolute, out var candidateUri))
            {
                var vaultMediaSession = await KariDownloadsBridge.GetSessionHeadersForUriAsync(candidateUri, AccessOperation.Media, ct);
                if (vaultMediaSession == null)
                    legacySession = new RequestSessionContext("thisvid.com", "legacy", 0, legacyCookie, null, "legacy-exact-origin");
            }

            logger.LogInformation("ThisVid downloading stream {Index}/{Total} ({Quality}) for {Url}",
                i + 1, orderedStreams.Count, candidate.QualityId, targetUrl);

            host.ReportProgress(15.0, orderedStreams.Count > 1 && i > 0
                ? $"Retrying alternate ThisVid stream ({candidate.QualityId})..."
                : "Downloading video stream...");

            try
            {
                localPath = await DownloaderUtilities.DownloadToTempFileParallelAsync(
                    CreateHttpClient(host),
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
                    sessionOverride: legacySession);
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

        if (string.IsNullOrWhiteSpace(localPath) || string.IsNullOrWhiteSpace(originalFileName))
            throw lastStreamError ?? new InvalidOperationException($"Failed to download any video stream for {targetUrl}");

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
                Urls = [request.SourceUrl ?? targetUrl],
                StudioName = DefaultStudioName,
                PerformerNames = pageInfo.PerformerNames,
                TagNames = pageInfo.TagNames
            }), host, FfmpegLocator.Resolve(_configuration, "karinauts.downloaders.thisvid"), ct, requestUrl: targetUrl);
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

        var playlistMatch = PlaylistVideoRegex.Match(uri.AbsolutePath);
        if (playlistMatch.Success)
        {
            var slug = playlistMatch.Groups["slug"].Value;
            return $"https://thisvid.com/videos/{slug}/";
        }

        return url;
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
        var logger = host?.CreateLogger("ThisvidDownloader");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var targetUrl = NormalizeVideoUrl(url);
        var targetUri = new Uri(targetUrl);
        var revision = await KariDownloadsBridge.GetSiteRevisionAsync("thisvid.com", ct);
        var vaultSession = await KariDownloadsBridge.GetSessionHeadersForUriAsync(targetUri, AccessOperation.Page, ct);
        var legacyCookie = vaultSession == null ? GetLegacyConfiguredCookieOnly(targetUrl) : null;
        var sessionLabel = vaultSession != null ? "vault" : (!string.IsNullOrWhiteSpace(legacyCookie) ? "legacy" : "anon");
        var cacheKey = $"{targetUrl}|{revision}|{sessionLabel}|{(vaultSession == null ? legacyCookie ?? string.Empty : string.Empty)}";
        if (_pageCache.TryGetValue(cacheKey, out var entry) && entry.Expiry > DateTime.UtcNow)
            return entry.Page;

        var legacySession = vaultSession == null && !string.IsNullOrWhiteSpace(legacyCookie)
            ? new RequestSessionContext("thisvid.com", "legacy", 0, legacyCookie, null, "legacy-exact-origin")
            : null;

        logger?.LogInformation("ThisVid InspectPageAsync start url={Url} sessionSource={SessionSource} revision={Revision}",
            targetUrl, sessionLabel, revision);

        var doc = await RequestExecutor.FetchDocumentAsync(
            CreateHttpClient(host),
            targetUri,
            AccessOperation.Page,
            ct,
            headers: null,
            parserVersion: "thisvid-v2",
            hasRealContent: html => html.Contains("/get_file/", StringComparison.OrdinalIgnoreCase)
                || html.Contains("flashvars", StringComparison.OrdinalIgnoreCase),
            sessionOverride: legacySession);

        logger?.LogInformation("ThisVid InspectPageAsync fetched url={Url} status={Status} bytes={Bytes} fromCache={FromCache} elapsedMs={ElapsedMs}",
            doc.FinalUri.AbsoluteUri, doc.StatusCode, doc.Body.Length, doc.FromCache, sw.ElapsedMilliseconds);

        ResolvedMediaPage parsed;
        try
        {
            parsed = ParsePage(doc.Body, doc.FinalUri.AbsoluteUri);
        }
        catch (SiteAccessException ex) when (ex.Failure.Kind == AccessKind.ExtractorChanged)
        {
            if (!EnableYtDlpFallback)
                throw;

            parsed = await ResolveWithYtDlpAsync(doc.FinalUri, doc.Session, ct);
        }

        logger?.LogInformation("ThisVid InspectPageAsync parsed title={Title} streams={StreamCount} elapsedMs={ElapsedMs}",
            parsed.Title, parsed.Streams.Count, sw.ElapsedMilliseconds);

        _pageCache[cacheKey] = (parsed, DateTime.UtcNow.AddMinutes(5));
        return parsed;
    }

    public static ResolvedMediaPage ParsePage(string html, string url)
    {
        var rawTitle = DownloaderUtilities.ExtractHtmlTitle(html)
            ?? DownloaderUtilities.ExtractMetaContent(html, "og:title")
            ?? DownloaderUtilities.ExtractFirstMatch(html, @"(?is)<h1[^>]*>(?<title>[^<]+)</h1>")
            ?? DownloaderUtilities.DeriveTitleFromUrl(url, "ThisVid Video");

        var cleanTitle = TitleSuffixRegex.Replace(rawTitle, string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(cleanTitle))
            cleanTitle = DownloaderUtilities.DeriveTitleFromUrl(url, "ThisVid Video");

        string? details = null;
        var descMatch = DescriptionParagraphRegex.Match(html);
        if (descMatch.Success)
        {
            var rawParagraph = descMatch.Groups["desc"].Value;
            var cleanedDesc = ScraperUtilities.CleanText(Regex.Replace(rawParagraph, "<[^>]+>", " "));
            if (!string.IsNullOrWhiteSpace(cleanedDesc))
                details = cleanedDesc;
        }

        if (string.IsNullOrWhiteSpace(details))
        {
            details = DownloaderUtilities.ExtractMetaContent(html, "og:description")
                ?? DownloaderUtilities.ExtractMetaContent(html, "description");
        }

        string? date = null;
        var dateMatch = AddedDateRegex.Match(html);
        if (dateMatch.Success)
        {
            var rawDate = dateMatch.Groups["date"].Value;
            date = ScraperUtilities.NormalizeIsoDate(rawDate);
        }

        var streams = ExtractMediaStreams(html, url);
        if (streams.Count == 0)
        {
            var host = Uri.TryCreate(url, UriKind.Absolute, out var parsedUri) ? parsedUri.IdnHost : "thisvid.com";
            if (html.Contains("Age verification required", StringComparison.OrdinalIgnoreCase)
                || html.Contains("/age-verification/", StringComparison.OrdinalIgnoreCase)
                || html.Contains("agegate", StringComparison.OrdinalIgnoreCase))
            {
                throw AccessWire.ToCompatibleException(
                    new AccessFailure("thisvid.com", host, AccessKind.AgeVerificationRequired, "AGE_VERIFICATION_REQUIRED"),
                    $"ThisVid displayed an age-verification gate for {url}. " +
                    "Please configure your ThisVid cookie/session in Cove Settings (or extension settings) to bypass the age gate.");
            }

            throw AccessWire.ToCompatibleException(
                new AccessFailure("thisvid.com", host, AccessKind.ExtractorChanged, "EXTRACTOR_CHANGED"),
                $"Could not locate a direct media stream on {url} (EXTRACTOR_CHANGED).");
        }

        var posterUrl = DownloaderUtilities.ExtractMetaContent(html, "og:image")
            ?? VideoPosterRegex.Match(html).Groups["url"].Value;
        if (string.IsNullOrWhiteSpace(posterUrl))
            posterUrl = null;
        else if (Uri.TryCreate(new Uri(url), posterUrl, out var fullPoster))
            posterUrl = fullPoster.ToString();

        var videoIdMatch = VideoIdRegex.Match(html);
        var videoId = videoIdMatch.Success ? videoIdMatch.Groups["id"].Value : null;
        if (string.IsNullOrWhiteSpace(videoId) && VideoIdRegex.Match(url) is { Success: true } urlId)
            videoId = urlId.Groups["id"].Value;

        var tags = new List<string>();

        void ExtractAnchorsFromBlock(Regex blockRegex)
        {
            var match = blockRegex.Match(html);
            if (!match.Success)
                return;

            foreach (Match anchor in AnchorRegex.Matches(match.Groups["content"].Value))
            {
                var text = ScraperUtilities.CleanText(anchor.Groups["text"].Value);
                if (!string.IsNullOrWhiteSpace(text))
                    tags.Add(text);
            }
        }

        ExtractAnchorsFromBlock(CategoriesBlockRegex);
        ExtractAnchorsFromBlock(TagsBlockRegex);

        var deduplicatedTags = ScraperUtilities.DeduplicateStrings(tags);
        var performers = new List<string>();
        foreach (Match match in Regex.Matches(html, @"(?is)href=['""](?:https?://(?:www\.)?thisvid\.com)?/models/[^/'""]+/?['""][^>]*>(?<name>[^<]+)</a>"))
        {
            var name = ScraperUtilities.CleanText(match.Groups["name"].Value);
            if (!string.IsNullOrWhiteSpace(name))
                performers.Add(name);
        }

        return new ResolvedMediaPage(
            url,
            cleanTitle,
            streams,
            details,
            date,
            posterUrl,
            videoId,
            deduplicatedTags,
            ScraperUtilities.DeduplicateStrings(performers));
    }

    public static List<MediaStream> ExtractMediaStreams(string html, string pageUrl)
    {
        var streams = new List<MediaStream>();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Flashvars configuration extraction (standard KVS format, including function/0/ obfuscated URLs)
        var postfix = string.Empty;
        var postfixMatch = FlashvarsPostfixRegex.Match(html);
        if (postfixMatch.Success)
            postfix = postfixMatch.Groups["postfix"].Value.Trim();

        var licenseCodeMatch = LicenseCodeRegex.Match(html);
        var licenseCode = licenseCodeMatch.Success ? licenseCodeMatch.Groups["code"].Value.Trim() : null;

        var qualityKeys = new[]
        {
            ("video_alt_url4", "video_alt_url4_text"),
            ("video_alt_url3", "video_alt_url3_text"),
            ("video_alt_url2", "video_alt_url2_text"),
            ("video_alt_url", "video_alt_url_text"),
            ("video_url", "video_url_text")
        };

        foreach (var (urlKey, textKey) in qualityKeys)
        {
            var urlMatch = Regex.Match(html, $@"(?is)\b{urlKey}\s*:\s*['""](?<url>[^'""]+)['""]");
            if (urlMatch.Success)
            {
                var rawUrl = urlMatch.Groups["url"].Value.Trim();
                if (!string.IsNullOrWhiteSpace(rawUrl))
                {
                    if (rawUrl.StartsWith("function/0/", StringComparison.OrdinalIgnoreCase))
                    {
                        var decoded = TryDecodeKvsUrl(rawUrl, licenseCode);
                        if (string.IsNullOrWhiteSpace(decoded))
                            continue;
                        rawUrl = decoded;
                    }

                    if (!string.IsNullOrWhiteSpace(postfix) && !rawUrl.EndsWith(postfix, StringComparison.OrdinalIgnoreCase) && !rawUrl.Contains(".mp4", StringComparison.OrdinalIgnoreCase))
                    {
                        rawUrl = rawUrl.EndsWith('/') ? rawUrl.TrimEnd('/') + postfix : rawUrl + postfix;
                    }

                    var resolved = ResolveUrl(rawUrl, pageUrl);
                    if (!string.IsNullOrWhiteSpace(resolved) && seenUrls.Add(resolved))
                    {
                        var textMatch = Regex.Match(html, $@"(?is)\b{textKey}\s*:\s*['""](?<text>[^'""]+)['""]");
                        var label = textMatch.Success ? textMatch.Groups["text"].Value.Trim() : null;
                        var height = ParseHeight(label);
                        var qualityId = label ?? (height != null ? $"{height}p" : urlKey);
                        streams.Add(new MediaStream(resolved, qualityId, height, streams.Count == 0));
                    }
                }
            }
        }

        // 2. HTML5 <source> tag
        var sourceMatch = VideoSourceRegex.Match(html);
        if (sourceMatch.Success)
        {
            var raw = sourceMatch.Groups["url"].Value.Trim();
            var resolved = ResolveUrl(raw, pageUrl);
            if (!string.IsNullOrWhiteSpace(resolved) && seenUrls.Add(resolved))
            {
                streams.Add(new MediaStream(resolved, "default", null, streams.Count == 0));
            }
        }

        // 3. HTML5 <video src="..."> tag
        var videoSrcMatch = VideoTagSrcRegex.Match(html);
        if (videoSrcMatch.Success)
        {
            var raw = videoSrcMatch.Groups["url"].Value.Trim();
            var resolved = ResolveUrl(raw, pageUrl);
            if (!string.IsNullOrWhiteSpace(resolved) && seenUrls.Add(resolved))
            {
                streams.Add(new MediaStream(resolved, "default", null, streams.Count == 0));
            }
        }

        // 4. Direct /get_file/ URL matching (only when flashvars/HTML5 sources did not yield streams,
        // and never matching obfuscated function/0/ URLs)
        if (streams.Count == 0)
        {
            foreach (Match getFileMatch in GetFileUrlRegex.Matches(html))
            {
                var startIdx = getFileMatch.Index;
                if (startIdx >= 11 &&
                    html.AsSpan(startIdx - 11, 11).Equals("function/0/", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var raw = getFileMatch.Value.Trim();
                var resolved = ResolveUrl(raw, pageUrl);
                if (!string.IsNullOrWhiteSpace(resolved) && seenUrls.Add(resolved))
                {
                    streams.Add(new MediaStream(resolved, "default", null, streams.Count == 0));
                    break;
                }
            }
        }

        // 5. OpenGraph video meta
        var ogVideo = DownloaderUtilities.ExtractMetaContent(html, "og:video:secure_url")
            ?? DownloaderUtilities.ExtractMetaContent(html, "og:video:url")
            ?? DownloaderUtilities.ExtractMetaContent(html, "og:video");

        if (!string.IsNullOrWhiteSpace(ogVideo))
        {
            var resolved = ResolveUrl(ogVideo, pageUrl);
            if (!string.IsNullOrWhiteSpace(resolved) && seenUrls.Add(resolved))
            {
                streams.Add(new MediaStream(resolved, "default", null, streams.Count == 0));
            }
        }

        // 6. Generic mp4 stream URL pattern
        if (streams.Count == 0)
        {
            var rawMatch = Regex.Match(html, @"(?is)(https?://[^'""<>\s]+\.(?:mp4|m4v)(?:[/?][^'""<>\s]*)?)");
            if (rawMatch.Success)
            {
                var resolved = ResolveUrl(rawMatch.Value, pageUrl);
                if (!string.IsNullOrWhiteSpace(resolved) && seenUrls.Add(resolved))
                {
                    streams.Add(new MediaStream(resolved, "default", null, true));
                }
            }
        }

        return streams;
    }

    internal static string? TryDecodeKvsUrl(string videoUrl, string? licenseCode)
    {
        const string prefix = "function/0/";
        if (!videoUrl.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return videoUrl;

        var stripped = videoUrl[prefix.Length..].Trim();
        if (string.IsNullOrWhiteSpace(licenseCode))
            return null;

        if (!Uri.TryCreate(stripped, UriKind.Absolute, out var uri))
            return null;

        var token = BuildKvsLicenseToken(licenseCode);
        if (token == null || token.Length < 32)
            return null;

        var parts = uri.AbsolutePath.Split('/');
        const int hashLength = 32;
        if (parts.Length <= 3 || parts[3].Length < hashLength)
            return null;

        var hash = parts[3][..hashLength];
        var indices = Enumerable.Range(0, hashLength).ToArray();
        var accum = 0;
        for (var src = hashLength - 1; src >= 0; src--)
        {
            accum += token[src];
            var dest = (src + accum) % hashLength;
            (indices[src], indices[dest]) = (indices[dest], indices[src]);
        }

        var decodedHash = new char[hashLength];
        for (var i = 0; i < hashLength; i++)
            decodedHash[i] = hash[indices[i]];

        parts[3] = new string(decodedHash) + parts[3][hashLength..];
        var builder = new UriBuilder(uri)
        {
            Path = string.Join('/', parts)
        };
        if ((builder.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) && builder.Port == 443) ||
            (builder.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) && builder.Port == 80))
        {
            builder.Port = -1;
        }
        return builder.Uri.AbsoluteUri;
    }

    private static int[]? BuildKvsLicenseToken(string licenseCode)
    {
        var digitsOnly = licenseCode.Replace("$", string.Empty, StringComparison.Ordinal).Trim();
        if (digitsOnly.Length < 8 || digitsOnly.Any(c => c is < '0' or > '9'))
            return null;

        var licenseValues = new int[digitsOnly.Length];
        for (var i = 0; i < digitsOnly.Length; i++)
            licenseValues[i] = digitsOnly[i] - '0';

        var modLicense = digitsOnly.Replace('0', '1');
        var center = modLicense.Length / 2;
        if (!long.TryParse(modLicense[..(center + 1)], NumberStyles.Integer, CultureInfo.InvariantCulture, out var frontHalf) ||
            !long.TryParse(modLicense[center..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var backHalf))
        {
            return null;
        }

        var diffStr = (4L * Math.Abs(frontHalf - backHalf)).ToString(CultureInfo.InvariantCulture);
        if (diffStr.Length > center + 1)
            diffStr = diffStr[..(center + 1)];

        var result = new List<int>(diffStr.Length * 4);
        for (var index = 0; index < diffStr.Length; index++)
        {
            var current = diffStr[index] - '0';
            for (var offset = 0; offset < 4; offset++)
            {
                if (index + offset >= licenseValues.Length)
                    return null;
                result.Add((licenseValues[index + offset] + current) % 10);
            }
        }

        return result.ToArray();
    }

    internal static List<MediaStream> OrderStreamsForSelection(IReadOnlyList<MediaStream> streams, string? qualityId, int? maxHeight)
    {
        if (streams.Count == 0)
            return [];

        var preferred = SelectStream(streams, qualityId, maxHeight);
        var ordered = new List<MediaStream>(streams.Count);
        if (preferred != null)
            ordered.Add(preferred);

        foreach (var candidate in streams.OrderByDescending(s => s.Height ?? 0))
        {
            if (preferred != null && string.Equals(candidate.VideoUrl, preferred.VideoUrl, StringComparison.OrdinalIgnoreCase))
                continue;
            ordered.Add(candidate);
        }

        return ordered;
    }

    internal static MediaStream? SelectStream(IReadOnlyList<MediaStream> streams, string? qualityId, int? maxHeight)
    {
        if (streams.Count == 0)
            return null;

        if (!string.IsNullOrWhiteSpace(qualityId))
        {
            var exact = streams.FirstOrDefault(s => string.Equals(s.QualityId, qualityId, StringComparison.OrdinalIgnoreCase));
            if (exact != null)
                return exact;
        }

        if (maxHeight is > 0)
        {
            var matchingHeight = streams
                .Where(s => s.Height is > 0 && s.Height <= maxHeight.Value)
                .OrderByDescending(s => s.Height)
                .FirstOrDefault();

            if (matchingHeight != null)
                return matchingHeight;

            var fallback = streams.FirstOrDefault(s => s.Height == null);
            if (fallback != null)
                return fallback;
        }

        return streams
            .OrderByDescending(s => s.Height ?? 0)
            .FirstOrDefault();
    }

    private static int? ParseHeight(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var numMatch = Regex.Match(text, @"(\d{3,4})");
        if (numMatch.Success && int.TryParse(numMatch.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var h))
            return h;

        if (text.Contains("4k", StringComparison.OrdinalIgnoreCase))
            return 2160;
        if (text.Contains("1080", StringComparison.OrdinalIgnoreCase) || text.Contains("fhd", StringComparison.OrdinalIgnoreCase))
            return 1080;
        if (text.Contains("720", StringComparison.OrdinalIgnoreCase) || text.Contains("hd", StringComparison.OrdinalIgnoreCase))
            return 720;
        if (text.Contains("480", StringComparison.OrdinalIgnoreCase) || text.Contains("sd", StringComparison.OrdinalIgnoreCase))
            return 480;
        if (text.Contains("360", StringComparison.OrdinalIgnoreCase))
            return 360;
        if (text.Contains("240", StringComparison.OrdinalIgnoreCase))
            return 240;

        return null;
    }

    private static string? ResolveUrl(string candidate, string pageUrl)
    {
        if (string.IsNullOrWhiteSpace(candidate))
            return null;

        var clean = candidate.Trim().Replace(@"\/", "/");

        if (clean.StartsWith("//", StringComparison.Ordinal))
            return "https:" + clean;

        if (Uri.TryCreate(clean, UriKind.Absolute, out var absolute))
            return absolute.ToString();

        if (Uri.TryCreate(new Uri(pageUrl), clean, out var relative))
            return relative.ToString();

        return null;
    }

    private bool EnableYtDlpFallback
    {
        get
        {
            if (_configuration == null)
                return false;

            foreach (var key in new[]
                     {
                         "enableYtDlpFallback",
                         $"{SafeExtensionId}:enableYtDlpFallback",
                         $"Extensions:{SafeExtensionId}:enableYtDlpFallback",
                         "ThisvidDownloader:enableYtDlpFallback"
                     })
            {
                if (bool.TryParse(_configuration[key], out var enabled))
                    return enabled;
            }

            return false;
        }
    }

    private string SafeExtensionId => TryGetManifestValue(() => Id, "karinauts.downloaders.thisvid");

    private static string TryGetManifestValue(Func<string> getter, string fallback)
    {
        try { return getter(); }
        catch (InvalidOperationException) { return fallback; }
    }

    private string ResolveYtDlpExecutable()
    {
        foreach (var key in new[] { "ytDlpPath", $"{SafeExtensionId}:ytDlpPath", $"Extensions:{SafeExtensionId}:ytDlpPath" })
        {
            if (!string.IsNullOrWhiteSpace(_configuration?[key]))
                return _configuration![key]!.Trim();
        }

        var executable = OperatingSystem.IsWindows() ? "yt-dlp.exe" : "yt-dlp";
        var coveHome = Environment.GetEnvironmentVariable("COVE_HOME");
        if (!string.IsNullOrWhiteSpace(coveHome))
        {
            var root = Path.GetFullPath(coveHome);
            foreach (var candidate in new[]
                     {
                         Path.Combine(root, "tools", executable),
                         Path.Combine(root, "yt-dlp", executable)
                     })
            {
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        return executable;
    }

    private async Task<ResolvedMediaPage> ResolveWithYtDlpAsync(
        Uri pageUri,
        RequestSessionContext? session,
        CancellationToken ct)
    {
        var executable = ResolveYtDlpExecutable();
        var workDir = Path.Combine(Path.GetTempPath(), "thisvid-ytdlp-" + Guid.NewGuid().ToString("N"));
        PrivateCookieLease? lease = null;

        try
        {
            var netscapeCookies = await KariDownloadsBridge.GetSessionNetscapeForSiteAsync("thisvid.com", SupportedDomains, ct);
            if (!string.IsNullOrWhiteSpace(netscapeCookies))
                lease = await PrivateCookieLease.CreateAsync(null, netscapeCookies, ct);

            var args = YtDlpCommandBuilder.BuildResolveArgs(
                "thisvid.*",
                pageUri,
                lease?.FilePath,
                session?.UserAgent);

            int exitCode;
            string stdout;
            string stderr;
            try
            {
                if (_ytDlpRunner != null)
                {
                    (exitCode, stdout, stderr) = await _ytDlpRunner(executable, args, workDir, ct);
                }
                else
                {
                    var res = await SafeProcessRunner.RunAsync(executable, args, workDir, TimeSpan.FromMinutes(2), ct);
                    exitCode = res.ExitCode;
                    stdout = res.StandardOutput;
                    stderr = res.StandardError;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                throw AccessWire.ToCompatibleException(
                    new AccessFailure("thisvid.com", pageUri.IdnHost, AccessKind.ExtractorChanged, "EXTRACTOR_CHANGED"),
                    $"Could not locate a direct media stream on {pageUri.AbsoluteUri} (EXTRACTOR_CHANGED).");
            }

            if (exitCode != 0)
            {
                var classified = YtDlpCommandBuilder.ClassifyStderr("thisvid.com", pageUri.IdnHost, stderr);
                if (classified.Kind == AccessKind.RateLimited)
                {
                    await KariDownloadsBridge.ReportBarrierAsync(
                        pageUri.AbsoluteUri,
                        SiteBarrierKind.RateLimited,
                        AccessWire.FormatUserMessage(classified),
                        classified.RetryAt,
                        CancellationToken.None);
                }

                if (classified.Kind is AccessKind.RateLimited or AccessKind.LoginRequired or AccessKind.PermissionDenied
                    or AccessKind.AgeVerificationRequired or AccessKind.ContentUnavailable)
                {
                    throw AccessWire.ToCompatibleException(classified);
                }

                throw AccessWire.ToCompatibleException(
                    new AccessFailure("thisvid.com", pageUri.IdnHost, AccessKind.ExtractorChanged, "EXTRACTOR_CHANGED"),
                    $"Could not locate a direct media stream on {pageUri.AbsoluteUri} (EXTRACTOR_CHANGED).");
            }

            var parsed = ParseYtDlpJson(stdout, pageUri.AbsoluteUri);
            if (parsed == null || parsed.Streams.Count == 0)
            {
                throw AccessWire.ToCompatibleException(
                    new AccessFailure("thisvid.com", pageUri.IdnHost, AccessKind.ExtractorChanged, "EXTRACTOR_CHANGED"),
                    $"Could not locate a direct media stream on {pageUri.AbsoluteUri} (EXTRACTOR_CHANGED).");
            }

            return parsed;
        }
        finally
        {
            if (lease != null)
                await lease.DisposeAsync();
            try { if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true); } catch { }
        }
    }

    private static ResolvedMediaPage? ParseYtDlpJson(string json, string pageUrl)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Array)
            {
                var first = entries.EnumerateArray().FirstOrDefault(e => e.ValueKind == JsonValueKind.Object);
                if (first.ValueKind != JsonValueKind.Object)
                    return null;
                root = first;
            }

            if (root.ValueKind != JsonValueKind.Object)
                return null;

            var streams = new List<MediaStream>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void TryAddFormat(string? rawUrl, string? qualityId, int? height)
            {
                if (string.IsNullOrWhiteSpace(rawUrl) || !Uri.TryCreate(rawUrl, UriKind.Absolute, out var mediaUri))
                    return;
                try
                {
                    UrlPolicy.ValidateUri(mediaUri, allowedHosts: null, requireHttps: true);
                }
                catch
                {
                    return;
                }

                if (!seen.Add(mediaUri.AbsoluteUri))
                    return;

                var qid = !string.IsNullOrWhiteSpace(qualityId)
                    ? qualityId!
                    : (height is > 0 ? $"{height}p" : "default");
                streams.Add(new MediaStream(mediaUri.AbsoluteUri, qid, height, streams.Count == 0));
            }

            if (root.TryGetProperty("formats", out var formats) && formats.ValueKind == JsonValueKind.Array)
            {
                foreach (var fmt in formats.EnumerateArray())
                {
                    if (fmt.ValueKind != JsonValueKind.Object)
                        continue;
                    var ext = fmt.TryGetProperty("ext", out var extProp) && extProp.ValueKind == JsonValueKind.String ? extProp.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(ext) && !string.Equals(ext, "mp4", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var vcodec = fmt.TryGetProperty("vcodec", out var vcProp) && vcProp.ValueKind == JsonValueKind.String ? vcProp.GetString() : null;
                    var acodec = fmt.TryGetProperty("acodec", out var acProp) && acProp.ValueKind == JsonValueKind.String ? acProp.GetString() : null;
                    if (string.Equals(vcodec, "none", StringComparison.OrdinalIgnoreCase) || string.Equals(acodec, "none", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var fmtUrl = fmt.TryGetProperty("url", out var urlProp) && urlProp.ValueKind == JsonValueKind.String ? urlProp.GetString() : null;
                    var fmtId = fmt.TryGetProperty("format_id", out var idProp) && idProp.ValueKind == JsonValueKind.String ? idProp.GetString() : null;
                    int? height = fmt.TryGetProperty("height", out var hProp) && hProp.TryGetInt32(out var h) ? h : null;
                    TryAddFormat(fmtUrl, height is > 0 ? $"{height}p" : fmtId, height);
                }
            }

            if (streams.Count == 0 && root.TryGetProperty("url", out var topUrl) && topUrl.ValueKind == JsonValueKind.String)
            {
                int? height = root.TryGetProperty("height", out var hProp) && hProp.TryGetInt32(out var h) ? h : null;
                TryAddFormat(topUrl.GetString(), height is > 0 ? $"{height}p" : "default", height);
            }

            if (streams.Count == 0)
                return null;

            var title = root.TryGetProperty("title", out var tProp) && tProp.ValueKind == JsonValueKind.String
                ? tProp.GetString()
                : null;
            title = string.IsNullOrWhiteSpace(title) ? DownloaderUtilities.DeriveTitleFromUrl(pageUrl, "ThisVid Video") : title.Trim();

            var description = root.TryGetProperty("description", out var dProp) && dProp.ValueKind == JsonValueKind.String
                ? dProp.GetString()
                : null;
            var videoId = root.TryGetProperty("id", out var vidProp) && vidProp.ValueKind == JsonValueKind.String
                ? vidProp.GetString()
                : null;
            var thumb = root.TryGetProperty("thumbnail", out var thProp) && thProp.ValueKind == JsonValueKind.String
                ? thProp.GetString()
                : null;

            string? isoDate = null;
            if (root.TryGetProperty("upload_date", out var upProp) && upProp.ValueKind == JsonValueKind.String &&
                DateTime.TryParseExact(upProp.GetString(), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDate))
            {
                isoDate = parsedDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            }

            return new ResolvedMediaPage(
                pageUrl,
                title,
                streams,
                description,
                isoDate,
                thumb,
                videoId,
                [],
                []);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private string? GetLegacyConfiguredCookieOnly(string url)
    {
        var settingCookie = _configuration?["cookie"]
            ?? _configuration?[$"{SafeExtensionId}:cookie"]
            ?? _configuration?["ThisvidDownloader:cookie"];
        if (!string.IsNullOrWhiteSpace(settingCookie))
            return settingCookie;

        return GetConfiguredCookie(url);
    }

    private async Task<(string? CookieHeader, string? UserAgent)> ResolveSessionAsync(string url, CancellationToken ct)
    {
        var legacy = GetLegacyConfiguredCookieOnly(url);
        if (!string.IsNullOrWhiteSpace(legacy))
            return (legacy, null);

        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            var exact = await KariDownloadsBridge.GetSessionHeadersForUriAsync(uri, AccessOperation.Page, ct);
            if (exact != null)
                return (exact.CookieHeader, exact.UserAgent);
        }

        return (null, null);
    }

    private string? GetConfiguredCookie(string url)
    {
        var loginProvider = _services?.GetService<IDownloaderSiteLoginProvider>();
        var login = loginProvider?.FindForUrl(url);
        if (login != null && !string.IsNullOrWhiteSpace(login.Password))
        {
            var trimmed = login.Password.Trim();
            if (trimmed.Contains('=') || trimmed.Contains(';'))
                return trimmed;
            // Only treat a bare value as PHPSESSID when no username was configured (pure session-ID entry).
            // Never turn a regular site login password into PHPSESSID=<password>.
            if (string.IsNullOrWhiteSpace(login.Username) && trimmed.Length >= 16)
                return $"PHPSESSID={trimmed}";
        }

        var settingCookie2 = _configuration?["cookie"]
            ?? _configuration?[$"{SafeExtensionId}:cookie"]
            ?? _configuration?["ThisvidDownloader:cookie"];

        return !string.IsNullOrWhiteSpace(settingCookie2) ? settingCookie2 : null;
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
        string QualityId,
        int? Height,
        bool IsDefault);

    public sealed record ResolvedMediaPage(
        string PageUrl,
        string Title,
        List<MediaStream> Streams,
        string? Description,
        string? Date,
        string? PosterUrl,
        string? VideoId,
        List<string> TagNames,
        List<string> PerformerNames);
}
