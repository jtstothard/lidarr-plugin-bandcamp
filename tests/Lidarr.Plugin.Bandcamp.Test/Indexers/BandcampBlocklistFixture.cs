using System;
using System.Collections.Generic;
using System.Linq;
using Moq;
using NzbDrone.Core.Blocklisting;
using NzbDrone.Core.Download;
using NzbDrone.Core.Indexers;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Qualities;
using Xunit;

namespace Lidarr.Plugin.Bandcamp.Test.Indexers
{
    /// <summary>
    /// A failed grab of an emailed free download must stay blocklisted, or the email indexer offers it
    /// again on every RSS sync. Purchases, collection items and search results must not be blocklisted:
    /// their failures are mostly transient and were always retried. Lidarr's own
    /// <see cref="BlocklistService"/> only blocklists protocols that have an <see cref="IBlocklistForProtocol"/>;
    /// these run it with and without <see cref="BandcampBlocklist"/>.
    /// </summary>
    public class BandcampBlocklistFixture
    {
        private const string Title = "Real Artist - Tough Crowd [WEB] [FLAC]";
        private const string Sig = "0123456789abcdef0123456789abcdef";
        private const string EmailedLink = "https://bandcamp.com/download?from=email&id=1000000001&payment_id=2000000001&sig=" + Sig + "&type=album#format=flac";
        private const string CollectionLink = "https://bandcamp.com/download?from=collection&payment_id=2000000002&sig=" + Sig + "&sitem_id=3000000002#format=flac";
        private const string AlbumPage = "https://realartist.bandcamp.com/album/tough-crowd#format=flac";
        private static readonly DateTime Published = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

        private readonly List<Blocklist> _rows = new();
        private readonly Mock<IBlocklistRepository> _repository = new();

        public BandcampBlocklistFixture()
        {
            _repository.Setup(r => r.Insert(It.IsAny<Blocklist>())).Callback((Blocklist b) => _rows.Add(b)).Returns((Blocklist b) => b);
            _repository.Setup(r => r.BlocklistedByTitle(It.IsAny<int>(), It.IsAny<string>()))
                .Returns((int artistId, string title) => _rows.Where(b => b.ArtistId == artistId && b.SourceTitle.Contains(title)).ToList());
        }

        private static DownloadFailedEvent Failed(string? downloadUrl = EmailedLink, string indexer = "Bandcamp Email", DateTime? published = null,
            bool withDate = true, string message = "Bandcamp says the emailed download link has expired")
        {
            // As Lidarr's grab history stores it: JSON with camelCase keys.
            var data = new Dictionary<string, string>
            {
                ["indexer"] = indexer,
                ["size"] = "327680000",
                ["protocol"] = nameof(BandcampDownloadProtocol),
                ["guid"] = "9_bandcamp-email-0123456789abcdef-flac"
            };
            if (withDate)
            {
                data["publishedDate"] = (published ?? Published).ToString("s") + "Z";
            }

            if (downloadUrl != null)
            {
                data["downloadUrl"] = downloadUrl;
            }

            return new DownloadFailedEvent
            {
                ArtistId = 3,
                AlbumIds = new List<int> { 30 },
                SourceTitle = Title,
                Quality = new QualityModel(Quality.FLAC),
                Message = message,
                Data = data
            };
        }

        private static ReleaseInfo Offer(DateTime? published = null, string indexer = "Bandcamp Email", string title = Title,
            string downloadUrl = EmailedLink) => new()
        {
            Title = title,
            Indexer = indexer,
            PublishDate = published ?? Published,
            DownloadUrl = downloadUrl,
            DownloadProtocol = nameof(BandcampDownloadProtocol),
            Size = 327680000
        };

        private BlocklistService Service(bool withBandcamp) =>
            new(_repository.Object, withBandcamp
                ? new IBlocklistForProtocol[] { new UsenetBlocklist(_repository.Object), new BandcampBlocklist(_repository.Object) }
                : new IBlocklistForProtocol[] { new UsenetBlocklist(_repository.Object) });

        [Fact]
        public void WithoutABandcampBlocklist_LidarrNeverBlocklistsAFailedGrab()
        {
            var service = Service(withBandcamp: false);

            service.Handle(Failed());

            Assert.Empty(_rows);
            Assert.False(service.Blocklisted(3, Offer()));
        }

