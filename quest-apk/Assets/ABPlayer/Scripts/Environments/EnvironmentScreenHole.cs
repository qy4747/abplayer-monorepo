using UnityEngine;
using UnityEngine.Rendering;

namespace ABPlayer
{
    /// <summary>
    /// Punches a rounded, softly feathered alpha=0 hole in the eye buffer strictly after
    /// virtual environments (<=2750) and transition dome (2860) when FlatScreenUnderlay
    /// is presenting 2D / native SBS / native OU video inside a virtual environment.
    /// </summary>
    [DefaultExecutionOrder(105)]
    public sealed class EnvironmentScreenHole : MonoBehaviour
    {
        const string HoleShaderResourcePath = "Shaders/ABPlayerEnvironmentScreenHole";
        const float BaseCornerRadiusMetres = 0.08f;
        const float BaseFeatherMetres = 0.068f;
        const float ImmersiveFeatherMetres = 0.095f;
        const float HaloPadRatioOfHeight = 0.90f;

        static readonly int AspectId = Shader.PropertyToID("_ScreenAspect");
        static readonly int QuadScaleId = Shader.PropertyToID("_QuadScale");
        static readonly int CornerId = Shader.PropertyToID("_CornerRNorm");
        static readonly int FeatherId = Shader.PropertyToID("_FeatherWidth");
        static readonly int OutwardPadId = Shader.PropertyToID("_OutwardPad");
        static readonly int AlphaId = Shader.PropertyToID("_HoleAlpha");
        static readonly int FilteredSmooth32TexId = Shader.PropertyToID("_FilteredSmooth32Tex");
        static readonly int GlowStrengthId = Shader.PropertyToID("_GlowStrength");
        static readonly int GlowReachId = Shader.PropertyToID("_GlowReach");
        static readonly int PortalMaskId = Shader.PropertyToID("_PortalMask");
        static readonly int PortalCompId = Shader.PropertyToID("_PortalComp");
        static readonly int ScreenZTestId = Shader.PropertyToID("_ScreenZTest");
        const string OcclusionKey = "abplayer.freeScreen.occlusion";
        static bool? occlusionEnabled;
        public static bool OcclusionEnabled => occlusionEnabled ??= PlayerPrefs.GetInt(OcclusionKey, 0) != 0;
        internal static bool OccludeRoom => OcclusionEnabled && !FixedVenueAdapter.IsSeated &&
            !VirtualEnvironmentManager.IsVirtualEnvironmentEffectivelyVisible && !VirtualEnvironmentManager.RequiresUnderlayHolePunch &&
            !(MyVulkanSurfacePlugin.Instance && (MyVulkanSurfacePlugin.Instance.IsPortraitPassthroughActive || MyVulkanSurfacePlugin.Instance.IsRvmMattingBusyOrActive));
        internal static MrukRoomRelight RoomForeground
        {
            get
            {
                if (!OccludeRoom || !Relighted.Instance || !VirtualEnvironmentManager.Instance ||
                    !VirtualEnvironmentManager.Instance.ScreenHole || !VirtualEnvironmentManager.Instance.ScreenHole.screenDepth) return null;
                var room = Relighted.Instance.RoomProvider;
                return room && room.HasForeground ? room : null;
            }
        }

        internal static string ToggleOcclusion()
        {
            occlusionEnabled = !OcclusionEnabled;
            PlayerPrefs.SetInt(OcclusionKey, OcclusionEnabled ? 1 : 0);
            if (!OcclusionEnabled) return "已关闭真实遮挡";
            if (MyVulkanSurfacePlugin.Instance && MyVulkanSurfacePlugin.Instance.IsRvmMattingBusyOrActive)
                MyVulkanSurfacePlugin.Instance.ForceAbortRvmMatting("room_occlusion");
            if (!OccludeRoom) return "近处景物可以遮挡自由屏";
            var room = Relighted.Instance ? Relighted.Instance.RoomProvider : null;
            if (room) room.RequestOcclusionRoom();
            return room && room.HasForeground ? "已启用房间遮挡" : "透视遮挡需要空间权限和已扫描的房间";
        }

