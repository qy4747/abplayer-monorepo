using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.XR;
using UnityEngine.Events;
using UnityEngine.UI;

namespace ABPlayer
{
    // UGUI rebuilds cover text, images and vertex colours. Scrolling, a parent Tween,
    // CanvasGroup fades and CrossFadeColor can move/recolour existing meshes without rebuilding.
    // Track those in panel coordinates so moving the entire panel never invalidates its texels.
    internal sealed class OverlayCanvasChanges
    {
        sealed class Watch
        {
            public Graphic graphic;
            public Matrix4x4 pose;
            public Color tint;
            public bool dirty, animated;
            readonly UnityAction invalidate;
            static readonly int Activity = Shader.PropertyToID("_Activity");

            public Watch() => invalidate = () => dirty = true;

            public void Bind(Graphic target)
            {
                if (graphic)
                {
                    graphic.UnregisterDirtyLayoutCallback(invalidate);
                    graphic.UnregisterDirtyVerticesCallback(invalidate);
                    graphic.UnregisterDirtyMaterialCallback(invalidate);
                }
                graphic = target;
                if (!target) return;
                target.RegisterDirtyLayoutCallback(invalidate);
                target.RegisterDirtyVerticesCallback(invalidate);
                target.RegisterDirtyMaterialCallback(invalidate);
                // TMP fallback submeshes spawned during CanvasUpdate.PreRender miss that frame's
                // ClipperRegistry.Cull pass; mark their parent RectMask2D dirty before the next capture.
                if (target is TMPro.TMP_SubMeshUI sub && sub.maskable) sub.RecalculateClipping();
                dirty = true;
            }

            public bool Sample(in Matrix4x4 worldToPanel, float panelTolScale)
            {
                var renderer = graphic.canvasRenderer;
                Color next = renderer.GetColor();
                next.a *= renderer.GetInheritedAlpha();
                bool changed = tint != next;
                tint = next;
                if (tint.a < .001f) return changed;
                if (dirty)
                {
                    dirty = false;
                    var mat = graphic.material;
                    animated = mat && mat.HasProperty(Activity) && mat.GetFloat(Activity) > 0f;
                    changed = true;
                }
                if (animated && !renderer.cull) return true;
                var relative = worldToPanel * graphic.rectTransform.localToWorldMatrix;
                Vector4 rc3 = relative.GetColumn(3), pc3 = pose.GetColumn(3);
                float posTolSq = Mathf.Max(1e-10f, (panelTolScale + pc3.x * pc3.x + pc3.y * pc3.y + pc3.z * pc3.z) * 1e-11f);
                float basisTolSq = Mathf.Max(1e-10f, (pose.GetColumn(0).sqrMagnitude + pose.GetColumn(1).sqrMagnitude) * 1e-10f);
                if (!changed && (rc3 - pc3).sqrMagnitude < posTolSq &&
                    (relative.GetColumn(0) - pose.GetColumn(0)).sqrMagnitude < basisTolSq &&
                    (relative.GetColumn(1) - pose.GetColumn(1)).sqrMagnitude < basisTolSq) return false;
                pose = relative;
                return true;
            }
        }

        readonly List<Watch> watches = new();
        int count;
        bool scrolling;
        Matrix4x4 worldToPanel;
        float panelTolScale = 1f;
        public float PanelTolScale => panelTolScale;
        public bool Dirty { get; private set; } = true;
#if UNITY_EDITOR || DEVELOPMENT_BUILD || ABPLAYER_FIELD_DEBUG
        public string LastDirtyGraphic { get; private set; }
#endif
        public void Invalidate(string source = null)
        {
            Dirty = true;
#if UNITY_EDITOR || DEVELOPMENT_BUILD || ABPLAYER_FIELD_DEBUG
            LastDirtyGraphic = string.IsNullOrEmpty(source) ? "invalidate" : source;
#endif
        }
        public void Consume()
        {
            Dirty = false;
#if UNITY_EDITOR || DEVELOPMENT_BUILD || ABPLAYER_FIELD_DEBUG
            LastDirtyGraphic = null;
#endif
        }
        public void Begin(Transform panel, bool gridMoved = false)
        {
            if (gridMoved || scrolling) Invalidate(gridMoved ? "grid_scroll" : "grid_settle");
            scrolling = gridMoved;
            if (!scrolling)
            {
                worldToPanel = panel.worldToLocalMatrix;
                Vector4 wp3 = worldToPanel.GetColumn(3);
                panelTolScale = 1f + wp3.x * wp3.x + wp3.y * wp3.y + wp3.z * wp3.z;
            }
            count = 0;
        }
        public void Observe(Graphic graphic)
        {
            if (count == watches.Count) watches.Add(new Watch());
            var watch = watches[count++];
            bool changed = false;
            if (watch.graphic != graphic)
            {
                watch.Bind(graphic);
                changed = true;
            }
            // A moving grid already requires a fresh capture. Keep new TMP masks
            // and callbacks bound, then sample poses and tints once motion stops.
            if (scrolling) return;
            if (watch.Sample(worldToPanel, panelTolScale)) changed = true;
            if (changed)
            {
                Dirty = true;
#if UNITY_EDITOR || DEVELOPMENT_BUILD || ABPLAYER_FIELD_DEBUG
                LastDirtyGraphic = graphic ? graphic.name : "null";
#endif
            }
        }
        public void End()
        {
            for (int i = count; i < watches.Count; ++i)
            {
                var watch = watches[i];
                if (ReferenceEquals(watch.graphic, null)) break;
                watch.Bind(null);
                Dirty = true;
#if UNITY_EDITOR || DEVELOPMENT_BUILD || ABPLAYER_FIELD_DEBUG
                LastDirtyGraphic = "removed";
#endif
            }
        }
        public void Clear() { count = 0; End(); Dirty = true; }
    }

