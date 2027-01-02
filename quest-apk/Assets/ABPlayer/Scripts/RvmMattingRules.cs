using System;

namespace ABPlayer
{
    public enum RvmMattingState
    {
        Off = 0,
        Downloading = 1,
        Verifying = 2,
        Loading = 3,
        Active = 4,
        Degraded = 5,
        Exiting = 6,
        Error = 7
    }

    public enum RvmQualityTier
    {
        Off = 0,
        High = 1,
        Balanced = 2,
        Eco = 3
    }

    public enum RvmModelValidationResult
    {
        Valid = 0,
        Missing = 1,
        UnsafePath = 2,
        UnsafeUrl = 3,
        SizeOutOfRange = 4,
        InvalidMagic = 5,
        Sha256Mismatch = 6
    }

    public enum RvmBudgetAction
    {
        Hold = 0,
        StepDown = 1,
        StepUp = 2,
        SmoothExit = 3
    }

    public enum RvmWarmupCancelAction
    {
        KeepWaiting = 0,
        Completed = 1,
        CancelledByConflict = 2,
        Failed = 3
    }

    public struct RvmMattingConfig
    {
        public bool Enabled;
        public float Threshold;
        public float EdgeSoftness;
        public float ForegroundBoost;
        public bool Vr180PopOutEnabled;

        public RvmMattingConfig(
            bool enabled,
            float threshold,
            float edgeSoftness,
            float foregroundBoost,
            bool vr180PopOutEnabled = true)
        {
            Enabled = enabled;
            Threshold = RvmMattingRules.ClampThreshold(threshold);
            EdgeSoftness = RvmMattingRules.ClampEdgeSoftness(edgeSoftness);
            ForegroundBoost = RvmMattingRules.ClampForegroundBoost(foregroundBoost);
            Vr180PopOutEnabled = vr180PopOutEnabled;
        }

        public static RvmMattingConfig Defaults => new RvmMattingConfig(
            false,
            RvmMattingRules.DefaultThreshold,
            RvmMattingRules.DefaultEdgeSoftness,
            RvmMattingRules.DefaultForegroundBoost,
            true);

        public RvmMattingConfig Clamped()
        {
            return new RvmMattingConfig(Enabled, Threshold, EdgeSoftness, ForegroundBoost, Vr180PopOutEnabled);
        }
    }

    public struct RvmModelManifest
    {
        public const string DefaultBundledAssetPath = "Rvm/rvm_mobilenetv3_fp16.tflite";
        public const string DefaultBundledSha256 = "c0891d70d82a2d60af04d17377437b1648ac7bfb6093a1f33583a20e59ff387a";

        public string ModelId;
        public string FileName;
        public string BundledAssetPath;
        public string PrimaryUrl;
        public string MirrorUrl;
        public string ExpectedSha256;
        public long MinSizeBytes;
        public long MaxSizeBytes;

        public static RvmModelManifest DefaultPicoMobileNetV3 => new RvmModelManifest
        {
            ModelId = "rvm_mobilenetv3_fp16_dgf05_v1",
            FileName = "rvm_mobilenetv3_fp16.tflite",
            BundledAssetPath = DefaultBundledAssetPath,
            PrimaryUrl = "",
            MirrorUrl = "",
            ExpectedSha256 = DefaultBundledSha256,
            MinSizeBytes = RvmMattingRules.MinModelSizeBytes,
            MaxSizeBytes = RvmMattingRules.MaxModelSizeBytes
        };
    }

    public struct RvmEligibilityInput
    {
        public HeadsetPlatformId Platform;
        public bool IsPicoRuntime;
        public bool IsEmulator;
        public int ProjectionMode; // 0 = Flat, 1 = VR180, 2 = VR360
        public bool Vr180PopOutEnabled;
        public int SourceWidth;
        public int SourceHeight;
        public bool HasVideoFrame;
        public bool ProjectionAlphaRejected;
        public bool IsDolbyVisionProfile5;
        public int ThermalStatus;
    }

    public struct RvmEligibilityResult
    {
        public bool Allowed;
        public string BlockReason;
        public bool UsesPanoramaRoute;
        public RvmQualityTier InitialTier;
    }

    public struct RvmActiveFeatures
    {
        public bool RvmActive;
        public ChromaKeyMode ChromaMode;
        public bool OnDevice3DActiveOrRequested;
        public bool PicoMono2StereoActive;
        public bool ZipDepthActive;
        public bool VfiActive;
        public bool RoomForegroundOcclusionEnabled;
        public bool WindowPassthroughVisible;
    }

    // The engine can report Active before it has seen a single video frame.
    internal struct RvmPendingChroma
    {
        public ChromaKeyMode Mode;
        public string Content, Session;

        public ChromaKeyMode Resolve(RvmMattingState state, string detail, bool maskReady,
            string content, string session, ChromaKeyMode current)
        {
            if (Mode == ChromaKeyMode.Off) return ChromaKeyMode.Off;
            bool sameVideo = Content == content && Session == session;
            bool ended = state == RvmMattingState.Off || state == RvmMattingState.Error;
            bool pending = sameVideo && !maskReady && current == ChromaKeyMode.Off;
            if (pending && !ended && state != RvmMattingState.Exiting) return ChromaKeyMode.Off;
            bool rejected = detail == "dv5_unsupported" || detail == "device_unsupported"
                || detail == "projection_unsupported" || detail == "bridge_unavailable";
            ChromaKeyMode restore = pending && ended && rejected ? Mode : ChromaKeyMode.Off;
            this = default;
            return restore;
        }
    }

    public struct RvmExclusionPlan
    {
        public bool DisableRvm;
        public bool DisableChromaKey;
        public bool AbortOnDevice3D;
        public bool PauseVfiAndEnhance;
        public bool SuppressRoomOcclusion;
        public bool SuppressWindowPassthrough;
        public string Reason;
    }

    public struct RvmMaskSlotMeta
    {
        public long FrameSeq;
        public long PtsUs;
        public int Generation;
        public bool Valid;
    }

    public struct RvmBudgetSampleWindow
    {
        public float AvgInferMs;
        public float MaxInferMs;
        public float InferOverBudgetRatio;
        public float VsyncOverrunRatio;
        public int ThermalStatus;
        public int SampleCount;
        public float WindowDurationSeconds;
        public int ConsecutiveCatastrophicFrames;
    }

