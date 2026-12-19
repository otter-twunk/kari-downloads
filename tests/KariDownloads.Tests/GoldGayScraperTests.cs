using Cove.Core.DTOs;
using Cove.Plugins;
using GoldGayScraper;
using KariDownloads.Tests.Infrastructure;

namespace KariDownloads.Tests;

public sealed class GoldGayScraperTests
{
    [Fact]
    public void IsSupportedUrl_MatchesGalleryUrls()
    {
        var extension = new GoldGayScraperExtension();

        Assert.True(extension.IsSupportedUrl("https://gold-gay.com/gal_id=2848026"));
        Assert.True(extension.IsSupportedUrl("https://www.gold-gay.com/gal_id=897779/"));
        Assert.False(extension.IsSupportedUrl("https://www.gold-gay.com/"));
        Assert.False(extension.IsSupportedUrl("https://www.gold-gay.com/s.php?query=muscle"));
        Assert.False(extension.IsSupportedUrl("https://example.com/gal_id=2848026"));
    }

    [Fact]
    public async Task ScrapeVideoAsync_ExtractsChannelDateTagsAndPosterFromFixture()
    {
        const string pageUrl = "https://www.gold-gay.com/gal_id=2848026";
        const string sampleHtml = """
            <!DOCTYPE html>
            <html lang="en">
            <head>
                <title>Summer Beach Feature - Gold GayTube</title>
                <meta name="description" content="Watch Summer Beach Feature video - www.gold-gay.com">
                <meta name="keywords" content="summer, beach, outdoors">
            </head>
            <body>
            <header>
                <div class="logo"><h1>Free gay porn videos</h1></div>
            </header>
            <main>
                <h1>Summer Beach Feature</h1>
                <template id="galleryTags-data-template">
                    [{&quot;tagId&quot;:76,&quot;title&quot;:&quot;summer&quot;,&quot;href&quot;:&quot;\/s.php?query=summer&quot;},{&quot;tagId&quot;:913,&quot;title&quot;:&quot;beach&quot;,&quot;href&quot;:&quot;\/s.php?query=beach&quot;}]
                </template>
                <template id="galleryChannel-data-template">
                    {&quot;channelId&quot;:768,&quot;title&quot;:&quot;Studio Alpha&quot;,&quot;href&quot;:&quot;\/channels\/studio-alpha\/&quot;,&quot;videos&quot;:2619}
                </template>
                <video id="video" poster="https://icdn05.gold-gay.com/82281/4114036_17_2x.jpg" data-gallery-id="2848026"></video>
                <div class="b-video-details">
                    <div>Channel: <a href="/channels/studio-alpha/" target="_self">Studio Alpha</a></div>
                    <div class="date-added">Added: <span>2026-08-01</span></div>
                    <div>Tags:
                        <a href="/s.php?query=summer" title="summer">summer</a>
                        <a href="/s.php?query=beach" title="beach">beach</a>
                    </div>
                    <div class="clearfix"></div>
                </div>
            </main>
            </body>
            </html>
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(pageUrl, sampleHtml);

        var extension = new GoldGayScraperExtension();
        await extension.InitializeAsync(harness.Services);

        var scraped = await extension.ScrapeVideoAsync(
            new ScraperRequest<VideoScrapeInput>(
                GoldGayScraperExtension.PrimaryScraperId,
                new VideoScrapeInput { Url = "https://gold-gay.com/gal_id=2848026" },
                new ScraperPermissions(["gold-gay.com", "*.gold-gay.com"])),
            CancellationToken.None);

        Assert.NotNull(scraped);
        Assert.Equal("Summer Beach Feature", scraped.Title);
        Assert.Equal("2848026", scraped.Code);
        Assert.Equal("2026-08-01", scraped.Date);
        Assert.Equal("Studio Alpha", scraped.StudioName);
        Assert.Equal("https://icdn05.gold-gay.com/82281/4114036_17_2x.jpg", scraped.ImageUrl);
        Assert.Contains("summer", scraped.TagNames);
        Assert.Contains("beach", scraped.TagNames);
        Assert.Contains(pageUrl, scraped.Urls);
    }

    [Fact]
    public async Task SearchVideosAsync_ParsesSearchCardsAndSkipsSkeletonPlaceholders()
    {
        const string searchUrl = "https://www.gold-gay.com/s.php?query=fitness";
        const string searchHtml = """
            <!DOCTYPE html>
            <html lang="en">
            <body>
            <main>
                <h1>Fitness</h1>
                <div id="galleries" class="thumb-list">
                    <article class="thumb-item js-thumb">
                        <a class="js-gallery-stats" href="/gal_id=897779" title="Classic Fitness Session" target="_blank">
                            <img loading="lazy" data-src="https://icdn05.gold-gay.com/57474/2873657_5.jpg" alt="Classic Fitness Session">
                            <h3 class="thumb-item__title">Classic Fitness Session</h3>
                            <div class="thumb-item__details">
                                <div><span>Duration:</span> <span>23:35</span></div>
                                <div><span>Added:</span> <span>2019-06-08</span></div>
                            </div>
                        </a>
                    </article>
                    <article class="thumb-item js-thumb">
                        <a class="js-gallery-stats" href="/gal_id=2853339" title="Morning Gym Workout" target="_blank">
                            <img loading="lazy" data-src="https://icdn05.gold-gay.com/83390/4169483_1.jpg" alt="Morning Gym Workout">
                            <h3 class="thumb-item__title">Morning Gym Workout</h3>
                            <div class="thumb-item__details">
                                <div><span>Duration:</span> <span>11:40</span></div>
                                <div><span>Added:</span> <span>2026-12-01</span></div>
                            </div>
                        </a>
                    </article>
                    <article class="thumb-item js-thumb placeholder js-nt-skeleton">
                        <a href="" title="" target="_blank" rel="nofollow noindex">
                            <img loading="lazy" data-src=" " alt=" ">
                            <h3 class="thumb-item__title"></h3>
                        </a>
                    </article>
                </div>
            </main>
            </body>
            </html>
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(searchUrl, searchHtml);

        var extension = new GoldGayScraperExtension();
        await extension.InitializeAsync(harness.Services);

        var results = await extension.SearchVideosAsync(
            new ScraperRequest<string>(
                GoldGayScraperExtension.PrimaryScraperId,
                "fitness",
                new ScraperPermissions(["gold-gay.com", "*.gold-gay.com"])),
            CancellationToken.None);

        Assert.Equal(2, results.Count);

        Assert.Equal("Classic Fitness Session", results[0].Title);
        Assert.Equal("897779", results[0].Code);
        Assert.Equal("2019-06-08", results[0].Date);
        Assert.Equal("https://icdn05.gold-gay.com/57474/2873657_5.jpg", results[0].ImageUrl);
        Assert.Equal(GoldGayScraperExtension.DefaultStudioName, results[0].StudioName);
        Assert.Contains("https://www.gold-gay.com/gal_id=897779", results[0].Urls);

        Assert.Equal("Morning Gym Workout", results[1].Title);
        Assert.Equal("2853339", results[1].Code);
        Assert.Equal("2026-12-01", results[1].Date);
        Assert.Contains("https://www.gold-gay.com/gal_id=2853339", results[1].Urls);
    }

