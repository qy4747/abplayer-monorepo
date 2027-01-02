using System;
using Xunit;

namespace ABPlayer.Tests
{
    public sealed class HdrColorRulesTests
    {
        static HdrHardwareCaps FullSpaceProCaps(bool withOpenXr16f = true, bool withEgl16f = true)
        {
            int oxr = HdrColorRules.OpenXrCapProbed | HdrColorRules.OpenXrCapRgb10A2 | HdrColorRules.OpenXrCapRec2020;
            if (withOpenXr16f) oxr |= HdrColorRules.OpenXrCapRgba16F;

            int egl = HdrColorRules.EglCapProbed
                | HdrColorRules.EglCapNoConfigContext
                | HdrColorRules.EglCapRgb10A2
                | HdrColorRules.EglCapBt2020Pq
                | HdrColorRules.EglCapBt2020Hlg
                | HdrColorRules.EglCapAhbRgb10A2;
            if (withEgl16f) egl |= HdrColorRules.EglCapRgba16F | HdrColorRules.EglCapAhbRgba16F;

            return HdrHardwareCaps.FromBitmasks(true, oxr, egl, rgb10a2Rejected: false, rgba16fRejected: false);
        }

        [Fact]
        public void Bt2100LmsMatrices_AreExactInverses()
        {
            var samples = new (double r, double g, double b)[]
            {
                (0.0, 0.0, 0.0),
                (1.0, 1.0, 1.0),
                (0.203, 0.203, 0.203),
                (1.0, 0.0, 0.0),
                (0.0, 1.0, 0.0),
                (0.0, 0.0, 1.0),
                (0.85, 0.52, 0.34),
                (0.04, 0.65, 0.92)
            };

            foreach (var (r, g, b) in samples)
            {
                HdrColorRules.LinearBt2020ToLms(r, g, b, out double l, out double m, out double s);
                HdrColorRules.LmsToLinearBt2020(l, m, s, out double rr, out double rg, out double rb);
                Assert.InRange(Math.Abs(rr - r), 0.0, 1e-6);
                Assert.InRange(Math.Abs(rg - g), 0.0, 1e-6);
                Assert.InRange(Math.Abs(rb - b), 0.0, 1e-6);
            }
        }

        [Fact]
        public void Bt2100IctcpMatrices_AreExactInverses()
        {
            var samples = new (double lp, double mp, double sp)[]
            {
                (0.0, 0.0, 0.0),
                (0.5, 0.5, 0.5),
                (1.0, 1.0, 1.0),
                (0.72, 0.48, 0.31),
                (0.25, 0.62, 0.88),
                (0.82, 0.79, 0.40)
            };

            foreach (var (lp, mp, sp) in samples)
            {
                HdrColorRules.LmsPqToIctcp(lp, mp, sp, out double i, out double ct, out double cp);
                HdrColorRules.IctcpToLmsPq(i, ct, cp, out double rlp, out double rmp, out double rsp);
                Assert.InRange(Math.Abs(rlp - lp), 0.0, 1e-6);
                Assert.InRange(Math.Abs(rmp - mp), 0.0, 1e-6);
                Assert.InRange(Math.Abs(rsp - sp), 0.0, 1e-6);
            }
        }

        [Fact]
        public void PqTransfer_RoundTripsAndMatchesReferenceNits()
        {
            Assert.Equal(0.0, HdrColorRules.PqEotf(0.0), 8);
            Assert.Equal(1.0, HdrColorRules.PqEotf(1.0), 6);
            Assert.Equal(0.0, HdrColorRules.PqOetf(0.0), 8);
            Assert.Equal(1.0, HdrColorRules.PqOetf(1.0), 6);

            // ST 2084 reference points: 100 nits (0.01), 203 nits (0.0203), 1000 nits (0.1), 4000 nits (0.4)
            Assert.InRange(HdrColorRules.PqOetf(0.01), 0.5075, 0.5086);
            Assert.InRange(HdrColorRules.PqOetf(0.0203), 0.5800, 0.5813);
            Assert.InRange(HdrColorRules.PqOetf(0.1), 0.7513, 0.7524);
            Assert.InRange(HdrColorRules.PqOetf(0.4), 0.9020, 0.9032);

            for (int step = 0; step <= 20; step++)
            {
                double v = step / 20.0;
                double lin = HdrColorRules.PqEotf(v);
                double back = HdrColorRules.PqOetf(lin);
                Assert.InRange(Math.Abs(back - v), 0.0, 1e-6);
            }
        }

        [Fact]
        public void HlgTransfer_IsContinuousMonotonicAndNeutral()
        {
            Assert.Equal(0.0, HdrColorRules.HlgInverseOetf(0.0), 8);
            Assert.InRange(Math.Abs(HdrColorRules.HlgInverseOetf(0.5) - (1.0 / 12.0)), 0.0, 1e-6);
            Assert.InRange(Math.Abs(HdrColorRules.HlgInverseOetf(0.500001) - (1.0 / 12.0)), 0.0, 1e-4);
            Assert.InRange(Math.Abs(HdrColorRules.HlgInverseOetf(1.0) - 1.0), 0.0, 1e-5);

            double prev = -1.0;
            for (int step = 0; step <= 40; step++)
            {
                double cur = HdrColorRules.HlgInverseOetf(step / 40.0);
                Assert.True(cur >= prev);
                prev = cur;
            }

            HdrColorRules.HlgToDisplayLinear2020(0.5, 0.5, 0.5, out double lr, out double lg, out double lb);
            Assert.InRange(Math.Abs(lr - lg), 0.0, 1e-9);
            Assert.InRange(Math.Abs(lg - lb), 0.0, 1e-9);
            Assert.True(lr > 0.1 && lr < 1.0);

            HdrColorRules.LinearBt2020ToSdrSrgb(lr, lg, lb, out double sr, out double sg, out double sb);
            Assert.InRange(Math.Abs(sr - sg), 0.0, 1e-5);
            Assert.InRange(Math.Abs(sg - sb), 0.0, 1e-5);
            Assert.InRange(sr, 0.0, 1.0);
        }