    public struct RvmBudgetDecision
    {
        public RvmBudgetAction Action;
        public RvmQualityTier PreviousTier;
        public RvmQualityTier NextTier;
        public int TargetCadenceDivisor;
        public bool CircuitBroken;
        public string Reason;
    }

    public sealed class RvmBudgetMonitor
    {
        public HeadsetPlatformId Platform { get; private set; } = HeadsetPlatformId.PicoSpacePro;
        public RvmQualityTier MaxAllowedTier { get; private set; } = RvmQualityTier.High;
        public RvmQualityTier CurrentTier { get; private set; } = RvmQualityTier.High;
        public bool CircuitBroken { get; private set; }
        public int ConsecutiveOverBudgetWindows { get; private set; }
        public int ConsecutiveHealthyWindows { get; private set; }
        public int LastThermalStatus { get; private set; }
        public string LastBreakReason { get; private set; } = "";
        public double SecondsSinceLastStepDown { get; private set; } = double.PositiveInfinity;

        public void Reset(RvmQualityTier startTier = RvmQualityTier.High)
        {
            Reset(HeadsetPlatformId.PicoSpacePro, startTier);
        }

        public void Reset(HeadsetPlatformId platform, RvmQualityTier startTier = RvmQualityTier.High)
        {
            Platform = platform;
            MaxAllowedTier = RvmMattingRules.MaxAllowedTierForPlatform(platform);
            RvmQualityTier requested = startTier == RvmQualityTier.Off ? MaxAllowedTier : startTier;
            if (MaxAllowedTier == RvmQualityTier.Off)
            {
                CurrentTier = RvmQualityTier.Off;
            }
            else
            {
                CurrentTier = IsHigherTier(requested, MaxAllowedTier) ? MaxAllowedTier : requested;
            }
            CircuitBroken = false;
            ConsecutiveOverBudgetWindows = 0;
            ConsecutiveHealthyWindows = 0;
            LastThermalStatus = 0;
            LastBreakReason = "";
            SecondsSinceLastStepDown = double.PositiveInfinity;
        }

