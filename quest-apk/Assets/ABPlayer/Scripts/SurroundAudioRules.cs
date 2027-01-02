using System;

namespace ABPlayer
{
    /// <summary>
    /// Supported discrete channel layouts processed by SpatialAudioProcessor / SpatialDsp.
    /// </summary>
    public enum SurroundLayout
    {
        Unsupported = 0,
        Mono = 1,
        Stereo = 2,
        Surround51 = 6,
        Surround71 = 8
    }

    /// <summary>
    /// Audio decoding path resolution under Media3 EXTENSION_RENDERER_MODE_ON (hardware/platform
    /// MediaCodec preferred, FFmpeg audio extension used seamlessly when unsupported).
    /// </summary>
    public enum AudioDecodeRoute
    {
        Unsupported = 0,
        HardwareOrPlatformMediaCodec = 1,
        FfmpegSoftwareFallback = 2
    }

    public readonly struct SpeakerDirection
    {
        public readonly float X;
        public readonly float Y;
        public readonly float Z;

        public SpeakerDirection(float x, float y, float z)
        {
            X = x;
            Y = y;
            Z = z;
        }
    }

    /// <summary>
    /// Pure, Unity-free (.NET Standard 2.1 / C# 9.0) rules mirroring SpatialDsp.java's 5.1/7.1
    /// canonical channel order, head-tracked virtual speaker geometry, ITU downmix parity,
    /// spherical-head binaural cues, and Media3 FFmpeg software audio fallback routing.
    /// </summary>
    public static class SurroundAudioRules
    {
        // Canonical Android AudioFormat / Media3 / FFmpeg WAVEFORMATEXTENSIBLE channel order:
        //   5.1 (6ch): FL, FR, FC, LFE, BL(Ls), BR(Rs)
        //   7.1 (8ch): FL, FR, FC, LFE, BL(Lb), BR(Rb), SL(Ls), SR(Rs)
        public const int ChFrontLeft = 0;
        public const int ChFrontRight = 1;
        public const int ChFrontCenter = 2;
        public const int ChLfe = 3;
        public const int ChBackLeft = 4;
        public const int ChBackRight = 5;
        public const int ChSideLeft = 6;
        public const int ChSideRight = 7;

        public const float InvSqrt2 = 0.70710678f;
        public const float LfeGain = 0.5f;
        public const float SurroundBinauralGain = 0.5f;
        public const float LimiterCeiling = 0.98f;

        // ITU-R BS.775-3 5.1 surround (±110 deg) and Dolby / ITU-R BS.2051 7.1 back (±135 deg); 7.1 sides at ±90 deg.
        public const float Sin51Surround = 0.93969262f;
        public const float Cos51Surround = -0.34202014f;
        public const float Sin71Back = 0.70710678f;
        public const float Cos71Back = -0.70710678f;

        const double HeadRadiusMeters = 0.0875;
        const double SoundSpeedMetersPerSec = 343.0;
        static readonly double ShadowFront = 1.05 + 0.95 * Math.Cos(0.6 * Math.PI);
        const double ShadowMax = 2.25;

        public static SurroundLayout ClassifyLayout(int channelCount)
        {
            switch (channelCount)
            {
                case 1: return SurroundLayout.Mono;
                case 2: return SurroundLayout.Stereo;
                case 6: return SurroundLayout.Surround51;
                case 8: return SurroundLayout.Surround71;
                default: return SurroundLayout.Unsupported;
            }
        }

        public static bool IsSupportedSpatialChannelCount(int channelCount)
        {
            return ClassifyLayout(channelCount) != SurroundLayout.Unsupported;
        }

        public static bool IsSurroundChannelCount(int channelCount)
        {
            return channelCount == 6 || channelCount == 8;
        }

        public static int DirectionalSpeakerCount(SurroundLayout layout)
        {
            switch (layout)
            {
                case SurroundLayout.Mono:
                case SurroundLayout.Stereo:
                    return 3;
                case SurroundLayout.Surround51:
                    return 5;
                case SurroundLayout.Surround71:
                    return 7;
                default:
                    return 0;
            }
        }

