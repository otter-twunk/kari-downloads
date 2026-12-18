using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cove.Core.Auth;
using Cove.Core.Entities;
using Cove.Core.Interfaces;
using Cove.Plugins;
using Cove.Sdk;
using KariDownloads.Shared;
using KariDownloads.Shared.Access;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace BatchDownloader;

internal static class AccessApiPolicy
{
    public static IResult? EnsureAuthorized(HttpContext http, bool isMutation)
    {
        var principalAccessor = http.RequestServices?.GetService<ICurrentPrincipalAccessor>();
        var covePrincipal = principalAccessor?.Current;
        var isCoveAuthenticated = covePrincipal is
        {
            Kind: PrincipalKind.User or PrincipalKind.ApiToken or PrincipalKind.System
        };
        var isAspNetAuthenticated = covePrincipal == null
            && http.User?.Identity?.IsAuthenticated == true;

        if (!isCoveAuthenticated && !isAspNetAuthenticated)
            return Results.Json(new { code = "AUTHENTICATION_REQUIRED" }, statusCode: StatusCodes.Status401Unauthorized);

        if (isMutation)
        {
            var authHeader = http.Request.Headers.Authorization.ToString();
            var hasBearer = authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase);
            if (!hasBearer && http.Request.Headers.TryGetValue("Origin", out var originValues))
            {
                var originRaw = originValues.ToString().Trim();
                if (!string.IsNullOrEmpty(originRaw) &&
                    !originRaw.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase))
                {
                    if (!Uri.TryCreate(originRaw, UriKind.Absolute, out var originUri) ||
                        !string.Equals(originUri.Authority, http.Request.Host.Value, StringComparison.OrdinalIgnoreCase))
                    {
                        return Results.Json(new { code = "CSRF_ORIGIN_REJECTED" }, statusCode: StatusCodes.Status403Forbidden);
                    }
                }
            }
        }

        return null;
    }
}

public sealed partial class BatchDownloaderExtension : CoveExtensionBase, IUIExtension, IApiExtension, IStatefulExtension
{
    // Cove sorts by display name, placing its generic Web page/Text provider before X video.
    public static Cove.Core.DTOs.DownloaderMatchDto? SelectPreferredMatch(IReadOnlyList<Cove.Core.DTOs.DownloaderMatchDto> matches)
        => matches.FirstOrDefault(m => !string.Equals(m.SupportedEntity, "Text", StringComparison.OrdinalIgnoreCase))
            ?? matches.FirstOrDefault();
    private static readonly Regex UrlExtractRegex = new(@"https?://[^\s<>'""{}|\\^`\]\)]+", RegexOptions.Compiled);
    private readonly BatchSessionVaultService _sessionVault = new();
    private readonly LoopbackCoveApiClient _loopbackClient = new();
    private readonly BatchDownloadQueueService _queueService;
    private readonly SavedLinksService _savedLinks;
    private readonly KariDownloadsBridgeHub _bridgeHub;
    private IExtensionServiceExchange? _exchange;
    private IExtensionServiceScopeFactory? _scopeFactory;
    private IExtensionStore? _store;

    public BatchDownloaderExtension()
    {
        _queueService = new BatchDownloadQueueService(_loopbackClient);
        _savedLinks = new SavedLinksService(null, _loopbackClient);
        _queueService.AttachSavedLinks(_savedLinks);
        _bridgeHub = new KariDownloadsBridgeHub(
            sessionLookup: (siteKey, ct) => _sessionVault.GetForBridgeAsync(siteKey, ct),
            barrierReporter: (report, ct) => _sessionVault.ReportBarrierAsync(report, ct),
            sessionHeadersLookup: (uri, op, ct) => _sessionVault.GetHeadersForUriAsync(uri, op, ct),
            netscapeLookup: (siteKey, domains, ct) => _sessionVault.GetNetscapeForSiteAsync(siteKey, domains, ct),
            revisionLookup: siteKey => _sessionVault.GetRevision(siteKey));
    }

