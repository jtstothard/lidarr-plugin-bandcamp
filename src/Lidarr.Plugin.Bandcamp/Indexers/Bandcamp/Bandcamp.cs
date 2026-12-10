using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using FluentValidation.Results;
using NLog;
using NzbDrone.Common.Extensions;
using NzbDrone.Common.Http;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Download.Clients.Bandcamp;
using NzbDrone.Core.Download.Clients.Bandcamp.Session;
using NzbDrone.Core.IndexerSearch.Definitions;
using NzbDrone.Core.Parser;
using NzbDrone.Core.Parser.Model;

namespace NzbDrone.Core.Indexers.Bandcamp
{
    /// <summary>
    /// Lidarr indexer for Bandcamp.
    ///
    /// Bandcamp's public catalog search can return albums the configured account
    /// cannot download. To avoid unfulfillable releases, search results are built
    /// from the authenticated fan collection and its redownload URLs, mirroring
    /// bandcampsync's load_purchases flow. Public search should only be added as a
    /// fallback when we can prove a result has a downloadable URL.
    /// </summary>
    public class BandcampIndexer : HttpIndexerBase<BandcampIndexerSettings>
    {
        private readonly BandcampApiClient _apiClient;
        private readonly IIndexerRepository? _repository;
        private readonly IBandcampSessionProviderRegistry? _sessionProviders;

        public override string Name => "Bandcamp";
        public override string Protocol => nameof(BandcampDownloadProtocol);
        public override bool SupportsRss => false;
        public override bool SupportsSearch => true;
        public override int PageSize => 50;
        public override TimeSpan RateLimit => TimeSpan.FromSeconds(2);

        public BandcampIndexer(IHttpClient httpClient,
                               BandcampApiClient apiClient,
                               IIndexerStatusService indexerStatusService,
                               IConfigService configService,
                               IParsingService parsingService,
                               Logger logger,
                               IBandcampSessionProviderRegistry? sessionProviders = null,
                               IIndexerRepository? repository = null)
            : base(httpClient, indexerStatusService, configService, parsingService, logger)
        {
            _repository = repository;
            _apiClient = apiClient;
            _sessionProviders = sessionProviders;
        }

        // Host-authenticated POST action. Never follows Shared Authentication to clear an owner.
        public override object RequestAction(string action, IDictionary<string, string> query)
        {
            if (action != "clearLocalCredentials") return base.RequestAction(action, query);
            try
            {
                var definition = Definition.Id > 0 ? _repository?.Find(Definition.Id) : null;
                if (definition?.Implementation != nameof(BandcampIndexer) || definition.Settings is not BandcampIndexerSettings current)
                    return new { Success = false, Problem = "ConfigurationMissing" };
                var candidate = new BandcampIndexerSettings { Cookies = string.Empty, BaseUrl = current.BaseUrl,
                    AuthConfiguration = current.AuthConfiguration, EarlyReleaseLimit = current.EarlyReleaseLimit };
                _repository!.SetFields(new IndexerDefinition { Id = Definition.Id, Settings = candidate }, d => d.Settings);
                return new { Success = true, Message = "Clears only this plugin definition's local cookie; does not revoke Bandcamp server sessions or erase backups, browser sessions or other definitions." };
            }
            catch (Exception) { return new { Success = false, Problem = "StorageFailure" }; }
        }

        public override IIndexerRequestGenerator GetRequestGenerator()
        {
            return new BandcampRequestGenerator(Settings, _logger);
        }

        public override IParseIndexerResponse GetParser()
        {
            return new BandcampParser(Settings, _logger);
        }

        public override Task<IList<ReleaseInfo>> FetchRecent()
        {
            return Task.FromResult<IList<ReleaseInfo>>(Array.Empty<ReleaseInfo>());
        }

        public override async Task<IList<ReleaseInfo>> Fetch(AlbumSearchCriteria searchCriteria)
        {
            if (!SupportsSearch)
            {
                return Array.Empty<ReleaseInfo>();
            }

            var releases = await FetchCollectionReleases(searchCriteria).ConfigureAwait(false);

            return CleanupReleases(releases);
        }

        public override async Task<IList<ReleaseInfo>> Fetch(ArtistSearchCriteria searchCriteria)
        {
            if (!SupportsSearch)
            {
                return Array.Empty<ReleaseInfo>();
            }

            var releases = await FetchCollectionReleases(
                searchCriteria.CleanArtistQuery,
                null).ConfigureAwait(false);

            return CleanupReleases(releases);
        }

