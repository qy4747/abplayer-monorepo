#if ABPLAYER_PICO
using System;
using System.Runtime.InteropServices;
using ByteDance.PICO.XR;
using UnityEngine;

// ABPlayer's UI/cursor/subtitle quad adapter. Video owns its own external surface.
[DefaultExecutionOrder(115)]
public sealed class OVROverlay : MonoBehaviour
{
    public enum OverlayType { None = 0, Underlay = 1, Overlay = 2 }
    public enum OverlayShape { Quad = 0, Cylinder = 1, Equirect = 4 }
    public OverlayType currentOverlayType;
    public OverlayShape currentOverlayShape = OverlayShape.Quad;
    public int compositionDepth;
    public bool isAlphaPremultiplied;
    public bool useExpensiveSuperSample;
    public bool useQualitySharpening;
    public bool overrideTextureRectMatrix;
    public Rect srcRectLeft = new Rect(0f, 0f, 1f, 1f);
    public Rect srcRectRight = new Rect(0f, 0f, 1f, 1f);
    public Rect destRectLeft = new Rect(0f, 0f, 1f, 1f);
    public Rect destRectRight = new Rect(0f, 0f, 1f, 1f);
    public bool autoPresent;
    public Texture[] textures = new Texture[2];
    private PXR_CompositionLayer layer;
    private bool hide = true;
    private float pendingSince;
    private bool warned, submitted, failed, autoPresentHooked, reportedAutoPresent;
    private static bool qualitySupersamplingAllowed = true;
    private static bool qualitySharpeningAllowed = true;
    private int lastSubmission = -1, lastRenderCallback = -1, lateUpdatedFrame = -1;
    private int result;
#if DEVELOPMENT_BUILD
    internal int ReplayFrame { get; private set; } = -1;
    internal PxrLayerQuad2 ReplaySubmission { get; private set; }
#endif
    [DllImport(PXR_Plugin.PXR_PLATFORM_DLL, CallingConvention = CallingConvention.Cdecl)]
    private static extern int Pxr_SubmitLayerQuad(IntPtr ptr);
    [DllImport(PXR_Plugin.PXR_PLATFORM_DLL, CallingConvention = CallingConvention.Cdecl)]
    private static extern int Pxr_SubmitLayerCylinder(IntPtr ptr);
    public void SetSrcDestRects(Rect srcLeft, Rect srcRight, Rect destLeft, Rect destRight)
    {
        srcRectLeft = srcLeft;
        srcRectRight = srcRight;
        destRectLeft = destLeft;
        destRectRight = destRight;
    }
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

    private void OnEnable()
    {
        SyncAutoPresentHooks(true);
        Sync();
    }

    private void OnDisable()
    {
        SyncAutoPresentHooks(false);
        lateUpdatedFrame = -1;
        submitted = false;
        if (layer) layer.enabled = false;
    }

    private void OnDestroy()
    {
        SyncAutoPresentHooks(false);
    }

    private void SyncAutoPresentHooks(bool want)
    {
        bool shouldHook = want && autoPresent && Application.platform == RuntimePlatform.Android;
        if (shouldHook == autoPresentHooked) return;
        autoPresentHooked = shouldHook;
        if (shouldHook)
        {
            // Prevent LateUpdate fallback from firing prematurely before onBeforeRender on the first active frame.
            lastRenderCallback = Time.frameCount;
            Application.onBeforeRender += AutoBeforeRender;
            Camera.onPreRender += AutoPreRender;
        }
        else
        {
            Application.onBeforeRender -= AutoBeforeRender;
            Camera.onPreRender -= AutoPreRender;
        }
    }

    [BeforeRenderOrder(175)]
    private void AutoBeforeRender()
    {
        if (lateUpdatedFrame != Time.frameCount) return;
        AutoPreRender(Camera.main);
    }

    private void AutoPreRender(Camera cam)
    {
        if (!autoPresent || !cam || cam != Camera.main || lateUpdatedFrame != Time.frameCount) return;
        lastRenderCallback = Time.frameCount;
        Present(cam);
    }

    private void LateUpdate()
    {
        lateUpdatedFrame = Time.frameCount;
        if (!autoPresent) return;
        if (!autoPresentHooked && isActiveAndEnabled && Application.platform == RuntimePlatform.Android)
            SyncAutoPresentHooks(true);
        if (!hide && textures[0] && Time.frameCount - lastRenderCallback > 2)
            Present(Camera.main);
    }

    private static PxrRecti ToPxrRect(Rect norm, int width, int height)
    {
        int x = Mathf.Clamp(Mathf.RoundToInt(width * norm.x), 0, Mathf.Max(0, width - 1));
        int y = Mathf.Clamp(Mathf.RoundToInt(height * norm.y), 0, Mathf.Max(0, height - 1));
        int w = Mathf.Clamp(Mathf.RoundToInt(width * Mathf.Min(norm.width, 1f - norm.x)), 1, Mathf.Max(1, width - x));
        int h = Mathf.Clamp(Mathf.RoundToInt(height * Mathf.Min(norm.height, 1f - norm.y)), 1, Mathf.Max(1, height - y));
        return new PxrRecti { x = x, y = y, width = w, height = h };
    }

