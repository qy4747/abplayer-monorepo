using System;
using System.Collections.Generic;
using Oculus.Interaction;
using Oculus.Interaction.Surfaces;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;
using Projection = ABPlayer.MyVulkanSurfacePlugin.VideoProjection;
using QualityTier = ABPlayer.MyVulkanSurfacePlugin.PlaybackQualityTier;

namespace ABPlayer
{
    /// <summary>
    /// Unified frosted-glass Format, Quality &amp; VR Adjustment popover matching avm-quest's VR format sheet
    /// (Projection: Flat / VR 180° / VR 360°, Stereo: 2D / SBS 3D / OU 3D, Quality: Auto / 4K / 2K / 1080P / 720P,
    /// VR View Nudge &amp; Reset, VR Zoom 0.75x..1.50x, 3D Disparity, Multi-Part Switcher, Panorama sphere toggle &amp; recenter)
    /// using ABPlayer's Quest-safe 3-node translucent Underlay -5 frosted glass architecture.
    /// Parented above flatModeParentUI so it works seamlessly in both Flat mode and Pano mode.
    /// </summary>
    public sealed class PlaybackFormatPopup : MonoBehaviour
    {
        const float PanelWidth = 680f;
        const float PadX = 28f;
        const float ControlX = 120f;
        const float ControlWidth = PanelWidth - ControlX - PadX; // 532f
        const float DefaultHeight = 446f;
        const float MaxPopupHeight = 980f;

        static readonly string[] ProjectionLabels = { "平面", "VR 180°", "VR 360°" };
        static readonly string[] StereoLabels = { "2D", "左右 3D", "上下 3D" };
        static readonly string[] EyeOrderLabels = { "默认 (左/右 LR)", "交换 (右/左 RL)" };
        static readonly string[] CurvatureLabels = { "直屏", "柔和", "影院", "环绕" };
        static readonly string[] ChromaLabels = { "关闭", "绿幕", "蓝幕", "透明通道" };
        static readonly string[] SbsPackingLabels = { "自动（按标记）", "半宽（压缩）", "全宽（全解）" };
        static readonly string[] OuPackingLabels = { "自动（按标记）", "半高（压缩）", "全高（全解）" };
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
        Vector2 currentPanelSize = new(PanelWidth, DefaultHeight);
#if ABPLAYER_PICO
        PicoUiTabs sections;
#endif

        TMP_Text headingText;
        readonly Button[] projectionButtons = new Button[3];
        readonly Button[] stereoButtons = new Button[3];
        readonly Button[] curvatureButtons = new Button[4];
        RectTransform curvatureRow;
        TMP_Text fixedCurvatureStatus;
        Button fixedUnlockFreeButton;
        readonly Button[] packingButtons = new Button[3];
        readonly TMP_Text[] packingLabels = new TMP_Text[3];
        RectTransform packingRow;
        readonly Button[] speedButtons = new Button[6];
        RectTransform qualityPillsHost;
        readonly List<Button> qualityButtons = new();
        readonly List<string> qualityKeys = new();
        readonly List<string> qualityDisplayLabels = new();
        readonly List<bool> qualityAvailabilities = new();
        string lastQualitySignature = "";
        TMP_Text qualityHint;

        // Dynamic VR / 3D / Multi-part / Chroma / Auto-Detect rows
        RectTransform autoDetectRow, vrViewRow, vrZoomRow, vrVerticalRow, ai3DRow, depthPresetRow, disparityRow, eyeOrderRow, partRow, partPillsHost;
        RectTransform chromaRow, chromaTolRow, chromaSmoothRow, chromaSpillRow, bottomDivider, viewModeRow;
#if ABPLAYER_PICO
        RectTransform picoSharpnessRow;
        CanvasGroup picoSharpnessGroup;
        readonly Button[] picoSharpnessButtons = new Button[OnDeviceDepthController.PicoSharpnessCount];
        Button picoExtremeButton;
#endif
        TMP_Text autoDetectStatusReadout, zoomReadout, vrVerticalReadout, disparityReadout, bottomHint;
        TMP_Text chromaTolReadout, chromaSmoothReadout, chromaSpillReadout;
        Button autoDetectFilenameButton, autoDetectAspectButton, autoDetectRerunButton;
        Button zoomResetButton, vrVerticalResetButton, disparityResetButton, onDevice3DButton, pcRtx3DButton, advancedDepthButton;
        Button chromaParamsResetButton;
        readonly Button[] eyeOrderButtons = new Button[2];
        readonly Button[] chromaButtons = new Button[4];
        Slider chromaTolSlider, chromaSmoothSlider, chromaSpillSlider;
        bool syncingChromaSliders;
#if ABPLAYER_PICO
        RectTransform picoRvmRow, picoRvmThreshRow, picoRvmSoftRow, picoRvmBoostRow;
        Button picoRvmToggleButton, picoRvmResetButton;
        TMP_Text picoRvmStatusReadout, picoRvmThreshReadout, picoRvmSoftReadout, picoRvmBoostReadout;
        Slider picoRvmThreshSlider, picoRvmSoftSlider, picoRvmBoostSlider;
        bool syncingRvmSliders;
#endif
        readonly Button[] depthPresetButtons = new Button[3];
        RectTransform restartDialog;
        Action restartAction;
        Button sphereButton, flatPreviewButton, recenterButton, rescueScreenButton;
        OnDeviceDepthController subscribedDepth;

        readonly List<Button> partButtons = new();
        int lastPartCount = -1;
        int lastPartIndex = -2;
        int partWindowStart;
        string lastPartSignature = "";

        Action<string> feedbackSink;

        public bool IsOpen => host != null && host.IsOpen;
        public bool IsHovered => host != null && host.IsHovered;
        internal bool HasPendingRestart => restartAction != null;
        public RectTransform Front => front;
        public BoxCollider HitCollider => host?.HitCollider;

        internal void Initialize(CatalogHomeView catalog, MyVulkanSurfacePlugin videoPlayer,
            VideoPlayerManager playerManager, TopBarPanelView owner, Action<string> onFeedback = null) =>
            Initialize(catalog ? catalog.Style : CatalogAppearance.Active,
                FloatingOverlayHost.ResolveSharedUiParent(catalog, owner), videoPlayer, playerManager, owner, onFeedback);

        internal void Initialize(CatalogAppearance style, Transform sharedUiParent, MyVulkanSurfacePlugin videoPlayer,
            VideoPlayerManager playerManager, TopBarPanelView owner, Action<string> onFeedback = null)
        {
            cachedStyle = style ? style : CatalogAppearance.Active;
            player = videoPlayer;
            manager = playerManager;
            topBar = owner;
            feedbackSink = onFeedback;

            host = new FloatingOverlayHost(
                "Format popup root", "Format popup",
                currentPanelSize, new Vector2(PanelWidth, MaxPopupHeight),
                sortingOrderOffset: 21,
                captureLayer: OverlayCaptureLayers.PlaybackPopover,
                style: cachedStyle,
                sharedUiParent: sharedUiParent,
                owner: topBar);
            front = host.Front;

            BuildBody(cachedStyle);
            restartDialog = Rect(front, "Confirm PC restart");
            Stretch(restartDialog);
            Surface(restartDialog, new Color(.055f,.074f,.105f,.99f), true);
            var prompt = PanelText(restartDialog, "Restart prompt", "是否从头观看电脑实时 3D？", 25f, Color.white, true);
            Box(prompt.rectTransform, PadX, 74, PanelWidth - PadX*2, 56);
            var note = PanelText(restartDialog, "Restart explanation", "电脑还没转换到当前位置。取消可继续当前播放。", 18f, Color.white, true);
            Box(note.rectTransform, PadX, 140, PanelWidth - PadX*2, 46);
            var cancel = PillButton(restartDialog, "取消", Close, style, false, false, 19f);
            var confirm = PillButton(restartDialog, "从头播放", () => {
                var action = restartAction;
                Close();
                action?.Invoke();
            }, style, true, false, 19f);
            Box((RectTransform)cancel.transform, 100, 218, 220, 58);
            Box((RectTransform)confirm.transform, 360, 218, 220, 58);
            restartDialog.gameObject.SetActive(false);
            if (player)
            {
                player.FormatChanged += RefreshVisuals;
                player.ChromaKeyChanged += RefreshVisuals;
                player.RvmMattingChanged += RefreshVisuals;
#if ABPLAYER_PICO
                player.RvmTelemetryChanged += RefreshPicoRvmStatusReadout;
#endif
                player.QualityChanged += OnQualityChanged;
                player.SpeedChanged += RefreshVisuals;
                player.OnDevice3DStateChanged += RefreshVisuals;
                if (player.OnDeviceDepth)
                {
                    subscribedDepth = player.OnDeviceDepth;
                    subscribedDepth.StateChanged += RefreshVisuals;
                }
            }
            if (manager) manager.PartsChanged += RefreshVisuals;
            ScreenCurvature.Changed += RefreshVisuals;
            FixedVenueAdapter.SeatChanged += RefreshVisuals;
            RefreshVisuals();
        }

