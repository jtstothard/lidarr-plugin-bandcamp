using System;
using System.Linq;
using System.Threading.Tasks;
using NLog;
using NzbDrone.Core.Indexers.BandcampEmail;
using Xunit;

namespace Lidarr.Plugin.Bandcamp.Test.Indexers.BandcampEmail
{
    /// <summary>
    /// The real MailKit reader against a scripted loopback IMAP server: what it reads, and proof that
    /// it never changes the mailbox (EXAMINE, BODY.PEEK, no STORE/COPY/MOVE/EXPUNGE/CLOSE).
    /// </summary>
    public sealed class BandcampImapMailboxReaderFixture : IDisposable
    {
        private static readonly string[] MutatingCommands =
        {
            "SELECT", "STORE", "UID STORE", "COPY", "UID COPY", "MOVE", "UID MOVE", "EXPUNGE", "UID EXPUNGE",
            "CLOSE", "UNSELECT", "APPEND", "DELETE", "RENAME", "CREATE", "SUBSCRIBE", "UNSUBSCRIBE"
        };

        private static readonly DateTime Now = DateTime.UtcNow;

        private readonly FakeImapServer _server = new();
        private readonly BandcampImapMailboxReader _reader;

        public BandcampImapMailboxReaderFixture()
        {
            _reader = new BandcampImapMailboxReader(LogManager.GetCurrentClassLogger())
            {
                CertificateValidationOverride = _server.ValidateCertificate,
                Timeout = TimeSpan.FromSeconds(10)
            };
        }

        public void Dispose() => _server.Dispose();

        private static string Link(int n) =>
            $"http://bandcamp.com/download?from=email&id=100000000{n}&payment_id=200000000{n}&sig=0123456789abcdef0123456789abcde{n}&type=album";

        private BandcampMailboxQuery Query(int lookbackDays = 30, string folder = "INBOX", string password = FakeImapServer.Pass,
            BandcampImapSecurity security = BandcampImapSecurity.SslOnConnect) => new()
        {
            Host = "localhost",
            Port = _server.Port,
            Security = security,
            Username = FakeImapServer.User,
            Password = password,
            Folder = folder,
            SinceUtc = Now.AddDays(-lookbackDays),
            MaxMessages = 100
        };

        private void SeedInbox()
        {
            _server.Inbox.Add(FakeImapMessage.BandcampDownload(11, Now.AddDays(-3), "Older Artist", "Older Album", Link(1)));
            _server.Inbox.Add(FakeImapMessage.BandcampDownload(12, Now.AddDays(-1), "Big Label", "Label Album", Link(2)));
            // Matches the server search (subject and "bandcamp.com" in From) but not the sender check.
            _server.Inbox.Add(FakeImapMessage.BandcampDownload(13, Now.AddDays(-1), "Imposter", "Fake", Link(3), fromAddress: "noreply@evilbandcamp.com"));
            // Bandcamp, but not a download email.
            _server.Inbox.Add(FakeImapMessage.BandcampDownload(14, Now.AddDays(-1), "Bandcamp", "News", Link(4), subject: "New releases this week"));
            // Outside the look-back window.
            _server.Inbox.Add(FakeImapMessage.BandcampDownload(15, Now.AddDays(-90), "Ancient Artist", "Ancient Album", Link(5)));
        }

        [Fact]
        public async Task Read_ReturnsOnlyBandcampDownloadEmailsInTheLookbackWindow_NewestFirst()
        {
            SeedInbox();

            var result = await _reader.ReadDownloadEmailsAsync(Query());

            Assert.Equal(new[] { "Label Album", "Older Album" }, result.Emails.Select(e => e.EmailTitle));
            Assert.Equal(new[] { "Big Label", "Older Artist" }, result.Emails.Select(e => e.SenderName));
            Assert.All(result.Emails, e => Assert.StartsWith("https://bandcamp.com/download?from=email&", e.Link));
            // The server-side search already left out the 90-day-old and non-download messages.
            Assert.Equal(3, result.Matched);
        }

