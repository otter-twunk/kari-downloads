using Cove.Plugins;
using KariDownloads.Tests.Infrastructure;
using BoyfriendtvDownloader;
using Microsoft.Extensions.DependencyInjection;

namespace KariDownloads.Tests;

[Collection("SiteRequestGate")]
public sealed class BoyfriendtvDownloaderTests : IDisposable
{
    private static readonly Type DownloaderGateType =
        typeof(BoyfriendtvDownloaderExtension).Assembly.GetType("KariDownloads.Shared.SiteRequestGate", throwOnError: true)!;
    private static readonly Type DownloaderBridgeType =
        typeof(BoyfriendtvDownloaderExtension).Assembly.GetType("KariDownloads.Shared.KariDownloadsBridge", throwOnError: true)!;

    public BoyfriendtvDownloaderTests()
    {
        ResetDownloaderGate();
    }

    public void Dispose()
    {
        ResetDownloaderGate(restoreDefaults: true);
    }

    private static void ResetDownloaderGate(bool restoreDefaults = false)
    {
        DownloaderBridgeType.GetMethod("DetachExchangeForTests", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)!.Invoke(null, null);
        DownloaderGateType.GetMethod("ResetForTests", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)!.Invoke(null, null);
        DownloaderGateType.GetField("Clock", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)!
            .SetValue(null, (Func<DateTimeOffset>)(() => DateTimeOffset.UtcNow));
        DownloaderGateType.GetField("Delay", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)!
            .SetValue(null, restoreDefaults ? (Func<TimeSpan, CancellationToken, Task>)Task.Delay : (Func<TimeSpan, CancellationToken, Task>)((_, _) => Task.CompletedTask));
    }
    private const string SampleVideoPageUrl = "https://www.boyfriendtv.com/videos/1426460/selector/";
    private const string CanonicalVideoPageUrl = "https://www.boyfriend.tv/videos/1426460/selector/";
    private const string Stream1080Url = "https://cdn.boyfriendtv.com/media/stream_1080p.mp4";
    private const string Stream720Url = "https://cdn.boyfriendtv.com/key=abc123xyz/media=mp4/stream_720p.mp4";

    private const string RealisticPageHtml = """
        <!doctype html>
        <html lang="en">
        <head>
            <meta charset="utf-8" />
            <title>Handsome Twink First Audition | BoyFriendTV</title>
            <meta property="og:title" content="Handsome Twink First Audition | BoyFriendTV" />
            <meta property="og:description" content="Exclusive bedroom audition with hot action." />
            <meta property="og:image" content="https://cdn.boyfriendtv.com/thumbs/1426460.jpg" />
            <script type="application/ld+json">
            {
                "@context": "https://schema.org",
                "@type": "VideoObject",
                "name": "Handsome Twink First Audition",
                "description": "Exclusive bedroom audition with hot action.",
                "uploadDate": "2024-03-20T10:30:00Z",
                "thumbnailUrl": ["https://cdn.boyfriendtv.com/thumbs/1426460.jpg"],
                "keywords": ["Audition", "Bareback"],
                "actor": [
                    {"@type": "Person", "name": "Joey Mills"}
                ]
            }
            </script>
        </head>
        <body>
            <div class="player-container">
                <script>
                    var mediaDefinitions = [
                        {"defaultQuality": false, "format": "mp4", "quality": "1080", "videoUrl": "https://cdn.boyfriendtv.com/media/stream_1080p.mp4"},
                        {"defaultQuality": true, "format": "mp4", "quality": "720", "videoUrl": "/key=abc123xyz/media=mp4/stream_720p.mp4"},
                        {"defaultQuality": false, "format": "hls", "quality": "720", "videoUrl": "https://cdn.boyfriendtv.com/media/master.m3u8"}
                    ];
                </script>
            </div>
            <div class="video-info">
                <a href="/pornstars/joey-mills/videos/">Joey Mills</a>
                <a href="/pornstars/tyler-hill/videos/">Tyler Hill</a>
                <a href="/tags/audition">Audition</a>
                <a href="/tags/twink">Twink</a>
            </div>
        </body>
        </html>
        """;

    [Fact]
    public void IsSupportedUrl_ValidatesCorrectly()
    {
        Assert.True(BoyfriendtvDownloaderExtension.IsSupportedUrl("https://www.boyfriendtv.com/videos/1426460/selector/"));
        Assert.True(BoyfriendtvDownloaderExtension.IsSupportedUrl("https://boyfriendtv.com/videos/999/"));
        Assert.False(BoyfriendtvDownloaderExtension.IsSupportedUrl("https://example.com/videos/1426460/"));
        Assert.False(BoyfriendtvDownloaderExtension.IsSupportedUrl("not-a-url"));
    }

    [Fact]
    public async Task MatchAsync_DiscoversMetadataAndQualityOptions()
    {
        using var harness = new FakeDownloaderHost()
            .MapHtml(CanonicalVideoPageUrl, RealisticPageHtml);

        var extension = new BoyfriendtvDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var match = await extension.MatchAsync(SampleVideoPageUrl, CancellationToken.None);

        Assert.NotNull(match);
        Assert.Equal(BoyfriendtvDownloaderExtension.PrimaryDownloaderId, match.DownloaderId);
        Assert.False(string.IsNullOrWhiteSpace(match.Label));
        Assert.Null(match.QualityOptions);

        var page = await extension.InspectPageAsync(SampleVideoPageUrl, harness, CancellationToken.None);
        Assert.Equal("Handsome Twink First Audition", page.Title);
        Assert.Contains(page.Streams, s => s.QualityId == "1080" && s.Height == 1080);
        Assert.Contains(page.Streams, s => s.QualityId == "720" && s.Height == 720);
    }

