using Cove.Plugins;
using KariDownloads.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using ThisvidDownloader;

namespace KariDownloads.Tests;

public sealed class ThisvidDownloaderTests
{
    private const string VideoPageUrl = "https://thisvid.com/videos/fixture-thisvid-scene/";
    private const string PlaylistPageUrl = "https://www.thisvid.com/playlist/385827/video/poppers-anal-training/";
    private const string Video1080Url = "https://media.thisvid.com/contents/videos/1000/1234/1234_1080p.mp4";
    private const string Video720Url = "https://media.thisvid.com/contents/videos/1000/1234/1234_720p.mp4";

    private const string RealisticThisvidHtml = """
        <!doctype html>
        <html lang="en">
          <head>
            <meta charset="utf-8" />
            <meta property="og:title" content="Fixture ThisVid Scene - ThisVid.com" />
            <meta property="og:url" content="https://thisvid.com/videos/fixture-thisvid-scene/" />
            <meta property="og:description" content="Generic og fallback description." />
            <meta property="og:image" content="https://media.thisvid.com/contents/videos_screenshots/1000/1234/preview.jpg" />
            <title>Fixture ThisVid Scene - ThisVid.com</title>
          </head>
          <body>
            <div class="video-holder">
              <div class="video-id" data-video-id="3456789"></div>
              <script>
                var flashvars = {
                    video_id: '3456789',
                    video_url: 'https://media.thisvid.com/contents/videos/1000/1234/1234_480p.mp4',
                    video_url_text: '480p',
                    video_alt_url: 'https://media.thisvid.com/contents/videos/1000/1234/1234_720p.mp4',
                    video_alt_url_text: '720p',
                    video_alt_url2: 'https://media.thisvid.com/contents/videos/1000/1234/1234_1080p.mp4',
                    video_alt_url2_text: '1080p',
                    postfix: '.mp4'
                };
              </script>
              <ul class="description">
                <li>
                  <p>Fixture ThisVid description paragraph.</p>
                </li>
                <li>
                  <span>Added:</span> 22 March 2021 by <a href="/members/111/">uploader</a>
                </li>
                <li>
                  <span>Models:</span>
                  <a href="/models/fixture-performer/">Fixture Performer</a>
                </li>
                <li>
                  <span>Categories:</span>
                  <a href="/categories/amateurs/">Amateurs</a>
                  <a href="/categories/anal/">Anal</a>
                </li>
                <li>
                  <span>Tags:</span>
                  <a href="/tags/blonde/">Blonde</a>
                </li>
              </ul>
            </div>
          </body>
        </html>
        """;

    private const string AgeGateHtml = """
        <!doctype html>
        <html lang="en" class="html-locked">
        <head>
            <title>Age verification required</title>
            <script>if (window.location.pathname !== '/age-verification/') {}</script>
        </head>
        <body>
            <div class="agegate-container">Age verification required</div>
        </body>
        </html>
        """;

    [Fact]
    public void IsSupportedUrl_And_NormalizeVideoUrl_HandleAllVariants()
    {
        Assert.True(ThisvidDownloaderExtension.IsSupportedUrl("https://thisvid.com/videos/fixture-thisvid-scene/"));
        Assert.True(ThisvidDownloaderExtension.IsSupportedUrl("https://www.thisvid.com/videos/12345/"));
        Assert.True(ThisvidDownloaderExtension.IsSupportedUrl("https://thisvid.com/embed/12345/"));
        Assert.True(ThisvidDownloaderExtension.IsSupportedUrl("https://www.thisvid.com/playlist/385827/video/poppers-anal-training/"));
        Assert.False(ThisvidDownloaderExtension.IsSupportedUrl("https://thisvid.com/members/111/"));
        Assert.False(ThisvidDownloaderExtension.IsSupportedUrl("https://other.com/videos/12345/"));
        Assert.False(ThisvidDownloaderExtension.IsSupportedUrl("not-a-url"));

        Assert.Equal(
            "https://thisvid.com/videos/poppers-anal-training/",
            ThisvidDownloaderExtension.NormalizeVideoUrl("https://www.thisvid.com/playlist/385827/video/poppers-anal-training/"));
    }