        [Theory]
        [InlineData(Dv5InputMode.DirectIctcp)]
        [InlineData(Dv5InputMode.UndoBt2020YCbCr)]
        [InlineData(Dv5InputMode.UndoBt709YCbCr)]
        public void Dv5IctcpToBt2020Pq_RoundTripsAcrossAllInputModes(Dv5InputMode mode)
        {
            var bt2020LinearSamples = new (double r, double g, double b)[]
            {
                (0.01, 0.01, 0.01),   // 100-nit neutral gray
                (0.0203, 0.0203, 0.0203), // 203-nit SDR reference white
                (0.10, 0.10, 0.10),   // 1000-nit HDR peak neutral
                (0.06, 0.02, 0.01),   // warm skin / sunset
                (0.01, 0.05, 0.03),   // foliage green
                (0.01, 0.02, 0.07)    // sky blue
            };

            foreach (var (r, g, b) in bt2020LinearSamples)
            {
                HdrColorRules.LinearBt2020ToLms(r, g, b, out double l, out double m, out double s);
                HdrColorRules.LmsPqToIctcp(
                    HdrColorRules.PqOetf(l),
                    HdrColorRules.PqOetf(m),
                    HdrColorRules.PqOetf(s),
                    out double i, out double ct, out double cp);

                // Simulate what samplerExternalOES hands to the fragment shader
                double sampleR, sampleG, sampleB;
                if (mode == Dv5InputMode.DirectIctcp)
                {
                    sampleR = i;
                    sampleG = ct + 0.5;
                    sampleB = cp + 0.5;
                }
                else if (mode == Dv5InputMode.UndoBt709YCbCr)
                {
                    sampleR = i + 1.5748 * cp;
                    sampleB = i + 1.8556 * ct;
                    sampleG = (i - 0.2126 * sampleR - 0.0722 * sampleB) / 0.7152;
                }
                else
                {
                    sampleR = i + 1.4746 * cp;
                    sampleB = i + 1.8814 * ct;
                    sampleG = (i - 0.2627 * sampleR - 0.0593 * sampleB) / 0.6780;
                }

                HdrColorRules.Dv5SampleToBt2020Pq(sampleR, sampleG, sampleB, mode, out double pr, out double pg, out double pb);
                Assert.InRange(Math.Abs(pr - HdrColorRules.PqOetf(r)), 0.0, 1e-5);
                Assert.InRange(Math.Abs(pg - HdrColorRules.PqOetf(g)), 0.0, 1e-5);
                Assert.InRange(Math.Abs(pb - HdrColorRules.PqOetf(b)), 0.0, 1e-5);

                // Also verify SDR tone-mapped dual target stays bounded & matches LinearBt2020ToSdrSrgb
                HdrColorRules.Dv5SampleToSdrSrgb(sampleR, sampleG, sampleB, mode, out double sr, out double sg, out double sb);
                double scale = 10000.0 / 203.0;
                HdrColorRules.LinearBt2020ToSdrSrgb(r * scale, g * scale, b * scale, out double er, out double eg, out double eb);
                Assert.InRange(Math.Abs(sr - er), 0.0, 1e-5);
                Assert.InRange(Math.Abs(sg - eg), 0.0, 1e-5);
                Assert.InRange(Math.Abs(sb - eb), 0.0, 1e-5);
            }
        }