        [Fact]
        public async Task Read_IsReadOnly_ExamineAndPeekOnly_NoFlagsSet()
        {
            SeedInbox();

            await _reader.ReadDownloadEmailsAsync(Query());

            var names = _server.CommandNames;
            Assert.Contains("EXAMINE", names);
            Assert.Contains("UID SEARCH", names);
            Assert.Contains("UID FETCH", names);
            Assert.Equal("LOGOUT", names[^1]);
            foreach (var mutating in MutatingCommands)
            {
                Assert.DoesNotContain(mutating, names);
            }

            var fetches = _server.Commands.Where(c => c.Contains(" FETCH ", StringComparison.OrdinalIgnoreCase)).ToList();
            Assert.NotEmpty(fetches);
            Assert.All(fetches, f =>
            {
                Assert.Contains("BODY.PEEK[", f, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("BODY[", f, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("RFC822 ", f + " ", StringComparison.OrdinalIgnoreCase);
            });
            Assert.All(_server.Inbox, m => Assert.Empty(m.Flags));
        }

        [Fact]
        public async Task Read_FetchesEachBodyOnce_ThenUsesTheParsedCache()
        {
            SeedInbox();

            var first = await _reader.ReadDownloadEmailsAsync(Query());
            var fetchesAfterFirst = _server.CommandNames.Count(n => n == "UID FETCH");
            var second = await _reader.ReadDownloadEmailsAsync(Query());

            Assert.Equal(3, first.Fetched);
            Assert.Equal(0, second.Fetched);
            Assert.Equal(fetchesAfterFirst, _server.CommandNames.Count(n => n == "UID FETCH"));
            Assert.Equal(first.Emails.Select(e => e.PaymentKey), second.Emails.Select(e => e.PaymentKey));
        }

        [Fact]
        public async Task Read_NewUidValidity_RereadsTheMailbox()
        {
            SeedInbox();
            await _reader.ReadDownloadEmailsAsync(Query());

            _server.UidValidity = 8;
            var after = await _reader.ReadDownloadEmailsAsync(Query());

            Assert.Equal(3, after.Fetched);
        }

        [Fact]
        public async Task Read_ShortLookback_LeavesOutOlderEmails()
        {
            SeedInbox();

            var result = await _reader.ReadDownloadEmailsAsync(Query(lookbackDays: 2));

            Assert.Equal(new[] { "Label Album" }, result.Emails.Select(e => e.EmailTitle));
        }

        [Fact]
        public async Task Read_NamedFolder_IsExaminedReadOnly()
        {
            _server.Folders["[Gmail]/All Mail"] = new() { FakeImapMessage.BandcampDownload(21, Now.AddDays(-1), "Archived Artist", "Archived Album", Link(6)) };

            var result = await _reader.ReadDownloadEmailsAsync(Query(folder: "[Gmail]/All Mail"));

            Assert.Equal("Archived Album", Assert.Single(result.Emails).EmailTitle);
            Assert.Contains(_server.Commands, c => c.Contains("EXAMINE", StringComparison.Ordinal) && c.Contains("[Gmail]/All Mail", StringComparison.Ordinal));
            Assert.DoesNotContain("SELECT", _server.CommandNames);
        }

        [Fact]
        public async Task StartTls_UpgradesBeforeLogin()
        {
            using var server = new FakeImapServer(startTls: true);
            server.Inbox.Add(FakeImapMessage.BandcampDownload(31, Now.AddDays(-1), "Artist", "Album", Link(7)));
            var reader = new BandcampImapMailboxReader(LogManager.GetCurrentClassLogger()) { CertificateValidationOverride = server.ValidateCertificate };

            var result = await reader.ReadDownloadEmailsAsync(new BandcampMailboxQuery
            {
                Host = "localhost", Port = server.Port, Security = BandcampImapSecurity.StartTls,
                Username = FakeImapServer.User, Password = FakeImapServer.Pass, Folder = "INBOX", SinceUtc = Now.AddDays(-30)
            });

            Assert.Single(result.Emails);
            var names = server.CommandNames.ToList();
            Assert.True(names.IndexOf("STARTTLS") >= 0 && names.IndexOf("STARTTLS") < names.IndexOf("LOGIN"));
        }

        [Fact]
        public async Task Test_LogsInAndExaminesWithoutFetchingBodies()
        {
            SeedInbox();

            var matches = await _reader.TestAsync(Query());

            Assert.Equal(3, matches);
            Assert.Contains("EXAMINE", _server.CommandNames);
            Assert.DoesNotContain("UID FETCH", _server.CommandNames);
            Assert.DoesNotContain("FETCH", _server.CommandNames);
        }

        [Fact]
        public async Task WrongPassword_IsAnAuthenticationProblem_WithoutEchoingCredentials()
        {
            var error = await Assert.ThrowsAsync<BandcampMailboxException>(() => _reader.TestAsync(Query(password: "wrong-password-value")));

            Assert.Equal(BandcampMailboxProblem.Authentication, error.Problem);
            Assert.Null(error.InnerException);
            Assert.DoesNotContain("wrong-password-value", error.ToString());
            Assert.DoesNotContain(FakeImapServer.User, error.ToString());
            Assert.DoesNotContain("AUTHENTICATIONFAILED", error.ToString()); // server text is not passed through
        }

        [Fact]
        public async Task MissingFolder_IsAFolderProblem()
        {
            var error = await Assert.ThrowsAsync<BandcampMailboxException>(() => _reader.TestAsync(Query(folder: "Nope")));

            Assert.Equal(BandcampMailboxProblem.FolderNotFound, error.Problem);
            Assert.Contains("'Nope'", error.Message);
        }

        [Fact]
        public async Task UntrustedCertificate_IsRefused()
        {
            var strict = new BandcampImapMailboxReader(LogManager.GetCurrentClassLogger()) { Timeout = TimeSpan.FromSeconds(10) };

            var error = await Assert.ThrowsAsync<BandcampMailboxException>(() => strict.TestAsync(Query()));

            Assert.Equal(BandcampMailboxProblem.Tls, error.Problem);
            Assert.DoesNotContain("LOGIN", _server.CommandNames);
        }

        [Fact]
        public async Task ClosedPort_IsAConnectionProblem()
        {
            var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();

            var error = await Assert.ThrowsAsync<BandcampMailboxException>(() => _reader.TestAsync(new BandcampMailboxQuery
            {
                Host = "localhost", Port = port, Username = "u", Password = "p", Folder = "INBOX", SinceUtc = Now
            }));

            Assert.Equal(BandcampMailboxProblem.Connection, error.Problem);
        }
    }
}