        Mesh holeMesh;
        Mesh depthMesh;
        float lastHoleScreenW = -1f, lastHoleW = -1f, lastHoleH = -1f, lastHoleR = 0f;
        float lastHoleNormW = 1f, lastHoleNormH = 1f;
        Vector3 lastHoleScale = Vector3.zero;
        float lastDepthW = -1f, lastDepthH = -1f, lastDepthR = 0f;
        float lastDepthNormW = 1f, lastDepthNormH = 1f;
        Vector3 lastDepthScale = Vector3.zero;
        Material holeMaterial, hardMaterial;
#if ABPLAYER_PICO
        Material meshSkirt;
        internal bool MeshSkirtVisible => meshSkirt && holeRenderer && holeRenderer.enabled && holeRenderer.sharedMaterial == meshSkirt;
        internal bool SupportsVideoAperture => isActiveAndEnabled && holeRenderer && holeMaterial &&
            holeMaterial.shader && holeMaterial.shader.isSupported && (!FixedVenueAdapter.IsSeated || FixedAperture());
#endif
        MeshRenderer holeRenderer;
        MyVulkanSurfacePlugin player;
        Material screenDepth;
        Shader videoShader;
        MaterialPropertyBlock depthMask;
        bool chromaMeshBlendApplied;
        float savedVideoScreenZTest = (float)CompareFunction.LessEqual;
        static readonly int VideoAlphaId = Shader.PropertyToID("_ResolutionPaywallAlpha");
        static readonly int SrcBlendId = Shader.PropertyToID("_SrcBlend");
        static readonly int DstBlendId = Shader.PropertyToID("_DstBlend");
        static readonly int SrcBlendAlphaId = Shader.PropertyToID("_SrcBlendAlpha");
        static readonly int DstBlendAlphaId = Shader.PropertyToID("_DstBlendAlpha");
        static readonly int PremultiplyAlphaId = Shader.PropertyToID("_PremultiplyAlpha");

        public bool IsPunchingActive => holeRenderer && holeRenderer.enabled &&
            (holeRenderer.sharedMaterial == holeMaterial || holeRenderer.sharedMaterial == hardMaterial);
        public float CurrentFeatherNorm => !FixedVenueAdapter.IsSeated && holeMaterial ? holeMaterial.GetFloat(FeatherId) : 0f;
        public float CurrentOutwardPadNorm => !FixedVenueAdapter.IsSeated && holeMaterial ? holeMaterial.GetFloat(OutwardPadId) : 0f;
        public float CurrentGlowStrength => !FixedVenueAdapter.IsSeated && holeMaterial ? holeMaterial.GetFloat(GlowStrengthId) : 0f;
        public float CurrentGlowReach => !FixedVenueAdapter.IsSeated && holeMaterial ? holeMaterial.GetFloat(GlowReachId) : 0f;
        public float CurrentPortalMask => holeMaterial ? holeMaterial.GetFloat(PortalMaskId) : 0f;
        public float CurrentPortalComp => holeMaterial ? holeMaterial.GetFloat(PortalCompId) : 0f;
        public static float HaloPadRatio => HaloPadRatioOfHeight;

        public static float ComputeEffectivePadRatio(bool outwardPassEnabled, bool haloPassEnabled, float glowReach)
        {
            if (haloPassEnabled)
                return Mathf.Clamp(glowReach + 0.05f, 0.16f, HaloPadRatioOfHeight);
            if (outwardPassEnabled)
                return 0.16f;
            return 0f;
        }

        internal static void ComputeHoleFeatherMetrics(
            float localScreenHeight, float aspect, float relightBlend, float externalIntensity,
            bool featherEnabled, bool outwardFeatherPreference,
            out float cornerNorm, out float featherNorm, out bool outwardActive)
        {
            float localH = Mathf.Max(0.05f, Mathf.Abs(localScreenHeight));
            float dim = 1f - Mathf.Clamp01(externalIntensity);
            float featherMetres = Mathf.Lerp(BaseFeatherMetres, ImmersiveFeatherMetres,
                Mathf.Clamp01(relightBlend) * Mathf.Lerp(0.45f, 1f, dim));
            outwardActive = featherEnabled && outwardFeatherPreference;
            cornerNorm = !featherEnabled
                ? Mathf.Min(Relighted.CleanCornerMetres / localH, Mathf.Min(0.5f * aspect, 0.5f) * 0.45f)
                : outwardActive
                    ? Mathf.Min(Relighted.OutwardMeanCornerMetres / localH, Mathf.Min(0.5f * aspect, 0.5f) * 0.45f)
                    : Mathf.Min(BaseCornerRadiusMetres / localH, Mathf.Min(0.5f * aspect, 0.5f) * 0.95f);
            featherNorm = !featherEnabled
                ? 0f
                : outwardActive
                    ? (Relighted.OutwardMeanInwardMetres / localH)
                    : (featherMetres / localH);
        }

