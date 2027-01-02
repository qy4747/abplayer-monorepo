using System;
using System.Collections.Generic;
using Oculus.Interaction;
using Oculus.Interaction.Surfaces;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.Events;
using TMPro;
using static ABPlayer.CatalogWidgets;

namespace ABPlayer
{
    public class PanoModeController : UnityEngine.MonoBehaviour
    {
        public UnityEngine.GameObject leftControllerVisual;
        public UnityEngine.GameObject rightControllerVisual;
        public UnityEngine.GameObject panoModeParentUI;
        public UnityEngine.GameObject flatModeParentUI;
        public UnityEngine.GameObject loadingParentUI;
        public UnityEngine.Transform centerEyeAnchor;
        public UnityEngine.UI.Button backButton;
        public UnityEngine.UI.Button playButton;
        public UnityEngine.UI.Slider videoProgressSlider;
        public TMPro.TextMeshProUGUI videoTitle;
        public TMPro.TextMeshProUGUI currentTimeText;
        public TMPro.TextMeshProUGUI totalDurationText;
        public UnityEngine.UI.Image playButtonImage;
        public UnityEngine.Sprite play_fill;
        public UnityEngine.Sprite pause_fill;
        public UnityEngine.Transform panoModeButtonTransform;
        public UnityEngine.UI.Button enterPanoModeButton;
        public TMPro.TextMeshProUGUI usernameText;
        public ABPlayer.TopBarPanelView topBarPanelView;
        public TMPro.TMP_Dropdown bitrateDropdown;
        public UnityEngine.GameObject loadingicon;
        public bool enableDebugAdjustment;
        public float rotationAdjustSpeed;
        public float positionAdjustSpeed;
        public long totalDurationOfCurrentVideo;

        [System.NonSerialized] public bool isDraggingSlider;
        private MyVulkanSurfacePlugin _vulkanPlugin;
        private ABPlayer.VideoPlayerManager _playerManager;
        readonly Tween panelFade = new();
        readonly ABPlayer.LoadingIconDelay loading = new();
        CanvasGroup group;
        RayInteractable surface;
        ABPlayer.Interaction.InputDetector detector;
        bool inPano, shown, pressedOnUI, savedLeft, savedRight, gestureSeekPreview;
        bool sliderReleasePending;
        float flatDistance, progressTarget, velocity, nativeProgress;
        long nativePosMs;
        Vector3 flatScale;
        bool preserveFreePose;
        string lastFeedUuid;
        IDisposable playing, feedSub;

        // Synchronized roll-free UI anchor frame locked 1:1 to the 180/360 dome.
        Vector3 chromeAnchorPosition;
        Quaternion chromeOrientation = Quaternion.identity;
        Quaternion lastSyncedDomeRotation = Quaternion.identity;

        // Unified Format, Tone, Subtitle, Danmaku & Multi-part segment controls on panoModeParentUI.
        Button panoFormatButton, panoToneButton, panoSubtitleButton, panoDanmakuButton;
        TMP_Text panoFormatLabel;
        RectTransform partSwitcherRoot;
        Button partPrevButton, partNextButton, partPopupButton;
        TMP_Text partLabelText;
        const float BarRightInset = 42f;
        float lastPanoCapFeedbackAt = -10f;

        // Lightweight Pano Toast strip (Underlay -4, captureLayer 16) visible even when controls are hidden.
        GameObject panoToastRoot;
        RectTransform panoToastCanvasRect, panoToastBarTrack, panoToastBarFill, panoToastBarOrigin;
        TMP_Text panoToastText;
        CanvasGroup panoToastGroup;
        readonly Tween panoToastFade = new();
        float panoToastUntil;

        // Translucent bottom rotation grab bar (Quest-safe Underlay -4, captureLayer 12).
        GameObject panoGrabBarRoot;
        CanvasGroup grabBarCanvasGroup;
        RayInteractable grabBarInteractable;
        Image grabBarPillImage;
        TMP_Text grabBarCaption;
        RayInteractor grabBarInteractor;
        bool grabBarHovered, grabBarDragging, grabBarGazeMode;
        Vector3 lastGrabRay;
        Vector3 grabBarBaseDir;
        Vector3 lastGrabOrigin;

        // Empty-space Grip drag (left or right HandTrigger).
        int activeGripHand; // 0 = none, 1 = left, 2 = right
        Vector3 lastGripRay;

        const float ChromeDistance = 1.70f;
        const float ChromeDrop = 0.56f;
        const float GrabBarDropBelowPanel = 0.222f;
        const float GazeGrabOrbitRadius = 0.85f;
        const float GazeGrabMaxStepRad = 1.2f;
        const float LoadingDistance = 1.75f;
        const float LoadingDrop = 0.16f;

        public bool ControlsVisible => inPano && shown;
        public bool IsDraggingPanorama => inPano && (grabBarDragging || activeGripHand != 0);

        void Update()
        {
            if (!inPano) return;
            if (loadingicon && _vulkanPlugin)
            {
                bool showLoad = _playerManager ? _playerManager.IsLoadingVisual : (_vulkanPlugin.IsLoading || _vulkanPlugin.resumeTransitionActive);
                loading.SetLoading(loadingicon, showLoad);
            }
            if (!isDraggingSlider && !gestureSeekPreview && videoProgressSlider)
                videoProgressSlider.SetValueWithoutNotify(Mathf.SmoothDamp(videoProgressSlider.value, progressTarget, ref velocity, .2f));
            UpdateGrabBarDrag();
            UpdateGripDrag();
            SyncPanoButtonStates();
            UpdatePanoToast();
        }

        void LateUpdate()
        {
            if (!isDraggingSlider) return;
            // ISDK may unselect after EventSystem.Update. Give the queued Up/EndDrag
            // one more dispatch before cancelling a lost release without seeking.
            bool released = !surface || surface.State != InteractableState.Select;
            if (released && sliderReleasePending) CancelSliderInteraction();
            sliderReleasePending = released;
        }

        void OnDisable()
        {
            EndGestureSeekPreview(false);
            CancelSliderInteraction();
        }

        void OnDestroy()
        {
            playing?.Dispose();
            feedSub?.Dispose();
            if (_vulkanPlugin)
            {
                _vulkanPlugin.FormatChanged -= RefreshPanoFormatLabel;
                _vulkanPlugin.PanoramaOrientationChanged -= OnPanoramaOrientationChanged;
            }
            if (_playerManager) _playerManager.PartsChanged -= RefreshPartSwitcher;
            if (OVRManager.display != null) OVRManager.display.RecenteredPose -= Realign;
            if (grabBarInteractable) grabBarInteractable.WhenStateChanged -= OnGrabBarStateChanged;
            if (panoGrabBarRoot) Destroy(panoGrabBarRoot);
            if (panoToastRoot) Destroy(panoToastRoot);
            if (!detector) return;
            detector.OnPinchClick.RemoveListener(OnClickOutside);
            detector.OnControllerAButtonPressed.RemoveListener(TogglePanoControls);
            detector.OnPinchStart.RemoveListener(RememberTarget);
        }

        private void Awake()
        {
            _vulkanPlugin = UnityEngine.Object.FindFirstObjectByType<MyVulkanSurfacePlugin>(FindObjectsInactive.Include);
            if (leftControllerVisual) leftControllerVisual.SetActive(false);
            if (rightControllerVisual) rightControllerVisual.SetActive(false);
        }