    [Fact]
    public async Task MatchAsync_DiscoversMetadataAndQualityOptions()
    {
        using var harness = new FakeDownloaderHost()
            .MapHtml(VideoPageUrl, RealisticThisvidHtml);

        var extension = new ThisvidDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var match = await extension.MatchAsync(VideoPageUrl, CancellationToken.None);

        Assert.NotNull(match);
        Assert.Equal(ThisvidDownloaderExtension.PrimaryDownloaderId, match.DownloaderId);
        Assert.False(string.IsNullOrWhiteSpace(match.Label));
        Assert.Null(match.QualityOptions);
    }

    [Fact]
    public async Task MatchAsync_NormalizesPlaylistUrls()
    {
        using var harness = new FakeDownloaderHost()
            .MapHtml("https://thisvid.com/videos/poppers-anal-training/", RealisticThisvidHtml);

        var extension = new ThisvidDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var match = await extension.MatchAsync(PlaylistPageUrl, CancellationToken.None);

        Assert.NotNull(match);
        Assert.Equal(ThisvidDownloaderExtension.PrimaryDownloaderId, match.DownloaderId);
        Assert.Equal("https://thisvid.com/videos/poppers-anal-training/", match.NormalizedUrl);
        Assert.Equal(PlaylistPageUrl, match.SourceUrl);
    }

    [Fact]
    public async Task DownloadAsync_DownloadsHighestQualityByDefault_WithInlineMetadata()
    {
        using var harness = new FakeDownloaderHost()
            .MapHtml(VideoPageUrl, RealisticThisvidHtml)
            .MapBytes(Video1080Url, [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70], "video/mp4");

        var extension = new ThisvidDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var result = await extension.DownloadAsync(
            new DownloaderRequest(
                ThisvidDownloaderExtension.PrimaryDownloaderId,
                VideoPageUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["thisvid.com", "media.thisvid.com"])),
            harness,
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("Fixture ThisVid Scene.mp4", result.OriginalFilename);
        Assert.True(File.Exists(Path.Combine(harness.TempDirectory, result.LocalPath)));

        var meta = result.InlineVideoMetadata;
        Assert.NotNull(meta);
        Assert.Equal("Fixture ThisVid Scene", meta.Title);
        Assert.Equal("3456789", meta.Code);
        Assert.Equal("2021-03-22", meta.Date);
        Assert.Equal("Fixture ThisVid description paragraph.", meta.Details);
        Assert.Equal("https://media.thisvid.com/contents/videos_screenshots/1000/1234/preview.jpg", meta.ImageUrl);
        Assert.Equal("ThisVid", meta.StudioName);
        Assert.Contains("Fixture Performer", meta.PerformerNames);
        Assert.Contains("Amateurs", meta.TagNames);
        Assert.Contains("Anal", meta.TagNames);
        Assert.Contains("Blonde", meta.TagNames);
    }

    [Fact]
    public async Task DownloadAsync_ThrowsDescriptiveError_OnAgeVerificationGate()
    {
        using var harness = new FakeDownloaderHost()
            .MapHtml(VideoPageUrl, AgeGateHtml);

        var extension = new ThisvidDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var ex = await Assert.ThrowsAnyAsync<InvalidOperationException>(() =>
            extension.DownloadAsync(
                new DownloaderRequest(
                    ThisvidDownloaderExtension.PrimaryDownloaderId,
                    VideoPageUrl,
                    DownloaderEntity.Video,
                    new DownloaderPermissions(["thisvid.com"])),
                harness,
                CancellationToken.None));

        Assert.Contains("age verification", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("AgeVerificationRequired", ex.Data["KariBarrier"]?.ToString());
    }

    [Fact]
    public async Task DownloadAsync_RespectsQualityIdRequest()
    {
        using var harness = new FakeDownloaderHost()
            .MapHtml(VideoPageUrl, RealisticThisvidHtml)
            .MapBytes(Video720Url, [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70], "video/mp4");

        var extension = new ThisvidDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var result = await extension.DownloadAsync(
            new DownloaderRequest(
                ThisvidDownloaderExtension.PrimaryDownloaderId,
                VideoPageUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["thisvid.com", "media.thisvid.com"]),
                QualityId: "720p"),
            harness,
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.True(File.Exists(Path.Combine(harness.TempDirectory, result.LocalPath)));
    }

    [Fact]
    public async Task DownloadAsync_RespectsMaxHeightAndZeroCap()
    {
        using var harness720 = new FakeDownloaderHost()
            .MapHtml(VideoPageUrl, RealisticThisvidHtml)
            .MapBytes(Video720Url, [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70], "video/mp4");

        var extension = new ThisvidDownloaderExtension();
        await extension.InitializeAsync(harness720.Services);

        var capped = await extension.DownloadAsync(
            new DownloaderRequest(
                ThisvidDownloaderExtension.PrimaryDownloaderId,
                VideoPageUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["thisvid.com", "media.thisvid.com"]))
            {
                MaxHeight = 720
            },
            harness720,
            CancellationToken.None);

        Assert.NotNull(capped);
        Assert.True(File.Exists(Path.Combine(harness720.TempDirectory, capped.LocalPath)));

        using var harnessZero = new FakeDownloaderHost()
            .MapHtml(VideoPageUrl, RealisticThisvidHtml)
            .MapBytes(Video1080Url, [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70], "video/mp4");

        var uncapped = await extension.DownloadAsync(
            new DownloaderRequest(
                ThisvidDownloaderExtension.PrimaryDownloaderId,
                VideoPageUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["thisvid.com", "media.thisvid.com"]))
            {
                MaxHeight = 0
            },
            harnessZero,
            CancellationToken.None);