        public RvmBudgetDecision EvaluateWindow(RvmBudgetSampleWindow window)
        {
            RvmQualityTier prevTier = CurrentTier;
            int thermal = window.ThermalStatus < 0 ? 0 : window.ThermalStatus;
            LastThermalStatus = thermal;

            if (CircuitBroken || CurrentTier == RvmQualityTier.Off)
            {
                return new RvmBudgetDecision
                {
                    Action = RvmBudgetAction.SmoothExit,
                    PreviousTier = prevTier,
                    NextTier = RvmQualityTier.Off,
                    TargetCadenceDivisor = 1,
                    CircuitBroken = true,
                    Reason = string.IsNullOrEmpty(LastBreakReason) ? "circuit_broken" : LastBreakReason
                };
            }

            // Hard thermal protection exits immediately with smooth fade
            // (Quest 3 / 3S: >= SEVERE (3); PICO Space Pro: >= CRITICAL (4)).
            int thermalExitLevel = RvmMattingRules.ThermalExitLevelForPlatform(Platform);
            if (thermal >= thermalExitLevel)
            {
                CurrentTier = RvmQualityTier.Off;
                CircuitBroken = true;
                ConsecutiveOverBudgetWindows = 0;
                ConsecutiveHealthyWindows = 0;
                LastBreakReason = thermal >= RvmMattingRules.ThermalCriticalExitLevel
                    ? "thermal_critical"
                    : "thermal_severe_exit";
                return new RvmBudgetDecision
                {
                    Action = RvmBudgetAction.SmoothExit,
                    PreviousTier = prevTier,
                    NextTier = RvmQualityTier.Off,
                    TargetCadenceDivisor = 1,
                    CircuitBroken = true,
                    Reason = LastBreakReason
                };
            }

            // Catastrophic consecutive single-frame stall guard (e.g., >= 3 frames >= 120ms)
            if (window.ConsecutiveCatastrophicFrames >= RvmMattingRules.ConsecutiveCatastrophicLimit)
            {
                CurrentTier = RvmQualityTier.Off;
                CircuitBroken = true;
                ConsecutiveOverBudgetWindows = 0;
                ConsecutiveHealthyWindows = 0;
                LastBreakReason = "catastrophic_infer_exit";
                return new RvmBudgetDecision
                {
                    Action = RvmBudgetAction.SmoothExit,
                    PreviousTier = prevTier,
                    NextTier = RvmQualityTier.Off,
                    TargetCadenceDivisor = 1,
                    CircuitBroken = true,
                    Reason = LastBreakReason
                };
            }

            // Thermal + platform ceiling cap:
            // PICO Space Pro: MODERATE(2)->Balanced, SEVERE(3)->Eco.
            // Quest 3 / 3S: Nominal->Balanced, MODERATE(2)->Eco, SEVERE(3)->Off (handled above).
            RvmQualityTier thermalCap = RvmMattingRules.MaxTierForPlatformAndThermal(Platform, thermal);
            if (IsHigherTier(CurrentTier, thermalCap))
            {
                CurrentTier = thermalCap;
                ConsecutiveOverBudgetWindows = 0;
                ConsecutiveHealthyWindows = 0;
                SecondsSinceLastStepDown = 0.0;
                return new RvmBudgetDecision
                {
                    Action = RvmBudgetAction.StepDown,
                    PreviousTier = prevTier,
                    NextTier = CurrentTier,
                    TargetCadenceDivisor = RvmMattingRules.CadenceDivisorForTier(CurrentTier),
                    CircuitBroken = false,
                    Reason = thermal >= RvmMattingRules.ThermalSevereCapLevel ? "thermal_severe" : "thermal_moderate"
                };
            }

            double windowSec = window.WindowDurationSeconds > 0f
                ? window.WindowDurationSeconds
                : (window.SampleCount > 0
                    ? (window.SampleCount / 30.0) * RvmMattingRules.CadenceDivisorForTier(CurrentTier)
                    : 0.0);
            if (!double.IsPositiveInfinity(SecondsSinceLastStepDown))
                SecondsSinceLastStepDown += windowSec;

            if (window.SampleCount < RvmMattingRules.MinSamplesPerBudgetWindow)
            {
                return new RvmBudgetDecision
                {
                    Action = RvmBudgetAction.Hold,
                    PreviousTier = prevTier,
                    NextTier = CurrentTier,
                    TargetCadenceDivisor = RvmMattingRules.CadenceDivisorForTier(CurrentTier),
                    CircuitBroken = false,
                    Reason = ""
                };
            }

            float inferBudgetMs = RvmMattingRules.InferBudgetMsForTier(CurrentTier, Platform);
            float maxOverRatio = RvmMattingRules.MaxInferOverrunRatioForTier(CurrentTier);
            float avgMs = RvmMattingRules.ClampFinite(window.AvgInferMs, 0f, 500f, 0f);
            float inferOverRatio = RvmMattingRules.ClampFinite(window.InferOverBudgetRatio, 0f, 1f, 0f);
            float vsyncOverRatio = RvmMattingRules.ClampFinite(window.VsyncOverrunRatio, 0f, 1f, 0f);

            bool overBudget = avgMs > inferBudgetMs
                || inferOverRatio > maxOverRatio
                || vsyncOverRatio > RvmMattingRules.MaxVsyncOverrunRatio;

            if (overBudget)
            {
                ConsecutiveHealthyWindows = 0;
                ConsecutiveOverBudgetWindows++;
                if (ConsecutiveOverBudgetWindows >= RvmMattingRules.ConsecutiveBadWindowsToStepDown)
                {
                    ConsecutiveOverBudgetWindows = 0;
                    RvmQualityTier lower = RvmMattingRules.NextLowerTier(CurrentTier);
                    if (lower == RvmQualityTier.Off)
                    {
                        CurrentTier = RvmQualityTier.Off;
                        CircuitBroken = true;
                        LastBreakReason = vsyncOverRatio > RvmMattingRules.MaxVsyncOverrunRatio
                            ? "vsync_overrun_exit"
                            : "infer_budget_exit";
                        return new RvmBudgetDecision
                        {
                            Action = RvmBudgetAction.SmoothExit,
                            PreviousTier = prevTier,
                            NextTier = RvmQualityTier.Off,
                            TargetCadenceDivisor = 1,
                            CircuitBroken = true,
                            Reason = LastBreakReason
                        };
                    }
                    CurrentTier = lower;
                    SecondsSinceLastStepDown = 0.0;
                    return new RvmBudgetDecision
                    {
                        Action = RvmBudgetAction.StepDown,
                        PreviousTier = prevTier,
                        NextTier = CurrentTier,
                        TargetCadenceDivisor = RvmMattingRules.CadenceDivisorForTier(CurrentTier),
                        CircuitBroken = false,
                        Reason = vsyncOverRatio > RvmMattingRules.MaxVsyncOverrunRatio
                            ? "vsync_overrun_stepdown"
                            : "infer_budget_stepdown"
                    };
                }
                return new RvmBudgetDecision
                {
                    Action = RvmBudgetAction.Hold,
                    PreviousTier = prevTier,
                    NextTier = CurrentTier,
                    TargetCadenceDivisor = RvmMattingRules.CadenceDivisorForTier(CurrentTier),
                    CircuitBroken = false,
                    Reason = "budget_warning"
                };
            }

            ConsecutiveOverBudgetWindows = 0;

            // Hysteretic recovery: only step up one tier when thermal < MODERATE, step-up cooldown
            // (>= 15s since last step-down) has elapsed, and 3 consecutive windows stay comfortably
            // under 68% of the current tier's budget with low VSync overrun.
            RvmQualityTier higher = RvmMattingRules.NextHigherTier(CurrentTier);
            bool cooldownPassed = double.IsPositiveInfinity(SecondsSinceLastStepDown)
                || SecondsSinceLastStepDown >= RvmMattingRules.StepUpCooldownSeconds;
            bool canStepUp = thermal < RvmMattingRules.ThermalModerateCapLevel
                && higher != CurrentTier
                && !IsHigherTier(higher, MaxAllowedTier)
                && !IsHigherTier(higher, thermalCap)
                && avgMs <= inferBudgetMs * RvmMattingRules.RecoveryBudgetFraction
                && vsyncOverRatio <= RvmMattingRules.RecoveryMaxVsyncOverrunRatio;

            if (canStepUp)
            {
                ConsecutiveHealthyWindows++;
                if (cooldownPassed && ConsecutiveHealthyWindows >= RvmMattingRules.ConsecutiveHealthyWindowsToStepUp)
                {
                    ConsecutiveHealthyWindows = 0;
                    CurrentTier = higher;
                    return new RvmBudgetDecision
                    {
                        Action = RvmBudgetAction.StepUp,
                        PreviousTier = prevTier,
                        NextTier = CurrentTier,
                        TargetCadenceDivisor = RvmMattingRules.CadenceDivisorForTier(CurrentTier),
                        CircuitBroken = false,
                        Reason = "budget_recovered"
                    };
                }
            }
            else
            {
                ConsecutiveHealthyWindows = 0;
            }

            return new RvmBudgetDecision
            {
                Action = RvmBudgetAction.Hold,
                PreviousTier = prevTier,
                NextTier = CurrentTier,
                TargetCadenceDivisor = RvmMattingRules.CadenceDivisorForTier(CurrentTier),
                CircuitBroken = false,
                Reason = ""
            };
        }

        static bool IsHigherTier(RvmQualityTier a, RvmQualityTier b)
        {
            // High(1) > Balanced(2) > Eco(3) > Off(0)
            return TierRank(a) > TierRank(b);
        }

        static int TierRank(RvmQualityTier tier)
        {
            switch (tier)
            {
                case RvmQualityTier.High: return 3;
                case RvmQualityTier.Balanced: return 2;
                case RvmQualityTier.Eco: return 1;
                default: return 0;
            }
        }
    }

    public sealed class RvmLifecycleStateMachine
    {
        public RvmMattingState State { get; private set; } = RvmMattingState.Off;
        public RvmQualityTier ActiveTier { get; private set; } = RvmQualityTier.Off;
        public RvmQualityTier NominalTier { get; private set; } = RvmQualityTier.High;
        public float DownloadProgress { get; private set; }
        public string LastReason { get; private set; } = "";

