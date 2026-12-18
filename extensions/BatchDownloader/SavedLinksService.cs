using System.Text.Json;
using System.Text.Json.Serialization;
using Cove.Core.DTOs;
using Cove.Core.Interfaces;
using Cove.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace BatchDownloader;

public sealed record SavedLinkItemDto
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..12];
    public string Url { get; init; } = string.Empty;
    public string RawUrl { get; init; } = string.Empty;
    public string Domain { get; init; } = string.Empty;

    // Basic Metadata
    public string Title { get; init; } = string.Empty;
    public string? Description { get; init; }
    public string? Notes { get; init; }
    public string? SourceSite { get; init; }
    public string? ThumbnailUrl { get; init; }
    public string EntityType { get; init; } = "Link"; // Video | Gallery | Image | Audio | Link
    public List<string> Tags { get; init; } = [];
    public string Priority { get; init; } = "Normal"; // Low | Normal | High

    // Optional Pre-Selected Cove Metadata
    public int? StudioId { get; init; }
    public int? GroupId { get; init; }
    public List<int>? TagIds { get; init; }
    public List<int>? PerformerIds { get; init; }
    public string? QualityId { get; init; }

    // Capability, Companion & Metadata Fetch State
    public string DownloaderSupport { get; init; } = "Unknown"; // Supported | Unsupported | Unknown
    public string? MatchedDownloaderId { get; init; }
    public string? MatchedDownloaderName { get; init; }
    public string? CompanionTarget { get; init; }               // e.g. "x-archive"
    public string? CompanionBatchId { get; init; }
    public string ScraperSupport { get; init; } = "Unknown";    // Supported | Unsupported | Unknown
    public string? MatchedScraperId { get; init; }
    public string? MatchedScraperName { get; init; }
    public string MetadataFetchStatus { get; init; } = "Skipped"; // Fetched | Skipped | Blocked | Failed
    public DateTimeOffset? LastCheckedAt { get; init; }

    // Lifecycle
    public string Status { get; init; } = "Saved"; // Saved | Queued | Forwarded | Downloaded | Archived
    public int DownloadCount { get; init; }
    public int? ImportedEntityId { get; init; }
    public string? LastQueueItemId { get; init; }
    public string? AddedBy { get; init; }
    public string SourceOrigin { get; init; } = "ManualUI"; // ManualUI | StageTab | QueueTab | ApiClient | Import
    public DateTimeOffset AddedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastQueuedAt { get; init; }
    public DateTimeOffset? ForwardedAt { get; init; }
    public DateTimeOffset? DownloadedAt { get; init; }
}

public sealed record SavedLinksPersistedState
{
    public List<SavedLinkItemDto> Items { get; init; } = [];
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record SavedLinksFacetCount(string Key, int Count);

public sealed record SavedLinksSummaryCounts
{
    public int Total { get; init; }
    public int Active { get; init; }      // Saved + Queued + Forwarded
    public int Saved { get; init; }
    public int Queued { get; init; }
    public int Forwarded { get; init; }
    public int Downloaded { get; init; }
    public int Archived { get; init; }
    public int Supported { get; init; }
    public int Unsupported { get; init; }
    public int Companion { get; init; }
    public int HasScraper { get; init; }
}

public sealed record SavedLinksPageDto
{
    public IReadOnlyList<SavedLinkItemDto> Items { get; init; } = [];
    public int TotalCount { get; init; }
    public int FilteredCount { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 50;
    public int TotalPages { get; init; } = 1;
    public SavedLinksSummaryCounts Counts { get; init; } = new();
    public IReadOnlyList<SavedLinksFacetCount> Domains { get; init; } = [];
    public IReadOnlyList<SavedLinksFacetCount> Tags { get; init; } = [];
}

public sealed class SavedLinksQuery
{
    public string? Q { get; set; }
    public string? Status { get; set; }           // "active" | "Saved" | "Queued" | "Forwarded" | "Downloaded" | "Archived" | "all"
    public string? Support { get; set; }          // "all" | "supported" | "unsupported" | "companion" | "scraper" | "no-scraper"
    public string? Domain { get; set; }
    public string? EntityType { get; set; }
    public string? Tag { get; set; }
    public string? Priority { get; set; }
    public bool Mine { get; set; }
    public string? Actor { get; set; }
    public string? Sort { get; set; }             // "addedAt" | "updatedAt" | "title" | "domain" | "priority"
    public string? Dir { get; set; }              // "desc" | "asc"
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 50;
}

public sealed class SavedLinkInputItem
{
    public string? Url { get; set; }
    public string? Title { get; set; }
    public string? Description { get; set; }
    public string? Notes { get; set; }
    public string? EntityType { get; set; }
    public List<string>? Tags { get; set; }
    public string? Priority { get; set; }
    public int? StudioId { get; set; }
    public int? GroupId { get; set; }
    public List<int>? TagIds { get; set; }
    public List<int>? PerformerIds { get; set; }
    public string? QualityId { get; set; }
    public string? DownloaderId { get; set; }
    public string? DownloaderName { get; set; }
}

public sealed class SavedLinksAddRequest
{
    public string? RawText { get; set; }
    public List<string>? Urls { get; set; }
    public List<SavedLinkInputItem>? Items { get; set; }
    public List<string>? Tags { get; set; }
    public string? Notes { get; set; }
    public string? Priority { get; set; }
    public int? StudioId { get; set; }
    public int? GroupId { get; set; }
    public List<int>? TagIds { get; set; }
    public List<int>? PerformerIds { get; set; }
    public bool FetchMetadata { get; set; } = true;
    public bool AllowDuplicates { get; set; }
    public string? SourceOrigin { get; set; }
}

public sealed record SavedLinksAddResult(
    int AddedCount,
    int DuplicateCount,
    int InvalidCount,
    IReadOnlyList<SavedLinkItemDto> Added,
    IReadOnlyList<SavedLinkItemDto> Duplicates,
    IReadOnlyList<string> Invalid,
    int TotalCount);

public sealed class SavedLinkUpdateRequest
{
    public string? Title { get; set; }
    public string? Description { get; set; }
    public string? Notes { get; set; }
    public string? EntityType { get; set; }
    public List<string>? Tags { get; set; }
    public string? Priority { get; set; }
    public string? Status { get; set; }
    public int? StudioId { get; set; }
    public bool ClearStudioId { get; set; }
    public int? GroupId { get; set; }
    public bool ClearGroupId { get; set; }
    public List<int>? TagIds { get; set; }
    public List<int>? PerformerIds { get; set; }
    public string? QualityId { get; set; }
}

public sealed class SavedLinksBulkRequest
{
    public List<string> Ids { get; set; } = [];
    public string Action { get; set; } = string.Empty; // "archive" | "unarchive" | "delete" | "addTag" | "removeTag" | "setPriority"
    public string? Value { get; set; }
}

public sealed class SavedLinksEnqueueRequest
{
    public List<string> Ids { get; set; } = [];
    public bool AutoStart { get; set; } = true;
    public bool AllowDuplicates { get; set; } = true;
    public bool AutoApplyMetadata { get; set; } = true;
}

public sealed record SavedLinksEnqueueResult(
    int QueuedCount,
    int SkippedCount,
    IReadOnlyList<SavedLinkItemDto> Updated,
    IReadOnlyList<BatchSkippedItemDto> Skipped,
    BatchDownloadQueueStateDto? Queue);

public sealed class SavedLinksRecheckRequest
{
    public List<string>? Ids { get; set; }
    public bool FetchMetadata { get; set; } = true;
}

public sealed record SavedLinksRecheckResult(
    int CheckedCount,
    int NewlySupportedCount,
    IReadOnlyList<SavedLinkItemDto> Updated);

public sealed class SavedLinksService : IDisposable
{
    private const string StoreKey = "saved-links.v1";
    private const string XcomVideoDownloaderId = "karinauts.downloaders.xcom.video";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly SemaphoreSlim _stateLock = new(1, 1);
    private readonly LinkMetadataFetcher _metadataFetcher;
    private readonly LoopbackCoveApiClient? _loopbackClient;
    private readonly bool _ownsFetcher;

