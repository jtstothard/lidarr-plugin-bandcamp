using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NLog;
using NzbDrone.Common.Http;
using NzbDrone.Core.Http.Bandcamp;
using NzbDrone.Core.MediaFiles;

namespace NzbDrone.Core.Download.Clients.Bandcamp
{
    /// <summary>
    /// Orchestrates the full Bandcamp download flow for a single album/track:
    /// 1. Resolve fan_id from session cookies
    /// 2. Find purchase in user's collection matching the album URL
    /// 3. Get download page data and extract per-format download URLs
    /// 4. Resolve statdownload URL to get the actual file download URL
    /// 5. Download the archive (ZIP or single FLAC) via Lidarr's HTTP client
    /// 6. Write to temp file, then extract ZIP or move single file to output dir
    ///
    /// Artist-enabled free downloads: an fsig-signed free download page skips phases 1–2
    /// and runs anonymously. A public album/track page that is not in the collection is
    /// checked once for the artist's direct free download link. Email-gated and $0
    /// name-your-price claims are left to the fan's browser; preview streams are refused.
    ///
    /// All logging at debug level. Fan ID only at trace level.
    /// No cookie values or auth headers are ever logged.
    /// </summary>
    public class BandcampDownloadProxy : IBandcampDownloadProxy
    {
        private const string BandcampDownloadBaseUrl = "https://bandcamp.com/download";

        internal const string PreviewStreamRefusal =
            "Bandcamp preview streams are never downloaded. The plugin only uses Bandcamp's own download page " +
            "(purchases and artist-enabled free downloads).";

        private readonly BandcampApiClient _apiClient;
        private readonly BandcampHttpClient _httpClient;
        private readonly Logger _logger;

        public BandcampDownloadProxy(
            BandcampApiClient apiClient,
            BandcampHttpClient httpClient,
            Logger logger)
        {
            _apiClient = apiClient;
            _httpClient = httpClient;
            _logger = logger;
        }

