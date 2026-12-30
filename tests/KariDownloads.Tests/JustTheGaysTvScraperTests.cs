using Cove.Core.DTOs;
using Cove.Plugins;
using JustTheGaysTvScraper;
using KariDownloads.Tests.Infrastructure;

namespace KariDownloads.Tests;

[Collection("SiteRequestGate")]
public sealed class JustTheGaysTvScraperTests
{
    [Theory]
    [InlineData("https://justthegays.tv/video/alphabottomx-gets-double-penetrated-by-gael-riok-pxeg5", true)]
    [InlineData("https://www.justthegays.tv/embed/alphabottomx-gets-double-penetrated-by-gael-riok-pxeg5", true)]
    [InlineData("https://justthegays.tv/video/watch-later/alphabottomx-gets-double-penetrated-by-gael-riok-pxeg5", true)]
    [InlineData("https://justthegays.tv/playlists/12627-102/watch/alphabottomx-gets-double-penetrated-by-gael-riok-pxeg5", true)]
    [InlineData("https://justthegays.tv/clip/9mxPTAL3qskf", true)]
    [InlineData("https://justthegays.tv/video/watch-later", false)]
    [InlineData("https://justthegays.tv/playlists/12627-102", false)]
    [InlineData("https://justthegays.tv/categories", false)]
    [InlineData("https://justthegays.com/video/15307-danny-senpai-and-trent-benz-fuck-outside/", false)]
    [InlineData("https://example.com/video/123", false)]
    public void IsSupportedVideoUrl_ValidatesCorrectly(string url, bool expected)
    {
        Assert.Equal(expected, JustTheGaysTvScraperExtension.IsSupportedVideoUrl(url));
    }

    [Theory]
    [InlineData("https://justthegays.tv/performer/alejandro-hernandez-53", true)]
    [InlineData("https://www.justthegays.tv/performer/gael-riok-100/", true)]
    [InlineData("https://justthegays.com/performers/alex-doe-102617/", false)]
    [InlineData("https://example.com/performer/123", false)]
    public void IsSupportedPerformerUrl_ValidatesCorrectly(string url, bool expected)
    {
        Assert.Equal(expected, JustTheGaysTvScraperExtension.IsSupportedPerformerUrl(url));
    }

