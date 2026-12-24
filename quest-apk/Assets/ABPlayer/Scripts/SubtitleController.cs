using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using Newtonsoft.Json.Linq;
using ABPlayer.Models;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;

namespace ABPlayer
{
    /// <summary>
    /// Owns subtitle track resolution, optional ASR transcription polling, bilingual translation,
    /// clock-synchronized cue evaluation, and Quest-safe 3D stereo subtitle rendering (Underlay -3,
    /// captureLayer 14) for both Flat 2D/3D and VR180/360 panoramic playback.
    /// </summary>
    [DefaultExecutionOrder(100)] // Follow environment (85) and flat video (95) visibility this frame.
    public sealed class SubtitleController : MonoBehaviour
    {
        const string EnabledPrefsKey = "ABPlayer.Subtitle.Enabled";
        const string PlacementPrefsKey = "ABPlayer.Subtitle.Placement";
        const string SizeTierPrefsKey = "ABPlayer.Subtitle.SizeTier";
        const string PlateOpacityPrefsKey = "ABPlayer.Subtitle.PlateOpacity";

        static readonly string[] DefaultPreferredLanguages = { "zh", "ja", "en" };
        static readonly float[] SizePx = { 30f, 36f, 44f };
        static readonly float[] PlateAlphas = { 0.44f, 0.68f, 0.86f };
        static readonly Vector2 CanvasSize = new(1440f, 260f);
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

        Feed boundFeed;
        string currentSourceUri = "";
        string currentBindingKey = "";
        string boundBiliBvid = "";
        long boundBiliAid;
        long boundBiliCid;
        readonly List<PlaybackSubtitleOption> availableBilibiliTracks = new();
        int activeBilibiliTrackIndex = -1;
        string nativeLiveCueText = "";
        bool hasNativeSubtitle;
        readonly SubtitleCue nativeCueScratch = new();
        int sessionGeneration;
        bool resolving;
        bool translating;
        string activeJobId = "";
        string activeJobStatus = "";
        string statusMessage = "等待播放视频";
        SubtitleTrack activeTrack;
        readonly List<SubtitleCue> activeCues = new();
        SubtitleCuePlan? currentCuePlan;
        SubtitleCuePlan? previousCuePlan;
        string lastCueSignature = "";
        long lastPtsMs = -1;
        bool lastStereoState;
        SubtitlePlacementMode lastPlanMode = SubtitlePlacementMode.Auto;

        Coroutine resolveRoutine;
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

        public event Action Changed;

        public bool Enabled => enabledPref;
        public SubtitlePlacementMode PlacementMode => placementMode;
        public int SizeTier => sizeTier;
        public int PlateOpacityTier => plateOpacityTier;
        public bool IsResolving => resolving;
        public bool IsTranscribing => submittingTranscription || !string.IsNullOrEmpty(activeJobId);
        public bool IsTranslating => translating;
        public bool HasTrack => (activeTrack != null && activeTrack.Cues.Count > 0) || hasNativeSubtitle;
        public bool HasNativeTrack => hasNativeSubtitle;
        public SubtitleTrack ActiveTrack => activeTrack;
        public IReadOnlyList<PlaybackSubtitleOption> AvailableBilibiliTracks => availableBilibiliTracks;
        public int ActiveBilibiliTrackIndex => activeBilibiliTrackIndex;
        public bool HasBilibiliIdentity => boundBiliCid > 0 && (!string.IsNullOrEmpty(boundBiliBvid) || boundBiliAid > 0);
        public bool CanResolveSubtitles => CanUseRemoteSubtitles || HasBilibiliIdentity;
        public string TranslationUnavailableReason
        {
            get
            {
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
        public string ActiveText => IsShowingCue && primaryText ? primaryText.text : "";
        public string ActiveTranslation => IsShowingCue && translationText && translationText.gameObject.activeSelf ? translationText.text : "";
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
        }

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
                lastCueSignature = "";
                HideDisplay();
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
        }

