using System;
using System.Collections.Generic;
using System.Text;
using Oculus.Interaction;
using Oculus.Interaction.Surfaces;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;

namespace ABPlayer
{
    /// <summary>
    /// Floating frosted-glass Subtitle control popover (Enable toggle, Resolve / AI Transcribe / Bilingual Translate,
    /// Primary &amp; Secondary Track Selectors, Independent Primary &amp; Secondary Timing Offsets,
    /// Stereo Placement: Auto / Fixed Band / In-Picture, Font Size, Backplate Opacity)
    /// using ABPlayer's Quest-safe 3-node Underlay -5 architecture (isolated captureLayer 10),
    /// working in both Flat and Pano modes.
    /// </summary>
    public sealed class PlaybackSubtitlePopup : MonoBehaviour
    {
#if ABPLAYER_PICO
        static readonly Vector2 DefaultPanelSize = new(660f, 556f);
        const float MaxPanelHeight = 760f;
#else
        static readonly Vector2 DefaultPanelSize = new(660f, 504f);
        const float MaxPanelHeight = 672f;
#endif
        const float RowStep = 52f;
        const float PadX = 28f;
        const float ControlX = 114f;
        const float ControlWidth = 660f - ControlX - PadX; // 518f

        static readonly string[] PlacementLabels = { "智能立体", "固定字幕带", "片内叠加" };
        static readonly string[] SizeLabels = { "小", "标准", "大" };
        static readonly string[] OpacityLabels = { "浅", "标准", "深" };

        CatalogAppearance cachedStyle;
        TopBarPanelView topBar;
        SubtitleController controller;
        MyVulkanSurfacePlugin player;
        FloatingOverlayHost host;
        RectTransform front;
        Vector2 currentPanelSize = DefaultPanelSize;
#if ABPLAYER_PICO
        RectTransform mainPageRoot;
        PicoUiTabs sections;
        RectTransform BodyRoot => mainPageRoot ? mainPageRoot : front;
        RectTransform offlineAsrRow;
        Button offlineAsrToggleButton, offlineAsrTranslateButton, offlineAsrModelsButton;
        TMP_Text offlineAsrToggleLabel, offlineAsrTranslateLabel;
        OfflineAsrModelSubPage modelSubPage;
        bool showingModelSubPage;
#else
        RectTransform BodyRoot => front;
#endif

        Button toggleButton, resolveButton, transcribeButton, translateButton, heightResetButton;
        TMP_Text toggleLabel, resolveLabel, transcribeLabel, statusHint, heightValueLabel;
        Slider heightSlider;
        bool syncingHeightSlider;
        RectTransform primaryTracksRow, primaryTrackPillsHost;
        TMP_Text primaryTracksLabel;
        RectTransform secondaryTracksRow, secondaryTrackPillsHost;
        RectTransform primaryOffsetRow, secondaryOffsetRow;
        Button primaryOffsetMinusBtn, primaryOffsetPlusBtn, primaryOffsetResetBtn;
        Button secondaryOffsetMinusBtn, secondaryOffsetPlusBtn, secondaryOffsetResetBtn;
        TMP_Text primaryOffsetReadout, secondaryOffsetReadout;
        RectTransform placementRow, sizeRow, opacityRow, heightRow, bottomDivider;
        readonly List<Button> primaryTrackButtons = new();
        readonly List<string> primaryTrackButtonKeys = new();
        string lastPrimaryTracksSig = "";
        readonly List<Button> secondaryTrackButtons = new();
        readonly List<string> secondaryTrackButtonKeys = new();
        string lastSecondaryTracksSig = "";

        readonly Button[] placementButtons = new Button[3];
        readonly Button[] sizeButtons = new Button[3];
        readonly Button[] opacityButtons = new Button[3];

        public bool IsOpen => host != null && host.IsOpen;
        public bool IsHovered => host != null && host.IsHovered;
        public RectTransform Front => front;
        public BoxCollider HitCollider => host?.HitCollider;

        internal void Initialize(CatalogHomeView catalog, TopBarPanelView owner, SubtitleController subtitleController) =>
            Initialize(catalog ? catalog.Style : CatalogAppearance.Active,
                FloatingOverlayHost.ResolveSharedUiParent(catalog, owner), owner, subtitleController);

        internal void Initialize(CatalogAppearance style, Transform sharedUiParent, TopBarPanelView owner, SubtitleController subtitleController)
        {
            topBar = owner;
            controller = subtitleController;
            player = MyVulkanSurfacePlugin.Instance;
            cachedStyle = style ? style : CatalogAppearance.Active;

            host = new FloatingOverlayHost(
                "Subtitle popup root", "Subtitle popup",
                DefaultPanelSize, new Vector2(DefaultPanelSize.x, MaxPanelHeight),
                sortingOrderOffset: 22,
                captureLayer: OverlayCaptureLayers.PlaybackPopover,
                style: cachedStyle,
                sharedUiParent: sharedUiParent,
                owner: topBar);
            front = host.Front;

            BuildBody(cachedStyle);
            if (controller) controller.Changed += RefreshVisuals;
            if (player) player.FormatChanged += RefreshVisuals;
            RefreshVisuals();
        }

