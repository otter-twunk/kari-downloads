using AllbonerDownloader;
using BoyfriendtvDownloader;
using Cove.Plugins;
using Gay0dayDownloader;
using GayforfansDownloader;
using GayporntubeDownloader;
using GaysBeingGayDownloader;
using IcegaytubeDownloader;
using JustTheGaysComDownloader;
using JustTheGaysTvDownloader;
using Microsoft.Extensions.DependencyInjection;
using ThisvidDownloader;
using TnaflixDownloader;
using XhamsterDownloader;
using XvideosDownloader;

namespace KariDownloads.Tests;

public sealed class FastMatchConformanceTests
{
    public static IEnumerable<object[]> FastMatchDownloaders()
    {
        yield return [new JustTheGaysComDownloaderExtension(), "https://justthegays.com/video/237864-evan-ginger-solo/"];
        yield return [new GaysBeingGayDownloaderExtension(), "https://gaysbeinggay.com/video/366427-ashton-summers-fucks-bunker-i-spy-a-fitness-guy/"];
        yield return [new JustTheGaysTvDownloaderExtension(), "https://justthegays.tv/video/alex-doe-and-sam-roe-pxeg5"];
        yield return [new BoyfriendtvDownloaderExtension(), "https://www.boyfriendtv.com/videos/123456/sample-scene/"];
        yield return [new GayforfansDownloaderExtension(), "https://gayforfans.com/video/sample-slug/"];
        yield return [new IcegaytubeDownloaderExtension(), "https://www.icegaytube.tv/movies/123456/sample-scene"];
        yield return [new AllbonerDownloaderExtension(), "https://allboner.com/videos/96619/sample-scene/"];
        yield return [new Gay0dayDownloaderExtension(), "https://gay0day.com/videos/12345/sample-scene/"];
        yield return [new GayporntubeDownloaderExtension(), "https://www.gayporntube.com/video/2144881/sample-scene"];
        yield return [new ThisvidDownloaderExtension(), "https://thisvid.com/videos/sample-scene/"];
        yield return [new TnaflixDownloaderExtension(), "https://www.tnaflix.com/gay-porn/sample-scene/video5559312"];
        yield return [new XhamsterDownloaderExtension(), "https://xhamster.com/videos/sample-scene-xh12345"];
        yield return [new XvideosDownloaderExtension(), "https://www.xvideos.com/video.ufafckf7e90/sample_scene"];
    }

    [Theory]
    [MemberData(nameof(FastMatchDownloaders))]
    public async Task MatchAsync_MakesZeroHttpRequests(IDownloaderProvider provider, string sampleUrl)
    {
        var httpCalls = 0;
        var services = new ServiceCollection();
        services.AddSingleton<IHttpClientFactory>(new ThrowingHttpClientFactory(() => httpCalls++));
        using var sp = services.BuildServiceProvider();

        await provider.InitializeAsync(sp);

        var match = await provider.MatchAsync(sampleUrl, CancellationToken.None);

        Assert.Equal(0, httpCalls);
        Assert.NotNull(match);
        Assert.False(string.IsNullOrWhiteSpace(match.DownloaderId));
        Assert.False(string.IsNullOrWhiteSpace(match.NormalizedUrl));
        Assert.False(string.IsNullOrWhiteSpace(match.Label));
    }

    private sealed class ThrowingHttpClientFactory(Action onCreate) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            onCreate();
            throw new InvalidOperationException("MatchAsync must not make HTTP requests during staging.");
        }
    }
}
