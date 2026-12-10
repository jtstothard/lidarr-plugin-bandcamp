using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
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
    /// <c>EXAMINE</c>), everything is fetched with <c>BODY.PEEK</c>, the folder is never closed (CLOSE
    /// can expunge) and no flag, copy, move, delete or expunge call exists here. The session ends with
    /// LOGOUT. Flags (for "only starred emails") are only ever searched on, never set.
    ///
    /// Only what is needed is fetched: first the size and the From, Subject and Date headers of new
    /// matches; then the full message only for one that passes the strict sender and subject checks
    /// and is under <see cref="MaxMessageBytes"/>. Each message is parsed on its own, so one bad
    /// message is remembered as unusable and never breaks a sync.
    /// </summary>
    public class BandcampImapMailboxReader : IBandcampMailboxReader
    {
        /// <summary>Messages bigger than this are skipped without fetching the body. Real download emails are tens of KB.</summary>
        internal const uint MaxMessageBytes = 1024 * 1024;

        private const int MaxCachedMessages = 5000;
        private const string GmailAllMail = "[Gmail]/All Mail";

        private readonly Logger _logger;

        // Parsed results by mailbox, UIDVALIDITY and UID, so each message is fetched once per process.
        // A null value remembers a message that is not a usable download email.
        private readonly ConcurrentDictionary<string, BandcampDownloadEmail?> _parsed = new();

        public BandcampImapMailboxReader(Logger logger)
        {
            _logger = logger;
        }

        /// <summary>Test seam for a loopback server's self-signed certificate. Never set by the host.</summary>
        internal RemoteCertificateValidationCallback? CertificateValidationOverride { get; set; }

        /// <summary>Per-operation timeout handed to MailKit.</summary>
        internal TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(60);

        /// <summary>Test seam for the message parser.</summary>
        internal Func<BandcampMailboxMessage, BandcampDownloadEmail?> Parse { get; set; } = BandcampDownloadEmail.TryParse;

        /// <summary>Upper bound for one whole session (connect, login, search, fetches, logout).</summary>
        internal TimeSpan SessionTimeout { get; set; } = TimeSpan.FromMinutes(5);

        public async Task<BandcampMailboxReadResult> ReadDownloadEmailsAsync(BandcampMailboxQuery query, CancellationToken cancellationToken = default)
        {
            return await RunAsync(query, async (client, folder, token) =>
            {
                var uids = await SearchAsync(folder, query, token).ConfigureAwait(false);
                var mailboxKey = MailboxKey(query, folder.UidValidity);
                var newest = uids.OrderByDescending(u => u.Id).Take(Math.Max(1, query.MaxMessages)).ToList();
                if (query.OnlyFlagged && newest.Count > 0)
                {
                    // The FLAGGED search is not trusted alone: read the flags (FETCH FLAGS, read-only) and keep
                    // only starred messages. Not cached, so starring or unstarring takes effect on the next sync.
                    var flags = await folder.FetchAsync(newest, MessageSummaryItems.UniqueId | MessageSummaryItems.Flags, token).ConfigureAwait(false);
                    var starred = flags.Where(f => f.Flags is { } set && set.HasFlag(MessageFlags.Flagged)).Select(f => f.UniqueId.Id).ToHashSet();
                    newest = newest.Where(u => starred.Contains(u.Id)).ToList();
                }

                var unknown = newest.Where(u => !_parsed.ContainsKey(mailboxKey + "|" + u.Id)).ToList();
                var fetched = 0;
                var skipped = 0;
                var unparseable = 0;

                if (unknown.Count > 0)
                {
                    // Size and three headers only (BODY.PEEK[HEADER.FIELDS (FROM SUBJECT DATE)]).
                    var request = new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.Size)
                    {
                        Headers = new HeaderSet(new[] { HeaderId.From, HeaderId.Subject, HeaderId.Date })
                    };
                    var summaries = await folder.FetchAsync(unknown, request, token).ConfigureAwait(false);

                    foreach (var summary in summaries.OrderByDescending(m => m.UniqueId.Id))
                    {
                        var key = mailboxKey + "|" + summary.UniqueId.Id;
                        if (!Worth(summary))
                        {
                            skipped++;
                            Remember(key, null);
                            continue;
                        }

                        BandcampDownloadEmail? email;
                        try
                        {
                            var message = await folder.GetMessageAsync(summary.UniqueId, token).ConfigureAwait(false);
                            fetched++;
                            email = Parse(ToMailboxMessage(message));
                        }
                        catch (Exception ex) when (IsContentError(ex))
                        {
                            // A malformed or hostile message: remember it as unusable for this UID and go on.
                            unparseable++;
                            email = null;
                        }

                        Remember(key, email);
                    }
                }

                var emails = new List<BandcampDownloadEmail>();
                foreach (var uid in newest)
                {
                    if (_parsed.TryGetValue(mailboxKey + "|" + uid.Id, out var email) && email != null && email.ReceivedUtc >= query.SinceUtc)
                    {
                        emails.Add(email);
                    }
                }

                _logger.Debug("Bandcamp email: {0} matching message(s) in the look-back window, {1} body fetch(es), {2} skipped by headers or size, {3} unparseable, {4} download email(s)",
                    uids.Count, fetched, skipped, unparseable, emails.Count);
                if (unparseable > 0)
                {
                    _logger.Info("Bandcamp email: {0} message(s) could not be parsed and are ignored from now on", unparseable);
                }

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
            return await RunAsync(query, async (client, folder, token) =>
            {
                var uids = await SearchAsync(folder, query, token).ConfigureAwait(false);
                return uids.Count;
            }, cancellationToken).ConfigureAwait(false);
        }

        internal static BandcampMailboxMessage ToMailboxMessage(MimeMessage message)
        {
            var (address, name) = StrictSender(message.Headers);
            var date = message.Date == DateTimeOffset.MinValue ? DateTime.UtcNow : message.Date.UtcDateTime;
            return new BandcampMailboxMessage
            {
                FromAddress = address,
                FromName = name,
                Subject = message.Subject,
                DateUtc = DateTime.SpecifyKind(date, DateTimeKind.Utc),
                TextBody = message.TextBody,
                HtmlBody = message.HtmlBody
            };
        }

        /// <summary>Parses raw message bytes with the plugin's own (merged) MimeKit. For tests, which can't pass MimeKit types across.</summary>
        internal static BandcampMailboxMessage ToMailboxMessage(byte[] raw)
        {
            using var stream = new MemoryStream(raw, writable: false);
            return ToMailboxMessage(MimeMessage.Load(stream));
        }

        private static (string? Address, string? Name) StrictSender(HeaderList? headers) =>
            headers == null
                ? (null, null)
                : StrictSender(headers.Where(h => h.Id == HeaderId.From).Select(RawValue).ToList());

        /// <summary>
        /// A header's value as it was sent: unfolded but not RFC 2047 decoded. <see cref="Header.Value"/>
        /// decodes encoded-words, which would turn <c>=?utf-8?q?Bandcamp_=3Cnoreply=40bandcamp.com=3E?=</c>
        /// (a display name with no address at all) into <c>Bandcamp &lt;noreply@bandcamp.com&gt;</c>.
        /// </summary>
        private static string RawValue(Header header)
        {
            var text = Encoding.UTF8.GetString(header.RawValue);
            return text.Replace("\r\n", string.Empty).Replace("\n", string.Empty).Trim();
        }

        /// <summary>
        /// The one sender of a message, or nulls, from the raw (undecoded) values of its From headers.
        /// Exactly one From header holding exactly one mailbox (no group, no source route), whose raw
        /// address text is a plain addr-spec with exactly one <c>@</c> and matches what MimeKit parsed.
        /// An address that only appears once encoded-words are decoded does not count. Anything looser is
        /// treated as not from Bandcamp.
        /// </summary>
        internal static (string? Address, string? Name) StrictSender(IReadOnlyList<string> fromValues)
        {
            if (fromValues.Count != 1)
            {
                return (null, null);
            }

            var value = fromValues[0];
            if (string.IsNullOrWhiteSpace(value) ||
                !InternetAddressList.TryParse(value, out var list) ||
                list.Count != 1 || list[0] is not MailboxAddress mailbox || mailbox.Route.Count > 0)
            {
                return (null, null);
            }

            var raw = RawAddress(value);
            if (raw == null || raw.Count(c => c == '@') != 1 || raw.Contains("=?", StringComparison.Ordinal) ||
                !string.Equals(raw, mailbox.Address, StringComparison.OrdinalIgnoreCase))
            {
                return (null, null);
            }

            return (raw, mailbox.Name);
        }

        private static string? RawAddress(string value)
        {
            var open = value.LastIndexOf('<');
            if (open < 0)
            {
                return value.Trim();
            }

            var close = value.IndexOf('>', open);
            return close < 0 || value[(close + 1)..].Trim().Length > 0 ? null : value[(open + 1)..close].Trim();
        }

        private static bool Worth(IMessageSummary summary)
        {
            if (summary.Size is not { } size || size > MaxMessageBytes)
            {
                return false;
            }

            var (address, _) = StrictSender(summary.Headers);
            return BandcampDownloadEmail.IsCandidate(address, summary.Headers?[HeaderId.Subject]);
        }

        private static bool IsContentError(Exception ex) =>
            ex is RegexMatchTimeoutException or ParseException or FormatException or ArgumentException or DecoderFallbackException;

        private void Remember(string key, BandcampDownloadEmail? email)
        {
            if (_parsed.Count >= MaxCachedMessages)
            {
                _parsed.Clear();
            }

            _parsed[key] = email;
        }

        private static async Task<IList<UniqueId>> SearchAsync(IMailFolder folder, BandcampMailboxQuery query, CancellationToken cancellationToken)
        {
            // Server-side prefilter only; every message is checked again before and after its body is fetched.
            var search = SearchQuery.DeliveredAfter(query.SinceUtc.Date.AddDays(-1))
                .And(SearchQuery.FromContains("bandcamp.com"))
                .And(SearchQuery.SubjectContains(BandcampDownloadEmail.SubjectPrefix));
            if (query.OnlyFlagged)
            {
                // IMAP FLAGGED: what Gmail shows as starred. Searched on only; never set.
                search = search.And(SearchQuery.Flagged);
            }

            return await folder.SearchAsync(search, cancellationToken).ConfigureAwait(false);
        }

        private async Task<T> RunAsync<T>(BandcampMailboxQuery query, Func<ImapClient, IMailFolder, CancellationToken, Task<T>> action, CancellationToken cancellationToken)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(SessionTimeout);
            var token = deadline.Token;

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
                await client.ConnectAsync(query.Host.Trim(), query.Port, options, token).ConfigureAwait(false);

                // Password login only; token mechanisms would send the password as a token.
                client.AuthenticationMechanisms.Remove("XOAUTH2");
                client.AuthenticationMechanisms.Remove("OAUTHBEARER");
                await client.AuthenticateAsync(query.Username, query.Password, token).ConfigureAwait(false);

                var folder = await OpenFolderAsync(client, query.Folder.Trim(), token).ConfigureAwait(false);

                // EXAMINE: the server itself refuses any change to the mailbox for this session.
                await folder.OpenAsync(FolderAccess.ReadOnly, token).ConfigureAwait(false);

                var result = await action(client, folder, token).ConfigureAwait(false);

                // LOGOUT without CLOSE: CLOSE would expunge on a read-write mailbox.
                await client.DisconnectAsync(true, token).ConfigureAwait(false);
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

        private async Task<IMailFolder> OpenFolderAsync(ImapClient client, string name, CancellationToken token)
        {
            if (string.Equals(name, "INBOX", StringComparison.OrdinalIgnoreCase))
            {
                return client.Inbox;
            }

            try
            {
                return await client.GetFolderAsync(name, token).ConfigureAwait(false);
            }
            catch (FolderNotFoundException) when (string.Equals(name, GmailAllMail, StringComparison.OrdinalIgnoreCase))
            {
                // Localized Gmail calls it "[Google Mail]/All Mail" (or a translation): use the \All special-use folder.
                IMailFolder? all = null;
                try
                {
                    all = client.GetFolder(SpecialFolder.All);
                }
                catch (NotSupportedException)
                {
                }

                if (all == null)
                {
                    throw;
                }

                _logger.Debug("Bandcamp email: '{0}' does not exist here; using the server's All Mail folder", GmailAllMail);
                return all;
            }
        }

        private static BandcampMailboxException Translate(Exception ex, BandcampMailboxQuery query)
        {
            var timedOut = new BandcampMailboxException(BandcampMailboxProblem.Connection,
                $"The IMAP server {query.Host}:{query.Port} did not answer in time.");

            return ex switch
            {
                AuthenticationException => new BandcampMailboxException(BandcampMailboxProblem.Authentication,
                    "The IMAP server rejected the username or password. Gmail and most big providers need an app password, not your normal password."),
                FolderNotFoundException => new BandcampMailboxException(BandcampMailboxProblem.FolderNotFound,
                    $"The IMAP folder '{query.Folder}' does not exist. Folder names are case-sensitive on some servers (Gmail: [Gmail]/All Mail)."),
                RegexMatchTimeoutException or ParseException => new BandcampMailboxException(BandcampMailboxProblem.Protocol,
                    "A message in the mailbox could not be parsed."),
                SslHandshakeException when TimedOut(ex) => timedOut,
                SslHandshakeException => new BandcampMailboxException(BandcampMailboxProblem.Tls,
                    "The encrypted connection to the IMAP server failed (TLS handshake or certificate check). Check the server name, port and encryption setting."),
                _ when TimedOut(ex) => timedOut,
                SocketException or ServiceNotConnectedException => new BandcampMailboxException(BandcampMailboxProblem.Connection,
                    $"Could not connect to the IMAP server {query.Host}:{query.Port}."),
                IOException => new BandcampMailboxException(BandcampMailboxProblem.Connection,
                    $"The connection to the IMAP server {query.Host}:{query.Port} failed."),
                _ => new BandcampMailboxException(BandcampMailboxProblem.Protocol,
                    "The IMAP server gave an unexpected response (" + ex.GetType().Name + ").")
            };
        }

        /// <summary>A timeout or our own session deadline anywhere in the exception chain.</summary>
        private static bool TimedOut(Exception? ex)
        {
            for (; ex != null; ex = ex.InnerException)
            {
                if (ex is RegexMatchTimeoutException)
                {
                    return false;
                }

                if (ex is TimeoutException or OperationCanceledException ||
                    ex is SocketException { SocketErrorCode: SocketError.TimedOut } ||
                    ex is IOException { InnerException: null } io && io.Message.Contains("timed out", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static string MailboxKey(BandcampMailboxQuery query, uint uidValidity)
        {
            var identity = SHA256.HashData(Encoding.UTF8.GetBytes(
                query.Host.Trim().ToLowerInvariant() + "\0" + query.Port + "\0" + query.Username + "\0" + query.Folder.Trim()));
            return Convert.ToHexString(identity, 0, 12) + "|" + uidValidity;
        }
    }
}
