using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
#if ABPLAYER_PICO
using Unity.Jobs;
using PipelineStates = UnityEngine.Experimental.Rendering.GraphicsStateCollection;
#endif

namespace ABPlayer
{
    /// <summary>
    /// One spatial dissolve below the screen. The destination is live. Capture the
    /// outgoing scenery one face per frame, or use the real MR underlay directly.
    /// </summary>
    internal sealed class VirtualEnvironmentTransition : MonoBehaviour
    {
        const string ShaderResourcePath = "Shaders/ABPlayerEnvironmentTransition";
        const float DomeRadiusMetres = 2f;
        const float RevealSeconds = 0.78f;
        const float CodeRainSeconds = 1.05f;
        const float ReturnSeconds = 0.35f;
        const int CubeSize = 512;
        static readonly int ProgressId = Shader.PropertyToID("_Progress");
        static readonly int SourceId = Shader.PropertyToID("_SourceCube");
        static readonly int RadianceId = Shader.PropertyToID("_Radiance");

        Mesh domeMesh;
        Material domeMaterial;
        MeshRenderer domeRenderer;
        RenderTexture snapshot;
        Vector3 captureOrigin;
        int capturedFaces;
        bool captureFailed;
        float elapsed, duration;
#if ABPLAYER_PICO
        float releaseAfter;
        bool loadingCapture;
        float firstFaceAt;
        readonly HashSet<string> drawn = new();
        readonly List<Renderer> deferred = new();
        string staging;

        // The headset uses two different render targets for the eyes and the
        // glass cubemap. Warm the actual Vulkan states without loading rooms,
        // moving the camera or issuing a hidden draw during playback.
        internal const string PipelinePath = "Environments/PicoEnvironments";
        JobHandle pendingWarmup;
        bool pipelinesReady;
#if ABPLAYER_FIELD_DEBUG
        internal int WarmedStates { get; private set; }
#endif

        // A transition, playback start or a missed frame interrupts the idle
        // window. Do not compete with the decoder, or wait on a job on click.
        internal struct WarmupBudget
        {
            float stable;
            internal bool Step(bool idle, float dt)
            {
                stable = idle && dt > 0f && dt < .020f ? Mathf.Min(.5f, stable + dt) : 0f;
                return stable >= .5f;
            }
        }

        System.Collections.IEnumerator PreparePipelines()
        {
            var budget = new WarmupBudget();
            PipelineStates states = null;
#if ABPLAYER_FIELD_DEBUG
            double start = 0;
            float peak = 0f;
#endif
            while (true)
            {
                var manager = VirtualEnvironmentManager.Instance;
                bool idle = OVRManager.hasVrFocus && manager && !manager.IsTransitioning && !manager.IsHiddenForPano &&
                    PlayerApp.GetViewModel()?.CurrentView.Value?.IsPanelView == true &&
                    CatalogHomeView.Instance?.IsPhotoOpen != true;
                if (!budget.Step(idle, Time.unscaledDeltaTime))
                {
                    yield return null;
                    continue;
                }
                if (!states)
                {
                    var request = Resources.LoadAsync<PipelineStates>(PipelinePath);
                    yield return request;
                    states = request.asset as PipelineStates;
                    if (!states || states.graphicsDeviceType != SystemInfo.graphicsDeviceType ||
                        states.runtimePlatform != Application.platform || states.totalGraphicsStateCount == 0)
                    {
                        Debug.LogWarning("[ABPlayerEnv] No matching graphics states. Using staged draws.");
                        yield break;
                    }
#if ABPLAYER_FIELD_DEBUG
                    start = Time.realtimeSinceStartupAsDouble;
#endif
                    continue;
                }
                if (states.isWarmedUp) break;
                int done = states.completedWarmupCount;
                pendingWarmup = states.WarmUpProgressively(1);
                JobHandle.ScheduleBatchedJobs();
                do
                {
                    yield return null;
                    if (Time.unscaledDeltaTime >= .020f) budget = default;
#if ABPLAYER_FIELD_DEBUG
                    peak = Mathf.Max(peak, Time.unscaledDeltaTime);
#endif
                } while (!pendingWarmup.IsCompleted);
                pendingWarmup.Complete();
#if ABPLAYER_FIELD_DEBUG
                WarmedStates = states.completedWarmupCount;
#endif
                if (states.isWarmedUp || states.completedWarmupCount <= done) break;
            }
            pipelinesReady = states.isWarmedUp;
#if ABPLAYER_FIELD_DEBUG
            Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, this,
                "[ABPlayerEnv] pipelines ready={0}/{1} elapsedMs={2:F1} peakMs={3:F1}",
                states.completedWarmupCount, states.totalGraphicsStateCount, (Time.realtimeSinceStartupAsDouble-start)*1000, peak*1000);
#endif
        }

