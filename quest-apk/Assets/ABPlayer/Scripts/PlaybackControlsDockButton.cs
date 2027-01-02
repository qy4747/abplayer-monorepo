using Oculus.Interaction;
using Oculus.Interaction.Surfaces;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;

namespace ABPlayer
{
    /// <summary>
    /// Floating playback controls bubble ("控制") sharing the bottom row with the vinyl dock.
    /// Shares the primary SharedOVROverlayCanvas (zero extra Quest OVROverlay slots) and opens
    /// PlaybackControlsPopup directly above it.
    /// </summary>
    public sealed class PlaybackControlsDockButton : MonoBehaviour
    {
        const float CanvasScale = 0.001f;
        const float CanvasWidthPx = 152f;
        const float CanvasHeightPx = 80f;
        const float HitWidthPx = 138f;
        const float HitHeightPx = 64f;
        const float BubbleWidthPx = 128f;
        const float BubbleHeightPx = 52f;
        const float HoverScale = 1.07f;
        const float PressScale = 0.95f;

        static PlaybackControlsDockButton instance;
        static Texture2D controlsIconTex;
        public static PlaybackControlsDockButton Instance => instance;

        UIController uiController;
        SharedOVROverlayCanvas sharedOverlay;
        internal bool NeedsDockSlot { get; private set; }
        Canvas dotCanvas;
        CanvasGroup dotGroup;
        RectTransform hitRect;
        RectTransform visualPivot;
        Image outerPlate;
        Image outerRim;
        Image statusDot;
        RawImage iconImage;
        TMP_Text labelText;
        BoxCollider hitCollider;
        RayInteractable rayInteractable;
        PlaybackControlsPopup popup;

        bool rayHovered;
        bool pointerHovered;
        bool pointerPressed;
        bool raySelected;
        bool lastPressedVisual;
        bool lastPopupOpen;
        bool lastFeatureActive;
        bool initialized;
        float currentScale = 1f;
        float currentAlpha;
        float clickPulseUntil;

        bool IsBubbleHovered => rayHovered || pointerHovered;
        bool IsBubblePressed => pointerPressed || raySelected || Time.unscaledTime < clickPulseUntil;
        public bool IsHovered => IsBubbleHovered || (popup && popup.IsHovered);
        public bool IsPopupOpen => popup && popup.IsOpen;
        public PlaybackControlsPopup Popup => popup;

        internal static PlaybackControlsDockButton EnsureCreated(UIController controller)
        {
            if (instance) return instance;
            if (!controller || !controller.PositionControllerTransform) return null;
            Transform parent = controller.PositionControllerTransform.parent;
            if (!parent) return null;

            var go = new GameObject("PlaybackControlsDockDot");
            go.transform.SetParent(parent, false);
            var dock = go.AddComponent<PlaybackControlsDockButton>();
            dock.Initialize(controller);
            return dock;
        }

        void Awake()
        {
            if (instance && instance != this)
            {
                Destroy(gameObject);
                return;
            }
            instance = this;
        }

        internal void Initialize(UIController controller)
        {
            if (initialized) return;
            initialized = true;

            uiController = controller;
            sharedOverlay = transform.parent ? transform.parent.GetComponentInParent<SharedOVROverlayCanvas>() : null;

            BuildDotVisualsAndCollider();

            var topBar = FindFirstObjectByType<TopBarPanelView>(FindObjectsInactive.Include);
            var catalog = CatalogHomeView.Instance;
            var style = catalog ? catalog.Style : CatalogAppearance.Active;
            Transform sharedUiParent = FloatingOverlayHost.ResolveSharedUiParent(catalog, topBar);

            var popupGo = new GameObject("PlaybackControlsPopupHost");
            popupGo.transform.SetParent(transform.parent, false);
            popup = popupGo.AddComponent<PlaybackControlsPopup>();
            popup.Initialize(style, sharedUiParent, MyVulkanSurfacePlugin.Instance, topBar);

            FixedVenueAdapter.SeatChanged += RefreshVisualState;
            RefreshVisualState();
        }

