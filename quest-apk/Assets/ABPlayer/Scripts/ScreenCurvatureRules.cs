using System;

namespace ABPlayer
{
    public enum ScreenCurvaturePreset
    {
        Flat = 0,
        Gentle = 1,
        Cinema = 2,
        Wrap = 3,
    }

    /// <summary>
    /// Pure geometric and policy rules for curved free screens, fixed curved venues,
    /// and fixed-venue free-screen unlocking. Kept UnityEngine-free so unit tests
    /// validate every invariant directly in PlaybackRules.Tests.
    /// </summary>
    public static class ScreenCurvatureRules
    {
        public const float GentleArcDegrees = 26f;
        public const float CinemaArcDegrees = 42f;
        public const float WrapArcDegrees = 58f;

        public const float MaxFreeArcDegrees = 72f;
        // Strictly below Meta OVROverlay Cylinder's 180-degree hardware limit.
        public const float MaxHardCylinderArcDegrees = 172f;
        // Upper bound for fixed curved venue manifest validation (leaves headroom for ultrawide fit).
        public const float MaxManifestArcDegrees = 160f;

        public const float MinCylinderRadius = 0.55f;
        public const float MaxCylinderRadius = 200f;
        public const float MinManifestCurveRadius = 0.8f;

        public const float InscribedSphereMarginMeters = 0.35f;
        public const float InscribedSphereMarginFraction = 0.35f;
        public const float MinWingEyeClearanceMeters = 0.32f;

        public const float DefaultVenueFreeScreenMaxDistance = 3.0f;
        public const float MinVenueFreeScreenMaxDistance = 1.2f;
        public const float MaxVenueFreeScreenMaxDistance = 5.0f;

        public const float MinPanelDistance = 0.5f;
        public const float MaxPanelDistance = 96.0f;
        public const float MinPanelScale = 0.24f;
        public const float NearReferencePanelScale = 0.8f;
        public const float PerspectiveGrowthExponent = 0.55f;
        public const float MaxPanelAngularScale = 3.5f;
        public const float MaxPanelScaleFraction = 5.0f;

        const float Deg2Rad = (float)(Math.PI / 180.0);
        const float Rad2Deg = (float)(180.0 / Math.PI);

        public static string PresetLabel(ScreenCurvaturePreset preset) => preset switch
        {
            ScreenCurvaturePreset.Gentle => "柔和",
            ScreenCurvaturePreset.Cinema => "影院",
            ScreenCurvaturePreset.Wrap => "环绕",
            _ => "直屏",
        };

        public static float TargetArcDegrees(ScreenCurvaturePreset preset) => preset switch
        {
            ScreenCurvaturePreset.Gentle => GentleArcDegrees,
            ScreenCurvaturePreset.Cinema => CinemaArcDegrees,
            ScreenCurvaturePreset.Wrap => WrapArcDegrees,
            _ => 0f,
        };

        public static float TargetArcRadians(ScreenCurvaturePreset preset) =>
            TargetArcDegrees(preset) * Deg2Rad;

        public static ScreenCurvaturePreset ClampPreset(int raw)
        {
            if (raw <= (int)ScreenCurvaturePreset.Flat) return ScreenCurvaturePreset.Flat;
            if (raw >= (int)ScreenCurvaturePreset.Wrap) return ScreenCurvaturePreset.Wrap;
            return (ScreenCurvaturePreset)raw;
        }

        /// <summary>
        /// Computes a safe concave cylinder radius for a free screen so that:
        /// 1) Total arc angle stays within comfort and hardware limits (&lt; 180 deg).
        /// 2) The viewer eye stays strictly inside the cylinder's inscribed sphere
        ///    (avoiding Meta OVROverlay Cylinder compositor fade-out).
        /// 3) Curved screen wings never poke closer than MinWingEyeClearanceMeters to the eye.
        /// Returns 0 when flat (desiredRadius &lt;= 0 or non-finite).
        /// </summary>
        public static float ComputeSafeRadius(
            float arcWidth,
            float desiredRadius,
            float eyeForwardDist,
            float eyePerpDistSq,
            float maxArcDegrees = MaxFreeArcDegrees)
        {
            if (!float.IsFinite(desiredRadius) || desiredRadius <= 0f ||
                !float.IsFinite(arcWidth) || arcWidth <= 0.05f)
                return 0f;

            float maxArcRad = Clamp(maxArcDegrees, 5f, MaxHardCylinderArcDegrees) * Deg2Rad;
            float minRadius = Math.Max(MinCylinderRadius, arcWidth / maxArcRad);
            // A very wide free screen may need a gentler curve than the authored radius limit.
            float radius = Clamp(desiredRadius, minRadius, MaxCylinderRadius);

            if (float.IsFinite(eyeForwardDist) && eyeForwardDist > 0.15f)
            {
                float perpSq = float.IsFinite(eyePerpDistSq) && eyePerpDistSq > 0f ? eyePerpDistSq : 0f;

                // Inscribed sphere guard: require R - ||E - C|| >= margin, where
                // ||E - C||^2 = perpSq + (R - d)^2. Solving algebraically gives:
                //   2 * R * (d - margin) >= d^2 + perpSq - margin^2.
                float margin = Math.Min(InscribedSphereMarginMeters, eyeForwardDist * InscribedSphereMarginFraction);
                float denom = 2f * (eyeForwardDist - margin);
                if (denom > 1e-4f)
                {
                    float distSq = eyeForwardDist * eyeForwardDist + perpSq;
                    float sphereMinR = (distSq - margin * margin) / denom;
                    if (sphereMinR > radius) radius = sphereMinR;
                }

                // Wing-in-face guard: wing protrusion dz = R * (1 - cos(W / (2R))) <= d - clearance.
                float maxWingProtrusion = Math.Min(eyeForwardDist * .5f, eyeForwardDist - MinWingEyeClearanceMeters);
                if (maxWingProtrusion > 0.02f)
                {
                    float halfW = arcWidth * 0.5f;
                    // For small angles dz ~= halfW^2 / (2R) -> R >= halfW^2 / (2 * maxWingProtrusion).
                    float approxWingR = (halfW * halfW) / (2f * maxWingProtrusion);
                    if (approxWingR > radius) radius = approxWingR;
                    // Refine once if exact cosine still exceeds limit.
                    float halfTheta = halfW / radius;
                    float exactDz = radius * (1f - (float)Math.Cos(halfTheta));
                    if (exactDz > maxWingProtrusion && exactDz > 1e-4f)
                        radius *= exactDz / maxWingProtrusion;
                }
                else
                {
                    // Viewer is extremely close to the screen: flatten smoothly to prevent face clipping.
                    float gentleR = arcWidth / (18f * Deg2Rad);
                    if (gentleR > radius) radius = gentleR;
                }
            }

            return radius;
        }

