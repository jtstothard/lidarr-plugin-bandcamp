using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace NzbDrone.Core.Indexers.BandcampEmail
{
    /// <summary>
    /// Reads Bandcamp download emails from a mailbox, read-only. Implementations must open the folder
    /// read-only, fetch with peek semantics (never set <c>\Seen</c>) and never store flags, copy, move,
    /// delete or expunge.
    /// </summary>
    public interface IBandcampMailboxReader
    {
        /// <summary>
        /// Logs in, opens the folder read-only and returns the Bandcamp download emails received since
        /// <see cref="BandcampMailboxQuery.SinceUtc"/>, newest first.
        /// </summary>
        Task<BandcampMailboxReadResult> ReadDownloadEmailsAsync(BandcampMailboxQuery query, CancellationToken cancellationToken = default);

        /// <summary>Logs in and opens the folder read-only, without fetching any message. Returns the number of matches.</summary>
        Task<int> TestAsync(BandcampMailboxQuery query, CancellationToken cancellationToken = default);
    }

    public sealed class BandcampMailboxQuery
    {
        public string Host { get; init; } = string.Empty;
        public int Port { get; init; }
        public BandcampImapSecurity Security { get; init; }
        public string Username { get; init; } = string.Empty;
        public string Password { get; init; } = string.Empty;
        public string Folder { get; init; } = "INBOX";
        public DateTime SinceUtc { get; init; }

        /// <summary>Only messages carrying the IMAP <c>\Flagged</c> flag (Gmail: starred). Searched on, never set.</summary>
        public bool OnlyFlagged { get; init; }

        /// <summary>The most recent matching messages to look at in one read.</summary>
        public int MaxMessages { get; init; } = 100;

        // Never print credentials.
        public override string ToString() => $"IMAP {Host}:{Port} folder '{Folder}'";
    }

    public sealed class BandcampMailboxReadResult
    {
        public IReadOnlyList<BandcampDownloadEmail> Emails { get; init; } = Array.Empty<BandcampDownloadEmail>();

        /// <summary>Messages the server search matched in the lookback window.</summary>
        public int Matched { get; init; }

        /// <summary>Message bodies fetched in this read (the rest were already parsed).</summary>
        public int Fetched { get; init; }
    }

    public enum BandcampMailboxProblem
    {
        Connection,
        Tls,
        Authentication,
        FolderNotFound,
        Protocol
    }

    /// <summary>
    /// A mailbox failure with a message that is safe to show and log: no credentials, addresses, server
    /// responses or message content. The underlying exception is deliberately not attached.
    /// </summary>
    public sealed class BandcampMailboxException : Exception
    {
        public BandcampMailboxException(BandcampMailboxProblem problem, string message)
            : base(message)
        {
            Problem = problem;
        }

        public BandcampMailboxProblem Problem { get; }
    }
}
