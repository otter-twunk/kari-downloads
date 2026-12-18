using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Cove.Core.DTOs;
using Cove.Plugins;
using Cove.Sdk;
using KariDownloads.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace TnaflixDownloader;

public sealed class TnaflixDownloaderExtension : CoveExtensionBase, IDownloaderProvider
{
    public const string ExtensionId = "karinauts.downloaders.tnaflix";
    public const string PrimaryDownloaderId = "karinauts.downloaders.tnaflix.video";
    public const string DefaultStudioName = "TNAFlix";

    private static readonly Regex VideoPathRegex = new(
        @"^/(?:(?:[^/?#]+/)+video(?<id>\d+)|video/(?<pid>\d+))/?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SourceTagRegex = new(
        @"(?is)<source\b(?<attrs>[^>]+)>",
        RegexOptions.Compiled);

    private static readonly Regex SrcAttrRegex = new(
        @"\bsrc\s*=\s*['""](?<src>https?://[^'""]+)['""]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TypeAttrRegex = new(
        @"\btype\s*=\s*['""](?<type>[^'""]+)['""]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SizeAttrRegex = new(
        @"\bsize\s*=\s*['""](?<size>\d+)['""]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HeightRegex = new(
        @"(?<h>2160|1440|1080|720|480|360|240|144)p",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ProfileBadgeRegex = new(
        @"(?is)<a\b[^>]*class\s*=\s*['""][^'""]*\bbadge-video-info\b[^'""]*['""][^>]*href\s*=\s*['""][^'""]*/profile/[^'""]+['""][^>]*>(?<name>.*?)</a>",
        RegexOptions.Compiled);

    private static readonly Regex PornstarLinkRegex = new(
        @"(?is)<a\b[^>]*href\s*=\s*['""](?:https?://(?:www\.)?tnaflix\.com)?/pornstars?/[^'""]+['""][^>]*>(?<name>.*?)</a>",
        RegexOptions.Compiled);

    private static readonly Regex TagBadgeRegex = new(
        @"(?is)<a\b(?<attrs>[^>]*\bclass\s*=\s*['""][^'""]*\bbadge-video\b[^'""]*['""][^>]*)>(?<name>.*?)</a>",
        RegexOptions.Compiled);

    private static readonly Regex TitleSuffixRegex = new(
        @"\s*[-|–]\s*Tnaflix(?:\.com)?\s*$",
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
            "TNAFlix Video",
            DownloaderEntity.Video,
            [
                "https://www.tnaflix.com/*/video*",
                "https://tnaflix.com/*/video*",
                "https://player.tnaflix.com/video/*"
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
            var html = await FetchStringAsync(CreateHttpClient(), canonicalUrl, ct);
            var parsed = ParsePage(html, canonicalUrl, videoId);
            var qualities = parsed.Streams
                .Select(s => new DownloaderQualityOption(s.QualityId, s.Label) { Height = s.Height })
                .ToList();

            return new DownloaderUrlMatch(
                PrimaryDownloaderId,
                canonicalUrl,
                QualityOptions: qualities.Count > 0 ? qualities : null,
                Label: parsed.Title,
                SourceUrl: canonicalUrl);
        }
        catch
        {
            return new DownloaderUrlMatch(
                PrimaryDownloaderId,
                canonicalUrl,
                Label: DownloaderUtilities.DeriveTitleFromUrl(canonicalUrl, "TNAFlix Video"),
                SourceUrl: canonicalUrl);
        }
    }

    public async Task<DownloaderResult?> DownloadAsync(
        DownloaderRequest request,
        IDownloaderHost host,
        CancellationToken ct = default)
    {
        if (!TryParseVideoUrl(request.Url, out var canonicalUrl, out var videoId))
            throw new InvalidOperationException($"Unsupported TNAFlix URL: {request.Url}");

        var client = CreateHttpClient();
        host.ReportProgress(5.0, "Fetching TNAFlix video page...");
        var html = await FetchStringAsync(client, canonicalUrl, ct);
        var parsed = ParsePage(html, canonicalUrl, videoId);

        if (parsed.Streams.Count == 0)
            throw new InvalidOperationException($"No downloadable video stream found on TNAFlix page: {canonicalUrl}");

        var selected = SelectStream(parsed.Streams, request.QualityId, request.MaxHeight)
            ?? parsed.Streams[0];

        var safeBase = DownloaderUtilities.SanitizeFileName(parsed.Title, $"tnaflix-{videoId}");
        var fileName = safeBase + ".mp4";
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Referer"] = canonicalUrl,
            ["Origin"] = "https://www.tnaflix.com"
        };

        host.ReportProgress(15.0, $"Downloading {selected.Label} MP4 from TNAFlix...");
        var localPath = await DownloaderUtilities.DownloadToTempFileAsync(
            client,
            selected.Url,
            host,
            fileName,
            ct,
            headers,
            startProgress: 15.0,
            endProgress: 92.0);

        return await MediaFinalizer.CompleteVideoAsync(
            new DownloaderResult(
                LocalPath: localPath,
                OriginalFilename: fileName,
                InlineVideoMetadata: parsed.Metadata),
            host,
            FfmpegLocator.Resolve(_configuration, ExtensionId),
            ct);
    }

