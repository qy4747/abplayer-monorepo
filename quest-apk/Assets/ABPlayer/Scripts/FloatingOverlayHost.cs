using System;
using System.Collections.Generic;
using Oculus.Interaction;
using Oculus.Interaction.Surfaces;
using UnityEngine;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;

namespace ABPlayer
{
    /// <summary>
    /// Centralized capture-layer allocation for Quest OVROverlay / Underlay canvases so simultaneously
    /// active compositor surfaces never capture one another's parked graphics.
    /// </summary>
    internal static class OverlayCaptureLayers
    {
        public const int SharedUI = 7;
        public const int PanoUI = 7;           // Active only while SharedUI (flatModeParentUI) is inactive.
        public const int Cursor = 8;
        public const int DetailDrawer = 9;
        public const int PlaybackPopover = 10; // Shared by mutually exclusive Format / Tone / Subtitle popups.
        public const int PanoGrabBar = 12;
        public const int SubtitleDisplay = 14;
        public const int PanoLoading = 15;
        public const int PanoToast = 16;
        public const int Pairing = 17;
#if ABPLAYER_PICO
        public const int CardHover = 21; // 17–19 are also used by the extra pointers, 20 by scenery.
        public const int Douyin = 25;
#endif
        // Layers 17, 18, 19 are dynamically claimed by CursorUnderlayRenderer for multi-cursor capture (i = 1, 2, 3).
        // Layer 20 is reserved for VirtualEnvironmentManager.EnvironmentRenderLayer.
        public const int LoungeComic = 22;
        public const int MusicLyrics = 23;
        public const int MusicControls = 24;
    }

    /// <summary>
    /// Shared Quest-safe 3-node floating frosted-glass overlay host (Collider + WorldSpace Canvas +
    /// PlayerOverlayCanvas Underlay -5 + PassthroughFrostedPanel) with unified Flat &amp; Pano anchoring.
    /// Eliminates duplicated overlay scaffolding across playback popups and future Wave 2/3 panels.
    /// </summary>
    internal sealed class FloatingOverlayHost : IDisposable
    {
        static readonly Dictionary<int, FloatingOverlayHost> ActiveByLayer = new();
#if ABPLAYER_PICO
        static readonly Dictionary<int, FloatingOverlayHost> WarmByLayer = new();
#endif
        readonly int captureLayer;
        readonly Transform uiParent;
        readonly RectTransform barCanvas;
        readonly TopBarPanelView topBar;
        readonly Tween openFade = new();
        MonoBehaviour lastOwner;
        Transform anchorTarget;
        bool anchorAbove;
        bool hovered;
        Vector2 panelSize;

        public Transform Root { get; }
        public RectTransform Front { get; }
        public BoxCollider HitCollider { get; }
        public RayInteractable RayInteractable { get; }
        public CanvasGroup FrontAlpha { get; }
        public PlayerOverlayCanvas Overlay { get; }
        public bool IsOpen => Root && Root.gameObject.activeInHierarchy;
        public bool IsHovered => IsOpen && hovered;

