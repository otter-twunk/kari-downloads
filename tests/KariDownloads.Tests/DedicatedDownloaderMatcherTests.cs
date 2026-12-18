using BatchDownloader;
using Cove.Core.DTOs;
using Cove.Core.Interfaces;
using Cove.Plugins;
using Cove.Sdk;

namespace KariDownloads.Tests;

[Collection("HostPacer")]
public sealed class DedicatedDownloaderMatcherTests : IDisposable
{
    private DateTimeOffset _now = new(2026, 12, 19, 6, 50, 0, TimeSpan.Zero);
    private readonly List<TimeSpan> _waits = [];

    public DedicatedDownloaderMatcherTests()
    {
        DedicatedDownloaderMatcher.SetProvidersForTests(null);
        HostPacer.ResetForTests();
        HostPacer.Clock = () => _now;
        HostPacer.Delay = (wait, _) =>
        {
            _waits.Add(wait);
            _now += wait;
            return Task.CompletedTask;
        };
    }

    public void Dispose()
    {
        DedicatedDownloaderMatcher.SetProvidersForTests(null);
        HostPacer.ResetForTests();
        HostPacer.Clock = () => DateTimeOffset.UtcNow;
        HostPacer.Delay = Task.Delay;
    }

    [Fact]
    public async Task MatchUrlAsync_WhenDedicatedProviderMatches_SkipsFallbackAndYtDlp()
    {
        var fallbackCalls = 0;
        var fallback = new RecordingDownloaderService(() => fallbackCalls++);

        var dedicated = new StubDownloaderProvider(
            [
                new DownloaderDescriptor(
                    "karinauts.downloaders.just-the-gays-com.video",
                    "JustTheGays.com Video Downloader",
                    DownloaderEntity.Video,
                    ["https://justthegays.com/*", "https://*.justthegays.com/*"],
                    DownloaderCapabilities.InlineMetadata)
            ],
            url => new DownloaderUrlMatch(
                "karinauts.downloaders.just-the-gays-com.video",
                url,
                QualityOptions: null,
                Label: "Fast Matched Scene"));

        var wildcardYtDlp = new StubDownloaderProvider(
            [
                new DownloaderDescriptor(
                    "cove.community.downloaders.ytdlp.video",
                    "yt-dlp",
                    DownloaderEntity.Video,
                    ["https://*", "http://*"],
                    DownloaderCapabilities.None)
            ],
            _ => throw new InvalidOperationException("Wildcard yt-dlp must not be invoked when a dedicated provider matches."));

        DedicatedDownloaderMatcher.SetProvidersForTests([wildcardYtDlp, dedicated]);

        var matches = await DedicatedDownloaderMatcher.MatchUrlAsync(
            "https://justthegays.com/video/237864-evan-ginger/",
            fallback,
            CancellationToken.None);

        Assert.Equal(0, fallbackCalls);
        var match = Assert.Single(matches);
        Assert.Equal("karinauts.downloaders.just-the-gays-com.video", match.DownloaderId);
        Assert.Equal("JustTheGays.com Video Downloader", match.DownloaderName);
        Assert.Equal("Video", match.SupportedEntity);
        Assert.Equal("Fast Matched Scene", match.Label);
    }

    [Fact]
    public async Task MatchUrlAsync_FastLocalDedicatedMatches_DoNotSleepBetweenSameHostUrls()
    {
        var fallback = new RecordingDownloaderService();
        var dedicated = new StubDownloaderProvider(
            [
                new DownloaderDescriptor(
                    "karinauts.downloaders.just-the-gays-com.video",
                    "JustTheGays.com Video Downloader",
                    DownloaderEntity.Video,
                    ["https://justthegays.com/*"],
                    DownloaderCapabilities.InlineMetadata)
            ],
            url => new DownloaderUrlMatch("karinauts.downloaders.just-the-gays-com.video", url, null, "Scene"));

        DedicatedDownloaderMatcher.SetProvidersForTests([dedicated]);

        for (var i = 0; i < 5; i++)
        {
            var matches = await DedicatedDownloaderMatcher.MatchUrlAsync(
                $"https://justthegays.com/video/{i}-test-scene/",
                fallback,
                CancellationToken.None);
            Assert.Single(matches);
        }

        Assert.Empty(_waits);
    }

    [Fact]
    public async Task MatchUrlAsync_WhenOnlyWildcardProviderMatches_FallsBackToDownloaderService()
    {
        var fallbackCalls = 0;
        var fallback = new RecordingDownloaderService(() => fallbackCalls++);

        var wildcard = new StubDownloaderProvider(
            [
                new DownloaderDescriptor(
                    "cove.community.downloaders.ytdlp.video",
                    "yt-dlp",
                    DownloaderEntity.Video,
                    ["*", "https://*", "http://*/*"],
                    DownloaderCapabilities.None)
            ],
            _ => throw new InvalidOperationException("Wildcard provider should not be called directly."));

        DedicatedDownloaderMatcher.SetProvidersForTests([wildcard]);

        var matches = await DedicatedDownloaderMatcher.MatchUrlAsync(
            "https://unknown-video-host.example/watch/123",
            fallback,
            CancellationToken.None);

        Assert.Equal(1, fallbackCalls);
        Assert.Single(matches);
        Assert.Equal("fallback-dl", matches[0].DownloaderId);
    }