        void BuildBody(CatalogAppearance style)
        {
            float w = PanelWidth;

            // Header row
            headingText = PanelText(front, "Format heading", "空间与立体格式", 22f, style.ink);
            headingText.font = style.cardTemplate.Title.font;
            headingText.fontStyle = FontStyles.Bold;
            Box(headingText.rectTransform, PadX, 20f, 360f, 34f);

            rescueScreenButton = PillButton(front, "拉回眼前", () =>
            {
                Haptics.Click();
                if (!PlaceOnStart.RescueFreeScreen()) return;
                PlaceAtAnchor();
                feedbackSink?.Invoke("屏幕已拉回眼前");
            }, style, false, false, 16f);
            rescueScreenButton.name = "FormatRescueScreenButton";
            Box((RectTransform)rescueScreenButton.transform, w - PadX - 96f - 10f - 96f, 18f, 96f, 36f);

            var closeBtn = PillButton(front, "× 关闭", Close, style, false, false, 16.5f);
            closeBtn.name = "关闭";
            Box((RectTransform)closeBtn.transform, w - PadX - 96f, 18f, 96f, 36f);

            var divider = Rect(front, "Header divider");
            Box(divider, PadX, 64f, w - PadX * 2f, 1.5f);
            Surface(divider, new Color(1f, 1f, 1f, .24f), false, null);

#if ABPLAYER_PICO
            sections = new PicoUiTabs(front, style, PadX, 78, w - 2 * PadX, 42, 18,
                "投影与视角", "立体与 3D", "透视与抠像");
            int firstControl = front.childCount;
#endif
            // Row 1: Projection (平面 / VR 180° / VR 360°)
            RowLabel(front, "投影", PadX, 84f);
            for (int i = 0; i < ProjectionLabels.Length; i++)
            {
                var targetProj = (Projection)i;
                var btn = PillButton(front, ProjectionLabels[i], () => SelectProjection(targetProj), style, false, false, 17f);
                btn.name = ProjectionLabels[i];
                Box((RectTransform)btn.transform, ControlX + i * 182f, 80f, 168f, 40f);
                projectionButtons[i] = btn;
            }

#if ABPLAYER_PICO
            sections.TakeSection(0, firstControl, 54);
#endif
            // Row 2: Stereo Layout (2D / 左右 3D / 上下 3D)
            RowLabel(front, "立体", PadX, 138f);
            for (int i = 0; i < StereoLabels.Length; i++)
            {
                int targetStereo = i;
                var btn = PillButton(front, StereoLabels[i], () => SelectStereo(targetStereo), style, false, false, 17f);
                btn.name = StereoLabels[i];
                Box((RectTransform)btn.transform, ControlX + i * 182f, 134f, 168f, 40f);
                stereoButtons[i] = btn;
            }

#if ABPLAYER_PICO
            sections.TakeSection(1, firstControl);
#endif
            // Hairline divider before VR / 3D / View rows (Quality & Speed now live cleanly in 画质与色调)
            var divider2 = Rect(front, "Mid divider");
            Box(divider2, PadX, 188f, w - PadX * 2f, 1.5f);
            Surface(divider2, new Color(1f, 1f, 1f, .20f), false, null);

            // Dynamic Row 0: 自动识别 (Filename toggle / Aspect toggle / Status / 重新识别)
            autoDetectRow = CreateRowContainer("自动识别行", 42f);
            RowLabel(autoDetectRow, "自动识别", PadX, 5f);
            autoDetectFilenameButton = PillButton(autoDetectRow, "文件名识别", ToggleAutoDetectFilename, style, false, false, 15f);
            autoDetectFilenameButton.name = "自动识别_文件名";
            Box((RectTransform)autoDetectFilenameButton.transform, ControlX, 2f, 128f, 38f);
            autoDetectAspectButton = PillButton(autoDetectRow, "比例推测", ToggleAutoDetectAspect, style, false, false, 15f);
            autoDetectAspectButton.name = "自动识别_比例";
            Box((RectTransform)autoDetectAspectButton.transform, ControlX + 136f, 2f, 112f, 38f);
            autoDetectStatusReadout = BuildReadoutPill(autoDetectRow, "自动识别状态", "自动·默认", ControlX + 256f, 148f);
            autoDetectRerunButton = PillButton(autoDetectRow, "重新识别", RedetectFormatFromPopup, style, false, false, 15.5f);
            autoDetectRerunButton.name = "重新识别";
            Box((RectTransform)autoDetectRerunButton.transform, ControlX + 412f, 2f, 120f, 38f);

            packingRow = CreateRowContainer("画面比例行", 42f);
            RowLabel(packingRow, "画面比例", PadX, 5f);
            for (int i = 0; i < packingButtons.Length; i++)
            {
                var packing = (StereoPacking)i;
                var btn = PillButton(packingRow, SbsPackingLabels[i], () =>
                {
                    Haptics.Click();
                    manager?.SetStereoPacking(packing);
                }, style, false, false, 17f);
                btn.name = "Packing_" + packing;
                Box((RectTransform)btn.transform, ControlX + i * 182f, 1f, 168f, 40f);
                packingButtons[i] = btn;
                packingLabels[i] = btn.GetComponentInChildren<TMP_Text>(true);
            }

            // Dynamic Row: 屏幕弯曲 (shown for flat projection)
            curvatureRow = CreateRowContainer("屏幕弯曲行", 42f);
            RowLabel(curvatureRow, "屏幕弯曲", PadX, 5f);
            const float curveGap = 12f;
            float curvePillW = (ControlWidth - curveGap * 3f) / 4f; // 124f
            for (int i = 0; i < curvatureButtons.Length; i++)
            {
                var preset = (ScreenCurvaturePreset)i;
                var btn = PillButton(curvatureRow, CurvatureLabels[i], () => SelectCurvature(preset), style, false, false, 16.5f);
                btn.name = "Curvature_" + preset;
                Box((RectTransform)btn.transform, ControlX + i * (curvePillW + curveGap), 1f, curvePillW, 40f);
                curvatureButtons[i] = btn;
            }
            fixedCurvatureStatus = BuildReadoutPill(curvatureRow, "固定幕状态", "固定直幕", ControlX, 342f);
            fixedUnlockFreeButton = PillButton(curvatureRow, "解锁自由屏", () =>
            {
                Haptics.Click();
                if (FixedVenueAdapter.SetFreeScreenUnlocked(true))
                    feedbackSink?.Invoke("已解锁自由屏 · 保留氛围联动，可调屏幕弯曲");
                RefreshVisuals();
            }, style, true, false, 16.5f);
            fixedUnlockFreeButton.name = "FormatUnlockFreeScreen";
            Box((RectTransform)fixedUnlockFreeButton.transform, ControlX + 356f, 1f, 176f, 40f);
            fixedCurvatureStatus.transform.parent.gameObject.SetActive(false);
            fixedUnlockFreeButton.gameObject.SetActive(false);

            // Dynamic Row A: VR 视角 (shown when Projection != Flat || IsPanoMode)
            vrViewRow = CreateRowContainer("VR视角行", 42f);
            RowLabel(vrViewRow, "VR 视角", PadX, 5f);
            AddVrNudgePill(vrViewRow, "左 -8°", ControlX + 0f, 80f, () => NudgeVrView(-8f, 0f), style);
            AddVrNudgePill(vrViewRow, "右 +8°", ControlX + 88f, 80f, () => NudgeVrView(8f, 0f), style);
            AddVrNudgePill(vrViewRow, "上 +6°", ControlX + 176f, 80f, () => NudgeVrView(0f, 6f), style);
            AddVrNudgePill(vrViewRow, "下 -6°", ControlX + 264f, 80f, () => NudgeVrView(0f, -6f), style);
            AddVrNudgePill(vrViewRow, "水平复位", ControlX + 352f, 86f, ResetVrDirection, style);
            AddVrNudgePill(vrViewRow, "回正视角", ControlX + 446f, 86f, () =>
            {
                Haptics.Click();
                RecenterView();
            }, style);

            // Dynamic Row B: VR 缩放 (shown when Projection != Flat || IsPanoMode)
            vrZoomRow = CreateRowContainer("VR缩放行", 42f);
            RowLabel(vrZoomRow, "VR 缩放", PadX, 5f);
            var zoomMinus = PillButton(vrZoomRow, "-", () => StepVrZoom(-0.05f), style, false, false, 22f);
            zoomMinus.name = "VR缩放-";
            Box((RectTransform)zoomMinus.transform, ControlX, 2f, 72f, 38f);
            zoomReadout = BuildReadoutPill(vrZoomRow, "VR缩放读数", "1.00x", ControlX + 82f, 148f);
            var zoomPlus = PillButton(vrZoomRow, "+", () => StepVrZoom(0.05f), style, false, false, 22f);
            zoomPlus.name = "VR缩放+";
            Box((RectTransform)zoomPlus.transform, ControlX + 240f, 2f, 72f, 38f);
            zoomResetButton = PillButton(vrZoomRow, "1.0x", ResetVrZoom, style, false, false, 16f);
            zoomResetButton.name = "VR缩放复位";
            Box((RectTransform)zoomResetButton.transform, ControlX + 324f, 2f, 100f, 38f);

            // Dynamic Row B1: VR180/360 垂直校准 (- / 0.00 / + / 重置)
            vrVerticalRow = CreateRowContainer("VR垂直校准行", 42f);
            RowLabel(vrVerticalRow, "垂直校准", PadX, 5f);
            var vertMinus = PillButton(vrVerticalRow, "-", () => StepVrVerticalOffset(-ChromaKeyRules.Vr180VerticalOffsetStep), style, false, false, 22f);
            vertMinus.name = "垂直校准-";
            Box((RectTransform)vertMinus.transform, ControlX, 2f, 72f, 38f);
            vrVerticalReadout = BuildReadoutPill(vrVerticalRow, "垂直校准读数", "0.00", ControlX + 82f, 148f);
            var vertPlus = PillButton(vrVerticalRow, "+", () => StepVrVerticalOffset(ChromaKeyRules.Vr180VerticalOffsetStep), style, false, false, 22f);
            vertPlus.name = "垂直校准+";
            Box((RectTransform)vertPlus.transform, ControlX + 240f, 2f, 72f, 38f);
            vrVerticalResetButton = PillButton(vrVerticalRow, "重置", ResetVrVerticalOffset, style, false, false, 16f);
            vrVerticalResetButton.name = "垂直校准重置";
            Box((RectTransform)vrVerticalResetButton.transform, ControlX + 324f, 2f, 100f, 38f);

            // Dynamic Row B2: AI 3D 模式（端侧实时 3D / PC 3D 转换 高质量）
#if ABPLAYER_PICO
            sections.TakeSection(0, firstControl + 1);
            packingRow.SetParent(sections[1], false);
#endif
            ai3DRow = CreateRowContainer("AI3D模式行", 42f);
            RowLabel(ai3DRow, "AI 3D", PadX, 5f);
            onDevice3DButton = PillButton(ai3DRow, "端侧 3D · 离线可用", ToggleOnDevice3DFromPopup, style, false, false, 16.5f);
            onDevice3DButton.name = "端侧实时 3D";
            Box((RectTransform)onDevice3DButton.transform, ControlX, 1f, 258f, 40f);
            pcRtx3DButton = PillButton(ai3DRow, "电脑实时 3D", TriggerPcRtx3DFromPopup, style, false, false, 16.5f);
            pcRtx3DButton.name = "PC 3D 转换";
            Box((RectTransform)pcRtx3DButton.transform, ControlX + 274f, 1f, 258f, 40f);

            // Dynamic Row B3: 端侧 3D 快捷预设 + 高级调校入口（仅端侧 3D 开启时显示）
            depthPresetRow = CreateRowContainer("端侧3D预设行", 42f);
            RowLabel(depthPresetRow, "深度预设", PadX, 5f);
            OnDeviceDepthPreset[] quickPresets =
            {
                OnDeviceDepthPreset.Comfort,
                OnDeviceDepthPreset.Standard,
                OnDeviceDepthPreset.Strong
            };
            for (int i = 0; i < quickPresets.Length; i++)
            {
                var preset = quickPresets[i];
                string caption = OnDeviceDepthController.PresetLabel(preset);
                var pBtn = PillButton(depthPresetRow, caption, () => SelectDepthPreset(preset), style, false, false, 15.5f);
                pBtn.name = "FormatDepthPreset_" + preset;
                Box((RectTransform)pBtn.transform, ControlX + i * 114f, 2f, 104f, 38f);
                depthPresetButtons[i] = pBtn;
            }
            advancedDepthButton = PillButton(depthPresetRow, "高级调校 ›", OpenDepthCalibrationFromPopup, style, false, false, 15.5f);
            advancedDepthButton.name = "高级调校";
            Box((RectTransform)advancedDepthButton.transform, ControlX + 350f, 2f, ControlWidth - 350f, 38f);
#if ABPLAYER_PICO
            picoExtremeButton = PillButton(depthPresetRow, "极限", () =>
            {
                var depth = player ? player.OnDeviceDepth : null;
                if (!depth || !depth.CanSelectPicoExtreme) return;
                Haptics.Click();
                depth.SetPicoExtreme(!depth.PicoExtreme);
            }, style, false, false, 15.5f);
            picoExtremeButton.name = "FormatDepthPreset_Extreme";
            Box((RectTransform)picoExtremeButton.transform, ControlX + 288f, 2f, 86f, 38f);
            picoExtremeButton.gameObject.SetActive(false);
            picoSharpnessRow = CreateRowContainer("PICO深度边缘行", 42f);
            picoSharpnessGroup = picoSharpnessRow.gameObject.AddComponent<CanvasGroup>();
            RowLabel(picoSharpnessRow, "深度边缘", PadX, 5f);
            float psGap = 10f;
            float psW = (ControlWidth - psGap * (OnDeviceDepthController.PicoSharpnessCount - 1)) / OnDeviceDepthController.PicoSharpnessCount;
            for (int i = 0; i < OnDeviceDepthController.PicoSharpnessCount; i++)
            {
                int targetSharpness = i;
                var btn = PillButton(picoSharpnessRow, OnDeviceDepthController.PicoSharpnessShortLabels[i],
                    () => SelectPicoDepthSharpness(targetSharpness), style, false, false, 15.5f);
                btn.name = "PicoDepthSharpness_" + i;
                Box((RectTransform)btn.transform, ControlX + i * (psW + psGap), 1f, psW, 40f);
                picoSharpnessButtons[i] = btn;
            }
#endif

            // Dynamic Row C: 3D 视差 (shown when stereo != 0 or OnDevice3D active)
            disparityRow = CreateRowContainer("3D视差行", 42f);
            RowLabel(disparityRow, "3D 视差", PadX, 5f);
            var dispMinus = PillButton(disparityRow, "-", () => StepDisparity(-0.001f), style, false, false, 22f);
            dispMinus.name = "视差-";
            Box((RectTransform)dispMinus.transform, ControlX, 2f, 72f, 38f);
            disparityReadout = BuildReadoutPill(disparityRow, "视差读数", "+0.00%", ControlX + 82f, 148f);
            var dispPlus = PillButton(disparityRow, "+", () => StepDisparity(0.001f), style, false, false, 22f);
            dispPlus.name = "视差+";
            Box((RectTransform)dispPlus.transform, ControlX + 240f, 2f, 72f, 38f);
            disparityResetButton = PillButton(disparityRow, "复位", ResetDisparity, style, false, false, 16f);
            disparityResetButton.name = "视差复位";
            Box((RectTransform)disparityResetButton.transform, ControlX + 324f, 2f, 100f, 38f);

            // Dynamic Row C1: 左右眼序 (shown for native SBS / OU 3D, supporting manual LR/RL toggle)
            eyeOrderRow = CreateRowContainer("左右眼序行", 42f);
            RowLabel(eyeOrderRow, "左右眼", PadX, 5f);
            const float eyeGap = 12f;
            float eyePillW = (ControlWidth - eyeGap) * 0.5f;
            for (int i = 0; i < EyeOrderLabels.Length; i++)
            {
                bool swapTarget = i == 1;
                var btn = PillButton(eyeOrderRow, EyeOrderLabels[i], () => SelectStereoEyeSwap(swapTarget), style, false, false, 16f);
                btn.name = swapTarget ? "左右眼_RL" : "左右眼_LR";
                Box((RectTransform)btn.transform, ControlX + i * (eyePillW + eyeGap), 2f, eyePillW, 38f);
                eyeOrderButtons[i] = btn;
            }

            // Dynamic Row D: 分段切换 (shown when manager.PartCount > 1)
            partRow = CreateRowContainer("分段切换行", 42f);
            RowLabel(partRow, "分段", PadX, 5f);
            partPillsHost = Rect(partRow, "Part pills");
            Box(partPillsHost, ControlX, 2f, ControlWidth, 38f);

#if ABPLAYER_PICO
            sections.TakeSection(1, firstControl + 1);
#endif
            // Dynamic Row E: 抠像透视 (关闭 / 绿幕 / 蓝幕 / 透明通道)
            chromaRow = CreateRowContainer("抠像透视行", 42f);
            RowLabel(chromaRow, "抠像透视", PadX, 5f);
            const float chromaGap = 10f;
            float chromaPillW = (ControlWidth - chromaGap * 3f) / 4f;
            for (int i = 0; i < ChromaLabels.Length; i++)
            {
                var targetMode = (ChromaKeyMode)i;
                var btn = PillButton(chromaRow, ChromaLabels[i], () => SelectChromaKeyMode(targetMode), style, false, false, 16f);
                btn.name = "ChromaKey_" + targetMode;
                Box((RectTransform)btn.transform, ControlX + i * (chromaPillW + chromaGap), 2f, chromaPillW, 38f);
                chromaButtons[i] = btn;
            }

            // Dynamic Rows E1-E3: ChromaKey sliders (visible when GreenScreen or BlueScreen active)
            chromaTolRow = CreateRowContainer("抠像容差行", 42f);
            RowLabel(chromaTolRow, "容差", PadX, 5f);
            chromaTolSlider = BuildFloatSlider(chromaTolRow, "抠像容差滑块", ControlX, 4f, 344f, 34f,
                ChromaKeyRules.ToleranceMin, ChromaKeyRules.ToleranceMax, OnChromaSliderChanged);
            chromaTolReadout = BuildReadoutPill(chromaTolRow, "抠像容差读数", "26%", ControlX + 354f, 82f);
            chromaParamsResetButton = PillButton(chromaTolRow, "重置", ResetChromaParamsFromPopup, style, false, false, 15f);
            chromaParamsResetButton.name = "抠像参数重置";
            Box((RectTransform)chromaParamsResetButton.transform, ControlX + 444f, 2f, 88f, 38f);

            chromaSmoothRow = CreateRowContainer("抠像平滑行", 42f);
            RowLabel(chromaSmoothRow, "边缘平滑", PadX, 5f);
            chromaSmoothSlider = BuildFloatSlider(chromaSmoothRow, "抠像平滑滑块", ControlX, 4f, 344f, 34f,
                ChromaKeyRules.SmoothnessMin, ChromaKeyRules.SmoothnessMax, OnChromaSliderChanged);
            chromaSmoothReadout = BuildReadoutPill(chromaSmoothRow, "抠像平滑读数", "8%", ControlX + 354f, 82f);

            chromaSpillRow = CreateRowContainer("抠像去色边行", 42f);
            RowLabel(chromaSpillRow, "去色边", PadX, 5f);
            chromaSpillSlider = BuildFloatSlider(chromaSpillRow, "抠像去色边滑块", ControlX, 4f, 344f, 34f,
                ChromaKeyRules.SpillSuppressionMin, ChromaKeyRules.SpillSuppressionMax, OnChromaSliderChanged);
            chromaSpillReadout = BuildReadoutPill(chromaSpillRow, "抠像去色边读数", "65%", ControlX + 354f, 82f);

#if ABPLAYER_PICO
            // PICO Space Pro only: On-device AI portrait matting passthrough (Flat + VR180)
            picoRvmRow = CreateRowContainer("AI人像抠像行", 42f);
            RowLabel(picoRvmRow, "AI 人像", PadX, 5f);
            picoRvmToggleButton = PillButton(picoRvmRow, "开启人像透视", ToggleRvmFromPopup, style, false, false, 16f);
            picoRvmToggleButton.name = "PicoRvmToggle";
            Box((RectTransform)picoRvmToggleButton.transform, ControlX, 2f, 250f, 38f);
            picoRvmStatusReadout = BuildReadoutPill(picoRvmRow, "AI人像状态", "端侧离线", ControlX + 262f, ControlWidth - 262f);

            picoRvmThreshRow = CreateRowContainer("AI人像阈值行", 42f);
            RowLabel(picoRvmThreshRow, "抠像阈值", PadX, 5f);
            picoRvmThreshSlider = BuildFloatSlider(picoRvmThreshRow, "AI人像阈值滑块", ControlX, 4f, 344f, 34f,
                RvmMattingRules.ThresholdMin, RvmMattingRules.ThresholdMax, OnRvmSliderChanged);
            picoRvmThreshReadout = BuildReadoutPill(picoRvmThreshRow, "AI人像阈值读数", "42%", ControlX + 354f, 82f);
            picoRvmResetButton = PillButton(picoRvmThreshRow, "重置", ResetRvmParamsFromPopup, style, false, false, 15f);
            picoRvmResetButton.name = "AI人像参数重置";
            Box((RectTransform)picoRvmResetButton.transform, ControlX + 444f, 2f, 88f, 38f);

            picoRvmSoftRow = CreateRowContainer("AI人像羽化行", 42f);
            RowLabel(picoRvmSoftRow, "边缘羽化", PadX, 5f);
            picoRvmSoftSlider = BuildFloatSlider(picoRvmSoftRow, "AI人像羽化滑块", ControlX, 4f, 344f, 34f,
                RvmMattingRules.EdgeSoftnessMin, RvmMattingRules.EdgeSoftnessMax, OnRvmSliderChanged);
            picoRvmSoftReadout = BuildReadoutPill(picoRvmSoftRow, "AI人像羽化读数", "16%", ControlX + 354f, 82f);

            picoRvmBoostRow = CreateRowContainer("AI人像发丝增强行", 42f);
            RowLabel(picoRvmBoostRow, "发丝增强", PadX, 5f);
            picoRvmBoostSlider = BuildFloatSlider(picoRvmBoostRow, "AI人像发丝滑块", ControlX, 4f, 344f, 34f,
                RvmMattingRules.ForegroundBoostMin, RvmMattingRules.ForegroundBoostMax, OnRvmSliderChanged);
            picoRvmBoostReadout = BuildReadoutPill(picoRvmBoostRow, "AI人像发丝读数", "25%", ControlX + 354f, 82f);
#endif

            // Optional divider before view mode row
#if ABPLAYER_PICO
            sections.TakeSection(2, firstControl + 1);
#endif
            bottomDivider = Rect(front, "Bottom divider");
            Box(bottomDivider, PadX, 0f, w - PadX * 2f, 1.5f);
            Surface(bottomDivider, new Color(1f, 1f, 1f, .18f), false, null);

            // Row: 视角切换行 (全景球面 / 平面窗口 / 回正视角)
            viewModeRow = CreateRowContainer("视角切换行", 42f);
            RowLabel(viewModeRow, "视角", PadX, 5f);
            sphereButton = PillButton(viewModeRow, "全景球面", () =>
            {
                Haptics.Click();
                if (manager) manager.PreferFlatPreviewForCurrentFeed = false;
                manager?.SetPanoramicView(true);
                RefreshVisuals();
                PlaceAtAnchor();
            }, style, false, false, 17f);
            sphereButton.name = "全景球面";
            Box((RectTransform)sphereButton.transform, ControlX, 1f, 168f, 40f);

            flatPreviewButton = PillButton(viewModeRow, "平面窗口", () =>
            {
                Haptics.Click();
                if (manager) manager.PreferFlatPreviewForCurrentFeed = true;
                manager?.SetPanoramicView(false);
                RefreshVisuals();
                PlaceAtAnchor();
            }, style, false, false, 17f);
            flatPreviewButton.name = "平面窗口";
            Box((RectTransform)flatPreviewButton.transform, ControlX + 182f, 1f, 168f, 40f);

            recenterButton = PillButton(viewModeRow, "回正视角", () =>
            {
                Haptics.Click();
                RecenterView();
            }, style, false, false, 17f);
            recenterButton.name = "回正视角";
            Box((RectTransform)recenterButton.transform, ControlX + 364f, 1f, 168f, 40f);

            // Bottom hint line
            bottomHint = PanelText(front, "Bottom VR hint", "", 14f, style.muted);
            bottomHint.textWrappingMode = TextWrappingModes.Normal;
            bottomHint.alignment = TextAlignmentOptions.TopLeft;
            Box(bottomHint.rectTransform, PadX, 340f, w - PadX * 2f, 38f);
#if ABPLAYER_PICO
            viewModeRow.SetParent(sections[0], false);
            sections.Changed = () =>
            {
                divider2.gameObject.SetActive(sections.Index != 2);
                RefreshVisuals();
            };
#endif
        }

