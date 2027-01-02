#if ABPLAYER_PICO
using System;
using System.Runtime.InteropServices;
using UnityEngine;
using ByteDance.PICO.XR;

namespace ABPlayer
{
    /// <summary>
    /// Standalone PICO OpenXR Overlay quad backed by an Android Surface swapchain
    /// (PxrLayerFlagAndroidSurface) for hardware-accelerated VirtualDisplay WebView rendering.
    /// Runs in PICO's Overlay stack at OVROverlay.LayerDepth(-4) = 12 (strictly in front of
    /// SharedOVROverlayCanvas mainCanvas at 14 and behind popups at 11 / cursor at 6).
    /// </summary>
    [DefaultExecutionOrder(116)]
    public sealed class PicoExternalSurfaceLayer : MonoBehaviour
    {
        public int externalSurfaceWidth = CatalogHomeView.BrowserSurfaceWidth;
        public int externalSurfaceHeight = CatalogHomeView.BrowserSurfaceHeight;
        public int compositionDepth = -4;
        public Vector4 colorScale = Vector4.one;
        public Vector4 colorOffset;
        public bool hidden;

        public IntPtr externalSurfaceObject { get; private set; }
        public int LayerId { get; private set; }
        public int layerId => LayerId;
        public event Action externalSurfaceObjectCreated;

        static readonly float[] Identity = { 1,0,0, 0,1,0, 0,0,1, 1,0,0, 0,1,0, 0,0,1 };
        static bool qualitySupersampling = true;

        [DllImport(PXR_Plugin.PXR_PLATFORM_DLL, CallingConvention = CallingConvention.Cdecl)]
        static extern int Pxr_SubmitLayerQuad(IntPtr layer);

        IntPtr submit;
        IntPtr pendingSurface;
        bool failed;
        bool reportedSubmission;
        int warmupFrames;
        int submitErrors;
        int lastFrame = -1;
        int lastRenderCallback = -1;
        int lateUpdatedFrame = -1;
        double deadline;

        void OnEnable()
        {
            lateUpdatedFrame = -1;
            if (Application.platform != RuntimePlatform.Android) return;
            deadline = 0;
            failed = reportedSubmission = false;
            submitErrors = 0;
            Application.onBeforeRender += BeforeRender;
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
            if (externalSurfaceObject != IntPtr.Zero) return;
            if (!Application.isFocused || (OVRManager.instance && !OVRManager.hasVrFocus))
            {
                deadline = 0;
                return;
            }
            double now = Time.realtimeSinceStartupAsDouble;
            if (deadline == 0) deadline = now + 5;
            if (now >= deadline)
            {
                Reject("PICO Android surface creation timed out");
                return;
            }
            try
            {
                if (pendingSurface != IntPtr.Zero)
                {
                    if (warmupFrames >= 2)
                    {
                        externalSurfaceObject = pendingSurface;
                        Debug.Log($"[ABPlayerBrowser] PICO external surface ready: id={LayerId} {externalSurfaceWidth}x{externalSurfaceHeight} order={OVROverlay.LayerDepth(compositionDepth)}");
                        externalSurfaceObjectCreated?.Invoke();
                    }
                    return;
                }
                if (LayerId == 0)
                {
                    LayerId = ++PXR_CompositionLayer.overlayID;
                    var format = QualitySettings.activeColorSpace == ColorSpace.Linear
                        ? PXR_CompositionLayer.ColorForamt.VK_FORMAT_R8G8B8A8_SRGB
                        : PXR_CompositionLayer.ColorForamt.VK_FORMAT_R8G8B8A8_UNORM;
                    PXR_Plugin.Render.UPxr_CreateLayerParam(new PxrLayerParam
                    {
                        layerId = LayerId,
                        layerShape = PXR_CompositionLayer.OverlayShape.Quad,
                        layerType = PXR_CompositionLayer.OverlayType.Overlay,
                        layerLayout = PXR_CompositionLayer.LayerLayout.Mono,
                        format = (ulong)format,
                        width = (uint)externalSurfaceWidth,
                        height = (uint)externalSurfaceHeight,
                        sampleCount = 1,
                        faceCount = 1,
                        arraySize = 1,
                        mipmapCount = 1,
                        layerFlags = (uint)PxrLayerCreateFlags.PxrLayerFlagAndroidSurface
                    });
                    submit = Marshal.AllocHGlobal(Marshal.SizeOf<PxrLayerQuad2>());
                }
                IntPtr surface = IntPtr.Zero;
                int result = PXR_Plugin.Render.UPxr_GetLayerAndroidSurface(LayerId, 0, ref surface);
                if (result != 0 || surface == IntPtr.Zero) return;
                pendingSurface = surface;
            }
            catch (Exception e) { Reject(e.Message); }
        }

