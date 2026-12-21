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

    internal sealed partial class LoungeRoom
    {
        static void AssertLounge(bool value, string name)
        {
            if (!value) throw new InvalidOperationException("Lounge: " + name);
        }

        static IEnumerator WaitFor(Func<bool> check, string name)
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
            reader.TurnPage(1);
            AssertLounge(reader.CurrentPage == 2, "turn page");
            reader.TurnPage(1);
            yield return WaitFor(() => reader.GetLoadedPage(4), "second window");
            AssertLounge(reader.LoadedPageCount == 6 && !reader.GetLoadedPage(0), "page eviction");
            yield return comics.Save(route[0], 4, 0, false);

            reader.CycleReadingMode(); // -> spread
            reader.CycleReadingMode(); // -> webtoon
            AssertLounge(reader.WebtoonMode, "webtoon switch");
            reader.CycleReadingMode(); // -> single
            AssertLounge(!reader.Spread && !reader.WebtoonMode && reader.CurrentPage == 4, "single page switch");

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
            musicDock.ClosePopup();

            home.CloseComicReader(true);
            yield return WaitFor(() => !home.IsComicReaderOpen, "close comic reader");
            audioCtrl.Stop();
            home.Navigate(string.IsNullOrEmpty(prevSource) ? "bilibili" : prevSource);
            AssertLounge(placement.panel.gameObject.activeInHierarchy && eye.gameObject.activeInHierarchy &&
                home == CatalogHomeView.Instance, "restore");
            store.ClearRemote();
            yield return null;
        }
    }
}
#endif
