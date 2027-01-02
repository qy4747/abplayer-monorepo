using System;
using ABPlayer;
using Xunit;

namespace PlaybackRules.Tests
{
    public sealed class ScreenCurvatureTests
    {
        [Fact]
        public void PresetsMapToExpectedAnglesAndClampOutOfRange()
        {
            Assert.Equal(0f, ScreenCurvatureRules.TargetArcDegrees(ScreenCurvaturePreset.Flat));
            Assert.Equal(26f, ScreenCurvatureRules.TargetArcDegrees(ScreenCurvaturePreset.Gentle));
            Assert.Equal(42f, ScreenCurvatureRules.TargetArcDegrees(ScreenCurvaturePreset.Cinema));
            Assert.Equal(58f, ScreenCurvatureRules.TargetArcDegrees(ScreenCurvaturePreset.Wrap));

            Assert.Equal(ScreenCurvaturePreset.Flat, ScreenCurvatureRules.ClampPreset(-5));
            Assert.Equal(ScreenCurvaturePreset.Wrap, ScreenCurvatureRules.ClampPreset(99));
            Assert.Equal(ScreenCurvaturePreset.Cinema, ScreenCurvatureRules.ClampPreset(2));
        }

        [Fact]
        public void FlatPresetAlwaysReturnsZeroRadius()
        {
            Assert.Equal(0f, ScreenCurvatureRules.ResolveFreeScreenRadius(ScreenCurvaturePreset.Flat, 2.0f, 1.5f, 0f));
            Assert.Equal(0f, ScreenCurvatureRules.ComputeSafeRadius(2.0f, 0f, 1.5f, 0f));
            Assert.Equal(0f, ScreenCurvatureRules.ComputeSafeRadius(2.0f, float.NaN, 1.5f, 0f));
        }

        [Theory]
        [InlineData(ScreenCurvaturePreset.Gentle, 1.2f, 0.7f, 0f)]
        [InlineData(ScreenCurvaturePreset.Cinema, 1.8f, 1.15f, 0f)]
        [InlineData(ScreenCurvaturePreset.Wrap, 2.4f, 1.5f, 0f)]
        [InlineData(ScreenCurvaturePreset.Wrap, 1.2f, 3.0f, 0f)]
        [InlineData(ScreenCurvaturePreset.Wrap, 2.2f, 2.5f, 0.64f)]
        [InlineData(ScreenCurvaturePreset.Cinema, 3.5f, 5.0f, 0.25f)]
        public void SafeFreeScreenRadiusKeepsEyeStrictlyInsideInscribedSphereAndWingsClear(
            ScreenCurvaturePreset preset, float arcW, float eyeForwardDist, float eyePerpSq)
        {
            float r = ScreenCurvatureRules.ResolveFreeScreenRadius(preset, arcW, eyeForwardDist, eyePerpSq);
            Assert.True(r >= ScreenCurvatureRules.MinCylinderRadius, $"Expected R >= MinCylinderRadius, got {r}");

            // Arc angle must never exceed comfort cap.
            float arcDeg = (arcW / r) * (float)(180.0 / Math.PI);
            Assert.True(arcDeg <= ScreenCurvatureRules.MaxFreeArcDegrees + 0.01f, $"Arc too large: {arcDeg} deg");

            // Meta OVROverlay inscribed sphere condition: R - ||E - C|| >= margin > 0.
            float distToCenter = (float)Math.Sqrt(eyePerpSq + (r - eyeForwardDist) * (r - eyeForwardDist));
            float expectedMargin = Math.Min(
                ScreenCurvatureRules.InscribedSphereMarginMeters,
                eyeForwardDist * ScreenCurvatureRules.InscribedSphereMarginFraction);
            Assert.True(r - distToCenter >= expectedMargin - 1e-3f,
                $"Inscribed sphere clearance violated: R={r}, ||E-C||={distToCenter}, margin={expectedMargin}");

            // Wings must stay at least MinWingEyeClearanceMeters in front of the eye.
            float halfTheta = (arcW * 0.5f) / r;
            float wingProtrusion = r * (1f - (float)Math.Cos(halfTheta));
            Assert.True(eyeForwardDist - wingProtrusion >= ScreenCurvatureRules.MinWingEyeClearanceMeters - 1e-2f,
                $"Wing too close: d={eyeForwardDist}, dz={wingProtrusion}");
        }

        [Theory]
        [InlineData(1.92f)]
        [InlineData(2.79f)]
        public void DistantGiantScreenKeepsWingsClearAndCornersClickable(float width)
        {
            const float distance = 10f, scale = 3.04f * distance / .5f;
            float w = width * scale, h = (2.232f - .6f * width) * scale;
            foreach (var preset in new[] { ScreenCurvaturePreset.Flat, ScreenCurvaturePreset.Wrap })
            {
                float radius = ScreenCurvatureRules.ResolveFreeScreenRadius(preset, w, distance, 0f);
                ScreenCurvatureRules.EvaluateCylinderSurfaceLocal(w * .499f, h * .499f, radius, out float x, out float y, out float z);
                z += distance;
                Assert.True(z >= distance * .5f);
                float len = MathF.Sqrt(x * x + y * y + z * z);
                Assert.True(ScreenCurvatureRules.TryIntersectRayCylinderScreen(
                    0f, 0f, -distance, x / len, y / len, z / len, w, h, radius, .05f, 100f, true,
                    out float nx, out float ny, out _));
                Assert.Equal(.499f, nx, 3);
                Assert.Equal(.499f, ny, 3);
            }
        }

        [Fact]
        public void FixedVenueRadiusAndManifestValidationEnforceHardwareBounds()
        {
            Assert.Equal(0f, ScreenCurvatureRules.ResolveFixedVenueRadius(0f, 4.32f));
            Assert.Equal(6.0f, ScreenCurvatureRules.ResolveFixedVenueRadius(6.0f, 4.32f), 3);

            // Very tight radius for huge screen gets clamped below 172 deg.
            float clamped = ScreenCurvatureRules.ResolveFixedVenueRadius(1.0f, 10.8f);
            float clampedArcDeg = (10.8f / clamped) * (float)(180.0 / Math.PI);
            Assert.True(clampedArcDeg <= ScreenCurvatureRules.MaxHardCylinderArcDegrees + 0.01f);

            // Manifest validation
            Assert.True(ScreenCurvatureRules.ValidateFixedScreenCurveRadius(0f, 4.32f));
            Assert.True(ScreenCurvatureRules.ValidateFixedScreenCurveRadius(6.0f, 4.32f));
            Assert.True(ScreenCurvatureRules.ValidateFixedScreenCurveRadius(12.0f, 10.8f));
            Assert.False(ScreenCurvatureRules.ValidateFixedScreenCurveRadius(-2f, 4.32f));
            Assert.False(ScreenCurvatureRules.ValidateFixedScreenCurveRadius(0.5f, 4.32f));
            Assert.False(ScreenCurvatureRules.ValidateFixedScreenCurveRadius(1.0f, 4.32f)); // > 160 deg
            Assert.False(ScreenCurvatureRules.ValidateFixedScreenCurveRadius(250f, 4.32f));
            Assert.False(ScreenCurvatureRules.ValidateFixedScreenCurveRadius(float.NaN, 4.32f));
        }

