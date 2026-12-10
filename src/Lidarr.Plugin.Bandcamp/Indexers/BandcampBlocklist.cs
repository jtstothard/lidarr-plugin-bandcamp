using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using NzbDrone.Core.Blocklisting;
using NzbDrone.Core.Download;
using NzbDrone.Core.Parser.Model;

namespace NzbDrone.Core.Indexers
{
    /// <summary>
    /// Lidarr only blocklists releases of a protocol that has an <see cref="IBlocklistForProtocol"/>;
    /// it ships one for torrent and usenet. Without this one a failed Bandcamp grab (an expired
    /// emailed link, say) would be offered and grabbed again on every RSS sync. Modelled on
    /// Lidarr's <c>UsenetBlocklist</c>: a release matches a blocklist entry by title, indexer and
    /// publish date. Lidarr's container picks it up from the plugin assembly like any other service.
    /// </summary>
    public class BandcampBlocklist : IBlocklistForProtocol
    {
        /// <summary>How far apart two publish dates may be and still name the same release.</summary>
        internal static readonly TimeSpan PublishDateTolerance = TimeSpan.FromMinutes(2);

        private readonly IBlocklistRepository _blocklistRepository;

        public BandcampBlocklist(IBlocklistRepository blocklistRepository)
        {
            _blocklistRepository = blocklistRepository;
        }

        public string Protocol => nameof(BandcampDownloadProtocol);

        public bool IsBlocklisted(int artistId, ReleaseInfo release)
        {
            return _blocklistRepository.BlocklistedByTitle(artistId, release.Title)
                .Where(b => b.Protocol == Protocol)
                .Any(b => SameRelease(b, release));
        }

        public Blocklist GetBlocklist(DownloadFailedEvent message)
        {
            // Grab history is stored as JSON with camelCase keys; read it without caring about case.
            var data = new Dictionary<string, string>(message.Data ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase);

            return new Blocklist
            {
                ArtistId = message.ArtistId,
                AlbumIds = message.AlbumIds,
                SourceTitle = message.SourceTitle,
                Quality = message.Quality,
                Date = DateTime.UtcNow,
                PublishedDate = ParseDate(Value(data, "publishedDate")),
                Size = long.TryParse(Value(data, "size"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var size) ? size : null,
                Indexer = Value(data, "indexer"),
                Protocol = Value(data, "protocol") ?? Protocol,
                Message = message.Message
            };
        }

        private static bool SameRelease(Blocklist item, ReleaseInfo release)
        {
            if (!string.Equals(item.SourceTitle, release.Title, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(item.Indexer) && !string.IsNullOrWhiteSpace(release.Indexer) &&
                !item.Indexer.Equals(release.Indexer, StringComparison.InvariantCultureIgnoreCase))
            {
                return false;
            }

            if (!item.PublishedDate.HasValue)
            {
                return true;
            }

            var difference = Utc(item.PublishedDate.Value) - Utc(release.PublishDate);
            return difference.Duration() <= PublishDateTolerance;
        }

        private static string? Value(IReadOnlyDictionary<string, string> data, string key) =>
            data.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

        private static DateTime? ParseDate(string? value) =>
            DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date)
                ? date
                : null;

        // Lidarr stores UTC; a value read back from the database may come back Unspecified.
        private static DateTime Utc(DateTime value) => value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : value;
    }
}
