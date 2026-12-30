using System.Net;
using System.Text;
using Cove.Plugins;
using GaysBeingGayDownloader;
using KariDownloads.Shared;
using KariDownloads.Shared.Access;
using KariDownloads.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace KariDownloads.Tests;

[Collection("SiteRequestGate")]
public sealed class GaysBeingGayDownloaderTests : IDisposable
{
    private static readonly Type DownloaderGateType =
        typeof(GaysBeingGayDownloaderExtension).Assembly.GetType("KariDownloads.Shared.SiteRequestGate", throwOnError: true)!;
    private static readonly Type DownloaderBridgeType =
        typeof(GaysBeingGayDownloaderExtension).Assembly.GetType("KariDownloads.Shared.KariDownloadsBridge", throwOnError: true)!;

    public GaysBeingGayDownloaderTests()
    {
        ResetDownloaderGate();
    }

    public void Dispose()
    {
        ResetDownloaderGate(restoreDefaults: true);
    }

    private static void ResetDownloaderGate(bool restoreDefaults = false)
    {
        const System.Reflection.BindingFlags Flags =
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;

        DownloaderBridgeType.GetMethod("DetachExchangeForTests", Flags)!.Invoke(null, null);
        DownloaderGateType.GetMethod("ResetForTests", Flags)!.Invoke(null, null);
        DownloaderGateType.GetField("Clock", Flags)!
            .SetValue(null, (Func<DateTimeOffset>)(() => DateTimeOffset.UtcNow));
        DownloaderGateType.GetField("Delay", Flags)!
            .SetValue(null, restoreDefaults ? (Func<TimeSpan, CancellationToken, Task>)Task.Delay : (Func<TimeSpan, CancellationToken, Task>)((_, _) => Task.CompletedTask));
    }

    [Theory]
    [InlineData("https://gaysbeinggay.com/video/366427-ashton-summers-fucks-bunker-i-spy-a-fitness-guy/", true)]
    [InlineData("https://www.gaysbeinggay.com/video/366427-ashton-summers-fucks-bunker-i-spy-a-fitness-guy/embed/", true)]
    [InlineData("https://gaysbeinggay.com/video/12345-mr.smith-and-co/", true)]
    [InlineData("https://gaysbeinggay.com/wp-json/wp/v2/video/366427", true)]
    [InlineData("https://gaysbeinggay.com/?post_type=video&p=366427", true)]
    [InlineData("https://gaysbeinggay.com/video/page/", false)]
    [InlineData("https://gaysbeinggay.com/video/feed/", false)]
    [InlineData("https://gaysbeinggay.com/categories/bareback/", false)]
    [InlineData("https://gaysbeinggay.com/performers/ashton-summers/", false)]
    [InlineData("https://justthegays.com/video/15307-danny-senpai-and-trent-benz-fuck-outside/", false)]
    [InlineData("https://example.com/video/12345", false)]
    public async Task IsSupportedUrl_And_MatchAsync_FilterUrlsCorrectly(string url, bool expectedSupported)
    {
        Assert.Equal(expectedSupported, GaysBeingGayDownloaderExtension.IsSupportedUrl(url));

        if (!expectedSupported)
        {
            var extension = new GaysBeingGayDownloaderExtension();
            var match = await extension.MatchAsync(url, CancellationToken.None);
            Assert.Null(match);
        }
    }

    [Theory]
    [InlineData("http://www.gaysbeinggay.com/video/366427-sample-slug?utm_source=x#top", "https://gaysbeinggay.com/video/366427-sample-slug/")]
    [InlineData("http://gaysbeinggay.com/?p=366427", "https://gaysbeinggay.com/?post_type=video&p=366427")]
    [InlineData("http://gaysbeinggay.com/wp-json/wp/v2/video/366427/", "https://gaysbeinggay.com/wp-json/wp/v2/video/366427")]
    public void NormalizeSupportedUrl_UpgradesToHttpsAndCanonicalizes(string input, string expected)
    {
        Assert.Equal(expected, GaysBeingGayDownloaderExtension.NormalizeSupportedUrl(input));
    }

