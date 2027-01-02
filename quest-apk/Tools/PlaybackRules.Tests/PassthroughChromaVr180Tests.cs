using System;
using Xunit;
using ABPlayer;

namespace PlaybackRules.Tests
{
    public class PassthroughChromaVr180Tests
    {
        // ==================== ChromaKeyRules ====================

        [Fact]
        public void ChromaKey_ToggleMode_IsMutuallyExclusiveAndReSelectingTurnsOff()
        {
            ChromaKeyMode mode = ChromaKeyMode.Off;

            mode = ChromaKeyRules.ToggleMode(mode, ChromaKeyMode.GreenScreen);
            Assert.Equal(ChromaKeyMode.GreenScreen, mode);

            // Switching to BlueScreen replaces GreenScreen cleanly.
            mode = ChromaKeyRules.ToggleMode(mode, ChromaKeyMode.BlueScreen);
            Assert.Equal(ChromaKeyMode.BlueScreen, mode);

            // Switching to NativeAlpha replaces BlueScreen cleanly.
            mode = ChromaKeyRules.ToggleMode(mode, ChromaKeyMode.NativeAlpha);
            Assert.Equal(ChromaKeyMode.NativeAlpha, mode);

            // Re-selecting the active mode toggles back to Off.
            mode = ChromaKeyRules.ToggleMode(mode, ChromaKeyMode.NativeAlpha);
            Assert.Equal(ChromaKeyMode.Off, mode);

            // Invalid raw enum values sanitize to Off.
            Assert.Equal(ChromaKeyMode.Off, ChromaKeyRules.SanitizeMode(-1));
            Assert.Equal(ChromaKeyMode.Off, ChromaKeyRules.SanitizeMode(99));
        }

        [Fact]
        public void ChromaKey_ClampConfig_EnforcesValidRangesAndFiniteDefaults()
        {
            var low = new ChromaKeyConfig(ChromaKeyMode.GreenScreen, -1f, -0.5f, -2f);
            Assert.Equal(ChromaKeyRules.ToleranceMin, low.Tolerance, 5);
            Assert.Equal(ChromaKeyRules.SmoothnessMin, low.Smoothness, 5);
            Assert.Equal(ChromaKeyRules.SpillSuppressionMin, low.SpillSuppression, 5);

            var high = new ChromaKeyConfig(ChromaKeyMode.BlueScreen, 2.5f, 1.2f, 4.0f);
            Assert.Equal(ChromaKeyRules.ToleranceMax, high.Tolerance, 5);
            Assert.Equal(ChromaKeyRules.SmoothnessMax, high.Smoothness, 5);
            Assert.Equal(ChromaKeyRules.SpillSuppressionMax, high.SpillSuppression, 5);

            var bad = new ChromaKeyConfig((ChromaKeyMode)42, float.NaN, float.PositiveInfinity, float.NegativeInfinity);
            Assert.Equal(ChromaKeyMode.Off, bad.Mode);
            Assert.Equal(ChromaKeyRules.DefaultTolerance, bad.Tolerance, 5);
            Assert.Equal(ChromaKeyRules.DefaultSmoothness, bad.Smoothness, 5);
            Assert.Equal(ChromaKeyRules.DefaultSpillSuppression, bad.SpillSuppression, 5);
        }

        [Fact]
        public void ChromaKey_Bt709TargetChroma_MatchesExactPureGreenAndPureBlue()
        {
            ChromaKeyRules.RgbToBt709CbCr(0f, 1f, 0f, out float gCb, out float gCr);
            ChromaKeyRules.GetTargetCbCr(ChromaKeyMode.GreenScreen, out float tGCb, out float tGCr);
            Assert.InRange(Math.Abs(gCb - tGCb), 0f, 1e-4f);
            Assert.InRange(Math.Abs(gCr - tGCr), 0f, 1e-4f);

            ChromaKeyRules.RgbToBt709CbCr(0f, 0f, 1f, out float bCb, out float bCr);
            ChromaKeyRules.GetTargetCbCr(ChromaKeyMode.BlueScreen, out float tBCb, out float tBCr);
            Assert.InRange(Math.Abs(bCb - tBCb), 0f, 1e-4f);
            Assert.InRange(Math.Abs(bCr - tBCr), 0f, 1e-4f);
        }

        [Fact]
        public void ChromaKey_GreenScreen_KeysPureAndStudioGreen_PreservesSkinAndNeutralGray()
        {
            var cfg = new ChromaKeyConfig(
                ChromaKeyMode.GreenScreen,
                ChromaKeyRules.DefaultTolerance,
                ChromaKeyRules.DefaultSmoothness,
                ChromaKeyRules.DefaultSpillSuppression);

            var pureGreen = ChromaKeyRules.EvaluatePixel(0f, 1f, 0f, 1f, cfg);
            Assert.Equal(0f, pureGreen.Alpha, 5);
            Assert.InRange(pureGreen.ChromaDistance, 0f, 0.001f);

            var studioGreen = ChromaKeyRules.EvaluatePixel(0.06f, 0.74f, 0.12f, 1f, cfg);
            Assert.Equal(0f, studioGreen.Alpha, 5);

            // Human skin tone must stay 100% opaque with zero RGB shift.
            var skin = ChromaKeyRules.EvaluatePixel(0.85f, 0.65f, 0.52f, 1f, cfg);
            Assert.Equal(1f, skin.Alpha, 5);
            Assert.Equal(0.85f, skin.R, 5);
            Assert.Equal(0.65f, skin.G, 5);
            Assert.Equal(0.52f, skin.B, 5);

            // Neutral gray and pure white must stay 100% opaque with zero RGB shift.
            var gray = ChromaKeyRules.EvaluatePixel(0.50f, 0.50f, 0.50f, 1f, cfg);
            Assert.Equal(1f, gray.Alpha, 5);
            Assert.Equal(0.50f, gray.R, 5);
            Assert.Equal(0.50f, gray.G, 5);
            Assert.Equal(0.50f, gray.B, 5);

            var white = ChromaKeyRules.EvaluatePixel(1f, 1f, 1f, 1f, cfg);
            Assert.Equal(1f, white.Alpha, 5);
            Assert.Equal(1f, white.R, 5);
            Assert.Equal(1f, white.G, 5);
            Assert.Equal(1f, white.B, 5);
        }

        [Fact]
        public void ChromaKey_BlueScreen_KeysPureBlue_PreservesSkinAndNeutralGray()
        {
            var cfg = new ChromaKeyConfig(
                ChromaKeyMode.BlueScreen,
                ChromaKeyRules.DefaultTolerance,
                ChromaKeyRules.DefaultSmoothness,
                ChromaKeyRules.DefaultSpillSuppression);

            var pureBlue = ChromaKeyRules.EvaluatePixel(0f, 0f, 1f, 1f, cfg);
            Assert.Equal(0f, pureBlue.Alpha, 5);

            var skin = ChromaKeyRules.EvaluatePixel(0.85f, 0.65f, 0.52f, 1f, cfg);
            Assert.Equal(1f, skin.Alpha, 5);
            Assert.Equal(0.85f, skin.R, 5);
            Assert.Equal(0.65f, skin.G, 5);
            Assert.Equal(0.52f, skin.B, 5);

            var gray = ChromaKeyRules.EvaluatePixel(0.42f, 0.42f, 0.42f, 1f, cfg);
            Assert.Equal(1f, gray.Alpha, 5);
            Assert.Equal(0.42f, gray.R, 5);
            Assert.Equal(0.42f, gray.G, 5);
            Assert.Equal(0.42f, gray.B, 5);
        }

        [Fact]
        public void ChromaKey_ShadedBackingOnlyRelaxesForDominantKeyColor()
        {
            var cfg = ChromaKeyConfig.Defaults;
            cfg.Mode = ChromaKeyMode.BlueScreen;
            Assert.Equal(0f, ChromaKeyRules.EvaluatePixel(0.04f, 0.04f, 0.43f, 1f, cfg).Alpha);
            Assert.Equal(1f, ChromaKeyRules.EvaluatePixel(0.25f, 0.25f, 0.55f, 1f, cfg).Alpha);
            cfg.Mode = ChromaKeyMode.GreenScreen;
            Assert.Equal(0f, ChromaKeyRules.EvaluatePixel(0.05f, 0.53f, 0.05f, 1f, cfg).Alpha);
            Assert.Equal(1f, ChromaKeyRules.EvaluatePixel(0.09f, 0.13f, 0.09f, 1f, cfg).Alpha);
            cfg.Tolerance = 0.1f;
            Assert.Equal(1f, ChromaKeyRules.EvaluatePixel(0.05f, 0.53f, 0.05f, 1f, cfg).Alpha);
        }

        [Fact]
        public void ChromaKey_SpillSuppression_DespillsEdgeHalo_PreservesOpaqueForegroundGreenAndGray()
        {
            var noSpillGreen = new ChromaKeyConfig(ChromaKeyMode.GreenScreen, 0.26f, 0.08f, 0.0f);
            var fullSpillGreen = new ChromaKeyConfig(ChromaKeyMode.GreenScreen, 0.26f, 0.08f, 1.0f);

            // Transition-edge pixel (dist ~= 0.298 inside [tol, tol + sm + 0.06] = [0.26, 0.40]) gets strong green despill.
            var rawEdge = ChromaKeyRules.EvaluatePixel(0.22f, 0.72f, 0.22f, 1f, noSpillGreen);
            var despilledEdge = ChromaKeyRules.EvaluatePixel(0.22f, 0.72f, 0.22f, 1f, fullSpillGreen);

            Assert.Equal(rawEdge.Alpha, despilledEdge.Alpha, 5);
            Assert.InRange(rawEdge.Alpha, 0.20f, 0.80f);
            Assert.True(despilledEdge.G < rawEdge.G - 0.15f, $"Expected green edge despill, got {despilledEdge.G} vs {rawEdge.G}");
            Assert.True(despilledEdge.G >= 0.22f - 1e-4f, "Despill must never pull green below max(r, b)");
            Assert.Equal(rawEdge.R, despilledEdge.R, 5);
            Assert.Equal(rawEdge.B, despilledEdge.B, 5);

            // Opaque foreground green (0.35, 0.62, 0.30) (dist ~= 0.421 > 0.40) must remain completely untouched.
            var fgGreen = ChromaKeyRules.EvaluatePixel(0.35f, 0.62f, 0.30f, 1f, fullSpillGreen);
            Assert.Equal(1.0f, fgGreen.Alpha, 5);
            Assert.Equal(0.35f, fgGreen.R, 5);
            Assert.Equal(0.62f, fgGreen.G, 5);
            Assert.Equal(0.30f, fgGreen.B, 5);

            // Neutral gray must be completely unaffected even at SpillSuppression = 1.0.
            var gray = ChromaKeyRules.EvaluatePixel(0.6f, 0.6f, 0.6f, 1f, fullSpillGreen);
            Assert.Equal(0.6f, gray.G, 5);

            // Blue transition-edge pixel (dist ~= 0.298) gets strong blue despill.
            var noSpillBlue = new ChromaKeyConfig(ChromaKeyMode.BlueScreen, 0.26f, 0.08f, 0.0f);
            var fullSpillBlue = new ChromaKeyConfig(ChromaKeyMode.BlueScreen, 0.26f, 0.08f, 1.0f);
            var rawBlueEdge = ChromaKeyRules.EvaluatePixel(0.28f, 0.30f, 0.70f, 1f, noSpillBlue);
            var despilledBlueEdge = ChromaKeyRules.EvaluatePixel(0.28f, 0.30f, 0.70f, 1f, fullSpillBlue);
            Assert.True(despilledBlueEdge.B < rawBlueEdge.B - 0.15f);
            Assert.True(despilledBlueEdge.B >= 0.30f - 1e-4f);
        }