        void BuildBody(CatalogAppearance style)
        {
            float w = DefaultPanelSize.x;
#if ABPLAYER_PICO
            mainPageRoot = Rect(front, "Subtitle main page");
            Stretch(mainPageRoot);
#endif

            var heading = PanelText(BodyRoot, "Subtitle heading", "字幕", 22f, style.ink);
            heading.font = style.cardTemplate.Title.font;
            heading.fontStyle = FontStyles.Bold;
            Box(heading.rectTransform, PadX, 22f, 200f, 34f);

            var closeBtn = PillButton(BodyRoot, "× 关闭", () => { Haptics.Click(); Close(); }, style, false, false, 16.5f);
            closeBtn.name = "关闭";
            Box((RectTransform)closeBtn.transform, w - PadX - 96f, 20f, 96f, 36f);

            var divider = Rect(BodyRoot, "Header divider");
            Box(divider, PadX, 68f, w - PadX * 2f, 1.5f);
            Surface(divider, new Color(1f, 1f, 1f, .22f), false, null);

#if ABPLAYER_PICO
            sections = new PicoUiTabs(BodyRoot, style, PadX, 80, w - 2 * PadX, 42, 18,
                "字幕轨道", "转写与翻译", "样式与位置");
            sections.Changed = RefreshVisuals;
            int firstControl = BodyRoot.childCount;
#endif
            // Row 1: Toggle + Track actions
            float y1 = 82f;
            var trackLbl = PanelText(BodyRoot, "Track label", "轨道", 17.5f, new Color(1f, 1f, 1f, .92f));
            trackLbl.fontStyle = FontStyles.Bold;
            Box(trackLbl.rectTransform, PadX, y1 + 4f, 76f, 32f);

            toggleButton = PillButton(BodyRoot, "字幕已开", () => { Haptics.Click(); controller?.SetEnabled(!controller.Enabled); }, style, true, false, 16f);
            toggleButton.name = "字幕开关";
            toggleLabel = toggleButton.GetComponentInChildren<TMP_Text>(true);
            Box((RectTransform)toggleButton.transform, ControlX, y1, 114f, 38f);

            resolveButton = PillButton(BodyRoot, "刷新字幕", () =>
            {
                Haptics.Click();
                if (NeedsLocalSubtitleStoragePermission())
                {
                    DeviceFolderScanner.OpenAllFilesAccessSettings();
                    return;
                }
                controller?.ResolveNow(silent: false);
            }, style, false, false, 16f);
            resolveButton.name = "刷新字幕";
            resolveLabel = resolveButton.GetComponentInChildren<TMP_Text>(true);
            Box((RectTransform)resolveButton.transform, ControlX + 124f, y1, 112f, 38f);
#if ABPLAYER_PICO
            sections.TakeSection(0, firstControl, 60);
#endif

            transcribeButton = PillButton(BodyRoot, "AI 语音转写", () =>
            {
                if (controller == null) return;
                Haptics.Click();
                if (controller.IsTranscribing) controller.CancelTranscription();
                else controller.StartTranscription();
            }, style, false, false, 16f);
            transcribeButton.name = "AI语音转写";
            transcribeLabel = transcribeButton.GetComponentInChildren<TMP_Text>(true);
            Box((RectTransform)transcribeButton.transform, ControlX + 246f, y1, 146f, 38f);

            translateButton = PillButton(BodyRoot, "双语翻译", () => { Haptics.Click(); controller?.RequestTranslation("zh-Hans"); }, style, false, false, 16f);
            translateButton.name = "双语翻译";
            Box((RectTransform)translateButton.transform, ControlX + 402f, y1, 116f, 38f);

#if ABPLAYER_PICO
            sections.TakeSection(1, firstControl, 60);
            Box((RectTransform)transcribeButton.transform, ControlX, 142, 174, 38);
            Box((RectTransform)translateButton.transform, ControlX + 184, 142, 168, 38);
            var online = PanelText(sections[1], "Service label", "在线服务", 17.5f, style.ink);
            Box(online.rectTransform, PadX, 146, 86, 32);
            // PICO Space Pro on-device offline ASR row + Model Management sub-page entry
            offlineAsrRow = Rect(sections[1], "Offline ASR row");
            Box(offlineAsrRow, 0f, 134f, w, 40f);
            var asrLbl = PanelText(offlineAsrRow, "Offline ASR label", "端侧转写", 17.5f, new Color(1f, 1f, 1f, .92f));
            asrLbl.fontStyle = FontStyles.Bold;
            Box(asrLbl.rectTransform, PadX, 4f, 82f, 32f);

            offlineAsrToggleButton = PillButton(offlineAsrRow, "离线转写", () =>
            {
                var asr = controller != null ? controller.OfflineAsr : null;
                if (asr == null) return;
                Haptics.Click();
                asr.ToggleOfflineAsr(out bool needsModel);
                if (needsModel) OpenModelSubPage();
                else RefreshVisuals();
            }, style, false, false, 15.5f);
            offlineAsrToggleButton.name = "离线语音转写";
            offlineAsrToggleLabel = offlineAsrToggleButton.GetComponentInChildren<TMP_Text>(true);
            Box((RectTransform)offlineAsrToggleButton.transform, ControlX, 0f, 174f, 38f);

            offlineAsrTranslateButton = PillButton(offlineAsrRow, "在线翻译: 关", () =>
            {
                var asr = controller != null ? controller.OfflineAsr : null;
                if (asr == null) return;
                Haptics.Click();
                asr.Translator.CycleMode();
                RefreshVisuals();
            }, style, false, false, 15.5f);
            offlineAsrTranslateButton.name = "离线实时翻译";
            offlineAsrTranslateLabel = offlineAsrTranslateButton.GetComponentInChildren<TMP_Text>(true);
            Box((RectTransform)offlineAsrTranslateButton.transform, ControlX + 184f, 0f, 168f, 38f);

            offlineAsrModelsButton = PillButton(offlineAsrRow, "模型管理 ▸", () =>
            {
                Haptics.Click();
                OpenModelSubPage();
            }, style, false, false, 15.5f);
            offlineAsrModelsButton.name = "离线模型管理";
            Box((RectTransform)offlineAsrModelsButton.transform, ControlX + 362f, 0f, 156f, 38f);
            var privacy = PanelText(sections[1], "Translation hint", "端侧转写在头显上运行。开启实时翻译后，文本将发送到翻译服务。", 16, style.muted);
            Box(privacy.rectTransform, PadX, 262, w - 2 * PadX, 40);
#endif

            // Dynamic Primary Track Selector (Bilibili Official/AI tracks or multi-sidecar primary tracks)
            primaryTracksRow = Rect(BodyRoot, "Primary tracks row");
            Box(primaryTracksRow, 0f, 134f, w, 40f);
            primaryTracksLabel = PanelText(primaryTracksRow, "Primary track label", "B站字幕", 17.5f, new Color(1f, 1f, 1f, .92f));
            primaryTracksLabel.fontStyle = FontStyles.Bold;
            Box(primaryTracksLabel.rectTransform, PadX, 4f, 82f, 32f);
            primaryTrackPillsHost = Rect(primaryTracksRow, "Primary track pills");
            Box(primaryTrackPillsHost, ControlX, 0f, ControlWidth, 38f);
            primaryTracksRow.gameObject.SetActive(false);

            // Secondary Track Selector (副字幕：关 / 可选轨...)
            secondaryTracksRow = Rect(BodyRoot, "Secondary tracks row");
            Box(secondaryTracksRow, 0f, 134f, w, 40f);
            var secLbl = PanelText(secondaryTracksRow, "Secondary track label", "副字幕", 17.5f, new Color(1f, 1f, 1f, .92f));
            secLbl.fontStyle = FontStyles.Bold;
            Box(secLbl.rectTransform, PadX, 4f, 82f, 32f);
            secondaryTrackPillsHost = Rect(secondaryTracksRow, "Secondary track pills");
            Box(secondaryTrackPillsHost, ControlX, 0f, ControlWidth, 38f);

            // Primary Timing Offset Row (主偏移: -250ms / 0.0s / +250ms / 重置)
            primaryOffsetRow = BuildOffsetRow(
                "Primary offset row", "主偏移", style,
                () => { Haptics.Tick(); controller?.AdjustPrimaryOffsetMs(-DualSubtitleRules.DefaultOffsetStepMs); },
                () => { Haptics.Tick(); controller?.AdjustPrimaryOffsetMs(DualSubtitleRules.DefaultOffsetStepMs); },
                () => { Haptics.Click(); controller?.ResetPrimaryOffset(); },
                out primaryOffsetMinusBtn, out primaryOffsetReadout, out primaryOffsetPlusBtn, out primaryOffsetResetBtn);

            // Dynamic Secondary Timing Offset Row (副偏移: -250ms / 0.0s / +250ms / 重置)
            secondaryOffsetRow = BuildOffsetRow(
                "Secondary offset row", "副偏移", style,
                () => { Haptics.Tick(); controller?.AdjustSecondaryOffsetMs(-DualSubtitleRules.DefaultOffsetStepMs); },
                () => { Haptics.Tick(); controller?.AdjustSecondaryOffsetMs(DualSubtitleRules.DefaultOffsetStepMs); },
                () => { Haptics.Click(); controller?.ResetSecondaryOffset(); },
                out secondaryOffsetMinusBtn, out secondaryOffsetReadout, out secondaryOffsetPlusBtn, out secondaryOffsetResetBtn);
            secondaryOffsetRow.gameObject.SetActive(false);

#if ABPLAYER_PICO
            sections.TakeSection(0, firstControl);
#endif
            // Stereo placement mode
            placementRow = Rect(BodyRoot, "Placement row");
            Box(placementRow, 0f, 238f, w, 40f);
            var posLbl = PanelText(placementRow, "Placement label", "立体位置", 17.5f, new Color(1f, 1f, 1f, .92f));
            posLbl.fontStyle = FontStyles.Bold;
            Box(posLbl.rectTransform, PadX, 4f, 82f, 32f);
            for (int i = 0; i < PlacementLabels.Length; i++)
            {
                var mode = (SubtitlePlacementMode)i;
                var btn = PillButton(placementRow, PlacementLabels[i], () => { Haptics.Click(); controller?.SetPlacementMode(mode); }, style, false, false, 16.5f);
                btn.name = PlacementLabels[i];
                Box((RectTransform)btn.transform, ControlX + i * 176f, 0f, 164f, 38f);
                placementButtons[i] = btn;
            }

            // Font size
            sizeRow = Rect(BodyRoot, "Size row");
            Box(sizeRow, 0f, 290f, w, 40f);
            var sizeLbl = PanelText(sizeRow, "Size label", "字号", 17.5f, new Color(1f, 1f, 1f, .92f));
            sizeLbl.fontStyle = FontStyles.Bold;
            Box(sizeLbl.rectTransform, PadX, 4f, 76f, 32f);
            for (int i = 0; i < SizeLabels.Length; i++)
            {
                int tier = i;
                var btn = PillButton(sizeRow, SizeLabels[i], () => { Haptics.Click(); controller?.SetSizeTier(tier); }, style, false, false, 16.5f);
                btn.name = "字号" + SizeLabels[i];
                Box((RectTransform)btn.transform, ControlX + i * 140f, 0f, 128f, 38f);
                sizeButtons[i] = btn;
            }

            // Plate opacity
            opacityRow = Rect(BodyRoot, "Opacity row");
            Box(opacityRow, 0f, 342f, w, 40f);
            var opLbl = PanelText(opacityRow, "Opacity label", "底衬", 17.5f, new Color(1f, 1f, 1f, .92f));
            opLbl.fontStyle = FontStyles.Bold;
            Box(opLbl.rectTransform, PadX, 4f, 76f, 32f);
            for (int i = 0; i < OpacityLabels.Length; i++)
            {
                int tier = i;
                var btn = PillButton(opacityRow, OpacityLabels[i], () => { Haptics.Click(); controller?.SetPlateOpacityTier(tier); }, style, false, false, 16.5f);
                btn.name = "底衬" + OpacityLabels[i];
                Box((RectTransform)btn.transform, ControlX + i * 140f, 0f, 128f, 38f);
                opacityButtons[i] = btn;
            }

            // Vertical height fine-tuning (-40% .. +40%, live in both Flat and Pano)
            heightRow = Rect(BodyRoot, "Height row");
            Box(heightRow, 0f, 394f, w, 40f);
            var heightLbl = PanelText(heightRow, "Height label", "上下位置", 17.5f, new Color(1f, 1f, 1f, .92f));
            heightLbl.fontStyle = FontStyles.Bold;
            Box(heightLbl.rectTransform, PadX, 4f, 82f, 32f);

            var heightMinus = PillButton(heightRow, "-", () => StepVerticalOffset(-5), style, false, false, 20f);
            heightMinus.name = "字幕下移";
            Box((RectTransform)heightMinus.transform, ControlX, 2f, 36f, 36f);

            heightSlider = BuildVerticalOffsetSlider(heightRow, "字幕上下位置滑块", ControlX + 44f, 2f, 278f, 36f, val =>
            {
                if (syncingHeightSlider || !controller) return;
                controller.SetVerticalOffsetPct(Mathf.RoundToInt(val));
            });

            var heightPlus = PillButton(heightRow, "+", () => StepVerticalOffset(5), style, false, false, 20f);
            heightPlus.name = "字幕上移";
            Box((RectTransform)heightPlus.transform, ControlX + 330f, 2f, 36f, 36f);

            heightValueLabel = PanelText(heightRow, "Height value", "默认", 15.5f, new Color(1f, 1f, 1f, .90f));
            heightValueLabel.alignment = TextAlignmentOptions.MidlineRight;
            Box(heightValueLabel.rectTransform, ControlX + 372f, 2f, 64f, 36f);

            heightResetButton = PillButton(heightRow, "重置", () =>
            {
                Haptics.Click();
                controller?.SetVerticalOffsetPct(0);
            }, style, false, false, 15.5f);
            heightResetButton.name = "字幕位置重置";
            Box((RectTransform)heightResetButton.transform, ControlX + 442f, 2f, 76f, 36f);

            // Bottom status strip
#if ABPLAYER_PICO
            sections.TakeSection(2, firstControl);
#endif
            bottomDivider = Rect(BodyRoot, "Bottom divider");
            Box(bottomDivider, PadX, 446f, w - PadX * 2f, 1.5f);
            Surface(bottomDivider, new Color(1f, 1f, 1f, .16f), false, null);

            statusHint = PanelText(BodyRoot, "Subtitle status", "", 15.5f, new Color(1f, 1f, 1f, .86f));
            Box(statusHint.rectTransform, PadX, 456f, w - PadX * 2f, 32f);

#if ABPLAYER_PICO
            modelSubPage = new OfflineAsrModelSubPage(front, style, controller != null ? controller.OfflineAsr : null, CloseModelSubPage, Close);
#endif
        }

