using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cove.Core.DTOs;
using Cove.Plugins;
using KariDownloads.Shared.Access;
using Microsoft.Extensions.DependencyInjection;

namespace KariDownloads.Shared;

internal enum SiteBarrierKind
{
    None,
    RateLimited,
    ChallengeRequired,
    LoginRequired,
    AgeConfirmationRequired
}

internal sealed class SiteBarrierException(
    string siteKey,
    SiteBarrierKind kind,
    string message,
    DateTimeOffset? retryAfter = null)
    : InvalidOperationException(message)
{
    public string SiteKey { get; } = siteKey;
    public SiteBarrierKind Kind { get; } = kind;
    public DateTimeOffset? RetryAfter { get; } = retryAfter;
}

internal sealed record BridgedSiteSession(
    string SiteKey,
    string CookieHeader,
    string? UserAgent,
    string? NetscapeCookiesText,
    DateTimeOffset? ExpiresAt,
    bool IsExpired);

internal sealed record BridgedBarrierReport(
    string SiteKey,
    string State,
    string Message,
    DateTimeOffset? RetryAt);

/// <summary>
/// Cross-extension bridge built on BCL <see cref="Func{T1,T2,T3,TResult}"/> delegates via
/// <see cref="IExtensionServiceExchange"/> so separate extension AssemblyLoadContexts share:
/// 1. Per-host request pacing &amp; firewall block state (SiteRequestGate),
/// 2. A short-lived (2 min) GET HTML cache to eliminate downloader/scraper double-fetches,
/// 3. An ephemeral (10 min) InlineVideoMetadata cache for sites without URL scrapers, and
/// 4. Scoped pushed site sessions &amp; barrier status reporting.
/// </summary>
internal static class KariDownloadsBridge
{
    private const string PingOperation = "kari.bridge.ping";
    private const string PingResponse = "karinauts.tools.batch-downloader.v1";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static IExtensionServiceExchange? _exchange;
    private static readonly KariDownloadsBridgeHub FallbackHub = new(clock: () => SiteRequestGate.Clock());

    public static void AttachServices(IServiceProvider? services)
    {
        var exchange = services?.GetService<IExtensionServiceExchange>();
        if (exchange != null)
            _exchange = exchange;
    }

    internal static void DetachExchangeForTests() => _exchange = null;

    public static string? NormalizeSiteKey(string? urlOrHost)
    {
        if (string.IsNullOrWhiteSpace(urlOrHost))
            return null;

        var raw = urlOrHost.Trim();
        string host;
        if (Uri.TryCreate(raw, UriKind.Absolute, out var uri))
        {
            host = uri.Host;
        }
        else if (Uri.TryCreate("https://" + raw, UriKind.Absolute, out var synthetic))
        {
            host = synthetic.Host;
        }
        else
        {
            return null;
        }

        host = host.Trim().ToLowerInvariant();
        while (host.StartsWith("www.", StringComparison.Ordinal))
            host = host[4..];

        if (host == "boyfriendtv.com" || host.EndsWith(".boyfriendtv.com", StringComparison.Ordinal) ||
            host == "boyfriend.tv" || host.EndsWith(".boyfriend.tv", StringComparison.Ordinal))
            return "boyfriend.tv";

        if (host == "thisvid.com" || host.EndsWith(".thisvid.com", StringComparison.Ordinal))
            return "thisvid.com";

        if (host == "x.com" || host.EndsWith(".x.com", StringComparison.Ordinal) ||
            host == "twitter.com" || host.EndsWith(".twitter.com", StringComparison.Ordinal))
            return "x.com";

        if (host == "justthegays.tv" || host.EndsWith(".justthegays.tv", StringComparison.Ordinal))
            return "justthegays.tv";

        if (host == "justthegays.com" || host.EndsWith(".justthegays.com", StringComparison.Ordinal))
            return "justthegays.com";

        if (host == "gaysbeinggay.com" || host.EndsWith(".gaysbeinggay.com", StringComparison.Ordinal))
            return "gaysbeinggay.com";

        if (host == "gay0day.com" || host.EndsWith(".gay0day.com", StringComparison.Ordinal))
            return "gay0day.com";

        if (host == "gayfappy.com" || host.EndsWith(".gayfappy.com", StringComparison.Ordinal))
            return "gayfappy.com";

        if (host == "gayporntube.com" || host.EndsWith(".gayporntube.com", StringComparison.Ordinal))
            return "gayporntube.com";

        if (host == "xvideos.com" || host.EndsWith(".xvideos.com", StringComparison.Ordinal) ||
            host == "xvideos2.com" || host.EndsWith(".xvideos2.com", StringComparison.Ordinal) ||
            host == "xvideos3.com" || host.EndsWith(".xvideos3.com", StringComparison.Ordinal) ||
            host == "xvideos4.com" || host.EndsWith(".xvideos4.com", StringComparison.Ordinal) ||
            host == "xvideos5.com" || host.EndsWith(".xvideos5.com", StringComparison.Ordinal) ||
            host == "xvideos.es" || host.EndsWith(".xvideos.es", StringComparison.Ordinal) ||
            host == "xvideos.red" || host.EndsWith(".xvideos.red", StringComparison.Ordinal) ||
            host == "xvideos-cdn.com" || host.EndsWith(".xvideos-cdn.com", StringComparison.Ordinal))
            return "xvideos.com";

        return host;
    }

