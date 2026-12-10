using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NLog;
using NzbDrone.Common.Http;
using NzbDrone.Core.Http.Bandcamp;

namespace NzbDrone.Core.Download.Clients.Bandcamp
{
    public class BandcampResolvedDownload
    {
        public string? DownloadUrl { get; set; }

        /// <summary>
        /// True when the statdownload endpoint served the archive itself and it
        /// has already been streamed into the caller's destination stream.
        /// </summary>
        public bool ArchiveWrittenToDestination { get; set; }
    }

    /// <summary>
    /// API client for Bandcamp download flows. Handles fan_id resolution,
    /// collection queries to find purchases, download page parsing for FLAC URLs,
    /// and statdownload URL construction and response parsing.
    /// All HTTP calls go through BandcampHttpClient for rate limiting, cookie
    /// injection, and credential-safe logging.
    /// </summary>
    public class BandcampApiClient
    {
        private const string BandcampBaseUrl = "https://bandcamp.com";

        private static readonly Regex PagedataRegex = new(
            @"var\s+pagedata\s*=\s*(\{.*?\})\s*;",
            RegexOptions.Compiled | RegexOptions.Singleline);

        private static readonly Regex DataBlobRegex = new(
            @"data-blob=""(.+?)""",
            RegexOptions.Compiled | RegexOptions.Singleline);

        private static readonly Regex DataTralbumRegex = new(
            @"data-tralbum=""(.+?)""",
            RegexOptions.Compiled | RegexOptions.Singleline);

        private static readonly Regex TralbumDataRegex = new(
            @"var\s+TralbumData\s*=\s*(\{.*?\})\s*;",
            RegexOptions.Compiled | RegexOptions.Singleline);

        private static readonly Regex StatdownloadCallbackRegex = new(
            @"^\s*(?:if\s*\(\s*window\.Downloads\s*\)\s*\{\s*)?[A-Za-z_$][\w.$]*\s*\(\s*(?<json>\{.*\})\s*\)\s*;?\s*\}?\s*;?\s*$",
            RegexOptions.Singleline, TimeSpan.FromSeconds(1));

        private readonly BandcampHttpClient _httpClient;
        private readonly Logger _logger;

        public BandcampApiClient(BandcampHttpClient httpClient, Logger logger)
        {
            _httpClient = httpClient;
            _logger = logger;
        }

        /// <summary>Confines passive response rotation to the explicitly selected session owner.</summary>
        public IDisposable ObserveSession(Session.BandcampSession session, CancellationToken cancellationToken = default) =>
            _httpClient.ObserveSession((expected, candidate) => session.ObserveIdentityAsync(expected, candidate, cancellationToken),
                session.ReportRateLimit, session.CanRequest);

        /// <summary>
        /// Resolves the fan_id for the authenticated user by fetching the Bandcamp
        /// homepage and extracting it from the embedded data-blob JSON.
        /// Bandcamp's homepage uses a data-blob attribute on a div element containing
        /// pageContext.identity.fanId (camelCase). Falls back to var pagedata for other pages.
        /// </summary>
        /// <param name="cookies">Session cookies from browser.</param>
        /// <returns>The fan_id, or null if resolution fails.</returns>
        public async Task<long?> ResolveFanIdAsync(string cookies)
        {
            var result = await ValidateSessionAsync(cookies).ConfigureAwait(false);
            if (result.Outcome == Session.BandcampValidationOutcome.Unavailable)
            {
                throw new DownloadException("Bandcamp is temporarily unavailable; check network and service availability");
            }

            if (result.Outcome == Session.BandcampValidationOutcome.RateLimited)
            {
                throw new DownloadException("Bandcamp rate limited requests; wait before trying again");
            }

            return result.FanId;
        }

        /// <summary>Classifies homepage evidence without treating an unknown page as sign-out.</summary>
        public async Task<Session.BandcampValidationResult> ValidateSessionAsync(string cookies)
        {
            HttpResponse response;
            try
            {
                var builder = _httpClient.CreateRequestBuilder(BandcampBaseUrl, cookies);
                builder.SuppressHttpError = true;
                response = await _httpClient.ExecuteAsync(builder.Build(), observeIdentity: false).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new(Session.BandcampValidationOutcome.Unavailable);
            }

            if ((int)response.StatusCode == 429)
            {
                var values = response.Headers?.GetValues("Retry-After");
                return new(Session.BandcampValidationOutcome.RateLimited, RetryAfter: values?.Length == 1 ? values[0] : null);
            }

            if ((int)response.StatusCode >= 500)
            {
                return new(Session.BandcampValidationOutcome.Unavailable);
            }

            var content = response.Content ?? string.Empty;
            var blob = DataBlobRegex.Match(content);
            var pagedata = PagedataRegex.Match(content);
            var json = blob.Success
                ? System.Net.WebUtility.HtmlDecode(System.Net.WebUtility.HtmlDecode(blob.Groups[1].Value))
                : pagedata.Success ? pagedata.Groups[1].Value : null;
            if (json != null)
            {
                try
                {
                    using var doc = JsonDocument.Parse(json);
                    var root = doc.RootElement;
                    if (root.ValueKind == JsonValueKind.Object &&
                        root.TryGetProperty("pageContext", out var context) && context.ValueKind == JsonValueKind.Object &&
                        context.TryGetProperty("identity", out var identity) && identity.ValueKind == JsonValueKind.Object &&
                        identity.TryGetProperty("fanId", out var id))
                    {
                        if (response.StatusCode == System.Net.HttpStatusCode.OK && id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var fanId) && fanId > 0)
                        {
                            return new(Session.BandcampValidationOutcome.Valid, fanId) { IdentityCandidate = BandcampHttpClient.GetIdentityCandidate(response) };
                        }

                        if (((int)response.StatusCode == 200 || (int)response.StatusCode == 401 || (int)response.StatusCode == 403) &&
                            id.ValueKind == JsonValueKind.Null &&
                            identity.TryGetProperty("isLoggedIn", out var loggedIn) && loggedIn.ValueKind == JsonValueKind.False)
                        {
                            return new(Session.BandcampValidationOutcome.SignedOut);
                        }
                    }

                    if (response.StatusCode == System.Net.HttpStatusCode.OK && root.ValueKind == JsonValueKind.Object &&
                        root.TryGetProperty("fan_id", out var snake) && snake.ValueKind == JsonValueKind.Number && snake.TryGetInt64(out var snakeId) && snakeId > 0)
                    {
                        return new(Session.BandcampValidationOutcome.Valid, snakeId) { IdentityCandidate = BandcampHttpClient.GetIdentityCandidate(response) };
                    }
                }
                catch (JsonException)
                {
                    // Never log page contents or parser exceptions containing session data.
                }
            }