        /// <inheritdoc />
        public async Task ExecuteDownloadAsync(
            BandcampDownloadItem item, CancellationToken cancellationToken)
        {
            try
            {
                await ExecuteDownloadCoreAsync(item, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                CleanUpFailedOutput(item.OutputPath, item.DownloadId);
                throw;
            }
        }

        /// <summary>
        /// Best-effort cleanup after a failed or abandoned download: deletes the partial
        /// temp file and removes the output folder if nothing else is left in it.
        /// </summary>
        public static void CleanUpFailedOutput(string outputDir, string downloadId)
        {
            if (string.IsNullOrWhiteSpace(outputDir))
            {
                return;
            }

            TryDeleteFile(Path.Combine(outputDir, $"{downloadId}.tmp"));

            try
            {
                if (Directory.Exists(outputDir) && !Directory.EnumerateFileSystemEntries(outputDir).Any())
                {
                    Directory.Delete(outputDir);
                }
            }
            catch
            {
                // Best-effort cleanup — don't mask the original exception
            }
        }

        /// <summary>
        /// What to do when a link from Bandcamp's download email stops working. Older emailed links
        /// only download for a fan account that lists the address the email went to.
        /// </summary>
        internal const string EmailedClaimHelp =
            "Older emailed links only download for a Bandcamp account that lists the address the email was sent to: " +
            "add it under Bandcamp Settings → Fan → Payment email addresses, then grab the release again. " +
            "If it still fails, claim the release again in your browser for a fresh email. " +
            "The plugin never submits an email address for you.";

        private async Task ExecuteDownloadCoreAsync(
            BandcampDownloadItem item, CancellationToken cancellationToken)
        {
            var lookupUrl = BandcampDownloadLink.Normalize(item.AlbumUrl);

            if (BandcampDownloadLink.IsPreviewStream(lookupUrl))
            {
                throw new DownloadException(PreviewStreamRefusal);
            }

            // An artist-enabled free download page is signed by Bandcamp (fsig) and served to
            // logged-out fans: fetch it anonymously, with no session, collection or renewal.
            if (BandcampDownloadLink.IsFreeDownloadPage(lookupUrl))
            {
                item.IsFreeDownload = true;
                _logger.Debug("Bandcamp download proxy [{0}]: Using an artist-enabled free download page (no account session)",
                    item.DownloadId);
                await DownloadFromPageAsync(item, string.Empty, lookupUrl, null,
                    ExtractFormatFragment(item.AlbumUrl), cancellationToken).ConfigureAwait(false);
                return;
            }

            if (item.SessionProvider == null)
            {
                throw new DownloadException(
                    "Cannot execute download: no session provider is set on the download item.");
            }

            var session = await ResolveSessionAsync(item, cancellationToken).ConfigureAwait(false);

            try
            {
                await ExecuteFromPhase2Async(item, session, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !item.IsFreeDownload)
            {
                // The session may have died after Phase 1. Renew once and retry from Phase 1,
                // but only when renewal yields a different working session: if the same
                // session still validates, the failure wasn't an auth failure.
                // Free downloads are anonymous, so their failures never trigger a renewal.
                var renewed = await item.SessionProvider.RenewAsync(cancellationToken).ConfigureAwait(false);
                if (renewed == null || renewed.Cookies == session.Cookies)
                {
                    throw;
                }

                _logger.Debug("Bandcamp download proxy [{0}]: Session renewed after failure in phase '{1}'; retrying from Phase 1",
                    item.DownloadId, item.Phase);
            }

            item.Status = BandcampDownloadStatus.Resolving;
            session = await ResolveSessionAsync(item, cancellationToken).ConfigureAwait(false);
            await ExecuteFromPhase2Async(item, session, cancellationToken).ConfigureAwait(false);
        }

        private async Task<Session.BandcampSession> ResolveSessionAsync(
            BandcampDownloadItem item, CancellationToken cancellationToken)
        {
            // Phase 1: Resolve fan_id
            item.Phase = "fan_id_resolution";
            _logger.Debug("Bandcamp download proxy [{0}]: Phase 1 — Resolving fan_id", item.DownloadId);

            var session = await item.SessionProvider!.GetSessionAsync(cancellationToken).ConfigureAwait(false);
            if (session == null)
            {
                throw new DownloadException(
                    "Failed to resolve Bandcamp fan_id. Session cookies may be invalid or expired.");
            }

            return session;
        }

        private async Task ExecuteFromPhase2Async(
            BandcampDownloadItem item, Session.BandcampSession session, CancellationToken cancellationToken)
        {
            using var observation = _apiClient.ObserveSession(session, cancellationToken);
            var requestedFormat = ExtractFormatFragment(item.AlbumUrl);
            var lookupUrl = BandcampDownloadLink.Normalize(item.AlbumUrl);

            var cookies = session.Cookies;
            long? fanId = session.FanId;

            _logger.Trace("Bandcamp download proxy [{0}]: Resolved fan_id {1}", item.DownloadId, fanId);

            // Phase 2: Find purchase in collection
            item.Phase = "purchase_resolution";
            _logger.Debug("Bandcamp download proxy [{0}]: Phase 2 — Resolving download page",
                item.DownloadId);

            cancellationToken.ThrowIfCancellationRequested();

            if (BandcampDownloadLink.IsDownloadPage(lookupUrl))
            {
                _logger.Debug("Bandcamp download proxy [{0}]: Using indexer-provided redownload URL", item.DownloadId);
                await DownloadFromPageAsync(item, cookies, lookupUrl, null, requestedFormat, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            var purchase = await _apiClient.FindPurchaseByUrlAsync(
                cookies, fanId.Value, lookupUrl).ConfigureAwait(false);

            if (purchase == null)
            {
                // Not bought: the artist may give it away. Only Bandcamp's own direct free
                // download link is used; email-gated and $0 checkout claims stay with the fan.
                var freeDownloadPageUrl = await ResolveFreeDownloadPageAsync(item, lookupUrl).ConfigureAwait(false);
                if (freeDownloadPageUrl == null)
                {
                    throw new DownloadException(
                        "Failed to resolve purchase for the requested album. " +
                        "The album may not be in your Bandcamp collection.");
                }

                await DownloadFromPageAsync(item, string.Empty, freeDownloadPageUrl, null, requestedFormat, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            _logger.Debug("Bandcamp download proxy [{0}]: Found purchase — item_id={1}, type={2}",
                item.DownloadId, purchase.ItemId, purchase.ItemType);

            var downloadPageUrl = !string.IsNullOrWhiteSpace(purchase.DownloadPageUrl)
                ? NormalizeUrl(purchase.DownloadPageUrl!)
                : BuildDownloadPageUrl(purchase);

            await DownloadFromPageAsync(item, cookies, downloadPageUrl, purchase.ItemId, requestedFormat, cancellationToken)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// For a public album/track page that is not in the collection, reads the page's own
        /// download offer. Returns the artist's direct free download page when Bandcamp offers
        /// one (free, no email required). Throws with a claim-it-yourself message when the
        /// release is free but email-gated, or name-your-price with a $0 minimum: those go
        /// through Bandcamp's email or checkout step, which the plugin never automates.
        /// Returns null when the release is not offered free.
        /// </summary>
        private async Task<string?> ResolveFreeDownloadPageAsync(BandcampDownloadItem item, string releasePageUrl)
        {
            if (!BandcampDownloadLink.IsPublicReleasePage(releasePageUrl))
            {
                return null;
            }

            item.Phase = "free_download_check";
            _logger.Debug("Bandcamp download proxy [{0}]: Not in the collection; checking the public page for a free download",
                item.DownloadId);

            var offer = await _apiClient.GetReleaseOfferAsync(releasePageUrl).ConfigureAwait(false);
            if (offer == null)
            {
                return null;
            }

            if (offer.HasDirectFreeDownload)
            {
                item.IsFreeDownload = true;
                _logger.Debug("Bandcamp download proxy [{0}]: Artist offers a direct free download", item.DownloadId);
                return offer.FreeDownloadPageUrl;
            }

            if (offer.IsFree)
            {
                item.IsFreeDownload = true;
                throw new DownloadException(
                    $"The artist gives this release away free but asks for an email address first ({releasePageUrl}). " +
                    "The plugin never submits your email: claim it in your browser, then send the download link from Bandcamp's email to Lidarr.");
            }

            if (offer.IsNameYourPriceZero)
            {
                item.IsFreeDownload = true;
                throw new DownloadException(
                    $"This release is name-your-price with a $0 minimum ({releasePageUrl}). Bandcamp delivers $0 downloads " +
                    "through its checkout and by email, which the plugin never automates: claim it in your browser, then send the download link from Bandcamp's email to Lidarr.");
            }

            return null;
        }

        /// <summary>
        /// Phases 3–6 for a download page: pick the format, resolve statdownload,
        /// transfer the archive and extract it. <paramref name="cookies"/> is empty for
        /// free downloads, so no account credential is sent.
        /// </summary>
        private async Task DownloadFromPageAsync(
            BandcampDownloadItem item,
            string cookies,
            string downloadPageUrl,
            long? purchaseItemId,
            string? requestedFormat,
            CancellationToken cancellationToken)
        {
            // Phase 3: Get download page data
            item.Phase = "download_url_extraction";
            _logger.Debug("Bandcamp download proxy [{0}]: Phase 3 — Extracting download URL", item.DownloadId);

            cancellationToken.ThrowIfCancellationRequested();

            var pageData = await _apiClient.GetDownloadPageDataAsync(
                cookies, downloadPageUrl).ConfigureAwait(false);

            var emailedClaim = BandcampDownloadLink.IsEmailedClaim(downloadPageUrl);

            if (pageData == null || pageData.DownloadItems.Count == 0)
            {
                // Never echo the page URL: download pages carry signed credentials.
                throw new DownloadException(emailedClaim
                    ? $"Bandcamp's emailed download page for '{item.Title}' had no downloads. " + EmailedClaimHelp
                    : item.IsFreeDownload
                    ? $"Bandcamp's free download page for '{item.Title}' had no downloads. The link may have expired, " +
                      "or the artist's free downloads may be used up for now; claim it again from the release page."
                    : $"Failed to extract download URLs from the download page for '{item.Title}'.");
            }

            // Find the download URL for the requested format
            var downloadEntry = purchaseItemId.HasValue
                ? pageData.DownloadItems.FirstOrDefault(i => i.ItemId == purchaseItemId.Value) ?? pageData.DownloadItems[0]
                : pageData.DownloadItems[0];
            var formatKey = requestedFormat ?? "flac";

            if (!downloadEntry.DownloadUrls.TryGetValue(formatKey, out var downloadUrl) &&
                !downloadEntry.DownloadUrls.TryGetValue("flac", out downloadUrl))
            {
                // Fallback: use the first available format
                var firstFormat = downloadEntry.DownloadUrls.FirstOrDefault();
                if (firstFormat.Value != null)
                {
                    downloadUrl = firstFormat.Value;
                    _logger.Debug("Bandcamp download proxy [{0}]: Requested format '{1}' not available, falling back to '{2}'",
                        item.DownloadId, formatKey, firstFormat.Key);
                }
                else
                {
                    throw new DownloadException(
                        $"No download URLs available for '{item.Title}'.");
                }
            }

            // Phase 4: Resolve statdownload URL
            item.Phase = "statdownload";
            _logger.Debug("Bandcamp download proxy [{0}]: Phase 4 — Resolving statdownload URL", item.DownloadId);

            cancellationToken.ThrowIfCancellationRequested();

            // Ensure output directory exists and doesn't contain stale unreadable files from prior attempts.
            // The temp file is opened before statdownload because that endpoint may stream the archive itself.
            PrepareOutputDirectory(item.OutputPath);

            var tempFile = Path.Combine(item.OutputPath, $"{item.DownloadId}.tmp");

            try
            {
                await using (var fileStream = new FileStream(
                    tempFile, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 81920, useAsync: true))
                {
                    var progressStream = new ProgressReportingStream(fileStream, item);

                    BandcampResolvedDownload? resolvedDownload;
                    try
                    {
                        resolvedDownload = await _apiClient.ResolveStatdownloadUrlAsync(
                            cookies, downloadUrl, formatKey, progressStream).ConfigureAwait(false);
                    }
                    catch (BandcampLinkExpiredException) when (emailedClaim)
                    {
                        throw new BandcampLinkExpiredException(
                            $"Bandcamp says the emailed download link for '{item.Title}' has expired (ExpirationError, no retry link). " +
                            EmailedClaimHelp);
                    }

                    if (resolvedDownload?.ArchiveWrittenToDestination != true)
                    {
                        var rawResolvedUrl = resolvedDownload?.DownloadUrl;
                        var resolvedUrl = rawResolvedUrl != null ? NormalizeUrl(rawResolvedUrl) : null;

                        if (string.IsNullOrWhiteSpace(resolvedUrl))
                        {
                            throw new DownloadException("Bandcamp resolver returned no usable archive pointer; no file request was sent. Inspect resolver status without retrying credentials.");
                        }

                        // Phase 5: Download the file to a temp location
                        item.Phase = "file_download";
                        item.Status = BandcampDownloadStatus.Downloading;
                        _logger.Debug("Bandcamp download proxy [{0}]: Phase 5 — Downloading archive", item.DownloadId);

                        cancellationToken.ThrowIfCancellationRequested();

                        // Discard any statdownload pointer body; count only archive bytes.
                        fileStream.SetLength(0);
                        fileStream.Position = 0;
                        item.DownloadedBytes = 0;

                        await _apiClient.DownloadFileAsync(cookies, resolvedUrl, progressStream).ConfigureAwait(false);
                    }

                    await fileStream.FlushAsync(cancellationToken).ConfigureAwait(false);

                    if (fileStream.Length == 0)
                    {
                        throw new DownloadException("Download response contained no data.");
                    }

                    item.DownloadedBytes = fileStream.Length;
                    item.TotalSize = fileStream.Length;
                    item.Progress = 1.0;

                    _logger.Debug("Bandcamp download proxy [{0}]: File download complete ({1} bytes)",
                        item.DownloadId, item.DownloadedBytes);
                }
            }
            catch
            {
                TryDeleteFile(tempFile);
                throw;
            }

            // Phase 6: Extract or move the file
            item.Phase = "extraction";
            item.Status = BandcampDownloadStatus.Extracting;
            _logger.Debug("Bandcamp download proxy [{0}]: Phase 6 — Extracting archive", item.DownloadId);

            try
            {
                await ExtractDownloadAsync(tempFile, item.OutputPath, SingleFileBaseName(item), cancellationToken).ConfigureAwait(false);
                NormalizeExtractedMetadata(item.OutputPath, item);
            }
            finally
            {
                TryDeleteFile(tempFile);
            }

            _logger.Debug("Bandcamp download proxy [{0}]: All phases completed -> {1}",
                item.DownloadId, item.OutputPath);
        }

        /// <summary>
        /// Extracts a downloaded archive. Handles ZIP files and single audio files
        /// (Bandcamp sometimes serves individual tracks as bare FLAC, not zipped).
        /// </summary>
        private async Task ExtractDownloadAsync(
            string archivePath, string outputDir, string singleFileBaseName, CancellationToken cancellationToken)
        {
            await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (IsZipFile(archivePath))
                {
                    _logger.Debug("Bandcamp download proxy: Extracting ZIP archive to {0}", outputDir);
                    ZipFile.ExtractToDirectory(archivePath, outputDir, overwriteFiles: true);
                    NormalizeExtractedPermissions(outputDir);
                }
                else
                {
                    // Single file (e.g., bare FLAC): Lidarr falls back to the file name when tags are thin,
                    // so name it after the track rather than the download ID.
                    var extension = DetectFileExtension(archivePath) ?? ".flac";
                    var fileName = singleFileBaseName + extension;
                    var destPath = Path.Combine(outputDir, fileName);

                    _logger.Debug("Bandcamp download proxy: Moving single file to {0}", destPath);
                    File.Move(archivePath, destPath, overwrite: true);
                    NormalizeFilePermissions(destPath);
                }
            }, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// File name (without extension) for a release Bandcamp serves as one bare audio file:
        /// "01 - Track" from Lidarr's track list, else "Artist - Album", else the release title.
        /// </summary>
        internal static string SingleFileBaseName(BandcampDownloadItem item)
        {
            var context = item.RetagContext;
            string name;

            if (context?.Tracks.Count == 1 && !string.IsNullOrWhiteSpace(context.Tracks[0].Title))
            {
                var track = context.Tracks[0];
                name = track.AbsoluteTrackNumber > 0
                    ? $"{track.AbsoluteTrackNumber:00} - {track.Title}"
                    : track.Title;
            }
            else if (context != null && !string.IsNullOrWhiteSpace(context.AlbumTitle))
            {
                name = $"{context.ArtistName} - {context.AlbumTitle}";
            }
            else
            {
                name = item.Title;
            }

            name = MakeValidFileName(name);
            if (string.IsNullOrEmpty(name))
            {
                name = string.IsNullOrEmpty(item.DownloadId) ? "download" : item.DownloadId;
            }

            return name;
        }

        private static string MakeValidFileName(string value)
        {
            var invalid = Path.GetInvalidFileNameChars();
            var chars = value.Select(c => invalid.Contains(c) || c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' ? ' ' : c).ToArray();
            var name = Regex.Replace(new string(chars), @"\s+", " ").Trim().TrimEnd('.');
            return name.Length > 150 ? name[..150].TrimEnd() : name;
        }

        private void NormalizeExtractedMetadata(string outputDir, BandcampDownloadItem item)
        {
            if (item.RetagContext == null)
            {
                return;
            }

            var audioFiles = Directory
                .EnumerateFiles(outputDir, "*", SearchOption.AllDirectories)
                .Where(IsSupportedAudioFile)
                .Select(path => new
                {
                    Path = path,
                    ExistingTag = SafeReadAudioTag(path)
                })
                .OrderBy(f => f.ExistingTag?.Track > 0 ? 0 : 1)
                .ThenBy(f => f.ExistingTag?.Track ?? int.MaxValue)
                .ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (audioFiles.Count == 0)
            {
                return;
            }

            var trackIdsSkipped = false;
            for (var i = 0; i < audioFiles.Count; i++)
            {
                try
                {
                    trackIdsSkipped |= !ApplyCanonicalTagsToFile(audioFiles[i].Path, item.RetagContext, i, audioFiles.Count, audioFiles[i].ExistingTag);
                }
                catch (Exception ex)
                {
                    // Lidarr matches imports on these tags; an untagged single track fails its album match.
                    _logger.Warn(ex, "Bandcamp download proxy [{0}]: Could not write Lidarr's tags to {1}; Lidarr may need a manual import",
                        item.DownloadId, Path.GetFileName(audioFiles[i].Path));
                }
            }

            if (trackIdsSkipped)
            {
                _logger.Warn("Bandcamp download proxy [{0}]: This Lidarr version's tag type has no recognised MusicBrainz track ID properties; album and release tags were still written",
                    item.DownloadId);
            }
        }

        /// <summary>
        /// Writes Lidarr's album, artist and MusicBrainz identity onto one file. Returns false when the
        /// running Lidarr's tag type has no recognised track-ID properties; everything else is still written.
        /// </summary>
        internal static bool ApplyCanonicalTagsToFile(string path,
                                                      BandcampRetagContext context,
                                                      int fileIndex,
                                                      int totalFiles,
                                                      AudioTag? existingTag = null)
        {
            existingTag ??= SafeReadAudioTag(path);
            var tag = existingTag?.IsValid == true ? existingTag : new AudioTag();
            var trackContext = ResolveTrackContext(context, tag, path, fileIndex, totalFiles);

            tag.Title = trackContext?.Title ?? tag.Title ?? Path.GetFileNameWithoutExtension(path);
            tag.Performers = new[] { context.ArtistName };
            tag.AlbumArtists = new[] { context.ArtistName };
            tag.Album = context.AlbumTitle;
            tag.Track = (uint)(trackContext?.AbsoluteTrackNumber ?? (int)tag.Track);
            tag.TrackCount = (uint)Math.Max(context.Tracks.Count, (int)tag.TrackCount);
            tag.Disc = (uint)Math.Max(trackContext?.MediumNumber ?? (int)tag.Disc, 1);
            tag.DiscCount = (uint)Math.Max(context.PreferredRelease?.DiscCount ?? (int)tag.DiscCount, 1);
            tag.Media = ResolveMedia(context, trackContext?.MediumNumber) ?? tag.Media;
            tag.Date = context.PreferredRelease?.ReleaseDate ?? context.AlbumReleaseDate ?? tag.Date;
            tag.Year = (uint)((context.AlbumReleaseDate ?? tag.Date)?.Year ?? (int)tag.Year);
            tag.OriginalReleaseDate = context.AlbumReleaseDate ?? tag.OriginalReleaseDate;
            tag.OriginalYear = (uint)(context.AlbumReleaseDate?.Year ?? (int)tag.OriginalYear);
            tag.Publisher = context.PreferredRelease?.Label ?? tag.Publisher;
            tag.Genres = context.Genres.Any() ? context.Genres : tag.Genres;
            tag.MusicBrainzReleaseStatus = context.PreferredRelease?.ReleaseStatus?.ToLowerInvariant() ?? tag.MusicBrainzReleaseStatus;
            tag.MusicBrainzReleaseType = context.AlbumType?.ToLowerInvariant() ?? tag.MusicBrainzReleaseType;
            tag.MusicBrainzReleaseId = context.PreferredRelease?.ReleaseMusicBrainzId ?? tag.MusicBrainzReleaseId;
            tag.MusicBrainzArtistId = context.ArtistMusicBrainzId ?? tag.MusicBrainzArtistId;
            tag.MusicBrainzReleaseArtistId = context.PreferredRelease?.ReleaseArtistMusicBrainzId ?? context.ArtistMusicBrainzId ?? tag.MusicBrainzReleaseArtistId;
            tag.MusicBrainzReleaseGroupId = context.AlbumMusicBrainzId ?? tag.MusicBrainzReleaseGroupId;
            var trackIdsWritten = BandcampAudioTagTrackIds.TryApply(
                tag, trackContext?.RecordingMusicBrainzId, trackContext?.ReleaseTrackMusicBrainzId);
            tag.MusicBrainzAlbumComment = context.AlbumDisambiguation ?? tag.MusicBrainzAlbumComment;
            tag.Write(path);
            return trackIdsWritten;
        }

        private static BandcampRetagTrackContext? ResolveTrackContext(BandcampRetagContext context,
                                                                      AudioTag tag,
                                                                      string path,
                                                                      int fileIndex,
                                                                      int totalFiles)
        {
            if (context.Tracks.Count == 0)
            {
                return null;
            }

            if (context.Tracks.Count == 1 && totalFiles == 1)
            {
                return context.Tracks[0];
            }

            if (tag.Track > 0)
            {
                var byNumber = context.Tracks.FirstOrDefault(t => t.AbsoluteTrackNumber == tag.Track);
                if (byNumber != null)
                {
                    return byNumber;
                }
            }

            var fileTrackNumber = ExtractLeadingTrackNumber(path);
            if (fileTrackNumber > 0)
            {
                var byFileName = context.Tracks.FirstOrDefault(t => t.AbsoluteTrackNumber == fileTrackNumber);
                if (byFileName != null)
                {
                    return byFileName;
                }
            }

            if (!string.IsNullOrWhiteSpace(tag.Title))
            {
                var matches = context.Tracks
                    .Where(t => string.Equals(NormalizeTrackKey(t.Title), NormalizeTrackKey(tag.Title), StringComparison.Ordinal))
                    .ToList();

                if (matches.Count == 1)
                {
                    return matches[0];
                }
            }

            if (context.Tracks.Count == totalFiles)
            {
                return context.Tracks[fileIndex];
            }

            return null;
        }

        private static AudioTag? SafeReadAudioTag(string path)
        {
            try
            {
                return new AudioTag(path);
            }
            catch
            {
                return null;
            }
        }

        private static bool IsSupportedAudioFile(string path)
        {
            var extension = Path.GetExtension(path);
            return extension.Equals(".flac", StringComparison.OrdinalIgnoreCase) ||
                   extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase) ||
                   extension.Equals(".ogg", StringComparison.OrdinalIgnoreCase) ||
                   extension.Equals(".m4a", StringComparison.OrdinalIgnoreCase) ||
                   extension.Equals(".wav", StringComparison.OrdinalIgnoreCase) ||
                   extension.Equals(".aiff", StringComparison.OrdinalIgnoreCase) ||
                   extension.Equals(".aif", StringComparison.OrdinalIgnoreCase) ||
                   extension.Equals(".opus", StringComparison.OrdinalIgnoreCase);
        }

        private static string? ResolveMedia(BandcampRetagContext context, int? mediumNumber)
        {
            if (mediumNumber == null || context.PreferredRelease == null)
            {
                return null;
            }

            return context.PreferredRelease.MediaByDisc.TryGetValue(mediumNumber.Value, out var media)
                ? media
                : null;
        }

        private static int ExtractLeadingTrackNumber(string path)
        {
            var match = Regex.Match(Path.GetFileNameWithoutExtension(path), @"^(?<track>\d{1,3})\b");
            if (match.Success && int.TryParse(match.Groups["track"].Value, out var track))
            {
                return track;
            }

            return 0;
        }

        private static string NormalizeTrackKey(string value)
        {
            return Regex.Replace(value, @"[^a-z0-9]+", string.Empty, RegexOptions.IgnoreCase)
                .ToLowerInvariant();
        }

        /// <summary>
        /// Checks if a file is a ZIP archive by reading the magic bytes (PK\x03\x04).
        /// </summary>
        private static bool IsZipFile(string path)
        {
            try
            {
                using var stream = File.OpenRead(path);
                var buffer = new byte[4];
                var read = stream.Read(buffer, 0, 4);

                if (read < 4)
                {
                    return false;
                }

                // ZIP local file header: 0x50 0x4B 0x03 0x04
                return buffer[0] == 0x50 && buffer[1] == 0x4B &&
                       buffer[2] == 0x03 && buffer[3] == 0x04;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Detects audio file extension from magic bytes. Supports FLAC (fLaC),
        /// MP3 (ID3/\xFF\xFB), OGG (OggS), WAV (RIFF), and AAC (ADTS).
        /// </summary>
        private static string? DetectFileExtension(string path)
        {
            try
            {
                using var stream = File.OpenRead(path);
                var buffer = new byte[4];
                var read = stream.Read(buffer, 0, 4);

                if (read < 4)
                {
                    return null;
                }

                // FLAC: "fLaC"
                if (buffer[0] == 0x66 && buffer[1] == 0x4C &&
                    buffer[2] == 0x61 && buffer[3] == 0x43)
                {
                    return ".flac";
                }

                // WAV: "RIFF"
                if (buffer[0] == 0x52 && buffer[1] == 0x49 &&
                    buffer[2] == 0x46 && buffer[3] == 0x46)
                {
                    return ".wav";
                }

                // OGG: "OggS"
                if (buffer[0] == 0x4F && buffer[1] == 0x67 &&
                    buffer[2] == 0x67 && buffer[3] == 0x53)
                {
                    return ".ogg";
                }

                // MP3: ID3 tag header
                if (buffer[0] == 0x49 && buffer[1] == 0x44 && buffer[2] == 0x33)
                {
                    return ".mp3";
                }

                // MP3: sync word
                if (buffer[0] == 0xFF && (buffer[1] & 0xE0) == 0xE0)
                {
                    return ".mp3";
                }

                return null;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Builds the Bandcamp download page URL from a collection purchase.
        /// Pattern: https://bandcamp.com/download?type={item_type}&amp;id={item_id}
        /// </summary>
        private static string BuildDownloadPageUrl(BandcampCollectionItem purchase)
        {
            var itemType = purchase.ItemType ?? "album";
            return $"{BandcampDownloadBaseUrl}?type={itemType}&id={purchase.ItemId}";
        }

        /// <summary>
        /// Normalizes URLs to use forward slashes, preventing Windows backslash
        /// path bugs that break on Linux hosts.
        ///
        /// Bandcamp's JSON API may return URLs with backslashes (e.g., from Windows
        /// systems) in fields like item_url, download_page_url, or statdownload responses.
        /// Example problematic URL from Charli xcx album:
        ///   "https://charlixcx.bandcamp.com\\album\\crash"
        ///
        /// These backslashes break path resolution on Linux hosts where Lidarr typically
        /// runs in Docker, causing download failures with path not found errors.
        ///
        /// Handles:
        /// - Single backslashes: "https://bandcamp.com\album\test" → "https://bandcamp.com/album/test"
        /// - JSON-escaped forward slashes: "https://bandcamp.com\/album\/test" → "https://bandcamp.com/album/test"
        /// - Double backslashes: "https://bandcamp.com\\album\\test" → "https://bandcamp.com/album/test"
        /// - Preserves existing forward slashes (no-op)
        /// - Preserves query parameters and fragments
        /// </summary>
        private static string NormalizeUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                return url;
            }

            // Replace backslashes with forward slashes for cross-platform compatibility
            // This handles both Windows path separators and JSON-escaped sequences
            return url.Replace('\\', '/');
        }



        private static string? ExtractFormatFragment(string url)
        {
            var hashIndex = url.IndexOf('#');
            if (hashIndex < 0 || hashIndex == url.Length - 1)
            {
                return null;
            }

            var fragment = url[(hashIndex + 1)..];
            foreach (var part in fragment.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var split = part.Split('=', 2);
                if (split.Length == 2 && string.Equals(split[0], "format", StringComparison.OrdinalIgnoreCase))
                {
                    return Uri.UnescapeDataString(split[1]);
                }
            }

            return null;
        }

        private static void PrepareOutputDirectory(string outputDir)
        {
            if (!Directory.Exists(outputDir))
            {
                Directory.CreateDirectory(outputDir);
                return;
            }

            NormalizeExtractedPermissions(outputDir);
            Directory.Delete(outputDir, recursive: true);
            Directory.CreateDirectory(outputDir);
        }

        private static void NormalizeExtractedPermissions(string outputDir)
        {
            if (OperatingSystem.IsWindows())
            {
                return;
            }

            try
            {
                NormalizeDirectoryPermissions(outputDir);

                foreach (var directory in Directory.EnumerateDirectories(outputDir, "*", SearchOption.AllDirectories))
                {
                    NormalizeDirectoryPermissions(directory);
                }

                foreach (var file in Directory.EnumerateFiles(outputDir, "*", SearchOption.AllDirectories))
                {
                    NormalizeFilePermissions(file);
                }
            }
            catch
            {
                // Best-effort normalization only; let the real extraction/import error surface.
            }
        }

        private static void NormalizeDirectoryPermissions(string path)
        {
            if (OperatingSystem.IsWindows())
            {
                return;
            }

            try
            {
                File.SetUnixFileMode(
                    path,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }
            catch
            {
                // Best effort.
            }
        }

        private static void NormalizeFilePermissions(string path)
        {
            if (OperatingSystem.IsWindows())
            {
                return;
            }

            try
            {
                File.SetUnixFileMode(
                    path,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite |
                    UnixFileMode.GroupRead |
                    UnixFileMode.OtherRead);
            }
            catch
            {
                // Best effort.
            }
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
                // Best-effort cleanup — don't mask the original exception
            }
        }
    }
}
