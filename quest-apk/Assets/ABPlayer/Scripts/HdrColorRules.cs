using System;

namespace ABPlayer
{
    public enum HdrOutputPreference
    {
        Auto = 0,
        ForceSdr = 1
    }

    public enum HdrTransferKind
    {
        Sdr = 0,
        Pq = 1,
        Hlg = 2,
        Dv5 = 3
    }

    public enum HdrOutputTransfer
    {
        Sdr = 0,
        Pq = 1,
        Hlg = 2,
        DisplayP3 = 3
    }

    public enum HdrSurfaceFormat
    {
        Rgba8 = 0,
        Rgb10A2 = 1,
        Rgba16F = 2
    }

    public enum HdrSceneSurfaceKind
    {
        OpaqueTheaterScreen = 0,
        PanoramaDome = 1,
        FeatheredFreeScreen = 2,
        ScenePanel = 3
    }

    public enum HdrRouteKind
    {
        Sdr8Bit = 0,
        DirectHdr10Rgb10A2 = 1,
        DirectHdrRgba16F = 2
    }

    public enum Dv5InputMode
    {
        DirectIctcp = 0,
        UndoBt2020YCbCr = 1,
        UndoBt709YCbCr = 2
    }

    public struct HdrHardwareCaps
    {
        public bool IsPicoSpacePro;
        public bool OpenXrProbed;
        public bool OpenXrRgb10A2;
        public bool OpenXrRgba16F;
        public bool OpenXrRec2020ColorSpace;
        public bool OpenXrDisplayP3ColorSpace;
        public bool EglProbed;
        public bool EglNoConfigContext;
        public bool EglRgb10A2;
        public bool EglRgba16F;
        public bool EglBt2020Pq;
        public bool EglBt2020Hlg;
        public bool EglScRgbLinear;
        public bool AhbRgb10A2;
        public bool AhbRgba16F;
        public bool Rgb10A2RuntimeRejected;
        public bool Rgba16FRuntimeRejected;
        public bool Rgb10A2VkFormatRejected;
        public bool Rgba16FVkFormatRejected;
        public int Rgb10A2FlatRejectedTransfers;
        public int Rgb10A2PanoRejectedTransfers;
        public int Rgba16FFlatRejectedTransfers;
        public int Rgba16FPanoRejectedTransfers;
        public int Rgb10A2FlatVkFormatRejectedTransfers;
        public int Rgb10A2PanoVkFormatRejectedTransfers;

        public bool SupportsEglTransfer(HdrOutputTransfer transfer)
        {
            if (transfer == HdrOutputTransfer.DisplayP3) return OpenXrDisplayP3ColorSpace;
            if (transfer == HdrOutputTransfer.Pq) return EglBt2020Pq;
            if (transfer == HdrOutputTransfer.Hlg) return EglBt2020Hlg;
            return false;
        }

        public bool SupportsRgb10A2Direct(HdrOutputTransfer transfer, bool forPanorama = false)
        {
            int bit = HdrColorRules.TransferBit(transfer);
            if (bit == 0) return false;
            int scopedReject = forPanorama ? Rgb10A2PanoRejectedTransfers : Rgb10A2FlatRejectedTransfers;
            return IsPicoSpacePro
                && !Rgb10A2RuntimeRejected
                && (scopedReject & bit) == 0
                && EglNoConfigContext
                && EglRgb10A2
                && SupportsEglTransfer(transfer);
        }

        public bool SupportsRgba16FDirect(HdrOutputTransfer transfer, bool forPanorama = false)
        {
            int bit = HdrColorRules.TransferBit(transfer);
            if (bit == 0) return false;
            int scopedReject = forPanorama ? Rgba16FPanoRejectedTransfers : Rgba16FFlatRejectedTransfers;
            return IsPicoSpacePro
                && !Rgba16FRuntimeRejected
                && (scopedReject & bit) == 0
                && OpenXrRgba16F
                && EglNoConfigContext
                && EglRgba16F
                && SupportsEglTransfer(transfer);
        }

        public bool SupportsAnyDirectHdrHardware()
        {
            return IsPicoSpacePro && EglNoConfigContext &&
                ((EglRgb10A2 || (OpenXrRgba16F && EglRgba16F))
                    && (OpenXrDisplayP3ColorSpace || EglBt2020Pq || EglBt2020Hlg));
        }

        public static HdrHardwareCaps FromBitmasks(
            bool isPicoSpacePro,
            int openXrMask,
            int eglMask,
            bool rgb10a2Rejected,
            bool rgba16fRejected,
            bool rgb10a2VkFormatRejected = false,
            bool rgba16fVkFormatRejected = false,
            int rgb10a2FlatRejectedTransfers = 0,
            int rgb10a2PanoRejectedTransfers = 0,
            int rgba16fFlatRejectedTransfers = 0,
            int rgba16fPanoRejectedTransfers = 0,
            int rgb10a2FlatVkFormatRejectedTransfers = 0,
            int rgb10a2PanoVkFormatRejectedTransfers = 0)
        {
            return new HdrHardwareCaps
            {
                IsPicoSpacePro = isPicoSpacePro,
                OpenXrProbed = (openXrMask & HdrColorRules.OpenXrCapProbed) != 0,
                OpenXrRgb10A2 = (openXrMask & HdrColorRules.OpenXrCapRgb10A2) != 0,
                OpenXrRgba16F = (openXrMask & HdrColorRules.OpenXrCapRgba16F) != 0,
                OpenXrRec2020ColorSpace = (openXrMask & HdrColorRules.OpenXrCapRec2020) != 0,
                OpenXrDisplayP3ColorSpace = (openXrMask & HdrColorRules.OpenXrCapDisplayP3) != 0,
                EglProbed = (eglMask & HdrColorRules.EglCapProbed) != 0,
                EglNoConfigContext = (eglMask & HdrColorRules.EglCapNoConfigContext) != 0,
                EglRgb10A2 = (eglMask & HdrColorRules.EglCapRgb10A2) != 0,
                EglRgba16F = (eglMask & HdrColorRules.EglCapRgba16F) != 0,
                EglBt2020Pq = (eglMask & HdrColorRules.EglCapBt2020Pq) != 0,
                EglBt2020Hlg = (eglMask & HdrColorRules.EglCapBt2020Hlg) != 0,
                EglScRgbLinear = (eglMask & HdrColorRules.EglCapScRgbLinear) != 0,
                AhbRgb10A2 = (eglMask & HdrColorRules.EglCapAhbRgb10A2) != 0,
                AhbRgba16F = (eglMask & HdrColorRules.EglCapAhbRgba16F) != 0,
                Rgb10A2RuntimeRejected = rgb10a2Rejected,
                Rgba16FRuntimeRejected = rgba16fRejected,
                Rgb10A2VkFormatRejected = rgb10a2VkFormatRejected,
                Rgba16FVkFormatRejected = rgba16fVkFormatRejected,
                Rgb10A2FlatRejectedTransfers = rgb10a2FlatRejectedTransfers,
                Rgb10A2PanoRejectedTransfers = rgb10a2PanoRejectedTransfers,
                Rgba16FFlatRejectedTransfers = rgba16fFlatRejectedTransfers,
                Rgba16FPanoRejectedTransfers = rgba16fPanoRejectedTransfers,
                Rgb10A2FlatVkFormatRejectedTransfers = rgb10a2FlatVkFormatRejectedTransfers,
                Rgb10A2PanoVkFormatRejectedTransfers = rgb10a2PanoVkFormatRejectedTransfers
            };
        }
    }