        [Fact]
        public void CylinderSurfaceAndCornerHandlePlacementAreSymmetricAndConcave()
        {
            float w = 2.0f;
            float r = 2.5f;
            ScreenCurvatureRules.EvaluateCylinderSurfaceLocal(0f, 0.25f, r, out float cx, out float cy, out float cz);
            Assert.Equal(0f, cx, 5);
            Assert.Equal(0.25f, cy, 5);
            Assert.Equal(0f, cz, 5);

            ScreenCurvatureRules.EvaluateCylinderCornerHandle(w * 0.5f, -0.5f, r, 1f, 0.05f, -0.01f,
                out float rx, out float ry, out float rz, out float ryaw);
            ScreenCurvatureRules.EvaluateCylinderCornerHandle(w * 0.5f, -0.5f, r, -1f, 0.05f, -0.01f,
                out float lx, out float ly, out float lz, out float lyaw);

            Assert.Equal(-rx, lx, 5);
            Assert.Equal(ry, ly, 5);
            Assert.Equal(rz, lz, 5);
            Assert.Equal(-ryaw, lyaw, 5);
            Assert.True(rz < -0.01f, "Concave wings must protrude toward viewer (-Z)");
            Assert.True(ryaw < 0f && lyaw > 0f, "Handles must cant inward toward viewer");
        }

        [Fact]
        public void RayCylinderIntersectionMatchesScreenSurfaceAndRejectsMisses()
        {
            float w = 2.0f, h = 1.125f, r = 2.5f;

            // Viewer at (0, 0, -1.5) looking straight at screen center (0, 0, 0)
            Assert.True(ScreenCurvatureRules.TryIntersectRayCylinderScreen(
                0f, 0f, -1.5f, 0f, 0f, 1f, w, h, r, 0.05f, 25f, true,
                out float nx, out float ny, out float t));
            Assert.Equal(0f, nx, 4);
            Assert.Equal(0f, ny, 4);
            Assert.Equal(1.5f, t, 4);

            // Aim exactly at a point on the curved right wing (arcX = +0.8m, y = +0.2m)
            ScreenCurvatureRules.EvaluateCylinderSurfaceLocal(0.8f, 0.2f, r, out float tx, out float ty, out float tz);
            float dx = tx - 0f, dy = ty - 0f, dz = tz - (-1.5f);
            float len = (float)Math.Sqrt(dx * dx + dy * dy + dz * dz);
            Assert.True(ScreenCurvatureRules.TryIntersectRayCylinderScreen(
                0f, 0f, -1.5f, dx / len, dy / len, dz / len, w, h, r, 0.05f, 25f, true,
                out nx, out ny, out t));
            Assert.Equal(0.8f / w, nx, 3);
            Assert.Equal(0.2f / h, ny, 3);
            Assert.Equal(len, t, 3);

            // Ray pointing outside width (arcX = +1.3m > 1.0m): rejected when requireBounds=true, accepted when false (swipe).
            ScreenCurvatureRules.EvaluateCylinderSurfaceLocal(1.3f, 0f, r, out float ox, out float oy, out float oz);
            float odx = ox, ody = oy, odz = oz - (-1.5f);
            float olen = (float)Math.Sqrt(odx * odx + ody * ody + odz * odz);
            Assert.False(ScreenCurvatureRules.TryIntersectRayCylinderScreen(
                0f, 0f, -1.5f, odx / olen, ody / olen, odz / olen, w, h, r, 0.05f, 25f, true,
                out _, out _, out _));
            Assert.True(ScreenCurvatureRules.TryIntersectRayCylinderScreen(
                0f, 0f, -1.5f, odx / olen, ody / olen, odz / olen, w, h, r, 0.05f, 25f, false,
                out nx, out ny, out _));
            Assert.Equal(1.3f / w, nx, 3);

            // Flat fallback (r = 0)
            Assert.True(ScreenCurvatureRules.TryIntersectRayCylinderScreen(
                0f, 0f, -1.5f, 0.2f, 0.1f, 1f, w, h, 0f, 0.05f, 25f, true,
                out nx, out ny, out _));
            Assert.Equal(0.3f / w, nx, 4);
            Assert.Equal(0.15f / h, ny, 4);
        }

        [Fact]
        public void FixedVenueFreeScreenDistanceLimitDefaultsToThreeMetersAndHonorsOverrides()
        {
            // All non-fixed environments allow the full far-horizon max distance.
            Assert.Equal(96f, ScreenCurvatureRules.ResolveMaxFreeScreenDistance(false, false, 0f, 96f));
            Assert.Equal(10f, ScreenCurvatureRules.ResolveMaxFreeScreenDistance(false, false, 0f, 10f));
            Assert.Equal(5.0f, ScreenCurvatureRules.ResolveMaxFreeScreenDistance(false, false, 0f, 5.0f), 4);
            // Fixed venues cap BOTH catalog browsing (freeScreenUnlocked=false) and unlocked free screens to wall-safe distance.
            Assert.Equal(3f, ScreenCurvatureRules.ResolveMaxFreeScreenDistance(true, false, 0f, 96f));
            Assert.Equal(3f, ScreenCurvatureRules.ResolveMaxFreeScreenDistance(true, true, 0f, 96f));
            Assert.Equal(5f, ScreenCurvatureRules.ResolveMaxFreeScreenDistance(true, true, 9f, 96f));
            Assert.Equal(3.0f, ScreenCurvatureRules.ResolveMaxFreeScreenDistance(true, false, 0f, 5.0f), 4);
            Assert.Equal(3.0f, ScreenCurvatureRules.ResolveMaxFreeScreenDistance(true, true, 0f, 5.0f), 4);
            Assert.Equal(2.4f, ScreenCurvatureRules.ResolveMaxFreeScreenDistance(true, true, 2.4f, 5.0f), 4);
            Assert.Equal(ScreenCurvatureRules.MinVenueFreeScreenMaxDistance,
                ScreenCurvatureRules.ResolveMaxFreeScreenDistance(true, true, 0.3f, 5.0f), 4);
            Assert.Equal(5.0f, ScreenCurvatureRules.ResolveMaxFreeScreenDistance(true, true, 9.0f, 5.0f), 4);
        }