        /// <summary>
        /// Bandcamp is search-only and intentionally has no RSS/recent feed.
        /// Validate by proving the configured identity cookie can load at least one
        /// downloadable collection item instead of probing a nonexistent RSS URL.
        /// </summary>
        protected override async Task<ValidationFailure> TestConnection()
        {
            if (Settings.Cookies.IsNullOrWhiteSpace() && string.IsNullOrWhiteSpace(Settings.AuthConfiguration))
            {
                return new ValidationFailure("Cookies", "Bandcamp identity cookie is required for search.");
            }

            try
            {
                var session = await GetSessionAsync(true).ConfigureAwait(false);
                if (session == null)
                {
                    return new ValidationFailure("Cookies", "Could not verify Bandcamp identity cookie.");
                }

                using var observation = _apiClient.ObserveSession(session);
                var collection = await _apiClient.GetDownloadableCollectionAsync(session.Cookies, session.FanId, maxPages: 1)
                    .ConfigureAwait(false);

                if (collection.Empty())
                {
                    return new ValidationFailure(string.Empty, "Bandcamp authentication worked, but no downloadable purchases were found in the collection.");
                }

                _logger.Debug("Bandcamp indexer: Collection test passed with {0} downloadable item(s)", collection.Count);
                return default!;
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, "Bandcamp indexer collection test failed");
                return new ValidationFailure(string.IsNullOrWhiteSpace(Settings.AuthConfiguration) ? string.Empty : nameof(BandcampIndexerSettings.AuthConfiguration),
                    "Unable to connect to Bandcamp indexer. " + ex.Message);
            }
        }

        private async Task<BandcampSession?> GetSessionAsync(bool force = false)
        {
            if (!string.IsNullOrWhiteSpace(Settings.AuthConfiguration))
            {
                var provider = _sessionProviders?.GetNamed(Settings.AuthConfiguration);
                if (provider == null)
                {
                    throw new InvalidOperationException(BandcampSessionProblem.ConfigurationMissing.Description);
                }

                var session = force ? await provider.RenewAsync().ConfigureAwait(false)
                    : await provider.GetSessionAsync().ConfigureAwait(false);
                if (session == null)
                {
                    throw new InvalidOperationException(provider.State.Description);
                }

                return session;
            }

            var cookies = Settings.Cookies;
            var fanId = await _apiClient.ResolveFanIdAsync(cookies).ConfigureAwait(false);
            return fanId.HasValue ? new BandcampSession(cookies, fanId.Value) : null;
        }

        private async Task<List<ReleaseInfo>> FetchCollectionReleases(AlbumSearchCriteria searchCriteria)
        {
            var results = new List<ReleaseInfo>();
            var session = await GetSessionAsync().ConfigureAwait(false);
            if (session == null)
            {
                _logger.Debug("Bandcamp indexer: Cannot search collection because fan_id could not be resolved");
                return results;
            }

            using var observation = _apiClient.ObserveSession(session);
            var collection = await _apiClient.GetDownloadableCollectionAsync(session.Cookies, session.FanId)
                .ConfigureAwait(false);

            // Extract expected track counts from search criteria for release specificity
            var expectedTrackCounts = ExtractExpectedTrackCounts(searchCriteria);

            var matches = collection
                .Where(item => MatchesSearch(item, searchCriteria, expectedTrackCounts))
                .GroupBy(GetCollectionIdentity, StringComparer.OrdinalIgnoreCase)
                .Select(group => group
                    .OrderByDescending(item => !string.IsNullOrWhiteSpace(item.DownloadPageUrl))
                    .ThenByDescending(item => item.ItemId)
                    .First())
                .ToList();

            _logger.Debug("Bandcamp indexer: {0} unique downloadable collection item(s) matched query", matches.Count);

            foreach (var item in matches)
            {
                var releases = await BuildReleaseInfosForCollectionItem(item, session.Cookies, expectedTrackCounts).ConfigureAwait(false);
                foreach (var release in releases)
                {
                    if (results.All(existing => !string.Equals(existing.Guid, release.Guid, StringComparison.OrdinalIgnoreCase)))
                    {
                        results.Add(release);
                    }
                }
            }

            return results;
        }

