#if UNITY_EDITOR || DEVELOPMENT_BUILD
using System;
using System.Collections;
using System.IO;
using System.Linq;
using UnityEngine;
using UnityEngine.UI;

namespace ABPlayer
{
    public sealed partial class XrReplay
    {
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void RegisterVfiBenchmark() =>
            RegisterExternalPreset("vfi-bench", (host, home, player) => host.RunVfiBenchmark(home, player));

        IEnumerator RunVfiBenchmark(CatalogHomeView home, MyVulkanSurfacePlugin player)
        {
            var manager = PlayerApp.GetVideoPlayerManager();
            var enh = VideoEnhanceController.Instance;
            Require(enh != null, "VideoEnhanceController missing");

            // 1. Verify PlaybackTonePopup 3-pill VFI UI ("关 | 端侧补帧 | PC AI 补帧")
            var top = Find<TopBarPanelView>();
            Require(top != null && top.TonePopup != null && top.TonePopup.Front != null, "PlaybackTonePopup missing");
            var pillButtons = top.TonePopup.Front.GetComponentsInChildren<Button>(true);
            string[] expectedPills = { "补帧_关", "补帧_端侧补帧", "补帧_PC AI 补帧" };
            foreach (string pillName in expectedPills)
            {
                var btn = pillButtons.FirstOrDefault(b => b.name == pillName);
                Require(btn != null, "Missing VFI pill button: " + pillName);
            }

            var savedSr = enh.SrPreference;
            var savedVfi = enh.VfiPreference;
            try
            {
                pillButtons.First(b => b.name == "补帧_端侧补帧").onClick.Invoke();
                Require(enh.VfiPreference == VideoFrameInterpMode.OnDevice, "UI pill click failed for OnDevice");
                pillButtons.First(b => b.name == "补帧_关").onClick.Invoke();
                Require(enh.VfiPreference == VideoFrameInterpMode.Off, "UI pill click failed for Off");
                Record("ui-pills-verified", new { count = expectedPills.Length });

                const string clipOrigin = "http://127.0.0.1:18795";
                CatalogMedia MakeBenchClip(string fileName, string title) => new()
                {
                    Source = DeviceFolderRules.SourceId,
                    Uri = clipOrigin + "/" + fileName,
                    DeviceFilePath = "",
                    Title = title,
                    Projection = "flat",
                    Layout = "mono",
                    Duration = 28f
                };

                bool FrameReady() => player.HasFrame && !manager.IsLoadingVisual && !manager.IsSwitching &&
                    player.PlaybackError == null && player.IsPlaying.Value;

                IEnumerator OpenClip(CatalogMedia clip)
                {
                    int gen = manager.DecoderGeneration;
                    home.Play(clip, force2D: true);
                    yield return Until("open-" + clip.Title, () => manager.DecoderGeneration > gen && FrameReady(), 25f);
                }

                IEnumerator MeasureWindow(string phaseId, VideoSuperResMode sr, VideoFrameInterpMode vfi, float seconds)
                {
                    stage = phaseId;
                    enh.SetSrPreference(sr, persist: false);
                    enh.SetVfiPreference(vfi, persist: false);
                    // Allow 0.8s settle for Surface swap / shader warm-up before steady-state window
                    float settleUntil = Time.realtimeSinceStartup + 0.8f;
                    while (Time.realtimeSinceStartup < settleUntil)
                    {
                        if (!player.IsPlaying.Value && player.PositionMs >= 26000) player.SeekToPosition(0.05f);
                        yield return null;
                    }
                    if (player.PositionMs >= 24000)
                    {
                        player.SeekToPosition(0.05f);
                        yield return Until(phaseId + "-rewound", () => FrameReady() && player.PositionMs < 8000, 10f);
                    }

                    int startFrame = Time.frameCount;
                    int startBuffers = player.NativeBuffersThisSelection;
                    long startPos = player.PositionMs;
                    double t0 = Time.realtimeSinceStartupAsDouble;
                    while (Time.realtimeSinceStartupAsDouble - t0 < seconds)
                    {
                        Require(player.PlaybackError == null && player.HasFrame, phaseId + " playback fault");
                        yield return null;
                    }
                    double dt = Time.realtimeSinceStartupAsDouble - t0;
                    int unityFrames = Time.frameCount - startFrame;
                    int decodedBuffers = player.NativeBuffersThisSelection - startBuffers;
                    long posAdvance = player.PositionMs - startPos;
                    var dec = enh.CurrentDecision;
                    var resMgr = ResolutionManager.Instance;
                    float panelHz = resMgr ? resMgr.CurrentRefreshHz : 0f;
                    string nativeEnhance = player.GetNativeVideoEnhanceStatus();
                    Debug.Log($"[VfiBench] phase={phaseId} dt={dt:F2}s unityHz={unityFrames / dt:F1} panelHz={panelHz:F1} decodedHz={decodedBuffers / dt:F1} " +
                              $"sr={dec?.SrRoute} vfi={dec?.VfiRoute} badge={dec?.ActiveBadge} native={nativeEnhance} 3d={player.OnDevice3DActive}");
                    Record(phaseId, new
                    {
                        dt = Math.Round(dt, 3),
                        unityHz = Math.Round(unityFrames / dt, 1),
                        panelHz = Math.Round(panelHz, 1),
                        decodedHz = Math.Round(decodedBuffers / dt, 1),
                        posAdvanceMs = posAdvance,
                        width = player.ActiveVideoWidth,
                        height = player.ActiveVideoHeight,
                        srcFps = Math.Round(player.ActiveVideoFrameRate, 2),
                        srRoute = dec?.SrRoute.ToString() ?? "",
                        vfiRoute = dec?.VfiRoute.ToString() ?? "",
                        recommendedHz = dec?.RecommendedDisplayHz ?? 0f,
                        badge = dec?.ActiveBadge ?? "",
                        reason = dec?.StatusReason ?? "",
                        nativeStatus = nativeEnhance,
                        onDevice3D = player.OnDevice3DActive
                    });
                }

                // 2. 1080p24 2D benchmarks: Baseline -> Dynamic 72Hz (24x3) 1:1 VSync -> Full Refresh (90/96Hz) + SGSR
                yield return OpenClip(MakeBenchClip("vfi1080p24.mp4", "vfi1080p24"));
                yield return MeasureWindow("1080p24-2d-off", VideoSuperResMode.Off, VideoFrameInterpMode.Off, 3.6f);
                var q2StepProfile = VideoEnhancePlatformProfile.ForPlatform(HeadsetPlatformId.Quest2);
                VideoEnhanceController.SetPlatformProfileOverride(q2StepProfile);
                yield return MeasureWindow("1080p24-2d-vfi72", VideoSuperResMode.Off, VideoFrameInterpMode.OnDevice, 4.2f);
                VideoEnhanceController.SetPlatformProfileOverride(null);
                yield return MeasureWindow("1080p24-2d-vfifull-sgsr", VideoSuperResMode.Auto, VideoFrameInterpMode.OnDevice, 4.2f);

                // 3. 1080p24 On-Device 2D->3D (B3110 QNN HTP NPU Mono2Stereo / ZipDepth) + 1:1 VSync VFI + SGSR co-operation
                if (manager.CanUseOnDevice3DForCurrentFeed)
                {
                    enh.SetVfiPreference(VideoFrameInterpMode.Off, persist: false);
                    yield return Frames(6);
                    Require(manager.SetOnDevice3DEnabled(true), "SetOnDevice3DEnabled(true) refused on 1080p24");
                    yield return Until("1080p24-3d-ready", () => player.OnDevice3DActive && FrameReady(), 32f);
                    yield return MeasureWindow("1080p24-3d-vfifull-sgsr", VideoSuperResMode.Auto, VideoFrameInterpMode.OnDevice, 4.5f);
                    Require(manager.SetOnDevice3DEnabled(false), "SetOnDevice3DEnabled(false) refused");
                    yield return Until("1080p24-3d-exit", () => !player.OnDevice3DActive && FrameReady(), 8f);
                }

                // 4. 4K24 (3840x2160) 2D + 1:1 VSync VFI + SGSR strip-submission & GPU budget probe
                enh.SetVfiPreference(VideoFrameInterpMode.Off, persist: false);
                yield return OpenClip(MakeBenchClip("vfi4k24.mp4", "vfi4k24"));
                yield return MeasureWindow("4k24-2d-off", VideoSuperResMode.Off, VideoFrameInterpMode.Off, 3.6f);
                yield return MeasureWindow("4k24-2d-vfifull-sgsr", VideoSuperResMode.Auto, VideoFrameInterpMode.OnDevice, 4.5f);
            }
            finally
            {
                VideoEnhanceController.SetPlatformProfileOverride(null);
                if (player.IsOnDevice3DRequested || player.OnDevice3DActive) player.ForceAbortOnDevice3D();
                enh.SetSrPreference(savedSr, persist: false);
                enh.SetVfiPreference(savedVfi, persist: false);
            }
        }
    }
}
#endif
