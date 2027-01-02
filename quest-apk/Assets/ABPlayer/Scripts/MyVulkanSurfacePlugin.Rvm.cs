using System;
using System.Globalization;
using UnityEngine;

namespace ABPlayer
{
    /// <summary>
    /// Partial extension on MyVulkanSurfacePlugin managing PICO Space Pro on-device AI portrait
    /// matting passthrough (Robust Video Matting / LiteRT) for flat and VR180 playback, with
    /// bidirectional mutual exclusion against ChromaKey, B3110 Mono2Stereo / ZipDepth 3D, VFI,
    /// and Room Foreground Occlusion.
    /// </summary>
    public partial class MyVulkanSurfacePlugin
    {
        const string RvmThresholdPrefsKey = "ABPlayer.Rvm.Threshold";
        const string RvmEdgeSoftnessPrefsKey = "ABPlayer.Rvm.EdgeSoftness";
        const string RvmForegroundBoostPrefsKey = "ABPlayer.Rvm.ForegroundBoost";
        const string RvmVr180PrefsKey = "ABPlayer.Rvm.Vr180PopOut";

        public RvmMattingConfig RvmMatting { get; private set; } = RvmMattingConfig.Defaults;
        public RvmMattingState RvmState { get; private set; } = RvmMattingState.Off;
        public RvmQualityTier RvmQualityTier { get; private set; } = RvmQualityTier.Off;
        public float RvmDownloadProgress { get; private set; } = 0f;
        public string RvmBackendName { get; private set; } = "None";
        public float RvmLastInferenceMs { get; private set; } = 0f;
        public int RvmAudioSyncDelayMs { get; private set; } = 0;
        public string RvmStatusDetail { get; private set; } = "";

        public bool IsRvmMattingActive =>
            RvmState == RvmMattingState.Active ||
            RvmState == RvmMattingState.Degraded ||
            RvmState == RvmMattingState.Exiting;

        public bool IsRvmMattingBusyOrActive =>
            RvmMatting.Enabled ||
            RvmState == RvmMattingState.Downloading ||
            RvmState == RvmMattingState.Verifying ||
            RvmState == RvmMattingState.Loading ||
            RvmState == RvmMattingState.Active ||
            RvmState == RvmMattingState.Degraded ||
            RvmState == RvmMattingState.Exiting;

        /// <summary>
        /// True whenever any portrait/keying passthrough mode (ChromaKey or AI RVM) requires
        /// PICO Video SeeThrough visibility and alpha compositing.
        /// </summary>
        public bool IsPortraitPassthroughActive => IsChromaKeyActive || IsRvmMattingActive;

        public event Action RvmMattingChanged;
        public event Action RvmTelemetryChanged;

        const double RvmExitSafetyTimeoutSeconds = 0.55;

        bool rvmTuningLoaded;
        string rvmModelUrlOverride = "";
        string rvmModelSha256Override = "";
        float rvmPanoMixRaw = 0f;
        double rvmExitDeadline = double.PositiveInfinity;
        RvmPendingChroma rvmPendingChroma;
        int rvmConfigEpoch;

        bool SendRvmConfig(bool enabled, bool immediateExit)
        {
            return CallPlayerApi("SetRvmMattingConfig", enabled, immediateExit,
                RvmMatting.Threshold, RvmMatting.EdgeSoftness, RvmMatting.ForegroundBoost,
                RvmMatting.Vr180PopOutEnabled, enabled ? rvmModelUrlOverride ?? "" : "",
                enabled ? rvmModelSha256Override ?? "" : "", ++rvmConfigEpoch);
        }

        void ResolveRvmChroma(string detail, bool maskReady = false)
        {
            var restore = rvmPendingChroma.Resolve(RvmState, detail, maskReady,
                currentTrackedContentId, currentTrackedPlaySessionId, CurrentChromaKeyMode);
            if (restore != ChromaKeyMode.Off) SetChromaKeyMode(restore, persist: false);
        }

