using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.Events;
using UnityEngine.Rendering;
using System.Runtime.InteropServices;
using TMPro;
#if ABPLAYER_PICO
using VideoLayer = ABPlayer.PicoVideoLayer;
#else
using VideoLayer = OVROverlay;
#endif

namespace ABPlayer
{
    [DefaultExecutionOrder(95)]
    public partial class MyVulkanSurfacePlugin : UnityEngine.MonoBehaviour
    {
        public UnityEngine.Texture VideoTexture;
        public UnityEngine.Events.UnityEvent<UnityEngine.Texture> ExternalTextureCreatedEvent;
        public bool _isPlyaingByAndroid;
        public UnityEngine.Events.UnityEvent PlayingStatusChanged;
        public bool IsLoading;
        public UnityEngine.Events.UnityEvent LoadingStatusChanged;
        public UnityEngine.Events.UnityEvent OnPlayedFiveSecondsEvent;
        public UnityEngine.Events.UnityEvent OnPlayedOneMinuteEvent;
        public UnityEngine.Events.UnityEvent OnPlaybackEndedEvent;
        public float panoOverlayFadeInDuration;
        public float panoOverlayFadeOutDuration;
        public string TargetVideoId;
        public VideoLayer flatOverlayPreset;
        public float FlatJavaCornerR;

        [DllImport("vulkansurface")]
        private static extern IntPtr GetUpdateTextureFunction();
        [DllImport("vulkansurface")]
        private static extern int GetSurfaceEventBase();
        [DllImport("vulkansurface")]
        private static extern int TryTakeSurfaceFrame(out NativeFrame frame);
        [StructLayout(LayoutKind.Sequential)]
        struct NativeFrame { public IntPtr texture; public int width, height, id; }

        public static MyVulkanSurfacePlugin Instance { get; private set; }

        // Controls toggle the request to play. The decoder can stop temporarily while buffering.
        internal ReactiveProperty<bool> PlayIntent { get; } = new(false);
        public ABPlayer.ReactiveProperty<bool> IsPlaying { get; } = new ABPlayer.ReactiveProperty<bool>(false);
        public ABPlayer.ReactiveProperty<float> AspectRatio { get; } = new ABPlayer.ReactiveProperty<float>(1.7777778f);
        public ABPlayer.ReactiveProperty<int> HighestBitrate { get; } = new ABPlayer.ReactiveProperty<int>(0);
        public ABPlayer.ReactiveProperty<int> HighestResolutionWidth { get; } = new ABPlayer.ReactiveProperty<int>(0);
        public ABPlayer.ReactiveProperty<int> HighestResolutionP { get; } = new ABPlayer.ReactiveProperty<int>(0);
        public int ActiveVideoWidth { get; private set; }
        public int ActiveVideoHeight { get; private set; }
        public float ActiveVideoFrameRate { get; private set; }
        public static bool SupportsOnDevice3DFrameSize(int width, int height)
        {
            if (width <= 0 || height <= 0) return true;
            if (width < 64 || height < 64) return false;
            long uvW = (width + 1) / 2;
            long uvH = (height + 1) / 2;
            long frameBytes = (long)width * height + 2L * uvW * uvH;
            return (260L * 1024L * 1024L / Math.Max(1L, frameBytes)) >= 8L;
        }
        public bool IsOnDevice3DResolutionUnsupported =>
            IsAndroidPlayer && !SupportsOnDevice3DFrameSize(ActiveVideoWidth, ActiveVideoHeight);
        public ABPlayer.ReactiveProperty<bool> IsPanoMode { get; } = new ABPlayer.ReactiveProperty<bool>(false);

        [System.NonSerialized] public string currentTrackedContentId = string.Empty;
        [System.NonSerialized] public string currentTrackedPlaySessionId = string.Empty;
        [System.NonSerialized] public long currentTrackedDurationMs;
        public long NativeReportedDurationMs { get; private set; }
        public int ManualSeekCount { get; private set; }
        [System.NonSerialized] public bool resumeTransitionActive;
        [System.NonSerialized] public bool isFlatOverlayModeActive;

        private AndroidJavaObject _playerAPI;
        IntPtr renderUpdate;
        int surfaceEvent, boundResource;
        CommandBuffer surfaceCommands;
        public int NativeBuffersThisSelection { get; private set; }
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
        internal long BoundVideoSeq { get; private set; }
#endif
#if ABPLAYER_PICO
        internal long BoundVideoPtsMs { get; private set; } = -1L;
#endif
        internal bool PlaybackRequestedByUser => PlayIntent.Value;
#if DEVELOPMENT_BUILD || UNITY_EDITOR
        public int NativeCreates { get; private set; }
        public int NativeChanges { get; private set; }
#endif
        float nextResolutionReport;
        private bool _playerApiInitialized;
        private VideoProgressController _videoProgressController;
        private PanoModeController _panoModeController;
        private VideoLayer _flatOverlay;
        private GameObject _flatOverlayGameObject;
        private VideoLayer panoOverlay, retiringPanoOverlay;
        private HeadsetPlatformId panoPlatform;
        private bool flatBound, flatFrameReady, unityRgbFrameReady, panoRequested;
        internal bool IsPanoRequested => panoRequested;
        private bool panoSurfaceRouted, panoDeadlineArmed, panoFrameReady;
        private OnDeviceDepthController onDeviceDepth;
        private bool onDevice3DRequested, onDevice3DExiting, onDevice3DPausedRetried;
        private int onDevice3DMeshSettleFrames;
        private double onDevice3DExitDeadline = double.PositiveInfinity;
        private double onDevice3DWarmupDeadline = double.PositiveInfinity;
        private double onDevice3DPausedRetryAt = double.PositiveInfinity;
        private long lastNativeFrameSeq, lastNativeFramePtsMs = -1L, desktopFrameSeq;
        private int lastNativeFrameGen, desktopGeneration = 1;
        private bool lastNativeFrameFullRgb;
#if ABPLAYER_PICO
        public const int FlatOverlaySurfaceWidth = 7680;
        public const int PicoFlat1080SurfaceWidth = 3840;
        public const int PicoFlat1080SurfaceHeight = 1080;
        private int picoFlatTier, picoFlatSourceRank, picoPanoTier;
        private int picoLastSourceEyeW, picoLastSourceEyeH;
        private bool picoMeshOutput, pico8KRejected, picoSuspended;
        private bool picoSceneRequested, picoWaitForQuad;
        private int picoSceneLayout = -1, incomingSceneLayout = -1;
        internal bool PicoScenePanel => !panoRequested && (picoSceneRequested || picoWaitForQuad);
        internal Transform PicoVideoPlane => _flatOverlay ? _flatOverlay.transform : null;
        internal int PicoFlatPacking => _flatOverlay ? _flatOverlay.Packing : 0;
        internal int PicoSceneLayout => picoSceneLayout;
        private VideoLayer _pendingFlatOverlay;
        private GameObject _pendingFlatOverlayGameObject;
        private OVROverlay.OverlayShape pendingFlatOverlayShape = OVROverlay.OverlayShape.Quad;
        private int pendingFlatOverlayTier;
        private int pendingFlatOverlaySourceRank;
        private bool pendingFlatOverlayBoundRequested;
        private bool pendingFlatOverlayEglBound;
        private double pendingFlatOverlayBoundAt;
        private bool picoFlatBindingStolenByPending;
        private PicoPackingVeil picoPackingVeil;
#if ABPLAYER_FIELD_DEBUG
        // A diagnostic override lasts only for this process, never across builds.
        internal static bool PreferSceneQuad { get; set; } = true;
#else
        internal const bool PreferSceneQuad = true;
#endif
        private double picoVisibilityReportAt;
#else
        public const int FlatOverlaySurfaceWidth = 5120;
#endif
        public const int FlatOverlaySurfaceHeight = 2160;
        public const int FlatOverlayFallbackWidth = 3840;
        public const int FlatOverlayFallbackHeight = 2160;
        private bool flatOverlayFallbackTo3840;
        private bool flat5120Confirmed;
        private OVROverlay.OverlayShape flatOverlayActiveShape = OVROverlay.OverlayShape.Quad;
        private bool rebuildingFlatOverlayShape;
        private double flatSurfaceFallbackDeadline = double.PositiveInfinity;
        public float ActiveFlatCurveRadius { get; private set; }
#if !ABPLAYER_PICO
        private bool flatUsesMonoHalfRects;
        private bool flatMonoHalfSentAllowed;
        private int flatStereoAckEpoch;
        private bool waitingForFlatStereoPackingAck;
        private double flatStereoPackingAckDeadline = double.PositiveInfinity;
#endif
        public OnDeviceDepthController OnDeviceDepth => onDeviceDepth;
        public bool IsOnDevice3DRequested => onDevice3DRequested;
        public bool OnDevice3DOverlayActive { get; private set; }
        public bool OnDevice3DMeshActive { get; private set; }
        private bool onDevice3DOverlayPresenting;
        private bool stereoUpgradeHandoffActive;
        private bool picoMono2StereoSupportResolved;
        private bool picoMono2StereoSupported;
        static readonly int PropStereoConvergenceShift = Shader.PropertyToID("_StereoConvergenceShift");
        public bool OnDevice3DActive => OnDevice3DOverlayActive || OnDevice3DMeshActive;
        public bool IsPicoMono2StereoAvailable
        {
            get
            {
#if ABPLAYER_PICO && UNITY_ANDROID && !UNITY_EDITOR
                if (!picoMono2StereoSupportResolved)
                {
                    var api = PlayerAPI;
                    if (api != null)
                    {
                        try
                        {
                            picoMono2StereoSupported = api.Call<bool>("IsPicoMono2StereoSupported");
                            picoMono2StereoSupportResolved = true;
                        }
                        catch (Exception e)
                        {
                            Debug.LogWarning($"[MyVulkanSurfacePlugin] PlayerAPI.IsPicoMono2StereoSupported failed: {e.Message}");
                            picoMono2StereoSupported = false;
                        }
                    }
                }
                return picoMono2StereoSupported;
#else
                return false;
#endif
            }
        }
        public bool IsPicoMono2StereoPreferredAndAvailable =>
#if ABPLAYER_PICO
            IsPicoMono2StereoAvailable && OnDeviceDepthController.PicoUseNativeMono2Stereo;
#else
            false;
#endif
        public bool IsPicoMono2StereoActive =>
            OnDevice3DActive && onDeviceDepth &&
            string.Equals(onDeviceDepth.ActiveBackendName, "PicoMono2Stereo", StringComparison.Ordinal);
        public bool UsesPicoMono2StereoMode
        {
            get
            {
#if ABPLAYER_PICO
                if (IsPicoMono2StereoActive) return true;
                if (!IsPicoMono2StereoPreferredAndAvailable) return false;
                if (OnDevice3DActive && onDeviceDepth &&
                    !string.Equals(onDeviceDepth.ActiveBackendName, "PicoMono2Stereo", StringComparison.Ordinal) &&
                    !string.Equals(onDeviceDepth.ActiveBackendName, "Initializing", StringComparison.Ordinal) &&
                    !string.Equals(onDeviceDepth.ActiveBackendName, "None", StringComparison.Ordinal))
                    return false;
                return true;
#else
                return false;
#endif
            }
        }
        public sbyte[] InferPicoMono2StereoPhoto(sbyte[] rgbaBytes, int width, int height, float strength)
        {
#if ABPLAYER_PICO && UNITY_ANDROID && !UNITY_EDITOR
            if (rgbaBytes == null || width < 100 || height < 100) return null;
            var api = _playerAPI;
            if (api == null) return null;
            if (AndroidJNI.AttachCurrentThread() != 0) return null;
            try
            {
                return api.Call<sbyte[]>("InferMono2StereoPhoto", rgbaBytes, width, height, strength);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[MyVulkanSurfacePlugin] PlayerAPI.InferMono2StereoPhoto failed: {e.Message}");
                return null;
            }
            finally
            {
                try { AndroidJNI.DetachCurrentThread(); } catch { }
            }
#else
            return null;
#endif
        }
        bool UsesNativeDepthOverlay => IsAndroidPlayer
#if ABPLAYER_PICO
            && !picoMeshOutput
#endif
            ;
        public static bool ComputeShouldUseFlatMonoHalf(
            bool isAndroid, bool flatOverlayModeActive, bool isFlatProjection, int stereoLayout,
            bool onDevice3DRequested, bool onDevice3DOverlayActive, bool onDevice3DExiting,
            bool stereoUpgradeHandoff, bool secondaryStereoSwitchPending) =>
            isAndroid && flatOverlayModeActive && isFlatProjection && stereoLayout == 0 &&
            !onDevice3DRequested && !onDevice3DOverlayActive && !onDevice3DExiting &&
            !stereoUpgradeHandoff && !secondaryStereoSwitchPending;
        public static bool ComputeOnDevice3DVisuallyActive(
            bool overlayActive, bool meshActive, bool exiting, bool stereoUpgradeHandoff = false) =>
            overlayActive || meshActive || exiting || stereoUpgradeHandoff;
        public static bool ShouldPreserveStereoUpgradeFeather(
            bool preserveRequested, bool hadVisual3D, bool secondaryReady, bool cancelRequested, int secondaryLayout) =>
            preserveRequested && hadVisual3D && secondaryReady && !cancelRequested && secondaryLayout != 0;
        public static bool ApplyNativeDepthOverlayState(
            string state,
            bool requested,
            bool canPresentFlatMono,
            ref bool overlayActive,
            ref bool overlayPresenting,
            ref bool exiting,
            out bool shouldAbortError,
            out bool shouldSyncOverlayGeometry)
        {
            shouldAbortError = false;
            shouldSyncOverlayGeometry = false;
            if (string.Equals(state, "ready", StringComparison.Ordinal))
            {
                if (!requested || !canPresentFlatMono) return false;
                bool changed = !overlayActive || exiting;
                overlayActive = true;
                overlayPresenting = true;
                exiting = false;
                shouldSyncOverlayGeometry = true;
                return changed;
            }
            if (string.Equals(state, "paused", StringComparison.Ordinal))
            {
                // Seek/discontinuity temporarily rebuilds native depth while 3D remains active.
                // Keep overlayActive and 3D-linked feathering steady so seeking never flashes hard 2D edges.
                overlayPresenting = false;
                return false;
            }
            if (string.Equals(state, "error", StringComparison.Ordinal))
            {
                if (!requested) return false;
                shouldAbortError = true;
                return false;
            }
            if (string.Equals(state, "off", StringComparison.Ordinal))
            {
                if (requested) return false;
                bool changed = overlayActive || overlayPresenting || exiting;
                overlayActive = false;
                overlayPresenting = false;
                exiting = false;
                shouldSyncOverlayGeometry = true;
                return changed;
            }
            return false;
        }
        public bool OnDevice3DVisuallyActive =>
            ComputeOnDevice3DVisuallyActive(OnDevice3DOverlayActive, OnDevice3DMeshActive, onDevice3DExiting, stereoUpgradeHandoffActive);
        public bool UsingMeshVideoOutput => !IsAndroidPlayer || OnDevice3DMeshActive
#if ABPLAYER_PICO
            || (picoMeshOutput && !panoRequested) || PicoScenePanel
#endif
            ;
        // A generated stereo pair is SBS in the scene/lighting texture even though
        // the actual track is still mono. Never change the decoder's layout.
        internal int VideoTextureLayout =>
#if ABPLAYER_PICO
            picoSceneLayout >= 0 ? picoSceneLayout :
            (StereoLayout == 0 && !panoRequested && !UsingMeshVideoOutput && PicoFlatPacking == 2 && UsesPicoMono2StereoMode ? 1 : StereoLayout);
#else
            StereoLayout;
#endif
        public event Action OnDevice3DStateChanged;
        private Quaternion panoAnchorRotation = Quaternion.identity;
        private Quaternion panoOrientation = Quaternion.identity;
        private Vector3 panoAnchorPosition;
        int panoVersion;
        double panoDeadline = double.PositiveInfinity;
        public const float PanoZoomMin = 0.60f;
        public const float PanoZoomMax = 2.00f;
        public const float PanoDisparityMin = -0.02f;
        public const float PanoDisparityMax = 0.02f;
        public float PanoZoom { get; private set; } = 1f;
        public float PanoDisparity { get; private set; } = 0f;
        public Quaternion PanoramaRotation => panoOrientation;
        public Quaternion PanoramaAnchorRotation => panoAnchorRotation;
        internal Vector3 PanoramaEyePosition
        {
            get
            {
                Transform eye = ResolvePanoEye();
                return eye ? eye.position : panoAnchorPosition;
            }
        }
        internal Vector4 ToneGain => toneGain;
        internal Vector4 ToneOffset => toneOffset;
        internal float ToneSaturation => toneSaturation;
        public event Action PanoramaOrientationChanged;
        public bool FlatOverlayVisible { get; private set; }
#if DEVELOPMENT_BUILD || UNITY_EDITOR || ABPLAYER_PICO
        public bool FlatVideoVisible
        {
            get
            {
                if (!HasFrame || panoRequested || resumeTransitionActive || VirtualEnvironmentManager.ScreenHiddenForTransition)
                    return false;
                if (FlatOverlayVisible) return true;
                if (!UsingMeshVideoOutput || !VideoTexture || (IsAndroidPlayer && !unityRgbFrameReady)) return false;
                var screen = Relighted.GetScreenTransform();
                return screen && screen.gameObject.activeInHierarchy && screen.TryGetComponent<Renderer>(out var renderer)
                    && renderer.enabled && renderer.sharedMaterial && renderer.sharedMaterial.mainTexture;
            }
        }
#endif
#if DEVELOPMENT_BUILD || UNITY_EDITOR
        public bool PanoSurfaceVisible => !IsAndroidPlayer
#if ABPLAYER_PICO
            || (picoPanorama && picoPanorama.enabled && picoPanoramaAlpha >= .99f)
#endif
            || (panoOverlay && panoOverlay.externalSurfaceObject != IntPtr.Zero && panoOverlay.colorScale.w >= .99f);
#endif
        public VideoLayer FlatOverlay => _flatOverlay ? _flatOverlay : flatOverlayPreset;
        public Transform FlatScreenAnchorTransform => FixedVenueAdapter.IsSeated
            ? FixedVenueAdapter.Screen
            : (Relighted.GetScreenTransform() ? Relighted.GetScreenTransform() : (flatOverlayPreset ? flatOverlayPreset.transform : null));
        public int StereoLayout { get; private set; } = 1;
        public enum PlaybackQualityTier
        {
            Auto = 0,
            Uhd4K = 1,
            Qhd2K = 2,
            Fhd1080 = 3,
            Hd720 = 4,
            Fhd1080P60 = 5,
            Sd480 = 6,
            Ld360 = 7,
            Uhd8K = 8,
            Hd720P60 = 9
        }
        public const string QualityPrefsKey = "ABPlayer.Playback.QualityTier";
        public const string QualityKeyPrefsKey = "ABPlayer.Playback.QualityKey";
        public PlaybackQualityTier PreferredQuality { get; private set; } = PlaybackQualityTier.Auto;
        public string PreferredQualityKey { get; private set; } = "auto";
        public event Action<PlaybackQualityTier> QualityChanged;
        public event Action FormatChanged;
        float lastNativeAspect;

        public string CurrentQualityApiParam => QualityApiParam(PreferredQuality);
        public string CurrentQualityKey => string.IsNullOrEmpty(PreferredQualityKey) ? QualityKeyForTier(PreferredQuality) : PreferredQualityKey;

        public static string QualityApiParam(PlaybackQualityTier tier) => tier switch
        {
            PlaybackQualityTier.Uhd8K => "4320p",
            PlaybackQualityTier.Uhd4K => "2160p",
            PlaybackQualityTier.Qhd2K => "1440p",
            PlaybackQualityTier.Fhd1080P60 => "1080p60",
            PlaybackQualityTier.Fhd1080 => "1080p",
            PlaybackQualityTier.Hd720P60 => "720p60",
            PlaybackQualityTier.Hd720 => "720p",
            PlaybackQualityTier.Sd480 => "480p",
            PlaybackQualityTier.Ld360 => "360p",
            _ => ""
        };

        public static string QualityKeyForTier(PlaybackQualityTier tier) => tier switch
        {
            PlaybackQualityTier.Uhd8K => "8k",
            PlaybackQualityTier.Uhd4K => "4k",
            PlaybackQualityTier.Qhd2K => "2k",
            PlaybackQualityTier.Fhd1080P60 => "1080p60",
            PlaybackQualityTier.Fhd1080 => "1080p",
            PlaybackQualityTier.Hd720P60 => "720p60",
            PlaybackQualityTier.Hd720 => "720p",
            PlaybackQualityTier.Sd480 => "480p",
            PlaybackQualityTier.Ld360 => "360p",
            _ => "auto"
        };

        public static PlaybackQualityTier TierForQualityKey(string key)
        {
            string k = NormalizeQualityKey(key);
            if (k.EndsWith("_hdr", StringComparison.Ordinal))
                k = k.Substring(0, k.Length - 4);
            return k switch
            {
                "8k" => PlaybackQualityTier.Uhd8K,
                "4k" => PlaybackQualityTier.Uhd4K,
                "2k" => PlaybackQualityTier.Qhd2K,
                "1080p60" => PlaybackQualityTier.Fhd1080P60,
                "1080p" => PlaybackQualityTier.Fhd1080,
                "720p60" => PlaybackQualityTier.Hd720P60,
                "720p" => PlaybackQualityTier.Hd720,
                "480p" => PlaybackQualityTier.Sd480,
                "360p" => PlaybackQualityTier.Ld360,
                _ => PlaybackQualityTier.Auto
            };
        }

