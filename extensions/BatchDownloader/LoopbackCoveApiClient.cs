using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cove.Core.Auth;
using Cove.Core.DTOs;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

namespace BatchDownloader;

public sealed record BatchPreflightResultDto(bool IsDuplicate, string? DuplicateReason);

public sealed record BatchGenerateOptionsDto
{
    public bool Thumbnails { get; init; }
    public bool Previews { get; init; }
    public bool Sprites { get; init; }
    public bool Phashes { get; init; }
    public bool Md5 { get; init; }

    [JsonIgnore]
    public bool HasAnyEnabled => Thumbnails || Previews || Sprites || Phashes || Md5;
}

internal sealed class LoopbackCoveApiClient : IDisposable
{
    internal static readonly string[] ScopedLoopbackPermissions =
    [
        "system.read",
        "videos.read",
        "videos.write",
        "videos.scrape",
        "tags.write",
        "performers.write",
        "studios.write",
        "jobs.run",
    ];

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly Func<IServiceProvider, CancellationToken, Task<string?>>? _tokenOverride;

    private Guid? _activeTokenId;
    private string? _activeRawToken;
    private DateTimeOffset _activeTokenExpiresAt = DateTimeOffset.MinValue;

    public LoopbackCoveApiClient()
        : this(new HttpClient { Timeout = TimeSpan.FromSeconds(45) }, ownsHttpClient: true, tokenOverride: null)
    {
    }

    internal LoopbackCoveApiClient(
        HttpMessageHandler handler,
        Uri? baseAddress = null,
        Func<IServiceProvider, CancellationToken, Task<string?>>? tokenOverride = null)
        : this(new HttpClient(handler) { BaseAddress = baseAddress ?? new Uri("http://127.0.0.1:5073"), Timeout = TimeSpan.FromSeconds(45) },
               ownsHttpClient: true,
               tokenOverride: tokenOverride)
    {
    }

    private LoopbackCoveApiClient(
        HttpClient http,
        bool ownsHttpClient,
        Func<IServiceProvider, CancellationToken, Task<string?>>? tokenOverride)
    {
        _http = http;
        _ownsHttpClient = ownsHttpClient;
        _tokenOverride = tokenOverride;
    }

    public async Task<(bool MatchedScraper, bool Applied, string? Detail)> TryApplyScraperMetadataAsync(
        IServiceProvider sp,
        int videoId,
        string candidateUrl,
        bool hasPreselectedStudio,
        bool createMissingTags,
        bool createMissingPerformers,
        bool createMissingStudio,
        bool markOrganized,
        bool hydratePerformers,
        CancellationToken ct)
    {
        var baseUri = ResolveLoopbackBaseUri(sp);

        // Verify a scoped loopback token is available (fail closed if no Admin/Owner user exists)
        var token = await GetOrMintTokenAsync(sp, forceRefresh: false, ct);
        if (string.IsNullOrEmpty(token))
            return (false, false, "Skipped metadata: no active Admin/Owner user available to mint a scoped loopback token.");

        // 1. Fetch available video scrapers and rank URL-capable match
        var scrapers = await SendJsonAsync<List<ScraperSummaryDto>>(
            sp, baseUri, HttpMethod.Get, "/api/system/scrapers", payload: null, ct);

        if (scrapers == null || scrapers.Count == 0)
            return (false, false, null);

        var matchedScraper = ResolveBestUrlScraper(candidateUrl, scrapers);
        if (matchedScraper == null)
            return (false, false, null);

        // 2. Inspect current video state to preserve non-empty fields
        var video = await SendJsonAsync<VideoSnapshotDto>(
            sp, baseUri, HttpMethod.Get, $"/api/videos/{videoId}", payload: null, ct);
        if (video == null)
            return (true, false, "Video not found after import.");

        // 3. Create scrape attempt
        var attempt = await SendJsonAsync<ScrapeAttemptDto>(
            sp,
            baseUri,
            HttpMethod.Post,
            "/api/scrape-attempts",
            new
            {
                scraperId = matchedScraper.Id,
                entityType = "video",
                entityId = videoId,
                inputKind = "url",
                url = candidateUrl,
                name = (string?)null,
                fragment = (object?)null
            },
            ct);

        if (attempt == null)
            return (true, false, $"{matchedScraper.Name} returned no scrape attempt.");

        if (string.Equals(attempt.Status, "failure", StringComparison.OrdinalIgnoreCase))
            return (true, false, attempt.Error ?? $"{matchedScraper.Name} found no match.");

        // 4. Build replaceFields + collectionModes (matching BatchScraper if_empty / merge semantics)
        var replaceFields = new List<string>();
        if (IsTitleBlankOrRawFilename(video))
            replaceFields.Add("title");
        if (string.IsNullOrWhiteSpace(video.Date))
            replaceFields.Add("date");
        if (string.IsNullOrWhiteSpace(video.Details))
            replaceFields.Add("details");
        if (string.IsNullOrWhiteSpace(video.Code))
            replaceFields.Add("code");
        if (string.IsNullOrWhiteSpace(video.Director))
            replaceFields.Add("director");
        if (string.IsNullOrWhiteSpace(video.ImagePath))
            replaceFields.Add("image");

        var hasExistingStudio = video.StudioId.HasValue || !string.IsNullOrWhiteSpace(video.StudioName);
        var studioMode = hasPreselectedStudio || hasExistingStudio ? "skip" : "replace";

        var collectionModes = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["performers"] = "merge",
            ["tags"] = "merge",
            ["studio"] = studioMode,
            ["urls"] = "merge"
        };

