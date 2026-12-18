using System.Text.Json;
using System.Text.Json.Serialization;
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
}

public sealed record BatchStagingStateDto
{
    public string InputText { get; init; } = string.Empty;
    public List<string> DismissedUrls { get; init; } = [];
    public List<BatchStagedItemDto> Items { get; init; } = [];
    public string DefaultEntity { get; init; } = "auto";
    public bool AutoApplyMetadata { get; init; } = true;
    public bool AllowDuplicates { get; init; }
    public BatchGenerateOptionsDto? Generate { get; init; }
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;
}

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

    public async Task<BatchStagingStateDto> SaveAsync(BatchStagingStateDto next, CancellationToken ct = default)
    {
        var sanitized = new BatchStagingStateDto
        {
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

        await _lock.WaitAsync(CancellationToken.None);
        try
        {
            await EnsureHydratedUnlockedAsync();
            _state = sanitized;
            await PersistUnlockedAsync();
            return _state;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<BatchStagingStateDto> ClearAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(CancellationToken.None);
        try
        {
            await EnsureHydratedUnlockedAsync();
            _state = new BatchStagingStateDto { UpdatedAt = DateTimeOffset.UtcNow };
            await PersistUnlockedAsync();
            return _state;
        }
        finally
        {
            _lock.Release();
        }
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
