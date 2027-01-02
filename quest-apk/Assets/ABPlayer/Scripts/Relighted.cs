using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.Events;
using TMPro;

namespace ABPlayer
{
    public class Relighted : UnityEngine.MonoBehaviour
    {
        public UnityEngine.CustomRenderTexture screenAverageTexture;
        public UnityEngine.CustomRenderTexture sampleBarTexture;
        public UnityEngine.CustomRenderTexture smooth16Texture;
        public UnityEngine.CustomRenderTexture filteredSmooth16Texture;
        public UnityEngine.CustomRenderTexture prevFilteredSmooth16Texture;
        public UnityEngine.CustomRenderTexture nearSampleBarTexture;
        public UnityEngine.CustomRenderTexture smooth32Texture;
        public UnityEngine.CustomRenderTexture filteredsmooth32Texture;
        public UnityEngine.CustomRenderTexture prevFilteredsmooth32Texture;
        public UnityEngine.CustomRenderTexture doubleSmooth32Texture;
        public OVRPassthroughLayer oVRPassthroughLayer;
        public UnityEngine.Transform glowingMesh;
        public UnityEngine.Material glowingMeshMaterial;
        public UnityEngine.Material spaitalVideoMaterial;
        [SerializeField] private Material sptialVideoGlowingMaterial;
        public UnityEngine.Material filteredSmooth32Material;
        public UnityEngine.Transform uIParentTransform;
        public UnityEngine.Transform screenTransform;
        public SyncShaderVariable syncShaderVariable;
        public UnityEngine.Material selfManagedFloorProjectionMaterial;
        public bool enableSelfManagedFloorProjection;
        public float controllerDragVideoAlpha;
        public float controllerDragPanelAlpha;
        public float controllerDragVisualFadeDuration;

        private static int ResolutionPaywallAlphaID;
        private static readonly string[] PanelNames = { "SearchPanel", "SettingsPanel" };
        private static Relighted _instance;
        public static event Action<bool> OnVideoReadyForDisplay;
        public static event Action<bool> OnImmersiveRelightModeChanged;
        public static event Action<bool> OnOutwardFeatherModeChanged;
        public static event Action<bool> OnFeatherLink3DChanged;
        public static event Action<float> OnBrowsingEnvironmentLightChanged;
        public const string IMMERSIVE_RELIGHT_PREFS_KEY = "ABPlayer.ImmersiveRelightMode";
        public const string IMMERSIVE_HALO_PREFS_KEY = "ABPlayer.ImmersiveHaloMode";
        public const string OUTWARD_FEATHER_PREFS_KEY = "ABPlayer.OutwardFeatherMode";
        public const string FEATHER_LINK_3D_PREFS_KEY = "ABPlayer.FeatherLink3D";
        public const string BROWSING_LIGHT_PREFS_KEY = "ABPlayer.BrowsingEnvironmentLight";
        public const float MIN_BROWSING_LIGHT = 0.20f;
        public const float DEFAULT_BROWSING_LIGHT = 1.00f;
        private static float _browsingEnvironmentLight = DEFAULT_BROWSING_LIGHT;
        public const float OutwardMeanCornerMetres = 0.022f;
        public const float OutwardMeanInwardMetres = 0.022f;
        public const float CleanCornerMetres = 0.022f;

        private bool _notInFeedOrJustSwitchedToAFeedButNoVideoPlaying = true;
        private float _externalIntensity = 0.4f;
        private bool _immersiveRelightMode;
        private bool _immersiveHaloMode;
        private bool _outwardFeatherMode;
        private bool _featherLink3D;
        private float _currentResolutionPaywallVideoAlpha = 1f;
        private float _currentControllerDragVisualAlpha = 1f;
        private float _currentVideoSwitchVisualAlpha = 1f;
        private float _currentSwipeTiltVisualAlpha = 1f;
        private bool _currentVideoSupportsFloorProjection;
        private int _controllerDragVisualDimRequestCount;
        private Coroutine _resolutionPaywallVisualFadeCoroutine;
        readonly Tween controllerDragFade = new();
        float dragPanelAlpha = 1f;
        internal static float CurrentDragPanelAlpha => Instance != null ? Instance.dragPanelAlpha : 1f;
        private CanvasGroup _uiParentCanvasGroup;
        private readonly List<CanvasGroup> _controllerDragPanelCanvasGroups = new List<CanvasGroup>();
        private Transform _centerEyeTransform;
        SelfManagedFloorProjection floorProjection;
        MrukRoomRelight roomRelight;
        internal MrukRoomRelight RoomProvider => roomRelight;
        VirtualEnvironmentManager virtualEnvironments;
        Material runtimeGlowMaterial;
        Material runtimeScreenMaterial;
        Material runtimeMeshMaterial;
#if UNITY_EDITOR
        Material authoredBorderMaterial, editorBorderMaterial;
        Material authoredAverageMaterial, editorAverageMaterial;
#endif
        Renderer screenRenderer;
        Renderer glowRenderer;
        MeshFilter screenMeshFilter;
        Mesh authoredScreenMesh;
        Mesh curvedScreenMesh;
        float lastCurvedScreenW = -1f, lastCurvedScreenH = -1f, lastCurvedScreenR = -1f;
        Vector3 lastCurvedScreenScale;
        MeshFilter glowMeshFilter;
        Mesh authoredGlowMesh;
        Mesh curvedGlowMesh;
        float lastCurvedGlowW = -1f, lastCurvedGlowH = -1f, lastCurvedGlowLocalR = -1f, lastCurvedGlowSpan = -1f;

