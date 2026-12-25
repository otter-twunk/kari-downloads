using System.Text;
using Cove.Plugins;
using KariDownloads.Tests.Infrastructure;
using XvideosDownloader;

namespace KariDownloads.Tests;

public sealed class XvideosDownloaderTests
{
    private const string MainPageUrl = "https://www.xvideos.com/video.uvphhfo3833/sample_hotel_scene";
    private const string EmbedUrl = "https://www.xvideos.com/embedframe/uvphhfo3833";
    private const string HlsMasterUrl = "https://hls-cdn77.xvideos-cdn.com/token123/9734a8cf/0/hls.m3u8";
    private const string Hls1080Url = "https://hls-cdn77.xvideos-cdn.com/token123/9734a8cf/0/hls-1080p-bb9a7.m3u8";
    private const string Hls720Url = "https://hls-cdn77.xvideos-cdn.com/token123/9734a8cf/0/hls-720p-4f670.m3u8";
    private const string Hls1080Seg0 = "https://hls-cdn77.xvideos-cdn.com/token123/9734a8cf/0/hls-1080p-bb9a70.ts";
    private const string Hls1080Seg1 = "https://hls-cdn77.xvideos-cdn.com/token123/9734a8cf/0/hls-1080p-bb9a71.ts";
    private const string Hls720Seg0 = "https://hls-cdn77.xvideos-cdn.com/token123/9734a8cf/0/hls-720p-4f6700.ts";
    private const string Mp4HighUrl = "https://mp4-cdn77.xvideos-cdn.com/9734a8cf/0/video_360p.mp4?secure=high";
    private const string Mp4LowUrl = "https://mp4-cdn77.xvideos-cdn.com/9734a8cf/0/video_240p.mp4?secure=low";

    private const string SampleMainHtml = """
        <!doctype html>
        <html>
        <head>
            <title>Sample Hotel Scene - XVIDEOS.COM</title>
            <meta property="og:title" content="Sample Hotel Scene" />
            <meta property="og:image" content="https://thumb-cdn77.xvideos-cdn.com/9734a8cf/0/xv_23_t.jpg" />
            <script type="application/ld+json">
            {
              "@context": "https://schema.org",
              "@type": "VideoObject",
              "name": "Sample Hotel Scene",
              "description": "Full sample scene description.",
              "thumbnailUrl": ["https://thumb-cdn77.xvideos-cdn.com/9734a8cf/0/xv_23_t.jpg"],
              "uploadDate": "2023-06-04T10:38:40+00:00",
              "duration": "PT00H22M15S",
              "contentUrl": "https://mp4-cdn77.xvideos-cdn.com/9734a8cf/0/video_360p.mp4?secure=high"
            }
            </script>
        </head>
        <body>
            <script>
                html5player.setVideoTitle('Sample Hotel Scene');
                html5player.setEncodedIdVideo('uvphhfo3833');
                html5player.setVideoSfwIntroUrl('https://mp4-cdn77.xvideos-cdn.com/9734a8cf/2/video_sfw.mp4?secure=sfw');
                html5player.setThumbUrl169('https://thumb-cdn77.xvideos-cdn.com/9734a8cf/0/xv_23_p.jpg');
                html5player.setUploaderName('sample_channel');
                html5player.setVideoURL('/video.uvphhfo3833/sample_hotel_scene');
            </script>
            <div class="video-metadata video-tags-list">
                <ul>
                    <li class="main-uploader"><a href="/sample_channel"><span class="name"><span class="icon-f"></span> Sample Studio</span></a></li>
                    <li class="model"><a href="/pornstars/alex-star"><span class="name">Alex Star</span></a></li>
                    <li class="model"><a href="/pornstars/jordan-lee"><span class="name">Jordan Lee</span></a></li>
                    <li><a href="/tags/hd" class="is-keyword btn btn-default">hd</a></li>
                    <li><a href="/tags/hotel" class="is-keyword btn btn-default">hotel</a></li>
                </ul>
            </div>
        </body>
        </html>
        """;