        [Fact]
        public void Dv5Detection_IdentifiesProfile5AndRejectsProfile8AndPlainHdr10()
        {
            Assert.True(HdrColorRules.DetectDolbyVisionProfile5(
                "video/dolby-vision", "dvhe.05.06", -1, HdrColorRules.DataSpaceBt2020Pq, -1, -1,
                "c2.qti.hevc.decoder", out Dv5InputMode mode5));
            Assert.Equal(Dv5InputMode.UndoBt2020YCbCr, mode5);

            Assert.True(HdrColorRules.DetectDolbyVisionProfile5(
                "video/dolby-vision", "dvh1.05.07", HdrColorRules.MediaFormatColorStandardBt709,
                HdrColorRules.DataSpaceStandardBt709 | HdrColorRules.DataSpaceTransferSt2084, -1, -1,
                "c2.qti.hevc.decoder", out Dv5InputMode mode709));
            Assert.Equal(Dv5InputMode.UndoBt709YCbCr, mode709);

            // Unknown/pending decoder identity must NEVER activate static DV5 restore
            Assert.False(HdrColorRules.DetectDolbyVisionProfile5(
                "video/dolby-vision", "dvhe.05.06", -1, HdrColorRules.DataSpaceBt2020Pq, -1, -1,
                "pending", out _));
            Assert.False(HdrColorRules.DetectDolbyVisionProfile5(
                "video/dolby-vision", "dvhe.05.06", -1, HdrColorRules.DataSpaceBt2020Pq, -1, -1,
                "", out _));

            // Generic video/dolby-vision with empty codecs (could be Profile 7/8.1) must NOT guess DV5
            Assert.False(HdrColorRules.DetectDolbyVisionProfile5(
                "video/dolby-vision", "", -1, HdrColorRules.DataSpaceBt2020Pq, -1, -1,
                "c2.qti.hevc.decoder", out _));
            // Media3 colorSpace=14 or BT.2020 Constant Luminance are NOT valid ICtCp proof without explicit P5 codec
            Assert.False(HdrColorRules.DetectDolbyVisionProfile5(
                "video/dolby-vision", "", HdrColorRules.IsoMatrixCoefficientsIctcp, 0, -1, -1,
                "c2.qti.hevc.decoder", out _));
            Assert.False(HdrColorRules.DetectDolbyVisionProfile5(
                "video/dolby-vision", "", -1,
                HdrColorRules.DataSpaceStandardBt2020ConstantLuminance | HdrColorRules.DataSpaceTransferSt2084, -1, -1,
                "c2.qti.hevc.decoder", out _));

            // Unknown output color standard (both DataSpace standard & codecColorStandard unknown) must NOT guess BT.2020
            Assert.False(HdrColorRules.DetectDolbyVisionProfile5(
                "video/dolby-vision", "dvhe.05.06", -1, 0, -1, -1,
                "c2.qti.hevc.decoder", out _));

            // Actual HLG, Linear, or BT.601 buffer DataSpace must NOT be overwritten as PQ BT.709/BT.2020 ICtCp
            Assert.False(HdrColorRules.DetectDolbyVisionProfile5(
                "video/dolby-vision", "dvhe.05.06", -1, HdrColorRules.DataSpaceBt2020Hlg, -1, -1,
                "c2.qti.hevc.decoder", out _));
            Assert.False(HdrColorRules.DetectDolbyVisionProfile5(
                "video/dolby-vision", "dvhe.05.06", -1,
                HdrColorRules.DataSpaceStandardBt2020 | HdrColorRules.DataSpaceTransferLinear, -1, -1,
                "c2.qti.hevc.decoder", out _));
            Assert.False(HdrColorRules.DetectDolbyVisionProfile5(
                "video/dolby-vision", "dvhe.05.06", -1,
                HdrColorRules.DataSpaceStandardBt601_625 | HdrColorRules.DataSpaceTransferSt2084, -1, -1,
                "c2.qti.hevc.decoder", out _));

            // DV Profile 8.1 and Profile 7 have HDR10 BT.2020 YCbCr base layer -> must NOT trigger ICtCp DV5!
            Assert.False(HdrColorRules.DetectDolbyVisionProfile5(
                "video/dolby-vision", "dvhe.08.06", HdrColorRules.MediaFormatColorStandardBt2020,
                HdrColorRules.DataSpaceBt2020Pq, -1, -1, "c2.qti.hevc.decoder", out _));
            Assert.False(HdrColorRules.DetectDolbyVisionProfile5(
                "video/dolby-vision", "dvhe.07.06", HdrColorRules.MediaFormatColorStandardBt2020,
                HdrColorRules.DataSpaceBt2020Pq, -1, -1, "c2.qti.hevc.decoder", out _));

            // Plain HEVC HDR10 must classify as Pq, never Dv5
            var kind = HdrColorRules.ClassifySourceTransfer(
                "video/hevc", "hvc1.2.4.L153.B0",
                HdrColorRules.MediaFormatColorTransferSt2084, -1,
                HdrColorRules.MediaFormatColorStandardBt2020, HdrColorRules.DataSpaceBt2020Pq, -1, out _, "c2.qti.hevc.decoder");
            Assert.Equal(HdrTransferKind.Pq, kind);

            // Vendor hardware DV decoders already apply RPU reshaping & color mapping -> must NOT double-convert!
            Assert.False(HdrColorRules.DetectDolbyVisionProfile5(
                "video/dolby-vision", "dvhe.05.06", -1, HdrColorRules.DataSpaceBt2020Pq, -1, -1,
                "c2.qti.dv.decoder", out _));
            Assert.False(HdrColorRules.DetectDolbyVisionProfile5(
                "video/dolby-vision", "dvhe.05.06", -1, HdrColorRules.DataSpaceBt2020Pq, -1, -1,
                "OMX.dolby.vision.decoder", out _));
            // Standard HEVC decoder on raw P5 bitstream still activates guarded DV5 restoration
            Assert.True(HdrColorRules.DetectDolbyVisionProfile5(
                "video/dolby-vision", "dvhe.05.06", -1, HdrColorRules.DataSpaceBt2020Pq, -1, -1,
                "c2.qti.hevc.decoder", out Dv5InputMode hevcMode));
            Assert.Equal(Dv5InputMode.UndoBt2020YCbCr, hevcMode);

            // Either buffer DataSpace SDR OR codec transfer SDR proves decoder already mapped to SDR (never double-convert)
            Assert.False(HdrColorRules.DetectDolbyVisionProfile5(
                "video/dolby-vision", "dvhe.05.06", -1,
                HdrColorRules.DataSpaceStandardBt709 | HdrColorRules.DataSpaceTransferSrgb, -1, -1,
                "c2.qti.hevc.decoder", out _));
            Assert.False(HdrColorRules.DetectDolbyVisionProfile5(
                "video/dolby-vision", "dvhe.05.06", -1, 0, -1,
                HdrColorRules.MediaFormatColorTransferSdrVideo, "c2.qti.hevc.decoder", out _));

            // Latched buffer DataSpace standard (BT.709) must win over container BT.2020 metadata
            Assert.True(HdrColorRules.DetectDolbyVisionProfile5(
                "video/dolby-vision", "dvhe.05.06",
                HdrColorRules.MediaFormatColorStandardBt2020,
                HdrColorRules.DataSpaceStandardBt709 | HdrColorRules.DataSpaceTransferSt2084,
                HdrColorRules.MediaFormatColorStandardBt2020, -1, "c2.qti.hevc.decoder", out Dv5InputMode latched709));
            Assert.Equal(Dv5InputMode.UndoBt709YCbCr, latched709);

            // Round 4 regression guards:
            // 1) Strict .05 profile boundary (reject dvhe.050.06, accept dvhe.05)
            Assert.True(HdrColorRules.IsDolbyVisionProfile5Codec("dvhe.05"));
            Assert.False(HdrColorRules.IsDolbyVisionProfile5Codec("dvhe.050.06"));
            Assert.False(HdrColorRules.DetectDolbyVisionProfile5(
                "video/dolby-vision", "dvhe.050.06", -1, HdrColorRules.DataSpaceBt2020Pq, -1, -1,
                "c2.qti.hevc.decoder", out _));
            // 2) Explicit unsupported DataSpace standard (BT.2020 Constant Luminance) MUST NOT fall through to codecColorStandard
            Assert.False(HdrColorRules.DetectDolbyVisionProfile5(
                "video/dolby-vision", "dvhe.05.06", -1,
                HdrColorRules.DataSpaceStandardBt2020ConstantLuminance | HdrColorRules.DataSpaceTransferSt2084,
                HdrColorRules.MediaFormatColorStandardBt2020, -1, "c2.qti.hevc.decoder", out _));
            // 3) Source HLG with DataSpace carrying only BT.2020 standard (no transfer bit) must preserve HLG, never overwrite as DV5/PQ
            var hlgKind = HdrColorRules.ClassifySourceTransfer(
                "video/dolby-vision", "dvhe.05.06",
                HdrColorRules.MediaFormatColorTransferHlg, -1,
                -1, HdrColorRules.DataSpaceRangeFull | HdrColorRules.DataSpaceStandardBt2020,
                HdrColorRules.MediaFormatColorStandardBt2020, out _, "c2.qti.hevc.decoder");
            Assert.Equal(HdrTransferKind.Hlg, hlgKind);
            // 4) Unconfirmed transfer (source=-1, codec=-1, DataSpace transfer=0) must NOT guess PQ DV5
            Assert.False(HdrColorRules.DetectDolbyVisionProfile5(
                "video/dolby-vision", "dvhe.05.06", -1,
                HdrColorRules.DataSpaceRangeFull | HdrColorRules.DataSpaceStandardBt2020,
                HdrColorRules.MediaFormatColorStandardBt2020, -1, "c2.qti.hevc.decoder", out _));
        }