        internal void ClearDrawn(string id)
        {
            if (!string.IsNullOrEmpty(id)) drawn.Remove(id);
        }

        // PICO creates graphics pipelines on their first actual draw. Spread
        // different materials across frames in the eye target under the opaque
        // source. External creator AssetBundles carry shaders absent from the
        // built-in pipeline cache, so stage their cold draws even after built-in
        // warmup completes (while skipping any caller-excluded screen renderer).
        internal void StageMaterials(GameObject root, Renderer excluded = null)
        {
            if (!Destination || staging != null || drawn.Contains(Destination.id) ||
                (pipelinesReady && !Destination.usesRoomWindows && !Destination.IsExternal)) return;
            staging = Destination.id;
            root.GetComponentsInChildren(false, deferred);
            for (int i = deferred.Count - 1; i >= 0; --i)
            {
                var r = deferred[i];
                if (!r || r == excluded || !r.enabled || r.forceRenderingOff) deferred.RemoveAt(i);
                else r.forceRenderingOff = true;
            }
            DrawNextMaterial();
        }

        bool DrawNextMaterial()
        {
            if (staging == null) return false;
            Material next = null;
            bool selected = false;
            for (int i = deferred.Count - 1; i >= 0; --i)
            {
                var r = deferred[i];
                if (r)
                {
                    if (!selected) { next = r.sharedMaterial; selected = true; }
                    if (r.sharedMaterial != next) continue;
                    r.forceRenderingOff = false;
                }
                deferred.RemoveAt(i);
            }
            if (selected) return true;
            drawn.Add(staging);
            staging = null;
            return false;
        }

        void CancelStaging()
        {
            foreach (var r in deferred)
                if (r) r.forceRenderingOff = false;
            deferred.Clear();
            staging = null;
        }

        // A cold resource can take much longer than a six-frame capture. Do
        // not reveal from a stale viewpoint after a delay or a large head move.
        internal static bool StaleCapture(float age, Vector3 movement) =>
            age > .25f || movement.sqrMagnitude > .10f * .10f;

        // Allocate on hover and reuse the storage, never the contents. A tour
        // through the picker should not allocate a new six-face target per click.
        public void WarmStorage()
        {
            if (!domeRenderer || IsTransitioning || capturedFaces != 0) return;
            if (!EnsureSnapshot()) DiscardSource();
            releaseAfter = Time.unscaledTime + 6f;
        }

        void Update()
        {
            if (snapshot && !IsTransitioning && capturedFaces == 0 && Time.unscaledTime >= releaseAfter)
                DiscardSource();
        }
#endif

        public VirtualEnvironmentDescriptor Destination { get; private set; }
        public bool IsTransitioning => Destination != null;
        public bool NeedsPassthrough { get; private set; }
        public float NormalizedProgress => IsTransitioning ? Mathf.Clamp01(elapsed / duration) : 0f;
        public int StageIndex => !IsTransitioning ? -1 : NormalizedProgress < 0.30f ? 0 : NormalizedProgress < 0.60f ? 1 : 2;

