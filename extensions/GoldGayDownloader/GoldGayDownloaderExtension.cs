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

namespace GoldGayDownloader;

public sealed class GoldGayDownloaderExtension : CoveExtensionBase, IDownloaderProvider
{
    public const string ExtensionId = "karinauts.downloaders.gold-gay";
    public const string PrimaryDownloaderId = "karinauts.downloaders.gold-gay.video";
    public const string DefaultStudioName = "Gold Gay Tube";

    private static readonly Regex GalleryPathRegex = new(
        @"^/gal_id=(?<id>\d+)/?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MainH1Regex = new(
        @"(?is)<main\b[^>]*>.*?<h1\b[^>]*>(?<title>.*?)</h1>",
        RegexOptions.Compiled);

    private static readonly Regex TitleSuffixRegex = new(
        @"\s*[-–|]\s*Gold\s+Gay\s*Tube\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SourceTagRegex = new(
        @"(?is)<source\b(?<attrs>[^>]*)/?>",
        RegexOptions.Compiled);

    private static readonly Regex SrcAttrRegex = new(
        @"\bsrc\s*=\s*(?:""(?<val>https?://[^""]+)""|'(?<val>https?://[^']+)')",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TypeAttrRegex = new(
        @"\btype\s*=\s*(?:""(?<val>[^""]+)""|'(?<val>[^']+)')",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex VideoPosterRegex = new(
        @"(?is)<video\b[^>]*\bposter\s*=\s*(?:""(?<poster>https?://[^""]+)""|'(?<poster>https?://[^']+)')",
        RegexOptions.Compiled);

    private static readonly Regex VideoDetailsBlockRegex = new(
        @"(?is)<div\b[^>]*class\s*=\s*[""'][^""']*\bb-video-details\b[^""']*[""'][^>]*>(?<body>.*?)<div\s+class\s*=\s*[""']clearfix[""']",
        RegexOptions.Compiled);

    private static readonly Regex ChannelTemplateRegex = new(
        @"(?is)<template\b[^>]*id\s*=\s*[""']galleryChannel-data-template[""'][^>]*>(?<json>.*?)</template>",
        RegexOptions.Compiled);

    private static readonly Regex TagsTemplateRegex = new(
        @"(?is)<template\b[^>]*id\s*=\s*[""']galleryTags-data-template[""'][^>]*>(?<json>.*?)</template>",
        RegexOptions.Compiled);

    private static readonly Regex ChannelLinkRegex = new(
        @"(?is)<a\b[^>]*href\s*=\s*[""']/channels/[^""']+[""'][^>]*>(?<name>.*?)</a>",
        RegexOptions.Compiled);

    private static readonly Regex DateAddedRegex = new(
        @"(?is)<div\b[^>]*class\s*=\s*[""'][^""']*\bdate-added\b[^""']*[""'][^>]*>.*?<span\b[^>]*>(?<date>[^<]+)</span>",
        RegexOptions.Compiled);

    private static readonly Regex TagLinkRegex = new(
        @"(?is)<a\b[^>]*href\s*=\s*[""']/s\.php\?query=[^""']+[""'][^>]*>(?<name>.*?)</a>",
        RegexOptions.Compiled);

    private static readonly Regex PornstarLinkRegex = new(
        @"(?is)<a\b[^>]*href\s*=\s*[""']/pornstars/[^""']+[""'][^>]*>(?<name>.*?)</a>",
        RegexOptions.Compiled);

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
            "Gold Gay Tube Video",
            DownloaderEntity.Video,
            [
                "https://gold-gay.com/gal_id=*",
                "https://www.gold-gay.com/gal_id=*"
            ],
            DownloaderCapabilities.InlineMetadata
                | DownloaderCapabilities.MultiQuality
                | DownloaderCapabilities.ResumeSupported)
    ];

    public Task<DownloaderUrlMatch?> MatchAsync(string url, CancellationToken ct = default)
    {
        if (!TryParseGalleryUrl(url, out var canonicalUrl, out var galleryId))
            return Task.FromResult<DownloaderUrlMatch?>(null);

        return Task.FromResult<DownloaderUrlMatch?>(new DownloaderUrlMatch(
            PrimaryDownloaderId,
            canonicalUrl,
            Label: $"Gold Gay Tube Video {galleryId}",
            SourceUrl: canonicalUrl));
    }

