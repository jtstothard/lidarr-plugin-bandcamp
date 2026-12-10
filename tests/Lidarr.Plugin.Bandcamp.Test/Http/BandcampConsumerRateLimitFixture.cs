using System;
using System.IO;
using System.Net;
using System.Threading.Tasks;
using Moq;
using NLog;
using NzbDrone.Common.Http;
using NzbDrone.Core.Download.Clients.Bandcamp;
using NzbDrone.Core.Download.Clients.Bandcamp.Session;
using NzbDrone.Core.Http.Bandcamp;
using Xunit;

namespace Lidarr.Plugin.Bandcamp.Test.Http;

public class BandcampConsumerRateLimitFixture
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task New429DuringExpiredCooldownCheckRemainsActive(bool replacement)
    {
        var now = new DateTime(2026, 11, 15, 12, 0, 0, DateTimeKind.Utc);
        Action? duringClock = null;
        var requests = 0;
        var transport = new Mock<IHttpClient>();
        transport.Setup(h => h.ExecuteAsync(It.IsAny<HttpRequest>())).ReturnsAsync((HttpRequest request) =>
        {
            requests++;
            return new HttpResponse(request, new HttpHeader(), "var pagedata = {\"fan_id\":123};", HttpStatusCode.OK);
        });
        var logger = LogManager.GetCurrentClassLogger();
        var api = new BandcampApiClient(new BandcampHttpClient(transport.Object, logger), logger);
        var settings = new BandcampDownloadSettings { Cookies = "identity=prior" };
        var owner = new BandcampSessionProvider(7, settings, api, logger, () =>
        {
            var action = System.Threading.Interlocked.Exchange(ref duringClock, null);
            action?.Invoke();
            return now;
        });
        var session = (await owner.GetSessionAsync())!;
        session.ReportRateLimit("1");
        now = now.AddSeconds(2);
        // A response on another thread extends the cooldown at the expiry-check seam.
        duringClock = () => Task.Run(() => session.ReportRateLimit("120"))
            .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        var result = replacement ? await owner.ReplaceIdentityAsync("identity=candidate") : await owner.ValidateAsync();
        Assert.Null(result);
        Assert.Equal(1, requests);
        Assert.False(session.CanRequest());
        Assert.Equal(BandcampSessionStatus.RateLimited, owner.State.Status);
        Assert.Contains(now.AddSeconds(120).ToString("yyyy-MM-dd HH:mm:ss"), owner.State.Problem!.Description);
        Assert.Equal("identity=prior", settings.Cookies);
        now = now.AddSeconds(121);
        Assert.NotNull(await owner.GetSessionAsync());
        Assert.Equal(2, requests);
    }

    [Theory]
    [InlineData("99999999999")]
    [InlineData("Fri, 31 Dec 9999 23:59:59 GMT")]
    [InlineData("Thu, 01 Jan 2032 00:00:00 GMT")]
    public async Task DownloadClientSession_FarFutureRetryAfter_IsCappedAtADay(string retryAfter)
    {
        var now = new DateTime(2026, 11, 15, 12, 0, 0, DateTimeKind.Utc);
        var transport = new Mock<IHttpClient>();
        transport.Setup(h => h.ExecuteAsync(It.IsAny<HttpRequest>())).ReturnsAsync((HttpRequest request) =>
            new HttpResponse(request, new HttpHeader(), "var pagedata = {\"fan_id\":123};", HttpStatusCode.OK));
        var logger = LogManager.GetCurrentClassLogger();
        var api = new BandcampApiClient(new BandcampHttpClient(transport.Object, logger), logger);
        var owner = new BandcampSessionProvider(7, new BandcampDownloadSettings { Cookies = "identity=prior" }, api, logger, () => now);
        var session = (await owner.GetSessionAsync())!;

        session.ReportRateLimit(retryAfter);

        Assert.Equal(now.AddHours(24), owner.RateLimitedUntilUtc);
        now = now.AddHours(24);
        Assert.True(session.CanRequest());
    }

    [Theory]
    [InlineData("99999999999", 86400)]
    [InlineData("86400", 86400)]
    [InlineData("86399", 86399)]
    [InlineData("120", 120)]
    [InlineData("0", 1)]
    [InlineData("Fri, 31 Dec 9999 23:59:59 GMT", 86400)]
    [InlineData("Sun, 15 Nov 2026 12:02:00 GMT", 120)]
    [InlineData("Sat, 14 Nov 2026 12:00:00 GMT", 1)]
    [InlineData("nonsense", 300)]
    public void RetryAfter_IsCappedAtADay(string retryAfter, int seconds)
    {
        var now = new DateTime(2026, 11, 15, 12, 0, 0, DateTimeKind.Utc);
        Assert.Equal(now.AddSeconds(seconds), BandcampRetryAfter.UntilUtc(retryAfter, now));
    }

    [Theory]
    [InlineData(false, "120", 120)]
    [InlineData(false, "Sat, 14 Nov 2026 12:02:00 GMT", 120)]
    [InlineData(false, "invalid", 300)]
    [InlineData(true, "120", 120)]
    [InlineData(true, "Sat, 14 Nov 2026 12:02:00 GMT", 120)]
    [InlineData(true, "invalid", 300)]
    // A huge Retry-After is capped at a day instead of stopping the account's requests for good.
    [InlineData(false, "99999999999", 86400)]
    [InlineData(true, "99999999999", 86400)]
    public async Task CollectionAndFile429BlockBothConsumersWithoutLoginAndRecoverWhenDue(bool file, string retryAfter, int waitSeconds)
    {
        var now = new DateTime(2026, 11, 14, 12, 0, 0, DateTimeKind.Utc);
        var initial = now;
        var requests = 0;
        var limited = false;
        var transport = new Mock<IHttpClient>();
        transport.Setup(h => h.ExecuteAsync(It.IsAny<HttpRequest>())).ReturnsAsync((HttpRequest request) =>
        {
            requests++;
            if (request.Url.FullUri == "https://bandcamp.com")
                return new HttpResponse(request, new HttpHeader(), "var pagedata = {\"fan_id\":123};", HttpStatusCode.OK);
            return new HttpResponse(request, new HttpHeader { { "Retry-After", retryAfter }, { "Content-Type", "application/zip" } },
                limited ? "slow down" : "{\"items\":[]}", limited ? HttpStatusCode.TooManyRequests : HttpStatusCode.OK);
        });
        var logger = LogManager.GetCurrentClassLogger();
        var client = new BandcampHttpClient(transport.Object, logger);
        var api = new BandcampApiClient(client, logger);
        var settings = new BandcampDownloadSettings { Cookies = "identity=prior", Email = "fan@example.test", Password = "password" };
        var owner = new BandcampSessionProvider(7, settings, api, logger, () => now, new BandcampLoginClient(client, logger));
        var search = new BandcampSharedSessionProvider(() => owner);
        var download = new BandcampSharedSessionProvider(() => owner);
        var session = (await search.GetSessionAsync())!;
        session.RateLimitObserver!("600");
        session.RateLimitObserver!("120");
        Assert.Contains(initial.AddSeconds(600).ToString("yyyy-MM-dd HH:mm:ss"), search.State.Problem!.Description);
        now = initial.AddSeconds(600);
        session = (await search.GetSessionAsync())!;
        initial = now;
        if (retryAfter.EndsWith("GMT", StringComparison.Ordinal))
            retryAfter = now.AddSeconds(waitSeconds).ToString("r");
        limited = true;
        using (api.ObserveSession(session))
        {
            using var destination = new MemoryStream();
            Assert.NotNull(await Record.ExceptionAsync(async () =>
            {
                if (file) await api.DownloadFileAsync(session.Cookies, "https://bcbits.com/archive", destination);
                else await api.GetCollectionAsync(session.Cookies, session.FanId);
            }));
            Assert.Equal(BandcampSessionStatus.RateLimited, search.State.Status);
            Assert.Equal(search.State.Status, download.State.Status);
            Assert.Same(search.State.Problem, download.State.Problem);
            Assert.Contains(initial.AddSeconds(waitSeconds).ToString("yyyy-MM-dd HH:mm:ss"), search.State.Problem!.Description);
            var count = requests;
            Assert.Null(await search.GetSessionAsync());
            Assert.Null(await download.RenewAsync());
            Assert.Null(await download.ReplaceIdentityAsync("identity=candidate"));
            // Even a session snapshot already handed out cannot issue the next file/collection request.
            Assert.NotNull(await Record.ExceptionAsync(() => api.GetCollectionAsync(session.Cookies, session.FanId)));
            now = initial.AddSeconds(waitSeconds - 1);
            Assert.Null(await search.GetSessionAsync());
            Assert.Equal(count, requests);
        }
        limited = false;
        now = initial.AddSeconds(waitSeconds);
        var recovered = (await download.GetSessionAsync())!;
        Assert.Equal("identity=prior", recovered.Cookies);
        using (api.ObserveSession(recovered)) await api.GetCollectionAsync(recovered.Cookies, recovered.FanId);
        Assert.Equal(BandcampSessionStatus.Valid, search.State.Status);
        Assert.Null(owner.LastLoginOutcome);
        Assert.Equal("identity=prior", settings.Cookies);
        Assert.Equal(5, requests); // initial validation, 429, due validation, recovered collection
    }
}
