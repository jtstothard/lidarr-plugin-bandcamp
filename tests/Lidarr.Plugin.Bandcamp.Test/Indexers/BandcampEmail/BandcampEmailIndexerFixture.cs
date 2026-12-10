using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NLog;
using NLog.Config;
using NLog.Targets;
using NzbDrone.Common.Http;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Download.Clients.Bandcamp;
using NzbDrone.Core.Download.Clients.Bandcamp.Session;
using NzbDrone.Core.Http.Bandcamp;
using NzbDrone.Core.Indexers;
using NzbDrone.Core.Indexers.BandcampEmail;
using NzbDrone.Core.Parser;
using Xunit;

namespace Lidarr.Plugin.Bandcamp.Test.Indexers.BandcampEmail
{
    /// <summary>
    /// The email indexer (#75): one release per emailed claim, named from the download page (not the
    /// sender, which may be a label), at most one page read per claim, a per-sync cap, back-off on
    /// failures, a pause on challenges, and logs without links, credentials or addresses.
    /// </summary>
    public class BandcampEmailIndexerFixture
    {
        private const string Sig = "0123456789abcdef0123456789abcdef";
        private const string Username = "fan.private@example.test";
        private const string Password = "imap-app-password-secret";

        private readonly Mock<IHttpClient> _http = new();
        private readonly ConcurrentQueue<HttpRequest> _requests = new();
        private readonly Mock<IBandcampMailboxReader> _mailbox = new();
        private readonly Mock<IIndexerStatusService> _status = new();
        private readonly Mock<IBandcampSessionProviderRegistry> _sessions = new();
        private DateTime _now = DateTime.UtcNow;
        private readonly BandcampEmailReleaseCache _cache = new();
        private readonly MemoryTarget _logs = new() { Layout = "${level} ${message} ${exception:format=tostring}" };
        private readonly LogFactory _logFactory = new();
        private readonly BandcampEmailIndexer _subject;
        private readonly BandcampEmailIndexerSettings _settings;
        private readonly Dictionary<string, Func<HttpRequest, HttpResponse>> _pages = new();
        private List<BandcampDownloadEmail> _emails = new();

