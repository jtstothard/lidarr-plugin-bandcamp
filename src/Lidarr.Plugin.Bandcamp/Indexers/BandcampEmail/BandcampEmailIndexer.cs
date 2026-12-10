using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using FluentValidation.Results;
using NLog;
using NzbDrone.Common.Http;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Download.Clients.Bandcamp;
using NzbDrone.Core.Indexers.Bandcamp;
using NzbDrone.Core.IndexerSearch.Definitions;
using NzbDrone.Core.Parser;
using NzbDrone.Core.Parser.Model;

namespace NzbDrone.Core.Indexers.BandcampEmail
{
    /// <summary>
    /// Opt-in RSS indexer that turns Bandcamp's "Your download from …" emails into releases (#75).
    ///
    /// The fan claims a free or $0 release in their own browser, typing their own address; Bandcamp
    /// emails the download link. On each RSS sync this indexer reads the mailbox over IMAP, read-only,
    /// and offers each emailed link to Lidarr. Grabs go to the Bandcamp download client, which handles
    /// emailed links through the account session.
    ///
    /// Bandcamp is contacted only for one anonymous read of each new email's download page (for the
    /// real artist and title: label emails name the label), capped per sync, remembered for the
    /// process lifetime, and paused after a challenge. The plugin never submits an email address and
    /// never touches checkout.
    /// </summary>
    public class BandcampEmailIndexer : HttpIndexerBase<BandcampEmailIndexerSettings>
    {
        /// <summary>The most recent matching messages looked at per sync.</summary>
        internal const int MaxMessagesPerSync = 100;

        private readonly BandcampApiClient _apiClient;
        private readonly IBandcampMailboxReader _mailbox;
        private readonly IBandcampEmailReleaseCache _cache;

        public override string Name => "Bandcamp Email";
        public override string Protocol => nameof(BandcampDownloadProtocol);
        public override bool SupportsRss => true;
        public override bool SupportsSearch => false;
        public override int PageSize => 0;

        public BandcampEmailIndexer(IHttpClient httpClient,
                                    BandcampApiClient apiClient,
                                    IBandcampMailboxReader mailbox,
                                    IBandcampEmailReleaseCache cache,
                                    IIndexerStatusService indexerStatusService,
                                    IConfigService configService,
                                    IParsingService parsingService,
                                    Logger logger)
            : base(httpClient, indexerStatusService, configService, parsingService, logger)
        {
            _apiClient = apiClient;
            _mailbox = mailbox;
            _cache = cache;
        }

        // The mailbox is not an HTTP feed: these exist only to satisfy HttpIndexerBase.
        public override IIndexerRequestGenerator GetRequestGenerator() => new NoRequests();

        public override IParseIndexerResponse GetParser() => new NoReleases();

        public override Task<IList<ReleaseInfo>> Fetch(AlbumSearchCriteria searchCriteria) =>
            Task.FromResult<IList<ReleaseInfo>>(Array.Empty<ReleaseInfo>());

        public override Task<IList<ReleaseInfo>> Fetch(ArtistSearchCriteria searchCriteria) =>
            Task.FromResult<IList<ReleaseInfo>>(Array.Empty<ReleaseInfo>());

        public override async Task<IList<ReleaseInfo>> FetchRecent()
        {
            BandcampMailboxReadResult mail;
            try
            {
                mail = await _mailbox.ReadDownloadEmailsAsync(BuildQuery(DateTime.UtcNow)).ConfigureAwait(false);
            }
            catch (BandcampMailboxException ex)
            {
                // Marks the indexer failing so Lidarr backs off and shows it on System → Status.
                _indexerStatusService.RecordFailure(Definition.Id);
                _logger.Warn("Bandcamp email: could not read the mailbox. {0}", ex.Message);
                return Array.Empty<ReleaseInfo>();
            }

            var releases = await BuildReleasesAsync(mail.Emails, DateTime.UtcNow).ConfigureAwait(false);
            _indexerStatusService.RecordSuccess(Definition.Id);

            return CleanupReleases(releases, isRecent: true);
        }

