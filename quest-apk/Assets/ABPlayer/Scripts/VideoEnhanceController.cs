using System;
using System.Collections;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace ABPlayer
{
    /// <summary>
    /// Orchestrates both Quest on-device video enhancement (SGSR v1, Anime Luma-CNN, conservative
    /// 30->90Hz optical flow placebo, optional Cinema refresh-rate match) and seamless PC realtime
    /// enhancement hot-switching (play original immediately -> commit PC enhanced stream within ~0.5s
    /// via VideoOutput.switchIfAligned -> auto-fallback to on-device SGSR on stall/seek/3D).
    /// </summary>
    public sealed class VideoEnhanceController : MonoBehaviour
    {
        const string PrefSrMode = "abp_enhance_sr_mode";
        const string PrefVfiModeLegacy = "abp_enhance_vfi_mode";
        const string PrefVfiMode = "abp_enhance_vfi_mode_v2";
        const string PrefPcAuto = "abp_enhance_pc_auto";
        const string PrefCinemaRefresh = "abp_enhance_cinema_refresh";

        const float PcUnstableCooldownSec = 25f;
        const float EvalIntervalSec = 0.5f;

        public static VideoEnhanceController Instance { get; private set; }
        public static event Action StateChanged;

        static VideoEnhancePlatformProfile profileOverride;

        public VideoEnhancePlatformProfile PlatformProfile { get; private set; }
        public VideoSuperResMode SrPreference { get; private set; } = VideoSuperResMode.Auto;
        public VideoFrameInterpMode VfiPreference { get; private set; } = VideoFrameInterpMode.Off;
        public bool AllowPcAutoEnhance { get; private set; } = true;
        public bool CinemaRefreshMatchEnabled { get; private set; }
        public VideoEnhanceDecision CurrentDecision { get; private set; } = new();
        public bool IsPcEnhanceStreamActive => pcStreamCommitted;

        MyVulkanSurfacePlugin plugin;
        VideoPlayerManager manager;
        MediaCatalogRepository catalog;

        string lastNativeConfigSig = "";
        string activePcSessionId = "";
        string activePcContentId = "";
        string activePcSourceUri = "";
        string activePcPreparedTrack = "";
        string activePcKey = "";
        bool pcStreamCommitted;
        bool pcSwitching;
        int pcEpoch;
        Coroutine pcRoutine;
        double pcUnstableUntil;

        // Rolling frame-drop watchdog for graceful on-device degradation (active playback only)
        float slowFrameWindowSec;
        int slowFrameCount;
        int windowFrameCount;
        int consecutiveBadWindows;
        bool sustainedFrameDrops;
        double dropResetAt;
        double nextPeriodicEvalAt;
        string lastContentId = "";
        int lastSrcW, lastSrcH;
        float lastSrcFps;
        bool hasEvaluatedState;
        VideoSuperResMode lastNotifiedSrPref;
        VideoFrameInterpMode lastNotifiedVfiPref;
        bool lastNotifiedPcAuto;
        bool lastNotifiedCinemaMatch;
        bool lastNotifiedPcAvailable;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void AutoBootstrap()
        {
            if (Instance != null) return;
            var go = new GameObject("ABPlayer VideoEnhanceController");
            DontDestroyOnLoad(go);
            go.AddComponent<VideoEnhanceController>();
        }

        /// <summary>
        /// Decoupling Hook #1: Allows platform ports (e.g. PICO Space Pro) to inject an explicit
        /// hardware/layer profile without altering Quest-side defaults or decision logic.
        /// </summary>
        public static void SetPlatformProfileOverride(VideoEnhancePlatformProfile profile)
        {
            profileOverride = profile;
            if (Instance != null)
            {
                Instance.PlatformProfile = profile ?? DetectRuntimeProfile();
                Instance.Reevaluate(forceNative: true);
            }
        }

        static VideoEnhancePlatformProfile DetectRuntimeProfile()
        {
            if (profileOverride != null) return profileOverride;
            var id = VideoEnhancePlatformProfile.DetectPlatform(
                SystemInfo.deviceModel,
                SystemInfo.processorType,
                SystemInfo.graphicsDeviceName);
            if (id == HeadsetPlatformId.Unknown && Application.isEditor)
                id = HeadsetPlatformId.Quest3;
#if ABPLAYER_PICO
            if (!Application.isEditor && (id == HeadsetPlatformId.Unknown || id == HeadsetPlatformId.Quest3))
                id = HeadsetPlatformId.PicoSpacePro;
#endif
            return VideoEnhancePlatformProfile.ForPlatform(id);
        }

        void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }
            Instance = this;
            PlatformProfile = DetectRuntimeProfile();
            LoadPreferences();
        }

        void OnEnable()
        {
            ResolutionManager.DisplayRateChanged += OnDisplayRateChanged;
            VirtualEnvironmentManager.EnvironmentChanged += OnEnvironmentChanged;
            TryBindServices();
        }

        void OnDisable()
        {
            ResolutionManager.DisplayRateChanged -= OnDisplayRateChanged;
            VirtualEnvironmentManager.EnvironmentChanged -= OnEnvironmentChanged;
            UnbindServices();
            TeardownPcSession(deleteRemote: true);
        }

        void OnDestroy()
        {
            if (Instance == this) Instance = null;
        }

        void LoadPreferences()
        {
            int sr = PlayerPrefs.GetInt(PrefSrMode, (int)VideoSuperResMode.Auto);
            SrPreference = Enum.IsDefined(typeof(VideoSuperResMode), sr) ? (VideoSuperResMode)sr : VideoSuperResMode.Auto;
            if (PlayerPrefs.HasKey(PrefVfiMode))
            {
                int vfi = PlayerPrefs.GetInt(PrefVfiMode, (int)VideoFrameInterpMode.Off);
                VfiPreference = Enum.IsDefined(typeof(VideoFrameInterpMode), vfi) ? (VideoFrameInterpMode)vfi : VideoFrameInterpMode.Off;
            }
            else
            {
                // Migrate legacy 3-state pref (0=Off, 1=removed on-device Lightweight, 2=PcAi) cleanly.
                int legacyVfi = PlayerPrefs.GetInt(PrefVfiModeLegacy, 0);
                VfiPreference = legacyVfi == 2 ? VideoFrameInterpMode.PcAi : VideoFrameInterpMode.Off;
            }
            AllowPcAutoEnhance = PlayerPrefs.GetInt(PrefPcAuto, 1) != 0;
            CinemaRefreshMatchEnabled = PlayerPrefs.GetInt(PrefCinemaRefresh, 0) != 0;
        }

        public void SetSrPreference(VideoSuperResMode mode, bool persist = true)
        {
            if (SrPreference == mode) return;
            SrPreference = mode;
            if (persist) SavePrefInt(PrefSrMode, (int)mode);
            Reevaluate(forceNative: true);
        }

        public void SetVfiPreference(VideoFrameInterpMode mode, bool persist = true)
        {
            if (VfiPreference == mode) return;
            VfiPreference = mode;
            if (persist) SavePrefInt(PrefVfiMode, (int)mode);
            Reevaluate(forceNative: true);
        }

        public void SetAllowPcAutoEnhance(bool enabled, bool persist = true)
        {
            if (AllowPcAutoEnhance == enabled) return;
            AllowPcAutoEnhance = enabled;
            if (persist) SavePrefInt(PrefPcAuto, enabled ? 1 : 0);
            if (!enabled) RevertPcEnhanceIfActive();
            Reevaluate(forceNative: true);
        }

        public void SetCinemaRefreshMatch(bool enabled, bool persist = true)
        {
            if (CinemaRefreshMatchEnabled == enabled) return;
            CinemaRefreshMatchEnabled = enabled;
            if (persist) SavePrefInt(PrefCinemaRefresh, enabled ? 1 : 0);
            if (!enabled) ResolutionManager.Instance?.SetDesiredRefreshRate(PlatformProfile.DefaultDisplayRefreshHz);
            Reevaluate(forceNative: false);
        }

        static void SavePrefInt(string key, int val)
        {
            PlayerPrefs.SetInt(key, val);
            var net = PlayerApp.GetNetworkManager();
            if (net == null || !net.Connections.IsPreview) PlayerPrefs.Save();
        }

        void TryBindServices()
        {
            if (!plugin)
            {
                plugin = MyVulkanSurfacePlugin.Instance;
                if (plugin)
                {
                    plugin.FormatChanged += OnMediaChanged;
                    plugin.OnDevice3DStateChanged += OnMediaChanged;
                    plugin.TrackSwitchCommitted += OnTrackSwitchCommitted;
                    plugin.PrimarySeekRequested += OnPrimarySeekRequested;
                }
            }
            if (!manager) manager = PlayerApp.GetVideoPlayerManager();
            if (catalog == null)
            {
                catalog = PlayerApp.GetNetworkManager()?.Catalog;
                if (catalog != null) catalog.CapabilitiesChanged += OnCapabilitiesChanged;
            }
        }

        void UnbindServices()
        {
            if (plugin)
            {
                plugin.FormatChanged -= OnMediaChanged;
                plugin.OnDevice3DStateChanged -= OnMediaChanged;
                plugin.TrackSwitchCommitted -= OnTrackSwitchCommitted;
                plugin.PrimarySeekRequested -= OnPrimarySeekRequested;
            }
            if (catalog != null) catalog.CapabilitiesChanged -= OnCapabilitiesChanged;
        }

        void OnMediaChanged() => Reevaluate(forceNative: false);
        void OnCapabilitiesChanged(ServiceCapabilitySnapshot _) => Reevaluate(forceNative: false);
        void OnEnvironmentChanged(VirtualEnvironmentDescriptor _) => Reevaluate(forceNative: false);
        void OnDisplayRateChanged(float _, bool __) => Reevaluate(forceNative: true);

        void OnTrackSwitchCommitted(string content, string session, string track)
        {
            if (pcSwitching && !string.IsNullOrEmpty(activePcPreparedTrack) && track == activePcPreparedTrack)
            {
                pcSwitching = false;
                pcStreamCommitted = true;
                Reevaluate(forceNative: true);
                StateChanged?.Invoke();
            }
            else if (pcStreamCommitted && track != activePcPreparedTrack)
            {
                // Switched away to original or PC 3D track.
                TeardownPcSession(deleteRemote: true);
                Reevaluate(forceNative: true);
            }
        }

        void OnPrimarySeekRequested(long targetMs)
        {
            if (pcSwitching)
            {
                // User scrubbed before initial hot-switch finished: discard stale pre-switch session
                // so the next tick starts cleanly at the new position.
                TeardownPcSession(deleteRemote: true);
                return;
            }
            // When pcStreamCommitted is already active, the PC enhance playlist exposes the full
            // VOD 0.5s timeline and server get_segment() auto-seeks on demand without racing ExoPlayer.
        }

        void Update()
        {
            if (!plugin || !manager || catalog == null) TryBindServices();
            UpdateFrameDropWatchdog();

            double now = Time.realtimeSinceStartupAsDouble;
            if (!plugin) return;

            bool contentChanged = (plugin.currentTrackedContentId ?? "") != lastContentId ||
                                  plugin.ActiveVideoWidth != lastSrcW ||
                                  plugin.ActiveVideoHeight != lastSrcH ||
                                  Mathf.Abs(plugin.ActiveVideoFrameRate - lastSrcFps) > 0.25f;
            if (contentChanged)
            {
                if ((plugin.currentTrackedContentId ?? "") != lastContentId)
                {
                    TeardownPcSession(deleteRemote: true);
                }
                ResetFrameDropWatchdog();
                lastContentId = plugin.currentTrackedContentId ?? "";
                lastSrcW = plugin.ActiveVideoWidth;
                lastSrcH = plugin.ActiveVideoHeight;
                lastSrcFps = plugin.ActiveVideoFrameRate;
                Reevaluate(forceNative: true);
                nextPeriodicEvalAt = now + EvalIntervalSec;
                return;
            }

            if (now >= nextPeriodicEvalAt)
            {
                nextPeriodicEvalAt = now + EvalIntervalSec;
                Reevaluate(forceNative: false);
            }
        }

        void ResetFrameDropWatchdog()
        {
            slowFrameWindowSec = 0f;
            slowFrameCount = 0;
            windowFrameCount = 0;
            consecutiveBadWindows = 0;
        }

        void UpdateFrameDropWatchdog()
        {
            if (sustainedFrameDrops && Time.realtimeSinceStartupAsDouble >= dropResetAt)
            {
                sustainedFrameDrops = false;
                ResetFrameDropWatchdog();
                Reevaluate(forceNative: true);
                return;
            }

            // Monitor sustained drops while actively playing video with any on-device SR shader enabled;
            // never penalize menu browsing, UI switches, video loads, or sleep/wake stalls.
            bool activelyEnhancing = plugin && plugin.HasFrame && plugin.IsPlaying.Value
                && manager && !manager.IsSwitching && !manager.IsLoadingVisual
                && CurrentDecision != null
                && CurrentDecision.OnDeviceSrMode != OnDeviceSrShaderMode.Off;
            if (!activelyEnhancing)
            {
                ResetFrameDropWatchdog();
                return;
            }

            float dt = Time.unscaledDeltaTime;
            // Ignore single-frame system pauses / wake-ups (> 250ms)
            if (dt <= 0f || dt > 0.25f) return;

            float targetHz = ResolutionManager.Instance ? ResolutionManager.Instance.CurrentRefreshHz : 90f;
            float budgetSec = 1f / Mathf.Max(60f, targetHz);
            windowFrameCount++;
            if (dt > budgetSec * 1.55f) slowFrameCount++;
            slowFrameWindowSec += dt;
            if (slowFrameWindowSec >= 2.0f)
            {
                float ratio = windowFrameCount > 0 ? (float)slowFrameCount / windowFrameCount : 0f;
                bool bad = slowFrameCount >= 24 && ratio >= 0.22f;
                slowFrameWindowSec = 0f;
                slowFrameCount = 0;
                windowFrameCount = 0;
                consecutiveBadWindows = bad ? consecutiveBadWindows + 1 : 0;
                if (consecutiveBadWindows >= 3 && !sustainedFrameDrops)
                {
                    sustainedFrameDrops = true;
                    consecutiveBadWindows = 0;
                    dropResetAt = Time.realtimeSinceStartupAsDouble + 15.0;
                    Reevaluate(forceNative: true);
                }
            }
        }

        public void Reevaluate(bool forceNative)
        {
            if (PlatformProfile == null) PlatformProfile = DetectRuntimeProfile();
            var caps = catalog?.Capabilities;
            var pcCaps = caps != null && caps.IsSpatialOnline && caps.Enhance != null
                ? caps.Enhance
                : PcEnhanceCapabilities.Unavailable(caps != null && !caps.IsSpatialOnline ? "PC 服务未连接" : "PC 增强不可用");

            var feed = manager ? manager.CurrentPlayingFeed : null;
            var desc = manager ? manager.ActiveSourceDescriptor : null;
            string srcName = desc?.Source ?? feed?.catalogMedia?.Source ?? "";
            string rawUri = ResolvePcEnhanceSourceUri(feed, desc);

            bool hasFrame = plugin && plugin.HasFrame && plugin.ActiveVideoWidth > 0 && plugin.ActiveVideoHeight > 0;
            bool isPc3D = manager && manager.CurrentDisplayMode == PlaybackDisplayMode.PcRtx3D;
            bool isOnDevice3D = plugin && (plugin.IsOnDevice3DRequested || plugin.OnDevice3DActive || plugin.OnDevice3DOverlayActive);
            bool isPano = plugin && (plugin.IsPanoMode.Value || plugin.Projection != MyVulkanSurfacePlugin.VideoProjection.Flat);
            bool isNativeStereo = plugin && plugin.StereoLayout != 0 && !isPc3D;
            bool isLive = desc != null && (desc.IsBilibiliLive || !desc.Seekable);

            var envMgr = VirtualEnvironmentManager.Instance;
            bool heavyEnv = VirtualEnvironmentManager.IsVirtualEnvironmentSelected &&
                            envMgr && envMgr.TargetDescriptor && !envMgr.TargetDescriptor.isPassthrough;
            var resMgr = ResolutionManager.Instance;

            var evalInput = new VideoEnhanceEvalInput
            {
                Platform = PlatformProfile,
                Pc = pcCaps,
                SrPreference = SrPreference,
                VfiPreference = VfiPreference,
                AllowPcAutoEnhance = AllowPcAutoEnhance,
                CinemaRefreshMatchEnabled = CinemaRefreshMatchEnabled,
                SourceWidth = hasFrame ? plugin.ActiveVideoWidth : 0,
                SourceHeight = hasFrame ? plugin.ActiveVideoHeight : 0,
                SourceFps = hasFrame ? plugin.ActiveVideoFrameRate : 0f,
                DurationSeconds = plugin && plugin.currentTrackedDurationMs > 0 ? plugin.currentTrackedDurationMs / 1000d : (feed?.catalogMedia?.Duration ?? 0d),
                IsLive = isLive,
                IsPanoramic = isPano,
                IsNativeStereo = isNativeStereo,
                IsOnDevice3DActive = isOnDevice3D,
                IsPc3DActive = isPc3D,
                IsPcLocalSource = !string.IsNullOrEmpty(rawUri) && VideoEnhanceRules.IsPcLocalMediaSource(srcName, rawUri),
                OutputEyeWidth = plugin ? plugin.ActiveOverlayEyeWidth : PlatformProfile.NominalOverlayEyeWidth,
                OutputEyeHeight = plugin ? plugin.ActiveOverlayEyeHeight : PlatformProfile.NominalOverlayEyeHeight,
                CurrentDisplayHz = resMgr ? resMgr.CurrentRefreshHz : PlatformProfile.DefaultDisplayRefreshHz,
                AvailableDisplayHz = resMgr ? resMgr.AvailableRefreshRates : Array.Empty<float>(),
                ThermalThrottled = resMgr && resMgr.IsThermalThrottled,
                SustainedFrameDrops = sustainedFrameDrops,
                PcStreamUnstable = Time.realtimeSinceStartupAsDouble < pcUnstableUntil,
                InHeavyVirtualEnvironment = heavyEnv,
                IsFeedShortStream = feed?.catalogMedia?.Duration is > 0 and < 180
            };

            // When already displaying the PC enhanced stream, keep on-device SR off so we never double-process.
            var prevDecision = CurrentDecision;
            bool prevCommitted = pcStreamCommitted;
            bool prevSwitching = pcSwitching;
            var decision = VideoEnhanceRules.Evaluate(evalInput);
            CurrentDecision = decision;

            OnDeviceSrShaderMode effectiveSr = pcStreamCommitted ? OnDeviceSrShaderMode.Off : decision.OnDeviceSrMode;
            float effectiveSrStrength = pcStreamCommitted ? 0f : decision.OnDeviceSrStrength;

            PushNativeEnhanceConfig(effectiveSr, effectiveSrStrength, forceNative);

            ApplyCinemaRefreshIfNeeded(decision);
            DrivePcEnhanceLifecycle(decision, rawUri, hasFrame);

            bool pcAvailableNow = pcCaps.Available;
            bool changed = !hasEvaluatedState
                || forceNative
                || prevCommitted != pcStreamCommitted
                || prevSwitching != pcSwitching
                || lastNotifiedSrPref != SrPreference
                || lastNotifiedVfiPref != VfiPreference
                || lastNotifiedPcAuto != AllowPcAutoEnhance
                || lastNotifiedCinemaMatch != CinemaRefreshMatchEnabled
                || lastNotifiedPcAvailable != pcAvailableNow
                || prevDecision == null
                || !decision.Matches(prevDecision);
            if (changed)
            {
                hasEvaluatedState = true;
                lastNotifiedSrPref = SrPreference;
                lastNotifiedVfiPref = VfiPreference;
                lastNotifiedPcAuto = AllowPcAutoEnhance;
                lastNotifiedCinemaMatch = CinemaRefreshMatchEnabled;
                lastNotifiedPcAvailable = pcAvailableNow;
                StateChanged?.Invoke();
            }
        }

        void PushNativeEnhanceConfig(OnDeviceSrShaderMode srMode, float srStrength, bool force)
        {
            if (!plugin) return;
            string sig = $"{(int)srMode}|{srStrength:F2}";
            if (!force && sig == lastNativeConfigSig) return;
            lastNativeConfigSig = sig;
            plugin.ApplyVideoEnhanceConfig(srMode, srStrength);
        }

        void ApplyCinemaRefreshIfNeeded(VideoEnhanceDecision decision)
        {
            var resMgr = ResolutionManager.Instance;
            if (!resMgr) return;
            if (decision.RecommendedDisplayHz > 50f)
                resMgr.SetDesiredRefreshRate(decision.RecommendedDisplayHz);
            else if (Mathf.Abs(resMgr.TargetRefreshHz - PlatformProfile.DefaultDisplayRefreshHz) > 0.5f)
                resMgr.SetDesiredRefreshRate(PlatformProfile.DefaultDisplayRefreshHz);
        }

        static string ResolvePcEnhanceSourceUri(ABPlayer.Models.Feed feed, PlaybackSourceDescriptor desc)
        {
            if (feed?.catalogMedia != null)
            {
                if (feed.catalogMedia.MovieId > 0)
                {
                    int fid = feed.catalogMedia.FileId;
                    return fid > 0 ? $"avm:{feed.catalogMedia.MovieId}:{fid}" : $"avm:{feed.catalogMedia.MovieId}";
                }
                if (!string.IsNullOrEmpty(feed.catalogMedia.Uri))
                    return feed.catalogMedia.Uri;
            }
            return desc?.PrimaryVideoUrl ?? "";
        }

        void DrivePcEnhanceLifecycle(VideoEnhanceDecision decision, string sourceUri, bool hasFrame)
        {
            if (!decision.WantPcEnhanceSession || !hasFrame || !plugin || !manager || manager.IsSwitching || manager.IsLoadingVisual)
            {
                if (!decision.WantPcEnhanceSession && (pcStreamCommitted || pcSwitching || !string.IsNullOrEmpty(activePcSessionId)))
                {
                    RevertPcEnhanceIfActive();
                }
                return;
            }
            if (Application.platform != RuntimePlatform.Android) return;

            string contentId = plugin.currentTrackedContentId ?? "";
            string key = $"{contentId}|{sourceUri}|{decision.PcSrMode}|{decision.PcVfiMode}|{decision.PcRequestTargetHeight}|{decision.PcRequestTargetFps:0.#}";
            if ((pcStreamCommitted || pcSwitching) && key == activePcKey) return;

            // Start seamless background PC enhancement session while original 2D plays uninterrupted
            TeardownPcSession(deleteRemote: true);
            activePcKey = key;
            activePcContentId = contentId;
            activePcSourceUri = sourceUri;
            pcSwitching = true;
            pcRoutine = StartCoroutine(StartAndHotSwitchPcRoutine(++pcEpoch, sourceUri, decision));
        }

        IEnumerator StartAndHotSwitchPcRoutine(int epoch, string sourceUri, VideoEnhanceDecision decision)
        {
            var net = PlayerApp.GetNetworkManager();
            var spatial = net?.Catalog?.Spatial;
            if (spatial == null || !plugin) { pcSwitching = false; yield break; }

            // Lead slightly ahead (+0.8s) so PC first 0.5s fMP4 segment meets live playback head cleanly
            double leadSec = Math.Max(0d, (plugin.EffectivePositionMs + 800L) / 1000d);
            JObject resp = null;
            long code = 0;
            yield return spatial.StartEnhanceSession(
                sourceUri,
                decision.PcSrMode,
                decision.PcVfiMode,
                decision.PcRequestTargetHeight,
                decision.PcRequestTargetFps,
                leadSec,
                (j, c) => { resp = j; code = c; });

            if (epoch != pcEpoch || !plugin || (plugin.currentTrackedContentId ?? "") != activePcContentId)
                yield break;

            string sid = resp?["session_id"]?.ToString() ?? "";
            string relUrl = resp?["stream_url"]?.ToString() ?? "";
            if (code != 200 || string.IsNullOrEmpty(sid) || string.IsNullOrEmpty(relUrl))
            {
                pcSwitching = false;
                pcUnstableUntil = Time.realtimeSinceStartupAsDouble + PcUnstableCooldownSec;
                Reevaluate(forceNative: true);
                yield break;
            }

            activePcSessionId = sid;
            string fullUrl = spatial.EnhanceStreamUrl(relUrl);
            var headers = net.Connections.MediaHeaders(net.avmOrigin, fullUrl, fullUrl);

            long targetPosMs = (long)Math.Round(leadSec * 1000d);
            if (!plugin.PrepareSecondaryTrack(fullUrl, plugin.currentTrackedContentId, plugin.currentTrackedPlaySessionId,
                    targetPosMs, 0, headers))
            {
                pcSwitching = false;
                TeardownPcSession(deleteRemote: true);
                yield break;
            }
            activePcPreparedTrack = plugin.SecondaryTrackId;

            double deadline = Time.realtimeSinceStartupAsDouble + 6.0;
            while (epoch == pcEpoch && plugin && plugin.SecondaryTrackId == activePcPreparedTrack && !plugin.SecondaryReady &&
                   Time.realtimeSinceStartupAsDouble < deadline)
            {
                yield return null;
            }

            if (epoch != pcEpoch || !plugin || plugin.SecondaryTrackId != activePcPreparedTrack || !plugin.SecondaryReady)
            {
                pcSwitching = false;
                plugin?.CancelSecondaryTrack();
                pcUnstableUntil = Time.realtimeSinceStartupAsDouble + PcUnstableCooldownSec;
                TeardownPcSession(deleteRemote: true);
                Reevaluate(forceNative: true);
                yield break;
            }

            // Seamless 45ms frame-aligned commit via VideoOutput.switchIfAligned()
            if (!plugin.CommitTrackSwitch(0f))
            {
                pcSwitching = false;
                TeardownPcSession(deleteRemote: true);
            }
        }

        void RevertPcEnhanceIfActive()
        {
            bool wasCommitted = pcStreamCommitted;
            double resumeSec = plugin ? Math.Max(0d, plugin.EffectivePositionMs / 1000d) : 0d;
            TeardownPcSession(deleteRemote: true);
            if (wasCommitted && manager)
            {
                // Return cleanly to direct original track (works for AVM movies + PC folders alike).
                manager.ReturnToOriginal2DFromEnhance(resumeSec);
            }
        }

        void TeardownPcSession(bool deleteRemote)
        {
            pcEpoch++;
            if (pcRoutine != null) { StopCoroutine(pcRoutine); pcRoutine = null; }
            if (pcSwitching && plugin) plugin.CancelSecondaryTrack();
            string sid = activePcSessionId;
            activePcSessionId = "";
            activePcPreparedTrack = "";
            activePcKey = "";
            pcSwitching = false;
            pcStreamCommitted = false;
            if (deleteRemote && !string.IsNullOrEmpty(sid))
            {
                var spatial = PlayerApp.GetNetworkManager()?.Catalog?.Spatial;
                if (spatial != null && isActiveAndEnabled)
                    StartCoroutine(spatial.DeleteEnhanceSession(sid));
            }
        }
    }
}
