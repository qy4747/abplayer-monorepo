using System;

namespace ABPlayer
{
    public enum VideoSuperResMode
    {
        Off = 0,
        Auto = 1,
        Anime = 2
    }

    public enum VideoFrameInterpMode
    {
        Off = 0,
        OnDevice = 1,
        PcAi = 2
    }

    public enum HeadsetPlatformId
    {
        Unknown = 0,
        Quest2 = 1,
        Quest3 = 2,
        Quest3S = 3,
        PicoSpacePro = 4,
        GenericHigh = 5,
        Pico4 = 6,
        Pico4Ultra = 7
    }

    public enum VideoEnhanceRoute
    {
        Off = 0,
        OnDeviceSgsr = 1,
        OnDeviceAnimeCnn = 2,
        PcRealtime = 3
    }

    public enum VideoVfiRoute
    {
        Off = 0,
        OnDevice72 = 1,
        OnDeviceFull = 2,
        PcRealtime = 3
    }

    public enum OnDeviceVfiMode
    {
        Off = 0,
        Vsync72 = 1,
        FullRefresh = 2
    }

    public enum OnDeviceSrShaderMode
    {
        Off = 0,
        SgsrV1 = 1,
        AnimeLumaCnn = 2
    }

    public enum Anime4kTier
    {
        Off = 0,
        Small = 1,
        Medium = 2
    }

    /// <summary>
    /// Decoupling Hook #1: Platform-specific limits, shader grids, fallback thresholds,
    /// and PC enhancement target hints live in a pure data profile rather than being
    /// hardcoded to Meta Quest constants. PICO Space Pro (higher compute, 4K layer,
    /// uSharedMono) can swap or extend its profile without touching core logic or shaders.
    /// </summary>
    public sealed class VideoEnhancePlatformProfile
    {
        public HeadsetPlatformId PlatformId { get; set; }
        public bool IsPico => PlatformId is HeadsetPlatformId.PicoSpacePro or HeadsetPlatformId.Pico4 or HeadsetPlatformId.Pico4Ultra;
        public string DisplayName { get; set; } = "Unknown";

        // On-device Super-Resolution thresholds
        public bool AllowSgsr { get; set; }
        public int SrMaxSourceHeight { get; set; }
        public float SrMinScaleFactor { get; set; }
        public float SgsrEdgeSharpness { get; set; }
        public bool AllowAnimeLumaCnn { get; set; }
        public int AnimeCnnMaxSourceHeight { get; set; }
        public Anime4kTier PreferredAnime4kTier { get; set; }

        // On-device clean-room MEMC frame interpolation thresholds
        public bool AllowOnDeviceVfi { get; set; }
        public bool AllowOnDeviceVfiFullHz { get; set; }
        public int OnDeviceVfiMaxSourceHeight { get; set; }
        public int OnDeviceVfi3DMaxSourceHeight { get; set; }
        public bool AllowOnDeviceVfiWithOnDevice3D { get; set; }

        // Layer / display descriptors (never hardcoded inside GLSL shaders)
        public int NominalOverlayEyeWidth { get; set; }
        public int NominalOverlayEyeHeight { get; set; }
        public bool SupportsSharedMono { get; set; }
        public float DefaultDisplayRefreshHz { get; set; }
        public bool AllowCinemaRefreshMatch { get; set; }
        public float PreferredCinema24HzDisplayRate { get; set; }

        // Decoupling Hook #3: Headset-driven PC enhancement targets
        public int PreferredPcTargetHeight { get; set; }
        public float PreferredPcTargetFps { get; set; }