        RectTransform CreateRowContainer(string name, float height)
        {
            var row = Rect(front, name);
            Box(row, 0f, 0f, PanelWidth, height);
            return row;
        }

        static void RowLabel(RectTransform parent, string text, float x, float y)
        {
            var lbl = PanelText(parent, text + " label", text, 17.5f, new Color(1f, 1f, 1f, .92f));
            lbl.fontStyle = FontStyles.Bold;
            Box(lbl.rectTransform, x, y, 86f, 32f);
        }

        static Button AddVrNudgePill(RectTransform row, string caption, float x, float width, Action onClick, CatalogAppearance style)
        {
            var btn = PillButton(row, caption, onClick, style, false, false, 14.5f);
            btn.name = caption;
            Box((RectTransform)btn.transform, x, 2f, width, 38f);
            return btn;
        }

        static TMP_Text BuildReadoutPill(RectTransform row, string name, string initial, float x, float width)
        {
            var box = Rect(row, name);
            Box(box, x, 2f, width, 38f);
            RoundedSurface(box, new Color(1f, 1f, 1f, .10f), 19f, false);
            var txt = PanelText(box, "Value", initial, 17.5f, Color.white, true);
            txt.fontStyle = FontStyles.Bold;
            Stretch(txt.rectTransform);
            return txt;
        }

