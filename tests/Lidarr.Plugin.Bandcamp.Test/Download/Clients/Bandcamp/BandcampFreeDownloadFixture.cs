using System.Net;
using NzbDrone.Core.Download.Clients.Bandcamp;
using Xunit;

namespace Lidarr.Plugin.Bandcamp.Test.Download.Clients.Bandcamp
{
    /// <summary>
    /// URL classification and public-page offer parsing for artist-enabled free downloads (#73).
    /// Shapes mirror a public free track observed on 2026-12-10: <c>freeDownloadPage</c> is
    /// <c>https://bandcamp.com/download?fsig=…&amp;id=…&amp;ts=…&amp;type=track</c> and
    /// <c>current.download_pref</c> is 1.
    /// </summary>
    public class BandcampFreeDownloadFixture
    {
        internal const string FreePage =
            "https://bandcamp.com/download?fsig=0123456789abcdef0123456789abcdef&id=2000000001&ts=1796915224.1179544840&type=track";

        [Theory]
        [InlineData(FreePage)]
        [InlineData("https://bandcamp.com/download?fsig=abc&id=1&ts=1.2&type=album")]
        [InlineData("https://bandcamp.com/download?id=1&type=album&fsig=abc&ts=1.2")]
        public void IsFreeDownloadPage_FsigSignedDownloadPage_True(string url)
        {
            Assert.True(BandcampDownloadLink.IsFreeDownloadPage(url));
            Assert.True(BandcampDownloadLink.IsDownloadPage(url));
        }

        [Theory]
        [InlineData("https://bandcamp.com/download?from=collection&payment_id=1&sig=abc&sitem_id=2")] // purchase redownload
        [InlineData("https://bandcamp.com/download?type=album&id=111")]
        [InlineData("https://bandcamp.com/download?fsig=&id=1&ts=1&type=album")] // empty signature
        [InlineData("https://evilbandcamp.com/download?fsig=abc&id=1&ts=1&type=album")]
        [InlineData("https://bandcamp.com.example.net/download?fsig=abc&id=1&ts=1&type=album")]
        [InlineData("https://bandcamp.com:8443/download?fsig=abc&id=1&ts=1&type=album")]
        [InlineData("https://user@bandcamp.com/download?fsig=abc&id=1&ts=1&type=album")]
        [InlineData("http://bandcamp.com/download?fsig=abc&id=1&ts=1&type=album")] // only after Normalize
        [InlineData("https://bandcamp.com/download_check?fsig=abc&id=1")]
        [InlineData("https://bandcamp.com/checkout?fsig=abc")]
        [InlineData("https://bandcamp.com/email_download?fsig=abc")]
        [InlineData("https://artist.bandcamp.com/album/free-one")]
        public void IsFreeDownloadPage_OtherUrls_False(string url)
        {
            Assert.False(BandcampDownloadLink.IsFreeDownloadPage(url));
        }

        [Theory]
        [InlineData("https://bandcamp.com/download?type=album&id=111", true)]
        [InlineData("https://artist.bandcamp.com/download?id=1&sig=x", true)]
        [InlineData("https://evilbandcamp.com/download?type=album&id=111", false)]
        [InlineData("https://bandcamp.com/download/album/111", false)]
        public void IsDownloadPage_RequiresBandcampHostAndDownloadPath(string url, bool expected)
        {
            Assert.Equal(expected, BandcampDownloadLink.IsDownloadPage(url));
        }

        [Fact]
        public void Normalize_StripsFormatFragmentUpgradesHttpAndKeepsSignedQuery()
        {
            var normalized = BandcampDownloadLink.Normalize(
                "http://bandcamp.com/download?fsig=a%2Bb&id=1&ts=1.5&type=album#format=mp3-320");

            Assert.Equal("https://bandcamp.com/download?fsig=a%2Bb&id=1&ts=1.5&type=album", normalized);
            Assert.True(BandcampDownloadLink.IsFreeDownloadPage(normalized));
        }

        [Fact]
        public void Normalize_DoesNotUpgradeNonBandcampHttp()
        {
            Assert.Equal("http://example.com/download?fsig=a", BandcampDownloadLink.Normalize("http://example.com/download?fsig=a"));
        }

        [Theory]
        [InlineData("https://bandcamp.com/stream_redirect?enc=mp3-128&track_id=1&ts=1&t=abc")]
        [InlineData("https://t4.bcbits.com/stream/0123/mp3-128/2000000001?p=0&ts=1&t=abc&token=1_abc")]
        [InlineData("https://artist.bandcamp.com/stream/whatever")]
        [InlineData("https://bandcamp.com/stream")]
        [InlineData("http://bandcamp.com/stream_redirect?enc=mp3-128&track_id=1#format=flac")]
        public void IsPreviewStream_PreviewUrls_True(string url)
        {
            Assert.True(BandcampDownloadLink.IsPreviewStream(url));
        }

        [Theory]
        [InlineData(FreePage)]
        [InlineData("https://bandcamp.com/download?type=album&id=111")]
        [InlineData("https://artist.bandcamp.com/album/streamline")]
        [InlineData("https://popplers5.bandcamp.com/download/track?enc=flac&fsig=abc&id=1&ts=1")]
        public void IsPreviewStream_DownloadAndReleaseUrls_False(string url)
        {
            Assert.False(BandcampDownloadLink.IsPreviewStream(url));
        }