        [Fact]
        public void ChromaKey_PreSaturationKeying_StillKeysPureGreenUnderZeroSaturation()
        {
            var greenCfg = new ChromaKeyConfig(ChromaKeyMode.GreenScreen, 0.26f, 0.08f, 0.65f);
            var blueCfg = new ChromaKeyConfig(ChromaKeyMode.BlueScreen, 0.26f, 0.08f, 0.65f);

            // Saturation = 0.0 (grayscale display) must still key pure green/blue cleanly via pre-sat SDR chroma!
            var keyedGreen = ChromaKeyRules.EvaluatePixelWithSaturation(0f, 1f, 0f, 1f, saturation: 0f, greenCfg);
            Assert.Equal(0f, keyedGreen.Alpha, 5);

            var keyedBlue = ChromaKeyRules.EvaluatePixelWithSaturation(0f, 0f, 1f, 1f, saturation: 0f, blueCfg);
            Assert.Equal(0f, keyedBlue.Alpha, 5);

            // Skin tone under grayscale display stays 100% opaque (grayscale RGB, alpha == 1).
            var skinGray = ChromaKeyRules.EvaluatePixelWithSaturation(0.85f, 0.65f, 0.52f, 1f, saturation: 0f, greenCfg);
            Assert.Equal(1f, skinGray.Alpha, 5);
            Assert.Equal(skinGray.R, skinGray.G, 5);
            Assert.Equal(skinGray.G, skinGray.B, 5);
        }

        [Fact]
        public void ChromaKey_BidirectionalOnDevice3DMutualExclusion_AndWarmupAbortNeverPoisonsDepthFailed()
        {
            bool savedGlobal3DPref = true;
            bool depthFailed = false;
            bool depthPending = true;
            Assert.True(ChromaKeyRules.CanEnableOnDevice3D(ChromaKeyMode.Off));
            Assert.False(ChromaKeyRules.CanEnableOnDevice3D(ChromaKeyMode.GreenScreen));
            Assert.False(ChromaKeyRules.CanEnableOnDevice3D(ChromaKeyMode.BlueScreen));
            Assert.False(ChromaKeyRules.CanEnableOnDevice3D(ChromaKeyMode.NativeAlpha));

            // P2-A: On-device 3D is warming up (depthPending=true) when ChromaKey turns ON and aborts request (requested=false).
            // Production EvaluateOnDevice3DWarmup MUST return CancelledByChroma (NOT Failed), leaving depthFailed=false!
            ChromaKeyMode mode = ChromaKeyMode.GreenScreen;
            var warmupWhileChroma = ChromaKeyRules.EvaluateOnDevice3DWarmup(
                isWarmupPending: depthPending,
                isOnDevice3DActive: false,
                isOnDevice3DRequested: false,
                chromaMode: mode);
            Assert.Equal(OnDevice3DWarmupAction.CancelledByChroma, warmupWhileChroma);
            if (warmupWhileChroma == OnDevice3DWarmupAction.CancelledByChroma)
                depthPending = false;
            else if (warmupWhileChroma == OnDevice3DWarmupAction.Failed)
                depthFailed = true;

            Assert.False(depthPending);
            Assert.False(depthFailed);
            Assert.True(savedGlobal3DPref);

            // Real failure when ChromaKey is OFF still returns Failed as expected.
            var realFailure = ChromaKeyRules.EvaluateOnDevice3DWarmup(
                isWarmupPending: true,
                isOnDevice3DActive: false,
                isOnDevice3DRequested: false,
                chromaMode: ChromaKeyMode.Off);
            Assert.Equal(OnDevice3DWarmupAction.Failed, realFailure);

            // Turning ChromaKey back Off restores on-device 3D eligibility and PlaybackDecision auto-restores cleanly.
            mode = ChromaKeyRules.ToggleMode(mode, ChromaKeyMode.GreenScreen);
            Assert.Equal(ChromaKeyMode.Off, mode);
            Assert.True(ChromaKeyRules.CanEnableOnDevice3D(mode));
            var decision = PlaybackDecision.Decide(new PlaybackInput
            {
                Kind = MovieKind.Flat,
                Manual = ManualFormat.Auto,
                Current = DepthMode.Mono,
                DeviceAvailable = !depthFailed
            }, PlaybackEvent.Sync, () => savedGlobal3DPref);
            Assert.Equal(DepthMode.Device, decision.Mode);
        }

        [Fact]
        public void ChromaKey_NativeAlphaAndOffModes_PassThroughExpectedAlphaAndRgb()
        {
            var nativeCfg = new ChromaKeyConfig(ChromaKeyMode.NativeAlpha, 0.26f, 0.08f, 0.65f);
            var transparent = ChromaKeyRules.EvaluatePixel(0.2f, 0.8f, 0.4f, 0.0f, nativeCfg);
            var semi = ChromaKeyRules.EvaluatePixel(0.2f, 0.8f, 0.4f, 0.35f, nativeCfg);
            var opaque = ChromaKeyRules.EvaluatePixel(0.0f, 1.0f, 0.0f, 1.0f, nativeCfg);

            Assert.Equal(0.0f, transparent.Alpha, 5);
            Assert.Equal(0.35f, semi.Alpha, 5);
            Assert.Equal(1.0f, opaque.Alpha, 5);
            Assert.Equal(1.0f, opaque.G, 5); // NativeAlpha must NOT despill green pixels.

            var offCfg = ChromaKeyConfig.Defaults;
            var offRes = ChromaKeyRules.EvaluatePixel(0f, 1f, 0f, 0.2f, offCfg);
            Assert.Equal(1.0f, offRes.Alpha, 5);
            Assert.Equal(1.0f, offRes.G, 5);
        }

        // ==================== WindowPassthroughRules ====================

        [Fact]
        public void WindowPassthrough_ClampAngularSize_EnforcesBoundsAndDefaults()
        {
            WindowPassthroughRules.ClampAngularSize(4f, 2f, out float wMin, out float hMin);
            Assert.Equal(WindowPassthroughRules.MinWidthDeg, wMin, 4);
            Assert.Equal(WindowPassthroughRules.MinHeightDeg, hMin, 4);

            WindowPassthroughRules.ClampAngularSize(140f, 120f, out float wMax, out float hMax);
            Assert.Equal(WindowPassthroughRules.MaxWidthDeg, wMax, 4);
            Assert.Equal(WindowPassthroughRules.MaxHeightDeg, hMax, 4);

            WindowPassthroughRules.ClampAngularSize(float.NaN, float.PositiveInfinity, out float wDef, out float hDef);
            Assert.Equal(WindowPassthroughRules.DefaultWidthDeg, wDef, 4);
            Assert.Equal(WindowPassthroughRules.DefaultHeightDeg, hDef, 4);
        }

        [Fact]
        public void WindowPassthrough_DefaultPlacement_IsSlightlyBelowGazeAndWorldAnchored()
        {
            var headPos = new SpatialVec3(0.2f, 1.60f, -0.1f);
            var headFwd = new SpatialVec3(0f, 0.2f, 1f); // looking slightly up

            var pose = WindowPassthroughRules.ComputeDefaultPlacement(headPos, headFwd);
            Assert.True(pose.IsValid);
            Assert.Equal(WindowPassthroughRules.DefaultWidthDeg, pose.WidthDeg, 4);
            Assert.Equal(WindowPassthroughRules.DefaultHeightDeg, pose.HeightDeg, 4);
            Assert.Equal(WindowPassthroughRules.DefaultDistanceMeters, pose.DistanceMeters, 4);
            Assert.True(pose.Position.Y < headPos.Y, "Default placement should sit slightly below eye level");

            float dist = (pose.Position - headPos).Magnitude;
            Assert.InRange(Math.Abs(dist - WindowPassthroughRules.DefaultDistanceMeters), 0f, 0.002f);
        }

        [Fact]
        public void WindowPassthrough_TwoCornerDragPlacement_ComputesCenterHorizonAndClampsSpan()
        {
            var origin = new SpatialVec3(0f, 1.50f, 0f);
            // Two symmetric corners ~40 deg horizontally, ~26 deg vertically around +Z.
            float tanX = (float)Math.Tan(20.0 * Math.PI / 180.0);
            float tanY = (float)Math.Tan(13.0 * Math.PI / 180.0);
            var rayA = new SpatialVec3(-tanX, -tanY, 1f).Normalized();
            var rayB = new SpatialVec3(tanX, tanY, 1f).Normalized();

            var pose = WindowPassthroughRules.ComputeTwoCornerPlacement(origin, rayA, rayB, 1.5f);
            Assert.True(pose.IsValid);
            Assert.InRange(Math.Abs(pose.Forward.X), 0f, 1e-4f);
            Assert.InRange(Math.Abs(pose.Forward.Y), 0f, 1e-4f);
            Assert.InRange(Math.Abs(pose.Forward.Z - 1f), 0f, 1e-4f);
            Assert.InRange(Math.Abs(pose.WidthDeg - 40f), 0f, 0.5f);
            Assert.InRange(Math.Abs(pose.HeightDeg - 26f), 0f, 0.5f);

            // Tiny drag clamps up to MinWidthDeg x MinHeightDeg.
            var tiny = WindowPassthroughRules.ComputeTwoCornerPlacement(
                origin,
                new SpatialVec3(-0.01f, -0.01f, 1f),
                new SpatialVec3(0.01f, 0.01f, 1f),
                1.4f);
            Assert.Equal(WindowPassthroughRules.MinWidthDeg, tiny.WidthDeg, 3);
            Assert.Equal(WindowPassthroughRules.MinHeightDeg, tiny.HeightDeg, 3);

            // Huge drag clamps down to MaxWidthDeg x MaxHeightDeg.
            var huge = WindowPassthroughRules.ComputeTwoCornerPlacement(
                origin,
                new SpatialVec3(-1.5f, -1.2f, 0.5f),
                new SpatialVec3(1.5f, 1.2f, 0.5f),
                1.4f);
            Assert.Equal(WindowPassthroughRules.MaxWidthDeg, huge.WidthDeg, 3);
            Assert.Equal(WindowPassthroughRules.MaxHeightDeg, huge.HeightDeg, 3);

            // Two-point overload preserves distance and center.
            var ptPose = WindowPassthroughRules.ComputeTwoPointPlacement(
                origin,
                new SpatialVec3(-0.5f, 1.2f, 1.6f),
                new SpatialVec3(0.5f, 1.8f, 1.6f));
            Assert.True(ptPose.IsValid);
            Assert.InRange(ptPose.DistanceMeters, WindowPassthroughRules.MinDistanceMeters, WindowPassthroughRules.MaxDistanceMeters);
        }

