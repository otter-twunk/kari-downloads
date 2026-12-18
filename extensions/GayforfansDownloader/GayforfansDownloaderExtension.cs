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

namespace GayforfansDownloader;

public sealed class GayforfansDownloaderExtension : CoveExtensionBase, IDownloaderProvider
{
    public const string ExtensionId = "karinauts.downloaders.gayforfans";
    public const string PrimaryDownloaderId = "karinauts.downloaders.gayforfans.video";
    public const string DefaultStudioName = "GayForFans";

    private static readonly Regex VideoPathRegex = new(
        @"^/video/(?<slug>[^/?#]+)/?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DataPlaybackRegex = new(
        @"data-playback\s*=\s*['""](?<url>https?://[^'""]+)['""]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DataPublicIdRegex = new(
        @"data-public-id\s*=\s*['""](?<id>[a-zA-Z0-9_-]+)['""]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CategoryLinkRegex = new(
        @"(?is)<a\b[^>]*href\s*=\s*['""](?:https?://(?:www\.)?gayforfans\.com)?/category/[^'""]+['""][^>]*>(?<text>.*?)</a>",
        RegexOptions.Compiled);

    private static readonly Regex TitleSuffixRegex = new(
        @"\s*(?:\|\s*GayForFans|-\s*Watch\s+gay\s+porn\s+for\s+free\s+on\s+GayForFans\.com)\s*$",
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
            "GayForFans Video",
            DownloaderEntity.Video,
            [
                "https://gayforfans.com/video/*",
                "https://www.gayforfans.com/video/*"
            ],
            DownloaderCapabilities.InlineMetadata | DownloaderCapabilities.ResumeSupported)
    ];

    public async Task<DownloaderUrlMatch?> MatchAsync(string url, CancellationToken ct = default)
    {
        if (!TryParseVideoUrl(url, out var canonicalUrl, out var slug))
            return null;

        try
        {
            var doc = await RequestExecutor.FetchDocumentAsync(CreateHttpClient(), new Uri(canonicalUrl), AccessOperation.Metadata, ct);
            var parsed = ParsePage(doc.Body, canonicalUrl, slug);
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
                Label: DownloaderUtilities.DeriveTitleFromUrl(canonicalUrl, "GayForFans Video"),
                SourceUrl: canonicalUrl);
        }
    }

    public async Task<DownloaderResult?> DownloadAsync(
        DownloaderRequest request,
        IDownloaderHost host,
        CancellationToken ct = default)
    {
        if (!TryParseVideoUrl(request.Url, out var canonicalUrl, out var slug))
            throw new InvalidOperationException($"Unsupported GayForFans URL: {request.Url}");

        var client = CreateHttpClient();
        host.ReportProgress(5.0, "Fetching GayForFans video page...");
        var doc = await RequestExecutor.FetchDocumentAsync(client, new Uri(canonicalUrl), AccessOperation.Metadata, ct);
        var html = doc.Body;
        var parsed = ParsePage(html, canonicalUrl, slug);

        if (string.IsNullOrWhiteSpace(parsed.PlaybackUrl))
            throw new InvalidOperationException($"Could not locate GayForFans playback endpoint on {canonicalUrl}");

        host.ReportProgress(10.0, "Requesting GayForFans playback token...");
        var streamUrl = await RequestPlaybackStreamUrlAsync(client, parsed.PlaybackUrl, canonicalUrl, ct);
        if (string.IsNullOrWhiteSpace(streamUrl))
            throw new InvalidOperationException($"GayForFans playback endpoint returned no stream URL for {canonicalUrl}");

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Referer"] = "https://gayforfans.com/",
            ["Origin"] = "https://gayforfans.com"
        };

        var safeBase = DownloaderUtilities.SanitizeFileName(parsed.Title, $"gayforfans-{parsed.Code}");

        host.ReportProgress(15.0, "Fetching HLS playlist...");
        var playlistText = await FetchStringAsync(client, streamUrl, headers, ct);
        var segments = ParseHlsSegments(playlistText, streamUrl);
        if (segments.Count == 0)
            throw new InvalidOperationException($"GayForFans HLS playlist contained no segments: {streamUrl}");

        Directory.CreateDirectory(host.TempDirectory);
        var tsFileName = safeBase + ".ts";
        var tsPath = Path.Combine(host.TempDirectory, tsFileName);

        await using (var output = new FileStream(tsPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
        {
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
                LocalPath: tsPath,
                OriginalFilename: tsFileName,
                InlineVideoMetadata: parsed.Metadata),
            host,
            FfmpegLocator.Resolve(_configuration, ExtensionId),
            ct);
    }

    internal static bool TryParseVideoUrl(string? url, out string canonicalUrl, out string slug)
    {
        canonicalUrl = string.Empty;
        slug = string.Empty;
        if (!DownloaderUtilities.IsHttpUrl(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        if (!DownloaderUtilities.IsHost(uri, "gayforfans.com"))
            return false;

        var m = VideoPathRegex.Match(uri.AbsolutePath);
        if (!m.Success)
            return false;

        slug = m.Groups["slug"].Value;
        canonicalUrl = $"https://gayforfans.com/video/{slug}";
        return true;
    }

    internal static ParsedGayforfansPage ParsePage(string html, string canonicalUrl, string slug)
    {
        var structured = ScraperUtilities.ExtractStructuredMetadata(html, DefaultStudioName);

        var publicId = DataPublicIdRegex.Match(html) is { Success: true } idMatch
            ? idMatch.Groups["id"].Value
            : slug;

        var playbackUrl = DataPlaybackRegex.Match(html) is { Success: true } pbMatch
            ? WebUtility.HtmlDecode(pbMatch.Groups["url"].Value)
            : !string.IsNullOrWhiteSpace(publicId) && publicId != slug
                ? $"https://gayforfans.com/videos/{publicId}/playback"
                : null;

        var structuredTitle = !string.Equals(structured.Title, DefaultStudioName, StringComparison.OrdinalIgnoreCase)
            ? structured.Title
            : null;

        var rawTitle = DownloaderUtilities.ExtractMetaContent(html, "og:title")
            ?? structuredTitle
            ?? DownloaderUtilities.ExtractHtmlTitle(html)
            ?? DownloaderUtilities.DeriveTitleFromUrl(canonicalUrl, "GayForFans Video");

        var title = TitleSuffixRegex.Replace(rawTitle, string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(title))
            title = rawTitle.Trim();

        var tags = new List<string>(structured.TagNames);
        foreach (Match m in CategoryLinkRegex.Matches(html))
        {
            var text = ScraperUtilities.CleanText(DownloaderUtilities.CleanHtmlFragment(m.Groups["text"].Value));
            if (string.IsNullOrWhiteSpace(text) || text.StartsWith("See all", StringComparison.OrdinalIgnoreCase))
                continue;
            tags.Add(text);
        }

        var metadata = new ScrapedVideoDto
        {
            Title = title,
            Code = publicId,
            Date = structured.Date,
            Details = structured.Description,
            ImageUrl = structured.ImageUrl ?? DownloaderUtilities.ExtractMetaContent(html, "og:image"),
            StudioName = DefaultStudioName,
            PerformerNames = ScraperUtilities.DeduplicateStrings(structured.PerformerNames),
            TagNames = ScraperUtilities.DeduplicateStrings(tags),
            Urls = [canonicalUrl]
        };

        return new ParsedGayforfansPage(title, publicId, playbackUrl, metadata);
    }

    internal static List<string> ParseHlsSegments(string playlistText, string playlistUrl)
    {
        var segments = new List<string>();
        if (string.IsNullOrWhiteSpace(playlistText) || !Uri.TryCreate(playlistUrl, UriKind.Absolute, out var baseUri))
            return segments;

        foreach (var line in playlistText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line.StartsWith('#'))
                continue;
            if (Uri.TryCreate(baseUri, line, out var segUri))
                segments.Add(segUri.AbsoluteUri);
        }

        return segments;
    }

    private static async Task<string?> RequestPlaybackStreamUrlAsync(
        HttpClient client,
        string playbackUrl,
        string refererUrl,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, playbackUrl);
        req.Headers.UserAgent.ParseAdd(DownloaderUtilities.DefaultUserAgent);
        req.Headers.TryAddWithoutValidation("Referer", refererUrl);
        req.Headers.TryAddWithoutValidation("Origin", "https://gayforfans.com");
        req.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
        req.Headers.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
        req.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "empty");
        req.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "cors");
        req.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-origin");
        req.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");

        using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct);
        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("src", out var srcEl) && srcEl.ValueKind == JsonValueKind.String)
            return srcEl.GetString();
        return null;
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

    internal sealed record ParsedGayforfansPage(
        string Title,
        string Code,
        string? PlaybackUrl,
        ScrapedVideoDto Metadata);
}