        public static VideoEnhancePlatformProfile ForPlatform(HeadsetPlatformId platform)
        {
            // Match the XR2 generation, but keep PICO's compositor and thermal rules.
            if (platform is HeadsetPlatformId.Pico4 or HeadsetPlatformId.Pico4Ultra)
            {
                bool ultra = platform == HeadsetPlatformId.Pico4Ultra;
                var profile = ForPlatform(ultra ? HeadsetPlatformId.Quest3 : HeadsetPlatformId.Quest2);
                profile.PlatformId = platform;
                profile.DisplayName = ultra ? "PICO 4 Ultra" : "PICO 4";
                profile.SupportsSharedMono = true;
                profile.AllowOnDeviceVfi = ultra;
                profile.AllowCinemaRefreshMatch = false;
                profile.NominalOverlayEyeWidth = ultra ? 3840 : 2560;
                return profile;
            }
            return platform switch
            {
                HeadsetPlatformId.Quest3 or HeadsetPlatformId.Quest3S => new VideoEnhancePlatformProfile
                {
                    PlatformId = platform,
                    DisplayName = platform == HeadsetPlatformId.Quest3S ? "Quest 3S" : "Quest 3",
                    AllowSgsr = true,
                    SrMaxSourceHeight = 1080,
                    SrMinScaleFactor = 1.15f,
                    SgsrEdgeSharpness = 2.2f,
                    AllowAnimeLumaCnn = true,
                    AnimeCnnMaxSourceHeight = 1080,
                    PreferredAnime4kTier = Anime4kTier.Small,
                    AllowOnDeviceVfi = true,
                    AllowOnDeviceVfiFullHz = true,
                    OnDeviceVfiMaxSourceHeight = 2160,
                    OnDeviceVfi3DMaxSourceHeight = 1440,
                    AllowOnDeviceVfiWithOnDevice3D = false,
                    NominalOverlayEyeWidth = 2560,
                    NominalOverlayEyeHeight = 2160,
                    SupportsSharedMono = false,
                    DefaultDisplayRefreshHz = 90f,
                    AllowCinemaRefreshMatch = true,
                    PreferredCinema24HzDisplayRate = 96f,
                    PreferredPcTargetHeight = 1440,
                    PreferredPcTargetFps = 90f
                },
                HeadsetPlatformId.PicoSpacePro => new VideoEnhancePlatformProfile
                {
                    PlatformId = HeadsetPlatformId.PicoSpacePro,
                    DisplayName = "PICO Space Pro",
                    AllowSgsr = true,
                    SrMaxSourceHeight = 1080,
                    SrMinScaleFactor = 1.15f,
                    SgsrEdgeSharpness = 2.2f,
                    AllowAnimeLumaCnn = true,
                    AnimeCnnMaxSourceHeight = 1080,
                    PreferredAnime4kTier = Anime4kTier.Medium,
                    AllowOnDeviceVfi = true,
                    AllowOnDeviceVfiFullHz = true,
                    OnDeviceVfiMaxSourceHeight = 2160,
                    OnDeviceVfi3DMaxSourceHeight = 1440,
                    AllowOnDeviceVfiWithOnDevice3D = true,
                    NominalOverlayEyeWidth = 3840,
                    NominalOverlayEyeHeight = 2160,
                    SupportsSharedMono = true,
                    DefaultDisplayRefreshHz = 90f,
                    // B3110 Micro-OLED 90<->72Hz VRR ramps over 2.2s (18 MCU steps) and triggers
                    // PxrCompositor TEARSCREEN_COST_ABNORMAL vertical bars under video load; stay locked at 90Hz.
                    AllowCinemaRefreshMatch = false,
                    PreferredCinema24HzDisplayRate = 90f,
                    PreferredPcTargetHeight = 2160,
                    PreferredPcTargetFps = 90f
                },
                HeadsetPlatformId.Quest2 => new VideoEnhancePlatformProfile
                {
                    PlatformId = HeadsetPlatformId.Quest2,
                    DisplayName = "Quest 2",
                    AllowSgsr = true,
                    SrMaxSourceHeight = 900,
                    SrMinScaleFactor = 1.30f,
                    SgsrEdgeSharpness = 1.8f,
                    AllowAnimeLumaCnn = false,
                    AnimeCnnMaxSourceHeight = 0,
                    PreferredAnime4kTier = Anime4kTier.Off,
                    AllowOnDeviceVfi = true,
                    AllowOnDeviceVfiFullHz = false,
                    OnDeviceVfiMaxSourceHeight = 1080,
                    OnDeviceVfi3DMaxSourceHeight = 720,
                    AllowOnDeviceVfiWithOnDevice3D = false,
                    NominalOverlayEyeWidth = 1920,
                    NominalOverlayEyeHeight = 2160,
                    SupportsSharedMono = false,
                    DefaultDisplayRefreshHz = 90f,
                    AllowCinemaRefreshMatch = false,
                    PreferredCinema24HzDisplayRate = 72f,
                    PreferredPcTargetHeight = 1080,
                    PreferredPcTargetFps = 60f
                },
                HeadsetPlatformId.GenericHigh => new VideoEnhancePlatformProfile
                {
                    PlatformId = HeadsetPlatformId.GenericHigh,
                    DisplayName = "High-Tier XR",
                    AllowSgsr = true,
                    SrMaxSourceHeight = 1080,
                    SrMinScaleFactor = 1.20f,
                    SgsrEdgeSharpness = 2.0f,
                    AllowAnimeLumaCnn = true,
                    AnimeCnnMaxSourceHeight = 1080,
                    PreferredAnime4kTier = Anime4kTier.Small,
                    AllowOnDeviceVfi = true,
                    AllowOnDeviceVfiFullHz = true,
                    OnDeviceVfiMaxSourceHeight = 2160,
                    OnDeviceVfi3DMaxSourceHeight = 1440,
                    AllowOnDeviceVfiWithOnDevice3D = false,
                    NominalOverlayEyeWidth = 2560,
                    NominalOverlayEyeHeight = 2160,
                    SupportsSharedMono = false,
                    DefaultDisplayRefreshHz = 90f,
                    AllowCinemaRefreshMatch = true,
                    PreferredCinema24HzDisplayRate = 96f,
                    PreferredPcTargetHeight = 1440,
                    PreferredPcTargetFps = 90f
                },
                _ => new VideoEnhancePlatformProfile
                {
                    PlatformId = HeadsetPlatformId.Unknown,
                    DisplayName = "Standard XR",
                    AllowSgsr = true,
                    SrMaxSourceHeight = 900,
                    SrMinScaleFactor = 1.30f,
                    SgsrEdgeSharpness = 1.8f,
                    AllowAnimeLumaCnn = false,
                    AnimeCnnMaxSourceHeight = 0,
                    PreferredAnime4kTier = Anime4kTier.Off,
                    AllowOnDeviceVfi = true,
                    AllowOnDeviceVfiFullHz = false,
                    OnDeviceVfiMaxSourceHeight = 1080,
                    OnDeviceVfi3DMaxSourceHeight = 720,
                    AllowOnDeviceVfiWithOnDevice3D = false,
                    NominalOverlayEyeWidth = 1920,
                    NominalOverlayEyeHeight = 2160,
                    SupportsSharedMono = false,
                    DefaultDisplayRefreshHz = 90f,
                    AllowCinemaRefreshMatch = false,
                    PreferredCinema24HzDisplayRate = 72f,
                    PreferredPcTargetHeight = 1080,
                    PreferredPcTargetFps = 60f
                }
            };
        }

        internal static HeadsetPlatformId DetectPico(string model, string device = "")
        {
            string id = (model ?? "").Replace(" ", "").Replace("_", "").Replace("-", "").ToLowerInvariant();
            if (id.StartsWith("picopico", StringComparison.Ordinal)) id = id.Substring(4);
            if (id is "b3110" or "picob3110" or "picospacepro" or "picoswan" or "swan")
                return HeadsetPlatformId.PicoSpacePro;
            if (id is "pico4ultra" or "pico4u" or "a9210" or "picoa9210" or "sparrow" or "picosparrow")
                return HeadsetPlatformId.Pico4Ultra;
            if (id is "pico4" or "a8110" or "picoa8110" or "phoenix" or "picophoenix")
                return HeadsetPlatformId.Pico4;
            // Use codenames only if the model is missing. A Pro or Enterprise variant
            // can share a product name but have different tracking hardware.
            return (id == "" || id == "unknown") && !string.IsNullOrEmpty(device)
                ? DetectPico(device) : HeadsetPlatformId.Unknown;
        }