        public static Relighted Instance
        {
            get
            {
                if (_instance == null)
                {
                    _instance = UnityEngine.Object.FindFirstObjectByType<Relighted>(FindObjectsInactive.Include);
                }
                return _instance;
            }
        }

        static Relighted()
        {
            ResolutionPaywallAlphaID = Shader.PropertyToID("_ResolutionPaywallAlpha");
        }

        private void Awake()
        {
            _instance = this;
            _externalIntensity = PlayerPrefs.GetFloat(BrightnessController.BRIGHTNESS_PREFS_KEY, BrightnessController.DEFAULT_BRIGHTNESS);
            _browsingEnvironmentLight = Mathf.Clamp(
                PlayerPrefs.GetFloat(BROWSING_LIGHT_PREFS_KEY, DEFAULT_BROWSING_LIGHT),
                MIN_BROWSING_LIGHT, 1f);
            _immersiveRelightMode = PlayerPrefs.GetInt(IMMERSIVE_RELIGHT_PREFS_KEY, 0) != 0;
            _immersiveHaloMode = PlayerPrefs.GetInt(IMMERSIVE_HALO_PREFS_KEY, 0) != 0;
            _outwardFeatherMode = PlayerPrefs.GetInt(OUTWARD_FEATHER_PREFS_KEY, 0) != 0;
            _featherLink3D = PlayerPrefs.GetInt(FEATHER_LINK_3D_PREFS_KEY, 0) != 0;
#if UNITY_EDITOR
            bool clonedEditorMaterial = false;
            if (nearSampleBarTexture && nearSampleBarTexture.material)
            {
                authoredBorderMaterial = nearSampleBarTexture.material;
                editorBorderMaterial = new Material(authoredBorderMaterial) { hideFlags = HideFlags.DontSave };
                nearSampleBarTexture.material = editorBorderMaterial;
                clonedEditorMaterial = true;
            }
            if (screenAverageTexture && screenAverageTexture.material)
            {
                authoredAverageMaterial = screenAverageTexture.material;
                editorAverageMaterial = new Material(authoredAverageMaterial) { hideFlags = HideFlags.DontSave };
                screenAverageTexture.material = editorAverageMaterial;
                clonedEditorMaterial = true;
            }
            if (clonedEditorMaterial)
            {
                UnityEditor.EditorApplication.playModeStateChanged += OnEditorPlayModeChanged;
                UnityEditor.EditorApplication.quitting += RestoreEditorBorderMaterial;
            }
#endif
            if (controllerDragVideoAlpha <= 0f) controllerDragVideoAlpha = 0.35f;
            if (controllerDragPanelAlpha <= 0f) controllerDragPanelAlpha = 0.55f;
            if (controllerDragVisualFadeDuration <= 0f) controllerDragVisualFadeDuration = 0.18f;
        }

        private void Start()
        {
            _instance = this;
            if (Camera.main != null)
            {
                _centerEyeTransform = Camera.main.transform;
            }
            if (uIParentTransform)
                foreach (string panelName in PanelNames)
                {
                    var panel = uIParentTransform.Find(panelName);
                    if (panel && panel.TryGetComponent<CanvasGroup>(out var g)) _controllerDragPanelCanvasGroups.Add(g);
                }
            if (enableSelfManagedFloorProjection && selfManagedFloorProjectionMaterial)
            {
                var floor = new GameObject("ABPlayer floor projection");
                floorProjection = floor.AddComponent<SelfManagedFloorProjection>();
                floorProjection.Initialize(this);
            }
            var roomGo = new GameObject("ABPlayer room relight");
            roomGo.transform.SetParent(transform, false);
            roomRelight = roomGo.AddComponent<MrukRoomRelight>();
            roomRelight.Initialize(this);
            virtualEnvironments = VirtualEnvironmentManager.EnsureCreated(transform);
            ApplyFlatVideoVisualAlpha();
        }