        static Slider BuildFloatSlider(RectTransform parent, string name, float x, float y, float width, float height,
            float minValue, float maxValue, Action<float> onChanged)
        {
            var root = Rect(parent, name);
            Box(root, x, y, width, height);
            Surface(root, Color.clear, true, null);

            var track = Rect(root, "Track");
            track.anchorMin = new Vector2(0f, .5f);
            track.anchorMax = new Vector2(1f, .5f);
            track.pivot = new Vector2(.5f, .5f);
            track.offsetMin = new Vector2(8f, -4f);
            track.offsetMax = new Vector2(-8f, 4f);
            RoundedSurface(track, new Color(0f, 0f, 0f, .28f), 4f, false);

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

            var handleArea = Rect(root, "Handle slide area");
            handleArea.anchorMin = new Vector2(0f, .5f);
            handleArea.anchorMax = new Vector2(1f, .5f);
            handleArea.pivot = new Vector2(.5f, .5f);
            handleArea.offsetMin = new Vector2(10f, -10f);
            handleArea.offsetMax = new Vector2(-10f, 10f);

            var handle = Rect(handleArea, "Handle");
            handle.sizeDelta = new Vector2(20f, 0f);
            var handleImg = RoundedSurface(handle, Color.white, 10f, true);

            var slider = root.gameObject.AddComponent<Slider>();
            slider.direction = Slider.Direction.LeftToRight;
            slider.transition = Selectable.Transition.None;
            slider.minValue = minValue;
            slider.maxValue = maxValue;
            slider.wholeNumbers = false;
            slider.fillRect = fill;
            slider.handleRect = handle;
            slider.targetGraphic = handleImg;
            slider.onValueChanged.AddListener(v => onChanged?.Invoke(v));
            return slider;
        }

        void ToggleAutoDetectFilename()
        {
            Haptics.Click();
            bool next = !VideoPlayerManager.AutoDetectFilenameEnabled;
            VideoPlayerManager.AutoDetectFilenameEnabled = next;
            feedbackSink?.Invoke(next ? "已开启文件名立体识别" : "已关闭文件名立体识别");
            RefreshVisuals();
        }

        void ToggleAutoDetectAspect()
        {
            Haptics.Click();
            bool next = !VideoPlayerManager.AutoDetectAspectRatioEnabled;
            VideoPlayerManager.AutoDetectAspectRatioEnabled = next;
            feedbackSink?.Invoke(next ? "已开启比例推测立体格式" : "已关闭比例推测立体格式");
            RefreshVisuals();
        }

        void RedetectFormatFromPopup()
        {
            if (!manager) return;
            Haptics.Click();
            bool applied = manager.RedetectStereoFormat(out string msg);
            if (!string.IsNullOrEmpty(msg)) feedbackSink?.Invoke(msg);
            RefreshVisuals();
            if (applied) PlaceAtAnchor();
        }

        void StepVrVerticalOffset(float delta)
        {
            if (!player) return;
            Haptics.Tick();
            float target = ChromaKeyRules.StepVr180VerticalOffset(player.PanoVerticalOffset, delta);
            player.SetPanoVerticalOffset(target, persist: true);
            float pct = player.PanoVerticalOffset * 100f;
            feedbackSink?.Invoke(Mathf.Abs(pct) < 0.005f ? "VR 垂直校准：0.00" : $"VR 垂直校准：{pct:+0.00;-0.00}");
            RefreshVisuals();
        }

        void ResetVrVerticalOffset()
        {
            if (!player) return;
            Haptics.Click();
            player.ResetPanoVerticalOffset(persist: true);
            feedbackSink?.Invoke("VR 垂直校准已重置");
            RefreshVisuals();
        }

        void SelectChromaKeyMode(ChromaKeyMode mode)
        {
            if (!player) return;
            Haptics.Click();
            if (mode == ChromaKeyMode.Off)
                player.SetChromaKeyMode(ChromaKeyMode.Off, persist: true);
            else
                player.ToggleChromaKeyMode(mode, persist: true);
            feedbackSink?.Invoke("抠像透视：" + ChromaKeyRules.ModeLabel(player.CurrentChromaKeyMode));
            RefreshVisuals();
        }

        void OnChromaSliderChanged(float _)
        {
            if (syncingChromaSliders || !player) return;
            float tol = chromaTolSlider ? chromaTolSlider.value : player.ChromaKey.Tolerance;
            float sm = chromaSmoothSlider ? chromaSmoothSlider.value : player.ChromaKey.Smoothness;
            float spill = chromaSpillSlider ? chromaSpillSlider.value : player.ChromaKey.SpillSuppression;
            player.SetChromaKeyParams(tol, sm, spill, persistPrefs: true);
            RefreshChromaReadouts();
        }

        void ResetChromaParamsFromPopup()
        {
            if (!player) return;
            Haptics.Click();
            player.ResetChromaKeyParams(persistPrefs: true);
            feedbackSink?.Invoke("抠像参数已恢复默认");
            RefreshVisuals();
        }

        void RefreshChromaReadouts()
        {
            if (!player) return;
            var cfg = player.ChromaKey;
            if (chromaTolReadout) chromaTolReadout.text = $"{Mathf.RoundToInt(cfg.Tolerance * 100f)}%";
            if (chromaSmoothReadout) chromaSmoothReadout.text = $"{Mathf.RoundToInt(cfg.Smoothness * 100f)}%";
            if (chromaSpillReadout) chromaSpillReadout.text = $"{Mathf.RoundToInt(cfg.SpillSuppression * 100f)}%";
        }

        void SelectProjection(Projection projection)
        {
            Haptics.Click();
            if (manager && projection != Projection.Flat) manager.PreferFlatPreviewForCurrentFeed = false;
            manager?.SetManualProjection(projection, enterSphereIfPanorama: true);
            string label = projection == Projection.Equirect360 ? "VR 360° 全景"
                : projection == Projection.Equirect180 ? "VR 180° 半球" : "平面画面";
            feedbackSink?.Invoke("画面投影：" + label);
            RefreshVisuals();
            PlaceAtAnchor();
        }