        internal void LoadRvmMattingPrefs()
        {
            if (rvmTuningLoaded) return;
            rvmTuningLoaded = true;
            float thr = RvmMattingRules.ClampThreshold(PlayerPrefs.GetFloat(RvmThresholdPrefsKey, RvmMattingRules.DefaultThreshold));
            float soft = RvmMattingRules.ClampEdgeSoftness(PlayerPrefs.GetFloat(RvmEdgeSoftnessPrefsKey, RvmMattingRules.DefaultEdgeSoftness));
            float boost = RvmMattingRules.ClampForegroundBoost(PlayerPrefs.GetFloat(RvmForegroundBoostPrefsKey, RvmMattingRules.DefaultForegroundBoost));
            bool vr180 = PlayerPrefs.GetInt(RvmVr180PrefsKey, 1) != 0;
            // Always start disabled on cold launch so heavy AI matting is strictly opt-in.
            RvmMatting = new RvmMattingConfig(false, thr, soft, boost, vr180);
        }

        internal void SyncRvmMattingNative()
        {
            LoadRvmMattingPrefs();
#if ABPLAYER_PICO
            if (!IsAndroidPlayer) return;
            SendRvmConfig(RvmMatting.Enabled, false);
#endif
        }

        public bool SetRvmModelManifestOverride(string url, string sha256)
        {
            if (!string.IsNullOrEmpty(url) && !RvmMattingRules.IsAllowedDownloadUrl(url))
                return false;
            if (!string.IsNullOrEmpty(sha256) && !RvmMattingRules.IsValidSha256Hex(sha256))
                return false;
            rvmModelUrlOverride = (url ?? "").Trim();
            rvmModelSha256Override = (sha256 ?? "").Trim();
            return true;
        }

        public RvmEligibilityResult EvaluateRvmEligibility()
        {
            LoadRvmMattingPrefs();
            int projMode = Projection == VideoProjection.Equirect360 ? 2
                : (Projection == VideoProjection.Equirect180 ? 1 : 0);
            int thermal = ResolutionManager.Instance ? ResolutionManager.Instance.OsThermalStatus : 0;
#if ABPLAYER_PICO
            bool isPico = true;
            HeadsetPlatformId platform = IsAndroidPlayer ? PicoDevice.Platform : HeadsetPlatformId.PicoSpacePro;
            bool isEmu = IsAndroidPlayer && IsPicoEmulator();
            bool alphaRej = PicoRoomFeature.IsVideoAlphaRejected;
#else
            bool isPico = false;
            HeadsetPlatformId platform = HeadsetPlatformId.Quest3;
            bool isEmu = false;
            bool alphaRej = false;
#endif
            return RvmMattingRules.EvaluateEligibility(new RvmEligibilityInput
            {
                Platform = platform,
                IsPicoRuntime = isPico,
                IsEmulator = isEmu,
                ProjectionMode = projMode,
                Vr180PopOutEnabled = RvmMatting.Vr180PopOutEnabled,
                SourceWidth = ActiveVideoWidth,
                SourceHeight = ActiveVideoHeight,
                HasVideoFrame = HasFrame,
                ProjectionAlphaRejected = alphaRej,
                IsDolbyVisionProfile5 = IsDv5Active,
                ThermalStatus = thermal
            });
        }

        public bool ToggleRvmMatting(out string feedback)
        {
            bool target = !IsRvmMattingBusyOrActive;
            bool ok = SetRvmMattingEnabled(target, out string blockReason);
            if (!ok)
            {
                feedback = string.IsNullOrEmpty(blockReason) ? "当前不可开启 AI 人像抠像" : blockReason;
                return false;
            }
            feedback = target
                ? (Projection == VideoProjection.Equirect180 ? "AI 人像抠像：正在启动 VR180 破屏透视" : "AI 人像抠像：正在启动")
                : "AI 人像抠像：已关闭";
            return true;
        }