    [Fact]
    public async Task MatchAsync_MatchesFromUrlWithoutHttpRequests()
    {
        var httpCalls = 0;
        var services = new ServiceCollection();
        services.AddSingleton<IHttpClientFactory>(new ThrowingHttpClientFactory(() => httpCalls++));
        using var sp = services.BuildServiceProvider();

        var extension = new GaysBeingGayDownloaderExtension();
        await extension.InitializeAsync(sp);

        var match = await extension.MatchAsync(
            "https://www.gaysbeinggay.com/video/366427-ashton-summers-fucks-bunker-i-spy-a-fitness-guy/embed/",
            CancellationToken.None);

        Assert.Equal(0, httpCalls);
        Assert.NotNull(match);
        Assert.Equal(GaysBeingGayDownloaderExtension.PrimaryDownloaderId, match.DownloaderId);
        Assert.Equal("https://gaysbeinggay.com/video/366427-ashton-summers-fucks-bunker-i-spy-a-fitness-guy/", match.NormalizedUrl);
        Assert.Equal("Ashton Summers Fucks Bunker I Spy A Fitness Guy", match.Label);
    }

    [Fact]
    public async Task DownloadAsync_ExtractsDirectMp4AndMetadataFromHtmlFixture()
    {
        const string pageUrl = "https://gaysbeinggay.com/video/228411-gael-riok-a-flip-fuck-with-rhyheim-shabazz-11262/";
        const string mp4Url = "https://justthegays.hr1alfri.xyz/l/l/09.26/mig/172131w.mp4";
        const string html = """
            <!doctype html>
            <html lang="en-US">
            <head>
                <meta property="og:title" content="Gael Riok – a flip fuck with Rhyheim Shabazz - GaysBeingGay.com | GaysBeingGay" />
                <meta property="og:image" content="https://gaysbeinggay.com/wp-content/uploads/2026/09/172131p.jpg" />
                <link rel="alternate" type="application/json" href="https://gaysbeinggay.com/wp-json/wp/v2/video/228411" />
            </head>
            <body>
                <article id="post-228411" class="post-228411 video type-video">
                    <div class="player-embed">
                        <video class="video-js kg-video-js-skin" id="video_kgvid_0" playsinline controls preload="auto">
                            <source data-res="480p" src="https://justthegays.hr1alfri.xyz/l/l/09.26/mig/172131_480.mp4" type="video/mp4" />
                            <source data-res="Full" src="https://justthegays.hr1alfri.xyz/l/l/09.26/mig/172131w.mp4" type="video/mp4" />
                        </video>
                    </div>
                    <h1 class="post-title">Gael Riok &#8211; a flip fuck with Rhyheim Shabazz</h1>
                    <div class="post-meta">
                        <time datetime="2026-09-20 03:40:47" class="date">3 months</time>
                        <div class="d-inline-block post-terms post-categories">
                            <a href="https://gaysbeinggay.com/categories/anal/" rel="tag">Anal</a>
                            <a href="https://gaysbeinggay.com/categories/black/" rel="tag">Black</a>
                        </div>
                    </div>
                    <div class="post-tags mb-3">
                        <a href="https://gaysbeinggay.com/performers/gael-riok/" rel="tag">Gael Riok</a>
                        <a href="https://gaysbeinggay.com/performers/rhyheim-shabazz/" rel="tag">Rhyheim Shabazz</a>
                        <a href="https://gaysbeinggay.com/performers/featured/" rel="tag">Featured</a>
                    </div>
                    <div class="post-content">
                        <p>Gael Riok &#8211; a flip fuck with Rhyheim Shabazz &#8211; GaysBeingGay | GaysBeinggay.com &#8211; Flip fuck session in the hotel room. Thousands of hours of amateur videos. Stream the hottest and newest gay sex and porn videos for free.</p>
                    </div>
                </article>
            </body>
            </html>
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(pageUrl, html)
            .MapBytes(mp4Url, [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70, 0x6D, 0x70, 0x34, 0x32], "video/mp4");

        var extension = new GaysBeingGayDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var result = await extension.DownloadAsync(
            new DownloaderRequest(
                GaysBeingGayDownloaderExtension.PrimaryDownloaderId,
                pageUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["gaysbeinggay.com", "justthegays.hr1alfri.xyz"])),
            harness,
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("Gael Riok – a flip fuck with Rhyheim Shabazz.mp4", result.OriginalFilename);
        Assert.True(File.Exists(Path.Combine(harness.TempDirectory, result.LocalPath)));

        var meta = result.InlineVideoMetadata;
        Assert.NotNull(meta);
        Assert.Equal("Gael Riok – a flip fuck with Rhyheim Shabazz", meta.Title);
        Assert.Equal("228411", meta.Code);
        Assert.Equal("2026-09-20", meta.Date);
        Assert.Equal("Flip fuck session in the hotel room.", meta.Details);
        Assert.Equal("https://gaysbeinggay.com/wp-content/uploads/2026/09/172131p.jpg", meta.ImageUrl);
        Assert.Equal("GaysBeingGay", meta.StudioName);
        Assert.Equal(["Gael Riok", "Rhyheim Shabazz"], meta.PerformerNames);
        Assert.Equal(["Anal", "Black"], meta.TagNames);
        Assert.Equal([pageUrl], meta.Urls);
    }

    [Fact]
    public async Task DownloadAsync_RepairsMalformedSingleSlashVideoUrl()
    {
        const string pageUrl = "https://gaysbeinggay.com/video/362472-an-old-video-of-a-young-ashton-summers-fucking-landon-vega/";
        const string repairedMp4Url = "https://p.justthegays.plus/gbg/12.26/mig/176832v.mp4";
        const string html = """
            <!doctype html>
            <html>
            <head>
                <meta property="og:title" content="An old video of a young Ashton Summers fucking Landon Vega - GaysBeingGay.com | GaysBeingGay" />
                <meta property="og:image" content="https://gaysbeinggay.com/wp-content/uploads/2026/12/176832p.jpg" />
            </head>
            <body>
                <article class="post-362472 video categories-bareback video_tag-ashton-summers video_tag-featured">
                    <video id="video_kgvid_0" controls>
                        <source data-res="Full" src="https:/p.justthegays.plus/gbg/12.26/mig/176832v.mp4" type="video/mp4" />
                    </video>
                    <h1>An old video of a young Ashton Summers fucking Landon Vega</h1>
                    <time datetime="2026-12-14 12:19:40">2 weeks</time>
                </article>
            </body>
            </html>
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(pageUrl, html)
            .MapBytes(repairedMp4Url, [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70], "video/mp4");

        var extension = new GaysBeingGayDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var result = await extension.DownloadAsync(
            new DownloaderRequest(
                GaysBeingGayDownloaderExtension.PrimaryDownloaderId,
                pageUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["gaysbeinggay.com", "p.justthegays.plus"])),
            harness,
            CancellationToken.None);