            return new(Session.BandcampValidationOutcome.ChallengeOrUnrecognized);
        }

        /// <summary>
        /// Queries the Bandcamp fan collection API to find the user's purchases.
        /// Returns a list of purchase items with item_id, item_type, and band_id.
        /// </summary>
        /// <param name="cookies">Session cookies from browser.</param>
        /// <param name="fanId">The authenticated user's fan_id.</param>
        /// <param name="olderThanToken">Pagination token for older items (null for first page).</param>
        /// <returns>List of collection items.</returns>
        public async Task<List<BandcampCollectionItem>> GetCollectionAsync(
            string cookies, long fanId, string? olderThanToken = null)
        {
            var effectiveToken = string.IsNullOrWhiteSpace(olderThanToken)
                ? CreateInitialCollectionToken()
                : olderThanToken;

            _logger.Debug("Bandcamp API: Querying collection for fan_id (token={0})",
                string.IsNullOrWhiteSpace(olderThanToken) ? "initial" : "present");

            var url = $"{BandcampBaseUrl}/api/fancollection/1/collection_items";
            var builder = _httpClient.CreateRequestBuilder(url, cookies);
            builder.Method = System.Net.Http.HttpMethod.Post;

            var payload = new
            {
                fan_id = fanId,
                older_than_token = effectiveToken,
                count = 100
            };

            builder.Headers.ContentType = "application/json";

            var request = builder.Build();
            request.SetContent(JsonSerializer.Serialize(payload));
            var response = await _httpClient.ExecuteAsync(request);

            var content = response.Content ?? string.Empty;

            try
            {
                return ParseCollectionResponse(content);
            }
            catch (Exception)
            {
                _logger.Debug( "Bandcamp API: Failed to parse collection response");
                return new List<BandcampCollectionItem>();
            }
        }

        public async Task<List<BandcampCollectionItem>> GetDownloadableCollectionAsync(
            string cookies, long fanId, int maxPages = 20)
        {
            var results = new List<BandcampCollectionItem>();
            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string? olderThanToken = null;

            for (var page = 0; page < maxPages; page++)
            {
                var items = await GetCollectionAsync(cookies, fanId, olderThanToken).ConfigureAwait(false);
                if (items.Count == 0)
                {
                    break;
                }

                foreach (var item in items)
                {
                    if (!item.IsDownloadable)
                    {
                        continue;
                    }

                    var key = !string.IsNullOrWhiteSpace(item.DownloadPageUrl)
                        ? item.DownloadPageUrl!
                        : $"{item.ItemType}:{item.ItemId}";

                    if (seenKeys.Add(key))
                    {
                        results.Add(item);
                    }
                }

                var nextToken = items.LastOrDefault(i => !string.IsNullOrWhiteSpace(i.Token))?.Token;
                if (string.IsNullOrWhiteSpace(nextToken) || string.Equals(nextToken, olderThanToken, StringComparison.Ordinal))
                {
                    break;
                }

                olderThanToken = nextToken;
            }

            _logger.Debug("Bandcamp API: Loaded {0} downloadable collection item(s)", results.Count);
            return results;
        }

        /// <summary>
        /// Finds a purchase in the user's collection matching the given album URL.
        /// Iterates through collection pages until a match is found or all pages exhausted.
        /// </summary>
        /// <param name="cookies">Session cookies from browser.</param>
        /// <param name="fanId">The authenticated user's fan_id.</param>
        /// <param name="albumUrl">The Bandcamp album URL to match against.</param>
        /// <returns>The matching collection item, or null if not found.</returns>
        public async Task<BandcampCollectionItem?> FindPurchaseByUrlAsync(
            string cookies, long fanId, string albumUrl)
        {
            _logger.Debug("Bandcamp API: Searching collection for album URL");

            string? olderThanToken = null;
            var maxPages = 20; // Safety limit

            for (var page = 0; page < maxPages; page++)
            {
                var items = await GetCollectionAsync(cookies, fanId, olderThanToken);

                if (items == null || items.Count == 0)
                {
                    _logger.Debug("Bandcamp API: No more collection items after page {0}", page);
                    break;
                }

                // Match by album URL — collection items contain item_url field
                var match = items.FirstOrDefault(item =>
                    !string.IsNullOrEmpty(item.ItemUrl) &&
                    albumUrl.Contains(item.ItemUrl, StringComparison.OrdinalIgnoreCase));

                if (match != null)
                {
                    _logger.Debug("Bandcamp API: Found purchase matching album URL at page {0}", page);
                    return match;
                }

                // Get the token for the next page from the oldest item
                olderThanToken = items.Last().Token;
            }

            _logger.Debug("Bandcamp API: Purchase not found in collection");
            return null;
        }