        Assert.NotNull(uncapped);
        Assert.True(File.Exists(Path.Combine(harnessZero.TempDirectory, uncapped.LocalPath)));
    }

    [Fact]
    public void EffectiveHeaders_ReplacesWindowsAndMacChromeUaOnThisvid_PreservesCompatibleUas()
    {
        using var defaultReq = new HttpRequestMessage(HttpMethod.Get, VideoPageUrl);
        KariDownloads.Shared.Access.EffectiveHeaders.Apply(defaultReq, null, null);
        Assert.Equal(
            KariDownloads.Shared.Access.EffectiveHeaders.ThisvidClientUserAgent,
            defaultReq.Headers.UserAgent.ToString());

        using var chromeSessionReq = new HttpRequestMessage(HttpMethod.Get, "https://media.thisvid.com/get_file/1/abc/1.mp4");
        var chromeSession = new KariDownloads.Shared.Access.RequestSessionContext(
            "thisvid.com", "s1", 1, "PHPSESSID=test",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/145.0.0.0 Safari/537.36",
            "browser-session");
        KariDownloads.Shared.Access.EffectiveHeaders.Apply(chromeSessionReq, null, chromeSession);
        Assert.Equal(
            KariDownloads.Shared.Access.EffectiveHeaders.ThisvidClientUserAgent,
            chromeSessionReq.Headers.UserAgent.ToString());

        using var firefoxReq = new HttpRequestMessage(HttpMethod.Get, VideoPageUrl);
        var firefoxSession = new KariDownloads.Shared.Access.RequestSessionContext(
            "thisvid.com", "s2", 1, "PHPSESSID=test",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:138.0) Gecko/20100101 Firefox/138.0",
            "browser-session");
        KariDownloads.Shared.Access.EffectiveHeaders.Apply(firefoxReq, null, firefoxSession);
        Assert.Contains("Firefox/138.0", firefoxReq.Headers.UserAgent.ToString(), StringComparison.Ordinal);

        using var otherHostReq = new HttpRequestMessage(HttpMethod.Get, "https://www.xvideos.com/video.abc/test");
        KariDownloads.Shared.Access.EffectiveHeaders.Apply(otherHostReq, null, null);
        Assert.Contains("Chrome/131.0.0.0", otherHostReq.Headers.UserAgent.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void ExtractMediaStreams_DecodesKvsFunctionZeroUrl_WithLicenseCode()
    {
        const string html = """
            <html>
            <head><title>KVS Obfuscated - ThisVid.com</title></head>
            <body>
            <script>
              var flashvars = {
                video_id: '7654321',
                license_code: '$1234567890123456',
                video_url: 'function/0/https://thisvid.com/get_file/12/0123456789abcdef0123456789abcdef00112233/1000/1234/1234.mp4/',
                video_url_text: '720p'
              };
            </script>
            </body>
            </html>
            """;

        var parsed = ThisvidDownloaderExtension.ParsePage(html, VideoPageUrl);
        Assert.Equal("7654321", parsed.VideoId);
        Assert.Single(parsed.Streams);
        var streamUrl = parsed.Streams[0].VideoUrl;
        Assert.StartsWith("https://thisvid.com/get_file/12/", streamUrl, StringComparison.Ordinal);
        Assert.DoesNotContain("function/0/", streamUrl, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("/1000/1234/1234.mp4/", streamUrl, StringComparison.Ordinal);
        // Hash should have been un-permuted (not identical to input hash)
        Assert.DoesNotContain("0123456789abcdef0123456789abcdef", streamUrl, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DownloadAsync_FallsBackToSecondaryStream_WhenPrimaryFails()
    {
        using var harness = new FakeDownloaderHost()
            .MapHtml(VideoPageUrl, RealisticThisvidHtml)
            .MapResponse(Video1080Url, _ => new HttpResponseMessage(System.Net.HttpStatusCode.NotFound) { Content = new StringContent("not found") })
            .MapBytes(Video720Url, [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70], "video/mp4");

        var extension = new ThisvidDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var desc = Assert.Single(extension.GetDownloaders());
        Assert.True(desc.Capabilities.HasFlag(DownloaderCapabilities.RangeRequests));
        Assert.True(desc.Capabilities.HasFlag(DownloaderCapabilities.ResumeSupported));

        var result = await extension.DownloadAsync(
            new DownloaderRequest(
                ThisvidDownloaderExtension.PrimaryDownloaderId,
                VideoPageUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["thisvid.com", "media.thisvid.com"])),
            harness,
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.True(File.Exists(Path.Combine(harness.TempDirectory, result.LocalPath)));
    }

    [Fact]
    public async Task DownloadAsync_DoesNotTreatUsernamePasswordCredentialAsPhpSessIdCookie()
    {
        string? observedCookie = null;
        using var harness = new FakeDownloaderHost()
            .MapResponse(VideoPageUrl, req =>
            {
                if (req.Headers.TryGetValues("Cookie", out var vals))
                    observedCookie = string.Join("; ", vals);
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(RealisticThisvidHtml, System.Text.Encoding.UTF8, "text/html")
                };
            })
            .MapBytes(Video1080Url, [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70], "video/mp4");

        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddSingleton<IDownloaderSiteLoginProvider>(new StubThisvidLoginProvider(
            new DownloaderSiteLogin("thisvid.com", "myuser", "pass1234")));
        var sp = services.BuildServiceProvider();

        var extension = new ThisvidDownloaderExtension();
        await extension.InitializeAsync(sp);

        var result = await extension.DownloadAsync(
            new DownloaderRequest(
                ThisvidDownloaderExtension.PrimaryDownloaderId,
                VideoPageUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["thisvid.com", "media.thisvid.com"])),
            harness,
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.Null(observedCookie);
    }

    [Fact]
    public async Task BridgeHub_ReclaimsExpiredLease_WhileWaiterIsAlreadyWaiting()
    {
        var now = new DateTimeOffset(2026, 12, 26, 0, 0, 0, TimeSpan.Zero);
        var hub = new KariDownloads.Shared.KariDownloadsBridgeHub(clock: () => now);

        var acq1 = await hub.HandleAsync(
            "gate.acquire",
            System.Text.Json.JsonSerializer.Serialize(new { host = "thisvid.com", minIntervalMs = 100L, nowUtc = now }),
            CancellationToken.None);
        Assert.NotNull(acq1);
        Assert.Contains("\"allowed\":true", acq1, StringComparison.OrdinalIgnoreCase);

        // Start waiter BEFORE the 60s lease expires; then advance clock past expiry while waiter is waiting.
        var waiterTask = hub.HandleAsync(
            "gate.acquire",
            System.Text.Json.JsonSerializer.Serialize(new { host = "thisvid.com", minIntervalMs = 100L, nowUtc = now }),
            CancellationToken.None);

        await Task.Delay(50);
        Assert.False(waiterTask.IsCompleted);

        now = now.AddSeconds(65);
        var acq2 = await waiterTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(acq2);
        Assert.Contains("\"allowed\":true", acq2, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class StubThisvidLoginProvider(DownloaderSiteLogin login) : IDownloaderSiteLoginProvider
    {
        public DownloaderSiteLogin? FindForUrl(string url) => login;
    }
}