    [Fact]
    public async Task ScrapeVideoAsync_ExtractsStructuredMetadataFromFixture()
    {
        const string pageUrl = "https://justthegays.tv/video/alphabottomx-gets-double-penetrated-by-gael-riok-and-big-rod-pxeg5";
        const string sampleHtml = """
            <!doctype html>
            <html lang="en">
            <head>
                <script type="application/ld+json">
                {
                  "@context": "https://schema.org",
                  "@type": "VideoObject",
                  "name": "AlphaBottomX gets double penetrated by Gael Riok and Big Rod",
                  "description": "Get off while streaming AlphaBottom, Big Rod and Gael kRiok in the erotic new video \"AlphaBottomX gets double penetrated and gaped by the big dicks of Gael kRiok and Big Rod\". This video has plenty of mind-blowing Anal, Bareback, Big Cock, Double Penetration, Group and Muscle action that will make you hard and horny. Find it here on JustTheGays - justthegays.tv, the best free amateur gay porn and OnlyFans streaming site of 2026",
                  "thumbnailUrl": "https://cdn.gff.network/site/thumbnails/2026/10/alphabottomx.jpg",
                  "uploadDate": "2026-10-24T03:48:48.416Z",
                  "actor": [
                    {"@type": "Person", "name": "AlphaBottom"},
                    {"@type": "Person", "name": "Big Rod"}
                  ]
                }
                </script>
                <meta property="og:title" content="AlphaBottomX gets double penetrated by Gael Riok and Big Rod - gay porn, OnlyFans &amp; nude videos | JustTheGays" />
            </head>
            <body>
                <script>
                    __sveltekit_1967x15 = {
                        data: [{type:"data",data:{}},{type:"data",data:{video:{id:"1792806-cp2l",slug:"alphabottomx-gets-double-penetrated-by-gael-riok-and-big-rod-pxeg5",title:"AlphaBottomX gets double penetrated by Gael Riok and Big Rod",jtg_title:"AlphaBottomX gets double penetrated by Gael Riok and Big Rod",upload_date:"2026-10-24T03:48:48.416Z",categories:[{id:"anal",name:"Anal"},{id:"bareback",name:"Bareback"},{id:"group",name:"Group"}],performers:[{id:"alphabottom",name:"AlphaBottom",slug:"alphabottom-101"},{id:"big-rod",name:"Big Rod",slug:"big-rod-23"},{id:"gael-riok",name:"Gael Riok",slug:"gael-riok-100"}]},inQuickies:false,related:[]}}]
                    };
                </script>
            </body>
            </html>
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(pageUrl, sampleHtml);

        var extension = new JustTheGaysTvScraperExtension();
        await extension.InitializeAsync(harness.Services);

        var scraped = await extension.ScrapeVideoAsync(
            new ScraperRequest<VideoScrapeInput>(
                JustTheGaysTvScraperExtension.VideoScraperId,
                new VideoScrapeInput { Url = pageUrl },
                new ScraperPermissions(["justthegays.tv"])),
            CancellationToken.None);

        Assert.NotNull(scraped);
        Assert.Equal("AlphaBottomX gets double penetrated by Gael Riok and Big Rod", scraped.Title);
        Assert.Equal("pxeg5", scraped.Code);
        Assert.Equal("2026-10-24", scraped.Date);
        Assert.Equal("JustTheGays", scraped.StudioName);
        Assert.Equal("https://cdn.gff.network/site/thumbnails/2026/10/alphabottomx.jpg", scraped.ImageUrl);
        Assert.Equal(["AlphaBottom", "Big Rod", "Gael Riok"], scraped.PerformerNames);
        Assert.Equal(["Anal", "Bareback", "Group"], scraped.TagNames);
        Assert.Equal([pageUrl], scraped.Urls);
    }

    [Fact]
    public async Task SearchVideosAsync_ReturnsCandidateVideos()
    {
        const string searchUrl = "https://justthegays.tv/search?q=Alejandro";
        const string searchHtml = """
            <!doctype html>
            <html>
            <head>
                <script type="application/ld+json">
                {
                  "@context": "https://schema.org",
                  "@type": "SearchResultsPage",
                  "mainEntity": {
                    "@type": "ItemList",
                    "itemListElement": [
                      {
                        "@type": "ListItem",
                        "position": 1,
                        "item": {
                          "@type": "VideoObject",
                          "name": "Alejandro Belmont Impales A Hole",
                          "url": "https://justthegays.tv/video/alejandro-belmont-impales-a-hole-818",
                          "thumbnailUrl": "/thumbnails/alejandro-818.jpg",
                          "uploadDate": "2024-04-18T14:22:00Z",
                          "description": "Watch Alejandro Belmont impale a hole in this hot amateur scene. Find it here on JustTheGays."
                        }
                      }
                    ]
                  }
                }
                </script>
            </head>
            <body></body>
            </html>
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(searchUrl, searchHtml);

        var extension = new JustTheGaysTvScraperExtension();
        await extension.InitializeAsync(harness.Services);

        var results = await extension.SearchVideosAsync(
            new ScraperRequest<string>(
                JustTheGaysTvScraperExtension.VideoScraperId,
                "Alejandro",
                new ScraperPermissions(["justthegays.tv"])),
            CancellationToken.None);

        Assert.Single(results);
        var item = results[0];
        Assert.Equal("Alejandro Belmont Impales A Hole", item.Title);
        Assert.Equal("818", item.Code);
        Assert.Equal("2024-04-18", item.Date);
        Assert.Equal("https://justthegays.tv/video/alejandro-belmont-impales-a-hole-818", item.Urls[0]);
        Assert.Equal("https://static.jtg.network/thumbnails/alejandro-818.jpg", item.ImageUrl);
    }

