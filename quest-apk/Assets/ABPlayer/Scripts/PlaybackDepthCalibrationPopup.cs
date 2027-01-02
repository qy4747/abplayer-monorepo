using System;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;

namespace ABPlayer
{
    /// <summary>
    /// Frosted-glass On-Device 2D->3D visual calibration popover exposing the 9 real-time depth parameters
    /// (3D toggle, Comfort/Standard/Strong presets, Depth Strength, Convergence, Depth Contrast,
    /// Adaptive Contrast, Depth Filter, Smoothing, Edge Blend, plus Reset &amp; Calibration Demo return).
    /// Runs on ABPlayer's Quest-safe Underlay -5 overlay architecture above the live big screen.
    /// </summary>
    public sealed class PlaybackDepthCalibrationPopup : MonoBehaviour
    {
        static readonly Vector2 PanelSize = new(900f, 434f);
        const float PadX = 28f;
        const float LeftLabelX = PadX;
        const float LeftControlX = 128f;
        const float RightLabelX = 486f;
        const float RightControlX = 606f;

        static readonly OnDeviceDepthPreset[] Presets =
        {
            OnDeviceDepthPreset.Comfort,
            OnDeviceDepthPreset.Standard,
            OnDeviceDepthPreset.Strong
        };

        CatalogAppearance cachedStyle;
        MyVulkanSurfacePlugin player;
        VideoPlayerManager manager;
        TopBarPanelView topBar;
        FloatingOverlayHost host;
        RectTransform front;
        Action<string> feedbackSink;

        Button toggle3DButton;
        TMP_Text toggle3DStatus;
        readonly Button[] presetButtons = new Button[3];
#if ABPLAYER_PICO
        Button picoExtremeButton;
#endif
        Slider strengthSlider, convergenceSlider, contrastSlider, adaptiveSlider;
        TMP_Text strengthValue, convergenceValue, contrastValue, adaptiveValue;
        Button filterToggleButton, smoothToggleButton, edgeBlendToggleButton;
        CanvasGroup contrastRowGroup, adaptiveRowGroup, filterRowGroup, smoothRowGroup, edgeBlendRowGroup;
        Button resetButton, finishDemoButton;
        TMP_Text rightHint, footerHint;

        OnDeviceDepthController subscribedDepth;
        bool syncing;

        public bool IsOpen => host != null && host.IsOpen;
        public bool IsHovered => host != null && host.IsHovered;
        public RectTransform Front => front;
        public BoxCollider HitCollider => host?.HitCollider;

        internal void Initialize(CatalogAppearance style, Transform sharedUiParent, MyVulkanSurfacePlugin videoPlayer,
            VideoPlayerManager playerManager, TopBarPanelView owner, Action<string> onFeedback = null)
        {
            cachedStyle = style ? style : CatalogAppearance.Active;
            player = videoPlayer;
            manager = playerManager ? playerManager : PlayerApp.GetVideoPlayerManager();
            topBar = owner;
            feedbackSink = onFeedback;

            host = new FloatingOverlayHost(
                "Depth calibration popup root", "Depth calibration popup",
                PanelSize, PanelSize,
                sortingOrderOffset: 22,
                captureLayer: OverlayCaptureLayers.PlaybackPopover,
                style: cachedStyle,
                sharedUiParent: sharedUiParent,
                owner: topBar);
            front = host.Front;

            BuildBody(cachedStyle);
            if (player)
            {
                player.OnDevice3DStateChanged += RefreshVisuals;
                player.FormatChanged += RefreshVisuals;
            }
            EnsureDepthSubscription();
            RefreshVisuals();
        }

        OnDeviceDepthController ResolveDepthController()
        {
            if (!player) player = MyVulkanSurfacePlugin.Instance;
            if (!player) return null;
            var ctrl = player.OnDeviceDepth ?? player.GetComponent<OnDeviceDepthController>();
            if (!ctrl) ctrl = player.gameObject.AddComponent<OnDeviceDepthController>();
            return ctrl;
        }

        void EnsureDepthSubscription()
        {
            var ctrl = ResolveDepthController();
            if (ReferenceEquals(subscribedDepth, ctrl)) return;
            if (subscribedDepth) subscribedDepth.StateChanged -= RefreshVisuals;
            subscribedDepth = ctrl;
            if (subscribedDepth) subscribedDepth.StateChanged += RefreshVisuals;
        }

