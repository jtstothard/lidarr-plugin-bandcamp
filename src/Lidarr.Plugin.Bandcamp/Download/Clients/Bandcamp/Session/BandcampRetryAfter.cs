using System;
using System.Globalization;

namespace NzbDrone.Core.Download.Clients.Bandcamp.Session
{
    /// <summary>
    /// Missing/malformed Retry-After waits five minutes; zero/past dates wait one second to avoid tight
    /// loops. Every wait is capped at <see cref="MaximumWait"/>, so a hostile or broken header
    /// (<c>Retry-After: 99999999999</c>, a date in the year 9999) cannot stop requests for good.
    /// </summary>
    internal static class BandcampRetryAfter
    {
        /// <summary>The longest wait any Retry-After value can impose.</summary>
        public static readonly TimeSpan MaximumWait = TimeSpan.FromHours(24);

        public static DateTime UntilUtc(string? value, DateTime now)
        {
            var latest = now + MaximumWait;
            value = value?.Trim();
            if (long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
            {
                return seconds >= (long)MaximumWait.TotalSeconds ? latest : now.AddSeconds(Math.Max(1, seconds));
            }

            if (DateTimeOffset.TryParseExact(value,
                new[] { "r", "dddd, dd-MMM-yy HH:mm:ss 'GMT'", "ddd MMM d HH:mm:ss yyyy" },
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AllowWhiteSpaces, out var date))
            {
                var until = date.UtcDateTime;
                return until <= now ? now.AddSeconds(1) : until > latest ? latest : until;
            }

            return now.AddMinutes(5);
        }
    }
}