        void OnDestroy()
        {
#if UNITY_EDITOR
            RestoreEditorBorderMaterial();
#endif
            if (runtimeMeshMaterial) Destroy(runtimeMeshMaterial);
            if (runtimeScreenMaterial)
            {
                if (screenRenderer && screenRenderer.sharedMaterial == runtimeScreenMaterial) screenRenderer.sharedMaterial = spaitalVideoMaterial;
                Destroy(runtimeScreenMaterial);
            }
            if (runtimeGlowMaterial)
            {
                if (glowRenderer && glowRenderer.sharedMaterial == runtimeGlowMaterial)
                    glowRenderer.sharedMaterial = sptialVideoGlowingMaterial;
                Destroy(runtimeGlowMaterial);
            }
            if (curvedScreenMesh)
            {
                if (screenMeshFilter && authoredScreenMesh && screenMeshFilter.sharedMesh == curvedScreenMesh)
                    screenMeshFilter.sharedMesh = authoredScreenMesh;
                Destroy(curvedScreenMesh);
                curvedScreenMesh = null;
            }
            if (curvedGlowMesh)
            {
                if (glowMeshFilter && authoredGlowMesh && glowMeshFilter.sharedMesh == curvedGlowMesh)
                    glowMeshFilter.sharedMesh = authoredGlowMesh;
                Destroy(curvedGlowMesh);
                curvedGlowMesh = null;
            }
            if (floorProjection) Destroy(floorProjection.gameObject);
            if (roomRelight) Destroy(roomRelight.gameObject);
            if (virtualEnvironments) Destroy(virtualEnvironments.gameObject);
            if (_instance == this) _instance = null;
        }

#if UNITY_EDITOR
        void OnEditorPlayModeChanged(UnityEditor.PlayModeStateChange state)
        {
            if (state == UnityEditor.PlayModeStateChange.ExitingPlayMode) RestoreEditorBorderMaterial();
        }

        public void RestoreEditorBorderMaterial()
        {
            UnityEditor.EditorApplication.playModeStateChanged -= OnEditorPlayModeChanged;
            UnityEditor.EditorApplication.quitting -= RestoreEditorBorderMaterial;
            if (editorBorderMaterial)
            {
                if (nearSampleBarTexture && authoredBorderMaterial)
                    nearSampleBarTexture.material = authoredBorderMaterial;
                Destroy(editorBorderMaterial);
                editorBorderMaterial = null;
            }
            if (editorAverageMaterial)
            {
                if (screenAverageTexture && authoredAverageMaterial)
                    screenAverageTexture.material = authoredAverageMaterial;
                Destroy(editorAverageMaterial);
                editorAverageMaterial = null;
            }
        }
#endif

        Material GetRuntimeGlowMaterial()
        {
            if (runtimeGlowMaterial || !sptialVideoGlowingMaterial || !Application.IsPlaying(gameObject))
                return runtimeGlowMaterial;

            runtimeGlowMaterial = new Material(sptialVideoGlowingMaterial) { hideFlags = HideFlags.DontSave };
            if (glowingMesh && glowingMesh.TryGetComponent(out glowRenderer) && glowRenderer.sharedMaterial == sptialVideoGlowingMaterial)
                glowRenderer.sharedMaterial = runtimeGlowMaterial;
            return runtimeGlowMaterial;
        }

        private void Update()
        {
            if (syncShaderVariable != null)
            {
                syncShaderVariable.Sync();
            }
        }

        private void LateUpdate()
        {
            SyncCurvedVisualMeshes();
        }

