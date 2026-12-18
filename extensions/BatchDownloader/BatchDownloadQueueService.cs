using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cove.Core.DTOs;
using Cove.Core.Entities;
using Cove.Core.Interfaces;
using Cove.Plugins;
using KariDownloads.Shared;
using KariDownloads.Shared.Access;
using Microsoft.Extensions.DependencyInjection;

namespace BatchDownloader;

public sealed record BatchDownloadQueueItemDto
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..12];
    public string Url { get; init; } = string.Empty;
    public string RawUrl { get; init; } = string.Empty;
    public string? SourceUrl { get; init; }
    public string Label { get; init; } = string.Empty;
    public string DownloaderId { get; init; } = string.Empty;
    public string? DownloaderName { get; init; }
    public string Entity { get; init; } = "Video";
    public int? EntityId { get; init; }
    public string? QualityId { get; init; }
    public int? StudioId { get; init; }
    public int? GroupId { get; init; }
    public List<int>? TagIds { get; init; }
    public List<int>? PerformerIds { get; init; }
    public bool AutoApplyMetadata { get; init; } = true;
    public bool AllowDuplicates { get; init; }
    public bool CreateMissingTags { get; init; } = true;
    public bool CreateMissingPerformers { get; init; } = true;
    public bool CreateMissingStudio { get; init; } = true;
    public bool MarkOrganized { get; init; }
    public bool HydratePerformers { get; init; }
    public string Status { get; init; } = "Pending"; // "Pending" | "Running" | "Completed" | "Skipped" | "Failed"
    public string Stage { get; init; } = "Pending";  // "Pending" | "WaitingForAccess" | "Downloading" | "Completed" | "Failed" | "Skipped"
    public string? AccessCode { get; init; }
    public DateTimeOffset? RetryAt { get; init; }
    public double Progress { get; init; }
    public string? StatusMessage { get; init; }
    public int? ImportedEntityId { get; init; }
    public string? AddedBy { get; init; }
    public DateTimeOffset AddedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? CompletedAt { get; init; }
}

public sealed record BatchDownloadQueueStateDto
{
    public string RunnerStatus { get; init; } = "Idle"; // "Idle" | "Running" | "Paused" | "WaitingForAccess"
    public bool FinishAfterCurrent { get; init; }
    public string? ActiveJobId { get; init; }
    public int TotalCount { get; init; }
    public int PendingCount { get; init; }
    public int RunningCount { get; init; }
    public int CompletedCount { get; init; }
    public int SkippedCount { get; init; }
    public int FailedCount { get; init; }
    public int? FilteredCount { get; init; }
    public int? Page { get; init; }
    public int? PageSize { get; init; }
    public int? TotalPages { get; init; }
    public BatchGenerateOptionsDto? GenerateOptions { get; init; }
    public IReadOnlyList<BatchDownloadQueueItemDto> Items { get; init; } = [];
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;

    [JsonIgnore]
    public string ETag { get; init; } = string.Empty;
}

public sealed record BatchQueueQuery(
    string? Status = null,
    DateTimeOffset? Since = null,
    bool Mine = false,
    string? Actor = null,
    int? Page = null,
    int? PageSize = null);

public sealed record BatchQueueChangesDto
{
    public string RunnerStatus { get; init; } = "Idle";
    public bool FinishAfterCurrent { get; init; }
    public string? ActiveJobId { get; init; }
    public int TotalCount { get; init; }
    public int PendingCount { get; init; }
    public int RunningCount { get; init; }
    public int CompletedCount { get; init; }
    public int SkippedCount { get; init; }
    public int FailedCount { get; init; }
    public IReadOnlyList<BatchDownloadQueueItemDto> Changed { get; init; } = [];
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;

    [JsonIgnore]
    public string ETag { get; init; } = string.Empty;
}

public sealed record BatchDownloadQueuePersistedState
{
    public string RunnerStatus { get; init; } = "Idle";
    public bool FinishAfterCurrent { get; init; }
    public BatchGenerateOptionsDto? PendingGenerateOptions { get; init; }
    public List<int>? PendingGenerateVideoIds { get; init; }
    public List<BatchDownloadQueueItemDto> Items { get; init; } = [];
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;
}

public sealed class BatchQueueItemInput
{
    public string? Url { get; set; }
    public string? RawUrl { get; set; }
    public string? SourceUrl { get; set; }
    public string? Label { get; set; }
    public string? DownloaderId { get; set; }
    public string? DownloaderName { get; set; }
    public string? Entity { get; set; }
    public int? EntityId { get; set; }
    public string? QualityId { get; set; }
    public int? StudioId { get; set; }
    public int? GroupId { get; set; }
    public List<int>? TagIds { get; set; }
    public List<int>? PerformerIds { get; set; }
}

public sealed record BatchFinishAfterCurrentRequest(bool? Enabled);

public sealed record BatchQueueReorderRequest(
    List<string>? ItemIds,
    string? Action,
    string? TargetItemId = null);

public sealed record BatchQueueEnqueueResult(
    string? JobId,
    int QueuedCount,
    int SkippedCount,
    IReadOnlyList<BatchDownloadQueueItemDto> Queued,
    IReadOnlyList<object> Skipped,
    BatchDownloadQueueStateDto Queue);

