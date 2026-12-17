using Cove.Core.DTOs;
using Cove.Plugins;
using JustTheGaysComScraper;
using KariDownloads.Tests.Infrastructure;

namespace KariDownloads.Tests;

[Collection("SiteRequestGate")]
public sealed class JustTheGaysComScraperTests
{
    [Theory]
    [InlineData("https://justthegays.com/video/15307-danny-senpai-and-trent-benz-fuck-outside-102622/", true)]
    [InlineData("https://www.justthegays.com/video/15307-danny-senpai-and-trent-benz-fuck-outside-102622/embed/", true)]
    [InlineData("https://justthegays.com/wp-json/wp/v2/video/15307", true)]
    [InlineData("https://justthegays.com/categories/anal-102617/", false)]
    [InlineData("https://justthegays.tv/video/alphabottomx-gets-double-penetrated-by-gael-riok-pxeg5", false)]
    [InlineData("https://example.com/video/123", false)]
    public void IsSupportedVideoUrl_ValidatesCorrectly(string url, bool expected)
    {
        Assert.Equal(expected, JustTheGaysComScraperExtension.IsSupportedVideoUrl(url));
    }

    [Theory]
    [InlineData("https://justthegays.com/performers/danny-senpai-102617/", true)]
    [InlineData("https://www.justthegays.com/performer/trent-benz-102617/", true)]
    [InlineData("https://justthegays.tv/performer/gael-riok-100", false)]
    [InlineData("https://example.com/performer/123", false)]
    public void IsSupportedPerformerUrl_ValidatesCorrectly(string url, bool expected)
    {
        Assert.Equal(expected, JustTheGaysComScraperExtension.IsSupportedPerformerUrl(url));
    }

    [Fact]
    public async Task ScrapeVideoAsync_ExtractsMetadataFromHtmlFixture()
    {
        const string pageUrl = "https://justthegays.com/video/15307-danny-senpai-and-trent-benz-fuck-outside-102622/";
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
            .MapHtml(pageUrl, comHtml);

        var extension = new JustTheGaysComScraperExtension();
        await extension.InitializeAsync(harness.Services);

        var scraped = await extension.ScrapeVideoAsync(
            new ScraperRequest<VideoScrapeInput>(
                JustTheGaysComScraperExtension.VideoScraperId,
                new VideoScrapeInput { Url = pageUrl },
                new ScraperPermissions(["justthegays.com"])),
            CancellationToken.None);

        Assert.NotNull(scraped);
        Assert.Equal("Danny Senpai and Trent Benz fuck outside", scraped.Title);
        Assert.Equal("15307", scraped.Code);
        Assert.Equal("2023-04-26", scraped.Date);
        Assert.Equal("Hot outdoor bareback scene.", scraped.Details);
        Assert.Equal("https://justthegays.com/wp-content/uploads/2023/04/107167p.jpg", scraped.ImageUrl);
        Assert.Equal("Just The Gays", scraped.StudioName);
        Assert.Equal(["Danny Senpai", "Trent Benz"], scraped.PerformerNames);
        Assert.Equal(["Anal", "Outdoor", "Young/Twink"], scraped.TagNames);
        Assert.Equal([pageUrl], scraped.Urls);
    }

