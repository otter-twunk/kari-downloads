using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BatchDownloader;
using Cove.Core.DTOs;
using Cove.Core.Interfaces;
using Cove.Plugins;
using KariDownloads.Shared;
using KariDownloads.Shared.Access;
using KariDownloads.Tests.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ThisvidDownloader;

namespace KariDownloads.Tests;

[Collection("SiteRequestGate")]
public sealed class AccessHardeningTests : IDisposable
{
    public AccessHardeningTests()
    {
        SiteRequestGate.ResetForTests();
        KariDownloadsBridge.DetachExchangeForTests();
        SiteRequestGate.Clock = () => DateTimeOffset.UtcNow;
        SiteRequestGate.Delay = Task.Delay;
    }

    public void Dispose()
    {
        SiteRequestGate.ResetForTests();
        KariDownloadsBridge.DetachExchangeForTests();
        SiteRequestGate.Clock = () => DateTimeOffset.UtcNow;
        SiteRequestGate.Delay = Task.Delay;
    }

    #region Cookie partitioning, expiry, path, hostOnly, alias isolation & allowlist

    [Fact]
    public void CookiePath_DoesNotMatchSiblingPrefix()
    {
        Assert.True(CookieSelector.PathMatches("/account", "/account"));
        Assert.True(CookieSelector.PathMatches("/account/video", "/account"));
        Assert.True(CookieSelector.PathMatches("/account/video", "/account/"));
        Assert.False(CookieSelector.PathMatches("/accounting", "/account"));
        Assert.False(CookieSelector.PathMatches("/acc", "/account"));
    }

    [Fact]
    public void HostOnlyAndDomainCookies_RespectBoundariesAndAliases()
    {
        var now = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        var hostOnly = new SiteCookie("PHPSESSID", "h1", "thisvid.com", "/", true, true, true, null, null);
        var domainWild = new SiteCookie("kt_member", "d1", ".thisvid.com", "/", false, true, false, null, null);

        Assert.True(CookieSelector.Applies(hostOnly, new Uri("https://thisvid.com/videos/1/"), now, null));
        Assert.False(CookieSelector.Applies(hostOnly, new Uri("https://www.thisvid.com/videos/1/"), now, null));
        Assert.False(CookieSelector.Applies(hostOnly, new Uri("https://cdn.thisvid.com/a.mp4"), now, null));
        Assert.False(CookieSelector.Applies(hostOnly, new Uri("https://evilthisvid.com/videos/1/"), now, null));

        Assert.True(CookieSelector.Applies(domainWild, new Uri("https://thisvid.com/videos/1/"), now, null));
        Assert.True(CookieSelector.Applies(domainWild, new Uri("https://www.thisvid.com/videos/1/"), now, null));
        Assert.False(CookieSelector.Applies(domainWild, new Uri("https://evilthisvid.com/videos/1/"), now, null));

        // Alias isolation: .twitter.com does not apply to x.com, .boyfriendtv.com does not apply to boyfriend.tv
        var twitterCookie = new SiteCookie("auth_token", "tw1", ".twitter.com", "/", false, true, true, null, null);
        Assert.True(CookieSelector.Applies(twitterCookie, new Uri("https://twitter.com/u/status/1"), now, null));
        Assert.False(CookieSelector.Applies(twitterCookie, new Uri("https://x.com/u/status/1"), now, null));

        var legacyBfCookie = new SiteCookie("PHPSESSID", "bf1", ".boyfriendtv.com", "/", false, true, true, null, null);
        Assert.False(CookieSelector.Applies(legacyBfCookie, new Uri("https://www.boyfriend.tv/videos/1/"), now, null));
    }

    [Fact]
    public void CookieSelector_RejectsPartitionedCookies_InPlainHttpAndNetscapeExport()
    {
        var now = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        var unpartitioned = new SiteCookie("PHPSESSID", "ok", "thisvid.com", "/", true, true, true, now.AddHours(2), null);
        var partitioned = new SiteCookie("cf_clearance", "part", ".thisvid.com", "/", false, true, true, now.AddHours(2),
            new CookiePartition("https://thisvid.com", false));

        var session = new SiteSessionV2(
            AccessOwner.DefaultDesktopScope, "thisvid.com", "s1", 1,
            now, now.AddHours(24), "UA", "UNVERIFIED", null, [unpartitioned, partitioned]);

        var header = CookieSelector.BuildHeader(session, new Uri("https://thisvid.com/videos/1/"), now);
        Assert.Equal("PHPSESSID=ok", header);

        var netscape = CookieSelector.BuildNetscapeCookiesTxt(session, ["thisvid.com"], now);
        Assert.Contains("PHPSESSID\tok", netscape);
        Assert.DoesNotContain("cf_clearance", netscape);
    }

    [Fact]
    public void CookieSelector_OrdersDuplicatePaths_HonorsIndividualExpiryAndRetainUntil()
    {
        var now = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        var rootCookie = new SiteCookie("PHPSESSID", "root", "thisvid.com", "/", true, true, true, null, null);
        var pathCookie = new SiteCookie("PHPSESSID", "acct", "thisvid.com", "/account", true, true, true, now.AddMinutes(30), null);
        var expiredAux = new SiteCookie("kt_ips", "old", "thisvid.com", "/", true, true, false, now.AddSeconds(-1), null);

        var session = new SiteSessionV2(
            AccessOwner.DefaultDesktopScope, "thisvid.com", "s1", 1,
            now, now.AddHours(1), "UA", "UNVERIFIED", null, [rootCookie, pathCookie, expiredAux]);

        var header = CookieSelector.BuildHeader(session, new Uri("https://thisvid.com/account/profile"), now);
        Assert.Equal("PHPSESSID=acct; PHPSESSID=root", header);
        Assert.DoesNotContain("kt_ips=", header);

        // Non-HTTPS, userinfo, non-default port, or past RetainUntil returns empty
        Assert.Equal(string.Empty, CookieSelector.BuildHeader(session, new Uri("http://thisvid.com/account/profile"), now));
        Assert.Equal(string.Empty, CookieSelector.BuildHeader(session, new Uri("https://user@thisvid.com/account/profile"), now));
        Assert.Equal(string.Empty, CookieSelector.BuildHeader(session, new Uri("https://thisvid.com:8443/account/profile"), now));
        Assert.Equal(string.Empty, CookieSelector.BuildHeader(session, new Uri("https://thisvid.com/account/profile"), now.AddHours(1)));
    }