    public struct HdrRouteRequest
    {
        public HdrTransferKind SourceTransfer;
        public HdrSceneSurfaceKind SurfaceKind;
        public bool RequiresAlphaFeathering;
        public bool ChromaKeyActive;
        public bool RvmMattingActive;
        public bool ZipDepthActive;
        public bool Anime4KActive;
        public bool LinearColorSpace;
        public HdrOutputPreference Preference;
        public bool AllowRgba16fFeather;
        public bool AllowDv5StaticRestore;
        public HdrHardwareCaps Caps;
    }

    public struct HdrRouteDecision
    {
        public HdrRouteKind Route;
        public HdrSurfaceFormat SurfaceFormat;
        public HdrOutputTransfer OutputTransfer;
        public ulong VulkanSwapchainFormat;
        public uint PxrSubmitHdrFlags;
        public int AndroidDataSpace;
        public bool OutputIsHdr;
        public bool UseDv5ShaderVariant;
        public bool AllowDecoderSdrToneMap;
        public string Reason;
    }

    /// <summary>
    /// Pure PICO Space Pro 10-bit HDR / RGBA16F routing policy and ITU-R BT.2100
    /// (PQ ST 2084, HLG, Dolby Vision Profile 5 ICtCp) reference color math.
    /// Unity C# 9.0 / .NET Standard 2.1 compliant.
    /// </summary>
    public static class HdrColorRules
    {
        // Vulkan VkFormat enum values
        public const ulong VkFormatR8G8B8A8Unorm = 37UL;
        public const ulong VkFormatR8G8B8A8Srgb = 43UL;
        public const ulong VkFormatA2R10G10B10UnormPack32 = 58UL;
        public const ulong VkFormatA2B10G10R10UnormPack32 = 64UL;
        public const ulong VkFormatR16G16B16A16Sfloat = 97UL;

        // PICO PxrLayerSubmitFlags bits (SDK 6.3.2)
        public const uint PxrSubmitFlagHdrPq = 1u << 22;
        public const uint PxrSubmitFlagHdrHlg = 1u << 23;

        // Android API 33+ android.hardware.DataSpace bit values
        public const int DataSpaceStandardMask = 63 << 16;
        public const int DataSpaceTransferMask = 31 << 22;
        public const int DataSpaceStandardUnspecified = 0;
        public const int DataSpaceStandardBt709 = 1 << 16;
        public const int DataSpaceStandardBt601_625 = 2 << 16;
        public const int DataSpaceStandardBt601_525 = 4 << 16;
        public const int DataSpaceStandardBt2020 = 6 << 16;
        public const int DataSpaceStandardBt2020ConstantLuminance = 7 << 16;

        // Per-transfer scoped rejection bits
        public const int TransferBitPq = 1 << 0;
        public const int TransferBitHlg = 1 << 1;
        public const int TransferBitDisplayP3 = 1 << 2;

        public static int TransferBit(HdrOutputTransfer transfer)
        {
            if (transfer == HdrOutputTransfer.Pq) return TransferBitPq;
            if (transfer == HdrOutputTransfer.Hlg) return TransferBitHlg;
            if (transfer == HdrOutputTransfer.DisplayP3) return TransferBitDisplayP3;
            return 0;
        }
        public const int DataSpaceTransferUnspecified = 0;
        public const int DataSpaceTransferLinear = 1 << 22;
        public const int DataSpaceTransferSrgb = 2 << 22;
        public const int DataSpaceTransferSmpte170M = 3 << 22;
        public const int DataSpaceTransferSt2084 = 7 << 22;
        public const int DataSpaceTransferHlg = 8 << 22;
        public const int DataSpaceRangeFull = 1 << 27;
        public const int DataSpaceBt2020Pq = DataSpaceRangeFull | DataSpaceTransferSt2084 | DataSpaceStandardBt2020;   // 0x09C60000
        public const int DataSpaceBt2020Hlg = DataSpaceRangeFull | DataSpaceTransferHlg | DataSpaceStandardBt2020;     // 0x0A060000
        public const int DataSpaceScRgbLinear = 0x18410000;

        // Media3 / MediaFormat transfer & color constants
        public const int MediaFormatColorStandardBt709 = 1;
        public const int MediaFormatColorStandardBt2020 = 6;
        public const int MediaFormatColorTransferLinear = 1;
        public const int MediaFormatColorTransferSdrVideo = 3;
        public const int MediaFormatColorTransferSt2084 = 6;
        public const int MediaFormatColorTransferHlg = 7;
        public const int IsoMatrixCoefficientsIctcp = 14;