        void BuildDotVisualsAndCollider()
        {
            gameObject.layer = 0;
            dotGroup = gameObject.AddComponent<CanvasGroup>();
            dotGroup.alpha = 0f;
            dotGroup.interactable = false;
            dotGroup.blocksRaycasts = false;

            var colliderGo = new GameObject("Collider");
            colliderGo.layer = 0;
            colliderGo.transform.SetParent(transform, false);
            hitCollider = colliderGo.AddComponent<BoxCollider>();
            hitCollider.size = new Vector3(HitWidthPx * CanvasScale, HitHeightPx * CanvasScale, 0.00001f);
            hitCollider.center = Vector3.zero;

            var colliderSurface = colliderGo.AddComponent<ColliderSurface>();
            colliderSurface.InjectAllColliderSurface(hitCollider);
            var selectPlane = colliderGo.AddComponent<PlaneSurface>();
            selectPlane.Facing = PlaneSurface.NormalFacing.Backward;
            selectPlane.DoubleSided = true;

            var canvasGo = new GameObject("Canvas", typeof(RectTransform));
            canvasGo.layer = 0;
            var canvasRt = (RectTransform)canvasGo.transform;
            canvasRt.SetParent(transform, false);
            canvasRt.localPosition = Vector3.zero;
            canvasRt.localRotation = Quaternion.identity;
            canvasRt.localScale = Vector3.one * CanvasScale;
            canvasRt.sizeDelta = new Vector2(CanvasWidthPx, CanvasHeightPx);

            dotCanvas = canvasGo.AddComponent<Canvas>();
            dotCanvas.renderMode = RenderMode.WorldSpace;
            dotCanvas.worldCamera = null;
            dotCanvas.sortingOrder = 10;
            canvasGo.AddComponent<CanvasScaler>();
            canvasGo.AddComponent<GraphicRaycaster>();

            hitRect = Rect(canvasRt, "HitTarget");
            hitRect.anchorMin = hitRect.anchorMax = new Vector2(0.5f, 0.5f);
            hitRect.pivot = new Vector2(0.5f, 0.5f);
            hitRect.sizeDelta = new Vector2(HitWidthPx, HitHeightPx);
            hitRect.anchoredPosition = Vector2.zero;
            var hitGraphic = Surface(hitRect, Color.clear, true, null);
            var button = AttachButton(hitRect, hitGraphic);
            button.onClick.AddListener(OnDotClicked);
            var pointerFeedback = hitRect.gameObject.AddComponent<DockPointerFeedback>();
            pointerFeedback.Bind(this);

            visualPivot = Rect(canvasRt, "BubblePivot");
            visualPivot.anchorMin = visualPivot.anchorMax = new Vector2(0.5f, 0.5f);
            visualPivot.pivot = new Vector2(0.5f, 0.5f);
            visualPivot.sizeDelta = new Vector2(BubbleWidthPx, BubbleHeightPx);
            visualPivot.anchoredPosition = Vector2.zero;

            var rimRect = Rect(visualPivot, "OuterRim");
            rimRect.anchorMin = rimRect.anchorMax = new Vector2(0.5f, 0.5f);
            rimRect.sizeDelta = new Vector2(BubbleWidthPx, BubbleHeightPx);
            outerRim = RoundedSurface(rimRect, new Color(1f, 1f, 1f, 0.38f), BubbleHeightPx * 0.5f, false);

            var plateRect = Rect(visualPivot, "OuterPlate");
            plateRect.anchorMin = plateRect.anchorMax = new Vector2(0.5f, 0.5f);
            plateRect.sizeDelta = new Vector2(BubbleWidthPx - 4f, BubbleHeightPx - 4f);
            outerPlate = RoundedSurface(plateRect, new Color(0.11f, 0.13f, 0.18f, 0.74f), (BubbleHeightPx - 4f) * 0.5f, false);

            var iconRect = Rect(visualPivot, "ControlsIcon");
            iconRect.anchorMin = iconRect.anchorMax = new Vector2(0.5f, 0.5f);
            iconRect.pivot = new Vector2(0.5f, 0.5f);
            iconRect.sizeDelta = new Vector2(24f, 24f);
            iconRect.anchoredPosition = new Vector2(-36f, 0f);
            iconImage = iconRect.gameObject.AddComponent<RawImage>();
            iconImage.texture = ControlsIconTexture();
            iconImage.color = new Color(0.95f, 0.97f, 1f, 0.90f);
            iconImage.raycastTarget = false;

            labelText = PanelText(visualPivot, "ControlsLabel", "控制", 21f, Color.white, center: true);
            labelText.fontStyle = FontStyles.Bold;
            labelText.alignment = TextAlignmentOptions.Center;
            labelText.raycastTarget = false;
            var labelRt = labelText.rectTransform;
            labelRt.anchorMin = labelRt.anchorMax = new Vector2(0.5f, 0.5f);
            labelRt.pivot = new Vector2(0.5f, 0.5f);
            labelRt.sizeDelta = new Vector2(54f, 32f);
            labelRt.anchoredPosition = new Vector2(10f, 0f);

            var dotRect = Rect(visualPivot, "StatusDot");
            dotRect.anchorMin = dotRect.anchorMax = new Vector2(0.5f, 0.5f);
            dotRect.pivot = new Vector2(0.5f, 0.5f);
            dotRect.sizeDelta = new Vector2(8f, 8f);
            dotRect.anchoredPosition = new Vector2(46f, 0f);
            statusDot = RoundedSurface(dotRect, new Color(0.90f, 0.94f, 1f, 0.34f), 4f, false);

            var pointable = gameObject.AddComponent<PointableCanvas>();
            pointable.InjectAllPointableCanvas(dotCanvas);
            rayInteractable = gameObject.AddComponent<RayInteractable>();
            rayInteractable.InjectAllRayInteractable(colliderSurface);
            rayInteractable.InjectOptionalSelectSurface(selectPlane);
            rayInteractable.InjectOptionalPointableElement(pointable);
            rayInteractable.WhenStateChanged += OnRayStateChanged;

            if (sharedOverlay) sharedOverlay.RegisterRuntimeCanvas(dotCanvas);
        }