        public static string NormalizeQualityKey(string key)
        {
            string k = (key ?? "").Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(k) || k == "auto") return "auto";
            bool hdr = k.EndsWith("_hdr", StringComparison.Ordinal);
            if (hdr) k = k.Substring(0, k.Length - 4);
            string baseKey = k switch
            {
                "4320p" or "8k" => "8k",
                "2160p" or "4k" or "uhd" => "4k",
                "1440p" or "2k" or "qhd" => "2k",
                "1080p60" or "1080p+" or "1080p_60" or "fhd60" => "1080p60",
                "1080p" or "fhd" => "1080p",
                "720p60" or "720p_60" or "hd60" => "720p60",
                "720p" or "hd" => "720p",
                "480p" or "sd" => "480p",
                "360p" or "ld" => "360p",
                _ => k
            };
            return hdr ? baseKey + "_hdr" : baseKey;
        }

        void LoadQualityPreference()
        {
            if (!CanPersistPictureSettings()) return;
            string savedKey = PlayerPrefs.GetString(QualityKeyPrefsKey, "");
            if (!string.IsNullOrWhiteSpace(savedKey))
            {
                PreferredQualityKey = NormalizeQualityKey(savedKey);
                PreferredQuality = TierForQualityKey(PreferredQualityKey);
                return;
            }
            int saved = PlayerPrefs.GetInt(QualityPrefsKey, 0);
            PreferredQuality = Enum.IsDefined(typeof(PlaybackQualityTier), saved)
                ? (PlaybackQualityTier)saved : PlaybackQualityTier.Auto;
            PreferredQualityKey = QualityKeyForTier(PreferredQuality);
        }

        public void SetPreferredQuality(PlaybackQualityTier tier, bool persist = true)
        {
            string key = QualityKeyForTier(tier);
            bool changed = PreferredQuality != tier || !string.Equals(PreferredQualityKey, key, StringComparison.OrdinalIgnoreCase);
            PreferredQuality = tier;
            PreferredQualityKey = key;
            if (persist && CanPersistPictureSettings())
            {
                PlayerPrefs.SetInt(QualityPrefsKey, (int)tier);
                PlayerPrefs.SetString(QualityKeyPrefsKey, key);
                PlayerPrefs.Save();
            }
            ApplyQualityBitrateHint(tier);
            if (changed) QualityChanged?.Invoke(tier);
        }

        public void SetPreferredQualityKey(string key, bool persist = true)
        {
            string normalized = NormalizeQualityKey(key);
            var tier = TierForQualityKey(normalized);
            bool changed = PreferredQuality != tier || !string.Equals(PreferredQualityKey, normalized, StringComparison.OrdinalIgnoreCase);
            PreferredQuality = tier;
            PreferredQualityKey = normalized;
            if (persist && CanPersistPictureSettings())
            {
                PlayerPrefs.SetInt(QualityPrefsKey, (int)tier);
                PlayerPrefs.SetString(QualityKeyPrefsKey, normalized);
                PlayerPrefs.Save();
            }
            ApplyQualityBitrateHint(tier);
            if (changed) QualityChanged?.Invoke(tier);
        }

        void ApplyQualityBitrateHint(PlaybackQualityTier tier)
        {
            if (tier == PlaybackQualityTier.Hd720 || tier == PlaybackQualityTier.Sd480 || tier == PlaybackQualityTier.Ld360)
                SetBitrateToLowest();
            else
                SetBitrateToHighest();
        }

        public enum PictureTone { Original, Warm, Cool }
        public PictureTone Tone { get; private set; }
        public const int PictureChannelCount = PictureToneRules.ChannelCount + 1;
        public const int PictureMin = PictureToneRules.MinValue, PictureMax = PictureToneRules.MaxValue;
        public const string PicturePrefsKey = "ABPlayer.Picture.Settings";
        const string SharpenPrefsKey = "ABPlayer.Picture.Sharpen";
        readonly int[] pictureValues = new int[PictureChannelCount];
        int lastSentSharpen = -1;
        Vector4 toneGain = Vector4.one;
        Vector4 toneOffset = Vector4.zero;
        float toneSaturation = 1f;
        bool hasSentNativeSaturation;
        float lastSentNativeSaturation = 1f;
        public event Action PictureSettingsChanged;

        public int GetPictureValue(int channel) => (uint)channel < PictureChannelCount ? pictureValues[channel] : 0;
        internal int PictureSharpen => pictureValues[PictureToneRules.SharpenChannel];
        public bool IsPictureNeutral => PictureSharpen == 0 && PictureToneRules.IsNeutral(pictureValues);
        public bool MatchesTonePreset(PictureTone preset) => PictureToneRules.MatchesPreset(pictureValues, (int)preset);

