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
    /// Floating frosted-glass environment switcher bubble ("图标 + 环境") docked cleanly to the
    /// left of the bottom move bar (PositionControllerBar) or seated transport bar. Shares the
    /// primary SharedOVROverlayCanvas (zero extra Quest OVROverlay slots) and opens
    /// EnvironmentPickerPopup directly above it.
    /// </summary>
    public sealed class EnvironmentDockButton : MonoBehaviour
    {
        // PositionControllerBar visible pill spans [-0.102m, +0.102m]; its collider is trimmed to [-0.120m, +0.245m].
        // Place the 128mm x 58mm floating bubble at -0.199m (hit box [-0.268m, -0.130m]):
        // 10mm strictly clear of the drag-bar collider, 34mm clear of the visible drag pill, and clear of
        // LeftSizeController even on 9:16 portrait video (-0.269m).
        public const float DockOffsetX = -0.199f;
        const float SeatedOffsetX = -0.412f; // FixedVenueTransport spans [-0.323m, +0.323m]; bubble hit ends at -0.343m.
        const float CanvasScale = 0.001f;
        const float CanvasWidthPx = 152f;
        const float CanvasHeightPx = 96f;
        const float HitWidthPx = 138f;       // 138mm x 84mm unified Collider / RectTransform / Graphic Raycast area
        const float HitHeightPx = 84f;
        const float BubbleWidthPx = 128f;    // 128mm x 58mm translucent floating capsule
        const float BubbleHeightPx = 58f;
        const float HoverScale = 1.07f;
        const float PressScale = 0.95f;
        const float LeftSizeClearanceGap = 0.012f;
        const float LeftSizeMinVisibleArcRight = 0.0475f; // 95mm visible corner arc diameter -> 47.5mm radius

        static EnvironmentDockButton instance;
        static Texture2D environmentIconTex;
        public static EnvironmentDockButton Instance => instance;

        UIController uiController;
        PositionController positionController;
        SharedOVROverlayCanvas sharedOverlay;
        Transform positionBarTransform;
        BoxCollider leftSizeCollider;
        Vector3 leftSizeOrigCenter;
        Vector3 leftSizeOrigSize;
        bool hasLeftSizeOrigBounds;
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
        EnvironmentPickerPopup popup;

        bool rayHovered;
        bool pointerHovered;
        bool pointerPressed;
        bool raySelected;
        bool lastPressedVisual;
        bool lastPopupOpen;
        bool initialized;
        float currentScale = 1f;
        float currentAlpha = 1f;
        float clickPulseUntil;

        bool IsBubbleHovered => rayHovered || pointerHovered;
        bool IsBubblePressed => pointerPressed || raySelected || Time.unscaledTime < clickPulseUntil;
        public bool IsHovered => IsBubbleHovered || (popup && popup.IsHovered);
        public bool IsPopupOpen => popup && popup.IsOpen;
        public EnvironmentPickerPopup Popup => popup;
        public BoxCollider HitCollider => hitCollider;
        public CanvasGroup Group => dotGroup;
        public RayInteractable Interactable => rayInteractable;
        public TMP_Text LabelText => labelText;
        public RawImage IconImage => iconImage;
        public RectTransform VisualRect => visualPivot;
        public RectTransform HitRect => hitRect;
        public Image OuterRim => outerRim;
        public Image OuterPlate => outerPlate;

        internal static EnvironmentDockButton EnsureCreated(UIController controller)
        {
            if (instance) return instance;
            if (!controller || !controller.PositionControllerTransform) return null;
            Transform parent = controller.PositionControllerTransform.parent;
            if (!parent) return null;

            var go = new GameObject("EnvironmentDockDot");
            go.transform.SetParent(parent, false);
            var dock = go.AddComponent<EnvironmentDockButton>();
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
            positionBarTransform = controller.PositionControllerTransform;
            positionController = FindFirstObjectByType<PositionController>(FindObjectsInactive.Include);
            sharedOverlay = transform.parent ? transform.parent.GetComponentInParent<SharedOVROverlayCanvas>() : null;

            TrimDragBarLeftCollider();
            CacheLeftSizeCollider();
            BuildDotVisualsAndCollider();
            SyncPosition();

            var topBar = FindFirstObjectByType<TopBarPanelView>(FindObjectsInactive.Include);
            var catalog = CatalogHomeView.Instance;
            var style = catalog ? catalog.Style : CatalogAppearance.Active;
            Transform sharedUiParent = FloatingOverlayHost.ResolveSharedUiParent(catalog, topBar);

            var popupGo = new GameObject("EnvironmentPickerPopupHost");
            popupGo.transform.SetParent(transform.parent, false);
            popup = popupGo.AddComponent<EnvironmentPickerPopup>();
            popup.Initialize(style, sharedUiParent, MyVulkanSurfacePlugin.Instance, topBar, transform);

            if (uiController)
            {
                uiController.OnControllerPositionsUpdated -= SyncPosition;
                uiController.OnControllerPositionsUpdated += SyncPosition;
            }
            VirtualEnvironmentManager.EnvironmentChanged += OnEnvironmentChanged;
            FixedVenueAdapter.SeatChanged += OnSeatChanged;
            RefreshVisualState();
        }

        /// <summary>
        /// PositionControllerBar's original invisible BoxCollider spans x in [-0.245m, +0.245m]
        /// while its visible pill only spans [-0.102m, +0.102m]. Trim the left invisible margin
        /// to -0.120m so the environment bubble at -0.199m has a clean, non-overlapping ray hit target.
        /// </summary>
        void TrimDragBarLeftCollider()
        {
            if (!positionBarTransform) return;
            var barBox = positionBarTransform.GetComponentInChildren<BoxCollider>(true);
            if (!barBox) return;
            float rightEdge = barBox.center.x + barBox.size.x * 0.5f;
            float leftLimit = -0.120f;
            float currentLeft = barBox.center.x - barBox.size.x * 0.5f;
            if (currentLeft < leftLimit && rightEdge > leftLimit + 0.15f)
            {
                float newWidth = rightEdge - leftLimit;
                barBox.size = new Vector3(newWidth, barBox.size.y, barBox.size.z);
                barBox.center = new Vector3(leftLimit + newWidth * 0.5f, barBox.center.y, barBox.center.z);
            }
        }

        void CacheLeftSizeCollider()
        {
            if (hasLeftSizeOrigBounds || !uiController || !uiController.LeftSizeControllerTransform) return;
            leftSizeCollider = uiController.LeftSizeControllerTransform.GetComponentInChildren<BoxCollider>(true);
            if (!leftSizeCollider) return;
            leftSizeOrigCenter = leftSizeCollider.center;
            leftSizeOrigSize = leftSizeCollider.size;
            hasLeftSizeOrigBounds = true;
        }

        /// <summary>
        /// SizeControllerLeftBar's BoxCollider spans +-0.15m around the corner while its visible
        /// arc has radius 0.0475m. On narrow portrait videos (9:16..9:20), dynamically clamp its
        /// right invisible padding to keep 12mm clear of the environment bubble without invading
        /// the visible arc, and restore the original bounds on widescreen or seated venues.
        /// </summary>
        void SyncLeftSizeColliderClearance()
        {
            if (!hasLeftSizeOrigBounds) CacheLeftSizeCollider();
            if (!leftSizeCollider || !hasLeftSizeOrigBounds) return;
            if (FixedVenueAdapter.IsSeated || !positionBarTransform || !hitCollider || !uiController || !uiController.LeftSizeControllerTransform)
            {
                RestoreLeftSizeCollider();
                return;
            }

            Transform leftTr = uiController.LeftSizeControllerTransform;
            Transform colTr = leftSizeCollider.transform;
            float colScaleX = Mathf.Abs(leftTr.localScale.x * colTr.localScale.x);
            if (colScaleX < 1e-4f)
            {
                RestoreLeftSizeCollider();
                return;
            }

            float hitHalf = hitCollider.size.x * 0.5f;
            float dockHitLeftParent = transform.localPosition.x - hitHalf;
            float maxRightParent = dockHitLeftParent - LeftSizeClearanceGap;
            float colOriginParentX = leftTr.localPosition.x + colTr.localPosition.x * leftTr.localScale.x;
            float localMaxRight = (maxRightParent - colOriginParentX) / colScaleX;

            float origLeft = leftSizeOrigCenter.x - leftSizeOrigSize.x * 0.5f;
            float origRight = leftSizeOrigCenter.x + leftSizeOrigSize.x * 0.5f;
            float minRight = Mathf.Min(origRight, LeftSizeMinVisibleArcRight / colScaleX);
            if (localMaxRight < minRight - 1e-4f)
            {
                float leftEdgeParent = colOriginParentX + origLeft * colScaleX;
                Vector3 pos = transform.localPosition;
                pos.x = leftEdgeParent - LeftSizeClearanceGap - hitHalf;
                transform.localPosition = pos;
                float barLeftParent = positionBarTransform.localPosition.x - 0.120f;
                float localBarMaxRight = (barLeftParent - LeftSizeClearanceGap - colOriginParentX) / colScaleX;
                float barClampedRight = Mathf.Clamp(localBarMaxRight, minRight, origRight);
                if (barClampedRight < origRight - 1e-4f)
                {
                    float newWidth = Mathf.Max(0.05f, barClampedRight - origLeft);
                    leftSizeCollider.size = new Vector3(newWidth, leftSizeOrigSize.y, leftSizeOrigSize.z);
                    leftSizeCollider.center = new Vector3(origLeft + newWidth * 0.5f, leftSizeOrigCenter.y, leftSizeOrigCenter.z);
                }
                else
                {
                    RestoreLeftSizeCollider();
                }
                return;
            }
            float clampedRight = Mathf.Clamp(localMaxRight, minRight, origRight);
            if (clampedRight < origRight - 1e-4f)
            {
                float newWidth = Mathf.Max(0.05f, clampedRight - origLeft);
                leftSizeCollider.size = new Vector3(newWidth, leftSizeOrigSize.y, leftSizeOrigSize.z);
                leftSizeCollider.center = new Vector3(origLeft + newWidth * 0.5f, leftSizeOrigCenter.y, leftSizeOrigCenter.z);
            }
            else
            {
                RestoreLeftSizeCollider();
            }
        }

        void RestoreLeftSizeCollider()
        {
            if (!leftSizeCollider || !hasLeftSizeOrigBounds) return;
            leftSizeCollider.size = leftSizeOrigSize;
            leftSizeCollider.center = leftSizeOrigCenter;
        }

        void BuildDotVisualsAndCollider()
        {
            gameObject.layer = 0;
            dotGroup = gameObject.AddComponent<CanvasGroup>();
            dotGroup.alpha = 1f;
            dotGroup.interactable = true;
            dotGroup.blocksRaycasts = true;

            // Independent raycast collider matching HitTarget RectTransform 1:1
            // (free screen: x in [-0.268m, -0.130m], strictly clear of drag bar >= -0.120m)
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

            // World-space canvas captured by SharedOVROverlayCanvas (0 extra OVROverlay slots)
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

            // Full-area transparent Graphic Raycast hit target matching BoxCollider 1:1,
            // kept stationary while visualPivot animates hover/press scale.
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

            // Luminous translucent outer rim
            var rimRect = Rect(visualPivot, "OuterRim");
            rimRect.anchorMin = rimRect.anchorMax = new Vector2(0.5f, 0.5f);
            rimRect.sizeDelta = new Vector2(BubbleWidthPx, BubbleHeightPx);
            outerRim = RoundedSurface(rimRect, new Color(1f, 1f, 1f, 0.38f), BubbleHeightPx * 0.5f, false);

            // Translucent dark-glass floating bubble surface
            var plateRect = Rect(visualPivot, "OuterPlate");
            plateRect.anchorMin = plateRect.anchorMax = new Vector2(0.5f, 0.5f);
            plateRect.sizeDelta = new Vector2(BubbleWidthPx - 4f, BubbleHeightPx - 4f);
            outerPlate = RoundedSurface(plateRect, new Color(0.11f, 0.13f, 0.18f, 0.74f), (BubbleHeightPx - 4f) * 0.5f, false);

            // Crisp monoline environment icon (circle horizon + peaks + celestial orb)
            var iconRect = Rect(visualPivot, "EnvIcon");
            iconRect.anchorMin = iconRect.anchorMax = new Vector2(0.5f, 0.5f);
            iconRect.pivot = new Vector2(0.5f, 0.5f);
            iconRect.sizeDelta = new Vector2(26f, 26f);
            iconRect.anchoredPosition = new Vector2(-36f, 0f);
            iconImage = iconRect.gameObject.AddComponent<RawImage>();
            iconImage.texture = EnvironmentIconTexture();
            iconImage.color = new Color(0.95f, 0.97f, 1f, 0.90f);
            iconImage.raycastTarget = false;

            // Clear bold "环境" label
            labelText = PanelText(visualPivot, "EnvLabel", "环境", 22f, Color.white, center: true);
            labelText.fontStyle = FontStyles.Bold;
            labelText.alignment = TextAlignmentOptions.Center;
            labelText.raycastTarget = false;
            var labelRt = labelText.rectTransform;
            labelRt.anchorMin = labelRt.anchorMax = new Vector2(0.5f, 0.5f);
            labelRt.pivot = new Vector2(0.5f, 0.5f);
            labelRt.sizeDelta = new Vector2(54f, 34f);
            labelRt.anchoredPosition = new Vector2(10f, 0f);

            // Active environment luminous status dot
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
            clickPulseUntil = Time.unscaledTime + 0.09f;
            Haptics.Click();
            popup?.Toggle(transform);
            RefreshVisualState();
        }

        public bool ClosePopup()
        {
            bool closed = popup && popup.Close();
            if (closed) RefreshVisualState();
            return closed;
        }

        public void OpenPopupFromExternal()
        {
            if (IsInPanoMode()) return;
            popup?.Open(transform);
            RefreshVisualState();
        }

        public void SyncPosition()
        {
            if (!positionBarTransform) return;
            Vector3 barPos = positionBarTransform.localPosition;
            transform.localPosition = FixedVenueAdapter.IsSeated ? new Vector3(SeatedOffsetX, -.57f, barPos.z)
                : new Vector3(barPos.x + DockOffsetX, barPos.y, barPos.z);
            transform.localRotation = positionBarTransform.localRotation;
            transform.localScale = Vector3.one;
            SyncLeftSizeColliderClearance();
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

        void OnEnvironmentChanged(VirtualEnvironmentDescriptor _) => RefreshVisualState();
        void OnSeatChanged()
        {
            SyncPosition();
            RefreshVisualState();
        }

        void RefreshVisualState()
        {
            var mgr = VirtualEnvironmentManager.Instance;
            var desc = mgr ? mgr.TargetDescriptor : null;
            bool inVirtual = desc && !desc.isPassthrough;
            bool inFixedVenue = FixedVenueAdapter.IsSeated || VirtualEnvironmentManager.IsFixedVenueDescriptor(desc);
            bool open = IsPopupOpen;
            lastPopupOpen = open;
            bool hoveredNow = IsBubbleHovered;
            bool pressedNow = IsBubblePressed;
            Color accent = desc ? desc.accentColor : new Color(0.90f, 0.94f, 1f, 1f);

            if (outerRim)
            {
                outerRim.color = open
                    ? new Color(accent.r, accent.g, accent.b, 0.96f)
                    : inFixedVenue
                        ? new Color(accent.r, accent.g, accent.b, hoveredNow ? 0.98f : 0.84f)
                        : inVirtual
                            ? new Color(accent.r, accent.g, accent.b, hoveredNow ? 0.92f : 0.72f)
                            : new Color(1f, 1f, 1f, hoveredNow ? 0.76f : 0.38f);
            }
            if (outerPlate)
            {
                Color plateColor;
                if (open)
                {
                    plateColor = new Color(
                        Mathf.Lerp(0.14f, accent.r, 0.28f),
                        Mathf.Lerp(0.16f, accent.g, 0.28f),
                        Mathf.Lerp(0.22f, accent.b, 0.28f),
                        0.90f);
                }
                else if (inFixedVenue)
                {
                    float tint = hoveredNow ? 0.28f : 0.20f;
                    plateColor = new Color(
                        Mathf.Lerp(0.11f, accent.r, tint),
                        Mathf.Lerp(0.13f, accent.g, tint),
                        Mathf.Lerp(0.18f, accent.b, tint),
                        hoveredNow ? 0.90f : 0.84f);
                }
                else if (inVirtual)
                {
                    float tint = hoveredNow ? 0.24f : 0.16f;
                    plateColor = new Color(
                        Mathf.Lerp(0.12f, accent.r, tint),
                        Mathf.Lerp(0.14f, accent.g, tint),
                        Mathf.Lerp(0.19f, accent.b, tint),
                        hoveredNow ? 0.88f : 0.80f);
                }
                else
                {
                    plateColor = new Color(0.11f, 0.13f, 0.18f, hoveredNow ? 0.86f : 0.74f);
                }
                if (pressedNow)
                {
                    float a = plateColor.a;
                    plateColor = Color.Lerp(plateColor, Color.white, 0.10f);
                    plateColor.a = Mathf.Clamp01(a + 0.04f);
                }
                outerPlate.color = plateColor;
            }
            if (iconImage)
            {
                if (inVirtual || open)
                {
                    Color iconTint = Color.Lerp(Color.white, accent, inFixedVenue ? 0.62f : 0.52f);
                    iconTint.a = 1f;
                    iconImage.color = iconTint;
                }
                else
                {
                    iconImage.color = new Color(0.95f, 0.97f, 1f, hoveredNow ? 1f : 0.88f);
                }
            }
            if (labelText)
            {
                labelText.color = new Color(0.97f, 0.98f, 1f, hoveredNow || open || inVirtual ? 1f : 0.92f);
            }
            if (statusDot)
            {
                statusDot.color = inVirtual
                    ? new Color(accent.r, accent.g, accent.b, 1f)
                    : open
                        ? new Color(0.94f, 0.96f, 1f, 0.95f)
                        : new Color(0.90f, 0.94f, 1f, hoveredNow ? 0.65f : 0.34f);
            }
        }

        void LateUpdate()
        {
            bool inPano = IsInPanoMode();
            if (inPano && IsPopupOpen) ClosePopup();

            bool chromeVisible = !uiController || uiController.ScreenToolsVisible;
            bool showBubble = !inPano && (chromeVisible || IsPopupOpen);
            float targetAlpha = showBubble ? 1f : 0f;
            float dt = Mathf.Min(Time.unscaledDeltaTime, 1f / 20f);
            currentAlpha = Mathf.MoveTowards(currentAlpha, targetAlpha, dt * 6.5f);

            if (!showBubble && (rayHovered || pointerHovered || pointerPressed || raySelected))
            {
                rayHovered = false;
                pointerHovered = false;
                pointerPressed = false;
                raySelected = false;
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
            if (openNow != lastPopupOpen || pressedNow != lastPressedVisual)
            {
                lastPopupOpen = openNow;
                lastPressedVisual = pressedNow;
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
            RestoreLeftSizeCollider();
            if (uiController) uiController.OnControllerPositionsUpdated -= SyncPosition;
            VirtualEnvironmentManager.EnvironmentChanged -= OnEnvironmentChanged;
            FixedVenueAdapter.SeatChanged -= OnSeatChanged;
            if (rayInteractable) rayInteractable.WhenStateChanged -= OnRayStateChanged;
            if (sharedOverlay && dotCanvas) sharedOverlay.UnregisterRuntimeCanvas(dotCanvas);
            if (popup) Destroy(popup.gameObject);
            if (instance == this) instance = null;
        }

        static Texture2D EnvironmentIconTexture()
        {
            if (environmentIconTex) return environmentIconTex;
            const int S = 64;
            var pixels = new Color32[S * S];
            Vector2 center = new Vector2(32f, 32f);
            Vector2 sun = new Vector2(42.5f, 44.5f);
            Vector2 m0 = new Vector2(13f, 21f);
            Vector2 m1 = new Vector2(26f, 38f);
            Vector2 m2 = new Vector2(36f, 26f);
            Vector2 m3 = new Vector2(34f, 28.5f);
            Vector2 m4 = new Vector2(41.5f, 36f);
            Vector2 m5 = new Vector2(51f, 21f);
            Vector2 h0 = new Vector2(11.5f, 21f);
            Vector2 h1 = new Vector2(52.5f, 21f);

            for (int y = 0; y < S; y++)
            for (int x = 0; x < S; x++)
            {
                Vector2 p = new Vector2(x + 0.5f, y + 0.5f);
                float r = Vector2.Distance(p, center);
                float ring = Mathf.Abs(r - 23.5f);

                float alpha = Mathf.Clamp01(2.2f - ring);
                if (r <= 23.0f)
                {
                    float insideMask = Mathf.Clamp01(23.0f - r);
                    float dMount = Mathf.Min(
                        Mathf.Min(DistSeg(p, m0, m1), DistSeg(p, m1, m2)),
                        Mathf.Min(DistSeg(p, m3, m4), DistSeg(p, m4, m5)));
                    float dHoriz = DistSeg(p, h0, h1);
                    float strokeAlpha = Mathf.Clamp01(2.0f - Mathf.Min(dMount, dHoriz)) * insideMask;
                    float orbAlpha = Mathf.Clamp01(1.15f - (Vector2.Distance(p, sun) - 3.3f)) * insideMask;
                    alpha = Mathf.Max(alpha, Mathf.Max(strokeAlpha, orbAlpha));
                }
                pixels[y * S + x] = new Color32(255, 255, 255, (byte)Mathf.RoundToInt(alpha * 255f));
            }

            environmentIconTex = new Texture2D(S, S, TextureFormat.RGBA32, false)
            {
                name = "EnvironmentDockIcon",
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
                hideFlags = HideFlags.HideAndDontSave
            };
            environmentIconTex.SetPixels32(pixels);
            environmentIconTex.Apply(false, true);
            return environmentIconTex;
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
            EnvironmentDockButton owner;
            public void Bind(EnvironmentDockButton target) => owner = target;
            public void OnPointerEnter(PointerEventData _) => owner?.OnPointerHoverChanged(true);
            public void OnPointerExit(PointerEventData _) => owner?.OnPointerHoverChanged(false);
            public void OnPointerDown(PointerEventData _) => owner?.OnPointerPressedChanged(true);
            public void OnPointerUp(PointerEventData _) => owner?.OnPointerPressedChanged(false);
            void OnDisable() => owner?.OnPointerHoverChanged(false);
        }
    }
}
