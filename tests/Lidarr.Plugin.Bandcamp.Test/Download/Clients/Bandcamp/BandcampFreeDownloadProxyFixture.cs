using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NLog;
using NzbDrone.Common.Http;
using NzbDrone.Core.Download.Clients.Bandcamp;
using NzbDrone.Core.Download.Clients.Bandcamp.Session;
using NzbDrone.Core.Http.Bandcamp;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Parser.Model;
using Xunit;

namespace Lidarr.Plugin.Bandcamp.Test.Download.Clients.Bandcamp
{
    /// <summary>
    /// End-to-end proxy flow for artist-enabled free downloads (#73): direct free links run
    /// anonymously through the normal statdownload flow, album pages fall back to the artist's
    /// own free download link, and email/checkout-gated releases are never automated.
    /// </summary>
    public class BandcampFreeDownloadProxyFixture : IDisposable
    {
        private const string FreePage = BandcampFreeDownloadFixture.FreePage;
        private const string AlbumPage = "https://artist.bandcamp.com/album/free-one";
        private const string Homepage =
            @"<html><body><div id=""HomepageApp"" data-blob=""{&quot;pageContext&quot;:{&quot;identity&quot;:{&quot;fanId&quot;:12345678,&quot;isLoggedIn&quot;:true}}}""></div></body></html>";

        private static readonly byte[] Mp3Bytes = { 0x49, 0x44, 0x33, 0x04, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 };

        private readonly Mock<IHttpClient> _httpClientMock = new();
        private readonly ConcurrentQueue<HttpRequest> _requests = new();
        private readonly BandcampApiClient _apiClient;
        private readonly BandcampDownloadProxy _subject;
        private readonly string _tempRoot;
        private string? _albumPage;
        private string _freeDownloadPage = FreeDownloadPageBody();
        private byte[] _fileBytes = Mp3Bytes;

        public BandcampFreeDownloadProxyFixture()
        {
            var logger = LogManager.GetCurrentClassLogger();
            var bandcampHttpClient = new BandcampHttpClient(_httpClientMock.Object, logger);
            _apiClient = new BandcampApiClient(bandcampHttpClient, logger);
            _subject = new BandcampDownloadProxy(_apiClient, bandcampHttpClient, logger);
            _tempRoot = Path.Combine(Path.GetTempPath(), "bandcamp-free-tests", Guid.NewGuid().ToString("N"));

            _httpClientMock
                .Setup(c => c.ExecuteAsync(It.IsAny<HttpRequest>()))
                .ReturnsAsync((HttpRequest request) =>
                {
                    _requests.Enqueue(request);
                    var uri = request.Url.FullUri;
                    return uri switch
                    {
                        "https://bandcamp.com" => Text(Homepage, request),
                        FreePage => Text(_freeDownloadPage, request),
                        AlbumPage when _albumPage != null => Text(_albumPage, request),
                        // Live shape (2026-12-10): an anonymous free download is never "ok"; the resolver
                        // re-issues the signed link as retry_url, and a GET of that serves the file.
                        var stat when Regex.IsMatch(stat, @"^https://popplers5\.bandcamp\.com/statdownload/track\?enc=(mp3-320|flac)&fsig=0123456789abcdef0123456789abcdef&id=2000000001&ts=1796915224\.1179544840&\.rand=\d+&\.vrs=1$") =>
                            Text(@"if ( window.Downloads ) { Downloads.statResult( {""result"":""err"",""retry_url"":""https://popplers5.bandcamp.com/download/track?enc=" +
                                 Regex.Match(stat, "enc=([^&]+)").Groups[1].Value +
                                 @"&fsig=fedcba9876543210fedcba9876543210&id=2000000001&ts=1796916236.2"",""errortype"":""ExpiredFreeDownloadError"",""url"":""popplers5.bandcamp.com/statdownload/track"",""host"":""scruffycentral-1""} ) };", request),
                        var retry when retry.StartsWith("https://popplers5.bandcamp.com/download/track?enc=", StringComparison.Ordinal) &&
                                       retry.Contains("&fsig=fedcba9876543210fedcba9876543210&", StringComparison.Ordinal) =>
                            new HttpResponse(request, new HttpHeader { { "Content-Type", "audio/mpeg" } }, _fileBytes, HttpStatusCode.OK),
                        _ => Text(@"{""items"": []}", request)
                    };
                });
        }

