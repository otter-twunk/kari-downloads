using Cove.Core.DTOs;
using Cove.Plugins;
using GaysBeingGayScraper;
using KariDownloads.Tests.Infrastructure;

namespace KariDownloads.Tests;

[Collection("SiteRequestGate")]
public sealed class GaysBeingGayScraperTests
{
    [Theory]
    [InlineData("https://gaysbeinggay.com/video/366427-ashton-summers-fucks-bunker-i-spy-a-fitness-guy/", true)]
    [InlineData("https://www.gaysbeinggay.com/video/366427-ashton-summers-fucks-bunker-i-spy-a-fitness-guy/embed/", true)]
    [InlineData("https://gaysbeinggay.com/wp-json/wp/v2/video/366427", true)]
    [InlineData("https://gaysbeinggay.com/categories/anal/", false)]
    [InlineData("https://justthegays.com/video/15307-danny-senpai-and-trent-benz-fuck-outside/", false)]
    [InlineData("https://example.com/video/123", false)]
    public void IsSupportedVideoUrl_ValidatesCorrectly(string url, bool expected)
    {
        Assert.Equal(expected, GaysBeingGayScraperExtension.IsSupportedVideoUrl(url));
    }

    [Theory]
    [InlineData("https://gaysbeinggay.com/performers/ashton-summers/", true)]
    [InlineData("https://www.gaysbeinggay.com/performer/rhyheim-shabazz/", true)]
    [InlineData("https://justthegays.com/performers/ashton-summers/", false)]
    [InlineData("https://example.com/performers/123", false)]
    public void IsSupportedPerformerUrl_ValidatesCorrectly(string url, bool expected)
    {
        Assert.Equal(expected, GaysBeingGayScraperExtension.IsSupportedPerformerUrl(url));
    }

    [Fact]
    public async Task ScrapeVideoAsync_ExtractsMetadataFromHtmlFixture()
    {
        const string pageUrl = "https://gaysbeinggay.com/video/228411-gael-riok-a-flip-fuck-with-rhyheim-shabazz-11262/";
        const string html = """
            <!doctype html>
            <html lang="en-US">
            <head>
                <meta property="og:title" content="Gael Riok – a flip fuck with Rhyheim Shabazz - GaysBeingGay.com | GaysBeingGay" />
                <meta property="og:image" content="https://gaysbeinggay.com/wp-content/uploads/2026/09/172131p.jpg" />
                <meta property="og:description" content="Jerk to the hottest and best gay porn and sex videos from Onlyfans, JustForFans, GayforFans, JustTheGays, and Myvidster for free with thousands of twinks" />
                <link rel="alternate" type="application/json" href="https://gaysbeinggay.com/wp-json/wp/v2/video/228411" />
            </head>
            <body>
                <article id="post-228411" class="post-228411 video type-video">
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
                        <p>Gael Riok &#8211; a flip fuck with Rhyheim Shabazz &#8211; GaysBeingGay | GaysBeinggay.com &#8211; Thousands of hours of amateur videos. Stream the hottest and newest gay sex and porn videos for free.</p>
                    </div>
                </article>
            </body>
            </html>
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(pageUrl, html);

        var extension = new GaysBeingGayScraperExtension();
        await extension.InitializeAsync(harness.Services);

        var scraped = await extension.ScrapeVideoAsync(
            new ScraperRequest<VideoScrapeInput>(
                GaysBeingGayScraperExtension.VideoScraperId,
                new VideoScrapeInput { Url = pageUrl },
                new ScraperPermissions(["gaysbeinggay.com"])),
            CancellationToken.None);

        Assert.NotNull(scraped);
        Assert.Equal("Gael Riok – a flip fuck with Rhyheim Shabazz", scraped.Title);
        Assert.Equal("228411", scraped.Code);
        Assert.Equal("2026-09-20", scraped.Date);
        Assert.Null(scraped.Details);
        Assert.Equal("https://gaysbeinggay.com/wp-content/uploads/2026/09/172131p.jpg", scraped.ImageUrl);
        Assert.Equal("GaysBeingGay", scraped.StudioName);
        Assert.Equal(["Gael Riok", "Rhyheim Shabazz"], scraped.PerformerNames);
        Assert.Equal(["Anal", "Black"], scraped.TagNames);
        Assert.Equal([pageUrl], scraped.Urls);
    }

    [Fact]
    public async Task ScrapeVideoAsync_ExtractsMetadataFromWpJsonApiDirectly()
    {
        const string apiUrl = "https://gaysbeinggay.com/wp-json/wp/v2/video/366436";
        const string wpJson = """
            {
              "id": 366436,
              "date": "2026-12-30T03:46:24",
              "slug": "366436-beau-mance-gets-double-stuffed",
              "link": "https://gaysbeinggay.com/video/366436-beau-mance-gets-double-stuffed/",
              "title": { "rendered": "Beau Mance Gets Double Stuffed - GaysBeingGay.com" },
              "content": { "rendered": "<p>Beau Mance, Bruce Garcia and Ricky Bobby threesome scene. Endless hours of gay xxx videos.</p>" },
              "class_list": [
                "post-366436",
                "categories-bareback",
                "categories-double-penetration",
                "video_tag-beau-mance",
                "video_tag-featured"
              ]
            }
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(apiUrl, wpJson);

        var extension = new GaysBeingGayScraperExtension();
        await extension.InitializeAsync(harness.Services);

        var scraped = await extension.ScrapeVideoAsync(
            new ScraperRequest<VideoScrapeInput>(
                GaysBeingGayScraperExtension.VideoScraperId,
                new VideoScrapeInput { Url = apiUrl },
                new ScraperPermissions(["gaysbeinggay.com"])),
            CancellationToken.None);

        Assert.NotNull(scraped);
        Assert.Equal("Beau Mance Gets Double Stuffed", scraped.Title);
        Assert.Equal("366436", scraped.Code);
        Assert.Equal("2026-12-30", scraped.Date);
        Assert.Equal("Beau Mance, Bruce Garcia and Ricky Bobby threesome scene.", scraped.Details);
        Assert.Equal(["Beau Mance"], scraped.PerformerNames);
        Assert.Equal(["Bareback", "Double Penetration"], scraped.TagNames);
        Assert.Equal("GaysBeingGay", scraped.StudioName);
    }

