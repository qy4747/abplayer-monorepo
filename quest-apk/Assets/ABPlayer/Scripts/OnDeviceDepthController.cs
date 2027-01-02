using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace ABPlayer
{
    public enum PlaybackDisplayMode
    {
        Flat2D = 0,
        NativeStereo = 1,
        OnDevice3D = 2,
        PcRtx3D = 3
    }

    public enum OnDeviceDepthPreset
    {
        Comfort = 0,
        Standard = 1,
        Strong = 2
    }

    /// <summary>
    /// On-device monocular depth inference using LiteRT and dual-aspect ZipDepth WI8.
    ///
    /// Key invariants:
    ///   1. Strict Vulkan FOREIGN_EXT safety: copies the active AHB video texture on Unity's
    ///      graphics queue into a Unity-owned ring slot BEFORE the AHB frame can be retired.
    ///   2. Model compilation and inference execute on a dedicated native worker thread.
    ///   3. Zero moving-silhouette tearing: a 4-slot pinned RGB ring buffer pairs the displayed
    ///      screen RGB texture and depth texture strictly to the EXACT same frameSeq.
    ///   4. Choose landscape (320x192) or portrait (192x320) by source orientation.
    /// </summary>
    public sealed class OnDeviceDepthController : MonoBehaviour
    {
        public const string LandscapeModelFile = "zipdepth_192x320_wi8.tflite";
        public const string PortraitModelFile = "zipdepth_320x192_wi8.tflite";
        public const string StaticPhotoModelFile = "dav2_s_392x392_wi8.tflite";
        public const int LandscapeWidth = 320;
        public const int LandscapeHeight = 192;
        public const int PortraitWidth = 192;
        public const int PortraitHeight = 320;
        public const int StaticPhotoWidth = 392;
        public const int StaticPhotoHeight = 392;
#if ABPLAYER_PICO
        public const int PicoSharpnessSoft = 0;
        public const int PicoSharpnessBalanced = 1;
        public const int PicoSharpnessSharp = 2;
        public const int PicoSharpnessCount = 3;
        public const string PicoDepthSharpnessPrefsKey = "ABPlayer.Pico.DepthSharpness.v1";
        public const string PicoUseNativeMono2StereoPrefsKey = "ABPlayer.Pico.UseNativeMono2Stereo.v1";

        public static bool PicoUseNativeMono2Stereo
        {
            get => PlayerPrefs.GetInt(PicoUseNativeMono2StereoPrefsKey, 1) != 0;
            set
            {
                PlayerPrefs.SetInt(PicoUseNativeMono2StereoPrefsKey, value ? 1 : 0);
                PlayerPrefs.Save();
            }
        }

        public static readonly string[] PicoSharpnessShortLabels =
        {
            "原版柔和",
            "清晰均衡",
            "极限锐利"
        };

        public static readonly string[] PicoSharpnessDescriptions =
        {
            "原版柔和（默认平滑核，边缘过渡自然抗拉扯）",
            "清晰均衡（收紧平滑核，保留更多前景边界细节）",
            "极限锐利（极轻平滑，最大化边缘立体锐度）"
        };

        public static int PicoDepthSharpness
        {
            get => Mathf.Clamp(PlayerPrefs.GetInt(PicoDepthSharpnessPrefsKey, PicoSharpnessSoft), 0, PicoSharpnessCount - 1);
            set
            {
                int clamped = Mathf.Clamp(value, 0, PicoSharpnessCount - 1);
                PlayerPrefs.SetInt(PicoDepthSharpnessPrefsKey, clamped);
                PlayerPrefs.Save();
            }
        }
#endif
#if ABPLAYER_PICO && UNITY_ANDROID && !UNITY_EDITOR
        public const int MaxRingRgbWidth = 3840;
        public const int MaxRingRgbHeight = 2160;
        // Leave the first-generation XR2 GPU available for drawing the stereo pair.
        static int AndroidGpu => PicoDevice.Platform == HeadsetPlatformId.Pico4 ||
            (MyVulkanSurfacePlugin.Instance && MyVulkanSurfacePlugin.Instance.IsPicoEmulator()) ? 0 : 1;
        static int AndroidWorkers => PicoDevice.Platform == HeadsetPlatformId.Pico4 ? 3 :
            AndroidGpu == 0 ? 1 : Mathf.Clamp(SystemInfo.processorCount, 1, 6);
#else
        public const int MaxRingRgbWidth = 1280;
        public const int MaxRingRgbHeight = 720;
        const int AndroidGpu = 0;
        const int AndroidWorkers = 3;
#endif

        public const string CalibrationDemoFile = "depth_calibration_demo.mp4";
        public const float DefaultStereoStrength = 0.018f;
        public const float MinStereoStrength = 0.006f;
        public const float MaxStereoStrength = 0.030f;
        public const float DefaultConvergence = 0.50f;
        public const float MinConvergence = 0.15f;
        public const float MaxConvergence = 0.85f;
        public const float DefaultDepthContrast = 1.00f;
        public const float MinDepthContrast = 0.50f;
        public const float MaxDepthContrast = 1.60f;
        public const float DefaultAdaptiveContrast = 0.50f;
        public const float MinAdaptiveContrast = 0.00f;
        public const float MaxAdaptiveContrast = 1.00f;
        public const bool DefaultDepthFilterEnabled = true;
        public const bool DefaultSmoothingEnabled = true;
        public const bool DefaultEdgeBlendEnabled = true;
#if ABPLAYER_PICO && UNITY_ANDROID && !UNITY_EDITOR
        public const float DefaultInferenceHz = 120f;
#else
        public const float DefaultInferenceHz = 30f;
#endif
        public const string StrengthPrefsKey = "ABPlayer.OnDevice3D.Strength.v2";
        public const string ConvergencePrefsKey = "ABPlayer.OnDevice3D.Convergence.v1";
        public const string DepthContrastPrefsKey = "ABPlayer.OnDevice3D.DepthContrast.v1";
        public const string AdaptiveContrastPrefsKey = "ABPlayer.OnDevice3D.AdaptiveContrast.v1";
        public const string DepthFilterPrefsKey = "ABPlayer.OnDevice3D.DepthFilter.v1";
        public const string SmoothingPrefsKey = "ABPlayer.OnDevice3D.Smoothing.v1";
        public const string EdgeBlendPrefsKey = "ABPlayer.OnDevice3D.EdgeBlend.v1";

        // 4 slots give clean separation across displayed / inFlight / readback / latestWrite
        // (and headroom for future overlapped readback without overwriting pinned displayed RGB).
        const int RingSlotCount = 4;
        const float DefaultFgDilation = 0.45f;
        const float LandscapeSigmaX = 3.0f;
        const float LandscapeSigmaY = 4.5f;
        const float PortraitSigmaX = 2.2f;
        const float PortraitSigmaY = 6.5f;
        const float StaticSquareSigmaX = 3.5f;
        const float StaticSquareSigmaY = 4.5f;
        const int PostPassDilate = 0;
        const int PostPassBlurX = 1;
        const int PostPassBlurYAndTaper = 2;
        const int PostPassTemporalEma = 3;

        // Native plugin P/Invoke bindings (libabplayer_depth.so on Android ARM64, abplayer_depth.dll on Win64)
        static class Native
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            const string LibName = "abplayer_depth";
#else
            const string LibName = "abplayer_depth";
#endif
            public const int StateInitializing = 0;
            public const int StateReady = 1;
            public const int StateError = 2;
            public const int StateShutdown = 3;

            [StructLayout(LayoutKind.Sequential)]
            public struct ResultMeta
            {
                public long frame_seq;
                public long media_pts_ms;
                public int generation;
                public int width;
                public int height;
                public int scene_cut;
                public float inference_ms;
                public float raw_min;
                public float raw_max;
                public float confidence;
            }

            [StructLayout(LayoutKind.Sequential)]
            public struct EngineInfo
            {
                public int state;
                public int input_width;
                public int input_height;
                public int output_width;
                public int output_height;
                public int using_gpu;
                public int fully_gpu_accelerated;
                public float init_ms;
                public int completed_frames;
            }

            [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
            public static extern IntPtr abp_depth_create_async(
                [MarshalAs(UnmanagedType.LPUTF8Str)] string modelPath,
                [MarshalAs(UnmanagedType.LPUTF8Str)] string runtimeLibDir,
                [MarshalAs(UnmanagedType.LPUTF8Str)] string cacheDir,
                [MarshalAs(UnmanagedType.LPUTF8Str)] string cacheKey,
                int useGpu,
                int gpuPriorityLow,
                int kernelBatchSize);

            [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
            public static extern IntPtr abp_depth_create_from_fd_async(
                int fd,
                long offset,
                long length,
                [MarshalAs(UnmanagedType.LPUTF8Str)] string runtimeLibDir,
                [MarshalAs(UnmanagedType.LPUTF8Str)] string cacheDir,
                [MarshalAs(UnmanagedType.LPUTF8Str)] string cacheKey,
                int useGpu,
                int gpuPriorityLow,
                int kernelBatchSize);

            [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
            public static extern void abp_depth_destroy(IntPtr engine);

            [DllImport(LibName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
            public static extern int abp_depth_get_info(
                IntPtr engine,
                out EngineInfo outInfo,
                [Out] byte[] backendBuf,
                int backendCap,
                [Out] byte[] errBuf,
                int errCap);

            [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
            public static extern int abp_depth_submit_rgba(
                IntPtr engine,
                [In] byte[] rgba,
                int width,
                int height,
                long frameSeq,
                long mediaPtsMs,
                int generation,
                int flipY);

            [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
            public static extern void abp_depth_reset_temporal(IntPtr engine, int newGeneration);

            [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
            public static extern void abp_depth_set_adaptive_contrast(IntPtr engine, float adaptiveContrast);

            [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
            public static extern int abp_depth_try_acquire_r16(
                IntPtr engine,
                [Out] ushort[] outR16,
                int outCapElements,
                out ResultMeta outMeta);

#if ABPLAYER_PICO && UNITY_ANDROID && !UNITY_EDITOR
            [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
            public static extern int abp_depth_try_acquire_fp16(
                IntPtr engine, IntPtr outHalf, int outCapElements, out ResultMeta outMeta);
#endif

            [DllImport(LibName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
            public static extern int abp_depth_run_selftest(
                [MarshalAs(UnmanagedType.LPUTF8Str)] string modelPath,
                int fd,
                long offset,
                long length,
                [MarshalAs(UnmanagedType.LPUTF8Str)] string runtimeLibDir,
                [MarshalAs(UnmanagedType.LPUTF8Str)] string cacheDir,
                [MarshalAs(UnmanagedType.LPUTF8Str)] string cacheKey,
                int useGpu,
                StringBuilder summaryBuf,
                int summaryCap);
        }

        sealed class FrameSlot
        {
            public RenderTexture rgbFull;
            public RenderTexture rgbSmall;
            public long frameSeq = -1L;
            public long mediaPtsMs = -1L;
            public int generation = -1;
            public string sessionId = "";
            public bool hasData;
        }

        // Shader property IDs
        static readonly int PropSourceIsGamma = Shader.PropertyToID("_SourceIsGamma");
        static readonly int PropStereoLayout = Shader.PropertyToID("_StereoLayout");
        static readonly int PropRgbTex = Shader.PropertyToID("_RgbTex");
        static readonly int PropPrevDepthTex = Shader.PropertyToID("_PrevDepthTex");
        static readonly int PropPrevRgbTex = Shader.PropertyToID("_PrevRgbTex");
        static readonly int PropConvergence = Shader.PropertyToID("_Convergence");
        static readonly int PropFgDilation = Shader.PropertyToID("_FgDilation");
        static readonly int PropInvTwoSigma2 = Shader.PropertyToID("_InvTwoSigma2");
        static readonly int PropBorderTaperX = Shader.PropertyToID("_BorderTaperX");
        static readonly int PropBorderTaperY = Shader.PropertyToID("_BorderTaperY");
        static readonly int PropResetTemporal = Shader.PropertyToID("_ResetTemporal");
        static readonly int PropFilterEnabled = Shader.PropertyToID("_FilterEnabled");
        static readonly int PropSmoothEnabled = Shader.PropertyToID("_SmoothEnabled");

        static readonly int PropOnDevice3D = Shader.PropertyToID("_OnDevice3D");
        static readonly int PropDepthTex = Shader.PropertyToID("_DepthTex");
        static readonly int PropDepthStrength = Shader.PropertyToID("_DepthStrength");
        static readonly int PropDepthConvergence = Shader.PropertyToID("_DepthConvergence");
        static readonly int PropDepthContrast = Shader.PropertyToID("_DepthContrast");
        static readonly int PropDepthMix = Shader.PropertyToID("_DepthMix");
        static readonly int PropScreenAspect = Shader.PropertyToID("_ScreenAspect");
        static readonly int PropCornerRNorm = Shader.PropertyToID("_CornerRNorm");
        static readonly int PropFeatherWidth = Shader.PropertyToID("_FeatherWidth");
        static readonly int PropImmersive = Shader.PropertyToID("_Immersive");
        static readonly int PropSliderValue = Shader.PropertyToID("_SliderValue");
        static readonly int PropRelightBlend = Shader.PropertyToID("_RelightBlend");
        static readonly int PropOutwardFeatherMode = Shader.PropertyToID("_OutwardFeatherMode");
        static readonly int PropSrcBlend = Shader.PropertyToID("_SrcBlend");
        static readonly int PropDstBlend = Shader.PropertyToID("_DstBlend");
        static readonly int PropSrcBlendAlpha = Shader.PropertyToID("_SrcBlendAlpha");
        static readonly int PropDstBlendAlpha = Shader.PropertyToID("_DstBlendAlpha");
        static readonly int PropPremultiplyAlpha = Shader.PropertyToID("_PremultiplyAlpha");

        public bool IsActive { get; private set; }
        public bool HasValidDepth { get; private set; }
        public bool UsingAndroidNativeOverlay { get; private set; }
        public string ActiveBackendName { get; private set; } = "None";
        public string ActiveModelProfile { get; private set; } = "None";
        public string LastError { get; private set; } = "";
        public int CompletedInferences { get; private set; }
        public float LastInferenceMs { get; private set; }
        public float ObservedDepthHz { get; private set; }
        public float DepthAgeSeconds => HasValidDepth ? Mathf.Max(0f, Time.unscaledTime - lastDepthCompletedAt) : float.PositiveInfinity;
        public RenderTexture ActiveDepthTexture => HasValidDepth ? currentOutputDepthRt : null;
        public RenderTexture ActiveSyncedRgbTexture =>
            (HasValidDepth && displayedSlot >= 0 && displayedSlot < RingSlotCount) ? slots[displayedSlot].rgbFull : null;
#if ABPLAYER_PICO
        internal bool TryPresentedRgb(Texture texture, out long sequence, out long pts)
        {
            sequence = pts = -1;
            if (!texture || texture != ActiveSyncedRgbTexture) return false;
            var slot = slots[displayedSlot];
            sequence = slot.frameSeq;
            pts = slot.mediaPtsMs;
            return true;
        }
#endif

        public float TargetInferenceHz { get; set; } = DefaultInferenceHz;
        public float StereoStrength { get; private set; } = DefaultStereoStrength;
        // Only an explicit click in a live native video session can select the old maximum.
        public bool PicoExtreme { get; private set; }
        public bool CanSelectPicoExtreme => UsingAndroidNativeOverlay && HasValidDepth &&
            ActiveBackendName == "PicoMono2Stereo";
        public string StereoStrengthLabel => PicoExtreme ? "极限" : $"{StereoStrength * 100f:0.00}%";

        public void SetPicoExtreme(bool enabled)
        {
#if ABPLAYER_PICO
            if (enabled == PicoExtreme || (enabled && !CanSelectPicoExtreme)) return;
            var player = MyVulkanSurfacePlugin.Instance;
            if (Application.isPlaying && (!player || player.OnDeviceDepth != this ||
                !player.SetPicoNativeExtreme(enabled))) return;
            PicoExtreme = enabled;
            StateChanged?.Invoke();
#endif
        }
        public float Convergence { get; private set; } = DefaultConvergence;
        public float DepthContrast { get; private set; } = DefaultDepthContrast;
        public float AdaptiveContrast { get; private set; } = DefaultAdaptiveContrast;
        public bool DepthFilterEnabled { get; private set; } = DefaultDepthFilterEnabled;
        public bool SmoothingEnabled { get; private set; } = DefaultSmoothingEnabled;
        public bool EdgeBlendEnabled { get; private set; } = DefaultEdgeBlendEnabled;
        public float DepthMix => currentDepthMix;

        public bool IsAllDefaults => !PicoExtreme &&
            Mathf.Abs(StereoStrength - DefaultStereoStrength) < 0.0002f &&
            Mathf.Abs(Convergence - DefaultConvergence) < 0.002f &&
            Mathf.Abs(DepthContrast - DefaultDepthContrast) < 0.005f &&
            Mathf.Abs(AdaptiveContrast - DefaultAdaptiveContrast) < 0.005f &&
            DepthFilterEnabled == DefaultDepthFilterEnabled &&
            SmoothingEnabled == DefaultSmoothingEnabled &&
            EdgeBlendEnabled == DefaultEdgeBlendEnabled;

        public event Action StateChanged;

        IntPtr engineHandle = IntPtr.Zero;
        int engineState = Native.StateShutdown;
        bool activeIsPortrait;
        bool activeUsesStaticModel;
        bool requestedStaticModel;
        bool photoInput;
        int modelWidth = LandscapeWidth;
        int modelHeight = LandscapeHeight;
        static int staticPhotoModelAvailableCache = -1;
        internal bool IsUsingStaticPhotoModel => activeUsesStaticModel;

        readonly FrameSlot[] slots = new FrameSlot[RingSlotCount];
        int displayedSlot = -1;
        int inFlightSlot = -1;
        int readbackSlot = -1;
        int latestWriteSlot = -1;
        int readbackToken;

        Material preprocessMat;
        Material postMat;
        Texture2D rawDepthTex;
        CommandBuffer depthCommands;
#if ABPLAYER_PICO && UNITY_ANDROID && !UNITY_EDITOR
        // The swan ARM translation layer can crash in Unity's immediate
        // single-channel R16 -> RHalf ImageFilters::Blit path.
        const int DepthGuard = 32;
        const ushort DepthCanary = 0xaba5;
        ushort[] emulatorRgbaHalf;
        GCHandle emulatorDepthPin;
#endif
        bool rawDepthUsesR16 = true;
        ushort[] rawDepthBuffer;
        byte[] rawDepthRgba32Buffer;
        byte[] readbackStagingBytes;
        RenderTexture prevSmallRgbRt;
        RenderTexture dilatedDepthRt;
        RenderTexture blurTmpDepthRt;
        RenderTexture refinedDepthRt;
        RenderTexture emaDepthA;
        RenderTexture emaDepthB;
        RenderTexture currentOutputDepthRt;
        bool emaPingPong;

        string currentSessionId = "";
        int currentGeneration;
        int nativeGeneration = 1;
        long currentFrameSeq;
        long currentMediaPtsMs = -1L;
        bool currentFrameFullRgb;
        Texture latestVideoTexture;

        long lastSubmittedFrameSeq = -1L;
        long lastSubmittedPtsMs = -1L;
        string completedSessionId = "";
        int completedGeneration = -1;
        float lastDepthCompletedAt = -10f;
        float nextSubmitAt;
        bool needsTemporalReset = true;
        float currentDepthMix;
        float targetDepthMix;

        // IL2CPP replaces a marshalled StringBuilder with a buffer just large
        // enough for the last value. A short "Initializing" would truncate the
        // next backend name and an empty error string could hide a later error.
        readonly byte[] nativeBackend = new byte[64];
        readonly byte[] nativeError = new byte[256];

        void Awake()
        {
            for (int i = 0; i < RingSlotCount; i++) slots[i] = new FrameSlot();
            LoadSavedSettings();
        }

        void LoadSavedSettings()
        {
            ReadPersistedSettings(out float strength, out float convergence, out float contrast,
                out float adaptive, out bool filter, out bool smoothing, out bool edgeBlend);
            StereoStrength = strength;
            Convergence = convergence;
            DepthContrast = contrast;
            AdaptiveContrast = adaptive;
            DepthFilterEnabled = filter;
            SmoothingEnabled = smoothing;
            EdgeBlendEnabled = edgeBlend;
        }

        internal static void ReadPersistedSettings(
            out float strength,
            out float convergence,
            out float contrast,
            out float adaptive,
            out bool filter,
            out bool smoothing,
            out bool edgeBlend)
        {
            strength = DefaultStereoStrength;
            convergence = DefaultConvergence;
            contrast = DefaultDepthContrast;
            adaptive = DefaultAdaptiveContrast;
            filter = DefaultDepthFilterEnabled;
            smoothing = DefaultSmoothingEnabled;
            edgeBlend = DefaultEdgeBlendEnabled;

            if (PlayerPrefs.HasKey(StrengthPrefsKey))
            {
                float saved = PlayerPrefs.GetFloat(StrengthPrefsKey, DefaultStereoStrength);
                if (float.IsFinite(saved))
                    strength = Mathf.Clamp(saved, MinStereoStrength, MaxStereoStrength);
            }
            if (PlayerPrefs.HasKey(ConvergencePrefsKey))
            {
                float saved = PlayerPrefs.GetFloat(ConvergencePrefsKey, DefaultConvergence);
                if (float.IsFinite(saved))
                    convergence = Mathf.Clamp(saved, MinConvergence, MaxConvergence);
            }
            if (PlayerPrefs.HasKey(DepthContrastPrefsKey))
            {
                float saved = PlayerPrefs.GetFloat(DepthContrastPrefsKey, DefaultDepthContrast);
                if (float.IsFinite(saved))
                    contrast = Mathf.Clamp(saved, MinDepthContrast, MaxDepthContrast);
            }
            if (PlayerPrefs.HasKey(AdaptiveContrastPrefsKey))
            {
                float saved = PlayerPrefs.GetFloat(AdaptiveContrastPrefsKey, DefaultAdaptiveContrast);
                if (float.IsFinite(saved))
                    adaptive = Mathf.Clamp(saved, MinAdaptiveContrast, MaxAdaptiveContrast);
            }
            if (PlayerPrefs.HasKey(DepthFilterPrefsKey))
                filter = PlayerPrefs.GetInt(DepthFilterPrefsKey, DefaultDepthFilterEnabled ? 1 : 0) != 0;
            if (PlayerPrefs.HasKey(SmoothingPrefsKey))
                smoothing = PlayerPrefs.GetInt(SmoothingPrefsKey, DefaultSmoothingEnabled ? 1 : 0) != 0;
            if (PlayerPrefs.HasKey(EdgeBlendPrefsKey))
                edgeBlend = PlayerPrefs.GetInt(EdgeBlendPrefsKey, DefaultEdgeBlendEnabled ? 1 : 0) != 0;
        }

        /// <summary>
        /// Reads the user's live OnDevice3D calibration settings (preferring the active player
        /// controller when present so unsaved live adjustments take effect immediately, otherwise
        /// falling back to persisted PlayerPrefs).
        /// </summary>
        internal static void ReadEffectiveSettings(
            out float strength,
            out float convergence,
            out float contrast,
            out float adaptive,
            out bool smoothing,
            out bool edgeBlend)
        {
            var live = MyVulkanSurfacePlugin.Instance ? MyVulkanSurfacePlugin.Instance.OnDeviceDepth : null;
            if (live != null)
            {
                strength = Mathf.Clamp(live.StereoStrength, MinStereoStrength, MaxStereoStrength);
                convergence = Mathf.Clamp(live.Convergence, MinConvergence, MaxConvergence);
                contrast = Mathf.Clamp(live.DepthContrast, MinDepthContrast, MaxDepthContrast);
                adaptive = Mathf.Clamp(live.AdaptiveContrast, MinAdaptiveContrast, MaxAdaptiveContrast);
                smoothing = live.SmoothingEnabled;
                edgeBlend = live.EdgeBlendEnabled;
                return;
            }
            ReadPersistedSettings(out strength, out convergence, out contrast, out adaptive, out _, out smoothing, out edgeBlend);
        }

        internal bool SyncFromEffectiveSettings(bool reconditionIfChanged = false)
        {
            var live = MyVulkanSurfacePlugin.Instance ? MyVulkanSurfacePlugin.Instance.OnDeviceDepth : null;
            if (ReferenceEquals(live, this)) return false;
            ReadEffectiveSettings(out float strength, out float convergence, out float contrast,
                out float adaptive, out bool smoothing, out bool edgeBlend);

            bool warpChanged = Mathf.Abs(StereoStrength - strength) >= 0.0001f ||
                               Mathf.Abs(Convergence - convergence) >= 0.0005f ||
                               Mathf.Abs(DepthContrast - contrast) >= 0.002f;
            bool condChanged = Mathf.Abs(Convergence - convergence) >= 0.0005f ||
                               SmoothingEnabled != smoothing ||
                               EdgeBlendEnabled != edgeBlend;
            bool adaptiveChanged = Mathf.Abs(AdaptiveContrast - adaptive) >= 0.002f;

            StereoStrength = strength;
            Convergence = convergence;
            DepthContrast = contrast;
            AdaptiveContrast = adaptive;
            SmoothingEnabled = smoothing;
            EdgeBlendEnabled = edgeBlend;

            if (adaptiveChanged && engineHandle != IntPtr.Zero)
            {
                try { Native.abp_depth_set_adaptive_contrast(engineHandle, AdaptiveContrast); }
                catch (EntryPointNotFoundException) { }
            }
            if (reconditionIfChanged && condChanged && HasValidDepth)
                PushLiveParams(reconditionDepth: true, reInferPaused: false);

            return warpChanged || condChanged;
        }

        internal static bool IsStaticPhotoModelAvailable()
        {
            if (staticPhotoModelAvailableCache >= 0) return staticPhotoModelAvailableCache == 1;
            bool ok = false;
            if (Application.platform == RuntimePlatform.Android)
            {
                if (TryOpenAndroidAssetFd("Depth/" + StaticPhotoModelFile, out AndroidJavaObject afd, out _, out _, out _))
                {
                    CloseAndroidAfd(afd);
                    ok = true;
                }
            }
            else
            {
                string p = Path.Combine(Application.streamingAssetsPath, "Depth", StaticPhotoModelFile);
                ok = File.Exists(p);
            }
            staticPhotoModelAvailableCache = ok ? 1 : 0;
            return ok;
        }

        bool IsMeshActive => MyVulkanSurfacePlugin.Instance != null && MyVulkanSurfacePlugin.Instance.OnDevice3DMeshActive;

        bool IsRingSlotTexture(Texture tex)
        {
            if (!tex) return false;
            for (int i = 0; i < RingSlotCount; i++)
            {
                if (slots[i] != null && (ReferenceEquals(slots[i].rgbFull, tex) || ReferenceEquals(slots[i].rgbSmall, tex)))
                    return true;
            }
            return false;
        }

        void DetachMeshFromRingTextures()
        {
            if (photoInput) return;
            Material screenMat = Relighted.GetSpaitalVideoMaterial();
            if (!screenMat) return;
            ResetScreenMaterialTo2D(screenMat);
            Texture fallback = latestVideoTexture != null
                ? latestVideoTexture
                : (MyVulkanSurfacePlugin.Instance != null ? MyVulkanSurfacePlugin.Instance.VideoTexture : null);
            if (fallback != null)
            {
                screenMat.mainTexture = fallback;
            }
            else if (IsRingSlotTexture(screenMat.mainTexture))
            {
                screenMat.mainTexture = null;
            }
        }

        public void SyncAndroidNativeState(bool active, bool ready, string backend, string profile, string error)
        {
            // A new native session always starts on the saved ordinary strength.
            PicoExtreme = false;
            UsingAndroidNativeOverlay = active;
            IsActive = active;
            HasValidDepth = active && ready;
            ActiveBackendName = string.IsNullOrEmpty(backend) ? (active ? "Initializing" : "None") : backend;
            ActiveModelProfile = string.IsNullOrEmpty(profile) ? (active ? "NativeOverlay" : "None") : profile;
            LastError = error ?? "";
            currentDepthMix = HasValidDepth ? 1f : 0f;
            targetDepthMix = currentDepthMix;
            StateChanged?.Invoke();
        }

        public static void GetPresetValues(OnDeviceDepthPreset preset, out float strength, out float contrast)
        {
            switch (preset)
            {
                case OnDeviceDepthPreset.Comfort:
                    strength = 0.012f;
                    contrast = 0.90f;
                    return;
                case OnDeviceDepthPreset.Strong:
                    strength = 0.026f;
                    contrast = 1.15f;
                    return;
                default:
                    strength = DefaultStereoStrength;
                    contrast = DefaultDepthContrast;
                    return;
            }
        }

        public static string PresetLabel(OnDeviceDepthPreset preset) => preset switch
        {
            OnDeviceDepthPreset.Comfort => "舒适",
            OnDeviceDepthPreset.Strong => "强烈",
            _ => "标准"
        };

        public bool MatchesPreset(OnDeviceDepthPreset preset)
        {
            if (PicoExtreme) return false;
            GetPresetValues(preset, out float s, out float c);
            return Mathf.Abs(StereoStrength - s) < 0.0006f && Mathf.Abs(DepthContrast - c) < 0.03f;
        }

        public string ActivePresetSummaryLabel()
        {
            if (PicoExtreme) return "极限";
            if (MatchesPreset(OnDeviceDepthPreset.Comfort)) return "舒适";
            if (MatchesPreset(OnDeviceDepthPreset.Standard)) return "标准";
            if (MatchesPreset(OnDeviceDepthPreset.Strong)) return "强烈";
            return "自定义";
        }

        public void ApplyPreset(OnDeviceDepthPreset preset, bool persist = true)
        {
            SetPicoExtreme(false);
            GetPresetValues(preset, out float targetStrength, out float targetContrast);
            bool changed = Mathf.Abs(StereoStrength - targetStrength) >= 0.0001f ||
                           Mathf.Abs(DepthContrast - targetContrast) >= 0.001f;
            StereoStrength = Mathf.Clamp(targetStrength, MinStereoStrength, MaxStereoStrength);
            DepthContrast = Mathf.Clamp(targetContrast, MinDepthContrast, MaxDepthContrast);
            if (!changed) return;
            PersistSettingsIfAllowed(persist);
            PushLiveParams(reconditionDepth: false, reInferPaused: false);
            StateChanged?.Invoke();
        }

        public void SetStereoStrength(float strength, bool persist = true)
        {
            if (!float.IsFinite(strength)) return;
            SetPicoExtreme(false);
            float clamped = Mathf.Clamp(strength, MinStereoStrength, MaxStereoStrength);
            if (Mathf.Abs(clamped - StereoStrength) < 0.0001f) return;
            StereoStrength = clamped;
            PersistSettingsIfAllowed(persist);
            PushLiveParams(reconditionDepth: false, reInferPaused: false);
            StateChanged?.Invoke();
        }

        public void SetConvergence(float convergence, bool persist = true)
        {
            if (!float.IsFinite(convergence)) return;
            float clamped = Mathf.Clamp(convergence, MinConvergence, MaxConvergence);
            if (Mathf.Abs(clamped - Convergence) < 0.0005f) return;
            Convergence = clamped;
            PersistSettingsIfAllowed(persist);
            PushLiveParams(reconditionDepth: true, reInferPaused: false);
            StateChanged?.Invoke();
        }

        public void SetDepthContrast(float contrast, bool persist = true)
        {
            if (!float.IsFinite(contrast)) return;
            float clamped = Mathf.Clamp(contrast, MinDepthContrast, MaxDepthContrast);
            if (Mathf.Abs(clamped - DepthContrast) < 0.002f) return;
            DepthContrast = clamped;
            PersistSettingsIfAllowed(persist);
            PushLiveParams(reconditionDepth: false, reInferPaused: false);
            StateChanged?.Invoke();
        }

        public void SetAdaptiveContrast(float adaptive, bool persist = true)
        {
            if (!float.IsFinite(adaptive)) return;
            float clamped = Mathf.Clamp(adaptive, MinAdaptiveContrast, MaxAdaptiveContrast);
            if (Mathf.Abs(clamped - AdaptiveContrast) < 0.002f) return;
            AdaptiveContrast = clamped;
            PersistSettingsIfAllowed(persist);
            PushLiveParams(reconditionDepth: false, reInferPaused: true);
            StateChanged?.Invoke();
        }

        public void SetDepthFilterEnabled(bool enabled, bool persist = true)
        {
            if (DepthFilterEnabled == enabled) return;
            DepthFilterEnabled = enabled;
            if (!enabled) needsTemporalReset = true;
            PersistSettingsIfAllowed(persist);
            PushLiveParams(reconditionDepth: true, reInferPaused: false);
            StateChanged?.Invoke();
        }

        public void SetSmoothingEnabled(bool enabled, bool persist = true)
        {
            if (SmoothingEnabled == enabled) return;
            SmoothingEnabled = enabled;
            PersistSettingsIfAllowed(persist);
            PushLiveParams(reconditionDepth: true, reInferPaused: false);
            StateChanged?.Invoke();
        }

        public void SetEdgeBlendEnabled(bool enabled, bool persist = true)
        {
            if (EdgeBlendEnabled == enabled) return;
            EdgeBlendEnabled = enabled;
            PersistSettingsIfAllowed(persist);
            PushLiveParams(reconditionDepth: true, reInferPaused: false);
            StateChanged?.Invoke();
        }

        public void ResetStereoStrength(bool persist = true) => SetStereoStrength(DefaultStereoStrength, persist);

        public void ResetAllSettings(bool persist = true)
        {
            SetPicoExtreme(false);
            StereoStrength = DefaultStereoStrength;
            Convergence = DefaultConvergence;
            DepthContrast = DefaultDepthContrast;
            AdaptiveContrast = DefaultAdaptiveContrast;
            DepthFilterEnabled = DefaultDepthFilterEnabled;
            SmoothingEnabled = DefaultSmoothingEnabled;
            EdgeBlendEnabled = DefaultEdgeBlendEnabled;
            PersistSettingsIfAllowed(persist);
            PushLiveParams(reconditionDepth: true, reInferPaused: true);
            StateChanged?.Invoke();
        }

        void PersistSettingsIfAllowed(bool persist)
        {
            if (!persist || !MyVulkanSurfacePlugin.CanPersistPictureSettings()) return;
            PlayerPrefs.SetFloat(StrengthPrefsKey, StereoStrength);
            PlayerPrefs.SetFloat(ConvergencePrefsKey, Convergence);
            PlayerPrefs.SetFloat(DepthContrastPrefsKey, DepthContrast);
            PlayerPrefs.SetFloat(AdaptiveContrastPrefsKey, AdaptiveContrast);
            PlayerPrefs.SetInt(DepthFilterPrefsKey, DepthFilterEnabled ? 1 : 0);
            PlayerPrefs.SetInt(SmoothingPrefsKey, SmoothingEnabled ? 1 : 0);
            PlayerPrefs.SetInt(EdgeBlendPrefsKey, EdgeBlendEnabled ? 1 : 0);
            PlayerPrefs.Save();
        }

        void PushLiveParams(bool reconditionDepth, bool reInferPaused)
        {
            if (Application.platform == RuntimePlatform.Android && MyVulkanSurfacePlugin.Instance != null)
            {
                MyVulkanSurfacePlugin.Instance.SyncAndroidOnDevice3DParams(
                    StereoStrength, Convergence, DepthContrast, AdaptiveContrast,
                    DepthFilterEnabled, SmoothingEnabled, EdgeBlendEnabled);
                if (UsingAndroidNativeOverlay) return;
            }
            if (engineHandle != IntPtr.Zero)
            {
                try { Native.abp_depth_set_adaptive_contrast(engineHandle, AdaptiveContrast); }
                catch (EntryPointNotFoundException) { }
            }
            if (reInferPaused && IsActive)
            {
                lastSubmittedFrameSeq = -1L;
                nextSubmitAt = 0f;
            }
            if (reconditionDepth && IsActive && HasValidDepth)
            {
                ReconditionLatestDepth();
            }
            ApplyMaterialState(Relighted.GetSpaitalVideoMaterial(), IsMeshActive);
        }

        internal void ReconditionLatestDepth()
        {
            if (!postMat || !rawDepthTex || !dilatedDepthRt || !blurTmpDepthRt || !refinedDepthRt)
                return;
            Texture conditionSrc = photoInput
                ? (Texture)rawDepthTex
                : (DepthFilterEnabled && emaDepthA && emaDepthB
                    ? (Texture)(emaPingPong ? emaDepthB : emaDepthA)
                    : rawDepthTex);
            if (!conditionSrc) return;
            ConditionDepthForDisplay(
                postMat, conditionSrc, dilatedDepthRt, blurTmpDepthRt, refinedDepthRt,
                activeIsPortrait, Convergence, depthCommands,
                SmoothingEnabled, EdgeBlendEnabled);
            currentOutputDepthRt = refinedDepthRt;
        }

        public bool IsReadyForDisplay(string sessionId) =>
            IsActive && HasValidDepth && currentOutputDepthRt != null && ActiveSyncedRgbTexture != null &&
            !string.IsNullOrEmpty(sessionId) &&
            string.Equals(completedSessionId, sessionId, StringComparison.Ordinal) &&
            completedGeneration == currentGeneration &&
            currentFrameFullRgb;

        // The album owns a separate controller. Retain the compiled model across
        // photos of the same orientation, never the previous frame's depth.
        internal void ClearPhoto()
        {
            if (!photoInput) return;
            enabled = false;
            if (IsActive) InvalidateDepthForDiscontinuity();
            HasValidDepth = false;
            currentOutputDepthRt = null;
            displayedSlot = -1;
        }

        internal bool SubmitPhoto(Texture image, bool highQualityStatic = false)
        {
            photoInput = true;
            SyncFromEffectiveSettings();
            requestedStaticModel = highQualityStatic && IsStaticPhotoModelAvailable();
            if (!Activate("photo", image.height > image.width, out _)) return false;
            enabled = true;
            CaptureFrameToRing(image, ++currentFrameSeq, 0, currentGeneration, currentSessionId, 0,
                QualitySettings.activeColorSpace == ColorSpace.Gamma);
            return true;
        }

        public bool Activate(string sessionId, out string error)
        {
            requestedStaticModel = false;
            return Activate(sessionId, DetectInitialPortrait(), out error);
        }

        bool Activate(string sessionId, bool wantPortrait, out string error)
        {
            error = "";
            LastError = "";

            if (IsActive && engineHandle != IntPtr.Zero)
            {
                bool needRecreate = requestedStaticModel != activeUsesStaticModel ||
                    (!requestedStaticModel && wantPortrait != activeIsPortrait);
                if (needRecreate)
                {
                    if (!RecreateEngineForOrientation(wantPortrait, out error))
                    {
                        LastError = error;
                        Deactivate();
                        return false;
                    }
                }
                else
                {
                    activeIsPortrait = wantPortrait;
                }
                if (!string.Equals(currentSessionId, sessionId ?? "", StringComparison.Ordinal))
                {
                    currentSessionId = sessionId ?? "";
                    InvalidateDepthForDiscontinuity();
                }
                return true;
            }

            try
            {
                EnsureShadersAndMaterials();
                if (!StartNativeEngine(wantPortrait, out error))
                    throw new InvalidOperationException(error);

                EnsureDepthResources();

                IsActive = true;
                currentSessionId = sessionId ?? "";
                currentGeneration = 0;
                nativeGeneration = 1;
                currentFrameSeq = 0;
                currentMediaPtsMs = -1L;
                currentFrameFullRgb = false;
                completedSessionId = "";
                completedGeneration = -1;
                lastSubmittedFrameSeq = -1L;
                lastSubmittedPtsMs = -1L;
                HasValidDepth = false;
                needsTemporalReset = true;
                displayedSlot = -1;
                inFlightSlot = -1;
                CancelPendingReadback();
                latestWriteSlot = -1;
                currentDepthMix = 0f;
                targetDepthMix = 1f;
                nextSubmitAt = 0f;
                CompletedInferences = 0;
                ObservedDepthHz = 0f;
                LastInferenceMs = 0f;

                Debug.Log($"[OnDeviceDepth] Activated LiteRT 2.4.1 async engine profile={ActiveModelProfile}, strength={StereoStrength:F3}, conv={Convergence:F2}");
                StateChanged?.Invoke();
                return true;
            }
            catch (Exception e)
            {
                error = e.Message;
                LastError = e.Message;
                Debug.LogError($"[OnDeviceDepth] Activation failed, rolling back to 2D: {e}");
                Deactivate();
                return false;
            }
        }

        public void Deactivate()
        {
            bool wasActive = IsActive || engineHandle != IntPtr.Zero || HasValidDepth;
            // Detach visible Screen Mesh from ring-slot RTs BEFORE clearing latestVideoTexture or destroying RTs,
            // so fault rollbacks (StateError / post-process exception) never sample a destroyed texture during Android's 0.45s Overlay handoff.
            DetachMeshFromRingTextures();
            UsingAndroidNativeOverlay = false;
            IsActive = false;
            HasValidDepth = false;
            CancelPendingReadback();
            displayedSlot = -1;
            inFlightSlot = -1;
            latestWriteSlot = -1;
            latestVideoTexture = null;
            currentOutputDepthRt = null;
            currentDepthMix = 0f;
            targetDepthMix = 0f;
            completedSessionId = "";
            completedGeneration = -1;
            currentFrameFullRgb = false;
            ActiveBackendName = "None";
            ActiveModelProfile = "None";
            engineState = Native.StateShutdown;

            if (engineHandle != IntPtr.Zero)
            {
                Native.abp_depth_destroy(engineHandle);
                engineHandle = IntPtr.Zero;
            }

            ReleaseDepthResources();

            if (wasActive) StateChanged?.Invoke();
        }

        public void NotifySeekOrDiscontinuity()
        {
            if (!IsActive) return;
            InvalidateDepthForDiscontinuity();
        }

        void InvalidateDepthForDiscontinuity()
        {
            needsTemporalReset = true;
            currentDepthMix = 0f;
            nextSubmitAt = 0f;
            lastSubmittedFrameSeq = -1L;
            lastSubmittedPtsMs = -1L;
            CancelPendingReadback();
            inFlightSlot = -1;
            latestWriteSlot = -1;
            nativeGeneration++;
            if (engineHandle != IntPtr.Zero)
                Native.abp_depth_reset_temporal(engineHandle, nativeGeneration);
            if (!photoInput) ApplyMaterialState(Relighted.GetSpaitalVideoMaterial(), IsMeshActive);
        }

        /// <summary>
        /// Called on Unity's main thread immediately after MyVulkanSurfacePlugin binds a new video frame.
        /// Copies the active video texture into a pinned Unity-owned ring slot BEFORE the AHB can be
        /// retired, preserving Vulkan FOREIGN_EXT queue safety and guaranteeing exact RGB+Depth frame lock.
        /// </summary>
        public void OnVideoFrameReceived(
            Texture videoTexture,
            long frameSeq,
            long mediaPtsMs,
            int generation,
            bool isFullRgb,
            string sessionId,
            int stereoLayout,
            bool sourceIsGamma)
        {
            if (!IsActive || UsingAndroidNativeOverlay || engineHandle == IntPtr.Zero || !videoTexture) return;

            bool sessionChanged = !string.Equals(currentSessionId, sessionId ?? "", StringComparison.Ordinal);
            bool genChanged = generation != currentGeneration;
            bool largePtsJump = currentMediaPtsMs >= 0 && mediaPtsMs >= 0 && Math.Abs(mediaPtsMs - currentMediaPtsMs) > 650L;

            currentSessionId = sessionId ?? "";
            currentGeneration = generation;
            currentFrameSeq = frameSeq;
            currentMediaPtsMs = mediaPtsMs;
            currentFrameFullRgb = isFullRgb;
            latestVideoTexture = videoTexture;

            if (sessionChanged || genChanged || largePtsJump)
            {
                needsTemporalReset = true;
                nativeGeneration++;
                if (engineHandle != IntPtr.Zero)
                    Native.abp_depth_reset_temporal(engineHandle, nativeGeneration);
                CancelPendingReadback();
                inFlightSlot = -1;
                latestWriteSlot = -1;
                lastSubmittedFrameSeq = -1L;
                lastSubmittedPtsMs = -1L;
                if (sessionChanged || genChanged)
                {
                    HasValidDepth = false;
                    displayedSlot = -1;
                    currentDepthMix = 0f;
                    DetachMeshFromRingTextures();
                }
                else
                {
                    currentDepthMix = Mathf.Min(currentDepthMix, 0.15f);
                }
                nextSubmitAt = 0f;
            }

            if (!isFullRgb) return;

            // Detect orientation switch (e.g., 16:9 landscape -> 9:16 portrait vertical video)
            bool incomingPortrait = videoTexture.height > videoTexture.width;
            if (incomingPortrait != activeIsPortrait && videoTexture.width >= 64 && videoTexture.height >= 64)
            {
                if (!RecreateEngineForOrientation(incomingPortrait, out string orientErr))
                {
                    Debug.LogError($"[OnDeviceDepth] Orientation switch failed: {orientErr}");
                    LastError = orientErr;
                    Deactivate();
                    return;
                }
            }

            CaptureFrameToRing(videoTexture, frameSeq, mediaPtsMs, generation, sessionId ?? "", stereoLayout, sourceIsGamma);
            TryDispatchReadback();
        }

        void CaptureFrameToRing(
            Texture videoTexture,
            long frameSeq,
            long mediaPtsMs,
            int generation,
            string sessionId,
            int stereoLayout,
            bool sourceIsGamma)
        {
            int writeIdx = PickFreeWriteSlot();
            if (writeIdx < 0) return;

            var slot = slots[writeIdx];
            var prevActive = RenderTexture.active;
            try
            {
                if (photoInput)
                {
                    // The original sRGB texture remains available for display at full resolution.
                    if (!slot.rgbSmall)
                        slot.rgbSmall = CreateRt(modelWidth, modelHeight, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
                }
                else
                {
                    GetClampedRingDimensions(videoTexture.width, videoTexture.height, out int fullW, out int fullH);
                    EnsureSlotTextures(slot, fullW, fullH, modelWidth, modelHeight);
                    Graphics.Blit(videoTexture, slot.rgbFull);
                }

                // Preprocess into the chosen model's dimensions, sRGB [0,1] in Linear ARGB32.
                preprocessMat.SetFloat(PropSourceIsGamma, sourceIsGamma ? 1f : 0f);
                preprocessMat.SetFloat(PropStereoLayout, stereoLayout);
                Graphics.Blit(videoTexture, slot.rgbSmall, preprocessMat, 0);
            }
            finally
            {
                RenderTexture.active = prevActive;
            }

            slot.frameSeq = frameSeq;
            slot.mediaPtsMs = mediaPtsMs;
            slot.generation = generation;
            slot.sessionId = sessionId;
            slot.hasData = true;
            latestWriteSlot = writeIdx;
        }

        int PickFreeWriteSlot()
        {
            // Prefer overwriting an unpinned latestWriteSlot if nothing has promoted it yet.
            if (latestWriteSlot >= 0 && latestWriteSlot != displayedSlot &&
                latestWriteSlot != inFlightSlot && latestWriteSlot != readbackSlot)
                return latestWriteSlot;

            for (int i = 0; i < RingSlotCount; i++)
            {
                if (i != displayedSlot && i != inFlightSlot && i != readbackSlot)
                    return i;
            }
            return -1;
        }

        void CancelPendingReadback()
        {
            readbackToken++;
            // Invalidating the callback does not stop an in-flight Vulkan copy.
            // Remove this texture from the ring until the request itself releases it.
            if (readbackSlot >= 0) slots[readbackSlot].rgbSmall = null;
            readbackSlot = -1;
        }

        void TryDispatchReadback()
        {
            if (!IsActive || engineHandle == IntPtr.Zero || engineState != Native.StateReady) return;
            if (readbackSlot >= 0 || inFlightSlot >= 0) return;
            if (latestWriteSlot < 0 || !slots[latestWriteSlot].hasData) return;

            var slot = slots[latestWriteSlot];
            bool needFirst = !HasValidDepth || completedGeneration != currentGeneration ||
                             !string.Equals(completedSessionId, currentSessionId, StringComparison.Ordinal);
            bool isNewFrame = slot.frameSeq != lastSubmittedFrameSeq || slot.mediaPtsMs != lastSubmittedPtsMs;
            bool dueByRate = Time.unscaledTime >= nextSubmitAt && isNewFrame;
            if (!needFirst && !dueByRate) return;

            int chosenSlot = latestWriteSlot;
            latestWriteSlot = -1;
            readbackSlot = chosenSlot;
            int token = readbackToken;
            int submitNativeGen = nativeGeneration;

            RenderTexture source = slot.rgbSmall;
            try
            {
                AsyncGPUReadback.Request(source, 0, TextureFormat.RGBA32, req =>
                {
                    if (token != readbackToken) ReleaseRt(ref source);
                    else OnSmallRgbReadback(req, chosenSlot, token, submitNativeGen);
                });
            }
            catch
            {
                readbackSlot = -1;
                throw;
            }
        }

        void OnSmallRgbReadback(AsyncGPUReadbackRequest req, int slotIdx, int token, int submitNativeGen)
        {
            if (!IsActive || engineHandle == IntPtr.Zero || token != readbackToken || readbackSlot != slotIdx)
                return;

            readbackSlot = -1;
            if (req.hasError)
            {
                Debug.LogWarning("[OnDeviceDepth] AsyncGPUReadback failed for frame slot " + slotIdx);
                return;
            }

            var slot = slots[slotIdx];
            if (!slot.hasData || !string.Equals(slot.sessionId, currentSessionId, StringComparison.Ordinal) ||
                slot.generation != currentGeneration)
                return;

            NativeArray<byte> data = req.GetData<byte>();
            int expectedBytes = modelWidth * modelHeight * 4;
            if (!data.IsCreated || data.Length < expectedBytes) return;

            if (readbackStagingBytes == null || readbackStagingBytes.Length != expectedBytes)
                readbackStagingBytes = new byte[expectedBytes];
            NativeArray<byte>.Copy(data, 0, readbackStagingBytes, 0, expectedBytes);

            int accepted = Native.abp_depth_submit_rgba(
                engineHandle, readbackStagingBytes, modelWidth, modelHeight,
                slot.frameSeq, slot.mediaPtsMs, submitNativeGen, flipY: 1);
            if (accepted == 1)
            {
                inFlightSlot = slotIdx;
                lastSubmittedFrameSeq = slot.frameSeq;
                lastSubmittedPtsMs = slot.mediaPtsMs;
                nextSubmitAt = Time.unscaledTime + (1f / Mathf.Clamp(TargetInferenceHz, 4f, DefaultInferenceHz));
            }
        }

        void Update()
        {
            if (!IsActive || UsingAndroidNativeOverlay || engineHandle == IntPtr.Zero) return;

            PollEngineState();
            if (!IsActive) return;

            PollCompletedDepth();
            if (photoInput)
            {
                if (IsActive && !HasValidDepth) TryDispatchReadback();
                return;
            }

            // Re-capture latest texture if paused or awaiting first frame when engine transitions to Ready
            if (engineState == Native.StateReady && readbackSlot < 0 && inFlightSlot < 0)
            {
                if (latestWriteSlot < 0 && latestVideoTexture != null && currentFrameFullRgb && !HasValidDepth)
                {
                    var p = MyVulkanSurfacePlugin.Instance;
                    bool isAndroid = Application.platform == RuntimePlatform.Android;
                    CaptureFrameToRing(latestVideoTexture, currentFrameSeq, currentMediaPtsMs,
                        currentGeneration, currentSessionId, p ? p.StereoLayout : 0, isAndroid);
                }
                TryDispatchReadback();
            }

            var player = MyVulkanSurfacePlugin.Instance;
            bool playing = player && player.IsPlaying.Value;
            bool stale = HasValidDepth && playing && DepthAgeSeconds > 0.85f;
            targetDepthMix = (!HasValidDepth || stale) ? 0f : 1f;
            float dt = Mathf.Min(Time.unscaledDeltaTime, 1f / 20f);
            float rate = targetDepthMix > currentDepthMix ? 4.0f : 5.0f;
            currentDepthMix = Mathf.MoveTowards(currentDepthMix, targetDepthMix, dt * rate);

            if (HasValidDepth)
                ApplyMaterialState(Relighted.GetSpaitalVideoMaterial(), player != null && player.OnDevice3DMeshActive);
        }

        static string ReadNativeText(byte[] buffer, string fallback)
        {
            int end = Array.IndexOf(buffer, (byte)0);
            return end == 0 ? fallback : Encoding.UTF8.GetString(buffer, 0, end < 0 ? buffer.Length : end);
        }

        void PollEngineState()
        {
            int st = Native.abp_depth_get_info(engineHandle, out var info, nativeBackend, nativeBackend.Length, nativeError, nativeError.Length);
            if (st != engineState)
            {
                engineState = st;
                ActiveBackendName = ReadNativeText(nativeBackend, "None");
                if (st == Native.StateReady)
                {
                    Debug.Log($"[OnDeviceDepth] Native engine ready: backend={ActiveBackendName} fullGpu={info.fully_gpu_accelerated} in={info.input_width}x{info.input_height} init={info.init_ms:F1}ms");
                    StateChanged?.Invoke();
                }
                else if (st == Native.StateError)
                {
                    LastError = ReadNativeText(nativeError, "Native LiteRT engine error");
                    Debug.LogError($"[OnDeviceDepth] Native engine failed, rolling back to 2D: {LastError}");
                    Deactivate();
                }
            }
        }

        int AcquireDepth(out Native.ResultMeta meta)
        {
#if ABPLAYER_PICO && UNITY_ANDROID && !UNITY_EDITOR
            if (emulatorRgbaHalf != null)
            {
                int pixels = modelWidth * modelHeight;
                IntPtr ptr = IntPtr.Add(emulatorDepthPin.AddrOfPinnedObject(), DepthGuard * sizeof(ushort));
                int got = Native.abp_depth_try_acquire_fp16(engineHandle, ptr, pixels, out meta);
                for (int i = 0; i < DepthGuard; i++)
                {
                    if (rawDepthBuffer[i] == DepthCanary && rawDepthBuffer[DepthGuard + pixels + i] == DepthCanary)
                        continue;
                    LastError = "Native depth output crossed the frame boundary";
                    Debug.LogError("[OnDeviceDepth] " + LastError);
                    Deactivate();
                    return -1;
                }
                return got;
            }
#endif
            return Native.abp_depth_try_acquire_r16(engineHandle, rawDepthBuffer, rawDepthBuffer.Length, out meta);
        }

        void PollCompletedDepth()
        {
            if (engineState != Native.StateReady || rawDepthBuffer == null || rawDepthTex == null) return;
            int got = AcquireDepth(out var meta);
            if (got != 1) return;

            int matchedSlot = inFlightSlot;
            inFlightSlot = -1;

            if (meta.generation != nativeGeneration || meta.width != modelWidth || meta.height != modelHeight)
                return;

            // Locate the exact RGB ring slot matching meta.frame_seq (strict zero-tearing lockstep!)
            if (matchedSlot < 0 || !slots[matchedSlot].hasData || slots[matchedSlot].frameSeq != meta.frame_seq)
            {
                matchedSlot = -1;
                for (int i = 0; i < RingSlotCount; i++)
                {
                    if (slots[i].hasData && slots[i].frameSeq == meta.frame_seq &&
                        slots[i].generation == currentGeneration &&
                        string.Equals(slots[i].sessionId, currentSessionId, StringComparison.Ordinal))
                    {
                        matchedSlot = i;
                        break;
                    }
                }
            }
            if (matchedSlot < 0) return;

            try
            {
                // 1. Upload 131 KB R16 depth map (or RGBA32 fallback if GPU lacks R16) to Unity GPU texture.
#if ABPLAYER_PICO && UNITY_ANDROID && !UNITY_EDITOR
                if (emulatorRgbaHalf != null)
                {
                    // All post passes consume red only. Keep the model output at FP16.
                    for (int i = 0; i < modelWidth * modelHeight; i++)
                        emulatorRgbaHalf[4 * i] = rawDepthBuffer[i + DepthGuard];
                    rawDepthTex.SetPixelData(emulatorRgbaHalf, 0);
                }
                else
#endif
                if (rawDepthUsesR16)
                {
                    rawDepthTex.SetPixelData(rawDepthBuffer, 0);
                }
                else
                {
                    int n = rawDepthBuffer.Length;
                    for (int i = 0; i < n; i++)
                    {
                        byte q = (byte)(rawDepthBuffer[i] >> 8);
                        int o = i * 4;
                        rawDepthRgba32Buffer[o + 0] = q;
                        rawDepthRgba32Buffer[o + 1] = q;
                        rawDepthRgba32Buffer[o + 2] = q;
                        rawDepthRgba32Buffer[o + 3] = 255;
                    }
                    rawDepthTex.SetPixelData(rawDepthRgba32Buffer, 0);
                }
                rawDepthTex.Apply(false, false);

                var slot = slots[matchedSlot];

                // 2. For video, lock static pixels via temporal EMA before spatial conditioning (mirrors NativeDepthPipeline V14).
                // 3. V14 spatial depth conditioning: 3x3 foreground dilation + Zhang & Tam asymmetric Gaussian + border taper.
                //    Keeps horizontal depth slope below the relief warp's stretch cutoff within [MinStereoStrength, MaxStereoStrength].
                var prevActive = RenderTexture.active;
                try
                {
                    Texture conditionSrc = rawDepthTex;
                    if (!photoInput)
                    {
                        RenderTexture prevDepth = emaPingPong ? emaDepthB : emaDepthA;
                        RenderTexture nextDepth = emaPingPong ? emaDepthA : emaDepthB;
                        bool resetEma = needsTemporalReset || !HasValidDepth || meta.scene_cut != 0;
                        postMat.SetTexture(PropPrevDepthTex, prevDepth);
                        postMat.SetTexture(PropRgbTex, slot.rgbSmall);
                        postMat.SetTexture(PropPrevRgbTex, prevSmallRgbRt);
                        postMat.SetFloat(PropResetTemporal, resetEma ? 1f : 0f);
                        postMat.SetFloat(PropFilterEnabled, DepthFilterEnabled ? 1f : 0f);
                        DepthBlit(rawDepthTex, nextDepth, postMat, PostPassTemporalEma, depthCommands);
                        Graphics.Blit(slot.rgbSmall, prevSmallRgbRt);
                        emaPingPong = !emaPingPong;
                        needsTemporalReset = false;
                        conditionSrc = nextDepth;
                    }

                    ConditionDepthForDisplay(
                        postMat, conditionSrc, dilatedDepthRt, blurTmpDepthRt, refinedDepthRt,
                        activeIsPortrait, Convergence, depthCommands,
                        SmoothingEnabled, EdgeBlendEnabled);
                }
                finally
                {
                    RenderTexture.active = prevActive;
                }

                currentOutputDepthRt = refinedDepthRt;
                if (photoInput)
                {
                    LastInferenceMs = meta.inference_ms;
                    HasValidDepth = true;
                    CompletedInferences++;
                    enabled = false;
                    return;
                }

                displayedSlot = matchedSlot;

                float now = Time.unscaledTime;
                if (HasValidDepth && now > lastDepthCompletedAt + 0.001f)
                {
                    float instantHz = 1f / (now - lastDepthCompletedAt);
                    ObservedDepthHz = ObservedDepthHz <= 0.01f ? instantHz : Mathf.Lerp(ObservedDepthHz, instantHz, 0.25f);
                }

                HasValidDepth = true;
                completedSessionId = slot.sessionId;
                completedGeneration = slot.generation;
                lastDepthCompletedAt = now;
                LastInferenceMs = meta.inference_ms;
                CompletedInferences++;

                var player = MyVulkanSurfacePlugin.Instance;
                if (player != null && player.OnDevice3DMeshActive)
                    ApplyMaterialState(Relighted.GetSpaitalVideoMaterial(), true);
            }
            catch (Exception e)
            {
                Debug.LogError($"[OnDeviceDepth] Depth upload/post-process failed, rolling back to 2D: {e}");
                LastError = e.Message;
                Deactivate();
            }
        }

        static void DepthBlit(Texture source, RenderTexture target, Material material, int pass, CommandBuffer commands)
        {
            if (commands == null)
            {
                Graphics.Blit(source, target, material, pass);
                return;
            }
            commands.Clear();
            commands.Blit(source, target, material, pass);
            Graphics.ExecuteCommandBuffer(commands);
        }

        public static void ConditionDepthForDisplay(
            Material postMaterial,
            Texture sourceDepth,
            RenderTexture dilatedRt,
            RenderTexture blurTmpRt,
            RenderTexture outputRt,
            bool isPortrait,
            float convergence, CommandBuffer commands = null,
            bool smoothingEnabled = true,
            bool edgeBlendEnabled = true)
        {
            var prevActive = RenderTexture.active;
            try
            {
                float fgDil = DefaultFgDilation;
                float sigmaX, sigmaY;
                if (outputRt && outputRt.width == StaticPhotoWidth && outputRt.height == StaticPhotoHeight)
                {
                    sigmaX = StaticSquareSigmaX;
                    sigmaY = StaticSquareSigmaY;
                }
                else
                {
#if ABPLAYER_PICO
                    int sharpness = PicoDepthSharpness;
                    if (sharpness == PicoSharpnessSharp)
                    {
                        fgDil = 0.12f;
                        sigmaX = isPortrait ? 0.75f : 0.85f;
                        sigmaY = isPortrait ? 1.35f : 1.15f;
                    }
                    else if (sharpness == PicoSharpnessBalanced)
                    {
                        fgDil = 0.28f;
                        sigmaX = isPortrait ? 1.35f : 1.60f;
                        sigmaY = isPortrait ? 3.20f : 2.40f;
                    }
                    else
                    {
                        sigmaX = isPortrait ? PortraitSigmaX : LandscapeSigmaX;
                        sigmaY = isPortrait ? PortraitSigmaY : LandscapeSigmaY;
                    }
#else
                    sigmaX = isPortrait ? PortraitSigmaX : LandscapeSigmaX;
                    sigmaY = isPortrait ? PortraitSigmaY : LandscapeSigmaY;
#endif
                }
                postMaterial.SetFloat(PropFgDilation, edgeBlendEnabled ? fgDil : 0f);
                DepthBlit(sourceDepth, dilatedRt, postMaterial, PostPassDilate, commands);
                postMaterial.SetFloat(PropSmoothEnabled, smoothingEnabled ? 1f : 0f);
                postMaterial.SetFloat(PropInvTwoSigma2, 0.5f / (sigmaX * sigmaX));
                DepthBlit(dilatedRt, blurTmpRt, postMaterial, PostPassBlurX, commands);
                postMaterial.SetFloat(PropInvTwoSigma2, 0.5f / (sigmaY * sigmaY));
                postMaterial.SetFloat(PropConvergence, convergence);
                postMaterial.SetFloat(PropBorderTaperX, edgeBlendEnabled ? 0.04f : 0f);
                postMaterial.SetFloat(PropBorderTaperY, 0.0f);
                DepthBlit(blurTmpRt, outputRt, postMaterial, PostPassBlurYAndTaper, commands);
            }
            finally
            {
                RenderTexture.active = prevActive;
            }
        }

        public static void ResetScreenMaterialTo2D(Material mat)
        {
            if (!mat) return;
            if (mat.HasProperty(PropOnDevice3D)) mat.SetFloat(PropOnDevice3D, 0f);
            if (mat.HasProperty(PropCornerRNorm)) mat.SetFloat(PropCornerRNorm, 0f);
            if (mat.HasProperty(PropFeatherWidth)) mat.SetFloat(PropFeatherWidth, 0f);
            if (mat.HasProperty(PropSrcBlend)) mat.SetFloat(PropSrcBlend, (float)BlendMode.SrcAlpha);
            if (mat.HasProperty(PropDstBlend)) mat.SetFloat(PropDstBlend, (float)BlendMode.OneMinusSrcAlpha);
            if (mat.HasProperty(PropSrcBlendAlpha)) mat.SetFloat(PropSrcBlendAlpha, (float)BlendMode.One);
            if (mat.HasProperty(PropDstBlendAlpha)) mat.SetFloat(PropDstBlendAlpha, (float)BlendMode.OneMinusSrcAlpha);
            if (mat.HasProperty(PropPremultiplyAlpha)) mat.SetFloat(PropPremultiplyAlpha, 0f);
        }

        /// <summary>
        /// Atomically binds the frame-matched RGB texture, matching depth texture, disparity parameters,
        /// and FlatVideo.frag-equivalent rounded corner feather + Porter-Duff DstOver blending onto Screen.
        /// </summary>
        public void ApplyMaterialState(Material screenMat, bool meshActive)
        {
            if (!screenMat) return;
            RenderTexture syncedRgb = ActiveSyncedRgbTexture;
            bool enable3D = meshActive && IsActive && HasValidDepth && currentOutputDepthRt != null && syncedRgb != null;
            if (!enable3D)
            {
                ResetScreenMaterialTo2D(screenMat);
                return;
            }

            // Lockstep bind: displayed RGB and Depth ALWAYS originate from the exact same frameSeq.
            screenMat.mainTexture = syncedRgb;
            if (screenMat.HasProperty(PropOnDevice3D)) screenMat.SetFloat(PropOnDevice3D, 1f);
            if (screenMat.HasProperty(PropDepthTex)) screenMat.SetTexture(PropDepthTex, currentOutputDepthRt);
            if (screenMat.HasProperty(PropDepthStrength)) screenMat.SetFloat(PropDepthStrength, StereoStrength);
            if (screenMat.HasProperty(PropDepthConvergence)) screenMat.SetFloat(PropDepthConvergence, Convergence);
            if (screenMat.HasProperty(PropDepthContrast)) screenMat.SetFloat(PropDepthContrast, DepthContrast);
            if (screenMat.HasProperty(PropDepthMix)) screenMat.SetFloat(PropDepthMix, currentDepthMix);
            if (screenMat.HasProperty(PropSourceIsGamma))
                screenMat.SetFloat(PropSourceIsGamma, Application.platform == RuntimePlatform.Android ? 1f : 0f);

            Transform screenTr = Relighted.GetScreenTransform();
            if (screenTr && Application.platform == RuntimePlatform.Android
#if ABPLAYER_PICO
                && !(MyVulkanSurfacePlugin.Instance && MyVulkanSurfacePlugin.Instance.UsingMeshVideoOutput)
#endif
            )
            {
                Vector3 scale = screenTr.localScale;
                float h = Mathf.Max(0.001f, scale.y);
                float aspect = scale.x / h;
                float cornerR = MyVulkanSurfacePlugin.Instance ? MyVulkanSurfacePlugin.Instance.FlatJavaCornerR : 0.08f;
                if (screenMat.HasProperty(PropScreenAspect)) screenMat.SetFloat(PropScreenAspect, aspect);
                if (screenMat.HasProperty(PropCornerRNorm)) screenMat.SetFloat(PropCornerRNorm, cornerR / h);
                if (screenMat.HasProperty(PropFeatherWidth)) screenMat.SetFloat(PropFeatherWidth, 0.084f / h);
                if (screenMat.HasProperty(PropSrcBlend)) screenMat.SetFloat(PropSrcBlend, (float)BlendMode.OneMinusDstAlpha);
                if (screenMat.HasProperty(PropDstBlend)) screenMat.SetFloat(PropDstBlend, (float)BlendMode.One);
                if (screenMat.HasProperty(PropSrcBlendAlpha)) screenMat.SetFloat(PropSrcBlendAlpha, (float)BlendMode.OneMinusDstAlpha);
                if (screenMat.HasProperty(PropDstBlendAlpha)) screenMat.SetFloat(PropDstBlendAlpha, (float)BlendMode.One);
                if (screenMat.HasProperty(PropPremultiplyAlpha)) screenMat.SetFloat(PropPremultiplyAlpha, 1f);
                Material glowMat = Relighted.GetSptialVideoGlowingMaterial();
                if (glowMat)
                {
                    if (screenMat.HasProperty(PropImmersive) && glowMat.HasProperty("_Immersive"))
                        screenMat.SetFloat(PropImmersive, glowMat.GetFloat("_Immersive"));
                    if (screenMat.HasProperty(PropSliderValue) && glowMat.HasProperty("_SliderValue"))
                        screenMat.SetFloat(PropSliderValue, glowMat.GetFloat("_SliderValue"));
                    if (screenMat.HasProperty(PropRelightBlend) && glowMat.HasProperty("_RelightBlend"))
                        screenMat.SetFloat(PropRelightBlend, glowMat.GetFloat("_RelightBlend"));
                }
                if (screenMat.HasProperty(PropOutwardFeatherMode))
                    screenMat.SetFloat(PropOutwardFeatherMode, Relighted.GetOutwardFeatherMode() ? 1f : 0f);
            }
            else
            {
                if (screenMat.HasProperty(PropCornerRNorm)) screenMat.SetFloat(PropCornerRNorm, 0f);
                if (screenMat.HasProperty(PropFeatherWidth)) screenMat.SetFloat(PropFeatherWidth, 0f);
                if (screenMat.HasProperty(PropSrcBlend)) screenMat.SetFloat(PropSrcBlend, (float)BlendMode.SrcAlpha);
                if (screenMat.HasProperty(PropDstBlend)) screenMat.SetFloat(PropDstBlend, (float)BlendMode.OneMinusSrcAlpha);
                if (screenMat.HasProperty(PropSrcBlendAlpha)) screenMat.SetFloat(PropSrcBlendAlpha, (float)BlendMode.One);
                if (screenMat.HasProperty(PropDstBlendAlpha)) screenMat.SetFloat(PropDstBlendAlpha, (float)BlendMode.OneMinusSrcAlpha);
                if (screenMat.HasProperty(PropPremultiplyAlpha)) screenMat.SetFloat(PropPremultiplyAlpha, 0f);
            }
        }

        /// <summary>
        /// Isolated synchronous diagnostic check usable on Quest 3 Release builds and Editor PlayMode.
        /// Creates a temporary LiteRT instance so it never interferes with an active playback session.
        /// </summary>
        [UnityEngine.Scripting.Preserve]
        public bool RunSelfTest(out string summary)
        {
            summary = "";
            try
            {
                var sb = new StringBuilder(256);
                string cacheDir = EnsureCacheDir();
                int ok;
                if (Application.platform == RuntimePlatform.Android)
                {
                    string libDir = GetAndroidNativeLibDir();
                    if (TryOpenAndroidAssetFd("Depth/" + LandscapeModelFile, out AndroidJavaObject afd, out int fd, out long off, out long len))
                    {
                        try
                        {
                            ok = Native.abp_depth_run_selftest("", fd, off, len, libDir, cacheDir, "zipdepth_192x320_wi8_v2", 0, sb, sb.Capacity);
                        }
                        finally { CloseAndroidAfd(afd); }
                    }
                    else
                    {
                        string extracted = EnsureAndroidExtractedModel(LandscapeModelFile);
                        ok = Native.abp_depth_run_selftest(extracted, -1, 0, 0, libDir, cacheDir, "zipdepth_192x320_wi8_v2", 0, sb, sb.Capacity);
                    }
                }
                else
                {
                    string modelPath = Path.Combine(Application.streamingAssetsPath, "Depth", LandscapeModelFile);
                    if (!File.Exists(modelPath))
                    {
                        summary = "missing_model:" + modelPath;
                        return false;
                    }
                    ok = Native.abp_depth_run_selftest(modelPath, -1, 0, 0, "", "", "", 0, sb, sb.Capacity);
                }

                summary = sb.ToString();
                return ok == 1;
            }
            catch (Exception e)
            {
                summary = "exception:" + e.Message;
                return false;
            }
        }

        bool DetectInitialPortrait()
        {
            var player = MyVulkanSurfacePlugin.Instance;
            if (player != null)
            {
                Texture vt = player.VideoTexture;
                if (vt != null && vt.width >= 64 && vt.height >= 64 && Application.platform != RuntimePlatform.Android)
                    return vt.height > vt.width;
                float aspect = player.AspectRatio.Value;
                if (float.IsFinite(aspect) && aspect > 0.1f && aspect < 10f)
                    return aspect < 1.0f;
            }
            return false;
        }

        bool RecreateEngineForOrientation(bool wantPortrait, out string error)
        {
            error = "";
            // Detach screen material from ring RTs BEFORE releasing them so Screen Mesh never samples destroyed RTs.
            DetachMeshFromRingTextures();
            if (engineHandle != IntPtr.Zero)
            {
                Native.abp_depth_destroy(engineHandle);
                engineHandle = IntPtr.Zero;
            }
            CancelPendingReadback();
            displayedSlot = -1;
            inFlightSlot = -1;
            latestWriteSlot = -1;
            HasValidDepth = false;
            currentOutputDepthRt = null;
            needsTemporalReset = true;
            lastSubmittedFrameSeq = -1L;
            lastSubmittedPtsMs = -1L;
            nativeGeneration++;

            ReleaseDepthResources();
            if (!StartNativeEngine(wantPortrait, out error))
                return false;
            EnsureDepthResources();
            StateChanged?.Invoke();
            return true;
        }

        bool StartNativeEngine(bool portrait, out string error)
        {
            error = "";
            activeIsPortrait = portrait;
            activeUsesStaticModel = requestedStaticModel;
            string modelFile;
            string cacheKey;
            if (activeUsesStaticModel)
            {
                modelWidth = StaticPhotoWidth;
                modelHeight = StaticPhotoHeight;
                modelFile = StaticPhotoModelFile;
                cacheKey = "dav2_s_392x392_wi8_v1";
                ActiveModelProfile = $"Static DA-V2 {StaticPhotoWidth}x{StaticPhotoHeight}";
            }
            else
            {
                modelWidth = portrait ? PortraitWidth : LandscapeWidth;
                modelHeight = portrait ? PortraitHeight : LandscapeHeight;
                modelFile = portrait ? PortraitModelFile : LandscapeModelFile;
                cacheKey = portrait ? "zipdepth_320x192_wi8_v2" : "zipdepth_192x320_wi8_v2";
                ActiveModelProfile = portrait ? $"Portrait {PortraitWidth}x{PortraitHeight}" : $"Landscape {LandscapeWidth}x{LandscapeHeight}";
            }

            string cacheDir = EnsureCacheDir();
            if (Application.platform == RuntimePlatform.Android)
            {
                string libDir = GetAndroidNativeLibDir();
                if (TryOpenAndroidAssetFd("Depth/" + modelFile, out AndroidJavaObject afd, out int fd, out long off, out long len))
                {
                    try
                    {
                        engineHandle = Native.abp_depth_create_from_fd_async(
                            fd, off, len, libDir, cacheDir, cacheKey,
                            useGpu: AndroidGpu, gpuPriorityLow: 0, kernelBatchSize: AndroidWorkers);
                    }
                    finally { CloseAndroidAfd(afd); }
                }
                else
                {
                    string extracted = EnsureAndroidExtractedModel(modelFile);
                    engineHandle = Native.abp_depth_create_async(
                        extracted, libDir, cacheDir, cacheKey,
                        useGpu: AndroidGpu, gpuPriorityLow: 0, kernelBatchSize: AndroidWorkers);
                }
            }
            else
            {
                string modelPath = Path.Combine(Application.streamingAssetsPath, "Depth", modelFile);
                if (!File.Exists(modelPath))
                {
                    error = "Missing StreamingAssets depth model: " + modelPath;
                    return false;
                }
                engineHandle = Native.abp_depth_create_async(
                    modelPath, "", "", "",
                    useGpu: 0, gpuPriorityLow: 0, kernelBatchSize: 3);
            }

            if (engineHandle == IntPtr.Zero)
            {
                error = "abp_depth_create_async returned null for " + modelFile;
                return false;
            }
            try { Native.abp_depth_set_adaptive_contrast(engineHandle, AdaptiveContrast); }
            catch (EntryPointNotFoundException) { }
            engineState = Native.StateInitializing;
            ActiveBackendName = "Initializing";
            return true;
        }

        static string GetAndroidPrivateCacheRoot()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                using var activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity");
                using var codeCache = activity.Call<AndroidJavaObject>("getCodeCacheDir");
                string path = codeCache?.Call<string>("getAbsolutePath");
                if (!string.IsNullOrEmpty(path)) return path;
                using var cache = activity.Call<AndroidJavaObject>("getCacheDir");
                path = cache?.Call<string>("getAbsolutePath");
                if (!string.IsNullOrEmpty(path)) return path;
            }
            catch (Exception e)
            {
                Debug.LogWarning("[OnDeviceDepth] Failed to query Android private cache dir: " + e.Message);
            }
#endif
            return Application.temporaryCachePath;
        }

        static string EnsureCacheDir()
        {
            string root = Application.platform == RuntimePlatform.Android
                ? GetAndroidPrivateCacheRoot()
                : Application.persistentDataPath;
            string dir = Path.Combine(root, "depth_cache");
            try { Directory.CreateDirectory(dir); } catch { }
            return dir;
        }

        static string GetAndroidNativeLibDir()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                using var activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity");
                using var appInfo = activity.Call<AndroidJavaObject>("getApplicationInfo");
                return appInfo.Get<string>("nativeLibraryDir") ?? "";
            }
            catch (Exception e)
            {
                Debug.LogWarning("[OnDeviceDepth] Failed to query nativeLibraryDir: " + e.Message);
            }
#endif
            return "";
        }

        static bool TryOpenAndroidAssetFd(string assetRelPath, out AndroidJavaObject afd, out int fd, out long offset, out long length)
        {
            afd = null;
            fd = -1;
            offset = 0;
            length = 0;
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                using var activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity");
                using var assets = activity.Call<AndroidJavaObject>("getAssets");
                afd = assets.Call<AndroidJavaObject>("openFd", assetRelPath);
                if (afd == null) return false;
                using var pfd = afd.Call<AndroidJavaObject>("getParcelFileDescriptor");
                fd = pfd.Call<int>("getFd");
                offset = afd.Call<long>("getStartOffset");
                length = afd.Call<long>("getLength");
                if (fd >= 0 && length > 0) return true;
                CloseAndroidAfd(afd);
                afd = null;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[OnDeviceDepth] openFd failed for {assetRelPath} (will fall back to extraction): {e.Message}");
                CloseAndroidAfd(afd);
                afd = null;
            }
#else
            _ = assetRelPath;
#endif
            return false;
        }

        static void CloseAndroidAfd(AndroidJavaObject afd)
        {
            if (afd == null) return;
            try { afd.Call("close"); } catch { }
            afd.Dispose();
        }

        static string EnsureAndroidExtractedModel(string modelFile)
        {
            string dir = Path.Combine(GetAndroidPrivateCacheRoot(), "depth_models");
            Directory.CreateDirectory(dir);
            string versionTag = string.IsNullOrEmpty(Application.version) ? "dev" : Application.version.Replace('/', '_').Replace('\\', '_');
            string dst = Path.Combine(dir, $"v2_{versionTag}_{modelFile}");
            if (File.Exists(dst) && new FileInfo(dst).Length > 4_000_000L)
                return dst;
#if UNITY_ANDROID && !UNITY_EDITOR
            using var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
            using var activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity");
            using var assets = activity.Call<AndroidJavaObject>("getAssets");
            using var stream = assets.Call<AndroidJavaObject>("open", "Depth/" + modelFile);
            string tmp = dst + ".tmp";
            const int ChunkBytes = 65536;
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write))
            {
                byte[] bbuf = new byte[ChunkBytes];
                IntPtr jArr = AndroidJNI.NewSByteArray(ChunkBytes);
                try
                {
                    IntPtr readMid = AndroidJNIHelper.GetMethodID(stream.GetRawClass(), "read", "([B)I");
                    jvalue[] args = { new jvalue { l = jArr } };
                    while (true)
                    {
                        int n = AndroidJNI.CallIntMethod(stream.GetRawObject(), readMid, args);
                        IntPtr exc = AndroidJNI.ExceptionOccurred();
                        if (exc != IntPtr.Zero)
                        {
                            AndroidJNI.ExceptionClear();
                            AndroidJNI.DeleteLocalRef(exc);
                            throw new IOException("Android AssetManager InputStream.read threw exception while extracting " + modelFile);
                        }
                        if (n <= 0) break;
                        sbyte[] chunk = AndroidJNI.FromSByteArray(jArr);
                        Buffer.BlockCopy(chunk, 0, bbuf, 0, n);
                        fs.Write(bbuf, 0, n);
                    }
                }
                finally
                {
                    AndroidJNI.DeleteLocalRef(jArr);
                }
            }
            try { stream.Call("close"); } catch { }
            if (File.Exists(dst)) File.Delete(dst);
            File.Move(tmp, dst);
#endif
            return dst;
        }

        static void GetClampedRingDimensions(int srcW, int srcH, out int outW, out int outH)
        {
            int w = Mathf.Max(64, srcW);
            int h = Mathf.Max(64, srcH);
            int maxLong = Mathf.Max(MaxRingRgbWidth, MaxRingRgbHeight);
            int maxShort = Mathf.Min(MaxRingRgbWidth, MaxRingRgbHeight);
            if (w >= h)
            {
                float s = Mathf.Min(1f, Mathf.Min((float)maxLong / w, (float)maxShort / h));
                outW = Mathf.Max(64, Mathf.RoundToInt(w * s) & ~1);
                outH = Mathf.Max(64, Mathf.RoundToInt(h * s) & ~1);
            }
            else
            {
                float s = Mathf.Min(1f, Mathf.Min((float)maxShort / w, (float)maxLong / h));
                outW = Mathf.Max(64, Mathf.RoundToInt(w * s) & ~1);
                outH = Mathf.Max(64, Mathf.RoundToInt(h * s) & ~1);
            }
        }

        void EnsureShadersAndMaterials()
        {
            if (!preprocessMat)
            {
                var sh = Resources.Load<Shader>("Shaders/ABPlayerOnDeviceDepthPreprocess");
                if (!sh) throw new InvalidOperationException("Missing Resources/Shaders/ABPlayerOnDeviceDepthPreprocess");
                preprocessMat = new Material(sh) { hideFlags = HideFlags.HideAndDontSave };
            }
            if (!postMat)
            {
                var sh = Resources.Load<Shader>("Shaders/ABPlayerOnDeviceDepthPost");
                if (!sh) throw new InvalidOperationException("Missing Resources/Shaders/ABPlayerOnDeviceDepthPost");
                postMat = new Material(sh) { hideFlags = HideFlags.HideAndDontSave };
            }
        }

        void EnsureDepthResources()
        {
            int pixels = modelWidth * modelHeight;
            RenderTextureFormat depthFmt = ChooseDepthRenderTextureFormat();
            rawDepthUsesR16 = SystemInfo.SupportsTextureFormat(TextureFormat.R16);
            TextureFormat upload = rawDepthUsesR16 ? TextureFormat.R16 : TextureFormat.RGBA32;
#if ABPLAYER_PICO && UNITY_ANDROID && !UNITY_EDITOR
            if (AndroidGpu == 0 && SystemInfo.SupportsTextureFormat(TextureFormat.RGBAHalf) &&
                SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.ARGBHalf))
            {
                depthCommands = new CommandBuffer { name = "PICO depth post" };
                upload = TextureFormat.RGBAHalf;
                depthFmt = RenderTextureFormat.ARGBHalf;
                emulatorRgbaHalf = new ushort[pixels * 4];
                rawDepthBuffer = new ushort[pixels + 2 * DepthGuard];
                for (int i = 0; i < DepthGuard; i++)
                    rawDepthBuffer[i] = rawDepthBuffer[DepthGuard + pixels + i] = DepthCanary;
                emulatorDepthPin = GCHandle.Alloc(rawDepthBuffer, GCHandleType.Pinned);
                Debug.Log("[OnDeviceDepth] PICO emulator FP16 guarded upload, RGBAHalf command buffer");
            }
            else
#endif
            {
                rawDepthBuffer = new ushort[pixels];
                rawDepthRgba32Buffer = rawDepthUsesR16 ? null : new byte[pixels * 4];
            }
            rawDepthTex = new Texture2D(
                modelWidth, modelHeight, upload,
                mipChain: false, linear: true)
            {
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.HideAndDontSave
            };

            dilatedDepthRt = CreateRt(modelWidth, modelHeight, depthFmt, RenderTextureReadWrite.Linear);
            blurTmpDepthRt = CreateRt(modelWidth, modelHeight, depthFmt, RenderTextureReadWrite.Linear);
            refinedDepthRt = CreateRt(modelWidth, modelHeight, depthFmt, RenderTextureReadWrite.Linear);
            if (photoInput) return;
            prevSmallRgbRt = CreateRt(modelWidth, modelHeight, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            emaDepthA = CreateRt(modelWidth, modelHeight, depthFmt, RenderTextureReadWrite.Linear);
            emaDepthB = CreateRt(modelWidth, modelHeight, depthFmt, RenderTextureReadWrite.Linear);
        }

        void EnsureSlotTextures(FrameSlot slot, int fullW, int fullH, int smallW, int smallH)
        {
            // Preserve exact color-space convention: Android AHB is raw gamma bytes in a Linear RT;
            // Desktop VideoPlayer is hardware sRGB.
            var fullRw = Application.platform == RuntimePlatform.Android
                ? RenderTextureReadWrite.Linear
                : RenderTextureReadWrite.sRGB;

            if (!slot.rgbFull || slot.rgbFull.width != fullW || slot.rgbFull.height != fullH)
            {
                ReleaseRt(ref slot.rgbFull);
                slot.rgbFull = CreateRt(fullW, fullH, RenderTextureFormat.ARGB32, fullRw);
            }
            if (!slot.rgbSmall || slot.rgbSmall.width != smallW || slot.rgbSmall.height != smallH)
            {
                ReleaseRt(ref slot.rgbSmall);
                slot.rgbSmall = CreateRt(smallW, smallH, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            }
        }

        static RenderTextureFormat ChooseDepthRenderTextureFormat()
        {
            const GraphicsFormatUsage required = GraphicsFormatUsage.Render | GraphicsFormatUsage.Linear;
            if (SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.RHalf) &&
                SystemInfo.IsFormatSupported(GraphicsFormat.R16_SFloat, required))
                return RenderTextureFormat.RHalf;
            if (SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.ARGBHalf) &&
                SystemInfo.IsFormatSupported(GraphicsFormat.R16G16B16A16_SFloat, required))
                return RenderTextureFormat.ARGBHalf;
            return RenderTextureFormat.ARGB32;
        }

        static RenderTexture CreateRt(int w, int h, RenderTextureFormat fmt, RenderTextureReadWrite rw)
        {
            var rt = new RenderTexture(w, h, 0, fmt, rw)
            {
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
                useMipMap = false,
                autoGenerateMips = false,
                enableRandomWrite = false,
                hideFlags = HideFlags.HideAndDontSave
            };
            if (!rt.Create())
            {
                Destroy(rt);
                throw new InvalidOperationException($"Failed to create {w}x{h} {fmt} RenderTexture");
            }
            return rt;
        }

        void ReleaseDepthResources()
        {
            depthCommands?.Release();
            depthCommands = null;
#if ABPLAYER_PICO && UNITY_ANDROID && !UNITY_EDITOR
            if (emulatorDepthPin.IsAllocated) emulatorDepthPin.Free();
            emulatorRgbaHalf = null;
#endif
            for (int i = 0; i < RingSlotCount; i++)
            {
                if (slots[i] == null) continue;
                ReleaseRt(ref slots[i].rgbFull);
                ReleaseRt(ref slots[i].rgbSmall);
                slots[i].hasData = false;
                slots[i].frameSeq = -1L;
            }
            ReleaseRt(ref prevSmallRgbRt);
            ReleaseRt(ref dilatedDepthRt);
            ReleaseRt(ref blurTmpDepthRt);
            ReleaseRt(ref refinedDepthRt);
            ReleaseRt(ref emaDepthA);
            ReleaseRt(ref emaDepthB);
            if (rawDepthTex)
            {
                Destroy(rawDepthTex);
                rawDepthTex = null;
            }
            rawDepthBuffer = null;
            rawDepthRgba32Buffer = null;
            readbackStagingBytes = null;
        }

        static void ReleaseRt(ref RenderTexture rt)
        {
            if (!rt) return;
            if (RenderTexture.active == rt) RenderTexture.active = null;
            rt.Release();
            Destroy(rt);
            rt = null;
        }

        void OnDestroy()
        {
            Deactivate();
            if (preprocessMat) { Destroy(preprocessMat); preprocessMat = null; }
            if (postMat) { Destroy(postMat); postMat = null; }
        }
    }
}
