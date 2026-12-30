using System.Text;
using Cove.Plugins;
using JustTheGaysTvDownloader;
using KariDownloads.Tests.Infrastructure;

namespace KariDownloads.Tests;

[Collection("SiteRequestGate")]
public sealed class JustTheGaysTvDownloaderTests : IDisposable
{
    private static readonly Type DownloaderGateType =
        typeof(JustTheGaysTvDownloaderExtension).Assembly.GetType("KariDownloads.Shared.SiteRequestGate", throwOnError: true)!;

    public JustTheGaysTvDownloaderTests()
    {
        ResetDownloaderGate();
    }

    public void Dispose()
    {
        ResetDownloaderGate();
    }

    private static void ResetDownloaderGate()
    {
        DownloaderGateType
            .GetMethod("ResetForTests", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)!
            .Invoke(null, null);
    }
    [Theory]
    [InlineData("https://justthegays.tv/video/alex-doe-fucks-sam-roe-pxeg5", true)]
    [InlineData("https://www.justthegays.tv/embed/alex-doe-fucks-sam-roe-pxeg5", true)]
    [InlineData("https://justthegays.tv/video/watch-later/alex-doe-fucks-sam-roe-pxeg5", true)]
    [InlineData("https://justthegays.tv/playlists/12627-102/watch/alex-doe-fucks-sam-roe-pxeg5", true)]
    [InlineData("https://justthegays.tv/clip/9mxPTAL3qskf", true)]
    [InlineData("https://justthegays.tv/p6916/clip/9mxPTAL3qskf", true)]
    [InlineData("https://cdn.gff.network/019e29e2/videos/2026/10/sample/index.m3u8", true)]
    [InlineData("https://justthegays.tv/video/watch-later", false)]
    [InlineData("https://justthegays.tv/playlists/12627-102", false)]
    [InlineData("https://justthegays.tv/categories", false)]
    [InlineData("https://justthegays.tv/performer/alex-doe-101", false)]
    [InlineData("https://justthegays.com/video/15307-alex-doe-and-sam-roe-fuck-outside/", false)]
    [InlineData("https://example.com/video/12345", false)]
    public async Task IsSupportedUrl_And_MatchAsync_FilterUrlsCorrectly(string url, bool expectedSupported)
    {
        Assert.Equal(expectedSupported, JustTheGaysTvDownloaderExtension.IsSupportedUrl(url));

        if (!expectedSupported)
        {
            var extension = new JustTheGaysTvDownloaderExtension();
            var match = await extension.MatchAsync(url, CancellationToken.None);
            Assert.Null(match);
        }
    }

