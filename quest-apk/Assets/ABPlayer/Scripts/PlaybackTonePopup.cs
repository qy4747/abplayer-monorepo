using System;
using System.Collections.Generic;
using Oculus.Interaction;
using Oculus.Interaction.Surfaces;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;
using Tone = ABPlayer.MyVulkanSurfacePlugin.PictureTone;
using QualityTier = ABPlayer.MyVulkanSurfacePlugin.PlaybackQualityTier;

namespace ABPlayer
{
    /// <summary>
    /// Unified frosted-glass Quality, Playback Speed &amp; Picture Tone popup
    /// (清晰度: Auto / 4K / 1080P60 / 1080P / 720P + 倍速: 0.5x..2.0x + 色调预设 &amp; 五通道微调)
    /// using ABPlayer's 3-node Quest-safe raycast &amp; Underlay -5 overlay architecture.
    /// </summary>
    public sealed class PlaybackTonePopup : MonoBehaviour
    {
#if ABPLAYER_PICO
        bool showPicoHdrRow;
        float HdrRowOffset => showPicoHdrRow ? 46f : 0f;
        Vector2 PanelSize => new(680f, 466f + HdrRowOffset);
#else
        static readonly Vector2 PanelSize = new(680f, 654f);
        const float HdrRowOffset = 0f;
#endif
        const float PadX = 28f;
        const float ControlX = 116f;
        const float ControlWidth = 680f - ControlX - PadX;
        static readonly string[] ChannelLabels = { "亮度", "对比度", "色温", "色调", "饱和度", "锐化" };
        static readonly string[] PresetLabels = { "原色", "暖色", "冷色" };
        static readonly string[] SrLabels = { "关", "自动", "Anime4K" };
        static readonly string[] VfiLabels = { "关", "端侧补帧", "PC AI 补帧" };
        static readonly float[] SpeedChoices = { 0.5f, 0.75f, 1.0f, 1.25f, 1.5f, 2.0f };
        static readonly string[] SpeedLabels = { "0.5x", "0.75x", "1.0x", "1.25x", "1.5x", "2.0x" };
        static readonly (string key, string label)[] DefaultQualities =
        {
            ("auto", "自动"),
            ("4k", "4K"),
            ("1080p60", "1080P60"),
            ("1080p", "1080P"),
            ("720p", "720P")
        };

        CatalogAppearance cachedStyle;
        MyVulkanSurfacePlugin player;
        VideoPlayerManager manager;
        TopBarPanelView topBar;
        FloatingOverlayHost host;
        RectTransform front;
        RectTransform qualityPillsHost;
        readonly List<Button> qualityButtons = new();
        readonly List<string> qualityKeys = new();
        readonly List<string> qualityDisplayLabels = new();
        readonly List<bool> qualityAvailabilities = new();
        string lastQualitySignature = "";
        TMP_Text qualityHint;
        (PlaybackSourceDescriptor source, bool ready, int width, int height, float fps) displayedStream;
        readonly Button[] speedButtons = new Button[6];
        readonly Button[] srButtons = new Button[3];
        readonly Button[] vfiButtons = new Button[3];
        TMP_Text enhanceBadge;
        TMP_Text enhanceHint;
#if ABPLAYER_PICO
        Button hdrAutoButton;
        Button hdrForceSdrButton;
        TMP_Text hdrStatusBadge;
        Button sdrCalibratedButton;
        Button sdrNativeGamutButton;
        TMP_Text sdrColorHint;
        internal TMP_Text OutputLabel => enhanceBadge;
#endif
        readonly Button[] presetButtons = new Button[3];
        readonly Slider[] sliders = new Slider[MyVulkanSurfacePlugin.PictureChannelCount];
        readonly TMP_Text[] valueLabels = new TMP_Text[MyVulkanSurfacePlugin.PictureChannelCount];
        Button resetButton;
        Action<string> feedbackSink;
        bool syncing, dirty;

        public bool IsOpen => host != null && host.IsOpen;
        public bool IsHovered => host != null && host.IsHovered;
        public RectTransform Front => front;
        public BoxCollider HitCollider => host?.HitCollider;

        internal void Initialize(CatalogHomeView catalog, MyVulkanSurfacePlugin videoPlayer, TopBarPanelView owner) =>
            Initialize(catalog ? catalog.Style : CatalogAppearance.Active,
                FloatingOverlayHost.ResolveSharedUiParent(catalog, owner), videoPlayer, PlayerApp.GetVideoPlayerManager(), owner, null);

        internal void Initialize(CatalogAppearance style, Transform sharedUiParent, MyVulkanSurfacePlugin videoPlayer, TopBarPanelView owner) =>
            Initialize(style, sharedUiParent, videoPlayer, PlayerApp.GetVideoPlayerManager(), owner, null);

        internal void Initialize(CatalogAppearance style, Transform sharedUiParent, MyVulkanSurfacePlugin videoPlayer,
            VideoPlayerManager playerManager, TopBarPanelView owner, Action<string> onFeedback = null)
        {
            player = videoPlayer;
            manager = playerManager ? playerManager : PlayerApp.GetVideoPlayerManager();
            topBar = owner;
            feedbackSink = onFeedback;
            cachedStyle = style ? style : CatalogAppearance.Active;
#if ABPLAYER_PICO
            showPicoHdrRow = player && player.IsPicoSpaceProDevice;
#endif

            host = new FloatingOverlayHost(
                "Tone popup root", "Tone popup",
                PanelSize, PanelSize,
                sortingOrderOffset: 20,
                captureLayer: OverlayCaptureLayers.PlaybackPopover,
                style: cachedStyle,
                sharedUiParent: sharedUiParent,
                owner: topBar);
            front = host.Front;

            BuildBody(cachedStyle);
            if (player)
            {
                player.PictureSettingsChanged += RefreshVisuals;
                player.QualityChanged += OnQualityChanged;
                player.SpeedChanged += RefreshVisuals;
#if ABPLAYER_PICO
                player.HdrStateChanged += RefreshVisuals;
#endif
            }
            VideoEnhanceController.StateChanged += RefreshVisuals;
            RefreshVisuals();
        }

