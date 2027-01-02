#if UNITY_EDITOR || DEVELOPMENT_BUILD
using System;
using System.Collections;
using System.Linq;
using UnityEngine;
using UnityEngine.UI;
using Projection = ABPlayer.MyVulkanSurfacePlugin.VideoProjection;

namespace ABPlayer
{
    public sealed partial class XrReplay
    {
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void RegisterFlatPlayback()
        {
#if ABPLAYER_PICO
            RegisterExternalPreset("pico-ui", (host, home, player) => host.Wave2(home, player));
#endif
            foreach (var name in new[] { "wave2-live", "wave2-repeat", "wave2-pc", "wave2-long", "wave2-parts", "wave2-seek" })
                RegisterExternalPreset(name, (host, home, player) => host.Wave2(home, player));
        }

        IEnumerator Wave2(CatalogHomeView home, MyVulkanSurfacePlugin player)
        {
            var manager = PlayerApp.GetVideoPlayerManager();
            var repo = home.Repository;
            var top = Find<TopBarPanelView>();
            var popup = top.FormatPopup;
            var origin = home.Network.spatialOrigin;
            bool Enabled() => VideoPlayerManager.Flat3DEnabled;
            bool Frame() => player.HasFrame && !manager.IsLoadingVisual && !manager.IsSwitching &&
                player.currentTrackedContentId == manager.CurrentPlayingFeed?.uuid && player.PlaybackError == null;
            bool Mono() => Frame() && !manager.IsOnDevice3DActive && !manager.DisplaysStereo;
            bool Device() => Frame() && player.OnDevice3DActive && Enabled();
            bool Pc() => Frame() && manager.CurrentDisplayMode == PlaybackDisplayMode.PcRtx3D && Enabled();
            CatalogMedia Clip(string name, string layout = "mono", string projection = "flat") =>
                new() { Source = "local", Uri = "fixture/" + run + "/" + name, Title = name,
                    Native = layout != "mono", Layout = layout, Projection = projection };
            IEnumerator StartClip(CatalogMedia media, bool force2D = false)
            {
                int before = manager.DecoderGeneration;
                home.Play(media, force2D);
                yield return Until("first-" + media.Title, () => manager.DecoderGeneration > before &&
                    Frame() && home.Presentation.State == CatalogPlaybackTransition.Phase.Playing, 25);
            }
            IEnumerator BackToLibrary()
            {
                top.TopBarBackButton.onClick.Invoke();
                yield return Until("back-to-library", () => manager.CurrentPlayingFeed == null && !player.HasFrame &&
                    home.Grid.isActiveAndEnabled);
            }
            void Press(Component parent, string label)
            {
                var button = parent.GetComponentsInChildren<Button>(true).FirstOrDefault(b => b.name == label && b.gameObject.activeSelf);
                Require(button && button.IsInteractable(), "Unavailable control " + label);
                button.onClick.Invoke();
            }
            void MainButton()
            {
                Press(home.Presentation.PlayControls, "转 3D");
#if ABPLAYER_PICO
                Record("depth-toggle", new { manager.DecoderGeneration, manager.DepthRequests, manager.IsOnDevice3DWarming,
                    manager.CanUseOnDevice3DForCurrentFeed, manager.CurrentDisplayMode, manager.InCloseGuard,
                    enabled=Enabled(), manager.ConversionMessage, manager.CurrentProjection, player.PositionMs });
#endif
            }
            IEnumerator UpgradePcButton()
            {
#if ABPLAYER_PICO
                yield return Format("PC 3D 转换");
#else
                Press(home.Presentation.PlayControls, "升级 PC 3D");
                yield break;
#endif
            }
            IEnumerator Format(string label)
            {
                if (!popup.IsOpen) Press(home.Presentation.PlayControls, "格式");
                yield return Frames(4);
                Require(popup.IsOpen, "Closed spatial format popup");
#if ABPLAYER_PICO
                Press(popup.Front, "立体与 3D");
#endif
                Press(popup.Front, label);
                if (popup.IsOpen) popup.Close();
            }
            void Check(string cases, bool ok = true)
            {
                Record(cases, new { mode = manager.CurrentDisplayMode.ToString(), enabled = Enabled(),
                    manager.DecoderGeneration, manager.DepthRequests, manager.CurrentFileId,
                    manager.CurrentPartPage, manager.CurrentProjection, player.StereoLayout, player.NativeEyeFlatten,
                    player.PositionMs, player.SecondaryPositionMs, player.FlatOverlayVisible, player.CurrentTrackId });
                Require(ok, "Wave 2 failed " + cases);
            }
            IEnumerator Reload(bool restore)
            {
                int gen = manager.DecoderGeneration, requests = manager.DepthRequests;
                string track = player.CurrentTrackId;
                Require(manager.ReloadWithPreferredQuality(), "Quality rebuild refused");
                yield return Until("quality-rebuild", () => manager.DecoderGeneration > gen && Frame(), 24);
                Require(player.CurrentTrackId != track && manager.DecoderGeneration == gen + 1, "Missing decoder change");
                if (restore) yield return Until("restore-once", Device, 12);
                yield return Frames(80);
                Require(manager.DepthRequests == requests + (restore ? 1 : 0) && (restore ? Device() : Mono()), "Retry count changed");
            }
            string Tag(string id, string value) => string.Join(((char)31).ToString(),
                id, player.currentTrackedContentId, player.currentTrackedPlaySessionId, value);
#if ABPLAYER_PICO
            if (preset == "pico-ui")
            {
                IEnumerator Tap(Component root, string name)
                {
                    yield return Until("ready-" + name, () => root.GetComponentsInChildren<Button>()
                        .Any(b => b.name == name && b.isActiveAndEnabled && b.IsInteractable()));
                    Press(root, name);
                }
                IEnumerator Visit(Component root, string tab, string expected, string stage)
                {
                    yield return Tap(root, tab);
                    yield return Frames(8);
                    Require(root.GetComponentsInChildren<Button>().Any(b => b.name == expected),
                        tab + " missing " + expected);
                    yield return CaptureStep(stage);
                }
                var vm = Find<ViewModel>();
                var settings = Find<SettingsPanelView>().versionCode.transform.parent.parent;
                vm.SwitchToSettingsView();
                yield return Visit(settings, "播放与画面", "OpenDepthCalibrationDemo", "ui-video");
                yield return Visit(settings, "声音与环境", "SettingsSpatialEnvironment", "ui-sound");
                yield return Visit(settings, "界面与手势", "ManageSidebarButton", "ui-input");
                yield return Visit(settings, "兼容性和屏幕方向", "TogglePicoUiFlip", "ui-orientation");
                yield return Visit(settings, "连接与账号", "SaveConnections", "ui-connection");
                vm.NavigateBack();
                yield return Until("settings-back", () => home.Grid.isActiveAndEnabled);
                yield return StartClip(Clip("offline"), true);
                manager.Pause();
                var controls = home.Presentation.PlayControls;
                var tools = controls.GetComponentsInChildren<Button>().Select(b => b.name).ToArray();
                Require(tools.Contains("弹幕") && tools.Contains("色调") && !tools.Contains("更多") &&
                    !tools.Contains("升级 PC 3D"), "PICO direct playback actions");
                yield return CaptureStep("ui-primary");
                var brightness = top.brightnessController;
                yield return Click(brightness.brightnessButton, "ui-open-brightness");
                yield return Until("ui-brightness-ready", () => brightness.HaloButton.isActiveAndEnabled &&
                    Mathf.Abs(brightness.topBarBackGround.rect.width - BrightnessController.BrightnessModeTopBarWidth) < .5f);
                yield return CaptureStep("ui-brightness");
                yield return Click(brightness.backButton, "ui-close-brightness");
                yield return Until("ui-brightness-closed", () => !brightness.HaloButton.gameObject.activeSelf &&
                    Mathf.Abs(brightness.topBarBackGround.rect.width - BrightnessController.StandardTopBarWidth) < .5f);
                yield return Tap(controls, "格式");
                yield return Visit(popup.Front, "投影与视角", "重新识别", "ui-projection");
                yield return Visit(popup.Front, "立体与 3D", "左右 3D", "ui-stereo");
                yield return Visit(popup.Front, "透视与抠像", "ChromaKey_GreenScreen", "ui-keying");
                top.CloseAllAdjustments();
                yield return Tap(controls, "字幕");
                var sub = top.SubtitlePopup.Front;
                yield return Visit(sub, "字幕轨道", "刷新字幕", "ui-tracks");
                yield return Visit(sub, "转写与翻译", "离线模型管理", "ui-asr");
                yield return Visit(sub, "样式与位置", "字幕下移", "ui-style");
                top.CloseAllAdjustments();
                yield return Tap(controls, "色调");
                yield return Visit(top.TonePopup.Front, "播放与增强", "超分_Anime4K", "ui-enhance");
                yield return Visit(top.TonePopup.Front, "色彩与锐化", "锐化+", "ui-color");
                Check("ui-playback-preserved", Frame());
                yield break;
            }
#endif
            if (preset != "wave2-repeat")
            {
                PlayerPrefs.DeleteKey(VideoPlayerManager.FlatPreferenceKey);
                PlayerPrefs.Save();
            }
            yield return Until("connected", () => repo.Capabilities.CanUseRtx3D);
            if (preset == "wave2-seek")
            {
                var clip = Clip("seek");
                yield return Until("seek-catalog", () => repo.Find(clip)?.Realtime == true);
                yield return StartClip(clip);
                manager.Pause();
                MainButton();
                yield return Until("seek-device", Device, 16);
                yield return UpgradePcButton();
                yield return Until("seek-pc", Pc, 30);
                var slider = top.videoProgressController;
                string track = player.CurrentTrackId;
                long duration = player.currentTrackedDurationMs;
                Require(player.CanSeek && !player.HasPartialSeekCap && duration > 15000, "Missing full timeline");
                slider.OnSliderBeginInteract();
                slider.videoProgressSlider.value = .35f;
                yield return Until("seek-preview", () => slider.ShowingScrubPreview, 8);
                slider.videoProgressSlider.value = .65f;
                yield return Frames(12);
                Require(player.PositionMs < duration * .25f, "Dragging moved the decoder");
                slider.OnSliderEndInteract();
                Require(!slider.ShowingScrubPreview, "Preview still visible");
                yield return Until("seek-paused", () => Pc() && !player.IsLoading &&
                    Math.Abs(player.PositionMs - .65 * duration) < 550, 20);
                Check("seek-paused", !player.IsPlaying.Value && track == player.CurrentTrackId);
                IEnumerator ObserveSegments(bool realtime)
                {
                    using var probe = Application.platform == RuntimePlatform.Android
                        ? new AndroidJavaObject("com.abplayer.xr.OutputProbe", player.PlayerAPI) : null;
                    float originalSpeed = player.PlaybackSpeed;
                    try
                    {
#if ABPLAYER_PICO && UNITY_ANDROID && !UNITY_EDITOR
                        // The emulator cannot present 60 fps. Slow the unchanged
                        // 60 Hz fixture for the missing-last-sample check only.
                        if (!realtime && player.IsPicoEmulator())
                        {
                            player.SetPlaybackSpeed(.25f);
                            yield return Frames(6);
                        }
#endif
                        probe?.Call("startCadence");
                        // Sample more segments at 1x to collect enough distinct
                        // frames even on a 20–30 fps emulator. Long GPU fixtures
                        // must also cross the boundary between render windows.
                        long advance = realtime ? 9000 : duration > 70000 ? 22200 : 3600;
                        long from = player.PositionMs;
                        yield return Until(realtime ? "seek-realtime" : "seek-cross-segments",
                            () => Pc() && player.IsPlaying.Value && player.PositionMs > from + advance &&
                            (!realtime || player.FlatVideoVisible), advance / (1000f * player.PlaybackSpeed) + 15);
                        if (probe != null)
                        {
                            var stats = probe.Call<int[]>("cadence");
                            Record(realtime ? "seek-realtime" : "seek-cadence", new { frames = stats[0], boundaries = stats[1],
                                boundaryGaps = stats[2], gaps = stats[3], speed = player.PlaybackSpeed });
                            Require(stats[0] > 150 && stats[1] >= (realtime ? 8 : 3) && track == player.CurrentTrackId,
                                "Insufficient stereo frames or lost segment progression");
                            if (!realtime)
                                Require(stats[2] * 2 < stats[1], "Repeated frame loss across HEVC segment boundaries");
                        }
                    }
                    finally
                    {
                        probe?.Call("stop");
                        if (player.PlaybackSpeed != originalSpeed) player.SetPlaybackSpeed(originalSpeed);
                    }
                }
                manager.Play();
                yield return Until("seek-running", () => Pc() && player.IsPlaying.Value &&
                    player.PositionMs > .65 * duration + 250, 15);
                yield return ObserveSegments(realtime: false);
                Check("seek-forward", track == player.CurrentTrackId);
                player.SeekToPosition(.42f);
                yield return Frames(5);
                player.SeekToPosition(.1f);
                yield return Until("seek-back", () => Pc() && !player.IsLoading && player.IsPlaying.Value &&
                    Math.Abs(player.PositionMs - duration * .1) < 850, 15);
                yield return Until("seek-back-play", () => Pc() && player.IsPlaying.Value &&
                    player.PositionMs > duration * .1 + 1200 && player.PositionMs < duration * .25, 12);
                Check("seek-back", track == player.CurrentTrackId && !player.HasPartialSeekCap);
#if ABPLAYER_PICO && UNITY_ANDROID && !UNITY_EDITOR
                if (player.IsPicoEmulator())
                {
                    Require(Mathf.Approximately(player.PlaybackSpeed, 1f), "Seek speed not restored");
                    yield return ObserveSegments(realtime: true);
                }
#endif
                MainButton();
                yield return Until("seek-return", Mono, 20);
                Check("seek-return", !Enabled() && player.PositionMs > 0);
                yield break;
            }
            if (preset == "wave2-live")
            {
                yield return StartClip(Clip("offline"));
                yield return ChangeFault(origin, "spatial-offline");
                home.Network.StartCoroutine(repo.Refresh());
                yield return Until("offline", () => !repo.Capabilities.CanUseRtx3D);
                MainButton();
                yield return Until("offline-visible", Device, 15);
                yield return Frames(120);
                Check("3D-01", Device());
                MainButton();
                yield return Until("offline-closed", Mono);
                Check("3D-05", !Enabled());
                MainButton();
                Require(manager.IsOnDevice3DWarming && manager.ConversionMessage.Contains("点击取消"), "No cancel affordance");
                MainButton();
                player.OnNativeDepthStateChanged(Tag(player.CurrentTrackId, "ready|test|test|"));
                yield return Frames(95);
                Check("3D-11/12", Mono() && !Enabled());
                yield return ChangeFault(origin, "spatial-online");
                home.Network.StartCoroutine(repo.Refresh());
                yield return Until("online", () => repo.Capabilities.CanUseRtx3D);
                manager.PlayExternalLaunch(new ExternalLaunchRequest { DeliveryId = 97, Title = "External",
                    VideoUrl = origin + "/replay/" + run + "/mono.mp4" });
                yield return Until("external-visible", () => Frame() && manager.CurrentPlayingFeed.isExternalLaunch);
                Require(!manager.CanUsePcRtx3DForCurrentFeed, "External source allowed conversion");
                MainButton();
                yield return Until("external-depth", Device, 15);
                Check("3D-03");
                yield return StartClip(Clip("resume"));
                yield return Until("next-device", Device, 15);
                manager.Pause();
                yield return Until("pause", () => !player.IsPlaying.Value);
                yield return Frames(40);
                manager.Play();
                yield return Until("resume", () => player.IsPlaying.Value && Device());
                yield return Reload(true);
                Check("3D-13/15/25");
                yield return BackToLibrary();
                yield return StartClip(Clip("after-return"));
                yield return Until("after-library", Device, 15);
                Check("3D-16-return");
                yield break; // The next cold start checks actual PlayerPrefs persistence.
            }
            if (preset == "wave2-repeat")
            {
                Require(Enabled(), "3D preference lost on process restart");
                yield return StartClip(Clip("restart"));
                yield return Until("after-restart", Device, 15);
                Check("3D-16-restart");
                foreach (string name in new[]{"vr180", "vr360"})
                {
                    int attempts = manager.DepthRequests;
                    yield return StartClip(Clip(name, "sbs", name == "vr180" ? "VR180" : "360"));
                    yield return Until(name + "-sphere", () => player.IsPanoMode.Value, 12);
                    var expected = name == "vr180" ? Projection.Equirect180 : Projection.Equirect360;
                    yield return Frames(90);
                    Check("3D-17-" + name, Enabled() && !manager.IsFlatPlayback && !manager.IsOnDevice3DActive &&
                        player.Projection == expected && player.StereoLayout == 1 && player.NativeEyeFlatten == 0);
                    manager.SetPanoramicView(false);
                    yield return Until(name + "-preview", () => !player.IsPanoMode.Value);
                    manager.ConversionClick();
                    yield return Frames(90);
                    Check("3D-17-preview-" + name, Enabled() && !manager.IsFlatPlayback && !manager.SetOnDevice3DEnabled(true) &&
                        manager.DepthRequests == attempts && player.Projection == expected && player.StereoLayout == 1);
                }
                yield return StartClip(Clip("after-vr"));
                yield return Until("after-vr-depth", Device);
                Check("3D-18");
                int count = manager.DepthRequests;
                for (int i = 0; i < 5; i++)
                {
                    home.Play(Clip("rapid-" + i));
                    yield return Frames(8);
                }
                yield return Until("rapid-depth", Device, 15);
                yield return Frames(100);
                Check("3D-20", manager.DepthRequests == count + 1 && manager.CurrentPlayingFeed.title == "rapid-4");
                yield return StartClip(Clip("fault"));
                yield return Until("fault-warmup", () => manager.IsOnDevice3DWarming);
                player.ForceAbortOnDevice3D();
                yield return Until("fault-rollback", () => manager.DepthFailedForMovie && Mono());
                yield return Reload(false);
                Check("3D-21", Enabled() && manager.DepthFailedForMovie);
                yield return StartClip(Clip("recover"));
                yield return Until("recover", Device);
                MainButton();
                yield return Until("closed", Mono);
                foreach (string layout in new[]{"sbs", "tb"})
                {
                    yield return StartClip(Clip(layout, layout));
                    yield return Frames(80);
                    int encoded = layout == "sbs" ? 1 : 2;
                    string track = player.CurrentTrackId;
                    manager.ConversionClick();
                    Check("native-" + layout, manager.DisplaysStereo && !manager.CanChangeDepth && manager.ShouldShowDepthButton &&
                        player.StereoLayout == encoded && player.NativeEyeFlatten == 0 && !Enabled() && player.CurrentTrackId == track);
                }
                yield break;
            }
            if (preset == "wave2-parts")
            {
                IEnumerator Preview(string tag, bool bili)
                {
                    var bar = top.videoProgressController;
                    yield return Until(tag + "-ready", () => player.CanSeek && bar.totalDurationOfCurrentVideo >= 7200);
                    bar.OnSliderBeginInteract();
                    bar.videoProgressSlider.value = 300f / bar.totalDurationOfCurrentVideo;
                    yield return Until(tag + "-image", () => bar.ShowingScrubPreview, 8);
                    if (bili)
                    {
                        var image = UnityEngine.Object.FindObjectsByType<RawImage>(FindObjectsSortMode.None)
                            .Single(i => i.name == "Seek preview" && i.enabled);
                        var first = image.texture;
                        Require(image.uvRect == new Rect(0, .5f, .5f, .5f), "Incorrect first cell");
                        bar.videoProgressSlider.value = 3200f / bar.totalDurationOfCurrentVideo;
                        yield return Until(tag + "-row", () => image.uvRect == new Rect(0, 0, .5f, .5f));
                        Require(image.texture == first, "Reloaded a sheet while moving between cells");
                        bar.videoProgressSlider.value = 6200f / bar.totalDurationOfCurrentVideo;
                        yield return Until(tag + "-sheet", () => bar.ShowingScrubPreview && image.texture != first &&
                            image.uvRect == new Rect(0, .5f, .5f, .5f), 8);
                    }
                    bar.CancelSliderInteraction();
                    Check(tag, !bar.ShowingScrubPreview);
                }
                repo.Bilibili.PreviewOriginOverride = origin;
                yield return Until("part-two-index", () => repo.FindJob("part-two")?.Retained == true);
                var partTwo = repo.FindJob("part-two");
                foreach (bool favorite in new[] { true, false })
                {
                    repo.ToggleFavorite(partTwo.Media, _ => { });
                    yield return Until("toggle-bookmark", () => !repo.Busy(partTwo.Media) &&
                        repo.IsFavorite(partTwo.Media) == favorite);
                    Require(repo.FindJob(partTwo.Id).Retained, "AVM favorite changed the desktop pin");
                }
                home.Navigate("tasks");
                Button TaskButton(string id, string label) => home.MainRoot.GetComponentsInChildren<Button>(true)
                    .FirstOrDefault(b => b.name == label && b.transform.parent?.name == "Task " + id);
                yield return Until("task-list", () => TaskButton("part-two","播放 3D"));
                TaskButton("part-two","播放 3D").onClick.Invoke();
                yield return Until("part-two-stereo", Pc, 25);
                Check("3D-23-task", manager.CurrentFileId == 17 && manager.CurrentPartIndex == 1 && manager.CurrentLiveCache?.Id == "part-two");
                yield return Preview("avm-scrub-17", false);
                Require(manager.SwitchPart(2), "Cannot switch AVM segment");
                yield return Until("part-three", () => manager.CurrentFileId == 18 && Device(), 24);
                Require(manager.CurrentLiveCache == null, "Previous AVM cache reused");
                yield return Preview("avm-scrub-18", false);
                Require(manager.SwitchPart(1), "Cannot return to AVM segment");
                yield return Until("part-two-return-device", () => manager.CurrentFileId == 17 && Device(), 24);
                yield return UpgradePcButton();
                yield return Until("part-two-return", () => manager.CurrentFileId == 17 && Pc(), 24);
                Check("3D-14-local/13", repo.FindJob(partTwo.Id).Retained);
                yield return StartClip(new CatalogMedia { Source = "bilibili", Uri = "https://www.bilibili.com/video/BV1p1a1n0001", Title = "Parts" });
                yield return Until("bili-device", () => Device() && manager.PartCount >= 2, 25);
                int previousGeneration = manager.DecoderGeneration, oldRequests = manager.DepthRequests;
                string lateError = Tag(player.CurrentTrackId, "error|test|test|old generation");
                player.OnTrackedPlaybackError(Tag(player.CurrentTrackId, "HTTP_403"));
                yield return Until("expired-source-reconnected", () => manager.DecoderGeneration > previousGeneration && Device(), 25);
                player.OnNativeDepthStateChanged(lateError);
                yield return Frames(80);
                Check("3D-15-reconnected/12", Device() && manager.DecoderGeneration == previousGeneration + 1 &&
                    manager.DepthRequests == oldRequests + 1);
                foreach (int index in new[]{1, 0})
                {
                    Require(manager.SwitchPart(index), "Bilibili page rejected");
                    yield return Until("bili-" + index, () => Device() && manager.CurrentPartPage == index + 1, 24);
                    yield return Preview("bili-scrub-" + (index + 1), true);
                    Check("3D-14-P" + (index + 1), manager.CurrentPlayingFeed.catalogMedia.Uri.EndsWith(index == 0 ? "BV1p1a1n0001" : "?p=2"));
                }
                top.TopBarBackButton.onClick.Invoke();
                yield return Until("back-to-tasks", () => manager.CurrentPlayingFeed == null && TaskButton("wait-local","先看 2D"));
                TaskButton("wait-local","先看 2D").onClick.Invoke();
                yield return Until("explicit-mono", Mono, 15);
                yield return Reload(false);
                Check("3D-19", Enabled() && Mono());
                yield break;
            }
            var queued = Clip("queued");
            yield return StartClip(queued);
            MainButton();
            yield return Until("device-before-pc", Device);
            yield return UpgradePcButton();
            yield return Until("submitted", () => repo.Find(queued)?.Active == true);
            yield return Until("device-during-conversion", Device);
            Check("3D-02", Enabled() && Device());
            if (preset == "wave2-pc")
            {
                yield return StartClip(Clip("while-waiting"));
                yield return Frames(80);
                yield return Until("next-device", Device);
                Check("3D-24", Enabled() && Device());
                yield return StartClip(queued);
                yield return Until("queued-device", Device);
                yield return Format("PC 3D 转换");
                yield return Until("watching-existing", () => manager.IsConverting);
                player.SeekToPosition(.62f);
                yield return Until("beyond-coverage", () => player.PositionMs > 10500);
                manager.Pause();
                yield return ChangeFault(origin, "partial-queued");
                yield return Until("partial", () => manager.CurrentLiveCache?.Buffered == 9);
                Require(manager.RequestPcRtx3D(), "restart prompt unavailable");
                yield return Until("restart-prompt", () => popup.IsOpen);
                Press(popup.Front, "取消");
                Require(player.PositionMs > 10000 && Device() && Enabled(), "Cancel reset playback");
                Require(manager.RequestPcRtx3D(), "restart prompt unavailable");
                Press(popup.Front, "从头播放");
                yield return Until("partial-playing", Pc, 24);
                Check("3D-09", player.PositionMs < 3000);
                MainButton();
                yield return Until("partial-return", Mono, 20);
                yield return ChangeFault(origin, "buffering");
                home.Network.StartCoroutine(repo.Refresh());
                yield return Until("buffering-job", () => repo.Find(queued)?.State == "buffering");
                yield return StartClip(queued);
                MainButton();
                yield return Until("concurrent", Device, 15);
                yield return UpgradePcButton();
                yield return Until("conversion-monitored", () => manager.IsConverting);
                Check("3D-04", manager.IsConverting);
                yield return ChangeFault(origin, "finish-queued");
                home.Network.StartCoroutine(repo.Refresh());
                yield return Until("cache-complete", () => manager.CurrentLiveCache?.Full == true && player.SecondaryReady, 24);
                string previous = player.CurrentTrackId;
                string staleReady = Tag(player.SecondaryTrackId, "1");
                Require(Device() && manager.ConversionLabel == "切回 2D", "PC ready took over the close action");
                MainButton();
                player.OnSecondaryTrackReady(staleReady);
                Check("3D-06/07", manager.InCloseGuard && !player.SecondaryReady && !Enabled() &&
                    manager.ConversionLabel != "切换 3D" && manager.CurrentLiveCache.Full);
                yield return Until("device-off", Mono);
                yield return Frames(15);
                Require(previous == player.CurrentTrackId, "Unexpected commit after close");
                yield return StartClip(queued);
                yield return Frames(70);
                Check("3D-23-cache", Mono() && !Enabled());
                MainButton();
                yield return Until("manual-device-before-cache", Device, 15);
                yield return UpgradePcButton();
                yield return Until("manual-cache", Pc, 20);
                MainButton();
                yield return Until("cache-off", Mono, 20);
                Check("3D-10", !Enabled());
                yield break;
            }
            yield return Until("long-depth", Device, 15);
            double start = Time.realtimeSinceStartupAsDouble;
            yield return Until("five-minutes", () => Time.realtimeSinceStartupAsDouble - start >= 300 && player.PositionMs >= 300000, 350);
            Require(Device(), "Depth lost before cache became available");
            yield return ChangeFault(origin, "finish-queued");
            yield return Until("late-secondary", () => player.SecondaryReady, 25);
            long preloaded = player.SecondaryPositionMs;
            yield return Frames(260);
            long switchAt = player.PositionMs;
            Require(switchAt - preloaded > 1200, "Secondary not stale enough to exercise alignment");
            yield return Format("PC 3D 转换");
            yield return Until("aligned", Pc, 25);
            Record("alignment", new { preloaded, switchAt, committed = player.PositionMs });
            Check("3D-08", player.PositionMs >= switchAt - 1200 && player.PositionMs < switchAt + 5000);
            MainButton();
            yield return Until("pc-off", Mono, 25);
            Check("3D-10", !Enabled() && player.PositionMs >= switchAt - 1500);
        }
    }
}
#endif
