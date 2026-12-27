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
            float radius = Math.Max(desiredRadius, minRadius);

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
                float maxWingProtrusion = eyeForwardDist - MinWingEyeClearanceMeters;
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

            return Clamp(radius, minRadius, MaxCylinderRadius);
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
        /// Inside a fixed venue with free screen unlocked, caps distance to the venue's safe limit
        /// (default 3.0m) so the floating screen never punches behind front walls.
        /// </summary>
        public static float ResolveMaxFreeScreenDistance(
            bool inFixedVenue, bool freeScreenUnlocked, float venueConfiguredMaxDist, float defaultGlobalMaxDist)
        {
            if (!inFixedVenue || !freeScreenUnlocked)
                return defaultGlobalMaxDist;
            float configured = float.IsFinite(venueConfiguredMaxDist) && venueConfiguredMaxDist > 0f
                ? venueConfiguredMaxDist
                : DefaultVenueFreeScreenMaxDistance;
            return Clamp(configured, MinVenueFreeScreenMaxDistance, Math.Min(MaxVenueFreeScreenMaxDistance, defaultGlobalMaxDist));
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
        /// Returns whether a fixed venue should hide its built-in screen backing / housing
        /// when the user unlocks the floating free screen.
        /// </summary>
        public static bool ShouldHideVenueScreenBacking(bool freeScreenUnlocked, bool paused) =>
            freeScreenUnlocked && !paused;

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
                case "on-air":
                    minX = -2.240f; minY = 0.515f; minZ = 4.020f;
                    maxX = 2.240f; maxY = 3.105f; maxZ = 4.155f;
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
                default:
                    minX = minY = minZ = maxX = maxY = maxZ = 0f;
                    return false;
            }
        }

        static float Clamp(float v, float min, float max) => v < min ? min : (v > max ? max : v);
    }
}