        // The frozen return frame uses the same screen-local mask as live content.
        internal static void ComputeFlatFeatherMetrics(Vector3 localScale, bool featherEnabled,
            bool virtualEnv, bool outward, float relight, float intensity,
            out float aspect, out float corner, out float feather)
        {
            float height = Mathf.Max(0.002f, Mathf.Abs(localScale.y));
            aspect = Mathf.Max(0.005f, Mathf.Abs(localScale.x) / height);
            ComputeFlatFeatherMetrics(height, aspect, featherEnabled, virtualEnv, outward,
                relight, intensity, out corner, out feather);
        }

        // A photo outside video space uses its displayed height and source
        // aspect, which may differ from the local dimensions of the quad.
        internal static void ComputeFlatFeatherMetrics(float height, float aspect, bool featherEnabled,
            bool virtualEnv, bool outward, float relight, float intensity, out float corner, out float feather)
        {
            if (virtualEnv)
            {
                ComputeHoleFeatherMetrics(height, aspect, relight, intensity, featherEnabled, outward,
                    out corner, out feather, out _);
                return;
            }
            corner = featherEnabled
                ? Mathf.Min(0.08f / height, 0.4f * Mathf.Min(1f, aspect))
                : Mathf.Min(Relighted.CleanCornerMetres / height, 0.45f * Mathf.Min(1f, aspect));
            feather = featherEnabled ? 0.084f / height : 0f;
        }

        internal void Initialize()
        {
            gameObject.layer = 0; // Default layer: visible to main eye camera, invisible to env glass capture (layer 20)
            var shader = Resources.Load<Shader>(HoleShaderResourcePath);
            if (!shader)
            {
                Debug.LogWarning("[ABPlayerEnv] Missing shader Resources/" + HoleShaderResourcePath);
                return;
            }

            holeMesh = new Mesh { name = "ABPlayer Environment Screen Hole", hideFlags = HideFlags.DontSave };
            holeMesh.MarkDynamic();
            ScreenCurvatureMesh.BuildCurvedQuad(holeMesh, 1f, 1f, 0f, Vector3.one);

            depthMesh = new Mesh { name = "ABPlayer Environment Screen Depth", hideFlags = HideFlags.DontSave };
            depthMesh.MarkDynamic();
            ScreenCurvatureMesh.BuildCurvedQuad(depthMesh, 1f, 1f, 0f, Vector3.one);
            var filter = gameObject.AddComponent<MeshFilter>();
            filter.sharedMesh = holeMesh;

            holeMaterial = new Material(shader) { hideFlags = HideFlags.DontSave };
            var depthShader = Resources.Load<Shader>("Shaders/ABPlayerScreenDepth");
            if (depthShader && depthShader.isSupported)
                screenDepth = new Material(depthShader) { hideFlags = HideFlags.DontSave };
            videoShader = Shader.Find("Unlit/SpatialVideo");
            holeRenderer = gameObject.AddComponent<MeshRenderer>();
            holeRenderer.sharedMaterial = holeMaterial;
            holeRenderer.shadowCastingMode = ShadowCastingMode.Off;
            holeRenderer.receiveShadows = false;
            holeRenderer.lightProbeUsage = LightProbeUsage.Off;
            holeRenderer.reflectionProbeUsage = ReflectionProbeUsage.Off;
            holeRenderer.enabled = false;
        }

        internal static Mesh CreateQuad(string name)
        {
            var mesh = new Mesh { name = name, hideFlags = HideFlags.DontSave };
            mesh.vertices = new[]
            {
                new Vector3(-0.5f, -0.5f, 0f),
                new Vector3(-0.5f,  0.5f, 0f),
                new Vector3( 0.5f,  0.5f, 0f),
                new Vector3( 0.5f, -0.5f, 0f)
            };
            mesh.uv = new[]
            {
                new Vector2(0f, 0f),
                new Vector2(0f, 1f),
                new Vector2(1f, 1f),
                new Vector2(1f, 0f)
            };
            mesh.triangles = new[] { 0, 1, 2, 0, 2, 3 };
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return mesh;
        }