    [Fact]
    public async Task SessionVaultV2_ValidatesAllowlistLimitsAndPartitionCounts_StartsUnverified()
    {
        var now = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        var vault = new BatchSessionVaultService(protector: null, () => now);

        var badProto = await vault.PushV2Async("desktop-owner", new PushSiteSessionV2Request
        {
            ProtocolVersion = 1,
            SiteKey = "thisvid.com",
            Cookies = [new IncomingSiteCookieV2Dto { Name = "PHPSESSID", Value = "v", Domain = "thisvid.com" }]
        });
        Assert.False(badProto.Ok);
        Assert.Equal("UNSUPPORTED_PROTOCOL_VERSION", badProto.Code);

        var badControl = await vault.PushV2Async("desktop-owner", new PushSiteSessionV2Request
        {
            ProtocolVersion = 2,
            SiteKey = "thisvid.com",
            Cookies = [new IncomingSiteCookieV2Dto { Name = "PHPSESSID", Value = "bad;semi", Domain = "thisvid.com" }]
        });
        Assert.False(badControl.Ok);
        Assert.Equal("INVALID_COOKIE_VALUE", badControl.Code);

        var tooMany = Enumerable.Range(1, 26).Select(i => new IncomingSiteCookieV2Dto
        {
            Name = $"kt_{i}",
            Value = "x",
            Domain = "thisvid.com"
        }).ToList();
        var tooManyRes = await vault.PushV2Async("desktop-owner", new PushSiteSessionV2Request
        {
            ProtocolVersion = 2,
            SiteKey = "thisvid.com",
            Cookies = tooMany
        });
        Assert.False(tooManyRes.Ok);
        Assert.Equal("TOO_MANY_COOKIES", tooManyRes.Code);

        var oversizedRes = await vault.PushV2Async("desktop-owner", new PushSiteSessionV2Request
        {
            ProtocolVersion = 2,
            SiteKey = "thisvid.com",
            Cookies =
            [
                new IncomingSiteCookieV2Dto { Name = "kt_a", Value = new string('a', 8100), Domain = "thisvid.com" },
                new IncomingSiteCookieV2Dto { Name = "kt_b", Value = new string('b', 8100), Domain = "thisvid.com" },
                new IncomingSiteCookieV2Dto { Name = "kt_c", Value = new string('c', 500), Domain = "thisvid.com" }
            ]
        });
        Assert.False(oversizedRes.Ok);
        Assert.Equal("COOKIE_PAYLOAD_TOO_LARGE", oversizedRes.Code);

        // Push mix of usable, expired, tracker, and partitioned browser-only cookies
        var okRes = await vault.PushV2Async("desktop-owner", new PushSiteSessionV2Request
        {
            ProtocolVersion = 2,
            SiteKey = "thisvid.com",
            UserAgent = "Mozilla/5.0 FixtureBrowser",
            Cookies =
            [
                new IncomingSiteCookieV2Dto { Name = "PHPSESSID", Value = "secret_sess_v2", Domain = "thisvid.com", HostOnly = true, Secure = true, HttpOnly = true, ExpiresAt = now.AddHours(6).ToUnixTimeSeconds() },
                new IncomingSiteCookieV2Dto { Name = "cf_clearance", Value = "part_val", Domain = ".thisvid.com", HostOnly = false, Secure = true, HttpOnly = true, Partition = new CookiePartitionDto("https://thisvid.com", false) },
                new IncomingSiteCookieV2Dto { Name = "kt_member", Value = "expired_val", Domain = ".thisvid.com", ExpiresAt = now.AddSeconds(-5).ToUnixTimeSeconds() },
                new IncomingSiteCookieV2Dto { Name = "_ga", Value = "GA1.1.1", Domain = ".thisvid.com" }
            ]
        });

        Assert.True(okRes.Ok, okRes.Error);
        Assert.NotNull(okRes.Status);
        Assert.Equal("UNVERIFIED", okRes.Status!.VerificationState);
        Assert.Equal(1, okRes.Status.UsableUnpartitionedCookieCount);
        Assert.Equal(1, okRes.Status.BrowserOnlyCookieCount);
        Assert.Equal(now.AddHours(24), okRes.Status.RetainUntil);
        Assert.Equal(["PHPSESSID"], okRes.Status.CookieNames);
        Assert.DoesNotContain("secret_sess_v2", JsonSerializer.Serialize(okRes.Status), StringComparison.Ordinal);

        // Push never erases an active RateLimited deadline
        var ext = CreateBatchExtension();
        var exchange = new ExtensionServiceExchange();
        var sp = new ServiceCollection().AddSingleton<IExtensionServiceExchange>(exchange).BuildServiceProvider();
        await ext.InitializeAsync(sp);
        KariDownloadsBridge.AttachServices(sp);

        var rateRetryAt = DateTimeOffset.UtcNow.AddMinutes(30);
        await ext.SessionVault.PushV2Async("desktop-owner", new PushSiteSessionV2Request
        {
            ProtocolVersion = 2,
            SiteKey = "thisvid.com",
            Cookies = [new IncomingSiteCookieV2Dto { Name = "PHPSESSID", Value = "first_sess", Domain = "thisvid.com", HostOnly = true }]
        });
        await KariDownloadsBridge.ReportBarrierAsync("thisvid.com", SiteBarrierKind.RateLimited, "429", rateRetryAt, CancellationToken.None);
        var repush = await ext.SessionVault.PushV2Async("desktop-owner", new PushSiteSessionV2Request
        {
            ProtocolVersion = 2,
            SiteKey = "thisvid.com",
            Cookies = [new IncomingSiteCookieV2Dto { Name = "PHPSESSID", Value = "new_sess", Domain = "thisvid.com", HostOnly = true }]
        });
        Assert.True(repush.Ok);
        Assert.Equal("RATE_LIMITED", repush.Status!.BarrierState);
        Assert.NotNull(repush.Status.BarrierRetryAt);
        Assert.False(repush.Status.CanProbe);
    }

    #endregion

    #region DataProtection encryption, fail-closed unreadable store & v1->v2 migration

    [Fact]
    public async Task ProtectedSessionStore_EncryptsAtRest_AndFailsClosedWithoutOverwriting()
    {
        var store = new InMemoryExtensionStore();
        var dp1 = DataProtectionProvider.Create("KariDownloads.Tests.Key1");
        var dp2 = DataProtectionProvider.Create("KariDownloads.Tests.Key2");
        var now = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

        var vault1 = new BatchSessionVaultService(new DataProtectionSessionProtector(dp1), () => now);
        vault1.AttachStore(store, new DataProtectionSessionProtector(dp1));

        var push = await vault1.PushV2Async("desktop-owner", new PushSiteSessionV2Request
        {
            ProtocolVersion = 2,
            SiteKey = "x.com",
            UserAgent = "FixtureUA",
            Cookies = [new IncomingSiteCookieV2Dto { Name = "auth_token", Value = "super_secret_token_99", Domain = ".x.com", Secure = true, HttpOnly = true }]
        });
        Assert.True(push.Ok);

        var rawEncrypted = await store.GetAsync(ProtectedSessionStore.StoreKeyV2);
        Assert.NotNull(rawEncrypted);
        Assert.DoesNotContain("super_secret_token_99", rawEncrypted!, StringComparison.Ordinal);
        Assert.Contains("\"schemaVersion\":2", rawEncrypted!, StringComparison.Ordinal);

        // Same protector reloads cleanly
        var vaultReloaded = new BatchSessionVaultService(new DataProtectionSessionProtector(dp1), () => now);
        vaultReloaded.AttachStore(store, new DataProtectionSessionProtector(dp1));
        var loaded = await vaultReloaded.ListStatusV2Async();
        Assert.Single(loaded);
        Assert.Equal("READY", vaultReloaded.StoreState);

        // Wrong DataProtection key fails closed with SESSION_STORE_UNREADABLE and preserves ciphertext untouched
        var vaultWrongKey = new BatchSessionVaultService(new DataProtectionSessionProtector(dp2), () => now);
        vaultWrongKey.AttachStore(store, new DataProtectionSessionProtector(dp2));
        var err = await Assert.ThrowsAsync<InvalidDataException>(() => vaultWrongKey.ListStatusV2Async());
        Assert.Equal("SESSION_STORE_UNREADABLE", err.Message);
        Assert.Equal("SESSION_STORE_UNREADABLE", vaultWrongKey.StoreState);
        Assert.Equal(rawEncrypted, await store.GetAsync(ProtectedSessionStore.StoreKeyV2));

        // Corrupt JSON envelope also fails closed without wiping
        await store.SetAsync(ProtectedSessionStore.StoreKeyV2, "{corrupt-envelope");
        var vaultCorrupt = new BatchSessionVaultService(new DataProtectionSessionProtector(dp1), () => now);
        vaultCorrupt.AttachStore(store, new DataProtectionSessionProtector(dp1));
        await Assert.ThrowsAsync<InvalidDataException>(() => vaultCorrupt.ListStatusV2Async());
        Assert.Equal("SESSION_STORE_UNREADABLE", vaultCorrupt.StoreState);
        Assert.Equal("{corrupt-envelope", await store.GetAsync(ProtectedSessionStore.StoreKeyV2));
    }