        void SelectStereo(int layout)
        {
            Haptics.Click();
            manager?.SetManualStereoLayout(layout);
            string label = layout == 1 ? "左右 3D (SBS)" : layout == 2 ? "上下 3D (OU)" : "2D 平面";
            feedbackSink?.Invoke("立体格式：" + label);
            RefreshVisuals();
        }

        void SelectStereoEyeSwap(bool swapped)
        {
            if (!player || player.StereoLayout == 0) return;
            Haptics.Click();
            if (manager) manager.SetManualStereoEyeSwap(swapped);
            else player.SetStereoEyeSwap(swapped);
            feedbackSink?.Invoke(swapped ? "左右眼序：已交换 (右/左 RL)" : "左右眼序：默认 (左/右 LR)");
            RefreshVisuals();
        }

        void SelectCurvature(ScreenCurvaturePreset preset)
        {
            Haptics.Click();
            ScreenCurvature.SetFreePreset(preset, persist: true);
            float deg = ScreenCurvatureRules.TargetArcDegrees(preset);
            string note = deg > 0f
                ? $"屏幕弯曲：{ScreenCurvatureRules.PresetLabel(preset)} ({deg:0}°)"
                : "屏幕弯曲：直屏";
            feedbackSink?.Invoke(note);
            RefreshVisuals();
        }

        void SelectSpeed(float speed, string label)
        {
            Haptics.Click();
            player?.SetPlaybackSpeed(speed, persist: false);
            feedbackSink?.Invoke($"播放倍速：{label}");
            RefreshVisuals();
        }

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
            string prevKey = player ? player.CurrentQualityKey : "auto";
            player?.SetPreferredQualityKey(key, persist: true);
            bool reloaded = manager != null && manager.ReloadWithPreferredQuality(prevKey);
            feedbackSink?.Invoke(reloaded ? $"正在切换清晰度：{label}" : $"清晰度偏好：{label}");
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
            var dynamicList = manager != null ? manager.AvailableQualities : null;
            var entries = new List<(string key, string label, bool available, bool requiresLogin, bool requiresVip)>(7)
            {
                ("auto", "自动", true, false, false)
            };
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "auto" };