        [Theory]
        [InlineData("https://artist.bandcamp.com/album/free-one", true)]
        [InlineData("https://artist.bandcamp.com/track/key-73", true)]
        [InlineData("https://bandcamp.com/album/free-one", false)]
        [InlineData("https://music.example.com/album/free-one", false)]
        [InlineData("https://artist.bandcamp.com/checkout", false)]
        [InlineData("http://artist.bandcamp.com/album/free-one", false)]
        public void IsPublicReleasePage_OnlyArtistSubdomainAlbumOrTrackPages(string url, bool expected)
        {
            Assert.Equal(expected, BandcampDownloadLink.IsPublicReleasePage(url));
        }

        [Fact]
        public void ReleaseOffer_FreeWithoutEmail_HasDirectFreeDownload()
        {
            var offer = BandcampReleaseOffer.Parse(ReleasePage(
                $@"{{""FREE"":1,""freeDownloadPage"":""{FreePage}"",""current"":{{""type"":""track"",""id"":2000000001,""download_pref"":1,""minimum_price"":1.5,""require_email"":null}},
                   ""trackinfo"":[{{""file"":{{""mp3-128"":""https://t4.bcbits.com/stream/x/mp3-128/2000000001""}}}}]}}"));

            Assert.NotNull(offer);
            Assert.True(offer!.IsFree);
            Assert.True(offer.HasDirectFreeDownload);
            Assert.Equal(FreePage, offer.FreeDownloadPageUrl);
            Assert.False(offer.RequireEmail);
            Assert.False(offer.IsNameYourPriceZero);
        }

        [Fact]
        public void ReleaseOffer_FreeEmailRequired_HasNoDirectDownload()
        {
            var offer = BandcampReleaseOffer.Parse(ReleasePage(
                @"{""freeDownloadPage"":null,""current"":{""download_pref"":1,""minimum_price"":0.0,""require_email"":1}}"));

            Assert.NotNull(offer);
            Assert.True(offer!.IsFree);
            Assert.True(offer.RequireEmail);
            Assert.False(offer.HasDirectFreeDownload);
        }

        [Fact]
        public void ReleaseOffer_NameYourPriceZeroMinimum_IsNameYourPriceZero()
        {
            var offer = BandcampReleaseOffer.Parse(ReleasePage(
                @"{""freeDownloadPage"":null,""current"":{""download_pref"":2,""minimum_price"":0.0,""minimum_price_nonzero"":null}}"));

            Assert.NotNull(offer);
            Assert.False(offer!.IsFree);
            Assert.True(offer.IsNameYourPriceZero);
            Assert.False(offer.HasDirectFreeDownload);
        }

        [Fact]
        public void ReleaseOffer_Paid_IsNotFree()
        {
            var offer = BandcampReleaseOffer.Parse(ReleasePage(
                @"{""freeDownloadPage"":null,""current"":{""download_pref"":2,""minimum_price"":7.0}}"));

            Assert.NotNull(offer);
            Assert.False(offer!.IsFree);
            Assert.False(offer.IsNameYourPriceZero);
            Assert.False(offer.HasDirectFreeDownload);
        }

        [Theory]
        [InlineData("https://example.com/download?fsig=abc&id=1&ts=1&type=album")]
        [InlineData("https://bandcamp.com/checkout?fsig=abc")]
        [InlineData("https://bandcamp.com/download?from=collection&sig=abc")]
        public void ReleaseOffer_FreeDownloadPageThatIsNotAnFsigBandcampPage_IsIgnored(string freeDownloadPage)
        {
            var offer = BandcampReleaseOffer.Parse(ReleasePage(
                $@"{{""freeDownloadPage"":""{freeDownloadPage}"",""current"":{{""download_pref"":1}}}}"));

            Assert.NotNull(offer);
            Assert.False(offer!.HasDirectFreeDownload);
        }

        [Theory]
        [InlineData("")]
        [InlineData("<html><body>No release here</body></html>")]
        [InlineData("<html><script data-tralbum=\"{not json\"></script></html>")]
        public void ReleaseOffer_PageWithoutReleaseData_ReturnsNull(string content)
        {
            Assert.Null(BandcampReleaseOffer.Parse(content));
        }

        [Fact]
        public void IsChallengePage_DetectsFastlyChallenge()
        {
            Assert.True(BandcampReleaseOffer.IsChallengePage("<html><title>Client Challenge</title></html>"));
            Assert.True(BandcampReleaseOffer.IsChallengePage("<script src=\"/_fs-ch-1T1wmsGaOgGaSxcX/script.js\"></script>"));
            Assert.False(BandcampReleaseOffer.IsChallengePage(ReleasePage(@"{""current"":{}}")));
        }

        internal static string ReleasePage(string tralbumJson)
        {
            return $"<html><head><script data-tralbum=\"{WebUtility.HtmlEncode(tralbumJson)}\"></script></head><body></body></html>";
        }
    }
}
