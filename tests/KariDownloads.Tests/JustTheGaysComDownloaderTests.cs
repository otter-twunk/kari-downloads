using System.Runtime.CompilerServices;
using Cove.Plugins;
using JustTheGaysComDownloader;
using KariDownloads.Shared;
using KariDownloads.Tests.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace KariDownloads.Tests;

[Collection("SiteRequestGate")]
public sealed class JustTheGaysComDownloaderTests
{
    [Theory]
    [InlineData("https://justthegays.com/video/15307-alex-doe-and-sam-roe-fuck-outside/", true)]
    [InlineData("https://www.justthegays.com/video/15307-alex-doe-and-sam-roe-fuck-outside/embed/", true)]
    [InlineData("https://justthegays.com/wp-json/wp/v2/video/15307", true)]
    [InlineData("https://justthegays.hr1alfri.xyz/l/l/09.26/mig/172367w.mp4", true)]
    [InlineData("https://justthegays.com/categories/bareback-082611/", false)]
    [InlineData("https://justthegays.com/performers/alex-doe-102617/", false)]
    [InlineData("https://justthegays.tv/video/alex-doe-fucks-sam-roe-pxeg5", false)]
    [InlineData("https://example.com/video/12345", false)]
    public async Task IsSupportedUrl_And_MatchAsync_FilterUrlsCorrectly(string url, bool expectedSupported)
    {
        Assert.Equal(expectedSupported, JustTheGaysComDownloaderExtension.IsSupportedUrl(url));

        if (!expectedSupported)
        {
            var extension = new JustTheGaysComDownloaderExtension();
            var match = await extension.MatchAsync(url, CancellationToken.None);
            Assert.Null(match);
        }
    }

    [Fact]
    public async Task MatchAsync_MatchesFromUrlWithoutHttpRequests()
    {
        // Map a throwing handler via an empty FakeDownloaderHost: any HTTP call would fail or 404,
        // and we also verify a custom throwing IHttpClientFactory is never invoked.
        var httpCalls = 0;
        var services = new ServiceCollection();
        services.AddSingleton<IHttpClientFactory>(new ThrowingHttpClientFactory(() => httpCalls++));
        using var sp = services.BuildServiceProvider();

        var extension = new JustTheGaysComDownloaderExtension();
        await extension.InitializeAsync(sp);

        var match = await extension.MatchAsync(
            "https://justthegays.com/video/237864-evan-ginger-is-always-horny-after-the-gym-a-naked-solo/",
            CancellationToken.None);

        Assert.Equal(0, httpCalls);
        Assert.NotNull(match);
        Assert.Equal(JustTheGaysComDownloaderExtension.PrimaryDownloaderId, match.DownloaderId);
        Assert.Equal("https://justthegays.com/video/237864-evan-ginger-is-always-horny-after-the-gym-a-naked-solo/", match.NormalizedUrl);
        Assert.Equal("Evan Ginger Is Always Horny After The Gym A Naked Solo", match.Label);
    }

