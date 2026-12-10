using System;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using NzbDrone.Core.Download.Clients.Bandcamp;

namespace NzbDrone.Core.Indexers.BandcampEmail
{
    /// <summary>
    /// One message as read from the mailbox. Bodies stay in memory only: they are never logged
    /// and never stored after parsing.
    /// </summary>
    public sealed class BandcampMailboxMessage
    {
        public string? FromAddress { get; init; }
        public string? FromName { get; init; }
        public string? Subject { get; init; }
        public DateTime DateUtc { get; init; }
        public string? TextBody { get; init; }
        public string? HtmlBody { get; init; }

        public override string ToString() => "mailbox message";
    }

    /// <summary>
    /// A Bandcamp "Your download from …" email reduced to what the indexer needs. The link is signed
    /// (<c>sig</c>, <c>payment_id</c>): never log it or put it in an exception message; use
    /// <see cref="PaymentKey"/> to refer to the email instead.
    ///
    /// Parsing is linear in the size of the message: at most <see cref="MaxExaminedChars"/> of each
    /// body is looked at, every pattern runs on the non-backtracking engine with bounded captures,
    /// and HTML tags are stripped by a single scan, so a crafted body cannot stall a sync.
    /// </summary>
    public sealed class BandcampDownloadEmail
    {
        public const string SubjectPrefix = "Your download from";

        /// <summary>How much of each body part is examined. Real download emails are a few KB.</summary>
        internal const int MaxExaminedChars = 64 * 1024;

        /// <summary>The longest email title kept (it is only ever used in log lines).</summary>
        internal const int MaxTitleChars = 200;

        private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
        private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);

        private static readonly Regex LinkRegex = new(
            @"https?://(?:www\.)?bandcamp\.com/download\?[^\s""'<>]{1,2048}", Options, MatchTimeout);

        private static readonly Regex HrefRegex = new(
            @"href\s{0,10}=\s{0,10}[""'](?<url>[^""'<>]{1,2048})[""']", Options, MatchTimeout);

        // To start your free download of "<title>," please click the following link:
        private static readonly Regex TitleRegex = new(
            @"free\s{1,10}download\s{1,10}of\s{1,10}[""“](?<title>[^""”\r\n]{1,300})[""”]\s{0,10},?\s{0,10}please\s{1,10}click",
            Options, MatchTimeout);

        private static readonly Regex SignatureRegex = new(@"\A[0-9a-f]{32}\z", Options, MatchTimeout);

        private BandcampDownloadEmail(string link, string paymentKey, string? senderName, string? emailTitle, DateTime receivedUtc)
        {
            Link = link;
            PaymentKey = paymentKey;
            SenderName = senderName;
            EmailTitle = emailTitle;
            ReceivedUtc = receivedUtc;
        }

        /// <summary>The emailed download page link: https, no fragment, signed query kept byte for byte.</summary>
        public string Link { get; }

        /// <summary>
        /// A stable key for the email's claim: an HMAC of <c>payment_id</c> and <c>id</c> keyed with the
        /// link's own 128-bit <c>sig</c>. Without the signature it cannot be turned back into the ids.
        /// </summary>
        public string PaymentKey { get; }

        /// <summary>The From display name: the artist, or the label for label releases.</summary>
        public string? SenderName { get; }

        /// <summary>The title quoted in the body ("To start your free download of …"), at most 200 characters.</summary>
        public string? EmailTitle { get; }

        public DateTime ReceivedUtc { get; }

        public override string ToString() => "emailed claim " + PaymentKey;