        /// <summary>
        /// Mirrors SpatialDsp.buildSurroundDirections: constructs head-frame unit directions for
        /// 5.1 [FC, FL, FR, BL, BR] or 7.1 [FC, FL, FR, BL, BR, SL, SR] from screen (C, L, R).
        /// </summary>
        public static SpeakerDirection[] BuildSurroundDirections(
            SpeakerDirection centre,
            SpeakerDirection left,
            SpeakerDirection right,
            SurroundLayout layout)
        {
            if (layout != SurroundLayout.Surround51 && layout != SurroundLayout.Surround71)
                throw new ArgumentOutOfRangeException(nameof(layout), "Expected Surround51 or Surround71.");

            Normalize(centre.X, centre.Y, centre.Z, 0f, 0f, 1f, out float fx, out float fy, out float fz);

            float rx = right.X - left.X;
            float ry = right.Y - left.Y;
            float rz = right.Z - left.Z;
            float dot = rx * fx + ry * fy + rz * fz;
            rx -= dot * fx;
            ry -= dot * fy;
            rz -= dot * fz;
            float rLen = (float)Math.Sqrt(rx * rx + ry * ry + rz * rz);
            bool validSpread = IsFinite(rLen) && rLen > 1e-4f;
            if (validSpread)
            {
                rx /= rLen;
                ry /= rLen;
                rz /= rLen;
            }
            else
            {
                float hLen = (float)Math.Sqrt(fz * fz + fx * fx);
                if (IsFinite(hLen) && hLen > 1e-4f)
                {
                    rx = fz / hLen;
                    ry = 0f;
                    rz = -fx / hLen;
                }
                else
                {
                    rx = 1f;
                    ry = 0f;
                    rz = 0f;
                }
            }

            float defLx = -0.5f * rx + 0.8660254f * fx;
            float defLy = -0.5f * ry + 0.8660254f * fy;
            float defLz = -0.5f * rz + 0.8660254f * fz;
            float defRx = 0.5f * rx + 0.8660254f * fx;
            float defRy = 0.5f * ry + 0.8660254f * fy;
            float defRz = 0.5f * rz + 0.8660254f * fz;

            float lx, ly, lz, rrx, rry, rrz;
            if (validSpread)
            {
                Normalize(left.X, left.Y, left.Z, defLx, defLy, defLz, out lx, out ly, out lz);
                Normalize(right.X, right.Y, right.Z, defRx, defRy, defRz, out rrx, out rry, out rrz);
            }
            else
            {
                lx = defLx; ly = defLy; lz = defLz;
                rrx = defRx; rry = defRy; rrz = defRz;
            }

            if (layout == SurroundLayout.Surround51)
            {
                return new[]
                {
                    new SpeakerDirection(fx, fy, fz),
                    new SpeakerDirection(lx, ly, lz),
                    new SpeakerDirection(rrx, rry, rrz),
                    new SpeakerDirection(
                        -Sin51Surround * rx + Cos51Surround * fx,
                        -Sin51Surround * ry + Cos51Surround * fy,
                        -Sin51Surround * rz + Cos51Surround * fz),
                    new SpeakerDirection(
                        Sin51Surround * rx + Cos51Surround * fx,
                        Sin51Surround * ry + Cos51Surround * fy,
                        Sin51Surround * rz + Cos51Surround * fz)
                };
            }

            return new[]
            {
                new SpeakerDirection(fx, fy, fz),
                new SpeakerDirection(lx, ly, lz),
                new SpeakerDirection(rrx, rry, rrz),
                new SpeakerDirection(
                    -Sin71Back * rx + Cos71Back * fx,
                    -Sin71Back * ry + Cos71Back * fy,
                    -Sin71Back * rz + Cos71Back * fz),
                new SpeakerDirection(
                    Sin71Back * rx + Cos71Back * fx,
                    Sin71Back * ry + Cos71Back * fy,
                    Sin71Back * rz + Cos71Back * fz),
                new SpeakerDirection(-rx, -ry, -rz),
                new SpeakerDirection(rx, ry, rz)
            };
        }

        /// <summary>
        /// Standard ITU-R BS.775-3 / ATSC stereo dry downmix mirroring SpatialDsp.renderSurround.
        /// </summary>
        public static void ComputeDryDownmix(float[] frame, int channels, out float left, out float right)
        {
            if (frame == null) throw new ArgumentNullException(nameof(frame));
            if ((channels != 6 && channels != 8) || frame.Length < channels)
                throw new ArgumentException("Expected 6ch (5.1) or 8ch (7.1) frame.", nameof(channels));

            float common = InvSqrt2 * frame[ChFrontCenter] + LfeGain * frame[ChLfe];
            float sl = channels == 8 ? frame[ChSideLeft] : 0f;
            float sr = channels == 8 ? frame[ChSideRight] : 0f;
            left = frame[ChFrontLeft] + common + InvSqrt2 * (frame[ChBackLeft] + sl);
            right = frame[ChFrontRight] + common + InvSqrt2 * (frame[ChBackRight] + sr);
        }