    internal static bool TryParseVideoUrl(string? url, out string canonicalUrl, out string videoId)
    {
        canonicalUrl = string.Empty;
        videoId = string.Empty;
        if (!DownloaderUtilities.IsHttpUrl(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        if (!DownloaderUtilities.IsHost(uri, "tnaflix.com"))
            return false;

        var m = VideoPathRegex.Match(uri.AbsolutePath);
        if (!m.Success)
            return false;

        videoId = m.Groups["id"].Success ? m.Groups["id"].Value : m.Groups["pid"].Value;
        var builder = new UriBuilder(uri) { Query = string.Empty, Fragment = string.Empty };
        canonicalUrl = builder.Uri.AbsoluteUri;
        return true;
    }

    internal static ParsedTnaflixPage ParsePage(string html, string canonicalUrl, string videoId)
    {
        var structured = ScraperUtilities.ExtractStructuredMetadata(html, DefaultStudioName);

        var streams = new List<StreamCandidate>();
        foreach (Match m in SourceTagRegex.Matches(html))
        {
            var attrs = m.Groups["attrs"].Value;
            var srcMatch = SrcAttrRegex.Match(attrs);
            if (!srcMatch.Success)
                continue;

            var url = WebUtility.HtmlDecode(srcMatch.Groups["src"].Value);
            var type = TypeAttrRegex.Match(attrs) is { Success: true } tm ? tm.Groups["type"].Value : string.Empty;
            if (!string.IsNullOrWhiteSpace(type) && !type.Contains("mp4", StringComparison.OrdinalIgnoreCase))
                continue;
            if (url.Contains("trailer.mp4", StringComparison.OrdinalIgnoreCase))
                continue;
            if (streams.Any(s => string.Equals(s.Url, url, StringComparison.OrdinalIgnoreCase)))
                continue;

            int? height = null;
            if (SizeAttrRegex.Match(attrs) is { Success: true } sm
                && int.TryParse(sm.Groups["size"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedSize))
            {
                height = parsedSize;
            }
            else if (HeightRegex.Match(url) is { Success: true } hm
                && int.TryParse(hm.Groups["h"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedH))
            {
                height = parsedH;
            }

            var qualityId = height is > 0 ? $"{height}p" : $"mp4-{streams.Count + 1}";
            var label = height is > 0 ? $"{height}p" : "MP4";
            streams.Add(new StreamCandidate(qualityId, label, url, height));
        }

        var rawTitle = structured.Title
            ?? DownloaderUtilities.ExtractMetaContent(html, "og:title")
            ?? DownloaderUtilities.ExtractHtmlTitle(html)
            ?? DownloaderUtilities.DeriveTitleFromUrl(canonicalUrl, "TNAFlix Video");

        var title = TitleSuffixRegex.Replace(rawTitle, string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(title))
            title = rawTitle.Trim();

        var uploader = ProfileBadgeRegex.Match(html) is { Success: true } pm
            ? ScraperUtilities.CleanText(DownloaderUtilities.CleanHtmlFragment(pm.Groups["name"].Value))
            : null;
        var studioName = !string.IsNullOrWhiteSpace(uploader) ? uploader : DefaultStudioName;

        var performers = new List<string>(structured.PerformerNames);
        foreach (Match m in PornstarLinkRegex.Matches(html))
        {
            var name = ScraperUtilities.CleanText(DownloaderUtilities.CleanHtmlFragment(m.Groups["name"].Value));
            if (!string.IsNullOrWhiteSpace(name) && !name.Equals("Pornstars", StringComparison.OrdinalIgnoreCase))
                performers.Add(name);
        }

        var tags = new List<string>(structured.TagNames);
        foreach (Match m in TagBadgeRegex.Matches(html))
        {
            var attrs = m.Groups["attrs"].Value;
            if (attrs.Contains("badge-video-info", StringComparison.OrdinalIgnoreCase))
                continue;
            var name = ScraperUtilities.CleanText(DownloaderUtilities.CleanHtmlFragment(m.Groups["name"].Value));
            if (!string.IsNullOrWhiteSpace(name))
                tags.Add(name);
        }

        var metadata = new ScrapedVideoDto
        {
            Title = title,
            Code = videoId,
            Date = structured.Date,
            Details = structured.Description,
            ImageUrl = structured.ImageUrl ?? DownloaderUtilities.ExtractMetaContent(html, "og:image"),
            StudioName = studioName,
            PerformerNames = ScraperUtilities.DeduplicateStrings(performers),
            TagNames = ScraperUtilities.DeduplicateStrings(tags),
            Urls = [canonicalUrl]
        };

        var ordered = streams
            .OrderByDescending(s => s.Height ?? 0)
            .ToList();

        return new ParsedTnaflixPage(title, videoId, ordered, metadata);
    }

    private static StreamCandidate? SelectStream(IReadOnlyList<StreamCandidate> streams, string? qualityId, int? maxHeight)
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
                .OrderByDescending(s => s.Height ?? 0)
                .FirstOrDefault();
            if (within is not null)
                return within;

            return streams.OrderBy(s => s.Height ?? int.MaxValue).First();
        }

        return streams.OrderByDescending(s => s.Height ?? 0).First();
    }

    private static async Task<string> FetchStringAsync(HttpClient client, string url, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd(DownloaderUtilities.DefaultUserAgent);
        using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(ct);
    }

    private HttpClient CreateHttpClient()
    {
        var factory = _services?.GetService<IHttpClientFactory>();
        return factory is not null ? factory.CreateClient(ExtensionId) : DownloaderUtilities.CreateFallbackHttpClient();
    }

    internal sealed record StreamCandidate(string QualityId, string Label, string Url, int? Height);

    internal sealed record ParsedTnaflixPage(
        string Title,
        string Code,
        IReadOnlyList<StreamCandidate> Streams,
        ScrapedVideoDto Metadata);
}