        [Fact]
        public void WindowPassthrough_PosePersistence_RoundTripsAndRejectsInvalidJson()
        {
            var original = WindowPassthroughRules.ComputeTwoCornerPlacement(
                new SpatialVec3(0.4f, 1.55f, -0.3f),
                new SpatialVec3(-0.32f, -0.25f, 1f),
                new SpatialVec3(0.28f, -0.02f, 1f),
                1.65f);

            string json = WindowPassthroughRules.SerializePose(original);
            Assert.True(WindowPassthroughRules.TryDeserializePose(json, out WindowPassthroughPose restored));
            Assert.Equal(original.Position.X, restored.Position.X, 4);
            Assert.Equal(original.Position.Y, restored.Position.Y, 4);
            Assert.Equal(original.Position.Z, restored.Position.Z, 4);
            Assert.Equal(original.Forward.X, restored.Forward.X, 4);
            Assert.Equal(original.Forward.Y, restored.Forward.Y, 4);
            Assert.Equal(original.Forward.Z, restored.Forward.Z, 4);
            Assert.Equal(original.WidthDeg, restored.WidthDeg, 4);
            Assert.Equal(original.HeightDeg, restored.HeightDeg, 4);
            Assert.Equal(original.DistanceMeters, restored.DistanceMeters, 4);
            Assert.Equal(original.WidthMeters, restored.WidthMeters, 4);
            Assert.Equal(original.HeightMeters, restored.HeightMeters, 4);

            // Invalid payloads must fail cleanly without throwing.
            Assert.False(WindowPassthroughRules.TryDeserializePose("", out _));
            Assert.False(WindowPassthroughRules.TryDeserializePose("not json", out _));
            Assert.False(WindowPassthroughRules.TryDeserializePose("{\"v\":99,\"px\":0,\"py\":1,\"pz\":1,\"fx\":0,\"fy\":0,\"fz\":1,\"w\":30,\"h\":20,\"d\":1.4}", out _));
            Assert.False(WindowPassthroughRules.TryDeserializePose("{\"v\":1,\"px\":0,\"py\":1,\"pz\":1,\"fx\":0,\"fy\":0,\"fz\":0,\"w\":30,\"h\":20,\"d\":1.4}", out _));
        }

        [Fact]
        public void WindowPassthrough_StateMachine_SuppressesInFullPassthroughAndPreservesPoseOnCancelRedraw()
        {
            var state = new WindowPassthroughState();
            var initialPose = WindowPassthroughRules.ComputeDefaultPlacement(
                new SpatialVec3(0f, 1.55f, 0f), new SpatialVec3(0f, 0f, 1f));
            state.SetCommittedPose(initialPose);
            state.SetEnvironmentContext(isFullPassthroughEnv: false, isPanoOrChromaConflict: false);
            state.SetUserEnabled(true);

            Assert.True(state.IsEffectivelyVisible);

            // Entering full passthrough environment suppresses window but remembers UserEnabled!
            state.SetEnvironmentContext(isFullPassthroughEnv: true, isPanoOrChromaConflict: false);
            Assert.False(state.IsEffectivelyVisible);
            Assert.True(state.UserEnabled);

            // Returning to a virtual cinema automatically restores visibility & remembered pose!
            state.SetEnvironmentContext(isFullPassthroughEnv: false, isPanoOrChromaConflict: false);
            Assert.True(state.IsEffectivelyVisible);
            Assert.Equal(initialPose.Position.Z, state.ActivePose.Position.Z, 4);

            // ChromaKey / Pano conflict suppresses window and restores cleanly after exiting conflict.
            state.SetEnvironmentContext(isFullPassthroughEnv: false, isPanoOrChromaConflict: true);
            Assert.False(state.IsEffectivelyVisible);
            state.SetEnvironmentContext(isFullPassthroughEnv: false, isPanoOrChromaConflict: false);
            Assert.True(state.IsEffectivelyVisible);

            // Begin redraw, update preview, then cancel -> MUST preserve initial committed pose unchanged!
            Assert.True(state.BeginRedraw());
            Assert.True(state.IsRedrawing);
            var previewPose = WindowPassthroughRules.ComputeTwoCornerPlacement(
                new SpatialVec3(0f, 1.55f, 0f),
                new SpatialVec3(0.2f, 0.1f, 1f),
                new SpatialVec3(0.8f, 0.5f, 1f),
                2.0f);
            state.UpdateRedraw(previewPose);
            Assert.Equal(previewPose.DistanceMeters, state.ActivePose.DistanceMeters, 4);

            state.CancelRedraw();
            Assert.False(state.IsRedrawing);
            Assert.True(state.IsEffectivelyVisible);
            Assert.Equal(initialPose.Position.X, state.CommittedPose.Position.X, 4);
            Assert.Equal(initialPose.DistanceMeters, state.CommittedPose.DistanceMeters, 4);

            // Commit redraw updates CommittedPose and keeps window visible.
            Assert.True(state.BeginRedraw());
            state.UpdateRedraw(previewPose);
            Assert.True(state.CommitRedraw());
            Assert.False(state.IsRedrawing);
            Assert.True(state.IsEffectivelyVisible);
            Assert.Equal(previewPose.DistanceMeters, state.CommittedPose.DistanceMeters, 4);
        }

        // ==================== VR180 Vertical Offset & Per-Video Persistence ====================

        [Fact]
        public void Vr180VerticalOffset_ClampsToBoundsAndNeverBleedsAcrossEyeBorders()
        {
            Assert.Equal(0f, ChromaKeyRules.ClampVr180VerticalOffset(float.NaN));
            Assert.Equal(0f, ChromaKeyRules.ClampVr180VerticalOffset(float.PositiveInfinity));
            Assert.Equal(-0.04f, ChromaKeyRules.ClampVr180VerticalOffset(-0.25f), 5);
            Assert.Equal(0.04f, ChromaKeyRules.ClampVr180VerticalOffset(0.18f), 5);
            Assert.Equal(0f, ChromaKeyRules.ClampVr180VerticalOffset(0.00001f));

            // 0.0 offset is an exact zero-op in both SBS (0..1) and TB (0..0.5 / 0.5..1.0).
            Assert.Equal(0.25f, ChromaKeyRules.ComputePanoEyeVerticalSampleY(0.5f, isRightEye: false, 0f, 0f, 0.5f), 6);
            Assert.Equal(0.75f, ChromaKeyRules.ComputePanoEyeVerticalSampleY(0.5f, isRightEye: true, 0f, 0.5f, 1f), 6);

            // Left eye shifts +0.5 * off, right eye shifts -0.5 * off.
            float leftMid = ChromaKeyRules.ComputePanoEyeVerticalSampleY(0.5f, isRightEye: false, 0.02f, 0f, 1f);
            float rightMid = ChromaKeyRules.ComputePanoEyeVerticalSampleY(0.5f, isRightEye: true, 0.02f, 0f, 1f);
            Assert.Equal(0.51f, leftMid, 5);
            Assert.Equal(0.49f, rightMid, 5);

            // Extreme +0.04 / -0.04 at TB top/bottom eye borders MUST stay strictly inside [eyeMinY, eyeMaxY].
            float topEyeBottomEdge = ChromaKeyRules.ComputePanoEyeVerticalSampleY(1.0f, isRightEye: false, 0.04f, 0.0f, 0.5f);
            float botEyeTopEdge = ChromaKeyRules.ComputePanoEyeVerticalSampleY(0.0f, isRightEye: true, 0.04f, 0.5f, 1.0f);
            Assert.InRange(topEyeBottomEdge, 0.0f, 0.5f);
            Assert.InRange(botEyeTopEdge, 0.5f, 1.0f);
        }

        [Fact]
        public void PerVideoSettings_PersistsVr180VerticalOffsetChromaAndStereoOverride_ResetsOnUnsavedVideo()
        {
            var doc = new PerVideoSettingsDocument();
            float clampedOff = ChromaKeyRules.ClampVr180VerticalOffset(0.018f);
            int stereoCode = (int)StereoAutoDetectRules.ComposeFormat(projectionCode: 1, stereoLayout: 1, packingCode: 0);

            Assert.True(PerVideoSettingsRules.UpsertVideo(doc, "avm:lib1:100:1", rec =>
            {
                rec.Vr180VerticalOffset = clampedOff;
                rec.ChromaKeyMode = (int)ChromaKeyMode.GreenScreen;
                rec.StereoModeOverride = stereoCode;
            }, nowUnixMs: 1_700_000_000_000L));

            string json = PerVideoSettingsRules.SerializeJson(doc);
            Assert.True(PerVideoSettingsRules.TryDeserializeJson(json, out var restored));

            Assert.True(PerVideoSettingsRules.TryGetVideo(restored, "avm:lib1:100:1", out var recA));
            Assert.Equal(clampedOff, recA.Vr180VerticalOffset.Value, 5);
            Assert.Equal((int)ChromaKeyMode.GreenScreen, recA.ChromaKeyMode.Value);
            Assert.Equal((int)DetectedStereoFormat.Vr180Sbs, recA.StereoModeOverride.Value);

            // Switching to an unsaved media key yields no saved record -> runtime resets to 0 / Off.
            Assert.False(PerVideoSettingsRules.TryGetVideo(restored, "avm:lib1:100:2", out _));
        }

