using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cove.Plugins;
using KariDownloads.Shared;
using KariDownloads.Shared.Access;

namespace BatchDownloader;

public sealed record IncomingSiteCookieDto
{
    public string Name { get; init; } = string.Empty;
    public string Value { get; init; } = string.Empty;
    public string Domain { get; init; } = string.Empty;
    public string Path { get; init; } = "/";
    public bool Secure { get; init; } = true;
    public bool HttpOnly { get; init; }
    public long? ExpiresAt { get; init; }
}

public sealed record PushSiteSessionRequest
{
    public string SiteKey { get; init; } = string.Empty;
    public string? UserAgent { get; init; }
    public List<IncomingSiteCookieDto> Cookies { get; init; } = [];
}

public sealed record CookiePartitionDto(string TopLevelSite, bool? HasCrossSiteAncestor = null);

public sealed record IncomingSiteCookieV2Dto
{
    public string Name { get; init; } = string.Empty;
    public string Value { get; init; } = string.Empty;
    public string Domain { get; init; } = string.Empty;
    public string Path { get; init; } = "/";
    public bool HostOnly { get; init; }
    public bool Secure { get; init; } = true;
    public bool HttpOnly { get; init; }
    public long? ExpiresAt { get; init; }
    public CookiePartitionDto? Partition { get; init; }
}

public sealed record PushSiteSessionV2Request
{
    public int ProtocolVersion { get; init; } = 2;
    public string SiteKey { get; init; } = string.Empty;
    public string? CapturedOrigin { get; init; }
    public string? UserAgent { get; init; }
    public int? RetainHours { get; init; }
    public string? CookiesText { get; init; }
    public List<IncomingSiteCookieV2Dto> Cookies { get; init; } = [];
}

public sealed record ImportNetscapeCookiesRequest
{
    public string CookiesText { get; init; } = string.Empty;
    public string? SiteKey { get; init; }
    public string? UserAgent { get; init; }
    public int? RetainHours { get; init; }
}

public sealed record ImportNetscapeCookiesResultDto(
    IReadOnlyList<SiteSessionStatusV2Dto> Imported,
    int ParsedLines,
    int IgnoredLines);

public sealed record RedactedSiteSessionDto
{
    public string SiteKey { get; init; } = string.Empty;
    public IReadOnlyList<string> CookieNames { get; init; } = [];
    public int CookieCount { get; init; }
    public string? UserAgent { get; init; }
    public DateTimeOffset CapturedAt { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
    public bool IsExpired { get; init; }
    public string BarrierState { get; init; } = "READY";
    public string? BarrierMessage { get; init; }
    public DateTimeOffset? BarrierRetryAt { get; init; }
}

public sealed record SiteSessionStatusV2Dto
{
    public string SiteKey { get; init; } = string.Empty;
    public string SessionId { get; init; } = string.Empty;
    public long Revision { get; init; }
    public DateTimeOffset CapturedAt { get; init; }
    public DateTimeOffset RetainUntil { get; init; }
    public int UsableUnpartitionedCookieCount { get; init; }
    public int BrowserOnlyCookieCount { get; init; }
    public IReadOnlyList<string> CookieNames { get; init; } = [];
    public IReadOnlyList<string> CookieDomains { get; init; } = [];
    public string VerificationState { get; init; } = "UNVERIFIED";
    public DateTimeOffset? LastValidatedAt { get; init; }
    public DateTimeOffset? NextCookieExpiry { get; init; }
    public string BarrierState { get; init; } = "READY";
    public string? BarrierMessage { get; init; }
    public DateTimeOffset? BarrierRetryAt { get; init; }
    public bool CanProbe { get; init; }
    public bool RequiresUserAction { get; init; }
    public string StoreState { get; init; } = "READY";
}

internal sealed record StoredSiteSessionV2
{
    public string OwnerScope { get; init; } = AccessOwner.DefaultDesktopScope;
    public string SiteKey { get; init; } = string.Empty;
    public string SessionId { get; init; } = string.Empty;
    public long Revision { get; init; }
    public DateTimeOffset CapturedAt { get; init; }
    public DateTimeOffset RetainUntil { get; init; }
    public string? UserAgent { get; init; }
    public string VerificationState { get; init; } = "UNVERIFIED";
    public DateTimeOffset? LastValidatedAt { get; init; }
    public List<SiteCookie> Cookies { get; init; } = [];
    public string BarrierState { get; init; } = "READY";
    public string? BarrierMessage { get; init; }
    public DateTimeOffset? BarrierRetryAt { get; init; }
}

internal sealed record LegacyStoredSiteSessionV1
{
    public string SiteKey { get; init; } = string.Empty;
    public string CookieHeader { get; init; } = string.Empty;
    public string NetscapeCookiesText { get; init; } = string.Empty;
    public IReadOnlyList<string> CookieNames { get; init; } = [];
    public string? UserAgent { get; init; }
    public DateTimeOffset CapturedAt { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
    public string BarrierState { get; init; } = "READY";
    public string? BarrierMessage { get; init; }
    public DateTimeOffset? BarrierRetryAt { get; init; }
}

/// <summary>
/// Privacy-hardened v2 session vault:
/// - Encrypts persisted sessions at rest via <see cref="ProtectedSessionStore"/> (<c>sessions.v2</c>),
/// - Preserves structured cookies (domain, path, hostOnly, Secure, HttpOnly, expiry, partition),
/// - Enforces individual cookie expiry + 24h local retention bound + exact-URI header selection,
/// - Tracks UNVERIFIED/VALIDATED/REQUIRES_USER independently of active RateLimited deadlines,
/// - Persists non-secret host barrier deadlines across restarts in <c>barriers.v2</c>.
/// </summary>
public sealed class BatchSessionVaultService
{
    private const int MaxCookiesPerPush = 25;
    private const int MaxSerializedCookieBytes = 16 * 1024;
    private const int MaxNetscapeTextBytes = 64 * 1024;
    private const int MaxUserAgentLength = 512;
    private const int MinRetainHours = 1;
    private const int MaxRetainHours = 720;
    private const int DefaultNetscapeRetainHours = 168;
    private static readonly TimeSpan DefaultRetention = TimeSpan.FromHours(24);

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly Dictionary<string, StoredSiteSessionV2> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _siteRevisions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<DateTimeOffset> _clock;
    private ProtectedSessionStore _protectedStore;
    private bool _hydrated;

