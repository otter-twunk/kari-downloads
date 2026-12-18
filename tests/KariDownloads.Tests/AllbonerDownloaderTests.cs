using AllbonerDownloader;
using Cove.Plugins;
using KariDownloads.Tests.Infrastructure;

namespace KariDownloads.Tests;

public sealed class AllbonerDownloaderTests
{
    private const string SampleVideoUrl = "https://www.allboner.com/videos/96619/cutler-x-sample-supercut/";
    private const string Stream480Url = "https://www.allboner.com/get_file/1/abc/96000/96619/96619.mp4/?v-acctoken=1";
    private const string Stream720Url = "https://www.allboner.com/get_file/1/def/96000/96619/96619_720p.mp4/?v-acctoken=2";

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
                    video_tags: 'duo, raw, uncut',
                    video_models: 'Ridick, Cutler X, pornstar',
                    video_url: 'https://www.allboner.com/get_file/1/abc/96000/96619/96619.mp4/?v-acctoken=1',
                    video_url_text: '480p',
                    video_alt_url: 'https://www.allboner.com/get_file/1/def/96000/96619/96619_720p.mp4/?v-acctoken=2',
                    video_alt_url_text: '720p',
                    preview_url: 'https://c7536f8e9e.mjedge.net/contents/videos_screenshots/96000/96619/preview_720p.mp4.jpg'
                };
            </script>
        </body>
        </html>
        """;

    [Fact]
    public async Task MatchAsync_ReturnsMultiQualityOptionsAndRejectsUnrelatedUrl()
    {
        using var host = new FakeDownloaderHost()
            .MapHtml(SampleVideoUrl, SampleVideoHtml);

        var extension = new AllbonerDownloaderExtension();
        await extension.InitializeAsync(host.Services);

        var match = await extension.MatchAsync(SampleVideoUrl);
        Assert.NotNull(match);
        Assert.Equal(AllbonerDownloaderExtension.PrimaryDownloaderId, match!.DownloaderId);
        Assert.Equal("Cutler X Sample Supercut", match.Label);
        Assert.NotNull(match.QualityOptions);
        Assert.Equal(2, match.QualityOptions!.Count);
        Assert.Contains(match.QualityOptions, q => q.Height == 720);

        Assert.Null(await extension.MatchAsync("https://example.com/videos/96619/foo/"));
    }

    [Fact]
    public async Task DownloadAsync_DownloadsBestQualityMp4AndExtractsInlineMetadata()
    {
        var bytes720 = "allboner-720p-mp4"u8.ToArray();
        using var host = new FakeDownloaderHost()
            .MapHtml(SampleVideoUrl, SampleVideoHtml)
            .MapBytes(Stream720Url, bytes720, "video/mp4")
            .MapBytes(Stream480Url, "allboner-480p-mp4"u8.ToArray(), "video/mp4");

        var extension = new AllbonerDownloaderExtension();
        await extension.InitializeAsync(host.Services);

        var result = await extension.DownloadAsync(
            new DownloaderRequest(
                AllbonerDownloaderExtension.PrimaryDownloaderId,
                SampleVideoUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["allboner.com", "mjedge.net"])),
            host);

        Assert.NotNull(result);
        var fullPath = Path.IsPathRooted(result!.LocalPath) ? result.LocalPath : Path.Combine(host.TempDirectory, result.LocalPath);
        Assert.True(File.Exists(fullPath));
        Assert.Equal(bytes720, await File.ReadAllBytesAsync(fullPath));
        Assert.NotNull(result.InlineVideoMetadata);
        Assert.Equal("Cutler X Sample Supercut", result.InlineVideoMetadata!.Title);
        Assert.Equal("96619", result.InlineVideoMetadata.Code);
        Assert.Equal("Cutlers Den", result.InlineVideoMetadata.StudioName);
        Assert.Contains("Ridick", result.InlineVideoMetadata.PerformerNames!);
        Assert.Contains("Cutler X", result.InlineVideoMetadata.PerformerNames!);
        Assert.DoesNotContain("pornstar", result.InlineVideoMetadata.PerformerNames!);
        Assert.Contains("Bareback", result.InlineVideoMetadata.TagNames!);
        Assert.Contains("uncut", result.InlineVideoMetadata.TagNames!);
    }
}
