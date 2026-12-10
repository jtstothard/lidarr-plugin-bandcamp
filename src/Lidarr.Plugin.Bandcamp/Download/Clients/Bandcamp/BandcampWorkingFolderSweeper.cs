using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NLog;

namespace NzbDrone.Core.Download.Clients.Bandcamp
{
    /// <summary>
    /// Removes the plugin's own empty working folders that Lidarr's post-import delete left behind.
    /// On an Unraid NFS share the server can keep a moved file open for minutes as
    /// <c>.fuse_hidden*</c>, so Lidarr's "delete data" fails with "Directory not empty" and the folder
    /// stays after the hidden file goes. Only folders this client creates
    /// (<c>&lt;title&gt;-&lt;8 hex&gt;</c>, directly under the download root) that are completely
    /// empty, older than <see cref="MinimumAge"/> and not used by a tracked download are removed.
    /// </summary>
    internal static class BandcampWorkingFolderSweeper
    {
        internal static readonly TimeSpan MinimumAge = TimeSpan.FromMinutes(10);

        private static readonly Regex WorkingFolderName = new(@"-[0-9a-f]{8}$", RegexOptions.Compiled);

        public static int Sweep(string? downloadRoot, IEnumerable<string?> activeOutputPaths, DateTime utcNow, Logger logger)
        {
            if (string.IsNullOrWhiteSpace(downloadRoot) || !Directory.Exists(downloadRoot))
            {
                return 0;
            }

            var active = new HashSet<string>(
                activeOutputPaths.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => Path.GetFullPath(p!).TrimEnd(Path.DirectorySeparatorChar)),
                StringComparer.Ordinal);
            var removed = 0;

            IEnumerable<string> candidates;
            try
            {
                candidates = Directory.EnumerateDirectories(downloadRoot).ToList();
            }
            catch (Exception ex)
            {
                logger.Debug(ex, "Bandcamp download client: Could not list {0} for leftover working folders", downloadRoot);
                return 0;
            }

            foreach (var folder in candidates)
            {
                try
                {
                    var full = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar);
                    if (!WorkingFolderName.IsMatch(Path.GetFileName(full)) ||
                        active.Contains(full) ||
                        utcNow - Directory.GetLastWriteTimeUtc(full) < MinimumAge ||
                        Directory.EnumerateFileSystemEntries(full).Any())
                    {
                        continue;
                    }

                    // Non-recursive: fails rather than deleting anything that appeared since the check.
                    Directory.Delete(full, recursive: false);
                    removed++;
                    logger.Debug("Bandcamp download client: Removed empty leftover working folder {0}", Path.GetFileName(full));
                }
                catch (Exception ex)
                {
                    logger.Debug(ex, "Bandcamp download client: Left working folder {0} in place", Path.GetFileName(folder));
                }
            }

            return removed;
        }
    }
}