        public static float ResolveFreeScreenRadius(
            ScreenCurvaturePreset preset,
            float arcWidth,
            float eyeForwardDist,
            float eyePerpDistSq)
        {
            float targetRad = TargetArcRadians(preset);
            if (targetRad <= 1e-4f || !float.IsFinite(arcWidth) || arcWidth <= 0.05f)
                return 0f;
            float desired = arcWidth / targetRad;
            return ComputeSafeRadius(arcWidth, desired, eyeForwardDist, eyePerpDistSq, MaxFreeArcDegrees);
        }

        /// <summary>
        /// Resolves a fixed curved venue's physical cylinder radius while enforcing
        /// hardware arc-angle safety (&lt; 172 deg). Returns 0 for flat fixed venues.
        /// </summary>
        public static float ResolveFixedVenueRadius(float venueCurveRadius, float arcWidth)
        {
            if (!float.IsFinite(venueCurveRadius) || venueCurveRadius <= 0f)
                return 0f;
            float hardMin = float.IsFinite(arcWidth) && arcWidth > 0.05f
                ? Math.Max(MinCylinderRadius, arcWidth / (MaxHardCylinderArcDegrees * Deg2Rad))
                : MinCylinderRadius;
            return Clamp(venueCurveRadius, hardMin, MaxCylinderRadius);
        }

        public static bool ValidateFixedScreenCurveRadius(float curveRadius, float arcWidth)
        {
            if (!float.IsFinite(curveRadius)) return false;
            if (curveRadius == 0f) return true;
            if (curveRadius < MinManifestCurveRadius || curveRadius > MaxCylinderRadius) return false;
            if (!float.IsFinite(arcWidth) || arcWidth <= 0.05f) return false;
            float arcDeg = (arcWidth / curveRadius) * Rad2Deg;
            return arcDeg > 0f && arcDeg <= MaxManifestArcDegrees;
        }

        /// <summary>
        /// During an asynchronous Quad &lt;-&gt; Cylinder compositor layer handoff, keeps the
        /// displayed geometry/hole radius locked to the currently visible layer's shape until
        /// the replacement layer swaps its first frame and promotes.
        /// </summary>
        public static float ResolveDisplayedOverlayRadius(
            float desiredRadius,
            bool activeIsCylinder,
            bool handoffPending,
            float lastDisplayedRadius)
        {
            float safeDesired = float.IsFinite(desiredRadius) && desiredRadius > 0f ? desiredRadius : 0f;
            if (!handoffPending) return safeDesired;
            if (!activeIsCylinder) return 0f;
            if (safeDesired > 0f) return safeDesired;
            return float.IsFinite(lastDisplayedRadius) && lastDisplayedRadius > 0f ? lastDisplayedRadius : 0f;
        }

        /// <summary>
        /// Evaluates a point on the screen cylinder relative to the screen apex (0, 0, 0),
        /// where +Z points away from viewer and -Z curves toward the viewer.
        /// </summary>
        public static void EvaluateCylinderSurfaceLocal(
            float arcX, float y, float radius,
            out float x, out float outY, out float z)
        {
            outY = y;
            if (!float.IsFinite(radius) || radius <= 0f)
            {
                x = arcX;
                z = 0f;
                return;
            }
            float theta = arcX / radius;
            x = radius * (float)Math.Sin(theta);
            z = radius * ((float)Math.Cos(theta) - 1f);
        }

        /// <summary>
        /// Places a corner resize handle flush on the curved screen wing edge.
        /// </summary>
        public static void EvaluateCylinderCornerHandle(
            float halfArcWidth, float y, float radius, float sideSign, float insetAlongArc, float zExtra,
            out float x, out float outY, out float z, out float yawDegrees)
        {
            float sign = sideSign >= 0f ? 1f : -1f;
            float arcX = sign * Math.Max(0f, halfArcWidth - insetAlongArc);
            EvaluateCylinderSurfaceLocal(arcX, y, radius, out x, out outY, out z);
            z += zExtra;
            if (!float.IsFinite(radius) || radius <= 0f)
            {
                yawDegrees = 0f;
                return;
            }
            // Tangent plane at angle theta rotates by -theta around +Y so the handle faces the cylinder center.
            yawDegrees = -(arcX / radius) * Rad2Deg;
        }

        /// <summary>
        /// Intersects a ray in unscaled screen-apex local space (+Z away from viewer, screen center at origin,
        /// cylinder center at (0, 0, -R)) with either a flat screen (radius &lt;= 0) or concave cylinder screen.
        /// Outputs normalized screen coordinates localNormX in [-0.5, 0.5] along arc width and localNormY in [-0.5, 0.5] along height.
        /// </summary>
        public static bool TryIntersectRayCylinderScreen(
            float roX, float roY, float roZ,
            float rdX, float rdY, float rdZ,
            float arcWidth, float height, float radius,
            float minT, float maxT, bool requireBounds,
            out float localNormX, out float localNormY, out float hitT)
        {
            localNormX = 0f;
            localNormY = 0f;
            hitT = 0f;
            if (arcWidth <= 1e-4f || height <= 1e-4f) return false;

            if (!float.IsFinite(radius) || radius <= 0f)
            {
                if (Math.Abs(rdZ) < 1e-5f) return false;
                float t = -roZ / rdZ;
                if (t <= minT || t > maxT) return false;
                float hx = roX + rdX * t;
                float hy = roY + rdY * t;
                float nx = hx / arcWidth;
                float ny = hy / height;
                if (requireBounds && (Math.Abs(nx) > 0.5f || Math.Abs(ny) > 0.5f))
                    return false;
                localNormX = nx;
                localNormY = ny;
                hitT = t;
                return true;
            }

            // Shift origin into cylinder-centered coordinates (center at (0, 0, -R)).
            float ox = roX;
            float oz = roZ + radius;
            float a = rdX * rdX + rdZ * rdZ;
            if (a < 1e-8f) return false;
            float b = 2f * (ox * rdX + oz * rdZ);
            float c = ox * ox + oz * oz - radius * radius;
            float disc = b * b - 4f * a * c;
            if (disc < 0f) return false;

            float sqrtDisc = (float)Math.Sqrt(disc);
            float inv2a = 0.5f / a;
            float t0 = (-b - sqrtDisc) * inv2a;
            float t1 = (-b + sqrtDisc) * inv2a;

            // Check nearest positive intersection first; for viewers inside the cylinder, t0 < 0 and t1 hits the front wall.
            for (int pass = 0; pass < 2; pass++)
            {
                float t = pass == 0 ? t0 : t1;
                if (t <= minT || t > maxT) continue;
                float px = ox + rdX * t;
                float pz = oz + rdZ * t;
                // Must lie on the front hemisphere facing the viewer (pz > 0, i.e., |theta| < 90 deg).
                if (pz <= 1e-4f) continue;

                float theta = (float)Math.Atan2(px, pz);
                float arcX = theta * radius;
                float py = roY + rdY * t;
                float nx = arcX / arcWidth;
                float ny = py / height;
                if (requireBounds && (Math.Abs(nx) > 0.5f || Math.Abs(ny) > 0.5f))
                    continue;
                localNormX = nx;
                localNormY = ny;
                hitT = t;
                return true;
            }

            return false;
        }