        [Fact]
        public void StereoAutoDetect_ComposeDecomposeRoundTripAndOverridePriority()
        {
            foreach (DetectedStereoFormat fmt in Enum.GetValues(typeof(DetectedStereoFormat)))
            {
                Assert.True(StereoAutoDetectRules.IsValidFormatCode((int)fmt));
                StereoAutoDetectRules.DecomposeFormat(fmt, out int proj, out int layout, out int packing, out _, out _);
                DetectedStereoFormat composed = StereoAutoDetectRules.ComposeFormat(proj, layout, packing);
                Assert.Equal(fmt, composed);
            }
            Assert.False(StereoAutoDetectRules.IsValidFormatCode(-1));
            Assert.False(StereoAutoDetectRules.IsValidFormatCode(99));

            // Manual override beats filename & aspect-ratio heuristics.
            var opts = new StereoAutoDetectOptions { EnableFilenameDetection = true, EnableAspectRatioHeuristic = true };
            var res = StereoAutoDetectRules.Detect(new StereoAutoDetectInput
            {
                Filename = "demo_VR180_SBS.mp4",
                VideoWidth = 3840,
                VideoHeight = 1920,
                HasManualOverride = true,
                ManualFormat = DetectedStereoFormat.Flat2D
            }, opts);
            Assert.Equal(DetectedStereoFormat.Flat2D, res.Format);
            Assert.Equal(StereoDetectSignalSource.Manual, res.SignalSource);
        }

        [Fact]
        public void StereoPartOverrideState_P1A1_AutoDetectedHsbsDoesNotLeakPackingIntoFullSbsPart2()
        {
            var overrides = new StereoPartOverrideState();

            // P1: A_HSBS.mp4 auto-detected as FlatSbsHalf (Packing = Half).
            var p1Auto = StereoAutoDetectRules.Detect("A_HSBS.mp4", 1920, 1080);
            Assert.Equal(DetectedStereoFormat.FlatSbsHalf, p1Auto.Format);
            overrides.ApplyAutoDetect(p1Auto);
            Assert.Equal(StereoPacking.Half, overrides.EffectivePacking);

            // Switch to P2: plain full-SBS (3840x1080) with no filename packing tag.
            overrides.BeginPartSwitch();
            var p2Eff = overrides.ResolveEffective(defaultProjection: 0, defaultLayout: 1);
            Assert.Equal(StereoPacking.Auto, p2Eff.Packing);
            Assert.Equal(StereoPacking.Auto, overrides.EffectivePacking);

            // Verify StereoAspect.Display produces 1.777778 (NOT doubled 3.555556 from leaked Half!).
            float displayAspect = StereoAspect.Display(1920f / 1080f, layout: 1, p2Eff.Packing, 3840, 1080);
            Assert.InRange(Math.Abs(displayAspect - (16f / 9f)), 0f, 0.001f);
        }

        [Fact]
        public void StereoPartOverrideState_P1A2_PackingTweakOnPersistedOuDoesNotPromotePersistedOuToPart2()
        {
            var overrides = new StereoPartOverrideState();

            // P1 has persisted OU override.
            Assert.True(StereoAutoDetectRules.TryResolveSavedOverride(
                (int)DetectedStereoFormat.FlatTbAuto, null, "part1.mp4", 1920, 1080,
                StereoAutoDetectOptions.Defaults, out var p1Saved));
            overrides.ApplyPersistedOverride(p1Saved);
            Assert.Equal(ManualFormat.Ou, overrides.EffectiveManualFormat);

            // User adjusts ONLY Packing = Half on P1 -> updates current part without promoting OU to Session Manual!
            overrides.SetSessionPacking(StereoPacking.Half);
            var p1AfterPacking = overrides.ResolveEffective();
            Assert.Equal(2, p1AfterPacking.StereoLayout);
            Assert.Equal(StereoPacking.Half, p1AfterPacking.Packing);
            Assert.False(overrides.HasSessionLayout);
            Assert.False(overrides.HasSessionProjection);

            // Switch to plain flat P2 (no saved record): persisted OU MUST NOT leak; 3D button re-enables!
            overrides.BeginPartSwitch();
            var p2Eff = overrides.ResolveEffective(defaultProjection: 0, defaultLayout: 0);
            Assert.Equal(0, p2Eff.ProjectionCode);
            Assert.Equal(0, p2Eff.StereoLayout);
            Assert.Equal(ManualFormat.Auto, p2Eff.ManualFormat);
            Assert.Equal(ManualFormat.Auto, overrides.EffectiveManualFormat);

            var p2Transition = PlaybackDecision.Transition(new PlaybackInput
            {
                Kind = MovieKind.Flat,
                Manual = overrides.EffectiveManualFormat,
                Current = DepthMode.Native
            }, PlaybackEvent.Part);
            Assert.Equal(ManualFormat.Auto, p2Transition.Manual);
            Assert.True(PlaybackDecision.Observe(new PlaybackInput
            {
                Kind = MovieKind.Flat,
                Manual = p2Transition.Manual,
                Current = DepthMode.Mono
            }).ButtonEnabled);
        }

        [Fact]
        public void StereoPartOverrideState_P1A3_PersistedOverrideOnPart2PreservesSessionManualAndResetsPreferFlatOnPart3()
        {
            var overrides = new StereoPartOverrideState();

            // P1: User sets genuine session manual OU.
            overrides.SetSessionLayout(2, ManualFormat.Ou);
            var p1Eff = overrides.ResolveEffective();
            Assert.Equal(2, p1Eff.StereoLayout);
            Assert.Equal(ManualFormat.Ou, p1Eff.ManualFormat);

            // P2: Has persisted Flat2D (Mono, PreferFlat = true) override -> governs P2 without erasing Session Manual!
            overrides.BeginPartSwitch();
            Assert.True(StereoAutoDetectRules.TryResolveSavedOverride(
                (int)DetectedStereoFormat.Flat2D, null, "part2.mp4", 1920, 1080,
                StereoAutoDetectOptions.Defaults, out var p2Saved));
            overrides.ApplyPersistedOverride(p2Saved);
            var p2Eff = overrides.ResolveEffective();
            Assert.Equal(0, p2Eff.StereoLayout);
            Assert.Equal(ManualFormat.Mono, p2Eff.ManualFormat);
            Assert.True(p2Eff.PreferFlatPreview);

            // P3: No saved record -> restores P1's session manual OU AND resets PreferFlatPreview to false!
            overrides.BeginPartSwitch();
            var p3Eff = overrides.ResolveEffective(defaultProjection: 0, defaultLayout: 0);
            Assert.Equal(2, p3Eff.StereoLayout);
            Assert.Equal(ManualFormat.Ou, p3Eff.ManualFormat);
            Assert.False(p3Eff.PreferFlatPreview);
            Assert.False(overrides.EffectivePreferFlat);
        }

        [Fact]
        public void PerVideoSettings_P1B_PersistsAndRestoresStereoEyesSwapped_IncludingLegacyRlFallback()
        {
            var doc = new PerVideoSettingsDocument();
            // User opens demo_RL.mp4 (EyesSwapped=true), changes Packing to Half -> saves FlatSbsHalf + StereoEyesSwapped=true.
            Assert.True(PerVideoSettingsRules.UpsertVideo(doc, "local:demo_rl", rec =>
            {
                rec.StereoModeOverride = (int)DetectedStereoFormat.FlatSbsHalf;
                rec.StereoEyesSwapped = true;
            }, nowUnixMs: 1_700_000_000_000L));

            // Also test legacy saved record without StereoEyesSwapped field (null) for an _RL filename.
            Assert.True(PerVideoSettingsRules.UpsertVideo(doc, "local:legacy_rl", rec =>
            {
                rec.StereoModeOverride = (int)DetectedStereoFormat.FlatSbsHalf;
                rec.StereoEyesSwapped = null;
            }, nowUnixMs: 1_700_000_000_001L));

            // Explicit StereoEyesSwapped=false (user explicitly switched RL file to normal SBS).
            Assert.True(PerVideoSettingsRules.UpsertVideo(doc, "local:explicit_lr", rec =>
            {
                rec.StereoModeOverride = (int)DetectedStereoFormat.FlatSbsHalf;
                rec.StereoEyesSwapped = false;
            }, nowUnixMs: 1_700_000_000_002L));

            string json = PerVideoSettingsRules.SerializeJson(doc);
            Assert.Contains("\"stereoEyesSwapped\":true", json);
            Assert.Contains("\"stereoEyesSwapped\":false", json);
            Assert.True(PerVideoSettingsRules.TryDeserializeJson(json, out var restored));

            Assert.True(PerVideoSettingsRules.TryGetVideo(restored, "local:demo_rl", out var recRl));
            Assert.True(recRl.StereoEyesSwapped.HasValue && recRl.StereoEyesSwapped.Value);
            Assert.True(StereoAutoDetectRules.TryResolveSavedOverride(
                recRl.StereoModeOverride, recRl.StereoEyesSwapped, "demo_RL.mp4", 1920, 1080,
                StereoAutoDetectOptions.Defaults, out var resRl));
            Assert.Equal(1, resRl.StereoLayout);
            Assert.Equal(1, resRl.PackingCode);
            Assert.True(resRl.EyesSwapped);

            // Legacy record (StereoEyesSwapped == null) still preserves _RL filename eye swap.
            Assert.True(PerVideoSettingsRules.TryGetVideo(restored, "local:legacy_rl", out var recLegacy));
            Assert.False(recLegacy.StereoEyesSwapped.HasValue);
            Assert.True(StereoAutoDetectRules.TryResolveSavedOverride(
                recLegacy.StereoModeOverride, recLegacy.StereoEyesSwapped, "demo_RL.mp4", 1920, 1080,
                StereoAutoDetectOptions.Defaults, out var resLegacy));
            Assert.True(resLegacy.EyesSwapped);

            // Explicit StereoEyesSwapped == false overrides _RL filename tag cleanly.
            Assert.True(PerVideoSettingsRules.TryGetVideo(restored, "local:explicit_lr", out var recExp));
            Assert.True(recExp.StereoEyesSwapped.HasValue && !recExp.StereoEyesSwapped.Value);
            Assert.True(StereoAutoDetectRules.TryResolveSavedOverride(
                recExp.StereoModeOverride, recExp.StereoEyesSwapped, "demo_RL.mp4", 1920, 1080,
                StereoAutoDetectOptions.Defaults, out var resExp));
            Assert.False(resExp.EyesSwapped);
        }

        [Fact]
        public void StereoAutoDetect_P2D_UnifiedOuLayoutAndFilenamePackingHintGate()
        {
            Assert.Equal(2, StereoAutoDetectRules.ParseStereoLayoutName("ou"));
            Assert.Equal(2, StereoAutoDetectRules.ParseStereoLayoutName("OU"));
            Assert.Equal(2, StereoAutoDetectRules.ParseStereoLayoutName("tb"));
            Assert.Equal(1, StereoAutoDetectRules.ParseStereoLayoutName("sbs"));
            Assert.Equal(0, StereoAutoDetectRules.ParseStereoLayoutName("mono"));

            // With AutoDetectFilenameEnabled = true, HSBS filename hints Half packing.
            Assert.Equal(StereoPacking.Half, StereoAutoDetectRules.ResolveFlatDisplayPacking(
                stereoLayout: 1, StereoPacking.Auto, enableFilenameHint: true, "movie_HSBS.mp4"));

            // With AutoDetectFilenameEnabled = false, filename packing hints MUST be suppressed.
            Assert.Equal(StereoPacking.Auto, StereoAutoDetectRules.ResolveFlatDisplayPacking(
                stereoLayout: 1, StereoPacking.Auto, enableFilenameHint: false, "movie_HSBS.mp4"));

            // Explicit non-Auto override still applies even when filename hints are disabled.
            Assert.Equal(StereoPacking.Full, StereoAutoDetectRules.ResolveFlatDisplayPacking(
                stereoLayout: 1, StereoPacking.Full, enableFilenameHint: false, "movie_HSBS.mp4"));
        }