        private void Start()
        {
            detector = ABPlayer.Interaction.CommonData.GetInputDetector();
            _playerManager = ABPlayer.PlayerApp.GetVideoPlayerManager();
            if (!topBarPanelView) topBarPanelView = FindFirstObjectByType<ABPlayer.TopBarPanelView>(FindObjectsInactive.Include);
            var appModel = ABPlayer.PlayerApp.GetAppModel();
            if (appModel != null) feedSub = appModel.CurrentFeed.Subscribe(UpdateFeedInfo);
            if (detector)
            {
                detector.OnPinchStart.AddListener(RememberTarget);
                detector.OnPinchClick.AddListener(OnClickOutside);
                detector.OnControllerAButtonPressed.AddListener(TogglePanoControls);
            }
            if (OVRManager.display != null) OVRManager.display.RecenteredPose += Realign;
            if (panoModeParentUI)
            {
                ApplyUnifiedPanoFrostedGlass();
                group = panoModeParentUI.GetComponent<CanvasGroup>();
                surface = panoModeParentUI.GetComponent<RayInteractable>();
            }
            if (_vulkanPlugin)
            {
                playing = _vulkanPlugin.PlayIntent.Subscribe(_ => SyncPlayButtonIcon());
                _vulkanPlugin.FormatChanged += RefreshPanoFormatLabel;
                _vulkanPlugin.PanoramaOrientationChanged += OnPanoramaOrientationChanged;
            }
            if (_playerManager) _playerManager.PartsChanged += RefreshPartSwitcher;
            if (videoProgressSlider) videoProgressSlider.onValueChanged.AddListener(value =>
            {
                if (_vulkanPlugin && _vulkanPlugin.HasPartialSeekCap && value > _vulkanPlugin.MaxSeekProgress)
                {
                    value = _vulkanPlugin.MaxSeekProgress;
                    videoProgressSlider.SetValueWithoutNotify(value);
                    if (Time.unscaledTime - lastPanoCapFeedbackAt > 1.8f)
                    {
                        lastPanoCapFeedbackAt = Time.unscaledTime;
                        ShowToast("3D 转换中，仅支持回拖已转进度（切 2D 可快进）", 2.0f);
                    }
                }
                progressTarget = value;
                if (isDraggingSlider && currentTimeText) currentTimeText.text = VideoProgressController.FormatTimeMs((long)(value * totalDurationOfCurrentVideo));
            });
            if (bitrateDropdown)
            {
                InstallUnifiedPanoFormatButton();
            }
            EnsurePanoGrabBar();
            LocalizeEnterPanoButton();
            if (enterPanoModeButton != null)
                enterPanoModeButton.onClick.AddListener(EnterPanoMode);
            if (backButton != null)
                backButton.onClick.AddListener(() =>
                {
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
                    Debug.Log("[PicoVideo] panorama back clicked");
#endif
                    var top = ResolveTopBar();
                    if (top && top.CloseAdjustment()) return;
                    var vm = ABPlayer.PlayerApp.GetViewModel();
                    if (vm != null && vm.NavigateBack()) return;
                    ExitPanoMode();
                });
            if (playButton != null)
                playButton.onClick.AddListener(OnPlayButtonClick);
            RefreshPartSwitcher();
        }

        void ApplyUnifiedPanoFrostedGlass()
        {
            if (!panoModeParentUI || panoModeParentUI.GetComponent<PassthroughFrostedPanel>()) return;
            var sharedUi = FloatingOverlayHost.ResolveSharedUiParent(CatalogHomeView.Instance, ResolveTopBar());
            var sharedBg = sharedUi ? sharedUi.Find("SharedBackgroundPanel") : null;
            var original = sharedBg ? sharedBg.GetComponent<PassthroughFrostedPanel>() : null;
            if (!original || !original.frostedMaterialTemplate) return;

            var canvas = panoModeParentUI.GetComponentInChildren<Canvas>(true);
            if (!canvas || canvas.transform.childCount == 0) return;
            if (!canvas.transform.GetChild(0).TryGetComponent<Image>(out var bgImage)) return;

            var style = ABPlayer.CatalogAppearance.Active;
            var baseImage = original.GetComponentInChildren<Image>(true);
            bool wasActive = panoModeParentUI.activeSelf;
            if (wasActive) panoModeParentUI.SetActive(false);

            // MetaPassthroughFrostedUI computes procedural SDF rounded corners, glass rim, and passthrough
            // sampling directly from linear 0..1 UVs: Unity UI requires a non-null sprite with Simple
            // (non-9-sliced) type so Image.GenerateSimpleSprite emits full 0..1 UVs instead of Vector4.zero.
            var glassSprite = baseImage && baseImage.sprite ? baseImage.sprite : (style ? style.panelSprite : null);
            if (glassSprite) bgImage.sprite = glassSprite;
            bgImage.type = Image.Type.Simple;
            bgImage.color = Color.white;

            var glass = panoModeParentUI.AddComponent<PassthroughFrostedPanel>();
            glass.highContrastBacking = true;
            glass.frostedMaterialTemplate = original.frostedMaterialTemplate;
            glass.gaussianBlurMaterialTemplate = original.gaussianBlurMaterialTemplate;
            glass.windowHistoryMaterialTemplate = original.windowHistoryMaterialTemplate;
            glass.gaussianBlurSigmaPixels = original.gaussianBlurSigmaPixels;

            if (wasActive) panoModeParentUI.SetActive(true);
        }

        ABPlayer.TopBarPanelView ResolveTopBar() =>
            topBarPanelView ? topBarPanelView : (topBarPanelView = FindFirstObjectByType<ABPlayer.TopBarPanelView>(FindObjectsInactive.Include));

        void InstallUnifiedPanoFormatButton()
        {
            if (panoFormatButton || !bitrateDropdown) return;
            var style = ABPlayer.CatalogAppearance.Active;
            if (!style) return;
            var slot = (RectTransform)bitrateDropdown.transform;
            var parent = slot.parent as RectTransform;
            if (!parent) return;
            bitrateDropdown.gameObject.SetActive(false);

            Button PanoPill(Transform row, string caption, Action onClick)
            {
                var button = PillButton(row, caption, onClick, style, fontSize: 21f);
                var hover = button.GetComponent<ButtonHoverColorEffect>();
                hover.normalColor = new Color(1f, 1f, 1f, .06f);
                hover.hoverColor = new Color(1f, 1f, 1f, .095f);
                hover.RefreshVisual();
                return button;
            }

            // The authored play target stays at the panel centre. Pack the tools
            // from the right, leaving the row above for the title and parts.
            float right = BarRightInset;
            void PlaceTool(Button button, string name, float width)
            {
                button.name = name;
                var box = (RectTransform)button.transform;
                box.anchorMin = box.anchorMax = box.pivot = new Vector2(1f, .5f);
                box.anchoredPosition = new Vector2(-right, 0f);
                box.sizeDelta = new Vector2(width, 54f);
                right += width + 16f;
            }

            panoFormatButton = PanoPill(parent, "格式 · VR180", () =>
            {
                ResolveTopBar()?.ToggleFormatPopup(panoModeParentUI ? panoModeParentUI.transform : null, placeAbove: true);
            });
            PlaceTool(panoFormatButton, "全景格式", 198f);
            panoFormatLabel = panoFormatButton.GetComponentInChildren<TMP_Text>(true);

            panoSubtitleButton = PanoPill(parent, "字幕", () =>
            {
                ResolveTopBar()?.ToggleSubtitlePopup(panoModeParentUI ? panoModeParentUI.transform : null, placeAbove: true);
            });
            PlaceTool(panoSubtitleButton, "全景字幕", 94f);

            panoToneButton = PanoPill(parent, "画质·色调", () =>
            {
                ResolveTopBar()?.ToggleTonePopup(panoModeParentUI ? panoModeParentUI.transform : null, placeAbove: true);
            });
            PlaceTool(panoToneButton, "全景色调", 132f);

            panoDanmakuButton = PanoPill(parent, "弹幕", () =>
            {
                ResolveTopBar()?.ToggleDanmakuPopup(panoModeParentUI ? panoModeParentUI.transform : null, placeAbove: true);
            });
            PlaceTool(panoDanmakuButton, "全景弹幕", 94f);

            partSwitcherRoot = Rect(parent, "全景分段切换");
            partSwitcherRoot.anchorMin = partSwitcherRoot.anchorMax = partSwitcherRoot.pivot = new Vector2(1f, .5f);
            partSwitcherRoot.anchoredPosition = new Vector2(-BarRightInset, slot.anchoredPosition.y);
            partSwitcherRoot.sizeDelta = new Vector2(362f, 52f);

            partPrevButton = PanoPill(partSwitcherRoot, "◀", () => StepPart(-1));
            partPrevButton.name = "上一段";
            var prevRect = (RectTransform)partPrevButton.transform;
            prevRect.anchorMin = prevRect.anchorMax = prevRect.pivot = new Vector2(0f, 0.5f);
            prevRect.anchoredPosition = new Vector2(0f, 0f);
            prevRect.sizeDelta = new Vector2(52f, 52f);

            partPopupButton = PanoPill(partSwitcherRoot, "分段 1/1", () =>
            {
                ABPlayer.Haptics.Click();
                ResolveTopBar()?.TogglePartsPopup(panoModeParentUI ? panoModeParentUI.transform : null, placeAbove: true);
            });
            partPopupButton.name = "分段标签";
            var labelBox = (RectTransform)partPopupButton.transform;
            labelBox.anchorMin = labelBox.anchorMax = labelBox.pivot = new Vector2(0.5f, 0.5f);
            labelBox.anchoredPosition = Vector2.zero;
            labelBox.sizeDelta = new Vector2(238f, 52f);
            partLabelText = partPopupButton.GetComponentInChildren<TMP_Text>(true);
            if (partLabelText) partLabelText.fontStyle = FontStyles.Bold;

            partNextButton = PanoPill(partSwitcherRoot, "▶", () => StepPart(1));
            partNextButton.name = "下一段";
            var nextRect = (RectTransform)partNextButton.transform;
            nextRect.anchorMin = nextRect.anchorMax = nextRect.pivot = new Vector2(1f, 0.5f);
            nextRect.anchoredPosition = new Vector2(0f, 0f);
            nextRect.sizeDelta = prevRect.sizeDelta;

            RefreshPanoFormatLabel();
        }

