using Cove.Plugins;
using GoldGayDownloader;
using KariDownloads.Tests.Infrastructure;

namespace KariDownloads.Tests;

public sealed class GoldGayDownloaderTests
{
    [Fact]
    public async Task MatchAsync_MatchesValidUrls_AndRejectsUnrelated()
    {
        var extension = new GoldGayDownloaderExtension();

        var apex = await extension.MatchAsync("https://gold-gay.com/gal_id=2848026", CancellationToken.None);
        Assert.NotNull(apex);
        Assert.Equal(GoldGayDownloaderExtension.PrimaryDownloaderId, apex.DownloaderId);
        Assert.Equal("https://www.gold-gay.com/gal_id=2848026", apex.NormalizedUrl);
        Assert.Equal("https://www.gold-gay.com/gal_id=2848026", apex.SourceUrl);

        var trailingSlash = await extension.MatchAsync("http://www.gold-gay.com/gal_id=897779/", CancellationToken.None);
        Assert.NotNull(trailingSlash);
        Assert.Equal("https://www.gold-gay.com/gal_id=897779", trailingSlash.NormalizedUrl);

        Assert.Null(await extension.MatchAsync("https://www.gold-gay.com/", CancellationToken.None));
        Assert.Null(await extension.MatchAsync("https://www.gold-gay.com/channels/staxus/", CancellationToken.None));
        Assert.Null(await extension.MatchAsync("https://example.com/gal_id=2848026", CancellationToken.None));
    }