        internal static bool CanPersistPictureSettings()
        {
            var net = ABPlayer.PlayerApp.GetNetworkManager();
            if (net != null && net.Connections.IsPreview) return false;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            if (!string.IsNullOrEmpty(XrReplay.FixtureOrigin) ||
                !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ABPLAYER_PREVIEW_ORIGIN")))
                return false;
#endif
            return true;
        }

        void LoadPictureSettings()
        {
            if (!CanPersistPictureSettings()) return;
            string saved = PlayerPrefs.GetString(PicturePrefsKey, "");
            PictureToneRules.TryParseSerialized(saved, pictureValues);
            pictureValues[PictureToneRules.SharpenChannel] = PictureToneRules.ClampSharpen(PlayerPrefs.GetInt(SharpenPrefsKey, 0));
        }

        void SavePictureSettings()
        {
            if (!CanPersistPictureSettings()) return;
            PlayerPrefs.SetString(PicturePrefsKey, PictureToneRules.Serialize(pictureValues));
            PlayerPrefs.SetInt(SharpenPrefsKey, PictureSharpen);
        }

        public void SetPictureValue(int channel, int value, bool persist = true)
        {
            if ((uint)channel >= PictureChannelCount) return;
            bool sharpen = channel == PictureToneRules.SharpenChannel;
            int clamped = sharpen ? PictureToneRules.ClampSharpen(value) : PictureToneRules.ClampValue(value);
            if (pictureValues[channel] == clamped) return;
#if ABPLAYER_PICO
            if (sharpen && persist && clamped > 0 && pictureValues[channel] == 0)
                loadingHud?.FirstEnable(PlaybackLoadingHud.Badge.Detail);
#endif
            pictureValues[channel] = clamped;
            if (sharpen) SyncNativePictureSharpen();
            else
            {
                SyncToneEnum();
                ApplyPictureTone();
            }
            if (persist) SavePictureSettings();
            PictureSettingsChanged?.Invoke();
        }

        public void SetPictureSettings(int brightness, int contrast, int temperature, int tint, bool persist = true) =>
            SetPictureSettings(brightness, contrast, temperature, tint, 0, persist);

        public void SetPictureSettings(int brightness, int contrast, int temperature, int tint, int saturation, bool persist = true)
        {
            pictureValues[0] = PictureToneRules.ClampValue(brightness);
            pictureValues[1] = PictureToneRules.ClampValue(contrast);
            pictureValues[2] = PictureToneRules.ClampValue(temperature);
            pictureValues[3] = PictureToneRules.ClampValue(tint);
            pictureValues[4] = PictureToneRules.ClampValue(saturation);
            SyncToneEnum();
            ApplyPictureTone();
            if (persist) SavePictureSettings();
            PictureSettingsChanged?.Invoke();
        }

        public void ResetPictureSettings()
        {
            pictureValues[PictureToneRules.SharpenChannel] = 0;
            SetPictureTone(PictureTone.Original);
        }

        public void SetPictureTone(PictureTone value)
        {
            switch (value)
            {
                case PictureTone.Warm:
                    SetPictureSettings(0, 0, 40, 0, 0);
                    break;
                case PictureTone.Cool:
                    SetPictureSettings(0, 0, -40, 0, 0);
                    break;
                default:
                    SetPictureSettings(0, 0, 0, 0, 0);
                    break;
            }
        }

        void SyncToneEnum()
        {
            Tone = MatchesTonePreset(PictureTone.Warm) ? PictureTone.Warm
                : MatchesTonePreset(PictureTone.Cool) ? PictureTone.Cool
                : PictureTone.Original;
        }

        void ApplyToneToVideoMaterial()
        {
            var material = Relighted.GetSpaitalVideoMaterial();
            if (!material) return;
            if (material.HasProperty("_VideoToneGain")) material.SetVector("_VideoToneGain", toneGain);
            if (material.HasProperty("_VideoToneOffset")) material.SetVector("_VideoToneOffset", toneOffset);
            if (material.HasProperty("_VideoSaturation")) material.SetFloat("_VideoSaturation", toneSaturation);
        }

        internal void SyncNativePictureSharpen(bool force = false)
        {
            if (!IsAndroidPlayer) return;
            int value = VideoEnhanceController.Instance?.SharpenPaused == true ? 0 : PictureSharpen;
            if ((force || lastSentSharpen != value) && CallPlayerApi("SetPictureSharpen", value))
                lastSentSharpen = value;
        }

        void SyncNativePictureSaturation(bool force = false)
        {
            if (!IsAndroidPlayer) return;
            if (!force && hasSentNativeSaturation && Mathf.Abs(toneSaturation - lastSentNativeSaturation) <= 0.0005f)
                return;
            if (CallPlayerApi("SetPictureSaturation", toneSaturation))
            {
                hasSentNativeSaturation = true;
                lastSentNativeSaturation = toneSaturation;
            }
        }

        void ApplyPictureTone()
        {
            PictureToneRules.ComputeToneVectors(
                pictureValues[0],
                pictureValues[1],
                pictureValues[2],
                pictureValues[3],
                pictureValues[4],
                out float gainR,
                out float gainG,
                out float gainB,
                out float off,
                out float satMul);
            toneGain = new Vector4(gainR, gainG, gainB, 1f);
            toneOffset = new Vector4(off, off, off, 0f);
            toneSaturation = satMul;
            ApplyToneToVideoMaterial();
            SyncNativePictureSaturation();
            SyncNativePictureSharpen();
            ApplyResolutionPaywallFlatAlpha();
            if (panoOverlay)
            {
                float w = panoOverlay.colorScale.w;
                panoOverlay.colorScale = toneGain * w;
                panoOverlay.colorOffset = toneOffset * w;
            }
        }
        private float _resolutionPaywallFlatAlpha = 1f;
        private float _controllerDragFlatAlpha = 1f;
        private float _videoSwitchFlatAlpha = 1f;
        private float _flatAlphaTarget = 1f;
        private float _flatAlphaSmoothed = 1f;
        private Coroutine _resolutionPaywallFlatFadeCoroutine;

        public AndroidJavaObject PlayerAPI
        {
            get
            {
                if (_playerAPI == null && Application.platform == RuntimePlatform.Android && !_playerApiInitialized)
                {
                    _playerApiInitialized = true;
                    try
                    {
                        _playerAPI = new AndroidJavaObject("com.abplayer.xr.PlayerAPI");
                    }
                    catch (Exception e)
                    {
                        Debug.LogWarning($"[MyVulkanSurfacePlugin] Failed to instantiate com.abplayer.xr.PlayerAPI: {e.Message}");
                    }
                }
                return _playerAPI;
            }
        }

        private void Awake()
        {
            Instance = this;
            if (ExternalTextureCreatedEvent == null)
                ExternalTextureCreatedEvent = new UnityEvent<Texture>();
            if (PlayingStatusChanged == null)
                PlayingStatusChanged = new UnityEvent();
            if (LoadingStatusChanged == null)
                LoadingStatusChanged = new UnityEvent();
            if (OnPlayedFiveSecondsEvent == null)
                OnPlayedFiveSecondsEvent = new UnityEvent();
            if (OnPlayedOneMinuteEvent == null)
                OnPlayedOneMinuteEvent = new UnityEvent();
            if (OnPlaybackEndedEvent == null)
                OnPlaybackEndedEvent = new UnityEvent();
            if (panoOverlayFadeInDuration <= 0f)
                panoOverlayFadeInDuration = 0.25f;
            if (FlatJavaCornerR <= 0f)
                FlatJavaCornerR = 0.08f;
            if (IsAndroidPlayer)
            {
                if (flatOverlayPreset) flatOverlayPreset.enabled = false;
                InitializePlayer();
                renderUpdate = GetUpdateTextureFunction();
                surfaceEvent = GetSurfaceEventBase();
                surfaceCommands = new CommandBuffer { name = "ABPlayer hardware video frame" };
            }
        }

        private void Start()
        {
            _videoProgressController = UnityEngine.Object.FindFirstObjectByType<VideoProgressController>(FindObjectsInactive.Include);
            _panoModeController = UnityEngine.Object.FindFirstObjectByType<PanoModeController>(FindObjectsInactive.Include);
            onDeviceDepth = GetComponent<OnDeviceDepthController>();
            if (!onDeviceDepth) onDeviceDepth = gameObject.AddComponent<OnDeviceDepthController>();
            LoadPictureSettings();
            LoadChromaKeyTuningPrefs();
            LoadRvmMattingPrefs();
            LoadQualityPreference();
            LoadSpeedPreference();
            SyncToneEnum();
            SyncStereoLayoutToMaterials();
            ApplyPictureTone();
#if ABPLAYER_PICO
            if (PicoDevice.Platform == HeadsetPlatformId.Pico4) picoFlatTier = 1;
            InitializePicoHdrState();
            if (IsAndroidPlayer)
            {
                CallPlayerApi("SetOnDevice3DSharpness", OnDeviceDepthController.PicoDepthSharpness);
                CallPlayerApi("SetPicoMono2StereoEnabled", OnDeviceDepthController.PicoUseNativeMono2Stereo);
            }
            if (IsAndroidPlayer && (IsPicoEmulator() || !flatOverlayPreset)) EnablePicoMeshOutput();
            else
#endif
            if (IsAndroidPlayer) InitFlatOverlay();
        }

        private void Update()
        {
#if ABPLAYER_PICO
            TickPicoHdrSessionProbe();
            if (panoRequested && _pendingFlatOverlay && !pendingFlatOverlayBoundRequested)
                CancelPendingPicoFlatOverlay();
            else if (_pendingFlatOverlay && pendingFlatOverlayEglBound && ((!FlatOverlayVisible && !picoWaitForQuad) || !HasFrame || panoRequested))
                PromotePendingPicoFlatOverlay();
            else if (_pendingFlatOverlay && pendingFlatOverlayEglBound && picoWaitForQuad && !_pendingFlatOverlay.HasSwappedFrame
                && Time.realtimeSinceStartupAsDouble - pendingFlatOverlayBoundAt > 3.0)
            {
                if (_pendingFlatOverlay.SurfaceFormat != HdrSurfaceFormat.Rgba8)
                {
                    RejectPicoLayer(_pendingFlatOverlay);
                }
                else
                {
                    CancelPendingPicoFlatOverlay();
                    BindFlat();
                }
            }
            else if (!panoRequested && !picoMeshOutput && !picoSceneRequested && _flatOverlay && !_pendingFlatOverlay && picoFlatBindingStolenByPending)
            {
                ReevaluatePicoHdrRoute(triggerSurfaceRebuild: true);
            }
            PicoVideoLayer.DrainRetiredWindows();
            // Keep the same decoder surface through passthrough, sweeps and
            // venues. The eye pass owns only the aperture and lighting. On
            // mesh-only devices the lighting buffer must still become full RGB.
            bool environment = !panoRequested && VirtualEnvironmentManager.RequiresUnderlayHolePunch;
            bool canAperture = VirtualEnvironmentManager.Instance.ScreenHole is { SupportsVideoAperture: true };
            bool quad = environment && IsAndroidPlayer && !picoMeshOutput && _flatOverlay &&
                PreferSceneQuad && canAperture;
            bool wantChromaAlpha = environment && IsPortraitPassthroughActive && canAperture;
            bool wantPanoAlpha = panoRequested && panoOverlay && IsSwan;
            bool alpha = PicoRoomFeature.RequestVideoAlpha((quad || wantChromaAlpha || wantPanoAlpha) && HasFrame && !picoSuspended);
            if (wantChromaAlpha && HasFrame && !picoSuspended && PicoRoomFeature.IsVideoAlphaRejected)
            {
                if (IsChromaKeyActive) OnChromaKeyShaderFailed("pico_projection_alpha_rejected");
                if (IsRvmMattingBusyOrActive) OnRvmShaderFailed("pico_projection_alpha_rejected");
                else FindFirstObjectByType<TopBarPanelView>(FindObjectsInactive.Include)?.ShowFeedback("当前环境不支持抠像透视层，已自动关闭抠像", 2.5f);
            }
            if (wantPanoAlpha && HasFrame && !picoSuspended && (PicoRoomFeature.IsVideoAlphaRejected || !PicoRoomFeature.IsFeatureActive))
            {
                Debug.LogWarning("[PicoHdr] B3110 Equirect video alpha unavailable/rejected; falling back to Vulkan panorama mesh");
                panoFade.Stop(this);
                panoFrameReady = panoSurfaceRouted = panoDeadlineArmed = false;
                panoVersion++;
                panoOverlay.Failed -= RejectPicoLayer;
                panoOverlay.enabled = false;
                Destroy(panoOverlay.gameObject);
                panoOverlay = null;
                picoPreferPanoramaMesh = true;
                StartPicoPanorama();
                SyncConfirmedPicoHdrDecision();
            }
            bool scene = environment && (!quad || (HasFrame && !picoSuspended && !alpha));
            // A native underlay cannot reveal the passthrough below it through eye-buffer depth alone.
            scene |= !panoRequested && !picoMeshOutput && Projection == VideoProjection.Flat && !IsPortraitPassthroughActive && EnvironmentScreenHole.RoomForeground;
            if (IsAndroidPlayer && scene != picoSceneRequested && CallPlayerApi("SetPicoSceneVideo",scene))
            {
                // Keep the last scene frame until the external window really
                // swaps again. The decoder and native depth engine stay live.
                picoWaitForQuad = !scene && !panoRequested && !picoMeshOutput && HasFrame && picoSceneLayout >= 0;
                picoSceneRequested = scene;
                if (scene) SetFlatOverlayVisible(false);
                ReevaluatePicoHdrRoute(triggerSurfaceRebuild: !scene);
            }
#endif
            TickPlayback();
            TickRvmExitSafety();
            if (IsAndroidPlayer && panoRequested && panoSurfaceRouted && !panoDeadlineArmed &&
                !double.IsPositiveInfinity(panoDeadline) && HasFrame && !IsLoading)
            {
                panoDeadline = Math.Min(panoDeadline, Time.realtimeSinceStartupAsDouble + 3.0);
                panoDeadlineArmed = true;
            }
            if (Time.realtimeSinceStartupAsDouble >= panoDeadline)
            {
#if ABPLAYER_PICO
                if (panoRequested && panoOverlay)
                {
                    RejectPicoLayer(panoOverlay);
                    return;
                }
#endif
                panoDeadline = double.PositiveInfinity;
                panoDeadlineArmed = false;
                panoSurfaceRouted = false;
                _panoModeController?.TryExitPanoMode();
                if (panoRequested) DisablePanoMode();
                CallPlayerApi("ExitPano", ++panoVersion);
                FinishPanoExit();
            }
#if !ABPLAYER_PICO
            if (IsAndroidPlayer && !flatOverlayFallbackTo3840 && !flatBound &&
                Time.realtimeSinceStartupAsDouble >= flatSurfaceFallbackDeadline)
            {
                flatSurfaceFallbackDeadline = double.PositiveInfinity;
                Debug.LogWarning("[MyVulkanSurfacePlugin] 5120x2160 flat OVROverlay timed out, falling back to 3840x2160");
                FallbackFlatOverlayTo3840();
            }
#endif
            if (IsAndroidPlayer && flatBound)
            {
                TickOnDevice3DAndroid();
                bool meshOwnsFlat = OnDevice3DMeshActive && !onDevice3DExiting;
                bool useFlat = !meshOwnsFlat && (!panoRequested || !panoOverlay || panoOverlay.colorScale.w < .99f);
#if ABPLAYER_PICO
                if (picoPanorama && picoPanorama.enabled && picoPanoramaAlpha >= .99f) useFlat = false;
#endif
                if (useFlat && !isFlatOverlayModeActive) EnableFlatOverlayMode();
                else if (!useFlat && isFlatOverlayModeActive)
                {
                    if (!meshOwnsFlat || onDevice3DMeshSettleFrames >= 2)
                        DisableFlatOverlayMode();
                }
                bool feed = ABPlayer.PlayerApp.GetViewModel()?.CurrentView.Value?.IsFeedStream == true;
                SetFlatOverlayVisible(!meshOwnsFlat && flatFrameReady && HasFrame && useFlat && !resumeTransitionActive && feed);
#if ABPLAYER_PICO
                if (_flatOverlay && _flatOverlay.HasSwappedFrame && !panoRequested && !PicoScenePanel &&
                    (_flatOverlay.hidden || _flatOverlay.colorScale.w <= 0) &&
                    Time.realtimeSinceStartupAsDouble >= picoVisibilityReportAt)
                {
                    picoVisibilityReportAt = Time.realtimeSinceStartupAsDouble + 3;
                    Debug.Log($"[PicoVideo] gate flat={flatFrameReady} frame={HasFrame} feed={feed} " +
                        $"use={useFlat} mesh={meshOwnsFlat} resume={resumeTransitionActive} env={VirtualEnvironmentManager.ScreenHiddenForTransition} " +
                        $"alpha={_resolutionPaywallFlatAlpha}/{_controllerDragFlatAlpha}/{_videoSwitchFlatAlpha}");
                }
#endif
            }
            else if (!UsesNativeDepthOverlay)
            {
                TickOnDevice3DMesh();
            }
            if (surfaceCommands != null) TickNativeSurface();
            if (IsAndroidPlayer && PlayIntent.Value && HighestResolutionWidth.Value == 0 && Time.unscaledTime >= nextResolutionReport)
            {
                nextResolutionReport = Time.unscaledTime + 1f;
                CallPlayerApi("ReportVideoHighestResolution");
            }
            if (isFlatOverlayModeActive)
            {
                _flatAlphaSmoothed = Mathf.MoveTowards(_flatAlphaSmoothed, _flatAlphaTarget, Time.unscaledDeltaTime * 4f);
                SyncFlatOverlayGeometryParameters(false);
                SyncFlatOverlayImmersiveParameters(false);
            }
        }

        private bool CallPlayerApi(string methodName, params object[] args)
        {
            var api = PlayerAPI;
            if (api == null) return false;
            try
            {
                if (args == null || args.Length == 0)
                    api.Call(methodName);
                else
                    api.Call(methodName, args);
                return true;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[MyVulkanSurfacePlugin] PlayerAPI.{methodName} failed: {e.Message}");
                return false;
            }
        }

        public void InitializePlayer()
        {
#if ABPLAYER_PICO
            CallPlayerApi("InitializePicoPlayer", gameObject.name, PicoDevice.Platform != HeadsetPlatformId.Pico4);
            SyncPicoFlatOrientation();
#else
            CallPlayerApi("InitializePlayer", gameObject.name);
#endif
            if (Mathf.Abs(PlaybackSpeed - 1f) >= 0.005f)
                CallPlayerApi("SetPlaybackSpeed", PlaybackSpeed);
            SyncNativePictureSaturation(force: true);
            SyncNativePictureSharpen(force: true);
#if ABPLAYER_PICO
            SyncNativePicoSdrColorCalibration(force: true);
#endif
            SyncChromaAndPanoAlignmentNative();
            SyncRvmMattingNative();
        }

#if ABPLAYER_PICO
        internal void SyncPicoFlatOrientation() => CallPlayerApi("SetPicoFlatFlipY", PicoUiOrientation.SurfaceFlipY);
#endif

        public void Play()
        {
            if (string.IsNullOrEmpty(currentTrackedPlaySessionId) || PlaybackError != null) return;
            if (!PlayIntent.Value && resumeTransitionActive) resumeDeadline = Time.realtimeSinceStartupAsDouble + (resumeGoal >= 0 ? 12 : 25);
            PlayIntent.Value = true;
            deadline = Time.realtimeSinceStartupAsDouble + 25;
            if (IsAndroidPlayer)
            {
                CallPlayerApi("Play");
                RefreshNativePlaybackState();
            }
            else { primaryDesktop?.SetPlaying(true); if (switchPending) secondaryDesktop?.SetPlaying(true); }
        }

        public void Pause()
        {
            PlayIntent.Value = false;
            if (IsAndroidPlayer && !string.IsNullOrEmpty(currentTrackedPlaySessionId)) CallPlayerApi("Pause");
            else { primaryDesktop?.SetPlaying(false); secondaryDesktop?.SetPlaying(false); retiringDesktop?.SetPlaying(false); }
            _isPlyaingByAndroid = false;
            SetPlaybackState(false, false);
        }

        public void TogglePlayPause()
        {
            if (PlayIntent.Value) Pause();
            else Play();
            PlayerApp.GetUIController()?.OnUserPauseChanged(!PlayIntent.Value);
        }

        public void StopAndReleaseDecoder() => StopSession();

        public void PlaySingleItem(string url, string contentId, string playSessionId)
        {
            StartPlayback(url, contentId, playSessionId);
        }

        public void PlaySingleItem(string url, string contentId, string playSessionId, IReadOnlyDictionary<string,string> headers)
            => StartPlayback(url, contentId, playSessionId, headers);

        public void PlaySingleItem(string url, string contentId, string playSessionId, IReadOnlyDictionary<string,string> headers, long startPositionMs)
            => StartPlayback(url, contentId, playSessionId, headers, startPositionMs);

        public void PlaySingleItemForQuest3Below(string url, string contentId, string playSessionId)
        {
            PlaySingleItem(url, contentId, playSessionId);
        }

        public void PlayDescriptor(PlaybackSourceDescriptor descriptor, string contentId, string playSessionId, long startPositionMs = 0)
            => StartPlaybackDescriptor(descriptor, contentId, playSessionId, startPositionMs);

        private static void BindVideoTextureToMaterials(Texture tex)
        {
            float sourceIsGamma = IsAndroidPlayer ? 1f : 0f;
            Material spatialMat = Relighted.GetSpaitalVideoMaterial();
            if (spatialMat != null)
            {
                var inst = Instance;
                Texture screenTex = (inst != null && inst.OnDevice3DMeshActive && inst.onDeviceDepth != null &&
                                     inst.onDeviceDepth.ActiveSyncedRgbTexture != null)
                    ? inst.onDeviceDepth.ActiveSyncedRgbTexture
                    : tex;
                spatialMat.mainTexture = screenTex;
                if (spatialMat.HasProperty("_SourceIsGamma"))
                    spatialMat.SetFloat("_SourceIsGamma", sourceIsGamma);
            }
            var border = Relighted.GetNearSampleBarTexture();
            if (border && border.material)
            {
                border.material.SetTexture("_Tex", tex);
                if (border.material.HasProperty("_SourceIsGamma"))
                    border.material.SetFloat("_SourceIsGamma", sourceIsGamma);
            }
            var average = Relighted.GetScreenAverageTexture();
            if (average && average.material && average.material.HasProperty("_SourceIsGamma"))
                average.material.SetFloat("_SourceIsGamma", sourceIsGamma);
            if (IsAndroidPlayer)
            {
                var sampleBar = Relighted.GetSampleBarTexture();
                if (sampleBar && sampleBar.material && sampleBar.material.HasProperty("_SourceIsGamma"))
                    sampleBar.material.SetFloat("_SourceIsGamma", sourceIsGamma);
            }
            Material glowMat = Relighted.GetGlowingMeshMaterial();
            if (glowMat && glowMat.HasProperty("_MainTex")) glowMat.mainTexture = tex;
        }

        public void StartSendingProgress() => CallPlayerApi("startSendingProgress");
        public void StopSendingProgress() => CallPlayerApi("stopSendingProgress");

        double lastSeekAt;
        long pendingSeekTargetMs = -1;
        public long EffectivePositionMs =>
            pendingSeekTargetMs >= 0 && Time.realtimeSinceStartupAsDouble - lastSeekAt < 2.0
                ? pendingSeekTargetMs
                : PositionMs;

        bool AcceptDecoderPosition(long positionMs)
        {
            if (pendingSeekTargetMs < 0) return true;
            if (Math.Abs(positionMs - pendingSeekTargetMs) > 350 && Time.realtimeSinceStartupAsDouble - lastSeekAt < .6)
                return false;
            pendingSeekTargetMs = -1;
            return true;
        }

        public bool StepSeekSeconds(float deltaSeconds)
        {
            if (!CanSeek || !HasFrame || resumeTransitionActive || PlaybackError != null ||
                currentTrackedDurationMs <= 0 || !float.IsFinite(deltaSeconds) || Mathf.Abs(deltaSeconds) < .001f)
                return false;
            if ((_videoProgressController && _videoProgressController.isDraggingSlider) ||
                (_panoModeController && _panoModeController.isDraggingSlider)) return false;
            double now = Time.realtimeSinceStartupAsDouble;
            long baseMs = pendingSeekTargetMs >= 0 && now - lastSeekAt < .6 ? pendingSeekTargetMs : PositionMs;
            long targetMs = Math.Clamp(baseMs + (long)Math.Round(deltaSeconds * 1000d), 0L, currentTrackedDurationMs);
            float targetNorm = (float)((double)targetMs / currentTrackedDurationMs);
            if (HasPartialSeekCap && deltaSeconds > 0f)
            {
                float baseNorm = (float)((double)baseMs / currentTrackedDurationMs);
                if (baseNorm >= MaxSeekProgress - 0.002f)
                {
                    var mgr = ABPlayer.PlayerApp.GetVideoPlayerManager();
                    string tip = mgr != null && mgr.CurrentDisplayMode == PlaybackDisplayMode.PcRtx3D
                        ? "3D 转换中，已到达当前已转进度（切 2D 可快进）"
                        : "兼容流正在生成，已到达当前可拖动进度";
                    UnityEngine.Object.FindFirstObjectByType<ABPlayer.TopBarPanelView>(FindObjectsInactive.Include)
                        ?.ShowFeedback(tip, 2.0f);
                    return false;
                }
                targetNorm = Mathf.Min(targetNorm, MaxSeekProgress);
            }
            SeekToPosition(targetNorm);
            return true;
        }

        public void SeekToPosition(float normalizedProgress)
        {
            if (!CanSeek || PlaybackError != null || !float.IsFinite(normalizedProgress)) return;
            ManualSeekCount++;
            ClearNativeSubtitleCues();
            if (!IsAndroidPlayer) desktopGeneration++;
            onDeviceDepth?.NotifySeekOrDiscontinuity();
            if (UsesNativeDepthOverlay && (onDevice3DRequested || OnDevice3DOverlayActive))
                CallPlayerApi("NotifyOnDevice3DDiscontinuity");
            float clamped = ClampSeekProgress(normalizedProgress);
            if (currentTrackedDurationMs > 0)
            {
                pendingSeekTargetMs = (long)Math.Round((double)clamped * currentTrackedDurationMs);
                lastSeekAt = Time.realtimeSinceStartupAsDouble;
                NotifySecondaryOfPrimarySeek(pendingSeekTargetMs);
                PrimarySeekRequested?.Invoke(pendingSeekTargetMs);
                // Preview the requested time. PositionMs stays on the decoder clock until the seek lands.
                _videoProgressController?.UpdateTimeDisplay(pendingSeekTargetMs,currentTrackedDurationMs);
                _panoModeController?.UpdateTimeDisplay(pendingSeekTargetMs,currentTrackedDurationMs);
            }
            if (IsAndroidPlayer)
            {
                if (HasPartialSeekCap && pendingSeekTargetMs >= 0) CallPlayerApi("SeekToPositionMs", pendingSeekTargetMs);
                else CallPlayerApi("SeekToPosition", clamped);
            }
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            else if (desktopHls != null)
            {
                if (HasPartialSeekCap && pendingSeekTargetMs >= 0) desktopHls.SeekSeconds(pendingSeekTargetMs / 1000d);
                else desktopHls.Seek(clamped);
            }
#endif
            else if (desktopPlayer && desktopPlayer.canSetTime && desktopPlayer.length > 0)
                desktopPlayer.time = desktopPlayer.length * clamped;
            if (_videoProgressController != null)
            {
                _videoProgressController.UpdateProgressFromNative(clamped);
            }
            if (_panoModeController != null)
            {
                _panoModeController.UpdateProgressFromNative(clamped);
            }
        }

        public void SeekToPositionMs(long targetMs)
        {
            if (!CanSeek) return;
            SeekTrackToMs(targetMs);
        }

        // PlayerAPI also supports a zero-position restart for non-seekable VOD.
        internal void RestartFromBeginning() => SeekTrackToMs(0L);

        void SeekTrackToMs(long targetMs)
        {
            if (PlaybackError != null || targetMs < 0) return;
            ClearNativeSubtitleCues();
            if (!IsAndroidPlayer) desktopGeneration++;
            onDeviceDepth?.NotifySeekOrDiscontinuity();
            if (IsAndroidPlayer && (onDevice3DRequested || OnDevice3DOverlayActive))
                CallPlayerApi("NotifyOnDevice3DDiscontinuity");
            long clampedMs = currentTrackedDurationMs > 0 ? Math.Clamp(targetMs, 0L, currentTrackedDurationMs) : targetMs;
            pendingSeekTargetMs = clampedMs;
            lastSeekAt = Time.realtimeSinceStartupAsDouble;
            NotifySecondaryOfPrimarySeek(pendingSeekTargetMs);
            PrimarySeekRequested?.Invoke(pendingSeekTargetMs);
            if (currentTrackedDurationMs > 0)
            {
                _videoProgressController?.UpdateTimeDisplay(clampedMs, currentTrackedDurationMs);
                _panoModeController?.UpdateTimeDisplay(clampedMs, currentTrackedDurationMs);
                float norm = Mathf.Clamp01((float)((double)clampedMs / currentTrackedDurationMs));
                _videoProgressController?.UpdateProgressFromNative(norm);
                _panoModeController?.UpdateProgressFromNative(norm);
            }
            if (IsAndroidPlayer) CallPlayerApi("SeekToPositionMs", clampedMs);
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            else if (desktopHls != null) desktopHls.SeekSeconds(clampedMs / 1000d);
#endif
            else if (desktopPlayer && desktopPlayer.canSetTime)
                desktopPlayer.time = clampedMs / 1000d;
        }

        public void SeekToPositionForResume(float normalizedProgress)
        {
            if (!resumeTransitionActive || !CanSeek || resumeGoal >= 0 || !float.IsFinite(normalizedProgress)) return;
            resumeGoal = Mathf.Clamp01(normalizedProgress);
            resumeDeadline = Time.realtimeSinceStartupAsDouble + 12;
            if (IsAndroidPlayer)
            {
                if (!CallPlayerApi("SeekToPositionForResume", resumeGoal)) FailResume("failed");
            }
            else SeekToPosition(resumeGoal);
        }

        public void StartSendingTimeUpdate() => CallPlayerApi("startSendingTimeUpdate");
        public void StopSendingTimeUpdate() => CallPlayerApi("stopSendingTimeUpdate");
        public void SetBitrateToHighest() => CallPlayerApi("SetBitrateToHighest");
        public void SetBitrateToLowest() => CallPlayerApi("SetBitrateToLowest");
        public enum VideoProjection { Flat, Equirect180, Equirect360 }
        public VideoProjection Projection { get; private set; }
        bool vr180Preview => Projection != VideoProjection.Flat;
        Rect PanoDestination => Projection == VideoProjection.Equirect360 ? new Rect(0, 0, 1, 1) : new Rect(.25f, 0, .5f, 1);
        float lastFlatHeight = -1f, lastFlatAspect = -1f, lastFlatImmersive = -1f, lastFlatSlider = -1f, lastFlatRelightBlend = -1f, lastFlatOutwardPad = -1f;
        bool lastFlatEnvHoleMode, lastFlatRoomWindows, lastFlatFixed, lastFlatFeatherEnabled;
        bool flatEnvHoleModeInitialized;
        public void SetVr180FlatPreviewEnabled(bool enabled) => SetProjection(enabled ? VideoProjection.Equirect180 : VideoProjection.Flat);

        // Always start with the unmodified per-eye aspect. Changing packing, quality
        // or projection must never scale a value that has already been corrected.
        internal void RefreshDisplayAspect()
        {
            float aspect = lastNativeAspect;
            if (vr180Preview) aspect = 14f / 9f;
            else if (aspect <= .01f || !float.IsFinite(aspect)) aspect = 16f / 9f;
            else if (StereoLayout != 0)
            {
                var manager = PlayerApp.GetVideoPlayerManager();
                if (manager) aspect = manager.FlatStereoAspect(aspect);
            }
            AspectRatio.Value = aspect;
        }

        public void SetProjection(VideoProjection projection)
        {
            if (projection != VideoProjection.Flat && (onDevice3DRequested || OnDevice3DActive))
                RequestOnDevice3D(false, immediateExit: true);
            if ((projection == VideoProjection.Equirect360 || (projection == VideoProjection.Equirect180 && !RvmMatting.Vr180PopOutEnabled))
                && IsRvmMattingBusyOrActive)
                ForceAbortRvmMatting("projection_unsupported");
            Projection = projection;
            RefreshDisplayAspect();
            CallPlayerApi("SetProjection", (int)projection);
            ApplyPanoEyeRects();
            FormatChanged?.Invoke();
        }

        public static Quaternion RollFreeRotation(Vector3 forward, Quaternion fallback, float pitchLimitDeg = 85f)
        {
            if (forward.sqrMagnitude < 1e-6f) return fallback;
            Vector3 dir = forward.normalized;
            float horiz = Mathf.Sqrt(dir.x * dir.x + dir.z * dir.z);
            float pitchDeg;
            float yawDeg;
            if (horiz < Mathf.Cos(pitchLimitDeg * Mathf.Deg2Rad) + 1e-5f)
            {
                Vector3 fbFwd = fallback * Vector3.forward;
                float fbHoriz = Mathf.Sqrt(fbFwd.x * fbFwd.x + fbFwd.z * fbFwd.z);
                yawDeg = fbHoriz > 1e-4f ? Mathf.Atan2(fbFwd.x, fbFwd.z) * Mathf.Rad2Deg : 0f;
                pitchDeg = Mathf.Sign(dir.y) * pitchLimitDeg;
            }
            else
            {
                yawDeg = Mathf.Atan2(dir.x, dir.z) * Mathf.Rad2Deg;
                pitchDeg = Mathf.Clamp(Mathf.Asin(Mathf.Clamp(dir.y, -1f, 1f)) * Mathf.Rad2Deg, -pitchLimitDeg, pitchLimitDeg);
            }
            return Quaternion.Euler(-pitchDeg, yawDeg, 0f);
        }

        Transform ResolvePanoEye()
        {
            if (_panoModeController && _panoModeController.centerEyeAnchor) return _panoModeController.centerEyeAnchor;
            var rig = ABPlayer.Interaction.CommonData.GetOVRCameraRig();
            if (rig && rig.centerEyeAnchor) return rig.centerEyeAnchor;
            return Camera.main ? Camera.main.transform : null;
        }

        public void SetPanoZoom(float zoom)
        {
            if (!float.IsFinite(zoom)) return;
            float clamped = Mathf.Clamp(zoom, PanoZoomMin, PanoZoomMax);
            if (Mathf.Abs(PanoZoom - clamped) < 0.0005f) return;
            PanoZoom = clamped;
            CallPlayerApi("SetPanoZoom", PanoZoom);
            ApplyPanoEyeRects();
            FormatChanged?.Invoke();
        }

        public void SetPanoDisparity(float disparity)
        {
            if (!float.IsFinite(disparity)) return;
            float clamped = Mathf.Clamp(disparity, PanoDisparityMin, PanoDisparityMax);
            bool changed = Mathf.Abs(PanoDisparity - clamped) >= 0.00001f;
            PanoDisparity = clamped;
            CallPlayerApi("SetPanoDisparity", PanoDisparity);
            CallPlayerApi("SetPanoZoom", PanoZoom);
            // Keep flat 3D disparity in sync from one single source of truth so resets & switches never leak.
            SetFlatHorizontalDisparityAdjustment(Mathf.Clamp(0.015f + PanoDisparity, 0f, 0.05f));
            if (changed) FormatChanged?.Invoke();
        }

        void ApplyPanoEyeRects()
        {
            if (!panoOverlay || !panoRequested) return;
            if (IsAndroidPlayer && !panoFrameReady) return;
            // True 3D ray-sphere distance zoom runs inside FlatVideo.frag (uPanoZoom);
            // keep full-resolution per-eye equirect rects intact for distortion-free projection.
            Rect baseDest = PanoDestination;
            SetEyeRects(panoOverlay, baseDest);
        }

        // The input router can pass successive controller rays without moving the
        // decoder or its surface. Rebuild from forward/up so repeated drags retain zero roll.
        [UnityEngine.Scripting.Preserve]
        public void RotatePanorama(Vector3 previousRay, Vector3 currentRay)
        {
            if (!panoRequested || previousRay.sqrMagnitude < .0001f || currentRay.sqrMagnitude < .0001f) return;
            Vector3 heading = Quaternion.FromToRotation(previousRay.normalized, currentRay.normalized) * (panoOrientation * Vector3.forward);
            panoOrientation = RollFreeRotation(heading, panoOrientation, 85f);
            if (panoOverlay) panoOverlay.transform.rotation = panoOrientation;
            PanoramaOrientationChanged?.Invoke();
        }

        public void NudgePanorama(float yawDeg, float pitchDeg)
        {
            if (!panoRequested || !float.IsFinite(yawDeg) || !float.IsFinite(pitchDeg)) return;
            Vector3 fwd = panoOrientation * Vector3.forward;
            float horiz = Mathf.Sqrt(fwd.x * fwd.x + fwd.z * fwd.z);
            float curYaw = horiz > 1e-4f ? Mathf.Atan2(fwd.x, fwd.z) * Mathf.Rad2Deg : 0f;
            float curPitch = Mathf.Asin(Mathf.Clamp(fwd.y, -1f, 1f)) * Mathf.Rad2Deg;
            float nextYaw = curYaw + yawDeg;
            float nextPitch = Mathf.Clamp(curPitch + pitchDeg, -85f, 85f);
            panoOrientation = Quaternion.Euler(-nextPitch, nextYaw, 0f);
            if (panoOverlay) panoOverlay.transform.rotation = panoOrientation;
            PanoramaOrientationChanged?.Invoke();
        }

        public void ResetPanoramaDirection()
        {
            panoOrientation = panoAnchorRotation;
            if (panoOverlay) panoOverlay.transform.rotation = panoOrientation;
            PanoramaOrientationChanged?.Invoke();
        }

        readonly Tween panoFade = new();
        public void AlignPanoToGaze(Transform eye)
        {
            if (!eye) return;
            panoAnchorPosition = eye.position;
            panoAnchorRotation = RollFreeRotation(eye.forward, panoAnchorRotation, 85f);
            panoOrientation = panoAnchorRotation;
            if (panoOverlay) panoOverlay.transform.SetPositionAndRotation(panoAnchorPosition, panoOrientation);
            PanoramaOrientationChanged?.Invoke();
        }

        public void AlignPanoForward(Transform eye) => AlignPanoToGaze(eye);

        public void EnablePanoMode()
        {
            if (onDevice3DRequested || OnDevice3DActive) ForceAbortOnDevice3D();
            if (panoRequested) return;
            panoRequested = true;
            panoVersion++;
            panoSurfaceRouted = false;
            panoDeadlineArmed = false;
            panoFrameReady = false;
            IsPanoMode.Value = true;
            Transform eye = ResolvePanoEye();
            if (eye) AlignPanoToGaze(eye);
            FormatChanged?.Invoke();
            if (!IsAndroidPlayer) return;
            // Allow generous initial decode/buffering time; once HasFrame && !IsLoading && routed, enforce 3s surface deadline.
            panoDeadline = Time.realtimeSinceStartupAsDouble + 20.0;
            panoFade.Stop(this);
            CallPlayerApi("SetPanoDisparity", PanoDisparity);
            CallPlayerApi("SetPanoZoom", PanoZoom);
            SyncChromaAndPanoAlignmentNative();
            panoPlatform = ResolveHeadsetPlatform();
#if ABPLAYER_PICO
            if (PreferPicoPanoramaMesh())
            {
                StartPicoPanorama();
                return;
            }
#endif
            if (panoOverlay)
            {
                panoOverlay.transform.SetPositionAndRotation(panoAnchorPosition, panoOrientation);
                if (panoOverlay.externalSurfaceObject != IntPtr.Zero) BindPano(panoOverlay);
                return;
            }
            CreatePanoSurface(DesiredPanoWidth);
        }

        static HeadsetPlatformId ResolveHeadsetPlatform()
        {
#if ABPLAYER_PICO
            if (Application.platform == RuntimePlatform.Android && !Application.isEditor)
                return PicoDevice.Platform;
#endif
            var enhance = VideoEnhanceController.Instance;
            if (enhance != null && enhance.PlatformProfile != null)
                return enhance.PlatformProfile.PlatformId;
#if ABPLAYER_PICO
            return HeadsetPlatformId.PicoSpacePro;
#else
            return HeadsetPlatformId.Quest3;
#endif
        }

        int DesiredPanoWidth
        {
            get
            {
                int width = StereoAspect.PanoSurfaceWidth(panoPlatform,
                    Projection == VideoProjection.Equirect180, StereoLayout, ActiveVideoWidth, ActiveVideoHeight);
#if ABPLAYER_PICO
                if (picoPanoTier != 0 && width > 3840) width = 3840;
#endif
                return width;
            }
        }

        internal void DestroyRetiringPanoOverlay()
        {
            if (!retiringPanoOverlay) return;
#if ABPLAYER_PICO
            retiringPanoOverlay.Failed -= RejectPicoLayer;
            retiringPanoOverlay.enabled = false;
#endif
            Destroy(retiringPanoOverlay.gameObject);
            retiringPanoOverlay = null;
        }

        void CreatePanoSurface() => CreatePanoSurface(DesiredPanoWidth);

        void CreatePanoSurface(int width)
        {
            var host = new GameObject("PanoModeOverlay");
            host.SetActive(false);
            host.transform.SetParent(transform, false);
            host.transform.SetPositionAndRotation(panoAnchorPosition, panoOrientation);
            var layer = host.AddComponent<VideoLayer>();
            panoOverlay = layer;
#if ABPLAYER_PICO
            layer.Panorama = true;
            layer.Failed += RejectPicoLayer;
            layer.externalSurfaceWidth = width;
            layer.externalSurfaceHeight = width / 2;
            layer.Destination = PanoDestination;
            ApplyPicoHdrToPanoLayer(layer);
#else
            layer.currentOverlayType = OVROverlay.OverlayType.Underlay;
            layer.currentOverlayShape = OVROverlay.OverlayShape.Equirect;
            layer.isExternalSurface = true;
            layer.externalSurfaceWidth = width;
            layer.externalSurfaceHeight = width / 2;
            layer.compositionDepth = -1;
            layer.overrideTextureRectMatrix = true;
            layer.overridePerLayerColorScaleAndOffset = true;
            layer.SetSrcDestRects(Rect.zero, Rect.zero, Rect.zero, Rect.zero);
#endif
            layer.colorScale = Vector4.zero;
            layer.externalSurfaceObjectCreated += () => BindPano(layer);
            host.SetActive(true);
        }

        public void DisablePanoMode()
        {
            panoRequested = false;
            panoSurfaceRouted = false;
            panoDeadlineArmed = false;
            panoFrameReady = false;
            IsPanoMode.Value = false;
            if (Projection == VideoProjection.Flat && StereoLayout != 0) RefreshDisplayAspect();
            FormatChanged?.Invoke();
            if (!IsAndroidPlayer) return;
            int version = ++panoVersion;
            panoDeadline = Time.realtimeSinceStartupAsDouble + Math.Max(.5f, panoOverlayFadeOutDuration) + 1;
            DestroyRetiringPanoOverlay();
#if ABPLAYER_PICO
            StopPicoPanorama();
            ReevaluatePicoHdrRoute(triggerSurfaceRebuild: false);
#endif
            if (!panoOverlay) { CallPlayerApi("ExitPano", version); return; }
            var layer = panoOverlay;
            float from = layer.colorScale.w;
            panoFade.Play(this, panoOverlayFadeOutDuration, t =>
            {
                if (!layer) return;
                float a = Mathf.Lerp(from, 0f, t);
                layer.colorScale = toneGain * a;
                layer.colorOffset = toneOffset * a;
                if (t >= 1f && !panoRequested && version == panoVersion) CallPlayerApi("ExitPano", version);
            });
        }

        void BindPano(VideoLayer layer)
        {
            if (!panoRequested || layer != panoOverlay || layer.externalSurfaceObject == IntPtr.Zero) return;
            using var surface = new AndroidJavaObject(layer.externalSurfaceObject);
#if ABPLAYER_PICO
            if (!BindPicoSurface(layer, surface)) return;
#else
            CallPlayerApi("RoutePano", surface, panoVersion);
#endif
            panoSurfaceRouted = true;
            if (HasFrame && !IsLoading)
            {
                panoDeadline = Time.realtimeSinceStartupAsDouble + 3.0;
                panoDeadlineArmed = true;
            }
        }

        public void InitFlatOverlay()
        {
            if (!flatOverlayPreset || _flatOverlay) return;
            // MainContentRoot is deactivated on navigation. Its transform is a placement template.
            // The decoder must keep the same native window across Search -> Feed.
            var source = FlatScreenAnchorTransform;
            if (!source) source = flatOverlayPreset.transform;
            float initRadius = ScreenCurvature.ResolveEffectiveRadius(source);
            var desiredShape = initRadius > 0f ? OVROverlay.OverlayShape.Cylinder : OVROverlay.OverlayShape.Quad;
            _flatOverlayGameObject = Instantiate(flatOverlayPreset.gameObject);
            _flatOverlayGameObject.name = "ABPlayer Flat Video Surface";
            _flatOverlay = _flatOverlayGameObject.GetComponent<VideoLayer>();
#if ABPLAYER_PICO
            _flatOverlay.Failed += RejectPicoLayer;
            flatOverlayActiveShape = desiredShape;
            ActiveFlatCurveRadius = initRadius;
            ConfigurePicoFlatLayer(_flatOverlay, initRadius > 0f, picoFlatTier, picoFlatSourceRank);
#else
            _flatOverlay.isDynamic = false;
            _flatOverlay.currentOverlayShape = desiredShape;
            flatOverlayActiveShape = desiredShape;
            ActiveFlatCurveRadius = initRadius;
            _flatOverlay.externalSurfaceWidth = flatOverlayFallbackTo3840 ? FlatOverlayFallbackWidth : FlatOverlaySurfaceWidth;
            _flatOverlay.externalSurfaceHeight = flatOverlayFallbackTo3840 ? FlatOverlayFallbackHeight : FlatOverlaySurfaceHeight;
            _flatOverlay.useAutomaticFiltering = false;
            _flatOverlay.useEfficientSharpen = false;
            _flatOverlay.useExpensiveSharpen = false;
            _flatOverlay.useExpensiveSuperSample = false;
            _flatOverlay.useBicubicFiltering = false;
            _flatOverlay.useEfficientSupersample = true;
            _flatOverlay.overrideTextureRectMatrix = true;
            _flatOverlay.overridePerLayerColorScaleAndOffset = true;
#endif
            SetEyeRects(_flatOverlay, new Rect(0, 0, 1, 1));
            _flatOverlay.externalSurfaceObjectCreated += BindFlat;
            SetFlatOverlayVisible(false);
            SyncFlatTransform();
            _flatOverlayGameObject.SetActive(true);
            _flatOverlay.enabled = true;
            if (_flatOverlay.externalSurfaceObject != IntPtr.Zero) BindFlat();
#if !ABPLAYER_PICO
            if (IsAndroidPlayer && !flatBound && !flatOverlayFallbackTo3840 && !flat5120Confirmed)
                flatSurfaceFallbackDeadline = Time.realtimeSinceStartupAsDouble + 2.0;
#endif
            ApplyResolutionPaywallFlatAlpha();
        }

        void LateUpdate()
        {
            SyncFlatTransform();
#if ABPLAYER_PICO
            if (picoPanorama) SyncPicoPanorama();
#endif
            if (panoRequested && panoOverlay)
            {
                Transform eye = ResolvePanoEye();
                if (eye) panoAnchorPosition = eye.position;
                panoOverlay.transform.SetPositionAndRotation(panoAnchorPosition, panoOrientation);
                if (retiringPanoOverlay)
                    retiringPanoOverlay.transform.SetPositionAndRotation(panoAnchorPosition, panoOrientation);
                // Dimensions may arrive after entry or change with the track. Keep the old surface until the new one presents.
                if (panoFrameReady && ActiveVideoWidth > 0 && ActiveVideoHeight > 0
                    && panoOverlay.externalSurfaceWidth != DesiredPanoWidth)
                {
                    panoFade.Stop(this);
                    DestroyRetiringPanoOverlay();
#if ABPLAYER_PICO
                    panoOverlay.Failed -= RejectPicoLayer;
#endif
                    retiringPanoOverlay = panoOverlay;
                    panoOverlay = null;
                    panoVersion++;
                    panoSurfaceRouted = panoFrameReady = panoDeadlineArmed = false;
                    panoDeadline = Time.realtimeSinceStartupAsDouble + 3.0;
                    CreatePanoSurface(DesiredPanoWidth);
                }
            }
            if (isFlatOverlayModeActive)
            {
                SyncFlatMonoHalfState(false);
                Relighted.Instance?.syncShaderVariable?.Sync();
                SyncFlatOverlayGeometryParameters(false);
                SyncFlatOverlayImmersiveParameters(false);
            }
#if !ABPLAYER_PICO
            else if (flatMonoHalfSentAllowed || flatUsesMonoHalfRects)
            {
                SyncFlatMonoHalfState(false);
            }
#endif
        }

        internal float ResolveDisplayedFlatCurveRadius(Transform screen, Transform eye = null)
        {
            float desired = ScreenCurvature.ResolveEffectiveRadius(screen, eye);
#if ABPLAYER_PICO
            return ScreenCurvatureRules.ResolveDisplayedOverlayRadius(
                desired,
                flatOverlayActiveShape == OVROverlay.OverlayShape.Cylinder,
                _pendingFlatOverlay != null && _flatOverlay != null,
                ActiveFlatCurveRadius);
#else
            return desired;
#endif
        }

        internal void SyncFlatTransform()
        {
            if (!_flatOverlay || !flatOverlayPreset) return;
            var source = FlatScreenAnchorTransform;
            if (!source) return;
            float radius = ScreenCurvature.ResolveEffectiveRadius(source);
            var desiredShape = radius > 0f ? OVROverlay.OverlayShape.Cylinder : OVROverlay.OverlayShape.Quad;
#if ABPLAYER_PICO
            ResolvePicoFlatSurfaceDimensions(picoFlatSourceRank, picoFlatTier, out int desiredW, out int desiredH);
            bool sizeMismatch = IsAndroidPlayer && !picoMeshOutput &&
                (_flatOverlay.externalSurfaceWidth != desiredW || _flatOverlay.externalSurfaceHeight != desiredH);
            if (_pendingFlatOverlay != null && pendingFlatOverlayEglBound &&
                !picoWaitForQuad && !pendingCandidateHdrTransfer.HasValue &&
                Time.realtimeSinceStartupAsDouble - pendingFlatOverlayBoundAt > 0.25)
            {
                PromotePendingPicoFlatOverlay();
            }
#endif
            if ((desiredShape != flatOverlayActiveShape
#if ABPLAYER_PICO
                || sizeMismatch
#endif
                ) && !rebuildingFlatOverlayShape)
            {
                if (IsAndroidPlayer)
                {
#if ABPLAYER_PICO
                    if (CanStagePicoFlatHandoff())
                    {
                        BeginPicoFlatSurfaceHandoff(picoFlatTier, picoFlatSourceRank, desiredShape, source, radius);
                    }
                    else
                    {
                        RebuildFlatOverlayForShape();
                        return;
                    }
#else
                    RebuildFlatOverlayForShape();
                    return;
#endif
                }
                else
                {
#if ABPLAYER_PICO
                    _flatOverlay.Cylinder = radius > 0f;
#else
                    _flatOverlay.currentOverlayShape = desiredShape;
#endif
                    flatOverlayActiveShape = desiredShape;
                }
            }
#if ABPLAYER_PICO
            else if (_pendingFlatOverlay != null &&
                     (pendingFlatOverlayShape != desiredShape || pendingFlatOverlaySourceRank != picoFlatSourceRank) &&
                     !pendingFlatOverlayBoundRequested)
            {
                CancelPendingPicoFlatOverlay();
                ReevaluatePicoHdrRoute(triggerSurfaceRebuild: true);
            }

            if (_pendingFlatOverlay != null && pendingFlatOverlayShape == desiredShape)
            {
                float pendingRadius = pendingFlatOverlayShape == OVROverlay.OverlayShape.Cylinder ? radius : 0f;
                ScreenCurvature.ComputeOverlayPose(source, pendingRadius, out Vector3 pPos, out Quaternion pRot, out Vector3 pScale);
                _pendingFlatOverlay.transform.SetPositionAndRotation(pPos, pRot);
                _pendingFlatOverlay.transform.localScale = pScale;
            }

            float displayedRadius = ScreenCurvatureRules.ResolveDisplayedOverlayRadius(
                radius,
                flatOverlayActiveShape == OVROverlay.OverlayShape.Cylinder,
                _pendingFlatOverlay != null,
                ActiveFlatCurveRadius);
            ActiveFlatCurveRadius = displayedRadius;
            ScreenCurvature.ComputeOverlayPose(source, displayedRadius, out Vector3 pos, out Quaternion rot, out Vector3 scale);
#else
            ActiveFlatCurveRadius = radius;
            ScreenCurvature.ComputeOverlayPose(source, radius, out Vector3 pos, out Quaternion rot, out Vector3 scale);
#endif
            _flatOverlay.transform.SetPositionAndRotation(pos, rot);
            _flatOverlay.transform.localScale = scale;
        }

        void RebuildFlatOverlayForShape()
        {
#if ABPLAYER_PICO
            if (rebuildingFlatOverlayShape || !IsAndroidPlayer || !flatOverlayPreset || picoMeshOutput || !_flatOverlay) return;
            rebuildingFlatOverlayShape = true;
            try
            {
                RebuildPicoFlatSurface(picoFlatTier);
            }
            finally
            {
                rebuildingFlatOverlayShape = false;
            }
#else
            if (rebuildingFlatOverlayShape || !IsAndroidPlayer || !flatOverlayPreset) return;
            rebuildingFlatOverlayShape = true;
            try
            {
                bool wasVisible = FlatOverlayVisible;
                flatUsesMonoHalfRects = false;
                flatMonoHalfSentAllowed = false;
                waitingForFlatStereoPackingAck = false;
                flatStereoPackingAckDeadline = double.PositiveInfinity;
                CallPlayerApi("ClearFlatOVRSurface");
                if (_flatOverlay)
                {
                    _flatOverlay.externalSurfaceObjectCreated -= BindFlat;
                    _flatOverlay.enabled = false;
                }
                if (_flatOverlayGameObject)
                {
                    _flatOverlayGameObject.SetActive(false);
                    Destroy(_flatOverlayGameObject);
                    _flatOverlayGameObject = null;
                }
                _flatOverlay = null;
                flatBound = false;
                flatFrameReady = false;
                flatSurfaceFallbackDeadline = double.PositiveInfinity;
                InitFlatOverlay();
                if (wasVisible)
                    SetFlatOverlayVisible(true);
                if (wasVisible && isFlatOverlayModeActive)
                    ConfigureFlatSampling();
            }
            finally
            {
                rebuildingFlatOverlayShape = false;
            }
#endif
        }

        void SyncStereoLayoutToMaterials()
        {
            float eyeSwap = (VideoTextureLayout != 0 && StereoEyesSwapped) ? 1f : 0f;
            foreach (var material in new[] { Relighted.GetSpaitalVideoMaterial(), Relighted.GetSptialVideoGlowingMaterial(), Relighted.GetGlowingMeshMaterial() })
            {
                if (!material) continue;
                if (material.HasProperty("_StereoLayout")) material.SetFloat("_StereoLayout", VideoTextureLayout);
                if (material.HasProperty("_StereoEyeSwap")) material.SetFloat("_StereoEyeSwap", eyeSwap);
            }
            ApplyToneToVideoMaterial();
            var border = Relighted.GetNearSampleBarTexture();
            if (border && border.material) border.material.SetFloat("_StereoLayout", VideoTextureLayout);
        }

        public void SetStereoLayout(int mode)
        {
            mode = Mathf.Clamp(mode, 0, 2);
            int prevMode = StereoLayout;
            bool changed = prevMode != mode;
            StereoLayout = mode;
            if (mode != 0 && (onDevice3DRequested || OnDevice3DActive))
                RequestOnDevice3D(false, immediateExit: true);
            if (changed && IsAndroidPlayer && !string.IsNullOrEmpty(CurrentTrackId))
            {
#if ABPLAYER_PICO
                int targetPacking = mode == 0 ? 1 : 2;
                if ((prevMode == 0) != (mode == 0) && ShouldUsePicoPackingVeil(targetPacking))
                {
                    string track = CurrentTrackId;
                    int targetMode = mode;
                    EnsurePicoPackingVeil().BeginTransition(targetPacking, () =>
                    {
                        if (CurrentTrackId == track && StereoLayout == targetMode)
                            CallPlayerApi("SetStereoLayout", track, targetMode);
                    });
                }
                else
#endif
                CallPlayerApi("SetStereoLayout", CurrentTrackId, mode);
            }
            if (changed && !IsAndroidPlayer && VideoTexture && VideoTexture.height > 0)
            {
                lastNativeAspect = (float)VideoTexture.width / VideoTexture.height * (mode == 1 ? .5f : mode == 2 ? 2f : 1f);
                RefreshDisplayAspect();
            }
            SyncStereoLayoutToMaterials();
            SyncFlatMonoHalfState(false);
            if (_flatOverlay) SetEyeRects(_flatOverlay, new Rect(0, 0, 1, 1));
            if (changed && isFlatOverlayModeActive)
            {
                ConfigureFlatSampling();
                SyncFlatOverlayGeometryParameters(false);
            }
            if (changed) ApplyResolutionPaywallFlatAlpha();
            if (panoOverlay && panoRequested)
                ApplyPanoEyeRects();
            if (changed) FormatChanged?.Invoke();
        }

        public void NotifyFormatChanged() => FormatChanged?.Invoke();

        void SetEyeRects(VideoLayer overlay, Rect dest)
        {
#if ABPLAYER_PICO
            overlay.Destination = dest;
#else
            if (overlay == _flatOverlay && flatUsesMonoHalfRects)
                overlay.SetSrcDestRects(new Rect(0, 0, .5f, 1), new Rect(0, 0, .5f, 1), dest, dest);
            else
                overlay.SetSrcDestRects(new Rect(0, 0, .5f, 1), new Rect(.5f, 0, .5f, 1), dest, dest);
#endif
        }

#if ABPLAYER_PICO
        // The PICO surface already shares one full-width mono image between eyes.
        // PXR switches packing on the first successful swap, without Quest source rects.
        internal void SyncFlatMonoHalfState(bool force = false) { }
#else
        bool WantFlatMonoHalf() => ComputeShouldUseFlatMonoHalf(
            IsAndroidPlayer,
            isFlatOverlayModeActive,
            Projection == VideoProjection.Flat,
            StereoLayout,
            onDevice3DRequested,
            OnDevice3DOverlayActive,
            onDevice3DExiting,
            stereoUpgradeHandoffActive,
            switchPending && secondaryLayout != 0);

        internal void SyncFlatMonoHalfState(bool force = false)
        {
            if (!IsAndroidPlayer) return;
            bool wantMonoHalf = WantFlatMonoHalf();
            if (wantMonoHalf)
            {
                waitingForFlatStereoPackingAck = false;
                flatStereoPackingAckDeadline = double.PositiveInfinity;
                if (!flatUsesMonoHalfRects)
                {
                    flatUsesMonoHalfRects = true;
                    if (_flatOverlay) SetEyeRects(_flatOverlay, new Rect(0, 0, 1, 1));
                }
                if (force || !flatMonoHalfSentAllowed)
                {
                    if (CallPlayerApi("SetFlatMonoHalfAllowed", true, flatStereoAckEpoch))
                        flatMonoHalfSentAllowed = true;
                }
                return;
            }

            if (force || flatMonoHalfSentAllowed || (flatUsesMonoHalfRects && !waitingForFlatStereoPackingAck))
            {
                flatStereoAckEpoch++;
                bool sent = CallPlayerApi("SetFlatMonoHalfAllowed", false, flatStereoAckEpoch);
                if (sent)
                {
                    flatMonoHalfSentAllowed = false;
                    if (flatUsesMonoHalfRects)
                    {
                        waitingForFlatStereoPackingAck = true;
                        flatStereoPackingAckDeadline = Time.realtimeSinceStartupAsDouble + 0.35;
                    }
                }
                else if (!flatBound)
                {
                    flatMonoHalfSentAllowed = false;
                    waitingForFlatStereoPackingAck = false;
                    flatStereoPackingAckDeadline = double.PositiveInfinity;
                    if (flatUsesMonoHalfRects)
                    {
                        flatUsesMonoHalfRects = false;
                        if (_flatOverlay) SetEyeRects(_flatOverlay, new Rect(0, 0, 1, 1));
                    }
                }
            }

            if (waitingForFlatStereoPackingAck && Time.realtimeSinceStartupAsDouble >= flatStereoPackingAckDeadline)
            {
                // Keep sampling the valid left half until native GL confirms a full-SBS swap;
                // never expose an unrendered right half on timeout.
                flatStereoPackingAckDeadline = Time.realtimeSinceStartupAsDouble + 0.35;
                CallPlayerApi("SetFlatMonoHalfAllowed", false, flatStereoAckEpoch);
            }
        }

        [UnityEngine.Scripting.Preserve]
        public void OnFlatStereoPackingReady(string payload)
        {
            if (!IsAndroidPlayer) return;
            if (!int.TryParse(payload, out int epoch) || epoch != flatStereoAckEpoch) return;
            if (WantFlatMonoHalf()) return;
            waitingForFlatStereoPackingAck = false;
            flatStereoPackingAckDeadline = double.PositiveInfinity;
            if (flatUsesMonoHalfRects)
            {
                flatUsesMonoHalfRects = false;
                if (_flatOverlay) SetEyeRects(_flatOverlay, new Rect(0, 0, 1, 1));
            }
        }

#endif

#if ABPLAYER_PICO
        void OnApplicationPause(bool paused)
        {
            if (!IsAndroidPlayer || picoSuspended == paused) return;
            picoSuspended = paused;
            if (paused)
            {
                // A new OpenXR session must not keep the previous session's JNI windows or warm popup swapchains.
                CancelPendingPicoFlatOverlay();
                FloatingOverlayHost.ReleaseAllWarmLayers();
                if (_flatOverlay)
                {
                    picoPackingVeil?.CancelPendingAndHide(invokePending: true);
                    flatBound = flatFrameReady = false;
                    _flatOverlay.enabled = false;
                }
                DestroyRetiringPanoOverlay();
                if (panoOverlay && panoRequested)
                {
                    panoFrameReady = panoSurfaceRouted = panoDeadlineArmed = false;
                    panoDeadline = double.PositiveInfinity;
                    panoVersion++;
                    panoOverlay.enabled = false;
                }
            }
            else
            {
                if (_flatOverlay) _flatOverlay.enabled = true;
                if (panoOverlay && panoRequested)
                {
                    panoDeadline = Time.realtimeSinceStartupAsDouble + 20;
                    panoOverlay.enabled = true;
                }
            }
        }

        bool BindPicoSurface(PicoVideoLayer layer, AndroidJavaObject surface)
        {
            bool sent = CallPlayerApi("BindPicoSurface", surface, layer.Panorama, panoVersion, layer.LayerId,
                layer.externalSurfaceWidth, layer.externalSurfaceHeight,
                (int)layer.SurfaceFormat, (int)layer.HdrOutput);
            if (!sent) layer.Acknowledge(-1);
            return sent;
        }

        [UnityEngine.Scripting.Preserve]
        public void OnPicoVideoSurface(string message)
        {
            var fields = message.Split(',');
            if (fields.Length != 2 || !int.TryParse(fields[0], out int id) ||
                !int.TryParse(fields[1], out int state) || id <= 0) return;
            if (_flatOverlay && id == _flatOverlay.LayerId)
            {
                _flatOverlay.Acknowledge(state);
                bool clearedWait = false;
                if (state > 0 && !picoSceneRequested && picoWaitForQuad)
                {
                    picoWaitForQuad = false;
                    clearedWait = true;
                }
                if (state >= 0 && !flatBound)
                {
                    flatBound = true;
                    // Arm the first-frame receiver immediately. Unity can dispatch both the
                    // EGL acknowledgement and the first tagged frame before the next Update.
                    if (!panoRequested) EnableFlatOverlayMode();
                    ApplyResolutionPaywallFlatAlpha();
                }
                if (clearedWait)
                    ReevaluatePicoHdrRoute(triggerSurfaceRebuild: true);
                else
                    SyncConfirmedPicoHdrDecision();
            }
            else if (_pendingFlatOverlay && id == _pendingFlatOverlay.LayerId)
            {
                _pendingFlatOverlay.Acknowledge(state);
                if (state == 0)
                {
                    pendingFlatOverlayEglBound = true;
                    pendingFlatOverlayBoundAt = Time.realtimeSinceStartupAsDouble;
                }
                if (state > 0 || (state == 0 && ((!FlatOverlayVisible && !picoWaitForQuad) || !HasFrame || panoRequested)))
                    PromotePendingPicoFlatOverlay();
            }
            else if (panoOverlay && id == panoOverlay.LayerId)
            {
                panoOverlay.Acknowledge(state);
                SyncConfirmedPicoHdrDecision();
            }
        }

        bool CanStagePicoFlatHandoff() =>
            IsAndroidPlayer && flatOverlayPreset && !picoMeshOutput &&
            _flatOverlay && _flatOverlay.externalSurfaceObject != IntPtr.Zero &&
            !panoRequested && !picoSceneRequested;

        internal static int ResolvePicoFlatSourceRank(int eyeWidth, int eyeHeight, bool allow8K) =>
            ScreenCurvatureRules.ResolvePicoFlatSourceRank(eyeWidth, eyeHeight, allow8K);

        internal bool IsPicoMono2StereoExpectedForFlat()
        {
            if (!(onDevice3DRequested || OnDevice3DActive)) return false;
            if (StereoLayout != 0 || panoRequested || Projection != VideoProjection.Flat || picoMeshOutput) return false;
            if (!UsesPicoMono2StereoMode) return false;
            int w = picoLastSourceEyeW > 0 ? picoLastSourceEyeW : ActiveVideoWidth;
            int h = picoLastSourceEyeH > 0 ? picoLastSourceEyeH : ActiveVideoHeight;
            return w <= 4096 && h <= 4096 && (long)w * h < 16_777_216L;
        }

        int ComputeDesiredPicoFlatSourceRank(int eyeWidth, int eyeHeight, bool allow8K)
        {
            ScreenCurvatureRules.ResolvePicoMono2StereoEffectiveEyeDimensions(
                eyeWidth, eyeHeight, ActiveVideoFrameRate, IsPicoMono2StereoExpectedForFlat(),
                out int effW, out int effH, out bool downscaledTo1440);
            return ScreenCurvatureRules.ResolvePicoFlatSourceRank(effW, effH, allow8K, match1440Exact: downscaledTo1440);
        }

        void RefreshPicoFlatSourceRankAndConverge(string logSourceLabel = null)
        {
            if (picoMeshOutput || panoRequested || Projection != VideoProjection.Flat) return;
            if (picoLastSourceEyeW <= 0 || picoLastSourceEyeH <= 0) return;

            bool allow8K = !PicoDevice.IsFourSeries && !pico8KRejected && picoFlatTier <= 0;
            int desiredRank = ComputeDesiredPicoFlatSourceRank(picoLastSourceEyeW, picoLastSourceEyeH, allow8K);
            picoFlatSourceRank = desiredRank;
            if (!_flatOverlay) return;

            ResolvePicoFlatSurfaceDimensions(picoFlatSourceRank, picoFlatTier, out int desiredW, out int desiredH);
            if (_flatOverlay.externalSurfaceWidth == desiredW && _flatOverlay.externalSurfaceHeight == desiredH)
            {
                bool cancelledPending = false;
                if (_pendingFlatOverlay && !pendingFlatOverlayBoundRequested &&
                    pendingFlatOverlaySourceRank != picoFlatSourceRank &&
                    pendingFlatOverlayShape == flatOverlayActiveShape)
                {
                    CancelPendingPicoFlatOverlay();
                    cancelledPending = true;
                }
                if (cancelledPending || (!_pendingFlatOverlay && picoFlatBindingStolenByPending))
                {
                    ReevaluatePicoHdrRoute(triggerSurfaceRebuild: true);
                }
                return;
            }

            string label = !string.IsNullOrEmpty(logSourceLabel) ? logSourceLabel : $"{picoLastSourceEyeW}x{picoLastSourceEyeH}";
            Debug.Log($"[PicoVideo] sourceEye={label} converging flat surface to {desiredW}x{desiredH}");
            var source = FlatScreenAnchorTransform;
            if (source && CanStagePicoFlatHandoff())
            {
                float radius = ScreenCurvature.ResolveEffectiveRadius(source);
                var shape = radius > 0f ? OVROverlay.OverlayShape.Cylinder : OVROverlay.OverlayShape.Quad;
                BeginPicoFlatSurfaceHandoff(picoFlatTier, picoFlatSourceRank, shape, source, radius);
                return;
            }
            RebuildPicoFlatSurface(picoFlatTier);
        }

        internal static void ResolvePicoFlatSurfaceDimensions(int sourceRank, int fallbackTier, out int width, out int height) =>
            ScreenCurvatureRules.ResolvePicoFlatSurfaceDimensions(
                sourceRank, fallbackTier,
                FlatOverlaySurfaceWidth, FlatOverlaySurfaceHeight, FlatOverlayFallbackWidth,
                PicoFlat1080SurfaceWidth, PicoFlat1080SurfaceHeight,
                out width, out height);

        void ConfigurePicoFlatLayer(VideoLayer layer, bool cylinder, int tier, int sourceRank)
        {
            layer.Cylinder = cylinder;
            ResolvePicoFlatSurfaceDimensions(sourceRank, tier, out int w, out int h);
            layer.externalSurfaceWidth = w;
            layer.externalSurfaceHeight = h;
            layer.compositionDepth = -1;
            ApplyPicoHdrToFlatLayer(layer);
        }

        void CancelPendingPicoFlatOverlay()
        {
            if (_pendingFlatOverlay)
            {
                _pendingFlatOverlay.Failed -= RejectPicoLayer;
                _pendingFlatOverlay.externalSurfaceObjectCreated -= BindPendingFlat;
                _pendingFlatOverlay.enabled = false;
            }
            if (_pendingFlatOverlayGameObject)
            {
                _pendingFlatOverlayGameObject.SetActive(false);
                Destroy(_pendingFlatOverlayGameObject);
            }
            _pendingFlatOverlay = null;
            _pendingFlatOverlayGameObject = null;
            pendingFlatOverlayBoundRequested = false;
            pendingFlatOverlayEglBound = false;
            pendingFlatOverlayBoundAt = 0;
        }

        void BeginPicoFlatSurfaceHandoff(int tier, int sourceRank, OVROverlay.OverlayShape desiredShape, Transform source, float desiredRadius)
        {
            if (!flatOverlayPreset) return;
            var desiredHdr = EvaluatePicoHdrRoute(forPanorama: false);
            if (_pendingFlatOverlay)
            {
                bool hdrMatches = DoesPicoFlatLayerMatchDesiredHdr(_pendingFlatOverlay, desiredHdr);
                if (pendingFlatOverlayShape == desiredShape && pendingFlatOverlayTier == tier &&
                    pendingFlatOverlaySourceRank == sourceRank && hdrMatches) return;
                // Once EGL has moved onto the staging layer for the same HDR format, let its 1-frame promotion finish.
                // If the desired HDR format/transfer changed before first swap, supersede immediately so Java doesn't stall on hdrSurfaceMismatch.
                if (pendingFlatOverlayBoundRequested && hdrMatches) return;
                CancelPendingPicoFlatOverlay();
            }

            _pendingFlatOverlayGameObject = Instantiate(flatOverlayPreset.gameObject);
            _pendingFlatOverlayGameObject.name = "ABPlayer Flat Video Surface (Staging)";
            _pendingFlatOverlay = _pendingFlatOverlayGameObject.GetComponent<VideoLayer>();
            _pendingFlatOverlay.Failed += RejectPicoLayer;
            ConfigurePicoFlatLayer(_pendingFlatOverlay, desiredShape == OVROverlay.OverlayShape.Cylinder, tier, sourceRank);
            pendingFlatOverlayShape = desiredShape;
            pendingFlatOverlayTier = tier;
            pendingFlatOverlaySourceRank = sourceRank;
            pendingFlatOverlayBoundRequested = false;
            pendingFlatOverlayEglBound = false;
            pendingFlatOverlayBoundAt = 0;

            SetEyeRects(_pendingFlatOverlay, new Rect(0, 0, 1, 1));
            _pendingFlatOverlay.hidden = true;
            _pendingFlatOverlay.colorScale = Vector4.zero;
            _pendingFlatOverlay.colorOffset = Vector4.zero;
            _pendingFlatOverlay.externalSurfaceObjectCreated += BindPendingFlat;

            float pendingRadius = desiredShape == OVROverlay.OverlayShape.Cylinder ? desiredRadius : 0f;
            ScreenCurvature.ComputeOverlayPose(source, pendingRadius, out Vector3 pPos, out Quaternion pRot, out Vector3 pScale);
            _pendingFlatOverlay.transform.SetPositionAndRotation(pPos, pRot);
            _pendingFlatOverlay.transform.localScale = pScale;

            _pendingFlatOverlayGameObject.SetActive(true);
            _pendingFlatOverlay.enabled = true;
            if (_pendingFlatOverlay.externalSurfaceObject != IntPtr.Zero) BindPendingFlat();
        }

        void BindPendingFlat()
        {
            if (!_pendingFlatOverlay || _pendingFlatOverlay.externalSurfaceObject == IntPtr.Zero) return;
            if (pendingFlatOverlayBoundRequested) return;
            if (panoRequested || picoMeshOutput || !IsAndroidPlayer)
            {
                CancelPendingPicoFlatOverlay();
                return;
            }
            pendingFlatOverlayBoundRequested = true;
            picoFlatBindingStolenByPending = true;
            using var surface = new AndroidJavaObject(_pendingFlatOverlay.externalSurfaceObject);
            BindPicoSurface(_pendingFlatOverlay, surface);
        }

        void PromotePendingPicoFlatOverlay()
        {
            if (!_pendingFlatOverlay) return;
            var oldLayer = _flatOverlay;
            var oldGo = _flatOverlayGameObject;

            _pendingFlatOverlay.externalSurfaceObjectCreated -= BindPendingFlat;
            _pendingFlatOverlay.externalSurfaceObjectCreated += BindFlat;
            _flatOverlay = _pendingFlatOverlay;
            _flatOverlayGameObject = _pendingFlatOverlayGameObject;
            _flatOverlayGameObject.name = "ABPlayer Flat Video Surface";
            flatOverlayActiveShape = pendingFlatOverlayShape;
            picoFlatTier = pendingFlatOverlayTier;
            picoFlatSourceRank = pendingFlatOverlaySourceRank;

            _pendingFlatOverlay = null;
            _pendingFlatOverlayGameObject = null;
            pendingFlatOverlayBoundRequested = false;
            pendingFlatOverlayEglBound = false;
            pendingFlatOverlayBoundAt = 0;
            picoFlatBindingStolenByPending = false;

            flatBound = true;
            flatFrameReady = true;
            if (!picoSceneRequested) picoWaitForQuad = false;
            if (!panoRequested && !isFlatOverlayModeActive) EnableFlatOverlayMode();

            SyncFlatTransform();
            ApplyResolutionPaywallFlatAlpha();

            if (oldLayer)
            {
                oldLayer.Failed -= RejectPicoLayer;
                oldLayer.externalSurfaceObjectCreated -= BindFlat;
                oldLayer.enabled = false;
            }
            if (oldGo)
            {
                oldGo.SetActive(false);
                Destroy(oldGo);
            }
            ReevaluatePicoHdrRoute(triggerSurfaceRebuild: true);
        }

        void RejectPicoLayer(PicoVideoLayer layer)
        {
            if (layer == panoOverlay)
            {
                if (!panoRequested) return;
                if (picoPanoTier == 0 && layer.externalSurfaceWidth > 3840)
                {
                    panoFade.Stop(this);
                    panoFrameReady = panoSurfaceRouted = panoDeadlineArmed = false;
                    panoVersion++;
                    panoOverlay.Failed -= RejectPicoLayer;
                    panoOverlay.enabled = false;
                    Destroy(panoOverlay.gameObject);
                    panoOverlay = null;
                    picoPanoTier = 1;
                    panoDeadline = Time.realtimeSinceStartupAsDouble + 20;
                    CreatePanoSurface();
                    return;
                }
                if (TryHandlePicoHdrLayerRejection(layer)) return;
                panoFade.Stop(this);
                panoFrameReady = panoSurfaceRouted = panoDeadlineArmed = false;
                panoVersion++;
                panoOverlay.Failed -= RejectPicoLayer;
                panoOverlay.enabled = false;
                Destroy(panoOverlay.gameObject);
                panoOverlay = null;
                Debug.LogWarning("[PICO video] Equirect unavailable, switching to Vulkan panorama");
                picoPreferPanoramaMesh = true;
                StartPicoPanorama();
                SyncConfirmedPicoHdrDecision();
                return;
            }
            if (layer == _pendingFlatOverlay)
            {
                int failedTier = pendingFlatOverlayTier;
                int failedRank = pendingFlatOverlaySourceRank;
                bool wasBound = pendingFlatOverlayBoundRequested;
                if (failedRank == ScreenCurvatureRules.PicoFlatRankUhd8K)
                {
                    CancelPendingPicoFlatOverlay();
                    pico8KRejected = true;
                    picoFlatSourceRank = (picoLastSourceEyeW > 0 && picoLastSourceEyeH > 0)
                        ? ComputeDesiredPicoFlatSourceRank(picoLastSourceEyeW, picoLastSourceEyeH, allow8K: false)
                        : ScreenCurvatureRules.PicoFlatRankLandscape4K;
                    if (wasBound && _flatOverlay) RebuildPicoFlatSurface(0);
                    else ReevaluatePicoHdrRoute(triggerSurfaceRebuild: true);
                    return;
                }
                if (TryHandlePicoHdrLayerRejection(layer)) return;
                CancelPendingPicoFlatOverlay();
                RebuildPicoFlatSurface(failedTier + 1);
                return;
            }
            if (layer != _flatOverlay) return;
            if (picoFlatSourceRank == ScreenCurvatureRules.PicoFlatRankUhd8K)
            {
                pico8KRejected = true;
                picoFlatSourceRank = (picoLastSourceEyeW > 0 && picoLastSourceEyeH > 0)
                    ? ComputeDesiredPicoFlatSourceRank(picoLastSourceEyeW, picoLastSourceEyeH, allow8K: false)
                    : ScreenCurvatureRules.PicoFlatRankLandscape4K;
                RebuildPicoFlatSurface(picoFlatTier);
                return;
            }
            if (TryHandlePicoHdrLayerRejection(layer)) return;
            RebuildPicoFlatSurface(picoFlatTier + 1);
        }

        [UnityEngine.Scripting.Preserve]
        public void OnPicoSourceHeight(string payload)
        {
            if (picoMeshOutput || panoRequested || Projection != VideoProjection.Flat ||
                !TryReadUpdate(payload, out var value) || string.IsNullOrEmpty(value)) return;
            int eyeWidth = 0, eyeHeight;
            int sep = value.IndexOf('x');
            if (sep < 0) sep = value.IndexOf('X');
            if (sep > 0)
            {
                if (!int.TryParse(value.Substring(0, sep), out eyeWidth) ||
                    !int.TryParse(value.Substring(sep + 1), out eyeHeight)) return;
            }
            else if (!int.TryParse(value, out eyeHeight))
            {
                return;
            }

            int resolvedEyeW = eyeWidth > 0 ? eyeWidth : (eyeHeight * 16 / 9);
            picoLastSourceEyeW = resolvedEyeW;
            picoLastSourceEyeH = eyeHeight;
            RefreshPicoFlatSourceRankAndConverge(eyeWidth > 0 ? $"{eyeWidth}x{eyeHeight}" : eyeHeight.ToString());
        }

        void RebuildPicoFlatSurface(int tier)
        {
            CancelPendingPicoFlatOverlay();
            picoFlatBindingStolenByPending = false;
            picoPackingVeil?.CancelPendingAndHide(invokePending: true);
            SetFlatOverlayVisible(false);
            _flatOverlay.enabled = false;
            _flatOverlay.externalSurfaceObjectCreated -= BindFlat;
            Destroy(_flatOverlayGameObject);
            _flatOverlayGameObject = null;
            _flatOverlay = null;
            flatBound = flatFrameReady = false;
            picoFlatTier = tier;
            if (picoFlatTier <= 2)
            {
                InitFlatOverlay();
                return;
            }
            if (onDevice3DRequested || OnDevice3DActive) ForceAbortOnDevice3D();
            DisableFlatOverlayMode();
            EnablePicoMeshOutput();
        }

        void EnablePicoMeshOutput()
        {
            CancelPendingPicoFlatOverlay();
            picoFlatBindingStolenByPending = false;
            Debug.LogWarning("[PICO video] Using source-packed Unity Vulkan output");
            picoWaitForQuad = false;
            picoMeshOutput = true;
            CallPlayerApi("EnablePicoMeshOutput");
            PlayerApp.GetVideoPlayerManager()?.RefreshPlaybackState();
        }
#else
        void FallbackFlatOverlayTo3840()
        {
            if (flatOverlayFallbackTo3840) return;
            flatOverlayFallbackTo3840 = true;
            if (IsAndroidPlayer && flatOverlayPreset)
            {
                bool wasVisible = FlatOverlayVisible;
                flatUsesMonoHalfRects = false;
                flatMonoHalfSentAllowed = false;
                waitingForFlatStereoPackingAck = false;
                flatStereoPackingAckDeadline = double.PositiveInfinity;
                CallPlayerApi("ClearFlatOVRSurface");
                if (_flatOverlay)
                {
                    _flatOverlay.externalSurfaceObjectCreated -= BindFlat;
                    _flatOverlay.enabled = false;
                }
                if (_flatOverlayGameObject)
                {
                    _flatOverlayGameObject.SetActive(false);
                    Destroy(_flatOverlayGameObject);
                    _flatOverlayGameObject = null;
                }
                _flatOverlay = null;
                flatBound = false;
                flatFrameReady = false;
                flatSurfaceFallbackDeadline = double.PositiveInfinity;
                InitFlatOverlay();
                if (wasVisible)
                    SetFlatOverlayVisible(true);
                if (wasVisible && isFlatOverlayModeActive)
                    ConfigureFlatSampling();
            }
        }

#endif
        void BindFlat()
        {
            if (!_flatOverlay || _flatOverlay.externalSurfaceObject == IntPtr.Zero) return;
            using var surface = new AndroidJavaObject(_flatOverlay.externalSurfaceObject);
            flatFrameReady = false;
#if ABPLAYER_PICO
            flatBound = false;
            picoFlatBindingStolenByPending = false;
            BindPicoSurface(_flatOverlay, surface);
#else
            flatBound = CallPlayerApi("SetFlatOVRSurface", surface);
            if (flatBound)
            {
                flatSurfaceFallbackDeadline = double.PositiveInfinity;
                if (!flatOverlayFallbackTo3840) flat5120Confirmed = true;
            }
            if (flatBound && isFlatOverlayModeActive) EnableFlatOverlayMode();
            SyncFlatMonoHalfState(true);
#endif
            ApplyResolutionPaywallFlatAlpha();
        }

        public void EnableFlatOverlayMode()
        {
            isFlatOverlayModeActive = true;
            _flatAlphaTarget = (IsPlaying.Value || HasFrame) ? 1f : 0f;
            _flatAlphaSmoothed = _flatAlphaTarget;
            ConfigureFlatSampling();
            SyncFlatMonoHalfState(false);
            CallPlayerApi("EnableFlatOverlayMode");
#if ABPLAYER_PICO
            if (UsesNativeDepthOverlay) EnsurePicoPackingVeil();
#endif
        }

        public void DisableFlatOverlayMode()
        {
            if (!isFlatOverlayModeActive) return;
            isFlatOverlayModeActive = false;
            flatFrameReady = false;
            _flatAlphaSmoothed = 0f;
            _flatAlphaTarget = 0f;
            SyncFlatMonoHalfState(false);
            CallPlayerApi("DisableFlatOverlayMode");
        }

        public void SetResumeTransitionActive(bool active)
        {
            if (resumeTransitionActive == active) return;
            resumeTransitionActive = active;
            resumeGoal = -1f;
            resumeDeadline = active ? Time.realtimeSinceStartupAsDouble + 25 : double.PositiveInfinity;
            if (active)
            {
                SetFlatOverlayVisible(false);
            }
            ABPlayer.PlayerApp.GetVideoPlayerManager()?.RefreshPlaybackState();
        }

        public void SetFlatOverlayVisible(bool visible)
        {
            visible &= !resumeTransitionActive;
#if ABPLAYER_PICO
            visible &= !PicoScenePanel;
#endif
            FlatOverlayVisible = visible;
            ApplyResolutionPaywallFlatAlpha();
        }

        public void SetResolutionPaywallDimmed(bool dimmed)
        {
            float target = dimmed ? 0.35f : 1f;
            FadeResolutionPaywallFlatAlpha(target, 0.25f);
            Relighted.FadeResolutionPaywallVisualAlpha(target, dimmed ? 0.2f : 1f, 0.25f);
        }

        public void FadeResolutionPaywallFlatAlpha(float targetAlpha, float duration)
        {
            if (_resolutionPaywallFlatFadeCoroutine != null)
            {
                StopCoroutine(_resolutionPaywallFlatFadeCoroutine);
            }
            _resolutionPaywallFlatFadeCoroutine = StartCoroutine(FadeResolutionPaywallFlatAlphaRoutine(Mathf.Clamp01(targetAlpha), duration));
        }

        private System.Collections.IEnumerator FadeResolutionPaywallFlatAlphaRoutine(float targetAlpha, float duration)
        {
            float start = _resolutionPaywallFlatAlpha;
            float elapsed = 0f;
            while (elapsed < duration && duration > 0f)
            {
                elapsed += Time.unscaledDeltaTime;
                _resolutionPaywallFlatAlpha = Mathf.Lerp(start, targetAlpha, Mathf.Clamp01(elapsed / duration));
                ApplyResolutionPaywallFlatAlpha();
                yield return null;
            }
            _resolutionPaywallFlatAlpha = targetAlpha;
            ApplyResolutionPaywallFlatAlpha();
            _resolutionPaywallFlatFadeCoroutine = null;
        }

        public void SetControllerDragFlatVisualAlpha(float alpha)
        {
            _controllerDragFlatAlpha = Mathf.Clamp01(alpha);
            ApplyResolutionPaywallFlatAlpha();
        }

        public void SetVideoSwitchFlatVisualAlpha(float alpha)
        {
            _videoSwitchFlatAlpha = Mathf.Clamp01(alpha);
            ApplyResolutionPaywallFlatAlpha();
        }

        public static bool ComputeFlatUnderlayUsesOpaqueMask(bool seated, bool envHoleMode, bool roomWindows) =>
            seated || (envHoleMode && !roomWindows);

        public static float ComputeFlatOverlayColorScaleFactor(bool present, float visualAlpha, bool envHoleMode)
        {
            if (!present || visualAlpha <= 0.0005f) return 0f;
            // In virtual environments EnvironmentScreenHole owns overall visual opacity A (hole = A * M),
            // so keep underlay colorScale unattenuated (1.0 * toneGain) to prevent A^2 double dimming.
            return envHoleMode ? 1f : Mathf.Clamp01(visualAlpha);
        }

        public void ApplyResolutionPaywallFlatAlpha()
        {
            if (_flatOverlay == null) return;
            bool surfaceReady = !IsAndroidPlayer || flatBound || _flatOverlay.externalSurfaceObject != IntPtr.Zero;
            bool present = FlatOverlayVisible && !VirtualEnvironmentManager.ScreenHiddenForTransition;
            _flatOverlay.hidden = !present && surfaceReady;
            float rawA = present ? Mathf.Clamp01(_resolutionPaywallFlatAlpha * _controllerDragFlatAlpha * _videoSwitchFlatAlpha) : 0f;
            bool holeOwnsOpacity = VirtualEnvironmentManager.RequiresUnderlayHolePunch && !VirtualEnvironmentManager.RoomWindowsVisible;
            float layerMul = ComputeFlatOverlayColorScaleFactor(present, rawA, holeOwnsOpacity);
            _flatOverlay.colorScale = toneGain * layerMul;
            _flatOverlay.colorOffset = toneOffset * layerMul;
        }

        public void SetFlatFeatherPixels(int pixels) => SetFlatFeatherWidth((float)pixels / Mathf.Max(1, FlatOverlay ? FlatOverlay.externalSurfaceHeight : 2160));
        public void SetFlatCornerUV(float uv) => CallPlayerApi("SetFlatCornerUV", uv);
        public void SetFlatFeatherWidth(float width) => CallPlayerApi("SetFlatFeatherWidth", width);
        public void SetFlatRelightBlend(float blend) => CallPlayerApi("SetFlatRelightBlend", blend);
        public void SetFlatOutwardPad(float pad) => CallPlayerApi("SetFlatOutwardPad", Mathf.Max(0f, pad));
        public void SetFlatScreenAspectRatio(float aspect) => CallPlayerApi("SetFlatScreenAspectRatio", aspect);
#if ABPLAYER_PICO
        internal float PicoFlatCrop { get; private set; } = .015f;
        internal long PicoSwapSeqAtImport { get; private set; } = -1;
        internal long PicoSwapToImportUs { get; private set; } = -1;
        internal Texture PresentedLightSource(Material screen, out long sequence, out long pts, out bool held)
        {
            // A depth-matched RGB slot may be several source frames behind
            // VideoTexture. Sample the exact texture bound for this draw.
            var rgb = screen ? screen.mainTexture : null;
            if (rgb && onDeviceDepth && onDeviceDepth.TryPresentedRgb(rgb,out sequence,out pts))
            {
                held = true;
                return rgb;
            }
            held = false;
            sequence = lastNativeFrameSeq;
            pts = lastNativeFramePtsMs;
            return rgb ? rgb : VideoTexture;
        }
#endif
        public void SetFlatHorizontalDisparityAdjustment(float adj)
        {
            float crop = Mathf.Clamp(adj,0f,.99f);
#if ABPLAYER_PICO
            PicoFlatCrop = crop;
#endif
            CallPlayerApi("SetFlatHorizontalDisparityAdjustment",crop);
        }
        public void SetFlatImmersive(float immersive) => CallPlayerApi("SetFlatImmersive", immersive);
        public void SetFlatSliderValue(float val) => CallPlayerApi("SetFlatSliderValue", val);

        public void HandleScreenTransformUpdated()
        {
            SyncFlatTransform();
            SyncFlatOverlayGeometryParameters(false);
        }

        public void SyncFlatOverlayGeometryParameters(bool force)
        {
            if (!isFlatOverlayModeActive) return;
            Transform screenTr = Relighted.GetScreenTransform();
            if (screenTr == null) return;
            Vector3 scale = screenTr.localScale;
            float h = Mathf.Max(0.001f, scale.y);
            float aspect = scale.x / h;
            bool envHoleMode = VirtualEnvironmentManager.RequiresUnderlayHolePunch;
            bool roomWindows = VirtualEnvironmentManager.RoomWindowsVisible;
            bool featherEnabled = Relighted.IsVideoFeatherEnabled();
            float outwardPad = Relighted.ComputeOutwardPadNormForLocalHeight(h);
            bool square = FixedVenueAdapter.IsSeated;
            bool modeChanged = !flatEnvHoleModeInitialized || envHoleMode != lastFlatEnvHoleMode ||
                roomWindows != lastFlatRoomWindows || square != lastFlatFixed || featherEnabled != lastFlatFeatherEnabled;
            bool padChanged = Mathf.Abs(outwardPad - lastFlatOutwardPad) > 0.0005f;
            if (force || modeChanged || padChanged || Mathf.Abs(h - lastFlatHeight) > .001f || Mathf.Abs(aspect - lastFlatAspect) > .001f)
            {
                lastFlatHeight = h;
                lastFlatAspect = aspect;
                lastFlatEnvHoleMode = envHoleMode;
                lastFlatRoomWindows = roomWindows;
                lastFlatOutwardPad = outwardPad;
                lastFlatFeatherEnabled = featherEnabled;
                flatEnvHoleModeInitialized = true;
                // In fixed venues and full virtual environments, keep FlatScreenUnderlay 100% opaque (feather=0, corner=0)
                // so uCrop never trims left/right edges while EnvironmentScreenHole owns the rounded/feathered mask.
                // In MR room-window environments (pelagic-mr), real room passthrough walls sit at eye-buffer alpha=0,
                // so FlatScreenUnderlay must keep its normal feathered/clean-corner mask to feather against room walls.
                // In 2D passthrough with 3D-linked feathering active, pass feather=0 with clean 2.2cm corner radius.
                lastFlatFixed = square;
                bool opaqueUnderlay = ComputeFlatUnderlayUsesOpaqueMask(square, envHoleMode, roomWindows);
                float featherW = opaqueUnderlay ? 0f : (featherEnabled ? (.084f / h) : 0f);
                float cornerUv = opaqueUnderlay ? 0f : (featherEnabled ? (FlatJavaCornerR / h) : (Relighted.CleanCornerMetres / h));
                float effOutwardPad = opaqueUnderlay || !featherEnabled ? 0f : outwardPad;
                Material glowMat = Relighted.GetSptialVideoGlowingMaterial();
                bool suppressFlatFeather = (envHoleMode && !roomWindows) || !featherEnabled;
                float immersive = suppressFlatFeather || !glowMat ? 0f : glowMat.GetFloat("_Immersive");
                float slider = glowMat ? glowMat.GetFloat("_SliderValue") : (lastFlatSlider >= 0f ? lastFlatSlider : 0.61146724f);
                float relightBlend = suppressFlatFeather || !glowMat
                    ? 0f
                    : (glowMat.HasProperty("_RelightBlend") ? Mathf.Clamp01(glowMat.GetFloat("_RelightBlend")) : 0f);
                lastFlatImmersive = immersive;
                lastFlatSlider = slider;
                lastFlatRelightBlend = relightBlend;
                CallPlayerApi("SetFlatPresentation", aspect, cornerUv, featherW, effOutwardPad,
                    immersive, slider, relightBlend, NativeEyeFlatten);
                if (modeChanged)
                {
                    ApplyResolutionPaywallFlatAlpha();
#if ABPLAYER_PICO
                    ReevaluatePicoHdrRoute(triggerSurfaceRebuild: true);
#endif
                }
            }
        }

        public void SyncFlatOverlayImmersiveParameters(bool force)
        {
            if (!isFlatOverlayModeActive) return;
            Material mat = Relighted.GetSptialVideoGlowingMaterial();
            if (mat == null) return;
            bool suppressFlatFeather = (VirtualEnvironmentManager.RequiresUnderlayHolePunch && !VirtualEnvironmentManager.RoomWindowsVisible) || !Relighted.IsVideoFeatherEnabled();
            float immersive = suppressFlatFeather ? 0f : mat.GetFloat("_Immersive");
            float slider = mat.GetFloat("_SliderValue");
            float relightBlend = suppressFlatFeather ? 0f : (mat.HasProperty("_RelightBlend") ? Mathf.Clamp01(mat.GetFloat("_RelightBlend")) : 0f);
            bool immAtEdge = (immersive <= .0005f || immersive >= .9995f) && Mathf.Abs(immersive - lastFlatImmersive) > .0001f;
            if (force || immAtEdge || Mathf.Abs(immersive - lastFlatImmersive) > .004f)
            {
                SetFlatImmersive(immersive);
                lastFlatImmersive = immersive;
            }
            bool sliderAtEdge = (slider <= .0005f || slider >= .9995f) && Mathf.Abs(slider - lastFlatSlider) > .0001f;
            if (force || sliderAtEdge || Mathf.Abs(slider - lastFlatSlider) > .004f)
            {
                SetFlatSliderValue(slider);
                lastFlatSlider = slider;
            }
            bool relightAtEdge = (relightBlend <= .0005f || relightBlend >= .9995f) && Mathf.Abs(relightBlend - lastFlatRelightBlend) > .0001f;
            if (force || relightAtEdge || Mathf.Abs(relightBlend - lastFlatRelightBlend) > .004f)
            {
                SetFlatRelightBlend(relightBlend);
                lastFlatRelightBlend = relightBlend;
            }
        }

#if ABPLAYER_PICO
        float picoTransmission = -1;
        internal void SyncRoomTransmission(float value)
        {
            if (!isFlatOverlayModeActive) { picoTransmission = -1; return; }
            if (Mathf.Abs(value - picoTransmission) < 1f / 256f && (value == picoTransmission || (value > 0f && value < 1f))) return;
            picoTransmission = value;
            CallPlayerApi("SetFlatRoomTransmission", value);
        }
#endif

        void QueueSurfaceEvent(int retireId = 0, bool drain = false)
        {
            surfaceCommands.Clear();
            surfaceCommands.IssuePluginEventAndData(renderUpdate, drain ? surfaceEvent + 1 : surfaceEvent, new IntPtr(retireId));
            Graphics.ExecuteCommandBuffer(surfaceCommands);
        }
#if ABPLAYER_PICO
        public int ActiveOverlayEyeWidth =>
            (picoFlatTier <= 0 ? FlatOverlaySurfaceWidth : picoFlatTier == 1 ? 5120 : FlatOverlayFallbackWidth) / 2;
        public int ActiveOverlayEyeHeight =>
            _flatOverlay && _flatOverlay.externalSurfaceHeight > FlatOverlaySurfaceHeight
                ? _flatOverlay.externalSurfaceHeight
                : FlatOverlaySurfaceHeight;
#else
        public int ActiveOverlayEyeWidth =>
            _flatOverlay ? Math.Max(1, _flatOverlay.externalSurfaceWidth / 2)
                         : (flatOverlayFallbackTo3840 ? FlatOverlayFallbackWidth / 2 : FlatOverlaySurfaceWidth / 2);
        public int ActiveOverlayEyeHeight =>
            _flatOverlay ? Math.Max(1, _flatOverlay.externalSurfaceHeight)
                         : (flatOverlayFallbackTo3840 ? FlatOverlayFallbackHeight : FlatOverlaySurfaceHeight);
#endif

        public event Action<long> PrimarySeekRequested;

        public void ApplyVideoEnhanceConfig(
            OnDeviceSrShaderMode srMode,
            float srStrength,
            Anime4kTier animeTier = Anime4kTier.Off,
            OnDeviceVfiMode vfiMode = OnDeviceVfiMode.Off)
        {
            if (!IsAndroidPlayer) return;
            if (!CallPlayerApi("SetVideoEnhanceConfig", (int)srMode, srStrength, (int)animeTier, (int)vfiMode))
            {
                CallPlayerApi("SetVideoEnhanceConfig", (int)srMode, srStrength);
            }
        }

        internal int GetRenderedEnhancement()
        {
            if (!IsAndroidPlayer || PlayerAPI == null) return -1;
            try { return PlayerAPI.Call<int>("GetRenderedEnhancement"); }
            catch { return -1; }
        }

#if ABPLAYER_PICO
        internal string GetPicoAudioBadge()
        {
            if (!IsAndroidPlayer || PlayerAPI == null) return "";
            try { return PlayerAPI.Call<string>("GetPicoAudioBadge") ?? ""; }
            catch (AndroidJavaException) { return ""; }
        }
#endif

        public string GetNativeVideoEnhanceStatus()
        {
            if (!IsAndroidPlayer) return "";
            var api = PlayerAPI;
            if (api == null) return "";
            try { return api.Call<string>("GetVideoEnhanceStatus") ?? ""; }
            catch { return ""; }
        }

        public void RefreshNativeDisplayTiming(float openXrHz = 0f)
        {
            if (!IsAndroidPlayer) return;
            if (openXrHz >= 55f && openXrHz <= 245f && float.IsFinite(openXrHz))
            {
                if (CallPlayerApi("RefreshDisplayTiming", openXrHz)) return;
            }
            CallPlayerApi("RefreshDisplayTiming");
        }

        public int GetNativeThermalStatus()
        {
            if (!IsAndroidPlayer || PlayerAPI == null) return 0;
            try { return PlayerAPI.Call<int>("GetThermalStatus"); }
            catch { return 0; }
        }

        internal void SyncAndroidOnDevice3DParams(float strength, float convergence)
        {
            if (IsAndroidPlayer && (onDevice3DRequested || OnDevice3DOverlayActive))
                CallPlayerApi("SetOnDevice3DParams", strength, convergence);
            SyncVideoMaterialConvergenceShift();
        }

        internal void SyncAndroidOnDevice3DParams(
            float strength,
            float convergence,
            float depthContrast,
            float adaptiveContrast,
            bool depthFilter,
            bool smoothing,
            bool edgeBlend)
        {
            if (!IsAndroidPlayer || (!onDevice3DRequested && !OnDevice3DOverlayActive)) return;
            if (!CallPlayerApi("SetOnDevice3DAdvancedParams",
                    strength, convergence, depthContrast, adaptiveContrast,
                    depthFilter, smoothing, edgeBlend))
            {
                CallPlayerApi("SetOnDevice3DParams", strength, convergence);
            }
            SyncVideoMaterialConvergenceShift();
        }

        void SyncVideoMaterialConvergenceShift()
        {
            var mat = Relighted.GetSpaitalVideoMaterial();
            if (!mat || !mat.HasProperty(PropStereoConvergenceShift)) return;
            float shift = IsPicoMono2StereoActive && onDeviceDepth
                ? (Mathf.Clamp(onDeviceDepth.Convergence, OnDeviceDepthController.MinConvergence, OnDeviceDepthController.MaxConvergence)
                    - OnDeviceDepthController.DefaultConvergence) * 0.04f
                : 0f;
            mat.SetFloat(PropStereoConvergenceShift, shift);
        }

        void UpdateQuestGpuBoostForOnDevice3D(bool boost)
        {
#if !ABPLAYER_PICO
            if (!IsAndroidPlayer) return;
            try
            {
                // ZipDepth WI8 runs on ARM64 CPU XNNPACK (3 threads) so the Adreno GPU stays
                // dedicated to Passthrough + 90 Hz UI + 4K60 video. Boost CPU only while 3D is active.
                OVRManager.suggestedCpuPerfLevel = boost
                    ? OVRManager.ProcessorPerformanceLevel.Boost
                    : OVRManager.ProcessorPerformanceLevel.SustainedHigh;
                OVRManager.suggestedGpuPerfLevel = OVRManager.ProcessorPerformanceLevel.SustainedHigh;
            }
            catch { /* Editor/non-OVR fallback */ }
#endif
        }

        public bool RequestOnDevice3D(bool enabled, bool immediateExit = false)
        {
            if (!onDeviceDepth)
            {
                onDeviceDepth = GetComponent<OnDeviceDepthController>();
                if (!onDeviceDepth) onDeviceDepth = gameObject.AddComponent<OnDeviceDepthController>();
            }
            if (enabled)
            {
#if ABPLAYER_PICO
                if (IsDv5Active) return false;
                if (UsesNativeDepthOverlay && !flatBound) return false;
                if (picoMeshOutput && (!nativeTexture || !unityRgbFrameReady)) return false;
#endif
                if (!HasFrame || PlaybackError != null || panoRequested || Projection != VideoProjection.Flat || StereoLayout != 0 ||
                    IsOnDevice3DResolutionUnsupported || !RvmMattingRules.CanEnableOnDevice3D(CurrentChromaKeyMode, IsRvmMattingBusyOrActive))
                    return false;
                if (UsesNativeDepthOverlay)
                {
                    bool preserveExiting = onDevice3DExiting;
                    onDevice3DRequested = true;
                    onDevice3DExiting = preserveExiting;
                    OnDevice3DMeshActive = false;
                    onDevice3DPausedRetried = false;
                    onDevice3DMeshSettleFrames = 0;
                    double nowAndroid = Time.realtimeSinceStartupAsDouble;
                    onDevice3DExitDeadline = preserveExiting ? nowAndroid + 0.6 : double.PositiveInfinity;
                    // Cold OpenCL kernel compilation after a fresh APK install can take 12-18s under 4K60 load;
                    // warm launches from cache complete in <0.5s.
                    onDevice3DWarmupDeadline = nowAndroid + 30.0;
                    onDevice3DPausedRetryAt = double.PositiveInfinity;
                    UpdateQuestGpuBoostForOnDevice3D(true);
                    if (flatBound && !isFlatOverlayModeActive) EnableFlatOverlayMode();
                    SyncFlatMonoHalfState(false);
#if ABPLAYER_PICO
                    CallPlayerApi("SetOnDevice3DSharpness", OnDeviceDepthController.PicoDepthSharpness);
                    CallPlayerApi("SetPicoMono2StereoEnabled", OnDeviceDepthController.PicoUseNativeMono2Stereo);
                    if (ShouldUsePicoPackingVeil(targetPacking: 2))
                    {
                        EnsurePicoPackingVeil().BeginTransition(2, () =>
                        {
                            if (!onDevice3DRequested || !UsesNativeDepthOverlay || !onDeviceDepth) return;
                            CallPlayerApi("SetOnDevice3DSharpness", OnDeviceDepthController.PicoDepthSharpness);
                            CallPlayerApi("SetPicoMono2StereoEnabled", OnDeviceDepthController.PicoUseNativeMono2Stereo);
                            if (!CallPlayerApi("SetOnDevice3DEnabled", true, false, onDeviceDepth.StereoStrength, onDeviceDepth.Convergence))
                                ForceAbortOnDevice3D();
                            else
                                SyncAndroidOnDevice3DParams(
                                    onDeviceDepth.StereoStrength, onDeviceDepth.Convergence,
                                    onDeviceDepth.DepthContrast, onDeviceDepth.AdaptiveContrast,
                                    onDeviceDepth.DepthFilterEnabled, onDeviceDepth.SmoothingEnabled,
                                    onDeviceDepth.EdgeBlendEnabled);
                        }, requireOnDevice3DReady: true);
                    }
                    else
#endif
                    if (!CallPlayerApi("SetOnDevice3DEnabled", true, false, onDeviceDepth.StereoStrength, onDeviceDepth.Convergence))
                    {
                        ForceAbortOnDevice3D();
                        return false;
                    }
                    SyncAndroidOnDevice3DParams(
                        onDeviceDepth.StereoStrength, onDeviceDepth.Convergence,
                        onDeviceDepth.DepthContrast, onDeviceDepth.AdaptiveContrast,
                        onDeviceDepth.DepthFilterEnabled, onDeviceDepth.SmoothingEnabled,
                        onDeviceDepth.EdgeBlendEnabled);
                    onDeviceDepth.SyncAndroidNativeState(true, OnDevice3DOverlayActive,
                        OnDevice3DOverlayActive ? onDeviceDepth.ActiveBackendName : "Initializing",
                        OnDevice3DOverlayActive ? onDeviceDepth.ActiveModelProfile : "NativeOverlay", "");
                    SyncFlatOverlayGeometryParameters(false);
#if ABPLAYER_PICO
                    RefreshPicoFlatSourceRankAndConverge();
#endif
                    OnDevice3DStateChanged?.Invoke();
                    FormatChanged?.Invoke();
                    return true;
                }
                if (!onDeviceDepth.Activate(currentTrackedPlaySessionId, out _))
                {
                    ForceAbortOnDevice3D();
                    return false;
                }
                onDevice3DRequested = true;
                onDevice3DExiting = false;
                onDevice3DPausedRetried = false;
                onDevice3DMeshSettleFrames = 0;
                onDevice3DExitDeadline = double.PositiveInfinity;
                double now = Time.realtimeSinceStartupAsDouble;
                onDevice3DWarmupDeadline = now + (IsAndroidPlayer ? 30.0 : 8.0);
                onDevice3DPausedRetryAt = now + 0.35;
                if (VideoTexture)
                {
                    if (IsAndroidPlayer)
                        onDeviceDepth.OnVideoFrameReceived(nativeTexture, lastNativeFrameSeq, lastNativeFramePtsMs,
                            lastNativeFrameGen, true, currentTrackedPlaySessionId, StereoLayout, sourceIsGamma: true);
                    else
                        onDeviceDepth.OnVideoFrameReceived(VideoTexture, ++desktopFrameSeq, PositionMs, desktopGeneration,
                            true, currentTrackedPlaySessionId, StereoLayout, sourceIsGamma: false);
                }
                OnDevice3DStateChanged?.Invoke();
                FormatChanged?.Invoke();
                return true;
            }

            if (UsesNativeDepthOverlay)
            {
                bool wasVisuallyActive = OnDevice3DOverlayActive || onDevice3DOverlayPresenting || onDevice3DExiting;
                bool changed = onDevice3DRequested || OnDevice3DOverlayActive || onDevice3DOverlayPresenting || OnDevice3DMeshActive || onDevice3DExiting || stereoUpgradeHandoffActive;
                onDevice3DRequested = false;
                OnDevice3DOverlayActive = false;
                onDevice3DOverlayPresenting = false;
                stereoUpgradeHandoffActive = false;
                OnDevice3DMeshActive = false;
                onDevice3DWarmupDeadline = double.PositiveInfinity;
                // Keep onDevice3DExiting active during smooth ~182ms native fade-out so 3D-linked feathering
                // stays engaged until the native pipeline emits "off" (or safety deadline expires).
                onDevice3DExiting = !immediateExit && wasVisuallyActive;
                onDevice3DExitDeadline = onDevice3DExiting
                    ? Time.realtimeSinceStartupAsDouble + 0.6
                    : double.PositiveInfinity;
#if ABPLAYER_PICO
                if (!immediateExit && ShouldUsePicoPackingVeil(targetPacking: 1))
                {
                    onDevice3DExiting = true;
                    onDevice3DExitDeadline = Time.realtimeSinceStartupAsDouble + 0.6;
                    EnsurePicoPackingVeil().BeginTransition(1, () =>
                    {
                        if (onDevice3DRequested || !UsesNativeDepthOverlay) return;
                        CallPlayerApi("SetOnDevice3DEnabled", false, true,
                            onDeviceDepth ? onDeviceDepth.StereoStrength : OnDeviceDepthController.DefaultStereoStrength,
                            onDeviceDepth ? onDeviceDepth.Convergence : OnDeviceDepthController.DefaultConvergence);
                    });
                }
                else
                {
                    if (immediateExit) picoPackingVeil?.CancelPendingAndHide(invokePending: false);
                    else picoPackingVeil?.ReleaseToFadeOut();
                    CallPlayerApi("SetOnDevice3DEnabled", false, immediateExit,
                        onDeviceDepth ? onDeviceDepth.StereoStrength : OnDeviceDepthController.DefaultStereoStrength,
                        onDeviceDepth ? onDeviceDepth.Convergence : OnDeviceDepthController.DefaultConvergence);
                }
#else
                CallPlayerApi("SetOnDevice3DEnabled", false, immediateExit,
                    onDeviceDepth ? onDeviceDepth.StereoStrength : OnDeviceDepthController.DefaultStereoStrength,
                    onDeviceDepth ? onDeviceDepth.Convergence : OnDeviceDepthController.DefaultConvergence);
#endif
                UpdateQuestGpuBoostForOnDevice3D(false);
                onDeviceDepth?.SyncAndroidNativeState(false, false, "None", "None", "");
                SyncVideoMaterialConvergenceShift();
                SyncFlatOverlayGeometryParameters(false);
#if ABPLAYER_PICO
                RefreshPicoFlatSourceRankAndConverge();
                ReevaluatePicoHdrRoute(triggerSurfaceRebuild: true);
#endif
                if (changed)
                {
                    OnDevice3DStateChanged?.Invoke();
                    FormatChanged?.Invoke();
                }
                return true;
            }

            if (!onDevice3DRequested && !OnDevice3DMeshActive && !onDevice3DExiting)
            {
                onDeviceDepth.Deactivate();
                return true;
            }

            if (!immediateExit && onDevice3DExiting)
                return true;

            CompleteOnDevice3DExit();
            return true;
        }

#if ABPLAYER_PICO
        bool ShouldUsePicoPackingVeil(int targetPacking) =>
            IsAndroidPlayer && UsesNativeDepthOverlay && flatBound && HasFrame &&
            FlatOverlayVisible && !UsingMeshVideoOutput && !panoRequested &&
            Projection == VideoProjection.Flat && _flatOverlay && _flatOverlay.HasSwappedFrame &&
            _flatOverlay.Packing != targetPacking && !VirtualEnvironmentManager.ScreenHiddenForTransition;

        PicoPackingVeil EnsurePicoPackingVeil()
        {
            if (picoPackingVeil) return picoPackingVeil;
            var go = new GameObject("PicoPackingVeil");
            go.layer = 0;
            picoPackingVeil = go.AddComponent<PicoPackingVeil>();
            picoPackingVeil.Initialize(this);
            return picoPackingVeil;
        }

        public void SetPicoDepthSharpness(int level)
        {
            int clamped = Mathf.Clamp(level, 0, OnDeviceDepthController.PicoSharpnessCount - 1);
            OnDeviceDepthController.PicoDepthSharpness = clamped;
            if (IsAndroidPlayer)
                CallPlayerApi("SetOnDevice3DSharpness", clamped);
            if (OnDevice3DMeshActive && onDeviceDepth && onDeviceDepth.HasValidDepth)
                onDeviceDepth.ReconditionLatestDepth();
            OnDevice3DStateChanged?.Invoke();
        }

        internal bool SetPicoNativeExtreme(bool enabled) =>
            (!enabled || (IsPicoMono2StereoActive && OnDeviceDepthController.PicoUseNativeMono2Stereo)) &&
            CallPlayerApi("SetPicoMono2StereoExtreme", enabled);

        public void SetPicoUseNativeMono2Stereo(bool useNative)
        {
            if (OnDeviceDepthController.PicoUseNativeMono2Stereo == useNative) return;
            if (!useNative && onDeviceDepth) onDeviceDepth.SetPicoExtreme(false);
            OnDeviceDepthController.PicoUseNativeMono2Stereo = useNative;
            if (IsAndroidPlayer)
            {
                CallPlayerApi("SetPicoMono2StereoEnabled", useNative);
                if (onDevice3DRequested || OnDevice3DOverlayActive)
                {
                    CallPlayerApi("SetOnDevice3DSharpness", OnDeviceDepthController.PicoDepthSharpness);
                    if (onDeviceDepth)
                    {
                        SyncAndroidOnDevice3DParams(
                            onDeviceDepth.StereoStrength, onDeviceDepth.Convergence,
                            onDeviceDepth.DepthContrast, onDeviceDepth.AdaptiveContrast,
                            onDeviceDepth.DepthFilterEnabled, onDeviceDepth.SmoothingEnabled,
                            onDeviceDepth.EdgeBlendEnabled);
                    }
                    RefreshPicoFlatSourceRankAndConverge();
                    ReevaluatePicoHdrRoute(triggerSurfaceRebuild: true);
                }
            }
            SyncVideoMaterialConvergenceShift();
            SyncFlatOverlayGeometryParameters(false);
            OnDevice3DStateChanged?.Invoke();
            FormatChanged?.Invoke();
        }
#endif

        void TickOnDevice3DAndroid()
        {
            double now = Time.realtimeSinceStartupAsDouble;
            if (onDevice3DExiting && now >= onDevice3DExitDeadline)
            {
                onDevice3DExiting = false;
                onDevice3DExitDeadline = double.PositiveInfinity;
                SyncFlatOverlayGeometryParameters(false);
            }
            if (onDevice3DRequested && !OnDevice3DOverlayActive &&
                now >= onDevice3DWarmupDeadline)
            {
                Debug.LogWarning("[OnDeviceDepth] Android native Overlay 3D warmup timed out, rolling back to 2D");
                ForceAbortOnDevice3D();
            }
        }

        [UnityEngine.Scripting.Preserve]
        public void OnNativeDepthStateChanged(string payload)
        {
            if (!UsesNativeDepthOverlay) return;
            string value = "";
            if (!TryReadUpdate(payload, out value))
            {
                // Allow session-less "off" cleanup when active slot was already cleared.
                int lastSep = string.IsNullOrEmpty(payload) ? -1 : payload.LastIndexOf('\u001f');
                value = lastSep >= 0 ? payload.Substring(lastSep + 1) : (payload ?? "");
                if (!value.StartsWith("off|", StringComparison.Ordinal)) return;
            }
            string[] parts = (value ?? "").Split('|');
            string state = parts.Length > 0 ? parts[0] : "";
            string backend = parts.Length > 1 ? parts[1] : "";
            string profile = parts.Length > 2 ? parts[2] : "";
            string detail = parts.Length > 3 ? parts[3] : "";

            bool overlayActive = OnDevice3DOverlayActive;
            bool overlayPresenting = onDevice3DOverlayPresenting;
            bool exiting = onDevice3DExiting;
            bool canPresentFlatMono = HasFrame && Projection == VideoProjection.Flat && StereoLayout == 0;
            bool changed = ApplyNativeDepthOverlayState(
                state, onDevice3DRequested, canPresentFlatMono,
                ref overlayActive, ref overlayPresenting, ref exiting,
                out bool shouldAbortError, out bool shouldSyncOverlayGeometry);
            OnDevice3DOverlayActive = overlayActive;
            onDevice3DOverlayPresenting = overlayPresenting;
            onDevice3DExiting = exiting;

            if (string.Equals(state, "ready", StringComparison.Ordinal))
            {
                if (!shouldSyncOverlayGeometry) return;
                onDevice3DExitDeadline = double.PositiveInfinity;
                onDevice3DWarmupDeadline = double.PositiveInfinity;
                bool backendChanged = onDeviceDepth != null &&
                    !string.Equals(onDeviceDepth.ActiveBackendName, backend, StringComparison.Ordinal);
                onDeviceDepth?.SyncAndroidNativeState(true, true, backend, profile, "");
                SyncVideoMaterialConvergenceShift();
                SyncFlatOverlayGeometryParameters(false);
#if ABPLAYER_PICO
                RefreshPicoFlatSourceRankAndConverge();
                ReevaluatePicoHdrRoute(triggerSurfaceRebuild: true);
#endif
                if (changed || backendChanged)
                {
                    OnDevice3DStateChanged?.Invoke();
                    FormatChanged?.Invoke();
                }
            }
            else if (shouldAbortError)
            {
                Debug.LogError($"[OnDeviceDepth] Android native Overlay 3D error: {detail}");
                ForceAbortOnDevice3D();
                onDeviceDepth?.SyncAndroidNativeState(false, false, backend, profile, detail);
                SyncVideoMaterialConvergenceShift();
            }
            else if (string.Equals(state, "off", StringComparison.Ordinal))
            {
                if (!shouldSyncOverlayGeometry) return;
                onDevice3DExitDeadline = double.PositiveInfinity;
                onDeviceDepth?.SyncAndroidNativeState(false, false, "None", "None", "");
                SyncVideoMaterialConvergenceShift();
                SyncFlatOverlayGeometryParameters(false);
#if ABPLAYER_PICO
                RefreshPicoFlatSourceRankAndConverge();
                ReevaluatePicoHdrRoute(triggerSurfaceRebuild: true);
#endif
                if (changed)
                {
                    OnDevice3DStateChanged?.Invoke();
                    FormatChanged?.Invoke();
                }
            }
        }

        void TickOnDevice3DMesh()
        {
            if (onDevice3DRequested && !OnDevice3DMeshActive)
            {
                if (onDeviceDepth == null || !onDeviceDepth.IsActive)
                {
                    ForceAbortOnDevice3D();
                    return;
                }
                if (Time.realtimeSinceStartupAsDouble >= onDevice3DWarmupDeadline)
                {
                    Debug.LogWarning("[OnDeviceDepth] Mesh warmup timed out, rolling back to 2D");
                    ForceAbortOnDevice3D();
                    return;
                }
                if (onDeviceDepth.IsReadyForDisplay(currentTrackedPlaySessionId) && VideoTexture)
                {
                    OnDevice3DMeshActive = true;
                    onDevice3DWarmupDeadline = double.PositiveInfinity;
                    onDeviceDepth.ApplyMaterialState(Relighted.GetSpaitalVideoMaterial(), true);
                    OnDevice3DStateChanged?.Invoke();
                    FormatChanged?.Invoke();
                }
            }
            else if (OnDevice3DMeshActive)
            {
                if (onDeviceDepth == null || !onDeviceDepth.IsActive)
                {
                    CompleteOnDevice3DExit();
                    return;
                }
            }
        }

        void CompleteOnDevice3DExit()
        {
            bool changed = onDevice3DRequested || OnDevice3DOverlayActive || onDevice3DOverlayPresenting || OnDevice3DMeshActive || onDevice3DExiting || stereoUpgradeHandoffActive;
            onDevice3DRequested = false;
            onDevice3DExiting = false;
            onDevice3DOverlayPresenting = false;
            stereoUpgradeHandoffActive = false;
            onDevice3DPausedRetried = false;
            onDevice3DMeshSettleFrames = 0;
            onDevice3DExitDeadline = double.PositiveInfinity;
            onDevice3DWarmupDeadline = double.PositiveInfinity;
            onDevice3DPausedRetryAt = double.PositiveInfinity;
            OnDevice3DOverlayActive = false;
            OnDevice3DMeshActive = false;
            if (UsesNativeDepthOverlay)
            {
#if ABPLAYER_PICO
                if (picoPackingVeil && picoPackingVeil.IsActive)
                    picoPackingVeil.ReleaseToFadeOut();
#endif
                unityRgbFrameReady = false;
                CallPlayerApi("SetOnDevice3DEnabled", false, true,
                    onDeviceDepth ? onDeviceDepth.StereoStrength : OnDeviceDepthController.DefaultStereoStrength,
                    onDeviceDepth ? onDeviceDepth.Convergence : OnDeviceDepthController.DefaultConvergence);
                UpdateQuestGpuBoostForOnDevice3D(false);
                CallPlayerApi("SetUnityRgbOutput", false, false, 1280, 720);
                onDeviceDepth?.SyncAndroidNativeState(false, false, "None", "None", "");
                if (flatBound && !panoRequested)
                {
                    if (!isFlatOverlayModeActive) EnableFlatOverlayMode();
                    if (HasFrame && !flatFrameReady) flatFrameReady = true;
                }
            }
            else
            {
                onDeviceDepth?.Deactivate();
                if (VideoTexture) BindVideoTextureToMaterials(VideoTexture);
            }
            if (changed)
            {
                SyncFlatOverlayGeometryParameters(false);
#if ABPLAYER_PICO
                RefreshPicoFlatSourceRankAndConverge();
                ReevaluatePicoHdrRoute(triggerSurfaceRebuild: true);
#endif
                OnDevice3DStateChanged?.Invoke();
                FormatChanged?.Invoke();
            }
        }

        internal void ClearStereoUpgradeFeatherHandoff()
        {
            if (!stereoUpgradeHandoffActive) return;
            stereoUpgradeHandoffActive = false;
            SyncFlatOverlayGeometryParameters(false);
        }

        internal void ForceAbortOnDevice3D(bool preserveStereoUpgradeFeather = false)
        {
            bool hadVisual3D = OnDevice3DOverlayActive || OnDevice3DMeshActive || onDevice3DExiting || onDevice3DRequested;
            bool handoff = ShouldPreserveStereoUpgradeFeather(
                preserveStereoUpgradeFeather, hadVisual3D, SecondaryReady, cancelRequested, secondaryLayout);
            bool changed = onDevice3DRequested || OnDevice3DOverlayActive || onDevice3DOverlayPresenting || OnDevice3DMeshActive || onDevice3DExiting || (stereoUpgradeHandoffActive != handoff);
            onDevice3DRequested = false;
            onDevice3DExiting = false;
            onDevice3DOverlayPresenting = false;
            stereoUpgradeHandoffActive = handoff;
            onDevice3DPausedRetried = false;
            onDevice3DMeshSettleFrames = 0;
            onDevice3DExitDeadline = double.PositiveInfinity;
            onDevice3DWarmupDeadline = double.PositiveInfinity;
            onDevice3DPausedRetryAt = double.PositiveInfinity;
            OnDevice3DOverlayActive = false;
            OnDevice3DMeshActive = false;
            if (UsesNativeDepthOverlay)
            {
#if ABPLAYER_PICO
                if (picoPackingVeil)
                    picoPackingVeil.CancelPendingAndHide(invokePending: false);
#endif
                unityRgbFrameReady = false;
                CallPlayerApi("SetOnDevice3DEnabled", false, true,
                    onDeviceDepth ? onDeviceDepth.StereoStrength : OnDeviceDepthController.DefaultStereoStrength,
                    onDeviceDepth ? onDeviceDepth.Convergence : OnDeviceDepthController.DefaultConvergence);
                UpdateQuestGpuBoostForOnDevice3D(false);
                CallPlayerApi("SetUnityRgbOutput", false, false, 1280, 720);
                onDeviceDepth?.SyncAndroidNativeState(false, false, "None", "None", "");
            }
            else
            {
                onDeviceDepth?.Deactivate();
                if (VideoTexture) BindVideoTextureToMaterials(VideoTexture);
            }
            if (changed)
            {
                SyncFlatOverlayGeometryParameters(false);
#if ABPLAYER_PICO
                RefreshPicoFlatSourceRankAndConverge();
                ReevaluatePicoHdrRoute(triggerSurfaceRebuild: true);
#endif
                OnDevice3DStateChanged?.Invoke();
                FormatChanged?.Invoke();
            }
        }

        void TickNativeSurface()
        {
            int status = TryTakeSurfaceFrame(out var frame);
            if (status == 0) return;
            int retire = 0;
#if ABPLAYER_PICO
            bool fp16ImportFailed = false;
#endif
            try
            {
                if (status < 0) return;
                retire = frame.id;
                if (_playerAPI == null || !TryReadUpdate(_playerAPI.CallStatic<string>("ConsumeTextureTag", frame.id), out string meta)) return;
                ParseNativeFrameMeta(meta);
#if ABPLAYER_PICO
                // A late ambient-lighting or previous panorama frame must not replace the live texture.
                if (picoFramePanoramaVersion != (picoPanorama ? panoVersion : 0)) return;
                if (picoFramePanoramaVersion == 0 && (incomingSceneLayout >= 0) != picoSceneRequested) return;
#endif
                if (!nativeTexture || nativeTexture.width != frame.width || nativeTexture.height != frame.height ||
                    nativeTextureFormatCode != incomingNativeFormatCode)
                {
                    // RGBA8 UNORM (formatCode=0) or RGBA16F (formatCode=2) imported from HardwareFrames AHB.
                    TextureFormat texFmt = ResolveExternalTextureFormat(incomingNativeFormatCode);
                    Texture2D texture = null;
                    try
                    {
                        texture = Texture2D.CreateExternalTexture(frame.width, frame.height, texFmt, false, true, frame.texture);
                    }
                    catch (Exception e)
                    {
                        Debug.LogWarning($"[PicoHdr] CreateExternalTexture failed (fmt={incomingNativeFormatCode}): {e.Message}");
                    }
                    if (!texture)
                    {
#if ABPLAYER_PICO
                        if (incomingNativeFormatCode == 2) fp16ImportFailed = true;
#endif
                        return;
                    }
                    texture.wrapMode = TextureWrapMode.Clamp;
                    texture.filterMode = FilterMode.Bilinear;
                    if (nativeTexture) Destroy(nativeTexture);
                    nativeTexture = texture;
                    nativeTextureFormatCode = incomingNativeFormatCode;
#if DEVELOPMENT_BUILD || UNITY_EDITOR
                    NativeCreates++;
#endif
                }
                else
                {
                    nativeTexture.UpdateExternalTexture(frame.texture);
#if DEVELOPMENT_BUILD || UNITY_EDITOR
                    NativeChanges++;
#endif
                }
                retire = boundResource;
                boundResource = frame.id;
                NativeBuffersThisSelection++;
#if ABPLAYER_PICO
                picoFrameDv5Mode = incomingFrameDv5Mode;
#endif
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
                BoundVideoSeq = lastNativeFrameSeq;
#endif
#if ABPLAYER_PICO
                // Only publish time after both the session and route checks.
                BoundVideoPtsMs = lastNativeFramePtsMs;
                if (picoSceneLayout != incomingSceneLayout)
                {
                    picoSceneLayout = incomingSceneLayout;
                    SyncStereoLayoutToMaterials();
                    Debug.Log($"[PicoVideo] scene layout={picoSceneLayout} texture={frame.width}x{frame.height} pts={lastNativeFramePtsMs}");
                }
                if (picoPanorama) BindPicoPanoramaFrame();
#endif
                if (nativeSessionConfirmed || lastNativeFrameFullRgb || HasFrame)
                {
                    bool allowPaused = HasFrame || onDevice3DRequested || OnDevice3DMeshActive;
#if ABPLAYER_PICO
                    // A confirmed first frame can arrive after the user paused.
                    allowPaused |= (picoMeshOutput || PicoScenePanel) && unityRgbFrameReady;
#endif
                    PresentFrame(nativeTexture, allowPaused);
                }
                // Graphics-queue-first copy to Unity-owned ring slot happens synchronously while frame.id
                // is bound and BEFORE the previous AHB is retired.
                if (onDeviceDepth && onDeviceDepth.IsActive)
                {
                    onDeviceDepth.OnVideoFrameReceived(nativeTexture, lastNativeFrameSeq, lastNativeFramePtsMs,
                        lastNativeFrameGen, lastNativeFrameFullRgb, currentTrackedPlaySessionId, StereoLayout, sourceIsGamma: true);
                }
            }
            // Enqueue after the wrapper change, in order with Unity's render work.
            finally
            {
                QueueSurfaceEvent(retire);
#if ABPLAYER_PICO
                if (fp16ImportFailed) CallPlayerApi("NotifyPicoFp16AhbImportFailed");
#endif
            }
        }

        void ParseNativeFrameMeta(string meta)
        {
            lastNativeFrameFullRgb = false;
            incomingNativeFormatCode = 0;
#if ABPLAYER_PICO
            lastNativeFramePtsMs = -1L;
            picoFramePanoramaVersion = 0;
            incomingSceneLayout = -1;
            incomingFrameDv5Mode = -1;
            PicoSwapSeqAtImport = PicoSwapToImportUs = -1;
#endif
            if (string.IsNullOrEmpty(meta)) return;
            var parts = meta.Split(',');
            if (parts.Length >= 4)
            {
                long.TryParse(parts[0], out lastNativeFrameSeq);
                if (!long.TryParse(parts[1], out lastNativeFramePtsMs)) lastNativeFramePtsMs = -1L;
                int.TryParse(parts[2], out lastNativeFrameGen);
                lastNativeFrameFullRgb = parts[3] == "1";
#if ABPLAYER_PICO
                if (parts.Length >= 5) int.TryParse(parts[4], out picoFramePanoramaVersion);
                if (parts.Length >= 8 && int.TryParse(parts[7], out int layout) && layout >= 0 && layout <= 2)
                    incomingSceneLayout = layout;
                if (parts.Length >= 7 && long.TryParse(parts[5], out long swapSeq) &&
                    long.TryParse(parts[6], out long importUs))
                {
                    PicoSwapSeqAtImport = swapSeq;
                    PicoSwapToImportUs = importUs;
                }
                if (parts.Length >= 9 && int.TryParse(parts[8], out int fmtCode))
                    incomingNativeFormatCode = fmtCode;
                if (parts.Length >= 10 && int.TryParse(parts[9], out int dv5Mode))
                    incomingFrameDv5Mode = dv5Mode;
#endif
            }
        }
        void DropNativeSurface()
        {
#if ABPLAYER_PICO
            picoWaitForQuad = false;
            picoSceneLayout = -1;
            incomingFrameDv5Mode = -1;
            picoFrameDv5Mode = -1;
            StopPicoPanorama();
#endif
            if (nativeTexture) Destroy(nativeTexture);
            nativeTexture = null;
            nativeTextureFormatCode = 0;
            if (boundResource != 0 && surfaceCommands != null) QueueSurfaceEvent(boundResource);
            boundResource = 0;
        }

        [UnityEngine.Scripting.Preserve]
        public void UpdateVideoTime(string payload)
        {
            if (!TryReadUpdate(payload, out string value)) return;
            string[] parts = value.Split('/', ',');
            if (parts.Length == 2 && long.TryParse(parts[0], out long curMs) && long.TryParse(parts[1], out long durMs) && durMs > 0)
            {
                NativeReportedDurationMs = durMs;
                curMs = Math.Max(0, curMs);
                if (AcceptDecoderPosition(curMs)) ShowTime(curMs, durMs);
            }
        }

        [UnityEngine.Scripting.Preserve]
        public void UpdateVideoProgressSliderValue(string payload)
        {
            if (!TryReadUpdate(payload, out string value)) return;
            if (pendingSeekTargetMs >= 0 && Time.realtimeSinceStartupAsDouble - lastSeekAt < .6) return;
            if (float.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float progress) && !float.IsNaN(progress) && !float.IsInfinity(progress))
            {
                if (!CanSeek || HasPartialSeekCap) progress = currentTrackedDurationMs > 0 ? (float)PositionMs / currentTrackedDurationMs : 0;
                if (_videoProgressController != null) _videoProgressController.UpdateProgressFromNative(progress);
                if (_panoModeController != null) _panoModeController.UpdateProgressFromNative(progress);
            }
        }