        void StepPart(int delta)
        {
            var mgr = _playerManager ? _playerManager : ABPlayer.PlayerApp.GetVideoPlayerManager();
            if (!mgr || mgr.PartCount <= 1) return;
            int cur = Mathf.Max(0, mgr.SelectedPartIndex);
            int next = Mathf.Clamp(cur + delta, 0, mgr.PartCount - 1);
            if (next == cur) return;
            ABPlayer.Haptics.Click();
            mgr.SwitchPart(next);
            RefreshPartSwitcher();
        }

        void SetPartSwitcherVisible(bool visible)
        {
            if (partSwitcherRoot.gameObject.activeSelf != visible)
                partSwitcherRoot.gameObject.SetActive(visible);
            // Resize the clipping viewport, not its scrolling text. Both the
            // marquee and its hit area must stop before the first part button.
            if (videoTitle && videoTitle.transform.parent is RectTransform viewport)
            {
                float reserved = visible ? partSwitcherRoot.rect.width + 24f : 0f;
                viewport.offsetMax = new Vector2(-BarRightInset - reserved, viewport.offsetMax.y);
            }
        }

        void RefreshPartSwitcher()
        {
            if (!partSwitcherRoot) return;
            var mgr = _playerManager ? _playerManager : ABPlayer.PlayerApp.GetVideoPlayerManager();
            int count = mgr ? mgr.PartCount : 0;
            bool multiPart = count > 1;
            SetPartSwitcherVisible(multiPart);
            if (!multiPart) return;
            int idx = Mathf.Clamp(mgr.SelectedPartIndex, 0, count - 1);
            if (partLabelText)
            {
                string label = mgr.SelectedPartLabel;
                string caption = !string.IsNullOrEmpty(label) && label.Length <= 8
                    ? $"{idx + 1}/{count} · {label}"
                    : $"分段 {idx + 1}/{count}";
                if (partLabelText.text != caption) partLabelText.text = caption;
            }
            if (partPrevButton) partPrevButton.interactable = idx > 0;
            if (partNextButton) partNextButton.interactable = idx < count - 1;
        }

        void EnsurePanoGrabBar()
        {
            if (panoGrabBarRoot || !panoModeParentUI) return;
            var style = ABPlayer.CatalogAppearance.Active;
            if (!style) return;

            const float widthPx = 360f, heightPx = 76f;
            panoGrabBarRoot = new GameObject("PanoGrabBarRoot");
            panoGrabBarRoot.layer = 0;
            panoGrabBarRoot.transform.SetParent(panoModeParentUI.transform.parent, false);
            panoGrabBarRoot.transform.localScale = Vector3.one;
            panoGrabBarRoot.SetActive(false);

            var colliderGo = new GameObject("Collider");
            colliderGo.layer = 0;
            colliderGo.transform.SetParent(panoGrabBarRoot.transform, false);
            colliderGo.transform.localScale = Vector3.one;
            var box = colliderGo.AddComponent<BoxCollider>();
            box.size = new Vector3(0.42f, 0.078f, 0.00001f);
            box.center = Vector3.zero;
            var colliderSurface = colliderGo.AddComponent<ColliderSurface>();
            colliderSurface.InjectAllColliderSurface(box);
            var selectPlane = colliderGo.AddComponent<PlaneSurface>();
            selectPlane.Facing = PlaneSurface.NormalFacing.Backward;
            selectPlane.DoubleSided = true;

            var canvasRect = Rect(panoGrabBarRoot.transform, "GrabBarCanvas");
            canvasRect.gameObject.layer = 0;
            canvasRect.sizeDelta = new Vector2(widthPx, heightPx);
            canvasRect.localScale = Vector3.one * 0.001f;
            canvasRect.localPosition = Vector3.zero;
            canvasRect.localRotation = Quaternion.identity;

            var canvas = canvasRect.gameObject.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.worldCamera = null;
            canvas.sortingOrder = 15;
            canvasRect.gameObject.AddComponent<CanvasScaler>();
            canvasRect.gameObject.AddComponent<GraphicRaycaster>();
            grabBarCanvasGroup = canvasRect.gameObject.AddComponent<CanvasGroup>();
            grabBarCanvasGroup.alpha = 0f;

            var pointable = panoGrabBarRoot.AddComponent<PointableCanvas>();
            pointable.InjectAllPointableCanvas(canvas);
            grabBarInteractable = panoGrabBarRoot.AddComponent<RayInteractable>();
            grabBarInteractable.InjectAllRayInteractable(colliderSurface);
            grabBarInteractable.InjectOptionalSelectSurface(selectPlane);
            grabBarInteractable.InjectOptionalPointableElement(pointable);
            grabBarInteractable.WhenStateChanged += OnGrabBarStateChanged;

            // Underlay -4 sits cleanly in front of PanoOverlay (-1) and PanoModeUI (-2), behind FormatPopup (-5) and Cursor (-10).
            var overlay = canvasRect.gameObject.AddComponent<PlayerOverlayCanvas>();
            overlay._overlayEnabled = true;
            overlay.maxTextureSize = 720;
            overlay.renderInterval = 1;
            overlay.layer = 5;
            overlay.captureLayerOverride = OverlayCaptureLayers.PanoGrabBar;
            overlay.SetComposition(OVROverlay.OverlayType.Underlay, -4);

            var backing = Rect(canvasRect, "GrabBacking");
            backing.anchorMin = backing.anchorMax = backing.pivot = new Vector2(.5f, .5f);
            backing.anchoredPosition = Vector2.zero;
            backing.sizeDelta = new Vector2(324f, 68f);
            RoundedSurface(backing, new Color(.08f, .10f, .15f, .92f), 30f, true);

            var pillRect = Rect(canvasRect, "GrabPill");
            pillRect.anchorMin = pillRect.anchorMax = pillRect.pivot = new Vector2(0.5f, 0.5f);
            pillRect.anchoredPosition = new Vector2(0f, 15f);
            pillRect.sizeDelta = new Vector2(252f, 12f);
            grabBarPillImage = RoundedSurface(pillRect, Color.white, 6f, true);

            grabBarCaption = Text(canvasRect, "GrabHint", "拖住旋转全景视角", 19f, Color.white, true);
            var capRect = grabBarCaption.rectTransform;
            capRect.anchorMin = capRect.anchorMax = capRect.pivot = new Vector2(0.5f, 0.5f);
            capRect.anchoredPosition = new Vector2(0f, -11f);
            capRect.sizeDelta = new Vector2(300f, 28f);
            UpdateGrabBarVisual();
        }

        void ResetGrabBarDrag()
        {
            grabBarDragging = false;
            grabBarGazeMode = false;
            grabBarInteractor = null;
            lastGrabRay = Vector3.zero;
            grabBarBaseDir = Vector3.zero;
            lastGrabOrigin = Vector3.zero;
        }