    [Fact]
    public async Task ScrapeVideoAsync_ExtractsMetadataFromWpJsonApiDirectly()
    {
        const string apiUrl = "https://justthegays.com/wp-json/wp/v2/video/98765";
        const string wpJson = """
            {
              "id": 98765,
              "date": "2024-05-12T09:15:00",
              "slug": "98765-marco-polo-fucks-bastian-moreyra",
              "link": "https://justthegays.com/video/98765-marco-polo-fucks-bastian-moreyra/",
              "title": { "rendered": "Marco Polo Fucks Bastian Moreyra &#8211; JustTheGays.com" },
              "content": { "rendered": "<p>Marco Polo and Bastian Moreyra go at it in this amateur clip. Jerk to hot gay porn from Marco Polo, Bastian Moreyra. Thousands of hours of amateur Bareback, Latin videos. Stream the hottest and newest gay porn videos for free at JustTheGays.</p>" }
            }
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(apiUrl, wpJson);

        var extension = new JustTheGaysComScraperExtension();
        await extension.InitializeAsync(harness.Services);

        var scraped = await extension.ScrapeVideoAsync(
            new ScraperRequest<VideoScrapeInput>(
                JustTheGaysComScraperExtension.VideoScraperId,
                new VideoScrapeInput { Url = apiUrl },
                new ScraperPermissions(["justthegays.com"])),
            CancellationToken.None);

        Assert.NotNull(scraped);
        Assert.Equal("Marco Polo Fucks Bastian Moreyra", scraped.Title);
        Assert.Equal("98765", scraped.Code);
        Assert.Equal("2024-05-12", scraped.Date);
        Assert.Equal("Marco Polo and Bastian Moreyra go at it in this amateur clip.", scraped.Details);
        Assert.Equal(["Marco Polo", "Bastian Moreyra"], scraped.PerformerNames);
        Assert.Equal(["Bareback", "Latin"], scraped.TagNames);
        Assert.Equal("Just The Gays", scraped.StudioName);
    }

    [Fact]
    public async Task SearchVideosAsync_ReturnsCandidateVideosFromWpSearchApi()
    {
        const string searchApiUrl = "https://justthegays.com/wp-json/wp/v2/search?subtype=video&per_page=20&search=Trent";
        const string searchJson = """
            [
              {
                "id": 15307,
                "title": "Danny Senpai and Trent Benz fuck outside - JustTheGays.com",
                "url": "https://justthegays.com/video/15307-danny-senpai-and-trent-benz-fuck-outside-102622/",
                "type": "video",
                "subtype": "video"
              }
            ]
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(searchApiUrl, searchJson);

        var extension = new JustTheGaysComScraperExtension();
        await extension.InitializeAsync(harness.Services);

        var results = await extension.SearchVideosAsync(
            new ScraperRequest<string>(
                JustTheGaysComScraperExtension.VideoScraperId,
                "Trent",
                new ScraperPermissions(["justthegays.com"])),
            CancellationToken.None);

        Assert.Single(results);
        var item = results[0];
        Assert.Equal("Danny Senpai and Trent Benz fuck outside", item.Title);
        Assert.Equal("15307", item.Code);
        Assert.Equal("https://justthegays.com/video/15307-danny-senpai-and-trent-benz-fuck-outside-102622/", item.Urls[0]);
    }

    [Fact]
    public async Task ScrapePerformerAsync_ExtractsPerformerDetails()
    {
        const string performerUrl = "https://justthegays.com/performers/danny-senpai-102617/";
        const string sampleHtml = """
            <!doctype html>
            <html>
            <head>
                <meta property="og:title" content="Danny Senpai - JustTheGays.com" />
                <meta property="og:image" content="https://justthegays.com/wp-content/uploads/2023/04/danny-senpai.jpg" />
                <meta property="og:description" content="Danny Senpai porn videos and amateur scenes." />
            </head>
            <body>
                <h1>Danny Senpai</h1>
            </body>
            </html>
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(performerUrl, sampleHtml);

        var extension = new JustTheGaysComScraperExtension();
        await extension.InitializeAsync(harness.Services);

        var scraped = await extension.ScrapePerformerAsync(
            new ScraperRequest<PerformerScrapeInput>(
                JustTheGaysComScraperExtension.PerformerScraperId,
                new PerformerScrapeInput { Url = performerUrl },
                new ScraperPermissions(["justthegays.com"])),
            CancellationToken.None);

        Assert.NotNull(scraped);
        Assert.Equal("Danny Senpai", scraped.Name);
        Assert.Equal("Male", scraped.Gender);
        Assert.Equal("https://justthegays.com/wp-content/uploads/2023/04/danny-senpai.jpg", scraped.ImageUrl);
        Assert.Equal([performerUrl], scraped.Urls);
    }

    [Theory]
    [InlineData("SupremeXAlpha - RAW Pledge Train - JustTheGays.com - Hot Onlyfans and gay porn videos — justthegays.com.mp4", "SupremeXAlpha - RAW Pledge Train")]
    [InlineData("TenInchTopXXX x Jhon Guevara - JustTheGays.com - Hot Onlyfans and gay porn videos — justthegays.com.mp4", "TenInchTopXXX x Jhon Guevara")]
    [InlineData("SupremeXAlpha - RAW Pledge Train - JustTheGays.com", "SupremeXAlpha - RAW Pledge Train")]
    [InlineData("SupremeXAlpha - RAW Pledge Train.mp4", "SupremeXAlpha - RAW Pledge Train")]
    [InlineData("TenInchTopXXX x Jhon Guevara — justthegays.com - xxx", "TenInchTopXXX x Jhon Guevara")]
    public void CleanSearchQuery_StripsTailingJustTheGaysComPhraseAndFollowing(string rawInput, string expectedOutput)
    {
        var cleaned = JustTheGaysComScraperExtension.CleanSearchQuery(rawInput);
        Assert.Equal(expectedOutput, cleaned);
    }

    [Fact]
    public async Task SearchVideosAsync_StripsTailingPhraseAndExecutesSearch()
    {
        const string rawQuery = "SupremeXAlpha - RAW Pledge Train - JustTheGays.com - Hot Onlyfans and gay porn videos — justthegays.com.mp4";
        const string expectedCleanSearch = "SupremeXAlpha - RAW Pledge Train";
        var searchApiUrl = $"https://justthegays.com/wp-json/wp/v2/search?subtype=video&per_page=20&search={Uri.EscapeDataString(expectedCleanSearch)}";
        const string searchJson = """
            [
              {
                "id": 99999,
                "title": "SupremeXAlpha - RAW Pledge Train - JustTheGays.com",
                "url": "https://justthegays.com/video/99999-supremexalpha-raw-pledge-train/",
                "type": "video",
                "subtype": "video"
              }
            ]
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(searchApiUrl, searchJson);

        var extension = new JustTheGaysComScraperExtension();
        await extension.InitializeAsync(harness.Services);

        var results = await extension.SearchVideosAsync(
            new ScraperRequest<string>(
                JustTheGaysComScraperExtension.VideoScraperId,
                rawQuery,
                new ScraperPermissions(["justthegays.com"])),
            CancellationToken.None);

        Assert.Single(results);
        Assert.Equal("SupremeXAlpha - RAW Pledge Train", results[0].Title);
        Assert.Equal("99999", results[0].Code);
        Assert.Equal("https://justthegays.com/video/99999-supremexalpha-raw-pledge-train/", results[0].Urls[0]);
    }

