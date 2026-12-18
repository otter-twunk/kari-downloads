using System.Text.Json;
using System.Text.Json.Serialization;
using Cove.Core.Interfaces;
using Cove.Plugins;

namespace BatchDownloader;

public sealed record BatchStagedQualityOptionDto(string Id, string Label);

public sealed record BatchStagedItemDto
{
    public string Id { get; init; } = string.Empty;
    public string RawUrl { get; init; } = string.Empty;
    public string NormalizedUrl { get; init; } = string.Empty;
    public string? SourceUrl { get; init; }
    public string? Label { get; init; }
    public string? DownloaderId { get; init; }
    public string? DownloaderName { get; init; }
    public string? CompanionTarget { get; init; }
    public string? DetectedEntity { get; init; }
    public string TargetEntity { get; init; } = "Video";
    public bool ManualEntityOverride { get; init; }
    public List<BatchStagedQualityOptionDto>? QualityOptions { get; init; }
    public string? SelectedQualityId { get; init; }
    public string Status { get; init; } = "pending";
    public string? StatusMessage { get; init; }
    public bool IsDuplicate { get; init; }
    public string? DuplicateReason { get; init; }
    public string? SourceOrigin { get; init; }
}

public sealed record BatchStagingStateDto
{
    public long Revision { get; init; } = 1;
    public string InputText { get; init; } = string.Empty;
    public List<string> DismissedUrls { get; init; } = [];
    public List<BatchStagedItemDto> Items { get; init; } = [];
    public string DefaultEntity { get; init; } = "auto";
    public bool AutoApplyMetadata { get; init; } = true;
    public bool AllowDuplicates { get; init; }
    public BatchGenerateOptionsDto? Generate { get; init; }
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;

    [JsonIgnore]
    public string ETag => BatchStagingService.FormatETag(Revision);
}

public sealed class BatchStagingAppendRequest
{
    public string? RawText { get; set; }
    public List<string>? Urls { get; set; }
    public string? SourceOrigin { get; set; }
}

public sealed record BatchStagingAppendResultDto(
    int AddedCount,
    int AlreadyStagedCount,
    int InvalidCount,
    IReadOnlyList<BatchStagedItemDto> Added,
    IReadOnlyList<BatchStagedItemDto> AlreadyStaged,
    IReadOnlyList<string> Invalid,
    long Revision);

public sealed class BatchStagingService
{
    private const string StoreKey = "staging.v1";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly SemaphoreSlim _lock = new(1, 1);
    private IExtensionStore? _store;
    private bool _hydrated;
    private BatchStagingStateDto _state = new();

    public static string FormatETag(long revision) => $"\"staging-{revision}\"";

    public static bool TryParseIfMatchRevision(string? rawHeader, out long? expectedRevision, out bool isWildcard)
    {
        expectedRevision = null;
        isWildcard = false;
        if (string.IsNullOrWhiteSpace(rawHeader))
            return false;

        foreach (var token in rawHeader.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (token == "*")
            {
                isWildcard = true;
                return true;
            }

            var cleaned = token;
            if (cleaned.StartsWith("W/", StringComparison.OrdinalIgnoreCase))
                cleaned = cleaned[2..].Trim();
            cleaned = cleaned.Trim('"');
            if (cleaned.StartsWith("staging-", StringComparison.OrdinalIgnoreCase))
                cleaned = cleaned["staging-".Length..];

            if (long.TryParse(cleaned, out var parsed) && parsed >= 0)
            {
                expectedRevision = parsed;
                return true;
            }
        }

        // Header was present but unparseable -> force conflict rather than silently ignoring it
        expectedRevision = -1;
        return true;
    }

    public void AttachStore(IExtensionStore store)
    {
        _store = store;
        _hydrated = false;
    }

    public async Task TryWarmHydrateAsync(CancellationToken ct = default)
    {
        if (_store == null)
            return;

        await _lock.WaitAsync(ct);
        try
        {
            await EnsureHydratedUnlockedAsync();
        }
        catch
        {
            // Leave _hydrated = false so the next call retries once DB is ready.
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<BatchStagingStateDto> GetAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await EnsureHydratedUnlockedAsync();
            return _state;
        }
        finally
        {
            _lock.Release();
        }
    }