        public async Task<double?> GetAlbumDurationSecondsAsync(string cookies, string albumUrl)
        {
            var builder = _httpClient.CreateRequestBuilder(albumUrl, cookies);
            var request = builder.Build();
            var response = await _httpClient.ExecuteAsync(request);
            var content = response.Content ?? string.Empty;

            try
            {
                return ParseAlbumDurationSeconds(content);
            }
            catch (Exception)
            {
                _logger.Debug( "Bandcamp API: Failed to parse album duration from page");
                return null;
            }
        }

        /// URL from the embedded pagedata JSON. The download page contains signed URLs
        /// for each format (FLAC, MP3, etc.).
        /// </summary>
        /// <param name="cookies">Session cookies from browser.</param>
        /// <param name="downloadPageUrl">The download page URL (from statdownload or purchase).</param>
        /// <returns>The parsed download pagedata, or null if parsing fails.</returns>
        public async Task<BandcampDownloadPageData?> GetDownloadPageDataAsync(
            string cookies, string downloadPageUrl)
        {
            _logger.Debug("Bandcamp API: Fetching download page pagedata");

            var builder = _httpClient.CreateRequestBuilder(downloadPageUrl, cookies);
            var request = builder.Build();
            var response = await _httpClient.ExecuteAsync(request);

            return ParseDownloadPageContent(response.Content ?? string.Empty);
        }

        private BandcampDownloadPageData? ParseDownloadPageContent(string content)
        {
            // Try data-blob format first (current Bandcamp format on download pages)
            var blobMatch = DataBlobRegex.Match(content);
            if (blobMatch.Success)
            {
                try
                {
                    var blobJson = System.Net.WebUtility.HtmlDecode(
                        System.Net.WebUtility.HtmlDecode(blobMatch.Groups[1].Value));
                    return ParseDownloadPagedata(blobJson);
                }
                catch (Exception)
                {
                    _logger.Debug( "Bandcamp API: Failed to parse data-blob from download page");
                }
            }

            // Fall back to var pagedata format (older pages)
            var pagedataMatch = PagedataRegex.Match(content);
            if (pagedataMatch.Success)
            {
                try
                {
                    return ParseDownloadPagedata(pagedataMatch.Groups[1].Value);
                }
                catch (Exception)
                {
                    _logger.Debug( "Bandcamp API: Failed to parse pagedata from download page");
                }
            }

            _logger.Debug("Bandcamp API: Failed to extract pagedata from download page");
            return null;
        }

        /// <summary>
        /// Reads the download page behind a link from one of Bandcamp's "Your download from …" emails,
        /// for the release's real artist and title (<c>digital_items[0]</c>) and format sizes. One
        /// anonymous, rate-limited GET of the page the fan's own email links to: no account cookie, no
        /// statdownload, no file. HTTP errors are read rather than thrown, so a Fastly challenge served
        /// with 403 is still recognised: a challenge page or 429 throws
        /// <see cref="BandcampPageUnavailableException"/> with <see cref="BandcampPageUnavailableException.Challenged"/>
        /// set (and Bandcamp's Retry-After, if any), so the caller stops reading pages for a while. Any
        /// other error status throws it unchallenged with the status, so a plain 403, 404 or 410 counts
        /// against that one link only. The plugin never solves challenges.
        /// </summary>
        /// <returns>The parsed page, or null when the page carries no download data.</returns>
        public async Task<BandcampDownloadPageData?> GetEmailedDownloadPageAsync(string emailedLink)
        {
            if (!BandcampDownloadLink.IsEmailedClaim(emailedLink))
            {
                throw new DownloadException("Only links from Bandcamp's download emails can be read here.");
            }

            _logger.Debug("Bandcamp API: Reading an emailed download page for its artist and title");

            var request = _httpClient.CreateRequestBuilder(emailedLink, string.Empty).Build();
            request.SuppressHttpError = true;
            var response = await _httpClient.ExecuteAsync(request, observeIdentity: false).ConfigureAwait(false);
            var content = response.Content ?? string.Empty;
            var status = (int)response.StatusCode;

            if (BandcampReleaseOffer.IsChallengePage(content))
            {
                throw new BandcampPageUnavailableException(
                    "Bandcamp answered with a browser challenge page instead of the download page.", challenged: true, RetryAfter(response));
            }

            if (status == 429)
            {
                throw new BandcampPageUnavailableException(
                    "Bandcamp asked for fewer requests (HTTP 429).", challenged: true, RetryAfter(response), status);
            }

            if (status < 200 || status >= 300)
            {
                // A plain 403 (no challenge body), 404 or 410 is about this link, not about every request.
                throw new BandcampPageUnavailableException(
                    $"Bandcamp answered HTTP {status} for the download page.", challenged: false, statusCode: status);
            }

            return ParseDownloadPageContent(content);
        }

        /// <summary>
        /// Applies a backoff that is not tied to an account session (the email indexer's anonymous
        /// reads): when <paramref name="canRequest"/> turns false, requests in this async flow throw
        /// before they are sent, including one that was waiting for its rate-limit slot.
        /// </summary>
        internal IDisposable ObserveBackoff(Func<bool> canRequest) =>
            _httpClient.ObserveSession((_, _) => Task.CompletedTask, _ => { }, canRequest);

        private static string? RetryAfter(HttpResponse response)
        {
            var values = response.Headers.GetValues("Retry-After");
            return values?.Length == 1 && !string.IsNullOrWhiteSpace(values[0]) ? values[0] : null;
        }

