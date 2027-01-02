using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Newtonsoft.Json.Linq;
using ABPlayer.Models;
using TMPro;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;

namespace ABPlayer
{
    /// <summary>
    /// Owns subtitle track resolution, optional ASR transcription polling, bilingual translation,
    /// clock-synchronized cue evaluation, and Quest/PICO-safe 3D stereo subtitle rendering (Underlay -3,
    /// captureLayer 14) for both Flat 2D/3D and VR180/360 panoramic playback.
    /// </summary>
    [DefaultExecutionOrder(106)] // Follow environment (85), flat video (95), and screen aperture (105); precede SharedOVROverlayCanvas (110).
    public sealed class SubtitleController : MonoBehaviour
    {
        const string EnabledPrefsKey = "ABPlayer.Subtitle.Enabled";
        const string PlacementPrefsKey = "ABPlayer.Subtitle.Placement";
        const string SizeTierPrefsKey = "ABPlayer.Subtitle.SizeTier";
        const string PlateOpacityPrefsKey = "ABPlayer.Subtitle.PlateOpacity";
        const string VerticalOffsetPrefsKey = "ABPlayer.Subtitle.VerticalOffsetPct";

        static readonly string[] DefaultPreferredLanguages = { "zh", "ja", "en" };
        static readonly float[] SizePx = { 30f, 36f, 44f };
        static readonly float[] PlateAlphas = { 0.44f, 0.68f, 0.86f };
        const float SingleTrackCanvasHeight = 260f;
        static readonly Vector2 CanvasSize = new(1440f, 320f);
        static readonly List<SubtitleDepthFrame> EmptyDepthFrames = new();

        CatalogHomeView home;
        MyVulkanSurfacePlugin player;
        VideoPlayerManager manager;
        TopBarPanelView topBar;
        Action<string> feedbackSink;

        bool enabledPref = true;
        SubtitlePlacementMode placementMode = SubtitlePlacementMode.Auto;
        int sizeTier = 1;
        int plateOpacityTier = 1;
        int verticalOffsetPct;

        Feed boundFeed;
        string currentSourceUri = "";
        string currentBindingKey = "";
        string boundBiliBvid = "";
        long boundBiliAid;
        long boundBiliCid;
        readonly List<PlaybackSubtitleOption> availableBilibiliTracks = new();
        readonly List<string> bilibiliTrackKeys = new();
        int activeBilibiliTrackIndex = -1;
        readonly List<SubtitleTrackOption> availableTrackOptions = new();
        readonly Dictionary<string, SubtitleTrack> loadedTracksByKey = new(StringComparer.OrdinalIgnoreCase);
        string primaryTrackKey = "";
        string preferredPrimaryTrackKey = "";
        string loadedPrimaryTrackKey = "";
        string defaultSidecarPrimaryKey = "";
        string resolvingSidecarPrimaryKey = "";
        bool userPickedCustomSidecarPrimary;
        bool activeTrackIsSidecarOverride;
        string secondaryTrackKey = "";
        string pendingSecondaryTrackKey = "";
        int primaryOffsetMs;
        int secondaryOffsetMs;
        SubtitleTrack secondaryTrack;
        readonly List<SubtitleCue> secondaryCues = new();
        bool resolvingSecondary;
        string nativeLiveCueText = "";
        bool hasNativeSubtitle;
        readonly SubtitleCue nativeCueScratch = new();
        readonly SubtitleCue depthPlanCueScratch = new();
        int sessionGeneration;
        uint primaryRequestGen;
        uint secondaryRequestGen;
        bool resolving;
        bool translating;
        string activeJobId = "";
        string activeJobStatus = "";
        string statusMessage = "等待播放视频";
        SubtitleTrack activeTrack;
        readonly List<SubtitleCue> activeCues = new();
        SubtitleCuePlan? currentCuePlan;
        SubtitleCuePlan? previousCuePlan;
        bool hasCachedCueState;
        SubtitleTrack lastPrimaryTrackRef;
        int lastPrimaryTrackRev;
        SubtitleTrack lastSecondaryTrackRef;
        int lastSecondaryTrackRev;
        bool lastHasSecondaryMode;
        string lastNativeCueRef = "";
        int lastRenderedSizeTier = -1;
        readonly List<int> lastPrimaryOrdinals = new();
        readonly List<int> lastSecondaryOrdinals = new();
        bool currentCueHasText;
        bool currentFrameIsDualRendered;
        bool currentFrameHasSecondaryTrackText;
        long lastPtsMs = -1;
        bool lastStereoState;
        bool lastSeatedState;
        bool lastInPictureState;
        SubtitlePlacementMode lastPlanMode = SubtitlePlacementMode.Auto;
        float smoothedBelowYNorm;
        bool hasSmoothedBelowYNorm;
        Transform lastScreenAnchor;

        Coroutine resolveRoutine;
        Coroutine secondaryResolveRoutine;
        Coroutine pollRoutine;
        Coroutine translateRoutine;

        // 3D display layer (Underlay -3, isolated captureLayer 14)
        Transform displayRoot;
        RectTransform canvasRect, plateRect;
        Image plateImage;
        TMP_Text primaryText, translationText;
        Canvas displayCanvas;
        PlayerOverlayCanvas overlayCanvas;
        float panoSubtitleYaw;
        float panoSubtitlePitch = 14f;
        bool panoYawInitialized;
        bool submittingTranscription;
        float lastPlannedScreenDist = -1f;
#if ABPLAYER_PICO
        OfflineAsrController offlineAsr;
        bool activeTrackIsOfflineAsr;
        SubtitleTrack preAsrActiveTrack;
        string preAsrPrimaryTrackKey = "";
        string preAsrPreferredPrimaryTrackKey = "";
        string preAsrLoadedPrimaryTrackKey = "";
        int preAsrBilibiliTrackIndex = -1;
        bool preAsrActiveTrackIsSidecarOverride;
        bool preAsrUserPickedCustomSidecarPrimary;
        string preAsrStatusMessage = "";
        bool hasSavedPreAsrPrimary;
        public OfflineAsrController OfflineAsr => offlineAsr;
        public bool IsOfflineAsrActive => offlineAsr != null && offlineAsr.IsEnabled;
#endif

        public event Action Changed;

        public bool Enabled => enabledPref;
        public SubtitlePlacementMode PlacementMode => placementMode;
        public int SizeTier => sizeTier;
        public int PlateOpacityTier => plateOpacityTier;
        public int VerticalOffsetPct => verticalOffsetPct;
        public bool IsResolving => resolving;
        public bool IsResolvingSecondary => resolvingSecondary;
        public bool IsTranscribing => submittingTranscription || !string.IsNullOrEmpty(activeJobId);
        public bool IsTranslating => translating;
        public bool HasTrack => (activeTrack != null && activeTrack.Cues.Count > 0) ||
            (secondaryTrack != null && secondaryTrack.Cues.Count > 0) || hasNativeSubtitle;
        public bool HasPrimaryTextTrack => (activeTrack != null && activeTrack.Cues.Count > 0) ||
            !string.IsNullOrEmpty(defaultSidecarPrimaryKey);
        public bool HasSecondaryTrack => secondaryTrack != null && secondaryTrack.Cues.Count > 0;
        public bool HasNativeTrack => hasNativeSubtitle;
        public SubtitleTrack ActiveTrack => activeTrack;
        public SubtitleTrack SecondaryTrack => secondaryTrack;
        public string PrimaryTrackKey => primaryTrackKey;
        public string SecondaryTrackKey => !string.IsNullOrEmpty(secondaryTrackKey) ? secondaryTrackKey : pendingSecondaryTrackKey;
        public int PrimaryOffsetMs => primaryOffsetMs;
        public int SecondaryOffsetMs => secondaryOffsetMs;
        public IReadOnlyList<PlaybackSubtitleOption> AvailableBilibiliTracks => availableBilibiliTracks;
        public IReadOnlyList<SubtitleTrackOption> AvailableTrackOptions => availableTrackOptions;
        public int ActiveBilibiliTrackIndex => activeBilibiliTrackIndex;
        public bool HasBilibiliIdentity => boundBiliCid > 0 && (!string.IsNullOrEmpty(boundBiliBvid) || boundBiliAid > 0);
        public bool CanResolveSubtitles => CanUseRemoteSubtitles || HasBilibiliIdentity;
        public string TranslationUnavailableReason
        {
            get
            {
#if ABPLAYER_PICO
                if (activeTrackIsOfflineAsr) return "离线字幕请使用离线实时翻译";
#endif
                var caps = PlaybackSourceResolverRegistry.Current?.Capabilities;
                if (caps == null || !caps.IsSpatialConfigured) return "双语翻译需连接电脑";
                if (!caps.IsSpatialOnline) return "电脑离线，双语翻译暂停";
                if (!caps.CanTranslate) return caps.TranslatorReason == "translator_unconfigured"
                    ? "电脑未配置双语翻译" : "电脑暂不支持双语翻译";
                if (!CanUseRemoteSubtitles || string.IsNullOrEmpty(activeTrack?.Id)) return "双语翻译需先加载电脑字幕轨";
                return "";
            }
        }
        public string CurrentSourceUri => currentSourceUri;
        public bool CanUseRemoteSubtitles
        {
            get
            {
                if (string.IsNullOrEmpty(currentSourceUri)) return false;
                if (boundFeed != null && (boundFeed.isExternalLaunch ||
                    RemoteMediaRules.IsRemoteMediaSource(boundFeed.catalogMedia?.Source) ||
                    boundFeed.catalogMedia?.Source == DeviceFolderRules.SourceId)) return false;
                var resolver = PlaybackSourceResolverRegistry.Current;
                if (resolver != null)
                    return resolver.Capabilities != null && resolver.Capabilities.IsSpatialOnline;
                var net = PlayerApp.GetNetworkManager();
                return net != null && !string.IsNullOrWhiteSpace(net.spatialOrigin);
            }
        }
        public string StatusMessage => statusMessage;
        public string ActiveText => IsShowingCue && primaryText && primaryText.gameObject.activeSelf ? primaryText.text : "";
        public string ActiveTranslation => IsShowingCue && translationText && translationText.gameObject.activeSelf ? translationText.text : "";
        public string ActiveSecondaryText => HasSecondaryTrack && currentFrameHasSecondaryTrackText ? ActiveTranslation : "";
        public SubtitleCuePlan? CurrentCuePlan => currentCuePlan;
        public bool IsShowingCue => displayRoot && displayRoot.gameObject.activeSelf && plateRect && plateRect.gameObject.activeSelf;

        internal void Initialize(CatalogHomeView catalog, MyVulkanSurfacePlugin videoPlayer,
            VideoPlayerManager playerManager, TopBarPanelView owner, Action<string> onFeedback = null)
        {
            home = catalog;
            player = videoPlayer;
            manager = playerManager;
            topBar = owner;
            feedbackSink = onFeedback;
            if (player != null)
            {
                player.NativeSubtitleCuesChanged += OnNativeSubtitleCues;
                player.NativeSubtitleAvailabilityChanged += OnNativeSubtitleAvailable;
            }
            LoadPreferences();
            BuildDisplayLayer();
#if ABPLAYER_PICO
            offlineAsr = new OfflineAsrController(this, videoPlayer, playerManager, onFeedback);
            offlineAsr.StateChanged += OnOfflineAsrStateChanged;
#endif
        }

#if ABPLAYER_PICO
        void OnOfflineAsrStateChanged() => Changed?.Invoke();

        void ClearSavedPreAsrPrimary()
        {
            preAsrActiveTrack = null;
            preAsrPrimaryTrackKey = "";
            preAsrPreferredPrimaryTrackKey = "";
            preAsrLoadedPrimaryTrackKey = "";
            preAsrBilibiliTrackIndex = -1;
            preAsrActiveTrackIsSidecarOverride = false;
            preAsrUserPickedCustomSidecarPrimary = false;
            preAsrStatusMessage = "";
            hasSavedPreAsrPrimary = false;
        }

        /// <summary>
        /// Immediately cancels any in-flight automatic primary subtitle lookup so it cannot later
        /// race in and cancel a user-initiated offline ASR session, while keeping any already-loaded
        /// primary track intact for rollback if ASR is disabled.
        /// </summary>
        internal void ClaimPrimaryForOfflineAsr()
        {
            BeginPrimaryRequest();
        }

        internal void ApplyOfflineAsrTrack(SubtitleTrack track, string summary, bool silent)
        {
            if (track == null || track.Cues.Count == 0) return;
            if (!activeTrackIsOfflineAsr)
            {
                preAsrActiveTrack = activeTrack;
                preAsrPrimaryTrackKey = primaryTrackKey;
                preAsrPreferredPrimaryTrackKey = preferredPrimaryTrackKey;
                preAsrLoadedPrimaryTrackKey = loadedPrimaryTrackKey;
                preAsrBilibiliTrackIndex = activeBilibiliTrackIndex;
                preAsrActiveTrackIsSidecarOverride = activeTrackIsSidecarOverride;
                preAsrUserPickedCustomSidecarPrimary = userPickedCustomSidecarPrimary;
                preAsrStatusMessage = statusMessage;
                hasSavedPreAsrPrimary = true;

                BeginPrimaryRequest();
                activeTrackIsOfflineAsr = true;
                activeTrackIsSidecarOverride = false;
                loadedTracksByKey["asr:offline"] = track;
                ApplyPrimaryTrackLoaded(track, "asr:offline", summary, silent);
                return;
            }

            // In-place incremental update without bumping primaryRequestGen or restarting sidecar/secondary pipelines (P2-10).
            activeTrack = track;
            loadedTracksByKey["asr:offline"] = track;
            statusMessage = summary ?? "";
            InvalidateCueCache();
            Changed?.Invoke();
        }

        internal void RefreshOfflineAsrTrackVisuals(string summary = null)
        {
            if (!activeTrackIsOfflineAsr) return;
            if (!string.IsNullOrEmpty(summary)) statusMessage = summary;
            InvalidateCueCache();
            Changed?.Invoke();
        }