    private IExtensionStore? _store;
    private bool _loaded;
    private readonly List<SavedLinkItemDto> _items = [];

    public SavedLinksService() : this(null, null) { }

    internal SavedLinksService(LinkMetadataFetcher? metadataFetcher, LoopbackCoveApiClient? loopbackClient = null)
    {
        _metadataFetcher = metadataFetcher ?? new LinkMetadataFetcher();
        _ownsFetcher = metadataFetcher == null;
        _loopbackClient = loopbackClient;
    }

    public void Dispose()
    {
        if (_ownsFetcher)
            _metadataFetcher.Dispose();
    }

    public void AttachStore(IExtensionStore store)
    {
        _store = store;
        _loaded = false;
    }

    public async Task TryWarmHydrateAsync(CancellationToken ct = default)
    {
        if (_store == null)
            return;

        await _stateLock.WaitAsync(ct);
        try
        {
            await EnsureLoadedUnlockedAsync(CancellationToken.None);
        }
        catch
        {
            // Leave _loaded = false so the next call retries once DB is ready.
        }
        finally
        {
            _stateLock.Release();
        }
    }

    public async Task<SavedLinkItemDto?> GetByIdAsync(string id, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;
        await _stateLock.WaitAsync(ct);
        try
        {
            await EnsureLoadedUnlockedAsync(ct);
            return _items.FirstOrDefault(i => string.Equals(i.Id, id, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            _stateLock.Release();
        }
    }

    public async Task<string?> FindThumbnailForQueueItemAsync(string queueItemId, string url, CancellationToken ct = default)
    {
        await _stateLock.WaitAsync(ct);
        try
        {
            await EnsureLoadedUnlockedAsync(ct);
            var byQueue = _items.FirstOrDefault(i =>
                !string.IsNullOrWhiteSpace(i.LastQueueItemId) &&
                string.Equals(i.LastQueueItemId, queueItemId, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(i.ThumbnailUrl));
            if (byQueue != null)
                return byQueue.ThumbnailUrl;

            var key = CanonicalDedupeKey(url);
            var byUrl = _items.FirstOrDefault(i =>
                string.Equals(CanonicalDedupeKey(i.Url), key, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(i.ThumbnailUrl));
            return byUrl?.ThumbnailUrl;
        }
        finally
        {
            _stateLock.Release();
        }
    }

    public async Task<SavedLinksPageDto> QueryAsync(SavedLinksQuery query, CancellationToken ct = default)
    {
        await _stateLock.WaitAsync(ct);
        try
        {
            await EnsureLoadedUnlockedAsync(ct);

            var counts = ComputeCounts(_items);
            var domains = _items
                .GroupBy(i => i.Domain, StringComparer.OrdinalIgnoreCase)
                .Select(g => new SavedLinksFacetCount(g.Key, g.Count()))
                .OrderByDescending(x => x.Count)
                .ThenBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
                .Take(40)
                .ToList();

            var tags = _items
                .SelectMany(i => i.Tags)
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .GroupBy(t => t, StringComparer.OrdinalIgnoreCase)
                .Select(g => new SavedLinksFacetCount(g.First(), g.Count()))
                .OrderByDescending(x => x.Count)
                .ThenBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
                .Take(60)
                .ToList();

            IEnumerable<SavedLinkItemDto> filtered = _items;

            var status = string.IsNullOrWhiteSpace(query.Status) ? "active" : query.Status.Trim();
            if (string.Equals(status, "active", StringComparison.OrdinalIgnoreCase))
            {
                filtered = filtered.Where(i => i.Status is "Saved" or "Queued" or "Forwarded");
            }
            else if (!string.Equals(status, "all", StringComparison.OrdinalIgnoreCase))
            {
                filtered = filtered.Where(i => string.Equals(i.Status, status, StringComparison.OrdinalIgnoreCase));
            }

            if (!string.IsNullOrWhiteSpace(query.Support) && !string.Equals(query.Support, "all", StringComparison.OrdinalIgnoreCase))
            {
                filtered = query.Support.Trim().ToLowerInvariant() switch
                {
                    "supported" => filtered.Where(i => string.Equals(i.DownloaderSupport, "Supported", StringComparison.OrdinalIgnoreCase)),
                    "unsupported" => filtered.Where(i => !string.Equals(i.DownloaderSupport, "Supported", StringComparison.OrdinalIgnoreCase)),
                    "companion" => filtered.Where(i => !string.IsNullOrWhiteSpace(i.CompanionTarget)),
                    "scraper" => filtered.Where(i => string.Equals(i.ScraperSupport, "Supported", StringComparison.OrdinalIgnoreCase)),
                    "no-scraper" => filtered.Where(i => !string.Equals(i.ScraperSupport, "Supported", StringComparison.OrdinalIgnoreCase)),
                    _ => filtered,
                };
            }

            if (!string.IsNullOrWhiteSpace(query.Domain) && !string.Equals(query.Domain, "all", StringComparison.OrdinalIgnoreCase))
            {
                var d = query.Domain.Trim();
                filtered = filtered.Where(i => string.Equals(i.Domain, d, StringComparison.OrdinalIgnoreCase));
            }

            if (!string.IsNullOrWhiteSpace(query.EntityType) && !string.Equals(query.EntityType, "all", StringComparison.OrdinalIgnoreCase))
            {
                var e = query.EntityType.Trim();
                filtered = filtered.Where(i => string.Equals(i.EntityType, e, StringComparison.OrdinalIgnoreCase));
            }

            if (!string.IsNullOrWhiteSpace(query.Tag) && !string.Equals(query.Tag, "all", StringComparison.OrdinalIgnoreCase))
            {
                var t = query.Tag.Trim();
                filtered = filtered.Where(i => i.Tags.Any(x => string.Equals(x, t, StringComparison.OrdinalIgnoreCase)));
            }

            if (!string.IsNullOrWhiteSpace(query.Priority) && !string.Equals(query.Priority, "all", StringComparison.OrdinalIgnoreCase))
            {
                var p = query.Priority.Trim();
                filtered = filtered.Where(i => string.Equals(i.Priority, p, StringComparison.OrdinalIgnoreCase));
            }

            if (query.Mine && !string.IsNullOrWhiteSpace(query.Actor))
            {
                var actor = query.Actor.Trim();
                filtered = filtered.Where(i => string.Equals(i.AddedBy, actor, StringComparison.OrdinalIgnoreCase));
            }

            if (!string.IsNullOrWhiteSpace(query.Q))
            {
                var needle = query.Q.Trim();
                filtered = filtered.Where(i =>
                    (i.Title?.Contains(needle, StringComparison.OrdinalIgnoreCase) ?? false)
                    || (i.Url?.Contains(needle, StringComparison.OrdinalIgnoreCase) ?? false)
                    || (i.Domain?.Contains(needle, StringComparison.OrdinalIgnoreCase) ?? false)
                    || (i.SourceSite?.Contains(needle, StringComparison.OrdinalIgnoreCase) ?? false)
                    || (i.Notes?.Contains(needle, StringComparison.OrdinalIgnoreCase) ?? false)
                    || (i.Description?.Contains(needle, StringComparison.OrdinalIgnoreCase) ?? false)
                    || (i.MatchedDownloaderName?.Contains(needle, StringComparison.OrdinalIgnoreCase) ?? false)
                    || (i.CompanionTarget?.Contains(needle, StringComparison.OrdinalIgnoreCase) ?? false)
                    || i.Tags.Any(t => t.Contains(needle, StringComparison.OrdinalIgnoreCase)));
            }

            var asc = string.Equals(query.Dir, "asc", StringComparison.OrdinalIgnoreCase);
            var sort = (query.Sort ?? "addedAt").Trim().ToLowerInvariant();
            filtered = sort switch
            {
                "title" => asc
                    ? filtered.OrderBy(i => i.Title, StringComparer.OrdinalIgnoreCase)
                    : filtered.OrderByDescending(i => i.Title, StringComparer.OrdinalIgnoreCase),
                "domain" => asc
                    ? filtered.OrderBy(i => i.Domain, StringComparer.OrdinalIgnoreCase).ThenByDescending(i => i.AddedAt)
                    : filtered.OrderByDescending(i => i.Domain, StringComparer.OrdinalIgnoreCase).ThenByDescending(i => i.AddedAt),
                "updatedat" => asc
                    ? filtered.OrderBy(i => i.UpdatedAt)
                    : filtered.OrderByDescending(i => i.UpdatedAt),
                "priority" => asc
                    ? filtered.OrderBy(i => PriorityRank(i.Priority)).ThenByDescending(i => i.AddedAt)
                    : filtered.OrderByDescending(i => PriorityRank(i.Priority)).ThenByDescending(i => i.AddedAt),
                _ => asc
                    ? filtered.OrderBy(i => i.AddedAt)
                    : filtered.OrderByDescending(i => i.AddedAt),
            };

            var list = filtered.ToList();
            var pageSize = Math.Clamp(query.PageSize <= 0 ? 50 : query.PageSize, 10, 200);
            var totalPages = Math.Max(1, (int)Math.Ceiling(list.Count / (double)pageSize));
            var page = Math.Clamp(query.Page <= 0 ? 1 : query.Page, 1, totalPages);
            var slice = list.Skip((page - 1) * pageSize).Take(pageSize).ToList();

            return new SavedLinksPageDto
            {
                Items = slice,
                TotalCount = _items.Count,
                FilteredCount = list.Count,
                Page = page,
                PageSize = pageSize,
                TotalPages = totalPages,
                Counts = counts,
                Domains = domains,
                Tags = tags,
            };
        }
        finally
        {
            _stateLock.Release();
        }
    }

    public async Task<SavedLinksAddResult> AddAsync(
        SavedLinksAddRequest request,
        IDownloaderService? downloaderService,
        IServiceProvider? sp,
        CancellationToken ct = default,
        string? addedBy = null)
    {
        var inputs = NormalizeInputs(request, out var invalid);
        if (inputs.Count == 0)
        {
            await _stateLock.WaitAsync(ct);
            try
            {
                await EnsureLoadedUnlockedAsync(ct);
                return new SavedLinksAddResult(0, 0, invalid.Count, [], [], invalid, _items.Count);
            }
            finally
            {
                _stateLock.Release();
            }
        }

        // Snapshot existing URLs to skip unnecessary network work on duplicates
        Dictionary<string, SavedLinkItemDto> existingByUrl;
        await _stateLock.WaitAsync(CancellationToken.None);
        try
        {
            await EnsureLoadedUnlockedAsync(CancellationToken.None);
            existingByUrl = _items
                .GroupBy(i => CanonicalDedupeKey(i.Url), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            _stateLock.Release();
        }

        IReadOnlyList<ScraperSummaryDto>? scrapers;
        try
        {
            using var scraperCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            scrapers = await TryGetScrapersAsync(sp, scraperCts.Token);
        }
        catch
        {
            scrapers = null;
        }

        var toInspect = new List<SavedLinkInputItem>();
        var duplicates = new List<SavedLinkItemDto>();
        var seenInBatch = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var input in inputs)
        {
            var url = input.Url!;
            var xInfo = LinkMetadataFetcher.ParseXStatusUrl(url);
            var effectiveUrl = xInfo.IsXStatus ? xInfo.CanonicalUrl : url;
            var key = CanonicalDedupeKey(effectiveUrl);

            if (!seenInBatch.Add(key))
                continue;

            if (!request.AllowDuplicates && existingByUrl.TryGetValue(key, out var existing))
            {
                duplicates.Add(existing);
                continue;
            }

            toInspect.Add(input);
        }

        var prepared = new SavedLinkItemDto?[toInspect.Count];
        using var sem = new SemaphoreSlim(4, 4);
        var tasks = toInspect.Select(async (input, idx) =>
        {
            await sem.WaitAsync(CancellationToken.None);
            try
            {
                using var itemCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var built = await BuildItemAsync(input, request, downloaderService, scrapers, addedBy, itemCts.Token);
                if (built.Tags.Count > 0)
                {
                    var mappedIds = await ResolveCoveTagIdsAsync(sp, built.Tags, itemCts.Token);
                    if (mappedIds.Count > 0)
                    {
                        var mergedIds = (built.TagIds ?? []).Concat(mappedIds).Where(x => x > 0).Distinct().ToList();
                        built = built with { TagIds = mergedIds };
                    }
                }
                prepared[idx] = built;
            }
            catch
            {
                // Guarantee submitted URLs are still saved even if matching or metadata inspection fails/times out.
                var fallbackUrl = input.Url!;
                var domain = Uri.TryCreate(fallbackUrl, UriKind.Absolute, out var uri) ? uri.Host : string.Empty;
                var now = DateTimeOffset.UtcNow;
                prepared[idx] = new SavedLinkItemDto
                {
                    Url = fallbackUrl,
                    RawUrl = fallbackUrl,
                    Domain = domain,
                    Title = !string.IsNullOrWhiteSpace(input.Title) ? input.Title!.Trim() : fallbackUrl,
                    EntityType = !string.IsNullOrWhiteSpace(input.EntityType) ? input.EntityType!.Trim() : "Link",
                    DownloaderSupport = "Unknown",
                    ScraperSupport = "Unknown",
                    Status = "Saved",
                    Priority = NormalizePriority(input.Priority ?? request.Priority),
                    Tags = CleanTags((request.Tags ?? []).Concat(input.Tags ?? [])),
                    Notes = NullIfBlank(input.Notes ?? request.Notes),
                    StudioId = input.StudioId ?? request.StudioId,
                    GroupId = input.GroupId ?? request.GroupId,
                    TagIds = (input.TagIds ?? request.TagIds)?.Where(id => id > 0).Distinct().ToList(),
                    PerformerIds = (input.PerformerIds ?? request.PerformerIds)?.Where(id => id > 0).Distinct().ToList(),
                    SourceOrigin = NullIfBlank(request.SourceOrigin) ?? "Manual",
                    AddedBy = addedBy,
                    AddedAt = now,
                    UpdatedAt = now,
                };
            }
            finally
            {
                sem.Release();
            }
        });
        await Task.WhenAll(tasks);

        var added = new List<SavedLinkItemDto>();
        int totalCount;
        await _stateLock.WaitAsync(CancellationToken.None);
        try
        {
            await EnsureLoadedUnlockedAsync(CancellationToken.None);
            foreach (var item in prepared)
            {
                if (item == null) continue;
                var key = CanonicalDedupeKey(item.Url);
                if (!request.AllowDuplicates && _items.Any(i => string.Equals(CanonicalDedupeKey(i.Url), key, StringComparison.OrdinalIgnoreCase)))
                {
                    var existing = _items.First(i => string.Equals(CanonicalDedupeKey(i.Url), key, StringComparison.OrdinalIgnoreCase));
                    duplicates.Add(existing);
                    continue;
                }
                _items.Insert(0, item);
                added.Add(item);
            }

            if (added.Count > 0)
                await PersistUnlockedAsync(CancellationToken.None);
            totalCount = _items.Count;
        }
        finally
        {
            _stateLock.Release();
        }

        return new SavedLinksAddResult(
            AddedCount: added.Count,
            DuplicateCount: duplicates.Count,
            InvalidCount: invalid.Count,
            Added: added,
            Duplicates: duplicates,
            Invalid: invalid,
            TotalCount: totalCount);
    }

    public async Task<SavedLinkItemDto?> UpdateAsync(string id, SavedLinkUpdateRequest request, CancellationToken ct = default, IServiceProvider? sp = null)
    {
        List<int>? mappedTagIds = null;
        if (request.Tags is { Count: > 0 } && sp != null)
        {
            mappedTagIds = await ResolveCoveTagIdsAsync(sp, CleanTags(request.Tags), ct);
        }

        await _stateLock.WaitAsync(ct);
        try
        {
            await EnsureLoadedUnlockedAsync(ct);
            var idx = _items.FindIndex(i => string.Equals(i.Id, id, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
                return null;

            var cur = _items[idx];
            var nextTagIds = request.TagIds != null
                ? request.TagIds.Where(x => x > 0).Distinct().ToList()
                : cur.TagIds;
            if (mappedTagIds is { Count: > 0 })
            {
                nextTagIds = (nextTagIds ?? []).Concat(mappedTagIds).Where(x => x > 0).Distinct().ToList();
            }

            var next = cur with
            {
                Title = request.Title != null ? (string.IsNullOrWhiteSpace(request.Title) ? cur.Title : request.Title.Trim()) : cur.Title,
                Description = request.Description != null ? NullIfBlank(request.Description) : cur.Description,
                Notes = request.Notes != null ? NullIfBlank(request.Notes) : cur.Notes,
                EntityType = !string.IsNullOrWhiteSpace(request.EntityType) ? NormalizeEntityType(request.EntityType) : cur.EntityType,
                Tags = request.Tags != null ? CleanTags(request.Tags) : cur.Tags,
                Priority = !string.IsNullOrWhiteSpace(request.Priority) ? NormalizePriority(request.Priority) : cur.Priority,
                Status = !string.IsNullOrWhiteSpace(request.Status) ? NormalizeStatus(request.Status) : cur.Status,
                StudioId = request.ClearStudioId ? null : (request.StudioId ?? cur.StudioId),
                GroupId = request.ClearGroupId ? null : (request.GroupId ?? cur.GroupId),
                TagIds = nextTagIds,
                PerformerIds = request.PerformerIds != null ? request.PerformerIds.Where(x => x > 0).Distinct().ToList() : cur.PerformerIds,
                QualityId = request.QualityId != null ? NullIfBlank(request.QualityId) : cur.QualityId,
                UpdatedAt = DateTimeOffset.UtcNow,
            };

            _items[idx] = next;
            await PersistUnlockedAsync(ct);
            return next;
        }
        finally
        {
            _stateLock.Release();
        }
    }

    public async Task<bool> DeleteAsync(string id, CancellationToken ct = default)
    {
        await _stateLock.WaitAsync(ct);
        try
        {
            await EnsureLoadedUnlockedAsync(ct);
            var removed = _items.RemoveAll(i => string.Equals(i.Id, id, StringComparison.OrdinalIgnoreCase));
            if (removed > 0)
                await PersistUnlockedAsync(ct);
            return removed > 0;
        }
        finally
        {
            _stateLock.Release();
        }
    }

    public async Task<int> BulkAsync(SavedLinksBulkRequest request, CancellationToken ct = default, IServiceProvider? sp = null)
    {
        if (request.Ids == null || request.Ids.Count == 0)
            return 0;

        var idSet = new HashSet<string>(request.Ids, StringComparer.OrdinalIgnoreCase);
        var action = (request.Action ?? string.Empty).Trim().ToLowerInvariant();
        var now = DateTimeOffset.UtcNow;

        List<int>? addedCoveTagIds = null;
        if (action == "addtag" && !string.IsNullOrWhiteSpace(request.Value) && sp != null)
        {
            addedCoveTagIds = await ResolveCoveTagIdsAsync(sp, CleanTags([request.Value!]), ct);
        }

        await _stateLock.WaitAsync(ct);
        try
        {
            await EnsureLoadedUnlockedAsync(ct);
            var affected = 0;

            if (action == "delete")
            {
                affected = _items.RemoveAll(i => idSet.Contains(i.Id));
            }
            else
            {
                for (var i = 0; i < _items.Count; i++)
                {
                    if (!idSet.Contains(_items[i].Id))
                        continue;

                    var cur = _items[i];
                    SavedLinkItemDto? next = action switch
                    {
                        "archive" => cur with { Status = "Archived", UpdatedAt = now },
                        "unarchive" => cur with { Status = "Saved", UpdatedAt = now },
                        "addtag" when !string.IsNullOrWhiteSpace(request.Value) =>
                            cur with
                            {
                                Tags = CleanTags(cur.Tags.Append(request.Value!)),
                                TagIds = addedCoveTagIds is { Count: > 0 }
                                    ? (cur.TagIds ?? []).Concat(addedCoveTagIds).Where(x => x > 0).Distinct().ToList()
                                    : cur.TagIds,
                                UpdatedAt = now,
                            },
                        "removetag" when !string.IsNullOrWhiteSpace(request.Value) =>
                            cur with { Tags = cur.Tags.Where(t => !string.Equals(t, request.Value!.Trim(), StringComparison.OrdinalIgnoreCase)).ToList(), UpdatedAt = now },
                        "setpriority" when !string.IsNullOrWhiteSpace(request.Value) =>
                            cur with { Priority = NormalizePriority(request.Value!), UpdatedAt = now },
                        _ => null,
                    };

                    if (next != null)
                    {
                        _items[i] = next;
                        affected++;
                    }
                }
            }

            if (affected > 0)
                await PersistUnlockedAsync(ct);

            return affected;
        }
        finally
        {
            _stateLock.Release();
        }
    }

    public async Task<SavedLinksEnqueueResult> EnqueueAsync(
        SavedLinksEnqueueRequest request,
        BatchDownloadQueueService queueService,
        IDownloaderService downloaderService,
        IExtensionServiceScopeFactory? scopeFactory,
        IJobService? jobService,
        CancellationToken ct = default,
        string? addedBy = null,
        IServiceProvider? serviceProvider = null)
    {
        if (request.Ids == null || request.Ids.Count == 0)
            return new SavedLinksEnqueueResult(0, 0, [], [], null);

        var idSet = new HashSet<string>(request.Ids, StringComparer.OrdinalIgnoreCase);
        List<SavedLinkItemDto> targets;
        await _stateLock.WaitAsync(ct);
        try
        {
            await EnsureLoadedUnlockedAsync(ct);
            targets = _items.Where(i => idSet.Contains(i.Id)).ToList();
        }
        finally
        {
            _stateLock.Release();
        }

        var eligible = new List<SavedLinkItemDto>();
        var skipped = new List<BatchSkippedItemDto>();

        foreach (var item in targets)
        {
            var canQueue = string.Equals(item.DownloaderSupport, "Supported", StringComparison.OrdinalIgnoreCase)
                || !string.IsNullOrWhiteSpace(item.CompanionTarget);
            if (!canQueue)
            {
                skipped.Add(new BatchSkippedItemDto(item.Url, "No downloader or companion matched this URL.", "UNSUPPORTED", item.Id));
                continue;
            }
            eligible.Add(item);
        }

        if (eligible.Count == 0)
            return new SavedLinksEnqueueResult(0, skipped.Count, [], skipped, null);

        var queueReq = new BatchQueueApiRequest
        {
            Items = eligible.Select(i => new BatchQueueItemInput
            {
                Url = i.Url,
                RawUrl = i.RawUrl,
                SourceUrl = i.Url,
                Label = i.CompanionTarget == "x-archive"
                    ? $"Forward to x-archive ({i.Title})"
                    : i.Title,
                DownloaderId = i.MatchedDownloaderId,
                DownloaderName = i.MatchedDownloaderName,
                Entity = i.EntityType is "Video" or "Gallery" or "Image" or "Audio" ? i.EntityType : "auto",
                QualityId = i.QualityId,
                StudioId = i.StudioId,
                GroupId = i.GroupId,
                TagIds = i.TagIds,
                PerformerIds = i.PerformerIds,
                ThumbnailUrl = i.ThumbnailUrl,
            }).ToList(),
            AutoStart = request.AutoStart,
            AllowDuplicates = request.AllowDuplicates,
            AutoApplyMetadata = request.AutoApplyMetadata,
        };

        var enqueueResult = await queueService.EnqueueAsync(queueReq, downloaderService, scopeFactory, jobService, ct, addedBy, serviceProvider);
        foreach (var s in enqueueResult.Skipped)
            skipped.Add(s);

        var queuedByUrl = enqueueResult.Queued
            .GroupBy(q => CanonicalDedupeKey(q.Url), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase);

        var updated = new List<SavedLinkItemDto>();
        var now = DateTimeOffset.UtcNow;

        await _stateLock.WaitAsync(ct);
        try
        {
            await EnsureLoadedUnlockedAsync(ct);
            foreach (var item in eligible)
            {
                if (!queuedByUrl.TryGetValue(CanonicalDedupeKey(item.Url), out var qItem))
                    continue;

                var idx = _items.FindIndex(x => string.Equals(x.Id, item.Id, StringComparison.OrdinalIgnoreCase));
                if (idx < 0) continue;

                var cur = _items[idx];
                var next = cur with
                {
                    Status = "Queued",
                    DownloadCount = cur.DownloadCount + 1,
                    LastQueuedAt = now,
                    LastQueueItemId = qItem.Id,
                    UpdatedAt = now,
                };
                _items[idx] = next;
                updated.Add(next);
            }

            if (updated.Count > 0)
                await PersistUnlockedAsync(ct);
        }
        finally
        {
            _stateLock.Release();
        }

        return new SavedLinksEnqueueResult(
            QueuedCount: updated.Count,
            SkippedCount: skipped.Count,
            Updated: updated,
            Skipped: skipped,
            Queue: enqueueResult.Queue);
    }

    public async Task<SavedLinksRecheckResult> RecheckAsync(
        SavedLinksRecheckRequest request,
        IDownloaderService? downloaderService,
        IServiceProvider? sp,
        CancellationToken ct = default)
    {
        List<SavedLinkItemDto> targets;
        await _stateLock.WaitAsync(ct);
        try
        {
            await EnsureLoadedUnlockedAsync(ct);
            if (request.Ids is { Count: > 0 })
            {
                var set = new HashSet<string>(request.Ids, StringComparer.OrdinalIgnoreCase);
                targets = _items.Where(i => set.Contains(i.Id)).ToList();
            }
            else
            {
                targets = _items
                    .Where(i => !string.Equals(i.DownloaderSupport, "Supported", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(i.Status, "Archived", StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }
        }
        finally
        {
            _stateLock.Release();
        }

        if (targets.Count == 0)
            return new SavedLinksRecheckResult(0, 0, []);

        var scrapers = await TryGetScrapersAsync(sp, ct);
        var updatedItems = new SavedLinkItemDto?[targets.Count];
        using var sem = new SemaphoreSlim(4, 4);

        var tasks = targets.Select(async (item, idx) =>
        {
            await sem.WaitAsync(ct);
            try
            {
                updatedItems[idx] = await RecheckOneAsync(item, request.FetchMetadata, downloaderService, scrapers, ct);
            }
            finally
            {
                sem.Release();
            }
        });
        await Task.WhenAll(tasks);

        var newlySupported = 0;
        var changed = new List<SavedLinkItemDto>();
        await _stateLock.WaitAsync(ct);
        try
        {
            await EnsureLoadedUnlockedAsync(ct);
            for (var i = 0; i < targets.Count; i++)
            {
                var next = updatedItems[i];
                if (next == null) continue;
                var prev = targets[i];
                if (!string.Equals(prev.DownloaderSupport, "Supported", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(next.DownloaderSupport, "Supported", StringComparison.OrdinalIgnoreCase))
                {
                    newlySupported++;
                }

                var idx = _items.FindIndex(x => string.Equals(x.Id, next.Id, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0)
                {
                    _items[idx] = next;
                    changed.Add(next);
                }
            }

            if (changed.Count > 0)
                await PersistUnlockedAsync(ct);
        }
        finally
        {
            _stateLock.Release();
        }

        return new SavedLinksRecheckResult(targets.Count, newlySupported, changed);
    }

    public async Task OnQueueItemCompletedAsync(BatchDownloadQueueItemDto queueItem, CancellationToken ct = default)
    {
        await _stateLock.WaitAsync(ct);
        try
        {
            await EnsureLoadedUnlockedAsync(ct);
            var key = CanonicalDedupeKey(queueItem.Url);
            var changed = false;
            var now = DateTimeOffset.UtcNow;

            for (var i = 0; i < _items.Count; i++)
            {
                var cur = _items[i];
                var matches = string.Equals(cur.LastQueueItemId, queueItem.Id, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(CanonicalDedupeKey(cur.Url), key, StringComparison.OrdinalIgnoreCase);
                if (!matches) continue;

                _items[i] = cur with
                {
                    Status = "Downloaded",
                    ImportedEntityId = queueItem.ImportedEntityId ?? cur.ImportedEntityId,
                    DownloadedAt = now,
                    UpdatedAt = now,
                };
                changed = true;
            }

            if (changed)
                await PersistUnlockedAsync(ct);
        }
        finally
        {
            _stateLock.Release();
        }
    }

    public async Task OnQueueItemForwardedAsync(BatchDownloadQueueItemDto queueItem, string? companionBatchId, CancellationToken ct = default)
    {
        await _stateLock.WaitAsync(ct);
        try
        {
            await EnsureLoadedUnlockedAsync(ct);
            var key = CanonicalDedupeKey(queueItem.Url);
            var changed = false;
            var now = DateTimeOffset.UtcNow;

            for (var i = 0; i < _items.Count; i++)
            {
                var cur = _items[i];
                var matches = string.Equals(cur.LastQueueItemId, queueItem.Id, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(CanonicalDedupeKey(cur.Url), key, StringComparison.OrdinalIgnoreCase);
                if (!matches) continue;

                _items[i] = cur with
                {
                    Status = "Forwarded",
                    CompanionTarget = cur.CompanionTarget ?? "x-archive",
                    CompanionBatchId = companionBatchId ?? cur.CompanionBatchId,
                    ForwardedAt = now,
                    UpdatedAt = now,
                };
                changed = true;
            }

            if (changed)
                await PersistUnlockedAsync(ct);
        }
        finally
        {
            _stateLock.Release();
        }
    }

    public async Task<(string ContentType, string FileName, string Content)> ExportAsync(string? format, CancellationToken ct = default)
    {
        await _stateLock.WaitAsync(ct);
        try
        {
            await EnsureLoadedUnlockedAsync(ct);
            if (string.Equals(format, "txt", StringComparison.OrdinalIgnoreCase))
            {
                var text = string.Join(Environment.NewLine, _items.Select(i => i.Url));
                return ("text/plain; charset=utf-8", "cove-save-for-later.txt", text);
            }

            var json = JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                exportedAt = DateTimeOffset.UtcNow,
                count = _items.Count,
                items = _items,
            }, new JsonSerializerOptions(JsonOpts) { WriteIndented = true });

            return ("application/json; charset=utf-8", "cove-save-for-later.json", json);
        }
        finally
        {
            _stateLock.Release();
        }
    }

    private async Task<SavedLinkItemDto> BuildItemAsync(
        SavedLinkInputItem input,
        SavedLinksAddRequest req,
        IDownloaderService? downloaderService,
        IReadOnlyList<ScraperSummaryDto>? scrapers,
        string? addedBy,
        CancellationToken ct)
    {
        var rawUrl = input.Url!.Trim();
        var xInfo = LinkMetadataFetcher.ParseXStatusUrl(rawUrl);
        var url = xInfo.IsXStatus ? xInfo.CanonicalUrl : rawUrl;
        var now = DateTimeOffset.UtcNow;

        string downloaderSupport = "Unsupported";
        string? downloaderId = input.DownloaderId;
        string? downloaderName = input.DownloaderName;
        string? matchedLabel = null;
        string? detectedEntity = null;
        string? companionTarget = xInfo.IsXStatus ? "x-archive" : null;

        if (downloaderService != null)
        {
            try
            {
                var matches = await DedicatedDownloaderMatcher.MatchUrlAsync(url, downloaderService, ct);
                var best = BatchDownloaderExtension.SelectPreferredMatch(matches);
                if (best != null)
                {
                    downloaderSupport = "Supported";
                    downloaderId = best.DownloaderId;
                    downloaderName = best.DownloaderName;
                    url = string.IsNullOrWhiteSpace(best.NormalizedUrl) ? url : best.NormalizedUrl;
                    matchedLabel = best.Label;
                    detectedEntity = best.SupportedEntity;

                    if (string.Equals(best.DownloaderId, XcomVideoDownloaderId, StringComparison.OrdinalIgnoreCase)
                        || LinkMetadataFetcher.IsSyntheticCompanionLabel(best.Label))
                    {
                        companionTarget = "x-archive";
                    }
                }
            }
            catch
            {
                downloaderSupport = "Unknown";
            }
        }
        else if (!string.IsNullOrWhiteSpace(downloaderId))
        {
            downloaderSupport = "Supported";
            if (string.Equals(downloaderId, XcomVideoDownloaderId, StringComparison.OrdinalIgnoreCase))
                companionTarget = "x-archive";
        }

        // Scraper match
        var (scraperSupport, scraperId, scraperName) = MatchScraper(url, scrapers);

        // Best-effort metadata fetch when title is missing or synthetic
        var userTitle = NullIfBlank(input.Title);
        var usableDownloaderLabel = LinkMetadataFetcher.IsSyntheticCompanionLabel(matchedLabel) ? null : NullIfBlank(matchedLabel);
        FetchedLinkMetadata fetched = new("Skipped");

        if (req.FetchMetadata && userTitle == null && usableDownloaderLabel == null)
        {
            fetched = await _metadataFetcher.FetchAsync(url, ct);
        }

        var title = userTitle
            ?? usableDownloaderLabel
            ?? fetched.Title
            ?? LinkMetadataFetcher.FallbackTitleFromUrl(url);

        var domain = LinkMetadataFetcher.ExtractDomain(url);
        var entityType = !string.IsNullOrWhiteSpace(input.EntityType)
            ? NormalizeEntityType(input.EntityType)
            : !string.IsNullOrWhiteSpace(detectedEntity)
                ? NormalizeEntityType(detectedEntity)
                : (xInfo.IsXStatus ? "Video" : "Link");

        var combinedTags = CleanTags((req.Tags ?? []).Concat(input.Tags ?? []));

        return new SavedLinkItemDto
        {
            Url = url,
            RawUrl = rawUrl,
            Domain = domain,
            Title = title,
            Description = NullIfBlank(input.Description) ?? fetched.Description,
            Notes = NullIfBlank(input.Notes) ?? NullIfBlank(req.Notes),
            SourceSite = fetched.SourceSite ?? (xInfo.IsXStatus ? "X / Twitter" : domain),
            ThumbnailUrl = fetched.ThumbnailUrl,
            EntityType = entityType,
            Tags = combinedTags,
            Priority = NormalizePriority(input.Priority ?? req.Priority),
            StudioId = input.StudioId ?? req.StudioId,
            GroupId = input.GroupId ?? req.GroupId,
            TagIds = (input.TagIds ?? req.TagIds)?.Where(x => x > 0).Distinct().ToList(),
            PerformerIds = (input.PerformerIds ?? req.PerformerIds)?.Where(x => x > 0).Distinct().ToList(),
            QualityId = NullIfBlank(input.QualityId),
            DownloaderSupport = downloaderSupport,
            MatchedDownloaderId = downloaderId,
            MatchedDownloaderName = downloaderName,
            CompanionTarget = companionTarget,
            ScraperSupport = scraperSupport,
            MatchedScraperId = scraperId,
            MatchedScraperName = scraperName,
            MetadataFetchStatus = fetched.Status,
            LastCheckedAt = now,
            Status = "Saved",
            AddedBy = addedBy,
            SourceOrigin = string.IsNullOrWhiteSpace(req.SourceOrigin) ? "ManualUI" : req.SourceOrigin.Trim(),
            AddedAt = now,
            UpdatedAt = now,
        };
    }

    private async Task<SavedLinkItemDto> RecheckOneAsync(
        SavedLinkItemDto item,
        bool fetchMetadata,
        IDownloaderService? downloaderService,
        IReadOnlyList<ScraperSummaryDto>? scrapers,
        CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var xInfo = LinkMetadataFetcher.ParseXStatusUrl(item.Url);
        var url = xInfo.IsXStatus ? xInfo.CanonicalUrl : item.Url;

        var downloaderSupport = item.DownloaderSupport;
        var downloaderId = item.MatchedDownloaderId;
        var downloaderName = item.MatchedDownloaderName;
        var companionTarget = item.CompanionTarget ?? (xInfo.IsXStatus ? "x-archive" : null);
        var entityType = item.EntityType;
        string? matchedLabel = null;

        if (downloaderService != null)
        {
            try
            {
                var matches = await DedicatedDownloaderMatcher.MatchUrlAsync(url, downloaderService, ct);
                var best = BatchDownloaderExtension.SelectPreferredMatch(matches);
                if (best != null)
                {
                    downloaderSupport = "Supported";
                    downloaderId = best.DownloaderId;
                    downloaderName = best.DownloaderName;
                    url = string.IsNullOrWhiteSpace(best.NormalizedUrl) ? url : best.NormalizedUrl;
                    matchedLabel = best.Label;
                    if (entityType == "Link" && !string.IsNullOrWhiteSpace(best.SupportedEntity))
                        entityType = NormalizeEntityType(best.SupportedEntity);
                    if (string.Equals(best.DownloaderId, XcomVideoDownloaderId, StringComparison.OrdinalIgnoreCase)
                        || LinkMetadataFetcher.IsSyntheticCompanionLabel(best.Label))
                    {
                        companionTarget = "x-archive";
                    }
                }
                else
                {
                    downloaderSupport = "Unsupported";
                    downloaderId = null;
                    downloaderName = null;
                }
            }
            catch
            {
                downloaderSupport = "Unknown";
            }
        }

        var (scraperSupport, scraperId, scraperName) = MatchScraper(url, scrapers);

        var title = item.Title;
        var description = item.Description;
        var thumbnailUrl = item.ThumbnailUrl;
        var sourceSite = item.SourceSite;
        var metaStatus = item.MetadataFetchStatus;

        var fallbackTitle = LinkMetadataFetcher.FallbackTitleFromUrl(url);
        var hasGenericTitle = string.IsNullOrWhiteSpace(title)
            || string.Equals(title, item.Url, StringComparison.OrdinalIgnoreCase)
            || string.Equals(title, item.Domain, StringComparison.OrdinalIgnoreCase)
            || string.Equals(title, fallbackTitle, StringComparison.OrdinalIgnoreCase)
            || LinkMetadataFetcher.IsSyntheticCompanionLabel(title);

        if (hasGenericTitle && !LinkMetadataFetcher.IsSyntheticCompanionLabel(matchedLabel))
        {
            title = matchedLabel!;
        }
        else if (fetchMetadata && (hasGenericTitle || string.IsNullOrWhiteSpace(description)))
        {
            var fetched = await _metadataFetcher.FetchAsync(url, ct);
            metaStatus = fetched.Status;
            if (hasGenericTitle && !string.IsNullOrWhiteSpace(fetched.Title))
                title = fetched.Title;
            description ??= fetched.Description;
            thumbnailUrl ??= fetched.ThumbnailUrl;
            if (string.IsNullOrWhiteSpace(sourceSite) && !string.IsNullOrWhiteSpace(fetched.SourceSite))
                sourceSite = fetched.SourceSite;
        }

        return item with
        {
            Url = url,
            Domain = LinkMetadataFetcher.ExtractDomain(url),
            Title = title,
            Description = description,
            ThumbnailUrl = thumbnailUrl,
            SourceSite = sourceSite,
            EntityType = entityType,
            DownloaderSupport = downloaderSupport,
            MatchedDownloaderId = downloaderId,
            MatchedDownloaderName = downloaderName,
            CompanionTarget = companionTarget,
            ScraperSupport = scraperSupport,
            MatchedScraperId = scraperId,
            MatchedScraperName = scraperName,
            MetadataFetchStatus = metaStatus,
            LastCheckedAt = now,
            UpdatedAt = now,
        };
    }

    private async Task<IReadOnlyList<ScraperSummaryDto>?> TryGetScrapersAsync(
        IServiceProvider? sp,
        CancellationToken ct)
    {
        if (sp == null || _loopbackClient == null)
            return null;
        try
        {
            return await _loopbackClient.ListScrapersAsync(sp, ct);
        }
        catch
        {
            return null;
        }
    }

    private static (string Support, string? Id, string? Name) MatchScraper(
        string url,
        IReadOnlyList<ScraperSummaryDto>? scrapers)
    {
        if (scrapers == null || scrapers.Count == 0)
            return ("Unknown", null, null);

        var matched = LoopbackCoveApiClient.ResolveBestUrlScraper(url, scrapers);
        return matched != null
            ? ("Supported", matched.Id, matched.Name)
            : ("Unsupported", null, null);
    }

    private static List<SavedLinkInputItem> NormalizeInputs(SavedLinksAddRequest request, out List<string> invalid)
    {
        invalid = [];
        var list = new List<SavedLinkInputItem>();

        if (request.Items is { Count: > 0 })
        {
            foreach (var item in request.Items)
            {
                var u = item.Url?.Trim();
                if (string.IsNullOrWhiteSpace(u)) continue;
                if (IsValidHttpUrl(u))
                    list.Add(item);
                else
                    invalid.Add(u);
            }
        }

        var extracted = BatchDownloaderExtension.ExtractUrls(request.RawText, request.Urls);
        foreach (var u in extracted)
        {
            if (IsValidHttpUrl(u))
                list.Add(new SavedLinkInputItem { Url = u });
            else
                invalid.Add(u);
        }

        return list;
    }

    private static bool IsValidHttpUrl(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            && !string.IsNullOrWhiteSpace(uri.Host);

    private static string CanonicalDedupeKey(string url)
    {
        var xInfo = LinkMetadataFetcher.ParseXStatusUrl(url);
        if (xInfo.IsXStatus)
            return xInfo.CanonicalUrl.TrimEnd('/');
        return url.Trim().TrimEnd('/');
    }

    private static SavedLinksSummaryCounts ComputeCounts(List<SavedLinkItemDto> items)
    {
        int saved = 0, queued = 0, forwarded = 0, downloaded = 0, archived = 0, supported = 0, unsupported = 0, companion = 0, hasScraper = 0;
        foreach (var i in items)
        {
            switch (i.Status)
            {
                case "Saved": saved++; break;
                case "Queued": queued++; break;
                case "Forwarded": forwarded++; break;
                case "Downloaded": downloaded++; break;
                case "Archived": archived++; break;
            }
            if (string.Equals(i.DownloaderSupport, "Supported", StringComparison.OrdinalIgnoreCase))
                supported++;
            else
                unsupported++;
            if (!string.IsNullOrWhiteSpace(i.CompanionTarget))
                companion++;
            if (string.Equals(i.ScraperSupport, "Supported", StringComparison.OrdinalIgnoreCase))
                hasScraper++;
        }

        return new SavedLinksSummaryCounts
        {
            Total = items.Count,
            Active = saved + queued + forwarded,
            Saved = saved,
            Queued = queued,
            Forwarded = forwarded,
            Downloaded = downloaded,
            Archived = archived,
            Supported = supported,
            Unsupported = unsupported,
            Companion = companion,
            HasScraper = hasScraper,
        };
    }

    private static int PriorityRank(string? priority) => priority switch
    {
        "High" => 3,
        "Normal" => 2,
        "Low" => 1,
        _ => 2,
    };

    private static string NormalizePriority(string? raw)
    {
        if (string.Equals(raw, "High", StringComparison.OrdinalIgnoreCase)) return "High";
        if (string.Equals(raw, "Low", StringComparison.OrdinalIgnoreCase)) return "Low";
        return "Normal";
    }

    private static string NormalizeEntityType(string? raw)
    {
        if (string.Equals(raw, "Video", StringComparison.OrdinalIgnoreCase)) return "Video";
        if (string.Equals(raw, "Gallery", StringComparison.OrdinalIgnoreCase)) return "Gallery";
        if (string.Equals(raw, "Image", StringComparison.OrdinalIgnoreCase)) return "Image";
        if (string.Equals(raw, "Audio", StringComparison.OrdinalIgnoreCase)) return "Audio";
        return "Link";
    }

    private static string NormalizeStatus(string? raw)
    {
        if (string.Equals(raw, "Saved", StringComparison.OrdinalIgnoreCase)) return "Saved";
        if (string.Equals(raw, "Queued", StringComparison.OrdinalIgnoreCase)) return "Queued";
        if (string.Equals(raw, "Forwarded", StringComparison.OrdinalIgnoreCase)) return "Forwarded";
        if (string.Equals(raw, "Downloaded", StringComparison.OrdinalIgnoreCase)) return "Downloaded";
        if (string.Equals(raw, "Archived", StringComparison.OrdinalIgnoreCase)) return "Archived";
        return "Saved";
    }

    private static List<string> CleanTags(IEnumerable<string> tags)
        => tags
            .Select(t => t?.Trim() ?? string.Empty)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(25)
            .ToList();

    private static string? NullIfBlank(string? s)
        => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private async Task EnsureLoadedUnlockedAsync(CancellationToken ct = default)
    {
        if (_loaded)
            return;
        if (_store == null)
            return;

        // Always use CancellationToken.None so an aborted HTTP request or transient DB error
        // cannot lock _loaded = true with an empty in-memory list and wipe persisted saved links.
        var raw = await _store.GetAsync(StoreKey, CancellationToken.None);
        if (string.IsNullOrWhiteSpace(raw))
        {
            _loaded = true;
            return;
        }

        try
        {
            var persisted = JsonSerializer.Deserialize<SavedLinksPersistedState>(raw, JsonOpts);
            if (persisted?.Items != null)
            {
                _items.Clear();
                _items.AddRange(persisted.Items);
            }
            _loaded = true;
        }
        catch (JsonException)
        {
            try
            {
                var backupKey = $"{StoreKey}.corrupt.{DateTimeOffset.UtcNow:yyyyMMddHHmmss}";
                await _store.SetAsync(backupKey, raw, CancellationToken.None);
            }
            catch
            {
                // Best-effort backup
            }
            _loaded = true;
        }
    }

    private async Task PersistUnlockedAsync(CancellationToken ct)
    {
        if (_store == null)
            return;

        var snapshot = new SavedLinksPersistedState
        {
            Items = _items.ToList(),
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        var json = JsonSerializer.Serialize(snapshot, JsonOpts);
        await _store.SetAsync(StoreKey, json, CancellationToken.None);
    }

    private static async Task<List<int>> ResolveCoveTagIdsAsync(
        IServiceProvider? sp,
        IReadOnlyList<string> tagNames,
        CancellationToken ct)
    {
        if (sp == null || tagNames.Count == 0)
            return [];

        var tagRepo = sp.GetService<ITagRepository>();
        if (tagRepo == null)
            return [];

        try
        {
            var resolved = await tagRepo.FindOrCreateByNamesAsync(tagNames, ct);
            return resolved.Values
                .Where(t => t != null && t.Id > 0)
                .Select(t => t.Id)
                .Distinct()
                .ToList();
        }
        catch
        {
            return [];
        }
    }
}
