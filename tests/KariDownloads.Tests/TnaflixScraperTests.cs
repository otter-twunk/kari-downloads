using Cove.Core.DTOs;
using Cove.Plugins;
using KariDownloads.Tests.Infrastructure;
using TnaflixScraper;

namespace KariDownloads.Tests;

public sealed class TnaflixScraperTests
{
    private const string SampleVideoUrl = "https://www.tnaflix.com/gay-porn/Sample-Gay-Scene/video5559312";
    private const string SampleSearchUrl = "https://www.tnaflix.com/search?what=gay";

    private const string SampleVideoHtml = """
        <!DOCTYPE html>
        <html>
        <head>
            <title>Sample Gay Scene - Tnaflix.com</title>
            <script type="application/ld+json">
            {"@context":"https://schema.org","@type":"VideoObject","name":"Sample Gay Scene","description":"Detailed scene description.","uploadDate":"2021-03-22T14:00:02+00:00","thumbnailUrl":"https://cdnl.tnaflix.com/thumb/5559312/5.jpg"}
            </script>
        </head>
        <body>
            <a class="badge badge-video badge-video-info badge-verified" href="https://www.tnaflix.com/profile/ToxicRody">ToxicRody</a>
            <a href="https://www.tnaflix.com/gay-porn" class="badge badge-video">Gay / Bi-Male Sex</a>
        </body>
        </html>
        """;

    private const string SampleSearchHtml = """
        <!DOCTYPE html>
        <html>
        <body>
            <div data-vid="5559312">
                <a class="thumb video-thumb" href="https://www.tnaflix.com/gay-porn/Sample-Gay-Scene/video5559312">
                    <img src="https://img.tnaflix.com/5559312/thumbs/10.jpg" alt="Sample Gay Scene" />
                </a>
            </div>
        </body>
        </html>
        """;

    [Fact]
    public async Task ScrapeVideoAsync_ExtractsJsonLdUploaderAndTags()
    {
        using var host = new FakeDownloaderHost()
            .MapHtml(SampleVideoUrl, SampleVideoHtml);

        var extension = new TnaflixScraperExtension();
        await extension.InitializeAsync(host.Services);

        Assert.True(extension.IsSupportedUrl(SampleVideoUrl));
        Assert.False(extension.IsSupportedUrl("https://example.com/video5559312"));

        var scraped = await extension.ScrapeVideoAsync(
            new ScraperRequest<VideoScrapeInput>(
                TnaflixScraperExtension.PrimaryScraperId,
                new VideoScrapeInput { Url = SampleVideoUrl },
                new ScraperPermissions(["tnaflix.com"])));
        Assert.NotNull(scraped);
        Assert.Equal("Sample Gay Scene", scraped!.Title);
        Assert.Equal("5559312", scraped.Code);
        Assert.Equal("2021-03-22", scraped.Date);
        Assert.Equal("ToxicRody", scraped.StudioName);
        Assert.Contains("Gay / Bi-Male Sex", scraped.TagNames!);
    }

    [Fact]
    public async Task SearchVideosAsync_ParsesSearchResultCards()
    {
        using var host = new FakeDownloaderHost()
            .MapHtml(SampleSearchUrl, SampleSearchHtml);

        var extension = new TnaflixScraperExtension();
        await extension.InitializeAsync(host.Services);

        var results = await extension.SearchVideosAsync(
            new ScraperRequest<string>(
                TnaflixScraperExtension.PrimaryScraperId,
                "gay",
                new ScraperPermissions(["tnaflix.com"])));
        Assert.Single(results);
        Assert.Equal("Sample Gay Scene", results[0].Title);
        Assert.Equal("5559312", results[0].Code);
        Assert.Equal("https://img.tnaflix.com/5559312/thumbs/10.jpg", results[0].ImageUrl);
        Assert.Contains(SampleVideoUrl, results[0].Urls!);
    }
}