        /// <summary>
        /// Reads how a public album or track page offers its download (<c>data-tralbum</c>):
        /// one anonymous GET of the page a fan would open, rate limited like every other request.
        /// Never touches <c>/checkout</c>, <c>/email_download</c> or stream URLs.
        /// </summary>
        /// <param name="releasePageUrl">A public <c>https://artist.bandcamp.com/album/…</c> or <c>/track/…</c> URL.</param>
        /// <returns>The offer, or null when the page carries no release data.</returns>
        public async Task<BandcampReleaseOffer?> GetReleaseOfferAsync(string releasePageUrl)
        {
            if (!BandcampDownloadLink.IsPublicReleasePage(releasePageUrl))
            {
                throw new DownloadException("Only public bandcamp.com album or track pages can be checked for a free download.");
            }

            _logger.Debug("Bandcamp API: Checking public release page for an artist-enabled free download");

            // No cookies: this is the public page, and account cookies never leave bandcamp.com anyway.
            var request = _httpClient.CreateRequestBuilder(releasePageUrl, string.Empty).Build();
            var response = await _httpClient.ExecuteAsync(request, observeIdentity: false);
            var content = response.Content ?? string.Empty;

            if (BandcampReleaseOffer.IsChallengePage(content))
            {
                throw new DownloadException(
                    "Bandcamp answered with a browser challenge page instead of the release page. Wait a while and try again; the plugin does not solve challenges.");
            }

            return BandcampReleaseOffer.Parse(content);
        }

        /// <summary>
        /// Largest statdownload body treated as a JSON/text pointer. Anything bigger
        /// that is not a ZIP is not a pointer we understand.
        /// </summary>
        private const int MaxStatdownloadTextBytes = 1024 * 1024;

        /// <summary>
        /// Constructs and resolves a statdownload URL. Bandcamp uses statdownload
        /// endpoints to track download analytics before redirecting to the actual
        /// file URL. The response is usually JSON pointing at the file, but some
        /// endpoints serve the archive directly. When <paramref name="archiveDestination"/>
        /// is given, the body is streamed into it (never buffered in memory); a direct
        /// archive stays there and <see cref="BandcampResolvedDownload.ArchiveWrittenToDestination"/>
        /// is set, otherwise the destination is truncated back to where it started.
        /// </summary>
        /// <param name="cookies">Session cookies from browser.</param>
        /// <param name="downloadUrl">The initial download URL (from pagedata or purchase).</param>
        /// <param name="format">The desired format (e.g., "FLAC").</param>
        /// <param name="archiveDestination">Seekable, writable stream that receives a direct archive.</param>
        /// <returns>The resolution, or null if resolution fails.</returns>
        public async Task<BandcampResolvedDownload?> ResolveStatdownloadUrlAsync(
            string cookies, string downloadUrl, string format, Stream? archiveDestination = null)
        {
            _logger.Debug("Bandcamp API: Resolving statdownload URL for format {0}", format);

            // Bandcamp statdownload URLs look like:
            // https://bandcamp.com/statdownload/{item_type}/{item_id}?{params}
            // They return JSON with a "url" field pointing to the actual file
            var url = BuildStatdownloadUrl(downloadUrl);

            var builder = _httpClient.CreateDownloadRequestBuilder(url, cookies);
            var request = builder.Build();
            var startPosition = archiveDestination?.Position ?? 0;
            request.ResponseStream = archiveDestination;

            var response = await _httpClient.ExecuteAsync(request);

            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
            {
                var locations = response.Headers?.GetValues("Location");
                if (locations?.Length != 1 || !Uri.TryCreate(new Uri(url), locations[0], out var target) ||
                    !IsArchiveRedirect(target))
                    throw new DownloadException("Bandcamp statdownload redirect refused; inspect the resolver response without retrying credentials.");

                // A resolver redirect is an archive pointer, not a reason to fall
                // back to the original endpoint without its resolution parameters.
                // The file-transfer boundary validates any subsequent redirect hops.
                return new BandcampResolvedDownload { DownloadUrl = target.AbsoluteUri };
            }

            string content;
            if (response.ResponseData != null)
            {
                // Body was buffered (non-200 or a dispatcher that ignores ResponseStream).
                if (IsZipHeader(response.ResponseData))
                {
                    if (archiveDestination == null)
                    {
                        _logger.Debug("Bandcamp API: Statdownload returned archive bytes but no destination was given");
                        return null;
                    }

                    await archiveDestination.WriteAsync(response.ResponseData).ConfigureAwait(false);
                    _logger.Debug("Bandcamp API: Statdownload returned archive bytes directly");
                    return new BandcampResolvedDownload { ArchiveWrittenToDestination = true };
                }

                content = response.Content ?? string.Empty;
            }
            else if (archiveDestination != null)
            {
                var written = archiveDestination.Position - startPosition;
                var header = new byte[4];
                archiveDestination.Position = startPosition;
                var headerRead = await ReadAtMostAsync(archiveDestination, header).ConfigureAwait(false);

                if (headerRead == 4 && IsZipHeader(header))
                {
                    archiveDestination.Position = startPosition + written;
                    _logger.Debug("Bandcamp API: Statdownload streamed archive directly ({0} bytes)", written);
                    return new BandcampResolvedDownload { ArchiveWrittenToDestination = true };
                }

                content = string.Empty;
                if (written <= MaxStatdownloadTextBytes)
                {
                    var textBytes = new byte[written];
                    archiveDestination.Position = startPosition;
                    var read = await ReadAtMostAsync(archiveDestination, textBytes).ConfigureAwait(false);
                    content = Encoding.UTF8.GetString(textBytes, 0, read);
                }

                archiveDestination.SetLength(startPosition);
                archiveDestination.Position = startPosition;
            }
            else
            {
                content = string.Empty;
            }

            return ParseStatdownloadPointer(content, downloadUrl);
        }