        public bool SetRvmMattingEnabled(bool enabled, out string blockReason)
        {
            LoadRvmMattingPrefs();
            blockReason = "";
            if (enabled)
            {
                if (IsDv5Active)
                {
                    blockReason = "杜比视界 Profile 5 暂不支持 AI 人像抠像";
                    return false;
                }
                RvmEligibilityResult elig = EvaluateRvmEligibility();
                if (!elig.Allowed)
                {
                    blockReason = elig.BlockReason;
                    return false;
                }

                // Enforce bidirectional mutual exclusion before starting RVM
                var plan = RvmMattingRules.ResolveOnEnableRvm(new RvmActiveFeatures
                {
                    RvmActive = IsRvmMattingBusyOrActive,
                    ChromaMode = CurrentChromaKeyMode,
                    OnDevice3DActiveOrRequested = onDevice3DRequested || OnDevice3DActive || onDevice3DExiting,
                    PicoMono2StereoActive = IsPicoMono2StereoActive,
                    ZipDepthActive = OnDevice3DActive && !IsPicoMono2StereoActive,
                    VfiActive = VideoEnhanceController.Instance != null
                        && VideoEnhanceController.Instance.CurrentDecision != null
                        && VideoEnhanceController.Instance.CurrentDecision.OnDeviceVfi != OnDeviceVfiMode.Off,
                    RoomForegroundOcclusionEnabled = EnvironmentScreenHole.OcclusionEnabled,
                    WindowPassthroughVisible = WindowPassthroughController.IsWindowVisible
                });

                rvmPendingChroma = new RvmPendingChroma
                {
                    Mode = plan.DisableChromaKey ? CurrentChromaKeyMode : ChromaKeyMode.Off,
                    Content = currentTrackedContentId,
                    Session = currentTrackedPlaySessionId
                };
                if (plan.DisableChromaKey)
                    SetChromaKeyMode(ChromaKeyMode.Off, persist: false);
                if (plan.AbortOnDevice3D)
                    ForceAbortOnDevice3D();

                RvmMatting = new RvmMattingConfig(true, RvmMatting.Threshold, RvmMatting.EdgeSoftness,
                    RvmMatting.ForegroundBoost, RvmMatting.Vr180PopOutEnabled);
                RvmQualityTier = elig.InitialTier;
                RvmState = RvmMattingState.Loading;
                RvmStatusDetail = "";
                rvmExitDeadline = double.PositiveInfinity;
#if ABPLAYER_PICO
                if (IsAndroidPlayer)
                {
                    if (!SendRvmConfig(true, false))
                    {
                        RvmMatting = new RvmMattingConfig(false, RvmMatting.Threshold, RvmMatting.EdgeSoftness,
                            RvmMatting.ForegroundBoost, RvmMatting.Vr180PopOutEnabled);
                        RvmState = RvmMattingState.Off;
                        RvmQualityTier = RvmQualityTier.Off;
                        rvmPanoMixRaw = 0f;
                        ResolveRvmChroma("bridge_unavailable");
                        blockReason = "原生人像抠像桥接不可用";
                        return false;
                    }
                }
                else
                {
                    RvmState = RvmMattingState.Active;
                    rvmPanoMixRaw = 1f;
                }
                ReevaluatePicoHdrRoute(triggerSurfaceRebuild: true);
#endif
                RvmMattingChanged?.Invoke();
                FormatChanged?.Invoke();
                return true;
            }

            bool wasActive = IsRvmMattingBusyOrActive || RvmState == RvmMattingState.Error;
            rvmPendingChroma = default;
            RvmMatting = new RvmMattingConfig(false, RvmMatting.Threshold, RvmMatting.EdgeSoftness,
                RvmMatting.ForegroundBoost, RvmMatting.Vr180PopOutEnabled);
            if (RvmState == RvmMattingState.Active || RvmState == RvmMattingState.Degraded)
            {
                RvmState = RvmMattingState.Exiting;
                rvmExitDeadline = Time.realtimeSinceStartupAsDouble + RvmExitSafetyTimeoutSeconds;
            }
            else
            {
                RvmState = RvmMattingState.Off;
                RvmQualityTier = RvmQualityTier.Off;
                RvmAudioSyncDelayMs = 0;
                rvmPanoMixRaw = 0f;
                rvmExitDeadline = double.PositiveInfinity;
            }
#if ABPLAYER_PICO
            if (IsAndroidPlayer)
            {
                if (!SendRvmConfig(false, false))
                {
                    RvmState = RvmMattingState.Off;
                    RvmQualityTier = RvmQualityTier.Off;
                    RvmAudioSyncDelayMs = 0;
                    rvmPanoMixRaw = 0f;
                    rvmExitDeadline = double.PositiveInfinity;
                }
            }
            else
            {
                RvmState = RvmMattingState.Off;
                RvmQualityTier = RvmQualityTier.Off;
                rvmPanoMixRaw = 0f;
                rvmExitDeadline = double.PositiveInfinity;
            }
            if (wasActive)
                ReevaluatePicoHdrRoute(triggerSurfaceRebuild: true);
#endif
            if (wasActive)
            {
                RvmMattingChanged?.Invoke();
                FormatChanged?.Invoke();
            }
            return true;
        }