public sealed class BatchDownloadQueueService
{
    private const string StoreKey = "queue.v1";
    private const string XcomVideoDownloaderId = "karinauts.downloaders.xcom.video";
    private static readonly System.Text.RegularExpressions.Regex CompanionForwardRegex = new(
        @"Forwarded to x-archive(?:\s*\(batch\s+([^\)]+)\))?",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    private SavedLinksService? _savedLinks;
    private BatchSessionVaultService? _sessionVault;
    private long _stateVersion = 1;
    private DateTimeOffset _lastUpdatedAt = DateTimeOffset.UtcNow;
    private int _maxFinishedItems = 500;
    private int _finishedRetentionDays = 30;

    public void AttachSavedLinks(SavedLinksService savedLinks) => _savedLinks = savedLinks;
    public void AttachSessionVault(BatchSessionVaultService sessionVault) => _sessionVault = sessionVault;

    public void ConfigureRetention(int maxFinishedItems, int finishedRetentionDays)
    {
        _maxFinishedItems = Math.Clamp(maxFinishedItems, 20, 10000);
        _finishedRetentionDays = Math.Clamp(finishedRetentionDays, 1, 3650);
    }

    internal static double NormalizeProgressPercent(double percent)
        => double.IsNaN(percent) || double.IsInfinity(percent)
            ? 0.0
            : Math.Clamp(Math.Round(percent, 1), 0.0, 100.0);

    internal static bool IsCompanionForwardItem(BatchDownloadQueueItemDto item)
        => string.Equals(item.DownloaderId, XcomVideoDownloaderId, StringComparison.OrdinalIgnoreCase)
            && (LinkMetadataFetcher.IsSyntheticCompanionLabel(item.Label)
                || LinkMetadataFetcher.ParseXStatusUrl(item.Url).IsXStatus);

    internal static bool TryParseCompanionForwardMessage(string? message, out string? batchId)
    {
        batchId = null;
        if (string.IsNullOrWhiteSpace(message))
            return false;
        var match = CompanionForwardRegex.Match(message);
        if (!match.Success)
            return false;
        batchId = match.Groups[1].Success ? match.Groups[1].Value.Trim() : null;
        return true;
    }

    public BatchDownloadQueueService() : this(null, null) { }
    internal BatchDownloadQueueService(LoopbackCoveApiClient? loopbackClient, MetadataRepairQueue? repairQueue = null)
    {
        _loopbackClient = loopbackClient ?? new LoopbackCoveApiClient();
        _repairQueue = repairQueue ?? new MetadataRepairQueue();
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private enum ItemCancelReason
    {
        None,
        Skip,
        Pause,
        Remove,
    }

    private sealed class ActiveItemExecution(CancellationTokenSource cts)
    {
        public CancellationTokenSource Cts { get; } = cts;
        public ItemCancelReason Reason { get; set; } = ItemCancelReason.None;
    }

    private readonly SemaphoreSlim _stateLock = new(1, 1);
    private readonly Dictionary<string, ActiveItemExecution> _activeExecutions = new(StringComparer.OrdinalIgnoreCase);
    private readonly LoopbackCoveApiClient _loopbackClient;
    private readonly MetadataRepairQueue _repairQueue;

    private IExtensionStore? _store;
    private bool _hydrated;
    private string _runnerStatus = "Idle";
    private bool _finishAfterCurrent;
    private string? _activeJobId;
    private bool _workerLoopActive;
    private int _workerRunningFlag;
    private Timer? _wakeupTimer;
    private BatchGenerateOptionsDto? _pendingGenerateOptions;
    private List<int> _pendingGenerateVideoIds = [];
    private List<BatchDownloadQueueItemDto> _items = [];

    public MetadataRepairQueue RepairQueue => _repairQueue;

    public void AttachStore(IExtensionStore store)
    {
        _store = store;
        _hydrated = false;
        _repairQueue.AttachStore(store);
    }

    public async Task TryWarmHydrateAsync(CancellationToken ct = default)
    {
        if (_store == null)
            return;

        await _stateLock.WaitAsync(ct);
        try
        {
            await EnsureHydratedUnlockedAsync();
        }
        catch
        {
            // Leave _hydrated = false so the next request retries hydration once DB is ready.
        }
        finally
        {
            _stateLock.Release();
        }
    }

    public async Task ShutdownAsync()
    {
        _wakeupTimer?.Dispose();
        _wakeupTimer = null;

        await _stateLock.WaitAsync(CancellationToken.None);
        try
        {
            foreach (var exec in _activeExecutions.Values)
            {
                exec.Reason = ItemCancelReason.Pause;
                try { exec.Cts.Cancel(); } catch { }
            }

            if (!_hydrated)
                return;

            var hadRunning = false;
            for (var i = 0; i < _items.Count; i++)
            {
                if (_items[i].Status == "Running")
                {
                    hadRunning = true;
                    _items[i] = _items[i] with
                    {
                        Status = "Pending",
                        Progress = 0,
                        StatusMessage = "Paused — ready to resume",
                        UpdatedAt = DateTimeOffset.UtcNow,
                    };
                }
            }

            if (hadRunning || (_runnerStatus == "Running" && HasPendingUnlocked()))
            {
                _runnerStatus = "Paused";
                _finishAfterCurrent = false;
            }

            await PersistUnlockedAsync(CancellationToken.None);
        }
        catch
        {
            // Best-effort flush during host shutdown/reload
        }
        finally
        {
            _stateLock.Release();
        }
    }

    public Task<BatchDownloadQueueStateDto> GetStateAsync(CancellationToken ct = default)
        => GetStateAsync(query: null, ct);

    public async Task<BatchDownloadQueueStateDto> GetStateAsync(BatchQueueQuery? query, CancellationToken ct = default)
    {
        // Once URLs are submitted, never allow an HTTP client disconnect to abort persistence.
        await _stateLock.WaitAsync(CancellationToken.None);
        try
        {
            await EnsureHydratedUnlockedAsync();
            return BuildStateSnapshotUnlocked(query);
        }
        finally
        {
            _stateLock.Release();
        }
    }

    public async Task<BatchQueueChangesDto> GetChangesAsync(
        DateTimeOffset? since,
        string? actorFilter,
        CancellationToken ct = default)
    {
        // Once URLs are submitted, never allow an HTTP client disconnect to abort persistence.
        await _stateLock.WaitAsync(CancellationToken.None);
        try
        {
            await EnsureHydratedUnlockedAsync();
            IEnumerable<BatchDownloadQueueItemDto> seq = _items;
            if (!string.IsNullOrWhiteSpace(actorFilter))
                seq = seq.Where(i => string.Equals(i.AddedBy, actorFilter, StringComparison.OrdinalIgnoreCase));
            if (since.HasValue)
                seq = seq.Where(i => i.UpdatedAt > since.Value || (i.CompletedAt.HasValue && i.CompletedAt.Value > since.Value) || i.AddedAt > since.Value);

            var changed = seq.ToList();
            var snap = BuildStateSnapshotUnlocked();
            var etag = $"W/\"qc-{_stateVersion}-{_lastUpdatedAt.UtcTicks}-{changed.Count}\"";
            return new BatchQueueChangesDto
            {
                RunnerStatus = snap.RunnerStatus,
                FinishAfterCurrent = snap.FinishAfterCurrent,
                ActiveJobId = snap.ActiveJobId,
                TotalCount = snap.TotalCount,
                PendingCount = snap.PendingCount,
                RunningCount = snap.RunningCount,
                CompletedCount = snap.CompletedCount,
                SkippedCount = snap.SkippedCount,
                FailedCount = snap.FailedCount,
                Changed = changed,
                UpdatedAt = _lastUpdatedAt,
                ETag = etag,
            };
        }
        finally
        {
            _stateLock.Release();
        }
    }

    public async Task<BatchQueueEnqueueResult> EnqueueAsync(
        BatchQueueApiRequest request,
        IDownloaderService downloaderService,
        IExtensionServiceScopeFactory? scopeFactory,
        IJobService? jobService,
        CancellationToken ct = default,
        string? addedBy = null)
    {
        var skippedItems = new List<object>();
        var preparedItems = new List<BatchDownloadQueueItemDto>();

        if (request.Items is { Count: > 0 })
        {
            var inputs = request.Items;
            var resolved = new BatchDownloadQueueItemDto?[inputs.Count];
            var skipByIdx = new object?[inputs.Count];
            using var sem = new SemaphoreSlim(4, 4);

            var tasks = inputs.Select(async (input, idx) =>
            {
                await sem.WaitAsync(CancellationToken.None);
                try
                {
                    var rawUrl = input.RawUrl ?? input.Url ?? string.Empty;
                    var cleanedUrl = BatchDownloaderExtension.ExtractUrls(null, [rawUrl]).FirstOrDefault();
                    if (string.IsNullOrWhiteSpace(cleanedUrl))
                    {
                        skipByIdx[idx] = new { url = rawUrl, reason = "Invalid URL." };
                        return;
                    }

                    var downloaderId = input.DownloaderId;
                    var downloaderName = input.DownloaderName;
                    var effectiveUrl = string.IsNullOrWhiteSpace(input.Url) ? cleanedUrl : input.Url!;
                    var sourceUrl = input.SourceUrl;
                    var label = string.IsNullOrWhiteSpace(input.Label) ? effectiveUrl : input.Label!;
                    var entityStr = input.Entity ?? request.Entity;

                    if (string.IsNullOrWhiteSpace(downloaderId))
                    {
                        try
                        {
                            using var matchCts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                            var matches = await DedicatedDownloaderMatcher.MatchUrlAsync(cleanedUrl, downloaderService, matchCts.Token);
                            var best = BatchDownloaderExtension.SelectPreferredMatch(matches);
                            if (best == null)
                            {
                                skipByIdx[idx] = new { url = cleanedUrl, reason = "No compatible downloader matched this URL." };
                                return;
                            }
                            downloaderId = best.DownloaderId;
                            downloaderName = best.DownloaderName;
                            effectiveUrl = string.IsNullOrWhiteSpace(best.NormalizedUrl) ? cleanedUrl : best.NormalizedUrl;
                            sourceUrl ??= best.SourceUrl;
                            if (string.IsNullOrWhiteSpace(input.Label) && !string.IsNullOrWhiteSpace(best.Label))
                                label = best.Label;
                            if (string.IsNullOrWhiteSpace(entityStr) || string.Equals(entityStr, "auto", StringComparison.OrdinalIgnoreCase))
                                entityStr = best.SupportedEntity;
                        }
                        catch (Exception ex)
                        {
                            skipByIdx[idx] = new { url = cleanedUrl, reason = $"Downloader match failed: {ex.Message}" };
                            return;
                        }
                    }

                    if (!Enum.TryParse<DownloaderEntity>(entityStr, true, out var parsedEntity))
                        parsedEntity = DownloaderEntity.Video;

                    var qualityId = !string.IsNullOrWhiteSpace(input.QualityId)
                        ? input.QualityId.Trim()
                        : !string.IsNullOrWhiteSpace(request.QualityId)
                            ? request.QualityId.Trim()
                            : null;

                    resolved[idx] = new BatchDownloadQueueItemDto
                    {
                        Id = Guid.NewGuid().ToString("N")[..12],
                        Url = effectiveUrl,
                        RawUrl = cleanedUrl,
                        SourceUrl = sourceUrl,
                        Label = label,
                        DownloaderId = downloaderId!,
                        DownloaderName = downloaderName,
                        Entity = parsedEntity.ToString(),
                        EntityId = input.EntityId,
                        QualityId = qualityId,
                        StudioId = input.StudioId ?? request.StudioId,
                        GroupId = input.GroupId ?? request.GroupId,
                        TagIds = (input.TagIds ?? request.TagIds)?.Where(id => id > 0).Distinct().ToList(),
                        PerformerIds = (input.PerformerIds ?? request.PerformerIds)?.Where(id => id > 0).Distinct().ToList(),
                        AutoApplyMetadata = request.AutoApplyMetadata ?? true,
                        AllowDuplicates = request.AllowDuplicates ?? false,
                        CreateMissingTags = request.CreateMissingTags ?? true,
                        CreateMissingPerformers = request.CreateMissingPerformers ?? true,
                        CreateMissingStudio = request.CreateMissingStudio ?? true,
                        MarkOrganized = request.MarkOrganized ?? false,
                        HydratePerformers = request.HydratePerformers ?? false,
                        Status = "Pending",
                        Progress = 0,
                        AddedBy = addedBy,
                        AddedAt = DateTimeOffset.UtcNow,
                        UpdatedAt = DateTimeOffset.UtcNow,
                    };
                }
                finally
                {
                    sem.Release();
                }
            });

            await Task.WhenAll(tasks);

            for (var i = 0; i < inputs.Count; i++)
            {
                if (resolved[i] != null)
                    preparedItems.Add(resolved[i]!);
                else if (skipByIdx[i] != null)
                    skippedItems.Add(skipByIdx[i]!);
            }
        }
        else
        {
            var urls = BatchDownloaderExtension.ExtractUrls(request.RawText, request.Urls);
            var matchedByIndex = new Cove.Core.DTOs.DownloaderMatchDto?[urls.Count];
            var matchErrorsByIndex = new string?[urls.Count];
            using (var matchSemaphore = new SemaphoreSlim(4, 4))
            {
                var matchTasks = urls.Select(async (url, index) =>
                {
                    await matchSemaphore.WaitAsync(CancellationToken.None);
                    try
                    {
                        using var matchCts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                        var matches = await DedicatedDownloaderMatcher.MatchUrlAsync(url, downloaderService, matchCts.Token);
                        matchedByIndex[index] = BatchDownloaderExtension.SelectPreferredMatch(matches);
                    }
                    catch (Exception ex)
                    {
                        matchErrorsByIndex[index] = ex.Message;
                    }
                    finally
                    {
                        matchSemaphore.Release();
                    }
                });
                await Task.WhenAll(matchTasks);
            }

            for (var idx = 0; idx < urls.Count; idx++)
            {
                var url = urls[idx];
                var match = matchedByIndex[idx];
                if (match == null)
                {
                    var reason = !string.IsNullOrWhiteSpace(matchErrorsByIndex[idx])
                        ? $"Downloader match failed: {matchErrorsByIndex[idx]}"
                        : "No compatible downloader matched this URL.";
                    skippedItems.Add(new { url, reason });
                    continue;
                }

                var entityStr = !string.IsNullOrWhiteSpace(request.Entity) && !string.Equals(request.Entity, "auto", StringComparison.OrdinalIgnoreCase)
                    ? request.Entity
                    : match.SupportedEntity;

                if (!Enum.TryParse<DownloaderEntity>(entityStr, true, out var entityType))
                    entityType = DownloaderEntity.Video;

                var effectiveUrl = string.IsNullOrWhiteSpace(match.NormalizedUrl) ? url : match.NormalizedUrl;
                var label = string.IsNullOrWhiteSpace(match.Label) ? url : match.Label;
                var qualityId = string.IsNullOrWhiteSpace(request.QualityId) ? null : request.QualityId.Trim();

                preparedItems.Add(new BatchDownloadQueueItemDto
                {
                    Id = Guid.NewGuid().ToString("N")[..12],
                    Url = effectiveUrl,
                    RawUrl = url,
                    SourceUrl = match.SourceUrl,
                    Label = label,
                    DownloaderId = match.DownloaderId,
                    DownloaderName = match.DownloaderName,
                    Entity = entityType.ToString(),
                    QualityId = qualityId,
                    StudioId = request.StudioId,
                    GroupId = request.GroupId,
                    TagIds = request.TagIds?.Where(id => id > 0).Distinct().ToList(),
                    PerformerIds = request.PerformerIds?.Where(id => id > 0).Distinct().ToList(),
                    AutoApplyMetadata = request.AutoApplyMetadata ?? true,
                    AllowDuplicates = request.AllowDuplicates ?? false,
                    CreateMissingTags = request.CreateMissingTags ?? true,
                    CreateMissingPerformers = request.CreateMissingPerformers ?? true,
                    CreateMissingStudio = request.CreateMissingStudio ?? true,
                    MarkOrganized = request.MarkOrganized ?? false,
                    HydratePerformers = request.HydratePerformers ?? false,
                    Status = "Pending",
                    Progress = 0,
                    AddedBy = addedBy,
                    AddedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow,
                });
            }
        }

        var addedList = new List<BatchDownloadQueueItemDto>();
        BatchDownloadQueueStateDto snapshot;
        var shouldStartRunner = false;

        // Once URLs are submitted, never allow an HTTP client disconnect to abort persistence.
        await _stateLock.WaitAsync(CancellationToken.None);
        try
        {
            await EnsureHydratedUnlockedAsync();
            if (request.Generate is { HasAnyEnabled: true })
                _pendingGenerateOptions = request.Generate;

            foreach (var candidate in preparedItems)
            {
                var existingIdx = _items.FindIndex(x =>
                    string.Equals(x.Url, candidate.Url, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(x.Entity, candidate.Entity, StringComparison.OrdinalIgnoreCase));

                if (existingIdx >= 0 && !candidate.AllowDuplicates)
                {
                    var existing = _items[existingIdx];
                    if (existing.Status is "Failed" or "Skipped")
                    {
                        var requeued = candidate with { Id = existing.Id, EntityId = existing.EntityId ?? candidate.EntityId };
                        _items[existingIdx] = requeued;
                        addedList.Add(requeued);
                    }
                    else if (existing.Status is "Pending" or "Running")
                    {
                        skippedItems.Add(new { url = candidate.Url, reason = "Already pending or running in download queue." });
                    }
                    else
                    {
                        _items.Add(candidate);
                        addedList.Add(candidate);
                    }
                }
                else
                {
                    _items.Add(candidate);
                    addedList.Add(candidate);
                }
            }

            var autoStart = request.AutoStart ?? true;
            if (addedList.Count > 0 && autoStart && _runnerStatus != "Paused")
            {
                _runnerStatus = "Running";
                shouldStartRunner = !_workerLoopActive;
            }
            else if (_runnerStatus == "Running" && !_workerLoopActive && HasPendingUnlocked())
            {
                shouldStartRunner = true;
            }

            await PersistUnlockedAsync(CancellationToken.None);
            snapshot = BuildStateSnapshotUnlocked();
        }
        finally
        {
            _stateLock.Release();
        }

        if (shouldStartRunner && scopeFactory != null && jobService != null)
        {
            await StartBackgroundWorkerLoopAsync(scopeFactory, jobService, CancellationToken.None);
            snapshot = await GetStateAsync(CancellationToken.None);
        }

        return new BatchQueueEnqueueResult(
            snapshot.ActiveJobId,
            addedList.Count,
            skippedItems.Count,
            addedList,
            skippedItems,
            snapshot);
    }

    public async Task<BatchDownloadQueueStateDto> PauseAsync(CancellationToken ct = default)
    {
        // Once URLs are submitted, never allow an HTTP client disconnect to abort persistence.
        await _stateLock.WaitAsync(CancellationToken.None);
        try
        {
            await EnsureHydratedUnlockedAsync();
            _runnerStatus = "Paused";
            _finishAfterCurrent = false;

            foreach (var exec in _activeExecutions.Values)
            {
                exec.Reason = ItemCancelReason.Pause;
                try { exec.Cts.Cancel(); } catch { }
            }

            for (var i = 0; i < _items.Count; i++)
            {
                if (_items[i].Status == "Running")
                {
                    _items[i] = _items[i] with
                    {
                        Status = "Pending",
                        Progress = 0,
                        StatusMessage = "Paused — ready to resume",
                    };
                }
            }

            await PersistUnlockedAsync(ct);
            return BuildStateSnapshotUnlocked();
        }
        finally
        {
            _stateLock.Release();
        }
    }

    public async Task<BatchDownloadQueueStateDto> ResumeAsync(
        IExtensionServiceScopeFactory? scopeFactory = null,
        IJobService? jobService = null,
        CancellationToken ct = default)
    {
        var shouldStart = false;
        BatchDownloadQueueStateDto snapshot;

        // Once URLs are submitted, never allow an HTTP client disconnect to abort persistence.
        await _stateLock.WaitAsync(CancellationToken.None);
        try
        {
            await EnsureHydratedUnlockedAsync();
            _finishAfterCurrent = false;

            if (HasPendingUnlocked())
            {
                _runnerStatus = "Running";
                shouldStart = !_workerLoopActive;
            }
            else
            {
                _runnerStatus = "Idle";
            }

            await PersistUnlockedAsync(ct);
            snapshot = BuildStateSnapshotUnlocked();
        }
        finally
        {
            _stateLock.Release();
        }

        if (shouldStart && scopeFactory != null && jobService != null)
        {
            await StartBackgroundWorkerLoopAsync(scopeFactory, jobService, ct);
            snapshot = await GetStateAsync(ct);
        }

        return snapshot;
    }

    public async Task<BatchDownloadQueueStateDto> SetFinishAfterCurrentAsync(
        bool? enabled,
        CancellationToken ct = default)
    {
        // Once URLs are submitted, never allow an HTTP client disconnect to abort persistence.
        await _stateLock.WaitAsync(CancellationToken.None);
        try
        {
            await EnsureHydratedUnlockedAsync();
            var nextVal = enabled ?? !_finishAfterCurrent;

            if (_runnerStatus != "Running" && _activeExecutions.Count == 0)
            {
                _finishAfterCurrent = false;
            }
            else
            {
                _finishAfterCurrent = nextVal;
            }

            await PersistUnlockedAsync(ct);
            return BuildStateSnapshotUnlocked();
        }
        finally
        {
            _stateLock.Release();
        }
    }

    public async Task<BatchDownloadQueueStateDto> SkipItemAsync(string itemId, CancellationToken ct = default)
        => (await TrySkipItemAsync(itemId, ct)).State;

    public async Task<(bool Found, BatchDownloadQueueStateDto State)> TrySkipItemAsync(string itemId, CancellationToken ct = default)
    {
        // Once URLs are submitted, never allow an HTTP client disconnect to abort persistence.
        await _stateLock.WaitAsync(CancellationToken.None);
        try
        {
            await EnsureHydratedUnlockedAsync();
            var exists = _items.Any(i => string.Equals(i.Id, itemId, StringComparison.OrdinalIgnoreCase));
            if (!exists)
                return (false, BuildStateSnapshotUnlocked());
            SkipItemUnlocked(itemId);
            await PersistUnlockedAsync(ct);
            return (true, BuildStateSnapshotUnlocked());
        }
        finally
        {
            _stateLock.Release();
        }
    }

    public async Task<BatchDownloadQueueStateDto> SkipCurrentAsync(CancellationToken ct = default)
    {
        // Once URLs are submitted, never allow an HTTP client disconnect to abort persistence.
        await _stateLock.WaitAsync(CancellationToken.None);
        try
        {
            await EnsureHydratedUnlockedAsync();
            var runningIds = _items.Where(i => i.Status == "Running").Select(i => i.Id).ToList();
            if (runningIds.Count > 0)
            {
                foreach (var id in runningIds)
                    SkipItemUnlocked(id);
            }
            else
            {
                var firstPending = _items.FirstOrDefault(i => i.Status == "Pending");
                if (firstPending != null)
                    SkipItemUnlocked(firstPending.Id);
            }

            await PersistUnlockedAsync(ct);
            return BuildStateSnapshotUnlocked();
        }
        finally
        {
            _stateLock.Release();
        }
    }

    public async Task<BatchDownloadQueueStateDto> RetryFailedOrSkippedAsync(
        string? itemId = null,
        bool autoStart = true,
        IExtensionServiceScopeFactory? scopeFactory = null,
        IJobService? jobService = null,
        CancellationToken ct = default)
        => (await TryRetryFailedOrSkippedAsync(itemId, autoStart, scopeFactory, jobService, ct)).State;

    public async Task<(bool Found, BatchDownloadQueueStateDto State)> TryRetryFailedOrSkippedAsync(
        string? itemId = null,
        bool autoStart = true,
        IExtensionServiceScopeFactory? scopeFactory = null,
        IJobService? jobService = null,
        CancellationToken ct = default)
    {
        var shouldStart = false;
        var found = string.IsNullOrWhiteSpace(itemId);
        BatchDownloadQueueStateDto snapshot;

        // Once URLs are submitted, never allow an HTTP client disconnect to abort persistence.
        await _stateLock.WaitAsync(CancellationToken.None);
        try
        {
            await EnsureHydratedUnlockedAsync();
            if (!string.IsNullOrWhiteSpace(itemId))
                found = _items.Any(i => string.Equals(i.Id, itemId, StringComparison.OrdinalIgnoreCase));

            if (!found)
                return (false, BuildStateSnapshotUnlocked());

            var anyReset = false;
            var now = DateTimeOffset.UtcNow;

            for (var i = 0; i < _items.Count; i++)
            {
                var item = _items[i];
                var matchesId = string.IsNullOrWhiteSpace(itemId) || string.Equals(item.Id, itemId, StringComparison.OrdinalIgnoreCase);
                if (matchesId && item.Status is "Failed" or "Skipped")
                {
                    _items[i] = item with
                    {
                        Status = "Pending",
                        Stage = "Pending",
                        Progress = 0,
                        StatusMessage = "Queued for retry",
                        CompletedAt = null,
                        UpdatedAt = now,
                    };
                    anyReset = true;
                }
            }

            if (anyReset && autoStart)
            {
                _runnerStatus = "Running";
                _finishAfterCurrent = false;
                shouldStart = !_workerLoopActive;
            }

            await PersistUnlockedAsync(ct);
            snapshot = BuildStateSnapshotUnlocked();
        }
        finally
        {
            _stateLock.Release();
        }

        if (shouldStart && scopeFactory != null && jobService != null)
        {
            await StartBackgroundWorkerLoopAsync(scopeFactory, jobService, ct);
            snapshot = await GetStateAsync(ct);
        }

        return (found, snapshot);
    }

    public async Task<BatchDownloadQueueStateDto> RemoveItemAsync(string itemId, CancellationToken ct = default)
        => (await TryRemoveItemAsync(itemId, ct)).State;

    public async Task<(bool Found, BatchDownloadQueueStateDto State)> TryRemoveItemAsync(string itemId, CancellationToken ct = default)
    {
        // Once URLs are submitted, never allow an HTTP client disconnect to abort persistence.
        await _stateLock.WaitAsync(CancellationToken.None);
        try
        {
            await EnsureHydratedUnlockedAsync();
            var exists = _items.Any(i => string.Equals(i.Id, itemId, StringComparison.OrdinalIgnoreCase));
            if (!exists)
                return (false, BuildStateSnapshotUnlocked());

            if (_activeExecutions.TryGetValue(itemId, out var exec))
            {
                exec.Reason = ItemCancelReason.Remove;
                try { exec.Cts.Cancel(); } catch { }
            }

            _items.RemoveAll(i => string.Equals(i.Id, itemId, StringComparison.OrdinalIgnoreCase));
            if (!HasPendingUnlocked() && _activeExecutions.Count == 0)
            {
                _runnerStatus = "Idle";
                _finishAfterCurrent = false;
            }

            await PersistUnlockedAsync(ct);
            return (true, BuildStateSnapshotUnlocked());
        }
        finally
        {
            _stateLock.Release();
        }
    }

    public async Task<BatchDownloadQueueStateDto> ClearAsync(bool onlyFinished, CancellationToken ct = default)
    {
        // Once URLs are submitted, never allow an HTTP client disconnect to abort persistence.
        await _stateLock.WaitAsync(CancellationToken.None);
        try
        {
            await EnsureHydratedUnlockedAsync();
            if (onlyFinished)
            {
                _items.RemoveAll(i => i.Status is "Completed" or "Skipped" or "Failed");
            }
            else
            {
                foreach (var exec in _activeExecutions.Values)
                {
                    exec.Reason = ItemCancelReason.Remove;
                    try { exec.Cts.Cancel(); } catch { }
                }
                _items.Clear();
                _pendingGenerateVideoIds.Clear();
                _runnerStatus = "Idle";
                _finishAfterCurrent = false;
            }

            await PersistUnlockedAsync(ct);
            return BuildStateSnapshotUnlocked();
        }
        finally
        {
            _stateLock.Release();
        }
    }

    public async Task<BatchDownloadQueueStateDto> ReorderItemsAsync(
        BatchQueueReorderRequest request,
        CancellationToken ct = default)
    {
        await _stateLock.WaitAsync(CancellationToken.None);
        try
        {
            await EnsureHydratedUnlockedAsync();

            var rawIds = request.ItemIds?
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id.Trim())
                .ToList() ?? [];

            if (rawIds.Count == 0 || _items.Count <= 1)
                return BuildStateSnapshotUnlocked();

            var selectedSet = new HashSet<string>(rawIds, StringComparer.OrdinalIgnoreCase);
            var action = (request.Action ?? string.Empty).Trim().ToLowerInvariant();
            var changed = false;

            if (action is "move-up" or "up")
            {
                for (var i = 1; i < _items.Count; i++)
                {
                    if (selectedSet.Contains(_items[i].Id) && !selectedSet.Contains(_items[i - 1].Id))
                    {
                        (_items[i - 1], _items[i]) = (_items[i], _items[i - 1]);
                        changed = true;
                    }
                }
            }
            else if (action is "move-down" or "down")
            {
                for (var i = _items.Count - 2; i >= 0; i--)
                {
                    if (selectedSet.Contains(_items[i].Id) && !selectedSet.Contains(_items[i + 1].Id))
                    {
                        (_items[i + 1], _items[i]) = (_items[i], _items[i + 1]);
                        changed = true;
                    }
                }
            }
            else if (action is "move-top" or "top")
            {
                var moving = _items.Where(i => selectedSet.Contains(i.Id)).ToList();
                var remaining = _items.Where(i => !selectedSet.Contains(i.Id)).ToList();
                if (moving.Count > 0 && remaining.Count > 0)
                {
                    // Place right after any currently Running items so moved items are next up without displacing active downloads.
                    var insertIdx = 0;
                    while (insertIdx < remaining.Count && remaining[insertIdx].Status == "Running")
                        insertIdx++;

                    var next = new List<BatchDownloadQueueItemDto>(_items.Count);
                    next.AddRange(remaining.Take(insertIdx));
                    next.AddRange(moving);
                    next.AddRange(remaining.Skip(insertIdx));
                    _items = next;
                    changed = true;
                }
            }
            else if (action is "move-bottom" or "bottom")
            {
                var moving = _items.Where(i => selectedSet.Contains(i.Id)).ToList();
                var remaining = _items.Where(i => !selectedSet.Contains(i.Id)).ToList();
                if (moving.Count > 0 && remaining.Count > 0)
                {
                    var next = new List<BatchDownloadQueueItemDto>(_items.Count);
                    next.AddRange(remaining);
                    next.AddRange(moving);
                    _items = next;
                    changed = true;
                }
            }
            else if ((action is "move-before" or "move-after") && !string.IsNullOrWhiteSpace(request.TargetItemId))
            {
                var targetId = request.TargetItemId.Trim();
                if (!selectedSet.Contains(targetId))
                {
                    var moving = _items.Where(i => selectedSet.Contains(i.Id)).ToList();
                    var remaining = _items.Where(i => !selectedSet.Contains(i.Id)).ToList();
                    var targetIdx = remaining.FindIndex(i => string.Equals(i.Id, targetId, StringComparison.OrdinalIgnoreCase));
                    if (moving.Count > 0 && targetIdx >= 0)
                    {
                        var insertIdx = action == "move-after" ? targetIdx + 1 : targetIdx;
                        var next = new List<BatchDownloadQueueItemDto>(_items.Count);
                        next.AddRange(remaining.Take(insertIdx));
                        next.AddRange(moving);
                        next.AddRange(remaining.Skip(insertIdx));
                        _items = next;
                        changed = true;
                    }
                }
            }

            if (changed)
            {
                var now = DateTimeOffset.UtcNow;
                for (var i = 0; i < _items.Count; i++)
                {
                    if (selectedSet.Contains(_items[i].Id))
                        _items[i] = _items[i] with { UpdatedAt = now };
                }
                await PersistUnlockedAsync(CancellationToken.None);
            }

            return BuildStateSnapshotUnlocked();
        }
        finally
        {
            _stateLock.Release();
        }
    }

    public async Task<BatchDownloadQueueStateDto> UpdateGenerateOptionsAsync(
        BatchGenerateOptionsDto? options,
        CancellationToken ct = default)
    {
        await _stateLock.WaitAsync(CancellationToken.None);
        try
        {
            await EnsureHydratedUnlockedAsync();
            _pendingGenerateOptions = options is { HasAnyEnabled: true } ? options : null;
            if (_pendingGenerateOptions == null)
                _pendingGenerateVideoIds.Clear();
            await PersistUnlockedAsync(CancellationToken.None);
            return BuildStateSnapshotUnlocked();
        }
        finally
        {
            _stateLock.Release();
        }
    }

    private void SkipItemUnlocked(string itemId)
    {
        if (_activeExecutions.TryGetValue(itemId, out var exec))
        {
            exec.Reason = ItemCancelReason.Skip;
            try { exec.Cts.Cancel(); } catch { }
        }

        var idx = _items.FindIndex(i => string.Equals(i.Id, itemId, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0 && _items[idx].Status is "Pending" or "Running")
        {
            _items[idx] = _items[idx] with
            {
                Status = "Skipped",
                Progress = 0,
                StatusMessage = "Skipped by user",
                CompletedAt = DateTimeOffset.UtcNow,
            };
        }
    }

    private async Task StartBackgroundWorkerLoopAsync(
        IExtensionServiceScopeFactory scopeFactory,
        IJobService jobService,
        CancellationToken ct = default)
    {
        if (Interlocked.CompareExchange(ref _workerRunningFlag, 1, 0) != 0)
            return;

        try
        {
            _wakeupTimer?.Dispose();
            _wakeupTimer = null;

            var jobId = jobService.Enqueue(
                "download-batch",
                "Processing persistent download queue",
                async (jobProgress, jobCt) =>
                {
                    await RunQueueProcessorLoopAsync(scopeFactory, jobProgress, jobCt);
                },
                exclusive: false);

            await _stateLock.WaitAsync(CancellationToken.None);
            try
            {
                _activeJobId = jobId;
                _workerLoopActive = true;
            }
            finally
            {
                _stateLock.Release();
            }
        }
        catch
        {
            Interlocked.Exchange(ref _workerRunningFlag, 0);
            throw;
        }
    }

    public async Task RunQueueProcessorLoopAsync(
        IExtensionServiceScopeFactory scopeFactory,
        Cove.Core.Interfaces.IJobProgress? jobProgress,
        CancellationToken jobCt)
    {
        await _stateLock.WaitAsync(CancellationToken.None);
        try
        {
            _workerLoopActive = true;
            Interlocked.Exchange(ref _workerRunningFlag, 1);
        }
        finally
        {
            _stateLock.Release();
        }

        try
        {
            while (!jobCt.IsCancellationRequested)
            {
                BatchDownloadQueueItemDto? nextItem = null;
                ActiveItemExecution? execution = null;
                var now = DateTimeOffset.UtcNow;

                // Phase 1: Snapshot eligible pending candidates under _stateLock (never await external I/O while holding lock)
                List<(string Id, string? HostKey)> candidates;
                var shouldBreak = false;

                await _stateLock.WaitAsync(CancellationToken.None);
                try
                {
                    if (_runnerStatus != "Running")
                    {
                        shouldBreak = true;
                        candidates = [];
                    }
                    else if (_finishAfterCurrent)
                    {
                        _finishAfterCurrent = false;
                        _runnerStatus = HasPendingUnlocked() ? "Paused" : "Idle";
                        await PersistUnlockedAsync(CancellationToken.None);
                        shouldBreak = true;
                        candidates = [];
                    }
                    else
                    {
                        candidates = _items
                            .Where(c => c.Status == "Pending" && !(c.Stage == "WaitingForAccess" && c.RetryAt.HasValue && c.RetryAt.Value > now))
                            .Select(c => (c.Id, TryGetHostKey(c.Url)))
                            .ToList();
                    }
                }
                finally
                {
                    _stateLock.Release();
                }

                if (shouldBreak)
                    break;

                // Phase 2: Check host gates asynchronously outside _stateLock
                string? selectedId = null;
                var blockedHostsThisPass = new Dictionary<string, (string Code, DateTimeOffset? RetryAt)>(StringComparer.OrdinalIgnoreCase);
                foreach (var (candId, hostKey) in candidates)
                {
                    if (hostKey != null && blockedHostsThisPass.ContainsKey(hostKey))
                        continue;
                    if (hostKey != null)
                    {
                        var gateBlocked = await KariDownloadsBridge.IsHostGateBlockedAsync(hostKey, now, jobCt);
                        var vaultBarrier = _sessionVault != null
                            ? await _sessionVault.TryGetActiveBarrierAsync(hostKey, now, jobCt)
                            : null;

                        if (gateBlocked || vaultBarrier.HasValue)
                        {
                            var code = vaultBarrier?.Code ?? "RATE_LIMITED";
                            var retryAt = vaultBarrier?.RetryAt ?? now.AddMinutes(2);
                            blockedHostsThisPass[hostKey] = (code, retryAt);
                            continue;
                        }
                    }
                    selectedId = candId;
                    break;
                }

                // Phase 3: Re-acquire _stateLock, re-check state, and claim selected item
                var retrySelection = false;
                await _stateLock.WaitAsync(CancellationToken.None);
                try
                {
                    if (blockedHostsThisPass.Count > 0)
                    {
                        for (var j = 0; j < _items.Count; j++)
                        {
                            if (_items[j].Status != "Pending")
                                continue;
                            var hk = TryGetHostKey(_items[j].Url);
                            if (hk != null && blockedHostsThisPass.TryGetValue(hk, out var bInfo))
                            {
                                var untilText = bInfo.RetryAt.HasValue
                                    ? $" until {bInfo.RetryAt.Value.ToLocalTime():HH:mm}"
                                    : string.Empty;
                                _items[j] = _items[j] with
                                {
                                    Stage = "WaitingForAccess",
                                    AccessCode = bInfo.Code,
                                    RetryAt = bInfo.RetryAt,
                                    StatusMessage = $"Waiting ({bInfo.Code}) for {hk}{untilText}",
                                    UpdatedAt = now,
                                };
                            }
                        }
                    }

                    if (_runnerStatus != "Running")
                    {
                        break;
                    }

                    if (_finishAfterCurrent)
                    {
                        _finishAfterCurrent = false;
                        _runnerStatus = HasPendingUnlocked() ? "Paused" : "Idle";
                        await PersistUnlockedAsync(CancellationToken.None);
                        break;
                    }

                    var nextIdx = selectedId != null
                        ? _items.FindIndex(i => string.Equals(i.Id, selectedId, StringComparison.OrdinalIgnoreCase) && i.Status == "Pending")
                        : -1;

                    if (selectedId != null && nextIdx < 0)
                    {
                        retrySelection = true;
                    }
                    else if (nextIdx < 0)
                    {
                        _finishAfterCurrent = false;
                        var anyWaiting = _items.Any(i => i.Status == "Pending");
                        _runnerStatus = anyWaiting ? "WaitingForAccess" : "Idle";
                        await PersistUnlockedAsync(CancellationToken.None);

                        if (anyWaiting)
                        {
                            var nextWake = _items
                                .Where(i => i.Status == "Pending" && i.RetryAt.HasValue && i.RetryAt.Value > now)
                                .Select(i => i.RetryAt!.Value)
                                .OrderBy(t => t)
                                .FirstOrDefault();
                            if (nextWake != default)
                            {
                                var delay = nextWake - now + TimeSpan.FromSeconds(1);
                                if (delay < TimeSpan.FromSeconds(2))
                                    delay = TimeSpan.FromSeconds(2);
                                _wakeupTimer?.Dispose();
                                _wakeupTimer = new Timer(_ =>
                                {
                                    _ = WakeWaitingItemsAsync(scopeFactory);
                                }, null, delay, Timeout.InfiniteTimeSpan);
                            }
                        }
                        break;
                    }
                    else
                    {
                        var itemCts = CancellationTokenSource.CreateLinkedTokenSource(jobCt);
                        execution = new ActiveItemExecution(itemCts);
                        nextItem = _items[nextIdx] with
                        {
                            Status = "Running",
                            Stage = "Downloading",
                            AccessCode = null,
                            RetryAt = null,
                            Progress = 0,
                            StatusMessage = $"Downloading {_items[nextIdx].Label}...",
                            UpdatedAt = DateTimeOffset.UtcNow,
                        };
                        _items[nextIdx] = nextItem;
                        _activeExecutions[nextItem.Id] = execution;
                        await PersistUnlockedAsync(CancellationToken.None);
                    }
                }
                finally
                {
                    _stateLock.Release();
                }

                if (retrySelection)
                    continue;

                if (nextItem == null || execution == null)
                    break;

                var itemId = nextItem.Id;
                try
                {
                    await using var scope = scopeFactory.CreateAsyncScope();
                    var sp = scope.ServiceProvider;
                    var scopedDownloader = sp.GetRequiredService<IDownloaderService>();

                    if (!Enum.TryParse<DownloaderEntity>(nextItem.Entity, true, out var entityType))
                        entityType = DownloaderEntity.Video;

                    var entityId = nextItem.EntityId;
                    var hasMetadata = nextItem.StudioId.HasValue
                        || nextItem.GroupId.HasValue
                        || (nextItem.TagIds is { Count: > 0 })
                        || (nextItem.PerformerIds is { Count: > 0 });

                    var isCompanionForward = IsCompanionForwardItem(nextItem);
                    if (hasMetadata && !entityId.HasValue && !isCompanionForward)
                    {
                        var videoRepo = sp.GetService<IVideoRepository>();
                        var galleryRepo = sp.GetService<IGalleryRepository>();
                        var imageRepo = sp.GetService<IImageRepository>();
                        var audioRepo = sp.GetService<IAudioRepository>();

                        if (videoRepo != null && galleryRepo != null && imageRepo != null && audioRepo != null)
                        {
                            try
                            {
                                entityId = await BatchDownloaderExtension.CreateEntityWithMetadataAsync(
                                    entityType,
                                    nextItem.Url,
                                    nextItem.Label,
                                    nextItem.StudioId,
                                    nextItem.TagIds,
                                    nextItem.PerformerIds,
                                    videoRepo,
                                    galleryRepo,
                                    imageRepo,
                                    audioRepo,
                                    execution.Cts.Token,
                                    nextItem.GroupId);

                                if (entityId.HasValue)
                                {
                                    await UpdateItemProgressAsync(itemId, 0, $"Created placeholder #{entityId.Value}, starting download...", entityId);
                                }
                            }
                            catch (OperationCanceledException)
                            {
                                throw;
                            }
                            catch
                            {
                                // Proceed without pre-created entity if repository creation fails
                            }
                        }
                    }

                    // Cove.Core.Interfaces.IJobProgress uses a 0.0–1.0 fraction contract;
                    // convert once at this adapter boundary to item percent (0.0–100.0) and forward 0.0–1.0 to the outer job.
                    var itemProgress = CreateItemJobProgress(itemId, nextItem.Label, jobProgress);

                    var result = await scopedDownloader.DownloadAndImportAsync(
                        new DownloaderImportRequest(
                            nextItem.DownloaderId,
                            nextItem.Url,
                            entityType,
                            entityId,
                            nextItem.QualityId,
                            nextItem.SourceUrl)
                        {
                            AllowDuplicateDownload = nextItem.AllowDuplicates,
                        },
                        progress: itemProgress,
                        execution.Cts.Token);

                    string? metadataNote = null;
                    var finalEntityIdBeforeLock = result?.EntityId ?? entityId;
                    if (result != null &&
                        execution.Reason != ItemCancelReason.Skip &&
                        nextItem.AutoApplyMetadata &&
                        finalEntityIdBeforeLock.HasValue &&
                        entityType == DownloaderEntity.Video)
                    {
                        metadataNote = await ApplyPostImportMetadataAsync(
                            sp,
                            nextItem,
                            finalEntityIdBeforeLock.Value,
                            itemProgress,
                            execution.Cts.Token);
                    }

                    BatchDownloadQueueItemDto? completedForSync = null;
                    await _stateLock.WaitAsync(CancellationToken.None);
                    try
                    {
                        var idx = _items.FindIndex(i => string.Equals(i.Id, itemId, StringComparison.OrdinalIgnoreCase));
                        if (idx >= 0)
                        {
                            if (execution.Reason == ItemCancelReason.Skip)
                            {
                                _items[idx] = _items[idx] with
                                {
                                    Status = "Skipped",
                                    Progress = 0,
                                    StatusMessage = "Skipped by user",
                                    CompletedAt = DateTimeOffset.UtcNow,
                                };
                            }
                            else if (result == null)
                            {
                                _items[idx] = _items[idx] with
                                {
                                    Status = "Skipped",
                                    Progress = 0,
                                    StatusMessage = "Downloader returned no result.",
                                    CompletedAt = DateTimeOffset.UtcNow,
                                };
                            }
                            else
                            {
                                var finalEntityId = result.EntityId ?? entityId;
                                if (finalEntityId.HasValue &&
                                    entityType == DownloaderEntity.Video &&
                                    _pendingGenerateOptions is { HasAnyEnabled: true } &&
                                    !_pendingGenerateVideoIds.Contains(finalEntityId.Value))
                                {
                                    _pendingGenerateVideoIds.Add(finalEntityId.Value);
                                }

                                var baseMsg = finalEntityId.HasValue
                                    ? $"Imported into {entityType} #{finalEntityId.Value}"
                                    : $"Imported {nextItem.Label}";
                                _items[idx] = _items[idx] with
                                {
                                    EntityId = finalEntityId,
                                    ImportedEntityId = finalEntityId,
                                    Status = "Completed",
                                    Stage = "Completed",
                                    Progress = 100,
                                    StatusMessage = string.IsNullOrWhiteSpace(metadataNote)
                                        ? baseMsg
                                        : $"{baseMsg} ({metadataNote})",
                                    CompletedAt = DateTimeOffset.UtcNow,
                                };
                                completedForSync = _items[idx];
                            }
                            await PersistUnlockedAsync(CancellationToken.None);
                        }
                    }
                    finally
                    {
                        _stateLock.Release();
                    }

                    if (completedForSync != null)
                    {
                        if (_sessionVault != null)
                        {
                            try { await _sessionVault.ClearRateLimitBarrierAsync(completedForSync.Url, CancellationToken.None); }
                            catch { /* best-effort barrier clear */ }
                        }
                        if (_savedLinks != null)
                        {
                            try { await _savedLinks.OnQueueItemCompletedAsync(completedForSync, CancellationToken.None); }
                            catch { /* best-effort saved-link sync */ }
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    await _stateLock.WaitAsync(CancellationToken.None);
                    try
                    {
                        var idx = _items.FindIndex(i => string.Equals(i.Id, itemId, StringComparison.OrdinalIgnoreCase));
                        if (idx >= 0)
                        {
                            if (execution.Reason == ItemCancelReason.Skip)
                            {
                                _items[idx] = _items[idx] with
                                {
                                    Status = "Skipped",
                                    Progress = 0,
                                    StatusMessage = "Skipped by user",
                                    CompletedAt = DateTimeOffset.UtcNow,
                                };
                            }
                            else if (execution.Reason == ItemCancelReason.Remove)
                            {
                                _items.RemoveAt(idx);
                            }
                            else
                            {
                                // Pause or host cancellation -> return item to Pending so it can be resumed
                                _items[idx] = _items[idx] with
                                {
                                    Status = "Pending",
                                    Progress = 0,
                                    StatusMessage = "Paused — ready to resume",
                                };
                                _runnerStatus = "Paused";
                                _finishAfterCurrent = false;
                            }
                            await PersistUnlockedAsync(CancellationToken.None);
                        }

                        if (execution.Reason == ItemCancelReason.Pause || jobCt.IsCancellationRequested)
                        {
                            break;
                        }
                    }
                    finally
                    {
                        _stateLock.Release();
                    }
                }
                catch (Exception ex)
                {
                    var isBarrier = IsBarrierException(ex);
                    var isCompanionHandoff = TryParseCompanionForwardMessage(ex.Message, out var companionBatchId);
                    BatchDownloadQueueItemDto? forwardedForSync = null;
                    AccessWire.TryRead(ex, out var accessFailure);
                    await _stateLock.WaitAsync(CancellationToken.None);
                    try
                    {
                        var idx = _items.FindIndex(i => string.Equals(i.Id, itemId, StringComparison.OrdinalIgnoreCase));
                        if (idx >= 0)
                        {
                            if (isCompanionHandoff)
                            {
                                _items[idx] = _items[idx] with
                                {
                                    Status = "Completed",
                                    Stage = "ForwardedToCompanion",
                                    Progress = 100,
                                    StatusMessage = string.IsNullOrWhiteSpace(companionBatchId)
                                        ? "Forwarded to x-archive companion"
                                        : $"Forwarded to x-archive (batch {companionBatchId})",
                                    CompletedAt = DateTimeOffset.UtcNow,
                                };
                                forwardedForSync = _items[idx];
                            }
                            else if (isBarrier)
                            {
                                var blockedHost = TryGetHostKey(_items[idx].Url);
                                var retryAt = accessFailure?.RetryAt;
                                var accessCode = accessFailure?.Code ?? "BARRIER";
                                _items[idx] = _items[idx] with
                                {
                                    Status = "Pending",
                                    Stage = "WaitingForAccess",
                                    AccessCode = accessCode,
                                    RetryAt = retryAt,
                                    Progress = 0,
                                    StatusMessage = $"Waiting ({accessCode}) — {ex.Message}",
                                };

                                // Mark any other queued items on the exact same blocked host as WaitingForAccess
                                // while allowing items on other unblocked sites to continue downloading.
                                if (blockedHost != null)
                                {
                                    for (var j = 0; j < _items.Count; j++)
                                    {
                                        if (j == idx || _items[j].Status != "Pending")
                                            continue;
                                        if (string.Equals(TryGetHostKey(_items[j].Url), blockedHost, StringComparison.OrdinalIgnoreCase))
                                        {
                                            _items[j] = _items[j] with
                                            {
                                                Stage = "WaitingForAccess",
                                                AccessCode = accessCode,
                                                RetryAt = retryAt,
                                                StatusMessage = $"Waiting ({accessCode})"
                                            };
                                        }
                                    }
                                }
                            }
                            else
                            {
                                _items[idx] = _items[idx] with
                                {
                                    Status = "Failed",
                                    Stage = "Failed",
                                    Progress = 0,
                                    StatusMessage = ex.Message,
                                    CompletedAt = DateTimeOffset.UtcNow,
                                };
                            }
                            await PersistUnlockedAsync(CancellationToken.None);
                        }
                    }
                    finally
                    {
                        _stateLock.Release();
                    }

                    if (forwardedForSync != null && _savedLinks != null)
                    {
                        try { await _savedLinks.OnQueueItemForwardedAsync(forwardedForSync, companionBatchId, CancellationToken.None); }
                        catch { /* best-effort saved-link sync */ }
                    }
                }
                finally
                {
                    await _stateLock.WaitAsync(CancellationToken.None);
                    try
                    {
                        _activeExecutions.Remove(itemId);
                    }
                    finally
                    {
                        _stateLock.Release();
                    }
                    execution.Cts.Dispose();
                }
            }
        }
        finally
        {
            List<int>? genIds = null;
            BatchGenerateOptionsDto? genOpts = null;

            await _stateLock.WaitAsync(CancellationToken.None);
            try
            {
                _workerLoopActive = false;
                Interlocked.Exchange(ref _workerRunningFlag, 0);
                _activeJobId = null;
                if (_runnerStatus == "Running" && !HasPendingUnlocked())
                {
                    _runnerStatus = "Idle";
                    _finishAfterCurrent = false;
                    if (_pendingGenerateOptions is { HasAnyEnabled: true } && _pendingGenerateVideoIds.Count > 0)
                    {
                        genIds = [.. _pendingGenerateVideoIds];
                        genOpts = _pendingGenerateOptions;
                        _pendingGenerateVideoIds.Clear();
                    }
                }
                await PersistUnlockedAsync(CancellationToken.None);
                var snap = BuildStateSnapshotUnlocked();
                jobProgress?.SetSummary($"{snap.CompletedCount} completed, {snap.SkippedCount} skipped, {snap.FailedCount} failed");
            }
            finally
            {
                _stateLock.Release();
            }

            await using var cleanupScope = scopeFactory.CreateAsyncScope();
            if (genIds is { Count: > 0 } && genOpts != null)
            {
                try
                {
                    jobProgress?.Report(0.99, $"Triggering generation for {genIds.Count} video(s)...");
                    await _loopbackClient.TriggerGenerateAsync(cleanupScope.ServiceProvider, genIds, genOpts, CancellationToken.None);
                }
                catch
                {
                    // Best-effort post-download generation; imported media is preserved
                }
            }

            await _loopbackClient.RevokeActiveTokenAsync(cleanupScope.ServiceProvider);
        }
    }

    private static bool IsBarrierException(Exception ex)
    {
        for (var cur = ex; cur != null; cur = cur.InnerException)
        {
            if (cur.Data.Contains("KariBarrier") ||
                cur.GetType().Name is "SiteRateLimitedException" or "SiteBarrierException")
            {
                return true;
            }
        }
        return false;
    }

    internal async Task<string?> ApplyPostImportMetadataAsync(
        IServiceProvider sp,
        BatchDownloadQueueItemDto item,
        int videoId,
        Cove.Core.Interfaces.IJobProgress? progress,
        CancellationToken ct)
    {
        var metaUrl = !string.IsNullOrWhiteSpace(item.SourceUrl) ? item.SourceUrl! : item.Url;
        var siteKey = KariDownloadsBridge.NormalizeSiteKey(metaUrl) ?? "unknown";
        var idempotencyKey = $"video:{videoId}:metadata-v2";

        try
        {
            progress?.Report(0.99, "Applying metadata...");

            // Apply inline metadata to empty fields first so imported media is immediately usable.
            var inline = await KariDownloadsBridge.TryGetInlineVideoMetadataAsync([item.Url, metaUrl, item.RawUrl], ct);
            if (inline != null)
                await ApplyInlineVideoMetadataAsync(sp, videoId, inline, item.StudioId.HasValue, ct);

            var (matchedScraper, applied, detail) = await _loopbackClient.TryApplyScraperMetadataAsync(
                sp,
                videoId,
                metaUrl,
                item.StudioId.HasValue,
                item.CreateMissingTags,
                item.CreateMissingPerformers,
                item.CreateMissingStudio,
                item.MarkOrganized,
                item.HydratePerformers,
                ct);

            if (matchedScraper)
            {
                if (applied)
                    return $"scraped via {detail}";

                await _repairQueue.EnqueueOnceAsync(new MetadataRepairJobDto
                {
                    IdempotencyKey = idempotencyKey,
                    EntityId = videoId,
                    EntityType = "video",
                    SourceUrl = KariDownloadsBridge.StripFragment(metaUrl),
                    MediaId = ExtractMediaId(item.Url),
                    SiteKey = siteKey,
                    State = "WaitingForAccess",
                    CreatedAt = DateTimeOffset.UtcNow,
                    PreserveStudio = item.StudioId.HasValue,
                    LastErrorCode = "SCRAPE_APPLY_DEFERRED"
                }, ct);
                return $"metadata queued for repair: {detail}";
            }

            return inline != null ? "applied inline metadata" : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AccessWire.TryRead(ex, out var failure);
            await _repairQueue.EnqueueOnceAsync(new MetadataRepairJobDto
            {
                IdempotencyKey = idempotencyKey,
                EntityId = videoId,
                EntityType = "video",
                SourceUrl = KariDownloadsBridge.StripFragment(metaUrl),
                MediaId = ExtractMediaId(item.Url),
                SiteKey = siteKey,
                State = failure != null ? "WaitingForAccess" : "Pending",
                CreatedAt = DateTimeOffset.UtcNow,
                NotBefore = failure?.RetryAt,
                PreserveStudio = item.StudioId.HasValue,
                LastErrorCode = failure?.Code ?? "METADATA_REPAIR_PENDING"
            }, CancellationToken.None);
            return $"metadata queued for repair ({failure?.Code ?? ex.Message})";
        }
    }

    private static string? TryGetHostKey(string? url)
    {
        var normalized = KariDownloadsBridge.NormalizeSiteKey(url);
        if (!string.IsNullOrWhiteSpace(normalized))
            return normalized;

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return null;
        var host = uri.IdnHost;
        return host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..] : host;
    }

    private static string? ExtractMediaId(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;
        const string prefix = "#cove-media=";
        var idx = url.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
        return idx >= 0 ? url[(idx + prefix.Length)..] : null;
    }

    private async Task WakeWaitingItemsAsync(IExtensionServiceScopeFactory scopeFactory)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var jobService = scope.ServiceProvider.GetService<IJobService>();
            if (jobService == null)
                return;

            var shouldStart = false;
            await _stateLock.WaitAsync(CancellationToken.None);
            try
            {
                if (_runnerStatus == "WaitingForAccess" && HasPendingUnlocked() && !_workerLoopActive)
                {
                    _runnerStatus = "Running";
                    shouldStart = true;
                }
            }
            finally
            {
                _stateLock.Release();
            }

            if (shouldStart)
                await StartBackgroundWorkerLoopAsync(scopeFactory, jobService);
        }
        catch
        {
            // Best-effort wakeup timer
        }
    }

    internal static async Task ApplyInlineVideoMetadataAsync(
        IServiceProvider sp,
        int videoId,
        ScrapedVideoDto meta,
        bool hasPreselectedStudio,
        CancellationToken ct)
    {
        var videoRepo = sp.GetService<IVideoRepository>();
        if (videoRepo == null)
            return;

        var video = await videoRepo.GetByIdWithRelationsAsync(videoId, ct);
        if (video == null)
            return;

        var changed = false;

        var primaryBasename = video.Files?.FirstOrDefault()?.Path;
        if (!string.IsNullOrWhiteSpace(primaryBasename))
            primaryBasename = Path.GetFileName(primaryBasename);

        var titleBlankOrRaw = string.IsNullOrWhiteSpace(video.Title)
            || (!string.IsNullOrEmpty(primaryBasename) &&
                (string.Equals(video.Title.Trim(), primaryBasename, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(video.Title.Trim(), Path.GetFileNameWithoutExtension(primaryBasename), StringComparison.OrdinalIgnoreCase)));

        if (titleBlankOrRaw && !string.IsNullOrWhiteSpace(meta.Title))
        {
            video.Title = meta.Title.Trim();
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(video.Details) && !string.IsNullOrWhiteSpace(meta.Details))
        {
            video.Details = meta.Details.Trim();
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(video.Code) && !string.IsNullOrWhiteSpace(meta.Code))
        {
            video.Code = meta.Code.Trim();
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(video.Director) && !string.IsNullOrWhiteSpace(meta.Director))
        {
            video.Director = meta.Director.Trim();
            changed = true;
        }

        if (!video.Date.HasValue && !string.IsNullOrWhiteSpace(meta.Date) &&
            DateOnly.TryParseExact(meta.Date.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDate))
        {
            video.Date = parsedDate;
            changed = true;
        }

        if (meta.Urls != null)
        {
            foreach (var u in meta.Urls.Where(x => !string.IsNullOrWhiteSpace(x)))
            {
                if (!video.Urls.Any(existing => string.Equals(existing.Url, u.Trim(), StringComparison.OrdinalIgnoreCase)))
                {
                    video.Urls.Add(new VideoUrl { Url = u.Trim() });
                    changed = true;
                }
            }
        }

        if (!hasPreselectedStudio && !video.StudioId.HasValue && !string.IsNullOrWhiteSpace(meta.StudioName))
        {
            var studioRepo = sp.GetService<IStudioRepository>();
            if (studioRepo != null)
            {
                var studioName = meta.StudioName.Trim();
                var existingStudios = await studioRepo.FindAsync(new StudioFilter { Name = studioName }, new FindFilter { PerPage = 10 }, ct);
                var studio = existingStudios.Items.FirstOrDefault(s => string.Equals(s.Name, studioName, StringComparison.OrdinalIgnoreCase))
                    ?? await studioRepo.AddAsync(new Studio { Name = studioName }, ct);
                video.StudioId = studio.Id;
                changed = true;
            }
        }

        if (meta.TagNames is { Count: > 0 })
        {
            var tagRepo = sp.GetService<ITagRepository>();
            if (tagRepo != null)
            {
                var cleanTags = meta.TagNames.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (cleanTags.Count > 0)
                {
                    var tags = await tagRepo.FindOrCreateByNamesAsync(cleanTags, ct);
                    var currentTagIds = new HashSet<int>(video.TagIds);
                    foreach (var tag in tags.Values)
                    {
                        if (currentTagIds.Add(tag.Id))
                        {
                            video.VideoTags.Add(new VideoTag { TagId = tag.Id });
                            changed = true;
                        }
                    }
                    video.TagIds = [.. currentTagIds];
                }
            }
        }

        if (meta.PerformerNames is { Count: > 0 })
        {
            var perfRepo = sp.GetService<IPerformerRepository>();
            if (perfRepo != null)
            {
                var cleanNames = meta.PerformerNames.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (cleanNames.Count > 0)
                {
                    var existingPerformers = await perfRepo.FindByNamesOrRemoteIdsAsync(cleanNames, null, [], ct);
                    var byName = existingPerformers
                        .Where(p => !string.IsNullOrWhiteSpace(p.Name))
                        .GroupBy(p => p.Name.Trim(), StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

                    var currentPerfIds = new HashSet<int>(video.PerformerIds);
                    foreach (var name in cleanNames)
                    {
                        if (!byName.TryGetValue(name, out var perf))
                        {
                            perf = await perfRepo.AddAsync(new Performer { Name = name }, ct);
                            byName[name] = perf;
                        }
                        if (currentPerfIds.Add(perf.Id))
                        {
                            video.VideoPerformers.Add(new VideoPerformer { PerformerId = perf.Id });
                            changed = true;
                        }
                    }
                    video.PerformerIds = [.. currentPerfIds];
                }
            }
        }

        if (string.IsNullOrEmpty(video.ImageBlobId) && !string.IsNullOrWhiteSpace(meta.ImageUrl))
        {
            var blobService = sp.GetService<IBlobService>();
            var httpFactory = sp.GetService<IHttpClientFactory>();
            if (blobService != null && httpFactory != null &&
                Uri.TryCreate(meta.ImageUrl, UriKind.Absolute, out var imgUri) &&
                (imgUri.Scheme == Uri.UriSchemeHttp || imgUri.Scheme == Uri.UriSchemeHttps))
            {
                try
                {
                    using var client = httpFactory.CreateClient("batch-downloader-cover");
                    using var res = await client.GetAsync(imgUri, HttpCompletionOption.ResponseHeadersRead, ct);
                    var mediaType = res.Content.Headers.ContentType?.MediaType;
                    if (res.IsSuccessStatusCode &&
                        !string.IsNullOrWhiteSpace(mediaType) &&
                        mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) &&
                        (res.Content.Headers.ContentLength ?? 0) <= 10 * 1024 * 1024)
                    {
                        await using var stream = await res.Content.ReadAsStreamAsync(ct);
                        video.ImageBlobId = await blobService.StoreBlobAsync(stream, mediaType, ct);
                        changed = true;
                    }
                }
                catch
                {
                    // Ignore cover fetch errors
                }
            }
        }

        if (changed)
            await videoRepo.UpdateAsync(video, ct);
    }

    internal async Task UpdateItemProgressAsync(string itemId, double rawProgressPercent, string? message, int? entityId = null)
    {
        var normalized = NormalizeProgressPercent(rawProgressPercent);

        await _stateLock.WaitAsync(CancellationToken.None);
        try
        {
            var idx = _items.FindIndex(i => string.Equals(i.Id, itemId, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0 && _items[idx].Status == "Running")
            {
                var entityChanged = entityId.HasValue && _items[idx].EntityId != entityId;
                _items[idx] = _items[idx] with
                {
                    Progress = normalized,
                    StatusMessage = string.IsNullOrWhiteSpace(message) ? _items[idx].StatusMessage : message,
                    EntityId = entityId ?? _items[idx].EntityId,
                    UpdatedAt = DateTimeOffset.UtcNow,
                };
                if (entityChanged)
                {
                    await PersistUnlockedAsync(CancellationToken.None);
                }
                else
                {
                    _stateVersion++;
                    _lastUpdatedAt = DateTimeOffset.UtcNow;
                }
            }
        }
        finally
        {
            _stateLock.Release();
        }
    }

    private bool HasPendingUnlocked() => _items.Any(i => i.Status == "Pending");

    private BatchDownloadQueueStateDto BuildStateSnapshotUnlocked(BatchQueueQuery? query = null)
    {
        var pending = 0;
        var running = 0;
        var completed = 0;
        var skipped = 0;
        var failed = 0;

        foreach (var item in _items)
        {
            switch (item.Status)
            {
                case "Pending": pending++; break;
                case "Running": running++; break;
                case "Completed": completed++; break;
                case "Skipped": skipped++; break;
                case "Failed": failed++; break;
            }
        }

        IEnumerable<BatchDownloadQueueItemDto> seq = _items;
        var hasFilters = false;

        if (query != null)
        {
            if (!string.IsNullOrWhiteSpace(query.Status) && !string.Equals(query.Status, "all", StringComparison.OrdinalIgnoreCase))
            {
                hasFilters = true;
                var st = query.Status.Trim();
                seq = seq.Where(i => string.Equals(i.Status, st, StringComparison.OrdinalIgnoreCase));
            }
            if (query.Mine && !string.IsNullOrWhiteSpace(query.Actor))
            {
                hasFilters = true;
                seq = seq.Where(i => string.Equals(i.AddedBy, query.Actor, StringComparison.OrdinalIgnoreCase));
            }
            if (query.Since.HasValue)
            {
                hasFilters = true;
                var since = query.Since.Value;
                seq = seq.Where(i => i.UpdatedAt > since || (i.CompletedAt.HasValue && i.CompletedAt.Value > since) || i.AddedAt > since);
            }
        }

        var list = seq.ToList();
        var filteredCount = list.Count;
        int? page = null;
        int? pageSize = null;
        int? totalPages = null;

        if (query?.Page.HasValue == true || query?.PageSize.HasValue == true)
        {
            hasFilters = true;
            var ps = Math.Clamp(query.PageSize ?? 50, 1, 200);
            var tp = Math.Max(1, (int)Math.Ceiling(filteredCount / (double)ps));
            var p = Math.Clamp(query.Page ?? 1, 1, tp);
            list = list.Skip((p - 1) * ps).Take(ps).ToList();
            page = p;
            pageSize = ps;
            totalPages = tp;
        }

        var filterTag = string.Empty;
        if (hasFilters && query != null)
        {
            var filterKey = $"{query.Status ?? ""}|{query.Since?.UtcTicks ?? 0}|{query.Mine}|{query.Actor ?? ""}|{filteredCount}|{page ?? 0}|{pageSize ?? 0}";
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(filterKey)))[..12].ToLowerInvariant();
            filterTag = $"-{hash}";
        }
        var etag = $"W/\"q-{_stateVersion}-{_lastUpdatedAt.UtcTicks}{filterTag}\"";

        return new BatchDownloadQueueStateDto
        {
            RunnerStatus = _runnerStatus,
            FinishAfterCurrent = _finishAfterCurrent,
            ActiveJobId = _activeJobId,
            TotalCount = _items.Count,
            PendingCount = pending,
            RunningCount = running,
            CompletedCount = completed,
            SkippedCount = skipped,
            FailedCount = failed,
            FilteredCount = hasFilters ? filteredCount : null,
            Page = page,
            PageSize = pageSize,
            TotalPages = totalPages,
            GenerateOptions = _pendingGenerateOptions,
            Items = list,
            UpdatedAt = _lastUpdatedAt,
            ETag = etag,
        };
    }

    private async Task EnsureHydratedUnlockedAsync(CancellationToken ct = default)
    {
        if (_hydrated) return;
        if (_store == null) return;

        // Always use CancellationToken.None for store reads so an aborted HTTP request
        // cannot poison hydration or cause a subsequent write to overwrite persisted state.
        var raw = await _store.GetAsync(StoreKey, CancellationToken.None);
        if (string.IsNullOrWhiteSpace(raw))
        {
            _hydrated = true;
            return;
        }

        try
        {
            var persisted = JsonSerializer.Deserialize<BatchDownloadQueuePersistedState>(raw, JsonOpts);
            if (persisted?.Items != null)
            {
                var hadRunning = false;
                _items = persisted.Items.Select(item =>
                {
                    if (string.Equals(item.Status, "Running", StringComparison.OrdinalIgnoreCase))
                    {
                        hadRunning = true;
                        return item with
                        {
                            Status = "Pending",
                            Progress = 0,
                            StatusMessage = "Paused — ready to resume",
                        };
                    }
                    return item;
                }).ToList();

                var hasPending = HasPendingUnlocked();
                _runnerStatus = (hadRunning || string.Equals(persisted.RunnerStatus, "Paused", StringComparison.OrdinalIgnoreCase) || string.Equals(persisted.RunnerStatus, "Running", StringComparison.OrdinalIgnoreCase)) && hasPending
                    ? "Paused"
                    : "Idle";
                _finishAfterCurrent = false;
                _pendingGenerateOptions = persisted.PendingGenerateOptions;
                _pendingGenerateVideoIds = persisted.PendingGenerateVideoIds ?? [];
            }

            _hydrated = true;
        }
        catch (JsonException)
        {
            // Back up unreadable payload before allowing future writes so history is never silently lost.
            try
            {
                var backupKey = $"{StoreKey}.corrupt.{DateTimeOffset.UtcNow:yyyyMMddHHmmss}";
                await _store.SetAsync(backupKey, raw, CancellationToken.None);
            }
            catch
            {
                // Best-effort backup
            }
            _hydrated = true;
        }
    }

    private void PruneFinishedItemsUnlocked(DateTimeOffset now)
    {
        var cutoff = now.AddDays(-_finishedRetentionDays);
        _items.RemoveAll(i =>
            i.Status is "Completed" or "Skipped" or "Failed" &&
            (i.CompletedAt ?? i.UpdatedAt) < cutoff);

        var finishedIndices = new List<int>();
        for (var i = 0; i < _items.Count; i++)
        {
            if (_items[i].Status is "Completed" or "Skipped" or "Failed")
                finishedIndices.Add(i);
        }

        if (finishedIndices.Count > _maxFinishedItems)
        {
            var toDrop = finishedIndices.Count - _maxFinishedItems;
            var dropSet = new HashSet<int>(
                finishedIndices
                    .OrderBy(idx => _items[idx].CompletedAt ?? _items[idx].UpdatedAt)
                    .Take(toDrop));
            _items = _items.Where((_, idx) => !dropSet.Contains(idx)).ToList();
        }
    }

    private async Task PersistUnlockedAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        PruneFinishedItemsUnlocked(now);
        _stateVersion++;
        _lastUpdatedAt = now;

        if (_store == null) return;

        var payload = new BatchDownloadQueuePersistedState
        {
            RunnerStatus = _runnerStatus,
            FinishAfterCurrent = _finishAfterCurrent,
            PendingGenerateOptions = _pendingGenerateOptions,
            PendingGenerateVideoIds = _pendingGenerateVideoIds.Count > 0 ? _pendingGenerateVideoIds : null,
            Items = _items,
            UpdatedAt = now,
        };
        var json = JsonSerializer.Serialize(payload, JsonOpts);
        await _store.SetAsync(StoreKey, json, CancellationToken.None);
    }

    internal Cove.Core.Interfaces.IJobProgress CreateItemJobProgress(
        string itemId,
        string itemLabel,
        Cove.Core.Interfaces.IJobProgress? outerJobProgress)
    {
        var lastPercent = 0.0;
        return new QueueItemJobProgress((raw, msg) =>
        {
            double percent;
            if (double.IsNaN(raw) || double.IsInfinity(raw) || raw <= 0.0)
            {
                percent = 0.0;
            }
            else if (raw > 1.0)
            {
                // Unambiguously 0-100 percent scale (e.g. 5.0, 12.0, 50.0 forwarded from IDownloaderHost.ReportProgress).
                percent = NormalizeProgressPercent(raw);
            }
            else if (raw < 1.0)
            {
                // Unambiguously 0-1 fraction scale (e.g. 0.5, 0.965, 0.97, 0.99 from Cove core IJobProgress).
                percent = NormalizeProgressPercent(raw * 100.0);
            }
            else
            {
                // Exact 1.0 is ambiguous: 1% early in a 0-100 download vs. 100% completion in a 0-1 job.
                // Only treat 1.0 as 100% once progress has already climbed past 50%; otherwise treat as 1%.
                percent = lastPercent >= 50.0 ? 100.0 : 1.0;
            }

            lastPercent = percent;
            var outerFraction = Math.Clamp(percent / 100.0, 0.0, 1.0);
            _ = UpdateItemProgressAsync(itemId, percent, msg);
            outerJobProgress?.Report(outerFraction, msg ?? $"Downloading {itemLabel}");
        });
    }

    internal sealed class QueueItemJobProgress(Action<double, string?> onReport) : Cove.Core.Interfaces.IJobProgress
    {
        public void Report(double progress, string? subTask = null) => onReport(progress, subTask);
    }
}