        // Both distances are expressed in units of screen height. Keeping the
        // whole corner radius inside the guard also covers a rounded square.
        public static Vector2 ComputeOpaqueInterior(float aspect, float corner, float feather)
        {
            if (!(aspect >= .2f && aspect <= 5f && corner >= 0f && feather >= 0f)) return Vector2.zero;
            float inset = Mathf.Max(.05f, Mathf.Max(corner, feather) + .018f);
            var scale = new Vector2(Mathf.Min(.9f, 1f - 2f * inset / aspect), 1f - 2f * inset);
            return scale.x >= .25f && scale.y >= .25f ? scale : Vector2.zero;
        }

        void DrawScreenDepth(Transform screen, bool underlay)
        {
            var env = VirtualEnvironmentManager.Instance;
            if (!screenDepth || !env || env.IsTransitioning || !VirtualEnvironmentManager.IsVirtualEnvironmentEffectivelyVisible ||
                VirtualEnvironmentManager.RoomWindowsVisible || VirtualEnvironmentManager.ScreenHiddenForTransition ||
                (player && player.IsPortraitPassthroughActive) ||
                UIController.GetInstance()?.IsPhotoViewing == true || Relighted.GetCurrentFlatVideoVisualAlpha() < 1f) return;

            var eye = Camera.main;
            if (!eye || !eye.isActiveAndEnabled || eye.orthographic) return;
            Vector3 size = screen.lossyScale;
            Vector3 view = screen.position - eye.transform.position;
            float distance = view.magnitude;
            // Very small or grazing panels have a large pixel AA footprint.
            if (distance < .1f || Mathf.Min(size.x, size.y) < distance * .16f ||
                Mathf.Abs(Vector3.Dot(view, screen.forward)) < distance * .5f) return;

            float aspect = size.x / size.y;
            float corner = 0f, feather = 0f;
            Matrix4x4 matrix;
            if (underlay)
            {
                if (!IsPunchingActive || holeRenderer.forceRenderingOff || !holeRenderer.sharedMaterial.shader.isSupported) return;
                // Match the unpadded hole, never the enlarged halo quad.
                matrix = Matrix4x4.TRS(screen.position, screen.rotation, size);
                if (!FixedVenueAdapter.IsSeated)
                {
                    corner = holeMaterial.GetFloat(CornerId);
                    feather = holeMaterial.GetFloat(FeatherId);
                }
            }
            else
            {
                // Only the normal opaque video path. Photos, transition
                // materials and a disabled floating screen must not write Z.
                if (!player.UsingMeshVideoOutput || player.FlatOverlayVisible || !player.VideoTexture ||
                    !screen.gameObject.activeInHierarchy || !screen.TryGetComponent<MeshRenderer>(out var renderer) ||
                    !renderer.enabled || renderer.forceRenderingOff || (eye.cullingMask & (1 << screen.gameObject.layer)) == 0) return;
                var video = renderer.sharedMaterial;
                if (!video || !videoShader || video.shader != videoShader || !video.mainTexture ||
                    video != Relighted.GetSpaitalVideoMaterial() || video.GetFloat(VideoAlphaId) < 1f) return;
                // Destination-alpha compositing needs the original background even at full video opacity.
                if (video.GetFloat(DstBlendId) != (float)BlendMode.OneMinusSrcAlpha) return;
#if ABPLAYER_PICO
                if (video.IsKeywordEnabled("ABP_PICO_ROOM_MESH")) return;
#endif
                matrix = screen.localToWorldMatrix;
                if (!FixedVenueAdapter.IsSeated)
                {
                    // LightController can override the material for this renderer.
                    if (renderer.HasPropertyBlock())
                    {
                        depthMask ??= new MaterialPropertyBlock();
                        renderer.GetPropertyBlock(depthMask);
                        if (depthMask.HasFloat(VideoAlphaId) && depthMask.GetFloat(VideoAlphaId) < 1f) return;
                    }
                    else depthMask?.Clear();
                    float MaskValue(int id) => depthMask != null && depthMask.HasFloat(id)
                        ? depthMask.GetFloat(id) : video.GetFloat(id);
                    aspect = Mathf.Min(aspect, MaskValue(AspectId));
                    corner = MaskValue(CornerId);
                    feather = MaskValue(FeatherId);
                }
            }
            Vector2 scale = ComputeOpaqueInterior(aspect, corner, feather);
            if (scale == Vector2.zero) return;
            float radius = underlay ? lastHoleR : ScreenCurvature.ResolveEffectiveRadius(screen);
            float interiorW = Mathf.Abs(size.x) * scale.x;
            float interiorH = Mathf.Abs(size.y) * scale.y;
            SyncDepthMesh(interiorW, interiorH, radius, size);
#if UNITY_ASSERTIONS
            if (radius <= 0f)
            {
                var depthSize = Vector3.Scale(depthMesh.bounds.size, matrix.lossyScale);
                Debug.Assert(Mathf.Abs(depthSize.x - interiorW) < .002f && Mathf.Abs(depthSize.y - interiorH) < .002f,
                    "Flat screen depth must match the opaque interior");
            }
#endif
            // Submit for this eye camera and this frame only. Glass cubemaps
            // and transition captures must still see the complete environment.
            var rp = new RenderParams(screenDepth) { camera = eye, layer = gameObject.layer,
                shadowCastingMode = ShadowCastingMode.Off, receiveShadows = false,
                lightProbeUsage = LightProbeUsage.Off, reflectionProbeUsage = ReflectionProbeUsage.Off };
            Graphics.RenderMesh(rp, depthMesh, 0, matrix);
        }

