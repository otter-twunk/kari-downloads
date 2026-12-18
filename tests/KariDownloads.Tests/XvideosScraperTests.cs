using Cove.Core.DTOs;
using Cove.Plugins;
using KariDownloads.Tests.Infrastructure;
using XvideosScraper;

namespace KariDownloads.Tests;

public sealed class XvideosScraperTests
{
    private const string VideoUrl = "https://www.xvideos.com/video.uvphhfo3833/sample_hotel_scene";

    private const string SampleVideoHtml = """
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
              "description": "Full scene synopsis from JSON-LD.",
              "uploadDate": "2023-06-04T10:38:40+00:00",
              "thumbnailUrl": ["https://thumb-cdn77.xvideos-cdn.com/9734a8cf/0/xv_23_t.jpg"]
            }
            </script>
        </head>
        <body>
            <script>
                html5player.setVideoTitle('Sample Hotel Scene');
                html5player.setEncodedIdVideo('uvphhfo3833');
                html5player.setThumbUrl169('https://thumb-cdn77.xvideos-cdn.com/9734a8cf/0/xv_23_p.jpg');
                html5player.setUploaderName('sample_studio');
                html5player.setVideoURL('/video.uvphhfo3833/sample_hotel_scene');
            </script>
            <div class="video-metadata video-tags-list">
                <ul>
                    <li class="main-uploader"><a href="/sample_studio"><span class="name"><span class="icon-f"></span> Sample Studio</span></a></li>
                    <li class="model"><a href="/pornstars/alex-star"><span class="name">Alex Star</span></a></li>
                    <li class="model"><a href="/pornstars/jordan-lee"><span class="name">Jordan Lee</span></a></li>
                    <li><a href="/tags/hd" class="is-keyword btn btn-default">hd</a></li>
                    <li><a href="/tags/hotel" class="is-keyword btn btn-default">hotel</a></li>
                </ul>
            </div>
        </body>
        </html>
        """;

    private const string SampleSearchHtml = """
        <!doctype html>
        <html>
        <body>
            <div id="video_uvphhfo3833" data-id="76943861" data-eid="uvphhfo3833" class="frame-block thumb-block">
                <div class="thumb-inside">
                    <div class="thumb">
                        <a href="/video.uvphhfo3833/sample_hotel_scene">
                            <img src="https://assets-cdn77.xvideos-cdn.com/img/lightbox/lightbox-blank.gif"
                                 data-src="https://thumb-cdn77.xvideos-cdn.com/9734a8cf/0/xv_23_t.jpg" />
                        </a>
                    </div>
                </div>
                <div class="thumb-under">
                    <p class="title">
                        <a href="/video.uvphhfo3833/sample_hotel_scene" title="Sample Hotel Scene">Sample Hotel Scene <span class="duration">22 min</span></a>
                    </p>
                    <p class="metadata">
                        <span class="bg">
                            <span class="duration">22 min</span>
                            <span><a href="/sample_studio"><span class="name">Sample Studio</span></a></span>
                        </span>
                    </p>
                </div>
            </div>
            <div id="video_klcamod4884" data-id="59549533" data-eid="klcamod4884" class="frame-block thumb-block">
                <div class="thumb-inside">
                    <div class="thumb">
                        <a href="/video.klcamod4884/second_result">
                            <img src="https://assets-cdn77.xvideos-cdn.com/img/lightbox/lightbox-blank.gif"
                                 data-src="https://thumb-cdn77.xvideos-cdn.com/823f823e/0/xv_13_t.jpg" />
                        </a>
                    </div>
                </div>
                <div class="thumb-under">
                    <p class="title">
                        <a href="/video.klcamod4884/second_result" title="Second Result &amp; More">Second Result &amp; More <span class="duration">12 min</span></a>
                    </p>
                    <p class="metadata">
                        <span class="bg">
                            <span class="duration">12 min</span>
                            <span><a href="/other_channel"><span class="name">Other Channel</span></a></span>
                        </span>
                    </p>
                </div>
            </div>
        </body>
        </html>
        """;