        /// <summary>
        /// Whether the envelope looks like a Bandcamp download email: sent from bandcamp.com (or a
        /// subdomain) with a subject starting "Your download from". IMAP search is only a substring
        /// prefilter, so every message is checked again here.
        /// </summary>
        public static bool IsCandidate(string? fromAddress, string? subject)
        {
            return IsBandcampSender(fromAddress) &&
                   subject != null &&
                   subject.TrimStart().StartsWith(SubjectPrefix, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// A single raw address at bandcamp.com or a subdomain. An address with more than one <c>@</c>
        /// is refused outright: some parsers read <c>noreply@bandcamp.com@evil.example</c> as bandcamp.com.
        /// </summary>
        public static bool IsBandcampSender(string? address)
        {
            if (string.IsNullOrWhiteSpace(address))
            {
                return false;
            }

            var trimmed = address.Trim();
            var at = trimmed.IndexOf('@');
            if (at <= 0 || at == trimmed.Length - 1 || trimmed.IndexOf('@', at + 1) >= 0 ||
                trimmed.IndexOfAny(new[] { '<', '>', ',', ';', ' ', '"', '(', ')', ':' }) >= 0)
            {
                return false;
            }

            var domain = trimmed[(at + 1)..].TrimEnd('.');
            return domain.Equals("bandcamp.com", StringComparison.OrdinalIgnoreCase) ||
                   domain.EndsWith(".bandcamp.com", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Parses a mailbox message. Returns null unless it is a Bandcamp download email carrying an
        /// emailed claim link (<c>from=email</c> or <c>from=code</c>, with <c>payment_id</c> and a full
        /// 32-hex <c>sig</c>). When the text and HTML parts disagree on the link (a hard-wrapped plain
        /// text link, say), the HTML <c>href</c> wins.
        /// </summary>
        public static BandcampDownloadEmail? TryParse(BandcampMailboxMessage message)
        {
            if (!IsCandidate(message.FromAddress, message.Subject))
            {
                return null;
            }

            var text = Bounded(message.TextBody);
            var html = Bounded(message.HtmlBody);
            var textLink = FindLink(text);
            var htmlLink = FindLink(HtmlLinks(html));
            var link = htmlLink ?? textLink;
            if (link == null)
            {
                return null;
            }

            var paymentId = BandcampDownloadLink.QueryValue(link, "payment_id")!;
            var id = BandcampDownloadLink.QueryValue(link, "id") ?? string.Empty;
            var sig = BandcampDownloadLink.QueryValue(link, "sig")!;

            return new BandcampDownloadEmail(
                link,
                Key(paymentId, id, sig),
                Truncate(Clean(message.FromName)),
                Truncate(FindTitle(text) ?? FindTitle(StripTags(html))),
                message.DateUtc.Kind == DateTimeKind.Utc ? message.DateUtc : message.DateUtc.ToUniversalTime());
        }

        /// <summary>The first emailed claim link in the text, normalized to https without a fragment.</summary>
        internal static string? FindLink(string? text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return null;
            }

            foreach (Match match in LinkRegex.Matches(Bounded(text)!))
            {
                var candidate = BandcampDownloadLink.Normalize(WebUtility.HtmlDecode(match.Value).TrimEnd('.', ',', ')', ';'));
                if (BandcampDownloadLink.IsEmailedClaim(candidate) && HasFullSignature(candidate))
                {
                    return candidate;
                }
            }

            return null;
        }

        internal static string? FindTitle(string? text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return null;
            }

            var match = TitleRegex.Match(Bounded(text)!);
            return match.Success ? Clean(match.Groups["title"].Value.TrimEnd(',')) : null;
        }

        /// <summary>Removes HTML tags in one left-to-right pass (no regular expression, no backtracking).</summary>
        internal static string? StripTags(string? html)
        {
            if (string.IsNullOrEmpty(html))
            {
                return null;
            }

            var text = new StringBuilder(html.Length);
            var inTag = false;
            foreach (var c in html)
            {
                if (inTag)
                {
                    inTag = c != '>';
                }
                else if (c == '<')
                {
                    inTag = true;
                    text.Append(' ');
                }
                else
                {
                    text.Append(c);
                }
            }

            return WebUtility.HtmlDecode(text.ToString());
        }

        private static bool HasFullSignature(string link) =>
            BandcampDownloadLink.QueryValue(link, "sig") is { } sig && SignatureRegex.IsMatch(sig);

        private static string? HtmlLinks(string? html)
        {
            if (string.IsNullOrEmpty(html))
            {
                return null;
            }

            var links = new StringBuilder();
            foreach (Match match in HrefRegex.Matches(html))
            {
                links.Append(WebUtility.HtmlDecode(match.Groups["url"].Value)).Append('\n');
            }

            // Fall back to bare URLs in the text of the HTML part.
            return links.Length > 0 ? links.ToString() : WebUtility.HtmlDecode(html);
        }

        private static string? Bounded(string? value) =>
            value == null || value.Length <= MaxExaminedChars ? value : value[..MaxExaminedChars];

        private static string? Truncate(string? value) =>
            value == null || value.Length <= MaxTitleChars ? value : value[..(MaxTitleChars - 1)].TrimEnd() + "…";

        private static string? Clean(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }

            var cleaned = new StringBuilder(Math.Min(value.Length, MaxExaminedChars));
            var space = false;
            foreach (var c in value.Trim())
            {
                if (char.IsWhiteSpace(c))
                {
                    space = true;
                    continue;
                }

                if (space)
                {
                    cleaned.Append(' ');
                    space = false;
                }

                cleaned.Append(c);
            }

            return cleaned.ToString();
        }

        internal static string Key(string paymentId, string id, string sig)
        {
            var hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(sig), Encoding.UTF8.GetBytes(paymentId + "|" + id));
            return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
        }
    }
}
