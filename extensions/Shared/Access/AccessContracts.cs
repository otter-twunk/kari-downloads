using System.Globalization;

namespace KariDownloads.Shared.Access;

internal enum AccessKind
{
    None,
    RateLimited,
    ChallengeRequired,
    LoginRequired,
    AgeConfirmationRequired,
    AgeVerificationRequired,
    PermissionDenied,
    PlaybackRestricted,
    ContentUnavailable,
    ExtractorChanged,
    TransientNetworkFailure
}

internal enum AccessOperation
{
    Metadata,
    Search,
    Page,
    Embed,
    Manifest,
    Segment,
    Media,
    SessionProbe
}

internal sealed record AccessOwner(string Scope)
{
    public const string DefaultDesktopScope = "desktop-owner";
    public static readonly AccessOwner Desktop = new(DefaultDesktopScope);
}

internal sealed record CookiePartition(string TopLevelSite, bool? HasCrossSiteAncestor);

internal sealed record SiteCookie(
    string Name,
    string Value,
    string Domain,
    string Path,
    bool HostOnly,
    bool Secure,
    bool HttpOnly,
    DateTimeOffset? ExpiresAt,
    CookiePartition? Partition);

internal sealed record SiteSessionV2(
    string OwnerScope,
    string SiteKey,
    string SessionId,
    long Revision,
    DateTimeOffset CapturedAt,
    DateTimeOffset RetainUntil,
    string? UserAgent,
    string VerificationState,
    DateTimeOffset? LastValidatedAt,
    IReadOnlyList<SiteCookie> Cookies);

internal sealed record AccessFailure(
    string SiteKey,
    string Host,
    AccessKind Kind,
    string Code,
    DateTimeOffset? RetryAt = null,
    int? HttpStatus = null,
    string? Diagnostic = null);

internal sealed class SiteAccessException(AccessFailure failure, string? message = null)
    : InvalidOperationException(message ?? $"Site access requires action: {failure.Code}")
{
    public AccessFailure Failure { get; } = failure;
}

internal sealed record RequestSessionContext(
    string SiteKey,
    string SessionId,
    long Revision,
    string? CookieHeader,
    string? UserAgent,
    string SourceKind);

internal sealed record MediaRequestContext(
    Uri PageUri,
    Uri MediaUri,
    DateTimeOffset? ExpiresAt,
    IReadOnlyDictionary<string, string>? Headers,
    IReadOnlySet<string>? PermittedMediaHosts,
    string? SessionId = null,
    long? SessionRevision = null);

internal sealed record ValidatedDocument(
    Uri FinalUri,
    string Body,
    int StatusCode,
    string? ContentType,
    RequestSessionContext? Session,
    bool FromCache);

internal interface IChallengeHandler
{
    Task<AccessFailure> HandleAsync(string siteKey, Uri target, CancellationToken ct);
}

internal sealed class HumanChallengeHandler : IChallengeHandler
{
    public Task<AccessFailure> HandleAsync(string siteKey, Uri target, CancellationToken ct)
        => Task.FromResult(new AccessFailure(
            siteKey,
            target.IdnHost,
            AccessKind.ChallengeRequired,
            "OPEN_SITE_AND_COMPLETE_CHECK"));
}

internal static class AccessWire
{
    public const int ProtocolVersion = 2;

    public static Exception ToCompatibleException(AccessFailure failure, string? message = null)
    {
        var ex = new SiteAccessException(failure, message ?? FormatUserMessage(failure));
        ex.Data["KariAccessVersion"] = ProtocolVersion;
        ex.Data["KariBarrier"] = failure.Kind.ToString();
        ex.Data["KariAccessCode"] = failure.Code;
        ex.Data["KariSiteKey"] = failure.SiteKey;
        ex.Data["KariHost"] = failure.Host;
        if (failure.RetryAt is { } retryAt)
            ex.Data["KariRetryAt"] = retryAt.ToString("O", CultureInfo.InvariantCulture);
        if (failure.HttpStatus is { } status)
            ex.Data["KariHttpStatus"] = status;
        return ex;
    }

