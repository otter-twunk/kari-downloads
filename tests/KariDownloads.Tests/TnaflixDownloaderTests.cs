using Cove.Plugins;
using KariDownloads.Tests.Infrastructure;
using TnaflixDownloader;

namespace KariDownloads.Tests;

public sealed class TnaflixDownloaderTests
{
    private const string SampleVideoUrl = "https://www.tnaflix.com/gay-porn/Sample-Gay-Scene/video5559312";
    private const string Stream480Url = "https://cdnl.tnaflix.com/213/55/59/5559312/sample-480p.mp4?secure=abc";
    private const string Stream360Url = "https://cdnl.tnaflix.com/213/55/59/5559312/sample-360p.mp4?secure=def";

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
            <video>
                <source src="https://cdnl.tnaflix.com/213/55/59/5559312/sample-480p.mp4?secure=abc" type="video/mp4" size="480">
                <source src="https://cdnl.tnaflix.com/213/55/59/5559312/sample-360p.mp4?secure=def" type="video/mp4" size="360">
            </video>
            <a class="badge badge-video badge-video-info badge-verified" href="https://www.tnaflix.com/profile/ToxicRody">ToxicRody</a>
            <a href="https://www.tnaflix.com/gay-porn" class="badge badge-video">Gay / Bi-Male Sex</a>
        </body>
        </html>
        """;

    [Fact]
    public async Task MatchAsync_ReturnsMultiQualityOptionsAndRejectsUnrelatedUrl()
    {
        using var host = new FakeDownloaderHost()
            .MapHtml(SampleVideoUrl, SampleVideoHtml);

        var extension = new TnaflixDownloaderExtension();
        await extension.InitializeAsync(host.Services);

        var match = await extension.MatchAsync(SampleVideoUrl);
        Assert.NotNull(match);
        Assert.Equal(TnaflixDownloaderExtension.PrimaryDownloaderId, match!.DownloaderId);
        Assert.Equal("Sample Gay Scene", match.Label);
        Assert.NotNull(match.QualityOptions);
        Assert.Equal(2, match.QualityOptions!.Count);
        Assert.Contains(match.QualityOptions, q => q.Height == 480);

        Assert.Null(await extension.MatchAsync("https://example.com/gay-porn/video5559312"));
    }

    [Fact]
    public async Task DownloadAsync_DownloadsHighestQualityMp4AndExtractsMetadata()
    {
        var bytes480 = "tnaflix-480p-mp4"u8.ToArray();
        using var host = new FakeDownloaderHost()
            .MapHtml(SampleVideoUrl, SampleVideoHtml)
            .MapBytes(Stream480Url, bytes480, "video/mp4")
            .MapBytes(Stream360Url, "tnaflix-360p-mp4"u8.ToArray(), "video/mp4");

        var extension = new TnaflixDownloaderExtension();
        await extension.InitializeAsync(host.Services);

        var result = await extension.DownloadAsync(
            new DownloaderRequest(
                TnaflixDownloaderExtension.PrimaryDownloaderId,
                SampleVideoUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["tnaflix.com"])),
            host);

        Assert.NotNull(result);
        var fullPath = Path.IsPathRooted(result!.LocalPath) ? result.LocalPath : Path.Combine(host.TempDirectory, result.LocalPath);
        Assert.True(File.Exists(fullPath));
        Assert.Equal(bytes480, await File.ReadAllBytesAsync(fullPath));
        Assert.NotNull(result.InlineVideoMetadata);
        Assert.Equal("Sample Gay Scene", result.InlineVideoMetadata!.Title);
        Assert.Equal("5559312", result.InlineVideoMetadata.Code);
        Assert.Equal("2021-03-22", result.InlineVideoMetadata.Date);
        Assert.Equal("ToxicRody", result.InlineVideoMetadata.StudioName);
        Assert.Contains("Gay / Bi-Male Sex", result.InlineVideoMetadata.TagNames!);
    }
}
