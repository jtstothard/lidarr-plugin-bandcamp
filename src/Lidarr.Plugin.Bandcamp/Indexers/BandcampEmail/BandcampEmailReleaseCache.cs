using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

namespace NzbDrone.Core.Indexers.BandcampEmail
{
    /// <summary>What one read of an emailed download page told us about the release.</summary>
    public sealed class BandcampEmailRelease
    {
        public string Artist { get; init; } = string.Empty;
        public string Title { get; init; } = string.Empty;
        public IReadOnlyDictionary<string, long> FormatSizes { get; init; } = new Dictionary<string, long>();
    }

    /// <summary>
    /// Process-wide memory of emailed download pages, keyed by <see cref="BandcampDownloadEmail.PaymentKey"/>,
    /// so each emailed claim costs Bandcamp at most one page read while Lidarr runs. Failed reads back off
    /// per claim, and a challenge or 429 pauses all page reads.
    /// </summary>
    public interface IBandcampEmailReleaseCache
    {
        BandcampEmailRelease? GetResolved(string paymentKey);

        /// <summary>Whether a page read for this claim is allowed now (no back-off pending).</summary>
        bool CanAttempt(string paymentKey, DateTime nowUtc);

        void StoreResolved(string paymentKey, BandcampEmailRelease release);

        /// <summary>Records a failed read and returns when the next attempt is allowed.</summary>
        DateTime StoreFailure(string paymentKey, DateTime nowUtc, bool unusablePage = false);

        /// <summary>Until when all page reads are paused because Bandcamp pushed back.</summary>
        DateTime? PausedUntilUtc { get; }

        void Pause(DateTime untilUtc);
    }

    public class BandcampEmailReleaseCache : IBandcampEmailReleaseCache
    {
        /// <summary>First retry delay after a failed read; doubles per failure.</summary>
        public static readonly TimeSpan FirstRetryDelay = TimeSpan.FromMinutes(30);

        /// <summary>Longest wait between reads of one claim's page.</summary>
        public static readonly TimeSpan MaxRetryDelay = TimeSpan.FromHours(24);

        /// <summary>How long all page reads stop after a challenge page or HTTP 429.</summary>
        public static readonly TimeSpan ChallengePause = TimeSpan.FromHours(1);

        private const int MaxEntries = 5000;

        private readonly ConcurrentDictionary<string, BandcampEmailRelease> _resolved = new();
        private readonly ConcurrentDictionary<string, (int Failures, DateTime RetryAfterUtc)> _failures = new();
        private long _pausedUntilTicks;

        public DateTime? PausedUntilUtc
        {
            get
            {
                var ticks = System.Threading.Interlocked.Read(ref _pausedUntilTicks);
                return ticks == 0 ? null : new DateTime(ticks, DateTimeKind.Utc);
            }
        }

        public BandcampEmailRelease? GetResolved(string paymentKey) =>
            _resolved.TryGetValue(paymentKey, out var release) ? release : null;

        public bool CanAttempt(string paymentKey, DateTime nowUtc) =>
            !_failures.TryGetValue(paymentKey, out var failure) || failure.RetryAfterUtc <= nowUtc;

        public void StoreResolved(string paymentKey, BandcampEmailRelease release)
        {
            if (_resolved.Count >= MaxEntries)
            {
                _resolved.Clear();
            }

            _resolved[paymentKey] = release;
            _failures.TryRemove(paymentKey, out _);
        }

        public DateTime StoreFailure(string paymentKey, DateTime nowUtc, bool unusablePage = false)
        {
            if (_failures.Count >= MaxEntries)
            {
                _failures.Clear();
            }

            var entry = _failures.AddOrUpdate(paymentKey,
                _ => (1, nowUtc + (unusablePage ? MaxRetryDelay : FirstRetryDelay)),
                (_, previous) =>
                {
                    var failures = previous.Failures + 1;
                    var delay = unusablePage
                        ? MaxRetryDelay
                        : TimeSpan.FromTicks(Math.Min(MaxRetryDelay.Ticks, FirstRetryDelay.Ticks << Math.Min(failures - 1, 10)));
                    return (failures, nowUtc + delay);
                });
            return entry.RetryAfterUtc;
        }

        public void Pause(DateTime untilUtc)
        {
            System.Threading.Interlocked.Exchange(ref _pausedUntilTicks, untilUtc.ToUniversalTime().Ticks);
        }
    }
}
