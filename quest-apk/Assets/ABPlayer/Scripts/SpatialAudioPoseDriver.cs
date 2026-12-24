using UnityEngine;

namespace ABPlayer
{
    /// <summary>
    /// Reports the video screen's direction relative to the head to the native audio renderer,
    /// so anchored audio stays glued to the screen while the head turns. Spawns itself and
    /// needs no scene changes. Everything is computed in a head frame where x is right,
    /// y is up and z is forward, matching SpatialDsp on the Java side.
    /// </summary>
    public sealed class SpatialAudioPoseDriver : MonoBehaviour
    {
        const float PushInterval = 1f / 90f;
        const float MinSpreadDeg = 3f, MaxSpreadDeg = 50f;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Spawn()
        {
            var host = new GameObject(nameof(SpatialAudioPoseDriver));
            DontDestroyOnLoad(host);
            host.AddComponent<SpatialAudioPoseDriver>();
        }

        Transform head;
        Quaternion previousHeadRotation;
        bool hasPrevious;
        float nextPush, previousPushTime;

        void Start() => SpatialAudioBridge.SyncNative();

        void LateUpdate()
        {
            if (Time.unscaledTime < nextPush) return;
            float now = Time.unscaledTime;
            nextPush = now + PushInterval;
            ResolveHead();
            if (!head) return;

            Quaternion rotation = head.rotation;
            Vector3 spin = Vector3.zero;
            // The delta rotation below spans the interval since the previous push, which skips
            // frames whenever the frame rate exceeds 90 Hz, so the same interval is the divisor.
            float dt = now - previousPushTime;
            previousPushTime = now;
            if (hasPrevious && dt > 1e-5f)
            {
                // Directions of a world-fixed screen counter-rotate with the head, so the
                // renderer gets the negated head angular velocity in the head's own frame.
                Quaternion delta = Quaternion.Inverse(previousHeadRotation) * rotation;
                delta.ToAngleAxis(out float degrees, out Vector3 axis);
                if (degrees > 180f) degrees -= 180f;
                spin = -axis * (degrees * Mathf.Deg2Rad / dt);
            }
            previousHeadRotation = rotation;
            hasPrevious = true;
            if (spin.sqrMagnitude > 400f) spin = Vector3.zero; // a recenter is a jump, not a turn

            ComputeDirections(out Vector3 centre, out Vector3 left, out Vector3 right);
            SpatialAudioBridge.PushPose(centre.x, centre.y, centre.z,
                left.x, left.y, left.z, right.x, right.y, right.z, spin.x, spin.y, spin.z);
        }

        void ResolveHead()
        {
            if (head) return;
            var rig = ABPlayer.Interaction.CommonData.GetOVRCameraRig();
            if (rig && rig.centerEyeAnchor) { head = rig.centerEyeAnchor; return; }
            var cam = Camera.main;
            if (cam) head = cam.transform;
        }

        static Transform ResolveAnchor()
        {
            var plugin = MyVulkanSurfacePlugin.Instance;
            if (plugin)
            {
                if (plugin.IsPanoMode.Value)
                {
                    var pano = plugin.transform.Find("PanoModeOverlay");
                    if (pano) return pano;
                }
                var anchor = plugin.FlatScreenAnchorTransform;
                if (anchor) return anchor;
            }
            return Relighted.GetScreenTransform();
        }

        void ComputeDirections(out Vector3 centre, out Vector3 left, out Vector3 right)
        {
#if ABPLAYER_PICO
            var venue = FixedVenueAdapter.Current;
            if (venue && venue.Screening && FixedVenueAdapter.IsSeated)
            {
                ScreeningRoom.Directions(venue.transform,head,out centre,out left,out right);
                return;
            }
#endif
            Transform anchor = ResolveAnchor();
            if (!anchor)
            {
                // No screen to anchor to: park the stage in front of the nose.
                centre = Vector3.forward;
                left = Spread(centre, -30f);
                right = Spread(centre, 30f);
                return;
            }
            Quaternion inv = Quaternion.Inverse(head.rotation);
            Vector3 toCentre = anchor.position - head.position;
            if (toCentre.sqrMagnitude < 0.04f)
            {
                // The pano overlay sits on the head; only its orientation carries meaning.
                centre = (inv * anchor.forward).normalized;
                left = Spread(centre, -30f);
                right = Spread(centre, 30f);
                return;
            }
            centre = inv * toCentre.normalized;
            // The video quad's mesh is one unit wide, so lossyScale.x is its arc width in metres.
            float halfW = 0.5f * Mathf.Abs(anchor.lossyScale.x);
            float radius = ScreenCurvature.ResolveEffectiveRadius(anchor, head);
            Vector3 leftWorld, rightWorld;
            if (radius > 0f)
            {
                ScreenCurvatureRules.EvaluateCylinderSurfaceLocal(-halfW, 0f, radius, out float lx, out _, out float lz);
                ScreenCurvatureRules.EvaluateCylinderSurfaceLocal( halfW, 0f, radius, out float rx, out _, out float rz);
                leftWorld = anchor.position + anchor.right * lx + anchor.forward * lz - head.position;
                rightWorld = anchor.position + anchor.right * rx + anchor.forward * rz - head.position;
            }
            else
            {
                Vector3 rightW = anchor.right * halfW;
                leftWorld = toCentre - rightW;
                rightWorld = toCentre + rightW;
            }
            left = ClampAzimuth(centre, inv * leftWorld.normalized, -1f);
            right = ClampAzimuth(centre, inv * rightWorld.normalized, 1f);
        }

        /// <summary>Rotates a head-frame direction around the vertical axis.</summary>
        static Vector3 Spread(Vector3 centre, float azimuthDeg)
        {
            ToAngles(centre, out float az, out float el);
            return FromAngles(az + azimuthDeg * Mathf.Deg2Rad, el);
        }

        /// <summary>Keeps a screen-edge direction on its own side of the centre and within a sane spread.</summary>
        static Vector3 ClampAzimuth(Vector3 centre, Vector3 dir, float sign)
        {
            ToAngles(centre, out float azC, out _);
            ToAngles(dir, out float az, out float el);
            float diff = Mathf.DeltaAngle(azC * Mathf.Rad2Deg, az * Mathf.Rad2Deg);
            float s = diff != 0f ? Mathf.Sign(diff) : sign;
            float mag = Mathf.Clamp(Mathf.Abs(diff), MinSpreadDeg, MaxSpreadDeg);
            return FromAngles(azC * Mathf.Rad2Deg * Mathf.Deg2Rad + s * mag * Mathf.Deg2Rad, el);
        }

        static void ToAngles(Vector3 d, out float azimuth, out float elevation)
        {
            azimuth = Mathf.Atan2(d.x, d.z);
            elevation = Mathf.Asin(Mathf.Clamp(d.y, -1f, 1f));
        }

        static Vector3 FromAngles(float azimuth, float elevation)
        {
            float ce = Mathf.Cos(elevation);
            return new Vector3(Mathf.Sin(azimuth) * ce, Mathf.Sin(elevation), Mathf.Cos(azimuth) * ce);
        }
    }
}