    [Fact]
    public async Task JustTheGaysTv_HlsVideoScene_DownloadsSegmentsAndExtractsMetadata()
    {
        const string embedUrl = "https://justthegays.tv/embed/alex-doe-and-sam-roe-flip-fuck-pxeg5";
        const string canonicalPageUrl = "https://justthegays.tv/video/alex-doe-and-sam-roe-flip-fuck-pxeg5";
        const string masterM3u8Url = "https://cdn.gff.network/site/videos/2026/10/alex-doe-and-sam-roe-flip-fuck-pxeg5/index.m3u8";
        const string variant720Url = "https://cdn.gff.network/site/videos/2026/10/alex-doe-and-sam-roe-flip-fuck-pxeg5/720p.m3u8";
        const string variant1080Url = "https://cdn.gff.network/site/videos/2026/10/alex-doe-and-sam-roe-flip-fuck-pxeg5/1080p.m3u8";
        const string seg0Url = "https://cache-slc-fbs-01.gff.network/site/videos/2026/10/alex-doe-and-sam-roe-flip-fuck-pxeg5/seg0.ts?expires=1792903500";
        const string seg1Url = "https://cache-slc-fbs-01.gff.network/site/videos/2026/10/alex-doe-and-sam-roe-flip-fuck-pxeg5/seg1.ts?expires=1792903500";

        const string tvHtml = """
            <!doctype html>
            <html lang="en">
            <head>
                <script type="application/ld+json">
                {
                  "@context": "https://schema.org",
                  "@type": "VideoObject",
                  "name": "Alex Doe and Sam Roe flip fuck",
                  "description": "Get off while streaming Alex Doe and Sam Roe in the erotic new video \"Alex Doe and Sam Roe flip fuck\". Watch these two studs go at it raw. This video has plenty of mind-blowing Anal, Bareback and Muscle action that will make you hard and horny. Find it here on JustTheGays - justthegays.tv, the best free amateur gay porn and OnlyFans streaming site of 2026",
                  "thumbnailUrl": "https://cdn.gff.network/site/thumbnails/2026/10/alex-doe-and-sam-roe-flip-fuck-pxeg5.jpg",
                  "uploadDate": "2026-10-24T03:48:48.416Z",
                  "duration": "PT25M10S",
                  "contentUrl": "https://cdn.gff.network/site/videos/2026/10/alex-doe-and-sam-roe-flip-fuck-pxeg5/index.m3u8",
                  "actor": [
                    {"@type": "Person", "name": "Alex Doe"},
                    {"@type": "Person", "name": "Sam Roe"}
                  ]
                }
                </script>
                <meta property="og:title" content="Alex Doe and Sam Roe flip fuck - gay porn, OnlyFans &amp; nude videos | JustTheGays" />
            </head>
            <body>
                <script>
                    __sveltekit_1967x15 = {
                        data: [{type:"data",data:{}},{type:"data",data:{video:{id:"1792806-cp2l",slug:"alex-doe-and-sam-roe-flip-fuck-pxeg5",title:"Alex Doe and Sam Roe flip fuck",jtg_title:"Alex Doe and Sam Roe flip fuck",upload_date:"2026-10-24T03:48:48.416Z",has720P:true,has1080P:true,categories:[{id:"anal",name:"Anal"},{id:"bareback",name:"Bareback"},{id:"muscle",name:"Muscle"}],performers:[{id:"alex-doe",name:"Alex Doe",slug:"alex-doe-101"},{id:"sam-roe",name:"Sam Roe",slug:"sam-roe-202"}]},inQuickies:false,related:[],videoSrc:"https://cdn.gff.network/site/videos/2026/10/alex-doe-and-sam-roe-flip-fuck-pxeg5/index.m3u8"}}]
                    };
                </script>
            </body>
            </html>
            """;

        const string masterM3u8 = """
            #EXTM3U
            #EXT-X-VERSION:3
            #EXT-X-STREAM-INF:BANDWIDTH=2500000,RESOLUTION=1280x720
            720p.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=5000000,RESOLUTION=1920x1080
            1080p.m3u8
            """;

        const string media720M3u8 = """
            #EXTM3U
            #EXT-X-VERSION:3
            #EXT-X-TARGETDURATION:10
            #EXTINF:10.0,
            https://cache-slc-fbs-01.gff.network/site/videos/2026/10/alex-doe-and-sam-roe-flip-fuck-pxeg5/seg0.ts?expires=1792903500
            #EXTINF:10.0,
            https://cache-slc-fbs-01.gff.network/site/videos/2026/10/alex-doe-and-sam-roe-flip-fuck-pxeg5/seg1.ts?expires=1792903500
            #EXT-X-ENDLIST
            """;

        var seg0Bytes = Encoding.ASCII.GetBytes("SEGMENT_ZERO_DATA_");
        var seg1Bytes = Encoding.ASCII.GetBytes("SEGMENT_ONE_DATA");

        using var harness = new FakeDownloaderHost()
            .MapHtml(canonicalPageUrl, tvHtml)
            .MapHtml(masterM3u8Url, masterM3u8)
            .MapHtml(variant720Url, media720M3u8)
            .MapHtml(variant1080Url, media720M3u8)
            .MapBytes(seg0Url, seg0Bytes, "video/mp2t")
            .MapBytes(seg1Url, seg1Bytes, "video/mp2t");

        var extension = new JustTheGaysTvDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var match = await extension.MatchAsync(embedUrl, CancellationToken.None);
        Assert.NotNull(match);
        Assert.Equal(JustTheGaysTvDownloaderExtension.PrimaryDownloaderId, match.DownloaderId);
        Assert.Equal(canonicalPageUrl, match.NormalizedUrl);
        Assert.Equal(embedUrl, match.SourceUrl);
        Assert.False(string.IsNullOrWhiteSpace(match.Label));
        Assert.Null(match.QualityOptions);

        var result = await extension.DownloadAsync(
            new DownloaderRequest(
                JustTheGaysTvDownloaderExtension.PrimaryDownloaderId,
                canonicalPageUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["justthegays.tv", "cdn.gff.network", "cache-slc-fbs-01.gff.network"]),
                QualityId: "height:720"),
            harness,
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("Alex Doe and Sam Roe flip fuck.mp4", result.OriginalFilename);

        var savedPath = Path.Combine(harness.TempDirectory, result.LocalPath);
        Assert.True(File.Exists(savedPath));
        Assert.True(new FileInfo(savedPath).Length > 0);
        Assert.Contains(harness.ProgressUpdates, p => p.Progress >= 100.0);

        var meta = result.InlineVideoMetadata;
        Assert.NotNull(meta);
        Assert.Equal("Alex Doe and Sam Roe flip fuck", meta.Title);
        Assert.Equal("pxeg5", meta.Code);
        Assert.Equal("2026-10-24", meta.Date);
        Assert.Equal("Watch these two studs go at it raw.", meta.Details);
        Assert.Equal("https://cdn.gff.network/site/thumbnails/2026/10/alex-doe-and-sam-roe-flip-fuck-pxeg5.jpg", meta.ImageUrl);
        Assert.Equal("JustTheGays", meta.StudioName);
        Assert.Equal(["Alex Doe", "Sam Roe"], meta.PerformerNames);
        Assert.Equal(["Anal", "Bareback", "Muscle"], meta.TagNames);
        Assert.Contains(canonicalPageUrl, meta.Urls);
    }