        void OnGrabBarStateChanged(InteractableStateChangeArgs args)
        {
            if (PlaybackControlsController.IsViewingInputLocked)
            {
                grabBarHovered = false;
                ResetGrabBarDrag();
                UpdateGrabBarVisual();
                return;
            }
            grabBarHovered = args.NewState == InteractableState.Hover || args.NewState == InteractableState.Select;
            if (args.NewState == InteractableState.Select && inPano)
            {
                grabBarInteractor = null;
                if (grabBarInteractable)
                {
                    foreach (var interactor in grabBarInteractable.SelectingInteractors)
                    {
                        grabBarInteractor = interactor;
                        break;
                    }
                }
                grabBarDragging = grabBarInteractor != null;
                lastGrabRay = GetInteractorDirection(grabBarInteractor);
#if ABPLAYER_PICO
                grabBarGazeMode = grabBarDragging && PicoGazePinch.IsGazeRay(grabBarInteractor);
#else
                grabBarGazeMode = false;
#endif
                grabBarBaseDir = lastGrabRay;
                lastGrabOrigin = grabBarDragging ? GetInteractorOrigin(grabBarInteractor) : Vector3.zero;
                if (grabBarDragging) ABPlayer.Haptics.Tick();
            }
            else if (grabBarDragging)
            {
                ResetGrabBarDrag();
            }
            UpdateGrabBarVisual();
        }

        void UpdateGrabBarVisual()
        {
            if (grabBarPillImage)
            {
                grabBarPillImage.color = grabBarDragging
                    ? new Color(1f, 1f, 1f, 0.98f)
                    : grabBarHovered
                        ? new Color(1f, 1f, 1f, 0.76f)
                        : new Color(1f, 1f, 1f, 0.55f);
            }
            if (grabBarCaption)
            {
                grabBarCaption.color = (grabBarDragging || grabBarHovered)
                    ? Color.white
                    : new Color(1f, 1f, 1f, 0.90f);
            }
        }

        void UpdateGrabBarDrag()
        {
            if (!grabBarDragging) return;
            if (PlaybackControlsController.IsViewingInputLocked || !inPano || !_vulkanPlugin || !grabBarInteractable || grabBarInteractor == null ||
                !grabBarInteractable.HasSelectingInteractor(grabBarInteractor))
            {
                ResetGrabBarDrag();
                UpdateGrabBarVisual();
                return;
            }
            if (grabBarGazeMode)
            {
                if (grabBarBaseDir.sqrMagnitude <= 1e-6f)
                    grabBarBaseDir = GetInteractorDirection(grabBarInteractor);
                Vector3 currentOrigin = GetInteractorOrigin(grabBarInteractor);
                Vector3 originDelta = currentOrigin - lastGrabOrigin;
                if (TryComputeGazeGrabRotationRays(grabBarBaseDir, originDelta, GazeGrabOrbitRadius, out Vector3 prevRay, out Vector3 curRay))
                    _vulkanPlugin.RotatePanorama(prevRay, curRay);
                lastGrabOrigin = currentOrigin;
                return;
            }
            Vector3 current = GetInteractorDirection(grabBarInteractor);
            if (current.sqrMagnitude > 1e-6f)
            {
                if (lastGrabRay.sqrMagnitude > 1e-6f)
                    _vulkanPlugin.RotatePanorama(lastGrabRay, current);
                lastGrabRay = current;
            }
        }

        internal static bool TryComputeGazeGrabRotationRays(
            Vector3 baseDirection, Vector3 originDelta, float orbitRadius,
            out Vector3 previousRay, out Vector3 currentRay)
        {
            previousRay = Vector3.zero;
            currentRay = Vector3.zero;
            if (baseDirection.sqrMagnitude <= 1e-6f || !(orbitRadius > 1e-4f) || !float.IsFinite(orbitRadius))
                return false;
            Vector3 fwd = baseDirection.normalized;
            Vector3 tangent = Vector3.ProjectOnPlane(originDelta, fwd);
            float magSq = tangent.sqrMagnitude;
            if (magSq <= 1e-10f || !float.IsFinite(magSq))
                return false;
            float mag = Mathf.Sqrt(magSq);
            float angleRad = Mathf.Clamp(mag / orbitRadius, 0f, GazeGrabMaxStepRad);
            if (angleRad <= 1e-6f)
                return false;
            previousRay = fwd;
            currentRay = (fwd * Mathf.Cos(angleRad) + (tangent / mag) * Mathf.Sin(angleRad)).normalized;
            return true;
        }

        static Vector3 GetInteractorOrigin(RayInteractor interactor)
        {
            if (!interactor) return Vector3.zero;
            if (interactor.isActiveAndEnabled && interactor.Ray.direction.sqrMagnitude > 1e-6f)
                return interactor.Ray.origin;
            return interactor.transform.position;
        }

        static Vector3 GetInteractorDirection(RayInteractor interactor)
        {
            if (!interactor) return Vector3.zero;
            if (interactor.isActiveAndEnabled && interactor.Ray.direction.sqrMagnitude > 1e-6f)
                return interactor.Ray.direction.normalized;
            return interactor.transform.forward.sqrMagnitude > 1e-6f
                ? interactor.transform.forward.normalized
                : Vector3.zero;
        }

        static bool IsLeftGripHeld(ABPlayer.Interaction.CommonData common)
        {
            try
            {
                if (OVRInput.Get(OVRInput.Axis1D.PrimaryHandTrigger, OVRInput.Controller.LTouch) > 0.55f ||
                    OVRInput.Get(OVRInput.Button.PrimaryHandTrigger, OVRInput.Controller.Touch))
                    return true;
            }
            catch { }
            try
            {
                if (common && common.leftController && common.leftController.isActiveAndEnabled &&
                    common.leftController.IsConnected &&
                    common.leftController.IsButtonUsageAnyActive(Oculus.Interaction.Input.ControllerButtonUsage.GripButton))
                    return true;
            }
            catch { }
            return false;
        }

        static bool IsRightGripHeld(ABPlayer.Interaction.CommonData common)
        {
            try
            {
                if (OVRInput.Get(OVRInput.Axis1D.PrimaryHandTrigger, OVRInput.Controller.RTouch) > 0.55f ||
                    OVRInput.Get(OVRInput.Button.SecondaryHandTrigger, OVRInput.Controller.Touch))
                    return true;
            }
            catch { }
            try
            {
                if (common && common.rightController && common.rightController.isActiveAndEnabled &&
                    common.rightController.IsConnected &&
                    common.rightController.IsButtonUsageAnyActive(Oculus.Interaction.Input.ControllerButtonUsage.GripButton))
                    return true;
            }
            catch { }
            return false;
        }

        static Vector3 GetGripRayDirection(ABPlayer.Interaction.CommonData common, bool left)
        {
            if (common)
            {
                var interactor = left ? common.leftControllerRayInteractor : common.rightControllerRayInteractor;
                Vector3 dir = GetInteractorDirection(interactor);
                if (dir.sqrMagnitude > 1e-6f) return dir;
            }
            var rig = ABPlayer.Interaction.CommonData.GetOVRCameraRig();
            if (rig)
            {
                Transform anchor = left ? rig.leftHandAnchor : rig.rightHandAnchor;
                if (anchor && anchor.forward.sqrMagnitude > 1e-6f) return anchor.forward.normalized;
            }
            return Vector3.zero;
        }

        void UpdateGripDrag()
        {
            if (PlaybackControlsController.IsViewingInputLocked || !inPano || !_vulkanPlugin || grabBarDragging || isDraggingSlider)
            {
                activeGripHand = 0;
                return;
            }
            var common = ABPlayer.Interaction.CommonData.Instance;
#if ABPLAYER_PICO
            // Ignore a grip still held across focus loss or controller relock.
            var detector = common ? common.inputDetector : null;
            bool ready = detector && !detector.IsSuspended && OVRManager.hasInputFocus;
            bool leftHeld = ready && detector.leftSelector && detector.leftSelector.Active && IsLeftGripHeld(common);
            bool rightHeld = ready && detector.rightSelector && detector.rightSelector.Active && IsRightGripHeld(common);
#else
            bool leftHeld = IsLeftGripHeld(common);
            bool rightHeld = IsRightGripHeld(common);
#endif
            if (activeGripHand == 1 && !leftHeld) activeGripHand = 0;
            else if (activeGripHand == 2 && !rightHeld) activeGripHand = 0;

            if (activeGripHand == 0)
            {
                if (PointingAtPanel || FormatPopupOpenOrHovered) return;
                if (rightHeld)
                {
                    activeGripHand = 2;
                    lastGripRay = GetGripRayDirection(common, false);
                }
                else if (leftHeld)
                {
                    activeGripHand = 1;
                    lastGripRay = GetGripRayDirection(common, true);
                }
                return;
            }

            Vector3 current = GetGripRayDirection(common, activeGripHand == 1);
            if (current.sqrMagnitude < 1e-6f) return;
            // Pause grip-rotation while user holds Grip + Thumbstick for smooth VR Zoom.
            if (common && common.ThumbstickAxis.sqrMagnitude > 0.04f)
            {
                lastGripRay = current;
                return;
            }
            if (lastGripRay.sqrMagnitude > 1e-6f)
                _vulkanPlugin.RotatePanorama(lastGripRay, current);
            lastGripRay = current;
        }