    [Fact]
    public async Task ScrapePerformerAsync_ExtractsPerformerDetails()
    {
        const string performerUrl = "https://justthegays.tv/performer/alejandro-hernandez-alejandrobelmont-53";
        const string sampleHtml = """
            <!doctype html>
            <html>
            <head>
                <script type="application/ld+json">
                {
                  "@context": "https://schema.org",
                  "@type": "Person",
                  "name": "Alejandro Belmont",
                  "description": "Hot latin performer and amateur creator.",
                  "image": "https://cdn.gff.network/site/performers/alejandro.jpg"
                }
                </script>
            </head>
            <body></body>
            </html>
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(performerUrl, sampleHtml);

        var extension = new JustTheGaysTvScraperExtension();
        await extension.InitializeAsync(harness.Services);

        var scraped = await extension.ScrapePerformerAsync(
            new ScraperRequest<PerformerScrapeInput>(
                JustTheGaysTvScraperExtension.PerformerScraperId,
                new PerformerScrapeInput { Url = performerUrl },
                new ScraperPermissions(["justthegays.tv"])),
            CancellationToken.None);

        Assert.NotNull(scraped);
        Assert.Equal("Alejandro Belmont", scraped.Name);
        Assert.Equal("Male", scraped.Gender);
        Assert.Equal("Hot latin performer and amateur creator.", scraped.Details);
        Assert.Equal("https://cdn.gff.network/site/performers/alejandro.jpg", scraped.ImageUrl);
        Assert.Equal([performerUrl], scraped.Urls);
    }

    [Fact]
    public async Task ScrapeVideoAsync_DoesNotIncludeFooterOrSidebarPerformers()
    {
        const string pageUrl = "https://justthegays.tv/video/romeo-twink-hot-threesome-fuck-with-valentinoboy-and-eliastwink-78";
        const string sampleHtml = """
            <!doctype html>
            <html lang="en">
            <head>
                <script type="application/ld+json">
                {
                  "@context": "https://schema.org",
                  "@type": "VideoObject",
                  "name": "Romeo Twink – Hot threesome fuck with ValentinoBoy and elias.twink",
                  "description": "Watch elias.twink, Romeo Twink and ValentinoBoy.",
                  "thumbnailUrl": "https://cdn.gff.network/thumbnails/romeo-twink.jpg",
                  "uploadDate": "2024-06-06T17:00:22.327Z",
                  "actor": [
                    {"@type": "Person", "name": "elias.twink"},
                    {"@type": "Person", "name": "Romeo Twink"},
                    {"@type": "Person", "name": "ValentinoBoy"}
                  ]
                }
                </script>
            </head>
            <body>
                <span class="category performer-with-follow"><a href="/performer/elias-twink-1">elias.twink</a></span>
                <span class="category performer-with-follow"><a href="/performer/romeo-twink-2">Romeo Twink</a></span>
                <span class="category performer-with-follow"><a href="/performer/valentinoboy-3">ValentinoBoy</a></span>

                <div class="cloudcat">
                    <span class="cloudcat"><a href="/performer/braden-sherota-1">Braden Sherota</a></span>
                    <span class="cloudcat"><a href="/performer/ten-inch-top-2">TenInchTopXXX</a></span>
                    <span class="cloudcat"><a href="/performer/malik-delgaty-3">Malik Delgaty</a></span>
                    <span class="cloudcat"><a href="/performer/svandylove-4">SvandyLove</a></span>
                    <span class="cloudcat"><a href="/performer/drake-von-5">Drake Von</a></span>
                    <span class="cloudcat"><a href="/performer/austin-wolf-6">Austin Wolf</a></span>
                    <span class="cloudcat"><a href="/performer/reno-gold-7">Reno Gold</a></span>
                </div>
                <footer>
                    <a href="/performer/footer-performer-1">Footer Model 1</a>
                    <a href="/performer/footer-performer-2">Footer Model 2</a>
                </footer>
            </body>
            </html>
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(pageUrl, sampleHtml);

        var extension = new JustTheGaysTvScraperExtension();
        await extension.InitializeAsync(harness.Services);

        var scraped = await extension.ScrapeVideoAsync(
            new ScraperRequest<VideoScrapeInput>(
                JustTheGaysTvScraperExtension.VideoScraperId,
                new VideoScrapeInput { Url = pageUrl },
                new ScraperPermissions(["justthegays.tv"])),
            CancellationToken.None);

        Assert.NotNull(scraped);
        Assert.Equal(["elias.twink", "Romeo Twink", "ValentinoBoy"], scraped.PerformerNames);
        Assert.DoesNotContain("Braden Sherota", scraped.PerformerNames);
        Assert.DoesNotContain("Austin Wolf", scraped.PerformerNames);
        Assert.DoesNotContain("Footer Model 1", scraped.PerformerNames);
    }