        public BandcampEmailIndexerFixture()
        {
            var config = new LoggingConfiguration();
            config.AddRule(LogLevel.Trace, LogLevel.Fatal, _logs);
            _logFactory.Configuration = config;
            var logger = _logFactory.GetLogger("bandcamp-email-test");

            _http.Setup(h => h.ExecuteAsync(It.IsAny<HttpRequest>())).ReturnsAsync((HttpRequest request) =>
            {
                _requests.Enqueue(request);
                return _pages.TryGetValue(request.Url.FullUri, out var page)
                    ? page(request)
                    : new HttpResponse(request, new HttpHeader(), "not found", HttpStatusCode.NotFound);
            });
            _mailbox.Setup(m => m.ReadDownloadEmailsAsync(It.IsAny<BandcampMailboxQuery>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => new BandcampMailboxReadResult { Emails = _emails, Matched = _emails.Count });

            var bandcampHttp = new BandcampHttpClient(_http.Object, logger);
            _subject = new BandcampEmailIndexer(_http.Object, new BandcampApiClient(bandcampHttp, logger), _mailbox.Object, _cache,
                _sessions.Object, _status.Object, Mock.Of<IConfigService>(), Mock.Of<IParsingService>(), logger)
            {
                Clock = () => _now
            };
            _settings = new BandcampEmailIndexerSettings { Username = Username, Password = Password };
            _subject.Definition = new IndexerDefinition { Id = 9, Name = "Bandcamp Email", Settings = _settings };
        }

        private static string Link(int n) =>
            $"https://bandcamp.com/download?from=email&id=10000000{n:00}&payment_id=20000000{n:00}&sig={Sig}&type=album";

        private static BandcampDownloadEmail Email(int n, string sender = "Big Label", string title = "Tough Crowd", int daysAgo = 1)
        {
            var body = $"To start your free download of \"{title},\" please click the following link:\n\n{Link(n)}\n";
            return BandcampDownloadEmail.TryParse(new BandcampMailboxMessage
            {
                FromAddress = "noreply@bandcamp.com",
                FromName = sender,
                Subject = "Your download from " + sender,
                DateUtc = DateTime.UtcNow.AddDays(-daysAgo),
                TextBody = body
            })!;
        }

        private void Page(int n, string artist, string title, double flacMb = 312.5, double mp3Mb = 98.25)
        {
            Page(n, artist, title, ("flac", flacMb + "MB"), ("mp3-320", mp3Mb + "MB"));
        }

        private void Page(int n, string artist, string title, params (string Format, string? Size)[] formats)
        {
            var downloads = string.Join(",", formats.Select(f =>
                $@"""{f.Format}"":{{""url"":""https://popplers5.bandcamp.com/download/album?enc={f.Format}&id=1&sig={Sig}""" +
                (f.Size == null ? string.Empty : $@",""size_mb"":""{f.Size}""") + "}"));
            var blob = $@"{{""digital_items"":[{{""item_id"":30000000{n:00},""type"":""a"",""title"":""{title}"",""artist"":""{artist}"",
                ""downloads"":{{{downloads}}}}}]}}";
            var html = $"<html><body><div id=\"pagedata\" data-blob=\"{WebUtility.HtmlEncode(blob)}\"></div></body></html>";
            _pages[Link(n)] = r => new HttpResponse(r, new HttpHeader(), html, HttpStatusCode.OK);
        }

        private string Logs => string.Join("\n", _logs.Logs);

        [Fact]
        public async Task LabelEmail_IsNamedAfterTheReleaseArtistFromTheDownloadPage()
        {
            _emails = new() { Email(1, sender: "Big Label", title: "Tough Crowd") };
            Page(1, "Real Artist", "Tough Crowd");

            var release = Assert.Single(await _subject.FetchRecent());

            Assert.Equal("Real Artist - Tough Crowd [WEB] [FLAC]", release.Title);
            Assert.Equal("Real Artist", release.Artist);
            Assert.Equal("Tough Crowd", release.Album);
            Assert.Equal(Link(1) + "#format=flac", release.DownloadUrl);
            Assert.Equal(nameof(BandcampDownloadProtocol), release.DownloadProtocol);
            Assert.Equal("FLAC", release.Codec);
            Assert.Equal((long)(312.5 * 1024 * 1024), release.Size);
            Assert.StartsWith("9_bandcamp-email-", release.Guid);
            Assert.DoesNotContain("2000000001", release.Guid);
            Assert.Equal(9, release.IndexerId);
            _status.Verify(s => s.RecordSuccess(9), Times.Once);
        }

        [Fact]
        public async Task PageRead_IsAnonymousRateLimitedAndHappensOncePerClaim()
        {
            _emails = new() { Email(1) };
            Page(1, "Real Artist", "Tough Crowd");

            await _subject.FetchRecent();
            await _subject.FetchRecent();
            await _subject.FetchRecent();

            var request = Assert.Single(_requests);
            Assert.Equal(Link(1), request.Url.FullUri);
            Assert.Null(request.Headers.GetValues("Cookie"));
            Assert.Equal(TimeSpan.FromSeconds(2), request.RateLimit);
            Assert.Equal("bandcamp", request.RateLimitKey);
            Assert.DoesNotContain(_requests, r => r.Url.FullUri.Contains("statdownload") || r.Url.FullUri.Contains("/checkout") ||
                                                  r.Url.FullUri.Contains("/email_download") || r.Url.FullUri.Contains("stream"));
        }

        [Fact]
        public async Task PageReadsPerSync_CapsReads_RestWaitForTheNextSync()
        {
            _settings.PageReadsPerSync = 2;
            _emails = Enumerable.Range(1, 5).Select(n => Email(n, title: "Album " + n, daysAgo: n)).ToList();
            foreach (var n in Enumerable.Range(1, 5)) Page(n, "Artist " + n, "Album " + n);

            var first = await _subject.FetchRecent();
            Assert.Equal(2, _requests.Count);
            Assert.Equal(new[] { "Album 1", "Album 2" }, first.Select(r => r.Album)); // newest first

            // A second sync straight away (a manual one, say) shares the same budget window.
            Assert.Equal(2, (await _subject.FetchRecent()).Count);
            Assert.Equal(2, _requests.Count);

            _now += TimeSpan.FromMinutes(15);
            var second = await _subject.FetchRecent();
            Assert.Equal(4, _requests.Count);
            Assert.Equal(4, second.Count);

            _now += TimeSpan.FromMinutes(15);
            var third = await _subject.FetchRecent();
            Assert.Equal(5, _requests.Count);
            Assert.Equal(5, third.Count);
        }

        [Fact]
        public async Task ChallengePage_PausesAllPageReadsAndEmitsNothing()
        {
            _emails = new() { Email(1), Email(2, title: "Second") };
            _pages[Link(1)] = r => new HttpResponse(r, new HttpHeader(), "<html><title>Client Challenge</title><script src=\"/_fs-ch-1/x.js\"></script></html>", HttpStatusCode.OK);
            Page(2, "Artist", "Second");

            var releases = await _subject.FetchRecent();
            var again = await _subject.FetchRecent();

            Assert.Empty(releases);
            Assert.Empty(again);
            Assert.Single(_requests); // the second email is not read while paused, in this sync or the next
            Assert.True(_cache.PausedUntilUtc > _now.AddMinutes(50));
            Assert.Contains("challenge", Logs, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task TooManyRequests_AlsoPauses()
        {
            _emails = new() { Email(1) };
            _pages[Link(1)] = r => new HttpResponse(r, new HttpHeader(), "slow down", (HttpStatusCode)429);

            Assert.Empty(await _subject.FetchRecent());
            Assert.NotNull(_cache.PausedUntilUtc);
        }

        [Fact]
        public async Task FailedRead_BacksOffThenRetries()
        {
            _settings.PageReadsPerSync = 5;
            var email = Email(1);
            var now = DateTime.UtcNow;
            _pages[Link(1)] = r => new HttpResponse(r, new HttpHeader(), "oops", HttpStatusCode.InternalServerError);

            Assert.Empty(await _subject.BuildReleasesAsync(new[] { email }, now));
            Assert.Single(_requests);

            // Within the back-off window nothing is requested again.
            Assert.Empty(await _subject.BuildReleasesAsync(new[] { email }, now.AddMinutes(10)));
            Assert.Single(_requests);

            // After it, one more try; this time the page works.
            Page(1, "Real Artist", "Tough Crowd");
            var release = Assert.Single(await _subject.BuildReleasesAsync(new[] { email }, now.AddMinutes(31)));
            Assert.Equal(2, _requests.Count);
            Assert.Equal("Real Artist - Tough Crowd [WEB] [FLAC]", release.Title);
        }

        [Fact]
        public void BackOff_DoublesAndCapsAtADay()
        {
            var now = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
            var cache = new BandcampEmailReleaseCache();

            var delays = Enumerable.Range(0, 8).Select(_ => cache.StoreFailure("k", now) - now).ToList();

            Assert.Equal(TimeSpan.FromMinutes(30), delays[0]);
            Assert.Equal(TimeSpan.FromMinutes(60), delays[1]);
            Assert.Equal(TimeSpan.FromMinutes(120), delays[2]);
            Assert.Equal(TimeSpan.FromHours(24), delays[^1]);
            Assert.Equal(TimeSpan.FromHours(24), new BandcampEmailReleaseCache().StoreFailure("u", now, unusablePage: true) - now);
        }

        [Fact]
        public async Task PageWithoutReleaseData_WaitsADay()
        {
            _emails = new() { Email(1) };
            _pages[Link(1)] = r => new HttpResponse(r, new HttpHeader(), "<html>nothing here</html>", HttpStatusCode.OK);

            Assert.Empty(await _subject.FetchRecent());
            Assert.False(_cache.CanAttempt(_emails[0].PaymentKey, _now.AddHours(23)));
            Assert.True(_cache.CanAttempt(_emails[0].PaymentKey, _now.AddHours(25)));
        }

        [Fact]
        public async Task PageUnusableThreeTimes_IsGivenUp()
        {
            _emails = new() { Email(1) };
            _pages[Link(1)] = r => new HttpResponse(r, new HttpHeader(), "<html>nothing here</html>", HttpStatusCode.OK);

            for (var day = 0; day < 6; day++)
            {
                Assert.Empty(await _subject.FetchRecent());
                _now += TimeSpan.FromHours(25);
            }

            Assert.Equal(BandcampEmailReleaseCache.MaxUnusableReads, _requests.Count);
            Assert.True(_cache.IsGivenUp(_emails[0].PaymentKey));
            Assert.Contains("giving up", Logs);
        }

        [Fact]
        public async Task ChallengeServedWith403_StillPausesPageReads()
        {
            _emails = new() { Email(1), Email(2) };
            _pages[Link(1)] = r => new HttpResponse(r, new HttpHeader(), "<html><title>Client Challenge</title><script src=\"/_fs-ch-1/x.js\"></script></html>", HttpStatusCode.Forbidden);
            Page(2, "Artist", "Second");

            Assert.Empty(await _subject.FetchRecent());

            Assert.Single(_requests);
            Assert.True(_cache.PausedUntilUtc > _now.AddMinutes(50));
        }

        [Fact]
        public async Task Plain403_CountsAgainstThatClaimOnly_NotEveryPageRead()
        {
            _settings.PageReadsPerSync = 5;
            _emails = new() { Email(1, daysAgo: 1), Email(2, daysAgo: 2) };
            _pages[Link(1)] = r => new HttpResponse(r, new HttpHeader(), "forbidden", HttpStatusCode.Forbidden);
            Page(2, "Artist", "Second");

            var release = Assert.Single(await _subject.FetchRecent());

            Assert.Equal("Artist - Second [WEB] [FLAC]", release.Title);
            Assert.Null(_cache.PausedUntilUtc);
            Assert.False(_cache.CanAttempt(_emails[0].PaymentKey, _now.AddHours(23)));
            Assert.Contains("answered HTTP 403", Logs);
        }

        [Theory]
        [InlineData(HttpStatusCode.NotFound)]
        [InlineData(HttpStatusCode.Gone)]
        [InlineData(HttpStatusCode.Forbidden)]
        public async Task LinkThatKeepsAnsweringAHardError_IsGivenUp(HttpStatusCode status)
        {
            _emails = new() { Email(1) };
            _pages[Link(1)] = r => new HttpResponse(r, new HttpHeader(), "gone", status);

            // An RSS sync every 10 minutes for 30 days.
            for (var i = 0; i < 24 * 30 * 6; i++)
            {
                await _subject.FetchRecent();
                _now += TimeSpan.FromMinutes(10);
            }

            Assert.True(_cache.IsGivenUp(_emails[0].PaymentKey));
            Assert.Equal(BandcampEmailReleaseCache.MaxUnusableReads, _requests.Count);
            Assert.Null(_cache.PausedUntilUtc);
            Assert.Contains("giving up", Logs);
        }

        [Fact]
        public async Task ServerError_IsStillRetriedWithBackOff_NotGivenUp()
        {
            _emails = new() { Email(1) };
            _pages[Link(1)] = r => new HttpResponse(r, new HttpHeader(), "oops", HttpStatusCode.ServiceUnavailable);

            for (var i = 0; i < 6; i++)
            {
                await _subject.FetchRecent();
                _now += TimeSpan.FromHours(25);
            }

            Assert.False(_cache.IsGivenUp(_emails[0].PaymentKey));
            Assert.Equal(6, _requests.Count);
            Assert.Null(_cache.PausedUntilUtc);
        }

        [Theory]
        [InlineData("99999999999")]
        [InlineData("Fri, 31 Dec 9999 23:59:59 GMT")]
        public async Task FarFutureRetryAfter_PausesAtMostADay(string retryAfter)
        {
            _emails = new() { Email(1) };
            _pages[Link(1)] = r =>
            {
                var headers = new HttpHeader();
                headers.Add("Retry-After", retryAfter);
                return new HttpResponse(r, headers, "slow down", (HttpStatusCode)429);
            };

            Assert.Empty(await _subject.FetchRecent());

            Assert.NotNull(_cache.PausedUntilUtc);
            Assert.True(_cache.PausedUntilUtc <= _now.AddHours(24), $"paused until {_cache.PausedUntilUtc:O}");
            Assert.True(_cache.PausedUntilUtc >= _now.AddHours(23));
        }

        /// <summary>Fails the first sync's read while the second sync sits between its first look and the in-flight guard.</summary>
        private sealed class InterleavingCache : IBandcampEmailReleaseCache
        {
            private readonly BandcampEmailReleaseCache _inner;
            private int _begins;

            public InterleavingCache(BandcampEmailReleaseCache inner) => _inner = inner;

            public Action? OnSecondBegin { get; set; }

            public BandcampEmailRelease? GetResolved(string k) => _inner.GetResolved(k);
            public bool CanAttempt(string k, DateTime now) => _inner.CanAttempt(k, now);
            public bool IsGivenUp(string k) => _inner.IsGivenUp(k);
            public void StoreResolved(string k, BandcampEmailRelease r) => _inner.StoreResolved(k, r);
            public DateTime StoreFailure(string k, DateTime now, bool unusablePage = false) => _inner.StoreFailure(k, now, unusablePage);
            public DateTime? PausedUntilUtc => _inner.PausedUntilUtc;
            public void Pause(DateTime until) => _inner.Pause(until);
            public bool TryTakeRead(DateTime now, int budget) => _inner.TryTakeRead(now, budget);
            public void EndRead(string k) => _inner.EndRead(k);
            public bool FirstReport(string k, string r) => _inner.FirstReport(k, r);

            public bool TryBeginRead(string k)
            {
                if (Interlocked.Increment(ref _begins) == 2)
                {
                    OnSecondBegin?.Invoke();
                }

                return _inner.TryBeginRead(k);
            }
        }

        [Fact]
        public async Task PageThatJustFailed_IsNotReadAgainByAnOverlappingSync()
        {
            _settings.PageReadsPerSync = 5;
            _emails = new() { Email(1) };
            var requests = 0;
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var slow = new Mock<IHttpClient>();
            slow.Setup(h => h.ExecuteAsync(It.IsAny<HttpRequest>())).Returns(async (HttpRequest request) =>
            {
                if (Interlocked.Increment(ref requests) == 1)
                {
                    await gate.Task;
                }

                return new HttpResponse(request, new HttpHeader(), "oops", HttpStatusCode.InternalServerError);
            });
            var logger = _logFactory.GetLogger("bandcamp-email-test");
            var cache = new InterleavingCache(_cache);
            var subject = new BandcampEmailIndexer(slow.Object, new BandcampApiClient(new BandcampHttpClient(slow.Object, logger), logger), _mailbox.Object,
                cache, _sessions.Object, _status.Object, Mock.Of<IConfigService>(), Mock.Of<IParsingService>(), logger)
            {
                Definition = _subject.Definition,
                Clock = () => _now
            };

            await Task.Run(async () =>
            {
                var first = subject.BuildReleasesAsync(_emails, _now);
                cache.OnSecondBegin = () =>
                {
                    // The second sync passed its first look; now the first sync's read fails and ends.
                    gate.SetResult();
                    Assert.True(first.Wait(TimeSpan.FromSeconds(5)));
                };
                var second = subject.BuildReleasesAsync(_emails, _now);
                await Task.WhenAll(first, second);
            });

            Assert.Equal(1, requests);
            Assert.False(_cache.CanAttempt(_emails[0].PaymentKey, _now));
        }

        [Fact]
        public async Task RetryAfter_SetsThePause()
        {
            _emails = new() { Email(1) };
            _pages[Link(1)] = r =>
            {
                var headers = new HttpHeader();
                headers.Add("Retry-After", "7200");
                return new HttpResponse(r, headers, "slow down", (HttpStatusCode)429);
            };

            Assert.Empty(await _subject.FetchRecent());

            Assert.InRange(_cache.PausedUntilUtc!.Value, _now.AddMinutes(119), _now.AddMinutes(121));
        }

        [Fact]
        public async Task AccountSessionRateLimit_HoldsBackPageReads()
        {
            var until = _now.AddMinutes(10);
            _sessions.Setup(s => s.RateLimitedUntilUtc()).Returns(until);
            _emails = new() { Email(1) };
            Page(1, "Real Artist", "Tough Crowd");

            Assert.Empty(await _subject.FetchRecent());
            Assert.Empty(_requests);
            Assert.True(_cache.CanAttempt(_emails[0].PaymentKey, _now)); // not counted against the claim

            _now += TimeSpan.FromMinutes(11);
            Assert.Single(await _subject.FetchRecent());
        }

        [Fact]
        public async Task ConcurrentSyncs_ShareTheBudget_AndNeverReadOnePageTwice()
        {
            _settings.PageReadsPerSync = 3;
            _emails = Enumerable.Range(1, 6).Select(n => Email(n, title: "Album " + n, daysAgo: n)).ToList();
            foreach (var n in Enumerable.Range(1, 6)) Page(n, "Artist " + n, "Album " + n);
            var gate = new TaskCompletionSource();
            var inner = _http.Object;
            var slow = new Mock<IHttpClient>();
            slow.Setup(h => h.ExecuteAsync(It.IsAny<HttpRequest>())).Returns(async (HttpRequest request) =>
            {
                await gate.Task;
                return await inner.ExecuteAsync(request);
            });
            var logger = _logFactory.GetLogger("bandcamp-email-test");
            var subject = new BandcampEmailIndexer(slow.Object, new BandcampApiClient(new BandcampHttpClient(slow.Object, logger), logger), _mailbox.Object,
                _cache, _sessions.Object, _status.Object, Mock.Of<IConfigService>(), Mock.Of<IParsingService>(), logger)
            {
                Definition = _subject.Definition,
                Clock = () => _now
            };

            var first = subject.BuildReleasesAsync(_emails, _now);
            var second = subject.BuildReleasesAsync(_emails, _now);
            gate.SetResult();
            await Task.WhenAll(first, second);

            Assert.Equal(3, _requests.Count);
            Assert.Equal(3, _requests.Select(r => r.Url.FullUri).Distinct().Count());
        }

        [Fact]
        public async Task GigabyteSize_IsParsed()
        {
            _emails = new() { Email(1) };
            Page(1, "Real Artist", "Long Album", ("flac", "1.2GB"), ("mp3-320", "410MB"));

            var release = Assert.Single(await _subject.FetchRecent());

            Assert.Equal((long)(1.2 * 1024 * 1024 * 1024), release.Size);
        }

        [Fact]
        public async Task FormatWithAUrlButNoSize_IsStillOffered()
        {
            _emails = new() { Email(1) };
            Page(1, "Real Artist", "Tough Crowd", ("flac", null), ("mp3-320", "98MB"));

            var release = Assert.Single(await _subject.FetchRecent());

            Assert.Equal(0, release.Size);
        }

        [Fact]
        public async Task SkippedRelease_IsLoggedAtInfoOnce()
        {
            _settings.Format = (int)BandcampEmailFormat.Wav;
            _emails = new() { Email(1) };
            Page(1, "Real Artist", "Tough Crowd");

            await _subject.FetchRecent();
            await _subject.FetchRecent();

            Assert.Single(_logs.Logs, l => l.StartsWith("Info ", StringComparison.Ordinal) && l.Contains("not offering", StringComparison.Ordinal));
            Assert.Single(_logs.Logs, l => l.StartsWith("Debug ", StringComparison.Ordinal) && l.Contains("still not offering", StringComparison.Ordinal));
        }

        /// <summary>
        /// Lidarr's album lookup for one artist with <paramref name="lidarrAlbum"/> and one other album.
        /// <c>FindByTitle</c> follows Lidarr's AlbumRepository: clean titles, falling back to the raw
        /// title when cleaning leaves nothing; the inexact match is Lidarr's own.
        /// </summary>
        private NzbDrone.Core.Music.AlbumService AlbumService(string lidarrAlbum)
        {
            var albums = new System.Collections.Generic.List<NzbDrone.Core.Music.Album>
            {
                new() { Id = 1, Title = lidarrAlbum, CleanTitle = NzbDrone.Core.Parser.Parser.CleanArtistName(lidarrAlbum), ArtistMetadataId = 7 },
                new() { Id = 2, Title = "Another Record", CleanTitle = NzbDrone.Core.Parser.Parser.CleanArtistName("Another Record"), ArtistMetadataId = 7 }
            };
            var repository = new Mock<NzbDrone.Core.Music.IAlbumRepository>();
            repository.Setup(r => r.GetAlbumsByArtistMetadataId(7)).Returns(albums);
            repository.Setup(r => r.FindByTitle(7, It.IsAny<string>())).Returns((int _, string t) =>
            {
                var clean = NzbDrone.Core.Parser.Parser.CleanArtistName(t);
                clean = string.IsNullOrEmpty(clean) ? t : clean;
                return albums.Where(a => a.CleanTitle == clean || a.Title == t).SingleOrDefault()!;
            });
            return new NzbDrone.Core.Music.AlbumService(repository.Object, Mock.Of<NzbDrone.Core.Messaging.Events.IEventAggregator>(),
                Mock.Of<NzbDrone.Core.MediaFiles.IMediaFileService>(), _logFactory.GetLogger("albums"));
        }

        /// <summary>
        /// Stripping brackets against keeping them, through Lidarr's own parser and album matcher
        /// (exact title, then its inexact scoring), for the albums Lidarr would know.
        /// </summary>
        [Theory]
        [InlineData("Blossom (Teenage Fire Remix)", "Blossom (Teenage Fire Remix)", true, false)]
        [InlineData("Live at the Roxy (2019)", "Live at the Roxy (2019)", true, true)]
        [InlineData("Songs [Deluxe Edition]", "Songs", true, true)]
        [InlineData("Songs [Deluxe Edition]", "Songs (Deluxe Edition)", true, false)]
        public void StrippedBrackets_MatchLidarrsAlbumsAtLeastAsWellAsKeptOnes(string bandcampTitle, string lidarrAlbum, bool strippedMatches, bool keptMatches)
        {
            var service = AlbumService(lidarrAlbum);

            bool Matches(string title)
            {
                var parsed = NzbDrone.Core.Parser.Parser.ParseAlbumTitle(title);
                var album = service.FindByTitle(7, parsed.AlbumTitle) ?? service.FindByTitleInexact(7, parsed.AlbumTitle);
                return album?.Id == 1;
            }

            var stripped = BandcampEmailIndexer.ToReleaseInfo(Email(1), new BandcampEmailRelease { Artist = "Real Artist", Title = bandcampTitle }, "flac")!.Title;
            var kept = NzbDrone.Core.Indexers.Bandcamp.BandcampIndexer.BuildReleaseTitle("Real Artist", bandcampTitle, "FLAC");

            Assert.Equal(strippedMatches, Matches(stripped));
            Assert.Equal(keptMatches, Matches(kept));
        }

        [Fact]
        public void TitleOfOnlyBrackets_IsNotOffered_SinceLidarrCannotMatchItInAnyForm()
        {
            // Kept as is, Lidarr's parser reads the album as "(", which matches no album named "( )".
            var kept = NzbDrone.Core.Indexers.Bandcamp.BandcampIndexer.BuildReleaseTitle("Sigur Ros", "( )", "FLAC");
            Assert.Equal("(", NzbDrone.Core.Parser.Parser.ParseAlbumTitle(kept).AlbumTitle);
            Assert.Null(AlbumService("( )").FindByTitle(7, "(") ?? AlbumService("( )").FindByTitleInexact(7, "("));

            var release = BandcampEmailIndexer.TryBuildRelease(Email(1), new BandcampEmailRelease { Artist = "Sigur Ros", Title = "( )" }, "flac", out var reason);

            Assert.Null(release);
            Assert.Contains("only brackets", reason);
        }

        public static TheoryData<BandcampEmailFormat, string> FormatQualities() => new()
        {
            { BandcampEmailFormat.Flac, "FLAC" },
            { BandcampEmailFormat.Mp3V0, "MP3-VBR-V0" },
            { BandcampEmailFormat.Mp3320, "MP3-320" },
            { BandcampEmailFormat.Alac, "ALAC" },
            { BandcampEmailFormat.Wav, "WAV" },
            { BandcampEmailFormat.AiffLossless, "WAV" },
            { BandcampEmailFormat.Vorbis, "OGG Vorbis Q6" },
            { BandcampEmailFormat.AacHi, "AAC-VBR" }
        };

        /// <summary>Every Format choice, through Lidarr's own title and quality parsers.</summary>
        [Theory]
        [MemberData(nameof(FormatQualities))]
        public void EveryFormat_ParsesInLidarrAsTheRightQuality(BandcampEmailFormat format, string quality)
        {
            Assert.Equal(Enum.GetValues<BandcampEmailFormat>().Length, FormatQualities().Count);
            // A 40-minute album as Bandcamp lists it: MP3 320 is constant bitrate, so it dates the others.
            var sizes = new System.Collections.Generic.Dictionary<string, long>
            {
                ["flac"] = 300L << 20, ["mp3-v0"] = 72L << 20, ["mp3-320"] = 92L << 20, ["alac"] = 310L << 20,
                ["wav"] = 404L << 20, ["aiff-lossless"] = 404L << 20, ["vorbis"] = 56L << 20, ["aac-hi"] = 75L << 20
            };
            var key = BandcampEmailIndexerSettings.FormatKeyFor(format);

            var release = BandcampEmailIndexer.ToReleaseInfo(Email(1), new BandcampEmailRelease { Artist = "Real Artist", Title = "Tough Crowd", FormatSizes = sizes }, key);

            var parsed = NzbDrone.Core.Parser.Parser.ParseAlbumTitle(release!.Title);
            Assert.Equal("Real Artist", parsed.ArtistName);
            Assert.Equal("Tough Crowd", parsed.AlbumTitle);
            Assert.Equal(quality, NzbDrone.Core.Parser.QualityParser.ParseQuality(release.Title, null, 0).Quality.Name);
        }

        [Fact]
        public async Task VorbisWithoutSizesToRateIt_IsSkippedWithAReason()
        {
            _settings.Format = (int)BandcampEmailFormat.Vorbis;
            _emails = new() { Email(1) };
            Page(1, "Real Artist", "Tough Crowd", ("vorbis", "56MB"), ("flac", "300MB"));

            Assert.Empty(await _subject.FetchRecent());
            Assert.Contains("Ogg Vorbis quality", Logs);
        }

        [Fact]
        public void SearchIndexerAiffLabel_ParsesAsUncompressedNotMp3()
        {
            var title = NzbDrone.Core.Indexers.Bandcamp.BandcampIndexer.BuildReleaseTitle("Artist", "Album",
                NzbDrone.Core.Indexers.Bandcamp.BandcampIndexer.FormatLabel("aiff-lossless", 400L << 20, 2400));

            Assert.Equal("WAV", NzbDrone.Core.Parser.QualityParser.ParseQuality(title, null, 0).Quality.Name);
        }

        [Fact]
        public async Task BracketsInNames_AreRemovedSoLidarrCanParseTheTitle()
        {
            _emails = new() { Email(1) };
            Page(1, "Colour Me Wednesday", "Blossom (Teenage Fire Remix) [Deluxe]");

            var release = Assert.Single(await _subject.FetchRecent());

            Assert.Equal("Colour Me Wednesday - Blossom Teenage Fire Remix Deluxe [WEB] [FLAC]", release.Title);
        }

        [Fact]
        public async Task FormatSetting_ChangesTitleTagFragmentAndSize()
        {
            _settings.Format = (int)BandcampEmailFormat.Mp3320;
            _emails = new() { Email(1) };
            Page(1, "Real Artist", "Tough Crowd");

            var release = Assert.Single(await _subject.FetchRecent());

            Assert.Equal("Real Artist - Tough Crowd [WEB] [MP3 320]", release.Title);
            Assert.EndsWith("#format=mp3-320", release.DownloadUrl);
            Assert.Equal((long)(98.25 * 1024 * 1024), release.Size);
        }

        [Fact]
        public async Task FormatMissingFromThePage_IsNotOffered()
        {
            _settings.Format = (int)BandcampEmailFormat.Wav;
            _emails = new() { Email(1) };
            Page(1, "Real Artist", "Tough Crowd");

            Assert.Empty(await _subject.FetchRecent());
        }

        [Fact]
        public async Task SameClaimTwice_IsOneRelease()
        {
            _emails = new() { Email(1), Email(1) };
            Page(1, "Real Artist", "Tough Crowd");

            Assert.Single(await _subject.FetchRecent());
            Assert.Single(_requests);
        }

        [Fact]
        public async Task MailboxFailure_MarksTheIndexerFailedAndReturnsNothing()
        {
            _mailbox.Setup(m => m.ReadDownloadEmailsAsync(It.IsAny<BandcampMailboxQuery>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new BandcampMailboxException(BandcampMailboxProblem.Authentication, "The IMAP server rejected the username or password."));

            Assert.Empty(await _subject.FetchRecent());

            _status.Verify(s => s.RecordFailure(9, It.IsAny<TimeSpan>()), Times.Once);
            _status.Verify(s => s.RecordSuccess(It.IsAny<int>()), Times.Never);
            Assert.Empty(_requests);
        }

        [Fact]
        public async Task Query_UsesSettingsAndLookback()
        {
            _settings.Host = "imap.example.test";
            _settings.Port = 143;
            _settings.Security = (int)BandcampImapSecurity.StartTls;
            _settings.Folder = "[Gmail]/All Mail";
            _settings.LookbackDays = 7;
            BandcampMailboxQuery? seen = null;
            _mailbox.Setup(m => m.ReadDownloadEmailsAsync(It.IsAny<BandcampMailboxQuery>(), It.IsAny<CancellationToken>()))
                .Callback((BandcampMailboxQuery q, CancellationToken _) => seen = q)
                .ReturnsAsync(new BandcampMailboxReadResult());

            await _subject.FetchRecent();

            Assert.NotNull(seen);
            Assert.Equal("imap.example.test", seen!.Host);
            Assert.Equal(143, seen.Port);
            Assert.Equal(BandcampImapSecurity.StartTls, seen.Security);
            Assert.Equal("[Gmail]/All Mail", seen.Folder);
            Assert.InRange(seen.SinceUtc, DateTime.UtcNow.AddDays(-7).AddMinutes(-1), DateTime.UtcNow.AddDays(-7).AddMinutes(1));
            Assert.DoesNotContain(Password, seen.ToString());
            Assert.DoesNotContain(Username, seen.ToString());
        }

        [Theory]
        [InlineData(BandcampMailboxProblem.Authentication, "Password")]
        [InlineData(BandcampMailboxProblem.FolderNotFound, "Folder")]
        [InlineData(BandcampMailboxProblem.Connection, "Host")]
        [InlineData(BandcampMailboxProblem.Tls, "Host")]
        [InlineData(BandcampMailboxProblem.Protocol, "")]
        public void Test_PointsAtTheFieldToFix(BandcampMailboxProblem problem, string field)
        {
            _mailbox.Setup(m => m.TestAsync(It.IsAny<BandcampMailboxQuery>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new BandcampMailboxException(problem, "safe message"));

            var result = _subject.Test();

            var failure = Assert.Single(result.Errors);
            Assert.Equal(field, failure.PropertyName);
            Assert.Equal("safe message", failure.ErrorMessage);
        }

        [Fact]
        public void Test_PassesWhenTheMailboxOpens()
        {
            _mailbox.Setup(m => m.TestAsync(It.IsAny<BandcampMailboxQuery>(), It.IsAny<CancellationToken>())).ReturnsAsync(2);

            Assert.True(_subject.Test().IsValid);
            Assert.Empty(_requests); // testing never contacts Bandcamp
        }

        [Fact]
        public async Task Logs_NeverCarryLinksSignaturesCredentialsOrAddresses()
        {
            _settings.PageReadsPerSync = 5;
            _emails = new() { Email(1), Email(2), Email(3), Email(4) };
            Page(1, "Real Artist", "Tough Crowd");
            _pages[Link(2)] = r => new HttpResponse(r, new HttpHeader(), "boom", HttpStatusCode.InternalServerError);
            _pages[Link(3)] = r => new HttpResponse(r, new HttpHeader(), "<html>empty</html>", HttpStatusCode.OK);
            _pages[Link(4)] = r => new HttpResponse(r, new HttpHeader(), "Client Challenge /_fs-ch-", HttpStatusCode.OK);
            await _subject.FetchRecent();
            _mailbox.Setup(m => m.ReadDownloadEmailsAsync(It.IsAny<BandcampMailboxQuery>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new BandcampMailboxException(BandcampMailboxProblem.Authentication, "The IMAP server rejected the username or password."));
            await _subject.FetchRecent();

            var logs = Logs;
            Assert.NotEmpty(_logs.Logs);
            foreach (var secret in new[] { Sig, "payment_id", "1000000001", "2000000001", "2000000002", "download?", Password, Username, "noreply@bandcamp.com", "please click" })
            {
                Assert.DoesNotContain(secret, logs, StringComparison.OrdinalIgnoreCase);
            }
        }

        [Fact]
        public void Settings_DefaultsAreSaneButNeedCredentials()
        {
            var settings = new BandcampEmailIndexerSettings();

            Assert.Equal("imap.gmail.com", settings.Host);
            Assert.Equal(993, settings.Port);
            Assert.Equal((int)BandcampImapSecurity.SslOnConnect, settings.Security);
            Assert.Equal("INBOX", settings.Folder);
            Assert.Equal(30, settings.LookbackDays);
            Assert.Equal((int)BandcampEmailFormat.Flac, settings.Format);
            Assert.Equal(3, settings.PageReadsPerSync);
            var errors = settings.Validate().Errors.Select(e => e.PropertyName).ToList();
            Assert.Equal(new[] { "Username", "Password" }, errors);
        }

        [Theory]
        [InlineData("Host", "")]
        [InlineData("Host", "imaps://imap.gmail.com")]
        [InlineData("Host", "imap.gmail.com:993")]
        [InlineData("Port", 0)]
        [InlineData("Port", 70000)]
        [InlineData("Security", 2)]
        [InlineData("Folder", "")]
        [InlineData("LookbackDays", 0)]
        [InlineData("LookbackDays", 366)]
        [InlineData("Format", 99)]
        [InlineData("PageReadsPerSync", 0)]
        [InlineData("PageReadsPerSync", 11)]
        public void Settings_RejectBadValues(string property, object value)
        {
            var settings = new BandcampEmailIndexerSettings { Username = Username, Password = Password };
            Assert.True(settings.Validate().IsValid);
            typeof(BandcampEmailIndexerSettings).GetProperty(property)!.SetValue(settings, value);

            Assert.Contains(settings.Validate().Errors, e => e.PropertyName == property);
        }

        [Theory]
        [InlineData(BandcampEmailFormat.Flac, "flac")]
        [InlineData(BandcampEmailFormat.Mp3V0, "mp3-v0")]
        [InlineData(BandcampEmailFormat.Mp3320, "mp3-320")]
        [InlineData(BandcampEmailFormat.Alac, "alac")]
        [InlineData(BandcampEmailFormat.Wav, "wav")]
        [InlineData(BandcampEmailFormat.AiffLossless, "aiff-lossless")]
        [InlineData(BandcampEmailFormat.Vorbis, "vorbis")]
        [InlineData(BandcampEmailFormat.AacHi, "aac-hi")]
        public void FormatChoice_MapsToBandcampsFormatKey(BandcampEmailFormat format, string key)
        {
            Assert.Equal(key, BandcampEmailIndexerSettings.FormatKeyFor(format));
        }

        [Fact]
        public void PasswordAndUsername_AreMaskedFields()
        {
            foreach (var name in new[] { "Username", "Password" })
            {
                var attribute = typeof(BandcampEmailIndexerSettings).GetProperty(name)!
                    .GetCustomAttributes(typeof(NzbDrone.Core.Annotations.FieldDefinitionAttribute), false)
                    .Cast<NzbDrone.Core.Annotations.FieldDefinitionAttribute>().Single();
                Assert.Equal(NzbDrone.Core.Annotations.PrivacyLevel.Password, attribute.Privacy);
            }
        }

        [Fact]
        public void Indexer_IsRssOnlyOnTheBandcampProtocol()
        {
            Assert.True(_subject.SupportsRss);
            Assert.False(_subject.SupportsSearch);
            Assert.Equal(nameof(BandcampDownloadProtocol), _subject.Protocol);
        }
    }
}