        void OnQualityChanged(QualityTier _) => RefreshVisuals();

        void BuildBody(CatalogAppearance style)
        {
            float w = PanelSize.x;

            // Header row
            var heading = PanelText(front, "Tone heading", "画质与色调", 22f, style.ink);
            heading.font = style.cardTemplate.Title.font;
            heading.fontStyle = FontStyles.Bold;
            Box(heading.rectTransform, PadX, 18f, 240f, 34f);

            var formatBtn = PillButton(front, "空间格式", () =>
            {
                Haptics.Click();
                Close();
                topBar?.FormatPopup?.Open();
            }, style, false, false, 16.5f);
            formatBtn.name = "空间格式";
            Box((RectTransform)formatBtn.transform, w - PadX - 96f - 10f - 110f - 10f - 112f, 17f, 112f, 36f);

            resetButton = PillButton(front, "恢复默认", () =>
            {
                Haptics.Click();
                dirty = true;
                player?.ResetPictureSettings();
            }, style, false, false, 16.5f);
            resetButton.name = "恢复默认";
            Box((RectTransform)resetButton.transform, w - PadX - 96f - 10f - 110f, 17f, 110f, 36f);

            var closeBtn = PillButton(front, "× 关闭", () => { Haptics.Click(); Close(); }, style, false, false, 16.5f);
            closeBtn.name = "关闭";
            Box((RectTransform)closeBtn.transform, w - PadX - 96f, 17f, 96f, 36f);

#if ABPLAYER_PICO
            var tabs = new PicoUiTabs(front, style, PadX, 68, w - 2 * PadX, 42, 18,
                "播放与增强", "色彩与锐化");
            tabs.Changed = () =>
            {
                bool color = tabs.Index == 1;
                resetButton.gameObject.SetActive(color);
                Box((RectTransform)formatBtn.transform, w - PadX - 106f - 112f - (color ? 120f : 0f), 17f, 112f, 36f);
            };
            tabs.Changed();
            int firstControl = front.childCount;
#endif
            // Row 1: Dynamic Quality selector (自动 / 4K / 1080P60 / 1080P / 720P...)
            var qLbl = PanelText(front, "Quality label", "清晰度", 17.5f, new Color(1f, 1f, 1f, .92f));
            qLbl.fontStyle = FontStyles.Bold;
            Box(qLbl.rectTransform, PadX, 74f, 82f, 32f);
            qualityPillsHost = Rect(front, "Quality pills");
            Box(qualityPillsHost, ControlX, 70f, ControlWidth, 38f);
            RebuildQualityPillsIfNeeded();

            qualityHint = PanelText(front, "Quality hint", "", 15.5f, new Color(1f, 1f, 1f, .9f));
            Box(qualityHint.rectTransform, ControlX, 109f, ControlWidth, 27f);

            // Row 2: Playback Speed (0.5x .. 2.0x)
            var spLbl = PanelText(front, "Speed label", "倍速", 17.5f, new Color(1f, 1f, 1f, .92f));
            spLbl.fontStyle = FontStyles.Bold;
            Box(spLbl.rectTransform, PadX, 142f, 82f, 32f);
            const float speedGap = 8f;
            float speedPillW = (ControlWidth - speedGap * (SpeedLabels.Length - 1)) / SpeedLabels.Length;
            for (int i = 0; i < SpeedLabels.Length; i++)
            {
                float targetSpeed = SpeedChoices[i];
                string cap = SpeedLabels[i];
                var btn = PillButton(front, cap, () => SelectSpeed(targetSpeed, cap), style, false, false, 15f);
                btn.name = "倍速_" + cap;
                Box((RectTransform)btn.transform, ControlX + i * (speedPillW + speedGap), 138f, speedPillW, 36f);
                speedButtons[i] = btn;
            }

            // Row 2b: On-device / PC Super-Resolution (<1080p)
            var srLbl = PanelText(front, "SR label", "低清超分", 17.5f, new Color(1f, 1f, 1f, .92f));
            srLbl.fontStyle = FontStyles.Bold;
            Box(srLbl.rectTransform, PadX, 188f, 84f, 32f);
            for (int i = 0; i < SrLabels.Length; i++)
            {
                var mode = (VideoSuperResMode)i;
#if ABPLAYER_PICO
                if (mode == VideoSuperResMode.Anime && PicoDevice.Platform == HeadsetPlatformId.Pico4) continue;
#endif
                string cap = SrLabels[i];
                var btn = PillButton(front, cap, () => SelectSrMode(mode, cap), style, false, false, 15.5f);
                btn.name = "超分_" + cap;
                Box((RectTransform)btn.transform, ControlX + i * 102f, 184f, 94f, 36f);
                srButtons[i] = btn;
            }
#if ABPLAYER_PICO
            var output = Rect(tabs[0], "Active output");
            Box(output, PadX, PanelSize.y - 62, w - 2 * PadX, 42);
            RoundedSurface(output, new Color(0f, 0f, 0f, .18f), 21, false);
            enhanceBadge = PanelText(output, "Output label", "当前输出   等待画面", 17f, style.ink, true);
            Stretch(enhanceBadge.rectTransform);
#else
            enhanceBadge = PanelText(front, "Enhance badge", "原画直出", 15f, new Color(0.72f, 0.93f, 1f, .95f));
            enhanceBadge.alignment = TextAlignmentOptions.MidlineRight;
            enhanceBadge.fontStyle = FontStyles.Bold;
            enhanceBadge.enableAutoSizing = true;
            enhanceBadge.fontSizeMin = 12f;
            enhanceBadge.fontSizeMax = 15f;
            Box(enhanceBadge.rectTransform, ControlX + 312f, 186f, ControlWidth - 312f, 32f);
#endif

            // Row 2c: Frame Interpolation (1:1 VSync On-device MEMC + PC realtime AI stream)
            var vfiLbl = PanelText(front, "VFI label", "流畅补帧", 17.5f, new Color(1f, 1f, 1f, .92f));
            vfiLbl.fontStyle = FontStyles.Bold;
            Box(vfiLbl.rectTransform, PadX, 232f, 84f, 32f);
            float[] vfiWidths = { 84f, 152f, 162f };
            float vfiX = ControlX;
            for (int i = 0; i < VfiLabels.Length; i++)
            {
                var mode = (VideoFrameInterpMode)i;
#if ABPLAYER_PICO
                if (mode == VideoFrameInterpMode.OnDevice && PicoDevice.Platform == HeadsetPlatformId.Pico4) continue;
#endif
                string cap = VfiLabels[i];
                var btn = PillButton(front, cap, () => SelectVfiMode(mode, cap), style, false, false, 15f);
                btn.name = "补帧_" + cap;
                Box((RectTransform)btn.transform, vfiX, 228f, vfiWidths[i], 36f);
                vfiX += vfiWidths[i] + 10f;
                vfiButtons[i] = btn;
            }
            enhanceHint = PanelText(front, "Enhance hint", "", 14.5f, new Color(1f, 1f, 1f, .78f));
            enhanceHint.enableAutoSizing = true;
            enhanceHint.fontSizeMin = 12f;
            enhanceHint.fontSizeMax = 14.5f;
            Box(enhanceHint.rectTransform, ControlX, 268f, ControlWidth, 24f);

#if ABPLAYER_PICO
            // Row 2d: PICO Space Pro (B3110) 10-bit HDR Direct Output & RGBA16F Feathered Free-Screen toggle
            if (showPicoHdrRow)
            {
                var hdrLbl = PanelText(front, "HDR label", "HDR 直出", 17.5f, new Color(1f, 1f, 1f, .92f));
                hdrLbl.fontStyle = FontStyles.Bold;
                Box(hdrLbl.rectTransform, PadX, 304f, 84f, 32f);

                hdrAutoButton = PillButton(front, "自动", () => SelectHdrPreference(HdrOutputPreference.Auto, "自动"), style, false, false, 15f);
                hdrAutoButton.name = "HDR_自动";
                Box((RectTransform)hdrAutoButton.transform, ControlX, 300f, 84f, 36f);

                hdrForceSdrButton = PillButton(front, "仅 SDR", () => SelectHdrPreference(HdrOutputPreference.ForceSdr, "仅 SDR"), style, false, false, 15f);
                hdrForceSdrButton.name = "HDR_仅SDR";
                Box((RectTransform)hdrForceSdrButton.transform, ControlX + 94f, 300f, 96f, 36f);

                hdrStatusBadge = PanelText(front, "HDR badge", "SDR 8-bit", 14.5f, new Color(0.98f, 0.87f, 0.56f, .95f));
                hdrStatusBadge.alignment = TextAlignmentOptions.MidlineRight;
                hdrStatusBadge.fontStyle = FontStyles.Bold;
                hdrStatusBadge.enableAutoSizing = true;
                hdrStatusBadge.fontSizeMin = 11.5f;
                hdrStatusBadge.fontSizeMax = 14.5f;
                Box(hdrStatusBadge.rectTransform, ControlX + 200f, 302f, ControlWidth - 200f, 32f);
            }
            tabs.TakeSection(0, firstControl, 60);

            if (showPicoHdrRow)
            {
                var sdrLbl = PanelText(front, "SDR color label", "SDR 色彩", 17.5f, new Color(1f, 1f, 1f, .92f));
                sdrLbl.fontStyle = FontStyles.Bold;
                Box(sdrLbl.rectTransform, PadX, 350f, 84f, 32f);

                sdrCalibratedButton = PillButton(front, "标准 Rec.709", () => SelectSdrColorCalibration(true, "标准 Rec.709"), style, false, false, 15f);
                sdrCalibratedButton.name = "SDR色彩_标准";
                Box((RectTransform)sdrCalibratedButton.transform, ControlX, 346f, 132f, 36f);

                sdrNativeGamutButton = PillButton(front, "原生广色域", () => SelectSdrColorCalibration(false, "原生广色域"), style, false, false, 15f);
                sdrNativeGamutButton.name = "SDR色彩_广色域";
                Box((RectTransform)sdrNativeGamutButton.transform, ControlX + 142f, 346f, 120f, 36f);

                sdrColorHint = PanelText(front, "SDR color hint", "色准校准", 14f, new Color(1f, 1f, 1f, .76f));
                sdrColorHint.alignment = TextAlignmentOptions.MidlineRight;
                sdrColorHint.enableAutoSizing = true;
                sdrColorHint.fontSizeMin = 11.5f;
                sdrColorHint.fontSizeMax = 14f;
                Box(sdrColorHint.rectTransform, ControlX + 272f, 348f, ControlWidth - 272f, 32f);
                tabs.TakeSection(1, firstControl, 130 - 346);
            }
#else
            // Hairline divider separating Stream Quality/Enhance from Picture Tone
            var divider = Rect(front, "Header divider");
            Box(divider, PadX, 304f + HdrRowOffset, w - PadX * 2f, 1.5f);
            Surface(divider, new Color(1f, 1f, 1f, .22f), false, null);
#endif

            // Row 3: Tone Preset pills row
            var presetLbl = PanelText(front, "Preset label", "色调预设", 17.5f, new Color(1f, 1f, 1f, .92f));
            presetLbl.fontStyle = FontStyles.Bold;
            Box(presetLbl.rectTransform, PadX, 320f + HdrRowOffset, 84f, 32f);

            for (int i = 0; i < PresetLabels.Length; i++)
            {
                var preset = (Tone)i;
                var btn = PillButton(front, PresetLabels[i], () =>
                {
                    Haptics.Click();
                    dirty = true;
                    player?.SetPictureTone(preset);
                }, style, false, false, 16.5f);
                btn.name = PresetLabels[i];
                Box((RectTransform)btn.transform, ControlX + i * 134f, 316f + HdrRowOffset, 122f, 36f);
                presetButtons[i] = btn;
            }

            // Keep the existing popup bounds and ray hit heights.
            for (int ch = 0; ch < MyVulkanSurfacePlugin.PictureChannelCount; ch++)
            {
                int channel = ch;
                float rowY = 360f + HdrRowOffset + ch * 46f;
                string label = ChannelLabels[ch];

                var nameTxt = PanelText(front, label + " label", label, 18f, Color.white);
                nameTxt.fontStyle = FontStyles.Bold;
                Box(nameTxt.rectTransform, PadX, rowY + 4f, 72f, 34f);

                var minus = PillButton(front, "-", () => Step(channel, -5), style, false, false, 22f);
                minus.name = label + "-";
                var minusTxt = minus.GetComponentInChildren<TMP_Text>(true);
                if (minusTxt) minusTxt.fontStyle = FontStyles.Bold;
                Box((RectTransform)minus.transform, ControlX, rowY + 4f, 36f, 34f);

                sliders[ch] = BuildSlider(front, label + "滑块", ControlX + 46f, rowY + 4f, 338f, 34f, ch, val =>
                {
                    if (syncing || !player) return;
                    dirty = true;
                    player.SetPictureValue(channel, Mathf.RoundToInt(val), persist: true);
                });

                var plus = PillButton(front, "+", () => Step(channel, 5), style, false, false, 22f);
                plus.name = label + "+";
                var plusTxt = plus.GetComponentInChildren<TMP_Text>(true);
                if (plusTxt) plusTxt.fontStyle = FontStyles.Bold;
                Box((RectTransform)plus.transform, ControlX + 394f, rowY + 4f, 36f, 34f);

                var readout = PanelText(front, label + " value", "0", 16.5f, new Color(1f, 1f, 1f, .92f));
                readout.alignment = TextAlignmentOptions.MidlineRight;
                Box(readout.rectTransform, ControlX + 436f, rowY + 4f, 100f, 34f);
                valueLabels[ch] = readout;
            }
#if ABPLAYER_PICO
            tabs.TakeSection(1, firstControl, 130 - 316);
#endif
        }

