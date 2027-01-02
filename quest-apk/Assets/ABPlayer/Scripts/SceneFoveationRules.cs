using System;
using ABPlayer.SceneKit;

namespace ABPlayer
{
    public enum FoveationTier
    {
        Off = 0,
        Low = 1,
        Medium = 2,
        High = 3,
    }

    public readonly struct FoveationConfig : IEquatable<FoveationConfig>
    {
        public readonly FoveationTier Level;
        public readonly bool Dynamic;

        public FoveationConfig(FoveationTier level, bool dynamic)
        {
            Level = level;
            Dynamic = dynamic;
        }

        public bool Equals(FoveationConfig other) => Level == other.Level && Dynamic == other.Dynamic;
        public override bool Equals(object obj) => obj is FoveationConfig other && Equals(other);
        public override int GetHashCode() => ((int)Level << 1) | (Dynamic ? 1 : 0);
        public static bool operator ==(FoveationConfig a, FoveationConfig b) => a.Equals(b);
        public static bool operator !=(FoveationConfig a, FoveationConfig b) => !a.Equals(b);
        public override string ToString() => Dynamic ? $"{Level}Dynamic" : Level.ToString();
    }

    /// <summary>
    /// Pure policy rules for per-scene Fixed Foveated Rendering (FFR).
    /// Kept UnityEngine-free so PlaybackRules.Tests validates layering, parsing, and
    /// runtime resolution directly without Unity Editor overhead.
    /// </summary>
    public static class SceneFoveationRules
    {
        public static readonly FoveationConfig DefaultVirtualEnvironment = new(FoveationTier.Medium, false);
        public static readonly FoveationConfig PassthroughPlayback = new(FoveationTier.Low, true);
        public static readonly FoveationConfig PassthroughPanel = new(FoveationTier.Off, false);

        public const float PicoPanelMissedFrameMultiplier = 1.20f;
        public const float PicoPanelHealthyDecayRate = 1.00f;
        public const float PicoPanelTriggerSeconds = 0.50f;

        public const float PicoPlaybackMissedFrameMultiplier = 1.15f;
        public const float PicoPlaybackHealthyDecayRate = 0.12f;
        public const float PicoPlaybackTriggerSeconds = 0.42f;
        public const float PicoMaxMissedFrameCreditSeconds = 0.04f;

        public const float PicoAdaptiveRelaxHealthyMultiplier = 1.12f;
        public const float PicoAdaptiveRelaxHoldSeconds = 4.0f;
        public const float PicoMaxHealthyFrameCreditSeconds = 0.05f;

        public static bool IsDefined(SceneFoveation value) =>
            value >= SceneFoveation.Default && value <= SceneFoveation.HighDynamic;

        public static SceneFoveation Sanitize(SceneFoveation value) =>
            IsDefined(value) ? value : SceneFoveation.Default;

        /// <summary>
        /// Resolves layered scene foveation preference:
        /// tuning override (embedded or sidecar) -> descriptor/manifest -> Default.
        /// An explicit tuning override of SceneFoveation.Default resets to host default.
        /// </summary>
        public static SceneFoveation ResolveEffective(SceneFoveation sceneDeclared, SceneFoveation? tuningOverride)
        {
            if (tuningOverride.HasValue)
                return Sanitize(tuningOverride.Value);
            return Sanitize(sceneDeclared);
        }

        /// <summary>
        /// Parses a JSON tuning value: case-insensitive name (optional '-'/'_'/' ' separators)
        /// or integer enum value 0..7.
        /// </summary>
        public static bool TryParse(string raw, out SceneFoveation parsed)
        {
            parsed = SceneFoveation.Default;
            if (string.IsNullOrWhiteSpace(raw)) return false;

            string trimmed = raw.Trim();
            if (int.TryParse(trimmed, out int numeric))
            {
                var candidate = (SceneFoveation)numeric;
                if (!IsDefined(candidate)) return false;
                parsed = candidate;
                return true;
            }

            if (trimmed.Length > 32) return false;
            Span<char> buf = stackalloc char[trimmed.Length];
            int len = 0;
            for (int i = 0; i < trimmed.Length; i++)
            {
                char c = trimmed[i];
                if (c == '-' || c == '_' || char.IsWhiteSpace(c)) continue;
                buf[len++] = char.ToLowerInvariant(c);
            }
            string normalized = buf.Slice(0, len).ToString();
            switch (normalized)
            {
                case "default":
                case "auto":
                    parsed = SceneFoveation.Default; return true;
                case "off":
                case "none":
                    parsed = SceneFoveation.Off; return true;
                case "low":
                case "lowstatic":
                    parsed = SceneFoveation.Low; return true;
                case "medium":
                case "med":
                case "mediumstatic":
                    parsed = SceneFoveation.Medium; return true;
                case "high":
                case "highstatic":
                    parsed = SceneFoveation.High; return true;
                case "lowdynamic":
                case "dynamiclow":
                    parsed = SceneFoveation.LowDynamic; return true;
                case "mediumdynamic":
                case "dynamicmedium":
                case "meddynamic":
                    parsed = SceneFoveation.MediumDynamic; return true;
                case "highdynamic":
                case "dynamichigh":
                    parsed = SceneFoveation.HighDynamic; return true;
                default:
                    return false;
            }
        }