        [Fact]
        public void FitFixedVenueDimensionsPreservesAspectWithinFrameBounds()
        {
            ScreenCurvatureRules.FitFixedVenueDimensions(16f / 9f, 4.32f, 2.43f, 2.0f, out float w169, out float h169);
            Assert.Equal(8.64f, w169, 3);
            Assert.Equal(4.86f, h169, 3);

            ScreenCurvatureRules.FitFixedVenueDimensions(2.39f, 4.32f, 2.43f, 1.0f, out float wScope, out float hScope);
            Assert.Equal(4.32f, wScope, 3);
            Assert.Equal(4.32f / 2.39f, hScope, 3);

            ScreenCurvatureRules.FitFixedVenueDimensions(9f / 16f, 4.32f, 2.43f, 1.0f, out float wVert, out float hVert);
            Assert.Equal(2.43f, hVert, 3);
            Assert.Equal(2.43f * (9f / 16f), wVert, 3);
        }

        [Fact]
        public void ConcentricSubtitleAndDanmakuRadiiShrinkByPullWithSafeFloor()
        {
            Assert.Equal(0f, ScreenCurvatureRules.ComputeSubtitleCurveRadius(0f, 0.1f));
            Assert.Equal(2.86f, ScreenCurvatureRules.ComputeSubtitleCurveRadius(3.0f, 0.14f), 3);
            Assert.Equal(ScreenCurvatureRules.MinCylinderRadius, ScreenCurvatureRules.ComputeSubtitleCurveRadius(0.6f, 0.2f), 3);

            Assert.Equal(0f, ScreenCurvatureRules.ComputeDanmakuOverlayCurveRadius(0f, 0.04f));
            Assert.Equal(2.96f, ScreenCurvatureRules.ComputeDanmakuOverlayCurveRadius(3.0f, 0.04f), 3);

            // Safe curved subtitle radius keeps eye strictly inside inscribed sphere even on 3D pop-out
            // and clamps arc angle below 172 deg on narrow portrait screens.
            float screenR = ScreenCurvatureRules.ResolveFreeScreenRadius(ScreenCurvaturePreset.Wrap, 1.2f, 1.5f, 0f);
            float popOutR = ScreenCurvatureRules.ComputeSafeSubtitleCurveRadius(screenR, 0.35f, 1.45f, 1.5f, 0f);
            float subEyeDist = 1.5f - 0.35f;
            float distToCenter = Math.Abs(popOutR - subEyeDist);
            float expectedMargin = Math.Min(
                ScreenCurvatureRules.InscribedSphereMarginMeters,
                subEyeDist * ScreenCurvatureRules.InscribedSphereMarginFraction);
            Assert.True(popOutR - distToCenter >= expectedMargin - 1e-3f,
                $"3D pop-out subtitle violated inscribed sphere: R={popOutR}, |R-d|={distToCenter}, margin={expectedMargin}");
            float subArcDeg = (1.45f / popOutR) * (float)(180.0 / Math.PI);
            Assert.True(subArcDeg <= ScreenCurvatureRules.MaxHardCylinderArcDegrees + 0.01f,
                $"Subtitle arc exceeded hardware limit: {subArcDeg} deg");
            Assert.Equal(0f, ScreenCurvatureRules.ComputeSafeSubtitleCurveRadius(0f, 0.35f, 1.45f, 1.5f, 0f));
        }

        [Fact]
        public void BelowScreenSubtitleAvoidsProjectedBottomChromeWithoutCollidingInFixedVenues()
        {
            // Seated fixed venue (e.g., skyline): big screen (2.43m tall), transport bar projects well below
            // at [-1.85m, -1.65m]. Subtitle stays cleanly in the gap directly under the screen without jumping onto the bar.
            float screenH = 2.43f;
            float plateHalfH = 0.09f;
            float baseY = ScreenCurvatureRules.ResolveBelowScreenSubtitleY(screenH, plateHalfH, false, 0f, 0f);
            float seatedY = ScreenCurvatureRules.ResolveBelowScreenSubtitleY(screenH, plateHalfH, true, -1.65f, -1.85f);
            Assert.Equal(baseY, seatedY, 4);
            Assert.True(seatedY - plateHalfH > -1.65f, "Subtitle must remain strictly above distant seated bar");

            // Tight seated venue where bar padding slightly encroaches on baseY (-1.504 < -1.4665),
            // but the gap between screen bottom and bar top (0.208m) still fits the 0.18m subtitle.
            float tightY = ScreenCurvatureRules.ResolveBelowScreenSubtitleY(screenH, plateHalfH, true, -1.52f, -1.70f);
            Assert.True(tightY + plateHalfH < -0.5f * screenH, "Nudged subtitle must remain below screen bottom");
            Assert.True(tightY - plateHalfH > -1.52f, "Nudged subtitle must remain above bar top");

            // Even tighter seated venue where gap above bar (0.168m) cannot fit 0.18m subtitle:
            // must drop cleanly below the bar instead of overlapping it.
            float belowTightY = ScreenCurvatureRules.ResolveBelowScreenSubtitleY(screenH, plateHalfH, true, -1.48f, -1.66f);
            Assert.True(belowTightY + plateHalfH < -1.66f, "Subtitle must drop cleanly below bar when gap is too small");

            // Free screen 16:9: PositionControllerBar hugs screen bottom ([-0.369m, -0.327m]); subtitle drops cleanly below bar.
            float freeH = 0.626f;
            float freeHalf = 0.024f;
            float freeY = ScreenCurvatureRules.ResolveBelowScreenSubtitleY(freeH, freeHalf, true, -0.327f, -0.369f);
            Assert.True(freeY + freeHalf < -0.369f, $"Free-screen subtitle must clear below drag bar, got y={freeY}");
        }

        [Fact]
        public void PicoPackingVeilWaitsForOnDevice3DReadyOnlyWhenEnteringStereoAndReleasesOnAbort()
        {
            Assert.False(ScreenCurvatureRules.IsPicoPackingVeilTargetReady(
                currentPacking: 1, targetPacking: 2, waitForOnDevice3DReady: true,
                onDevice3DOverlayActive: false, onDevice3DRequested: true));
            Assert.False(ScreenCurvatureRules.IsPicoPackingVeilTargetReady(
                currentPacking: 2, targetPacking: 2, waitForOnDevice3DReady: true,
                onDevice3DOverlayActive: false, onDevice3DRequested: true));
            Assert.True(ScreenCurvatureRules.IsPicoPackingVeilTargetReady(
                currentPacking: 2, targetPacking: 2, waitForOnDevice3DReady: true,
                onDevice3DOverlayActive: true, onDevice3DRequested: true));
            Assert.True(ScreenCurvatureRules.IsPicoPackingVeilTargetReady(
                currentPacking: 2, targetPacking: 2, waitForOnDevice3DReady: true,
                onDevice3DOverlayActive: false, onDevice3DRequested: false));
            Assert.True(ScreenCurvatureRules.IsPicoPackingVeilTargetReady(
                currentPacking: 1, targetPacking: 1, waitForOnDevice3DReady: false,
                onDevice3DOverlayActive: false, onDevice3DRequested: false));
        }