        static bool IsInPanoMode()
        {
            var player = MyVulkanSurfacePlugin.Instance;
            return player && player.IsPanoMode != null && player.IsPanoMode.Value;
        }

        public void OnDotClicked()
        {
            if (IsInPanoMode()) return;
            if (PlaybackControlsController.Instance?.IsHandLocked == true) return;
            clickPulseUntil = Time.unscaledTime + 0.09f;
            Haptics.Click();
            popup?.Toggle(transform, placeAbove: true);
            RefreshVisualState();
        }

        public void TogglePopupForCurrentMode()
        {
            if (PlaybackControlsController.Instance?.IsHandLocked == true) return;
            bool inPano = IsInPanoMode();
            popup?.Toggle(inPano ? null : transform, placeAbove: true);
            RefreshVisualState();
        }

        public bool ClosePopup()
        {
            bool closed = popup && popup.Close();
            if (closed) RefreshVisualState();
            return closed;
        }

        void OnRayStateChanged(InteractableStateChangeArgs args)
        {
            bool wasHovered = IsBubbleHovered;
            rayHovered = args.NewState == InteractableState.Hover || args.NewState == InteractableState.Select;
            raySelected = args.NewState == InteractableState.Select;
            if (!wasHovered && IsBubbleHovered) Haptics.Hover();
            RefreshVisualState();
        }

        void OnPointerHoverChanged(bool entered)
        {
            bool wasHovered = IsBubbleHovered;
            pointerHovered = entered;
            if (!entered) pointerPressed = false;
            if (!wasHovered && IsBubbleHovered) Haptics.Hover();
            RefreshVisualState();
        }

        void OnPointerPressedChanged(bool down)
        {
            pointerPressed = down;
            RefreshVisualState();
        }