        [UnityEngine.Scripting.Preserve]
        public void IsPlayStatusChangedByNative(string isPlayingStr)
        {
            if (!TryReadUpdate(isPlayingStr, out isPlayingStr)) return;
            _isPlyaingByAndroid = string.Equals(isPlayingStr, "true", StringComparison.OrdinalIgnoreCase) || isPlayingStr == "1";
            if (nativeSessionConfirmed) RefreshNativePlaybackState();
        }

        [UnityEngine.Scripting.Preserve]
        public void IsLoadingStatusChangedByNative(string isLoadingStr)
        {
            if (!TryReadUpdate(isLoadingStr, out isLoadingStr)) return;
            nativeBuffering = string.Equals(isLoadingStr, "true", StringComparison.OrdinalIgnoreCase) || isLoadingStr == "1";
            if (nativeSessionConfirmed) RefreshNativePlaybackState();
        }

        [UnityEngine.Scripting.Preserve]
        public void AspectRatioChangedByNative(string aspectStr)
        {
            if (!TryReadUpdate(aspectStr, out aspectStr)) return;
            if (float.TryParse(aspectStr, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float aspect) && aspect > 0.01f)
            {
                if (float.IsNaN(aspect) || float.IsInfinity(aspect)) return;
                lastNativeAspect = aspect;
                RefreshDisplayAspect();
            }
        }

