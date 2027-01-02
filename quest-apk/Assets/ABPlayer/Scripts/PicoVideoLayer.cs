#if ABPLAYER_PICO
using System;
using System.Runtime.InteropServices;
using UnityEngine;
using ByteDance.PICO.XR;

namespace ABPlayer
{
    // SDK 6.3.2's component fixes external Android surfaces at 1024x1024.
    // Use the same public render API, but allocate the actual video dimensions.
    [DefaultExecutionOrder(110)] // LateUpdate fallback follows EnvironmentScreenHole (105).
    public sealed class PicoVideoLayer : MonoBehaviour
    {
        public int externalSurfaceWidth, externalSurfaceHeight, compositionDepth = -1;
        public Vector4 colorScale = Vector4.one, colorOffset;
        public bool hidden;
        public IntPtr externalSurfaceObject { get; private set; }
        public int LayerId { get; private set; }
        public int layerId => LayerId; // XrReplay
        public event Action externalSurfaceObjectCreated;
        public event Action<PicoVideoLayer> Failed;
        public bool Panorama { get; set; }
        public bool Cylinder { get; set; }
        public Rect Destination { get; set; } = new Rect(0, 0, 1, 1);
        public HdrSurfaceFormat SurfaceFormat { get; set; } = HdrSurfaceFormat.Rgba8;
        public HdrOutputTransfer HdrOutput { get; set; } = HdrOutputTransfer.Sdr;
        public ulong VulkanFormatOverride { get; set; }

        static readonly float[] Identity = { 1,0,0, 0,1,0, 0,0,1, 1,0,0, 0,1,0, 0,0,1 };
        PXR_CompositionLayer.OverlayShape Shape => Panorama
            ? PXR_CompositionLayer.OverlayShape.Equirect
            : (Cylinder ? PXR_CompositionLayer.OverlayShape.Cylinder : PXR_CompositionLayer.OverlayShape.Quad);
        IntPtr submit;
        bool bound, failed;
        int warmupFrames;
        IntPtr pendingSurface;
        public bool IsBound => bound && !failed;
        public bool HasSwappedFrame => bound && packing != 0 && !failed;
        public int Packing => packing;
        bool reportedSubmission;
        int submitErrors, lastRenderCallback = -1;
        double nextStatus;

        // The SDK bool wrapper reports only -8; other runtime failures would
        // otherwise look like successful submissions and leave the picture hidden.
        [DllImport(PXR_Plugin.PXR_PLATFORM_DLL, CallingConvention = CallingConvention.Cdecl)]
        static extern int Pxr_SubmitLayerQuad(IntPtr layer);
        [DllImport(PXR_Plugin.PXR_PLATFORM_DLL, CallingConvention = CallingConvention.Cdecl)]
        static extern int Pxr_SubmitLayerCylinder(IntPtr layer);
        [DllImport(PXR_Plugin.PXR_PLATFORM_DLL, CallingConvention = CallingConvention.Cdecl)]
        static extern int Pxr_SubmitLayerEquirect(IntPtr layer);
        static readonly System.Collections.Generic.List<PicoVideoLayer> activeLayers = new();
        static bool qualitySupersampling = true;
        int packing, lastFrame = -1, lateUpdatedFrame = -1;
        double deadline, statsStart, statsLastSubmit;
        int statsSubmissions;
        long statsSubmitTicks;
#if ABPLAYER_FIELD_DEBUG
        int surfaceAttempts;
        double createdAt;
        void TraceSurface(string phase, int code = 0)
        {
            if (FieldDebug.PicoFieldTrace.Current == null) return;
            FieldDebug.FieldDebugRecorder.RecordCustomEvent("pico_surface", new {
                phase, id = LayerId, code, surfaceAttempts, warmupFrames, Panorama,
                externalSurfaceWidth, externalSurfaceHeight,
                ageMs = Math.Round((Time.realtimeSinceStartupAsDouble - createdAt) * 1000, 2)
            });
        }
#endif