        [Theory]
        [InlineData(HdrTransferKind.Pq, HdrSceneSurfaceKind.OpaqueTheaterScreen, HdrOutputTransfer.Pq, HdrColorRules.PxrSubmitFlagHdrPq, HdrColorRules.DataSpaceBt2020Pq)]
        [InlineData(HdrTransferKind.Hlg, HdrSceneSurfaceKind.OpaqueTheaterScreen, HdrOutputTransfer.Hlg, HdrColorRules.PxrSubmitFlagHdrHlg, HdrColorRules.DataSpaceBt2020Hlg)]
        [InlineData(HdrTransferKind.Dv5, HdrSceneSurfaceKind.OpaqueTheaterScreen, HdrOutputTransfer.Pq, HdrColorRules.PxrSubmitFlagHdrPq, HdrColorRules.DataSpaceBt2020Pq)]
        [InlineData(HdrTransferKind.Pq, HdrSceneSurfaceKind.PanoramaDome, HdrOutputTransfer.Pq, HdrColorRules.PxrSubmitFlagHdrPq, HdrColorRules.DataSpaceBt2020Pq)]
        [InlineData(HdrTransferKind.Hlg, HdrSceneSurfaceKind.PanoramaDome, HdrOutputTransfer.Hlg, HdrColorRules.PxrSubmitFlagHdrHlg, HdrColorRules.DataSpaceBt2020Hlg)]
        [InlineData(HdrTransferKind.Dv5, HdrSceneSurfaceKind.PanoramaDome, HdrOutputTransfer.Pq, HdrColorRules.PxrSubmitFlagHdrPq, HdrColorRules.DataSpaceBt2020Pq)]
        public void TheaterAndDome_SelectRgb10A2DirectHdrOnSpacePro(
            HdrTransferKind source,
            HdrSceneSurfaceKind surface,
            HdrOutputTransfer expectedOut,
            uint expectedPxrFlag,
            int expectedDataSpace)
        {
            var caps = FullSpaceProCaps(withOpenXr16f: false, withEgl16f: false);
            var dec = HdrColorRules.DecideRoute(new HdrRouteRequest
            {
                SourceTransfer = source,
                SurfaceKind = surface,
                RequiresAlphaFeathering = false,
                LinearColorSpace = true,
                Preference = HdrOutputPreference.Auto,
                AllowRgba16fFeather = true,
                AllowDv5StaticRestore = true,
                Caps = caps
            });

            Assert.Equal(HdrRouteKind.DirectHdr10Rgb10A2, dec.Route);
            Assert.Equal(HdrSurfaceFormat.Rgb10A2, dec.SurfaceFormat);
            Assert.Equal(expectedOut, dec.OutputTransfer);
            Assert.Equal(HdrColorRules.VkFormatA2B10G10R10UnormPack32, dec.VulkanSwapchainFormat);
            Assert.Equal(expectedPxrFlag, dec.PxrSubmitHdrFlags);
            Assert.Equal(expectedDataSpace, dec.AndroidDataSpace);
            Assert.True(dec.OutputIsHdr);
            Assert.Equal(source == HdrTransferKind.Dv5, dec.UseDv5ShaderVariant);
            Assert.False(dec.AllowDecoderSdrToneMap);
        }

