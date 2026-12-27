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
    }
}
