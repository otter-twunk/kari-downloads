using BatchDownloader;

namespace KariDownloads.Tests;

[Collection("HostPacer")]
public sealed class HostPacerTests : IDisposable
{
    private DateTimeOffset _now = new(2026, 12, 11, 3, 30, 0, TimeSpan.Zero);
    private readonly List<TimeSpan> _waits = [];

    public HostPacerTests()
    {
        HostPacer.ResetForTests();
        HostPacer.Clock = () => _now;
        HostPacer.Delay = (wait, _) =>
        {
            lock (_waits)
                _waits.Add(wait);
            _now += wait;
            return Task.CompletedTask;
        };
    }

    public void Dispose()
    {
        HostPacer.ResetForTests();
        HostPacer.Clock = () => DateTimeOffset.UtcNow;
        HostPacer.Delay = Task.Delay;
    }

    [Fact]
    public async Task SameHost_RunsOneAtATime_WithIntervalBetweenStarts()
    {
        var running = 0;
        var maxRunning = 0;
        async Task<int> Work()
        {
            var now = Interlocked.Increment(ref running);
            maxRunning = Math.Max(maxRunning, now);
            await Task.Yield();
            Interlocked.Decrement(ref running);
            return 1;
        }

        var urls = new[]
        {
            "https://justthegays.com/video/1-a/",
            "https://www.justthegays.com/video/2-b/",
            "https://justthegays.com/video/3-c/"
        };
        await Task.WhenAll(urls.Select(u => HostPacer.RunAsync(u, Work, CancellationToken.None)));

        Assert.Equal(1, maxRunning);
        Assert.Equal(2, _waits.Count);
        Assert.All(_waits, w => Assert.Equal(HostPacer.SameHostInterval, w));
    }

    [Fact]
    public async Task DifferentHosts_DoNotWaitForEachOther()
    {
        var gate = new TaskCompletionSource();
        var started = 0;
        async Task<int> Blocking()
        {
            Interlocked.Increment(ref started);
            await gate.Task;
            return 1;
        }

        var a = HostPacer.RunAsync("https://justthegays.com/video/1-a/", Blocking, CancellationToken.None);
        var b = HostPacer.RunAsync("https://gay0day.com/videos/1/x/", Blocking, CancellationToken.None);

        for (var i = 0; i < 50 && Volatile.Read(ref started) < 2; i++)
            await Task.Delay(10);
        Assert.Equal(2, Volatile.Read(ref started));

        gate.SetResult();
        await Task.WhenAll(a, b);
        Assert.Empty(_waits);
    }

    [Theory]
    [InlineData("https://www.justthegays.com/video/1/", "justthegays.com")]
    [InlineData("https://JustTheGays.com/video/1/", "justthegays.com")]
    [InlineData("not a url", "not a url")]
    public void HostKey_IgnoresWwwAndCase(string url, string expected) => Assert.Equal(expected, HostPacer.HostKey(url));
}
