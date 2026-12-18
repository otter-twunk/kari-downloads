using System.Net;
using System.Text;
using BatchDownloader;
using Cove.Core.DTOs;
using Cove.Core.Interfaces;
using Cove.Plugins;
using Xunit;

namespace KariDownloads.Tests;

[Collection("HostPacer")]
public sealed class SavedLinksTests
{
    private sealed class MemoryExtensionStore : IExtensionStore
    {
        private readonly Dictionary<string, string> _data = new(StringComparer.Ordinal);
        public Task<string?> GetAsync(string key, CancellationToken ct = default)
            => Task.FromResult(_data.TryGetValue(key, out var v) ? v : null);
        public Task SetAsync(string key, string value, CancellationToken ct = default)
        {
            _data[key] = value;
            return Task.CompletedTask;
        }
        public Task DeleteAsync(string key, CancellationToken ct = default)
        {
            _data.Remove(key);
            return Task.CompletedTask;
        }
        public Task<Dictionary<string, string>> GetAllAsync(CancellationToken ct = default)
            => Task.FromResult(new Dictionary<string, string>(_data));
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    private sealed class FakeDownloaderService : IDownloaderService
    {
        public Func<string, IReadOnlyList<DownloaderMatchDto>> OnMatch { get; set; } = _ => [];
        public Func<DownloaderImportRequest, CancellationToken, Task<DownloaderImportResult?>>? OnDownload { get; set; }

        public Task<IReadOnlyList<DownloaderMatchDto>> MatchUrlAsync(string url, CancellationToken ct = default)
            => Task.FromResult(OnMatch(url));

        public async Task<DownloaderImportResult?> DownloadAndImportAsync(
            DownloaderImportRequest request,
            Cove.Core.Interfaces.IJobProgress? progress = null,
            CancellationToken ct = default)
        {
            if (OnDownload != null)
                return await OnDownload(request, ct);
            return new DownloaderImportResult("/library/video.mp4", 100);
        }
    }