    private void Sync()
    {
        if (isActiveAndEnabled) SyncAutoPresentHooks(true);
        bool visible = !hide && currentOverlayType != OverlayType.None && isActiveAndEnabled && textures[0];
        if (!visible)
        {
            submitted = false;
            if (layer) layer.enabled = false;
            return;
        }
        bool wasEnabled = layer && layer.enabled;
        var type = currentOverlayType == OverlayType.Underlay
            ? PXR_CompositionLayer.OverlayType.Underlay : PXR_CompositionLayer.OverlayType.Overlay;
        var shape = currentOverlayShape == OverlayShape.Cylinder
            ? PXR_CompositionLayer.OverlayShape.Cylinder : PXR_CompositionLayer.OverlayShape.Quad;
        var rightTex = textures[1] ? textures[1] : textures[0];
        if (layer && (layer.overlayType != type || layer.overlayShape != shape ||
            layer.layerTextures[0] != textures[0] || layer.layerTextures[1] != rightTex))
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
            layer.layerTextures[0] = textures[0];
            layer.layerTextures[1] = rightTex;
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
            warned = failed = submitted = reportedAutoPresent = false;
        }
        layer.layerDepth = LayerDepth(compositionDepth);
        if (!wasEnabled) lastRenderCallback = Time.frameCount;
        layer.enabled = true;
    }

    public void Present(Camera eye)
    {
        if (!OVRManager.CanSubmitLayers) { submitted = false; return; }
        if (!hide && currentOverlayType != OverlayType.None && isActiveAndEnabled && textures[0])
        {
            var rightTex = textures[1] ? textures[1] : textures[0];
            if (!layer || layer.layerTextures[0] != textures[0] || layer.layerTextures[1] != rightTex)
                Sync();
        }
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
                // PICO SDK treats QualitySharpening and QualitySupersampling as mutually exclusive.
                bool wantSharpen = useQualitySharpening && qualitySharpeningAllowed;
                bool wantSuperSample = !wantSharpen && useExpensiveSuperSample && qualitySupersamplingAllowed;
                if (wantSharpen) flags |= PxrLayerSubmitFlags.PxrLayerFlagEnableQualitySharpening;
                else if (wantSuperSample) flags |= PxrLayerSubmitFlags.PxrLayerFlagEnableQualitySupersampling;
                var header = new PxrLayerHeader2
                {
                    layerId = layer.overlayIndex, layerShape = layer.overlayShape,
                    compositionDepth = layer.layerDepth, colorMatrix = layer.colorMatrix,
                    colorScaleX = 1, colorScaleY = 1, colorScaleZ = 1, colorScaleW = 1,
                    layerFlags = (uint)flags, headPose = OVRCameraRig.LayerPose(eye.transform, eye)
                };
                if (overrideTextureRectMatrix && textures[0])
                {
                    header.useImageRect = 1;
                    header.imageRectLeft = ToPxrRect(srcRectLeft, textures[0].width, textures[0].height);
                    header.imageRectRight = ToPxrRect(srcRectRight, textures[0].width, textures[0].height);
                }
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
                    if (result < 0 && wantSharpen)
                    {
                        Debug.LogWarning($"[ABPlayerCanvas] PICO quad submit {result} with QualitySharpening, retrying without sharpening");
                        qualitySharpeningAllowed = false;
                        quad.header.layerFlags &= ~(uint)PxrLayerSubmitFlags.PxrLayerFlagEnableQualitySharpening;
                        Marshal.StructureToPtr(quad, layer.layerSubmitPtr, false);
                        result = Pxr_SubmitLayerQuad(layer.layerSubmitPtr);
                    }
                    else if (result < 0 && wantSuperSample)
                    {
                        Debug.LogWarning($"[ABPlayerCanvas] PICO quad submit {result} with QualitySupersampling, retrying without supersampling");
                        qualitySupersamplingAllowed = false;
                        quad.header.layerFlags &= ~(uint)PxrLayerSubmitFlags.PxrLayerFlagEnableQualitySupersampling;
                        Marshal.StructureToPtr(quad, layer.layerSubmitPtr, false);
                        result = Pxr_SubmitLayerQuad(layer.layerSubmitPtr);
                    }
                    submitted = result >= 0;
                    if (submitted && autoPresent && !reportedAutoPresent)
                    {
                        reportedAutoPresent = true;
                        Debug.Log($"[ABPlayerOverlay] PICO stereo compositor active: {textures[0].name} {textures[0].width}x{textures[0].height} " +
                            $"imageRect={quad.header.useImageRect} L=({quad.header.imageRectLeft.x},{quad.header.imageRectLeft.y},{quad.header.imageRectLeft.width}x{quad.header.imageRectLeft.height}) " +
                            $"R=({quad.header.imageRectRight.x},{quad.header.imageRectRight.y},{quad.header.imageRectRight.width}x{quad.header.imageRectRight.height}) " +
                            $"sharp={qualitySharpeningAllowed && useQualitySharpening} ss={!useQualitySharpening && qualitySupersamplingAllowed && useExpensiveSuperSample} order={layer.layerDepth}");
                    }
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