    public static string StripFragment(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return string.Empty;

        var hashIdx = url.IndexOf('#');
        return hashIdx >= 0 ? url[..hashIdx] : url;
    }

    public static string ComputeCookieHash(IReadOnlyDictionary<string, string>? headers)
    {
        if (headers == null)
            return string.Empty;

        foreach (var (key, value) in headers)
        {
            if (string.Equals(key, "Cookie", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(value))
            {
                var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value.Trim()));
                return Convert.ToHexString(hash)[..16];
            }
        }

        return string.Empty;
    }

    private static async Task<string?> InvokeAsync(string operation, object? payload, CancellationToken ct)
    {
        var json = payload == null ? null : JsonSerializer.Serialize(payload, JsonOpts);
        var exchange = _exchange;
        if (exchange != null)
        {
            var delegates = exchange.GetAll<Func<string, string?, CancellationToken, Task<string?>>>();
            foreach (var candidate in delegates)
            {
                try
                {
                    var pong = await candidate(PingOperation, null, ct);
                    if (string.Equals(pong, PingResponse, StringComparison.Ordinal))
                        return await candidate(operation, json, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    // Ignore non-matching or unloaded extension delegates
                }
            }
        }

        return await FallbackHub.HandleAsync(operation, json, ct);
    }

    public static async Task<BridgedSiteSession?> TryGetSiteSessionAsync(string urlOrHost, CancellationToken ct)
    {
        var siteKey = NormalizeSiteKey(urlOrHost);
        if (string.IsNullOrWhiteSpace(siteKey))
            return null;

        try
        {
            var res = await InvokeAsync("session.get", new { siteKey }, ct);
            if (string.IsNullOrWhiteSpace(res))
                return null;

            var session = JsonSerializer.Deserialize<BridgedSiteSession>(res, JsonOpts);
            if (session == null || session.IsExpired || string.IsNullOrWhiteSpace(session.CookieHeader))
                return null;

            return session;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    public static async Task ReportBarrierAsync(
        string urlOrHost,
        SiteBarrierKind kind,
        string message,
        DateTimeOffset? retryAt,
        CancellationToken ct)
    {
        var siteKey = NormalizeSiteKey(urlOrHost);
        if (string.IsNullOrWhiteSpace(siteKey))
            return;

        var state = kind switch
        {
            SiteBarrierKind.ChallengeRequired => "CHALLENGE_REQUIRED",
            SiteBarrierKind.LoginRequired => "LOGIN_REQUIRED",
            SiteBarrierKind.AgeConfirmationRequired => "AGE_CONFIRMATION_REQUIRED",
            SiteBarrierKind.RateLimited => "RATE_LIMITED",
            _ => "READY"
        };

        try
        {
            await InvokeAsync("session.barrier", new BridgedBarrierReport(siteKey, state, message, retryAt), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Best-effort reporting
        }
    }

    public static async Task RecordInlineVideoMetadataAsync(
        ScrapedVideoDto metadata,
        CancellationToken ct,
        string? exactRequestUrl = null)
    {
        if (metadata == null)
            return;

        var keys = new List<string>();
        if (!string.IsNullOrWhiteSpace(exactRequestUrl))
        {
            var trimmedExact = exactRequestUrl.Trim();
            keys.Add(trimmedExact);
            if (!trimmedExact.Contains("#cove-media=", StringComparison.OrdinalIgnoreCase))
            {
                var noFrag = StripFragment(trimmedExact);
                if (!string.Equals(noFrag, trimmedExact, StringComparison.Ordinal))
                    keys.Add(noFrag);
            }
        }
        else if (metadata.Urls != null)
        {
            foreach (var u in metadata.Urls)
            {
                if (string.IsNullOrWhiteSpace(u))
                    continue;
                var trimmed = u.Trim();
                keys.Add(trimmed);
                if (!trimmed.Contains("#cove-media=", StringComparison.OrdinalIgnoreCase))
                {
                    var noFrag = StripFragment(trimmed);
                    if (!string.Equals(noFrag, trimmed, StringComparison.Ordinal))
                        keys.Add(noFrag);
                }
            }
        }

        if (keys.Count == 0)
            return;

        try
        {
            await InvokeAsync("inline.put", new { urls = keys.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), metadata }, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Best-effort bridge cache
        }
    }

    internal static async Task<RequestSessionContext?> GetSessionHeadersForUriAsync(
        Uri targetUri,
        AccessOperation operation,
        CancellationToken ct,
        string ownerScope = AccessOwner.DefaultDesktopScope)
    {
        if (targetUri == null || !targetUri.IsAbsoluteUri)
            return null;

        try
        {
            var res = await InvokeAsync("session.headers.v2", new
            {
                ownerScope,
                targetUrl = targetUri.AbsoluteUri,
                operation = operation.ToString()
            }, ct);
            if (string.IsNullOrWhiteSpace(res))
                return null;

            var ctx = JsonSerializer.Deserialize<RequestSessionContext>(res, JsonOpts);
            if (ctx == null || (string.IsNullOrWhiteSpace(ctx.CookieHeader) && string.IsNullOrWhiteSpace(ctx.UserAgent)))
                return null;

            return ctx;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    internal static async Task<string?> GetSessionNetscapeForSiteAsync(
        string siteKey,
        IReadOnlyCollection<string> approvedDomains,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(siteKey))
            return null;

        try
        {
            var res = await InvokeAsync("session.netscape.v2", new
            {
                siteKey,
                approvedDomains = approvedDomains.ToArray()
            }, ct);
            if (string.IsNullOrWhiteSpace(res))
                return null;

            var parsed = JsonSerializer.Deserialize<NetscapeExportResponse>(res, JsonOpts);
            return parsed?.NetscapeCookiesText;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    internal static async Task<long> GetSiteRevisionAsync(string siteKey, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(siteKey))
            return 0;

        try
        {
            var res = await InvokeAsync("session.revision.v2", new { siteKey }, ct);
            if (string.IsNullOrWhiteSpace(res))
                return 0;
            var parsed = JsonSerializer.Deserialize<SiteRevisionResponse>(res, JsonOpts);
            return parsed?.Revision ?? 0;
        }
        catch
        {
            return 0;
        }
    }

    internal static async Task InvalidateSiteCachesAsync(string siteKey, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(siteKey))
            return;

        try
        {
            await InvokeAsync("session.invalidate.v2", new { siteKey }, ct);
        }
        catch
        {
            // Best-effort invalidation
        }
    }

    public static async Task<ScrapedVideoDto?> TryGetInlineVideoMetadataAsync(IEnumerable<string?> candidateUrls, CancellationToken ct)
    {
        var urls = candidateUrls
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .SelectMany(u => new[] { u!.Trim(), StripFragment(u.Trim()) })
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (urls.Length == 0)
            return null;

        try
        {
            var res = await InvokeAsync("inline.get", new { urls }, ct);
            if (string.IsNullOrWhiteSpace(res))
                return null;
            return JsonSerializer.Deserialize<ScrapedVideoDto>(res, JsonOpts);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    internal static async Task<GateAcquireResponse> AcquireHostGateAsync(
        string host,
        long minIntervalMs,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var res = await InvokeAsync("gate.acquire", new { host, minIntervalMs, nowUtc = now }, ct);
        if (string.IsNullOrWhiteSpace(res))
            return new GateAcquireResponse(true, null, null, null, 0);

        return JsonSerializer.Deserialize<GateAcquireResponse>(res, JsonOpts)
            ?? new GateAcquireResponse(true, null, null, null, 0);
    }

    internal static async Task ReleaseHostGateAsync(
        string host,
        string? leaseId,
        long minIntervalMs,
        DateTimeOffset now,
        DateTimeOffset? blockedUntil,
        string? blockReason,
        CancellationToken ct,
        bool isRateLimit = false)
    {
        await InvokeAsync("gate.release", new
        {
            host,
            leaseId,
            minIntervalMs,
            nowUtc = now,
            blockedUntil,
            blockReason,
            isRateLimit
        }, ct);
    }

    internal static async Task<bool> IsHostGateBlockedAsync(string host, DateTimeOffset now, CancellationToken ct)
    {
        var res = await InvokeAsync("gate.is_blocked", new { host, nowUtc = now }, ct);
        if (string.IsNullOrWhiteSpace(res))
            return false;
        var parsed = JsonSerializer.Deserialize<GateBlockedResponse>(res, JsonOpts);
        return parsed?.Blocked ?? false;
    }

    internal static async Task<string?> TryGetCachedHtmlAsync(string cacheKey, DateTimeOffset now, CancellationToken ct)
    {
        if (_exchange == null)
            return null;

        try
        {
            var res = await InvokeAsync("html.get", new { key = cacheKey, nowUtc = now }, ct);
            if (string.IsNullOrWhiteSpace(res))
                return null;
            var parsed = JsonSerializer.Deserialize<HtmlCacheResponse>(res, JsonOpts);
            return parsed?.Html;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    internal static async Task StoreCachedHtmlAsync(string cacheKey, string html, DateTimeOffset now, CancellationToken ct)
    {
        if (_exchange == null || string.IsNullOrEmpty(html) || html.Length > 1_500_000)
            return;

        try
        {
            await InvokeAsync("html.put", new { key = cacheKey, html, nowUtc = now }, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Ignore cache write errors
        }
    }

    internal static void ResetLocalForTests() => FallbackHub.Reset();

    internal static async Task ResetRemoteForTestsAsync()
    {
        FallbackHub.Reset();
        try
        {
            await InvokeAsync("gate.reset", null, CancellationToken.None);
        }
        catch
        {
            // Ignore if no hub is registered
        }
    }

    internal sealed record GateAcquireResponse(
        bool Allowed,
        string? LeaseId,
        DateTimeOffset? BlockedUntil,
        string? BlockReason,
        long WaitMs);

    private sealed record GateBlockedResponse(bool Blocked);
    private sealed record HtmlCacheResponse(string? Html);
    private sealed record NetscapeExportResponse(string? NetscapeCookiesText);
    private sealed record SiteRevisionResponse(long Revision);
}

internal sealed class KariDownloadsBridgeHub
{
    private static readonly TimeSpan HtmlCacheTtl = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan InlineCacheTtl = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan LeaseTtl = TimeSpan.FromSeconds(60);
    private const int MaxHtmlEntries = 64;
    private const int MaxInlineEntries = 128;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private sealed class HostGateState
    {
        public readonly SemaphoreSlim Lock = new(1, 1);
        public DateTimeOffset NextAllowed = DateTimeOffset.MinValue;
        public DateTimeOffset BlockedUntil = DateTimeOffset.MinValue;
        public string? BlockReason;
        public bool IsRateLimit;
        public string? ActiveLeaseId;
        public DateTimeOffset LeaseAcquiredAt = DateTimeOffset.MinValue;
        public DateTimeOffset LeaseExpiresAt = DateTimeOffset.MinValue;
        public long Generation;
    }

    private sealed record CachedHtmlEntry(string Html, DateTimeOffset ExpiresAt);
    private sealed record CachedInlineEntry(ScrapedVideoDto Metadata, DateTimeOffset ExpiresAt);

    private readonly ConcurrentDictionary<string, HostGateState> _gates = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CachedHtmlEntry> _htmlCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CachedInlineEntry> _inlineCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _siteRevisions = new(StringComparer.OrdinalIgnoreCase);

    private readonly Func<string, CancellationToken, Task<BridgedSiteSession?>>? _sessionLookup;
    private readonly Func<BridgedBarrierReport, CancellationToken, Task>? _barrierReporter;
    private readonly Func<Uri, AccessOperation, CancellationToken, Task<RequestSessionContext?>>? _sessionHeadersLookup;
    private readonly Func<string, IReadOnlyCollection<string>, CancellationToken, Task<string?>>? _netscapeLookup;
    private readonly Func<string, long>? _revisionLookup;
    private readonly Func<DateTimeOffset> _clock;

    public KariDownloadsBridgeHub(
        Func<string, CancellationToken, Task<BridgedSiteSession?>>? sessionLookup = null,
        Func<BridgedBarrierReport, CancellationToken, Task>? barrierReporter = null,
        Func<Uri, AccessOperation, CancellationToken, Task<RequestSessionContext?>>? sessionHeadersLookup = null,
        Func<string, IReadOnlyCollection<string>, CancellationToken, Task<string?>>? netscapeLookup = null,
        Func<string, long>? revisionLookup = null,
        Func<DateTimeOffset>? clock = null)
    {
        _sessionLookup = sessionLookup;
        _barrierReporter = barrierReporter;
        _sessionHeadersLookup = sessionHeadersLookup;
        _netscapeLookup = netscapeLookup;
        _revisionLookup = revisionLookup;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public Func<string, string?, CancellationToken, Task<string?>> AsDelegate() => HandleAsync;

    public void Reset()
    {
        _gates.Clear();
        _htmlCache.Clear();
        _inlineCache.Clear();
        _siteRevisions.Clear();
    }

    public async Task<string?> HandleAsync(string operation, string? jsonPayload, CancellationToken ct)
    {
        switch (operation)
        {
            case "kari.bridge.ping":
                return "karinauts.tools.batch-downloader.v1";

            case "access.capabilities.v2":
                return JsonSerializer.Serialize(new
                {
                    protocolVersion = AccessWire.ProtocolVersion,
                    sessionPush = _sessionHeadersLookup != null || _sessionLookup != null,
                    encryptedPersistence = true,
                    structuredCookies = true,
                    partitionedCookies = "browser-only",
                    sessionHeadersByExactUri = _sessionHeadersLookup != null,
                    supportedSiteKeys = SitePolicyRegistry.SupportedSiteKeys,
                    resolverBackends = new[] { "native", "yt-dlp" },
                    browserWorker = false
                }, JsonOpts);

            case "session.get":
            {
                if (_sessionLookup == null || string.IsNullOrWhiteSpace(jsonPayload))
                    return null;
                using var doc = JsonDocument.Parse(jsonPayload);
                var siteKey = doc.RootElement.TryGetProperty("siteKey", out var sk) ? sk.GetString() : null;
                if (string.IsNullOrWhiteSpace(siteKey))
                    return null;
                var session = await _sessionLookup(siteKey, ct);
                return session == null ? null : JsonSerializer.Serialize(session, JsonOpts);
            }

            case "session.headers.v2":
            {
                if (string.IsNullOrWhiteSpace(jsonPayload))
                    return null;
                var req = JsonSerializer.Deserialize<SessionHeadersRequest>(jsonPayload, JsonOpts);
                if (req == null || !Uri.TryCreate(req.TargetUrl, UriKind.Absolute, out var targetUri))
                    return null;
                if (!Enum.TryParse<AccessOperation>(req.Operation, true, out var op))
                    op = AccessOperation.Page;

                if (_sessionHeadersLookup != null)
                {
                    var ctx = await _sessionHeadersLookup(targetUri, op, ct);
                    return ctx == null ? null : JsonSerializer.Serialize(ctx, JsonOpts);
                }

                if (_sessionLookup != null)
                {
                    var siteKey = KariDownloadsBridge.NormalizeSiteKey(targetUri.IdnHost);
                    if (siteKey == null) return null;
                    var legacy = await _sessionLookup(siteKey, ct);
                    if (legacy == null || legacy.IsExpired) return null;
                    var fallback = new RequestSessionContext(legacy.SiteKey, "legacy", 1, legacy.CookieHeader, legacy.UserAgent, "legacy");
                    return JsonSerializer.Serialize(fallback, JsonOpts);
                }

                return null;
            }

            case "session.netscape.v2":
            {
                if (string.IsNullOrWhiteSpace(jsonPayload))
                    return null;
                var req = JsonSerializer.Deserialize<SessionNetscapeRequest>(jsonPayload, JsonOpts);
                if (req == null || string.IsNullOrWhiteSpace(req.SiteKey))
                    return null;

                if (_netscapeLookup != null)
                {
                    var txt = await _netscapeLookup(req.SiteKey, req.ApprovedDomains ?? [], ct);
                    return txt == null ? null : JsonSerializer.Serialize(new { netscapeCookiesText = txt }, JsonOpts);
                }

                if (_sessionLookup != null)
                {
                    var legacy = await _sessionLookup(req.SiteKey, ct);
                    if (legacy == null || legacy.IsExpired) return null;
                    return JsonSerializer.Serialize(new { netscapeCookiesText = legacy.NetscapeCookiesText }, JsonOpts);
                }

                return null;
            }

            case "session.revision.v2":
            {
                if (string.IsNullOrWhiteSpace(jsonPayload))
                    return null;
                using var doc = JsonDocument.Parse(jsonPayload);
                var siteKey = doc.RootElement.TryGetProperty("siteKey", out var sk) ? sk.GetString() : null;
                if (string.IsNullOrWhiteSpace(siteKey))
                    return JsonSerializer.Serialize(new { revision = 0L }, JsonOpts);
                var rev = _revisionLookup?.Invoke(siteKey) ?? _siteRevisions.GetValueOrDefault(siteKey, 0L);
                return JsonSerializer.Serialize(new { revision = rev }, JsonOpts);
            }

            case "session.invalidate.v2":
            {
                if (string.IsNullOrWhiteSpace(jsonPayload))
                    return null;
                using var doc = JsonDocument.Parse(jsonPayload);
                var siteKey = doc.RootElement.TryGetProperty("siteKey", out var sk) ? sk.GetString() : null;
                if (!string.IsNullOrWhiteSpace(siteKey))
                {
                    var normalizedSiteKey = KariDownloadsBridge.NormalizeSiteKey(siteKey) ?? siteKey;
                    _siteRevisions.AddOrUpdate(normalizedSiteKey, 1L, (_, prev) => prev + 1);
                    _htmlCache.Clear();

                    // Clear any non-rate-limit host gate blocks (e.g. stale challenge/age-gate/login blocks)
                    // when a fresh session is pushed, while preserving active server 429 rate-limit deadlines.
                    foreach (var kv in _gates)
                    {
                        var gateSiteKey = KariDownloadsBridge.NormalizeSiteKey(kv.Key);
                        if (string.Equals(gateSiteKey, normalizedSiteKey, StringComparison.OrdinalIgnoreCase)
                            && !kv.Value.IsRateLimit)
                        {
                            kv.Value.BlockedUntil = DateTimeOffset.MinValue;
                            kv.Value.BlockReason = null;
                        }
                    }
                }
                return null;
            }

            case "session.barrier":
            {
                if (_barrierReporter == null || string.IsNullOrWhiteSpace(jsonPayload))
                    return null;
                var report = JsonSerializer.Deserialize<BridgedBarrierReport>(jsonPayload, JsonOpts);
                if (report != null)
                    await _barrierReporter(report, ct);
                return null;
            }

            case "inline.put":
            {
                if (string.IsNullOrWhiteSpace(jsonPayload))
                    return null;
                var req = JsonSerializer.Deserialize<InlinePutRequest>(jsonPayload, JsonOpts);
                if (req?.Urls == null || req.Metadata == null)
                    return null;

                var now = _clock();
                PruneInlineCache(now);
                var entry = new CachedInlineEntry(req.Metadata, now + InlineCacheTtl);
                foreach (var url in req.Urls)
                {
                    if (!string.IsNullOrWhiteSpace(url))
                        _inlineCache[url] = entry;
                }
                return null;
            }

            case "inline.get":
            {
                if (string.IsNullOrWhiteSpace(jsonPayload))
                    return null;
                var req = JsonSerializer.Deserialize<InlineGetRequest>(jsonPayload, JsonOpts);
                if (req?.Urls == null)
                    return null;

                var now = _clock();
                foreach (var url in req.Urls)
                {
                    if (!string.IsNullOrWhiteSpace(url) &&
                        _inlineCache.TryGetValue(url, out var entry) &&
                        entry.ExpiresAt > now)
                    {
                        return JsonSerializer.Serialize(entry.Metadata, JsonOpts);
                    }
                }
                return null;
            }

            case "html.get":
            {
                if (string.IsNullOrWhiteSpace(jsonPayload))
                    return null;
                var req = JsonSerializer.Deserialize<HtmlGetRequest>(jsonPayload, JsonOpts);
                if (req == null || string.IsNullOrWhiteSpace(req.Key))
                    return null;
                var now = _clock();
                if (_htmlCache.TryGetValue(req.Key, out var entry) && entry.ExpiresAt > now)
                    return JsonSerializer.Serialize(new { html = entry.Html }, JsonOpts);
                _htmlCache.TryRemove(req.Key, out _);
                return null;
            }

            case "html.put":
            {
                if (string.IsNullOrWhiteSpace(jsonPayload))
                    return null;
                var req = JsonSerializer.Deserialize<HtmlPutRequest>(jsonPayload, JsonOpts);
                if (req == null || string.IsNullOrWhiteSpace(req.Key) || string.IsNullOrEmpty(req.Html))
                    return null;
                var now = _clock();
                PruneHtmlCache(now);
                _htmlCache[req.Key] = new CachedHtmlEntry(req.Html, now + HtmlCacheTtl);
                return null;
            }

            case "gate.acquire":
            {
                if (string.IsNullOrWhiteSpace(jsonPayload))
                    return null;
                var req = JsonSerializer.Deserialize<GateAcquireRequest>(jsonPayload, JsonOpts);
                if (req == null || string.IsNullOrWhiteSpace(req.Host))
                    return null;

                var state = _gates.GetOrAdd(req.Host, _ => new HostGateState());
                while (true)
                {
                    // Reclaim expired active lease if an isolated caller hung or crashed without releasing.
                    if (state.Lock.CurrentCount == 0 && state.LeaseExpiresAt <= _clock())
                    {
                        state.ActiveLeaseId = null;
                        state.Generation++;
                        try { state.Lock.Release(); } catch (SemaphoreFullException) { }
                    }

                    var remaining = state.LeaseExpiresAt - _clock();
                    var waitSlice = remaining > TimeSpan.FromMilliseconds(250) && remaining < TimeSpan.FromSeconds(2)
                        ? remaining
                        : TimeSpan.FromSeconds(1);

                    if (await state.Lock.WaitAsync(waitSlice, ct))
                        break;
                }
                try
                {
                    // Compute authoritative clock AFTER waiting on the lock.
                    var now = _clock();
                    if (state.BlockedUntil > now)
                    {
                        state.Lock.Release();
                        return JsonSerializer.Serialize(new KariDownloadsBridge.GateAcquireResponse(
                            false, null, state.BlockedUntil, state.BlockReason, 0), JsonOpts);
                    }

                    var waitMs = Math.Max(0L, (long)Math.Ceiling((state.NextAllowed - now).TotalMilliseconds));
                    var leaseId = Guid.NewGuid().ToString("N");
                    state.ActiveLeaseId = leaseId;
                    state.Generation++;
                    state.LeaseAcquiredAt = now;
                    state.LeaseExpiresAt = now + LeaseTtl;
                    return JsonSerializer.Serialize(new KariDownloadsBridge.GateAcquireResponse(
                        true, leaseId, null, null, waitMs), JsonOpts);
                }
                catch
                {
                    state.Lock.Release();
                    throw;
                }
            }

            case "gate.release":
            {
                if (string.IsNullOrWhiteSpace(jsonPayload))
                    return null;
                var req = JsonSerializer.Deserialize<GateReleaseRequest>(jsonPayload, JsonOpts);
                if (req == null || string.IsNullOrWhiteSpace(req.Host))
                    return null;
                if (!_gates.TryGetValue(req.Host, out var state))
                    return null;

                var now = _clock();
                if (req.BlockedUntil.HasValue && req.BlockedUntil.Value > state.BlockedUntil)
                {
                    state.BlockedUntil = req.BlockedUntil.Value;
                    state.BlockReason = req.BlockReason;
                    state.IsRateLimit = req.IsRateLimit;
                }
                else if (req.IsRateLimit && req.BlockedUntil.HasValue && req.BlockedUntil.Value > now)
                {
                    state.IsRateLimit = true;
                }

                var next = now + TimeSpan.FromMilliseconds(Math.Max(0, req.MinIntervalMs));
                if (next > state.NextAllowed)
                    state.NextAllowed = next;

                if (state.ActiveLeaseId != null &&
                    string.Equals(state.ActiveLeaseId, req.LeaseId, StringComparison.Ordinal) &&
                    state.Lock.CurrentCount == 0)
                {
                    state.ActiveLeaseId = null;
                    state.LeaseExpiresAt = DateTimeOffset.MinValue;
                    state.Lock.Release();
                }
                return null;
            }

            case "gate.is_blocked":
            {
                if (string.IsNullOrWhiteSpace(jsonPayload))
                    return null;
                var req = JsonSerializer.Deserialize<GateBlockedRequest>(jsonPayload, JsonOpts);
                var now = _clock();
                var blocked = req != null
                    && !string.IsNullOrWhiteSpace(req.Host)
                    && _gates.TryGetValue(req.Host, out var state)
                    && state.BlockedUntil > now;
                return JsonSerializer.Serialize(new { blocked }, JsonOpts);
            }

            case "gate.reset":
                Reset();
                return null;

            default:
                return null;
        }
    }

    private void PruneHtmlCache(DateTimeOffset now)
    {
        foreach (var kv in _htmlCache)
        {
            if (kv.Value.ExpiresAt <= now)
                _htmlCache.TryRemove(kv.Key, out _);
        }
        while (_htmlCache.Count >= MaxHtmlEntries)
        {
            var oldest = _htmlCache.OrderBy(k => k.Value.ExpiresAt).FirstOrDefault().Key;
            if (oldest == null || !_htmlCache.TryRemove(oldest, out _))
                break;
        }
    }

    private void PruneInlineCache(DateTimeOffset now)
    {
        foreach (var kv in _inlineCache)
        {
            if (kv.Value.ExpiresAt <= now)
                _inlineCache.TryRemove(kv.Key, out _);
        }
        while (_inlineCache.Count >= MaxInlineEntries)
        {
            var oldest = _inlineCache.OrderBy(k => k.Value.ExpiresAt).FirstOrDefault().Key;
            if (oldest == null || !_inlineCache.TryRemove(oldest, out _))
                break;
        }
    }

    private sealed record InlinePutRequest(string[] Urls, ScrapedVideoDto Metadata);
    private sealed record InlineGetRequest(string[] Urls);
    private sealed record HtmlGetRequest(string Key, DateTimeOffset NowUtc);
    private sealed record HtmlPutRequest(string Key, string Html, DateTimeOffset NowUtc);
    private sealed record GateAcquireRequest(string Host, long MinIntervalMs, DateTimeOffset NowUtc);
    private sealed record GateReleaseRequest(string Host, string? LeaseId, long MinIntervalMs, DateTimeOffset NowUtc, DateTimeOffset? BlockedUntil, string? BlockReason, bool IsRateLimit = false);
    private sealed record GateBlockedRequest(string Host, DateTimeOffset NowUtc);
    private sealed record SessionHeadersRequest(string? OwnerScope, string TargetUrl, string? Operation);
    private sealed record SessionNetscapeRequest(string SiteKey, string[]? ApprovedDomains);
}