    public BatchSessionVaultService() : this(null, null) { }

    internal BatchSessionVaultService(ISessionPayloadProtector? protector, Func<DateTimeOffset>? clock = null)
    {
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _protectedStore = new ProtectedSessionStore(null, protector);
    }

    public string StoreState => _protectedStore.StoreState;

    public void AttachStore(IExtensionStore store, ISessionPayloadProtector? protector = null)
    {
        _protectedStore = new ProtectedSessionStore(store, protector ?? ProtectedSessionStore.CreateDefaultProtector(null));
        _hydrated = false;
    }

    internal void AttachProtection(IExtensionStore? store, ISessionPayloadProtector protector)
    {
        _protectedStore = new ProtectedSessionStore(store, protector);
        _hydrated = false;
    }

    public async Task<IReadOnlyList<RedactedSiteSessionDto>> ListRedactedAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await EnsureHydratedUnlockedAsync(ct);
            var now = _clock();
            return _sessions.Values
                .OrderBy(s => s.SiteKey, StringComparer.OrdinalIgnoreCase)
                .Select(s => ToRedactedV1(s, now))
                .ToList();
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<IReadOnlyList<SiteSessionStatusV2Dto>> ListStatusV2Async(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await EnsureHydratedUnlockedAsync(ct);
            var now = _clock();
            return _sessions.Values
                .OrderBy(s => s.SiteKey, StringComparer.OrdinalIgnoreCase)
                .Select(s => ToStatusV2(s, now))
                .ToList();
        }
        finally
        {
            _lock.Release();
        }
    }

    public Task<(bool Ok, string? Error, RedactedSiteSessionDto? Session)> PushAsync(
        PushSiteSessionRequest request,
        CancellationToken ct = default)
    {
        var v2 = new PushSiteSessionV2Request
        {
            ProtocolVersion = 1,
            SiteKey = request.SiteKey,
            UserAgent = request.UserAgent,
            Cookies = request.Cookies?.Select(c => new IncomingSiteCookieV2Dto
            {
                Name = c.Name,
                Value = c.Value,
                Domain = c.Domain,
                Path = c.Path,
                HostOnly = !string.IsNullOrWhiteSpace(c.Domain) && !c.Domain.Trim().StartsWith('.'),
                Secure = c.Secure,
                HttpOnly = c.HttpOnly,
                ExpiresAt = c.ExpiresAt,
                Partition = null
            }).ToList() ?? []
        };

        return PushCompatAsync(v2, ct);
    }

    private async Task<(bool Ok, string? Error, RedactedSiteSessionDto? Session)> PushCompatAsync(
        PushSiteSessionV2Request request,
        CancellationToken ct)
    {
        var (ok, error, _, statusV2) = await PushV2CoreAsync(AccessOwner.DefaultDesktopScope, request, ct);
        if (!ok || statusV2 == null)
            return (false, error, null);

        await _lock.WaitAsync(ct);
        try
        {
            if (_sessions.TryGetValue(statusV2.SiteKey, out var stored))
                return (true, null, ToRedactedV1(stored, _clock()));
            return (false, "Session state unavailable.", null);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<(bool Ok, string? Code, string? Error, SiteSessionStatusV2Dto? Status)> PushV2Async(
        string ownerScope,
        PushSiteSessionV2Request request,
        CancellationToken ct = default)
    {
        if (request.ProtocolVersion != 2)
            return (false, "UNSUPPORTED_PROTOCOL_VERSION", "Protocol version 2 is required.", null);

        return await PushV2CoreAsync(ownerScope, request, ct);
    }

    public async Task<(bool Ok, string? Code, string? Error, ImportNetscapeCookiesResultDto? Result)> ImportNetscapeAsync(
        string ownerScope,
        ImportNetscapeCookiesRequest request,
        CancellationToken ct = default)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.CookiesText))
            return (false, "NO_COOKIES_PROVIDED", "Paste or upload a Netscape cookies.txt export.", null);

        if (Encoding.UTF8.GetByteCount(request.CookiesText) > MaxNetscapeTextBytes)
            return (false, "PAYLOAD_TOO_LARGE", "cookiesText exceeds maximum allowed size (64 KiB).", null);

        var retainHours = request.RetainHours ?? DefaultNetscapeRetainHours;
        if (retainHours < MinRetainHours || retainHours > MaxRetainHours)
            return (false, "INVALID_RETENTION", $"retainHours must be between {MinRetainHours} and {MaxRetainHours}.", null);

        var targetSiteKeys = new List<string>();
        if (!string.IsNullOrWhiteSpace(request.SiteKey))
        {
            var singlePolicy = SitePolicyRegistry.TryGetBySiteKey(request.SiteKey.Trim());
            if (singlePolicy == null)
                return (false, "UNSUPPORTED_SITE", $"Unsupported siteKey '{request.SiteKey}'.", null);
            targetSiteKeys.Add(singlePolicy.SiteKey);
        }
        else
        {
            targetSiteKeys.AddRange(SitePolicyRegistry.SupportedSiteKeys);
        }

        var now = _clock();
        var (entries, formatName) = ParseCookieEntries(request.CookiesText);
        if (entries.Count == 0)
        {
            return (false, "NO_COOKIES_PARSED",
                "Could not parse any cookie entries. Paste a Netscape cookies.txt export (7 tab-separated columns) or a Cookie-Editor JSON array.", null);
        }

        var imported = new List<SiteSessionStatusV2Dto>();
        var totalMatchedCookies = 0;
        var matchedDomains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenDomains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var expiredOnMatchedSite = 0;
        var trackerOnMatchedSite = 0;

        foreach (var entry in entries)
        {
            var bare = entry.Domain.Trim().TrimStart('.').TrimEnd('.').ToLowerInvariant();
            if (!string.IsNullOrEmpty(bare))
                seenDomains.Add(bare);
        }