        public FloatingOverlayHost(
            string rootName,
            string frontName,
            Vector2 initialSize,
            Vector2 fixedTextureSize,
            int sortingOrderOffset,
            int captureLayer,
            CatalogAppearance style,
            Transform sharedUiParent,
            TopBarPanelView owner,
            int compositionDepth = -5,
            int maxTextureSize = 1536,
            bool withFrostedBackground = true)
        {
            this.captureLayer = captureLayer;
            panelSize = initialSize;
            topBar = owner;
            uiParent = sharedUiParent;
            barCanvas = uiParent ? uiParent.Find("TopBar/Canvas") as RectTransform : null;

            var rootGo = new GameObject(rootName);
            rootGo.layer = 0;
            Root = rootGo.transform;
            var pano = PlayerApp.GetPanoModeController();
            Transform commonRoot = pano && pano.flatModeParentUI ? pano.flatModeParentUI.transform.parent : null;
            Root.SetParent(commonRoot, false);
            Root.localScale = Vector3.one;
            rootGo.SetActive(false);

            var colliderGo = new GameObject("Collider");
            colliderGo.layer = 0;
            colliderGo.transform.SetParent(Root, false);
            colliderGo.transform.localScale = Vector3.one;
            HitCollider = colliderGo.AddComponent<BoxCollider>();
            HitCollider.size = new Vector3(initialSize.x * .001f, initialSize.y * .001f, .00001f);
            HitCollider.center = Vector3.zero;
            var colliderSurface = colliderGo.AddComponent<ColliderSurface>();
            colliderSurface.InjectAllColliderSurface(HitCollider);
            var selectPlane = colliderGo.AddComponent<PlaneSurface>();
            selectPlane.Facing = PlaneSurface.NormalFacing.Backward;
            selectPlane.DoubleSided = true;

            Front = Rect(Root, frontName);
            Front.gameObject.layer = 0;
            Front.sizeDelta = initialSize;
            Front.localScale = Vector3.one * .001f;
            Front.localPosition = Vector3.zero;
            Front.localRotation = Quaternion.identity;

            var barCanvasComp = barCanvas ? barCanvas.GetComponent<Canvas>() : null;
            var fc = Front.gameObject.AddComponent<Canvas>();
            fc.renderMode = RenderMode.WorldSpace;
            fc.worldCamera = null;
            fc.sortingOrder = (barCanvasComp ? barCanvasComp.sortingOrder : 0) + sortingOrderOffset;
            Front.gameObject.AddComponent<CanvasScaler>();
            Front.gameObject.AddComponent<GraphicRaycaster>();
            FrontAlpha = Front.gameObject.AddComponent<CanvasGroup>();

            var pointable = rootGo.AddComponent<PointableCanvas>();
            pointable.InjectAllPointableCanvas(fc);
            RayInteractable = rootGo.AddComponent<RayInteractable>();
            RayInteractable.InjectAllRayInteractable(colliderSurface);
            RayInteractable.InjectOptionalSelectSurface(selectPlane);
            RayInteractable.InjectOptionalPointableElement(pointable);
            RayInteractable.WhenStateChanged += OnRayStateChanged;

            Overlay = Front.gameObject.AddComponent<PlayerOverlayCanvas>();
            Overlay._overlayEnabled = true;
#if ABPLAYER_PICO
            // Keep at most one recently used PlaybackPopover OpenXR swapchain warm per capture
            // layer so reopening Environment picker / Tone popup avoids PICO_CreateLayer +
            // 118-256ms compositor jank without accumulating idle popup VRAM.
            Overlay.releaseOnDisable = captureLayer != OverlayCaptureLayers.PlaybackPopover;
#else
            Overlay.releaseOnDisable = true;
#endif
            Overlay.maxTextureSize = maxTextureSize;
            Overlay.renderInterval = 1;
            Overlay.layer = 5;
            Overlay.captureLayerOverride = captureLayer;
            if (fixedTextureSize.x > 0f && fixedTextureSize.y > 0f)
                Overlay.SetFixedTextureBounds(fixedTextureSize);
            Overlay.SetComposition(OVROverlay.OverlayType.Underlay, compositionDepth);

            if (withFrostedBackground)
            {
                var sharedBg = uiParent ? uiParent.Find("SharedBackgroundPanel") : null;
                var original = sharedBg ? sharedBg.GetComponent<PassthroughFrostedPanel>() : null;
                var baseImage = original ? original.GetComponentInChildren<Image>(true) : null;
                var face = Rect(Front, "Panel background");
                Stretch(face);
                Surface(face, baseImage ? baseImage.color : (style ? style.surface : new Color(.1f, .11f, .14f, .92f)), true, style ? style.panelSprite : null);
                if (original)
                {
                    var glass = Front.gameObject.AddComponent<PassthroughFrostedPanel>();
                    glass.frostedMaterialTemplate = original.frostedMaterialTemplate;
                    glass.gaussianBlurMaterialTemplate = original.gaussianBlurMaterialTemplate;
                    glass.windowHistoryMaterialTemplate = original.windowHistoryMaterialTemplate;
                    glass.gaussianBlurSigmaPixels = original.gaussianBlurSigmaPixels;
                }
            }
        }

