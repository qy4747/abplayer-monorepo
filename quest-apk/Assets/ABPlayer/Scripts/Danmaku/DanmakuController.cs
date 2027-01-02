using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using ABPlayer.Models;
using UnityEngine;

namespace ABPlayer
{
    /// <summary>
    /// Owns Bilibili Protobuf danmaku loading (lazy 6-minute segment fetching + prefetch),
    /// budgeted rare-glyph pre-warming (&lt;= 3 chars/frame), dual-mode scheduling
    /// (default Dual-Wing live-chat bubbles or optional Z-floated Overlay scrolling/fixed danmaku
    /// with frustum width compensation for 2D/3D and curved pano projection),
    /// rendered via a single-mesh batched SDF renderer (zero Canvas, zero extra OVROverlay slots).
    /// </summary>
    public enum SceneDanmakuStyle
    {
        VenueDefault = 0,
        DualWing = 1,
        Overlay = 2
    }

    [DefaultExecutionOrder(100)] // Follow environment (85) and flat video (95) visibility this frame.
    public sealed class DanmakuController : MonoBehaviour
    {
        const string EnabledPrefsKey = "ABPlayer.Danmaku.Enabled";
        const string DisplayModePrefsKey = "ABPlayer.Danmaku.DisplayMode";
        const string VenueStylePrefsPrefix = "ABPlayer.Danmaku.VenueStyle.";
        const string LaneCountPrefsKey = "ABPlayer.Danmaku.LaneCount";
        const string OpacityTierPrefsKey = "ABPlayer.Danmaku.OpacityTier";
        const string SpeedTierPrefsKey = "ABPlayer.Danmaku.SpeedTier";
        const string FontSizeTierPrefsKey = "ABPlayer.Danmaku.FontSizeTier";
        const string BlockTopPrefsKey = "ABPlayer.Danmaku.BlockTop";
        const string BlockBottomPrefsKey = "ABPlayer.Danmaku.BlockBottom";
        const string BlockColorPrefsKey = "ABPlayer.Danmaku.BlockColor";
        const string SmartShieldWeightPrefsKey = "ABPlayer.Danmaku.SmartShieldWeight";

        public static readonly int[] LaneChoices = { 3, 5, 8 };
        public static readonly float[] OpacityValues = { 0.50f, 0.74f, 0.94f };
        public static readonly float[] SpeedValues = { 0.72f, 1.00f, 1.38f };
        // Three tiers stepping downward with previous default (~1.02) as the maximum tier ("大").
        public static readonly float[] FontSizeValues = { 0.54f, 0.74f, 1.02f };
        public static readonly int[] ShieldWeightValues = { 0, 3, 6 };

        const float PanoRadiusMeters = 2.15f;
        const float PanoWingSpanDeg = 22f;
        const float PanoMinElevDeg = -8f;
        const float Overlay2DPullMeters = 0.04f;
        const float Overlay3DPullMeters = 0.14f;
        const float PanoOverlayRadius2DMeters = 2.10f;
        const float PanoOverlayRadius3DMeters = 1.94f;
        const float PanoOverlayHalfAzimuthDeg = 36f;
        const int MaxPrewarmCharsPerFrame = 3;

        CatalogHomeView home;
        MyVulkanSurfacePlugin player;
        VideoPlayerManager manager;
        TopBarPanelView topBar;
        Action<string> feedbackSink;

        readonly DanmakuLayoutEngine layoutEngine = new();
        DanmakuMeshRenderer meshRenderer;
        static readonly int SceneChat = Shader.PropertyToID("_ABPSceneChat");
        public static DanmakuCrowdPulse ActiveCrowdPulse { get; private set; }
        string lastChatText;
        DanmakuReaction lastChatMood;

        bool enabledPref = true;
        DanmakuDisplayMode displayMode = DanmakuDisplayMode.DualWing;
        readonly Dictionary<string, SceneDanmakuStyle> venueStyleOverrides = new(StringComparer.Ordinal);
        int laneCountPref = 5;
        int opacityTier = 2;
        int speedTier = 1;
        int fontSizeTier = 1;
        bool blockTop;
        bool blockBottom;
        bool blockColor;
        int smartShieldWeight;

        Feed boundFeed;
        string currentBindingKey = "";
        int sessionGeneration;
        bool supportedFeed;
        bool testOverrideActive;
        bool danmakuClosed;
        long currentCid;
        long liveRoom;
        BilibiliLiveChat liveChat;
        double liveClock;
        int nextLiveMessageMs;
        readonly List<DanmakuItem> liveBatch = new(1);
        long currentAid;
        long pageSizeMs = 360000L;
        int knownSegmentCount;
        string statusMessage = "等待播放视频";

        const float SegmentRetryCooldownSec = 15f;

        readonly HashSet<int> loadedSegments = new();
        readonly HashSet<int> inFlightSegments = new();
        readonly Dictionary<int, float> failedSegmentsRetryAt = new();
        readonly List<Coroutine> activeRoutines = new();
        readonly Queue<char> prewarmQueue = new();
        readonly HashSet<char> prewarmSeen = new();
        Func<string, float, float> cachedMeasureWidth;

        // Spatial placement state (dual-wing flanks & Z-floated overlay mode)
        float lastBandWidthMeters = 0.52f;
        float lastLaneHeightMeters = 0.068f;
        float lastInnerEdgeOffsetMeters = 0.62f;
        float lastWingBottomOffsetMeters = -0.22f;
        float lastOverlayLanePitchMeters = 0.068f;
        float lastOverlayTopYOffsetMeters = 0.32f;
        float lastOverlayPullMeters;
        float smoothedOverlayPullMeters;
        bool overlayPullInitialized;
        bool lastCurvedMode;
        float lastOverlayCylinderRadiusMeters;
        float lastWingExtraCantDeg;
        float lastPanoRadiusMeters = PanoRadiusMeters;
        float lastPanoHalfAzimuthDeg = PanoOverlayHalfAzimuthDeg;
        float lastPanoMinElevDeg = PanoMinElevDeg;
        float lastPanoMaxElevDeg = 14f;
        float panoBandYaw;
        float panoBandDownPitch;
        bool panoAnchorInitialized;
        float lastWingEdgeClearanceMeters;

        // Media3's progress UI runs every 150 ms and can be suspended during a
        // scrub. Use the image actually accepted by Unity for cue scheduling.
        // Keep animation on the headset clock between consecutive images.
        struct FrameClock
        {
            bool sampled;
            long previous;
            double changedAt;
            int advances;