        public static void FitFixedVenueDimensions(
            float aspect, float baseWidth, float baseHeight, float venueScale,
            out float outArcWidth, out float outHeight)
        {
            if (!float.IsFinite(aspect) || aspect <= 0f) aspect = 16f / 9f;
            float scale = float.IsFinite(venueScale) && venueScale > 0f ? venueScale : 1f;
            outHeight = Math.Min(baseHeight, baseWidth / aspect) * scale;
            outArcWidth = outHeight * aspect;
        }

        /// <summary>
        /// Computes the maximum allowed free-screen distance from the viewer.
        /// Any fixed venue (catalog browsing or unlocked free screen) caps distance to the venue's
        /// safe indoor limit (default 3.0m, up to 5.0m) so panels never punch behind front walls;
        /// all non-fixed environments allow the full far-horizon distance.
        /// </summary>
        public static float ResolveMaxFreeScreenDistance(
            bool inFixedVenue, bool freeScreenUnlocked, float venueConfiguredMaxDist, float defaultGlobalMaxDist)
        {
            if (!inFixedVenue)
                return defaultGlobalMaxDist;
            float configured = float.IsFinite(venueConfiguredMaxDist) && venueConfiguredMaxDist > 0f
                ? venueConfiguredMaxDist
                : DefaultVenueFreeScreenMaxDistance;
            return Clamp(configured, MinVenueFreeScreenMaxDistance, Math.Min(MaxVenueFreeScreenMaxDistance, defaultGlobalMaxDist));
        }

        /// <summary>
        /// Unified intuitive panel distance clamp and damped-perspective scaling (scale ∝ d^0.55)
        /// shared across catalog browsing and floating media playback out to the render-safe 96 m
        /// horizon. Pulling closer always increases apparent angular size, pushing farther always
        /// decreases it naturally while growing physical size enough to keep handles usable, and
        /// corner resizing allows full-FOV cinema screens (MaxPanelAngularScale * d) at any distance.
        /// </summary>
        public static float ClampPanelDistance(
            float distance, float maxDistance = MaxPanelDistance, float fallback = 1.15f)
        {
            float safeMax = float.IsFinite(maxDistance) ? maxDistance : MaxPanelDistance;
            float hi = Clamp(safeMax, MinPanelDistance, MaxPanelDistance);
            float safeDist = float.IsFinite(distance) ? distance : fallback;
            return Clamp(safeDist, MinPanelDistance, hi);
        }

        public static void GetPanelScaleRange(float distance, out float minScale, out float referenceScale)
        {
            float clamped = ClampPanelDistance(distance);
            float growth = (float)Math.Pow(clamped / MinPanelDistance, PerspectiveGrowthExponent);
            minScale = MinPanelScale * growth;
            referenceScale = NearReferencePanelScale * growth;
        }

        public static float ComputeMaxPanelScale(float distance)
        {
            float clamped = ClampPanelDistance(distance);
            return MaxPanelAngularScale * clamped;
        }

        public static float ComputePanelScaleFraction(float distance, float scale)
        {
            float clampedDist = ClampPanelDistance(distance);
            GetPanelScaleRange(clampedDist, out float min, out _);
            float max = ComputeMaxPanelScale(clampedDist);
            float safeScale = float.IsFinite(scale) ? scale : min;
            float clampedScale = Clamp(safeScale, min, max);
            return clampedScale / (float)Math.Pow(clampedDist, PerspectiveGrowthExponent);
        }

        public static float ComputePanelScaleAtDistance(float distance, float fraction)
        {
            float clampedDist = ClampPanelDistance(distance);
            GetPanelScaleRange(clampedDist, out float min, out _);
            float max = ComputeMaxPanelScale(clampedDist);
            float safeCoeff = float.IsFinite(fraction) && fraction > 0f ? fraction : 0f;
            float target = safeCoeff * (float)Math.Pow(clampedDist, PerspectiveGrowthExponent);
            return Clamp(target, min, max);
        }

        /// <summary>
        /// Symmetric multiplicative depth step for hand push/pull so moving +X cm and -X cm
        /// always cancels cleanly at both 1 m and 60 m without collapsing back to MinDistance.
        /// </summary>
        public static float ComputeExponentialDragDistance(
            float currentDist, float handDeltaZ, float depthRate, float minDist, float maxDist)
        {
            float lo = float.IsFinite(minDist) && minDist > 0.05f ? minDist : MinPanelDistance;
            float hi = float.IsFinite(maxDist) && maxDist >= lo ? maxDist : MaxPanelDistance;
            float safeDist = float.IsFinite(currentDist) ? Clamp(currentDist, lo, hi) : lo;
            if (!float.IsFinite(handDeltaZ) || !float.IsFinite(depthRate) || depthRate <= 0f)
                return safeDist;
            float exponent = Clamp(handDeltaZ * depthRate, -2.5f, 2.5f);
            return Clamp(safeDist * (float)Math.Exp(exponent), lo, hi);
        }

        public static float ComputeExponentialThumbstickDistance(
            float currentDist, float stickInput, float logSpeed, float dt, float minDist, float maxDist)
        {
            float lo = float.IsFinite(minDist) && minDist > 0.05f ? minDist : MinPanelDistance;
            float hi = float.IsFinite(maxDist) && maxDist >= lo ? maxDist : MaxPanelDistance;
            float safeDist = float.IsFinite(currentDist) ? Clamp(currentDist, lo, hi) : lo;
            if (!float.IsFinite(stickInput) || !float.IsFinite(logSpeed) || !float.IsFinite(dt) || logSpeed <= 0f || dt <= 0f)
                return safeDist;
            float exponent = Clamp(stickInput * logSpeed * dt, -2.5f, 2.5f);
            return Clamp(safeDist * (float)Math.Exp(exponent), lo, hi);
        }

