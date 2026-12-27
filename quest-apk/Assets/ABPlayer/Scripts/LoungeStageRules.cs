using System;
using System.Collections.Generic;

namespace ABPlayer
{
    public enum MusicStageTheme
    {
        // Keep explicit numeric IDs >= 4 so ABPlayerMusicStageDome / Grid shaders and saved prefs stay stable.
        Ferrofluid = 4,
        Ink = 5,
        Rain = 6,
        EventHorizon = 7,
        CutLight = 8,
        LightForest = 9,
        WhaleSong = 10,
        Bloom = 11
    }

    public enum MusicStageLyricMode
    {
        Stage = 0,
        Cinema = 1,
        Minimal = 2,
        Projection = 3
    }

    public readonly struct StageRgb
    {
        public readonly float R, G, B;

        public StageRgb(float r, float g, float b)
        {
            R = Clamp01(r);
            G = Clamp01(g);
            B = Clamp01(b);
        }

        static float Clamp01(float v) => !float.IsFinite(v) ? 0f : v < 0f ? 0f : v > 1f ? 1f : v;
    }

    // A sustained rise relative to this track's recent loudness brings the droplets
    // back together. A lone kick shouldn't trigger a change of scene.
    public struct StageDynamics
    {
        float elapsed, shortLevel, longLevel, rising, refractory;
        public float Gather { get; private set; }

        public void Step(float bass, float mid, float high, float dt)
        {
            if (!(dt > 0f)) return;
            float level = .35f * bass + .5f * mid + .15f * high;
            if (elapsed == 0f) shortLevel = longLevel = level;
            elapsed += dt;
            shortLevel += (level - shortLevel) * (1 - (float)Math.Exp(-dt * 3.8f));
            longLevel += (level - longLevel) * (1 - (float)Math.Exp(-dt * .24f));
            rising = shortLevel > longLevel * 1.18f + .035f ? rising + dt : 0;
            refractory -= dt;
            if (elapsed > 2f && rising > .38f && refractory <= 0)
            {
                refractory = 5;
                rising = 0;
            }
            Gather = Math.Clamp(Math.Min((5 - refractory) * 2.4f, (refractory - 3) * 1.05f), 0f, 1f);
        }
    }

    /// <summary>
    /// Pure, Unity-free rules for the immersive 3D music stage: spectrum smoothing,
    /// album-cover palette extraction, lyric progress/depth layout, and theme labels.
    /// Compiled into both Unity and Tools/PlaybackRules.Tests.
    /// </summary>
    public static class LoungeStageRules
    {
        public const int SpectrumBands = 32;
        public const int SpectrumPacketLength = 36;
        public const int BassIndex = 32;
        public const int MidIndex = 33;
        public const int HighIndex = 34;
        public const int BeatIndex = 35;

        public const int ThemeCount = 8;
        public const int LyricModeCount = 4;
        public const int MinLyricOffsetMs = -5000;
        public const int MaxLyricOffsetMs = 5000;

        public static int ClampLyricOffsetMs(int offsetMs) =>
            Math.Clamp(offsetMs, MinLyricOffsetMs, MaxLyricOffsetMs);

        /// <summary>
        /// Applies manual lyric sync compensation: positive shifts lyrics earlier (fixes lagging lyrics),
        /// negative shifts lyrics later (fixes early lyrics).
        /// </summary>
        public static long ApplyLyricOffset(long playbackPositionMs, int offsetMs) =>
            Math.Max(0L, playbackPositionMs + ClampLyricOffsetMs(offsetMs));

        public static string FormatLyricOffset(int offsetMs)
        {
            int clamped = ClampLyricOffsetMs(offsetMs);
            if (clamped == 0) return "同步 0.0s";
            float sec = Math.Abs(clamped) * 0.001f;
            return clamped > 0 ? $"提前 +{sec:0.0}s" : $"延后 -{sec:0.0}s";
        }

        public static readonly MusicStageTheme[] AllThemes =
        {
            MusicStageTheme.Ferrofluid,
            MusicStageTheme.Ink,
            MusicStageTheme.Rain,
            MusicStageTheme.EventHorizon,
            MusicStageTheme.CutLight,
            MusicStageTheme.LightForest,
            MusicStageTheme.WhaleSong,
            MusicStageTheme.Bloom
        };

        public static MusicStageTheme NormalizeTheme(int raw)
        {
            for (int i = 0; i < AllThemes.Length; i++)
                if ((int)AllThemes[i] == raw) return AllThemes[i];
            return MusicStageTheme.EventHorizon;
        }

