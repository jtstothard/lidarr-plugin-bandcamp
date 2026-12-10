using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NLog;
using NzbDrone.Common.Http;
using NzbDrone.Core.Download.Clients.Bandcamp;
using NzbDrone.Core.Download.Clients.Bandcamp.Session;
using NzbDrone.Core.Http.Bandcamp;
using Xunit;

namespace Lidarr.Plugin.Bandcamp.Test.Download.Clients.Bandcamp
{
    /// <summary>
    /// Grabs of links from Bandcamp's download emails (#75): an expired link fails with a message that
    /// tells the fan how to fix it (Payment email addresses), never with the signed URL.
    /// </summary>
    public sealed class BandcampEmailedClaimProxyFixture : IDisposable
    {
        private const string Sig = "0123456789abcdef0123456789abcdef";
        private const string EmailedLink = "http://bandcamp.com/download?from=email&id=1000000001&payment_id=2000000001&sig=" + Sig + "&type=album";
        private const string HttpsLink = "https://bandcamp.com/download?from=email&id=1000000001&payment_id=2000000001&sig=" + Sig + "&type=album";

        private readonly Mock<IHttpClient> _http = new();
        private readonly ConcurrentQueue<HttpRequest> _requests = new();
        private readonly BandcampDownloadProxy _subject;
        private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "bandcamp-emailed-tests", Guid.NewGuid().ToString("N"));
        private string _page = DownloadPage();
        private string _stat = @"{""result"":""err"",""errortype"":""ExpirationError"",""retry_url"":""""}";

        public BandcampEmailedClaimProxyFixture()
        {
            var logger = LogManager.GetCurrentClassLogger();
            var client = new BandcampHttpClient(_http.Object, logger);
            _subject = new BandcampDownloadProxy(new BandcampApiClient(client, logger), client, logger);
            _http.Setup(h => h.ExecuteAsync(It.IsAny<HttpRequest>())).ReturnsAsync((HttpRequest request) =>
            {
                _requests.Enqueue(request);
                var uri = request.Url.FullUri;
                var body = uri == HttpsLink ? _page : uri.Contains("/statdownload/", StringComparison.Ordinal) ? _stat : "{}";
                return new HttpResponse(request, new HttpHeader(), body, HttpStatusCode.OK);
            });
        }

        public void Dispose()
        {
            try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, true); } catch { }
        }

        private BandcampDownloadItem Item() => new()
        {
            DownloadId = "emailed-1",
            AlbumUrl = EmailedLink + "#format=flac",
            Title = "Real Artist - Tough Crowd",
            OutputPath = _tempRoot,
            SessionProvider = Provider().Object
        };

        private static Mock<IBandcampSessionProvider> Provider()
        {
            var provider = new Mock<IBandcampSessionProvider>();
            var session = new BandcampSession("identity=fixture", 12345678);
            provider.Setup(p => p.GetSessionAsync(It.IsAny<CancellationToken>())).ReturnsAsync(session);
            provider.Setup(p => p.RenewAsync(It.IsAny<CancellationToken>())).ReturnsAsync(session);
            return provider;
        }

        [Fact]
        public async Task ExpiredEmailedLink_TellsTheFanToAddTheAddressAsAPaymentEmail()
        {
            var error = await Assert.ThrowsAsync<BandcampLinkExpiredException>(() => _subject.ExecuteDownloadAsync(Item(), CancellationToken.None));

            Assert.Contains("Payment email addresses", error.Message);
            Assert.Contains("Tough Crowd", error.Message);
            Assert.Contains("never submits an email address", error.Message);
            Assert.DoesNotContain(Sig, error.ToString());
            Assert.DoesNotContain("payment_id", error.ToString());
            // The emailed link was upgraded to https and went through the session.
            Assert.Contains(_requests, r => r.Url.FullUri == HttpsLink && r.Headers.GetValues("Cookie") != null);
            Assert.DoesNotContain(_requests, r => r.Url.FullUri.Contains("/checkout") || r.Url.FullUri.Contains("/email_download"));
        }

        [Fact]
        public async Task EmailedPageWithoutDownloads_AlsoExplainsPaymentEmails()
        {
            _page = "<html>nothing</html>";

            var error = await Assert.ThrowsAsync<DownloadException>(() => _subject.ExecuteDownloadAsync(Item(), CancellationToken.None));

            Assert.Contains("Payment email addresses", error.Message);
            Assert.DoesNotContain(Sig, error.ToString());
        }

        [Fact]
        public async Task OtherExpiredLinks_KeepTheGenericMessage()
        {
            var item = Item();
            item.AlbumUrl = "https://bandcamp.com/download?from=collection&id=1000000001&payment_id=2000000001&sig=" + Sig + "&type=album";
            _http.Setup(h => h.ExecuteAsync(It.IsAny<HttpRequest>())).ReturnsAsync((HttpRequest request) =>
            {
                var body = request.Url.FullUri.Contains("/statdownload/", StringComparison.Ordinal) ? _stat : _page;
                return new HttpResponse(request, new HttpHeader(), body, HttpStatusCode.OK);
            });

            var error = await Assert.ThrowsAsync<BandcampLinkExpiredException>(() => _subject.ExecuteDownloadAsync(item, CancellationToken.None));

            Assert.DoesNotContain("Payment email addresses", error.Message);
            Assert.Contains("expired", error.Message);
        }

        private static string DownloadPage()
        {
            var blob = $@"{{""digital_items"":[{{""item_id"":3000000001,""type"":""a"",""title"":""Tough Crowd"",""artist"":""Real Artist"",
                ""downloads"":{{""flac"":{{""url"":""https://popplers5.bandcamp.com/download/album?enc=flac&id=3000000001&sig={Sig}"",""size_mb"":""300MB""}}}}}}]}}";
            return $"<html><body><div id=\"pagedata\" data-blob=\"{WebUtility.HtmlEncode(blob)}\"></div></body></html>";
        }
    }
}