    [Fact]
    public async Task ScrapeVideoAsync_RejectsSiteLogoAndExtractsRealThumbnailFromJsonLd()
    {
        const string pageUrl = "https://justthegays.com/video/230416-angel-elias-drills-nathan-luna-raw/";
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
                        "https://justthegays.com/wp-content/uploads/2026/10/172641w.mp4-300x169.jpg",
                        "https://justthegays.com/wp-content/uploads/2026/10/172641w.mp4.jpg"
                    ]
                }
                </script>
            </head>
            <body>
                <article class="post-230416 video">
                    <h1>Angel Elias drills Nathan Luna raw</h1>
                    <div class="post-content">
                        <p>Watch Angel Elias drills Nathan Luna raw online on GaysBeingGay.</p>
                        <div class="post-tags">
                            <a href="https://justthegays.com/performers/angel-elias-102617/" rel="tag">Angel Elias</a>
                            <a href="https://justthegays.com/performers/nathan-luna-102617/" rel="tag">Nathan Luna</a>
                        </div>
                    </div>
                </article>
            </body>
            </html>
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(pageUrl, htmlWithLogoAndJsonLd);

        var extension = new JustTheGaysComScraperExtension();
        await extension.InitializeAsync(harness.Services);

        var scraped = await extension.ScrapeVideoAsync(
            new ScraperRequest<VideoScrapeInput>(
                JustTheGaysComScraperExtension.VideoScraperId,
                new VideoScrapeInput { Url = pageUrl },
                new ScraperPermissions(["justthegays.com"])),
            CancellationToken.None);

        Assert.NotNull(scraped);
        Assert.Equal("Angel Elias drills Nathan Luna raw", scraped.Title);
        Assert.Equal("https://justthegays.com/wp-content/uploads/2026/10/172641w.mp4.jpg", scraped.ImageUrl);
        Assert.Equal(["Angel Elias", "Nathan Luna"], scraped.PerformerNames);
    }

    [Fact]
    public async Task ScrapeVideoAsync_IgnoresMenuPerformersInFooterAndExtractsOnlyPostTags()
    {
        const string pageUrl = "https://justthegays.com/video/69359-angel-elias-fucks-flynn-fenix-102621/";
        const string htmlWithFooterMenu = """
            <!doctype html>
            <html>
            <head>
                <meta property="og:title" content="Angel Elias fucks Flynn Fenix - JustTheGays.com" />
                <meta property="og:image" content="https://justthegays.com/wp-content/uploads/2026/07/159279p-1.jpg" />
            </head>
            <body>
                <article class="post-69359 video">
                    <h1>Angel Elias fucks Flynn Fenix</h1>
                    <div class="post-content">
                        <p>Angel Elias fucks Flynn Fenix bareback.</p>
                        <div class="post-tags">
                            <a href="https://justthegays.com/performers/angel-elias-102617/" rel="tag">Angel Elias</a>
                            <a href="https://justthegays.com/performers/flynn-fenix-102617/" rel="tag">Flynn Fenix</a>
                        </div>
                    </div>
                </article>
                <div id="footer-sidebar-2">
                    <nav class="menu-performers-container">
                        <ul id="menu-performers" class="menu">
                            <li class="menu-item"><a href="https://justthegays.com/performers/alejandro-pino-hotalex6-092628/"><span class="menu-icon-wrap"><span class="menu-title menu-text">Alejandro Pino (hotalex6)</span></span></a></li>
                            <li class="menu-item"><a href="https://justthegays.com/performers/ashton-summers-ossanjurjo-092628/"><span class="menu-icon-wrap"><span class="menu-title menu-text">Ashton Summers (ossanjurjo)</span></span></a></li>
                            <li class="menu-item"><a href="https://justthegays.com/performers/braden-sherota-092628/"><span class="menu-icon-wrap"><span class="menu-title menu-text">Braden Sherota (flowasthetao)</span></span></a></li>
                            <li class="menu-item"><a href="https://justthegays.com/performers/reno-gold-092628/"><span class="menu-icon-wrap"><span class="menu-title menu-text">Reno Gold</span></span></a></li>
                            <li class="menu-item"><a href="https://justthegays.com/performers/sean-ford-092628/"><span class="menu-icon-wrap"><span class="menu-title menu-text">Sean Ford (theonlyseanford)</span></span></a></li>
                        </ul>
                    </nav>
                </div>
            </body>
            </html>
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(pageUrl, htmlWithFooterMenu);

        var extension = new JustTheGaysComScraperExtension();
        await extension.InitializeAsync(harness.Services);

        var scraped = await extension.ScrapeVideoAsync(
            new ScraperRequest<VideoScrapeInput>(
                JustTheGaysComScraperExtension.VideoScraperId,
                new VideoScrapeInput { Url = pageUrl },
                new ScraperPermissions(["justthegays.com"])),
            CancellationToken.None);

        Assert.NotNull(scraped);
        Assert.Equal(["Angel Elias", "Flynn Fenix"], scraped.PerformerNames);
        Assert.DoesNotContain("Alejandro Pino", scraped.PerformerNames);
        Assert.DoesNotContain("Ashton Summers", scraped.PerformerNames);
        Assert.DoesNotContain("Braden Sherota", scraped.PerformerNames);
        Assert.DoesNotContain("Reno Gold", scraped.PerformerNames);
        Assert.DoesNotContain("Sean Ford", scraped.PerformerNames);
    }

    [Fact]
    public async Task ScrapeVideoAsync_WhenRequestedUrlRedirectsTo404_RecoversRelocatedVideoViaSearch()
    {
        const string oldUrl = "https://justthegays.com/video/16422-peachyyboy-dominates-romeo-twink-with-a-dildo-he-cum-on-his-ass-22-052623/";
        const string newUrl = "https://justthegays.com/video/38038-peachyyboy-dominates-romeo-twink-with-a-dildo-before-he-cum-on-his-ass-102622/";
        const string searchApiUrl = "https://justthegays.com/wp-json/wp/v2/search?subtype=video&per_page=20&search=Peachyyboy%20dominates%20Romeo%20Twink%20with%20a%20dildo%20before%20he%20cum%20on%20his%20ass";

        const string page404Html = """
            <!doctype html>
            <html>
            <head>
                <title>JustTheGays - Jerk to the hottest and best gay porn</title>
                <link rel="canonical" href="https://justthegays.com/page-404/" />
            </head>
            <body>
                <h1>Page Not Found</h1>
                <p>The video you're looking for has moved. Try searching for it or check out the popular content below.</p>
            </body>
            </html>
            """;

        const string searchResultsJson = """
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

        const string newVideoHtml = """
            <!doctype html>
            <html>
            <head>
                <title>Peachyyboy dominates Romeo Twink with a dildo before he cum on his ass - JustTheGays.com</title>
                <link rel="canonical" href="https://justthegays.com/video/38038-peachyyboy-dominates-romeo-twink-with-a-dildo-before-he-cum-on-his-ass-102622/" />
                <meta property="og:image" content="https://justthegays.com/wp-content/uploads/2023/09/102305p.jpg" />
                <script type="application/ld+json">
                {
                  "@context": "https://schema.org/",
                  "@type": "VideoObject",
                  "name": "Peachyyboy dominates Romeo Twink with a dildo before he cum on his ass",
                  "thumbnailUrl": "https://justthegays.com/wp-content/uploads/2023/09/102305p.jpg"
                }
                </script>
            </head>
            <body>
                <article class="post-38038 video">
                    <h1>Peachyyboy dominates Romeo Twink with a dildo before he cum on his ass</h1>
                    <time datetime="2023-09-07 06:20:00">2023-09-07</time>
                    <div class="post-categories">
                        <a href="https://justthegays.com/categories/jerk-off-102617/" rel="tag">Jerk Off</a>
                        <a href="https://justthegays.com/categories/toys-102617/" rel="tag">Toys</a>
                        <a href="https://justthegays.com/categories/young-twink-102617/" rel="tag">Young/Twink</a>
                    </div>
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
            .MapHtml(searchApiUrl, searchResultsJson)
            .MapHtml(newUrl, newVideoHtml);

        var extension = new JustTheGaysComScraperExtension();
        await extension.InitializeAsync(harness.Services);

        var scraped = await extension.ScrapeVideoAsync(
            new ScraperRequest<VideoScrapeInput>(
                JustTheGaysComScraperExtension.VideoScraperId,
                new VideoScrapeInput
                {
                    Url = oldUrl,
                    Title = "Peachyyboy dominates Romeo Twink with a dildo before he cum on his ass"
                },
                new ScraperPermissions(["justthegays.com"])),
            CancellationToken.None);

        Assert.NotNull(scraped);
        Assert.Equal("Peachyyboy dominates Romeo Twink with a dildo before he cum on his ass", scraped.Title);
        Assert.Equal("38038", scraped.Code);
        Assert.Equal("2023-09-07", scraped.Date);
        Assert.Equal(["PeachyyBoy", "Romeo Twink"], scraped.PerformerNames);
        Assert.Equal(["Jerk Off", "Toys", "Young/Twink"], scraped.TagNames);
        Assert.Equal("https://justthegays.com/wp-content/uploads/2023/09/102305p.jpg", scraped.ImageUrl);
        Assert.Equal([newUrl], scraped.Urls);
    }

    [Fact]
    public async Task ScrapeVideoAsync_WhenRequestedUrlRedirectsTo404AndNotFound_ReturnsNullInsteadOf404Data()
    {
        const string nonExistentUrl = "https://justthegays.com/video/999999-deleted-video-no-longer-available/";
        const string page404Html = """
            <!doctype html>
            <html>
            <head>
                <title>JustTheGays - Jerk to the hottest and best gay porn</title>
                <link rel="canonical" href="https://justthegays.com/page-404/" />
            </head>
            <body>
                <h1>Page Not Found</h1>
                <p>The video you're looking for has moved.</p>
            </body>
            </html>
            """;

        var searchApiUrl = $"https://justthegays.com/wp-json/wp/v2/search?subtype=video&per_page=20&search={Uri.EscapeDataString("deleted video no longer available")}";

        using var harness = new FakeDownloaderHost()
            .MapHtml(nonExistentUrl, page404Html)
            .MapHtml(searchApiUrl, "[]");

        var extension = new JustTheGaysComScraperExtension();
        await extension.InitializeAsync(harness.Services);

        var scraped = await extension.ScrapeVideoAsync(
            new ScraperRequest<VideoScrapeInput>(
                JustTheGaysComScraperExtension.VideoScraperId,
                new VideoScrapeInput { Url = nonExistentUrl },
                new ScraperPermissions(["justthegays.com"])),
            CancellationToken.None);

        Assert.Null(scraped);
    }
}