        void OnEnable()
        {
            if (!activeLayers.Contains(this)) activeLayers.Add(this);
            lateUpdatedFrame = -1;
            if (Application.platform != RuntimePlatform.Android) return;
            deadline = 0;
            failed = reportedSubmission = false;
            submitErrors = 0;
            Application.onBeforeRender += BeforeRender;
            Camera.onPreCull += Render;
            Camera.onPreRender += Render;
            UnityEngine.Rendering.RenderPipelineManager.beginCameraRendering += RenderSrp;
        }

        void OnApplicationFocus(bool focused)
        {
            if (!focused) deadline = 0;
        }

        void Update()
        {
            if (Application.platform != RuntimePlatform.Android || failed) return;
            if (bound || externalSurfaceObjectCreated == null)
            {
                if (HasSwappedFrame && Time.realtimeSinceStartupAsDouble >= nextStatus &&
                    (hidden || colorScale.w <= 0 || Time.frameCount - lastFrame > 3))
                {
                    nextStatus = Time.realtimeSinceStartupAsDouble + 3;
                    Debug.Log($"[PicoVideo] pending id={LayerId} hidden={hidden} alpha={colorScale.w:F2} " +
                        $"main={Camera.main != null} callback={lastRenderCallback} frame={Time.frameCount} " +
                        $"xr={PicoRoomFeature.SessionState} video={OVRManager.CanSubmitVideo}");
                }
                return;
            }
            // First-run permission dialogs may suspend drawing for longer than the bind timeout.
            if (!Application.isFocused || (OVRManager.instance && !OVRManager.hasVrFocus))
            {
                deadline = 0;
                return;
            }
            double now = Time.realtimeSinceStartupAsDouble;
            if (deadline == 0) deadline = now + 3;
            if (now >= deadline)
            {
                Reject("Android surface or EGL timeout");
                return;
            }
            if (externalSurfaceObject != IntPtr.Zero) return;
            try
            {
                // Let the runtime consume two layer submissions before the decoder
                // queues its first image. Publishing the JNI handle earlier lets
                // another route bind it while the compositor is still starting.
                if (pendingSurface != IntPtr.Zero)
                {
                    if (warmupFrames >= 2)
                    {
                        externalSurfaceObject = pendingSurface;
#if ABPLAYER_FIELD_DEBUG
                        TraceSurface("bind");
#endif
                        externalSurfaceObjectCreated.Invoke();
                    }
                    return;
                }
                if (LayerId == 0)
                {
                    LayerId = ++PXR_CompositionLayer.overlayID;
#if ABPLAYER_FIELD_DEBUG
                    createdAt = now;
                    surfaceAttempts = 0;
                    TraceSurface("create");
#endif
                    ulong format = VulkanFormatOverride != 0UL
                        ? VulkanFormatOverride
                        : (ulong)(QualitySettings.activeColorSpace == ColorSpace.Linear
                            ? PXR_CompositionLayer.ColorForamt.VK_FORMAT_R8G8B8A8_SRGB
                            : PXR_CompositionLayer.ColorForamt.VK_FORMAT_R8G8B8A8_UNORM);
                    if (SurfaceFormat != HdrSurfaceFormat.Rgba8 || HdrOutput != HdrOutputTransfer.Sdr)
                    {
                        Debug.Log($"[PicoHdr] createLayer id={LayerId} shape={Shape} {externalSurfaceWidth}x{externalSurfaceHeight} " +
                            $"fmt={SurfaceFormat} vkFmt={format} hdr={HdrOutput}");
                    }
                    PXR_Plugin.Render.UPxr_CreateLayerParam(new PxrLayerParam
                    {
                        layerId = LayerId, layerShape = Shape,
                        layerType = PXR_CompositionLayer.OverlayType.Underlay,
                        layerLayout = PXR_CompositionLayer.LayerLayout.Mono,
                        format = format, width = (uint)externalSurfaceWidth, height = (uint)externalSurfaceHeight,
                        sampleCount = 1, faceCount = 1, arraySize = 1, mipmapCount = 1,
                        // A single Surface. Eye selection uses only imageRect, never the additional 3D split flag.
                        layerFlags = (uint)PxrLayerCreateFlags.PxrLayerFlagAndroidSurface
                    });
                    submit = Marshal.AllocHGlobal(Panorama
                        ? Marshal.SizeOf<PxrLayerEquirect2>()
                        : (Cylinder ? Marshal.SizeOf<PxrLayerCylinder2>() : Marshal.SizeOf<PxrLayerQuad2>()));
                    // UPxr_CreateLayerParam dispatches PICO_CreateLayer asynchronously to the render thread;
                    // wait until a subsequent frame before querying UPxr_GetLayerAndroidSurface.
                    return;
                }
                IntPtr surface = IntPtr.Zero;
                int result = PXR_Plugin.Render.UPxr_GetLayerAndroidSurface(LayerId, 0, ref surface);
#if ABPLAYER_FIELD_DEBUG
                ++surfaceAttempts;
                if (result == 0 && surface != IntPtr.Zero) TraceSurface("ready");
                else if (surfaceAttempts == 1) TraceSurface("retry", result);
#endif
                if (result != 0 || surface == IntPtr.Zero) return;
                pendingSurface = surface;
            }
            catch (Exception e) { Reject(e.Message); }
        }

