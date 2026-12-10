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
                _status.Object, Mock.Of<IConfigService>(), Mock.Of<IParsingService>(), logger);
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
            var blob = $@"{{""digital_items"":[{{""item_id"":30000000{n:00},""type"":""a"",""title"":""{title}"",""artist"":""{artist}"",
                ""downloads"":{{
                    ""flac"":{{""url"":""https://popplers5.bandcamp.com/download/album?enc=flac&id=1&sig={Sig}"",""size_mb"":""{flacMb}MB""}},
                    ""mp3-320"":{{""url"":""https://popplers5.bandcamp.com/download/album?enc=mp3-320&id=1&sig={Sig}"",""size_mb"":""{mp3Mb}MB""}}
                }}}}]}}";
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

            var second = await _subject.FetchRecent();
            Assert.Equal(4, _requests.Count);
            Assert.Equal(4, second.Count);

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
            Assert.True(_cache.PausedUntilUtc > DateTime.UtcNow.AddMinutes(50));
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
            Assert.False(_cache.CanAttempt(_emails[0].PaymentKey, DateTime.UtcNow.AddHours(23)));
            Assert.True(_cache.CanAttempt(_emails[0].PaymentKey, DateTime.UtcNow.AddHours(25)));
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
