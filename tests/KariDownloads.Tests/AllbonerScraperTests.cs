using AllbonerScraper;
using Cove.Core.DTOs;
using Cove.Plugins;
using KariDownloads.Tests.Infrastructure;

namespace KariDownloads.Tests;

public sealed class AllbonerScraperTests
{
    private const string SampleVideoUrl = "https://www.allboner.com/videos/96619/cutler-x-sample-supercut/";
    private const string SampleSearchUrl = "https://www.allboner.com/search/cutler/";

    private const string SampleVideoHtml = """
        <!DOCTYPE html>
        <html>
        <head>
            <title>Cutler X Sample Supercut - AllBoner.com</title>
            <meta name="description" content="Sample AllBoner video description." />
        </head>
        <body>
            <a href="https://www.allboner.com/sites/cutlers-den/">Cutlers Den</a>
            <script>
                var flashvars = {
                    video_id: '96619',
                    video_title: 'Cutler X Sample Supercut',
                    video_categories: 'Bareback, Big Cock',
                    video_tags: 'duo, raw',
                    video_models: 'Ridick, Cutler X, pornstar',
                    preview_url: 'https://c7536f8e9e.mjedge.net/preview.jpg'
                };
            </script>
        </body>
        </html>
        """;

    private const string SampleSearchHtml = """
        <!DOCTYPE html>
        <html>
        <body>
            <div class="item">
                <a href="https://www.allboner.com/videos/96619/cutler-x-sample-supercut/" title="Cutler X Sample Supercut">
                    <img data-original="https://c7536f8e9e.mjedge.net/preview.jpg" alt="Cutler X Sample Supercut" />
                </a>
            </div>
        </body>
        </html>
        """;

    [Fact]
    public async Task ScrapeVideoAsync_ExtractsFlashvarsAndSiteStudio()
    {
        using var host = new FakeDownloaderHost()
            .MapHtml(SampleVideoUrl, SampleVideoHtml);

        var extension = new AllbonerScraperExtension();
        await extension.InitializeAsync(host.Services);

        Assert.True(extension.IsSupportedUrl(SampleVideoUrl));
        Assert.False(extension.IsSupportedUrl("https://example.com/videos/1/"));

        var scraped = await extension.ScrapeVideoAsync(
            new ScraperRequest<VideoScrapeInput>(
                AllbonerScraperExtension.PrimaryScraperId,
                new VideoScrapeInput { Url = SampleVideoUrl },
                new ScraperPermissions(["allboner.com"])));
        Assert.NotNull(scraped);
        Assert.Equal("Cutler X Sample Supercut", scraped!.Title);
        Assert.Equal("96619", scraped.Code);
        Assert.Equal("Cutlers Den", scraped.StudioName);
        Assert.Contains("Ridick", scraped.PerformerNames!);
        Assert.Contains("Cutler X", scraped.PerformerNames!);
        Assert.Contains("Bareback", scraped.TagNames!);
    }

    [Fact]
    public async Task SearchVideosAsync_ParsesSearchResultCards()
    {
        using var host = new FakeDownloaderHost()
            .MapHtml(SampleSearchUrl, SampleSearchHtml);

        var extension = new AllbonerScraperExtension();
        await extension.InitializeAsync(host.Services);

        var results = await extension.SearchVideosAsync(
            new ScraperRequest<string>(
                AllbonerScraperExtension.PrimaryScraperId,
                "cutler",
                new ScraperPermissions(["allboner.com"])));
        Assert.Single(results);
        Assert.Equal("Cutler X Sample Supercut", results[0].Title);
        Assert.Equal("96619", results[0].Code);
        Assert.Equal("https://c7536f8e9e.mjedge.net/preview.jpg", results[0].ImageUrl);
        Assert.Contains(SampleVideoUrl, results[0].Urls!);
    }
}