        void StepVerticalOffset(int delta)
        {
            if (!controller) return;
            Haptics.Click();
            controller.SetVerticalOffsetPct(controller.VerticalOffsetPct + delta);
        }

        static Slider BuildVerticalOffsetSlider(RectTransform parent, string name, float x, float y, float width, float height, Action<float> onChanged)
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

            var centerTick = Rect(root, "Neutral tick");
            centerTick.anchorMin = centerTick.anchorMax = centerTick.pivot = new Vector2(.5f, .5f);
            centerTick.anchoredPosition = Vector2.zero;
            centerTick.sizeDelta = new Vector2(2f, 14f);
            Surface(centerTick, new Color(1f, 1f, 1f, .72f), false, null);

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
            slider.minValue = ScreenCurvatureRules.SubtitleVerticalOffsetMinPct;
            slider.maxValue = ScreenCurvatureRules.SubtitleVerticalOffsetMaxPct;
            slider.wholeNumbers = true;
            slider.fillRect = fill;
            slider.handleRect = handle;
            slider.targetGraphic = handleImg;
            slider.onValueChanged.AddListener(v => onChanged?.Invoke(v));
            return slider;
        }

        RectTransform BuildOffsetRow(
            string rowName,
            string labelText,
            CatalogAppearance style,
            Action onMinus,
            Action onPlus,
            Action onReset,
            out Button minusBtn,
            out TMP_Text readout,
            out Button plusBtn,
            out Button resetBtn)
        {
            var row = Rect(BodyRoot, rowName);
            Box(row, 0f, 0f, DefaultPanelSize.x, 40f);
            var lbl = PanelText(row, labelText + " label", labelText, 17.5f, new Color(1f, 1f, 1f, .92f));
            lbl.fontStyle = FontStyles.Bold;
            Box(lbl.rectTransform, PadX, 4f, 82f, 32f);

            minusBtn = PillButton(row, "-250ms", onMinus, style, false, false, 15.5f);
            minusBtn.name = labelText + "_减250ms";
            Box((RectTransform)minusBtn.transform, ControlX, 0f, 112f, 38f);

            var box = Rect(row, labelText + " readout");
            Box(box, ControlX + 120f, 0f, 152f, 38f);
            RoundedSurface(box, new Color(1f, 1f, 1f, .10f), 19f, false);
            readout = PanelText(box, "Value", "0.0s", 16.5f, Color.white, true);
            readout.fontStyle = FontStyles.Bold;
            Stretch(readout.rectTransform);

            plusBtn = PillButton(row, "+250ms", onPlus, style, false, false, 15.5f);
            plusBtn.name = labelText + "_加250ms";
            Box((RectTransform)plusBtn.transform, ControlX + 280f, 0f, 112f, 38f);

            resetBtn = PillButton(row, "重置", onReset, style, false, false, 15.5f);
            resetBtn.name = labelText + "_重置";
            Box((RectTransform)resetBtn.transform, ControlX + 400f, 0f, 118f, 38f);
            return row;
        }