        void RefreshVisualState()
        {
            var ctrl = PlaybackControlsController.Instance;
            bool featureActive = ctrl != null &&
                                 ((ctrl.AbLoop != null && ctrl.AbLoop.Enabled && ctrl.AbLoop.IsValidRange) ||
                                  (ctrl.CurrentSeriesSkip != null && ctrl.CurrentSeriesSkip.IsConfigured) ||
                                  (ctrl.CurrentBookmarks != null && ctrl.CurrentBookmarks.Count > 0));
            bool open = IsPopupOpen;
            lastPopupOpen = open;
            lastFeatureActive = featureActive;
            bool hoveredNow = IsBubbleHovered;
            bool pressedNow = IsBubblePressed;
            Color accent = new Color(0.42f, 0.90f, 1.0f, 1f);

            if (outerRim)
            {
                outerRim.color = open
                    ? new Color(accent.r, accent.g, accent.b, 0.96f)
                    : featureActive
                        ? new Color(accent.r, accent.g, accent.b, hoveredNow ? 0.94f : 0.72f)
                        : new Color(1f, 1f, 1f, hoveredNow ? 0.76f : 0.38f);
            }
            if (outerPlate)
            {
                Color plate = open
                    ? new Color(0.14f, 0.22f, 0.28f, 0.90f)
                    : featureActive
                        ? new Color(0.11f, 0.17f, 0.22f, hoveredNow ? 0.88f : 0.80f)
                        : new Color(0.11f, 0.13f, 0.18f, hoveredNow ? 0.86f : 0.74f);
                if (pressedNow)
                {
                    float a = plate.a;
                    plate = Color.Lerp(plate, Color.white, 0.10f);
                    plate.a = Mathf.Clamp01(a + 0.04f);
                }
                outerPlate.color = plate;
            }
            if (statusDot)
            {
                statusDot.color = featureActive
                    ? new Color(0.42f, 0.95f, 0.76f, 1f)
                    : open
                        ? new Color(0.94f, 0.96f, 1f, 0.95f)
                        : new Color(0.90f, 0.94f, 1f, hoveredNow ? 0.65f : 0.34f);
            }
        }

        void LateUpdate()
        {
            bool inPano = IsInPanoMode();
            bool inVideoPlayback = uiController && uiController.InMediaView && !uiController.IsPhotoViewing && !uiController.IsComicViewing;
            bool handLocked = PlaybackControlsController.Instance?.IsHandLocked == true;

            if ((!inVideoPlayback || handLocked) && IsPopupOpen)
                ClosePopup();

            bool chromeVisible = !uiController || uiController.ChromeVisible;
            bool showBubble = inVideoPlayback && !inPano && !handLocked && (chromeVisible || IsPopupOpen);
            float targetAlpha = showBubble ? 1f : 0f;
            float dt = Mathf.Min(Time.unscaledDeltaTime, 1f / 20f);
            currentAlpha = Mathf.MoveTowards(currentAlpha, targetAlpha, dt * 6.5f);
            bool needsSlot = inVideoPlayback || currentAlpha > 0f;
            if (NeedsDockSlot != needsSlot)
            {
                NeedsDockSlot = needsSlot;
                LoungeMusicDockButton.Instance?.SyncPosition();
            }

            if (!showBubble && (rayHovered || pointerHovered || pointerPressed || raySelected))
            {
                rayHovered = pointerHovered = pointerPressed = raySelected = false;
                RefreshVisualState();
            }

            if (dotGroup)
            {
                if (dotGroup.alpha != currentAlpha) dotGroup.alpha = currentAlpha;
                if (dotGroup.interactable != showBubble) dotGroup.interactable = showBubble;
                if (dotGroup.blocksRaycasts != showBubble) dotGroup.blocksRaycasts = showBubble;
            }
            if (hitCollider && hitCollider.enabled != showBubble) hitCollider.enabled = showBubble;
            if (rayInteractable && rayInteractable.enabled != showBubble) rayInteractable.enabled = showBubble;

            bool openNow = IsPopupOpen;
            bool pressedNow = showBubble && IsBubblePressed;
            var ctrl = PlaybackControlsController.Instance;
            bool featureNow = ctrl != null &&
                              ((ctrl.AbLoop != null && ctrl.AbLoop.Enabled && ctrl.AbLoop.IsValidRange) ||
                               (ctrl.CurrentSeriesSkip != null && ctrl.CurrentSeriesSkip.IsConfigured) ||
                               (ctrl.CurrentBookmarks != null && ctrl.CurrentBookmarks.Count > 0));
            if (openNow != lastPopupOpen || pressedNow != lastPressedVisual || featureNow != lastFeatureActive)
            {
                lastPopupOpen = openNow;
                lastPressedVisual = pressedNow;
                lastFeatureActive = featureNow;
                RefreshVisualState();
            }

            float targetScale = !showBubble ? 1f
                : pressedNow ? PressScale
                : (IsBubbleHovered || openNow) ? HoverScale : 1f;
            float nextScale = Mathf.Abs(currentScale - targetScale) <= 0.0005f
                ? targetScale
                : Mathf.Lerp(currentScale, targetScale, 1f - Mathf.Exp(-dt * 20f));
            if (nextScale != currentScale)
            {
                currentScale = nextScale;
                if (visualPivot) visualPivot.localScale = Vector3.one * currentScale;
            }
        }

