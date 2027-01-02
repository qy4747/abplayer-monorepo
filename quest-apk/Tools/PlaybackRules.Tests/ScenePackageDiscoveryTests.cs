using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using ABPlayer;
using Xunit;

namespace PlaybackRules.Tests
{
    public sealed class ScenePackageDiscoveryTests : IDisposable
    {
        readonly string root;

        public ScenePackageDiscoveryTests()
        {
            root = Path.Combine(Path.GetTempPath(), "abp-scene-discovery-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(root))
                    Directory.Delete(root, true);
            }
            catch { }
        }

        string WriteFile(string relativePath, byte[] bytes)
        {
            string full = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
            string dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllBytes(full, bytes);
            return full;
        }

        static byte[] UnityBytes(string tag) => Encoding.UTF8.GetBytes("UnityFS\0" + tag);
        static byte[] CreatorBytes(string tag) => Encoding.UTF8.GetBytes("ABPSC001" + tag);

        [Fact]
        public void EnumeratePackages_FindsNestedSubfoldersAndAnyLanguageAndSkipsJunk()
        {
            WriteFile("danmaku-audience.abscene", UnityBytes("root-official"));
            WriteFile("MyRoom.abscene", CreatorBytes("root-en"));
            WriteFile("Creators/user-baiyujing.abscene", CreatorBytes("creator-en"));
            WriteFile("Creators/3期/春草放映室.abscene", CreatorBytes("creator-zh-nested"));
            WriteFile("Creators/3期/Nested/Room (1).ABSCENE", CreatorBytes("creator-upper-ext"));
            WriteFile("外置场景包3期/子目录/世界末日倒计时.abscene", UnityBytes("official-zh-nested"));

            // Junk / ignored files
            WriteFile("empty.abscene", Array.Empty<byte>());
            WriteFile(".hidden.abscene", CreatorBytes("hidden-file"));
            WriteFile("Creators/._春草放映室.abscene", CreatorBytes("apple-double"));
            WriteFile("__MACOSX/Creators/春草放映室.abscene", CreatorBytes("macosx-junk"));
            WriteFile(".Trash/old.abscene", CreatorBytes("trash-junk"));
            WriteFile("Creators/note.txt", Encoding.UTF8.GetBytes("not a scene"));
            WriteFile("a/b/c/d/e/f/g/too-deep.abscene", CreatorBytes("depth-7"));

            var scanned = ScenePackageDiscovery.EnumeratePackages(root);
            var paths = new HashSet<string>(StringComparer.Ordinal);
            foreach (var f in scanned) paths.Add(f.NormalizedPath);

            Assert.Equal(6, paths.Count);
            Assert.Contains("danmaku-audience.abscene", paths);
            Assert.Contains("MyRoom.abscene", paths);
            Assert.Contains("Creators/user-baiyujing.abscene", paths);
            Assert.Contains("Creators/3期/春草放映室.abscene", paths);
            Assert.Contains("Creators/3期/Nested/Room (1).ABSCENE", paths);
            Assert.Contains("外置场景包3期/子目录/世界末日倒计时.abscene", paths);
        }

        [Fact]
        public void OrderForCreatorDiscovery_PrioritizesCreatorsThenCreatorsSubdirsThenRootThenOtherSubdirs()
        {
            WriteFile("Other/sub.abscene", CreatorBytes("other"));
            WriteFile("root.abscene", CreatorBytes("root"));
            WriteFile("Creators/3期/nested.abscene", CreatorBytes("nested"));
            WriteFile("Creators/direct.abscene", CreatorBytes("direct"));

            var ordered = ScenePackageDiscovery.OrderForCreatorDiscovery(ScenePackageDiscovery.EnumeratePackages(root));
            Assert.Equal(
                new[] { "Creators/direct.abscene", "Creators/3期/nested.abscene", "root.abscene", "Other/sub.abscene" },
                ordered.ConvertAll(f => f.NormalizedPath));
        }

