using System;
using System.Collections.Concurrent;
using System.IO;
using Moq;
using NLog;
using NzbDrone.Common.Disk;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Download;
using NzbDrone.Core.Download.Clients.Bandcamp;
using NzbDrone.Core.Download.Clients.Bandcamp.Session;
using NzbDrone.Core.Localization;
using NzbDrone.Core.Music;
using NzbDrone.Core.RemotePathMappings;
using Xunit;

namespace Lidarr.Plugin.Bandcamp.Test.Download.Clients.Bandcamp
{
    /// <summary>
    /// Live 2026-12-10: Unraid's NFS server held each imported file open as .fuse_hidden for minutes,
    /// so Lidarr's post-import delete failed and the empty working folder stayed behind.
    /// </summary>
    public class BandcampWorkingFolderSweeperFixture : IDisposable
    {
        private static readonly Logger Logger = LogManager.GetCurrentClassLogger();
        private readonly string _root = Path.Combine(Path.GetTempPath(), "bandcamp-sweep-tests", Guid.NewGuid().ToString("N"));
        private readonly DateTime _now = DateTime.UtcNow;

        public BandcampWorkingFolderSweeperFixture()
        {
            Directory.CreateDirectory(_root);
        }

        [Fact]
        public void RemovesOnlyOldEmptyUntrackedWorkingFolders()
        {
            var leftover = Folder("Arms & Hearts - Surrender (Chris Farren cover)-08d709ff", ageMinutes: 30);
            var stillHeld = Folder("Colour Me Wednesday - Blossom-5c8402aa", ageMinutes: 30);
            File.WriteAllText(Path.Combine(stillHeld, ".fuse_hidden02458dcb00003cea"), "open on the NAS");
            Directory.SetLastWriteTimeUtc(stillHeld, _now.AddMinutes(-30)); // only its content may keep it
            var fresh = Folder("Artist - Fresh-0123abcd", ageMinutes: 2);
            var tracked = Folder("Artist - Downloading-89abcdef", ageMinutes: 30);
            var notOurs = Folder("Some Album (2019)", ageMinutes: 30);
            var upperHex = Folder("Artist - Album-0123ABCD", ageMinutes: 30);

            var removed = BandcampWorkingFolderSweeper.Sweep(_root, new[] { tracked, null }, _now, Logger);

            Assert.Equal(1, removed);
            Assert.False(Directory.Exists(leftover));
            Assert.True(Directory.Exists(stillHeld));
            Assert.True(Directory.Exists(fresh));
            Assert.True(Directory.Exists(tracked));
            Assert.True(Directory.Exists(notOurs));
            Assert.True(Directory.Exists(upperHex));
        }

        [Fact]
        public void NeverLooksBelowTheDownloadRoot()
        {
            var nested = Path.Combine(Folder("Artist - Album-0123abcd", ageMinutes: 30), "Disc 1-89abcdef");
            Directory.CreateDirectory(nested);
            Directory.SetLastWriteTimeUtc(nested, _now.AddMinutes(-30));

            Assert.Equal(0, BandcampWorkingFolderSweeper.Sweep(_root, Array.Empty<string>(), _now, Logger));
            Assert.True(Directory.Exists(nested));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("/nonexistent/bandcamp-sweep-root")]
        public void MissingRoot_DoesNothing(string? root)
        {
            Assert.Equal(0, BandcampWorkingFolderSweeper.Sweep(root, Array.Empty<string>(), _now, Logger));
        }

        [Fact]
        public void ClientRemoveItem_SweepsLeftoversButKeepsTrackedDownloads()
        {
            var leftover = Folder("Old - Release-0123abcd", ageMinutes: 30);
            var trackedPath = Folder("Current - Release-89abcdef", ageMinutes: 30);
            var queue = new Mock<IBandcampDownloadQueue>();
            queue.Setup(q => q.GetItems()).Returns(new ConcurrentDictionary<string, BandcampDownloadItem>
            {
                ["current"] = new BandcampDownloadItem { DownloadId = "current", OutputPath = trackedPath }
            });
            var client = new BandcampDownloadClient(
                queue.Object,
                Mock.Of<IBandcampSessionProviderRegistry>(),
                Mock.Of<IAlbumService>(),
                Mock.Of<IReleaseService>(),
                Mock.Of<ITrackService>(),
                Mock.Of<IConfigService>(),
                Mock.Of<IDiskProvider>(),
                Mock.Of<IRemotePathMappingService>(),
                Mock.Of<ILocalizationService>(),
                Logger)
            {
                Definition = new DownloadClientDefinition
                {
                    Id = 1,
                    Name = "Bandcamp",
                    Settings = new BandcampDownloadSettings { DownloadPath = _root }
                }
            };

            client.RemoveItem(new DownloadClientItem { DownloadId = "finished" }, deleteData: false);

            Assert.False(Directory.Exists(leftover));
            Assert.True(Directory.Exists(trackedPath));
            queue.Verify(q => q.RemoveItem("finished"), Times.Once);
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch
            {
                // best effort cleanup
            }
        }

        private string Folder(string name, int ageMinutes)
        {
            var path = Path.Combine(_root, name);
            Directory.CreateDirectory(path);
            Directory.SetLastWriteTimeUtc(path, _now.AddMinutes(-ageMinutes));
            return path;
        }
    }
}