        public static string ThemeDisplayName(MusicStageTheme theme) => theme switch
        {
            MusicStageTheme.Ferrofluid => "磁流体",
            MusicStageTheme.Ink => "墨烟",
            MusicStageTheme.Rain => "蝶雨",
            MusicStageTheme.EventHorizon => "事件视界",
            MusicStageTheme.CutLight => "镂光",
            MusicStageTheme.LightForest => "光之林",
            MusicStageTheme.WhaleSong => "鲸歌",
            MusicStageTheme.Bloom => "万物有声",
            _ => "事件视界"
        };

        public static string LyricModeDisplayName(MusicStageLyricMode mode) => mode switch
        {
            MusicStageLyricMode.Stage => "流光",
            MusicStageLyricMode.Cinema => "叠句",
            MusicStageLyricMode.Minimal => "单句",
            MusicStageLyricMode.Projection => "投影",
            _ => "流光"
        };

        public static MusicStageTheme NextTheme(MusicStageTheme current)
        {
            for (int i = 0; i < AllThemes.Length; i++)
                if (AllThemes[i] == current) return AllThemes[(i + 1) % AllThemes.Length];
            return AllThemes[0];
        }

        public static MusicStageLyricMode NextLyricMode(MusicStageLyricMode current) =>
            (MusicStageLyricMode)(((int)current + 1) % LyricModeCount);

        /// <summary>
        /// Frame-rate independent attack/release envelope smoothing across all 36 audio channels.
        /// </summary>
        public static void SmoothSpectrumFrame(float[] raw36, float[] smooth36, float dt)
        {
            if (smooth36 == null || smooth36.Length < SpectrumPacketLength) return;
            float safeDt = float.IsFinite(dt) && dt > 0f ? Math.Min(dt, 0.1f) : 1f / 72f;
            float attack = 1f - (float)Math.Exp(-26.0 * safeDt);
            float release = 1f - (float)Math.Exp(-7.5 * safeDt);
            float beatRelease = 1f - (float)Math.Exp(-5.2 * safeDt);

            for (int i = 0; i < SpectrumPacketLength; i++)
            {
                float target = raw36 != null && i < raw36.Length && float.IsFinite(raw36[i])
                    ? Math.Clamp(raw36[i], 0f, 1f)
                    : 0f;
                float prev = float.IsFinite(smooth36[i]) ? smooth36[i] : 0f;
                float rate = target > prev ? attack : (i == BeatIndex ? beatRelease : release);
                float next = prev + (target - prev) * rate;
                smooth36[i] = next < 0.0005f ? 0f : Math.Clamp(next, 0f, 1f);
            }
        }

        /// <summary>
        /// Analyser-style caps and a slow body envelope for the stage spectrum texture (G and B channels).
        /// A cap jumps to every new high, rests briefly, then falls at a constant speed, so rhythm reads as
        /// rising bars with markers drifting down. The body lags behind and carries the overall shape.
        /// </summary>
        public const float PeakHoldSeconds = 0.16f;
        public const float PeakFallPerSecond = 0.75f;

        public static void StepSpectrumPeaks(float[] level, float[] peak, float[] hold, float[] body, float dt)
        {
            if (level == null || peak == null || hold == null || body == null || !(dt > 0f)) return;
            float safeDt = Math.Min(dt, 0.1f);
            int n = Math.Min(SpectrumBands, Math.Min(level.Length, Math.Min(peak.Length, Math.Min(hold.Length, body.Length))));
            for (int i = 0; i < n; i++)
            {
                float v = float.IsFinite(level[i]) ? Math.Clamp(level[i], 0f, 1f) : 0f;
                if (v >= peak[i])
                {
                    peak[i] = v;
                    hold[i] = PeakHoldSeconds;
                }
                else if ((hold[i] -= safeDt) <= 0f)
                {
                    hold[i] = 0f;
                    peak[i] = Math.Max(v, peak[i] - PeakFallPerSecond * safeDt);
                }
                float rate = v > body[i] ? 3.2f : 1.1f;
                body[i] += (v - body[i]) * (1f - (float)Math.Exp(-rate * safeDt));
            }
        }

        /// <summary>
        /// Synthesizes a musical preview spectrum when running in Unity Editor without Android Media3.
        /// </summary>
        public static void SynthesizePreviewSpectrum(float timeSec, float[] dst36)
        {
            if (dst36 == null || dst36.Length < SpectrumPacketLength) return;
            float t = float.IsFinite(timeSec) ? timeSec : 0f;
            float beatPhase = (t * 2.0f) % 1.0f; // 120 BPM
            float beat = (float)Math.Exp(-beatPhase * 6.5f);
            float bassSum = 0f, midSum = 0f, highSum = 0f;

            for (int b = 0; b < SpectrumBands; b++)
            {
                float norm = b / (float)(SpectrumBands - 1);
                float lowWeight = (float)Math.Exp(-norm * 3.8f);
                float wave1 = 0.5f + 0.5f * (float)Math.Sin(t * (2.8f + b * 0.27f) + b * 0.45f);
                float wave2 = 0.5f + 0.5f * (float)Math.Cos(t * (1.7f + b * 0.19f) - b * 0.31f);
                float val = Math.Clamp(0.14f + 0.48f * wave1 * wave2 + 0.42f * beat * lowWeight, 0f, 1f);
                dst36[b] = val;
                if (b < 6) bassSum += val;
                else if (b < 20) midSum += val;
                else highSum += val;
            }
            dst36[BassIndex] = bassSum / 6f;
            dst36[MidIndex] = midSum / 14f;
            dst36[HighIndex] = highSum / 12f;
            dst36[BeatIndex] = beat;
        }

