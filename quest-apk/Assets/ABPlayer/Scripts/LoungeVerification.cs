#if UNITY_EDITOR
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using UnityEngine;
using UnityEngine.SceneManagement;
using Provider = ABPlayer.ExternalSourceClient.LoungeProvider;

namespace ABPlayer
{
    public static class LoungeVerification
    {
        public static IEnumerator Run(CatalogHomeView home, string directory) => Drive(LoungeRoom.Verify(home, directory));

        public static IEnumerator VerifyBiliMusic(BilibiliClient client) => Drive(CheckBiliMusic(client));

        static IEnumerator CheckBiliMusic(BilibiliClient client)
        {
            bool loaded = false;
            yield return client.EnsureFavoriteFolders(ok => loaded = ok);
            if (!loaded) throw new Exception("B站 test folder listing failed");
            var ids = new HashSet<string>();
            var source = new BilibiliClient.FavoriteMusic(client, ids);
            LoungeListing list = null;
            yield return source.Browse(new LoungeQuery(), (l, _) => list = l);
            if (list?.Items.Count != 0) throw new Exception("Unselected B站 music folders visible");
            ids.Add("952700102");
            yield return source.Browse(new LoungeQuery(), (l, _) => list = l);
            if (list?.Items.Count != 1 || list.Items[0].Title != "VR精选")
                throw new Exception("B站 folder selection failed");
            LoungeDetail album = null;
            yield return source.Detail(list.Items[0], (d, _) => album = d);
            var tracks = album?.Routes[0].items;
            if (tracks?.Count != 2 || tracks[0].Episode != "2000000" || tracks[1].Episode != "3000000" ||
                tracks[1].Title != "副校准段") throw new Exception("B站 playlist lost pagination or multi-part tracks");
            LoungeSong song = null;
            yield return source.Play(tracks[1], "", (s, _) => song = s);
            if (song?.Audio?.Id != "3000000" || !song.Audio.Url.EndsWith("/media/a.mp4") ||
                song.Mime != "audio/mp4" || song.Audio.Headers.ContainsKey("Cookie") || !song.Audio.Headers.ContainsKey("Referer"))
                throw new Exception("B站 music did not select the independent P2 audio track");
            LoungeLyrics lyrics = null;
            yield return source.Lyrics(tracks[1], song, l => lyrics = l);
            if (lyrics?.Lines.Count != 2 || !lyrics.Lines[0].text.StartsWith("P2") || lyrics.Lines[1].ms != 14000)
                throw new Exception("B站 P2 subtitle timing or language failed");

            ids.Add("952700101");
            yield return source.Browse(new LoungeQuery(), (l, _) => list = l);
            string error = "";
            yield return source.Detail(list.Items.Single(i => i.Id == "952700101"), (d, e) => { album = d; error = e; });
            tracks = album?.Routes[0].items;
            if (tracks?.Count != 379 || tracks[100].Title != "收藏 100" || tracks[100].Episode != null ||
                tracks[101].Id != "BV1fav000102" || tracks[101].Episode != "4000000001" ||
                tracks[280].Title != "曲目 180" || tracks[280].Index != 180 || tracks[280].Seconds != 240 ||
                tracks[378].Id != "BV1fav000200")
                throw new Exception("B站 single view failure broke favorite playlist: " + error);
            yield return source.Play(tracks[280], "", (s, _) => song = s);
            if (song?.Audio?.Id != "4000000180") throw new Exception("B站 music selected the wrong part");
            song = null;
            yield return source.Play(tracks[100], "", (s, _) => song = s);
            if (song?.Audio?.Id != "2000000") throw new Exception("B站 deferred favorite playback failed");
        }

        // The editor verification runner pumps enumerators itself, outside the runtime coroutine scheduler.
        static IEnumerator Drive(IEnumerator steps)
        {
            while (steps.MoveNext())
            {
                if (steps.Current is IEnumerator nested) yield return Drive(nested);
                else if (steps.Current is AsyncOperation operation)
                {
                    while (!operation.isDone) yield return null;
                }
                else yield return null;
            }
        }
    }