    [Fact]
    public async Task SessionVault_MigratesV1NetscapeSafely_AndClearsV1Idempotently()
    {
        var store = new InMemoryExtensionStore();
        var dp = DataProtectionProvider.Create("KariDownloads.Tests.Migration");
        var now = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

        var legacyPayload = JsonSerializer.Serialize(new[]
        {
            new
            {
                siteKey = "thisvid.com",
                cookieHeader = "PHPSESSID=legacy123; _ga=GA1.2.3",
                netscapeCookiesText = "# Netscape HTTP Cookie File\nthisvid.com\tFALSE\t/\tTRUE\t1893456000\tPHPSESSID\tlegacy123\n.thisvid.com\tTRUE\t/\tFALSE\t1893456000\t_ga\tGA1.2.3\n",
                cookieNames = new[] { "PHPSESSID", "_ga" },
                userAgent = "LegacyUA/1.0",
                capturedAt = now.AddMinutes(-15),
                expiresAt = now.AddHours(12),
                barrierState = "READY"
            }
        });
        await store.SetAsync(ProtectedSessionStore.LegacyStoreKeyV1, legacyPayload);

        var vault = new BatchSessionVaultService(new DataProtectionSessionProtector(dp), () => now);
        vault.AttachStore(store, new DataProtectionSessionProtector(dp));

        var status = await vault.ListStatusV2Async();
        var entry = Assert.Single(status);
        Assert.Equal("thisvid.com", entry.SiteKey);
        Assert.Equal("UNVERIFIED", entry.VerificationState);
        Assert.Equal(["PHPSESSID"], entry.CookieNames); // _ga stripped during migration

        // v1 cleared to empty tombstone; v2 encrypted at rest
        Assert.Equal(string.Empty, await store.GetAsync(ProtectedSessionStore.LegacyStoreKeyV1));
        var v2Raw = await store.GetAsync(ProtectedSessionStore.StoreKeyV2);
        Assert.NotNull(v2Raw);
        Assert.DoesNotContain("legacy123", v2Raw!, StringComparison.Ordinal);

        // Idempotent second hydration from v2
        var vault2 = new BatchSessionVaultService(new DataProtectionSessionProtector(dp), () => now);
        vault2.AttachStore(store, new DataProtectionSessionProtector(dp));
        var status2 = await vault2.ListStatusV2Async();
        Assert.Single(status2);
        Assert.Equal("thisvid.com", status2[0].SiteKey);
    }

    #endregion

    #region CSRF Origin check & authentication enforcement