        // Hardware capability bitmasks shared across PicoRoom.cpp / VideoOutput.java / C#
        public const int OpenXrCapRgb10A2 = 1 << 0;
        public const int OpenXrCapRgba16F = 1 << 1;
        public const int OpenXrCapRec2020 = 1 << 2;
        public const int OpenXrCapA2R10G10B10 = 1 << 3;
        public const int OpenXrCapDisplayP3 = 1 << 4;
        public const int OpenXrCapProbed = 1 << 8;

        public const int EglCapNoConfigContext = 1 << 0;
        public const int EglCapRgb10A2 = 1 << 1;
        public const int EglCapRgba16F = 1 << 2;
        public const int EglCapBt2020Pq = 1 << 3;
        public const int EglCapBt2020Hlg = 1 << 4;
        public const int EglCapScRgbLinear = 1 << 5;
        public const int EglCapAhbRgb10A2 = 1 << 6;
        public const int EglCapAhbRgba16F = 1 << 7;
        public const int EglCapProbed = 1 << 8;

        // SMPTE ST 2084 (PQ) constants
        const double PqM1 = 2610.0 / 16384.0;
        const double PqM2 = 2523.0 / 32.0;
        const double PqC1 = 3424.0 / 4096.0;
        const double PqC2 = 2413.0 / 128.0;
        const double PqC3 = 2392.0 / 128.0;
        const double HdrReferenceWhiteNits = 203.0;
        const double PqPeakNits = 10000.0;
        const double HlgPeakNits = 1000.0;

        // HLG ARIB STD-B67 constants
        const double HlgA = 0.17883277;
        const double HlgB = 0.28466892;
        const double HlgC = 0.55991073;

        public static HdrOutputPreference SanitizePreference(int raw)
        {
            return raw == (int)HdrOutputPreference.ForceSdr
                ? HdrOutputPreference.ForceSdr
                : HdrOutputPreference.Auto;
        }

        public static HdrTransferKind SanitizeTransfer(int raw)
        {
            if (raw >= (int)HdrTransferKind.Sdr && raw <= (int)HdrTransferKind.Dv5)
                return (HdrTransferKind)raw;
            return HdrTransferKind.Sdr;
        }

        public static Dv5InputMode SanitizeDv5InputMode(int raw)
        {
            if (raw >= (int)Dv5InputMode.DirectIctcp && raw <= (int)Dv5InputMode.UndoBt709YCbCr)
                return (Dv5InputMode)raw;
            return Dv5InputMode.UndoBt2020YCbCr;
        }

        public static bool IsDolbyVisionProfile5Codec(string codecs)
        {
            if (string.IsNullOrEmpty(codecs)) return false;
            string c = codecs.Trim().ToLowerInvariant();
            bool prefix = c.StartsWith("dvhe.05", StringComparison.Ordinal)
                || c.StartsWith("dvh1.05", StringComparison.Ordinal)
                || c.StartsWith("dav1.05", StringComparison.Ordinal)
                || c.StartsWith("dva1.05", StringComparison.Ordinal);
            return prefix && (c.Length == 7 || c[7] == '.');
        }

        public static bool IsNonProfile5DolbyVisionCodec(string codecs)
        {
            if (string.IsNullOrEmpty(codecs)) return false;
            string c = codecs.Trim().ToLowerInvariant();
            bool isDvPrefix = c.StartsWith("dvhe.", StringComparison.Ordinal)
                || c.StartsWith("dvh1.", StringComparison.Ordinal)
                || c.StartsWith("dav1.", StringComparison.Ordinal)
                || c.StartsWith("dva1.", StringComparison.Ordinal);
            return isDvPrefix && !IsDolbyVisionProfile5Codec(c);
        }

        public static bool IsHardwareDvDecoder(string decoderName)
        {
            if (string.IsNullOrEmpty(decoderName)) return false;
            string n = decoderName.Trim().ToLowerInvariant();
            return n.Contains("dolby") || n.Contains(".dv.") || n.Contains("_dv_")
                || n.Contains("-dv-") || n.Contains("dv.decoder") || n.Contains("dv_decoder")
                || n.Contains("dovi");
        }

        public static bool DetectDolbyVisionProfile5(
            string sampleMimeType,
            string codecs,
            int colorSpace,
            int dataSpace,
            int codecColorStandard,
            int codecColorTransfer,
            out Dv5InputMode inputMode)
        {
            return DetectDolbyVisionProfile5(
                sampleMimeType, codecs, colorSpace, dataSpace, codecColorStandard, codecColorTransfer,
                decoderName: null, out inputMode);
        }