        [UnityEngine.Scripting.Preserve]
        public void OnVideoHighestBitrateChanged(string bitrateStr)
        {
            if (!TryReadUpdate(bitrateStr, out bitrateStr)) return;
            if (int.TryParse(bitrateStr, out int br)) HighestBitrate.Value = br;
        }

        [UnityEngine.Scripting.Preserve]
        public void OnVideoDimensionsChanged(string dimsStr)
        {
            if (!TryReadUpdate(dimsStr, out dimsStr) || string.IsNullOrEmpty(dimsStr)) return;
            var parts = dimsStr.Split('x', 'X', '@');
            if ((parts.Length != 2 && parts.Length != 3) ||
                !int.TryParse(parts[0], out int w) || !int.TryParse(parts[1], out int h)) return;
            if (w <= 0 || h <= 0) return;
            float prevFps = ActiveVideoFrameRate;
            ActiveVideoFrameRate = parts.Length == 3 && float.TryParse(parts[2], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float rate) && float.IsFinite(rate) && rate > 0f ? rate : 0f;
            bool wasUnsupported = IsOnDevice3DResolutionUnsupported;
            bool dimensionsChanged = ActiveVideoWidth != w || ActiveVideoHeight != h;
            ActiveVideoWidth = w;
            ActiveVideoHeight = h;
            if (dimensionsChanged && StereoLayout != 0) RefreshDisplayAspect();
            if (dimensionsChanged) NotifyVideoDimensionsChanged(w, h);
#if ABPLAYER_PICO
            if ((dimensionsChanged || Math.Abs(prevFps - ActiveVideoFrameRate) > 0.1f) &&
                picoLastSourceEyeW > 0 && picoLastSourceEyeH > 0)
            {
                RefreshPicoFlatSourceRankAndConverge();
            }
#endif
            bool nowUnsupported = IsOnDevice3DResolutionUnsupported;
            if (nowUnsupported && (onDevice3DRequested || OnDevice3DOverlayActive))
            {
                string detail = $"video too large for frame sync: {w}x{h}";
                Debug.LogWarning($"[OnDeviceDepth] Disabling on-device 3D for unsupported video size: {w}x{h}");
                ForceAbortOnDevice3D();
                onDeviceDepth?.SyncAndroidNativeState(false, false, "None", "None", detail);
            }
            if (wasUnsupported != nowUnsupported)
            {
                OnDevice3DStateChanged?.Invoke();
                FormatChanged?.Invoke();
            }
        }

