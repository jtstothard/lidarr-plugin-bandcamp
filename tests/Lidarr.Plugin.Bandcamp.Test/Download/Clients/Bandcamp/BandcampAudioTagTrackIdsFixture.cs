using NzbDrone.Core.Download.Clients.Bandcamp;
using Xunit;

namespace Lidarr.Plugin.Bandcamp.Test.Download.Clients.Bandcamp
{
    /// <summary>
    /// Lidarr 4 renamed AudioTag's release-track property and swapped what MusicBrainzTrackId means.
    /// The adapter picks the generation from the loaded type; the packaged gate checks the real
    /// Lidarr 3 and 4 types through Lidarr's own ParsedTrackInfo conversion.
    /// </summary>
    public class BandcampAudioTagTrackIdsFixture
    {
        [Fact]
        public void LegacyTag_WritesRecordingToTrackIdAndReleaseTrackToReleaseTrackId()
        {
            var tag = new LegacyTag();

            Assert.True(BandcampAudioTagTrackIds.TryApply(tag, "recording", "release-track"));

            Assert.Equal("recording", tag.MusicBrainzTrackId);
            Assert.Equal("release-track", tag.MusicBrainzReleaseTrackId);
        }

        [Fact]
        public void Lidarr4Tag_WritesReleaseTrackToTrackIdAndRecordingToRecordingId()
        {
            var tag = new Lidarr4Tag();

            Assert.True(BandcampAudioTagTrackIds.TryApply(tag, "recording", "release-track"));

            Assert.Equal("release-track", tag.MusicBrainzTrackId);
            Assert.Equal("recording", tag.MusicBrainzRecordingId);
        }

        [Fact]
        public void MissingValues_KeepExistingTags()
        {
            var tag = new Lidarr4Tag { MusicBrainzTrackId = "existing-track", MusicBrainzRecordingId = "existing-recording" };

            Assert.True(BandcampAudioTagTrackIds.TryApply(tag, null, null));

            Assert.Equal("existing-track", tag.MusicBrainzTrackId);
            Assert.Equal("existing-recording", tag.MusicBrainzRecordingId);
        }

        [Fact]
        public void UnrecognisedTagShapes_WriteNothing()
        {
            var ambiguous = new AmbiguousTag();
            var neither = new TrackIdOnlyTag();

            Assert.False(BandcampAudioTagTrackIds.TryApply(ambiguous, "recording", "release-track"));
            Assert.False(BandcampAudioTagTrackIds.TryApply(neither, "recording", "release-track"));
            Assert.Null(ambiguous.MusicBrainzTrackId);
            Assert.Null(ambiguous.MusicBrainzRecordingId);
            Assert.Null(ambiguous.MusicBrainzReleaseTrackId);
            Assert.Null(neither.MusicBrainzTrackId);
        }

        [Fact]
        public void SingleFileBaseName_UsesNumberedTrackTitleForOneTrackRelease()
        {
            var item = new BandcampDownloadItem
            {
                Title = "Colour Me Wednesday - Blossom Teenage Fire Remix [FLAC]",
                RetagContext = new BandcampRetagContext
                {
                    ArtistName = "Colour Me Wednesday",
                    AlbumTitle = "Blossom (Teenage Fire Remix)",
                    Tracks = { new BandcampRetagTrackContext { AbsoluteTrackNumber = 1, Title = "Blossom (Teenage Fire Remix)" } }
                }
            };

            Assert.Equal("01 - Blossom (Teenage Fire Remix)", BandcampDownloadProxy.SingleFileBaseName(item));
        }

        [Fact]
        public void SingleFileBaseName_FallsBackToAlbumThenReleaseTitleAndStripsPathCharacters()
        {
            var album = new BandcampDownloadItem
            {
                Title = "ignored",
                RetagContext = new BandcampRetagContext { ArtistName = "AC/DC", AlbumTitle = "Live: 1991?" }
            };
            var untracked = new BandcampDownloadItem { Title = "Artist - Album [FLAC]" };
            var empty = new BandcampDownloadItem { Title = " / ", DownloadId = "abc123" };

            Assert.Equal("AC DC - Live 1991", BandcampDownloadProxy.SingleFileBaseName(album));
            Assert.Equal("Artist - Album [FLAC]", BandcampDownloadProxy.SingleFileBaseName(untracked));
            Assert.Equal("abc123", BandcampDownloadProxy.SingleFileBaseName(empty));
        }

        private class LegacyTag
        {
            public string? MusicBrainzTrackId { get; set; }
            public string? MusicBrainzReleaseTrackId { get; set; }
        }

        private class Lidarr4Tag
        {
            public string? MusicBrainzTrackId { get; set; }
            public string? MusicBrainzRecordingId { get; set; }
        }

        private class AmbiguousTag
        {
            public string? MusicBrainzTrackId { get; set; }
            public string? MusicBrainzRecordingId { get; set; }
            public string? MusicBrainzReleaseTrackId { get; set; }
        }

        private class TrackIdOnlyTag
        {
            public string? MusicBrainzTrackId { get; set; }
        }
    }
}