        static string FormatTrackCaption(string label, string language)
        {
            string raw = !string.IsNullOrWhiteSpace(label) ? label.Trim() : (language ?? "字幕").Trim();
            if (raw.Length == 0) raw = "字幕";
            if (raw.Length > 7) raw = raw.Substring(0, 7) + "…";
            return raw;
        }

        void RebuildPrimaryTrackPillsIfNeeded(IReadOnlyList<SubtitleTrackOption> options, bool useBiliLabel)
        {
            if (!primaryTrackPillsHost || cachedStyle == null) return;
            if (primaryTracksLabel) primaryTracksLabel.text = useBiliLabel ? "B站字幕" : "主字幕";

            int count = options != null ? Math.Min(options.Count, 4) : 0;
            var sb = new StringBuilder();
            for (int i = 0; i < count; i++)
            {
                if (i > 0) sb.Append('|');
                var t = options[i];
                sb.Append(t?.Key ?? "").Append(':').Append(t?.Label ?? "");
            }
            string sig = sb.ToString();
            if (sig == lastPrimaryTracksSig && primaryTrackButtons.Count == count)
                return;

            lastPrimaryTracksSig = sig;
            Clear(primaryTrackPillsHost);
            primaryTrackButtons.Clear();
            primaryTrackButtonKeys.Clear();
            if (count == 0) return;

            const float gap = 8f;
            float pillW = (ControlWidth - gap * (count - 1)) / count;
            float fontSize = count >= 4 ? 14f : 15.5f;
            for (int i = 0; i < count; i++)
            {
                var opt = options[i];
                string trackKey = opt.Key;
                string caption = FormatTrackCaption(opt.Label, opt.Language);
                var btn = PillButton(primaryTrackPillsHost, caption, () =>
                {
                    Haptics.Click();
                    controller?.SelectPrimaryTrack(trackKey);
                }, cachedStyle, false, false, fontSize);
                btn.name = "主字幕_" + i;
                Box((RectTransform)btn.transform, i * (pillW + gap), 0f, pillW, 38f);
                primaryTrackButtons.Add(btn);
                primaryTrackButtonKeys.Add(trackKey);
            }
        }

