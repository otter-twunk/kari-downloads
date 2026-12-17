using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cove.Plugins;
using KariDownloads.Shared;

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

internal sealed record StoredSiteSession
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
/// Privacy-hardened session vault for pushed site sessions.
/// Enforces a closed 8-site allowlist, per-site wanted-cookie allowlists, a global analytics/tracker denylist,
/// strict payload caps, Netscape cookies.txt synthesis, and full cookie-value redaction in status responses.
/// </summary>
public sealed class BatchSessionVaultService
{
    private const string StoreKey = "sessions.v1";
    private const int MaxCookiesPerPush = 25;
    private const int MaxSerializedCookieBytes = 16 * 1024;
    private const int MaxUserAgentLength = 512;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly Dictionary<string, string[]> AllowedDomainsBySite = new(StringComparer.OrdinalIgnoreCase)
    {
        ["boyfriend.tv"] = ["boyfriend.tv", "boyfriendtv.com"],
        ["thisvid.com"] = ["thisvid.com"],
        ["x.com"] = ["x.com", "twitter.com"],
        ["justthegays.tv"] = ["justthegays.tv"],
        ["justthegays.com"] = ["justthegays.com"],
        ["gay0day.com"] = ["gay0day.com"],
        ["gayfappy.com"] = ["gayfappy.com"],
        ["gayporntube.com"] = ["gayporntube.com"]
    };

    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly Dictionary<string, StoredSiteSession> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private IExtensionStore? _store;
    private bool _hydrated;

    public void AttachStore(IExtensionStore store)
    {
        _store = store;
        _hydrated = false;
    }

    public async Task<IReadOnlyList<RedactedSiteSessionDto>> ListRedactedAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await EnsureHydratedUnlockedAsync(ct);
            var now = DateTimeOffset.UtcNow;
            return _sessions.Values
                .OrderBy(s => s.SiteKey, StringComparer.OrdinalIgnoreCase)
                .Select(s => ToRedacted(s, now))
                .ToList();
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<(bool Ok, string? Error, RedactedSiteSessionDto? Session)> PushAsync(
        PushSiteSessionRequest request,
        CancellationToken ct = default)
    {
        var siteKey = KariDownloadsBridge.NormalizeSiteKey(request.SiteKey);
        if (string.IsNullOrWhiteSpace(siteKey) || !AllowedDomainsBySite.TryGetValue(siteKey, out var allowedDomains))
            return (false, "Unsupported siteKey. Only the 8 configured downloader sites are allowed.", null);

        if (request.Cookies == null || request.Cookies.Count == 0)
            return (false, "No cookies provided.", null);

        if (request.Cookies.Count > MaxCookiesPerPush)
            return (false, $"Too many cookies (max {MaxCookiesPerPush}).", null);

        string? userAgent = null;
        if (!string.IsNullOrWhiteSpace(request.UserAgent))
        {
            var trimmedUa = request.UserAgent.Trim();
            if (trimmedUa.Length > MaxUserAgentLength || ContainsControlChars(trimmedUa))
                return (false, "Invalid User-Agent header.", null);
            userAgent = trimmedUa;
        }

        var accepted = new List<IncomingSiteCookieDto>();
        var totalBytes = 0;

        foreach (var raw in request.Cookies)
        {
            var name = raw.Name?.Trim() ?? string.Empty;
            var value = raw.Value ?? string.Empty;
            var domain = raw.Domain?.Trim().ToLowerInvariant() ?? string.Empty;
            var path = string.IsNullOrWhiteSpace(raw.Path) ? "/" : raw.Path.Trim();

            if (string.IsNullOrEmpty(name) || ContainsControlChars(name) || name.Contains(';') || name.Contains('='))
                continue;
            if (ContainsControlChars(value) || value.Contains(';'))
                continue;
            if (ContainsControlChars(domain) || ContainsControlChars(path))
                continue;
            if (!DomainMatchesAllowed(domain, allowedDomains))
                return (false, $"Cookie domain '{domain}' does not belong to site '{siteKey}'.", null);
            if (!IsWantedCookie(siteKey, name))
                continue;

            totalBytes += Encoding.UTF8.GetByteCount(name) + Encoding.UTF8.GetByteCount(value) + Encoding.UTF8.GetByteCount(domain);
            if (totalBytes > MaxSerializedCookieBytes)
                return (false, "Cookie payload exceeds maximum allowed size.", null);

            accepted.Add(new IncomingSiteCookieDto
            {
                Name = name,
                Value = value,
                Domain = domain,
                Path = path,
                Secure = raw.Secure,
                HttpOnly = raw.HttpOnly,
                ExpiresAt = raw.ExpiresAt
            });
        }

        if (accepted.Count == 0)
            return (false, $"No wanted session or consent cookies remained after filtering for '{siteKey}'.", null);

        var now = DateTimeOffset.UtcNow;
        var headerPairs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in accepted)
            headerPairs[c.Name] = c.Value;

