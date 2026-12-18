using System.Text.Json;
using System.Text.Json.Serialization;
using Cove.Plugins;

namespace BatchDownloader;

public sealed record MetadataRepairJobDto
{
    public string IdempotencyKey { get; init; } = string.Empty;
    public int EntityId { get; init; }
    public string EntityType { get; init; } = "video";
    public string SourceUrl { get; init; } = string.Empty;
    public string? MediaId { get; init; }
    public string SiteKey { get; init; } = string.Empty;
    public string State { get; init; } = "Pending";
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? NotBefore { get; init; }
    public int Attempts { get; init; }
    public bool PreserveStudio { get; init; }
    public string BlendProfile { get; init; } = "safe-backfill-v1";
    public string? LastErrorCode { get; init; }
}

/// <summary>
/// Persistent, idempotent post-import metadata repair queue.
/// Decouples metadata enrichment from download completion so imported media is never re-downloaded
/// when a scraper encounters a site barrier or transient error.
/// </summary>
public sealed class MetadataRepairQueue
{
    private const string StoreKey = "metadata-repairs.v2";
    private const int MaxTransientAttempts = 3;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly List<MetadataRepairJobDto> _jobs = [];
    private IExtensionStore? _store;
    private bool _hydrated;

    public void AttachStore(IExtensionStore? store)
    {
        _store = store;
        _hydrated = false;
    }

    public async Task<IReadOnlyList<MetadataRepairJobDto>> ListAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await EnsureHydratedUnlockedAsync(ct);
            return _jobs.ToList();
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<bool> EnqueueOnceAsync(MetadataRepairJobDto job, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await EnsureHydratedUnlockedAsync(ct);
            var existingIdx = _jobs.FindIndex(j =>
                string.Equals(j.IdempotencyKey, job.IdempotencyKey, StringComparison.OrdinalIgnoreCase));
            if (existingIdx >= 0)
                return false;

            _jobs.Add(job);
            await PersistUnlockedAsync(CancellationToken.None);
            return true;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task MarkWaitingForAccessAsync(
        string idempotencyKey,
        string errorCode,
        DateTimeOffset? notBefore,
        CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await EnsureHydratedUnlockedAsync(ct);
            var idx = _jobs.FindIndex(j => string.Equals(j.IdempotencyKey, idempotencyKey, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
                return;

            _jobs[idx] = _jobs[idx] with
            {
                State = "WaitingForAccess",
                NotBefore = notBefore,
                LastErrorCode = errorCode
            };
            await PersistUnlockedAsync(CancellationToken.None);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task MarkCompletedAsync(string idempotencyKey, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await EnsureHydratedUnlockedAsync(ct);
            var idx = _jobs.FindIndex(j => string.Equals(j.IdempotencyKey, idempotencyKey, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
                return;

            _jobs[idx] = _jobs[idx] with { State = "Completed", LastErrorCode = null };
            await PersistUnlockedAsync(CancellationToken.None);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task MarkAttemptFailedAsync(string idempotencyKey, string errorCode, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await EnsureHydratedUnlockedAsync(ct);
            var idx = _jobs.FindIndex(j => string.Equals(j.IdempotencyKey, idempotencyKey, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
                return;

            var attempts = _jobs[idx].Attempts + 1;
            _jobs[idx] = _jobs[idx] with
            {
                Attempts = attempts,
                State = attempts >= MaxTransientAttempts ? "Failed" : "Pending",
                LastErrorCode = errorCode
            };
            await PersistUnlockedAsync(CancellationToken.None);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<int> WakeSiteAsync(string siteKey, DateTimeOffset now, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await EnsureHydratedUnlockedAsync(ct);
            var woken = 0;
            for (var i = 0; i < _jobs.Count; i++)
            {
                var job = _jobs[i];
                if (string.Equals(job.SiteKey, siteKey, StringComparison.OrdinalIgnoreCase) &&
                    job.State == "WaitingForAccess" &&
                    (!job.NotBefore.HasValue || job.NotBefore.Value <= now))
                {
                    _jobs[i] = job with { State = "Pending", NotBefore = null };
                    woken++;
                }
            }

            if (woken > 0)
                await PersistUnlockedAsync(CancellationToken.None);
            return woken;
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task EnsureHydratedUnlockedAsync(CancellationToken ct = default)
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
            var loaded = JsonSerializer.Deserialize<List<MetadataRepairJobDto>>(raw, JsonOpts);
            if (loaded != null)
            {
                _jobs.Clear();
                _jobs.AddRange(loaded);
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

    private async Task PersistUnlockedAsync(CancellationToken ct)
    {
        if (_store == null)
            return;

        // Keep up to 200 most recent entries so store stays bounded.
        var trimmed = _jobs.Count > 200 ? _jobs.Skip(_jobs.Count - 200).ToList() : _jobs;
        await _store.SetAsync(StoreKey, JsonSerializer.Serialize(trimmed, JsonOpts), CancellationToken.None);
    }
}