        void SelectSpeed(float speed, string label)
        {
            Haptics.Click();
            player?.SetPlaybackSpeed(speed, persist: false);
            feedbackSink?.Invoke($"播放倍速：{label}");
            RefreshVisuals();
        }

        static void SetEnhancePill(Button button, bool available, bool selected)
        {
            if (!button) return;
            if (button.interactable != available)
            {
                button.interactable = available;
                button.GetComponent<ButtonHoverColorEffect>().enabled = available;
                if (!button.TryGetComponent<CanvasGroup>(out var group)) group = button.gameObject.AddComponent<CanvasGroup>();
                group.alpha = available ? 1f : .42f;
            }
            SetPillSelected(button, available && selected);
        }

        void SelectSrMode(VideoSuperResMode mode, string label)
        {
            if (!srButtons[(int)mode].interactable) return;
            Haptics.Click();
            var enh = VideoEnhanceController.Instance;
            if (enh == null) return;
#if ABPLAYER_PICO
            if (player && mode != VideoSuperResMode.Off && mode != enh.SrPreference)
                player.EnsureLoadingHudAttached().FirstEnable(mode == VideoSuperResMode.Anime
                    ? PlaybackLoadingHud.Badge.Anime : PlaybackLoadingHud.Badge.Sr);
#endif
            enh.SetSrPreference(mode, persist: true);
            feedbackSink?.Invoke($"低清超分：{label}");
            RefreshVisuals();
        }