    public BatchDownloadQueueService QueueService => _queueService;
    public BatchSessionVaultService SessionVault => _sessionVault;
    public SavedLinksService SavedLinks => _savedLinks;

    public void SetStore(IExtensionStore store)
    {
        _store = store;
        _queueService.AttachStore(store);
        _sessionVault.AttachStore(store);
        _savedLinks.AttachStore(store);
    }

    public override void ConfigureServices(IServiceCollection services, ExtensionContext context)
    {
        services.AddSingleton(_queueService);
        services.AddSingleton(_sessionVault);
        services.AddSingleton(_savedLinks);
        services.AddSingleton(_loopbackClient);
    }

    public override Task InitializeAsync(IServiceProvider services, CancellationToken ct = default)
    {
        _scopeFactory = services.GetService<IExtensionServiceScopeFactory>();
        _exchange = services.GetService<IExtensionServiceExchange>();
        if (_store != null)
            _sessionVault.AttachProtection(_store, ProtectedSessionStore.CreateDefaultProtector(services));
        _exchange?.Publish(Id, _bridgeHub.AsDelegate());
        KariDownloads.Shared.KariDownloadsBridge.AttachServices(services);
        return Task.CompletedTask;
    }

    public override async Task ShutdownAsync(CancellationToken ct = default)
    {
        _exchange?.WithdrawAll(Id);
        if (_scopeFactory != null)
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            await _loopbackClient.RevokeActiveTokenAsync(scope.ServiceProvider);
        }
        _loopbackClient.Dispose();
        _savedLinks.Dispose();
    }

    public override UIManifest GetUIManifest()
    {
        return ManifestBuilder()
            .WithRuntimeVersion("v1")
            .AddPage(
                route: "batch-download",
                label: "Paste & Download",
                componentName: "BatchDownloadPage",
                icon: "download",
                showInNav: true,
                navOrder: 45
            )
            .Build();
    }

    public void MapEndpoints(IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/ext/batch-downloader")
            .WithTags("Batch Downloader");

        group.MapPost("/match", async (
            BatchMatchApiRequest request,
            IDownloaderService downloaderService,
            CancellationToken ct) =>
        {
            var urls = ExtractUrls(request.RawText, request.Urls);
            var results = new object[urls.Count];
            using var semaphore = new SemaphoreSlim(4, 4);

            var tasks = urls.Select(async (url, index) =>
            {
                await semaphore.WaitAsync(ct);
                try
                {
                    var xInfo = LinkMetadataFetcher.ParseXStatusUrl(url);
                    var matchUrl = xInfo.IsXStatus ? xInfo.CanonicalUrl : url;
                    var urlMatches = await HostPacer.RunAsync(matchUrl, () => downloaderService.MatchUrlAsync(matchUrl, ct), ct);
                    var best = SelectPreferredMatch(urlMatches);
                    var isCompanion = xInfo.IsXStatus
                        || string.Equals(best?.DownloaderId, "karinauts.downloaders.xcom.video", StringComparison.OrdinalIgnoreCase)
                        || LinkMetadataFetcher.IsSyntheticCompanionLabel(best?.Label);
                    results[index] = new
                    {
                        url,
                        matched = best != null,
                        downloaderId = best?.DownloaderId,
                        downloaderName = best?.DownloaderName,
                        companionTarget = isCompanion ? "x-archive" : null,
                        supportedEntity = best?.SupportedEntity,
                        normalizedUrl = best?.NormalizedUrl ?? matchUrl,
                        label = best?.Label ?? url,
                        sourceUrl = best?.SourceUrl,
                        qualityOptions = best?.QualityOptions
                    };
                }
                finally
                {
                    semaphore.Release();
                }
            });

            await Task.WhenAll(tasks);

            return Results.Ok(new { count = results.Length, matches = results });
        })
        .AllowWithoutCovePermission()
        .WithSummary("Inspect URLs against installed Cove downloaders")
        .WithDescription("Extracts HTTP/HTTPS URLs from rawText or urls and matches each URL against registered IDownloaderProvider extensions concurrently.");

        group.MapGet("/queue", async (CancellationToken ct) =>
        {
            var state = await _queueService.GetStateAsync(ct);
            return Results.Ok(state);
        })
        .AllowWithoutCovePermission()
        .WithSummary("Get persistent batch download queue state")
        .WithDescription("Returns the persistent download queue status, finishAfterCurrent flag, counters, and all queued items.");

        group.MapPost("/queue", async (
            BatchQueueApiRequest request,
            IDownloaderService downloaderService,
            IExtensionServiceScopeFactory scopeFactory,
            IJobService jobService,
            CancellationToken ct) =>
        {
            var hasUrls = !string.IsNullOrWhiteSpace(request.RawText)
                || (request.Urls is { Count: > 0 })
                || (request.Items is { Count: > 0 });

            if (!hasUrls)
            {
                return Results.BadRequest(new { error = "No valid URLs provided in request." });
            }

            var result = await _queueService.EnqueueAsync(
                request,
                downloaderService,
                scopeFactory,
                jobService,
                ct);

            return Results.Accepted(value: new
            {
                jobId = result.JobId,
                queuedCount = result.QueuedCount,
                skippedCount = result.SkippedCount,
                queued = result.Queued.Select(q => new { q.Id, q.Url, entity = q.Entity, q.Label, q.EntityId }),
                skipped = result.Skipped,
                queue = result.Queue
            });
        })
        .AllowWithoutCovePermission()
        .WithSummary("Add URLs to the persistent batch download queue")
        .WithDescription("Matches URLs concurrently, appends them to the persistent download queue, and starts or continues background processing.");

        group.MapPost("/queue/pause", async (CancellationToken ct) =>
        {
            var state = await _queueService.PauseAsync(ct);
            return Results.Ok(state);
        })
        .AllowWithoutCovePermission()
        .WithSummary("Pause the persistent download queue")
        .WithDescription("Pauses queue processing immediately and returns any interrupted download back to Pending so it can be resumed.");

        group.MapPost("/queue/resume", async (
            IExtensionServiceScopeFactory scopeFactory,
            IJobService jobService,
            CancellationToken ct) =>
        {
            var state = await _queueService.ResumeAsync(scopeFactory, jobService, ct);
            return Results.Ok(state);
        })
        .AllowWithoutCovePermission()
        .WithSummary("Resume or start the persistent download queue")
        .WithDescription("Resumes processing Pending items in the persistent download queue.");

        group.MapPost("/queue/finish-after-current", async (
            [FromBody] BatchFinishAfterCurrentRequest? request,
            CancellationToken ct) =>
        {
            var state = await _queueService.SetFinishAfterCurrentAsync(request?.Enabled, ct);
            return Results.Ok(state);
        })
        .AllowWithoutCovePermission()
        .WithSummary("Toggle finish after current job")
        .WithDescription("Configures the download queue to finish the currently active download and then pause before starting the next item.");

        group.MapPost("/queue/skip/{itemId}", async (string itemId, CancellationToken ct) =>
        {
            var state = await _queueService.SkipItemAsync(itemId, ct);
            return Results.Ok(state);
        })
        .AllowWithoutCovePermission()
        .WithSummary("Skip a specific item in the download queue")
        .WithDescription("Skips a pending or currently downloading item and advances the queue to the next pending item.");

        group.MapPost("/queue/skip-current", async (CancellationToken ct) =>
        {
            var state = await _queueService.SkipCurrentAsync(ct);
            return Results.Ok(state);
        })
        .AllowWithoutCovePermission()
        .WithSummary("Skip the currently active download job")
        .WithDescription("Cancels the currently running download item, marks it as Skipped, and advances immediately to the next pending item.");

        group.MapPost("/queue/retry/{itemId}", async (
            string itemId,
            IExtensionServiceScopeFactory scopeFactory,
            IJobService jobService,
            CancellationToken ct) =>
        {
            var state = await _queueService.RetryFailedOrSkippedAsync(itemId, true, scopeFactory, jobService, ct);
            return Results.Ok(state);
        })
        .AllowWithoutCovePermission()
        .WithSummary("Retry a failed or skipped item in the download queue")
        .WithDescription("Resets a failed or skipped item to Pending and starts queue processing.");

        group.MapPost("/queue/retry-failed", async (
            IExtensionServiceScopeFactory scopeFactory,
            IJobService jobService,
            CancellationToken ct) =>
        {
            var state = await _queueService.RetryFailedOrSkippedAsync(null, true, scopeFactory, jobService, ct);
            return Results.Ok(state);
        })
        .AllowWithoutCovePermission()
        .WithSummary("Retry all failed and skipped items in the download queue")
        .WithDescription("Resets all Failed and Skipped items to Pending and starts queue processing.");

        group.MapDelete("/queue/{itemId}", async (string itemId, CancellationToken ct) =>
        {
            var state = await _queueService.RemoveItemAsync(itemId, ct);
            return Results.Ok(state);
        })
        .AllowWithoutCovePermission()
        .WithSummary("Remove an item from the persistent download queue")
        .WithDescription("Removes the specified item from the persistent download queue (cancelling it if currently running).");

        group.MapPost("/queue/clear", async ([FromQuery] bool? onlyFinished, CancellationToken ct) =>
        {
            var state = await _queueService.ClearAsync(onlyFinished ?? true, ct);
            return Results.Ok(state);
        })
        .AllowWithoutCovePermission()
        .WithSummary("Clear finished or all items from the download queue")
        .WithDescription("Removes completed, skipped, and failed items (or all items when onlyFinished=false) from the persistent download queue.");

        // --- Persistent Save for Later endpoints ---
        group.MapGet("/saved", async (
            [FromQuery] string? q,
            [FromQuery] string? status,
            [FromQuery] string? support,
            [FromQuery] string? domain,
            [FromQuery] string? entityType,
            [FromQuery] string? tag,
            [FromQuery] string? priority,
            [FromQuery] string? sort,
            [FromQuery] string? dir,
            [FromQuery] int? page,
            [FromQuery] int? pageSize,
            CancellationToken ct) =>
        {
            var result = await _savedLinks.QueryAsync(new SavedLinksQuery
            {
                Q = q,
                Status = status,
                Support = support,
                Domain = domain,
                EntityType = entityType,
                Tag = tag,
                Priority = priority,
                Sort = sort,
                Dir = dir,
                Page = page ?? 1,
                PageSize = pageSize ?? 50,
            }, ct);
            return Results.Ok(result);
        })
        .AllowWithoutCovePermission()
        .WithSummary("Query persistent Save for Later links")
        .WithDescription("Returns filtered, sorted, paginated Save for Later items along with status, support, domain, and tag facets.");

        group.MapPost("/saved", async (
            [FromBody] SavedLinksAddRequest request,
            IDownloaderService downloaderService,
            HttpContext http,
            CancellationToken ct) =>
        {
            var result = await _savedLinks.AddAsync(request, downloaderService, http.RequestServices, ct);
            return Results.Ok(result);
        })
        .AllowWithoutCovePermission()
        .WithSummary("Save one or more links for later")
        .WithDescription("Persists supported or unsupported HTTP/HTTPS links with automatic downloader/scraper/companion detection and best-effort page metadata.");

        group.MapPatch("/saved/{id}", async (
            string id,
            [FromBody] SavedLinkUpdateRequest request,
            CancellationToken ct) =>
        {
            var updated = await _savedLinks.UpdateAsync(id, request, ct);
            return updated != null ? Results.Ok(updated) : Results.NotFound(new { error = "Saved link not found." });
        })
        .AllowWithoutCovePermission()
        .WithSummary("Update a saved link's metadata, tags, notes, or status");

        group.MapDelete("/saved/{id}", async (string id, CancellationToken ct) =>
        {
            var removed = await _savedLinks.DeleteAsync(id, ct);
            return removed ? Results.Ok(new { removed = true, id }) : Results.NotFound(new { error = "Saved link not found." });
        })
        .AllowWithoutCovePermission()
        .WithSummary("Delete a saved link");

        group.MapPost("/saved/bulk", async ([FromBody] SavedLinksBulkRequest request, CancellationToken ct) =>
        {
            var affected = await _savedLinks.BulkAsync(request, ct);
            return Results.Ok(new { affected });
        })
        .AllowWithoutCovePermission()
        .WithSummary("Perform a bulk action on saved links (archive, unarchive, delete, addTag, removeTag, setPriority)");

        group.MapPost("/saved/enqueue", async (
            [FromBody] SavedLinksEnqueueRequest request,
            IDownloaderService downloaderService,
            IExtensionServiceScopeFactory scopeFactory,
            IJobService jobService,
            CancellationToken ct) =>
        {
            var result = await _savedLinks.EnqueueAsync(request, _queueService, downloaderService, scopeFactory, jobService, ct);
            return Results.Accepted(value: result);
        })
        .AllowWithoutCovePermission()
        .WithSummary("Re-add saved links to the persistent download queue or x-archive companion");

        group.MapPost("/saved/recheck", async (
            [FromBody] SavedLinksRecheckRequest? request,
            IDownloaderService downloaderService,
            HttpContext http,
            CancellationToken ct) =>
        {
            var result = await _savedLinks.RecheckAsync(
                request ?? new SavedLinksRecheckRequest(),
                downloaderService,
                http.RequestServices,
                ct);
            return Results.Ok(result);
        })
        .AllowWithoutCovePermission()
        .WithSummary("Re-check downloader, scraper, and companion support for saved links");

        group.MapGet("/saved/export", async ([FromQuery] string? format, CancellationToken ct) =>
        {
            var (contentType, fileName, content) = await _savedLinks.ExportAsync(format, ct);
            return Results.File(Encoding.UTF8.GetBytes(content), contentType, fileName);
        })
        .AllowWithoutCovePermission()
        .WithSummary("Export Save for Later links as JSON or plain-text URLs");

        group.MapGet("/sessions", async (CancellationToken ct) =>
        {
            var sessions = await _sessionVault.ListRedactedAsync(ct);
            return Results.Ok(new { sessions });
        })
        .AllowWithoutCovePermission()
        .WithSummary("List pushed site sessions (redacted)")
        .WithDescription("Returns redacted metadata for pushed site sessions (cookie names, count, User-Agent, expiry, and barrier status; never raw cookie values).");

        group.MapPost("/sessions", async ([FromBody] PushSiteSessionRequest request, CancellationToken ct) =>
        {
            var (ok, error, session) = await _sessionVault.PushAsync(request, ct);
            if (!ok)
                return Results.BadRequest(new { error });
            return Results.Ok(session);
        })
        .AllowWithoutCovePermission()
        .WithSummary("Push scoped site session cookies and User-Agent")
        .WithDescription("Validates and stores allowlisted functional session/consent cookies and matching browser User-Agent for a supported downloader site.");

        group.MapDelete("/sessions/{siteKey}", async (string siteKey, CancellationToken ct) =>
        {
            var removed = await _sessionVault.DeleteAsync(siteKey, ct);
            return removed ? Results.Ok(new { removed = true, siteKey }) : Results.NotFound(new { error = "Session not found." });
        })
        .AllowWithoutCovePermission()
        .WithSummary("Delete a pushed site session")
        .WithDescription("Removes a stored site session from the extension session vault.");

        group.MapGet("/access/capabilities", (HttpContext http) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: false) is { } denied)
                return denied;

            return Results.Ok(new
            {
                protocolVersion = AccessWire.ProtocolVersion,
                sessionPush = true,
                netscapeImport = true,
                encryptedPersistence = true,
                structuredCookies = true,
                partitionedCookies = "browser-only",
                sessionHeadersByExactUri = true,
                supportedSiteKeys = SitePolicyRegistry.SupportedSiteKeys,
                resolverBackends = new[] { "native", "yt-dlp" },
                browserWorker = false,
                storeState = _sessionVault.StoreState
            });
        })
        .AllowWithoutCovePermission()
        .WithSummary("Get access/session v2 capabilities");

        group.MapGet("/sessions/v2", async (HttpContext http, CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: false) is { } denied)
                return denied;

            var sessions = await _sessionVault.ListStatusV2Async(ct);
            return Results.Ok(new { storeState = _sessionVault.StoreState, sessions });
        })
        .AllowWithoutCovePermission()
        .WithSummary("List v2 redacted site session statuses");

        group.MapPost("/sessions/v2", async (HttpContext http, CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: true) is { } denied)
                return denied;

            const int MaxBodyBytes = 64 * 1024;
            if (http.Request.ContentLength is > MaxBodyBytes)
                return Results.Json(new { code = "PAYLOAD_TOO_LARGE" }, statusCode: StatusCodes.Status413PayloadTooLarge);

            using var ms = new MemoryStream();
            var buf = new byte[8192];
            int read;
            while ((read = await http.Request.Body.ReadAsync(buf, ct)) > 0)
            {
                if (ms.Length + read > MaxBodyBytes)
                    return Results.Json(new { code = "PAYLOAD_TOO_LARGE" }, statusCode: StatusCodes.Status413PayloadTooLarge);
                ms.Write(buf, 0, read);
            }

            PushSiteSessionV2Request? dto;
            try
            {
                dto = JsonSerializer.Deserialize<PushSiteSessionV2Request>(
                    Encoding.UTF8.GetString(ms.ToArray()),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            }
            catch
            {
                return Results.BadRequest(new { code = "INVALID_JSON" });
            }

            if (dto == null)
                return Results.BadRequest(new { code = "INVALID_PAYLOAD" });

            var (ok, code, error, status) = await _sessionVault.PushV2Async(AccessOwner.DefaultDesktopScope, dto, ct);
            if (!ok)
                return Results.BadRequest(new { code = code ?? "INVALID_SESSION", error });

            return Results.Ok(status);
        })
        .AllowWithoutCovePermission()
        .WithSummary("Push scoped v2 site session");

        group.MapPost("/sessions/v2/import-netscape", async (HttpContext http, CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: true) is { } denied)
                return denied;

            const int MaxBodyBytes = 80 * 1024;
            if (http.Request.ContentLength is > MaxBodyBytes)
                return Results.Json(new { code = "PAYLOAD_TOO_LARGE" }, statusCode: StatusCodes.Status413PayloadTooLarge);

            using var ms = new MemoryStream();
            var buf = new byte[8192];
            int read;
            while ((read = await http.Request.Body.ReadAsync(buf, ct)) > 0)
            {
                if (ms.Length + read > MaxBodyBytes)
                    return Results.Json(new { code = "PAYLOAD_TOO_LARGE" }, statusCode: StatusCodes.Status413PayloadTooLarge);
                ms.Write(buf, 0, read);
            }

            ImportNetscapeCookiesRequest? dto;
            try
            {
                dto = JsonSerializer.Deserialize<ImportNetscapeCookiesRequest>(
                    Encoding.UTF8.GetString(ms.ToArray()),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            }
            catch
            {
                return Results.BadRequest(new { code = "INVALID_JSON" });
            }

            if (dto == null)
                return Results.BadRequest(new { code = "INVALID_PAYLOAD" });

            var (ok, code, error, result) = await _sessionVault.ImportNetscapeAsync(AccessOwner.DefaultDesktopScope, dto, ct);
            if (!ok)
                return Results.BadRequest(new { code = code ?? "IMPORT_FAILED", error });

            return Results.Ok(result);
        })
        .AllowWithoutCovePermission()
        .WithSummary("Import Netscape cookies.txt into encrypted v2 session vault");

        group.MapPost("/sessions/v2/{siteKey}/test", async (HttpContext http, string siteKey, CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: true) is { } denied)
                return denied;

            var policy = SitePolicyRegistry.TryGetBySiteKey(siteKey);
            if (policy == null)
                return Results.BadRequest(new { code = "UNSUPPORTED_SITE" });

            var probeHost = policy.PageHosts.FirstOrDefault() ?? policy.SiteKey;
            var probeUri = new Uri($"https://{probeHost}/");
            try
            {
                using var probeClient = UrlPolicy.CreateSafeHttpClientCore();
                await RequestExecutor.FetchDocumentAsync(probeClient, probeUri, AccessOperation.SessionProbe, ct);
                await _sessionVault.MarkValidationResultAsync(policy.SiteKey, validated: true, ct: ct);
                await _queueService.RepairQueue.WakeSiteAsync(policy.SiteKey, DateTimeOffset.UtcNow, ct);
            }
            catch (Exception ex) when (AccessWire.TryRead(ex, out var failure))
            {
                var state = failure!.Kind switch
                {
                    AccessKind.RateLimited => "RATE_LIMITED",
                    AccessKind.ChallengeRequired => "CHALLENGE_REQUIRED",
                    AccessKind.LoginRequired => "LOGIN_REQUIRED",
                    AccessKind.AgeConfirmationRequired => "AGE_CONFIRMATION_REQUIRED",
                    _ => "READY"
                };
                await _sessionVault.MarkValidationResultAsync(
                    policy.SiteKey,
                    validated: false,
                    barrierState: state,
                    barrierMessage: failure.Code,
                    retryAt: failure.RetryAt,
                    ct: ct);
            }
            catch
            {
                await _sessionVault.MarkValidationResultAsync(
                    policy.SiteKey,
                    validated: false,
                    barrierState: "READY",
                    barrierMessage: "SESSION_PROBE_FAILED",
                    ct: ct);
            }

            var updated = (await _sessionVault.ListStatusV2Async(ct))
                .FirstOrDefault(s => string.Equals(s.SiteKey, policy.SiteKey, StringComparison.OrdinalIgnoreCase));
            return updated != null ? Results.Ok(updated) : Results.NotFound(new { code = "SESSION_NOT_FOUND" });
        })
        .AllowWithoutCovePermission()
        .WithSummary("Run one controlled probe to validate a pushed site session");

        group.MapDelete("/sessions/v2/{siteKey}", async (HttpContext http, string siteKey, CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: true) is { } denied)
                return denied;

            _ = await _sessionVault.DeleteAsync(siteKey, ct);
            return Results.NoContent();
        })
        .AllowWithoutCovePermission()
        .WithSummary("Delete a v2 pushed site session");

        group.MapGet("/metadata-repairs", async (HttpContext http, CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: false) is { } denied)
                return denied;

            var jobs = await _queueService.RepairQueue.ListAsync(ct);
            return Results.Ok(new { jobs });
        })
        .AllowWithoutCovePermission()
        .WithSummary("List pending/completed post-import metadata repair jobs");
    }

    public static List<string> ExtractUrls(string? rawText, IEnumerable<string>? urls)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (urls != null)
        {
            foreach (var u in urls)
            {
                var cleaned = CleanUrl(u);
                if (!string.IsNullOrEmpty(cleaned))
                    set.Add(cleaned);
            }
        }

        if (!string.IsNullOrWhiteSpace(rawText))
        {
            foreach (Match m in UrlExtractRegex.Matches(rawText))
            {
                var cleaned = CleanUrl(m.Value);
                if (!string.IsNullOrEmpty(cleaned))
                    set.Add(cleaned);
            }
        }

        return [.. set];
    }

    private static string CleanUrl(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var trimmed = raw.Trim().TrimEnd('.', ',', ';', ':', '!', '?', ')', ']', '}', '>');
        return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? uri.AbsoluteUri
            : string.Empty;
    }

    public static async Task<int?> CreateEntityWithMetadataAsync(
        DownloaderEntity entity,
        string url,
        string title,
        int? studioId,
        List<int>? tagIds,
        List<int>? performerIds,
        IVideoRepository videoRepo,
        IGalleryRepository galleryRepo,
        IImageRepository imageRepo,
        IAudioRepository audioRepo,
        CancellationToken ct,
        int? groupId = null)
    {
        var distinctTags = tagIds?.Where(id => id > 0).Distinct().ToArray() ?? [];
        var distinctPerformers = performerIds?.Where(id => id > 0).Distinct().ToArray() ?? [];

        switch (entity)
        {
            case DownloaderEntity.Video:
            {
                var video = new Video
                {
                    Title = title,
                    Organized = false,
                    Urls = [new VideoUrl { Url = url }],
                    StudioId = studioId,
                    TagIds = distinctTags,
                    PerformerIds = distinctPerformers
                };
                foreach (var tid in distinctTags)
                    video.VideoTags.Add(new VideoTag { TagId = tid });
                foreach (var pid in distinctPerformers)
                    video.VideoPerformers.Add(new VideoPerformer { PerformerId = pid });
                if (groupId is > 0)
                {
                    video.GroupItems.Add(new GroupItem
                    {
                        GroupId = groupId.Value,
                        OrderIndex = 0,
                        Kind = GroupItemKind.Video,
                        HostType = "video",
                        Title = title
                    });
                }
                var created = await videoRepo.AddAsync(video, ct);
                return created.Id;
            }
            case DownloaderEntity.Gallery:
            {
                var gallery = new Gallery
                {
                    Title = title,
                    Organized = false,
                    Urls = [new GalleryUrl { Url = url }],
                    StudioId = studioId,
                    TagIds = distinctTags,
                    PerformerIds = distinctPerformers,
                    TagCount = distinctTags.Length,
                    PerformerCount = distinctPerformers.Length
                };
                foreach (var tid in distinctTags)
                    gallery.GalleryTags.Add(new GalleryTag { TagId = tid });
                foreach (var pid in distinctPerformers)
                    gallery.GalleryPerformers.Add(new GalleryPerformer { PerformerId = pid });
                var created = await galleryRepo.AddAsync(gallery, ct);
                return created.Id;
            }
            case DownloaderEntity.Image:
            {
                var image = new Image
                {
                    Title = title,
                    Organized = false,
                    Urls = [new ImageUrl { Url = url }],
                    StudioId = studioId,
                    TagIds = distinctTags,
                    PerformerIds = distinctPerformers,
                    TagCount = distinctTags.Length,
                    PerformerCount = distinctPerformers.Length
                };
                foreach (var tid in distinctTags)
                    image.ImageTags.Add(new ImageTag { TagId = tid });
                foreach (var pid in distinctPerformers)
                    image.ImagePerformers.Add(new ImagePerformer { PerformerId = pid });
                var created = await imageRepo.AddAsync(image, ct);
                return created.Id;
            }
            case DownloaderEntity.Audio:
            {
                var audio = new Audio
                {
                    Title = title,
                    Organized = false,
                    Urls = [new AudioUrl { Url = url }],
                    StudioId = studioId,
                    TagIds = distinctTags,
                    PerformerIds = distinctPerformers
                };
                foreach (var tid in distinctTags)
                    audio.AudioTags.Add(new AudioTag { TagId = tid });
                foreach (var pid in distinctPerformers)
                    audio.AudioPerformers.Add(new AudioPerformer { PerformerId = pid });
                var created = await audioRepo.AddAsync(audio, ct);
                return created.Id;
            }
            default:
                return null;
        }
    }
}

public sealed class BatchQueueApiRequest
{
    public string? RawText { get; set; }
    public List<string>? Urls { get; set; }
    public List<BatchQueueItemInput>? Items { get; set; }
    public string? Entity { get; set; }
    public string? QualityId { get; set; }
    public List<int>? TagIds { get; set; }
    public int? StudioId { get; set; }
    public int? GroupId { get; set; }
    public List<int>? PerformerIds { get; set; }
    public bool? AutoApplyMetadata { get; set; }
    public bool? AllowDuplicates { get; set; }
    public bool? AutoStart { get; set; }
    public bool? CreateMissingTags { get; set; }
    public bool? CreateMissingPerformers { get; set; }
    public bool? CreateMissingStudio { get; set; }
    public bool? MarkOrganized { get; set; }
    public bool? HydratePerformers { get; set; }
    public BatchGenerateOptionsDto? Generate { get; set; }
}

public sealed class BatchMatchApiRequest
{
    public string? RawText { get; set; }
    public List<string>? Urls { get; set; }
}