        void BuildBody(CatalogAppearance style)
        {
            float w = PanelSize.x;

            // Header row
            var heading = PanelText(front, "Depth calibration heading", "端侧 3D 视觉调校", 22f, style.ink);
            heading.font = style.cardTemplate.Title.font;
            heading.fontStyle = FontStyles.Bold;
            Box(heading.rectTransform, PadX, 18f, 360f, 34f);

            resetButton = PillButton(front, "恢复默认", ResetAll, style, false, false, 16.5f);
            resetButton.name = "恢复默认3D";
            Box((RectTransform)resetButton.transform, w - PadX - 96f - 10f - 110f, 17f, 110f, 36f);

            var closeBtn = PillButton(front, "× 关闭", () => { Haptics.Click(); Close(); }, style, false, false, 16.5f);
            closeBtn.name = "关闭3D调校";
            Box((RectTransform)closeBtn.transform, w - PadX - 96f, 17f, 96f, 36f);

            var topDivider = Rect(front, "Top divider");
            Box(topDivider, PadX, 62f, w - PadX * 2f, 1.5f);
            Surface(topDivider, new Color(1f, 1f, 1f, .24f), false, null);

            // Vertical divider between Core (left) and Advanced (right)
            var midDivider = Rect(front, "Column divider");
            Box(midDivider, 468f, 76f, 1.5f, 294f);
            Surface(midDivider, new Color(1f, 1f, 1f, .16f), false, null);

            // ---- Left Column: Core 3D tuning ----
            RowLabel(front, "3D", LeftLabelX, 82f, 94f);
            toggle3DButton = PillButton(front, "开", ToggleOnDevice3D, style, false, false, 16.5f);
            toggle3DButton.name = "DepthToggle3D";
            Box((RectTransform)toggle3DButton.transform, LeftControlX, 78f, 120f, 38f);

            toggle3DStatus = PanelText(front, "DepthToggleStatus", "当前：标准", 15f, style.muted);
            Box(toggle3DStatus.rectTransform, LeftControlX + 132f, 84f, 192f, 28f);

            RowLabel(front, "深度", LeftLabelX, 132f, 94f);
            for (int i = 0; i < Presets.Length; i++)
            {
                var preset = Presets[i];
                string label = OnDeviceDepthController.PresetLabel(preset);
                var btn = PillButton(front, label, () => ApplyPreset(preset), style, false, false, 16f);
                btn.name = "DepthPreset_" + preset;
                Box((RectTransform)btn.transform, LeftControlX + i * 108f, 128f, 100f, 38f);
                presetButtons[i] = btn;
            }

#if ABPLAYER_PICO
            picoExtremeButton = PillButton(front, "极限", () =>
            {
                var depth = ResolveDepthController();
                if (!depth || !depth.CanSelectPicoExtreme) return;
                Haptics.Click();
                depth.SetPicoExtreme(!depth.PicoExtreme);
            }, style, false, false, 16f);
            picoExtremeButton.name = "DepthPreset_Extreme";
            Box((RectTransform)picoExtremeButton.transform, LeftControlX + 246f, 128f, 74f, 38f);
            picoExtremeButton.gameObject.SetActive(false);
#endif
            // Depth Strength slider: 6..30 (0.60%..3.00%, default 18 = 1.80%)
            BuildSliderRow(
                "深度强度", "DepthStrength",
                LeftLabelX, LeftControlX, 180f, 94f, 182f, 64f,
                minVal: 6, maxVal: 30, neutralVal: 18, step: 1, style,
                out strengthSlider, out strengthValue,
                val =>
                {
                    if (syncing) return;
                    ResolveDepthController()?.SetStereoStrength(val * 0.001f, persist: true);
                },
                delta =>
                {
                    var ctrl = ResolveDepthController();
                    if (!ctrl) return;
                    Haptics.Tick();
                    ctrl.SetStereoStrength(ctrl.StereoStrength + delta * 0.001f, persist: true);
                });

            // Convergence slider: 15..85 (15%..85%, default 50%)
            BuildSliderRow(
                "会聚", "DepthConvergence",
                LeftLabelX, LeftControlX, 230f, 94f, 182f, 64f,
                minVal: 15, maxVal: 85, neutralVal: 50, step: 2, style,
                out convergenceSlider, out convergenceValue,
                val =>
                {
                    if (syncing) return;
                    ResolveDepthController()?.SetConvergence(val * 0.01f, persist: true);
                },
                delta =>
                {
                    var ctrl = ResolveDepthController();
                    if (!ctrl) return;
                    Haptics.Tick();
                    ctrl.SetConvergence(ctrl.Convergence + delta * 0.01f, persist: true);
                });

            // Depth Contrast slider: 50..160 (0.50x..1.60x, default 100 = 1.00x)
            contrastRowGroup = BuildSliderRow(
                "深度对比度", "DepthContrast",
                LeftLabelX, LeftControlX, 280f, 94f, 182f, 64f,
                minVal: 50, maxVal: 160, neutralVal: 100, step: 5, style,
                out contrastSlider, out contrastValue,
                val =>
                {
                    if (syncing) return;
                    ResolveDepthController()?.SetDepthContrast(val * 0.01f, persist: true);
                },
                delta =>
                {
                    var ctrl = ResolveDepthController();
                    if (!ctrl) return;
                    Haptics.Tick();
                    ctrl.SetDepthContrast(ctrl.DepthContrast + delta * 0.01f, persist: true);
                });

            var leftHint = PanelText(front, "Convergence hint",
                "默认强度为「标准」 · 会聚向左画面向你凸出，向右退到屏幕后方", 13.5f, style.muted);
            leftHint.textWrappingMode = TextWrappingModes.Normal;
            leftHint.alignment = TextAlignmentOptions.TopLeft;
            Box(leftHint.rectTransform, LeftLabelX, 328f, 424f, 40f);

            // ---- Right Column: Adaptive Contrast & Post Filters ----
            adaptiveRowGroup = BuildSliderRow(
                "自适应对比度", "DepthAdaptive",
                RightLabelX, RightControlX, 78f, 118f, 134f, 54f,
                minVal: 0, maxVal: 100, neutralVal: 50, step: 5, style,
                out adaptiveSlider, out adaptiveValue,
                val =>
                {
                    if (syncing) return;
                    ResolveDepthController()?.SetAdaptiveContrast(val * 0.01f, persist: true);
                },
                delta =>
                {
                    var ctrl = ResolveDepthController();
                    if (!ctrl) return;
                    Haptics.Tick();
                    ctrl.SetAdaptiveContrast(ctrl.AdaptiveContrast + delta * 0.01f, persist: true);
                });

            filterToggleButton = BuildToggleRow(
                "深度滤镜", "时域防抖", "DepthFilterToggle",
                132f, style, out filterRowGroup, () =>
                {
                    var ctrl = ResolveDepthController();
                    if (!ctrl) return;
                    Haptics.Click();
                    ctrl.SetDepthFilterEnabled(!ctrl.DepthFilterEnabled, persist: true);
                });

            smoothToggleButton = BuildToggleRow(
                "平滑", "柔化边缘", "DepthSmoothToggle",
                184f, style, out smoothRowGroup, () =>
                {
                    var ctrl = ResolveDepthController();
                    if (!ctrl) return;
                    Haptics.Click();
                    ctrl.SetSmoothingEnabled(!ctrl.SmoothingEnabled, persist: true);
                });

            edgeBlendToggleButton = BuildToggleRow(
                "边缘融合", "画框防双影", "DepthEdgeBlendToggle",
                236f, style, out edgeBlendRowGroup, () =>
                {
                    var ctrl = ResolveDepthController();
                    if (!ctrl) return;
                    Haptics.Click();
                    ctrl.SetEdgeBlendEnabled(!ctrl.EdgeBlendEnabled, persist: true);
                });

            rightHint = PanelText(front, "Advanced filter hint",
                "右侧滤镜与融合项默认开启，可保持静止字幕稳定与轮廓顺滑；关闭后边缘更锐利，但可能出现轻微抖动或折痕。",
                13.5f, style.muted);
            rightHint.textWrappingMode = TextWrappingModes.Normal;
            rightHint.alignment = TextAlignmentOptions.TopLeft;
            Box(rightHint.rectTransform, RightLabelX, 290f, 386f, 76f);

            // Footer
            var bottomDivider = Rect(front, "Bottom divider");
            Box(bottomDivider, PadX, 378f, w - PadX * 2f, 1.5f);
            Surface(bottomDivider, new Color(1f, 1f, 1f, .18f), false, null);

            footerHint = PanelText(front, "Footer hint", "", 14f, style.muted);
            footerHint.alignment = TextAlignmentOptions.MidlineLeft;
            Box(footerHint.rectTransform, PadX, 390f, 640f, 30f);

            finishDemoButton = PillButton(front, "完成并返回设置", () =>
            {
                Haptics.Click();
                Close();
                manager?.ExitDepthCalibrationDemo();
            }, style, true, false, 15.5f);
            finishDemoButton.name = "FinishDepthCalibrationDemo";
            Box((RectTransform)finishDemoButton.transform, w - PadX - 176f, 388f, 176f, 34f);
            finishDemoButton.gameObject.SetActive(false);
        }

