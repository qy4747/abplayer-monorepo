using System;
using System.Globalization;
using UnityEngine;

namespace ABPlayer
{
    /// <summary>
    /// Partial extension on MyVulkanSurfacePlugin managing PICO Space Pro (B3110 Micro-OLED)
    /// 10-bit RGB10_A2 / RGBA16F native HDR composition layer routing, hardware capability
    /// probing, runtime rejection fallback, and Dolby Vision Profile 5 ICtCp metadata state.
    /// Unity C# 9.0 / .NET Standard 2.1 compliant.
    /// </summary>
    public partial class MyVulkanSurfacePlugin
    {
        const string PicoHdrPrefKey = "ABPlayer.Pico.HdrOutputPref";
        const string PicoHdrRgba16fPrefKey = "ABPlayer.Pico.HdrRgba16fFeather";
        const string PicoHdrNativeEquirectPrefKey = "ABPlayer.Pico.HdrNativeEquirect";
        const string PicoHdrDv5StaticRestorePrefKey = "ABPlayer.Pico.HdrDv5StaticRestore";
        const string PicoSdrColorCalibrationPrefKey = "ABPlayer.Pico.SdrColorCalibration";

        public HdrOutputPreference HdrPreference { get; private set; } = HdrOutputPreference.Auto;
        public bool AllowRgba16fFeather { get; private set; } = true;
        public bool AllowNativeHdrEquirect { get; private set; }
        public bool AllowDv5StaticRestore { get; private set; }
        public bool SdrColorCalibrationEnabled { get; private set; } = true;
        public HdrTransferKind ActiveSourceHdrTransfer { get; private set; } = HdrTransferKind.Sdr;
        public Dv5InputMode ActiveDv5InputMode { get; private set; } = Dv5InputMode.UndoBt2020YCbCr;
        public int ActiveSourceColorSpace { get; private set; } = -1;
        public int ActiveSourceDataSpace { get; private set; }
        public HdrHardwareCaps PicoHdrCaps { get; private set; }
        public HdrRouteDecision DesiredHdrDecision { get; private set; }
        public HdrRouteDecision ActiveHdrDecision { get; private set; }

#if ABPLAYER_PICO
        bool javaSpaceProChecked;
        bool javaSpaceProHardware;
        internal bool IsPicoSpaceProDevice => javaSpaceProChecked
            ? javaSpaceProHardware
            : (IsSwan && !IsPicoEmulator());
#else
        internal bool IsPicoSpaceProDevice => false;
#endif
        public bool IsNativeHdrOutputActive => ActiveHdrDecision.OutputIsHdr;
        public bool IsDv5Active => ActiveSourceHdrTransfer == HdrTransferKind.Dv5;
        public bool SupportsRgba16fFeatherHardware =>
            PicoHdrCaps.SupportsRgba16FDirect(HdrOutputTransfer.DisplayP3, forPanorama: false) ||
            PicoHdrCaps.SupportsRgba16FDirect(HdrOutputTransfer.Pq, forPanorama: false) ||
            PicoHdrCaps.SupportsRgba16FDirect(HdrOutputTransfer.Hlg, forPanorama: false);
        public bool SupportsRgb10A2HdrHardware =>
            PicoHdrCaps.SupportsRgb10A2Direct(HdrOutputTransfer.DisplayP3, forPanorama: false) ||
            PicoHdrCaps.SupportsRgb10A2Direct(HdrOutputTransfer.Pq, forPanorama: false) ||
            PicoHdrCaps.SupportsRgb10A2Direct(HdrOutputTransfer.Hlg, forPanorama: false);
        public bool IsFeatheredFreeScreenActive =>
#if ABPLAYER_PICO
            !panoRequested && !picoSceneRequested && !picoMeshOutput &&
            !ComputeFlatUnderlayUsesOpaqueMask(
                FixedVenueAdapter.IsSeated,
                VirtualEnvironmentManager.RequiresUnderlayHolePunch,
                VirtualEnvironmentManager.RoomWindowsVisible);
#else
            false;
#endif
        public string ActiveHdrStatusBadge => HdrColorRules.FormatStatusBadge(ActiveHdrDecision, ActiveSourceHdrTransfer);

        public event Action HdrStateChanged;