        internal void ClearOfflineAsrTrack()
        {
            if (!activeTrackIsOfflineAsr)
            {
                ClearSavedPreAsrPrimary();
                return;
            }

            activeTrackIsOfflineAsr = false;
            loadedTracksByKey.Remove("asr:offline");

            bool restoreSaved = hasSavedPreAsrPrimary;
            SubtitleTrack savedTrack = preAsrActiveTrack;
            string savedPrimaryKey = preAsrPrimaryTrackKey;
            string savedPreferredKey = preAsrPreferredPrimaryTrackKey;
            string savedLoadedKey = preAsrLoadedPrimaryTrackKey;
            int savedBiliIndex = preAsrBilibiliTrackIndex;
            bool savedIsSidecar = preAsrActiveTrackIsSidecarOverride;
            bool savedUserPickedSidecar = preAsrUserPickedCustomSidecarPrimary;
            string savedStatus = preAsrStatusMessage;
            ClearSavedPreAsrPrimary();

            activeCues.Clear();
            currentCuePlan = null;
            previousCuePlan = null;
            InvalidateCueCache();

            if (restoreSaved && savedTrack != null && savedTrack.Cues.Count > 0)
            {
                var decision = DualSubtitleRules.SelectPrimary(primaryTrackKey, secondaryTrackKey, savedPrimaryKey);
                activeTrack = savedTrack;
                primaryTrackKey = decision.PrimaryTrackKey;
                preferredPrimaryTrackKey = !string.IsNullOrEmpty(savedPreferredKey) ? savedPreferredKey : decision.PrimaryTrackKey;
                loadedPrimaryTrackKey = savedLoadedKey;
                activeBilibiliTrackIndex = savedBiliIndex;
                activeTrackIsSidecarOverride = savedIsSidecar;
                userPickedCustomSidecarPrimary = savedUserPickedSidecar;
                if (decision.SecondaryClearedDueToConflict)
                    ClearSecondaryTrack();
                statusMessage = !string.IsNullOrEmpty(savedStatus) ? savedStatus : "已恢复原字幕轨";
                if (hasNativeSubtitle && savedIsSidecar)
                    SyncSidecarPrimaryMode();
                Changed?.Invoke();
                return;
            }

            string restoredKey = !string.IsNullOrEmpty(savedPrimaryKey) ? savedPrimaryKey : defaultSidecarPrimaryKey;
            var fallbackDecision = DualSubtitleRules.SelectPrimary(primaryTrackKey, secondaryTrackKey, restoredKey);
            activeTrack = null;
            loadedPrimaryTrackKey = "";
            activeBilibiliTrackIndex = -1;
            activeTrackIsSidecarOverride = false;
            userPickedCustomSidecarPrimary = restoreSaved && savedUserPickedSidecar;
            primaryTrackKey = fallbackDecision.PrimaryTrackKey;
            preferredPrimaryTrackKey = !string.IsNullOrEmpty(savedPreferredKey) ? savedPreferredKey : fallbackDecision.PrimaryTrackKey;
            if (fallbackDecision.SecondaryClearedDueToConflict)
                ClearSecondaryTrack();

            if (hasNativeSubtitle)
            {
                nativeLiveCueText = player ? (player.CurrentNativeSubtitleText ?? "") : "";
                int sidecarCount = boundFeed?.sourceDescriptor?.ExternalSubtitles?.Count ?? 0;
                statusMessage = !string.IsNullOrEmpty(savedStatus)
                    ? savedStatus
                    : (sidecarCount > 0 ? $"已加载外挂字幕 ({sidecarCount} 轨)" : "已加载外挂/内嵌字幕");
                SyncSidecarPrimaryMode();
            }
            else
            {
                HideDisplay();
                statusMessage = "离线语音字幕已关闭";
            }
            Changed?.Invoke();
        }
#endif

        void OnNativeSubtitleCues(string cueText)
        {
            nativeLiveCueText = cueText ?? "";
            if (!string.IsNullOrEmpty(nativeLiveCueText) && !hasNativeSubtitle)
            {
                hasNativeSubtitle = true;
                if (activeTrack == null) statusMessage = "已加载外挂/内嵌字幕";
                Changed?.Invoke();
            }
            if (string.IsNullOrEmpty(nativeLiveCueText) && activeTrack == null)
            {
                InvalidateCueCache();
                if (secondaryTrack == null) HideDisplay();
            }
        }

        void OnNativeSubtitleAvailable(bool available)
        {
            if (available)
            {
                hasNativeSubtitle = true;
                if (activeTrack == null) statusMessage = "已加载外挂/内嵌字幕";
            }
            else if (boundFeed?.sourceDescriptor?.ExternalSubtitles == null || boundFeed.sourceDescriptor.ExternalSubtitles.Count == 0)
            {
                hasNativeSubtitle = false;
            }
            Changed?.Invoke();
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
            int savedMode = PlayerPrefs.GetInt(PlacementPrefsKey, (int)SubtitlePlacementMode.Auto);
            placementMode = Enum.IsDefined(typeof(SubtitlePlacementMode), savedMode)
                ? (SubtitlePlacementMode)savedMode : SubtitlePlacementMode.Auto;
            sizeTier = Mathf.Clamp(PlayerPrefs.GetInt(SizeTierPrefsKey, 1), 0, SizePx.Length - 1);
            plateOpacityTier = Mathf.Clamp(PlayerPrefs.GetInt(PlateOpacityPrefsKey, 1), 0, PlateAlphas.Length - 1);
            verticalOffsetPct = ScreenCurvatureRules.ClampSubtitleVerticalOffsetPct(
                PlayerPrefs.GetInt(VerticalOffsetPrefsKey, 0));
        }

        void SavePreferences()
        {
            if (!CanPersist()) return;
            PlayerPrefs.SetInt(EnabledPrefsKey, enabledPref ? 1 : 0);
            PlayerPrefs.SetInt(PlacementPrefsKey, (int)placementMode);
            PlayerPrefs.SetInt(SizeTierPrefsKey, sizeTier);
            PlayerPrefs.SetInt(PlateOpacityPrefsKey, plateOpacityTier);
            PlayerPrefs.SetInt(VerticalOffsetPrefsKey, verticalOffsetPct);
            PlayerPrefs.Save();
        }

        void BuildDisplayLayer()
        {
            var style = home ? home.Style : CatalogAppearance.Active;
            var pano = PlayerApp.GetPanoModeController();
            Transform commonRoot = pano && pano.flatModeParentUI ? pano.flatModeParentUI.transform.parent : null;

            var rootGo = new GameObject("ABPlayer Subtitle Layer");
            rootGo.layer = 0;
            displayRoot = rootGo.transform;
            displayRoot.SetParent(commonRoot, false);
            displayRoot.localScale = Vector3.one;

            canvasRect = Rect(displayRoot, "Subtitle Canvas");
            canvasRect.gameObject.layer = 0;
            canvasRect.sizeDelta = CanvasSize;
            canvasRect.localScale = Vector3.one * 0.001f;
            canvasRect.localPosition = Vector3.zero;
            canvasRect.localRotation = Quaternion.identity;

            displayCanvas = canvasRect.gameObject.AddComponent<Canvas>();
            displayCanvas.renderMode = RenderMode.WorldSpace;
            displayCanvas.worldCamera = null;
            displayCanvas.sortingOrder = 12;
            canvasRect.gameObject.AddComponent<CanvasScaler>();

            // Underlay -3 renders cleanly in front of FlatOverlay/PanoOverlay (-1) and UIParent (-2),
            // while remaining behind PanoGrabBar (-4), popups (-5), and cursor (-10). Isolated captureLayer 14.
            overlayCanvas = canvasRect.gameObject.AddComponent<PlayerOverlayCanvas>();
            overlayCanvas._overlayEnabled = true;
            overlayCanvas.opacity = PlayerOverlayCanvas.DrawMode.TransparentCorrectAlpha;
            overlayCanvas.maxTextureSize = 1536;
            overlayCanvas.renderInterval = 1;
            overlayCanvas.layer = 5;
            overlayCanvas.captureLayerOverride = OverlayCaptureLayers.SubtitleDisplay;
            overlayCanvas.SetComposition(OVROverlay.OverlayType.Underlay, -3);

            plateRect = Rect(canvasRect, "Subtitle Plate");
            plateRect.anchorMin = plateRect.anchorMax = plateRect.pivot = new Vector2(0.5f, 0.5f);
            plateRect.anchoredPosition = Vector2.zero;
            plateRect.sizeDelta = new Vector2(640f, 84f);
            plateImage = RoundedSurface(plateRect, new Color(0.05f, 0.06f, 0.09f, PlateAlphas[plateOpacityTier]), 22f, false);

            primaryText = CreateSubtitleText(plateRect, "Primary", SizePx[sizeTier], Color.white, FontStyles.Bold);
            translationText = CreateSubtitleText(plateRect, "Translation", SizePx[sizeTier] * 0.82f, new Color(0.88f, 0.92f, 0.98f, 0.94f), FontStyles.Normal);
            translationText.gameObject.SetActive(false);

            rootGo.SetActive(false);
        }

        static TMP_Text CreateSubtitleText(Transform parent, string name, float fontSize, Color color, FontStyles fontStyle)
        {
            var label = Rect(parent, name).gameObject.AddComponent<TextMeshProUGUI>();
            if (CatalogAppearance.Active && CatalogAppearance.Active.textFont)
                label.font = CatalogAppearance.Active.textFont;
            label.fontSize = fontSize;
            label.fontStyle = fontStyle;
            label.color = color;
            label.richText = false;
            label.raycastTarget = false;
            label.textWrappingMode = TextWrappingModes.Normal;
            label.overflowMode = TextOverflowModes.Overflow;
            label.alignment = TextAlignmentOptions.Center;
            label.lineSpacing = 6f;
            label.text = "";
            var rt = label.rectTransform;
            rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(0.5f, 0.5f);
            return label;
        }

        public void SetEnabled(bool value)
        {
            if (enabledPref == value) return;
            enabledPref = value;
            SavePreferences();
            if (!enabledPref)
            {
                HideDisplay();
                if (!HasTrack && !IsTranscribing) statusMessage = "字幕已关闭";
            }
            else
            {
                bool offlineAsrBusy = false;
#if ABPLAYER_PICO
                offlineAsrBusy = IsOfflineAsrActive || (offlineAsr != null && offlineAsr.IsActiveOrPending);
#endif
                if (!HasTrack && !resolving && !IsTranscribing && !offlineAsrBusy && CanResolveSubtitles)
                {
                    ResolveNow(silent: true);
                }
            }
#if ABPLAYER_PICO
            offlineAsr?.OnGlobalSubtitlesEnabledChanged(enabledPref);
#endif
            SyncSidecarPrimaryMode();
            Changed?.Invoke();
        }

        public void SetPlacementMode(SubtitlePlacementMode mode)
        {
            if (placementMode == mode) return;
            placementMode = mode;
            SavePreferences();
            currentCuePlan = null;
            previousCuePlan = null;
            InvalidateCueCache();
            Changed?.Invoke();
        }

        public void SetSizeTier(int tier)
        {
            tier = Mathf.Clamp(tier, 0, SizePx.Length - 1);
            if (sizeTier == tier) return;
            sizeTier = tier;
            SavePreferences();
            ApplyTextStyling();
            InvalidateCueCache();
            Changed?.Invoke();
        }

        public void SetPlateOpacityTier(int tier)
        {
            tier = Mathf.Clamp(tier, 0, PlateAlphas.Length - 1);
            if (plateOpacityTier == tier) return;
            plateOpacityTier = tier;
            SavePreferences();
            if (plateImage) plateImage.color = new Color(0.05f, 0.06f, 0.09f, PlateAlphas[plateOpacityTier]);
            Changed?.Invoke();
        }

        public void SetVerticalOffsetPct(int pct)
        {
            int clamped = ScreenCurvatureRules.ClampSubtitleVerticalOffsetPct(pct);
            if (verticalOffsetPct == clamped) return;
            verticalOffsetPct = clamped;
            SavePreferences();
            panoPitchSettling = true;
            Changed?.Invoke();
        }

        uint BeginPrimaryRequest()
        {
            if (resolveRoutine != null)
            {
                StopCoroutine(resolveRoutine);
                resolveRoutine = null;
            }
            resolving = false;
            resolvingSidecarPrimaryKey = "";
            return ++primaryRequestGen;
        }

        uint BeginSecondaryRequest()
        {
            if (secondaryResolveRoutine != null)
            {
                StopCoroutine(secondaryResolveRoutine);
                secondaryResolveRoutine = null;
            }
            resolvingSecondary = false;
            return ++secondaryRequestGen;
        }

        void InvalidateCueCache()
        {
            hasCachedCueState = false;
            lastPrimaryTrackRef = null;
            lastPrimaryTrackRev = 0;
            lastSecondaryTrackRef = null;
            lastSecondaryTrackRev = 0;
            lastNativeCueRef = "";
            lastPrimaryOrdinals.Clear();
            lastSecondaryOrdinals.Clear();
            currentCueHasText = false;
        }

        bool ShouldUseSidecarPrimaryCSharpTrack()
        {
            if (!enabledPref || string.IsNullOrEmpty(defaultSidecarPrimaryKey)) return false;
            return primaryOffsetMs != 0
                || userPickedCustomSidecarPrimary
                || HasSecondaryTrack
                || !string.IsNullOrEmpty(SecondaryTrackKey);
        }

        void SyncSidecarPrimaryMode()
        {
            // While subtitles are disabled, keep user's target primary/secondary tracks intact
            // without downloading or resetting back to default.
            if (!enabledPref) return;
            if (!hasNativeSubtitle || string.IsNullOrEmpty(defaultSidecarPrimaryKey)) return;

            if (ShouldUseSidecarPrimaryCSharpTrack())
            {
                string targetKey = !string.IsNullOrEmpty(preferredPrimaryTrackKey)
                    ? preferredPrimaryTrackKey
                    : (!string.IsNullOrEmpty(primaryTrackKey) ? primaryTrackKey : defaultSidecarPrimaryKey);
                if (activeTrack != null && activeTrack.Cues.Count > 0 &&
                    string.Equals(loadedPrimaryTrackKey, targetKey, StringComparison.OrdinalIgnoreCase))
                    return;
                if (resolving && string.Equals(resolvingSidecarPrimaryKey, targetKey, StringComparison.OrdinalIgnoreCase))
                    return;

                var opt = FindTrackOption(targetKey);
                if (opt == null || opt.SourceKind != "sidecar") return;
                if (loadedTracksByKey.TryGetValue(opt.Key, out var cached) && cached != null && cached.Cues.Count > 0)
                {
                    BeginPrimaryRequest();
                    activeTrackIsSidecarOverride = true;
                    ApplyPrimaryTrackLoaded(cached, opt.Key, FormatSidecarSummary(opt, cached), silent: true);
                    return;
                }
                uint reqGen = BeginPrimaryRequest();
                resolvingSidecarPrimaryKey = opt.Key;
                resolveRoutine = StartCoroutine(LoadSidecarTrackRoutine(opt, forSecondary: false, sessionGeneration, reqGen, silent: true));
            }
            else if (activeTrackIsSidecarOverride || !string.IsNullOrEmpty(resolvingSidecarPrimaryKey))
            {
                // Restore original main Media3 native single-track path cleanly.
                BeginPrimaryRequest();
                activeBilibiliTrackIndex = -1;
                activeTrack = null;
                loadedPrimaryTrackKey = "";
                activeTrackIsSidecarOverride = false;
                activeCues.Clear();
                primaryTrackKey = defaultSidecarPrimaryKey;
                preferredPrimaryTrackKey = defaultSidecarPrimaryKey;
                nativeLiveCueText = player ? (player.CurrentNativeSubtitleText ?? "") : "";
                int sidecarCount = boundFeed?.sourceDescriptor?.ExternalSubtitles?.Count ?? 0;
                statusMessage = sidecarCount > 0 ? $"已加载外挂字幕 ({sidecarCount} 轨)" : "已加载外挂/内嵌字幕";
                currentCuePlan = null;
                previousCuePlan = null;
                InvalidateCueCache();
            }
        }

        public void SetPrimaryOffsetMs(int offsetMs)
        {
            int clamped = DualSubtitleRules.ClampOffsetMs(offsetMs);
            if (primaryOffsetMs == clamped) return;
            primaryOffsetMs = clamped;
            currentCuePlan = null;
            previousCuePlan = null;
            InvalidateCueCache();
            SyncSidecarPrimaryMode();
            Changed?.Invoke();
        }