        public bool IsVisuallyActive =>
            State == RvmMattingState.Active ||
            State == RvmMattingState.Degraded ||
            State == RvmMattingState.Exiting;

        public bool IsBusyOrActive => State != RvmMattingState.Off && State != RvmMattingState.Error;

        public RvmMattingState RequestEnable(bool modelAlreadyCached, RvmQualityTier initialTier,
            RvmQualityTier nominalTier = RvmQualityTier.High)
        {
            RvmQualityTier safeNominal = nominalTier == RvmQualityTier.Off ? RvmQualityTier.High : nominalTier;
            RvmQualityTier safeTier = initialTier == RvmQualityTier.Off ? safeNominal : initialTier;
            NominalTier = safeNominal;
            ActiveTier = safeTier;
            LastReason = "";
            if (modelAlreadyCached)
            {
                DownloadProgress = 1f;
                State = RvmMattingState.Loading;
            }
            else
            {
                DownloadProgress = 0f;
                State = RvmMattingState.Downloading;
            }
            return State;
        }

        public RvmMattingState OnDownloadProgress(float progress)
        {
            if (State != RvmMattingState.Downloading) return State;
            DownloadProgress = RvmMattingRules.ClampFinite(progress, 0f, 1f, DownloadProgress);
            return State;
        }

        public RvmMattingState OnDownloadCompleted()
        {
            if (State != RvmMattingState.Downloading) return State;
            DownloadProgress = 1f;
            State = RvmMattingState.Verifying;
            return State;
        }

        public RvmMattingState OnModelVerified()
        {
            if (State != RvmMattingState.Verifying && State != RvmMattingState.Downloading) return State;
            DownloadProgress = 1f;
            State = RvmMattingState.Loading;
            return State;
        }

        public RvmMattingState OnEngineReady(RvmQualityTier tier)
        {
            if (State != RvmMattingState.Loading && State != RvmMattingState.Active && State != RvmMattingState.Degraded)
                return State;
            ActiveTier = tier == RvmQualityTier.Off ? NominalTier : tier;
            State = ActiveTier == NominalTier ? RvmMattingState.Active : RvmMattingState.Degraded;
            LastReason = "";
            return State;
        }

        public RvmMattingState ApplyBudgetDecision(RvmBudgetDecision decision)
        {
            if (State != RvmMattingState.Active && State != RvmMattingState.Degraded)
                return State;
            if (decision.Action == RvmBudgetAction.SmoothExit || decision.CircuitBroken || decision.NextTier == RvmQualityTier.Off)
            {
                State = RvmMattingState.Exiting;
                ActiveTier = RvmQualityTier.Off;
                LastReason = decision.Reason ?? "budget_exit";
                return State;
            }
            if (decision.Action == RvmBudgetAction.StepDown || decision.Action == RvmBudgetAction.StepUp)
            {
                ActiveTier = decision.NextTier;
                State = ActiveTier == NominalTier ? RvmMattingState.Active : RvmMattingState.Degraded;
                LastReason = decision.Reason ?? "";
            }
            return State;
        }

        public RvmMattingState RequestDisable(bool smoothExit, string reason = "")
        {
            LastReason = reason ?? "";
            if (smoothExit && (State == RvmMattingState.Active || State == RvmMattingState.Degraded))
            {
                State = RvmMattingState.Exiting;
                return State;
            }
            State = RvmMattingState.Off;
            ActiveTier = RvmQualityTier.Off;
            return State;
        }

        public RvmMattingState OnSmoothExitFinished()
        {
            if (State == RvmMattingState.Exiting)
            {
                State = RvmMattingState.Off;
                ActiveTier = RvmQualityTier.Off;
            }
            return State;
        }

        public RvmMattingState OnError(string reason)
        {
            State = RvmMattingState.Error;
            ActiveTier = RvmQualityTier.Off;
            LastReason = reason ?? "error";
            return State;
        }

        public RvmMattingState ResetToOff()
        {
            State = RvmMattingState.Off;
            ActiveTier = RvmQualityTier.Off;
            DownloadProgress = 0f;
            LastReason = "";
            return State;
        }
    }

    /// <summary>
    /// Pure Unity-free (.NET Standard 2.1 / C# 9.0) rules for PICO Space Pro on-device
    /// AI portrait matting passthrough (Robust Video Matting / LiteRT):
    /// state transitions, bidirectional mutual exclusions, thermal/latency circuit breaker,
    /// recurrent state reset conditions, A/V sync delay alignment, model validation,
    /// and reference alpha matte curve matching FlatVideo.frag / PicoPanorama.shader.
    /// </summary>
    public static class RvmMattingRules
    {
        public const float ThresholdMin = 0.05f;
        public const float ThresholdMax = 0.85f;
        public const float DefaultThreshold = 0.42f;

        public const float EdgeSoftnessMin = 0.02f;
        public const float EdgeSoftnessMax = 0.45f;
        public const float DefaultEdgeSoftness = 0.16f;

        public const float ForegroundBoostMin = 0.0f;
        public const float ForegroundBoostMax = 1.0f;
        public const float DefaultForegroundBoost = 0.25f;

        // Model integrity bounds (RVM MobileNetV3 FP16 is ~7.5 MB; FP32 ~15 MB)
        public const long MinModelSizeBytes = 1_000_000L;
        public const long MaxModelSizeBytes = 64_000_000L;

        // Thermal thresholds (Android PowerManager.THERMAL_STATUS_*)
        public const int ThermalModerateCapLevel = 2;
        public const int ThermalSevereCapLevel = 3;
        public const int ThermalCriticalExitLevel = 4;

        // Quest 3 / Quest 3S hardware downgrade guards (Adreno 740 tighter thermal & passthrough envelope):
        // Leave scheduling margin below 66.7/100 ms to sample 30/60 fps video at ~15/10 Hz.
        public const int Quest3ThermalModerateCapLevel = 2;
        public const int Quest3ThermalExitLevel = 3;
        public const int Quest3BalancedMinInferIntervalMs = 60;
        public const int Quest3EcoMinInferIntervalMs = 90;
        public const float Quest3BalancedInferBudgetMs = 42.0f;
        public const float Quest3EcoInferBudgetMs = 58.0f;