        void RefreshPanoFormatLabel()
        {
            if (!panoFormatLabel) return;
            var mgr = _playerManager ? _playerManager : ABPlayer.PlayerApp.GetVideoPlayerManager();
            string text = "格式 · " + (mgr ? mgr.FormatShortLabel() : "VR180");
            if (panoFormatLabel.text != text) panoFormatLabel.text = text;
        }

        void LocalizeEnterPanoButton()
        {
            Transform root = enterPanoModeButton ? enterPanoModeButton.transform : panoModeButtonTransform;
            if (!root) return;
            var label = root.GetComponentInChildren<TMP_Text>(true);
            if (!label) return;
            var style = ABPlayer.CatalogAppearance.Active;
            if (style && style.textFont)
                label.font = style.textFont;
            label.text = "进入 3D 世界";
            label.textWrappingMode = TextWrappingModes.NoWrap;
            label.enableAutoSizing = true;
            label.fontSizeMin = 36f;
            label.fontSizeMax = Mathf.Min(82f, Mathf.Max(54f, label.fontSize));
        }

        public void SyncProjectionUI(MyVulkanSurfacePlugin.VideoProjection projection)
        {
            LocalizeEnterPanoButton();
            if (panoModeButtonTransform != null)
                panoModeButtonTransform.gameObject.SetActive(!inPano && projection != MyVulkanSurfacePlugin.VideoProjection.Flat);
            RefreshPanoFormatLabel();
        }

        public void RecenterPanorama()
        {
            if (!inPano || !centerEyeAnchor || !_vulkanPlugin) return;
            _vulkanPlugin.AlignPanoToGaze(centerEyeAnchor);
            chromeOrientation = _vulkanPlugin.PanoramaRotation;
            lastSyncedDomeRotation = _vulkanPlugin.PanoramaRotation;
            var top = ResolveTopBar();
            top?.SubtitleController?.ResetPanoAnchor();
            top?.DanmakuController?.ResetPanoAnchor();
            ApplyChromeTransform();
        }

        void SyncPanoButtonStates()
        {
            var top = ResolveTopBar();
            if (panoFormatButton) SetPillSelected(panoFormatButton, top && top.FormatPopup && top.FormatPopup.IsOpen);
            if (panoToneButton) SetPillSelected(panoToneButton, top && top.TonePopup && top.TonePopup.IsOpen);
            if (panoSubtitleButton) SetPillSelected(panoSubtitleButton, top && top.SubtitlePopup && top.SubtitlePopup.IsOpen);
            if (panoDanmakuButton) SetPillSelected(panoDanmakuButton, top && top.DanmakuPopup && top.DanmakuPopup.IsOpen);
            if (partPopupButton) SetPillSelected(partPopupButton, top && top.PartsPopup && top.PartsPopup.IsOpen);
        }

        void EnsurePanoToast()
        {
            if (panoToastRoot || !panoModeParentUI) return;
            var style = ABPlayer.CatalogAppearance.Active;
            panoToastRoot = new GameObject("PanoToastRoot");
            panoToastRoot.layer = 0;
            panoToastRoot.transform.SetParent(panoModeParentUI.transform.parent, false);
            panoToastRoot.transform.localScale = Vector3.one;
            panoToastRoot.SetActive(false);

            var canvasRect = Rect(panoToastRoot.transform, "ToastCanvas");
            panoToastCanvasRect = canvasRect;
            canvasRect.sizeDelta = new Vector2(540f, 56f);
            canvasRect.localScale = Vector3.one * 0.001f;
            canvasRect.localPosition = Vector3.zero;
            canvasRect.localRotation = Quaternion.identity;
            var c = canvasRect.gameObject.AddComponent<Canvas>();
            c.renderMode = RenderMode.WorldSpace;
            c.sortingOrder = 25;
            canvasRect.gameObject.AddComponent<CanvasScaler>();
            panoToastGroup = canvasRect.gameObject.AddComponent<CanvasGroup>();
            panoToastGroup.blocksRaycasts = panoToastGroup.interactable = false;

            var overlay = canvasRect.gameObject.AddComponent<PlayerOverlayCanvas>();
            overlay._overlayEnabled = true;
            overlay.maxTextureSize = 512;
            overlay.renderInterval = 1;
            overlay.layer = 5;
            overlay.captureLayerOverride = OverlayCaptureLayers.PanoToast;
            overlay.SetFixedTextureBounds(new Vector2(540f, 68f));
            overlay.SetComposition(OVROverlay.OverlayType.Underlay, -4);

            var sharedUi = FloatingOverlayHost.ResolveSharedUiParent(CatalogHomeView.Instance, ResolveTopBar());
            var sharedBg = sharedUi ? sharedUi.Find("SharedBackgroundPanel") : null;
            var originalGlass = sharedBg ? sharedBg.GetComponent<PassthroughFrostedPanel>() : null;
            var baseGlassImg = originalGlass ? originalGlass.GetComponentInChildren<Image>(true) : null;
            if (originalGlass && originalGlass.frostedMaterialTemplate)
            {
                var bgRect = Rect(canvasRect, "ToastBackground");
                Stretch(bgRect);
                var toastSprite = baseGlassImg && baseGlassImg.sprite ? baseGlassImg.sprite : (style ? style.panelSprite : null);
                var bgImg = Surface(bgRect, baseGlassImg ? baseGlassImg.color : new Color(0.96f, 0.96f, 0.96f, 1f), false, toastSprite);
                bgImg.type = Image.Type.Simple;
                var toastGlass = canvasRect.gameObject.AddComponent<PassthroughFrostedPanel>();
                toastGlass.frostedMaterialTemplate = originalGlass.frostedMaterialTemplate;
                toastGlass.gaussianBlurMaterialTemplate = originalGlass.gaussianBlurMaterialTemplate;
                toastGlass.windowHistoryMaterialTemplate = originalGlass.windowHistoryMaterialTemplate;
                toastGlass.gaussianBlurSigmaPixels = originalGlass.gaussianBlurSigmaPixels;
            }
            else
            {
                RoundedSurface(canvasRect, style ? style.surface : new Color(0.08f, 0.09f, 0.12f, 0.88f), 28f, false);
            }
            panoToastText = Text(canvasRect, "Text", "", 19f, Color.white, true);
            Stretch(panoToastText.rectTransform);
            panoToastBarTrack = Rect(canvasRect, "ToastBarTrack");
            panoToastBarTrack.anchorMin = panoToastBarTrack.anchorMax = panoToastBarTrack.pivot = new Vector2(.5f, 0f);
            panoToastBarTrack.anchoredPosition = new Vector2(0f, 12f);
            panoToastBarTrack.sizeDelta = new Vector2(440f, 6f);
            RoundedSurface(panoToastBarTrack, new Color(1f, 1f, 1f, .24f), 3f, false);
            panoToastBarFill = Rect(panoToastBarTrack, "Fill");
            panoToastBarFill.anchorMin = Vector2.zero;
            panoToastBarFill.anchorMax = new Vector2(1f, 1f);
            panoToastBarFill.offsetMin = panoToastBarFill.offsetMax = Vector2.zero;
            RoundedSurface(panoToastBarFill, new Color(.36f, .92f, 1f, .98f), 3f, false);
            panoToastBarOrigin = Rect(panoToastBarTrack, "Origin");
            panoToastBarOrigin.anchorMin = panoToastBarOrigin.anchorMax = panoToastBarOrigin.pivot = new Vector2(.5f, .5f);
            panoToastBarOrigin.anchoredPosition = Vector2.zero;
            panoToastBarOrigin.sizeDelta = new Vector2(4f, 12f);
            Surface(panoToastBarOrigin, new Color(1f, 1f, 1f, .92f), false, null);
            panoToastBarOrigin.gameObject.SetActive(false);
            panoToastBarTrack.gameObject.SetActive(false);
        }