        bool hdrPrefsLoaded;
        bool hdrEnhanceSubscribed;
        double nextEglProbeAt;
        double eglProbeDeadline;
        int picoOpenXrSessionGeneration = -1;
        int picoOpenXrHdrCapsMask;
        int picoEglHdrCapsMask;
        HdrTransferKind? pendingCandidateHdrTransfer;
        HdrTransferKind EffectiveSourceHdrTransfer => pendingCandidateHdrTransfer ?? ActiveSourceHdrTransfer;
        int picoRgb10a2FlatRejectedTransfers;
        int picoRgb10a2PanoRejectedTransfers;
        int picoRgba16fFlatRejectedTransfers;
        int picoRgba16fPanoRejectedTransfers;
        int picoRgb10a2FlatVkFormatRejectedTransfers;
        int picoRgb10a2PanoVkFormatRejectedTransfers;
        bool lastNativeHdrDecoderAllowed;
        bool nativeHdrDecoderSynced;
        bool lastDv5StaticRestoreAllowed;
        bool dv5StaticRestoreSynced;
        bool lastSdrColorCalibrationSent;
        bool sdrColorCalibrationSynced;
        int incomingNativeFormatCode;
        int nativeTextureFormatCode;
        int incomingFrameDv5Mode = -1;
        int picoFrameDv5Mode = -1;

        internal void LoadPicoHdrPreferences()
        {
            if (hdrPrefsLoaded) return;
            hdrPrefsLoaded = true;
            HdrPreference = HdrColorRules.SanitizePreference(PlayerPrefs.GetInt(PicoHdrPrefKey, (int)HdrOutputPreference.Auto));
            // Always auto-enable RGBA16F feathered HDR on capable Space Pro hardware (with automatic scoped 8-bit fallback).
            AllowRgba16fFeather = true;
            // Default false on B3110 to preserve existing Vulkan panorama mesh protection against black Equirect underlay
            // until firmware visibility is confirmed on device; testers can opt in via PlayerPrefs or SetAllowNativeHdrEquirect(true).
            AllowNativeHdrEquirect = PlayerPrefs.GetInt(PicoHdrNativeEquirectPrefKey, 0) != 0;
            // Default false so static BT.2100 ICtCp restoration never alters unknown/RPU-reshaped DV Profile 5 outputs automatically;
            // enable explicitly on B3110 after verifying decoder output semantics via PlayerPrefs or SetAllowDv5StaticRestore(true).
            AllowDv5StaticRestore = PlayerPrefs.GetInt(PicoHdrDv5StaticRestorePrefKey, 0) != 0;
            // Default true on B3110 (standard Rec.709 -> Display P3 calibration); users who prefer the vivid
            // uncalibrated native P3 OLED look from baseline can switch this off in the Tone popup.
            SdrColorCalibrationEnabled = PlayerPrefs.GetInt(PicoSdrColorCalibrationPrefKey, 1) != 0;
        }

        internal void InitializePicoHdrState()
        {
            LoadPicoHdrPreferences();
#if ABPLAYER_PICO
            if (!hdrEnhanceSubscribed)
            {
                hdrEnhanceSubscribed = true;
                VideoEnhanceController.StateChanged += OnVideoEnhanceStateChangedForHdr;
            }
            RefreshPicoHdrHardwareCaps();
            ReevaluatePicoHdrRoute(triggerSurfaceRebuild: false);
#endif
        }

        internal void DisposePicoHdrState()
        {
#if ABPLAYER_PICO
            if (hdrEnhanceSubscribed)
            {
                hdrEnhanceSubscribed = false;
                VideoEnhanceController.StateChanged -= OnVideoEnhanceStateChangedForHdr;
            }
#endif
        }

#if ABPLAYER_PICO
        void OnVideoEnhanceStateChangedForHdr()
        {
            if (ActiveSourceHdrTransfer != HdrTransferKind.Sdr)
            {
                ReevaluatePicoHdrRoute(triggerSurfaceRebuild: true);
            }
        }
#endif

        internal void TickPicoHdrSessionProbe()
        {
#if ABPLAYER_PICO
            if (!IsAndroidPlayer) return;
            int oxr = PicoRoomFeature.HdrCaps;
            int sessionGen = PicoRoomFeature.SessionGeneration;
            bool sessionChanged = sessionGen != picoOpenXrSessionGeneration;
            bool openXrChanged = oxr != picoOpenXrHdrCapsMask || sessionChanged;
            if (sessionChanged)
            {
                picoOpenXrSessionGeneration = sessionGen;
                if (sessionGen > 0)
                {
                    // Fresh OpenXR session started (even when HdrCaps bitmask is unchanged):
                    // clear prior session's runtime rejection latches.
                    picoRgb10a2FlatRejectedTransfers = 0;
                    picoRgb10a2PanoRejectedTransfers = 0;
                    picoRgba16fFlatRejectedTransfers = 0;
                    picoRgba16fPanoRejectedTransfers = 0;
                    picoRgb10a2FlatVkFormatRejectedTransfers = 0;
                    picoRgb10a2PanoVkFormatRejectedTransfers = 0;
                }
            }
            double now = Time.realtimeSinceStartupAsDouble;
            bool needEgl = (picoEglHdrCapsMask & HdrColorRules.EglCapProbed) == 0
                && PlayerAPI != null
                && now >= nextEglProbeAt
                && (eglProbeDeadline == 0 || now <= eglProbeDeadline);
            if (!openXrChanged && !needEgl) return;
            RefreshPicoHdrHardwareCaps();
            ReevaluatePicoHdrRoute(triggerSurfaceRebuild: EffectiveSourceHdrTransfer != HdrTransferKind.Sdr);
#endif
        }