        [Fact]
        public async Task FreeDownloadPage_DownloadsRequestedFormatAnonymouslyWithoutSession()
        {
            var item = Item(FreePage + "#format=mp3-320");

            await _subject.ExecuteDownloadAsync(item, CancellationToken.None);

            var file = Assert.Single(Directory.GetFiles(_tempRoot));
            Assert.EndsWith(".mp3", file, StringComparison.OrdinalIgnoreCase);
            Assert.True(item.IsFreeDownload);
            Assert.Equal(1.0, item.Progress);

            Assert.Contains(_requests, r => r.Url.FullUri.Contains("/statdownload/track?enc=mp3-320&", StringComparison.Ordinal));
            AssertNoCookieSent();
            AssertNoAccountOrGateRequests();
        }

        [Fact]
        public async Task FreeSingleTrackFlac_IsNamedAfterTheTrackAndCarriesLidarrsTags()
        {
            // Live 2026-12-10: Bandcamp serves a free track as one bare FLAC whose tags have no album.
            // Lidarr then rejected the import (64.5 % vs 80 %) until it was retagged and named.
            _fileBytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..",
                "ext", "Lidarr", "src", "NzbDrone.Core.Test", "Files", "Media", "nin.flac"));
            var item = Item(FreePage);
            item.RetagContext = new BandcampRetagContext
            {
                ArtistName = "Colour Me Wednesday",
                AlbumTitle = "Blossom (Teenage Fire Remix)",
                AlbumMusicBrainzId = "release-group-mbid",
                PreferredRelease = new BandcampRetagReleaseContext { ReleaseMusicBrainzId = "release-mbid", DiscCount = 1 },
                Tracks =
                {
                    new BandcampRetagTrackContext
                    {
                        AbsoluteTrackNumber = 1,
                        MediumNumber = 1,
                        Title = "Blossom (Teenage Fire Remix)",
                        RecordingMusicBrainzId = "recording-mbid",
                        ReleaseTrackMusicBrainzId = "release-track-mbid"
                    }
                }
            };

            await _subject.ExecuteDownloadAsync(item, CancellationToken.None);