        [Fact]
        public void SubtitleScaleAndPlacementStayProportionalTo96mAndSeatedFramesStayInPicture()
        {
            float nearScale = ScreenCurvatureRules.ComputeSubtitleWorldScale(1.0f, 1.0f);
            float midScale = ScreenCurvatureRules.ComputeSubtitleWorldScale(10.0f, 1.0f);
            float giantScale = ScreenCurvatureRules.ComputeSubtitleWorldScale(50.0f, 1.0f);
            Assert.Equal(0.00105f, nearScale, 6);
            Assert.Equal(0.0105f, midScale, 6);
            Assert.Equal(0.0525f, giantScale, 6);

            Assert.False(ScreenCurvatureRules.ShouldKeepAutoStereoSubtitleInPicture(
                isStereoVideo: true, hasDepthSamples: false, seatedScreenFrame: true));
            Assert.False(ScreenCurvatureRules.ShouldKeepAutoStereoSubtitleInPicture(
                isStereoVideo: true, hasDepthSamples: false, seatedScreenFrame: false));
            Assert.True(ScreenCurvatureRules.ShouldKeepAutoStereoSubtitleInPicture(
                isStereoVideo: true, hasDepthSamples: true, seatedScreenFrame: false));
            Assert.True(ScreenCurvatureRules.ShouldKeepAutoStereoSubtitleInPicture(
                isStereoVideo: false, hasDepthSamples: false, seatedScreenFrame: false));

            // User vertical offset clamps to [-40, +40]% and shifts both Flat Y and Pano pitch cleanly.
            Assert.Equal(-40, ScreenCurvatureRules.ClampSubtitleVerticalOffsetPct(-99));
            Assert.Equal(40, ScreenCurvatureRules.ClampSubtitleVerticalOffsetPct(99));
            Assert.Equal(-0.37f, ScreenCurvatureRules.ApplyFlatSubtitleVerticalOffset(-0.37f, 1.0f, 0), 4);
            Assert.Equal(-0.27f, ScreenCurvatureRules.ApplyFlatSubtitleVerticalOffset(-0.37f, 1.0f, 10), 4);
            Assert.Equal(-0.57f, ScreenCurvatureRules.ApplyFlatSubtitleVerticalOffset(-0.37f, 1.0f, -20), 4);
            Assert.Equal(14f, ScreenCurvatureRules.ApplyPanoSubtitlePitchOffset(14f, 0), 4);
            Assert.True(ScreenCurvatureRules.ApplyPanoSubtitlePitchOffset(14f, 20) < 14f);
            Assert.True(ScreenCurvatureRules.ApplyPanoSubtitlePitchOffset(14f, -20) > 14f);

            // Close tabletop screen (0.70 m < 1.0 m default NearM) must still pull subtitle slightly in front of screen, never behind it.
            float ipadZ = ScreenCurvatureRules.ComputeSeatedStereoFallbackSubtitleZ(0.70f, 1.0f);
            Assert.True(ipadZ < 0.70f && ipadZ > 0.65f, $"Unexpected tabletop seated subtitle Z: {ipadZ}");
            float cinemaZ = ScreenCurvatureRules.ComputeSeatedStereoFallbackSubtitleZ(8.0f, 1.0f);
            Assert.True(cinemaZ < 8.0f && cinemaZ > 7.7f, $"Unexpected cinema seated subtitle Z: {cinemaZ}");
        }

        [Fact]
        public void SmoothedBelowScreenSubtitleGlidesWithBarFadeAndStaysRigidOnScreenResize()
        {
            float smoothedNorm = 0f;
            bool initialized = false;
            float screenH = 1.0f;
            float halfH = 0.04f;
            float noBarY = ScreenCurvatureRules.ResolveBelowScreenSubtitleY(screenH, halfH, false, 0f, 0f);
            float barY = ScreenCurvatureRules.ResolveBelowScreenSubtitleY(screenH, halfH, true, -0.52f, -0.59f);

            // First evaluation snaps directly to current state without sweeping from zero.
            float initialY = ScreenCurvatureRules.ResolveSmoothedBelowScreenSubtitleY(
                screenH, halfH, true, -0.52f, -0.59f, barVisualAlpha: 1f,
                ref smoothedNorm, ref initialized, dt: 1f / 90f);
            Assert.Equal(barY, initialY, 4);

            // When ChromeVisible turns false at start of fade-out, barVisualAlpha is still ~0.95: no 1-frame upward teleport.
            float startFadeOutY = ScreenCurvatureRules.ResolveSmoothedBelowScreenSubtitleY(
                screenH, halfH, true, -0.52f, -0.59f, barVisualAlpha: 0.95f,
                ref smoothedNorm, ref initialized, dt: 1f / 90f);
            Assert.True(Math.Abs(startFadeOutY - barY) < 0.005f, $"Subtitle teleported on fade start: {startFadeOutY} vs {barY}");

            // Scaling free screen out to 40 m height scales Y instantaneously with zero lag.
            float giantNoBarNorm = noBarY / screenH;
            smoothedNorm = giantNoBarNorm;
            float giantY = ScreenCurvatureRules.ResolveSmoothedBelowScreenSubtitleY(
                40.0f, 40.0f * halfH, false, 0f, 0f, barVisualAlpha: 0f,
                ref smoothedNorm, ref initialized, dt: 1f / 90f);
            Assert.Equal(giantNoBarNorm * 40.0f, giantY, 3);

            Assert.True(ScreenCurvatureRules.ShouldHideSubtitlesForModalOverlay(false, true, false, false));
            Assert.False(ScreenCurvatureRules.ShouldHideSubtitlesForModalOverlay(false, false, false, false));
        }

        [Fact]
        public void FreeScreenUnlockHidesScreenBackingAndRetractsCampAndConcertScreens()
        {
            Assert.False(ScreenCurvatureRules.ShouldHideVenueScreenBacking(freeScreenUnlocked: false, paused: false));
            Assert.True(ScreenCurvatureRules.ShouldHideVenueScreenBacking(freeScreenUnlocked: true, paused: false));
            Assert.False(ScreenCurvatureRules.ShouldHideVenueScreenBacking(freeScreenUnlocked: true, paused: true));

            Assert.True(ScreenCurvatureRules.ResolveVenueBroadcastLive(
                isStudio: false, isCamp: true, isConcert: false, isAudience: false,
                seated: true, venueActive: true, hasMedia: true, isVideoPlaying: true, hasPhoto: false));
            Assert.False(ScreenCurvatureRules.ResolveVenueBroadcastLive(
                isStudio: false, isCamp: true, isConcert: false, isAudience: false,
                seated: false, venueActive: true, hasMedia: true, isVideoPlaying: true, hasPhoto: false));

            Assert.True(ScreenCurvatureRules.ResolveVenueBroadcastLive(
                isStudio: false, isCamp: false, isConcert: true, isAudience: false,
                seated: true, venueActive: true, hasMedia: true, isVideoPlaying: true, hasPhoto: false));
            Assert.False(ScreenCurvatureRules.ResolveVenueBroadcastLive(
                isStudio: false, isCamp: false, isConcert: true, isAudience: false,
                seated: false, venueActive: true, hasMedia: true, isVideoPlaying: true, hasPhoto: false));

            Assert.True(ScreenCurvatureRules.ResolveVenueBroadcastLive(
                isStudio: true, isCamp: false, isConcert: false, isAudience: false,
                seated: false, venueActive: true, hasMedia: true, isVideoPlaying: true, hasPhoto: false));
            Assert.False(ScreenCurvatureRules.ResolveVenueBroadcastLive(
                isStudio: true, isCamp: false, isConcert: false, isAudience: false,
                seated: true, venueActive: true, hasMedia: true, isVideoPlaying: false, hasPhoto: false));
        }

