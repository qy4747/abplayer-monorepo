using System;
using Xunit;
using ABPlayer;

namespace PlaybackRules.Tests
{
    public class SurroundAudioRulesTests
    {
        static SpeakerDirection DirFromYawDeg(double yawDeg)
        {
            double rad = yawDeg * Math.PI / 180.0;
            return new SpeakerDirection((float)Math.Sin(rad), 0f, (float)Math.Cos(rad));
        }

        static float Length(SpeakerDirection d)
        {
            return (float)Math.Sqrt(d.X * d.X + d.Y * d.Y + d.Z * d.Z);
        }

        [Fact]
        public void ClassifyLayout_AcceptsMonoStereo51And71_RejectsOthers()
        {
            Assert.Equal(SurroundLayout.Mono, SurroundAudioRules.ClassifyLayout(1));
            Assert.Equal(SurroundLayout.Stereo, SurroundAudioRules.ClassifyLayout(2));
            Assert.Equal(SurroundLayout.Surround51, SurroundAudioRules.ClassifyLayout(6));
            Assert.Equal(SurroundLayout.Surround71, SurroundAudioRules.ClassifyLayout(8));

            Assert.True(SurroundAudioRules.IsSupportedSpatialChannelCount(1));
            Assert.True(SurroundAudioRules.IsSupportedSpatialChannelCount(2));
            Assert.True(SurroundAudioRules.IsSupportedSpatialChannelCount(6));
            Assert.True(SurroundAudioRules.IsSupportedSpatialChannelCount(8));
            Assert.True(SurroundAudioRules.IsSurroundChannelCount(6));
            Assert.True(SurroundAudioRules.IsSurroundChannelCount(8));
            Assert.False(SurroundAudioRules.IsSurroundChannelCount(2));

            foreach (int ch in new[] { -1, 0, 3, 4, 5, 7, 9, 12 })
            {
                Assert.Equal(SurroundLayout.Unsupported, SurroundAudioRules.ClassifyLayout(ch));
                Assert.False(SurroundAudioRules.IsSupportedSpatialChannelCount(ch));
            }
        }

        [Fact]
        public void BuildSurroundDirections_51_FrontStageMatchesItu775Angles()
        {
            var c = DirFromYawDeg(0);
            var l = DirFromYawDeg(-30);
            var r = DirFromYawDeg(30);
            var dirs = SurroundAudioRules.BuildSurroundDirections(c, l, r, SurroundLayout.Surround51);

            Assert.Equal(5, dirs.Length);
            foreach (var d in dirs) Assert.InRange(Math.Abs(Length(d) - 1f), 0f, 1e-4f);

            // FC=0, FL=-30, FR=+30, BL=-110, BR=+110
            Assert.Equal(0f, dirs[0].X, 4);
            Assert.Equal(1f, dirs[0].Z, 4);
            Assert.Equal(-0.5f, dirs[1].X, 4);
            Assert.Equal(0.5f, dirs[2].X, 4);
            Assert.Equal(-SurroundAudioRules.Sin51Surround, dirs[3].X, 4);
            Assert.Equal(SurroundAudioRules.Cos51Surround, dirs[3].Z, 4);
            Assert.Equal(SurroundAudioRules.Sin51Surround, dirs[4].X, 4);
            Assert.Equal(SurroundAudioRules.Cos51Surround, dirs[4].Z, 4);
        }

        [Fact]
        public void BuildSurroundDirections_71_HeadYaw90Right_RotatesSideRightToFrontNose()
        {
            // Head turns 90 deg right -> screen centre is now at -90 deg (left ear),
            // screen left at -120 deg, screen right at -60 deg.
            var c = DirFromYawDeg(-90);
            var l = DirFromYawDeg(-120);
            var r = DirFromYawDeg(-60);
            var dirs = SurroundAudioRules.BuildSurroundDirections(c, l, r, SurroundLayout.Surround71);

            Assert.Equal(7, dirs.Length);
            foreach (var d in dirs) Assert.InRange(Math.Abs(Length(d) - 1f), 0f, 1e-4f);

            // FC is on the left ear (-1, 0, 0).
            Assert.InRange(Math.Abs(dirs[0].X - (-1f)), 0f, 1e-4f);
            Assert.InRange(Math.Abs(dirs[0].Z), 0f, 1e-4f);

            // 7.1 Side Right (index 6, room +90 deg) rotates straight in front of nose (0, 0, +1).
            Assert.InRange(Math.Abs(dirs[6].X), 0f, 1e-4f);
            Assert.InRange(Math.Abs(dirs[6].Z - 1f), 0f, 1e-4f);

            // 7.1 Side Left (index 5, room -90 deg) rotates straight behind head (0, 0, -1).
            Assert.InRange(Math.Abs(dirs[5].X), 0f, 1e-4f);
            Assert.InRange(Math.Abs(dirs[5].Z - (-1f)), 0f, 1e-4f);

            // 7.1 Back Right (index 4, room +135 deg) rotates to +45 deg front-right (+0.707, 0, +0.707).
            Assert.InRange(Math.Abs(dirs[4].X - SurroundAudioRules.InvSqrt2), 0f, 1e-4f);
            Assert.InRange(Math.Abs(dirs[4].Z - SurroundAudioRules.InvSqrt2), 0f, 1e-4f);

            // 7.1 Back Left (index 3, room -135 deg) rotates to +135 deg rear-right (+0.707, 0, -0.707).
            Assert.InRange(Math.Abs(dirs[3].X - SurroundAudioRules.InvSqrt2), 0f, 1e-4f);
            Assert.InRange(Math.Abs(dirs[3].Z - (-SurroundAudioRules.InvSqrt2)), 0f, 1e-4f);
        }

