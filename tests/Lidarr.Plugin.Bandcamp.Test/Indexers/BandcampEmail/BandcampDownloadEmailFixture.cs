using System;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using NzbDrone.Core.Download.Clients.Bandcamp;
using NzbDrone.Core.Indexers.BandcampEmail;
using Xunit;

namespace Lidarr.Plugin.Bandcamp.Test.Indexers.BandcampEmail
{
    /// <summary>
    /// Parsing of Bandcamp's "Your download from …" emails (#75). Shapes follow the redacted samples in
    /// the issue; every identifier here is synthetic.
    /// </summary>
    public class BandcampDownloadEmailFixture
    {
        // http, as in the older emails: the parser must upgrade it.
        internal const string EmailedLink =
            "http://bandcamp.com/download?from=email&id=1111111111&payment_id=2222222222&sig=0123456789abcdef0123456789abcdef&type=album";

        internal const string HttpsEmailedLink =
            "https://bandcamp.com/download?from=email&id=1111111111&payment_id=2222222222&sig=0123456789abcdef0123456789abcdef&type=album";

        private static BandcampMailboxMessage Message(string? text, string? html = null, string from = "noreply@bandcamp.com",
            string subject = "Your download from Example Artist", string name = "Example Artist") => new()
        {
            FromAddress = from,
            FromName = name,
            Subject = subject,
            DateUtc = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc),
            TextBody = text,
            HtmlBody = html
        };

        private static string Body(string link, string title = "Example Album") =>
            $"Hi,\n\nTo start your free download of \"{title},\" please click\nthe following link:\n\n{link}\n\nThanks,\nBandcamp\n";