        internal void ForceAbortRvmMatting(string reason = "")
        {
            bool wasBusy = IsRvmMattingBusyOrActive || RvmState == RvmMattingState.Error;
            if (!wasBusy) return;
            RvmMatting = new RvmMattingConfig(false, RvmMatting.Threshold, RvmMatting.EdgeSoftness,
                RvmMatting.ForegroundBoost, RvmMatting.Vr180PopOutEnabled);
            RvmState = RvmMattingState.Off;
            RvmQualityTier = RvmQualityTier.Off;
            RvmAudioSyncDelayMs = 0;
            rvmPanoMixRaw = 0f;
            rvmExitDeadline = double.PositiveInfinity;
            RvmStatusDetail = reason ?? "";
#if ABPLAYER_PICO
            if (IsAndroidPlayer)
            {
                SendRvmConfig(false, true);
            }
            if (picoPanorama && picoPanoramaMaterial)
                SyncPicoPanorama();
            ReevaluatePicoHdrRoute(triggerSurfaceRebuild: true);
#endif
            ResolveRvmChroma(reason);
            RvmMattingChanged?.Invoke();
            FormatChanged?.Invoke();
        }

        internal void TickRvmExitSafety()
        {
            if (RvmState != RvmMattingState.Exiting || double.IsPositiveInfinity(rvmExitDeadline))
                return;
            if (Time.realtimeSinceStartupAsDouble < rvmExitDeadline)
                return;
            rvmExitDeadline = double.PositiveInfinity;
            RvmMatting = new RvmMattingConfig(false, RvmMatting.Threshold, RvmMatting.EdgeSoftness,
                RvmMatting.ForegroundBoost, RvmMatting.Vr180PopOutEnabled);
            RvmState = RvmMattingState.Off;
            RvmQualityTier = RvmQualityTier.Off;
            RvmAudioSyncDelayMs = 0;
            rvmPanoMixRaw = 0f;
#if ABPLAYER_PICO
            if (picoPanorama && picoPanoramaMaterial)
                SyncPicoPanorama();
            ReevaluatePicoHdrRoute(triggerSurfaceRebuild: true);
#endif
            RvmMattingChanged?.Invoke();
            FormatChanged?.Invoke();
        }

        public void SetRvmMattingParams(float threshold, float edgeSoftness, float foregroundBoost, bool persistPrefs = true)
        {
            LoadRvmMattingPrefs();
            float thr = RvmMattingRules.ClampThreshold(threshold);
            float soft = RvmMattingRules.ClampEdgeSoftness(edgeSoftness);
            float boost = RvmMattingRules.ClampForegroundBoost(foregroundBoost);

            bool changed =
                Mathf.Abs(RvmMatting.Threshold - thr) >= 0.0005f ||
                Mathf.Abs(RvmMatting.EdgeSoftness - soft) >= 0.0005f ||
                Mathf.Abs(RvmMatting.ForegroundBoost - boost) >= 0.0005f;

            RvmMatting = new RvmMattingConfig(RvmMatting.Enabled, thr, soft, boost, RvmMatting.Vr180PopOutEnabled);
#if ABPLAYER_PICO
            if (IsAndroidPlayer)
                CallPlayerApi("SetRvmMattingParams", thr, soft, boost, RvmMatting.Vr180PopOutEnabled);
            if (picoPanorama && picoPanoramaMaterial)
                SyncPicoPanorama();
#endif
            if (persistPrefs && CanPersistChromaPrefs())
            {
                PlayerPrefs.SetFloat(RvmThresholdPrefsKey, thr);
                PlayerPrefs.SetFloat(RvmEdgeSoftnessPrefsKey, soft);
                PlayerPrefs.SetFloat(RvmForegroundBoostPrefsKey, boost);
            }
            if (changed)
                RvmMattingChanged?.Invoke();
        }

