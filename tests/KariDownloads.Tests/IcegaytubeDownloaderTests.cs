using Cove.Plugins;
using IcegaytubeDownloader;
using KariDownloads.Tests.Infrastructure;

namespace KariDownloads.Tests;

public sealed class IcegaytubeDownloaderTests
{
    private const string SampleMovieUrl = "https://www.icegaytube.tv/movies/2919169/peters-sample-scene";
    private const string MasterHlsUrl = "https://vcdn03.icegaytube.tv/key%3Dabc/master.m3u8";
    private const string Variant720Url = "https://vcdn03.icegaytube.tv/key%3Dabc/720p.m3u8";
    private const string Seg1Url = "https://vcdn03.icegaytube.tv/key%3Dabc/seg1.ts";

    private const string SampleMovieHtml = """
        <!DOCTYPE html>
        <html>
        <head>
            <title>Peter's Sample Scene at Ice Gay Tube</title>
            <meta property="og:image" content="https://icdn05.icegaytube.tv/thumb.jpg" />
        </head>
        <body>
            <video poster="https://icdn05.icegaytube.tv/thumb.jpg">
                <source src="https://vcdn03.icegaytube.tv/key%3Dabc/master.m3u8" type="application/x-mpegURL">
            </video>
            <a href="/pornstar/sir-peter" class="b-info__cat-link">Sir Peter</a>
            <a href="/category/bareback">Bareback</a>
            <a href="/category/muscle">Muscle</a>
        </body>
        </html>
        """;

    [Fact]
    public async Task MatchAsync_MatchesIcegaytubeUrlAndRejectsOthers()
    {
        using var host = new FakeDownloaderHost()
            .MapHtml(SampleMovieUrl, SampleMovieHtml);

        var extension = new IcegaytubeDownloaderExtension();
        await extension.InitializeAsync(host.Services);

        var match = await extension.MatchAsync(SampleMovieUrl);
        Assert.NotNull(match);
        Assert.Equal(IcegaytubeDownloaderExtension.PrimaryDownloaderId, match!.DownloaderId);
        Assert.False(string.IsNullOrWhiteSpace(match.Label));

        Assert.Null(await extension.MatchAsync("https://example.com/movies/123"));
    }

    [Fact]
    public async Task DownloadAsync_ResolvesHlsVariantsAndExtractsMetadata()
    {
        var segBytes = "icegaytube-ts-bytes"u8.ToArray();
        using var host = new FakeDownloaderHost()
            .MapHtml(SampleMovieUrl, SampleMovieHtml)
            .MapHtml(MasterHlsUrl, "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=2500000,RESOLUTION=1280x720\n720p.m3u8")
            .MapHtml(Variant720Url, "#EXTM3U\n#EXTINF:6.0,\nseg1.ts\n#EXT-X-ENDLIST")
            .MapBytes(Seg1Url, segBytes, "video/mp2t");

        var extension = new IcegaytubeDownloaderExtension();
        await extension.InitializeAsync(host.Services);

        var result = await extension.DownloadAsync(
            new DownloaderRequest(
                IcegaytubeDownloaderExtension.PrimaryDownloaderId,
                SampleMovieUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["icegaytube.tv"])),
            host);

        Assert.NotNull(result);
        var fullPath = Path.IsPathRooted(result!.LocalPath) ? result.LocalPath : Path.Combine(host.TempDirectory, result.LocalPath);
        Assert.True(File.Exists(fullPath));
        Assert.Equal(segBytes, await File.ReadAllBytesAsync(fullPath));
        Assert.NotNull(result.InlineVideoMetadata);
        Assert.Equal("Peter's Sample Scene", result.InlineVideoMetadata!.Title);
        Assert.Equal("2919169", result.InlineVideoMetadata.Code);
        Assert.Equal("Ice Gay Tube", result.InlineVideoMetadata.StudioName);
        Assert.Contains("Sir Peter", result.InlineVideoMetadata.PerformerNames!);
        Assert.Contains("Bareback", result.InlineVideoMetadata.TagNames!);
    }
}
