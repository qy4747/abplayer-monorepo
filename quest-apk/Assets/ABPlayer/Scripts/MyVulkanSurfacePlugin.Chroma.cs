using System;
using UnityEngine;

namespace ABPlayer
{
    /// <summary>
    /// Partial extension on MyVulkanSurfacePlugin managing VR180/VR360 vertical alignment
    /// calibration (uPanoVerticalOffset) and isolated ChromaKey / Native Alpha passthrough
    /// shader state (uChromaMode / uChromaParams).
    /// </summary>
    public partial class MyVulkanSurfacePlugin
    {
        public const float PanoVerticalOffsetMin = ChromaKeyRules.Vr180VerticalOffsetMin;
        public const float PanoVerticalOffsetMax = ChromaKeyRules.Vr180VerticalOffsetMax;

        const string ChromaTolerancePrefsKey = "ABPlayer.ChromaKey.Tolerance";
        const string ChromaSmoothnessPrefsKey = "ABPlayer.ChromaKey.Smoothness";
        const string ChromaSpillPrefsKey = "ABPlayer.ChromaKey.SpillSuppression";

        public float PanoVerticalOffset { get; private set; } = 0f;
        public ChromaKeyConfig ChromaKey { get; private set; } = ChromaKeyConfig.Defaults;
        public ChromaKeyMode CurrentChromaKeyMode => ChromaKey.Mode;
        public bool IsChromaKeyActive => ChromaKey.IsActive;
        public bool IsOnDevice3DExiting => onDevice3DExiting;
        public bool StereoEyesSwapped { get; private set; } = false;

        public event Action ChromaKeyChanged;
        public event Action<int, int> VideoDimensionsChanged;

        bool chromaTuningLoaded;

        internal void LoadChromaKeyTuningPrefs()
        {
            if (chromaTuningLoaded) return;
            chromaTuningLoaded = true;
            float tol = ChromaKeyRules.ClampTolerance(PlayerPrefs.GetFloat(ChromaTolerancePrefsKey, ChromaKeyRules.DefaultTolerance));
            float smooth = ChromaKeyRules.ClampSmoothness(PlayerPrefs.GetFloat(ChromaSmoothnessPrefsKey, ChromaKeyRules.DefaultSmoothness));
            float spill = ChromaKeyRules.ClampSpillSuppression(PlayerPrefs.GetFloat(ChromaSpillPrefsKey, ChromaKeyRules.DefaultSpillSuppression));
            ChromaKey = new ChromaKeyConfig(ChromaKey.Mode, tol, smooth, spill);
        }

        internal void SyncChromaAndPanoAlignmentNative()
        {
            LoadChromaKeyTuningPrefs();
            if (!IsAndroidPlayer) return;
            CallPlayerApi("SetPanoVerticalOffset", PanoVerticalOffset);
            CallPlayerApi("SetChromaKeyConfig",
                (int)ChromaKey.Mode,
                ChromaKey.Tolerance,
                ChromaKey.Smoothness,
                ChromaKey.SpillSuppression);
            CallPlayerApi("SetStereoEyeSwap", StereoEyesSwapped);
        }

        public void SetStereoEyeSwap(bool swapped)
        {
            bool changed = StereoEyesSwapped != swapped;
            StereoEyesSwapped = swapped;
            if (IsAndroidPlayer)
                CallPlayerApi("SetStereoEyeSwap", StereoEyesSwapped);
            SyncStereoLayoutToMaterials();
#if ABPLAYER_PICO
            if (picoPanorama && picoPanoramaMaterial)
                SyncPicoPanorama();
#endif
            if (changed) FormatChanged?.Invoke();
        }

        [UnityEngine.Scripting.Preserve]
        public void OnChromaKeyShaderFailed(string reason)
        {
            if (!ChromaKey.IsActive) return;
            Debug.LogWarning("[ABPEnhance] chroma=disable reason=" + (reason ?? ""));
            // PICO may reject the projection layer while the native shader is still active.
            SetChromaKeyMode(ChromaKeyMode.Off, persist: false);
        }

        internal void NotifyVideoDimensionsChanged(int width, int height)
        {
            VideoDimensionsChanged?.Invoke(width, height);
        }

        public void SetPanoVerticalOffset(float offset, bool persist = false)
        {
            if (!float.IsFinite(offset)) return;
            float clamped = ChromaKeyRules.ClampVr180VerticalOffset(offset);
            bool changed = Mathf.Abs(PanoVerticalOffset - clamped) >= 0.00001f;
            PanoVerticalOffset = clamped;
            if (IsAndroidPlayer)
                CallPlayerApi("SetPanoVerticalOffset", PanoVerticalOffset);

            if (persist)
            {
                string mediaKey = PlaybackControlsController.Instance != null
                    ? PlaybackControlsController.Instance.CurrentMediaKey
                    : "";
                if (!string.IsNullOrEmpty(mediaKey))
                {
                    float? stored = Mathf.Abs(clamped) < 0.00005f ? (float?)null : clamped;
                    PerVideoSettingsStore.Instance.UpdateVideo(mediaKey, rec => rec.Vr180VerticalOffset = stored, flushImmediately: false);
                }
            }

            if (changed) FormatChanged?.Invoke();
        }