    [Fact]
    public async Task JustTheGaysTv_ClipUrl_DownloadsDirectMp4()
    {
        const string clipUrl = "https://justthegays.tv/clip/9mxPTAL3qskf";
        const string clipMp4Url = "https://cdn.gff.network/site/clips/2026-08/9mxPTAL3qskf.mp4";
        const string clipHtml = """
            <!doctype html>
            <html>
            <head>
                <script type="application/ld+json">
                {
                  "@context": "https://schema.org",
                  "@type": "VideoObject",
                  "name": "Mattstandingjerk",
                  "description": "A 12-second clip from MattOffTheTrail jerks off on JustTheGays.",
                  "thumbnailUrl": "https://cdn.gff.network/site/clips/2026-08/9mxPTAL3qskf.jpg",
                  "uploadDate": "2026-08-24T03:01:49.934Z",
                  "duration": "PT12S",
                  "contentUrl": "https://cdn.gff.network/site/clips/2026-08/9mxPTAL3qskf.mp4"
                }
                </script>
            </head>
            <body></body>
            </html>
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(clipUrl, clipHtml)
            .MapBytes(clipMp4Url, [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70], "video/mp4");

        var extension = new JustTheGaysTvDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var result = await extension.DownloadAsync(
            new DownloaderRequest(
                JustTheGaysTvDownloaderExtension.PrimaryDownloaderId,
                clipUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["justthegays.tv", "cdn.gff.network"])),
            harness,
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("Mattstandingjerk.mp4", result.OriginalFilename);
        Assert.True(File.Exists(Path.Combine(harness.TempDirectory, result.LocalPath)));
        Assert.NotNull(result.InlineVideoMetadata);
        Assert.Equal("Mattstandingjerk", result.InlineVideoMetadata.Title);
        Assert.Equal("9mxPTAL3qskf", result.InlineVideoMetadata.Code);
        Assert.Equal("2026-08-24", result.InlineVideoMetadata.Date);
    }

    [Fact]
    public async Task JustTheGaysTv_HtmlWithFooterTagCloud_ExcludesFooterPerformersFromInlineMetadata()
    {
        const string videoUrl = "https://justthegays.tv/video/alphabottomx-gets-double-penetrated-pxeg5";
        const string mediaMp4Url = "https://cdn.gff.network/site/videos/sample.mp4";
        const string tvHtmlWithFooter = """
            <!doctype html>
            <html>
            <head>
                <script type="application/ld+json">
                {
                  "@context": "https://schema.org",
                  "@type": "VideoObject",
                  "name": "AlphaBottomX gets double penetrated",
                  "contentUrl": "https://cdn.gff.network/site/videos/sample.mp4",
                  "actor": [
                    {"@type": "Person", "name": "AlphaBottomX"},
                    {"@type": "Person", "name": "Gael Riok"}
                  ]
                }
                </script>
            </head>
            <body>
                <div class="video-container">
                    <h1>AlphaBottomX gets double penetrated</h1>
                </div>
                <div class="cloudcat footer-tags">
                    <a href="/performer/extra-performer-1">Extra Performer 1</a>
                    <a href="/performer/extra-performer-2">Extra Performer 2</a>
                    <a href="/performer/extra-performer-35">Extra Performer 35</a>
                </div>
            </body>
            </html>
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(videoUrl, tvHtmlWithFooter)
            .MapBytes(mediaMp4Url, [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70], "video/mp4");

        var extension = new JustTheGaysTvDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var result = await extension.DownloadAsync(
            new DownloaderRequest(
                JustTheGaysTvDownloaderExtension.PrimaryDownloaderId,
                videoUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["justthegays.tv", "cdn.gff.network"])),
            harness,
            CancellationToken.None);