        public static Transform ResolveSharedUiParent(CatalogHomeView catalog, TopBarPanelView owner)
        {
            if (catalog && catalog.Presentation && catalog.Presentation.Shell)
            {
                var shared = catalog.Presentation.Shell.GetComponentInParent<SharedOVROverlayCanvas>();
                if (shared) return shared.transform;
            }
            if (owner)
            {
                var shared = owner.GetComponentInParent<SharedOVROverlayCanvas>();
                if (shared) return shared.transform;
            }
            var common = ABPlayer.Interaction.CommonData.GetUIParent();
            if (common) return common;
            var fallback = UnityEngine.Object.FindFirstObjectByType<SharedOVROverlayCanvas>(FindObjectsInactive.Include);
            return fallback ? fallback.transform : null;
        }

        public void SetSize(Vector2 size)
        {
            panelSize = size;
            if (Front) Front.sizeDelta = size;
            if (HitCollider) HitCollider.size = new Vector3(size.x * .001f, size.y * .001f, .00001f);
            if (Overlay) Overlay.SetFixedTextureBounds(size);
        }

        public void SetPose(Vector3 position, Quaternion rotation, float scale = 1f)
        {
            if (!Root) return;
            Root.SetPositionAndRotation(position, rotation);
            Root.localScale = Vector3.one * Mathf.Max(0.1f, scale);
            if (Front)
            {
                Front.localPosition = Vector3.zero;
                Front.localRotation = Quaternion.identity;
                Front.localScale = Vector3.one * .001f;
            }
        }

        public void ShowDirect()
        {
            if (!Root) return;
            if (FrontAlpha) FrontAlpha.alpha = 1f;
            if (!Root.gameObject.activeSelf) Root.gameObject.SetActive(true);
        }

        public void HideDirect()
        {
            if (!Root) return;
            hovered = false;
            if (Root.gameObject.activeSelf) Root.gameObject.SetActive(false);
        }

        public void SetRenderInterval(int interval)
        {
            if (Overlay) Overlay.renderInterval = Mathf.Max(1, interval);
        }

        public void Open(MonoBehaviour owner, MyVulkanSurfacePlugin player, Transform customAnchor = null, bool placeAbove = false)
        {
            if (!Root) return;
            if (ActiveByLayer.TryGetValue(captureLayer, out var peer) && peer != this && peer.IsOpen)
                peer.Close(peer.lastOwner ? peer.lastOwner : owner);
#if ABPLAYER_PICO
            if (captureLayer == OverlayCaptureLayers.PlaybackPopover)
            {
                if (WarmByLayer.TryGetValue(captureLayer, out var warmPeer) && warmPeer != this)
                    warmPeer.ReleaseOverlayResources();
                WarmByLayer[captureLayer] = this;
            }
#endif
            ActiveByLayer[captureLayer] = this;
            lastOwner = owner;
            anchorTarget = customAnchor;
            anchorAbove = placeAbove;
            PlaceAtAnchor(player);
            Root.gameObject.SetActive(true);
            if (FrontAlpha)
            {
                FrontAlpha.alpha = 0f;
                openFade.PlaySmooth(owner, 0.14f, t => { if (FrontAlpha) FrontAlpha.alpha = t; });
            }
            if (!customAnchor && !(player && player.IsPanoMode.Value))
                PlayerApp.GetUIController()?.PeekTopbar(true);
            if (topBar) topBar.RefreshHoverState();
        }

        public bool Close(MonoBehaviour owner)
        {
            if (ActiveByLayer.TryGetValue(captureLayer, out var active) && active == this)
                ActiveByLayer.Remove(captureLayer);
            if (!Root) return false;
            if (owner) openFade.Stop(owner);
            hovered = false;
            if (!Root.gameObject.activeSelf) return false;
            if (FrontAlpha) FrontAlpha.alpha = 1f;
            Root.gameObject.SetActive(false);
            if (topBar) topBar.RefreshHoverState();
            return true;
        }