        public void AdjustPrimaryOffsetMs(int deltaMs) =>
            SetPrimaryOffsetMs(DualSubtitleRules.StepOffsetMs(primaryOffsetMs, deltaMs));

        public void ResetPrimaryOffset() => SetPrimaryOffsetMs(0);

        public void SetSecondaryOffsetMs(int offsetMs)
        {
            int clamped = DualSubtitleRules.ClampOffsetMs(offsetMs);
            if (secondaryOffsetMs == clamped) return;
            secondaryOffsetMs = clamped;
            InvalidateCueCache();
            Changed?.Invoke();
        }

        public void AdjustSecondaryOffsetMs(int deltaMs) =>
            SetSecondaryOffsetMs(DualSubtitleRules.StepOffsetMs(secondaryOffsetMs, deltaMs));

        public void ResetSecondaryOffset() => SetSecondaryOffsetMs(0);

        /// <summary>
        /// Wave 1B persistence hook: restores per-video primary/secondary timing offsets
        /// and optional secondary track key cleanly for the currently bound video.
        /// </summary>
        public void ApplyPerVideoSubtitleSettings(int primaryOffset, int secondaryOffset, string secondaryKey)
        {
            int nextPrimary = DualSubtitleRules.ClampOffsetMs(primaryOffset);
            int nextSecondary = DualSubtitleRules.ClampOffsetMs(secondaryOffset);
            bool offsetChanged = nextPrimary != primaryOffsetMs || nextSecondary != secondaryOffsetMs;
            primaryOffsetMs = nextPrimary;
            secondaryOffsetMs = nextSecondary;
            if (offsetChanged)
            {
                currentCuePlan = null;
                previousCuePlan = null;
                InvalidateCueCache();
            }
            string normalizedSecondary = DualSubtitleRules.NormalizeTrackKey(secondaryKey);
            bool trackChanged = !string.Equals(SecondaryTrackKey, normalizedSecondary, StringComparison.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(normalizedSecondary))
            {
                ClearSecondaryTrack();
            }
            else
            {
                SelectSecondaryTrack(normalizedSecondary, silent: true);
            }
            SyncSidecarPrimaryMode();
            if (offsetChanged && !trackChanged) Changed?.Invoke();
        }

        public void ClearSecondaryTrack()
        {
            bool hadState = resolvingSecondary || secondaryTrack != null ||
                !string.IsNullOrEmpty(secondaryTrackKey) || !string.IsNullOrEmpty(pendingSecondaryTrackKey);
            BeginSecondaryRequest();
            secondaryTrack = null;
            secondaryCues.Clear();
            secondaryTrackKey = "";
            pendingSecondaryTrackKey = "";
            currentFrameHasSecondaryTrackText = false;
            InvalidateCueCache();
            SyncSidecarPrimaryMode();
            if (hadState) Changed?.Invoke();
        }

        public void SelectPrimaryTrack(string trackKey)
        {
            string normalized = DualSubtitleRules.NormalizeTrackKey(trackKey);
            if (string.IsNullOrEmpty(normalized)) return;
            var opt = FindTrackOption(normalized);
            if (opt == null) return;

            if (opt.SourceKind == "bilibili")
            {
                SelectBilibiliTrack(opt.SourceIndex);
                return;
            }

            if (opt.SourceKind == "sidecar")
            {
                if (!enabledPref)
                {
                    enabledPref = true;
                    SavePreferences();
#if ABPLAYER_PICO
                    offlineAsr?.OnGlobalSubtitlesEnabledChanged(true);
#endif
                }
                bool pickingCustom = !string.IsNullOrEmpty(defaultSidecarPrimaryKey) &&
                    !string.Equals(opt.Key, defaultSidecarPrimaryKey, StringComparison.OrdinalIgnoreCase);
                userPickedCustomSidecarPrimary = pickingCustom;

                var decision = DualSubtitleRules.SelectPrimary(primaryTrackKey, secondaryTrackKey, opt.Key);
                preferredPrimaryTrackKey = decision.PrimaryTrackKey;

                if (!userPickedCustomSidecarPrimary && !ShouldUseSidecarPrimaryCSharpTrack())
                {
#if ABPLAYER_PICO
                    bool wasOfflineAsr = activeTrackIsOfflineAsr || IsOfflineAsrActive;
                    activeTrackIsOfflineAsr = false;
                    ClearSavedPreAsrPrimary();
                    offlineAsr?.OnExternalPrimaryTrackSelected();
#endif
                    primaryTrackKey = decision.PrimaryTrackKey;
                    if (decision.SecondaryClearedDueToConflict)
                        ClearSecondaryTrack();
#if ABPLAYER_PICO
                    if (wasOfflineAsr)
                    {
                        BeginPrimaryRequest();
                        activeBilibiliTrackIndex = -1;
                        activeTrack = null;
                        loadedPrimaryTrackKey = "";
                        activeTrackIsSidecarOverride = false;
                        activeCues.Clear();
                        nativeLiveCueText = player ? (player.CurrentNativeSubtitleText ?? "") : "";
                        int sidecarCount = boundFeed?.sourceDescriptor?.ExternalSubtitles?.Count ?? 0;
                        statusMessage = sidecarCount > 0 ? $"已加载外挂字幕 ({sidecarCount} 轨)" : "已加载外挂/内嵌字幕";
                        currentCuePlan = null;
                        previousCuePlan = null;
                        InvalidateCueCache();
                    }
#endif
                    SyncSidecarPrimaryMode();
                    Changed?.Invoke();
                    return;
                }

                if (loadedTracksByKey.TryGetValue(opt.Key, out var cached) && cached != null && cached.Cues.Count > 0)
                {
                    BeginPrimaryRequest();
                    activeTrackIsSidecarOverride = true;
                    ApplyPrimaryTrackLoaded(cached, opt.Key, FormatSidecarSummary(opt, cached), silent: false);
                    return;
                }
#if ABPLAYER_PICO
                // Stop ASR BEFORE launching async sidecar load so a late first ASR cue cannot cancel resolveRoutine,
                // and restore the pre-ASR track cleanly so async failure never leaves zombie ASR cues (P1-B).
                if (activeTrackIsOfflineAsr)
                {
                    offlineAsr?.DisableOfflineAsr(restoreFallback: true);
                    userPickedCustomSidecarPrimary = pickingCustom;
                    preferredPrimaryTrackKey = decision.PrimaryTrackKey;
                }
                else if (IsOfflineAsrActive)
                {
                    offlineAsr?.OnExternalPrimaryTrackSelected();
                }
#endif
                uint reqGen = BeginPrimaryRequest();
                resolvingSidecarPrimaryKey = opt.Key;
                resolveRoutine = StartCoroutine(LoadSidecarTrackRoutine(opt, forSecondary: false, sessionGeneration, reqGen, silent: false));
            }
        }

        public void SelectSecondaryTrack(string trackKey, bool silent = false)
        {
            string normalized = DualSubtitleRules.NormalizeTrackKey(trackKey);
            if (string.IsNullOrEmpty(normalized))
            {
                ClearSecondaryTrack();
                return;
            }

            var decision = DualSubtitleRules.SelectSecondary(primaryTrackKey, secondaryTrackKey, normalized);
            if (decision.RejectedDuplicate)
            {
                if (!silent) feedbackSink?.Invoke("副字幕不能与主字幕相同");
                Changed?.Invoke();
                return;
            }

            var opt = FindTrackOption(normalized);
            if (opt == null)
            {
                // Defer application until track options finish resolving (e.g., PerVideoSettingsStore restore right after BindFeed).
                BeginSecondaryRequest();
                pendingSecondaryTrackKey = normalized;
                Changed?.Invoke();
                return;
            }

            if (string.Equals(secondaryTrackKey, opt.Key, StringComparison.OrdinalIgnoreCase) &&
                secondaryTrack != null && secondaryTrack.Cues.Count > 0)
            {
                BeginSecondaryRequest();
                pendingSecondaryTrackKey = "";
                if (!enabledPref && !silent) SetEnabled(true);
                SyncSidecarPrimaryMode();
                Changed?.Invoke();
                return;
            }

            pendingSecondaryTrackKey = "";
            if (!enabledPref && !silent)
            {
                enabledPref = true;
                SavePreferences();
#if ABPLAYER_PICO
                offlineAsr?.OnGlobalSubtitlesEnabledChanged(true);
#endif
            }

            if (loadedTracksByKey.TryGetValue(opt.Key, out var cached) && cached != null && cached.Cues.Count > 0)
            {
                BeginSecondaryRequest();
                ApplySecondaryTrackLoaded(cached, opt.Key, opt.Label, silent);
                SyncSidecarPrimaryMode();
                return;
            }

            uint reqGen = BeginSecondaryRequest();
            int gen = sessionGeneration;
            if (opt.SourceKind == "bilibili")
            {
                var bili = PlayerApp.GetNetworkManager()?.Catalog?.Bilibili;
                if (bili == null)
                {
                    if (!silent) feedbackSink?.Invoke("B站字幕客户端不可用");
                    Changed?.Invoke();
                    return;
                }
                secondaryResolveRoutine = StartCoroutine(DownloadBilibiliSecondaryTrackRoutine(bili, opt, gen, reqGen, silent));
            }
            else if (opt.SourceKind == "sidecar")
            {
                secondaryResolveRoutine = StartCoroutine(LoadSidecarTrackRoutine(opt, forSecondary: true, gen, reqGen, silent));
            }
        }

        /// <summary>Loads an in-memory secondary subtitle track directly (useful for verification and offline previews).</summary>
        public void LoadSecondaryTrackForTesting(SubtitleTrack track, string trackKey = "test:secondary")
        {
            BeginSecondaryRequest();
            pendingSecondaryTrackKey = "";
            if (track == null || track.Cues.Count == 0)
            {
                secondaryTrack = null;
                secondaryTrackKey = "";
                secondaryCues.Clear();
                currentFrameHasSecondaryTrackText = false;
            }
            else
            {
                string key = DualSubtitleRules.NormalizeTrackKey(trackKey);
                if (string.IsNullOrEmpty(key)) key = "test:secondary";
                var decision = DualSubtitleRules.SelectSecondary(primaryTrackKey, secondaryTrackKey, key);
                if (decision.RejectedDuplicate) return;
                secondaryTrack = track;
                secondaryTrackKey = decision.SecondaryTrackKey;
                loadedTracksByKey[secondaryTrackKey] = track;
            }
            InvalidateCueCache();
            SyncSidecarPrimaryMode();
            Changed?.Invoke();
        }

        void ApplyTextStyling()
        {
            float size = SizePx[sizeTier];
            if (primaryText) primaryText.fontSize = size;
            if (translationText) translationText.fontSize = Mathf.Round(size * 0.82f);
        }

        public string ComputeSourceUri(Feed feed)
        {
            if (feed == null) return "";
            if (feed.avmMovieId > 0)
            {
                int fileId = manager ? manager.CurrentFileId : 0;
                if (fileId <= 0 && feed.requestedPart > 0) fileId = feed.requestedPart;
                // Defer resolving until the AVM ticket exposes the real fileId instead of issuing bogus avm://movie/0 requests.
                if (fileId <= 0) return "";
                return CatalogMedia.AvmPartUri(feed.avmMovieId, fileId);
            }
            var media = manager && ReferenceEquals(feed, manager.CurrentPlayingFeed)
                ? manager.ResolvePartScopedMedia(feed.catalogMedia) : feed.catalogMedia;
            if (media != null && !string.IsNullOrEmpty(media.Uri))
                return media.Uri;
            return "";
        }

        internal void ResetPanoAnchor()
        {
            panoYawInitialized = false;
            lastPanoAvoidMode = 0;
            panoPitchSettling = false;
        }

        bool lastInPano, panoPitchSettling;
        int lastPanoAvoidMode;

        string ComputeBindingKey(Feed feed, string sourceUri)
        {
            if (feed == null) return "";
            int gen = manager ? manager.PlaybackSessionGeneration : 0;
            int deliveryId = feed.externalDeliveryId;
            string contentKey = feed.sourceDescriptor?.ContentKey ?? "";
            long cid = manager ? manager.CurrentPartCid : feed.bilibiliCid;
            int fileId = manager ? manager.CurrentFileId : feed.avmFileId;
            return $"{gen}|{deliveryId}|{contentKey}|{cid}|{fileId}|{sourceUri}|{feed.uuid ?? ""}";
        }

        bool TryGetBilibiliIdentity(Feed feed, out string bvid, out long aid, out long cid)
        {
            bvid = "";
            aid = 0L;
            cid = 0L;
            if (feed == null || feed.avmMovieId > 0 || feed.isExternalLaunch) return false;
            var desc = feed.sourceDescriptor;
            bool isBili = (desc != null && string.Equals(desc.Source, "bilibili", StringComparison.OrdinalIgnoreCase)) ||
                          (feed.catalogMedia != null && string.Equals(feed.catalogMedia.Source, "bilibili", StringComparison.OrdinalIgnoreCase));
            if (!isBili) return false;

            long activeMgrCid = manager ? manager.CurrentPartCid : 0L;
            if (desc != null)
            {
                bvid = desc.Bvid ?? "";
                aid = desc.Aid;
                cid = desc.Cid;
            }
            if (activeMgrCid > 0 && cid != activeMgrCid) cid = activeMgrCid;
            if (aid <= 0) aid = feed.bilibiliAid;
            if (cid <= 0) cid = feed.bilibiliCid;
            if (string.IsNullOrEmpty(bvid) && feed.catalogMedia != null)
                bvid = BilibiliClient.ExtractBvid(feed.catalogMedia.Uri);
            return cid > 0 && (!string.IsNullOrEmpty(bvid) || aid > 0);
        }

        public bool IsBindingFeed { get; private set; }

        public void BindFeed(Feed feed)
        {
            string nextUri = ComputeSourceUri(feed);
            string nextKey = ComputeBindingKey(feed, nextUri);
            if (feed == null && string.IsNullOrEmpty(currentBindingKey))
                return;
            if (feed != null && string.Equals(nextKey, currentBindingKey, StringComparison.Ordinal))
                return;

            IsBindingFeed = true;
            try
            {
                BindFeedCore(feed, nextUri, nextKey);
            }
            finally
            {
                IsBindingFeed = false;
            }
            if (feed != null)
                PlaybackControlsController.Instance?.RestoreSubtitleSettingsForBoundFeed(this);
        }