            internal long Sample(long imageMs, long uiMs, double now, bool requested, bool reported, out bool moving)
            {
                if (!requested) advances = 0;
                if (!sampled || imageMs != previous)
                {
                    long step = imageMs - previous;
                    bool advancing = requested && sampled && previous >= 0 && step > 0 && step <= 300 &&
                        now - changedAt <= .35;
                    advances = advancing ? Math.Min(2, advances + 1) : 0;
                    changedAt = now;
                    previous = imageMs;
                    sampled = true;
                }
                double age = now - changedAt;
                // A single seek, a paused redraw or a stale state notification
                // must not start movement. Explicit pause always wins.
                moving = requested && (reported || (advances >= 2 && age <= .16));
                // A seek while paused may replace the progress clock before
                // the next exported texture. Never pin cues to that old segment.
                bool pausedFrame = !moving && Math.Abs(imageMs - uiMs) <= 1200;
                return imageMs >= 0 && (age <= .35 || pausedFrame) ? imageMs : Math.Max(0L, uiMs);
            }
        }
        FrameClock frameClock;
#if UNITY_EDITOR
        public static void CheckDanmakuClock()
        {
            foreach (DanmakuDisplayMode mode in new[] { DanmakuDisplayMode.DualWing, DanmakuDisplayMode.Overlay })
            {
                var clock = new FrameClock();
                var layout = new DanmakuLayoutEngine { DisplayMode = mode };
                layout.AddItems(new[] {
                    new DanmakuItem { Id = 1, ProgressMs = 1000, Content = "first" },
                    new DanmakuItem { Id = 2, ProgressMs = 1600, Content = "second" },
                    new DanmakuItem { Id = 3, ProgressMs = 9100, Content = "seek" }
                });
                // Simulate 25 fps images, a stale UI position and a lost
                // playing notification over 90 headset frames.
                for (int i = 0; i < 90; i++)
                {
                    long image = 1000 + (i * 25 / 90) * 40;
                    long pts = clock.Sample(image, 0, i / 90d, true, false, out bool moving);
                    if (pts != image || (i >= 8 && !moving)) throw new InvalidOperationException("Danmaku clock stalled");
                    layout.Step(pts, 1f / 90f, moving, 1f);
                }
                if (layout.ActiveCount != 2 || layout.ActiveItems[0].AgeSec < .85f ||
                    (mode == DanmakuDisplayMode.Overlay && layout.ActiveItems[0].X >= .95f))
                    throw new InvalidOperationException("Danmaku movement did not follow video " + mode);
                layout.ClearActive();
                layout.Step(1960, 1f / 90f, false, 1f);
                if (layout.ActiveCount != 2) throw new InvalidOperationException("Re-enable lost active cues " + mode);
                clock.Sample(1960, 0, 1.2, true, false, out bool stalled);
                clock.Sample(2000, 0, 1.24, false, true, out bool paused);
                long target = clock.Sample(9300, 0, 1.25, true, false, out bool jumped);
                layout.Step(target, 1f / 90f, jumped, 1f);
                // At 9.3 s the 1.6 s cue is still leaving the 8.2 s scroll
                // band, but has already expired from the shorter wing window.
                bool overlay = mode == DanmakuDisplayMode.Overlay;
                if (stalled || paused || jumped || layout.ActiveCount != (overlay ? 2 : 1) ||
                    (overlay && layout.ActiveItems[0].Id != 2) || layout.ActiveItems[layout.ActiveCount - 1].Id != 3 ||
                    clock.Sample(9300, 15750, 1.65, false, false, out _) != 15750 ||
                    clock.Sample(-1, 9750, 1.7, true, true, out _) != 9750)
                    throw new InvalidOperationException("Danmaku pause, seek or fallback failed " + mode);
            }
            // Verify per-venue style overrides resolve cleanly without mutating global preference.
            ResolvePresentation(DanmakuDisplayMode.Overlay, true, false, SceneDanmakuStyle.VenueDefault, out var m0, out bool c0, out bool a0);
            ResolvePresentation(DanmakuDisplayMode.Overlay, true, false, SceneDanmakuStyle.DualWing, out var m1, out bool c1, out bool a1);
            ResolvePresentation(DanmakuDisplayMode.DualWing, false, true, SceneDanmakuStyle.Overlay, out var m2, out bool c2, out bool a2);
            ResolvePresentation(DanmakuDisplayMode.Overlay, false, false, SceneDanmakuStyle.DualWing, out var m3, out bool c3, out bool a3);
            if (m0 != DanmakuDisplayMode.DualWing || !c0 || a0 ||
                m1 != DanmakuDisplayMode.DualWing || c1 || a1 ||
                m2 != DanmakuDisplayMode.Overlay || c2 || a2 ||
                m3 != DanmakuDisplayMode.Overlay || c3 || a3)
                throw new InvalidOperationException("Venue danmaku presentation resolution failed");
            Debug.Log("[ABPlayer] Danmaku clock, re-enable and venue style checks passed");
        }
#if ABPLAYER_PICO
        public static void CheckPicoDanmakuClock() => CheckDanmakuClock();
#endif
#endif
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
        double traceAt, maxWorkMs;
        int ticks, movingTicks, recoveredTicks, advancedTicks, visibleTicks;
        ActiveDanmaku watched;
        float watchedAge;
        void TraceHidden(string reason, double now)
        {
            if (now < traceAt) return;
            Trace($"mode={displayMode} hidden={reason} loaded={LoadedCount} active={ActiveCount} pending={inFlightSegments.Count}");
            watched = null;
            ticks = movingTicks = recoveredTicks = advancedTicks = visibleTicks = 0;
            maxWorkMs = 0;
            traceAt = now + 2;
        }

        void TraceStep(long pts, bool moving, double start)
        {
            double now = Time.realtimeSinceStartupAsDouble;
            maxWorkMs = Math.Max(maxWorkMs, (now - start) * 1000);
            ticks++;
            if (moving) movingTicks++;
            if (moving && !player.IsPlaying.Value) recoveredTicks++;
            if (watched != null && watched.AgeSec > watchedAge) advancedTicks++;
            watched = ActiveCount > 0 ? layoutEngine.ActiveItems[0] : null;
            watchedAge = watched?.AgeSec ?? 0;
            if (IsShowingDanmaku) visibleTicks++;
            if (now < traceAt) return;
            Trace($"mode={displayMode} pos={player.PositionMs} frame={player.BoundVideoPtsMs} pts={pts} want={player.PlaybackRequestedByUser} playing={player.IsPlaying.Value} loading={player.IsLoading} resume={player.resumeTransitionActive} loaded={LoadedCount} active={ActiveCount} pending={inFlightSegments.Count} ticks={ticks} moving={movingTicks} recovered={recoveredTicks} advanced={advancedTicks} visible={visibleTicks} maxMs={maxWorkMs:F2}");
            ticks = movingTicks = recoveredTicks = advancedTicks = visibleTicks = 0;
            maxWorkMs = 0;
            traceAt = now + 2;
        }
        static void Trace(string line) => Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, null,
            "[ABPlayerDanmaku] {0}", line);
#endif

        public event Action Changed;

        public bool Enabled => enabledPref;
        public DanmakuDisplayMode DisplayMode => displayMode;
        public bool IsOverlayMode => displayMode == DanmakuDisplayMode.Overlay;
        bool IsPanoActive => player && player.IsPanoMode.Value;
        public bool HasAudienceVenueStyle => !IsPanoActive && FixedVenueAdapter.Audience != null;
        public bool HasComicVenueStyle => !IsPanoActive && FixedVenueAdapter.IsInkSeat;
        public bool HasVenueSpecialStyle => HasAudienceVenueStyle || HasComicVenueStyle;
        public string ActiveSpecialVenueId => HasVenueSpecialStyle ? FixedVenueAdapter.ActiveVenueId : "";
        public SceneDanmakuStyle ActiveSceneStyle =>
            HasVenueSpecialStyle
                ? GetVenueStyle(FixedVenueAdapter.ActiveVenueId)
                : (displayMode == DanmakuDisplayMode.Overlay ? SceneDanmakuStyle.Overlay : SceneDanmakuStyle.DualWing);
        public bool IsEffectiveAudienceMode
        {
            get { ResolveEffectivePresentation(out _, out _, out bool useAudience); return useAudience; }
        }
        public bool IsEffectiveComicMode
        {
            get { ResolveEffectivePresentation(out _, out bool useComic, out _); return useComic; }
        }
        public bool IsEffectiveOverlayMode
        {
            get { ResolveEffectivePresentation(out var mode, out bool useComic, out bool useAudience); return !useComic && !useAudience && mode == DanmakuDisplayMode.Overlay; }
        }
        public bool IsStereoVideoActive => (manager && manager.DisplaysStereo) || (player && player.OnDevice3DActive);
        public int LaneCount => laneCountPref;
        public int OpacityTier => opacityTier;
        public int SpeedTier => speedTier;
        public int FontSizeTier => fontSizeTier;
        public bool BlockTop => blockTop;
        public bool BlockBottom => blockBottom;
        public bool BlockColor => blockColor;
        public int SmartShieldWeight => smartShieldWeight;

        public bool IsSupportedFeed => supportedFeed || testOverrideActive;
        public bool IsLoading => inFlightSegments.Count > 0;
        public bool IsClosed => danmakuClosed;
        public int LoadedCount => layoutEngine.LoadedCount;
        public int ActiveCount => layoutEngine.ActiveCount;
        public string StatusMessage => statusMessage;
        public DanmakuLayoutEngine LayoutEngine => layoutEngine;
        public DanmakuMeshRenderer MeshRenderer => meshRenderer;
        public float LastWingEdgeClearanceMeters => lastWingEdgeClearanceMeters;
        public float LastFlatBandBottomOffsetAboveScreen => lastWingEdgeClearanceMeters;
        public float LastOverlayPullMeters => lastOverlayPullMeters;
        public float LastOverlayBandWidthMeters => lastBandWidthMeters;
        public bool IsShowingDanmaku => meshRenderer != null && meshRenderer.Visible && layoutEngine.ActiveCount > 0;