    [Fact]
    public async Task MatchUrlAsync_WhenDedicatedProviderDiverts_FallsBackToDownloaderService()
    {
        var fallbackCalls = 0;
        var fallback = new RecordingDownloaderService(() => fallbackCalls++);

        var diverting = new StubDownloaderProvider(
            [
                new DownloaderDescriptor(
                    "wrapper.dl",
                    "Wrapper",
                    DownloaderEntity.Video,
                    ["https://wrapper.example/*"],
                    DownloaderCapabilities.None)
            ],
            _ => new DownloaderUrlMatch(
                "wrapper.dl",
                "https://target.example/v/1",
                QualityOptions: null,
                Label: "Diverted",
                SourceUrl: null,
                Divert: true));

        DedicatedDownloaderMatcher.SetProvidersForTests([diverting]);

        var matches = await DedicatedDownloaderMatcher.MatchUrlAsync(
            "https://wrapper.example/embed/1",
            fallback,
            CancellationToken.None);

        Assert.Equal(1, fallbackCalls);
        Assert.Equal("fallback-dl", matches[0].DownloaderId);
    }

    [Fact]
    public async Task MatchUrlAsync_WhenDedicatedProviderReturnsNull_FallsBackToDownloaderService()
    {
        var fallbackCalls = 0;
        var fallback = new RecordingDownloaderService(() => fallbackCalls++);

        var dedicated = new StubDownloaderProvider(
            [
                new DownloaderDescriptor(
                    "karinauts.downloaders.just-the-gays-com.video",
                    "JustTheGays.com Video Downloader",
                    DownloaderEntity.Video,
                    ["https://justthegays.com/*"],
                    DownloaderCapabilities.None)
            ],
            _ => null);

        DedicatedDownloaderMatcher.SetProvidersForTests([dedicated]);

        var matches = await DedicatedDownloaderMatcher.MatchUrlAsync(
            "https://justthegays.com/about/",
            fallback,
            CancellationToken.None);

        Assert.Equal(1, fallbackCalls);
        Assert.Equal("fallback-dl", matches[0].DownloaderId);
    }

    [Theory]
    [InlineData("https://justthegays.com/*", "https://justthegays.com/video/123/", true)]
    [InlineData("https://*.justthegays.com/*", "https://www.justthegays.com/video/123/", true)]
    [InlineData("https://*.justthegays.com/*", "https://justthegays.com/video/123/", true)]
    [InlineData("https://justthegays.com/*", "https://other.com/video/123/", false)]
    [InlineData("https://*", "https://justthegays.com/video/123/", false)]
    [InlineData("*", "https://justthegays.com/video/123/", false)]
    [InlineData("http*://*/*", "https://justthegays.com/video/123/", false)]
    public void IsDedicatedPatternMatch_ClassifiesPatternsAccurately(string pattern, string url, bool expected)
    {
        Assert.Equal(expected, DedicatedDownloaderMatcher.IsDedicatedPatternMatch(pattern, new Uri(url)));
    }

    private sealed class StubDownloaderProvider(
        IReadOnlyList<DownloaderDescriptor> descriptors,
        Func<string, DownloaderUrlMatch?> onMatch) : CoveExtensionBase, IDownloaderProvider
    {
        public IReadOnlyList<DownloaderDescriptor> GetDownloaders() => descriptors;

        public Task<DownloaderUrlMatch?> MatchAsync(string url, CancellationToken ct)
            => Task.FromResult(onMatch(url));

        public Task<DownloaderResult?> DownloadAsync(DownloaderRequest request, IDownloaderHost host, CancellationToken ct)
            => Task.FromResult<DownloaderResult?>(null);
    }

    private sealed class RecordingDownloaderService(Action? onMatch = null) : IDownloaderService
    {
        public Task<IReadOnlyList<DownloaderMatchDto>> MatchUrlAsync(string url, CancellationToken ct)
        {
            onMatch?.Invoke();
            IReadOnlyList<DownloaderMatchDto> result =
            [
                new DownloaderMatchDto("fallback-dl", "Fallback Downloader", "Video", url, "Fallback", [], null)
            ];
            return Task.FromResult(result);
        }

        public Task<DownloaderImportResult?> DownloadAndImportAsync(
            DownloaderImportRequest request,
            Cove.Core.Interfaces.IJobProgress? progress,
            CancellationToken ct)
            => Task.FromResult<DownloaderImportResult?>(null);
    }
}
