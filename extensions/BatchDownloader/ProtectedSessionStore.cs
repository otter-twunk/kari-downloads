using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cove.Plugins;
using Microsoft.AspNetCore.DataProtection;

namespace BatchDownloader;

public interface ISessionPayloadProtector
{
    string Protect(string plaintext);
    string Unprotect(string ciphertext);
}

internal sealed class DataProtectionSessionProtector(IDataProtectionProvider provider) : ISessionPayloadProtector
{
    private readonly IDataProtector _protector = provider.CreateProtector("KariDownloads", "SiteSessions", "v2");

    public string Protect(string plaintext) => _protector.Protect(plaintext);
    public string Unprotect(string ciphertext) => _protector.Unprotect(ciphertext);
}

internal sealed record ProtectedEnvelope(int SchemaVersion, string Ciphertext);

internal sealed record PersistedBarrierRecord(
    string SiteKey,
    string Host,
    string Kind,
    string Code,
    DateTimeOffset? RetryAt);

/// <summary>
/// Encrypts <c>sessions.v2</c> at rest before writing to Cove's <see cref="IExtensionStore"/>,
/// fails closed (<c>SESSION_STORE_UNREADABLE</c>) on decryption errors without overwriting,
/// and persists non-secret host barrier deadlines separately in <c>barriers.v2</c>.
/// </summary>
internal sealed class ProtectedSessionStore
{
    public const string StoreKeyV2 = "sessions.v2";
    public const string LegacyStoreKeyV1 = "sessions.v1";
    public const string BarriersStoreKeyV2 = "barriers.v2";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly IExtensionStore? _store;
    private readonly ISessionPayloadProtector? _protector;

    public string StoreState { get; private set; } = "READY";

    public ProtectedSessionStore(IExtensionStore? store, ISessionPayloadProtector? protector)
    {
        _store = store;
        _protector = protector;
    }

    public static ISessionPayloadProtector CreateDefaultProtector(IServiceProvider? services)
    {
        var hostProvider = services?.GetService(typeof(IDataProtectionProvider)) as IDataProtectionProvider;
        if (hostProvider != null)
            return new DataProtectionSessionProtector(hostProvider);

        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir))
            baseDir = Path.GetTempPath();
        var keyDir = new DirectoryInfo(Path.Combine(baseDir, "KariDownloads", "dpapi-keys"));
        Directory.CreateDirectory(keyDir.FullName);

        var localProvider = DataProtectionProvider.Create(keyDir, builder =>
        {
            builder.SetApplicationName("KariDownloads.SiteAccess");
            if (OperatingSystem.IsWindows())
                builder.ProtectKeysWithDpapi();
        });
        return new DataProtectionSessionProtector(localProvider);
    }

    public async Task<List<StoredSiteSessionV2>?> TryLoadV2Async(CancellationToken ct)
    {
        if (_store == null)
        {
            StoreState = "MEMORY_ONLY";
            return null;
        }

        var raw = await _store.GetAsync(StoreKeyV2, ct);
        if (string.IsNullOrWhiteSpace(raw))
        {
            StoreState = "READY";
            return null;
        }

        if (_protector == null)
        {
            StoreState = "SESSION_STORE_UNREADABLE";
            throw new InvalidDataException("SESSION_STORE_UNREADABLE");
        }

        try
        {
            var envelope = JsonSerializer.Deserialize<ProtectedEnvelope>(raw, JsonOpts)
                ?? throw new InvalidDataException("SESSION_STORE_UNREADABLE");
            if (envelope.SchemaVersion != 2 || string.IsNullOrWhiteSpace(envelope.Ciphertext))
                throw new InvalidDataException("SESSION_STORE_UNREADABLE");

            var plain = _protector.Unprotect(envelope.Ciphertext);
            var list = JsonSerializer.Deserialize<List<StoredSiteSessionV2>>(plain, JsonOpts)
                ?? throw new InvalidDataException("SESSION_STORE_UNREADABLE");
            StoreState = "READY";
            return list;
        }
        catch (CryptographicException)
        {
            StoreState = "SESSION_STORE_UNREADABLE";
            throw new InvalidDataException("SESSION_STORE_UNREADABLE");
        }
        catch (JsonException)
        {
            StoreState = "SESSION_STORE_UNREADABLE";
            throw new InvalidDataException("SESSION_STORE_UNREADABLE");
        }
    }

    public async Task<string?> TryLoadLegacyV1RawAsync(CancellationToken ct)
    {
        if (_store == null)
            return null;
        var raw = await _store.GetAsync(LegacyStoreKeyV1, ct);
        return string.IsNullOrWhiteSpace(raw) ? null : raw;
    }

    public async Task SaveV2Async(IReadOnlyList<StoredSiteSessionV2> sessions, CancellationToken ct)
    {
        if (_store == null || _protector == null)
            return;

        var plain = JsonSerializer.Serialize(sessions, JsonOpts);
        var ciphertext = _protector.Protect(plain);
        var envelopeJson = JsonSerializer.Serialize(new ProtectedEnvelope(2, ciphertext), JsonOpts);
        await _store.SetAsync(StoreKeyV2, envelopeJson, ct);

        // Read back and verify decryption before clearing legacy state.
        var verifyRaw = await _store.GetAsync(StoreKeyV2, ct);
        if (string.IsNullOrWhiteSpace(verifyRaw))
            throw new InvalidDataException("SESSION_STORE_VERIFY_FAILED");
        var verifyEnv = JsonSerializer.Deserialize<ProtectedEnvelope>(verifyRaw, JsonOpts)
            ?? throw new InvalidDataException("SESSION_STORE_VERIFY_FAILED");
        _ = _protector.Unprotect(verifyEnv.Ciphertext);
        StoreState = "READY";
    }

    public async Task ClearLegacyV1TombstoneAsync(CancellationToken ct)
    {
        if (_store == null)
            return;
        await _store.SetAsync(LegacyStoreKeyV1, string.Empty, ct);
    }

    public async Task<List<PersistedBarrierRecord>> LoadBarriersAsync(CancellationToken ct)
    {
        if (_store == null)
            return [];

        try
        {
            var raw = await _store.GetAsync(BarriersStoreKeyV2, ct);
            if (string.IsNullOrWhiteSpace(raw))
                return [];
            return JsonSerializer.Deserialize<List<PersistedBarrierRecord>>(raw, JsonOpts) ?? [];
        }
        catch
        {
            return [];
        }
    }

    public async Task SaveBarriersAsync(IReadOnlyList<PersistedBarrierRecord> barriers, CancellationToken ct)
    {
        if (_store == null)
            return;

        var raw = JsonSerializer.Serialize(barriers, JsonOpts);
        await _store.SetAsync(BarriersStoreKeyV2, raw, ct);
    }
}