        void SyncCurvedVisualMeshes()
        {
            if (!Application.isPlaying || !screenTransform) return;

            bool freeActive = !FixedVenueAdapter.IsSeated;
            float worldR = freeActive ? ScreenCurvature.ResolveEffectiveRadius(screenTransform) : 0f;
            Vector3 lossy = screenTransform.lossyScale;
            float w = Mathf.Abs(lossy.x);
            float h = Mathf.Abs(lossy.y);

            if (!screenMeshFilter)
            {
                screenTransform.TryGetComponent(out screenMeshFilter);
                if (screenMeshFilter) authoredScreenMesh = screenMeshFilter.sharedMesh;
            }
            if (screenMeshFilter)
            {
                if (worldR <= 0f)
                {
                    if (authoredScreenMesh && screenMeshFilter.sharedMesh != authoredScreenMesh)
                        screenMeshFilter.sharedMesh = authoredScreenMesh;
                    lastCurvedScreenR = 0f;
                }
                else
                {
                    if (!curvedScreenMesh)
                    {
                        curvedScreenMesh = new Mesh { name = "ABPlayer Curved Screen Mesh", hideFlags = HideFlags.DontSave };
                        curvedScreenMesh.MarkDynamic();
                    }
                    const float eps = 0.0015f;
                    if (Mathf.Abs(w - lastCurvedScreenW) > eps ||
                        Mathf.Abs(h - lastCurvedScreenH) > eps ||
                        Mathf.Abs(worldR - lastCurvedScreenR) > eps ||
                        (lossy - lastCurvedScreenScale).sqrMagnitude > eps * eps ||
                        screenMeshFilter.sharedMesh != curvedScreenMesh)
                    {
                        lastCurvedScreenW = w;
                        lastCurvedScreenH = h;
                        lastCurvedScreenR = worldR;
                        lastCurvedScreenScale = lossy;
                        ScreenCurvatureMesh.BuildCurvedQuad(curvedScreenMesh, w, h, worldR, lossy);
                        screenMeshFilter.sharedMesh = curvedScreenMesh;
                    }
                }
            }

            if (glowingMesh)
            {
                if (!glowMeshFilter)
                {
                    glowingMesh.TryGetComponent(out glowMeshFilter);
                    if (glowMeshFilter) authoredGlowMesh = glowMeshFilter.sharedMesh;
                }
                if (glowMeshFilter)
                {
                    float localR = worldR > 0f ? ScreenCurvature.ResolveEffectiveLocalRadius(screenTransform) : 0f;
                    if (localR <= 0f)
                    {
                        if (authoredGlowMesh && glowMeshFilter.sharedMesh != authoredGlowMesh)
                            glowMeshFilter.sharedMesh = authoredGlowMesh;
                        lastCurvedGlowLocalR = 0f;
                    }
                    else
                    {
                        if (!curvedGlowMesh)
                        {
                            curvedGlowMesh = new Mesh { name = "ABPlayer Curved Glowing Mesh", hideFlags = HideFlags.DontSave };
                            curvedGlowMesh.MarkDynamic();
                        }
                        float localW = Mathf.Abs(screenTransform.localScale.x);
                        float localH = Mathf.Abs(screenTransform.localScale.y);
                        float glowSpan = Mathf.Max(1f, Mathf.Abs(glowingMesh.localScale.x));
                        const float eps = 0.0015f;
                        if (Mathf.Abs(localW - lastCurvedGlowW) > eps ||
                            Mathf.Abs(localH - lastCurvedGlowH) > eps ||
                            Mathf.Abs(localR - lastCurvedGlowLocalR) > eps ||
                            Mathf.Abs(glowSpan - lastCurvedGlowSpan) > eps ||
                            glowMeshFilter.sharedMesh != curvedGlowMesh)
                        {
                            lastCurvedGlowW = localW;
                            lastCurvedGlowH = localH;
                            lastCurvedGlowLocalR = localR;
                            lastCurvedGlowSpan = glowSpan;
                            ScreenCurvatureMesh.BuildCurvedGlowingMesh(curvedGlowMesh, localW, localR, glowSpan, localH);
                            glowMeshFilter.sharedMesh = curvedGlowMesh;
                        }
                    }
                }
            }
        }