    internal sealed partial class LoungeComicReader
    {
        // Exercises the real unified Stereo OVROverlay (Full-SBS) pipeline for both Route 1 (PC)
        // and Route 2 (On-Device) in PlayMode without requiring live RTX or blocking native inference.
        internal bool VerifyDualRouteStereoOverlay()
        {
            if (!StereoEnabled || webtoon) return false;
            RenderCurrentPages();

            var mono0 = pages?.Get(page);
            bool pair = Spread && page + 1 < TotalPages;
            var mono1 = pair ? pages?.Get(page + 1) : null;
            if (!mono0 || (pair && !mono1)) return false;

            // 1) Verify Route 2 (On-Device) reads effective StereoStrength / Convergence / DepthContrast
            //    and bakes into the unified Full-SBS Stereo OVROverlay.
            var playerDepth = MyVulkanSurfacePlugin.Instance ? MyVulkanSurfacePlugin.Instance.OnDeviceDepth : null;
            float prevS = playerDepth ? playerDepth.StereoStrength : PlayerPrefs.GetFloat(OnDeviceDepthController.StrengthPrefsKey, OnDeviceDepthController.DefaultStereoStrength);
            float prevC = playerDepth ? playerDepth.Convergence : PlayerPrefs.GetFloat(OnDeviceDepthController.ConvergencePrefsKey, OnDeviceDepthController.DefaultConvergence);
            float prevK = playerDepth ? playerDepth.DepthContrast : PlayerPrefs.GetFloat(OnDeviceDepthController.DepthContrastPrefsKey, OnDeviceDepthController.DefaultDepthContrast);
            bool hadS = PlayerPrefs.HasKey(OnDeviceDepthController.StrengthPrefsKey);
            bool hadC = PlayerPrefs.HasKey(OnDeviceDepthController.ConvergencePrefsKey);
            bool hadK = PlayerPrefs.HasKey(OnDeviceDepthController.DepthContrastPrefsKey);

            const float testStrength = 0.024f;
            const float testConvergence = 0.62f;
            const float testContrast = 1.15f;

            try
            {
                if (playerDepth)
                {
                    playerDepth.SetStereoStrength(testStrength, persist: false);
                    playerDepth.SetConvergence(testConvergence, persist: false);
                    playerDepth.SetDepthContrast(testContrast, persist: false);
                }
                else
                {
                    PlayerPrefs.SetFloat(OnDeviceDepthController.StrengthPrefsKey, testStrength);
                    PlayerPrefs.SetFloat(OnDeviceDepthController.ConvergencePrefsKey, testConvergence);
                    PlayerPrefs.SetFloat(OnDeviceDepthController.DepthContrastPrefsKey, testContrast);
                }

                if (!BakeAndPresentOnDevice(mono0, mono1, Texture2D.grayTexture, pair ? Texture2D.blackTexture : null, pair))
                    return false;
                ActiveStereoRoute = ComicStereoRoute.OnDevice;
                RenderCurrentPages(); // Background page completion must never re-enable mono pages over Stereo OVROverlay.

                if (!VerifySharedStereoOverlayInvariants(pair)) return false;
                if (Mathf.Abs(LastAppliedStereoStrength - testStrength) > 0.0005f) return false;
                if (Mathf.Abs(LastAppliedConvergence - testConvergence) > 0.001f) return false;
                if (Mathf.Abs(LastAppliedDepthContrast - testContrast) > 0.005f) return false;

                // 2) Verify Route 1 (PC Full-SBS) shares the EXACT same Stereo OVROverlay & Full-SBS RT.
                var overlayBefore = StereoOverlay;
                var sbs0 = new Texture2D(mono0.width * 2, mono0.height, TextureFormat.RGBA32, false, false);
                var sbs1 = pair ? new Texture2D(mono1.width * 2, mono1.height, TextureFormat.RGBA32, false, false) : null;
                try
                {
                    if (!BakeAndPresentPcSbs(sbs0, sbs1, mono0, mono1, pair)) return false;
                    ActiveStereoRoute = ComicStereoRoute.PcSbs;
                    if (!ReferenceEquals(StereoOverlay, overlayBefore)) return false;
                    if (!VerifySharedStereoOverlayInvariants(pair)) return false;
                }
                finally
                {
                    UnityEngine.Object.Destroy(sbs0);
                    if (sbs1) UnityEngine.Object.Destroy(sbs1);
                }
            }
            finally
            {
                if (playerDepth)
                {
                    playerDepth.SetStereoStrength(prevS, persist: false);
                    playerDepth.SetConvergence(prevC, persist: false);
                    playerDepth.SetDepthContrast(prevK, persist: false);
                }
                else
                {
                    if (hadS) PlayerPrefs.SetFloat(OnDeviceDepthController.StrengthPrefsKey, prevS);
                    else PlayerPrefs.DeleteKey(OnDeviceDepthController.StrengthPrefsKey);
                    if (hadC) PlayerPrefs.SetFloat(OnDeviceDepthController.ConvergencePrefsKey, prevC);
                    else PlayerPrefs.DeleteKey(OnDeviceDepthController.ConvergencePrefsKey);
                    if (hadK) PlayerPrefs.SetFloat(OnDeviceDepthController.DepthContrastPrefsKey, prevK);
                    else PlayerPrefs.DeleteKey(OnDeviceDepthController.DepthContrastPrefsKey);
                }
            }

            if (pair && Rtl && !(ActiveStereoLayout.Page0.CanvasX > ActiveStereoLayout.Page1.CanvasX))
                return false;

            return true;
        }

        bool VerifySharedStereoOverlayInvariants(bool pair)
        {
            if (!stereoReady || !StereoOverlay || !StereoSbsTexture || !StereoSbsTexture.IsCreated()) return false;
            if (!StereoOverlay.overrideTextureRectMatrix) return false;
            if (StereoOverlay.srcRectLeft != new Rect(0f, 0f, 0.5f, 1f)) return false;
            if (StereoOverlay.srcRectRight != new Rect(0.5f, 0f, 0.5f, 1f)) return false;
            if (StereoOverlay.compositionDepth != StereoOverlayCompositionDepth) return false;
            if (!ReferenceEquals(StereoOverlay.textures[0], StereoSbsTexture)) return false;
            if ((StereoSbsTexture.width & 1) != 0) return false;
            if (!stereoQuadRenderer || !stereoQuadRenderer.enabled) return false;
            for (int i = 0; i < (pair ? 2 : 1); i++)
                if (printed[i] && printed[i].enabled) return false;
            return true;
        }
    }

    public sealed partial class CatalogHomeView
    {
        sealed class PlaylistFixture : ILoungeSource
        {
            public string Key => "fixture";
            public string Title => Key;
            public IEnumerator Browse(LoungeQuery query, Action<LoungeListing, string> done) => throw new NotSupportedException();
            public IEnumerator Detail(LoungeItem item, Action<LoungeDetail, string> done)
            {
                var detail = new LoungeDetail { Title = Title };
                detail.Routes.Add(("r", Title, Enumerable.Range(0, 100).Select(i =>
                    new LoungeItem { Source = this, Kind = LoungeKind.Track, Id = "track" + i, Title = "Track " + i }).ToList()));
                done(detail, "");
                yield break;
            }
        }