        void OnDestroy()
        {
            FixedVenueAdapter.SeatChanged -= RefreshVisualState;
            if (rayInteractable) rayInteractable.WhenStateChanged -= OnRayStateChanged;
            if (sharedOverlay && dotCanvas) sharedOverlay.UnregisterRuntimeCanvas(dotCanvas);
            if (popup) Destroy(popup.gameObject);
            if (instance == this) instance = null;
        }

        static Texture2D ControlsIconTexture()
        {
            if (controlsIconTex) return controlsIconTex;
            const int S = 64;
            var pixels = new Color32[S * S];
            float[] ys = new float[] { 46f, 32f, 18f };
            float[] knobs = new float[] { 24f, 42f, 28f };

            for (int y = 0; y < S; y++)
            for (int x = 0; x < S; x++)
            {
                Vector2 p = new Vector2(x + 0.5f, y + 0.5f);
                float alpha = 0f;
                for (int row = 0; row < 3; row++)
                {
                    float ry = ys[row];
                    float kx = knobs[row];
                    float dLine = DistSeg(p, new Vector2(12f, ry), new Vector2(52f, ry));
                    float dKnob = Mathf.Abs(Vector2.Distance(p, new Vector2(kx, ry)) - 5.2f);
                    float fillKnob = Vector2.Distance(p, new Vector2(kx, ry)) - 4.8f;
                    alpha = Mathf.Max(alpha, Mathf.Clamp01(2.0f - dLine));
                    alpha = Mathf.Max(alpha, Mathf.Clamp01(2.2f - dKnob));
                    alpha = Mathf.Max(alpha, Mathf.Clamp01(1.2f - fillKnob));
                }
                pixels[y * S + x] = new Color32(255, 255, 255, (byte)Mathf.RoundToInt(alpha * 255f));
            }

            controlsIconTex = new Texture2D(S, S, TextureFormat.RGBA32, false)
            {
                name = "PlaybackControlsDockIcon",
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
                hideFlags = HideFlags.HideAndDontSave
            };
            controlsIconTex.SetPixels32(pixels);
            controlsIconTex.Apply(false, true);
            return controlsIconTex;
        }

        static float DistSeg(Vector2 p, Vector2 a, Vector2 b)
        {
            Vector2 ab = b - a;
            float t = Mathf.Clamp01(Vector2.Dot(p - a, ab) / Mathf.Max(1e-5f, ab.sqrMagnitude));
            return Vector2.Distance(p, a + ab * t);
        }

        sealed class DockPointerFeedback : MonoBehaviour,
            IPointerEnterHandler, IPointerExitHandler, IPointerDownHandler, IPointerUpHandler
        {
            PlaybackControlsDockButton owner;
            public void Bind(PlaybackControlsDockButton target) => owner = target;
            public void OnPointerEnter(PointerEventData _) => owner?.OnPointerHoverChanged(true);
            public void OnPointerExit(PointerEventData _) => owner?.OnPointerHoverChanged(false);
            public void OnPointerDown(PointerEventData _) => owner?.OnPointerPressedChanged(true);
            public void OnPointerUp(PointerEventData _) => owner?.OnPointerPressedChanged(false);
            void OnDisable() => owner?.OnPointerHoverChanged(false);
        }
    }
}