        // The GL thread acknowledges the EGL dimensions, then reports changes in
        // packing only after a successful swap, including depth and track handoffs.
        public void Acknowledge(int state)
        {
            if (failed) return;
#if ABPLAYER_FIELD_DEBUG
            if (!bound || state != packing) TraceSurface("egl", state);
#endif
            if (state < 0) { Reject("EGL bind, size or swap failure"); return; }
            bound = true;
            if ((state == 1 || state == 2) && state != packing)
            {
                packing = state;
                statsStart = 0;
                int eyeDiv = (!Panorama && packing == 1 && externalSurfaceWidth >= 4 && (externalSurfaceWidth & 1) == 0) ? 2 : packing;
                Debug.Log($"[PicoVideo] {Shape} id={LayerId} eye={externalSurfaceWidth / eyeDiv}x{externalSurfaceHeight} packing={packing}");
            }
        }

        void Reject(string reason)
        {
            if (failed) return;
#if ABPLAYER_FIELD_DEBUG
            TraceSurface("reject");
#endif
            failed = true;
            Debug.LogWarning($"[PICO video] {Shape} id={LayerId} {externalSurfaceWidth}x{externalSurfaceHeight}: {reason}");
            Failed?.Invoke(this);
        }

        // OpenXR single-pass does not guarantee an eye-specific pre-render callback.
        // Submit one stereo layer from the tracked center pose, independently of the active eye.
        // Unity XR invokes onBeforeRender once in PreLateUpdate (before LateUpdate aligns
        // EnvironmentScreenHole and PicoVideoPlane) and again in PostLateUpdate right before rendering.
        // Gate on lateUpdatedFrame so eye-buffer hole punch and video layer share the exact same frame pose.
        // After the pose update (100), before the foreground UI stack (200).
        [BeforeRenderOrder(150)]
        void BeforeRender()
        {
            if (lateUpdatedFrame != Time.frameCount) return;
            Render(Camera.main);
        }
        void RenderSrp(UnityEngine.Rendering.ScriptableRenderContext context, Camera camera) => Render(camera);

        internal static void SubmitActiveForCamera(Camera camera)
        {
            for (int i = 0; i < activeLayers.Count; i++)
            {
                var layer = activeLayers[i];
                if (layer && layer.isActiveAndEnabled) layer.Render(camera);
            }
        }

        void LateUpdate()
        {
            lateUpdatedFrame = Time.frameCount;
            if (pendingSurface != IntPtr.Zero && Time.frameCount - lastRenderCallback > 2)
                Submit(Camera.main);
        }

        void RecordSubmission(long startTicks)
        {
            double now = Time.realtimeSinceStartupAsDouble;
            if (statsStart == 0 || now - statsLastSubmit > 1)
            {
                statsStart = now;
                statsSubmissions = 0;
                statsSubmitTicks = 0;
            }
            statsLastSubmit = now;
            statsSubmissions++;
            statsSubmitTicks += System.Diagnostics.Stopwatch.GetTimestamp() - startTicks;
            if (now - statsStart < 3) return;
            double avgMs = statsSubmitTicks * 1000d / System.Diagnostics.Stopwatch.Frequency / statsSubmissions;
            int eyeDiv = (!Panorama && packing == 1 && externalSurfaceWidth >= 4 && (externalSurfaceWidth & 1) == 0) ? 2 : Mathf.Max(1, packing);
            Debug.Log($"[PicoVideo] {Shape} id={LayerId} depth={compositionDepth} eye={externalSurfaceWidth / eyeDiv}x{externalSurfaceHeight} " +
                $"submitHz={statsSubmissions / (now - statsStart):F1} submitCpuMs={avgMs:F3}");
            statsStart = 0;
        }

