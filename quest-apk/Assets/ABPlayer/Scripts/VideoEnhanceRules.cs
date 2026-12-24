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
        PcAi = 1
    }

    public enum HeadsetPlatformId
    {
        Unknown = 0,
        Quest2 = 1,
        Quest3 = 2,
        Quest3S = 3,
        PicoSpacePro = 4,
        GenericHigh = 5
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
        PcRealtime = 1
    }

    public enum OnDeviceSrShaderMode
    {
        Off = 0,
        SgsrV1 = 1,
        AnimeLumaCnn = 2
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
        public string DisplayName { get; set; } = "Unknown";

        // On-device Super-Resolution thresholds
        public bool AllowSgsr { get; set; }
        public int SrMaxSourceHeight { get; set; }
        public float SrMinScaleFactor { get; set; }
        public float SgsrEdgeSharpness { get; set; }
        public bool AllowAnimeLumaCnn { get; set; }
        public int AnimeCnnMaxSourceHeight { get; set; }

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
                    NominalOverlayEyeWidth = 3840,
                    NominalOverlayEyeHeight = 2160,
                    SupportsSharedMono = true,
                    DefaultDisplayRefreshHz = 90f,
                    AllowCinemaRefreshMatch = true,
                    PreferredCinema24HzDisplayRate = 96f,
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

        public static HeadsetPlatformId DetectPlatform(string deviceModel, string processorType, string gpuName = "")
        {
            string model = (deviceModel ?? "").Trim().ToLowerInvariant();
            string cpu = (processorType ?? "").Trim().ToLowerInvariant();
            string gpu = (gpuName ?? "").Trim().ToLowerInvariant();

            if (model.Contains("pico") && (model.Contains("space") || model.Contains("pro") || model.Contains("swan") || model.Contains("ultra")))
                return HeadsetPlatformId.PicoSpacePro;
            if (model.Contains("quest 3s") || model.Contains("panther"))
                return HeadsetPlatformId.Quest3S;
            if (model.Contains("quest 3") || model.Contains("eureka"))
                return HeadsetPlatformId.Quest3;
            if (model.Contains("quest 2") || model.Contains("hollywood") || model.Contains("quest pro") || model.Contains("seacliff"))
                return HeadsetPlatformId.Quest2;

            if (gpu.Contains("adreno 740") || gpu.Contains("adreno (tm) 740") || gpu.Contains("adreno 750") ||
                gpu.Contains("adreno 830") || cpu.Contains("xr2 gen 2") || cpu.Contains("xr2+ gen 2") ||
                cpu.Contains("sm8550") || cpu.Contains("sm8650") || cpu.Contains("kalama") || cpu.Contains("pineapple"))
            {
                return model.Contains("pico") ? HeadsetPlatformId.PicoSpacePro : HeadsetPlatformId.Quest3;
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
        public bool SustainedFrameDrops;
        public bool PcStreamUnstable;
        public bool InHeavyVirtualEnvironment;
        public bool IsFeedShortStream;
    }

    public sealed class VideoEnhanceDecision
    {
        public VideoEnhanceRoute SrRoute { get; set; }
        public VideoVfiRoute VfiRoute { get; set; }

        public OnDeviceSrShaderMode OnDeviceSrMode { get; set; }
        public float OnDeviceSrStrength { get; set; }

        public bool WantPcEnhanceSession { get; set; }
        public string PcSrMode { get; set; } = "off";
        public string PcVfiMode { get; set; } = "off";
        public int PcRequestTargetHeight { get; set; }
        public float PcRequestTargetFps { get; set; }

        // 0 = leave current display refresh rate unchanged
        public float RecommendedDisplayHz { get; set; }

        public string ActiveBadge { get; set; } = "原画直出";
        public string StatusReason { get; set; } = "";
    }

    public static class VideoEnhanceRules
    {
        public const float MinVfiSourceFps = 22.5f;
        public const float MaxVfiSourceFps = 32.5f;
        public const double MinCinemaMatchDurationSeconds = 180.0;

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
            float scale = ComputeScaleFactor(srcW, srcH, outW, outH);
            return scale >= profile.SrMinScaleFactor;
        }

        public static bool SourceQualifiesForVfi(float srcFps, bool isLive, bool isPanoramic, bool isOnDevice3D, bool isPc3D)
        {
            if (isLive || isPanoramic || isOnDevice3D || isPc3D) return false;
            if (!float.IsFinite(srcFps)) return false;
            return srcFps >= MinVfiSourceFps && srcFps <= MaxVfiSourceFps;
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
            bool vfiQualifies = SourceQualifiesForVfi(input.SourceFps, input.IsLive, input.IsPanoramic, input.IsOnDevice3DActive, input.IsPc3DActive);

            bool canUsePc = input.AllowPcAutoEnhance &&
                            input.IsPcLocalSource &&
                            !input.IsLive &&
                            !input.IsPanoramic &&
                            !input.IsPc3DActive &&
                            !input.IsOnDevice3DActive &&
                            !input.IsNativeStereo &&
                            !input.PcStreamUnstable &&
                            pc.Available;

            // --- 1. Resolve Super-Resolution route ---
            VideoEnhanceRoute srRoute = VideoEnhanceRoute.Off;
            OnDeviceSrShaderMode onDeviceSrMode = OnDeviceSrShaderMode.Off;
            float srStrength = 0f;
            string pcSrMode = "off";
            string srReason = "";

            if (input.SrPreference != VideoSuperResMode.Off && srQualifies)
            {
                int shortEdge = Math.Min(input.SourceWidth, input.SourceHeight);
                bool isHd1080 = shortEdge > 900;
                float baseSrStrength = isHd1080
                    ? Math.Max(1.0f, profile.SgsrEdgeSharpness * 0.62f)
                    : profile.SgsrEdgeSharpness;
                // Only spin up PC SR transcoding when source is genuinely low-res (<=900p) or headset targets 4K (e.g. PICO Space Pro).
                bool pcSrWorthwhile = !isHd1080 || profile.PreferredPcTargetHeight >= 2160;
                bool wantPcSr = canUsePc && pc.SupportsSr && pcSrWorthwhile;
                if (wantPcSr)
                {
                    srRoute = VideoEnhanceRoute.PcRealtime;
                    pcSrMode = input.SrPreference == VideoSuperResMode.Anime ? "anime" : "auto";
                    // Keep lightweight SGSR armed as instant local fallback until PC stream commits
                    onDeviceSrMode = OnDeviceSrShaderMode.SgsrV1;
                    srStrength = baseSrStrength;
                }
                else
                {
                    bool allowAnime = input.SrPreference == VideoSuperResMode.Anime &&
                                      profile.AllowAnimeLumaCnn &&
                                      shortEdge <= profile.AnimeCnnMaxSourceHeight &&
                                      !input.IsOnDevice3DActive &&
                                      !input.IsNativeStereo &&
                                      !input.ThermalThrottled &&
                                      !input.SustainedFrameDrops;
                    if (allowAnime)
                    {
                        srRoute = VideoEnhanceRoute.OnDeviceAnimeCnn;
                        onDeviceSrMode = OnDeviceSrShaderMode.AnimeLumaCnn;
                        srStrength = baseSrStrength;
                    }
                    else if (profile.AllowSgsr && !input.SustainedFrameDrops)
                    {
                        srRoute = VideoEnhanceRoute.OnDeviceSgsr;
                        onDeviceSrMode = OnDeviceSrShaderMode.SgsrV1;
                        srStrength = input.ThermalThrottled
                            ? Math.Max(1.0f, baseSrStrength * 0.75f)
                            : baseSrStrength;
                        if (input.SrPreference == VideoSuperResMode.Anime && !allowAnime)
                        {
                            srReason = input.ThermalThrottled
                                ? "设备温度偏高，动漫档已回退单Pass超分"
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

            // --- 2. Resolve Frame Interpolation route (PC realtime AI only; zero on-device flow wobble) ---
            VideoVfiRoute vfiRoute = VideoVfiRoute.Off;
            string pcVfiMode = "off";
            string vfiReason = "";

            if (input.VfiPreference == VideoFrameInterpMode.PcAi)
            {
                if (!vfiQualifies)
                {
                    vfiReason = input.IsOnDevice3DActive || input.IsPc3DActive
                        ? "3D 模式下自动关闭补帧"
                        : input.IsPanoramic ? "全景视频不启用补帧"
                        : input.IsLive ? "直播流不启用补帧"
                        : "仅对 24–30fps 片源生效";
                }
                else if (canUsePc && pc.SupportsVfi)
                {
                    vfiRoute = VideoVfiRoute.PcRealtime;
                    pcVfiMode = "ai";
                }
                else
                {
                    vfiReason = !input.IsPcLocalSource
                        ? "仅对电脑本地/AVM 视频启用 PC 补帧"
                        : !input.AllowPcAutoEnhance
                            ? "已在设置中关闭 PC 自动增强"
                            : (string.IsNullOrEmpty(pc.Reason) ? "PC 补帧当前不可用" : pc.Reason);
                }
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

            // --- 4. Optional Cinema refresh match (suppressed only when PC VFI drives display cadence) ---
            float cinemaHz = vfiRoute == VideoVfiRoute.PcRealtime
                ? 0f
                : ResolveCinemaRefreshRate(input);

            string badge = FormatBadge(srRoute, vfiRoute, pcTargetH, pcTargetFps, cinemaHz, input.ThermalThrottled);
            string reason = !string.IsNullOrEmpty(vfiReason) ? vfiReason : srReason;

            return new VideoEnhanceDecision
            {
                SrRoute = srRoute,
                VfiRoute = vfiRoute,
                OnDeviceSrMode = onDeviceSrMode,
                OnDeviceSrStrength = srStrength,
                WantPcEnhanceSession = wantPcSession,
                PcSrMode = pcSrMode,
                PcVfiMode = pcVfiMode,
                PcRequestTargetHeight = pcTargetH,
                PcRequestTargetFps = pcTargetFps,
                RecommendedDisplayHz = cinemaHz,
                ActiveBadge = badge,
                StatusReason = reason
            };
        }

        public static string BuildStateSignature(
            VideoEnhanceDecision decision,
            bool pcStreamCommitted,
            VideoSuperResMode srPreference,
            VideoFrameInterpMode vfiPreference,
            bool allowPcAutoEnhance,
            bool cinemaRefreshMatchEnabled)
        {
            if (decision == null) return "";
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            return string.Concat(
                ((int)srPreference).ToString(inv), "|",
                ((int)vfiPreference).ToString(inv), "|",
                allowPcAutoEnhance ? "1|" : "0|",
                cinemaRefreshMatchEnabled ? "1|" : "0|",
                pcStreamCommitted ? "1|" : "0|",
                ((int)decision.SrRoute).ToString(inv), "|",
                ((int)decision.VfiRoute).ToString(inv), "|",
                ((int)decision.OnDeviceSrMode).ToString(inv), "|",
                Math.Round(decision.OnDeviceSrStrength, 3).ToString(inv), "|",
                decision.WantPcEnhanceSession ? "1|" : "0|",
                decision.PcSrMode ?? "", "|",
                decision.PcVfiMode ?? "", "|",
                decision.PcRequestTargetHeight.ToString(inv), "|",
                Math.Round(decision.PcRequestTargetFps, 1).ToString(inv), "|",
                Math.Round(decision.RecommendedDisplayHz, 1).ToString(inv), "|",
                decision.ActiveBadge ?? "", "|",
                decision.StatusReason ?? "");
        }

        static string FormatBadge(
            VideoEnhanceRoute sr, VideoVfiRoute vfi,
            int pcH, float pcFps, float cinemaHz, bool thermal)
        {
            string srPart = sr switch
            {
                VideoEnhanceRoute.PcRealtime => pcH > 0 ? $"PC AI {pcH}p" : "PC AI 超分",
                VideoEnhanceRoute.OnDeviceAnimeCnn => "端侧动漫超分",
                VideoEnhanceRoute.OnDeviceSgsr => "端侧超分",
                _ => ""
            };
            string vfiPart = vfi switch
            {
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
