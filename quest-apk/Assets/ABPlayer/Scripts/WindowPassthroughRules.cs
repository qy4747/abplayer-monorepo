using System;
using System.Globalization;
using System.Text;

namespace ABPlayer
{
    /// <summary>
    /// Minimal Unity-free 3D vector for pure spatial window geometry rules (.NET Standard 2.1 safe).
    /// </summary>
    public struct SpatialVec3
    {
        public float X;
        public float Y;
        public float Z;

        public SpatialVec3(float x, float y, float z)
        {
            X = x;
            Y = y;
            Z = z;
        }

        public static SpatialVec3 Zero => new SpatialVec3(0f, 0f, 0f);
        public static SpatialVec3 Up => new SpatialVec3(0f, 1f, 0f);
        public static SpatialVec3 Forward => new SpatialVec3(0f, 0f, 1f);

        public float SqrMagnitude => X * X + Y * Y + Z * Z;
        public float Magnitude => (float)Math.Sqrt(SqrMagnitude);

        public SpatialVec3 Normalized()
        {
            float m = Magnitude;
            if (m <= 1e-6f || float.IsNaN(m) || float.IsInfinity(m))
                return Forward;
            return new SpatialVec3(X / m, Y / m, Z / m);
        }

        public static float Dot(SpatialVec3 a, SpatialVec3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;

        public static SpatialVec3 Cross(SpatialVec3 a, SpatialVec3 b) => new SpatialVec3(
            a.Y * b.Z - a.Z * b.Y,
            a.Z * b.X - a.X * b.Z,
            a.X * b.Y - a.Y * b.X);

        public static SpatialVec3 operator +(SpatialVec3 a, SpatialVec3 b) => new SpatialVec3(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        public static SpatialVec3 operator -(SpatialVec3 a, SpatialVec3 b) => new SpatialVec3(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        public static SpatialVec3 operator *(SpatialVec3 a, float s) => new SpatialVec3(a.X * s, a.Y * s, a.Z * s);
        public static SpatialVec3 operator -(SpatialVec3 a) => new SpatialVec3(-a.X, -a.Y, -a.Z);
    }

    /// <summary>
    /// World/tracking-space anchored spatial passthrough cutout window pose.
    /// Forward points along the viewing direction from the user into the cutout center;
    /// the quad renders upright (zero roll) facing the user (-Forward).
    /// </summary>
    public struct WindowPassthroughPose
    {
        public SpatialVec3 Position;
        public SpatialVec3 Forward;
        public float WidthDeg;
        public float HeightDeg;
        public float DistanceMeters;
        public float WidthMeters;
        public float HeightMeters;

        public bool IsValid =>
            IsFinite(Position.X) && IsFinite(Position.Y) && IsFinite(Position.Z) &&
            IsFinite(Forward.X) && IsFinite(Forward.Y) && IsFinite(Forward.Z) &&
            Forward.SqrMagnitude > 1e-6f &&
            WidthMeters > 0.01f && HeightMeters > 0.01f;

        static bool IsFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
    }

    public enum WindowRedrawDragAction
    {
        WaitForStart = 0,
        Continue = 1,
        FreezePreview = 2,
        Commit = 3,
        CancelTrackingLost = 4
    }

    /// <summary>
    /// State machine for Window Passthrough visibility, full-passthrough mutual exclusion,
    /// and cancel-safe controller redraw sessions.
    /// </summary>
    public sealed class WindowPassthroughState
    {
        public bool UserEnabled { get; private set; }
        public bool IsInFullPassthroughEnv { get; private set; }
        public bool IsSuppressedByPanoOrChroma { get; private set; }
        public bool IsRedrawing { get; private set; }
        public bool HasCommittedPose { get; private set; }
        public WindowPassthroughPose CommittedPose { get; private set; }
        public bool HasPreviewPose { get; private set; }
        public WindowPassthroughPose PreviewPose { get; private set; }
        public bool WaitForBackRelease { get; private set; }
        public bool WaitForTriggerRelease { get; private set; }
        public bool IsDragActive { get; private set; }
        public float TrackingLostElapsedSeconds { get; private set; }
        bool hasValidDrag;
        bool hadTrackingInterruption;
        int inputCaptureHoldUntilFrame = -1;

        public bool IsSuppressed => IsInFullPassthroughEnv || IsSuppressedByPanoOrChroma;

        /// <summary>
        /// True whenever redraw owns controller inputs (actively redrawing, waiting for cancel/commit
        /// button release, or through the end of the exit frame so same-frame handlers cannot fire).
        /// </summary>
        public bool IsInputCaptured(int currentFrame) =>
            IsRedrawing || WaitForBackRelease || WaitForTriggerRelease || currentFrame <= inputCaptureHoldUntilFrame;

        public void MarkInputCooldown(bool waitBackRelease, bool waitTriggerRelease, int currentFrame)
        {
            WaitForBackRelease |= waitBackRelease;
            WaitForTriggerRelease |= waitTriggerRelease;
            if (currentFrame > inputCaptureHoldUntilFrame)
                inputCaptureHoldUntilFrame = currentFrame;
        }

        public void UpdateInputCooldown(bool backHeld, bool triggerHeld, int currentFrame)
        {
            if (IsRedrawing)
            {
                if (currentFrame > inputCaptureHoldUntilFrame)
                    inputCaptureHoldUntilFrame = currentFrame;
                return;
            }
            if (WaitForBackRelease && !backHeld)
            {
                WaitForBackRelease = false;
                if (currentFrame > inputCaptureHoldUntilFrame)
                    inputCaptureHoldUntilFrame = currentFrame;
            }
            if (WaitForTriggerRelease && !triggerHeld)
            {
                WaitForTriggerRelease = false;
                if (currentFrame > inputCaptureHoldUntilFrame)
                    inputCaptureHoldUntilFrame = currentFrame;
            }
        }

        /// <summary>
        /// True when the cutout quad should actively render and keep the underlying
        /// passthrough layer enabled in a virtual environment.
        /// </summary>
        public bool IsEffectivelyVisible =>
            !IsSuppressed && ((IsRedrawing && HasPreviewPose) || (UserEnabled && HasCommittedPose));

        public WindowPassthroughPose ActivePose =>
            (IsRedrawing && HasPreviewPose) ? PreviewPose : CommittedPose;

        /// <summary>
        /// Updates environment/conflict suppression flags. Returns true if an active redraw
        /// session was cancelled by entering a suppressed context so callers can arm input cooldown.
        /// </summary>
        public bool SetEnvironmentContext(bool isFullPassthroughEnv, bool isPanoOrChromaConflict)
        {
            IsInFullPassthroughEnv = isFullPassthroughEnv;
            IsSuppressedByPanoOrChroma = isPanoOrChromaConflict;
            if (IsSuppressed && IsRedrawing)
            {
                CancelRedraw();
                return true;
            }
            return false;
        }

        public void SetUserEnabled(bool enabled)
        {
            UserEnabled = enabled;
            if (!enabled && IsRedrawing)
                CancelRedraw();
        }

        public bool Toggle(out bool cancelledRedraw)
        {
            UserEnabled = !UserEnabled;
            cancelledRedraw = false;
            if (!UserEnabled && IsRedrawing)
            {
                CancelRedraw();
                cancelledRedraw = true;
            }
            return UserEnabled;
        }

        public bool Toggle() => Toggle(out _);

        public void SetCommittedPose(WindowPassthroughPose pose)
        {
            CommittedPose = WindowPassthroughRules.SanitizePose(pose);
            HasCommittedPose = CommittedPose.IsValid;
        }

        public bool BeginRedraw()
        {
            if (IsSuppressed) return false;
            IsRedrawing = true;
            HasPreviewPose = false;
            PreviewPose = default;
            IsDragActive = false;
            hasValidDrag = false;
            hadTrackingInterruption = false;
            TrackingLostElapsedSeconds = 0f;
            return true;
        }

        public WindowRedrawDragAction StepRedrawDrag(
            bool controllerTracked,
            bool triggerHeld,
            bool hasValidRay,
            float deltaTime,
            float trackingLossTimeoutSeconds = WindowPassthroughRules.DefaultTrackingLossTimeoutSeconds)
        {
            if (!IsRedrawing) return WindowRedrawDragAction.WaitForStart;

            if (!IsDragActive)
            {
                if (controllerTracked && triggerHeld && hasValidRay)
                {
                    IsDragActive = true;
                    hasValidDrag = true;
                    hadTrackingInterruption = false;
                    TrackingLostElapsedSeconds = 0f;
                    return WindowRedrawDragAction.Continue;
                }
                if (!controllerTracked)
                {
                    float dt = (!float.IsNaN(deltaTime) && !float.IsInfinity(deltaTime) && deltaTime > 0f) ? deltaTime : 0f;
                    float limit = (!float.IsNaN(trackingLossTimeoutSeconds) && trackingLossTimeoutSeconds > 0.05f)
                        ? trackingLossTimeoutSeconds
                        : WindowPassthroughRules.DefaultTrackingLossTimeoutSeconds;
                    TrackingLostElapsedSeconds += dt;
                    if (TrackingLostElapsedSeconds >= limit)
                    {
                        CancelRedraw();
                        return WindowRedrawDragAction.CancelTrackingLost;
                    }
                }
                else
                {
                    TrackingLostElapsedSeconds = 0f;
                }
                return WindowRedrawDragAction.WaitForStart;
            }

            if (!controllerTracked || !hasValidRay)
            {
                // Mid-drag tracking or ray loss MUST freeze preview, mark interruption,
                // and NEVER treat false triggerHeld (or invalid ray) as a valid commit.
                hadTrackingInterruption = true;
                float dt = (!float.IsNaN(deltaTime) && !float.IsInfinity(deltaTime) && deltaTime > 0f) ? deltaTime : 0f;
                float limit = (!float.IsNaN(trackingLossTimeoutSeconds) && trackingLossTimeoutSeconds > 0.05f)
                    ? trackingLossTimeoutSeconds
                    : WindowPassthroughRules.DefaultTrackingLossTimeoutSeconds;
                TrackingLostElapsedSeconds += dt;
                if (TrackingLostElapsedSeconds >= limit)
                {
                    CancelRedraw();
                    return WindowRedrawDragAction.CancelTrackingLost;
                }
                return WindowRedrawDragAction.FreezePreview;
            }

            TrackingLostElapsedSeconds = 0f;
            if (!triggerHeld)
            {
                // After any tracking/ray interruption, require observing a clean held frame with a valid ray
                // before a release may commit; if already released on recovery, cancel and preserve saved pose.
                if (hadTrackingInterruption)
                {
                    CancelRedraw();
                    return WindowRedrawDragAction.CancelTrackingLost;
                }
                if (hasValidDrag && HasPreviewPose)
                    return WindowRedrawDragAction.Commit;
                CancelRedraw();
                return WindowRedrawDragAction.CancelTrackingLost;
            }

            hadTrackingInterruption = false;
            return WindowRedrawDragAction.Continue;
        }

        public void UpdateRedraw(WindowPassthroughPose previewPose)
        {
            if (!IsRedrawing) return;
            PreviewPose = WindowPassthroughRules.SanitizePose(previewPose);
            HasPreviewPose = PreviewPose.IsValid;
        }

        public bool CommitRedraw()
        {
            if (!IsRedrawing || !HasPreviewPose || !PreviewPose.IsValid)
            {
                CancelRedraw();
                return false;
            }
            CommittedPose = PreviewPose;
            HasCommittedPose = true;
            UserEnabled = true;
            IsRedrawing = false;
            HasPreviewPose = false;
            PreviewPose = default;
            IsDragActive = false;
            hasValidDrag = false;
            hadTrackingInterruption = false;
            TrackingLostElapsedSeconds = 0f;
            return true;
        }

        public void CancelRedraw()
        {
            IsRedrawing = false;
            HasPreviewPose = false;
            PreviewPose = default;
            IsDragActive = false;
            hasValidDrag = false;
            hadTrackingInterruption = false;
            TrackingLostElapsedSeconds = 0f;
        }
    }

    /// <summary>
    /// Pure, Unity-free (.NET Standard 2.1) geometry, clamping, two-corner drag redraw,
    /// and compact persistence rules for spatial Window Passthrough cutouts.
    /// </summary>
    public static class WindowPassthroughRules
    {
        public const int SerializationVersion = 1;

        public const float MinWidthDeg = 12f;
        public const float MaxWidthDeg = 85f;
        public const float DefaultWidthDeg = 32f;

        public const float MinHeightDeg = 9f;
        public const float MaxHeightDeg = 65f;
        public const float DefaultHeightDeg = 22f;

        public const float MinDistanceMeters = 0.65f;
        public const float MaxDistanceMeters = 3.50f;
        public const float DefaultDistanceMeters = 1.40f;

        public const float DefaultPitchDownDeg = -14f;
        public const float MaxPitchDeg = 75f;
        public const float DefaultTrackingLossTimeoutSeconds = 1.5f;

        const float Deg2Rad = (float)(Math.PI / 180.0);
        const float Rad2Deg = (float)(180.0 / Math.PI);

        public static void ClampAngularSize(float widthDeg, float heightDeg, out float clampedWidthDeg, out float clampedHeightDeg)
        {
            clampedWidthDeg = Clamp(IsFinite(widthDeg) ? widthDeg : DefaultWidthDeg, MinWidthDeg, MaxWidthDeg);
            clampedHeightDeg = Clamp(IsFinite(heightDeg) ? heightDeg : DefaultHeightDeg, MinHeightDeg, MaxHeightDeg);
        }

        public static float ClampDistance(float distanceMeters)
        {
            if (!IsFinite(distanceMeters)) return DefaultDistanceMeters;
            return Clamp(distanceMeters, MinDistanceMeters, MaxDistanceMeters);
        }

        public static float AngularToLinearMeters(float angleDeg, float distanceMeters)
        {
            float d = ClampDistance(distanceMeters);
            float a = Clamp(IsFinite(angleDeg) ? angleDeg : 1f, 1f, 140f);
            return 2f * d * (float)Math.Tan(a * 0.5f * Deg2Rad);
        }

        public static float LinearToAngularDeg(float linearMeters, float distanceMeters)
        {
            float d = ClampDistance(distanceMeters);
            float m = Math.Max(0f, IsFinite(linearMeters) ? linearMeters : 0f);
            return 2f * (float)Math.Atan(m / (2f * d)) * Rad2Deg;
        }

        public static WindowPassthroughPose SanitizePose(WindowPassthroughPose pose)
        {
            float px = IsFinite(pose.Position.X) ? pose.Position.X : 0f;
            float py = IsFinite(pose.Position.Y) ? pose.Position.Y : 1.2f;
            float pz = IsFinite(pose.Position.Z) ? pose.Position.Z : DefaultDistanceMeters;

            SpatialVec3 rawFwd = pose.Forward;
            if (!IsFinite(rawFwd.X) || !IsFinite(rawFwd.Y) || !IsFinite(rawFwd.Z) || rawFwd.SqrMagnitude <= 1e-6f)
                rawFwd = SpatialVec3.Forward;

            SpatialVec3 fwd = ClampDirectionPitch(rawFwd.Normalized(), MaxPitchDeg);
            ClampAngularSize(pose.WidthDeg, pose.HeightDeg, out float wDeg, out float hDeg);
            float dist = ClampDistance(pose.DistanceMeters);

            return new WindowPassthroughPose
            {
                Position = new SpatialVec3(px, py, pz),
                Forward = fwd,
                WidthDeg = wDeg,
                HeightDeg = hDeg,
                DistanceMeters = dist,
                WidthMeters = AngularToLinearMeters(wDeg, dist),
                HeightMeters = AngularToLinearMeters(hDeg, dist)
            };
        }

        /// <summary>
        /// Places a world-anchored window at DefaultDistanceMeters slightly below horizontal gaze
        /// (DefaultWidthDeg x DefaultHeightDeg), aligned upright to the world horizon.
        /// </summary>
        public static WindowPassthroughPose ComputeDefaultPlacement(
            SpatialVec3 headPos,
            SpatialVec3 headForward,
            float distanceMeters = DefaultDistanceMeters)
        {
            float dist = ClampDistance(distanceMeters);
            SpatialVec3 horiz = new SpatialVec3(headForward.X, 0f, headForward.Z);
            if (!IsFinite(horiz.X) || !IsFinite(horiz.Z) || horiz.SqrMagnitude <= 1e-6f)
                horiz = SpatialVec3.Forward;
            horiz = horiz.Normalized();

            float pitchRad = DefaultPitchDownDeg * Deg2Rad;
            float cosP = (float)Math.Cos(pitchRad);
            float sinP = (float)Math.Sin(pitchRad);
            SpatialVec3 dir = new SpatialVec3(horiz.X * cosP, sinP, horiz.Z * cosP).Normalized();
            SpatialVec3 safeHead = new SpatialVec3(
                IsFinite(headPos.X) ? headPos.X : 0f,
                IsFinite(headPos.Y) ? headPos.Y : 1.55f,
                IsFinite(headPos.Z) ? headPos.Z : 0f);

            return SanitizePose(new WindowPassthroughPose
            {
                Position = safeHead + dir * dist,
                Forward = dir,
                WidthDeg = DefaultWidthDeg,
                HeightDeg = DefaultHeightDeg,
                DistanceMeters = dist
            });
        }

        /// <summary>
        /// Computes an upright, world-anchored cutout window from two corner controller ray directions
        /// cast from a common origin (enforcing Min/Max angular bounds and horizon alignment).
        /// </summary>
        public static WindowPassthroughPose ComputeTwoCornerPlacement(
            SpatialVec3 origin,
            SpatialVec3 rayDirA,
            SpatialVec3 rayDirB,
            float distanceMeters = DefaultDistanceMeters)
        {
            float dist = ClampDistance(distanceMeters);
            SpatialVec3 dirA = rayDirA.SqrMagnitude > 1e-6f ? rayDirA.Normalized() : SpatialVec3.Forward;
            SpatialVec3 dirB = rayDirB.SqrMagnitude > 1e-6f ? rayDirB.Normalized() : dirA;

            SpatialVec3 midSum = dirA + dirB;
            SpatialVec3 midDir = midSum.SqrMagnitude > 1e-6f ? midSum.Normalized() : dirA;
            midDir = ClampDirectionPitch(midDir, MaxPitchDeg);

            BuildUprightBasis(midDir, out SpatialVec3 right, out SpatialVec3 up);

            // Project both rays onto the tangent plane perpendicular to midDir at distance `dist`.
            float denomA = Math.Max(0.20f, SpatialVec3.Dot(dirA, midDir));
            float denomB = Math.Max(0.20f, SpatialVec3.Dot(dirB, midDir));
            SpatialVec3 pA = dirA * (dist / denomA);
            SpatialVec3 pB = dirB * (dist / denomB);

            float spanX = Math.Abs(SpatialVec3.Dot(pB - pA, right));
            float spanY = Math.Abs(SpatialVec3.Dot(pB - pA, up));

            float rawWidthDeg = LinearToAngularDeg(spanX, dist);
            float rawHeightDeg = LinearToAngularDeg(spanY, dist);
            ClampAngularSize(rawWidthDeg, rawHeightDeg, out float widthDeg, out float heightDeg);

            SpatialVec3 safeOrigin = new SpatialVec3(
                IsFinite(origin.X) ? origin.X : 0f,
                IsFinite(origin.Y) ? origin.Y : 1.55f,
                IsFinite(origin.Z) ? origin.Z : 0f);

            return new WindowPassthroughPose
            {
                Position = safeOrigin + midDir * dist,
                Forward = midDir,
                WidthDeg = widthDeg,
                HeightDeg = heightDeg,
                DistanceMeters = dist,
                WidthMeters = AngularToLinearMeters(widthDeg, dist),
                HeightMeters = AngularToLinearMeters(heightDeg, dist)
            };
        }

        /// <summary>
        /// Computes an upright, world-anchored cutout window from two controller rays with potentially
        /// different origins (e.g. parallel hand translation during drag), intersecting the second ray
        /// against the fixed drawing plane anchored at pA = originA + dirA * distanceMeters.
        /// </summary>
        public static WindowPassthroughPose ComputeTwoRayPlanePlacement(
            SpatialVec3 originA,
            SpatialVec3 rayDirA,
            SpatialVec3 originB,
            SpatialVec3 rayDirB,
            float distanceMeters = DefaultDistanceMeters)
        {
            float dist = ClampDistance(distanceMeters);
            SpatialVec3 safeOriginA = new SpatialVec3(
                IsFinite(originA.X) ? originA.X : 0f,
                IsFinite(originA.Y) ? originA.Y : 1.55f,
                IsFinite(originA.Z) ? originA.Z : 0f);
            SpatialVec3 safeOriginB = new SpatialVec3(
                IsFinite(originB.X) ? originB.X : safeOriginA.X,
                IsFinite(originB.Y) ? originB.Y : safeOriginA.Y,
                IsFinite(originB.Z) ? originB.Z : safeOriginA.Z);

            SpatialVec3 dirA = rayDirA.SqrMagnitude > 1e-6f ? rayDirA.Normalized() : SpatialVec3.Forward;
            SpatialVec3 dirB = rayDirB.SqrMagnitude > 1e-6f ? rayDirB.Normalized() : dirA;
            SpatialVec3 planeNormal = ClampDirectionPitch(dirA, MaxPitchDeg);

            SpatialVec3 pA = safeOriginA + dirA * dist;
            SpatialVec3 pB;
            float denom = SpatialVec3.Dot(dirB, planeNormal);
            if (denom > 0.15f)
            {
                float t = SpatialVec3.Dot(pA - safeOriginB, planeNormal) / denom;
                if (t > 0.15f && t < 12f)
                {
                    pB = safeOriginB + dirB * t;
                }
                else
                {
                    SpatialVec3 rawB = safeOriginB + dirB * dist;
                    pB = rawB - planeNormal * SpatialVec3.Dot(rawB - pA, planeNormal);
                }
            }
            else
            {
                SpatialVec3 rawB = safeOriginB + dirB * dist;
                pB = rawB - planeNormal * SpatialVec3.Dot(rawB - pA, planeNormal);
            }

            BuildUprightBasis(planeNormal, out SpatialVec3 right, out SpatialVec3 up);
            float spanX = Math.Abs(SpatialVec3.Dot(pB - pA, right));
            float spanY = Math.Abs(SpatialVec3.Dot(pB - pA, up));

            float rawWidthDeg = LinearToAngularDeg(spanX, dist);
            float rawHeightDeg = LinearToAngularDeg(spanY, dist);
            ClampAngularSize(rawWidthDeg, rawHeightDeg, out float widthDeg, out float heightDeg);

            SpatialVec3 center = (pA + pB) * 0.5f;
            return new WindowPassthroughPose
            {
                Position = center,
                Forward = planeNormal,
                WidthDeg = widthDeg,
                HeightDeg = heightDeg,
                DistanceMeters = dist,
                WidthMeters = AngularToLinearMeters(widthDeg, dist),
                HeightMeters = AngularToLinearMeters(heightDeg, dist)
            };
        }

        /// <summary>
        /// Overload computing placement from two world-space corner points relative to origin.
        /// </summary>
        public static WindowPassthroughPose ComputeTwoPointPlacement(
            SpatialVec3 origin,
            SpatialVec3 pointA,
            SpatialVec3 pointB)
        {
            SpatialVec3 vA = pointA - origin;
            SpatialVec3 vB = pointB - origin;
            float avgDist = 0.5f * (vA.Magnitude + vB.Magnitude);
            return ComputeTwoCornerPlacement(origin, vA, vB, avgDist > 0.05f ? avgDist : DefaultDistanceMeters);
        }

        public static void BuildUprightBasis(SpatialVec3 forward, out SpatialVec3 right, out SpatialVec3 up)
        {
            SpatialVec3 fwd = forward.SqrMagnitude > 1e-6f ? forward.Normalized() : SpatialVec3.Forward;
            // Right-handed/Unity left-handed consistent horizontal right: cross(Up, Forward) gives +X for +Z forward.
            SpatialVec3 r = SpatialVec3.Cross(SpatialVec3.Up, fwd);
            if (r.SqrMagnitude <= 1e-6f)
                r = new SpatialVec3(1f, 0f, 0f);
            else
                r = r.Normalized();
            right = r;
            up = SpatialVec3.Cross(fwd, right).Normalized();
        }

        public static string SerializePose(WindowPassthroughPose pose)
        {
            WindowPassthroughPose clean = SanitizePose(pose);
            var sb = new StringBuilder(160);
            sb.Append("{\"v\":");
            sb.Append(SerializationVersion);
            AppendField(sb, "px", clean.Position.X);
            AppendField(sb, "py", clean.Position.Y);
            AppendField(sb, "pz", clean.Position.Z);
            AppendField(sb, "fx", clean.Forward.X);
            AppendField(sb, "fy", clean.Forward.Y);
            AppendField(sb, "fz", clean.Forward.Z);
            AppendField(sb, "w", clean.WidthDeg);
            AppendField(sb, "h", clean.HeightDeg);
            AppendField(sb, "d", clean.DistanceMeters);
            sb.Append('}');
            return sb.ToString();
        }

        public static bool TryDeserializePose(string json, out WindowPassthroughPose pose)
        {
            pose = default;
            if (string.IsNullOrWhiteSpace(json)) return false;

            string s = json.Trim();
            if (s.Length < 2 || s[0] != '{' || s[s.Length - 1] != '}') return false;

            if (!TryExtractFloat(s, "v", out float ver) || Math.Abs(ver - SerializationVersion) > 0.01f)
                return false;
            if (!TryExtractFloat(s, "px", out float px) ||
                !TryExtractFloat(s, "py", out float py) ||
                !TryExtractFloat(s, "pz", out float pz) ||
                !TryExtractFloat(s, "fx", out float fx) ||
                !TryExtractFloat(s, "fy", out float fy) ||
                !TryExtractFloat(s, "fz", out float fz) ||
                !TryExtractFloat(s, "w", out float wDeg) ||
                !TryExtractFloat(s, "h", out float hDeg) ||
                !TryExtractFloat(s, "d", out float dist))
                return false;

            var rawFwd = new SpatialVec3(fx, fy, fz);
            if (rawFwd.SqrMagnitude <= 1e-6f) return false;

            pose = SanitizePose(new WindowPassthroughPose
            {
                Position = new SpatialVec3(px, py, pz),
                Forward = rawFwd,
                WidthDeg = wDeg,
                HeightDeg = hDeg,
                DistanceMeters = dist
            });
            return pose.IsValid;
        }

        static SpatialVec3 ClampDirectionPitch(SpatialVec3 dir, float maxPitchDeg)
        {
            float sinMax = (float)Math.Sin(maxPitchDeg * Deg2Rad);
            float y = Clamp(dir.Y, -sinMax, sinMax);
            float horizSq = dir.X * dir.X + dir.Z * dir.Z;
            if (horizSq <= 1e-6f)
            {
                float c = (float)Math.Sqrt(Math.Max(0f, 1f - y * y));
                return new SpatialVec3(0f, y, c).Normalized();
            }
            float targetHoriz = (float)Math.Sqrt(Math.Max(0f, 1f - y * y));
            float scale = targetHoriz / (float)Math.Sqrt(horizSq);
            return new SpatialVec3(dir.X * scale, y, dir.Z * scale).Normalized();
        }

        static void AppendField(StringBuilder sb, string key, float value)
        {
            sb.Append(",\"");
            sb.Append(key);
            sb.Append("\":");
            sb.Append(value.ToString("R", CultureInfo.InvariantCulture));
        }

        static bool TryExtractFloat(string json, string key, out float value)
        {
            value = 0f;
            string token = "\"" + key + "\":";
            int idx = json.IndexOf(token, StringComparison.Ordinal);
            if (idx < 0) return false;
            int start = idx + token.Length;
            while (start < json.Length && (json[start] == ' ' || json[start] == '\t')) start++;
            int end = start;
            while (end < json.Length)
            {
                char c = json[end];
                if ((c >= '0' && c <= '9') || c == '-' || c == '+' || c == '.' || c == 'e' || c == 'E')
                    end++;
                else
                    break;
            }
            if (end <= start) return false;
            string num = json.Substring(start, end - start);
            if (!float.TryParse(num, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed))
                return false;
            if (!IsFinite(parsed)) return false;
            value = parsed;
            return true;
        }

        static float Clamp(float v, float min, float max)
        {
            if (v < min) return min;
            if (v > max) return max;
            return v;
        }

        static bool IsFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
    }
}