    [Fact]
    public async Task SearchVideosAsync_ReturnsCandidatesFromWpSearchApi()
    {
        const string searchApiUrl = "https://gaysbeinggay.com/wp-json/wp/v2/search?subtype=video&per_page=20&search=Ashton%20Summers";
        const string searchJson = """
            [
              {
                "id": 366427,
                "title": "Ashton Summers fucks Bunker &#8211; I Spy a Fitness Guy",
                "url": "https://gaysbeinggay.com/video/366427-ashton-summers-fucks-bunker-i-spy-a-fitness-guy/",
                "type": "post",
                "subtype": "video"
              }
            ]
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(searchApiUrl, searchJson);

        var extension = new GaysBeingGayScraperExtension();
        await extension.InitializeAsync(harness.Services);

        var results = await extension.SearchVideosAsync(
            new ScraperRequest<string>(
                GaysBeingGayScraperExtension.VideoScraperId,
                "Ashton Summers - GaysBeingGay.com | GaysBeingGay.mp4",
                new ScraperPermissions(["gaysbeinggay.com"])),
            CancellationToken.None);

        Assert.Single(results);
        var item = results[0];
        Assert.Equal("Ashton Summers fucks Bunker – I Spy a Fitness Guy", item.Title);
        Assert.Equal("366427", item.Code);
        Assert.Equal("GaysBeingGay", item.StudioName);
        Assert.Equal("https://gaysbeinggay.com/video/366427-ashton-summers-fucks-bunker-i-spy-a-fitness-guy/", item.Urls[0]);
    }

    [Fact]
    public async Task SearchVideosAsync_FallsBackToStreamTubeHtmlSearchCards()
    {
        const string searchHtmlUrl = "https://gaysbeinggay.com/?s=Ashton%20Summers";
        const string searchHtml = """
            <!doctype html>
            <html>
            <body>
                <article class="post-366427 video type-video" data-layout="grid">
                    <div class="post-main">
                        <a class="post-permalink" title="Ashton Summers fucks Bunker &#8211; I Spy a Fitness Guy" href="https://gaysbeinggay.com/video/366427-ashton-summers-fucks-bunker-i-spy-a-fitness-guy/">
                            <div class="post-thumbnail">
                                <img src="https://gaysbeinggay.com/wp-content/uploads/2026/12/178417p.jpg" class="wp-post-image" />
                            </div>
                        </a>
                    </div>
                    <div class="post-bottom">
                        <h2 class="post-meta__title post-title"><a title="Ashton Summers fucks Bunker &#8211; I Spy a Fitness Guy" href="https://gaysbeinggay.com/video/366427-ashton-summers-fucks-bunker-i-spy-a-fitness-guy/">Ashton Summers fucks Bunker &#8211; I Spy a Fitness Guy</a></h2>
                        <div class="post-meta__date">
                            <time datetime="2026-12-29 08:43:18" class="date">December 29, 2026</time>
                        </div>
                    </div>
                </article>
            </body>
            </html>
            """;

        // Do not map the WP search API URL so it 404s and triggers the HTML fallback.
        using var harness = new FakeDownloaderHost()
            .MapHtml(searchHtmlUrl, searchHtml);

        var extension = new GaysBeingGayScraperExtension();
        await extension.InitializeAsync(harness.Services);

        var results = await extension.SearchVideosAsync(
            new ScraperRequest<string>(
                GaysBeingGayScraperExtension.VideoScraperId,
                "Ashton Summers",
                new ScraperPermissions(["gaysbeinggay.com"])),
            CancellationToken.None);

        Assert.Single(results);
        var item = results[0];
        Assert.Equal("Ashton Summers fucks Bunker – I Spy a Fitness Guy", item.Title);
        Assert.Equal("366427", item.Code);
        Assert.Equal("2026-12-29", item.Date);
        Assert.Equal("https://gaysbeinggay.com/wp-content/uploads/2026/12/178417p.jpg", item.ImageUrl);
        Assert.Equal("https://gaysbeinggay.com/video/366427-ashton-summers-fucks-bunker-i-spy-a-fitness-guy/", item.Urls[0]);
    }

    [Fact]
    public async Task ScrapePerformerAsync_ExtractsPerformerAndFiltersBoilerplate()
    {
        const string performerUrl = "https://gaysbeinggay.com/performers/ashton-summers/";
        const string sampleHtml = """
            <!doctype html>
            <html>
            <head>
                <title>Ashton Summers Archives - GaysBeingGay.com | GaysBeingGay</title>
                <meta property="og:title" content="Ashton Summers Archives - GaysBeingGay.com | GaysBeingGay" />
                <meta property="og:image" content="https://gaysbeinggay.com/wp-content/uploads/2026/10/squarelogo.jpg" />
                <meta property="og:description" content="- Jerk to the best and hottest Onlyfans, JustForFans, GayforFans, and Myvidster gay porn videos for free." />
            </head>
            <body>
                <h1 class="page-title widget-title h5">Ashton Summers</h1>
            </body>
            </html>
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(performerUrl, sampleHtml);

        var extension = new GaysBeingGayScraperExtension();
        await extension.InitializeAsync(harness.Services);

        var scraped = await extension.ScrapePerformerAsync(
            new ScraperRequest<PerformerScrapeInput>(
                GaysBeingGayScraperExtension.PerformerScraperId,
                new PerformerScrapeInput { Url = performerUrl },
                new ScraperPermissions(["gaysbeinggay.com"])),
            CancellationToken.None);

        Assert.NotNull(scraped);
        Assert.Equal("Ashton Summers", scraped.Name);
        Assert.Equal("Male", scraped.Gender);
        Assert.Null(scraped.ImageUrl);
        Assert.Null(scraped.Details);
        Assert.Equal([performerUrl], scraped.Urls);
    }