    [Fact]
    public async Task ScrapeVideoAsync_UsesDomFallbackWhenJsonLdAndBootstrapMissing()
    {
        const string pageUrl = "https://justthegays.tv/video/sample-dom-scene-12345";
        const string sampleHtml = """
            <!doctype html>
            <html lang="en">
            <head>
                <title>Sample DOM Scene - gay porn | JustTheGays</title>
                <meta property="og:description" content="Hot scene synopsis." />
            </head>
            <body>
                <span class="category performer-with-follow"><a href="/performer/solo-performer-1">Solo Performer</a></span>
                <span class="category"><a href="/p6927/category/bareback">Bareback</a></span>

                <div class="cloudcat">
                    <span class="cloudcat"><a href="/performer/random-tagcloud-performer">Random Model</a></span>
                </div>
            </body>
            </html>
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(pageUrl, sampleHtml);

        var extension = new JustTheGaysTvScraperExtension();
        await extension.InitializeAsync(harness.Services);

        var scraped = await extension.ScrapeVideoAsync(
            new ScraperRequest<VideoScrapeInput>(
                JustTheGaysTvScraperExtension.VideoScraperId,
                new VideoScrapeInput { Url = pageUrl },
                new ScraperPermissions(["justthegays.tv"])),
            CancellationToken.None);

        Assert.NotNull(scraped);
        Assert.Equal(["Solo Performer"], scraped.PerformerNames);
        Assert.Equal(["Bareback"], scraped.TagNames);
        Assert.DoesNotContain("Random Model", scraped.PerformerNames);
    }

    [Fact]
    public async Task ScrapeVideoAsync_ClipWithBootstrapPerformersAndCategories_ExtractsFullMetadata()
    {
        const string pageUrl = "https://justthegays.tv/p6916/clip/9mxPTAL3qskf";
        const string clipHtml = """
            <!doctype html>
            <html>
            <head>
                <script type="application/ld+json">
                {
                  "@context": "https://schema.org",
                  "@type": "VideoObject",
                  "name": "Mattstandingjerk",
                  "description": "Get off while streaming Matt Dubbe in the sexy new video \"Mattstandingjerk\". This video has plenty of wild Solo action that will make you hard and horny. Find it here on JustTheGays - justthegays.tv, the best free amateur gay porn and OnlyFans streaming site of 2026",
                  "thumbnailUrl": "https://cdn.gff.network/019e29e2/clips/2026-08/9mxPTAL3qskf.jpg",
                  "uploadDate": "2026-08-24T03:01:49.934Z",
                  "duration": "PT12S",
                  "contentUrl": "https://cdn.gff.network/019e29e2/clips/2026-08/9mxPTAL3qskf.mp4"
                }
                </script>
            </head>
            <body>
                <script>
                    kit.start(app, element, { data: [{}, {data:{clip:{id:"9mxPTAL3qskf",title:"Mattstandingjerk",url:"https://cdn.gff.network/019e29e2/clips/2026-08/9mxPTAL3qskf.mp4",duration:12.12,readyAt:"2026-08-24T03:01:49.934Z",performers:[{id:"matt-dubbe",name:"Matt Dubbe",slug:"matt-dubbe-225"}],categories:[{id:"solo",name:"Solo"},{id:"jerk-off",name:"Jerk Off"}]},siblings:[],pindex:"p6916"}}] });
                </script>
            </body>
            </html>
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(pageUrl, clipHtml);

        var extension = new JustTheGaysTvScraperExtension();
        await extension.InitializeAsync(harness.Services);

        var scraped = await extension.ScrapeVideoAsync(
            new ScraperRequest<VideoScrapeInput>(
                JustTheGaysTvScraperExtension.VideoScraperId,
                new VideoScrapeInput { Url = pageUrl },
                new ScraperPermissions(["justthegays.tv"])),
            CancellationToken.None);

        Assert.NotNull(scraped);
        Assert.Equal("Mattstandingjerk", scraped.Title);
        Assert.Equal("9mxPTAL3qskf", scraped.Code);
        Assert.Equal("2026-08-24", scraped.Date);
        Assert.Equal(["Matt Dubbe"], scraped.PerformerNames);
        Assert.Equal(["Solo", "Jerk Off"], scraped.TagNames);
        Assert.DoesNotContain("Get off while streaming", scraped.Details ?? string.Empty);
    }