    private const string SampleEmbedHtml = """
        <!doctype html>
        <html>
        <body>
            <script>
                html5player.setVideoTitle('Sample Hotel Scene');
                html5player.setEncodedIdVideo('uvphhfo3833');
                html5player.setVideoUrlLow('https://mp4-cdn77.xvideos-cdn.com/9734a8cf/0/video_240p.mp4?secure=low');
                html5player.setVideoUrlHigh('https://mp4-cdn77.xvideos-cdn.com/9734a8cf/0/video_360p.mp4?secure=high');
                html5player.setVideoHLS('https://hls-cdn77.xvideos-cdn.com/token123/9734a8cf/0/hls.m3u8');
            </script>
        </body>
        </html>
        """;

    private const string SampleMasterM3u8 = """
        #EXTM3U
        #EXT-X-STREAM-INF:PROGRAM-ID=1,BANDWIDTH=1327104,RESOLUTION=1280x720,NAME="720p"
        hls-720p-4f670.m3u8
        #EXT-X-STREAM-INF:PROGRAM-ID=1,BANDWIDTH=2760704,RESOLUTION=1920x1080,NAME="1080p"
        hls-1080p-bb9a7.m3u8
        """;

    private const string Sample1080M3u8 = """
        #EXTM3U
        #EXT-X-VERSION:3
        #EXT-X-TARGETDURATION:10
        #EXTINF:10.000000,
        hls-1080p-bb9a70.ts
        #EXTINF:10.000000,
        hls-1080p-bb9a71.ts
        #EXT-X-ENDLIST
        """;

    private const string Sample720M3u8 = """
        #EXTM3U
        #EXT-X-VERSION:3
        #EXT-X-TARGETDURATION:10
        #EXTINF:10.000000,
        hls-720p-4f6700.ts
        #EXT-X-ENDLIST
        """;

    [Theory]
    [InlineData("https://www.xvideos.com/video.uvphhfo3833/sample_scene", true)]
    [InlineData("https://www.xvideos.com/video.ufafckf7e90/hsf-straight/0/sample_scene", true)]
    [InlineData("https://m.xvideos.com/video76943861/legacy_numeric", true)]
    [InlineData("https://www.xvideos.com/embedframe/uvphhfo3833", true)]
    [InlineData("https://www.xvideos2.com/video.uvphhfo3833/mirror_scene", true)]
    [InlineData("https://www.xvideos4.com/video.uvphhfo3833/mirror_scene", true)]
    [InlineData("https://www.xvideos.es/video.uvphhfo3833/spanish_mirror", true)]
    [InlineData("https://www.xvideos.red/video.uvphhfo3833/red_mirror", true)]
    [InlineData("https://www.xvideos.com/prof-video-click/model/sample_user/video.uvphhfo3833/profile_scene", true)]
    [InlineData("https://www.xvideos.com/", false)]
    [InlineData("https://www.xvideos.com/tags/hd", false)]
    [InlineData("https://example.com/video.uvphhfo3833/other", false)]
    public void IsSupportedUrl_ClassifiesUrls(string url, bool expected)
    {
        Assert.Equal(expected, XvideosDownloaderExtension.IsSupportedUrl(url));
    }

    [Fact]
    public void NormalizeVideoUrl_StripsTrackingSegments()
    {
        var normalized = XvideosDownloaderExtension.NormalizeVideoUrl(
            "https://www.xvideos.com/video.ufafckf7e90/hsf-straight/0/festa_rio");

        Assert.Equal("https://www.xvideos.com/video.ufafckf7e90/festa_rio", normalized);
    }