    [DefaultExecutionOrder(110)]
    public class SharedOVROverlayCanvas : MonoBehaviour
    {
        public Canvas[] sourceCanvases;
        public Renderer[] sourceRenderers;
        public int captureLayer = 7;
        public int maskLayer = 5;
        public Vector2Int textureResolution = new Vector2Int(3072, 2304);
        public float boundsPadding = 0.025f;
        public int compositionDepth = -2;
        [SerializeField] Camera viewer;
        ABPlayer.ViewModel view;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
        internal Bounds LastBounds => bounds;
#endif
#if ABPLAYER_PICO && DEVELOPMENT_BUILD
        internal static bool PicoWorldReplay;
#endif
        internal bool DrawsInWorld
        {
            get
            {
#if ABPLAYER_PICO && UNITY_ANDROID && !UNITY_EDITOR
#if DEVELOPMENT_BUILD
                if (PicoWorldReplay) return true;
#endif
                // UiPlacement puts every UI quad above both the sphere and the eye projection,
                // so panorama popups, subtitles, loading and toasts stay on compositor quads too.
                return false;
#elif UNITY_ANDROID && !UNITY_EDITOR
                return false;
#else
                return viewer && view && view.CurrentView.Value?.IsPanelView == true;
#endif
            }
        }
        internal enum LayerFiltering { Default, Automatic, FourTap }
        [SerializeField] internal LayerFiltering filtering;

        internal int drawInterval = 1;
        internal int drawOffset;
        internal float curveRadius;
        internal OVROverlay.OverlayType placement = OVROverlay.OverlayType.Underlay;
        internal OVROverlay Overlay => overlay;
        internal static bool XrActive
        {
            get
            {
#if UNITY_ANDROID && !UNITY_EDITOR
                return XRSettings.isDeviceActive && OVRManager.isHmdPresent;
#else
                return false;
#endif
            }
        }

        private readonly List<GameObject> visuals = new List<GameObject>();
        private readonly List<Canvas> runtimeCanvases = new List<Canvas>();
        private readonly Dictionary<GameObject, int> parkedMap = new Dictionary<GameObject, int>();
        private readonly List<GameObject> unparkBuffer = new List<GameObject>();
        private readonly HashSet<GameObject> collected = new HashSet<GameObject>();
        private readonly List<Canvas> nestedCanvases = new List<Canvas>();
        private readonly Vector3[] corners = new Vector3[4];
        private static readonly List<SharedOVROverlayCanvas> active = new List<SharedOVROverlayCanvas>();
        private static Camera renderingEye;
        private static int savedEyeMask;
        private static int touchedBits;
        private static float savedNearClip;
        private static bool adjustedNearClip;
        private bool eyePass;
        private bool hasFrame;
#if ABPLAYER_PICO
        private bool frameFlipped;
        private int lateUpdatedFrame = -1;
#endif
        private bool forceImmediateRedraw;
        readonly OverlayCanvasChanges changes = new();
        internal bool alwaysRedraw;
        internal bool isCursorLayer;
        internal bool releaseResourcesOnDisable;
        readonly List<(Renderer renderer, Color tint, Matrix4x4 pose, Vector3 scale)> rendererStates = new();
        Vector3 capturedCenter;
        Vector2 capturedLocalExtent;
        Vector3 surfaceCenter;
        float lastQuadW, lastQuadH, lastQuadR;
        int requestedSamples;
        int lastRenderFrame = int.MinValue;
        private bool anyVisibleVisual;
        private bool loggedSubmission;
        private GameObject helpers;
        private Camera capture;
        private OVROverlay overlay;
        private MeshRenderer hole;
        private Mesh quad;
        private Material holeMaterial, fallbackMaterial;
        private Material venueHole, venueFallback;
        private bool checkedVenueShader;
        private RenderTexture texture;
        private RenderTexture multisampledCapture;
        private Bounds bounds;
        private bool hasBounds;
        Canvas libraryCanvas, toolbarCanvas, seekCanvas;
#if ABPLAYER_PICO
        float lastGridY;
#endif
        bool useLibraryCenter;
        Vector3 libraryCenter;

        internal void SetCatalogCanvases(Canvas library, Canvas toolbar, Canvas seek)
        {
            libraryCanvas=library; toolbarCanvas=toolbar; seekCanvas=seek;
        }
        internal void SetViewer(Camera cam) => viewer = cam;
        internal void RequestImmediateRedraw() => forceImmediateRedraw = true;
#if UNITY_EDITOR || DEVELOPMENT_BUILD || ABPLAYER_FIELD_DEBUG
        internal static long RenderCount { get; private set; }
        internal static long CursorRenderCount { get; private set; }
        internal static string LastUiDirtySource { get; private set; } = "";
        static readonly Dictionary<string, int> uiDirtyCounts = new();
        static void RecordUiDirtySource(string source)
        {
            string key = string.IsNullOrEmpty(source) ? "dirty" : source;
            LastUiDirtySource = key;
            uiDirtyCounts[key] = uiDirtyCounts.TryGetValue(key, out int n) ? n + 1 : 1;
        }
        internal static string ConsumeUiDirtySummary()
        {
            if (uiDirtyCounts.Count == 0) return "";
            var entries = new List<KeyValuePair<string, int>>(uiDirtyCounts);
            uiDirtyCounts.Clear();
            entries.Sort((a, b) => b.Value.CompareTo(a.Value));
            int limit = Mathf.Min(entries.Count, 5);
            var sb = new System.Text.StringBuilder(64);
            for (int i = 0; i < limit; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(entries[i].Key).Append(':').Append(entries[i].Value);
            }
            return sb.ToString();
        }
        internal static void RecordCurvedRender() => RenderCount++;
#endif
#if UNITY_EDITOR || DEVELOPMENT_BUILD
        internal static int ProbeMsaa = 0;
        internal bool previewCapture;
        internal RenderTexture CapturedUI => hasFrame ? texture : null;
        internal Camera CaptureCamera => capture;
        internal int CaptureSamples => capture && capture.targetTexture ? capture.targetTexture.antiAliasing : 0;
        internal void RenderSingleSampleReference(RenderTexture destination, RectInt? area = null)
        {
            var saved = capture.targetTexture;
            var projection = capture.projectionMatrix;
            MoveVisuals();
            try
            {
                capture.targetTexture = destination;
                if (area.HasValue)
                {
                    var box = area.Value;
                    var crop = Matrix4x4.identity;
                    crop.m00 = (float)texture.width / box.width;
                    crop.m11 = (float)texture.height / box.height;
                    crop.m03 = (texture.width - 2f * box.x - box.width) / box.width;
                    crop.m13 = (texture.height - 2f * box.y - box.height) / box.height;
                    capture.projectionMatrix = crop * projection;
                }
                capture.Render();
                RenderCount++;
            }
            finally { capture.targetTexture = saved; capture.ResetProjectionMatrix(); RestoreLayers(); }
        }
        internal Material SurfaceMaterial => holeMaterial;
        internal string LastEyePath { get; private set; } = "direct";
        internal int LastEyeFrame { get; private set; } = -1;
#endif