    [Fact]
    public async Task SearchVideosAsync_EnrichesResultsWithSvelteSearchData()
    {
        const string searchUrl = "https://justthegays.tv/search?q=alex";
        const string searchHtml = """
            <!doctype html>
            <html>
            <head>
                <script type="application/ld+json">
                {
                  "@context": "https://schema.org",
                  "@type": "SearchResultsPage",
                  "mainEntity": {
                    "@type": "ItemList",
                    "itemListElement": [
                      {
                        "@type": "ListItem",
                        "position": 1,
                        "item": {
                          "@type": "VideoObject",
                          "name": "Alex Kof fucked by JJ Knight",
                          "url": "https://justthegays.tv/video/alex-kof-fucked-by-jj-knight-mlfud",
                          "thumbnailUrl": "https://cdn.gff.network/thumbnails/alex-kof.jpg",
                          "uploadDate": "2026-07-14T22:05:33.851Z",
                          "description": "Hot scene"
                        }
                      }
                    ]
                  }
                }
                </script>
            </head>
            <body>
                <script>
                    videos:[{id:"123",slug:"alex-kof-fucked-by-jj-knight-mlfud",title:"Alex Kof – fucked by JJ Knight",jtg_title:"Alex Kof fucked by JJ Knight",thumbnail:"2026/07/alex.jpg",upload_date:"2026-07-14T22:05:33.851Z",category_names:["Anal","Bareback","Muscle"],performer_names:["Alex Kof","JJ Knight"]}],currentPage:1
                </script>
            </body>
            </html>
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(searchUrl, searchHtml);

        var extension = new JustTheGaysTvScraperExtension();
        await extension.InitializeAsync(harness.Services);

        var results = await extension.SearchVideosAsync(
            new ScraperRequest<string>(
                JustTheGaysTvScraperExtension.VideoScraperId,
                "alex",
                new ScraperPermissions(["justthegays.tv"])),
            CancellationToken.None);

        Assert.Single(results);
        var first = results[0];
        Assert.Equal("Alex Kof fucked by JJ Knight", first.Title);
        Assert.Equal("mlfud", first.Code);
        Assert.Equal(["Alex Kof", "JJ Knight"], first.PerformerNames);
        Assert.Equal(["Anal", "Bareback", "Muscle"], first.TagNames);
    }

    [Fact]
    public async Task SearchVideosAsync_SvelteOnly_CapsRanksFiltersUnknownResolvesCdnAndPreCaches()
    {
        const string query = "Jock bodybuilder shows off and jerks off";
        const string searchUrl = "https://justthegays.tv/search?q=Jock%20bodybuilder%20shows%20off%20and%20jerks%20off";
        var svelteItems = new List<string>();
        for (var i = 1; i <= 14; i++)
        {
            var perf = i == 1 ? "\"unknown\",\"Valid Performer\"" : "\"unknown\"";
            svelteItems.Add(
                $"{{id:\"id-{i}\",slug:\"unrelated-video-{i}-abc{i:00}\",title:\"Unrelated Video {i}\",jtg_title:\"Unrelated Video {i}\",thumbnail:\"2026/06/unrelated-{i}.avif\",upload_date:\"2026-06-01T00:00:00Z\",category_names:[\"Solo\"],performer_names:[{perf}]}}");
        }
        svelteItems.Add(
            "{id:\"id-match\",slug:\"jock-bodybuilder-shows-off-and-jerks-off-desae\",title:\"Jock bodybuilder shows off and jerks off\",jtg_title:\"Jock bodybuilder shows off and jerks off\",thumbnail:\"2026/06/jock-desae.avif\",upload_date:\"2026-06-21T05:55:08.56Z\",category_names:[\"Compilation\",\"Muscle\"],performer_names:[\"unknown\",\"Marco Rios\"]}");

        var searchHtml = $"""
            <!doctype html>
            <html>
            <body>
                <img src="https://cdn.gff.network/019e29e2-b76a-7285-88b5-d929640e5166/thumbnails/2026/06/jock-desae-card.jpg" />
                <script>
                    videos:[{string.Join(",", svelteItems)}],currentPage:1
                </script>
            </body>
            </html>
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(searchUrl, searchHtml);

        var extension = new JustTheGaysTvScraperExtension();
        await extension.InitializeAsync(harness.Services);

        var results = await extension.SearchVideosAsync(
            new ScraperRequest<string>(
                JustTheGaysTvScraperExtension.VideoScraperId,
                query,
                new ScraperPermissions(["justthegays.tv"])),
            CancellationToken.None);

        Assert.Equal(JustTheGaysTvScraperExtension.MaxSearchResults, results.Count);
        var best = results[0];
        Assert.Equal("Jock bodybuilder shows off and jerks off", best.Title);
        Assert.Equal("desae", best.Code);
        Assert.Equal("2026-06-21", best.Date);
        Assert.Equal(["Marco Rios"], best.PerformerNames);
        Assert.Equal(["Compilation", "Muscle"], best.TagNames);
        Assert.Equal("https://cdn.gff.network/019e29e2-b76a-7285-88b5-d929640e5166/thumbnails/2026/06/jock-desae.jpg", best.ImageUrl);
        Assert.All(results, r => Assert.DoesNotContain("unknown", r.PerformerNames, StringComparer.OrdinalIgnoreCase));

        // EnrichNameSearchCandidatesAsync calls ScrapeVideoAsync immediately after SearchVideosAsync;
        // verify it hits the pre-populated cache without making any extra HTTP request (video URL is not mapped).
        var enriched = await extension.ScrapeVideoAsync(
            new ScraperRequest<VideoScrapeInput>(
                JustTheGaysTvScraperExtension.VideoScraperId,
                new VideoScrapeInput { Url = best.Urls[0] },
                new ScraperPermissions(["justthegays.tv"])),
            CancellationToken.None);

        Assert.NotNull(enriched);
        Assert.Equal(best.Title, enriched.Title);
        Assert.Equal(best.PerformerNames, enriched.PerformerNames);
        Assert.Equal(best.ImageUrl, enriched.ImageUrl);
    }