        [Fact]
        public void StereoAutoDetect_EyesSwappedRlPropagationAndReset_PlusMetadataFallbackParity()
        {
            var rl = StereoAutoDetectRules.Detect("demo_RL.mp4", 3840, 1080);
            Assert.Equal(1, rl.StereoLayout);
            Assert.True(rl.EyesSwapped);

            var vrRl = StereoAutoDetectRules.Detect("travel_VR180_RL.mp4", 4096, 2048);
            Assert.Equal(1, vrRl.ProjectionCode);
            Assert.Equal(1, vrRl.StereoLayout);
            Assert.True(vrRl.EyesSwapped);

            var plain = StereoAutoDetectRules.Detect("plain_2d.mp4", 1920, 1080);
            Assert.Equal(0, plain.StereoLayout);
            Assert.False(plain.EyesSwapped);

            // Unified metadata fallback maps equirectangular -> VR360, VR180 -> VR180, and "ou" -> layout 2.
            StereoAutoDetectRules.ResolveMetadataFallback("equirectangular", "sbs", true, true, out int p360, out int lSbs);
            Assert.Equal(2, p360);
            Assert.Equal(1, lSbs);

            StereoAutoDetectRules.ResolveMetadataFallback("VR180", "ou", true, true, out int p180, out int lOu);
            Assert.Equal(1, p180);
            Assert.Equal(2, lOu);

            StereoAutoDetectRules.ResolveMetadataFallback("flat", "mono", false, false, out int pFlat, out int lMono);
            Assert.Equal(0, pFlat);
            Assert.Equal(0, lMono);
        }

        [Fact]
        public void StereoAutoDetect_ConvertedTrackRedetectGuard_BlocksCorruptingConvertedSbsTrack()
        {
            Assert.False(StereoAutoDetectRules.CanRedetectStereoFormat(isConvertedStereoTrack: true, out string reason));
            Assert.False(string.IsNullOrWhiteSpace(reason));

            Assert.True(StereoAutoDetectRules.CanRedetectStereoFormat(isConvertedStereoTrack: false, out string okReason));
            Assert.Equal("", okReason);
        }

        [Fact]
        public void WindowPassthrough_P2B_SuppressionExitArmsTriggerCooldownUntilRelease()
        {
            var st = new WindowPassthroughState();
            st.SetEnvironmentContext(isFullPassthroughEnv: false, isPanoOrChromaConflict: false);
            Assert.True(st.BeginRedraw());
            Assert.True(st.IsInputCaptured(currentFrame: 20));

            // User is holding trigger when switching into full passthrough (or pano/chroma) at frame 21.
            bool cancelled = st.SetEnvironmentContext(isFullPassthroughEnv: true, isPanoOrChromaConflict: false);
            Assert.True(cancelled);
            Assert.False(st.IsRedrawing);

            // Controller FinishRedrawExit arms cooldown for live held trigger button.
            st.MarkInputCooldown(waitBackRelease: false, waitTriggerRelease: true, currentFrame: 21);
            Assert.True(st.IsInputCaptured(currentFrame: 21));

            // Frame 22: trigger STILL held -> MUST remain captured so InputDetector cannot trigger click/drag!
            st.UpdateInputCooldown(backHeld: false, triggerHeld: true, currentFrame: 22);
            Assert.True(st.IsInputCaptured(currentFrame: 22));

            // Frame 23: trigger released -> held through end of frame 23, cleanly released at frame 24!
            st.UpdateInputCooldown(backHeld: false, triggerHeld: false, currentFrame: 23);
            Assert.True(st.IsInputCaptured(currentFrame: 23));
            Assert.False(st.IsInputCaptured(currentFrame: 24));
        }

        [Fact]
        public void WindowPassthrough_P2C_MidDragTrackingLossFreezesPreviewAndCancelsOnTimeoutNeverCommits()
        {
            var st = new WindowPassthroughState();
            var savedPose = WindowPassthroughRules.ComputeDefaultPlacement(
                new SpatialVec3(0f, 1.55f, 0f), new SpatialVec3(0f, 0f, 1f), distanceMeters: 1.8f);
            st.SetCommittedPose(savedPose);
            st.SetEnvironmentContext(isFullPassthroughEnv: false, isPanoOrChromaConflict: false);
            st.SetUserEnabled(true);

            Assert.True(st.BeginRedraw());

            // Frame 1: valid controller press starts drag & populates tiny initial preview.
            var startAction = st.StepRedrawDrag(controllerTracked: true, triggerHeld: true, hasValidRay: true, deltaTime: 0.016f);
            Assert.Equal(WindowRedrawDragAction.Continue, startAction);
            var tinyPreview = WindowPassthroughRules.ComputeTwoRayPlanePlacement(
                new SpatialVec3(0f, 1.4f, 0f), new SpatialVec3(0f, 0f, 1f),
                new SpatialVec3(0f, 1.4f, 0f), new SpatialVec3(0f, 0f, 1f), 1.4f);
            st.UpdateRedraw(tinyPreview);

            // Frame 2: controller loses tracking (so triggerHeld reads false!) -> MUST FreezePreview, NEVER Commit!
            var lost1 = st.StepRedrawDrag(controllerTracked: false, triggerHeld: false, hasValidRay: false, deltaTime: 0.5f);
            Assert.Equal(WindowRedrawDragAction.FreezePreview, lost1);
            Assert.True(st.IsRedrawing);
            Assert.Equal(savedPose.DistanceMeters, st.CommittedPose.DistanceMeters, 4);

            // Frame 3: still untracked past 1.5s timeout -> CancelTrackingLost (never commits degenerate 12x9 pose!).
            var lost2 = st.StepRedrawDrag(controllerTracked: false, triggerHeld: false, hasValidRay: false, deltaTime: 1.1f);
            Assert.Equal(WindowRedrawDragAction.CancelTrackingLost, lost2);
            st.CancelRedraw();

            Assert.False(st.IsRedrawing);
            Assert.Equal(savedPose.DistanceMeters, st.CommittedPose.DistanceMeters, 4);
            Assert.Equal(savedPose.WidthDeg, st.CommittedPose.WidthDeg, 4);
        }

        [Fact]
        public void WindowPassthrough_TwoRayPlanePlacement_HandlesParallelControllerTranslationAndInputCaptureCooldown()
        {
            // Parallel hand translation (identical ray direction +Z, origin translated by +0.9m X and +0.6m Y)
            // MUST produce a ~0.9m x 0.6m cutout window rather than collapsing to MinWidthDeg x MinHeightDeg (12 x 9)!
            var originA = new SpatialVec3(-0.45f, 1.15f, 0f);
            var originB = new SpatialVec3(+0.45f, 1.75f, 0f);
            var dir = new SpatialVec3(0f, 0f, 1f);
            float dist = 1.4f;

            var pose = WindowPassthroughRules.ComputeTwoRayPlanePlacement(originA, dir, originB, dir, dist);
            Assert.True(pose.IsValid);
            Assert.InRange(Math.Abs(pose.WidthMeters - 0.90f), 0f, 0.01f);
            Assert.InRange(Math.Abs(pose.HeightMeters - 0.60f), 0f, 0.01f);
            Assert.True(pose.WidthDeg > WindowPassthroughRules.MinWidthDeg + 15f);
            Assert.True(pose.HeightDeg > WindowPassthroughRules.MinHeightDeg + 10f);
            Assert.InRange(Math.Abs(pose.Position.X), 0f, 1e-4f);
            Assert.InRange(Math.Abs(pose.Position.Y - 1.45f), 0f, 1e-4f);
            Assert.InRange(Math.Abs(pose.Position.Z - dist), 0f, 1e-4f);

            // Redraw input capture guard holds across same-frame exit AND until B/Y / trigger are released.
            var st = new WindowPassthroughState();
            st.SetEnvironmentContext(isFullPassthroughEnv: false, isPanoOrChromaConflict: false);
            Assert.False(st.IsInputCaptured(currentFrame: 10));

            Assert.True(st.BeginRedraw());
            Assert.True(st.IsInputCaptured(currentFrame: 11));

            // Cancel via B/Y at frame 12: stays captured on frame 12 AND frame 13 while B/Y still held!
            st.CancelRedraw();
            st.MarkInputCooldown(waitBackRelease: true, waitTriggerRelease: false, currentFrame: 12);
            Assert.True(st.IsInputCaptured(currentFrame: 12));
            st.UpdateInputCooldown(backHeld: true, triggerHeld: false, currentFrame: 13);
            Assert.True(st.IsInputCaptured(currentFrame: 13));

            // Released at frame 14: still held through end of frame 14 so same-frame listeners don't fire, free on frame 15!
            st.UpdateInputCooldown(backHeld: false, triggerHeld: false, currentFrame: 14);
            Assert.True(st.IsInputCaptured(currentFrame: 14));
            Assert.False(st.IsInputCaptured(currentFrame: 15));
        }

        [Fact]
        public void StereoAutoDetect_P1_ConvertedTrackNeverPersistsSyntheticLayoutIntoOriginalRecord()
        {
            // 2D original playing on PC-converted SBS cache -> user clicks "Flat" in popup ->
            // PersistCurrentManualStereoOverride must skip persistence so original 2D reopens as 2D (not FlatSbsAuto=11).
            Assert.False(StereoAutoDetectRules.CanPersistManualStereoOverride(isConvertedStereoTrack: true));
            Assert.True(StereoAutoDetectRules.CanPersistManualStereoOverride(isConvertedStereoTrack: false));

            var data = new PerVideoSettingsDocument();
            const string key = "avm:lib1:movie2d:f1";
            bool convertedActive = true;
            if (StereoAutoDetectRules.CanPersistManualStereoOverride(convertedActive))
            {
                PerVideoSettingsRules.UpsertVideo(data, key, rec =>
                {
                    rec.StereoModeOverride = (int)DetectedStereoFormat.FlatSbsAuto;
                    rec.StereoEyesSwapped = false;
                }, nowUnixMs: 1000L);
            }

            Assert.False(PerVideoSettingsRules.TryGetVideo(data, key, out _));

            var state = new StereoPartOverrideState();
            var reopenAuto = StereoAutoDetectRules.Detect("plain_2d.mp4", 1920, 1080);
            state.ApplyAutoDetect(reopenAuto);
            var resolved = state.ResolveEffective(defaultProjection: 0, defaultLayout: 0);
            Assert.Equal(0, resolved.ProjectionCode);
            Assert.Equal(0, resolved.StereoLayout);
            Assert.Equal(ManualFormat.Auto, resolved.ManualFormat);
        }