        public void ResetPanoVerticalOffset(bool persist = false)
        {
            SetPanoVerticalOffset(0f, persist);
        }

        public void SetChromaKeyMode(ChromaKeyMode mode, bool persist = false)
        {
            if (persist) rvmPendingChroma = default;
            LoadChromaKeyTuningPrefs();
            ChromaKeyMode cleanMode = ChromaKeyRules.SanitizeMode((int)mode);
            bool changed = ChromaKey.Mode != cleanMode;

            // On-device 3D and AI portrait matting are mutually exclusive with ChromaKey.
            if (cleanMode != ChromaKeyMode.Off)
            {
                if (IsRvmMattingBusyOrActive)
                    ForceAbortRvmMatting("chroma_key");
                if (onDevice3DRequested || OnDevice3DActive || onDevice3DExiting)
                    ForceAbortOnDevice3D();
            }

            ChromaKey = new ChromaKeyConfig(cleanMode, ChromaKey.Tolerance, ChromaKey.Smoothness, ChromaKey.SpillSuppression);
            if (IsAndroidPlayer)
            {
                CallPlayerApi("SetChromaKeyConfig",
                    (int)ChromaKey.Mode,
                    ChromaKey.Tolerance,
                    ChromaKey.Smoothness,
                    ChromaKey.SpillSuppression);
            }

            if (persist)
            {
                string mediaKey = PlaybackControlsController.Instance != null
                    ? PlaybackControlsController.Instance.CurrentMediaKey
                    : "";
                if (!string.IsNullOrEmpty(mediaKey))
                {
                    int? stored = cleanMode == ChromaKeyMode.Off ? (int?)null : (int)cleanMode;
                    PerVideoSettingsStore.Instance.UpdateVideo(mediaKey, rec => rec.ChromaKeyMode = stored, flushImmediately: false);
                }
            }

            if (changed)
            {
#if ABPLAYER_PICO
                ReevaluatePicoHdrRoute(triggerSurfaceRebuild: true);
#endif
                ChromaKeyChanged?.Invoke();
                FormatChanged?.Invoke();
            }
        }

        public void ToggleChromaKeyMode(ChromaKeyMode requested, bool persist = true)
        {
            SetChromaKeyMode(ChromaKeyRules.ToggleMode(ChromaKey.Mode, requested), persist);
        }

        public void SetChromaKeyParams(float tolerance, float smoothness, float spillSuppression, bool persistPrefs = true)
        {
            LoadChromaKeyTuningPrefs();
            float tol = ChromaKeyRules.ClampTolerance(tolerance);
            float sm = ChromaKeyRules.ClampSmoothness(smoothness);
            float spill = ChromaKeyRules.ClampSpillSuppression(spillSuppression);

            bool changed =
                Mathf.Abs(ChromaKey.Tolerance - tol) >= 0.0005f ||
                Mathf.Abs(ChromaKey.Smoothness - sm) >= 0.0005f ||
                Mathf.Abs(ChromaKey.SpillSuppression - spill) >= 0.0005f;

            ChromaKey = new ChromaKeyConfig(ChromaKey.Mode, tol, sm, spill);
            if (IsAndroidPlayer)
            {
                CallPlayerApi("SetChromaKeyConfig",
                    (int)ChromaKey.Mode,
                    ChromaKey.Tolerance,
                    ChromaKey.Smoothness,
                    ChromaKey.SpillSuppression);
            }

            if (persistPrefs && CanPersistChromaPrefs())
            {
                PlayerPrefs.SetFloat(ChromaTolerancePrefsKey, tol);
                PlayerPrefs.SetFloat(ChromaSmoothnessPrefsKey, sm);
                PlayerPrefs.SetFloat(ChromaSpillPrefsKey, spill);
            }

            if (changed)
                ChromaKeyChanged?.Invoke();
        }

        public void ResetChromaKeyParams(bool persistPrefs = true)
        {
            SetChromaKeyParams(
                ChromaKeyRules.DefaultTolerance,
                ChromaKeyRules.DefaultSmoothness,
                ChromaKeyRules.DefaultSpillSuppression,
                persistPrefs);
        }

        static bool CanPersistChromaPrefs()
        {
            try
            {
                if (PlayerApp.GetNetworkManager()?.Connections.IsPreview == true)
                    return false;
            }
            catch { }
            return true;
        }
    }
}