        [Fact]
        public void ResolveOfficialFile_MatchesEnglishAndChineseInAnySubfolderAndIgnoresZeroBytePlaceholders()
        {
            // Zero-byte placeholder in root must not shadow valid files elsewhere.
            WriteFile("last-bell.abscene", Array.Empty<byte>());
            WriteFile("Creators/3期/世界末日倒计时.abscene", UnityBytes("last-bell-zh"));
            WriteFile("Creators/ABPlayer-Official-Scenes/Ink-Frame.ABSCENE", UnityBytes("ink-en-upper"));
            WriteFile("外置场景包/弹幕观众席 (1).abscene", UnityBytes("audience-copy"));
            // A packed creator file with an official scene's title must never hijack the official slot.
            WriteFile("对街巨幕.abscene", CreatorBytes("creator-not-official"));
            WriteFile("Creators/rain-crossing.abscene", UnityBytes("rain-in-creators"));

            var scanned = ScenePackageDiscovery.OrderForOfficialDiscovery(ScenePackageDiscovery.EnumeratePackages(root));
            var all = new[]
            {
                new OfficialSceneDescriptor("last-bell", "世界末日倒计时"),
                new OfficialSceneDescriptor("ink-frame", "漫画格世界"),
                new OfficialSceneDescriptor("danmaku-audience", "弹幕观众席"),
                new OfficialSceneDescriptor("rain-crossing", "对街巨幕"),
            };

            var lastBell = ScenePackageDiscovery.ResolveOfficialFile(root, scanned, all[0], all);
            var inkFrame = ScenePackageDiscovery.ResolveOfficialFile(root, scanned, all[1], all);
            var audience = ScenePackageDiscovery.ResolveOfficialFile(root, scanned, all[2], all);
            var rain = ScenePackageDiscovery.ResolveOfficialFile(root, scanned, all[3], all);

            Assert.True(lastBell.HasValue);
            Assert.Equal("Creators/3期/世界末日倒计时.abscene", lastBell.Value.NormalizedPath);
            Assert.True(inkFrame.HasValue);
            Assert.Equal("Creators/ABPlayer-Official-Scenes/Ink-Frame.ABSCENE", inkFrame.Value.NormalizedPath);
            Assert.True(audience.HasValue);
            Assert.Equal("外置场景包/弹幕观众席 (1).abscene", audience.Value.NormalizedPath);
            Assert.True(rain.HasValue);
            Assert.Equal("Creators/rain-crossing.abscene", rain.Value.NormalizedPath);
        }

        [Fact]
        public void ResolveOfficialFile_SupportsEnglishTitleAndHashFallbackWithoutCrossMatching()
        {
            byte[] payload = UnityBytes("unique-official-payload");
            string renamedPath = WriteFile("Creators/随机中文名.abscene", payload);
            string digest = ScenePackageDiscovery.ComputeSha256(renamedPath);

            // Another file with the same bytes is explicitly named after another official scene -> must not be stolen.
            WriteFile("ink-frame.abscene", payload);
            // A legacy creator pair with the same bytes -> must not be stolen.
            WriteFile("Creators/user-legacy.abscene", payload);
            WriteFile("Creators/user-legacy.json", Encoding.UTF8.GetBytes("{\"id\":\"user-legacy\"}"));

            var scanned = ScenePackageDiscovery.OrderForOfficialDiscovery(ScenePackageDiscovery.EnumeratePackages(root));
            var all = new[]
            {
                new OfficialSceneDescriptor("last-bell", "Doomsday Rooftop", payload.Length, digest),
                new OfficialSceneDescriptor("ink-frame", "漫画格世界"),
            };

            var resolved = ScenePackageDiscovery.ResolveOfficialFile(root, scanned, all[0], all);
            Assert.True(resolved.HasValue);
            Assert.Equal("Creators/随机中文名.abscene", resolved.Value.NormalizedPath);

            // Duplicate digest across two official scenes disables ambiguous hash fallback.
            var dupAll = new[]
            {
                new OfficialSceneDescriptor("last-bell", "Doomsday Rooftop", payload.Length, digest),
                new OfficialSceneDescriptor("rain-crossing", "对街巨幕", payload.Length, digest),
            };
            var ambiguous = ScenePackageDiscovery.ResolveOfficialFile(root, scanned, dupAll[0], dupAll);
            Assert.False(ambiguous.HasValue);

            // English title match works in any folder.
            WriteFile("Sub/Doomsday Rooftop.abscene", UnityBytes("en-title"));
            var scanned2 = ScenePackageDiscovery.OrderForOfficialDiscovery(ScenePackageDiscovery.EnumeratePackages(root));
            var byEnTitle = ScenePackageDiscovery.ResolveOfficialFile(root, scanned2, dupAll[0], dupAll);
            Assert.True(byEnTitle.HasValue);
            Assert.Equal("Sub/Doomsday Rooftop.abscene", byEnTitle.Value.NormalizedPath);
        }

