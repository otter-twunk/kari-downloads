using Cove.Core.DTOs;
using Cove.Plugins;
using GayforfansScraper;
using KariDownloads.Tests.Infrastructure;

namespace KariDownloads.Tests;

public sealed class GayforfansScraperTests
{
    private const string SampleVideoUrl = "https://gayforfans.com/video/troy-and-jordan-sample";
    private const string SampleSearchUrl = "https://gayforfans.com/search?q=jordan";

    private const string SampleVideoHtml = """
        <!DOCTYPE html>
        <html>
        <head>
            <title>Troy and Jordan Sample | GayForFans</title>
            <script type="application/ld+json">
            {"@context":"https://schema.org","@type":"VideoObject","name":"Troy and Jordan Sample","description":"Watch Troy and Jordan Sample on GayForFans.","thumbnailUrl":"https://cdn.gff.network/thumb.jpg","uploadDate":"2026-12-18T03:00:03+00:00"}
            </script>
        </head>
        <body>
            <div data-gff-player data-public-id="AoiQTB659iB"></div>
            <a href="https://gayforfans.com/category/muscle-baiif">Muscle</a>
            <a href="https://gayforfans.com/category/oral-sm3mv">Oral</a>
        </body>
        </html>
        """;

    private const string SampleSearchHtml = """
        <!DOCTYPE html>
        <html>
        <body>
            <div class="card">
                <a href="https://gayforfans.com/video/troy-and-jordan-sample">
                    <img src="https://cdn.gff.network/thumb.jpg" alt="Troy and Jordan Sample" />
                </a>
                <a href="https://gayforfans.com/video/troy-and-jordan-sample">Troy and Jordan Sample</a>
            </div>
        </body>
        </html>
        """;

    [Fact]
    public async Task ScrapeVideoAsync_ExtractsJsonLdAndCategories()
    {
        using var host = new FakeDownloaderHost()
            .MapHtml(SampleVideoUrl, SampleVideoHtml);

        var extension = new GayforfansScraperExtension();
        await extension.InitializeAsync(host.Services);

        Assert.True(extension.IsSupportedUrl(SampleVideoUrl));
        Assert.False(extension.IsSupportedUrl("https://example.com/video/foo"));

        var scraped = await extension.ScrapeVideoAsync(
            new ScraperRequest<VideoScrapeInput>(
                GayforfansScraperExtension.PrimaryScraperId,
                new VideoScrapeInput { Url = SampleVideoUrl },
                new ScraperPermissions(["gayforfans.com"])));
        Assert.NotNull(scraped);
        Assert.Equal("Troy and Jordan Sample", scraped!.Title);
        Assert.Equal("AoiQTB659iB", scraped.Code);
        Assert.Equal("2026-12-18", scraped.Date);
        Assert.Equal("GayForFans", scraped.StudioName);
        Assert.Contains("Muscle", scraped.TagNames!);
        Assert.Contains("Oral", scraped.TagNames!);
    }

    [Fact]
    public async Task SearchVideosAsync_ParsesSearchResultCards()
    {
        using var host = new FakeDownloaderHost()
            .MapHtml(SampleSearchUrl, SampleSearchHtml);

        var extension = new GayforfansScraperExtension();
        await extension.InitializeAsync(host.Services);

        var results = await extension.SearchVideosAsync(
            new ScraperRequest<string>(
                GayforfansScraperExtension.PrimaryScraperId,
                "jordan",
                new ScraperPermissions(["gayforfans.com"])));
        Assert.Single(results);
        Assert.Equal("Troy and Jordan Sample", results[0].Title);
        Assert.Equal("https://cdn.gff.network/thumb.jpg", results[0].ImageUrl);
        Assert.Contains(SampleVideoUrl, results[0].Urls!);
    }
}