        internal void RefreshPicoHdrHardwareCaps()
        {
#if ABPLAYER_PICO
            if (IsAndroidPlayer)
            {
                if (!javaSpaceProChecked && PlayerAPI != null)
                {
                    try
                    {
                        javaSpaceProHardware = PlayerAPI.Call<bool>("IsPicoSpaceProHardware");
                        javaSpaceProChecked = true;
                    }
                    catch (Exception)
                    {
                        javaSpaceProChecked = false;
                    }
                }
                picoOpenXrHdrCapsMask = PicoRoomFeature.HdrCaps;
                double now = Time.realtimeSinceStartupAsDouble;
                if ((picoEglHdrCapsMask & HdrColorRules.EglCapProbed) == 0
                    && PlayerAPI != null
                    && now >= nextEglProbeAt
                    && (eglProbeDeadline == 0 || now <= eglProbeDeadline))
                {
                    if (eglProbeDeadline == 0) eglProbeDeadline = now + 20.0;
                    nextEglProbeAt = now + 0.5;
                    try
                    {
                        int raw = PlayerAPI.Call<int>("GetPicoHdrHardwareCaps");
                        if ((raw & HdrColorRules.EglCapProbed) != 0)
                        {
                            picoEglHdrCapsMask = raw;
                        }
                    }
                    catch (Exception e)
                    {
                        picoEglHdrCapsMask |= HdrColorRules.EglCapProbed;
                        Debug.LogWarning("[PicoHdr] GetPicoHdrHardwareCaps failed: " + e.Message);
                    }
                }
            }
            bool isSpacePro = IsPicoSpaceProDevice;
            PicoHdrCaps = HdrHardwareCaps.FromBitmasks(
                isSpacePro,
                picoOpenXrHdrCapsMask,
                picoEglHdrCapsMask,
                rgb10a2Rejected: false,
                rgba16fRejected: false,
                rgb10a2VkFormatRejected: false,
                rgba16fVkFormatRejected: false,
                rgb10a2FlatRejectedTransfers: picoRgb10a2FlatRejectedTransfers,
                rgb10a2PanoRejectedTransfers: picoRgb10a2PanoRejectedTransfers,
                rgba16fFlatRejectedTransfers: picoRgba16fFlatRejectedTransfers,
                rgba16fPanoRejectedTransfers: picoRgba16fPanoRejectedTransfers,
                rgb10a2FlatVkFormatRejectedTransfers: picoRgb10a2FlatVkFormatRejectedTransfers,
                rgb10a2PanoVkFormatRejectedTransfers: picoRgb10a2PanoVkFormatRejectedTransfers);
            SyncPicoNativeHdrDecoderFlag();
#else
            PicoHdrCaps = default;
#endif
        }

        void SyncPicoNativeHdrDecoderFlag()
        {
#if ABPLAYER_PICO
            if (!IsAndroidPlayer) return;
            // Keep MediaCodec in native PQ/HLG output whenever Space Pro hardware supports direct HDR,
            // regardless of current ForceSdr preference: FlatVideo.frag tone-maps SDR on 8-bit surfaces,
            // allowing instant mid-playback ForceSdr <-> Auto switching without reopening MediaCodec.
            bool allowNativeDecoder = PicoHdrCaps.SupportsAnyDirectHdrHardware();
            if (!nativeHdrDecoderSynced || allowNativeDecoder != lastNativeHdrDecoderAllowed)
            {
                nativeHdrDecoderSynced = true;
                lastNativeHdrDecoderAllowed = allowNativeDecoder;
                CallPlayerApi("SetPicoNativeHdrDecoderAllowed", allowNativeDecoder);
            }
            bool allowDv5 = IsPicoSpaceProDevice && AllowDv5StaticRestore;
            if (!dv5StaticRestoreSynced || allowDv5 != lastDv5StaticRestoreAllowed)
            {
                dv5StaticRestoreSynced = true;
                lastDv5StaticRestoreAllowed = allowDv5;
                CallPlayerApi("SetPicoDv5StaticRestoreAllowed", allowDv5);
            }
            SyncNativePicoSdrColorCalibration(force: false);
#endif
        }