        public static HeadsetPlatformId DetectPlatform(string deviceModel, string processorType, string gpuName = "")
        {
            string model = (deviceModel ?? "").Trim().ToLowerInvariant();
            string cpu = (processorType ?? "").Trim().ToLowerInvariant();
            string gpu = (gpuName ?? "").Trim().ToLowerInvariant();

            var pico = DetectPico(model);
            if (pico != HeadsetPlatformId.Unknown || model.Contains("pico")) return pico;
            if (model.Contains("quest 3s") || model.Contains("panther"))
                return HeadsetPlatformId.Quest3S;
            if (model.Contains("quest 3") || model.Contains("eureka"))
                return HeadsetPlatformId.Quest3;
            if (model.Contains("quest 2") || model.Contains("hollywood") || model.Contains("quest pro") || model.Contains("seacliff"))
                return HeadsetPlatformId.Quest2;

            if (gpu.Contains("adreno 740") || gpu.Contains("adreno (tm) 740") || gpu.Contains("adreno 750") ||
                gpu.Contains("adreno 830") || gpu.Contains("adreno 840") || gpu.Contains("adreno (tm) 840") ||
                cpu.Contains("xr2 gen 2") || cpu.Contains("xr2+ gen 2") ||
                cpu.Contains("sm8550") || cpu.Contains("sm8650") || cpu.Contains("kalama") || cpu.Contains("pineapple"))
            {
                return HeadsetPlatformId.Quest3;
            }
            if (gpu.Contains("adreno 650") || cpu.Contains("xr2") || cpu.Contains("kona"))
                return HeadsetPlatformId.Quest2;

            return HeadsetPlatformId.Unknown;
        }
    }

    public sealed class PcEnhanceCapabilities
    {
        public bool Available;
        public string GpuTier = "";
        public int MaxTargetHeight;
        public float MaxTargetFps;
        public bool SupportsSr;
        public bool SupportsVfi;
        public string SrBackend = "";
        public string VfiBackend = "";
        public string Reason = "";

        public static PcEnhanceCapabilities Unavailable(string reason = "PC 增强服务未连接") => new()
        {
            Available = false,
            Reason = reason ?? ""
        };
    }

    public sealed class VideoEnhanceEvalInput
    {
        public VideoEnhancePlatformProfile Platform = VideoEnhancePlatformProfile.ForPlatform(HeadsetPlatformId.Quest3);
        public PcEnhanceCapabilities Pc = PcEnhanceCapabilities.Unavailable();

        public VideoSuperResMode SrPreference = VideoSuperResMode.Auto;
        public VideoFrameInterpMode VfiPreference = VideoFrameInterpMode.Off;
        public bool AllowPcAutoEnhance = true;
        public bool CinemaRefreshMatchEnabled;

        public int SourceWidth;
        public int SourceHeight;
        public float SourceFps;
        public double DurationSeconds;
        public bool IsLive;
        public bool IsPanoramic;
        public bool IsNativeStereo;
        public bool IsOnDevice3DActive;
        public bool IsPc3DActive;
        public bool IsPcLocalSource;

        // Actual runtime single-eye target size (e.g. 2560x2160 on Quest 3, 3840x2160 on PICO 4K)
        public int OutputEyeWidth;
        public int OutputEyeHeight;

        public float CurrentDisplayHz = 90f;
        public float[] AvailableDisplayHz = Array.Empty<float>();

        // Live health signals for graceful degradation
        public bool ThermalThrottled;
        public bool ThermalProtection;
        public bool UsesColorKey;
        public bool RvmMattingActive;
        public bool SustainedFrameDrops;
        public bool AnimeTierDowngraded;
        public bool AnimeOverloaded;
        public int NativeVfiStepDown; // 0 = nominal, 1 = at most 72 Hz, 2 = native frame rate
        public bool NativeVfiUnavailable; // true when native zero-copy VFI binding is unavailable on this device
        public bool PcStreamUnstable;
        public bool InHeavyVirtualEnvironment;
        public bool IsFeedShortStream;
    }

    internal sealed class PicoPlaybackBudget
    {
        double restoreAt, mono72At;
        public bool ThermalProtection { get; private set; }

        public void ObserveThermal(int level)
        {
            if (level >= 3) ThermalProtection = true;
            else if (level < 2) ThermalProtection = false;
        }

        public bool HoldRefresh(bool hasFrame, double now, bool electiveMono72 = false, bool changingMode = false)
        {
            // A 4K frame can look mono during handoff and the 0.4 s automatic 3D restore.
            if (!hasFrame || !electiveMono72 || changingMode) mono72At = 0;
            else if (mono72At == 0) mono72At = now + .45;
            // Preserve the target through a short no-frame gap between streams.
            if (!hasFrame)
            {
                if (restoreAt == 0) restoreAt = now + 2.5;
                return now < restoreAt;
            }
            restoreAt = 0;
            return electiveMono72 && (changingMode || now < mono72At);
        }

        public static int StepAfterDrops(OnDeviceVfiMode active) => 2;
    }

    // A committed track reports zero dimensions during handoff, then the enhanced output.
    // Only the original stream's format determines whether to keep the PC session.
    internal readonly struct PcEnhanceSource
    {
        readonly string content, session, uri;
        readonly int width, height;
        readonly float fps;

        public PcEnhanceSource(string content, string session, string uri, VideoEnhanceEvalInput original)
        {
            this.content = content;
            this.session = session;
            this.uri = uri;
            width = original.SourceWidth;
            height = original.SourceHeight;
            fps = original.SourceFps;
        }

        public bool Matches(string contentId, string playbackSession, string sourceUri) =>
            width > 0 && height > 0 && content == contentId && session == playbackSession && uri == sourceUri;

        public void ApplyFormat(VideoEnhanceEvalInput input)
        {
            input.SourceWidth = width;
            input.SourceHeight = height;
            input.SourceFps = fps;
        }
    }

    public sealed class VideoEnhanceDecision
    {
        public VideoEnhanceRoute SrRoute { get; set; }
        // Display evidence only. SrRoute can still be waiting for the next native swap.
        public VideoEnhanceRoute RenderedSrRoute { get; internal set; }
        public VideoVfiRoute RenderedVfiRoute { get; internal set; }
        public bool RenderedSharpen { get; internal set; }
        public VideoVfiRoute VfiRoute { get; set; }
        public bool IsPico3D { get; set; }
        public bool OnDeviceVfiBlocked { get; set; }

        public OnDeviceSrShaderMode OnDeviceSrMode { get; set; }
        public float OnDeviceSrStrength { get; set; }
        public Anime4kTier OnDeviceAnimeTier { get; set; }
        public OnDeviceVfiMode OnDeviceVfi { get; set; }