        void SyncHoleMesh(float screenArcW, float arcW, float height, float radius, Vector3 lossyScale)
        {
            if (!holeMesh) return;
            if (radius <= 0f)
            {
                float normW = Mathf.Abs(lossyScale.x) > 1e-4f && arcW > 1e-4f ? arcW / Mathf.Abs(lossyScale.x) : 1f;
                float normH = Mathf.Abs(lossyScale.y) > 1e-4f && height > 1e-4f ? height / Mathf.Abs(lossyScale.y) : 1f;
                if (lastHoleR <= 0f &&
                    Mathf.Abs(normW - lastHoleNormW) <= 1e-4f &&
                    Mathf.Abs(normH - lastHoleNormH) <= 1e-4f)
                {
                    lastHoleScreenW = screenArcW;
                    lastHoleW = arcW;
                    lastHoleH = height;
                    lastHoleR = 0f;
                    lastHoleScale = lossyScale;
                    return;
                }
                lastHoleNormW = normW;
                lastHoleNormH = normH;
                lastHoleScreenW = screenArcW;
                lastHoleW = arcW;
                lastHoleH = height;
                lastHoleR = 0f;
                lastHoleScale = lossyScale;
                ScreenCurvatureMesh.BuildCurvedHoleQuad(holeMesh, screenArcW, arcW, height, 0f, lossyScale);
                return;
            }
            const float eps = 0.001f;
            if (Mathf.Abs(screenArcW - lastHoleScreenW) <= eps &&
                Mathf.Abs(arcW - lastHoleW) <= eps &&
                Mathf.Abs(height - lastHoleH) <= eps &&
                Mathf.Abs(radius - lastHoleR) <= eps &&
                (lossyScale - lastHoleScale).sqrMagnitude <= eps * eps)
                return;
            lastHoleScreenW = screenArcW;
            lastHoleW = arcW;
            lastHoleH = height;
            lastHoleR = radius;
            lastHoleScale = lossyScale;
            ScreenCurvatureMesh.BuildCurvedHoleQuad(holeMesh, screenArcW, arcW, height, radius, lossyScale);
        }

        void SyncDepthMesh(float arcW, float height, float radius, Vector3 lossyScale)
        {
            if (!depthMesh) return;
            if (radius <= 0f)
            {
                float normW = Mathf.Abs(lossyScale.x) > 1e-4f && arcW > 1e-4f ? arcW / Mathf.Abs(lossyScale.x) : 1f;
                float normH = Mathf.Abs(lossyScale.y) > 1e-4f && height > 1e-4f ? height / Mathf.Abs(lossyScale.y) : 1f;
                if (lastDepthR <= 0f &&
                    Mathf.Abs(normW - lastDepthNormW) <= 1e-4f &&
                    Mathf.Abs(normH - lastDepthNormH) <= 1e-4f)
                {
                    lastDepthW = arcW;
                    lastDepthH = height;
                    lastDepthR = 0f;
                    lastDepthScale = lossyScale;
                    return;
                }
                lastDepthNormW = normW;
                lastDepthNormH = normH;
                lastDepthW = arcW;
                lastDepthH = height;
                lastDepthR = 0f;
                lastDepthScale = lossyScale;
                ScreenCurvatureMesh.BuildCurvedQuad(depthMesh, arcW, height, 0f, lossyScale, 32);
                return;
            }
            const float eps = 0.001f;
            if (Mathf.Abs(arcW - lastDepthW) <= eps &&
                Mathf.Abs(height - lastDepthH) <= eps &&
                Mathf.Abs(radius - lastDepthR) <= eps &&
                (lossyScale - lastDepthScale).sqrMagnitude <= eps * eps)
                return;
            lastDepthW = arcW;
            lastDepthH = height;
            lastDepthR = radius;
            lastDepthScale = lossyScale;
            ScreenCurvatureMesh.BuildCurvedQuad(depthMesh, arcW, height, radius, lossyScale, 32);
        }