        public static bool DetectDolbyVisionProfile5(
            string sampleMimeType,
            string codecs,
            int colorSpace,
            int dataSpace,
            int codecColorStandard,
            int codecColorTransfer,
            string decoderName,
            out Dv5InputMode inputMode,
            int sourceTransfer = -1)
        {
            inputMode = Dv5InputMode.UndoBt2020YCbCr;

            // Require an explicit Profile 5 codec string; never guess on generic/empty video/dolby-vision (could be P7/P8.1).
            if (!IsDolbyVisionProfile5Codec(codecs))
                return false;

            // Require confirmed non-DV decoder identity; never guess on empty/"pending" or double-convert hardware DV decoders.
            if (string.IsNullOrWhiteSpace(decoderName)
                || string.Equals(decoderName.Trim(), "pending", StringComparison.OrdinalIgnoreCase))
                return false;
            if (IsHardwareDvDecoder(decoderName))
                return false;

            int dsStandard = dataSpace & DataSpaceStandardMask;
            int dsTransfer = dataSpace & DataSpaceTransferMask;

            // Reject SDR, HLG, or Linear buffers/codec transfers so mapped outputs or HLG are never overwritten as PQ ICtCp.
            if (codecColorTransfer == MediaFormatColorTransferSdrVideo
                || codecColorTransfer == MediaFormatColorTransferHlg
                || codecColorTransfer == MediaFormatColorTransferLinear
                || dsTransfer == DataSpaceTransferSrgb
                || dsTransfer == DataSpaceTransferSmpte170M
                || dsTransfer == DataSpaceTransferHlg
                || dsTransfer == DataSpaceTransferLinear)
            {
                return false;
            }

            // Require confirmed PQ transfer from the resolved buffer/codec/source transfer chain so HLG or unknown transfers are never overwritten as PQ.
            int effectiveTransfer = codecColorTransfer > 0 ? codecColorTransfer : sourceTransfer;
            if (dsTransfer != DataSpaceTransferUnspecified)
            {
                if (dsTransfer == DataSpaceTransferSt2084)
                    effectiveTransfer = MediaFormatColorTransferSt2084;
                else if (dsTransfer == DataSpaceTransferHlg)
                    effectiveTransfer = MediaFormatColorTransferHlg;
                else
                    effectiveTransfer = MediaFormatColorTransferSdrVideo;
            }
            if (effectiveTransfer != MediaFormatColorTransferSt2084)
                return false;

            // Require a known OES color standard. Only fall back to codecColorStandard when DataSpace standard is UNSPECIFIED (0);
            // any explicit unsupported standard (BT.2020 Constant Luminance, BT.601, P3, etc.) must be rejected directly.
            if (dsStandard != DataSpaceStandardUnspecified)
            {
                if (dsStandard == DataSpaceStandardBt709)
                {
                    inputMode = Dv5InputMode.UndoBt709YCbCr;
                    return true;
                }
                if (dsStandard == DataSpaceStandardBt2020)
                {
                    inputMode = Dv5InputMode.UndoBt2020YCbCr;
                    return true;
                }
                return false;
            }
            if (codecColorStandard == MediaFormatColorStandardBt709)
            {
                inputMode = Dv5InputMode.UndoBt709YCbCr;
                return true;
            }
            if (codecColorStandard == MediaFormatColorStandardBt2020)
            {
                inputMode = Dv5InputMode.UndoBt2020YCbCr;
                return true;
            }
            return false;
        }

        public static HdrTransferKind ClassifySourceTransfer(
            string sampleMimeType,
            string codecs,
            int sourceTransfer,
            int codecTransfer,
            int colorSpace,
            int dataSpace,
            int codecColorStandard,
            out Dv5InputMode dv5InputMode,
            string decoderName = null)
        {
            if (DetectDolbyVisionProfile5(sampleMimeType, codecs, colorSpace, dataSpace, codecColorStandard, codecTransfer, decoderName, out dv5InputMode, sourceTransfer))
                return HdrTransferKind.Dv5;

            int transfer = codecTransfer > 0 ? codecTransfer : sourceTransfer;
            int dsTransfer = dataSpace & DataSpaceTransferMask;
            if (dsTransfer != DataSpaceTransferUnspecified)
            {
                if (dsTransfer == DataSpaceTransferSt2084)
                    transfer = MediaFormatColorTransferSt2084;
                else if (dsTransfer == DataSpaceTransferHlg)
                    transfer = MediaFormatColorTransferHlg;
                else
                    transfer = MediaFormatColorTransferSdrVideo;
            }

            if (transfer == MediaFormatColorTransferSt2084) return HdrTransferKind.Pq;
            if (transfer == MediaFormatColorTransferHlg) return HdrTransferKind.Hlg;
            return HdrTransferKind.Sdr;
        }

        public static ulong ResolveVulkanSwapchainFormat(
            HdrSurfaceFormat surfaceFormat,
            HdrHardwareCaps caps,
            bool linearColorSpace,
            HdrOutputTransfer outputTransfer = HdrOutputTransfer.Pq,
            bool forPanorama = false)
        {
            if (surfaceFormat == HdrSurfaceFormat.Rgba16F)
            {
                if (caps.OpenXrRgba16F && !caps.Rgba16FVkFormatRejected)
                    return VkFormatR16G16B16A16Sfloat;
                return VkFormatR8G8B8A8Unorm;
            }

            if (surfaceFormat == HdrSurfaceFormat.Rgb10A2)
            {
                int bit = TransferBit(outputTransfer);
                int scopedVkReject = forPanorama ? caps.Rgb10A2PanoVkFormatRejectedTransfers : caps.Rgb10A2FlatVkFormatRejectedTransfers;
                if (caps.OpenXrRgb10A2 && !caps.Rgb10A2VkFormatRejected && (scopedVkReject & bit) == 0)
                    return VkFormatA2B10G10R10UnormPack32;
                // Keep UNORM (never SRGB) when Android Surface BufferQueue negotiates 10-bit PQ/HLG directly via EGL.
                return VkFormatR8G8B8A8Unorm;
            }

            return linearColorSpace ? VkFormatR8G8B8A8Srgb : VkFormatR8G8B8A8Unorm;
        }

        public static uint ResolvePxrSubmitHdrFlags(HdrOutputTransfer outputTransfer)
        {
            if (outputTransfer == HdrOutputTransfer.Pq) return PxrSubmitFlagHdrPq;
            if (outputTransfer == HdrOutputTransfer.Hlg) return PxrSubmitFlagHdrHlg;
            return 0u;
        }

        public static int ResolveAndroidDataSpace(HdrOutputTransfer outputTransfer)
        {
            if (outputTransfer == HdrOutputTransfer.Pq) return DataSpaceBt2020Pq;
            if (outputTransfer == HdrOutputTransfer.Hlg) return DataSpaceBt2020Hlg;
            return 0;
        }