        CanvasGroup BuildSliderRow(
            string label, string idPrefix,
            float labelX, float controlX, float y, float labelWidth, float sliderWidth, float readoutWidth,
            int minVal, int maxVal, int neutralVal, int step, CatalogAppearance style,
            out Slider slider, out TMP_Text readout,
            Action<float> onValueChanged, Action<int> onStep)
        {
            const float btnW = 30f;
            const float gap = 5f;
            float relControlX = controlX - labelX;
            float rowWidth = relControlX + btnW * 2f + gap * 2f + sliderWidth + 4f + readoutWidth;
            var row = Rect(front, idPrefix + "Row");
            Box(row, labelX, y, rowWidth, 36f);
            var group = row.gameObject.AddComponent<CanvasGroup>();

            RowLabel(row, label, 0f, 2f, labelWidth);

            var minus = PillButton(row, "-", () => onStep?.Invoke(-step), style, false, false, 20f);
            minus.name = idPrefix + "-";
            var minusTxt = minus.GetComponentInChildren<TMP_Text>(true);
            if (minusTxt) minusTxt.fontStyle = FontStyles.Bold;
            Box((RectTransform)minus.transform, relControlX, 1f, btnW, 34f);

            slider = BuildSlider(row, idPrefix + "Slider",
                relControlX + btnW + gap, 1f, sliderWidth, 34f,
                minVal, maxVal, neutralVal, onValueChanged);

            var plus = PillButton(row, "+", () => onStep?.Invoke(step), style, false, false, 20f);
            plus.name = idPrefix + "+";
            var plusTxt = plus.GetComponentInChildren<TMP_Text>(true);
            if (plusTxt) plusTxt.fontStyle = FontStyles.Bold;
            Box((RectTransform)plus.transform, relControlX + btnW + gap + sliderWidth + gap, 1f, btnW, 34f);

            readout = PanelText(row, idPrefix + "Value", "", 15.5f, new Color(1f, 1f, 1f, .94f));
            readout.alignment = TextAlignmentOptions.MidlineRight;
            Box(readout.rectTransform, relControlX + btnW * 2f + gap * 2f + sliderWidth + 4f, 1f, readoutWidth, 34f);
            return group;
        }

