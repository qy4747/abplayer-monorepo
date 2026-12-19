using UnityEngine;
#if !ABPLAYER_PICO
using Oculus.Interaction.Input;
#endif

namespace ABPlayer.Interaction
{
    public partial class InputDetector
    {
        // Preserve a tap and the existing repeat cadence. The repeated step ranges from
        // 2 s just above the dead zone to 40 s at full throw (10 s near half travel).
        internal static float SeekStep(bool first, float magnitude)
        {
            if (first) return seekStepSeconds;
            float t = Mathf.InverseLerp(scrollThreshold, 1f, magnitude);
            return Mathf.Round(2f + 38f * t * t);
        }

        Wave leftWave, rightWave;
        float waveCooldown;

        void SampleBackWave(CommonData common, ViewModel vm, bool isFeed)
        {
            float now = Time.unscaledTime;
            // A resting controller can stay tracked when only the other hand is visible.
            // Block active interactions, not controller presence.
            if (!isFeed || owner != Source.None || CommonData.IsPanelGrabActive || AnyRaySelectingUI(common) ||
                !OVRManager.hasInputFocus || (playbackBar && playbackBar.videoProgressController &&
                playbackBar.videoProgressController.isDraggingSlider))
            {
                leftWave = rightWave = default;
                waveCooldown = now + .25f;
                return;
            }
            if (now < waveCooldown) return;
            var rig = CommonData.GetOVRCameraRig();
            if (!rig || !rig.centerEyeAnchor) { leftWave = rightWave = default; return; }
            bool left = TrackWave(ref leftWave, common, rig, true, now);
            bool right = TrackWave(ref rightWave, common, rig, false, now);
            if (!left && !right) return;
            leftWave = rightWave = default;
            waveCooldown = now + 1.1f;
            HandleBackPress(vm, true);
        }

        static bool TrackWave(ref Wave wave, CommonData common, OVRCameraRig rig, bool left, float now)
        {
#if ABPLAYER_PICO
            var hand = left ? rig.leftPinch : rig.rightPinch;
            if (!hand || !hand.TryWavePose(out var wrist, out var index, out var middle, out var ring))
            { wave = default; return false; }
#else
            var hand = left ? common.leftHand : common.rightHand;
            if (!hand || !hand.isActiveAndEnabled || !hand.IsConnected || !hand.IsHighConfidence ||
                hand.GetFingerIsPinching(HandFinger.Index) || !hand.GetRootPose(out var root) ||
                !hand.GetJointPose(HandJointId.HandIndexTip, out var i) ||
                !hand.GetJointPose(HandJointId.HandMiddleTip, out var m) ||
                !hand.GetJointPose(HandJointId.HandRingTip, out var r))
            { wave = default; return false; }
            var wrist = root.position;
            var index = i.position;
            var middle = m.position;
            var ring = r.position;
#endif
            return TrackOpenHand(ref wave, rig.centerEyeAnchor, wrist, index, middle, ring, now);
        }

        internal static bool TrackOpenHand(ref Wave wave, Transform eye, Vector3 wrist, Vector3 index,
            Vector3 middle, Vector3 ring, float now)
        {
            var up = eye.up;
            var tips = (index + middle + ring) / 3f;
            var point = (wrist + tips) * .5f;
            var local = eye.InverseTransformPoint(point);
            // Raised, extended fingers distinguish a wave from reaching for UI.
            if (!(Vector3.Dot(index - wrist, up) > .09f && Vector3.Dot(middle - wrist, up) > .10f &&
                  Vector3.Dot(ring - wrist, up) > .09f && local.z > .16f && local.z < .82f &&
                  local.y > -.34f && local.y < .35f && Mathf.Abs(local.x) < .58f))
            { wave = default; return false; }
            return wave.Sample(tips, wrist, eye.rotation, now);
        }

        // Measure in the axes at the start of the gesture, never in a moving eye frame.
        internal struct Wave
        {
            Vector3 origin, last, wristOrigin;
            Quaternion axes;
            float start, previous, low, high, lowTilt, highTilt, direction, turned;
            bool tracking, wristWave;