        [Fact]
        public void FreeScreenFeather_UsesRgba16fWhenSupported_AndFallsBackTo8BitWithoutAffectingTheaterOrDome()
        {
            // Case 1: Device supports RGBA16F & user toggle ON -> free screen uses RGBA16F HDR
            var with16f = FullSpaceProCaps(withOpenXr16f: true, withEgl16f: true);
            var free16f = HdrColorRules.DecideRoute(new HdrRouteRequest
            {
                SourceTransfer = HdrTransferKind.Pq,
                SurfaceKind = HdrSceneSurfaceKind.FeatheredFreeScreen,
                RequiresAlphaFeathering = true,
                LinearColorSpace = true,
                Preference = HdrOutputPreference.Auto,
                AllowRgba16fFeather = true,
                Caps = with16f
            });
            Assert.Equal(HdrRouteKind.DirectHdrRgba16F, free16f.Route);
            Assert.Equal(HdrSurfaceFormat.Rgba16F, free16f.SurfaceFormat);
            Assert.Equal(HdrColorRules.VkFormatR16G16B16A16Sfloat, free16f.VulkanSwapchainFormat);
            Assert.True(free16f.OutputIsHdr);

            // Case 2: Device does NOT support RGBA16F -> free screen MUST stay on 8-bit feathered SDR (never RGB10_A2!)
            var without16f = FullSpaceProCaps(withOpenXr16f: false, withEgl16f: false);
            var freeFallback = HdrColorRules.DecideRoute(new HdrRouteRequest
            {
                SourceTransfer = HdrTransferKind.Pq,
                SurfaceKind = HdrSceneSurfaceKind.FeatheredFreeScreen,
                RequiresAlphaFeathering = true,
                LinearColorSpace = true,
                Preference = HdrOutputPreference.Auto,
                AllowRgba16fFeather = true,
                Caps = without16f
            });
            Assert.Equal(HdrRouteKind.Sdr8Bit, freeFallback.Route);
            Assert.Equal(HdrSurfaceFormat.Rgba8, freeFallback.SurfaceFormat);
            Assert.False(freeFallback.OutputIsHdr);
            Assert.Equal("free_screen_feather_8bit_fallback", freeFallback.Reason);

            // On the exact same device without RGBA16F, theater screen & dome still get 10-bit RGB10_A2 HDR!
            var theater = HdrColorRules.DecideRoute(new HdrRouteRequest
            {
                SourceTransfer = HdrTransferKind.Pq,
                SurfaceKind = HdrSceneSurfaceKind.OpaqueTheaterScreen,
                RequiresAlphaFeathering = false,
                LinearColorSpace = true,
                Preference = HdrOutputPreference.Auto,
                AllowRgba16fFeather = true,
                Caps = without16f
            });
            Assert.Equal(HdrRouteKind.DirectHdr10Rgb10A2, theater.Route);
            Assert.True(theater.OutputIsHdr);

            // Case 3: Toggle OFF even when RGBA16F hardware exists -> safe fallback to 8-bit feather
            var freeDisabled = HdrColorRules.DecideRoute(new HdrRouteRequest
            {
                SourceTransfer = HdrTransferKind.Dv5,
                SurfaceKind = HdrSceneSurfaceKind.FeatheredFreeScreen,
                RequiresAlphaFeathering = true,
                LinearColorSpace = true,
                Preference = HdrOutputPreference.Auto,
                AllowRgba16fFeather = false,
                AllowDv5StaticRestore = true,
                Caps = with16f
            });
            Assert.Equal(HdrRouteKind.Sdr8Bit, freeDisabled.Route);
            Assert.True(freeDisabled.UseDv5ShaderVariant);
            Assert.False(freeDisabled.OutputIsHdr);
            Assert.Equal("free_screen_rgba16f_disabled", freeDisabled.Reason);
        }