        public void ShowToast(string message, float seconds = 2.2f, float meter01 = -1f, float meterOrigin01 = -1f)
        {
            if (!inPano || string.IsNullOrEmpty(message)) return;
            EnsurePanoToast();
            if (!panoToastRoot || !panoToastText) return;
            bool showBar = meter01 >= 0f && panoToastBarTrack != null;
            if (panoToastCanvasRect)
                panoToastCanvasRect.sizeDelta = new Vector2(540f, showBar ? 68f : 56f);
            panoToastText.rectTransform.offsetMin = new Vector2(16f, showBar ? 18f : 0f);
            panoToastText.rectTransform.offsetMax = new Vector2(-16f, 0f);
            panoToastText.text = message;
            if (panoToastBarTrack)
            {
                panoToastBarTrack.gameObject.SetActive(showBar);
                if (showBar)
                {
                    panoToastBarFill.anchorMax = new Vector2(Mathf.Clamp01(meter01), 1f);
                    bool showOrigin = meterOrigin01 >= 0f && panoToastBarOrigin != null;
                    if (panoToastBarOrigin)
                    {
                        panoToastBarOrigin.gameObject.SetActive(showOrigin);
                        if (showOrigin)
                        {
                            float ox = Mathf.Clamp01(meterOrigin01);
                            panoToastBarOrigin.anchorMin = panoToastBarOrigin.anchorMax = new Vector2(ox, .5f);
                            panoToastBarOrigin.anchoredPosition = Vector2.zero;
                        }
                    }
                }
            }
            panoToastUntil = Time.unscaledTime + Mathf.Max(0.8f, seconds);
            bool wasActive = panoToastRoot.activeSelf;
            panoToastRoot.SetActive(true);
            PositionPanoToast();
            if (!wasActive && panoToastGroup)
            {
                panoToastGroup.alpha = 0f;
                panoToastFade.PlaySmooth(this, 0.12f, t => { if (panoToastGroup) panoToastGroup.alpha = t; });
            }
            else if (panoToastGroup)
            {
                panoToastFade.Stop(this);
                panoToastGroup.alpha = 1f;
            }
        }

        void UpdatePanoToast()
        {
            if (!panoToastRoot || !panoToastRoot.activeSelf) return;
            PositionPanoToast();
            if (Time.unscaledTime >= panoToastUntil)
            {
                panoToastFade.Stop(this);
                panoToastRoot.SetActive(false);
            }
        }

        void PositionPanoToast()
        {
            if (!panoToastRoot || !centerEyeAnchor) return;
            Vector3 anchorPos = chromeAnchorPosition.sqrMagnitude > 1e-6f ? chromeAnchorPosition : centerEyeAnchor.position;
            Vector3 fwd = chromeOrientation * Vector3.forward;
            Vector3 up = chromeOrientation * Vector3.up;
            var top = ResolveTopBar();
            // Place Pano Toast in the upper-center notification band so it never collides with
            // Pano controls, open popups, or bilingual subtitles.
            float drop = (top && top.Adjusting) ? -0.54f : -0.26f;
            Vector3 pos = anchorPos + fwd * (ChromeDistance - 0.05f) - up * drop;
            Vector3 toToast = pos - anchorPos;
            panoToastRoot.transform.SetPositionAndRotation(pos, toToast.sqrMagnitude > 1e-6f ? Quaternion.LookRotation(toToast, up) : chromeOrientation);
        }

        public void NudgeView(float yawDeg, float pitchDeg)
        {
            if (!inPano || !_vulkanPlugin) return;
            _vulkanPlugin.NudgePanorama(yawDeg, pitchDeg);
        }

        public void ResetViewDirection()
        {
            if (!inPano || !_vulkanPlugin) return;
            _vulkanPlugin.ResetPanoramaDirection();
            chromeOrientation = _vulkanPlugin.PanoramaRotation;
            lastSyncedDomeRotation = _vulkanPlugin.PanoramaRotation;
            ApplyChromeTransform();
        }

        public void AdjustZoom(float deltaZoom)
        {
            if (!_vulkanPlugin || !float.IsFinite(deltaZoom)) return;
            _vulkanPlugin.SetPanoZoom(_vulkanPlugin.PanoZoom + deltaZoom);
        }

        public void ResetZoom() => _vulkanPlugin?.SetPanoZoom(1f);

        public void AdjustDisparity(float deltaDisparity)
        {
            if (!_vulkanPlugin || !float.IsFinite(deltaDisparity)) return;
            _vulkanPlugin.SetPanoDisparity(_vulkanPlugin.PanoDisparity + deltaDisparity);
        }

        public void ResetDisparity() => _vulkanPlugin?.SetPanoDisparity(0f);

        public void UpdateFeedInfo(ABPlayer.Models.Feed feed)
        {
            if (feed == null) return;
            if (!string.Equals(lastFeedUuid, feed.uuid, StringComparison.Ordinal))
            {
                lastFeedUuid = feed.uuid;
                if (_vulkanPlugin)
                {
                    _vulkanPlugin.SetPanoZoom(1f);
                    _vulkanPlugin.SetPanoDisparity(0f);
                }
            }
            if (videoTitle != null) videoTitle.text = feed.title ?? string.Empty;
            if (usernameText != null) usernameText.text = !string.IsNullOrEmpty(feed.user_name) ? feed.user_name : (feed.author ?? string.Empty);
            long durMs = (long)(feed.GetEffectiveDurationSeconds() * 1000f);
            if (durMs > 0)
            {
                totalDurationOfCurrentVideo = durMs;
                if (totalDurationText != null)
                    totalDurationText.text = VideoProgressController.FormatTimeMs(durMs);
            }
            bool panorama = ABPlayer.VideoPlayerManager.ProjectionOf(feed) != MyVulkanSurfacePlugin.VideoProjection.Flat;
            if (panoModeButtonTransform != null)
                panoModeButtonTransform.gameObject.SetActive(!inPano && panorama);
            RefreshPartSwitcher();
        }

        public void EnterPanoMode()
        {
            if (inPano || !centerEyeAnchor || !flatModeParentUI || !_vulkanPlugin) return;
            ResolveTopBar()?.CloseFlatOnlyAdjustments();
            PlaybackControlsDockButton.Instance?.ClosePopup();
            preserveFreePose = FixedVenueAdapter.IsSeated;
            if (preserveFreePose) FixedVenueAdapter.Current.OnEnvironmentPausedForPano(true);
            var flat = flatModeParentUI.transform;
            flatDistance = Vector3.Distance(centerEyeAnchor.position, flat.position);
            flatScale = flat.localScale;
            savedLeft = leftControllerVisual && leftControllerVisual.activeSelf;
            savedRight = rightControllerVisual && rightControllerVisual.activeSelf;
            inPano = true;
            var ovrMgr = OVRManager.instance ? OVRManager.instance : FindFirstObjectByType<OVRManager>();
            if (ovrMgr) ovrMgr.shouldBoundaryVisibilityBeSuppressed = false;
            activeGripHand = 0;
            ResetGrabBarDrag();
            var mgr = _playerManager ? _playerManager : ABPlayer.PlayerApp.GetVideoPlayerManager();
            if (mgr) mgr.PreferFlatPreviewForCurrentFeed = false;
            flatModeParentUI.SetActive(false);
            if (panoModeParentUI) panoModeParentUI.SetActive(true);
            if (loadingParentUI) loadingParentUI.SetActive(true);
            if (group) group.alpha = 0f;
            EnsurePanoGrabBar();
            SyncPlayButtonIcon();
            RefreshPanoFormatLabel();
            RefreshPartSwitcher();
            _vulkanPlugin.EnablePanoMode();
            _vulkanPlugin.AlignPanoToGaze(centerEyeAnchor);
            chromeOrientation = _vulkanPlugin.PanoramaRotation;
            lastSyncedDomeRotation = _vulkanPlugin.PanoramaRotation;
            var top = ResolveTopBar();
            top?.SubtitleController?.ResetPanoAnchor();
            top?.DanmakuController?.ResetPanoAnchor();
            bool startVisible = !PlaybackControlsController.IsViewingInputLocked;
            shown = startVisible;
            ApplyChromeTransform();
            SetPanelVisible(startVisible, startVisible ? .5f : 0f, keepCurrentChromeAnchor: true);
            StartCoroutine(AlignOnEntry());
        }

        System.Collections.IEnumerator AlignOnEntry()
        {
            yield return null;
            if (!inPano || !centerEyeAnchor || !_vulkanPlugin) yield break;
            // App-level roll-free gaze alignment only — NEVER call OVRManager.display.RecenterPose().
            if (!IsDraggingPanorama)
            {
                _vulkanPlugin.AlignPanoToGaze(centerEyeAnchor);
                chromeOrientation = _vulkanPlugin.PanoramaRotation;
                lastSyncedDomeRotation = _vulkanPlugin.PanoramaRotation;
                ApplyChromeTransform();
            }
        }