    [Fact]
    public async Task DownloadAsync_HlsStream_DownloadsSegmentsAndPopulatesInlineMetadata()
    {
        const string pageUrl = "https://www.gold-gay.com/gal_id=2848026";
        const string masterUrl = "https://vcdn03.gold-gay.com/key%3Dabc%2Fmedia%3Dhls2%2Fvideo__TPL_.mp4";
        const string variantUrl = "https://vcdn03.gold-gay.com/key=def/media=hls2/video_720.mp4.m3u8";
        const string seg1Url = "https://ip219407811.ahcdn.com/key=xyz/seg-1-v1-a1.ts";
        const string seg2Url = "https://ip219407811.ahcdn.com/key=xyz/seg-2-v1-a1.ts";

        const string pageHtml = """
            <!DOCTYPE html>
            <html lang="en">
            <head>
                <title>Summer Beach Feature - Gold GayTube</title>
                <meta name="description" content="Watch Summer Beach Feature video - www.gold-gay.com">
            </head>
            <body>
            <header>
                <div class="logo"><h1>Free gay porn videos</h1></div>
            </header>
            <main>
                <h1>Summer Beach Feature</h1>
                <template id="galleryTags-data-template">
                    [{&quot;tagId&quot;:76,&quot;title&quot;:&quot;summer&quot;,&quot;href&quot;:&quot;\/s.php?query=summer&quot;},{&quot;tagId&quot;:913,&quot;title&quot;:&quot;beach&quot;,&quot;href&quot;:&quot;\/s.php?query=beach&quot;}]
                </template>
                <template id="galleryChannel-data-template">
                    {&quot;channelId&quot;:768,&quot;title&quot;:&quot;Studio Alpha&quot;,&quot;href&quot;:&quot;\/channels\/studio-alpha\/&quot;,&quot;videos&quot;:2619}
                </template>
                <div class="video-player">
                    <video id="video" poster="https://icdn05.gold-gay.com/82281/4114036_17_2x.jpg" data-gallery-id="2848026">
                        <source src="https://vcdn03.gold-gay.com/key%3Dabc%2Fmedia%3Dhls2%2Fvideo__TPL_.mp4" data-url-exp="1797803864" type="application/x-mpegURL">
                    </video>
                    <div class="b-video-details">
                        <div>Channel: <a href="/channels/studio-alpha/" target="_self">Studio Alpha</a></div>
                        <div class="date-added">Added: <span>2026-08-01</span></div>
                        <div>Tags:
                            <a href="/s.php?query=summer" title="summer">summer</a>
                            <a href="/s.php?query=beach" title="beach">beach</a>
                        </div>
                        <div class="clearfix"></div>
                    </div>
                </div>
            </main>
            </body>
            </html>
            """;

        const string masterPlaylist = """
            #EXTM3U
            #EXT-X-STREAM-INF:PROGRAM-ID=1,BANDWIDTH=699912,RESOLUTION=424x240
            /key=low/media=hls2/video_240.mp4.m3u8
            #EXT-X-STREAM-INF:PROGRAM-ID=1,BANDWIDTH=2491303,RESOLUTION=1280x720
            /key=def/media=hls2/video_720.mp4.m3u8
            """;

        const string variantPlaylist = """
            #EXTM3U
            #EXT-X-TARGETDURATION:2
            #EXT-X-PLAYLIST-TYPE:VOD
            #EXTINF:2.000,
            https://ip219407811.ahcdn.com/key=xyz/seg-1-v1-a1.ts
            #EXTINF:2.000,
            https://ip219407811.ahcdn.com/key=xyz/seg-2-v1-a1.ts
            #EXT-X-ENDLIST
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(pageUrl, pageHtml)
            .MapHtml(masterUrl, masterPlaylist)
            .MapHtml(variantUrl, variantPlaylist)
            .MapBytes(seg1Url, [0x47, 0x40, 0x00, 0x10], "video/mp2t")
            .MapBytes(seg2Url, [0x47, 0x40, 0x00, 0x11], "video/mp2t");

        var extension = new GoldGayDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var result = await extension.DownloadAsync(
            new DownloaderRequest(
                GoldGayDownloaderExtension.PrimaryDownloaderId,
                pageUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["gold-gay.com", "*.gold-gay.com", "ahcdn.com", "*.ahcdn.com"])),
            harness,
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("Summer Beach Feature.ts", result.OriginalFilename);
        var fullPath = Path.IsPathRooted(result.LocalPath)
            ? result.LocalPath
            : Path.Combine(harness.TempDirectory, result.LocalPath);
        Assert.True(File.Exists(fullPath));
        Assert.Equal(8, new FileInfo(fullPath).Length);

        Assert.NotNull(result.InlineVideoMetadata);
        Assert.Equal("Summer Beach Feature", result.InlineVideoMetadata.Title);
        Assert.Equal("2848026", result.InlineVideoMetadata.Code);
        Assert.Equal("2026-08-01", result.InlineVideoMetadata.Date);
        Assert.Equal("Studio Alpha", result.InlineVideoMetadata.StudioName);
        Assert.Equal("https://icdn05.gold-gay.com/82281/4114036_17_2x.jpg", result.InlineVideoMetadata.ImageUrl);
        Assert.Contains("summer", result.InlineVideoMetadata.TagNames);
        Assert.Contains("beach", result.InlineVideoMetadata.TagNames);
        Assert.Contains(pageUrl, result.InlineVideoMetadata.Urls);
        Assert.NotEmpty(harness.ProgressUpdates);
    }

    [Fact]
    public async Task DownloadAsync_DirectMp4_DownloadsFileAndUsesFallbackStudio()
    {
        const string pageUrl = "https://www.gold-gay.com/gal_id=897779";
        const string mp4Url = "https://vcdn03.gold-gay.com/key%3Dmp4key%2Fvideo16%2F8%2F84%2Fsample.mp4";

        const string pageHtml = """
            <!DOCTYPE html>
            <html lang="en">
            <head>
                <title>Classic Fitness Session - Gold GayTube</title>
            </head>
            <body>
            <main>
                <h1>Classic Fitness Session</h1>
                <template id="galleryTags-data-template">
                    [{&quot;tagId&quot;:311,&quot;title&quot;:&quot;fitness&quot;}]
                </template>
                <template id="galleryChannel-data-template">
                    null
                </template>
                <video id="video" poster="https://icdn05.gold-gay.com/57474/2873657_5.jpg" data-gallery-id="897779">
                    <source src="https://vcdn03.gold-gay.com/key%3Dmp4key%2Fvideo16%2F8%2F84%2Fsample.mp4" data-url-exp="1797954526" type="video/mp4">
                </video>
                <div class="b-video-details">
                    <div>From: <span class="name">uploader1</span></div>
                    <div class="date-added">Added: <span>2019-06-08</span></div>
                    <div>Tags: <a href="/s.php?query=fitness" title="fitness">fitness</a></div>
                    <div class="clearfix"></div>
                </div>
            </main>
            </body>
            </html>
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(pageUrl, pageHtml)
            .MapBytes(mp4Url, [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70], "video/mp4");

        var extension = new GoldGayDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var result = await extension.DownloadAsync(
            new DownloaderRequest(
                GoldGayDownloaderExtension.PrimaryDownloaderId,
                "https://gold-gay.com/gal_id=897779",
                DownloaderEntity.Video,
                new DownloaderPermissions(["gold-gay.com", "*.gold-gay.com"])),
            harness,
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("Classic Fitness Session.mp4", result.OriginalFilename);
        var fullPath = Path.IsPathRooted(result.LocalPath)
            ? result.LocalPath
            : Path.Combine(harness.TempDirectory, result.LocalPath);
        Assert.True(File.Exists(fullPath));

        Assert.NotNull(result.InlineVideoMetadata);
        Assert.Equal("Classic Fitness Session", result.InlineVideoMetadata.Title);
        Assert.Equal("897779", result.InlineVideoMetadata.Code);
        Assert.Equal("2019-06-08", result.InlineVideoMetadata.Date);
        Assert.Equal(GoldGayDownloaderExtension.DefaultStudioName, result.InlineVideoMetadata.StudioName);
        Assert.Contains("fitness", result.InlineVideoMetadata.TagNames);
    }

    [Fact]
    public async Task DownloadToTempFileParallelAsync_AssemblesMultiChunk206RangesByteForByte()
    {
        var payload = new byte[900 * 1024]; // 900 KB across 4 x 256 KB chunks
        for (var i = 0; i < payload.Length; i++)
            payload[i] = (byte)((i * 31 + 7) & 0xFF);

        var rangeRequests = 0;
        using var handler = new RangeStubHandler(payload, () => Interlocked.Increment(ref rangeRequests));
        using var client = new HttpClient(handler);
        using var host = new FakeDownloaderHost();

        var path = await KariDownloads.Shared.DownloaderUtilities.DownloadToTempFileParallelAsync(
            client,
            "https://ip123.ahcdn.com/video.mp4",
            host,
            "parallel-test.mp4",
            CancellationToken.None,
            maxConcurrency: 4,
            chunkSizeBytes: 256 * 1024);

        Assert.True(File.Exists(path));
        Assert.Equal(payload, await File.ReadAllBytesAsync(path));
        Assert.True(rangeRequests >= 4, $"Expected at least 4 range requests, got {rangeRequests}");
    }

    [Fact]
    public async Task DownloadAsync_SkipsSiteLogoH1_AndExtractsTitleFromFallback()
    {
        const string pageUrl = "https://www.gold-gay.com/gal_id=12345";
        const string mediaUrl = "https://vcdn03.gold-gay.com/video.mp4";
        const string html = """
            <!DOCTYPE html>
            <html>
            <head>
                <title>Fallback Scene Title - Gold GayTube</title>
                <meta name="description" content="Watch Fallback Scene Title video - www.gold-gay.com">
            </head>
            <body>
                <header><div class="logo"><h1>Free gay porn videos</h1></div></header>
                <div class="player">
                    <video poster="https://icdn05.gold-gay.com/thumb.jpg">
                        <source src="https://vcdn03.gold-gay.com/video.mp4" type="video/mp4">
                    </video>
                </div>
            </body>
            </html>
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(pageUrl, html)
            .MapBytes(mediaUrl, [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70], "video/mp4");

        var extension = new GoldGayDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var result = await extension.DownloadAsync(
            new DownloaderRequest(
                GoldGayDownloaderExtension.PrimaryDownloaderId,
                pageUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["gold-gay.com", "*.gold-gay.com"])),
            harness,
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("Fallback Scene Title.mp4", result.OriginalFilename);
        Assert.NotNull(result.InlineVideoMetadata);
        Assert.Equal("Fallback Scene Title", result.InlineVideoMetadata.Title);
    }

    private sealed class RangeStubHandler(byte[] data, Action onRequest) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            onRequest();
            var range = request.Headers.Range?.Ranges.FirstOrDefault();
            if (range is not null)
            {
                var from = range.From ?? 0;
                var to = Math.Min(range.To ?? (data.Length - 1), data.Length - 1);
                var len = (int)(to - from + 1);
                var slice = new byte[len];
                Buffer.BlockCopy(data, (int)from, slice, 0, len);

                var resp = new HttpResponseMessage(System.Net.HttpStatusCode.PartialContent)
                {
                    RequestMessage = request,
                    Content = new ByteArrayContent(slice)
                };
                resp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("video/mp4");
                resp.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(from, to, data.Length);
                return Task.FromResult(resp);
            }

            var full = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new ByteArrayContent(data)
            };
            full.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("video/mp4");
            return Task.FromResult(full);
        }
    }
}
