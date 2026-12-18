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

namespace AllbonerDownloader;

public sealed class AllbonerDownloaderExtension : CoveExtensionBase, IDownloaderProvider
{
    public const string ExtensionId = "karinauts.downloaders.allboner";
    public const string PrimaryDownloaderId = "karinauts.downloaders.allboner.video";
    public const string DefaultStudioName = "AllBoner";

    private static readonly Regex VideoPathRegex = new(
        @"^/(?:videos|embed)/(?<id>\d+)(?:/(?<slug>[^/?#]+))?/?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex FlashvarsBlockRegex = new(
        @"(?is)var\s+flashvars\s*=\s*\{(?<body>.*?)\}\s*;",
        RegexOptions.Compiled);

    private static readonly Regex FlashvarEntryRegex = new(
        @"(?<key>[a-zA-Z0-9_]+)\s*:\s*'(?<val>(?:\\'|[^'])*)'",
        RegexOptions.Compiled);

    private static readonly Regex SiteLinkRegex = new(
        @"(?is)<a\b[^>]*href\s*=\s*['""](?:https?://(?:www\.)?allboner\.com)?/sites/[^'""]+['""][^>]*>(?<name>.*?)</a>",
        RegexOptions.Compiled);

    private static readonly Regex HeightRegex = new(
        @"(?<h>2160|1440|1080|720|480|360|240)p",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TitleSuffixRegex = new(
        @"\s*[-|–]\s*AllBoner(?:\.com)?\s*$",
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
            "AllBoner Video",
            DownloaderEntity.Video,
            [
                "https://allboner.com/videos/*",
                "https://www.allboner.com/videos/*",
                "https://allboner.com/embed/*",
                "https://www.allboner.com/embed/*"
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
                Label: DownloaderUtilities.DeriveTitleFromUrl(canonicalUrl, "AllBoner Video"),
                SourceUrl: canonicalUrl);
        }
    }

    public async Task<DownloaderResult?> DownloadAsync(
        DownloaderRequest request,
        IDownloaderHost host,
        CancellationToken ct = default)
    {
        if (!TryParseVideoUrl(request.Url, out var canonicalUrl, out var videoId))
            throw new InvalidOperationException($"Unsupported AllBoner URL: {request.Url}");

        var client = CreateHttpClient();
        host.ReportProgress(5.0, "Fetching AllBoner video page...");
        var html = await FetchStringAsync(client, canonicalUrl, ct);
        var parsed = ParsePage(html, canonicalUrl, videoId);

        if (parsed.Streams.Count == 0)
            throw new InvalidOperationException($"No downloadable video stream found on AllBoner page: {canonicalUrl}");

        var selected = SelectStream(parsed.Streams, request.QualityId, request.MaxHeight)
            ?? parsed.Streams[0];

        var safeBase = DownloaderUtilities.SanitizeFileName(parsed.Title, $"allboner-{parsed.Code}");
        var fileName = safeBase + ".mp4";
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Referer"] = canonicalUrl,
            ["Origin"] = "https://www.allboner.com"
        };

        host.ReportProgress(15.0, $"Downloading {selected.Label} MP4 from AllBoner...");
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

        if (!DownloaderUtilities.IsHost(uri, "allboner.com"))
            return false;

        var m = VideoPathRegex.Match(uri.AbsolutePath);
        if (!m.Success)
            return false;