        Button BuildToggleRow(string label, string subCaption, string buttonName, float y, CatalogAppearance style,
            out CanvasGroup rowGroup, Action onClick)
        {
            float rowWidth = PanelSize.x - PadX - RightLabelX;
            var row = Rect(front, buttonName + "Row");
            Box(row, RightLabelX, y, rowWidth, 38f);
            rowGroup = row.gameObject.AddComponent<CanvasGroup>();

            RowLabel(row, label, 0f, 4f, 108f);
            var sub = PanelText(row, buttonName + "Sub", subCaption, 14f, style.muted);
            Box(sub.rectTransform, 110f, 6f, 136f, 26f);

            var btn = PillButton(row, "开", onClick, style, true, false, 16f);
            btn.name = buttonName;
            Box((RectTransform)btn.transform, rowWidth - 106f, 0f, 106f, 38f);
            return btn;
        }

        static void SetRowEnabled(CanvasGroup group, bool enabled)
        {
            if (!group) return;
            group.alpha = enabled ? 1f : 0.36f;
            group.interactable = enabled;
            group.blocksRaycasts = enabled;
            var selectables = group.GetComponentsInChildren<Selectable>(true);
            for (int i = 0; i < selectables.Length; i++)
                selectables[i].interactable = enabled;
        }