        /// <summary>
        /// Computes 0..1 interpolated progress within the currently active lyric line for karaoke glow sweep.
        /// </summary>
        public static float ComputeLyricLineProgress(
            IReadOnlyList<(long ms, string text, string translation)> lines,
            int activeIndex,
            long smoothPosMs,
            long durationMs)
        {
            if (lines == null || activeIndex < 0 || activeIndex >= lines.Count) return 0f;
            long startMs = lines[activeIndex].ms;
            long endMs = activeIndex + 1 < lines.Count
                ? lines[activeIndex + 1].ms
                : (durationMs > startMs ? durationMs : startMs + 5000L);
            long span = Math.Max(400L, Math.Min(12000L, endMs - startMs));
            return Math.Clamp((smoothPosMs - startMs) / (float)span, 0f, 1f);
        }

        // The projection is authored around 3.5 m. Keep room for the outgoing strokes behind it.
        public static (float uiScale, float depth, float size, float travel) FitVenueLyrics(
            float distance, float width, float radius)
        {
            float curve = ScreenCurvatureRules.ResolveFixedVenueRadius(radius, width);
            ScreenCurvatureRules.EvaluateCylinderSurfaceLocal(width * .5f, 0, curve, out _, out _, out float wing);
            float clear = Math.Max(.35f, distance + wing);
            float depth = Math.Min(3.5f, clear * .76f);
            float size = Math.Min(1f, depth * Math.Clamp(width / distance / 4.6f, .18f, .28f));
            return (Math.Min(1f, clear / 3.8f), depth, size, Math.Min(size, (clear - depth) * .5f));
        }

        /// <summary>
        /// Computes 3D vertical offset, Z depth curvature, scale, and opacity for a lyric slot relative
        /// to the active line (0 = active line, negative = past above, positive = upcoming below).
        /// </summary>
        public static void ComputeLyricSlotLayout(
            int relativeOffset,
            MusicStageLyricMode mode,
            float beatPulse,
            out float yMeters,
            out float zDepthMeters,
            out float scale,
            out float alpha)
        {
            int abs = Math.Abs(relativeOffset);
            // The beat belongs in the light and the fluid, never in the reading plane.
            yMeters = relativeOffset < 0 ? .128f : relativeOffset > 0 ? -.176f : 0f;
            zDepthMeters = abs == 0 ? 0f : .055f;
            scale = abs == 0 ? 1f : .68f;
            alpha = relativeOffset switch
            {
                0 => 1f,
                1 when mode != MusicStageLyricMode.Minimal => .65f,
                -1 when mode == MusicStageLyricMode.Cinema => .46f,
                _ => 0f
            };
        }

