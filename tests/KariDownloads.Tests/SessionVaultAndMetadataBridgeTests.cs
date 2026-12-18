using System.Net;
using System.Text;
using System.Text.Json;
using BatchDownloader;
using Cove.Core.DTOs;
using Cove.Plugins;
using KariDownloads.Shared;
using Microsoft.Extensions.DependencyInjection;
using XcomDownloader;

namespace KariDownloads.Tests;

[Collection("SiteRequestGate")]
public sealed class SessionVaultAndMetadataBridgeTests : IDisposable
{
    public SessionVaultAndMetadataBridgeTests()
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

    [Fact]
    public async Task SessionVault_RejectsUnlistedDomainsAndStripsTrackers_RedactsGet()
    {
        var vault = new BatchSessionVaultService();

        var badSite = await vault.PushAsync(new PushSiteSessionRequest
        {
            SiteKey = "mail.google.com",
            UserAgent = "Mozilla/5.0 Test",
            Cookies = [new IncomingSiteCookieDto { Name = "SID", Value = "secret", Domain = "mail.google.com" }]
        });
        Assert.False(badSite.Ok);

        var mismatchDomain = await vault.PushAsync(new PushSiteSessionRequest
        {
            SiteKey = "x.com",
            UserAgent = "Mozilla/5.0 Test",
            Cookies = [new IncomingSiteCookieDto { Name = "auth_token", Value = "secret", Domain = "evil.example" }]
        });
        Assert.False(mismatchDomain.Ok);

        var push = await vault.PushAsync(new PushSiteSessionRequest
        {
            SiteKey = "x.com",
            UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) Chrome/131.0.0.0",
            Cookies =
            [
                new IncomingSiteCookieDto { Name = "auth_token", Value = "tok123", Domain = ".x.com", Secure = true, HttpOnly = true, ExpiresAt = 1893456000 },
                new IncomingSiteCookieDto { Name = "ct0", Value = "csrf456", Domain = "x.com", Secure = true, ExpiresAt = 1893456000 },
                new IncomingSiteCookieDto { Name = "_ga", Value = "GA1.2.123", Domain = ".x.com" },
                new IncomingSiteCookieDto { Name = "_fbp", Value = "fb.1.123", Domain = ".x.com" },
                new IncomingSiteCookieDto { Name = "personalization_id", Value = "track", Domain = ".x.com" }
            ]
        });

        Assert.True(push.Ok, push.Error);
        Assert.NotNull(push.Session);
        Assert.Equal("x.com", push.Session!.SiteKey);
        Assert.Equal(2, push.Session.CookieCount);
        Assert.Equal(["auth_token", "ct0"], push.Session.CookieNames);

        var listed = await vault.ListRedactedAsync();
        var listedJson = JsonSerializer.Serialize(listed);
        Assert.DoesNotContain("tok123", listedJson, StringComparison.Ordinal);
        Assert.DoesNotContain("csrf456", listedJson, StringComparison.Ordinal);