        internal void SyncNativePicoSdrColorCalibration(bool force = false)
        {
#if ABPLAYER_PICO
            LoadPicoHdrPreferences();
            if (!IsAndroidPlayer) return;
            bool enabled = SdrColorCalibrationEnabled;
            if ((force || !sdrColorCalibrationSynced || enabled != lastSdrColorCalibrationSent)
                && CallPlayerApi("SetPicoSdrColorCalibration", enabled))
            {
                sdrColorCalibrationSynced = true;
                lastSdrColorCalibrationSent = enabled;
            }
#endif
        }

        public void SetSdrColorCalibration(bool enabled, bool persist = true)
        {
            LoadPicoHdrPreferences();
            bool changed = SdrColorCalibrationEnabled != enabled;
            SdrColorCalibrationEnabled = enabled;
            if (persist && CanPersistChromaPrefs())
            {
                PlayerPrefs.SetInt(PicoSdrColorCalibrationPrefKey, enabled ? 1 : 0);
            }
#if ABPLAYER_PICO
            SyncNativePicoSdrColorCalibration(force: true);
#endif
            if (changed) HdrStateChanged?.Invoke();
        }

        public void SetAllowDv5StaticRestore(bool allow, bool persist = true)
        {
            LoadPicoHdrPreferences();
            bool changed = AllowDv5StaticRestore != allow;
            AllowDv5StaticRestore = allow;
            if (persist && CanPersistChromaPrefs())
            {
                PlayerPrefs.SetInt(PicoHdrDv5StaticRestorePrefKey, allow ? 1 : 0);
            }
#if ABPLAYER_PICO
            SyncPicoNativeHdrDecoderFlag();
            ReevaluatePicoHdrRoute(triggerSurfaceRebuild: true);
#else
            if (changed) HdrStateChanged?.Invoke();
#endif
            if (changed) FormatChanged?.Invoke();
        }

        public void SetAllowNativeHdrEquirect(bool allow, bool persist = true)
        {
            LoadPicoHdrPreferences();
            bool changed = AllowNativeHdrEquirect != allow;
            AllowNativeHdrEquirect = allow;
            if (persist && CanPersistChromaPrefs())
            {
                PlayerPrefs.SetInt(PicoHdrNativeEquirectPrefKey, allow ? 1 : 0);
            }
#if ABPLAYER_PICO
            ReevaluatePicoHdrRoute(triggerSurfaceRebuild: true);
#else
            if (changed) HdrStateChanged?.Invoke();
#endif
            if (changed) FormatChanged?.Invoke();
        }

        public void SetHdrOutputPreference(HdrOutputPreference preference, bool persist = true)
        {
            LoadPicoHdrPreferences();
            HdrOutputPreference clean = HdrColorRules.SanitizePreference((int)preference);
            bool changed = HdrPreference != clean;
            HdrPreference = clean;
            if (persist && CanPersistChromaPrefs())
            {
                PlayerPrefs.SetInt(PicoHdrPrefKey, (int)clean);
            }
#if ABPLAYER_PICO
            SyncPicoNativeHdrDecoderFlag();
            ReevaluatePicoHdrRoute(triggerSurfaceRebuild: true);
#else
            if (changed) HdrStateChanged?.Invoke();
#endif
            if (changed) FormatChanged?.Invoke();
        }

        public void SetAllowRgba16fFeather(bool allow, bool persist = true)
        {
            LoadPicoHdrPreferences();
            bool changed = AllowRgba16fFeather != allow;
            AllowRgba16fFeather = allow;
            if (persist && CanPersistChromaPrefs())
            {
                PlayerPrefs.SetInt(PicoHdrRgba16fPrefKey, allow ? 1 : 0);
            }
#if ABPLAYER_PICO
            ReevaluatePicoHdrRoute(triggerSurfaceRebuild: true);
#else
            if (changed) HdrStateChanged?.Invoke();
#endif
            if (changed) FormatChanged?.Invoke();
        }