        internal void Initialize(CatalogHomeView catalog, MyVulkanSurfacePlugin videoPlayer,
            VideoPlayerManager playerManager, TopBarPanelView owner, Action<string> onFeedback = null)
        {
            home = catalog;
            player = videoPlayer;
            manager = playerManager;
            topBar = owner;
            feedbackSink = onFeedback;

            LoadPreferences();
            ApplyPreferencesToEngine();

            var pano = PlayerApp.GetPanoModeController();
            Transform commonRoot = pano && pano.flatModeParentUI ? pano.flatModeParentUI.transform.parent : null;
            meshRenderer = new DanmakuMeshRenderer(commonRoot);
            cachedMeasureWidth = MeasureNormalizedWidthForStep;
            FixedVenueAdapter.SeatChanged -= HandleSeatChanged;
            FixedVenueAdapter.SeatChanged += HandleSeatChanged;
        }

        void HandleSeatChanged()
        {
            overlayPullInitialized = false;
            lastOverlayPullMeters = 0f;
            ApplyPreferencesToEngine();
            meshRenderer?.ClearMesh();
            RefreshStatusSummary();
            Changed?.Invoke();
        }

        float MeasureNormalizedWidthForStep(string txt, float fsMult)
        {
            if (meshRenderer == null) return 0.08f;
            float effectiveMult = layoutEngine.SpeechPanels
                ? fsMult * FixedVenueAdapter.ActiveTuning.comic.fontScale
                : fsMult;
            return meshRenderer.MeasureNormalizedWidth(txt, effectiveMult, lastLaneHeightMeters, lastBandWidthMeters);
        }

        static bool CanPersist()
        {
            var net = PlayerApp.GetNetworkManager();
            return net == null || net.Connections == null || !net.Connections.IsPreview;
        }

        void LoadPreferences()
        {
            if (!CanPersist()) return;
            enabledPref = PlayerPrefs.GetInt(EnabledPrefsKey, 1) != 0;
            int savedMode = PlayerPrefs.GetInt(DisplayModePrefsKey, (int)DanmakuDisplayMode.DualWing);
            displayMode = savedMode == (int)DanmakuDisplayMode.Overlay
                ? DanmakuDisplayMode.Overlay
                : DanmakuDisplayMode.DualWing;
            int savedLanes = PlayerPrefs.GetInt(LaneCountPrefsKey, 5);
            laneCountPref = savedLanes is 3 or 5 or 8 ? savedLanes : 5;
            opacityTier = Mathf.Clamp(PlayerPrefs.GetInt(OpacityTierPrefsKey, 2), 0, OpacityValues.Length - 1);
            speedTier = Mathf.Clamp(PlayerPrefs.GetInt(SpeedTierPrefsKey, 1), 0, SpeedValues.Length - 1);
            fontSizeTier = Mathf.Clamp(PlayerPrefs.GetInt(FontSizeTierPrefsKey, 1), 0, FontSizeValues.Length - 1);
            blockTop = PlayerPrefs.GetInt(BlockTopPrefsKey, 0) != 0;
            blockBottom = PlayerPrefs.GetInt(BlockBottomPrefsKey, 0) != 0;
            blockColor = PlayerPrefs.GetInt(BlockColorPrefsKey, 0) != 0;
            smartShieldWeight = Mathf.Clamp(PlayerPrefs.GetInt(SmartShieldWeightPrefsKey, 0), 0, 10);
        }

        void SavePreferences()
        {
            if (!CanPersist()) return;
            PlayerPrefs.SetInt(EnabledPrefsKey, enabledPref ? 1 : 0);
            PlayerPrefs.SetInt(DisplayModePrefsKey, (int)displayMode);
            PlayerPrefs.SetInt(LaneCountPrefsKey, laneCountPref);
            PlayerPrefs.SetInt(OpacityTierPrefsKey, opacityTier);
            PlayerPrefs.SetInt(SpeedTierPrefsKey, speedTier);
            PlayerPrefs.SetInt(FontSizeTierPrefsKey, fontSizeTier);
            PlayerPrefs.SetInt(BlockTopPrefsKey, blockTop ? 1 : 0);
            PlayerPrefs.SetInt(BlockBottomPrefsKey, blockBottom ? 1 : 0);
            PlayerPrefs.SetInt(BlockColorPrefsKey, blockColor ? 1 : 0);
            PlayerPrefs.SetInt(SmartShieldWeightPrefsKey, smartShieldWeight);
            PlayerPrefs.Save();
        }

        internal SceneDanmakuStyle GetVenueStyle(string venueId)
        {
            if (string.IsNullOrEmpty(venueId)) return SceneDanmakuStyle.VenueDefault;
            if (venueStyleOverrides.TryGetValue(venueId, out var cached)) return cached;
            int raw = CanPersist()
                ? PlayerPrefs.GetInt(VenueStylePrefsPrefix + venueId, (int)SceneDanmakuStyle.VenueDefault)
                : (int)SceneDanmakuStyle.VenueDefault;
            var resolved = raw is >= (int)SceneDanmakuStyle.VenueDefault and <= (int)SceneDanmakuStyle.Overlay
                ? (SceneDanmakuStyle)raw
                : SceneDanmakuStyle.VenueDefault;
            venueStyleOverrides[venueId] = resolved;
            return resolved;
        }

        internal static void ResolvePresentation(
            DanmakuDisplayMode globalMode,
            bool hasComicVenue,
            bool hasAudienceVenue,
            SceneDanmakuStyle venueChoice,
            out DanmakuDisplayMode effectiveMode,
            out bool useComic,
            out bool useAudience)
        {
            if (hasComicVenue || hasAudienceVenue)
            {
                if (venueChoice == SceneDanmakuStyle.VenueDefault)
                {
                    effectiveMode = DanmakuDisplayMode.DualWing;
                    useComic = hasComicVenue;
                    useAudience = hasAudienceVenue;
                    return;
                }
                effectiveMode = venueChoice == SceneDanmakuStyle.Overlay
                    ? DanmakuDisplayMode.Overlay
                    : DanmakuDisplayMode.DualWing;
                useComic = false;
                useAudience = false;
                return;
            }
            effectiveMode = globalMode;
            useComic = false;
            useAudience = false;
        }

        void ResolveEffectivePresentation(out DanmakuDisplayMode effectiveMode, out bool useComic, out bool useAudience)
        {
            bool hasComic = HasComicVenueStyle;
            bool hasAudience = HasAudienceVenueStyle;
            var venueChoice = hasComic || hasAudience
                ? GetVenueStyle(FixedVenueAdapter.ActiveVenueId)
                : SceneDanmakuStyle.VenueDefault;
            ResolvePresentation(displayMode, hasComic, hasAudience, venueChoice, out effectiveMode, out useComic, out useAudience);
        }

        void ApplyPreferencesToEngine()
        {
            ResolveEffectivePresentation(out var effectiveMode, out bool useComic, out bool useAudience);
            layoutEngine.SetPresentation(effectiveMode, useComic, useAudience);
            if (layoutEngine.DisplayMode == DanmakuDisplayMode.DualWing && !useComic)
                layoutEngine.LaneCount = laneCountPref;
            layoutEngine.Opacity = OpacityValues[opacityTier];
            layoutEngine.SpeedMultiplier = SpeedValues[speedTier];
            layoutEngine.FontSizeScale = FontSizeValues[fontSizeTier];
            layoutEngine.AllowTop = !blockTop;
            layoutEngine.AllowBottom = !blockBottom;
            layoutEngine.AllowColor = !blockColor;
            layoutEngine.MinWeight = smartShieldWeight;
        }

        public void SetSceneStyle(SceneDanmakuStyle style)
        {
            string venueId = ActiveSpecialVenueId;
            if (string.IsNullOrEmpty(venueId))
            {
                if (style == SceneDanmakuStyle.Overlay) SetDisplayMode(DanmakuDisplayMode.Overlay);
                else if (style == SceneDanmakuStyle.DualWing) SetDisplayMode(DanmakuDisplayMode.DualWing);
                return;
            }
            if (GetVenueStyle(venueId) == style) return;
            venueStyleOverrides[venueId] = style;
            if (CanPersist())
            {
                PlayerPrefs.SetInt(VenueStylePrefsPrefix + venueId, (int)style);
                PlayerPrefs.Save();
            }
            overlayPullInitialized = false;
            lastOverlayPullMeters = 0f;
            ApplyPreferencesToEngine();
            meshRenderer?.ClearMesh();
            RefreshStatusSummary();
            Changed?.Invoke();
        }