        public static float ComputeSubtitleCurveRadius(float screenCurveRadius, float depthPull)
        {
            if (!float.IsFinite(screenCurveRadius) || screenCurveRadius <= 0f)
                return 0f;
            float pull = float.IsFinite(depthPull) && depthPull > 0f ? depthPull : 0f;
            return Math.Max(MinCylinderRadius, screenCurveRadius - pull);
        }

        /// <summary>
        /// Computes a compositor-safe cylinder radius for a curved subtitle overlay pulled forward
        /// by <paramref name="depthPull"/> meters, keeping the arc angle under 172 deg and the eye
        /// strictly inside the cylinder's inscribed sphere even during 3D stereo pop-out.
        /// </summary>
        public static float ComputeSafeSubtitleCurveRadius(
            float screenCurveRadius,
            float depthPull,
            float subtitleArcWidth,
            float eyeForwardDist,
            float eyePerpDistSq)
        {
            float concentric = ComputeSubtitleCurveRadius(screenCurveRadius, depthPull);
            if (concentric <= 0f) return 0f;
            float pull = float.IsFinite(depthPull) && depthPull > 0f ? depthPull : 0f;
            float subEyeDist = float.IsFinite(eyeForwardDist) ? eyeForwardDist - pull : eyeForwardDist;
            if (!float.IsFinite(subtitleArcWidth) || subtitleArcWidth <= 0.05f)
                return concentric;
            return ComputeSafeRadius(subtitleArcWidth, concentric, subEyeDist, eyePerpDistSq, MaxHardCylinderArcDegrees);
        }

        /// <summary>
        /// Computes the concentric cylinder radius for floating overlay danmaku pulled forward from a curved screen.
        /// </summary>
        public static float ComputeDanmakuOverlayCurveRadius(float screenCurveRadius, float pullMeters)
        {
            if (!float.IsFinite(screenCurveRadius) || screenCurveRadius <= 0f)
                return 0f;
            float pull = float.IsFinite(pullMeters) && pullMeters > 0f ? pullMeters : 0f;
            return Math.Max(MinCylinderRadius, screenCurveRadius - pull);
        }

        /// <summary>
        /// Resolves the vertical center offset (along screen.up from screen.position) for a below-screen
        /// subtitle band while avoiding any visible bottom control bar projected onto the subtitle plane.
        /// Prefers the unobstructed gap directly beneath the screen (preventing collisions with distant
        /// fixed-venue transport bars), nudges into the gap if tight, and drops cleanly below the bar
        /// only when the gap cannot fit the subtitle (e.g., free-screen drag bar).
        /// </summary>
        public static float ResolveBelowScreenSubtitleY(
            float screenH,
            float plateHalfH,
            bool hasBar,
            float barTopY,
            float barBottomY)
        {
            float safeH = float.IsFinite(screenH) && screenH > 0.05f ? screenH : 1f;
            float safeHalf = float.IsFinite(plateHalfH) && plateHalfH > 0f ? plateHalfH : 0.03f;
            float screenBottomY = -0.5f * safeH;
            float defaultGap = Math.Max(0.035f, safeH * 0.045f);
            float baseY = screenBottomY - defaultGap - safeHalf;

            if (!hasBar || !float.IsFinite(barTopY) || !float.IsFinite(barBottomY))
                return baseY;

            if (barTopY < barBottomY)
            {
                float tmp = barTopY;
                barTopY = barBottomY;
                barBottomY = tmp;
            }

            float barPad = Math.Max(0.018f, safeH * 0.022f);
            float forbidTop = barTopY + barPad;
            float forbidBottom = barBottomY - barPad;

            if (baseY - safeHalf >= forbidTop || baseY + safeHalf <= forbidBottom)
                return baseY;

            float minScreenGap = Math.Max(0.015f, safeH * 0.018f);
            float upperLimit = screenBottomY - minScreenGap;
            if (upperLimit - forbidTop >= 2f * safeHalf)
                return 0.5f * (upperLimit + forbidTop);

            float belowBarY = forbidBottom - safeHalf;
            float minAllowedY = screenBottomY - safeH * 0.55f - safeHalf;
            return Math.Max(belowBarY, minAllowedY);
        }

        /// <summary>
        /// Determines whether PICO's screen-aperture packing veil has reached its target state and can begin
        /// settling/fading out. When entering on-device 3D (e.g. B3110 Mono2Stereo), waits for both the
        /// compositor packing swap AND native 3D ready acknowledgement (unless 3D was aborted).
        /// </summary>
        public static bool IsPicoPackingVeilTargetReady(
            int currentPacking,
            int targetPacking,
            bool waitForOnDevice3DReady,
            bool onDevice3DOverlayActive,
            bool onDevice3DRequested)
        {
            if (currentPacking != targetPacking)
                return false;
            if (waitForOnDevice3DReady && !onDevice3DOverlayActive && onDevice3DRequested)
                return false;
            return true;
        }

        /// <summary>
        /// Computes proportional world-space scale for the 1440x260 subtitle canvas across near (0.6 m)
        /// and giant (out to 96 m) free/fixed screens so angular legibility stays constant without
        /// hitting legacy 2.1 m screen-height ceilings.
        /// </summary>
        public static float ComputeSubtitleWorldScale(float screenH, float venueScale)
        {
            float safeVenue = float.IsFinite(venueScale) && venueScale > 0.05f ? venueScale : 1f;
            float safeH = float.IsFinite(screenH) && screenH > 0.05f ? screenH : 1f;
            float minScale = 0.00045f * safeVenue;
            float maxScale = Math.Max(0.0022f * safeVenue, 0.12f);
            return Clamp(safeH * 0.00105f, minScale, maxScale);
        }

        /// <summary>
        /// Returns whether Auto stereo subtitle placement should keep subtitles inside the video picture.
        /// Without per-cue depth tracks, stereo subtitles fall back to the below-screen band so they
        /// never collide with burned-in subtitles; users can still pick Overlay or fine-tune height.
        /// </summary>
        public static bool ShouldKeepAutoStereoSubtitleInPicture(
            bool isStereoVideo,
            bool hasDepthSamples,
            bool seatedScreenFrame) =>
            !isStereoVideo || hasDepthSamples;