        internal IEnumerator VerifyBiliMusicMenu()
        {
            var client = Repository.Bilibili;
            if (!ExternalSourceRules.IsLoopbackOrigin(client.ResolveApiOrigin()))
                throw new InvalidOperationException("B站 music verification requires loopback");
            BilibiliQrStartResult qr = null;
            yield return client.StartQrLogin(result => qr = result);
            for (int i = 0; i < 3 && !client.LoggedIn; i++)
                yield return client.PollQrLogin(qr.QrCodeKey, _ => { });
            if (!client.LoggedIn || client.Mid != 9527001) throw new Exception("B站 fixture login failed");
            string key = BilibiliClient.FavoriteMusic.PrefKey(client.Mid);
            string lyrics = BilibiliClient.FavoriteMusic.LyricsKey(client.Mid);
            string oldFolders = PlayerPrefs.HasKey(key) ? PlayerPrefs.GetString(key) : null;
            int oldLyrics = PlayerPrefs.GetInt(lyrics, -1);
            try
            {
                PlayerPrefs.DeleteKey(key);
                PlayerPrefs.DeleteKey(lyrics);
                yield return LoungeVerification.VerifyBiliMusic(client);
                OpenLoungeMusic();
                OpenLoungeSourcePicker();
                void ChooseButton(string label) => popover.GetComponentsInChildren<UnityEngine.UI.Button>()
                    .Single(b => b.name == label).onClick.Invoke();
                ChooseButton("B站收藏夹");
                yield return LoungeRoom.WaitFor(() => popover && popover.name == "管理 B站收藏夹", "first folder picker");
                ChooseButton("VR精选  ·  3");
                ChooseButton("确定");
                yield return LoungeRoom.WaitFor(() => State.Loaded && State.Items.Count == 1, "only checked folder");
                if (BilibiliClient.FavoriteMusic.OnlineLyrics(client.Mid) || State.Items[0].Title != "VR精选")
                    throw new Exception("B站 music defaults");
                OpenBiliMusicFolders();
                ChooseButton("联网歌词  关");
                ChooseButton("取消");
                if (BilibiliClient.FavoriteMusic.OnlineLyrics(client.Mid)) throw new Exception("Cancelled lyrics consent saved");
                OpenBiliMusicFolders();
                ChooseButton("联网歌词  关");
                ChooseButton("确定");
                yield return LoungeRoom.WaitFor(() => State.Loaded && State.Items.Count == 1, "saved folder after lyrics opt-in");
                if (!BilibiliClient.FavoriteMusic.OnlineLyrics(client.Mid)) throw new Exception("Lyrics opt-in missing");
                OpenLoungeMedia(State.Items[0]);
                yield return LoungeRoom.WaitFor(() => loungePlaylistActive && State.Items.Count == 2, "B站 playlist");
                OpenLoungeMedia(State.Items[1]);
                var audio = LoungeAudioController.Instance;
                yield return LoungeRoom.WaitFor(() => audio.Lyrics?.Lines.Count == 2, "B站 music and lyrics");
                Navigate("bilibili");
                if (!audio.HasSong || audio.Queue.Count != 2 || MyVulkanSurfacePlugin.Instance.HasFrame)
                    throw new Exception("B站 music did not stay in the lounge player");
                client.Logout();
                if (audio.HasSong || audio.Queue.Count != 0) throw new Exception("B站 music survived account change");
            }
            finally
            {
                if (oldFolders == null) PlayerPrefs.DeleteKey(key); else PlayerPrefs.SetString(key, oldFolders);
                if (oldLyrics == -1) PlayerPrefs.DeleteKey(lyrics); else PlayerPrefs.SetInt(lyrics, oldLyrics);
                PlayerPrefs.Save();
            }
        }