        void BindFeedCore(Feed feed, string nextUri, string nextKey)
        {

            CancelActiveRoutines();
            sessionGeneration++;
            boundFeed = feed;
            currentSourceUri = nextUri;
            currentBindingKey = nextKey;
            boundBiliBvid = "";
            boundBiliAid = 0L;
            boundBiliCid = 0L;
            availableBilibiliTracks.Clear();
            bilibiliTrackKeys.Clear();
            activeBilibiliTrackIndex = -1;
            availableTrackOptions.Clear();
            loadedTracksByKey.Clear();
            primaryTrackKey = "";
            preferredPrimaryTrackKey = "";
            loadedPrimaryTrackKey = "";
            defaultSidecarPrimaryKey = "";
            resolvingSidecarPrimaryKey = "";
            userPickedCustomSidecarPrimary = false;
            activeTrackIsSidecarOverride = false;
#if ABPLAYER_PICO
            activeTrackIsOfflineAsr = false;
            ClearSavedPreAsrPrimary();
#endif
            secondaryTrackKey = "";
            pendingSecondaryTrackKey = "";
            primaryOffsetMs = 0;
            secondaryOffsetMs = 0;
            activeTrack = null;
            secondaryTrack = null;
            activeCues.Clear();
            secondaryCues.Clear();
            nativeLiveCueText = "";
            hasNativeSubtitle = false;
            currentCuePlan = null;
            previousCuePlan = null;
            InvalidateCueCache();
            currentFrameIsDualRendered = false;
            currentFrameHasSecondaryTrackText = false;
            lastPtsMs = -1;
            ResetPanoAnchor();
            activeJobId = "";
            activeJobStatus = "";
            HideDisplay();

            if (feed == null)
            {
#if ABPLAYER_PICO
                offlineAsr?.BindMedia(null, "");
#endif
                statusMessage = "等待播放视频";
                Changed?.Invoke();
                return;
            }

            RebuildAvailableTrackOptions(applyPending: false);

            int sidecarCount = feed.sourceDescriptor?.ExternalSubtitles?.Count ?? 0;
            if (sidecarCount > 0 || (player && player.HasNativeSubtitleTrack))
            {
                hasNativeSubtitle = true;
                nativeLiveCueText = player ? (player.CurrentNativeSubtitleText ?? "") : "";
                statusMessage = sidecarCount > 0 ? $"已加载外挂字幕 ({sidecarCount} 轨)" : "已加载外挂/内嵌字幕";
                // Preserve exact main Media3 native single-track path by default; only materialize C# sidecar
                // when user enables a secondary track, non-zero offset, or switches to another sidecar track.
                if (availableTrackOptions.Count > 0 && availableTrackOptions[0].SourceKind == "sidecar")
                {
                    defaultSidecarPrimaryKey = availableTrackOptions[0].Key;
                    primaryTrackKey = defaultSidecarPrimaryKey;
                    preferredPrimaryTrackKey = defaultSidecarPrimaryKey;
                }
#if ABPLAYER_PICO
                offlineAsr?.BindMedia(feed, nextUri);
#endif
                Changed?.Invoke();
                return;
            }

            TryGetBilibiliIdentity(feed, out boundBiliBvid, out boundBiliAid, out boundBiliCid);

            if (!HasBilibiliIdentity && string.IsNullOrEmpty(currentSourceUri))
            {
                statusMessage = feed.avmMovieId > 0
                    ? "正在解析片源…"
                    : (feed.isExternalLaunch ? "当前外播未附带外挂字幕" : "当前片源不支持远程字幕检索");
#if ABPLAYER_PICO
                offlineAsr?.BindMedia(feed, nextUri);
#endif
                Changed?.Invoke();
                return;
            }

            if (!HasBilibiliIdentity && !CanUseRemoteSubtitles)
            {
                statusMessage = "未连接PC 3D 转换（仅支持外挂/内嵌字幕）";
#if ABPLAYER_PICO
                offlineAsr?.BindMedia(feed, nextUri);
#endif
                Changed?.Invoke();
                return;
            }

#if ABPLAYER_PICO
            offlineAsr?.BindMedia(feed, nextUri);
            if (offlineAsr != null && offlineAsr.IsActiveOrPending)
            {
                Changed?.Invoke();
                return;
            }
#endif
            if (enabledPref)
            {
                ResolveNow(silent: true);
            }
            else
            {
                statusMessage = "字幕已关闭";
                Changed?.Invoke();
            }
        }

        /// <summary>Loads an in-memory subtitle track directly (useful for verification and offline previews).</summary>
        public void LoadTrackForTesting(SubtitleTrack track, string label = "已加载测试字幕")
        {
            CancelActiveRoutines();
            sessionGeneration++;
            activeBilibiliTrackIndex = -1;
            activeTrack = track;
            activeTrackIsSidecarOverride = false;
            primaryTrackKey = track != null ? (!string.IsNullOrEmpty(track.Id) ? "test:" + track.Id : "test:primary") : "";
            preferredPrimaryTrackKey = primaryTrackKey;
            loadedPrimaryTrackKey = primaryTrackKey;
            var resolved = DualSubtitleRules.ResolveSelection(primaryTrackKey, secondaryTrackKey);
            if (resolved.SecondaryClearedDueToConflict)
            {
                BeginSecondaryRequest();
                secondaryTrack = null;
                secondaryTrackKey = "";
                secondaryCues.Clear();
                currentFrameHasSecondaryTrackText = false;
            }
            activeCues.Clear();
            currentCuePlan = null;
            previousCuePlan = null;
            InvalidateCueCache();
            lastPtsMs = -1;
            statusMessage = label ?? "";
            Changed?.Invoke();
        }

        public void ResolveNow(bool silent = false)
        {
            if (HasBilibiliIdentity)
            {
                var bili = PlayerApp.GetNetworkManager()?.Catalog?.Bilibili;
                if (bili != null)
                {
                    uint reqGen = BeginPrimaryRequest();
                    int biliGen = sessionGeneration;
                    resolveRoutine = StartCoroutine(ResolveBilibiliThenFallbackRoutine(bili, biliGen, reqGen, silent));
                    return;
                }
            }
            if (string.IsNullOrEmpty(currentSourceUri))
            {
                statusMessage = "当前片源不支持远程字幕检索";
                if (!silent) feedbackSink?.Invoke(statusMessage);
                Changed?.Invoke();
                return;
            }
            if (!CanUseRemoteSubtitles)
            {
                statusMessage = "PC 3D 转换未连接";
                if (!silent) feedbackSink?.Invoke(statusMessage);
                Changed?.Invoke();
                return;
            }
            var spatial = PlayerApp.GetNetworkManager()?.Catalog?.Spatial;
            if (spatial == null)
            {
                statusMessage = "PC 3D 转换未连接";
                if (!silent) feedbackSink?.Invoke(statusMessage);
                Changed?.Invoke();
                return;
            }
            uint spatialReqGen = BeginPrimaryRequest();
            int gen = sessionGeneration;
            resolveRoutine = StartCoroutine(ResolveRoutine(spatial, currentSourceUri, gen, spatialReqGen, silent));
        }

        public void SelectBilibiliTrack(int index)
        {
            if (index < 0 || index >= availableBilibiliTracks.Count) return;
            var option = availableBilibiliTracks[index];
            string key = GetBilibiliTrackKey(index);
            if (index == activeBilibiliTrackIndex && activeTrack != null && activeTrack.Cues.Count > 0)
            {
#if ABPLAYER_PICO
                if (activeTrackIsOfflineAsr || IsOfflineAsrActive)
                {
                    activeTrackIsOfflineAsr = false;
                    ClearSavedPreAsrPrimary();
                    offlineAsr?.OnExternalPrimaryTrackSelected();
                }
#endif
                BeginPrimaryRequest();
                if (!enabledPref) SetEnabled(true);
                return;
            }
            if (!enabledPref)
            {
                enabledPref = true;
                SavePreferences();
#if ABPLAYER_PICO
                offlineAsr?.OnGlobalSubtitlesEnabledChanged(true);
#endif
            }
            if (loadedTracksByKey.TryGetValue(key, out var cached) && cached != null && cached.Cues.Count > 0)
            {
                BeginPrimaryRequest();
                activeBilibiliTrackIndex = index;
                activeTrackIsSidecarOverride = false;
                string optLabel = !string.IsNullOrWhiteSpace(option.Label) ? option.Label.Trim() : LanguageLabel(option.Language);
                string kind = option.IsAi ? "B站 AI 字幕" : "B站官方字幕";
                ApplyPrimaryTrackLoaded(cached, key, $"已加载 · {optLabel}（{kind} · {cached.Cues.Count} 句）", silent: false, "已加载字幕：" + optLabel, isBilibiliPrimary: true);
                return;
            }
            var bili = PlayerApp.GetNetworkManager()?.Catalog?.Bilibili;
            if (bili == null) return;
#if ABPLAYER_PICO
            // Stop ASR BEFORE launching async Bilibili download so a late first ASR cue cannot cancel resolveRoutine,
            // and restore pre-ASR primary track cleanly so download failure never leaves zombie ASR cues (P1-B).
            if (activeTrackIsOfflineAsr)
                offlineAsr?.DisableOfflineAsr(restoreFallback: true);
            else if (IsOfflineAsrActive)
                offlineAsr?.OnExternalPrimaryTrackSelected();
#endif
            uint reqGen = BeginPrimaryRequest();
            int gen = sessionGeneration;
            resolveRoutine = StartCoroutine(DownloadBilibiliTrackRoutine(bili, index, gen, reqGen, silent: false));
        }

        static int BilibiliLanguagePriority(PlaybackSubtitleOption opt)
        {
            if (opt == null) return 999;
            string lan = (opt.Language ?? "").Trim().ToLowerInvariant();
            if (!opt.IsAi)
            {
                if (lan == "zh-cn" || lan == "zh-hans" || lan == "zh") return 0;
                if (lan.StartsWith("zh", StringComparison.Ordinal)) return 1;
                if (lan == "en" || lan.StartsWith("en-", StringComparison.Ordinal)) return 3;
                if (lan == "ja" || lan.StartsWith("ja-", StringComparison.Ordinal) || lan == "jp") return 5;
                return 6;
            }
            if (lan == "ai-zh" || lan.Contains("zh")) return 2;
            if (lan == "ai-en" || lan.Contains("en")) return 4;
            return 7;
        }

        static int PickPreferredBilibiliSubtitleIndex(IReadOnlyList<PlaybackSubtitleOption> tracks)
        {
            if (tracks == null || tracks.Count == 0) return -1;
            int bestIdx = 0;
            int bestScore = BilibiliLanguagePriority(tracks[0]);
            for (int i = 1; i < tracks.Count; i++)
            {
                int score = BilibiliLanguagePriority(tracks[i]);
                if (score < bestScore)
                {
                    bestScore = score;
                    bestIdx = i;
                }
            }
            return bestIdx;
        }

        IEnumerator ResolveBilibiliThenFallbackRoutine(BilibiliClient bili, int gen, uint reqGen, bool silent)
        {
            resolving = true;
            statusMessage = "正在获取 B站字幕…";
            Changed?.Invoke();

            List<PlaybackSubtitleOption> tracks = null;
            var preloaded = boundFeed?.sourceDescriptor?.PlatformSubtitles;
            if (silent && preloaded != null && preloaded.Count > 0)
            {
                tracks = new List<PlaybackSubtitleOption>(preloaded);
            }
            else
            {
                yield return bili.FetchPlayerSubtitles(boundBiliBvid, boundBiliAid, boundBiliCid, list => tracks = list);
                if (gen != sessionGeneration || reqGen != primaryRequestGen) yield break;
            }

            // Invalidate any in-flight Bilibili secondary download and positional bili:* cache keys before rebuilding list.
            BeginSecondaryRequest();
            var staleBiliKeys = new List<string>();
            foreach (var kv in loadedTracksByKey)
            {
                if (kv.Key != null && kv.Key.StartsWith("bili:", StringComparison.OrdinalIgnoreCase))
                    staleBiliKeys.Add(kv.Key);
            }
            for (int i = 0; i < staleBiliKeys.Count; i++)
                loadedTracksByKey.Remove(staleBiliKeys[i]);

            availableBilibiliTracks.Clear();
            bilibiliTrackKeys.Clear();
            activeBilibiliTrackIndex = -1;
            if (tracks != null && tracks.Count > 0)
            {
                for (int i = 0; i < tracks.Count; i++)
                {
                    if (tracks[i] != null && !string.IsNullOrWhiteSpace(tracks[i].Url))
                        availableBilibiliTracks.Add(tracks[i]);
                }
                availableBilibiliTracks.Sort((a, b) => BilibiliLanguagePriority(a).CompareTo(BilibiliLanguagePriority(b)));
                if (boundFeed?.sourceDescriptor?.PlatformSubtitles != null)
                {
                    boundFeed.sourceDescriptor.PlatformSubtitles.Clear();
                    boundFeed.sourceDescriptor.PlatformSubtitles.AddRange(availableBilibiliTracks);
                }
            }
            RebuildAvailableTrackOptions(applyPending: availableBilibiliTracks.Count == 0);

            if (availableBilibiliTracks.Count > 0)
            {
                int bestIdx = PickPreferredBilibiliSubtitleIndex(availableBilibiliTracks);
                if (bestIdx >= 0)
                {
                    yield return DownloadBilibiliTrackRoutine(bili, bestIdx, gen, reqGen, silent);
                    if (gen != sessionGeneration || reqGen != primaryRequestGen) yield break;
                    if (activeTrack != null && activeTrack.Cues.Count > 0)
                        yield break;
                }
            }

            // Fall back to PC Spatial server only when no on-device Bilibili track succeeded and Spatial is online.
            if (CanUseRemoteSubtitles && !string.IsNullOrEmpty(currentSourceUri))
            {
                var spatial = PlayerApp.GetNetworkManager()?.Catalog?.Spatial;
                if (spatial != null)
                {
                    yield return ResolveRoutine(spatial, currentSourceUri, gen, reqGen, silent);
                    yield break;
                }
            }

            resolving = false;
            statusMessage = !bili.LoggedIn
                ? "未获取到 B站字幕（扫码登录可获取 AI/多语字幕）"
                : "该 B站视频暂无官方或 AI 字幕";
            if (!silent) feedbackSink?.Invoke(statusMessage);
            Changed?.Invoke();
        }

        IEnumerator DownloadBilibiliTrackRoutine(BilibiliClient bili, int index, int gen, uint reqGen, bool silent)
        {
            if (index < 0 || index >= availableBilibiliTracks.Count)
            {
                if (gen == sessionGeneration && reqGen == primaryRequestGen)
                {
                    resolving = false;
                    Changed?.Invoke();
                }
                yield break;
            }

            var option = availableBilibiliTracks[index];
            string capturedKey = GetBilibiliTrackKey(index);
            resolving = true;
            statusMessage = "正在加载 B站字幕…";
            Changed?.Invoke();

            SubtitleTrack track = null;
            string error = null;
            yield return bili.DownloadBilibiliSubtitleTrack(option, (t, e) => { track = t; error = e; });
            if (gen != sessionGeneration || reqGen != primaryRequestGen) yield break;

            resolving = false;
            if (track == null || track.Cues.Count == 0)
            {
                statusMessage = string.IsNullOrEmpty(error) ? "B站字幕下载失败" : error;
                if (!silent) feedbackSink?.Invoke(statusMessage);
                Changed?.Invoke();
                yield break;
            }

            activeBilibiliTrackIndex = index;
            activeTrackIsSidecarOverride = false;
            loadedTracksByKey[capturedKey] = track;
            string optLabel = !string.IsNullOrWhiteSpace(option.Label) ? option.Label.Trim() : LanguageLabel(option.Language);
            string kind = option.IsAi ? "B站 AI 字幕" : "B站官方字幕";
            ApplyPrimaryTrackLoaded(track, capturedKey, $"已加载 · {optLabel}（{kind} · {track.Cues.Count} 句）", silent, "已加载字幕：" + optLabel, isBilibiliPrimary: true);
        }