        public static CustomRenderTexture GetScreenAverageTexture() => Instance != null ? Instance.screenAverageTexture : null;
        public static OVRPassthroughLayer GetOVRPassthroughLayer() => Instance != null ? Instance.oVRPassthroughLayer : null;
        public static CustomRenderTexture GetSampleBarTexture() => Instance != null ? Instance.sampleBarTexture : null;
        public static CustomRenderTexture GetNearSampleBarTexture() => Instance != null ? Instance.nearSampleBarTexture : null;
        public static CustomRenderTexture GetSmooth16Texture() => Instance != null ? Instance.smooth16Texture : null;
        public static CustomRenderTexture GetFilteredSmooth16Texture() => Instance != null ? Instance.filteredSmooth16Texture : null;
        public static CustomRenderTexture GetPrevFilteredSmooth16Texture() => Instance != null ? Instance.prevFilteredSmooth16Texture : null;
        public static CustomRenderTexture GetSmooth32Texture() => Instance != null ? Instance.smooth32Texture : null;
        public static CustomRenderTexture GetFilteredSmooth32Texture() => Instance != null ? Instance.filteredsmooth32Texture : null;
        public static CustomRenderTexture GetPrevFilteredSmooth32Texture() => Instance != null ? Instance.prevFilteredsmooth32Texture : null;
        public static CustomRenderTexture GetDoubleSmooth32Texture() => Instance != null ? Instance.doubleSmooth32Texture : null;
        public static Transform GetGlowingMesh() => Instance != null ? Instance.glowingMesh : null;
        Material MeshMaterial()
        {
            if (!runtimeMeshMaterial && glowingMeshMaterial && Application.IsPlaying(gameObject))
                runtimeMeshMaterial = new Material(glowingMeshMaterial) { hideFlags = HideFlags.DontSave };
            return runtimeMeshMaterial;
        }
        public static Material GetGlowingMeshMaterial() => Instance != null ? Instance.MeshMaterial() : null;
        Material ScreenMaterial()
        {
            if (runtimeScreenMaterial || !spaitalVideoMaterial || !Application.IsPlaying(gameObject))
                return runtimeScreenMaterial ? runtimeScreenMaterial : spaitalVideoMaterial;
            runtimeScreenMaterial = new Material(spaitalVideoMaterial) { hideFlags = HideFlags.DontSave };
            var style = ABPlayer.CatalogAppearance.Active;
            if (Application.platform != RuntimePlatform.Android && style && style.desktopDepthShader)
                runtimeScreenMaterial.shader = style.desktopDepthShader;
            if (screenTransform && screenTransform.TryGetComponent(out screenRenderer))
                screenRenderer.sharedMaterial = runtimeScreenMaterial;
            return runtimeScreenMaterial;
        }
        public static Material GetSpaitalVideoMaterial() => Instance != null ? Instance.ScreenMaterial() : null;
        public static Material GetSptialVideoGlowingMaterial() => Instance != null ? Instance.GetRuntimeGlowMaterial() : null;
        public static Material GetFilteredSmooth32Material() => Instance != null ? Instance.filteredSmooth32Material : null;
        public static Transform GetUIParentTransform() => Instance != null ? Instance.uIParentTransform : null;
        public static Transform GetScreenTransform() => FixedVenueAdapter.IsSeated
            ? FixedVenueAdapter.Screen : (Instance != null ? Instance.screenTransform : null);
        public static SyncShaderVariable GetSyncShaderVariable() => Instance != null ? Instance.syncShaderVariable : null;

        public static void SetNotInFeedOrJustSwitchedToAFeedButNoVideoPlaying(bool value)
        {
            var inst = Instance;
            if (inst == null) return;
            inst._notInFeedOrJustSwitchedToAFeedButNoVideoPlaying = value;
            OnVideoReadyForDisplay?.Invoke(!value);
        }

        public static bool GetNotInFeedOrJustSwitchedToAFeedButNoVideoPlaying()
        {
            return Instance == null || Instance._notInFeedOrJustSwitchedToAFeedButNoVideoPlaying;
        }

        public static void SetExternalIntensity(float intensity)
        {
            var inst = Instance;
            if (inst != null) inst._externalIntensity = intensity;
        }

        public static float GetExternalIntensity()
        {
            return Instance != null ? Instance._externalIntensity : 0.4f;
        }

        public static float GetBrowsingEnvironmentLight() =>
            Mathf.Clamp(_browsingEnvironmentLight, MIN_BROWSING_LIGHT, 1f);

        public static void SetBrowsingEnvironmentLight(float level, bool persist = false)
        {
            float clamped = Mathf.Clamp(level, MIN_BROWSING_LIGHT, 1f);
            bool changed = !Mathf.Approximately(_browsingEnvironmentLight, clamped);
            _browsingEnvironmentLight = clamped;
            if (persist && Application.isPlaying)
            {
                var net = ABPlayer.PlayerApp.GetNetworkManager();
                if (net == null || !net.Connections.IsPreview)
                {
                    PlayerPrefs.SetFloat(BROWSING_LIGHT_PREFS_KEY, clamped);
                    PlayerPrefs.Save();
                }
            }
            if (changed) OnBrowsingEnvironmentLightChanged?.Invoke(clamped);
        }