        // Per-frame inference & XR compositor budget thresholds (B3110 90Hz target)
        public const int BudgetWindowSamples = 30;
        public const int MinSamplesPerBudgetWindow = 10;
        public const float ColdOutlierClampMs = 60.0f;
        public const float HighTierInferBudgetMs = 22.0f;
        public const float BalancedTierInferBudgetMs = 28.0f;
        public const float EcoTierInferBudgetMs = 36.0f;
        public const float HighTierMaxOverrunRatio = 0.30f;
        public const float BalancedTierMaxOverrunRatio = 0.32f;
        public const float EcoTierMaxOverrunRatio = 0.38f;
        public const float MaxVsyncOverrunRatio = 0.30f;
        public const int ConsecutiveBadWindowsToStepDown = 2;
        public const int ConsecutiveHealthyWindowsToStepUp = 3;
        public const double StepUpCooldownSeconds = 15.0;
        public const float CatastrophicSingleInferMs = 120.0f;
        public const int ConsecutiveCatastrophicLimit = 3;
        public const int InferStallTimeoutMs = 1200;
        public const float RecoveryBudgetFraction = 0.68f;
        public const float RecoveryMaxVsyncOverrunRatio = 0.08f;
        public const int SmoothExitDurationMs = 220;

        // Temporal recurrent state & A/V sync alignment constants
        public const long BackwardSeekResetMs = -40L;
        public const long ForwardDiscontinuityResetMs = 350L;
        public const long MaxMaskPtsSkewUs = 120_000L;
        public const int MinAudioSyncDelayMs = 0;
        public const int MaxAudioSyncDelayMs = 180;
        public const int AudioSyncDelayDeadbandMs = 4;
        public const int DefaultBaseRingLeadMs = 38;
        public const int MaskPipelineHeadroomMs = 14;

        // Inference resolutions per tier (static 512x288 model tensor; Balanced/Eco reduce cadence, not pixels)
        public const int HighInferWidth = 512;
        public const int HighInferHeight = 288;
        public const int BalancedInferWidth = 512;
        public const int BalancedInferHeight = 288;
        public const int EcoInferWidth = 512;
        public const int EcoInferHeight = 288;

        public static float ClampThreshold(float value)
        {
            return ClampFinite(value, ThresholdMin, ThresholdMax, DefaultThreshold);
        }

        public static float ClampEdgeSoftness(float value)
        {
            return ClampFinite(value, EdgeSoftnessMin, EdgeSoftnessMax, DefaultEdgeSoftness);
        }

        public static float ClampForegroundBoost(float value)
        {
            return ClampFinite(value, ForegroundBoostMin, ForegroundBoostMax, DefaultForegroundBoost);
        }

        public static bool IsPlatformSupported(HeadsetPlatformId platform)
        {
            return platform == HeadsetPlatformId.PicoSpacePro
                || platform == HeadsetPlatformId.Quest3
                || platform == HeadsetPlatformId.Quest3S;
        }

        public static RvmQualityTier MaxAllowedTierForPlatform(HeadsetPlatformId platform)
        {
            switch (platform)
            {
                case HeadsetPlatformId.PicoSpacePro: return RvmQualityTier.High;
                case HeadsetPlatformId.Quest3:
                case HeadsetPlatformId.Quest3S: return RvmQualityTier.Balanced;
                default: return RvmQualityTier.Off;
            }
        }

        public static int ThermalExitLevelForPlatform(HeadsetPlatformId platform)
        {
            switch (platform)
            {
                case HeadsetPlatformId.PicoSpacePro: return ThermalCriticalExitLevel;
                case HeadsetPlatformId.Quest3:
                case HeadsetPlatformId.Quest3S: return Quest3ThermalExitLevel;
                default: return 0;
            }
        }

        public static RvmQualityTier MaxTierForPlatformAndThermal(HeadsetPlatformId platform, int thermalStatus)
        {
            if (platform == HeadsetPlatformId.PicoSpacePro)
                return MaxTierForThermalStatus(thermalStatus);
            if (platform == HeadsetPlatformId.Quest3 || platform == HeadsetPlatformId.Quest3S)
            {
                if (thermalStatus >= Quest3ThermalExitLevel) return RvmQualityTier.Off;
                if (thermalStatus >= Quest3ThermalModerateCapLevel) return RvmQualityTier.Eco;
                return RvmQualityTier.Balanced;
            }
            return RvmQualityTier.Off;
        }

        public static int MinInferIntervalMsForPlatformAndTier(HeadsetPlatformId platform, RvmQualityTier tier)
        {
            if (platform != HeadsetPlatformId.Quest3 && platform != HeadsetPlatformId.Quest3S)
                return 0;
            switch (tier)
            {
                case RvmQualityTier.High:
                case RvmQualityTier.Balanced:
                    return Quest3BalancedMinInferIntervalMs;
                case RvmQualityTier.Eco:
                    return Quest3EcoMinInferIntervalMs;
                default:
                    return 0;
            }
        }

        public static RvmQualityTier MaxTierForThermalStatus(int thermalStatus)
        {
            if (thermalStatus >= ThermalCriticalExitLevel) return RvmQualityTier.Off;
            if (thermalStatus >= ThermalSevereCapLevel) return RvmQualityTier.Eco;
            if (thermalStatus >= ThermalModerateCapLevel) return RvmQualityTier.Balanced;
            return RvmQualityTier.High;
        }

        public static RvmQualityTier NextLowerTier(RvmQualityTier tier)
        {
            switch (tier)
            {
                case RvmQualityTier.High: return RvmQualityTier.Balanced;
                case RvmQualityTier.Balanced: return RvmQualityTier.Eco;
                default: return RvmQualityTier.Off;
            }
        }

        public static RvmQualityTier NextHigherTier(RvmQualityTier tier)
        {
            switch (tier)
            {
                case RvmQualityTier.Eco: return RvmQualityTier.Balanced;
                case RvmQualityTier.Balanced: return RvmQualityTier.High;
                default: return tier;
            }
        }

