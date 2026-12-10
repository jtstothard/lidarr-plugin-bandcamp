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
    /// A failed Bandcamp grab must stay blocklisted, or the email indexer offers it again on every RSS
    /// sync. Lidarr's own <see cref="BlocklistService"/> only blocklists protocols that have an
    /// <see cref="IBlocklistForProtocol"/>; these run it with and without <see cref="BandcampBlocklist"/>.
    /// </summary>
    public class BandcampBlocklistFixture
    {
        private const string Title = "Real Artist - Tough Crowd [WEB] [FLAC]";
        private static readonly DateTime Published = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

        private readonly List<Blocklist> _rows = new();
        private readonly Mock<IBlocklistRepository> _repository = new();

        public BandcampBlocklistFixture()
        {
            _repository.Setup(r => r.Insert(It.IsAny<Blocklist>())).Callback((Blocklist b) => _rows.Add(b)).Returns((Blocklist b) => b);
            _repository.Setup(r => r.BlocklistedByTitle(It.IsAny<int>(), It.IsAny<string>()))
                .Returns((int artistId, string title) => _rows.Where(b => b.ArtistId == artistId && b.SourceTitle.Contains(title)).ToList());
        }

        private static DownloadFailedEvent Failed() => new()
        {
            ArtistId = 3,
            AlbumIds = new List<int> { 30 },
            SourceTitle = Title,
            Quality = new QualityModel(Quality.FLAC),
            Message = "Bandcamp says the emailed download link has expired",
            // As Lidarr's grab history stores it: JSON with camelCase keys.
            Data = new Dictionary<string, string>
            {
                ["indexer"] = "Bandcamp Email",
                ["publishedDate"] = Published.ToString("s") + "Z",
                ["size"] = "327680000",
                ["protocol"] = nameof(BandcampDownloadProtocol),
                ["guid"] = "9_bandcamp-email-0123456789abcdef-flac"
            }
        };

        private static ReleaseInfo Offer(DateTime? published = null, string indexer = "Bandcamp Email", string title = Title) => new()
        {
            Title = title,
            Indexer = indexer,
            PublishDate = published ?? Published,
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
        public void FailedGrab_IsBlocklisted_AndTheSameReleaseIsRejectedNextSync()
        {
            var service = Service(withBandcamp: true);

            service.Handle(Failed());

            var row = Assert.Single(_rows);
            Assert.Equal(Title, row.SourceTitle);
            Assert.Equal("Bandcamp Email", row.Indexer);
            Assert.Equal(nameof(BandcampDownloadProtocol), row.Protocol);
            Assert.Equal(Published, row.PublishedDate);
            Assert.Equal(327680000, row.Size);
            Assert.True(service.Blocklisted(3, Offer()));
            Assert.True(service.Blocklisted(3, Offer(Published.AddMinutes(1))));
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