        public static bool GetImmersiveRelightMode()
        {
            return Instance != null && Instance._immersiveRelightMode;
        }

        public static void SetImmersiveRelightMode(bool enabled, bool persist = false)
        {
            var inst = Instance;
            if (inst == null) return;
            bool changed = inst._immersiveRelightMode != enabled;
            inst._immersiveRelightMode = enabled;
            if (persist)
            {
                var net = ABPlayer.PlayerApp.GetNetworkManager();
                if (net == null || !net.Connections.IsPreview)
                {
                    PlayerPrefs.SetInt(IMMERSIVE_RELIGHT_PREFS_KEY, enabled ? 1 : 0);
                    PlayerPrefs.Save();
                }
            }
            if (changed) OnImmersiveRelightModeChanged?.Invoke(enabled);
        }

        // Photos and video share the shader target. Only the video toolbar owns this preference.
        public static bool GetImmersiveHaloMode() => Instance != null && Instance._immersiveHaloMode;

        public static void SetImmersiveHaloMode(bool enabled)
        {
            var inst = Instance;
            if (inst == null) return;
            inst._immersiveHaloMode = enabled;
            if (inst.syncShaderVariable) inst.syncShaderVariable._Immersive = enabled ? 1f : 0f;
            var net = PlayerApp.GetNetworkManager();
            if (net != null && net.Connections.IsPreview) return;
            PlayerPrefs.SetInt(IMMERSIVE_HALO_PREFS_KEY, enabled ? 1 : 0);
            PlayerPrefs.Save();
        }

        public static bool GetOutwardFeatherMode()
        {
            return Instance != null && Instance._outwardFeatherMode;
        }

        public static bool GetFeatherLink3D()
        {
            return Instance != null && Instance._featherLink3D;
        }

        /// <summary>
        /// True when the currently presented flat video is actively displaying or entering 3D stereo
        /// (on-device depth 3D active/requested/auto-restoring, PC converted 3D, or unflattened native flat SBS/OU).
        /// </summary>
        public static bool IsActiveVideoFlat3D()
        {
            var player = MyVulkanSurfacePlugin.Instance;
            if (!player || !player.HasFrame || player.IsPanoMode.Value ||
                player.Projection != MyVulkanSurfacePlugin.VideoProjection.Flat)
                return false;
            if (player.OnDevice3DVisuallyActive || player.IsOnDevice3DRequested ||
                (player.StereoLayout != 0 && player.NativeEyeFlatten < 0.999f))
                return true;
            var mgr = PlayerApp.GetVideoPlayerManager();
            return mgr != null && mgr.IsExpectingAutoOnDevice3D;
        }

        /// <summary>
        /// Unified feather activation rule shared by flat video and photo viewer:
        /// fixed venues never feather; otherwise feather stays always-on unless 3D-linkage
        /// is enabled, in which case only active 3D media feathers while 2D keeps clean rounded corners.
        /// </summary>
        public static bool ShouldFeatherFor3DState(bool is3DActive)
        {
            if (FixedVenueAdapter.IsSeated) return false;
            return !GetFeatherLink3D() || is3DActive;
        }

        public static bool IsVideoFeatherEnabled() => ShouldFeatherFor3DState(IsActiveVideoFlat3D());

        /// <summary>
        /// Mode flag (1 = pure averaged-color outward feather without stretching video pixels;
        /// 0 = original Photon / early-port inward feather, or feather disabled).
        /// </summary>
        public static float ComputeCurrentOutwardPadNorm() =>
            !FixedVenueAdapter.IsSeated && IsVideoFeatherEnabled() && GetOutwardFeatherMode() ? 1f : 0f;

        public static float ComputeOutwardPadNormForLocalHeight(float localScreenHeight) => ComputeCurrentOutwardPadNorm();

        public static void SetOutwardFeatherMode(bool enabled, bool persist = false)
        {
            var inst = Instance;
            if (inst == null) return;
            bool changed = inst._outwardFeatherMode != enabled;
            inst._outwardFeatherMode = enabled;
            if (persist)
            {
                var net = ABPlayer.PlayerApp.GetNetworkManager();
                if (net == null || !net.Connections.IsPreview)
                {
                    PlayerPrefs.SetInt(OUTWARD_FEATHER_PREFS_KEY, enabled ? 1 : 0);
                    PlayerPrefs.Save();
                }
            }
            if (changed)
            {
                MyVulkanSurfacePlugin.Instance?.SyncFlatOverlayGeometryParameters(true);
                MyVulkanSurfacePlugin.Instance?.SyncFlatOverlayImmersiveParameters(true);
                inst.syncShaderVariable?.Sync();
                OnOutwardFeatherModeChanged?.Invoke(enabled);
            }
        }