        foreach (var siteKey in targetSiteKeys)
        {
            var policy = SitePolicyRegistry.TryGetBySiteKey(siteKey);
            if (policy == null) continue;

            var (cookies, matchedDomain, expiredCount, trackerCount) =
                FilterEntriesForPolicy(entries, policy, now);
            if (matchedDomain)
                matchedDomains.Add(policy.SiteKey);
            expiredOnMatchedSite += expiredCount;
            trackerOnMatchedSite += trackerCount;

            if (cookies.Count == 0) continue;

            totalMatchedCookies += cookies.Count;
            var pushReq = new PushSiteSessionV2Request
            {
                ProtocolVersion = 2,
                SiteKey = policy.SiteKey,
                UserAgent = request.UserAgent,
                RetainHours = retainHours,
                Cookies = cookies
            };

            var (ok, code, error, status) = await PushV2CoreAsync(
                ownerScope, pushReq, ct, acceptAllNonTrackerCookies: true);
            if (!ok)
            {
                if (!string.IsNullOrWhiteSpace(request.SiteKey))
                    return (false, code ?? "IMPORT_FAILED", error ?? "Failed to import cookies.", null);
                continue;
            }
            if (status != null)
                imported.Add(status);
        }

        if (imported.Count == 0)
        {
            var scopeLabel = string.IsNullOrWhiteSpace(request.SiteKey)
                ? "any supported site"
                : $"'{request.SiteKey.Trim()}'";
            string detail;
            if (matchedDomains.Count > 0)
            {
                detail = $"Parsed {entries.Count} {formatName} cookie(s) matching [{string.Join(", ", matchedDomains)}], but none were usable (expired={expiredOnMatchedSite}, trackers={trackerOnMatchedSite}).";
            }
            else
            {
                var sampleDomains = string.Join(", ", seenDomains.Take(5));
                detail = $"Parsed {entries.Count} {formatName} cookie(s) for domain(s) [{sampleDomains}], but none matched {scopeLabel}.";
            }
            return (false, "NO_WANTED_COOKIES", detail, null);
        }

        var ignoredLines = Math.Max(0, entries.Count - totalMatchedCookies);
        return (true, null, null, new ImportNetscapeCookiesResultDto(imported, entries.Count, ignoredLines));
    }

    internal static (List<IncomingSiteCookieV2Dto> Cookies, int ParsedLines, int IgnoredLines) ParseNetscapeCookiesForPolicy(
        string text,
        SitePolicy policy,
        DateTimeOffset now)
    {
        var (entries, _) = ParseCookieEntries(text);
        var (cookies, _, _, _) = FilterEntriesForPolicy(entries, policy, now);
        return (cookies, entries.Count, Math.Max(0, entries.Count - cookies.Count));
    }

    private sealed record RawParsedCookie(
        string Domain,
        bool HostOnly,
        string Path,
        bool Secure,
        bool HttpOnly,
        long? ExpiresAt,
        string Name,
        string Value);

    private static (List<RawParsedCookie> Entries, string FormatName) ParseCookieEntries(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.StartsWith('[') || trimmed.StartsWith('{'))
        {
            var jsonEntries = TryParseJsonCookies(trimmed);
            if (jsonEntries.Count > 0)
                return (jsonEntries, "JSON");
        }

