using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cove.Core.DTOs;
using Cove.Plugins;
using Cove.Sdk;
using KariDownloads.Shared;
using KariDownloads.Shared.Access;
using Microsoft.Extensions.DependencyInjection;

namespace XhamsterScraper;

public sealed class XhamsterScraperExtension : CoveExtensionBase, IScraperProvider
{
    public const string ExtensionId = "karinauts.scrapers.xhamster";
    public const string PrimaryScraperId = "karinauts.scrapers.xhamster.video";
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

    private static readonly Regex TitleSuffixRegex = new(
        @"\s*[-|–]\s*xHamster(?:\.com)?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex FallbackSearchLinkRegex = new(
        @"(?is)<a\b[^>]*href\s*=\s*['""](?<href>https?://[^'""]*xhamster[^'""]*/videos/[^'""]+)['""][^>]*>(?<inner>.*?)</a>",
        RegexOptions.Compiled);

    private IServiceProvider? _services;

    public override Task InitializeAsync(IServiceProvider services, CancellationToken ct = default)
    {
        _services = services;
        KariDownloadsBridge.AttachServices(services);
        return Task.CompletedTask;
    }

    public IReadOnlyList<ScraperDescriptor> GetScrapers() =>
    [
        new ScraperDescriptor(
            PrimaryScraperId,
            "xHamster Video",
            ScraperEntity.Video,
            ScraperCapabilities.ByUrl | ScraperCapabilities.ByName,
            [
                "xhamster.com/videos/*",
                "*.xhamster.com/videos/*",
                "xhamster.com/movies/*",
                "*.xhamster.com/movies/*",
                "xh.video/e/*"
            ])
    ];

    public bool IsSupportedUrl(string url) => TryParseVideoUrl(url, out _, out _);

    public async Task<ScrapedVideoDto?> ScrapeVideoAsync(ScraperRequest<VideoScrapeInput> request, CancellationToken ct = default)
    {
        var url = request.Input.Url ?? request.Input.Urls.FirstOrDefault();
        if (!TryParseVideoUrl(url, out var canonicalUrl, out var fallbackId))
            return null;

        if (!IsAllowedHost(canonicalUrl, request.Permissions))
            return null;

        var doc = await RequestExecutor.FetchDocumentAsync(CreateHttpClient(), new Uri(canonicalUrl), AccessOperation.Metadata, ct);
        return ParseVideoHtml(doc.Body, canonicalUrl, fallbackId);
    }