        void SelectVfiMode(VideoFrameInterpMode mode, string label)
        {
            if (!vfiButtons[(int)mode].interactable) return;
            Haptics.Click();
            var enh = VideoEnhanceController.Instance;
            if (enh == null) return;
#if ABPLAYER_PICO
            if (player && mode != VideoFrameInterpMode.Off && mode != enh.VfiPreference)
                player.EnsureLoadingHudAttached().FirstEnable(PlaybackLoadingHud.Badge.Motion);
#endif
            enh.SetVfiPreference(mode, persist: true);
            string tip = enh.CurrentDecision != null && !string.IsNullOrEmpty(enh.CurrentDecision.StatusReason)
                ? $"流畅补帧：{label}（{enh.CurrentDecision.StatusReason}）"
                : $"流畅补帧：{label}";
            feedbackSink?.Invoke(tip);
            RefreshVisuals();
        }

#if ABPLAYER_PICO
        void SelectHdrPreference(HdrOutputPreference preference, string label)
        {
            if (!player) return;
            Haptics.Click();
            dirty = true;
            if (preference == HdrOutputPreference.Auto && preference != player.HdrPreference)
                player.EnsureLoadingHudAttached().FirstEnable(PlaybackLoadingHud.Badge.Hdr);
            player.SetHdrOutputPreference(preference, persist: true);
            feedbackSink?.Invoke($"HDR 直出：{label}（{player.ActiveHdrStatusBadge}）");
            RefreshVisuals();
        }