    [Theory]
    [InlineData("https://www.xvideos.com/video.uvphhfo3833/sample_hotel_scene", true)]
    [InlineData("https://www.xvideos.com/video76943861/legacy_scene", true)]
    [InlineData("https://www.xvideos.com/embedframe/uvphhfo3833", true)]
    [InlineData("https://www.xvideos.com/?k=test", false)]
    [InlineData("https://example.com/video.uvphhfo3833/other", false)]
    public void IsSupportedUrl_ClassifiesUrls(string url, bool expected)
    {
        Assert.Equal(expected, XvideosScraperExtension.IsSupportedUrl(url));
    }

    [Fact]
    public async Task ScrapeVideoAsync_ExtractsStructuredAndDomMetadata()
    {
        using var harness = new FakeDownloaderHost()
            .MapHtml(VideoUrl, SampleVideoHtml);

        var extension = new XvideosScraperExtension();
        await extension.InitializeAsync(harness.Services);

        var scraped = await extension.ScrapeVideoAsync(
            new ScraperRequest<VideoScrapeInput>(
                XvideosScraperExtension.PrimaryScraperId,
                new VideoScrapeInput { Url = VideoUrl },
                new ScraperPermissions(["xvideos.com"])),
            CancellationToken.None);

        Assert.NotNull(scraped);
        Assert.Equal("Sample Hotel Scene", scraped.Title);
        Assert.Equal("uvphhfo3833", scraped.Code);
        Assert.Equal("2023-06-04", scraped.Date);
        Assert.Equal("Full scene synopsis from JSON-LD.", scraped.Details);
        Assert.Equal("https://thumb-cdn77.xvideos-cdn.com/9734a8cf/0/xv_23_p.jpg", scraped.ImageUrl);
        Assert.Equal("Sample Studio", scraped.StudioName);
        Assert.Equal([VideoUrl], scraped.Urls);
        Assert.Contains("Alex Star", scraped.PerformerNames);
        Assert.Contains("Jordan Lee", scraped.PerformerNames);
        Assert.Contains("hd", scraped.TagNames);
        Assert.Contains("hotel", scraped.TagNames);
    }

    [Fact]
    public async Task SearchVideosAsync_ParsesThumbBlocksAndSupportsTitleFallbackScrape()
    {
        const string searchUrl = "https://www.xvideos.com/?k=Sample%20Hotel%20Scene";

        using var harness = new FakeDownloaderHost()
            .MapHtml(searchUrl, SampleSearchHtml)
            .MapHtml(VideoUrl, SampleVideoHtml);

        var extension = new XvideosScraperExtension();
        await extension.InitializeAsync(harness.Services);

        var candidates = await extension.SearchVideosAsync(
            new ScraperRequest<string>(
                XvideosScraperExtension.PrimaryScraperId,
                "Sample Hotel Scene",
                new ScraperPermissions(["xvideos.com"])),
            CancellationToken.None);

        Assert.Equal(2, candidates.Count);
        Assert.Equal("Sample Hotel Scene", candidates[0].Title);
        Assert.Equal("uvphhfo3833", candidates[0].Code);
        Assert.Equal("https://thumb-cdn77.xvideos-cdn.com/9734a8cf/0/xv_23_t.jpg", candidates[0].ImageUrl);
        Assert.Equal("Sample Studio", candidates[0].StudioName);
        Assert.Equal([VideoUrl], candidates[0].Urls);
        Assert.Equal("Second Result & More", candidates[1].Title);

        var fallbackScraped = await extension.ScrapeVideoAsync(
            new ScraperRequest<VideoScrapeInput>(
                XvideosScraperExtension.PrimaryScraperId,
                new VideoScrapeInput { Title = "Sample Hotel Scene" },
                new ScraperPermissions(["xvideos.com"])),
            CancellationToken.None);

        Assert.NotNull(fallbackScraped);
        Assert.Equal("uvphhfo3833", fallbackScraped.Code);
        Assert.Equal("Sample Studio", fallbackScraped.StudioName);
    }
}