        public static HdrRouteDecision DecideRoute(HdrRouteRequest request)
        {
            bool isDv5 = request.SourceTransfer == HdrTransferKind.Dv5;
            bool useDv5Shader = isDv5 && request.AllowDv5StaticRestore;
            bool isHdrSource = request.SourceTransfer != HdrTransferKind.Sdr;
            bool forPanorama = request.SurfaceKind == HdrSceneSurfaceKind.PanoramaDome;
            // On PICO Space Pro (B3110) with native Display P3 OpenXR color space, RGB surfaces carrying
            // EGL_GL_COLORSPACE_BT2020_PQ/HLG_EXT suffer compositor EOTF bypass (grey lift). Route HDR10/HLG
            // through calibrated 10-bit RGB10_A2 / 16-bit RGBA16F Display P3 (BT.2390-10 156-nit LUT, EGL_NONE).
            bool useCalibratedDisplayP3 = isHdrSource && !isDv5 && request.Caps.OpenXrDisplayP3ColorSpace;
            HdrOutputTransfer targetTransfer = useCalibratedDisplayP3
                ? HdrOutputTransfer.DisplayP3
                : (request.SourceTransfer == HdrTransferKind.Hlg
                    ? HdrOutputTransfer.Hlg
                    : (isHdrSource ? HdrOutputTransfer.Pq : HdrOutputTransfer.Sdr));
            bool keepNativeDecoderOnSpacePro = request.Caps.SupportsAnyDirectHdrHardware();

            HdrRouteDecision MakeSdr(string reason)
            {
                return new HdrRouteDecision
                {
                    Route = HdrRouteKind.Sdr8Bit,
                    SurfaceFormat = HdrSurfaceFormat.Rgba8,
                    OutputTransfer = HdrOutputTransfer.Sdr,
                    VulkanSwapchainFormat = ResolveVulkanSwapchainFormat(HdrSurfaceFormat.Rgba8, request.Caps, request.LinearColorSpace, HdrOutputTransfer.Sdr, forPanorama),
                    PxrSubmitHdrFlags = 0u,
                    AndroidDataSpace = 0,
                    OutputIsHdr = false,
                    UseDv5ShaderVariant = useDv5Shader,
                    // Keep MediaCodec in native HDR on HDR-capable Space Pro even when ForceSdr is active so
                    // switching ForceSdr <-> Auto mid-playback takes effect immediately without reopening MediaCodec.
                    AllowDecoderSdrToneMap = !useDv5Shader && !keepNativeDecoderOnSpacePro,
                    Reason = reason
                };
            }

            if (!isHdrSource)
                return MakeSdr("source_sdr");

            if (!request.Caps.IsPicoSpacePro)
                return MakeSdr("non_pico_space_pro");

            if (request.Preference == HdrOutputPreference.ForceSdr)
                return MakeSdr("user_force_sdr");

            if (request.ChromaKeyActive)
                return MakeSdr("chroma_key_8bit");

            if (request.RvmMattingActive)
                return MakeSdr("rvm_matting_8bit");

            if (request.ZipDepthActive)
                return MakeSdr("zip_depth_8bit");

            if (request.Anime4KActive)
                return MakeSdr("anime4k_sdr_8bit");

            if (request.SurfaceKind == HdrSceneSurfaceKind.ScenePanel)
                return MakeSdr("scene_panel_eye_buffer_8bit");

            bool needsSmoothAlpha = request.SurfaceKind == HdrSceneSurfaceKind.FeatheredFreeScreen
                && request.RequiresAlphaFeathering;

            if (needsSmoothAlpha)
            {
                if (request.AllowRgba16fFeather && request.Caps.SupportsRgba16FDirect(targetTransfer, forPanorama: false))
                {
                    return new HdrRouteDecision
                    {
                        Route = HdrRouteKind.DirectHdrRgba16F,
                        SurfaceFormat = HdrSurfaceFormat.Rgba16F,
                        OutputTransfer = targetTransfer,
                        VulkanSwapchainFormat = ResolveVulkanSwapchainFormat(HdrSurfaceFormat.Rgba16F, request.Caps, request.LinearColorSpace, targetTransfer, forPanorama: false),
                        PxrSubmitHdrFlags = ResolvePxrSubmitHdrFlags(targetTransfer),
                        AndroidDataSpace = ResolveAndroidDataSpace(targetTransfer),
                        OutputIsHdr = true,
                        UseDv5ShaderVariant = useDv5Shader,
                        AllowDecoderSdrToneMap = false,
                        Reason = useDv5Shader ? "free_screen_rgba16f_dv5" : "free_screen_rgba16f_hdr"
                    };
                }

                bool rejected16f = request.Caps.Rgba16FRuntimeRejected
                    || (request.Caps.Rgba16FFlatRejectedTransfers & TransferBit(targetTransfer)) != 0;
                string fallbackReason = !request.AllowRgba16fFeather
                    ? "free_screen_rgba16f_disabled"
                    : (rejected16f
                        ? "free_screen_rgba16f_rejected"
                        : "free_screen_feather_8bit_fallback");
                return MakeSdr(fallbackReason);
            }

            // Opaque theater screen, VR180/360 dome, or unfeathered opaque screen:
            // Prioritize RGB10_A2 + BT.2020 PQ/HLG DataSpace direct output (same 32bpp bandwidth as RGBA8).
            if (request.Caps.SupportsRgb10A2Direct(targetTransfer, forPanorama))
            {
                return new HdrRouteDecision
                {
                    Route = HdrRouteKind.DirectHdr10Rgb10A2,
                    SurfaceFormat = HdrSurfaceFormat.Rgb10A2,
                    OutputTransfer = targetTransfer,
                    VulkanSwapchainFormat = ResolveVulkanSwapchainFormat(HdrSurfaceFormat.Rgb10A2, request.Caps, request.LinearColorSpace, targetTransfer, forPanorama),
                    PxrSubmitHdrFlags = ResolvePxrSubmitHdrFlags(targetTransfer),
                    AndroidDataSpace = ResolveAndroidDataSpace(targetTransfer),
                    OutputIsHdr = true,
                    UseDv5ShaderVariant = useDv5Shader,
                    AllowDecoderSdrToneMap = false,
                    Reason = forPanorama
                        ? (useDv5Shader ? "dome_rgb10a2_dv5" : "dome_rgb10a2_hdr")
                        : (useDv5Shader ? "theater_rgb10a2_dv5" : "theater_rgb10a2_hdr")
                };
            }

            // Secondary HDR fallback if RGB10_A2 is rejected/unavailable but RGBA16F is supported.
            if (request.AllowRgba16fFeather && request.Caps.SupportsRgba16FDirect(targetTransfer, forPanorama))
            {
                return new HdrRouteDecision
                {
                    Route = HdrRouteKind.DirectHdrRgba16F,
                    SurfaceFormat = HdrSurfaceFormat.Rgba16F,
                    OutputTransfer = targetTransfer,
                    VulkanSwapchainFormat = ResolveVulkanSwapchainFormat(HdrSurfaceFormat.Rgba16F, request.Caps, request.LinearColorSpace, targetTransfer, forPanorama),
                    PxrSubmitHdrFlags = ResolvePxrSubmitHdrFlags(targetTransfer),
                    AndroidDataSpace = ResolveAndroidDataSpace(targetTransfer),
                    OutputIsHdr = true,
                    UseDv5ShaderVariant = useDv5Shader,
                    AllowDecoderSdrToneMap = false,
                    Reason = "rgb10a2_fallback_rgba16f"
                };
            }

            bool rejected10 = request.Caps.Rgb10A2RuntimeRejected
                || ((forPanorama ? request.Caps.Rgb10A2PanoRejectedTransfers : request.Caps.Rgb10A2FlatRejectedTransfers) & TransferBit(targetTransfer)) != 0;
            return MakeSdr(rejected10 ? "rgb10a2_rejected_8bit" : "hw_no_10bit_hdr");
        }