        string GetBilibiliTrackKey(int index)
        {
            if (index >= 0 && index < bilibiliTrackKeys.Count && !string.IsNullOrEmpty(bilibiliTrackKeys[index]))
                return bilibiliTrackKeys[index];
            if (index >= 0 && index < availableBilibiliTracks.Count)
            {
                var opt = availableBilibiliTracks[index];
                return DualSubtitleRules.BuildBilibiliTrackKey(opt?.Id, opt?.Language, index);
            }
            return "";
        }

        void ApplyPrimaryTrackLoaded(SubtitleTrack track, string trackKey, string summary, bool silent, string toast = null, bool isBilibiliPrimary = false)
        {
#if ABPLAYER_PICO
            if (!string.Equals(trackKey, "asr:offline", StringComparison.OrdinalIgnoreCase) &&
                (activeTrackIsOfflineAsr || IsOfflineAsrActive))
            {
                activeTrackIsOfflineAsr = false;
                ClearSavedPreAsrPrimary();
                offlineAsr?.OnExternalPrimaryTrackSelected();
            }
#endif
            if (!isBilibiliPrimary) activeBilibiliTrackIndex = -1;
            activeTrack = track;
            var decision = DualSubtitleRules.SelectPrimary(primaryTrackKey, secondaryTrackKey, trackKey);
            primaryTrackKey = decision.PrimaryTrackKey;
            preferredPrimaryTrackKey = decision.PrimaryTrackKey;
            loadedPrimaryTrackKey = decision.PrimaryTrackKey;
            if (decision.SecondaryClearedDueToConflict)
            {
                BeginSecondaryRequest();
                secondaryTrack = null;
                secondaryTrackKey = "";
                secondaryCues.Clear();
                currentFrameHasSecondaryTrackText = false;
            }
            currentCuePlan = null;
            previousCuePlan = null;
            InvalidateCueCache();
            statusMessage = summary ?? "";
            if (!silent && !string.IsNullOrEmpty(toast)) feedbackSink?.Invoke(toast);
            TryApplyPendingSecondaryTrack();
            Changed?.Invoke();
        }

        void ApplySecondaryTrackLoaded(SubtitleTrack track, string trackKey, string label, bool silent)
        {
            var decision = DualSubtitleRules.SelectSecondary(primaryTrackKey, secondaryTrackKey, trackKey);
            if (decision.RejectedDuplicate)
            {
                if (!silent) feedbackSink?.Invoke("副字幕不能与主字幕相同");
                Changed?.Invoke();
                return;
            }
            secondaryTrack = track;
            secondaryTrackKey = decision.SecondaryTrackKey;
            pendingSecondaryTrackKey = "";
            InvalidateCueCache();
            if (!silent)
            {
                string display = string.IsNullOrWhiteSpace(label) ? LanguageLabel(track.Language) : label.Trim();
                feedbackSink?.Invoke("已开启副字幕：" + display);
            }
            Changed?.Invoke();
        }

        void RebuildAvailableTrackOptions(bool applyPending = true)
        {
            availableTrackOptions.Clear();
            bilibiliTrackKeys.Clear();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < availableBilibiliTracks.Count; i++)
            {
                var opt = availableBilibiliTracks[i];
                if (opt == null || string.IsNullOrWhiteSpace(opt.Url))
                {
                    bilibiliTrackKeys.Add("");
                    continue;
                }
                string key = DualSubtitleRules.BuildBilibiliTrackKey(opt.Id, opt.Language, i);
                if (!seen.Add(key)) key = key + "#" + i;
                bilibiliTrackKeys.Add(key);
                string label = !string.IsNullOrWhiteSpace(opt.Label) ? opt.Label.Trim() : LanguageLabel(opt.Language);
                availableTrackOptions.Add(new SubtitleTrackOption
                {
                    Key = key,
                    Label = label,
                    Language = opt.Language ?? "",
                    SourceKind = "bilibili",
                    SourceIndex = i
                });
            }

            var externals = boundFeed?.sourceDescriptor?.ExternalSubtitles;
            if (externals != null)
            {
                for (int i = 0; i < externals.Count; i++)
                {
                    var spec = externals[i];
                    if (spec == null || string.IsNullOrWhiteSpace(spec.Uri)) continue;
                    if (DeviceFolderRules.IsContentUri(spec.Uri)) continue;
                    if (!DualSubtitleRules.IsSupportedTextSubtitle(spec.Uri, spec.MimeType)) continue;
                    string key = DualSubtitleRules.BuildExternalTrackKey(spec.Uri, spec.Label, spec.Language, i);
                    if (!seen.Add(key)) key = key + "#" + i;
                    string label = FormatExternalTrackLabel(spec, i);
                    availableTrackOptions.Add(new SubtitleTrackOption
                    {
                        Key = key,
                        Label = label,
                        Language = spec.Language ?? "",
                        SourceKind = "sidecar",
                        SourceIndex = i
                    });
                }
            }

            if (applyPending) TryApplyPendingSecondaryTrack();
        }

        void TryApplyPendingSecondaryTrack()
        {
            if (string.IsNullOrEmpty(pendingSecondaryTrackKey)) return;
            var opt = FindTrackOption(pendingSecondaryTrackKey);
            if (opt == null) return;
            string pending = pendingSecondaryTrackKey;
            pendingSecondaryTrackKey = "";
            SelectSecondaryTrack(pending, silent: true);
        }

        SubtitleTrackOption FindTrackOption(string trackKey)
        {
            if (string.IsNullOrEmpty(trackKey)) return null;
            for (int i = 0; i < availableTrackOptions.Count; i++)
            {
                if (string.Equals(availableTrackOptions[i].Key, trackKey, StringComparison.OrdinalIgnoreCase))
                    return availableTrackOptions[i];
            }
            return null;
        }

        static string FormatExternalTrackLabel(ExternalSubtitleSpec spec, int index)
        {
            if (!string.IsNullOrWhiteSpace(spec.Label)) return spec.Label.Trim();
            if (!string.IsNullOrWhiteSpace(spec.Language)) return LanguageLabel(spec.Language);
            string local = DeviceFolderRules.ExtractLocalFilePath(spec.Uri);
            if (!string.IsNullOrEmpty(local))
            {
                string stem = Path.GetFileNameWithoutExtension(local);
                if (!string.IsNullOrWhiteSpace(stem)) return stem;
            }
            return "外挂字幕 " + (index + 1);
        }

        static string FormatSidecarSummary(SubtitleTrackOption opt, SubtitleTrack track)
        {
            string label = opt != null && !string.IsNullOrWhiteSpace(opt.Label) ? opt.Label.Trim() : "外挂字幕";
            return $"已加载 · {label}（外挂字幕 · {track.Cues.Count} 句）";
        }