        [Fact]
        public void CollapsibleScreenHousingBoundsCoverHousingWithoutClippingAdjacentWalls()
        {
            Assert.True(ScreenCurvatureRules.TryGetCollapsibleScreenHousingBounds(
                "lecture-301", out float lx0, out float ly0, out float lz0, out float lx1, out float ly1, out float lz1));
            Assert.True(lx0 <= -2.2365f && lx1 >= 2.2365f);
            Assert.True(ly0 <= 0.8495f && ly1 >= 3.4615f);
            Assert.True(lz0 <= 4.534f && lz1 >= 4.661f && lz1 < 4.662f);

            foreach (string id in new[] { "exhibit-07", "table-08" })
            {
                Assert.True(ScreenCurvatureRules.TryGetCollapsibleScreenHousingBounds(
                    id, out float x0, out float y0, out float z0, out float x1, out float y1, out float z1));
                Assert.True(x0 <= -2.2365f && x1 >= 2.2365f && x1 < 2.27f);
                Assert.True(y0 <= 0.5185f && y1 >= 3.1015f && y1 < 3.14f);
                Assert.True(z0 <= 4.024f && z1 >= 4.151f && z1 < 4.50f);
            }

            Assert.False(ScreenCurvatureRules.TryGetCollapsibleScreenHousingBounds(
                "on-air", out _, out _, out _, out _, out _, out _));

            Assert.True(ScreenCurvatureRules.TryGetCollapsibleScreenHousingBounds(
                "ktv", out float kx0, out float ky0, out float kz0, out float kx1, out float ky1, out float kz1));
            Assert.True(kx0 <= -1.636f && kx1 >= 1.636f && kx1 < 1.83f);
            Assert.True(ky0 <= 0.594f && ky1 >= 2.466f && ky1 < 2.81f);
            Assert.True(kz0 <= 3.0065f && kz1 >= 3.0815f && kz1 < 3.0915f);

            Assert.True(ScreenCurvatureRules.TryGetCollapsibleScreenHousingBounds(
                "rain-crossing", out float rx0, out float ry0, out float rz0, out float rx1, out float ry1, out float rz1));
            Assert.True(rx0 <= -5.927f && rx1 >= 5.927f);
            Assert.True(ry0 <= -0.688f && ry1 >= 6.156f);
            Assert.True(rz0 <= 10.664f && rz1 >= 11.000f && rz1 < 11.10f);

            Assert.True(ScreenCurvatureRules.TryGetCollapsibleScreenHousingBounds(
                "screening-room", out float sx0, out float sy0, out float sz0, out float sx1, out float sy1, out float sz1));
            Assert.True(sx0 <= -1.7311f && sx1 >= 1.7311f);
            Assert.True(sy0 <= 0.4671f && sy1 >= 2.4929f);
            Assert.True(sz0 <= 2.986f && sz1 >= 3.154f && sz1 < 3.40f);

            Assert.True(ScreenCurvatureRules.TryGetCollapsibleScreenHousingBounds(
                "starsea", out float ax0, out float ay0, out float az0, out float ax1, out float ay1, out float az1));
            Assert.True(ax0 <= -10.94f && ax1 >= 10.94f);
            Assert.True(ay0 <= 0.915f && ay1 >= 13.335f);
            Assert.True(az0 <= 18.824f && az1 >= 19.255f && az1 < 19.30f);

            Assert.True(ScreenCurvatureRules.TryGetCollapsibleScreenHousingBounds(
                "last-bell", out float bx0, out float by0, out float bz0, out float bx1, out float by1, out float bz1));
            Assert.True(bx0 <= -2.750f && bx1 >= 2.750f);
            Assert.True(by0 <= 0.33125f && by1 >= 3.46875f);
            Assert.True(bz0 <= 4.068f && bz1 >= 4.187f && bz1 < 4.40f);

            Assert.True(ScreenCurvatureRules.TryGetCollapsibleScreenHousingBounds(
                "danmaku-audience", out float dx0, out float dy0, out float dz0, out float dx1, out float dy1, out float dz1));
            Assert.True(dx0 <= -5.6525f && dx1 >= 5.6525f);
            Assert.True(dy0 <= 0.310f && dy1 >= 6.890f);
            Assert.True(dz0 <= 9.9925f && dz1 >= 10.262f && dz1 < 10.64f);

            Assert.False(ScreenCurvatureRules.TryGetCollapsibleScreenHousingBounds(
                "skyline", out _, out _, out _, out _, out _, out _));
            Assert.False(ScreenCurvatureRules.TryGetCollapsibleScreenHousingBounds(
                "emberlake", out _, out _, out _, out _, out _, out _));
        }

        [Fact]
        public void CreatorScreenHousingProtocolMatchesConventionsAndExcludesRoomWalls()
        {
            Assert.True(ScreenCurvatureRules.IsCollapsibleScreenHousingNodeName("ScreenHousing"));
            Assert.True(ScreenCurvatureRules.IsCollapsibleScreenHousingNodeName("screenhousing"));
            Assert.True(ScreenCurvatureRules.IsCollapsibleScreenHousingNodeName("FixedScreenHousing"));
            Assert.True(ScreenCurvatureRules.IsCollapsibleScreenHousingNodeName("ScreenBacking"));
            Assert.True(ScreenCurvatureRules.IsCollapsibleScreenHousingNodeName("ScreenFrame"));
            Assert.False(ScreenCurvatureRules.IsCollapsibleScreenHousingNodeName("FixedScreen"));
            Assert.False(ScreenCurvatureRules.IsCollapsibleScreenHousingNodeName("AudienceRow"));
            Assert.False(ScreenCurvatureRules.IsCollapsibleScreenHousingNodeName("FrontWall"));
            Assert.False(ScreenCurvatureRules.IsCollapsibleScreenHousingNodeName(""));

            // StarterGallery layout: FixedScreen at (0, 2.86, 7.30) size (8.0, 4.5);
            // Border bars at z=7.32 (+/-4.092 x, 0.515..5.205 y); Front wall at (0, 3.0, 8.0) size (14, 6, 0.2).
            Assert.True(ScreenCurvatureRules.TryComputeCreatorScreenHousingBounds(
                0f, 2.86f, 7.30f, 8.0f, 4.5f,
                out float hx0, out float hy0, out float hz0, out float hx1, out float hy1, out float hz1));
            Assert.True(ScreenCurvatureRules.IsBoundsEnclosedInScreenHousing(
                -4.092f, 0.515f, 7.3075f, 4.092f, 5.205f, 7.3325f,
                hx0, hy0, hz0, hx1, hy1, hz1));
            Assert.False(ScreenCurvatureRules.IsBoundsEnclosedInScreenHousing(
                -7.0f, 0f, 7.9f, 7.0f, 6.0f, 8.1f,
                hx0, hy0, hz0, hx1, hy1, hz1));
        }

