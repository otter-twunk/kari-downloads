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
    public const string ReadPermission = "system.read";
    public const string QueueMutationPermission = "jobs.run";
    public const string SessionMutationPermission = "system.settings.write";

    public static bool HasPermission(CovePrincipal? principal, string permission)
    {
        if (principal == null)
            return false;
        if (principal.Kind == PrincipalKind.System)
            return true;
        if (principal.Permissions != null &&
            (principal.Permissions.Contains("*") || principal.Permissions.Contains(permission)))
            return true;
        if (principal.Roles != null &&
            (principal.Roles.Contains("Owner") || principal.Roles.Contains("Admin")))
            return true;
        return false;
    }

    public static string? ResolveActor(HttpContext http)
    {
        var principal = http.RequestServices?.GetService<ICurrentPrincipalAccessor>()?.Current;
        if (principal != null)
        {
            if (!string.IsNullOrWhiteSpace(principal.Username))
                return principal.Username.Trim();
            if (principal.UserId.HasValue)
                return $"user:{principal.UserId.Value}";
            if (principal.Kind == PrincipalKind.System)
                return "system";
        }

        var name = http.User?.Identity?.Name;
        return string.IsNullOrWhiteSpace(name) ? null : name.Trim();
    }

    public static bool MatchesIfNoneMatch(HttpContext http, string etag)
    {
        if (string.IsNullOrWhiteSpace(etag))
            return false;
        if (!http.Request.Headers.TryGetValue("If-None-Match", out var rawValues))
            return false;
        foreach (var raw in rawValues)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (part == "*" || string.Equals(part, etag, StringComparison.Ordinal))
                    return true;
            }
        }
        return false;
    }

    public static IResult? EnsureAuthorized(HttpContext http, bool isMutation, string? requiredPermission = null)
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

        if (!string.IsNullOrWhiteSpace(requiredPermission) && covePrincipal != null && !HasPermission(covePrincipal, requiredPermission))
            return Results.Json(new { code = "PERMISSION_DENIED", requiredPermission }, statusCode: StatusCodes.Status403Forbidden);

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
    private readonly BatchStagingService _stagingService = new();
    private readonly IdempotencyCacheService _idempotencyCache = new();
    private readonly ThumbnailProxyService _thumbnailProxy = new();
    private readonly KariDownloadsBridgeHub _bridgeHub;
    private IExtensionServiceExchange? _exchange;
    private IExtensionServiceScopeFactory? _scopeFactory;
    private IExtensionStore? _store;

    public BatchDownloaderExtension()
    {
        _queueService = new BatchDownloadQueueService(_loopbackClient);
        _savedLinks = new SavedLinksService(null, _loopbackClient);
        _queueService.AttachSavedLinks(_savedLinks);
        _queueService.AttachSessionVault(_sessionVault);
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
    public BatchStagingService StagingService => _stagingService;
    public IdempotencyCacheService IdempotencyCache => _idempotencyCache;
    public ThumbnailProxyService ThumbnailProxy => _thumbnailProxy;

    public void SetStore(IExtensionStore store)
    {
        _store = store;
        _queueService.AttachStore(store);
        _sessionVault.AttachStore(store);
        _savedLinks.AttachStore(store);
        _stagingService.AttachStore(store);
        _idempotencyCache.AttachStore(store);
    }

    public override void ConfigureServices(IServiceCollection services, ExtensionContext context)
    {
        if (context.Configuration != null)
        {
            var maxItems = int.TryParse(context.Configuration["maxFinishedQueueItems"], out var mi) ? mi : 500;
            var retDays = int.TryParse(context.Configuration["finishedQueueRetentionDays"], out var rd) ? rd : 30;
            _queueService.ConfigureRetention(maxItems, retDays);
        }

        services.AddSingleton(_queueService);
        services.AddSingleton(_sessionVault);
        services.AddSingleton(_savedLinks);
        services.AddSingleton(_stagingService);
        services.AddSingleton(_idempotencyCache);
        services.AddSingleton(_thumbnailProxy);
        services.AddSingleton(_loopbackClient);
    }

    public override async Task InitializeAsync(IServiceProvider services, CancellationToken ct = default)
    {
        _scopeFactory = services.GetService<IExtensionServiceScopeFactory>();
        _exchange = services.GetService<IExtensionServiceExchange>();
        DedicatedDownloaderMatcher.AttachExtensionManager(services.GetService<ExtensionManager>());
        if (_store != null)
            _sessionVault.AttachProtection(_store, ProtectedSessionStore.CreateDefaultProtector(services));
        _exchange?.Publish(Id, _bridgeHub.AsDelegate());
        KariDownloads.Shared.KariDownloadsBridge.AttachServices(services);

        // Eagerly warm-hydrate persistent lists on startup (failures leave _hydrated = false for retry).
        await _queueService.TryWarmHydrateAsync(ct);
        await _savedLinks.TryWarmHydrateAsync(ct);
        await _stagingService.TryWarmHydrateAsync(ct);
        await _idempotencyCache.TryWarmHydrateAsync(ct);
    }

    public override async Task ShutdownAsync(CancellationToken ct = default)
    {
        DedicatedDownloaderMatcher.AttachExtensionManager(null);
        _exchange?.WithdrawAll(Id);
        await _queueService.ShutdownAsync();
        if (_scopeFactory != null)
        {
            try
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                await _loopbackClient.RevokeActiveTokenAsync(scope.ServiceProvider);
            }
            catch (Exception ex) when (BatchDownloadQueueService.IsExtensionContainerRetired(ex))
            {
                // Container already retired during hot-reload or shutdown.
            }
        }
        _loopbackClient.Dispose();
        _savedLinks.Dispose();
        _thumbnailProxy.Dispose();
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

        group.MapGet("/info", (HttpContext http) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: false, AccessApiPolicy.ReadPermission) is { } denied)
                return denied;

            var principal = http.RequestServices?.GetService<ICurrentPrincipalAccessor>()?.Current;
            var canRead = AccessApiPolicy.HasPermission(principal, AccessApiPolicy.ReadPermission);
            var canQueue = AccessApiPolicy.HasPermission(principal, AccessApiPolicy.QueueMutationPermission);
            var canManageSessions = AccessApiPolicy.HasPermission(principal, AccessApiPolicy.SessionMutationPermission);

            return Results.Ok(new
            {
                id = Id,
                version = Version,
                features = new[]
                {
                    "queue",
                    "queue-polling-etag",
                    "queue-changes",
                    "queue-changes-retention",
                    "queue-filtering",
                    "queue-retention",
                    "queue-reorder",
                    "queue-item-patch",
                    "match-preflight",
                    "idempotency-keys",
                    "staging-persistence",
                    "staging-revisions",
                    "staging-append",
                    "saved-links",
                    "saved-mine-filter",
                    "unified-saved-tags",
                    "thumbnail-proxy",
                    "typed-error-codes",
                    "x-archive-companion",
                    "sessions-v2",
                    "metadata-repairs",
                },
                enums = new
                {
                    runnerStatus = new[] { "Idle", "Running", "Paused", "WaitingForAccess" },
                    itemStatus = new[] { "Pending", "Running", "Completed", "Skipped", "Failed" },
                    stage = new[] { "Pending", "WaitingForAccess", "Downloading", "Completed", "ForwardedToCompanion", "Failed", "Skipped" },
                    errorCode = new[] { "UNSUPPORTED", "DUPLICATE", "HTTP_4XX", "HTTP_5XX", "GEO_BLOCKED", "REMOVED", "ACCESS_REQUIRED", "RATE_LIMITED", "IMPORT_FAILED" },
                    skippedCode = new[] { "INVALID_URL", "UNSUPPORTED", "ALREADY_QUEUED", "DUPLICATE_IN_LIBRARY", "MATCH_FAILED" },
                    savedStatus = new[] { "Saved", "Queued", "Forwarded", "Downloaded", "Archived" },
                    savedSupport = new[] { "Supported", "Unsupported", "Unknown" },
                    entity = new[] { "Video", "Gallery", "Image", "Audio" },
                },
                capabilities = new
                {
                    autoApplyMetadataEntities = new[] { "Video" },
                    progressScale = "0-100",
                    idempotencyWindowHours = 24,
                    queueChangesRetentionDays = _queueService.FinishedRetentionDays,
                },
                permissions = new
                {
                    canRead,
                    canQueue,
                    canManageSaved = canQueue,
                    canManageSessions,
                },
            });
        })
        .RequireCovePermission(AccessApiPolicy.ReadPermission)
        .WithSummary("Get extension version, advertised features, enums, and caller permissions");

        group.MapPost("/match", async (
            HttpContext http,
            BatchMatchApiRequest request,
            IDownloaderService downloaderService,
            CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: false, AccessApiPolicy.ReadPermission) is { } denied)
                return denied;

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
                    IReadOnlyList<Cove.Core.DTOs.DownloaderMatchDto> urlMatches;
                    string? matchError = null;
                    try
                    {
                        urlMatches = await DedicatedDownloaderMatcher.MatchUrlAsync(matchUrl, downloaderService, ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        urlMatches = [];
                        matchError = ex.Message;
                    }

                    var best = SelectPreferredMatch(urlMatches);
                    var isCompanion = xInfo.IsXStatus
                        || string.Equals(best?.DownloaderId, "karinauts.downloaders.xcom.video", StringComparison.OrdinalIgnoreCase)
                        || LinkMetadataFetcher.IsSyntheticCompanionLabel(best?.Label);
                    var normalizedUrl = best?.NormalizedUrl ?? matchUrl;

                    var isDuplicate = false;
                    string? duplicateReason = null;
                    if (best != null && !isCompanion)
                    {
                        var preflight = await _loopbackClient.TryPreflightAsync(
                            http.RequestServices,
                            normalizedUrl,
                            best.SupportedEntity,
                            ct);
                        isDuplicate = preflight.IsDuplicate;
                        duplicateReason = preflight.DuplicateReason;
                    }

                    results[index] = new
                    {
                        url,
                        matched = best != null,
                        downloaderId = best?.DownloaderId,
                        downloaderName = best?.DownloaderName,
                        companionTarget = isCompanion ? "x-archive" : null,
                        supportedEntity = best?.SupportedEntity,
                        normalizedUrl,
                        label = best?.Label ?? url,
                        sourceUrl = best?.SourceUrl,
                        qualityOptions = best?.QualityOptions,
                        isDuplicate,
                        duplicateReason,
                        error = matchError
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
        .RequireCovePermission(AccessApiPolicy.ReadPermission)
        .WithSummary("Inspect URLs against installed Cove downloaders")
        .WithDescription("Extracts HTTP/HTTPS URLs from rawText or urls and matches each URL against registered IDownloaderProvider extensions concurrently.");

        group.MapGet("/queue", async (
            HttpContext http,
            [FromQuery] string? status,
            [FromQuery] DateTimeOffset? since,
            [FromQuery] bool? mine,
            [FromQuery] int? page,
            [FromQuery] int? pageSize,
            CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: false, AccessApiPolicy.ReadPermission) is { } denied)
                return denied;

            var hasQuery = !string.IsNullOrWhiteSpace(status) || since.HasValue || mine == true || page.HasValue || pageSize.HasValue;
            var query = hasQuery
                ? new BatchQueueQuery(status, since, mine == true, AccessApiPolicy.ResolveActor(http), page, pageSize)
                : null;

            var state = await _queueService.GetStateAsync(query, ct);
            http.Response.Headers.ETag = state.ETag;
            if (AccessApiPolicy.MatchesIfNoneMatch(http, state.ETag))
                return Results.StatusCode(StatusCodes.Status304NotModified);

            return Results.Ok(state);
        })
        .RequireCovePermission(AccessApiPolicy.ReadPermission)
        .WithSummary("Get persistent batch download queue state")
        .WithDescription("Returns the persistent download queue status, counters, and items. Supports status, since, mine, page, pageSize filters and ETag / If-None-Match 304 responses.");

        group.MapGet("/queue/changes", async (
            HttpContext http,
            [FromQuery] DateTimeOffset? since,
            [FromQuery] bool? mine,
            CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: false, AccessApiPolicy.ReadPermission) is { } denied)
                return denied;

            var actor = mine == true ? AccessApiPolicy.ResolveActor(http) : null;
            var changes = await _queueService.GetChangesAsync(since, actor, ct);
            if (changes.Resync)
            {
                return Results.Json(
                    new
                    {
                        code = "CHANGES_WINDOW_EXPIRED",
                        resync = true,
                        oldestAvailableSince = changes.OldestAvailableSince,
                        retentionDays = changes.RetentionDays,
                    },
                    statusCode: StatusCodes.Status410Gone);
            }

            http.Response.Headers.ETag = changes.ETag;
            if (AccessApiPolicy.MatchesIfNoneMatch(http, changes.ETag))
                return Results.StatusCode(StatusCodes.Status304NotModified);

            return Results.Ok(changes);
        })
        .RequireCovePermission(AccessApiPolicy.ReadPermission)
        .WithSummary("Get incremental queue changes since a timestamp")
        .WithDescription("Returns queue summary counters plus only items updated after the given ISO-8601 since timestamp. Returns 410 Gone with resync=true when since predates the retention window.");

        group.MapPost("/queue", async (
            HttpContext http,
            BatchQueueApiRequest request,
            IDownloaderService downloaderService,
            IExtensionServiceScopeFactory scopeFactory,
            IJobService jobService,
            CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: true, AccessApiPolicy.QueueMutationPermission) is { } denied)
                return denied;

            var hasUrls = !string.IsNullOrWhiteSpace(request.RawText)
                || (request.Urls is { Count: > 0 })
                || (request.Items is { Count: > 0 });

            if (!hasUrls)
            {
                return Results.BadRequest(new { error = "No valid URLs provided in request." });
            }

            var actor = AccessApiPolicy.ResolveActor(http);

            if (request.DryRun == true)
            {
                var dryResult = await _queueService.EnqueueAsync(
                    request,
                    downloaderService,
                    scopeFactory: null,
                    jobService: null,
                    ct,
                    addedBy: actor,
                    serviceProvider: http.RequestServices);

                return Results.Ok(new
                {
                    dryRun = true,
                    jobId = (string?)null,
                    queuedCount = dryResult.QueuedCount,
                    skippedCount = dryResult.SkippedCount,
                    queued = dryResult.Queued.Select(q => new { q.Id, q.Url, entity = q.Entity, q.Label, q.EntityId, q.AddedBy }),
                    skipped = dryResult.Skipped,
                    queue = dryResult.Queue
                });
            }

            var idempotencyKey = http.Request.Headers["Idempotency-Key"].FirstOrDefault();
            var (replayed, statusCode, bodyJson) = await _idempotencyCache.ExecuteAsync(
                "POST /queue",
                actor,
                idempotencyKey,
                async () =>
                {
                    var result = await _queueService.EnqueueAsync(
                        request,
                        downloaderService,
                        scopeFactory,
                        jobService,
                        ct,
                        addedBy: actor,
                        serviceProvider: http.RequestServices);

                    object payload = new
                    {
                        jobId = result.JobId,
                        queuedCount = result.QueuedCount,
                        skippedCount = result.SkippedCount,
                        queued = result.Queued.Select(q => new { q.Id, q.Url, entity = q.Entity, q.Label, q.EntityId, q.AddedBy }),
                        skipped = result.Skipped,
                        queue = result.Queue
                    };
                    return (StatusCodes.Status202Accepted, payload);
                },
                ct);

            if (replayed)
                http.Response.Headers["Idempotency-Replayed"] = "true";

            return Results.Content(bodyJson, "application/json", Encoding.UTF8, statusCode);
        })
        .RequireCovePermission(AccessApiPolicy.QueueMutationPermission)
        .WithSummary("Add URLs to the persistent batch download queue")
        .WithDescription("Matches URLs concurrently, appends them to the persistent download queue, and starts or continues background processing. Supports dryRun=true and Idempotency-Key header.");

        group.MapPatch("/queue/{itemId}", async (
            HttpContext http,
            string itemId,
            [FromBody] BatchQueueItemUpdateRequest request,
            CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: true, AccessApiPolicy.QueueMutationPermission) is { } denied)
                return denied;

            var result = await _queueService.PatchItemAsync(itemId, request, ct);
            if (result.StatusCode != StatusCodes.Status200OK)
                return Results.Json(new { code = result.Code, error = result.Error }, statusCode: result.StatusCode);

            return Results.Ok(result.Item);
        })
        .RequireCovePermission(AccessApiPolicy.QueueMutationPermission)
        .WithSummary("Edit a pending queue item's quality, entity, or metadata IDs")
        .WithDescription("Updates quality, entity, label, or Cove metadata IDs on a Pending queue item. Returns 404 if not found or 409 if not Pending.");

        group.MapGet("/queue/{itemId}/thumbnail", async (
            HttpContext http,
            string itemId,
            CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: false, AccessApiPolicy.ReadPermission) is { } denied)
                return denied;

            var item = await _queueService.GetItemByIdAsync(itemId, ct);
            if (item == null)
                return Results.NotFound(new { code = "QUEUE_ITEM_NOT_FOUND", error = $"Queue item '{itemId}' was not found." });

            var thumbUrl = item.ThumbnailUrl;
            if (string.IsNullOrWhiteSpace(thumbUrl))
                thumbUrl = await _savedLinks.FindThumbnailForQueueItemAsync(item.Id, item.Url, ct);
            if (string.IsNullOrWhiteSpace(thumbUrl))
            {
                var inline = await KariDownloadsBridge.TryGetInlineVideoMetadataAsync([item.Url, item.SourceUrl, item.RawUrl], ct);
                thumbUrl = inline?.ImageUrl;
            }

            if (string.IsNullOrWhiteSpace(thumbUrl))
                return Results.NotFound(new { code = "THUMBNAIL_NOT_AVAILABLE", error = "No thumbnail available for this queue item." });

            var cached = await _thumbnailProxy.GetOrFetchAsync(thumbUrl, ct);
            if (cached == null)
                return Results.NotFound(new { code = "THUMBNAIL_NOT_AVAILABLE", error = "Thumbnail could not be fetched." });

            http.Response.Headers.CacheControl = "private, max-age=3600";
            return Results.File(cached.Bytes, cached.ContentType);
        })
        .RequireCovePermission(AccessApiPolicy.ReadPermission)
        .WithSummary("Get proxied thumbnail image for a queue item");

        group.MapPost("/queue/pause", async (HttpContext http, CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: true, AccessApiPolicy.QueueMutationPermission) is { } denied)
                return denied;

            var state = await _queueService.PauseAsync(ct);
            return Results.Ok(state);
        })
        .RequireCovePermission(AccessApiPolicy.QueueMutationPermission)
        .WithSummary("Pause the persistent download queue")
        .WithDescription("Pauses queue processing immediately and returns any interrupted download back to Pending so it can be resumed.");

        group.MapPost("/queue/resume", async (
            HttpContext http,
            IExtensionServiceScopeFactory scopeFactory,
            IJobService jobService,
            CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: true, AccessApiPolicy.QueueMutationPermission) is { } denied)
                return denied;

            var state = await _queueService.ResumeAsync(scopeFactory, jobService, ct);
            return Results.Ok(state);
        })
        .RequireCovePermission(AccessApiPolicy.QueueMutationPermission)
        .WithSummary("Resume or start the persistent download queue")
        .WithDescription("Resumes processing Pending items in the persistent download queue.");

        group.MapPost("/queue/finish-after-current", async (
            HttpContext http,
            [FromBody] BatchFinishAfterCurrentRequest? request,
            CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: true, AccessApiPolicy.QueueMutationPermission) is { } denied)
                return denied;

            var state = await _queueService.SetFinishAfterCurrentAsync(request?.Enabled, ct);
            return Results.Ok(state);
        })
        .RequireCovePermission(AccessApiPolicy.QueueMutationPermission)
        .WithSummary("Toggle finish after current job")
        .WithDescription("Configures the download queue to finish the currently active download and then pause before starting the next item.");

        group.MapPost("/queue/skip/{itemId}", async (HttpContext http, string itemId, CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: true, AccessApiPolicy.QueueMutationPermission) is { } denied)
                return denied;

            var (found, state) = await _queueService.TrySkipItemAsync(itemId, ct);
            if (!found)
                return Results.NotFound(new { code = "QUEUE_ITEM_NOT_FOUND", error = $"Queue item '{itemId}' was not found." });
            return Results.Ok(state);
        })
        .RequireCovePermission(AccessApiPolicy.QueueMutationPermission)
        .WithSummary("Skip a specific item in the download queue")
        .WithDescription("Skips a pending or currently downloading item and advances the queue to the next pending item.");

        group.MapPost("/queue/skip-current", async (HttpContext http, CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: true, AccessApiPolicy.QueueMutationPermission) is { } denied)
                return denied;

            var state = await _queueService.SkipCurrentAsync(ct);
            return Results.Ok(state);
        })
        .RequireCovePermission(AccessApiPolicy.QueueMutationPermission)
        .WithSummary("Skip the currently active download job")
        .WithDescription("Cancels the currently running download item, marks it as Skipped, and advances immediately to the next pending item.");

        group.MapPost("/queue/retry/{itemId}", async (
            HttpContext http,
            string itemId,
            IExtensionServiceScopeFactory scopeFactory,
            IJobService jobService,
            CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: true, AccessApiPolicy.QueueMutationPermission) is { } denied)
                return denied;

            var (found, state) = await _queueService.TryRetryFailedOrSkippedAsync(itemId, true, scopeFactory, jobService, ct);
            if (!found)
                return Results.NotFound(new { code = "QUEUE_ITEM_NOT_FOUND", error = $"Queue item '{itemId}' was not found." });
            return Results.Ok(state);
        })
        .RequireCovePermission(AccessApiPolicy.QueueMutationPermission)
        .WithSummary("Retry a failed or skipped item in the download queue")
        .WithDescription("Resets a failed or skipped item to Pending and starts queue processing.");

        group.MapPost("/queue/retry-failed", async (
            HttpContext http,
            IExtensionServiceScopeFactory scopeFactory,
            IJobService jobService,
            CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: true, AccessApiPolicy.QueueMutationPermission) is { } denied)
                return denied;

            var state = await _queueService.RetryFailedOrSkippedAsync(null, true, scopeFactory, jobService, ct);
            return Results.Ok(state);
        })
        .RequireCovePermission(AccessApiPolicy.QueueMutationPermission)
        .WithSummary("Retry all failed and skipped items in the download queue")
        .WithDescription("Resets all Failed and Skipped items to Pending and starts queue processing.");

        group.MapDelete("/queue/{itemId}", async (HttpContext http, string itemId, CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: true, AccessApiPolicy.QueueMutationPermission) is { } denied)
                return denied;

            var (found, state) = await _queueService.TryRemoveItemAsync(itemId, ct);
            if (!found)
                return Results.NotFound(new { code = "QUEUE_ITEM_NOT_FOUND", error = $"Queue item '{itemId}' was not found." });
            return Results.Ok(state);
        })
        .RequireCovePermission(AccessApiPolicy.QueueMutationPermission)
        .WithSummary("Remove an item from the persistent download queue")
        .WithDescription("Removes the specified item from the persistent download queue (cancelling it if currently running).");

        group.MapPost("/queue/clear", async (HttpContext http, [FromQuery] bool? onlyFinished, CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: true, AccessApiPolicy.QueueMutationPermission) is { } denied)
                return denied;

            var state = await _queueService.ClearAsync(onlyFinished ?? true, ct);
            return Results.Ok(state);
        })
        .RequireCovePermission(AccessApiPolicy.QueueMutationPermission)
        .WithSummary("Clear finished or all items from the download queue")
        .WithDescription("Removes completed, skipped, and failed items (or all items when onlyFinished=false) from the persistent download queue.");

        group.MapPost("/queue/reorder", async (HttpContext http, [FromBody] BatchQueueReorderRequest request, CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: true, AccessApiPolicy.QueueMutationPermission) is { } denied)
                return denied;

            var result = await _queueService.TryReorderItemsAsync(request, ct);
            if (result.StatusCode != StatusCodes.Status200OK)
            {
                return Results.Json(
                    new { code = result.Code, error = result.Error, missingIds = result.MissingIds },
                    statusCode: result.StatusCode);
            }

            return Results.Ok(result.State);
        })
        .RequireCovePermission(AccessApiPolicy.QueueMutationPermission)
        .WithSummary("Reorder one or more items in the persistent download queue")
        .WithDescription("Supports single-item and multi-item dynamic reordering via move-top, move-bottom, move-up, move-down, move-before, and move-after. Returns 400 for invalid actions and 404 for unknown IDs.");

        group.MapPost("/queue/generate-options", async (HttpContext http, [FromBody] BatchGenerateOptionsDto request, CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: true, AccessApiPolicy.QueueMutationPermission) is { } denied)
                return denied;

            var state = await _queueService.UpdateGenerateOptionsAsync(request, ct);
            return Results.Ok(state);
        })
        .RequireCovePermission(AccessApiPolicy.QueueMutationPermission)
        .WithSummary("Update post-download generation options for the active queue")
        .WithDescription("Persists updated post-download generation options so they take effect immediately for the current and remaining downloads in the queue.");

        // --- Persistent Paste & Stage list endpoints ---
        group.MapGet("/staging", async (HttpContext http, CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: false, AccessApiPolicy.ReadPermission) is { } denied)
                return denied;

            var state = await _stagingService.GetAsync(ct);
            http.Response.Headers.ETag = state.ETag;
            if (AccessApiPolicy.MatchesIfNoneMatch(http, state.ETag))
                return Results.StatusCode(StatusCodes.Status304NotModified);

            return Results.Ok(state);
        })
        .RequireCovePermission(AccessApiPolicy.ReadPermission)
        .WithSummary("Get persistent Paste & Stage URL list");

        group.MapPut("/staging", async (HttpContext http, [FromBody] BatchStagingStateDto request, CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: true, AccessApiPolicy.QueueMutationPermission) is { } denied)
                return denied;

            var ifMatch = http.Request.Headers.IfMatch.FirstOrDefault();
            var (conflict, saved) = await _stagingService.TrySaveAsync(request, ifMatch, ct);
            http.Response.Headers.ETag = saved.ETag;
            if (conflict)
            {
                return Results.Json(
                    new
                    {
                        code = "STAGING_REVISION_CONFLICT",
                        error = "Staging list was modified by another client.",
                        currentRevision = saved.Revision,
                        state = saved,
                    },
                    statusCode: StatusCodes.Status412PreconditionFailed);
            }

            return Results.Ok(saved);
        })
        .RequireCovePermission(AccessApiPolicy.QueueMutationPermission)
        .WithSummary("Persist Paste & Stage URL list (supports If-Match optimistic concurrency)");

        group.MapPost("/staging/items", async (
            HttpContext http,
            [FromBody] BatchStagingAppendRequest request,
            IDownloaderService downloaderService,
            CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: true, AccessApiPolicy.QueueMutationPermission) is { } denied)
                return denied;

            var actor = AccessApiPolicy.ResolveActor(http);
            var idempotencyKey = http.Request.Headers["Idempotency-Key"].FirstOrDefault();
            long? responseRevision = null;

            var (replayed, statusCode, bodyJson) = await _idempotencyCache.ExecuteAsync(
                "POST /staging/items",
                actor,
                idempotencyKey,
                async () =>
                {
                    var result = await _stagingService.AppendItemsAsync(
                        request,
                        downloaderService,
                        (u, entity, token) => _loopbackClient.TryPreflightAsync(http.RequestServices, u, entity, token),
                        ct);
                    responseRevision = result.Revision;
                    return (StatusCodes.Status200OK, (object?)result);
                },
                ct);

            if (responseRevision.HasValue)
                http.Response.Headers.ETag = BatchStagingService.FormatETag(responseRevision.Value);
            if (replayed)
                http.Response.Headers["Idempotency-Replayed"] = "true";

            return Results.Content(bodyJson, "application/json", Encoding.UTF8, statusCode);
        })
        .RequireCovePermission(AccessApiPolicy.QueueMutationPermission)
        .WithSummary("Append URLs to the staging list server-side with matching, duplicate check, and deduplication")
        .WithDescription("Extracts URLs from urls[] or rawText, matches downloaders and library duplicates, deduplicates against already staged items, and appends atomically. Supports Idempotency-Key header.");

        group.MapDelete("/staging", async (HttpContext http, CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: true, AccessApiPolicy.QueueMutationPermission) is { } denied)
                return denied;

            var ifMatch = http.Request.Headers.IfMatch.FirstOrDefault();
            var (conflict, cleared) = await _stagingService.TryClearAsync(ifMatch, ct);
            http.Response.Headers.ETag = cleared.ETag;
            if (conflict)
            {
                return Results.Json(
                    new
                    {
                        code = "STAGING_REVISION_CONFLICT",
                        error = "Staging list was modified by another client.",
                        currentRevision = cleared.Revision,
                        state = cleared,
                    },
                    statusCode: StatusCodes.Status412PreconditionFailed);
            }

            return Results.Ok(cleared);
        })
        .RequireCovePermission(AccessApiPolicy.QueueMutationPermission)
        .WithSummary("Clear persistent Paste & Stage URL list");

        // --- Persistent Save for Later endpoints ---
        group.MapGet("/saved", async (
            HttpContext http,
            [FromQuery] string? q,
            [FromQuery] string? status,
            [FromQuery] string? support,
            [FromQuery] string? domain,
            [FromQuery] string? entityType,
            [FromQuery] string? tag,
            [FromQuery] string? priority,
            [FromQuery] bool? mine,
            [FromQuery] string? sort,
            [FromQuery] string? dir,
            [FromQuery] int? page,
            [FromQuery] int? pageSize,
            CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: false, AccessApiPolicy.ReadPermission) is { } denied)
                return denied;

            var result = await _savedLinks.QueryAsync(new SavedLinksQuery
            {
                Q = q,
                Status = status,
                Support = support,
                Domain = domain,
                EntityType = entityType,
                Tag = tag,
                Priority = priority,
                Mine = mine == true,
                Actor = mine == true ? AccessApiPolicy.ResolveActor(http) : null,
                Sort = sort,
                Dir = dir,
                Page = page ?? 1,
                PageSize = pageSize ?? 50,
            }, ct);
            return Results.Ok(result);
        })
        .RequireCovePermission(AccessApiPolicy.ReadPermission)
        .WithSummary("Query persistent Save for Later links")
        .WithDescription("Returns filtered, sorted, paginated Save for Later items along with status, support, domain, and tag facets. Supports ?mine=true.");

        group.MapPost("/saved", async (
            [FromBody] SavedLinksAddRequest request,
            IDownloaderService downloaderService,
            HttpContext http,
            CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: true, AccessApiPolicy.QueueMutationPermission) is { } denied)
                return denied;

            var actor = AccessApiPolicy.ResolveActor(http);
            var idempotencyKey = http.Request.Headers["Idempotency-Key"].FirstOrDefault();

            var (replayed, statusCode, bodyJson) = await _idempotencyCache.ExecuteAsync(
                "POST /saved",
                actor,
                idempotencyKey,
                async () =>
                {
                    var result = await _savedLinks.AddAsync(
                        request,
                        downloaderService,
                        http.RequestServices,
                        ct,
                        addedBy: actor);
                    return (StatusCodes.Status200OK, (object?)result);
                },
                ct);

            if (replayed)
                http.Response.Headers["Idempotency-Replayed"] = "true";

            return Results.Content(bodyJson, "application/json", Encoding.UTF8, statusCode);
        })
        .RequireCovePermission(AccessApiPolicy.QueueMutationPermission)
        .WithSummary("Save one or more links for later")
        .WithDescription("Persists supported or unsupported HTTP/HTTPS links with automatic downloader/scraper/companion detection, Cove tag resolution, and best-effort page metadata. Supports Idempotency-Key header.");

        group.MapGet("/saved/{id}/thumbnail", async (HttpContext http, string id, CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: false, AccessApiPolicy.ReadPermission) is { } denied)
                return denied;

            var item = await _savedLinks.GetByIdAsync(id, ct);
            if (item == null)
                return Results.NotFound(new { code = "SAVED_LINK_NOT_FOUND", error = "Saved link not found." });

            if (string.IsNullOrWhiteSpace(item.ThumbnailUrl))
                return Results.NotFound(new { code = "THUMBNAIL_NOT_AVAILABLE", error = "No thumbnail available for this saved link." });

            var cached = await _thumbnailProxy.GetOrFetchAsync(item.ThumbnailUrl, ct);
            if (cached == null)
                return Results.NotFound(new { code = "THUMBNAIL_NOT_AVAILABLE", error = "Thumbnail could not be fetched." });

            http.Response.Headers.CacheControl = "private, max-age=3600";
            return Results.File(cached.Bytes, cached.ContentType);
        })
        .RequireCovePermission(AccessApiPolicy.ReadPermission)
        .WithSummary("Get proxied thumbnail image for a saved link");

        group.MapPatch("/saved/{id}", async (
            HttpContext http,
            string id,
            [FromBody] SavedLinkUpdateRequest request,
            CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: true, AccessApiPolicy.QueueMutationPermission) is { } denied)
                return denied;

            var updated = await _savedLinks.UpdateAsync(id, request, ct, http.RequestServices);
            return updated != null ? Results.Ok(updated) : Results.NotFound(new { code = "SAVED_LINK_NOT_FOUND", error = "Saved link not found." });
        })
        .RequireCovePermission(AccessApiPolicy.QueueMutationPermission)
        .WithSummary("Update a saved link's metadata, tags, notes, or status");

        group.MapDelete("/saved/{id}", async (HttpContext http, string id, CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: true, AccessApiPolicy.QueueMutationPermission) is { } denied)
                return denied;

            var removed = await _savedLinks.DeleteAsync(id, ct);
            return removed ? Results.Ok(new { removed = true, id }) : Results.NotFound(new { code = "SAVED_LINK_NOT_FOUND", error = "Saved link not found." });
        })
        .RequireCovePermission(AccessApiPolicy.QueueMutationPermission)
        .WithSummary("Delete a saved link");

        group.MapPost("/saved/bulk", async (HttpContext http, [FromBody] SavedLinksBulkRequest request, CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: true, AccessApiPolicy.QueueMutationPermission) is { } denied)
                return denied;

            var affected = await _savedLinks.BulkAsync(request, ct, http.RequestServices);
            return Results.Ok(new { affected });
        })
        .RequireCovePermission(AccessApiPolicy.QueueMutationPermission)
        .WithSummary("Perform a bulk action on saved links (archive, unarchive, delete, addTag, removeTag, setPriority)");

        group.MapPost("/saved/enqueue", async (
            HttpContext http,
            [FromBody] SavedLinksEnqueueRequest request,
            IDownloaderService downloaderService,
            IExtensionServiceScopeFactory scopeFactory,
            IJobService jobService,
            CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: true, AccessApiPolicy.QueueMutationPermission) is { } denied)
                return denied;

            var result = await _savedLinks.EnqueueAsync(
                request,
                _queueService,
                downloaderService,
                scopeFactory,
                jobService,
                ct,
                addedBy: AccessApiPolicy.ResolveActor(http),
                serviceProvider: http.RequestServices);
            return Results.Accepted(value: result);
        })
        .RequireCovePermission(AccessApiPolicy.QueueMutationPermission)
        .WithSummary("Re-add saved links to the persistent download queue or x-archive companion");

        group.MapPost("/saved/recheck", async (
            [FromBody] SavedLinksRecheckRequest? request,
            IDownloaderService downloaderService,
            HttpContext http,
            CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: true, AccessApiPolicy.QueueMutationPermission) is { } denied)
                return denied;

            var result = await _savedLinks.RecheckAsync(
                request ?? new SavedLinksRecheckRequest(),
                downloaderService,
                http.RequestServices,
                ct);
            return Results.Ok(result);
        })
        .RequireCovePermission(AccessApiPolicy.QueueMutationPermission)
        .WithSummary("Re-check downloader, scraper, and companion support for saved links");

        group.MapGet("/saved/export", async (HttpContext http, [FromQuery] string? format, CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: false, AccessApiPolicy.ReadPermission) is { } denied)
                return denied;

            var (contentType, fileName, content) = await _savedLinks.ExportAsync(format, ct);
            return Results.File(Encoding.UTF8.GetBytes(content), contentType, fileName);
        })
        .RequireCovePermission(AccessApiPolicy.ReadPermission)
        .WithSummary("Export Save for Later links as JSON or plain-text URLs");

        group.MapGet("/sessions", async (HttpContext http, CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: false, AccessApiPolicy.ReadPermission) is { } denied)
                return denied;

            var sessions = await _sessionVault.ListRedactedAsync(ct);
            return Results.Ok(new { sessions });
        })
        .RequireCovePermission(AccessApiPolicy.ReadPermission)
        .WithSummary("List pushed site sessions (redacted)")
        .WithDescription("Returns redacted metadata for pushed site sessions (cookie names, count, User-Agent, expiry, and barrier status; never raw cookie values).");

        group.MapPost("/sessions", async (HttpContext http, [FromBody] PushSiteSessionRequest request, CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: true, AccessApiPolicy.SessionMutationPermission) is { } denied)
                return denied;

            var (ok, error, session) = await _sessionVault.PushAsync(request, ct);
            if (!ok)
                return Results.BadRequest(new { error });
            if (session != null)
            {
                await _queueService.WakeWaitingSiteAsync(session.SiteKey, ct);
                await _queueService.RepairQueue.WakeSiteAsync(session.SiteKey, DateTimeOffset.UtcNow, ct);
            }
            return Results.Ok(session);
        })
        .RequireCovePermission(AccessApiPolicy.SessionMutationPermission)
        .WithSummary("Push scoped site session cookies and User-Agent (v1)")
        .WithDescription("Validates and stores allowlisted functional session/consent cookies and matching browser User-Agent for a supported downloader site.");

        group.MapDelete("/sessions/{siteKey}", async (HttpContext http, string siteKey, CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: true, AccessApiPolicy.SessionMutationPermission) is { } denied)
                return denied;

            var removed = await _sessionVault.DeleteAsync(siteKey, ct);
            return removed ? Results.Ok(new { removed = true, siteKey }) : Results.NotFound(new { code = "SESSION_NOT_FOUND", error = "Session not found." });
        })
        .RequireCovePermission(AccessApiPolicy.SessionMutationPermission)
        .WithSummary("Delete a pushed site session (v1)")
        .WithDescription("Removes a stored site session from the extension session vault.");

        group.MapGet("/access/capabilities", (HttpContext http) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: false, AccessApiPolicy.ReadPermission) is { } denied)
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
        .RequireCovePermission(AccessApiPolicy.ReadPermission)
        .WithSummary("Get access/session v2 capabilities");

        group.MapGet("/sessions/v2", async (HttpContext http, CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: false, AccessApiPolicy.ReadPermission) is { } denied)
                return denied;

            var sessions = await _sessionVault.ListStatusV2Async(ct);
            return Results.Ok(new { storeState = _sessionVault.StoreState, sessions });
        })
        .RequireCovePermission(AccessApiPolicy.ReadPermission)
        .WithSummary("List v2 redacted site session statuses");

        group.MapPost("/sessions/v2", async (HttpContext http, CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: true, AccessApiPolicy.SessionMutationPermission) is { } denied)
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

            if (status != null)
            {
                await _queueService.WakeWaitingSiteAsync(status.SiteKey, ct);
                await _queueService.RepairQueue.WakeSiteAsync(status.SiteKey, DateTimeOffset.UtcNow, ct);
            }

            return Results.Ok(status);
        })
        .RequireCovePermission(AccessApiPolicy.SessionMutationPermission)
        .WithSummary("Push scoped v2 site session");

        group.MapPost("/sessions/v2/import-netscape", async (HttpContext http, CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: true, AccessApiPolicy.SessionMutationPermission) is { } denied)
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

            if (result != null)
            {
                foreach (var importedSession in result.Imported)
                {
                    await _queueService.WakeWaitingSiteAsync(importedSession.SiteKey, ct);
                    await _queueService.RepairQueue.WakeSiteAsync(importedSession.SiteKey, DateTimeOffset.UtcNow, ct);
                }
            }

            return Results.Ok(result);
        })
        .RequireCovePermission(AccessApiPolicy.SessionMutationPermission)
        .WithSummary("Import Netscape cookies.txt into encrypted v2 session vault");

        group.MapPost("/sessions/v2/{siteKey}/test", async (HttpContext http, string siteKey, CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: true, AccessApiPolicy.SessionMutationPermission) is { } denied)
                return denied;

            var policy = SitePolicyRegistry.TryGetBySiteKey(siteKey);
            if (policy == null)
                return Results.BadRequest(new { code = "UNSUPPORTED_SITE" });

            var probeUri = await _sessionVault.ResolveProbeUriAsync(policy, ct);
            try
            {
                using var probeClient = UrlPolicy.CreateSafeHttpClientCore();
                await RequestExecutor.FetchDocumentAsync(
                    probeClient,
                    probeUri,
                    AccessOperation.SessionProbe,
                    ct,
                    hasRealContent: body => AccessClassifier.HasSessionProbeContent(policy.SiteKey, body));
                await _sessionVault.MarkValidationResultAsync(policy.SiteKey, validated: true, ct: ct);
                await _queueService.WakeWaitingSiteAsync(policy.SiteKey, ct);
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
                    AccessKind.AgeVerificationRequired => "AGE_VERIFICATION_REQUIRED",
                    _ => "READY"
                };
                var message = failure.Kind == AccessKind.ChallengeRequired
                    && probeUri.IdnHost.EndsWith("boyfriendtv.com", StringComparison.OrdinalIgnoreCase)
                    ? "BOYFRIENDTV_COM_CHALLENGE: Cookies are scoped to boyfriendtv.com (behind Cloudflare); sign in on https://www.boyfriend.tv and import cookies from boyfriend.tv instead."
                    : failure.Code;
                await _sessionVault.MarkValidationResultAsync(
                    policy.SiteKey,
                    validated: false,
                    barrierState: state,
                    barrierMessage: message,
                    retryAt: failure.Kind == AccessKind.RateLimited ? failure.RetryAt : null,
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
        .RequireCovePermission(AccessApiPolicy.SessionMutationPermission)
        .WithSummary("Run one controlled probe to validate a pushed site session");

        group.MapDelete("/sessions/v2/{siteKey}", async (HttpContext http, string siteKey, CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: true, AccessApiPolicy.SessionMutationPermission) is { } denied)
                return denied;

            var removed = await _sessionVault.DeleteAsync(siteKey, ct);
            return removed
                ? Results.NoContent()
                : Results.NotFound(new { code = "SESSION_NOT_FOUND", error = $"No stored session for '{siteKey}'." });
        })
        .RequireCovePermission(AccessApiPolicy.SessionMutationPermission)
        .WithSummary("Delete a v2 pushed site session");

        group.MapGet("/metadata-repairs", async (HttpContext http, CancellationToken ct) =>
        {
            if (AccessApiPolicy.EnsureAuthorized(http, isMutation: false, AccessApiPolicy.ReadPermission) is { } denied)
                return denied;

            var jobs = await _queueService.RepairQueue.ListAsync(ct);
            return Results.Ok(new { jobs });
        })
        .RequireCovePermission(AccessApiPolicy.ReadPermission)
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
    public bool? DryRun { get; set; }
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