        [Fact]
        public void FallbackDecisions_RespectRejectionLatches_ForceSdr_ChromaKey_AndMissingNoConfigContext()
        {
            // VkFormat=64 rejected -> retry UNORM (37, never SRGB 43) with EGL RGB10_A2 + Pxr PQ flag
            var vk64Rejected = FullSpaceProCaps(withOpenXr16f: false, withEgl16f: false);
            vk64Rejected.Rgb10A2VkFormatRejected = true;
            var retryUnorm = HdrColorRules.DecideRoute(new HdrRouteRequest
            {
                SourceTransfer = HdrTransferKind.Pq,
                SurfaceKind = HdrSceneSurfaceKind.OpaqueTheaterScreen,
                LinearColorSpace = true,
                Preference = HdrOutputPreference.Auto,
                Caps = vk64Rejected
            });
            Assert.Equal(HdrRouteKind.DirectHdr10Rgb10A2, retryUnorm.Route);
            Assert.Equal(HdrColorRules.VkFormatR8G8B8A8Unorm, retryUnorm.VulkanSwapchainFormat);
            Assert.Equal(HdrColorRules.PxrSubmitFlagHdrPq, retryUnorm.PxrSubmitHdrFlags);

            // Full RGB10_A2 runtime rejection without RGBA16F -> 8-bit SDR
            var fullRejected = vk64Rejected;
            fullRejected.Rgb10A2RuntimeRejected = true;
            var sdrAfterReject = HdrColorRules.DecideRoute(new HdrRouteRequest
            {
                SourceTransfer = HdrTransferKind.Pq,
                SurfaceKind = HdrSceneSurfaceKind.OpaqueTheaterScreen,
                LinearColorSpace = true,
                Preference = HdrOutputPreference.Auto,
                Caps = fullRejected
            });
            Assert.Equal(HdrRouteKind.Sdr8Bit, sdrAfterReject.Route);
            Assert.Equal(HdrColorRules.VkFormatR8G8B8A8Srgb, sdrAfterReject.VulkanSwapchainFormat);

            // Missing EGL_KHR_no_config_context must refuse 10-bit/16F EGL safely
            var noNoConfig = FullSpaceProCaps(withOpenXr16f: true, withEgl16f: true);
            noNoConfig.EglNoConfigContext = false;
            var safe8 = HdrColorRules.DecideRoute(new HdrRouteRequest
            {
                SourceTransfer = HdrTransferKind.Pq,
                SurfaceKind = HdrSceneSurfaceKind.OpaqueTheaterScreen,
                LinearColorSpace = true,
                Preference = HdrOutputPreference.Auto,
                AllowRgba16fFeather = true,
                Caps = noNoConfig
            });
            Assert.Equal(HdrRouteKind.Sdr8Bit, safe8.Route);

            // ForceSdr on DV5 keeps DV5 shader active ONLY when AllowDv5StaticRestore opt-in is enabled
            var dv5Sdr = HdrColorRules.DecideRoute(new HdrRouteRequest
            {
                SourceTransfer = HdrTransferKind.Dv5,
                SurfaceKind = HdrSceneSurfaceKind.OpaqueTheaterScreen,
                LinearColorSpace = true,
                Preference = HdrOutputPreference.ForceSdr,
                AllowDv5StaticRestore = true,
                Caps = FullSpaceProCaps()
            });
            Assert.Equal(HdrRouteKind.Sdr8Bit, dv5Sdr.Route);
            Assert.True(dv5Sdr.UseDv5ShaderVariant);
            Assert.False(dv5Sdr.OutputIsHdr);
            Assert.False(dv5Sdr.AllowDecoderSdrToneMap);
            Assert.Equal("DV5 · SDR 还原", HdrColorRules.FormatStatusBadge(dv5Sdr, HdrTransferKind.Dv5));

            // Default AllowDv5StaticRestore=false keeps UseDv5ShaderVariant=false even for DV5 source
            var dv5DefaultOff = HdrColorRules.DecideRoute(new HdrRouteRequest
            {
                SourceTransfer = HdrTransferKind.Dv5,
                SurfaceKind = HdrSceneSurfaceKind.OpaqueTheaterScreen,
                LinearColorSpace = true,
                Preference = HdrOutputPreference.Auto,
                AllowDv5StaticRestore = false,
                Caps = FullSpaceProCaps()
            });
            Assert.False(dv5DefaultOff.UseDv5ShaderVariant);

            // ChromaKey & ZipDepth & Anime4K route to 8-bit SDR to preserve existing pipelines
            var chroma = HdrColorRules.DecideRoute(new HdrRouteRequest
            {
                SourceTransfer = HdrTransferKind.Pq,
                SurfaceKind = HdrSceneSurfaceKind.OpaqueTheaterScreen,
                ChromaKeyActive = true,
                Preference = HdrOutputPreference.Auto,
                Caps = FullSpaceProCaps()
            });
            Assert.Equal(HdrRouteKind.Sdr8Bit, chroma.Route);
            Assert.Equal("chroma_key_8bit", chroma.Reason);

            var zipDepth = HdrColorRules.DecideRoute(new HdrRouteRequest
            {
                SourceTransfer = HdrTransferKind.Pq,
                SurfaceKind = HdrSceneSurfaceKind.OpaqueTheaterScreen,
                ZipDepthActive = true,
                Preference = HdrOutputPreference.Auto,
                Caps = FullSpaceProCaps()
            });
            Assert.Equal(HdrRouteKind.Sdr8Bit, zipDepth.Route);
            Assert.Equal("zip_depth_8bit", zipDepth.Reason);

            var anime4k = HdrColorRules.DecideRoute(new HdrRouteRequest
            {
                SourceTransfer = HdrTransferKind.Pq,
                SurfaceKind = HdrSceneSurfaceKind.OpaqueTheaterScreen,
                Anime4KActive = true,
                Preference = HdrOutputPreference.Auto,
                Caps = FullSpaceProCaps()
            });
            Assert.Equal(HdrRouteKind.Sdr8Bit, anime4k.Route);
            Assert.Equal("anime4k_sdr_8bit", anime4k.Reason);

            // Non-PICO Space Pro (e.g. Quest or emulator) never enables PICO 10-bit route
            var nonSpacePro = FullSpaceProCaps();
            nonSpacePro.IsPicoSpacePro = false;
            var quest = HdrColorRules.DecideRoute(new HdrRouteRequest
            {
                SourceTransfer = HdrTransferKind.Pq,
                SurfaceKind = HdrSceneSurfaceKind.OpaqueTheaterScreen,
                Preference = HdrOutputPreference.Auto,
                Caps = nonSpacePro
            });
            Assert.Equal(HdrRouteKind.Sdr8Bit, quest.Route);
            Assert.Equal("non_pico_space_pro", quest.Reason);
        }