        [Fact]
        public void DisplayedOverlayRadiusStaysLockedToActiveShapeDuringLayerHandoff()
        {
            // No handoff pending: tracks desired radius directly.
            Assert.Equal(2.8f, ScreenCurvatureRules.ResolveDisplayedOverlayRadius(2.8f, true, false, 0f), 4);
            Assert.Equal(0f, ScreenCurvatureRules.ResolveDisplayedOverlayRadius(0f, false, false, 2.8f), 4);

            // Flat Quad -> Curved Cylinder handoff: keep displayed radius flat (0) while Cylinder warms up.
            Assert.Equal(0f, ScreenCurvatureRules.ResolveDisplayedOverlayRadius(2.8f, activeIsCylinder: false, handoffPending: true, lastDisplayedRadius: 0f), 4);

            // Curved Cylinder -> Flat Quad handoff: preserve previous Cylinder radius while Quad warms up.
            Assert.Equal(2.8f, ScreenCurvatureRules.ResolveDisplayedOverlayRadius(0f, activeIsCylinder: true, handoffPending: true, lastDisplayedRadius: 2.8f), 4);

            // Curved tier upgrade (staying Cylinder while pending): follow live curved radius.
            Assert.Equal(3.2f, ScreenCurvatureRules.ResolveDisplayedOverlayRadius(3.2f, activeIsCylinder: true, handoffPending: true, lastDisplayedRadius: 2.8f), 4);
        }

        [Fact]
        public void PanelSpatialLimitsAllowFarCinemaDistancesWithIntuitiveDampedPerspective()
        {
            Assert.Equal(0.5f, ScreenCurvatureRules.ClampPanelDistance(0.1f), 4);
            Assert.Equal(15.0f, ScreenCurvatureRules.ClampPanelDistance(15.0f), 4);
            Assert.Equal(60.0f, ScreenCurvatureRules.ClampPanelDistance(60.0f), 4);
            Assert.Equal(96.0f, ScreenCurvatureRules.ClampPanelDistance(120.0f), 4);
            Assert.Equal(1.7f, ScreenCurvatureRules.ClampPanelDistance(float.NaN, fallback: 1.7f), 4);

            // Near-compact Quest baseline still has comfortable shrink room and cinema headroom.
            ScreenCurvatureRules.GetPanelScaleRange(1.15f, out float questMin, out _);
            float questMax = ScreenCurvatureRules.ComputeMaxPanelScale(1.15f);
            Assert.True(questMin < 0.58f - 0.14f);
            Assert.True(questMax > 3.5f && questMax < 5.0f);

            // Giant cinema headroom scales proportionally with distance so far screens can be huge.
            Assert.Equal(ScreenCurvatureRules.MaxPanelAngularScale,
                ScreenCurvatureRules.ComputeMaxPanelScale(1.7f) / 1.7f, 4);
            Assert.Equal(ScreenCurvatureRules.MaxPanelAngularScale,
                ScreenCurvatureRules.ComputeMaxPanelScale(50.0f) / 50.0f, 4);
            Assert.Equal(ScreenCurvatureRules.MaxPanelAngularScale,
                ScreenCurvatureRules.ComputeMaxPanelScale(96.0f) / 96.0f, 4);

            // Pulling closer strictly enlarges apparent angular size, pushing farther strictly
            // shrinks it while growing physical size across the full 0.5 m .. 96 m range.
            float picoDefaultScale = 0.58f * 1.7f / 1.15f;
            float[] testCoeffs =
            {
                ScreenCurvatureRules.ComputePanelScaleFraction(0.5f, ScreenCurvatureRules.MinPanelScale),
                ScreenCurvatureRules.ComputePanelScaleFraction(1.7f, picoDefaultScale),
                ScreenCurvatureRules.ComputePanelScaleFraction(2.0f, 1.17f),
                ScreenCurvatureRules.ComputePanelScaleFraction(1.7f, picoDefaultScale * 2.5f),
            };
            float[] distances = { 0.5f, 1.15f, 1.7f, 5.0f, 15.0f, 30.0f, 60.0f, 96.0f };
            foreach (float coeff in testCoeffs)
            {
                float prevAngular = float.PositiveInfinity;
                float prevScale = 0f;
                foreach (float d in distances)
                {
                    float scale = ScreenCurvatureRules.ComputePanelScaleAtDistance(d, coeff);
                    float angular = scale / d;
                    Assert.True(scale > prevScale,
                        $"Physical size should grow moderately with distance (coeff={coeff}, d={d}, scale={scale}, prev={prevScale})");
                    Assert.True(angular < prevAngular,
                        $"Apparent angular size must decrease as distance grows (coeff={coeff}, d={d}, angular={angular}, prev={prevAngular})");
                    prevScale = scale;
                    prevAngular = angular;

                    // Round-trip fraction stays stable so pushing far and pulling back never drifts.
                    float roundTrip = ScreenCurvatureRules.ComputePanelScaleFraction(d, scale);
                    Assert.Equal(coeff, roundTrip, 4);
                }
            }

            // Symmetric exponential depth drag: pushing +25 cm and pulling -25 cm cancels cleanly
            // at both near and far distances instead of slamming from 50 m down to 0.5 m.
            foreach (float startDist in new[] { 1.7f, 10.0f, 25.0f })
            {
                float pushed = ScreenCurvatureRules.ComputeExponentialDragDistance(startDist, 0.25f, 4.5f, 0.5f, 96.0f);
                Assert.True(pushed > startDist * 2.5f && pushed < 96.0f);
                float pulledBack = ScreenCurvatureRules.ComputeExponentialDragDistance(pushed, -0.25f, 4.5f, 0.5f, 96.0f);
                Assert.Equal(startDist, pulledBack, 3);
            }
            Assert.Equal(96.0f, ScreenCurvatureRules.ComputeExponentialDragDistance(40.0f, 0.25f, 4.5f, 0.5f, 96.0f), 4);
            float rapidPullFromFar = ScreenCurvatureRules.ComputeExponentialDragDistance(50.0f, -0.20f, 4.5f, 0.5f, 96.0f);
            Assert.True(rapidPullFromFar > 15.0f && rapidPullFromFar < 25.0f);

            // Thumbstick push/pull is likewise symmetric across distances.
            float stickOut = ScreenCurvatureRules.ComputeExponentialThumbstickDistance(1.7f, 1f, 1.32f, 1.5f, 0.5f, 96.0f);
            float stickBack = ScreenCurvatureRules.ComputeExponentialThumbstickDistance(stickOut, -1f, 1.32f, 1.5f, 0.5f, 96.0f);
            Assert.Equal(1.7f, stickBack, 3);
        }