        internal bool Contains(Canvas canvas)
        {
            if (canvas == null) return false;
            if (sourceCanvases != null)
            {
                for (int i = 0; i < sourceCanvases.Length; i++)
                    if (sourceCanvases[i] == canvas) return true;
            }
            return runtimeCanvases.Contains(canvas);
        }

        internal void RegisterRuntimeCanvas(Canvas canvas)
        {
            if (canvas != null && !Contains(canvas))
                runtimeCanvases.Add(canvas);
        }

        internal void UnregisterRuntimeCanvas(Canvas canvas)
        {
            if (canvas != null)
                runtimeCanvases.Remove(canvas);
        }

        private void OnEnable()
        {
            if (active.Count == 0)
            {
                Camera.onPreCull += BeginEye;
                Camera.onPostRender += EndEye;
#if ABPLAYER_PICO
                Application.onBeforeRender += PresentPicoLayers;
#endif
            }
            active.Add(this);
        }

        private void Start()
        {
            if (viewer) view = ABPlayer.PlayerApp.GetViewModel();
        }

        private void OnDisable()
        {
            if (renderingEye != null) EndEye(renderingEye);
            active.Remove(this);
            if (active.Count == 0)
            {
                Camera.onPreCull -= BeginEye;
                Camera.onPostRender -= EndEye;
#if ABPLAYER_PICO
                Application.onBeforeRender -= PresentPicoLayers;
#endif
            }
            HideLayer();
            if (releaseResourcesOnDisable) ReleaseResources();
            changes.Clear();
        }

        private void HideLayer()
        {
            hasFrame = false;
            forceImmediateRedraw = false;
            lastRenderFrame = int.MinValue;
            capturedLocalExtent = Vector2.zero;
#if ABPLAYER_PICO
            lateUpdatedFrame = -1;
#endif
            if (parkedMap.Count > 0) RestoreLayers();
            if (overlay) overlay.hidden = true;
            if (hole) hole.enabled = false;
        }

        public static bool ShouldAllowDirtyRedraw(
            bool composite,
            int pixelCount,
            bool alwaysRedraw,
            int drawInterval,
            int drawOffset,
            int frameCount,
            int lastRenderFrame,
            bool headMoving)
        {
            // Keep dirty UI redraws at native refresh (90Hz) whenever drawInterval == 1 so list
            // scrolling never suffers 45Hz double-image ghosting, 15Hz stop-go jumps, or square-wave
            // Phase Sync mispredictions; suppress unnecessary dirtying at the event sources instead.
            return (frameCount + drawOffset) % Mathf.Max(1, drawInterval) == 0;
        }

        private void OnDestroy() => ReleaseResources();

#if ABPLAYER_PICO
        [BeforeRenderOrder(200)]
        private static void PresentPicoLayers()
        {
            var cam = Camera.main;
            if (!cam) return;
            // Registration order changes as panels, popups and cursors reopen.
            // Keep an already ordered list allocation-free and stable for ties.
            for (int i = 1; i < active.Count; i++)
            {
                var item = active[i];
                int depth = OVROverlay.LayerDepth(item.compositionDepth);
                int j = i;
                while (j > 0 && OVROverlay.LayerDepth(active[j - 1].compositionDepth) > depth)
                {
                    active[j] = active[j - 1];
                    j--;
                }
                if (j != i) active[j] = item;
            }
            foreach (var group in active) group.PresentPicoLayer(cam);
        }

        private void PresentPicoLayer(Camera cam)
        {
            // Unity XR fires onBeforeRender once in PreLateUpdate (before LateUpdate runs PositionLayer
            // and capture.Render) and again in PostLateUpdate before eye rendering. Only submit after
            // LateUpdate so UI quad pose/scale and video hole punch stay locked to the exact same frame.
            if (DrawsInWorld || !overlay || !hasFrame || overlay.hidden || lateUpdatedFrame != Time.frameCount) return;
            overlay.Present(cam);
            if (!overlay.isOverlayVisible && Parked) RestoreLayers();
        }
#endif

        private static void BeginEye(Camera cam)
        {
            if (renderingEye != null || !cam.stereoEnabled || cam.cameraType != CameraType.Game) return;
#if ABPLAYER_PICO
            PicoVideoLayer.SubmitActiveForCamera(cam);
#endif
            int hide = 0, show = 0;
            foreach (var group in active)
            {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
                group.LastEyeFrame = Time.frameCount;
                group.LastEyePath = group.DrawsInWorld ? "world-canvas" : "direct";
#endif
                if (group.DrawsInWorld || group.overlay == null || !group.hasFrame) continue;
#if ABPLAYER_PICO
                // Keep the real canvases on their ordinary Unity layers until the
                // runtime has actually accepted a drawable image. This also covers
                // runtimes which skip the per-eye camera callback altogether.
                group.PresentPicoLayer(cam);
                if (!group.overlay.isOverlayVisible) continue;
#endif
                bool submitted = group.CompositorDrawsEye(cam, group.overlay.isOverlayVisible && !group.overlay.hidden);
#if ABPLAYER_PICO
                // In the near-plane fallback, use the original canvas instead of
                // sampling pixels pre-flipped for the system compositor.
                if (!submitted && group.frameFlipped)
                {
                    group.RestoreLayers();
                    continue;
                }
#endif
                if (!submitted && group.hole == null) continue;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
                group.LastEyePath = submitted ? "compositor" : "captured-texture";
#endif
                if (!group.Parked) group.MoveVisuals();
                group.eyePass = true;
                hide |= 1 << group.captureLayer;
                if (group.ActivateEyeSurface(submitted))
                    show |= 1 << group.maskLayer;
            }
            if (hide == 0) return;
            adjustedNearClip = cam.nearClipPlane > 0.02f;
            if (adjustedNearClip)
            {
                savedNearClip = cam.nearClipPlane;
                cam.nearClipPlane = 0.02f;
            }
            renderingEye = cam;
            savedEyeMask = cam.cullingMask;
            touchedBits = hide | show;
            cam.cullingMask = (savedEyeMask & ~hide) | show;
        }

