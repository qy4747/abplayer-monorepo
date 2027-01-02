using UnityEngine;

namespace ABPlayer
{
    internal enum HandAction { None, Back, Seek, Volume, Like, Collect }
}

namespace ABPlayer.Interaction
{
    public partial class InputDetector
    {
        internal partial struct FistSample
        {
            internal HandAction sign;
            internal Vector3 tip;

            internal void ReadSign(Vector3 up, Vector3 wrist, Vector3 i, Vector3 m, Vector3 r,
                Vector3 it, Vector3 mt, Vector3 rt, Vector3 thumbBase, Vector3 thumb)
            {
                Vector3 palm = m - wrist;
                float size = palm.magnitude;
                Vector3 raised = thumb - thumbBase;
                if (!inArmZone || !(Vector3.Distance(thumb, it) > size * .47f)) return;
                if (fistEnter && Vector3.Dot(raised, up) > Mathf.Max(.33f * size, .76f * raised.magnitude) &&
                    Vector3.Dot(thumb - i, up) > .36f * size && Vector3.Dot(thumb - palmCenter, up) > .62f * size)
                {
                    sign = HandAction.Like;
                    tip = thumb;
                }
                else if (handOpen && Vector3.Dot(it - i, up) > .35f * size && Vector3.Dot(mt - m, up) > .35f * size &&
                    Vector3.Dot(it - i, palm) > .44f * size * size && Vector3.Dot(mt - m, palm) > .48f * size * size &&
                    Vector3.Dot(rt - r, palm) < .16f * size * size && Vector3.Distance(rt, palmCenter) < size &&
                    Vector3.Distance(it, mt) > Mathf.Max(.44f * size, 1.55f * Vector3.Distance(i, m)))
                {
                    sign = HandAction.Collect;
                    tip = (it + mt) * .5f;
                }
            }
        }

        // Once accepted, require a visible release. Losing tracking or switching videos isn't a release.
        struct SignHold
        {
            HandAction pose;
            Vector3 origin;
            float start, previous, released;
            int source, frame;
            bool left, latched;

            internal bool Step(in FistSample l, in FistSample r, int context, float now, int currentFrame, out float progress)
            {
                progress = 0;
                bool gap = currentFrame != frame + 1 || now - previous > .12f;
                previous = now;
                frame = currentFrame;
                if (latched)
                {
                    var hand = left ? l : r;
                    if (gap || !hand.tracked || hand.sign != HandAction.None) released = now;
                    if (now - released >= .2f) latched = false;
                    return false;
                }
                bool useLeft = l.sign != HandAction.None;
                if (useLeft == (r.sign != HandAction.None))
                {
                    pose = HandAction.None;
                    return false;
                }
                var sample = useLeft ? l : r;
                if (pose != HandAction.None && context != source)
                {
                    latched = true;
                    released = now;
                    pose = HandAction.None;
                    return false;
                }
                if (gap || left != useLeft || pose != sample.sign || Vector3.Distance(origin, sample.palmCenter) > .055f)
                {
                    start = now;
                    origin = sample.palmCenter;
                    source = context;
                    pose = sample.sign;
                    left = useLeft;
                }
                progress = Mathf.Clamp01((now - start) / .65f);
                if (progress < 1) return false;
                latched = true;
                released = now;
                pose = HandAction.None;
                return true;
            }
        }