        public bool WantPcEnhanceSession { get; set; }
        public string PcSrMode { get; set; } = "off";
        public string PcVfiMode { get; set; } = "off";
        public int PcRequestTargetHeight { get; set; }
        public float PcRequestTargetFps { get; set; }

        // 0 = leave current display refresh rate unchanged
        public float RecommendedDisplayHz { get; set; }

        public string ActiveBadge { get; set; } = "原画直出";
        public string StatusReason { get; set; } = "";

        public bool Matches(VideoEnhanceDecision other)
        {
            if (other == null) return false;
            return SrRoute == other.SrRoute
                && VfiRoute == other.VfiRoute
                && IsPico3D == other.IsPico3D
                && OnDeviceVfiBlocked == other.OnDeviceVfiBlocked
                && OnDeviceSrMode == other.OnDeviceSrMode
                && OnDeviceAnimeTier == other.OnDeviceAnimeTier
                && Math.Abs(OnDeviceSrStrength - other.OnDeviceSrStrength) <= 0.001f
                && OnDeviceVfi == other.OnDeviceVfi
                && WantPcEnhanceSession == other.WantPcEnhanceSession
                && string.Equals(PcSrMode, other.PcSrMode, StringComparison.Ordinal)
                && string.Equals(PcVfiMode, other.PcVfiMode, StringComparison.Ordinal)
                && PcRequestTargetHeight == other.PcRequestTargetHeight
                && Math.Abs(PcRequestTargetFps - other.PcRequestTargetFps) <= 0.01f
                && Math.Abs(RecommendedDisplayHz - other.RecommendedDisplayHz) <= 0.01f
                && string.Equals(ActiveBadge, other.ActiveBadge, StringComparison.Ordinal)
                && string.Equals(StatusReason, other.StatusReason, StringComparison.Ordinal);
        }
    }

    public static class VideoEnhanceRules
    {
        public const float MinVfiSourceFps = 22.5f;
        public const float MaxVfiSourceFps = 32.5f;
        public const float MinOnDeviceVfiSourceFps = 10.0f;
        public const float MaxOnDeviceVfiSourceFps = 33.5f;
        public const double MinCinemaMatchDurationSeconds = 180.0;

        public static int AvmSourceFile(int descriptorId, int playingId, int catalogId) =>
            descriptorId > 0 ? descriptorId : playingId > 0 ? playingId : catalogId;

        public static bool IsPcLocalMediaSource(string source, string uri)
        {
            string src = (source ?? "").Trim().ToLowerInvariant();
            if (src is "bilibili" or "youtube" or "emby" or "clouddrive" or "webdav" or "external" or "device_local" or "device")
                return false;

            string u = (uri ?? "").Trim();
            if (u.StartsWith("content://", StringComparison.OrdinalIgnoreCase) ||
                u.StartsWith("file://", StringComparison.OrdinalIgnoreCase) ||
                u.StartsWith("device-ext:", StringComparison.OrdinalIgnoreCase) ||
                u.StartsWith("/storage/", StringComparison.OrdinalIgnoreCase) ||
                u.StartsWith("/sdcard/", StringComparison.OrdinalIgnoreCase))
                return false;

            if (src is "avm" or "local" or "pc" or "folder")
                return true;

            if (string.IsNullOrEmpty(u)) return false;
            if (u.StartsWith("avm:", StringComparison.OrdinalIgnoreCase)) return true;
            if (u.Contains("/api/files/", StringComparison.OrdinalIgnoreCase) ||
                u.Contains("/api/quest/", StringComparison.OrdinalIgnoreCase) ||
                u.Contains("/api/media/", StringComparison.OrdinalIgnoreCase) ||
                u.Contains("/api/spatial/stream2d", StringComparison.OrdinalIgnoreCase))
                return true;
            return false;
        }

        public static float ComputeScaleFactor(int srcW, int srcH, int eyeW, int eyeH)
        {
            if (srcW <= 0 || srcH <= 0 || eyeW <= 0 || eyeH <= 0) return 1f;
            float scaleW = (float)eyeW / srcW;
            float scaleH = (float)eyeH / srcH;
            // Aspect-fitted screen scale is governed by the tighter axis when fitting inside the eye quad.
            return Math.Min(scaleW, scaleH);
        }

        public static bool SourceQualifiesForSr(VideoEnhancePlatformProfile profile, int srcW, int srcH, int eyeW, int eyeH)
        {
            if (profile == null || !profile.AllowSgsr) return false;
            if (srcW <= 0 || srcH <= 0) return false;
            int shortEdge = Math.Min(srcW, srcH);
            if (shortEdge > profile.SrMaxSourceHeight) return false;
            int outW = eyeW > 0 ? eyeW : profile.NominalOverlayEyeWidth;
            int outH = eyeH > 0 ? eyeH : profile.NominalOverlayEyeHeight;
            // PICO reports its quality tier in landscape even for portrait flat surfaces.
            if (profile.PlatformId == HeadsetPlatformId.PicoSpacePro && srcH > srcW && outW > outH)
                (outW, outH) = (outH, outW);
            float scale = ComputeScaleFactor(srcW, srcH, outW, outH);
            return scale >= profile.SrMinScaleFactor;
        }