        void SelectSdrColorCalibration(bool calibrated, string label)
        {
            if (!player) return;
            Haptics.Click();
            dirty = true;
            player.SetSdrColorCalibration(calibrated, persist: true);
            feedbackSink?.Invoke($"SDR 色彩：{label}");
            RefreshVisuals();
        }
#endif

        void SelectQualityKey(string key, string label, bool available, bool requiresLogin, bool requiresVip)
        {
            Haptics.Click();
            if (!available)
            {
                feedbackSink?.Invoke(requiresLogin
                    ? $"{label} 需要先在设置登录 B站"
                    : requiresVip
                        ? $"{label} 需要 B站大会员"
                        : $"当前片源暂不支持 {label}");
                return;
            }
            if (manager?.ActiveSourceDescriptor?.IsBilibiliLive == true)
            {
                if (manager.ReloadWithPreferredQuality(liveKey: key))
                    feedbackSink?.Invoke($"正在切换直播画质 · {label}");
                return;
            }
            string prevKey = player ? player.CurrentQualityKey : "auto";
            player?.SetPreferredQualityKey(key, persist: true);
            if (!manager) manager = PlayerApp.GetVideoPlayerManager();
            bool reloaded = manager != null && manager.ReloadWithPreferredQuality(prevKey);
#if ABPLAYER_PICO
            if (reloaded && player && key?.EndsWith("_hdr", StringComparison.Ordinal) == true)
                player.EnsureLoadingHudAttached().FirstEnable(PlaybackLoadingHud.Badge.Hdr);
#endif
            feedbackSink?.Invoke(reloaded ? $"正在切换至{label}" : $"清晰度偏好 · {label}");
            RefreshVisuals();
        }

        static string FormatQualityLabel(string key, string rawLabel)
        {
            if (!string.IsNullOrWhiteSpace(rawLabel)) return rawLabel.Trim();
            string norm = MyVulkanSurfacePlugin.NormalizeQualityKey(key);
            bool hdr = norm.EndsWith("_hdr", StringComparison.Ordinal);
            string baseKey = hdr ? norm.Substring(0, norm.Length - 4) : norm;
            string label = baseKey switch
            {
                "auto" => "自动",
                "8k" => "8K",
                "4k" => "4K",
                "2k" => "2K",
                "1080p60" => "1080P60",
                "1080p" => "1080P",
                "720p60" => "720P60",
                "720p" => "720P",
                "480p" => "480P",
                "360p" => "360P",
                _ => string.IsNullOrWhiteSpace(key) ? "自动" : key.Trim().ToUpperInvariant()
            };
            return hdr ? label + " HDR" : label;
        }

        void RebuildQualityPillsIfNeeded()
        {
            if (!qualityPillsHost || cachedStyle == null) return;
            if (!manager) manager = PlayerApp.GetVideoPlayerManager();
            var dynamicList = manager != null ? manager.AvailableQualities : null;
            var entries = new List<(string key, string label, bool available, bool requiresLogin, bool requiresVip)>(7)
            {
                ("auto", "自动", true, false, false)
            };
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "auto" };

            if (dynamicList != null && dynamicList.Count > 0)
            {
                // Prioritize playable tiers so unavailable VIP placeholders never evict actual playable lower qualities.
                var candidates = new List<(string key, string label, bool available, bool requiresLogin, bool requiresVip)>();
                for (int i = 0; i < dynamicList.Count; i++)
                {
                    var opt = dynamicList[i];
                    if (opt == null) continue;
                    string normKey = MyVulkanSurfacePlugin.NormalizeQualityKey(opt.Key);
                    if (string.IsNullOrEmpty(normKey) || !seen.Add(normKey)) continue;
                    candidates.Add((normKey, FormatQualityLabel(normKey, opt.Label), opt.Available, opt.RequiresLogin, opt.RequiresVip));
                }
                int availableCount = 0;
                for (int i = 0; i < candidates.Count; i++) if (candidates[i].available) availableCount++;
                int unavailableBudget = Math.Max(0, 6 - availableCount);
                for (int i = 0; i < candidates.Count && entries.Count < 7; i++)
                {
                    if (candidates[i].available)
                    {
                        entries.Add(candidates[i]);
                    }
                    else if (unavailableBudget > 0)
                    {
                        entries.Add(candidates[i]);
                        unavailableBudget--;
                    }
                }
            }
            else if (manager?.ActiveSourceDescriptor?.Source != ExternalSourceRules.SourceId)
            {
                for (int i = 1; i < DefaultQualities.Length; i++)
                    entries.Add((DefaultQualities[i].key, DefaultQualities[i].label, true, false, false));
            }

            var sigSb = new System.Text.StringBuilder();
            for (int i = 0; i < entries.Count; i++)
            {
                if (i > 0) sigSb.Append('|');
                sigSb.Append(entries[i].key).Append(':').Append(entries[i].label)
                     .Append(':').Append(entries[i].available ? '1' : '0')
                     .Append(':').Append(entries[i].requiresLogin ? '1' : '0')
                     .Append(':').Append(entries[i].requiresVip ? '1' : '0');
            }
            string sig = sigSb.ToString();
            if (sig == lastQualitySignature && qualityButtons.Count == entries.Count)
                return;

            lastQualitySignature = sig;
            Clear(qualityPillsHost);
            qualityButtons.Clear();
            qualityKeys.Clear();
            qualityDisplayLabels.Clear();
            qualityAvailabilities.Clear();