        public static void SetFeatherLink3D(bool enabled, bool persist = false)
        {
            var inst = Instance;
            if (inst == null) return;
            bool changed = inst._featherLink3D != enabled;
            inst._featherLink3D = enabled;
            if (persist)
            {
                var net = ABPlayer.PlayerApp.GetNetworkManager();
                if (net == null || !net.Connections.IsPreview)
                {
                    PlayerPrefs.SetInt(FEATHER_LINK_3D_PREFS_KEY, enabled ? 1 : 0);
                    PlayerPrefs.Save();
                }
            }
            if (changed)
            {
                MyVulkanSurfacePlugin.Instance?.SyncFlatOverlayGeometryParameters(true);
                MyVulkanSurfacePlugin.Instance?.SyncFlatOverlayImmersiveParameters(true);
                inst.syncShaderVariable?.Sync();
                OnFeatherLink3DChanged?.Invoke(enabled);
            }
        }

        public static bool HasActiveRoomRelightMesh =>
#if ABPLAYER_PICO
            // The room provider still serves MR windows. Global video tint
            // never draws a room mesh, even when that provider has a scan.
            false;
#else
            Instance != null && Instance.roomRelight != null && Instance.roomRelight.HasActiveRoomMesh;
#endif

        public static object GetRelightDiagnostics()
        {
            var inst = Instance;
            var ptr = inst ? inst.GetComponentInChildren<PassThroughRelight>(true) : null;
            var sync = inst ? inst.syncShaderVariable : null;
            Color cs = ptr ? ptr.SmoothedColor : Color.white;
            return new
            {
                mode = GetImmersiveRelightMode(),
                brightness = Math.Round(GetExternalIntensity(), 3),
                browsingLight = Math.Round(GetBrowsingEnvironmentLight(), 3),
                lutWeight = ptr ? Math.Round(ptr.CurrentLutWeight, 3) : 0.0,
                usingLut = ptr && ptr.UsingDarkAlbedoLut,
                roomMeshActive = HasActiveRoomRelightMesh,
#if ABPLAYER_PICO
                screenSpill = inst && inst.roomRelight && inst.roomRelight.ScreenSpillActive,
#endif
                roomStatus = inst && inst.roomRelight ? inst.roomRelight.DiagnosticStatus : "none",
                relightBlend = sync ? Math.Round(sync.CurrentRelightBlend, 3) : 0.0,
                outwardFeather = GetOutwardFeatherMode(),
                featherLink3D = GetFeatherLink3D(),
                videoFeatherActive = IsVideoFeatherEnabled(),
                colorScale = $"{cs.r:0.00},{cs.g:0.00},{cs.b:0.00}"
            };
        }

        public static void SetCurrentVideoSupportsFloorProjection(bool supports)
        {
            var inst = Instance;
            if (inst != null) inst._currentVideoSupportsFloorProjection = supports;
        }

        public static bool GetCurrentVideoSupportsFloorProjection()
        {
            return Instance != null && Instance._currentVideoSupportsFloorProjection;
        }

        public static float GetCurrentFlatVideoVisualAlpha()
        {
            var inst = Instance;
            if (inst == null) return 1f;
            return inst.GetEffectiveFlatVideoVisualAlpha();
        }

        public float GetEffectiveFlatVideoVisualAlpha()
        {
            if (VirtualEnvironmentManager.ScreenHiddenForTransition) return 0f;
            return Mathf.Clamp01(_currentResolutionPaywallVideoAlpha * _currentControllerDragVisualAlpha * _currentVideoSwitchVisualAlpha * _currentSwipeTiltVisualAlpha);
        }

        public static float GetCurrentPhotoVisualAlpha()
        {
            var inst = Instance;
            if (inst == null) return 1f;
            return inst.GetEffectivePhotoVisualAlpha();
        }

        public float GetEffectivePhotoVisualAlpha()
        {
            if (VirtualEnvironmentManager.ScreenHiddenForTransition) return 0f;
            return Mathf.Clamp01(_currentControllerDragVisualAlpha * _currentSwipeTiltVisualAlpha);
        }

