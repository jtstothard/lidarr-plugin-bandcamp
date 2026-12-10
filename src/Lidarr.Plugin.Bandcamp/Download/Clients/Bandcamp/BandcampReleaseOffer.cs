using System;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NzbDrone.Core.Download.Clients.Bandcamp
{
    /// <summary>
    /// How a public album or track page offers its download, read from the page's
    /// <c>data-tralbum</c> JSON (the same object Bandcamp's own buy and "Free Download"
    /// buttons use). Only download-offer fields are read; stream URLs
    /// (<c>trackinfo[].file</c>) are ignored.
    /// </summary>
    public class BandcampReleaseOffer
    {
        /// <summary>Bandcamp's <c>download_pref</c> value for an artist-enabled free download.</summary>
        public const int DownloadPrefFree = 1;

        private static readonly Regex DataTralbumRegex = new(
            @"data-tralbum=""(.+?)""",
            RegexOptions.Compiled | RegexOptions.Singleline);

        /// <summary>
        /// The artist's own free download page (<c>freeDownloadPage</c>). Bandcamp only fills this in
        /// for free releases that do not require an email address.
        /// </summary>
        public string? FreeDownloadPageUrl { get; init; }

        /// <summary><c>current.download_pref</c>: 1 = free, 2 = paid (including name-your-price).</summary>
        public int? DownloadPref { get; init; }

        /// <summary><c>current.minimum_price</c>: the lowest price Bandcamp accepts.</summary>
        public decimal? MinimumPrice { get; init; }

        /// <summary>Whether the artist requires an email address for the free download.</summary>
        public bool RequireEmail { get; init; }

        /// <summary>The artist offers this release as a free download.</summary>
        public bool IsFree => DownloadPref == DownloadPrefFree;

        /// <summary>Paid release whose name-your-price minimum is $0.</summary>
        public bool IsNameYourPriceZero => !IsFree && MinimumPrice == 0m;

        /// <summary>
        /// Bandcamp hands out the free download directly, with no email address and no checkout.
        /// </summary>
        public bool HasDirectFreeDownload => FreeDownloadPageUrl != null;

        /// <summary>
        /// Parses a public album/track page. Returns null when the page carries no
        /// <c>data-tralbum</c> JSON (for example, a challenge page or a non-release page).
        /// </summary>
        public static BandcampReleaseOffer? Parse(string content)
        {
            if (string.IsNullOrEmpty(content))
            {
                return null;
            }

            var match = DataTralbumRegex.Match(content);
            if (!match.Success)
            {
                return null;
            }

            try
            {
                using var doc = JsonDocument.Parse(System.Net.WebUtility.HtmlDecode(match.Groups[1].Value));
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    return null;
                }

                root.TryGetProperty("current", out var current);

                var freePage = ReadString(root, "freeDownloadPage");

                return new BandcampReleaseOffer
                {
                    // Accept only a genuine fsig-signed bandcamp.com download page.
                    FreeDownloadPageUrl = freePage != null && BandcampDownloadLink.IsFreeDownloadPage(freePage) ? freePage : null,
                    DownloadPref = ReadInt(current, "download_pref"),
                    MinimumPrice = ReadDecimal(current, "minimum_price"),
                    RequireEmail = ReadTruthy(current, "require_email") || ReadTruthy(current, "require_email_0")
                };
            }
            catch (JsonException)
            {
                return null;
            }
        }

        /// <summary>
        /// Whether a fetched page is Bandcamp's Fastly client challenge rather than content.
        /// The plugin never tries to solve it.
        /// </summary>
        public static bool IsChallengePage(string content)
        {
            return !string.IsNullOrEmpty(content) &&
                   (content.Contains("Client Challenge", StringComparison.OrdinalIgnoreCase) ||
                    content.Contains("/_fs-ch-", StringComparison.OrdinalIgnoreCase));
        }

        private static string? ReadString(JsonElement obj, string name)
        {
            return obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) &&
                   value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
                ? value.GetString()
                : null;
        }

        private static int? ReadInt(JsonElement obj, string name)
        {
            return obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) &&
                   value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var result)
                ? result
                : null;
        }

        private static decimal? ReadDecimal(JsonElement obj, string name)
        {
            return obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) &&
                   value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var result)
                ? result
                : null;
        }

        private static bool ReadTruthy(JsonElement obj, string name)
        {
            if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var value))
            {
                return false;
            }

            return value.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.Number => value.TryGetInt32(out var n) && n != 0,
                _ => false
            };
        }
    }
}