        bool FixedAperture()
        {
            if (hardMaterial) return true;
            var shader = Resources.Load<Shader>("Shaders/ABPlayerFixedScreenHole");
            if (!shader || !shader.isSupported) return false;
            hardMaterial = new Material(shader) { hideFlags = HideFlags.DontSave };
            return true;
        }

        // Both targets use world units. Only the aperture's outer feather/halo
        // extends beyond the screen; the video itself must stay unpadded.
        internal static void AlignScreen(Transform screen, Transform aperture, Transform video,
            float padX = 1f, float padY = 1f, float curveRadius = 0f)
        {
            var scale = screen.lossyScale;
            aperture.SetPositionAndRotation(screen.position, screen.rotation);
            aperture.localScale = new Vector3(scale.x * padX, scale.y * padY, scale.z);
            if (!video) return;
            ScreenCurvature.ComputeOverlayPose(screen, curveRadius, out Vector3 pos, out Quaternion rot, out Vector3 videoScale);
            video.SetPositionAndRotation(pos, rot);
            video.localScale = videoScale;
        }

        void LateUpdate()
        {
            if (!holeRenderer || !holeMaterial) return;
            if (!player) player = MyVulkanSurfacePlugin.Instance;
            var screen = Relighted.GetScreenTransform();

            bool envBlocksUnderlay = VirtualEnvironmentManager.RequiresUnderlayHolePunch;
            bool flat = player && player.HasFrame && !player.IsPanoMode.Value &&
                !Relighted.GetNotInFeedOrJustSwitchedToAFeedButNoVideoPlaying();
            bool flatOverlayShown = flat && player.FlatOverlayVisible && !player.UsingMeshVideoOutput;
            if (OccludeRoom && ((flat && player.UsingMeshVideoOutput) || UIController.GetInstance()?.IsPhotoViewing == true))
            {
                var room = RoomForeground;
                if (room && Camera.main)
                    room.DrawForeground(new RenderParams(screenDepth) { camera = Camera.main, layer = gameObject.layer,
                        shadowCastingMode = ShadowCastingMode.Off, receiveShadows = false,
                        lightProbeUsage = LightProbeUsage.Off, reflectionProbeUsage = ReflectionProbeUsage.Off });
            }
            bool active = envBlocksUnderlay && flat && screen && !VirtualEnvironmentManager.ScreenHiddenForTransition;
            bool chromaMeshPassthrough = active && player.IsPortraitPassthroughActive && player.UsingMeshVideoOutput &&
                !player.FlatOverlayVisible && player.VideoTexture && CanCompositeChromaHoleToPassthrough();
            SyncChromaMeshPassthroughBlend(chromaMeshPassthrough);
            SyncAperture(screen, active, flatOverlayShown, chromaMeshPassthrough);
            // The depth shader biases away from each eye. Nearer scenery still passes when occlusion is enabled.
            if (active) DrawScreenDepth(screen, flatOverlayShown);
        }

        static bool CanCompositeChromaHoleToPassthrough()
        {
#if ABPLAYER_PICO
            return Application.isEditor ||
                   (ByteDance.PICO.OpenXR.PassthroughFeature.isExtensionEnable && !PicoRoomFeature.IsVideoAlphaRejected);
#else
            return true;
#endif
        }