        /// <summary>
        /// Derives the actually confirmed live HDR output state from the bound/active composition layer
        /// or eye-buffer mesh path, ensuring UI badges never claim HDR before EGL/PXR confirmation.
        /// </summary>
        public static HdrRouteDecision ResolveConfirmedActiveDecision(
            HdrRouteDecision desired,
            bool hasLiveLayer,
            bool layerConfirmed,
            HdrSurfaceFormat actualFormat,
            HdrOutputTransfer actualTransfer,
            ulong actualVkFormat,
            bool isEyeBufferPath)
        {
            if (isEyeBufferPath || !hasLiveLayer || !layerConfirmed
                || actualFormat == HdrSurfaceFormat.Rgba8
                || actualTransfer == HdrOutputTransfer.Sdr)
            {
                return new HdrRouteDecision
                {
                    Route = HdrRouteKind.Sdr8Bit,
                    SurfaceFormat = HdrSurfaceFormat.Rgba8,
                    OutputTransfer = HdrOutputTransfer.Sdr,
                    VulkanSwapchainFormat = actualVkFormat != 0UL ? actualVkFormat : desired.VulkanSwapchainFormat,
                    PxrSubmitHdrFlags = 0u,
                    AndroidDataSpace = 0,
                    OutputIsHdr = false,
                    UseDv5ShaderVariant = desired.UseDv5ShaderVariant,
                    AllowDecoderSdrToneMap = desired.AllowDecoderSdrToneMap,
                    Reason = isEyeBufferPath
                        ? "eye_buffer_8bit"
                        : (!hasLiveLayer || !layerConfirmed ? "hdr_layer_pending" : desired.Reason)
                };
            }

            return new HdrRouteDecision
            {
                Route = actualFormat == HdrSurfaceFormat.Rgba16F ? HdrRouteKind.DirectHdrRgba16F : HdrRouteKind.DirectHdr10Rgb10A2,
                SurfaceFormat = actualFormat,
                OutputTransfer = actualTransfer,
                VulkanSwapchainFormat = actualVkFormat,
                PxrSubmitHdrFlags = ResolvePxrSubmitHdrFlags(actualTransfer),
                AndroidDataSpace = ResolveAndroidDataSpace(actualTransfer),
                OutputIsHdr = true,
                UseDv5ShaderVariant = desired.UseDv5ShaderVariant,
                AllowDecoderSdrToneMap = false,
                Reason = desired.Reason
            };
        }

        public static string FormatStatusBadge(HdrRouteDecision decision, HdrTransferKind sourceTransfer)
        {
            if (sourceTransfer == HdrTransferKind.Sdr)
                return "SDR 8-bit";

            if (decision.OutputIsHdr)
            {
                if (decision.OutputTransfer == HdrOutputTransfer.DisplayP3)
                {
                    if (decision.Route == HdrRouteKind.DirectHdrRgba16F)
                        return sourceTransfer == HdrTransferKind.Hlg ? "HLG · 16F P3 羽化" : "HDR10 · 16F P3 羽化";
                    return sourceTransfer == HdrTransferKind.Hlg ? "HLG · 10-bit P3" : "HDR10 · 10-bit P3";
                }
                bool eglUnormNegotiated = decision.Route == HdrRouteKind.DirectHdr10Rgb10A2
                    && decision.VulkanSwapchainFormat == VkFormatR8G8B8A8Unorm;
                if (sourceTransfer == HdrTransferKind.Dv5)
                    return decision.Route == HdrRouteKind.DirectHdrRgba16F
                        ? "DV5 · 16F HDR"
                        : (eglUnormNegotiated ? "DV5 · 10-bit (EGL)" : "DV5 · 10-bit PQ");
                if (decision.Route == HdrRouteKind.DirectHdrRgba16F)
                    return decision.OutputTransfer == HdrOutputTransfer.Hlg ? "HLG · 16F 羽化" : "HDR10 · 16F 羽化";
                if (eglUnormNegotiated)
                    return decision.OutputTransfer == HdrOutputTransfer.Hlg ? "HLG · 10-bit (EGL)" : "HDR10 · 10-bit (EGL)";
                return decision.OutputTransfer == HdrOutputTransfer.Hlg ? "HLG · 10-bit 直出" : "HDR10 · 10-bit 直出";
            }

            if (sourceTransfer == HdrTransferKind.Dv5)
                return "DV5 · SDR 还原";
            if (decision.Reason == "free_screen_feather_8bit_fallback"
                || decision.Reason == "free_screen_rgba16f_disabled"
                || decision.Reason == "free_screen_rgba16f_rejected")
                return "自由屏 8-bit 羽化";
            return "HDR · 8-bit 映射";
        }

        // ---- Reference Color Math (exact parity with FlatVideo.frag & PicoPanorama.shader) ----