        internal IEnumerator VerifyInlinePlaylist(string directory)
        {
            var album = new LoungeItem { Source = new PlaylistFixture(), Id = "album", Kind = LoungeKind.Album };
            void Check(bool ok, string label)
            {
                if (!ok) throw new InvalidOperationException("Inline playlist: " + label);
            }
            void ReplacePage()
            {
                State.Invalidate();
                loungeItemMap.Clear();
                State.Items.Add(WrapLoungeItem(loungeItemMap, album));
                State.Loaded = true;
            }
            ReplacePage();
            foreach (bool halfway in new[] { false, true })
            {
                var load = LoadLoungePlaylistInlineRoutine(album, ++loungeDetailVersion, false);
                Check(load.MoveNext(), "detail request");
                yield return load.Current;
                if (halfway) Check(load.MoveNext() && load.Current == null, "pause after 64 tracks");
                Check(State.Items.Count == 1 && loungeItemMap.Count == 1 && !loungePlaylistActive, "no partial publish");
                ReplacePage();
                Check(!load.MoveNext() && State.Items.Count == 1 && !loungePlaylistActive, "ignore obsolete response");
            }
            DrawGrid(true);
            var card = VisibleCards.First();
            var listFont = card.Title.font;
            Check(listFont != Style.cardTemplate.Title.font && listFont.fallbackFontAssetTable.Count >
                Style.cardTemplate.Title.font.fallbackFontAssetTable.Count, "list-only font fallback");
            card.Bind(new CatalogMedia { Source = DeviceFolderRules.SourceId, Uri = "fixture", Native = true });
            Check(card.transform.Find("Status").gameObject.activeSelf && card.Title.font == Style.cardTemplate.Title.font,
                "native badge and normal font on reuse");
            card.Bind(State.Items[0]);
            Check(!card.transform.Find("Status").gameObject.activeSelf && card.Title.font == listFont, "recycled badge and font");
            State.Next = "page2";
            int pendingAppend = ++State.Version;
            State.Loading = true;
            yield return LoadLoungePlaylistInlineRoutine(album, ++loungeDetailVersion, false);
            yield return null;
            Check(State.Version != pendingAppend && !State.Loading && State.Next == "" && State.Items.Count == 100 &&
                loungeItemMap.Count == 100 && VisibleCards.First() == card && card.Media == State.Items[0], "replace and reuse");
            var cache = new CoverTextureCache(Network);
            var covers = VisibleCards.Take(6).Select(c => c.Cover).ToArray();
            Check(covers.Length == 6, "visible covers");
            var urls = new string[covers.Length];
            for (int i = 0; i < covers.Length; i++)
            {
                string path = Path.Combine(directory, $"list-cover-{i}.png");
                File.WriteAllBytes(path, Texture2D.whiteTexture.EncodeToPNG());
                urls[i] = new Uri(path).AbsoluteUri;
                cache.Bind(covers[i], urls[i], null);
            }
            Check(cache.ActiveLoads == 0, "no requests during binding");
            float deadline = Time.realtimeSinceStartup + 10;
            int ready = 0;
            while (ready < covers.Length)
            {
                yield return null;
                int count = urls.Count(url => cache.Get(url));
                Check(count - ready <= 1 && Time.realtimeSinceStartup < deadline, "paced texture uploads");
                ready = count;
            }
            cache.Clear();
            Grid.ScrollByDelta(new Vector2(0, 100000f));
            yield return null;
            yield return null;
            var last = VisibleCards.Last().Media;
            Check(last == State.Items[99] && loungeItemMap[last.CanonicalKey] == loungePlaylistTracks[99],
                "last row and click target after a long scroll");
            ExitLoungePlaylist();
            Check(State.Next == "page2" && State.Items.Count == 1 && loungeItemMap[State.Items[0].CanonicalKey] == album &&
                VisibleCards.Single().Media == State.Items[0] && Mathf.Abs(Offset) < .1f, "restore parent");
            Reload();
        }
    }

    internal sealed partial class LoungeRoom
    {
        static void AssertLounge(bool value, string name)
        {
            if (!value) throw new InvalidOperationException("Lounge: " + name);
        }

        internal static IEnumerator WaitFor(Func<bool> check, string name)
        {
            float end = Time.realtimeSinceStartup + 14;
            while (!check())
            {
                AssertLounge(Time.realtimeSinceStartup < end, name);
                yield return null;
            }
        }

        static IEnumerator VerifyFiles(NetworkManager net, string directory)
        {
            string root = Path.Combine(directory, "LoungeFiles");
            string album = Path.Combine(root, "Album");
            Directory.CreateDirectory(album);
            byte[] page = Texture2D.whiteTexture.EncodeToPNG();
            using (var file = File.Create(Path.Combine(root, "02.cbz")))
            using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
                foreach (string name in new[] { "10.png", "2.png", "1.png" })
                {
                    using var output = zip.CreateEntry(name).Open();
                    output.Write(page, 0, page.Length);
                }
            File.WriteAllBytes(Path.Combine(album, "cover.jpg"), Texture2D.whiteTexture.EncodeToJPG());
            File.WriteAllBytes(Path.Combine(album, "Side A.flac"), new byte[] { 102, 76, 97, 67 });
            File.WriteAllText(Path.Combine(album, "Side A.lrc"), "[00:03.00]Local song");
            var source = new LoungeFiles(net, directory: root);
            LoungeListing list = null;
            LoungeDetail detail = null;
            LoungeChapter chapter = null;
            LoungeSong song = null;
            LoungeLyrics lyrics = null;
            yield return source.Browse(new LoungeQuery(), (r, _) => list = r);
            AssertLounge(list?.Items[0].Children?.Count == 2, "sibling chapter grouping");
            yield return source.Detail(list.Items[0], (r, _) => detail = r);
            yield return source.Open(detail.Routes[0].items[0], (r, _) => chapter = r);
            AssertLounge(chapter?.Pages.Count == 3 && chapter.Pages[1].Entry == "2.png" &&
                LoungeIO.Bytes(chapter.Pages[1], true).SequenceEqual(page), "on-demand local CBZ page");
            yield return source.Browse(new LoungeQuery { Music = true, Folder = album }, (r, _) => list = r);
            var track = list.Items.Single();
            yield return source.Play(track, "", (r, _) => song = r);
            yield return source.Lyrics(track, song, r => lyrics = r);
            AssertLounge(song?.Cover?.Name == "cover.jpg" && lyrics?.Lines.Count == 1, "local music sidecars");
        }