    [Fact]
    public async Task LinkMetadataFetcher_ExtractsOpenGraphAndBlocksPrivateIps()
    {
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                <html>
                  <head>
                    <title>Fallback Title</title>
                    <meta property="og:title" content="Great Indie Clip" />
                    <meta property="og:description" content="Short preview description" />
                    <meta property="og:site_name" content="IndieTube" />
                    <meta property="og:image" content="/thumb.jpg" />
                  </head>
                </html>
                """, Encoding.UTF8, "text/html"),
        });

        using var fetcher = new LinkMetadataFetcher(handler, skipDnsCheck: true);
        var meta = await fetcher.FetchAsync("https://indietube.example/watch/abc", CancellationToken.None);

        Assert.Equal("Fetched", meta.Status);
        Assert.Equal("Great Indie Clip", meta.Title);
        Assert.Equal("Short preview description", meta.Description);
        Assert.Equal("IndieTube", meta.SourceSite);
        Assert.Equal("https://indietube.example/thumb.jpg", meta.ThumbnailUrl);

        var blockedLoopback = await fetcher.FetchAsync("http://127.0.0.1:8099/secret", CancellationToken.None);
        Assert.Equal("Blocked", blockedLoopback.Status);

        var blockedPrivate = await fetcher.FetchAsync("http://192.168.1.50/admin", CancellationToken.None);
        Assert.Equal("Blocked", blockedPrivate.Status);
    }

    [Theory]
    [InlineData("http://127.0.0.1:8099/internal")]
    [InlineData("http://10.0.0.1/router")]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    public async Task LinkMetadataFetcher_BlocksRedirectsToPrivateOrLoopbackAddresses(string redirectTarget)
    {
        var handler = new StubHttpHandler(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.Redirect);
            resp.Headers.Location = new Uri(redirectTarget);
            return resp;
        });

        using var fetcher = new LinkMetadataFetcher(handler, skipDnsCheck: true);
        var meta = await fetcher.FetchAsync("https://public.example/redirect", CancellationToken.None);

        Assert.Equal("Blocked", meta.Status);
    }

    [Fact]
    public void ParseXStatusUrl_CanonicalizesWrappersAndRejectsNonStatus()
    {
        var vx = LinkMetadataFetcher.ParseXStatusUrl("https://vxtwitter.com/someuser/status/1234567890?s=20");
        Assert.True(vx.IsXStatus);
        Assert.Equal("https://x.com/someuser/status/1234567890", vx.CanonicalUrl);
        Assert.Equal("someuser", vx.Handle);
        Assert.Equal("1234567890", vx.StatusId);

        var profile = LinkMetadataFetcher.ParseXStatusUrl("https://x.com/someuser");
        Assert.False(profile.IsXStatus);
    }

    [Fact]
    public void CompanionForwardDetection_ParsesXArchiveHandoffMessage()
    {
        Assert.True(BatchDownloadQueueService.TryParseCompanionForwardMessage(
            "Forwarded to x-archive (batch b_9942); x-archive will archive and hand off to Cove automatically.",
            out var batchId));
        Assert.Equal("b_9942", batchId);

        Assert.False(BatchDownloadQueueService.TryParseCompanionForwardMessage("HTTP 500 Internal Server Error", out _));
    }

    [Fact]
    public async Task SavedLinksService_SavesSupportedUnsupportedAndXCompanion_PersistsFiltersAndReadds()
    {
        var store = new MemoryExtensionStore();
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<html><head><title>Unsupported Site Page</title></head></html>", Encoding.UTF8, "text/html"),
        });

        var downloader = new FakeDownloaderService
        {
            OnMatch = url =>
            {
                if (url.Contains("x.com/alice/status/999", StringComparison.OrdinalIgnoreCase))
                {
                    return [new DownloaderMatchDto(
                        "karinauts.downloaders.xcom.video",
                        "X / Twitter video",
                        "Video",
                        "https://x.com/alice/status/999",
                        Label: "Forward to x-archive (status 999)",
                        QualityOptions: [],
                        SourceUrl: "https://x.com/alice/status/999")];
                }
                if (url.Contains("supported.example/vid1", StringComparison.OrdinalIgnoreCase))
                {
                    return [new DownloaderMatchDto(
                        "karinauts.downloaders.sample",
                        "Sample Downloader",
                        "Video",
                        "https://supported.example/vid1",
                        Label: "Sample Video Title",
                        QualityOptions: [],
                        SourceUrl: "https://supported.example/vid1")];
                }
                return [];
            },
        };

        using var fetcher = new LinkMetadataFetcher(handler, skipDnsCheck: true);
        using var service = new SavedLinksService(fetcher);
        service.AttachStore(store);

        var addResult = await service.AddAsync(new SavedLinksAddRequest
        {
            RawText = """
                https://supported.example/vid1
                https://fxtwitter.com/alice/status/999?s=20
                https://noscraper.example/post/hello-world
                """,
            Tags = ["watch-later"],
            FetchMetadata = true,
        }, downloader, sp: null, CancellationToken.None);

        Assert.Equal(3, addResult.AddedCount);
        Assert.Equal(0, addResult.DuplicateCount);

        var supported = addResult.Added.Single(i => i.Domain == "supported.example");
        Assert.Equal("Supported", supported.DownloaderSupport);
        Assert.Equal("Sample Video Title", supported.Title);
        Assert.Null(supported.CompanionTarget);

        var xItem = addResult.Added.Single(i => i.Domain == "x.com");
        Assert.Equal("https://x.com/alice/status/999", xItem.Url);
        Assert.Equal("x-archive", xItem.CompanionTarget);
        Assert.Equal("Supported", xItem.DownloaderSupport);

        var unsupported = addResult.Added.Single(i => i.Domain == "noscraper.example");
        Assert.Equal("Unsupported", unsupported.DownloaderSupport);
        Assert.Equal("Unsupported Site Page", unsupported.Title);
        Assert.Equal("Link", unsupported.EntityType);

        // Reload in a fresh service instance to verify persistence in IExtensionStore
        using var reloaded = new SavedLinksService(new LinkMetadataFetcher(handler, skipDnsCheck: true));
        reloaded.AttachStore(store);

        var unsupportedPage = await reloaded.QueryAsync(new SavedLinksQuery { Support = "unsupported" });
        Assert.Equal(1, unsupportedPage.FilteredCount);
        Assert.Equal(unsupported.Id, unsupportedPage.Items[0].Id);

        var companionPage = await reloaded.QueryAsync(new SavedLinksQuery { Support = "companion" });
        Assert.Equal(1, companionPage.FilteredCount);
        Assert.Equal(xItem.Id, companionPage.Items[0].Id);

        // Re-add supported + companion + unsupported to queue: unsupported is skipped cleanly, others marked Queued
        var queueService = new BatchDownloadQueueService();
        queueService.AttachStore(store);
        queueService.AttachSavedLinks(reloaded);

        var enqueueRes = await reloaded.EnqueueAsync(
            new SavedLinksEnqueueRequest
            {
                Ids = [supported.Id, xItem.Id, unsupported.Id],
                AutoStart = false,
            },
            queueService,
            downloader,
            scopeFactory: null,
            jobService: null,
            CancellationToken.None);

        Assert.Equal(2, enqueueRes.QueuedCount);
        Assert.Equal(1, enqueueRes.SkippedCount);
        Assert.All(enqueueRes.Updated, u =>
        {
            Assert.Equal("Queued", u.Status);
            Assert.Equal(1, u.DownloadCount);
        });

        // Simulate x-archive companion handoff callback -> transitions saved X link to Forwarded
        var xQueueItem = enqueueRes.Queue!.Items.Single(q => q.Url == "https://x.com/alice/status/999");
        await reloaded.OnQueueItemForwardedAsync(xQueueItem, "batch-42", CancellationToken.None);

        var forwardedPage = await reloaded.QueryAsync(new SavedLinksQuery { Status = "Forwarded" });
        Assert.Single(forwardedPage.Items);
        Assert.Equal("batch-42", forwardedPage.Items[0].CompanionBatchId);

        // Recheck unsupported item after a new downloader becomes available
        downloader.OnMatch = url => url.Contains("noscraper.example", StringComparison.OrdinalIgnoreCase)
            ? [new DownloaderMatchDto("karinauts.downloaders.newsite", "New Site", "Video", url, Label: "Resolved Video", QualityOptions: [], SourceUrl: url)]
            : [];

        var recheck = await reloaded.RecheckAsync(new SavedLinksRecheckRequest { FetchMetadata = false }, downloader, sp: null);
        Assert.Equal(1, recheck.CheckedCount);
        Assert.Equal(1, recheck.NewlySupportedCount);
        Assert.Equal("Supported", recheck.Updated[0].DownloaderSupport);
    }
}