        public void ResetRvmMattingParams(bool persistPrefs = true)
        {
            SetRvmMattingParams(
                RvmMattingRules.DefaultThreshold,
                RvmMattingRules.DefaultEdgeSoftness,
                RvmMattingRules.DefaultForegroundBoost,
                persistPrefs);
        }

        public string GetNativeRvmMattingStatus()
        {
#if ABPLAYER_PICO
            if (!IsAndroidPlayer || PlayerAPI == null) return "";
            try { return PlayerAPI.Call<string>("GetRvmMattingStatus") ?? ""; }
            catch { return ""; }
#else
            return "";
#endif
        }

        [UnityEngine.Scripting.Preserve]
        public void OnNativeRvmStateChanged(string payload)
        {
            if (string.IsNullOrEmpty(payload)) return;
            string[] parts = payload.Split('|');
            if (parts.Length < 9 || !int.TryParse(parts[7], NumberStyles.Integer, CultureInfo.InvariantCulture, out int epoch)
                || epoch != rvmConfigEpoch) return;
            string stateStr = parts[0].Trim().ToLowerInvariant();
            int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int tierRaw);
            float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float prog);
            string backend = parts[3];
            float.TryParse(parts[4], NumberStyles.Float, CultureInfo.InvariantCulture, out float inferMs);
            int.TryParse(parts[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out int audioDelay);
            string detail = parts[6];

            bool wasBusyOrActive = IsRvmMattingBusyOrActive;
            RvmMattingState prevState = RvmState;
            RvmQualityTier prevTier = RvmQualityTier;
            float prevProgress = RvmDownloadProgress;
            string prevBackend = RvmBackendName;
            string prevDetail = RvmStatusDetail;
            RvmMattingState nextState = ParseRvmState(stateStr);
            RvmQualityTier nextTier = tierRaw >= 0 && tierRaw <= 3 ? (RvmQualityTier)tierRaw : RvmQualityTier.Off;

            RvmState = nextState;
            RvmQualityTier = nextTier;
            RvmDownloadProgress = Mathf.Clamp01(prog);
            RvmBackendName = string.IsNullOrEmpty(backend) ? "None" : backend;
            RvmLastInferenceMs = inferMs;
            RvmAudioSyncDelayMs = audioDelay;
            RvmStatusDetail = detail;

            if (nextState == RvmMattingState.Off || nextState == RvmMattingState.Error)
            {
                RvmMatting = new RvmMattingConfig(false, RvmMatting.Threshold, RvmMatting.EdgeSoftness,
                    RvmMatting.ForegroundBoost, RvmMatting.Vr180PopOutEnabled);
                rvmPanoMixRaw = 0f;
                RvmAudioSyncDelayMs = 0;
                rvmExitDeadline = double.PositiveInfinity;
            }
            else if (nextState == RvmMattingState.Exiting)
            {
                if (double.IsPositiveInfinity(rvmExitDeadline))
                    rvmExitDeadline = Time.realtimeSinceStartupAsDouble + RvmExitSafetyTimeoutSeconds;
            }
            else if (nextState == RvmMattingState.Active || nextState == RvmMattingState.Degraded)
            {
                rvmExitDeadline = double.PositiveInfinity;
            }
            ResolveRvmChroma(detail, parts[8] == "1");

            if (nextState != prevState)
            {
                Debug.Log($"[ABPRvm] state={stateStr} tier={nextTier} backend={RvmBackendName} inferMs={inferMs:F1} delayMs={audioDelay} detail={detail}");
                if (nextState == RvmMattingState.Exiting && (detail == "thermal_critical" || detail == "infer_budget_exit"
                    || detail == "vsync_overrun_exit" || detail == "catastrophic_infer_exit" || detail == "infer_stall"))
                {
                    string toast = detail == "thermal_critical"
                        ? "设备温度过高，AI 人像抠像已平滑退出"
                        : "端侧算力负载过高，AI 人像抠像已自动平滑退出";
                    FindFirstObjectByType<TopBarPanelView>(FindObjectsInactive.Include)?.ShowFeedback(toast, 3f);
                }
                else if (nextState == RvmMattingState.Error)
                {
                    string toast = detail.StartsWith("download_failed", StringComparison.Ordinal) || detail.StartsWith("http_", StringComparison.Ordinal)
                        ? "AI 人像模型下载失败，请检查网络或重试"
                        : detail == "bundled_model_missing" || detail.StartsWith("extract_failed", StringComparison.Ordinal)
                            ? "AI 人像内置模型缺失或读取失败，已回退原画"
                            : detail == "sha256_mismatch" || detail == "invalid_tflite_model"
                                ? "AI 人像模型校验失败，已自动清理损坏缓存"
                                : "AI 人像抠像不可用，已回退原画";
                    FindFirstObjectByType<TopBarPanelView>(FindObjectsInactive.Include)?.ShowFeedback(toast, 3f);
                }
            }

#if ABPLAYER_PICO
            if (wasBusyOrActive != IsRvmMattingBusyOrActive)
                ReevaluatePicoHdrRoute(triggerSurfaceRebuild: true);
            if (picoPanorama && picoPanoramaMaterial)
                SyncPicoPanorama();
#endif
            bool structuralChanged = nextState != prevState
                || nextTier != prevTier
                || Mathf.Abs(RvmDownloadProgress - prevProgress) > 0.01f
                || !string.Equals(RvmBackendName, prevBackend, StringComparison.Ordinal)
                || !string.Equals(RvmStatusDetail, prevDetail, StringComparison.Ordinal);
            if (structuralChanged)
                RvmMattingChanged?.Invoke();
            else
                RvmTelemetryChanged?.Invoke();
            if (nextState != prevState)
                FormatChanged?.Invoke();
        }

