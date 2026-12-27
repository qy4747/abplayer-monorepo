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
            Assert.Equal(5.0f, ScreenCurvatureRules.ResolveMaxFreeScreenDistance(false, false, 0f, 5.0f), 4);
            Assert.Equal(5.0f, ScreenCurvatureRules.ResolveMaxFreeScreenDistance(true, false, 0f, 5.0f), 4);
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

            foreach (string id in new[] { "exhibit-07", "table-08", "on-air" })
            {
                Assert.True(ScreenCurvatureRules.TryGetCollapsibleScreenHousingBounds(
                    id, out float x0, out float y0, out float z0, out float x1, out float y1, out float z1));
                Assert.True(x0 <= -2.2365f && x1 >= 2.2365f && x1 < 2.27f);
                Assert.True(y0 <= 0.5185f && y1 >= 3.1015f && y1 < 3.14f);
                Assert.True(z0 <= 4.024f && z1 >= 4.151f && z1 < 4.50f);
            }

            Assert.True(ScreenCurvatureRules.TryGetCollapsibleScreenHousingBounds(
                "rain-crossing", out float rx0, out float ry0, out float rz0, out float rx1, out float ry1, out float rz1));
            Assert.True(rx0 <= -5.927f && rx1 >= 5.927f);
            Assert.True(ry0 <= -0.688f && ry1 >= 6.156f);
            Assert.True(rz0 <= 10.664f && rz1 >= 11.000f && rz1 < 11.10f);

            Assert.False(ScreenCurvatureRules.TryGetCollapsibleScreenHousingBounds(
                "screening-room", out _, out _, out _, out _, out _, out _));
            Assert.False(ScreenCurvatureRules.TryGetCollapsibleScreenHousingBounds(
                "skyline", out _, out _, out _, out _, out _, out _));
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
    }
}
