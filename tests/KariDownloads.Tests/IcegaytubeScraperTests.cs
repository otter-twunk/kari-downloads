using Cove.Core.DTOs;
using Cove.Plugins;
using IcegaytubeScraper;
using KariDownloads.Tests.Infrastructure;

namespace KariDownloads.Tests;

public sealed class IcegaytubeScraperTests
{
    private const string SampleMovieUrl = "https://www.icegaytube.tv/movies/2919169/peters-sample-scene";
    private const string SampleSearchUrl = "https://www.icegaytube.tv/search/peter";

    private const string SampleMovieHtml = """
        <!DOCTYPE html>
        <html>
        <head>
            <title>Peter's Sample Scene at Ice Gay Tube</title>
            <meta property="og:image" content="https://icdn05.icegaytube.tv/thumb.jpg" />
        </head>
        <body>
            <a href="/pornstar/sir-peter" class="b-info__cat-link">Sir Peter</a>
            <a href="/category/bareback">Bareback</a>
            <a href="/category/muscle">Muscle</a>
        </body>
        </html>
        """;

    private const string SampleSearchHtml = """
        <!DOCTYPE html>
        <html>
        <body>
            <div class="b-thumb-item js-thumb">
                <a href="/movies/2919169/peters-sample-scene" title="Peter's Sample Scene">
                    <picture><source type="image/webp" srcset="https://icdn05.icegaytube.tv/thumb.webp" /></picture>
                </a>
            </div>
        </body>
        </html>
        """;

    [Fact]
    public async Task ScrapeVideoAsync_ExtractsPerformersAndCategories()
    {
        using var host = new FakeDownloaderHost()
            .MapHtml(SampleMovieUrl, SampleMovieHtml);

        var extension = new IcegaytubeScraperExtension();
        await extension.InitializeAsync(host.Services);

        Assert.True(extension.IsSupportedUrl(SampleMovieUrl));
        Assert.False(extension.IsSupportedUrl("https://example.com/movies/1"));

        var scraped = await extension.ScrapeVideoAsync(
            new ScraperRequest<VideoScrapeInput>(
                IcegaytubeScraperExtension.PrimaryScraperId,
                new VideoScrapeInput { Url = SampleMovieUrl },
                new ScraperPermissions(["icegaytube.tv"])));
        Assert.NotNull(scraped);
        Assert.Equal("Peter's Sample Scene", scraped!.Title);
        Assert.Equal("2919169", scraped.Code);
        Assert.Equal("Ice Gay Tube", scraped.StudioName);
        Assert.Contains("Sir Peter", scraped.PerformerNames!);
        Assert.Contains("Bareback", scraped.TagNames!);
    }

    [Fact]
    public async Task SearchVideosAsync_ParsesThumbCards()
    {
        using var host = new FakeDownloaderHost()
            .MapHtml(SampleSearchUrl, SampleSearchHtml);

        var extension = new IcegaytubeScraperExtension();
        await extension.InitializeAsync(host.Services);

        var results = await extension.SearchVideosAsync(
            new ScraperRequest<string>(
                IcegaytubeScraperExtension.PrimaryScraperId,
                "peter",
                new ScraperPermissions(["icegaytube.tv"])));
        Assert.Single(results);
        Assert.Equal("Peter's Sample Scene", results[0].Title);
        Assert.Equal("2919169", results[0].Code);
        Assert.Equal("https://icdn05.icegaytube.tv/thumb.webp", results[0].ImageUrl);
        Assert.Contains(SampleMovieUrl, results[0].Urls!);
    }
}