            internal bool Sample(Vector3 tips, Vector3 wrist, Quaternion view, float now)
            {
                var delta = axes * (tips - origin);
                if (!tracking || now - previous > .09f || now - start > .85f ||
                    (tips - last).sqrMagnitude > .0121f || Mathf.Abs(delta.y) > .10f ||
                    Mathf.Abs(delta.z) > .09f)
                {
                    this = new Wave { tracking = true, origin = tips, last = tips, wristOrigin = wrist,
                        start = now, previous = now, axes = Quaternion.Inverse(view) };
                    return false;
                }
                last = tips;
                previous = now;
                // A relaxed "no" pivots at the wrist. Keep the larger travel requirement
                // for a flat translation so ordinary pointing jitter cannot trigger Back.
                float tilt = delta.x - (axes * (wrist - wristOrigin)).x;
                // The hand often starts upright, halfway between the two extremes.
                // Measure the span of this hand alone, even when it crosses the origin.
                if (delta.x < low) { low = delta.x; lowTilt = tilt; }
                if (delta.x > high) { high = delta.x; highTilt = tilt; }
                if (direction == 0)
                {
                    float span = high - low;
                    if (span < .012f) start = now;
                    wristWave = span >= .058f && highTilt - lowTilt >= .045f;
                    if (!wristWave && span < .11f) return false;
                    if (now - start < .04f) return false;
                    if (now - start > .5f) { this = default; return false; }
                    direction = delta.x - low > high - delta.x ? 1f : -1f;
                    turned = now;
                    return false;
                }
                float back = direction > 0 ? high - delta.x : delta.x - low;
                float tiltBack = direction > 0 ? highTilt - tilt : tilt - lowTilt;
                if (back <= 0) turned = now;
                if (now - turned < .06f || (back < .09f &&
                    !(wristWave && back >= .05f && tiltBack >= .035f))) return false;
                this = default;
                return true;
            }
        }

#if UNITY_EDITOR
        public static void CheckPlaybackGestures()
        {
            if (SeekStep(true, 1f) != 10f || SeekStep(false, .51f) != 2f ||
                SeekStep(false, .75f) >= 20 || SeekStep(false, 1f) != 40f)
                throw new System.InvalidOperationException("Thumbstick acceleration");
            foreach (var hz in new[] { 45, 72, 90, 120 })
            {
                int Pass(float length, float seconds, float depth = 0, bool gap = false,
                    bool pivot = false, bool oneWay = false, bool centered = false)
                {
                    Wave left = default, right = default;
                    int count = 0;
                    int frames = Mathf.RoundToInt(hz * seconds);
                    for (int n = 0; n <= frames; n++)
                    {
                        if (gap && n == frames / 2) left = right = default;
                        float progress = centered ? Mathf.PingPong(1f + 5f * n / frames, 2f) - 1f :
                            oneWay ? (float)n / frames : Mathf.PingPong(2f * n / frames, 1f);
                        var pos = new Vector3(length, 0, depth) * progress;
                        var wrist = pivot ? Vector3.zero : pos;
                        var tips = pos + Vector3.up * (pivot ? Mathf.Sqrt(.16f * .16f - pos.x * pos.x) : .16f);
                        ref var hand = ref (length < 0 ? ref left : ref right);
                        if (hand.Sample(tips, wrist, Quaternion.identity, (float)n / hz)) count++;
                    }
                    return count;
                }
                // Start in the middle of a small wrist wave. Each side alone is below threshold.
                if (Pass(.04f, .65f, pivot: true, centered: true) != 1 ||
                    Pass(-.04f, .65f, pivot: true, centered: true) != 1 ||
                    Pass(.02f, .65f, pivot: true, centered: true) != 0)
                    throw new System.InvalidOperationException("Centered wrist wave at " + hz + " Hz");
                // Closing and spreading the hands each move a long way in one direction only.
                if (Pass(.2f, .35f, oneWay: true) != 0 || Pass(-.2f, .35f, oneWay: true) != 0 ||
                    Pass(.16f, .5f) != 1 || Pass(-.16f, .5f) != 1 || Pass(.08f, .5f) != 0 ||
                    Pass(.07f, .45f, pivot: true) != 1 || Pass(-.07f, .45f, pivot: true) != 1 ||
                    Pass(.035f, .45f, pivot: true) != 0 || Pass(.08f, .4f, pivot: true, oneWay: true) != 0 ||
                    Pass(.08f, .5f, pivot: true, gap: true) != 0 ||
                    Pass(.16f, 2f) != 0 || Pass(.16f, .5f, .2f) != 0 || Pass(.16f, .5f, gap: true) != 0)
                    throw new System.InvalidOperationException("Open hand wave recognition at " + hz + " Hz");
            }
        }
#endif
    }
}