    public async Task<DownloaderResult?> DownloadAsync(
        DownloaderRequest request,
        IDownloaderHost host,
        CancellationToken ct = default)
    {
        if (!TryParseGalleryUrl(request.Url, out var canonicalUrl, out var galleryId))
            throw new InvalidOperationException($"Unsupported Gold Gay Tube URL: {request.Url}");

        var client = CreateHttpClient();
        host.ReportProgress(5.0, "Fetching Gold Gay Tube video page...");
        var doc = await RequestExecutor.FetchDocumentAsync(client, new Uri(canonicalUrl), AccessOperation.Page, ct);
        var parsed = ParsePage(doc.Body, canonicalUrl, galleryId);

        if (string.IsNullOrWhiteSpace(parsed.StreamUrl))
            throw new InvalidOperationException($"No video stream found on Gold Gay Tube page: {canonicalUrl}");

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Referer"] = canonicalUrl,
            ["Origin"] = "https://www.gold-gay.com"
        };

        var safeBase = DownloaderUtilities.SanitizeFileName(parsed.Title, $"gold-gay-{galleryId}");
        string downloadedPath;
        string originalFilename;

        if (!parsed.IsHls)
        {
            originalFilename = safeBase + ".mp4";
            host.ReportProgress(15.0, "Downloading MP4 from Gold Gay Tube...");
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
            host.ReportProgress(12.0, "Resolving Gold Gay Tube HLS playlist...");
            Directory.CreateDirectory(host.TempDirectory);
            var targetTsPath = Path.Combine(host.TempDirectory, safeBase + ".ts");
            downloadedPath = await HlsDownloadHelper.DownloadHlsAsync(
                client,
                parsed.StreamUrl,
                targetTsPath,
                host,
                headers: headers,
                qualityId: request.QualityId,
                maxHeight: request.MaxHeight,
                ffmpegBinary: FfmpegLocator.Resolve(_configuration, ExtensionId),
                progressStart: 18.0,
                progressEnd: 92.0,
                progressLabel: "Gold Gay Tube segment",
                ct: ct);
            originalFilename = safeBase + (Path.GetExtension(downloadedPath) is { Length: > 0 } ext ? ext : ".ts");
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

    internal static bool TryParseGalleryUrl(string? url, out string canonicalUrl, out string galleryId)
    {
        canonicalUrl = string.Empty;
        galleryId = string.Empty;
        if (!DownloaderUtilities.IsHttpUrl(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        if (!DownloaderUtilities.IsHost(uri, "gold-gay.com"))
            return false;

        var m = GalleryPathRegex.Match(uri.AbsolutePath);
        if (!m.Success)
            return false;

        galleryId = m.Groups["id"].Value;
        canonicalUrl = $"https://www.gold-gay.com/gal_id={galleryId}";
        return true;
    }

    internal static ParsedGoldGayPage ParsePage(string html, string canonicalUrl, string galleryId)
    {
        var structured = ScraperUtilities.ExtractStructuredMetadata(html, DefaultStudioName);

        string? streamUrl = null;
        bool isHls = false;

        foreach (Match sm in SourceTagRegex.Matches(html))
        {
            var attrs = sm.Groups["attrs"].Value;
            var srcMatch = SrcAttrRegex.Match(attrs);
            if (!srcMatch.Success)
                continue;

            var candidateUrl = WebUtility.HtmlDecode(srcMatch.Groups["val"].Value);
            var typeMatch = TypeAttrRegex.Match(attrs);
            var mimeType = typeMatch.Success ? typeMatch.Groups["val"].Value : string.Empty;

            var candidateIsHls = mimeType.Contains("mpegURL", StringComparison.OrdinalIgnoreCase)
                || candidateUrl.Contains("media%3Dhls", StringComparison.OrdinalIgnoreCase)
                || candidateUrl.Contains("media=hls", StringComparison.OrdinalIgnoreCase)
                || candidateUrl.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);

            var candidateIsMp4 = mimeType.Contains("video/mp4", StringComparison.OrdinalIgnoreCase)
                || candidateUrl.Contains(".mp4", StringComparison.OrdinalIgnoreCase);

            if (!candidateIsHls && !candidateIsMp4)
                continue;

            streamUrl = candidateUrl;
            isHls = candidateIsHls;
            break;
        }

        string? mainH1 = null;
        var h1Match = MainH1Regex.Match(html);
        if (h1Match.Success)
        {
            var cleaned = ScraperUtilities.CleanText(DownloaderUtilities.CleanHtmlFragment(h1Match.Groups["title"].Value));
            if (!string.IsNullOrWhiteSpace(cleaned)
                && !cleaned.Equals("Free gay porn videos", StringComparison.OrdinalIgnoreCase))
            {
                mainH1 = cleaned;
            }
        }

        var rawTitle = mainH1
            ?? structured.Title
            ?? DownloaderUtilities.ExtractMetaContent(html, "og:title")
            ?? DownloaderUtilities.ExtractHtmlTitle(html)
            ?? $"Gold Gay Tube Video {galleryId}";

        var title = TitleSuffixRegex.Replace(rawTitle, string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(title))
            title = rawTitle.Trim();

        var poster = VideoPosterRegex.Match(html) is { Success: true } pm
            ? WebUtility.HtmlDecode(pm.Groups["poster"].Value)
            : structured.ImageUrl ?? DownloaderUtilities.ExtractMetaContent(html, "og:image");

        var detailsBlock = VideoDetailsBlockRegex.Match(html) is { Success: true } dbm
            ? dbm.Groups["body"].Value
            : string.Empty;

        var studioName = ExtractChannelTitle(html, detailsBlock) ?? DefaultStudioName;

        string? date = null;
        var dateMatch = DateAddedRegex.Match(detailsBlock.Length > 0 ? detailsBlock : html);
        if (dateMatch.Success)
            date = ScraperUtilities.NormalizeIsoDate(dateMatch.Groups["date"].Value);
        date ??= structured.Date;

        var tags = ExtractTags(html, detailsBlock, structured.TagNames);

        var performers = new List<string>(structured.PerformerNames);
        if (detailsBlock.Length > 0)
        {
            foreach (Match m in PornstarLinkRegex.Matches(detailsBlock))
            {
                var name = ScraperUtilities.CleanText(DownloaderUtilities.CleanHtmlFragment(m.Groups["name"].Value));
                if (!string.IsNullOrWhiteSpace(name))
                    performers.Add(name);
            }
        }

        var metadata = new ScrapedVideoDto
        {
            Title = title,
            Code = galleryId,
            Date = date,
            Details = structured.Description,
            ImageUrl = poster,
            StudioName = studioName,
            PerformerNames = ScraperUtilities.DeduplicateStrings(performers),
            TagNames = ScraperUtilities.DeduplicateStrings(tags),
            Urls = [canonicalUrl]
        };

        return new ParsedGoldGayPage(title, galleryId, streamUrl, isHls, metadata);
    }

    private static string? ExtractChannelTitle(string html, string detailsBlock)
    {
        var tmpl = ChannelTemplateRegex.Match(html);
        if (tmpl.Success)
        {
            var rawJson = WebUtility.HtmlDecode(tmpl.Groups["json"].Value).Trim();
            if (!string.IsNullOrWhiteSpace(rawJson) && !rawJson.Equals("null", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    using var doc = JsonDocument.Parse(rawJson);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object
                        && doc.RootElement.TryGetProperty("title", out var titleEl)
                        && titleEl.ValueKind == JsonValueKind.String)
                    {
                        var channelTitle = ScraperUtilities.CleanText(titleEl.GetString());
                        if (!string.IsNullOrWhiteSpace(channelTitle))
                            return channelTitle;
                    }
                }
                catch (JsonException)
                {
                }
            }
        }

        if (detailsBlock.Length > 0)
        {
            var linkMatch = ChannelLinkRegex.Match(detailsBlock);
            if (linkMatch.Success)
            {
                var name = ScraperUtilities.CleanText(DownloaderUtilities.CleanHtmlFragment(linkMatch.Groups["name"].Value));
                if (!string.IsNullOrWhiteSpace(name))
                    return name;
            }
        }

        return null;
    }

    private static List<string> ExtractTags(string html, string detailsBlock, IReadOnlyList<string> structuredTags)
    {
        var tags = new List<string>();

        var tmpl = TagsTemplateRegex.Match(html);
        if (tmpl.Success)
        {
            var rawJson = WebUtility.HtmlDecode(tmpl.Groups["json"].Value).Trim();
            if (!string.IsNullOrWhiteSpace(rawJson) && rawJson.StartsWith('['))
            {
                try
                {
                    using var doc = JsonDocument.Parse(rawJson);
                    if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in doc.RootElement.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.Object
                                && item.TryGetProperty("title", out var titleEl)
                                && titleEl.ValueKind == JsonValueKind.String)
                            {
                                var t = ScraperUtilities.CleanText(titleEl.GetString());
                                if (!string.IsNullOrWhiteSpace(t))
                                    tags.Add(t);
                            }
                        }
                    }
                }
                catch (JsonException)
                {
                }
            }
        }

        if (detailsBlock.Length > 0)
        {
            foreach (Match m in TagLinkRegex.Matches(detailsBlock))
            {
                var name = ScraperUtilities.CleanText(DownloaderUtilities.CleanHtmlFragment(m.Groups["name"].Value));
                if (!string.IsNullOrWhiteSpace(name))
                    tags.Add(name);
            }
        }

        if (tags.Count == 0 && structuredTags.Count > 0)
            tags.AddRange(structuredTags);

        return tags;
    }

    private HttpClient CreateHttpClient()
    {
        var factory = _services?.GetService<IHttpClientFactory>();
        return factory is not null ? factory.CreateClient(ExtensionId) : DownloaderUtilities.CreateFallbackHttpClient();
    }

    internal sealed record ParsedGoldGayPage(
        string Title,
        string Code,
        string? StreamUrl,
        bool IsHls,
        ScrapedVideoDto Metadata);
}