        internal void ResetPicoHdrTrackState()
        {
            bool wasDv5 = IsDv5Active;
            bool hadState = ActiveSourceHdrTransfer != HdrTransferKind.Sdr
                || pendingCandidateHdrTransfer.HasValue
                || ActiveSourceColorSpace != -1
                || ActiveSourceDataSpace != 0
                || picoFrameDv5Mode != -1;
            ActiveSourceHdrTransfer = HdrTransferKind.Sdr;
            pendingCandidateHdrTransfer = null;
            ActiveDv5InputMode = Dv5InputMode.UndoBt2020YCbCr;
            ActiveSourceColorSpace = -1;
            ActiveSourceDataSpace = 0;
            picoFrameDv5Mode = -1;
#if ABPLAYER_PICO
            if (hadState)
            {
                ReevaluatePicoHdrRoute(triggerSurfaceRebuild: true);
                if (wasDv5 && !IsDv5Active) HdrStateChanged?.Invoke();
            }
#else
            if (hadState) HdrStateChanged?.Invoke();
#endif
        }

        internal void ClearPicoCandidateHdrState(bool committed, bool reevaluate)
        {
            if (!pendingCandidateHdrTransfer.HasValue) return;
            HdrTransferKind staged = pendingCandidateHdrTransfer.Value;
            pendingCandidateHdrTransfer = null;
            if (committed)
            {
                ActiveSourceHdrTransfer = staged;
            }
#if ABPLAYER_PICO
            else if (reevaluate)
            {
                ReevaluatePicoHdrRoute(triggerSurfaceRebuild: true);
            }
#endif
        }

        [UnityEngine.Scripting.Preserve]
        public void OnPicoCandidateColorInfo(string payload)
        {
#if ABPLAYER_PICO
            if (cancelRequested || !ReadTag(payload, secondaryTrack, currentTrackedContentId, currentTrackedPlaySessionId, out string value)
                || string.IsNullOrEmpty(value))
                return;
            var parts = value.Split(',');
            if (parts.Length < 4) return;
            if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int rawTransfer)) return;
            HdrTransferKind nextTransfer = HdrColorRules.SanitizeTransfer(rawTransfer);
            if (pendingCandidateHdrTransfer == nextTransfer) return;
            pendingCandidateHdrTransfer = nextTransfer;
            Debug.Log($"[PicoHdr] candidateColorInfo transfer={nextTransfer}");
            RefreshPicoHdrHardwareCaps();
            ReevaluatePicoHdrRoute(triggerSurfaceRebuild: true);
#endif
        }

        [UnityEngine.Scripting.Preserve]
        public void OnPicoVideoColorInfo(string payload)
        {
#if ABPLAYER_PICO
            if (!TryReadUpdate(payload, out string value) || string.IsNullOrEmpty(value)) return;
            var parts = value.Split(',');
            if (parts.Length < 4) return;
            if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int rawTransfer)) return;
            int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int colorSpace);
            int.TryParse(parts[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int dataSpace);
            int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int rawDv5Mode);

            bool wasDv5 = IsDv5Active;
            HdrTransferKind nextTransfer = HdrColorRules.SanitizeTransfer(rawTransfer);
            Dv5InputMode nextDv5Mode = HdrColorRules.SanitizeDv5InputMode(rawDv5Mode);
            bool changed = nextTransfer != ActiveSourceHdrTransfer
                || nextDv5Mode != ActiveDv5InputMode
                || colorSpace != ActiveSourceColorSpace
                || dataSpace != ActiveSourceDataSpace;
            ActiveSourceHdrTransfer = nextTransfer;
            ActiveDv5InputMode = nextDv5Mode;
            ActiveSourceColorSpace = colorSpace;
            ActiveSourceDataSpace = dataSpace;
            if (changed)
            {
                Debug.Log($"[PicoHdr] colorInfo transfer={ActiveSourceHdrTransfer} cs={colorSpace} ds=0x{dataSpace:X8} dv5Mode={ActiveDv5InputMode}");
                if (IsDv5Active && IsRvmMattingBusyOrActive)
                {
                    ForceAbortRvmMatting("dv5_unsupported");
                }
                RefreshPicoHdrHardwareCaps();
                ReevaluatePicoHdrRoute(triggerSurfaceRebuild: true);
                if (wasDv5 != IsDv5Active)
                {
                    HdrStateChanged?.Invoke();
                }
            }
#endif
        }