        public const int SubtitleVerticalOffsetMinPct = -40;
        public const int SubtitleVerticalOffsetMaxPct = 40;

        public static int ClampSubtitleVerticalOffsetPct(int pct) =>
            pct < SubtitleVerticalOffsetMinPct ? SubtitleVerticalOffsetMinPct :
            (pct > SubtitleVerticalOffsetMaxPct ? SubtitleVerticalOffsetMaxPct : pct);

        public static float ApplyFlatSubtitleVerticalOffset(float baseY, float screenH, int offsetPct)
        {
            float safeH = float.IsFinite(screenH) && screenH > 0.05f ? screenH : 1f;
            float safeBase = float.IsFinite(baseY) ? baseY : 0f;
            int clampedPct = ClampSubtitleVerticalOffsetPct(offsetPct);
            float shifted = safeBase + safeH * (clampedPct * 0.01f);
            return Clamp(shifted, -safeH * 1.15f, safeH * 0.60f);
        }

        public static float ApplyPanoSubtitlePitchOffset(float basePitchDeg, int offsetPct)
        {
            float safeBase = float.IsFinite(basePitchDeg) ? basePitchDeg : 14f;
            int clampedPct = ClampSubtitleVerticalOffsetPct(offsetPct);
            return Clamp(safeBase - clampedPct * 0.45f, -55f, 45f);
        }

        /// <summary>
        /// Computes a comfortable shallow foreground Z plane (in meters from viewer) for seated stereo
        /// screens when precomputed per-cue depth frames are unavailable, handling close tabletop screens
        /// (&lt; 1 m) without pushing the subtitle behind the screen plane.
        /// </summary>
        public static float ComputeSeatedStereoFallbackSubtitleZ(float screenM, float nearM)
        {
            float safeScreen = float.IsFinite(screenM) && screenM > 0.35f ? screenM : 2f;
            float safeNear = float.IsFinite(nearM) && nearM > 0.35f ? nearM : 1f;
            float pull = Clamp(safeScreen * 0.022f, 0.014f, 0.28f);
            float effectiveNear = Math.Max(0.35f, Math.Min(safeNear, safeScreen * 0.96f));
            return Math.Max(effectiveNear, safeScreen - pull);
        }

        /// <summary>
        /// Smoothly resolves below-screen subtitle Y in screen-local normalized coordinates (y / screenH)
        /// so dragging/resizing/pushing the screen out to 96 m maintains zero-lag rigid attachment, while
        /// toolbar fade-in/fade-out glides smoothly with bar alpha instead of teleporting in 1 frame.
        /// </summary>
        public static float ResolveSmoothedBelowScreenSubtitleY(
            float screenH,
            float plateHalfH,
            bool hasProjectedBar,
            float barTopY,
            float barBottomY,
            float barVisualAlpha,
            ref float smoothedYNorm,
            ref bool hasSmoothedYNorm,
            float dt)
        {
            float safeH = float.IsFinite(screenH) && screenH > 0.05f ? screenH : 1f;
            float noBarY = ResolveBelowScreenSubtitleY(safeH, plateHalfH, false, 0f, 0f);
            float withBarY = hasProjectedBar
                ? ResolveBelowScreenSubtitleY(safeH, plateHalfH, true, barTopY, barBottomY)
                : noBarY;
            float a = Clamp(float.IsFinite(barVisualAlpha) ? barVisualAlpha : 0f, 0f, 1f);
            float smoothA = a * a * (3f - 2f * a);
            float targetY = noBarY + (withBarY - noBarY) * smoothA;
            float targetNorm = targetY / safeH;

            if (!hasSmoothedYNorm || !float.IsFinite(smoothedYNorm))
            {
                smoothedYNorm = targetNorm;
                hasSmoothedYNorm = true;
            }
            else
            {
                float step = float.IsFinite(dt) && dt > 0f
                    ? (1f - (float)Math.Exp(-18.0 * Math.Min(dt, 0.1f)))
                    : 1f;
                smoothedYNorm += (targetNorm - smoothedYNorm) * step;
                if (Math.Abs(targetNorm - smoothedYNorm) < 1e-4f)
                    smoothedYNorm = targetNorm;
            }

            return smoothedYNorm * safeH;
        }

        /// <summary>
        /// Returns whether live video subtitles should hide while a large screen-occluding modal panel
        /// covers the playback view (leaving subtitles visible for non-modal toolbar popovers like Subtitle/Tone).
        /// </summary>
        public static bool ShouldHideSubtitlesForModalOverlay(
            bool catalogDrawerOpen,
            bool environmentPopupOpen,
            bool loungeMusicPopupOpen,
            bool photoOrComicViewing) =>
            catalogDrawerOpen || environmentPopupOpen || loungeMusicPopupOpen || photoOrComicViewing;

        /// <summary>
        /// Returns whether a fixed venue should hide its built-in screen backing / housing
        /// when the user unlocks the floating free screen.
        /// </summary>
        public static bool ShouldHideVenueScreenBacking(bool freeScreenUnlocked, bool paused) =>
            freeScreenUnlocked && !paused;

        /// <summary>
        /// Returns whether the main floating UI panel (catalog grid + chrome) should render in the
        /// Underlay stack with eye-buffer ZTest LEqual so virtual-environment foreground scenery
        /// (window mullions, sofas, walls) occludes distant enlarged panels naturally.
        /// Popups and cursors always remain in Overlay so controls stay reachable.
        /// </summary>
        public const float FarPopupDistanceThreshold = 4.5f;
        public const float FarPopupEyeDistance = 1.85f;
        public const float FarPopupScale = 0.85f;

        /// <summary>
        /// Keeps floating popups (environment picker, format settings, rescue button) comfortably
        /// readable in front of the viewer when the main free screen has been pushed far away (> 4.5 m).
        /// </summary>
        public static bool ResolveFarPopupPlacement(
            float anchorDistance,
            float uiScale,
            out float popupDistance,
            out float popupScale)
        {
            if (float.IsFinite(anchorDistance) && anchorDistance > FarPopupDistanceThreshold)
            {
                popupDistance = FarPopupEyeDistance;
                popupScale = FarPopupScale;
                return true;
            }
            popupDistance = float.IsFinite(anchorDistance) && anchorDistance > 0f ? anchorDistance : FarPopupEyeDistance;
            popupScale = float.IsFinite(uiScale) && uiScale > 0.2f ? uiScale : 1f;
            return false;
        }