        public void SetDisplayMode(DanmakuDisplayMode mode)
        {
            if (displayMode == mode) return;
            displayMode = mode;
            overlayPullInitialized = false;
            lastOverlayPullMeters = 0f;
            ApplyPreferencesToEngine();
            SavePreferences();
            meshRenderer?.ClearMesh();
            RefreshStatusSummary();
            Changed?.Invoke();
        }

        public void SetEnabled(bool value)
        {
            if (enabledPref == value) return;
            enabledPref = value;
            SavePreferences();
            if (!enabledPref)
            {
                ActiveCrowdPulse = default;
                if (liveRoom > 0)
                {
                    CancelActiveRoutines();
                    layoutEngine.Clear();
                }
                prewarmQueue.Clear();
                prewarmSeen.Clear();
                layoutEngine.ClearActive();
                meshRenderer?.ClearMesh();
                if (supportedFeed && !danmakuClosed)
                    statusMessage = "弹幕已关闭";
            }
            else if (supportedFeed && !danmakuClosed)
            {
                failedSegmentsRetryAt.Clear();
                RefreshStatusSummary();
                if (loadedSegments.Count == 0 && inFlightSegments.Count == 0)
                    BeginFetchForCurrentFeed();
            }
            Changed?.Invoke();
        }

        public void SetLaneCount(int lanes)
        {
            int normalized = lanes <= 3 ? 3 : (lanes >= 8 ? 8 : 5);
            if (laneCountPref == normalized) return;
            laneCountPref = normalized;
            ApplyPreferencesToEngine();
            SavePreferences();
            RefreshStatusSummary();
            Changed?.Invoke();
        }

        public void SetOpacityTier(int tier)
        {
            tier = Mathf.Clamp(tier, 0, OpacityValues.Length - 1);
            if (opacityTier == tier) return;
            opacityTier = tier;
            ApplyPreferencesToEngine();
            SavePreferences();
            Changed?.Invoke();
        }

        public void SetSpeedTier(int tier)
        {
            tier = Mathf.Clamp(tier, 0, SpeedValues.Length - 1);
            if (speedTier == tier) return;
            speedTier = tier;
            ApplyPreferencesToEngine();
            SavePreferences();
            Changed?.Invoke();
        }

        public void SetFontSizeTier(int tier)
        {
            tier = Mathf.Clamp(tier, 0, FontSizeValues.Length - 1);
            if (fontSizeTier == tier) return;
            fontSizeTier = tier;
            ApplyPreferencesToEngine();
            SavePreferences();
            Changed?.Invoke();
        }

        public void SetBlockTop(bool value)
        {
            if (blockTop == value) return;
            blockTop = value;
            ApplyPreferencesToEngine();
            SavePreferences();
            Changed?.Invoke();
        }

        public void SetBlockBottom(bool value)
        {
            if (blockBottom == value) return;
            blockBottom = value;
            ApplyPreferencesToEngine();
            SavePreferences();
            Changed?.Invoke();
        }

        public void SetBlockColor(bool value)
        {
            if (blockColor == value) return;
            blockColor = value;
            ApplyPreferencesToEngine();
            SavePreferences();
            Changed?.Invoke();
        }

        public void SetSmartShieldWeight(int weight)
        {
            weight = Mathf.Clamp(weight, 0, 10);
            if (smartShieldWeight == weight) return;
            smartShieldWeight = weight;
            ApplyPreferencesToEngine();
            SavePreferences();
            Changed?.Invoke();
        }

        public void ResetPanoAnchor()
        {
            panoAnchorInitialized = false;
        }

        static bool IsBilibiliFeed(Feed feed)
        {
            if (feed == null || feed.isExternalLaunch || feed.avmMovieId > 0)
                return false;
            if (string.Equals(feed.catalogMedia?.Source, "bilibili", StringComparison.OrdinalIgnoreCase))
                return true;
            if (string.Equals(feed.sourceDescriptor?.Source, "bilibili", StringComparison.OrdinalIgnoreCase))
                return true;
            return false;
        }

        string ComputeBindingKey(Feed feed, out string bvid, out long cid, out long aid)
        {
            bvid = "";
            cid = 0L;
            aid = 0L;
            if (feed == null) return "";
            int gen = manager ? manager.PlaybackSessionGeneration : 0;
            string contentKey = feed.sourceDescriptor?.ContentKey ?? "";
            bvid = feed.sourceDescriptor?.Bvid ?? "";
            cid = (feed.sourceDescriptor != null && feed.sourceDescriptor.Cid > 0L)
                ? feed.sourceDescriptor.Cid
                : (manager ? manager.CurrentPartCid : feed.bilibiliCid);
            aid = (feed.sourceDescriptor != null && feed.sourceDescriptor.Aid > 0L)
                ? feed.sourceDescriptor.Aid
                : feed.bilibiliAid;
            return $"{gen}|{contentKey}|{bvid}|{cid}|{aid}|{(feed.isExternalLaunch ? 1 : 0)}";
        }

        public void BindFeed(Feed feed)
        {
            string nextKey = ComputeBindingKey(feed, out _, out long cid, out long aid);
            if (feed == null && string.IsNullOrEmpty(currentBindingKey) && !testOverrideActive)
                return;
            if (feed != null && string.Equals(nextKey, currentBindingKey, StringComparison.Ordinal))
                return;

            CancelActiveRoutines();
            sessionGeneration++;
            boundFeed = feed;
            frameClock = default;
            currentBindingKey = nextKey;
            testOverrideActive = false;
            danmakuClosed = false;
            currentCid = cid;
            liveRoom = feed?.sourceDescriptor?.BilibiliLiveRoomId ?? 0;
            liveClock = nextLiveMessageMs = 0;
            currentAid = aid;
            ActiveCrowdPulse = default;
            pageSizeMs = 360000L;
            knownSegmentCount = 0;
            loadedSegments.Clear();
            inFlightSegments.Clear();
            failedSegmentsRetryAt.Clear();
            prewarmQueue.Clear();
            prewarmSeen.Clear();
            layoutEngine.Clear();
            meshRenderer?.ClearMesh();
            ResetPanoAnchor();

            if (feed == null)
            {
                supportedFeed = false;
                statusMessage = "等待播放视频";
                Changed?.Invoke();
                return;
            }

            if (!IsBilibiliFeed(feed))
            {
                supportedFeed = false;
                statusMessage = "当前片源不支持弹幕（仅支持 B站视频）";
                Changed?.Invoke();
                return;
            }

            if (cid <= 0L && liveRoom <= 0L)
            {
                supportedFeed = false;
                statusMessage = "正在解析 B站视频信息…";
                Changed?.Invoke();
                return;
            }

            supportedFeed = true;
            if (!enabledPref)
            {
                statusMessage = "弹幕已关闭";
                Changed?.Invoke();
                return;
            }

            BeginFetchForCurrentFeed();
        }

        /// <summary>
        /// Loads synthetic danmaku items directly for PlayMode integration &amp; spatial placement tests.
        /// </summary>
        public void LoadTestItems(IReadOnlyList<DanmakuItem> items, string statusLabel = "已加载测试弹幕")
        {
            CancelActiveRoutines();
            sessionGeneration++;
            testOverrideActive = true;
            supportedFeed = true;
            danmakuClosed = false;
            loadedSegments.Clear();
            inFlightSegments.Clear();
            failedSegmentsRetryAt.Clear();
            prewarmQueue.Clear();
            prewarmSeen.Clear();
            layoutEngine.Clear();
            meshRenderer?.ClearMesh();

            if (items != null && items.Count > 0)
            {
                layoutEngine.AddItems(items);
                meshRenderer?.EnsureFontsLoaded();
                var sb = new System.Text.StringBuilder();
                for (int i = 0; i < items.Count; i++)
                {
                    if (!string.IsNullOrEmpty(items[i]?.Content))
                        sb.Append(items[i].Content);
                }
                meshRenderer?.PrewarmStringImmediate(sb.ToString());
            }
            statusMessage = string.IsNullOrEmpty(statusLabel)
                ? $"已加载 {layoutEngine.LoadedCount} 条测试弹幕"
                : statusLabel;
            Changed?.Invoke();
        }