        [UnityEngine.Scripting.Preserve]
        public void OnRvmShaderFailed(string reason)
        {
            Debug.LogWarning("[ABPRvm] shader_failed reason=" + (reason ?? ""));
            ForceAbortRvmMatting(reason ?? "rvm_shader_failed");
            FindFirstObjectByType<TopBarPanelView>(FindObjectsInactive.Include)?.ShowFeedback("当前环境不支持 AI 抠像透视层，已自动关闭", 2.5f);
        }

        internal float StepRvmPanoramaVisualMix()
        {
            if (RvmState == RvmMattingState.Active || RvmState == RvmMattingState.Degraded)
            {
                rvmPanoMixRaw = Mathf.MoveTowards(rvmPanoMixRaw, 1f, Time.unscaledDeltaTime / 0.14f);
            }
            else if (RvmState == RvmMattingState.Exiting)
            {
                rvmPanoMixRaw = Mathf.MoveTowards(rvmPanoMixRaw, 0f, Time.unscaledDeltaTime / 0.22f);
            }
            else
            {
                rvmPanoMixRaw = 0f;
            }
            float t = Mathf.Clamp01(rvmPanoMixRaw);
            return t * t * (3f - 2f * t);
        }

        static RvmMattingState ParseRvmState(string raw)
        {
            switch (raw)
            {
                case "downloading": return RvmMattingState.Downloading;
                case "verifying": return RvmMattingState.Verifying;
                case "loading": return RvmMattingState.Loading;
                case "active": return RvmMattingState.Active;
                case "degraded": return RvmMattingState.Degraded;
                case "exiting": return RvmMattingState.Exiting;
                case "error": return RvmMattingState.Error;
                default: return RvmMattingState.Off;
            }
        }
    }
}