        /// <summary>
        /// Extracts a vibrant 3-color harmonious palette (Primary, Secondary, Accent) from RGBA32 album art,
        /// avoiding muddy grays, near-black shadows, and blown-out white pixels. Falls back cleanly to a
        /// deterministic song-seeded palette when cover data is absent or monochromatic.
        /// </summary>
        public static void ExtractHarmoniousPalette(
            byte[] rgba32,
            int width,
            int height,
            string seedKey,
            out StageRgb primary,
            out StageRgb secondary,
            out StageRgb accent)
        {
            const int hueBuckets = 12;
            var weights = new float[hueBuckets];
            var sumR = new float[hueBuckets];
            var sumG = new float[hueBuckets];
            var sumB = new float[hueBuckets];
            float totalWeight = 0f;

            if (rgba32 != null && width > 0 && height > 0 && rgba32.Length >= width * height * 4)
            {
                int stepX = Math.Max(1, width / 16);
                int stepY = Math.Max(1, height / 16);
                for (int y = 0; y < height; y += stepY)
                {
                    for (int x = 0; x < width; x += stepX)
                    {
                        int off = (y * width + x) * 4;
                        float r = rgba32[off] / 255f;
                        float g = rgba32[off + 1] / 255f;
                        float b = rgba32[off + 2] / 255f;
                        RgbToHsv(r, g, b, out float h, out float s, out float v);
                        if (v < 0.16f || v > 0.96f || s < 0.18f) continue;

                        float comfort = 1f - Math.Abs(v - 0.62f) * 0.9f;
                        float w = (s * s + 0.15f) * Math.Max(0.15f, comfort);
                        int bucket = ((int)(h * hueBuckets)) % hueBuckets;
                        if (bucket < 0) bucket += hueBuckets;
                        weights[bucket] += w;
                        sumR[bucket] += r * w;
                        sumG[bucket] += g * w;
                        sumB[bucket] += b * w;
                        totalWeight += w;
                    }
                }
            }

            if (totalWeight <= 0.05f)
            {
                SeededFallbackPalette(seedKey, out primary, out secondary, out accent);
                return;
            }

            int bestA = 0;
            for (int i = 1; i < hueBuckets; i++)
                if (weights[i] > weights[bestA]) bestA = i;

            int bestB = -1;
            float bestBScore = -1f;
            for (int i = 0; i < hueBuckets; i++)
            {
                int dist = Math.Min(Math.Abs(i - bestA), hueBuckets - Math.Abs(i - bestA));
                if (dist < 2 || weights[i] <= 0.01f) continue;
                float score = weights[i] * (0.7f + 0.15f * dist);
                if (score > bestBScore)
                {
                    bestBScore = score;
                    bestB = i;
                }
            }

            primary = LiftColorForStage(sumR[bestA] / weights[bestA], sumG[bestA] / weights[bestA], sumB[bestA] / weights[bestA], 0.68f, 0.88f);
            RgbToHsv(primary.R, primary.G, primary.B, out float hA, out float sA, out _);

            if (bestB >= 0)
            {
                secondary = LiftColorForStage(sumR[bestB] / weights[bestB], sumG[bestB] / weights[bestB], sumB[bestB] / weights[bestB], 0.64f, 0.86f);
            }
            else
            {
                secondary = HsvToRgb((hA + 0.14f) % 1f, Math.Clamp(sA * 0.92f + 0.08f, 0.45f, 0.90f), 0.84f);
            }

            accent = HsvToRgb((hA + 0.52f) % 1f, Math.Clamp(sA * 0.85f + 0.15f, 0.55f, 0.92f), 0.96f);
        }

        static StageRgb LiftColorForStage(float r, float g, float b, float minSat, float targetVal)
        {
            RgbToHsv(r, g, b, out float h, out float s, out float v);
            s = Math.Clamp(Math.Max(s, minSat), 0.42f, 0.92f);
            v = Math.Clamp(v * 0.45f + targetVal * 0.55f, 0.58f, 0.95f);
            return HsvToRgb(h, s, v);
        }

        static void SeededFallbackPalette(string seedKey, out StageRgb primary, out StageRgb secondary, out StageRgb accent)
        {
            uint hash = 2166136261u;
            if (!string.IsNullOrEmpty(seedKey))
            {
                for (int i = 0; i < seedKey.Length; i++)
                {
                    hash ^= seedKey[i];
                    hash *= 16777619u;
                }
            }
            float baseHue = (hash % 360u) / 360f;
            primary = HsvToRgb(baseHue, 0.72f, 0.90f);
            secondary = HsvToRgb((baseHue + 0.16f) % 1f, 0.68f, 0.84f);
            accent = HsvToRgb((baseHue + 0.54f) % 1f, 0.65f, 0.96f);
        }

        static void RgbToHsv(float r, float g, float b, out float h, out float s, out float v)
        {
            float max = Math.Max(r, Math.Max(g, b));
            float min = Math.Min(r, Math.Min(g, b));
            v = max;
            float d = max - min;
            s = max <= 1e-5f ? 0f : d / max;
            if (d <= 1e-5f) { h = 0f; return; }
            if (max == r) h = (g - b) / d + (g < b ? 6f : 0f);
            else if (max == g) h = (b - r) / d + 2f;
            else h = (r - g) / d + 4f;
            h /= 6f;
        }

        static StageRgb HsvToRgb(float h, float s, float v)
        {
            h = (h % 1f + 1f) % 1f;
            float c = v * s;
            float x = c * (1f - Math.Abs((h * 6f) % 2f - 1f));
            float m = v - c;
            float r, g, b;
            int sector = (int)(h * 6f) % 6;
            switch (sector)
            {
                case 0: r = c; g = x; b = 0; break;
                case 1: r = x; g = c; b = 0; break;
                case 2: r = 0; g = c; b = x; break;
                case 3: r = 0; g = x; b = c; break;
                case 4: r = x; g = 0; b = c; break;
                default: r = c; g = 0; b = x; break;
            }
            return new StageRgb(r + m, g + m, b + m);
        }
    }
}