        [Fact]
        public void ScopedRejectionLatches_IsolateSurfaceAndTransfer_AndKeepDecoderNativeOnForceSdr()
        {
            // Rejecting HLG on panorama must NOT poison PQ on theater or PQ on panorama
            var caps = FullSpaceProCaps(withOpenXr16f: false, withEgl16f: false);
            caps.Rgb10A2PanoRejectedTransfers = HdrColorRules.TransferBitHlg;

            var panoHlg = HdrColorRules.DecideRoute(new HdrRouteRequest
            {
                SourceTransfer = HdrTransferKind.Hlg,
                SurfaceKind = HdrSceneSurfaceKind.PanoramaDome,
                Preference = HdrOutputPreference.Auto,
                Caps = caps
            });
            Assert.Equal(HdrRouteKind.Sdr8Bit, panoHlg.Route);
            Assert.Equal("rgb10a2_rejected_8bit", panoHlg.Reason);

            var panoPq = HdrColorRules.DecideRoute(new HdrRouteRequest
            {
                SourceTransfer = HdrTransferKind.Pq,
                SurfaceKind = HdrSceneSurfaceKind.PanoramaDome,
                Preference = HdrOutputPreference.Auto,
                Caps = caps
            });
            Assert.Equal(HdrRouteKind.DirectHdr10Rgb10A2, panoPq.Route);

            var theaterHlg = HdrColorRules.DecideRoute(new HdrRouteRequest
            {
                SourceTransfer = HdrTransferKind.Hlg,
                SurfaceKind = HdrSceneSurfaceKind.OpaqueTheaterScreen,
                Preference = HdrOutputPreference.Auto,
                Caps = caps
            });
            Assert.Equal(HdrRouteKind.DirectHdr10Rgb10A2, theaterHlg.Route);

            // Rejecting VK64 on flat PQ switches flat PQ to VK37 EGL negotiation while leaving flat HLG on VK64
            caps.Rgb10A2FlatVkFormatRejectedTransfers = HdrColorRules.TransferBitPq;
            var flatPq = HdrColorRules.DecideRoute(new HdrRouteRequest
            {
                SourceTransfer = HdrTransferKind.Pq,
                SurfaceKind = HdrSceneSurfaceKind.OpaqueTheaterScreen,
                Preference = HdrOutputPreference.Auto,
                Caps = caps
            });
            Assert.Equal(HdrRouteKind.DirectHdr10Rgb10A2, flatPq.Route);
            Assert.Equal(HdrColorRules.VkFormatR8G8B8A8Unorm, flatPq.VulkanSwapchainFormat);
            Assert.Equal("HDR10 · 10-bit (EGL)", HdrColorRules.FormatStatusBadge(flatPq, HdrTransferKind.Pq));

            var flatHlg = HdrColorRules.DecideRoute(new HdrRouteRequest
            {
                SourceTransfer = HdrTransferKind.Hlg,
                SurfaceKind = HdrSceneSurfaceKind.OpaqueTheaterScreen,
                Preference = HdrOutputPreference.Auto,
                Caps = caps
            });
            Assert.Equal(HdrColorRules.VkFormatA2B10G10R10UnormPack32, flatHlg.VulkanSwapchainFormat);
            Assert.Equal("HLG · 10-bit 直出", HdrColorRules.FormatStatusBadge(flatHlg, HdrTransferKind.Hlg));

            // ForceSdr on HDR-capable Space Pro keeps AllowDecoderSdrToneMap=false so toggling back to Auto works live
            var forceSdrPq = HdrColorRules.DecideRoute(new HdrRouteRequest
            {
                SourceTransfer = HdrTransferKind.Pq,
                SurfaceKind = HdrSceneSurfaceKind.OpaqueTheaterScreen,
                Preference = HdrOutputPreference.ForceSdr,
                Caps = caps
            });
            Assert.Equal(HdrRouteKind.Sdr8Bit, forceSdrPq.Route);
            Assert.False(forceSdrPq.AllowDecoderSdrToneMap);
        }

        [Fact]
        public void ConfirmedActiveDecision_NeverReportsHdrBeforeLayerBoundOrOnEyeBufferMesh()
        {
            var caps = FullSpaceProCaps(withOpenXr16f: true, withEgl16f: true);
            var desired = HdrColorRules.DecideRoute(new HdrRouteRequest
            {
                SourceTransfer = HdrTransferKind.Pq,
                SurfaceKind = HdrSceneSurfaceKind.OpaqueTheaterScreen,
                Preference = HdrOutputPreference.Auto,
                Caps = caps
            });
            Assert.True(desired.OutputIsHdr);

            // Unconfirmed pending layer must NOT report active HDR yet
            var pending = HdrColorRules.ResolveConfirmedActiveDecision(
                desired, hasLiveLayer: true, layerConfirmed: false,
                HdrSurfaceFormat.Rgb10A2, HdrOutputTransfer.Pq,
                HdrColorRules.VkFormatA2B10G10R10UnormPack32, isEyeBufferPath: false);
            Assert.False(pending.OutputIsHdr);
            Assert.Equal("hdr_layer_pending", pending.Reason);

            // Eye-buffer mesh (e.g. Vulkan panorama or ScenePanel) must report SDR 8-bit
            var eyeMesh = HdrColorRules.ResolveConfirmedActiveDecision(
                desired, hasLiveLayer: false, layerConfirmed: false,
                HdrSurfaceFormat.Rgba8, HdrOutputTransfer.Sdr,
                HdrColorRules.VkFormatR8G8B8A8Srgb, isEyeBufferPath: true);
            Assert.False(eyeMesh.OutputIsHdr);
            Assert.Equal("eye_buffer_8bit", eyeMesh.Reason);

            // Confirmed bound RGB10_A2 VK64 layer reports live 10-bit PQ direct output
            var confirmed = HdrColorRules.ResolveConfirmedActiveDecision(
                desired, hasLiveLayer: true, layerConfirmed: true,
                HdrSurfaceFormat.Rgb10A2, HdrOutputTransfer.Pq,
                HdrColorRules.VkFormatA2B10G10R10UnormPack32, isEyeBufferPath: false);
            Assert.True(confirmed.OutputIsHdr);
            Assert.Equal(HdrRouteKind.DirectHdr10Rgb10A2, confirmed.Route);
            Assert.Equal("HDR10 · 10-bit 直出", HdrColorRules.FormatStatusBadge(confirmed, HdrTransferKind.Pq));
        }