        void BeginFetchForCurrentFeed()
        {
            if (!supportedFeed || (currentCid <= 0L && liveRoom <= 0L)) return;
            var bilibili = PlayerApp.GetNetworkManager()?.Catalog?.Bilibili;
            if (bilibili == null)
            {
                statusMessage = "B站客户端未初始化";
                Changed?.Invoke();
                return;
            }

            statusMessage = "正在加载弹幕…";
            Changed?.Invoke();

            int gen = sessionGeneration;
            if (liveRoom > 0)
            {
                StartTrackedCoroutine(ReceiveLiveChat(bilibili, liveRoom, gen));
                return;
            }
            StartTrackedCoroutine(FetchViewMetaRoutine(bilibili, currentCid, currentAid, gen));
            long ptsMs = player ? Math.Max(0L, player.PositionMs) : 0L;
            EnsureSegmentsForPts(ptsMs);
        }

        IEnumerator ReceiveLiveChat(BilibiliClient client, long room, int gen)
        {
            int failures = 0;
            void Status(string message) { statusMessage = message; Changed?.Invoke(); }
            while (gen == sessionGeneration && enabledPref && failures < 3)
            {
                Status(failures == 0 ? "正在连接直播弹幕…" : "正在重新连接直播弹幕…");
                Uri endpoint = null;
                string auth = null;
                int account = client.AuthVersion;
                yield return client.OpenLiveChat(room, (url, json) => { endpoint = url; auth = json; });
                if (gen != sessionGeneration || !enabledPref) yield break;
                if (endpoint == null || account != client.AuthVersion) break;
                liveChat = new BilibiliLiveChat(endpoint, auth);
                auth = null;
                bool connected = false;
                float start = Time.unscaledTime;
                while (!liveChat.Finished && client.AuthVersion == account)
                {
                    if (!connected && liveChat.Joined) { connected = true; Status("直播弹幕已连接"); }
                    yield return null;
                }
                liveChat.Dispose();
                liveChat = null;
                failures = connected && Time.unscaledTime - start > 30f ? 1 : failures + 1;
                if (failures < 3) yield return new WaitForSecondsRealtime(2f * failures);
            }
            if (gen == sessionGeneration && enabledPref) Status("直播弹幕暂不可用，可稍后重新开启");
        }

        long TickLiveChat(bool playing)
        {
            if (playing) liveClock += Time.unscaledDeltaTime * 1000d;
            int now = (int)liveClock;
            if (liveChat == null || !playing || now < nextLiveMessageMs || !liveChat.TryTake(out var item)) return now;
            item.ProgressMs = now;
            nextLiveMessageMs = now + 170;
            layoutEngine.AppendLive(item);
            liveBatch.Clear();
            liveBatch.Add(item);
            if (prewarmQueue.Count < 128) EnqueuePrewarmCharacters(liveBatch);
            return now;
        }

        void StartTrackedCoroutine(IEnumerator routine)
        {
            var c = StartCoroutine(routine);
            if (c != null) activeRoutines.Add(c);
        }

        void CancelActiveRoutines()
        {
            liveChat?.Dispose();
            liveChat = null;
            for (int i = 0; i < activeRoutines.Count; i++)
            {
                if (activeRoutines[i] != null)
                    StopCoroutine(activeRoutines[i]);
            }
            activeRoutines.Clear();
            inFlightSegments.Clear();
        }

        IEnumerator FetchViewMetaRoutine(BilibiliClient bilibili, long cid, long aid, int gen)
        {
            string origin = bilibili.ResolveApiOrigin();
            if (string.IsNullOrEmpty(origin)) yield break;
            string url = $"{origin}/x/v2/dm/web/view?type=1&oid={cid.ToString(CultureInfo.InvariantCulture)}";
            if (aid > 0L) url += $"&pid={aid.ToString(CultureInfo.InvariantCulture)}";

            byte[] payload = null;
            long statusCode = 0;
            yield return bilibili.SendBinaryGet(url, (bytes, code, _) =>
            {
                payload = bytes;
                statusCode = code;
            }, timeoutSec: 8);

            if (gen != sessionGeneration) yield break;
            if (statusCode < 200 || statusCode >= 300 || payload == null || payload.Length == 0)
                yield break;

            var meta = BilibiliDanmakuProtobuf.DecodeViewReply(payload);
            if (meta.PageSizeMs >= 60000L)
                pageSizeMs = meta.PageSizeMs;
            if (meta.SegmentCount > 0)
                knownSegmentCount = meta.SegmentCount;
            if (meta.Closed)
            {
                danmakuClosed = true;
                prewarmQueue.Clear();
                prewarmSeen.Clear();
                layoutEngine.ClearActive();
                meshRenderer?.ClearMesh();
                statusMessage = "UP主已关闭弹幕";
                Changed?.Invoke();
            }
        }

        void EnsureSegmentsForPts(long ptsMs)
        {
            if (!supportedFeed || testOverrideActive || danmakuClosed || !enabledPref || currentCid <= 0L)
                return;
            var bilibili = PlayerApp.GetNetworkManager()?.Catalog?.Bilibili;
            if (bilibili == null) return;

            long segDurMs = Math.Max(60000L, pageSizeMs);
            int curSeg = (int)(Math.Max(0L, ptsMs) / segDurMs) + 1;
            TryStartSegmentFetch(bilibili, curSeg);

            int nextSeg = curSeg + 1;
            if (knownSegmentCount <= 0 || nextSeg <= knownSegmentCount)
            {
                long segEndMs = curSeg * segDurMs;
                long durMs = player && player.currentTrackedDurationMs > 0
                    ? player.currentTrackedDurationMs
                    : (long)((boundFeed?.GetEffectiveDurationSeconds() ?? 0f) * 1000f);
                if (durMs <= 0L || segEndMs < durMs)
                    TryStartSegmentFetch(bilibili, nextSeg);
            }
        }

        void TryStartSegmentFetch(BilibiliClient bilibili, int segIndex)
        {
            if (segIndex < 1) return;
            if (knownSegmentCount > 0 && segIndex > knownSegmentCount) return;
            if (loadedSegments.Contains(segIndex) || inFlightSegments.Contains(segIndex))
                return;
            if (failedSegmentsRetryAt.TryGetValue(segIndex, out float retryAt) && Time.unscaledTime < retryAt)
                return;

            inFlightSegments.Add(segIndex);
            StartTrackedCoroutine(FetchSegmentRoutine(bilibili, currentCid, currentAid, segIndex, sessionGeneration));
        }

        IEnumerator FetchSegmentRoutine(BilibiliClient bilibili, long cid, long aid, int segIndex, int gen)
        {
            var query = new Dictionary<string, string>
            {
                ["type"] = "1",
                ["oid"] = cid.ToString(CultureInfo.InvariantCulture),
                ["segment_index"] = segIndex.ToString(CultureInfo.InvariantCulture)
            };
            if (aid > 0L)
                query["pid"] = aid.ToString(CultureInfo.InvariantCulture);

            byte[] payload = null;
            long statusCode = 0;
            yield return bilibili.GetWbiBinary(
                "/x/v2/dm/wbi/web/seg.so",
                "/x/v2/dm/web/seg.so",
                query,
                (bytes, code, _) =>
                {
                    payload = bytes;
                    statusCode = code;
                },
                timeoutSec: 10);

            if (gen != sessionGeneration) yield break;
            inFlightSegments.Remove(segIndex);

            if (statusCode >= 200 && statusCode < 300 && payload != null)
            {
                failedSegmentsRetryAt.Remove(segIndex);
                loadedSegments.Add(segIndex);
                if (payload.Length > 0)
                {
                    var decoded = BilibiliDanmakuProtobuf.DecodeSegReply(payload);
                    if (decoded.Count > 0)
                    {
                        layoutEngine.AddItems(decoded);
                        EnqueuePrewarmCharacters(decoded);
                    }
                }
                RefreshStatusSummary();
                Changed?.Invoke();
            }
            else
            {
                failedSegmentsRetryAt[segIndex] = Time.unscaledTime + SegmentRetryCooldownSec;
                if (loadedSegments.Count == 0 && inFlightSegments.Count == 0)
                {
                    statusMessage = statusCode == 412
                        ? "弹幕请求受限，稍后自动重试"
                        : "当前视频暂无可用弹幕";
                    Changed?.Invoke();
                }
            }
        }