        [Fact]
        public void StereoAutoDetect_P2_PartSwitchToVr180ReEnablesAutoEnterPanoAfterFlatPersistedPart()
        {
            var state = new StereoPartOverrideState();
            // P1: session manual OU
            state.SetSessionLayout(2, ManualFormat.Ou, eyesSwapped: false);

            // P2: persisted flat Mono (sets PreferFlat = true for P2 only; autoPanoEvaluated becomes true)
            state.BeginPartSwitch();
            var p2Saved = StereoAutoDetectRules.Detect(new StereoAutoDetectInput
            {
                HasManualOverride = true,
                ManualFormat = DetectedStereoFormat.Flat2D
            });
            state.ApplyPersistedOverride(p2Saved);
            var r2 = state.ResolveEffective(defaultProjection: 0, defaultLayout: 0);
            Assert.True(r2.PreferFlatPreview);
            Assert.False(StereoAutoDetectRules.ShouldAutoEnterPano(r2.ProjectionCode, r2.PreferFlatPreview, alreadyInPano: false, autoPanoEvaluated: false));

            // P3: VR180_SBS part with no saved record; BeginPart resets autoPanoEvaluated = false.
            state.BeginPartSwitch();
            bool autoPanoEvaluatedAfterPartSwitch = false;
            var p3Auto = StereoAutoDetectRules.Detect("episode3_VR180_SBS.mp4", 3840, 1920);
            state.ApplyAutoDetect(p3Auto);
            var r3 = state.ResolveEffective(defaultProjection: 0, defaultLayout: 0);

            Assert.Equal(1, r3.ProjectionCode); // VR180
            Assert.Equal(2, r3.StereoLayout);   // P1 session OU preserved
            Assert.False(r3.PreferFlatPreview); // P2 persisted flat did NOT leak
            Assert.True(StereoAutoDetectRules.ShouldAutoEnterPano(r3.ProjectionCode, r3.PreferFlatPreview, alreadyInPano: false, autoPanoEvaluatedAfterPartSwitch));

            // Once evaluated, does not re-fire; and explicit session flat preview suppresses auto-enter.
            Assert.False(StereoAutoDetectRules.ShouldAutoEnterPano(r3.ProjectionCode, r3.PreferFlatPreview, alreadyInPano: false, autoPanoEvaluated: true));
            state.SetSessionPreferFlat(true);
            var r3UserFlat = state.ResolveEffective(defaultProjection: 0, defaultLayout: 0);
            Assert.True(r3UserFlat.PreferFlatPreview);
            Assert.False(StereoAutoDetectRules.ShouldAutoEnterPano(r3UserFlat.ProjectionCode, r3UserFlat.PreferFlatPreview, alreadyInPano: false, autoPanoEvaluated: false));
        }

        [Fact]
        public void StereoAutoDetect_P2_MultiPartSharedHsbsTitleDoesNotStretchUnlabeledFullSbsSibling()
        {
            // Multi-part feed with shared container title "movie_HSBS" and P2 own filename "plain.mp4" (3840x1080 Full SBS).
            var multiPartPacking = StereoAutoDetectRules.ResolveFlatDisplayPacking(
                stereoLayout: 1,
                overridePacking: StereoPacking.Auto,
                enableFilenameHint: true,
                hasDistinctPartIdentity: true,
                partFilename: "plain.mp4",
                partLabel: "P2",
                descriptorTitle: "movie_HSBS",
                feedTitle: "movie_HSBS");
            Assert.Equal(StereoPacking.Auto, multiPartPacking);

            float fullSbsAspect = StereoAspect.Display(1920f / 1080f, layout: 1, packing: multiPartPacking, width: 3840, height: 1080);
            Assert.InRange(Math.Abs(fullSbsAspect - (16f / 9f)), 0f, 0.001f);

            // If P2's own filename explicitly carries _HSBS, part-specific hint still works.
            var partHsbs = StereoAutoDetectRules.ResolveFlatDisplayPacking(
                stereoLayout: 1,
                overridePacking: StereoPacking.Auto,
                enableFilenameHint: true,
                hasDistinctPartIdentity: true,
                partFilename: "part2_HSBS.mp4",
                partLabel: "P2",
                descriptorTitle: "movie",
                feedTitle: "movie");
            Assert.Equal(StereoPacking.Half, partHsbs);

            // Single-part movie with generic stream filename still benefits from movie title hint.
            var singlePart = StereoAutoDetectRules.ResolveFlatDisplayPacking(
                stereoLayout: 1,
                overridePacking: StereoPacking.Auto,
                enableFilenameHint: true,
                hasDistinctPartIdentity: false,
                partFilename: "stream.mp4",
                partLabel: "",
                descriptorTitle: "movie_HSBS",
                feedTitle: "movie_HSBS");
            Assert.Equal(StereoPacking.Half, singlePart);
        }

        [Fact]
        public void WindowPassthrough_P2_ToggleOffDuringRedrawSignalsCooldownAndTrackingRecoveryNeverFalseCommits()
        {
            // Toggle closing active redraw reports cancelledRedraw = true so controller arms trigger cooldown.
            var toggleState = new WindowPassthroughState();
            toggleState.SetEnvironmentContext(isFullPassthroughEnv: false, isPanoOrChromaConflict: false);
            toggleState.SetUserEnabled(true);
            Assert.True(toggleState.BeginRedraw());
            bool nextEnabled = toggleState.Toggle(out bool cancelledRedraw);
            Assert.False(nextEnabled);
            Assert.True(cancelledRedraw);
            Assert.False(toggleState.IsRedrawing);
            toggleState.MarkInputCooldown(waitBackRelease: false, waitTriggerRelease: true, currentFrame: 40);
            toggleState.UpdateInputCooldown(backHeld: false, triggerHeld: true, currentFrame: 41);
            Assert.True(toggleState.IsInputCaptured(currentFrame: 41));

            // Brief 0.5s tracking loss followed by recovery with trigger ALREADY released -> CancelTrackingLost (NEVER commits!).
            var st = new WindowPassthroughState();
            var savedPose = WindowPassthroughRules.ComputeDefaultPlacement(
                new SpatialVec3(0f, 1.55f, 0f), new SpatialVec3(0f, 0f, 1f), distanceMeters: 1.8f);
            st.SetCommittedPose(savedPose);
            st.SetEnvironmentContext(isFullPassthroughEnv: false, isPanoOrChromaConflict: false);
            st.SetUserEnabled(true);
            Assert.True(st.BeginRedraw());

            Assert.Equal(WindowRedrawDragAction.Continue,
                st.StepRedrawDrag(controllerTracked: true, triggerHeld: true, hasValidRay: true, deltaTime: 0.016f));
            var tinyPreview = WindowPassthroughRules.ComputeTwoRayPlanePlacement(
                new SpatialVec3(0f, 1.4f, 0f), new SpatialVec3(0f, 0f, 1f),
                new SpatialVec3(0f, 1.4f, 0f), new SpatialVec3(0f, 0f, 1f), 1.4f);
            st.UpdateRedraw(tinyPreview);

            Assert.Equal(WindowRedrawDragAction.FreezePreview,
                st.StepRedrawDrag(controllerTracked: false, triggerHeld: false, hasValidRay: false, deltaTime: 0.5f));
            Assert.Equal(WindowRedrawDragAction.CancelTrackingLost,
                st.StepRedrawDrag(controllerTracked: true, triggerHeld: false, hasValidRay: true, deltaTime: 0.016f));

            // Tracked flag true but invalid ray -> freezes and cancels on timeout or release (NEVER commits!).
            Assert.True(st.BeginRedraw());
            Assert.Equal(WindowRedrawDragAction.Continue,
                st.StepRedrawDrag(controllerTracked: true, triggerHeld: true, hasValidRay: true, deltaTime: 0.016f));
            st.UpdateRedraw(tinyPreview);
            Assert.Equal(WindowRedrawDragAction.FreezePreview,
                st.StepRedrawDrag(controllerTracked: true, triggerHeld: true, hasValidRay: false, deltaTime: 0.5f));
            Assert.Equal(WindowRedrawDragAction.CancelTrackingLost,
                st.StepRedrawDrag(controllerTracked: true, triggerHeld: false, hasValidRay: false, deltaTime: 1.1f));

            // Brief 0.5s tracking loss followed by recovery WITH valid ray + held trigger -> Continue, then deliberate release -> Commit!
            Assert.True(st.BeginRedraw());
            Assert.Equal(WindowRedrawDragAction.Continue,
                st.StepRedrawDrag(controllerTracked: true, triggerHeld: true, hasValidRay: true, deltaTime: 0.016f));
            st.UpdateRedraw(tinyPreview);
            Assert.Equal(WindowRedrawDragAction.FreezePreview,
                st.StepRedrawDrag(controllerTracked: false, triggerHeld: false, hasValidRay: false, deltaTime: 0.5f));
            Assert.Equal(WindowRedrawDragAction.Continue,
                st.StepRedrawDrag(controllerTracked: true, triggerHeld: true, hasValidRay: true, deltaTime: 0.016f));
            Assert.Equal(WindowRedrawDragAction.Commit,
                st.StepRedrawDrag(controllerTracked: true, triggerHeld: false, hasValidRay: true, deltaTime: 0.016f));
        }

        [Fact]
        public void WindowPassthrough_Wave1C_ControllerlessWaitForStartAutoCancelsAndReleasesInputCapture()
        {
            var st = new WindowPassthroughState();
            var savedPose = WindowPassthroughRules.ComputeDefaultPlacement(
                new SpatialVec3(0f, 1.55f, 0f), new SpatialVec3(0f, 0f, 1f), distanceMeters: 1.8f);
            st.SetCommittedPose(savedPose);
            st.SetEnvironmentContext(isFullPassthroughEnv: false, isPanoOrChromaConflict: false);
            st.SetUserEnabled(true);
            Assert.True(st.BeginRedraw());

            // Simulate 5,400 frames (60s at 90 Hz) without any tracked controller before the first trigger press:
            // must auto-cancel within DefaultTrackingLossTimeoutSeconds (~1.5s) and release IsInputCaptured!
            bool sawCancel = false;
            int cancelFrame = -1;
            for (int f = 1; f <= 5400; f++)
            {
                var action = st.StepRedrawDrag(controllerTracked: false, triggerHeld: false, hasValidRay: false, deltaTime: 1f / 90f);
                st.UpdateInputCooldown(backHeld: false, triggerHeld: false, currentFrame: f);
                if (action == WindowRedrawDragAction.CancelTrackingLost)
                {
                    sawCancel = true;
                    cancelFrame = f;
                    break;
                }
            }

            Assert.True(sawCancel);
            Assert.InRange(cancelFrame, 120, 150);
            Assert.False(st.IsRedrawing);
            Assert.False(st.IsInputCaptured(currentFrame: cancelFrame + 1));
            Assert.Equal(savedPose, st.CommittedPose);
        }