        void Render(Camera camera)
        {
            if (!camera || camera != Camera.main || lateUpdatedFrame != Time.frameCount) return;
            lastRenderCallback = Time.frameCount;
            Submit(camera);
        }

        void Submit(Camera camera)
        {
            if (!OVRManager.CanSubmitVideo || !camera || failed || pendingSurface == IntPtr.Zero ||
                lastFrame == Time.frameCount) return;
            bool warmup = externalSurfaceObject == IntPtr.Zero;
            if (warmup && !OVRManager.CanSubmitLayers) return;
            if (!warmup && (!HasSwappedFrame || hidden || colorScale.w <= 0)) return;
            long startTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            lastFrame = Time.frameCount;
            bool monoHalf = !Panorama && packing == 1 && externalSurfaceWidth >= 4 && (externalSurfaceWidth & 1) == 0;
            int width = (packing == 2 || monoHalf) ? (externalSurfaceWidth / 2) : externalSurfaceWidth;
            var pose = OVRCameraRig.LayerPose(transform, camera);
            Vector4 gain = warmup ? Vector4.zero : colorScale;
            Vector4 bias = warmup ? Vector4.zero : colorOffset;
            var header = new PxrLayerHeader2
            {
                layerId = LayerId, layerShape = Shape, compositionDepth = compositionDepth,
                headPose = OVRCameraRig.LayerPose(camera.transform, camera), colorMatrix = Identity,
                colorScaleX = gain.x, colorScaleY = gain.y,
                colorScaleZ = gain.z, colorScaleW = gain.w,
                colorBiasX = bias.x, colorBiasY = bias.y,
                colorBiasZ = bias.z, colorBiasW = bias.w,
                layerFlags = (uint)PxrLayerSubmitFlags.PxrLayerFlagSourceAlpha_1_0,
                useImageRect = (packing == 2 || monoHalf) ? (uint)1 : 0,
                imageRectLeft = new PxrRecti { width = width, height = externalSurfaceHeight },
                imageRectRight = new PxrRecti { x = monoHalf ? 0 : (externalSurfaceWidth - width), width = width, height = externalSurfaceHeight }
            };
            uint hdrSubmitFlags = HdrColorRules.ResolvePxrSubmitHdrFlags(HdrOutput);
            header.layerFlags |= hdrSubmitFlags;
            // Do not combine SDR quality supersampling post-processing with raw PQ/HLG HDR layers,
            // as compositor supersampling can bypass or distort PQ/HLG EOTF on PICO Space Pro.
            // Gamma-encoded Display P3 layers use hdrSubmitFlags == 0 and benefit from supersampling.
            if (qualitySupersampling && !Panorama && hdrSubmitFlags == 0u)
                header.layerFlags |= (uint)PxrLayerSubmitFlags.PxrLayerFlagEnableQualitySupersampling;
            try
            {
                int result;
                if (Panorama)
                {
                    var layer = new PxrLayerEquirect2 { header = header, poseLeft = pose, poseRight = pose };
                    layer.radiusLeft = layer.radiusRight = 100f;
                    layer.centralHorizontalAngleLeft = layer.centralHorizontalAngleRight = Destination.width * 2 * Mathf.PI;
                    layer.upperVerticalAngleLeft = layer.upperVerticalAngleRight = (Destination.yMax - .5f) * Mathf.PI;
                    layer.lowerVerticalAngleLeft = layer.lowerVerticalAngleRight = (Destination.yMin - .5f) * Mathf.PI;
                    Marshal.StructureToPtr(layer, submit, false);
                    result = Pxr_SubmitLayerEquirect(submit);
                }
                else if (Cylinder)
                {
                    var size = transform.lossyScale;
                    float radius = Mathf.Max(0.05f, size.z);
                    var layer = new PxrLayerCylinder2 { header = header, poseLeft = pose, poseRight = pose };
                    layer.radiusLeft = layer.radiusRight = radius;
                    layer.centralAngleLeft = layer.centralAngleRight = Mathf.Abs(size.x) / radius;
                    layer.heightLeft = layer.heightRight = Mathf.Abs(size.y);
                    Marshal.StructureToPtr(layer, submit, false);
                    result = Pxr_SubmitLayerCylinder(submit);
                }
                else
                {
                    var size = transform.lossyScale;
                    var layer = new PxrLayerQuad2 { header = header, poseLeft = pose, poseRight = pose };
                    layer.sizeLeft.x = layer.sizeRight.x = size.x;
                    layer.sizeLeft.y = layer.sizeRight.y = size.y;
                    Marshal.StructureToPtr(layer, submit, false);
                    result = Pxr_SubmitLayerQuad(submit);
                    if (!warmup)
                        PicoXrProbe.Video?.Sample(in layer, camera, result, packing, externalSurfaceWidth, externalSurfaceHeight);
                }
#if ABPLAYER_FIELD_DEBUG
                FieldDebug.PicoFieldTrace.Current?.Video(startTicks, result, Panorama, warmup, packing, externalSurfaceWidth, externalSurfaceHeight, header.compositionDepth);
#endif
                if (result >= 0)
                {
                    if (warmup)
                    {
                        ++warmupFrames;
                        return;
                    }
                    if (!reportedSubmission)
                    {
                        Debug.Log($"[PicoVideo] submit id={LayerId} result={result} shape={Shape} " +
                            $"size={transform.lossyScale} position={transform.position} head={camera.transform.position} alpha={colorScale.w:F2}");
                        reportedSubmission = true;
                    }
                    submitErrors = 0;
                    RecordSubmission(startTicks);
                }
                else if (qualitySupersampling && !Panorama)
                {
                    Debug.LogWarning($"[PicoVideo] submit {result}, retrying without quality supersampling");
                    qualitySupersampling = false;
                }
                else if (result == -8 || ++submitErrors >= 10)
                    Reject($"submit result={result}");
            }
            catch (Exception e) { Reject(e.Message); }
        }