        // OpenXR quad/cylinder layers are single-sided per eye. Compare against the panel/cylinder
        // apex (surfaceCenter) rather than the cylinder origin (which can sit behind the viewer)
        // while keeping a 4 cm (> half-IPD) front clearance.
        private bool IsViewerInFrontOfQuad() =>
            !viewer || Vector3.Dot(viewer.transform.position - surfaceCenter, overlay.transform.forward) <= -0.04f;

        private bool CompositorDrawsEye(Camera eye, bool submitted) =>
            submitted && (!viewer || Vector3.Dot(eye.transform.position - surfaceCenter, overlay.transform.forward) <= -0.04f);

        private static void EndEye(Camera cam)
        {
            if (cam != renderingEye) return;
            for (int i = active.Count - 1; i >= 0; i--)
            {
                var group = active[i];
                if (!group.eyePass) continue;
                if (!group.Parked) group.RestoreLayers();
                if (group.hole != null) group.hole.enabled = false;
                group.eyePass = false;
            }
            cam.cullingMask = (cam.cullingMask & ~touchedBits) | (savedEyeMask & touchedBits);
            if (adjustedNearClip)
            {
                cam.nearClipPlane = savedNearClip;
                adjustedNearClip = false;
            }
            renderingEye = null;
        }

        internal static float LastFrameOverlayRenderMs;
        internal static int LastFrameOverlayRenderId;