        private BandcampResolvedDownload? ParseStatdownloadPointer(string content, string originalFormatUrl)
        {
            var text = content.Trim();
            // Bandcamp may wrap the object in a JavaScript callback. Parse its
            // object as JSON; never execute the wrapper or regex-match nested URLs.
            var callback = StatdownloadCallbackRegex.Match(text);
            var json = callback.Success ? callback.Groups["json"].Value : text;
            if (json.StartsWith("{", StringComparison.Ordinal))
            {
                try
                {
                    using var document = JsonDocument.Parse(json);
                    var root = document.RootElement;
                    if (root.ValueKind == JsonValueKind.Object)
                    {
                        // In the current browser protocol, url is status metadata,
                        // not an archive. Only an explicit successful result permits
                        // download_url, or the original signed format link.
                        if (root.TryGetProperty("result", out var result))
                        {
                            if (result.ValueKind != JsonValueKind.String || result.GetString() != "ok")
                            {
                                var errorType = root.TryGetProperty("errortype", out var error) && error.ValueKind == JsonValueKind.String
                                    ? error.GetString()
                                    : null;

                                // Artist-enabled free downloads always answer this way (observed 2026-12-10):
                                // the signed fsig link is re-issued as retry_url, which serves the file. Follow
                                // it only to Bandcamp's own hosts; an empty retry_url means the claim expired.
                                if (errorType == "ExpiredFreeDownloadError" &&
                                    root.TryGetProperty("retry_url", out var freeRetry) && freeRetry.ValueKind == JsonValueKind.String &&
                                    !string.IsNullOrWhiteSpace(freeRetry.GetString()))
                                {
                                    var pointer = ValidatedArchivePointer(freeRetry.GetString());
                                    if (!IsArchiveRedirect(new Uri(pointer.DownloadUrl!)))
                                        throw new DownloadException("Bandcamp free download retry pointed outside Bandcamp; no file request was sent.");
                                    _logger.Debug("Bandcamp API: Free download re-issued by the resolver");
                                    return pointer;
                                }

                                var expired = errorType is "ExpirationError" or "ExpiredFreeDownloadError";
                                if (expired)
                                {
                                    throw new BandcampLinkExpiredException(
                                        "Bandcamp download link has expired; no archive request or credential retry was made. Open the download page again (or claim the free download again) for a fresh link.");
                                }

                                throw new DownloadException("Bandcamp resolver did not report a ready download; no archive request or credential retry was made.");
                            }
                            if (root.TryGetProperty("download_url", out var archive) && archive.ValueKind == JsonValueKind.String &&
                                !string.IsNullOrWhiteSpace(archive.GetString()))
                                return ValidatedArchivePointer(archive.GetString());
                            return ValidatedArchivePointer(originalFormatUrl);
                        }

                        // Preserve legacy pointer-only response compatibility.
                        if (root.TryGetProperty("retry_url", out var retry))
                            return ValidatedArchivePointer(retry.ValueKind == JsonValueKind.String ? retry.GetString() : null);
                        if (root.TryGetProperty("url", out var url))
                            return ValidatedArchivePointer(url.ValueKind == JsonValueKind.String ? url.GetString() : null);
                    }
                }
                catch (JsonException)
                {
                    // Unknown/malformed responses retain the null API result;
                    // the download caller refuses to fetch a fallback endpoint.
                }
            }

            if (text.StartsWith("http", StringComparison.OrdinalIgnoreCase) || text.StartsWith("//", StringComparison.Ordinal))
                return ValidatedArchivePointer(text);

            return null;
        }

        private static BandcampResolvedDownload ValidatedArchivePointer(string? value)
        {
            var candidate = value?.StartsWith("//", StringComparison.Ordinal) == true ? "https:" + value : value;
            if (string.IsNullOrWhiteSpace(candidate) || candidate.Any(char.IsWhiteSpace) ||
                !Uri.TryCreate(candidate, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
                string.IsNullOrEmpty(uri.Host) || uri.Port != 443 || !string.IsNullOrEmpty(uri.UserInfo) ||
                !string.IsNullOrEmpty(uri.Fragment))
                throw new DownloadException("Bandcamp resolver returned no usable archive pointer; no file request was sent. Inspect resolver status without retrying credentials.");

            return new BandcampResolvedDownload { DownloadUrl = candidate };
        }

        private static bool IsZipHeader(byte[] data)
        {
            // ZIP local file header: PK\x03\x04
            return data.Length >= 4 &&
                   data[0] == 0x50 && data[1] == 0x4B &&
                   data[2] == 0x03 && data[3] == 0x04;
        }

        private static async Task<int> ReadAtMostAsync(Stream stream, byte[] buffer)
        {
            var total = 0;
            while (total < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(total)).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                total += read;
            }

            return total;
        }

        /// <summary>
        /// Downloads the actual archive from a resolved download URL, streaming the
        /// body straight into <paramref name="destination"/> via Lidarr's
        /// <see cref="HttpRequest.ResponseStream"/> so the file is never held in memory.
        /// </summary>
        /// <param name="cookies">Session cookies from browser.</param>
        /// <param name="fileUrl">The resolved file download URL.</param>
        /// <param name="destination">Writable stream that receives the body.</param>
        /// <returns>The HTTP response (headers/status; body is in the destination).</returns>
        public async Task<HttpResponse> DownloadFileAsync(string cookies, string fileUrl, Stream destination)
        {
            _logger.Debug("Bandcamp API: Downloading file from resolved URL");

            if (!Uri.TryCreate(fileUrl, UriKind.Absolute, out var current) || current.Scheme != Uri.UriSchemeHttps ||
                !current.IsDefaultPort || string.IsNullOrEmpty(current.Host) || !string.IsNullOrEmpty(current.UserInfo) ||
                !string.IsNullOrEmpty(current.Fragment))
                throw new DownloadException("Bandcamp archive URL refused before file request.");
            var sendCookies = true;
            var visited = new HashSet<string>(StringComparer.Ordinal) { current.AbsoluteUri };
            HttpResponse response;
            for (var redirects = 0; ; redirects++)
            {
                var builder = _httpClient.CreateDownloadRequestBuilder(current.AbsoluteUri, sendCookies ? cookies : string.Empty);
                var request = builder.Build();
                // The managed dispatcher streams only HTTP 200 responses. Redirect
                // bodies stay out of the destination; the final archive still streams.
                request.ResponseStream = destination;
                response = await _httpClient.ExecuteRawAsync(request);
                if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)) break;

