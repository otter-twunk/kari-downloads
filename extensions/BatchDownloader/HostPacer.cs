using System.Collections.Concurrent;

namespace BatchDownloader;

/// <summary>
/// Spreads URL matching out per site. Matching a URL makes every installed downloader fetch it
/// (yt-dlp included), so matching many URLs from one site at once looks like a burst to that site's
/// firewall: justthegays.com's Sucuri rate limit blocked the server for 20 minutes after a batch
/// matched about 70 of its URLs in a minute. URLs from one host now match one at a time, with at
/// least <see cref="SameHostInterval"/> between starts; different hosts still run in parallel.
/// </summary>
internal static class HostPacer
{
    public static TimeSpan SameHostInterval { get; set; } = TimeSpan.FromSeconds(2.5);

    // Replaceable in tests.
    internal static Func<DateTimeOffset> Clock = () => DateTimeOffset.UtcNow;
    internal static Func<TimeSpan, CancellationToken, Task> Delay = Task.Delay;

    private static readonly ConcurrentDictionary<string, HostSlot> Slots = new(StringComparer.OrdinalIgnoreCase);

    private sealed class HostSlot
    {
        public readonly SemaphoreSlim Lock = new(1, 1);
        public DateTimeOffset NextStart = DateTimeOffset.MinValue;
    }

    public static async Task<T> RunAsync<T>(string url, Func<Task<T>> action, CancellationToken ct)
    {
        var slot = Slots.GetOrAdd(HostKey(url), _ => new HostSlot());
        await slot.Lock.WaitAsync(ct);
        try
        {
            var wait = slot.NextStart - Clock();
            if (wait > TimeSpan.Zero)
                await Delay(wait, ct);
            slot.NextStart = Clock() + SameHostInterval;
            return await action();
        }
        finally
        {
            slot.Lock.Release();
        }
    }

    internal static void ResetForTests() => Slots.Clear();

    internal static string HostKey(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return url;
        var host = uri.Host;
        return host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..] : host;
    }
}