        public static bool SourceQualifiesForOnDeviceVfi(
            VideoEnhancePlatformProfile profile,
            int srcW, int srcH, float srcFps,
            bool isLive, bool isPanoramic, bool isOnDevice3D, bool isNativeStereo, bool isPc3D,
            out string blockReason)
        {
            blockReason = "";
            if (profile == null || !profile.AllowOnDeviceVfi)
            {
                blockReason = "当前设备不支持端侧补帧";
                return false;
            }
            if (srcW <= 0 || srcH <= 0) return false;
            if (isLive) { blockReason = "直播流不启用补帧"; return false; }
            if (isPanoramic) { blockReason = "全景视频不启用补帧"; return false; }
            if (isPc3D) { blockReason = "PC 3D 流不叠加端侧补帧"; return false; }
            if (isOnDevice3D && !profile.AllowOnDeviceVfiWithOnDevice3D)
            {
                blockReason = "端侧 2D 转 3D 开启时已自动暂停端侧补帧，关闭 3D 后恢复";
                return false;
            }
            if (!float.IsFinite(srcFps) || srcFps <= 0.5f)
            {
                blockReason = "正在确认片源帧率";
                return false;
            }
            if (srcFps > MaxOnDeviceVfiSourceFps) { blockReason = "片源已达高帧率，原画直出"; return false; }
            if (srcFps < MinOnDeviceVfiSourceFps) { blockReason = "仅对 10–33fps 片源生效"; return false; }
            if (srcW > 0 && srcH > 0)
            {
                int perEyeW = isNativeStereo && srcW > srcH * 2 ? srcW / 2 : srcW;
                int shortEdge = Math.Min(perEyeW, srcH);
                int maxH = (isOnDevice3D || isNativeStereo)
                    ? (profile.OnDeviceVfi3DMaxSourceHeight > 0 ? profile.OnDeviceVfi3DMaxSourceHeight : 1440)
                    : (profile.OnDeviceVfiMaxSourceHeight > 0 ? profile.OnDeviceVfiMaxSourceHeight : 2160);
                if (shortEdge > maxH)
                {
                    blockReason = (isOnDevice3D || isNativeStereo)
                        ? $"3D 端侧补帧最高支持 {maxH}p"
                        : $"端侧补帧最高支持 {maxH}p 片源";
                    return false;
                }
            }
            return true;
        }

        public static float ResolveCinemaRefreshRate(VideoEnhanceEvalInput input)
        {
            if (input == null || !input.CinemaRefreshMatchEnabled) return 0f;
            var p = input.Platform;
            if (p == null || !p.AllowCinemaRefreshMatch) return 0f;
            if (input.IsLive || input.IsFeedShortStream || input.IsPanoramic) return 0f;
            if (input.DurationSeconds > 0 && input.DurationSeconds < MinCinemaMatchDurationSeconds) return 0f;
            if (input.ThermalThrottled) return 0f;

            float fps = input.SourceFps;
            if (!float.IsFinite(fps) || fps <= 1f) return 0f;

            float[] avail = input.AvailableDisplayHz ?? Array.Empty<float>();
            bool HasRate(float target)
            {
                for (int i = 0; i < avail.Length; i++)
                {
                    if (Math.Abs(avail[i] - target) < 0.6f) return true;
                }
                return false;
            }

            if (fps >= 23.5f && fps <= 24.5f)
            {
                if (p.PreferredCinema24HzDisplayRate > 0f && HasRate(p.PreferredCinema24HzDisplayRate))
                    return p.PreferredCinema24HzDisplayRate;
                if (HasRate(96f)) return 96f;
                if (HasRate(72f)) return 72f;
                return 0f;
            }
            if ((fps > 24.5f && fps <= 25.5f) || (fps >= 49.5f && fps <= 50.5f))
            {
                if (HasRate(100f)) return 100f;
                return 0f;
            }
            if (fps >= 29.0f && fps <= 30.5f)
            {
                return HasRate(p.DefaultDisplayRefreshHz) ? p.DefaultDisplayRefreshHz : 0f;
            }
            return 0f;
        }

        static bool HasAvailableRate(float[] avail, float target)
        {
            if (avail == null || avail.Length == 0) return false;
            for (int i = 0; i < avail.Length; i++)
            {
                if (Math.Abs(avail[i] - target) < 0.6f) return true;
            }
            return false;
        }

        public static float ResolveOnDeviceVfiDisplayRate(VideoEnhanceEvalInput input, VideoVfiRoute vfiRoute)
        {
            if (input == null) return 0f;
            if (vfiRoute == VideoVfiRoute.OnDevice72) return 72f;
            if (vfiRoute != VideoVfiRoute.OnDeviceFull) return 0f;

            var p = input.Platform;
            float defHz = p != null && p.DefaultDisplayRefreshHz > 50f ? p.DefaultDisplayRefreshHz : 90f;
            float fps = input.SourceFps;
            float[] avail = input.AvailableDisplayHz ?? Array.Empty<float>();
            if (float.IsFinite(fps))
            {
                if (fps >= 23.5f && fps <= 24.5f && HasAvailableRate(avail, 96f))
                    return 96f;
                if (fps > 24.5f && fps <= 25.5f && HasAvailableRate(avail, 100f))
                    return 100f;
            }
            return defHz;
        }