    [Fact]
    public async Task SearchVideosAsync_CleansSitePrefixAndSuffixFromQuery()
    {
        const string expectedUrl = "https://justthegays.tv/search?q=Luke25%20deepthroats%20huge%20dildo";
        const string searchHtml = """
            <!doctype html>
            <html><body>
            <script>
                videos:[{id:"1",slug:"luke25-deepthroats-huge-dildo-abc12",title:"Luke25 deepthroats huge dildo",jtg_title:"Luke25 deepthroats huge dildo",thumbnail:"2026/06/luke.avif",upload_date:"2026-06-10T00:00:00Z",category_names:["Oral"],performer_names:["Luke25"]}],currentPage:1
            </script>
            </body></html>
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(expectedUrl, searchHtml);

        var extension = new JustTheGaysTvScraperExtension();
        await extension.InitializeAsync(harness.Services);

        var results = await extension.SearchVideosAsync(
            new ScraperRequest<string>(
                JustTheGaysTvScraperExtension.VideoScraperId,
                "justthegays.tv — Luke25 deepthroats huge dildo - gay porn, OnlyFans & nude videos | JustTheGays",
                new ScraperPermissions(["justthegays.tv"])),
            CancellationToken.None);

        Assert.Single(results);
        Assert.Equal("Luke25 deepthroats huge dildo", results[0].Title);
    }

    [Fact]
    public async Task ScrapeVideoAsync_StripsExpandedBoilerplateDescriptions()
    {
        const string pageUrl = "https://justthegays.tv/video/jock-bodybuilder-desae";
        const string html = """
            <!doctype html>
            <html>
            <head>
                <script type="application/ld+json">
                {
                  "@context": "https://schema.org",
                  "@type": "VideoObject",
                  "name": "Jock bodybuilder",
                  "description": "Make a mess while watching sexy gay studs in the hot new video \"Jock bodybuilder\". This video has plenty of incredible Compilation and Muscle action that will get you excited. Find it here on JustTheGays - justthegays.tv",
                  "uploadDate": "2026-06-21T05:55:08.560Z"
                }
                </script>
            </head>
            <body></body>
            </html>
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(pageUrl, html);

        var extension = new JustTheGaysTvScraperExtension();
        await extension.InitializeAsync(harness.Services);

        var parsed = await extension.ScrapeVideoAsync(
            new ScraperRequest<VideoScrapeInput>(
                JustTheGaysTvScraperExtension.VideoScraperId,
                new VideoScrapeInput { Url = pageUrl },
                new ScraperPermissions(["justthegays.tv"])),
            CancellationToken.None);

        Assert.NotNull(parsed);
        Assert.Null(parsed.Details);
    }