    [Theory]
    [InlineData("Rhyheim in Prague Ep 4 - GaysBeingGay.com | GaysBeingGay.mp4", "Rhyheim in Prague Ep 4")]
    [InlineData("Ashton Summers fucks Bunker - GaysBeingGay.com", "Ashton Summers fucks Bunker")]
    [InlineData("Ashton Summers fucks Bunker | GaysBeingGay", "Ashton Summers fucks Bunker")]
    [InlineData("Ashton Summers fucks Bunker.mp4", "Ashton Summers fucks Bunker")]
    public void CleanSearchQuery_StripsGaysBeingGaySuffixesAndExtensions(string rawInput, string expectedOutput)
    {
        Assert.Equal(expectedOutput, GaysBeingGayScraperExtension.CleanSearchQuery(rawInput));
    }

    [Fact]
    public async Task ScrapeVideoAsync_RespectsHostPermissions()
    {
        const string pageUrl = "https://gaysbeinggay.com/video/366427-ashton-summers-fucks-bunker/";

        using var harness = new FakeDownloaderHost();
        var extension = new GaysBeingGayScraperExtension();
        await extension.InitializeAsync(harness.Services);

        var scraped = await extension.ScrapeVideoAsync(
            new ScraperRequest<VideoScrapeInput>(
                GaysBeingGayScraperExtension.VideoScraperId,
                new VideoScrapeInput { Url = pageUrl },
                new ScraperPermissions(["example.com"])),
            CancellationToken.None);

        Assert.Null(scraped);
    }
}