        string ResolveAuthorizedHeaderOrigin()
        {
            var desc = boundFeed?.sourceDescriptor;
            string scopeOrigin = desc?.VideoTrack?.HeaderScopeOrigin ?? "";
            if (string.IsNullOrWhiteSpace(scopeOrigin) && desc?.DurlSegments != null && desc.DurlSegments.Count > 0)
                scopeOrigin = desc.DurlSegments[0]?.HeaderScopeOrigin ?? "";

            string primaryVideoUrl = "";
            if (desc?.VideoTrack?.Urls != null)
            {
                for (int i = 0; i < desc.VideoTrack.Urls.Count; i++)
                {
                    string u = desc.VideoTrack.Urls[i];
                    if (!string.IsNullOrWhiteSpace(u) &&
                        (u.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                         u.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
                    {
                        primaryVideoUrl = u;
                        break;
                    }
                }
            }
            if (string.IsNullOrEmpty(primaryVideoUrl) && desc?.DurlSegments != null &&
                desc.DurlSegments.Count > 0 && desc.DurlSegments[0]?.Urls != null)
            {
                for (int i = 0; i < desc.DurlSegments[0].Urls.Count; i++)
                {
                    string u = desc.DurlSegments[0].Urls[i];
                    if (!string.IsNullOrWhiteSpace(u) &&
                        (u.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                         u.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
                    {
                        primaryVideoUrl = u;
                        break;
                    }
                }
            }
            return DualSubtitleRules.ResolveAuthorizedHeaderOrigin(scopeOrigin, primaryVideoUrl, boundFeed?.catalogMedia?.Uri ?? "");
        }

        IEnumerator DownloadBilibiliSecondaryTrackRoutine(BilibiliClient bili, SubtitleTrackOption option, int gen, uint reqGen, bool silent)
        {
            if (option == null || option.SourceIndex < 0 || option.SourceIndex >= availableBilibiliTracks.Count)
                yield break;

            string capturedKey = option.Key;
            string capturedLabel = option.Label;
            var capturedTrack = availableBilibiliTracks[option.SourceIndex];
            if (capturedTrack == null) yield break;

            resolvingSecondary = true;
            Changed?.Invoke();

            SubtitleTrack track = null;
            string error = null;
            yield return bili.DownloadBilibiliSubtitleTrack(capturedTrack, (t, e) => { track = t; error = e; });
            if (gen != sessionGeneration || reqGen != secondaryRequestGen) yield break;

            resolvingSecondary = false;
            if (track == null || track.Cues.Count == 0)
            {
                if (!silent) feedbackSink?.Invoke(string.IsNullOrEmpty(error) ? "副字幕下载失败" : error);
                Changed?.Invoke();
                yield break;
            }

            // Never re-index into the rebuilt Bilibili list by stale SourceIndex after a refresh;
            // verify the captured key still exists in current options or discard gracefully.
            var currentOpt = FindTrackOption(capturedKey);
            if (currentOpt == null)
            {
                Changed?.Invoke();
                yield break;
            }

            loadedTracksByKey[capturedKey] = track;
            ApplySecondaryTrackLoaded(track, capturedKey, !string.IsNullOrWhiteSpace(currentOpt.Label) ? currentOpt.Label : capturedLabel, silent);
            SyncSidecarPrimaryMode();
        }

        IEnumerator LoadSidecarTrackRoutine(SubtitleTrackOption option, bool forSecondary, int gen, uint reqGen, bool silent)
        {
            var externals = boundFeed?.sourceDescriptor?.ExternalSubtitles;
            if (option == null || externals == null || option.SourceIndex < 0 || option.SourceIndex >= externals.Count)
                yield break;

            var spec = externals[option.SourceIndex];
            if (spec == null || string.IsNullOrWhiteSpace(spec.Uri)) yield break;

            if (forSecondary) resolvingSecondary = true;
            else resolving = true;
            Changed?.Invoke();

            string rawText = null;
            string localPath = DeviceFolderRules.ExtractLocalFilePath(spec.Uri);
            if (!string.IsNullOrEmpty(localPath))
            {
                try
                {
                    if (File.Exists(localPath))
                    {
                        var info = new FileInfo(localPath);
                        if (info.Length > 0 && info.Length <= DualSubtitleRules.MaxSubtitleBytes)
                            rawText = DecodeSubtitleBytes(File.ReadAllBytes(localPath));
                    }
                }
                catch { }
            }
            else if (spec.Uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                     spec.Uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                using var req = UnityWebRequest.Get(spec.Uri);
                req.timeout = 10;
                string authorizedOrigin = ResolveAuthorizedHeaderOrigin();
                bool hasAuth = false;
                if (spec.Headers != null)
                {
                    foreach (var kv in spec.Headers)
                    {
                        if (string.IsNullOrWhiteSpace(kv.Key) || kv.Value == null) continue;
                        string headerKey = kv.Key.Trim();
                        if (PlaybackSourceDescriptor.IsForbiddenHeader(headerKey)) continue;
                        if (DualSubtitleRules.IsSensitiveSubtitleAuthHeader(headerKey)) hasAuth = true;
                        if (!DualSubtitleRules.ShouldAttachSubtitleHeader(spec.Uri, authorizedOrigin, headerKey)) continue;
                        req.SetRequestHeader(headerKey, kv.Value);
                    }
                }
                if (hasAuth) req.redirectLimit = 0;

                var op = req.SendWebRequest();
                bool exceeded = false;
                while (!op.isDone)
                {
                    if (req.downloadedBytes > (ulong)DualSubtitleRules.MaxSubtitleBytes)
                    {
                        exceeded = true;
                        req.Abort();
                        break;
                    }
                    yield return null;
                }
                bool staleAfterNet = gen != sessionGeneration || (forSecondary ? reqGen != secondaryRequestGen : reqGen != primaryRequestGen);
                if (staleAfterNet) yield break;

                if (!exceeded && req.downloadedBytes > (ulong)DualSubtitleRules.MaxSubtitleBytes)
                    exceeded = true;

                if (!exceeded && req.result == UnityWebRequest.Result.Success)
                {
                    byte[] data = req.downloadHandler?.data;
                    if (data != null && data.Length > 0 && data.Length <= DualSubtitleRules.MaxSubtitleBytes)
                        rawText = DecodeSubtitleBytes(data);
                }
            }

            bool stale = gen != sessionGeneration || (forSecondary ? reqGen != secondaryRequestGen : reqGen != primaryRequestGen);
            if (stale) yield break;

            if (forSecondary) resolvingSecondary = false;
            else
            {
                resolving = false;
                resolvingSidecarPrimaryKey = "";
            }

            string hint = !string.IsNullOrWhiteSpace(spec.MimeType) ? spec.MimeType : spec.Uri;
            var track = !string.IsNullOrEmpty(rawText)
                ? SubtitleTrack.FromText(rawText, hint, id: "", sourceId: option.Key, kind: "sidecar", language: spec.Language, label: option.Label)
                : null;

            if (track == null || track.Cues.Count == 0)
            {
                if (!forSecondary)
                {
                    preferredPrimaryTrackKey = primaryTrackKey;
                    userPickedCustomSidecarPrimary = !string.IsNullOrEmpty(defaultSidecarPrimaryKey) &&
                        !string.IsNullOrEmpty(primaryTrackKey) &&
                        !string.Equals(primaryTrackKey, defaultSidecarPrimaryKey, StringComparison.OrdinalIgnoreCase);
                }
                if (!silent) feedbackSink?.Invoke(forSecondary ? "副字幕加载失败" : "外挂字幕解析失败");
                Changed?.Invoke();
                yield break;
            }

            loadedTracksByKey[option.Key] = track;
            if (forSecondary)
            {
                ApplySecondaryTrackLoaded(track, option.Key, option.Label, silent);
                SyncSidecarPrimaryMode();
            }
            else
            {
                activeTrackIsSidecarOverride = true;
                ApplyPrimaryTrackLoaded(track, option.Key, FormatSidecarSummary(option, track), silent, "已加载字幕：" + option.Label);
            }
        }

        static string DecodeSubtitleBytes(byte[] data)
        {
            if (data == null || data.Length == 0) return "";
            if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF)
                return Encoding.UTF8.GetString(data, 3, data.Length - 3);
            if (data.Length >= 2 && data[0] == 0xFF && data[1] == 0xFE)
                return Encoding.Unicode.GetString(data, 2, data.Length - 2);
            if (data.Length >= 2 && data[0] == 0xFE && data[1] == 0xFF)
                return Encoding.BigEndianUnicode.GetString(data, 2, data.Length - 2);
            return Encoding.UTF8.GetString(data);
        }

        IEnumerator ResolveRoutine(SpatialClient spatial, string uri, int gen, uint reqGen, bool silent)
        {
            resolving = true;
            statusMessage = "正在获取字幕…";
            Changed?.Invoke();

            JObject resp = null;
            long code = 0;
            yield return spatial.ResolveSubtitles(uri, DefaultPreferredLanguages, (json, status) => { resp = json; code = status; });
            if (gen != sessionGeneration || reqGen != primaryRequestGen) yield break;

            if (resp == null)
            {
                resolving = false;
                statusMessage = DescribeHttpError(code, forTranscription: false, forTranslation: false);
                if (!silent) feedbackSink?.Invoke(statusMessage);
                Changed?.Invoke();
                yield break;
            }

            string st = (string)resp["status"] ?? "";
            var trackDesc = resp["track"] as JObject;
            string jsonUrl = (string)trackDesc?["json_url"] ?? "";
            if (st == "ready" && !string.IsNullOrEmpty(jsonUrl))
            {
                yield return DownloadTrack(spatial, jsonUrl, (string)trackDesc?["vtt_url"] ?? "", gen, reqGen, silent);
                if (gen != sessionGeneration || reqGen != primaryRequestGen) yield break;
                resolving = false;
                Changed?.Invoke();
                yield break;
            }

            resolving = false;
            statusMessage = st switch
            {
                "no_speech" => "该视频未检测到有效语音",
                "login_required" => "B站官方字幕需先在设置扫码登录，或使用 AI 转写",
                _ => "未发现内嵌/外挂字幕，可点击「AI 语音转写」"
            };
            if (!silent) feedbackSink?.Invoke(statusMessage);
            Changed?.Invoke();
        }

        IEnumerator DownloadTrack(SpatialClient spatial, string jsonUrl, string vttUrl, int gen, uint reqGen, bool silent)
        {
            JObject trackJson = null;
            long code = 0;
            yield return spatial.GetSubtitleTrack(jsonUrl, (json, status) => { trackJson = json; code = status; });
            if (gen != sessionGeneration || reqGen != primaryRequestGen) yield break;
            if (trackJson == null)
            {
                statusMessage = "字幕时间轴下载失败 (" + code + ")";
                if (!silent) feedbackSink?.Invoke(statusMessage);
                yield break;
            }

            var parsed = SubtitleTrack.FromJson(trackJson, jsonUrl, vttUrl);
            if (parsed == null || parsed.Cues.Count == 0)
            {
                activeTrack = null;
                statusMessage = "字幕轨为空";
                if (!silent) feedbackSink?.Invoke(statusMessage);
                yield break;
            }

            activeTrackIsSidecarOverride = false;
            string spatialKey = "spatial:" + (!string.IsNullOrEmpty(parsed.Id) ? parsed.Id : parsed.Language);
            loadedTracksByKey[spatialKey] = parsed;
            ApplyPrimaryTrackLoaded(parsed, spatialKey, FormatTrackSummary(parsed), silent, "已加载字幕：" + LanguageLabel(parsed.Language));
        }

        public void StartTranscription(string language = null)
        {
            if (string.IsNullOrEmpty(currentSourceUri) || (boundFeed != null && (boundFeed.isExternalLaunch ||
                RemoteMediaRules.IsRemoteMediaSource(boundFeed.catalogMedia?.Source) ||
                boundFeed.catalogMedia?.Source == DeviceFolderRules.SourceId)))
            {
                statusMessage = "当前片源不支持 AI 语音转写";
                feedbackSink?.Invoke(statusMessage);
                Changed?.Invoke();
                return;
            }
            if (!CanUseRemoteSubtitles)
            {
                statusMessage = "PC 3D 转换未连接";
                feedbackSink?.Invoke(statusMessage);
                Changed?.Invoke();
                return;
            }
            var spatial = PlayerApp.GetNetworkManager()?.Catalog?.Spatial;
            if (spatial == null)
            {
                statusMessage = "PC 3D 转换未连接";
                feedbackSink?.Invoke(statusMessage);
                Changed?.Invoke();
                return;
            }
            if (pollRoutine != null) StopCoroutine(pollRoutine);
            int gen = sessionGeneration;
            uint submitPrimaryGen = primaryRequestGen;
            pollRoutine = StartCoroutine(TranscribeRoutine(spatial, currentSourceUri, language, gen, submitPrimaryGen));
        }

        IEnumerator TranscribeRoutine(SpatialClient spatial, string uri, string language, int gen, uint submitPrimaryGen)
        {
            submittingTranscription = true;
            statusMessage = "正在提交 AI 语音转写…";
            activeJobStatus = "preparing";
            Changed?.Invoke();

            JObject resp = null;
            long code = 0;
            yield return spatial.StartSubtitleTranscription(uri, DefaultPreferredLanguages, language, (json, status) => { resp = json; code = status; });
            submittingTranscription = false;
            if (gen != sessionGeneration) yield break;

            if (resp == null || string.IsNullOrEmpty((string)resp["id"]))
            {
                activeJobId = "";
                activeJobStatus = "";
                statusMessage = DescribeHttpError(code, forTranscription: true, forTranslation: false);
                feedbackSink?.Invoke(statusMessage);
                Changed?.Invoke();
                yield break;
            }

            activeJobId = (string)resp["id"];
            activeJobStatus = (string)resp["status"] ?? "preparing";
            statusMessage = DescribeJobStatus(activeJobStatus);
            Changed?.Invoke();

            while (gen == sessionGeneration && !string.IsNullOrEmpty(activeJobId))
            {
                if (activeJobStatus == "ready" && resp?["track"] is JObject readyTrack && !string.IsNullOrEmpty((string)readyTrack["json_url"]))
                {
                    activeJobId = "";
                    activeJobStatus = "";
                    if (primaryRequestGen != submitPrimaryGen)
                    {
                        // User manually selected another primary track while transcription was running; do not overwrite it.
                        Changed?.Invoke();
                        yield break;
                    }
                    yield return DownloadTrack(spatial, (string)readyTrack["json_url"], (string)readyTrack["vtt_url"] ?? "", gen, submitPrimaryGen, silent: false);
                    Changed?.Invoke();
                    yield break;
                }
                if (activeJobStatus is "no_speech" or "cancelled" or "error" or "interrupted")
                {
                    string errMsg = (string)resp?["error"]?["message"] ?? "";
                    activeJobId = "";
                    statusMessage = activeJobStatus switch
                    {
                        "no_speech" => "转写完成，但未检测到语音",
                        "cancelled" => "已取消语音转写",
                        "interrupted" => "语音转写已中断，可重试",
                        _ => string.IsNullOrEmpty(errMsg) ? "AI 语音转写失败" : "转写失败：" + errMsg
                    };
                    activeJobStatus = "";
                    feedbackSink?.Invoke(statusMessage);
                    Changed?.Invoke();
                    yield break;
                }

                yield return new WaitForSecondsRealtime(1.2f);
                if (gen != sessionGeneration || string.IsNullOrEmpty(activeJobId)) yield break;

                resp = null;
                code = 0;
                yield return spatial.GetSubtitleTranscription(activeJobId, (json, status) => { resp = json; code = status; });
                if (gen != sessionGeneration) yield break;
                if (resp == null)
                {
                    activeJobId = "";
                    activeJobStatus = "";
                    statusMessage = "转写状态查询失败 (" + code + ")";
                    feedbackSink?.Invoke(statusMessage);
                    Changed?.Invoke();
                    yield break;
                }
                activeJobStatus = (string)resp["status"] ?? activeJobStatus;
                statusMessage = DescribeJobStatus(activeJobStatus);
                Changed?.Invoke();
            }
        }

        public void CancelTranscription()
        {
            if (string.IsNullOrEmpty(activeJobId) && !submittingTranscription) return;
            string jobToCancel = activeJobId;
            submittingTranscription = false;
            activeJobId = "";
            activeJobStatus = "";
            if (pollRoutine != null) { StopCoroutine(pollRoutine); pollRoutine = null; }
            statusMessage = "已取消语音转写";
            Changed?.Invoke();
            if (!string.IsNullOrEmpty(jobToCancel))
            {
                var spatial = PlayerApp.GetNetworkManager()?.Catalog?.Spatial;
                if (spatial != null) StartCoroutine(spatial.CancelSubtitleTranscription(jobToCancel, (_, __) => { }));
            }
        }

        public void RequestTranslation(string targetLanguage = "zh-Hans")
        {
            var reason = TranslationUnavailableReason;
            if (translating || !string.IsNullOrEmpty(reason))
            {
                if (!translating) feedbackSink?.Invoke(reason);
                return;
            }
            var spatial = PlayerApp.GetNetworkManager()?.Catalog?.Spatial;
            if (spatial == null) return;
            if (translateRoutine != null) StopCoroutine(translateRoutine);
            int gen = sessionGeneration;
            uint reqGen = primaryRequestGen;
            translateRoutine = StartCoroutine(TranslateRoutine(spatial, activeTrack.Id, targetLanguage, gen, reqGen));
        }

        IEnumerator TranslateRoutine(SpatialClient spatial, string trackId, string targetLanguage, int gen, uint reqGen)
        {
            translating = true;
            statusMessage = "正在生成双语字幕…";
            Changed?.Invoke();

            JObject resp = null;
            long code = 0;
            yield return spatial.TranslateSubtitleTrack(trackId, targetLanguage, (json, status) => { resp = json; code = status; });
            if (gen != sessionGeneration || reqGen != primaryRequestGen)
            {
                if (gen == sessionGeneration) translating = false;
                yield break;
            }

            if (resp == null || string.IsNullOrEmpty((string)resp["json_url"]))
            {
                translating = false;
                statusMessage = DescribeHttpError(code, forTranscription: false, forTranslation: true);
                feedbackSink?.Invoke(statusMessage);
                Changed?.Invoke();
                yield break;
            }

            yield return DownloadTrack(spatial, (string)resp["json_url"], (string)resp["vtt_url"] ?? "", gen, reqGen, silent: false);
            translating = false;
            Changed?.Invoke();
        }

        void CancelActiveRoutines()
        {
            BeginPrimaryRequest();
            BeginSecondaryRequest();
            if (pollRoutine != null) { StopCoroutine(pollRoutine); pollRoutine = null; }
            if (translateRoutine != null) { StopCoroutine(translateRoutine); translateRoutine = null; }
            translating = false;
            submittingTranscription = false;
        }

        void HideDisplay()
        {
            hasSmoothedBelowYNorm = false;
            if (plateRect && plateRect.gameObject.activeSelf)
                plateRect.gameObject.SetActive(false);
            if (displayRoot && displayRoot.gameObject.activeSelf)
                displayRoot.gameObject.SetActive(false);
        }

        // Keep displayRoot active during inter-cue gaps while a subtitle track is playing so
        // SharedOVROverlayCanvas hides its compositor layer without tearing down and recreating
        // the native Vulkan swapchain on every sentence.
        void HideCueVisuals()
        {
            if (plateRect && plateRect.gameObject.activeSelf)
                plateRect.gameObject.SetActive(false);
        }

        void LateUpdate()
        {
#if ABPLAYER_PICO
            if (offlineAsr != null)
            {
                long clockMs = player ? Math.Max(0L, player.EffectivePositionMs) : 0L;
                bool playing = player && player.IsPlaying.Value;
                offlineAsr.Tick(Time.realtimeSinceStartupAsDouble, clockMs, playing);
            }
#endif
            if (!displayRoot) return;
            bool videoVisible = player && player.HasFrame && !VirtualEnvironmentManager.ScreenHiddenForTransition &&
                !Relighted.GetNotInFeedOrJustSwitchedToAFeedButNoVideoPlaying();
            bool hasTrackCues = activeTrack != null && activeTrack.Cues.Count > 0;
            bool hasSecondaryTrackCues = secondaryTrack != null && secondaryTrack.Cues.Count > 0;
            bool hasNativeCue = !hasTrackCues && !string.IsNullOrEmpty(nativeLiveCueText);
            if (!enabledPref || !videoVisible || (!hasTrackCues && !hasSecondaryTrackCues && !hasNativeCue))
            {
                HideDisplay();
                return;
            }

            var uiCtrl = PlayerApp.GetUIController();
            if (ScreenCurvatureRules.ShouldHideSubtitlesForModalOverlay(
                    CatalogHomeView.Instance?.Drawer?.IsOpen == true,
                    EnvironmentDockButton.Instance?.IsPopupOpen == true,
                    LoungeMusicDockButton.Instance?.IsPopupOpen == true,
                    uiCtrl && (uiCtrl.IsPhotoViewing || uiCtrl.IsComicViewing)))
            {
                hasSmoothedBelowYNorm = false;
                HideCueVisuals();
                return;
            }

            long ptsMs = Math.Max(0L, player.PositionMs);
            bool seekReset = lastPtsMs >= 0 && (ptsMs < lastPtsMs - 150 || ptsMs - lastPtsMs > 900);
            lastPtsMs = ptsMs;
            if (seekReset)
            {
                previousCuePlan = null;
                currentCuePlan = null;
                InvalidateCueCache();
            }

            if (hasTrackCues)
            {
                activeTrack.GetActiveCuesWithOffset(ptsMs, primaryOffsetMs, activeCues);
            }
            else if (hasNativeCue)
            {
                activeCues.Clear();
                nativeCueScratch.Ordinal = -1;
                nativeCueScratch.Id = "native";
                nativeCueScratch.StartMs = ptsMs;
                nativeCueScratch.EndMs = ptsMs + 1000L;
                nativeCueScratch.Text = nativeLiveCueText;
                nativeCueScratch.Translation = "";
                activeCues.Add(nativeCueScratch);
            }
            else
            {
                activeCues.Clear();
            }

            if (hasSecondaryTrackCues)
            {
                secondaryTrack.GetActiveCuesWithOffset(ptsMs, secondaryOffsetMs, secondaryCues);
            }
            else
            {
                secondaryCues.Clear();
            }

            if (activeCues.Count == 0 && secondaryCues.Count == 0)
            {
                HideCueVisuals();
                return;
            }

            bool inPano = player && player.IsPanoMode.Value;
            bool isStereo = manager && manager.DisplaysStereo;
            bool isSeated = FixedVenueAdapter.IsSeated;
            if (isStereo != lastStereoState || placementMode != lastPlanMode || inPano != lastInPano || isSeated != lastSeatedState)
            {
                lastStereoState = isStereo;
                lastPlanMode = placementMode;
                lastInPano = inPano;
                lastSeatedState = isSeated;
                hasSmoothedBelowYNorm = false;
                currentCuePlan = null;
                InvalidateCueCache();
            }

            var head = ResolveHead(out float ipd);
            bool distShifted = false;
            if (!inPano && isStereo && head)
            {
                var flatScreen = ResolveFlatScreen();
                if (flatScreen)
                {
                    float d = Vector3.Distance(head.position, flatScreen.position);
                    float shiftThreshold = Mathf.Max(0.08f, lastPlannedScreenDist * 0.025f);
                    distShifted = lastPlannedScreenDist > 0f && Mathf.Abs(d - lastPlannedScreenDist) > shiftThreshold;
                }
            }

            bool cueChanged = !MatchesCachedCueState(hasTrackCues, hasSecondaryTrackCues, hasNativeCue);
            if (cueChanged || distShifted || (!inPano && !currentCuePlan.HasValue))
            {
                if (cueChanged)
                {
                    CaptureCachedCueState(hasTrackCues, hasSecondaryTrackCues, hasNativeCue);
                    var composed = ComposeActiveCues(activeCues, secondaryCues, hasSecondaryTrackCues);
                    currentCueHasText = composed.HasAnyText;
                    currentFrameIsDualRendered = composed.IsDualTrackMode && composed.IsDualLine;
                    currentFrameHasSecondaryTrackText = composed.IsDualTrackMode && composed.HasSecondary && !composed.SecondaryFromPrimaryFallback;
                    if (!currentCueHasText)
                    {
                        HideCueVisuals();
                        return;
                    }
                    ApplyCueTextAndLayout(composed);
                }
                else if (!currentCueHasText)
                {
                    HideCueVisuals();
                    return;
                }
                if (!inPano)
                {
                    var geom = BuildGeometry(head, ipd);
                    lastPlannedScreenDist = geom.ScreenM;
                    SubtitleCue planCue = BuildDepthPlanCue(activeCues, secondaryCues, hasTrackCues);
                    var depthFrames = activeTrack != null ? activeTrack.DepthFrames : EmptyDepthFrames;
                    var roi = ComputeStereoDepthRoi(currentFrameIsDualRendered);
                    var plan = SubtitlePlanner.PlanCue(planCue, depthFrames,
                        roi, geom, isStereo, previousCuePlan, seekReset);
                    currentCuePlan = plan;
                    previousCuePlan = plan;
                }
            }

            if (!currentCueHasText)
            {
                HideCueVisuals();
                return;
            }

            UpdateWorldPlacement();

            if (plateRect && !plateRect.gameObject.activeSelf)
                plateRect.gameObject.SetActive(true);
            if (!displayRoot.gameObject.activeSelf)
                displayRoot.gameObject.SetActive(true);
        }

        bool MatchesCachedCueState(bool hasTrackCues, bool hasSecondaryTrackCues, bool hasNativeCue)
        {
            if (!hasCachedCueState) return false;
            if (lastHasSecondaryMode != hasSecondaryTrackCues) return false;
            if (lastRenderedSizeTier != sizeTier) return false;

            var pTrack = hasTrackCues ? activeTrack : null;
            int pRev = pTrack != null ? pTrack.Revision : 0;
            if (!ReferenceEquals(lastPrimaryTrackRef, pTrack) || lastPrimaryTrackRev != pRev) return false;

            var sTrack = hasSecondaryTrackCues ? secondaryTrack : null;
            int sRev = sTrack != null ? sTrack.Revision : 0;
            if (!ReferenceEquals(lastSecondaryTrackRef, sTrack) || lastSecondaryTrackRev != sRev) return false;

            string curNative = hasNativeCue ? nativeLiveCueText : "";
            if (!string.Equals(lastNativeCueRef, curNative, StringComparison.Ordinal)) return false;

            if (lastPrimaryOrdinals.Count != activeCues.Count) return false;
            for (int i = 0; i < activeCues.Count; i++)
            {
                if (lastPrimaryOrdinals[i] != activeCues[i].Ordinal) return false;
            }

            int secCount = hasSecondaryTrackCues ? secondaryCues.Count : 0;
            if (lastSecondaryOrdinals.Count != secCount) return false;
            for (int i = 0; i < secCount; i++)
            {
                if (lastSecondaryOrdinals[i] != secondaryCues[i].Ordinal) return false;
            }
            return true;
        }

        void CaptureCachedCueState(bool hasTrackCues, bool hasSecondaryTrackCues, bool hasNativeCue)
        {
            hasCachedCueState = true;
            lastHasSecondaryMode = hasSecondaryTrackCues;
            lastRenderedSizeTier = sizeTier;
            lastPrimaryTrackRef = hasTrackCues ? activeTrack : null;
            lastPrimaryTrackRev = lastPrimaryTrackRef != null ? lastPrimaryTrackRef.Revision : 0;
            lastSecondaryTrackRef = hasSecondaryTrackCues ? secondaryTrack : null;
            lastSecondaryTrackRev = lastSecondaryTrackRef != null ? lastSecondaryTrackRef.Revision : 0;
            lastNativeCueRef = hasNativeCue ? nativeLiveCueText : "";

            lastPrimaryOrdinals.Clear();
            for (int i = 0; i < activeCues.Count; i++)
                lastPrimaryOrdinals.Add(activeCues[i].Ordinal);

            lastSecondaryOrdinals.Clear();
            if (hasSecondaryTrackCues)
            {
                for (int i = 0; i < secondaryCues.Count; i++)
                    lastSecondaryOrdinals.Add(secondaryCues[i].Ordinal);
            }
        }

        Vector4 ComputeStereoDepthRoi(bool dualRendered)
        {
            if (!dualRendered)
                return new Vector4(0.18f, 0.78f, 0.82f, 0.96f);

            var screen = ResolveFlatScreen();
            if (!screen)
                return new Vector4(0.18f, 0.74f, 0.82f, 0.97f);

            float screenH = Mathf.Max(0.25f, Mathf.Abs(screen.lossyScale.y));
            float venueScale = FixedVenueAdapter.ActiveScreenScale;
            float anchoredScale = Mathf.Clamp(screenH * 0.00105f, 0.00045f * venueScale, 0.0022f * venueScale);
            float plateWorldHalfH = (plateRect ? plateRect.sizeDelta.y : 120f) * 0.5f * anchoredScale;
            float yOffset = Mathf.Max(-screenH * 0.37f, -screenH * 0.475f + plateWorldHalfH);
            float vCenter = 0.5f - (yOffset / screenH);
            float vHalf = Mathf.Max(0.09f, (plateWorldHalfH / screenH) + 0.01f);
            float v0 = Mathf.Clamp(vCenter - vHalf, 0.50f, 0.92f);
            float v1 = Mathf.Clamp(vCenter + vHalf, v0 + 0.05f, 0.99f);
            return new Vector4(0.18f, v0, 0.82f, v1);
        }

        SubtitleCue BuildDepthPlanCue(List<SubtitleCue> primary, List<SubtitleCue> secondary, bool primaryUsesOffset)
        {
            SubtitleCue src = primary.Count > 0 ? primary[0] : secondary[0];
            int shift = primary.Count > 0 ? (primaryUsesOffset ? primaryOffsetMs : 0) : secondaryOffsetMs;
            if (shift == 0) return src;
            long start = Math.Max(0L, src.StartMs + shift);
            long end = Math.Max(start + 1L, src.EndMs + shift);
            depthPlanCueScratch.Ordinal = src.Ordinal;
            depthPlanCueScratch.Id = src.Id;
            depthPlanCueScratch.StartMs = start;
            depthPlanCueScratch.EndMs = end;
            depthPlanCueScratch.Text = src.Text;
            depthPlanCueScratch.Translation = src.Translation;
            return depthPlanCueScratch;
        }

        static DualSubtitleComposedFrame ComposeActiveCues(
            List<SubtitleCue> primaryCues,
            List<SubtitleCue> secondaryTrackCues,
            bool hasSecondaryTrack)
        {
            var primarySb = new StringBuilder();
            var transSb = new StringBuilder();
            for (int i = 0; i < primaryCues.Count; i++)
            {
                if (!string.IsNullOrEmpty(primaryCues[i].Text))
                {
                    if (primarySb.Length > 0) primarySb.Append('\n');
                    primarySb.Append(primaryCues[i].Text);
                }
                if (!string.IsNullOrEmpty(primaryCues[i].Translation))
                {
                    if (transSb.Length > 0) transSb.Append('\n');
                    transSb.Append(primaryCues[i].Translation);
                }
            }

            string secondaryRaw = "";
            if (hasSecondaryTrack && secondaryTrackCues.Count > 0)
            {
                var secSb = new StringBuilder();
                for (int i = 0; i < secondaryTrackCues.Count; i++)
                {
                    string piece = !string.IsNullOrEmpty(secondaryTrackCues[i].Text)
                        ? secondaryTrackCues[i].Text
                        : secondaryTrackCues[i].Translation;
                    if (string.IsNullOrEmpty(piece)) continue;
                    if (secSb.Length > 0) secSb.Append('\n');
                    secSb.Append(piece);
                }
                secondaryRaw = secSb.ToString();
            }

            return DualSubtitleRules.Compose(primarySb.ToString(), transSb.ToString(), secondaryRaw, hasSecondaryTrack);
        }

        void ApplyCueTextAndLayout(DualSubtitleComposedFrame composed)
        {
            const float maxTextWidth = 1280f;
            const float padX = 32f, padY = 14f, lineGap = 6f;

            ApplyTextStyling();

            if (!composed.IsDualTrackMode)
            {
                // Preserve original single-track layout and metrics bit-for-bit with main.
                string primary = composed.PrimaryLine ?? "";
                string translation = composed.SecondaryLine ?? "";

                primaryText.gameObject.SetActive(true);
                primaryText.overflowMode = TextOverflowModes.Overflow;
                primaryText.maxVisibleLines = int.MaxValue;
                primaryText.text = primary;
                Vector2 pSize = primaryText.GetPreferredValues(primary, maxTextWidth, 0f);
                float pW = Mathf.Clamp(pSize.x, 40f, maxTextWidth);
                float pH = Mathf.Max(SizePx[sizeTier] * 1.25f, pSize.y);

                bool hasTrans = !string.IsNullOrEmpty(translation);
                translationText.gameObject.SetActive(hasTrans);
                translationText.overflowMode = TextOverflowModes.Overflow;
                translationText.maxVisibleLines = int.MaxValue;
                float tW = 0f, tH = 0f;
                if (hasTrans)
                {
                    translationText.text = translation;
                    Vector2 tSize = translationText.GetPreferredValues(translation, maxTextWidth, 0f);
                    tW = Mathf.Clamp(tSize.x, 40f, maxTextWidth);
                    tH = Mathf.Max(SizePx[sizeTier] * 1.05f, tSize.y);
                }
                else
                {
                    translationText.text = "";
                }

                float contentW = Mathf.Max(pW, tW);
                float contentH = hasTrans ? (pH + lineGap + tH) : pH;
                float plateW = Mathf.Clamp(contentW + padX * 2f, 140f, CanvasSize.x - 16f);
                float plateH = Mathf.Clamp(contentH + padY * 2f, 54f, SingleTrackCanvasHeight - 12f);

                plateRect.sizeDelta = new Vector2(plateW, plateH);
                if (hasTrans)
                {
                    float topY = contentH * 0.5f - pH * 0.5f;
                    float botY = -contentH * 0.5f + tH * 0.5f;
                    primaryText.rectTransform.sizeDelta = new Vector2(contentW + 8f, pH + 4f);
                    primaryText.rectTransform.anchoredPosition = new Vector2(0f, topY);
                    translationText.rectTransform.sizeDelta = new Vector2(contentW + 8f, tH + 4f);
                    translationText.rectTransform.anchoredPosition = new Vector2(0f, botY);
                }
                else
                {
                    primaryText.rectTransform.sizeDelta = new Vector2(contentW + 8f, pH + 4f);
                    primaryText.rectTransform.anchoredPosition = Vector2.zero;
                }
                return;
            }

            // Dual-track mode: enforce strict vertical budget inside CanvasSize so multi-line/overlapping cues
            // never overflow past plateH.
            string dualPrimary = composed.PrimaryLine ?? "";
            string dualSecondary = composed.SecondaryLine ?? "";
            bool showPrimary = composed.HasPrimary;
            bool showSecondary = composed.HasSecondary;
            float maxPlateH = CanvasSize.y - 12f;
            float maxContentH = maxPlateH - padY * 2f;

            float dpW = 0f, dpH = 0f;
            primaryText.gameObject.SetActive(showPrimary);
            primaryText.overflowMode = TextOverflowModes.Ellipsis;
            primaryText.maxVisibleLines = (showPrimary && showSecondary) ? 2 : 3;
            if (showPrimary)
            {
                primaryText.text = dualPrimary;
                Vector2 pSize = primaryText.GetPreferredValues(dualPrimary, maxTextWidth, 0f);
                dpW = Mathf.Clamp(pSize.x, 40f, maxTextWidth);
                dpH = Mathf.Max(SizePx[sizeTier] * 1.25f, pSize.y);
            }
            else
            {
                primaryText.text = "";
            }

            float dtW = 0f, dtH = 0f;
            translationText.gameObject.SetActive(showSecondary);
            translationText.overflowMode = TextOverflowModes.Ellipsis;
            translationText.maxVisibleLines = (showPrimary && showSecondary) ? 2 : 3;
            if (showSecondary)
            {
                translationText.text = dualSecondary;
                Vector2 tSize = translationText.GetPreferredValues(dualSecondary, maxTextWidth, 0f);
                dtW = Mathf.Clamp(tSize.x, 40f, maxTextWidth);
                dtH = Mathf.Max(SizePx[sizeTier] * 1.05f, tSize.y);
            }
            else
            {
                translationText.text = "";
            }

            float dualContentW = Mathf.Max(dpW, dtW);
            float dualPlateW = Mathf.Clamp(dualContentW + padX * 2f, 140f, CanvasSize.x - 16f);

            if (showPrimary && showSecondary)
            {
                DualSubtitleRules.ComputeDualVerticalBudget(dpH, dtH, maxContentH, lineGap, out float pBoxH, out float tBoxH);
                float dualContentH = pBoxH + lineGap + tBoxH;
                float dualPlateH = Mathf.Clamp(dualContentH + padY * 2f, 54f, maxPlateH);
                plateRect.sizeDelta = new Vector2(dualPlateW, dualPlateH);

                float topY = dualContentH * 0.5f - pBoxH * 0.5f;
                float botY = -dualContentH * 0.5f + tBoxH * 0.5f;
                primaryText.rectTransform.sizeDelta = new Vector2(dualContentW + 8f, pBoxH);
                primaryText.rectTransform.anchoredPosition = new Vector2(0f, topY);
                translationText.rectTransform.sizeDelta = new Vector2(dualContentW + 8f, tBoxH);
                translationText.rectTransform.anchoredPosition = new Vector2(0f, botY);
            }
            else if (showPrimary)
            {
                float singleMaxPlateH = SingleTrackCanvasHeight - 12f;
                float singleMaxContentH = singleMaxPlateH - padY * 2f;
                float pBoxH = Mathf.Min(dpH, singleMaxContentH);
                float dualPlateH = Mathf.Clamp(pBoxH + padY * 2f, 54f, singleMaxPlateH);
                plateRect.sizeDelta = new Vector2(dualPlateW, dualPlateH);
                primaryText.rectTransform.sizeDelta = new Vector2(dualContentW + 8f, pBoxH);
                primaryText.rectTransform.anchoredPosition = Vector2.zero;
            }
            else if (showSecondary)
            {
                float singleMaxPlateH = SingleTrackCanvasHeight - 12f;
                float singleMaxContentH = singleMaxPlateH - padY * 2f;
                float tBoxH = Mathf.Min(dtH, singleMaxContentH);
                float dualPlateH = Mathf.Clamp(tBoxH + padY * 2f, 54f, singleMaxPlateH);
                plateRect.sizeDelta = new Vector2(dualPlateW, dualPlateH);
                translationText.rectTransform.sizeDelta = new Vector2(dualContentW + 8f, tBoxH);
                translationText.rectTransform.anchoredPosition = Vector2.zero;
            }
        }

        Transform ResolveHead(out float ipdM)
        {
            ipdM = 0.064f;
            var rig = ABPlayer.Interaction.CommonData.GetOVRCameraRig();
            if (rig && rig.centerEyeAnchor)
            {
                if (rig.leftEyeAnchor && rig.rightEyeAnchor)
                {
                    float d = Vector3.Distance(rig.leftEyeAnchor.position, rig.rightEyeAnchor.position);
                    if (d >= 0.045f && d <= 0.085f) ipdM = d;
                }
                return rig.centerEyeAnchor;
            }
            return Camera.main ? Camera.main.transform : null;
        }

        Transform ResolveFlatScreen()
        {
#if ABPLAYER_PICO
            var screen = Relighted.GetScreenTransform();
            if (screen) return screen;
#endif
            if (player && player.FlatOverlayVisible && player.FlatScreenAnchorTransform)
                return player.FlatScreenAnchorTransform;
            return Relighted.GetScreenTransform();
        }

        StereoSubtitleGeometry BuildGeometry(Transform head, float ipdM)
        {
            var g = StereoSubtitleGeometry.Defaults;
            g.IpdM = ipdM;
            g.Mode = placementMode;
            g.SeatedScreenFrame = FixedVenueAdapter.IsSeated;
            var screen = ResolveFlatScreen();
            if (head && screen)
            {
                float dist = Vector3.Distance(head.position, screen.position);
                if (dist > 0.35f && dist < 150f) g.ScreenM = dist;
                float w = Mathf.Abs(screen.lossyScale.x);
                if (w > 0.2f && w < 240f) g.WidthM = w;
            }
            return g;
        }

        void UpdateWorldPlacement()
        {
            var head = ResolveHead(out _);
            if (!head) return;

            if (player && player.IsPanoMode.Value)
            {
                UpdatePanoPlacement(head);
                return;
            }

            var screen = ResolveFlatScreen();
            if (!screen) return;

            if (screen != lastScreenAnchor)
            {
                lastScreenAnchor = screen;
                hasSmoothedBelowYNorm = false;
            }

            float screenH = Mathf.Max(0.25f, Mathf.Abs(screen.lossyScale.y));
            float screenDist = Mathf.Max(0.45f, Vector3.Distance(head.position, screen.position));
            var plan = currentCuePlan ?? new SubtitleCuePlan { InPicture = placementMode != SubtitlePlacementMode.Fixed, ZM = screenDist };
            bool inPicture = plan.InPicture;
            if (inPicture != lastInPictureState)
            {
                lastInPictureState = inPicture;
                hasSmoothedBelowYNorm = false;
            }

            // Anchor scale and world position directly to the screen plane so 2D/3D flat subtitles
            // stay rock-solid in world space and maintain proportional angular size out to 96 m.
            float venueScale = FixedVenueAdapter.ActiveScreenScale;
            float anchoredScale = ScreenCurvatureRules.ComputeSubtitleWorldScale(screenH, venueScale);
            float plateWorldHalfH = (plateRect ? plateRect.sizeDelta.y : 72f) * 0.5f * anchoredScale;
            float minPull = Mathf.Clamp(screenDist * 0.008f, 0.014f, 0.12f);
            float maxPull = Mathf.Max(0.35f, screenDist * 0.18f);
            float depthPull = (lastStereoState && inPicture && lastPlannedScreenDist > 0.25f)
                ? Mathf.Clamp(lastPlannedScreenDist - plan.ZM, minPull, maxPull)
                : minPull;
            float yOffset;
            if (inPicture)
            {
                // Preserve exact main -0.37*screenH for single-track rendering; gently lift taller dual-line plates so they stay inside the bottom frame.
                yOffset = currentFrameIsDualRendered
                    ? Mathf.Max(-screenH * 0.37f, -screenH * 0.475f + plateWorldHalfH)
                    : -screenH * 0.37f;
            }
            else
            {
                var uiCtrl = PlayerApp.GetUIController();
                bool hasBar = TryProjectBottomChromeOntoSubtitlePlane(
                    head, screen, depthPull, uiCtrl, out float barTopY, out float barBottomY, out float barAlpha);
                yOffset = ScreenCurvatureRules.ResolveSmoothedBelowScreenSubtitleY(
                    screenH, plateWorldHalfH, hasBar, barTopY, barBottomY, barAlpha,
                    ref smoothedBelowYNorm, ref hasSmoothedBelowYNorm, Time.unscaledDeltaTime);
            }
            yOffset = ScreenCurvatureRules.ApplyFlatSubtitleVerticalOffset(yOffset, screenH, verticalOffsetPct);

            Vector3 anchorOnScreen = screen.position + screen.up * yOffset;
            Vector3 worldPos = anchorOnScreen - screen.forward * depthPull;

            displayRoot.SetPositionAndRotation(worldPos, screen.rotation);
            canvasRect.localScale = Vector3.one * anchoredScale;

            if (overlayCanvas)
            {
                float screenCurveR = ScreenCurvature.ResolveEffectiveRadius(screen, head);
                float subArcW = CanvasSize.x * anchoredScale;
                Vector3 screenToEye = head.position - screen.position;
                float eyeForwardDist = -Vector3.Dot(screenToEye, screen.forward);
                float eyePerpSq = Mathf.Max(0f, screenToEye.sqrMagnitude - eyeForwardDist * eyeForwardDist);
                float subCurveR = ScreenCurvatureRules.ComputeSafeSubtitleCurveRadius(
                    screenCurveR, depthPull, subArcW, eyeForwardDist, eyePerpSq);
                if (subCurveR > 0f)
                {
                    overlayCanvas.shape = PlayerOverlayCanvas.CanvasShape.Curved;
                    overlayCanvas.curveRadius = subCurveR;
                }
                else
                {
                    overlayCanvas.shape = PlayerOverlayCanvas.CanvasShape.Flat;
                    overlayCanvas.curveRadius = 0f;
                }
            }
        }

        static bool TryProjectBottomChromeOntoSubtitlePlane(
            Transform head, Transform screen, float depthPull, UIController uiCtrl,
            out float barTopY, out float barBottomY, out float barVisualAlpha)
        {
            barTopY = 0f;
            barBottomY = 0f;
            barVisualAlpha = 0f;
            if (!head || !screen || !uiCtrl)
                return false;

            Transform barTr;
            float localHalfH;
            if (FixedVenueAdapter.IsSeated)
            {
                barTr = FixedVenueAdapter.ActiveBottomBarTransform;
                localHalfH = 0.047f;
            }
            else
            {
                barTr = uiCtrl.PositionControllerTransform;
                localHalfH = 0.036f;
            }
            if (!barTr || !barTr.gameObject.activeInHierarchy)
                return false;

            barVisualAlpha = ResolveBottomBarVisualAlpha(uiCtrl, barTr);
            if (barVisualAlpha <= 0.005f)
                return false;

            Vector3 planeOrigin = screen.position - screen.forward * depthPull;
            Vector3 planeNormal = screen.forward;
            Vector3 screenUp = screen.up;
            float worldHalfH = localHalfH * Mathf.Abs(barTr.lossyScale.y);
            Vector3 barCenter = barTr.position;
            Vector3 barUp = barTr.up;

            return TryProjectPointOntoPlaneY(head.position, barCenter + barUp * worldHalfH, planeOrigin, planeNormal, screenUp, out barTopY) &&
                   TryProjectPointOntoPlaneY(head.position, barCenter - barUp * worldHalfH, planeOrigin, planeNormal, screenUp, out barBottomY);
        }

        static float ResolveBottomBarVisualAlpha(UIController uiCtrl, Transform barTr)
        {
            if (barTr)
            {
                var cg = barTr.GetComponent<CanvasGroup>();
                if (!cg) cg = barTr.GetComponentInParent<CanvasGroup>();
                if (cg) return Mathf.Clamp01(cg.alpha);
            }
            return uiCtrl ? Mathf.Clamp01(uiCtrl.ChromeAlpha) : 0f;
        }

        static bool TryProjectPointOntoPlaneY(
            Vector3 headPos, Vector3 worldPoint, Vector3 planeOrigin, Vector3 planeNormal, Vector3 screenUp,
            out float projectedY)
        {
            projectedY = 0f;
            Vector3 dir = worldPoint - headPos;
            float denom = Vector3.Dot(dir, planeNormal);
            float numer = Vector3.Dot(planeOrigin - headPos, planeNormal);
            if (denom <= 0.05f || numer <= 0.05f) return false;
            float t = numer / denom;
            if (!float.IsFinite(t) || t <= 0.05f || t > 120f) return false;
            Vector3 hit = headPos + dir * t;
            projectedY = Vector3.Dot(hit - planeOrigin, screenUp);
            return float.IsFinite(projectedY);
        }

        void UpdatePanoPlacement(Transform head)
        {
            if (overlayCanvas && overlayCanvas.shape != PlayerOverlayCanvas.CanvasShape.Flat)
                overlayCanvas.shape = PlayerOverlayCanvas.CanvasShape.Flat;
            Vector3 fwd = head.forward.sqrMagnitude > 1e-6f ? head.forward.normalized : Vector3.forward;
            Vector3 flatForward = Vector3.ProjectOnPlane(fwd, Vector3.up);
            if (flatForward.sqrMagnitude < 1e-4f) flatForward = Vector3.forward;
            float headYaw = Mathf.Atan2(flatForward.x, flatForward.z) * Mathf.Rad2Deg;
            float headDownPitch = -Mathf.Asin(Mathf.Clamp(fwd.y, -1f, 1f)) * Mathf.Rad2Deg;
            var pano = PlayerApp.GetPanoModeController();
            bool avoidPanoBar = pano && pano.ControlsVisible;
            bool avoidPanoPopup = avoidPanoBar && topBar && topBar.Adjusting;
            int panoAvoidMode = avoidPanoPopup ? 2 : (avoidPanoBar ? 1 : 0);
            float pitchOffset = avoidPanoPopup ? -14f : (avoidPanoBar ? 4f : 14f);
            // Place subtitles comfortably below gaze, lifting clear of PanoModeUI or open Pano popups.
            float desiredPitch = ScreenCurvatureRules.ApplyPanoSubtitlePitchOffset(headDownPitch + pitchOffset, verticalOffsetPct);
            if (!panoYawInitialized)
            {
                panoSubtitleYaw = headYaw;
                panoSubtitlePitch = desiredPitch;
                panoYawInitialized = true;
                lastPanoAvoidMode = panoAvoidMode;
                panoPitchSettling = false;
            }
            else
            {
                if (panoAvoidMode != lastPanoAvoidMode)
                {
                    lastPanoAvoidMode = panoAvoidMode;
                    panoPitchSettling = true;
                }
                float dt = Mathf.Min(Time.unscaledDeltaTime, 1f / 30f);
                float deltaYaw = Mathf.DeltaAngle(panoSubtitleYaw, headYaw);
                if (Mathf.Abs(deltaYaw) > 26f)
                    panoSubtitleYaw = Mathf.MoveTowardsAngle(panoSubtitleYaw, headYaw, Mathf.Abs(deltaYaw) * Mathf.Min(1f, dt * 4.5f));
                float deltaPitch = desiredPitch - panoSubtitlePitch;
                if (panoPitchSettling || Mathf.Abs(deltaPitch) > 10f)
                {
                    panoSubtitlePitch = Mathf.MoveTowards(panoSubtitlePitch, desiredPitch, Mathf.Abs(deltaPitch) * Mathf.Min(1f, dt * 6f));
                    if (panoPitchSettling && Mathf.Abs(desiredPitch - panoSubtitlePitch) < 0.25f)
                    {
                        panoSubtitlePitch = desiredPitch;
                        panoPitchSettling = false;
                    }
                }
            }

            const float dist = 1.85f;
            Quaternion rot = Quaternion.Euler(panoSubtitlePitch, panoSubtitleYaw, 0f);
            Vector3 dir = rot * Vector3.forward;
            displayRoot.SetPositionAndRotation(head.position + dir * dist, Quaternion.LookRotation(dir, Vector3.up));
            canvasRect.localScale = Vector3.one * (dist * 0.00054f);
        }

        static string FormatTrackSummary(SubtitleTrack track)
        {
            string kind = track.Kind switch
            {
                "sidecar" => "外挂字幕",
                "embedded" => "内嵌字幕",
                "platform" => "官方字幕",
                "platform_asr" => "平台语音字幕",
                "asr" => "AI 转写字幕",
                "offline_asr" => "离线语音字幕",
                "bilingual" => "双语字幕",
                _ => "字幕"
            };
            string lang = LanguageLabel(track.Language);
            if (!string.IsNullOrEmpty(track.TranslationLanguage))
                lang += " / " + LanguageLabel(track.TranslationLanguage);
            return $"已加载 · {lang}（{kind} · {track.Cues.Count} 句）";
        }

        static string LanguageLabel(string tag)
        {
            if (string.IsNullOrEmpty(tag)) return "未知语言";
            string lower = tag.ToLowerInvariant();
            if (lower == "ai-zh") return "AI 中文";
            if (lower == "ai-en") return "AI 英语";
            if (lower == "ai-ja") return "AI 日语";
            if (lower.StartsWith("zh")) return "中文";
            if (lower.StartsWith("ja")) return "日语";
            if (lower.StartsWith("en")) return "英语";
            return tag;
        }

        static string DescribeJobStatus(string state) => state switch
        {
            "preparing" => "AI 语音转写：正在提取音频…",
            "queued" => "AI 语音转写：排队等待 GPU 空闲…",
            "running" => "AI 语音转写中…",
            "cancelling" => "正在取消转写…",
            _ => "AI 语音转写处理中…"
        };

        static string DescribeHttpError(long code, bool forTranscription, bool forTranslation)
        {
            if (forTranslation && code == 501) return "服务端尚未配置翻译引擎";
            return code switch
            {
                0 => "无法连接PC 3D 转换",
                401 or 403 => "B站字幕需先在设置扫码登录，或改用 AI 转写",
                404 => "未找到对应视频源或字幕轨",
                422 => forTranscription ? "当前片源无法提取音频进行转写" : "当前片源未检测到可用字幕，可点 AI 语音转写",
                503 => "AI 转写环境暂不可用（请检查服务端 Whisper 模型或显存）",
                _ => $"字幕请求失败 (HTTP {code})"
            };
        }

        void OnDestroy()
        {
            if (player != null)
            {
                player.NativeSubtitleCuesChanged -= OnNativeSubtitleCues;
                player.NativeSubtitleAvailabilityChanged -= OnNativeSubtitleAvailable;
            }
            CancelActiveRoutines();
#if ABPLAYER_PICO
            if (offlineAsr != null)
            {
                offlineAsr.StateChanged -= OnOfflineAsrStateChanged;
                offlineAsr.Shutdown();
                offlineAsr = null;
            }
#endif
            if (displayRoot) Destroy(displayRoot.gameObject);
        }
    }
}