    [Fact]
    public async Task ScrapeVideoAsync_StripsPassionateAndStreamBoilerplateDescriptions()
    {
        const string pageUrl = "https://justthegays.tv/video/sean-ford-and-arlo-caputo-u43w0";
        const string html = """
            <!doctype html>
            <html>
            <head>
                <script type="application/ld+json">
                {
                  "@context": "https://schema.org",
                  "@type": "VideoObject",
                  "name": "Sean Ford and Arlo Caputo",
                  "description": "Stream Sean Ford and Arlo Caputo in the sexy new video \"Sean Ford and Arlo Caputo\". This video has plenty of passionate Anal, Bareback and Young & Twink action that will help you lose a load. Find it here on JustTheGays - justthegays.tv",
                  "uploadDate": "2026-12-25T05:55:08.560Z"
                }
                </script>
            </head>
            <body></body>
            </html>
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(pageUrl, html);

        var extension = new JustTheGaysTvScraperExtension();
        await extension.InitializeAsync(harness.Services);

        var parsed = await extension.ScrapeVideoAsync(
            new ScraperRequest<VideoScrapeInput>(
                JustTheGaysTvScraperExtension.VideoScraperId,
                new VideoScrapeInput { Url = pageUrl },
                new ScraperPermissions(["justthegays.tv"])),
            CancellationToken.None);

        Assert.NotNull(parsed);
        Assert.Null(parsed.Details);
    }

    [Fact]
    public async Task ScrapeVideoAsync_ScansAllInputUrlsAndCanonicalizesPlaylistWatchUrl()
    {
        const string playlistWatchUrl = "https://justthegays.tv/playlists/12627-102/watch/target-scene-abc12";
        const string canonicalUrl = "https://justthegays.tv/video/target-scene-abc12";
        const string html = """
            <!doctype html>
            <html>
            <head>
                <script type="application/ld+json">
                {
                  "@context": "https://schema.org",
                  "@type": "VideoObject",
                  "name": "Target Scene",
                  "uploadDate": "2026-12-25T00:00:00Z"
                }
                </script>
            </head>
            <body></body>
            </html>
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(canonicalUrl, html);

        var extension = new JustTheGaysTvScraperExtension();
        await extension.InitializeAsync(harness.Services);

        var scraped = await extension.ScrapeVideoAsync(
            new ScraperRequest<VideoScrapeInput>(
                JustTheGaysTvScraperExtension.VideoScraperId,
                new VideoScrapeInput
                {
                    Urls = ["https://justthegays.com/video/12345-other/", playlistWatchUrl]
                },
                new ScraperPermissions(["justthegays.tv"])),
            CancellationToken.None);

        Assert.NotNull(scraped);
        Assert.Equal("Target Scene", scraped.Title);
        Assert.Equal([canonicalUrl], scraped.Urls);
    }