    [Fact]
    public async Task ScrapeVideoAsync_FallsBackToByNameSearch_AndScansAllCandidateUrls()
    {
        const string searchUrl = "https://www.gold-gay.com/s.php?query=Volleyball%20lad";
        const string pageUrl = "https://www.gold-gay.com/gal_id=2853740";
        const string searchHtml = """
            <article class="thumb-item js-thumb">
                <a href="/gal_id=2853740" title="Volleyball lad">
                    <img data-src="https://icdn05.gold-gay.com/thumb.jpg">
                    <h3 class="thumb-item__title">Volleyball lad</h3>
                </a>
            </article>
            """;
        const string pageHtml = """
            <!DOCTYPE html>
            <html>
            <head>
                <title>Volleyball lad - Gold GayTube</title>
                <meta name="description" content="Watch Volleyball lad video - www.gold-gay.com">
            </head>
            <body>
                <header><div class="logo"><h1>Free gay porn videos</h1></div></header>
                <main>
                    <h1>Volleyball lad</h1>
                    <video poster="https://icdn05.gold-gay.com/thumb.jpg"></video>
                    <div class="b-video-details">
                        <div class="date-added">Added: <span>2026-12-18</span></div>
                        <div>Tags: <a href="/s.php?query=volleyball">volleyball</a></div>
                        <div class="clearfix"></div>
                    </div>
                </main>
            </body>
            </html>
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(searchUrl, searchHtml)
            .MapHtml(pageUrl, pageHtml);

        var extension = new GoldGayScraperExtension();
        await extension.InitializeAsync(harness.Services);

        // ByName fallback (no URL provided)
        var byName = await extension.ScrapeVideoAsync(
            new ScraperRequest<VideoScrapeInput>(
                GoldGayScraperExtension.PrimaryScraperId,
                new VideoScrapeInput { Title = "Volleyball lad" },
                new ScraperPermissions(["gold-gay.com", "*.gold-gay.com"])),
            CancellationToken.None);

        Assert.NotNull(byName);
        Assert.Equal("Volleyball lad", byName.Title);
        Assert.Equal("2853740", byName.Code);
        Assert.Equal("2026-12-18", byName.Date);

        // Multi-URL list where gold-gay.com is the second entry
        var bySecondUrl = await extension.ScrapeVideoAsync(
            new ScraperRequest<VideoScrapeInput>(
                GoldGayScraperExtension.PrimaryScraperId,
                new VideoScrapeInput { Urls = ["https://example.com/other", "https://m.gold-gay.com/gal_id=2853740"] },
                new ScraperPermissions(["gold-gay.com", "*.gold-gay.com"])),
            CancellationToken.None);

        Assert.NotNull(bySecondUrl);
        Assert.Equal("Volleyball lad", bySecondUrl.Title);
        Assert.Equal("2853740", bySecondUrl.Code);
    }
}
