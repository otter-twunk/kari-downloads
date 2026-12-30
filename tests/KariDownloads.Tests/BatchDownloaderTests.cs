using System.Text.Json;
using BatchDownloader;
using Cove.Core.DTOs;
using Cove.Core.Interfaces;
using Cove.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace KariDownloads.Tests;

[Collection("HostPacer")]
public sealed class BatchDownloaderTests
{
    [Fact]
    public void SelectPreferredMatch_PrefersMediaOverAlphabeticallyFirstWebPage()
    {
        var page = new DownloaderMatchDto("builtin.web-text-page/text", "Web page", "Text", "https://x.com/test/status/123", Label: null, QualityOptions: [], SourceUrl: null);
        var video = new DownloaderMatchDto("karinauts.downloaders.xcom.video", "X / Twitter video", "Video", page.NormalizedUrl, Label: null, QualityOptions: [], SourceUrl: null);
        Assert.Same(video, BatchDownloaderExtension.SelectPreferredMatch([page, video]));
        Assert.Same(page, BatchDownloaderExtension.SelectPreferredMatch([page]));
        Assert.Null(BatchDownloaderExtension.SelectPreferredMatch([]));
    }
    private static string GetManifestPath()
    {
        return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "extensions", "BatchDownloader", "extension.json"));
    }

    private static BatchDownloaderExtension CreateExtension()
    {
        var manifestPath = GetManifestPath();
        var json = File.ReadAllText(manifestPath);
        var manifest = JsonSerializer.Deserialize<ExtensionManifestFile>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        var extension = new BatchDownloaderExtension();
        ((IManifestAware)extension).ApplyManifest(manifest);
        return extension;
    }

    [Fact]
    public void GetUIManifest_RegistersBatchDownloadSidebarPage()
    {
        var extension = CreateExtension();
        var manifest = extension.GetUIManifest();

        Assert.NotNull(manifest);
        Assert.Equal("v1", manifest.FrontendRuntimeVersion);

        var page = Assert.Single(manifest.Pages);
        Assert.Equal("batch-download", page.Route);
        Assert.Equal("Paste & Download", page.Label);
        Assert.Equal("BatchDownloadPage", page.ComponentName);
        Assert.Equal("download", page.Icon);
        Assert.True(page.ShowInNav);
        Assert.Equal(45, page.NavOrder);
    }

    [Fact]
    public void ExtensionManifest_JsonIsValidAndMatchesCatalog()
    {
        var manifestPath = GetManifestPath();
        Assert.True(File.Exists(manifestPath), $"Manifest missing at {manifestPath}");

        var json = File.ReadAllText(manifestPath);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal("karinauts.tools.batch-downloader", root.GetProperty("id").GetString());
        Assert.Equal("Batch URL Downloader", root.GetProperty("name").GetString());
        Assert.Equal("0.1.25", root.GetProperty("version").GetString());
        Assert.Equal("BatchDownloader.dll", root.GetProperty("entryDll").GetString());
        Assert.Equal("dist/bundle.js", root.GetProperty("jsBundle").GetString());
        Assert.Equal("dist/bundle.css", root.GetProperty("cssBundle").GetString());
        Assert.Equal("1.8.0", root.GetProperty("minCoveVersion").GetString());

        var categories = root.GetProperty("categories").EnumerateArray().Select(c => c.GetString()).ToList();
        Assert.Contains("ui", categories);
        Assert.Contains("tools", categories);
        Assert.Contains("content-management", categories);
    }

    [Fact]
    public void Extension_Implements_IApiExtension_And_IStatefulExtension()
    {
        var extension = CreateExtension();
        Assert.IsAssignableFrom<IApiExtension>(extension);
        Assert.IsAssignableFrom<IStatefulExtension>(extension);
    }

    [Fact]
    public void ExtractUrls_ParsesAndDeduplicatesUrlsCorrectly()
    {
        const string rawText = """
            Here are some links from iOS:
            https://site.com/video1,
            [Markdown Link](https://site.com/video2)
            Check out https://site.com/video1 again.
            Also an invalid one: not_a_url and ftp://unsupported.com
            """;

        var explicitUrls = new[] { "https://site.com/video3", "https://site.com/video1" };

        var extracted = BatchDownloaderExtension.ExtractUrls(rawText, explicitUrls);

        Assert.Equal(3, extracted.Count);
        Assert.Contains("https://site.com/video1", extracted);
        Assert.Contains("https://site.com/video2", extracted);
        Assert.Contains("https://site.com/video3", extracted);
    }

    [Fact]
    public async Task QueueService_SupportsAppendSkipPauseAndFinishAfterCurrent()
    {
        var store = new InMemoryExtensionStore();
        var downloaderService = new ControlledDownloaderService();
        var scopeFactory = new FakeExtensionScopeFactory(downloaderService);

        var queueService = new BatchDownloadQueueService();
        queueService.AttachStore(store);

        // 1. Enqueue 2 items in paused mode (AutoStart = false)
        var res1 = await queueService.EnqueueAsync(
            new BatchQueueApiRequest
            {
                Urls = ["https://site.com/v1", "https://site.com/v2"],
                AutoStart = false,
            },
            downloaderService,
            scopeFactory: null,
            jobService: null);

        Assert.Equal(2, res1.QueuedCount);
        Assert.Equal(2, res1.Queue.PendingCount);

        // 2. Append a 3rd item to the persistent queue
        var res2 = await queueService.EnqueueAsync(
            new BatchQueueApiRequest
            {
                Urls = ["https://site.com/v3"],
                AutoStart = false,
            },
            downloaderService,
            scopeFactory: null,
            jobService: null);

        Assert.Equal(1, res2.QueuedCount);
        Assert.Equal(3, res2.Queue.TotalCount);

        // 3. Skip the 2nd item while pending
        var secondId = res2.Queue.Items[1].Id;
        var afterSkip = await queueService.SkipItemAsync(secondId);
        Assert.Equal("Skipped", afterSkip.Items[1].Status);
        Assert.Equal(2, afterSkip.PendingCount);
        Assert.Equal(1, afterSkip.SkippedCount);

        // 4. Start processing item #1 and enable "Finish After Current Job" while item #1 is running
        var gate1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        downloaderService.OnDownload = async (req, ct) =>
        {
            if (req.Url == "https://site.com/v1")
            {
                started1.TrySetResult();
                await gate1.Task.WaitAsync(ct);
            }
            return new DownloaderImportResult($"/library/{Path.GetFileName(req.Url)}.mp4", 501);
        };

        await queueService.ResumeAsync();
        var loopTask = queueService.RunQueueProcessorLoopAsync(scopeFactory, null, CancellationToken.None);

        await started1.Task;
        var drainState = await queueService.SetFinishAfterCurrentAsync(true);
        Assert.True(drainState.FinishAfterCurrent);

        // Release item #1 -> it should finish to Completed, and queue should pause BEFORE starting item #3
        gate1.SetResult();
        await loopTask;

        var afterDrain = await queueService.GetStateAsync();
        Assert.Equal("Paused", afterDrain.RunnerStatus);
        Assert.False(afterDrain.FinishAfterCurrent);
        Assert.Equal("Completed", afterDrain.Items[0].Status);
        Assert.Equal("Skipped", afterDrain.Items[1].Status);
        Assert.Equal("Pending", afterDrain.Items[2].Status);

        // 5. Resume queue to process remaining item #3, then Pause mid-download -> returns item #3 to Pending
        var gate3 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started3 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        downloaderService.OnDownload = async (req, ct) =>
        {
            started3.TrySetResult();
            await gate3.Task.WaitAsync(ct);
            return new DownloaderImportResult("/library/v3.mp4", 503);
        };

        await queueService.ResumeAsync();
        var loopTask2 = queueService.RunQueueProcessorLoopAsync(scopeFactory, null, CancellationToken.None);
        await started3.Task;

        var pausedMidFlight = await queueService.PauseAsync();
        await loopTask2;

        Assert.Equal("Paused", pausedMidFlight.RunnerStatus);
        var finalState = await queueService.GetStateAsync();
        Assert.Equal("Pending", finalState.Items[2].Status);

        // 6. Resume and let item #3 complete
        downloaderService.OnDownload = (_, _) =>
            Task.FromResult<DownloaderImportResult?>(new DownloaderImportResult("/library/v3.mp4", 503));

        await queueService.ResumeAsync();
        await queueService.RunQueueProcessorLoopAsync(scopeFactory, null, CancellationToken.None);

        var completedState = await queueService.GetStateAsync();
        Assert.Equal("Idle", completedState.RunnerStatus);
        Assert.Equal(2, completedState.CompletedCount);
        Assert.Equal(1, completedState.SkippedCount);
        Assert.Equal(0, completedState.PendingCount);
    }

    [Fact]
    public void AccessApiPolicy_RejectsLimitedPrincipalWith403OnMutations()
    {
        var readOnlyPrincipal = new Cove.Core.Auth.CovePrincipal
        {
            Kind = Cove.Core.Auth.PrincipalKind.User,
            UserId = 7,
            Username = "viewer",
            Roles = new HashSet<string>(StringComparer.Ordinal) { "Viewer" },
            Permissions = new HashSet<string>(StringComparer.Ordinal) { AccessApiPolicy.ReadPermission },
        };

        var services = new ServiceCollection()
            .AddSingleton<Cove.Core.Auth.ICurrentPrincipalAccessor>(new TestPrincipalAccessor(readOnlyPrincipal))
            .BuildServiceProvider();

        var ctx = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = services };
        ctx.Request.Host = new Microsoft.AspNetCore.Http.HostString("127.0.0.1", 5073);

        // Read allowed
        Assert.Null(AccessApiPolicy.EnsureAuthorized(ctx, isMutation: false, AccessApiPolicy.ReadPermission));

        // Queue mutation denied with 403
        var deniedQueue = AccessApiPolicy.EnsureAuthorized(ctx, isMutation: true, AccessApiPolicy.QueueMutationPermission);
        Assert.NotNull(deniedQueue);
        Assert.Equal(Microsoft.AspNetCore.Http.StatusCodes.Status403Forbidden, GetHttpStatusCode(deniedQueue!));

        // Session mutation denied with 403
        var deniedSession = AccessApiPolicy.EnsureAuthorized(ctx, isMutation: true, AccessApiPolicy.SessionMutationPermission);
        Assert.NotNull(deniedSession);
        Assert.Equal(Microsoft.AspNetCore.Http.StatusCodes.Status403Forbidden, GetHttpStatusCode(deniedSession!));

        // Principal with only system.settings.write passes session mutations and reports canManageSessions = true
        var sessionAdminPrincipal = new Cove.Core.Auth.CovePrincipal
        {
            Kind = Cove.Core.Auth.PrincipalKind.User,
            UserId = 8,
            Username = "session-mgr",
            Roles = new HashSet<string>(StringComparer.Ordinal),
            Permissions = new HashSet<string>(StringComparer.Ordinal) { "system.settings.write" },
        };
        var sessionServices = new ServiceCollection()
            .AddSingleton<Cove.Core.Auth.ICurrentPrincipalAccessor>(new TestPrincipalAccessor(sessionAdminPrincipal))
            .BuildServiceProvider();
        var sessionCtx = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = sessionServices };
        sessionCtx.Request.Host = new Microsoft.AspNetCore.Http.HostString("127.0.0.1", 5073);

        Assert.Equal("system.settings.write", AccessApiPolicy.SessionMutationPermission);
        Assert.True(AccessApiPolicy.HasPermission(sessionAdminPrincipal, AccessApiPolicy.SessionMutationPermission));
        Assert.Null(AccessApiPolicy.EnsureAuthorized(sessionCtx, isMutation: true, AccessApiPolicy.SessionMutationPermission));
    }

    [Fact]
    public void LoopbackCoveApiClient_ScopedPermissionsNeverContainWildcard()
    {
        Assert.DoesNotContain("*", LoopbackCoveApiClient.ScopedLoopbackPermissions);
        Assert.Contains("system.read", LoopbackCoveApiClient.ScopedLoopbackPermissions);
        Assert.Contains("videos.read", LoopbackCoveApiClient.ScopedLoopbackPermissions);
        Assert.Contains("videos.scrape", LoopbackCoveApiClient.ScopedLoopbackPermissions);
        Assert.Contains("jobs.run", LoopbackCoveApiClient.ScopedLoopbackPermissions);
    }

    [Fact]
    public void ProgressNormalization_ClampsPercentValuesCleanly()
    {
        Assert.Equal(0.0, BatchDownloadQueueService.NormalizeProgressPercent(0.0));
        Assert.Equal(1.0, BatchDownloadQueueService.NormalizeProgressPercent(1.0));
        Assert.Equal(42.3, BatchDownloadQueueService.NormalizeProgressPercent(42.34));
        Assert.Equal(100.0, BatchDownloadQueueService.NormalizeProgressPercent(150.0));
        Assert.Equal(0.0, BatchDownloadQueueService.NormalizeProgressPercent(-5.0));
        Assert.Equal(0.0, BatchDownloadQueueService.NormalizeProgressPercent(double.NaN));
    }

    [Fact]
    public async Task QueueItemJobProgress_ConvertsZeroToOneContractToItemPercentAndForwardsZeroToOneOuter()
    {
        var store = new InMemoryExtensionStore();
        var queueService = new BatchDownloadQueueService();
        queueService.AttachStore(store);

        var outerReports = new List<(double Progress, string? SubTask)>();
        var outerProgress = new BatchDownloadQueueService.QueueItemJobProgress((p, m) => outerReports.Add((p, m)));

        var observedMidProgress = -1.0;
        var downloaderService = new ControlledDownloaderService();
        var scopeFactory = new FakeExtensionScopeFactory(downloaderService);

        await queueService.EnqueueAsync(
            new BatchQueueApiRequest { Urls = ["https://example.test/prog1"], AutoStart = false },
            downloaderService, scopeFactory, null, CancellationToken.None);

        var queued = await queueService.GetStateAsync();
        var itemId = queued.Items[0].Id;

        // Drive DownloadAndImportAsync reporting Cove's 0-1 IJobProgress contract (0.0, 0.5, 0.97, 1.0)
        downloaderService.OnDownloadWithProgress = async (_, progress, _) =>
        {
            progress?.Report(0.0, "Starting");
            progress?.Report(0.5, "Halfway");
            await Task.Delay(25);
            var midState = await queueService.GetStateAsync();
            observedMidProgress = midState.Items[0].Progress;
            progress?.Report(0.97, "Finalizing");
            await Task.Delay(25);
            progress?.Report(1.0, "Done");
            return new DownloaderImportResult("/library/prog1.mp4", 777);
        };

        await queueService.ResumeAsync();
        await queueService.RunQueueProcessorLoopAsync(scopeFactory, outerProgress, CancellationToken.None);

        Assert.Equal(50.0, observedMidProgress);
        Assert.Contains(outerReports, r => Math.Abs(r.Progress - 0.5) < 0.001);
        Assert.Contains(outerReports, r => Math.Abs(r.Progress - 0.97) < 0.001);
        Assert.Contains(outerReports, r => Math.Abs(r.Progress - 1.0) < 0.001);

        // Also test adapter directly for both 0-1 fraction scale AND 0-100 percent scale (no instant 100%!)
        var directOuterFraction = new List<double>();
        var fractionAdapter = queueService.CreateItemJobProgress(
            itemId,
            "Fraction",
            new BatchDownloadQueueService.QueueItemJobProgress((p, _) => directOuterFraction.Add(p)));
        fractionAdapter.Report(0.0, "zero");
        fractionAdapter.Report(0.5, "half");
        fractionAdapter.Report(0.97, "almost");
        fractionAdapter.Report(1.0, "full");
        Assert.Equal([0.0, 0.5, 0.97, 1.0], directOuterFraction);

        var directOuterPercent = new List<double>();
        var percentAdapter = queueService.CreateItemJobProgress(
            itemId,
            "Percent",
            new BatchDownloadQueueService.QueueItemJobProgress((p, _) => directOuterPercent.Add(p)));
        percentAdapter.Report(0.0, "start");
        percentAdapter.Report(1.0, "1%");
        percentAdapter.Report(5.0, "5%");
        percentAdapter.Report(50.0, "50%");
        percentAdapter.Report(0.97, "97%");
        percentAdapter.Report(1.0, "done");
        Assert.Equal([0.0, 0.01, 0.05, 0.5, 0.97, 1.0], directOuterPercent);
    }

    [Fact]
    public async Task QueueService_UnknownItemId_ReturnsNotFound_AndSupportsFilteringETagAndRetention()
    {
        var store = new InMemoryExtensionStore();
        var queueService = new BatchDownloadQueueService();
        queueService.AttachStore(store);
        queueService.ConfigureRetention(maxFinishedItems: 20, finishedRetentionDays: 30);

        var downloaderService = new ControlledDownloaderService();

        var (skipFound, _) = await queueService.TrySkipItemAsync("missing-id");
        Assert.False(skipFound);

        var (retryFound, _) = await queueService.TryRetryFailedOrSkippedAsync("missing-id");
        Assert.False(retryFound);

        var (removeFound, _) = await queueService.TryRemoveItemAsync("missing-id");
        Assert.False(removeFound);

        await queueService.EnqueueAsync(
            new BatchQueueApiRequest { Urls = ["https://example.test/a", "https://example.test/b"], AutoStart = false },
            downloaderService, null, null, CancellationToken.None, addedBy: "kari");

        await queueService.EnqueueAsync(
            new BatchQueueApiRequest { Urls = ["https://example.test/c"], AutoStart = false },
            downloaderService, null, null, CancellationToken.None, addedBy: "other");

        var full = await queueService.GetStateAsync();
        Assert.False(string.IsNullOrWhiteSpace(full.ETag));
        Assert.Equal(3, full.TotalCount);

        var mine = await queueService.GetStateAsync(new BatchQueueQuery(Mine: true, Actor: "kari", Page: 1, PageSize: 1));
        Assert.Equal(2, mine.FilteredCount);
        Assert.Single(mine.Items);
        Assert.Equal(2, mine.TotalPages);
        Assert.Equal("kari", mine.Items[0].AddedBy);

        var changes = await queueService.GetChangesAsync(DateTimeOffset.UtcNow.AddMinutes(-5), "kari");
        Assert.Equal(2, changes.Changed.Count);
        Assert.False(string.IsNullOrWhiteSpace(changes.ETag));

        // Different filter queries with identical filteredCount must NOT collide on ETag
        var pendingOnly = await queueService.GetStateAsync(new BatchQueueQuery(Status: "Pending"));
        var completedOnly = await queueService.GetStateAsync(new BatchQueueQuery(Status: "Completed"));
        Assert.NotEqual(pendingOnly.ETag, completedOnly.ETag);

        // ETag changes after a mutation
        var (skippedOk, afterSkip) = await queueService.TrySkipItemAsync(full.Items[0].Id);
        Assert.True(skippedOk);
        Assert.NotEqual(full.ETag, afterSkip.ETag);
    }

    [Fact]
    public async Task QueueHydration_TransientStoreFailure_DoesNotLockEmptyOrWipePersistedQueue()
    {
        var backingStore = new FlakyExtensionStore();
        var downloaderService = new ControlledDownloaderService();

        var first = new BatchDownloadQueueService();
        first.AttachStore(backingStore);
        await first.EnqueueAsync(
            new BatchQueueApiRequest { Urls = ["https://example.test/keep-1", "https://example.test/keep-2"], AutoStart = false },
            downloaderService, null, null, CancellationToken.None);

        // Simulate restart where the very first DB read fails transiently
        backingStore.FailNextGet = true;
        var restarted = new BatchDownloadQueueService();
        restarted.AttachStore(backingStore);

        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.GetStateAsync());

        // Subsequent read must retry hydration and recover both persisted items
        var recovered = await restarted.GetStateAsync();
        Assert.Equal(2, recovered.TotalCount);
        Assert.Contains(recovered.Items, i => i.Url == "https://example.test/keep-1");
        Assert.Contains(recovered.Items, i => i.Url == "https://example.test/keep-2");

        // Adding a new URL must append rather than overwrite with an empty list
        var enqueued = await restarted.EnqueueAsync(
            new BatchQueueApiRequest { Urls = ["https://example.test/keep-3"], AutoStart = false },
            downloaderService, null, null, CancellationToken.None);
        Assert.Equal(3, enqueued.Queue.TotalCount);
    }

    [Fact]
    public async Task QueueEnqueue_OneUrlMatchThrowsAndCallerCancels_StillPersistsOtherUrls()
    {
        var store = new InMemoryExtensionStore();
        var downloaderService = new ControlledDownloaderService
        {
            OnMatch = (url, ct) =>
            {
                if (url.Contains("broken", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Provider check failed");
                return null;
            }
        };

        var queueService = new BatchDownloadQueueService();
        queueService.AttachStore(store);

        using var canceledCts = new CancellationTokenSource();
        canceledCts.Cancel();

        var res = await queueService.EnqueueAsync(
            new BatchQueueApiRequest
            {
                Urls = ["https://example.test/good-1", "https://example.test/broken-1", "https://example.test/good-2"],
                AutoStart = false
            },
            downloaderService, null, null, canceledCts.Token);

        Assert.Equal(2, res.QueuedCount);
        Assert.Equal(1, res.SkippedCount);

        // Reload in a fresh service instance to prove persistence actually landed in IExtensionStore
        var reloaded = new BatchDownloadQueueService();
        reloaded.AttachStore(store);
        var state = await reloaded.GetStateAsync();
        Assert.Equal(2, state.TotalCount);
        Assert.Contains(state.Items, i => i.Url == "https://example.test/good-1");
        Assert.Contains(state.Items, i => i.Url == "https://example.test/good-2");
    }

    [Fact]
    public async Task SavedLinks_TransientStoreFailureAndCallerCancel_PreservesAndPersistsAllUrls()
    {
        var store = new FlakyExtensionStore();
        var downloaderService = new ControlledDownloaderService
        {
            OnMatch = (_, _) => throw new InvalidOperationException("Transient matcher error")
        };

        var first = new SavedLinksService();
        first.AttachStore(store);

        using var canceledCts = new CancellationTokenSource();
        canceledCts.Cancel();

        var addRes = await first.AddAsync(
            new SavedLinksAddRequest
            {
                Urls = ["https://example.test/saved-a", "https://example.test/saved-b"],
                FetchMetadata = false,
            },
            downloaderService, null, canceledCts.Token);

        Assert.Equal(2, addRes.AddedCount);

        // Restart with a transient DB read failure on first query
        store.FailNextGet = true;
        var restarted = new SavedLinksService();
        restarted.AttachStore(store);

        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.QueryAsync(new SavedLinksQuery()));

        var page = await restarted.QueryAsync(new SavedLinksQuery { Status = "all" });
        Assert.Equal(2, page.TotalCount);
    }

    [Fact]
    public async Task StagingService_PersistsAndRestoresAcrossRestarts_AndResetsInspecting()
    {
        var store = new FlakyExtensionStore();
        var first = new BatchStagingService();
        first.AttachStore(store);

        await first.SaveAsync(new BatchStagingStateDto
        {
            InputText = "https://example.test/staged-1\nhttps://example.test/staged-2",
            Items =
            [
                new BatchStagedItemDto { Id = "1", RawUrl = "https://example.test/staged-1", NormalizedUrl = "https://example.test/staged-1", Status = "inspecting" },
                new BatchStagedItemDto { Id = "2", RawUrl = "https://example.test/staged-2", NormalizedUrl = "https://example.test/staged-2", Status = "matched" },
            ],
            DefaultEntity = "Video",
        });

        store.FailNextGet = true;
        var restarted = new BatchStagingService();
        restarted.AttachStore(store);

        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.GetAsync());

        var restored = await restarted.GetAsync();
        Assert.Equal(2, restored.Items.Count);
        Assert.Equal("pending", restored.Items[0].Status);
        Assert.Equal("matched", restored.Items[1].Status);
        Assert.Contains("https://example.test/staged-1", restored.InputText);
    }

    [Fact]
    public async Task QueueReorder_SingleAndMultiItemMoves_PersistAcrossRestarts()
    {
        var store = new InMemoryExtensionStore();
        var downloaderService = new ControlledDownloaderService();
        var queueService = new BatchDownloadQueueService();
        queueService.AttachStore(store);

        var enq = await queueService.EnqueueAsync(
            new BatchQueueApiRequest
            {
                Urls =
                [
                    "https://example.test/q1",
                    "https://example.test/q2",
                    "https://example.test/q3",
                    "https://example.test/q4",
                    "https://example.test/q5",
                ],
                AutoStart = false,
            },
            downloaderService, null, null, CancellationToken.None);

        var ids = enq.Queue.Items.Select(i => i.Id).ToList();
        // Order: q1, q2, q3, q4, q5

        // Single-item move-up: q3 -> index 1 => q1, q3, q2, q4, q5
        var afterUp = await queueService.ReorderItemsAsync(new BatchQueueReorderRequest([ids[2]], "move-up"));
        Assert.Equal([ids[0], ids[2], ids[1], ids[3], ids[4]], afterUp.Items.Select(i => i.Id));

        // Multi-item move-top: [q4, q5] -> front preserving relative order => q4, q5, q1, q3, q2
        var afterTop = await queueService.ReorderItemsAsync(new BatchQueueReorderRequest([ids[3], ids[4]], "move-top"));
        Assert.Equal([ids[3], ids[4], ids[0], ids[2], ids[1]], afterTop.Items.Select(i => i.Id));

        // Multi-item move-after target q3: [q4, q1] after q3 => q5, q3, q4, q1, q2
        var afterDrop = await queueService.ReorderItemsAsync(new BatchQueueReorderRequest([ids[3], ids[0]], "move-after", ids[2]));
        Assert.Equal([ids[4], ids[2], ids[3], ids[0], ids[1]], afterDrop.Items.Select(i => i.Id));

        // Multi-item move-bottom: [q5, q3] -> bottom => q4, q1, q2, q5, q3
        var afterBottom = await queueService.ReorderItemsAsync(new BatchQueueReorderRequest([ids[4], ids[2]], "move-bottom"));
        Assert.Equal([ids[3], ids[0], ids[1], ids[4], ids[2]], afterBottom.Items.Select(i => i.Id));

        // Verify persisted order survives a service restart
        var restarted = new BatchDownloadQueueService();
        restarted.AttachStore(store);
        var restored = await restarted.GetStateAsync();
        Assert.Equal([ids[3], ids[0], ids[1], ids[4], ids[2]], restored.Items.Select(i => i.Id));

        // Verify live UpdateGenerateOptionsAsync persists across restarts
        var updatedGen = await restarted.UpdateGenerateOptionsAsync(new BatchGenerateOptionsDto
        {
            Thumbnails = true,
            Previews = true,
            Sprites = true,
            Phashes = false,
            Md5 = true,
        });
        Assert.NotNull(updatedGen.GenerateOptions);
        Assert.True(updatedGen.GenerateOptions!.Previews);
        Assert.True(updatedGen.GenerateOptions!.Md5);

        var reloaded = new BatchDownloadQueueService();
        reloaded.AttachStore(store);
        var reloadedState = await reloaded.GetStateAsync();
        Assert.NotNull(reloadedState.GenerateOptions);
        Assert.True(reloadedState.GenerateOptions!.Sprites);
        Assert.True(reloadedState.GenerateOptions!.Md5);
    }

    private static int GetHttpStatusCode(Microsoft.AspNetCore.Http.IResult result)
    {
        var prop = result.GetType().GetProperty("StatusCode");
        return prop?.GetValue(result) is int code ? code : 0;
    }

    private sealed class TestPrincipalAccessor(Cove.Core.Auth.CovePrincipal current) : Cove.Core.Auth.ICurrentPrincipalAccessor
    {
        public Cove.Core.Auth.CovePrincipal Current { get; private set; } = current;
        public void Set(Cove.Core.Auth.CovePrincipal? principal) => Current = principal ?? Cove.Core.Auth.CovePrincipal.Anonymous();
    }

    private sealed class ControlledDownloaderService : IDownloaderService
    {
        public Func<string, CancellationToken, IReadOnlyList<DownloaderMatchDto>?>? OnMatch { get; set; }
        public Func<DownloaderImportRequest, CancellationToken, Task<DownloaderImportResult?>>? OnDownload { get; set; }
        public Func<DownloaderImportRequest, Cove.Core.Interfaces.IJobProgress?, CancellationToken, Task<DownloaderImportResult?>>? OnDownloadWithProgress { get; set; }

        public Task<IReadOnlyList<DownloaderMatchDto>> MatchUrlAsync(string url, CancellationToken ct)
        {
            if (OnMatch != null)
            {
                var custom = OnMatch(url, ct);
                if (custom != null)
                    return Task.FromResult(custom);
            }

            IReadOnlyList<DownloaderMatchDto> matches =
            [
                new DownloaderMatchDto(
                    DownloaderId: "test-dl",
                    DownloaderName: "Test Downloader",
                    SupportedEntity: "Video",
                    NormalizedUrl: url,
                    QualityOptions: [],
                    Label: $"Clip {url.Split('/').Last()}",
                    SourceUrl: url)
            ];
            return Task.FromResult(matches);
        }

        public async Task<DownloaderImportResult?> DownloadAndImportAsync(
            DownloaderImportRequest request,
            Cove.Core.Interfaces.IJobProgress? progress,
            CancellationToken ct)
        {
            if (OnDownloadWithProgress != null)
                return await OnDownloadWithProgress(request, progress, ct);
            if (OnDownload != null)
                return await OnDownload(request, ct);

            return new DownloaderImportResult("/library/video.mp4", 100);
        }
    }

    private sealed class FakeExtensionScopeFactory(IDownloaderService downloaderService) : IExtensionServiceScopeFactory
    {
        public IServiceScope CreateScope()
        {
            var services = new ServiceCollection();
            services.AddSingleton(downloaderService);
            var sp = services.BuildServiceProvider();
            return sp.CreateScope();
        }

        public AsyncServiceScope CreateAsyncScope() => new(CreateScope());
    }

    private sealed class InMemoryExtensionStore : IExtensionStore
    {
        private readonly Dictionary<string, string> _data = new(StringComparer.Ordinal);

        public Task<string?> GetAsync(string key, CancellationToken ct = default) =>
            Task.FromResult(_data.TryGetValue(key, out var val) ? val : null);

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

        public Task<Dictionary<string, string>> GetAllAsync(CancellationToken ct = default) =>
            Task.FromResult(new Dictionary<string, string>(_data));
    }

    private sealed class FlakyExtensionStore : IExtensionStore
    {
        private readonly Dictionary<string, string> _data = new(StringComparer.Ordinal);
        public bool FailNextGet { get; set; }

        public Task<string?> GetAsync(string key, CancellationToken ct = default)
        {
            if (FailNextGet)
            {
                FailNextGet = false;
                throw new InvalidOperationException("Simulated transient store read failure");
            }
            return Task.FromResult(_data.TryGetValue(key, out var val) ? val : null);
        }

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

        public Task<Dictionary<string, string>> GetAllAsync(CancellationToken ct = default) =>
            Task.FromResult(new Dictionary<string, string>(_data));
    }

    [Fact]
    public async Task QueueService_SkippedCodesAndDryRun_WorkAsExpected()
    {
        var store = new InMemoryExtensionStore();
        var downloaderService = new ControlledDownloaderService
        {
            OnMatch = (url, _) =>
            {
                if (url.Contains("unsupported", StringComparison.OrdinalIgnoreCase))
                    return [];
                if (url.Contains("boom", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("upstream timeout");
                return null;
            }
        };

        var preflightHandler = new StubHttpHandler(req =>
        {
            if (req.RequestUri?.AbsolutePath == "/api/system/downloaders/preflight")
            {
                var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                var isDupe = body.Contains("already-in-cove", StringComparison.OrdinalIgnoreCase);
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(new { isDuplicate = isDupe, duplicateReason = isDupe ? "Already in Cove" : null }),
                        System.Text.Encoding.UTF8,
                        "application/json"),
                };
            }
            return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
        });
        var loopback = new LoopbackCoveApiClient(preflightHandler, tokenOverride: (_, _) => Task.FromResult<string?>("tok"));
        var queueService = new BatchDownloadQueueService(loopback);
        queueService.AttachStore(store);

        var sp = new ServiceCollection().BuildServiceProvider();

        // Dry run should classify all skipped codes and NOT mutate queue
        var dry = await queueService.EnqueueAsync(
            new BatchQueueApiRequest
            {
                Urls =
                [
                    "not-a-url",
                    "https://site.com/unsupported",
                    "https://site.com/boom",
                    "https://site.com/already-in-cove",
                    "https://site.com/valid-1",
                ],
                AutoStart = false,
                AllowDuplicates = false,
                DryRun = true,
            },
            downloaderService,
            null,
            null,
            serviceProvider: sp);

        Assert.True(dry.DryRun);
        Assert.Equal(1, dry.QueuedCount);
        Assert.Equal(4, dry.SkippedCount);
        Assert.Contains(dry.Skipped, s => s.Code == "INVALID_URL");
        Assert.Contains(dry.Skipped, s => s.Code == "UNSUPPORTED");
        Assert.Contains(dry.Skipped, s => s.Code == "MATCH_FAILED");
        Assert.Contains(dry.Skipped, s => s.Code == "DUPLICATE_IN_LIBRARY");
        Assert.Equal(0, (await queueService.GetStateAsync()).TotalCount);

        // Actual enqueue, then re-enqueue same URL -> ALREADY_QUEUED
        var real = await queueService.EnqueueAsync(
            new BatchQueueApiRequest { Urls = ["https://site.com/valid-1"], AutoStart = false, AllowDuplicates = false },
            downloaderService,
            null,
            null,
            serviceProvider: sp);
        Assert.Equal(1, real.QueuedCount);

        var dupeQueue = await queueService.EnqueueAsync(
            new BatchQueueApiRequest { Urls = ["https://site.com/valid-1"], AutoStart = false, AllowDuplicates = false },
            downloaderService,
            null,
            null,
            serviceProvider: sp);
        Assert.Equal(0, dupeQueue.QueuedCount);
        var skippedAlready = Assert.Single(dupeQueue.Skipped);
        Assert.Equal("ALREADY_QUEUED", skippedAlready.Code);
    }

    [Fact]
    public async Task IdempotencyCache_ReplaysSuccessAndDoesNotCacheErrors()
    {
        var store = new InMemoryExtensionStore();
        var cache = new IdempotencyCacheService();
        cache.AttachStore(store);

        var calls = 0;
        var first = await cache.ExecuteAsync("POST /queue", "kari", "key-123", () =>
        {
            calls++;
            return Task.FromResult((202, (object?)new { queuedCount = 1, call = calls }));
        });
        var second = await cache.ExecuteAsync("POST /queue", "kari", "key-123", () =>
        {
            calls++;
            return Task.FromResult((202, (object?)new { queuedCount = 99, call = calls }));
        });

        Assert.False(first.Replayed);
        Assert.True(second.Replayed);
        Assert.Equal(1, calls);
        Assert.Equal(first.BodyJson, second.BodyJson);

        // 400 error should NOT be cached
        var errCalls = 0;
        await cache.ExecuteAsync("POST /queue", "kari", "key-err", () =>
        {
            errCalls++;
            return Task.FromResult((400, (object?)new { error = "bad" }));
        });
        var retryAfterErr = await cache.ExecuteAsync("POST /queue", "kari", "key-err", () =>
        {
            errCalls++;
            return Task.FromResult((202, (object?)new { ok = true }));
        });
        Assert.False(retryAfterErr.Replayed);
        Assert.Equal(2, errCalls);
        Assert.Equal(202, retryAfterErr.StatusCode);
    }

    [Fact]
    public async Task StagingService_EnforcesIfMatchRevisionAndSupportsAtomicAppend()
    {
        var store = new InMemoryExtensionStore();
        var staging = new BatchStagingService();
        staging.AttachStore(store);

        var initial = await staging.GetAsync();
        Assert.Equal(1, initial.Revision);

        var (conflict1, saved) = await staging.TrySaveAsync(
            new BatchStagingStateDto { InputText = "hello" },
            ifMatchHeader: initial.ETag);
        Assert.False(conflict1);
        Assert.Equal(2, saved.Revision);

        // Stale If-Match should conflict
        var (conflict2, current) = await staging.TrySaveAsync(
            new BatchStagingStateDto { InputText = "stale" },
            ifMatchHeader: initial.ETag);
        Assert.True(conflict2);
        Assert.Equal(2, current.Revision);
        Assert.Equal("hello", current.InputText);

        // AppendItemsAsync (X14) should match, check duplicates, deduplicate, and bump revision
        var downloaderService = new ControlledDownloaderService();
        var append1 = await staging.AppendItemsAsync(
            new BatchStagingAppendRequest
            {
                Urls = ["https://site.com/clip-1", "not-a-url"],
                SourceOrigin = "iOS-ShareSheet",
            },
            downloaderService,
            (url, _, _) => Task.FromResult(new BatchPreflightResultDto(true, "Already in Cove")));

        Assert.Equal(1, append1.AddedCount);
        Assert.Equal(0, append1.AlreadyStagedCount);
        Assert.Equal(1, append1.InvalidCount);
        Assert.Equal(3, append1.Revision);
        Assert.True(append1.Added[0].IsDuplicate);
        Assert.Equal("Already in Cove", append1.Added[0].DuplicateReason);
        Assert.Equal("iOS-ShareSheet", append1.Added[0].SourceOrigin);

        // Appending the same URL again reports alreadyStaged and keeps revision unchanged
        var append2 = await staging.AppendItemsAsync(
            new BatchStagingAppendRequest { Urls = ["https://site.com/clip-1"] },
            downloaderService,
            null);
        Assert.Equal(0, append2.AddedCount);
        Assert.Equal(1, append2.AlreadyStagedCount);
        Assert.Equal(3, append2.Revision);
    }

    [Fact]
    public void QueueService_ClassifiesErrorCodesAndParsesTransferProgress()
    {
        Assert.Equal("RATE_LIMITED", BatchDownloadQueueService.ClassifyErrorCode(new HttpRequestException("429", null, System.Net.HttpStatusCode.TooManyRequests)));
        Assert.Equal("ACCESS_REQUIRED", BatchDownloadQueueService.ClassifyErrorCode(new HttpRequestException("403", null, System.Net.HttpStatusCode.Forbidden)));
        Assert.Equal("REMOVED", BatchDownloadQueueService.ClassifyErrorCode(new HttpRequestException("404", null, System.Net.HttpStatusCode.NotFound)));
        Assert.Equal("GEO_BLOCKED", BatchDownloadQueueService.ClassifyErrorCode(new HttpRequestException("451", null, System.Net.HttpStatusCode.UnavailableForLegalReasons)));
        Assert.Equal("HTTP_5XX", BatchDownloadQueueService.ClassifyErrorCode(new HttpRequestException("502", null, System.Net.HttpStatusCode.BadGateway)));
        Assert.Equal("DUPLICATE", BatchDownloadQueueService.ClassifyErrorCode(new InvalidOperationException("Video already exists in library")));
        Assert.Equal("IMPORT_FAILED", BatchDownloadQueueService.ClassifyErrorCode(new InvalidOperationException("unexpected failure")));

        var (done1, total1, eta1) = BatchDownloadQueueService.ParseTransferProgress("Downloaded 512 KB of 2,048 KB");
        Assert.Equal(512 * 1024L, done1);
        Assert.Equal(2048 * 1024L, total1);
        Assert.Null(eta1);

        var (done2, total2, eta2) = BatchDownloadQueueService.ParseTransferProgress("45.0% of ~100.0MiB at 5.0MiB/s ETA 00:11");
        Assert.Equal((long)Math.Round(100.0 * 1024 * 1024 * 0.45), done2);
        Assert.Equal(100L * 1024 * 1024, total2);
        Assert.Equal(11.0, eta2);
    }

    [Fact]
    public async Task QueueService_PatchItem_And_ReorderValidation_WorkAsExpected()
    {
        var store = new InMemoryExtensionStore();
        var downloaderService = new ControlledDownloaderService();
        var queueService = new BatchDownloadQueueService();
        queueService.AttachStore(store);

        var enq = await queueService.EnqueueAsync(
            new BatchQueueApiRequest { Urls = ["https://site.com/a", "https://site.com/b"], AutoStart = false },
            downloaderService,
            null,
            null);

        var idA = enq.Queued[0].Id;
        var idB = enq.Queued[1].Id;

        // X7: PATCH pending item
        var patched = await queueService.PatchItemAsync(idA, new BatchQueueItemUpdateRequest
        {
            QualityId = "1080p",
            Entity = "Gallery",
            StudioId = 42,
            TagIds = [1, 2],
            PerformerIds = [9],
        });
        Assert.Equal(200, patched.StatusCode);
        Assert.Equal("1080p", patched.Item!.QualityId);
        Assert.Equal("Gallery", patched.Item.Entity);
        Assert.Equal(42, patched.Item.StudioId);
        Assert.Equal([1, 2], patched.Item.TagIds);

        // X7: PATCH unknown ID -> 404, invalid entity -> 400, non-pending -> 409
        Assert.Equal(404, (await queueService.PatchItemAsync("missing", new BatchQueueItemUpdateRequest())).StatusCode);
        Assert.Equal(400, (await queueService.PatchItemAsync(idA, new BatchQueueItemUpdateRequest { Entity = "InvalidType" })).StatusCode);

        await queueService.SkipItemAsync(idA);
        Assert.Equal(409, (await queueService.PatchItemAsync(idA, new BatchQueueItemUpdateRequest { QualityId = "720p" })).StatusCode);

        // X9: Reorder validation
        var badAction = await queueService.TryReorderItemsAsync(new BatchQueueReorderRequest([idB], "teleport"));
        Assert.Equal(400, badAction.StatusCode);
        Assert.Equal("INVALID_REORDER_ACTION", badAction.Code);

        var missingId = await queueService.TryReorderItemsAsync(new BatchQueueReorderRequest(["unknown-id"], "move-top"));
        Assert.Equal(404, missingId.StatusCode);
        Assert.Contains("unknown-id", missingId.MissingIds!);

        var okReorder = await queueService.TryReorderItemsAsync(new BatchQueueReorderRequest([idB], "move-top"));
        Assert.Equal(200, okReorder.StatusCode);
        Assert.Equal(idB, okReorder.State!.Items[0].Id);
    }

    [Fact]
    public async Task QueueService_ChangesWindowExpiration_SignalsResync()
    {
        var store = new InMemoryExtensionStore();
        var downloaderService = new ControlledDownloaderService();
        var queueService = new BatchDownloadQueueService();
        queueService.AttachStore(store);

        await queueService.EnqueueAsync(
            new BatchQueueApiRequest { Urls = ["https://site.com/c1"], AutoStart = false },
            downloaderService,
            null,
            null);

        var recent = await queueService.GetChangesAsync(DateTimeOffset.UtcNow.AddMinutes(-5), null);
        Assert.False(recent.Resync);
        Assert.Equal(30, recent.RetentionDays);

        var tooOld = await queueService.GetChangesAsync(DateTimeOffset.UtcNow.AddDays(-60), null);
        Assert.True(tooOld.Resync);

        var beforeClear = DateTimeOffset.UtcNow.AddSeconds(-1);
        await queueService.ClearAsync(onlyFinished: false);
        var afterClear = await queueService.GetChangesAsync(beforeClear, null);
        Assert.True(afterClear.Resync);
    }

    [Fact]
    public async Task SavedLinks_MineFilter_And_ThumbnailProxy_WorkAsExpected()
    {
        var store = new InMemoryExtensionStore();
        var saved = new SavedLinksService();
        saved.AttachStore(store);

        await saved.AddAsync(new SavedLinksAddRequest { Urls = ["https://example.com/u1"], FetchMetadata = false }, null, null, addedBy: "kari");
        await saved.AddAsync(new SavedLinksAddRequest { Urls = ["https://example.com/u2"], FetchMetadata = false }, null, null, addedBy: "alex");

        var mine = await saved.QueryAsync(new SavedLinksQuery { Mine = true, Actor = "kari" });
        Assert.Single(mine.Items);
        Assert.Equal("kari", mine.Items[0].AddedBy);

        // X5: ThumbnailProxy caches remote image and blocks private IPs
        var fetchCount = 0;
        var handler = new StubHttpHandler(_ =>
        {
            fetchCount++;
            var resp = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([0x89, 0x50, 0x4E, 0x47]),
            };
            resp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
            return resp;
        });

        using var proxy = new ThumbnailProxyService(handler);
        var img1 = await proxy.GetOrFetchAsync("https://cdn.example.com/thumb.png");
        var img2 = await proxy.GetOrFetchAsync("https://cdn.example.com/thumb.png");
        Assert.NotNull(img1);
        Assert.NotNull(img2);
        Assert.Equal("image/png", img1!.ContentType);
        Assert.Equal(1, fetchCount);

        // Private/loopback blocked
        Assert.Null(await proxy.GetOrFetchAsync("http://127.0.0.1/secret.png"));
    }

    [Fact]
    public async Task QueueService_RetiredServiceContainer_PausesItemAndExitsCleanly()
    {
        var store = new InMemoryExtensionStore();
        var downloaderService = new ControlledDownloaderService();
        var queueService = new BatchDownloadQueueService();
        queueService.AttachStore(store);

        await queueService.EnqueueAsync(
            new BatchQueueApiRequest { Urls = ["https://site.com/retired-1"], AutoStart = true },
            downloaderService,
            null,
            null);

        var retiredFactory = new RetiredExtensionScopeFactory();
        await queueService.RunQueueProcessorLoopAsync(retiredFactory, null, CancellationToken.None);

        var state = await queueService.GetStateAsync();
        Assert.Equal("Paused", state.RunnerStatus);
        var item = Assert.Single(state.Items);
        Assert.Equal("Pending", item.Status);
        Assert.Equal("Queued", item.Stage);
        Assert.Contains("reload", item.StatusMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class RetiredExtensionScopeFactory : IExtensionServiceScopeFactory
    {
        public IServiceScope CreateScope()
            => throw new InvalidOperationException("The service container for extension 'karinauts.tools.batch-downloader' has been retired.");

        public AsyncServiceScope CreateAsyncScope()
            => throw new InvalidOperationException("The service container for extension 'karinauts.tools.batch-downloader' has been retired.");
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