        /// <summary>
        /// Computes uncorrelated per-ear low-frequency power sum for dry ITU downmix vs binaural
        /// speaker weights (matching SpatialDsp.java) to enforce 0 dB loudness parity across modes.
        /// </summary>
        public static float ComputeUncorrelatedDryPowerPerEar(SurroundLayout layout)
        {
            if (layout == SurroundLayout.Surround51)
                return 1f + InvSqrt2 * InvSqrt2 + InvSqrt2 * InvSqrt2 + LfeGain * LfeGain;
            if (layout == SurroundLayout.Surround71)
                return 1f + InvSqrt2 * InvSqrt2 + InvSqrt2 * InvSqrt2 + InvSqrt2 * InvSqrt2 + LfeGain * LfeGain;
            return 1f;
        }

        public static float ComputeUncorrelatedBinauralLowFreqPowerPerEar(SurroundLayout layout)
        {
            if (layout == SurroundLayout.Surround51)
                return 3f * (InvSqrt2 * InvSqrt2) + 2f * (SurroundBinauralGain * SurroundBinauralGain) + LfeGain * LfeGain;
            if (layout == SurroundLayout.Surround71)
                return 3f * (InvSqrt2 * InvSqrt2) + 4f * (SurroundBinauralGain * SurroundBinauralGain) + LfeGain * LfeGain;
            return 1f;
        }

        public static double ComputeWoodworthItdSeconds(float dirX)
        {
            double side = Math.Max(-1.0, Math.Min(1.0, dirX));
            double lateral = Math.Asin(side);
            return (HeadRadiusMeters / SoundSpeedMetersPerSec) * (lateral + side);
        }

        public static double ComputeHeadShadowAlpha(double incidenceRadians)
        {
            return Math.Min(ShadowMax, (1.05 + 0.95 * Math.Cos(1.2 * incidenceRadians)) / ShadowFront);
        }

        /// <summary>
        /// Audio MIME types backed by decoders registered in org.jellyfin.media3:media3-ffmpeg-decoder:1.8.0+1
        /// (libffmpegJNI.so arm64-v8a: aac, ac3, alac, dca, eac3, flac, mlp, mp3, truehd, pcm_alaw, pcm_mulaw).
        /// Vorbis and Opus are handled natively by Android MediaCodec rather than bundled in libffmpegJNI.so.
        /// Pure C# reference rules mirroring Java runtime decoder routing.
        /// </summary>
        public static bool IsFfmpegAudioExtensionMime(string mime)
        {
            if (string.IsNullOrWhiteSpace(mime)) return false;
            switch (mime.Trim().ToLowerInvariant())
            {
                case "audio/vnd.dts":
                case "audio/vnd.dts.hd":
                case "audio/ac3":
                case "audio/eac3":
                case "audio/eac3-joc":
                case "audio/true-hd":
                case "audio/flac":
                case "audio/alac":
                case "audio/mp4a-latm":
                case "audio/mpeg":
                case "audio/mpeg-l1":
                case "audio/mpeg-l2":
                case "audio/g711-mlaw":
                case "audio/g711-alaw":
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Hardware/platform MediaCodec is always preferred; FFmpeg audio extension seamlessly
        /// decodes unsupported formats under EXTENSION_RENDERER_MODE_ON.
        /// </summary>
        public static AudioDecodeRoute ResolveAudioDecodeRoute(
            string mime,
            bool mediaCodecSupported,
            bool ffmpegLibraryAvailable)
        {
            if (string.IsNullOrWhiteSpace(mime) || !mime.Trim().StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
                return AudioDecodeRoute.Unsupported;
            if (mediaCodecSupported)
                return AudioDecodeRoute.HardwareOrPlatformMediaCodec;
            if (ffmpegLibraryAvailable && IsFfmpegAudioExtensionMime(mime))
                return AudioDecodeRoute.FfmpegSoftwareFallback;
            return AudioDecodeRoute.Unsupported;
        }

        static void Normalize(float x, float y, float z, float fbX, float fbY, float fbZ,
            out float ox, out float oy, out float oz)
        {
            float len = (float)Math.Sqrt(x * x + y * y + z * z);
            if (IsFinite(len) && len > 1e-6f)
            {
                ox = x / len;
                oy = y / len;
                oz = z / len;
            }
            else
            {
                ox = fbX;
                oy = fbY;
                oz = fbZ;
            }
        }

        static bool IsFinite(float v)
        {
            return !float.IsNaN(v) && !float.IsInfinity(v);
        }
    }
}