        [Fact]
        public void ResolveOfficialFile_ReportsCorruptExactNameAsFallbackAndPrefersValidCopy()
        {
            WriteFile("rain-crossing.abscene", new byte[] { 0, 0, 0, 0 });
            var official = new OfficialSceneDescriptor("rain-crossing", "对街巨幕");
            var scanned1 = ScenePackageDiscovery.OrderForOfficialDiscovery(ScenePackageDiscovery.EnumeratePackages(root));
            var corruptOnly = ScenePackageDiscovery.ResolveOfficialFile(root, scanned1, official);
            Assert.True(corruptOnly.HasValue);
            Assert.Equal("rain-crossing.abscene", corruptOnly.Value.NormalizedPath);
            Assert.Equal(PackageHeaderKind.Unknown, ScenePackageDiscovery.PeekHeader(corruptOnly.Value.FullPath));

            // Dropping a valid UnityFS copy in a subfolder beats the corrupt file.
            WriteFile("Creators/对街巨幕.abscene", UnityBytes("valid-rain"));
            var scanned2 = ScenePackageDiscovery.OrderForOfficialDiscovery(ScenePackageDiscovery.EnumeratePackages(root));
            var upgraded = ScenePackageDiscovery.ResolveOfficialFile(root, scanned2, official);
            Assert.True(upgraded.HasValue);
            Assert.Equal("Creators/对街巨幕.abscene", upgraded.Value.NormalizedPath);
            Assert.Equal(PackageHeaderKind.UnityFS, ScenePackageDiscovery.PeekHeader(upgraded.Value.FullPath));
        }

        [Fact]
        public void IsValidExportFileTitle_AllowsBothEnglishAndChinese()
        {
            Assert.True(ScenePackageDiscovery.IsValidExportFileTitle("English"));
            Assert.True(ScenePackageDiscovery.IsValidExportFileTitle("Neon Cinema 02"));
            Assert.True(ScenePackageDiscovery.IsValidExportFileTitle("翡翠画廊"));
            Assert.True(ScenePackageDiscovery.IsValidExportFileTitle("3期 · 白玉京"));

            Assert.False(ScenePackageDiscovery.IsValidExportFileTitle(""));
            Assert.False(ScenePackageDiscovery.IsValidExportFileTitle("   "));
            Assert.False(ScenePackageDiscovery.IsValidExportFileTitle(".hidden"));
            Assert.False(ScenePackageDiscovery.IsValidExportFileTitle("../越界"));
            Assert.False(ScenePackageDiscovery.IsValidExportFileTitle("含:冒号"));
            Assert.False(ScenePackageDiscovery.IsValidExportFileTitle("副本.abscene"));
            Assert.False(ScenePackageDiscovery.IsValidExportFileTitle(" 影院"));
            Assert.False(ScenePackageDiscovery.IsValidExportFileTitle(new string('A', 33)));
        }
    }
}