        /// <summary>
        /// Resolves _BroadcastLive for venues whose shader uses it to lower a projection screen (camp),
        /// black out an idle stage plate (concert), or toggle live studio tally/meters (studio).
        /// Retracts camp/concert screen mattes when the user unlocks the free screen.
        /// </summary>
        public static bool ResolveVenueBroadcastLive(
            bool isStudio,
            bool isCamp,
            bool isConcert,
            bool isAudience,
            bool seated,
            bool venueActive,
            bool hasMedia,
            bool isVideoPlaying,
            bool hasPhoto)
        {
            if (isStudio)
                return venueActive && ((hasMedia && isVideoPlaying) || hasPhoto);
            if (isCamp)
                return seated;
            if (isConcert)
                return seated && hasMedia;
            if (isAudience)
                return venueActive && hasMedia;
            return false;
        }

        /// <summary>
        /// Object-space AABB enclosing the baked ScreenHousing geometry (black aperture, box and frame)
        /// for built-in fixed venues that have complete background wall/street geometry behind it.
        /// </summary>
        public static bool TryGetCollapsibleScreenHousingBounds(
            string venueId,
            out float minX, out float minY, out float minZ,
            out float maxX, out float maxY, out float maxZ)
        {
            switch (venueId)
            {
                case "exhibit-07":
                case "table-08":
                    minX = -2.240f; minY = 0.515f; minZ = 4.020f;
                    maxX = 2.240f; maxY = 3.105f; maxZ = 4.155f;
                    return true;
                case "ktv":
                    // Encloses Television Idle (z=3.012) and the dark metal TV bezel (z=[3.0065,3.0815]),
                    // staying strictly ahead of the brass wall trim (z>=3.0915) and fabric wall (z=3.110).
                    minX = -1.642f; minY = 0.588f; minZ = 3.000f;
                    maxX = 1.642f; maxY = 2.472f; maxZ = 3.088f;
                    return true;
                case "rain-crossing":
                    minX = -5.935f; minY = -0.695f; minZ = 10.660f;
                    maxX = 5.935f; maxY = 6.165f; maxZ = 11.005f;
                    return true;
                case "lecture-301":
                    // Includes the attached bottom status-LED box (y=[0.8495,0.8805]) while staying
                    // strictly in front of the slatted maple wall (front face z=4.662).
                    minX = -2.240f; minY = 0.848f; minZ = 4.530f;
                    maxX = 2.240f; maxY = 3.465f; maxZ = 4.6615f;
                    return true;
                case "screening-room":
                    // Stretch frame, passive projection surface and black velvet masking border around (0,1.48,2.99),
                    // ahead of the Ash front wall (z=3.40).
                    minX = -1.735f; minY = 0.463f; minZ = 2.982f;
                    maxX = 1.735f; maxY = 2.497f; maxZ = 3.158f;
                    return true;
                case "starsea":
                    // Stage idle LED quad (z=18.824) and black LED cabinet box (x=[-10.94,10.94], y=[0.915,13.335], z=[18.845,19.255]),
                    // revealing the closed arena bowl behind z=19.255.
                    minX = -10.950f; minY = 0.910f; minZ = 18.820f;
                    maxX = 10.950f; maxY = 13.340f; maxZ = 19.260f;
                    return true;
                case "last-bell":
                    // Rooftop projection board and dark steel frame behind Centre (0,1.90,4.05).
                    minX = -2.755f; minY = 0.325f; minZ = 4.060f;
                    maxX = 2.755f; maxY = 3.475f; maxZ = 4.195f;
                    return true;
                case "danmaku-audience":
                    // Auditorium stretch frame, passive projection fabric and velvet masking border around (0,3.60,10.0),
                    // ahead of the Ash front wall (z=10.64).
                    minX = -5.660f; minY = 0.305f; minZ = 9.985f;
                    maxX = 5.660f; maxY = 6.895f; maxZ = 10.270f;
                    return true;
                default:
                    minX = minY = minZ = maxX = maxY = maxZ = 0f;
                    return false;
            }
        }