        [Fact]
        public void BuildSurroundDirections_HeadYaw180_TurnsBackSpeakersToFront()
        {
            var c = DirFromYawDeg(180);
            var l = DirFromYawDeg(150);
            var r = DirFromYawDeg(-150);
            var dirs = SurroundAudioRules.BuildSurroundDirections(c, l, r, SurroundLayout.Surround71);

            // Facing back wall: BL (-135 deg in room) is now front-right (+45 deg); BR (+135 deg) is front-left (-45 deg).
            Assert.InRange(Math.Abs(dirs[3].X - SurroundAudioRules.InvSqrt2), 0f, 1e-4f);
            Assert.InRange(Math.Abs(dirs[3].Z - SurroundAudioRules.InvSqrt2), 0f, 1e-4f);
            Assert.InRange(Math.Abs(dirs[4].X - (-SurroundAudioRules.InvSqrt2)), 0f, 1e-4f);
            Assert.InRange(Math.Abs(dirs[4].Z - SurroundAudioRules.InvSqrt2), 0f, 1e-4f);
        }

        [Fact]
        public void BuildSurroundDirections_DegenerateCollinearScreenEdges_StaysUnitAndFinite()
        {
            var same = new SpeakerDirection(0f, 0f, 1f);
            var dirs = SurroundAudioRules.BuildSurroundDirections(same, same, same, SurroundLayout.Surround71);

            Assert.Equal(7, dirs.Length);
            foreach (var d in dirs)
            {
                Assert.False(float.IsNaN(d.X) || float.IsNaN(d.Y) || float.IsNaN(d.Z));
                Assert.InRange(Math.Abs(Length(d) - 1f), 0f, 1e-4f);
            }
            Assert.Equal(-1f, dirs[5].X, 4);
            Assert.Equal(1f, dirs[6].X, 4);
        }

        [Fact]
        public void DryDownmix_AndBinauralPowerParity_PreventChannelSwapAndModeLoudnessJump()
        {
            // Verify channel isolation for 5.1 (FL, FR, FC, LFE, BL, BR).
            float[] ch51 = new float[6];
            ch51[SurroundAudioRules.ChFrontLeft] = 1f;
            SurroundAudioRules.ComputeDryDownmix(ch51, 6, out float l, out float r);
            Assert.Equal(1f, l, 5);
            Assert.Equal(0f, r, 5);

            Array.Clear(ch51, 0, ch51.Length);
            ch51[SurroundAudioRules.ChFrontRight] = 1f;
            SurroundAudioRules.ComputeDryDownmix(ch51, 6, out l, out r);
            Assert.Equal(0f, l, 5);
            Assert.Equal(1f, r, 5);

            Array.Clear(ch51, 0, ch51.Length);
            ch51[SurroundAudioRules.ChFrontCenter] = 1f;
            SurroundAudioRules.ComputeDryDownmix(ch51, 6, out l, out r);
            Assert.Equal(SurroundAudioRules.InvSqrt2, l, 5);
            Assert.Equal(SurroundAudioRules.InvSqrt2, r, 5);

            Array.Clear(ch51, 0, ch51.Length);
            ch51[SurroundAudioRules.ChLfe] = 1f;
            SurroundAudioRules.ComputeDryDownmix(ch51, 6, out l, out r);
            Assert.Equal(SurroundAudioRules.LfeGain, l, 5);
            Assert.Equal(SurroundAudioRules.LfeGain, r, 5);

            Array.Clear(ch51, 0, ch51.Length);
            ch51[SurroundAudioRules.ChBackLeft] = 1f;
            SurroundAudioRules.ComputeDryDownmix(ch51, 6, out l, out r);
            Assert.Equal(SurroundAudioRules.InvSqrt2, l, 5);
            Assert.Equal(0f, r, 5);

            // Verify 7.1 Side Right routes exclusively to right channel in dry downmix.
            float[] ch71 = new float[8];
            ch71[SurroundAudioRules.ChSideRight] = 1f;
            SurroundAudioRules.ComputeDryDownmix(ch71, 8, out l, out r);
            Assert.Equal(0f, l, 5);
            Assert.Equal(SurroundAudioRules.InvSqrt2, r, 5);

            // Verify exact 0 dB low-frequency uncorrelated power parity between dry and binaural mixes.
            Assert.Equal(
                SurroundAudioRules.ComputeUncorrelatedDryPowerPerEar(SurroundLayout.Surround51),
                SurroundAudioRules.ComputeUncorrelatedBinauralLowFreqPowerPerEar(SurroundLayout.Surround51),
                5);
            Assert.Equal(
                SurroundAudioRules.ComputeUncorrelatedDryPowerPerEar(SurroundLayout.Surround71),
                SurroundAudioRules.ComputeUncorrelatedBinauralLowFreqPowerPerEar(SurroundLayout.Surround71),
                5);
        }