        public static void SetVideoSwitchVisualAlpha(float alpha)
        {
            var inst = Instance;
            if (inst == null) return;
            inst._currentVideoSwitchVisualAlpha = Mathf.Clamp01(alpha);
            inst.ApplyFlatVideoVisualAlpha();
        }

        public static void SetSwipeTiltVisualAlpha(float alpha)
        {
            var inst = Instance;
            if (inst == null) return;
            float clamped = Mathf.Clamp01(alpha);
            if (Mathf.Abs(inst._currentSwipeTiltVisualAlpha - clamped) < 0.0005f) return;
            inst._currentSwipeTiltVisualAlpha = clamped;
            inst.ApplyFlatVideoVisualAlpha();
        }

        public static void BeginControllerDragVisualDim()
        {
            var inst = Instance;
            if (inst == null) return;
            int prev = inst._controllerDragVisualDimRequestCount;
            inst._controllerDragVisualDimRequestCount = prev + 1;
            if (prev == 0 && inst.syncShaderVariable != null)
            {
                inst.syncShaderVariable.SetControllerDragImmersiveSuppressed(true);
            }
            inst.UpdateControllerDragVisualDimTargets();
        }

        public static void EndControllerDragVisualDim()
        {
            var inst = Instance;
            if (inst == null) return;
            int next = Mathf.Max(0, inst._controllerDragVisualDimRequestCount - 1);
            inst._controllerDragVisualDimRequestCount = next;
            if (next == 0 && inst.syncShaderVariable != null)
            {
                inst.syncShaderVariable.SetControllerDragImmersiveSuppressed(false);
            }
            inst.UpdateControllerDragVisualDimTargets();
        }

        private void UpdateControllerDragVisualDimTargets()
        {
            bool dragging = _controllerDragVisualDimRequestCount > 0;
            float videoTarget = ScreenCurvatureRules.ResolveControllerDragVideoAlpha(
                dragging,
                controllerDragVideoAlpha,
                VirtualEnvironmentManager.IsVirtualEnvironmentEffectivelyVisible,
                VirtualEnvironmentManager.RoomWindowsVisible);
            float panelTarget = dragging ? controllerDragPanelAlpha : 1f;
            StartControllerDragVisualFade(videoTarget, panelTarget);
        }

        private void StartControllerDragVisualFade(float targetVideoAlpha, float targetPanelAlpha)
        {
            float startVideo = _currentControllerDragVisualAlpha, startPanel = dragPanelAlpha;
            controllerDragFade.Play(this, controllerDragVisualFadeDuration, t =>
            {
                _currentControllerDragVisualAlpha = Mathf.Lerp(startVideo, targetVideoAlpha, t);
                dragPanelAlpha = Mathf.Lerp(startPanel, targetPanelAlpha, t);
                foreach (var group in _controllerDragPanelCanvasGroups) group.alpha = dragPanelAlpha;
                ApplyFlatVideoVisualAlpha();
            });
        }

        public static void FadeResolutionPaywallVisualAlpha(float videoAlpha, float uiAlpha, float duration)
        {
            var inst = Instance;
            if (inst == null) return;
            inst._currentResolutionPaywallVideoAlpha = Mathf.Clamp01(videoAlpha);
            inst.ApplyFlatVideoVisualAlpha();
        }

        public void ApplyFlatVideoVisualAlpha()
        {
            if (!Application.IsPlaying(gameObject)) return;
            float effective = GetEffectiveFlatVideoVisualAlpha();
            SetMaterialResolutionPaywallAlpha(GetRuntimeGlowMaterial(), effective);
            SetMaterialResolutionPaywallAlpha(ScreenMaterial(), effective);
            SetMaterialResolutionPaywallAlpha(MeshMaterial(), effective);

            if (MyVulkanSurfacePlugin.Instance != null)
            {
                MyVulkanSurfacePlugin.Instance.SetControllerDragFlatVisualAlpha(_currentControllerDragVisualAlpha);
                MyVulkanSurfacePlugin.Instance.SetVideoSwitchFlatVisualAlpha(_currentVideoSwitchVisualAlpha * _currentSwipeTiltVisualAlpha);
            }
        }

        private static void SetMaterialResolutionPaywallAlpha(Material mat, float alpha)
        {
            if (mat == null) return;
            if (ResolutionPaywallAlphaID == 0)
                ResolutionPaywallAlphaID = Shader.PropertyToID("_ResolutionPaywallAlpha");
            if (mat.HasProperty(ResolutionPaywallAlphaID))
            {
                mat.SetFloat(ResolutionPaywallAlphaID, alpha);
            }
        }
    }
}