        void RebuildSecondaryTrackPillsIfNeeded(IReadOnlyList<SubtitleTrackOption> options, string primaryKey)
        {
            if (!secondaryTrackPillsHost || cachedStyle == null) return;

            var candidates = new List<SubtitleTrackOption>(3);
            if (options != null)
            {
                for (int i = 0; i < options.Count && candidates.Count < 3; i++)
                {
                    var opt = options[i];
                    if (opt == null || string.IsNullOrEmpty(opt.Key)) continue;
                    if (!DualSubtitleRules.CanSelectAsSecondary(primaryKey, opt.Key)) continue;
                    candidates.Add(opt);
                }
            }

            var sb = new StringBuilder();
            sb.Append("off");
            for (int i = 0; i < candidates.Count; i++)
            {
                sb.Append('|').Append(candidates[i].Key).Append(':').Append(candidates[i].Label);
            }
            string sig = sb.ToString();
            if (sig == lastSecondaryTracksSig && secondaryTrackButtons.Count == candidates.Count + 1)
                return;

            lastSecondaryTracksSig = sig;
            Clear(secondaryTrackPillsHost);
            secondaryTrackButtons.Clear();
            secondaryTrackButtonKeys.Clear();

            if (candidates.Count == 0)
            {
                var offBtn = PillButton(secondaryTrackPillsHost, "关", () =>
                {
                    Haptics.Click();
                    controller?.ClearSecondaryTrack();
                }, cachedStyle, true, false, 15.5f);
                offBtn.name = "副字幕_关";
                Box((RectTransform)offBtn.transform, 0f, 0f, 96f, 38f);
                secondaryTrackButtons.Add(offBtn);
                secondaryTrackButtonKeys.Add("");

                var emptyHint = PanelText(secondaryTrackPillsHost, "No secondary hint", "当前片源暂无其他可选文本轨", 14.5f, new Color(1f, 1f, 1f, .52f));
                Box(emptyHint.rectTransform, 110f, 5f, ControlWidth - 110f, 28f);
                return;
            }

            int totalPills = 1 + candidates.Count;
            const float gap = 8f;
            float offW = 84f;
            float remainW = ControlWidth - offW - gap * candidates.Count;
            float candW = remainW / candidates.Count;
            float fontSize = totalPills >= 4 ? 14f : 15.5f;

            var off = PillButton(secondaryTrackPillsHost, "关", () =>
            {
                Haptics.Click();
                controller?.ClearSecondaryTrack();
            }, cachedStyle, false, false, fontSize);
            off.name = "副字幕_关";
            Box((RectTransform)off.transform, 0f, 0f, offW, 38f);
            secondaryTrackButtons.Add(off);
            secondaryTrackButtonKeys.Add("");

            for (int i = 0; i < candidates.Count; i++)
            {
                var opt = candidates[i];
                string trackKey = opt.Key;
                string caption = FormatTrackCaption(opt.Label, opt.Language);
                var btn = PillButton(secondaryTrackPillsHost, caption, () =>
                {
                    Haptics.Click();
                    controller?.SelectSecondaryTrack(trackKey);
                }, cachedStyle, false, false, fontSize);
                btn.name = "副字幕_" + i;
                Box((RectTransform)btn.transform, offW + gap + i * (candW + gap), 0f, candW, 38f);
                secondaryTrackButtons.Add(btn);
                secondaryTrackButtonKeys.Add(trackKey);
            }
        }