        [UnityEngine.Scripting.Preserve]
        public void OnVideoHighestResolutionChanged(string resStr)
        {
            if (!TryReadUpdate(resStr, out resStr)) return;
            if (!int.TryParse(resStr, out int eyeEdge))
            {
                var parts = (resStr ?? "").Split('x', 'X');
                if (parts.Length != 2 || !int.TryParse(parts[0], out int w) || !int.TryParse(parts[1], out int h)) return;
                eyeEdge = Mathf.Min(w / 2, h);
            }
            // Media3 reports the shorter per-eye edge. Both legacy fields expose the selected resolution tier.
            int n = Mathf.CeilToInt(eyeEdge * 1.1f);
            int tier = n >= 3800 ? 4320 : n >= 1900 ? 2160 : n >= 1300 ? 1440 : n >= 1080 ? 1080 :
                       n >= 720 ? 720 : n >= 480 ? 480 : n > 0 ? 360 : 0;
            HighestResolutionWidth.Value = HighestResolutionP.Value = tier;
        }

        [UnityEngine.Scripting.Preserve]
        public void OnPlayedFiveSeconds(string payload) { if (IsCurrentEvent(payload)) OnPlayedFiveSecondsEvent?.Invoke(); }
        [UnityEngine.Scripting.Preserve]
        public void OnPlayedOneMinute(string payload) { if (IsCurrentEvent(payload)) OnPlayedOneMinuteEvent?.Invoke(); }
        [UnityEngine.Scripting.Preserve]
        public void OnPlaybackEnded(string payload)
        {
            if (PlaybackError != null || !IsCurrentEvent(payload)) return;
            nativeBuffering = false;
            PlayIntent.Value = false;
            SetPlaybackState(false, false);
            OnPlaybackEndedEvent?.Invoke();
        }
        [UnityEngine.Scripting.Preserve]
        public void OnPanoModeEnabled(string payload)
        {
            if (!panoRequested || !panoOverlay || !TryReadUpdate(payload, out string value) || !int.TryParse(value, out int version) || version != panoVersion) return;
            if (retiringPanoOverlay)
            {
                panoOverlay.colorScale = retiringPanoOverlay.colorScale;
                panoOverlay.colorOffset = retiringPanoOverlay.colorOffset;
                DestroyRetiringPanoOverlay();
            }
            panoDeadline = double.PositiveInfinity;
            panoDeadlineArmed = false;
            panoFrameReady = true;
            nativeSessionConfirmed = true;
            HasFrame = true;
            RefreshNativePlaybackState();
#if ABPLAYER_PICO
            SyncConfirmedPicoHdrDecision();
#endif
            panoOverlay.transform.SetPositionAndRotation(panoAnchorPosition, panoOrientation);
            ApplyPanoEyeRects();
            var layer = panoOverlay;
            float from = layer.colorScale.w;
            panoFade.Play(this, panoOverlayFadeInDuration, t =>
            {
                if (!layer) return;
                float a = Mathf.Lerp(from, 1f, t);
                layer.colorScale = toneGain * a;
                layer.colorOffset = toneOffset * a;
            });
        }
        [UnityEngine.Scripting.Preserve]
        public void OnPanoModeDisabled(string payload)
        {
            if (panoRequested || !TryReadUpdate(payload, out string value) || !int.TryParse(value, out int version) || version != panoVersion) return;
            FinishPanoExit();
        }