            var file = Assert.Single(Directory.GetFiles(_tempRoot));
            Assert.Equal("01 - Blossom (Teenage Fire Remix).flac", Path.GetFileName(file));
            ParsedTrackInfo parsed = new AudioTag(file);
            Assert.Equal("Blossom (Teenage Fire Remix)", parsed.AlbumTitle);
            Assert.Equal("Blossom (Teenage Fire Remix)", parsed.Title);
            Assert.Equal("release-mbid", parsed.ReleaseMBId);
            Assert.Equal("recording-mbid", parsed.RecordingMBId);
            Assert.Equal("release-track-mbid", parsed.TrackMBId);
            AssertNoCookieSent();
        }

        [Fact]
        public async Task FreeDownloadPage_DefaultsToFlac()
        {
            var item = Item(FreePage);

            await _subject.ExecuteDownloadAsync(item, CancellationToken.None);

            Assert.Contains(_requests, r => r.Url.FullUri.Contains("/statdownload/track?enc=flac&", StringComparison.Ordinal));
        }

        [Fact]
        public async Task FreeDownloadPage_WithSessionProvider_NeverAsksForOrRenewsSession()
        {
            var provider = new Mock<IBandcampSessionProvider>();
            var item = Item(FreePage, provider.Object);

            await _subject.ExecuteDownloadAsync(item, CancellationToken.None);

            provider.Verify(p => p.GetSessionAsync(It.IsAny<CancellationToken>()), Times.Never);
            provider.Verify(p => p.RenewAsync(It.IsAny<CancellationToken>()), Times.Never);
            AssertNoCookieSent();
        }

        [Fact]
        public async Task FreeDownloadPage_WithoutDownloads_FailsWithoutRenewalOrEchoingTheSignedLink()
        {
            _freeDownloadPage = "<html><body>This free download has expired.</body></html>";
            var provider = new Mock<IBandcampSessionProvider>();
            var item = Item(FreePage, provider.Object);

            var error = await Assert.ThrowsAsync<DownloadException>(() => _subject.ExecuteDownloadAsync(item, CancellationToken.None));

            Assert.Contains("free download page", error.Message);
            Assert.DoesNotContain("fsig", error.Message);
            provider.Verify(p => p.RenewAsync(It.IsAny<CancellationToken>()), Times.Never);
            Assert.DoesNotContain(_requests, r => r.Url.FullUri.Contains("statdownload", StringComparison.Ordinal));
        }

        [Fact]
        public async Task AlbumPageNotInCollection_UsesArtistsDirectFreeDownload()
        {
            _albumPage = BandcampFreeDownloadFixture.ReleasePage(
                $@"{{""freeDownloadPage"":""{FreePage}"",""current"":{{""download_pref"":1,""minimum_price"":1.5}}}}");
            var item = Item(AlbumPage + "#format=mp3-320", SessionProvider());

            await _subject.ExecuteDownloadAsync(item, CancellationToken.None);

            Assert.Single(Directory.GetFiles(_tempRoot));
            Assert.True(item.IsFreeDownload);

            // The collection is checked first with the account; the public page and the free
            // download itself carry no account cookie.
            Assert.Contains(_requests, r => r.Url.FullUri.Contains("/api/fancollection/1/collection_items", StringComparison.Ordinal));
            Assert.All(_requests.Where(r => r.Url.FullUri == AlbumPage || r.Url.FullUri == FreePage || r.Url.Host != "bandcamp.com"),
                r => Assert.Null(r.Headers.GetValues("Cookie")));
            AssertNoGateRequests();
        }

        [Fact]
        public async Task AlbumPageEmailGated_RefusesWithClaimInBrowserMessageAndNeverSubmitsEmail()
        {
            _albumPage = BandcampFreeDownloadFixture.ReleasePage(
                @"{""freeDownloadPage"":null,""current"":{""download_pref"":1,""minimum_price"":0.0,""require_email"":1}}");
            var provider = SessionProviderMock();
            var item = Item(AlbumPage, provider.Object);

            var error = await Assert.ThrowsAsync<DownloadException>(() => _subject.ExecuteDownloadAsync(item, CancellationToken.None));

            Assert.Contains("never submits your email", error.Message);
            Assert.Contains(AlbumPage, error.Message);
            provider.Verify(p => p.RenewAsync(It.IsAny<CancellationToken>()), Times.Never);
            AssertNoGateRequests();
            Assert.DoesNotContain(_requests, r => r.Url.FullUri.StartsWith("https://bandcamp.com/download", StringComparison.Ordinal));
        }

        [Fact]
        public async Task AlbumPageNameYourPriceZero_RefusesWithClaimInBrowserMessage()
        {
            _albumPage = BandcampFreeDownloadFixture.ReleasePage(
                @"{""freeDownloadPage"":null,""current"":{""download_pref"":2,""minimum_price"":0.0}}");
            var provider = SessionProviderMock();
            var item = Item(AlbumPage, provider.Object);

            var error = await Assert.ThrowsAsync<DownloadException>(() => _subject.ExecuteDownloadAsync(item, CancellationToken.None));

            Assert.Contains("$0 minimum", error.Message);
            provider.Verify(p => p.RenewAsync(It.IsAny<CancellationToken>()), Times.Never);
            AssertNoGateRequests();
        }

        [Fact]
        public async Task AlbumPagePaidAndNotOwned_KeepsNotInCollectionError()
        {
            _albumPage = BandcampFreeDownloadFixture.ReleasePage(
                @"{""freeDownloadPage"":null,""current"":{""download_pref"":2,""minimum_price"":7.0}}");
            var item = Item(AlbumPage, SessionProvider());

            var error = await Assert.ThrowsAsync<DownloadException>(() => _subject.ExecuteDownloadAsync(item, CancellationToken.None));

            Assert.Contains("not be in your Bandcamp collection", error.Message);
            Assert.False(item.IsFreeDownload);
        }

        [Fact]
        public async Task AlbumPageChallenge_FailsWithoutSolvingIt()
        {
            _albumPage = "<html><title>Client Challenge</title><script src=\"/_fs-ch-x/script.js\"></script></html>";
            var item = Item(AlbumPage, SessionProvider());

            var error = await Assert.ThrowsAsync<DownloadException>(() => _subject.ExecuteDownloadAsync(item, CancellationToken.None));

            Assert.Contains("challenge", error.Message);
            Assert.Equal(1, _requests.Count(r => r.Url.FullUri == AlbumPage));
        }

        [Theory]
        [InlineData("https://bandcamp.com/stream_redirect?enc=mp3-128&track_id=2000000001&ts=1&t=abc")]
        [InlineData("https://t4.bcbits.com/stream/0123/mp3-128/2000000001?p=0&ts=1&t=abc")]
        public async Task PreviewStreamUrl_RefusedBeforeAnyRequest(string url)
        {
            var item = Item(url, SessionProvider());

            var error = await Assert.ThrowsAsync<DownloadException>(() => _subject.ExecuteDownloadAsync(item, CancellationToken.None));

            Assert.Equal(BandcampDownloadProxy.PreviewStreamRefusal, error.Message);
            Assert.Empty(_requests);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_tempRoot))
                {
                    Directory.Delete(_tempRoot, recursive: true);
                }
            }
            catch
            {
                // best effort cleanup
            }
        }

        private BandcampDownloadItem Item(string url, IBandcampSessionProvider? provider = null) => new()
        {
            AlbumUrl = url,
            Title = "Lance - key-73",
            OutputPath = _tempRoot,
            SessionProvider = provider
        };

        private BandcampSessionProvider SessionProvider() =>
            new(1, new BandcampDownloadSettings { Cookies = "identity=testcookie" }, _apiClient, LogManager.GetCurrentClassLogger());

        private static Mock<IBandcampSessionProvider> SessionProviderMock()
        {
            var provider = new Mock<IBandcampSessionProvider>();
            provider.Setup(p => p.GetSessionAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new BandcampSession("identity=testcookie", 12345678));
            provider.Setup(p => p.RenewAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new BandcampSession("identity=renewed", 12345678));
            return provider;
        }

        private void AssertNoCookieSent()
        {
            Assert.NotEmpty(_requests);
            Assert.All(_requests, r => Assert.Null(r.Headers.GetValues("Cookie")));
        }

        private void AssertNoAccountOrGateRequests()
        {
            Assert.DoesNotContain(_requests, r => r.Url.FullUri == "https://bandcamp.com");
            Assert.DoesNotContain(_requests, r => r.Url.FullUri.Contains("/api/", StringComparison.Ordinal));
            AssertNoGateRequests();
        }

        private void AssertNoGateRequests()
        {
            Assert.DoesNotContain(_requests, r =>
                r.Url.FullUri.Contains("/checkout", StringComparison.OrdinalIgnoreCase) ||
                r.Url.FullUri.Contains("/email_download", StringComparison.OrdinalIgnoreCase) ||
                r.Url.FullUri.Contains("/download_check", StringComparison.OrdinalIgnoreCase) ||
                r.Url.FullUri.Contains("/stream", StringComparison.OrdinalIgnoreCase));
        }

        private static HttpResponse Text(string content, HttpRequest request) =>
            new(request, new HttpHeader(), content, HttpStatusCode.OK);

        /// <summary>The download page Bandcamp serves logged-out fans for a free release (data-blob, trimmed).</summary>
        private static string FreeDownloadPageBody()
        {
            const string query = "fsig=0123456789abcdef0123456789abcdef&id=2000000001&ts=1796915224.1179544840";
            var blob = $@"{{""logged_out_fan"":true,""is_redownload"":false,""digital_items"":[{{
                ""item_id"":2000000001,""type"":""track"",""title"":""key-73"",""artist"":""Lance"",
                ""download_pref"":1,""is_pure_free"":true,""is_name_your_price"":false,
                ""downloads"":{{
                    ""mp3-320"":{{""url"":""https://popplers5.bandcamp.com/download/track?enc=mp3-320&{query}"",""size_mb"":""1.8MB""}},
                    ""flac"":{{""url"":""https://popplers5.bandcamp.com/download/track?enc=flac&{query}"",""size_mb"":""4.5MB""}}
                }}}}]}}";
            return $"<html><body><div id=\"pagedata\" data-blob=\"{WebUtility.HtmlEncode(blob)}\"></div></body></html>";
        }
    }
}