    [Fact]
    public async Task MatchAsync_And_DownloadAsync_DownloadsHighestHlsAndExtractsMetadata()
    {
        using var harness = CreateFixtureHarness();

        var extension = new XvideosDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var match = await extension.MatchAsync(MainPageUrl, CancellationToken.None);
        Assert.NotNull(match);
        Assert.Equal(XvideosDownloaderExtension.PrimaryDownloaderId, match.DownloaderId);
        Assert.False(string.IsNullOrWhiteSpace(match.Label));
        Assert.Null(match.QualityOptions);

        var result = await extension.DownloadAsync(
            new DownloaderRequest(
                XvideosDownloaderExtension.PrimaryDownloaderId,
                MainPageUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["xvideos.com", "xvideos-cdn.com"])),
            harness,
            CancellationToken.None);

        Assert.NotNull(result);
        var fullPath = Path.Combine(harness.TempDirectory, result.LocalPath);
        Assert.True(File.Exists(fullPath));
        Assert.Equal("SEG0SEG1", await File.ReadAllTextAsync(fullPath));
        Assert.Equal("Sample Hotel Scene.ts", result.OriginalFilename);
        Assert.Contains(harness.ProgressUpdates, p => p.Progress >= 100.0);

        Assert.NotNull(result.InlineVideoMetadata);
        Assert.Equal("Sample Hotel Scene", result.InlineVideoMetadata.Title);
        Assert.Equal("uvphhfo3833", result.InlineVideoMetadata.Code);
        Assert.Equal("2023-06-04", result.InlineVideoMetadata.Date);
        Assert.Equal("Full sample scene description.", result.InlineVideoMetadata.Details);
        Assert.Equal("https://thumb-cdn77.xvideos-cdn.com/9734a8cf/0/xv_23_p.jpg", result.InlineVideoMetadata.ImageUrl);
        Assert.Equal("Sample Studio", result.InlineVideoMetadata.StudioName);
        Assert.Contains("Alex Star", result.InlineVideoMetadata.PerformerNames);
        Assert.Contains("Jordan Lee", result.InlineVideoMetadata.PerformerNames);
        Assert.Contains("hd", result.InlineVideoMetadata.TagNames);
        Assert.Contains("hotel", result.InlineVideoMetadata.TagNames);
    }

    [Fact]
    public async Task DownloadAsync_RespectsQualityIdForDirectMp4AndMaxHeightForHls()
    {
        using var harness = CreateFixtureHarness();
        var extension = new XvideosDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var mp4Result = await extension.DownloadAsync(
            new DownloaderRequest(
                XvideosDownloaderExtension.PrimaryDownloaderId,
                MainPageUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["xvideos.com", "xvideos-cdn.com"]),
                QualityId: "mp4-high"),
            harness,
            CancellationToken.None);

        Assert.NotNull(mp4Result);
        Assert.Equal("Sample Hotel Scene.mp4", mp4Result.OriginalFilename);
        Assert.Equal("MP4HIGH", await File.ReadAllTextAsync(Path.Combine(harness.TempDirectory, mp4Result.LocalPath)));

        var cappedResult = await extension.DownloadAsync(
            new DownloaderRequest(
                XvideosDownloaderExtension.PrimaryDownloaderId,
                MainPageUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["xvideos.com", "xvideos-cdn.com"]))
            {
                MaxHeight = 720
            },
            harness,
            CancellationToken.None);

        Assert.NotNull(cappedResult);
        Assert.Equal("SEG720", await File.ReadAllTextAsync(Path.Combine(harness.TempDirectory, cappedResult.LocalPath)));
    }

    [Fact]
    public async Task DownloadAsync_FallsBackToMp4_WhenHlsFails()
    {
        using var harness = new FakeDownloaderHost()
            .MapHtml(MainPageUrl, SampleMainHtml)
            .MapHtml(EmbedUrl, SampleEmbedHtml)
            .MapResponse(HlsMasterUrl, req => new HttpResponseMessage(System.Net.HttpStatusCode.NotFound) { RequestMessage = req })
            .MapBytes(Mp4HighUrl, Encoding.UTF8.GetBytes("MP4HIGH_FALLBACK"), "video/mp4");

        var extension = new XvideosDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var result = await extension.DownloadAsync(
            new DownloaderRequest(
                XvideosDownloaderExtension.PrimaryDownloaderId,
                MainPageUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["xvideos.com", "xvideos-cdn.com"])),
            harness,
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("Sample Hotel Scene.mp4", result.OriginalFilename);
        Assert.Equal("MP4HIGH_FALLBACK", await File.ReadAllTextAsync(Path.Combine(harness.TempDirectory, result.LocalPath)));
    }

    [Fact]
    public async Task DownloadAsync_RetriesTransientEmbedFailure_AndUnescapesJsUrls()
    {
        const string escapedEmbedHtml = """
            <!doctype html>
            <html><body><script>
                html5player.setVideoTitle("Caf\u00e9 Scene");
                html5player.setEncodedIdVideo('uvphhfo3833');
                html5player.setVideoURL('/video.uvphhfo3833/café_scene');
                html5player.setVideoHLS('https:\/\/hls-cdn77.xvideos-cdn.com\/token123\/9734a8cf\/0\/hls.m3u8');
                html5player.setVideoUrlHigh('https:\/\/mp4-cdn77.xvideos-cdn.com\/9734a8cf\/0\/video_360p.mp4?secure=high');
            </script></body></html>
            """;

        var embedCalls = 0;
        using var harness = new FakeDownloaderHost()
            .MapHtml(MainPageUrl, SampleMainHtml)
            .MapResponse(EmbedUrl, req =>
            {
                embedCalls++;
                if (embedCalls == 1)
                    return new HttpResponseMessage(System.Net.HttpStatusCode.BadGateway) { RequestMessage = req };
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    RequestMessage = req,
                    Content = new StringContent(escapedEmbedHtml, Encoding.UTF8, "text/html")
                };
            })
            .MapBytes(HlsMasterUrl, Encoding.UTF8.GetBytes(SampleMasterM3u8), "application/vnd.apple.mpegurl")
            .MapBytes(Hls1080Url, Encoding.UTF8.GetBytes(Sample1080M3u8), "application/vnd.apple.mpegurl")
            .MapBytes(Hls1080Seg0, Encoding.UTF8.GetBytes("SEG0"), "video/mp2t")
            .MapBytes(Hls1080Seg1, Encoding.UTF8.GetBytes("SEG1"), "video/mp2t");

        var extension = new XvideosDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var result = await extension.DownloadAsync(
            new DownloaderRequest(
                XvideosDownloaderExtension.PrimaryDownloaderId,
                MainPageUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["xvideos.com", "xvideos-cdn.com"])),
            harness,
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.True(embedCalls >= 2);
        Assert.Equal("SEG0SEG1", await File.ReadAllTextAsync(Path.Combine(harness.TempDirectory, result.LocalPath)));
    }

    private static FakeDownloaderHost CreateFixtureHarness()
    {
        return new FakeDownloaderHost()
            .MapHtml(MainPageUrl, SampleMainHtml)
            .MapHtml(EmbedUrl, SampleEmbedHtml)
            .MapBytes(HlsMasterUrl, Encoding.UTF8.GetBytes(SampleMasterM3u8), "application/vnd.apple.mpegurl")
            .MapBytes(Hls1080Url, Encoding.UTF8.GetBytes(Sample1080M3u8), "application/vnd.apple.mpegurl")
            .MapBytes(Hls720Url, Encoding.UTF8.GetBytes(Sample720M3u8), "application/vnd.apple.mpegurl")
            .MapBytes(Hls1080Seg0, Encoding.UTF8.GetBytes("SEG0"), "video/mp2t")
            .MapBytes(Hls1080Seg1, Encoding.UTF8.GetBytes("SEG1"), "video/mp2t")
            .MapBytes(Hls720Seg0, Encoding.UTF8.GetBytes("SEG720"), "video/mp2t")
            .MapBytes(Mp4HighUrl, Encoding.UTF8.GetBytes("MP4HIGH"), "video/mp4")
            .MapBytes(Mp4LowUrl, Encoding.UTF8.GetBytes("MP4LOW"), "video/mp4");
    }
}