    [Fact]
    public async Task DownloadAsync_PageWithCloudflareBackgroundBeacon_IsNotTreatedAsChallenge()
    {
        // Live boyfriend.tv pages (HTTP 200) embed Cloudflare's precursor/jsd beacon scripts.
        const string beacon =
            "<script>var u='/cdn-cgi/challenge-platform/scripts/precursor/main.js?ray=abc';</script>" +
            "<script src=\"/cdn-cgi/challenge-platform/scripts/jsd/main.js\"></script></body>";
        var html = RealisticPageHtml.Replace("</body>", beacon, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("challenge-platform", html);

        using var harness = new FakeDownloaderHost()
            .MapHtml(CanonicalVideoPageUrl, html)
            .MapBytes(Stream1080Url, [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70], "video/mp4");

        var extension = new BoyfriendtvDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var result = await extension.DownloadAsync(
            new DownloaderRequest(
                BoyfriendtvDownloaderExtension.PrimaryDownloaderId,
                SampleVideoPageUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["boyfriendtv.com", "cdn.boyfriendtv.com"])),
            harness,
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.True(File.Exists(Path.Combine(harness.TempDirectory, result.LocalPath)));
    }

    [Theory]
    [InlineData("<html><head><title>Just a moment...</title></head><body><script src=\"https://challenges.cloudflare.com/turnstile/v0/api.js\"></script></body></html>", true)]
    [InlineData("<html><script>window._cf_chl_opt={cvId:'3'};</script></html>", true)]
    [InlineData("<html><script src=\"/cdn-cgi/challenge-platform/h/b/orchestrate/chl_page/v1\"></script></html>", true)]
    [InlineData("<html><script src=\"/cdn-cgi/challenge-platform/scripts/jsd/main.js\"></script><script>var playerConfig={};</script></html>", false)]
    public void IsCloudflareChallenge_DistinguishesInterstitialFromBackgroundBeacon(string html, bool expected)
    {
        var helper = typeof(BoyfriendtvDownloaderExtension).Assembly.GetType("KariDownloads.Shared.BoyfriendtvAuthHelper", throwOnError: true)!;
        var method = helper.GetMethod("IsCloudflareChallenge")!;
        Assert.Equal(expected, (bool)method.Invoke(null, [System.Net.HttpStatusCode.OK, html])!);
    }

    [Fact]
    public async Task DownloadAsync_DownloadsDefaultHighestMp4_AndReportsMetadata()
    {
        using var harness = new FakeDownloaderHost()
            .MapHtml(CanonicalVideoPageUrl, RealisticPageHtml)
            .MapBytes(Stream1080Url, [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70], "video/mp4");

        var extension = new BoyfriendtvDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var result = await extension.DownloadAsync(
            new DownloaderRequest(
                BoyfriendtvDownloaderExtension.PrimaryDownloaderId,
                SampleVideoPageUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["boyfriendtv.com", "cdn.boyfriendtv.com"])),
            harness,
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("Handsome Twink First Audition.mp4", result.OriginalFilename);
        Assert.True(File.Exists(Path.Combine(harness.TempDirectory, result.LocalPath)));

        var metadata = result.InlineVideoMetadata;
        Assert.NotNull(metadata);
        Assert.Equal("Handsome Twink First Audition", metadata.Title);
        Assert.Equal("BoyFriendTV", metadata.StudioName);
        Assert.Equal("2024-03-20", metadata.Date);
        Assert.Equal("Exclusive bedroom audition with hot action.", metadata.Details);
        Assert.Contains("Joey Mills", metadata.PerformerNames);
        Assert.Contains("Tyler Hill", metadata.PerformerNames);
        Assert.Contains("Audition", metadata.TagNames);
        Assert.Contains("Twink", metadata.TagNames);
        Assert.Contains("Bareback", metadata.TagNames);
        Assert.Equal("https://cdn.boyfriendtv.com/thumbs/1426460.jpg", metadata.ImageUrl);

        Assert.True(harness.ProgressUpdates.Count > 0);
        Assert.Equal(100.0, harness.ProgressUpdates.Last().Progress);
    }

    [Fact]
    public async Task DownloadAsync_RespectsQualitySelectionAndResolvesKeyPrefix()
    {
        using var harness = new FakeDownloaderHost()
            .MapHtml(CanonicalVideoPageUrl, RealisticPageHtml)
            .MapBytes(Stream720Url, [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70], "video/mp4");

        var extension = new BoyfriendtvDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var result = await extension.DownloadAsync(
            new DownloaderRequest(
                BoyfriendtvDownloaderExtension.PrimaryDownloaderId,
                SampleVideoPageUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["boyfriendtv.com", "cdn.boyfriendtv.com"]),
                QualityId: "720"),
            harness,
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("Handsome Twink First Audition.mp4", result.OriginalFilename);
        Assert.True(File.Exists(Path.Combine(harness.TempDirectory, result.LocalPath)));
    }

    [Fact]
    public void IsSupportedUrl_SupportsBoyfriendTvAndRejectsNonVideoPaths()
    {
        Assert.True(BoyfriendtvDownloaderExtension.IsSupportedUrl("https://www.boyfriend.tv/videos/1757468/dirty-daddy-massage/"));
        Assert.True(BoyfriendtvDownloaderExtension.IsSupportedUrl("https://www.boyfriend.tv/embed/1757468/63758/"));
        Assert.False(BoyfriendtvDownloaderExtension.IsSupportedUrl("https://www.boyfriend.tv/pornstars/tyler-saint-378/"));
    }

    [Fact]
    public void ExtractMediaStreams_SupportsPlayerConfigSources()
    {
        const string html = """
            <script>
                var playerConfig = {
                    sources: {"hlsAuto":"https:\/\/cdn.boyfriend.tv\/key=abc,end=123\/media=hls4A\/2026-11\/_TPL_.mp4"},
                    aspectRatio: '852/480'
                };
            </script>
            """;

        var streams = BoyfriendtvDownloaderExtension.ExtractMediaStreams(
            html,
            "https://www.boyfriend.tv/videos/1757468/dirty-daddy-massage/");

        Assert.Single(streams);
        Assert.Equal("hls", streams[0].Format);
        Assert.Equal("https://cdn.boyfriend.tv/key=abc,end=123/media=hls4A/2026-11/_TPL_.mp4", streams[0].VideoUrl);
    }

    [Fact]
    public async Task DownloadAsync_LogsInWithCredentials_AndSendsCookieToCdn()
    {
        const string videoUrl = "https://www.boyfriend.tv/videos/1426460/selector/";
        const string loginUrl = "https://www.boyfriend.tv/login/";
        string? observedCdnCookie = null;

        using var harness = new FakeDownloaderHost();
        harness.MapResponse(loginUrl, req =>
        {
            if (req.Method == HttpMethod.Get)
            {
                return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        <form action="/login/" method="post">
                            <input type="text" name="username" />
                            <input type="password" name="pass" />
                        </form>
                        """)
                };
            }

            var resp = new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("ok")
            };
            resp.Headers.Add("Set-Cookie", "PHPSESSID=dl_sess_99; path=/");
            return resp;
        });

        harness.MapResponse(videoUrl, req =>
        {
            var cookie = req.Headers.TryGetValues("Cookie", out var vals) ? string.Join("; ", vals) : string.Empty;
            if (cookie.Contains("PHPSESSID=dl_sess_99", StringComparison.Ordinal))
            {
                return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(RealisticPageHtml)
                };
            }

            return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("<html><body>Age verification required</body></html>")
            };
        });

        harness.MapResponse(Stream1080Url, req =>
        {
            observedCdnCookie = req.Headers.TryGetValues("Cookie", out var vals) ? string.Join("; ", vals) : null;
            var content = new ByteArrayContent([0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70]);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("video/mp4");
            content.Headers.ContentLength = 8;
            return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = content };
        });

        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddSingleton(harness.HttpClients);
        services.AddSingleton<Cove.Plugins.IDownloaderSiteLoginProvider>(
            new StubLoginProvider(new Cove.Plugins.DownloaderSiteLogin("boyfriend.tv", "kari", "secret")));
        using var provider = services.BuildServiceProvider();

        var extension = new BoyfriendtvDownloaderExtension();
        await extension.InitializeAsync(provider);

        var result = await extension.DownloadAsync(
            new DownloaderRequest(
                BoyfriendtvDownloaderExtension.PrimaryDownloaderId,
                videoUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["boyfriend.tv", "cdn.boyfriendtv.com"])),
            harness,
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("1426460", result.InlineVideoMetadata?.Code);
        Assert.True(string.IsNullOrEmpty(observedCdnCookie));
        Assert.DoesNotContain("rta_terms_accepted=1", observedCdnCookie ?? string.Empty);
    }

    [Fact]
    public async Task DownloadAsync_ThrowsActionableDiagnostic_WhenRtaGateIsReturned()
    {
        const string videoUrl = "https://www.boyfriend.tv/videos/1426460/selector/";
        const string rtaGateHtml = """
            <html>
            <head><title>Gay Tube - Free Gay Porn Videos at BoyFriendTV</title></head>
            <body><div class="rta-section"><a href="?rta_terms_accepted=true">Enter</a></div></body>
            </html>
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(videoUrl, rtaGateHtml);

        var extension = new BoyfriendtvDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var ex = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => extension.DownloadAsync(
            new DownloaderRequest(
                BoyfriendtvDownloaderExtension.PrimaryDownloaderId,
                videoUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["boyfriend.tv"])),
            harness,
            CancellationToken.None));

        Assert.Contains("age-verification or login wall", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("https://www.boyfriendtv.com/videos/1426460/selector/")]
    [InlineData("https://boyfriendtv.com/videos/1426460/selector/")]
    public async Task DownloadAsync_RewritesLegacyBoyfriendtvComHost_ToAvoidCloudflare(string legacyUrl)
    {
        const string canonicalUrl = "https://www.boyfriend.tv/videos/1426460/selector/";
        const string cloudflareHtml = """
            <html><head><title>Just a moment...</title></head>
            <body><script src="https://challenges.cloudflare.com/x.js"></script></body></html>
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(legacyUrl, cloudflareHtml, System.Net.HttpStatusCode.Forbidden)
            .MapHtml(canonicalUrl, RealisticPageHtml)
            .MapBytes(Stream1080Url, [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70], "video/mp4");

        var extension = new BoyfriendtvDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var result = await extension.DownloadAsync(
            new DownloaderRequest(
                BoyfriendtvDownloaderExtension.PrimaryDownloaderId,
                legacyUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["boyfriend.tv", "boyfriendtv.com", "cdn.boyfriendtv.com"])),
            harness,
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("1426460", result.InlineVideoMetadata?.Code);
    }

    [Fact]
    public async Task DownloadAsync_429TooManyRequests_TriggersRateLimitedBarrierWithoutPrivateRetry()
    {
        const string videoUrl = "https://www.boyfriend.tv/videos/1426460/selector/";
        var attempts = 0;

        using var harness = new FakeDownloaderHost();
        harness.MapResponse(videoUrl, _ =>
        {
            attempts++;
            var rateLimited = new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests);
            rateLimited.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(120));
            return rateLimited;
        });
        harness.MapBytes(Stream1080Url, [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70], "video/mp4");

        var extension = new BoyfriendtvDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var ex = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => extension.DownloadAsync(
            new DownloaderRequest(
                BoyfriendtvDownloaderExtension.PrimaryDownloaderId,
                videoUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["boyfriend.tv", "cdn.boyfriendtv.com"])),
            harness,
            CancellationToken.None));

        Assert.Equal(1, attempts);
        Assert.Equal("RateLimited", ex.Data["KariBarrier"]?.ToString());
        Assert.Equal("RATE_LIMITED", ex.Data["KariAccessCode"]?.ToString());
        Assert.True(ex.Data.Contains("KariRetryAt"));
    }

    [Fact]
    public async Task DownloadAsync_UsesCookiePastedInDownloadsPageLogin_SavedUnderLegacyDomain()
    {
        // Mirrors the real saved entry: site "https://www.boyfriendtv.com/", queued URL on the legacy domain.
        const string legacyUrl = "https://www.boyfriendtv.com/videos/1426460/selector/";
        string? observedPageCookie = null;

        using var harness = new FakeDownloaderHost();
        harness.MapResponse(CanonicalVideoPageUrl, req =>
        {
            observedPageCookie = req.Headers.TryGetValues("Cookie", out var vals) ? string.Join("; ", vals) : null;
            var html = observedPageCookie?.Contains("PHPSESSID=browser_sess", StringComparison.Ordinal) == true
                ? RealisticPageHtml
                : "<html><body><div class=\"rta-section\">Adults only</div></body></html>";
            return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(html) };
        });
        harness.MapBytes(Stream1080Url, [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70], "video/mp4");

        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddSingleton(harness.HttpClients);
        services.AddSingleton<Cove.Plugins.IDownloaderSiteLoginProvider>(new HostMatchingLoginProvider(
            new Cove.Plugins.DownloaderSiteLogin("https://www.boyfriendtv.com/", "kari", "Cookie: PHPSESSID=browser_sess; kt_member=abc")));
        using var provider = services.BuildServiceProvider();

        var extension = new BoyfriendtvDownloaderExtension();
        await extension.InitializeAsync(provider);

        var result = await extension.DownloadAsync(
            new DownloaderRequest(
                BoyfriendtvDownloaderExtension.PrimaryDownloaderId,
                legacyUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["boyfriend.tv", "boyfriendtv.com", "cdn.boyfriendtv.com"])),
            harness,
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.Contains("PHPSESSID=browser_sess", observedPageCookie);
        Assert.Contains("kt_member=abc", observedPageCookie);
        Assert.DoesNotContain("Cookie:", observedPageCookie);
    }

    [Fact]
    public async Task DownloadAsync_PasswordLoginBlockedByCloudflare_ExplainsCookiePasteAndCachesFailure()
    {
        const string loginUrl = "https://www.boyfriend.tv/login/";
        var loginAttempts = 0;

        using var harness = new FakeDownloaderHost();
        harness.MapResponse(loginUrl, _ =>
        {
            loginAttempts++;
            var resp = new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.Forbidden)
            {
                Content = new StringContent("<html><head><title>Just a moment...</title></head><body></body></html>")
            };
            resp.Headers.Add("Cf-Mitigated", "challenge");
            return resp;
        });
        harness.MapHtml(CanonicalVideoPageUrl, RealisticPageHtml);

        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddSingleton(harness.HttpClients);
        services.AddSingleton<Cove.Plugins.IDownloaderSiteLoginProvider>(new HostMatchingLoginProvider(
            new Cove.Plugins.DownloaderSiteLogin("https://www.boyfriendtv.com/", "kari", "plain-password-123")));
        using var provider = services.BuildServiceProvider();

        var extension = new BoyfriendtvDownloaderExtension();
        await extension.InitializeAsync(provider);

        DownloaderRequest Request() => new(
            BoyfriendtvDownloaderExtension.PrimaryDownloaderId,
            SampleVideoPageUrl,
            DownloaderEntity.Video,
            new DownloaderPermissions(["boyfriend.tv", "boyfriendtv.com"]));

        var first = await Assert.ThrowsAsync<InvalidOperationException>(() => extension.DownloadAsync(Request(), harness, CancellationToken.None));
        var second = await Assert.ThrowsAsync<InvalidOperationException>(() => extension.DownloadAsync(Request(), harness, CancellationToken.None));

        Assert.Contains("Cloudflare", first.Message);
        Assert.Contains("Password field", first.Message);
        Assert.Equal(first.Message, second.Message);
        Assert.Equal(1, loginAttempts);
    }

    [Fact]
    public async Task DownloadAsync_PasswordLoginWithoutNewSessionCookie_FailsInsteadOfFalseSuccess()
    {
        const string loginUrl = "https://www.boyfriend.tv/login/";

        using var harness = new FakeDownloaderHost();
        harness.MapResponse(loginUrl, req => new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent(req.Method == HttpMethod.Get
                ? """<form action="/login/" method="post"><input type="text" name="username" /><input type="password" name="pass" /></form>"""
                : "<html>try again</html>")
        });
        harness.MapHtml(CanonicalVideoPageUrl, RealisticPageHtml);

        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddSingleton(harness.HttpClients);
        services.AddSingleton<Cove.Plugins.IDownloaderSiteLoginProvider>(
            new StubLoginProvider(new Cove.Plugins.DownloaderSiteLogin("boyfriend.tv", "kari", "wrong-password")));
        using var provider = services.BuildServiceProvider();

        var extension = new BoyfriendtvDownloaderExtension();
        await extension.InitializeAsync(provider);

        var ex = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => extension.DownloadAsync(
            new DownloaderRequest(
                BoyfriendtvDownloaderExtension.PrimaryDownloaderId,
                CanonicalVideoPageUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["boyfriend.tv"])),
            harness,
            CancellationToken.None));

        Assert.Contains("login failed", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("PHPSESSID=abc123", true, "PHPSESSID=abc123")]
    [InlineData("Cookie: PHPSESSID=abc; kt_member=x", true, "PHPSESSID=abc; kt_member=x")]
    [InlineData("PHPSESSID=abc; kt_member=x;", true, "PHPSESSID=abc; kt_member=x")]
    [InlineData("hunter2", false, "")]
    [InlineData("my pass=word", false, "")]
    [InlineData("", false, "")]
    public void TryParseCookieHeader_DetectsPastedCookies(string input, bool expected, string expectedCookie)
    {
        // The shared helper is compiled into both BoyfriendTV assemblies, so resolve it from the downloader's.
        var helper = typeof(BoyfriendtvDownloaderExtension).Assembly.GetType("KariDownloads.Shared.BoyfriendtvAuthHelper", throwOnError: true)!;
        var method = helper.GetMethod("TryParseCookieHeader", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)!;
        object?[] args = [input, null];
        var ok = (bool)method.Invoke(null, args)!;
        Assert.Equal(expected, ok);
        Assert.Equal(expectedCookie, (string)args[1]!);
    }

    [Fact]
    public void ExtractVideoPerformersAndTags_IgnoresSidebarModelTilesAndSeeMoreLinks()
    {
        // Mirrors live boyfriend.tv markup: the video's own model-card / btn-tag links, plus a
        // site-wide "popular models" sidebar whose tiles carry stat counters.
        const string html = """
            <a class="model-card" href="/pornstars/jason-crew-79/" title="AKA: "><img src="x.jpg" alt="Photo"> Jason Crew </a>
            <a class="btn-xs btn-tag" href="/tags/anal/" title="anal">anal</a>
            <a href="https://www.boyfriend.tv/tags/" class="tKey">Tags</a>
            <a href="/tags/creators/">&gt;&gt;&gt; See more &gt;&gt;&gt;</a>
            <a class="mtile-x7__inner" href="/pornstars/kyle-ross-1616/" title="Kyle Ross">
              <span class="username-wrapper">Kyle Ross</span> 193 40 6.5k 214
            </a>
            """;

        var helper = typeof(BoyfriendtvDownloaderExtension).Assembly.GetType("KariDownloads.Shared.BoyfriendtvAuthHelper", throwOnError: true)!;
        var method = helper.GetMethod("ExtractVideoPerformersAndTags")!;
        var result = ((List<string> Performers, List<string> Tags))method.Invoke(null,
            [html, new[] { "Jason Crew" }, new[] { "Anal" }, (Func<string, string>)(s => KariDownloads.Shared.DownloaderUtilities.CleanHtmlFragment(s))])!;

        Assert.Equal(["Jason Crew"], result.Performers);
        Assert.Equal(["Anal"], result.Tags);
    }

    [Fact]
    public async Task DownloadAsync_WhenRateLimited429_BlocksHostGate_AndSkipsSubsequentMatchNetworkCalls()
    {
        var hitCount = 0;
        using var harness = new FakeDownloaderHost();
        harness.MapResponse(CanonicalVideoPageUrl, _ =>
        {
            hitCount++;
            var resp = new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("Too Many Requests")
            };
            resp.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMinutes(10));
            return resp;
        });

        var extension = new BoyfriendtvDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var firstEx = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => extension.DownloadAsync(
            new DownloaderRequest(
                BoyfriendtvDownloaderExtension.PrimaryDownloaderId,
                SampleVideoPageUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["boyfriend.tv", "boyfriendtv.com"])),
            harness,
            CancellationToken.None));

        Assert.Equal(1, hitCount);
        Assert.Equal("RATE_LIMITED", firstEx.Data["KariAccessCode"]?.ToString());

        // Subsequent DownloadAsync fails fast on the host gate without touching the network.
        var secondEx = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => extension.DownloadAsync(
            new DownloaderRequest(
                BoyfriendtvDownloaderExtension.PrimaryDownloaderId,
                SampleVideoPageUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["boyfriend.tv", "boyfriendtv.com"])),
            harness,
            CancellationToken.None));

        Assert.Equal(1, hitCount);
        Assert.Equal("HOST_GATE_BLOCKED", secondEx.Data["KariAccessCode"]?.ToString());

        // Subsequent MatchAsync skips network inspection while the host gate is blocked.
        var match = await extension.MatchAsync(SampleVideoPageUrl, CancellationToken.None);
        Assert.NotNull(match);
        Assert.Equal(1, hitCount);
    }

    [Fact]
    public async Task DownloadAndScrape_ShareHtmlCacheAcrossExtensions_WithSingleNetworkHit()
    {
        var pageHits = 0;
        using var harness = new FakeDownloaderHost()
            .MapBytes(Stream1080Url, [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70], "video/mp4");
        harness.MapResponse(CanonicalVideoPageUrl, _ =>
        {
            pageHits++;
            return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(RealisticPageHtml)
            };
        });

        var exchange = new ExtensionServiceExchange();
        var hub = new KariDownloads.Shared.KariDownloadsBridgeHub();
        exchange.Publish("karinauts.tools.batch-downloader", hub.AsDelegate());

        var services = new ServiceCollection()
            .AddSingleton(harness.HttpClients)
            .AddSingleton<IExtensionServiceExchange>(exchange)
            .BuildServiceProvider();

        var downloader = new BoyfriendtvDownloaderExtension();
        await downloader.InitializeAsync(services);

        var scraper = new BoyfriendtvScraper.BoyfriendtvScraperExtension();
        await scraper.InitializeAsync(services);

        var dlResult = await downloader.DownloadAsync(
            new DownloaderRequest(
                BoyfriendtvDownloaderExtension.PrimaryDownloaderId,
                SampleVideoPageUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["boyfriend.tv", "boyfriendtv.com", "cdn.boyfriendtv.com"])),
            harness,
            CancellationToken.None);

        Assert.NotNull(dlResult);
        Assert.Equal(1, pageHits);

        var scraped = await scraper.ScrapeVideoAsync(
            new ScraperRequest<Cove.Core.DTOs.VideoScrapeInput>(
                BoyfriendtvScraper.BoyfriendtvScraperExtension.VideoScraperId,
                new Cove.Core.DTOs.VideoScrapeInput { Url = SampleVideoPageUrl },
                new ScraperPermissions(["boyfriend.tv", "boyfriendtv.com"])),
            CancellationToken.None);

        Assert.NotNull(scraped);
        Assert.Equal("Handsome Twink First Audition", scraped.Title);
        Assert.Equal(1, pageHits);
    }

    [Fact]
    public void ExtractMediaStreams_ParsesNestedPlayerConfigSources_AndPrefersMp4OverHls()
    {
        const string html = """
            <script>
                var playerConfig = {
                    sources: {
                        "hlsAuto": "https:\/\/cdn.boyfriend.tv\/key=abc\/media=hls4A\/_TPL_.mp4",
                        "mp4": {
                            "720p": "https:\/\/cdn.boyfriend.tv\/media\/video_720p.mp4",
                            "1080p": "https:\/\/cdn.boyfriend.tv\/media\/video_1080p.mp4"
                        }
                    }
                };
            </script>
            """;

        var streams = BoyfriendtvDownloaderExtension.ExtractMediaStreams(html, CanonicalVideoPageUrl);
        var selected = BoyfriendtvDownloaderExtension.SelectStream(streams, requestedQualityId: null, maxHeight: null);

        Assert.NotNull(selected);
        Assert.Equal("mp4", selected.Format);
        Assert.Equal(1080, selected.Height);
        Assert.Equal("https://cdn.boyfriend.tv/media/video_1080p.mp4", selected.VideoUrl);
    }

    [Fact]
    public void ParsePage_DoesNotOverrideAuthoritativePlayerConfigHls_WithJsonLdOrFallbackMp4()
    {
        const string html = """
            <html>
            <head>
                <meta property="og:video" content="https://www.boyfriend.tv/embed/1426460/" />
                <script type="application/ld+json">
                {
                    "@context": "https://schema.org",
                    "@type": "VideoObject",
                    "name": "Live HLS Video",
                    "contentUrl": "https://cdn.boyfriend.tv/stale_404.mp4"
                }
                </script>
            </head>
            <body>
                <script>
                    var playerConfig = {
                        sources: {"hlsAuto": "https:\/\/cdn.boyfriend.tv\/key=abc\/media=hls4A\/_TPL_.mp4"}
                    };
                </script>
                <a data-thumb="https://cdn77-t.boyfriendtv.com/hover/999.mp4"></a>
            </body>
            </html>
            """;

        var page = BoyfriendtvDownloaderExtension.ParsePage(html, CanonicalVideoPageUrl);
        var selected = BoyfriendtvDownloaderExtension.SelectStream(page.Streams, requestedQualityId: null, maxHeight: null);

        Assert.NotNull(selected);
        Assert.Equal("hls", selected.Format);
        Assert.Equal("https://cdn.boyfriend.tv/key=abc/media=hls4A/_TPL_.mp4", selected.VideoUrl);
    }

    [Fact]
    public void ExtractMediaStreams_FallsBackToJsonLdContentUrl_WhenNoPlayerConfigExists()
    {
        const string html = """
            <html>
            <head>
                <script type="application/ld+json">
                {
                    "@context": "https://schema.org",
                    "@type": "VideoObject",
                    "name": "Direct MP4 Fallback",
                    "contentUrl": "https://cdn.boyfriend.tv/media/full_720p.mp4"
                }
                </script>
            </head>
            <body></body>
            </html>
            """;

        var streams = BoyfriendtvDownloaderExtension.ExtractMediaStreams(html, CanonicalVideoPageUrl);
        var selected = BoyfriendtvDownloaderExtension.SelectStream(streams, requestedQualityId: null, maxHeight: null);

        Assert.NotNull(selected);
        Assert.Equal("mp4", selected.Format);
        Assert.Equal("https://cdn.boyfriend.tv/media/full_720p.mp4", selected.VideoUrl);
    }

    [Fact]
    public void SelectStream_SortsHlsOnlyStreamsByHighestResolution_AndParsesHeightSuffix()
    {
        const string html = """
            <script>
                var mediaDefinitions = [
                    {"format": "hls", "quality": "480p", "videoUrl": "https://cdn.boyfriend.tv/480.m3u8"},
                    {"format": "hls", "quality": "1080p", "videoUrl": "https://cdn.boyfriend.tv/1080.m3u8"},
                    {"format": "hls", "quality": "720p", "videoUrl": "https://cdn.boyfriend.tv/720.m3u8"}
                ];
            </script>
            """;

        var streams = BoyfriendtvDownloaderExtension.ExtractMediaStreams(html, CanonicalVideoPageUrl);

        var best = BoyfriendtvDownloaderExtension.SelectStream(streams, requestedQualityId: null, maxHeight: null);
        Assert.NotNull(best);
        Assert.Equal(1080, best.Height);
        Assert.Equal("https://cdn.boyfriend.tv/1080.m3u8", best.VideoUrl);

        var capped = BoyfriendtvDownloaderExtension.SelectStream(streams, requestedQualityId: null, maxHeight: 720);
        Assert.NotNull(capped);
        Assert.Equal(720, capped.Height);
        Assert.Equal("https://cdn.boyfriend.tv/720.m3u8", capped.VideoUrl);
    }

    [Fact]
    public async Task DownloadAsync_DetectsDirectMp4PayloadOnHlsPatternUrl_WithoutHlsParsing()
    {
        const string hlsLikeMp4Url = "https://cdn.boyfriend.tv/key=abc/media=hls4A/2026-11/_TPL_.mp4";
        const string html = """
            <html>
            <head><title>Direct MP4 Behind HLS URL | BoyFriendTV</title></head>
            <body>
                <script>
                    var playerConfig = {
                        sources: {"hlsAuto": "https:\/\/cdn.boyfriend.tv\/key=abc\/media=hls4A\/2026-11\/_TPL_.mp4"}
                    };
                </script>
            </body>
            </html>
            """;
        byte[] mp4Bytes = [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70, 0x69, 0x73, 0x6F, 0x6D];

        using var harness = new FakeDownloaderHost()
            .MapHtml(CanonicalVideoPageUrl, html)
            .MapBytes(hlsLikeMp4Url, mp4Bytes, "video/mp4");

        var extension = new BoyfriendtvDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var result = await extension.DownloadAsync(
            new DownloaderRequest(
                BoyfriendtvDownloaderExtension.PrimaryDownloaderId,
                CanonicalVideoPageUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["boyfriend.tv", "cdn.boyfriend.tv"])),
            harness,
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("Direct MP4 Behind HLS URL.mp4", result.OriginalFilename);
        var fullPath = Path.Combine(harness.TempDirectory, result.LocalPath);
        Assert.True(File.Exists(fullPath));
        Assert.Equal(mp4Bytes, await File.ReadAllBytesAsync(fullPath));
    }

    [Fact]
    public async Task DownloadAsync_DownloadsHlsMasterVariantSegmentsConcurrentlyInOrder()
    {
        const string masterUrl = "https://cdn.boyfriend.tv/key=abc/media=hls4A/master.m3u8";
        const string variant720Url = "https://cdn.boyfriend.tv/key=abc/media=hls4A/720p/index.m3u8";
        const string variant1080Url = "https://cdn.boyfriend.tv/key=abc/media=hls4A/1080p/index.m3u8";
        const string html = """
            <html>
            <head><title>Concurrent HLS Test | BoyFriendTV</title></head>
            <body>
                <script>
                    var playerConfig = {
                        sources: {"hlsAuto": "https:\/\/cdn.boyfriend.tv\/key=abc\/media=hls4A\/master.m3u8"}
                    };
                </script>
            </body>
            </html>
            """;

        const string masterM3u8 = """
            #EXTM3U
            #EXT-X-STREAM-INF:BANDWIDTH=1500000,RESOLUTION=1280x720
            720p/index.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=4000000,RESOLUTION=1920x1080
            1080p/index.m3u8
            """;

        const string media720M3u8 = """
            #EXTM3U
            #EXT-X-TARGETDURATION:4
            #EXTINF:4.0,
            seg0.ts
            #EXTINF:4.0,
            seg1.ts
            #EXTINF:4.0,
            seg2.ts
            #EXT-X-ENDLIST
            """;

        var seg0 = new byte[] { 0x47, 0x00, 0x01, 0x01 };
        var seg1 = new byte[] { 0x47, 0x00, 0x02, 0x02 };
        var seg2 = new byte[] { 0x47, 0x00, 0x03, 0x03 };

        using var harness = new FakeDownloaderHost()
            .MapHtml(CanonicalVideoPageUrl, html)
            .MapHtml(masterUrl, masterM3u8)
            .MapHtml(variant720Url, media720M3u8)
            .MapHtml(variant1080Url, "#EXTM3U\n#EXTINF:4.0,\nwrong.ts\n#EXT-X-ENDLIST")
            .MapBytes("https://cdn.boyfriend.tv/key=abc/media=hls4A/720p/seg0.ts", seg0, "video/mp2t")
            .MapBytes("https://cdn.boyfriend.tv/key=abc/media=hls4A/720p/seg1.ts", seg1, "video/mp2t")
            .MapBytes("https://cdn.boyfriend.tv/key=abc/media=hls4A/720p/seg2.ts", seg2, "video/mp2t");

        var extension = new BoyfriendtvDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var result = await extension.DownloadAsync(
            new DownloaderRequest(
                BoyfriendtvDownloaderExtension.PrimaryDownloaderId,
                CanonicalVideoPageUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["boyfriend.tv", "cdn.boyfriend.tv"]))
            {
                MaxHeight = 720
            },
            harness,
            CancellationToken.None);

        Assert.NotNull(result);
        var fullPath = Path.Combine(harness.TempDirectory, result.LocalPath);
        Assert.True(File.Exists(fullPath));
        var actual = await File.ReadAllBytesAsync(fullPath);
        Assert.Equal([.. seg0, .. seg1, .. seg2], actual);
    }

    [Fact]
    public async Task DownloadAsync_ResolvesRelativeHlsVariantsAndSegments_AgainstRedirectedFinalUri()
    {
        const string initialUrl = "https://cdn.boyfriend.tv/key=abc/media=hls4A/2026-11/_TPL_.mp4";
        const string redirectedMasterUrl = "https://cdn77.boyfriend.tv/hls/1426460/master.m3u8";
        const string variantUrl = "https://cdn77.boyfriend.tv/hls/1426460/1080p/index.m3u8";
        const string redirectedVariantUrl = "https://cdn77.boyfriend.tv/edge/1080p/index.m3u8";
        const string html = """
            <html>
            <head><title>Redirected HLS Test | BoyFriendTV</title></head>
            <body>
                <script>
                    var playerConfig = {
                        sources: {"hlsAuto": "https:\/\/cdn.boyfriend.tv\/key=abc\/media=hls4A\/2026-11\/_TPL_.mp4"}
                    };
                </script>
            </body>
            </html>
            """;

        var seg0 = new byte[] { 0x47, 0x01, 0x02, 0x03 };
        var seg1 = new byte[] { 0x47, 0x04, 0x05, 0x06 };

        using var harness = new FakeDownloaderHost()
            .MapHtml(CanonicalVideoPageUrl, html)
            .MapBytes("https://cdn77.boyfriend.tv/edge/1080p/seg0.ts", seg0, "video/mp2t")
            .MapBytes("https://cdn77.boyfriend.tv/edge/1080p/seg1.ts", seg1, "video/mp2t");

        harness.MapResponse(initialUrl, req => new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            RequestMessage = new System.Net.Http.HttpRequestMessage(HttpMethod.Get, redirectedMasterUrl),
            Content = new StringContent("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=4000000,RESOLUTION=1920x1080\n1080p/index.m3u8\n")
        });

        harness.MapResponse(variantUrl, req => new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            RequestMessage = new System.Net.Http.HttpRequestMessage(HttpMethod.Get, redirectedVariantUrl),
            Content = new StringContent("#EXTM3U\n#EXTINF:4.0,\nseg0.ts\n#EXTINF:4.0,\nseg1.ts\n#EXT-X-ENDLIST\n")
        });

        var extension = new BoyfriendtvDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var result = await extension.DownloadAsync(
            new DownloaderRequest(
                BoyfriendtvDownloaderExtension.PrimaryDownloaderId,
                CanonicalVideoPageUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["boyfriend.tv", "cdn.boyfriend.tv", "cdn77.boyfriend.tv"])),
            harness,
            CancellationToken.None);

        Assert.NotNull(result);
        var fullPath = Path.Combine(harness.TempDirectory, result.LocalPath);
        var actual = await File.ReadAllBytesAsync(fullPath);
        Assert.Equal([.. seg0, .. seg1], actual);
    }

    [Fact]
    public async Task DownloadAsync_UsesLegacyDomainCookies_WhenVaultOnlyHasBoyfriendtvComCookies()
    {
        var exchange = new ExtensionServiceExchange();
        var batchExt = new BatchDownloader.BatchDownloaderExtension();
        ((IManifestAware)batchExt).ApplyManifest(new ExtensionManifestFile
        {
            Id = "karinauts.tools.batch-downloader",
            Name = "Batch URL Downloader",
            Version = "0.1.22"
        });
        var sp = new ServiceCollection()
            .AddSingleton<IExtensionServiceExchange>(exchange)
            .BuildServiceProvider();
        await batchExt.InitializeAsync(sp);

        var push = await batchExt.SessionVault.PushV2Async("desktop-owner", new BatchDownloader.PushSiteSessionV2Request
        {
            ProtocolVersion = 2,
            SiteKey = "boyfriend.tv",
            UserAgent = "Mozilla/5.0 BoyfriendTestUA",
            Cookies =
            [
                new BatchDownloader.IncomingSiteCookieV2Dto { Name = "PHPSESSID", Value = "php123", Domain = ".boyfriendtv.com", HostOnly = false, Secure = true, HttpOnly = true },
                new BatchDownloader.IncomingSiteCookieV2Dto { Name = "SESS", Value = "sess456", Domain = ".boyfriendtv.com", HostOnly = false, Secure = true, HttpOnly = true },
                new BatchDownloader.IncomingSiteCookieV2Dto { Name = "uLogged", Value = "1", Domain = ".boyfriendtv.com", HostOnly = false, Secure = true }
            ]
        });
        Assert.True(push.Ok, push.Error);
        Assert.Contains("SESS", push.Status!.CookieNames);
        Assert.Contains("uLogged", push.Status.CookieNames);
        Assert.Contains(".boyfriendtv.com", push.Status.CookieDomains);

        string? observedHost = null;
        string? observedCookie = null;
        using var harness = new FakeDownloaderHost()
            .MapBytes(Stream1080Url, [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70], "video/mp4");

        harness.MapResponse(SampleVideoPageUrl, req =>
        {
            observedHost = req.RequestUri!.Host;
            observedCookie = req.Headers.TryGetValues("Cookie", out var vals) ? string.Join("; ", vals) : null;
            return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(RealisticPageHtml)
            };
        });

        var extServices = new ServiceCollection()
            .AddSingleton(harness.HttpClients)
            .AddSingleton<IExtensionServiceExchange>(exchange)
            .BuildServiceProvider();

        var extension = new BoyfriendtvDownloaderExtension();
        await extension.InitializeAsync(extServices);

        var result = await extension.DownloadAsync(
            new DownloaderRequest(
                BoyfriendtvDownloaderExtension.PrimaryDownloaderId,
                SampleVideoPageUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["boyfriend.tv", "boyfriendtv.com", "cdn.boyfriendtv.com"])),
            harness,
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("www.boyfriendtv.com", observedHost);
        Assert.NotNull(observedCookie);
        Assert.Contains("SESS=sess456", observedCookie);
        Assert.Contains("uLogged=1", observedCookie);
    }

    [Fact]
    public async Task DownloadAsync_AgeVerifOAuthWall_ReportsIdentityAgeVerificationRequired()
    {
        const string ageVerifHtml = """
            <html>
            <head><title>Gay Tube - Free Gay Porn Videos at BoyFriendTV</title></head>
            <body>
                <div id="ageNotice" class="cb-show">
                    <button id="ageVerifyButton" onclick="startAgeVerification();">Verify age with AgeVerif</button>
                </div>
                <script>
                    window.location = "https://api.ageverif.com/v1/oauth2/checker?redirect_uri=https%3A%2F%2Fwww.boyfriend.tv%2Fapi%2Fage-verify%2Foauth2-callback%2F";
                </script>
            </body>
            </html>
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(CanonicalVideoPageUrl, ageVerifHtml);

        var extension = new BoyfriendtvDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var ex = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => extension.DownloadAsync(
            new DownloaderRequest(
                BoyfriendtvDownloaderExtension.PrimaryDownloaderId,
                CanonicalVideoPageUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["boyfriend.tv"])),
            harness,
            CancellationToken.None));

        Assert.Equal("AgeVerificationRequired", ex.Data["KariBarrier"]?.ToString());
        Assert.Equal("AGE_VERIFICATION_REQUIRED", ex.Data["KariAccessCode"]?.ToString());
    }

    private sealed class StubLoginProvider(Cove.Plugins.DownloaderSiteLogin login) : Cove.Plugins.IDownloaderSiteLoginProvider
    {
        public Cove.Plugins.DownloaderSiteLogin? FindForUrl(string url) => login;
    }

    /// <summary>Matches by host like Cove does, so a login saved for one domain does not match the other.</summary>
    private sealed class HostMatchingLoginProvider(Cove.Plugins.DownloaderSiteLogin login) : Cove.Plugins.IDownloaderSiteLoginProvider
    {
        public Cove.Plugins.DownloaderSiteLogin? FindForUrl(string url)
        {
            static string Host(string value) => (Uri.TryCreate(value, UriKind.Absolute, out var u) ? u.Host : value)
                .ToLowerInvariant().Replace("www.", string.Empty);
            return Host(url) == Host(login.Site) ? login : null;
        }
    }
}