        void FinishPanoExit()
        {
            panoDeadline = double.PositiveInfinity;
            panoDeadlineArmed = false;
            panoSurfaceRouted = false;
            panoFrameReady = false;
            panoFade.Stop(this);
            DestroyRetiringPanoOverlay();
            if (panoOverlay) Destroy(panoOverlay.gameObject);
            panoOverlay = null;
            if (flatBound)
            {
                isFlatOverlayModeActive = true;
                ConfigureFlatSampling();
                CallPlayerApi("EnableFlatOverlayMode");
            }
#if ABPLAYER_PICO
            ReevaluatePicoHdrRoute(triggerSurfaceRebuild: true);
#endif
        }
        [UnityEngine.Scripting.Preserve]
        public void OnFlatOverlayModeDisabled(string payload)
        {
            if (IsCurrentEvent(payload) && !isFlatOverlayModeActive) { flatFrameReady = false; SetFlatOverlayVisible(false); }
        }
        [UnityEngine.Scripting.Preserve]
        public void OnResumeSeekFrameRendered(string payload)
        {
            if (!resumeTransitionActive || resumeGoal < 0 || string.IsNullOrEmpty(payload) || !IsCurrentEvent(payload)) return;
            if (TryReadUpdate(payload, out string value) &&
                float.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float fraction) &&
                float.IsFinite(fraction) && fraction >= 0f && fraction <= 1f && currentTrackedDurationMs > 0 &&
                Math.Abs((fraction - resumeGoal) * currentTrackedDurationMs) <= 750)
            {
                ShowTime((long)(Mathf.Clamp01(fraction) * currentTrackedDurationMs), currentTrackedDurationMs);
                FinishResume("rendered");
            }
        }
        [UnityEngine.Scripting.Preserve]
        public void OnResumeSeekFailed(string payload)
        {
            if (resumeTransitionActive && resumeGoal >= 0 && !string.IsNullOrEmpty(payload) && IsCurrentEvent(payload))
                FailResume("failed");
        }
        void FailResume(string reason)
        {
            LastResumeOutcome = reason;
            Fail("未能恢复上次播放位置，点播放重试");
        }
        [UnityEngine.Scripting.Preserve]
        public void OnFlatOverlayModeEnabled(string payload)
        {
            if (!IsCurrentEvent(payload) || !isFlatOverlayModeActive || panoRequested) return;
            ConfigureFlatSampling();
        }

        void ConfigureFlatSampling()
        {
            SetFlatHorizontalDisparityAdjustment(.015f);
            SyncFlatOverlayGeometryParameters(true);
            SyncFlatOverlayImmersiveParameters(true);
        }
    }
}