        [Fact]
        public void FarPopupPlacementPullsPopupToReadableDistanceOnlyBeyondThreshold()
        {
            Assert.False(ScreenCurvatureRules.ResolveFarPopupPlacement(1.65f, 0.58f, out float dNear, out float sNear));
            Assert.Equal(1.65f, dNear, 4);
            Assert.Equal(0.58f, sNear, 4);

            Assert.False(ScreenCurvatureRules.ResolveFarPopupPlacement(
                ScreenCurvatureRules.FarPopupDistanceThreshold, 1.2f, out _, out _));

            Assert.True(ScreenCurvatureRules.ResolveFarPopupPlacement(12f, 2.5f, out float dFar, out float sFar));
            Assert.Equal(ScreenCurvatureRules.FarPopupEyeDistance, dFar, 4);
            Assert.Equal(ScreenCurvatureRules.FarPopupScale, sFar, 4);

            Assert.True(ScreenCurvatureRules.ResolveFarPopupPlacement(96f, 200f, out float dHorizon, out float sHorizon));
            Assert.Equal(ScreenCurvatureRules.FarPopupEyeDistance, dHorizon, 4);
            Assert.Equal(ScreenCurvatureRules.FarPopupScale, sHorizon, 4);
        }

        [Fact]
        public void PicoFlatSurfaceRankPreservesPortraitOrientationAndPixelBudget()
        {
            void AssertSurface(int eyeW, int eyeH, bool allow8K, int tier, int expectedRank, int expectedW, int expectedH)
            {
                int rank = ScreenCurvatureRules.ResolvePicoFlatSourceRank(eyeW, eyeH, allow8K);
                Assert.Equal(expectedRank, rank);
                ScreenCurvatureRules.ResolvePicoFlatSurfaceDimensions(
                    rank, tier, 7680, 2160, 3840, 3840, 1080, out int w, out int h);
                Assert.Equal(expectedW, w);
                Assert.Equal(expectedH, h);
            }

            // Landscape <=1080p and square <=1080p converge to 3840x1080 (4.15M px).
            AssertSurface(0, 0, true, 0, ScreenCurvatureRules.PicoFlatRankLandscape1080, 3840, 1080);
            AssertSurface(1920, 1080, true, 0, ScreenCurvatureRules.PicoFlatRankLandscape1080, 3840, 1080);
            AssertSurface(1920, 1088, true, 0, ScreenCurvatureRules.PicoFlatRankLandscape1080, 3840, 1080);
            AssertSurface(2048, 1080, true, 0, ScreenCurvatureRules.PicoFlatRankLandscape1080, 3840, 1080);
            AssertSurface(1080, 1080, true, 0, ScreenCurvatureRules.PicoFlatRankLandscape1080, 3840, 1080);

            // Landscape 1440p / 4K stay at 7680x2160 (16.59M px) with fallback tiers.
            AssertSurface(2560, 1440, true, 0, ScreenCurvatureRules.PicoFlatRankLandscape4K, 7680, 2160);
            AssertSurface(3840, 2160, true, 0, ScreenCurvatureRules.PicoFlatRankLandscape4K, 7680, 2160);
            AssertSurface(4096, 2160, true, 0, ScreenCurvatureRules.PicoFlatRankLandscape4K, 7680, 2160);
            AssertSurface(3840, 2160, true, 1, ScreenCurvatureRules.PicoFlatRankLandscape4K, 5120, 2160);
            AssertSurface(3840, 2160, true, 2, ScreenCurvatureRules.PicoFlatRankLandscape4K, 3840, 2160);

            // Portrait <=1080p converges to 2160x1920 (4.15M px, 1:1 per eye 1080x1920).
            AssertSurface(1080, 1920, true, 0, ScreenCurvatureRules.PicoFlatRankPortrait1080, 2160, 1920);
            AssertSurface(720, 1280, true, 0, ScreenCurvatureRules.PicoFlatRankPortrait1080, 2160, 1920);
            AssertSurface(1088, 1920, true, 0, ScreenCurvatureRules.PicoFlatRankPortrait1080, 2160, 1920);
            AssertSurface(1080, 1350, true, 0, ScreenCurvatureRules.PicoFlatRankPortrait1080, 2160, 1920);

            // Portrait 4K (2160x3840) stays at 4320x3840 (16.59M px, 1:1 per eye) instead of 7680x4320 (8K).
            AssertSurface(2160, 3840, true, 0, ScreenCurvatureRules.PicoFlatRankPortrait4K, 4320, 3840);
            AssertSurface(2160, 4096, true, 0, ScreenCurvatureRules.PicoFlatRankPortrait4K, 4320, 3840);
            AssertSurface(1440, 2560, true, 0, ScreenCurvatureRules.PicoFlatRankPortrait4K, 4320, 3840);
            AssertSurface(2160, 3840, true, 1, ScreenCurvatureRules.PicoFlatRankPortrait4K, 2880, 2560);
            AssertSurface(2160, 3840, true, 2, ScreenCurvatureRules.PicoFlatRankPortrait4K, 2160, 1920);

            // True 8K (>4096 long edge or >2160 short edge) uses 7680x4320 when allowed and downgrades cleanly.
            AssertSurface(7680, 4320, true, 0, ScreenCurvatureRules.PicoFlatRankUhd8K, 7680, 4320);
            AssertSurface(7680, 4320, false, 0, ScreenCurvatureRules.PicoFlatRankLandscape4K, 7680, 2160);
            AssertSurface(4320, 7680, true, 0, ScreenCurvatureRules.PicoFlatRankUhd8K, 7680, 4320);
            AssertSurface(4320, 7680, false, 0, ScreenCurvatureRules.PicoFlatRankPortrait4K, 4320, 3840);
        }