        private async Task<List<ReleaseInfo>> FetchCollectionReleases(string artistQuery, string? albumQuery)
        {
            var results = new List<ReleaseInfo>();
            var session = await GetSessionAsync().ConfigureAwait(false);
            if (session == null)
            {
                _logger.Debug("Bandcamp indexer: Cannot search collection because fan_id could not be resolved");
                return results;
            }

            using var observation = _apiClient.ObserveSession(session);
            var collection = await _apiClient.GetDownloadableCollectionAsync(session.Cookies, session.FanId)
                .ConfigureAwait(false);

            var matches = collection
                .Where(item => MatchesSearch(item, artistQuery, albumQuery))
                .GroupBy(GetCollectionIdentity, StringComparer.OrdinalIgnoreCase)
                .Select(group => group
                    .OrderByDescending(item => !string.IsNullOrWhiteSpace(item.DownloadPageUrl))
                    .ThenByDescending(item => item.ItemId)
                    .First())
                .ToList();

            _logger.Debug("Bandcamp indexer: {0} unique downloadable collection item(s) matched query", matches.Count);

            foreach (var item in matches)
            {
                var releases = await BuildReleaseInfosForCollectionItem(item, session.Cookies).ConfigureAwait(false);
                foreach (var release in releases)
                {
                    if (results.All(existing => !string.Equals(existing.Guid, release.Guid, StringComparison.OrdinalIgnoreCase)))
                    {
                        results.Add(release);
                    }
                }
            }

            return results;
        }

        private async Task<List<ReleaseInfo>> BuildReleaseInfosForCollectionItem(BandcampCollectionItem item, string cookies, HashSet<int>? expectedTrackCounts = null)
        {
            var releases = new List<ReleaseInfo>();

            if (string.IsNullOrWhiteSpace(item.DownloadPageUrl) || string.IsNullOrWhiteSpace(item.ItemUrl))
            {
                return releases;
            }

            var pageData = await _apiClient.GetDownloadPageDataAsync(cookies, item.DownloadPageUrl!)
                .ConfigureAwait(false);
            var albumDurationSeconds = await _apiClient.GetAlbumDurationSecondsAsync(cookies, item.ItemUrl!)
                .ConfigureAwait(false);

            if (pageData == null)
            {
                return releases;
            }

            var downloadItem = pageData.DownloadItems.FirstOrDefault(i => i.ItemId == item.ItemId) ??
                pageData.DownloadItems.FirstOrDefault();

            if (downloadItem == null)
            {
                return releases;
            }

            foreach (var format in downloadItem.DownloadUrls)
            {
                if (string.IsNullOrWhiteSpace(format.Value))
                {
                    continue;
                }

                if (!downloadItem.DownloadSizes.TryGetValue(format.Key, out var size) || size <= 0)
                {
                    _logger.Debug("Bandcamp indexer: Skipping {0} / {1} format {2} because no positive size was provided",
                        item.BandName, item.Title, format.Key);
                    continue;
                }

                releases.Add(ToReleaseInfo(item, format.Key, size, albumDurationSeconds, expectedTrackCounts, downloadItem.DownloadSizes));
            }

            return releases;
        }

        private ReleaseInfo ToReleaseInfo(BandcampCollectionItem item, string formatKey, long size, double? albumDurationSeconds, HashSet<int>? expectedTrackCounts = null,
            IReadOnlyDictionary<string, long>? formatSizes = null)
        {
            var artistName = item.BandName ?? "Unknown Artist";
            var albumTitle = item.Title ?? "Unknown Album";
            var formatLabel = FormatLabel(formatKey, size, albumDurationSeconds, formatSizes);
            var title = BuildReleaseTitle(artistName, albumTitle, formatLabel, item.TrackCount, expectedTrackCounts);
            var publishDate = ParsePublishDate(item.ReleaseDate);
            var downloadUrl = AddFormatFragment(item.DownloadPageUrl!, formatKey);

            return new ReleaseInfo
            {
                Guid = $"bandcamp-{item.ItemUrl}-{formatKey}",
                Title = title,
                Artist = NormalizeReleaseComponent(artistName),
                Album = NormalizeAlbumTitle(artistName, albumTitle),
                PublishDate = publishDate,
                InfoUrl = item.ItemUrl!,
                DownloadUrl = downloadUrl,
                DownloadProtocol = nameof(BandcampDownloadProtocol),
                Codec = CodecForFormat(formatKey),
                Container = ContainerForFormat(formatKey),
                Size = size,
                Source = "bandcamp"
            };
        }

        private static string GetCollectionIdentity(BandcampCollectionItem item)
        {
            if (!string.IsNullOrWhiteSpace(item.ItemUrl))
            {
                return item.ItemUrl!;
            }

            if (!string.IsNullOrWhiteSpace(item.DownloadPageUrl))
            {
                return item.DownloadPageUrl!;
            }

            return $"{item.ItemType}:{item.ItemId}";
        }

