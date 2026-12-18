using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cove.Plugins;

namespace BatchDownloader;

public sealed record IdempotencyCachedResponse(
    int StatusCode,
    string BodyJson,
    DateTimeOffset CreatedAt);

public sealed class IdempotencyCacheService
{
    private const string StoreKey = "idempotency.v1";
    private const int MaxEntries = 2000;
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromHours(24);

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly SemaphoreSlim _storeLock = new(1, 1);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _keyGates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IdempotencyCachedResponse> _entries = new(StringComparer.Ordinal);
    private readonly TimeSpan _window;
    private IExtensionStore? _store;
    private bool _hydrated;

    public IdempotencyCacheService(TimeSpan? window = null)
    {
        _window = window ?? DefaultWindow;
    }

    public void AttachStore(IExtensionStore store)
    {
        _store = store;
        _hydrated = false;
    }

    public async Task TryWarmHydrateAsync(CancellationToken ct = default)
    {
        if (_store == null) return;
        await _storeLock.WaitAsync(ct);
        try
        {
            await EnsureHydratedUnlockedAsync();
        }
        catch
        {
            // Leave _hydrated = false so next request retries
        }
        finally
        {
            _storeLock.Release();
        }
    }

    public static string? NormalizeKey(string? rawHeader)
    {
        if (string.IsNullOrWhiteSpace(rawHeader))
            return null;
        var trimmed = rawHeader.Trim();
        if (trimmed.Length > 256)
            trimmed = trimmed[..256];
        return trimmed;
    }

    public async Task<(bool Replayed, int StatusCode, string BodyJson)> ExecuteAsync(
        string scope,
        string? actor,
        string? rawKey,
        Func<Task<(int StatusCode, object? Payload)>> handler,
        CancellationToken ct = default)
    {
        var key = NormalizeKey(rawKey);
        if (key == null)
        {
            var (status, payload) = await handler();
            return (false, status, JsonSerializer.Serialize(payload, JsonOpts));
        }

        var compositeKey = $"{scope}|{actor ?? "anonymous"}|{key}";
        var gate = _keyGates.GetOrAdd(compositeKey, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var existing = await TryGetAsync(compositeKey);
            if (existing != null)
                return (true, existing.StatusCode, existing.BodyJson);

            var (statusCode, payload) = await handler();
            var bodyJson = JsonSerializer.Serialize(payload, JsonOpts);

            // Cache 2xx responses so retries return the identical result; allow transient 4xx/5xx to be retried.
            if (statusCode is >= 200 and < 300)
            {
                await SetAsync(compositeKey, new IdempotencyCachedResponse(statusCode, bodyJson, DateTimeOffset.UtcNow));
            }

            return (false, statusCode, bodyJson);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<IdempotencyCachedResponse?> TryGetAsync(string compositeKey)
    {
        await _storeLock.WaitAsync(CancellationToken.None);
        try
        {
            await EnsureHydratedUnlockedAsync();
            var now = DateTimeOffset.UtcNow;
            if (_entries.TryGetValue(compositeKey, out var entry))
            {
                if (now - entry.CreatedAt <= _window)
                    return entry;
                _entries.Remove(compositeKey);
            }
            return null;
        }
        finally
        {
            _storeLock.Release();
        }
    }

    private async Task SetAsync(string compositeKey, IdempotencyCachedResponse response)
    {
        await _storeLock.WaitAsync(CancellationToken.None);
        try
        {
            await EnsureHydratedUnlockedAsync();
            var now = DateTimeOffset.UtcNow;
            PruneUnlocked(now);
            _entries[compositeKey] = response;
            if (_entries.Count > MaxEntries)
            {
                var toRemove = _entries
                    .OrderBy(kv => kv.Value.CreatedAt)
                    .Take(_entries.Count - MaxEntries)
                    .Select(kv => kv.Key)
                    .ToList();
                foreach (var k in toRemove)
                    _entries.Remove(k);
            }
            await PersistUnlockedAsync();
        }
        finally
        {
            _storeLock.Release();
        }
    }

    private void PruneUnlocked(DateTimeOffset now)
    {
        var expired = _entries
            .Where(kv => now - kv.Value.CreatedAt > _window)
            .Select(kv => kv.Key)
            .ToList();
        foreach (var k in expired)
            _entries.Remove(k);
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
            var dict = JsonSerializer.Deserialize<Dictionary<string, IdempotencyCachedResponse>>(raw, JsonOpts);
            if (dict != null)
            {
                var now = DateTimeOffset.UtcNow;
                _entries.Clear();
                foreach (var (k, v) in dict)
                {
                    if (now - v.CreatedAt <= _window)
                        _entries[k] = v;
                }
            }
            _hydrated = true;
        }
        catch (JsonException)
        {
            _hydrated = true;
        }
    }

    private async Task PersistUnlockedAsync()
    {
        if (_store == null)
            return;
        var json = JsonSerializer.Serialize(_entries, JsonOpts);
        await _store.SetAsync(StoreKey, json, CancellationToken.None);
    }
}
