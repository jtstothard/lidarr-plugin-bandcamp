using System;

namespace NzbDrone.Core.Download.Clients.Bandcamp
{
    /// <summary>
    /// Classifies the Bandcamp URL a release hands to the download client.
    ///
    /// Three kinds are downloadable, all through Bandcamp's own download page and
    /// <c>statdownload</c> flow:
    /// <list type="bullet">
    ///   <item>An account download page (<c>https://bandcamp.com/download?…&amp;sig=…</c>), as the
    ///   indexer produces from the fan collection. Needs the signed-in session.</item>
    ///   <item>An artist-enabled free download page (<c>https://bandcamp.com/download?fsig=…&amp;id=…&amp;ts=…&amp;type=…</c>),
    ///   the link behind an album's "Free Download" button. Bandcamp signs it with <c>fsig</c> and serves
    ///   it to logged-out fans, so it is fetched anonymously.</item>
    ///   <item>A public album or track page, looked up in the collection first and otherwise checked for
    ///   the artist's own free download link.</item>
    /// </list>
    ///
    /// Preview streams (<c>/stream</c>, <c>/stream_redirect</c>, bcbits <c>/stream/</c>) are never
    /// downloadable: they are 128kbps previews of a release, not the release.
    /// </summary>
    internal static class BandcampDownloadLink
    {
        /// <summary>
        /// Returns the URL without its <c>#…</c> fragment, with backslashes turned into slashes and a
        /// plain-HTTP Bandcamp link upgraded to HTTPS. Signed query bytes are kept as-is.
        /// </summary>
        public static string Normalize(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                return url;
            }

            var normalized = url.Trim().Replace('\\', '/');
            var hashIndex = normalized.IndexOf('#');
            if (hashIndex >= 0)
            {
                normalized = normalized[..hashIndex];
            }

            if (normalized.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                Uri.TryCreate(normalized, UriKind.Absolute, out var uri) && IsBandcampHost(uri.Host) && uri.IsDefaultPort)
            {
                normalized = "https://" + normalized["http://".Length..];
            }

            return normalized;
        }

        /// <summary>
        /// A Bandcamp download page: <c>https://bandcamp.com/download?…</c> (or an artist subdomain's
        /// <c>/download</c>). The host must be bandcamp.com or one of its subdomains, not merely end in
        /// "bandcamp.com".
        /// </summary>
        public static bool IsDownloadPage(string url)
        {
            return TryParseBandcampHttps(url, out var uri) &&
                   uri.AbsolutePath.Equals("/download", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// An artist-enabled free download page: a download page carrying Bandcamp's free-download
        /// signature (<c>fsig</c>). This is the link the album page's <c>freeDownloadPage</c> points at.
        /// </summary>
        public static bool IsFreeDownloadPage(string url)
        {
            return IsDownloadPage(url) &&
                   Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
                   HasQueryValue(uri.Query, "fsig");
        }

        /// <summary>
        /// A download link from one of Bandcamp's "Your download from …" emails:
        /// <c>https://bandcamp.com/download?from=email|code&amp;id=…&amp;payment_id=…&amp;sig=…&amp;type=…</c>.
        /// It has no <c>fsig</c> and goes through the account session like a purchase.
        /// </summary>
        public static bool IsEmailedClaim(string url)
        {
            if (!IsDownloadPage(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                return false;
            }

            var from = QueryValue(uri.Query, "from");
            return (from == "email" || from == "code") &&
                   HasQueryValue(uri.Query, "payment_id") &&
                   HasQueryValue(uri.Query, "sig") &&
                   !HasQueryValue(uri.Query, "fsig");
        }

        /// <summary>The value of a query parameter, or null. Values are returned undecoded.</summary>
        public static string? QueryValue(string url, string name)
        {
            var query = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Query : url;
            foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var split = part.Split('=', 2);
                if (split.Length == 2 && split[0] == name && split[1].Length > 0)
                {
                    return split[1];
                }
            }

            return null;
        }

        /// <summary>
        /// The URL for logs: every query value is replaced by <c>&lt;redacted&gt;</c> except <c>from</c>,
        /// <c>type</c> and <c>format</c>, so <c>sig</c>, <c>payment_id</c>, <c>id</c>, <c>fsig</c> and
        /// anything Bandcamp adds later never reach a log. The fragment keeps only <c>format</c>.
        /// Anything that is not an absolute URL comes back as <c>&lt;redacted&gt;</c>.
        /// </summary>
        public static string Redact(string? url)
        {
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ||
                string.IsNullOrEmpty(uri.Host))
            {
                return "<redacted>";
            }

            var query = RedactParts(uri.Query);
            var fragment = RedactParts(uri.Fragment);
            return $"{uri.Scheme}://{uri.Host}{uri.AbsolutePath}" +
                   (query.Length == 0 ? string.Empty : "?" + query) +
                   (fragment.Length == 0 ? string.Empty : "#" + fragment);
        }

        private static string RedactParts(string parts)
        {
            var kept = new System.Collections.Generic.List<string>();
            foreach (var part in parts.TrimStart('?', '#').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var split = part.Split('=', 2);
                kept.Add(split.Length == 2 && split[0] is "from" or "type" or "format"
                    ? part
                    : split[0] + "=<redacted>");
            }

            return string.Join("&", kept);
        }

        /// <summary>
        /// A public album or track page on a bandcamp.com subdomain
        /// (<c>https://artist.bandcamp.com/album/…</c> or <c>/track/…</c>).
        /// </summary>
        public static bool IsPublicReleasePage(string url)
        {
            return TryParseBandcampHttps(url, out var uri) &&
                   uri.Host != "bandcamp.com" &&
                   (uri.AbsolutePath.StartsWith("/album/", StringComparison.OrdinalIgnoreCase) ||
                    uri.AbsolutePath.StartsWith("/track/", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// A 128kbps preview stream URL. The plugin never downloads these.
        /// </summary>
        public static bool IsPreviewStream(string url)
        {
            if (!Uri.TryCreate(Normalize(url), UriKind.Absolute, out var uri))
            {
                return false;
            }

            var host = uri.Host;
            var bandcampOrCdn = IsBandcampHost(host) ||
                                host == "bcbits.com" || host.EndsWith(".bcbits.com", StringComparison.OrdinalIgnoreCase);

            return bandcampOrCdn &&
                   (uri.AbsolutePath.Equals("/stream", StringComparison.OrdinalIgnoreCase) ||
                    uri.AbsolutePath.StartsWith("/stream/", StringComparison.OrdinalIgnoreCase) ||
                    uri.AbsolutePath.StartsWith("/stream_redirect", StringComparison.OrdinalIgnoreCase));
        }

        private static bool TryParseBandcampHttps(string url, out Uri uri)
        {
            uri = null!;
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var parsed))
            {
                return false;
            }

            if (parsed.Scheme != Uri.UriSchemeHttps || !parsed.IsDefaultPort ||
                !string.IsNullOrEmpty(parsed.UserInfo) || !IsBandcampHost(parsed.Host))
            {
                return false;
            }

            uri = parsed;
            return true;
        }

        private static bool IsBandcampHost(string host)
        {
            return host.Equals("bandcamp.com", StringComparison.OrdinalIgnoreCase) ||
                   host.EndsWith(".bandcamp.com", StringComparison.OrdinalIgnoreCase);
        }

        private static bool HasQueryValue(string query, string name)
        {
            foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var split = part.Split('=', 2);
                if (split.Length == 2 && split[0] == name && split[1].Length > 0)
                {
                    return true;
                }
            }

            return false;
        }
    }
}