        [BeforeRenderOrder(175)]
        void BeforeRender()
        {
            if (lateUpdatedFrame != Time.frameCount) return;
            Render(Camera.main);
        }
        void RenderSrp(UnityEngine.Rendering.ScriptableRenderContext context, Camera camera) => Render(camera);

        void LateUpdate()
        {
            lateUpdatedFrame = Time.frameCount;
            if (pendingSurface != IntPtr.Zero && Time.frameCount - lastRenderCallback > 2)
                Submit(Camera.main);
        }

        void Render(Camera camera)
        {
            if (!camera || camera != Camera.main || lateUpdatedFrame != Time.frameCount) return;
            lastRenderCallback = Time.frameCount;
            Submit(camera);
        }

        void Submit(Camera camera)
        {
            if (!OVRManager.CanSubmitLayers || !camera || failed || pendingSurface == IntPtr.Zero ||
                lastFrame == Time.frameCount) return;
            bool warmup = externalSurfaceObject == IntPtr.Zero;
            if (!warmup && (hidden || colorScale.w <= 0f)) return;
            lastFrame = Time.frameCount;

            var pose = OVRCameraRig.LayerPose(transform, camera);
            Vector4 gain = warmup ? Vector4.zero : colorScale;
            Vector4 bias = warmup ? Vector4.zero : colorOffset;
            var header = new PxrLayerHeader2
            {
                layerId = LayerId,
                layerShape = PXR_CompositionLayer.OverlayShape.Quad,
                compositionDepth = OVROverlay.LayerDepth(compositionDepth),
                headPose = OVRCameraRig.LayerPose(camera.transform, camera),
                colorMatrix = Identity,
                colorScaleX = gain.x,
                colorScaleY = gain.y,
                colorScaleZ = gain.z,
                colorScaleW = gain.w,
                colorBiasX = bias.x,
                colorBiasY = bias.y,
                colorBiasZ = bias.z,
                colorBiasW = bias.w,
                layerFlags = (uint)PxrLayerSubmitFlags.PxrLayerFlagSourceAlpha_1_0,
                useImageRect = 0,
                imageRectLeft = new PxrRecti { width = externalSurfaceWidth, height = externalSurfaceHeight },
                imageRectRight = new PxrRecti { width = externalSurfaceWidth, height = externalSurfaceHeight }
            };
            if (qualitySupersampling)
                header.layerFlags |= (uint)PxrLayerSubmitFlags.PxrLayerFlagEnableQualitySupersampling;

            try
            {
                var size = transform.lossyScale;
                var layer = new PxrLayerQuad2 { header = header, poseLeft = pose, poseRight = pose };
                layer.sizeLeft.x = layer.sizeRight.x = size.x;
                layer.sizeLeft.y = layer.sizeRight.y = size.y;
                Marshal.StructureToPtr(layer, submit, false);
                int result = Pxr_SubmitLayerQuad(submit);
                if (result < 0 && qualitySupersampling)
                {
                    Debug.LogWarning($"[ABPlayerBrowser] PICO quad submit {result}, retrying without supersampling");
                    qualitySupersampling = false;
                    layer.header.layerFlags &= ~(uint)PxrLayerSubmitFlags.PxrLayerFlagEnableQualitySupersampling;
                    Marshal.StructureToPtr(layer, submit, false);
                    result = Pxr_SubmitLayerQuad(submit);
                }
                if (result >= 0)
                {
                    if (warmup) { ++warmupFrames; return; }
                    if (!reportedSubmission)
                    {
                        reportedSubmission = true;
                        Debug.Log($"[ABPlayerBrowser] PICO compositor quad active: id={LayerId} order={header.compositionDepth} size={size}");
                    }
                    submitErrors = 0;
                }
                else if (result == -8 || ++submitErrors >= 10)
                {
                    Reject($"submit result={result}");
                }
            }
            catch (Exception e) { Reject(e.Message); }
        }

        void Reject(string reason)
        {
            if (failed) return;
            failed = true;
            Debug.LogWarning($"[ABPlayerBrowser] PICO external surface error id={LayerId}: {reason}");
        }

        void OnDisable()
        {
            lateUpdatedFrame = -1;
            Application.onBeforeRender -= BeforeRender;
            Camera.onPreRender -= Render;
            UnityEngine.Rendering.RenderPipelineManager.beginCameraRendering -= RenderSrp;
            if (LayerId != 0)
            {
                try { PXR_Plugin.Render.UPxr_DestroyLayerByRender(LayerId); }
                catch (Exception e) { Debug.LogWarning($"[ABPlayerBrowser] PICO destroy layer {LayerId}: {e.Message}"); }
            }
            if (submit != IntPtr.Zero) Marshal.FreeHGlobal(submit);
            submit = externalSurfaceObject = pendingSurface = IntPtr.Zero;
            LayerId = warmupFrames = 0;
        }
    }
}
#endif