        internal void Initialize()
        {
            gameObject.layer = 0; // Default layer: never captured by layer-20 environment glass camera
            var shader = Resources.Load<Shader>(ShaderResourcePath);
            if (!shader)
            {
                Debug.LogWarning("[ABPlayerEnv] Missing shader Resources/" + ShaderResourcePath);
                return;
            }

            domeMesh = BuildSphereMesh(DomeRadiusMetres, 36, 24);
            var filter = gameObject.AddComponent<MeshFilter>();
            filter.sharedMesh = domeMesh;

            domeMaterial = new Material(shader) { hideFlags = HideFlags.DontSave };
            domeRenderer = gameObject.AddComponent<MeshRenderer>();
            domeRenderer.sharedMaterial = domeMaterial;
            domeRenderer.shadowCastingMode = ShadowCastingMode.Off;
            domeRenderer.receiveShadows = false;
            domeRenderer.lightProbeUsage = LightProbeUsage.Off;
            domeRenderer.reflectionProbeUsage = ReflectionProbeUsage.Off;
            domeRenderer.enabled = false;
#if ABPLAYER_PICO && !UNITY_EDITOR
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Vulkan)
                StartCoroutine(PreparePipelines());
#endif
        }

        bool EnsureSnapshot()
        {
            if (!snapshot)
            {
                snapshot = new RenderTexture(CubeSize, CubeSize, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB)
                {
                    name = "ABPlayer outgoing environment",
                    dimension = TextureDimension.Cube,
                    useMipMap = false,
                    filterMode = FilterMode.Bilinear,
                    hideFlags = HideFlags.DontSave
                };
            }
            return snapshot.IsCreated() || snapshot.Create();
        }

        // Do not hide or freeze the source while a resource is loading.
        // Keep one origin for all six faces, even when the viewer moves.
        public bool PrepareSource(VirtualEnvironmentGlassCapture glass, Vector3 eye, bool loading = false)
        {
#if ABPLAYER_PICO
            if (loadingCapture && !loading)
            {
                loadingCapture = false;
                if (StaleCapture(Time.unscaledTime - firstFaceAt, eye - captureOrigin)) capturedFaces = 0;
            }
#endif
            if (capturedFaces == 6 || captureFailed || !domeRenderer) return true;
            if (capturedFaces == 0)
            {
#if ABPLAYER_PICO
                loadingCapture = loading;
                firstFaceAt = Time.unscaledTime;
#endif
                captureOrigin = eye;
                captureFailed = !EnsureSnapshot();
            }
            if (!captureFailed && glass && glass.CaptureFace(snapshot, captureOrigin, capturedFaces))
                capturedFaces++;
            else
                captureFailed = true;
            // Separate the last face from Instantiate and OnEnable.
            return false;
        }

        public void DiscardSource()
        {
#if ABPLAYER_PICO
            loadingCapture = false;
#endif
            capturedFaces = 0;
            captureFailed = false;
            if (domeMaterial) domeMaterial.SetTexture(SourceId, null);
            if (!snapshot) return;
            snapshot.Release();
            if (Application.isPlaying) Destroy(snapshot);
            else DestroyImmediate(snapshot);
            snapshot = null;
        }

        public bool Begin(VirtualEnvironmentDescriptor from, VirtualEnvironmentDescriptor to,
            Vector3 heading, float floorY, bool codeRain)
        {
            // A cubemap cannot capture the real room behind the windows.
            bool cross = !from.isPassthrough && !from.usesRoomWindows && !to.isPassthrough;
            if (!domeRenderer || !domeMaterial || (cross && (capturedFaces != 6 || !snapshot || !snapshot.IsCreated())))
            {
                DiscardSource();
                return false;
            }

            Destination = to;
            NeedsPassthrough = !cross;
            duration = to.isPassthrough ? ReturnSeconds : codeRain ? CodeRainSeconds : RevealSeconds;
            elapsed = 0f;

            float roomRadius = from.id == "crystal-grotto" ? 6f : 0f;
            Vector3 flat = Vector3.ProjectOnPlane(heading, Vector3.up);
            if (flat.sqrMagnitude < 0.001f) flat = Vector3.forward;
            flat.Normalize();
            domeMaterial.SetVector("_Heading", new Vector4(flat.x, flat.z, floorY, roomRadius));
            domeMaterial.SetVector("_Capture", captureOrigin);
            domeMaterial.SetColor("_Accent", to.accentColor);
            domeMaterial.SetFloat("_Profile", Profile(to.id));
            domeMaterial.SetFloat("_Mode", cross ? 1f : to.isPassthrough ? -1f : 0f);
            domeMaterial.SetInt("_SrcAlpha", (int)(cross ? BlendMode.One : BlendMode.Zero));
            if (cross) domeMaterial.SetTexture(SourceId, snapshot);
            if (codeRain) domeMaterial.EnableKeyword("ABP_CODE_RAIN");
            else domeMaterial.DisableKeyword("ABP_CODE_RAIN");
            domeRenderer.enabled = true;
            UpdateDome();
            return true;
        }

        static int Profile(string id)
        {
            switch (id)
            {
                case "crystal-grotto": return 1;
                case "cloud-sea": return 2;
                case "obsidian-lake": return 3;
                case "mist-meadow-wheat": return 4;
                case "mist-meadow": return 5;
                case "exhibit-07": return 6;
                case "ktv":
                case "table-08": return 7;
                case "on-air": return 8;
                case "rain-crossing": return 9;
                case "lecture-301": return 6; // Sunlight crosses the desks from the windows.
                case "starsea": return 10;
                default: return 0;
            }
        }

        public bool Advance(bool superseded)
        {
#if ABPLAYER_PICO
            if (superseded) CancelStaging();
            else if (DrawNextMaterial())
            {
                UpdateDome();
                return false;
            }
#endif
            // Finish the existing motion faster on retarget. Never restart at zero
            // over a partially revealed world. Only the latest request will follow.
            float dt = Mathf.Min(Time.unscaledDeltaTime, 0.05f);
            // Cancel a return in place. The outgoing scene is still live, so there
            // is no reason to destroy it or expose the full real room for one frame.
            bool retract = superseded && Destination.isPassthrough;
            elapsed += dt * (retract ? -1.6f : superseded ? 3.5f : 1f);
            if (elapsed >= duration || (retract && elapsed <= 0f))
            {
                Stop();
                return true;
            }
            UpdateDome();
            return false;
        }

        void UpdateDome()
        {
            var eye = ResolveEyeTransform();
            transform.SetPositionAndRotation(eye ? eye.position : Vector3.zero, Quaternion.identity);
            domeMaterial.SetFloat(ProgressId, NormalizedProgress);
            float catalogRadiance = Relighted.GetBrowsingEnvironmentLight();
            float playbackRadiance = Mathf.Lerp(.24f, 1f, Mathf.Clamp01(Relighted.GetExternalIntensity()));
            domeMaterial.SetFloat(RadianceId, Mathf.Lerp(catalogRadiance, playbackRadiance, VirtualEnvironmentManager.PlaybackLightBlend));
        }

        public void Stop()
        {
#if ABPLAYER_PICO
            CancelStaging();
            bool reuse = Destination && !Destination.isPassthrough && snapshot && capturedFaces == 6;
#endif
            Destination = null;
            NeedsPassthrough = false;
            if (domeRenderer) domeRenderer.enabled = false;
#if ABPLAYER_PICO
            if (reuse)
            {
                capturedFaces = 0;
                domeMaterial.SetTexture(SourceId, null);
                releaseAfter = Time.unscaledTime + 6f;
                return;
            }
#endif
            DiscardSource();
        }

        static Transform ResolveEyeTransform()
        {
            var rig = ABPlayer.Interaction.CommonData.GetOVRCameraRig();
            if (rig && rig.centerEyeAnchor) return rig.centerEyeAnchor;
            return Camera.main ? Camera.main.transform : null;
        }

        static Mesh BuildSphereMesh(float radius, int lonSegments, int latSegments)
        {
            var verts = new List<Vector3>((lonSegments + 1) * (latSegments + 1));
            var tris = new List<int>(lonSegments * latSegments * 6);

            for (int y = 0; y <= latSegments; y++)
            {
                float v = (float)y / latSegments;
                float phi = (v - 0.5f) * Mathf.PI;
                float cosPhi = Mathf.Cos(phi);
                float sinPhi = Mathf.Sin(phi);
                for (int x = 0; x <= lonSegments; x++)
                {
                    float u = (float)x / lonSegments;
                    float theta = u * Mathf.PI * 2f;
                    verts.Add(new Vector3(
                        Mathf.Sin(theta) * cosPhi * radius,
                        sinPhi * radius,
                        Mathf.Cos(theta) * cosPhi * radius));
                }
            }

            int stride = lonSegments + 1;
            for (int y = 0; y < latSegments; y++)
            {
                for (int x = 0; x < lonSegments; x++)
                {
                    int i0 = y * stride + x;
                    int i1 = i0 + 1;
                    int i2 = i0 + stride;
                    int i3 = i2 + 1;
                    tris.Add(i0); tris.Add(i2); tris.Add(i1);
                    tris.Add(i1); tris.Add(i2); tris.Add(i3);
                }
            }

            var mesh = new Mesh { name = "ABPlayer Environment Transition Dome", hideFlags = HideFlags.DontSave };
            mesh.SetVertices(verts);
            mesh.SetTriangles(tris, 0);
            mesh.RecalculateBounds();
            return mesh;
        }

        void OnDestroy()
        {
#if ABPLAYER_PICO
            pendingWarmup.Complete();
            CancelStaging();
#endif
            DiscardSource();
            if (domeMaterial)
            {
                if (Application.isPlaying) Destroy(domeMaterial);
                else DestroyImmediate(domeMaterial);
                domeMaterial = null;
            }
            if (domeMesh)
            {
                if (Application.isPlaying) Destroy(domeMesh);
                else DestroyImmediate(domeMesh);
                domeMesh = null;
            }
        }
    }
}