        protected override async Task<ValidationFailure> TestConnection()
        {
            try
            {
                var matches = await _mailbox.TestAsync(BuildQuery(DateTime.UtcNow)).ConfigureAwait(false);
                _logger.Debug("Bandcamp email: mailbox test passed; {0} Bandcamp download email(s) in the look-back window", matches);
                return default!;
            }
            catch (BandcampMailboxException ex)
            {
                var field = ex.Problem switch
                {
                    BandcampMailboxProblem.Authentication => nameof(BandcampEmailIndexerSettings.Password),
                    BandcampMailboxProblem.FolderNotFound => nameof(BandcampEmailIndexerSettings.Folder),
                    BandcampMailboxProblem.Connection or BandcampMailboxProblem.Tls => nameof(BandcampEmailIndexerSettings.Host),
                    _ => string.Empty
                };
                return new ValidationFailure(field, ex.Message);
            }
        }

        internal BandcampMailboxQuery BuildQuery(DateTime nowUtc) => new()
        {
            Host = Settings.Host,
            Port = Settings.Port,
            Security = Settings.SecurityMode,
            Username = Settings.Username,
            Password = Settings.Password,
            Folder = string.IsNullOrWhiteSpace(Settings.Folder) ? "INBOX" : Settings.Folder,
            SinceUtc = nowUtc.AddDays(-Math.Clamp(Settings.LookbackDays,
                BandcampEmailIndexerSettings.MinLookbackDays, BandcampEmailIndexerSettings.MaxLookbackDays)),
            MaxMessages = MaxMessagesPerSync
        };

        internal async Task<List<ReleaseInfo>> BuildReleasesAsync(IEnumerable<BandcampDownloadEmail> emails, DateTime nowUtc)
        {
            var releases = new List<ReleaseInfo>();
            var budget = Math.Clamp(Settings.PageReadsPerSync, 1, BandcampEmailIndexerSettings.MaxPageReadsPerSync);
            var reads = 0;
            var deferred = 0;

            foreach (var email in emails.GroupBy(e => e.PaymentKey).Select(g => g.First()))
            {
                var release = _cache.GetResolved(email.PaymentKey);
                if (release == null)
                {
                    var paused = _cache.PausedUntilUtc > nowUtc;
                    if (paused || reads >= budget || !_cache.CanAttempt(email.PaymentKey, nowUtc))
                    {
                        deferred++;
                        continue;
                    }

                    reads++;
                    release = await ReadPageAsync(email, nowUtc).ConfigureAwait(false);
                    if (release == null)
                    {
                        continue;
                    }
                }

                var info = ToReleaseInfo(email, release, Settings.FormatKey);
                if (info != null)
                {
                    releases.Add(info);
                }
            }

            _logger.Debug("Bandcamp email: {0} release(s), {1} download page read(s), {2} email(s) waiting for a later sync",
                releases.Count, reads, deferred);
            if (deferred > 0 && _cache.PausedUntilUtc > nowUtc)
            {
                _logger.Info("Bandcamp email: download page reads are paused until {0:u} after Bandcamp pushed back; {1} email(s) wait",
                    _cache.PausedUntilUtc, deferred);
            }

            return releases;
        }

