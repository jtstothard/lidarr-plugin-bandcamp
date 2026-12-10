using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using NzbDrone.Core.Blocklisting;
using NzbDrone.Core.Download;
using NzbDrone.Core.Download.Clients.Bandcamp;
using NzbDrone.Core.Parser.Model;

namespace NzbDrone.Core.Indexers
{
    /// <summary>
    /// Lidarr only blocklists releases of a protocol that has an <see cref="IBlocklistForProtocol"/>;
    /// it ships one for torrent and usenet. Without this one a failed grab of an emailed free download
    /// (an expired link, say) would be offered and grabbed again on every RSS sync.
    ///
    /// It only ever blocks emailed claims (<c>from=email</c> or <c>from=code</c> links from the email
    /// indexer). Purchases, collection items and search results behave as they did before: a failed grab
    /// is retried, never blocklisted, since most of their failures are network errors, 5xx answers or
    /// challenges that pass. Once a protocol has an <see cref="IBlocklistForProtocol"/> Lidarr writes a
    /// row for every failure of it; rows for anything but an emailed claim carry no publish date, say in
    /// their message that they block nothing, and never match.
    ///
    /// An emailed claim matches by exact title, indexer and publish date. The publish date is the
    /// email's own Date (whole seconds), so a later claim of the same album is a different release.
    /// </summary>
    public class BandcampBlocklist : IBlocklistForProtocol
    {
        /// <summary>
        /// How far apart two publish dates may be and still name the same claim. Lidarr stores the grab's
        /// publish date to the second, and an email's Date is exact, so this only absorbs that rounding.
        /// </summary>
        internal static readonly TimeSpan PublishDateTolerance = TimeSpan.FromSeconds(1);

        internal const string NotBlockingNote =
            "Not blocklisted: Bandcamp only blocklists emailed free downloads; purchases and search results are retried. ";

        private readonly IBlocklistRepository _blocklistRepository;

        public BandcampBlocklist(IBlocklistRepository blocklistRepository)
        {
            _blocklistRepository = blocklistRepository;
        }

        public string Protocol => nameof(BandcampDownloadProtocol);

        public bool IsBlocklisted(int artistId, ReleaseInfo release)
        {
            if (!IsEmailedClaim(release.DownloadUrl))
            {
                return false;
            }

            return _blocklistRepository.BlocklistedByTitle(artistId, release.Title)
                .Where(b => b.Protocol == Protocol)
                .Any(b => SameRelease(b, release));
        }

        public Blocklist GetBlocklist(DownloadFailedEvent message)
        {
            // Grab history is stored as JSON with camelCase keys; read it without caring about case.
            var data = new Dictionary<string, string>(message.Data ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase);
            var emailed = IsEmailedClaim(Value(data, "downloadUrl"));

            return new Blocklist
            {
                ArtistId = message.ArtistId,
                AlbumIds = message.AlbumIds,
                SourceTitle = message.SourceTitle,
                Quality = message.Quality,
                Date = DateTime.UtcNow,

                // Without a publish date a row never matches (see SameRelease).
                PublishedDate = emailed ? ParseDate(Value(data, "publishedDate")) : null,
                Size = long.TryParse(Value(data, "size"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var size) ? size : null,
                Indexer = Value(data, "indexer"),
                Protocol = Value(data, "protocol") ?? Protocol,
                Message = emailed ? message.Message : NotBlockingNote + message.Message
            };
        }

        private static bool IsEmailedClaim(string? downloadUrl) =>
            !string.IsNullOrWhiteSpace(downloadUrl) && BandcampDownloadLink.IsEmailedClaim(BandcampDownloadLink.Normalize(downloadUrl));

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

            // A row with no publish date cannot say which claim failed, so it blocks none.
            if (!item.PublishedDate.HasValue)
            {
                return false;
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