        public void PlaceAtAnchor(MyVulkanSurfacePlugin player)
        {
            if (!Root) return;
            bool inPano = player && player.IsPanoMode.Value;
            Transform anchor = anchorTarget && anchorTarget.gameObject.activeInHierarchy ? anchorTarget : null;
            bool placeUp = anchor != null ? anchorAbove : inPano;
            if (!anchor)
            {
                if (inPano)
                {
                    var pano = PlayerApp.GetPanoModeController();
                    anchor = pano && pano.panoModeParentUI && pano.panoModeParentUI.activeInHierarchy
                        ? pano.panoModeParentUI.transform : null;
                    placeUp = true;
                }
                else
                {
                    anchor = barCanvas && barCanvas.gameObject.activeInHierarchy ? barCanvas : null;
                    placeUp = false;
                }
            }
            if (!anchor) return;

            float scale = inPano ? 1f : (uiParent ? Mathf.Max(.2f, uiParent.lossyScale.x) : 1f);
            var eye = !inPano ? ScreenCurvature.ResolveEyeTransform() : null;
            if (eye)
            {
                Vector3 toAnchor = anchor.position - eye.position;
                float anchorDist = toAnchor.magnitude;
                if (ScreenCurvatureRules.ResolveFarPopupPlacement(anchorDist, scale, out float popupDist, out float popupScale))
                {
                    Vector3 dir = anchorDist > 1e-4f ? toAnchor / anchorDist : eye.forward;
                    Vector3 pos = eye.position + dir * popupDist;
                    Root.SetPositionAndRotation(pos, PlaceOnStart.FacingRotation(eye, pos));
                    Root.localScale = Vector3.one * popupScale;
                    if (Front)
                    {
                        Front.localPosition = Vector3.zero;
                        Front.localRotation = Quaternion.identity;
                        Front.localScale = Vector3.one * .001f;
                    }
                    return;
                }
            }

            Root.localScale = Vector3.one * scale;
            float popupHalfH = panelSize.y * .0005f * scale;
            float gapMetres = 0.024f * scale;
            float forwardInset = 0.04f * scale;

            if (anchor is RectTransform rt)
            {
                float halfH = rt.rect.height * .5f;
                Vector3 edge = placeUp
                    ? rt.TransformPoint(new Vector3(0f, halfH, 0f))
                    : rt.TransformPoint(new Vector3(0f, -halfH, 0f));
                Root.rotation = rt.rotation;
                Root.position = placeUp
                    ? edge + rt.up * (gapMetres + popupHalfH) - rt.forward * forwardInset
                    : edge - rt.up * (gapMetres + popupHalfH) - rt.forward * forwardInset;
            }
            else
            {
                Root.rotation = anchor.rotation;
                float dir = placeUp ? 1f : -1f;
                float anchorHalfH = placeUp ? 0.21f : 0.14f;
                Root.position = anchor.position + anchor.up * (dir * (popupHalfH + anchorHalfH)) - anchor.forward * (0.06f * scale);
            }
            if (Front)
            {
                Front.localPosition = Vector3.zero;
                Front.localRotation = Quaternion.identity;
                Front.localScale = Vector3.one * .001f;
            }
        }

        void OnRayStateChanged(InteractableStateChangeArgs args)
        {
            hovered = args.NewState == InteractableState.Hover || args.NewState == InteractableState.Select;
            if (topBar) topBar.RefreshHoverState();
        }

#if ABPLAYER_PICO
        internal void ReleaseOverlayResources()
        {
            if (WarmByLayer.TryGetValue(captureLayer, out var warm) && warm == this)
                WarmByLayer.Remove(captureLayer);
            if (Overlay) Overlay.ReleaseOwnedResources();
        }

        internal static void ReleaseAllWarmLayers()
        {
            if (WarmByLayer.Count == 0) return;
            var entries = new List<KeyValuePair<int, FloatingOverlayHost>>(WarmByLayer);
            foreach (var entry in entries)
            {
                var host = entry.Value;
                if (host == null)
                {
                    WarmByLayer.Remove(entry.Key);
                    continue;
                }
                if (host.IsOpen) continue;
                WarmByLayer.Remove(entry.Key);
                if (host.Overlay) host.Overlay.ReleaseOwnedResources();
            }
        }
#endif

        public void Dispose()
        {
            if (ActiveByLayer.TryGetValue(captureLayer, out var active) && active == this)
                ActiveByLayer.Remove(captureLayer);
#if ABPLAYER_PICO
            if (WarmByLayer.TryGetValue(captureLayer, out var warm) && warm == this)
                WarmByLayer.Remove(captureLayer);
#endif
            if (RayInteractable) RayInteractable.WhenStateChanged -= OnRayStateChanged;
            if (Root) UnityEngine.Object.Destroy(Root.gameObject);
        }
    }
}