        static void RowLabel(RectTransform parent, string text, float x, float y, float width)
        {
            var lbl = PanelText(parent, text + " label", text, 17f, new Color(1f, 1f, 1f, .94f));
            lbl.fontStyle = FontStyles.Bold;
            Box(lbl.rectTransform, x, y, width, 32f);
        }

        static Slider BuildSlider(RectTransform parent, string name, float x, float y, float width, float height,
            int minValue, int maxValue, int neutralValue, Action<float> onChanged)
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

            if (maxValue > minValue && neutralValue > minValue && neutralValue < maxValue)
            {
                float t = (float)(neutralValue - minValue) / (maxValue - minValue);
                var tick = Rect(fillArea, "Neutral tick");
                tick.anchorMin = tick.anchorMax = tick.pivot = new Vector2(t, .5f);
                tick.anchoredPosition = Vector2.zero;
                tick.sizeDelta = new Vector2(2f, 14f);
                Surface(tick, new Color(1f, 1f, 1f, .68f), false, null);
            }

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
            slider.minValue = minValue;
            slider.maxValue = maxValue;
            slider.wholeNumbers = true;
            slider.fillRect = fill;
            slider.handleRect = handle;
            slider.targetGraphic = handleImg;
            slider.onValueChanged.AddListener(v => onChanged?.Invoke(v));
            return slider;
        }

        void ToggleOnDevice3D()
        {
            if (!manager) return;
            Haptics.Click();
            bool turningOn = !manager.IsOnDevice3DActive;
            if (manager.SetOnDevice3DEnabled(turningOn))
                feedbackSink?.Invoke(turningOn ? "正在开启端侧实时 3D…" : "已切回 2D 对比");
            RefreshVisuals();
        }

        void ApplyPreset(OnDeviceDepthPreset preset)
        {
            var ctrl = ResolveDepthController();
            if (!ctrl) return;
            Haptics.Click();
            ctrl.ApplyPreset(preset, persist: true);
            feedbackSink?.Invoke($"端侧 3D 预设：{OnDeviceDepthController.PresetLabel(preset)}");
            RefreshVisuals();
        }

        void ResetAll()
        {
            var ctrl = ResolveDepthController();
            if (!ctrl) return;
            Haptics.Click();
            ctrl.ResetAllSettings(persist: true);
            feedbackSink?.Invoke("已恢复全部端侧 3D 默认参数");
            RefreshVisuals();
        }

        public void Open(Transform customAnchor = null, bool placeAbove = false)
        {
            if (host == null) return;
            EnsureDepthSubscription();
            RefreshVisuals();
            host.Open(this, player, customAnchor, placeAbove);
        }

        public void Close() => host?.Close(this);

        public void Toggle(Transform customAnchor = null, bool placeAbove = false)
        {
            if (IsOpen) Close();
            else Open(customAnchor, placeAbove);
        }

        void LateUpdate()
        {
            if (IsOpen) host.PlaceAtAnchor(player);
        }

        static void SetToggleButtonState(Button btn, bool on)
        {
            if (!btn) return;
            SetPillSelected(btn, on);
            var txt = btn.GetComponentInChildren<TMP_Text>(true);
            if (txt) txt.text = on ? "开" : "关";
        }

#if ABPLAYER_PICO
        void LayoutPicoDepthPresets(bool showExtreme)
        {
            if (!picoExtremeButton || picoExtremeButton.gameObject.activeSelf == showExtreme) return;
            picoExtremeButton.gameObject.SetActive(showExtreme);
            float stride = showExtreme ? 82f : 108f;
            for (int i = 0; i < presetButtons.Length; i++)
                Box((RectTransform)presetButtons[i].transform, LeftControlX + i * stride, 128f, stride - 8f, 38f);
        }
#endif