        [Fact]
        public void ResolveAudioDecodeRoute_PrefersHardwareMediaCodec_FallsBackToFfmpegForSurroundCodecs()
        {
            string[] ffmpegSurroundMimes =
            {
                "audio/vnd.dts", "audio/vnd.dts.hd",
                "audio/ac3", "audio/eac3", "audio/eac3-joc",
                "audio/true-hd", "audio/flac", "audio/alac"
            };

            foreach (string mime in ffmpegSurroundMimes)
            {
                Assert.True(SurroundAudioRules.IsFfmpegAudioExtensionMime(mime), mime);

                // Hardware/platform MediaCodec takes priority whenever supported.
                Assert.Equal(
                    AudioDecodeRoute.HardwareOrPlatformMediaCodec,
                    SurroundAudioRules.ResolveAudioDecodeRoute(mime, mediaCodecSupported: true, ffmpegLibraryAvailable: true));

                // When MediaCodec lacks support, FFmpeg catches it seamlessly.
                Assert.Equal(
                    AudioDecodeRoute.FfmpegSoftwareFallback,
                    SurroundAudioRules.ResolveAudioDecodeRoute(mime, mediaCodecSupported: false, ffmpegLibraryAvailable: true));

                // When neither hardware nor FFmpeg is available, report Unsupported.
                Assert.Equal(
                    AudioDecodeRoute.Unsupported,
                    SurroundAudioRules.ResolveAudioDecodeRoute(mime, mediaCodecSupported: false, ffmpegLibraryAvailable: false));
            }

            // Video MIME types and codecs not compiled into libffmpegJNI.so (AMR/Vorbis/Opus) must not route to FFmpeg.
            Assert.False(SurroundAudioRules.IsFfmpegAudioExtensionMime("video/hevc"));
            Assert.False(SurroundAudioRules.IsFfmpegAudioExtensionMime("audio/3gpp"));
            Assert.False(SurroundAudioRules.IsFfmpegAudioExtensionMime("audio/amr-wb"));
            Assert.False(SurroundAudioRules.IsFfmpegAudioExtensionMime("audio/vorbis"));
            Assert.False(SurroundAudioRules.IsFfmpegAudioExtensionMime("audio/opus"));
            Assert.Equal(
                AudioDecodeRoute.HardwareOrPlatformMediaCodec,
                SurroundAudioRules.ResolveAudioDecodeRoute("audio/opus", mediaCodecSupported: true, ffmpegLibraryAvailable: true));
            Assert.Equal(
                AudioDecodeRoute.Unsupported,
                SurroundAudioRules.ResolveAudioDecodeRoute("video/hevc", mediaCodecSupported: false, ffmpegLibraryAvailable: true));
        }

        [Fact]
        public void WoodworthAndHeadShadow_SymmetricAndMonotonicAcrossLateralAngles()
        {
            double itd0 = SurroundAudioRules.ComputeWoodworthItdSeconds(0f);
            double itd30 = SurroundAudioRules.ComputeWoodworthItdSeconds(0.5f);
            double itd90 = SurroundAudioRules.ComputeWoodworthItdSeconds(1f);
            double itdNeg90 = SurroundAudioRules.ComputeWoodworthItdSeconds(-1f);

            Assert.Equal(0.0, itd0, 6);
            Assert.True(itd30 > 0 && itd90 > itd30);
            Assert.Equal(-itd90, itdNeg90, 6);

            // Front incidence (pi/2) is normalized to unity brightness.
            Assert.Equal(1.0, SurroundAudioRules.ComputeHeadShadowAlpha(0.5 * Math.PI), 5);
            Assert.True(SurroundAudioRules.ComputeHeadShadowAlpha(0.2 * Math.PI) > 1.0);
            Assert.True(SurroundAudioRules.ComputeHeadShadowAlpha(0.8 * Math.PI) < 0.6);
        }
    }
}