    [Fact]
    public void AccessApiPolicy_EnforcesAuthenticationAndCsrfOrigin()
    {
        // 1. Unauthenticated request -> 401
        var unauth = new DefaultHttpContext();
        var unauthResult = AccessApiPolicy.EnsureAuthorized(unauth, isMutation: false);
        Assert.NotNull(unauthResult);
        Assert.Equal(StatusCodes.Status401Unauthorized, GetStatusCode(unauthResult!));

        // 2. Authenticated cookie session (no Bearer) with cross-origin Origin on mutation -> 403
        var csrfBad = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "kari")], "CoveCookie"))
        };
        csrfBad.Request.Host = new HostString("127.0.0.1", 5073);
        csrfBad.Request.Headers.Origin = "https://evil.example";
        var csrfResult = AccessApiPolicy.EnsureAuthorized(csrfBad, isMutation: true);
        Assert.NotNull(csrfResult);
        Assert.Equal(StatusCodes.Status403Forbidden, GetStatusCode(csrfResult!));

        // 3. Same-origin mutation -> allowed
        var sameOrigin = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "kari")], "CoveCookie"))
        };
        sameOrigin.Request.Host = new HostString("127.0.0.1", 5073);
        sameOrigin.Request.Headers.Origin = "http://127.0.0.1:5073";
        Assert.Null(AccessApiPolicy.EnsureAuthorized(sameOrigin, isMutation: true));

        // 4. Extension origin -> allowed
        var extOrigin = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "kari")], "CoveCookie"))
        };
        extOrigin.Request.Host = new HostString("127.0.0.1", 5073);
        extOrigin.Request.Headers.Origin = "chrome-extension://abcdefghijklmnop";
        Assert.Null(AccessApiPolicy.EnsureAuthorized(extOrigin, isMutation: true));

        // 5. Bearer-authenticated mutation -> allowed even with Origin header
        var bearer = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "kari")], "CovePat"))
        };
        bearer.Request.Host = new HostString("127.0.0.1", 5073);
        bearer.Request.Headers.Authorization = "Bearer pat_fixture_token";
        bearer.Request.Headers.Origin = "https://external-client.example";
        Assert.Null(AccessApiPolicy.EnsureAuthorized(bearer, isMutation: true));
    }

    private sealed class StubPrincipalAccessor(Cove.Core.Auth.CovePrincipal current) : Cove.Core.Auth.ICurrentPrincipalAccessor
    {
        public Cove.Core.Auth.CovePrincipal Current { get; private set; } = current;
        public void Set(Cove.Core.Auth.CovePrincipal principal) => Current = principal;
    }

    [Fact]
    public void AccessApiPolicy_SupportsCoveCurrentPrincipalAccessor_AndRejectsAnonymousOrShareLink()
    {
        DefaultHttpContext BuildContext(Cove.Core.Auth.CovePrincipal principal, bool authenticatedClaimsUser = false)
        {
            var services = new ServiceCollection()
                .AddSingleton<Cove.Core.Auth.ICurrentPrincipalAccessor>(new StubPrincipalAccessor(principal))
                .BuildServiceProvider();
            var ctx = new DefaultHttpContext { RequestServices = services };
            ctx.Request.Host = new HostString("127.0.0.1", 5073);
            if (authenticatedClaimsUser)
                ctx.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "kari")], "CoveCookie"));
            return ctx;
        }

        // 1. ApiToken principal without ASP.NET ClaimsIdentity -> allowed
        var emptySet = new HashSet<string>(StringComparer.Ordinal);
        var apiTokenCtx = BuildContext(new Cove.Core.Auth.CovePrincipal { Kind = Cove.Core.Auth.PrincipalKind.ApiToken, UserId = null, Username = "ops", Roles = emptySet, Permissions = emptySet });
        Assert.Null(AccessApiPolicy.EnsureAuthorized(apiTokenCtx, isMutation: false));

        // 2. User principal without ASP.NET ClaimsIdentity -> read allowed, cross-origin mutation without Bearer -> 403
        var userReadCtx = BuildContext(new Cove.Core.Auth.CovePrincipal { Kind = Cove.Core.Auth.PrincipalKind.User, UserId = 1, Username = "kari", Roles = emptySet, Permissions = emptySet });
        Assert.Null(AccessApiPolicy.EnsureAuthorized(userReadCtx, isMutation: false));
        var userCsrfCtx = BuildContext(new Cove.Core.Auth.CovePrincipal { Kind = Cove.Core.Auth.PrincipalKind.User, UserId = 1, Username = "kari", Roles = emptySet, Permissions = emptySet });
        userCsrfCtx.Request.Headers.Origin = "https://evil.example";
        Assert.Equal(StatusCodes.Status403Forbidden, GetStatusCode(AccessApiPolicy.EnsureAuthorized(userCsrfCtx, isMutation: true)!));

        // 3. System principal -> allowed
        var systemCtx = BuildContext(Cove.Core.Auth.CovePrincipal.System());
        Assert.Null(AccessApiPolicy.EnsureAuthorized(systemCtx, isMutation: false));

        // 4. Anonymous principal -> 401
        var anonCtx = BuildContext(Cove.Core.Auth.CovePrincipal.Anonymous("127.0.0.1", "test"));
        Assert.Equal(StatusCodes.Status401Unauthorized, GetStatusCode(AccessApiPolicy.EnsureAuthorized(anonCtx, isMutation: false)!));

        // 5. ShareLink principal even with authenticated ClaimsIdentity -> 401
        var shareCtx = BuildContext(new Cove.Core.Auth.CovePrincipal { Kind = Cove.Core.Auth.PrincipalKind.ShareLink, UserId = null, Username = "share", Roles = emptySet, Permissions = emptySet }, authenticatedClaimsUser: true);
        Assert.Equal(StatusCodes.Status401Unauthorized, GetStatusCode(AccessApiPolicy.EnsureAuthorized(shareCtx, isMutation: false)!));
    }

    private static int? GetStatusCode(IResult result)
        => result is IStatusCodeHttpResult sc ? sc.StatusCode : null;

    #endregion

    #region Effective headers & Referer sanitization

    [Fact]
    public void EffectiveHeaders_SessionUaOverridesCaller_RejectsUnapproved_SanitizesReferer()
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "https://cdn.example.com/media/1.mp4");
        req.Headers.TryAddWithoutValidation("User-Agent", "OldDefault");

        var session = new RequestSessionContext("thisvid.com", "s1", 1, "PHPSESSID=fixture", "BrowserFixtureUA", "browser-session");
        EffectiveHeaders.Apply(req, new Dictionary<string, string>
        {
            ["User-Agent"] = "StaleCallerUA",
            ["Referer"] = "https://thisvid.com/videos/scene/?token=signed#frag"
        }, session, "FallbackUA");

        Assert.Equal("BrowserFixtureUA", req.Headers.GetValues("User-Agent").Single());
        Assert.Equal("PHPSESSID=fixture", req.Headers.GetValues("Cookie").Single());
        Assert.Equal("https://thisvid.com/", req.Headers.GetValues("Referer").Single());

        // Same-host Referer preserves path while stripping query/fragment/userinfo
        var sameHostRef = EffectiveHeaders.SanitizeReferer(
            "https://user:pass@thisvid.com/videos/scene/?signed=1#top",
            new Uri("https://thisvid.com/get_file/1/abc/1.mp4"));
        Assert.Equal("https://thisvid.com/videos/scene/", sameHostRef);
        Assert.Null(EffectiveHeaders.SanitizeReferer("javascript:alert(1)", new Uri("https://thisvid.com/")));

        // Unapproved & control-character headers rejected
        Assert.Throws<ArgumentException>(() => EffectiveHeaders.Apply(
            new HttpRequestMessage(HttpMethod.Get, "https://thisvid.com/"),
            new Dictionary<string, string> { ["Cookie"] = "injected=1" },
            null));
        Assert.Throws<ArgumentException>(() => EffectiveHeaders.Apply(
            new HttpRequestMessage(HttpMethod.Get, "https://thisvid.com/"),
            new Dictionary<string, string> { ["Authorization"] = "Bearer secret" },
            null));
        Assert.Throws<ArgumentException>(() => EffectiveHeaders.Apply(
            new HttpRequestMessage(HttpMethod.Get, "https://thisvid.com/"),
            new Dictionary<string, string> { ["Accept"] = "text/html\r\nX-Injected: 1" },
            null));
    }

    #endregion

    #region SSRF / IPv4 / IPv6 / redirect protection

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("10.0.0.1", true)]
    [InlineData("172.16.5.4", true)]
    [InlineData("192.168.1.10", true)]
    [InlineData("169.254.169.254", true)]
    [InlineData("100.64.0.1", true)]
    [InlineData("0.0.0.0", true)]
    [InlineData("::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("fc00::1", true)]
    [InlineData("2001:db8::1", true)]
    [InlineData("::ffff:127.0.0.1", true)]
    [InlineData("::ffff:169.254.169.254", true)]
    [InlineData("1.1.1.1", false)]
    [InlineData("2606:4700:4700::1111", false)]
    public void UrlPolicy_DetectsPrivateAndReservedIps_Ipv4AndIpv6(string ipText, bool expectedPrivate)
    {
        var ip = IPAddress.Parse(ipText);
        Assert.Equal(expectedPrivate, UrlPolicy.IsPrivateOrReservedIp(ip));
    }

    [Theory]
    [InlineData("http://thisvid.com/videos/1/")]
    [InlineData("https://thisvid.com:8443/videos/1/")]
    [InlineData("https://user:pass@thisvid.com/videos/1/")]
    [InlineData("https://localhost/videos/1/")]
    [InlineData("https://127.0.0.1/videos/1/")]
    [InlineData("https://box.local/videos/1/")]
    [InlineData("https://node.ts.net/videos/1/")]
    [InlineData("https://evil.example/videos/1/")]
    public void UrlPolicy_RejectsUnsafeOrDisallowedTargets(string rawUrl)
    {
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "thisvid.com" };
        Assert.Throws<InvalidOperationException>(() =>
            UrlPolicy.ValidateUri(new Uri(rawUrl), allowed, requireHttps: true));
    }

    [Fact]
    public async Task RequestExecutor_BlocksUnsafeRedirects_AndReResolvesCookiesPerHop()
    {
        var now = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        SiteRequestGate.Clock = () => now;
        SiteRequestGate.Delay = (_, _) => Task.CompletedTask;

        // 1. HTTPS -> HTTP downgrade rejected
        using var downgradeClient = new HttpClient(new StubHandler(_ =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.Redirect);
            r.Headers.Location = new Uri("http://thisvid.com/videos/1/");
            return r;
        }));
        var downgradeEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RequestExecutor.FetchDocumentAsync(downgradeClient, new Uri("https://thisvid.com/videos/1/"), AccessOperation.Page, CancellationToken.None));
        Assert.Equal("REDIRECT_SCHEME_DOWNGRADE", downgradeEx.Message);

        // 2. Redirect to unapproved host rejected
        using var offHostClient = new HttpClient(new StubHandler(_ =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.Redirect);
            r.Headers.Location = new Uri("https://evil.example/steal");
            return r;
        }));
        var offHostEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RequestExecutor.FetchDocumentAsync(offHostClient, new Uri("https://thisvid.com/videos/1/"), AccessOperation.Page, CancellationToken.None));
        Assert.Equal("DESTINATION_NOT_ALLOWED", offHostEx.Message);

        // 3. Redirect loop rejected
        using var loopClient = new HttpClient(new StubHandler(req =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.Redirect);
            r.Headers.Location = req.RequestUri!.AbsolutePath.EndsWith("/a", StringComparison.Ordinal)
                ? new Uri("https://thisvid.com/b")
                : new Uri("https://thisvid.com/a");
            return r;
        }));
        var loopEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RequestExecutor.FetchDocumentAsync(loopClient, new Uri("https://thisvid.com/a"), AccessOperation.Page, CancellationToken.None));
        Assert.Equal("REDIRECT_LOOP_DETECTED", loopEx.Message);

        // 4. Max redirects (> 5) rejected
        var hopCount = 0;
        using var maxHopClient = new HttpClient(new StubHandler(_ =>
        {
            hopCount++;
            var r = new HttpResponseMessage(HttpStatusCode.Redirect);
            r.Headers.Location = new Uri($"https://thisvid.com/hop-{hopCount}");
            return r;
        }));
        var maxHopEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RequestExecutor.FetchDocumentAsync(maxHopClient, new Uri("https://thisvid.com/hop-0"), AccessOperation.Page, CancellationToken.None));
        Assert.Equal("REDIRECT_LIMIT_EXCEEDED", maxHopEx.Message);

        // 5. Cross-domain redirect (boyfriendtv.com -> www.boyfriend.tv) re-resolves cookies per destination
        var observedCookiesByHost = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var exchange = new ExtensionServiceExchange();
        var batchExt = CreateBatchExtension();
        var sp = new ServiceCollection().AddSingleton<IExtensionServiceExchange>(exchange).BuildServiceProvider();
        await batchExt.InitializeAsync(sp);
        KariDownloadsBridge.AttachServices(sp);

        await batchExt.SessionVault.PushV2Async("desktop-owner", new PushSiteSessionV2Request
        {
            ProtocolVersion = 2,
            SiteKey = "boyfriend.tv",
            UserAgent = "FixtureUA",
            Cookies = [new IncomingSiteCookieV2Dto { Name = "PHPSESSID", Value = "bf_tv_only", Domain = "www.boyfriend.tv", HostOnly = true }]
        });

        using var crossHostClient = new HttpClient(new StubHandler(req =>
        {
            var host = req.RequestUri!.IdnHost;
            observedCookiesByHost[host] = req.Headers.TryGetValues("Cookie", out var vals) ? string.Join("; ", vals) : null;
            if (host == "boyfriendtv.com")
            {
                var r = new HttpResponseMessage(HttpStatusCode.MovedPermanently);
                r.Headers.Location = new Uri("https://www.boyfriend.tv/videos/1/test/");
                return r;
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<html>playerConfig</html>", Encoding.UTF8, "text/html")
            };
        }));

        var doc = await RequestExecutor.FetchDocumentAsync(
            crossHostClient,
            new Uri("https://boyfriendtv.com/videos/1/test/"),
            AccessOperation.Page,
            CancellationToken.None);

        Assert.Equal("https://www.boyfriend.tv/videos/1/test/", doc.FinalUri.AbsoluteUri);
        Assert.Null(observedCookiesByHost["boyfriendtv.com"]);
        Assert.Equal("PHPSESSID=bf_tv_only", observedCookiesByHost["www.boyfriend.tv"]);
    }

    #endregion

    #region Finite 90s gate lease & stale release

    [Fact]
    public async Task BridgeHub_ReclaimsExpired90sLease_AndIgnoresStaleRelease()
    {
        var now = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        var hub = new KariDownloadsBridgeHub(clock: () => now);

        // 1. Caller A acquires lease L1 and never releases (orphaned)
        var acq1Json = await hub.HandleAsync("gate.acquire",
            JsonSerializer.Serialize(new { host = "thisvid.com", minIntervalMs = 0, nowUtc = now }),
            CancellationToken.None);
        var acq1 = JsonSerializer.Deserialize<KariDownloadsBridge.GateAcquireResponse>(acq1Json!, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        Assert.True(acq1.Allowed);
        Assert.NotNull(acq1.LeaseId);

        // 2. Advance past 90s TTL -> Caller B reclaims lease L2
        now = now.AddSeconds(91);
        var acq2Json = await hub.HandleAsync("gate.acquire",
            JsonSerializer.Serialize(new { host = "thisvid.com", minIntervalMs = 0, nowUtc = now }),
            CancellationToken.None);
        var acq2 = JsonSerializer.Deserialize<KariDownloadsBridge.GateAcquireResponse>(acq2Json!, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        Assert.True(acq2.Allowed);
        Assert.NotEqual(acq1.LeaseId, acq2.LeaseId);

        // 3. Stale release with L1 must NOT unlock L2!
        await hub.HandleAsync("gate.release",
            JsonSerializer.Serialize(new { host = "thisvid.com", leaseId = acq1.LeaseId, minIntervalMs = 0, nowUtc = now }),
            CancellationToken.None);

        // Caller C attempts to acquire while L2 is still active (within 90s) -> must wait until L2 is released
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            hub.HandleAsync("gate.acquire",
                JsonSerializer.Serialize(new { host = "thisvid.com", minIntervalMs = 0, nowUtc = now }),
                cts.Token));

        // 4. Releasing with matching L2 unlocks the gate for Caller C
        await hub.HandleAsync("gate.release",
            JsonSerializer.Serialize(new { host = "thisvid.com", leaseId = acq2.LeaseId, minIntervalMs = 0, nowUtc = now }),
            CancellationToken.None);
        var acq3Json = await hub.HandleAsync("gate.acquire",
            JsonSerializer.Serialize(new { host = "thisvid.com", minIntervalMs = 0, nowUtc = now }),
            CancellationToken.None);
        var acq3 = JsonSerializer.Deserialize<KariDownloadsBridge.GateAcquireResponse>(acq3Json!, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        Assert.True(acq3.Allowed);
    }

    #endregion

    #region Multi-video #cove-media= isolation & revision-keyed cache

    [Fact]
    public async Task InlineMetadataBridge_IsolatesMultiVideoCoveMediaFragments()
    {
        var now = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        var exchange = new ExtensionServiceExchange();
        var hub = new KariDownloadsBridgeHub(clock: () => now);
        exchange.Publish("karinauts.tools.batch-downloader", hub.AsDelegate());
        KariDownloadsBridge.AttachServices(new ServiceCollection().AddSingleton<IExtensionServiceExchange>(exchange).BuildServiceProvider());

        const string url1 = "https://x.com/creator/status/12345#cove-media=m1";
        const string url2 = "https://x.com/creator/status/12345#cove-media=m2";

        await KariDownloadsBridge.RecordInlineVideoMetadataAsync(
            new ScrapedVideoDto { Title = "First Clip", StudioName = "Creator", Urls = ["https://x.com/creator/status/12345"] },
            CancellationToken.None,
            exactRequestUrl: url1);

        await KariDownloadsBridge.RecordInlineVideoMetadataAsync(
            new ScrapedVideoDto { Title = "Second Clip", StudioName = "Creator", Urls = ["https://x.com/creator/status/12345"] },
            CancellationToken.None,
            exactRequestUrl: url2);

        var got1 = await KariDownloadsBridge.TryGetInlineVideoMetadataAsync([url1], CancellationToken.None);
        var got2 = await KariDownloadsBridge.TryGetInlineVideoMetadataAsync([url2], CancellationToken.None);
        var gotUnrelated = await KariDownloadsBridge.TryGetInlineVideoMetadataAsync(["https://x.com/creator/status/12345#cove-media=m3"], CancellationToken.None);

        Assert.Equal("First Clip", got1?.Title);
        Assert.Equal("Second Clip", got2?.Title);
        Assert.Null(gotUnrelated);
    }

    #endregion

    #region WaitingForAccess mixed-site queue continuation

    [Fact]
    public async Task BatchQueue_MixedSites_ContinuesOtherSitesWhenOneHostHitsBarrier()
    {
        var store = new InMemoryExtensionStore();
        var downloaderService = new MixedSiteDownloaderService();
        var scopeFactory = new FakeScopeFactory(downloaderService);
        var queueService = new BatchDownloadQueueService();
        queueService.AttachStore(store);

        var retryAt = DateTimeOffset.UtcNow.AddMinutes(15);
        downloaderService.OnDownload = (req, _) =>
        {
            if (req.Url.Contains("boyfriend.tv", StringComparison.OrdinalIgnoreCase))
            {
                var ex = new InvalidOperationException("boyfriend.tv is rate-limiting requests (RATE_LIMITED).");
                ex.Data["KariBarrier"] = "RateLimited";
                ex.Data["KariAccessCode"] = "RATE_LIMITED";
                ex.Data["KariSiteKey"] = "boyfriend.tv";
                ex.Data["KariHost"] = "boyfriend.tv";
                ex.Data["KariRetryAt"] = retryAt.ToString("O");
                throw ex;
            }

            return Task.FromResult<DownloaderImportResult?>(new DownloaderImportResult("/library/thisvid.mp4", 777));
        };

        await queueService.EnqueueAsync(new BatchQueueApiRequest
        {
            Items =
            [
                new BatchQueueItemInput { Url = "https://www.boyfriend.tv/videos/1/a/", DownloaderId = "bf", Label = "BF 1", Entity = "Video" },
                new BatchQueueItemInput { Url = "https://thisvid.com/videos/2/b/", DownloaderId = "tv", Label = "TV 2", Entity = "Video" },
                new BatchQueueItemInput { Url = "https://www.boyfriend.tv/videos/3/c/", DownloaderId = "bf", Label = "BF 3", Entity = "Video" }
            ],
            AutoStart = true
        }, downloaderService, scopeFactory: null, jobService: null);

        await queueService.RunQueueProcessorLoopAsync(scopeFactory, null, CancellationToken.None);

        var state = await queueService.GetStateAsync();
        Assert.Equal("WaitingForAccess", state.RunnerStatus);
        Assert.Equal(1, state.CompletedCount);
        Assert.Equal(2, state.PendingCount);
        Assert.Equal(0, state.FailedCount);

        var bf1 = state.Items[0];
        var tv2 = state.Items[1];
        var bf3 = state.Items[2];

        Assert.Equal("Pending", bf1.Status);
        Assert.Equal("WaitingForAccess", bf1.Stage);
        Assert.Equal("RATE_LIMITED", bf1.AccessCode);

        Assert.Equal("Completed", tv2.Status);
        Assert.Equal(777, tv2.ImportedEntityId);

        Assert.Equal("Pending", bf3.Status);
        Assert.Equal("WaitingForAccess", bf3.Stage);
    }

    #endregion

    #region MetadataRepairQueue idempotency & lifecycle

    [Fact]
    public async Task MetadataRepairQueue_EnforcesIdempotency_WakeSiteAndMaxAttempts()
    {
        var store = new InMemoryExtensionStore();
        var queue = new MetadataRepairQueue();
        queue.AttachStore(store);
        var now = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

        var job = new MetadataRepairJobDto
        {
            IdempotencyKey = "video:42:metadata-v2",
            EntityId = 42,
            EntityType = "video",
            SourceUrl = "https://thisvid.com/videos/demo/",
            SiteKey = "thisvid.com",
            CreatedAt = now
        };

        Assert.True(await queue.EnqueueOnceAsync(job));
        Assert.False(await queue.EnqueueOnceAsync(job)); // Idempotent duplicate rejected

        var otherSiteJob = new MetadataRepairJobDto
        {
            IdempotencyKey = "video:43:metadata-v2",
            EntityId = 43,
            EntityType = "video",
            SourceUrl = "https://www.boyfriend.tv/videos/1/demo/",
            SiteKey = "boyfriend.tv",
            CreatedAt = now
        };
        Assert.True(await queue.EnqueueOnceAsync(otherSiteJob));

        await queue.MarkWaitingForAccessAsync(job.IdempotencyKey, "RATE_LIMITED", now.AddMinutes(10));
        await queue.MarkWaitingForAccessAsync(otherSiteJob.IdempotencyKey, "RATE_LIMITED", now.AddMinutes(10));

        // Before NotBefore -> 0 woken
        Assert.Equal(0, await queue.WakeSiteAsync("thisvid.com", now.AddMinutes(5)));
        // At/after NotBefore -> only thisvid.com woken
        Assert.Equal(1, await queue.WakeSiteAsync("thisvid.com", now.AddMinutes(10)));

        var list = await queue.ListAsync();
        Assert.Equal("Pending", list.Single(j => j.IdempotencyKey == job.IdempotencyKey).State);
        Assert.Equal("WaitingForAccess", list.Single(j => j.IdempotencyKey == otherSiteJob.IdempotencyKey).State);

        // Transient attempts cap at 3 -> Failed
        await queue.MarkAttemptFailedAsync(job.IdempotencyKey, "NET_1");
        await queue.MarkAttemptFailedAsync(job.IdempotencyKey, "NET_2");
        Assert.Equal("Pending", (await queue.ListAsync()).Single(j => j.IdempotencyKey == job.IdempotencyKey).State);
        await queue.MarkAttemptFailedAsync(job.IdempotencyKey, "NET_3");
        Assert.Equal("Failed", (await queue.ListAsync()).Single(j => j.IdempotencyKey == job.IdempotencyKey).State);

        await queue.MarkCompletedAsync(otherSiteJob.IdempotencyKey);
        Assert.Equal("Completed", (await queue.ListAsync()).Single(j => j.IdempotencyKey == otherSiteJob.IdempotencyKey).State);
    }

    #endregion

    #region ThisVid enableYtDlpFallback & EXTRACTOR_CHANGED + provider conformance

    [Fact]
    public async Task ThisvidDownloader_ExtractorChangedAndOptInYtDlpFallback()
    {
        const string pageUrl = "https://thisvid.com/videos/changed-layout/";
        const string changedHtml = "<html><head><title>Changed Layout - ThisVid</title></head><body><div>new player format</div></body></html>";
        const string fallbackStreamUrl = "https://media.thisvid.com/contents/videos/9000/9001/9001_720p.mp4";

        // 1. Default (enableYtDlpFallback disabled) -> throws EXTRACTOR_CHANGED
        using var harnessDisabled = new FakeDownloaderHost().MapHtml(pageUrl, changedHtml);
        var runnerCalls = 0;
        var extDisabled = new ThisvidDownloaderExtension((_, _, _, _) =>
        {
            runnerCalls++;
            return Task.FromResult((0, "{}", ""));
        });
        await extDisabled.InitializeAsync(harnessDisabled.Services);

        var disabledEx = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => extDisabled.DownloadAsync(
            new DownloaderRequest(ThisvidDownloaderExtension.PrimaryDownloaderId, pageUrl, DownloaderEntity.Video, new DownloaderPermissions(["thisvid.com"])),
            harnessDisabled,
            CancellationToken.None));
        Assert.Equal("ExtractorChanged", disabledEx.Data["KariBarrier"]?.ToString());
        Assert.Equal("EXTRACTOR_CHANGED", disabledEx.Data["KariAccessCode"]?.ToString());
        Assert.Equal(0, runnerCalls);

        // 2. Opt-in enabled + runner fails -> throws EXTRACTOR_CHANGED
        var configEnabled = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["enableYtDlpFallback"] = "true" })
            .Build();
        using var harnessFail = new FakeDownloaderHost().MapHtml(pageUrl, changedHtml);
        var spFail = new ServiceCollection()
            .AddSingleton(harnessFail.HttpClients)
            .AddSingleton<IConfiguration>(configEnabled)
            .BuildServiceProvider();
        var extFail = new ThisvidDownloaderExtension((_, _, _, _) =>
        {
            runnerCalls++;
            return Task.FromResult((1, "", "ERROR: Unable to extract video url"));
        });
        await extFail.InitializeAsync(spFail);

        var failEx = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => extFail.DownloadAsync(
            new DownloaderRequest(ThisvidDownloaderExtension.PrimaryDownloaderId, pageUrl, DownloaderEntity.Video, new DownloaderPermissions(["thisvid.com"])),
            harnessFail,
            CancellationToken.None));
        Assert.Equal(1, runnerCalls);
        Assert.Equal("EXTRACTOR_CHANGED", failEx.Data["KariAccessCode"]?.ToString());

        // 3. Opt-in enabled + runner succeeds -> resolves streams and downloads
        using var harnessSuccess = new FakeDownloaderHost()
            .MapHtml(pageUrl, changedHtml)
            .MapBytes(fallbackStreamUrl, [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70], "video/mp4");
        var spSuccess = new ServiceCollection()
            .AddSingleton(harnessSuccess.HttpClients)
            .AddSingleton<IConfiguration>(configEnabled)
            .BuildServiceProvider();
        var extSuccess = new ThisvidDownloaderExtension((_, args, _, _) =>
        {
            Assert.Contains("--use-extractors", args);
            Assert.Contains("thisvid.*", args);
            var json = JsonSerializer.Serialize(new
            {
                id = "9001",
                title = "Fallback Resolved Clip",
                upload_date = "20261218",
                formats = new[]
                {
                    new { format_id = "mp4-720", url = fallbackStreamUrl, ext = "mp4", vcodec = "h264", acodec = "aac", height = 720 }
                }
            });
            return Task.FromResult((0, json, ""));
        });
        await extSuccess.InitializeAsync(spSuccess);

        var result = await extSuccess.DownloadAsync(
            new DownloaderRequest(ThisvidDownloaderExtension.PrimaryDownloaderId, pageUrl, DownloaderEntity.Video, new DownloaderPermissions(["thisvid.com", "media.thisvid.com"])),
            harnessSuccess,
            CancellationToken.None);
        Assert.NotNull(result);
        Assert.Equal("Fallback Resolved Clip.mp4", result!.OriginalFilename);

        // 4. Age-verification gate NEVER escalates to yt-dlp even when enabled
        const string ageGateHtml = "<html><head><title>Age verification required</title></head><body><div class=\"agegate\">Age verification required</div></body></html>";
        using var harnessAge = new FakeDownloaderHost().MapHtml("https://thisvid.com/videos/gated-1/", ageGateHtml);
        var spAge = new ServiceCollection()
            .AddSingleton(harnessAge.HttpClients)
            .AddSingleton<IConfiguration>(configEnabled)
            .BuildServiceProvider();
        var ageRunnerCalls = 0;
        var extAge = new ThisvidDownloaderExtension((_, _, _, _) =>
        {
            ageRunnerCalls++;
            return Task.FromResult((0, "{}", ""));
        });
        await extAge.InitializeAsync(spAge);

        var ageEx = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => extAge.DownloadAsync(
            new DownloaderRequest(ThisvidDownloaderExtension.PrimaryDownloaderId, "https://thisvid.com/videos/gated-1/", DownloaderEntity.Video, new DownloaderPermissions(["thisvid.com"])),
            harnessAge,
            CancellationToken.None));
        Assert.Equal("AgeVerificationRequired", ageEx.Data["KariBarrier"]?.ToString());
        Assert.Equal(0, ageRunnerCalls);
    }

    [Fact]
    public void ProviderConformance_AllSiteProvidersLinkSharedAccessAndScaffolderUsesRequestExecutor()
    {
        var repoRoot = RepoRoot();
        var siteExtensions = new[]
        {
            "BatchDownloader",
            "BoyfriendtvDownloader", "BoyfriendtvScraper",
            "Gay0dayDownloader", "Gay0dayScraper",
            "GayFappyDownloader", "GayFappyScraper",
            "GayporntubeDownloader", "GayporntubeScraper",
            "JustTheGaysComDownloader", "JustTheGaysComScraper",
            "JustTheGaysTvDownloader", "JustTheGaysTvScraper",
            "ThisvidDownloader", "ThisvidScraper",
            "XcomDownloader"
        };

        foreach (var extName in siteExtensions)
        {
            var csprojPath = Path.Combine(repoRoot, "extensions", extName, $"{extName}.csproj");
            Assert.True(File.Exists(csprojPath), $"Missing csproj: {csprojPath}");
            var csproj = File.ReadAllText(csprojPath);
            Assert.Contains(@"..\Shared\KariDownloadsBridge.cs", csproj, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(@"..\Shared\SiteRequestGate.cs", csproj, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(@"..\Shared\Access\*.cs", csproj, StringComparison.OrdinalIgnoreCase);

            var extCsPath = Path.Combine(repoRoot, "extensions", extName, $"{extName}Extension.cs");
            var extCs = File.ReadAllText(extCsPath);
            Assert.Contains("KariDownloadsBridge.AttachServices", extCs, StringComparison.Ordinal);
        }

        // Non-Boyfriendtv providers must not use legacy ScraperUtilities.FetchHtmlAsync
        foreach (var file in Directory.EnumerateFiles(Path.Combine(repoRoot, "extensions"), "*Extension.cs", SearchOption.AllDirectories)
                     .Where(f => !f.Contains("\\bin\\", StringComparison.OrdinalIgnoreCase) && !f.Contains("\\obj\\", StringComparison.OrdinalIgnoreCase)))
        {
            var code = File.ReadAllText(file);
            Assert.DoesNotContain("ScraperUtilities.FetchHtmlAsync", code, StringComparison.Ordinal);
        }

        // Scaffolder templates must wire Shared/Access, SiteRequestGate, AttachServices, and RequestExecutor
        var scaffolder = File.ReadAllText(Path.Combine(repoRoot, "scripts", "new-extension.mjs"));
        Assert.Contains(@"Shared\\Access\\*.cs", scaffolder, StringComparison.Ordinal);
        Assert.Contains(@"Shared\\SiteRequestGate.cs", scaffolder, StringComparison.Ordinal);
        Assert.Contains("KariDownloadsBridge.AttachServices", scaffolder, StringComparison.Ordinal);
        Assert.Contains("RequestExecutor.FetchDocumentAsync", scaffolder, StringComparison.Ordinal);
        Assert.DoesNotContain("ScraperUtilities.FetchHtmlAsync", scaffolder, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SessionVault_RateLimitedBarrier_DoesNotRequireUserAction_AndExpiresToReady()
    {
        var now = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        var vault = new BatchSessionVaultService(protector: null, () => now);
        var retryAt = now.AddMinutes(10);

        var reportType = typeof(BatchSessionVaultService).Assembly.GetType("KariDownloads.Shared.BridgedBarrierReport", throwOnError: true)!;
        var report = Activator.CreateInstance(reportType, "boyfriend.tv", "RATE_LIMITED", "Rate limited", (DateTimeOffset?)retryAt)!;
        var reportMethod = typeof(BatchSessionVaultService).GetMethod("ReportBarrierAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)!;
        await (Task)reportMethod.Invoke(vault, [report, CancellationToken.None])!;

        var active = await vault.ListStatusV2Async();
        var item = Assert.Single(active, s => s.SiteKey == "boyfriend.tv");
        Assert.Equal("RATE_LIMITED", item.BarrierState);
        Assert.Equal(retryAt, item.BarrierRetryAt);
        Assert.False(item.RequiresUserAction);

        // Once RetryAt passes, status reports READY instead of stale RATE_LIMITED.
        now = retryAt.AddSeconds(1);
        var expired = await vault.ListStatusV2Async();
        var afterExpiry = Assert.Single(expired, s => s.SiteKey == "boyfriend.tv");
        Assert.Equal("READY", afterExpiry.BarrierState);
        Assert.Null(afterExpiry.BarrierRetryAt);

        // Explicit clear on successful download also resets RATE_LIMITED immediately.
        now = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        await vault.ClearRateLimitBarrierAsync("https://www.boyfriendtv.com/videos/1426460/selector/");
        var cleared = await vault.ListStatusV2Async();
        Assert.Equal("READY", Assert.Single(cleared, s => s.SiteKey == "boyfriend.tv").BarrierState);
    }

    [Fact]
    public async Task SessionInvalidation_ClearsNonRateLimitHostGateAndWakesQueue_WhilePreservingRateLimit()
    {
        var now = DateTimeOffset.UtcNow;
        SiteRequestGate.Clock = () => now;
        SiteRequestGate.Delay = (_, _) => Task.CompletedTask;

        var exchange = new ExtensionServiceExchange();
        var batchExt = CreateBatchExtension();
        var sp = new ServiceCollection().AddSingleton<IExtensionServiceExchange>(exchange).BuildServiceProvider();
        await batchExt.InitializeAsync(sp);
        KariDownloadsBridge.AttachServices(sp);

        // 1. Simulate a ChallengeRequired host-gate block (non-rate-limit) on boyfriend.tv
        var acq = await KariDownloadsBridge.AcquireHostGateAsync("boyfriend.tv", 0, now, CancellationToken.None);
        Assert.True(acq.Allowed);
        await KariDownloadsBridge.ReleaseHostGateAsync(
            "boyfriend.tv",
            acq.LeaseId,
            0,
            now,
            now.AddMinutes(20),
            "Cloudflare challenge",
            CancellationToken.None,
            isRateLimit: false);
        Assert.True(await KariDownloadsBridge.IsHostGateBlockedAsync("boyfriend.tv", now, CancellationToken.None));

        // 2. Push a fresh session -> invalidates non-rate-limit host gate immediately
        var push = await batchExt.SessionVault.PushV2Async("desktop-owner", new PushSiteSessionV2Request
        {
            ProtocolVersion = 2,
            SiteKey = "boyfriend.tv",
            UserAgent = "Mozilla/5.0 Chrome/159",
            Cookies = [new IncomingSiteCookieV2Dto { Name = "SESS", Value = "fresh_sess", Domain = ".boyfriend.tv", HostOnly = false, Secure = true }]
        });
        Assert.True(push.Ok, push.Error);
        Assert.False(await KariDownloadsBridge.IsHostGateBlockedAsync("boyfriend.tv", now, CancellationToken.None));

        // 3. A true 429 RateLimited host gate is preserved across session pushes
        var acqRl = await KariDownloadsBridge.AcquireHostGateAsync("boyfriend.tv", 0, now, CancellationToken.None);
        Assert.True(acqRl.Allowed);
        await KariDownloadsBridge.ReleaseHostGateAsync(
            "boyfriend.tv",
            acqRl.LeaseId,
            0,
            now,
            now.AddMinutes(20),
            "HTTP 429",
            CancellationToken.None,
            isRateLimit: true);
        Assert.True(await KariDownloadsBridge.IsHostGateBlockedAsync("boyfriend.tv", now, CancellationToken.None));

        var pushDuringRl = await batchExt.SessionVault.PushV2Async("desktop-owner", new PushSiteSessionV2Request
        {
            ProtocolVersion = 2,
            SiteKey = "boyfriend.tv",
            Cookies = [new IncomingSiteCookieV2Dto { Name = "SESS", Value = "fresh_sess_2", Domain = ".boyfriend.tv", HostOnly = false, Secure = true }]
        });
        Assert.True(pushDuringRl.Ok);
        Assert.True(await KariDownloadsBridge.IsHostGateBlockedAsync("boyfriend.tv", now, CancellationToken.None));
    }

    [Fact]
    public async Task RequestExecutor_BoyfriendtvSessionProbe_DoesNotFalsePositiveOrLockHostGateOnAgeWall()
    {
        var now = new DateTimeOffset(2026, 12, 24, 0, 0, 0, TimeSpan.Zero);
        SiteRequestGate.Clock = () => now;
        SiteRequestGate.Delay = (_, _) => Task.CompletedTask;

        var exchange = new ExtensionServiceExchange();
        var batchExt = CreateBatchExtension();
        var sp = new ServiceCollection().AddSingleton<IExtensionServiceExchange>(exchange).BuildServiceProvider();
        await batchExt.InitializeAsync(sp);
        KariDownloadsBridge.AttachServices(sp);

        // 1. Authenticated homepage with video links & hidden RTA script text -> passes SessionProbe
        const string signedInHomeHtml = """
            <html>
            <head><title>BoyFriendTV</title></head>
            <body>
                <div id="rtaNotice" class="rta-section cb-hidden"><a href="/?rta_terms_accepted=true">Accept</a></div>
                <script>const conf = { rtaEnabled: true, ageRequired: true, ageVerified: true };</script>
                <a href="/videos/1740925/sample-video/">Sample Video</a>
            </body>
            </html>
            """;
        using var okClient = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(signedInHomeHtml, Encoding.UTF8, "text/html")
        }));

        var doc = await RequestExecutor.FetchDocumentAsync(
            okClient,
            new Uri("https://www.boyfriend.tv/"),
            AccessOperation.SessionProbe,
            CancellationToken.None,
            hasRealContent: body => AccessClassifier.HasSessionProbeContent("boyfriend.tv", body));
        Assert.Equal(200, doc.StatusCode);

        // 2. Unverified age-wall page fails with AgeVerificationRequired WITHOUT 20-minute host-gate lockout
        const string gatedHomeHtml = """
            <html>
            <head><title>BoyFriendTV</title></head>
            <body>
                <div id="rtaNotice" class="rta-section cb-show"></div>
                <div id="ageNotice" class="cb-show"><button id="ageVerifyButton">Verify</button></div>
                <script>const conf = { ageRequired: true, ageVerified: false }; window.location = "https://api.ageverif.com/v1/oauth2/checker";</script>
            </body>
            </html>
            """;
        using var gatedClient = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(gatedHomeHtml, Encoding.UTF8, "text/html")
        }));

        var ex = await Assert.ThrowsAsync<SiteAccessException>(() => RequestExecutor.FetchDocumentAsync(
            gatedClient,
            new Uri("https://www.boyfriend.tv/videos/1/test/"),
            AccessOperation.SessionProbe,
            CancellationToken.None,
            hasRealContent: body => AccessClassifier.HasSessionProbeContent("boyfriend.tv", body)));
        Assert.Equal(AccessKind.AgeVerificationRequired, ex.Failure.Kind);
        Assert.False(await KariDownloadsBridge.IsHostGateBlockedAsync("boyfriend.tv", now, CancellationToken.None));
    }

    [Fact]
    public async Task BatchQueue_WakeWaitingSiteAsync_WakesNonRateLimitedItemsImmediately()
    {
        var store = new InMemoryExtensionStore();
        var downloaderService = new MixedSiteDownloaderService();
        var scopeFactory = new FakeScopeFactory(downloaderService);
        var queueService = new BatchDownloadQueueService();
        queueService.AttachStore(store);

        downloaderService.OnDownload = (_, _) =>
        {
            var ex = new InvalidOperationException("Age confirmation required");
            ex.Data["KariBarrier"] = "AgeConfirmationRequired";
            ex.Data["KariAccessCode"] = "AGE_CONFIRMATION_REQUIRED";
            ex.Data["KariSiteKey"] = "boyfriend.tv";
            ex.Data["KariHost"] = "boyfriend.tv";
            throw ex;
        };

        await queueService.EnqueueAsync(new BatchQueueApiRequest
        {
            Items = [new BatchQueueItemInput { Url = "https://www.boyfriendtv.com/videos/1/a/", DownloaderId = "bf", Label = "BF 1", Entity = "Video" }],
            AutoStart = true
        }, downloaderService, scopeFactory: null, jobService: null);

        await queueService.RunQueueProcessorLoopAsync(scopeFactory, null, CancellationToken.None);

        var waiting = await queueService.GetStateAsync();
        Assert.Equal("WaitingForAccess", waiting.Items[0].Stage);

        var woken = await queueService.WakeWaitingSiteAsync("boyfriend.tv");
        Assert.Equal(1, woken);

        var afterWake = await queueService.GetStateAsync();
        Assert.Equal("Pending", afterWake.Items[0].Stage);
        Assert.Null(afterWake.Items[0].AccessCode);
        Assert.Null(afterWake.Items[0].RetryAt);
    }

    #endregion

    #region Helpers

    private static BatchDownloaderExtension CreateBatchExtension()
    {
        var manifestPath = Path.Combine(RepoRoot(), "extensions", "BatchDownloader", "extension.json");
        var manifest = JsonSerializer.Deserialize<ExtensionManifestFile>(
            File.ReadAllText(manifestPath),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        var ext = new BatchDownloaderExtension();
        ((IManifestAware)ext).ApplyManifest(manifest);
        return ext;
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "extensions", "catalog.json")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Could not find repository root.");
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }

    private sealed class InMemoryExtensionStore : IExtensionStore
    {
        private readonly Dictionary<string, string> _data = new(StringComparer.Ordinal);

        public Task<string?> GetAsync(string key, CancellationToken ct = default)
            => Task.FromResult(_data.TryGetValue(key, out var val) ? val : null);

        public Task SetAsync(string key, string value, CancellationToken ct = default)
        {
            _data[key] = value;
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string key, CancellationToken ct = default)
        {
            _data.Remove(key);
            return Task.CompletedTask;
        }

        public Task<Dictionary<string, string>> GetAllAsync(CancellationToken ct = default)
            => Task.FromResult(new Dictionary<string, string>(_data));
    }

    private sealed class MixedSiteDownloaderService : IDownloaderService
    {
        public Func<DownloaderImportRequest, CancellationToken, Task<DownloaderImportResult?>>? OnDownload { get; set; }

        public Task<IReadOnlyList<DownloaderMatchDto>> MatchUrlAsync(string url, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<DownloaderMatchDto>>([]);

        public Task<DownloaderImportResult?> DownloadAndImportAsync(
            DownloaderImportRequest request,
            Cove.Core.Interfaces.IJobProgress? progress,
            CancellationToken ct)
            => OnDownload != null
                ? OnDownload(request, ct)
                : Task.FromResult<DownloaderImportResult?>(new DownloaderImportResult("/library/ok.mp4", 1));
    }

    private sealed class FakeScopeFactory(IDownloaderService downloaderService) : IExtensionServiceScopeFactory
    {
        public IServiceScope CreateScope()
        {
            var services = new ServiceCollection();
            services.AddSingleton(downloaderService);
            return services.BuildServiceProvider().CreateScope();
        }

        public AsyncServiceScope CreateAsyncScope() => new(CreateScope());
    }

    #endregion
}
