using System;
using System.Globalization;

namespace ABPlayer
{
    /// <summary>
    /// Pure C# rules for the 5-channel video picture adjustment pipeline:
    /// [0]=Brightness, [1]=Contrast, [2]=Temperature, [3]=Tint, [4]=Saturation.
    /// Kept Unity-free so PlaybackRules.Tests can validate math, presets, and backwards-compatible persistence.
    /// </summary>
    public static class PictureToneRules
    {
        public const int ChannelCount = 5;
        public const int BrightnessChannel = 0;
        public const int ContrastChannel = 1;
        public const int TemperatureChannel = 2;
        public const int TintChannel = 3;
        public const int SaturationChannel = 4;
        // Sharpening is independent of colour presets and the legacy five-value preference.
        public const int SharpenChannel = ChannelCount;
        public const int SharpenMax = 100;

        public const int MinValue = -50;
        public const int MaxValue = 50;

        public const int PresetOriginal = 0;
        public const int PresetWarm = 1;
        public const int PresetCool = 2;

        public static int ClampValue(int value)
        {
            if (value < MinValue) return MinValue;
            if (value > MaxValue) return MaxValue;
            return value;
        }

        public static int ClampSharpen(int value) => Math.Max(0, Math.Min(SharpenMax, value));

        /// <summary>
        /// Maps [-50..+50] to [0.0..1.5]:
        /// -50 = 0.0 (grayscale), 0 = 1.0 (exact neutral pass-through), +50 = 1.5 (gentle cap to avoid 8-bit chroma clipping).
        /// </summary>
        public static float ComputeSaturationMultiplier(int value)
        {
            int clamped = ClampValue(value);
            if (clamped == 0) return 1f;
            return clamped < 0 ? 1f + 0.02f * clamped : 1f + 0.01f * clamped;
        }

        public static void ComputeToneVectors(
            int brightness,
            int contrast,
            int temperature,
            int tint,
            int saturation,
            out float gainR,
            out float gainG,
            out float gainB,
            out float offset,
            out float saturationMultiplier)
        {
            float b = ClampValue(brightness) / 10f;
            float c = ClampValue(contrast) / 10f;
            float t = ClampValue(temperature) / 10f;
            float g = ClampValue(tint) / 10f;

            float contrastMul = 1f + 0.07f * c;
            float rMul = t >= 0f ? 1f + 0.015f * t : 1f + 0.055f * t;
            float bMul = t >= 0f ? 1f - 0.055f * t : 1f - 0.015f * t;
            float gMul = 1f - 0.035f * g;

            gainR = Math.Max(0.2f, contrastMul * rMul);
            gainG = Math.Max(0.2f, contrastMul * gMul);
            gainB = Math.Max(0.2f, contrastMul * bMul);
            offset = 0.5f * (1f - contrastMul) + 0.035f * b;
            saturationMultiplier = ComputeSaturationMultiplier(saturation);
        }

        public static bool IsNeutral(int[] values)
        {
            if (values == null || values.Length < ChannelCount) return true;
            for (int i = 0; i < ChannelCount; i++)
            {
                if (values[i] != 0) return false;
            }
            return true;
        }

        public static bool MatchesPreset(int[] values, int presetIndex)
        {
            if (values == null || values.Length < ChannelCount) return presetIndex == PresetOriginal;
            switch (presetIndex)
            {
                case PresetWarm:
                    return values[0] == 0 && values[1] == 0 && values[2] == 40 && values[3] == 0 && values[4] == 0;
                case PresetCool:
                    return values[0] == 0 && values[1] == 0 && values[2] == -40 && values[3] == 0 && values[4] == 0;
                default:
                    return IsNeutral(values);
            }
        }

        /// <summary>
        /// Parses persisted settings, accepting both legacy 4-channel ("b,c,t,g")
        /// and current 5-channel ("b,c,t,g,s") formats. Missing saturation defaults to 0.
        /// </summary>
        public static bool TryParseSerialized(string saved, int[] target)
        {
            if (string.IsNullOrEmpty(saved) || target == null || target.Length < ChannelCount) return false;
            string[] parts = saved.Split(',');
            if (parts.Length != 4 && parts.Length != ChannelCount) return false;

            int[] parsed = new int[ChannelCount];
            for (int i = 0; i < parts.Length; i++)
            {
                if (!int.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int val))
                    return false;
                parsed[i] = ClampValue(val);
            }
            for (int i = 0; i < ChannelCount; i++)
                target[i] = parsed[i];
            return true;
        }

        public static string Serialize(int[] values)
        {
            if (values == null || values.Length < ChannelCount) return "0,0,0,0,0";
            return string.Format(
                CultureInfo.InvariantCulture,
                "{0},{1},{2},{3},{4}",
                ClampValue(values[0]),
                ClampValue(values[1]),
                ClampValue(values[2]),
                ClampValue(values[3]),
                ClampValue(values[4]));
        }

        public static string FormatChannelValue(int channel, int value)
        {
            if (value == 0) return "0";
            switch (channel)
            {
                case SharpenChannel:
                    return ClampSharpen(value).ToString(CultureInfo.InvariantCulture);
                case TemperatureChannel:
                    return value > 0 ? $"暖 +{value}" : $"冷 {value}";
                case TintChannel:
                    return value > 0 ? $"紫 +{value}" : $"绿 {value}";
                default:
                    return value > 0 ? $"+{value}" : value.ToString(CultureInfo.InvariantCulture);
            }
        }
    }
}