        [Fact]
        public void PicoMono2StereoDownscaled4K60Matches1440pSwapchainLosslessly()
        {
            // 4K 60fps Mono2Stereo downscales SBS source to 5120x1440 (2560x1440/eye) -> exact 5120x1440 swapchain.
            ScreenCurvatureRules.ResolvePicoMono2StereoEffectiveEyeDimensions(
                3840, 2160, 59.93f, mono2StereoActive: true, out int effW, out int effH, out bool downscaled);
            Assert.True(downscaled);
            Assert.Equal(2560, effW);
            Assert.Equal(1440, effH);
            int rank60 = ScreenCurvatureRules.ResolvePicoFlatSourceRank(effW, effH, allow8K: true, match1440Exact: downscaled);
            Assert.Equal(ScreenCurvatureRules.PicoFlatRankLandscape1440, rank60);
            ScreenCurvatureRules.ResolvePicoFlatSurfaceDimensions(rank60, 0, 7680, 2160, 3840, 3840, 1080, out int sw, out int sh);
            Assert.Equal(5120, sw);
            Assert.Equal(1440, sh);

            // Portrait 4K 60fps Mono2Stereo downscales to 1440x2560/eye -> exact 2880x2560 swapchain.
            ScreenCurvatureRules.ResolvePicoMono2StereoEffectiveEyeDimensions(
                2160, 3840, 60f, mono2StereoActive: true, out effW, out effH, out downscaled);
            Assert.True(downscaled);
            Assert.Equal(1440, effW);
            Assert.Equal(2560, effH);
            int rankP60 = ScreenCurvatureRules.ResolvePicoFlatSourceRank(effW, effH, allow8K: true, match1440Exact: downscaled);
            Assert.Equal(ScreenCurvatureRules.PicoFlatRankPortrait1440, rankP60);
            ScreenCurvatureRules.ResolvePicoFlatSurfaceDimensions(rankP60, 0, 7680, 2160, 3840, 3840, 1080, out sw, out sh);
            Assert.Equal(2880, sw);
            Assert.Equal(2560, sh);

            // 4K 24fps or 2D (mono2StereoActive=false) stays lossless at full 4K rank.
            ScreenCurvatureRules.ResolvePicoMono2StereoEffectiveEyeDimensions(
                3840, 2160, 24f, mono2StereoActive: true, out effW, out effH, out downscaled);
            Assert.False(downscaled);
            Assert.Equal(3840, effW);
            Assert.Equal(2160, effH);
            Assert.Equal(ScreenCurvatureRules.PicoFlatRankLandscape4K,
                ScreenCurvatureRules.ResolvePicoFlatSourceRank(effW, effH, allow8K: true, match1440Exact: downscaled));

            ScreenCurvatureRules.ResolvePicoMono2StereoEffectiveEyeDimensions(
                3840, 2160, 60f, mono2StereoActive: false, out effW, out effH, out downscaled);
            Assert.False(downscaled);
            Assert.Equal(ScreenCurvatureRules.PicoFlatRankLandscape4K,
                ScreenCurvatureRules.ResolvePicoFlatSourceRank(effW, effH, allow8K: true, match1440Exact: downscaled));
        }

        [Fact]
        public void ControllerDragVideoAlphaPreservesEarlyZInVirtualEnvironments()
        {
            Assert.Equal(1f, ScreenCurvatureRules.ResolveControllerDragVideoAlpha(false, 0.9f, false, false), 4);
            Assert.Equal(0.9f, ScreenCurvatureRules.ResolveControllerDragVideoAlpha(true, 0.9f, false, false), 4);
            Assert.Equal(1f, ScreenCurvatureRules.ResolveControllerDragVideoAlpha(true, 0.9f, true, false), 4);
            Assert.Equal(0.9f, ScreenCurvatureRules.ResolveControllerDragVideoAlpha(true, 0.9f, true, true), 4);
        }

        [Fact]
        public void SnapshotBlitScaleOffsetExtractsSingleEyeWithSeamInset()
        {
            ScreenCurvatureRules.ResolveSnapshotBlitScaleOffset(0, 1280, 360, out float sx, out float sy, out float ox, out float oy);
            Assert.Equal(1f, sx, 4); Assert.Equal(1f, sy, 4); Assert.Equal(0f, ox, 4); Assert.Equal(0f, oy, 4);

            ScreenCurvatureRules.ResolveSnapshotBlitScaleOffset(1, 1280, 360, out sx, out sy, out ox, out oy);
            Assert.True(ox > 0f && ox + sx < 0.5f && sy == 1f && oy == 0f);

            ScreenCurvatureRules.ResolveSnapshotBlitScaleOffset(2, 1280, 720, out sx, out sy, out ox, out oy);
            Assert.True(sx == 1f && ox == 0f && oy > 0.5f && oy + sy < 1f);
        }

        [Fact]
        public void LegacyPlasterMatteToggleAppliesOnlyWithoutHideScreenHousing()
        {
            Assert.True(ScreenCurvatureRules.ShouldToggleLegacyPlasterMatte(
                hasPlasterProperty: true, plasterKeywordEnabled: true, shaderSupportsHideScreenHousing: false));
            Assert.False(ScreenCurvatureRules.ShouldToggleLegacyPlasterMatte(
                hasPlasterProperty: true, plasterKeywordEnabled: false, shaderSupportsHideScreenHousing: false));
            Assert.False(ScreenCurvatureRules.ShouldToggleLegacyPlasterMatte(
                hasPlasterProperty: false, plasterKeywordEnabled: true, shaderSupportsHideScreenHousing: false));
            Assert.False(ScreenCurvatureRules.ShouldToggleLegacyPlasterMatte(
                hasPlasterProperty: true, plasterKeywordEnabled: true, shaderSupportsHideScreenHousing: true));
        }

        [Fact]
        public void LegacyHousingMeshTriangleFilterDropsOnlyFullyEnclosedTrianglesAndHonorsBaseVertex()
        {
            // Uses LastBell's exact screen-housing envelope (-2.755..2.755, 0.325..3.475, 4.060..4.195).
            Assert.True(ScreenCurvatureRules.TryGetCollapsibleScreenHousingBounds(
                "last-bell", out float minX, out float minY, out float minZ,
                out float maxX, out float maxY, out float maxZ));

            float[] verts =
            {
                // Offset slot 0 (padding to verify baseVertex = 1)
                0f, 0f, 0f,
                // Triangle 0 (indices 0,1,2 + baseVertex 1): inside screen board
                -2.70f, 0.381f, 4.068f,
                 2.70f, 0.381f, 4.068f,
                 2.70f, 3.419f, 4.068f,
                // Triangle 1 (indices 3,4,5 + baseVertex 1): rooftop floor spanning far outside
                -8.00f, 0.000f, 0.000f,
                 8.00f, 0.000f, 0.000f,
                 0.00f, 0.000f, 8.000f,
                // Triangle 2 (indices 6,7,8 + baseVertex 1): post side straddling boundary (kept)
                 0.00f, 0.000f, 4.150f,
                 0.00f, 0.450f, 4.150f,
                 0.06f, 0.450f, 4.150f,
            };
            int[] indices = { 0, 1, 2, 3, 4, 5, 6, 7, 8 };

            int[] filtered = ScreenCurvatureRules.FilterTrianglesOutsideHousingBounds(
                verts, indices, baseVertex: 1,
                minX, minY, minZ, maxX, maxY, maxZ,
                out int removed);

            Assert.Equal(1, removed);
            Assert.NotNull(filtered);
            Assert.Equal(new[] { 3, 4, 5, 6, 7, 8 }, filtered);

            // Submeshes with zero triangles inside housing return null (skip GPU upload).
            int[] untouched = ScreenCurvatureRules.FilterTrianglesOutsideHousingBounds(
                verts, new[] { 3, 4, 5 }, baseVertex: 1,
                minX, minY, minZ, maxX, maxY, maxZ,
                out int removedNone);
            Assert.Equal(0, removedNone);
            Assert.Null(untouched);
        }
    }
}