        [Fact]
        public void FailedEmailedClaim_IsBlocklisted_AndTheSameReleaseIsRejectedNextSync()
        {
            var service = Service(withBandcamp: true);

            service.Handle(Failed());

            var row = Assert.Single(_rows);
            Assert.Equal(Title, row.SourceTitle);
            Assert.Equal("Bandcamp Email", row.Indexer);
            Assert.Equal(nameof(BandcampDownloadProtocol), row.Protocol);
            Assert.Equal(Published, row.PublishedDate);
            Assert.Equal(327680000, row.Size);
            Assert.DoesNotContain("Not blocklisted", row.Message);
            Assert.True(service.Blocklisted(3, Offer()));
            Assert.True(service.Blocklisted(3, Offer(Published.AddMilliseconds(900))));
        }

        [Fact]
        public void OtherReleases_AreNotBlocklisted()
        {
            var service = Service(withBandcamp: true);
            service.Handle(Failed());

            Assert.False(service.Blocklisted(3, Offer(Published.AddDays(2)))); // a later claim of the same album
            Assert.False(service.Blocklisted(3, Offer(indexer: "Bandcamp")));
            Assert.False(service.Blocklisted(3, Offer(title: "Real Artist - Tough Crowd [WEB] [MP3 320]")));
            Assert.False(service.Blocklisted(4, Offer()));
        }

        [Fact]
        public void SecondClaimOfTheSameAlbum_ReceivedShortlyAfter_IsNotBlocked()
        {
            var service = Service(withBandcamp: true);
            service.Handle(Failed());

            Assert.False(service.Blocklisted(3, Offer(Published.AddSeconds(2))));
            Assert.False(service.Blocklisted(3, Offer(Published.AddSeconds(90))));
            Assert.False(service.Blocklisted(3, Offer(Published.AddSeconds(-90))));
        }

        [Theory]
        [InlineData(CollectionLink, "Bandcamp")]
        [InlineData(AlbumPage, "Bandcamp")]
        [InlineData(null, "Bandcamp")]
        public void FailedPurchaseOrSearchResult_IsNeverBlocklisted_SoItIsRetriedAsBefore(string? downloadUrl, string indexer)
        {
            // An undated collection item is published "now" (Bandcamp.cs ParsePublishDate): the same
            // value comes back on the next search, so a dated row would match it for good.
            var now = DateTime.UtcNow;
            var service = Service(withBandcamp: true);

            service.Handle(Failed(downloadUrl, indexer, now, message: "Bandcamp request failed; check network and service availability"));

            // Lidarr writes a row for every failure of a protocol it can blocklist; this one says it blocks nothing.
            var row = Assert.Single(_rows);
            Assert.Null(row.PublishedDate);
            Assert.StartsWith(BandcampBlocklist.NotBlockingNote, row.Message);
            Assert.False(service.Blocklisted(3, Offer(now, indexer, downloadUrl: downloadUrl ?? CollectionLink)));
            Assert.False(service.Blocklisted(3, Offer(now, indexer, downloadUrl: EmailedLink)));
        }

        [Fact]
        public void PaidOffer_IsNotBlocked_EvenByAMatchingEmailedRow()
        {
            var service = Service(withBandcamp: true);
            service.Handle(Failed());

            Assert.False(service.Blocklisted(3, Offer(downloadUrl: CollectionLink)));
            Assert.False(service.Blocklisted(3, Offer(downloadUrl: AlbumPage)));
            Assert.True(service.Blocklisted(3, Offer(downloadUrl: EmailedLink.Replace("from=email", "from=code"))));
        }

        [Fact]
        public void RowWithoutAPublishedDate_BlocksNothing()
        {
            var service = Service(withBandcamp: true);

            // An emailed claim's failure whose history lost the date, e.g. a manual "mark as failed".
            service.Handle(Failed(withDate: false));

            var row = Assert.Single(_rows);
            Assert.Null(row.PublishedDate);
            Assert.False(service.Blocklisted(3, Offer()));
            Assert.False(service.Blocklisted(3, Offer(new DateTime(2027, 6, 1, 0, 0, 0, DateTimeKind.Utc))));
        }

        [Fact]
        public void PublishedDateReadBackAsUnspecified_StillMatches()
        {
            var blocklist = new BandcampBlocklist(_repository.Object);
            _rows.Add(new Blocklist
            {
                ArtistId = 3, SourceTitle = Title, Indexer = "Bandcamp Email", Protocol = nameof(BandcampDownloadProtocol),
                PublishedDate = DateTime.SpecifyKind(Published, DateTimeKind.Unspecified)
            });

            Assert.True(blocklist.IsBlocklisted(3, Offer()));
        }

        [Fact]
        public void BlocklistIsForTheBandcampProtocol()
        {
            Assert.Equal(nameof(BandcampDownloadProtocol), new BandcampBlocklist(_repository.Object).Protocol);
        }
    }
}