            if (dynamicList != null && dynamicList.Count > 0)
            {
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
            else
            {
                for (int i = 1; i < DefaultQualities.Length; i++)
                {
                    entries.Add((DefaultQualities[i].key, DefaultQualities[i].label, true, false, false));
                }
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
            float fontSize = count >= 7 ? 12.5f : (count >= 6 ? 13.5f : 15.5f);
            for (int i = 0; i < count; i++)
            {
                var entry = entries[i];
                var btn = PillButton(qualityPillsHost, entry.label,
                    () => SelectQualityKey(entry.key, entry.label, entry.available, entry.requiresLogin, entry.requiresVip),
                    cachedStyle, false, false, fontSize);
                btn.name = "清晰度_" + entry.label;
                if (!entry.available)
                {
                    var txt = btn.GetComponentInChildren<TMP_Text>(true);
                    if (txt) txt.color = new Color(1f, 1f, 1f, 0.45f);
                }
                Box((RectTransform)btn.transform, i * (pillW + gap), 0f, pillW, 40f);
                qualityButtons.Add(btn);
                qualityKeys.Add(entry.key);
                qualityDisplayLabels.Add(entry.label);
                qualityAvailabilities.Add(entry.available);
            }
        }

        void NudgeVrView(float yawDeg, float pitchDeg)
        {
            Haptics.Tick();
            var pano = PlayerApp.GetPanoModeController();
            if (pano && player && player.IsPanoMode.Value) pano.NudgeView(yawDeg, pitchDeg);
            else player?.NudgePanorama(yawDeg, pitchDeg);
            feedbackSink?.Invoke("已微调 VR 视角");
        }

        void ResetVrDirection()
        {
            Haptics.Click();
            var pano = PlayerApp.GetPanoModeController();
            if (pano && player && player.IsPanoMode.Value) pano.ResetViewDirection();
            else player?.ResetPanoramaDirection();
            feedbackSink?.Invoke("VR 视角已水平复位");
        }

        void StepVrZoom(float delta)
        {
            if (!player) return;
            Haptics.Tick();
            float target = Mathf.Round((player.PanoZoom + delta) * 100f) / 100f;
            player.SetPanoZoom(target);
            feedbackSink?.Invoke($"VR 缩放 {player.PanoZoom:0.00}x");
            RefreshVisuals();
        }

        void ResetVrZoom()
        {
            if (!player) return;
            Haptics.Click();
            player.SetPanoZoom(1f);
            feedbackSink?.Invoke("VR 缩放已恢复 1.00x");
            RefreshVisuals();
        }

        void ToggleOnDevice3DFromPopup()
        {
            if (!manager) return;
            Haptics.Click();
            bool turningOn = !manager.IsOnDevice3DActive;
            bool warming = manager.IsOnDevice3DWarming;
            if (manager.SetOnDevice3DEnabled(turningOn))
                feedbackSink?.Invoke(turningOn ? "正在开启端侧 3D · 点击取消" : warming ? "已取消端侧 3D" : "已关闭端侧 3D，切回 2D");
            else if (turningOn && manager.IsOnDevice3DBlockedByResolution)
                feedbackSink?.Invoke(manager.ExplainDepthUnavailableReason());
            RefreshVisuals();
        }

        void TriggerPcRtx3DFromPopup()
        {
            if (!manager) return;
            Haptics.Click();
            if (!manager.CanUsePcRtx3DForCurrentFeed)
            {
                feedbackSink?.Invoke("未连接 PC 3D 转换");
                return;
            }
            var live = manager.CurrentLiveCache;
            string switchFeedback = live?.Full == true ? "正在切换至缓存 3D…" : "正在切换至电脑实时 3D…";
            if (manager.RequestPcRtx3D() && restartAction == null)
                feedbackSink?.Invoke(manager.IsSwitching ? switchFeedback : manager.ConversionMessage);
            RefreshVisuals();
        }

        void SelectDepthPreset(OnDeviceDepthPreset preset)
        {
            if (!player || !player.OnDeviceDepth) return;
            Haptics.Click();
            player.OnDeviceDepth.ApplyPreset(preset, persist: true);
            feedbackSink?.Invoke($"端侧 3D 预设：{OnDeviceDepthController.PresetLabel(preset)}");
            RefreshVisuals();
        }

        void OpenDepthCalibrationFromPopup()
        {
            Haptics.Click();
            Close();
            topBar?.OpenDepthCalibrationPopup();
        }

        void StepDisparity(float delta)
        {
            if (!player) return;
            Haptics.Tick();
            if (manager && manager.IsOnDevice3DActive && player.OnDeviceDepth)
            {
                float step = delta > 0f ? 0.002f : -0.002f;
                float targetStr = Mathf.Round((player.OnDeviceDepth.StereoStrength + step) * 1000f) / 1000f;
                player.OnDeviceDepth.SetStereoStrength(targetStr, persist: true);
                feedbackSink?.Invoke($"端侧 3D 强度 {player.OnDeviceDepth.StereoStrength * 100f:0.00}%");
                RefreshVisuals();
                return;
            }
            float minDisp = player.IsPanoMode.Value ? MyVulkanSurfacePlugin.PanoDisparityMin : -0.015f;
            float maxDisp = player.IsPanoMode.Value ? MyVulkanSurfacePlugin.PanoDisparityMax : 0.035f;
            float target = Mathf.Clamp(Mathf.Round((player.PanoDisparity + delta) * 2000f) / 2000f, minDisp, maxDisp);
            player.SetPanoDisparity(target);
            feedbackSink?.Invoke($"3D 视差 {player.PanoDisparity * 100f:+0.00;-0.00;+0.00}%");
            RefreshVisuals();
        }

        void ResetDisparity()
        {
            if (!player) return;
            Haptics.Click();
            if (manager && manager.IsOnDevice3DActive && player.OnDeviceDepth)
            {
                player.OnDeviceDepth.ResetStereoStrength(persist: true);
                feedbackSink?.Invoke($"端侧 3D 强度已复位 ({player.OnDeviceDepth.StereoStrength * 100f:0.00}%)");
                RefreshVisuals();
                return;
            }
            player.SetPanoDisparity(0f);
            feedbackSink?.Invoke("3D 视差已复位");
            RefreshVisuals();
        }

        void RecenterView()
        {
            var pano = PlayerApp.GetPanoModeController();
            if (pano && player && player.IsPanoMode.Value)
            {
                pano.RecenterPanorama();
                feedbackSink?.Invoke("已回正全景视角");
                return;
            }
            var placer = FindFirstObjectByType<PlaceOnStart>(FindObjectsInactive.Include);
            if (placer) placer.RepositionPanel();
            else if (Application.platform == RuntimePlatform.Android && OVRManager.display != null)
                OVRManager.display.RecenterPose();
            feedbackSink?.Invoke("已回正视角");
        }

        void OnQualityChanged(QualityTier _) => RefreshVisuals();

        public void Open(Transform customAnchor = null, bool placeAbove = false)
        {
            if (host == null) return;
            RefreshVisuals();
            host.Open(this, player, customAnchor, placeAbove);
        }

        internal void ConfirmRestart(Action action)
        {
            if (!IsOpen) Open();
            restartAction = action;
            restartDialog.SetAsLastSibling();
            restartDialog.gameObject.SetActive(true);
        }

        internal void DismissRestart()
        {
            if (restartAction != null) Close();
        }

        public void Close()
        {
            restartAction = null;
            if (restartDialog) restartDialog.gameObject.SetActive(false);
            host?.Close(this);
        }

        public void Toggle(Transform customAnchor = null, bool placeAbove = false)
        {
            if (IsOpen) Close();
            else Open(customAnchor, placeAbove);
        }

        void LateUpdate()
        {
            if (IsOpen) host.PlaceAtAnchor(player);
        }

        void PlaceAtAnchor() => host?.PlaceAtAnchor(player);

        void RebuildPartPillsIfNeeded(int partCount, int activeIndex, bool keepWindow = false)
        {
            if (!partPillsHost || !partRow.gameObject.activeSelf || cachedStyle == null) return;
            var labels = manager != null ? manager.PartLabels : null;
            const int windowSize = 4;
            int clampedActive = partCount > 0 ? Mathf.Clamp(activeIndex, 0, partCount - 1) : -1;
            int maxStart = Mathf.Max(0, partCount - windowSize);
            if (!keepWindow && (partCount != lastPartCount || activeIndex != lastPartIndex))
            {
                if (clampedActive < partWindowStart || clampedActive >= partWindowStart + windowSize)
                    partWindowStart = Mathf.Clamp(clampedActive - 1, 0, maxStart);
            }
            partWindowStart = Mathf.Clamp(partWindowStart, 0, maxStart);
            string allLabels = labels != null && labels.Count > 0 ? string.Join("|", labels) : "";
            string sig = $"{partCount}:{activeIndex}:{partWindowStart}:{allLabels}";
            if (partCount == lastPartCount && activeIndex == lastPartIndex && sig == lastPartSignature)
                return;
            lastPartCount = partCount;
            lastPartIndex = activeIndex;
            lastPartSignature = sig;

            Clear(partPillsHost);
            partButtons.Clear();
            if (partCount <= 1) return;

            const int maxDirectPills = 5;
            if (partCount <= maxDirectPills)
            {
                float gap = 8f;
                float pillW = (ControlWidth - gap * (partCount - 1)) / partCount;
                for (int i = 0; i < partCount; i++)
                {
                    int targetIdx = i;
                    string caption = (labels != null && i < labels.Count && !string.IsNullOrEmpty(labels[i]))
                        ? labels[i] : $"Part {i + 1}";
                    var btn = PillButton(partPillsHost, caption, () => SwitchToPart(targetIdx), cachedStyle, i == activeIndex, false, 15f);
                    btn.name = "Part_" + (i + 1);
                    Box((RectTransform)btn.transform, i * (pillW + gap), 0f, pillW, 38f);
                    partButtons.Add(btn);
                }
                return;
            }

            // Windowed switcher: ◀ / ▶ page the visible pill window without forcing intermediate decoder reloads.
            const float arrowW = 44f, gapW = 8f;
            int start = partWindowStart;
            var prev = PillButton(partPillsHost, "◀", () =>
            {
                Haptics.Tick();
                partWindowStart = Mathf.Max(0, partWindowStart - windowSize);
                RebuildPartPillsIfNeeded(partCount, activeIndex, keepWindow: true);
            }, cachedStyle, false, false, 15f);
            prev.name = "Part_Prev";
            prev.interactable = start > 0;
            Box((RectTransform)prev.transform, 0f, 0f, arrowW, 38f);

            float middleAvail = ControlWidth - (arrowW + gapW) * 2f;
            float itemW = (middleAvail - gapW * (windowSize - 1)) / windowSize;
            for (int k = 0; k < windowSize && start + k < partCount; k++)
            {
                int targetIdx = start + k;
                string caption = (labels != null && targetIdx < labels.Count && !string.IsNullOrEmpty(labels[targetIdx]))
                    ? labels[targetIdx] : $"Part {targetIdx + 1}";
                var btn = PillButton(partPillsHost, caption, () => SwitchToPart(targetIdx), cachedStyle, targetIdx == clampedActive, false, 14.5f);
                btn.name = "Part_" + (targetIdx + 1);
                Box((RectTransform)btn.transform, arrowW + gapW + k * (itemW + gapW), 0f, itemW, 38f);
                partButtons.Add(btn);
            }

            var next = PillButton(partPillsHost, "▶", () =>
            {
                Haptics.Tick();
                partWindowStart = Mathf.Min(maxStart, partWindowStart + windowSize);
                RebuildPartPillsIfNeeded(partCount, activeIndex, keepWindow: true);
            }, cachedStyle, false, false, 15f);
            next.name = "Part_Next";
            next.interactable = start + windowSize < partCount;
            Box((RectTransform)next.transform, ControlWidth - arrowW, 0f, arrowW, 38f);
        }

        void SwitchToPart(int index)
        {
            if (!manager) return;
            Haptics.Click();
            if (manager.SwitchPart(index))
            {
                feedbackSink?.Invoke(manager.ActiveSourceDescriptor?.IsPgc == true
                    ? $"正在切换至 {manager.SelectedPartLabel}" : $"切换至分段 {index + 1}/{manager.PartCount}");
                RefreshVisuals();
            }
        }

        void UpdateDynamicLayout(
            bool showVr,
            bool showVrVertical,
            bool showCurvature,
            bool showAi3D,
            bool showDepthPreset,
            bool showSharpness,
            bool showDisparity,
            bool showEyeOrder,
            bool showPacking,
            bool showChromaSliders)
        {
            float y = 202f;
            const float rowStep = 50f;
            const float compactStep = 46f;
            bool anyExtra = false;
#if ABPLAYER_PICO
            bool projection = sections.Index == 0;
            bool stereo = sections.Index == 1;
            bool matting = sections.Index == 2;
            if (matting) y = 140;
            showCurvature &= projection;
            showPacking &= stereo;
            showVrVertical &= projection;
            showAi3D &= stereo;
            showDepthPreset &= stereo;
            showSharpness &= stereo;
            showDisparity &= stereo;
            showEyeOrder &= stereo;
            showChromaSliders &= matting;
#else
            const bool projection = true, matting = true;
#endif

            if (autoDetectRow && projection)
            {
                autoDetectRow.gameObject.SetActive(true);
                Box(autoDetectRow, 0f, y, PanelWidth, 42f);
                y += rowStep;
                anyExtra = true;
            }
            if (curvatureRow)
            {
                curvatureRow.gameObject.SetActive(showCurvature);
                if (showCurvature) { Box(curvatureRow, 0f, y, PanelWidth, 42f); y += rowStep; anyExtra = true; }
            }
            packingRow.gameObject.SetActive(showPacking);
            if (showPacking) { Box(packingRow, 0f, y, PanelWidth, 42f); y += rowStep; anyExtra = true; }
            if (vrViewRow && projection)
            {
                vrViewRow.gameObject.SetActive(showVr);
                if (showVr) { Box(vrViewRow, 0f, y, PanelWidth, 42f); y += rowStep; anyExtra = true; }
            }
            if (vrZoomRow && projection)
            {
                vrZoomRow.gameObject.SetActive(showVr);
                if (showVr) { Box(vrZoomRow, 0f, y, PanelWidth, 42f); y += rowStep; anyExtra = true; }
            }
            if (vrVerticalRow)
            {
                vrVerticalRow.gameObject.SetActive(showVrVertical);
                if (showVrVertical) { Box(vrVerticalRow, 0f, y, PanelWidth, 42f); y += rowStep; anyExtra = true; }
            }
            if (ai3DRow)
            {
                ai3DRow.gameObject.SetActive(showAi3D);
                if (showAi3D) { Box(ai3DRow, 0f, y, PanelWidth, 42f); y += rowStep; anyExtra = true; }
            }
            if (depthPresetRow)
            {
                depthPresetRow.gameObject.SetActive(showDepthPreset);
                if (showDepthPreset) { Box(depthPresetRow, 0f, y, PanelWidth, 42f); y += rowStep; anyExtra = true; }
            }
#if ABPLAYER_PICO
            if (picoSharpnessRow)
            {
                picoSharpnessRow.gameObject.SetActive(showSharpness);
                if (showSharpness) { Box(picoSharpnessRow, 0f, y, PanelWidth, 42f); y += rowStep; anyExtra = true; }
            }
#endif
            if (disparityRow)
            {
                disparityRow.gameObject.SetActive(showDisparity);
                if (showDisparity) { Box(disparityRow, 0f, y, PanelWidth, 42f); y += rowStep; anyExtra = true; }
            }
            if (eyeOrderRow)
            {
                eyeOrderRow.gameObject.SetActive(showEyeOrder);
                if (showEyeOrder) { Box(eyeOrderRow, 0f, y, PanelWidth, 42f); y += rowStep; anyExtra = true; }
            }
            if (chromaRow && matting)
            {
                chromaRow.gameObject.SetActive(true);
                Box(chromaRow, 0f, y, PanelWidth, 42f);
                y += rowStep;
                anyExtra = true;
            }
            if (chromaTolRow)
            {
                chromaTolRow.gameObject.SetActive(showChromaSliders);
                if (showChromaSliders) { Box(chromaTolRow, 0f, y, PanelWidth, 42f); y += compactStep; }
            }
            if (chromaSmoothRow)
            {
                chromaSmoothRow.gameObject.SetActive(showChromaSliders);
                if (showChromaSliders) { Box(chromaSmoothRow, 0f, y, PanelWidth, 42f); y += compactStep; }
            }
            if (chromaSpillRow)
            {
                chromaSpillRow.gameObject.SetActive(showChromaSliders);
                if (showChromaSliders) { Box(chromaSpillRow, 0f, y, PanelWidth, 42f); y += compactStep; }
            }
#if ABPLAYER_PICO
            bool showRvm = matting && !PicoDevice.IsFourSeries;
            bool showRvmSliders = showRvm && player && player.IsRvmMattingActive;
            if (picoRvmRow) picoRvmRow.gameObject.SetActive(showRvm);
            if (showRvm && picoRvmRow)
            {
                Box(picoRvmRow, 0f, y, PanelWidth, 42f);
                y += rowStep;
                anyExtra = true;
            }
            if (picoRvmThreshRow)
            {
                picoRvmThreshRow.gameObject.SetActive(showRvmSliders);
                if (showRvmSliders) { Box(picoRvmThreshRow, 0f, y, PanelWidth, 42f); y += compactStep; }
            }
            if (picoRvmSoftRow)
            {
                picoRvmSoftRow.gameObject.SetActive(showRvmSliders);
                if (showRvmSliders) { Box(picoRvmSoftRow, 0f, y, PanelWidth, 42f); y += compactStep; }
            }
            if (picoRvmBoostRow)
            {
                picoRvmBoostRow.gameObject.SetActive(showRvmSliders);
                if (showRvmSliders) { Box(picoRvmBoostRow, 0f, y, PanelWidth, 42f); y += compactStep; }
            }
#endif
            if (partRow)
                partRow.gameObject.SetActive(false);
            if (bottomDivider)
            {
                bottomDivider.gameObject.SetActive(anyExtra);
                if (anyExtra)
                {
                    Box(bottomDivider, PadX, y + 2f, PanelWidth - PadX * 2f, 1.5f);
                    y += 14f;
                }
            }
            if (viewModeRow && projection)
            {
                Box(viewModeRow, 0f, y, PanelWidth, 42f);
                y += 50f;
            }
            if (bottomHint)
            {
                float hintHeight = showVr ? 38f : 24f;
                Box(bottomHint.rectTransform, PadX, y, PanelWidth - PadX * 2f, hintHeight);
                y += hintHeight + 14f;
            }

            float targetHeight = Mathf.Max(288f, y);
            if (!Mathf.Approximately(currentPanelSize.y, targetHeight))
            {
                currentPanelSize = new Vector2(PanelWidth, targetHeight);
                host?.SetSize(currentPanelSize);
                if (IsOpen) PlaceAtAnchor();
            }
        }

        public void RefreshVisuals()
        {
            if (!player || !front) return;
            int proj = (int)player.Projection;
            int sourceStereo = player.StereoLayout;
            int displayStereo = manager ? manager.CurrentDisplayStereoLayout : player.StereoLayout;
            string qualityKey = MyVulkanSurfacePlugin.NormalizeQualityKey(player.CurrentQualityKey);
            bool inPano = player.IsPanoMode.Value;
            bool onDeviceActive = manager && manager.IsOnDevice3DActive;
            if (player.OnDeviceDepth && !ReferenceEquals(subscribedDepth, player.OnDeviceDepth))
            {
                if (subscribedDepth) subscribedDepth.StateChanged -= RefreshVisuals;
                subscribedDepth = player.OnDeviceDepth;
                subscribedDepth.StateChanged += RefreshVisuals;
            }
            bool showAi3D = manager && manager.OrdinaryFlat;
            bool showDepthPreset = showAi3D && onDeviceActive;
            bool showCurvature = !inPano && player.Projection == Projection.Flat;
            bool showVrVertical = player.Projection != Projection.Flat && displayStereo != 0;
            bool showDisparity = displayStereo != 0 || onDeviceActive;
            bool showEyeOrder = displayStereo != 0 && !onDeviceActive;
            bool showPacking = manager && manager.CanAdjustStereoPacking;
            var chromaCfg = player.ChromaKey;
            bool showChromaSliders = chromaCfg.UsesColorKey;
            int partCount = manager ? manager.PartCount : 0;
            bool showParts = partCount > 1;

            RebuildQualityPillsIfNeeded();

            if (headingText) headingText.text = inPano ? "VR 空间与立体调节" : "空间与立体格式";
            if (rescueScreenButton) rescueScreenButton.gameObject.SetActive(!inPano && !FixedVenueAdapter.IsSeated);

            for (int i = 0; i < projectionButtons.Length; i++)
                if (projectionButtons[i]) SetPillSelected(projectionButtons[i], i == proj);
            for (int i = 0; i < stereoButtons.Length; i++)
                if (stereoButtons[i]) SetPillSelected(stereoButtons[i], !onDeviceActive && i == sourceStereo);
            if (showCurvature)
            {
                bool seatedLocked = FixedVenueAdapter.IsSeated;
                for (int i = 0; i < curvatureButtons.Length; i++)
                {
                    if (!curvatureButtons[i]) continue;
                    curvatureButtons[i].gameObject.SetActive(!seatedLocked);
                    if (!seatedLocked) SetPillSelected(curvatureButtons[i], i == (int)ScreenCurvature.FreePreset);
                }
                if (fixedCurvatureStatus)
                {
                    fixedCurvatureStatus.transform.parent.gameObject.SetActive(seatedLocked);
                    if (seatedLocked)
                    {
                        float vr = FixedVenueAdapter.ActiveCurveRadius;
                        fixedCurvatureStatus.text = vr > 0f ? $"固定弧幕 · R={vr:0.0}m" : "固定直幕 · 需解锁自由屏";
                    }
                }
                if (fixedUnlockFreeButton)
                    fixedUnlockFreeButton.gameObject.SetActive(seatedLocked);
            }
            if (showPacking)
            {
                var captions = sourceStereo == 2 ? OuPackingLabels : SbsPackingLabels;
                for (int i = 0; i < packingButtons.Length; i++)
                {
                    packingLabels[i].text = captions[i];
                    SetPillSelected(packingButtons[i], i == (int)manager.PackingOverride);
                }
            }
            bool rtxOnline = manager && manager.CanUsePcRtx3DForCurrentFeed;
            bool rtxActive = manager && manager.CurrentDisplayMode == PlaybackDisplayMode.PcRtx3D;
            bool showRtxButton = rtxOnline || rtxActive;
            bool dv5 = showAi3D && player.IsDv5Active;
            if (onDevice3DButton)
            {
                bool blockedByMatting = player.IsChromaKeyActive || player.IsRvmMattingBusyOrActive;
                SetPillSelected(onDevice3DButton, onDeviceActive);
                onDevice3DButton.interactable = !blockedByMatting && (onDeviceActive || (manager && manager.CanUseOnDevice3DForCurrentFeed));
                Box((RectTransform)onDevice3DButton.transform, ControlX, 1f, showRtxButton ? 258f : ControlWidth, 40f);
                var devTxt = onDevice3DButton.GetComponentInChildren<TMP_Text>(true);
                if (devTxt) devTxt.text = player.IsRvmMattingBusyOrActive ? "AI 抠像中暂不支持端侧 3D"
                    : player.IsChromaKeyActive ? "抠像中暂不支持端侧 3D"
                    : onDeviceActive ? "端侧 3D · 播放中"
                    : dv5 ? "杜比视界 P5 暂不支持端侧 3D"
                    : (manager && manager.IsOnDevice3DBlockedByResolution) ? "8K 暂不支持端侧 3D"
                    : "端侧 3D · 离线可用";
            }
            if (pcRtx3DButton)
            {
                pcRtx3DButton.gameObject.SetActive(showRtxButton);
                if (showRtxButton)
                {
                    Box((RectTransform)pcRtx3DButton.transform, ControlX + 274f, 1f, 258f, 40f);
                    SetPillSelected(pcRtx3DButton, rtxActive);
                    pcRtx3DButton.interactable = rtxOnline && !rtxActive;
                    var txt = pcRtx3DButton.GetComponentInChildren<TMP_Text>(true);
                    if (txt)
                    {
                        var live = manager.CurrentLiveCache;
                        txt.color = Color.white;
                        txt.text = rtxActive
                            ? (manager.IsPcRealtimePlayback ? "电脑实时 3D 播放中" : "缓存 3D 播放中")
                            : live?.Full == true ? "切换至缓存 3D"
                            : (player.SecondaryReady || live?.Realtime == true) ? "切换至电脑实时 3D"
                            : manager.IsConverting ? "查看电脑 3D 进度" : "开启电脑实时 3D";
                    }
                }
            }
            string activePrefLabel = FormatQualityLabel(qualityKey, "");
            for (int i = 0; i < qualityButtons.Count && i < qualityKeys.Count; i++)
            {
                bool available = i >= qualityAvailabilities.Count || qualityAvailabilities[i];
                bool selected = available && string.Equals(qualityKeys[i], qualityKey, StringComparison.OrdinalIgnoreCase);
                if (selected && i < qualityDisplayLabels.Count) activePrefLabel = qualityDisplayLabels[i];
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

            float curSpeed = player.PlaybackSpeed > 0.01f ? player.PlaybackSpeed : 1.0f;
            for (int i = 0; i < speedButtons.Length; i++)
                if (speedButtons[i]) SetPillSelected(speedButtons[i], Mathf.Abs(curSpeed - SpeedChoices[i]) < 0.03f);

            if (zoomReadout) zoomReadout.text = $"{player.PanoZoom:0.00}x";
            if (zoomResetButton) zoomResetButton.interactable = Mathf.Abs(player.PanoZoom - 1f) > 0.005f;

            if (vrVerticalReadout)
            {
                float vPct = player.PanoVerticalOffset * 100f;
                vrVerticalReadout.text = Mathf.Abs(vPct) < 0.005f ? "0.00" : $"{vPct:+0.00;-0.00}";
            }
            if (vrVerticalResetButton)
                vrVerticalResetButton.interactable = Mathf.Abs(player.PanoVerticalOffset) > 0.0001f;

            if (autoDetectFilenameButton) SetPillSelected(autoDetectFilenameButton, VideoPlayerManager.AutoDetectFilenameEnabled);
            if (autoDetectAspectButton) SetPillSelected(autoDetectAspectButton, VideoPlayerManager.AutoDetectAspectRatioEnabled);
            if (autoDetectStatusReadout)
            {
                if (manager != null && manager.HasManualStereoOverride)
                    autoDetectStatusReadout.text = "手动覆盖";
                else if (manager?.LastStereoDetectResult != null)
                    autoDetectStatusReadout.text = "自动·" + StereoAutoDetectRules.SignalSourceLabel(manager.LastStereoDetectResult.SignalSource);
                else
                    autoDetectStatusReadout.text = "自动·默认";
            }

            for (int i = 0; i < chromaButtons.Length; i++)
                if (chromaButtons[i]) SetPillSelected(chromaButtons[i], i == (int)chromaCfg.Mode);

            if (showChromaSliders)
            {
                syncingChromaSliders = true;
                try
                {
                    if (chromaTolSlider) chromaTolSlider.SetValueWithoutNotify(chromaCfg.Tolerance);
                    if (chromaSmoothSlider) chromaSmoothSlider.SetValueWithoutNotify(chromaCfg.Smoothness);
                    if (chromaSpillSlider) chromaSpillSlider.SetValueWithoutNotify(chromaCfg.SpillSuppression);
                }
                finally
                {
                    syncingChromaSliders = false;
                }
                RefreshChromaReadouts();
            }

            if (showEyeOrder)
            {
                bool swapped = player.StereoEyesSwapped;
                if (eyeOrderButtons[0]) SetPillSelected(eyeOrderButtons[0], !swapped);
                if (eyeOrderButtons[1]) SetPillSelected(eyeOrderButtons[1], swapped);
            }

            if (disparityReadout)
            {
                if (onDeviceActive && player.OnDeviceDepth)
                {
                    disparityReadout.text = player.OnDeviceDepth.StereoStrengthLabel;
                }
                else
                {
                    float pct = player.PanoDisparity * 100f;
                    disparityReadout.text = Mathf.Abs(pct) < 0.005f ? "+0.00%" : $"{pct:+0.00;-0.00}%";
                }
            }
            if (player.OnDeviceDepth)
            {
                for (int i = 0; i < depthPresetButtons.Length; i++)
                {
                    if (depthPresetButtons[i])
                        SetPillSelected(depthPresetButtons[i], player.OnDeviceDepth.MatchesPreset((OnDeviceDepthPreset)i));
                }
            }
            if (disparityResetButton)
            {
                disparityResetButton.interactable = (onDeviceActive && player.OnDeviceDepth)
                    ? player.OnDeviceDepth.PicoExtreme || Mathf.Abs(player.OnDeviceDepth.StereoStrength - OnDeviceDepthController.DefaultStereoStrength) > 0.0002f
                    : Mathf.Abs(player.PanoDisparity) > 0.0001f;
            }

            if (showParts) RebuildPartPillsIfNeeded(partCount, manager.CurrentPartIndex);
            else if (lastPartCount > 1) RebuildPartPillsIfNeeded(0, -1);

            if (sphereButton) SetPillSelected(sphereButton, inPano);
            if (flatPreviewButton) SetPillSelected(flatPreviewButton, !inPano);
            if (recenterButton) recenterButton.interactable = true;

            if (qualityHint)
                qualityHint.text = PlaybackTonePopup.QualityHint(player, manager?.ActiveSourceDescriptor, qualityKey, activePrefLabel);

            if (bottomHint)
            {
                bottomHint.text = inPano
                    ? "VR 模式：拖底部细条或按住握把旋转视角 · 扳机+摇杆缩放 · 长按 B/Y 回正 · 纯黑无透视"
                    : player.Projection != Projection.Flat
                        ? "平面预览模式：点击画面下方「进入 3D 世界」即可进入沉浸球幕"
                        : showPacking
                            ? (sourceStereo == 2 ? "画面偏扁时选半高，偏高时选全高" : "画面偏窄时选半宽，偏宽时选全宽")
                        : showAi3D
                            ? (onDeviceActive ? (
#if ABPLAYER_PICO
                                    player.IsPicoMono2StereoActive
                                    ? "原生 NPU · 极限沿用旧版最强视差，直线可能弯曲。调节强度即可退出。"
                                    :
#endif
                                    "当前：端侧 3D（头显本地推理，离线可用）")
                                : rtxActive ? (manager.IsPcRealtimePlayback
                                    ? "当前：电脑实时 3D（边转边看，支持拖动，完成后自动转为缓存 3D）"
                                    : "当前：缓存 3D（电脑完整离线缓存，拖动零等待）")
                                : dv5 ? "杜比视界 Profile 5 暂不支持端侧 3D"
                                : rtxOnline ? "可选端侧 3D（离线可用），或开启电脑实时 3D / 缓存 3D"
                                : "端侧 3D · 头显本地离线可用")
                            : "原生 3D 立体模式：可微调视差或校准片源左右/上下分屏";
            }

#if ABPLAYER_PICO
            bool nativeMono = player.UsesPicoMono2StereoMode;
            bool showExtreme = onDeviceActive && player.OnDeviceDepth && player.OnDeviceDepth.CanSelectPicoExtreme;
            LayoutPicoDepthPresets(showExtreme);
            if (showExtreme && picoExtremeButton)
                SetPillSelected(picoExtremeButton, player.OnDeviceDepth.PicoExtreme);
            int activeSharpness = OnDeviceDepthController.PicoDepthSharpness;
            for (int i = 0; i < picoSharpnessButtons.Length; i++)
            {
                if (!picoSharpnessButtons[i]) continue;
                SetPillSelected(picoSharpnessButtons[i], !nativeMono && i == activeSharpness);
                picoSharpnessButtons[i].interactable = !nativeMono;
            }
            if (picoSharpnessGroup)
            {
                picoSharpnessGroup.alpha = nativeMono ? 0.36f : 1f;
                picoSharpnessGroup.interactable = !nativeMono;
                picoSharpnessGroup.blocksRaycasts = !nativeMono;
            }
            RefreshPicoRvmVisuals();
#endif

#if ABPLAYER_PICO
            if (sections.Index == 2)
                bottomHint.text = "纯色背景用绿幕或蓝幕，普通视频可用 AI 人像抠像。";
            else if (sections.Index == 0 && !inPano && player.Projection == Projection.Flat)
                bottomHint.text = "左右或上下分屏的视频可在「立体与 3D」选择格式。";
#endif
            UpdateDynamicLayout(inPano, showVrVertical, showCurvature, showAi3D, showDepthPreset, showAi3D && onDeviceActive, showDisparity, showEyeOrder, showPacking, showChromaSliders);
        }

#if ABPLAYER_PICO
        void LayoutPicoDepthPresets(bool showExtreme)
        {
            if (!picoExtremeButton || picoExtremeButton.gameObject.activeSelf == showExtreme) return;
            picoExtremeButton.gameObject.SetActive(showExtreme);
            float stride = showExtreme ? 96f : 114f;
            for (int i = 0; i < depthPresetButtons.Length; i++)
                Box((RectTransform)depthPresetButtons[i].transform, ControlX + i * stride, 2f, stride - 10f, 38f);
            float offset = showExtreme ? 386f : 350f;
            Box((RectTransform)advancedDepthButton.transform, ControlX + offset, 2f, ControlWidth - offset, 38f);
        }

        void ToggleRvmFromPopup()
        {
            if (!player) return;
            Haptics.Click();
            player.ToggleRvmMatting(out string msg);
            if (!string.IsNullOrEmpty(msg)) feedbackSink?.Invoke(msg);
            RefreshVisuals();
        }

        void OnRvmSliderChanged(float _)
        {
            if (syncingRvmSliders || !player) return;
            float thr = picoRvmThreshSlider ? picoRvmThreshSlider.value : player.RvmMatting.Threshold;
            float soft = picoRvmSoftSlider ? picoRvmSoftSlider.value : player.RvmMatting.EdgeSoftness;
            float boost = picoRvmBoostSlider ? picoRvmBoostSlider.value : player.RvmMatting.ForegroundBoost;
            player.SetRvmMattingParams(thr, soft, boost, persistPrefs: true);
            RefreshPicoRvmReadouts();
        }

        void ResetRvmParamsFromPopup()
        {
            if (!player) return;
            Haptics.Click();
            player.ResetRvmMattingParams(persistPrefs: true);
            feedbackSink?.Invoke("AI 抠像参数已恢复默认");
            RefreshVisuals();
        }

        void RefreshPicoRvmReadouts()
        {
            if (!player) return;
            var cfg = player.RvmMatting;
            if (picoRvmThreshReadout) picoRvmThreshReadout.text = $"{Mathf.RoundToInt(cfg.Threshold * 100f)}%";
            if (picoRvmSoftReadout) picoRvmSoftReadout.text = $"{Mathf.RoundToInt(cfg.EdgeSoftness * 100f)}%";
            if (picoRvmBoostReadout) picoRvmBoostReadout.text = $"{Mathf.RoundToInt(cfg.ForegroundBoost * 100f)}%";
        }

        void RefreshPicoRvmVisuals()
        {
            if (!player || !picoRvmToggleButton) return;
            bool busyOrActive = player.IsRvmMattingBusyOrActive;
            bool canEnable = busyOrActive || player.EvaluateRvmEligibility().Allowed;
            SetPillSelected(picoRvmToggleButton, busyOrActive);
            picoRvmToggleButton.interactable = canEnable;
            var btnTxt = picoRvmToggleButton.GetComponentInChildren<TMP_Text>(true);
            if (btnTxt)
            {
                btnTxt.text = busyOrActive
                    ? RvmMattingRules.StateLabel(player.RvmState, player.RvmQualityTier, player.RvmDownloadProgress)
                    : (player.Projection == Projection.Equirect180 ? "VR180 人像破屏" : "开启 AI 人像透视");
            }
            if (picoRvmStatusReadout)
            {
                RefreshPicoRvmStatusReadout();
            }
            if (player.IsRvmMattingActive)
            {
                syncingRvmSliders = true;
                try
                {
                    var cfg = player.RvmMatting;
                    if (picoRvmThreshSlider) picoRvmThreshSlider.SetValueWithoutNotify(cfg.Threshold);
                    if (picoRvmSoftSlider) picoRvmSoftSlider.SetValueWithoutNotify(cfg.EdgeSoftness);
                    if (picoRvmBoostSlider) picoRvmBoostSlider.SetValueWithoutNotify(cfg.ForegroundBoost);
                }
                finally
                {
                    syncingRvmSliders = false;
                }
                RefreshPicoRvmReadouts();
            }
        }

        void RefreshPicoRvmStatusReadout()
        {
            if (!player || !picoRvmStatusReadout) return;
            picoRvmStatusReadout.text = player.IsRvmMattingActive
                ? $"{player.RvmLastInferenceMs:0.0}ms · 延时{player.RvmAudioSyncDelayMs}ms"
                : (player.IsDv5Active ? "杜比视界 P5 暂不支持"
                    : (player.Projection == Projection.Equirect360 ? "VR360 暂不支持" : "LiteRT 端侧"));
        }

        void SelectPicoDepthSharpness(int level)
        {
            if (!player) return;
            Haptics.Click();
            int clamped = Mathf.Clamp(level, 0, OnDeviceDepthController.PicoSharpnessCount - 1);
            player.SetPicoDepthSharpness(clamped);
            feedbackSink?.Invoke("深度边缘：" + OnDeviceDepthController.PicoSharpnessDescriptions[clamped]);
            RefreshVisuals();
        }
#endif

        void OnDestroy()
        {
            if (subscribedDepth) subscribedDepth.StateChanged -= RefreshVisuals;
            if (player)
            {
                player.FormatChanged -= RefreshVisuals;
                player.ChromaKeyChanged -= RefreshVisuals;
                player.RvmMattingChanged -= RefreshVisuals;
#if ABPLAYER_PICO
                player.RvmTelemetryChanged -= RefreshPicoRvmStatusReadout;
#endif
                player.QualityChanged -= OnQualityChanged;
                player.SpeedChanged -= RefreshVisuals;
                player.OnDevice3DStateChanged -= RefreshVisuals;
            }
            if (manager) manager.PartsChanged -= RefreshVisuals;
            ScreenCurvature.Changed -= RefreshVisuals;
            FixedVenueAdapter.SeatChanged -= RefreshVisuals;
            host?.Dispose();
        }
    }
}