    public Task<BatchStagingStateDto> SaveAsync(BatchStagingStateDto next, CancellationToken ct = default)
        => TrySaveAsync(next, ifMatchHeader: null, ct).ContinueWith(t => t.Result.State, TaskScheduler.Default);

    public async Task<(bool Conflict, BatchStagingStateDto State)> TrySaveAsync(
        BatchStagingStateDto next,
        string? ifMatchHeader,
        CancellationToken ct = default)
    {
        await _lock.WaitAsync(CancellationToken.None);
        try
        {
            await EnsureHydratedUnlockedAsync();

            if (TryParseIfMatchRevision(ifMatchHeader, out var expectedRevision, out var isWildcard) &&
                !isWildcard &&
                expectedRevision != _state.Revision)
            {
                return (true, _state);
            }

            var nextRevision = Math.Max(1, _state.Revision) + 1;
            var sanitized = new BatchStagingStateDto
            {
                Revision = nextRevision,
                InputText = next.InputText ?? string.Empty,
                DismissedUrls = (next.DismissedUrls ?? [])
                    .Where(u => !string.IsNullOrWhiteSpace(u))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(2000)
                    .ToList(),
                Items = (next.Items ?? [])
                    .Where(i => !string.IsNullOrWhiteSpace(i.RawUrl))
                    .Take(2000)
                    .Select(i => i with
                    {
                        Status = string.Equals(i.Status, "inspecting", StringComparison.OrdinalIgnoreCase) ? "pending" : i.Status,
                    })
                    .ToList(),
                DefaultEntity = string.IsNullOrWhiteSpace(next.DefaultEntity) ? "auto" : next.DefaultEntity.Trim(),
                AutoApplyMetadata = next.AutoApplyMetadata,
                AllowDuplicates = next.AllowDuplicates,
                Generate = next.Generate,
                UpdatedAt = DateTimeOffset.UtcNow,
            };

            _state = sanitized;
            await PersistUnlockedAsync();
            return (false, _state);
        }
        finally
        {
            _lock.Release();
        }
    }

    public Task<BatchStagingStateDto> ClearAsync(CancellationToken ct = default)
        => TryClearAsync(ifMatchHeader: null, ct).ContinueWith(t => t.Result.State, TaskScheduler.Default);