        void Realign()
        {
            if (!inPano || !centerEyeAnchor || !_vulkanPlugin) return;
            _vulkanPlugin.AlignPanoToGaze(centerEyeAnchor);
            chromeOrientation = _vulkanPlugin.PanoramaRotation;
            lastSyncedDomeRotation = _vulkanPlugin.PanoramaRotation;
            var top = ResolveTopBar();
            top?.SubtitleController?.ResetPanoAnchor();
            top?.DanmakuController?.ResetPanoAnchor();
            ApplyChromeTransform();
        }

        void OnPanoramaOrientationChanged()
        {
            if (!inPano || !centerEyeAnchor || !_vulkanPlugin) return;
            Quaternion currentDome = _vulkanPlugin.PanoramaRotation;
            Vector3 oldFwd = lastSyncedDomeRotation * Vector3.forward;
            Vector3 newFwd = currentDome * Vector3.forward;
            if (oldFwd.sqrMagnitude > 1e-6f && newFwd.sqrMagnitude > 1e-6f)
            {
                Quaternion arc = Quaternion.FromToRotation(oldFwd.normalized, newFwd.normalized);
                chromeOrientation = MyVulkanSurfacePlugin.RollFreeRotation(arc * (chromeOrientation * Vector3.forward), chromeOrientation, 80f);
            }
            lastSyncedDomeRotation = currentDome;
            ApplyChromeTransform();
        }

        void ApplyChromeTransform()
        {
            if (!centerEyeAnchor) return;
            Vector3 eyePos = centerEyeAnchor.position;
            chromeAnchorPosition = eyePos;
            Vector3 fwd = chromeOrientation * Vector3.forward;
            Vector3 up = chromeOrientation * Vector3.up;
            Vector3 uiPos = eyePos + fwd * ChromeDistance - up * ChromeDrop;
            Vector3 toUi = uiPos - eyePos;
            Quaternion uiRot = toUi.sqrMagnitude > 1e-6f ? Quaternion.LookRotation(toUi, up) : chromeOrientation;
            if (panoModeParentUI) panoModeParentUI.transform.SetPositionAndRotation(uiPos, uiRot);
            if (panoGrabBarRoot)
            {
                Vector3 grabPos = uiPos - (uiRot * Vector3.up) * GrabBarDropBelowPanel - (uiRot * Vector3.forward) * 0.01f;
                panoGrabBarRoot.transform.SetPositionAndRotation(grabPos, uiRot);
            }
            if (loadingParentUI)
            {
                Vector3 loadPos = eyePos + fwd * LoadingDistance - up * LoadingDrop;
                Vector3 toLoad = loadPos - eyePos;
                loadingParentUI.transform.SetPositionAndRotation(loadPos, toLoad.sqrMagnitude > 1e-6f ? Quaternion.LookRotation(toLoad, up) : chromeOrientation);
            }
        }

        bool FormatPopupOpenOrHovered
        {
            get
            {
                var top = ResolveTopBar();
                return top && (
                    (top.FormatPopup && (top.FormatPopup.IsOpen || top.FormatPopup.IsHovered)) ||
                    (top.TonePopup && (top.TonePopup.IsOpen || top.TonePopup.IsHovered)) ||
                    (top.SubtitlePopup && (top.SubtitlePopup.IsOpen || top.SubtitlePopup.IsHovered)) ||
                    (top.DanmakuPopup && (top.DanmakuPopup.IsOpen || top.DanmakuPopup.IsHovered)) ||
                    (top.PartsPopup && (top.PartsPopup.IsOpen || top.PartsPopup.IsHovered))) ||
                    PlaybackControlsDockButton.Instance?.IsPopupOpen == true ||
                    PlaybackControlsDockButton.Instance?.IsHovered == true;
            }
        }
        bool PointingAtPanel
        {
            get
            {
                var top = ResolveTopBar();
                return (surface && (surface.State == InteractableState.Hover || surface.State == InteractableState.Select))
                    || grabBarHovered || grabBarDragging
                    || PlaybackControlsDockButton.Instance?.IsHovered == true
                    || (top && ((top.FormatPopup && top.FormatPopup.IsHovered) ||
                                (top.TonePopup && top.TonePopup.IsHovered) ||
                                (top.SubtitlePopup && top.SubtitlePopup.IsHovered) ||
                                (top.DanmakuPopup && top.DanmakuPopup.IsHovered) ||
                                (top.PartsPopup && top.PartsPopup.IsHovered)));
            }
        }

        bool GestureOverUI()
        {
            // A second hand hovering on the seek bar does not own this click.
            var ray = detector ? detector.ActiveGestureRay : null;
            return ray ? ray.HasInteractable || ray.HasCandidate : PointingAtPanel;
        }

        void RememberTarget()
        {
            pressedOnUI = inPano && GestureOverUI();
        }

        void OnClickOutside()
        {
            if (PlaybackControlsController.IsViewingInputLocked)
            {
                PlaybackControlsController.Instance?.NotifyLockedInputBlocked();
                return;
            }
            if (!inPano || pressedOnUI || GestureOverUI()) return;
            TogglePanoControls();
        }

        void TogglePanoControls()
        {
            if (PlaybackControlsController.IsViewingInputLocked) return;
            if (!inPano || isDraggingSlider || grabBarDragging || (detector && detector.IsSelectingUI)) return;
            var top = ResolveTopBar();
            if (top && top.CloseAdjustment()) return;
            SetPanelVisible(!shown, .3f);
        }

        internal void OnHandLockChanged(bool locked)
        {
            if (!inPano) return;
            if (locked)
            {
                activeGripHand = 0;
                ResetGrabBarDrag();
                grabBarHovered = false;
                UpdateGrabBarVisual();
                SetPanelVisible(false, 0.15f);
            }
        }

        void SyncPlayButtonIcon()
        {
            if (!playButtonImage || !_vulkanPlugin) return;
            Sprite sp = _vulkanPlugin.PlayIntent.Value ? pause_fill : play_fill;
            if (sp) playButtonImage.sprite = sp;
        }

        internal void SetPanelVisible(bool visible, float duration, bool keepCurrentChromeAnchor = false)
        {
            if (PlaybackControlsController.IsViewingInputLocked) visible = false;
            bool wasShown = shown;
            shown = visible;
            if (!visible)
            {
                CancelSliderInteraction();
                ResolveTopBar()?.CloseAllAdjustments();
                ResetGrabBarDrag();
                grabBarHovered = false;
                UpdateGrabBarVisual();
            }
            if (visible)
            {
                if (!keepCurrentChromeAnchor && !wasShown && centerEyeAnchor && _vulkanPlugin)
                {
                    chromeOrientation = MyVulkanSurfacePlugin.RollFreeRotation(centerEyeAnchor.forward, _vulkanPlugin.PanoramaRotation, 75f);
                    lastSyncedDomeRotation = _vulkanPlugin.PanoramaRotation;
                }
                ApplyChromeTransform();
                SyncPlayButtonIcon();
                RefreshPanoFormatLabel();
                RefreshPartSwitcher();
                if (panoGrabBarRoot) panoGrabBarRoot.SetActive(true);
            }
            if (surface) surface.enabled = visible;
            if (grabBarInteractable) grabBarInteractable.enabled = visible;
            if (leftControllerVisual) leftControllerVisual.SetActive(visible && savedLeft);
            if (rightControllerVisual) rightControllerVisual.SetActive(visible && savedRight);
            if (!group)
            {
                if (panoGrabBarRoot) panoGrabBarRoot.SetActive(inPano && visible);
                return;
            }
            group.interactable = group.blocksRaycasts = visible;
            if (grabBarCanvasGroup) grabBarCanvasGroup.interactable = grabBarCanvasGroup.blocksRaycasts = visible;
            float from = group.alpha;
            float grabFrom = grabBarCanvasGroup ? grabBarCanvasGroup.alpha : 0f;
            panelFade.Play(this, duration, t =>
            {
                float target = visible ? 1f : 0f;
                if (group) group.alpha = Mathf.Lerp(from, target, t);
                if (grabBarCanvasGroup) grabBarCanvasGroup.alpha = Mathf.Lerp(grabFrom, target, t);
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
                if (t >= 1f && visible && playButton && backButton && videoProgressSlider)
                {
                    var camera = Camera.main;
                    var bar = playButton.GetComponentInParent<SharedOVROverlayCanvas>();
                    bool quad = bar && bar.Overlay && bar.Overlay.isOverlayVisible && !bar.Overlay.hidden;
                    bool Included(Selectable item) => item.isActiveAndEnabled && item.IsInteractable() &&
                        (quad ? item.transform.IsChildOf(bar.transform)
                              : camera && (camera.cullingMask & (1 << item.gameObject.layer)) != 0);
                    Debug.Log($"[PicoVideo] panorama controls play={Included(playButton)} back={Included(backButton)} seek={Included(videoProgressSlider)} quad={quad}");
                }
#endif
                if (t >= 1f && !visible && panoGrabBarRoot) panoGrabBarRoot.SetActive(false);
            });
        }