        var cookieHeader = string.Join("; ", headerPairs.Select(kv => $"{kv.Key}={kv.Value}"));
        var netscape = BuildNetscapeCookiesTxt(accepted);

        var expiries = accepted
            .Where(c => c.ExpiresAt.HasValue && c.ExpiresAt.Value > 0)
            .Select(c => DateTimeOffset.FromUnixTimeSeconds(c.ExpiresAt!.Value))
            .ToList();
        DateTimeOffset? earliestExpiry = expiries.Count > 0 ? expiries.Min() : null;

        var stored = new StoredSiteSession
        {
            SiteKey = siteKey,
            CookieHeader = cookieHeader,
            NetscapeCookiesText = netscape,
            CookieNames = accepted.Select(c => c.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            UserAgent = userAgent,
            CapturedAt = now,
            ExpiresAt = earliestExpiry,
            BarrierState = "READY",
            BarrierMessage = null,
            BarrierRetryAt = null
        };

        await _lock.WaitAsync(ct);
        try
        {
            await EnsureHydratedUnlockedAsync(ct);
            _sessions[siteKey] = stored;
            await PersistUnlockedAsync(CancellationToken.None);
            return (true, null, ToRedacted(stored, now));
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
            await EnsureHydratedUnlockedAsync(ct);
            var removed = _sessions.Remove(normalized);
            if (removed)
                await PersistUnlockedAsync(CancellationToken.None);
            return removed;
        }
        finally
        {
            _lock.Release();
        }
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

            var now = DateTimeOffset.UtcNow;
            var expired = session.ExpiresAt.HasValue && session.ExpiresAt.Value <= now;
            return new BridgedSiteSession(
                session.SiteKey,
                session.CookieHeader,
                session.UserAgent,
                session.NetscapeCookiesText,
                session.ExpiresAt,
                expired);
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
            if (_sessions.TryGetValue(normalized, out var existing))
            {
                _sessions[normalized] = existing with
                {
                    BarrierState = report.State,
                    BarrierMessage = report.Message,
                    BarrierRetryAt = report.RetryAt
                };
            }
            else
            {
                _sessions[normalized] = new StoredSiteSession
                {
                    SiteKey = normalized,
                    BarrierState = report.State,
                    BarrierMessage = report.Message,
                    BarrierRetryAt = report.RetryAt,
                    CapturedAt = DateTimeOffset.UtcNow
                };
            }
            await PersistUnlockedAsync(CancellationToken.None);
        }
        finally
        {
            _lock.Release();
        }
    }

    internal static bool IsWantedCookie(string siteKey, string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;

        var lower = name.Trim().ToLowerInvariant();

        // Global tracker/analytics denylist (always rejected).
        if (lower.StartsWith("_ga", StringComparison.Ordinal) ||
            lower == "_gid" ||
            lower.StartsWith("_gat", StringComparison.Ordinal) ||
            lower.StartsWith("_gcl_", StringComparison.Ordinal) ||
            lower == "_fbp" ||
            lower.StartsWith("__utm", StringComparison.Ordinal) ||
            lower.StartsWith("_pk_", StringComparison.Ordinal) ||
            lower.StartsWith("amplitude", StringComparison.Ordinal) ||
            lower.StartsWith("mp_", StringComparison.Ordinal) ||
            lower.StartsWith("intercom", StringComparison.Ordinal) ||
            lower.StartsWith("clarity", StringComparison.Ordinal) ||
            lower == "_clck" ||
            lower == "_clsk" ||
            lower == "ads_prefs" ||
            lower == "personalization_id")
        {
            return false;
        }

        if (lower is "cf_clearance" or "__cf_bm" or "_cfuvid")
            return true;

        return siteKey.ToLowerInvariant() switch
        {
            "x.com" => lower is "auth_token" or "ct0" or "twid" or "guest_id" or "gt" or "att" or "lang",
            "boyfriend.tv" => lower is "phpsessid" or "age_verified" or "rta_terms_accepted"
                || lower.StartsWith("kt_", StringComparison.Ordinal)
                || lower.StartsWith("remember", StringComparison.Ordinal)
                || lower.StartsWith("session", StringComparison.Ordinal)
                || lower.StartsWith("auth", StringComparison.Ordinal),
            "thisvid.com" => lower is "phpsessid" or "age_verified"
                || lower.StartsWith("kt_", StringComparison.Ordinal)
                || lower.StartsWith("remember", StringComparison.Ordinal)
                || lower.StartsWith("session", StringComparison.Ordinal)
                || lower.StartsWith("auth", StringComparison.Ordinal),
            _ => lower is "phpsessid"
                || lower.StartsWith("kt_", StringComparison.Ordinal)
                || lower.Contains("sess", StringComparison.Ordinal)
                || lower.Contains("auth", StringComparison.Ordinal)
                || lower.Contains("token", StringComparison.Ordinal)
                || lower.StartsWith("age", StringComparison.Ordinal)
                || lower.StartsWith("rta", StringComparison.Ordinal)
                || lower.StartsWith("sucuri_cloudproxy_uuid_", StringComparison.Ordinal)
        };
    }

    private static bool DomainMatchesAllowed(string cookieDomain, string[] allowedDomains)
    {
        if (string.IsNullOrWhiteSpace(cookieDomain))
            return false;

        var normalized = cookieDomain.TrimStart('.').ToLowerInvariant();
        if (IPAddress.TryParse(normalized, out _) || normalized == "localhost")
            return false;

        foreach (var allowed in allowedDomains)
        {
            if (normalized == allowed || normalized.EndsWith("." + allowed, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private static bool ContainsControlChars(string value)
    {
        foreach (var ch in value)
        {
            if (char.IsControl(ch))
                return true;
        }
        return false;
    }

    internal static string BuildNetscapeCookiesTxt(IEnumerable<IncomingSiteCookieDto> cookies)
    {
        var sb = new StringBuilder();
        sb.Append("# Netscape HTTP Cookie File\n");
        foreach (var c in cookies)
        {
            var domain = c.Domain;
            var includeSubdomains = domain.StartsWith('.') ? "TRUE" : "FALSE";
            var path = string.IsNullOrWhiteSpace(c.Path) ? "/" : c.Path;
            var secure = c.Secure ? "TRUE" : "FALSE";
            var expires = c.ExpiresAt.HasValue && c.ExpiresAt.Value > 0 ? c.ExpiresAt.Value : 0L;
            sb.Append(domain).Append('\t')
              .Append(includeSubdomains).Append('\t')
              .Append(path).Append('\t')
              .Append(secure).Append('\t')
              .Append(expires).Append('\t')
              .Append(c.Name).Append('\t')
              .Append(c.Value).Append('\n');
        }
        return sb.ToString();
    }

    private static RedactedSiteSessionDto ToRedacted(StoredSiteSession s, DateTimeOffset now)
        => new()
        {
            SiteKey = s.SiteKey,
            CookieNames = s.CookieNames,
            CookieCount = s.CookieNames.Count,
            UserAgent = s.UserAgent,
            CapturedAt = s.CapturedAt,
            ExpiresAt = s.ExpiresAt,
            IsExpired = s.ExpiresAt.HasValue && s.ExpiresAt.Value <= now,
            BarrierState = s.BarrierState,
            BarrierMessage = s.BarrierMessage,
            BarrierRetryAt = s.BarrierRetryAt
        };

    private async Task EnsureHydratedUnlockedAsync(CancellationToken ct)
    {
        if (_hydrated || _store == null)
            return;

        _hydrated = true;
        try
        {
            var json = await _store.GetAsync(StoreKey, ct);
            if (string.IsNullOrWhiteSpace(json))
                return;

            var list = JsonSerializer.Deserialize<List<StoredSiteSession>>(json, JsonOpts);
            if (list == null)
                return;

            _sessions.Clear();
            foreach (var item in list)
            {
                if (!string.IsNullOrWhiteSpace(item.SiteKey))
                    _sessions[item.SiteKey] = item;
            }
        }
        catch
        {
            // Ignore malformed persisted session store
        }
    }

    private async Task PersistUnlockedAsync(CancellationToken ct)
    {
        if (_store == null)
            return;

        var list = _sessions.Values.OrderBy(s => s.SiteKey, StringComparer.OrdinalIgnoreCase).ToList();
        var json = JsonSerializer.Serialize(list, JsonOpts);
        await _store.SetAsync(StoreKey, json, ct);
    }
}
