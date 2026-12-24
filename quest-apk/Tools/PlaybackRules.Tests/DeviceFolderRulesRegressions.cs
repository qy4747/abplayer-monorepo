using System.Collections.Generic;
using Xunit;

namespace ABPlayer.Tests
{
    public sealed class DeviceFolderRulesRegressions
    {
        [Theory]
        [InlineData(false, "bilibili", false, true, true)]
        [InlineData(false, "bilibili", true, true, false)]
        [InlineData(false, "bilibili", false, false, false)]
        [InlineData(false, "local", false, true, true)]
        [InlineData(false, "cloud_drive", false, true, true)]
        [InlineData(false, "emby", false, true, true)]
        [InlineData(false, "ext_source", false, true, true)]
        [InlineData(false, "ext_source", false, false, false)]
        [InlineData(false, "device_local", false, true, true)]
        [InlineData(true, "", false, true, true)]
        [InlineData(true, null, false, false, false)]
        [InlineData(false, "", false, true, false)]
        public void UnifiedEndModeAppliesToAllSeekableVodSources(
            bool isExternalLaunch, string source, bool isBiliLive, bool seekable, bool expected)
        {
            Assert.Equal(expected, DeviceFolderRules.SupportsPlaybackEndMode(isExternalLaunch, source, isBiliLive, seekable));
        }

        [Theory]
        [InlineData("EP01.mp4", DeviceMediaKind.Video)]
        [InlineData("movie.MKV", DeviceMediaKind.Video)]
        [InlineData("clip.webm", DeviceMediaKind.Video)]
        [InlineData("IMG_0001.JPG", DeviceMediaKind.Photo)]
        [InlineData("cover.webp", DeviceMediaKind.Photo)]
        [InlineData("01 - Track.flac", DeviceMediaKind.Music)]
        [InlineData("song.mp3", DeviceMediaKind.Music)]
        [InlineData("Volume 01.cbz", DeviceMediaKind.Archive)]
        [InlineData("chapter.zip", DeviceMediaKind.Archive)]
        [InlineData(".hidden.mp4", DeviceMediaKind.Other)]
        [InlineData("notes.txt", DeviceMediaKind.Other)]
        public void ClassifiesAllSupportedHeadsetMediaKinds(string filename, DeviceMediaKind expected)
        {
            Assert.Equal(expected, DeviceFolderRules.ClassifyFilename(filename));
            Assert.Equal(expected != DeviceMediaKind.Other, DeviceFolderRules.IsSupportedMediaFilename(filename));
        }

        [Fact]
        public void BuildsNaturalSortedDeduplicatedFolderTreeAndExcludesSystemDirs()
        {
            var records = new List<DeviceMediaRecord>
            {
                new() { Name = "EP10.mp4", RelativeFolder = "Download/Anime", FilePath = "/storage/emulated/0/Download/Anime/EP10.mp4", Kind = DeviceMediaKind.Video, SizeBytes = 100 },
                new() { Name = "EP2.mp4", RelativeFolder = "Download/Anime/", FilePath = "/storage/emulated/0/Download/Anime/EP2.mp4", Kind = DeviceMediaKind.Video, SizeBytes = 200 },
                // Duplicate from direct walk after MediaStore: same FilePath must deduplicate.
                new() { Name = "EP2.mp4", RelativeFolder = "Download/Anime", FilePath = "/storage/emulated/0/Download/Anime/EP2.mp4", Kind = DeviceMediaKind.Video, SizeBytes = 200 },
                new() { Name = "vol1.cbz", RelativeFolder = "Download/Anime", FilePath = "/storage/emulated/0/Download/Anime/vol1.cbz", Kind = DeviceMediaKind.Archive, SizeBytes = 50 },
                new() { Name = "01.jpg", RelativeFolder = "Pictures/Trip", ContentUri = "content://media/external/images/media/11", Kind = DeviceMediaKind.Photo, SizeBytes = 10 },
                new() { Name = "ost.flac", RelativeFolder = "Music", FilePath = "/storage/emulated/0/Music/ost.flac", Kind = DeviceMediaKind.Music, SizeBytes = 30 },
                // Excluded system / hidden directories must never appear.
                new() { Name = "cache.mp4", RelativeFolder = "Android/obb/com.game", FilePath = "/storage/emulated/0/Android/obb/com.game/cache.mp4", Kind = DeviceMediaKind.Video },
                new() { Name = "thumb.jpg", RelativeFolder = "DCIM/.thumbnails", FilePath = "/storage/emulated/0/DCIM/.thumbnails/thumb.jpg", Kind = DeviceMediaKind.Photo },
                // App-private Media directory under Android/data/com.abplayer.vr/files/Media is allowed.
                new() { Name = "demo.mp4", RelativeFolder = "Android/data/com.abplayer.vr/files/Media", FilePath = "/storage/emulated/0/Android/data/com.abplayer.vr/files/Media/demo.mp4", Kind = DeviceMediaKind.Video }
            };

            var root = DeviceFolderRules.BuildFolderTree(records);
            Assert.Equal(3, root.VideoCount);
            Assert.Equal(1, root.PhotoCount);
            Assert.Equal(1, root.MusicCount);
            Assert.Equal(1, root.ArchiveCount);

            var anime = DeviceFolderRules.FindFolder(root, "Download/Anime");
            Assert.NotNull(anime);
            Assert.Equal(3, anime.Files.Count);
            Assert.Equal("EP2.mp4", anime.Files[0].Name);
            Assert.Equal("EP10.mp4", anime.Files[1].Name);
            Assert.Equal("vol1.cbz", anime.Files[2].Name);
            Assert.Equal("2 视频 · 1 漫画", DeviceFolderRules.FormatFolderSummary(anime));

            Assert.Null(DeviceFolderRules.FindFolder(root, "Android/obb/com.game"));
            Assert.Null(DeviceFolderRules.FindFolder(root, "DCIM/.thumbnails"));
            Assert.NotNull(DeviceFolderRules.FindFolder(root, "Android/data/com.abplayer.vr/files/Media"));
        }

        [Fact]
        public void ExternalLocalResumeIdAcceptsFileAndContentUrisOnly()
        {
            Assert.StartsWith("device-ext:path:", DeviceFolderRules.ExternalLocalResumeId("file:///storage/emulated/0/Movies/A.mp4"));
            Assert.Equal("device-ext:uri:content://media/external/video/media/42",
                DeviceFolderRules.ExternalLocalResumeId("content://media/external/video/media/42"));
            Assert.Equal("", DeviceFolderRules.ExternalLocalResumeId("https://example.com/a.mp4"));
            Assert.Equal("", DeviceFolderRules.ExternalLocalResumeId("http://127.0.0.1:18791/media/a.mp4"));
        }

        [Fact]
        public void BreadcrumbAndParentFolderWorkAcrossDepths()
        {
            Assert.Equal("头显本地", DeviceFolderRules.BuildBreadcrumb(""));
            Assert.Equal("头显本地  /  Movies", DeviceFolderRules.BuildBreadcrumb("Movies"));
            Assert.Equal("Download  /  Anime", DeviceFolderRules.BuildBreadcrumb("Download/Anime"));
            Assert.Equal("Anime  /  S1", DeviceFolderRules.BuildBreadcrumb("Download/Anime/S1"));
            Assert.Equal("Download/Anime", DeviceFolderRules.ParentFolder("Download/Anime/S1"));
            Assert.Equal("", DeviceFolderRules.ParentFolder("Movies"));
        }
    }
}