        public static VideoEnhanceDecision Evaluate(VideoEnhanceEvalInput input)
        {
            if (input == null)
            {
                return new VideoEnhanceDecision { ActiveBadge = "原画直出", StatusReason = "缺少评估上下文" };
            }
            var profile = input.Platform ?? VideoEnhancePlatformProfile.ForPlatform(HeadsetPlatformId.Unknown);
            var pc = input.Pc ?? PcEnhanceCapabilities.Unavailable();

            int eyeW = input.OutputEyeWidth > 0 ? input.OutputEyeWidth : profile.NominalOverlayEyeWidth;
            int eyeH = input.OutputEyeHeight > 0 ? input.OutputEyeHeight : profile.NominalOverlayEyeHeight;

            bool blockedByProjection = input.IsPanoramic;
            bool srQualifies = !blockedByProjection && SourceQualifiesForSr(profile, input.SourceWidth, input.SourceHeight, eyeW, eyeH);
            bool pcVfiQualifies = !input.IsLive && !input.IsPanoramic && !input.IsOnDevice3DActive && !input.IsPc3DActive
                                  && float.IsFinite(input.SourceFps)
                                  && input.SourceFps >= MinVfiSourceFps && input.SourceFps <= MaxVfiSourceFps;
            bool wantOnDeviceVfiPref = input.VfiPreference == VideoFrameInterpMode.OnDevice;
            bool pico = profile.IsPico;
            bool pico3D = pico && input.IsOnDevice3DActive;
            bool colorKey = pico && input.UsesColorKey;
            bool rvmActive = pico && input.RvmMattingActive;
            bool protect = pico && input.ThermalProtection;
            string pauseReason = rvmActive
                ? "AI 人像抠像开启中，已暂停端侧增强"
                : (colorKey ? "蓝绿幕使用原帧抠像，已暂停端侧增强" : "设备温度较高，端侧增强暂停至降温");
            bool canSwitchTo72 = !pico && (input.AvailableDisplayHz == null || input.AvailableDisplayHz.Length == 0
                || HasAvailableRate(input.AvailableDisplayHz, 72f));
            string vfiBlockReason = "";
            bool onDeviceVfiQualifies = (wantOnDeviceVfiPref || pico3D) && SourceQualifiesForOnDeviceVfi(
                profile, input.SourceWidth, input.SourceHeight, input.SourceFps,
                input.IsLive, input.IsPanoramic, input.IsOnDevice3DActive, input.IsNativeStereo, input.IsPc3DActive,
                out vfiBlockReason);
            bool vfiBlocked = pico3D && !string.IsNullOrEmpty(vfiBlockReason);

            bool canUsePc = !wantOnDeviceVfiPref &&
                            !rvmActive &&
                            input.AllowPcAutoEnhance &&
                            input.IsPcLocalSource &&
                            !input.IsLive &&
                            !input.IsPanoramic &&
                            !input.IsPc3DActive &&
                            !input.IsOnDevice3DActive &&
                            !input.IsNativeStereo &&
                            !input.PcStreamUnstable &&
                            pc.Available;

            VideoVfiRoute vfiRoute = VideoVfiRoute.Off;
            OnDeviceVfiMode onDeviceVfi = OnDeviceVfiMode.Off;
            string pcVfiMode = "off";
            string vfiReason = "";

            if (wantOnDeviceVfiPref)
            {
                if (!onDeviceVfiQualifies)
                {
                    vfiReason = vfiBlockReason;
                }
                else if (colorKey || rvmActive || protect)
                {
                    vfiReason = pauseReason;
                }
                else if (input.NativeVfiUnavailable)
                {
                    vfiReason = "设备零拷贝补帧不可用，已自动退回原生播放";
                }
                else if (input.NativeVfiStepDown >= 2 || input.SustainedFrameDrops
                    || (pico && (input.NativeVfiStepDown >= 1 || input.ThermalThrottled)))
                {
                    vfiReason = pico
                        ? (input.ThermalThrottled ? "温控中，本次播放使用原帧率" : "负载较高，本次播放使用原帧率")
                        : "GPU 负载触顶，已自动熔断回退原帧率";
                }
                else
                {
                    bool want72StepDown = !pico && (!profile.AllowOnDeviceVfiFullHz || input.ThermalThrottled
                        || input.NativeVfiStepDown == 1);
                    if (want72StepDown)
                    {
                        if (canSwitchTo72)
                        {
                            vfiRoute = VideoVfiRoute.OnDevice72;
                            onDeviceVfi = OnDeviceVfiMode.Vsync72;
                            vfiReason = input.ThermalThrottled ? "温控中，端侧补帧上限 72 Hz"
                                : input.NativeVfiStepDown == 1 ? "负载较高，端侧补帧上限 72 Hz"
                                : "端侧补帧上限 72 Hz";
                        }
                        else
                        {
                            vfiReason = "当前设备不支持 72Hz 动态刷新，已回退原帧率";
                        }
                    }
                    else
                    {
                        vfiRoute = VideoVfiRoute.OnDeviceFull;
                        onDeviceVfi = OnDeviceVfiMode.FullRefresh;
                    }
                }
            }
            else if (input.VfiPreference == VideoFrameInterpMode.PcAi && !pico3D)
            {
                if (!pcVfiQualifies)
                {
                    vfiReason = input.IsOnDevice3DActive || input.IsPc3DActive
                        ? "PC 补帧不支持叠加端侧 3D（可切至端侧补帧）"
                        : input.IsPanoramic ? "全景视频不启用补帧"
                        : input.IsLive ? "直播流不启用补帧"
                        : "PC 补帧仅对 24–30fps 片源生效";
                }
                else if (canUsePc && pc.SupportsVfi)
                {
                    vfiRoute = VideoVfiRoute.PcRealtime;
                    pcVfiMode = "ai";
                }
                else
                {
                    vfiReason = !input.IsPcLocalSource
                        ? "仅对电脑本地/AVM 视频启用 PC 补帧（在线视频可选端侧补帧）"
                        : !input.AllowPcAutoEnhance
                            ? "已在设置中关闭 PC 自动增强"
                            : (string.IsNullOrEmpty(pc.Reason) ? "PC 补帧当前不可用" : pc.Reason);
                }
            }

            VideoEnhanceRoute srRoute = VideoEnhanceRoute.Off;
            OnDeviceSrShaderMode onDeviceSrMode = OnDeviceSrShaderMode.Off;
            Anime4kTier onDeviceAnimeTier = Anime4kTier.Off;
            float srStrength = 0f;
            string pcSrMode = "off";
            string srReason = "";
            bool wantAnime = input.SrPreference == VideoSuperResMode.Anime && vfiRoute == VideoVfiRoute.Off;

            if (input.SrPreference != VideoSuperResMode.Off && srQualifies)
            {
                int shortEdge = Math.Min(input.SourceWidth, input.SourceHeight);
                bool isHd1080 = shortEdge > 900;
                float baseSrStrength = isHd1080
                    ? Math.Max(1.0f, profile.SgsrEdgeSharpness * 0.62f)
                    : profile.SgsrEdgeSharpness;
                bool pcSrWorthwhile = !isHd1080 || profile.PreferredPcTargetHeight >= 2160;
                bool wantPcSr = canUsePc && pc.SupportsSr && pcSrWorthwhile;
                if (wantPcSr)
                {
                    srRoute = VideoEnhanceRoute.PcRealtime;
                    pcSrMode = wantAnime ? "anime" : "auto";
                    if (!colorKey && !rvmActive && !protect)
                    {
                        onDeviceSrMode = OnDeviceSrShaderMode.SgsrV1;
                        srStrength = baseSrStrength;
                    }
                }
                else if (colorKey || rvmActive || protect)
                {
                    srReason = pauseReason;
                }
                else
                {
                    Anime4kTier baseTier = profile.PreferredAnime4kTier != Anime4kTier.Off
                        ? profile.PreferredAnime4kTier
                        : (profile.AllowAnimeLumaCnn ? Anime4kTier.Small : Anime4kTier.Off);
                    bool allowAnime = wantAnime &&
                                      profile.AllowAnimeLumaCnn &&
                                      baseTier != Anime4kTier.Off &&
                                      shortEdge <= profile.AnimeCnnMaxSourceHeight &&
                                      !input.IsOnDevice3DActive &&
                                      !input.IsNativeStereo &&
                                      !(pico && input.NativeVfiStepDown >= 2) &&
                                      !input.ThermalThrottled &&
                                      !input.SustainedFrameDrops &&
                                      !input.AnimeOverloaded;
                    if (allowAnime)
                    {
                        Anime4kTier effectiveTier = baseTier;
                        bool highFps1080 = input.SourceFps > 35f && shortEdge > 720;
                        if (effectiveTier == Anime4kTier.Medium && (input.AnimeTierDowngraded || highFps1080))
                        {
                            effectiveTier = Anime4kTier.Small;
                            if (input.AnimeTierDowngraded)
                            {
                                srReason = "帧率负载偏高，Anime4K 已自动降档为 S";
                            }
                        }
                        srRoute = VideoEnhanceRoute.OnDeviceAnimeCnn;
                        onDeviceSrMode = OnDeviceSrShaderMode.AnimeLumaCnn;
                        onDeviceAnimeTier = effectiveTier;
                        srStrength = baseSrStrength;
                    }
                    else if (profile.AllowSgsr && !input.SustainedFrameDrops)
                    {
                        srRoute = VideoEnhanceRoute.OnDeviceSgsr;
                        onDeviceSrMode = OnDeviceSrShaderMode.SgsrV1;
                        srStrength = input.ThermalThrottled
                            ? Math.Max(1.0f, baseSrStrength * 0.75f)
                            : baseSrStrength;
                        if (wantAnime)
                        {
                            srReason = input.ThermalThrottled
                                ? "设备温度偏高，Anime4K 已回退单Pass超分"
                                : input.AnimeOverloaded
                                    ? "帧率负载偏高，Anime4K 已回退单Pass超分"
                                    : "当前条件自动使用端侧 SGSR 超分";
                        }
                    }
                    else if (input.SustainedFrameDrops)
                    {
                        srReason = "帧率负载偏高，已暂关端侧超分";
                    }
                }
            }
            else if (input.SrPreference != VideoSuperResMode.Off)
            {
                srReason = blockedByProjection ? "全景视频不启用平面超分" : "片源已达超清，原画直出";
            }

            // --- 3. Decoupling Hook #3: Compute dynamic headset-requested PC target height & fps ---
            bool wantPcSession = srRoute == VideoEnhanceRoute.PcRealtime || vfiRoute == VideoVfiRoute.PcRealtime;
            int pcTargetH = 0;
            float pcTargetFps = 0f;
            if (wantPcSession)
            {
                int preferredH = profile.PreferredPcTargetHeight > 0 ? profile.PreferredPcTargetHeight : 1440;
                int capH = pc.MaxTargetHeight > 0 ? pc.MaxTargetHeight : preferredH;
                if (srRoute == VideoEnhanceRoute.PcRealtime)
                {
                    pcTargetH = Math.Max(Math.Min(preferredH, capH), Math.Max(720, input.SourceHeight));
                    pcTargetH = Math.Min(pcTargetH, capH);
                }
                else
                {
                    pcTargetH = input.SourceHeight > 0 ? Math.Min(input.SourceHeight, capH) : Math.Min(1080, capH);
                }

                float preferredFps = profile.PreferredPcTargetFps > 0f
                    ? profile.PreferredPcTargetFps
                    : (input.CurrentDisplayHz > 1f ? input.CurrentDisplayHz : 90f);
                float capFps = pc.MaxTargetFps > 0f ? pc.MaxTargetFps : preferredFps;
                if (vfiRoute == VideoVfiRoute.PcRealtime)
                {
                    // Prefer integer cadence multiple of source fps <= min(preferredFps, capFps)
                    float budget = Math.Min(preferredFps, capFps);
                    float srcFps = input.SourceFps > 1f ? input.SourceFps : 30f;
                    int mult = (int)Math.Floor(budget / srcFps + 0.05f);
                    mult = Math.Max(2, Math.Min(4, mult));
                    pcTargetFps = Math.Min(budget, (float)Math.Round(srcFps * mult, 2));
                }
                else
                {
                    pcTargetFps = input.SourceFps > 1f ? input.SourceFps : 30f;
                }
            }

            // --- 4. Dynamic 1:1 VSync display refresh rate for On-Device VFI, or Cinema refresh match when VFI is Off ---
            float vfiTargetHz = ResolveOnDeviceVfiDisplayRate(input, vfiRoute);
            float cinemaHz = vfiRoute != VideoVfiRoute.Off
                ? 0f
                : ResolveCinemaRefreshRate(input);
            float recommendedHz = vfiTargetHz > 50f ? vfiTargetHz : cinemaHz;

            float displayHz = input.CurrentDisplayHz > 1f ? input.CurrentDisplayHz : profile.DefaultDisplayRefreshHz;
            // The native renderer follows every physical VSync. Do not run the 72 Hz tier at 90 Hz.
            bool waiting72 = pico && vfiRoute == VideoVfiRoute.OnDevice72 && Math.Abs(displayHz - 72f) >= 0.6f;
            if (waiting72)
            {
                onDeviceVfi = OnDeviceVfiMode.Off;
                vfiReason = "等待头显切至 72 Hz，暂用原帧率";
            }
            if (pico3D)
            {
                // VideoOutput only reads the SR settings for RCAS fused into synthesized 3D frames.
                srRoute = VideoEnhanceRoute.Off;
                if (onDeviceVfi == OnDeviceVfiMode.Off)
                {
                    onDeviceSrMode = OnDeviceSrShaderMode.Off;
                    srStrength = 0f;
                }
                srReason = vfiBlocked ? vfiBlockReason : "";
                if (onDeviceSrMode != OnDeviceSrShaderMode.Off)
                    vfiReason = string.IsNullOrEmpty(vfiReason) ? "部分合成帧附带 RCAS 锐化" : vfiReason + " · 合成帧可附带 RCAS";
            }
            string badge = FormatBadge(srRoute, waiting72 ? VideoVfiRoute.Off : vfiRoute,
                onDeviceAnimeTier, pcTargetH, pcTargetFps, displayHz, vfiTargetHz, cinemaHz, input.ThermalThrottled);
            string reason = !string.IsNullOrEmpty(vfiReason) ? vfiReason : srReason;

            return new VideoEnhanceDecision
            {
                SrRoute = srRoute,
                VfiRoute = vfiRoute,
                IsPico3D = pico3D,
                OnDeviceVfiBlocked = vfiBlocked,
                OnDeviceSrMode = onDeviceSrMode,
                OnDeviceSrStrength = srStrength,
                OnDeviceAnimeTier = onDeviceAnimeTier,
                OnDeviceVfi = onDeviceVfi,
                WantPcEnhanceSession = wantPcSession,
                PcSrMode = pcSrMode,
                PcVfiMode = pcVfiMode,
                PcRequestTargetHeight = pcTargetH,
                PcRequestTargetFps = pcTargetFps,
                RecommendedDisplayHz = recommendedHz,
                ActiveBadge = badge,
                StatusReason = reason
            };
        }

