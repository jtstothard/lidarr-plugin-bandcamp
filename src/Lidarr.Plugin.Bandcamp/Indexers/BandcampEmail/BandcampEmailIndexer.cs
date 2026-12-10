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
using NzbDrone.Core.Download.Clients.Bandcamp.Session;
using NzbDrone.Core.Http.Bandcamp;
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
    /// emailed links through the account session. A failed grab is blocklisted through
    /// <see cref="BandcampBlocklist"/>, so it is not grabbed again on the next sync.
    ///
    /// Bandcamp is contacted only for one anonymous read of each new email's download page (for the
    /// real artist and title: label emails name the label). Reads are capped per sync and shared by
    /// overlapping syncs, never run twice at once for one claim, remembered for the process lifetime,
    /// paused after a challenge or 429 (and while any account session waits out a rate limit), and
    /// given up after repeated unusable pages (no release data, or HTTP 403, 404 or 410). The plugin never submits an email address and never
    /// touches checkout.
    /// </summary>
    public class BandcampEmailIndexer : HttpIndexerBase<BandcampEmailIndexerSettings>
    {
        /// <summary>The most recent matching messages looked at per sync.</summary>
        internal const int MaxMessagesPerSync = 100;

        /// <summary>The shortest pause honoured from a Retry-After header.</summary>
        internal static readonly TimeSpan MinRetryAfterPause = TimeSpan.FromMinutes(1);

        private readonly BandcampApiClient _apiClient;
        private readonly IBandcampMailboxReader _mailbox;
        private readonly IBandcampEmailReleaseCache _cache;
        private readonly IBandcampSessionProviderRegistry? _sessions;

        public override string Name => "Bandcamp Email";
        public override string Protocol => nameof(BandcampDownloadProtocol);
        public override bool SupportsRss => true;
        public override bool SupportsSearch => false;
        public override int PageSize => 0;

        public BandcampEmailIndexer(IHttpClient httpClient,
                                    BandcampApiClient apiClient,
                                    IBandcampMailboxReader mailbox,
                                    IBandcampEmailReleaseCache cache,
                                    IBandcampSessionProviderRegistry sessions,
                                    IIndexerStatusService indexerStatusService,
                                    IConfigService configService,
                                    IParsingService parsingService,
                                    Logger logger)
            : base(httpClient, indexerStatusService, configService, parsingService, logger)
        {
            _apiClient = apiClient;
            _mailbox = mailbox;
            _cache = cache;
            _sessions = sessions;
        }

        /// <summary>Test seam for time.</summary>
        internal Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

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
                mail = await _mailbox.ReadDownloadEmailsAsync(BuildQuery(Clock())).ConfigureAwait(false);
            }
            catch (BandcampMailboxException ex)
            {
                // Marks the indexer failing so Lidarr backs off and shows it on System → Status.
                _indexerStatusService.RecordFailure(Definition.Id);
                _logger.Warn("Bandcamp email: could not read the mailbox. {0}", ex.Message);
                return Array.Empty<ReleaseInfo>();
            }

            var releases = await BuildReleasesAsync(mail.Emails, Clock()).ConfigureAwait(false);
            _indexerStatusService.RecordSuccess(Definition.Id);

            return CleanupReleases(releases, isRecent: true);
        }

        protected override async Task<ValidationFailure> TestConnection()
        {
            try
            {
                var matches = await _mailbox.TestAsync(BuildQuery(Clock())).ConfigureAwait(false);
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
            OnlyFlagged = Settings.OnlyFlagged,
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
            var givenUp = 0;

            foreach (var email in emails.GroupBy(e => e.PaymentKey).Select(g => g.First()))
            {
                var release = _cache.GetResolved(email.PaymentKey);
                if (release == null)
                {
                    if (_cache.IsGivenUp(email.PaymentKey))
                    {
                        givenUp++;
                        continue;
                    }

                    if (PausedUntil(nowUtc) != null || !_cache.CanAttempt(email.PaymentKey, nowUtc) ||
                        !_cache.TryBeginRead(email.PaymentKey))
                    {
                        deferred++;
                        continue;
                    }

                    try
                    {
                        // Another sync may have finished this claim between the first look and the guard:
                        // resolved it, or failed it (backed off, given up or paused). Look again under the guard.
                        release = _cache.GetResolved(email.PaymentKey);
                        if (release == null)
                        {
                            if (_cache.IsGivenUp(email.PaymentKey) || !_cache.CanAttempt(email.PaymentKey, nowUtc) ||
                                PausedUntil(nowUtc) != null)
                            {
                                deferred++;
                                continue;
                            }

                            if (!_cache.TryTakeRead(nowUtc, budget))
                            {
                                deferred++;
                                continue;
                            }

                            reads++;
                            release = await ReadPageAsync(email, nowUtc).ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        _cache.EndRead(email.PaymentKey);
                    }

                    if (release == null)
                    {
                        continue;
                    }
                }

                var info = TryBuildRelease(email, release, Settings.FormatKey, out var skipReason);
                if (info != null)
                {
                    releases.Add(info);
                    continue;
                }

                var label = DescribeForLog(email);
                if (_cache.FirstReport(email.PaymentKey, skipReason!))
                {
                    _logger.Info("Bandcamp email: not offering {0}: {1}", label, skipReason);
                }
                else
                {
                    _logger.Debug("Bandcamp email: still not offering {0}: {1}", label, skipReason);
                }
            }

            _logger.Debug("Bandcamp email: {0} release(s), {1} download page read(s), {2} email(s) waiting for a later sync, {3} given up",
                releases.Count, reads, deferred, givenUp);
            if (deferred > 0 && PausedUntil(nowUtc) is { } until)
            {
                _logger.Info("Bandcamp email: download page reads are paused until {0:u} after Bandcamp pushed back; {1} email(s) wait",
                    until, deferred);
            }

            return releases;
        }

        /// <summary>When page reads may resume: after this indexer's own pause and any account session's rate limit.</summary>
        private DateTime? PausedUntil(DateTime nowUtc)
        {
            var paused = _cache.PausedUntilUtc;
            DateTime? limited = null;
            try
            {
                limited = _sessions?.RateLimitedUntilUtc();
            }
            catch (Exception)
            {
                // The download client's state is advisory here; never fail a sync over it.
            }

            var until = paused > limited || limited == null ? paused : limited;
            return until > nowUtc ? until : null;
        }

        private async Task<BandcampEmailRelease?> ReadPageAsync(BandcampDownloadEmail email, DateTime nowUtc)
        {
            var label = DescribeForLog(email);
            try
            {
                // A pause that starts while this read waits for its rate-limit slot stops it before it is sent.
                using var backoff = _apiClient.ObserveBackoff(() => PausedUntil(Clock()) == null);
                var page = await _apiClient.GetEmailedDownloadPageAsync(email.Link).ConfigureAwait(false);
                var item = page?.DownloadItems.FirstOrDefault();
                if (item == null || string.IsNullOrWhiteSpace(item.Title))
                {
                    Unusable(email, nowUtc, label, "had no release data (the link may have expired)");
                    return null;
                }

                var release = new BandcampEmailRelease
                {
                    // The page names the release's artist even when a label sent the email.
                    Artist = string.IsNullOrWhiteSpace(item.Artist) ? email.SenderName ?? string.Empty : item.Artist!,
                    Title = item.Title!,

                    // Every format with a download URL is offered; a missing or unreadable size is 0.
                    FormatSizes = item.DownloadUrls
                        .Where(f => !string.IsNullOrWhiteSpace(f.Value))
                        .ToDictionary(f => f.Key, f => item.DownloadSizes.TryGetValue(f.Key, out var size) ? size : 0L, StringComparer.OrdinalIgnoreCase)
                };

                if (string.IsNullOrWhiteSpace(release.Artist))
                {
                    Unusable(email, nowUtc, label, "named no artist");
                    return null;
                }

                _cache.StoreResolved(email.PaymentKey, release);
                return release;
            }
            catch (BandcampRateLimitedException)
            {
                // Paused before the request was sent: not this claim's failure.
                _logger.Debug("Bandcamp email: page read for {0} held back by an active Bandcamp rate limit", label);
                return null;
            }
            catch (BandcampPageUnavailableException ex) when (ex.Challenged)
            {
                var until = ex.RetryAfter != null
                    ? Max(BandcampRetryAfter.UntilUtc(ex.RetryAfter, nowUtc), nowUtc + MinRetryAfterPause)
                    : nowUtc + BandcampEmailReleaseCache.ChallengePause;
                _cache.Pause(until);
                _cache.StoreFailure(email.PaymentKey, nowUtc);
                _logger.Warn("Bandcamp email: {0} Page reads paused until {1:u}; nothing is retried before then", ex.Message, until);
                return null;
            }
            catch (BandcampPageUnavailableException ex) when (ex.Gone)
            {
                // Refused or missing for this link only (an expired or revoked claim): counts toward giving up.
                Unusable(email, nowUtc, label, $"answered HTTP {ex.StatusCode}");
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

        private void Unusable(BandcampDownloadEmail email, DateTime nowUtc, string label, string what)
        {
            var retry = _cache.StoreFailure(email.PaymentKey, nowUtc, unusablePage: true);
            if (retry == DateTime.MaxValue)
            {
                _logger.Info("Bandcamp email: the download page for {0} {1}; {2} unusable reads, giving up on this email",
                    label, what, BandcampEmailReleaseCache.MaxUnusableReads);
            }
            else
            {
                _logger.Info("Bandcamp email: the download page for {0} {1}; next try after {2:u}", label, what, retry);
            }
        }

        internal static ReleaseInfo? ToReleaseInfo(BandcampDownloadEmail email, BandcampEmailRelease release, string formatKey) =>
            TryBuildRelease(email, release, formatKey, out _);

        internal static ReleaseInfo? TryBuildRelease(BandcampDownloadEmail email, BandcampEmailRelease release, string formatKey, out string? skipReason)
        {
            long size = 0;
            if (release.FormatSizes.Count > 0 && !release.FormatSizes.TryGetValue(formatKey, out size))
            {
                skipReason = $"Bandcamp does not offer it as {formatKey} (Format setting)";
                return null;
            }

            var formatLabel = BandcampIndexer.FormatLabel(formatKey, size, null, release.FormatSizes);
            if (formatLabel == BandcampIndexer.UnknownVorbisLabel)
            {
                skipReason = "the download page gives no sizes to tell the Ogg Vorbis quality from, so Lidarr could not rate it; pick another Format";
                return null;
            }

            var artist = StripBrackets(BandcampIndexer.NormalizeReleaseComponent(release.Artist));
            var album = StripBrackets(BandcampIndexer.NormalizeAlbumTitle(artist, release.Title));
            if (artist.Length == 0 || album.Length == 0)
            {
                // A name of nothing but brackets ("( )") parses in Lidarr as "(" and matches no album in any
                // form, so it is not offered; grab such a release by hand.
                skipReason = string.IsNullOrWhiteSpace(release.Artist) || string.IsNullOrWhiteSpace(release.Title)
                    ? "the download page gave no usable artist or title"
                    : "its artist or title is only brackets, which Lidarr's title parser cannot read; grab it by hand";
                return null;
            }

            skipReason = null;
            return new ReleaseInfo
            {
                Guid = $"bandcamp-email-{email.PaymentKey}-{formatKey}",
                Title = BandcampIndexer.BuildReleaseTitle(artist, album, formatLabel),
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
        /// "Blossom (Teenage Fire Remix)" would match no album. Brackets are reserved for the quality
        /// tags. Lidarr's inexact album match still finds "Songs" from "Songs Deluxe Edition", while
        /// keeping the brackets would lose "Blossom (Teenage Fire Remix)" entirely.
        /// </summary>
        internal static string StripBrackets(string value)
        {
            var stripped = Regex.Replace(value, @"[\(\)\[\]\{\}]", " ", RegexOptions.None, TimeSpan.FromSeconds(1));
            return Regex.Replace(stripped, @"\s+", " ", RegexOptions.None, TimeSpan.FromSeconds(1)).Trim();
        }

        private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;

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