        public static string FormatCanonical(SceneFoveation value) => Sanitize(value) switch
        {
            SceneFoveation.Off => "off",
            SceneFoveation.Low => "low",
            SceneFoveation.Medium => "medium",
            SceneFoveation.High => "high",
            SceneFoveation.LowDynamic => "lowDynamic",
            SceneFoveation.MediumDynamic => "mediumDynamic",
            SceneFoveation.HighDynamic => "highDynamic",
            _ => "default",
        };

        /// <summary>
        /// Resolves the final runtime FFR level and dynamic flag.
        /// Strictly honors any explicit scene foveation choice (including Off).
        /// </summary>
        public static FoveationConfig Resolve(bool envActiveOrEntering, bool panelMode, SceneFoveation effectiveSceneFoveation)
        {
            if (!envActiveOrEntering)
                return panelMode ? PassthroughPanel : PassthroughPlayback;

            return Sanitize(effectiveSceneFoveation) switch
            {
                SceneFoveation.Off => new FoveationConfig(FoveationTier.Off, false),
                SceneFoveation.Low => new FoveationConfig(FoveationTier.Low, false),
                SceneFoveation.Medium => new FoveationConfig(FoveationTier.Medium, false),
                SceneFoveation.High => new FoveationConfig(FoveationTier.High, false),
                SceneFoveation.LowDynamic => new FoveationConfig(FoveationTier.Low, true),
                SceneFoveation.MediumDynamic => new FoveationConfig(FoveationTier.Medium, true),
                SceneFoveation.HighDynamic => new FoveationConfig(FoveationTier.High, true),
                _ => DefaultVirtualEnvironment,
            };
        }

        /// <summary>
        /// Determines whether PICO's adaptive eye-buffer Medium FFR budget may run
        /// for a <see cref="SceneFoveation.Default"/> virtual environment.
        /// During video playback (<paramref name="panelMode"/> == false), eye-buffer FFR is
        /// allowed only when flat video renders on an independent OpenXR compositor quad layer
        /// (<paramref name="usingMeshVideoOutput"/> == false and <paramref name="panoramaActive"/> == false)
        /// and photo viewing is closed, so neither video nor explicit Off line-art scenes blur.
        /// </summary>
        public static bool CanUsePicoAdaptiveSceneFoveation(
            bool virtualEnvironmentSelected,
            bool hiddenForPanorama,
            bool photoOpen,
            SceneFoveation effectiveSceneFoveation,
            bool panelMode,
            bool hasVideoPlayer,
            bool usingMeshVideoOutput,
            bool panoramaActive)
        {
            if (!virtualEnvironmentSelected || hiddenForPanorama || photoOpen)
                return false;
            if (Sanitize(effectiveSceneFoveation) != SceneFoveation.Default)
                return false;
            if (panelMode)
                return true;
            return hasVideoPlayer && !usingMeshVideoOutput && !panoramaActive;
        }

        /// <summary>
        /// Determines whether an already-active adaptive Medium FFR state on PICO should be
        /// preserved across an environment change event instead of dropping back to Off and
        /// re-accumulating missed frames through the transition and arrival window.
        /// Returns false whenever returning to passthrough, entering an explicit scene policy
        /// (e.g. Off for line-art rooms), or switching into panorama/photo/mesh video modes.
        /// </summary>
        public static bool ShouldPreservePicoAdaptiveFoveationOnEnvironmentChange(
            bool hasActiveAdaptiveFoveation,
            bool virtualEnvironmentSelected,
            bool hiddenForPanorama,
            bool photoOpen,
            SceneFoveation effectiveSceneFoveation,
            bool panelMode,
            bool hasVideoPlayer,
            bool usingMeshVideoOutput,
            bool panoramaActive)
        {
            return hasActiveAdaptiveFoveation && CanUsePicoAdaptiveSceneFoveation(
                virtualEnvironmentSelected,
                hiddenForPanorama,
                photoOpen,
                effectiveSceneFoveation,
                panelMode,
                hasVideoPlayer,
                usingMeshVideoOutput,
                panoramaActive);
        }