        public static float InferBudgetMsForTier(RvmQualityTier tier, HeadsetPlatformId platform)
        {
            bool questCpu = platform == HeadsetPlatformId.Quest3 || platform == HeadsetPlatformId.Quest3S;
            switch (tier)
            {
                case RvmQualityTier.High: return HighTierInferBudgetMs;
                case RvmQualityTier.Balanced: return questCpu ? Quest3BalancedInferBudgetMs : BalancedTierInferBudgetMs;
                case RvmQualityTier.Eco: return questCpu ? Quest3EcoInferBudgetMs : EcoTierInferBudgetMs;
                default: return HighTierInferBudgetMs;
            }
        }

        public static float MaxInferOverrunRatioForTier(RvmQualityTier tier)
        {
            switch (tier)
            {
                case RvmQualityTier.High: return HighTierMaxOverrunRatio;
                case RvmQualityTier.Balanced: return BalancedTierMaxOverrunRatio;
                case RvmQualityTier.Eco: return EcoTierMaxOverrunRatio;
                default: return HighTierMaxOverrunRatio;
            }
        }

        public static int CadenceDivisorForTier(RvmQualityTier tier)
        {
            switch (tier)
            {
                case RvmQualityTier.Balanced: return 2;
                case RvmQualityTier.Eco: return 3;
                default: return 1;
            }
        }

        public static void ComputeInferenceDimensions(
            int sourceWidth,
            int sourceHeight,
            int stereoLayout,
            RvmQualityTier tier,
            out int inferWidth,
            out int inferHeight)
        {
            int baseW;
            int baseH;
            switch (tier)
            {
                case RvmQualityTier.Balanced:
                    baseW = BalancedInferWidth;
                    baseH = BalancedInferHeight;
                    break;
                case RvmQualityTier.Eco:
                    baseW = EcoInferWidth;
                    baseH = EcoInferHeight;
                    break;
                default:
                    baseW = HighInferWidth;
                    baseH = HighInferHeight;
                    break;
            }

            // VR180/flat SBS keeps landscape orientation so both left/right eyes fit cleanly side-by-side.
            bool portrait = stereoLayout == 0 && sourceWidth > 0 && sourceHeight > sourceWidth;
            if (portrait)
            {
                inferWidth = baseH & ~1;
                inferHeight = baseW & ~1;
            }
            else
            {
                inferWidth = baseW & ~1;
                inferHeight = baseH & ~1;
            }
        }

        public static RvmEligibilityResult EvaluateEligibility(RvmEligibilityInput input)
        {
            if (!IsPlatformSupported(input.Platform))
            {
                return new RvmEligibilityResult
                {
                    Allowed = false,
                    BlockReason = "AI 人像抠像透视需要 Quest 3 / 3S 或更高算力设备"
                };
            }
            if (input.IsEmulator)
            {
                return new RvmEligibilityResult
                {
                    Allowed = false,
                    BlockReason = "模拟器不支持端侧 AI 人像抠像"
                };
            }
            if (input.ProjectionAlphaRejected)
            {
                return new RvmEligibilityResult
                {
                    Allowed = false,
                    BlockReason = "当前环境不支持抠像透视层"
                };
            }
            if (input.IsDolbyVisionProfile5)
            {
                return new RvmEligibilityResult
                {
                    Allowed = false,
                    BlockReason = "杜比视界 Profile 5 暂不支持 AI 人像抠像"
                };
            }
            int thermalExit = ThermalExitLevelForPlatform(input.Platform);
            if (input.ThermalStatus >= thermalExit)
            {
                return new RvmEligibilityResult
                {
                    Allowed = false,
                    BlockReason = "设备温度过高，暂不可开启 AI 人像抠像"
                };
            }
            if (input.ProjectionMode == 2)
            {
                return new RvmEligibilityResult
                {
                    Allowed = false,
                    BlockReason = "VR360 全景暂不支持 AI 人像破屏透视"
                };
            }
            if (input.ProjectionMode == 1 && !input.Vr180PopOutEnabled)
            {
                return new RvmEligibilityResult
                {
                    Allowed = false,
                    BlockReason = "当前配置未开启 VR180 人像破屏透视"
                };
            }
            if (input.HasVideoFrame && (input.SourceWidth < 64 || input.SourceHeight < 64))
            {
                return new RvmEligibilityResult
                {
                    Allowed = false,
                    BlockReason = "视频分辨率过低，无法运行人像抠像"
                };
            }

            RvmQualityTier initialTier = MaxTierForPlatformAndThermal(input.Platform, input.ThermalStatus);
            if (initialTier == RvmQualityTier.Off)
            {
                return new RvmEligibilityResult
                {
                    Allowed = false,
                    BlockReason = "设备温度过高，暂不可开启 AI 人像抠像"
                };
            }

            return new RvmEligibilityResult
            {
                Allowed = true,
                BlockReason = "",
                UsesPanoramaRoute = input.ProjectionMode == 1,
                InitialTier = initialTier
            };
        }

        // ==================== Bidirectional Mutual Exclusions ====================

        public static bool CanEnableOnDevice3D(bool rvmActiveOrBusy)
        {
            return !rvmActiveOrBusy;
        }

        public static bool CanEnableOnDevice3D(ChromaKeyMode chromaMode, bool rvmActiveOrBusy)
        {
            return ChromaKeyRules.CanEnableOnDevice3D(chromaMode) && !rvmActiveOrBusy;
        }

        public static bool CanEnableRoomForegroundOcclusion(bool chromaActive, bool rvmActive)
        {
            return !chromaActive && !rvmActive;
        }

        public static RvmWarmupCancelAction EvaluateOnDevice3DWarmup(
            bool isWarmupPending,
            bool isOnDevice3DActive,
            bool isOnDevice3DRequested,
            ChromaKeyMode chromaMode,
            bool rvmActiveOrBusy)
        {
            if (!isWarmupPending) return RvmWarmupCancelAction.KeepWaiting;
            if (!CanEnableOnDevice3D(chromaMode, rvmActiveOrBusy)) return RvmWarmupCancelAction.CancelledByConflict;
            if (isOnDevice3DActive) return RvmWarmupCancelAction.Completed;
            if (!isOnDevice3DRequested) return RvmWarmupCancelAction.Failed;
            return RvmWarmupCancelAction.KeepWaiting;
        }

