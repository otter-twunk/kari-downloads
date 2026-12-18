using Cove.Plugins;
using GayforfansDownloader;
using KariDownloads.Tests.Infrastructure;

namespace KariDownloads.Tests;

public sealed class GayforfansDownloaderTests
{
    private const string SampleVideoUrl = "https://gayforfans.com/video/troy-and-jordan-sample";
    private const string PlaybackUrl = "https://gayforfans.com/videos/AoiQTB659iB/playback";
    private const string PlaylistUrl = "https://cdn.gff.network/p/sample-playlist";
    private const string Seg1Url = "https://cache-slc.gff.network/c/seg1";
    private const string Seg2Url = "https://cache-slc.gff.network/c/seg2";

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
            <div data-gff-player data-playback="https://gayforfans.com/videos/AoiQTB659iB/playback" data-public-id="AoiQTB659iB"></div>
            <a href="https://gayforfans.com/category/muscle-baiif">Muscle</a>
            <a href="https://gayforfans.com/category/oral-sm3mv">Oral</a>
            <a href="https://gayforfans.com/category/muscle-baiif">See all &rarr;</a>
        </body>
        </html>
        """;

    [Fact]
    public async Task MatchAsync_MatchesGayforfansUrlAndRejectsOthers()
    {
        using var host = new FakeDownloaderHost()
            .MapHtml(SampleVideoUrl, SampleVideoHtml);

        var extension = new GayforfansDownloaderExtension();
        await extension.InitializeAsync(host.Services);

        var match = await extension.MatchAsync(SampleVideoUrl);
        Assert.NotNull(match);
        Assert.Equal(GayforfansDownloaderExtension.PrimaryDownloaderId, match!.DownloaderId);
        Assert.False(string.IsNullOrWhiteSpace(match.Label));

        Assert.Null(await extension.MatchAsync("https://example.com/video/other"));
    }

    [Fact]
    public async Task DownloadAsync_FetchesPlaybackTokenDownloadsHlsAndExtractsMetadata()
    {
        var seg1 = "ts-segment-1-"u8.ToArray();
        var seg2 = "ts-segment-2"u8.ToArray();
        var expected = seg1.Concat(seg2).ToArray();

        using var host = new FakeDownloaderHost()
            .MapHtml(SampleVideoUrl, SampleVideoHtml)
            .MapJson(PlaybackUrl, """{"src":"https://cdn.gff.network/p/sample-playlist","expires_in":300,"chunk_header":true}""")
            .MapHtml(PlaylistUrl, "#EXTM3U\n#EXTINF:6.0,\nhttps://cache-slc.gff.network/c/seg1\n#EXTINF:6.0,\nhttps://cache-slc.gff.network/c/seg2\n#EXT-X-ENDLIST")
            .MapBytes(Seg1Url, seg1, "video/mp2t")
            .MapBytes(Seg2Url, seg2, "video/mp2t");

        var extension = new GayforfansDownloaderExtension();
        await extension.InitializeAsync(host.Services);

        var result = await extension.DownloadAsync(
            new DownloaderRequest(
                GayforfansDownloaderExtension.PrimaryDownloaderId,
                SampleVideoUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["gayforfans.com", "gff.network"])),
            host);

        Assert.NotNull(result);
        var fullPath = Path.IsPathRooted(result!.LocalPath) ? result.LocalPath : Path.Combine(host.TempDirectory, result.LocalPath);
        Assert.True(File.Exists(fullPath));
        Assert.Equal(expected, await File.ReadAllBytesAsync(fullPath));
        Assert.NotNull(result.InlineVideoMetadata);
        Assert.Equal("Troy and Jordan Sample", result.InlineVideoMetadata!.Title);
        Assert.Equal("AoiQTB659iB", result.InlineVideoMetadata.Code);
        Assert.Equal("2026-12-18", result.InlineVideoMetadata.Date);
        Assert.Equal("GayForFans", result.InlineVideoMetadata.StudioName);
        Assert.Contains("Muscle", result.InlineVideoMetadata.TagNames!);
        Assert.Contains("Oral", result.InlineVideoMetadata.TagNames!);
    }
}