        public static double Clamp01(double x)
        {
            if (double.IsNaN(x) || x <= 0.0) return 0.0;
            if (x >= 1.0) return 1.0;
            return x;
        }

        /// <summary>SMPTE ST 2084 PQ EOTF: code [0..1] -> normalized linear light [0..1] (1.0 = 10,000 nits).</summary>
        public static double PqEotf(double v)
        {
            double c = Clamp01(v);
            if (c <= 0.0) return 0.0;
            double p = Math.Pow(c, 1.0 / PqM2);
            double num = Math.Max(p - PqC1, 0.0);
            double den = Math.Max(PqC2 - PqC3 * p, 1e-12);
            return Math.Pow(num / den, 1.0 / PqM1);
        }

        /// <summary>SMPTE ST 2084 PQ OETF: normalized linear light [0..1] (1.0 = 10,000 nits) -> PQ code [0..1].</summary>
        public static double PqOetf(double linear01)
        {
            double l = Clamp01(linear01);
            if (l <= 0.0) return 0.0;
            double lm = Math.Pow(l, PqM1);
            double num = PqC1 + PqC2 * lm;
            double den = 1.0 + PqC3 * lm;
            return Clamp01(Math.Pow(num / den, PqM2));
        }

        /// <summary>ARIB STD-B67 / ITU-R BT.2100 HLG inverse OETF: signal [0..1] -> scene linear [0..1].</summary>
        public static double HlgInverseOetf(double v)
        {
            double c = Clamp01(v);
            if (c <= 0.5)
                return (c * c) / 3.0;
            return (Math.Exp((c - HlgC) / HlgA) + HlgB) / 12.0;
        }

        /// <summary>HLG signal [0..1]^3 -> display-referred BT.2020 linear scaled to SDR white = 1.0 (203 nits).</summary>
        public static void HlgToDisplayLinear2020(double r, double g, double b, out double lr, out double lg, out double lb)
        {
            double sr = HlgInverseOetf(r);
            double sg = HlgInverseOetf(g);
            double sb = HlgInverseOetf(b);
            double lum = 0.2627 * sr + 0.6780 * sg + 0.0593 * sb;
            double ootf = lum > 0.0 ? Math.Pow(lum, 0.2) * (HlgPeakNits / HdrReferenceWhiteNits) : 0.0;
            lr = sr * ootf;
            lg = sg * ootf;
            lb = sb * ootf;
        }

        /// <summary>Linear BT.2020 (normalized to 203 nits = 1.0) -> SDR BT.709 sRGB [0..1]^3 matching FlatVideo.frag toSdr().</summary>
        public static void LinearBt2020ToSdrSrgb(double lr, double lg, double lb, out double sr, out double sg, out double sb)
        {
            double r709 = 1.660491 * lr - 0.587641 * lg - 0.072850 * lb;
            double g709 = -0.124550 * lr + 1.132900 * lg - 0.008350 * lb;
            double b709 = -0.018151 * lr - 0.100579 * lg + 1.118730 * lb;

            double y = 0.2627 * lr + 0.6780 * lg + 0.0593 * lb;
            double mapped = y < 0.6 ? y : 1.0 - 0.16 / (y - 0.2);
            double scale = mapped / Math.Max(y, 1e-6);

            sr = LinearToSrgb(Clamp01(r709 * scale));
            sg = LinearToSrgb(Clamp01(g709 * scale));
            sb = LinearToSrgb(Clamp01(b709 * scale));
        }

        public static double LinearToSrgb(double c)
        {
            double v = Clamp01(c);
            return v < 0.0031308 ? 12.92 * v : 1.055 * Math.Pow(v, 1.0 / 2.4) - 0.055;
        }

        /// <summary>ITU-R BT.2100-2 Table 7 forward linear BT.2020 RGB -> crosstalk-adjusted linear LMS.</summary>
        public static void LinearBt2020ToLms(double r, double g, double b, out double l, out double m, out double s)
        {
            l = (1688.0 * r + 2146.0 * g + 262.0 * b) / 4096.0;
            m = (683.0 * r + 2951.0 * g + 462.0 * b) / 4096.0;
            s = (99.0 * r + 309.0 * g + 3688.0 * b) / 4096.0;
        }

        /// <summary>Exact inverse of ITU-R BT.2100-2 Table 7 linear LMS -> linear BT.2020 RGB.</summary>
        public static void LmsToLinearBt2020(double l, double m, double s, out double r, out double g, out double b)
        {
            r = 3.4366066943 * l - 2.5064521187 * m + 0.0698454243 * s;
            g = -0.7913295556 * l + 1.9836004518 * m - 0.1922708962 * s;
            b = -0.0259498997 * l - 0.0989137147 * m + 1.1248636144 * s;
        }

        /// <summary>ITU-R BT.2100-2 Table 7 PQ-encoded L'M'S' -> ICtCp (I in [0,1], Ct/Cp in [-0.5,0.5]).</summary>
        public static void LmsPqToIctcp(double lp, double mp, double sp, out double i, out double ct, out double cp)
        {
            i = 0.5 * lp + 0.5 * mp;
            ct = (6610.0 * lp - 13613.0 * mp + 7003.0 * sp) / 4096.0;
            cp = (17933.0 * lp - 17390.0 * mp - 543.0 * sp) / 4096.0;
        }

        /// <summary>Exact inverse of ITU-R BT.2100-2 Table 7 ICtCp -> PQ-encoded L'M'S'.</summary>
        public static void IctcpToLmsPq(double i, double ct, double cp, out double lp, out double mp, out double sp)
        {
            lp = i + 0.0086090370 * ct + 0.1110296250 * cp;
            mp = i - 0.0086090370 * ct - 0.1110296250 * cp;
            sp = i + 0.5600313357 * ct - 0.3206271750 * cp;
        }

