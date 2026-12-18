using Cove.Core.DTOs;
using Cove.Plugins;
using KariDownloads.Tests.Infrastructure;
using XhamsterScraper;

namespace KariDownloads.Tests;

public sealed class XhamsterScraperTests
{
    private const string SampleVideoUrl = "https://xhamster.com/videos/sample-scene-title-xhJyEU3";
    private const string SampleSearchUrl = "https://xhamster.com/search/johnny%20rapid";

    private const string SampleVideoHtml = """
        <!DOCTYPE html>
        <html>
        <head><title>Sample Scene Title - xHamster</title></head>
        <body>
            <script>window.initials={"videoModel":{"id":18815010,"idHashSlug":"xhJyEU3","title":"Sample Scene Title","description":"Full scene description.","created":1617322223,"thumbURL":"https://ic-vt-nss.xhcdn.com/018/815/010/hq.webp","pageURL":"https://xhamster.com/videos/sample-scene-title-xhJyEU3","author":{"name":"mennetwork"}},"videoTagsComponent":{"tags":[{"name":"Men Network","isChannel":true,"isPornstar":false,"isCreator":false,"isCategory":false,"isTag":false},{"name":"Johnny Rapid","isChannel":false,"isPornstar":true,"isCreator":false,"isCategory":false,"isTag":false},{"name":"Andrew Stark","isChannel":false,"isPornstar":true,"isCreator":false,"isCategory":false,"isTag":false},{"name":"Anal","isChannel":false,"isPornstar":false,"isCreator":false,"isCategory":true,"isTag":false}]}};</script>
        </body>
        </html>
        """;

    private const string SampleSearchHtml = """
        <!DOCTYPE html>
        <html>
        <body>
            <script>window.initials={"searchResult":{"videoThumbProps":[{"id":27071038,"title":"Johnny Rapid Scene One","pageURL":"https://xhamster.com/videos/johnny-rapid-scene-one-xhoQhLT","thumbURL":"https://ic-vt-nss.xhcdn.com/thumb1.webp","created":1753881630}]}};</script>
        </body>
        </html>
        """;

    [Fact]
    public async Task ScrapeVideoAsync_ExtractsMetadataFromInitialsJson()
    {
        using var host = new FakeDownloaderHost()
            .MapHtml(SampleVideoUrl, SampleVideoHtml);

        var extension = new XhamsterScraperExtension();
        await extension.InitializeAsync(host.Services);

        Assert.True(extension.IsSupportedUrl(SampleVideoUrl));
        Assert.False(extension.IsSupportedUrl("https://example.com/videos/123"));

        var scraped = await extension.ScrapeVideoAsync(
            new ScraperRequest<VideoScrapeInput>(
                XhamsterScraperExtension.PrimaryScraperId,
                new VideoScrapeInput { Url = SampleVideoUrl },
                new ScraperPermissions(["xhamster.com"])));
        Assert.NotNull(scraped);
        Assert.Equal("Sample Scene Title", scraped!.Title);
        Assert.Equal("xhJyEU3", scraped.Code);
        Assert.Equal("2021-04-02", scraped.Date);
        Assert.Equal("Men Network", scraped.StudioName);
        Assert.Equal("Full scene description.", scraped.Details);
        Assert.Contains("Johnny Rapid", scraped.PerformerNames!);
        Assert.Contains("Andrew Stark", scraped.PerformerNames!);
        Assert.Contains("Anal", scraped.TagNames!);
    }

    [Fact]
    public async Task SearchVideosAsync_ParsesSearchResultThumbProps()
    {
        using var host = new FakeDownloaderHost()
            .MapHtml(SampleSearchUrl, SampleSearchHtml);

        var extension = new XhamsterScraperExtension();
        await extension.InitializeAsync(host.Services);

        var results = await extension.SearchVideosAsync(
            new ScraperRequest<string>(
                XhamsterScraperExtension.PrimaryScraperId,
                "johnny rapid",
                new ScraperPermissions(["xhamster.com"])));
        Assert.Single(results);
        Assert.Equal("Johnny Rapid Scene One", results[0].Title);
        Assert.Equal("27071038", results[0].Code);
        Assert.Equal("2025-07-30", results[0].Date);
        Assert.Contains("https://xhamster.com/videos/johnny-rapid-scene-one-xhoQhLT", results[0].Urls!);
    }
}