        private void LateUpdate()
        {
            long overlaySw0 = System.Diagnostics.Stopwatch.GetTimestamp();
            bool native = XrActive;
#if ABPLAYER_PICO
            native &= OVRManager.CanSubmitLayers;
#endif
            bool composite = native && !DrawsInWorld;
            bool draw = composite;
            bool forcePreview = false;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            draw |= previewCapture;
            forcePreview = previewCapture;
#endif
            if (!draw || captureLayer < 0 || captureLayer > 31 || maskLayer < 0 || maskLayer > 31 || captureLayer == maskLayer)
            {
                HideLayer();
                return;
            }
            CollectVisuals();
            if (!hasBounds || visuals.Count == 0 || (!anyVisibleVisual && !forcePreview) || placement == OVROverlay.OverlayType.None)
            {
                HideLayer();
                return;
            }
            if (!EnsureResources()) { HideLayer(); return; }
            if (VirtualEnvironmentManager.ProtectUIFromScenery && !checkedVenueShader && holeMaterial)
                CreateVenueMaterials();
            bool poseChanged = PositionLayer();
            ParkVisuals();
            int pixelCount = texture ? texture.width * texture.height : 0;
            bool headMoving = composite && !alwaysRedraw && pixelCount >= 250_000 && PassthroughFrostedPanel.IsHeadMovingNow();
            bool intervalTick = ShouldAllowDirtyRedraw(
                composite, pixelCount, alwaysRedraw, drawInterval, drawOffset,
                Time.frameCount, lastRenderFrame, headMoving);
            bool redraw = !hasFrame || poseChanged || forceImmediateRedraw || ((alwaysRedraw || changes.Dirty) && intervalTick);
#if ABPLAYER_PICO
            bool flip = composite && PicoUiOrientation.FlipY;
            redraw |= frameFlipped != flip;
#endif
            if (redraw)
            {
#if UNITY_EDITOR || DEVELOPMENT_BUILD || ABPLAYER_FIELD_DEBUG
                if (!isCursorLayer)
                {
                    string dirtySource = !hasFrame ? "first"
                        : poseChanged ? "pose"
                        : forceImmediateRedraw ? "forced"
                        : alwaysRedraw ? "always"
                        : (changes.LastDirtyGraphic ?? "dirty");
                    RecordUiDirtySource(dirtySource);
                }
#endif
                forceImmediateRedraw = false;
                try
                {
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
                    var trace = FieldDebug.PicoFieldTrace.Current;
                    double start = trace != null ? Time.realtimeSinceStartupAsDouble : 0;
#endif
#if ABPLAYER_PICO
                    if (flip) PicoUiOrientation.RenderFlipped(capture);
                    else capture.Render();
#else
                    capture.Render();
#endif
#if UNITY_EDITOR || DEVELOPMENT_BUILD || ABPLAYER_FIELD_DEBUG
                    RenderCount++;
                    if (isCursorLayer || alwaysRedraw) CursorRenderCount++;
#endif
                    if (multisampledCapture)
                    {
#if ABPLAYER_PICO
                        // Resolve explicitly on PICO. BlitStereoHelper expects an eye pair here.
                        multisampledCapture.ResolveAntiAliasedSurface(texture);
#else
                        var prevActive = RenderTexture.active;
                        try
                        {
                            Graphics.Blit(multisampledCapture, texture);
                        }
                        finally
                        {
                            RenderTexture.active = prevActive;
                        }
#endif
                        multisampledCapture.DiscardContents(true, true);
                    }
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
                    trace?.Redraw(start, isCursorLayer || alwaysRedraw, poseChanged, texture.width, texture.height, this);
#endif
                    changes.Consume();
                    lastRenderFrame = Time.frameCount;
#if ABPLAYER_PICO
                    frameFlipped = flip;
#endif
                }
                catch
                {
                    RestoreLayers();
                    throw;
                }
                hasFrame = true;
            }
            // Leave UI on captureLayer while the compositor is active. Restoring Default
            // here lets Canvas.WillRenderCanvases bind the same meshes to the stereo eyes.
            if (!composite) RestoreLayers();
            // Keep the SDK's dynamic RenderTexture submission. Only the camera and MSAA
            // resolve are conditional; the layer must submit the latest pose on every eye frame.
#if ABPLAYER_PICO
            overlay.currentOverlayType = OVROverlay.UiPlacement(placement);
#else
            overlay.currentOverlayType = placement == OVROverlay.OverlayType.Underlay && hole == null
                ? OVROverlay.OverlayType.Overlay : placement;
            overlay.noDepthBufferTesting = overlay.currentOverlayType == OVROverlay.OverlayType.Underlay;
#endif
            overlay.compositionDepth = compositionDepth;
            overlay.hidden = !composite || !IsViewerInFrontOfQuad();
            if (composite && !overlay.enabled) overlay.enabled = true;
#if ABPLAYER_PICO
            lateUpdatedFrame = Time.frameCount;
#endif
            if (!loggedSubmission && overlay.isOverlayVisible)
            {
                loggedSubmission = true;
#if ABPLAYER_PICO
                Debug.Log($"[ABPlayerCanvas] Compositor visible: {name}, {texture.width}x{texture.height}, depth {compositionDepth}, canvases {sourceCanvases?.Length ?? 0}, PICO {overlay.currentOverlayType} order={OVROverlay.LayerDepth(compositionDepth)}", this);
#else
                Debug.Log($"[ABPlayerCanvas] Compositor visible: {name}, {texture.width}x{texture.height}, depth {compositionDepth}, canvases {sourceCanvases?.Length ?? 0}", this);
#endif
            }
            if (!isCursorLayer)
            {
                float ms = (float)((System.Diagnostics.Stopwatch.GetTimestamp() - overlaySw0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
                if (LastFrameOverlayRenderId != Time.frameCount) { LastFrameOverlayRenderId = Time.frameCount; LastFrameOverlayRenderMs = 0f; }
                LastFrameOverlayRenderMs += ms;
            }
        }

        private void CollectVisuals()
        {
            bool gridMoved = false;
#if ABPLAYER_PICO
            if (libraryCanvas && libraryCanvas.isActiveAndEnabled)
            {
                var home = CatalogHomeView.Instance;
                if (home && home.Grid && home.Grid.isActiveAndEnabled)
                {
                    float y = home.Offset;
                    gridMoved = lastGridY != y;
                    lastGridY = y;
                }
            }
#endif
            changes.Begin(transform, gridMoved);
            visuals.Clear();
            collected.Clear();
            hasBounds = false;
            anyVisibleVisual = false;
            bool floating=libraryCanvas && libraryCanvas.isActiveAndEnabled && toolbarCanvas && toolbarCanvas.isActiveAndEnabled;
            if (sourceCanvases != null)
            {
                foreach (var canvas in sourceCanvases)
                    CollectCanvasVisuals(canvas, floating);
            }
            for (int i = runtimeCanvases.Count - 1; i >= 0; i--)
            {
                var canvas = runtimeCanvases[i];
                if (!canvas) { runtimeCanvases.RemoveAt(i); continue; }
                CollectCanvasVisuals(canvas, floating);
            }
            int rendererCount = 0;
            if (sourceRenderers != null) foreach (var renderer in sourceRenderers)
            {
                if (renderer == null || !renderer.enabled || !renderer.gameObject.activeInHierarchy) continue;
                AddVisual(renderer.gameObject);
                if (!alwaysRedraw)
                {
                    var pose = transform.worldToLocalMatrix * renderer.localToWorldMatrix;
                    var scale = renderer.transform.lossyScale;
                    var tint = renderer is SpriteRenderer sprite ? sprite.color : Color.white;
                    if (rendererCount == rendererStates.Count) rendererStates.Add(default);
                    var old = rendererStates[rendererCount];
                    bool changed = old.renderer != renderer || old.tint != tint ||
                        (!isCursorLayer && RendererPoseChanged(in old.pose, in pose, changes.PanelTolScale));
                    if (changed)
                    {
                        changes.Invalidate(renderer.name);
                        rendererStates[rendererCount] = (renderer, tint, pose, scale);
                    }
                    rendererCount++;
                }
                if (!anyVisibleVisual)
                {
                    if (renderer is SpriteRenderer sr)
                    {
                        if (sr.color.a > 0.001f) anyVisibleVisual = true;
                    }
                    else
                    {
                        anyVisibleVisual = true;
                    }
                }
                Bounds b = renderer.localBounds;
                for (int i = 0; i < 8; i++)
                {
                    Vector3 corner = new Vector3((i & 1) == 0 ? b.min.x : b.max.x,
                        (i & 2) == 0 ? b.min.y : b.max.y, (i & 4) == 0 ? b.min.z : b.max.z);
                    IncludePoint(renderer.transform.TransformPoint(corner));
                }
            }
            if (rendererCount < rendererStates.Count)
            {
                changes.Invalidate("renderer_removed");
                rendererStates.RemoveRange(rendererCount, rendererStates.Count - rendererCount);
            }
            changes.End();
            useLibraryCenter=floating && hasBounds;
            if(floating)
            {
                libraryCenter=bounds.center;
                IncludeCanvas(toolbarCanvas);
                if(seekCanvas && seekCanvas.isActiveAndEnabled) IncludeCanvas(seekCanvas);
            }
        }

        void CollectCanvasVisuals(Canvas canvas, bool floating)
        {
            if (canvas == null || !canvas.isActiveAndEnabled) return;
            if (!floating || (canvas != toolbarCanvas && canvas != seekCanvas)) IncludeCanvas(canvas);
            canvas.GetComponentsInChildren(false, nestedCanvases);
            foreach (var nested in nestedCanvases)
            {
                if (!nested.isActiveAndEnabled) continue;
                AddVisual(nested.gameObject);
                var graphics = UnityEngine.UI.GraphicRegistry.GetGraphicsForCanvas(nested);
                for (int i = 0; i < graphics.Count; i++)
                {
                    var g = graphics[i];
                    if (!g || !g.isActiveAndEnabled) continue;
                    changes.Observe(g);
                    AddVisual(g.gameObject);
                    if (!anyVisibleVisual && g.color.a > 0.001f && g.canvasRenderer.GetInheritedAlpha() > 0.001f)
                        anyVisibleVisual = true;
                }
            }
        }

        void IncludeCanvas(Canvas canvas)
        {
            ((RectTransform)canvas.transform).GetWorldCorners(corners);
            for(int i=0;i<corners.Length;i++) IncludePoint(corners[i]);
        }

        private void AddVisual(GameObject go)
        {
            if (collected.Add(go)) visuals.Add(go);
        }

        private void IncludePoint(Vector3 world)
        {
            Vector3 local = transform.InverseTransformPoint(world);
            if (hasBounds) bounds.Encapsulate(local);
            else { bounds = new Bounds(local, Vector3.zero); hasBounds = true; }
        }

        private bool Parked => parkedMap.Count > 0;

        private void ParkVisuals()
        {
            // Diff against currently parked visuals so steady frames perform zero go.layer mutations.
            if (parkedMap.Count > 0)
            {
                unparkBuffer.Clear();
                foreach (var pair in parkedMap)
                {
                    if (pair.Key == null || !collected.Contains(pair.Key))
                    {
                        if (pair.Key != null && pair.Value >= 0) pair.Key.layer = pair.Value;
                        unparkBuffer.Add(pair.Key);
                    }
                }
                for (int i = 0; i < unparkBuffer.Count; i++)
                    parkedMap.Remove(unparkBuffer[i]);
                unparkBuffer.Clear();
            }
            for (int i = 0; i < visuals.Count; i++)
            {
                var go = visuals[i];
                if (go == null) continue;
                if (!parkedMap.ContainsKey(go))
                {
                    parkedMap[go] = go.layer;
                    go.layer = captureLayer;
                }
                else if (go.layer != captureLayer)
                {
                    go.layer = captureLayer;
                }
            }
        }

        private void MoveVisuals()
        {
            if (parkedMap.Count > 0) RestoreLayers();
            for (int i = 0; i < visuals.Count; i++)
            {
                var go = visuals[i];
                if (go == null) continue;
                parkedMap[go] = go.layer;
                go.layer = captureLayer;
            }
        }

        private void RestoreLayers()
        {
            foreach (var pair in parkedMap)
            {
                if (pair.Key != null && pair.Value >= 0) pair.Key.layer = pair.Value;
            }
            parkedMap.Clear();
        }

        static bool RendererPoseChanged(in Matrix4x4 prev, in Matrix4x4 next, float panelTolScale)
        {
            Vector4 nc3 = next.GetColumn(3), pc3 = prev.GetColumn(3);
            float posTolSq = Mathf.Max(1e-10f, (panelTolScale + pc3.x * pc3.x + pc3.y * pc3.y + pc3.z * pc3.z) * 1e-11f);
            if ((nc3 - pc3).sqrMagnitude >= posTolSq) return true;
            float basisTolSq = Mathf.Max(1e-10f, (prev.GetColumn(0).sqrMagnitude + prev.GetColumn(1).sqrMagnitude + prev.GetColumn(2).sqrMagnitude) * 1e-10f);
            return (next.GetColumn(0) - prev.GetColumn(0)).sqrMagnitude >= basisTolSq ||
                   (next.GetColumn(1) - prev.GetColumn(1)).sqrMagnitude >= basisTolSq ||
                   (next.GetColumn(2) - prev.GetColumn(2)).sqrMagnitude >= basisTolSq;
        }

        private bool PositionLayer()
        {
            Vector3 scale = transform.lossyScale;
            float sx = Mathf.Max(.00001f, Mathf.Abs(scale.x));
            float sy = Mathf.Max(.00001f, Mathf.Abs(scale.y));
            float sz = Mathf.Max(.00001f, Mathf.Abs(scale.z));
            float pad = isCursorLayer
                ? Mathf.Max(1e-4f, Mathf.Max(bounds.size.x, bounds.size.y) * 0.06f)
                : Mathf.Max(0f, boundsPadding);
            float aspect = (float)texture.width / texture.height;
            float scaleAspect = Mathf.Max(1e-5f, aspect * (sy / sx));
            float localWidth = bounds.size.x + pad * 2f;
            float localHeight = Mathf.Max(bounds.size.y + pad * 2f, Mathf.Max(localWidth / scaleAspect, 0.001f / sy));
            Vector2 localExtent = new Vector2(localHeight * scaleAspect, localHeight);
            var localCenter = bounds.center;
            if (useLibraryCenter)
            {
                // Keep the original texel grid while a toolbar fits in the unused margins
                // of the 4:3 render target. Move only if a visible edge would be clipped.
                float halfX = localExtent.x * 0.5f - pad;
                float halfY = localExtent.y * 0.5f - pad;
                localCenter.x = Mathf.Clamp(libraryCenter.x, bounds.max.x - halfX, bounds.min.x + halfX);
                localCenter.y = Mathf.Clamp(libraryCenter.y, bounds.max.y - halfY, bounds.min.y + halfY);
            }
            Vector3 center = transform.TransformPoint(localCenter);
            Quaternion rotation = transform.rotation;
            surfaceCenter = center;
            // The quad/cylinder, its mask and its texels stay in the panel's coordinate system.
            // The camera never pans a capture window across the text or the posters.
            helpers.transform.localScale = new Vector3(1f / sx, 1f / sy, 1f / sz);
            float height = localExtent.y * sy;
            Vector3 extent = new Vector3(localExtent.x * sx, height, 1f);
            // Pure translation, rotation, and uniform scale changes keep identical normalized local framing
            // inside the capture texture; update only the compositor layer extent & pose without re-rendering.
            float refSq = changes.PanelTolScale + localExtent.sqrMagnitude;
            float extentTolSq = Mathf.Max(1e-10f, refSq * 1e-10f);
            float centerTolSq = Mathf.Max(1e-10f, refSq * 1e-11f);
            bool changed = !isCursorLayer &&
                ((capturedLocalExtent - localExtent).sqrMagnitude > extentTolSq ||
                 (localCenter - capturedCenter).sqrMagnitude > centerTolSq);
            if (changed || !hasFrame)
            {
                capturedCenter = localCenter;
                capturedLocalExtent = localExtent;
            }

            float safeR = curveRadius > 0f && float.IsFinite(curveRadius)
                ? Mathf.Max(curveRadius, extent.x / (ScreenCurvatureRules.MaxHardCylinderArcDegrees * Mathf.Deg2Rad))
                : 0f;
            var desiredShape = safeR > 0f ? OVROverlay.OverlayShape.Cylinder : OVROverlay.OverlayShape.Quad;
            if (overlay.currentOverlayShape != desiredShape)
            {
                bool wasEnabled = overlay.enabled;
                if (wasEnabled) overlay.enabled = false;
                overlay.currentOverlayShape = desiredShape;
                if (wasEnabled) overlay.enabled = true;
            }

            if (safeR > 0f)
            {
                overlay.transform.SetPositionAndRotation(center - rotation * Vector3.forward * safeR, rotation);
                overlay.transform.localScale = new Vector3(extent.x, extent.y, safeR);
                if (hole != null)
                {
                    hole.transform.SetPositionAndRotation(center, rotation);
                    hole.transform.localScale = extent;
                    const float meshEps = 0.0005f;
                    if (quad != null && (Mathf.Abs(extent.x - lastQuadW) > meshEps ||
                        Mathf.Abs(extent.y - lastQuadH) > meshEps ||
                        Mathf.Abs(safeR - lastQuadR) > meshEps))
                    {
                        lastQuadW = extent.x;
                        lastQuadH = extent.y;
                        lastQuadR = safeR;
                        ScreenCurvatureMesh.BuildCurvedQuad(quad, extent.x, extent.y, safeR, extent);
                    }
                }
            }
            else
            {
                overlay.transform.SetPositionAndRotation(center, rotation);
                overlay.transform.localScale = extent;
                if (hole != null)
                {
                    hole.transform.SetPositionAndRotation(center, rotation);
                    hole.transform.localScale = extent;
                    if (quad != null && lastQuadR > 0f)
                    {
                        lastQuadW = lastQuadH = lastQuadR = 0f;
                        ScreenCurvatureMesh.BuildCurvedQuad(quad, 1f, 1f, 0f, Vector3.one);
                    }
                }
            }
            float slab = bounds.extents.z * Mathf.Abs(scale.z) + 0.05f;
            capture.transform.SetPositionAndRotation(center - transform.forward * (slab + 0.1f), rotation);
            capture.orthographicSize = height * 0.5f;
            capture.aspect = aspect;
            capture.nearClipPlane = 0.01f;
            capture.farClipPlane = 2f * slab + 0.2f;
            return changed;
        }

        private GameObject Child(string label)
        {
            var child = new GameObject(label) { hideFlags = HideFlags.DontSave };
            child.transform.SetParent(helpers.transform, false);
            return child;
        }

        private bool EnsureResources()
        {
            int max = Mathf.Max(2, SystemInfo.maxTextureSize);
            int width = Mathf.Clamp(textureResolution.x, 2, max), height = Mathf.Clamp(textureResolution.y, 2, max);
#if UNITY_ANDROID && !UNITY_EDITOR && !ABPLAYER_PICO
            int requested = 2;
#else
            int requested = 4;
#endif
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            if (ProbeMsaa == 2 || ProbeMsaa == 4) requested = ProbeMsaa;
#endif
            if (texture != null && texture.width == width && texture.height == height && texture.IsCreated() &&
                requestedSamples == requested && (!multisampledCapture || multisampledCapture.IsCreated())) return true;
            ReleaseResources();
            requestedSamples = requested;
            helpers = new GameObject(name + " compositor resources") { hideFlags = HideFlags.DontSave };
            helpers.transform.SetParent(transform, false);
            var descriptor = new RenderTextureDescriptor(width, height, RenderTextureFormat.ARGB32, 24)
                { sRGB = true, msaaSamples = requested };
#if UNITY_ANDROID && !UNITY_EDITOR
            // Keep both depth/stencil and MSAA attachments memoryless in Adreno GMEM so capture.Render()
            // resolves in-tile instead of flushing 56MB raw MSAA samples to DRAM via bindMS=true.
            descriptor.memoryless = RenderTextureMemoryless.Depth | RenderTextureMemoryless.MSAA;
#endif
            int samples = SystemInfo.GetRenderTextureSupportedMSAASampleCount(descriptor);
#if ABPLAYER_PICO && UNITY_ANDROID && !UNITY_EDITOR
            if (requested == 2 && samples < 2)
            {
                descriptor.msaaSamples = 4;
                samples = SystemInfo.GetRenderTextureSupportedMSAASampleCount(descriptor);
            }
            // PXR samples the resolved image via Blit in linear space. Resolve
            // while ending the render pass instead of storing a separate 4x MSAA
            // surface in DRAM and resolving it in a second pass on every redraw
            // (applies to both the main 4096x3072 UI canvas and floating popups).
            // The resolved colour must persist between dirty frames.
            if (samples > 1 && SystemInfo.graphicsDeviceType == GraphicsDeviceType.Vulkan &&
                QualitySettings.activeColorSpace == ColorSpace.Linear)
            {
                var tile = descriptor;
                tile.msaaSamples = samples;
                tile.bindMS = false;
                tile.memoryless = RenderTextureMemoryless.Depth | RenderTextureMemoryless.MSAA;
                texture = new RenderTexture(tile) { name = name + " UI", filterMode = FilterMode.Bilinear,
                    wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.DontSave };
                if (!texture.Create()) { Destroy(texture); texture = null; }
                else Debug.Log($"[ABPlayerCanvas] PICO in-pass resolve {width}x{height} MSAA={texture.antiAliasing}");
            }
#endif
            if (!texture && samples > 1)
            {
                descriptor.msaaSamples = samples;
#if ABPLAYER_PICO
                descriptor.memoryless = RenderTextureMemoryless.Depth;
                descriptor.bindMS = true;
#else
                descriptor.bindMS = false;
#endif
                multisampledCapture = new RenderTexture(descriptor)
                {
                    name = name + " UI multisample",
                    filterMode = FilterMode.Point,
                    wrapMode = TextureWrapMode.Clamp,
                    hideFlags = HideFlags.DontSave
                };
                if (!multisampledCapture.Create()) { Destroy(multisampledCapture); multisampledCapture = null; }
            }
            if (!texture)
            {
                texture = new RenderTexture(width, height, multisampledCapture ? 0 : 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB)
                    { name = name + " UI", filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.DontSave };
                if (!texture.Create()) { ReleaseResources(); return false; }
            }
            capture = Child("UI capture").AddComponent<Camera>();
            capture.enabled = false;
            capture.stereoTargetEye = StereoTargetEyeMask.None;
            capture.orthographic = true;
            capture.clearFlags = CameraClearFlags.SolidColor;
            capture.backgroundColor = Color.clear;
            capture.allowHDR = false;
            capture.allowMSAA = multisampledCapture != null || texture.antiAliasing > 1;
            capture.useOcclusionCulling = false;
            capture.cullingMask = 1 << captureLayer;
            capture.targetTexture = multisampledCapture ? multisampledCapture : texture;
            var layer = Child("UI composition layer");
            layer.SetActive(false);
            overlay = layer.AddComponent<OVROverlay>();
            overlay.enabled = false;
            overlay.hidden = true;
            overlay.isAlphaPremultiplied = true;
#if !ABPLAYER_PICO
            overlay.isDynamic = true;
            overlay.useAutomaticFiltering = filtering == LayerFiltering.Automatic || filtering == LayerFiltering.FourTap;
            overlay.useExpensiveSuperSample = false;
            overlay.currentOverlayShape = OVROverlay.OverlayShape.Quad;
#endif
            overlay.textures[0] = texture;
            overlay.textures[1] = null;
            layer.SetActive(true);
            CreateHoleMask();
            return true;
        }

        private void CreateHoleMask()
        {
#if ABPLAYER_PICO
            var shader = Resources.Load<Shader>("Shaders/ABPlayerVenueUI");
#else
            var settings = OVROverlayCanvasSettings.Instance;
            var shader = settings != null ? settings.GetShader(OVROverlayCanvas.DrawMode.Transparent) : null;
#endif
            if (shader == null || !shader.isSupported) return;
            var node = Child("UI alpha mask");
            node.layer = maskLayer;
            quad = new Mesh { name = "ABPlayer compositor quad", hideFlags = HideFlags.DontSave };
            quad.MarkDynamic();
            quad.vertices = new[] { new Vector3(-.5f,-.5f,0), new Vector3(-.5f,.5f,0), new Vector3(.5f,.5f,0), new Vector3(.5f,-.5f,0) };
            quad.uv = new[] { Vector2.zero, Vector2.up, Vector2.one, Vector2.right };
            quad.triangles = new[] { 0, 1, 2, 0, 2, 3 };
            quad.RecalculateBounds();
            node.AddComponent<MeshFilter>().sharedMesh = quad;
#if ABPLAYER_PICO
            holeMaterial = new Material(shader) { mainTexture = texture, hideFlags = HideFlags.DontSave };
            fallbackMaterial = new Material(holeMaterial) { hideFlags = HideFlags.DontSave };
            fallbackMaterial.SetInt("_ShowTexture", (int)BlendMode.One);
#else
            holeMaterial = new Material(shader) { mainTexture = texture, color = Color.black, hideFlags = HideFlags.DontSave };
#if !UNITY_2020_1_OR_NEWER
            holeMaterial.EnableKeyword("ALPHA_SQUARED");
#endif
            holeMaterial.SetInt("_AlphaWrite", (int)BlendMode.Zero);
            fallbackMaterial = new Material(holeMaterial) { color = Color.white, hideFlags = HideFlags.DontSave };
            fallbackMaterial.SetInt("_AlphaWrite", (int)BlendMode.One);
#endif
            if (isCursorLayer)
            {
                // Draw cursor alpha-hole after eye-buffer card hover halo (Queue Transparent+5 = 3005)
                // so the Underlay reticle and its outline always stay crisp on top of hover highlights.
                holeMaterial.renderQueue = 3010;
                fallbackMaterial.renderQueue = 3010;
            }
            hole = node.AddComponent<MeshRenderer>();
            hole.sharedMaterial = holeMaterial;
            hole.shadowCastingMode = ShadowCastingMode.Off;
            hole.receiveShadows = false;
            hole.enabled = false;
        }

        // Only the fixed rooms own foreground scenery close enough to intersect
        // the UI. Keep the SDK material intact for free placement and panorama.
        private void CreateVenueMaterials()
        {
            checkedVenueShader = true;
            var shader = Resources.Load<Shader>("Shaders/ABPlayerVenueUI");
            if (!shader || !shader.isSupported) return;
            venueHole = new Material(shader) { mainTexture = texture, hideFlags = HideFlags.DontSave };
            venueFallback = new Material(venueHole) { hideFlags = HideFlags.DontSave };
            venueFallback.SetInt("_ShowTexture", (int)BlendMode.One);
            if (isCursorLayer)
            {
                venueHole.renderQueue = 3010;
                venueFallback.renderQueue = 3010;
            }
        }

        private bool ActivateEyeSurface(bool submitted)
        {
            if (!hole || (submitted && overlay.currentOverlayType != OVROverlay.OverlayType.Underlay)) return false;
            hole.sharedMaterial = VirtualEnvironmentManager.ProtectUIFromScenery && venueHole
                ? (submitted ? venueHole : venueFallback)
                : (submitted ? holeMaterial : fallbackMaterial);
            hole.enabled = true;
            return true;
        }

        internal void ReleaseResources()
        {
            hasFrame = false;
            forceImmediateRedraw = false;
            lastRenderFrame = int.MinValue;
            loggedSubmission = false;
            capturedLocalExtent = Vector2.zero;
#if ABPLAYER_PICO
            lateUpdatedFrame = -1;
#endif
            lastQuadW = lastQuadH = lastQuadR = 0f;
            if (overlay != null) overlay.enabled = false;
            if (capture != null) capture.targetTexture = null;
            if (helpers != null) { helpers.SetActive(false); Destroy(helpers); }
            if (texture != null) { texture.Release(); Destroy(texture); }
            if (multisampledCapture != null) { multisampledCapture.Release(); Destroy(multisampledCapture); }
            if (holeMaterial != null) Destroy(holeMaterial);
            if (fallbackMaterial != null) Destroy(fallbackMaterial);
            if (venueHole) Destroy(venueHole);
            if (venueFallback) Destroy(venueFallback);
            venueHole = venueFallback = null;
            checkedVenueShader = false;
            if (quad != null) Destroy(quad);
            helpers = null;
            capture = null;
            overlay = null;
            hole = null;
            quad = null;
            holeMaterial = null;
            fallbackMaterial = null;
            texture = null;
            multisampledCapture = null;
        }
    }
}