    private sealed class ThrowingHttpClientFactory(Action onCreate) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            onCreate();
            throw new InvalidOperationException("MatchAsync must not make HTTP requests.");
        }
    }

    [Fact]
    public async Task JustTheGaysCom_VideoSceneHtml_DownloadsDirectMp4AndExtractsMetadata()
    {
        const string pageUrl = "https://justthegays.com/video/15307-danny-senpai-and-trent-benz-fuck-outside-102622/";
        const string mp4Url = "https://justthegays.hr1alfri.xyz/l/l/04.23/mig/107167.mp4";
        const string comHtml = """
            <!doctype html>
            <html lang="en-US">
            <head>
                <meta property="og:title" content="Danny Senpai and Trent Benz fuck outside - JustTheGays.com - Best Free Gay Porn" />
                <meta property="og:image" content="https://justthegays.com/wp-content/uploads/2023/04/107167p.jpg" />
                <link rel="alternate" type="application/json" href="https://justthegays.com/wp-json/wp/v2/video/15307" />
            </head>
            <body>
                <article id="post-15307" class="post-15307 video type-video">
                    <div class="player-embed">
                        <video id="video_kgvid_0" playsinline controls preload="auto">
                            <source src="https://justthegays.hr1alfri.xyz/l/l/04.23/mig/107167.mp4" type="video/mp4" data-res="Full" />
                        </video>
                    </div>
                    <h1 class="post-title">Danny Senpai and Trent Benz fuck outside</h1>
                    <div class="post-meta">
                        <time datetime="2023-04-26 07:19:00" class="date">3 years</time>
                        <div class="post-terms post-categories">
                            <a href="https://justthegays.com/categories/anal-102617/" rel="tag">Anal</a>
                            <a href="https://justthegays.com/categories/outdoor-102617/" rel="tag">Outdoor</a>
                            <a href="https://justthegays.com/categories/young-twink-102617/" rel="tag">Young/Twink</a>
                        </div>
                    </div>
                    <div class="post-content">
                        <p>Danny Senpai and Trent Benz fuck outside &#8211; JustTheGays.com | Just The Gays &#8211; Hot outdoor bareback scene. Stream the hottest and newest gay porn videos for free from your favorite guys on OnlyFans.</p>
                        <div class="post-tags">
                            <a href="https://justthegays.com/performers/danny-senpai-102617/" rel="tag">Danny Senpai</a>
                            <a href="https://justthegays.com/performers/trent-benz-102617/" rel="tag">Trent Benz</a>
                        </div>
                    </div>
                </article>
            </body>
            </html>
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(pageUrl, comHtml)
            .MapBytes(mp4Url, [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70, 0x6D, 0x70, 0x34, 0x32], "video/mp4");

        var extension = new JustTheGaysComDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var match = await extension.MatchAsync(pageUrl, CancellationToken.None);
        Assert.NotNull(match);
        Assert.Equal("Danny Senpai And Trent Benz Fuck Outside", match.Label);

        var result = await extension.DownloadAsync(
            new DownloaderRequest(
                JustTheGaysComDownloaderExtension.PrimaryDownloaderId,
                pageUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["justthegays.com", "justthegays.hr1alfri.xyz"])),
            harness,
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("Danny Senpai and Trent Benz fuck outside.mp4", result.OriginalFilename);
        Assert.True(File.Exists(Path.Combine(harness.TempDirectory, result.LocalPath)));

        var meta = result.InlineVideoMetadata;
        Assert.NotNull(meta);
        Assert.Equal("Danny Senpai and Trent Benz fuck outside", meta.Title);
        Assert.Equal("15307", meta.Code);
        Assert.Equal("2023-04-26", meta.Date);
        Assert.Equal("Hot outdoor bareback scene.", meta.Details);
        Assert.Equal("https://justthegays.com/wp-content/uploads/2023/04/107167p.jpg", meta.ImageUrl);
        Assert.Equal("Just The Gays", meta.StudioName);
        Assert.Equal(["Danny Senpai", "Trent Benz"], meta.PerformerNames);
        Assert.Equal(["Anal", "Outdoor", "Young/Twink"], meta.TagNames);
    }

    [Fact]
    public async Task JustTheGaysCom_WithoutInlineSource_FallsBackToWpRestApiVideopack()
    {
        const string pageUrl = "https://justthegays.com/video/98765-marco-polo-fucks-bastian-moreyra/";
        const string apiUrl = "https://justthegays.com/wp-json/wp/v2/video/98765";
        const string mp4Url = "https://justthegays.hr1alfri.xyz/l/l/05.24/mig/98765w.mp4";

        const string htmlWithoutVideoTag = """
            <!doctype html>
            <html lang="en">
            <head>
                <meta property="og:title" content="Marco Polo Fucks Bastian Moreyra - JustTheGays" />
                <meta property="og:image" content="https://justthegays.com/wp-content/uploads/2024/05/marco-polo.jpg" />
                <link rel="alternate" type="application/json" href="https://justthegays.com/wp-json/wp/v2/video/98765" />
            </head>
            <body>
                <article class="post-98765">
                    <h1>Marco Polo Fucks Bastian Moreyra</h1>
                </article>
            </body>
            </html>
            """;

        const string wpJson = """
            {
              "id": 98765,
              "date": "2024-05-12T09:15:00",
              "slug": "98765-marco-polo-fucks-bastian-moreyra",
              "link": "https://justthegays.com/video/98765-marco-polo-fucks-bastian-moreyra/",
              "title": { "rendered": "Marco Polo Fucks Bastian Moreyra" },
              "content": { "rendered": "<p>Marco Polo and Bastian Moreyra go at it in this amateur clip. Jerk to hot gay porn from Marco Polo, Bastian Moreyra. Thousands of hours of amateur Bareback, Latin videos. Stream the hottest and newest gay porn videos for free at JustTheGays.</p>" },
              "playbacks": "[videopack]https:\\/\\/justthegays.hr1alfri.xyz\\/l\\/l\\/05.24\\/mig\\/98765w.mp4[\\/videopack]"
            }
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(pageUrl, htmlWithoutVideoTag)
            .MapJson(apiUrl + "?_embed=1", wpJson)
            .MapBytes(mp4Url, [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70], "video/mp4");

        var extension = new JustTheGaysComDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var result = await extension.DownloadAsync(
            new DownloaderRequest(
                JustTheGaysComDownloaderExtension.PrimaryDownloaderId,
                pageUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["justthegays.com", "justthegays.hr1alfri.xyz"])),
            harness,
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("Marco Polo Fucks Bastian Moreyra.mp4", result.OriginalFilename);
        Assert.NotNull(result.InlineVideoMetadata);
        Assert.Equal("98765", result.InlineVideoMetadata.Code);
        Assert.Equal("2024-05-12", result.InlineVideoMetadata.Date);
        Assert.Equal(["Marco Polo", "Bastian Moreyra"], result.InlineVideoMetadata.PerformerNames);
        Assert.Equal(["Bareback", "Latin"], result.InlineVideoMetadata.TagNames);
    }

    [Fact]
    public async Task JustTheGaysCom_RejectsLogoAndExtractsJsonLdThumbnailForInlineMetadata()
    {
        const string pageUrl = "https://justthegays.com/video/230416-angel-elias-drills-nathan-luna-raw/";
        const string mp4Url = "https://justthegays.hr1alfri.xyz/l/l/10.26/mig/172641w.mp4";
        const string htmlWithLogoAndJsonLd = """
            <!doctype html>
            <html>
            <head>
                <meta property="og:title" content="Angel Elias drills Nathan Luna raw - JustTheGays.com" />
                <meta property="og:image" content="https://justthegays.com/wp-content/uploads/2026/07/output-removebg-preview.png" />
                <script type="application/ld+json">
                {
                    "@context": "https://schema.org/",
                    "@type": "VideoObject",
                    "name": "Angel Elias drills Nathan Luna raw",
                    "thumbnailUrl": [
                        "https://justthegays.com/wp-content/uploads/2026/10/172641w.mp4-150x150.jpg",
                        "https://justthegays.com/wp-content/uploads/2026/10/172641w.mp4.jpg"
                    ]
                }
                </script>
            </head>
            <body>
                <article class="post-230416 video">
                    <video playsinline controls>
                        <source src="https://justthegays.hr1alfri.xyz/l/l/10.26/mig/172641w.mp4" type="video/mp4" />
                    </video>
                    <h1>Angel Elias drills Nathan Luna raw</h1>
                    <div class="post-content">
                        <div class="post-tags">
                            <a href="https://justthegays.com/performers/angel-elias-102617/" rel="tag">Angel Elias</a>
                            <a href="https://justthegays.com/performers/nathan-luna-102617/" rel="tag">Nathan Luna</a>
                        </div>
                    </div>
                </article>
                <div id="footer-sidebar-2">
                    <ul id="menu-performers" class="menu">
                        <li class="menu-item"><a href="https://justthegays.com/performers/alejandro-pino-hotalex6-092628/"><span class="menu-icon-wrap"><span class="menu-title menu-text">Alejandro Pino (hotalex6)</span></span></a></li>
                        <li class="menu-item"><a href="https://justthegays.com/performers/ashton-summers-ossanjurjo-092628/"><span class="menu-icon-wrap"><span class="menu-title menu-text">Ashton Summers (ossanjurjo)</span></span></a></li>
                    </ul>
                </div>
            </body>
            </html>
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(pageUrl, htmlWithLogoAndJsonLd)
            .MapBytes(mp4Url, [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70], "video/mp4");

        var extension = new JustTheGaysComDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var result = await extension.DownloadAsync(
            new DownloaderRequest(
                JustTheGaysComDownloaderExtension.PrimaryDownloaderId,
                pageUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["justthegays.com", "justthegays.hr1alfri.xyz"])),
            harness,
            CancellationToken.None);

        Assert.NotNull(result);
        var meta = result.InlineVideoMetadata;
        Assert.NotNull(meta);
        Assert.Equal("Angel Elias drills Nathan Luna raw", meta.Title);
        Assert.Equal("https://justthegays.com/wp-content/uploads/2026/10/172641w.mp4.jpg", meta.ImageUrl);
        Assert.Equal(["Angel Elias", "Nathan Luna"], meta.PerformerNames);
        Assert.DoesNotContain("Alejandro Pino", meta.PerformerNames);
        Assert.DoesNotContain("Ashton Summers", meta.PerformerNames);
    }

    [Fact]
    public async Task JustTheGaysCom_WhenUrlRedirectsTo404_RecoversAndDownloadsRelocatedVideo()
    {
        const string oldUrl = "https://justthegays.com/video/16422-peachyyboy-dominates-romeo-twink-with-a-dildo-he-cum-on-his-ass-22-052623/";
        const string newUrl = "https://justthegays.com/video/38038-peachyyboy-dominates-romeo-twink-with-a-dildo-before-he-cum-on-his-ass-102622/";
        const string mp4Url = "https://justthegays.hr1alfri.xyz/l/l/09.23/mig/38038.mp4";

        const string page404Html = """
            <!doctype html>
            <html>
            <head>
                <link rel="canonical" href="https://justthegays.com/page-404/" />
            </head>
            <body>
                <h1>Page Not Found</h1>
                <p>The video you're looking for has moved.</p>
            </body>
            </html>
            """;

        var searchApiUrl = $"https://justthegays.com/wp-json/wp/v2/search?subtype=video&per_page=5&search={Uri.EscapeDataString("peachyyboy dominates romeo twink with a dildo he cum on his ass")}";
        const string searchJson = """
            [
              {
                "id": 38038,
                "title": "Peachyyboy dominates Romeo Twink with a dildo before he cum on his ass",
                "url": "https://justthegays.com/video/38038-peachyyboy-dominates-romeo-twink-with-a-dildo-before-he-cum-on-his-ass-102622/",
                "type": "video",
                "subtype": "video"
              }
            ]
            """;

        const string newHtml = """
            <!doctype html>
            <html>
            <head>
                <title>Peachyyboy dominates Romeo Twink with a dildo before he cum on his ass - JustTheGays.com</title>
                <link rel="canonical" href="https://justthegays.com/video/38038-peachyyboy-dominates-romeo-twink-with-a-dildo-before-he-cum-on-his-ass-102622/" />
            </head>
            <body>
                <article class="post-38038 video">
                    <video playsinline controls>
                        <source src="https://justthegays.hr1alfri.xyz/l/l/09.23/mig/38038.mp4" type="video/mp4" />
                    </video>
                    <h1>Peachyyboy dominates Romeo Twink with a dildo before he cum on his ass</h1>
                    <div class="post-tags">
                        <a href="https://justthegays.com/performers/peachyyboy-102617/" rel="tag">PeachyyBoy</a>
                        <a href="https://justthegays.com/performers/romeo-twink-102617/" rel="tag">Romeo Twink</a>
                    </div>
                </article>
            </body>
            </html>
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(oldUrl, page404Html)
            .MapHtml(searchApiUrl, searchJson)
            .MapHtml(newUrl, newHtml)
            .MapBytes(mp4Url, [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70], "video/mp4");

        var extension = new JustTheGaysComDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var result = await extension.DownloadAsync(
            new DownloaderRequest(
                JustTheGaysComDownloaderExtension.PrimaryDownloaderId,
                oldUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["justthegays.com", "justthegays.hr1alfri.xyz"])),
            harness,
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("Peachyyboy dominates Romeo Twink with a dildo before he cum on his ass.mp4", result.OriginalFilename);
        Assert.NotNull(result.InlineVideoMetadata);
        Assert.Equal(["PeachyyBoy", "Romeo Twink"], result.InlineVideoMetadata.PerformerNames);
    }

    [RequiresFfmpegFact("libx264")]
    public async Task JustTheGaysCom_DownloadWithIndexAtEnd_IsFaststartedBeforeHandoff()
    {
        const string pageUrl = "https://justthegays.com/video/15307-danny-senpai-and-trent-benz-fuck-outside-102622/";
        const string mp4Url = "https://justthegays.hr1alfri.xyz/l/l/04.23/mig/107167.mp4";
        const string html = """
            <!doctype html>
            <html lang="en-US">
            <head><meta property="og:title" content="Spec Check - JustTheGays.com - Best Free Gay Porn" /></head>
            <body>
                <article id="post-15307" class="post-15307 video type-video">
                    <video><source src="https://justthegays.hr1alfri.xyz/l/l/04.23/mig/107167.mp4" type="video/mp4" /></video>
                    <h1 class="post-title">Spec Check</h1>
                </article>
            </body>
            </html>
            """;

        // What justthegays.com serves: H.264/AAC MP4 with the moov index after the media data.
        var source = Path.Combine(Path.GetTempPath(), "jtg-spec-" + Guid.NewGuid().ToString("N") + ".mp4");
        TestFfmpeg.Make("-f", "lavfi", "-i", "testsrc=duration=3:size=160x120:rate=10", "-f", "lavfi", "-i", "sine=duration=3",
            "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest", source);
        var payload = await File.ReadAllBytesAsync(source);
        File.Delete(source);
        Assert.False(MediaOutputSpec.HasMoovBeforeMdat(new MemoryStream(payload)));

        using var harness = new FakeDownloaderHost()
            .MapHtml(pageUrl, html)
            .MapBytes(mp4Url, payload, "video/mp4");

        var extension = new JustTheGaysComDownloaderExtension();
        extension.ConfigureServices(new ServiceCollection(), ContextWithFfmpeg(TestFfmpeg.Path!));
        await extension.InitializeAsync(harness.Services);

        var result = await extension.DownloadAsync(
            new DownloaderRequest(
                JustTheGaysComDownloaderExtension.PrimaryDownloaderId,
                pageUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["justthegays.com", "justthegays.hr1alfri.xyz"])),
            harness,
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("Spec Check.mp4", result.OriginalFilename);
        var saved = Path.Combine(harness.TempDirectory, result.LocalPath);
        await using (var stream = File.OpenRead(saved))
            Assert.True(MediaOutputSpec.HasMoovBeforeMdat(stream));
        Assert.Contains(harness.ProgressUpdates, u => u.Message?.StartsWith("Optimised video for playback") == true);
    }

    /// <summary>
    /// Builds the host's ExtensionContext with an ffmpegPath setting. The SDK offers no public factory for tests,
    /// so the instance is created uninitialised and only its Configuration is set.
    /// </summary>
    private static ExtensionContext ContextWithFfmpeg(string ffmpegPath)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ffmpegPath"] = ffmpegPath })
            .Build();
        var context = (ExtensionContext)RuntimeHelpers.GetUninitializedObject(typeof(ExtensionContext));
        var property = typeof(ExtensionContext).GetProperty(nameof(ExtensionContext.Configuration))!;
        if (property.SetMethod is not null)
            property.SetValue(context, configuration);
        else
            typeof(ExtensionContext).GetField("<Configuration>k__BackingField",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(context, configuration);
        return context;
    }
}