        void SyncChromaMeshPassthroughBlend(bool active)
        {
            var video = Relighted.GetSpaitalVideoMaterial();
            if (!video)
            {
                if (!active) chromaMeshBlendApplied = false;
                return;
            }
            if (active)
            {
                if (!chromaMeshBlendApplied)
                {
                    savedVideoScreenZTest = video.HasProperty(ScreenZTestId)
                        ? video.GetFloat(ScreenZTestId)
                        : (float)CompareFunction.LessEqual;
                    chromaMeshBlendApplied = true;
                }
                // Match holeMaterial / hardMaterial ZTest so foreground scenery either occludes BOTH hole and actor
                // (OcclusionEnabled / FixedVenue) or neither (Always), preventing transparent punches through actors.
                float targetZTest = FixedVenueAdapter.IsSeated
                    ? (float)CompareFunction.LessEqual
                    : (float)(OcclusionEnabled ? CompareFunction.LessEqual : CompareFunction.Always);
                if (video.HasProperty(ScreenZTestId))
                    video.SetFloat(ScreenZTestId, targetZTest);
                video.SetFloat(SrcBlendId, (float)BlendMode.One);
                video.SetFloat(DstBlendId, (float)BlendMode.One);
                video.SetFloat(SrcBlendAlphaId, (float)BlendMode.One);
                video.SetFloat(DstBlendAlphaId, (float)BlendMode.One);
                video.SetFloat(PremultiplyAlphaId, 1f);
            }
            else if (chromaMeshBlendApplied)
            {
                chromaMeshBlendApplied = false;
                if (video.HasProperty(ScreenZTestId))
                    video.SetFloat(ScreenZTestId, savedVideoScreenZTest);
                video.SetFloat(SrcBlendId, (float)BlendMode.SrcAlpha);
                video.SetFloat(DstBlendId, (float)BlendMode.OneMinusSrcAlpha);
                video.SetFloat(SrcBlendAlphaId, (float)BlendMode.One);
                video.SetFloat(DstBlendAlphaId, (float)BlendMode.OneMinusSrcAlpha);
                video.SetFloat(PremultiplyAlphaId, 0f);
            }
        }

        void OnDisable()
        {
            SyncChromaMeshPassthroughBlend(false);
        }