        /// <summary>Recover (I in [0,1], Ct/Cp in [-0.5,0.5]) from raw ICtCp or OES YCbCr->RGB sampled channels.</summary>
        public static void UndoOesYCbCrToIctcp(double r, double g, double b, Dv5InputMode mode, out double i, out double ct, out double cp)
        {
            if (mode == Dv5InputMode.DirectIctcp)
            {
                i = r;
                ct = g - 0.5;
                cp = b - 0.5;
                return;
            }

            if (mode == Dv5InputMode.UndoBt709YCbCr)
            {
                i = 0.2126 * r + 0.7152 * g + 0.0722 * b;
                ct = (b - i) / 1.8556;
                cp = (r - i) / 1.5748;
                return;
            }

            // Default: Undo BT.2020 NCL YCbCr -> RGB applied by samplerExternalOES
            i = 0.2627 * r + 0.6780 * g + 0.0593 * b;
            ct = (b - i) / 1.8814;
            cp = (r - i) / 1.4746;
        }

        /// <summary>Dolby Vision Profile 5 ICtCp sample -> Linear BT.2020 RGB (normalized 1.0 = 10,000 nits).</summary>
        public static void Dv5SampleToLinearBt2020(double r, double g, double b, Dv5InputMode mode, out double lr, out double lg, out double lb)
        {
            UndoOesYCbCrToIctcp(r, g, b, mode, out double i, out double ct, out double cp);
            IctcpToLmsPq(i, ct, cp, out double lp, out double mp, out double sp);
            double l = PqEotf(lp);
            double m = PqEotf(mp);
            double s = PqEotf(sp);
            LmsToLinearBt2020(l, m, s, out double br, out double bg, out double bb);
            lr = Math.Max(0.0, br);
            lg = Math.Max(0.0, bg);
            lb = Math.Max(0.0, bb);
        }

        /// <summary>Dolby Vision Profile 5 -> 10-bit HDR BT.2020 PQ direct output [0..1]^3.</summary>
        public static void Dv5SampleToBt2020Pq(double r, double g, double b, Dv5InputMode mode, out double pr, out double pg, out double pb)
        {
            Dv5SampleToLinearBt2020(r, g, b, mode, out double lr, out double lg, out double lb);
            pr = PqOetf(lr);
            pg = PqOetf(lg);
            pb = PqOetf(lb);
        }

        /// <summary>Dolby Vision Profile 5 -> 8-bit SDR BT.709 sRGB tone-mapped output [0..1]^3.</summary>
        public static void Dv5SampleToSdrSrgb(double r, double g, double b, Dv5InputMode mode, out double sr, out double sg, out double sb)
        {
            Dv5SampleToLinearBt2020(r, g, b, mode, out double lr, out double lg, out double lb);
            double scale = PqPeakNits / HdrReferenceWhiteNits;
            LinearBt2020ToSdrSrgb(lr * scale, lg * scale, lb * scale, out sr, out sg, out sb);
        }

        // ---- B3110 Display P3 + 156-nit MaxRGB ITU-R BT.2390-10 Reference Math ----

        public const double B3110PeakNits = 156.0;
        public const double Bt2390SourcePeakNits = 1000.0;

        /// <summary>ITU-R BT.2390-10 Hermite EETF mapping source peak (1000 nits) to B3110 optical peak (156 nits).</summary>
        public static double Bt2390MapNitsToB3110(double nits)
        {
            if (double.IsNaN(nits) || nits <= 0.0) return 0.0;
            double eMax = PqOetf(Bt2390SourcePeakNits / PqPeakNits);
            double maxLum = PqOetf(B3110PeakNits / PqPeakNits) / eMax;
            double e1 = Clamp01(PqOetf(nits / PqPeakNits) / eMax);
            double ks = 1.5 * maxLum - 0.5;
            double e2;
            if (e1 <= ks)
            {
                e2 = e1;
            }
            else
            {
                double t = Clamp01((e1 - ks) / Math.Max(1.0 - ks, 1e-6));
                double t2 = t * t;
                double t3 = t2 * t;
                e2 = (2.0 * t3 - 3.0 * t2 + 1.0) * ks
                   + (t3 - 2.0 * t2 + t) * (1.0 - ks)
                   + (-2.0 * t3 + 3.0 * t2) * maxLum;
            }
            return PqEotf(e2 * eMax) * PqPeakNits;
        }

        public static double SrgbEotf(double c)
        {
            double v = Clamp01(c);
            return v <= 0.04045 ? (v / 12.92) : Math.Pow((v + 0.055) / 1.055, 2.4);
        }

        public static void LinearBt2020ToDisplayP3Srgb(
            double r2020, double g2020, double b2020,
            out double pr, out double pg, out double pb)
        {
            double r =  1.3435783 * r2020 - 0.2821797 * g2020 - 0.0613986 * b2020;
            double g = -0.0652975 * r2020 + 1.0757879 * g2020 - 0.0104905 * b2020;
            double b =  0.0028218 * r2020 - 0.0195985 * g2020 + 1.0167767 * b2020;
            double minC = Math.Min(r, Math.Min(g, b));
            if (minC < 0.0)
            {
                double y = Math.Max(0.2289746 * r + 0.6917385 * g + 0.0792869 * b, 0.0);
                double w = Clamp01(y / Math.Max(y - minC, 1e-6));
                r = y + (r - y) * w;
                g = y + (g - y) * w;
                b = y + (b - y) * w;
            }
            pr = LinearToSrgb(r);
            pg = LinearToSrgb(g);
            pb = LinearToSrgb(b);
        }

        public static void SrgbBt709ToDisplayP3Srgb(
            double sr, double sg, double sb,
            out double pr, out double pg, out double pb)
        {
            double r709 = SrgbEotf(sr);
            double g709 = SrgbEotf(sg);
            double b709 = SrgbEotf(sb);
            double rP3 = 0.8224620 * r709 + 0.1775380 * g709;
            double gP3 = 0.0331942 * r709 + 0.9668058 * g709;
            double bP3 = 0.0170826 * r709 + 0.0723974 * g709 + 0.9105200 * b709;
            pr = LinearToSrgb(rP3);
            pg = LinearToSrgb(gP3);
            pb = LinearToSrgb(bP3);
        }
    }
}