            int count = entries.Count;
            float gap = count >= 7 ? 5f : (count >= 6 ? 6f : 10f);
            float pillW = (ControlWidth - gap * (count - 1)) / Math.Max(1, count);
            float fontSize = count >= 7 ? 12.5f : (count >= 6 ? 13.5f : 15f);
            for (int i = 0; i < count; i++)
            {
                var entry = entries[i];
                var btn = PillButton(qualityPillsHost, entry.label,
                    () => SelectQualityKey(entry.key, entry.label, entry.available, entry.requiresLogin, entry.requiresVip),
                    cachedStyle, false, false, fontSize);
                btn.name = "清晰度_" + entry.label;
                if (count == 1) btn.interactable = false;
                var txt = btn.GetComponentInChildren<TMP_Text>(true);
#if ABPLAYER_PICO
                if (txt)
                {
                    string label = entry.label;
                    if (entries.Exists(q => q.key == entry.key + "_hdr") && !label.EndsWith(" SDR", StringComparison.Ordinal))
                        label += " SDR";
                    if (label.EndsWith(" HDR", StringComparison.Ordinal) || label.EndsWith(" SDR", StringComparison.Ordinal))
                    {
                        if (txt.GetPreferredValues(label).x > pillW - 8)
                            label = label.Substring(0, label.Length - 4) + "\n" + label.Substring(label.Length - 3);
                        txt.text = label;
                    }
                }
#endif
                if (txt && !entry.available) txt.color = new Color(1f, 1f, 1f, 0.45f);
                Box((RectTransform)btn.transform, i * (pillW + gap), 0f, pillW, 38f);
                qualityButtons.Add(btn);
                qualityKeys.Add(entry.key);
                qualityDisplayLabels.Add(entry.label);
                qualityAvailabilities.Add(entry.available);
            }
        }

        static Slider BuildSlider(RectTransform parent, string name, float x, float y, float width, float height,
            int channel, Action<float> onChanged)
        {
            var root = Rect(parent, name);
            Box(root, x, y, width, height);
            // Full-height transparent hit plate so VR ray clicks & drags anywhere along the slider cleanly.
            Surface(root, Color.clear, true, null);

            var track = Rect(root, "Track");
            track.anchorMin = new Vector2(0f, .5f);
            track.anchorMax = new Vector2(1f, .5f);
            track.pivot = new Vector2(.5f, .5f);
            track.offsetMin = new Vector2(8f, -4f);
            track.offsetMax = new Vector2(-8f, 4f);
            RoundedSurface(track, new Color(0f, 0f, 0f, .26f), 4f, false);

            var fillArea = Rect(root, "Fill area");
            fillArea.anchorMin = new Vector2(0f, .5f);
            fillArea.anchorMax = new Vector2(1f, .5f);
            fillArea.pivot = new Vector2(.5f, .5f);
            fillArea.offsetMin = new Vector2(8f, -4f);
            fillArea.offsetMax = new Vector2(-8f, 4f);

            var fill = Rect(fillArea, "Fill");
            fill.anchorMin = Vector2.zero;
            fill.anchorMax = new Vector2(0.5f, 1f);
            fill.offsetMin = fill.offsetMax = Vector2.zero;
            RoundedSurface(fill, new Color(1f, 1f, 1f, .86f), 4f, false);

            bool sharpen = channel == PictureToneRules.SharpenChannel;
            if (!sharpen)
            {
                var centerTick = Rect(root, "Neutral tick");
                centerTick.anchorMin = centerTick.anchorMax = centerTick.pivot = new Vector2(.5f, .5f);
                centerTick.anchoredPosition = Vector2.zero;
                centerTick.sizeDelta = new Vector2(2f, 14f);
                Surface(centerTick, new Color(1f, 1f, 1f, .72f), false, null);
            }

            // Keep handleArea height strictly equal to knob diameter (22px) so Slider's vertical stretch yields an exact circle.
            var handleArea = Rect(root, "Handle slide area");
            handleArea.anchorMin = new Vector2(0f, .5f);
            handleArea.anchorMax = new Vector2(1f, .5f);
            handleArea.pivot = new Vector2(.5f, .5f);
            handleArea.offsetMin = new Vector2(11f, -11f);
            handleArea.offsetMax = new Vector2(-11f, 11f);

            var handle = Rect(handleArea, "Handle");
            handle.sizeDelta = new Vector2(22f, 0f);
            var handleImg = RoundedSurface(handle, Color.white, 11f, true);

            var slider = root.gameObject.AddComponent<Slider>();
            slider.direction = Slider.Direction.LeftToRight;
            slider.transition = Selectable.Transition.None;
            slider.minValue = sharpen ? 0 : MyVulkanSurfacePlugin.PictureMin;
            slider.maxValue = sharpen ? PictureToneRules.SharpenMax : MyVulkanSurfacePlugin.PictureMax;
            slider.wholeNumbers = true;
            slider.fillRect = fill;
            slider.handleRect = handle;
            slider.targetGraphic = handleImg;
            slider.onValueChanged.AddListener(v => onChanged?.Invoke(v));
            return slider;
        }

        void Step(int channel, int delta)
        {
            if (!player) return;
            Haptics.Tick();
            dirty = true;
            player.SetPictureValue(channel, player.GetPictureValue(channel) + delta, persist: true);
        }

        public void Open(Transform customAnchor = null, bool placeAbove = false)
        {
            if (host == null) return;
            RefreshVisuals();
            host.Open(this, player, customAnchor, placeAbove);
        }

        public void Close()
        {
            if (host != null && host.Close(this))
                FlushPrefs();
        }

        void FlushPrefs()
        {
            if (!dirty) return;
            dirty = false;
            var net = PlayerApp.GetNetworkManager();
            if (net == null || !net.Connections.IsPreview) PlayerPrefs.Save();
        }

        public void Toggle(Transform customAnchor = null, bool placeAbove = false)
        {
            if (IsOpen) Close();
            else Open(customAnchor, placeAbove);
        }

