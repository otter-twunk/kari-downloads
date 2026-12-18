using Cove.Plugins;
using KariDownloads.Tests.Infrastructure;
using XhamsterDownloader;

namespace KariDownloads.Tests;

public sealed class XhamsterDownloaderTests
{
    private const string SampleVideoUrl = "https://xhamster.com/videos/sample-scene-title-xhJyEU3";
    private const string SampleMp4Url = "https://video5.xhcdn.com/key=abc/018/815/010/720p.h264.mp4";
    private const string SampleThumbUrl = "https://ic-vt-nss.xhcdn.com/018/815/010/hq.webp";

    private const string SampleVideoHtml = """
        <!DOCTYPE html>
        <html>
        <head>
            <title>Sample Scene Title - xHamster</title>
            <meta property="og:title" content="Sample Scene Title" />
            <meta property="og:image" content="https://ic-vt-nss.xhcdn.com/018/815/010/hq.webp" />
            <link rel="preload" href="https://video5.xhcdn.com/key=abc/018/815/010/720p.h264.mp4" as="fetch" />
        </head>
        <body>
            <script>window.initials={"videoModel":{"id":18815010,"idHashSlug":"xhJyEU3","title":"Sample Scene Title","description":"Full scene description.","created":1617322223,"thumbURL":"https://ic-vt-nss.xhcdn.com/018/815/010/hq.webp","pageURL":"https://xhamster.com/videos/sample-scene-title-xhJyEU3","author":{"name":"mennetwork"}},"videoTagsComponent":{"tags":[{"name":"Men Network","isChannel":true,"isPornstar":false,"isCreator":false,"isCategory":false,"isTag":false},{"name":"Johnny Rapid","isChannel":false,"isPornstar":true,"isCreator":false,"isCategory":false,"isTag":false},{"name":"Anal","isChannel":false,"isPornstar":false,"isCreator":false,"isCategory":true,"isTag":false},{"name":"HD Videos","isChannel":false,"isPornstar":false,"isCreator":false,"isCategory":true,"isTag":false}]}};</script>
        </body>
        </html>
        """;

    [Fact]
    public async Task MatchAsync_MatchesValidUrlAndRejectsUnrelatedUrl()
    {
        using var host = new FakeDownloaderHost()
            .MapHtml(SampleVideoUrl, SampleVideoHtml);

        var extension = new XhamsterDownloaderExtension();
        await extension.InitializeAsync(host.Services);

        var match = await extension.MatchAsync(SampleVideoUrl);
        Assert.NotNull(match);
        Assert.Equal(XhamsterDownloaderExtension.PrimaryDownloaderId, match!.DownloaderId);
        Assert.Equal("Sample Scene Title", match.Label);
        Assert.NotNull(match.QualityOptions);
        Assert.Contains(match.QualityOptions!, q => q.Height == 720);

        var unrelated = await extension.MatchAsync("https://example.com/videos/123");
        Assert.Null(unrelated);
    }

    [Fact]
    public async Task DownloadAsync_DownloadsMp4AndExtractsInlineMetadata()
    {
        var fakeBytes = "fake-xhamster-mp4-bytes"u8.ToArray();
        using var host = new FakeDownloaderHost()
            .MapHtml(SampleVideoUrl, SampleVideoHtml)
            .MapBytes(SampleMp4Url, fakeBytes, "video/mp4");

        var extension = new XhamsterDownloaderExtension();
        await extension.InitializeAsync(host.Services);

        var result = await extension.DownloadAsync(
            new DownloaderRequest(
                XhamsterDownloaderExtension.PrimaryDownloaderId,
                SampleVideoUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["xhamster.com", "xhcdn.com"])),
            host);

        Assert.NotNull(result);
        var fullPath = Path.IsPathRooted(result!.LocalPath) ? result.LocalPath : Path.Combine(host.TempDirectory, result.LocalPath);
        Assert.True(File.Exists(fullPath));
        Assert.Equal(fakeBytes, await File.ReadAllBytesAsync(fullPath));
        Assert.NotNull(result.InlineVideoMetadata);
        Assert.Equal("Sample Scene Title", result.InlineVideoMetadata!.Title);
        Assert.Equal("xhJyEU3", result.InlineVideoMetadata.Code);
        Assert.Equal("2021-04-02", result.InlineVideoMetadata.Date);
        Assert.Equal("Men Network", result.InlineVideoMetadata.StudioName);
        Assert.Equal(SampleThumbUrl, result.InlineVideoMetadata.ImageUrl);
        Assert.Contains("Johnny Rapid", result.InlineVideoMetadata.PerformerNames!);
        Assert.Contains("Anal", result.InlineVideoMetadata.TagNames!);
        Assert.DoesNotContain("HD Videos", result.InlineVideoMetadata.TagNames!);
    }
}