    public static bool TryRead(Exception ex, out AccessFailure? failure)
    {
        for (var cur = ex; cur != null; cur = cur.InnerException)
        {
            if (cur is SiteAccessException sae)
            {
                failure = sae.Failure;
                return true;
            }

            if (cur.Data.Contains("KariBarrier"))
            {
                var kindStr = cur.Data["KariBarrier"]?.ToString();
                if (!Enum.TryParse<AccessKind>(kindStr, ignoreCase: true, out var kind) || kind == AccessKind.None)
                    kind = AccessKind.ChallengeRequired;

                var code = cur.Data["KariAccessCode"]?.ToString() ?? kind switch
                {
                    AccessKind.RateLimited => "RATE_LIMITED",
                    AccessKind.LoginRequired => "LOGIN_REQUIRED",
                    AccessKind.AgeConfirmationRequired => "AGE_CONFIRMATION_REQUIRED",
                    AccessKind.AgeVerificationRequired => "AGE_VERIFICATION_REQUIRED",
                    AccessKind.PermissionDenied => "ACCESS_DENIED",
                    AccessKind.PlaybackRestricted => "PLAYBACK_RESTRICTED",
                    AccessKind.ContentUnavailable => "CONTENT_UNAVAILABLE",
                    AccessKind.ExtractorChanged => "EXTRACTOR_CHANGED",
                    AccessKind.TransientNetworkFailure => "UPSTREAM_TEMPORARY_FAILURE",
                    _ => "BROWSER_CHALLENGE"
                };

                var siteKey = cur.Data["KariSiteKey"]?.ToString() ?? string.Empty;
                var host = cur.Data["KariHost"]?.ToString() ?? siteKey;
                DateTimeOffset? retryAt = null;
                if (cur.Data["KariRetryAt"]?.ToString() is { Length: > 0 } retryStr &&
                    DateTimeOffset.TryParse(retryStr, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedRetry))
                {
                    retryAt = parsedRetry;
                }

                int? httpStatus = null;
                if (cur.Data["KariHttpStatus"] is int statusInt)
                    httpStatus = statusInt;
                else if (int.TryParse(cur.Data["KariHttpStatus"]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedStatus))
                    httpStatus = parsedStatus;

                failure = new AccessFailure(siteKey, host, kind, code, retryAt, httpStatus);
                return true;
            }
        }

        failure = null;
        return false;
    }

    public static string FormatUserMessage(AccessFailure f)
    {
        return f.Kind switch
        {
            AccessKind.RateLimited => f.RetryAt is { } retryAt
                ? $"{f.Host} is rate-limiting requests ({f.Code}). Paused until {retryAt.ToLocalTime():HH:mm}."
                : $"{f.Host} is rate-limiting requests ({f.Code}).",
            AccessKind.ChallengeRequired => $"{f.Host} requires a browser security check ({f.Code}). Open {f.SiteKey} in your browser, complete the check, and share the site session.",
            AccessKind.LoginRequired => $"{f.SiteKey} requires an authenticated session ({f.Code}). Sign in via your browser and share the site session.",
            AccessKind.AgeConfirmationRequired => $"{f.SiteKey} requires age confirmation ({f.Code}). Confirm in your browser and share the site session.",
            AccessKind.AgeVerificationRequired => $"{f.SiteKey} requires account/identity age verification ({f.Code}).",
            AccessKind.PermissionDenied => $"{f.SiteKey} denied access to this item ({f.Code}).",
            AccessKind.PlaybackRestricted => $"{f.SiteKey} restricts playback for this item ({f.Code}).",
            AccessKind.ContentUnavailable => $"{f.SiteKey} reported the item is unavailable ({f.Code}).",
            AccessKind.ExtractorChanged => $"{f.SiteKey} page layout or extractor changed ({f.Code}).",
            AccessKind.TransientNetworkFailure => $"{f.Host} returned a temporary network error ({f.Code}).",
            _ => f.Code
        };
    }
}
