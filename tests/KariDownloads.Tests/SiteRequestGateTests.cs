using System.Net;
using KariDownloads.Shared;

namespace KariDownloads.Tests;

[Collection("SiteRequestGate")]
public sealed class SiteRequestGateTests : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2.5);
    private DateTimeOffset _now = new(2026, 12, 11, 3, 30, 0, TimeSpan.Zero);
    private readonly List<TimeSpan> _waits = [];

    public SiteRequestGateTests()
    {
        SiteRequestGate.ResetForTests();
        SiteRequestGate.Clock = () => _now;
        SiteRequestGate.Delay = (wait, _) =>
        {
            _waits.Add(wait);
            _now += wait;
            return Task.CompletedTask;
        };
    }

    public void Dispose()
    {
        SiteRequestGate.ResetForTests();
        SiteRequestGate.Clock = () => DateTimeOffset.UtcNow;
        SiteRequestGate.Delay = Task.Delay;
    }

    [Fact]
    public async Task SameHost_SecondRequestWaitsForTheInterval()
    {
        var handler = new ScriptedHandler(_ => Html(HttpStatusCode.OK, "<html>ok</html>"));
        using var client = new HttpClient(handler);

        await SiteRequestGate.FetchHtmlAsync(client, "https://justthegays.com/video/1-a/", Interval, CancellationToken.None);
        _now += TimeSpan.FromSeconds(1);
        await SiteRequestGate.FetchHtmlAsync(client, "https://www.justthegays.com/video/2-b/", Interval, CancellationToken.None);

        Assert.Equal(2, handler.Calls);
        Assert.Equal([TimeSpan.FromSeconds(1.5)], _waits);
    }

    [Fact]
    public async Task Http429_BlocksHostForRetryAfter_WithoutFurtherRequests()
    {
        var handler = new ScriptedHandler(_ =>
        {
            var response = Html(HttpStatusCode.TooManyRequests, "slow down");
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(1200));
            return response;
        });
        using var client = new HttpClient(handler);

        var first = await Assert.ThrowsAsync<SiteRateLimitedException>(() =>
            SiteRequestGate.FetchHtmlAsync(client, "https://justthegays.com/video/1-a/", Interval, CancellationToken.None));
        Assert.Equal("justthegays.com", first.Host);
        Assert.Contains("HTTP 429", first.Message);
        Assert.Contains("20 more minute", first.Message);

        _now += TimeSpan.FromMinutes(10);
        await Assert.ThrowsAsync<SiteRateLimitedException>(() =>
            SiteRequestGate.FetchHtmlAsync(client, "https://justthegays.com/video/2-b/", Interval, CancellationToken.None));
        Assert.True(SiteRequestGate.IsBlocked("https://justthegays.com/anything"));
        Assert.Equal(1, handler.Calls);

        handler.Respond = _ => Html(HttpStatusCode.OK, "<html>back</html>");
        _now += TimeSpan.FromMinutes(11);
        Assert.Equal("<html>back</html>", await SiteRequestGate.FetchHtmlAsync(client, "https://justthegays.com/video/3-c/", Interval, CancellationToken.None));
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task SucuriRedirectChallenge_BlocksForDefaultPeriod()
    {
        var handler = new ScriptedHandler(_ =>
        {
            var response = Html(HttpStatusCode.TemporaryRedirect, string.Empty);
            response.Headers.TryAddWithoutValidation("Server", "Sucuri/Cloudproxy");
            response.Headers.Location = new Uri("https://justthegays.com/video/1-a/");
            return response;
        });
        using var client = new HttpClient(handler);

        var ex = await Assert.ThrowsAsync<SiteRateLimitedException>(() =>
            SiteRequestGate.FetchHtmlAsync(client, "https://justthegays.com/video/1-a/", Interval, CancellationToken.None));

        Assert.Contains("Sucuri firewall challenge, HTTP 307", ex.Message);
        Assert.Equal(_now + SiteRequestGate.DefaultBlock, ex.BlockedUntil);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task AutomatedTrafficBlockPage_BlocksHost()
    {
        var handler = new ScriptedHandler(_ => Html(
            HttpStatusCode.Forbidden,
            "<title>Access denied</title><h1>Request blocked</h1><p>Our security systems stopped this request. " +
            "This can happen when traffic from your network, VPN or browser looks automated.</p>"));
        using var client = new HttpClient(handler);

        var ex = await Assert.ThrowsAsync<SiteRateLimitedException>(() =>
            SiteRequestGate.FetchHtmlAsync(client, "https://justthegays.tv/video/a-b-q3b15", Interval, CancellationToken.None));

        Assert.Equal("justthegays.tv", ex.Host);
        Assert.Contains("automated traffic, HTTP 403", ex.Message);
        await Assert.ThrowsAsync<SiteRateLimitedException>(() =>
            SiteRequestGate.FetchHtmlAsync(client, "https://justthegays.tv/video/c-d-x1y2z", Interval, CancellationToken.None));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task CloudflareMitigatedResponse_BlocksHost()
    {
        var handler = new ScriptedHandler(_ =>
        {
            var response = Html(HttpStatusCode.Forbidden, "<title>Just a moment...</title>");
            response.Headers.TryAddWithoutValidation("cf-mitigated", "challenge");
            return response;
        });
        using var client = new HttpClient(handler);

        var ex = await Assert.ThrowsAsync<SiteRateLimitedException>(() =>
            SiteRequestGate.FetchHtmlAsync(client, "https://example.net/page", Interval, CancellationToken.None));

        Assert.Contains("Cloudflare challenge, HTTP 403", ex.Message);
    }

    [Fact]
    public async Task PlainForbidden_IsAnOrdinaryError()
    {
        var handler = new ScriptedHandler(_ => Html(HttpStatusCode.Forbidden, "<html>members only</html>"));
        using var client = new HttpClient(handler);

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            SiteRequestGate.FetchHtmlAsync(client, "https://example.com/private", Interval, CancellationToken.None));
        Assert.False(SiteRequestGate.IsBlocked("https://example.com/"));
    }

    [Fact]
    public async Task OrdinaryErrorsAndSucuriPages_DoNotBlock()
    {
        var handler = new ScriptedHandler(request =>
        {
            var response = request.RequestUri!.AbsolutePath.Contains("missing")
                ? Html(HttpStatusCode.NotFound, "not found")
                : Html(HttpStatusCode.OK, "<html>video page</html>");
            response.Headers.TryAddWithoutValidation("Server", "Sucuri/Cloudproxy");
            return response;
        });
        using var client = new HttpClient(handler);

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            SiteRequestGate.FetchHtmlAsync(client, "https://justthegays.com/video/missing/", Interval, CancellationToken.None));
        Assert.False(SiteRequestGate.IsBlocked("https://justthegays.com/"));

        Assert.Equal("<html>video page</html>", await SiteRequestGate.FetchHtmlAsync(client, "https://justthegays.com/video/1-a/", Interval, CancellationToken.None));
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task OtherHosts_AreNotSlowedByABlockedHost()
    {
        var handler = new ScriptedHandler(request => request.RequestUri!.Host.Contains("justthegays")
            ? Html(HttpStatusCode.TooManyRequests, "slow down")
            : Html(HttpStatusCode.OK, "<html>other</html>"));
        using var client = new HttpClient(handler);

        await Assert.ThrowsAsync<SiteRateLimitedException>(() =>
            SiteRequestGate.FetchHtmlAsync(client, "https://justthegays.com/video/1-a/", Interval, CancellationToken.None));

        Assert.Equal("<html>other</html>", await SiteRequestGate.FetchHtmlAsync(client, "https://example.org/x", Interval, CancellationToken.None));
        Assert.Empty(_waits);
    }

    private static HttpResponseMessage Html(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body) };

    private sealed class ScriptedHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = respond;
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(Respond(request));
        }
    }
}