        void EnqueuePrewarmCharacters(List<DanmakuItem> items)
        {
            if (meshRenderer == null || items == null) return;
            meshRenderer.EnsureFontsLoaded();
            for (int i = 0; i < items.Count; i++)
            {
                string content = items[i]?.Content;
                if (string.IsNullOrEmpty(content)) continue;
                for (int c = 0; c < content.Length; c++)
                {
                    char ch = content[c];
                    if (char.IsWhiteSpace(ch) || char.IsControl(ch) || char.IsSurrogate(ch)) continue;
                    if (!prewarmSeen.Add(ch)) continue;
                    if (!meshRenderer.HasGlyphLoaded(ch))
                        prewarmQueue.Enqueue(ch);
                }
            }
        }

        static float GetOverlayAreaFraction(int laneChoice) =>
            laneChoice <= 3 ? 0.28f : (laneChoice >= 8 ? 0.84f : 0.50f);

        static string GetOverlayAreaLabel(int laneChoice) =>
            laneChoice <= 3 ? "1/4 屏" : (laneChoice >= 8 ? "全屏" : "半屏");

        void RefreshStatusSummary()
        {
            if (!enabledPref)
            {
                statusMessage = "弹幕已关闭";
                return;
            }
            if (danmakuClosed)
            {
                statusMessage = "UP主已关闭弹幕";
                return;
            }
            if (!supportedFeed && !testOverrideActive)
            {
                statusMessage = "当前片源不支持弹幕（仅支持 B站视频）";
                return;
            }
            if (liveRoom > 0 && !testOverrideActive)
            {
                if (liveChat?.Joined == true) statusMessage = "直播弹幕已连接";
                return;
            }
            if (layoutEngine.LoadedCount > 0)
            {
                ResolveEffectivePresentation(out var effectiveMode, out bool useComic, out bool useAudience);
                statusMessage = useAudience
                    ? $"已加载 {layoutEngine.LoadedCount} 条弹幕 · 观众席 {AudienceHall.Capacity(laneCountPref)} 人"
                    : useComic
                        ? $"已加载 {layoutEngine.LoadedCount} 条弹幕 · 漫画对话框"
                        : effectiveMode == DanmakuDisplayMode.Overlay
                            ? $"已加载 {layoutEngine.LoadedCount} 条弹幕 · 常规 {GetOverlayAreaLabel(laneCountPref)}"
                            : $"已加载 {layoutEngine.LoadedCount} 条弹幕 · 双翼每侧 {laneCountPref} 行";
            }
            else if (inFlightSegments.Count > 0)
                statusMessage = "正在加载弹幕…";
            else
                statusMessage = "当前时间段暂无弹幕";
        }

        void LateUpdate()
        {
            if (meshRenderer == null) return;
            if (lastChatText != null && !meshRenderer.Visible) ClearChatSignal();
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
            double started = Time.realtimeSinceStartupAsDouble;
#endif

            // Budgeted rare-glyph pre-warming (at most 3 chars/frame ahead of clock) only while enabled.
            if (enabledPref && !danmakuClosed && prewarmQueue.Count > 0)
                meshRenderer.TryPrewarmGlyphs(prewarmQueue, MaxPrewarmCharsPerFrame);

            bool videoVisible = player && player.HasFrame && !VirtualEnvironmentManager.ScreenHiddenForTransition &&
                !Relighted.GetNotInFeedOrJustSwitchedToAFeedButNoVideoPlaying();
            if (!enabledPref || !videoVisible || (!supportedFeed && !testOverrideActive) || danmakuClosed)
            {
                ActiveCrowdPulse = default;
                ClearChatSignal();
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
                if (enabledPref && supportedFeed && player)
                    TraceHidden(danmakuClosed ? "closed" : !player.HasFrame ? "frame" :
                        VirtualEnvironmentManager.ScreenHiddenForTransition ? "transition" : "feed", started);
#endif
                meshRenderer.ClearMesh();
                return;
            }

            long ptsMs = Math.Max(0L, player.PositionMs);
            bool playing = player.IsPlaying.Value && !player.resumeTransitionActive;
            bool live = !testOverrideActive && liveRoom > 0;
            if (live) ptsMs = TickLiveChat(playing);
#if ABPLAYER_PICO
            else if (!testOverrideActive && Application.platform == RuntimePlatform.Android)
                ptsMs = frameClock.Sample(player.BoundVideoPtsMs, ptsMs, Time.realtimeSinceStartupAsDouble,
                    player.PlaybackRequestedByUser && !player.resumeTransitionActive, playing, out playing);
#endif
            if (supportedFeed && !testOverrideActive)
                EnsureSegmentsForPts(ptsMs);
            bool follow = FixedVenueAdapter.ActiveVenueId == "starsea" || VirtualEnvironmentManager.Instance?.UsesSceneMood == true;
            ActiveCrowdPulse = (FixedVenueAdapter.IsInkSeat || follow) && !IsPanoActive
                ? layoutEngine.SampleCrowdPulse(ptsMs, follow)
                : default;

            ResolveEffectivePresentation(out var effectiveMode, out bool useComic, out bool useAudience);
            var audience = useAudience ? FixedVenueAdapter.Audience : null;
            layoutEngine.SetPresentation(effectiveMode, useComic, audience != null);
            if (!UpdateWorldPlacement())
            {
                ClearChatSignal();
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
                TraceHidden("placement", started);
#endif
                meshRenderer.ClearMesh();
                return;
            }

            var uiCtrl = PlayerApp.GetUIController();
            layoutEngine.ImmersiveQuietMode = uiCtrl != null && uiCtrl.isImmersiveUIMode;

            float playbackSpeed = !live && player.PlaybackSpeed > 0.01f ? player.PlaybackSpeed : 1.0f;
            float dt = Mathf.Min(Time.unscaledDeltaTime, 1f / 20f);

            float wingW = lastBandWidthMeters;
            float baseRowH = lastLaneHeightMeters;
            layoutEngine.OverlaySpeedReferenceWidth = lastCurvedMode ? 1f : 0.96f / FlatOverlayWidthScale;
            var active = layoutEngine.Step(
                ptsMs,
                dt,
                playing,
                playbackSpeed,
                cachedMeasureWidth);

            if (active.Count == 0 || (layoutEngine.DisplayMode == DanmakuDisplayMode.DualWing && layoutEngine.BreathAlpha <= 0.005f))
            {
                ClearChatSignal();
                meshRenderer.ClearMesh();
                return;
            }

            if (audience != null && layoutEngine.InAudience)
            {
                meshRenderer.RebuildAudience(active, !blockColor, FixedVenueAdapter.ActiveTuning.audience);
                audience.React(active, !blockColor);
            }
            else if (layoutEngine.DisplayMode == DanmakuDisplayMode.Overlay)
            {
                meshRenderer.RebuildOverlayMesh(
                    active,
                    layoutEngine.LaneCount,
                    wingW,
                    lastOverlayLanePitchMeters,
                    baseRowH,
                    lastOverlayTopYOffsetMeters,
                    lastCurvedMode,
                    lastPanoRadiusMeters,
                    lastPanoHalfAzimuthDeg,
                    lastPanoMinElevDeg,
                    lastPanoMaxElevDeg,
                    lastCurvedMode ? 0f : lastOverlayCylinderRadiusMeters);
            }
            else
            {
                var venueTuning = FixedVenueAdapter.ActiveTuning;
                var comic = layoutEngine.SpeechPanels ? venueTuning.comic : null;
                float fontScale = layoutEngine.FontSizeScale * (comic != null ? comic.fontScale : 1f);
                float? cantDeg = layoutEngine.SpeechPanels ? (float?)null : (venueTuning.wing.cantDeg + lastWingExtraCantDeg);
                meshRenderer.RebuildMesh(
                    active,
                    layoutEngine.LaneCount,
                    wingW,
                    baseRowH,
                    lastInnerEdgeOffsetMeters,
                    lastWingBottomOffsetMeters,
                    fontScale,
                    lastCurvedMode,
                    PanoMinElevDeg,
                    lastPanoMaxElevDeg,
                    layoutEngine.SpeechPanels,
                    comic,
                    cantDeg);
            }
            if (VirtualEnvironmentManager.Instance?.ActiveDescriptor?.Creator != null && meshRenderer.Visible)
            {
                var newest = active[active.Count-1];
                if (lastChatText != newest.Text)
                {
                    lastChatText = newest.Text;
                    lastChatMood = DanmakuKeywords.Classify(newest.Text);
                }
                Shader.SetGlobalVector(SceneChat,new Vector4(active.Count,(int)lastChatMood,newest.AgeSec,newest.Alpha));
            }
            else ClearChatSignal();
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
            TraceStep(ptsMs, playing, started);
#endif
        }