        void LateUpdate()
        {
            if (!IsOpen || !player) return;
            host.PlaceAtAnchor(player);
            if (displayedStream != StreamState()) RefreshVisuals();
        }

        (PlaybackSourceDescriptor, bool, int, int, float) StreamState() =>
            (manager?.ActiveSourceDescriptor, player.HasFrame, player.ActiveVideoWidth, player.ActiveVideoHeight, player.ActiveVideoFrameRate);

        internal static string QualityHint(MyVulkanSurfacePlugin player, PlaybackSourceDescriptor source,
            string preference, string label)
        {
            string prefix = $"偏好 {label}";
            if (source != null && ReferenceEquals(source, player.ActiveDescriptor))
            {
#if ABPLAYER_PICO
                if (player.IsNativeHdrOutputActive || player.IsDv5Active)
                    prefix = player.ActiveHdrStatusBadge;
                else if (source.PcHdr == PcHdrRoute.Original) prefix = "HDR 原片 · 头显映射";
                if (source.PcHdr == PcHdrRoute.Compatibility) prefix = "HDR · 电脑转 SDR";
#else
                if (source.PcHdr == PcHdrRoute.Original) prefix = "HDR 原片 · 头显映射";
                if (source.PcHdr == PcHdrRoute.Compatibility) prefix = "HDR · 电脑转 SDR";
#endif
            }
            if (source?.IsBilibiliLive == true)
            {
                var active = source.Qualities.Find(q => q.Key == source.ActiveQuality);
                prefix = $"直播 · {active?.Label}";
                if (source.LivePreference != "auto" && source.LivePreference != source.ActiveQuality)
                    prefix += "（已回退）";
            }
            bool external = source?.Source == ExternalSourceRules.SourceId;
            bool offered = external && preference != "auto" &&
                source.Qualities.Exists(q => q != null && MyVulkanSurfacePlugin.NormalizeQualityKey(q.Key) == preference);
            if (external && source.Qualities.Count == 0)
                prefix = source.Seekable ? "本片未提供可选档位" : "直播 · 自动";
            else if (external && preference != "auto" && !offered)
                prefix += "（本片无此档）";

            int w = player.ActiveVideoWidth, h = player.ActiveVideoHeight;
            if (!player.HasFrame || w <= 0 || h <= 0) return prefix + "  ·  正在读取片源信息";
            if (source?.Source == "bilibili" && !source.IsBilibiliLive)
            {
                var active = source.Qualities.Find(q => q.Key == source.ActiveQuality);
                if (BilibiliClient.BelowRequestedResolution(preference, w, h))
                    prefix += "（已回退）";
                if (active?.Label?.Contains("试看") == true && !prefix.Contains("试看")) prefix += " · 试看";
                else if (preference == "auto" && active?.Qn == 122) prefix += " · SDR 增强";
            }
            float fps = player.ActiveVideoFrameRate;
            string rate = fps > 0f ? fps.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + " fps" : "帧率未知";
            string text = $"{prefix}  ·  实际 {w}×{h}  ·  {rate}";
            if (offered && ExternalSourceRules.BelowRequestedQuality(preference, w, h))
                text += "  ·  低于所选档位";
            return text;
        }

        void OnDisable() => FlushPrefs();
        void OnApplicationPause(bool paused) { if (paused) FlushPrefs(); }