        var bridged = await vault.GetForBridgeAsync("x.com", CancellationToken.None);
        Assert.NotNull(bridged);
        Assert.Contains("auth_token=tok123", bridged!.CookieHeader, StringComparison.Ordinal);
        Assert.DoesNotContain("_ga=", bridged.CookieHeader, StringComparison.Ordinal);
        Assert.StartsWith("# Netscape HTTP Cookie File", bridged.NetscapeCookiesText, StringComparison.Ordinal);
        Assert.Contains(".x.com\tTRUE\t/\tTRUE\t1893456000\tauth_token\ttok123", bridged.NetscapeCookiesText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SiteRequestGate_CachesHtmlForTwoMinutesAcrossCalls()
    {
        var exchange = new ExtensionServiceExchange();
        var hub = new KariDownloadsBridgeHub();
        exchange.Publish("karinauts.tools.batch-downloader", hub.AsDelegate());
        var sp = new ServiceCollection().AddSingleton<IExtensionServiceExchange>(exchange).BuildServiceProvider();
        KariDownloadsBridge.AttachServices(sp);

        var now = new DateTimeOffset(2026, 12, 18, 2, 0, 0, TimeSpan.Zero);
        SiteRequestGate.Clock = () => now;
        SiteRequestGate.Delay = (_, _) => Task.CompletedTask;

        var calls = 0;
        using var handler = new StubHttpHandler(_ =>
        {
            calls++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<html><title>Cached Scene</title></html>", Encoding.UTF8, "text/html")
            };
        });
        using var client = new HttpClient(handler);

        var first = await SiteRequestGate.FetchHtmlAsync(client, "https://justthegays.tv/video/test-1", TimeSpan.FromSeconds(2.5), CancellationToken.None);
        now = now.AddSeconds(30);
        var second = await SiteRequestGate.FetchHtmlAsync(client, "https://justthegays.tv/video/test-1", TimeSpan.FromSeconds(2.5), CancellationToken.None);

        Assert.Equal(first, second);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task LoopbackCoveApiClient_AppliesMatchedUrlScraper_AndPreservesPreselectedStudio()
    {
        var recordedRequests = new List<(HttpMethod Method, string Path, string? Body)>();
        using var handler = new StubHttpHandler(async req =>
        {
            var body = req.Content != null ? await req.Content.ReadAsStringAsync() : null;
            recordedRequests.Add((req.Method, req.RequestUri!.AbsolutePath, body));

            if (req.RequestUri.AbsolutePath == "/api/system/scrapers")
            {
                return JsonResponse(new[]
                {
                    new ScraperSummaryDto("karinauts.scrapers.just-the-gays-tv.video", "JustTheGays.tv Video Scraper", "video", ["url"], ["justthegays.tv/video/"], "", [])
                });
            }

            if (req.RequestUri.AbsolutePath == "/api/videos/42")
            {
                return JsonResponse(new { id = 42, title = "", date = (string?)null, details = (string?)null, code = (string?)null, director = (string?)null, imagePath = (string?)null, studioId = 7, studioName = "Preselected", files = new[] { new { basename = "downloaded.mp4" } } });
            }

            if (req.RequestUri.AbsolutePath == "/api/scrape-attempts")
            {
                return JsonResponse(new { id = Guid.Parse("11111111-1111-1111-1111-111111111111"), status = "success" });
            }

            if (req.RequestUri.AbsolutePath == "/api/scrape-attempts/11111111-1111-1111-1111-111111111111/apply")
            {
                return JsonResponse(new { applied = true });
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var client = new LoopbackCoveApiClient(handler, new Uri("http://127.0.0.1:5073"), (_, _) => Task.FromResult<string?>("pat_test"));
        var sp = new ServiceCollection().BuildServiceProvider();

        var (matched, applied, detail) = await client.TryApplyScraperMetadataAsync(
            sp,
            videoId: 42,
            candidateUrl: "https://justthegays.tv/video/demo-scene",
            hasPreselectedStudio: true,
            createMissingTags: true,
            createMissingPerformers: true,
            createMissingStudio: true,
            markOrganized: false,
            hydratePerformers: false,
            CancellationToken.None);

        Assert.True(matched);
        Assert.True(applied);
        Assert.Equal("JustTheGays.tv Video Scraper", detail);

        var applyReq = recordedRequests.Single(r => r.Path.EndsWith("/apply", StringComparison.Ordinal));
        Assert.Contains("\"studio\":\"skip\"", applyReq.Body, StringComparison.Ordinal);
        Assert.Contains("\"title\"", applyReq.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MediaFinalizer_RecordsInlineVideoMetadataInBridge_ForUnscrapedSites()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "kari-bridge-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var fakeFile = Path.Combine(tempDir, "video.mp4");
            await File.WriteAllBytesAsync(fakeFile, [1, 2, 3, 4]);
            var host = new FakeHost(tempDir);
            var meta = new ScrapedVideoDto
            {
                Title = "X Video Title",
                StudioName = "CreatorHandle",
                Urls = ["https://x.com/creator/status/999"]
            };

            await MediaFinalizer.CompleteVideoAsync(
                new DownloaderResult("video.mp4", "x-video.mp4", InlineVideoMetadata: meta),
                host,
                ffmpegPath: string.Empty,
                CancellationToken.None);

            var bridged = await KariDownloadsBridge.TryGetInlineVideoMetadataAsync(["https://x.com/creator/status/999#cove-media=1"], CancellationToken.None);
            Assert.NotNull(bridged);
            Assert.Equal("X Video Title", bridged!.Title);
            Assert.Equal("CreatorHandle", bridged.StudioName);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task YtDlpResolver_WritesAndDeletesEphemeralNetscapeLease_WhenPushedCookiesProvided()
    {
        string? observedCookiePath = null;
        string? observedCookieContent = null;
        IReadOnlyList<string>? observedArgs = null;

        var runner = new FakeXcomRunner(args =>
        {
            observedArgs = args;
            var idx = args.ToList().IndexOf("--cookies");
            if (idx >= 0 && idx + 1 < args.Count)
            {
                observedCookiePath = args[idx + 1];
                observedCookieContent = File.ReadAllText(observedCookiePath);
            }
            return new ResolverOutput(0, "{\"id\":\"999\",\"title\":\"Gated Post\",\"uploader\":\"u\",\"formats\":[{\"format_id\":\"mp4-720\",\"url\":\"https://video.twimg.com/ext_tw_video/1/vid/720x1280/a.mp4\",\"ext\":\"mp4\",\"protocol\":\"https\",\"vcodec\":\"avc1\",\"acodec\":\"mp4a\",\"width\":720,\"height\":1280,\"tbr\":1200}]}", "");
        });

        var resolver = new YtDlpResolver(runner);
        Assert.True(XcomUrlParser.TryParse("https://x.com/creator/status/999", out var status));
        var netscape = "# Netscape HTTP Cookie File\n.x.com\tTRUE\t/\tTRUE\t1893456000\tauth_token\tabc\n";

        var media = await resolver.ResolveAsync(
            status,
            "yt-dlp.exe",
            CancellationToken.None,
            cookiesFile: null,
            netscapeCookiesContent: netscape,
            userAgent: "Mozilla/5.0 TestUA");

        Assert.Single(media);
        Assert.NotNull(observedCookiePath);
        Assert.Equal(netscape, observedCookieContent);
        Assert.False(File.Exists(observedCookiePath!));
        Assert.Contains("--user-agent", observedArgs!);
        Assert.Contains("Mozilla/5.0 TestUA", observedArgs!);
    }

    [Fact]
    public async Task ImportNetscapeAsync_AutoRoutesMultiSiteCookiesStripsTrackersAndRespectsRetainHours()
    {
        var fixedNow = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        var futureExp = fixedNow.AddDays(30).ToUnixTimeSeconds();
        var pastExp = fixedNow.AddDays(-1).ToUnixTimeSeconds();

        var vault = new BatchSessionVaultService(protector: null, clock: () => fixedNow);
        var netscape = string.Join("\n", [
            "# Netscape HTTP Cookie File",
            $"#HttpOnly_.boyfriend.tv\tTRUE\t/\tTRUE\t{futureExp}\tPHPSESSID\tsuper_secret_bf_session",
            $".boyfriend.tv\tTRUE\t/\tTRUE\t{futureExp}\t_ga\tGA1.2.tracker",
            $".boyfriend.tv\tTRUE\t/\tTRUE\t{pastExp}\tremember_me\texpired_token",
            $"thisvid.com\tFALSE\t/\tTRUE\t{futureExp}\tPHPSESSID\tsuper_secret_tv_session",
            $".evil.example\tTRUE\t/\tTRUE\t{futureExp}\tPHPSESSID\tforeign_domain_ignored"
        ]);

        var (ok, code, error, result) = await vault.ImportNetscapeAsync(
            "desktop:default",
            new ImportNetscapeCookiesRequest
            {
                CookiesText = netscape,
                UserAgent = "Mozilla/5.0 NetscapeTest",
                RetainHours = 168
            });

        Assert.True(ok, $"{code}: {error}");
        Assert.NotNull(result);
        Assert.Equal(2, result!.Imported.Count);
        Assert.Equal(5, result.ParsedLines);
        Assert.Equal(3, result.IgnoredLines);

        var bf = Assert.Single(result.Imported, s => s.SiteKey == "boyfriend.tv");
        Assert.Equal(1, bf.UsableUnpartitionedCookieCount);
        Assert.Equal(["PHPSESSID"], bf.CookieNames);
        Assert.Equal(fixedNow.AddHours(168), bf.RetainUntil);

        var tv = Assert.Single(result.Imported, s => s.SiteKey == "thisvid.com");
        Assert.Equal(1, tv.UsableUnpartitionedCookieCount);
        Assert.Equal(["PHPSESSID"], tv.CookieNames);

        // Redacted DTOs must never leak raw cookie values
        var serialized = JsonSerializer.Serialize(result);
        Assert.DoesNotContain("super_secret_bf_session", serialized);
        Assert.DoesNotContain("super_secret_tv_session", serialized);

        // PushV2Async also supports cookiesText + retainHours directly
        var (okSingle, _, _, statusSingle) = await vault.PushV2Async(
            "desktop:default",
            new PushSiteSessionV2Request
            {
                ProtocolVersion = 2,
                SiteKey = "boyfriend.tv",
                RetainHours = 336,
                CookiesText = netscape
            });
        Assert.True(okSingle);
        Assert.Equal(fixedNow.AddHours(336), statusSingle!.RetainUntil);
    }

    [Fact]
    public async Task ImportNetscapeAsync_RejectsEmptyForeignOnlyAndInvalidRetention()
    {
        var vault = new BatchSessionVaultService();

        var empty = await vault.ImportNetscapeAsync("desktop:default", new ImportNetscapeCookiesRequest { CookiesText = "  " });
        Assert.False(empty.Ok);
        Assert.Equal("NO_COOKIES_PROVIDED", empty.Code);

        var badRetain = await vault.ImportNetscapeAsync("desktop:default", new ImportNetscapeCookiesRequest { CookiesText = "# comment", RetainHours = 9999 });
        Assert.False(badRetain.Ok);
        Assert.Equal("INVALID_RETENTION", badRetain.Code);

        var foreignOnly = await vault.ImportNetscapeAsync("desktop:default", new ImportNetscapeCookiesRequest
        {
            CookiesText = ".evil.example\tTRUE\t/\tTRUE\t2000000000\tPHPSESSID\tabc"
        });
        Assert.False(foreignOnly.Ok);
        Assert.Equal("NO_WANTED_COOKIES", foreignOnly.Code);
        Assert.Contains("evil.example", foreignOnly.Error);
        Assert.DoesNotContain("abc", foreignOnly.Error);
    }

    [Fact]
    public async Task ImportNetscapeAsync_AcceptsCookieEditorJsonFloatExpiryAndNonTrackerFunctionalCookies()
    {
        var fixedNow = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        var futureFloat = fixedNow.AddDays(14).ToUnixTimeSeconds() + 0.789;
        var vault = new BatchSessionVaultService(protector: null, clock: () => fixedNow);

        var jsonExport = $$"""
        [
          { "name": "laravel_session", "value": "secret_laravel_val", "domain": ".gayfappy.com", "path": "/", "secure": true, "httpOnly": true, "expirationDate": {{futureFloat.ToString(System.Globalization.CultureInfo.InvariantCulture)}} },
          { "name": "XSRF-TOKEN", "value": "secret_xsrf_val", "domain": "gayfappy.com", "path": "/", "hostOnly": true, "secure": true, "httpOnly": false, "expirationDate": {{futureFloat.ToString(System.Globalization.CultureInfo.InvariantCulture)}} },
          { "name": "_ga", "value": "tracker_val", "domain": ".gayfappy.com", "path": "/", "expirationDate": {{futureFloat.ToString(System.Globalization.CultureInfo.InvariantCulture)}} }
        ]
        """;

        var (ok, code, error, result) = await vault.ImportNetscapeAsync(
            "desktop:default",
            new ImportNetscapeCookiesRequest { CookiesText = jsonExport, RetainHours = 168 });

        Assert.True(ok, $"{code}: {error}");
        var gf = Assert.Single(result!.Imported, s => s.SiteKey == "gayfappy.com");
        Assert.Equal(2, gf.UsableUnpartitionedCookieCount);
        Assert.Contains("laravel_session", gf.CookieNames);
        Assert.Contains("XSRF-TOKEN", gf.CookieNames);
        Assert.DoesNotContain("_ga", gf.CookieNames);
        Assert.DoesNotContain("secret_laravel_val", JsonSerializer.Serialize(result));
    }

    private static HttpResponseMessage JsonResponse(object value) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
    };

    private sealed class StubHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        public StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> syncResponder)
            : this(req => Task.FromResult(syncResponder(req))) { }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => responder(request);
    }

    private sealed class FakeHost(string tempDirectory) : IDownloaderHost
    {
        public string TempDirectory { get; } = tempDirectory;
        public IHttpClientFactory HttpClients => throw new NotSupportedException();
        public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        public void ReportProgress(double progress, string message) { }
    }

    private sealed class FakeXcomRunner(Func<IReadOnlyList<string>, ResolverOutput> onRun) : IXcomProcessRunner
    {
        public Task<ResolverOutput> RunAsync(string executable, IReadOnlyList<string> arguments, CancellationToken ct)
            => Task.FromResult(onRun(arguments));
    }
}