        void ClearChatSignal()
        {
            if (lastChatText==null) return;
            lastChatText=null;
            Shader.SetGlobalVector(SceneChat,Vector4.zero);
        }

        Transform ResolveHead()
        {
            var rig = ABPlayer.Interaction.CommonData.GetOVRCameraRig();
            if (rig && rig.centerEyeAnchor)
                return rig.centerEyeAnchor;
            return Camera.main ? Camera.main.transform : null;
        }

        Transform ResolveFlatScreen()
        {
            if (player && player.FlatOverlayVisible && player.FlatScreenAnchorTransform)
                return player.FlatScreenAnchorTransform;
            return Relighted.GetScreenTransform();
        }

        internal static (Vector3 origin, float scale) FlatWingPlane(Transform screen, Transform concertEye, float projectedScale = .70f)
        {
            Vector3 origin = screen.position - screen.forward * .012f;
            if (!concertEye) return (origin, 1f);
            // The Starsea screen is 18.8 m away, behind the side towers and lights
            // at 15.7–18 m. Project both wings to ~13 m about the centre eye.
            // Scale their geometry and glyph metrics together to keep angular size.
            float scale = Mathf.Clamp(projectedScale, .25f, 1f);
            return (Vector3.Lerp(concertEye.position, origin, scale), scale);
        }

        /// <summary>
        /// Places the single-mesh danmaku geometry in world space:
        /// - DualWing mode: strictly outside left/right screen edges (Flat) or peripheral arcs (Pano).
        /// - Overlay mode: Z-floated forward of the screen (2D ~4cm, 3D ~14cm) with frustum scaling
        ///   and horizontal overscan (Flat), or forward curved arc (Pano).
        /// </summary>
        bool UpdateWorldPlacement()
        {
            var meshTx = meshRenderer?.Transform;
            if (!meshTx) return false;

            if (layoutEngine.DisplayMode == DanmakuDisplayMode.Overlay)
            {
                return (player && player.IsPanoMode.Value)
                    ? UpdateOverlayPanoPlacement(meshTx)
                    : UpdateOverlayFlatPlacement(meshTx);
            }

            if (player && player.IsPanoMode.Value)
                return UpdatePanoPlacement(meshTx);

            if (layoutEngine.InAudience)
            {
                var hall = FixedVenueAdapter.Current.transform;
                var aud = FixedVenueAdapter.ActiveTuning.audience;
                meshTx.SetPositionAndRotation(hall.TransformPoint(FixedVenueAdapter.Audience.BubbleOrigin), hall.rotation);
                lastBandWidthMeters = aud.EffectiveBoxWidth;
                lastLaneHeightMeters = .2f;
                lastWingEdgeClearanceMeters = lastOverlayPullMeters = 0f;
                lastCurvedMode = false;
                layoutEngine.LaneCount = laneCountPref;
                return true;
            }

            var screen = ResolveFlatScreen();
            if (!screen) return false;

            if (layoutEngine.SpeechPanels)
            {
                // The ink frame keeps its full aperture even for a portrait film.
                var comic = FixedVenueAdapter.ActiveTuning.comic;
                screen = FixedVenueAdapter.Screen;
                InkFrame.PlaceSpeechMesh(meshTx, screen, comic, FixedVenueAdapter.ActiveScreenScale);
                InkFrame.ComputeSpeechMetrics(comic, FixedVenueAdapter.ActiveScreenScale,
                    out lastBandWidthMeters, out lastLaneHeightMeters,
                    out lastInnerEdgeOffsetMeters, out lastWingBottomOffsetMeters);
                lastWingEdgeClearanceMeters = comic.belowScreen
                    ? 0f
                    : lastInnerEdgeOffsetMeters - screen.lossyScale.x * .5f;
                lastOverlayPullMeters = 0f;
                lastCurvedMode = false;
                layoutEngine.LaneCount = 1;
                return true;
            }

            var wingTuning = FixedVenueAdapter.ActiveTuning.wing;
            Transform concertEye = FixedVenueAdapter.IsConcertSeat ? ResolveHead() : null;
            var (origin, scale) = FlatWingPlane(screen, concertEye, wingTuning.projectedScale);
            float screenW = Mathf.Max(0.4f, Mathf.Abs(screen.lossyScale.x));
            float screenH = Mathf.Max(0.25f, Mathf.Abs(screen.lossyScale.y));

            float curveR = ScreenCurvature.ResolveEffectiveRadius(screen, ResolveHead());
            float wingAnchorHalfX = screenW * 0.5f;
            float wingExtraCant = 0f;
            if (curveR > 0f)
            {
                ScreenCurvatureRules.EvaluateCylinderSurfaceLocal(wingAnchorHalfX, 0f, curveR, out float edgeX, out _, out float edgeZ);
                wingAnchorHalfX = edgeX;
                origin += screen.forward * (edgeZ * scale);
                wingExtraCant = Mathf.Clamp((screenW * 0.5f / curveR) * Mathf.Rad2Deg, 0f, 35f);
            }

            float venueScale = FixedVenueAdapter.ActiveScreenScale;
            float wingGap = Mathf.Clamp(screenW * 0.042f, 0.042f * venueScale, 0.10f * venueScale) * wingTuning.gapScale;
            float wingW = Mathf.Clamp(screenW * 0.44f, 0.36f * venueScale, 0.80f * venueScale) * wingTuning.widthScale;
            float baseRowH = Mathf.Clamp(screenH * 0.082f, 0.044f * venueScale, 0.160f * venueScale);
            float approxBubblePitch = baseRowH * 1.45f * layoutEngine.FontSizeScale;
            float liveStackH = layoutEngine.LaneCount * approxBubblePitch;
            float wingBottomY = -Mathf.Min(screenH * 0.38f, liveStackH * 0.46f) + wingTuning.bottomOffset;

            meshTx.SetPositionAndRotation(origin, screen.rotation);

            lastInnerEdgeOffsetMeters = (wingAnchorHalfX + wingGap) * scale;
            lastWingBottomOffsetMeters = wingBottomY * scale;
            lastBandWidthMeters = wingW * scale;
            lastLaneHeightMeters = baseRowH * scale;
            lastOverlayPullMeters = 0f;
            lastOverlayCylinderRadiusMeters = 0f;
            lastWingExtraCantDeg = wingExtraCant;
            lastCurvedMode = false;
            lastWingEdgeClearanceMeters = wingGap * scale;
            layoutEngine.LaneCount = laneCountPref;
            return true;
        }