        videoId = m.Groups["id"].Value;
        var slug = m.Groups["slug"].Success ? m.Groups["slug"].Value : null;
        canonicalUrl = string.IsNullOrWhiteSpace(slug)
            ? $"https://www.allboner.com/videos/{videoId}/"
            : $"https://www.allboner.com/videos/{videoId}/{slug}/";
        return true;
    }

    internal static ParsedAllbonerPage ParsePage(string html, string canonicalUrl, string fallbackId)
    {
        var structured = ScraperUtilities.ExtractStructuredMetadata(html, DefaultStudioName);
        var vars = ParseFlashvars(html);

        var streams = new List<StreamCandidate>();
        AddFlashvarStream(vars, "video_url", "video_url_text", streams);
        AddFlashvarStream(vars, "video_alt_url", "video_alt_url_text", streams);
        AddFlashvarStream(vars, "video_alt_url2", "video_alt_url2_text", streams);
        AddFlashvarStream(vars, "video_alt_url3", "video_alt_url3_text", streams);

        var rawTitle = vars.GetValueOrDefault("video_title")
            ?? structured.Title
            ?? DownloaderUtilities.ExtractMetaContent(html, "og:title")
            ?? DownloaderUtilities.ExtractHtmlTitle(html)
            ?? DownloaderUtilities.DeriveTitleFromUrl(canonicalUrl, "AllBoner Video");

        var title = TitleSuffixRegex.Replace(WebUtility.HtmlDecode(rawTitle), string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(title))
            title = rawTitle.Trim();

        var code = vars.GetValueOrDefault("video_id") ?? fallbackId;
        var imageUrl = vars.GetValueOrDefault("preview_url")
            ?? structured.ImageUrl
            ?? DownloaderUtilities.ExtractMetaContent(html, "og:image");

        var studioName = SiteLinkRegex.Match(html) is { Success: true } sm
            ? ScraperUtilities.CleanText(DownloaderUtilities.CleanHtmlFragment(sm.Groups["name"].Value))
            : null;
        studioName ??= DefaultStudioName;

        var performers = SplitCommaList(vars.GetValueOrDefault("video_models"))
            .Where(p => !p.Equals("pornstar", StringComparison.OrdinalIgnoreCase))
            .Concat(structured.PerformerNames);

        var tags = SplitCommaList(vars.GetValueOrDefault("video_categories"))
            .Concat(SplitCommaList(vars.GetValueOrDefault("video_tags")))
            .Concat(structured.TagNames);

        var metadata = new ScrapedVideoDto
        {
            Title = title,
            Code = code,
            Date = structured.Date,
            Details = structured.Description,
            ImageUrl = imageUrl,
            StudioName = studioName,
            PerformerNames = ScraperUtilities.DeduplicateStrings(performers),
            TagNames = ScraperUtilities.DeduplicateStrings(tags),
            Urls = [canonicalUrl]
        };

        var ordered = streams
            .OrderByDescending(s => s.Height ?? 0)
            .ToList();

        return new ParsedAllbonerPage(title, code, ordered, metadata);
    }

    internal static Dictionary<string, string> ParseFlashvars(string html)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var block = FlashvarsBlockRegex.Match(html);
        if (!block.Success)
            return result;

        foreach (Match m in FlashvarEntryRegex.Matches(block.Groups["body"].Value))
        {
            var key = m.Groups["key"].Value;
            var val = m.Groups["val"].Value.Replace("\\'", "'").Trim();
            if (!string.IsNullOrWhiteSpace(val))
                result[key] = val;
        }

        return result;
    }

    private static void AddFlashvarStream(
        Dictionary<string, string> vars,
        string urlKey,
        string labelKey,
        List<StreamCandidate> streams)
    {
        if (!vars.TryGetValue(urlKey, out var url) || !DownloaderUtilities.IsHttpUrl(url))
            return;
        if (streams.Any(s => string.Equals(s.Url, url, StringComparison.OrdinalIgnoreCase)))
            return;

        var rawLabel = vars.GetValueOrDefault(labelKey);
        var height = InferHeight(rawLabel) ?? InferHeight(url);
        var qualityId = height is > 0 ? $"{height}p" : urlKey;
        var label = !string.IsNullOrWhiteSpace(rawLabel) ? rawLabel : (height is > 0 ? $"{height}p" : "MP4");

        streams.Add(new StreamCandidate(qualityId, label, url, height));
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

    private static IEnumerable<string> SplitCommaList(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            yield break;
        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var cleaned = ScraperUtilities.CleanText(part);
            if (!string.IsNullOrWhiteSpace(cleaned))
                yield return cleaned;
        }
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

    private static async Task<string> FetchStringAsync(HttpClient client, string url, CancellationToken ct)
    {
        var doc = await RequestExecutor.FetchDocumentAsync(client, new Uri(url), AccessOperation.Metadata, ct);
        return doc.Body;
    }

    private HttpClient CreateHttpClient()
    {
        var factory = _services?.GetService<IHttpClientFactory>();
        return factory is not null ? factory.CreateClient(ExtensionId) : DownloaderUtilities.CreateFallbackHttpClient();
    }

    internal sealed record StreamCandidate(string QualityId, string Label, string Url, int? Height);

    internal sealed record ParsedAllbonerPage(
        string Title,
        string Code,
        IReadOnlyList<StreamCandidate> Streams,
        ScrapedVideoDto Metadata);
}