    [Fact]
    public async Task SearchVideosAsync_MatchesSvelteMetadataBySlugWhenShortSuffixCollides()
    {
        const string searchUrl = "https://justthegays.tv/search?q=collision";
        const string searchHtml = """
            <!doctype html>
            <html>
            <head>
                <script type="application/ld+json">
                {
                  "@context": "https://schema.org",
                  "@type": "SearchResultsPage",
                  "mainEntity": {
                    "@type": "ItemList",
                    "itemListElement": [
                      {
                        "@type": "ListItem",
                        "position": 1,
                        "item": {
                          "@type": "VideoObject",
                          "name": "Collision Scene One",
                          "url": "https://justthegays.tv/video/collision-scene-one-52",
                          "uploadDate": "2026-07-14T22:05:33.851Z"
                        }
                      },
                      {
                        "@type": "ListItem",
                        "position": 2,
                        "item": {
                          "@type": "VideoObject",
                          "name": "Collision Scene Two",
                          "url": "https://justthegays.tv/video/collision-scene-two-52",
                          "uploadDate": "2026-07-15T22:05:33.851Z"
                        }
                      }
                    ]
                  }
                }
                </script>
            </head>
            <body>
                <script>
                    videos:[{id:"1",slug:"collision-scene-one-52",title:"Collision Scene One",jtg_title:"Collision Scene One",thumbnail:"2026/07/one.jpg",upload_date:"2026-07-14T22:05:33.851Z",category_names:["Anal"],performer_names:["Alpha One"]},{id:"2",slug:"collision-scene-two-52",title:"Collision Scene Two",jtg_title:"Collision Scene Two",thumbnail:"2026/07/two.jpg",upload_date:"2026-07-15T22:05:33.851Z",category_names:["Oral"],performer_names:["Beta Two"]}],currentPage:1
                </script>
            </body>
            </html>
            """;

        using var harness = new FakeDownloaderHost()
            .MapHtml(searchUrl, searchHtml);

        var extension = new JustTheGaysTvScraperExtension();
        await extension.InitializeAsync(harness.Services);

        var results = await extension.SearchVideosAsync(
            new ScraperRequest<string>(
                JustTheGaysTvScraperExtension.VideoScraperId,
                "collision",
                new ScraperPermissions(["justthegays.tv"])),
            CancellationToken.None);

        Assert.Equal(2, results.Count);
        var one = Assert.Single(results, r => r.Urls[0].EndsWith("collision-scene-one-52", StringComparison.Ordinal));
        var two = Assert.Single(results, r => r.Urls[0].EndsWith("collision-scene-two-52", StringComparison.Ordinal));
        Assert.Equal(["Alpha One"], one.PerformerNames);
        Assert.Equal(["Anal"], one.TagNames);
        Assert.Equal(["Beta Two"], two.PerformerNames);
        Assert.Equal(["Oral"], two.TagNames);
    }
}