        public void RefreshVisuals()
        {
            EnsureDepthSubscription();
            var ctrl = subscribedDepth;
            if (!ctrl) return;

            syncing = true;
            try
            {
                bool onDeviceActive = manager && manager.IsOnDevice3DActive;
                bool nativeMono = player && player.UsesPicoMono2StereoMode;
                if (toggle3DButton)
                {
                    SetToggleButtonState(toggle3DButton, onDeviceActive);
                    toggle3DButton.interactable = onDeviceActive || (manager && manager.CanUseOnDevice3DForCurrentFeed);
                }
                if (toggle3DStatus)
                {
                    toggle3DStatus.text = onDeviceActive
                        ? (nativeMono ? $"原生 NPU · {ctrl.ActivePresetSummaryLabel()}" : $"当前：{ctrl.ActivePresetSummaryLabel()}")
                        : "当前：2D 对比中";
                }

                for (int i = 0; i < Presets.Length; i++)
                {
                    if (presetButtons[i]) SetPillSelected(presetButtons[i], ctrl.MatchesPreset(Presets[i]));
                }

#if ABPLAYER_PICO
                bool showExtreme = onDeviceActive && ctrl.CanSelectPicoExtreme;
                LayoutPicoDepthPresets(showExtreme);
                if (showExtreme) SetPillSelected(picoExtremeButton, ctrl.PicoExtreme);
#endif
                int strVal = Mathf.RoundToInt(ctrl.StereoStrength * 1000f);
                if (strengthSlider) strengthSlider.SetValueWithoutNotify(strVal);
                if (strengthValue) strengthValue.text = ctrl.StereoStrengthLabel;

                int convVal = Mathf.RoundToInt(ctrl.Convergence * 100f);
                if (convergenceSlider) convergenceSlider.SetValueWithoutNotify(convVal);
                if (convergenceValue) convergenceValue.text = $"{convVal}%";

                int contVal = Mathf.RoundToInt(ctrl.DepthContrast * 100f);
                if (contrastSlider) contrastSlider.SetValueWithoutNotify(contVal);
                if (contrastValue) contrastValue.text = $"{ctrl.DepthContrast:0.00}x";

                int adapVal = Mathf.RoundToInt(ctrl.AdaptiveContrast * 100f);
                if (adaptiveSlider) adaptiveSlider.SetValueWithoutNotify(adapVal);
                if (adaptiveValue) adaptiveValue.text = $"{adapVal}%";

                SetToggleButtonState(filterToggleButton, ctrl.DepthFilterEnabled);
                SetToggleButtonState(smoothToggleButton, ctrl.SmoothingEnabled);
                SetToggleButtonState(edgeBlendToggleButton, ctrl.EdgeBlendEnabled);

                SetRowEnabled(contrastRowGroup, !nativeMono);
                SetRowEnabled(adaptiveRowGroup, !nativeMono);
                SetRowEnabled(filterRowGroup, !nativeMono);
                SetRowEnabled(smoothRowGroup, !nativeMono);
                SetRowEnabled(edgeBlendRowGroup, !nativeMono);

                if (rightHint)
                {
                    rightHint.text = nativeMono
                        ? "原生 NPU 自动处理滤镜。极限使用旧版最强视差，直线可能弯曲。拖动强度即可退出，也可以在设置里换回自带模型。"
                        : "右侧滤镜与融合项默认开启，可保持静止字幕稳定与轮廓顺滑；关闭后边缘更锐利，但可能出现轻微抖动或折痕。";
                }

                if (resetButton) resetButton.interactable = !ctrl.IsAllDefaults;

                bool inDemo = manager && manager.IsCalibrationDemoActive;
                if (finishDemoButton) finishDemoButton.gameObject.SetActive(inDemo);
                if (footerHint)
                {
                    footerHint.text = ctrl.PicoExtreme ? "极限仅对本次原生 3D 生效，点选其他预设或调整强度即可退出。" : inDemo
                        ? "示例调校模式：实时查看巨幕 3D 效果，所有改动自动保存并应用于全部端侧 3D 视频"
                        : "实时调校中：改动立即生效并自动保存；关闭面板后可继续在巨幕欣赏";
                }
            }
            finally { syncing = false; }
        }

        void OnDestroy()
        {
            if (subscribedDepth) subscribedDepth.StateChanged -= RefreshVisuals;
            if (player)
            {
                player.OnDevice3DStateChanged -= RefreshVisuals;
                player.FormatChanged -= RefreshVisuals;
            }
            host?.Dispose();
        }
    }
}