                var locations = response.Headers?.GetValues("Location");
                if (redirects >= 3 || locations?.Length != 1 ||
                    !Uri.TryCreate(current, locations[0], out var next) || !IsArchiveRedirect(next) ||
                    !visited.Add(next.AbsoluteUri))
                    throw new DownloadException("Bandcamp archive redirect refused; check the download endpoint without retrying credentials.");

                // Never carry account credentials across origins, or restore them
                // later if a CDN sends the chain back to the account host.
                sendCookies &= current.GetLeftPart(UriPartial.Authority) == next.GetLeftPart(UriPartial.Authority);
                current = next;
            }

            // Verify content type — Bandcamp should return application/zip or similar
            var contentType = response.Headers?.ContentType ?? string.Empty;
            if (contentType.Contains("text/html", StringComparison.OrdinalIgnoreCase))
            {
                _logger.Debug("Bandcamp API: Received HTML instead of expected ZIP — download URL may be expired");
                throw new DownloadException(
                    $"Received HTML response instead of expected audio archive (HTTP {(int)response.StatusCode}). " +
                    "Inspect the resolver response; this alone does not establish an expired session.");
            }

            if (response.StatusCode != System.Net.HttpStatusCode.OK)
            {
                throw new DownloadException(
                    $"Bandcamp file download failed with HTTP {(int)response.StatusCode}.");
            }

            if (response.ResponseData is { Length: > 0 } buffered)
            {
                // Dispatcher buffered the body instead of streaming it; persist it anyway.
                await destination.WriteAsync(buffered).ConfigureAwait(false);
            }

            _logger.Debug("Bandcamp API: File download response received");
            return response;
        }

        private static bool IsArchiveRedirect(Uri url) =>
            url.Scheme == Uri.UriSchemeHttps && url.IsDefaultPort &&
            url.UserInfo.Length == 0 && url.Fragment.Length == 0 &&
            (url.Host == "bandcamp.com" || url.Host.EndsWith(".bandcamp.com", StringComparison.Ordinal) ||
             url.Host == "bcbits.com" || url.Host.EndsWith(".bcbits.com", StringComparison.Ordinal));

        private static string BuildStatdownloadUrl(string downloadUrl)
        {
            if (!Uri.TryCreate(downloadUrl, UriKind.Absolute, out var parsed) || !IsArchiveRedirect(parsed))
                throw new DownloadException("Bandcamp format URL refused before resolver request.");

            // Pagedata supplies a browser download link. Query the statdownload
            // endpoint for the file pointer instead of requesting that landing flow.
            // Slice the original string so signed query bytes are not reserialized.
            const string downloadPrefix = "/download/";
            var pathStart = downloadUrl.IndexOf('/', downloadUrl.IndexOf("://", StringComparison.Ordinal) + 3);
            if (pathStart >= 0 && downloadUrl.Substring(pathStart).StartsWith(downloadPrefix, StringComparison.Ordinal))
            {
                downloadUrl = downloadUrl[..pathStart] + "/statdownload/" + downloadUrl[(pathStart + downloadPrefix.Length)..];
            }

            return downloadUrl + (downloadUrl.Contains('?') ? "&" : "?") +
                ".rand=" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture) + "&.vrs=1";
        }

        private static double? ParseAlbumDurationSeconds(string content)
        {
            JsonElement root;

            var dataTralbumMatch = DataTralbumRegex.Match(content);
            if (dataTralbumMatch.Success)
            {
                var tralbumJson = System.Net.WebUtility.HtmlDecode(dataTralbumMatch.Groups[1].Value);
                using var doc = JsonDocument.Parse(tralbumJson);
                root = doc.RootElement.Clone();
                return SumTrackDurations(root);
            }

            var tralbumDataMatch = TralbumDataRegex.Match(content);
            if (tralbumDataMatch.Success)
            {
                using var doc = JsonDocument.Parse(tralbumDataMatch.Groups[1].Value);
                root = doc.RootElement.Clone();
                return SumTrackDurations(root);
            }

            return null;
        }

        private static double? SumTrackDurations(JsonElement root)
        {
            if (!root.TryGetProperty("trackinfo", out var trackInfo) || trackInfo.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            double total = 0;
            var found = false;
            foreach (var track in trackInfo.EnumerateArray())
            {
                if (track.TryGetProperty("duration", out var duration))
                {
                    if (duration.ValueKind == JsonValueKind.Number)
                    {
                        total += duration.GetDouble();
                        found = true;
                    }
                    else if (duration.ValueKind == JsonValueKind.String &&
                             double.TryParse(duration.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                    {
                        total += parsed;
                        found = true;
                    }
                }
            }

            return found && total > 0 ? total : null;
        }

        private static string CreateInitialCollectionToken()
        {
            return $"{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}:0:a::";
        }

        private List<BandcampCollectionItem> ParseCollectionResponse(string content)
        {
            var items = new List<BandcampCollectionItem>();

            using var doc = JsonDocument.Parse(content);
            var root = doc.RootElement;

            var redownloadUrls = ParseRedownloadUrls(root);

            // The collection API returns items in "items" or "tralbums" array
            var itemsElement = root.TryGetProperty("items", out var itemsEl) ? itemsEl :
                root.TryGetProperty("tralbums", out var tralbums) ? tralbums :
                default;

            if (itemsElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in itemsElement.EnumerateArray())
                {
                    var collectionItem = new BandcampCollectionItem();

                    if (item.TryGetProperty("item_id", out var itemId))
                    {
                        collectionItem.ItemId = itemId.GetInt64();
                    }

                    if (item.TryGetProperty("item_type", out var itemType))
                    {
                        collectionItem.ItemType = itemType.GetString() ?? "album";
                    }

                    if (item.TryGetProperty("band_id", out var bandId))
                    {
                        collectionItem.BandId = bandId.GetInt64();
                    }

                    if (item.TryGetProperty("sale_item_type", out var saleItemType))
                    {
                        collectionItem.SaleItemType = saleItemType.GetString();
                    }

                    if (item.TryGetProperty("sale_item_id", out var saleItemId) && saleItemId.ValueKind == JsonValueKind.Number)
                    {
                        collectionItem.SaleItemId = saleItemId.GetInt64();
                    }

                    if (item.TryGetProperty("token", out var token))
                    {
                        collectionItem.Token = token.GetString() ?? string.Empty;
                    }

                    // Try to get the item URL from various possible fields
                    if (item.TryGetProperty("item_url", out var itemUrl))
                    {
                        collectionItem.ItemUrl = itemUrl.GetString();
                    }
                    else if (item.TryGetProperty("url", out var url))
                    {
                        collectionItem.ItemUrl = url.GetString();
                    }

                    // Try to get album/track title
                    if (item.TryGetProperty("item_title", out var title))
                    {
                        collectionItem.Title = title.GetString();
                    }
                    else if (item.TryGetProperty("title", out var t))
                    {
                        collectionItem.Title = t.GetString();
                    }

                    // Try to get artist name
                    if (item.TryGetProperty("band_name", out var bandName))
                    {
                        collectionItem.BandName = bandName.GetString();
                    }
                    else if (item.TryGetProperty("artist", out var artist))
                    {
                        collectionItem.BandName = artist.GetString();
                    }

                    if (item.TryGetProperty("num_tracks", out var numTracks) && numTracks.ValueKind == JsonValueKind.Number)
                    {
                        collectionItem.TrackCount = numTracks.GetInt32();
                    }

                    if (item.TryGetProperty("release_date", out var releaseDate))
                    {
                        collectionItem.ReleaseDate = releaseDate.GetString();
                    }
                    else if (item.TryGetProperty("item_release_date", out var itemReleaseDate))
                    {
                        collectionItem.ReleaseDate = itemReleaseDate.GetString();
                    }

                    if (!string.IsNullOrWhiteSpace(collectionItem.SaleItemType) && collectionItem.SaleItemId > 0)
                    {
                        var redownloadKey = $"{collectionItem.SaleItemType}{collectionItem.SaleItemId}";
                        if (redownloadUrls.TryGetValue(redownloadKey, out var downloadPageUrl))
                        {
                            collectionItem.DownloadPageUrl = downloadPageUrl;
                        }
                    }

                    items.Add(collectionItem);
                }
            }

            _logger.Debug("Bandcamp API: Parsed {0} collection items", items.Count);
            return items;
        }

        private static Dictionary<string, string> ParseRedownloadUrls(JsonElement root)
        {
            var urls = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            if (!root.TryGetProperty("redownload_urls", out var redownloadUrls) ||
                redownloadUrls.ValueKind != JsonValueKind.Object)
            {
                return urls;
            }

            foreach (var property in redownloadUrls.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.String)
                {
                    var url = property.Value.GetString();
                    if (!string.IsNullOrWhiteSpace(url))
                    {
                        urls[property.Name] = url;
                    }
                }
            }

            return urls;
        }

        private static long ParseSizeBytes(JsonElement sizeMbEl)
        {
            try
            {
                if (sizeMbEl.ValueKind == JsonValueKind.Number)
                {
                    return (long)(sizeMbEl.GetDouble() * 1024 * 1024);
                }

                if (sizeMbEl.ValueKind == JsonValueKind.String)
                {
                    return ParseSizeText(sizeMbEl.GetString());
                }
            }
            catch
            {
                // Ignore malformed size values and treat them as unknown.
            }

            return 0;
        }

        /// <summary>
        /// Bandcamp's <c>size_mb</c> is a string such as "98.2MB" or, for big lossless albums,
        /// "1.2GB"; a bare number is megabytes. Unknown or malformed values are 0.
        /// </summary>
        internal static long ParseSizeText(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return 0;
            }

            var text = raw.Trim();
            var multiplier = 1024d * 1024;
            foreach (var (unit, factor) in new[] { ("GB", 1024d * 1024 * 1024), ("MB", 1024d * 1024), ("KB", 1024d), ("B", 1d) })
            {
                if (text.EndsWith(unit, StringComparison.OrdinalIgnoreCase))
                {
                    text = text[..^unit.Length].Trim();
                    multiplier = factor;
                    break;
                }
            }

            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value > 0 && !double.IsInfinity(value)
                ? (long)Math.Min(value * multiplier, long.MaxValue / 2d)
                : 0;
        }

        private BandcampDownloadPageData ParseDownloadPagedata(string json)
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var data = new BandcampDownloadPageData();

            // Extract download URL and item info from the nested pagedata structure
            // Download pages use: digital_items -> [0] -> downloads -> {format} -> url
            // (bandcampsync reference confirms "digital_items" as the correct key)
            var itemsArray = root.TryGetProperty("digital_items", out var digitalItems)
                ? digitalItems
                : root.TryGetProperty("download_items", out var downloadItems)
                    ? downloadItems
                    : default;

            if (itemsArray.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in itemsArray.EnumerateArray())
                {
                    var downloadItem = new BandcampPagedataDownloadItem();

                    if (item.TryGetProperty("item_id", out var itemId))
                    {
                        downloadItem.ItemId = itemId.GetInt64();
                    }

                    if (item.TryGetProperty("item_type", out var itemType))
                    {
                        downloadItem.ItemType = itemType.GetString() ?? "album";
                    }

                    // Extract download URLs per format
                    if (item.TryGetProperty("downloads", out var downloads))
                    {
                        foreach (var formatProp in downloads.EnumerateObject())
                        {
                            if (formatProp.Value.ValueKind == JsonValueKind.Object &&
                                formatProp.Value.TryGetProperty("url", out var urlEl))
                            {
                                downloadItem.DownloadUrls[formatProp.Name] = urlEl.GetString() ?? string.Empty;

                                if (formatProp.Value.TryGetProperty("size_mb", out var sizeMbEl))
                                {
                                    var parsedSize = ParseSizeBytes(sizeMbEl);
                                    if (parsedSize > 0)
                                    {
                                        downloadItem.DownloadSizes[formatProp.Name] = parsedSize;
                                    }
                                }
                            }
                        }
                    }

                    // Extract title info
                    if (item.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String)
                    {
                        downloadItem.Title = title.GetString();
                    }

                    if (item.TryGetProperty("artist", out var artist) && artist.ValueKind == JsonValueKind.String)
                    {
                        downloadItem.Artist = artist.GetString();
                    }

                    data.DownloadItems.Add(downloadItem);
                }
            }

            // Also check for a direct download_url at the root level
            if (root.TryGetProperty("download_url", out var downloadUrl))
            {
                data.DownloadUrl = downloadUrl.GetString();
            }

            _logger.Debug("Bandcamp API: Parsed download pagedata with {0} download items",
                data.DownloadItems.Count);

            return data;
        }
    }

    /// <summary>
    /// Represents an item in the user's Bandcamp collection (purchase).
    /// </summary>
    public class BandcampCollectionItem
    {
        public long ItemId { get; set; }
        public string ItemType { get; set; } = "album";
        public long BandId { get; set; }
        public string? SaleItemType { get; set; }
        public long SaleItemId { get; set; }
        public string Token { get; set; } = string.Empty;
        public string? ItemUrl { get; set; }
        public string? DownloadPageUrl { get; set; }
        public string? Title { get; set; }
        public string? BandName { get; set; }
        public int TrackCount { get; set; }
        public string? ReleaseDate { get; set; }
        public bool IsDownloadable => !string.IsNullOrWhiteSpace(DownloadPageUrl);
    }

    /// <summary>
    /// Parsed data from a Bandcamp download page's pagedata JSON.
    /// Contains download URLs per format for each purchased item.
    /// </summary>
    public class BandcampDownloadPageData
    {
        public List<BandcampPagedataDownloadItem> DownloadItems { get; set; } = new();
        public string? DownloadUrl { get; set; }
    }

    /// <summary>
    /// A single downloadable item parsed from the pagedata JSON on a Bandcamp download page.
    /// Contains per-format download URLs (e.g., FLAC, MP3).
    /// </summary>
    public class BandcampPagedataDownloadItem
    {
        public long ItemId { get; set; }
        public string ItemType { get; set; } = "album";
        public string? Title { get; set; }
        public string? Artist { get; set; }
        public Dictionary<string, string> DownloadUrls { get; set; } = new();
        public Dictionary<string, long> DownloadSizes { get; set; } = new();
    }

    /// <summary>
    /// Bandcamp's resolver reported the signed link as expired (<c>ExpirationError</c> or an
    /// <c>ExpiredFreeDownloadError</c> with no <c>retry_url</c>).
    /// </summary>
    public class BandcampLinkExpiredException : DownloadException
    {
        public BandcampLinkExpiredException(string message)
            : base(message)
        {
        }
    }

    /// <summary>
    /// A page read was refused or challenged. <see cref="Challenged"/> means Bandcamp is pushing back
    /// on every request (a Fastly challenge page or HTTP 429), so callers must stop reading pages for a
    /// while. <see cref="Gone"/> means Bandcamp refused this one page for good (HTTP 403, 404 or 410
    /// without a challenge): an expired or revoked link, not a reason to stop reading other pages.
    /// </summary>
    public class BandcampPageUnavailableException : DownloadException
    {
        public BandcampPageUnavailableException(string message, bool challenged, string? retryAfter = null, int? statusCode = null)
            : base(message)
        {
            Challenged = challenged;
            RetryAfter = retryAfter;
            StatusCode = statusCode;
        }

        public bool Challenged { get; }

        /// <summary>The HTTP status Bandcamp answered with, when the read got an answer.</summary>
        public int? StatusCode { get; }

        /// <summary>This page is refused or missing (403, 404, 410) and no challenge was served.</summary>
        public bool Gone => !Challenged && StatusCode is 403 or 404 or 410;

        /// <summary>Bandcamp's Retry-After header value, when it sent one.</summary>
        public string? RetryAfter { get; }
    }

    /// <summary>
    /// Exception thrown when a Bandcamp download operation fails.
    /// </summary>
    public class DownloadException : Exception
    {
        public DownloadException(string message)
            : base(message)
        {
        }

        public DownloadException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }
}