        void SavePreferences()
        {
            if (!CanPersist()) return;
            PlayerPrefs.SetInt(EnabledPrefsKey, enabledPref ? 1 : 0);
            PlayerPrefs.SetInt(PlacementPrefsKey, (int)placementMode);
            PlayerPrefs.SetInt(SizeTierPrefsKey, sizeTier);
            PlayerPrefs.SetInt(PlateOpacityPrefsKey, plateOpacityTier);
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
            else if (!HasTrack && !resolving && !IsTranscribing && CanResolveSubtitles)
            {
                ResolveNow(silent: true);
            }
            Changed?.Invoke();
        }

        public void SetPlacementMode(SubtitlePlacementMode mode)
        {
            if (placementMode == mode) return;
            placementMode = mode;
            SavePreferences();
            currentCuePlan = null;
            previousCuePlan = null;
            lastCueSignature = "";
            Changed?.Invoke();
        }

        public void SetSizeTier(int tier)
        {
            tier = Mathf.Clamp(tier, 0, SizePx.Length - 1);
            if (sizeTier == tier) return;
            sizeTier = tier;
            SavePreferences();
            ApplyTextStyling();
            lastCueSignature = "";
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

        public void BindFeed(Feed feed)
        {
            string nextUri = ComputeSourceUri(feed);
            string nextKey = ComputeBindingKey(feed, nextUri);
            if (feed == null && string.IsNullOrEmpty(currentBindingKey))
                return;
            if (feed != null && string.Equals(nextKey, currentBindingKey, StringComparison.Ordinal))
                return;

            CancelActiveRoutines();
            sessionGeneration++;
            boundFeed = feed;
            currentSourceUri = nextUri;
            currentBindingKey = nextKey;
            boundBiliBvid = "";
            boundBiliAid = 0L;
            boundBiliCid = 0L;
            availableBilibiliTracks.Clear();
            activeBilibiliTrackIndex = -1;
            activeTrack = null;
            activeCues.Clear();
            nativeLiveCueText = "";
            hasNativeSubtitle = false;
            currentCuePlan = null;
            previousCuePlan = null;
            lastCueSignature = "";
            lastPtsMs = -1;
            ResetPanoAnchor();
            activeJobId = "";
            activeJobStatus = "";
            HideDisplay();

            if (feed == null)
            {
                statusMessage = "等待播放视频";
                Changed?.Invoke();
                return;
            }

            int sidecarCount = feed.sourceDescriptor?.ExternalSubtitles?.Count ?? 0;
            if (sidecarCount > 0 || (player && player.HasNativeSubtitleTrack))
            {
                hasNativeSubtitle = true;
                nativeLiveCueText = player ? (player.CurrentNativeSubtitleText ?? "") : "";
                statusMessage = sidecarCount > 0 ? $"已加载外挂字幕 ({sidecarCount} 轨)" : "已加载外挂/内嵌字幕";
                Changed?.Invoke();
                return;
            }

            TryGetBilibiliIdentity(feed, out boundBiliBvid, out boundBiliAid, out boundBiliCid);

            if (!HasBilibiliIdentity && string.IsNullOrEmpty(currentSourceUri))
            {
                statusMessage = feed.avmMovieId > 0
                    ? "正在解析片源…"
                    : (feed.isExternalLaunch ? "当前外播未附带外挂字幕" : "当前片源不支持远程字幕检索");
                Changed?.Invoke();
                return;
            }

            if (!HasBilibiliIdentity && !CanUseRemoteSubtitles)
            {
                statusMessage = "未连接PC 3D 转换（仅支持外挂/内嵌字幕）";
                Changed?.Invoke();
                return;
            }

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
            activeTrack = track;
            activeCues.Clear();
            currentCuePlan = null;
            previousCuePlan = null;
            lastCueSignature = "";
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
                    if (resolveRoutine != null) StopCoroutine(resolveRoutine);
                    int biliGen = sessionGeneration;
                    resolveRoutine = StartCoroutine(ResolveBilibiliThenFallbackRoutine(bili, biliGen, silent));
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
            if (resolveRoutine != null) StopCoroutine(resolveRoutine);
            int gen = sessionGeneration;
            resolveRoutine = StartCoroutine(ResolveRoutine(spatial, currentSourceUri, gen, silent));
        }

        public void SelectBilibiliTrack(int index)
        {
            if (index < 0 || index >= availableBilibiliTracks.Count) return;
            if (index == activeBilibiliTrackIndex && activeTrack != null && activeTrack.Cues.Count > 0)
            {
                if (!enabledPref) SetEnabled(true);
                return;
            }
            var bili = PlayerApp.GetNetworkManager()?.Catalog?.Bilibili;
            if (bili == null) return;
            if (!enabledPref)
            {
                enabledPref = true;
                SavePreferences();
            }
            if (resolveRoutine != null) StopCoroutine(resolveRoutine);
            int gen = sessionGeneration;
            resolveRoutine = StartCoroutine(DownloadBilibiliTrackRoutine(bili, index, gen, silent: false));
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

        IEnumerator ResolveBilibiliThenFallbackRoutine(BilibiliClient bili, int gen, bool silent)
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
                if (gen != sessionGeneration) yield break;
            }

            availableBilibiliTracks.Clear();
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

            if (availableBilibiliTracks.Count > 0)
            {
                int bestIdx = PickPreferredBilibiliSubtitleIndex(availableBilibiliTracks);
                if (bestIdx >= 0)
                {
                    yield return DownloadBilibiliTrackRoutine(bili, bestIdx, gen, silent);
                    if (gen != sessionGeneration) yield break;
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
                    yield return ResolveRoutine(spatial, currentSourceUri, gen, silent);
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

        IEnumerator DownloadBilibiliTrackRoutine(BilibiliClient bili, int index, int gen, bool silent)
        {
            if (index < 0 || index >= availableBilibiliTracks.Count)
            {
                resolving = false;
                Changed?.Invoke();
                yield break;
            }

            var option = availableBilibiliTracks[index];
            resolving = true;
            statusMessage = "正在加载 B站字幕…";
            Changed?.Invoke();

            SubtitleTrack track = null;
            string error = null;
            yield return bili.DownloadBilibiliSubtitleTrack(option, (t, e) => { track = t; error = e; });
            if (gen != sessionGeneration) yield break;

            resolving = false;
            if (track == null || track.Cues.Count == 0)
            {
                statusMessage = string.IsNullOrEmpty(error) ? "B站字幕下载失败" : error;
                if (!silent) feedbackSink?.Invoke(statusMessage);
                Changed?.Invoke();
                yield break;
            }

            activeBilibiliTrackIndex = index;
            activeTrack = track;
            currentCuePlan = null;
            previousCuePlan = null;
            lastCueSignature = "";
            string optLabel = !string.IsNullOrWhiteSpace(option.Label) ? option.Label.Trim() : LanguageLabel(option.Language);
            string kind = option.IsAi ? "B站 AI 字幕" : "B站官方字幕";
            statusMessage = $"已加载 · {optLabel}（{kind} · {track.Cues.Count} 句）";
            if (!silent) feedbackSink?.Invoke("已加载字幕：" + optLabel);
            Changed?.Invoke();
        }

        IEnumerator ResolveRoutine(SpatialClient spatial, string uri, int gen, bool silent)
        {
            resolving = true;
            statusMessage = "正在获取字幕…";
            Changed?.Invoke();

            JObject resp = null;
            long code = 0;
            yield return spatial.ResolveSubtitles(uri, DefaultPreferredLanguages, (json, status) => { resp = json; code = status; });
            if (gen != sessionGeneration) yield break;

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
                yield return DownloadTrack(spatial, jsonUrl, (string)trackDesc?["vtt_url"] ?? "", gen, silent);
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

        IEnumerator DownloadTrack(SpatialClient spatial, string jsonUrl, string vttUrl, int gen, bool silent)
        {
            JObject trackJson = null;
            long code = 0;
            yield return spatial.GetSubtitleTrack(jsonUrl, (json, status) => { trackJson = json; code = status; });
            if (gen != sessionGeneration) yield break;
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

            activeTrack = parsed;
            currentCuePlan = null;
            previousCuePlan = null;
            lastCueSignature = "";
            statusMessage = FormatTrackSummary(parsed);
            if (!silent) feedbackSink?.Invoke("已加载字幕：" + LanguageLabel(parsed.Language));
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
            pollRoutine = StartCoroutine(TranscribeRoutine(spatial, currentSourceUri, language, gen));
        }

        IEnumerator TranscribeRoutine(SpatialClient spatial, string uri, string language, int gen)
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
                    yield return DownloadTrack(spatial, (string)readyTrack["json_url"], (string)readyTrack["vtt_url"] ?? "", gen, silent: false);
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
            translateRoutine = StartCoroutine(TranslateRoutine(spatial, activeTrack.Id, targetLanguage, gen));
        }

        IEnumerator TranslateRoutine(SpatialClient spatial, string trackId, string targetLanguage, int gen)
        {
            translating = true;
            statusMessage = "正在生成双语字幕…";
            Changed?.Invoke();

            JObject resp = null;
            long code = 0;
            yield return spatial.TranslateSubtitleTrack(trackId, targetLanguage, (json, status) => { resp = json; code = status; });
            if (gen != sessionGeneration) yield break;

            if (resp == null || string.IsNullOrEmpty((string)resp["json_url"]))
            {
                translating = false;
                statusMessage = DescribeHttpError(code, forTranscription: false, forTranslation: true);
                feedbackSink?.Invoke(statusMessage);
                Changed?.Invoke();
                yield break;
            }

            yield return DownloadTrack(spatial, (string)resp["json_url"], (string)resp["vtt_url"] ?? "", gen, silent: false);
            translating = false;
            Changed?.Invoke();
        }

        void CancelActiveRoutines()
        {
            if (resolveRoutine != null) { StopCoroutine(resolveRoutine); resolveRoutine = null; }
            if (pollRoutine != null) { StopCoroutine(pollRoutine); pollRoutine = null; }
            if (translateRoutine != null) { StopCoroutine(translateRoutine); translateRoutine = null; }
            resolving = false;
            translating = false;
            submittingTranscription = false;
        }

        void HideDisplay()
        {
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
            if (!displayRoot) return;
            bool videoVisible = player && player.HasFrame && !VirtualEnvironmentManager.ScreenHiddenForTransition &&
                !Relighted.GetNotInFeedOrJustSwitchedToAFeedButNoVideoPlaying();
            bool hasTrackCues = activeTrack != null && activeTrack.Cues.Count > 0;
            bool hasNativeCue = !hasTrackCues && !string.IsNullOrEmpty(nativeLiveCueText);
            if (!enabledPref || !videoVisible || (!hasTrackCues && !hasNativeCue))
            {
                HideDisplay();
                return;
            }

            long ptsMs = Math.Max(0L, player.PositionMs);
            bool seekReset = lastPtsMs >= 0 && (ptsMs < lastPtsMs - 150 || ptsMs - lastPtsMs > 900);
            lastPtsMs = ptsMs;
            if (seekReset)
            {
                previousCuePlan = null;
                currentCuePlan = null;
                lastCueSignature = "";
            }

            if (hasTrackCues)
            {
                activeTrack.GetActiveCues(ptsMs, activeCues);
            }
            else
            {
                activeCues.Clear();
                nativeCueScratch.Id = "native:" + nativeLiveCueText.GetHashCode();
                nativeCueScratch.StartMs = ptsMs;
                nativeCueScratch.EndMs = ptsMs + 1000L;
                nativeCueScratch.Text = nativeLiveCueText;
                nativeCueScratch.Translation = "";
                activeCues.Add(nativeCueScratch);
            }
            if (activeCues.Count == 0)
            {
                HideCueVisuals();
                return;
            }

            bool inPano = player && player.IsPanoMode.Value;
            bool isStereo = manager && manager.DisplaysStereo;
            if (isStereo != lastStereoState || placementMode != lastPlanMode || inPano != lastInPano)
            {
                lastStereoState = isStereo;
                lastPlanMode = placementMode;
                lastInPano = inPano;
                currentCuePlan = null;
                lastCueSignature = "";
            }

            var head = ResolveHead(out float ipd);
            bool distShifted = false;
            if (!inPano && isStereo && head)
            {
                var flatScreen = ResolveFlatScreen();
                if (flatScreen)
                {
                    float d = Vector3.Distance(head.position, flatScreen.position);
                    distShifted = lastPlannedScreenDist > 0f && Mathf.Abs(d - lastPlannedScreenDist) > 0.08f;
                }
            }

            string signature = BuildCueSignature(activeCues);
            if (!string.Equals(signature, lastCueSignature, StringComparison.Ordinal) || distShifted || (!inPano && !currentCuePlan.HasValue))
            {
                bool cueChanged = !string.Equals(signature, lastCueSignature, StringComparison.Ordinal);
                lastCueSignature = signature;
                if (cueChanged) ApplyCueTextAndLayout(activeCues);
                if (!inPano)
                {
                    var geom = BuildGeometry(head, ipd);
                    lastPlannedScreenDist = geom.ScreenM;
                    var primaryCue = activeCues[0];
                    var depthFrames = activeTrack != null ? activeTrack.DepthFrames : EmptyDepthFrames;
                    var plan = SubtitlePlanner.PlanCue(primaryCue, depthFrames,
                        new Vector4(0.18f, 0.78f, 0.82f, 0.96f), geom, isStereo, previousCuePlan, seekReset);
                    currentCuePlan = plan;
                    previousCuePlan = plan;
                }
            }

            UpdateWorldPlacement();

            if (plateRect && !plateRect.gameObject.activeSelf)
                plateRect.gameObject.SetActive(true);
            if (!displayRoot.gameObject.activeSelf)
                displayRoot.gameObject.SetActive(true);
        }

        static string BuildCueSignature(List<SubtitleCue> cues)
        {
            if (cues.Count == 1) return cues[0].Id;
            var sb = new StringBuilder();
            for (int i = 0; i < cues.Count; i++)
            {
                if (i > 0) sb.Append('|');
                sb.Append(cues[i].Id);
            }
            return sb.ToString();
        }

        void ApplyCueTextAndLayout(List<SubtitleCue> cues)
        {
            var primarySb = new StringBuilder();
            var transSb = new StringBuilder();
            for (int i = 0; i < cues.Count; i++)
            {
                if (!string.IsNullOrEmpty(cues[i].Text))
                {
                    if (primarySb.Length > 0) primarySb.Append('\n');
                    primarySb.Append(cues[i].Text);
                }
                if (!string.IsNullOrEmpty(cues[i].Translation))
                {
                    if (transSb.Length > 0) transSb.Append('\n');
                    transSb.Append(cues[i].Translation);
                }
            }

            string primary = primarySb.ToString();
            string translation = transSb.ToString();
            const float maxTextWidth = 1280f;
            const float padX = 32f, padY = 14f, lineGap = 6f;

            ApplyTextStyling();
            primaryText.text = primary;
            Vector2 pSize = primaryText.GetPreferredValues(primary, maxTextWidth, 0f);
            float pW = Mathf.Clamp(pSize.x, 40f, maxTextWidth);
            float pH = Mathf.Max(SizePx[sizeTier] * 1.25f, pSize.y);

            bool hasTrans = !string.IsNullOrEmpty(translation);
            translationText.gameObject.SetActive(hasTrans);
            float tW = 0f, tH = 0f;
            if (hasTrans)
            {
                translationText.text = translation;
                Vector2 tSize = translationText.GetPreferredValues(translation, maxTextWidth, 0f);
                tW = Mathf.Clamp(tSize.x, 40f, maxTextWidth);
                tH = Mathf.Max(SizePx[sizeTier] * 1.05f, tSize.y);
            }

            float contentW = Mathf.Max(pW, tW);
            float contentH = hasTrans ? (pH + lineGap + tH) : pH;
            float plateW = Mathf.Clamp(contentW + padX * 2f, 140f, CanvasSize.x - 16f);
            float plateH = Mathf.Clamp(contentH + padY * 2f, 54f, CanvasSize.y - 12f);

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
            if (player && player.FlatOverlayVisible && player.FlatScreenAnchorTransform)
                return player.FlatScreenAnchorTransform;
            return Relighted.GetScreenTransform();
        }

        StereoSubtitleGeometry BuildGeometry(Transform head, float ipdM)
        {
            var g = StereoSubtitleGeometry.Defaults;
            g.IpdM = ipdM;
            g.Mode = placementMode;
            var screen = ResolveFlatScreen();
            if (head && screen)
            {
                float dist = Vector3.Distance(head.position, screen.position);
                if (dist > 0.35f && dist < 12f) g.ScreenM = dist;
                float w = Mathf.Abs(screen.lossyScale.x);
                if (w > 0.2f && w < 20f) g.WidthM = w;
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

            float screenH = Mathf.Max(0.25f, Mathf.Abs(screen.lossyScale.y));
            float screenDist = Mathf.Max(0.6f, Vector3.Distance(head.position, screen.position));
            var plan = currentCuePlan ?? new SubtitleCuePlan { InPicture = placementMode != SubtitlePlacementMode.Fixed, ZM = screenDist };
            bool inPicture = plan.InPicture;

            // Anchor scale and world position directly to the screen plane so 2D/3D flat subtitles
            // stay rock-solid in world space and never swim or resize when the viewer moves their head.
            float venueScale = FixedVenueAdapter.ActiveScreenScale;
            float anchoredScale = Mathf.Clamp(screenH * 0.00105f, 0.00045f * venueScale, 0.0022f * venueScale);
            float plateWorldHalfH = (plateRect ? plateRect.sizeDelta.y : 72f) * 0.5f * anchoredScale;
            float depthPull = (lastStereoState && inPicture && lastPlannedScreenDist > 0.25f)
                ? Mathf.Clamp(lastPlannedScreenDist - plan.ZM, 0.014f, 0.35f)
                : 0.014f;
            float yOffset;
            if (inPicture)
            {
                yOffset = -screenH * 0.37f;
            }
            else
            {
                var uiCtrl = PlayerApp.GetUIController();
                bool hasBar = TryProjectBottomChromeOntoSubtitlePlane(
                    head, screen, depthPull, uiCtrl, out float barTopY, out float barBottomY);
                yOffset = ScreenCurvatureRules.ResolveBelowScreenSubtitleY(
                    screenH, plateWorldHalfH, hasBar, barTopY, barBottomY);
            }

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
            out float barTopY, out float barBottomY)
        {
            barTopY = 0f;
            barBottomY = 0f;
            if (!head || !screen || !uiCtrl || !uiCtrl.ChromeVisible || uiCtrl.ChromeAlpha <= 0.05f)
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

            Vector3 planeOrigin = screen.position - screen.forward * depthPull;
            Vector3 planeNormal = screen.forward;
            Vector3 screenUp = screen.up;
            float worldHalfH = localHalfH * Mathf.Abs(barTr.lossyScale.y);
            Vector3 barCenter = barTr.position;
            Vector3 barUp = barTr.up;

            return TryProjectPointOntoPlaneY(head.position, barCenter + barUp * worldHalfH, planeOrigin, planeNormal, screenUp, out barTopY) &&
                   TryProjectPointOntoPlaneY(head.position, barCenter - barUp * worldHalfH, planeOrigin, planeNormal, screenUp, out barBottomY);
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
            if (!float.IsFinite(t) || t <= 0.05f || t > 20f) return false;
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
            float desiredPitch = Mathf.Clamp(headDownPitch + pitchOffset, -55f, 45f);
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
            if (displayRoot) Destroy(displayRoot.gameObject);
        }
    }
}