        // Presentation only. Feeding fallback status back into Evaluate would turn off retries.
        internal static void ApplyRenderedStatus(VideoEnhanceDecision decision, int rendered, bool pcCommitted, float hz)
        {
            // VideoOutput publishes the last display swap, independently of requested modes.
            const int sgsr = 1, anime = 2, rcas = 4, vfi = 8, sharpen = 16;
            decision.RenderedSrRoute = VideoEnhanceRoute.Off;
            decision.RenderedVfiRoute = VideoVfiRoute.Off;
            decision.RenderedSharpen = false;
            if (decision.WantPcEnhanceSession && !pcCommitted)
            {
                decision.StatusReason = "正在准备电脑增强，切换成功后生效";
            }
            if (pcCommitted && decision.WantPcEnhanceSession)
            {
                if (decision.SrRoute == VideoEnhanceRoute.PcRealtime)
                    decision.RenderedSrRoute = VideoEnhanceRoute.PcRealtime;
                if (decision.VfiRoute == VideoVfiRoute.PcRealtime)
                    decision.RenderedVfiRoute = VideoVfiRoute.PcRealtime;
                decision.ActiveBadge = FormatBadge(
                    decision.SrRoute == VideoEnhanceRoute.PcRealtime ? decision.SrRoute : VideoEnhanceRoute.Off,
                    decision.VfiRoute, Anime4kTier.Off, decision.PcRequestTargetHeight, decision.PcRequestTargetFps,
                    hz, 0, 0, false);
                return;
            }
            if (rendered < 0)
            {
                decision.ActiveBadge = "等待画面确认";
                return;
            }
            if (decision.IsPico3D) rendered &= ~(sgsr | anime | rcas);
            var srRoute = (rendered & anime) != 0 ? VideoEnhanceRoute.OnDeviceAnimeCnn :
                (rendered & sgsr) != 0 ? VideoEnhanceRoute.OnDeviceSgsr : VideoEnhanceRoute.Off;
            decision.RenderedSrRoute = srRoute;
            var vfiRoute = (rendered & vfi) != 0 && decision.OnDeviceVfi != OnDeviceVfiMode.Off
                ? decision.VfiRoute : VideoVfiRoute.Off;
            decision.RenderedVfiRoute = vfiRoute;
            decision.RenderedSharpen = (rendered & (sharpen | rcas)) != 0;
            string path = (rendered & rcas) != 0 ? ((rendered & sgsr) != 0 ? "SGSR + RCAS" : "端侧锐化 RCAS") : null;
            if ((rendered & sharpen) != 0)
                path = (rendered & anime) != 0 ? "Anime4K + 锐化" :
                    (rendered & sgsr) != 0 ? "SGSR + 锐化" : (rendered & rcas) != 0 ? "RCAS + 锐化" : "端侧锐化";
            float cinemaHz = decision.VfiRoute == VideoVfiRoute.Off && string.IsNullOrEmpty(decision.StatusReason)
                ? decision.RecommendedDisplayHz : 0f;
            decision.ActiveBadge = FormatBadge(srRoute, vfiRoute, decision.OnDeviceAnimeTier, 0, 0, hz, hz, cinemaHz, false, path);
            if (decision.WantPcEnhanceSession) return;
            if (decision.OnDeviceVfi != OnDeviceVfiMode.Off && vfiRoute == VideoVfiRoute.Off)
                decision.StatusReason = "当前画面未使用端侧补帧";
            else if (!decision.IsPico3D && decision.OnDeviceSrMode != OnDeviceSrShaderMode.Off && (rendered & (sgsr | anime | rcas)) == 0)
                decision.StatusReason = "当前画面未使用端侧超分";
            else if (decision.OnDeviceSrMode == OnDeviceSrShaderMode.AnimeLumaCnn && (rendered & anime) == 0)
                decision.StatusReason = "当前画面已回退到常规增强";
        }