        public static RvmExclusionPlan ResolveOnEnableRvm(RvmActiveFeatures current)
        {
            return new RvmExclusionPlan
            {
                DisableRvm = false,
                DisableChromaKey = current.ChromaMode != ChromaKeyMode.Off,
                AbortOnDevice3D = current.OnDevice3DActiveOrRequested || current.PicoMono2StereoActive || current.ZipDepthActive,
                PauseVfiAndEnhance = current.VfiActive,
                SuppressRoomOcclusion = current.RoomForegroundOcclusionEnabled,
                SuppressWindowPassthrough = current.WindowPassthroughVisible,
                Reason = "rvm_enabled"
            };
        }

        public static RvmExclusionPlan ResolveOnEnableChromaKey(RvmActiveFeatures current, ChromaKeyMode requestedChroma)
        {
            bool turningOn = ChromaKeyRules.SanitizeMode((int)requestedChroma) != ChromaKeyMode.Off;
            return new RvmExclusionPlan
            {
                DisableRvm = turningOn && current.RvmActive,
                DisableChromaKey = false,
                AbortOnDevice3D = turningOn && (current.OnDevice3DActiveOrRequested || current.PicoMono2StereoActive || current.ZipDepthActive),
                PauseVfiAndEnhance = turningOn && current.VfiActive,
                SuppressRoomOcclusion = turningOn && current.RoomForegroundOcclusionEnabled,
                SuppressWindowPassthrough = turningOn && current.WindowPassthroughVisible,
                Reason = turningOn ? "chroma_key_enabled" : ""
            };
        }

        public static RvmExclusionPlan ResolveOnEnableOnDevice3D(RvmActiveFeatures current)
        {
            return new RvmExclusionPlan
            {
                DisableRvm = current.RvmActive,
                DisableChromaKey = current.ChromaMode != ChromaKeyMode.Off,
                AbortOnDevice3D = false,
                PauseVfiAndEnhance = false,
                SuppressRoomOcclusion = false,
                SuppressWindowPassthrough = false,
                Reason = "on_device_3d_enabled"
            };
        }

        public static RvmExclusionPlan ResolveOnEnableRoomOcclusion(RvmActiveFeatures current)
        {
            return new RvmExclusionPlan
            {
                DisableRvm = current.RvmActive,
                DisableChromaKey = current.ChromaMode != ChromaKeyMode.Off,
                AbortOnDevice3D = false,
                PauseVfiAndEnhance = false,
                SuppressRoomOcclusion = false,
                SuppressWindowPassthrough = false,
                Reason = "room_occlusion_enabled"
            };
        }

        // ==================== Recurrent State & Latency Alignment ====================

        public static bool ShouldResetRecurrentState(
            int prevGeneration,
            int newGeneration,
            long prevPtsMs,
            long newPtsMs,
            string prevSourceId,
            string newSourceId,
            RvmQualityTier prevTier,
            RvmQualityTier newTier,
            int prevProjectionMode,
            int newProjectionMode)
        {
            if (prevGeneration != newGeneration) return true;
            if (!string.Equals(prevSourceId ?? "", newSourceId ?? "", StringComparison.Ordinal)) return true;
            if (prevTier != newTier) return true;
            if (prevProjectionMode != newProjectionMode) return true;
            if (prevPtsMs >= 0L && newPtsMs >= 0L)
            {
                long deltaMs = newPtsMs - prevPtsMs;
                if (deltaMs < BackwardSeekResetMs || deltaMs > ForwardDiscontinuityResetMs)
                    return true;
            }
            return false;
        }

        public static int ComputeAudioSyncDelayMs(
            int ringLeadMs,
            float smoothedInferMs,
            bool rvmActive,
            bool rvmExiting)
        {
            if (!rvmActive && !rvmExiting) return 0;
            int safeLead = ringLeadMs > 0 ? ringLeadMs : DefaultBaseRingLeadMs;
            float infer = ClampFinite(smoothedInferMs, 0f, 140f, 16f);
            int inferBudgetLead = (int)Math.Round(infer) + MaskPipelineHeadroomMs;
            int target = Math.Max(safeLead, inferBudgetLead);
            if (target < MinAudioSyncDelayMs) return MinAudioSyncDelayMs;
            if (target > MaxAudioSyncDelayMs) return MaxAudioSyncDelayMs;
            return target;
        }

        public static bool ShouldUpdateAudioSyncDelay(int currentlyAppliedMs, int targetDelayMs)
        {
            if (targetDelayMs == 0 && currentlyAppliedMs != 0) return true;
            return Math.Abs(targetDelayMs - currentlyAppliedMs) >= AudioSyncDelayDeadbandMs;
        }

        public static int SelectMatchedMaskSlot(
            RvmMaskSlotMeta[] slots,
            long displayPtsUs,
            int expectedGeneration,
            long maxSkewUs = MaxMaskPtsSkewUs)
        {
            if (slots == null || slots.Length == 0) return -1;
            long tolerance = maxSkewUs > 0L ? maxSkewUs : MaxMaskPtsSkewUs;
            int bestIdx = -1;
            long bestDiff = long.MaxValue;
            long bestSeq = long.MinValue;

            for (int i = 0; i < slots.Length; i++)
            {
                RvmMaskSlotMeta s = slots[i];
                if (!s.Valid || s.Generation != expectedGeneration) continue;
                long diff = displayPtsUs >= 0L && s.PtsUs >= 0L
                    ? Math.Abs(s.PtsUs - displayPtsUs)
                    : 0L;
                if (diff > tolerance) continue;
                if (diff < bestDiff || (diff == bestDiff && s.FrameSeq > bestSeq))
                {
                    bestDiff = diff;
                    bestSeq = s.FrameSeq;
                    bestIdx = i;
                }
            }
            return bestIdx;
        }

        // ==================== Model Manifest & Integrity Validation ====================