        void UpdateDynamicRowLayout(bool showPrimaryTracks, bool showSecondaryOffset)
        {
            float w = DefaultPanelSize.x;
            float y = 134f;
#if ABPLAYER_PICO
            y = 142 + RowStep;
            Box(offlineAsrRow, 0, 198, w, 40);
#endif

            if (primaryTracksRow)
            {
                primaryTracksRow.gameObject.SetActive(showPrimaryTracks);
                if (showPrimaryTracks)
                {
                    Box(primaryTracksRow, 0f, y, w, 40f);
                    y += RowStep;
                }
            }

            if (secondaryTracksRow)
            {
                secondaryTracksRow.gameObject.SetActive(true);
                Box(secondaryTracksRow, 0f, y, w, 40f);
                y += RowStep;
            }

            if (primaryOffsetRow)
            {
                Box(primaryOffsetRow, 0f, y, w, 40f);
                y += RowStep;
            }

            if (secondaryOffsetRow)
            {
                secondaryOffsetRow.gameObject.SetActive(showSecondaryOffset);
                if (showSecondaryOffset)
                {
                    Box(secondaryOffsetRow, 0f, y, w, 40f);
                    y += RowStep;
                }
            }

#if ABPLAYER_PICO
            float trackEnd = y;
            y = 142;
#endif
            if (placementRow) { Box(placementRow, 0f, y, w, 40f); y += RowStep; }
            if (sizeRow) { Box(sizeRow, 0f, y, w, 40f); y += RowStep; }
            if (opacityRow) { Box(opacityRow, 0f, y, w, 40f); y += RowStep; }
            if (heightRow) { Box(heightRow, 0f, y, w, 40f); y += RowStep; }

#if ABPLAYER_PICO
            y = sections.Index == 0 ? trackEnd : sections.Index == 1 ? 318 : y;
            y = Mathf.Max(y, 300);
#endif
            if (bottomDivider) Box(bottomDivider, PadX, y, w - PadX * 2f, 1.5f);
            if (statusHint) Box(statusHint.rectTransform, PadX, y + 10f, w - PadX * 2f, 32f);

            float targetH = Mathf.Min(y + 56f, MaxPanelHeight);
#if !ABPLAYER_PICO
            targetH = Mathf.Max(targetH, DefaultPanelSize.y);
#endif
            if (!Mathf.Approximately(currentPanelSize.y, targetH))
            {
                currentPanelSize = new Vector2(w, targetH);
                host?.SetSize(currentPanelSize);
                if (IsOpen) host?.PlaceAtAnchor(player);
            }
        }