        bool UpdateOverlayFlatPlacement(Transform meshTx)
        {
            var screen = ResolveFlatScreen();
            if (!screen) return false;

            float screenW = Mathf.Max(0.4f, Mathf.Abs(screen.lossyScale.x));
            float screenH = Mathf.Max(0.25f, Mathf.Abs(screen.lossyScale.y));
            float venueScale = Mathf.Max(0.5f, FixedVenueAdapter.ActiveScreenScale);
            bool isStereo = IsStereoVideoActive;

            var head = ResolveHead();
            float eyeDist = head
                ? Vector3.Dot(screen.position - head.position, screen.forward)
                : Mathf.Max(1.6f, 2.0f * venueScale);
            if (!float.IsFinite(eyeDist) || eyeDist < 0.45f)
                eyeDist = Mathf.Max(0.45f, head ? Vector3.Distance(head.position, screen.position) : 2.0f * venueScale);

            // Float forward of the video plane (2D ~4cm, 3D ~14cm, scaled gently for large fixed venues)
            // while staying strictly behind a comfortable minimum eye distance.
            float rawTargetPull = (isStereo ? Overlay3DPullMeters : Overlay2DPullMeters) * Mathf.Max(1f, venueScale);
            float maxSafePull = Mathf.Max(0.03f, Mathf.Min(eyeDist * (isStereo ? 0.30f : 0.20f), eyeDist - 0.35f));
            float targetPull = Mathf.Clamp(rawTargetPull, 0.025f, maxSafePull);

            float dt = Mathf.Min(Time.unscaledDeltaTime, 1f / 20f);
            if (!overlayPullInitialized)
            {
                smoothedOverlayPullMeters = targetPull;
                overlayPullInitialized = true;
            }
            else
            {
                float lerp = dt > 0f ? (1f - Mathf.Exp(-10f * dt)) : 1f;
                smoothedOverlayPullMeters = Mathf.Lerp(smoothedOverlayPullMeters, targetPull, lerp);
                if (Mathf.Abs(smoothedOverlayPullMeters - targetPull) < 0.0008f)
                    smoothedOverlayPullMeters = targetPull;
            }

            // Keep the fade outside the projected screen at both 2D and 3D viewing depths.
            float frustumScale = Mathf.Clamp((eyeDist - smoothedOverlayPullMeters) / Mathf.Max(0.45f, eyeDist), 0.65f, 1.0f);
            float effectiveW = screenW * frustumScale * FlatOverlayWidthScale;
            float screenCurveR = ScreenCurvature.ResolveEffectiveRadius(screen, head);
            float overlayCurveR = ScreenCurvatureRules.ComputeDanmakuOverlayCurveRadius(screenCurveR, smoothedOverlayPullMeters);
            if (overlayCurveR > 0f)
            {
                // Keep curved scrolling overscan strictly within a comfortable forward arc (< 156 deg).
                float maxCurvedBand = overlayCurveR * (156f * Mathf.Deg2Rad);
                effectiveW = Mathf.Min(effectiveW, maxCurvedBand);
            }
            float effectiveH = screenH * frustumScale;
            float topInset = effectiveH * 0.03f;
            float areaHeight = Mathf.Max(0.08f, (effectiveH - topInset) * GetOverlayAreaFraction(laneCountPref));

            float baseRowH = Mathf.Clamp(effectiveH * 0.082f, 0.040f * venueScale, 0.215f * venueScale);
            float nominalGlyphH = Mathf.Max(0.011f, baseRowH * 0.72f * Mathf.Clamp(layoutEngine.FontSizeScale, 0.38f, 1.60f));
            float lanePitch = Mathf.Max(0.018f, nominalGlyphH * 1.36f);
            int computedLanes = Mathf.Clamp(Mathf.FloorToInt(areaHeight / lanePitch), 2, DanmakuLayoutEngine.MaxLanes);

            Vector3 origin = screen.position - screen.forward * smoothedOverlayPullMeters;
            meshTx.SetPositionAndRotation(origin, screen.rotation);

            lastBandWidthMeters = effectiveW;
            lastLaneHeightMeters = baseRowH;
            lastOverlayLanePitchMeters = lanePitch;
            lastOverlayTopYOffsetMeters = effectiveH * 0.5f - topInset;
            lastOverlayPullMeters = smoothedOverlayPullMeters;
            lastOverlayCylinderRadiusMeters = overlayCurveR;
            lastWingExtraCantDeg = 0f;
            lastCurvedMode = false;
            lastWingEdgeClearanceMeters = 0f;
            layoutEngine.LaneCount = computedLanes;
            return true;
        }

        const float FlatOverlayWidthScale = 2.40f;

        void UpdatePanoHeadAnchor(Transform head)
        {
            Vector3 fwd = head.forward.sqrMagnitude > 1e-6f ? head.forward.normalized : Vector3.forward;
            Vector3 flatFwd = Vector3.ProjectOnPlane(fwd, Vector3.up);
            if (flatFwd.sqrMagnitude < 1e-4f) flatFwd = Vector3.forward;
            float headYaw = Mathf.Atan2(flatFwd.x, flatFwd.z) * Mathf.Rad2Deg;
            float headDownPitch = -Mathf.Asin(Mathf.Clamp(fwd.y, -1f, 1f)) * Mathf.Rad2Deg;
            float desiredDownPitch = Mathf.Clamp(headDownPitch, -30f, 30f);

            if (!panoAnchorInitialized)
            {
                panoBandYaw = headYaw;
                panoBandDownPitch = desiredDownPitch;
                panoAnchorInitialized = true;
            }
            else
            {
                float dt = Mathf.Min(Time.unscaledDeltaTime, 1f / 30f);
                float deltaYaw = Mathf.DeltaAngle(panoBandYaw, headYaw);
                if (Mathf.Abs(deltaYaw) > 28f)
                    panoBandYaw = Mathf.MoveTowardsAngle(panoBandYaw, headYaw, Mathf.Abs(deltaYaw) * Mathf.Min(1f, dt * 4.2f));
                float deltaPitch = desiredDownPitch - panoBandDownPitch;
                if (Mathf.Abs(deltaPitch) > 12f)
                    panoBandDownPitch = Mathf.MoveTowards(panoBandDownPitch, desiredDownPitch, Mathf.Abs(deltaPitch) * Mathf.Min(1f, dt * 3.8f));
            }
        }

        bool UpdateOverlayPanoPlacement(Transform meshTx)
        {
            var head = ResolveHead();
            if (!head) return false;

            UpdatePanoHeadAnchor(head);
            bool isStereo = IsStereoVideoActive;
            float radius = isStereo ? PanoOverlayRadius3DMeters : PanoOverlayRadius2DMeters;
            float minElevDeg = laneCountPref <= 3 ? 8f : (laneCountPref >= 8 ? -14f : 0f);
            float maxElevDeg = laneCountPref <= 3 ? 22f : 24f;
            float elevSpanRad = Mathf.Max(0.10f, (maxElevDeg - minElevDeg) * Mathf.Deg2Rad);

            float bandW = radius * (PanoOverlayHalfAzimuthDeg * 2f * Mathf.Deg2Rad);
            float bandH = radius * elevSpanRad;
            float baseRowH = Mathf.Clamp(radius * 0.048f, 0.06f, 0.12f);
            float nominalGlyphH = Mathf.Max(0.014f, baseRowH * 0.72f * Mathf.Clamp(layoutEngine.FontSizeScale, 0.38f, 1.60f));
            float lanePitch = Mathf.Max(0.025f, nominalGlyphH * 1.38f);
            int computedLanes = Mathf.Clamp(Mathf.FloorToInt(bandH / lanePitch), 2, DanmakuLayoutEngine.MaxLanes);
            float fittedPitch = bandH / computedLanes;

            Quaternion bandRot = Quaternion.Euler(panoBandDownPitch, panoBandYaw, 0f);
            meshTx.SetPositionAndRotation(head.position, bandRot);

            lastBandWidthMeters = bandW;
            lastLaneHeightMeters = baseRowH;
            lastOverlayLanePitchMeters = fittedPitch;
            lastOverlayTopYOffsetMeters = bandH;
            lastOverlayPullMeters = isStereo ? Overlay3DPullMeters : Overlay2DPullMeters;
            lastPanoRadiusMeters = radius;
            lastPanoHalfAzimuthDeg = PanoOverlayHalfAzimuthDeg;
            lastPanoMinElevDeg = minElevDeg;
            lastPanoMaxElevDeg = maxElevDeg;
            lastCurvedMode = true;
            lastWingEdgeClearanceMeters = 0f;
            layoutEngine.LaneCount = computedLanes;
            return true;
        }

        bool UpdatePanoPlacement(Transform meshTx)
        {
            var head = ResolveHead();
            if (!head) return false;

            UpdatePanoHeadAnchor(head);
            layoutEngine.LaneCount = laneCountPref;

            float maxElevDeg = Mathf.Clamp(PanoMinElevDeg + layoutEngine.LaneCount * 3.2f, 6f, 20f);
            float elevSpanRad = (maxElevDeg - PanoMinElevDeg) * Mathf.Deg2Rad;

            Quaternion bandRot = Quaternion.Euler(panoBandDownPitch, panoBandYaw, 0f);
            meshTx.SetPositionAndRotation(head.position, bandRot);

            lastInnerEdgeOffsetMeters = 0.85f;
            lastWingBottomOffsetMeters = 0f;
            lastBandWidthMeters = PanoRadiusMeters * (PanoWingSpanDeg * Mathf.Deg2Rad);
            lastLaneHeightMeters = (PanoRadiusMeters * elevSpanRad) / Mathf.Max(1, layoutEngine.LaneCount);
            lastOverlayPullMeters = 0f;
            lastPanoRadiusMeters = PanoRadiusMeters;
            lastPanoMinElevDeg = PanoMinElevDeg;
            lastPanoMaxElevDeg = maxElevDeg;
            lastCurvedMode = true;
            lastWingEdgeClearanceMeters = 0.25f;
            return true;
        }

        void OnDestroy()
        {
            ActiveCrowdPulse = default;
            FixedVenueAdapter.SeatChanged -= HandleSeatChanged;
            ClearChatSignal();
            CancelActiveRoutines();
            meshRenderer?.Dispose();
            meshRenderer = null;
        }
    }
}