        return (ParseNetscapeLines(text), "Netscape");
    }

    private static List<RawParsedCookie> TryParseJsonCookies(string json)
    {
        var results = new List<RawParsedCookie>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            JsonElement arrayEl;
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                arrayEl = doc.RootElement;
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Object
                     && doc.RootElement.TryGetProperty("cookies", out var nested)
                     && nested.ValueKind == JsonValueKind.Array)
            {
                arrayEl = nested;
            }
            else
            {
                return results;
            }

            foreach (var item in arrayEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var name = GetJsonString(item, "name");
                var value = GetJsonString(item, "value");
                var domain = GetJsonString(item, "domain");
                if (string.IsNullOrWhiteSpace(name) || value == null || string.IsNullOrWhiteSpace(domain))
                    continue;

                var path = GetJsonString(item, "path") ?? "/";
                var hostOnly = GetJsonBool(item, "hostOnly") ?? !domain.Trim().StartsWith('.');
                var secure = GetJsonBool(item, "secure") ?? true;
                var httpOnly = GetJsonBool(item, "httpOnly") ?? false;
                var expiresAt = GetJsonExpiry(item, "expirationDate")
                    ?? GetJsonExpiry(item, "expiresAt")
                    ?? GetJsonExpiry(item, "expires");

                results.Add(new RawParsedCookie(domain.Trim(), hostOnly, path, secure, httpOnly, expiresAt, name.Trim(), value));
            }
        }
        catch (JsonException)
        {
            // Fall through to Netscape parser.
        }
        return results;
    }

    private static string? GetJsonString(JsonElement obj, string propName)
    {
        foreach (var p in obj.EnumerateObject())
        {
            if (p.Name.Equals(propName, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String)
                return p.Value.GetString();
        }
        return null;
    }

    private static bool? GetJsonBool(JsonElement obj, string propName)
    {
        foreach (var p in obj.EnumerateObject())
        {
            if (p.Name.Equals(propName, StringComparison.OrdinalIgnoreCase))
            {
                if (p.Value.ValueKind == JsonValueKind.True) return true;
                if (p.Value.ValueKind == JsonValueKind.False) return false;
            }
        }
        return null;
    }

    private static long? GetJsonExpiry(JsonElement obj, string propName)
    {
        foreach (var p in obj.EnumerateObject())
        {
            if (!p.Name.Equals(propName, StringComparison.OrdinalIgnoreCase)) continue;
            if (p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetDouble(out var d))
                return NormalizeEpochSeconds(d);
            if (p.Value.ValueKind == JsonValueKind.String && TryParseEpochString(p.Value.GetString(), out var s))
                return s;
        }
        return null;
    }

    private static long? NormalizeEpochSeconds(double value)
    {
        if (!double.IsFinite(value) || value <= 0) return null;
        if (value > 100_000_000_000d) value /= 1000d; // milliseconds -> seconds
        return (long)Math.Floor(value);
    }

    private static bool TryParseEpochString(string? raw, out long? epoch)
    {
        epoch = null;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        if (double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
        {
            epoch = NormalizeEpochSeconds(d);
            return true;
        }
        return false;
    }

    private static List<RawParsedCookie> ParseNetscapeLines(string text)
    {
        var results = new List<RawParsedCookie>();
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim('\r', ' ');
            if (string.IsNullOrEmpty(line))
                continue;

            var httpOnly = false;
            if (line.StartsWith("#HttpOnly_", StringComparison.OrdinalIgnoreCase))
            {
                httpOnly = true;
                line = line["#HttpOnly_".Length..];
            }
            else if (line.StartsWith('#'))
            {
                continue;
            }

            var cols = line.Split('\t');
            if (cols.Length < 7)
            {
                // Fallback for editors/browsers that converted tabs to multiple spaces
                cols = System.Text.RegularExpressions.Regex.Split(line, @"\s{2,}");
                if (cols.Length < 7)
                    continue;
            }

            var rawDomain = cols[0].Trim();
            var hostOnly = !rawDomain.StartsWith('.');
            var rawPath = cols[2].Trim();
            var secure = cols[3].Trim().Equals("TRUE", StringComparison.OrdinalIgnoreCase);
            TryParseEpochString(cols[4], out var expiresAt);
            var name = cols[5].Trim();
            var value = cols.Length > 7 ? string.Join("\t", cols.Skip(6)) : cols[6];
            if (string.IsNullOrEmpty(name))
                continue;

            results.Add(new RawParsedCookie(rawDomain, hostOnly, rawPath, secure, httpOnly, expiresAt, name, value));
        }
        return results;
    }

    private static (List<IncomingSiteCookieV2Dto> Cookies, bool MatchedDomain, int ExpiredCount, int TrackerCount) FilterEntriesForPolicy(
        IReadOnlyList<RawParsedCookie> entries,
        SitePolicy policy,
        DateTimeOffset now)
    {
        var deduped = new Dictionary<string, IncomingSiteCookieV2Dto>(StringComparer.Ordinal);
        var matchedDomain = false;
        var expiredCount = 0;
        var trackerCount = 0;

        foreach (var entry in entries)
        {
            string normalizedDomain;
            string validatedPath;
            try
            {
                normalizedDomain = CookieValidation.ValidateAndNormalizeDomain(entry.Domain, entry.HostOnly, policy.AllowedCookieDomains);
            }
            catch (ArgumentException)
            {
                continue;
            }

            matchedDomain = true;

            if (SitePolicyRegistry.IsTrackerCookie(entry.Name))
            {
                trackerCount++;
                continue;
            }

            if (entry.ExpiresAt.HasValue)
            {
                try
                {
                    var expDto = CookieValidation.ParseExpiry(entry.ExpiresAt);
                    if (expDto.HasValue && expDto.Value <= now)
                    {
                        expiredCount++;
                        continue;
                    }
                }
                catch (ArgumentException)
                {
                    continue;
                }
            }

            try
            {
                CookieValidation.ValidateAtom(entry.Name, entry.Value);
                validatedPath = CookieValidation.ValidatePath(entry.Path);
            }
            catch (ArgumentException)
            {
                continue;
            }

            var key = $"{normalizedDomain}\t{validatedPath}\t{entry.Name}";
            deduped[key] = new IncomingSiteCookieV2Dto
            {
                Name = entry.Name,
                Value = entry.Value,
                Domain = normalizedDomain,
                Path = validatedPath,
                HostOnly = entry.HostOnly,
                Secure = entry.Secure,
                HttpOnly = entry.HttpOnly,
                ExpiresAt = entry.ExpiresAt
            };
        }

        // Prioritize PolicyMatch.Wanted (known auth/CF/consent cookies) first within MaxCookiesPerPush cap
        var ordered = deduped.Values
            .OrderByDescending(c => PolicyMatch.Wanted(policy, c.Name))
            .ThenBy(c => c.Name, StringComparer.Ordinal)
            .Take(MaxCookiesPerPush)
            .ToList();

        return (ordered, matchedDomain, expiredCount, trackerCount);
    }

    private async Task<(bool Ok, string? Code, string? Error, SiteSessionStatusV2Dto? Status)> PushV2CoreAsync(
        string ownerScope,
        PushSiteSessionV2Request request,
        CancellationToken ct,
        bool acceptAllNonTrackerCookies = false)
    {
        var policy = SitePolicyRegistry.TryGetBySiteKey(request.SiteKey);
        if (policy == null)
            return (false, "UNSUPPORTED_SITE", "Unsupported siteKey. Only the configured downloader sites are allowed.", null);

        var retention = DefaultRetention;
        if (request.RetainHours.HasValue)
        {
            if (request.RetainHours.Value < MinRetainHours || request.RetainHours.Value > MaxRetainHours)
                return (false, "INVALID_RETENTION", $"retainHours must be between {MinRetainHours} and {MaxRetainHours}.", null);
            retention = TimeSpan.FromHours(request.RetainHours.Value);
        }

        IReadOnlyList<IncomingSiteCookieV2Dto> incomingCookies = request.Cookies ?? [];
        if (incomingCookies.Count == 0 && !string.IsNullOrWhiteSpace(request.CookiesText))
        {
            if (Encoding.UTF8.GetByteCount(request.CookiesText) > MaxNetscapeTextBytes)
                return (false, "PAYLOAD_TOO_LARGE", "cookiesText exceeds maximum allowed size (64 KiB).", null);
            var (parsed, _, _) = ParseNetscapeCookiesForPolicy(request.CookiesText, policy, _clock());
            incomingCookies = parsed;
        }

        if (incomingCookies.Count == 0)
            return (false, "NO_COOKIES_PROVIDED", "No cookies provided.", null);

        if (incomingCookies.Count > MaxCookiesPerPush)
            return (false, "TOO_MANY_COOKIES", $"Too many cookies (max {MaxCookiesPerPush}).", null);

        string? userAgent = null;
        if (!string.IsNullOrWhiteSpace(request.UserAgent))
        {
            var trimmedUa = request.UserAgent.Trim();
            if (trimmedUa.Length > MaxUserAgentLength || trimmedUa.Any(char.IsControl))
                return (false, "INVALID_USER_AGENT", "Invalid User-Agent header.", null);
            userAgent = trimmedUa;
        }

        var now = _clock();
        var accepted = new List<SiteCookie>();
        var totalBytes = 0;

        foreach (var raw in incomingCookies)
        {
            var name = raw.Name?.Trim() ?? string.Empty;
            var value = raw.Value ?? string.Empty;
            if (string.IsNullOrEmpty(name))
                continue;

            try
            {
                CookieValidation.ValidateAtom(name, value);
            }
            catch (ArgumentException ex)
            {
                return (false, ex.Message, $"Invalid cookie '{name}'.", null);
            }

            string normalizedDomain;
            string validatedPath;
            DateTimeOffset? expiresAt;
            try
            {
                normalizedDomain = CookieValidation.ValidateAndNormalizeDomain(raw.Domain, raw.HostOnly, policy.AllowedCookieDomains);
                validatedPath = CookieValidation.ValidatePath(raw.Path);
                expiresAt = CookieValidation.ParseExpiry(raw.ExpiresAt);
            }
            catch (ArgumentException ex)
            {
                return (false, ex.Message, $"Invalid cookie metadata for '{name}': {ex.Message}.", null);
            }

            if (expiresAt.HasValue && expiresAt.Value <= now)
                continue;

            if (!acceptAllNonTrackerCookies)
            {
                if (!PolicyMatch.Wanted(policy, name))
                    continue;
            }
            else if (SitePolicyRegistry.IsTrackerCookie(name))
            {
                continue;
            }

            CookiePartition? partition = null;
            if (raw.Partition != null && !string.IsNullOrWhiteSpace(raw.Partition.TopLevelSite))
            {
                partition = new CookiePartition(raw.Partition.TopLevelSite.Trim(), raw.Partition.HasCrossSiteAncestor);
            }

            totalBytes += Encoding.UTF8.GetByteCount(name)
                + Encoding.UTF8.GetByteCount(value)
                + Encoding.UTF8.GetByteCount(normalizedDomain)
                + Encoding.UTF8.GetByteCount(validatedPath);
            if (totalBytes > MaxSerializedCookieBytes)
                return (false, "COOKIE_PAYLOAD_TOO_LARGE", "Cookie payload exceeds maximum allowed size.", null);

            accepted.Add(new SiteCookie(
                Name: name,
                Value: value,
                Domain: normalizedDomain,
                Path: validatedPath,
                HostOnly: raw.HostOnly,
                Secure: raw.Secure,
                HttpOnly: raw.HttpOnly,
                ExpiresAt: expiresAt,
                Partition: partition));
        }

        if (accepted.Count == 0)
            return (false, "NO_WANTED_COOKIES", $"No wanted session or consent cookies remained after filtering for '{policy.SiteKey}'.", null);

        await _lock.WaitAsync(ct);
        try
        {
            await EnsureHydratedUnlockedAsync(ct, tolerateUnreadableOnOverwrite: true);
            _sessions.TryGetValue(policy.SiteKey, out var existing);

            var nextRev = Math.Max(
                existing?.Revision ?? 0,
                _siteRevisions.GetValueOrDefault(policy.SiteKey, 0L)) + 1;
            _siteRevisions[policy.SiteKey] = nextRev;

            // Preserve any active RateLimited deadline; push never erases server Retry-After.
            var activeRateLimit = existing != null &&
                existing.BarrierState == "RATE_LIMITED" &&
                existing.BarrierRetryAt.HasValue &&
                existing.BarrierRetryAt.Value > now;

            var stored = new StoredSiteSessionV2
            {
                OwnerScope = ownerScope,
                SiteKey = policy.SiteKey,
                SessionId = Guid.NewGuid().ToString("N")[..12],
                Revision = nextRev,
                CapturedAt = now,
                RetainUntil = now + retention,
                UserAgent = userAgent,
                VerificationState = "UNVERIFIED",
                LastValidatedAt = null,
                Cookies = accepted,
                BarrierState = activeRateLimit ? existing!.BarrierState : "READY",
                BarrierMessage = activeRateLimit ? existing!.BarrierMessage : null,
                BarrierRetryAt = activeRateLimit ? existing!.BarrierRetryAt : null
            };

            _sessions[policy.SiteKey] = stored;
            await PersistUnlockedAsync(CancellationToken.None);
            await KariDownloadsBridge.InvalidateSiteCachesAsync(policy.SiteKey, CancellationToken.None);
            return (true, null, null, ToStatusV2(stored, now));
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<bool> DeleteAsync(string siteKey, CancellationToken ct = default)
    {
        var normalized = KariDownloadsBridge.NormalizeSiteKey(siteKey);
        if (string.IsNullOrWhiteSpace(normalized))
            return false;

        await _lock.WaitAsync(ct);
        try
        {
            await EnsureHydratedUnlockedAsync(ct, tolerateUnreadableOnOverwrite: true);
            var nextRev = _siteRevisions.GetValueOrDefault(normalized, 0L) + 1;
            _siteRevisions[normalized] = nextRev;

            var removed = _sessions.Remove(normalized);
            if (removed)
                await PersistUnlockedAsync(CancellationToken.None);
            await KariDownloadsBridge.InvalidateSiteCachesAsync(normalized, CancellationToken.None);
            return removed;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task MarkValidationResultAsync(
        string siteKey,
        bool validated,
        string? barrierState = null,
        string? barrierMessage = null,
        DateTimeOffset? retryAt = null,
        CancellationToken ct = default)
    {
        var normalized = KariDownloadsBridge.NormalizeSiteKey(siteKey);
        if (string.IsNullOrWhiteSpace(normalized))
            return;

        await _lock.WaitAsync(ct);
        try
        {
            await EnsureHydratedUnlockedAsync(ct);
            if (!_sessions.TryGetValue(normalized, out var existing))
                return;

            var now = _clock();
            var nextBarrierState = validated ? "READY" : (barrierState ?? existing.BarrierState);
            var nextRetryAt = validated
                ? null
                : (string.Equals(nextBarrierState, "RATE_LIMITED", StringComparison.OrdinalIgnoreCase)
                    ? (retryAt ?? existing.BarrierRetryAt)
                    : retryAt);
            _sessions[normalized] = existing with
            {
                VerificationState = validated ? "VALIDATED" : "REQUIRES_USER",
                LastValidatedAt = validated ? now : existing.LastValidatedAt,
                BarrierState = nextBarrierState,
                BarrierMessage = validated ? null : (barrierMessage ?? existing.BarrierMessage),
                BarrierRetryAt = nextRetryAt
            };
            await PersistUnlockedAsync(CancellationToken.None);
        }
        finally
        {
            _lock.Release();
        }
    }

    internal async Task<Uri> ResolveProbeUriAsync(SitePolicy policy, CancellationToken ct)
    {
        var defaultHost = policy.PageHosts.FirstOrDefault() ?? policy.SiteKey;
        var defaultUri = new Uri($"https://{defaultHost}/");

        await _lock.WaitAsync(ct);
        try
        {
            await EnsureHydratedUnlockedAsync(ct);
            if (!_sessions.TryGetValue(policy.SiteKey, out var session))
                return defaultUri;

            var now = _clock();
            if (session.RetainUntil <= now)
                return defaultUri;

            var v2 = ToDomainSession(session);
            foreach (var host in policy.PageHosts)
            {
                var candidate = new Uri($"https://{host}/");
                var header = CookieSelector.BuildHeader(v2, candidate, now);
                if (!string.IsNullOrWhiteSpace(header))
                    return candidate;
            }

            return defaultUri;
        }
        finally
        {
            _lock.Release();
        }
    }

    internal async Task<RequestSessionContext?> GetHeadersForUriAsync(
        Uri targetUri,
        AccessOperation operation,
        CancellationToken ct)
    {
        var normalized = KariDownloadsBridge.NormalizeSiteKey(targetUri.IdnHost);
        if (string.IsNullOrWhiteSpace(normalized))
            return null;

        await _lock.WaitAsync(ct);
        try
        {
            await EnsureHydratedUnlockedAsync(ct);
            if (!_sessions.TryGetValue(normalized, out var session))
                return null;

            var now = _clock();
            if (session.RetainUntil <= now)
                return null;

            var v2 = ToDomainSession(session);
            var header = CookieSelector.BuildHeader(v2, targetUri, now);
            if (string.IsNullOrWhiteSpace(header) && string.IsNullOrWhiteSpace(session.UserAgent))
                return null;

            _ = operation;
            return new RequestSessionContext(
                session.SiteKey,
                session.SessionId,
                session.Revision,
                string.IsNullOrWhiteSpace(header) ? null : header,
                session.UserAgent,
                "browser-session");
        }
        finally
        {
            _lock.Release();
        }
    }

    internal async Task<string?> GetNetscapeForSiteAsync(
        string siteKey,
        IReadOnlyCollection<string> approvedDomains,
        CancellationToken ct)
    {
        var normalized = KariDownloadsBridge.NormalizeSiteKey(siteKey);
        if (string.IsNullOrWhiteSpace(normalized))
            return null;

        await _lock.WaitAsync(ct);
        try
        {
            await EnsureHydratedUnlockedAsync(ct);
            if (!_sessions.TryGetValue(normalized, out var session))
                return null;

            var now = _clock();
            if (session.RetainUntil <= now)
                return null;

            var v2 = ToDomainSession(session);
            var txt = CookieSelector.BuildNetscapeCookiesTxt(v2, approvedDomains, now);
            return txt.Contains('\t') ? txt : null;
        }
        finally
        {
            _lock.Release();
        }
    }

    internal long GetRevision(string siteKey)
    {
        var normalized = KariDownloadsBridge.NormalizeSiteKey(siteKey);
        return normalized != null ? _siteRevisions.GetValueOrDefault(normalized, 0L) : 0L;
    }

    internal async Task<BridgedSiteSession?> GetForBridgeAsync(string siteKey, CancellationToken ct)
    {
        var normalized = KariDownloadsBridge.NormalizeSiteKey(siteKey);
        if (string.IsNullOrWhiteSpace(normalized))
            return null;

        await _lock.WaitAsync(ct);
        try
        {
            await EnsureHydratedUnlockedAsync(ct);
            if (!_sessions.TryGetValue(normalized, out var session))
                return null;

            var now = _clock();
            var v2 = ToDomainSession(session);
            var policy = SitePolicyRegistry.TryGetBySiteKey(normalized);
            var rootHost = policy?.PageHosts.FirstOrDefault() ?? normalized;
            var rootUri = new Uri($"https://{rootHost}/");
            var header = CookieSelector.BuildHeader(v2, rootUri, now);
            var netscape = policy != null ? CookieSelector.BuildNetscapeCookiesTxt(v2, policy.AllowedCookieDomains, now) : string.Empty;
            var expired = session.RetainUntil <= now || string.IsNullOrWhiteSpace(header);
            return new BridgedSiteSession(
                session.SiteKey,
                header,
                session.UserAgent,
                netscape,
                session.RetainUntil,
                expired);
        }
        finally
        {
            _lock.Release();
        }
    }

    internal async Task<(string Code, DateTimeOffset? RetryAt)?> TryGetActiveBarrierAsync(
        string hostOrSiteKey,
        DateTimeOffset now,
        CancellationToken ct = default)
    {
        var normalized = KariDownloadsBridge.NormalizeSiteKey(hostOrSiteKey);
        if (string.IsNullOrWhiteSpace(normalized))
            return null;

        await _lock.WaitAsync(ct);
        try
        {
            await EnsureHydratedUnlockedAsync(ct);
            if (_sessions.TryGetValue(normalized, out var session) &&
                !string.IsNullOrWhiteSpace(session.BarrierState) &&
                !string.Equals(session.BarrierState, "READY", StringComparison.OrdinalIgnoreCase))
            {
                if (!session.BarrierRetryAt.HasValue || session.BarrierRetryAt.Value > now)
                    return (session.BarrierState, session.BarrierRetryAt);
            }
            return null;
        }
        finally
        {
            _lock.Release();
        }
    }

    internal async Task ReportBarrierAsync(BridgedBarrierReport report, CancellationToken ct)
    {
        var normalized = KariDownloadsBridge.NormalizeSiteKey(report.SiteKey);
        if (string.IsNullOrWhiteSpace(normalized))
            return;

        await _lock.WaitAsync(ct);
        try
        {
            await EnsureHydratedUnlockedAsync(ct);
            var now = _clock();
            if (_sessions.TryGetValue(normalized, out var existing))
            {
                _sessions[normalized] = existing with
                {
                    BarrierState = report.State,
                    BarrierMessage = report.Message,
                    BarrierRetryAt = report.RetryAt,
                    VerificationState = report.State is "CHALLENGE_REQUIRED" or "LOGIN_REQUIRED" or "AGE_CONFIRMATION_REQUIRED" or "AGE_VERIFICATION_REQUIRED"
                        ? "REQUIRES_USER"
                        : existing.VerificationState
                };
            }
            else
            {
                _sessions[normalized] = new StoredSiteSessionV2
                {
                    SiteKey = normalized,
                    SessionId = string.Empty,
                    Revision = 0,
                    CapturedAt = now,
                    RetainUntil = now,
                    VerificationState = report.State is "CHALLENGE_REQUIRED" or "LOGIN_REQUIRED" or "AGE_CONFIRMATION_REQUIRED" or "AGE_VERIFICATION_REQUIRED"
                        ? "REQUIRES_USER"
                        : "UNVERIFIED",
                    BarrierState = report.State,
                    BarrierMessage = report.Message,
                    BarrierRetryAt = report.RetryAt
                };
            }
            await PersistUnlockedAsync(CancellationToken.None);
        }
        finally
        {
            _lock.Release();
        }
    }

    internal async Task ClearRateLimitBarrierAsync(string hostOrSiteKey, CancellationToken ct = default)
    {
        var normalized = KariDownloadsBridge.NormalizeSiteKey(hostOrSiteKey);
        if (string.IsNullOrWhiteSpace(normalized))
            return;

        await _lock.WaitAsync(ct);
        try
        {
            await EnsureHydratedUnlockedAsync(ct);
            if (_sessions.TryGetValue(normalized, out var existing) &&
                string.Equals(existing.BarrierState, "RATE_LIMITED", StringComparison.OrdinalIgnoreCase))
            {
                _sessions[normalized] = existing with
                {
                    BarrierState = "READY",
                    BarrierMessage = null,
                    BarrierRetryAt = null
                };
                await PersistUnlockedAsync(CancellationToken.None);
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    internal static bool IsWantedCookie(string siteKey, string name)
    {
        var policy = SitePolicyRegistry.TryGetBySiteKey(siteKey);
        return policy != null && PolicyMatch.Wanted(policy, name);
    }

    private static SiteSessionV2 ToDomainSession(StoredSiteSessionV2 s)
        => new(
            s.OwnerScope,
            s.SiteKey,
            s.SessionId,
            s.Revision,
            s.CapturedAt,
            s.RetainUntil,
            s.UserAgent,
            s.VerificationState,
            s.LastValidatedAt,
            s.Cookies);

    private static RedactedSiteSessionDto ToRedactedV1(StoredSiteSessionV2 s, DateTimeOffset now)
    {
        var usable = s.Cookies.Where(c => c.Partition == null && (!c.ExpiresAt.HasValue || c.ExpiresAt.Value > now)).ToList();
        var names = usable.Select(c => c.Name).Distinct(StringComparer.Ordinal).ToList();
        var nextExp = usable.Where(c => c.ExpiresAt.HasValue).Select(c => c.ExpiresAt!.Value).OrderBy(x => x).FirstOrDefault();
        DateTimeOffset? expiresAt = s.RetainUntil > DateTimeOffset.MinValue
            ? (nextExp != default && nextExp < s.RetainUntil ? nextExp : s.RetainUntil)
            : null;

        var expiredRateLimit = s.BarrierState == "RATE_LIMITED" && s.BarrierRetryAt.HasValue && s.BarrierRetryAt.Value <= now;

        return new RedactedSiteSessionDto
        {
            SiteKey = s.SiteKey,
            CookieNames = names,
            CookieCount = names.Count,
            UserAgent = s.UserAgent,
            CapturedAt = s.CapturedAt,
            ExpiresAt = expiresAt,
            IsExpired = s.RetainUntil <= now || usable.Count == 0,
            BarrierState = expiredRateLimit ? "READY" : s.BarrierState,
            BarrierMessage = expiredRateLimit ? null : s.BarrierMessage,
            BarrierRetryAt = expiredRateLimit ? null : s.BarrierRetryAt
        };
    }

    private SiteSessionStatusV2Dto ToStatusV2(StoredSiteSessionV2 s, DateTimeOffset now)
    {
        var usable = s.Cookies.Where(c => c.Partition == null && (!c.ExpiresAt.HasValue || c.ExpiresAt.Value > now)).ToList();
        var browserOnly = s.Cookies.Count(c => c.Partition != null);
        var names = usable.Select(c => c.Name).Distinct(StringComparer.Ordinal).ToList();
        var domains = usable.Select(c => c.Domain).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(d => d, StringComparer.OrdinalIgnoreCase).ToList();
        var nextCookieExp = usable.Where(c => c.ExpiresAt.HasValue).Select(c => c.ExpiresAt!.Value).OrderBy(x => x).FirstOrDefault();
        var rateLimited = s.BarrierState == "RATE_LIMITED" && s.BarrierRetryAt.HasValue && s.BarrierRetryAt.Value > now;
        var expiredRateLimit = s.BarrierState == "RATE_LIMITED" && s.BarrierRetryAt.HasValue && s.BarrierRetryAt.Value <= now;
        var effectiveBarrierState = expiredRateLimit ? "READY" : s.BarrierState;
        var requiresUser = effectiveBarrierState is "CHALLENGE_REQUIRED" or "LOGIN_REQUIRED" or "AGE_CONFIRMATION_REQUIRED" or "AGE_VERIFICATION_REQUIRED"
            || s.VerificationState == "REQUIRES_USER";

        return new SiteSessionStatusV2Dto
        {
            SiteKey = s.SiteKey,
            SessionId = s.SessionId,
            Revision = s.Revision,
            CapturedAt = s.CapturedAt,
            RetainUntil = s.RetainUntil,
            UsableUnpartitionedCookieCount = usable.Count,
            BrowserOnlyCookieCount = browserOnly,
            CookieNames = names,
            CookieDomains = domains,
            VerificationState = s.VerificationState,
            LastValidatedAt = s.LastValidatedAt,
            NextCookieExpiry = nextCookieExp == default ? null : nextCookieExp,
            BarrierState = effectiveBarrierState,
            BarrierMessage = expiredRateLimit ? null : s.BarrierMessage,
            BarrierRetryAt = expiredRateLimit ? null : s.BarrierRetryAt,
            CanProbe = !rateLimited && usable.Count > 0 && s.RetainUntil > now,
            RequiresUserAction = requiresUser,
            StoreState = _protectedStore.StoreState
        };
    }

    private async Task EnsureHydratedUnlockedAsync(CancellationToken ct, bool tolerateUnreadableOnOverwrite = false)
    {
        if (_hydrated)
            return;

        try
        {
            var v2Sessions = await _protectedStore.TryLoadV2Async(CancellationToken.None);
            if (v2Sessions != null)
            {
                _sessions.Clear();
                foreach (var item in v2Sessions)
                {
                    if (!string.IsNullOrWhiteSpace(item.SiteKey))
                    {
                        _sessions[item.SiteKey] = item;
                        _siteRevisions[item.SiteKey] = Math.Max(_siteRevisions.GetValueOrDefault(item.SiteKey, 0L), item.Revision);
                    }
                }
                _hydrated = true;
                return;
            }
        }
        catch (InvalidDataException) when (tolerateUnreadableOnOverwrite)
        {
            _sessions.Clear();
            _hydrated = true;
            return;
        }

        // Idempotent v1 -> v2 migration.
        var v1Raw = await _protectedStore.TryLoadLegacyV1RawAsync(CancellationToken.None);
        if (string.IsNullOrWhiteSpace(v1Raw))
        {
            _hydrated = true;
            return;
        }

        try
        {
            var v1List = JsonSerializer.Deserialize<List<LegacyStoredSiteSessionV1>>(v1Raw, JsonOpts);
            if (v1List == null || v1List.Count == 0)
            {
                _hydrated = true;
                return;
            }

            _sessions.Clear();
            foreach (var v1 in v1List)
            {
                var policy = SitePolicyRegistry.TryGetBySiteKey(v1.SiteKey);
                if (policy == null)
                    continue;

                var parsedCookies = ParseLegacyNetscape(v1.NetscapeCookiesText, policy);
                var captured = v1.CapturedAt == default ? _clock() : v1.CapturedAt;
                var retainUntil = captured + DefaultRetention;
                _sessions[policy.SiteKey] = new StoredSiteSessionV2
                {
                    OwnerScope = AccessOwner.DefaultDesktopScope,
                    SiteKey = policy.SiteKey,
                    SessionId = Guid.NewGuid().ToString("N")[..12],
                    Revision = 1,
                    CapturedAt = captured,
                    RetainUntil = retainUntil,
                    UserAgent = v1.UserAgent,
                    VerificationState = "UNVERIFIED",
                    Cookies = parsedCookies,
                    BarrierState = v1.BarrierState,
                    BarrierMessage = v1.BarrierMessage,
                    BarrierRetryAt = v1.BarrierRetryAt
                };
                _siteRevisions[policy.SiteKey] = 1;
            }

            if (_sessions.Count > 0)
            {
                await PersistUnlockedAsync(CancellationToken.None);
                await _protectedStore.ClearLegacyV1TombstoneAsync(CancellationToken.None);
            }
            _hydrated = true;
        }
        catch
        {
            // Leave v1 untouched if migration could not parse legacy JSON cleanly.
            _hydrated = true;
        }
    }

    private static List<SiteCookie> ParseLegacyNetscape(string? netscapeText, SitePolicy policy)
    {
        var result = new List<SiteCookie>();
        if (string.IsNullOrWhiteSpace(netscapeText))
            return result;

        foreach (var line in netscapeText.Split('\n'))
        {
            var trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#'))
                continue;

            var cols = trimmed.Split('\t');
            if (cols.Length < 7)
                continue;

            var domain = cols[0].Trim();
            var hostOnly = !domain.StartsWith('.');
            var path = string.IsNullOrWhiteSpace(cols[2]) ? "/" : cols[2].Trim();
            var secure = string.Equals(cols[3], "TRUE", StringComparison.OrdinalIgnoreCase);
            long.TryParse(cols[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var expEpoch);
            var name = cols[5].Trim();
            var value = cols[6];

            if (!PolicyMatch.Wanted(policy, name))
                continue;

            try
            {
                CookieValidation.ValidateAtom(name, value);
                var normDomain = CookieValidation.ValidateAndNormalizeDomain(domain, hostOnly, policy.AllowedCookieDomains);
                var validPath = CookieValidation.ValidatePath(path);
                var exp = CookieValidation.ParseExpiry(expEpoch);
                result.Add(new SiteCookie(name, value, normDomain, validPath, hostOnly, secure, false, exp, null));
            }
            catch
            {
                // Skip invalid legacy row without widening scope.
            }
        }

        return result;
    }

    private async Task PersistUnlockedAsync(CancellationToken ct)
    {
        var list = _sessions.Values.OrderBy(s => s.SiteKey, StringComparer.OrdinalIgnoreCase).ToList();
        await _protectedStore.SaveV2Async(list, CancellationToken.None);

        var barriers = list
            .Where(s => s.BarrierState != "READY")
            .Select(s => new PersistedBarrierRecord(s.SiteKey, s.SiteKey, s.BarrierState, s.BarrierState, s.BarrierRetryAt))
            .ToList();
        await _protectedStore.SaveBarriersAsync(barriers, CancellationToken.None);
    }
}
