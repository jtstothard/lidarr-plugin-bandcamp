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
    /// </summary>
    public sealed class BandcampDownloadEmail
    {
        public const string SubjectPrefix = "Your download from";

        private static readonly Regex LinkRegex = new(
            @"https?://(?:www\.)?bandcamp\.com/download\?[^\s""'<>]+",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

        private static readonly Regex HrefRegex = new(
            @"href\s*=\s*[""'](?<url>[^""']+)[""']",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

        // To start your free download of "<title>," please click the following link:
        private static readonly Regex TitleRegex = new(
            @"free\s+download\s+of\s+[""“](?<title>.+?)[,]?[""”]\s*,?\s*please\s+click",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

        private BandcampDownloadEmail(string link, string paymentKey, string itemType, string? senderName, string? emailTitle, DateTime receivedUtc)
        {
            Link = link;
            PaymentKey = paymentKey;
            ItemType = itemType;
            SenderName = senderName;
            EmailTitle = emailTitle;
            ReceivedUtc = receivedUtc;
        }

        /// <summary>The emailed download page link: https, no fragment, signed query kept byte for byte.</summary>
        public string Link { get; }

        /// <summary>A stable, non-reversible key for the email's claim (hash of <c>payment_id</c> and <c>id</c>).</summary>
        public string PaymentKey { get; }

        /// <summary><c>album</c> or <c>track</c>, from the link's <c>type</c>.</summary>
        public string ItemType { get; }

        /// <summary>The From display name: the artist, or the label for label releases.</summary>
        public string? SenderName { get; }

        /// <summary>The title quoted in the body ("To start your free download of …").</summary>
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

        public static bool IsBandcampSender(string? address)
        {
            if (string.IsNullOrWhiteSpace(address))
            {
                return false;
            }

            var at = address.LastIndexOf('@');
            if (at <= 0 || at == address.Length - 1)
            {
                return false;
            }

            var domain = address[(at + 1)..].Trim().TrimEnd('>').TrimEnd('.');
            return domain.Equals("bandcamp.com", StringComparison.OrdinalIgnoreCase) ||
                   domain.EndsWith(".bandcamp.com", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Parses a mailbox message. Returns null unless it is a Bandcamp download email carrying an
        /// emailed claim link (<c>from=email</c> or <c>from=code</c>, with <c>payment_id</c> and <c>sig</c>).
        /// </summary>
        public static BandcampDownloadEmail? TryParse(BandcampMailboxMessage message)
        {
            if (!IsCandidate(message.FromAddress, message.Subject))
            {
                return null;
            }

            var link = FindLink(message.TextBody) ?? FindLink(HtmlLinks(message.HtmlBody));
            if (link == null)
            {
                return null;
            }

            var paymentId = BandcampDownloadLink.QueryValue(link, "payment_id")!;
            var id = BandcampDownloadLink.QueryValue(link, "id") ?? string.Empty;
            var type = BandcampDownloadLink.QueryValue(link, "type");

            return new BandcampDownloadEmail(
                link,
                Key(paymentId, id),
                type == "track" ? "track" : "album",
                Clean(message.FromName),
                FindTitle(message.TextBody) ?? FindTitle(StripTags(message.HtmlBody)),
                message.DateUtc.Kind == DateTimeKind.Utc ? message.DateUtc : message.DateUtc.ToUniversalTime());
        }

        /// <summary>The first emailed claim link in the text, normalized to https without a fragment.</summary>
        internal static string? FindLink(string? text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return null;
            }

            foreach (Match match in LinkRegex.Matches(text))
            {
                var candidate = BandcampDownloadLink.Normalize(WebUtility.HtmlDecode(match.Value).TrimEnd('.', ',', ')', ';'));
                if (BandcampDownloadLink.IsEmailedClaim(candidate))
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

            var match = TitleRegex.Match(text);
            return match.Success ? Clean(match.Groups["title"].Value.TrimEnd(',')) : null;
        }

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

        private static string? StripTags(string? html)
        {
            return string.IsNullOrEmpty(html)
                ? null
                : WebUtility.HtmlDecode(Regex.Replace(html, "<[^>]*>", " ", RegexOptions.None, TimeSpan.FromSeconds(1)));
        }

        private static string? Clean(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }

            return Regex.Replace(value.Trim(), @"\s+", " ", RegexOptions.None, TimeSpan.FromSeconds(1));
        }

        internal static string Key(string paymentId, string id)
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(paymentId + "|" + id));
            return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
        }
    }
}