        /// <summary>
        /// Advances the missed-frame budget for the next eye-buffer FFR tier.
        /// During compositor-quad playback (<paramref name="panelMode"/> == false), uses a 1.15x
        /// VSync missed-frame threshold and 0.12x healthy-frame drain so steady 76-84 FPS scenes
        /// (1 missed VSync every 5-12 frames) accumulate cleanly to trigger Medium FFR while
        /// >= 87 FPS scenes drain back to zero without false activation.
        /// </summary>
        public static bool StepPicoAdaptiveFoveationBudget(
            ref float missedSeconds,
            float unscaledDeltaTime,
            float refreshRate,
            bool panelMode,
            FoveationTier currentTier = FoveationTier.Off)
        {
            if (!float.IsFinite(unscaledDeltaTime) || unscaledDeltaTime <= 0f ||
                !float.IsFinite(refreshRate) || refreshRate <= 0f)
            {
                return false;
            }
            if (!float.IsFinite(missedSeconds) || missedSeconds < 0f)
                missedSeconds = 0f;

            float missedMult = panelMode ? PicoPanelMissedFrameMultiplier : PicoPlaybackMissedFrameMultiplier;
            float decayRate = panelMode ? PicoPanelHealthyDecayRate : PicoPlaybackHealthyDecayRate;
            float triggerSec = panelMode ? PicoPanelTriggerSeconds : PicoPlaybackTriggerSeconds;

            if (panelMode && currentTier == FoveationTier.Off)
            {
                // Steady 12 ms frames miss 90 Hz without ever crossing the 13.33 ms spike threshold.
                // Allow 4% jitter and cap each contribution so isolated UI stalls cannot request Low.
                float period = 1f / refreshRate;
                float excess = Math.Min(unscaledDeltaTime, 1.12f * period) - 1.04f * period;
                missedSeconds = Math.Max(0f, missedSeconds + excess);
                triggerSec = 2f * period;
            }
            else if (unscaledDeltaTime * refreshRate > missedMult)
            {
                missedSeconds += Math.Min(unscaledDeltaTime, PicoMaxMissedFrameCreditSeconds);
            }
            else
            {
                missedSeconds = Math.Max(0f, missedSeconds - unscaledDeltaTime * decayRate);
            }

            if (missedSeconds < triggerSec)
                return false;

            missedSeconds = 0f;
            return true;
        }

        /// <summary>
        /// Steps PICO's adaptive eye-buffer FFR ladder upward one notch at a time:
        /// Off -> Low -> Medium (capped at Medium). Trying Low first lets borderline scenes
        /// recover frame budget with minimal peripheral softness before escalating to Medium.
        /// </summary>
        public static FoveationTier NextPicoAdaptiveFoveationTier(FoveationTier current) => current switch
        {
            FoveationTier.Off => FoveationTier.Low,
            FoveationTier.Low => FoveationTier.Medium,
            _ => FoveationTier.Medium,
        };

        /// <summary>
        /// Steps PICO's adaptive eye-buffer FFR ladder downward one notch at a time:
        /// Medium -> Low -> Off.
        /// </summary>
        public static FoveationTier PreviousPicoAdaptiveFoveationTier(FoveationTier current) => current switch
        {
            FoveationTier.High => FoveationTier.Medium,
            FoveationTier.Medium => FoveationTier.Low,
            _ => FoveationTier.Off,
        };

        /// <summary>
        /// Advances the clean-frame streak used to step down preserved adaptive FFR
        /// (Medium -> Low -> Off) after switching to a lighter scene in catalog mode.
        /// Playback mode never probes downward mid-movie, and any missed frame resets
        /// the clean streak.
        /// </summary>
        public static bool StepPicoAdaptiveFoveationRelax(
            ref float healthySeconds,
            float unscaledDeltaTime,
            float refreshRate,
            bool panelMode,
            bool relaxEligible,
            FoveationTier currentTier)
        {
            if (!panelMode || !relaxEligible || currentTier <= FoveationTier.Off)
            {
                healthySeconds = 0f;
                return false;
            }
            if (!float.IsFinite(unscaledDeltaTime) || unscaledDeltaTime <= 0f ||
                !float.IsFinite(refreshRate) || refreshRate <= 0f)
            {
                return false;
            }
            if (!float.IsFinite(healthySeconds) || healthySeconds < 0f)
                healthySeconds = 0f;

            if (unscaledDeltaTime * refreshRate > PicoAdaptiveRelaxHealthyMultiplier)
            {
                healthySeconds = 0f;
                return false;
            }

            healthySeconds += Math.Min(unscaledDeltaTime, PicoMaxHealthyFrameCreditSeconds);
            if (healthySeconds < PicoAdaptiveRelaxHoldSeconds)
                return false;

            healthySeconds = 0f;
            return true;
        }
    }
}