        public bool TryExitPanoMode(bool preferFlatPreview = false)
        {
            if (!inPano) return false;
            ExitPanoMode(preferFlatPreview);
            return true;
        }

        public void ExitPanoMode() => ExitPanoMode(preferFlatPreview: false);

        public void ExitPanoMode(bool preferFlatPreview)
        {
            if (!inPano) return;
            inPano = false;
            chromeAnchorPosition = Vector3.zero;
            activeGripHand = 0;
            ResetGrabBarDrag();
            grabBarHovered = false;
            UpdateGrabBarVisual();
            CancelSliderInteraction();
            panelFade.Stop(this);
            panoToastFade.Stop(this);
            if (panoToastRoot) panoToastRoot.SetActive(false);
            var vm = ABPlayer.PlayerApp.GetViewModel();
            var mgr = _playerManager ? _playerManager : ABPlayer.PlayerApp.GetVideoPlayerManager();
            if (preferFlatPreview && mgr && vm != null && vm.CurrentView.Value != null && vm.CurrentView.Value.IsFeedStream)
                mgr.PreferFlatPreviewForCurrentFeed = true;
            if (panoModeParentUI) panoModeParentUI.SetActive(false);
            if (panoGrabBarRoot) panoGrabBarRoot.SetActive(false);
            if (loadingParentUI) loadingParentUI.SetActive(false);
            if (leftControllerVisual) leftControllerVisual.SetActive(savedLeft);
            if (rightControllerVisual) rightControllerVisual.SetActive(savedRight);
            if (flatModeParentUI && centerEyeAnchor && !preserveFreePose)
            {
                var flat = flatModeParentUI.transform;
                // Head motion can put a valid maximum-distance screen just beyond the limit.
                float dist = flatDistance >= ABPlayer.Interaction.ScreenSpatialLimits.MinDistance
                    ? ABPlayer.Interaction.ScreenSpatialLimits.ClampDistance(flatDistance, FixedVenueAdapter.EffectiveFreeScreenMaxDistance)
                    : ABPlayer.Interaction.ScreenSpatialLimits.DefaultDistance;
                var pos = ABPlayer.Interaction.ScreenSpatialLimits.ComputePlacementPosition(centerEyeAnchor, dist);
                flat.SetPositionAndRotation(pos, PlaceOnStart.FacingRotation(centerEyeAnchor, pos));
                if (flatScale.sqrMagnitude > 1e-4f) flat.localScale = flatScale;
            }
            if (flatModeParentUI) flatModeParentUI.SetActive(true);
            if (panoModeButtonTransform && _vulkanPlugin)
                panoModeButtonTransform.gameObject.SetActive(_vulkanPlugin.Projection != MyVulkanSurfacePlugin.VideoProjection.Flat);
            _vulkanPlugin.DisablePanoMode();
            if (preserveFreePose && FixedVenueAdapter.Current)
                FixedVenueAdapter.Current.OnEnvironmentPausedForPano(false);
            preserveFreePose = false;
            var ovrMgr = OVRManager.instance ? OVRManager.instance : FindFirstObjectByType<OVRManager>();
            if (ovrMgr) ovrMgr.shouldBoundaryVisibilityBeSuppressed = true;
        }

        public void OnPlayButtonClick()
        {
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
            Debug.Log("[PicoVideo] panorama play/pause clicked");
#endif
            var vpm = _playerManager ? _playerManager : ABPlayer.PlayerApp.GetVideoPlayerManager();
            if (vpm != null) vpm.TogglePlayPause();
        }

        public void OnSliderBeginInteract()
        {
            if (isDraggingSlider || _vulkanPlugin?.CanSeek != true) return;
            EndGestureSeekPreview(false);
            sliderReleasePending = false;
            isDraggingSlider = true;
            velocity = 0f;
            _vulkanPlugin?.StopSendingProgress(); _vulkanPlugin?.StopSendingTimeUpdate();
        }

        public void OnSliderEndInteract()
        {
            if (!isDraggingSlider) return;
            isDraggingSlider = false;
            if (videoProgressSlider != null && _vulkanPlugin != null)
            {
                float val = videoProgressSlider.value;
                if (_vulkanPlugin.HasPartialSeekCap && val > _vulkanPlugin.MaxSeekProgress)
                {
                    val = _vulkanPlugin.MaxSeekProgress;
                    videoProgressSlider.SetValueWithoutNotify(val);
                }
                progressTarget = val;
                _vulkanPlugin.SeekToPosition(progressTarget);
                _vulkanPlugin.StartSendingProgress(); _vulkanPlugin.StartSendingTimeUpdate();
            }
        }

        public void CancelSliderInteraction()
        {
            if (!isDraggingSlider) return;
            isDraggingSlider = false;
            RestoreNativeProgress();
            _vulkanPlugin?.StartSendingProgress();
            _vulkanPlugin?.StartSendingTimeUpdate();
        }

        public void SetSeekAvailable(bool available)
        {
            if (!available)
            {
                EndGestureSeekPreview(false);
                CancelSliderInteraction();
            }
            if (videoProgressSlider) videoProgressSlider.interactable = available;
        }

        internal void UpdateGestureSeekPreview(long baseMs, long targetMs, long durationMs)
        {
            if (!inPano || isDraggingSlider) return;
            if (durationMs > 0) totalDurationOfCurrentVideo = durationMs;
            if (!gestureSeekPreview)
            {
                nativePosMs = baseMs;
                nativeProgress = totalDurationOfCurrentVideo > 0
                    ? Mathf.Clamp01((float)((double)baseMs / totalDurationOfCurrentVideo))
                    : progressTarget;
                gestureSeekPreview = true;
            }
            if (videoProgressSlider && totalDurationOfCurrentVideo > 0)
            {
                float norm = Mathf.Clamp01((float)((double)targetMs / totalDurationOfCurrentVideo));
                progressTarget = norm;
                velocity = 0f;
                videoProgressSlider.SetValueWithoutNotify(norm);
            }
            if (currentTimeText != null)
                currentTimeText.text = VideoProgressController.FormatTimeMs(targetMs);
        }

        internal void EndGestureSeekPreview(bool committed)
        {
            if (!gestureSeekPreview) return;
            gestureSeekPreview = false;
            if (!committed && !isDraggingSlider) RestoreNativeProgress();
        }

        void RestoreNativeProgress()
        {
            progressTarget = nativeProgress;
            velocity = 0f;
            if (videoProgressSlider) videoProgressSlider.SetValueWithoutNotify(nativeProgress);
            if (currentTimeText != null)
                currentTimeText.text = VideoProgressController.FormatTimeMs(nativePosMs);
        }

        public void UpdateProgressFromNative(float normalizedProgress)
        {
            nativeProgress = Mathf.Clamp01(normalizedProgress);
            if (isDraggingSlider || gestureSeekPreview) return;
            progressTarget = nativeProgress;
            if (progressTarget == 0f && videoProgressSlider) { velocity = 0f; videoProgressSlider.SetValueWithoutNotify(0f); }
        }

        public void UpdateTimeDisplay(long currentMs, long durationMs)
        {
            nativePosMs = currentMs;
            if (durationMs > 0) totalDurationOfCurrentVideo = durationMs;
            if (!isDraggingSlider && !gestureSeekPreview && currentTimeText != null)
                currentTimeText.text = VideoProgressController.FormatTimeMs(currentMs);
            if (totalDurationText != null)
                totalDurationText.text = VideoProgressController.FormatTimeMs(totalDurationOfCurrentVideo);
        }
    }
}