        public static bool IsSafeModelFileName(string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName)) return false;
            string trimmed = fileName.Trim();
            if (trimmed.Length > 128) return false;
            if (!trimmed.EndsWith(".tflite", StringComparison.OrdinalIgnoreCase)) return false;
            for (int i = 0; i < trimmed.Length; i++)
            {
                char c = trimmed[i];
                bool ok = (c >= 'a' && c <= 'z')
                    || (c >= 'A' && c <= 'Z')
                    || (c >= '0' && c <= '9')
                    || c == '.' || c == '_' || c == '-';
                if (!ok) return false;
            }
            if (trimmed.Contains("..")) return false;
            return true;
        }

        public static bool IsAllowedDownloadUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            string trimmed = url.Trim();
            if (trimmed.Length > 1024) return false;
            for (int i = 0; i < trimmed.Length; i++)
            {
                if (trimmed[i] < 0x20 || trimmed[i] == 0x7F) return false;
            }
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri parsed)) return false;
            if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                return false;
            return !string.IsNullOrEmpty(parsed.Host);
        }

        public static bool IsValidSha256Hex(string hex)
        {
            if (string.IsNullOrEmpty(hex) || hex.Length != 64) return false;
            for (int i = 0; i < 64; i++)
            {
                char c = hex[i];
                bool isHex = (c >= '0' && c <= '9')
                    || (c >= 'a' && c <= 'f')
                    || (c >= 'A' && c <= 'F');
                if (!isHex) return false;
            }
            return true;
        }

        public static bool HasValidTfliteMagic(byte[] headerBytes)
        {
            // FlatBuffers file identifier for TFLite v3 models sits at bytes [4..7] = "TFL3".
            if (headerBytes == null || headerBytes.Length < 8) return false;
            return headerBytes[4] == (byte)'T'
                && headerBytes[5] == (byte)'F'
                && headerBytes[6] == (byte)'L'
                && headerBytes[7] == (byte)'3';
        }

        public static RvmModelValidationResult ValidateModelFileMetadata(
            RvmModelManifest manifest,
            bool fileExists,
            long fileSizeBytes,
            byte[] headerBytes,
            string actualSha256Hex,
            bool requirePinnedSha256 = false)
        {
            if (!IsSafeModelFileName(manifest.FileName))
                return RvmModelValidationResult.UnsafePath;
            if (!string.IsNullOrEmpty(manifest.PrimaryUrl) && !IsAllowedDownloadUrl(manifest.PrimaryUrl))
                return RvmModelValidationResult.UnsafeUrl;
            if (!string.IsNullOrEmpty(manifest.MirrorUrl) && !IsAllowedDownloadUrl(manifest.MirrorUrl))
                return RvmModelValidationResult.UnsafeUrl;
            if (!fileExists)
                return RvmModelValidationResult.Missing;

            long minBytes = manifest.MinSizeBytes > 0L ? manifest.MinSizeBytes : MinModelSizeBytes;
            long maxBytes = manifest.MaxSizeBytes >= minBytes ? manifest.MaxSizeBytes : MaxModelSizeBytes;
            if (fileSizeBytes < minBytes || fileSizeBytes > maxBytes)
                return RvmModelValidationResult.SizeOutOfRange;

            if (!HasValidTfliteMagic(headerBytes))
                return RvmModelValidationResult.InvalidMagic;

            if (requirePinnedSha256 && string.IsNullOrEmpty(manifest.ExpectedSha256))
                return RvmModelValidationResult.Sha256Mismatch;

            if (!string.IsNullOrEmpty(manifest.ExpectedSha256))
            {
                if (!IsValidSha256Hex(manifest.ExpectedSha256) || !IsValidSha256Hex(actualSha256Hex))
                    return RvmModelValidationResult.Sha256Mismatch;
                if (!string.Equals(manifest.ExpectedSha256, actualSha256Hex, StringComparison.OrdinalIgnoreCase))
                    return RvmModelValidationResult.Sha256Mismatch;
            }

            return RvmModelValidationResult.Valid;
        }

        // ==================== Reference Alpha Curve (matches FlatVideo.frag / PicoPanorama.shader) ====================

        /// <summary>
        /// Evaluates the exact foreground portrait alpha curve shared by FlatVideo.frag (#ifdef ABPLAYER_ENABLE_RVM)
        /// and PicoPanorama.shader (#ifdef ABPLAYER_PANO_RVM).
        /// </summary>
        public static float EvaluateAlphaMaskPixel(
            float rawMaskAlpha,
            float threshold,
            float edgeSoftness,
            float foregroundBoost,
            float mixWeight)
        {
            float m = ClampFinite(rawMaskAlpha, 0f, 1f, 1f);
            float thr = ClampThreshold(threshold);
            float soft = ClampEdgeSoftness(edgeSoftness);
            float boost = ClampForegroundBoost(foregroundBoost);
            float mix = ClampFinite(mixWeight, 0f, 1f, 0f);
            if (mix <= 0.0005f) return 1f;

            float lo = ClampFinite(thr - soft, 0f, 0.98f, 0f);
            float hi = ClampFinite(thr + soft, lo + 0.01f, 1f, 1f);
            float matte = Smoothstep(lo, hi, m);
            if (boost > 0.001f)
            {
                float power = 1f - 0.55f * boost;
                matte = matte <= 0f ? 0f : (matte >= 1f ? 1f : (float)Math.Pow(matte, power));
            }
            return ClampFinite(1f + (matte - 1f) * mix, 0f, 1f, 1f);
        }

        public static string StateLabel(RvmMattingState state, RvmQualityTier tier, float downloadProgress)
        {
            switch (state)
            {
                case RvmMattingState.Downloading:
                    int pct = (int)Math.Round(ClampFinite(downloadProgress, 0f, 1f, 0f) * 100f);
                    return $"下载模型 {pct}%";
                case RvmMattingState.Verifying:
                    return "校验模型中";
                case RvmMattingState.Loading:
                    return "加载抠像模型";
                case RvmMattingState.Active:
                    return "AI 人像抠像";
                case RvmMattingState.Degraded:
                    return tier == RvmQualityTier.Eco ? "AI 抠像 (节能档)" : "AI 抠像 (平衡档)";
                case RvmMattingState.Exiting:
                    return "平滑退出中";
                case RvmMattingState.Error:
                    return "AI 抠像异常";
                default:
                    return "关闭";
            }
        }

        public static float ClampFinite(float value, float min, float max, float fallback)
        {
            if (float.IsNaN(value) || float.IsInfinity(value)) return fallback;
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        static float Smoothstep(float edge0, float edge1, float x)
        {
            float span = edge1 - edge0;
            if (span <= 1e-6f) return x < edge0 ? 0f : 1f;
            float t = ClampFinite((x - edge0) / span, 0f, 1f, 0f);
            return t * t * (3f - 2f * t);
        }
    }
}