        Assert.NotNull(result);
        var meta = result.InlineVideoMetadata;
        Assert.NotNull(meta);
        Assert.Equal(["AlphaBottomX", "Gael Riok"], meta.PerformerNames);
        Assert.DoesNotContain("Extra Performer 1", meta.PerformerNames);
        Assert.DoesNotContain("Extra Performer 35", meta.PerformerNames);
    }

    [Fact]
    public async Task JustTheGaysTv_ClipWithBootstrapPerformersAndCategories_ExtractsFullMetadata()
    {
        const string clipUrl = "https://justthegays.tv/p6916/clip/9mxPTAL3qskf";
        const string clipMp4Url = "https://cdn.gff.network/019e29e2/clips/2026-08/9mxPTAL3qskf.mp4";
        const string clipHtml = """
            <!doctype html>
            <html>
            <head>
                <script type="application/ld+json">
                {
                  "@context": "https://schema.org",
                  "@type": "VideoObject",
                  "name": "Mattstandingjerk",
                  "description": "Get off while streaming Matt Dubbe in the sexy new video \"Mattstandingjerk\". This video has plenty of wild Solo action that will make you hard. Find it here on JustTheGays - justthegays.tv",
                  "thumbnailUrl": "https://cdn.gff.network/019e29e2/clips/2026-08/9mxPTAL3qskf.jpg",
                  "uploadDate": "2026-08-24T03:01:49.934Z",
                  "duration": "PT12S",
                  "contentUrl": "https://cdn.gff.network/019e29e2/clips/2026-08/9mxPTAL3qskf.mp4"
                }
                </script>
            </head>
            <body>
                <script>
                    kit.start(app, element, { data: [{}, {data:{clip:{id:"9mxPTAL3qskf",title:"Mattstandingjerk",url:"https://cdn.gff.network/019e29e2/clips/2026-08/9mxPTAL3qskf.mp4",duration:12.12,performers:[{id:"matt-dubbe",name:"Matt Dubbe",slug:"matt-dubbe-225"}],categories:[{id:"solo",name:"Solo"},{id:"jerk-off",name:"Jerk Off"}]},siblings:[],pindex:"p6916"}}] });
                </script>
            </body>
            </html>
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(clipUrl, clipHtml)
            .MapBytes(clipMp4Url, [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70], "video/mp4");

        var extension = new JustTheGaysTvDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var match = await extension.MatchAsync(clipUrl, CancellationToken.None);
        Assert.NotNull(match);
        Assert.False(string.IsNullOrWhiteSpace(match.Label));

        var result = await extension.DownloadAsync(
            new DownloaderRequest(
                JustTheGaysTvDownloaderExtension.PrimaryDownloaderId,
                clipUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["justthegays.tv", "cdn.gff.network"])),
            harness,
            CancellationToken.None);

        Assert.NotNull(result);
        var meta = result.InlineVideoMetadata;
        Assert.NotNull(meta);
        Assert.Equal("Mattstandingjerk", meta.Title);
        Assert.Equal(["Matt Dubbe"], meta.PerformerNames);
        Assert.Equal(["Solo", "Jerk Off"], meta.TagNames);
        Assert.DoesNotContain("Get off while streaming", meta.Details ?? string.Empty);
    }

    [Fact]
    public void JustTheGaysTv_FfmpegPathResolver_ResolvesExecutable()
    {
        var resolved = JustTheGaysTvDownloaderExtension.ResolveFfmpegPath(null);
        Assert.False(string.IsNullOrWhiteSpace(resolved));
    }

    [Fact]
    public void JustTheGaysTv_FfmpegArguments_ProbeDeeplyAndRequireVideo()
    {
        var args = new List<string>();
        JustTheGaysTvDownloaderExtension.AddProbeArguments(args);
        JustTheGaysTvDownloaderExtension.AddVideoMapArguments(args);

        Assert.Equal(
            ["-analyzeduration", "30000000", "-probesize", "50000000", "-map", "0:v:0", "-map", "0:a?"],
            args);
    }

    private const string LockdownPageUrl = "https://justthegays.tv/video/alex-doe-fucks-sam-roe-8vztd";

    private static string BuildLockdownEraHtml(string lockdownValue) => $$$"""
        <!doctype html>
        <html lang="en">
        <head>
            <script type="application/ld+json">
            {"@context":"https://schema.org","@type":"VideoObject","name":"Alex Doe fucks Sam Roe","thumbnailUrl":"https://cdn.gff.network/019e29e2-b76a-7285-88b5-d929640e5166/thumbnails/2026/11/alex-doe-fucks-sam-roe-8vztd-bdd603f2.jpg","uploadDate":"2026-11-18T11:07:53.497Z","duration":"PT22M7S","contentUrl":"https://justthegays.tv/play/alex-doe-fucks-sam-roe-8vztd/manifest","embedUrl":"https://justthegays.tv/embed/alex-doe-fucks-sam-roe-8vztd","actor":[{"@type":"Person","name":"Alex Doe"},{"@type":"Person","name":"Sam Roe"}]}
            </script>
            <meta property="og:video" content="https://justthegays.tv/embed/alex-doe-fucks-sam-roe-8vztd"/>
        </head>
        <body>
            <script>
                __sveltekit_12bgnzq = {
                    env: {"PUBLIC_PLAYBACK_LOCKDOWN":"{{{lockdownValue}}}"},
                    data: [{type:"data",data:{}},{type:"data",data:{video:{id:"1794994975140-fq1ouxg",slug:"alex-doe-fucks-sam-roe-8vztd",title:"Alex Doe fucks Sam Roe",jtg_title:"Alex Doe fucks Sam Roe",duration:1327,thumbnail:"2026/11/alex-doe-fucks-sam-roe-8vztd-bdd603f2.avif",url:"2026/11/alex-doe-fucks-sam-roe-8vztd-c42c6bd9.mp4",webm:"2026/11/alex-doe-fucks-sam-roe-8vztd-c42c6bd9/preview.webm",cdn:null,upload_date:"2026-11-18T11:07:53.497Z",has720P:false,has1080P:false,categories:[{id:"anal",name:"Anal"}],performers:[{id:"alex-doe",name:"Alex Doe",slug:"alex-doe-76"},{id:"sam-roe",name:"Sam Roe",slug:"sam-roe-19"}]},inQuickies:false,related:[]}}]
                };
            </script>
        </body>
        </html>
        """;

    [Fact]
    public async Task JustTheGaysTv_PlaybackLockdown_ResolvesViaPlaybackApiAndUsesChunkHeader()
    {
        const string playbackApiUrl = "https://justthegays.tv/api/video/playback";
        const string signedPlaylistUrl = "https://cdn.gff.network/p/test-signed-playlist.m3u8";
        const string chunkToken = "abc123_token.def456_sig";
        const string chunkSegUrl = $"https://cache-slc-fbs-11.gff.network/c/{chunkToken}";
        const string chunkEndpointUrl = "https://cache-slc-fbs-11.gff.network/c";
        const string mediaM3u8 = $"""
            #EXTM3U
            #EXT-X-VERSION:3
            #EXT-X-TARGETDURATION:10
            #EXTINF:10.0,
            {chunkSegUrl}
            #EXT-X-ENDLIST
            """;

        string? capturedPlaybackBody = null;
        string? capturedChunkHeader = null;
        string? capturedSecFetchSite = null;
        string? capturedSecFetchMode = null;
        string? capturedSecFetchDest = null;

        using var harness = new FakeDownloaderHost()
            .MapHtml(LockdownPageUrl, BuildLockdownEraHtml("true"))
            .MapResponse(playbackApiUrl, req =>
            {
                Assert.Equal(HttpMethod.Post, req.Method);
                capturedPlaybackBody = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
                capturedSecFetchSite = req.Headers.TryGetValues("sec-fetch-site", out var sfs) ? sfs.FirstOrDefault() : null;
                capturedSecFetchMode = req.Headers.TryGetValues("sec-fetch-mode", out var sfm) ? sfm.FirstOrDefault() : null;
                capturedSecFetchDest = req.Headers.TryGetValues("sec-fetch-dest", out var sfd) ? sfd.FirstOrDefault() : null;
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $$$"""{"src":"{{{signedPlaylistUrl}}}","expires_in":10800,"chunk_header":true}""",
                        Encoding.UTF8,
                        "application/json")
                };
            })
            .MapHtml(signedPlaylistUrl, mediaM3u8)
            .MapResponse(chunkEndpointUrl, req =>
            {
                capturedChunkHeader = req.Headers.TryGetValues("X-Chunk", out var values)
                    ? values.FirstOrDefault()
                    : null;
                var bytes = Encoding.ASCII.GetBytes("SIGNED_CHUNK_DATA");
                var content = new ByteArrayContent(bytes);
                content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("video/mp2t");
                content.Headers.ContentLength = bytes.Length;
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = content };
            });

        var extension = new JustTheGaysTvDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var result = await extension.DownloadAsync(
            new DownloaderRequest(
                JustTheGaysTvDownloaderExtension.PrimaryDownloaderId,
                LockdownPageUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["justthegays.tv", "cdn.gff.network", "cache-slc-fbs-11.gff.network"])),
            harness,
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.NotNull(capturedPlaybackBody);
        Assert.Contains("\"videoId\":\"1794994975140-fq1ouxg\"", capturedPlaybackBody);
        Assert.Contains("\"native\":true", capturedPlaybackBody);
        Assert.Equal("same-origin", capturedSecFetchSite);
        Assert.Equal("cors", capturedSecFetchMode);
        Assert.Equal("empty", capturedSecFetchDest);
        Assert.Equal(chunkToken, capturedChunkHeader);
        Assert.Equal("Alex Doe fucks Sam Roe.mp4", result.OriginalFilename);
        Assert.True(File.Exists(Path.Combine(harness.TempDirectory, result.LocalPath)));
        Assert.Equal(["Alex Doe", "Sam Roe"], result.InlineVideoMetadata!.PerformerNames);
    }

    [Fact]
    public async Task JustTheGaysTv_PlaybackApiFirewallBlock_PropagatesBarrierInsteadOfPlaybackRestricted()
    {
        const string playbackApiUrl = "https://justthegays.tv/api/video/playback";
        try
        {
            ResetDownloaderGate();
            using var harness = new FakeDownloaderHost()
                .MapHtml(LockdownPageUrl, BuildLockdownEraHtml("true"))
                .MapHtml(
                    playbackApiUrl,
                    "<html><body><div class=\"eyebrow\">Request blocked</div><p>Our security systems stopped this request... looks automated.</p></body></html>",
                    System.Net.HttpStatusCode.Forbidden);

            var extension = new JustTheGaysTvDownloaderExtension();
            await extension.InitializeAsync(harness.Services);

            var ex = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => extension.DownloadAsync(
                new DownloaderRequest(
                    JustTheGaysTvDownloaderExtension.PrimaryDownloaderId,
                    LockdownPageUrl,
                    DownloaderEntity.Video,
                    new DownloaderPermissions(["justthegays.tv", "cdn.gff.network"])),
                harness,
                CancellationToken.None));

            Assert.Equal("ChallengeRequired", ex.Data["KariBarrier"]?.ToString());
            Assert.DoesNotContain("playback lockdown", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            ResetDownloaderGate();
        }
    }

    [Theory]
    [InlineData("https://justthegays.tv/video/watch-later/oliver-marks-vxast-6", "https://justthegays.tv/video/oliver-marks-vxast-6")]
    [InlineData("https://justthegays.tv/playlists/12627-102/watch/personal-trainer-0gj8a", "https://justthegays.tv/video/personal-trainer-0gj8a")]
    public void NormalizeSupportedUrl_CanonicalizesWatchLaterAndPlaylistWatchUrls(string input, string expected)
    {
        Assert.Equal(expected, JustTheGaysTvDownloaderExtension.NormalizeSupportedUrl(input));
    }

    [Fact]
    public async Task JustTheGaysTv_InlineMetadata_StripsRotatedSeoBoilerplate()
    {
        const string pageUrl = "https://justthegays.tv/video/sean-ford-and-arlo-caputo-u43w0";
        const string mediaMp4Url = "https://cdn.gff.network/site/videos/sample.mp4";
        const string html = """
            <!doctype html>
            <html>
            <head>
                <script type="application/ld+json">
                {
                  "@context": "https://schema.org",
                  "@type": "VideoObject",
                  "name": "Sean Ford rails Arlo Caputo",
                  "description": "Watch now 100% free Sean Ford and Arlo Caputo in the erotic new video \"Sean Ford rails Arlo Caputo\". This video has plenty of passionate Anal, Bareback and Young & Twink action that will help you lose a load. Find it here on JustTheGays - justthegays.tv",
                  "contentUrl": "https://cdn.gff.network/site/videos/sample.mp4",
                  "uploadDate": "2026-12-25T00:00:00Z"
                }
                </script>
            </head>
            <body></body>
            </html>
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(pageUrl, html)
            .MapBytes(mediaMp4Url, [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70], "video/mp4");

        var extension = new JustTheGaysTvDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var result = await extension.DownloadAsync(
            new DownloaderRequest(
                JustTheGaysTvDownloaderExtension.PrimaryDownloaderId,
                pageUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["justthegays.tv", "cdn.gff.network"])),
            harness,
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.NotNull(result.InlineVideoMetadata);
        Assert.Null(result.InlineVideoMetadata.Details);
    }

    [Fact]
    public async Task JustTheGaysTv_PlaybackLockdown_FailsClearlyWhenPlaybackApiRejects()
    {
        using var harness = new FakeDownloaderHost()
            .MapHtml(LockdownPageUrl, BuildLockdownEraHtml("true"));

        var extension = new JustTheGaysTvDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var match = await extension.MatchAsync(LockdownPageUrl, CancellationToken.None);
        Assert.NotNull(match);
        Assert.False(string.IsNullOrWhiteSpace(match.Label));

        var ex = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => extension.DownloadAsync(
            new DownloaderRequest(
                JustTheGaysTvDownloaderExtension.PrimaryDownloaderId,
                LockdownPageUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["justthegays.tv", "cdn.gff.network"])),
            harness,
            CancellationToken.None));

        Assert.Contains("playback lockdown", ex.Message);
        Assert.Contains("/play/alex-doe-fucks-sam-roe-8vztd/manifest", ex.Message);
        Assert.DoesNotContain(harness.ProgressUpdates, p => p.Progress > 5.0);
    }

    [Fact]
    public async Task JustTheGaysTv_NoLockdown_UsesPublicCdnHlsInsteadOfGatedManifest()
    {
        const string publicM3u8Url = "https://cdn.gff.network/019e29e2-b76a-7285-88b5-d929640e5166/videos/2026/11/alex-doe-fucks-sam-roe-8vztd-c42c6bd9/index.m3u8";
        const string segUrl = "https://cache-slc-fbs-01.gff.network/019e29e2-b76a-7285-88b5-d929640e5166/videos/2026/11/alex-doe-fucks-sam-roe-8vztd-c42c6bd9/seg0.ts?expires=1796928410";
        const string mediaM3u8 = """
            #EXTM3U
            #EXT-X-VERSION:3
            #EXT-X-TARGETDURATION:10
            #EXTINF:10.0,
            https://cache-slc-fbs-01.gff.network/019e29e2-b76a-7285-88b5-d929640e5166/videos/2026/11/alex-doe-fucks-sam-roe-8vztd-c42c6bd9/seg0.ts?expires=1796928410
            #EXT-X-ENDLIST
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(LockdownPageUrl, BuildLockdownEraHtml("false"))
            .MapHtml(publicM3u8Url, mediaM3u8)
            .MapBytes(segUrl, Encoding.ASCII.GetBytes("SEGMENT_ZERO_DATA"), "video/mp2t");

        var extension = new JustTheGaysTvDownloaderExtension();
        await extension.InitializeAsync(harness.Services);

        var result = await extension.DownloadAsync(
            new DownloaderRequest(
                JustTheGaysTvDownloaderExtension.PrimaryDownloaderId,
                LockdownPageUrl,
                DownloaderEntity.Video,
                new DownloaderPermissions(["justthegays.tv", "cdn.gff.network", "cache-slc-fbs-01.gff.network"])),
            harness,
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("Alex Doe fucks Sam Roe.mp4", result.OriginalFilename);
        Assert.True(File.Exists(Path.Combine(harness.TempDirectory, result.LocalPath)));
        Assert.Equal(["Alex Doe", "Sam Roe"], result.InlineVideoMetadata!.PerformerNames);
    }
}