        [Fact]
        public void StereoAutoDetect_Round4_PendingPartSwitchBlocksStalePersistenceAndRedetect()
        {
            // While switching P1 (native SBS) -> P2 (saved Flat2D), CurrentMediaKey already points to P2
            // while plugin.StereoLayout still holds P1's SBS until resolution finishes.
            Assert.False(StereoAutoDetectRules.CanPersistManualStereoOverride(
                isConvertedStereoTrack: false, isPartResolutionPending: true));
            Assert.False(StereoAutoDetectRules.CanRedetectStereoFormat(
                isConvertedStereoTrack: false, isPartResolutionPending: true, out string reason));
            Assert.False(string.IsNullOrWhiteSpace(reason));

            // P2 already has saved Flat2D; clicking Flat while pending performs 0 writes, preserving Flat2D.
            var doc = new PerVideoSettingsDocument();
            const string p2Key = "avm:lib1:movie:p2";
            PerVideoSettingsRules.UpsertVideo(doc, p2Key, rec =>
            {
                rec.StereoModeOverride = (int)DetectedStereoFormat.Flat2D;
                rec.StereoEyesSwapped = false;
            }, nowUnixMs: 1000L);

            if (StereoAutoDetectRules.CanPersistManualStereoOverride(isConvertedStereoTrack: false, isPartResolutionPending: true))
            {
                PerVideoSettingsRules.UpsertVideo(doc, p2Key, rec =>
                {
                    rec.StereoModeOverride = (int)DetectedStereoFormat.FlatSbsAuto;
                }, nowUnixMs: 2000L);
            }

            Assert.True(PerVideoSettingsRules.TryGetVideo(doc, p2Key, out var p2Rec));
            Assert.Equal((int)DetectedStereoFormat.Flat2D, p2Rec.StereoModeOverride);
            Assert.True(StereoAutoDetectRules.TryResolveSavedOverride(
                p2Rec.StereoModeOverride, p2Rec.StereoEyesSwapped, "part2_mono.mp4", 1920, 1080,
                StereoAutoDetectOptions.Defaults, out var p2Resolved));
            Assert.Equal(0, p2Resolved.StereoLayout);
        }

        [Fact]
        public void StereoAutoDetect_Round4_SessionPreferFlatOnlySurvivesMetadataOnlyVrPartSwitch()
        {
            var overrides = new StereoPartOverrideState();
            // User on VR180 P1 selects ONLY "平面窗口" (SetSessionPreferFlat(true)), no manual projection/layout/packing.
            overrides.SetSessionPreferFlat(true);
            Assert.False(overrides.HasSessionProjection);
            Assert.False(overrides.HasSessionLayout);
            Assert.False(overrides.HasSessionPacking);
            Assert.True(overrides.EffectivePreferFlat);

            // Switch to P2 ("plain.mp4", VR180 known only from metadata -> auto-detect returns Default).
            overrides.BeginPartSwitch();
            var auto = StereoAutoDetectRules.Detect(
                new StereoAutoDetectInput { Filename = "plain.mp4", VideoWidth = 3840, VideoHeight = 1920 },
                new StereoAutoDetectOptions
                {
                    EnableFilenameDetection = true,
                    EnableAspectRatioHeuristic = false
                });
            Assert.Equal(StereoDetectSignalSource.Default, auto.SignalSource);

            var eff = overrides.ResolveEffective(defaultProjection: 1, defaultLayout: 1, defaultPreferFlat: false);
            Assert.Equal(1, eff.ProjectionCode);
            Assert.True(eff.PreferFlatPreview);
            Assert.False(StereoAutoDetectRules.ShouldAutoEnterPano(
                eff.ProjectionCode, eff.PreferFlatPreview, alreadyInPano: false, autoPanoEvaluated: false));
        }

        [Fact]
        public void StereoAutoDetect_Round4_OnlineMultiPartUsesPartLabelNotSharedHsbsTitle()
        {
            // Online multi-P feed: shared title "movie_HSBS", P2 partLabel "P2" (unlabeled 3840x1080 Full SBS).
            string p2Candidate = StereoAutoDetectRules.ResolveAutoDetectCandidateName(
                isMultiPart: true,
                partFilename: null,
                partLabel: "P2",
                deviceFilePath: null,
                descriptorTitle: "movie_HSBS",
                feedTitle: "movie_HSBS",
                mediaUrl: "https://cdn.example/p2.m4s");
            Assert.Equal("P2", p2Candidate);

            var overrides = new StereoPartOverrideState();
            var p2Detect = StereoAutoDetectRules.Detect(p2Candidate, 3840, 1080);
            if (p2Detect.SignalSource != StereoDetectSignalSource.Default)
                overrides.ApplyAutoDetect(p2Detect);
            var p2Packing = StereoAutoDetectRules.ResolveFlatDisplayPacking(
                stereoLayout: 1,
                overridePacking: overrides.EffectivePacking,
                enableFilenameHint: true,
                hasDistinctPartIdentity: true,
                partFilename: null,
                partLabel: "P2",
                descriptorTitle: "movie_HSBS",
                feedTitle: "movie_HSBS");
            Assert.Equal(StereoPacking.Auto, p2Packing);
            float p2Aspect = StereoAspect.Display(16f / 9f, layout: 1, packing: p2Packing, width: 3840, height: 1080);
            Assert.InRange(Math.Abs(p2Aspect - (16f / 9f)), 0f, 0.001f);

            // Online multi-P with explicit partLabel "part2_FSBS.mp4" under shared "movie_HSBS" -> Full SBS, 1.7778.
            string fsbsCandidate = StereoAutoDetectRules.ResolveAutoDetectCandidateName(
                isMultiPart: true,
                partFilename: null,
                partLabel: "part2_FSBS.mp4",
                deviceFilePath: null,
                descriptorTitle: "movie_HSBS",
                feedTitle: "movie_HSBS",
                mediaUrl: "https://cdn.example/p2.m4s");
            Assert.Equal("part2_FSBS.mp4", fsbsCandidate);
            var fsbsDetect = StereoAutoDetectRules.Detect(fsbsCandidate, 3840, 1080);
            Assert.Equal(DetectedStereoFormat.FlatSbsFull, fsbsDetect.Format);

            // Single-part online video with generic "P1" label still uses its own title "movie_HSBS" -> Half.
            string singleCandidate = StereoAutoDetectRules.ResolveAutoDetectCandidateName(
                isMultiPart: false,
                partFilename: null,
                partLabel: "P1",
                deviceFilePath: null,
                descriptorTitle: "movie_HSBS",
                feedTitle: "movie_HSBS",
                mediaUrl: "https://cdn.example/p1.m4s");
            Assert.Equal("movie_HSBS", singleCandidate);
            var singleDetect = StereoAutoDetectRules.Detect(singleCandidate, 1920, 1080);
            Assert.Equal(DetectedStereoFormat.FlatSbsHalf, singleDetect.Format);
        }

        [Fact]
        public void StereoAutoDetect_Round5_FailedPartSwitchKeepsIdentityUnsyncedUntilRetrySucceeds()
        {
            // P1 native SBS applied -> synced with P1 key.
            const string p1Key = "avm:lib1:movie:p1";
            const string p2Key = "avm:lib1:movie:p2";
            Assert.True(StereoAutoDetectRules.IsPartIdentitySynced(true, false, p1Key, p1Key));

            // SelectPart(P2): resets formatApplied=false, syncedKey="", activeKey=p2Key, pending=true.
            Assert.False(StereoAutoDetectRules.IsPartIdentitySynced(false, true, "", p2Key));

            // ResolveAndSwitchPart FAILS (network error or wrong fileId): pending becomes false,
            // BUT formatApplied is still false & syncedKey does not match p2Key -> STILL unsynced!
            bool syncedAfterFailure = StereoAutoDetectRules.IsPartIdentitySynced(
                formatAppliedToCurrentPart: false,
                isPartResolutionPending: false,
                syncedMediaKey: "",
                activeMediaKey: p2Key);
            Assert.False(syncedAfterFailure);
            Assert.False(StereoAutoDetectRules.CanPersistManualStereoOverride(false, !syncedAfterFailure));
            Assert.False(StereoAutoDetectRules.CanRedetectStereoFormat(false, !syncedAfterFailure, out _));

            // Even if formatApplied were left true from P1, mismatched key p1Key != p2Key STILL blocks writes!
            Assert.False(StereoAutoDetectRules.IsPartIdentitySynced(true, false, p1Key, p2Key));

            // Retry to P2 succeeds and applies P2's format -> syncedKey == p2Key -> synced again.
            Assert.True(StereoAutoDetectRules.IsPartIdentitySynced(true, false, p2Key, p2Key));
        }