        /// <summary>
        /// Recognizes conventional child/sibling GameObject names used by official and creator
        /// fixed-screen venues for collapsible screen frames, bezels and black backings.
        /// Never matches "FixedScreen" itself or "AudienceRow".
        /// </summary>
        public static bool IsCollapsibleScreenHousingNodeName(string nodeName)
        {
            if (string.IsNullOrWhiteSpace(nodeName))
                return false;
            string trimmed = nodeName.Trim();
            return trimmed.Equals("ScreenHousing", StringComparison.OrdinalIgnoreCase) ||
                   trimmed.Equals("FixedScreenHousing", StringComparison.OrdinalIgnoreCase) ||
                   trimmed.Equals("ScreenBacking", StringComparison.OrdinalIgnoreCase) ||
                   trimmed.Equals("FixedScreenBacking", StringComparison.OrdinalIgnoreCase) ||
                   trimmed.Equals("ScreenFrame", StringComparison.OrdinalIgnoreCase) ||
                   trimmed.Equals("FixedScreenFrame", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Computes a tight venue-local housing AABB around a creator scene's authored FixedScreen quad
        /// for shader injection (_ScreenHousingMin/_ScreenHousingMax) and enclosed backing-plate detection.
        /// </summary>
        public static bool TryComputeCreatorScreenHousingBounds(
            float centerX, float centerY, float centerZ,
            float width, float height,
            out float minX, out float minY, out float minZ,
            out float maxX, out float maxY, out float maxZ)
        {
            if (!float.IsFinite(centerX) || !float.IsFinite(centerY) || !float.IsFinite(centerZ) ||
                !float.IsFinite(width) || !float.IsFinite(height) ||
                width <= 0.1f || height <= 0.1f)
            {
                minX = minY = minZ = maxX = maxY = maxZ = 0f;
                return false;
            }

            float padX = Math.Max(0.08f, width * 0.04f);
            float padY = Math.Max(0.08f, height * 0.04f);
            float frontPad = 0.03f;
            float backPad = Clamp(width * 0.045f, 0.08f, 0.45f);
            minX = centerX - 0.5f * width - padX;
            maxX = centerX + 0.5f * width + padX;
            minY = centerY - 0.5f * height - padY;
            maxY = centerY + 0.5f * height + padY;
            minZ = centerZ - frontPad;
            maxZ = centerZ + backPad;
            return true;
        }

        /// <summary>
        /// Returns true when a static mesh's venue-local AABB fits completely inside the collapsible
        /// screen-housing envelope (e.g. a dedicated black backing quad or 4-bar bezel around FixedScreen,
        /// excluding full-room walls/floors/ceilings that extend beyond the housing box).
        /// </summary>
        public static bool IsBoundsEnclosedInScreenHousing(
            float bMinX, float bMinY, float bMinZ,
            float bMaxX, float bMaxY, float bMaxZ,
            float hMinX, float hMinY, float hMinZ,
            float hMaxX, float hMaxY, float hMaxZ)
        {
            if (!float.IsFinite(bMinX) || !float.IsFinite(bMinY) || !float.IsFinite(bMinZ) ||
                !float.IsFinite(bMaxX) || !float.IsFinite(bMaxY) || !float.IsFinite(bMaxZ) ||
                bMaxX < bMinX || bMaxY < bMinY || bMaxZ < bMinZ)
                return false;

            return bMinX >= hMinX && bMaxX <= hMaxX &&
                   bMinY >= hMinY && bMaxY <= hMaxY &&
                   bMinZ >= hMinZ && bMaxZ <= hMaxZ;
        }

        /// <summary>
        /// Returns true when a legacy creator venue material uses the local PLASTER projection-surface
        /// keyword (_Plaster) to black out the fixed screen area on the wall/curtain and has not yet
        /// adopted _HideScreenHousing.
        /// </summary>
        public static bool ShouldToggleLegacyPlasterMatte(
            bool hasPlasterProperty,
            bool plasterKeywordEnabled,
            bool shaderSupportsHideScreenHousing) =>
            hasPlasterProperty && plasterKeywordEnabled && !shaderSupportsHideScreenHousing;

        /// <summary>
        /// Returns true when all three vertices of a triangle lie inside the collapsible screen-housing AABB.
        /// Matches the vertex-shader housing collapse predicate for legacy pre-42f4e5f official .abscene packs
        /// (such as LastBell and DanmakuAudience) whose shaders do not read _HideScreenHousing.
        /// </summary>
        public static bool IsTriangleEnclosedInScreenHousing(
            float x0, float y0, float z0,
            float x1, float y1, float z1,
            float x2, float y2, float z2,
            float hMinX, float hMinY, float hMinZ,
            float hMaxX, float hMaxY, float hMaxZ) =>
            x0 >= hMinX && x0 <= hMaxX && y0 >= hMinY && y0 <= hMaxY && z0 >= hMinZ && z0 <= hMaxZ &&
            x1 >= hMinX && x1 <= hMaxX && y1 >= hMinY && y1 <= hMaxY && z1 >= hMinZ && z1 <= hMaxZ &&
            x2 >= hMinX && x2 <= hMaxX && y2 >= hMinY && y2 <= hMaxY && z2 >= hMinZ && z2 <= hMaxZ;

        /// <summary>
        /// Filters out triangles completely enclosed in the screen-housing AABB.
        /// Returns null when no triangle is removed so untouched submeshes require no GPU upload.
        /// </summary>
        public static int[] FilterTrianglesOutsideHousingBounds(
            float[] vertexXyz,
            int[] indices,
            int baseVertex,
            float hMinX, float hMinY, float hMinZ,
            float hMaxX, float hMaxY, float hMaxZ,
            out int removedTriangleCount)
        {
            removedTriangleCount = 0;
            if (vertexXyz == null || indices == null || indices.Length < 3 || vertexXyz.Length < 3)
                return null;
            int vertexCount = vertexXyz.Length / 3;
            int triCount = indices.Length / 3;
            bool[] drop = null;
            for (int t = 0; t < triCount; t++)
            {
                int o = t * 3;
                int v0 = indices[o] + baseVertex;
                int v1 = indices[o + 1] + baseVertex;
                int v2 = indices[o + 2] + baseVertex;
                if ((uint)v0 >= (uint)vertexCount || (uint)v1 >= (uint)vertexCount || (uint)v2 >= (uint)vertexCount)
                    continue;
                int p0 = v0 * 3, p1 = v1 * 3, p2 = v2 * 3;
                if (IsTriangleEnclosedInScreenHousing(
                        vertexXyz[p0], vertexXyz[p0 + 1], vertexXyz[p0 + 2],
                        vertexXyz[p1], vertexXyz[p1 + 1], vertexXyz[p1 + 2],
                        vertexXyz[p2], vertexXyz[p2 + 1], vertexXyz[p2 + 2],
                        hMinX, hMinY, hMinZ, hMaxX, hMaxY, hMaxZ))
                {
                    drop ??= new bool[triCount];
                    drop[t] = true;
                    removedTriangleCount++;
                }
            }
            if (removedTriangleCount == 0)
                return null;

            int[] kept = new int[(triCount - removedTriangleCount) * 3];
            int cursor = 0;
            for (int t = 0; t < triCount; t++)
            {
                if (drop[t]) continue;
                int o = t * 3;
                kept[cursor++] = indices[o];
                kept[cursor++] = indices[o + 1];
                kept[cursor++] = indices[o + 2];
            }
            return kept;
        }

        public const int PicoFlatRankLandscape1080 = 0;
        public const int PicoFlatRankLandscape4K = 1;
        public const int PicoFlatRankUhd8K = 2;
        public const int PicoFlatRankPortrait1080 = 3;
        public const int PicoFlatRankPortrait4K = 4;
        public const int PicoFlatRankLandscape1440 = 5;
        public const int PicoFlatRankPortrait1440 = 6;

        /// <summary>
        /// Computes the effective per-eye output dimensions when B3110 native Mono2Stereo
        /// downscales &gt;30fps streams with short side &gt;1440p (matching PicoMono2StereoPipeline.resolveDecodePlan).
        /// </summary>
        public static void ResolvePicoMono2StereoEffectiveEyeDimensions(
            int sourceEyeWidth, int sourceEyeHeight, float frameRate,
            bool mono2StereoActive,
            out int effectiveEyeWidth, out int effectiveEyeHeight, out bool downscaledTo1440)
        {
            effectiveEyeWidth = sourceEyeWidth;
            effectiveEyeHeight = sourceEyeHeight;
            downscaledTo1440 = false;
            if (!mono2StereoActive || sourceEyeWidth <= 0 || sourceEyeHeight <= 0)
                return;
            if (sourceEyeWidth > 4096 || sourceEyeHeight > 4096 || (long)sourceEyeWidth * sourceEyeHeight >= 16_777_216L)
                return;
            int shortSide = Math.Min(sourceEyeWidth, sourceEyeHeight);
            if (float.IsFinite(frameRate) && frameRate > 30f && shortSide > 1440)
            {
                float scale = 1440f / shortSide;
                effectiveEyeWidth = Math.Max(2, (int)Math.Round(sourceEyeWidth * scale, MidpointRounding.AwayFromZero) & ~1);
                effectiveEyeHeight = Math.Max(2, (int)Math.Round(sourceEyeHeight * scale, MidpointRounding.AwayFromZero) & ~1);
                downscaledTo1440 = effectiveEyeWidth < sourceEyeWidth || effectiveEyeHeight < sourceEyeHeight;
            }
        }

        /// <summary>
        /// Resolves the PICO flat-overlay surface rank from single-eye source dimensions,
        /// preserving portrait/landscape orientation so portrait 1080p (1080x1920) converges
        /// to 2160x1920 (4.15M px, 1:1 per eye) and portrait 4K (2160x3840) stays at 4320x3840
        /// (16.59M px, 1:1 per eye) instead of escalating to 7680x4320 (8K).
        /// </summary>
        public static int ResolvePicoFlatSourceRank(int eyeWidth, int eyeHeight, bool allow8K) =>
            ResolvePicoFlatSourceRank(eyeWidth, eyeHeight, allow8K, match1440Exact: false);

        public static int ResolvePicoFlatSourceRank(int eyeWidth, int eyeHeight, bool allow8K, bool match1440Exact)
        {
            if (eyeWidth <= 0 || eyeHeight <= 0)
                return PicoFlatRankLandscape1080;
            if (eyeHeight > eyeWidth)
            {
                if (allow8K && (eyeWidth > 2160 || eyeHeight > 4096))
                    return PicoFlatRankUhd8K;
                if (eyeWidth <= 1152 && eyeHeight <= 2048)
                    return PicoFlatRankPortrait1080;
                if (match1440Exact && eyeWidth <= 1440 && eyeHeight <= 2560)
                    return PicoFlatRankPortrait1440;
                return PicoFlatRankPortrait4K;
            }
            if (allow8K && (eyeHeight > 2160 || eyeWidth > 4096))
                return PicoFlatRankUhd8K;
            if (eyeWidth <= 2048 && eyeHeight <= 1152)
                return PicoFlatRankLandscape1080;
            if (match1440Exact && eyeWidth <= 2560 && eyeHeight <= 1440)
                return PicoFlatRankLandscape1440;
            return PicoFlatRankLandscape4K;
        }

        /// <summary>
        /// Resolves the PICO flat-overlay full SBS buffer dimensions for a given rank and fallback tier.
        /// </summary>
        public static void ResolvePicoFlatSurfaceDimensions(
            int sourceRank, int fallbackTier,
            int landscape4KWidth, int landscape4KHeight, int landscapeFallbackWidth,
            int landscape1080Width, int landscape1080Height,
            out int width, out int height)
        {
            if (sourceRank == PicoFlatRankUhd8K && fallbackTier <= 0)
            {
                width = landscape4KWidth;
                height = 4320;
                return;
            }
            if (sourceRank == PicoFlatRankPortrait1080)
            {
                width = 2160;
                height = 1920;
                return;
            }
            if (sourceRank == PicoFlatRankPortrait1440)
            {
                if (fallbackTier <= 0)
                {
                    width = 2880;
                    height = 2560;
                }
                else
                {
                    width = 2160;
                    height = 1920;
                }
                return;
            }
            if (sourceRank == PicoFlatRankPortrait4K)
            {
                if (fallbackTier <= 0)
                {
                    width = 4320;
                    height = 3840;
                }
                else if (fallbackTier == 1)
                {
                    width = 2880;
                    height = 2560;
                }
                else
                {
                    width = 2160;
                    height = 1920;
                }
                return;
            }
            if (sourceRank == PicoFlatRankLandscape1440)
            {
                if (fallbackTier <= 0)
                {
                    width = 5120;
                    height = 1440;
                }
                else
                {
                    width = landscape1080Width;
                    height = landscape1080Height;
                }
                return;
            }
            if (sourceRank <= PicoFlatRankLandscape1080)
            {
                width = landscape1080Width;
                height = landscape1080Height;
                return;
            }
            width = fallbackTier <= 0 ? landscape4KWidth :
                fallbackTier == 1 ? 5120 : landscapeFallbackWidth;
            height = landscape4KHeight;
        }

        /// <summary>
        /// Keeps flat video 100% opaque while dragging inside opaque virtual environments so
        /// EnvironmentScreenHole.DrawScreenDepth stays active (avoiding ~4.5 ms GPU overdraw behind the screen
        /// and preventing environment bleed-through), while preserving subtle translucency in passthrough/MR windows.
        /// </summary>
        public static float ResolveControllerDragVideoAlpha(
            bool dragging, float configuredAlpha, bool virtualEnvVisible, bool roomWindowsVisible)
        {
            if (!dragging) return 1f;
            if (virtualEnvVisible && !roomWindowsVisible) return 1f;
            return Clamp(float.IsFinite(configuredAlpha) ? configuredAlpha : 1f, 0f, 1f);
        }

        /// <summary>
        /// Computes UV scale/offset for Graphics.Blit single-eye snapshot extraction without
        /// adding a second subshader pass to PicoPackingVeil's MeshRenderer material.
        /// </summary>
        public static void ResolveSnapshotBlitScaleOffset(
            int stereoLayout, int texWidth, int texHeight,
            out float scaleX, out float scaleY, out float offsetX, out float offsetY)
        {
            if (stereoLayout == 1)
            {
                float insetX = texWidth > 4 ? Math.Min(0.02f, 0.5f / texWidth) : 0f;
                scaleX = Math.Max(0.1f, 0.5f - 2f * insetX);
                scaleY = 1f;
                offsetX = insetX;
                offsetY = 0f;
                return;
            }
            if (stereoLayout == 2)
            {
                float insetY = texHeight > 4 ? Math.Min(0.02f, 0.5f / texHeight) : 0f;
                scaleX = 1f;
                scaleY = Math.Max(0.1f, 0.5f - 2f * insetY);
                offsetX = 0f;
                offsetY = 0.5f + insetY;
                return;
            }
            scaleX = 1f;
            scaleY = 1f;
            offsetX = 0f;
            offsetY = 0f;
        }

        static float Clamp(float v, float min, float max) => v < min ? min : (v > max ? max : v);
    }
}