        public void RefreshVisuals()
        {
            if (!player) return;
            syncing = true;
            try
            {
                RebuildQualityPillsIfNeeded();
                var source = manager?.ActiveSourceDescriptor;
                bool live = source?.IsBilibiliLive == true;
                string qualityKey = live ? (source.LivePreference == "auto" ? "auto" : source.ActiveQuality)
                                         : MyVulkanSurfacePlugin.NormalizeQualityKey(player.CurrentQualityKey);
                string activePrefLabel = FormatQualityLabel(qualityKey, "");
                string highlighted = qualityKey;
                if (source?.Source == "bilibili" && !live && player.HasFrame &&
                    BilibiliClient.BelowRequestedResolution(qualityKey, player.ActiveVideoWidth, player.ActiveVideoHeight))
                    BilibiliClient.ClassifyQualityTier(0, player.ActiveVideoWidth, player.ActiveVideoHeight,
                        player.ActiveVideoFrameRate, out highlighted, out _, out _);
                for (int i = 0; i < qualityButtons.Count && i < qualityKeys.Count; i++)
                {
                    bool available = i >= qualityAvailabilities.Count || qualityAvailabilities[i];
                    bool selected = available && string.Equals(qualityKeys[i], highlighted, StringComparison.OrdinalIgnoreCase);
                    if (selected && highlighted == qualityKey && i < qualityDisplayLabels.Count) activePrefLabel = qualityDisplayLabels[i];
                    if (qualityButtons[i])
                    {
                        SetPillSelected(qualityButtons[i], selected);
                        if (!available)
                        {
                            var txt = qualityButtons[i].GetComponentInChildren<TMP_Text>(true);
                            if (txt) txt.color = new Color(1f, 1f, 1f, 0.45f);
                        }
                    }
                }
                if (qualityHint)
                {
                    displayedStream = StreamState();
                    qualityHint.text = QualityHint(player, displayedStream.source, qualityKey, activePrefLabel);
                }
                float curSpeed = !live && player.PlaybackSpeed > 0.01f ? player.PlaybackSpeed : 1.0f;
                for (int i = 0; i < speedButtons.Length; i++)
                {
                    if (!speedButtons[i]) continue;
                    speedButtons[i].interactable = !live;
                    SetPillSelected(speedButtons[i], Mathf.Abs(curSpeed - SpeedChoices[i]) < 0.03f);
                }

                var enh = VideoEnhanceController.Instance;
                var dec = enh?.CurrentDecision;
                var srPref = enh != null ? enh.SrPreference : VideoSuperResMode.Auto;
                var vfiPref = enh != null ? enh.VfiPreference : VideoFrameInterpMode.Off;
                bool pico3D = dec?.IsPico3D == true;
                bool vfi = dec != null && dec.VfiRoute != VideoVfiRoute.Off;
                SetEnhancePill(srButtons[(int)VideoSuperResMode.Off], true, srPref == VideoSuperResMode.Off);
                SetEnhancePill(srButtons[(int)VideoSuperResMode.Auto], !pico3D,
                    srPref == VideoSuperResMode.Auto || (vfi && srPref == VideoSuperResMode.Anime));
                SetEnhancePill(srButtons[(int)VideoSuperResMode.Anime], !pico3D && !vfi, srPref == VideoSuperResMode.Anime);
                SetEnhancePill(vfiButtons[(int)VideoFrameInterpMode.Off], true, vfiPref == VideoFrameInterpMode.Off);
                SetEnhancePill(vfiButtons[(int)VideoFrameInterpMode.OnDevice], dec?.OnDeviceVfiBlocked != true, vfiPref == VideoFrameInterpMode.OnDevice);
                SetEnhancePill(vfiButtons[(int)VideoFrameInterpMode.PcAi], !pico3D, vfiPref == VideoFrameInterpMode.PcAi);
                if (enhanceBadge)
                {
                    string output = !string.IsNullOrEmpty(dec?.ActiveBadge) ? dec.ActiveBadge : "原画直出";
#if ABPLAYER_PICO
                    enhanceBadge.text = player.HasFrame && player.PlaybackError == null
                        ? "当前输出   " + (player.IsNativeHdrOutputActive ? "HDR" : "SDR") + "  ·  " + output
                        : "当前输出   等待画面";
#else
                    enhanceBadge.text = output;
#endif
                }
                if (enhanceHint)
                {
                    string reason = dec?.StatusReason ?? "";
                    if (pico3D)
                    {
                        if (string.IsNullOrEmpty(reason)) reason = "切回 2D 恢复原设置";
                        reason = "端侧 3D 暂停独立超分和 PC 补帧 · " + reason;
                    }
                    else if (vfi && srButtons[(int)VideoSuperResMode.Anime])
                    {
                        string note = srPref == VideoSuperResMode.Anime ? "关闭补帧后恢复 Anime4K" : "补帧时暂停 Anime4K";
                        reason = string.IsNullOrEmpty(reason) ? note : reason + " · " + note;
                    }
                    else if (string.IsNullOrEmpty(reason) && enh != null)
                    {
                        reason = enh.IsPcEnhanceStreamActive
                            ? $"PC 无感增强流运行中（目标 {dec.PcRequestTargetHeight}p / {Mathf.RoundToInt(dec.PcRequestTargetFps)}fps）"
                            : enh.PlatformProfile?.PlatformId == HeadsetPlatformId.Pico4
                                ? "PICO 4 · 端侧 ≤900p 超分 · PC 支持 AI 补帧"
                                : $"平台档位：{enh.PlatformProfile?.DisplayName ?? "默认"} · 端侧 ≤4K 补帧 / ≤1080p 超分 · PC 支持 AI 补帧";
                    }
                    enhanceHint.text = reason;
                }

                for (int i = 0; i < presetButtons.Length; i++)
                {
                    if (presetButtons[i]) SetPillSelected(presetButtons[i], player.MatchesTonePreset((Tone)i));
                }
#if ABPLAYER_PICO
                bool forceSdr = player.HdrPreference == HdrOutputPreference.ForceSdr;
                if (hdrAutoButton) SetPillSelected(hdrAutoButton, !forceSdr);
                if (hdrForceSdrButton) SetPillSelected(hdrForceSdrButton, forceSdr);
                if (hdrStatusBadge)
                    hdrStatusBadge.text = player.ActiveHdrStatusBadge;
                bool sdrCalibrated = player.SdrColorCalibrationEnabled;
                if (sdrCalibratedButton) SetPillSelected(sdrCalibratedButton, sdrCalibrated);
                if (sdrNativeGamutButton) SetPillSelected(sdrNativeGamutButton, !sdrCalibrated);
                if (sdrColorHint)
                    sdrColorHint.text = sdrCalibrated ? "色准校准（不泛红）" : "面板原生（更鲜艳）";
#endif
                for (int ch = 0; ch < MyVulkanSurfacePlugin.PictureChannelCount; ch++)
                {
                    int v = player.GetPictureValue(ch);
                    if (sliders[ch]) sliders[ch].SetValueWithoutNotify(v);
                    if (valueLabels[ch])
                    {
                        bool paused = ch == PictureToneRules.SharpenChannel && v > 0 &&
                            (player.ChromaKey.IsActive || enh?.SharpenPaused == true);
                        valueLabels[ch].text = paused ? $"已暂停 {v}" : FormatChannelValue(ch, v);
                        valueLabels[ch].fontStyle = v != 0 ? FontStyles.Bold : FontStyles.Normal;
                    }
                }
                if (resetButton) resetButton.interactable = !player.IsPictureNeutral;
            }
            finally { syncing = false; }
        }

        static string FormatChannelValue(int channel, int v) => PictureToneRules.FormatChannelValue(channel, v);

        void OnDestroy()
        {
            FlushPrefs();
            if (player)
            {
                player.PictureSettingsChanged -= RefreshVisuals;
                player.QualityChanged -= OnQualityChanged;
                player.SpeedChanged -= RefreshVisuals;
#if ABPLAYER_PICO
                player.HdrStateChanged -= RefreshVisuals;
#endif
            }
            VideoEnhanceController.StateChanged -= RefreshVisuals;
            host?.Dispose();
        }
    }
}