        [Fact]
        public void RvmMattingActive_ForcesSmooth8BitSdr_AndRestoresHdr10WhenDisabled()
        {
            var caps = FullSpaceProCaps(withOpenXr16f: true, withEgl16f: true);
            var withRvm = HdrColorRules.DecideRoute(new HdrRouteRequest
            {
                SourceTransfer = HdrTransferKind.Pq,
                SurfaceKind = HdrSceneSurfaceKind.OpaqueTheaterScreen,
                RvmMattingActive = true,
                Preference = HdrOutputPreference.Auto,
                Caps = caps
            });
            Assert.Equal(HdrRouteKind.Sdr8Bit, withRvm.Route);
            Assert.Equal(HdrSurfaceFormat.Rgba8, withRvm.SurfaceFormat);
            Assert.Equal("rvm_matting_8bit", withRvm.Reason);
            Assert.False(withRvm.AllowDecoderSdrToneMap);

            var withoutRvm = HdrColorRules.DecideRoute(new HdrRouteRequest
            {
                SourceTransfer = HdrTransferKind.Pq,
                SurfaceKind = HdrSceneSurfaceKind.OpaqueTheaterScreen,
                RvmMattingActive = false,
                Preference = HdrOutputPreference.Auto,
                Caps = caps
            });
            Assert.Equal(HdrRouteKind.DirectHdr10Rgb10A2, withoutRvm.Route);
            Assert.True(withoutRvm.OutputIsHdr);
        }

        [Fact]
        public void SpaceProDisplayP3_RoutesHdr10AndHlgToCalibrated10BitAnd16FP3_WithoutPxrPqFlags()
        {
            int oxrP3 = HdrColorRules.OpenXrCapProbed | HdrColorRules.OpenXrCapRgb10A2
                | HdrColorRules.OpenXrCapRgba16F | HdrColorRules.OpenXrCapRec2020 | HdrColorRules.OpenXrCapDisplayP3;
            int egl = HdrColorRules.EglCapProbed | HdrColorRules.EglCapNoConfigContext
                | HdrColorRules.EglCapRgb10A2 | HdrColorRules.EglCapRgba16F;
            var caps = HdrHardwareCaps.FromBitmasks(true, oxrP3, egl, false, false);
            Assert.True(caps.OpenXrDisplayP3ColorSpace);
            Assert.True(caps.SupportsAnyDirectHdrHardware());

            var hdr10Opaque = HdrColorRules.DecideRoute(new HdrRouteRequest
            {
                SourceTransfer = HdrTransferKind.Pq,
                SurfaceKind = HdrSceneSurfaceKind.OpaqueTheaterScreen,
                Preference = HdrOutputPreference.Auto,
                AllowRgba16fFeather = true,
                Caps = caps
            });
            Assert.Equal(HdrRouteKind.DirectHdr10Rgb10A2, hdr10Opaque.Route);
            Assert.Equal(HdrSurfaceFormat.Rgb10A2, hdr10Opaque.SurfaceFormat);
            Assert.Equal(HdrOutputTransfer.DisplayP3, hdr10Opaque.OutputTransfer);
            Assert.Equal(0u, hdr10Opaque.PxrSubmitHdrFlags);
            Assert.Equal(0, hdr10Opaque.AndroidDataSpace);
            Assert.True(hdr10Opaque.OutputIsHdr);
            Assert.Equal("HDR10 · 10-bit P3", HdrColorRules.FormatStatusBadge(hdr10Opaque, HdrTransferKind.Pq));

            var hlgFeather = HdrColorRules.DecideRoute(new HdrRouteRequest
            {
                SourceTransfer = HdrTransferKind.Hlg,
                SurfaceKind = HdrSceneSurfaceKind.FeatheredFreeScreen,
                RequiresAlphaFeathering = true,
                Preference = HdrOutputPreference.Auto,
                AllowRgba16fFeather = true,
                Caps = caps
            });
            Assert.Equal(HdrRouteKind.DirectHdrRgba16F, hlgFeather.Route);
            Assert.Equal(HdrSurfaceFormat.Rgba16F, hlgFeather.SurfaceFormat);
            Assert.Equal(HdrOutputTransfer.DisplayP3, hlgFeather.OutputTransfer);
            Assert.Equal(0u, hlgFeather.PxrSubmitHdrFlags);
            Assert.Equal("HLG · 16F P3 羽化", HdrColorRules.FormatStatusBadge(hlgFeather, HdrTransferKind.Hlg));
        }

        [Fact]
        public void B3110DisplayP3Math_PreservesNeutralAnchorsAndBt2390Curve()
        {
            Assert.Equal(0.0, HdrColorRules.Bt2390MapNitsToB3110(0.0), 6);
            // 0..57 nits stays 1:1 linear (pure OLED shadows)
            Assert.InRange(HdrColorRules.Bt2390MapNitsToB3110(40.0), 39.9, 40.1);
            // 203-nit diffuse white maps cleanly near ~130 nits (~235/255 sRGB)
            double w203 = HdrColorRules.LinearToSrgb(HdrColorRules.Bt2390MapNitsToB3110(203.0) / HdrColorRules.B3110PeakNits);
            Assert.InRange(w203, 0.90, 0.95);
            // 1000-nit peak rolls smoothly to 1.0
            double p1000 = HdrColorRules.Bt2390MapNitsToB3110(1000.0) / HdrColorRules.B3110PeakNits;
            Assert.InRange(p1000, 0.995, 1.005);

            // BT.709 -> Display P3 preserves white/black and pulls pure BT.709 red inside P3 gamut
            HdrColorRules.SrgbBt709ToDisplayP3Srgb(0, 0, 0, out double br, out double bg, out double bb);
            Assert.Equal(0.0, br, 6); Assert.Equal(0.0, bg, 6); Assert.Equal(0.0, bb, 6);
            HdrColorRules.SrgbBt709ToDisplayP3Srgb(1, 1, 1, out double wr, out double wg, out double wb);
            Assert.InRange(wr, 0.999, 1.0); Assert.InRange(wg, 0.999, 1.0); Assert.InRange(wb, 0.999, 1.0);
            HdrColorRules.SrgbBt709ToDisplayP3Srgb(1, 0, 0, out double rr, out double rg, out double rb);
            Assert.InRange(rr, 0.89, 0.94);
            Assert.InRange(rg, 0.18, 0.24);
            Assert.InRange(rb, 0.12, 0.16);
        }
    }
}
