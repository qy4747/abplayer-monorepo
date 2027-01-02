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
    /// Floating frosted-glass vinyl music dock bubble ("黑胶唱片 + 唱片") docked symmetrically to
    /// the RIGHT of the bottom move bar (PositionControllerBar) or seated transport bar, mirroring
    /// EnvironmentDockButton on the left. Shares the primary SharedOVROverlayCanvas (zero extra
    /// Quest OVROverlay slots) and opens LoungeMusicDrawer directly above it.
    /// </summary>
    public sealed class LoungeMusicDockButton : MonoBehaviour
    {
        // The first slot is shared by the library record and the in-video controls.
        // PositionControllerBar visible pill spans [-0.102m, +0.102m]; trim its right collider
        // to +0.120m so this bubble's hit box [+0.130m, +0.268m] stays 10mm strictly clear.
        public const float DockOffsetX = +0.199f;
        const float SeatedOffsetX = +0.412f;
        const float CanvasScale = 0.001f;
        const float CanvasWidthPx = 152f;
        const float CanvasHeightPx = 96f;
        const float HitWidthPx = 138f;
        const float HitHeightPx = 84f;
        const float BubbleWidthPx = 128f;
        const float BubbleHeightPx = 58f;
        const float HoverScale = 1.07f;
        const float PressScale = 0.95f;
        const float RightSizeClearanceGap = 0.012f;
        const float RightSizeMinVisibleArcLeft = -0.0475f;

        static LoungeMusicDockButton instance;
        public static LoungeMusicDockButton Instance => instance;

        UIController uiController;
        SharedOVROverlayCanvas sharedOverlay;
        Transform positionBarTransform;
        BoxCollider rightSizeCollider;
        Vector3 rightSizeOrigCenter;
        Vector3 rightSizeOrigSize;
        bool hasRightSizeOrigBounds;

        Canvas dotCanvas;
        CanvasGroup dotGroup;
        RectTransform hitRect;
        RectTransform visualPivot;
        RectTransform discSpinPivot;
        Image outerPlate;
        Image outerRim;
        Image statusDot;
        RawImage discArt;
        TMP_Text labelText;
        BoxCollider hitCollider;
        RayInteractable rayInteractable;
        LoungeMusicDrawer drawer;
        LoungeAudioController audioCtrl;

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
        public bool IsHovered => IsBubbleHovered || (drawer && drawer.IsHovered);
        public bool IsPopupOpen => drawer && drawer.IsOpen;
        public LoungeMusicDrawer Drawer => drawer;
        public BoxCollider HitCollider => hitCollider;
        public CanvasGroup Group => dotGroup;
        public RayInteractable Interactable => rayInteractable;

        internal static LoungeMusicDockButton EnsureCreated(UIController controller)
        {
            if (instance) return instance;
            if (!controller || !controller.PositionControllerTransform) return null;
            Transform parent = controller.PositionControllerTransform.parent;
            if (!parent) return null;

            var go = new GameObject("LoungeMusicDockDot");
            go.transform.SetParent(parent, false);
            var dock = go.AddComponent<LoungeMusicDockButton>();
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
            sharedOverlay = transform.parent ? transform.parent.GetComponentInParent<SharedOVROverlayCanvas>() : null;

            TrimDragBarRightCollider();
            CacheRightSizeCollider();
            BuildDotVisualsAndCollider();
            SyncPosition();

            var topBar = FindFirstObjectByType<TopBarPanelView>(FindObjectsInactive.Include);
            var catalog = CatalogHomeView.Instance;
            var style = catalog ? catalog.Style : CatalogAppearance.Active;
            Transform sharedUiParent = FloatingOverlayHost.ResolveSharedUiParent(catalog, topBar);

            var drawerGo = new GameObject("LoungeMusicDrawerHost");
            drawerGo.transform.SetParent(transform.parent, false);
            drawer = drawerGo.AddComponent<LoungeMusicDrawer>();
            drawer.Initialize(style, sharedUiParent, MyVulkanSurfacePlugin.Instance, topBar, transform);

            BindAudioController();

            if (uiController)
            {
                uiController.OnControllerPositionsUpdated -= SyncPosition;
                uiController.OnControllerPositionsUpdated += SyncPosition;
            }
            FixedVenueAdapter.SeatChanged += OnSeatChanged;
            RefreshVisualState();
        }

        void BindAudioController()
        {
            var next = LoungeAudioController.Ensure();
            if (audioCtrl == next) return;
            if (audioCtrl)
            {
                audioCtrl.StateChanged -= OnAudioChanged;
                audioCtrl.TrackChanged -= OnAudioChanged;
                audioCtrl.CoverChanged -= OnAudioChanged;
            }
            audioCtrl = next;
            if (audioCtrl)
            {
                audioCtrl.StateChanged += OnAudioChanged;
                audioCtrl.TrackChanged += OnAudioChanged;
                audioCtrl.CoverChanged += OnAudioChanged;
            }
        }

        void OnAudioChanged() => RefreshVisualState();

        void TrimDragBarRightCollider()
        {
            if (!positionBarTransform) return;
            var barBox = positionBarTransform.GetComponentInChildren<BoxCollider>(true);
            if (!barBox) return;
            float leftEdge = barBox.center.x - barBox.size.x * 0.5f;
            float currentRight = barBox.center.x + barBox.size.x * 0.5f;
            float rightLimit = 0.120f;
            if (currentRight > rightLimit && rightLimit - leftEdge > 0.15f)
            {
                float newWidth = rightLimit - leftEdge;
                barBox.size = new Vector3(newWidth, barBox.size.y, barBox.size.z);
                barBox.center = new Vector3(leftEdge + newWidth * 0.5f, barBox.center.y, barBox.center.z);
            }
        }

        void CacheRightSizeCollider()
        {
            if (hasRightSizeOrigBounds || !uiController || !uiController.SizeControllerTransform) return;
            rightSizeCollider = uiController.SizeControllerTransform.GetComponentInChildren<BoxCollider>(true);
            if (!rightSizeCollider) return;
            rightSizeOrigCenter = rightSizeCollider.center;
            rightSizeOrigSize = rightSizeCollider.size;
            hasRightSizeOrigBounds = true;
        }

        void SyncRightSizeColliderClearance(ref Vector3 first, ref Vector3 record, bool paired)
        {
            if (!hasRightSizeOrigBounds) CacheRightSizeCollider();
            if (!rightSizeCollider || !hasRightSizeOrigBounds) return;
            if (FixedVenueAdapter.IsSeated || !positionBarTransform || !hitCollider || !uiController || !uiController.SizeControllerTransform)
            {
                RestoreRightSizeCollider();
                return;
            }

            Transform rightTr = uiController.SizeControllerTransform;
            Transform colTr = rightSizeCollider.transform;
            float colScaleX = Mathf.Abs(rightTr.localScale.x * colTr.localScale.x);
            if (colScaleX < 1e-4f)
            {
                RestoreRightSizeCollider();
                return;
            }

            float hitHalf = hitCollider.size.x * 0.5f;
            float clearance = hitHalf + RightSizeClearanceGap;
            float colOriginParentX = rightTr.localPosition.x + colTr.localPosition.x * rightTr.localScale.x;
            float localMinLeft = (record.x + clearance - colOriginParentX) / colScaleX;

            float origLeft = rightSizeOrigCenter.x - rightSizeOrigSize.x * 0.5f;
            float origRight = rightSizeOrigCenter.x + rightSizeOrigSize.x * 0.5f;
            float maxLeft = Mathf.Max(origLeft, RightSizeMinVisibleArcLeft / colScaleX);
            if (localMinLeft > maxLeft + 1e-4f)
            {
                // Keep the resize handle usable between the two pills, or before both on narrow screens.
                float outside = colOriginParentX + origRight * colScaleX + clearance;
                float afterFirst = (first.x + clearance - colOriginParentX) / colScaleX;
                if (paired && afterFirst <= maxLeft + 1e-4f)
                {
                    record.x = outside;
                    localMinLeft = afterFirst;
                }
                else
                {
                    first.x = outside;
                    record.x = outside + (paired ? hitHalf + clearance : 0f);
                    float barRightParent = positionBarTransform.localPosition.x + 0.120f;
                    localMinLeft = (barRightParent + RightSizeClearanceGap - colOriginParentX) / colScaleX;
                }
            }

            float clampedLeft = Mathf.Clamp(localMinLeft, origLeft, maxLeft);
            if (clampedLeft > origLeft + 1e-4f)
            {
                float newWidth = Mathf.Max(0.05f, origRight - clampedLeft);
                rightSizeCollider.size = new Vector3(newWidth, rightSizeOrigSize.y, rightSizeOrigSize.z);
                rightSizeCollider.center = new Vector3(clampedLeft + newWidth * 0.5f, rightSizeOrigCenter.y, rightSizeOrigCenter.z);
            }
            else
            {
                RestoreRightSizeCollider();
            }
        }

        void RestoreRightSizeCollider()
        {
            if (!rightSizeCollider || !hasRightSizeOrigBounds) return;
            rightSizeCollider.size = rightSizeOrigSize;
            rightSizeCollider.center = rightSizeOrigCenter;
        }

        void BuildDotVisualsAndCollider()
        {
            var style = CatalogHomeView.Instance ? CatalogHomeView.Instance.Style : CatalogAppearance.Active;

            gameObject.layer = 0;
            dotGroup = gameObject.AddComponent<CanvasGroup>();
            dotGroup.alpha = 1f;
            dotGroup.interactable = true;
            dotGroup.blocksRaycasts = true;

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
            hitRect.anchorMin = hitRect.anchorMax = hitRect.pivot = new Vector2(0.5f, 0.5f);
            hitRect.sizeDelta = new Vector2(HitWidthPx, HitHeightPx);
            hitRect.anchoredPosition = Vector2.zero;
            var hitGraphic = Surface(hitRect, Color.clear, true, null);
            var button = AttachButton(hitRect, hitGraphic);
            button.onClick.AddListener(OnDotClicked);
            hitRect.gameObject.AddComponent<MusicDockPointerFeedback>().Bind(this);

            visualPivot = Rect(canvasRt, "BubblePivot");
            visualPivot.anchorMin = visualPivot.anchorMax = visualPivot.pivot = new Vector2(0.5f, 0.5f);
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

            // Mini spinning vinyl record icon on the left side of the capsule.
            const float discPx = 38f;
            discSpinPivot = Rect(visualPivot, "MiniVinyl");
            discSpinPivot.anchorMin = discSpinPivot.anchorMax = discSpinPivot.pivot = new Vector2(0.5f, 0.5f);
            discSpinPivot.sizeDelta = new Vector2(discPx, discPx);
            discSpinPivot.anchoredPosition = new Vector2(-36f, 0f);

            var vinylImg = discSpinPivot.gameObject.AddComponent<Image>();
            vinylImg.sprite = style ? style.circleSprite : null;
            vinylImg.color = new Color(0.06f, 0.07f, 0.09f, 0.98f);
            vinylImg.raycastTarget = false;

            var groove = Rect(discSpinPivot, "Groove");
            groove.anchorMin = groove.anchorMax = groove.pivot = new Vector2(0.5f, 0.5f);
            groove.anchoredPosition = Vector2.zero;
            groove.sizeDelta = new Vector2(discPx - 6f, discPx - 6f);
            var grooveImg = groove.gameObject.AddComponent<Image>();
            grooveImg.sprite = style ? style.circleSprite : null;
            grooveImg.color = new Color(1f, 1f, 1f, 0.14f);
            grooveImg.raycastTarget = false;

            var artMask = Rect(discSpinPivot, "ArtMask");
            artMask.anchorMin = artMask.anchorMax = artMask.pivot = new Vector2(0.5f, 0.5f);
            artMask.anchoredPosition = Vector2.zero;
            artMask.sizeDelta = new Vector2(22f, 22f);
            var maskImg = artMask.gameObject.AddComponent<Image>();
            maskImg.sprite = style ? style.circleSprite : null;
            maskImg.color = new Color(0.32f, 0.52f, 0.78f, 0.92f);
            maskImg.raycastTarget = false;
            var mask = artMask.gameObject.AddComponent<Mask>();
            mask.showMaskGraphic = true;

            var artRect = Rect(artMask, "Art");
            Stretch(artRect);
            discArt = artRect.gameObject.AddComponent<RawImage>();
            discArt.raycastTarget = false;
            discArt.enabled = false;

            var spindle = Rect(discSpinPivot, "Spindle");
            spindle.anchorMin = spindle.anchorMax = spindle.pivot = new Vector2(0.5f, 0.5f);
            spindle.anchoredPosition = Vector2.zero;
            spindle.sizeDelta = new Vector2(6f, 6f);
            var spindleImg = spindle.gameObject.AddComponent<Image>();
            spindleImg.sprite = style ? style.circleSprite : null;
            spindleImg.color = new Color(0.06f, 0.07f, 0.09f, 1f);
            spindleImg.raycastTarget = false;

            labelText = PanelText(visualPivot, "MusicLabel", "唱片", 21f, Color.white, center: true);
            labelText.fontStyle = FontStyles.Bold;
            labelText.alignment = TextAlignmentOptions.Center;
            labelText.raycastTarget = false;
            var labelRt = labelText.rectTransform;
            labelRt.anchorMin = labelRt.anchorMax = labelRt.pivot = new Vector2(0.5f, 0.5f);
            labelRt.sizeDelta = new Vector2(56f, 34f);
            labelRt.anchoredPosition = new Vector2(14f, 0f);

            var dotRect = Rect(visualPivot, "StatusDot");
            dotRect.anchorMin = dotRect.anchorMax = dotRect.pivot = new Vector2(0.5f, 0.5f);
            dotRect.sizeDelta = new Vector2(8f, 8f);
            dotRect.anchoredPosition = new Vector2(48f, 0f);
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
            drawer?.Toggle(transform);
            RefreshVisualState();
        }

        public bool ClosePopup()
        {
            bool closed = drawer && drawer.Close();
            if (closed) RefreshVisualState();
            return closed;
        }

        public void OpenDrawer()
        {
            if (IsInPanoMode()) return;
            drawer?.Open(transform);
            RefreshVisualState();
        }

        public void SyncPosition()
        {
            if (!positionBarTransform) return;
            var controls = PlaybackControlsDockButton.Instance;
            bool paired = controls && controls.NeedsDockSlot;
            Vector3 barPos = positionBarTransform.localPosition;
            Vector3 first = FixedVenueAdapter.IsSeated
                ? new Vector3(SeatedOffsetX, -.57f, barPos.z)
                : new Vector3(barPos.x + DockOffsetX, barPos.y, barPos.z);
            Vector3 record = first;
            if (paired) record.x += HitWidthPx * CanvasScale + RightSizeClearanceGap;
            SyncRightSizeColliderClearance(ref first, ref record, paired);
            if (paired) controls.transform.SetLocalPositionAndRotation(first, positionBarTransform.localRotation);
            transform.localPosition = record;
            transform.localRotation = positionBarTransform.localRotation;
            transform.localScale = Vector3.one;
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

        void OnSeatChanged()
        {
            SyncPosition();
            RefreshVisualState();
        }

        void RefreshVisualState()
        {
            bool hasSong = audioCtrl && audioCtrl.HasSong;
            bool playing = audioCtrl && audioCtrl.IsPlayingAudio;
            bool open = IsPopupOpen;
            lastPopupOpen = open;
            bool hoveredNow = IsBubbleHovered;
            bool pressedNow = IsBubblePressed;
            Color accent = new(0.52f, 0.80f, 1f, 1f);

            if (discArt)
            {
                var tex = audioCtrl ? audioCtrl.CoverTexture : null;
                discArt.texture = tex;
                discArt.enabled = tex != null;
            }
            if (labelText)
            {
                labelText.text = "唱片";
                labelText.color = new Color(0.97f, 0.98f, 1f, hoveredNow || open || playing ? 1f : 0.90f);
            }
            if (outerRim)
            {
                outerRim.color = open
                    ? new Color(accent.r, accent.g, accent.b, 0.96f)
                    : playing
                        ? new Color(accent.r, accent.g, accent.b, hoveredNow ? 0.96f : 0.78f)
                        : new Color(1f, 1f, 1f, hoveredNow ? 0.76f : 0.38f);
            }
            if (outerPlate)
            {
                Color plate = open
                    ? new Color(Mathf.Lerp(0.14f, accent.r, 0.28f), Mathf.Lerp(0.16f, accent.g, 0.28f), Mathf.Lerp(0.22f, accent.b, 0.28f), 0.90f)
                    : playing
                        ? new Color(Mathf.Lerp(0.11f, accent.r, hoveredNow ? 0.24f : 0.16f), Mathf.Lerp(0.13f, accent.g, hoveredNow ? 0.24f : 0.16f), Mathf.Lerp(0.18f, accent.b, hoveredNow ? 0.24f : 0.16f), hoveredNow ? 0.88f : 0.80f)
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
                statusDot.color = playing
                    ? new Color(0.42f, 0.92f, 0.68f, 1f)
                    : hasSong
                        ? new Color(accent.r, accent.g, accent.b, 0.85f)
                        : new Color(0.90f, 0.94f, 1f, hoveredNow ? 0.65f : 0.34f);
            }
        }

        void LateUpdate()
        {
            BindAudioController();
            bool inPano = IsInPanoMode();
            if (inPano && IsPopupOpen) ClosePopup();

            bool chromeVisible = !uiController || uiController.ChromeVisible;
            bool showBubble = !inPano && (chromeVisible || IsPopupOpen);
            float targetAlpha = showBubble ? 1f : 0f;
            float dt = Mathf.Min(Time.unscaledDeltaTime, 1f / 20f);
            currentAlpha = Mathf.MoveTowards(currentAlpha, targetAlpha, dt * 6.5f);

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
            if (openNow != lastPopupOpen || pressedNow != lastPressedVisual)
            {
                lastPopupOpen = openNow;
                lastPressedVisual = pressedNow;
                RefreshVisualState();
            }

            if (showBubble && audioCtrl && audioCtrl.State == 2 && discSpinPivot)
                discSpinPivot.Rotate(Vector3.forward, -36f * dt);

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
            RestoreRightSizeCollider();
            if (uiController) uiController.OnControllerPositionsUpdated -= SyncPosition;
            FixedVenueAdapter.SeatChanged -= OnSeatChanged;
            if (audioCtrl)
            {
                audioCtrl.StateChanged -= OnAudioChanged;
                audioCtrl.TrackChanged -= OnAudioChanged;
                audioCtrl.CoverChanged -= OnAudioChanged;
            }
            if (rayInteractable) rayInteractable.WhenStateChanged -= OnRayStateChanged;
            if (sharedOverlay && dotCanvas) sharedOverlay.UnregisterRuntimeCanvas(dotCanvas);
            if (drawer) Destroy(drawer.gameObject);
            if (instance == this) instance = null;
        }

        sealed class MusicDockPointerFeedback : MonoBehaviour,
            IPointerEnterHandler, IPointerExitHandler, IPointerDownHandler, IPointerUpHandler
        {
            LoungeMusicDockButton owner;
            public void Bind(LoungeMusicDockButton target) => owner = target;
            public void OnPointerEnter(PointerEventData _) => owner?.OnPointerHoverChanged(true);
            public void OnPointerExit(PointerEventData _) => owner?.OnPointerHoverChanged(false);
            public void OnPointerDown(PointerEventData _) => owner?.OnPointerPressedChanged(true);
            public void OnPointerUp(PointerEventData _) => owner?.OnPointerPressedChanged(false);
            void OnDisable() => owner?.OnPointerHoverChanged(false);
        }
    }
}