        static readonly System.Collections.Generic.List<(int layer, bool pano)> retiring = new();

        static bool ReleaseWindow(int id, bool pano)
        {
            try
            {
                var owner = MyVulkanSurfacePlugin.Instance;
                var api = owner ? owner.PlayerAPI : null;
                if (api != null && !api.Call<bool>("RetirePicoSurface", id, pano)) return false;
                PXR_Plugin.Render.UPxr_DestroyLayerByRender(id);
            }
            catch (Exception e) { Debug.LogWarning($"[PICO video] retiring {id}: {e.Message}"); }
            return true;
        }

        internal static void DrainRetiredWindows()
        {
            for (int i = retiring.Count - 1; i >= 0; --i)
            {
                var item = retiring[i];
                if (ReleaseWindow(item.layer, item.pano)) retiring.RemoveAt(i);
            }
        }

        void OnDisable()
        {
#if ABPLAYER_FIELD_DEBUG
            if (LayerId != 0) TraceSurface("retire");
#endif
            activeLayers.Remove(this);
            lateUpdatedFrame = -1;
            Application.onBeforeRender -= BeforeRender;
            Camera.onPreCull -= Render;
            Camera.onPreRender -= Render;
            UnityEngine.Rendering.RenderPipelineManager.beginCameraRendering -= RenderSrp;
            // A decoder swap can still own the window after the layer's GameObject
            // is destroyed. Never release it until the GL thread retires that id.
            if (LayerId != 0 && !ReleaseWindow(LayerId, Panorama))
                retiring.Add((LayerId, Panorama));
            if (submit != IntPtr.Zero) Marshal.FreeHGlobal(submit);
            submit = externalSurfaceObject = pendingSurface = IntPtr.Zero;
            LayerId = packing = warmupFrames = 0;
            bound = false;
        }
    }
}
#endif