    public async Task<(bool Conflict, BatchStagingStateDto State)> TryClearAsync(
        string? ifMatchHeader,
        CancellationToken ct = default)
    {
        await _lock.WaitAsync(CancellationToken.None);
        try
        {
            await EnsureHydratedUnlockedAsync();

            if (TryParseIfMatchRevision(ifMatchHeader, out var expectedRevision, out var isWildcard) &&
                !isWildcard &&
                expectedRevision != _state.Revision)
            {
                return (true, _state);
            }

            _state = new BatchStagingStateDto
            {
                Revision = Math.Max(1, _state.Revision) + 1,
                UpdatedAt = DateTimeOffset.UtcNow,
            };
            await PersistUnlockedAsync();
            return (false, _state);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<BatchStagingAppendResultDto> AppendItemsAsync(
        BatchStagingAppendRequest request,
        IDownloaderService downloaderService,
        Func<string, string?, CancellationToken, Task<BatchPreflightResultDto>>? preflightCheck,
        CancellationToken ct = default)
    {
        var invalid = new List<string>();
        var validUrls = new List<string>();
        var seenInBatch = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (request.Urls != null)
        {
            foreach (var raw in request.Urls)
            {
                if (string.IsNullOrWhiteSpace(raw))
                    continue;
                var cleaned = BatchDownloaderExtension.ExtractUrls(null, [raw]).FirstOrDefault();
                if (string.IsNullOrWhiteSpace(cleaned))
                {
                    invalid.Add(raw.Trim());
                }
                else if (seenInBatch.Add(cleaned))
                {
                    validUrls.Add(cleaned);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(request.RawText))
        {
            foreach (var extracted in BatchDownloaderExtension.ExtractUrls(request.RawText, null))
            {
                if (seenInBatch.Add(extracted))
                    validUrls.Add(extracted);
            }
        }

        if (validUrls.Count == 0)
        {
            var current = await GetAsync(ct);
            return new BatchStagingAppendResultDto(0, 0, invalid.Count, [], [], invalid, current.Revision);
        }

        // Snapshot current staging state to determine defaultEntity and avoid redundant network matching for already staged URLs.
        string defaultEntity;
        Dictionary<string, BatchStagedItemDto> existingByKey;
        await _lock.WaitAsync(CancellationToken.None);
        try
        {
            await EnsureHydratedUnlockedAsync();
            defaultEntity = string.IsNullOrWhiteSpace(_state.DefaultEntity) ? "auto" : _state.DefaultEntity;
            existingByKey = BuildStagingLookupUnlocked(_state.Items);
        }
        finally
        {
            _lock.Release();
        }

        var toInspect = new List<string>();
        var alreadyStaged = new List<BatchStagedItemDto>();
        foreach (var url in validUrls)
        {
            var xInfo = LinkMetadataFetcher.ParseXStatusUrl(url);
            var lookupUrl = xInfo.IsXStatus ? xInfo.CanonicalUrl : url;
            if (existingByKey.TryGetValue(CanonicalStagingKey(url), out var existing) ||
                existingByKey.TryGetValue(CanonicalStagingKey(lookupUrl), out existing))
            {
                alreadyStaged.Add(existing);
            }
            else
            {
                toInspect.Add(url);
            }
        }

        var inspected = new BatchStagedItemDto[toInspect.Count];
        var sourceOrigin = string.IsNullOrWhiteSpace(request.SourceOrigin) ? null : request.SourceOrigin.Trim();
        using (var sem = new SemaphoreSlim(4, 4))
        {
            var tasks = toInspect.Select(async (url, idx) =>
            {
                await sem.WaitAsync(CancellationToken.None);
                try
                {
                    var xInfo = LinkMetadataFetcher.ParseXStatusUrl(url);
                    var matchUrl = xInfo.IsXStatus ? xInfo.CanonicalUrl : url;
                    IReadOnlyList<Cove.Core.DTOs.DownloaderMatchDto> matches;
                    string? matchError = null;
                    try
                    {
                        using var matchCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                        matches = await DedicatedDownloaderMatcher.MatchUrlAsync(matchUrl, downloaderService, matchCts.Token);
                    }
                    catch (Exception ex)
                    {
                        matches = [];
                        matchError = ex.Message;
                    }

                    var best = BatchDownloaderExtension.SelectPreferredMatch(matches);
                    var isCompanion = xInfo.IsXStatus
                        || string.Equals(best?.DownloaderId, "karinauts.downloaders.xcom.video", StringComparison.OrdinalIgnoreCase)
                        || LinkMetadataFetcher.IsSyntheticCompanionLabel(best?.Label);

                    var detectedEntity = best?.SupportedEntity ?? "Video";
                    var targetEntity = string.Equals(defaultEntity, "auto", StringComparison.OrdinalIgnoreCase)
                        ? detectedEntity
                        : defaultEntity;
                    var normalizedUrl = string.IsNullOrWhiteSpace(best?.NormalizedUrl) ? matchUrl : best!.NormalizedUrl;

                    var isDuplicate = false;
                    string? duplicateReason = null;
                    if (best != null && !isCompanion && preflightCheck != null)
                    {
                        var preflight = await preflightCheck(normalizedUrl, targetEntity, ct);
                        isDuplicate = preflight.IsDuplicate;
                        duplicateReason = preflight.DuplicateReason;
                    }

                    var qualityOptions = best?.QualityOptions?
                        .Select(q => new BatchStagedQualityOptionDto(q.Id, q.Label))
                        .ToList();

                    inspected[idx] = new BatchStagedItemDto
                    {
                        Id = Guid.NewGuid().ToString("N")[..12],
                        RawUrl = url,
                        NormalizedUrl = normalizedUrl,
                        SourceUrl = best?.SourceUrl,
                        Label = !string.IsNullOrWhiteSpace(best?.Label) ? best!.Label : url,
                        DownloaderId = best?.DownloaderId,
                        DownloaderName = best?.DownloaderName,
                        CompanionTarget = isCompanion ? "x-archive" : null,
                        DetectedEntity = best?.SupportedEntity,
                        TargetEntity = targetEntity,
                        ManualEntityOverride = false,
                        QualityOptions = qualityOptions is { Count: > 0 } ? qualityOptions : null,
                        SelectedQualityId = qualityOptions?.FirstOrDefault()?.Id,
                        Status = best != null ? "ready" : (matchError != null ? "error" : "unsupported"),
                        StatusMessage = matchError ?? (best == null ? "No compatible downloader matched this URL." : null),
                        IsDuplicate = isDuplicate,
                        DuplicateReason = duplicateReason,
                        SourceOrigin = sourceOrigin,
                    };
                }
                finally
                {
                    sem.Release();
                }
            });
            await Task.WhenAll(tasks);
        }

        var added = new List<BatchStagedItemDto>();
        long finalRevision;
        await _lock.WaitAsync(CancellationToken.None);
        try
        {
            await EnsureHydratedUnlockedAsync();
            var liveLookup = BuildStagingLookupUnlocked(_state.Items);
            var nextItems = new List<BatchStagedItemDto>(_state.Items);
            var dismissed = new HashSet<string>(_state.DismissedUrls, StringComparer.OrdinalIgnoreCase);

            foreach (var item in inspected)
            {
                var k1 = CanonicalStagingKey(item.RawUrl);
                var k2 = CanonicalStagingKey(item.NormalizedUrl);
                if (liveLookup.TryGetValue(k1, out var existing) || liveLookup.TryGetValue(k2, out existing))
                {
                    if (!alreadyStaged.Any(a => string.Equals(a.Id, existing.Id, StringComparison.OrdinalIgnoreCase)))
                        alreadyStaged.Add(existing);
                    continue;
                }

                if (nextItems.Count < 2000)
                {
                    nextItems.Add(item);
                    added.Add(item);
                    liveLookup[k1] = item;
                    liveLookup[k2] = item;
                    dismissed.Remove(item.RawUrl);
                    dismissed.Remove(item.NormalizedUrl);
                }
            }

            if (added.Count > 0)
            {
                _state = _state with
                {
                    Revision = Math.Max(1, _state.Revision) + 1,
                    Items = nextItems,
                    DismissedUrls = dismissed.ToList(),
                    UpdatedAt = DateTimeOffset.UtcNow,
                };
                await PersistUnlockedAsync();
            }

            finalRevision = _state.Revision;
        }
        finally
        {
            _lock.Release();
        }

        return new BatchStagingAppendResultDto(
            AddedCount: added.Count,
            AlreadyStagedCount: alreadyStaged.Count,
            InvalidCount: invalid.Count,
            Added: added,
            AlreadyStaged: alreadyStaged,
            Invalid: invalid,
            Revision: finalRevision);
    }

    private static Dictionary<string, BatchStagedItemDto> BuildStagingLookupUnlocked(IEnumerable<BatchStagedItemDto> items)
    {
        var map = new Dictionary<string, BatchStagedItemDto>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            if (!string.IsNullOrWhiteSpace(item.RawUrl))
                map.TryAdd(CanonicalStagingKey(item.RawUrl), item);
            if (!string.IsNullOrWhiteSpace(item.NormalizedUrl))
                map.TryAdd(CanonicalStagingKey(item.NormalizedUrl), item);
        }
        return map;
    }

    private static string CanonicalStagingKey(string url)
    {
        var trimmed = (url ?? string.Empty).Trim();
        var xInfo = LinkMetadataFetcher.ParseXStatusUrl(trimmed);
        var effective = xInfo.IsXStatus ? xInfo.CanonicalUrl : trimmed;
        return effective.TrimEnd('/');
    }

    private async Task EnsureHydratedUnlockedAsync()
    {
        if (_hydrated || _store == null)
            return;

        var raw = await _store.GetAsync(StoreKey, CancellationToken.None);
        if (string.IsNullOrWhiteSpace(raw))
        {
            _hydrated = true;
            return;
        }

        try
        {
            var persisted = JsonSerializer.Deserialize<BatchStagingStateDto>(raw, JsonOpts);
            if (persisted != null)
            {
                _state = persisted with
                {
                    Revision = persisted.Revision > 0 ? persisted.Revision : 1,
                    Items = (persisted.Items ?? []).Select(i =>
                        string.Equals(i.Status, "inspecting", StringComparison.OrdinalIgnoreCase)
                            ? i with { Status = "pending" }
                            : i).ToList(),
                    DismissedUrls = persisted.DismissedUrls ?? [],
                };
            }
            _hydrated = true;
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
            _hydrated = true;
        }
    }

    private async Task PersistUnlockedAsync()
    {
        if (_store == null)
            return;

        var json = JsonSerializer.Serialize(_state, JsonOpts);
        await _store.SetAsync(StoreKey, json, CancellationToken.None);
    }
}
