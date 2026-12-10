using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;
using MimeKit;
using NLog;

namespace NzbDrone.Core.Indexers.BandcampEmail
{
    /// <summary>
    /// MailKit IMAP reader for Bandcamp download emails. MailKit, MimeKit and BouncyCastle are merged
    /// into the plugin DLL and internalized (see ILRepack.targets), so none of their types appear in
    /// this class's public surface.
    ///
    /// Read-only by construction: the folder is opened with <see cref="FolderAccess.ReadOnly"/> (IMAP
    /// <c>EXAMINE</c>), messages are fetched with MailKit's <c>BODY.PEEK[]</c>, the folder is never
    /// closed (CLOSE can expunge) and no flag, copy, move, delete or expunge call exists here. The
    /// session ends with LOGOUT.
    /// </summary>
    public class BandcampImapMailboxReader : IBandcampMailboxReader
    {
        private const int MaxCachedMessages = 5000;

        private readonly Logger _logger;

        // Parsed results by mailbox, UIDVALIDITY and UID, so each message body is fetched once per
        // process. A null value remembers a message that is not a usable download email.
        private readonly ConcurrentDictionary<string, BandcampDownloadEmail?> _parsed = new();

        public BandcampImapMailboxReader(Logger logger)
        {
            _logger = logger;
        }

        /// <summary>Test seam for a loopback server's self-signed certificate. Never set by the host.</summary>
        internal RemoteCertificateValidationCallback? CertificateValidationOverride { get; set; }

        internal TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(60);

        public async Task<BandcampMailboxReadResult> ReadDownloadEmailsAsync(BandcampMailboxQuery query, CancellationToken cancellationToken = default)
        {
            return await RunAsync(query, async (client, folder) =>
            {
                var uids = await SearchAsync(folder, query, cancellationToken).ConfigureAwait(false);
                var mailboxKey = MailboxKey(query, folder.UidValidity);
                var emails = new List<BandcampDownloadEmail>();
                var fetched = 0;

                foreach (var uid in uids.OrderByDescending(u => u.Id).Take(Math.Max(1, query.MaxMessages)))
                {
                    var key = mailboxKey + "|" + uid.Id;
                    if (!_parsed.TryGetValue(key, out var email))
                    {
                        // MailKit fetches with BODY.PEEK[], which never sets \Seen (and EXAMINE forbids it anyway).
                        var message = await folder.GetMessageAsync(uid, cancellationToken).ConfigureAwait(false);
                        fetched++;
                        email = BandcampDownloadEmail.TryParse(ToMailboxMessage(message));
                        if (_parsed.Count >= MaxCachedMessages)
                        {
                            _parsed.Clear();
                        }

                        _parsed[key] = email;
                    }

                    if (email != null && email.ReceivedUtc >= query.SinceUtc)
                    {
                        emails.Add(email);
                    }
                }

                _logger.Debug("Bandcamp email: {0} matching message(s) in the look-back window, {1} body fetch(es), {2} download email(s)",
                    uids.Count, fetched, emails.Count);

                return new BandcampMailboxReadResult
                {
                    Emails = emails.OrderByDescending(e => e.ReceivedUtc).ToList(),
                    Matched = uids.Count,
                    Fetched = fetched
                };
            }, cancellationToken).ConfigureAwait(false);
        }

        public async Task<int> TestAsync(BandcampMailboxQuery query, CancellationToken cancellationToken = default)
        {
            return await RunAsync(query, async (client, folder) =>
            {
                var uids = await SearchAsync(folder, query, cancellationToken).ConfigureAwait(false);
                return uids.Count;
            }, cancellationToken).ConfigureAwait(false);
        }

        internal static BandcampMailboxMessage ToMailboxMessage(MimeMessage message)
        {
            var from = message.From.Mailboxes.FirstOrDefault();
            var date = message.Date == DateTimeOffset.MinValue ? DateTime.UtcNow : message.Date.UtcDateTime;
            return new BandcampMailboxMessage
            {
                FromAddress = from?.Address,
                FromName = from?.Name,
                Subject = message.Subject,
                DateUtc = DateTime.SpecifyKind(date, DateTimeKind.Utc),
                TextBody = message.TextBody,
                HtmlBody = message.HtmlBody
            };
        }