        private async Task<BandcampEmailRelease?> ReadPageAsync(BandcampDownloadEmail email, DateTime nowUtc)
        {
            var label = DescribeForLog(email);
            try
            {
                var page = await _apiClient.GetEmailedDownloadPageAsync(email.Link).ConfigureAwait(false);
                var item = page?.DownloadItems.FirstOrDefault();
                if (item == null || string.IsNullOrWhiteSpace(item.Title))
                {
                    var retry = _cache.StoreFailure(email.PaymentKey, nowUtc, unusablePage: true);
                    _logger.Info("Bandcamp email: the download page for {0} had no release data (the link may have expired); next try after {1:u}",
                        label, retry);
                    return null;
                }

                var release = new BandcampEmailRelease
                {
                    // The page names the release's artist even when a label sent the email.
                    Artist = string.IsNullOrWhiteSpace(item.Artist) ? email.SenderName ?? string.Empty : item.Artist!,
                    Title = item.Title!,
                    FormatSizes = item.DownloadSizes
                        .Where(f => item.DownloadUrls.TryGetValue(f.Key, out var url) && !string.IsNullOrWhiteSpace(url))
                        .ToDictionary(f => f.Key, f => f.Value, StringComparer.OrdinalIgnoreCase)
                };

                if (string.IsNullOrWhiteSpace(release.Artist))
                {
                    var retry = _cache.StoreFailure(email.PaymentKey, nowUtc, unusablePage: true);
                    _logger.Info("Bandcamp email: the download page for {0} named no artist; next try after {1:u}", label, retry);
                    return null;
                }

                _cache.StoreResolved(email.PaymentKey, release);
                return release;
            }
            catch (BandcampPageUnavailableException ex) when (ex.Challenged)
            {
                var until = nowUtc + BandcampEmailReleaseCache.ChallengePause;
                _cache.Pause(until);
                _cache.StoreFailure(email.PaymentKey, nowUtc);
                _logger.Warn("Bandcamp email: {0} Page reads paused until {1:u}; nothing is retried before then", ex.Message, until);
                return null;
            }
            catch (Exception ex) when (ex is DownloadException or System.IO.IOException)
            {
                // Our own exception messages never carry URLs, cookies or bodies.
                var retry = _cache.StoreFailure(email.PaymentKey, nowUtc);
                _logger.Warn("Bandcamp email: could not read the download page for {0} ({1}); next try after {2:u}",
                    label, ex.Message, retry);
                return null;
            }
        }

        internal static ReleaseInfo? ToReleaseInfo(BandcampDownloadEmail email, BandcampEmailRelease release, string formatKey)
        {
            long size = 0;
            if (release.FormatSizes.Count > 0 && !release.FormatSizes.TryGetValue(formatKey, out size))
            {
                // Bandcamp lists every format on download pages; a missing one is not offered for this release.
                return null;
            }

            var artist = StripBrackets(BandcampIndexer.NormalizeReleaseComponent(release.Artist));
            var album = StripBrackets(BandcampIndexer.NormalizeAlbumTitle(artist, release.Title));
            if (artist.Length == 0 || album.Length == 0)
            {
                return null;
            }

            return new ReleaseInfo
            {
                Guid = $"bandcamp-email-{email.PaymentKey}-{formatKey}",
                Title = BandcampIndexer.BuildReleaseTitle(artist, album, BandcampIndexer.FormatLabel(formatKey, size, null)),
                Artist = artist,
                Album = album,
                PublishDate = email.ReceivedUtc,
                DownloadUrl = $"{email.Link}#format={Uri.EscapeDataString(formatKey)}",
                DownloadProtocol = nameof(BandcampDownloadProtocol),
                Codec = BandcampIndexer.CodecForFormat(formatKey),
                Container = BandcampIndexer.ContainerForFormat(formatKey),
                Size = size,
                Source = "bandcamp"
            };
        }

        /// <summary>
        /// Lidarr's title parser drops bracketed parts of an album name, so a title like
        /// "Blossom (Teenage Fire Remix)" would match no album. Brackets are reserved for the quality tags.
        /// </summary>
        internal static string StripBrackets(string value)
        {
            var stripped = Regex.Replace(value, @"[\(\)\[\]\{\}]", " ", RegexOptions.None, TimeSpan.FromSeconds(1));
            return Regex.Replace(stripped, @"\s+", " ", RegexOptions.None, TimeSpan.FromSeconds(1)).Trim();
        }

        private static string DescribeForLog(BandcampDownloadEmail email) =>
            email.EmailTitle != null ? $"'{email.EmailTitle}' ({email.PaymentKey})" : email.PaymentKey;

        private sealed class NoRequests : IIndexerRequestGenerator
        {
            public IndexerPageableRequestChain GetRecentRequests() => new();
            public IndexerPageableRequestChain GetSearchRequests(AlbumSearchCriteria searchCriteria) => new();
            public IndexerPageableRequestChain GetSearchRequests(ArtistSearchCriteria searchCriteria) => new();
        }

        private sealed class NoReleases : IParseIndexerResponse
        {
            public IList<ReleaseInfo> ParseResponse(IndexerResponse indexerResponse) => Array.Empty<ReleaseInfo>();
        }
    }
}