#if ABPLAYER_PICO
        internal HdrRouteDecision EvaluatePicoHdrRoute(bool forPanorama, bool forceNativeEquirectCheck = false)
        {
            LoadPicoHdrPreferences();
            HdrSceneSurfaceKind surfaceKind;
            bool requiresFeather;
            if (forPanorama)
            {
                bool onEyeMesh = !forceNativeEquirectCheck && picoPanorama && !panoOverlay;
                surfaceKind = onEyeMesh ? HdrSceneSurfaceKind.ScenePanel : HdrSceneSurfaceKind.PanoramaDome;
                requiresFeather = false;
            }
            else if (picoSceneRequested || picoMeshOutput)
            {
                surfaceKind = HdrSceneSurfaceKind.ScenePanel;
                requiresFeather = false;
            }
            else
            {
                bool opaqueUnderlay = ComputeFlatUnderlayUsesOpaqueMask(
                    FixedVenueAdapter.IsSeated,
                    VirtualEnvironmentManager.RequiresUnderlayHolePunch,
                    VirtualEnvironmentManager.RoomWindowsVisible);
                surfaceKind = opaqueUnderlay
                    ? HdrSceneSurfaceKind.OpaqueTheaterScreen
                    : HdrSceneSurfaceKind.FeatheredFreeScreen;
                requiresFeather = !opaqueUnderlay;
            }

            bool zipDepthActive = (onDevice3DRequested || OnDevice3DActive) && !IsPicoMono2StereoExpectedForFlat();
            var enhDec = VideoEnhanceController.Instance != null ? VideoEnhanceController.Instance.CurrentDecision : null;
            bool anime4kActive = enhDec != null && enhDec.OnDeviceSrMode == OnDeviceSrShaderMode.AnimeLumaCnn;

            var request = new HdrRouteRequest
            {
                SourceTransfer = EffectiveSourceHdrTransfer,
                SurfaceKind = surfaceKind,
                RequiresAlphaFeathering = requiresFeather,
                ChromaKeyActive = IsChromaKeyActive,
                RvmMattingActive = IsRvmMattingBusyOrActive,
                ZipDepthActive = zipDepthActive,
                Anime4KActive = anime4kActive,
                LinearColorSpace = QualitySettings.activeColorSpace == ColorSpace.Linear,
                Preference = HdrPreference,
                AllowRgba16fFeather = AllowRgba16fFeather,
                AllowDv5StaticRestore = AllowDv5StaticRestore,
                Caps = PicoHdrCaps
            };
            return HdrColorRules.DecideRoute(request);
        }

        internal bool PreferNativeEquirectForHdr()
        {
            LoadPicoHdrPreferences();
            if (EffectiveSourceHdrTransfer == HdrTransferKind.Sdr || picoPreferPanoramaMesh || IsPicoEmulator())
                return false;
            if (IsPortraitPassthroughActive || IsRvmMattingBusyOrActive)
                return false;
            int manualMesh = PlayerPrefs.GetInt("ABPlayer.Pico.PanoramaMesh", -1);
            if (manualMesh == 1)
                return false;
            // B3110 historically keeps Equirect underlay behind opaque eye projection unless explicitly
            // opted in (AllowNativeHdrEquirect or PanoramaMesh=0) AND video alpha is accepted.
            if (IsSwan && manualMesh != 0 && !AllowNativeHdrEquirect)
                return false;
            if (IsSwan && PicoRoomFeature.IsVideoAlphaRejected)
                return false;
            return EvaluatePicoHdrRoute(forPanorama: true, forceNativeEquirectCheck: true).OutputIsHdr;
        }

        static bool HdrDecisionDiffers(in HdrRouteDecision a, in HdrRouteDecision b)
        {
            return a.Route != b.Route
                || a.SurfaceFormat != b.SurfaceFormat
                || a.OutputTransfer != b.OutputTransfer
                || a.VulkanSwapchainFormat != b.VulkanSwapchainFormat
                || a.OutputIsHdr != b.OutputIsHdr
                || a.UseDv5ShaderVariant != b.UseDv5ShaderVariant
                || !string.Equals(a.Reason, b.Reason, StringComparison.Ordinal);
        }

        internal void SyncConfirmedPicoHdrDecision()
        {
            var prev = ActiveHdrDecision;
            bool isEyePath;
            PicoVideoLayer liveLayer;
            if (panoRequested)
            {
                isEyePath = picoPanorama != null && panoOverlay == null;
                liveLayer = panoOverlay;
            }
            else
            {
                isEyePath = PicoScenePanel || picoMeshOutput;
                liveLayer = _flatOverlay;
            }

            HdrRouteDecision confirmed = HdrColorRules.ResolveConfirmedActiveDecision(
                DesiredHdrDecision,
                hasLiveLayer: liveLayer != null,
                layerConfirmed: liveLayer != null && liveLayer.HasSwappedFrame,
                actualFormat: liveLayer != null ? liveLayer.SurfaceFormat : HdrSurfaceFormat.Rgba8,
                actualTransfer: liveLayer != null ? liveLayer.HdrOutput : HdrOutputTransfer.Sdr,
                actualVkFormat: liveLayer != null ? liveLayer.VulkanFormatOverride : 0UL,
                isEyeBufferPath: isEyePath);

            ActiveHdrDecision = confirmed;
            if (HdrDecisionDiffers(prev, confirmed))
            {
                HdrStateChanged?.Invoke();
            }
        }

        internal bool DoesPicoFlatLayerMatchDesiredHdr(PicoVideoLayer layer, in HdrRouteDecision decision)
        {
            return layer
                && layer.SurfaceFormat == decision.SurfaceFormat
                && layer.HdrOutput == decision.OutputTransfer
                && layer.VulkanFormatOverride == decision.VulkanSwapchainFormat;
        }

        internal void ApplyPicoHdrToFlatLayer(PicoVideoLayer layer)
        {
            if (!layer) return;
            var decision = EvaluatePicoHdrRoute(forPanorama: false);
            DesiredHdrDecision = decision;
            layer.SurfaceFormat = decision.SurfaceFormat;
            layer.HdrOutput = decision.OutputTransfer;
            layer.VulkanFormatOverride = decision.VulkanSwapchainFormat;
            SyncConfirmedPicoHdrDecision();
        }

        internal void ApplyPicoHdrToPanoLayer(PicoVideoLayer layer)
        {
            if (!layer) return;
            var decision = EvaluatePicoHdrRoute(forPanorama: true, forceNativeEquirectCheck: true);
            DesiredHdrDecision = decision;
            layer.SurfaceFormat = decision.SurfaceFormat;
            layer.HdrOutput = decision.OutputTransfer;
            layer.VulkanFormatOverride = decision.VulkanSwapchainFormat;
            SyncConfirmedPicoHdrDecision();
        }

        internal void ReevaluatePicoHdrRoute(bool triggerSurfaceRebuild)
        {
            var prevDesired = DesiredHdrDecision;
            var prevActive = ActiveHdrDecision;
            var next = EvaluatePicoHdrRoute(forPanorama: panoRequested);
            DesiredHdrDecision = next;

            bool desiredChanged = HdrDecisionDiffers(prevDesired, next);
            if (desiredChanged)
            {
                Debug.Log($"[PicoHdr] desired={next.Route} fmt={next.SurfaceFormat} out={next.OutputTransfer} " +
                    $"vkFmt={next.VulkanSwapchainFormat} dv5={next.UseDv5ShaderVariant} reason={next.Reason}");
            }

            if (triggerSurfaceRebuild && IsAndroidPlayer)
            {
                if (panoRequested)
                {
                    if (panoOverlay)
                    {
                        bool shouldUseMesh = PreferPicoPanoramaMesh();
                        bool panoNeedsSwap = shouldUseMesh
                            || panoOverlay.SurfaceFormat != next.SurfaceFormat
                            || panoOverlay.HdrOutput != next.OutputTransfer
                            || panoOverlay.VulkanFormatOverride != next.VulkanSwapchainFormat;
                        if (panoNeedsSwap)
                        {
                            RebuildPicoPanoOverlayForHdr();
                        }
                    }
                    else if (picoPanorama)
                    {
                        if (PreferNativeEquirectForHdr())
                        {
                            StopPicoPanorama();
                            panoFrameReady = panoSurfaceRouted = panoDeadlineArmed = false;
                            panoVersion++;
                            panoDeadline = Time.realtimeSinceStartupAsDouble + 20;
                            CreatePanoSurface();
                        }
                        else
                        {
                            SyncPicoPanorama();
                        }
                    }
                }
                else if (!picoMeshOutput && !picoSceneRequested && _flatOverlay)
                {
                    bool flatNeedsSwap = !DoesPicoFlatLayerMatchDesiredHdr(_flatOverlay, next);
                    if (!flatNeedsSwap)
                    {
                        if (_pendingFlatOverlay && !DoesPicoFlatLayerMatchDesiredHdr(_pendingFlatOverlay, next))
                        {
                            CancelPendingPicoFlatOverlay();
                        }
                        // If ANY prior staging layer had moved Java EGL/requestedLayer off _flatOverlay
                        // (even across consecutive A -> B(bound) -> C(unmounted) -> A replacements), restore _flatOverlay now.
                        if (!_pendingFlatOverlay && picoFlatBindingStolenByPending)
                        {
                            BindFlat();
                        }
                    }
                    else
                    {
                        var source = FlatScreenAnchorTransform;
                        if (source && CanStagePicoFlatHandoff())
                        {
                            float radius = ScreenCurvature.ResolveEffectiveRadius(source);
                            var shape = radius > 0f ? OVROverlay.OverlayShape.Cylinder : OVROverlay.OverlayShape.Quad;
                            BeginPicoFlatSurfaceHandoff(picoFlatTier, picoFlatSourceRank, shape, source, radius);
                        }
                        else
                        {
                            RebuildPicoFlatSurface(picoFlatTier);
                        }
                    }
                }
            }

            SyncConfirmedPicoHdrDecision();
            if (desiredChanged && !HdrDecisionDiffers(prevActive, ActiveHdrDecision))
            {
                HdrStateChanged?.Invoke();
            }
        }

        void RebuildPicoPanoOverlayForHdr()
        {
            if (!panoRequested || !panoOverlay) return;
            panoFade.Stop(this);
            DestroyRetiringPanoOverlay();
            panoFrameReady = panoSurfaceRouted = panoDeadlineArmed = false;
            panoVersion++;
            panoOverlay.Failed -= RejectPicoLayer;
            panoOverlay.enabled = false;
            Destroy(panoOverlay.gameObject);
            panoOverlay = null;
            if (PreferPicoPanoramaMesh())
            {
                StartPicoPanorama();
                SyncConfirmedPicoHdrDecision();
                return;
            }
            panoDeadline = Time.realtimeSinceStartupAsDouble + 20;
            CreatePanoSurface();
        }

        internal bool TryHandlePicoHdrLayerRejection(PicoVideoLayer layer)
        {
            if (!layer) return false;
            bool isPano = (layer == panoOverlay);
            int xferBit = HdrColorRules.TransferBit(layer.HdrOutput);
            if (xferBit == 0) xferBit = HdrColorRules.TransferBitPq | HdrColorRules.TransferBitHlg;

            if (layer.SurfaceFormat == HdrSurfaceFormat.Rgba16F)
            {
                if (isPano) picoRgba16fPanoRejectedTransfers |= xferBit;
                else picoRgba16fFlatRejectedTransfers |= xferBit;
                Debug.LogWarning($"[PicoHdr] RGBA16F layer id={layer.LayerId} pano={isPano} hdr={layer.HdrOutput} rejected; latching scoped 8-bit fallback");
                RefreshPicoHdrHardwareCaps();
                HandleRejectedHdrLayerRebuild(layer);
                return true;
            }
            if (layer.SurfaceFormat == HdrSurfaceFormat.Rgb10A2)
            {
                int vkMask = isPano ? picoRgb10a2PanoVkFormatRejectedTransfers : picoRgb10a2FlatVkFormatRejectedTransfers;
                if (layer.VulkanFormatOverride == HdrColorRules.VkFormatA2B10G10R10UnormPack32 && (vkMask & xferBit) == 0)
                {
                    if (isPano) picoRgb10a2PanoVkFormatRejectedTransfers |= xferBit;
                    else picoRgb10a2FlatVkFormatRejectedTransfers |= xferBit;
                    Debug.LogWarning($"[PicoHdr] RGB10_A2 layer id={layer.LayerId} pano={isPano} hdr={layer.HdrOutput} rejected VkFormat=64; retrying UNORM surface with EGL 10-bit PQ/HLG");
                }
                else
                {
                    if (isPano) picoRgb10a2PanoRejectedTransfers |= xferBit;
                    else picoRgb10a2FlatRejectedTransfers |= xferBit;
                    Debug.LogWarning($"[PicoHdr] RGB10_A2 layer id={layer.LayerId} pano={isPano} hdr={layer.HdrOutput} rejected; latching scoped 8-bit SDR fallback");
                }
                RefreshPicoHdrHardwareCaps();
                HandleRejectedHdrLayerRebuild(layer);
                return true;
            }
            return false;
        }

        void HandleRejectedHdrLayerRebuild(PicoVideoLayer layer)
        {
            if (layer == panoOverlay)
            {
                ReevaluatePicoHdrRoute(triggerSurfaceRebuild: false);
                RebuildPicoPanoOverlayForHdr();
                return;
            }
            if (layer == _pendingFlatOverlay)
            {
                bool wasBound = pendingFlatOverlayBoundRequested;
                CancelPendingPicoFlatOverlay();
                ReevaluatePicoHdrRoute(triggerSurfaceRebuild: true);
                if (wasBound && _flatOverlay && !_pendingFlatOverlay)
                    RebuildPicoFlatSurface(picoFlatTier);
                return;
            }
            if (layer == _flatOverlay)
            {
                ReevaluatePicoHdrRoute(triggerSurfaceRebuild: false);
                RebuildPicoFlatSurface(picoFlatTier);
            }
        }
#endif

        internal static TextureFormat ResolveExternalTextureFormat(int formatCode)
        {
            return formatCode == 2 ? TextureFormat.RGBAHalf : TextureFormat.RGBA32;
        }
    }
}