        private static async Task<IList<UniqueId>> SearchAsync(IMailFolder folder, BandcampMailboxQuery query, CancellationToken cancellationToken)
        {
            // Server-side prefilter only; every message is checked again by BandcampDownloadEmail.
            var search = SearchQuery.DeliveredAfter(query.SinceUtc.Date.AddDays(-1))
                .And(SearchQuery.FromContains("bandcamp.com"))
                .And(SearchQuery.SubjectContains(BandcampDownloadEmail.SubjectPrefix));
            return await folder.SearchAsync(search, cancellationToken).ConfigureAwait(false);
        }

        private async Task<T> RunAsync<T>(BandcampMailboxQuery query, Func<ImapClient, IMailFolder, Task<T>> action, CancellationToken cancellationToken)
        {
            using var client = new ImapClient
            {
                Timeout = (int)Timeout.TotalMilliseconds,
                CheckCertificateRevocation = true
            };

            if (CertificateValidationOverride != null)
            {
                client.ServerCertificateValidationCallback = CertificateValidationOverride;
            }

            try
            {
                var options = query.Security == BandcampImapSecurity.StartTls
                    ? SecureSocketOptions.StartTls
                    : SecureSocketOptions.SslOnConnect;
                await client.ConnectAsync(query.Host.Trim(), query.Port, options, cancellationToken).ConfigureAwait(false);

                // Password login only; token mechanisms would send the password as a token.
                client.AuthenticationMechanisms.Remove("XOAUTH2");
                client.AuthenticationMechanisms.Remove("OAUTHBEARER");
                await client.AuthenticateAsync(query.Username, query.Password, cancellationToken).ConfigureAwait(false);

                var folder = string.Equals(query.Folder.Trim(), "INBOX", StringComparison.OrdinalIgnoreCase)
                    ? client.Inbox
                    : await client.GetFolderAsync(query.Folder.Trim(), cancellationToken).ConfigureAwait(false);

                // EXAMINE: the server itself refuses any change to the mailbox for this session.
                await folder.OpenAsync(FolderAccess.ReadOnly, cancellationToken).ConfigureAwait(false);

                var result = await action(client, folder).ConfigureAwait(false);

                // LOGOUT without CLOSE: CLOSE would expunge on a read-write mailbox.
                await client.DisconnectAsync(true, cancellationToken).ConfigureAwait(false);
                return result;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (BandcampMailboxException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // MailKit messages can quote server responses; only a fixed description leaves here.
                throw Translate(ex, query);
            }
        }

        private static BandcampMailboxException Translate(Exception ex, BandcampMailboxQuery query)
        {
            return ex switch
            {
                AuthenticationException => new BandcampMailboxException(BandcampMailboxProblem.Authentication,
                    "The IMAP server rejected the username or password. Gmail and most big providers need an app password, not your normal password."),
                FolderNotFoundException => new BandcampMailboxException(BandcampMailboxProblem.FolderNotFound,
                    $"The IMAP folder '{query.Folder}' does not exist. Folder names are case-sensitive on some servers (Gmail: [Gmail]/All Mail)."),
                SslHandshakeException => new BandcampMailboxException(BandcampMailboxProblem.Tls,
                    "The encrypted connection to the IMAP server failed (TLS handshake or certificate check). Check the server name, port and encryption setting."),
                SocketException or ServiceNotConnectedException => new BandcampMailboxException(BandcampMailboxProblem.Connection,
                    $"Could not connect to the IMAP server {query.Host}:{query.Port}."),
                OperationCanceledException or TimeoutException => new BandcampMailboxException(BandcampMailboxProblem.Connection,
                    $"The IMAP server {query.Host}:{query.Port} did not answer in time."),
                IOException => new BandcampMailboxException(BandcampMailboxProblem.Connection,
                    $"The connection to the IMAP server {query.Host}:{query.Port} failed."),
                _ => new BandcampMailboxException(BandcampMailboxProblem.Protocol,
                    "The IMAP server gave an unexpected response (" + ex.GetType().Name + ").")
            };
        }

        private static string MailboxKey(BandcampMailboxQuery query, uint uidValidity)
        {
            var identity = SHA256.HashData(Encoding.UTF8.GetBytes(
                query.Host.Trim().ToLowerInvariant() + "\0" + query.Port + "\0" + query.Username + "\0" + query.Folder.Trim()));
            return Convert.ToHexString(identity, 0, 12) + "|" + uidValidity;
        }
    }
}