    public async Task<IReadOnlyList<ScrapedVideoDto>> SearchVideosAsync(ScraperRequest<string> request, CancellationToken ct = default)
    {
        var query = ScraperUtilities.CleanText(request.Input);
        if (string.IsNullOrWhiteSpace(query))
            return [];

        var searchUrl = $"https://xhamster.com/search/{Uri.EscapeDataString(query)}";
        if (!IsAllowedHost(searchUrl, request.Permissions))
            return [];

        var doc = await RequestExecutor.FetchDocumentAsync(CreateHttpClient(), new Uri(searchUrl), AccessOperation.Search, ct);
        return ParseSearchResultsHtml(doc.Body);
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

    internal static ScrapedVideoDto ParseVideoHtml(string html, string sourceUrl, string? fallbackId = null)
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
                    studioName ??= GetString(sponsor, "title");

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
                            studioName = name;
                        else if (GetBool(tagObj, "isPornstar") || GetBool(tagObj, "isCreator"))
                            performers.Add(name);
                        else if (GetBool(tagObj, "isCategory") || GetBool(tagObj, "isTag"))
                        {
                            if (!name.Equals("HD Videos", StringComparison.OrdinalIgnoreCase)
                                && !name.Equals("4K Videos", StringComparison.OrdinalIgnoreCase))
                                tags.Add(name);
                        }
                    }
                }
            }
            catch
            {
                // Fall back to OpenGraph / structured metadata.
            }
        }

        var rawTitle = title
            ?? structured.Title
            ?? ScraperUtilities.ExtractMetaContent(html, "og:title")
            ?? DownloaderUtilities.ExtractHtmlTitle(html)
            ?? DownloaderUtilities.DeriveTitleFromUrl(sourceUrl, "xHamster Video");

        var cleanTitle = TitleSuffixRegex.Replace(rawTitle, string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(cleanTitle))
            cleanTitle = rawTitle.Trim();

        var finalCanonical = DownloaderUtilities.IsHttpUrl(canonicalUrl) ? canonicalUrl! : sourceUrl;
        var finalStudio = ScraperUtilities.CleanText(studioName)
            ?? ScraperUtilities.CleanText(authorName)
            ?? DefaultStudioName;

        return new ScrapedVideoDto
        {
            Title = cleanTitle,
            Code = code ?? fallbackId,
            Date = date ?? structured.Date,
            Details = ScraperUtilities.CleanText(details) ?? structured.Description,
            ImageUrl = imageUrl ?? structured.ImageUrl ?? ScraperUtilities.ExtractMetaContent(html, "og:image"),
            StudioName = finalStudio,
            PerformerNames = ScraperUtilities.DeduplicateStrings(performers.Concat(structured.PerformerNames)),
            TagNames = ScraperUtilities.DeduplicateStrings(tags.Concat(structured.TagNames)),
            Urls = [finalCanonical]
        };
    }

    internal static List<ScrapedVideoDto> ParseSearchResultsHtml(string html, int maxResults = 25)
    {
        var results = new List<ScrapedVideoDto>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var initialsJson = ExtractWindowInitialsJson(html);
        if (!string.IsNullOrWhiteSpace(initialsJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(initialsJson);
                if (doc.RootElement.TryGetProperty("searchResult", out var sr)
                    && sr.ValueKind == JsonValueKind.Object
                    && sr.TryGetProperty("videoThumbProps", out var arr)
                    && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in arr.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object)
                            continue;
                        var pageUrl = GetString(item, "pageURL");
                        var title = ScraperUtilities.CleanText(GetString(item, "title"));
                        if (string.IsNullOrWhiteSpace(pageUrl) || string.IsNullOrWhiteSpace(title) || !seen.Add(pageUrl))
                            continue;

                        string? date = null;
                        if (item.TryGetProperty("created", out var cEl) && cEl.ValueKind == JsonValueKind.Number && cEl.TryGetInt64(out var unix) && unix > 0)
                            date = DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

                        results.Add(new ScrapedVideoDto
                        {
                            Title = title,
                            Code = GetIdString(item, "id"),
                            Date = date,
                            ImageUrl = GetString(item, "thumbURL"),
                            StudioName = DefaultStudioName,
                            Urls = [pageUrl]
                        });

                        if (results.Count >= maxResults)
                            return results;
                    }
                }
            }
            catch
            {
                // Fall through to link fallback.
            }
        }

        if (results.Count > 0)
            return results;

        foreach (Match match in FallbackSearchLinkRegex.Matches(html))
        {
            var href = WebUtility.HtmlDecode(match.Groups["href"].Value).Trim();
            if (!seen.Add(href))
                continue;
            var title = ScraperUtilities.CleanText(DownloaderUtilities.CleanHtmlFragment(match.Groups["inner"].Value));
            if (string.IsNullOrWhiteSpace(title))
                continue;

            results.Add(new ScrapedVideoDto
            {
                Title = title,
                StudioName = DefaultStudioName,
                Urls = [href]
            });

            if (results.Count >= maxResults)
                break;
        }

        return results;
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
                inString = true;
            else if (c == '{')
                depth++;
            else if (c == '}')
            {
                depth--;
                if (depth == 0)
                    return html[start..(i + 1)];
            }
        }

        return null;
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

    private static bool IsAllowedHost(string url, ScraperPermissions? permissions)
    {
        if (permissions?.AllowNetworkHosts is not { Count: > 0 } allowed)
            return true;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        foreach (var host in allowed)
        {
            if (host == "*")
                return true;
            var clean = host.Trim().TrimStart('*').TrimStart('.');
            if (uri.Host.Equals(clean, StringComparison.OrdinalIgnoreCase)
                || uri.Host.EndsWith("." + clean, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private HttpClient CreateHttpClient()
    {
        var factory = _services?.GetService<IHttpClientFactory>();
        return factory is not null ? factory.CreateClient(ExtensionId) : ScraperUtilities.CreateFallbackHttpClient();
    }
}