        await SendJsonAsync<object>(
            sp,
            baseUri,
            HttpMethod.Post,
            $"/api/scrape-attempts/{attempt.Id}/apply",
            new
            {
                replaceFields,
                collectionModes,
                createMissingTags,
                createMissingPerformers,
                createMissingStudio,
                markOrganized,
                hydratePerformers,
                selectedCandidateIndex = 0
            },
            ct);

        return (true, true, matchedScraper.Name);
    }

    public async Task TriggerGenerateAsync(
        IServiceProvider sp,
        IReadOnlyList<int> videoIds,
        BatchGenerateOptionsDto options,
        CancellationToken ct)
    {
        if (videoIds.Count == 0 || !options.HasAnyEnabled)
            return;

        var baseUri = ResolveLoopbackBaseUri(sp);
        await SendJsonAsync<object>(
            sp,
            baseUri,
            HttpMethod.Post,
            "/api/metadata/generate",
            new
            {
                thumbnails = options.Thumbnails,
                previews = options.Previews,
                sprites = options.Sprites,
                phashes = options.Phashes,
                md5 = options.Md5,
                videoIds
            },
            ct);
    }

    public async Task RevokeActiveTokenAsync(IServiceProvider? sp)
    {
        Guid? tokenId;
        await _tokenLock.WaitAsync(CancellationToken.None);
        try
        {
            tokenId = _activeTokenId;
            _activeTokenId = null;
            _activeRawToken = null;
            _activeTokenExpiresAt = DateTimeOffset.MinValue;
        }
        finally
        {
            _tokenLock.Release();
        }

        if (tokenId.HasValue && sp != null)
        {
            try
            {
                var tokenService = sp.GetService<ITokenService>();
                if (tokenService != null)
                    await tokenService.RevokeApiTokenAsync(tokenId.Value, CovePrincipal.System(), CancellationToken.None);
            }
            catch
            {
                // Best-effort revocation
            }
        }
    }

    public async Task<List<ScraperSummaryDto>?> ListScrapersAsync(IServiceProvider sp, CancellationToken ct)
    {
        var baseUri = ResolveLoopbackBaseUri(sp);
        return await SendJsonAsync<List<ScraperSummaryDto>>(
            sp, baseUri, HttpMethod.Get, "/api/system/scrapers", payload: null, ct);
    }

    public async Task<BatchPreflightResultDto> TryPreflightAsync(
        IServiceProvider? sp,
        string url,
        string? entity,
        CancellationToken ct)
    {
        if (sp == null || string.IsNullOrWhiteSpace(url))
            return new BatchPreflightResultDto(false, null);

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));
            var baseUri = ResolveLoopbackBaseUri(sp);
            var res = await SendJsonAsync<BatchPreflightResultDto>(
                sp,
                baseUri,
                HttpMethod.Post,
                "/api/system/downloaders/preflight",
                new { url, entity = string.IsNullOrWhiteSpace(entity) ? "Video" : entity },
                timeoutCts.Token);
            return res ?? new BatchPreflightResultDto(false, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return new BatchPreflightResultDto(false, null);
        }
    }

    internal static ScraperSummaryDto? ResolveBestUrlScraper(string url, IReadOnlyList<ScraperSummaryDto> scrapers)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        ScraperSummaryDto? best = null;
        var bestStrength = -1;

        foreach (var scraper in scrapers)
        {
            if (!string.Equals(scraper.EntityType, "video", StringComparison.OrdinalIgnoreCase))
                continue;

            var supportsUrl = scraper.SupportedScrapes != null
                && scraper.SupportedScrapes.Any(s => string.Equals(s, "url", StringComparison.OrdinalIgnoreCase));
            if (!supportsUrl)
                continue;

            var strength = ComputeMatchStrength(url, scraper);
            if (strength > bestStrength)
            {
                bestStrength = strength;
                best = scraper;
            }
        }

        return best;
    }

    private static int ComputeMatchStrength(string url, ScraperSummaryDto scraper)
    {
        var best = -1;
        if (scraper.Urls != null)
        {
            foreach (var pattern in scraper.Urls)
            {
                if (UrlMatchesPattern(url, pattern))
                    best = Math.Max(best, pattern.Trim().Length);
            }
        }

        if (scraper.PreferenceSites != null)
        {
            foreach (var site in scraper.PreferenceSites)
            {
                if (UrlMatchesPreferenceSite(url, site))
                    best = Math.Max(best, site.Trim().Length);
            }
        }

        return best;
    }

    private static bool UrlMatchesPattern(string url, string? pattern)
    {
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(pattern))
            return false;

        var loweredUrl = url.Trim().ToLowerInvariant();
        var loweredPattern = pattern.Trim().ToLowerInvariant();
        if (IsCatchAllPattern(loweredPattern))
            return false;

        if (!loweredPattern.Contains('*'))
            return loweredUrl.Contains(loweredPattern, StringComparison.Ordinal);

        var fragments = loweredPattern.Split('*', StringSplitOptions.RemoveEmptyEntries);
        if (fragments.Length == 0)
            return false;

        var index = 0;
        foreach (var fragment in fragments)
        {
            var found = loweredUrl.IndexOf(fragment, index, StringComparison.Ordinal);
            if (found < 0)
                return false;
            index = found + fragment.Length;
        }
        return true;
    }

    private static bool IsCatchAllPattern(string pattern)
    {
        var rest = pattern.Trim().ToLowerInvariant();
        foreach (var scheme in new[] { "https://", "http://", "//" })
        {
            if (rest.StartsWith(scheme, StringComparison.Ordinal))
            {
                rest = rest[scheme.Length..];
                break;
            }
        }
        return rest.Length == 0 || rest.All(ch => ch is '*' or '/' or '.' or ':');
    }

    private static bool UrlMatchesPreferenceSite(string url, string? site)
    {
        if (string.IsNullOrWhiteSpace(site))
            return false;
        var normalizedSite = NormalizeHost(site);
        if (string.IsNullOrEmpty(normalizedSite) || normalizedSite == "*")
            return false;
        var host = NormalizeHost(url);
        return !string.IsNullOrEmpty(host) && (host == normalizedSite || host.EndsWith("." + normalizedSite, StringComparison.Ordinal));
    }

    private static string NormalizeHost(string raw)
    {
        var trimmed = raw.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(trimmed))
            return string.Empty;
        if (!trimmed.Contains("://", StringComparison.Ordinal))
            trimmed = "https://" + trimmed;
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return TrimHostPrefix(uri.Host);
        return TrimHostPrefix(raw.Trim().ToLowerInvariant().Split('/', '?', '#', '*')[0]);
    }

    private static string TrimHostPrefix(string host)
    {
        var h = host.ToLowerInvariant();
        while (h.StartsWith("*.", StringComparison.Ordinal) || h.StartsWith("www.", StringComparison.Ordinal))
            h = h.StartsWith("*.", StringComparison.Ordinal) ? h[2..] : h[4..];
        return h;
    }

    private static bool IsTitleBlankOrRawFilename(VideoSnapshotDto video)
    {
        var title = video.Title?.Trim();
        if (string.IsNullOrEmpty(title))
            return true;

        var basename = video.Files?.FirstOrDefault()?.Basename?.Trim();
        if (string.IsNullOrEmpty(basename))
            return false;

        var lowerTitle = title.ToLowerInvariant();
        var lowerBase = basename.ToLowerInvariant();
        var stem = Path.GetFileNameWithoutExtension(lowerBase);
        return lowerTitle == lowerBase || lowerTitle == stem;
    }

    private async Task<T?> SendJsonAsync<T>(
        IServiceProvider sp,
        Uri baseUri,
        HttpMethod method,
        string relativePath,
        object? payload,
        CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var token = await GetOrMintTokenAsync(sp, forceRefresh: attempt > 0, ct);
            using var req = new HttpRequestMessage(method, new Uri(baseUri, relativePath));
            if (!string.IsNullOrWhiteSpace(token))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (payload != null)
                req.Content = JsonContent.Create(payload, options: JsonOpts);

            using var res = await _http.SendAsync(req, ct);
            if (res.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
                continue;

            if (!res.IsSuccessStatusCode)
            {
                var errText = await res.Content.ReadAsStringAsync(ct);
                throw new InvalidOperationException(
                    $"Cove API {method} {relativePath} returned {(int)res.StatusCode}: {Truncate(errText, 240)}");
            }

            if (res.Content.Headers.ContentLength == 0)
                return default;

            var body = await res.Content.ReadAsStringAsync(ct);
            if (string.IsNullOrWhiteSpace(body))
                return default;

            return JsonSerializer.Deserialize<T>(body, JsonOpts);
        }

        return default;
    }

    private async Task<string?> GetOrMintTokenAsync(IServiceProvider sp, bool forceRefresh, CancellationToken ct)
    {
        if (_tokenOverride != null)
            return await _tokenOverride(sp, ct);

        await _tokenLock.WaitAsync(ct);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (!forceRefresh && !string.IsNullOrEmpty(_activeRawToken) && _activeTokenExpiresAt > now.AddMinutes(10))
                return _activeRawToken;

            var tokenService = sp.GetService<ITokenService>();
            var userService = sp.GetService<IUserService>();
            if (tokenService == null || userService == null)
                return null;

            var users = await userService.ListAsync(ct);
            // Cove 1.9.0+ creates a passwordless Owner account at first start that cannot authenticate tokens
            // until a password is set; prefer an Admin/Owner account with a password configured.
            var eligibleAdmins = users
                .Where(u => u.IsActive && !u.IsLocked && !u.IsSystem &&
                    u.Roles.Any(r => r.Equals("Owner", StringComparison.OrdinalIgnoreCase) || r.Equals("Admin", StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(u => u.HasPassword)
                .ToList();
            var adminUser = eligibleAdmins.FirstOrDefault(u => u.HasPassword) ?? eligibleAdmins.FirstOrDefault();
            if (adminUser == null || !adminUser.HasPassword)
                return null;

            if (_activeTokenId.HasValue)
            {
                try { await tokenService.RevokeApiTokenAsync(_activeTokenId.Value, CovePrincipal.System(), ct); }
                catch { /* ignore */ }
            }

            var expires = now.AddHours(6).UtcDateTime;
            try
            {
                var issued = await tokenService.CreateApiTokenAsync(
                    adminUser.Id,
                    "batch-downloader-ephemeral",
                    ScopedLoopbackPermissions,
                    expires,
                    CovePrincipal.System(),
                    ct);

                _activeTokenId = issued.Id;
                _activeRawToken = issued.PlaintextToken;
                _activeTokenExpiresAt = new DateTimeOffset(expires, TimeSpan.Zero);
                return _activeRawToken;
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    internal Uri ResolveLoopbackBaseUri(IServiceProvider sp)
    {
        if (_http.BaseAddress != null && _http.BaseAddress.IsLoopback)
            return _http.BaseAddress;

        var addresses = sp.GetService<IServer>()?.Features.Get<IServerAddressesFeature>()?.Addresses;
        if (addresses != null)
        {
            foreach (var raw in addresses)
            {
                var candidate = raw
                    .Replace("://0.0.0.0:", "://127.0.0.1:", StringComparison.OrdinalIgnoreCase)
                    .Replace("://[::]:", "://127.0.0.1:", StringComparison.OrdinalIgnoreCase)
                    .Replace("://*:", "://127.0.0.1:", StringComparison.OrdinalIgnoreCase)
                    .Replace("://+:", "://127.0.0.1:", StringComparison.OrdinalIgnoreCase);

                if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri) && uri.IsLoopback)
                    return uri;
            }
        }

        return new Uri("http://127.0.0.1:5073");
    }

    private static string Truncate(string text, int maxLen)
        => string.IsNullOrEmpty(text) ? string.Empty : (text.Length <= maxLen ? text : text[..maxLen]);

    public void Dispose()
    {
        if (_ownsHttpClient)
            _http.Dispose();
        _tokenLock.Dispose();
    }

    private sealed record VideoFileSnapshotDto(string? Basename);
    private sealed record VideoSnapshotDto(
        int Id,
        string? Title,
        string? Date,
        string? Details,
        string? Code,
        string? Director,
        string? ImagePath,
        int? StudioId,
        string? StudioName,
        List<VideoFileSnapshotDto>? Files);
}