        SignHold signHold;
        FistTracker practiceFist;
        FistHand practiceHand;
        int practiceFrame;

#if UNITY_EDITOR
        static void CheckSigns(Transform eye)
        {
            var w = new Vector3(0, -.05f, .40f);
            var i = w + new Vector3(-.022f, .088f, 0);
            var m = w + new Vector3(0, .092f, 0);
            var r = w + new Vector3(.022f, .088f, 0);
            var it = w + new Vector3(-.020f, .055f, -.032f);
            var mt = w + new Vector3(0, .052f, -.034f);
            var rt = w + new Vector3(.020f, .056f, -.032f);
            FistSample Sign(Vector3 a, Vector3 b, Vector3 c, Vector3 joint, Vector3 thumb)
            {
                var sample = EvaluateFistPose(eye, w, i, m, r, a, b, c);
                sample.ReadSign(eye.up, w, i, m, r, a, b, c, joint, thumb);
                return sample;
            }
            var raised = w + new Vector3(-.056f, .14f, 0);
            var thumbBase = raised - .05f * eye.up;
            var like = Sign(it, mt, rt, thumbBase, raised);
            var vi = i + new Vector3(-.018f, .074f, 0);
            var vm = m + new Vector3(.017f, .080f, 0);
            var v = Sign(vi, vm, rt, thumbBase, it);
            var neutral = Sign(it, mt, rt, thumbBase, mt);
            if (like.sign != HandAction.Like || v.sign != HandAction.Collect || neutral.sign != HandAction.None ||
                Sign(vi, vm, r + .07f * eye.up, thumbBase, it).sign != HandAction.None ||
                Sign(vi, vm, rt, thumbBase, vi).sign != HandAction.None ||
                Sign(i + .07f * eye.up, m + .08f * eye.up, rt, thumbBase, it).sign != HandAction.None)
                throw new System.InvalidOperationException("Quest thumb, V, wave, pinch or fist confusion");
            foreach (int hz in new[] { 30, 72, 90 })
            {
                int frame = 0, hits = 0;
                var hold = new SignHold();
                void Frames(FistSample l, FistSample right, float seconds, int context = 1)
                {
                    for (int j = 0; j < Mathf.CeilToInt(seconds * hz); j++)
                    {
                        frame++;
                        if (hold.Step(l, right, context, (float)frame / hz, frame, out _)) hits++;
                    }
                }
                Frames(like, v, 1);
                Frames(like, default, .4f);
                Frames(default, default, .2f);
                Frames(like, default, .4f);
                Frames(like, default, 1, 2);
                if (hits != 0) throw new System.InvalidOperationException("Quest hand action crossed video or tracking boundary");
                Frames(neutral, default, .3f, 2);
                Frames(like, default, 1.8f, 2);
                Frames(default, default, .5f, 2);
                Frames(like, default, 1, 2);
                if (hits != 1) throw new System.InvalidOperationException("Quest held thumb should fire once");
                Frames(neutral, default, .3f, 2);
                Frames(default, v, 1.5f, 2);
                if (hits != 2) throw new System.InvalidOperationException("Quest V did not rearm after visible release");
            }
        }
#endif

        bool SampleSign(in FistSample left, in FistSample right, float now, SettingsPanelView practice)
        {
            var manager = PlayerApp.GetVideoPlayerManager();
            if (!practice && (!manager || !manager.HasCurrentFrame || manager.IsSwitching ||
                manager.IsCalibrationDemoActive || !playbackBar ||
                IsRawControllerTriggerOrGripHeld(true, CommonData.Instance?.leftController) ||
                IsRawControllerTriggerOrGripHeld(false, CommonData.Instance?.rightController))) return false;
            bool fire = signHold.Step(left, right, practice ? -1 : manager.PlaybackPartGeneration, now, Time.frameCount, out float progress);
            if (left.sign == HandAction.None && right.sign == HandAction.None) return false;
            waveCooldown = now + .35f;
            leftWave = rightWave = default;
            var hand = left.sign != HandAction.None ? left : right;
            if (practice)
            {
                if (progress > 0) practice.ReportGesture(hand.sign, progress);
            }
            else if (fire) playbackBar.ReactWithHand(hand.sign, hand.tip);
            return true;
        }

        // Run the same thresholds on a short, imaginary clip. No playback, navigation or account callbacks.
        void SamplePractice(CommonData common, SettingsPanelView guide)
        {
            float now = Time.unscaledTime;
            if (IsFistControlActive) ResetFistControl();
            var rig = CommonData.GetOVRCameraRig();
            if (!rig || !rig.centerEyeAnchor || CommonData.IsPanelGrabActive || AnyRaySelectingUI(common) || !OVRManager.hasInputFocus)
                return;
            if (practiceFrame != Time.frameCount - 1)
            {
                leftWave = rightWave = default;
                practiceFist = default;
                practiceHand = FistHand.None;
            }
            practiceFrame = Time.frameCount;
            var l = ReadFistSample(common, rig, true, now);
            var r = ReadFistSample(common, rig, false, now);
            guide.UpdatePractice(l.tracked || r.tracked, l.inArmZone || r.inArmZone);
            if (practiceFist.Phase < FistPhase.Seek && SampleSign(l, r, now, guide))
            {
                practiceHand = FistHand.None;
                practiceFist = default;
                return;
            }
            if (practiceHand == FistHand.None)
            {
                if (r.inArmZone && r.fistEnter) practiceHand = FistHand.Right;
                else if (l.inArmZone && l.fistEnter) practiceHand = FistHand.Left;
                else
                {
                    if (DetectBackWave(common, true, true, now)) guide.ReportGesture(HandAction.Back, 1);
                    return;
                }
            }
            waveCooldown = now + .35f;
            var sample = practiceHand == FistHand.Right ? r : l;
            var action = practiceFist.Step(sample, rig.centerEyeAnchor.rotation, now, true, 50000, 100000, .5f, false, 1);
            if (action.kind == FistEvent.Armed) guide.ShowPracticeHint("握拳已锁定，左右或上下移动，再张开手。");
            if (action.kind == FistEvent.SeekPreview) guide.ReportGesture(HandAction.Seek, 1);
            if (action.kind == FistEvent.VolumeChanged) guide.ReportGesture(HandAction.Volume, 1);
            if (practiceFist.Phase == FistPhase.Idle) practiceHand = FistHand.None;
        }
    }
}
