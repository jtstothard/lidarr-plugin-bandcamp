using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;

namespace NzbDrone.Core.Indexers.BandcampEmail
{
    /// <summary>What one read of an emailed download page told us about the release.</summary>
    public sealed class BandcampEmailRelease
    {
        public string Artist { get; init; } = string.Empty;
        public string Title { get; init; } = string.Empty;

        /// <summary>
        /// Every format the page offers a download URL for, with its size in bytes (0 when the page
        /// gives no usable size).
        /// </summary>
        public IReadOnlyDictionary<string, long> FormatSizes { get; init; } = new Dictionary<string, long>();
    }

    /// <summary>
    /// Process-wide memory of emailed download pages, keyed by <see cref="BandcampDownloadEmail.PaymentKey"/>,
    /// so each emailed claim costs Bandcamp at most one page read while Lidarr runs. Failed reads back off
    /// per claim, a claim whose page stays unusable is given up, a challenge or 429 pauses all page reads,
    /// and the read budget is shared by every sync (and every email indexer) running in the process.
    /// </summary>
    public interface IBandcampEmailReleaseCache
    {
        BandcampEmailRelease? GetResolved(string paymentKey);

        /// <summary>Whether a page read for this claim is allowed now (no back-off pending, not given up).</summary>
        bool CanAttempt(string paymentKey, DateTime nowUtc);

        /// <summary>Whether this claim was given up after repeated unusable pages.</summary>
        bool IsGivenUp(string paymentKey);

        void StoreResolved(string paymentKey, BandcampEmailRelease release);

        /// <summary>Records a failed read and returns when the next attempt is allowed (<see cref="DateTime.MaxValue"/> once given up).</summary>
        DateTime StoreFailure(string paymentKey, DateTime nowUtc, bool unusablePage = false);

        /// <summary>Until when all page reads are paused because Bandcamp pushed back.</summary>
        DateTime? PausedUntilUtc { get; }

        void Pause(DateTime untilUtc);

        /// <summary>
        /// Takes one page read from the process-wide budget: at most <paramref name="budget"/> reads per
        /// <see cref="BandcampEmailReleaseCache.BudgetWindow"/>, however many syncs run at once.
        /// </summary>
        bool TryTakeRead(DateTime nowUtc, int budget);

        /// <summary>Marks a claim's page as being read; false when another sync is already reading it.</summary>
        bool TryBeginRead(string paymentKey);

        void EndRead(string paymentKey);

        /// <summary>True the first time a reason is reported for a claim, so repeats can be logged quietly.</summary>
        bool FirstReport(string paymentKey, string reason);
    }

    public class BandcampEmailReleaseCache : IBandcampEmailReleaseCache
    {
        /// <summary>First retry delay after a failed read; doubles per failure.</summary>
        public static readonly TimeSpan FirstRetryDelay = TimeSpan.FromMinutes(30);

        /// <summary>Longest wait between reads of one claim's page.</summary>
        public static readonly TimeSpan MaxRetryDelay = TimeSpan.FromHours(24);

        /// <summary>How long all page reads stop after a challenge page or HTTP 429 without Retry-After.</summary>
        public static readonly TimeSpan ChallengePause = TimeSpan.FromHours(1);

        /// <summary>
        /// The window the page-read budget applies to. Shorter than Lidarr's shortest RSS interval
        /// (10 minutes), so every scheduled sync gets the full budget while overlapping syncs share it.
        /// </summary>
        public static readonly TimeSpan BudgetWindow = TimeSpan.FromMinutes(5);

        /// <summary>A claim whose page came back unusable this many times is not read again.</summary>
        public const int MaxUnusableReads = 3;

        private const int MaxEntries = 5000;

        private readonly ConcurrentDictionary<string, BandcampEmailRelease> _resolved = new();
        private readonly ConcurrentDictionary<string, Failure> _failures = new();
        private readonly ConcurrentDictionary<string, byte> _inFlight = new();
        private readonly ConcurrentDictionary<string, byte> _reported = new();
        private readonly Queue<DateTime> _reads = new();
        private readonly object _readsLock = new();
        private long _pausedUntilTicks;

        private readonly record struct Failure(int Count, int Unusable, DateTime RetryAfterUtc);

        public DateTime? PausedUntilUtc
        {
            get
            {
                var ticks = Interlocked.Read(ref _pausedUntilTicks);
                return ticks == 0 ? null : new DateTime(ticks, DateTimeKind.Utc);
            }
        }

        public BandcampEmailRelease? GetResolved(string paymentKey) =>
            _resolved.TryGetValue(paymentKey, out var release) ? release : null;

        public bool CanAttempt(string paymentKey, DateTime nowUtc) =>
            !_failures.TryGetValue(paymentKey, out var failure) || failure.RetryAfterUtc <= nowUtc;

        public bool IsGivenUp(string paymentKey) =>
            _failures.TryGetValue(paymentKey, out var failure) && failure.Unusable >= MaxUnusableReads;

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
                _ => Next(new Failure(0, 0, nowUtc)),
                (_, previous) => Next(previous));
            return entry.RetryAfterUtc;

            Failure Next(Failure previous)
            {
                var count = previous.Count + 1;
                var unusable = previous.Unusable + (unusablePage ? 1 : 0);
                if (unusable >= MaxUnusableReads)
                {
                    return new Failure(count, unusable, DateTime.MaxValue);
                }

                var delay = unusablePage
                    ? MaxRetryDelay
                    : TimeSpan.FromTicks(Math.Min(MaxRetryDelay.Ticks, FirstRetryDelay.Ticks << Math.Min(count - 1, 10)));
                return new Failure(count, unusable, nowUtc + delay);
            }
        }

        public void Pause(DateTime untilUtc)
        {
            var ticks = untilUtc.ToUniversalTime().Ticks;
            long current;
            do
            {
                current = Interlocked.Read(ref _pausedUntilTicks);
                if (current >= ticks)
                {
                    return;
                }
            }
            while (Interlocked.CompareExchange(ref _pausedUntilTicks, ticks, current) != current);
        }

        public bool TryTakeRead(DateTime nowUtc, int budget)
        {
            lock (_readsLock)
            {
                while (_reads.Count > 0 && _reads.Peek() <= nowUtc - BudgetWindow)
                {
                    _reads.Dequeue();
                }

                if (_reads.Count >= budget)
                {
                    return false;
                }

                _reads.Enqueue(nowUtc);
                return true;
            }
        }

        public bool TryBeginRead(string paymentKey) => _inFlight.TryAdd(paymentKey, 0);

        public void EndRead(string paymentKey) => _inFlight.TryRemove(paymentKey, out _);

        public bool FirstReport(string paymentKey, string reason)
        {
            if (_reported.Count >= MaxEntries)
            {
                _reported.Clear();
            }

            return _reported.TryAdd(paymentKey + "|" + reason, 0);
        }
    }
}