        void SyncAperture(Transform screen, bool active, bool flatOverlayShown, bool chromaMeshPassthrough = false)
        {
            bool punchHole = flatOverlayShown || chromaMeshPassthrough;
            bool drawSkirt = false;
            Transform video = null;
#if ABPLAYER_PICO
            if (flatOverlayShown) video = player.PicoVideoPlane;
            drawSkirt = active && !chromaMeshPassthrough && !player.IsPortraitPassthroughActive && player.UsingMeshVideoOutput &&
                !player.FlatOverlayVisible && player.VideoTexture && Relighted.IsVideoFeatherEnabled() &&
                (Relighted.GetOutwardFeatherMode() || VirtualEnvironmentManager.Instance.FilmLinkEnabled);
#endif

            if (!active || (!punchHole && !drawSkirt))
            {
                if (holeRenderer.enabled) holeRenderer.enabled = false;
                return;
            }

            Vector3 lossy = screen.lossyScale;
            float curveRadius = player ? player.ResolveDisplayedFlatCurveRadius(screen) : ScreenCurvature.ResolveEffectiveRadius(screen);
            if (FixedVenueAdapter.IsSeated)
            {
                if (!FixedAperture()) { holeRenderer.enabled = false; return; }
                if (holeRenderer.sharedMaterial != hardMaterial) holeRenderer.sharedMaterial = hardMaterial;
                AlignScreen(screen, transform, video, 1f, 1f, curveRadius);
                float seatedW = Mathf.Abs(lossy.x);
                SyncHoleMesh(seatedW, seatedW, Mathf.Abs(lossy.y), curveRadius, lossy);
                hardMaterial.SetFloat(AlphaId, Relighted.GetCurrentFlatVideoVisualAlpha());
                holeRenderer.enabled = true;
                return;
            }
            holeMaterial.SetFloat(ScreenZTestId, (float)(OcclusionEnabled ? CompareFunction.LessEqual : CompareFunction.Always));
            var material = holeMaterial;
#if ABPLAYER_PICO
            // Mesh video carries its own alpha. Only draw the RGB skirt behind it, never erase the environment.
            if (drawSkirt)
            {
                if (!meshSkirt)
                    meshSkirt = new Material(Resources.Load<Shader>("Shaders/ABPlayerPhotoEnvironmentSkirt")) { hideFlags = HideFlags.DontSave };
                material = meshSkirt;
            }
#endif
            if (holeRenderer.sharedMaterial != material) holeRenderer.sharedMaterial = material;
            float w = Mathf.Max(0.05f, Mathf.Abs(lossy.x));
            float h = Mathf.Max(0.05f, Mathf.Abs(lossy.y));
            float aspect = Mathf.Clamp(w / h, 0.2f, 5f);

            var sync = Relighted.GetSyncShaderVariable();
            float relightBlend = sync ? Mathf.Clamp01(sync.CurrentRelightBlend) : (Relighted.GetImmersiveRelightMode() ? 1f : 0f);
            float intensity = Mathf.Clamp01(Relighted.GetExternalIntensity());
            float dim = 1f - intensity;
            float visualAlpha = Relighted.GetCurrentFlatVideoVisualAlpha();

            bool featherEnabled = Relighted.IsVideoFeatherEnabled();
            // Unify both original and outward feather geometry in screen-local scale (matching FlatVideo.frag,
            // SpatialVideoGlowing, and CatalogPhotos) so UIParent's default 0.58 scale or shrinking the screen
            // never inflates normalized corner/feather ratios.
            ComputeHoleFeatherMetrics(
                screen.localScale.y, aspect, relightBlend, intensity,
                featherEnabled, !chromaMeshPassthrough && Relighted.GetOutwardFeatherMode(),
                out float cornerNorm, out float effectiveFeatherNorm, out bool outwardMode);

            var envMgr = VirtualEnvironmentManager.Instance;
            bool allowHalo = !chromaMeshPassthrough && featherEnabled && envMgr != null &&
                envMgr.FilmLinkEnabled && VirtualEnvironmentManager.IsVirtualEnvironmentEffectivelyVisible;
            var filteredTex = Relighted.GetFilteredSmooth32Texture();
            float glowStrength = allowHalo && filteredTex
                ? Mathf.Lerp(0.06f, 0.16f, relightBlend) * Mathf.Lerp(0.75f, 1.10f, dim)
                : 0f;
            float glowReach = Mathf.Lerp(0.34f, 0.54f, relightBlend);
            bool enableOutwardPass = !chromaMeshPassthrough && outwardMode && visualAlpha > 0.001f;
            bool enableHaloPass = !chromaMeshPassthrough && glowStrength > 0.001f && visualAlpha > 0.001f;

            // Tighten the quad pad to the active shader reach (0 when neither skirt nor halo runs)
            // and skip unused passes so Adreno avoids full-quad transparent overdraw on Pass 1/2/3.
            float pad = h * ComputeEffectivePadRatio(enableOutwardPass, enableHaloPass, glowReach);
            float padScaleX = (w + 2f * pad) / w;
            float padScaleY = (h + 2f * pad) / h;

            AlignScreen(screen, transform, video, padScaleX, padScaleY, curveRadius);
            SyncHoleMesh(w, w * padScaleX, h * padScaleY, curveRadius, transform.localScale);

            material.SetFloat(AspectId, aspect);
            material.SetVector(QuadScaleId, new Vector4(padScaleX, padScaleY, 0f, 0f));
            material.SetFloat(CornerId, cornerNorm);
            material.SetFloat(FeatherId, effectiveFeatherNorm);
            material.SetFloat(OutwardPadId, outwardMode ? 1f : 0f);
            material.SetFloat(AlphaId, visualAlpha);
            if (filteredTex) material.SetTexture(FilteredSmooth32TexId, filteredTex);
            material.SetFloat(GlowStrengthId, glowStrength);
            material.SetFloat(GlowReachId, glowReach);
            if (material == holeMaterial)
            {
                holeMaterial.SetShaderPassEnabled("OutwardSkirt", enableOutwardPass);
                holeMaterial.SetShaderPassEnabled("AmbientHalo", enableHaloPass);
                bool roomWindows = VirtualEnvironmentManager.RoomWindowsVisible;
                holeMaterial.SetFloat(PortalMaskId, roomWindows ? 64f : 0f);
                holeMaterial.SetFloat(PortalCompId, (float)(roomWindows ? CompareFunction.Equal : CompareFunction.Always));
            }

            if (!holeRenderer.enabled) holeRenderer.enabled = true;
        }

        void OnDestroy()
        {
            SyncChromaMeshPassthroughBlend(false);
            if (screenDepth)
            {
                if (Application.isPlaying) Destroy(screenDepth);
                else DestroyImmediate(screenDepth);
            }
#if ABPLAYER_PICO
            if (meshSkirt) Destroy(meshSkirt);
#endif
            if (hardMaterial)
            {
                if (Application.isPlaying) Destroy(hardMaterial);
                else DestroyImmediate(hardMaterial);
            }
            if (holeMaterial)
            {
                if (Application.isPlaying) Destroy(holeMaterial);
                else DestroyImmediate(holeMaterial);
                holeMaterial = null;
            }
            if (holeMesh)
            {
                if (Application.isPlaying) Destroy(holeMesh);
                else DestroyImmediate(holeMesh);
                holeMesh = null;
            }
            if (depthMesh)
            {
                if (Application.isPlaying) Destroy(depthMesh);
                else DestroyImmediate(depthMesh);
                depthMesh = null;
            }
        }
    }
}