        /// <summary>
        /// Extract expected track counts from AlbumSearchCriteria for release specificity.
        /// Returns null if track count information is not available.
        /// </summary>
        private static HashSet<int>? ExtractExpectedTrackCounts(AlbumSearchCriteria searchCriteria)
        {
            if (searchCriteria.Albums == null || searchCriteria.Albums.Count == 0)
            {
                return null;
            }

            var trackCounts = new HashSet<int>();
            foreach (var album in searchCriteria.Albums)
            {
                if (album.AlbumReleases?.Value != null)
                {
                    foreach (var release in album.AlbumReleases.Value)
                    {
                        if (release.TrackCount > 0)
                        {
                            trackCounts.Add(release.TrackCount);
                        }
                    }
                }
            }

            return trackCounts.Count > 0 ? trackCounts : null;
        }

        /// <summary>
        /// Matches collection items against search criteria with optional track count filtering.
        /// When expectedTrackCounts is provided, filters releases to only those matching the expected track count.
        /// </summary>
        private static bool MatchesSearch(BandcampCollectionItem item, AlbumSearchCriteria searchCriteria, HashSet<int>? expectedTrackCounts)
        {
            var artist = NormalizeQueryValue(item.BandName);
            var title = NormalizeQueryValue(item.Title);

            if (!ContainsQuery(artist, searchCriteria.CleanArtistQuery))
            {
                return false;
            }

            if (!searchCriteria.CleanAlbumQuery.IsNullOrWhiteSpace())
            {
                if (!ContainsQuery(title, searchCriteria.CleanAlbumQuery!))
                {
                    return false;
                }
            }

            // Filter by track count if we have expected track counts
            if (expectedTrackCounts != null && expectedTrackCounts.Count > 0)
            {
                if (item.TrackCount > 0 && !expectedTrackCounts.Contains(item.TrackCount))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool MatchesSearch(BandcampCollectionItem item, string artistQuery, string? albumQuery)
        {
            var artist = NormalizeQueryValue(item.BandName);
            var title = NormalizeQueryValue(item.Title);

            if (!ContainsQuery(artist, artistQuery))
            {
                return false;
            }

            return albumQuery.IsNullOrWhiteSpace() || ContainsQuery(title, albumQuery!);
        }

        private static string NormalizeQueryValue(string? value)
        {
            return value.IsNullOrWhiteSpace() ? string.Empty : SearchCriteriaBase.GetQueryTitle(value!);
        }

        private static bool ContainsQuery(string value, string query)
        {
            if (query.IsNullOrWhiteSpace())
            {
                return true;
            }

            return value.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                   query.Contains(value, StringComparison.OrdinalIgnoreCase);
        }

        private static DateTime ParsePublishDate(string? releaseDate)
        {
            if (!releaseDate.IsNullOrWhiteSpace() &&
                DateTime.TryParse(releaseDate, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
            {
                return parsed.ToUniversalTime();
            }

            return DateTime.UtcNow;
        }

        private static string AddFormatFragment(string downloadPageUrl, string formatKey)
        {
            var separator = downloadPageUrl.Contains('#') ? "&" : "#";
            return $"{downloadPageUrl}{separator}format={Uri.EscapeDataString(formatKey)}";
        }

        internal static string BuildReleaseTitle(string? artistName, string? albumTitle, string formatLabel, int trackCount = 0, HashSet<int>? expectedTrackCounts = null)
        {
            var normalizedArtist = NormalizeReleaseComponent(artistName);
            var normalizedAlbum = NormalizeAlbumTitle(normalizedArtist, albumTitle);
            var baseTitle = $"{normalizedArtist} - {normalizedAlbum}";

            // Append track count for observability when we have it
            if (trackCount > 0)
            {
                baseTitle += $" [{trackCount} tracks]";
            }

            // Add WEB for custom format matching - Bandcamp is a web source
            // This ensures releases match WEB custom format requirements in quality profiles
            return $"{baseTitle} [WEB] [{formatLabel}]";
        }

        internal static string NormalizeAlbumTitle(string? artistName, string? albumTitle)
        {
            var normalizedArtist = NormalizeReleaseComponent(artistName);
            var normalizedAlbum = NormalizeReleaseComponent(albumTitle);

            normalizedAlbum = StripDuplicateArtistPrefix(normalizedAlbum, normalizedArtist);
            normalizedAlbum = StripTrailingReleaseTypeSuffix(normalizedAlbum);

            return normalizedAlbum;
        }

        internal static string NormalizeReleaseComponent(string? value)
        {
            if (value.IsNullOrWhiteSpace())
            {
                return string.Empty;
            }

            value = value!
                .Replace('“', '"')
                .Replace('”', '"')
                .Replace('‘', '\'')
                .Replace('’', '\'');

            value = Regex.Replace(value.Trim(), @"\s+", " ");

            if (value.Length >= 2)
            {
                if ((value[0] == '"' && value[^1] == '"') ||
                    (value[0] == '\'' && value[^1] == '\''))
                {
                    value = value[1..^1].Trim();
                }
            }

            return value;
        }

        private static string StripDuplicateArtistPrefix(string albumTitle, string artistName)
        {
            if (artistName.IsNullOrWhiteSpace() || albumTitle.IsNullOrWhiteSpace())
            {
                return albumTitle;
            }

            var prefix = artistName + " - ";
            while (albumTitle.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                albumTitle = albumTitle[prefix.Length..].TrimStart();
            }

            return albumTitle;
        }

        private static string StripTrailingReleaseTypeSuffix(string albumTitle)
        {
            if (albumTitle.IsNullOrWhiteSpace())
            {
                return albumTitle;
            }

            string[] suffixes =
            {
                " - Single",
                " - EP",
                " - LP",
                " - Digital Album",
                " (Single)",
                " (EP)",
                " (LP)",
                " [Single]",
                " [EP]",
                " [LP]"
            };

            var changed = true;
            while (changed)
            {
                changed = false;

                foreach (var suffix in suffixes)
                {
                    if (!albumTitle.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    albumTitle = albumTitle[..^suffix.Length].TrimEnd();
                    changed = true;
                    break;
                }
            }

            return albumTitle;
        }

        /// <summary>The Vorbis label when no bitrate can be worked out; Lidarr parses it as Unknown quality.</summary>
        internal const string UnknownVorbisLabel = "OGG Vorbis";

        /// <summary>
        /// The quality tag in a release title, chosen so Lidarr's <c>QualityParser</c> reads the right
        /// quality: AIFF is uncompressed PCM (Lidarr's WAV quality; a bare "AIFF" would fall through to
        /// the [WEB] default of MP3-320), and Vorbis needs a bitrate, from the album duration or, without
        /// one, estimated against the constant-bitrate MP3 320 download of the same release.
        /// </summary>
        internal static string FormatLabel(string formatKey, long size, double? albumDurationSeconds, IReadOnlyDictionary<string, long>? formatSizes = null)
        {
            return formatKey switch
            {
                "mp3-v0" => "MP3 VBR V0",
                "mp3-320" => "MP3 320",
                "vorbis" or "ogg-vorbis" => InferVorbisLabel(size, albumDurationSeconds ?? DurationFromMp3320(formatSizes)),
                "aac-hi" => "AAC",
                "aiff-lossless" or "aiff" => "AIFF PCM",
                _ => formatKey.Replace('-', ' ').ToUpperInvariant()
            };
        }

        private static double? DurationFromMp3320(IReadOnlyDictionary<string, long>? formatSizes)
        {
            return formatSizes != null && formatSizes.TryGetValue("mp3-320", out var bytes) && bytes > 0
                ? bytes * 8d / 320_000d
                : null;
        }

        private static string InferVorbisLabel(long sizeBytes, double? albumDurationSeconds)
        {
            var bitrate = InferBitrateKbps(sizeBytes, albumDurationSeconds);
            if (bitrate is null or < 64 or > 1000)
            {
                return UnknownVorbisLabel;
            }

            return bitrate.Value switch
            {
                < 176 => "Vorbis Q5",
                < 208 => "Vorbis Q6",
                < 240 => "Vorbis Q7",
                < 288 => "Vorbis Q8",
                < 410 => "Vorbis Q9",
                _ => "Vorbis Q10"
            };
        }

        private static int? InferBitrateKbps(long sizeBytes, double? durationSeconds)
        {
            if (durationSeconds == null || durationSeconds <= 0 || sizeBytes <= 0)
            {
                return null;
            }

            return (int)Math.Round((sizeBytes * 8d) / durationSeconds.Value / 1000d);
        }

        internal static string CodecForFormat(string formatKey)
        {
            return formatKey switch
            {
                "flac" => "FLAC",
                "alac" => "ALAC",
                "wav" => "WAV",
                "aiff" or "aiff-lossless" => "AIFF",
                "mp3-v0" or "mp3-320" => "MP3",
                "vorbis" or "ogg-vorbis" => "OGG",
                "aac-hi" => "AAC",
                _ => string.Empty
            };
        }

        internal static string ContainerForFormat(string formatKey)
        {
            return formatKey switch
            {
                "flac" => "FLAC",
                "alac" => "ALAC",
                "wav" => "WAV",
                "aiff" or "aiff-lossless" => "AIFF",
                "mp3-v0" or "mp3-320" => "MP3",
                "vorbis" or "ogg-vorbis" => "OGG",
                "aac-hi" => "M4A",
                _ => string.Empty
            };
        }
    }
}