        internal static IEnumerator Verify(CatalogHomeView home, string directory)
        {
            var net = home.Network;
            var store = net.ExternalSources;
            var placement = UnityEngine.Object.FindFirstObjectByType<PlaceOnStart>();
            var eye = placement.CenterEye;
            var original = SceneManager.GetActiveScene();
            string prevSource = home.Source;
            AssertLounge(store.IsPreview && !store.HasAnyEndpoint && ExternalSourceRules.IsLoopbackOrigin(net.spatialOrigin),
                "isolated loopback only");
            yield return VerifyFiles(net, directory);
            AssertLounge(store.TrySaveRemote("测试唱片行", net.spatialOrigin, "tvcore-1", ExternalSourceRules.AuthNone, "", out _), "mock source");
            var video = new ExternalSourceClient(store);
            List<ExternalModeInfo> modes = null;
            string reason = "";
            yield return video.FetchModes(true, (list, error) => { modes = list; reason = error; });
            AssertLounge(modes?.Count == 1 && modes[0].Id == "clips", "video isolation " + reason + " " + modes?.Count);

            // Enter native main-panel Lounge tab (main panel stays active with bottom drag bar & right vinyl dock).
            LoungeHost.Enter(home);
            yield return WaitFor(() => home.InLounge, "native lounge tab active");
            yield return WaitFor(() => !home.State.Loading, "lounge list ready");
            yield return home.VerifyInlinePlaylist(directory);
            yield return WaitFor(() => !home.State.Loading, "lounge list restored");
            var toolbarButtons = home.ToolbarRoot.GetComponentsInChildren<UnityEngine.UI.Button>(true)
                .Where(b => b.gameObject.activeInHierarchy).Select(b => b.name).ToArray();
            AssertLounge(toolbarButtons.Contains("漫画") && toolbarButtons.Contains("音乐") &&
                toolbarButtons.Contains("本机目录") && !toolbarButtons.Any(n => n.Contains("测试唱片行")),
                "flat row-2 lounge sources without endpoint dropdown fallback: " + string.Join(",", toolbarButtons));
            AssertLounge(placement.panel.gameObject.activeInHierarchy && eye.gameObject.activeInHierarchy &&
                net.gameObject.activeInHierarchy && SceneManager.GetActiveScene() == original, "main panel reused");

            var musicDock = LoungeMusicDockButton.Instance;
            AssertLounge(musicDock != null && musicDock.Drawer != null && musicDock.HitCollider != null, "right vinyl dock created");
            var uiCtrl = UIController.GetInstance();
            var barBox = uiCtrl && uiCtrl.PositionControllerTransform
                ? uiCtrl.PositionControllerTransform.GetComponentInChildren<BoxCollider>(true)
                : null;
            Physics.SyncTransforms();
            AssertLounge(barBox != null && !musicDock.HitCollider.bounds.Intersects(barBox.bounds),
                "right vinyl dock clear of drag bar collider");

            var loungeClient = net.LoungeExternalClient;
            yield return loungeClient.FetchModes(true, (list, _) => modes = list);
            AssertLounge(modes?.Count == 2, "modes");
            var comics = new Provider(loungeClient, modes.Single(m => m.Id == "books"));
            var songs = new Provider(loungeClient, modes.Single(m => m.Id == "records"));
            LoungeListing list = null;
            LoungeDetail info = null;
            yield return comics.Browse(new LoungeQuery(), (l, _) => list = l);
            AssertLounge(list?.Items.Count == 1, "comic shelf");
            yield return comics.Detail(list.Items[0], (d, _) => info = d);
            AssertLounge(info?.Routes.Count == 1, "comic routes");
            var route = info.Routes[0].items;

            // Open comic directly on main-panel anchored OVROverlay (Layer 22).
            home.OpenComicChapter(route, route[0]);
            yield return WaitFor(() => home.ComicReader != null && home.ComicReader.IsOpen &&
                home.ComicReader.GetLoadedPage(0) && home.ComicReader.GetLoadedPage(1), "first two pages");
            yield return null;
            var reader = home.ComicReader;
            AssertLounge(reader.Spread && reader.Rtl && reader.LoadedPageCount == 4 && reader.OverlayOpen, "initial overlay reader");
            AssertLounge(!reader.StereoEnabled, "comic stereo defaults off");
            reader.SetToolbarVisible(true);
            AssertLounge(home.Presentation.Shell.sizeDelta == new Vector2(BrightnessController.StandardTopBarWidth, PhotoToolbar.BarHeight)
                && home.ToolbarRoot.localScale == Vector3.one, "comic reader uses photo toolbar geometry");
            home.ToolbarRoot.GetComponentsInChildren<UnityEngine.UI.Button>(true)
                .Single(b => b.gameObject.activeSelf && b.name == "收藏").onClick.Invoke();
            AssertLounge(home.ComicFavoritesCount == 1, "reader toolbar adds comic to on-device favorites");
            home.ToolbarRoot.GetComponentsInChildren<UnityEngine.UI.Button>(true)
                .Single(b => b.gameObject.activeSelf && b.name == "已收藏").onClick.Invoke();
            AssertLounge(home.ComicFavoritesCount == 0, "reader toolbar removes comic from on-device favorites");
            home.ToolbarRoot.GetComponentsInChildren<UnityEngine.UI.Button>(true)
                .Single(b => b.gameObject.activeSelf && b.name == "漫画 3D").onClick.Invoke();
            AssertLounge(reader.StereoEnabled && reader.VerifyDualRouteStereoOverlay(),
                "unified Full-SBS Stereo OVROverlay works for both Route 1 PC & Route 2 On-Device with user settings and RTL spread");
            var prevPref = reader.StereoSourcePreference;
            reader.ToggleStereoSource();
            AssertLounge(reader.StereoSourcePreference != prevPref, "toolbar switches PC/Device stereo source");
            reader.ToggleStereoSource();
            AssertLounge(reader.StereoSourcePreference == prevPref, "toolbar restores stereo source preference");
            reader.TurnPage(1);
            AssertLounge(reader.CurrentPage == 2 && !reader.IsStereoReady, "turn page invalidates uncached stereo presentation");
            reader.ToggleStereo();
            AssertLounge(!reader.StereoEnabled && !reader.IsStereoReady, "toggle off cleanly releases stereo overlay");
            reader.SetToolbarVisible(false);
            reader.TurnPage(1);
            yield return WaitFor(() => reader.GetLoadedPage(4), "second window");
            AssertLounge(reader.LoadedPageCount == 6 && !reader.GetLoadedPage(0), "page eviction");
            yield return comics.Save(route[0], 4, 0, false);

            reader.CycleReadingMode(); // -> spread
            reader.ToggleStereo();
            reader.CycleReadingMode(); // -> webtoon
            reader.ToggleStereo();
            AssertLounge(reader.WebtoonMode && !reader.StereoEnabled, "webtoon clears and rejects stereo");
            reader.CycleReadingMode(); // -> single
            AssertLounge(!reader.Spread && !reader.WebtoonMode && reader.CurrentPage == 4, "single page switch");
            reader.ToggleStereo();
            AssertLounge(reader.VerifyDualRouteStereoOverlay(), "single page unified stereo overlay");
            reader.ToggleStereo();
            AssertLounge(!reader.StereoEnabled, "restore 2D after single page stereo");

            // Play music via persistent LoungeAudioController and verify right-dock music drawer.
            yield return songs.Browse(new LoungeQuery { Music = true }, (l, _) => list = l);
            AssertLounge(list?.Items.Count == 2 && list.Items[0].Kind == LoungeKind.Album &&
                list.Items[1].Kind == LoungeKind.Track, "music routing");
            yield return songs.Detail(list.Items[0], (d, _) => info = d);
            LoungeSong song = null;
            yield return songs.Play(info.Routes[0].items[0], "", (s, _) => song = s);
            AssertLounge(song?.Audio != null && song.Audio.Headers.Count == 0, "playlist episode and credential scoping");

            var audioCtrl = LoungeAudioController.Ensure(net);
            audioCtrl.PlayQueue(new List<LoungeItem> { list.Items[1] }, list.Items[1]);
            yield return WaitFor(() => audioCtrl.Lyrics != null, "async lyrics");
            AssertLounge(audioCtrl.Lyrics.Lines.Single().translation == "译文" && !MyVulkanSurfacePlugin.Instance.HasFrame,
                "lyrics loaded without video");
            musicDock.OnDotClicked();
            yield return WaitFor(() => musicDock.IsPopupOpen, "vinyl music drawer opened");
            int generation = audioCtrl.AudioGeneration;
            reader.TurnPage(1);
            AssertLounge(audioCtrl.HasSong && audioCtrl.AudioGeneration == generation, "independent audio");
            var env = VirtualEnvironmentManager.Instance;
            var originalVenue = env ? env.ActiveDescriptor : null;
            AssertLounge(env && env.SelectEnvironment("starsea", immediate: true, persist: false), "open Starsea with music");
            bool linked = env.FilmLinkEnabled;
            env.SetFilmLinkEnabled(true, persist: false);
            audioCtrl.Pause(false); // Editor has no Android callback to advance from buffering to playing.
            var lights = new MaterialPropertyBlock();
            yield return WaitFor(() =>
            {
                if (!(env.ActiveAdapter is FixedVenueAdapter arena) || !arena.room) return false;
                arena.room.GetPropertyBlock(lights);
                return lights.GetVector("_StarStage").y > .05f;
            }, "Starsea lamps followed music without a video");
            env.SetFilmLinkEnabled(false, persist: false);
            yield return null;
            ((FixedVenueAdapter)env.ActiveAdapter).room.GetPropertyBlock(lights);
            AssertLounge(lights.GetVector("_StarStage").y == 0 && lights.GetVector("_StarFinale") == Vector4.zero, "Starsea link off");
            env.SetFilmLinkEnabled(linked, persist: false);
            AssertLounge(env && env.SelectEnvironment("mist-meadow", immediate: true, persist: false), "open built-in meadow");
            yield return WaitFor(() => env.ActiveEnvironmentInstance && env.ActiveEnvironmentInstance.activeSelf, "visible venue");
            var venue = env ? env.ActiveEnvironmentInstance : null;
            bool venueVisible = venue && venue.activeSelf;
            // The drawer lives in a separate compositor root. Exercise the real clickable labels.
            var floating = GameObject.Find("悬浮歌词");
            AssertLounge(floating && GameObject.Find("音乐舞台"), "both presentations inside vinyl drawer");
            floating.GetComponent<UnityEngine.UI.Button>().onClick.Invoke();
            yield return null;
            var stage = LoungeMusicStage.Instance;
            AssertLounge(LoungeMusicStage.IsActive && stage != null, "music stage active");
            AssertLounge(stage.InScene && !LoungeMusicStage.OwnsEnvironment && !LoungeMusicStage.SuppressesPassthrough &&
                !musicDock.IsPopupOpen && (!venue || venue.activeSelf == venueVisible), "floating lyrics retain venue");
            AssertLounge(!stage.transform.Find("StageRoot/MusicPerformance") ||
                !stage.transform.Find("StageRoot/MusicPerformance").gameObject.activeInHierarchy, "no performance under floating lyrics");
            GameObject.Find("进入音乐舞台").GetComponent<UnityEngine.UI.Button>().onClick.Invoke();
            yield return null;
            var warning = stage.transform.Find("StageWarning");
            var visuals = stage.transform.Find("StageRoot");
            AssertLounge(warning && warning.gameObject.activeInHierarchy && !visuals.gameObject.activeInHierarchy &&
                !LoungeMusicStage.OwnsEnvironment && (!venue || venue.activeSelf == venueVisible), "warning before stage takeover");
            foreach (var label in warning.GetComponentsInChildren<TMPro.TMP_Text>(true))
            {
                label.ForceMeshUpdate(true);
                AssertLounge(!label.isTextTruncated && !label.isTextOverflowing, "stage warning fits " + label.name);
            }
            warning.Find("Canvas/返回").GetComponent<UnityEngine.UI.Button>().onClick.Invoke();
            yield return null;
            AssertLounge(stage.InScene && visuals.gameObject.activeInHierarchy && !warning.gameObject.activeSelf &&
                audioCtrl.AudioGeneration == generation, "cancel returns to floating lyrics");
            stage.SetPresentation(false);
            yield return null;
            AssertLounge(warning.gameObject.activeInHierarchy, "repeat entry needs confirmation");
            warning.Find("Canvas/我已了解，进入舞台").GetComponent<UnityEngine.UI.Button>().onClick.Invoke();
            yield return null;
            AssertLounge(!warning.gameObject.activeSelf && LoungeMusicStage.OwnsEnvironment && audioCtrl.AudioGeneration == generation &&
                (!venue || !venue.activeSelf), "seamless entry into dedicated performance");
            AssertLounge(!home.Grid.gameObject.activeInHierarchy &&
                !uiCtrl.PositionControllerTransform.gameObject.activeInHierarchy &&
                !musicDock.gameObject.activeInHierarchy, "main panel hidden in music stage");
            bool initialMr = stage.IsMrPassthrough;
            AssertLounge(LoungeMusicStage.SuppressesPassthrough == !initialMr, "stage passthrough mode sync");
            var picker = GameObject.Find("场景 · " + LoungeStageRules.ThemeDisplayName(stage.Theme));
            AssertLounge(picker, "scene selector in transport");
            picker.GetComponent<UnityEngine.UI.Button>().onClick.Invoke();
            yield return null;
            foreach (MusicStageTheme choice in Enum.GetValues(typeof(MusicStageTheme)))
                AssertLounge(GameObject.Find(LoungeStageRules.ThemeDisplayName(choice)), "theme choice " + choice);
            GameObject.Find(LoungeStageRules.ThemeDisplayName(stage.Theme)).GetComponent<UnityEngine.UI.Button>().onClick.Invoke();
            yield return null;
            // Some transports keep the picker open after a selection. Start the next selection closed.
            if (GameObject.Find(LoungeStageRules.ThemeDisplayName(stage.Theme)))
            {
                AssertLounge(LoungeMusicStage.HandleBackAction() && LoungeMusicStage.IsActive, "dismiss picker without leaving stage");
                yield return null;
            }
            for (int t = 0; t < LoungeStageRules.ThemeCount; t++) { stage.CycleTheme(); yield return null; }
            foreach (string shName in new[] { "Shaders/ABPlayerMusicStageDome", "Shaders/ABPlayerMusicStageSpectrum", "Shaders/ABPlayerMusicStageGrid", "Shaders/ABPlayerMusicStageVinyl",
                "Shaders/ABPlayerFerrofluid", "Shaders/ABPlayerInk", "Shaders/ABPlayerLyricVeil",
                "Shaders/ABPlayerDyeFlow", "Shaders/ABPlayerRain", "Shaders/ABPlayerGlyphFlight", "Shaders/ABPlayerProjection" }.Concat(new[] { "LyricPlate", "EventHorizon", "EventHorizonDust",
                "CutLightMask", "CutLightShafts", "CutLightHall", "CutLightMotes", "LightForest", "LightForestWords", "LightForestAir",
                "WhaleSongSea", "WhaleSongWhale", "WhaleSongLight", "WhaleSongPlankton",
                "BloomSky", "BloomField", "BloomPetals", "BloomCherry" }.Select(name => "Shaders/MusicWorlds/" + name)))
            {
                var sh = Resources.Load<Shader>(shName);
                AssertLounge(sh != null, "stage shader loaded: " + shName);
                if (!sh.isSupported || UnityEditor.ShaderUtil.ShaderHasError(sh))
                    throw new InvalidOperationException(shName + " " + string.Join(", ",
                        UnityEditor.ShaderUtil.GetShaderMessages(sh).Select(m => m.message)));
            }
            var fixedLyrics = stage.transform.Find("StageRoot/SpatialLyrics").GetComponent<Canvas>();
            var projection = stage.transform.Find("StageRoot/Glyphs/Lyric projection").GetComponent<MeshFilter>();
            while (stage.Theme != MusicStageTheme.Rain) { stage.CycleTheme(); yield return null; }
            AssertLounge(!stage.transform.Find("StageRoot/MusicPerformance/WhaleSongWorld"), "music world released");
            AssertLounge(!stage.transform.Find("StageRoot/MusicPerformance/BloomWorld"), "garden released");
            for (int l = 0; l < LoungeStageRules.LyricModeCount; l++)
            {
                stage.CycleLyricMode();
                yield return null;
                bool projected = stage.LyricMode == MusicStageLyricMode.Projection;
                AssertLounge(fixedLyrics.enabled != projected, "one lyric presentation at a time");
                if (projected)
                    AssertLounge(projection.sharedMesh.vertexCount >= 4, "projected glyph geometry");
            }
            var worldRoots = new Dictionary<MusicStageTheme, string>
            {
                [MusicStageTheme.EventHorizon] = "EventHorizonWorld", [MusicStageTheme.CutLight] = "CutLightWorld",
                [MusicStageTheme.LightForest] = "LightForestWorld", [MusicStageTheme.WhaleSong] = "WhaleSongWorld",
                [MusicStageTheme.Bloom] = "BloomWorld"
            };
            foreach (var world in worldRoots)
            {
                while (stage.Theme != world.Key) { stage.CycleTheme(); yield return null; }
                for (int l = 0; l < LoungeStageRules.LyricModeCount; l++)
                {
                    yield return null;
                    bool projected = stage.LyricMode == MusicStageLyricMode.Projection;
                    AssertLounge(stage.transform.Find("StageRoot/MusicPerformance/" + world.Value) && fixedLyrics.enabled != projected &&
                        !projection.GetComponent<MeshRenderer>().enabled, "world owns its lyric " + world.Key);
                    AssertLounge((Shader.GetGlobalVector("_MW_Extent").z > .5f) == projected, "world lyric plate " + world.Key);
                    stage.CycleLyricMode();
                }
            }
            // Use the same selector as the listener, including a switch from another world.
            while (stage.Theme != MusicStageTheme.WhaleSong) { stage.CycleTheme(); yield return null; }
            GameObject.Find("场景 · " + LoungeStageRules.ThemeDisplayName(stage.Theme)).GetComponent<UnityEngine.UI.Button>().onClick.Invoke();
            yield return null;
            GameObject.Find(LoungeStageRules.ThemeDisplayName(MusicStageTheme.Bloom)).GetComponent<UnityEngine.UI.Button>().onClick.Invoke();
            yield return null;
            var garden = stage.transform.Find("StageRoot/MusicPerformance/BloomWorld");
            AssertLounge(garden && stage.Theme == MusicStageTheme.Bloom && audioCtrl.AudioGeneration == generation,
                "garden picker keeps audio");
            var sky = garden.Find("Daybreak").GetComponent<MeshRenderer>();
            var outer = garden.Find("Field 1").GetComponent<MeshRenderer>();
            var bed = garden.Find("Meadow").GetComponent<MeshFilter>();
            var tree = garden.Find("Flowering cherry").GetComponent<MeshRenderer>();
            var petals = garden.Find("Cherry petals").GetComponent<MeshRenderer>();
            var crownMesh = tree.GetComponent<MeshFilter>().sharedMesh;
            var petalMesh = petals.GetComponent<MeshFilter>().sharedMesh;
            AssertLounge(crownMesh.vertexCount > 0 && crownMesh.bounds.max.y > 2 && petalMesh.vertexCount > 0 &&
                tree.enabled == !initialMr && petals.enabled == tree.enabled, "flowering cherry and falling petals");
            AssertLounge(bed.sharedMesh.vertexCount > 0 && sky.enabled == !initialMr && outer.enabled == !initialMr,
                "garden planted at selected presentation");
            stage.ToggleMrPassthrough();
            yield return null;
            AssertLounge(sky.enabled == initialMr && outer.enabled == initialMr && tree.enabled == initialMr &&
                petals.enabled == tree.enabled && bed.gameObject.activeInHierarchy,
                "garden keeps only the near flowers in passthrough");
            AssertLounge(stage.IsMrPassthrough == !initialMr && LoungeMusicStage.SuppressesPassthrough == initialMr, "stage VR/MR toggle");
            stage.ToggleMrPassthrough();
            yield return null;
            AssertLounge(tree.enabled == !initialMr && petals.enabled == tree.enabled, "cherry presentation restored");
            stage.ToggleControlsVisible();
            AssertLounge(!stage.ControlsVisible, "stage control bar hide");
            stage.ToggleControlsVisible();
            AssertLounge(stage.ControlsVisible, "stage control bar restore");
            stage.SetPresentation(true);
            yield return null;
            AssertLounge(!garden && !crownMesh && !petalMesh, "garden removed on return to venue");
            AssertLounge(stage.InScene && audioCtrl.AudioGeneration == generation &&
                (!venue || venue.activeSelf == venueVisible), "return to original venue");
            AssertLounge(LoungeMusicStage.ExitIfActive(), "stage exit");
            yield return null;
            AssertLounge(!LoungeMusicStage.IsActive && home.Grid.gameObject.activeInHierarchy &&
                uiCtrl.PositionControllerTransform.gameObject.activeInHierarchy &&
                musicDock.gameObject.activeInHierarchy, "main panel restored after stage exit");
            LoungeMusicStage.EnterOrRecenter();
            yield return null;
            AssertLounge(warning.gameObject.activeInHierarchy && !visuals.gameObject.activeInHierarchy &&
                !LoungeMusicStage.OwnsEnvironment && !LoungeMusicStage.SuppressesPassthrough, "direct entry guarded after previous visit");
            AssertLounge(LoungeMusicStage.HandleBackAction() && !LoungeMusicStage.IsActive && !warning.gameObject.activeSelf &&
                home.Grid.gameObject.activeInHierarchy && audioCtrl.AudioGeneration == generation, "back cancels direct entry");
            env.SelectEnvironment(originalVenue ? originalVenue.id : "passthrough", immediate: true, persist: false);

            home.CloseComicReader(true);
            yield return WaitFor(() => !home.IsComicReaderOpen, "close comic reader");
            audioCtrl.Stop();
            home.Navigate(string.IsNullOrEmpty(prevSource) ? "bilibili" : prevSource);
            AssertLounge(placement.panel.gameObject.activeInHierarchy && eye.gameObject.activeInHierarchy &&
                home == CatalogHomeView.Instance, "restore");
            store.ClearRemote();
            yield return null;
            if (Environment.GetEnvironmentVariable("ABPLAYER_VERIFY_SUITE") == "lounge")
                yield return home.VerifyBiliMusicMenu();
        }
    }
}
#endif