        [Fact]
        public void StereoAutoDetect_Round5_LateOnlinePartsClearStaleSharedTitleAutoDetectWithoutTouchingManualLayers()
        {
            var overrides = new StereoPartOverrideState();

            // 1. Initial open BEFORE background parts list arrives: treated as single-part -> shared title "movie_HSBS" sets AutoPacking=Half.
            string initialCandidate = StereoAutoDetectRules.ResolveAutoDetectCandidateName(
                isMultiPart: false, partFilename: null, partLabel: null, deviceFilePath: null,
                descriptorTitle: "movie_HSBS", feedTitle: "movie_HSBS", mediaUrl: "https://cdn.example/p2.m4s");
            Assert.Equal("movie_HSBS", initialCandidate);
            overrides.ApplyAutoDetect(StereoAutoDetectRules.Detect(initialCandidate, 3840, 1080));
            Assert.Equal(StereoPacking.Half, overrides.EffectivePacking);

            // 2. Background ResolveBilibiliParts finishes with multi-part list (active online part Label = "P2"):
            // ReevaluateAutoDetectAfterPartsLoaded clears Layer 3 and re-detects using partLabel "P2".
            string lateP2Candidate = StereoAutoDetectRules.ResolveAutoDetectCandidateName(
                isMultiPart: true, partFilename: null, partLabel: "P2", deviceFilePath: null,
                descriptorTitle: "movie_HSBS", feedTitle: "movie_HSBS", mediaUrl: "https://cdn.example/p2.m4s");
            Assert.Equal("P2", lateP2Candidate);
            overrides.ClearAutoDetect();
            var lateP2Detect = StereoAutoDetectRules.Detect(lateP2Candidate, 3840, 1080);
            if (lateP2Detect.SignalSource != StereoDetectSignalSource.Default)
                overrides.ApplyAutoDetect(lateP2Detect);
            Assert.Equal(StereoPacking.Auto, overrides.EffectivePacking);

            var packingP2 = StereoAutoDetectRules.ResolveFlatDisplayPacking(
                stereoLayout: 1, overridePacking: overrides.EffectivePacking, enableFilenameHint: true,
                hasDistinctPartIdentity: true, partFilename: null, partLabel: "P2",
                descriptorTitle: "movie_HSBS", feedTitle: "movie_HSBS");
            float aspectP2 = StereoAspect.Display(16f / 9f, layout: 1, packing: packingP2, width: 3840, height: 1080);
            Assert.InRange(Math.Abs(aspectP2 - (16f / 9f)), 0f, 0.001f);

            // 3. Same late-parts arrival with active online part Label = "part2_FSBS.mp4" -> clears Half, applies Full!
            overrides.ApplyAutoDetect(StereoAutoDetectRules.Detect("movie_HSBS", 3840, 1080));
            string lateFsbsCandidate = StereoAutoDetectRules.ResolveAutoDetectCandidateName(
                isMultiPart: true, partFilename: null, partLabel: "part2_FSBS.mp4", deviceFilePath: null,
                descriptorTitle: "movie_HSBS", feedTitle: "movie_HSBS", mediaUrl: "https://cdn.example/p2.m4s");
            overrides.ClearAutoDetect();
            overrides.ApplyAutoDetect(StereoAutoDetectRules.Detect(lateFsbsCandidate, 3840, 1080));
            Assert.Equal(StereoPacking.Full, overrides.EffectivePacking);

            // 4. Clearing Layer 3 preserves Session Manual Packing (Layer 1) completely untouched.
            overrides.SetSessionPacking(StereoPacking.Half);
            overrides.ClearAutoDetect();
            Assert.Equal(StereoPacking.Half, overrides.EffectivePacking);
        }

        [Fact]
        public void StereoAutoDetect_Round6_VerifiedPartLabelRejectsUnmatchedCidAndMatchesInitialPacketParts()
        {
            var parts = new[]
            {
                new StereoAutoDetectRules.OnlinePartIdentity(cid: 1, page: 1, label: "part1_HSBS_RL.mp4"),
                new StereoAutoDetectRules.OnlinePartIdentity(cid: 2, page: 2, label: "P2")
            };

            // P1-1: Playing CID 3 while parts only contain CID 1 & 2 MUST NOT fall back to index 0 ("part1_HSBS_RL.mp4")!
            Assert.False(StereoAutoDetectRules.TryFindVerifiedPartLabel(parts, activeCid: 3, activePage: 1, out string unmatched));
            Assert.Null(unmatched);

            // P2-1: Initial descriptor already carrying desc.Parts matches CID 2 -> "P2" immediately,
            // so shared title "movie_HSBS" never generates a stale Half packing on initial open.
            Assert.True(StereoAutoDetectRules.TryFindVerifiedPartLabel(parts, activeCid: 2, activePage: 2, out string matchedP2));
            Assert.Equal("P2", matchedP2);
            string cand = StereoAutoDetectRules.ResolveAutoDetectCandidateName(
                isMultiPart: true, partFilename: null, partLabel: matchedP2, deviceFilePath: null,
                descriptorTitle: "movie_HSBS", feedTitle: "movie_HSBS", mediaUrl: "https://cdn.example/p2.m4s");
            Assert.Equal("P2", cand);
            var detect = StereoAutoDetectRules.Detect(cand, 3840, 1080);
            Assert.Equal(StereoDetectSignalSource.Default, detect.SignalSource);

            // Non-CID source (all cid == 0) still matches strictly by activePage, and rejects missing page.
            var pageOnlyParts = new[]
            {
                new StereoAutoDetectRules.OnlinePartIdentity(cid: 0, page: 1, label: "EP1_HSBS"),
                new StereoAutoDetectRules.OnlinePartIdentity(cid: 0, page: 2, label: "EP2")
            };
            Assert.True(StereoAutoDetectRules.TryFindVerifiedPartLabel(pageOnlyParts, activeCid: 0, activePage: 2, out string ep2));
            Assert.Equal("EP2", ep2);
            Assert.False(StereoAutoDetectRules.TryFindVerifiedPartLabel(pageOnlyParts, activeCid: 0, activePage: 9, out _));
        }

        [Fact]
        public void StereoAutoDetect_Round6_DescriptorMetadataFallbackPreservesVrSphereAndNativeStereo()
        {
            // P2-2: VR180 feed + default API descriptor ViewType="flat" -> MUST stay VR180 (projectionCode=1).
            StereoAutoDetectRules.ResolveDescriptorMetadataFallback(
                descriptorViewType: "flat", feedViewType: "VR180", catalogProjection: "VR180",
                descriptorStereoMode: "mono", catalogIsNativeStereo: false, catalogLayout: "mono",
                out int p180, out int l180);
            Assert.Equal(1, p180);
            Assert.Equal(0, l180);

            // VR360 feed + descriptor ViewType="flat" -> MUST stay VR360 (projectionCode=2).
            StereoAutoDetectRules.ResolveDescriptorMetadataFallback(
                descriptorViewType: "flat", feedViewType: "360", catalogProjection: "360",
                descriptorStereoMode: "mono", catalogIsNativeStereo: false, catalogLayout: "mono",
                out int p360, out int l360);
            Assert.Equal(2, p360);
            Assert.Equal(0, l360);

            // Native SBS catalog + descriptor StereoMode="mono" -> MUST stay SBS (stereoLayout=1).
            StereoAutoDetectRules.ResolveDescriptorMetadataFallback(
                descriptorViewType: "flat", feedViewType: "flat", catalogProjection: "flat",
                descriptorStereoMode: "mono", catalogIsNativeStereo: true, catalogLayout: "sbs",
                out int pFlat, out int lSbs);
            Assert.Equal(0, pFlat);
            Assert.Equal(1, lSbs);

            // Plain 2D feed + descriptor flat/mono -> revokes stale shared-title auto-detect cleanly to Flat/Mono.
            StereoAutoDetectRules.ResolveDescriptorMetadataFallback(
                descriptorViewType: "flat", feedViewType: "flat", catalogProjection: "flat",
                descriptorStereoMode: "mono", catalogIsNativeStereo: false, catalogLayout: "mono",
                out int p2d, out int l2d);
            Assert.Equal(0, p2d);
            Assert.Equal(0, l2d);

            // Round 7 P2-2: Native=true with empty catalog layout & desc="mono" defaults to SBS (layout=1), matching FlatPlayback3D.
            StereoAutoDetectRules.ResolveDescriptorMetadataFallback(
                descriptorViewType: "flat", feedViewType: "flat", catalogProjection: "flat",
                descriptorStereoMode: "mono", catalogIsNativeStereo: true, catalogLayout: "",
                out int pNat, out int lNat);
            Assert.Equal(0, pNat);
            Assert.Equal(1, lNat);

            // Round 7 P2-2: Feed="flat", catalog="360", desc="flat" preserves VR360 across initial open & late parts.
            StereoAutoDetectRules.ResolveDescriptorMetadataFallback(
                descriptorViewType: "flat", feedViewType: "flat", catalogProjection: "360",
                descriptorStereoMode: "mono", catalogIsNativeStereo: false, catalogLayout: "mono",
                out int pCat360, out int lCat360);
            Assert.Equal(2, pCat360);
            Assert.Equal(0, lCat360);

            // Round 7 P2-1: Snapshot pre-auto-detect metadata defaults so revoking stale shared-title VR360
            // restores original Flat/Mono instead of re-reading auto-mutated feed.view_type="360".
            StereoAutoDetectRules.ResolveDescriptorMetadataFallback(
                descriptorViewType: "flat", feedViewType: "flat", catalogProjection: "flat",
                descriptorStereoMode: "mono", catalogIsNativeStereo: false, catalogLayout: "mono",
                out int snapProj, out int snapLayout);
            var overrides = new StereoPartOverrideState();
            overrides.ApplyAutoDetect(StereoAutoDetectRules.Detect("movie_VR360_SBS", 3840, 1920));
            Assert.Equal(2, overrides.ResolveEffective(snapProj, snapLayout).ProjectionCode);
            // Late parts arrive with verified P2 -> ClearAutoDetect + resolve against original snapshot -> Flat/Mono!
            overrides.ClearAutoDetect();
            var revoked = overrides.ResolveEffective(snapProj, snapLayout);
            Assert.Equal(0, revoked.ProjectionCode);
            Assert.Equal(0, revoked.StereoLayout);
        }

        [Fact]
        public void StereoAutoDetect_ManualSessionEyesSwapped_FlipsBothUnmarkedAndAutoRlAndUpdatesPersisted()
        {
            // 1. Unmarked VR180 SBS video defaults to LR (EyesSwapped == false); manual RL toggle flips to true.
            var overrides = new StereoPartOverrideState();
            overrides.ApplyAutoDetect(StereoAutoDetectRules.Detect("clip_VR180_SBS.mp4", 3840, 1920));
            Assert.False(overrides.ResolveEffective().EyesSwapped);

            overrides.SetSessionEyesSwapped(true);
            var manualRl = overrides.ResolveEffective();
            Assert.True(manualRl.EyesSwapped);
            Assert.Equal(StereoDetectSignalSource.Manual, manualRl.Source);

            // 2. Auto-detected _RL video starts swapped; user can manually flip back to LR (false).
            var rlState = new StereoPartOverrideState();
            rlState.ApplyAutoDetect(StereoAutoDetectRules.Detect("clip_VR180_3dh_RL.mp4", 3840, 1920));
            Assert.True(rlState.ResolveEffective().EyesSwapped);

            rlState.SetSessionEyesSwapped(false);
            var manualLr = rlState.ResolveEffective();
            Assert.False(manualLr.EyesSwapped);
            Assert.Equal(StereoDetectSignalSource.Manual, manualLr.Source);

            // 3. When a persisted override is active, SetSessionEyesSwapped updates PersistedEyesSwapped live.
            var persistedState = new StereoPartOverrideState();
            Assert.True(StereoAutoDetectRules.TryResolveSavedOverride(
                (int)StereoAutoDetectRules.ComposeFormat(1, 1, 0), savedEyesSwapped: false,
                "clip_VR180.mp4", 3840, 1920, StereoAutoDetectOptions.Defaults, out var savedRes));
            persistedState.ApplyPersistedOverride(savedRes);
            Assert.False(persistedState.ResolveEffective().EyesSwapped);

            persistedState.SetSessionEyesSwapped(true);
            Assert.True(persistedState.ResolveEffective().EyesSwapped);
        }
    }
}
