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
        const string PrefVfiModeV2 = "abp_enhance_vfi_mode_v2";
        const string PrefVfiModeV3 = "abp_enhance_vfi_mode_v3";
        const string PrefVfiMode = "abp_enhance_vfi_mode_v4";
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
        internal bool SharpenPaused => picoBudget.ThermalProtection || sustainedFrameDrops;

        MyVulkanSurfacePlugin plugin;
        VideoPlayerManager manager;
        MediaCatalogRepository catalog;
        IDisposable viewSub;

        string lastNativeConfigSig = "";
        float lastPushedDisplayHz;
        string activePcSessionId = "";
        PcEnhanceSource pcSource;
        string activePcPreparedTrack = "";
        string activePcKey = "";
        bool pcStreamCommitted;
        bool pcSwitching;
        int pcEpoch;
        Coroutine pcRoutine;
        double pcUnstableUntil;

        // Rolling frame-drop watchdog for graceful on-device degradation (active playback only):
        // Anime4K (M) -> Anime4K (S) -> SGSR -> Off.
        float slowFrameWindowSec;
        int slowFrameCount;
        int windowFrameCount;
        int consecutiveBadWindows;
        bool animeTierDowngraded;
        double animeTierResetAt;
        bool animeOverloaded;
        double animeOverloadResetAt;
        bool sustainedFrameDrops;
        double dropResetAt;
        double nextPeriodicEvalAt;
        string lastContentId = "";
        string lastPlaySession = "";
        readonly PicoPlaybackBudget picoBudget = new();
        bool IsPico => PlatformProfile?.IsPico == true;
        int lastSrcW, lastSrcH;
        float lastSrcFps;
        int nativeVfiStepDown;
        bool nativeVfiUnavailable;
        int lastReportedEnhancement = -1;
        double nextNativeTelemetryAt;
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
            if (!Application.isEditor)
                id = PicoDevice.Platform == HeadsetPlatformId.Unknown && SystemInfo.deviceModel.Contains("swan_x86_64")
                    ? HeadsetPlatformId.PicoSpacePro : PicoDevice.Platform;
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
            if (PlatformProfile != null)
                ResolutionManager.Instance?.SetDesiredRefreshRate(PlatformProfile.DefaultDisplayRefreshHz);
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
            else if (PlayerPrefs.HasKey(PrefVfiModeV3))
            {
                int v3 = PlayerPrefs.GetInt(PrefVfiModeV3, 0);
                VfiPreference = v3 is 1 or 2
                    ? VideoFrameInterpMode.OnDevice
                    : (v3 == 3 ? VideoFrameInterpMode.PcAi : VideoFrameInterpMode.Off);
            }
            else if (PlayerPrefs.HasKey(PrefVfiModeV2))
            {
                int v2 = PlayerPrefs.GetInt(PrefVfiModeV2, 0);
                VfiPreference = v2 == 1 ? VideoFrameInterpMode.PcAi : VideoFrameInterpMode.Off;
            }
            else
            {
                int legacyVfi = PlayerPrefs.GetInt(PrefVfiModeLegacy, 0);
                VfiPreference = legacyVfi == 2 ? VideoFrameInterpMode.PcAi : VideoFrameInterpMode.Off;
            }
            AllowPcAutoEnhance = PlayerPrefs.GetInt(PrefPcAuto, 1) != 0;
            CinemaRefreshMatchEnabled = PlayerPrefs.GetInt(PrefCinemaRefresh, 0) != 0;
            // Do not overwrite preferences when moving between headsets.
            if (PlatformProfile.PlatformId == HeadsetPlatformId.Pico4)
            {
                if (SrPreference == VideoSuperResMode.Anime) SrPreference = VideoSuperResMode.Auto;
                if (VfiPreference == VideoFrameInterpMode.OnDevice) VfiPreference = VideoFrameInterpMode.Off;
            }
        }

        public void SetSrPreference(VideoSuperResMode mode, bool persist = true)
        {
            if (PlatformProfile.PlatformId == HeadsetPlatformId.Pico4 && mode == VideoSuperResMode.Anime) return;
            if (SrPreference == mode) return;
            SrPreference = mode;
            if (IsPico)
            {
                sustainedFrameDrops = animeTierDowngraded = animeOverloaded = false;
                ResetFrameDropWatchdog();
            }
            if (persist) SavePrefInt(PrefSrMode, (int)mode);
            Reevaluate(forceNative: true);
        }

        public void SetVfiPreference(VideoFrameInterpMode mode, bool persist = true)
        {
            if (mode == VideoFrameInterpMode.OnDevice && PlatformProfile.PlatformId == HeadsetPlatformId.Pico4) return;
            if (VfiPreference == mode && nativeVfiStepDown == 0) return;
            VfiPreference = mode;
            nativeVfiStepDown = 0;
            ResetFrameDropWatchdog();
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
                    plugin.ChromaKeyChanged += OnMediaChanged;
                    plugin.RvmMattingChanged += OnMediaChanged;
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
            if (viewSub == null)
            {
                var vm = PlayerApp.GetViewModel();
                if (vm != null)
                {
                    viewSub = vm.CurrentView.ObserveOnCurrentSynchronizationContext().Subscribe(_ => Reevaluate(forceNative: true));
                }
            }
        }

        void UnbindServices()
        {
            if (plugin)
            {
                plugin.FormatChanged -= OnMediaChanged;
                plugin.ChromaKeyChanged -= OnMediaChanged;
                plugin.RvmMattingChanged -= OnMediaChanged;
                plugin.OnDevice3DStateChanged -= OnMediaChanged;
                plugin.TrackSwitchCommitted -= OnTrackSwitchCommitted;
                plugin.PrimarySeekRequested -= OnPrimarySeekRequested;
            }
            if (catalog != null) catalog.CapabilitiesChanged -= OnCapabilitiesChanged;
            viewSub?.Dispose();
            viewSub = null;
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
                Debug.Log("[ABPEnhance] pc=committed");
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

            if (pcSwitching && !string.IsNullOrEmpty(activePcPreparedTrack) &&
                plugin.SecondaryTrackId != activePcPreparedTrack && plugin.CurrentTrackId != activePcPreparedTrack)
            {
                Debug.LogWarning("[ABPEnhance] pc=handoff_cancelled");
                if (plugin.SecondaryError != null) pcUnstableUntil = now + PcUnstableCooldownSec;
                TeardownPcSession(deleteRemote: true);
            }

            bool sessionChanged = (plugin.currentTrackedPlaySessionId ?? "") != lastPlaySession;
            bool contentChanged = sessionChanged || (plugin.currentTrackedContentId ?? "") != lastContentId ||
                                  plugin.ActiveVideoWidth != lastSrcW ||
                                  plugin.ActiveVideoHeight != lastSrcH ||
                                  Mathf.Abs(plugin.ActiveVideoFrameRate - lastSrcFps) > 0.25f;
            if (contentChanged)
            {
                ResetFrameDropWatchdog();
                // A seek / adaptive format update in the same PICO session must not re-arm a failed tier.
                if (!IsPico || sessionChanged)
                {
                    animeTierDowngraded = false;
                    animeOverloaded = false;
                    nativeVfiStepDown = 0;
                    if (IsPico) sustainedFrameDrops = false;
                }
                lastPlaySession = plugin.currentTrackedPlaySessionId ?? "";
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
                PollNativeVfiStepDown(now);
                Reevaluate(forceNative: false);
            }
        }

        void PollNativeVfiStepDown(double now)
        {
            if (!plugin || now < nextNativeTelemetryAt) return;
            if (VfiPreference != VideoFrameInterpMode.OnDevice || CurrentDecision.OnDeviceVfi == OnDeviceVfiMode.Off) return;
            nextNativeTelemetryAt = now + 0.5;
            string status = plugin.GetNativeVideoEnhanceStatus();
            if (string.IsNullOrEmpty(status)) return;
            int idx = status.IndexOf("stepDown=", StringComparison.Ordinal);
            if (idx >= 0 && idx + 9 < status.Length)
            {
                char c = status[idx + 9];
                if (c is >= '0' and <= '2')
                {
                    int parsed = c - '0';
                    if (parsed > nativeVfiStepDown) nativeVfiStepDown = parsed;
                }
            }
            if (status.IndexOf("unavail=1", StringComparison.Ordinal) >= 0)
            {
                nativeVfiUnavailable = true;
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
            double now = Time.realtimeSinceStartupAsDouble;
            bool recovered = false;
            if (!IsPico && sustainedFrameDrops && now >= dropResetAt)
            {
                sustainedFrameDrops = false;
                recovered = true;
            }
            if (!IsPico && animeOverloaded && now >= animeOverloadResetAt)
            {
                animeOverloaded = false;
                recovered = true;
            }
            if (!IsPico && animeTierDowngraded && now >= animeTierResetAt)
            {
                animeTierDowngraded = false;
                recovered = true;
            }
            if (recovered)
            {
                ResetFrameDropWatchdog();
                Reevaluate(forceNative: true);
                return;
            }

            // Monitor sustained drops while actively playing video with any on-device SR shader enabled;
            // never penalize menu browsing, UI switches, video loads, or sleep/wake stalls.
            bool activelyEnhancing = plugin && plugin.HasFrame && plugin.IsPlaying.Value
                && manager && !manager.IsSwitching && !manager.IsLoadingVisual
                && CurrentDecision != null
                && ((!pcStreamCommitted && (CurrentDecision.OnDeviceSrMode != OnDeviceSrShaderMode.Off
                    || CurrentDecision.OnDeviceVfi != OnDeviceVfiMode.Off))
                    || (plugin.PictureSharpen > 0 && !SharpenPaused && !plugin.IsPortraitPassthroughActive));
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
                if (consecutiveBadWindows >= 3)
                {
                    consecutiveBadWindows = 0;
                    Debug.LogWarning($"[ABPEnhance] sustainedDrops ratio={ratio:F2} hz={targetHz:F1} sr={CurrentDecision.OnDeviceSrMode} vfi={CurrentDecision.OnDeviceVfi}");
                    if (IsPico && CurrentDecision.OnDeviceVfi != OnDeviceVfiMode.Off)
                    {
                        nativeVfiStepDown = Math.Max(nativeVfiStepDown,
                            PicoPlaybackBudget.StepAfterDrops(CurrentDecision.OnDeviceVfi));
                        Reevaluate(forceNative: true);
                    }
                    else if (CurrentDecision.OnDeviceSrMode == OnDeviceSrShaderMode.AnimeLumaCnn
                        && CurrentDecision.OnDeviceAnimeTier == Anime4kTier.Medium
                        && !animeTierDowngraded)
                    {
                        animeTierDowngraded = true;
                        animeTierResetAt = now + 30.0;
                        Reevaluate(forceNative: true);
                    }
                    else if (CurrentDecision.OnDeviceSrMode == OnDeviceSrShaderMode.AnimeLumaCnn
                        && !animeOverloaded)
                    {
                        animeOverloaded = true;
                        animeOverloadResetAt = now + 25.0;
                        Reevaluate(forceNative: true);
                    }
                    else if (!sustainedFrameDrops)
                    {
                        sustainedFrameDrops = true;
                        dropResetAt = now + 15.0;
                        Reevaluate(forceNative: true);
                    }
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

            var vm = PlayerApp.GetViewModel();
            bool inFeedView = vm == null || vm.CurrentView?.Value == null || vm.CurrentView.Value.IsFeedStream;
            bool hasFrame = inFeedView && plugin && plugin.HasFrame && plugin.ActiveVideoWidth > 0 && plugin.ActiveVideoHeight > 0;
            if ((pcSwitching || pcStreamCommitted) && (!plugin || !pcSource.Matches(
                    plugin.currentTrackedContentId, plugin.currentTrackedPlaySessionId, rawUri)
                    || (pcStreamCommitted && plugin.CurrentTrackId != activePcPreparedTrack)))
            {
                // A new part may keep the same feed ID. Never reopen the previous part on it.
                Debug.Log("[ABPEnhance] pc=source_changed");
                TeardownPcSession(deleteRemote: true);
            }
            bool isPc3D = manager && manager.CurrentDisplayMode == PlaybackDisplayMode.PcRtx3D;
            bool isOnDevice3D = plugin && (plugin.IsOnDevice3DRequested || plugin.OnDevice3DActive || plugin.OnDevice3DOverlayActive);
            bool isPano = plugin && (plugin.IsPanoMode.Value || plugin.Projection != MyVulkanSurfacePlugin.VideoProjection.Flat);
            bool isNativeStereo = plugin && plugin.StereoLayout != 0 && !isPc3D;
            bool isLive = desc != null && (desc.IsBilibiliLive || !desc.Seekable);

            var envMgr = VirtualEnvironmentManager.Instance;
            bool heavyEnv = VirtualEnvironmentManager.IsVirtualEnvironmentSelected &&
                            envMgr && envMgr.TargetDescriptor && !envMgr.TargetDescriptor.isPassthrough;
            var resMgr = ResolutionManager.Instance;
            if (IsPico && resMgr)
            {
                bool previous = picoBudget.ThermalProtection;
                picoBudget.ObserveThermal(resMgr.OsThermalStatus);
                if (previous != picoBudget.ThermalProtection)
                    Debug.Log($"[ABPEnhance] thermalProtection={picoBudget.ThermalProtection} thermal={resMgr.OsThermalStatus}");
            }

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
                ThermalProtection = picoBudget.ThermalProtection,
                UsesColorKey = plugin && plugin.ChromaKey.UsesColorKey,
                RvmMattingActive = plugin && plugin.IsRvmMattingBusyOrActive,
                SustainedFrameDrops = sustainedFrameDrops,
                AnimeTierDowngraded = animeTierDowngraded,
                AnimeOverloaded = animeOverloaded,
                NativeVfiStepDown = nativeVfiStepDown,
                NativeVfiUnavailable = nativeVfiUnavailable,
                PcStreamUnstable = Time.realtimeSinceStartupAsDouble < pcUnstableUntil,
                InHeavyVirtualEnvironment = heavyEnv,
                IsFeedShortStream = feed?.catalogMedia?.Duration is > 0 and < 180
            };

            if (inFeedView && (pcSwitching || pcStreamCommitted))
                pcSource.ApplyFormat(evalInput);

            // When already displaying the PC enhanced stream, keep on-device SR off so we never double-process.
            var prevDecision = CurrentDecision;
            bool prevCommitted = pcStreamCommitted;
            bool prevSwitching = pcSwitching;
            var decision = VideoEnhanceRules.Evaluate(evalInput);
            CurrentDecision = decision;
            if (prevDecision?.OnDeviceVfi != decision.OnDeviceVfi || prevDecision?.OnDeviceSrMode != decision.OnDeviceSrMode)
                ResetFrameDropWatchdog();

            OnDeviceSrShaderMode effectiveSr = pcStreamCommitted ? OnDeviceSrShaderMode.Off : decision.OnDeviceSrMode;
            float effectiveSrStrength = pcStreamCommitted ? 0f : decision.OnDeviceSrStrength;
            Anime4kTier effectiveAnimeTier = pcStreamCommitted ? Anime4kTier.Off : decision.OnDeviceAnimeTier;
            OnDeviceVfiMode effectiveVfi = pcStreamCommitted ? OnDeviceVfiMode.Off : decision.OnDeviceVfi;

            PushNativeEnhanceConfig(effectiveSr, effectiveSrStrength, effectiveAnimeTier, effectiveVfi, evalInput.CurrentDisplayHz, forceNative);
            if (plugin) plugin.SyncNativePictureSharpen();

            bool electiveMono72 = IsPico && resMgr && resMgr.TargetRefreshHz >= 89f &&
                decision.VfiRoute == VideoVfiRoute.OnDevice72 && !evalInput.ThermalThrottled && nativeVfiStepDown == 0;
            if (!IsPico || !picoBudget.HoldRefresh(hasFrame, Time.realtimeSinceStartupAsDouble, electiveMono72,
                    electiveMono72 && manager && (manager.IsSwitching || manager.IsExpectingAutoOnDevice3D)))
                ApplyDisplayRefreshIfNeeded(decision);
            DrivePcEnhanceLifecycle(decision, rawUri, hasFrame, evalInput);

            if (Application.platform == RuntimePlatform.Android && inFeedView && plugin &&
                (decision.WantPcEnhanceSession || decision.OnDeviceSrMode != OnDeviceSrShaderMode.Off ||
                 decision.OnDeviceVfi != OnDeviceVfiMode.Off || plugin.PictureSharpen > 0))
            {
                int rendered = hasFrame ? plugin.GetRenderedEnhancement() : -1;
                VideoEnhanceRules.ApplyRenderedStatus(decision, rendered, pcStreamCommitted, evalInput.CurrentDisplayHz);
                if (rendered != lastReportedEnhancement || prevDecision?.SrRoute != decision.SrRoute ||
                    prevDecision?.VfiRoute != decision.VfiRoute || prevDecision?.ActiveBadge != decision.ActiveBadge)
                    Debug.Log($"[ABPEnhance] sr={decision.SrRoute} vfi={decision.VfiRoute} rendered={rendered} badge={decision.ActiveBadge}");
                lastReportedEnhancement = rendered;
            }
            else if (lastReportedEnhancement != -1)
            {
                Debug.Log("[ABPEnhance] enhancement=off");
                lastReportedEnhancement = -1;
            }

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

        void PushNativeEnhanceConfig(
            OnDeviceSrShaderMode srMode,
            float srStrength,
            Anime4kTier animeTier,
            OnDeviceVfiMode vfiMode,
            float displayHz,
            bool force)
        {
            if (!plugin) return;
            if (displayHz >= 55f && (force || Mathf.Abs(displayHz - lastPushedDisplayHz) >= 0.25f))
            {
                lastPushedDisplayHz = displayHz;
                plugin.RefreshNativeDisplayTiming(displayHz);
            }
            string sig = $"{(int)srMode}|{srStrength:F2}|{(int)animeTier}|{(int)vfiMode}";
            if (!force && sig == lastNativeConfigSig) return;
            lastNativeConfigSig = sig;
            plugin.ApplyVideoEnhanceConfig(srMode, srStrength, animeTier, vfiMode);
        }

        void ApplyDisplayRefreshIfNeeded(VideoEnhanceDecision decision)
        {
            var resMgr = ResolutionManager.Instance;
            if (!resMgr) return;
            if (!IsPico && resMgr.IsThermalThrottled && resMgr.CurrentRefreshHz > 1f && resMgr.CurrentRefreshHz <= 75f
                && resMgr.TargetRefreshHz >= 89f && decision.RecommendedDisplayHz >= 70f && decision.RecommendedDisplayHz <= 75f)
            {
                return;
            }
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
                    int movie = feed.catalogMedia.MovieId;
                    if (desc != null && desc.AvmMovieId > 0 && desc.AvmMovieId != movie) return "";
                    int fid = VideoEnhanceRules.AvmSourceFile(desc?.AvmFileId ?? 0, feed.avmFileId, feed.catalogMedia.FileId);
                    return CatalogMedia.AvmPartUri(movie, fid);
                }
                if (!string.IsNullOrEmpty(feed.catalogMedia.Uri))
                    return feed.catalogMedia.Uri;
            }
            return desc?.PrimaryVideoUrl ?? "";
        }

        void DrivePcEnhanceLifecycle(VideoEnhanceDecision decision, string sourceUri, bool hasFrame, VideoEnhanceEvalInput input)
        {
            if (!decision.WantPcEnhanceSession || !hasFrame || !plugin || !manager || manager.IsSwitching || manager.IsLoadingVisual)
            {
                if (!decision.WantPcEnhanceSession && (pcStreamCommitted || pcSwitching || !string.IsNullOrEmpty(activePcSessionId)))
                {
                    Debug.Log($"[ABPEnhance] pc=fallback sr={decision.SrRoute} vfi={decision.VfiRoute}");
                    RevertPcEnhanceIfActive();
                }
                return;
            }
            if (Application.platform != RuntimePlatform.Android) return;

            string contentId = plugin.currentTrackedContentId;
            string key = $"{contentId}|{sourceUri}|{decision.PcSrMode}|{decision.PcVfiMode}|{decision.PcRequestTargetHeight}|{decision.PcRequestTargetFps:0.#}";
            if ((pcStreamCommitted || pcSwitching) && key == activePcKey) return;
            if (pcStreamCommitted)
            {
                RevertPcEnhanceIfActive();
                return;
            }
            if (!string.IsNullOrEmpty(plugin.SecondaryTrackId) && plugin.SecondaryTrackId != activePcPreparedTrack) return;

            // Start seamless background PC enhancement session while original 2D plays uninterrupted
            TeardownPcSession(deleteRemote: true);
            activePcKey = key;
            pcSource = new PcEnhanceSource(contentId, plugin.currentTrackedPlaySessionId, sourceUri, input);
            CatalogMedia.TryParseAvmUri(sourceUri, out _, out int requestFile);
            Debug.Log($"[ABPEnhance] pc=request src={input.SourceWidth}x{input.SourceHeight}@{input.SourceFps:0.##} " +
                      $"sr={decision.PcSrMode} vfi={decision.PcVfiMode} file={manager.CurrentFileId} " +
                      $"requestFile={requestFile}");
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

            string sid = resp?["session_id"]?.ToString() ?? "";
            string relUrl = resp?["stream_url"]?.ToString() ?? "";
            if (epoch != pcEpoch || !CurrentPcSource())
            {
                if (!string.IsNullOrEmpty(sid)) yield return spatial.DeleteEnhanceSession(sid);
                if (epoch == pcEpoch) TeardownPcSession(deleteRemote: true);
                yield break;
            }
            if (code != 200 || string.IsNullOrEmpty(sid) || string.IsNullOrEmpty(relUrl))
            {
                Debug.LogWarning($"[ABPEnhance] pc=request_failed code={code}");
                pcSwitching = false;
                pcUnstableUntil = Time.realtimeSinceStartupAsDouble + PcUnstableCooldownSec;
                Reevaluate(forceNative: true);
                yield break;
            }

            activePcSessionId = sid;
            string fullUrl = spatial.EnhanceStreamUrl(relUrl);
            var headers = net.Connections.MediaHeaders(net.avmOrigin, fullUrl, fullUrl);

            long targetPosMs = (long)Math.Round(leadSec * 1000d);
            if (!string.IsNullOrEmpty(plugin.SecondaryTrackId) ||
                !plugin.PrepareSecondaryTrack(fullUrl, plugin.currentTrackedContentId, plugin.currentTrackedPlaySessionId,
                    targetPosMs, 0, headers))
            {
                Debug.LogWarning("[ABPEnhance] pc=prepare_failed");
                pcUnstableUntil = Time.realtimeSinceStartupAsDouble + PcUnstableCooldownSec;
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

            if (epoch != pcEpoch) yield break;
            if (!CurrentPcSource() || plugin.SecondaryTrackId != activePcPreparedTrack || !plugin.SecondaryReady)
            {
                Debug.LogWarning("[ABPEnhance] pc=prepare_interrupted");
                pcUnstableUntil = Time.realtimeSinceStartupAsDouble + PcUnstableCooldownSec;
                TeardownPcSession(deleteRemote: true);
                Reevaluate(forceNative: true);
                yield break;
            }

            // Seamless 45ms frame-aligned commit via VideoOutput.switchIfAligned()
            if (!plugin.CommitTrackSwitch(0f))
            {
                Debug.LogWarning("[ABPEnhance] pc=commit_failed");
                pcUnstableUntil = Time.realtimeSinceStartupAsDouble + PcUnstableCooldownSec;
                TeardownPcSession(deleteRemote: true);
            }
        }

        bool CurrentPcSource() => plugin && manager && pcSource.Matches(plugin.currentTrackedContentId,
            plugin.currentTrackedPlaySessionId, ResolvePcEnhanceSourceUri(manager.CurrentPlayingFeed, manager.ActiveSourceDescriptor));

        void RevertPcEnhanceIfActive()
        {
            bool wasCommitted = pcStreamCommitted && CurrentPcSource() && plugin.CurrentTrackId == activePcPreparedTrack;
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
            // Let an in-flight create return its session ID for cleanup under the stale epoch.
            if (pcRoutine != null && !string.IsNullOrEmpty(activePcSessionId)) StopCoroutine(pcRoutine);
            pcRoutine = null;
            if (pcSwitching && plugin && !string.IsNullOrEmpty(activePcPreparedTrack) &&
                plugin.SecondaryTrackId == activePcPreparedTrack) plugin.CancelSecondaryTrack();
            string sid = activePcSessionId;
            activePcSessionId = "";
            activePcPreparedTrack = "";
            activePcKey = "";
            pcSource = default;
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