        Assert.NotNull(result?.InlineVideoMetadata);
        Assert.Equal("An old video of a young Ashton Summers fucking Landon Vega.mp4", result.OriginalFilename);
        Assert.Equal("362472", result.InlineVideoMetadata.Code);
        Assert.Equal("2026-12-14", result.InlineVideoMetadata.Date);
        Assert.Equal(["Ashton Summers"], result.InlineVideoMetadata.PerformerNames);
        Assert.Equal(["Bareback"], result.InlineVideoMetadata.TagNames);
    }

    [Fact]
    public async Task DownloadAsync_QueryPermalink_RoutesDirectlyToWpRestApi()
    {
        const string queryUrl = "https://gaysbeinggay.com/?post_type=video&p=366436";
        const string apiUrl = "https://gaysbeinggay.com/wp-json/wp/v2/video/366436?_embed=1";
        const string mp4Url = "https://p.justthegays.plus/gbg/12.26/mig/178523v.mp4";
        const string wpJson = """
            {
              "id": 366436,
              "date": "2026-12-30T03:46:24",
              "link": "https://gaysbeinggay.com/video/366436-beau-mance-gets-double-stuffed/",
              "title": { "rendered": "Beau Mance Gets Double Stuffed" },
              "content": { "rendered": "" },
              "playbacks": "[videopack]https:\/\/p.justthegays.plus\/gbg\/12.26\/mig\/178523v.mp4[\/videopack]"
            }
            """;

        using var harness = new FakeDownloaderHost()
            .MapJson(apiUrl, wpJson)
            .MapBytes(mp4Url, [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70], "video/mp4");

        var extension = new GaysBeingGayDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var result = await extension.DownloadAsync(
            new DownloaderRequest(
                GaysBeingGayDownloaderExtension.PrimaryDownloaderId,
                queryUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["gaysbeinggay.com", "p.justthegays.plus"])),
            harness,
            CancellationToken.None);

        Assert.NotNull(result?.InlineVideoMetadata);
        Assert.Equal("366436", result.InlineVideoMetadata.Code);
        Assert.Equal("Beau Mance Gets Double Stuffed", result.InlineVideoMetadata.Title);
    }

    [Fact]
    public async Task DownloadAsync_AllowsThirdPartyCdnWhenPermissionsOnlyListPageHost()
    {
        const string pageUrl = "https://gaysbeinggay.com/video/362132-fucked-with-toys-cock-fisted-and-bred-with-atxtwink/";
        const string cdnMp4Url = "https://p.justthegays.plus/gbg/12.26/mig/176397v.mp4";
        const string html = """
            <!doctype html>
            <html>
            <body>
                <article class="post-362132 video">
                    <video id="video_kgvid_0" controls>
                        <source data-res="Full" src="https://p.justthegays.plus/gbg/12.26/mig/176397v.mp4" type="video/mp4" />
                    </video>
                    <h1 class="post-title">Fucked with toys</h1>
                </article>
            </body>
            </html>
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(pageUrl, html)
            .MapBytes(cdnMp4Url, [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70], "video/mp4");

        var extension = new GaysBeingGayDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        // Mirrors Cove's live DownloaderService behavior: AllowNetworkHosts only lists the page host.
        var result = await extension.DownloadAsync(
            new DownloaderRequest(
                GaysBeingGayDownloaderExtension.PrimaryDownloaderId,
                pageUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["gaysbeinggay.com"])),
            harness,
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("Fucked with toys.mp4", result.OriginalFilename);
        Assert.True(File.Exists(Path.Combine(harness.TempDirectory, result.LocalPath)));
    }

    [Fact]
    public async Task DownloadAsync_WithoutInlineSource_FallsBackToWpRestApiVideopackAndEmbeddedTerms()
    {
        const string pageUrl = "https://gaysbeinggay.com/video/366436-beau-mance-gets-double-stuffed/";
        const string apiUrl = "https://gaysbeinggay.com/wp-json/wp/v2/video/366436?_embed=1";
        const string mp4Url = "https://p.justthegays.plus/gbg/12.26/mig/178523v.mp4";

        const string htmlWithoutVideoTag = """
            <!doctype html>
            <html>
            <head>
                <meta property="og:title" content="Beau Mance Gets Double Stuffed - GaysBeingGay.com | GaysBeingGay" />
                <meta property="og:image" content="https://gaysbeinggay.com/wp-content/uploads/2026/10/squarelogo.jpg" />
                <link rel="alternate" type="application/json" href="https://gaysbeinggay.com/wp-json/wp/v2/video/366436" />
            </head>
            <body>
                <article class="post-366436">
                    <h1 class="post-title">Beau Mance Gets Double Stuffed</h1>
                </article>
            </body>
            </html>
            """;

        const string wpJson = """
            {
              "id": 366436,
              "date": "2026-12-30T03:46:24",
              "slug": "366436-beau-mance-gets-double-stuffed",
              "link": "https://gaysbeinggay.com/video/366436-beau-mance-gets-double-stuffed/",
              "title": { "rendered": "Beau Mance Gets Double Stuffed" },
              "content": { "rendered": "" },
              "playbacks": "[videopack]https:\/p.justthegays.plus\/gbg\/12.26\/mig\/178523v.mp4[\/videopack]",
              "_embedded": {
                "wp:featuredmedia": [
                  { "source_url": "https://gaysbeinggay.com/wp-content/uploads/2026/12/178523p.jpg" }
                ],
                "wp:term": [
                  [
                    { "taxonomy": "categories", "name": "Bareback" },
                    { "taxonomy": "categories", "name": "Double Penetration" }
                  ],
                  [
                    { "taxonomy": "video_tag", "name": "Beau Mance" },
                    { "taxonomy": "video_tag", "name": "Bruce Garcia" },
                    { "taxonomy": "video_tag", "name": "Featured" }
                  ]
                ]
              }
            }
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(pageUrl, htmlWithoutVideoTag)
            .MapJson(apiUrl, wpJson)
            .MapBytes(mp4Url, [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70], "video/mp4");

        var extension = new GaysBeingGayDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var result = await extension.DownloadAsync(
            new DownloaderRequest(
                GaysBeingGayDownloaderExtension.PrimaryDownloaderId,
                pageUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["gaysbeinggay.com", "p.justthegays.plus"])),
            harness,
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.NotNull(result.InlineVideoMetadata);
        Assert.Equal("366436", result.InlineVideoMetadata.Code);
        Assert.Equal("2026-12-30", result.InlineVideoMetadata.Date);
        Assert.Equal("https://gaysbeinggay.com/wp-content/uploads/2026/12/178523p.jpg", result.InlineVideoMetadata.ImageUrl);
        Assert.Equal(["Beau Mance", "Bruce Garcia"], result.InlineVideoMetadata.PerformerNames);
        Assert.Equal(["Bareback", "Double Penetration"], result.InlineVideoMetadata.TagNames);
    }

    [Fact]
    public async Task DownloadAsync_RejectsSquareLogoAndPicksFullSizeJsonLdThumbnail()
    {
        const string pageUrl = "https://gaysbeinggay.com/video/366564-rhyheim-in-prague-ep-4/";
        const string mp4Url = "https://p.justthegays.plus/gbg/12.26/mig/178388v.mp4";
        const string html = """
            <!doctype html>
            <html>
            <head>
                <meta property="og:title" content="Rhyheim in Prague Ep 4 - GaysBeingGay.com | GaysBeingGay" />
                <meta property="og:image" content="https://gaysbeinggay.com/wp-content/uploads/2026/10/squarelogo.jpg" />
                <script type="application/ld+json">
                {
                    "@context": "https://schema.org/",
                    "@type": "VideoObject",
                    "name": "Rhyheim in Prague Ep 4",
                    "datePublished": "2026-12-30 03:35:50",
                    "thumbnailUrl": [
                        "https://gaysbeinggay.com/wp-content/uploads/2026/12/178388p-150x150.jpg",
                        "https://gaysbeinggay.com/wp-content/uploads/2026/12/178388p-300x169.jpg",
                        "https://gaysbeinggay.com/wp-content/uploads/2026/12/178388p.jpg"
                    ]
                }
                </script>
            </head>
            <body>
                <article class="post-366564 video">
                    <video controls>
                        <source src="https://p.justthegays.plus/gbg/12.26/mig/178388v.mp4" type="video/mp4" />
                    </video>
                    <h1>Rhyheim in Prague Ep 4</h1>
                </article>
                <div id="footer-sidebar-2">
                    <ul class="menu">
                        <li class="menu-item"><a href="https://gaysbeinggay.com/performers/sidebar-guy/" rel="tag">Sidebar Guy</a></li>
                    </ul>
                </div>
            </body>
            </html>
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(pageUrl, html)
            .MapBytes(mp4Url, [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70], "video/mp4");

        var extension = new GaysBeingGayDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var result = await extension.DownloadAsync(
            new DownloaderRequest(
                GaysBeingGayDownloaderExtension.PrimaryDownloaderId,
                pageUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["gaysbeinggay.com", "p.justthegays.plus"])),
            harness,
            CancellationToken.None);

        Assert.NotNull(result?.InlineVideoMetadata);
        Assert.Equal("https://gaysbeinggay.com/wp-content/uploads/2026/12/178388p.jpg", result.InlineVideoMetadata.ImageUrl);
        Assert.Equal("2026-12-30", result.InlineVideoMetadata.Date);
        Assert.Empty(result.InlineVideoMetadata.PerformerNames);
    }

    [Fact]
    public async Task DownloadAsync_RecoversMovedVideoFromWordPress301ToPage404BehindSucuri()
    {
        const string oldUrl = "https://gaysbeinggay.com/video/11111-josh-brady-fucks-christopher-white/";
        const string page404Url = "https://gaysbeinggay.com/page-404/";
        const string searchUrl = "https://gaysbeinggay.com/wp-json/wp/v2/search?subtype=video&per_page=5&search=josh%20brady%20fucks%20christopher%20white";
        const string newUrl = "https://gaysbeinggay.com/video/366562-josh-brady-fucks-christopher-white-work-sucks/";
        const string mp4Url = "https://p.justthegays.plus/gbg/12.26/mig/178400v.mp4";

        const string page404Html = """
            <!doctype html>
            <html>
            <head>
                <title>404 - GaysBeingGay.com | GaysbeingGay</title>
                <link rel="canonical" href="https://gaysbeinggay.com/page-404/" />
            </head>
            <body><p>Page Not Found</p></body>
            </html>
            """;

        const string searchJson = """
            [
              {
                "id": 366562,
                "title": "Josh Brady fucks Christopher White &#8211; Work Sucks",
                "url": "https://gaysbeinggay.com/video/366562-josh-brady-fucks-christopher-white-work-sucks/",
                "type": "post",
                "subtype": "video"
              }
            ]
            """;

        const string movedHtml = """
            <!doctype html>
            <html>
            <body>
                <article class="post-366562 video">
                    <video id="video_kgvid_0" controls><source src="https://p.justthegays.plus/gbg/12.26/mig/178400v.mp4" type="video/mp4" /></video>
                    <h1 class="post-title">Josh Brady fucks Christopher White &#8211; Work Sucks</h1>
                    <time datetime="2026-12-30 03:36:01">32 minutes</time>
                </article>
            </body>
            </html>
            """;

        using var harness = new FakeDownloaderHost()
            // Simulate live gaysbeinggay.com WordPress 301 redirect carrying Sucuri proxy headers + X-Redirect-By: WordPress
            .MapResponse(oldUrl, req =>
            {
                var resp = new HttpResponseMessage(HttpStatusCode.MovedPermanently) { RequestMessage = req };
                resp.Headers.Location = new Uri(page404Url);
                resp.Headers.TryAddWithoutValidation("Server", "Sucuri/Cloudproxy");
                resp.Headers.TryAddWithoutValidation("X-Sucuri-ID", "16032");
                resp.Headers.TryAddWithoutValidation("X-Redirect-By", "WordPress");
                return resp;
            })
            .MapHtml(page404Url, page404Html)
            .MapJson(searchUrl, searchJson)
            .MapHtml(newUrl, movedHtml)
            .MapBytes(mp4Url, [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70], "video/mp4");

        var extension = new GaysBeingGayDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var result = await extension.DownloadAsync(
            new DownloaderRequest(
                GaysBeingGayDownloaderExtension.PrimaryDownloaderId,
                oldUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["gaysbeinggay.com", "p.justthegays.plus"])),
            harness,
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("Josh Brady fucks Christopher White – Work Sucks.mp4", result.OriginalFilename);
        Assert.Equal("366562", result.InlineVideoMetadata?.Code);
    }

    [Fact]
    public async Task DownloadAsync_DoesNotDownloadUnrelatedVideoOn404Recovery()
    {
        const string deletedUrl = "https://gaysbeinggay.com/video/11111-unique-deleted-scene-alpha/";
        const string searchUrl = "https://gaysbeinggay.com/wp-json/wp/v2/search?subtype=video&per_page=5&search=unique%20deleted%20scene%20alpha";
        const string unrelatedSearchJson = """
            [
              {
                "id": 99999,
                "title": "Completely Different Performers In Studio",
                "url": "https://gaysbeinggay.com/video/99999-completely-different-performers-in-studio/",
                "type": "post",
                "subtype": "video"
              }
            ]
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(deletedUrl, "<html><head><title>404 - GaysBeingGay.com</title></head></html>")
            .MapJson(searchUrl, unrelatedSearchJson);

        var extension = new GaysBeingGayDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            extension.DownloadAsync(
                new DownloaderRequest(
                    GaysBeingGayDownloaderExtension.PrimaryDownloaderId,
                    deletedUrl,
                    DownloaderEntity.Video,
                    new DownloaderPermissions(["gaysbeinggay.com", "p.justthegays.plus"])),
                harness,
                CancellationToken.None));

        Assert.Contains("404", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DownloadAsync_RejectsPrivateIpSsrfMediaUrl()
    {
        const string pageUrl = "https://gaysbeinggay.com/video/366999-ssrf-test/";
        const string html = """
            <!doctype html>
            <html>
            <body>
                <article class="post-366999 video">
                    <video id="video_kgvid_0" controls>
                        <source src="http://127.0.0.1/internal-secret.mp4" type="video/mp4" />
                    </video>
                    <h1 class="post-title">SSRF Test</h1>
                </article>
            </body>
            </html>
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(pageUrl, html);

        var extension = new GaysBeingGayDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            extension.DownloadAsync(
                new DownloaderRequest(
                    GaysBeingGayDownloaderExtension.PrimaryDownloaderId,
                    pageUrl,
                    DownloaderEntity.Video,
                    new DownloaderPermissions(["*"])),
                harness,
                CancellationToken.None));

        Assert.Equal("DESTINATION_NOT_ALLOWED", ex.Message);
    }

    [Fact]
    public async Task DownloadAsync_Sucuri307ChallengeRedirect_TriggersBarrier()
    {
        const string pageUrl = "https://gaysbeinggay.com/video/366888-sucuri-challenge/";

        using var harness = new FakeDownloaderHost()
            .MapResponse(pageUrl, req =>
            {
                var resp = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect) { RequestMessage = req };
                resp.Headers.Location = new Uri("https://gaysbeinggay.com/sucuri-challenge");
                resp.Headers.TryAddWithoutValidation("Server", "Sucuri/Cloudproxy");
                resp.Headers.TryAddWithoutValidation("X-Sucuri-ID", "16032");
                return resp;
            });

        var extension = new GaysBeingGayDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var ex = await Assert.ThrowsAnyAsync<InvalidOperationException>(() =>
            extension.DownloadAsync(
                new DownloaderRequest(
                    GaysBeingGayDownloaderExtension.PrimaryDownloaderId,
                    pageUrl,
                    DownloaderEntity.Video,
                    new DownloaderPermissions(["gaysbeinggay.com"])),
                harness,
                CancellationToken.None));

        Assert.True(AccessWire.TryRead(ex, out var failure));
        Assert.Equal(AccessKind.ChallengeRequired, failure!.Kind);
    }

    private sealed class ThrowingHttpClientFactory(Action onCreate) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            onCreate();
            throw new InvalidOperationException("MatchAsync must not make HTTP requests.");
        }
    }
}
