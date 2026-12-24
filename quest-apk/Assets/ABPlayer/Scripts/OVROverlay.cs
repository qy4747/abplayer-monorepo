#if ABPLAYER_PICO
using System;
using System.Runtime.InteropServices;
using ByteDance.PICO.XR;
using UnityEngine;

// ABPlayer's UI/cursor/subtitle quad adapter. Video owns its own external surface.
public sealed class OVROverlay : MonoBehaviour
{
    public enum OverlayType { None = 0, Underlay = 1, Overlay = 2 }
    public enum OverlayShape { Quad = 0, Cylinder = 1, Equirect = 4 }
    public OverlayType currentOverlayType;
    public OverlayShape currentOverlayShape = OverlayShape.Quad;
    public int compositionDepth;
    public bool isAlphaPremultiplied;
    public Texture[] textures = new Texture[2];
    private PXR_CompositionLayer layer;
    private bool hide = true;
    private float pendingSince;
    private bool warned, submitted, failed;
    private int lastSubmission = -1;
    private int result;
#if DEVELOPMENT_BUILD
    internal int ReplayFrame { get; private set; } = -1;
    internal PxrLayerQuad2 ReplaySubmission { get; private set; }
#endif
    [DllImport(PXR_Plugin.PXR_PLATFORM_DLL, CallingConvention = CallingConvention.Cdecl)]
    private static extern int Pxr_SubmitLayerQuad(IntPtr ptr);
    [DllImport(PXR_Plugin.PXR_PLATFORM_DLL, CallingConvention = CallingConvention.Cdecl)]
    private static extern int Pxr_SubmitLayerCylinder(IntPtr ptr);
    public bool hidden
    {
        get => hide;
        set { hide = value; Sync(); }
    }
    public bool isOverlayVisible => submitted && layer && layer.isActiveAndEnabled;
    // Keep video in the underlay stack. All visible player controls must also
    // cover video rendered in the Unity eye buffer (mesh fallback, fixed venues).
    public static OverlayType UiPlacement(OverlayType requested) =>
        requested == OverlayType.None ? OverlayType.None : OverlayType.Overlay;

    // PICO resolves the smaller positive overlay depth in front. Keep the
    // player's order, translated into the overlay range. Negating it hid the
    // environment picker and cursors behind the media library on Space Pro.
    public static int LayerDepth(int playerOrder) => 16 + playerOrder;

    private void OnEnable() => Sync();
    private void OnDisable()
    {
        submitted = false;
        if (layer) layer.enabled = false;
    }

    private void Sync()
    {
        bool visible = !hide && currentOverlayType != OverlayType.None && isActiveAndEnabled && textures[0];
        if (!visible)
        {
            submitted = false;
            if (layer) layer.enabled = false;
            return;
        }
        var type = currentOverlayType == OverlayType.Underlay
            ? PXR_CompositionLayer.OverlayType.Underlay : PXR_CompositionLayer.OverlayType.Overlay;
        var shape = currentOverlayShape == OverlayShape.Cylinder
            ? PXR_CompositionLayer.OverlayShape.Cylinder : PXR_CompositionLayer.OverlayShape.Quad;
        if (layer && (layer.overlayType != type || layer.overlayShape != shape || layer.layerTextures[0] != textures[0]))
        {
            layer.enabled = false;
            Destroy(layer.gameObject);
            layer = null;
        }
        if (!layer)
        {
            if (!Camera.main) return;
            // PXR allocates the swapchain in Awake. Bind the texture before activation.
            var child = new GameObject("PICO UI quad") { hideFlags = HideFlags.DontSave };
            child.SetActive(false);
            child.transform.SetParent(transform, false);
            layer = child.AddComponent<PXR_CompositionLayer>();
            layer.overlayType = type;
            layer.overlayShape = shape;
            layer.layerDepth = LayerDepth(compositionDepth);
            layer.textureType = PXR_CompositionLayer.TextureType.DynamicTexture;
            layer.layerTextures[0] = layer.layerTextures[1] = textures[0];
            // A dynamic swapchain must acquire each image it submits, even for unchanged UI.
            layer.isDynamic = true;
            layer.useTextureAlphaBlending = true;
            // PXR_Texture2DBlit multiplies RGB itself when usePremultipliedAlpha is true.
            // Captures are already premultiplied, so flag it at submission only.
            layer.usePremultipliedAlpha = false;
#if ABPLAYER_FIELD_DEBUG
            var trace = compositionDepth == -5 ? ABPlayer.FieldDebug.PicoFieldTrace.Current : null;
            double createStart = trace != null ? Time.realtimeSinceStartupAsDouble : 0;
#endif
            child.SetActive(true);
#if ABPLAYER_FIELD_DEBUG
            trace?.PopupCreated(layer.overlayIndex, createStart);
#endif
            // The SDK's manager skips its entire callback when the primary
            // camera reports the right eye in a single-pass frame. Keep its
            // swapchain/texture lifecycle but submit our quad exactly once,
            // after the capture camera has resolved the UI.
            PXR_CompositionLayer.Instances.Remove(layer);
            pendingSince = Time.realtimeSinceStartup;
            warned = failed = submitted = false;
        }
        layer.layerDepth = LayerDepth(compositionDepth);
        layer.enabled = true;
    }