        [Fact]
        public void PlainTextEmail_YieldsHttpsLinkTitleSenderAndKey()
        {
            var email = BandcampDownloadEmail.TryParse(Message(Body(EmailedLink)));

            Assert.NotNull(email);
            Assert.Equal(HttpsEmailedLink, email!.Link);
            Assert.Equal("Example Album", email.EmailTitle);
            Assert.Equal("Example Artist", email.SenderName);
            Assert.Equal(new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc), email.ReceivedUtc);
            Assert.Matches("^[0-9a-f]{16}$", email.PaymentKey);
            Assert.DoesNotContain("2222222222", email.PaymentKey);
            Assert.DoesNotContain("bandcamp.com", email.ToString());
        }

        [Fact]
        public void FromCodeLinkAndTrackType_AreAccepted()
        {
            var link = EmailedLink.Replace("from=email", "from=code").Replace("type=album", "type=track");

            var email = BandcampDownloadEmail.TryParse(Message(Body(link)));

            Assert.NotNull(email);
            Assert.StartsWith("https://bandcamp.com/download?from=code&", email!.Link);
        }

        [Fact]
        public void HtmlOnlyEmail_DecodesTheHref()
        {
            var html = "<p>To start your free download of \"Example Album,\" please click the following link:</p>" +
                       $"<a href=\"{HttpsEmailedLink.Replace("&", "&amp;")}\">download</a>";

            var email = BandcampDownloadEmail.TryParse(Message(null, html));

            Assert.NotNull(email);
            Assert.Equal(HttpsEmailedLink, email!.Link);
            Assert.Equal("Example Album", email.EmailTitle);
        }

        [Fact]
        public void PaymentKey_IsStablePerClaimAndDiffersBetweenClaims()
        {
            var first = BandcampDownloadEmail.TryParse(Message(Body(EmailedLink)))!;
            var again = BandcampDownloadEmail.TryParse(Message(Body(HttpsEmailedLink)))!;
            var other = BandcampDownloadEmail.TryParse(Message(Body(EmailedLink.Replace("2222222222", "3333333333"))))!;

            Assert.Equal(first.PaymentKey, again.PaymentKey);
            Assert.NotEqual(first.PaymentKey, other.PaymentKey);
        }

        [Fact]
        public void PaymentKey_IsKeyedWithTheSignature_SoItCannotBeBruteForcedFromTheIds()
        {
            var email = BandcampDownloadEmail.TryParse(Message(Body(EmailedLink)))!;
            var otherSig = BandcampDownloadEmail.TryParse(Message(Body(EmailedLink.Replace("sig=0123456789abcdef", "sig=fedcba9876543210"))))!;

            // An unsalted hash of the two 10-digit ids can be reversed by trying every id pair.
            var unsalted = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("2222222222|1111111111")), 0, 8).ToLowerInvariant();
            Assert.NotEqual(unsalted, email.PaymentKey);
            Assert.NotEqual(email.PaymentKey, otherSig.PaymentKey);
            var keyed = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes("0123456789abcdef0123456789abcdef"),
                Encoding.UTF8.GetBytes("2222222222|1111111111")), 0, 8).ToLowerInvariant();
            Assert.Equal(keyed, email.PaymentKey);
        }

        [Fact]
        public void WrappedSignatureInPlainText_LosesToTheFullHtmlHref()
        {
            // Hard-wrapped inside sig: the plain-text link ends half way through the signature.
            var wrapped = EmailedLink.Replace("sig=0123456789abcdef", "sig=0123456789abcdef\n");
            var html = $"<a href=\"{HttpsEmailedLink.Replace("&", "&amp;")}\">download</a>";

            var email = BandcampDownloadEmail.TryParse(Message(Body(wrapped), html));

            Assert.Equal(HttpsEmailedLink, email!.Link);
        }

        [Fact]
        public void TextAndHtmlLinksDisagreeing_TheHtmlHrefWins()
        {
            // Wrapped after the signature: still a valid-looking claim link, but cut short.
            var wrapped = EmailedLink.Replace("type=album", "type=al\nbum");
            var html = $"<a href=\"{HttpsEmailedLink.Replace("&", "&amp;")}\">download</a>";

            var email = BandcampDownloadEmail.TryParse(Message(Body(wrapped), html));

            Assert.Equal(HttpsEmailedLink, email!.Link);
        }

        [Fact]
        public void ShortSignature_IsNotAnEmailedClaim()
        {
            Assert.Null(BandcampDownloadEmail.TryParse(Message(Body(EmailedLink.Replace("sig=0123456789abcdef0123456789abcdef", "sig=0123456789abcdef")))));
        }

        [Fact]
        public void LongTitle_IsCappedForLogs()
        {
            var email = BandcampDownloadEmail.TryParse(Message(Body(EmailedLink, new string('x', 280))))!;

            Assert.Equal(BandcampDownloadEmail.MaxTitleChars, email.EmailTitle!.Length);
        }

        public static TheoryData<string, string?, string?> HostileBodies() => new()
        {
            // Many openings of the title sentence and no close: quadratic for a lazy .+? pattern.
            { "title", string.Concat(Enumerable.Repeat("free download of \"aaaa ", 40_000)), null },
            // An unclosed tag run: quadratic for <[^>]*>.
            { "tags", null, new string('<', 400_000) },
            // Many unclosed href attributes.
            { "hrefs", null, string.Concat(Enumerable.Repeat("href=\"x", 60_000)) },
            { "spaces", "free" + new string(' ', 400_000) + "x", "<p>" + new string(' ', 400_000) }
        };

        [Theory]
        [MemberData(nameof(HostileBodies))]
        public void HostileBody_IsParsedQuicklyWithoutThrowing(string name, string? text, string? html)
        {
            var timer = Stopwatch.StartNew();

            var email = BandcampDownloadEmail.TryParse(Message(EmailedLink + "\n" + text, html));

            timer.Stop();
            Assert.True(timer.Elapsed < TimeSpan.FromSeconds(2), $"{name} took {timer.Elapsed}");
            Assert.Equal(HttpsEmailedLink, email!.Link);
        }

        [Theory]
        [InlineData("noreply@bandcamp.com", true)]
        [InlineData("NoReply@Bandcamp.COM", true)]
        [InlineData("noreply@email.bandcamp.com", true)]
        [InlineData("noreply@evilbandcamp.com", false)]
        [InlineData("noreply@bandcamp.com.example.test", false)]
        [InlineData("bandcamp.com@example.test", false)]
        [InlineData("noreply@bandcamp.com@evil.example", false)]
        [InlineData("evil.example@noreply@bandcamp.com", false)]
        [InlineData("noreply@bandcamp.com, other@evil.example", false)]
        [InlineData("<noreply@bandcamp.com>", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void Sender_MustBeBandcampOrASubdomain(string? address, bool expected)
        {
            Assert.Equal(expected, BandcampDownloadEmail.IsBandcampSender(address));
        }

        [Theory]
        [InlineData("Your download from Example Artist", true)]
        [InlineData("  your download from Example Artist", true)]
        [InlineData("Fwd: Your download from Example Artist", false)]
        [InlineData("Thanks for your purchase", false)]
        [InlineData(null, false)]
        public void Subject_MustStartWithYourDownloadFrom(string? subject, bool expected)
        {
            Assert.Equal(expected, BandcampDownloadEmail.IsCandidate("noreply@bandcamp.com", subject));
        }

        [Fact]
        public void NonBandcampSender_IsIgnoredEvenWithAValidLink()
        {
            Assert.Null(BandcampDownloadEmail.TryParse(Message(Body(EmailedLink), from: "noreply@evilbandcamp.com")));
        }

        [Theory]
        // Missing signature or payment id: not an emailed claim.
        [InlineData("https://bandcamp.com/download?from=email&id=1111111111&payment_id=2222222222&type=album")]
        [InlineData("https://bandcamp.com/download?from=email&id=1111111111&sig=0123456789abcdef0123456789abcdef&type=album")]
        // A purchase redownload or the artist's own free page is not what these emails carry.
        [InlineData("https://bandcamp.com/download?from=collection&id=1111111111&payment_id=2222222222&sig=0123456789abcdef0123456789abcdef")]
        [InlineData("https://bandcamp.com/download?from=email&fsig=0123456789abcdef0123456789abcdef&id=1&payment_id=2&sig=3&type=album")]
        // Wrong host or path.
        [InlineData("https://bandcamp.com.example.test/download?from=email&id=1&payment_id=2&sig=3&type=album")]
        [InlineData("https://artist.bandcamp.com/album/example")]
        // Preview streams never qualify.
        [InlineData("https://bandcamp.com/stream_redirect?enc=mp3-128&track_id=1&ts=1&t=x")]
        public void EmailsWithoutAnEmailedClaimLink_AreIgnored(string link)
        {
            Assert.Null(BandcampDownloadEmail.TryParse(Message(Body(link))));
        }

        [Fact]
        public void IsEmailedClaim_RecognisesOnlyEmailedLinks()
        {
            Assert.True(BandcampDownloadLink.IsEmailedClaim(HttpsEmailedLink));
            Assert.False(BandcampDownloadLink.IsEmailedClaim(EmailedLink)); // plain http: normalize first
            Assert.True(BandcampDownloadLink.IsEmailedClaim(BandcampDownloadLink.Normalize(EmailedLink)));
            Assert.False(BandcampDownloadLink.IsEmailedClaim("https://bandcamp.com/download?fsig=0123&id=1&ts=2&type=track"));
        }
    }
}