        static string FormatBadge(
            VideoEnhanceRoute sr, VideoVfiRoute vfi, Anime4kTier animeTier,
            int pcH, float pcFps, float displayHz, float vfiTargetHz, float cinemaHz, bool thermal, string appliedSr = null)
        {
            string srPart = appliedSr ?? (sr switch
            {
                VideoEnhanceRoute.PcRealtime => pcH > 0 ? $"PC AI {pcH}p" : "PC AI 超分",
                VideoEnhanceRoute.OnDeviceAnimeCnn => animeTier == Anime4kTier.Medium
                    ? "端侧 Anime4K (M)"
                    : "端侧 Anime4K (S)",
                VideoEnhanceRoute.OnDeviceSgsr => "端侧超分",
                _ => ""
            });
            float fullHz = vfiTargetHz > 65f ? vfiTargetHz : displayHz;
            string vfiPart = vfi switch
            {
                VideoVfiRoute.OnDevice72 => "端侧 72帧",
                VideoVfiRoute.OnDeviceFull => fullHz > 65f ? $"端侧 {Math.Round(fullHz):0}帧" : "端侧满帧",
                VideoVfiRoute.PcRealtime => pcFps > 0f ? $"PC {Math.Round(pcFps):0}fps" : "PC AI 补帧",
                _ => cinemaHz > 50f ? $"影院 {Math.Round(cinemaHz):0}Hz" : ""
            };
            if (!string.IsNullOrEmpty(srPart) && !string.IsNullOrEmpty(vfiPart))
                return $"{srPart} · {vfiPart}";
            if (!string.IsNullOrEmpty(srPart)) return srPart;
            if (!string.IsNullOrEmpty(vfiPart)) return vfiPart;
            return thermal ? "温控直出" : "原画直出";
        }
    }
}