    public void Present(Camera eye)
    {
        if (!OVRManager.CanSubmitLayers) { submitted = false; return; }
        if (!eye || !layer || !layer.isActiveAndEnabled || failed || hide) return;
        if (lastSubmission == Time.frameCount) return;
        lastSubmission = Time.frameCount;
        submitted = false;
        try
        {
#if ABPLAYER_FIELD_DEBUG
            var trace = ABPlayer.FieldDebug.PicoFieldTrace.Current;
            double popupStart = trace != null && compositionDepth == -5 ? Time.realtimeSinceStartupAsDouble : 0;
#endif
            layer.CreateTexture();
#if ABPLAYER_FIELD_DEBUG
            double start = trace != null ? Time.realtimeSinceStartupAsDouble : 0;
#endif
            bool copied = layer.CopyRT();
#if ABPLAYER_FIELD_DEBUG
            if (compositionDepth == -5) trace?.PopupCopy(layer.overlayIndex, copied, popupStart);
#endif
            if (copied)
            {
                var pose = OVRCameraRig.LayerPose(transform, eye);
                var size = transform.lossyScale;
                var flags = PxrLayerSubmitFlags.PxrLayerFlagSourceAlpha_1_0;
                if (isAlphaPremultiplied) flags |= PxrLayerSubmitFlags.PxrLayerFlagPremultipliedAlpha;
                var header = new PxrLayerHeader2
                {
                    layerId = layer.overlayIndex, layerShape = layer.overlayShape,
                    compositionDepth = layer.layerDepth, colorMatrix = layer.colorMatrix,
                    colorScaleX = 1, colorScaleY = 1, colorScaleZ = 1, colorScaleW = 1,
                    layerFlags = (uint)flags, headPose = OVRCameraRig.LayerPose(eye.transform, eye)
                };
                if (layer.overlayShape == PXR_CompositionLayer.OverlayShape.Cylinder)
                {
                    float radius = Mathf.Max(0.05f, size.z);
                    var cyl = new PxrLayerCylinder2
                    {
                        header = header,
                        poseLeft = pose,
                        poseRight = pose,
                        radiusLeft = radius,
                        radiusRight = radius,
                        centralAngleLeft = Mathf.Abs(size.x) / radius,
                        centralAngleRight = Mathf.Abs(size.x) / radius,
                        heightLeft = Mathf.Abs(size.y),
                        heightRight = Mathf.Abs(size.y)
                    };
                    // PXR_CompositionLayer frees layerSubmitPtr on swapchain destruction.
                    if (layer.layerSubmitPtr == IntPtr.Zero)
                        layer.layerSubmitPtr = Marshal.AllocHGlobal(Marshal.SizeOf<PxrLayerCylinder2>());
                    Marshal.StructureToPtr(cyl, layer.layerSubmitPtr, false);
                    result = Pxr_SubmitLayerCylinder(layer.layerSubmitPtr);
                    submitted = result >= 0;
#if DEVELOPMENT_BUILD
                    if (submitted) ReplayFrame = lastSubmission;
#endif
                }
                else
                {
                    var quad = new PxrLayerQuad2
                    {
                        header = header,
                        poseLeft = pose, poseRight = pose
                    };
                    quad.sizeLeft.x = quad.sizeRight.x = size.x;
                    quad.sizeLeft.y = quad.sizeRight.y = size.y;
                    // PXR_CompositionLayer frees layerSubmitPtr on swapchain destruction.
                    if (layer.layerSubmitPtr == IntPtr.Zero)
                        layer.layerSubmitPtr = Marshal.AllocHGlobal(Marshal.SizeOf<PxrLayerQuad2>());
                    Marshal.StructureToPtr(quad, layer.layerSubmitPtr, false);
                    result = Pxr_SubmitLayerQuad(layer.layerSubmitPtr);
                    submitted = result >= 0;
#if ABPLAYER_FIELD_DEBUG
                    trace?.Submit(start, compositionDepth, result, PicoXrProbe.ValidQuad(in quad, 1, 0, 0), eye.transform, transform,
                        layer.overlayType == PXR_CompositionLayer.OverlayType.Overlay, quad.header.compositionDepth);
#endif
#if DEVELOPMENT_BUILD
                    if (submitted)
                    {
                        ReplayFrame = lastSubmission;
                        ReplaySubmission = quad;
                    }
#endif
                    if (compositionDepth == -2)
                        PicoXrProbe.Panel?.Sample(in quad, eye, result, 1, 0, 0);
                }
            }
        }
        catch (Exception e)
        {
            failed = true;
            Debug.LogWarning($"[ABPlayerCanvas] PICO quad unavailable, drawing world UI. {e.Message}", this);
        }
        if (!warned && !isOverlayVisible && Time.realtimeSinceStartup - pendingSince > 2f)
        {
            warned = true;
            var cam = Camera.main;
            Debug.LogWarning($"[ABPlayerCanvas] {textures[0].name} waiting for PICO quad id={layer.overlayIndex} result={result} ready={layer.layerSubmitPtr != IntPtr.Zero}, drawing world UI. " +
                $"eye={cam?.transform.position} stereo={cam?.stereoEnabled} panel={transform.position} size={transform.lossyScale}", this);
        }
    }

}
#endif