        public void Open(Transform customAnchor = null, bool placeAbove = false)
        {
            if (host == null) return;
#if ABPLAYER_PICO
            showingModelSubPage = false;
            if (mainPageRoot) mainPageRoot.gameObject.SetActive(true);
            modelSubPage?.SetVisible(false);
#endif
            RefreshVisuals();
            host.Open(this, player, customAnchor, placeAbove);
        }

#if ABPLAYER_PICO
        public void OpenModelSubPage()
        {
            if (modelSubPage == null) return;
            showingModelSubPage = true;
            if (mainPageRoot) mainPageRoot.gameObject.SetActive(false);
            modelSubPage.SetVisible(true);
            RefreshVisuals();
        }

        public void CloseModelSubPage()
        {
            showingModelSubPage = false;
            modelSubPage?.SetVisible(false);
            if (mainPageRoot) mainPageRoot.gameObject.SetActive(true);
            RefreshVisuals();
        }
#endif

        public void Close() => host?.Close(this);

        void LateUpdate()
        {
            if (IsOpen) host.PlaceAtAnchor(player);
        }

        internal void RefreshVisuals()
        {
            if (controller == null) return;
#if ABPLAYER_PICO
            if (showingModelSubPage && modelSubPage != null)
            {
                modelSubPage.Refresh();
                float subH = Mathf.Clamp(modelSubPage.PreferredHeight, DefaultPanelSize.y, MaxPanelHeight);
                if (!Mathf.Approximately(currentPanelSize.y, subH))
                {
                    currentPanelSize = new Vector2(DefaultPanelSize.x, subH);
                    host?.SetSize(currentPanelSize);
                    if (IsOpen) host?.PlaceAtAnchor(player);
                }
                return;
            }

            var asr = controller.OfflineAsr;
            if (asr != null)
            {
                SetPillSelected(offlineAsrToggleButton, asr.IsEnabled);
                if (offlineAsrToggleLabel)
                    offlineAsrToggleLabel.text = asr.IsEnabled ? (asr.IsServedFromCache ? "离线缓存已开" : "离线转写中") : "离线转写";
                var trMode = asr.Translator.Config.Mode;
                SetPillSelected(offlineAsrTranslateButton, trMode != OfflineAsrTranslationMode.Off);
                if (offlineAsrTranslateLabel)
                {
                    offlineAsrTranslateLabel.text = trMode switch
                    {
                        OfflineAsrTranslationMode.FreeWeb => "在线翻译: 免费",
                        OfflineAsrTranslationMode.CustomApi => "在线翻译: 自定义",
                        _ => "在线翻译: 关"
                    };
                }
            }
#endif
            SetPillSelected(toggleButton, controller.Enabled);
            if (toggleLabel) toggleLabel.text = controller.Enabled ? "字幕已开" : "字幕已关";

            bool busyTranscribe = controller.IsTranscribing;
            SetPillSelected(transcribeButton, busyTranscribe);
            if (transcribeLabel) transcribeLabel.text = busyTranscribe ? "取消转写" : "AI 语音转写";

            bool needLocalSubPerm = NeedsLocalSubtitleStoragePermission();
            if (resolveLabel) resolveLabel.text = needLocalSubPerm ? "授权读字幕" : "刷新字幕";
            if (resolveButton) resolveButton.interactable = needLocalSubPerm || (!controller.IsResolving && controller.CanResolveSubtitles);
            if (transcribeButton) transcribeButton.interactable = controller.CanUseRemoteSubtitles || controller.IsTranscribing;
            string translationHint = controller.TranslationUnavailableReason;
            if (translateButton) translateButton.interactable = translationHint.Length == 0 && !controller.IsTranslating;

            var allOptions = controller.AvailableTrackOptions;
            bool hasBiliTracks = controller.AvailableBilibiliTracks != null && controller.AvailableBilibiliTracks.Count > 0;
            bool showPrimaryTracks = hasBiliTracks || (allOptions != null && allOptions.Count > 1);
            if (showPrimaryTracks)
                RebuildPrimaryTrackPillsIfNeeded(allOptions, useBiliLabel: hasBiliTracks);

            string activePrimaryKey = controller.PrimaryTrackKey;
            for (int i = 0; i < primaryTrackButtons.Count; i++)
            {
                if (primaryTrackButtons[i])
                {
                    bool selected = !string.IsNullOrEmpty(activePrimaryKey) &&
                        string.Equals(primaryTrackButtonKeys[i], activePrimaryKey, StringComparison.OrdinalIgnoreCase);
                    SetPillSelected(primaryTrackButtons[i], selected);
                }
            }

            RebuildSecondaryTrackPillsIfNeeded(allOptions, activePrimaryKey);
            string activeSecondaryKey = controller.SecondaryTrackKey;
            for (int i = 0; i < secondaryTrackButtons.Count; i++)
            {
                if (!secondaryTrackButtons[i]) continue;
                string btnKey = secondaryTrackButtonKeys[i];
                bool selected = btnKey.Length == 0
                    ? string.IsNullOrEmpty(activeSecondaryKey)
                    : string.Equals(btnKey, activeSecondaryKey, StringComparison.OrdinalIgnoreCase);
                SetPillSelected(secondaryTrackButtons[i], selected);
            }

            int pOff = controller.PrimaryOffsetMs;
            if (primaryOffsetReadout) primaryOffsetReadout.text = DualSubtitleRules.FormatOffsetLabel(pOff);
            if (primaryOffsetMinusBtn) primaryOffsetMinusBtn.interactable = pOff > DualSubtitleRules.MinOffsetMs;
            if (primaryOffsetPlusBtn) primaryOffsetPlusBtn.interactable = pOff < DualSubtitleRules.MaxOffsetMs;
            if (primaryOffsetResetBtn) primaryOffsetResetBtn.interactable = pOff != 0;

            bool showSecondaryOffset = controller.HasSecondaryTrack || !string.IsNullOrEmpty(activeSecondaryKey);
            int sOff = controller.SecondaryOffsetMs;
            if (secondaryOffsetReadout) secondaryOffsetReadout.text = DualSubtitleRules.FormatOffsetLabel(sOff);
            if (secondaryOffsetMinusBtn) secondaryOffsetMinusBtn.interactable = sOff > DualSubtitleRules.MinOffsetMs;
            if (secondaryOffsetPlusBtn) secondaryOffsetPlusBtn.interactable = sOff < DualSubtitleRules.MaxOffsetMs;
            if (secondaryOffsetResetBtn) secondaryOffsetResetBtn.interactable = sOff != 0;

            UpdateDynamicRowLayout(showPrimaryTracks, showSecondaryOffset);

            bool inPano = player && player.IsPanoMode.Value;
            for (int i = 0; i < placementButtons.Length; i++)
            {
                if (placementButtons[i])
                {
                    placementButtons[i].interactable = !inPano;
                    SetPillSelected(placementButtons[i], !inPano && (int)controller.PlacementMode == i);
                }
            }
            for (int i = 0; i < sizeButtons.Length; i++)
                SetPillSelected(sizeButtons[i], controller.SizeTier == i);
            for (int i = 0; i < opacityButtons.Length; i++)
                SetPillSelected(opacityButtons[i], controller.PlateOpacityTier == i);

            int offsetPct = controller.VerticalOffsetPct;
            if (heightSlider)
            {
                syncingHeightSlider = true;
                heightSlider.SetValueWithoutNotify(offsetPct);
                syncingHeightSlider = false;
            }
            if (heightValueLabel)
                heightValueLabel.text = offsetPct == 0 ? "默认" : (offsetPct > 0 ? $"+{offsetPct}%" : $"{offsetPct}%");
            if (heightResetButton)
                heightResetButton.interactable = offsetPct != 0;

            if (statusHint)
            {
                string msg = controller.StatusMessage;
#if ABPLAYER_PICO
                if (controller.IsOfflineAsrActive && controller.OfflineAsr != null)
                {
                    if (!string.IsNullOrEmpty(controller.OfflineAsr.StatusMessage))
                        msg = controller.OfflineAsr.StatusMessage;
                    string trDegrade = controller.OfflineAsr.Translator.Config.Mode != OfflineAsrTranslationMode.Off
                        ? controller.OfflineAsr.Translator.LastDegradeNotice
                        : "";
                    if (!string.IsNullOrEmpty(trDegrade) &&
                        (string.IsNullOrEmpty(msg) || msg.IndexOf(trDegrade, StringComparison.Ordinal) < 0))
                    {
                        msg = string.IsNullOrEmpty(msg) ? trDegrade : msg + " · " + trDegrade;
                    }
                }
#endif
                if (controller.IsResolvingSecondary)
                    msg = "正在加载副字幕…";
                else if (controller.HasSecondaryTrack)
                    msg = string.IsNullOrEmpty(msg) ? "双字幕已开启" : msg + " · 双字幕已开启";
                else if (pOff != 0 && !controller.HasPrimaryTextTrack && controller.HasNativeTrack)
                    msg = "内嵌流字幕不支持偏移（仅文本字幕生效）";
                else if (needLocalSubPerm)
                    msg = "未授予全部文件访问权限，本地 .srt/.ass 外挂字幕不可见（点「授权读字幕」开启）";
                else if (translationHint.Length != 0)
                    msg = string.IsNullOrEmpty(msg) ? translationHint : translationHint + " · " + msg;
                statusHint.text = inPano
                    ? (string.IsNullOrEmpty(msg)
                        ? "全景模式：字幕自动随视线水平与仰角避让控制条"
                        : msg + " · 全景自动避让控制条")
                    : msg;
            }
        }

        bool NeedsLocalSubtitleStoragePermission()
        {
            if (controller == null || controller.HasTrack) return false;
            var desc = PlayerApp.GetVideoPlayerManager()?.ActiveSourceDescriptor;
            if (desc == null) return false;
            string url = desc.PrimaryVideoUrl ?? "";
            bool isLocalDeviceFile = string.Equals(desc.Source, "device", StringComparison.OrdinalIgnoreCase)
                || url.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
                || url.StartsWith("/storage/", StringComparison.OrdinalIgnoreCase);
            return isLocalDeviceFile && DeviceFolderScanner.GetPermissionState() < 3;
        }

        void OnDestroy()
        {
            if (controller) controller.Changed -= RefreshVisuals;
            if (player) player.FormatChanged -= RefreshVisuals;
            host?.Dispose();
        }
    }
}
